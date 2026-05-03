using IndexSync.Checkpoints;
using IndexSync.Configuration;
using IndexSync.Health;
using IndexSync.Indexing;
using IndexSync.Pipeline;
using IndexSync.Scripting;
using IndexSync.Sources;
using Serilog;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

// ─── Load YAML configuration ─────────────────────────────────────
var configPath = Path.Combine(AppContext.BaseDirectory, "config", "sync.yaml");
if (!File.Exists(configPath))
{
    // Fallback: check current directory
    configPath = Path.Combine(Directory.GetCurrentDirectory(), "config", "sync.yaml");
}

if (!File.Exists(configPath))
{
    Console.Error.WriteLine($"Configuration file not found: {configPath}");
    return 1;
}

var yamlContent = File.ReadAllText(configPath);
yamlContent = ConfigExpander.ExpandEnvironmentVariables(yamlContent,
    warning => Console.Error.WriteLine($"[config] {warning}"));
var deserializer = new DeserializerBuilder()
    .WithNamingConvention(UnderscoredNamingConvention.Instance)
    .IgnoreUnmatchedProperties()
    .Build();

var syncConfig = deserializer.Deserialize<SyncConfig>(yamlContent);

// ─── Configure Serilog ────────────────────────────────────────────
var logLevel = syncConfig.LogLevel.ToLowerInvariant() switch
{
    "debug" => Serilog.Events.LogEventLevel.Debug,
    "warning" => Serilog.Events.LogEventLevel.Warning,
    "error" => Serilog.Events.LogEventLevel.Error,
    _ => Serilog.Events.LogEventLevel.Information
};

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Is(logLevel)
    .WriteTo.Console(
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}",
        theme: Serilog.Sinks.SystemConsole.Themes.AnsiConsoleTheme.Code)
    .CreateLogger();

// ─── Build Host ───────────────────────────────────────────────────
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog();

// Register singleton configs
builder.Services.AddSingleton(syncConfig);
builder.Services.AddSingleton(syncConfig.Elasticsearch);
builder.Services.AddSingleton(syncConfig.Checkpoint);
builder.Services.AddSingleton(syncConfig.Health);

// Startup gate: SyncJobWorkers wait for StartupService to complete
builder.Services.AddSingleton(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

// Register checkpoint store
builder.Services.AddSingleton<ICheckpointStore>(sp =>
    new SqliteCheckpointStore(
        syncConfig.Checkpoint.ConnectionString,
        sp.GetRequiredService<ILogger<SqliteCheckpointStore>>()));

// Register script engine
builder.Services.AddSingleton<IScriptEngine>(sp =>
    new RoslynScriptEngine(
        sp.GetRequiredService<ILogger<RoslynScriptEngine>>(),
        syncConfig));


// Register ES indexer for Elasticsearch-targeted jobs (shared singleton for efficiency)
// Non-ES targets create their own indexer per-job below.
ElasticsearchIndexer? sharedEsIndexer = null;
if (syncConfig.DevMode?.Enabled != true || !syncConfig.DevMode.SkipIndexing)
{
    var hasEsJobs = syncConfig.Jobs.Any(j => j.Enabled &&
        (string.IsNullOrEmpty(j.Target.Type) || j.Target.Type.Equals("elasticsearch", StringComparison.OrdinalIgnoreCase)));
    if (hasEsJobs)
    {
        // Will be created lazily in the job loop
    }
}

// Register index mapping manager (ES only)
builder.Services.AddSingleton(sp =>
    new IndexMappingManager(
        syncConfig.Elasticsearch,
        sp.GetRequiredService<ILogger<IndexMappingManager>>()));

// Register health check
builder.Services.AddHostedService(sp =>
    new HealthCheckService(
        syncConfig.Health,
        sp.GetRequiredService<ILogger<HealthCheckService>>()));

// Register a startup service to initialize everything
builder.Services.AddHostedService<StartupService>();

// Register a sync job worker for each enabled job
foreach (var job in syncConfig.Jobs.Where(j => j.Enabled))
{
    builder.Services.AddHostedService(sp =>
    {
        var logger = sp.GetRequiredService<ILogger<SyncJobWorker>>();
        var pipelineLogger = sp.GetRequiredService<ILogger<SyncPipeline>>();
        var scriptEngine = sp.GetRequiredService<IScriptEngine>();
        var checkpointStore = sp.GetRequiredService<ICheckpointStore>();

        // Create data source based on type
        IDataSource source = job.Source.Type.ToLowerInvariant() switch
        {
            "sqlserver" => new SqlServerSource(job.Source, sp.GetRequiredService<ILogger<SqlServerSource>>(), sp.GetRequiredService<IConfiguration>()),
            "mongodb" => new MongoDbSource(job.Source, sp.GetRequiredService<ILogger<MongoDbSource>>(), sp.GetRequiredService<IConfiguration>()),
            _ => throw new InvalidOperationException($"Unknown source type: {job.Source.Type}")
        };

        // Create indexer per-job based on target type
        IDocumentIndexer indexer;
        if (syncConfig.DevMode?.Enabled == true && syncConfig.DevMode.SkipIndexing)
        {
            indexer = new NullIndexer(sp.GetRequiredService<ILogger<NullIndexer>>());
        }
        else
        {
            indexer = (job.Target.Type?.ToLowerInvariant() ?? "elasticsearch") switch
            {
                "mongodb" => new MongoDbIndexer(job.Target, sp.GetRequiredService<ILogger<MongoDbIndexer>>()),
                "sqlserver" => new SqlServerIndexer(job.Target, sp.GetRequiredService<ILogger<SqlServerIndexer>>()),
                _ => sharedEsIndexer ??= new ElasticsearchIndexer(
                    syncConfig.Elasticsearch,
                    sp.GetRequiredService<ILogger<ElasticsearchIndexer>>()),
            };
        }

        return new SyncJobWorker(job, source, scriptEngine, indexer,
            checkpointStore, logger, pipelineLogger, syncConfig,
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<TaskCompletionSource>());
    });
}

var host = builder.Build();

Log.Information("IndexSync starting with {Count} job(s)", syncConfig.Jobs.Count(j => j.Enabled));

try
{
    await host.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "IndexSync terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

// ─── Startup Service ──────────────────────────────────────────────
/// <summary>
/// Initializes checkpoint store, compiles scripts, and applies ES mappings on startup.
/// </summary>
public class StartupService : BackgroundService
{
    private readonly ICheckpointStore _checkpointStore;
    private readonly IScriptEngine _scriptEngine;
    private readonly IndexMappingManager _mappingManager;
    private readonly SyncConfig _config;
    private readonly ILogger<StartupService> _logger;
    private readonly TaskCompletionSource _startupGate;

    public StartupService(
        ICheckpointStore checkpointStore,
        IScriptEngine scriptEngine,
        IndexMappingManager mappingManager,
        SyncConfig config,
        ILogger<StartupService> logger,
        TaskCompletionSource startupGate)
    {
        _checkpointStore = checkpointStore;
        _scriptEngine = scriptEngine;
        _mappingManager = mappingManager;
        _config = config;
        _logger = logger;
        _startupGate = startupGate;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var isDevMode = _config.DevMode?.Enabled == true;

        // Startup Banner
        _logger.LogInformation("─── STARTUP ────────────────────────────────────────────────────────");
        _logger.LogInformation("╔══════════════════════════════════════════════════╗");
        _logger.LogInformation("║  IndexSync v1.0.0                                ║");
        _logger.LogInformation("║  Mode: {Mode,-41} ║", isDevMode ? "⚠ DEV MODE" : "PRODUCTION");
        _logger.LogInformation("║  Jobs: {Enabled} enabled / {Total} total                 ║", 
            _config.Jobs.Count(j => j.Enabled), _config.Jobs.Count);
        if (isDevMode)
        {
            _logger.LogInformation("║  Dev Options: Max rows: {Max}, Skip index: {SkipIdx,-6} ║", 
                _config.DevMode!.MaxRows, _config.DevMode.SkipIndexing ? "ON" : "OFF");
        }
        _logger.LogInformation("╚══════════════════════════════════════════════════╝");

        try
        {
            // 1. Initialize checkpoint store
            if (!isDevMode || !_config.DevMode!.SkipCheckpoint)
            {
                await _checkpointStore.InitializeAsync(stoppingToken);
                _logger.LogInformation("[startup] Checkpoint store initialized (SQLite)");
            }
            else
            {
                _logger.LogInformation("[startup] Checkpoint initialization skipped (dev mode)");
            }

            // 2. Compile C# scripts
            foreach (var job in _config.Jobs.Where(j => j.Enabled && !string.IsNullOrEmpty(j.ScriptFile)))
            {
                var scriptPath = Path.IsPathRooted(job.ScriptFile!)
                    ? job.ScriptFile!
                    : Path.Combine(AppContext.BaseDirectory, job.ScriptFile!);

                if (File.Exists(scriptPath))
                {
                    var scriptSw = System.Diagnostics.Stopwatch.StartNew();
                    await _scriptEngine.CompileAsync(job.Name, scriptPath, stoppingToken);
                    scriptSw.Stop();
                }
                else
                {
                    _logger.LogWarning("Script file not found for job '{Job}': {Path}", job.Name, scriptPath);
                }
            }

            // 3. Apply ES index mappings
            if (!isDevMode || !_config.DevMode!.SkipMapping)
            {
                await _mappingManager.ApplyAllMappingsAsync(stoppingToken);
                _logger.LogInformation("[startup] Index mappings verified/applied");
            }
            else
            {
                _logger.LogInformation("[startup] Index mappings skipped (dev mode)");
            }

            sw.Stop();
            _logger.LogInformation("[startup] Initialization completed in {Elapsed:0.0}s\n", sw.Elapsed.TotalSeconds);
            _logger.LogInformation("─── RUNTIME ────────────────────────────────────────────────────────");

            // Signal all SyncJobWorkers that startup is complete
            _startupGate.TrySetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Startup initialization failed");
            _startupGate.TrySetException(ex);
            throw; // Stop the host if initialization fails
        }
    }
}
