# IndexSync

Database → Elasticsearch synchronization service built with .NET 8.

## Features

- **Query-based sync** — Define custom SQL JOIN queries or MongoDB aggregation pipelines
- **C# Script preprocessing** — Write `.csx` scripts to transform data before indexing
- **Concurrent pipeline** — 3-stage pipeline (Reader → Transform → Indexer) using `System.Threading.Channels`
- **Watermark polling** — Supports `DateTime` and `Int64` watermark types
- **Resume after restart** — SQLite checkpoint persistence
- **Auto index mapping** — JSON mapping files auto-applied on startup
- **Config-driven** — Add new sync jobs without rebuilding the application

## Quick Start

### 1. Configure
Edit `config/sync.yaml` with your database connections and sync jobs.

### 2. Define queries
Create SQL/MongoDB query files in `queries/` directory.

### 3. Define mappings
Create ES index mapping files in `mappings/` directory.

### 4. Write transform scripts (optional)
Create `.csx` scripts in `scripts/` directory.

### 5. Run
```bash
# Local
dotnet run --project src/IndexSync

# Docker
docker-compose up -d
```

## Project Structure

```
├── config/sync.yaml          # Sync job definitions
├── queries/                   # SQL & MongoDB query files
│   ├── orders.sql
│   └── users.json
├── scripts/                   # C# transform scripts (.csx)
│   └── orders.csx
├── mappings/                  # ES index mapping files
│   └── orders.json
├── data/                      # SQLite checkpoint (runtime)
├── src/IndexSync/             # Application source
├── Dockerfile
└── docker-compose.yml
```

## Configuration

See `config/sync.yaml` for a complete example with SQL Server, MongoDB, and pipeline settings.

### Watermark Types
- `datetime` — Uses `UpdatedTime`/`CreatedTime` columns
- `int64` — Uses `ID`/`Sequence` columns (auto-increment)

### Pipeline Settings
```yaml
pipeline:
  reader_channel_size: 10000     # Backpressure buffer
  indexer_channel_size: 5000
  transform_workers: 4           # Parallel C# script workers
  bulk_size: 1000                # Docs per ES bulk request
  flush_interval_seconds: 5
```

## C# Script Example

```csharp
// scripts/orders.csx
// Variable "doc" is injected: Dictionary<string, object?>
// Return doc = index it, return null = skip

doc["TotalAmount"] = Convert.ToDecimal(doc["Quantity"]) * Convert.ToDecimal(doc["UnitPrice"]);

if (Convert.ToBoolean(doc.GetValueOrDefault("Disabled", false)))
    return null;

return doc;
```

## Docker

```bash
# Build once
docker build -t indexsync .

# Run with mounted config (no rebuild needed to add jobs)
docker run -v ./config:/app/config \
           -v ./queries:/app/queries \
           -v ./scripts:/app/scripts \
           -v ./mappings:/app/mappings \
           -v indexsync-data:/app/data \
           indexsync
```

## Adding a New Sync Job (No Rebuild)

1. Create query file: `queries/invoices.sql`
2. Create mapping: `mappings/invoices.json`
3. Create script (optional): `scripts/invoices.csx`
4. Add job to `config/sync.yaml`
5. Restart container: `docker-compose restart indexsync`
