namespace IndexSync.Configuration;

public class PipelineConfig
{
    /// <summary>Channel capacity between Reader and Transformer.</summary>
    public int ReaderChannelSize { get; set; } = 10000;

    /// <summary>Channel capacity between Transformer and Indexer.</summary>
    public int IndexerChannelSize { get; set; } = 5000;

    /// <summary>Number of parallel transform workers.</summary>
    public int TransformWorkers { get; set; } = 4;

    /// <summary>Documents per ES bulk request.</summary>
    public int BulkSize { get; set; } = 1000;

    /// <summary>
    /// Maximum total byte size of a single ES bulk request (both action + document lines).
    /// Flush the batch early if this threshold is reached, even if BulkSize is not yet hit.
    /// Default: 50MB — safely under Elasticsearch's default http.max_content_length of 100MB.
    /// </summary>
    public int MaxBulkBytes { get; set; } = 50 * 1024 * 1024; // 50 MB

    /// <summary>Force flush interval in seconds (even if batch not full).</summary>
    public int FlushIntervalSeconds { get; set; } = 5;
}
