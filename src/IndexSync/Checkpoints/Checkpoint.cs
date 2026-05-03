namespace IndexSync.Checkpoints;

public class Checkpoint
{
    public string JobName { get; set; } = "";
    public string WatermarkValue { get; set; } = "";
    public string WatermarkType { get; set; } = "datetime";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
