// ─── documents.csx ──────────────────────────────────────────────
// Use case: Download file from MinIO → Tika extract text → chunk → index parts
//
// Input row from DB has: Id, Title, FilePath, Category, UpdatedTime
// Output: N documents (one per chunk) in Elasticsearch
//
// Available globals:
//   doc    - Dictionary<string, object?> (current DB row)
//   http   - HttpClient (for downloading files via URL)
//   tika   - TikaClient (for text extraction)
//   minio  - MinioStorage (for downloading files from MinIO/S3)
//   ChunkText(text, maxSize) - split text into chunks
//   CreateDocList() - create list for multiple output docs
//   CreateDoc(source?) - create new dictionary

// 1. Get the file path from the database row
var filePath = doc.GetValueOrDefault("FilePath")?.ToString();
if (string.IsNullOrEmpty(filePath))
    return null; // Skip rows without files

// 2. Download file from MinIO (uses default bucket from config)
byte[] fileBytes;
try
{
    fileBytes = await minio.GetBytesAsync(filePath);
    // Or specify bucket explicitly:
    // fileBytes = await minio.GetBytesAsync(filePath, "my-bucket");
}
catch
{
    return null; // File not found or MinIO error, skip
}

// 3. Send to Tika for text extraction
// Alternative: combine MinIO + Tika in one call:
//   var text = await minio.GetAndExtractTextAsync(filePath, tika);
string extractedText;
try
{
    extractedText = await tika.ExtractTextAsync(fileBytes);
}
catch
{
    return null; // Tika failed, skip
}

if (string.IsNullOrWhiteSpace(extractedText))
    return null;

// 4. Get document metadata from the original row
var docId = doc["Id"]?.ToString() ?? "";
var title = doc.GetValueOrDefault("Title")?.ToString() ?? "";
var category = doc.GetValueOrDefault("Category")?.ToString() ?? "";
var updatedTime = doc.GetValueOrDefault("UpdatedTime");

// 5. Chunk the text (max 4000 chars per chunk)
var chunks = ChunkText(extractedText, 4000);

// 6. Create multiple output documents — one per chunk
var outputDocs = CreateDocList();

for (int i = 0; i < chunks.Count; i++)
{
    var part = CreateDoc();
    
    // Composite ID: original_id + part number
    part["Id"] = $"{docId}_part{i + 1}";
    
    // Parent document reference
    part["ParentId"] = docId;
    part["PartNumber"] = i + 1;
    part["TotalParts"] = chunks.Count;
    
    // Original metadata (duplicated in each part for searchability)
    part["Title"] = title;
    part["Category"] = category;
    part["UpdatedTime"] = updatedTime;
    part["FilePath"] = filePath;
    
    // The chunked text content
    part["Content"] = chunks[i];
    part["ContentLength"] = chunks[i].Length;
    
    outputDocs.Add(part);
}

return outputDocs;
