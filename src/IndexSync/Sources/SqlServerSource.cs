using System.Threading.Channels;
using IndexSync.Configuration;
using Microsoft.Data.SqlClient;

namespace IndexSync.Sources;

public class SqlServerSource : IDataSource
{
    private readonly SourceConfig _config;
    private readonly string _queryTemplate;
    private readonly string? _maxIdQuery;
    private readonly ILogger<SqlServerSource> _logger;
    private readonly DevModeConfig? _devMode;

    public SqlServerSource(SourceConfig config, ILogger<SqlServerSource> logger, Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    {
        _config = config;
        _logger = logger;
        _devMode = configuration?.GetSection("dev_mode").Get<DevModeConfig>();

        if (string.IsNullOrEmpty(config.QueryFile))
            throw new ArgumentException("QueryFile is required for SQL Server source");

        _queryTemplate = File.ReadAllText(config.QueryFile);

        // Load max ID query for Int64 catch-up detection
        if (!string.IsNullOrEmpty(config.Watermark.MaxIdQueryFile))
        {
            var maxIdPath = Path.IsPathRooted(config.Watermark.MaxIdQueryFile)
                ? config.Watermark.MaxIdQueryFile
                : Path.Combine(AppContext.BaseDirectory, config.Watermark.MaxIdQueryFile);

            if (File.Exists(maxIdPath))
            {
                _maxIdQuery = File.ReadAllText(maxIdPath);
                logger.LogInformation("[SqlServerSource] Max ID query loaded from {Path}", maxIdPath);
            }
            else
            {
                logger.LogWarning("[SqlServerSource] Max ID query file not found: {Path}", maxIdPath);
            }
        }
    }

    public async Task<string?> ReadAsync(
        string? watermarkValue,
        ChannelWriter<Dictionary<string, object?>> writer,
        CancellationToken ct,
        long windowSizeOverride = 0)
    {
        var watermarkCol = _config.Watermark.Column;
        var isDateTime = _config.Watermark.Type == WatermarkType.DateTime;
        var overlapSeconds = _config.Watermark.OverlapSeconds;
        var batchSize = _config.BatchSize;

        if (_devMode?.Enabled == true && _devMode.MaxRows > 0)
        {
            batchSize = _devMode.MaxRows;
        }

        // ── Compute window bounds ──────────────────────────────────
        object paramFrom;
        object paramTo;
        string checkpointValue;
        var initialWatermark = _config.Watermark.InitialWatermark;

        if (isDateTime)
        {
            DateTime fromDt;
            if (watermarkValue != null)
            {
                fromDt = DateTime.Parse(watermarkValue).AddSeconds(-overlapSeconds);
            }
            else if (!string.IsNullOrEmpty(initialWatermark))
            {
                fromDt = DateTime.Parse(initialWatermark);
                _logger.LogInformation("[Reader] Initial sync from configured watermark: {From}", fromDt);
            }
            else
            {
                fromDt = new DateTime(1753, 1, 1); // SQL Server datetime minimum
            }

            var now = DateTime.UtcNow;
            var windowSize = windowSizeOverride > 0 ? windowSizeOverride : _config.Watermark.WindowSize;
            var toDt = (windowSize > 0)
                ? Min(fromDt.AddSeconds(windowSize), now)
                : now;

            paramFrom = fromDt;
            paramTo = toDt;
            checkpointValue = toDt.ToString("O");
        }
        else
        {
            // Int64
            long fromVal;
            if (watermarkValue != null)
                fromVal = long.Parse(watermarkValue);
            else if (!string.IsNullOrEmpty(initialWatermark))
                fromVal = long.Parse(initialWatermark);
            else
                fromVal = 0L;

            var windowSize = windowSizeOverride > 0 ? windowSizeOverride : _config.Watermark.WindowSize;
            var toVal = (windowSize > 0)
                ? fromVal + windowSize
                : long.MaxValue;

            paramFrom = fromVal;
            paramTo = toVal;
            checkpointValue = watermarkValue ?? "0"; // will be updated from rows
        }

        // ── Pagination loop ───────────────────────────────────────
        string? maxWatermark = null;
        int totalRows = 0;
        int offset = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            await using var conn = new SqlConnection(_config.ConnectionString);
            await conn.OpenAsync(ct);

            _logger.LogInformation("[Reader] Querying: window=({From}, {To}], batch_size={Batch}",
                paramFrom, paramTo, batchSize);

            while (true)
            {
                var pageSw = System.Diagnostics.Stopwatch.StartNew();

                await using var cmd = new SqlCommand(_queryTemplate, conn);
                cmd.CommandTimeout = 120;

                // Inject 4 system parameters
                if (isDateTime)
                {
                    cmd.Parameters.AddWithValue("@watermark_from", (DateTime)paramFrom);
                    cmd.Parameters.AddWithValue("@watermark_to", (DateTime)paramTo);
                }
                else
                {
                    cmd.Parameters.AddWithValue("@watermark_from", (long)paramFrom);
                    cmd.Parameters.AddWithValue("@watermark_to", (long)paramTo);
                }
                cmd.Parameters.AddWithValue("@offset", offset);
                cmd.Parameters.AddWithValue("@fetch", batchSize);

                int batchCount = 0;

                await using var reader = await cmd.ExecuteReaderAsync(ct);

                while (await reader.ReadAsync(ct))
                {
                    var row = new Dictionary<string, object?>(reader.FieldCount);
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        row[reader.GetName(i)] = value;
                    }

                    // Track max watermark for Int64 checkpoint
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

                pageSw.Stop();

                // No more rows in window
                if (batchCount < batchSize)
                {
                    if (batchCount > 0)
                        _logger.LogInformation("[Reader] Page {Page}: {Count} rows in {Elapsed}ms (last page)",
                            (offset / batchSize) + 1, batchCount, pageSw.ElapsedMilliseconds);
                    break;
                }

                _logger.LogInformation("[Reader] Page {Page}: {Count} rows in {Elapsed}ms, fetching next...",
                    (offset / batchSize) + 1, batchCount, pageSw.ElapsedMilliseconds);

                offset += batchSize;

                // Dev mode: single batch only
                if (_devMode?.Enabled == true) break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SQL Server read error");
            throw;
        }

        sw.Stop();
        if (totalRows > 0 || _devMode?.Enabled == true)
        {
            var rps = sw.Elapsed.TotalSeconds > 0 ? (int)(totalRows / sw.Elapsed.TotalSeconds) : 0;
            _logger.LogInformation("SQL Server read {Count} rows in {Elapsed}ms ({Rps} rows/s, {Pages} pages)",
                totalRows, sw.ElapsedMilliseconds, rps, (offset / batchSize) + 1);
        }

        // DateTime: checkpoint = watermark_to (always advance through time)
        // Int64: checkpoint = max watermark found in rows
        if (isDateTime)
            return checkpointValue;

        return maxWatermark;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    public async Task<long?> GetMaxWatermarkAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_maxIdQuery)) return null;

        try
        {
            await using var conn = new SqlConnection(_config.ConnectionString);
            await conn.OpenAsync(ct);

            await using var cmd = new SqlCommand(_maxIdQuery, conn);
            cmd.CommandTimeout = 30;

            var result = await cmd.ExecuteScalarAsync(ct);
            if (result == null || result == DBNull.Value) return null;

            return Convert.ToInt64(result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SqlServerSource] Failed to query max watermark");
            return null;
        }
    }
}
