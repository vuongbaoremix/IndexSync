using System.Data;
using System.Text;
using IndexSync.Configuration;
using Microsoft.Data.SqlClient;

namespace IndexSync.Indexing;

/// <summary>
/// SQL Server bulk indexer using temp table + MERGE for upsert.
/// Supports insert_if_not_exists option: if false, only UPDATE existing rows.
/// Column mapping is automatic: Dictionary keys = SQL column names.
/// </summary>
public class SqlServerIndexer : IDocumentIndexer, IAsyncDisposable
{
    private readonly TargetConfig _config;
    private readonly ILogger<SqlServerIndexer> _logger;
    private readonly int _maxRetries;
    private readonly int _retryDelaySeconds;

    public SqlServerIndexer(TargetConfig config, ILogger<SqlServerIndexer> logger,
        int maxRetries = 3, int retryDelaySeconds = 5)
    {
        _config = config;
        _logger = logger;
        _maxRetries = maxRetries;
        _retryDelaySeconds = retryDelaySeconds;

        if (string.IsNullOrEmpty(config.ConnectionString))
            throw new InvalidOperationException("SQL Server target requires a connection_string.");
        if (string.IsNullOrEmpty(config.Table))
            throw new InvalidOperationException("SQL Server target requires a table name.");

        logger.LogInformation("[SqlServerIndexer] Target: {Table} (MERGE upsert, insert_if_not_exists={Insert})",
            config.Table, config.InsertIfNotExists);
    }

    public async Task<int> BulkIndexAsync(
        string targetName,
        string idField,
        IReadOnlyList<Dictionary<string, object?>> documents,
        string? routingField = null,
        string writeMode = "index",
        CancellationToken ct = default)
    {
        if (documents.Count == 0) return 0;

        int retries = 0;
        while (retries <= _maxRetries)
        {
            try
            {
                return await ExecuteMergeAsync(idField, documents, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                retries++;
                if (retries > _maxRetries)
                {
                    _logger.LogError(ex, "[SqlServerIndexer] MERGE failed after {MaxRetry} retries", _maxRetries);
                    throw;
                }
                _logger.LogWarning(ex, "[SqlServerIndexer] MERGE error, retrying ({Retry}/{MaxRetry})...",
                    retries, _maxRetries);
                await Task.Delay(TimeSpan.FromSeconds(_retryDelaySeconds * retries), ct);
            }
        }

        return 0;
    }

    private async Task<int> ExecuteMergeAsync(
        string idField,
        IReadOnlyList<Dictionary<string, object?>> documents,
        CancellationToken ct)
    {
        // Collect all unique column names across all documents in this batch
        var allColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in documents)
        {
            foreach (var key in doc.Keys)
                allColumns.Add(key);
        }

        var columnList = allColumns.ToList();
        var table = _config.Table!;

        await using var connection = new SqlConnection(_config.ConnectionString);
        await connection.OpenAsync(ct);

        // 1. Create temp table with same columns (all NVARCHAR(MAX) for flexibility)
        var tempTable = "#IndexSync_Batch";
        var createTempSb = new StringBuilder();
        createTempSb.AppendLine($"IF OBJECT_ID('tempdb..{tempTable}') IS NOT NULL DROP TABLE {tempTable};");
        createTempSb.Append($"CREATE TABLE {tempTable} (");
        for (int i = 0; i < columnList.Count; i++)
        {
            if (i > 0) createTempSb.Append(", ");
            createTempSb.Append($"[{columnList[i]}] NVARCHAR(MAX)");
        }
        createTempSb.Append(");");

        await using (var createCmd = new SqlCommand(createTempSb.ToString(), connection))
        {
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        // 2. Bulk insert into temp table via SqlBulkCopy
        using var dataTable = new DataTable();
        foreach (var col in columnList)
            dataTable.Columns.Add(col, typeof(string));

        foreach (var doc in documents)
        {
            var row = dataTable.NewRow();
            foreach (var col in columnList)
            {
                if (doc.TryGetValue(col, out var val) && val != null)
                    row[col] = val.ToString();
                else
                    row[col] = DBNull.Value;
            }
            dataTable.Rows.Add(row);
        }

        using var bulkCopy = new SqlBulkCopy(connection)
        {
            DestinationTableName = tempTable,
            BulkCopyTimeout = 120
        };

        foreach (var col in columnList)
            bulkCopy.ColumnMappings.Add(col, col);

        await bulkCopy.WriteToServerAsync(dataTable, ct);

        // 3. Build and execute MERGE statement
        var mergeSql = BuildMergeSql(tempTable, table, idField, columnList);

        await using var mergeCmd = new SqlCommand(mergeSql, connection)
        {
            CommandTimeout = 120
        };

        var affected = await mergeCmd.ExecuteNonQueryAsync(ct);

        // 4. Cleanup temp table
        await using (var dropCmd = new SqlCommand($"DROP TABLE IF EXISTS {tempTable};", connection))
        {
            await dropCmd.ExecuteNonQueryAsync(ct);
        }

        _logger.LogDebug("[SqlServerIndexer] MERGE into '{Table}': {Affected} rows affected ({Docs} input docs)",
            table, affected, documents.Count);

        return affected;
    }

    private string BuildMergeSql(string tempTable, string targetTable, string idField, List<string> columns)
    {
        var sb = new StringBuilder();

        // MERGE
        sb.AppendLine($"MERGE [{targetTable}] AS t");
        sb.AppendLine($"USING {tempTable} AS s");
        sb.AppendLine($"ON t.[{idField}] = s.[{idField}]");

        // WHEN MATCHED → UPDATE SET (all columns except IdField)
        var updateColumns = columns.Where(c => !c.Equals(idField, StringComparison.OrdinalIgnoreCase)).ToList();
        if (updateColumns.Count > 0)
        {
            sb.AppendLine("WHEN MATCHED THEN UPDATE SET");
            for (int i = 0; i < updateColumns.Count; i++)
            {
                var col = updateColumns[i];
                sb.Append($"    t.[{col}] = s.[{col}]");
                sb.AppendLine(i < updateColumns.Count - 1 ? "," : "");
            }
        }

        // WHEN NOT MATCHED → INSERT (only if InsertIfNotExists is true)
        if (_config.InsertIfNotExists)
        {
            sb.AppendLine("WHEN NOT MATCHED THEN INSERT (");
            sb.AppendLine("    " + string.Join(", ", columns.Select(c => $"[{c}]")));
            sb.AppendLine(") VALUES (");
            sb.AppendLine("    " + string.Join(", ", columns.Select(c => $"s.[{c}]")));
            sb.AppendLine(")");
        }

        sb.AppendLine(";");

        return sb.ToString();
    }

    public ValueTask DisposeAsync()
    {
        // SqlConnection is created per-batch — no persistent resources to dispose
        return ValueTask.CompletedTask;
    }
}
