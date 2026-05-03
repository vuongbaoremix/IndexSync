namespace IndexSync.Configuration;

public class WatermarkConfig
{
    /// <summary>Column name in query result used as watermark.</summary>
    public string Column { get; set; } = "UpdatedTime";

    /// <summary>Type of watermark: DateTime or Int64.</summary>
    public WatermarkType Type { get; set; } = WatermarkType.DateTime;

    /// <summary>
    /// Overlap buffer in seconds. Each sync cycle rewinds the watermark_from by this amount
    /// to catch rows from long-running transactions that committed after the previous cycle.
    /// Only applies to DateTime watermarks. Default: 60 seconds.
    /// </summary>
    public int OverlapSeconds { get; set; } = 60;

    /// <summary>
    /// Maximum window size per sync cycle. Interpretation depends on watermark type:
    /// - DateTime: number of seconds (e.g., 3600 = 1 hour per cycle)
    /// - Int64: numeric range (e.g., 10000 = process IDs in chunks of 10000)
    /// watermark_to = min(watermark_from + WindowSize, now/MAX).
    /// Default: 0 (unlimited).
    /// </summary>
    public long WindowSize { get; set; } = 0;

    /// <summary>
    /// Optional initial watermark value for the very first sync (no checkpoint yet).
    /// For DateTime: an ISO date string like "2025-01-01". For Int64: a number like "0".
    /// If not set, DateTime defaults to 1753-01-01 (full historical sync).
    /// </summary>
    public string? InitialWatermark { get; set; }
}
