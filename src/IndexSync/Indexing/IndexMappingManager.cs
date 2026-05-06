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
    /// If the index name contains a pattern (e.g. "messages-{Timestamp:yyyy.MM}"),
    /// creates an Index Template instead of a regular index.
    /// </summary>
    /// <param name="indexName">Elasticsearch index name or pattern.</param>
    /// <param name="filePath">Path to the JSON mapping file.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task ApplyMappingAsync(string indexName, string filePath, CancellationToken ct)
    {
        // Route to template logic if index name has dynamic pattern
        if (IndexPatternResolver.HasPattern(indexName))
        {
            await ApplyIndexTemplateAsync(indexName, filePath, ct);
            _appliedIndices.Add(indexName);
            return;
        }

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

    /// <summary>
    /// Create an Elasticsearch Index Template for dynamic index patterns.
    /// The template auto-applies settings and mappings to all future indices
    /// whose names match the derived wildcard pattern.
    /// 
    /// Example: pattern "messages-{Timestamp:yyyy.MM}" creates a template
    /// matching "messages-*" that applies to messages-2026.01, messages-2026.02, etc.
    /// </summary>
    private async Task ApplyIndexTemplateAsync(string indexPattern, string filePath, CancellationToken ct)
    {
        try
        {
            var mappingJson = await File.ReadAllTextAsync(filePath, ct);
            using var mappingDoc = JsonDocument.Parse(mappingJson);

            var templatePattern = IndexPatternResolver.ToTemplatePattern(indexPattern);
            var templateName = IndexPatternResolver.ToTemplateName(indexPattern);

            // Build index template body:
            // {
            //   "index_patterns": ["messages-*"],
            //   "template": { "settings": {...}, "mappings": {...} }
            // }
            var templateBody = new Dictionary<string, object>
            {
                ["index_patterns"] = new[] { templatePattern }
            };

            // Extract settings and mappings from the mapping file
            var template = new Dictionary<string, object>();

            if (mappingDoc.RootElement.TryGetProperty("settings", out var settings))
                template["settings"] = JsonSerializer.Deserialize<object>(settings.GetRawText())!;

            if (mappingDoc.RootElement.TryGetProperty("mappings", out var mappings))
                template["mappings"] = JsonSerializer.Deserialize<object>(mappings.GetRawText())!;

            templateBody["template"] = template;

            var json = JsonSerializer.Serialize(templateBody, new JsonSerializerOptions { WriteIndented = false });
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PutAsync($"_index_template/{templateName}", content, ct);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Created index template '{Template}' matching '{Pattern}' from '{File}'",
                    templateName, templatePattern, Path.GetFileName(filePath));
            }
            else
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                _logger.LogError(
                    "Failed to create index template '{Template}': {Body}",
                    templateName, body[..Math.Min(500, body.Length)]);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating index template for pattern '{Pattern}' from {File}",
                indexPattern, filePath);
        }
    }
}

