using System.Collections.Concurrent;
using IndexSync.Configuration;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace IndexSync.Scripting;

public class RoslynScriptEngine : IScriptEngine
{
    // Cache stores the compiled delegate + source lines for error context
    private readonly ConcurrentDictionary<string, (ScriptRunner<object?> Runner, string[] Lines)> _cache = new();
    private readonly ILogger<RoslynScriptEngine> _logger;
    private readonly ScriptOptions _options;
    private readonly HttpClient _sharedHttpClient;
    private readonly TikaClient? _tikaClient;
    private readonly MinioStorage? _minioClient;
    private readonly ScriptMongoDbClient? _mongoDbClient;
    private readonly ScriptSqlServerClient? _sqlServerClient;
    private readonly ScriptElasticClient? _elasticClient;

    public RoslynScriptEngine(ILogger<RoslynScriptEngine> logger, SyncConfig config)
    {
        _logger = logger;

        // Shared HttpClient for scripts
        _sharedHttpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        // Tika client (optional - configured via config)
        var tikaUrl = config.Tika.Url;
        if (!string.IsNullOrEmpty(tikaUrl))
        {
            if (config.Tika.IgnoreSslErrors)
                logger.LogWarning("[Tika] SSL certificate validation is DISABLED (ignore_ssl_errors=true). Do not use in production.");

            _tikaClient = new TikaClient(tikaUrl, config.Tika.IgnoreSslErrors);
            _logger.LogInformation("Tika client configured: {Url}", tikaUrl);
        }

        // MinIO client (optional - configured via config)
        var minioEndpoint = config.Minio.Endpoint;
        if (!string.IsNullOrEmpty(minioEndpoint))
        {
            if (config.Minio.IgnoreSslErrors)
                logger.LogWarning("[MinIO] SSL certificate validation is DISABLED (ignore_ssl_errors=true). Do not use in production.");

            _minioClient = new MinioStorage(
                endpoint: minioEndpoint,
                accessKey: config.Minio.AccessKey ?? "",
                secretKey: config.Minio.SecretKey ?? "",
                defaultBucket: config.Minio.DefaultBucket,
                useSsl: config.Minio.UseSsl,
                ignoreSslErrors: config.Minio.IgnoreSslErrors);
            _logger.LogInformation("MinIO client configured: {Endpoint}", minioEndpoint);
        }

        // MongoDB client for scripts (optional)
        if (config.ScriptMongodb != null && !string.IsNullOrEmpty(config.ScriptMongodb.ConnectionString)
            && !string.IsNullOrEmpty(config.ScriptMongodb.Database))
        {
            _mongoDbClient = new ScriptMongoDbClient(
                config.ScriptMongodb.ConnectionString,
                config.ScriptMongodb.Database);
            _logger.LogInformation("Script MongoDB client configured: {Database}", config.ScriptMongodb.Database);
        }

        // SQL Server client for scripts (optional)
        if (config.ScriptSqlserver != null && !string.IsNullOrEmpty(config.ScriptSqlserver.ConnectionString))
        {
            _sqlServerClient = new ScriptSqlServerClient(config.ScriptSqlserver.ConnectionString);
            _logger.LogInformation("Script SQL Server client configured");
        }

        // Elasticsearch client for scripts (optional — falls back to global ES config)
        if (config.ScriptElasticsearch != null && config.ScriptElasticsearch.Urls.Count > 0)
        {
            _elasticClient = new ScriptElasticClient(
                config.ScriptElasticsearch.Urls.First(),
                config.ScriptElasticsearch.Username,
                config.ScriptElasticsearch.Password,
                config.ScriptElasticsearch.IgnoreSslErrors);
            _logger.LogInformation("Script Elasticsearch client configured: {Url}", config.ScriptElasticsearch.Urls.First());
        }
        else if (config.Elasticsearch.Urls.Count > 0)
        {
            // Reuse global ES config
            _elasticClient = new ScriptElasticClient(
                config.Elasticsearch.Urls.First(),
                config.Elasticsearch.Username,
                config.Elasticsearch.Password,
                config.Elasticsearch.IgnoreSslErrors);
            _logger.LogInformation("Script Elasticsearch client reusing global config: {Url}", config.Elasticsearch.Urls.First());
        }

        // Configure script options with common imports + HTTP/IO references
        _options = ScriptOptions.Default
            .WithEmitDebugInformation(true)       // embeds line numbers in PDB for runtime stack traces
            .WithOptimizationLevel(Microsoft.CodeAnalysis.OptimizationLevel.Debug)
            .WithFileEncoding(System.Text.Encoding.UTF8) // required by CS8055 when EmitDebugInformation is on
            .AddReferences(
                typeof(object).Assembly,
                typeof(Enumerable).Assembly,
                typeof(Convert).Assembly,
                typeof(System.Text.Json.JsonSerializer).Assembly,
                typeof(Dictionary<,>).Assembly,
                typeof(HttpClient).Assembly,
                typeof(System.Net.Http.HttpContent).Assembly,
                typeof(Uri).Assembly,
                typeof(System.Net.IPAddress).Assembly,
                typeof(System.IO.Stream).Assembly,
                typeof(System.Text.Encoding).Assembly,
                typeof(TikaClient).Assembly,
                typeof(MongoDB.Bson.BsonDocument).Assembly,
                typeof(MongoDB.Driver.MongoClient).Assembly,
                typeof(Microsoft.Data.SqlClient.SqlConnection).Assembly
            )
            .AddImports(
                "System",
                "System.Linq",
                "System.Collections.Generic",
                "System.Text.Json",
                "System.Globalization",
                "System.Net.Http",
                "System.IO",
                "System.Text",
                "System.Threading.Tasks"
            );
    }

    public async Task CompileAsync(string name, string scriptFilePath, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var code = await File.ReadAllTextAsync(scriptFilePath, ct);

            // WithFilePath maps debug symbols back to the .csx file so stack traces show the real path
            var script = CSharpScript.Create<object?>(
                code,
                _options.WithFilePath(scriptFilePath),
                globalsType: typeof(ScriptGlobals));

            // Compile to check for errors
            var diagnostics = script.Compile(ct);
            var errors   = diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
            var warnings = diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).ToList();

            if (errors.Count > 0)
            {
                _logger.LogError("Script '{Name}' failed to compile — {Count} error(s):", name, errors.Count);
                foreach (var error in errors)
                {
                    var span = error.Location.GetLineSpan();
                    var line = span.StartLinePosition.Line + 1;      // 1-indexed
                    var col  = span.StartLinePosition.Character + 1;
                    _logger.LogError("  [{Id}] Line {Line}, Col {Col}: {Message}",
                        error.Id, line, col, error.GetMessage());
                }
                throw new InvalidOperationException(
                    $"Script '{name}' has {errors.Count} compile error(s). See logs above.");
            }

            if (warnings.Count > 0)
            {
                foreach (var warn in warnings)
                {
                    var span = warn.Location.GetLineSpan();
                    var line = span.StartLinePosition.Line + 1;
                    var col  = span.StartLinePosition.Character + 1;
                    _logger.LogWarning("Script '{Name}' warning [{Id}] Line {Line}, Col {Col}: {Message}",
                        name, warn.Id, line, col, warn.GetMessage());
                }
            }

            // Cache the compiled script runner + source lines for error context
            var runner = script.CreateDelegate();
            var sourceLines = code.Split('\n');
            _cache[name] = (runner, sourceLines);

            sw.Stop();
            _logger.LogInformation("[startup] Script '{Name}' compiled in {Elapsed}ms from {Path}",
                name, sw.ElapsedMilliseconds, scriptFilePath);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Failed to compile script '{Name}' from {Path}", name, scriptFilePath);
            throw;
        }
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ExecuteAsync(
        string name,
        Dictionary<string, object?> doc,
        CancellationToken ct = default)
    {
        if (!_cache.TryGetValue(name, out var entry))
            throw new InvalidOperationException($"Script '{name}' not found. Was it compiled?");

        var (runner, scriptLines) = entry;

        var globals = new ScriptGlobals
        {
            doc = doc,
            http = _sharedHttpClient,
            tika = _tikaClient ?? new TikaClient("http://localhost:9998"),
            minio = _minioClient ?? new MinioStorage("localhost:9000", "", "", null, false),
            mongodb = _mongoDbClient,
            sqlserver = _sqlServerClient,
            elastic = _elasticClient,
            log = msg => _logger.LogInformation("[{ScriptName}] {Message}", name, msg)
        };

        try
        {
            var result = await runner(globals, ct);

            // Script can return:
            // 1. List<Dictionary<string, object?>> → multiple documents (chunking)
            // 2. Dictionary<string, object?> → single document
            // 3. null → skip this row

            if (result is List<Dictionary<string, object?>> docList)
                return docList;

            if (result is IList<object?> objList)
            {
                // Handle case where script returns a generic list
                var docs = new List<Dictionary<string, object?>>();
                foreach (var item in objList)
                {
                    if (item is Dictionary<string, object?> d)
                        docs.Add(d);
                }
                return docs;
            }

            if (result is Dictionary<string, object?> singleDoc)
                return [singleDoc];

            if (result == null)
                return [];

            // If script didn't explicitly return, the doc was modified in-place
            return [globals.doc];
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Try to extract a meaningful doc identifier for context
            var docId = doc.TryGetValue("_id", out var v1) ? v1
                      : doc.TryGetValue("Id",  out var v2) ? v2
                      : doc.TryGetValue("id",  out var v3) ? v3
                      : null;
            var docIdStr = docId?.ToString() ?? "(no id)";

            // Unwrap Roslyn CompilationErrorException to show each inner error clearly
            if (ex is Microsoft.CodeAnalysis.Scripting.CompilationErrorException cee)
            {
                _logger.LogError("Script '{Name}' runtime compile error (doc id={DocId}):", name, docIdStr);
                foreach (var diag in cee.Diagnostics)
                {
                    var span = diag.Location.GetLineSpan();
                    var line = span.StartLinePosition.Line + 1;
                    var col  = span.StartLinePosition.Character + 1;
                    _logger.LogError("  [{Id}] Line {Line}, Col {Col}: {Message}",
                        diag.Id, line, col, diag.GetMessage());
                }
                return [];
            }

            // Build a clean exception chain (Type: Message) without noise
            var chain = new System.Text.StringBuilder();
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (chain.Length > 0) chain.Append(" → ");
                chain.Append(e.GetType().Name).Append(": ").Append(e.Message);
            }

            // Extract script line number from stack trace
            // With EmitDebugInformation + WithFilePath, frames look like:
            //   at Submission#0... in G:\scripts\client.csx:line 42
            // Without file path (fallback), frames look like:
            //   at Submission#0... in :line 42
            var stackTrace = ex.StackTrace ?? "";
            var lineMatch = System.Text.RegularExpressions.Regex.Match(
                stackTrace, @":line (\d+)", System.Text.RegularExpressions.RegexOptions.Multiline);

            int? errorLineNum = null;
            if (lineMatch.Success && int.TryParse(lineMatch.Groups[1].Value, out var parsedLine))
                errorLineNum = parsedLine;

            // Build code context block (±2 lines around the error)
            string? codeContext = null;
            if (errorLineNum.HasValue)
            {
                var errIdx  = errorLineNum.Value - 1; // 0-indexed
                var fromIdx = Math.Max(0, errIdx - 2);
                var toIdx   = Math.Min(scriptLines.Length - 1, errIdx + 2);
                var ctx = new System.Text.StringBuilder();
                for (int i = fromIdx; i <= toIdx; i++)
                {
                    var marker = (i == errIdx) ? ">>>" : "   ";
                    ctx.AppendLine($"{marker} {i + 1,4} | {scriptLines[i]}");
                }
                codeContext = ctx.ToString().TrimEnd();
            }

            // Log: exception chain + code context (if available)
            if (codeContext != null)
                _logger.LogError(
                    "Script '{Name}' error (doc id={DocId}) at line {Line}:\n{Chain}\n\nCode context:\n{Context}",
                    name, docIdStr, errorLineNum, chain, codeContext);
            else
                _logger.LogError(
                    "Script '{Name}' error (doc id={DocId}): {Chain}",
                    name, docIdStr, chain);

            return []; // Skip this document on error
        }
    }

    public bool HasScript(string name) => _cache.ContainsKey(name);
}
