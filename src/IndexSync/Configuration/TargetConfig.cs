namespace IndexSync.Configuration;

public class TargetConfig
{
    /// <summary>Target type: "elasticsearch" (default), "mongodb", "sqlserver".</summary>
    public string Type { get; set; } = "elasticsearch";

    // ─── Elasticsearch ───
    /// <summary>Elasticsearch index name.</summary>
    public string Index { get; set; } = "";

    /// <summary>Field name used as document identifier (ES _id / MongoDB filter / SQL MERGE key).</summary>
    public string IdField { get; set; } = "Id";

    /// <summary>
    /// Optional. Field name whose value is used as the Elasticsearch routing key.
    /// Required for child documents in a join (parent-child) index — must match
    /// the parent document's routing so both land on the same shard.
    /// The field is consumed internally and stripped from the indexed document.
    /// Leave null/empty for normal (non-join) indices. Ignored by non-ES targets.
    /// </summary>
    public string? RoutingField { get; set; }

    // ─── MongoDB / SQL Server ───
    /// <summary>Connection string for MongoDB or SQL Server target.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>MongoDB target database name.</summary>
    public string? Database { get; set; }

    /// <summary>MongoDB target collection name.</summary>
    public string? Collection { get; set; }

    /// <summary>SQL Server target table name (e.g. "dbo.Events").</summary>
    public string? Table { get; set; }

    /// <summary>
    /// SQL Server only. If true (default), INSERT new rows when not matched by MERGE.
    /// If false, only UPDATE existing rows — skip INSERT for new rows.
    /// </summary>
    public bool InsertIfNotExists { get; set; } = true;
}
