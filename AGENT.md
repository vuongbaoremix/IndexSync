# AGENT.md — IndexSync Project Guide

## Overview

IndexSync is a **.NET 8 Worker Service** that synchronizes data from **SQL Server** and **MongoDB** to **Elasticsearch** using a concurrent 3-stage pipeline. It is designed to be **built once** — all sync jobs, queries, scripts, and mappings are defined in external files that can be changed without rebuilding.

## Architecture

```
┌─────────────────────────────────────────────────────────────────┐
│                    IndexSync Worker Service                      │
│                                                                  │
│  ┌──────────┐   ┌───────────┐   ┌───────────┐   ┌───────────┐  │
│  │  Reader   │──▶│ Channel A │──▶│ Transform │──▶│ Channel B │──│──▶ Elasticsearch
│  │ (1 Task)  │   │ (bounded) │   │ (N Tasks) │   │ (bounded) │  │
│  └────┬─────┘   └───────────┘   └─────┬─────┘   └───────────┘  │
│       │                                │                         │
│       ▼                                ▼                         │
│  SQL Server                      .csx Scripts                    │
│  MongoDB                     (Roslyn compiled)                   │
│                                                                  │
│  ┌──────────────┐  ┌──────────────────┐  ┌───────────────────┐  │
│  │  Checkpoint   │  │  Index Mapping    │  │  Health Check     │  │
│  │  (SQLite)     │  │  Manager (JSON)   │  │  (:8080/health)   │  │
│  └──────────────┘  └──────────────────┘  └───────────────────┘  │
└─────────────────────────────────────────────────────────────────┘
```

### Pipeline Stages (Concurrent via System.Threading.Channels)

| Stage | Concurrency | Role |
|:------|:------------|:-----|
| **Reader** | 1 Task | Executes SQL/MongoDB query with watermark filter, streams rows into Channel A |
| **Transform** | N Tasks (configurable) | Reads from Channel A, runs `.csx` C# script per row, writes to Channel B |
| **Indexer** | 1 Task | Reads from Channel B, batches documents, bulk indexes to ES |

Channels are **bounded** — if ES is slow, backpressure automatically slows upstream stages. No data loss, no OOM.

## Project Structure

```
g:\Work\IndexSync\
├── src/IndexSync/                      # Application source (build once)
│   ├── Program.cs                      # Host, DI, startup orchestration
│   ├── Configuration/                  # YAML config models
│   │   ├── SyncConfig.cs               #   Root config (ES, Checkpoint, Health, Tika, Minio)
│   │   ├── JobConfig.cs                #   Per-job settings
│   │   ├── SourceConfig.cs             #   DB connection, watermark, read_mode
│   │   ├── TargetConfig.cs             #   ES index, id_field, routing_field
│   │   ├── PipelineConfig.cs           #   Channel sizes, workers, bulk, max_bulk_bytes
│   │   ├── WatermarkConfig.cs          #   Column, type, overlap, window_size, initial_watermark
│   │   └── WatermarkType.cs            #   Enum: DateTime | Int64
│   ├── Sources/                        # Database query executors
│   │   ├── IDataSource.cs              #   Interface
│   │   ├── SqlServerSource.cs          #   SQL Server (OFFSET/FETCH pagination with time window)
│   │   └── MongoDbSource.cs            #   MongoDB (Paginated or Streaming mode)
│   ├── Scripting/                      # C# Script engine (Roslyn)
│   │   ├── IScriptEngine.cs            #   Interface
│   │   ├── ScriptGlobals.cs            #   Globals injected into scripts (doc, http, tika, minio, log, helpers)
│   │   └── RoslynScriptEngine.cs       #   Compile .csx at startup, cache ScriptRunner, runtime error context
│   ├── Indexing/                       # Elasticsearch integration
│   │   ├── IDocumentIndexer.cs         #   Interface
│   │   ├── ElasticsearchIndexer.cs     #   Raw HTTP _bulk API with retry + routing support + SSL bypass
│   │   ├── IndexMappingManager.cs      #   Auto-create/update index from JSON files
│   │   └── NullIndexer.cs              #   No-op indexer for dev_mode skip_indexing
│   ├── Checkpoints/                    # Resume after restart
│   │   ├── ICheckpointStore.cs         #   Interface
│   │   ├── Checkpoint.cs               #   Model (JobName, WatermarkValue, Type)
│   │   └── SqliteCheckpointStore.cs    #   SQLite persistence (auto-create DB + table)
│   ├── Pipeline/                       # Core sync engine
│   │   ├── SyncPipeline.cs             #   3-stage concurrent pipeline, byte-aware bulk flushing
│   │   └── SyncJobWorker.cs            #   BackgroundService per job (adaptive polling loop)
│   └── Health/
│       └── HealthCheckService.cs       #   HTTP /health endpoint
│
├── config/                             # ← MOUNT VOLUME (no rebuild)
│   └── sync.yaml                       #   All sync job definitions
├── queries/                            # ← MOUNT VOLUME
│   ├── orders.sql                      #   SQL Server queries
│   └── users.json                      #   MongoDB aggregation pipelines
├── scripts/                            # ← MOUNT VOLUME
│   └── orders.csx                      #   C# transform scripts
├── mappings/                           # ← MOUNT VOLUME
│   └── orders.json                     #   ES index settings + field mappings
├── data/                               # ← MOUNT VOLUME (runtime)
│   └── checkpoint.db                   #   SQLite checkpoint (auto-created)
├── Dockerfile
├── docker-compose.yml
└── IndexSync.sln
```

## Technology Stack

| Component | Package | Purpose |
|:----------|:--------|:--------|
| Host | `Microsoft.Extensions.Hosting` | Worker Service lifecycle |
| SQL Server | `Microsoft.Data.SqlClient` | Database queries |
| MongoDB | `MongoDB.Driver` | Aggregation pipeline (Paginated + Streaming) |
| Elasticsearch | Raw `System.Net.Http` | _bulk API (no version coupling) |
| Checkpoint | `Microsoft.Data.Sqlite` | Resume position persistence |
| Scripting | `Microsoft.CodeAnalysis.CSharp.Scripting` | Runtime C# script compilation |
| Config | `YamlDotNet` | YAML parsing |
| Logging | `Serilog` | Structured logging |
| Text extraction | `Markdig` | Markdown → plain text in scripts |

## Key Concepts

### Watermark Polling

Changes are detected by polling a watermark column — a field that increases monotonically.

**SQL Server** — user writes the full query with 4 parameters:
- `@watermark_from` — lower bound (exclusive), rewound by `overlap_seconds`
- `@watermark_to` — upper bound (inclusive)
- `@offset` / `@fetch` — pagination managed by the system

**MongoDB — Paginated mode** (`read_mode: paginated`, default):
- User writes full pipeline including `$$watermark_from`, `$$watermark_to`, `$$offset`, `$$limit` placeholders
- System paginates by calling aggregate multiple times with increasing offset
- OK for small/medium collections

**MongoDB — Streaming mode** (`read_mode: streaming`):
- User writes pipeline with only `$$watermark_from`, `$$watermark_to` (no `$skip`/`$limit`)
- System opens a single cursor; MongoDB streams results via `getMore` commands
- No `$skip` cost → O(1) per batch instead of O(N)
- Preferred for large collections (>100K docs per window)

### Adaptive Window Catch-Up

`SyncJobWorker` implements an adaptive window strategy:
- **Has data** → reset window to `base_window_size`, poll immediately
- **Empty + still behind "now"** → expand window (2x, 4x, up to 32x) to skip historical gaps fast
- **Caught up to now** → reset window, sleep for `polling_interval_seconds`
- Uses `DateTimeOffset.TryParse` with `RoundtripKind` for timezone-safe watermark comparison

### C# Scripts (.csx)

Scripts receive these globals (all available without any `using` statements):

| Variable | Type | Purpose |
|:---------|:-----|:--------|
| `doc` | `Dictionary<string, object?>` | Current row from database |
| `http` | `HttpClient` | Download files, call external APIs |
| `tika` | `TikaClient` | Extract text from files via Apache Tika |
| `minio` | `MinioStorage` | Download/upload files from MinIO / S3 |
| `log` | `Action<string>` | Log a message: `log("debug info")` |

Helper methods (call directly, no prefix):

| Method | Signature | Purpose |
|:-------|:----------|:--------|
| `ChunkText` | `(string text, int maxSize=4000) → List<string>` | Split text on word boundaries |
| `CreateDocList` | `() → List<Dictionary<string, object?>>` | Create output list for 1→N mapping |
| `CreateDoc` | `(Dictionary? source=null) → Dictionary<string, object?>` | New empty or cloned doc |
| `ToCamelCase` | `(Dictionary source) → Dictionary` | Convert all keys to camelCase |
| `ExtractTextFromMarkdown` | `(string markdown) → string` | Strip markdown, return plain text |
| `GetString` | `(byte[] bytes, string encoding="utf-8") → string` | Convert bytes to string |

**Script return values:**
- `Dictionary<string, object?>` → single document indexed
- `List<Dictionary<string, object?>>` → multiple documents (1-to-many)
- `null` → row skipped

**Available namespaces** (pre-imported): `System`, `System.Linq`, `System.Collections.Generic`, `System.Text.Json`, `System.Globalization`, `System.Net.Http`, `System.IO`, `System.Text`, `System.Threading.Tasks`.

### Checkpoint & Resume

- **DateTime**: checkpoint = `watermark_to` (always advances through time)
- **Int64**: checkpoint = maximum watermark value found in rows
- Stored in SQLite table `Checkpoints(JobName, WatermarkValue, WatermarkType, UpdatedAt)`
- Saved after each successful cycle → at-least-once delivery
- On restart: resumes from last saved checkpoint
- First run: full sync from `initial_watermark` (if set) or beginning of time

### ES Index Mappings

- JSON files in `mappings/` directory, named `<index-name>.json`
- On startup: create index if missing, update mapping (add fields only) if exists
- No mapping file → ES uses dynamic mapping

### Elasticsearch Routing (Join/Parent-Child)

When `target.routing_field` is set:
- The field value is extracted from each document
- Injected as `{"index":{"_index":"...","_id":"...","routing":"<value>"}}` in the NDJSON action line
- The field is stripped from the document body
- Required for child documents in parent-child join indices

### Bulk Indexing — Size Guard

The indexer flushes when any of these conditions is met:
1. `bulk_size` document count reached
2. Estimated payload size ≥ `max_bulk_bytes` (default 50 MB, safely under ES's 100 MB limit)
3. `flush_interval_seconds` elapsed

## Config Reference (`config/sync.yaml`)

```yaml
elasticsearch:
  urls: ["http://elasticsearch:9200"]
  username: ""
  password: ""
  max_retries: 3
  retry_delay_seconds: 5
  mappings_directory: "mappings"
  ignore_ssl_errors: false          # true = bypass SSL cert check (dev only)

checkpoint:
  connection_string: "Data Source=data/checkpoint.db"

health:
  enabled: true
  port: 8080

tika:
  url: "http://tika:9998"

minio:
  endpoint: "minio:9000"
  access_key: "minioadmin"
  secret_key: "minioadmin"
  default_bucket: "documents"
  use_ssl: false
  ignore_ssl_errors: false          # true = bypass SSL cert check (dev only)

log_level: "Information"            # Debug | Information | Warning | Error

dev_mode:
  enabled: false
  max_rows: 10                      # Limit rows read per cycle per job
  print_sample: 3                   # Print first N transformed docs to console
  print_format: "json"              # "json" | "table"
  skip_indexing: true               # Do not send to Elasticsearch
  skip_checkpoint: true             # Do not update SQLite watermark
  skip_mapping: true                # Do not create/update ES mappings
  single_cycle: true                # Run one cycle then exit

jobs:
  - name: "job-name"
    enabled: true
    source:
      type: "sqlserver"             # "sqlserver" | "mongodb"
      connection_string: "..."
      # SQL Server:
      query_file: "queries/xxx.sql"
      # MongoDB:
      database: "mydb"
      collection: "mycollection"
      pipeline_file: "queries/xxx.json"
      read_mode: "paginated"        # "paginated" (default) | "streaming"
      watermark:
        column: "UpdatedTime"
        type: "datetime"            # "datetime" | "int64"
        overlap_seconds: 60
        window_size: 3600           # Max seconds (datetime) or ID range (int64) per cycle. 0 = unlimited
        initial_watermark: "2025-01-01T00:00:00Z"  # First-run start point
      polling_interval_seconds: 5
      batch_size: 5000
    target:
      index: "index-name"
      id_field: "Id"
      routing_field: ""             # Optional: field used as ES routing key (join indices)
    script_file: "scripts/xxx.csx"
    pipeline:
      reader_channel_size: 10000
      indexer_channel_size: 5000
      transform_workers: 4
      bulk_size: 1000
      max_bulk_bytes: 52428800      # 50 MB — flush early to avoid HTTP 413
      flush_interval_seconds: 5
```

## Build & Deploy

```bash
dotnet build src/IndexSync/IndexSync.csproj
dotnet publish src/IndexSync -c Release -o ./publish
docker build -t indexsync .
docker-compose up -d
```

## Error Handling

| Scenario | Behavior |
|:---------|:---------|
| Script compile error | Logged at startup with file + line + column, job disabled |
| Script runtime error | Row skipped, error logged with source code context (±2 lines), job continues |
| ES bulk partial failure | Failed docs retried (up to `max_retries`) |
| ES HTTP 413 | Prevented by `max_bulk_bytes` guard; reduce value if still occurs |
| ES connection lost | Job retries after `polling_interval_seconds` |
| DB connection lost | Job retries after `polling_interval_seconds` |
| Channel full (backpressure) | Upstream stage waits (no data loss) |
| MongoDB cursor timeout | Streaming cursor kept alive via continuous `getMore` calls |
| Process crash/kill | Resumes from last saved checkpoint on restart |

## Coding Conventions

- **Namespace**: `IndexSync.<Layer>` (e.g., `IndexSync.Pipeline`, `IndexSync.Sources`)
- **Interfaces**: Prefixed with `I` (e.g., `IDataSource`, `ICheckpointStore`)
- **Async**: All I/O methods are async with `CancellationToken` support
- **DI**: All major components registered in `Program.cs`
- **Config**: YAML with `underscore_naming` convention (mapped via YamlDotNet)
- **Logging**: Serilog structured logging with `{PropertyName}` templates
- **Error handling**: Catch, log, continue (don't crash the service on transient errors)
