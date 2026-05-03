namespace IndexSync.Pipeline;

public class PipelineMetrics
{
    // Reader
    public int RowsRead { get; set; }
    public TimeSpan ReaderDuration { get; set; }
    
    // Transform
    public int DocsTransformed { get; set; }
    public int DocsSkipped { get; set; }
    public int ScriptErrors { get; set; }
    public TimeSpan TransformDuration { get; set; }
    
    // Indexer
    public int DocsIndexed { get; set; }
    public int BulkRequests { get; set; }
    public int BulkRetries { get; set; }
    public TimeSpan IndexerDuration { get; set; }
    
    // Overall
    public int CycleNumber { get; set; }
    public TimeSpan TotalDuration { get; set; }
    public string? LastWatermark { get; set; }
    
    // Computed
    public double ReaderRowsPerSec => ReaderDuration.TotalSeconds > 0 ? RowsRead / ReaderDuration.TotalSeconds : 0;
    public double TransformDocsPerSec => TransformDuration.TotalSeconds > 0 ? (DocsTransformed + DocsSkipped) / TransformDuration.TotalSeconds : 0;
    public double IndexerDocsPerSec => IndexerDuration.TotalSeconds > 0 ? DocsIndexed / IndexerDuration.TotalSeconds : 0;
    public double OverallDocsPerSec => TotalDuration.TotalSeconds > 0 ? DocsIndexed / TotalDuration.TotalSeconds : 0;
}
