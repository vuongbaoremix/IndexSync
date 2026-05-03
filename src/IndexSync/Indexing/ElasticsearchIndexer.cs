using System.Text;
using System.Text.Json;
using IndexSync.Configuration;

namespace IndexSync.Indexing;

/// <summary>
/// Elasticsearch bulk indexer using raw HTTP for maximum compatibility.
/// Uses the _bulk API directly with System.Net.Http.
/// </summary>
public class ElasticsearchIndexer : IDocumentIndexer, IAsyncDisposable
{
    private readonly HttpClient _httpClient;
    private readonly ElasticsearchConfig _config;
    private readonly ILogger<ElasticsearchIndexer> _logger;
    private readonly JsonSerializerOptions _jsonOptions;

    public ElasticsearchIndexer(ElasticsearchConfig config, ILogger<ElasticsearchIndexer> logger)
    {
        _config = config;
        _logger = logger;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = null, // Keep original casing
            WriteIndented = false
        };

        var handler = new HttpClientHandler();
        if (config.IgnoreSslErrors)
        {
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            logger.LogWarning("[Elasticsearch] SSL certificate validation is DISABLED (ignore_ssl_errors=true). Do not use in production.");
        }

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(config.Urls.First()),
            Timeout = TimeSpan.FromSeconds(60)
        };

        if (!string.IsNullOrEmpty(config.Username) && !string.IsNullOrEmpty(config.Password))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{config.Username}:{config.Password}"));
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        }
    }

    public async Task<int> BulkIndexAsync(
        string indexName,
        string idField,
        IReadOnlyList<Dictionary<string, object?>> documents,
        string? routingField = null,
        CancellationToken ct = default)
    {
        if (documents.Count == 0) return 0;

        int successCount = 0;
        int retries = 0;
        var docsToIndex = documents;

        while (retries <= _config.MaxRetries)
        {
            try
            {
                var (success, failedDocs) = await ExecuteBulkAsync(indexName, idField, routingField, docsToIndex, ct);
                successCount += success;

                if (failedDocs.Count == 0)
                    return successCount;

                // Retry failed docs
                docsToIndex = failedDocs;
                retries++;

                if (retries <= _config.MaxRetries)
                {
                    _logger.LogWarning("Bulk index: {Failed} failed, retrying ({Retry}/{MaxRetry})...",
                        failedDocs.Count, retries, _config.MaxRetries);
                    await Task.Delay(TimeSpan.FromSeconds(_config.RetryDelaySeconds * retries), ct);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                retries++;
                if (retries > _config.MaxRetries)
                {
                    _logger.LogError(ex, "Bulk index failed after {MaxRetry} retries", _config.MaxRetries);
                    throw;
                }
                _logger.LogWarning(ex, "Bulk index error, retrying ({Retry}/{MaxRetry})...", retries, _config.MaxRetries);
                await Task.Delay(TimeSpan.FromSeconds(_config.RetryDelaySeconds * retries), ct);
            }
        }

        return successCount;
    }

    private async Task<(int success, List<Dictionary<string, object?>> failed)> ExecuteBulkAsync(
        string indexName,
        string idField,
        string? routingField,
        IReadOnlyList<Dictionary<string, object?>> documents,
        CancellationToken ct)
    {
        // Build NDJSON bulk payload
        var sb = new StringBuilder();
        foreach (var doc in documents)
        {
            var id = doc.TryGetValue(idField, out var idVal) ? idVal?.ToString() : null;

            // Extract routing value and strip the field so it doesn't appear in the document body
            string? routing = null;
            if (!string.IsNullOrEmpty(routingField) && doc.TryGetValue(routingField, out var routingVal))
            {
                routing = routingVal?.ToString();
                doc.Remove(routingField);
            }

            // Action line — include routing only when present
            if (routing != null)
                sb.AppendLine(JsonSerializer.Serialize(new { index = new { _index = indexName, _id = id, routing } }));
            else if (id != null)
                sb.AppendLine(JsonSerializer.Serialize(new { index = new { _index = indexName, _id = id } }));
            else
                sb.AppendLine(JsonSerializer.Serialize(new { index = new { _index = indexName } }));

            // Document line
            sb.AppendLine(JsonSerializer.Serialize(doc, _jsonOptions));
        }

        var content = new StringContent(sb.ToString(), Encoding.UTF8, "application/x-ndjson");
        var response = await _httpClient.PostAsync("_bulk", content, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Bulk API error: {Status} - {Body}",
                response.StatusCode, responseBody[..Math.Min(500, responseBody.Length)]);
            throw new HttpRequestException($"Bulk API returned {response.StatusCode}");
        }

        // Parse response to find failures
        using var jsonDoc = JsonDocument.Parse(responseBody);
        var root = jsonDoc.RootElement;
        var hasErrors = root.GetProperty("errors").GetBoolean();

        if (!hasErrors)
        {
            _logger.LogDebug("Bulk indexed {Count} documents to '{Index}'", documents.Count, indexName);
            return (documents.Count, []);
        }

        // Collect failed documents for retry
        var failed = new List<Dictionary<string, object?>>();
        var items = root.GetProperty("items");
        int successCount = 0;

        for (int i = 0; i < items.GetArrayLength(); i++)
        {
            var item = items[i].GetProperty("index");
            var status = item.GetProperty("status").GetInt32();

            if (status is >= 200 and < 300)
            {
                successCount++;
            }
            else
            {
                if (i < documents.Count)
                    failed.Add(documents[i]);

                if (item.TryGetProperty("error", out var error))
                    _logger.LogWarning("Bulk item error: {Error}", error.ToString()[..Math.Min(200, error.ToString().Length)]);
            }
        }

        _logger.LogWarning("Bulk index: {Success} succeeded, {Failed} failed in '{Index}'",
            successCount, failed.Count, indexName);

        return (successCount, failed);
    }

    public ValueTask DisposeAsync()
    {
        _httpClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
