namespace IndexSync.Configuration;

/// <summary>
/// MongoDB read strategy for the aggregation pipeline.
/// </summary>
public enum MongoReadMode
{
    /// <summary>
    /// Client-side pagination: pipeline must contain $$offset and $$limit placeholders.
    /// IndexSync advances offset each page until fewer rows than batch_size are returned.
    /// Simple but slow on large datasets — $skip scans all preceding documents.
    /// </summary>
    Paginated,

    /// <summary>
    /// Server-side cursor streaming: pipeline only uses $$watermark_from / $$watermark_to.
    /// MongoDB maintains cursor state between batches (getMore). No $skip cost.
    /// Preferred for large collections. batch_size controls the server-side cursor batch size.
    /// </summary>
    Streaming
}

public class SourceConfig
{
    /// <summary>Source type: "sqlserver" or "mongodb".</summary>
    public string Type { get; set; } = "sqlserver";

    /// <summary>Database connection string.</summary>
    public string ConnectionString { get; set; } = "";

    // ─── SQL Server ───
    /// <summary>Path to .sql query file (SQL Server).</summary>
    public string? QueryFile { get; set; }

    // ─── MongoDB ───
    /// <summary>MongoDB database name.</summary>
    public string? Database { get; set; }

    /// <summary>MongoDB collection name.</summary>
    public string? Collection { get; set; }

    /// <summary>Path to .json aggregation pipeline file (MongoDB).</summary>
    public string? PipelineFile { get; set; }

    /// <summary>
    /// MongoDB read strategy. Default: Paginated (uses $$offset/$$limit placeholders).
    /// Set to Streaming to use server-side cursor — better for large datasets.
    /// </summary>
    public MongoReadMode ReadMode { get; set; } = MongoReadMode.Paginated;

    // ─── Common ───
    /// <summary>Watermark configuration for change detection.</summary>
    public WatermarkConfig Watermark { get; set; } = new();

    /// <summary>Polling interval in seconds.</summary>
    public int PollingIntervalSeconds { get; set; } = 5;

    /// <summary>Max rows per query batch.</summary>
    public int BatchSize { get; set; } = 5000;
}
