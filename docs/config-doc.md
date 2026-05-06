# Hướng Dẫn Viết Config (`sync.yaml`)

File `config/sync.yaml` là nơi khai báo toàn bộ cấu hình của IndexSync. Không cần rebuild khi thay đổi file này.

---

## Biến Môi Trường (`${VAR}`)

Bất kỳ giá trị nào trong YAML đều có thể tham chiếu biến môi trường bằng syntax `${VAR}`.
Dùng để **không phải ghi trực tiếp** connection string, password, API key vào file config.

### Syntax

| Cú pháp | Ý nghĩa |
|:--------|:--------|
| `${VAR}` | Thay thế bằng giá trị của biến `VAR`. Nếu không tồn tại → giữ nguyên `${VAR}` và log warning |
| `${VAR:-default}` | Thay thế bằng `VAR`, nếu không tồn tại → dùng `default` |

### Ví Dụ

```yaml
elasticsearch:
  username: "${ES_USERNAME}"
  password: "${ES_PASSWORD}"

minio:
  access_key: "${MINIO_ACCESS_KEY}"
  secret_key: "${MINIO_SECRET_KEY}"

jobs:
  - name: "documents"
    source:
      connection_string: "${DB_CONNECTION_STRING}"

log_level: "${LOG_LEVEL:-Information}"    # Mặc định "Information" nếu không set
```

Có thể **lồng nhiều biến** trong một chuỗi:

```yaml
source:
  connection_string: "Server=${DB_HOST};Database=${DB_NAME};User=${DB_USER};Password=${DB_PASS}"
```

### Sử Dụng Với Docker

```bash
docker run -d \
  -e ES_PASSWORD=secret123 \
  -e DB_CONNECTION_STRING="Server=db;Database=mydb;..." \
  -e MINIO_ACCESS_KEY=admin \
  -e MINIO_SECRET_KEY=admin123 \
  -v ./config:/app/config \
  indexsync:latest
```

Hoặc dùng file `.env` với Docker Compose:

```yaml
# docker-compose.yml
services:
  indexsync:
    image: indexsync:latest
    env_file: .env
    volumes:
      - ./config:/app/config
```

```env
# .env (KHÔNG commit file này vào Git)
ES_PASSWORD=secret123
DB_CONNECTION_STRING=Server=db;Database=mydb;User=sa;Password=P@ss;TrustServerCertificate=True
MINIO_ACCESS_KEY=admin
MINIO_SECRET_KEY=admin123
```

> [!CAUTION]
> Thêm `.env` vào `.gitignore` để tránh lộ secret. File `sync.yaml` giờ an toàn để commit vì chỉ chứa placeholder.

### Các Field Nên Dùng Biến Môi Trường

| Section | Field | Ví dụ biến |
|:--------|:------|:-----------|
| `elasticsearch` | `username`, `password` | `${ES_USERNAME}`, `${ES_PASSWORD}` |
| `minio` | `access_key`, `secret_key` | `${MINIO_ACCESS_KEY}`, `${MINIO_SECRET_KEY}` |
| `jobs[].source` | `connection_string` | `${SOURCE_DB_CONNSTR}` |
| `jobs[].target` | `connection_string` | `${TARGET_DB_CONNSTR}` |
| `checkpoint` | `connection_string` | `${CHECKPOINT_CONNSTR:-Data Source=data/checkpoint.db}` |

---

## Cấu Trúc Tổng Quan

```yaml
elasticsearch:   # Kết nối Elasticsearch
checkpoint:      # Lưu tiến độ (SQLite)
health:          # HTTP health check
tika:            # Apache Tika (bóc tách file)
minio:           # MinIO / S3 (lưu trữ file)
log_level:       # Mức log
dev_mode:        # Chế độ thử nghiệm
jobs:            # Danh sách sync job
  - name: ...
```

---

## `elasticsearch` — Kết Nối Elasticsearch

```yaml
elasticsearch:
  urls:
    - "http://elasticsearch:9200"     # Có thể khai báo nhiều node
    - "http://elasticsearch2:9200"
  username: "elastic"                 # Bỏ trống nếu không dùng auth
  password: "changeme"
  max_retries: 3                      # Số lần retry khi bulk fail
  retry_delay_seconds: 5              # Thời gian chờ giữa mỗi retry
  mappings_directory: "mappings"      # Thư mục chứa file mapping JSON
  ignore_ssl_errors: false            # true = bỏ qua SSL cert (CHỈ DÙNG DEV)
```

> [!CAUTION]
> `ignore_ssl_errors: true` chỉ dùng trong môi trường phát triển với self-signed certificate. **Không bao giờ bật trong production.**

---

## `checkpoint` — Lưu Tiến Độ

```yaml
checkpoint:
  connection_string: "Data Source=data/checkpoint.db"
```

SQLite tự tạo file nếu chưa tồn tại. Thư mục `data/` phải tồn tại (hoặc mount volume).

---

## `health` — Health Check

```yaml
health:
  enabled: true
  port: 8080      # Truy cập: http://localhost:8080/health
```

Trả về `{"status":"Healthy"}` khi service đang chạy. Dùng cho Kubernetes liveness probe.

---

## `tika` — Apache Tika (Bóc Tách Văn Bản File)

```yaml
tika:
  url: "http://tika:9998"
```

Cần thiết khi script dùng `tika.ExtractTextAsync(...)` hoặc `minio.GetAndExtractTextAsync(...)`.
Nếu không dùng tính năng bóc tách file, có thể để trống.

---

## `minio` — Object Storage

```yaml
minio:
  endpoint: "minio:9000"             # host:port (không có http://)
  access_key: "minioadmin"
  secret_key: "minioadmin"
  default_bucket: "documents"        # Bucket mặc định nếu script không chỉ định
  use_ssl: false                     # true = dùng HTTPS
  ignore_ssl_errors: false           # true = bỏ qua SSL cert (CHỈ DÙNG DEV)
```

---

## `log_level` — Mức Log

```yaml
log_level: "Information"   # Debug | Information | Warning | Error
```

| Mức | Hiển thị |
|:----|:---------|
| `Debug` | Tất cả log, kể cả server batch detail của MongoDB streaming |
| `Information` | Thông tin cycle, summary, progress (khuyên dùng production) |
| `Warning` | Cảnh báo (SSL bypass, mapping fail...) |
| `Error` | Chỉ lỗi nghiêm trọng |

---

## `dev_mode` — Chế Độ Thử Nghiệm

Dùng để test script mà không ảnh hưởng dữ liệu production.

```yaml
dev_mode:
  enabled: true            # Bật/tắt dev mode
  max_rows: 10             # Giới hạn số dòng đọc mỗi cycle (mỗi job)
  print_sample: 3          # In N document đầu tiên ra console
  print_format: "json"     # "json" (đẹp) hoặc "table" (compact)
  skip_indexing: true      # Không đẩy vào Elasticsearch thật
  skip_checkpoint: true    # Không lưu watermark vào SQLite
  skip_mapping: true       # Không tạo/cập nhật ES mapping
  single_cycle: true       # Chạy 1 cycle rồi thoát
```

> [!TIP]
> Workflow thử nghiệm chuẩn: bật tất cả các `skip_*: true`, đặt `max_rows: 10`, chạy `dotnet run`. Xem output JSON trên console. Khi ổn, tắt `dev_mode.enabled: false`.

---

## `jobs` — Định Nghĩa Sync Job

Mỗi job là một nguồn dữ liệu → một target đích. Có thể có nhiều job, mỗi job có thể ghi vào target khác nhau.

### Cấu Trúc Job Đầy Đủ

```yaml
jobs:
  - name: "documents"               # Tên job — dùng làm key checkpoint, phải duy nhất
    enabled: true                   # false = tắt job này
    run_once: false                 # true = chạy đến khi bắt kịp "now" rồi tự dừng job này

    source:
      type: "sqlserver"             # "sqlserver" | "mongodb"
      connection_string: "Server=db;Database=mydb;User=sa;Password=pass;TrustServerCertificate=True"

      # ── SQL Server ──────────────────────────
      query_file: "queries/documents.sql"

      # ── MongoDB ─────────────────────────────
      # database: "mydb"
      # collection: "documents"
      # pipeline_file: "queries/documents.json"
      # read_mode: "streaming"      # "paginated" (default) | "streaming"

      # ── Watermark ───────────────────────────
      watermark:
        column: "UpdatedTime"       # Tên cột watermark trong kết quả query
        type: "datetime"            # "datetime" | "int64"
        overlap_seconds: 60         # Lùi watermark_from lại Ns để bắt transaction chậm
        window_size: 3600           # Max giây (datetime) hoặc ID range (int64) mỗi cycle. 0 = không giới hạn
        initial_watermark: "2025-01-01T00:00:00Z"  # Điểm bắt đầu lần chạy đầu tiên
        max_id_query_file: ""       # Int64 only (SQL): file query trả về MAX(Id) để detect catch-up
        # max_id_pipeline_file: ""  # Int64 only (MongoDB): file pipeline trả về max Id

      polling_interval_seconds: 5   # Thời gian nghỉ giữa 2 cycle khi đã bắt kịp "now"
      batch_size: 5000              # SQL: FETCH N rows. MongoDB: cursor batch size

    target:
      type: "elasticsearch"          # "elasticsearch" (mặc định) | "mongodb" | "sqlserver"
      index: "documents"            # Tên ES index (khi type=elasticsearch)
      id_field: "Id"                # Cột dùng làm document ID
      mapping_file: "mappings/documents.json"  # File mapping JSON cho index này (tùy chọn)
      routing_field: ""             # ES only: cột dùng làm routing key (join index)

      # ── MongoDB target ───────────────────────
      # connection_string: "mongodb://localhost:27017"
      # database: "targetdb"
      # collection: "synced_data"

      # ── SQL Server target ────────────────────
      # connection_string: "Server=...;Database=TargetDB;..."
      # table: "dbo.Events"
      # insert_if_not_exists: true   # false = chỉ UPDATE, không INSERT row mới

    script_file: "scripts/documents.csx"  # Tùy chọn: bỏ trống nếu không cần transform

    pipeline:
      reader_channel_size: 10000    # Buffer Reader→Transform (docs in memory)
      indexer_channel_size: 5000    # Buffer Transform→Indexer (docs in memory)
      transform_workers: 4          # Số luồng xử lý script song song
      bulk_size: 1000               # Số document mỗi ES bulk request
      max_bulk_bytes: 52428800      # 50MB — flush sớm nếu payload quá lớn (tránh HTTP 413)
      flush_interval_seconds: 5     # Force flush dù chưa đủ bulk_size
```

---

## Chi Tiết Từng Tham Số Quan Trọng

### `run_once` — Chạy Một Lần Rồi Dừng

Khi `run_once: true`, job sẽ chạy liên tục catch-up cho đến khi watermark bắt kịp thời điểm hiện tại
(không còn dữ liệu mới), sau đó **tự dừng job này**. Các job khác vẫn tiếp tục chạy bình thường.

```yaml
jobs:
  - name: "migrate_history"
    run_once: true          # Chạy đến khi bắt kịp "now" → dừng
    source:
      watermark:
        initial_watermark: "2020-01-01"
        window_size: 86400  # 1 ngày/cycle — chạy qua 5 năm rồi dừng

  - name: "realtime_sync"
    run_once: false          # (mặc định) Polling liên tục, không bao giờ dừng
```

| So sánh | `run_once: true` | `dev_mode.single_cycle` |
|:--------|:-----------------|:------------------------|
| Số cycle | N cycles (đến khi catch-up) | Đúng 1 cycle |
| Ảnh hưởng | Chỉ dừng job này | **Shutdown toàn bộ app** |
| Lưu checkpoint | ✅ Có | Tùy `skip_checkpoint` |
| Use case | Migration lịch sử | Debug/test script |

> [!TIP]
> Kết hợp `run_once: true` với `initial_watermark` và `window_size` để migration dữ liệu lịch sử lớn. Sau khi hoàn thành, đổi `run_once: false` để chuyển sang polling liên tục.

### `watermark.type`

| Giá trị | Ý nghĩa | Ví dụ cột |
|:--------|:--------|:----------|
| `datetime` | Cột thời gian cập nhật | `UpdatedAt DATETIME`, `ModifiedTime DATETIME2` |
| `int64` | ID tự tăng hoặc sequence number | `Id BIGINT IDENTITY`, `Sequence BIGINT` |

### `watermark.window_size`

```
window_size: 3600   → mỗi cycle xử lý tối đa 1 giờ
window_size: 86400  → mỗi cycle xử lý tối đa 1 ngày
window_size: 0      → không giới hạn (lấy hết đến hiện tại)
```

> [!WARNING]
> Với collection lớn (>500K docs/giờ), `window_size: 0` có thể gây query timeout hoặc OOM.
> Khuyên dùng `window_size: 3600` làm điểm bắt đầu, sau đó tune theo performance thực tế.

### `watermark.initial_watermark`

Chỉ có hiệu lực lần chạy đầu tiên (chưa có checkpoint trong SQLite).

```yaml
# DateTime: ISO 8601 string
initial_watermark: "2025-01-01T00:00:00Z"

# Int64: số nguyên dạng string
initial_watermark: "100000"
```

### `max_id_query_file` / `max_id_pipeline_file` — Int64 Catch-Up Detection

Khi watermark type là `datetime`, hệ thống so sánh watermark với `DateTime.UtcNow` để biết đã sync hết chưa.
Với `int64`, **không có khái niệm "now"** — nếu ID không liên tục (có gaps), window trượt qua vùng trống
sẽ trả về 0 rows và hệ thống **sleep sai** mặc dù vẫn còn dữ liệu phía sau.

Cấu hình `max_id_query_file` (SQL Server) hoặc `max_id_pipeline_file` (MongoDB) để hệ thống query
**max ID hiện tại** từ source database. Kết quả được **cache 30 giây** để tránh query quá nhiều.

```yaml
# SQL Server
watermark:
  type: "int64"
  column: "Id"
  window_size: 10000
  max_id_query_file: "queries/max_id.sql"
```

Ví dụ file `queries/max_id.sql`:
```sql
SELECT MAX(Id) FROM dbo.Messages
```

```yaml
# MongoDB
watermark:
  type: "int64"
  column: "seq"
  window_size: 10000
  max_id_pipeline_file: "queries/max_seq.json"
```

Ví dụ file `queries/max_seq.json`:
```json
[
  { "$group": { "_id": null, "maxSeq": { "$max": "$seq" } } }
]
```

> [!TIP]
> Nếu không cấu hình `max_id_query_file` / `max_id_pipeline_file`, Int64 watermark sẽ hoạt động
> như trước (không detect catch-up, sleep ngay khi gặp empty cycle).
> **Khuyên dùng** cấu hình để tận dụng adaptive window expansion qua khoảng trống ID.

### `read_mode` (chỉ MongoDB)

```yaml
read_mode: "paginated"   # pipeline phải có $$offset, $$limit — xem query-mongodb-doc.md
read_mode: "streaming"   # pipeline chỉ cần $$watermark_from, $$watermark_to — khuyên dùng
```

### `target.type`

| Giá trị | Đích | Upsert strategy |
|:--------|:-----|:----------------|
| `elasticsearch` | ES `_bulk` API | Mặc định ghi đè toàn bộ document. Dùng `write_mode: "update"` để partial update |
| `mongodb` | MongoDB `BulkWrite` + `$set` | **Partial update** — chỉ set field có trong document |
| `sqlserver` | SQL Server `MERGE` | Update column có trong batch, tùy chọn INSERT |

### `write_mode` (Elasticsearch Partial Update)

Mặc định Elasticsearch dùng action `index` — **ghi đè toàn bộ document**. Khi nhiều job cùng ghi vào chung 1 index
với cùng `_id`, job chạy sau sẽ xóa mất field của job chạy trước.

Cấu hình `write_mode: "update"` để dùng action `update` với `doc_as_upsert: true` — chỉ **merge các field có
trong document**, giữ nguyên field cũ.

```yaml
write_mode: "index"    # (mặc định) Ghi đè toàn bộ document theo _id
write_mode: "update"   # Partial update — chỉ set field có, không xóa field cũ
```

#### Ví dụ: 2 Job Ghi Chung 1 Index

```yaml
jobs:
  # Job 1: Index nội dung tin nhắn
  - name: "message_content"
    source:
      type: "mongodb"
      # ... query lấy Id + Content
    target:
      index: "messages"
      id_field: "Id"
      write_mode: "update"      # ← Không xóa attachment_content

  # Job 2: Index nội dung attachment
  - name: "message_attachment"
    source:
      type: "mongodb"
      # ... query lấy Id + AttachmentContent
    target:
      index: "messages"
      id_field: "Id"
      write_mode: "update"      # ← Không xóa content
```

Kết quả trên ES (bất kể job nào chạy trước):
```json
{
  "Id": "123",
  "content": "Xin chào",
  "attachment_content": "Nội dung file đính kèm..."
}
```

> [!TIP]
> `write_mode: "update"` chỉ có tác dụng với target **Elasticsearch**. MongoDB đã luôn dùng `$set` (partial update),
> SQL Server dùng MERGE (update column có trong batch). Cả hai đều không bị ảnh hưởng bởi cấu hình này.

> [!WARNING]
> `write_mode: "update"` **yêu cầu `id_field` phải có giá trị hợp lệ** trên mọi document. Nếu document không có
> `_id`, ES sẽ trả về lỗi vì action `update` không hỗ trợ auto-generate ID.

### `mapping_file` (Elasticsearch Mapping)

Có **2 cách** cấu hình mapping cho index Elasticsearch:

#### Cách 1: Per-job `mapping_file` (khuyên dùng)

Chỉ định file mapping cụ thể cho từng job. **Index name và file name hoàn toàn độc lập.**

```yaml
target:
  index: "my_custom_index"                      # Tên index trên ES
  mapping_file: "mappings/shared_mapping.json"   # File mapping (tên file khác index)
```

Ưu điểm:
- Nhiều job có thể dùng cùng 1 file mapping với tên index khác nhau
- Tên file không bị ràng buộc phải trùng tên index
- Rõ ràng, dễ kiểm soát

#### Cách 2: Global `mappings_directory` (tự động scan)

Hệ thống tự quét thư mục `elasticsearch.mappings_directory`, mỗi file `.json` → tên index = tên file.

```yaml
elasticsearch:
  mappings_directory: "mappings"   # File mappings/orders.json → index "orders"
```

> [!IMPORTANT]
> **Thứ tự ưu tiên**: Per-job `mapping_file` được apply **trước**. Nếu index đã được apply qua per-job, thư mục global sẽ **bỏ qua** index đó (không apply lại).

#### Ví dụ kết hợp

```yaml
elasticsearch:
  mappings_directory: "mappings"    # Chứa: products.json, categories.json

jobs:
  - name: "documents"
    target:
      index: "documents_v2"                    # Index tên khác file mapping
      mapping_file: "mappings/documents.json"  # Chỉ định rõ file

  - name: "products"
    target:
      index: "products"       # Không có mapping_file → dùng mappings/products.json (auto)
```

### `routing_field` (Elasticsearch Join Index)

Dùng khi index có cấu trúc parent-child (join field). Field này bị xóa khỏi document trước khi index.
Bị bỏ qua khi target không phải ES.

```yaml
target:
  index: "orders"
  id_field: "Id"
  routing_field: "ParentId"   # Giá trị của ParentId sẽ dùng làm routing key
```

### `index` — Index Pattern (Dynamic Index Name)

Ngoài tên index cố định (ví dụ: `"messages"`), bạn có thể dùng **index pattern** để tên index được tính toán
**động** dựa trên nội dung của từng document. Cú pháp: `{FieldName}` hoặc `{FieldName:format}`.

#### Cú Pháp Pattern

| Pattern | Document | Kết quả |
|:--------|:---------|:--------|
| `messages-{Timestamp:yyyy.MM}` | `{"Timestamp": "2026-05-06T10:00:00Z"}` | `messages-2026.05` |
| `messages-{Timestamp:yyyy.MM.dd}` | `{"Timestamp": "2026-05-06T10:00:00Z"}` | `messages-2026.05.06` |
| `logs-{AppId}` | `{"AppId": 42}` | `logs-42` |
| `data-{Region}-{Year}` | `{"Region": "vn", "Year": 2026}` | `data-vn-2026` |

#### Ví dụ: Monthly Partitioning

```yaml
jobs:
  - name: "messages"
    source:
      watermark:
        column: "Timestamp"
        type: "datetime"
    target:
      index: "messages-{Timestamp:yyyy.MM}"     # → messages-2026.01, messages-2026.02, ...
      id_field: "Id"
      mapping_file: "mappings/messages.json"    # Tự động tạo Index Template
```

#### Mapping và Index Template

Khi `index` chứa pattern (`{...}`), hệ thống **tự động tạo Elasticsearch Index Template** thay vì tạo index trực tiếp.
Template sẽ apply settings + mappings cho **tất cả index mới** khớp pattern.

Ví dụ: pattern `messages-{Timestamp:yyyy.MM}` sẽ tạo template match `messages-*`.
Khi ES nhận document đầu tiên cho `messages-2026.05`, index được tạo tự động với mapping đúng.

> [!TIP]
> **`FieldName` phải khớp chính xác** (case-sensitive) với tên field trong document sau khi transform.
> Nếu script C# đã đổi tên field, hãy dùng tên mới trong pattern.

> [!WARNING]
> Index pattern **chỉ hỗ trợ target Elasticsearch**. Không áp dụng cho MongoDB hoặc SQL Server target.

### `insert_if_not_exists` (SQL Server Target)

Chỉ có tác dụng khi `target.type: "sqlserver"`.

```yaml
insert_if_not_exists: true    # (mặc định) — MERGE: UPDATE nếu có, INSERT nếu chưa có
insert_if_not_exists: false   # MERGE: chỉ UPDATE row đã tồn tại, bỏ qua row mới
```

### `pipeline.max_bulk_bytes`

Indexer flush sớm khi tổng byte của batch vượt ngưỡng này (dù chưa đủ `bulk_size`).
Mặc định 50MB — an toàn dưới giới hạn 100MB của ES.

```yaml
max_bulk_bytes: 52428800    # 50 MB (mặc định)
max_bulk_bytes: 10485760    # 10 MB (nếu document rất lớn, vẫn bị 413)
```

### `transform_workers`

Số luồng xử lý script song song. Script chạy **async** nên tăng workers giúp khi script có I/O (tải file, gọi API).

```yaml
transform_workers: 1    # Script không có I/O, hoặc cần xử lý tuần tự
transform_workers: 4    # Phù hợp khi script tải file từ MinIO (mặc định)
transform_workers: 8    # Khi Tika/MinIO có thể handle nhiều request song song
```

---

## Ví Dụ Config Hoàn Chỉnh

### SQL Server + Script Đơn Giản

```yaml
elasticsearch:
  urls: ["http://localhost:9200"]

checkpoint:
  connection_string: "Data Source=data/checkpoint.db"

log_level: "Information"

jobs:
  - name: "products"
    enabled: true
    source:
      type: "sqlserver"
      connection_string: "Server=localhost;Database=shop;User=sa;Password=P@ss;TrustServerCertificate=True"
      query_file: "queries/products.sql"
      watermark:
        column: "UpdatedTime"
        type: "datetime"
        overlap_seconds: 60
        window_size: 3600
        initial_watermark: "2025-01-01"
      polling_interval_seconds: 10
      batch_size: 5000
    target:
      index: "products"
      id_field: "ProductId"
    script_file: "scripts/products.csx"
    pipeline:
      transform_workers: 2
      bulk_size: 1000
```

### MongoDB Streaming → Elasticsearch

```yaml
elasticsearch:
  urls: ["https://es.internal:9200"]
  username: "elastic"
  password: "secret"
  ignore_ssl_errors: true

tika:
  url: "http://tika:9998"

minio:
  endpoint: "minio.internal:9000"
  access_key: "minioadmin"
  secret_key: "minioadmin"
  default_bucket: "documents"
  use_ssl: true
  ignore_ssl_errors: true

jobs:
  - name: "documents"
    enabled: true
    source:
      type: "mongodb"
      connection_string: "mongodb://user:pass@mongo:27017"
      database: "filestore"
      collection: "documents"
      pipeline_file: "queries/documents.json"
      read_mode: "streaming"
      watermark:
        column: "updatedAt"
        type: "datetime"
        overlap_seconds: 30
        window_size: 3600
        initial_watermark: "2025-06-01T00:00:00Z"
      polling_interval_seconds: 5
      batch_size: 2000
    target:
      index: "documents"
      id_field: "Id"
    script_file: "scripts/documents.csx"
    pipeline:
      transform_workers: 8
      bulk_size: 500
      max_bulk_bytes: 20971520    # 20MB — document lớn (PDF)
      flush_interval_seconds: 3
```

### SQL Server → MongoDB Target (Partial Update)

```yaml
elasticsearch:
  urls: ["http://localhost:9200"]    # Giữ cho backward compat, không dùng

jobs:
  - name: "sync_orders_to_mongo"
    enabled: true
    source:
      type: "sqlserver"
      connection_string: "Server=db;Database=Orders;User=sa;Password=P@ss;TrustServerCertificate=True"
      query_file: "queries/orders.sql"
      watermark:
        column: "UpdatedTime"
        type: "datetime"
        overlap_seconds: 60
        window_size: 3600
      polling_interval_seconds: 5
      batch_size: 5000
    target:
      type: "mongodb"
      connection_string: "mongodb://localhost:27017"
      database: "warehouse"
      collection: "orders"
      id_field: "OrderId"
    script_file: "scripts/orders.csx"
```

> [!NOTE]
> MongoDB target dùng **partial update** (`$set`): chỉ update các field có trong document output, không ghi đè toàn bộ document.

### MongoDB → SQL Server Target (Update Only)

```yaml
elasticsearch:
  urls: ["http://localhost:9200"]

jobs:
  - name: "sync_events_to_sql"
    enabled: true
    source:
      type: "mongodb"
      connection_string: "mongodb://localhost:27017"
      database: "eventstore"
      collection: "events"
      pipeline_file: "queries/events.json"
      read_mode: "streaming"
      watermark:
        column: "updatedAt"
        type: "datetime"
        overlap_seconds: 30
      polling_interval_seconds: 10
      batch_size: 2000
    target:
      type: "sqlserver"
      connection_string: "Server=db;Database=Analytics;User=sa;Password=P@ss;TrustServerCertificate=True"
      table: "dbo.Events"
      id_field: "EventId"
      insert_if_not_exists: false    # Chỉ UPDATE, không INSERT row mới
```

> [!IMPORTANT]
> SQL Server target yêu cầu **bảng phải tồn tại trước**. IndexSync không tự tạo bảng.
> Column mapping tự động: key trong Dictionary output = tên column trong bảng.
