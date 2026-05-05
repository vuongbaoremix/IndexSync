using System.Text;
using System.Text.Json;
using IndexSync.Configuration;

namespace IndexSync.Indexing;

/// <summary>
/// Manages Elasticsearch index creation and mapping updates on startup.
/// Reads JSON mapping files and applies them to ES.
/// </summary>
public class IndexMappingManager
{
    private readonly HttpClient _httpClient;
    private readonly ElasticsearchConfig _config;
    private readonly ILogger<IndexMappingManager> _logger;

    // Tracks indices already applied via per-job mapping_file to avoid double-apply
    private readonly HashSet<string> _appliedIndices = new(StringComparer.OrdinalIgnoreCase);

    public IndexMappingManager(ElasticsearchConfig config, ILogger<IndexMappingManager> logger)
    {
        _config = config;
        _logger = logger;

        var handler = new HttpClientHandler();
        if (config.IgnoreSslErrors)
        {
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            logger.LogWarning("[IndexMappingManager] SSL certificate validation is DISABLED (ignore_ssl_errors=true). Do not use in production.");
        }

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(config.Urls.First()),
            Timeout = TimeSpan.FromSeconds(30)
        };

        if (!string.IsNullOrEmpty(config.Username) && !string.IsNullOrEmpty(config.Password))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{config.Username}:{config.Password}"));
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        }
    }

    /// <summary>
    /// Apply all mapping files from the mappings directory.
    /// Skips indices that were already applied via per-job <c>mapping_file</c>.
    /// Creates indices that don't exist, updates mappings for existing ones.
    /// </summary>
    public async Task ApplyAllMappingsAsync(CancellationToken ct = default)
    {
        var mappingsDir = _config.MappingsDirectory;
        if (!Directory.Exists(mappingsDir))
        {
            _logger.LogWarning("Mappings directory '{Dir}' not found, skipping", mappingsDir);
            return;
        }

        var files = Directory.GetFiles(mappingsDir, "*.json");
        _logger.LogInformation("Found {Count} mapping file(s) in '{Dir}'", files.Length, mappingsDir);

        foreach (var file in files)
        {
            var indexName = Path.GetFileNameWithoutExtension(file);
            if (_appliedIndices.Contains(indexName))
            {
                _logger.LogInformation("Skipping '{Index}' from mappings directory — already applied via per-job mapping_file", indexName);
                continue;
            }
            await ApplyMappingAsync(indexName, file, ct);
        }
    }

    /// <summary>
    /// Apply a mapping file to a specific index.
    /// </summary>
    /// <param name="indexName">Elasticsearch index name (independent of filename).</param>
    /// <param name="filePath">Path to the JSON mapping file.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task ApplyMappingAsync(string indexName, string filePath, CancellationToken ct)
    {
        try
        {
            var mappingJson = await File.ReadAllTextAsync(filePath, ct);

            // Validate JSON
            using var doc = JsonDocument.Parse(mappingJson);

            // Check if index exists
            var headResponse = await _httpClient.SendAsync(
                new HttpRequestMessage(HttpMethod.Head, indexName), ct);

            if (headResponse.IsSuccessStatusCode)
            {
                // Index exists → update mapping only (add new fields)
                if (doc.RootElement.TryGetProperty("mappings", out var mappings))
                {
                    var mappingContent = new StringContent(
                        mappings.ToString(), Encoding.UTF8, "application/json");
                    var putResponse = await _httpClient.PutAsync($"{indexName}/_mapping", mappingContent, ct);

                    if (putResponse.IsSuccessStatusCode)
                        _logger.LogInformation("Updated mapping for existing index '{Index}'", indexName);
                    else
                    {
                        var body = await putResponse.Content.ReadAsStringAsync(ct);
                        _logger.LogWarning("Failed to update mapping for '{Index}': {Body}",
                            indexName, body[..Math.Min(300, body.Length)]);
                    }
                }
            }
            else
            {
                // Index doesn't exist → create with full settings + mappings
                var createContent = new StringContent(mappingJson, Encoding.UTF8, "application/json");
                var putResponse = await _httpClient.PutAsync(indexName, createContent, ct);

                if (putResponse.IsSuccessStatusCode)
                    _logger.LogInformation("Created index '{Index}' with mapping from '{File}'", indexName, Path.GetFileName(filePath));
                else
                {
                    var body = await putResponse.Content.ReadAsStringAsync(ct);
                    _logger.LogError("Failed to create index '{Index}': {Body}",
                        indexName, body[..Math.Min(500, body.Length)]);
                }
            }

            _appliedIndices.Add(indexName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying mapping for index '{Index}' from {File}", indexName, filePath);
        }
    }
}
