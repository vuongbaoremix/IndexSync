namespace IndexSync.Configuration;

public class DevModeConfig
{
    public bool Enabled { get; set; } = false;
    public int MaxRows { get; set; } = 10;
    public int PrintSample { get; set; } = 3;
    public string PrintFormat { get; set; } = "json";  // "json" | "table"
    public bool SkipIndexing { get; set; } = true;
    public bool SkipCheckpoint { get; set; } = true;
    public bool SkipMapping { get; set; } = true;
    public bool SingleCycle { get; set; } = true;
}
