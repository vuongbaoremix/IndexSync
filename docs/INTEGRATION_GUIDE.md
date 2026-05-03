# Hướng Dẫn Tích Hợp IndexSync

IndexSync hoạt động theo 3 bước:
1. **Reader** — Chạy SQL hoặc MongoDB pipeline để lấy dữ liệu
2. **Transform** — Chạy C# script trên từng dòng để biến đổi/làm phong phú dữ liệu
3. **Indexer** — Đẩy vào đích: Elasticsearch, MongoDB, hoặc SQL Server

Xem tài liệu chi tiết trong thư mục `docs/`:

| File | Nội dung |
|:-----|:---------|
| [config-doc.md](config-doc.md) | Hướng dẫn viết file `sync.yaml` đầy đủ |
| [query-sqlserver-doc.md](query-sqlserver-doc.md) | Hướng dẫn viết SQL Server query |
| [query-mongodb-doc.md](query-mongodb-doc.md) | Hướng dẫn viết MongoDB pipeline |
| [script-doc.md](script-doc.md) | Hướng dẫn viết C# script (globals, helpers, ví dụ mẫu) |

---

## Bắt Đầu Nhanh (Quick Start)

### Bước 1 — Tạo file query

**SQL Server** — Lưu vào `queries/mydata.sql`:
```sql
SELECT d.Id, d.Title, d.UpdatedTime
FROM Documents d WITH(NOLOCK)
WHERE d.UpdatedTime > @watermark_from
  AND d.UpdatedTime <= @watermark_to
ORDER BY d.UpdatedTime ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

**MongoDB** — Lưu vào `queries/mydata.json` (Streaming mode, khuyên dùng):
```json
[
  { "$match": { "updatedAt": { "$gt": "$$watermark_from", "$lte": "$$watermark_to" } } },
  { "$sort": { "updatedAt": 1 } }
]
```

### Bước 2 — Tạo script (nếu cần)

Lưu vào `scripts/mydata.csx`:
```csharp
// Thêm trường, đổi tên cột, bóc tách file PDF...
doc["IndexedAt"] = DateTime.UtcNow;
return doc;
```

### Bước 3 — Tạo mapping ES (tùy chọn)

Lưu vào `mappings/mydata.json`:
```json
{
  "settings": { "number_of_shards": 1 },
  "mappings": {
    "properties": {
      "Id":    { "type": "keyword" },
      "Title": { "type": "text" },
      "UpdatedTime": { "type": "date" }
    }
  }
}
```

### Bước 4 — Khai báo job trong `config/sync.yaml`

```yaml
jobs:
  - name: "mydata"
    enabled: true
    source:
      type: "sqlserver"           # hoặc "mongodb"
      connection_string: "Server=...;Database=...;..."
      query_file: "queries/mydata.sql"
      watermark:
        column: "UpdatedTime"
        type: "datetime"
        overlap_seconds: 60
        window_size: 3600         # xử lý từng giờ một
      polling_interval_seconds: 5
      batch_size: 5000
    target:
      type: "elasticsearch"          # hoặc "mongodb", "sqlserver"
      index: "mydata"
      id_field: "Id"
    script_file: "scripts/mydata.csx"
```

### Bước 5 — Chạy thử với Dev Mode

Thêm vào đầu `sync.yaml` để test không ảnh hưởng production:
```yaml
dev_mode:
  enabled: true
  max_rows: 10          # Chỉ đọc 10 dòng
  print_sample: 3       # In 3 kết quả đầu ra console
  skip_indexing: true   # Không đẩy vào ES thật
  skip_checkpoint: true # Không lưu watermark
  single_cycle: true    # Chạy 1 lần rồi thoát
```

Chạy: `dotnet run --project src/IndexSync`

---

## Kiến Trúc Pipeline

```
SQL/MongoDB ──► [Reader] ──► Channel A ──► [Transform × N] ──► Channel B ──► [Indexer] ──► ES / MongoDB / SQL Server
                                                  ▲
                                             .csx script
```

- **Backpressure**: Channel bounded — nếu ES chậm, upstream tự giảm tốc
- **Concurrency**: Reader (1) + Transform (N workers) + Indexer (1) chạy song song
- **Watermark**: Mỗi cycle, Reader chỉ lấy dữ liệu trong cửa sổ thời gian, sau đó lưu checkpoint
- **Adaptive window**: Khi catchup historical data, window tự expand đến 32x để bỏ qua khoảng trống nhanh hơn

---

## Các Khái Niệm Quan Trọng

### Watermark

Watermark là cột đánh dấu tiến độ — phải **luôn tăng dần** (thường là `UpdatedTime` hoặc `Id` tự tăng).

| Loại | Ví dụ | Checkpoint lưu |
|:-----|:------|:---------------|
| `datetime` | `UpdatedTime DATETIME` | `watermark_to` (thời điểm kết thúc window) |
| `int64` | `Id BIGINT IDENTITY` | Giá trị watermark lớn nhất tìm thấy trong batch |

### Window Size

`window_size` giới hạn dữ liệu mỗi cycle:
- `window_size: 3600` → mỗi cycle xử lý tối đa 1 giờ dữ liệu
- `window_size: 0` → không giới hạn (lấy hết đến "now")
- Khuyên dùng `window_size` khi collection lớn để tránh query timeout

### Overlap Buffer

`overlap_seconds: 60` → mỗi cycle `watermark_from` được lùi lại 60s so với checkpoint.
Mục đích: bắt những transaction commit chậm, tránh mất dữ liệu.
ES upsert theo `_id` nên các dòng trùng sẽ tự ghi đè — không bị duplicate.
MongoDB target dùng `$set` partial update, SQL Server dùng `MERGE` — cũng tự xử lý trùng lặp.

---

## Xử Lý Lỗi Thường Gặp

| Lỗi | Nguyên nhân | Cách sửa |
|:----|:------------|:---------|
| HTTP 413 Request Entity Too Large | Bulk request > 100MB | Giảm `bulk_size` hoặc `max_bulk_bytes` |
| Script compile error | Sai cú pháp C# | Xem log — có số dòng + cột cụ thể |
| Script runtime error | Lỗi lúc chạy (null ref, cast fail...) | Xem log — có code context ±2 dòng |
| MongoDB cursor timeout | Pipeline chạy quá lâu | Dùng `read_mode: streaming`, thêm index |
| MinIO NullReferenceException | SSL cert không tin tưởng | Bật `ignore_ssl_errors: true` (dev only) |
| Adaptive window loop | Watermark timezone parse sai | Đã fix — dùng DateTimeOffset |
