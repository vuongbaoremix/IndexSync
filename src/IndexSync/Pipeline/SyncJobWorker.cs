using IndexSync.Checkpoints;
using IndexSync.Configuration;
using IndexSync.Indexing;
using IndexSync.Scripting;
using IndexSync.Sources;

namespace IndexSync.Pipeline;

/// <summary>
/// BackgroundService that runs a single sync job in a polling loop.
/// One instance per enabled job.
/// </summary>
public class SyncJobWorker : BackgroundService
{
    private readonly JobConfig _job;
    private readonly IDataSource _source;
    private readonly IScriptEngine _scriptEngine;
    private readonly IDocumentIndexer _indexer;
    private readonly ICheckpointStore _checkpointStore;
    private readonly ILogger<SyncJobWorker> _logger;
    private readonly ILogger<SyncPipeline> _pipelineLogger;
    private readonly SyncConfig _config;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly TaskCompletionSource _startupGate;

    public SyncJobWorker(
        JobConfig job,
        IDataSource source,
        IScriptEngine scriptEngine,
        IDocumentIndexer indexer,
        ICheckpointStore checkpointStore,
        ILogger<SyncJobWorker> logger,
        ILogger<SyncPipeline> pipelineLogger,
        SyncConfig config,
        IHostApplicationLifetime lifetime,
        TaskCompletionSource startupGate)
    {
        _job = job;
        _source = source;
        _scriptEngine = scriptEngine;
        _indexer = indexer;
        _checkpointStore = checkpointStore;
        _logger = logger;
        _pipelineLogger = pipelineLogger;
        _config = config;
        _lifetime = lifetime;
        _startupGate = startupGate;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Wait for StartupService to finish (script compilation, checkpoint init, mappings)
        await _startupGate.Task;

        _logger.LogInformation("Job '{Job}': started (polling every {Interval}s)",
            _job.Name, _job.Source.PollingIntervalSeconds);

        var pollingInterval = TimeSpan.FromSeconds(_job.Source.PollingIntervalSeconds);
        int cycleNumber = 0;
        var isDevMode = _config.DevMode?.Enabled == true;
        string? inMemoryWatermark = null; // Track watermark across cycles (for dev mode skip_checkpoint)

        // Adaptive window sizing for catch-up
        var isDateTime = _job.Source.Watermark.Type == Configuration.WatermarkType.DateTime;
        var baseWindowSize = _job.Source.Watermark.WindowSize;
        long effectiveWindowSize = baseWindowSize;
        int consecutiveEmptyCycles = 0;
        const int MaxWindowMultiplier = 32; // Max 32x original window size

        // Cached max ID for Int64 catch-up detection (refreshed every 30s)
        long? cachedMaxId = null;
        DateTime cachedMaxIdExpiry = DateTime.MinValue;
        const int MaxIdCacheSeconds = 30;

        while (!stoppingToken.IsCancellationRequested)
        {
            cycleNumber++;
            try
            {
                _logger.LogInformation("[{Job}] ── cycle #{Cycle} ─────────────────────────────", _job.Name, cycleNumber);

                var pipeline = new SyncPipeline(
                    _job, _source, _scriptEngine, _indexer,
                    _checkpointStore, _pipelineLogger, _config);

                var metrics = await pipeline.ExecuteAsync(cycleNumber, stoppingToken, inMemoryWatermark, effectiveWindowSize);
                inMemoryWatermark = metrics.LastWatermark;

                // Log cycle summary
                _logger.LogInformation("[{Job}] ── Summary ──────────────────────────────", _job.Name);
                _logger.LogInformation("                Reader:     {Count} rows in {Elapsed:0.0}s ({Rps:0} rows/s)",
                    metrics.RowsRead, metrics.ReaderDuration.TotalSeconds, metrics.ReaderRowsPerSec);
                _logger.LogInformation("                Transform:  {In} → {Out} docs in {Elapsed:0.0}s ({Rps:0} docs/s) | {Skipped} skipped | {Errors} errors",
                    metrics.RowsRead, metrics.DocsTransformed, metrics.TransformDuration.TotalSeconds, metrics.TransformDocsPerSec, metrics.DocsSkipped, metrics.ScriptErrors);
                
                if (isDevMode && _config.DevMode!.SkipIndexing)
                {
                    _logger.LogInformation("                Indexer:    SKIPPED (dev mode)");
                }
                else
                {
                    _logger.LogInformation("                Indexer:    {Count} docs in {Elapsed:0.0}s ({Rps:0} docs/s) | {Req} requests | {Retries} retries",
                        metrics.DocsIndexed, metrics.IndexerDuration.TotalSeconds, metrics.IndexerDocsPerSec, metrics.BulkRequests, metrics.BulkRetries);
                }

                _logger.LogInformation("                Total:      {Count} docs in {Elapsed:0.0}s ({Rps:0} docs/s)",
                    metrics.DocsIndexed, metrics.TotalDuration.TotalSeconds, metrics.OverallDocsPerSec);
                _logger.LogInformation("───────────────────────────────────────────────");

                if (isDevMode && _config.DevMode!.SingleCycle)
                {
                    _logger.LogInformation("Dev mode: single cycle completed, requesting host shutdown.");
                    _lifetime.StopApplication();
                    break;
                }

                // ── Adaptive catch-up logic ──────────────────────────────
                bool hasData = metrics.RowsRead > 0;
                bool isCatchingUp = false;

                if (isDateTime && baseWindowSize > 0 && inMemoryWatermark != null)
                {
                    // Use DateTimeOffset.Parse so that 'Z' and '+HH:mm' offsets are
                    // handled correctly before comparing to UtcNow.
                    if (DateTimeOffset.TryParse(inMemoryWatermark,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind,
                            out var wmDto))
                    {
                        var lagThreshold = DateTimeOffset.UtcNow.AddSeconds(-_job.Source.PollingIntervalSeconds);
                        isCatchingUp = wmDto.UtcDateTime < lagThreshold.UtcDateTime;
                    }
                }
                else if (!isDateTime && inMemoryWatermark != null)
                {
                    // Int64: query max ID to determine if still catching up (with cache)
                    if (DateTime.UtcNow >= cachedMaxIdExpiry)
                    {
                        cachedMaxId = await _source.GetMaxWatermarkAsync(stoppingToken);
                        cachedMaxIdExpiry = DateTime.UtcNow.AddSeconds(MaxIdCacheSeconds);
                        if (cachedMaxId.HasValue)
                            _logger.LogDebug("[{Job}] Max ID refreshed: {MaxId} (cached for {Sec}s)",
                                _job.Name, cachedMaxId.Value, MaxIdCacheSeconds);
                    }

                    if (cachedMaxId.HasValue && long.TryParse(inMemoryWatermark, out var currentId))
                    {
                        isCatchingUp = currentId < cachedMaxId.Value;
                        if (isCatchingUp)
                        {
                            _logger.LogDebug("[{Job}] Int64 catch-up: current={Current}, max={Max}, gap={Gap}",
                                _job.Name, currentId, cachedMaxId.Value, cachedMaxId.Value - currentId);
                                
                            // If we got NO data in this window, we are stuck in an empty gap.
                            // We MUST manually advance the watermark and save the checkpoint, 
                            // otherwise the next cycle will query the exact same window.
                            if (!hasData)
                            {
                                var nextId = Math.Min(currentId + effectiveWindowSize, cachedMaxId.Value);
                                inMemoryWatermark = nextId.ToString();
                                
                                if (!(isDevMode && _config.DevMode!.SkipCheckpoint))
                                {
                                    var newCheckpoint = new IndexSync.Checkpoints.Checkpoint
                                    {
                                        JobName = _job.Name,
                                        WatermarkValue = inMemoryWatermark,
                                        WatermarkType = "int64",
                                        UpdatedAt = DateTime.UtcNow
                                    };
                                    await _checkpointStore.SaveAsync(newCheckpoint, stoppingToken);
                                }
                                _logger.LogInformation("[{Job}] Fast-forwarded Int64 watermark across empty gap: {From} -> {To}", 
                                    _job.Name, currentId, nextId);
                            }
                        }
                    }
                }

                if (hasData)
                {
                    // Got data → reset adaptive window, poll immediately
                    consecutiveEmptyCycles = 0;
                    effectiveWindowSize = baseWindowSize;
                    await Task.Delay(100, stoppingToken);
                }
                else if (isCatchingUp)
                {
                    // Still catching up but no data → expand window to skip faster
                    consecutiveEmptyCycles++;

                    if (baseWindowSize > 0 && consecutiveEmptyCycles > 1)
                    {
                        // Cap the shift to 30 to avoid long overflow (1L << 63 = long.MinValue)
                        var shiftBy   = Math.Min(consecutiveEmptyCycles, 30);
                        var multiplier = Math.Min(1L << shiftBy, MaxWindowMultiplier);
                        effectiveWindowSize = baseWindowSize * multiplier;
                        _logger.LogInformation("[{Job}] Adaptive window: {Size}s ({Mult}x) — skipping empty period",
                            _job.Name, effectiveWindowSize, multiplier);
                    }
                    // No sleep — jump to next window immediately
                    await Task.Delay(50, stoppingToken);
                }
                else
                {
                    // ── Run-once exit check ──────────────────────────────
                    if (_job.RunOnce)
                    {
                        _logger.LogInformation("[{Job}] ✅ Run-once completed — caught up to current time. Job exiting.",
                            _job.Name);
                        break; // Only exits this job's loop, other jobs keep running
                    }

                    // Caught up to "now" — normal polling sleep
                    consecutiveEmptyCycles = 0;
                    effectiveWindowSize = baseWindowSize;
                    _logger.LogDebug("[{Job}] Waiting {Interval}s for next poll...", _job.Name, pollingInterval.TotalSeconds);
                    await Task.Delay(pollingInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // Graceful shutdown
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[{Job}] Cycle #{Cycle} failed. Retrying in {Interval}s...",
                    _job.Name, cycleNumber, _job.Source.PollingIntervalSeconds);
                try
                {
                    await Task.Delay(pollingInterval, stoppingToken);
                }
                catch (OperationCanceledException) { break; }
            }
        }

        _logger.LogInformation("[{Job}] stopped", _job.Name);
    }
}
