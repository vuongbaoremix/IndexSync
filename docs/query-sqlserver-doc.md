# Hướng Dẫn Viết SQL Server Query

Query SQL Server được lưu trong file `.sql` và khai báo qua `source.query_file` trong `sync.yaml`.

---

## Nguyên Tắc Cơ Bản

IndexSync cung cấp **4 tham số** vào query của bạn:

| Tham số | Ý nghĩa | Kiểu |
|:--------|:--------|:-----|
| `@watermark_from` | Mốc bắt đầu (exclusive `>`) | Giá trị watermark (datetime hoặc số) |
| `@watermark_to` | Mốc kết thúc (inclusive `<=`) | Giá trị watermark |
| `@offset` | Vị trí phân trang (0, 5000, 10000…) | `int` |
| `@fetch` | Số dòng mỗi trang (`= batch_size`) | `int` |

**Bạn phải tự viết** `WHERE`, `ORDER BY`, `OFFSET/FETCH` dùng 4 tham số này.

> [!IMPORTANT]
> **Luôn tạo index trên cột watermark:**
> ```sql
> CREATE NONCLUSTERED INDEX IX_Documents_UpdatedTime ON Documents(UpdatedTime ASC);
> ```
> Không có index → full table scan → chậm kinh khủng với bảng lớn.

---

## Query Cơ Bản — Watermark DateTime

```sql
-- queries/documents.sql
SELECT
    d.Id,
    d.Title,
    d.FilePath,
    d.UpdatedTime
FROM Documents d WITH(NOLOCK)
WHERE d.UpdatedTime > @watermark_from
  AND d.UpdatedTime <= @watermark_to
ORDER BY d.UpdatedTime ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

Khai báo config tương ứng:
```yaml
source:
  type: "sqlserver"
  query_file: "queries/documents.sql"
  batch_size: 5000
  watermark:
    column: "UpdatedTime"
    type: "datetime"
    overlap_seconds: 60
    window_size: 3600
```

---

## Query Cơ Bản — Watermark Int64 (ID Tự Tăng)

Dùng khi bảng có cột `Id BIGINT IDENTITY` — không cần `@watermark_to`:

```sql
-- queries/products.sql
SELECT
    p.Id,
    p.ProductName,
    p.Price,
    p.CategoryId
FROM Products p WITH(NOLOCK)
WHERE p.Id > @watermark_from
ORDER BY p.Id ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

Config:
```yaml
watermark:
  column: "Id"
  type: "int64"
  overlap_seconds: 0    # Không cần overlap với int64
```

---

## Query Có JOIN

```sql
-- queries/orders.sql
SELECT
    o.Id          AS OrderId,
    o.OrderCode,
    o.TotalAmount,
    o.Status,
    o.UpdatedTime,
    c.FullName    AS CustomerName,
    c.Email       AS CustomerEmail,
    c.Phone       AS CustomerPhone
FROM Orders o WITH(NOLOCK)
INNER JOIN Customers c WITH(NOLOCK) ON o.CustomerId = c.Id
WHERE o.UpdatedTime > @watermark_from
  AND o.UpdatedTime <= @watermark_to
ORDER BY o.UpdatedTime ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

> [!WARNING]
> **Tránh tên cột trùng khi JOIN.** Nếu cả `Orders` và `Customers` đều có cột `Id`, phải đặt alias:
> ```sql
> o.Id AS OrderId,
> c.Id AS CustomerId
> ```
> Tuyệt đối không dùng `SELECT *` khi có JOIN.

---

## Query Có Lọc Thêm (Filter)

Kết hợp điều kiện watermark với filter nghiệp vụ:

```sql
-- queries/active_users.sql
SELECT
    u.Id,
    u.Username,
    u.Email,
    u.Role,
    u.UpdatedTime
FROM Users u WITH(NOLOCK)
WHERE u.IsDeleted = 0           -- Chỉ lấy user chưa xóa
  AND u.Status = 'Active'       -- Chỉ lấy user đang active
  AND u.UpdatedTime > @watermark_from
  AND u.UpdatedTime <= @watermark_to
ORDER BY u.UpdatedTime ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

---

## Query Có Subquery / CTE

```sql
-- queries/documents_with_tags.sql
WITH DocTags AS (
    SELECT
        dt.DocumentId,
        STRING_AGG(t.Name, ', ') AS Tags
    FROM DocumentTags dt
    INNER JOIN Tags t ON dt.TagId = t.Id
    GROUP BY dt.DocumentId
)
SELECT
    d.Id,
    d.Title,
    d.Content,
    d.UpdatedTime,
    ISNULL(dt.Tags, '') AS Tags
FROM Documents d WITH(NOLOCK)
LEFT JOIN DocTags dt ON d.Id = dt.DocumentId
WHERE d.UpdatedTime > @watermark_from
  AND d.UpdatedTime <= @watermark_to
ORDER BY d.UpdatedTime ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

---

## Query Tổng Hợp (Aggregation)

```sql
-- queries/daily_sales.sql
SELECT
    CAST(o.CreatedDate AS DATE)   AS SaleDate,
    o.CategoryId,
    COUNT(*)                      AS OrderCount,
    SUM(o.TotalAmount)            AS Revenue,
    MAX(o.UpdatedTime)            AS UpdatedTime   -- ← dùng làm watermark
FROM Orders o WITH(NOLOCK)
WHERE o.UpdatedTime > @watermark_from
  AND o.UpdatedTime <= @watermark_to
GROUP BY CAST(o.CreatedDate AS DATE), o.CategoryId
ORDER BY MAX(o.UpdatedTime) ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

> [!NOTE]
> Khi dùng aggregation, `ORDER BY` phải dùng aggregate expression (`MAX(...)`) chứ không dùng cột không có trong GROUP BY.

---

## Quy Tắc Và Best Practices

### ✅ Luôn làm

```sql
-- 1. WITH(NOLOCK) cho mọi bảng trong FROM và JOIN
FROM Orders o WITH(NOLOCK)
INNER JOIN Customers c WITH(NOLOCK) ON ...

-- 2. ORDER BY cột watermark ASC (để phân trang đúng thứ tự)
ORDER BY o.UpdatedTime ASC

-- 3. OPTION(RECOMPILE) để SQL Server tạo execution plan tối ưu cho params
OPTION(RECOMPILE)

-- 4. Alias rõ ràng khi JOIN nhiều bảng
SELECT o.Id AS OrderId, c.Id AS CustomerId
```

### ❌ Không làm

```sql
-- 1. Không dùng SELECT *
SELECT * FROM Documents  -- ❌

-- 2. Không bỏ ORDER BY
-- Không có ORDER BY → OFFSET/FETCH có thể trả kết quả không nhất quán

-- 3. Không bỏ OFFSET/FETCH
-- Không có phân trang → IndexSync không biết khi nào dừng

-- 4. Không để watermark filter ngoài WHERE
-- WHERE ở đây là bắt buộc, không thể dùng HAVING thay thế
```

---

## Xử Lý Null và Giá Trị Đặc Biệt

```sql
SELECT
    d.Id,
    ISNULL(d.Title, '')                           AS Title,      -- Null → chuỗi rỗng
    ISNULL(d.Price, 0)                            AS Price,      -- Null → 0
    CONVERT(NVARCHAR(MAX), d.JsonData)            AS JsonData,   -- Convert JSON sang string
    FORMAT(d.UpdatedTime, 'yyyy-MM-ddTHH:mm:ssZ') AS UpdatedTime -- Format datetime
FROM Documents d WITH(NOLOCK)
WHERE d.UpdatedTime > @watermark_from
  AND d.UpdatedTime <= @watermark_to
ORDER BY d.UpdatedTime ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
```

---

## Troubleshooting

| Vấn đề | Nguyên nhân | Cách sửa |
|:-------|:------------|:---------|
| Query rất chậm | Thiếu index trên cột watermark | `CREATE INDEX IX_... ON Table(WatermarkCol ASC)` |
| Dữ liệu bị duplicate | `overlap_seconds` quá lớn | Giảm `overlap_seconds`, script phải idempotent |
| Bỏ sót dữ liệu | `overlap_seconds` quá nhỏ | Tăng `overlap_seconds` lên 120s |
| Timeout khi catchup | `window_size` quá lớn | Giảm `window_size` (vd: từ 0 xuống 3600) |
| Tên cột không đúng trong script | Alias trong SQL khác tên dùng trong script | Đặt alias khớp với tên field script dùng |
