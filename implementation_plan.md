# IndexSync — Database → Elasticsearch 9 Sync Service

**.NET 8 Worker Service** đồng bộ dữ liệu từ **SQL Server** & **MongoDB** sang **Elasticsearch 9**.

---

## Tóm tắt quyết định

| Vấn đề | Quyết định |
|:---|:---|
| Ngôn ngữ | **.NET 8** |
| Elasticsearch | **v9** |
| Sync pipeline | **3-stage concurrent** (Channels) |
| Change detection | **Watermark polling** |
| Query definition | **File riêng** (.sql / .json) |
| Delete handling | **Không** |
| Document structure | **Flatten** |
| Preprocessing | **C# Script (.csx)** — Roslyn |
| Index mapping | **JSON file** per index |
| Checkpoint | **SQLite** |

---

## Concurrent Pipeline Architecture

### Vấn đề: Sequential pipeline chậm

```
❌ Sequential: Fetch (3s) → Transform (2s) → Index (3s) = 8s total per batch
              [===FETCH===][===TRANSFORM===][====INDEX====]
              DB idle       DB idle          DB idle
```

### Giải pháp: 3-stage concurrent pipeline (Channels)

```
✅ Concurrent: Tất cả stages chạy ĐỒNG THỜI
              [===FETCH 1===][===FETCH 2===][===FETCH 3===]...
                 [===TRANSFORM 1===][===TRANSFORM 2===]...
                    [=======INDEX 1=======][====INDEX 2====]...
              
              Throughput ≈ bottleneck stage (không phải tổng)
```

### Kiến trúc Pipeline

```mermaid
graph LR
    subgraph "Stage 1: Reader"
        R["DB Reader<br/>(1 Task)"]
    end
    
    subgraph "Channel A"
        CA["Channel&lt;Row&gt;<br/>bounded: 10000"]
    end
    
    subgraph "Stage 2: Transformer"
        T1["Worker 1"]
        T2["Worker 2"]
        T3["Worker 3"]
        T4["Worker N..."]
    end
    
    subgraph "Channel B"
        CB["Channel&lt;Doc&gt;<br/>bounded: 5000"]
    end
    
    subgraph "Stage 3: Indexer"
        I["ES Bulk Indexer<br/>(1 Task, batching)"]
    end

    DB[(Database)] --> R
    R --> CA
    CA --> T1 & T2 & T3 & T4
    T1 & T2 & T3 & T4 --> CB
    CB --> I
    I --> ES[(Elasticsearch)]

    style CA fill:#FF9800,color:#fff
    style CB fill:#FF9800,color:#fff
```

### Cách hoạt động

| Stage | Task | Input | Output | Đặc điểm |
|:---|:---|:---|:---|:---|
| **Reader** | 1 Task | Database query | Channel A (rows) | Đọc DB, đẩy từng row vào channel |
| **Transformer** | **N Tasks** (configurable) | Channel A | Channel B (docs) | Chạy .csx script song song, skip null |
| **Indexer** | 1 Task | Channel B | ES Bulk API | Thu thập docs thành batch, bulk index |

### Chi tiết từng Stage

#### Stage 1: Reader (1 Task)
```
- Execute query: SELECT ... WHERE UpdatedTime > @watermark
- Dùng DbDataReader để STREAM rows (không load hết vào memory)
- Mỗi row → Dictionary<string, object?> → ghi vào Channel A
- Khi hết rows → Complete Channel A
```

#### Stage 2: Transformer (N parallel workers)
```
- N workers đọc từ Channel A đồng thời (thread-safe)
- Mỗi worker: đọc row → chạy .csx script → ghi doc vào Channel B
- Script return null → skip (không ghi vào Channel B)
- Khi Channel A complete + hết items → Complete Channel B
```

#### Stage 3: Indexer (1 Task, batching)
```
- Đọc từ Channel B, thu thập docs vào buffer
- Khi buffer đủ bulk_size HOẶC đợi quá flush_interval → BulkIndex
- Retry failed docs
- Sau khi bulk thành công → lưu checkpoint
- Khi Channel B complete + hết items → flush remaining + save final checkpoint
```

### Bounded Channels = Backpressure

```mermaid
graph TD
    R["Reader<br/>(nhanh)"] -->|"ghi"| CA["Channel A<br/>capacity: 10000"]
    CA -->|"đọc"| T["Transformers"]
    T -->|"ghi"| CB["Channel B<br/>capacity: 5000"]
    CB -->|"đọc"| I["Indexer<br/>(chậm hơn)"]
    
    CA -.->|"Channel đầy?<br/>Reader TỰ ĐỘNG CHẬM LẠI"| R
    CB -.->|"Channel đầy?<br/>Transformers TỰ ĐỘNG CHẬM LẠI"| T
```

- **Bounded channel**: giới hạn items trong memory (tránh OOM)
- **Backpressure tự động**: nếu ES chậm → Channel B đầy → Transformers đợi → Channel A đầy → Reader đợi
- **Không mất data**: Channel đợi chứ không drop

---

## Performance so sánh

Giả sử: 50,000 rows, batch_size=1000

### Sequential
```
Fetch 50K rows:           3 seconds
Transform 50K rows:       2 seconds  
Index 50 batches × 200ms: 10 seconds
────────────────────────────────────
Total:                    15 seconds
```

### Concurrent Pipeline (4 transform workers)
```
Fetch + Transform + Index chạy ĐỒNG THỜI
Bottleneck = Index (10s)

Total ≈ 10-11 seconds (gần bằng stage chậm nhất)
Speedup ≈ 1.4-1.5x
```

### Concurrent + lượng data lớn (500K rows)
```
Sequential:  ~150 seconds
Concurrent:  ~100 seconds (bottleneck = index)
Speedup:     ~1.5x

Nếu transform nặng (script phức tạp):
Sequential:  ~250 seconds  
Concurrent:  ~110 seconds (parallel transform giúp nhiều)
Speedup:     ~2.3x
```

---

## Config bổ sung cho Pipeline

```yaml
jobs:
  - name: "orders"
    # ... source, target, script_file ...
    
    pipeline:
      # Channel capacity (backpressure)
      reader_channel_size: 10000      # Max rows buffered trước transform
      indexer_channel_size: 5000      # Max docs buffered trước index
      
      # Parallel transform workers
      transform_workers: 4            # Số workers chạy script song song
      
      # Indexer batching
      bulk_size: 1000                 # Docs per bulk request
      flush_interval_seconds: 5       # Force flush nếu chưa đủ bulk_size
```

---

## Sync Flow (Concurrent)

```mermaid
sequenceDiagram
    participant CP as Checkpoint
    participant R as Reader (Task)
    participant CA as Channel A
    participant T as Transformers (4 Tasks)
    participant CB as Channel B
    participant I as Indexer (Task)
    participant ES as Elasticsearch

    Note over R,I: Tất cả stages chạy ĐỒNG THỜI

    R->>CP: GetCheckpoint → watermark
    
    par Stage 1: Reader
        R->>R: Execute SQL query
        loop Each row (streaming)
            R->>CA: Write(row)
        end
        R->>CA: Complete()
    and Stage 2: Transform (×4 workers)
        loop While Channel A has items
            T->>CA: Read(row)
            T->>T: RunScript(row) → doc
            T->>CB: Write(doc)
        end
        T->>CB: Complete()
    and Stage 3: Indexer
        loop While Channel B has items
            I->>CB: Read docs until bulk_size
            I->>ES: BulkIndex(batch)
            I->>CP: SaveCheckpoint(watermark)
        end
    end

    Note over R,I: Tất cả stages hoàn thành
    Note over I: Flush remaining + save final checkpoint
```

---

## Graceful Shutdown

```mermaid
sequenceDiagram
    participant OS as SIGTERM
    participant R as Reader
    participant T as Transformers
    participant I as Indexer
    participant CP as Checkpoint

    OS->>R: CancellationToken.Cancel()
    R->>R: Dừng đọc DB
    R->>R: Complete Channel A
    
    Note over T: Xử lý hết items còn trong Channel A
    T->>T: Complete Channel B
    
    Note over I: Xử lý hết items còn trong Channel B
    I->>I: Flush remaining batch
    I->>CP: Save final checkpoint
    
    Note over R,I: ✓ Graceful shutdown hoàn tất<br/>Không mất data
```

---

## Architecture tổng thể

```mermaid
graph TD
    subgraph "Docker Image (build 1 lần)"
        APP["IndexSync.dll"]
        ROSLYN["Roslyn Compiler"]
    end

    subgraph "Mounted Volumes"
        CFG["config/sync.yaml"]
        Q["queries/*.sql, *.json"]
        S["scripts/*.csx"]
        M["mappings/*.json"]
        D["data/checkpoint.db"]
    end

    subgraph "IndexSync Runtime"
        CM[Config Manager]
        SE["Script Engine<br/>Compile .csx & cache"]
        IM["Index Manager<br/>Apply ES mappings"]
        
        subgraph "Job: orders"
            R1[Reader] --> CA1[Channel A] --> T1["Transform ×4"] --> CB1[Channel B] --> I1[Indexer]
        end
        
        subgraph "Job: products"
            R2[Reader] --> CA2[Channel A] --> T2["Transform ×2"] --> CB2[Channel B] --> I2[Indexer]
        end
        
        CP["Checkpoint Store<br/>SQLite"]
    end

    CFG --> CM
    S --> SE
    M --> IM
    Q --> R1 & R2
    D --> CP

    subgraph External
        SQLDB[(SQL Server)]
        MONGO[(MongoDB)]
        ES[(Elasticsearch 9)]
    end

    R1 & R2 --> SQLDB
    I1 & I2 --> ES
    IM -->|Startup| ES
```

---

## Project Structure

```
g:\Work\IndexSync\
│
├── src\
│   └── IndexSync\
│       ├── Program.cs
│       ├── IndexSync.csproj
│       ├── appsettings.json
│       │
│       ├── Configuration\
│       │   ├── SyncConfig.cs
│       │   ├── JobConfig.cs
│       │   ├── PipelineConfig.cs            # Channel sizes, workers
│       │   ├── SourceConfig.cs
│       │   ├── WatermarkConfig.cs
│       │   └── WatermarkType.cs
│       │
│       ├── Sources\
│       │   ├── IDataSource.cs
│       │   ├── SqlServerSource.cs
│       │   └── MongoDbSource.cs
│       │
│       ├── Scripting\
│       │   ├── IScriptEngine.cs
│       │   ├── RoslynScriptEngine.cs
│       │   └── ScriptGlobals.cs
│       │
│       ├── Indexing\
│       │   ├── IDocumentIndexer.cs
│       │   ├── ElasticsearchIndexer.cs
│       │   └── IndexMappingManager.cs
│       │
│       ├── Checkpoints\
│       │   ├── ICheckpointStore.cs
│       │   ├── Checkpoint.cs
│       │   └── SqliteCheckpointStore.cs
│       │
│       ├── Pipeline\
│       │   ├── SyncPipeline.cs              # 3-stage Channel pipeline
│       │   ├── ReaderStage.cs               # Stage 1: DB → Channel A
│       │   ├── TransformStage.cs            # Stage 2: Channel A → Channel B
│       │   ├── IndexerStage.cs              # Stage 3: Channel B → ES
│       │   └── SyncJobWorker.cs             # BackgroundService per job
│       │
│       └── Health\
│           └── HealthCheckService.cs
│
├── config\
│   └── sync.yaml
│
├── queries\
│   ├── orders.sql
│   ├── products.sql
│   └── users.json
│
├── scripts\
│   ├── orders.csx
│   └── products.csx
│
├── mappings\
│   ├── orders.json
│   ├── products.json
│   └── users.json
│
├── data\
│   └── checkpoint.db
│
├── Dockerfile
├── docker-compose.yml
├── IndexSync.sln
└── README.md
```

---

## Config đầy đủ

### `config/sync.yaml`

```yaml
elasticsearch:
  urls: 
    - "http://elasticsearch:9200"
  username: ""
  password: ""
  max_retries: 3
  retry_delay_seconds: 5
  mappings_directory: "mappings"

checkpoint:
  connection_string: "Data Source=data/checkpoint.db"

health:
  enabled: true
  port: 8080

logging:
  level: "Information"

jobs:
  - name: "orders"
    enabled: true
    source:
      type: "sqlserver"
      connection_string: "Server=myserver;Database=mydb;User Id=sa;Password=xxx;TrustServerCertificate=true"
      query_file: "queries/orders.sql"
      watermark:
        column: "UpdatedTime"
        type: "datetime"
      polling_interval_seconds: 5
    target:
      index: "orders"
      id_field: "Id"
    script_file: "scripts/orders.csx"
    pipeline:
      reader_channel_size: 10000
      indexer_channel_size: 5000
      transform_workers: 4
      bulk_size: 1000
      flush_interval_seconds: 5

  - name: "products"
    enabled: true
    source:
      type: "sqlserver"
      connection_string: "Server=myserver;Database=mydb;User Id=sa;Password=xxx;TrustServerCertificate=true"
      query_file: "queries/products.sql"
      watermark:
        column: "Sequence"
        type: "int64"
      polling_interval_seconds: 10
    target:
      index: "products"
      id_field: "ProductId"
    script_file: "scripts/products.csx"
    pipeline:
      transform_workers: 2
      bulk_size: 2000

  - name: "users"
    enabled: true
    source:
      type: "mongodb"
      connection_string: "mongodb://host:27017"
      database: "mydb"
      collection: "users"
      pipeline_file: "queries/users.json"
      watermark:
        column: "updatedAt"
        type: "datetime"
      polling_interval_seconds: 10
    target:
      index: "users"
      id_field: "_id"
    # Không script, không custom pipeline settings → dùng defaults
```

---

## C# Script (.csx) — Nhắc lại

```csharp
// scripts/orders.csx
// Biến "doc" inject sẵn: Dictionary<string, object?>
// Return null = skip row

doc["TotalAmount"] = Convert.ToDecimal(doc["Quantity"]) * Convert.ToDecimal(doc["UnitPrice"]);
doc["StatusText"] = Convert.ToInt32(doc.GetValueOrDefault("Status", -1)) switch
{
    0 => "Pending", 1 => "Processing", 2 => "Complete", _ => "Unknown"
};

if (Convert.ToBoolean(doc.GetValueOrDefault("Disabled", false)))
    return null;

return doc;
```

---

## NuGet Packages

| Package | Purpose |
|:---|:---|
| `Microsoft.Extensions.Hosting` | Worker Service |
| `Microsoft.Data.SqlClient` | SQL Server |
| `MongoDB.Driver` | MongoDB |
| `Elastic.Clients.Elasticsearch` 9.x | ES 9 |
| `Microsoft.Data.Sqlite` | Checkpoint |
| `Microsoft.CodeAnalysis.CSharp.Scripting` | C# Script (.csx) |
| `YamlDotNet` | YAML config |
| `Serilog.Extensions.Hosting` | Logging |
| `Serilog.Sinks.Console` | Console output |
| `System.Threading.Channels` | Pipeline (built-in .NET 8) |

---

## Dockerfile

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:8.0-alpine AS build
WORKDIR /src
COPY src/IndexSync/*.csproj .
RUN dotnet restore
COPY src/IndexSync/ .
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0-alpine
WORKDIR /app
COPY --from=build /app .

VOLUME ["/app/config", "/app/queries", "/app/scripts", "/app/mappings", "/app/data"]
EXPOSE 8080
ENTRYPOINT ["dotnet", "IndexSync.dll"]
```

---

## Verification Plan

### Build
```bash
dotnet build src/IndexSync/IndexSync.csproj
docker build -t indexsync .
```

### Performance Tests
- 50K rows sequential vs concurrent → measure speedup
- Adjust transform_workers (1, 2, 4, 8) → find optimal
- Monitor Channel fill levels → verify backpressure works

### Functional Tests
1. Mapping auto-create on startup
2. SQL Server / MongoDB sync works
3. Script transform produces correct fields
4. Script `return null` skips row
5. Watermark datetime + int64 both work
6. Resume after restart
7. Graceful shutdown: no data loss
8. Add new job without rebuild

### Edge Cases
- Script error → log, skip row, continue
- ES down → retry with backoff, Channel backpressure slows pipeline
- DB connection lost → reconnect, resume from checkpoint
- Channel full → automatic backpressure (no OOM)
