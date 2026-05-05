namespace IndexSync.Configuration;

public class JobConfig
{
    /// <summary>Unique job name (used as checkpoint key).</summary>
    public string Name { get; set; } = "";

    /// <summary>Whether this job is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// If true, this job will run until it catches up to "now", then exit gracefully.
    /// Other jobs continue running normally. Useful for one-time historical data migration.
    /// </summary>
    public bool RunOnce { get; set; } = false;

    /// <summary>Data source configuration.</summary>
    public SourceConfig Source { get; set; } = new();

    /// <summary>Elasticsearch target configuration.</summary>
    public TargetConfig Target { get; set; } = new();

    /// <summary>Path to C# script file (.csx) for preprocessing. Optional.</summary>
    public string? ScriptFile { get; set; }

    /// <summary>Pipeline tuning parameters.</summary>
    public PipelineConfig Pipeline { get; set; } = new();
}
