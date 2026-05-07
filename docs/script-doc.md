# Hướng Dẫn Viết C# Script (`.csx`)

Script được lưu trong file `.csx` và khai báo qua `script_file` trong `sync.yaml`.
Script chạy **trên từng dòng dữ liệu** (một row từ SQL hoặc MongoDB document).

> [!NOTE]
> Script không có IDE autocomplete. Tài liệu này liệt kê **toàn bộ** các hàm và biến có sẵn để bạn copy-paste mà không cần tìm kiếm thêm.

---

## Cấu Trúc Script

```csharp
// Không cần using — tất cả namespace đã được import sẵn
// Không cần khai báo class hay method

// Viết code trực tiếp, có thể dùng async/await
var title = doc["Title"]?.ToString();

doc["Processed"] = true;

return doc;   // Trả về document để index vào ES
```

**Giá trị return:**
| Return | Kết quả |
|:-------|:--------|
| `return doc;` | Index document hiện tại |
| `return newDoc;` | Index document khác (tự tạo) |
| `return list;` | Index nhiều document (1 row → N docs) |
| `return null;` | Bỏ qua row này, không index |

---

## Namespace Đã Import Sẵn

Không cần viết `using`. Các namespace sau **luôn có sẵn**:

```
System
System.Linq
System.Collections.Generic
System.Text
System.Text.Json
System.IO
System.Net.Http
System.Globalization
System.Threading.Tasks
```

---

## Biến Toàn Cục (Globals)

### `doc` — Dữ Liệu Dòng Hiện Tại

`doc` là `Dictionary<string, object?>` chứa tất cả cột từ SQL/MongoDB.

```csharp
// ── Đọc giá trị ──────────────────────────────────────────────

// Cách an toàn nhất (không bao giờ throw)
var title = doc.GetValueOrDefault("Title")?.ToString();
var id    = doc.GetValueOrDefault("Id")?.ToString();

// Cách nhanh (throw KeyNotFoundException nếu không có key)
var name = doc["Name"]?.ToString();

// Chuyển kiểu
var price   = Convert.ToDecimal(doc.GetValueOrDefault("Price") ?? 0);
var count   = Convert.ToInt32(doc.GetValueOrDefault("Count") ?? 0);
var updated = Convert.ToDateTime(doc.GetValueOrDefault("UpdatedTime") ?? DateTime.MinValue);
var isActive = Convert.ToBoolean(doc.GetValueOrDefault("IsActive") ?? false);

// ── Ghi giá trị ──────────────────────────────────────────────
doc["NewField"]    = "giá trị mới";
doc["Price"]       = 99.99m;          // Ghi đè cột cũ
doc["Tags"]        = new[] { "a", "b" };   // Array
doc["Metadata"]    = new Dictionary<string, object?> { ["key"] = "val" };  // Object lồng

// ── Xóa field ────────────────────────────────────────────────
doc.Remove("SensitiveData");

// ── Kiểm tra key ─────────────────────────────────────────────
if (doc.ContainsKey("FilePath") && doc["FilePath"] != null) { ... }
```

### `http` — HttpClient

```csharp
// Tải file từ URL
byte[] bytes = await http.GetByteArrayAsync("https://example.com/file.pdf");

// Tải text từ URL
string html = await http.GetStringAsync("https://api.example.com/data");

// POST JSON
var content  = new StringContent("{\"key\":\"val\"}", Encoding.UTF8, "application/json");
var response = await http.PostAsync("https://api.example.com/endpoint", content);
var result   = await response.Content.ReadAsStringAsync();
```

### `minio` — MinIO / S3 Object Storage

```csharp
// Tải file dưới dạng byte[]
byte[] bytes = await minio.GetBytesAsync("folder/document.pdf");
byte[] bytes = await minio.GetBytesAsync("folder/document.pdf", "other-bucket");  // bucket khác

// Tải file dưới dạng Stream (tiết kiệm RAM hơn)
using var stream = await minio.GetStreamAsync("folder/document.pdf");

// Tải + bóc tách text (khuyên dùng, xử lý trong 1 lần)
string text = await minio.GetAndExtractTextAsync("folder/document.pdf", tika);
string text = await minio.GetAndExtractTextAsync("folder/document.pdf", tika, "other-bucket");

// Kiểm tra file có tồn tại không
bool exists = await minio.ExistsAsync("folder/document.pdf");

// Tạo URL tạm thời (pre-signed, mặc định 1 giờ)
string url = await minio.GetPresignedUrlAsync("folder/document.pdf");
string url = await minio.GetPresignedUrlAsync("folder/document.pdf", expirySeconds: 7200);  // 2 giờ

// Upload file
await minio.UploadAsync("output/result.txt", Encoding.UTF8.GetBytes("content"));
await minio.UploadAsync("output/result.txt", bytes, "target-bucket");
```

### `tika` — Bóc Tách Text Từ File

Hỗ trợ PDF, Word (.docx), Excel (.xlsx), PowerPoint, ảnh (OCR), HTML, v.v.

```csharp
// Từ byte[]
string text = await tika.ExtractTextAsync(fileBytes);
string text = await tika.ExtractTextAsync(fileBytes, "application/pdf");  // chỉ định MIME type

// Từ Stream
string text = await tika.ExtractTextAsync(stream);

// Từ URL (tải + bóc tách trong 1 lần)
string text = await tika.ExtractFromUrlAsync("https://example.com/document.pdf");
```

### `log` — Ghi Log

```csharp
log("Đang xử lý: " + doc["Id"]);
log($"File size: {bytes.Length} bytes");
```

Log xuất hiện ở mức `Information` trong console/Serilog.

### `mongodb` — MongoDB Client (Optional)

Cấu hình trong `sync.yaml`:
```yaml
script_mongodb:
  connection_string: "${SCRIPT_MONGO_URI}"
  database: "mydb"
```

> [!NOTE]
> Nếu **không cấu hình** `script_mongodb`, biến `mongodb` trong script sẽ là `null`.
> Luôn kiểm tra `mongodb != null` trước khi sử dụng.

```csharp
// ── Tìm document theo filter ─────────────────────────────────
var accounts = await mongodb.FindAsync("account", "{\"CategoryID\": 5}", limit: 50);

// ── Tìm 1 document ──────────────────────────────────────────
var category = await mongodb.FindOneAsync("category", $"{{\"_id\": {doc["CategoryID"]}}}");
if (category != null)
    doc["CategoryName"] = category["Name"];

// ── Chạy aggregation pipeline ────────────────────────────────
var stats = await mongodb.AggregateAsync("message",
    "[{\"$group\": {\"_id\": \"$AccountID\", \"count\": {\"$sum\": 1}}}]",
    limit: 100);

// ── Đếm document ────────────────────────────────────────────
long total = await mongodb.CountAsync("message", "{\"AccountID\": 123}");
```

### `sqlserver` — SQL Server Client (Optional)

Cấu hình trong `sync.yaml`:
```yaml
script_sqlserver:
  connection_string: "${SCRIPT_SQL_CONN}"
```

> [!NOTE]
> Nếu **không cấu hình** `script_sqlserver`, biến `sqlserver` trong script sẽ là `null`.

```csharp
// ── Query nhiều dòng ──────────────────────────────────────────
var rows = await sqlserver.QueryAsync("SELECT TOP 10 * FROM Categories WHERE Disabled = 0");

// ── Query 1 dòng ─────────────────────────────────────────────
var cat = await sqlserver.QueryFirstAsync($"SELECT Name FROM Categories WHERE Id = {doc["CategoryID"]}");
if (cat != null)
    doc["CategoryName"] = cat["Name"];

// ── Scalar (1 giá trị) ──────────────────────────────────────
var count = await sqlserver.ScalarAsync("SELECT COUNT(*) FROM Messages");

// ── Execute (INSERT/UPDATE/DELETE) ──────────────────────────
int affected = await sqlserver.ExecuteAsync($"UPDATE Accounts SET Synced = 1 WHERE Id = {doc["Id"]}");
```

### `elastic` — Elasticsearch Client (Optional)

**Tự động sử dụng cấu hình `elasticsearch` global** nếu không khai báo riêng.
Chỉ cần cấu hình riêng khi muốn kết nối đến cluster ES khác:

```yaml
# Nếu cần ES cluster khác cho script (tùy chọn)
script_elasticsearch:
  urls: ["https://other-es:9200"]
  username: "admin"
  password: "${OTHER_ES_PASSWORD}"
  ignore_ssl_errors: true
```

```csharp
// ── Search ───────────────────────────────────────────────────
string json = await elastic.SearchAsync("accounts", """
  {"query": {"term": {"origID": "ABC123"}}, "size": 1}
""");

// ── Get document by ID ───────────────────────────────────────
string? docJson = await elastic.GetAsync("accounts", "12345");
if (docJson != null)
    log($"Found: {docJson}");

// ── Index (upsert) ──────────────────────────────────────────
await elastic.IndexAsync("logs", "log-1", """{"level": "info", "msg": "done"}""");

// ── Partial update ──────────────────────────────────────────
await elastic.UpdateAsync("accounts", "12345", """{"doc": {"status": "active"}}""");

// ── Delete ──────────────────────────────────────────────────
bool deleted = await elastic.DeleteAsync("accounts", "12345");

// ── Raw request (cho API chưa được wrap) ─────────────────────
string result = await elastic.RawAsync("POST", "my-index/_refresh");
```

---

## Hàm Hỗ Trợ (Helper Methods)

### `ChunkText` — Cắt Văn Bản

```csharp
// Cắt văn bản thành các đoạn tối đa 4000 ký tự (không cắt ngang từ)
List<string> chunks = ChunkText(longText);
List<string> chunks = ChunkText(longText, 2000);   // Đoạn tối đa 2000 ký tự

// Ví dụ
if (chunks.Count > 1)
    log($"Cắt thành {chunks.Count} đoạn");
```

### `CreateDoc` — Tạo Document Mới

```csharp
// Document trống
var newDoc = CreateDoc();
newDoc["Id"]    = "abc123";
newDoc["Title"] = "Test";

// Clone từ doc hiện tại (copy toàn bộ key-value)
var clone = CreateDoc(doc);
clone["Id"] = "new-id";   // Đổi ID riêng, giữ nguyên các field khác
```

### `CreateDocList` — Tạo Danh Sách Document (1→N)

```csharp
var list = CreateDocList();      // = new List<Dictionary<string, object?>>()
list.Add(doc1);
list.Add(doc2);
return list;
```

### `ToCamelCase` — Đổi Tên Key Sang camelCase

```csharp
// Trước: { "OrderId": 1, "CustomerName": "..." }
// Sau:   { "orderId": 1, "customerName": "..." }
var camelDoc = ToCamelCase(doc);
return camelDoc;
```

### `ExtractTextFromMarkdown` — Markdown → Plain Text

```csharp
var markdown = doc["Description"]?.ToString() ?? "";
var plainText = ExtractTextFromMarkdown(markdown);
// Xóa các ký tự markdown (**, __, #, [], (), v.v.) → văn bản thuần
doc["Description"] = plainText;
```

### `GetString` — Bytes → String

```csharp
// UTF-8 (mặc định)
string text = GetString(bytes);

// Encoding khác
string text = GetString(bytes, "windows-1252");
string text = GetString(bytes, "utf-16");
```

---

## Thao Tác Với Dictionary

```csharp
// ── Lấy tất cả key ───────────────────────────────────────────
foreach (var key in doc.Keys)
    log($"{key} = {doc[key]}");

// ── Lặp qua tất cả key-value ─────────────────────────────────
foreach (var (key, value) in doc)
    doc[key] = value?.ToString()?.Trim();   // Trim tất cả chuỗi

// ── Merge hai dictionary ─────────────────────────────────────
var extra = new Dictionary<string, object?> { ["Tag"] = "new", ["Score"] = 100 };
foreach (var (k, v) in extra)
    doc[k] = v;

// ── Lọc field ────────────────────────────────────────────────
var cleanDoc = doc
    .Where(x => x.Value != null && x.Key != "InternalField")
    .ToDictionary(x => x.Key, x => x.Value);

// ── Kiểm tra null-safe ───────────────────────────────────────
var val = doc.GetValueOrDefault("Price");
if (val is not null and not DBNull)
{
    doc["Price"] = Convert.ToDecimal(val);
}
```

---

## Thao Tác Với List và Array

```csharp
// ── Đọc array từ doc ─────────────────────────────────────────
// Khi MongoDB trả về array, doc[key] là List<object?>
var tags = doc.GetValueOrDefault("Tags") as List<object?>;
if (tags != null)
{
    var tagNames = tags.Select(t => t?.ToString()).ToList();
    doc["Tags"] = tagNames;
}

// ── Tạo array đơn giản ───────────────────────────────────────
doc["Categories"] = new[] { "news", "tech" };
doc["Scores"]     = new List<int> { 90, 85, 95 };

// ── Join array thành string ──────────────────────────────────
var tagList = new[] { "a", "b", "c" };
doc["TagsString"] = string.Join(", ", tagList);
```

---

## Xử Lý String

```csharp
var raw = doc.GetValueOrDefault("Content")?.ToString() ?? "";

// Trim và normalize
var clean = raw.Trim();
var lower = raw.ToLower();
var upper = raw.ToUpper();

// Kiểm tra
bool isEmpty = string.IsNullOrWhiteSpace(raw);
bool hasFile  = raw.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

// Replace
var replaced = raw.Replace("\r\n", "\n").Replace("\t", " ");

// Split
var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);

// Format
var formatted = $"ID-{doc["Id"]}-{DateTime.UtcNow:yyyyMMdd}";

// JSON parse
using var json = JsonDocument.Parse(raw);
var name = json.RootElement.GetProperty("name").GetString();
```

---

## Xử Lý DateTime

```csharp
var raw = doc.GetValueOrDefault("UpdatedTime");

// Parse từ nhiều định dạng
DateTime dt = raw switch
{
    DateTime d  => d,
    string s    => DateTime.Parse(s),
    _           => DateTime.MinValue
};

// Chuẩn hóa sang UTC ISO 8601
doc["UpdatedTime"] = dt.ToUniversalTime().ToString("O");   // "2026-05-01T10:00:00.0000000Z"

// So sánh
bool isRecent = dt > DateTime.UtcNow.AddDays(-7);

// Tính khoảng cách
var age = DateTime.UtcNow - dt;
doc["AgeInDays"] = (int)age.TotalDays;
```

---

## Ví Dụ Mẫu Hoàn Chỉnh

### Ví Dụ 1 — Transform Đơn Giản

Đổi tên cột, thêm field, chuẩn hóa dữ liệu:

```csharp
var id    = doc.GetValueOrDefault("ProductId")?.ToString();
var name  = doc.GetValueOrDefault("ProductName")?.ToString()?.Trim();
var price = Convert.ToDecimal(doc.GetValueOrDefault("SalePrice") ?? 0);

if (string.IsNullOrEmpty(id)) return null;   // Bỏ qua nếu không có ID

var result = CreateDoc();
result["id"]          = id;
result["name"]        = name;
result["price"]       = price;
result["priceVnd"]    = (long)(price * 25000);
result["isOnSale"]    = price < 100m;
result["indexedAt"]   = DateTime.UtcNow.ToString("O");

return result;
```

### Ví Dụ 2 — Bóc Tách File PDF Từ MinIO

```csharp
var id       = doc.GetValueOrDefault("Id")?.ToString();
var filePath = doc.GetValueOrDefault("FilePath")?.ToString();

if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(filePath))
    return null;

// Kiểm tra file tồn tại (tùy chọn — bỏ qua để tăng tốc)
// if (!await minio.ExistsAsync(filePath)) return null;

try
{
    var text = await minio.GetAndExtractTextAsync(filePath, tika);

    doc["FileContent"]  = text;
    doc["FileSize"]     = text.Length;
    doc["HasContent"]   = !string.IsNullOrWhiteSpace(text);

    return doc;
}
catch (Exception ex)
{
    log($"[WARN] Không đọc được file {filePath}: {ex.Message}");
    doc["FileContent"] = "";
    doc["HasContent"]  = false;
    return doc;   // Vẫn index doc, chỉ không có content
}
```

### Ví Dụ 3 — Chunking (1 Row → N Documents)

Dùng khi file PDF quá lớn, cần cắt nhỏ để ES index hiệu quả:

```csharp
var id       = doc.GetValueOrDefault("Id")?.ToString();
var title    = doc.GetValueOrDefault("Title")?.ToString();
var filePath = doc.GetValueOrDefault("FilePath")?.ToString();

if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(filePath))
    return null;

string fullText;
try
{
    fullText = await minio.GetAndExtractTextAsync(filePath, tika);
}
catch
{
    return null;
}

if (string.IsNullOrWhiteSpace(fullText)) return null;

// Cắt thành đoạn 3000 ký tự
var chunks = ChunkText(fullText, 3000);
var list   = CreateDocList();

for (int i = 0; i < chunks.Count; i++)
{
    var part = CreateDoc();           // Document mới
    part["Id"]          = $"{id}_p{i + 1}";   // ID duy nhất
    part["ParentId"]    = id;
    part["Title"]       = title;
    part["Content"]     = chunks[i];
    part["PartIndex"]   = i + 1;
    part["TotalParts"]  = chunks.Count;
    part["IndexedAt"]   = DateTime.UtcNow.ToString("O");

    list.Add(part);
}

log($"[INFO] {id}: cắt thành {list.Count} phần");
return list;
```

### Ví Dụ 4 — Gọi API Bên Ngoài

```csharp
var productId = doc.GetValueOrDefault("Id")?.ToString();

// Gọi API lấy thông tin bổ sung
try
{
    var apiUrl   = $"https://internal-api.company.com/products/{productId}/details";
    var jsonText = await http.GetStringAsync(apiUrl);
    using var json = JsonDocument.Parse(jsonText);

    doc["Rating"]    = json.RootElement.GetProperty("rating").GetDouble();
    doc["ReviewCount"] = json.RootElement.GetProperty("reviewCount").GetInt32();
}
catch
{
    doc["Rating"]      = 0.0;
    doc["ReviewCount"] = 0;
}

return doc;
```

### Ví Dụ 5 — Xử Lý Markdown Content

```csharp
var markdownContent = doc.GetValueOrDefault("Body")?.ToString() ?? "";

// Lấy plain text từ markdown (xóa **, __, #, links, ...)
var plainText = ExtractTextFromMarkdown(markdownContent);

doc["BodyPlainText"] = plainText;
doc["BodyLength"]    = plainText.Length;

// Cắt preview 200 ký tự
doc["Preview"] = plainText.Length > 200
    ? plainText[..200].Trim() + "..."
    : plainText;

return doc;
```

### Ví Dụ 6 — Parent-Child Join Index (Elasticsearch)

Với ES join field, child document cần routing = parent ID:

```csharp
// Script cho child documents (orders)
var orderId  = doc.GetValueOrDefault("OrderId")?.ToString();
var customerId = doc.GetValueOrDefault("CustomerId")?.ToString();

var child = CreateDoc(doc);
child["join_field"] = new Dictionary<string, object?> {
    ["name"]   = "order",
    ["parent"] = customerId
};
child["Routing"] = customerId;   // field routing (target.routing_field: "Routing")

return child;
```

Config tương ứng:
```yaml
target:
  index: "orders_join"
  id_field: "OrderId"
  routing_field: "Routing"
```

### Ví Dụ 7 — Skip Có Điều Kiện

```csharp
var status = doc.GetValueOrDefault("Status")?.ToString();
var isTest  = Convert.ToBoolean(doc.GetValueOrDefault("IsTestData") ?? false);

// Bỏ qua document test và draft
if (isTest || status == "Draft" || status == "Deleted")
    return null;

// Xử lý bình thường
doc["StatusLabel"] = status switch
{
    "Published" => "Đã xuất bản",
    "Approved"  => "Đã duyệt",
    "Pending"   => "Chờ duyệt",
    _           => status
};

return doc;
```

### Ví Dụ 8 — Xử Lý Array Từ MongoDB

```csharp
// MongoDB document có field "tags": ["news", "tech", "ai"]
var rawTags = doc.GetValueOrDefault("tags") as List<object?>;

if (rawTags != null)
{
    var tags = rawTags
        .Where(t => t != null)
        .Select(t => t!.ToString()!.ToLower().Trim())
        .Distinct()
        .ToList();

    doc["tags"]     = tags;
    doc["tagCount"] = tags.Count;
    doc["tagString"] = string.Join(" ", tags);   // Full-text searchable
}
else
{
    doc["tags"]      = Array.Empty<string>();
    doc["tagCount"]  = 0;
    doc["tagString"] = "";
}

return doc;
```

---

## Kiểu Dữ Liệu ES-Friendly

Elasticsearch có các kiểu field cụ thể. Nên format dữ liệu phù hợp trong script:

| ES Field Type | C# nên gán | Ví dụ |
|:-------------|:-----------|:------|
| `keyword` | `string` | `doc["Status"] = "active"` |
| `text` | `string` | `doc["Content"] = "nội dung..."` |
| `integer`, `long` | `int`, `long` | `doc["Count"] = 42` |
| `float`, `double` | `double`, `decimal` | `doc["Price"] = 99.99` |
| `boolean` | `bool` | `doc["IsActive"] = true` |
| `date` | ISO 8601 string | `doc["CreatedAt"] = DateTime.UtcNow.ToString("O")` |
| `object` | `Dictionary<string, object?>` | `doc["Address"] = new Dictionary<string,object?>{["city"]="HN"}` |
| `nested`, `object[]` | `List<object>` | `doc["Items"] = new List<object> { item1, item2 }` |

---

## Debugging Script

### Dùng Dev Mode

```yaml
dev_mode:
  enabled: true
  max_rows: 5
  print_sample: 5
  skip_indexing: true
  single_cycle: true
```

Chạy: `dotnet run --project src/IndexSync`

Console sẽ in JSON của từng document sau khi script xử lý.

### Dùng `log()`

```csharp
log($"Processing ID={doc["Id"]}, file={doc["FilePath"]}");
log($"Text extracted: {text?.Length ?? 0} chars");
```

### Xem Lỗi Runtime

Khi script bị lỗi, log xuất hiện với **code context**:
```
[ERR] Script 'documents' runtime error at line 15:
  13:     var text = await minio.GetAndExtractTextAsync(filePath, tika);
  14:
> 15:     doc["Size"] = text.Length;     ← NullReferenceException
  16:
  17:     return doc;
NullReferenceException: Object reference not set...
```

---

## Lỗi Thường Gặp

| Lỗi | Nguyên nhân | Cách sửa |
|:----|:------------|:---------|
| `NullReferenceException` ở `doc["Key"]` | Key không tồn tại hoặc null | Dùng `doc.GetValueOrDefault("Key")?.ToString()` |
| `InvalidCastException` | Kiểu dữ liệu sai | Dùng `Convert.ToDecimal(...)` thay vì cast trực tiếp |
| `KeyNotFoundException` | Dùng `doc["Key"]` với key không có | Dùng `doc.GetValueOrDefault("Key")` |
| `FormatException` khi parse số | Chuỗi không phải số | Dùng `decimal.TryParse(...)` |
| Script không có `return` | Quên `return doc` ở cuối | Luôn có `return` ở cuối mọi nhánh |
| Tất cả document bị skip | Điều kiện `return null` quá rộng | Kiểm tra lại logic điều kiện |
| Compile error CS8055 | Encoding file sai | Lưu file với encoding UTF-8 (không BOM) |
