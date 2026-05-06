using System.Threading.Channels;
using IndexSync.Configuration;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace IndexSync.Sources;

public class MongoDbSource : IDataSource
{
    private readonly SourceConfig _config;
    private readonly BsonDocument[] _pipelineTemplate;
    private readonly BsonDocument[]? _maxIdPipelineTemplate;
    private readonly ILogger<MongoDbSource> _logger;
    private readonly DevModeConfig? _devMode;

    public MongoDbSource(SourceConfig config, ILogger<MongoDbSource> logger, Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    {
        _config = config;
        _logger = logger;
        _devMode = configuration?.GetSection("dev_mode").Get<DevModeConfig>();

        if (string.IsNullOrEmpty(config.PipelineFile))
            throw new ArgumentException("PipelineFile is required for MongoDB source");

        var pipelineJson = File.ReadAllText(config.PipelineFile);
        _pipelineTemplate = BsonSerializer.Deserialize<BsonArray>(pipelineJson)
            .Select(v => v.AsBsonDocument)
            .ToArray();

        // Load max ID pipeline for Int64 catch-up detection
        if (!string.IsNullOrEmpty(config.Watermark.MaxIdPipelineFile))
        {
            var maxIdPath = Path.IsPathRooted(config.Watermark.MaxIdPipelineFile)
                ? config.Watermark.MaxIdPipelineFile
                : Path.Combine(AppContext.BaseDirectory, config.Watermark.MaxIdPipelineFile);

            if (File.Exists(maxIdPath))
            {
                var maxIdJson = File.ReadAllText(maxIdPath);
                _maxIdPipelineTemplate = BsonSerializer.Deserialize<BsonArray>(maxIdJson)
                    .Select(v => v.AsBsonDocument)
                    .ToArray();
                logger.LogInformation("[MongoDbSource] Max ID pipeline loaded from {Path}", maxIdPath);
            }
            else
            {
                logger.LogWarning("[MongoDbSource] Max ID pipeline file not found: {Path}", maxIdPath);
            }
        }
    }

    public async Task<string?> ReadAsync(
        string? watermarkValue,
        ChannelWriter<Dictionary<string, object?>> writer,
        CancellationToken ct,
        long windowSizeOverride = 0)
    {
        var watermarkCol   = _config.Watermark.Column;
        var isDateTime     = _config.Watermark.Type == WatermarkType.DateTime;
        var overlapSeconds = _config.Watermark.OverlapSeconds;
        var batchSize      = _config.BatchSize;

        if (_devMode?.Enabled == true && _devMode.MaxRows > 0)
            batchSize = _devMode.MaxRows;

        // ── Compute window bounds ──────────────────────────────────
        BsonValue bsonFrom;
        BsonValue? bsonTo;
        string checkpointValue;
        var initialWatermark = _config.Watermark.InitialWatermark;

        if (isDateTime)
        {
            DateTime fromDt;
            if (watermarkValue != null)
                fromDt = DateTime.Parse(watermarkValue).AddSeconds(-overlapSeconds);
            else if (!string.IsNullOrEmpty(initialWatermark))
            {
                fromDt = DateTime.Parse(initialWatermark);
                _logger.LogInformation("[Reader] Initial sync from configured watermark: {From}", fromDt);
            }
            else
                fromDt = DateTime.MinValue;

            var now        = DateTime.UtcNow;
            var windowSize = windowSizeOverride > 0 ? windowSizeOverride : _config.Watermark.WindowSize;
            var toDt       = (windowSize > 0) ? Min(fromDt.AddSeconds(windowSize), now) : now;

            bsonFrom        = BsonValue.Create(fromDt);
            bsonTo          = BsonValue.Create(toDt);
            checkpointValue = toDt.ToString("O");
        }
        else
        {
            long fromVal;
            if (watermarkValue != null)
                fromVal = long.Parse(watermarkValue);
            else if (!string.IsNullOrEmpty(initialWatermark))
                fromVal = long.Parse(initialWatermark);
            else
                fromVal = 0L;

            var windowSize = windowSizeOverride > 0 ? windowSizeOverride : _config.Watermark.WindowSize;
            var toVal      = (windowSize > 0) ? fromVal + windowSize : long.MaxValue;

            bsonFrom        = BsonValue.Create(fromVal);
            bsonTo          = (windowSize > 0) ? BsonValue.Create(toVal) : null;
            checkpointValue = watermarkValue ?? "0";
        }

        // ── Connect and dispatch ───────────────────────────────────
        var client     = new MongoClient(_config.ConnectionString);
        var db         = client.GetDatabase(_config.Database);
        var collection = db.GetCollection<BsonDocument>(_config.Collection);

        return _config.ReadMode == MongoReadMode.Streaming
            ? await ReadStreamingAsync(bsonFrom, bsonTo, watermarkCol, isDateTime, checkpointValue, collection, batchSize, writer, ct)
            : await ReadPaginatedAsync(bsonFrom, bsonTo, watermarkCol, isDateTime, checkpointValue, collection, batchSize, writer, ct);
    }

    // ────────────────────────────────────────────────────────────
    // Mode 1: Paginated — client paginates with $skip/$limit loop
    // ────────────────────────────────────────────────────────────
    private async Task<string?> ReadPaginatedAsync(
        BsonValue bsonFrom, BsonValue? bsonTo,
        string watermarkCol, bool isDateTime, string checkpointValue,
        IMongoCollection<BsonDocument> collection, int batchSize,
        ChannelWriter<Dictionary<string, object?>> writer, CancellationToken ct)
    {
        string? maxWatermark = null;
        int totalRows = 0;
        int offset = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            _logger.LogInformation("[Reader][Paginated] Querying MongoDB {Db}.{Col}: window=({From}, {To}], batch_size={Batch}",
                _config.Database, _config.Collection, bsonFrom, bsonTo?.ToString() ?? "∞", batchSize);

            while (true)
            {
                var pageSw   = System.Diagnostics.Stopwatch.StartNew();
                var pipeline = BuildPipeline(bsonFrom, bsonTo, offset, batchSize);
                var options  = new AggregateOptions { AllowDiskUse = true };
                int batchCount = 0;

                using var cursor = await collection.AggregateAsync<BsonDocument>(
                    PipelineDefinition<BsonDocument, BsonDocument>.Create(pipeline),
                    options, cancellationToken: ct);

                while (await cursor.MoveNextAsync(ct))
                {
                    foreach (var doc in cursor.Current)
                    {
                        var row = BsonDocumentToDict(doc);

                        if (!isDateTime && row.TryGetValue(watermarkCol, out var wmVal) && wmVal != null)
                        {
                            var wmStr = wmVal.ToString()!;
                            if (maxWatermark == null || long.Parse(wmStr) > long.Parse(maxWatermark))
                                maxWatermark = wmStr;
                        }

                        await writer.WriteAsync(row, ct);
                        batchCount++;
                        totalRows++;
                    }
                }

                pageSw.Stop();

                if (batchCount < batchSize)
                {
                    if (batchCount > 0)
                        _logger.LogInformation("[Reader][Paginated] Page {Page}: {Count} rows in {Elapsed}ms (last page)",
                            (offset / batchSize) + 1, batchCount, pageSw.ElapsedMilliseconds);
                    break;
                }

                _logger.LogInformation("[Reader][Paginated] Page {Page}: {Count} rows in {Elapsed}ms, fetching next...",
                    (offset / batchSize) + 1, batchCount, pageSw.ElapsedMilliseconds);

                offset += batchSize;

                if (_devMode?.Enabled == true) break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MongoDB paginated read error");
            throw;
        }

        sw.Stop();
        if (totalRows > 0 || _devMode?.Enabled == true)
        {
            var rps = sw.Elapsed.TotalSeconds > 0 ? (int)(totalRows / sw.Elapsed.TotalSeconds) : 0;
            _logger.LogInformation("MongoDB [Paginated] read {Count} rows in {Elapsed}ms ({Rps} rows/s, {Pages} pages)",
                totalRows, sw.ElapsedMilliseconds, rps, (offset / batchSize) + 1);
        }

        return isDateTime ? checkpointValue : maxWatermark;
    }

    // ────────────────────────────────────────────────────────────
    // Mode 2: Streaming — single aggregate, server-side cursor
    // ────────────────────────────────────────────────────────────
    private async Task<string?> ReadStreamingAsync(
        BsonValue bsonFrom, BsonValue? bsonTo,
        string watermarkCol, bool isDateTime, string checkpointValue,
        IMongoCollection<BsonDocument> collection, int batchSize,
        ChannelWriter<Dictionary<string, object?>> writer, CancellationToken ct)
    {
        string? maxWatermark = null;
        int totalRows = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Dev mode row cap
        var devMaxRows = _devMode?.Enabled == true && _devMode.MaxRows > 0
            ? _devMode.MaxRows : int.MaxValue;

        try
        {
            _logger.LogInformation(
                "[Reader][Streaming] Querying MongoDB {Db}.{Col}: window=({From}, {To}], cursor_batch={Batch}",
                _config.Database, _config.Collection, bsonFrom, bsonTo?.ToString() ?? "∞", batchSize);

            var pipeline = BuildStreamingPipeline(bsonFrom, bsonTo);
            var options  = new AggregateOptions
            {
                AllowDiskUse = true,
                // BatchSize controls how many documents MongoDB sends per getMore round-trip.
                // Does NOT cap total results — the cursor streams everything in the window.
                // MongoDB keeps the cursor alive as long as MoveNextAsync is called continuously.
                BatchSize = batchSize
            };

            // Note: AggregateAsync may take several minutes on large windows (sorting/lookup).
            // The cursor won't return its first batch until the server has processed the pipeline.
            _logger.LogInformation("[Reader][Streaming] Waiting for MongoDB server to open cursor (may take time for large windows)...");
            var aggregateSw = System.Diagnostics.Stopwatch.StartNew();

            using var cursor = await collection.AggregateAsync<BsonDocument>(
                PipelineDefinition<BsonDocument, BsonDocument>.Create(pipeline),
                options, cancellationToken: ct);

            aggregateSw.Stop();
            _logger.LogInformation("[Reader][Streaming] Cursor opened in {Elapsed}ms, streaming documents...",
                aggregateSw.ElapsedMilliseconds);

            int batchNum = 0;
            bool finished = false;

            while (!finished && await cursor.MoveNextAsync(ct))
            {
                batchNum++;
                var batchSw    = System.Diagnostics.Stopwatch.StartNew();
                int batchCount = 0;

                foreach (var doc in cursor.Current)
                {
                    var row = BsonDocumentToDict(doc);

                    if (!isDateTime && row.TryGetValue(watermarkCol, out var wmVal) && wmVal != null)
                    {
                        var wmStr = wmVal.ToString()!;
                        if (maxWatermark == null || long.Parse(wmStr) > long.Parse(maxWatermark))
                            maxWatermark = wmStr;
                    }

                    await writer.WriteAsync(row, ct);
                    batchCount++;
                    totalRows++;

                    if (totalRows >= devMaxRows) { finished = true; break; }
                }

                batchSw.Stop();
                _logger.LogDebug("[Reader][Streaming] Server batch {Batch}: {Count} rows in {Elapsed}ms",
                    batchNum, batchCount, batchSw.ElapsedMilliseconds);

                // Log progress every 10 server batches so operator knows it's alive
                if (batchNum % 10 == 0)
                {
                    var rps = sw.Elapsed.TotalSeconds > 0 ? (int)(totalRows / sw.Elapsed.TotalSeconds) : 0;
                    _logger.LogInformation("[Reader][Streaming] Progress: {Total:N0} docs read, {Elapsed}s elapsed ({Rps} docs/s)",
                        totalRows, (int)sw.Elapsed.TotalSeconds, rps);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MongoDB streaming read error");
            throw;
        }


        sw.Stop();
        if (totalRows > 0 || _devMode?.Enabled == true)
        {
            var rps = sw.Elapsed.TotalSeconds > 0 ? (int)(totalRows / sw.Elapsed.TotalSeconds) : 0;
            _logger.LogInformation("MongoDB [Streaming] read {Count} rows in {Elapsed}ms ({Rps} rows/s)",
                totalRows, sw.ElapsedMilliseconds, rps);
        }

        return isDateTime ? checkpointValue : maxWatermark;
    }


    /// <summary>
    /// Build pipeline for <b>Paginated</b> mode: substitutes all 4 placeholders.
    /// </summary>
    private List<BsonDocument> BuildPipeline(BsonValue watermarkFrom, BsonValue? watermarkTo, int offset, int batchSize)
    {
        var substitutions = new Dictionary<string, BsonValue>
        {
            ["$$watermark_from"] = watermarkFrom,
            ["$$watermark_to"]   = watermarkTo ?? BsonNull.Value,
            ["$$offset"]         = new BsonInt32(offset),
            ["$$limit"]          = new BsonInt32(batchSize),
        };

        return _pipelineTemplate
            .Select(doc => (BsonDocument)SubstitutePlaceholders(doc.DeepClone(), substitutions))
            .ToList();
    }

    /// <summary>
    /// Build pipeline for <b>Streaming</b> mode: substitutes only watermark placeholders.
    /// The pipeline must NOT contain $$offset or $$limit — cursor handles batching internally.
    /// </summary>
    private List<BsonDocument> BuildStreamingPipeline(BsonValue watermarkFrom, BsonValue? watermarkTo)
    {
        var substitutions = new Dictionary<string, BsonValue>
        {
            ["$$watermark_from"] = watermarkFrom,
            ["$$watermark_to"]   = watermarkTo ?? BsonNull.Value,
        };

        return _pipelineTemplate
            .Select(doc => (BsonDocument)SubstitutePlaceholders(doc.DeepClone(), substitutions))
            .ToList();
    }

    /// <summary>
    /// Recursively walks a BsonValue tree and replaces any BsonString whose value matches
    /// a key in <paramref name="subs"/> with the corresponding replacement BsonValue.
    /// </summary>
    private static BsonValue SubstitutePlaceholders(BsonValue value, Dictionary<string, BsonValue> subs)
    {
        if (value is BsonDocument doc)
        {
            foreach (var name in doc.Names.ToList())
                doc[name] = SubstitutePlaceholders(doc[name], subs);
            return doc;
        }

        if (value is BsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
                arr[i] = SubstitutePlaceholders(arr[i], subs);
            return arr;
        }

        if (value is BsonString str && subs.TryGetValue(str.Value, out var replacement))
            return replacement;

        return value;
    }

    private static Dictionary<string, object?> BsonDocumentToDict(BsonDocument doc)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var element in doc)
        {
            dict[element.Name] = BsonValueToObject(element.Value);
        }
        return dict;
    }

    private static object? BsonValueToObject(BsonValue value)
    {
        return value.BsonType switch
        {
            BsonType.Null => null,
            BsonType.ObjectId => value.AsObjectId.ToString(),
            BsonType.String => value.AsString,
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => value.AsInt64,
            BsonType.Double => value.AsDouble,
            BsonType.Decimal128 => (decimal)value.AsDecimal128,
            BsonType.Boolean => value.AsBoolean,
            BsonType.DateTime => value.ToUniversalTime(),
            BsonType.Array => value.AsBsonArray.Select(BsonValueToObject).ToList(),
            BsonType.Document => BsonDocumentToDict(value.AsBsonDocument),
            _ => value.ToString()
        };
    }
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    public async Task<long?> GetMaxWatermarkAsync(CancellationToken ct)
    {
        if (_maxIdPipelineTemplate == null) return null;

        try
        {
            var client     = new MongoClient(_config.ConnectionString);
            var db         = client.GetDatabase(_config.Database);
            var collection = db.GetCollection<BsonDocument>(_config.Collection);

            var pipeline = _maxIdPipelineTemplate
                .Select(doc => doc.DeepClone().AsBsonDocument)
                .ToList();

            using var cursor = await collection.AggregateAsync<BsonDocument>(
                PipelineDefinition<BsonDocument, BsonDocument>.Create(pipeline),
                cancellationToken: ct);

            if (await cursor.MoveNextAsync(ct))
            {
                var firstDoc = cursor.Current.FirstOrDefault();
                if (firstDoc != null)
                {
                    // Try to find the max value — look for any numeric field (skip _id: null)
                    foreach (var element in firstDoc)
                    {
                        if (element.Name == "_id") continue;
                        if (element.Value.IsInt64) return element.Value.AsInt64;
                        if (element.Value.IsInt32) return element.Value.AsInt32;
                        if (element.Value.IsDouble) return (long)element.Value.AsDouble;
                    }
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MongoDbSource] Failed to query max watermark");
            return null;
        }
    }
}
