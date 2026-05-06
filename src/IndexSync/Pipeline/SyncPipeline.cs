using System.Threading.Channels;
using IndexSync.Checkpoints;
using IndexSync.Configuration;
using IndexSync.Indexing;
using IndexSync.Scripting;
using IndexSync.Sources;

namespace IndexSync.Pipeline;

/// <summary>
/// Core sync pipeline orchestrator.
/// Runs 3 concurrent stages connected by Channels:
///   Stage 1 (Reader) → Channel A → Stage 2 (Transform) → Channel B → Stage 3 (Indexer)
/// </summary>
public class SyncPipeline
{
    private readonly JobConfig _job;
    private readonly IDataSource _source;
    private readonly IScriptEngine _scriptEngine;
    private readonly IDocumentIndexer _indexer;
    private readonly ICheckpointStore _checkpointStore;
    private readonly ILogger<SyncPipeline> _logger;

    private readonly SyncConfig _config;

    public SyncPipeline(
        JobConfig job,
        IDataSource source,
        IScriptEngine scriptEngine,
        IDocumentIndexer indexer,
        ICheckpointStore checkpointStore,
        ILogger<SyncPipeline> logger,
        SyncConfig config)
    {
        _job = job;
        _source = source;
        _scriptEngine = scriptEngine;
        _indexer = indexer;
        _checkpointStore = checkpointStore;
        _logger = logger;
        _config = config;
    }

    /// <summary>
    /// Execute one sync cycle: read → transform → index → checkpoint.
    /// Returns pipeline metrics for this cycle.
    /// </summary>
    public async Task<PipelineMetrics> ExecuteAsync(int cycleNumber, CancellationToken ct, string? watermarkOverride = null, long windowSizeOverride = 0)
    {
        var metrics = new PipelineMetrics { CycleNumber = cycleNumber };
        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        
        var isDevMode = _config.DevMode?.Enabled == true;
        var skipCheckpoint = isDevMode && _config.DevMode!.SkipCheckpoint;

        // Get current checkpoint
        // Priority: watermarkOverride (in-memory) → checkpoint store → null
        string? currentWatermark = watermarkOverride;
        
        if (string.IsNullOrEmpty(currentWatermark) && !skipCheckpoint)
        {
            var checkpoint = await _checkpointStore.GetAsync(_job.Name, ct);
            currentWatermark = checkpoint?.WatermarkValue;
        }

        _logger.LogInformation("[{Job}] Sync from watermark={Watermark}",
            _job.Name, currentWatermark ?? "(initial full sync)");;

        var pipelineConfig = _job.Pipeline;

        // Create bounded channels
        var channelA = Channel.CreateBounded<Dictionary<string, object?>>(
            new BoundedChannelOptions(pipelineConfig.ReaderChannelSize)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = true
            });

        var channelB = Channel.CreateBounded<Dictionary<string, object?>>(
            new BoundedChannelOptions(pipelineConfig.IndexerChannelSize)
            {
                FullMode = BoundedChannelFullMode.Wait
            });

        string? maxWatermark = null;
        int totalIndexed = 0;
        Exception? pipelineError = null;

        // Run all 3 stages concurrently
        var readerTask = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                maxWatermark = await _source.ReadAsync(currentWatermark, channelA.Writer, ct, windowSizeOverride);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[{Job}] Reader stage error", _job.Name);
                pipelineError = ex;
            }
            finally
            {
                channelA.Writer.TryComplete();
                sw.Stop();
                metrics.ReaderDuration = sw.Elapsed;
            }
        }, ct);

        var transformTask = RunTransformStageAsync(channelA.Reader, channelB.Writer, pipelineConfig, metrics, ct);

        var indexerTask = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                totalIndexed = await RunIndexerStageAsync(channelB.Reader, pipelineConfig, metrics, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[{Job}] Indexer stage error", _job.Name);
                pipelineError = ex;
            }
            finally
            {
                sw.Stop();
                metrics.IndexerDuration = sw.Elapsed;
            }
        }, ct);

        // Wait for all stages to complete
        await Task.WhenAll(readerTask, transformTask, indexerTask);

        // Rethrow if pipeline had an error
        if (pipelineError != null)
            throw pipelineError;

        totalSw.Stop();
        metrics.TotalDuration = totalSw.Elapsed;

        // Dev Mode Sample Output
        if (isDevMode && _sampleDocs.Count > 0 && _config.DevMode!.PrintSample > 0)
        {
            _logger.LogInformation("[{Job}] ── Sample Output ({Count} of {Total} docs) ─────────",
                _job.Name, _sampleDocs.Count, metrics.DocsTransformed);

            foreach (var sampleDoc in _sampleDocs)
            {
                if (_config.DevMode.PrintFormat == "table")
                {
                    // Print table format (max 8 cols)
                    var keys = sampleDoc.Keys.Take(8).ToList();
                    var line = string.Join(" | ", keys.Select(k => 
                    {
                        var val = sampleDoc[k]?.ToString() ?? "null";
                        return val.Length > 50 ? val[..47] + "..." : val;
                    }));
                    _logger.LogInformation(line);
                }
                else
                {
                    _logger.LogInformation("\n{Json}\n───────────────────────────────────────────────",
                        System.Text.Json.JsonSerializer.Serialize(sampleDoc, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                }
            }
        }

        // Save checkpoint if we processed data AND not skipping in dev mode
        if (maxWatermark != null && !skipCheckpoint)
        {
            var newCheckpoint = new Checkpoint
            {
                JobName = _job.Name,
                WatermarkValue = maxWatermark,
                WatermarkType = _job.Source.Watermark.Type.ToString().ToLowerInvariant(),
                UpdatedAt = DateTime.UtcNow
            };
            await _checkpointStore.SaveAsync(newCheckpoint, ct);
            _logger.LogDebug("[{Job}] Saved checkpoint: {Watermark}", _job.Name, maxWatermark);
        }

        // Always track last watermark for in-memory advancement
        metrics.LastWatermark = maxWatermark ?? currentWatermark;

        return metrics;
    }

    private readonly List<Dictionary<string, object?>> _sampleDocs = new();

    /// <summary>
    /// Stage 2: Transform — N parallel workers reading from Channel A, writing to Channel B.
    /// </summary>
    private async Task RunTransformStageAsync(
        ChannelReader<Dictionary<string, object?>> reader,
        ChannelWriter<Dictionary<string, object?>> writer,
        PipelineConfig config,
        PipelineMetrics metrics,
        CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hasScript = _scriptEngine.HasScript(_job.Name);
        var workerCount = hasScript ? config.TransformWorkers : 1;

        var workers = Enumerable.Range(0, workerCount).Select(workerId => Task.Run(async () =>
        {
            try
            {
                await foreach (var row in reader.ReadAllAsync(ct))
                {
                    Interlocked.Increment(ref rowCountRef);

                    if (hasScript)
                    {
                        var docCopy = new Dictionary<string, object?>(row);
                        var results = await _scriptEngine.ExecuteAsync(_job.Name, docCopy, ct);

                        if (results.Count == 0)
                        {
                            Interlocked.Increment(ref skippedCountRef);
                        }
                        else
                        {
                            foreach (var result in results)
                            {
                                await writer.WriteAsync(result, ct);
                                Interlocked.Increment(ref transformedCountRef);
                                TryCaptureSample(result);
                            }
                        }
                    }
                    else
                    {
                        await writer.WriteAsync(row, ct);
                        Interlocked.Increment(ref transformedCountRef);
                        TryCaptureSample(row);
                    }
                }
            }
            catch (OperationCanceledException) { /* expected on shutdown */ }
            catch (Exception ex)
            {
                Interlocked.Increment(ref errorCountRef);
                _logger.LogError(ex, "[{Job}] Transform worker {Id} error", _job.Name, workerId);
            }
        }, ct));

        try
        {
            await Task.WhenAll(workers);
        }
        finally
        {
            writer.TryComplete();
            sw.Stop();
            metrics.TransformDuration = sw.Elapsed;
            metrics.RowsRead = rowCountRef;
            metrics.DocsTransformed = transformedCountRef;
            metrics.DocsSkipped = skippedCountRef;
            metrics.ScriptErrors = errorCountRef;
        }
    }

    private int rowCountRef = 0;
    private int transformedCountRef = 0;
    private int skippedCountRef = 0;
    private int errorCountRef = 0;

    private void TryCaptureSample(Dictionary<string, object?> doc)
    {
        var isDevMode = _config.DevMode?.Enabled == true;
        if (!isDevMode || _sampleDocs.Count >= _config.DevMode!.PrintSample) return;
        
        lock (_sampleDocs)
        {
            if (_sampleDocs.Count < _config.DevMode!.PrintSample)
            {
                _sampleDocs.Add(new Dictionary<string, object?>(doc));
            }
        }
    }

    /// <summary>
    /// Stage 3: Indexer — Reads from Channel B, batches documents, bulk indexes to ES.
    /// </summary>
    private async Task<int> RunIndexerStageAsync(
        ChannelReader<Dictionary<string, object?>> reader,
        PipelineConfig config,
        PipelineMetrics metrics,
        CancellationToken ct)
    {
        var batch = new List<Dictionary<string, object?>>(config.BulkSize);
        var flushInterval = TimeSpan.FromSeconds(config.FlushIntervalSeconds);
        var lastFlush = DateTime.UtcNow;
        int totalIndexed = 0;
        long currentBatchBytes = 0;

        await foreach (var doc in reader.ReadAllAsync(ct))
        {
            // Estimate serialized size of this document (action line ~80 bytes + doc JSON)
            var docJson = System.Text.Json.JsonSerializer.Serialize(doc);
            var estimatedBytes = System.Text.Encoding.UTF8.GetByteCount(docJson) + 80;

            batch.Add(doc);
            currentBatchBytes += estimatedBytes;

            var countFull = batch.Count >= config.BulkSize;
            var bytesFull  = currentBatchBytes >= config.MaxBulkBytes;
            var timedOut   = DateTime.UtcNow - lastFlush > flushInterval;

            if (countFull || bytesFull || timedOut)
            {
                if (bytesFull && !countFull)
                    _logger.LogDebug("[{Job}] Flushing early: batch size {Bytes:N0} bytes reached MaxBulkBytes limit ({Docs} docs)",
                        _job.Name, currentBatchBytes, batch.Count);

                metrics.BulkRequests++;
                totalIndexed += await FlushBatchAsync(batch, metrics, ct);
                batch.Clear();
                currentBatchBytes = 0;
                lastFlush = DateTime.UtcNow;
            }
        }

        // Flush remaining
        if (batch.Count > 0)
        {
            metrics.BulkRequests++;
            totalIndexed += await FlushBatchAsync(batch, metrics, ct);
        }

        metrics.DocsIndexed = totalIndexed;
        return totalIndexed;
    }

    private async Task<int> FlushBatchAsync(List<Dictionary<string, object?>> batch, PipelineMetrics metrics, CancellationToken ct)
    {
        if (batch.Count == 0) return 0;

        try
        {
            // Resolve target name based on target type
            var targetName = _job.Target.Type.ToLowerInvariant() switch
            {
                "mongodb" => _job.Target.Collection ?? _job.Target.Index,
                "sqlserver" => _job.Target.Table ?? _job.Target.Index,
                _ => _job.Target.Index // elasticsearch
            };

            var count = await _indexer.BulkIndexAsync(
                targetName,
                _job.Target.IdField,
                batch,
                _job.Target.RoutingField,
                _job.Target.WriteMode,
                ct);
            return count;
        }
        catch (Exception ex)
        {
            metrics.BulkRetries++; // Simplistic tracking here.
            _logger.LogError(ex, "[{Job}] Failed to flush batch of {Count} documents",
                _job.Name, batch.Count);
            return 0;
        }
    }
}
