using System.Threading.Channels;

namespace IndexSync.Sources;

/// <summary>
/// Interface for reading data from a source database.
/// Streams rows into a channel for the pipeline.
/// Implementations handle pagination (OFFSET/FETCH) internally.
/// </summary>
public interface IDataSource
{
    /// <summary>
    /// Read rows from the source within a time window starting from the given watermark value.
    /// Handles pagination internally (OFFSET/FETCH loop) and writes all rows into the channel.
    /// </summary>
    /// <param name="watermarkValue">Last checkpoint watermark value (null = full sync from beginning).</param>
    /// <param name="writer">Channel writer to push rows into.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="windowSizeOverride">If set, overrides the configured window_size for this cycle (adaptive catch-up).</param>
    /// <returns>
    /// For DateTime watermarks: returns watermark_to (upper bound of time window, always advances).
    /// For Int64 watermarks: returns the maximum watermark value found in rows, or null if no rows.
    /// </returns>
    Task<string?> ReadAsync(string? watermarkValue, ChannelWriter<Dictionary<string, object?>> writer, CancellationToken ct, long windowSizeOverride = 0);

    /// <summary>
    /// Query the current maximum watermark value from the source (Int64 only).
    /// Used by catch-up logic to determine if sync has reached the end or is still behind.
    /// Returns null if not configured or not applicable (DateTime watermarks).
    /// </summary>
    Task<long?> GetMaxWatermarkAsync(CancellationToken ct);
}
