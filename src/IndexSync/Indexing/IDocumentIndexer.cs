namespace IndexSync.Indexing;

public interface IDocumentIndexer
{
    /// <summary>
    /// Bulk upsert documents into the target store
    /// (Elasticsearch index, MongoDB collection, or SQL Server table).
    /// </summary>
    /// <param name="targetName">Target name (ES index / MongoDB collection / SQL table).</param>
    /// <param name="idField">Field name to use as document identifier.</param>
    /// <param name="documents">Documents to upsert.</param>
    /// <param name="routingField">
    /// Optional. Field name whose value is used as the ES routing key.
    /// The field is read from each document and removed before indexing.
    /// Ignored by non-ES targets.
    /// </param>
    /// <param name="writeMode">
    /// ES write mode: "index" (replace entire doc) or "update" (partial merge via doc_as_upsert).
    /// Ignored by non-ES targets.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Number of successfully processed documents.</returns>
    Task<int> BulkIndexAsync(string targetName, string idField,
        IReadOnlyList<Dictionary<string, object?>> documents,
        string? routingField = null,
        string writeMode = "index",
        CancellationToken ct = default);
}
