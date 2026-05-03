using Microsoft.Data.Sqlite;

namespace IndexSync.Checkpoints;

public class SqliteCheckpointStore : ICheckpointStore
{
    private readonly string _connectionString;
    private readonly ILogger<SqliteCheckpointStore> _logger;

    public SqliteCheckpointStore(string connectionString, ILogger<SqliteCheckpointStore> logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        EnsureDirectoryExists();

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Checkpoints (
                JobName TEXT PRIMARY KEY,
                WatermarkValue TEXT NOT NULL,
                WatermarkType TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            )
            """;
        await cmd.ExecuteNonQueryAsync(ct);
        _logger.LogInformation("Checkpoint store initialized");
    }

    public async Task<Checkpoint?> GetAsync(string jobName, CancellationToken ct = default)
    {
        EnsureDirectoryExists();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT JobName, WatermarkValue, WatermarkType, UpdatedAt FROM Checkpoints WHERE JobName = @jobName";
        cmd.Parameters.AddWithValue("@jobName", jobName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new Checkpoint
        {
            JobName = reader.GetString(0),
            WatermarkValue = reader.GetString(1),
            WatermarkType = reader.GetString(2),
            UpdatedAt = DateTime.Parse(reader.GetString(3))
        };
    }

    public async Task SaveAsync(Checkpoint checkpoint, CancellationToken ct = default)
    {
        EnsureDirectoryExists();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Checkpoints (JobName, WatermarkValue, WatermarkType, UpdatedAt)
            VALUES (@jobName, @value, @type, @updatedAt)
            ON CONFLICT(JobName) DO UPDATE SET
                WatermarkValue = @value,
                WatermarkType = @type,
                UpdatedAt = @updatedAt
            """;
        cmd.Parameters.AddWithValue("@jobName", checkpoint.JobName);
        cmd.Parameters.AddWithValue("@value", checkpoint.WatermarkValue);
        cmd.Parameters.AddWithValue("@type", checkpoint.WatermarkType);
        cmd.Parameters.AddWithValue("@updatedAt", checkpoint.UpdatedAt.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private void EnsureDirectoryExists()
    {
        var connBuilder = new SqliteConnectionStringBuilder(_connectionString);
        if (!string.IsNullOrEmpty(connBuilder.DataSource) && connBuilder.DataSource != ":memory:")
        {
            var dir = Path.GetDirectoryName(connBuilder.DataSource);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }
}
