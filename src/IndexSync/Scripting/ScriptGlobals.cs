using System.Text;
using Minio;
using Minio.DataModel.Args;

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
