namespace IndexSync.Configuration;

/// <summary>
/// Type of watermark used to detect changes.
/// </summary>
public enum WatermarkType
{
    /// <summary>DateTime-based watermark (e.g., UpdatedTime, CreatedTime)</summary>
    DateTime,

    /// <summary>Integer-based watermark (e.g., ID, Sequence)</summary>
    Int64
}
