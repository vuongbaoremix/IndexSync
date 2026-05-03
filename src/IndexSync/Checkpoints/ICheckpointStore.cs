namespace IndexSync.Checkpoints;

public interface ICheckpointStore
{
    Task<Checkpoint?> GetAsync(string jobName, CancellationToken ct = default);
    Task SaveAsync(Checkpoint checkpoint, CancellationToken ct = default);
    Task InitializeAsync(CancellationToken ct = default);
}
