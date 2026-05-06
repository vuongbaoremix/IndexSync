# Hướng Dẫn Viết MongoDB Pipeline

MongoDB pipeline được lưu trong file `.json` và khai báo qua `source.pipeline_file` trong `sync.yaml`.

---

## Hai Chế Độ Đọc Dữ Liệu

IndexSync hỗ trợ 2 `read_mode` cho MongoDB:

| Mode | Config | Placeholder | Cơ chế | Khuyên dùng khi |
|:-----|:-------|:------------|:-------|:----------------|
| **Paginated** | `read_mode: paginated` | `$$watermark_from`, `$$watermark_to`, `$$offset`, `$$limit` | Gọi aggregate nhiều lần, tăng `$skip` | Collection nhỏ, pipeline có `$lookup` phức tạp |
| **Streaming** | `read_mode: streaming` | `$$watermark_from`, `$$watermark_to` | Một lần aggregate, cursor `getMore` | Collection lớn (>100K docs/window) |

> [!IMPORTANT]
> **Luôn tạo index trên cột watermark:**
> ```js
> db.documents.createIndex({ updatedAt: 1 })
> ```

---

## Mode 1: Streaming (Khuyên Dùng)

Pipeline chỉ cần watermark filter, không có `$skip`/`$limit`. MongoDB tự stream kết quả qua cursor.

### Pipeline Cơ Bản

```json
[
  {
    "$match": {
      "updatedAt": {
        "$gt": "$$watermark_from",
        "$lte": "$$watermark_to"
      }
    }
  },
  {
    "$sort": { "updatedAt": 1 }
  }
]
```

Config:
```yaml
source:
  type: "mongodb"
  database: "mydb"
  collection: "documents"
  pipeline_file: "queries/documents.json"
  read_mode: "streaming"
  batch_size: 2000        # = cursor batch size (docs per getMore round-trip)
  watermark:
    column: "updatedAt"
    type: "datetime"
    overlap_seconds: 30
    window_size: 3600     # 1 giờ mỗi cycle
```

### Streaming Có Lookup

```json
[
  {
    "$match": {
      "updatedAt": {
        "$gt": "$$watermark_from",
        "$lte": "$$watermark_to"
      }
    }
  },
  {
    "$lookup": {
      "from": "authors",
      "localField": "authorId",
      "foreignField": "_id",
      "as": "author"
    }
  },
  {
    "$unwind": {
      "path": "$author",
      "preserveNullAndEmptyArrays": true
    }
  },
  {
    "$project": {
      "Id":          { "$toString": "$_id" },
      "Title":       1,
      "AuthorName":  "$author.name",
      "AuthorEmail": "$author.email",
      "UpdatedAt":   "$updatedAt"
    }
  },
  {
    "$sort": { "updatedAt": 1 }
  }
]
```

> [!TIP]
> **Đặt `$match` làm stage đầu tiên** để tận dụng index. `$lookup` sau `$match` chỉ join các document đã lọc — hiệu quả hơn nhiều.

---

## Mode 2: Paginated (Tương Thích Cũ)

Pipeline phải có đủ 4 placeholder. IndexSync gọi aggregate nhiều lần với offset tăng dần.

### Pipeline Cơ Bản

```json
[
  {
    "$match": {
      "updatedAt": {
        "$gt": "$$watermark_from",
        "$lte": "$$watermark_to"
      }
    }
  },
  {
    "$sort": { "updatedAt": 1 }
  },
  {
    "$skip": "$$offset"
  },
  {
    "$limit": "$$limit"
  }
]
```

Config:
```yaml
source:
  read_mode: "paginated"
  batch_size: 5000
```

> [!WARNING]
> `$skip: N` yêu cầu MongoDB quét N document đầu tiên trước khi trả kết quả. Với offset lớn (trang 100, 200...), performance giảm dần. Với collection lớn, dùng **Streaming** thay thế.

---

## Placeholder — Cách Viết Đúng

Các placeholder phải được viết như **giá trị string trong JSON** (có dấu nháy kép). IndexSync thay thế cả dấu nháy kép bằng giá trị BSON tương ứng.

```json
{
  "$match": {
    "updatedAt": {
      "$gt":  "$$watermark_from",
      "$lte": "$$watermark_to"
    }
  }
}
```

Kết quả sau khi thay thế:
```json
{
  "$match": {
    "updatedAt": {
      "$gt":  ISODate("2026-05-01T10:00:00Z"),
      "$lte": ISODate("2026-05-01T11:00:00Z")
    }
  }
}
```

---

## Watermark Kiểu Int64

Dùng khi collection có field số (tự tăng hoặc ID dạng số tăng dần).

### Ví dụ 1: Không giới hạn Window Size (`window_size: 0`)

Khi `window_size: 0`, `$$watermark_to` sẽ là `long.MaxValue`. Trong pipeline chính, bạn chỉ cần dùng `$gt`.

**Pipeline đọc dữ liệu** (`queries/documents.json`):
```json
[
  {
    "$match": {
      "seq": { "$gt": "$$watermark_from" }
    }
  },
  {
    "$sort": { "seq": 1 }
  }
]
```

**Config** (`sync.yaml`):
```yaml
watermark:
  column: "seq"
  type: "int64"
  window_size: 0
```

> [!WARNING]
> Nếu ID không liên tục (có khoảng trống - gaps), hệ thống có thể tưởng đã sync xong và chuyển sang trạng thái sleep. 
> Để khắc phục điều này, hãy dùng cấu hình `max_id_pipeline_file` như ví dụ 2.

### Ví dụ 2: Phân trang theo Window Size và Detect Catch-Up (Khuyên Dùng)

Khi có khoảng trống trong ID, hệ thống cần biết Max ID hiện tại để không bị sleep sai. Bạn cần thêm một file pipeline thứ hai (`max_id_pipeline_file`) và thêm điều kiện `$lte: $$watermark_to` vào pipeline chính để giới hạn số lượng lấy ra mỗi cycle.

**Pipeline đọc dữ liệu** (`queries/documents.json`):
```json
[
  {
    "$match": {
      "seq": {
        "$gt": "$$watermark_from",
        "$lte": "$$watermark_to"
      }
    }
  },
  {
    "$sort": { "seq": 1 }
  }
]
```

**Pipeline lấy Max ID** (`queries/max_seq.json`):
```json
[
  { "$group": { "_id": null, "maxSeq": { "$max": "$seq" } } }
]
```

**Config** (`sync.yaml`):
```yaml
watermark:
  column: "seq"
  type: "int64"
  window_size: 10000          # Đọc tối đa 10k ID mỗi cycle
  initial_watermark: "0"      # Bắt đầu từ ID 0
  max_id_pipeline_file: "queries/max_seq.json" # Rất quan trọng để bypass qua các vùng ID rỗng (gaps)
```

---

## Ví Dụ Pipeline Thực Tế

### Flatten Array (Unnest)

Mỗi document có mảng `items` → tạo nhiều document con:

```json
[
  {
    "$match": {
      "updatedAt": { "$gt": "$$watermark_from", "$lte": "$$watermark_to" }
    }
  },
  {
    "$unwind": "$items"
  },
  {
    "$project": {
      "OrderId":   { "$toString": "$_id" },
      "ItemName":  "$items.name",
      "Quantity":  "$items.qty",
      "Price":     "$items.price",
      "UpdatedAt": "$updatedAt"
    }
  },
  {
    "$sort": { "updatedAt": 1 }
  }
]
```

### Điều Kiện Lọc Thêm

```json
[
  {
    "$match": {
      "status":    { "$in": ["published", "approved"] },
      "isDeleted": false,
      "updatedAt": { "$gt": "$$watermark_from", "$lte": "$$watermark_to" }
    }
  },
  {
    "$sort": { "updatedAt": 1 }
  }
]
```

### Rename Field + Tính Toán

```json
[
  {
    "$match": {
      "updatedAt": { "$gt": "$$watermark_from", "$lte": "$$watermark_to" }
    }
  },
  {
    "$addFields": {
      "FullName":       { "$concat": ["$firstName", " ", "$lastName"] },
      "PriceWithTax":   { "$multiply": ["$price", 1.1] },
      "Id":             { "$toString": "$_id" }
    }
  },
  {
    "$project": {
      "_id":       0,
      "Id":        1,
      "FullName":  1,
      "Email":     1,
      "Price":     "$PriceWithTax",
      "UpdatedAt": "$updatedAt"
    }
  },
  {
    "$sort": { "updatedAt": 1 }
  }
]
```

### Lookup Với Pipeline (Filtered Lookup)

```json
[
  {
    "$match": {
      "updatedAt": { "$gt": "$$watermark_from", "$lte": "$$watermark_to" }
    }
  },
  {
    "$lookup": {
      "from": "categories",
      "let":  { "catId": "$categoryId" },
      "pipeline": [
        { "$match": { "$expr": { "$eq": ["$_id", "$$catId"] } } },
        { "$project": { "name": 1, "slug": 1 } }
      ],
      "as": "category"
    }
  },
  {
    "$project": {
      "Id":           { "$toString": "$_id" },
      "Name":         1,
      "CategoryName": { "$arrayElemAt": ["$category.name", 0] },
      "CategorySlug": { "$arrayElemAt": ["$category.slug", 0] },
      "UpdatedAt":    "$updatedAt"
    }
  },
  {
    "$sort": { "updatedAt": 1 }
  }
]
```

---

## Lưu Ý Về `$project` và Tên Field

IndexSync đọc các field trong document kết quả theo tên **đúng case** (case-sensitive).
Script và config `id_field`, `watermark.column` phải khớp chính xác với tên trong `$project`.

```json
{
  "$project": {
    "Id":        { "$toString": "$_id" },  // ← script dùng doc["Id"]
    "Title":     1,                         // ← script dùng doc["Title"]
    "updatedAt": 1                          // ← watermark.column: "updatedAt"
  }
}
```

> [!WARNING]
> `_id` trong MongoDB là ObjectId — không thể dùng trực tiếp làm ES `_id`. Phải convert sang string:
> ```json
> "Id": { "$toString": "$_id" }
> ```
> Rồi khai báo `target.id_field: "Id"` trong config.

---

## Troubleshooting

| Vấn đề | Nguyên nhân | Cách sửa |
|:-------|:------------|:---------|
| Cursor "treo" lâu (streaming) | Aggregate scan toàn bộ collection | Thêm index, giảm `window_size` |
| `$skip` chậm dần (paginated) | N trang × N docs = O(N²) | Chuyển sang `read_mode: streaming` |
| Field trong script bị `null` | Tên field trong `$project` sai case | Kiểm tra case-sensitive trong `$project` |
| Tên field trùng sau `$lookup` | `$lookup` as name đè lên field gốc | Đổi tên trong `$project` |
| Adaptive window loop liên tục | Timezone parse sai (đã fix) | Đảm bảo dùng phiên bản mới nhất |
