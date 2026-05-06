namespace IndexSync.Indexing;

/// <summary>
/// A no-op indexer used in Dev Mode when skip_indexing is true.
/// It pretends to successfully index all documents.
/// </summary>
public class NullIndexer : IDocumentIndexer
{
    private readonly ILogger<NullIndexer> _logger;

    public NullIndexer(ILogger<NullIndexer> logger)
    {
        _logger = logger;
    }

    public Task<int> BulkIndexAsync(
        string indexName,
        string idField,
        IReadOnlyList<Dictionary<string, object?>> documents,
        string? routingField = null,
        string writeMode = "index",
        CancellationToken ct = default)
    {
        // Pretend to index everything
        return Task.FromResult(documents.Count);
    }
}
