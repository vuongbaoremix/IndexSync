using System.Text;
using Microsoft.Data.SqlClient;
using Minio;
using Minio.DataModel.Args;
using MongoDB.Driver;

namespace IndexSync.Scripting;

/// <summary>
/// Globals object injected into C# scripts.
/// Scripts receive: doc, http, tika, minio, and helper methods.
/// </summary>
public class ScriptGlobals
{
    /// <summary>Current row from database as key-value pairs.</summary>
    public Dictionary<string, object?> doc { get; set; } = new();

    /// <summary>HttpClient for downloading files or calling external APIs.</summary>
    public HttpClient http { get; set; } = default!;

    /// <summary>Tika client for extracting text from documents.</summary>
    public TikaClient tika { get; set; } = default!;

    /// <summary>MinIO client for downloading files from object storage.</summary>
    public MinioStorage minio { get; set; } = default!;

    /// <summary>Logging action. Scripts can use log("message").</summary>
    public Action<string> log { get; set; } = msg => Console.WriteLine(msg);

    /// <summary>MongoDB client for scripts. Null if script_mongodb is not configured.</summary>
    public ScriptMongoDbClient? mongodb { get; set; }

    /// <summary>SQL Server client for scripts. Null if script_sqlserver is not configured.</summary>
    public ScriptSqlServerClient? sqlserver { get; set; }

    /// <summary>Elasticsearch client for scripts. Null if not configured (and global ES not available).</summary>
    public ScriptElasticClient? elastic { get; set; }

    // ─── Helper: return multiple documents (1-to-many) ────────────

    /// <summary>
    /// Create a list to hold multiple output documents.
    /// Use when splitting a large document into parts.
    /// </summary>
    public List<Dictionary<string, object?>> CreateDocList()
        => new();

    /// <summary>
    /// Create a new document (dictionary) with optional initial values cloned from source.
    /// </summary>
    public Dictionary<string, object?> CreateDoc(Dictionary<string, object?>? source = null)
        => source != null ? new Dictionary<string, object?>(source) : new();

    /// <summary>
    /// Convert all keys in a Dictionary from PascalCase (or any case) to camelCase.
    /// </summary>
    public Dictionary<string, object?> ToCamelCase(Dictionary<string, object?> source)
    {
        if (source == null) return new Dictionary<string, object?>();
        var result = new Dictionary<string, object?>(source.Count);
        var policy = System.Text.Json.JsonNamingPolicy.CamelCase;
        foreach (var kvp in source)
        {
            result[policy.ConvertName(kvp.Key)] = kvp.Value;
        }
        return result;
    }

    /// <summary>
    /// Split text into chunks of a given max character length.
    /// Splits on word boundaries to avoid cutting words.
    /// </summary>
    public List<string> ChunkText(string text, int maxChunkSize = 4000)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChunkSize)
            return [text ?? ""];

        var chunks = new List<string>();
        var remaining = text.AsSpan();

        while (remaining.Length > 0)
        {
            if (remaining.Length <= maxChunkSize)
            {
                chunks.Add(remaining.ToString());
                break;
            }

            // Find last space within maxChunkSize to split on word boundary
            int splitAt = maxChunkSize;
            for (int i = maxChunkSize - 1; i > maxChunkSize / 2; i--)
            {
                if (remaining[i] == ' ' || remaining[i] == '\n')
                {
                    splitAt = i;
                    break;
                }
            }

            chunks.Add(remaining[..splitAt].ToString());
            remaining = remaining[splitAt..].TrimStart(" \n".AsSpan());
        }

        return chunks;
    }

    /// <summary>
    /// Extract text content from a markdown string using Markdig.
    /// </summary>
    public string ExtractTextFromMarkdown(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";
        return Markdig.Markdown.ToPlainText(markdown);
    }

    /// <summary>
    /// Convert byte array to string using the specified encoding.
    /// Default is UTF-8.
    /// </summary>
    public string GetString(byte[] bytes, string encodingName = "utf-8")
    {
        if (bytes == null || bytes.Length == 0) return "";
        var encoding = Encoding.GetEncoding(encodingName);
        return encoding.GetString(bytes);
    }
}

/// <summary>
/// Helper client for Apache Tika text extraction.
/// </summary>
public class TikaClient
{
    private readonly HttpClient _httpClient;

    public TikaClient(string tikaUrl, bool ignoreSslErrors = false)
    {
        if (ignoreSslErrors)
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            _httpClient = new HttpClient(handler)
            {
                BaseAddress = new Uri(tikaUrl),
                Timeout = TimeSpan.FromMinutes(5)
            };
        }
        else
        {
            _httpClient = new HttpClient
            {
                BaseAddress = new Uri(tikaUrl),
                Timeout = TimeSpan.FromMinutes(5)
            };
        }
    }

    /// <summary>
    /// Extract text from a byte array (file content) using Tika.
    /// </summary>
    public async Task<string> ExtractTextAsync(byte[] fileBytes, string contentType = "application/octet-stream")
    {
        var content = new ByteArrayContent(fileBytes);
        content.Headers.Add("Content-Type", contentType);

        var response = await _httpClient.PutAsync("/tika", content);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Extract text from a stream using Tika.
    /// </summary>
    public async Task<string> ExtractTextAsync(Stream stream, string contentType = "application/octet-stream")
    {
        var content = new StreamContent(stream);
        content.Headers.Add("Content-Type", contentType);

        var response = await _httpClient.PutAsync("/tika", content);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Download a file from URL and extract text via Tika in one call.
    /// </summary>
    public async Task<string> ExtractFromUrlAsync(string fileUrl)
    {
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var fileBytes = await httpClient.GetByteArrayAsync(fileUrl);
        return await ExtractTextAsync(fileBytes);
    }
}

/// <summary>
/// Helper client for MinIO / S3-compatible object storage.
/// Provides simple methods for scripts to download files.
/// </summary>
public class MinioStorage
{
    private readonly IMinioClient _client;
    private readonly string? _defaultBucket;

    public MinioStorage(string endpoint, string accessKey, string secretKey,
        string? defaultBucket = null, bool useSsl = false, bool ignoreSslErrors = false)
    {
        _defaultBucket = defaultBucket;

        var builder = new MinioClient()
            .WithEndpoint(endpoint)
            .WithCredentials(accessKey, secretKey)
            .WithSSL(useSsl);

        if (ignoreSslErrors)
        {
            var handler = new System.Net.Http.HttpClientHandler
            {
                ServerCertificateCustomValidationCallback =
                    System.Net.Http.HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            builder = builder.WithHttpClient(new System.Net.Http.HttpClient(handler));
        }

        _client = builder.Build();
    }

    /// <summary>
    /// Download a file from MinIO as byte array.
    /// </summary>
    /// <param name="objectName">Object key/path (e.g., "documents/report.pdf")</param>
    /// <param name="bucket">Bucket name (optional, uses default bucket if not specified)</param>
    public async Task<byte[]> GetBytesAsync(string objectName, string? bucket = null)
    {
        var bucketName = bucket ?? _defaultBucket
            ?? throw new ArgumentException("Bucket name is required. Specify in method call or configure default_bucket.");

        using var ms = new MemoryStream();

        await _client.GetObjectAsync(new GetObjectArgs()
            .WithBucket(bucketName)
            .WithObject(objectName)
            .WithCallbackStream(stream =>
            {
                stream.CopyTo(ms);
            }));

        return ms.ToArray();
    }

    /// <summary>
    /// Download a file from MinIO as a stream.
    /// Caller must dispose the stream.
    /// </summary>
    public async Task<MemoryStream> GetStreamAsync(string objectName, string? bucket = null)
    {
        var bucketName = bucket ?? _defaultBucket
            ?? throw new ArgumentException("Bucket name is required.");

        var ms = new MemoryStream();

        await _client.GetObjectAsync(new GetObjectArgs()
            .WithBucket(bucketName)
            .WithObject(objectName)
            .WithCallbackStream(stream =>
            {
                stream.CopyTo(ms);
            }));

        ms.Position = 0;
        return ms;
    }

    /// <summary>
    /// Download a file and extract text via Tika in one call.
    /// </summary>
    public async Task<string> GetAndExtractTextAsync(string objectName, TikaClient tika, string? bucket = null)
    {
        var bytes = await GetBytesAsync(objectName, bucket);
        return await tika.ExtractTextAsync(bytes);
    }

    /// <summary>
    /// Check if an object exists in MinIO.
    /// </summary>
    public async Task<bool> ExistsAsync(string objectName, string? bucket = null)
    {
        var bucketName = bucket ?? _defaultBucket
            ?? throw new ArgumentException("Bucket name is required.");

        try
        {
            await _client.StatObjectAsync(new StatObjectArgs()
                .WithBucket(bucketName)
                .WithObject(objectName));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Generate a pre-signed URL for temporary access.
    /// </summary>
    public async Task<string> GetPresignedUrlAsync(string objectName, int expirySeconds = 3600, string? bucket = null)
    {
        var bucketName = bucket ?? _defaultBucket
            ?? throw new ArgumentException("Bucket name is required.");

        return await _client.PresignedGetObjectAsync(new PresignedGetObjectArgs()
            .WithBucket(bucketName)
            .WithObject(objectName)
            .WithExpiry(expirySeconds));
    }

    /// <summary>
    /// Upload a file to MinIO from a byte array.
    /// </summary>
    public async Task UploadAsync(string path, byte[] data, string? bucket = null)
    {
        var bucketName = bucket ?? _defaultBucket
            ?? throw new ArgumentException("Bucket name is required.");

        using var ms = new MemoryStream(data);
        await _client.PutObjectAsync(new PutObjectArgs()
            .WithBucket(bucketName)
            .WithObject(path)
            .WithStreamData(ms)
            .WithObjectSize(data.Length));
    }
}

/// <summary>
/// Lightweight MongoDB client exposed to scripts.
/// Provides simple query and write methods using the MongoDB C# driver.
/// </summary>
public class ScriptMongoDbClient
{
    private readonly IMongoDatabase _database;
    private readonly MongoClient _client;

    public ScriptMongoDbClient(string connectionString, string database)
    {
        _client = new MongoClient(connectionString);
        _database = _client.GetDatabase(database);
    }

    /// <summary>
    /// Find documents matching a filter in a collection.
    /// Filter uses MongoDB JSON syntax, e.g. {"_id": 123}
    /// </summary>
    public async Task<List<Dictionary<string, object?>>> FindAsync(
        string collection, string filterJson, int limit = 100)
    {
        var col = _database.GetCollection<MongoDB.Bson.BsonDocument>(collection);
        var filter = MongoDB.Bson.BsonDocument.Parse(filterJson);
        var docs = await col.Find(filter).Limit(limit).ToListAsync();

        return docs.Select(BsonToDict).ToList();
    }

    /// <summary>
    /// Find a single document by filter.
    /// </summary>
    public async Task<Dictionary<string, object?>?> FindOneAsync(string collection, string filterJson)
    {
        var col = _database.GetCollection<MongoDB.Bson.BsonDocument>(collection);
        var filter = MongoDB.Bson.BsonDocument.Parse(filterJson);
        var doc = await col.Find(filter).FirstOrDefaultAsync();
        return doc != null ? BsonToDict(doc) : null;
    }

    /// <summary>
    /// Run an aggregation pipeline on a collection.
    /// </summary>
    public async Task<List<Dictionary<string, object?>>> AggregateAsync(
        string collection, string pipelineJson, int limit = 1000)
    {
        var col = _database.GetCollection<MongoDB.Bson.BsonDocument>(collection);
        var pipeline = MongoDB.Bson.Serialization.BsonSerializer
            .Deserialize<MongoDB.Bson.BsonArray>(pipelineJson)
            .Select(s => (MongoDB.Bson.BsonDocument)s)
            .ToList();

        var result = await col.Aggregate<MongoDB.Bson.BsonDocument>(
            PipelineDefinition<MongoDB.Bson.BsonDocument, MongoDB.Bson.BsonDocument>
                .Create(pipeline)).ToListAsync();

        return result.Take(limit).Select(BsonToDict).ToList();
    }

    /// <summary>
    /// Count documents matching a filter.
    /// </summary>
    public async Task<long> CountAsync(string collection, string filterJson = "{}")
    {
        var col = _database.GetCollection<MongoDB.Bson.BsonDocument>(collection);
        var filter = MongoDB.Bson.BsonDocument.Parse(filterJson);
        return await col.CountDocumentsAsync(filter);
    }

    private static Dictionary<string, object?> BsonToDict(MongoDB.Bson.BsonDocument doc)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var element in doc.Elements)
        {
            dict[element.Name] = BsonValueToObject(element.Value);
        }
        return dict;
    }

    private static object? BsonValueToObject(MongoDB.Bson.BsonValue value)
    {
        return value.BsonType switch
        {
            MongoDB.Bson.BsonType.Null => null,
            MongoDB.Bson.BsonType.Int32 => value.AsInt32,
            MongoDB.Bson.BsonType.Int64 => value.AsInt64,
            MongoDB.Bson.BsonType.Double => value.AsDouble,
            MongoDB.Bson.BsonType.String => value.AsString,
            MongoDB.Bson.BsonType.Boolean => value.AsBoolean,
            MongoDB.Bson.BsonType.DateTime => value.ToUniversalTime(),
            MongoDB.Bson.BsonType.ObjectId => value.AsObjectId.ToString(),
            MongoDB.Bson.BsonType.Array => value.AsBsonArray.Select(BsonValueToObject).ToList(),
            MongoDB.Bson.BsonType.Document => BsonToDict(value.AsBsonDocument),
            _ => value.ToString()
        };
    }
}

/// <summary>
/// Lightweight SQL Server client exposed to scripts.
/// Provides simple query methods using raw SQL.
/// </summary>
public class ScriptSqlServerClient
{
    private readonly string _connectionString;

    public ScriptSqlServerClient(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <summary>
    /// Execute a SQL query and return results as a list of dictionaries.
    /// </summary>
    public async Task<List<Dictionary<string, object?>>> QueryAsync(string sql, int timeout = 30)
    {
        var results = new List<Dictionary<string, object?>>();
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var cmd = new SqlCommand(sql, connection) { CommandTimeout = timeout };
        await using var reader = await cmd.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            results.Add(row);
        }

        return results;
    }

    /// <summary>
    /// Execute a SQL query and return the first row, or null if no results.
    /// </summary>
    public async Task<Dictionary<string, object?>?> QueryFirstAsync(string sql, int timeout = 30)
    {
        var results = await QueryAsync(sql + " OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY", timeout);
        return results.Count > 0 ? results[0] : null;
    }

    /// <summary>
    /// Execute a scalar SQL query and return a single value.
    /// </summary>
    public async Task<object?> ScalarAsync(string sql, int timeout = 30)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var cmd = new SqlCommand(sql, connection) { CommandTimeout = timeout };
        var result = await cmd.ExecuteScalarAsync();
        return result == DBNull.Value ? null : result;
    }

    /// <summary>
    /// Execute a non-query SQL statement (INSERT, UPDATE, DELETE) and return rows affected.
    /// </summary>
    public async Task<int> ExecuteAsync(string sql, int timeout = 30)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var cmd = new SqlCommand(sql, connection) { CommandTimeout = timeout };
        return await cmd.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// Lightweight Elasticsearch client exposed to scripts.
/// Uses raw HTTP for maximum simplicity — no need to learn the official client API.
/// </summary>
public class ScriptElasticClient
{
    private readonly HttpClient _httpClient;

    public ScriptElasticClient(string url, string? username = null, string? password = null, bool ignoreSslErrors = false)
    {
        var handler = new HttpClientHandler();
        if (ignoreSslErrors)
        {
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(url),
            Timeout = TimeSpan.FromSeconds(60)
        };

        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{username}:{password}"));
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        }
    }

    /// <summary>
    /// Search documents using ES query DSL (JSON string).
    /// Returns the raw JSON response string.
    /// </summary>
    public async Task<string> SearchAsync(string index, string queryJson)
    {
        var content = new StringContent(queryJson, Encoding.UTF8, "application/json");
        var response = await _httpClient.PostAsync($"{index}/_search", content);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Get a single document by ID.
    /// Returns the raw JSON response string, or null if not found.
    /// </summary>
    public async Task<string?> GetAsync(string index, string id)
    {
        var response = await _httpClient.GetAsync($"{index}/_doc/{id}");
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Index (upsert) a single document.
    /// </summary>
    public async Task<string> IndexAsync(string index, string id, string documentJson)
    {
        var content = new StringContent(documentJson, Encoding.UTF8, "application/json");
        var response = await _httpClient.PutAsync($"{index}/_doc/{id}", content);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Partial update a document using the _update API.
    /// docJson should be the fields to update, e.g. {"doc": {"status": "done"}}
    /// </summary>
    public async Task<string> UpdateAsync(string index, string id, string docJson)
    {
        var content = new StringContent(docJson, Encoding.UTF8, "application/json");
        var response = await _httpClient.PostAsync($"{index}/_update/{id}", content);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Delete a document by ID.
    /// </summary>
    public async Task<bool> DeleteAsync(string index, string id)
    {
        var response = await _httpClient.DeleteAsync($"{index}/_doc/{id}");
        return response.IsSuccessStatusCode;
    }

    /// <summary>
    /// Send a raw HTTP request (GET/POST/PUT/DELETE) to any ES endpoint.
    /// Use for advanced operations not covered by other methods.
    /// </summary>
    public async Task<string> RawAsync(string method, string path, string? body = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body != null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _httpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }
}
