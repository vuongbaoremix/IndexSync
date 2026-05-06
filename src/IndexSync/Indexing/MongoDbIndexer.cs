using IndexSync.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;

namespace IndexSync.Indexing;

/// <summary>
/// MongoDB bulk indexer using partial update ($set).
/// Upserts documents by IdField — only updates fields present in each document,
/// does NOT replace the entire document.
/// </summary>
public class MongoDbIndexer : IDocumentIndexer, IAsyncDisposable
{
    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly TargetConfig _config;
    private readonly ILogger<MongoDbIndexer> _logger;
    private readonly int _maxRetries;
    private readonly int _retryDelaySeconds;

    public MongoDbIndexer(TargetConfig config, ILogger<MongoDbIndexer> logger,
        int maxRetries = 3, int retryDelaySeconds = 5)
    {
        _config = config;
        _logger = logger;
        _maxRetries = maxRetries;
        _retryDelaySeconds = retryDelaySeconds;

        if (string.IsNullOrEmpty(config.ConnectionString))
            throw new InvalidOperationException("MongoDB target requires a connection_string.");
        if (string.IsNullOrEmpty(config.Database))
            throw new InvalidOperationException("MongoDB target requires a database name.");
        if (string.IsNullOrEmpty(config.Collection))
            throw new InvalidOperationException("MongoDB target requires a collection name.");

        var client = new MongoClient(config.ConnectionString);
        var database = client.GetDatabase(config.Database);
        _collection = database.GetCollection<BsonDocument>(config.Collection);

        logger.LogInformation("[MongoDbIndexer] Target: {Db}.{Col} (partial update via $set, upsert=true)",
            config.Database, config.Collection);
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
                return await ExecuteBulkAsync(idField, documents, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                retries++;
                if (retries > _maxRetries)
                {
                    _logger.LogError(ex, "[MongoDbIndexer] Bulk write failed after {MaxRetry} retries", _maxRetries);
                    throw;
                }
                _logger.LogWarning(ex, "[MongoDbIndexer] Bulk write error, retrying ({Retry}/{MaxRetry})...",
                    retries, _maxRetries);
                await Task.Delay(TimeSpan.FromSeconds(_retryDelaySeconds * retries), ct);
            }
        }

        return 0;
    }

    private async Task<int> ExecuteBulkAsync(
        string idField,
        IReadOnlyList<Dictionary<string, object?>> documents,
        CancellationToken ct)
    {
        var models = new List<WriteModel<BsonDocument>>(documents.Count);

        foreach (var doc in documents)
        {
            // Get id value for filter
            if (!doc.TryGetValue(idField, out var idVal) || idVal == null)
            {
                _logger.LogWarning("[MongoDbIndexer] Document missing IdField '{Field}', skipping", idField);
                continue;
            }

            // Build filter on IdField
            var filter = Builders<BsonDocument>.Filter.Eq(idField, BsonValue.Create(idVal));

            // Build $set document with all fields (excluding the id field itself to avoid duplication)
            var setDoc = new BsonDocument();
            foreach (var kvp in doc)
            {
                if (kvp.Key == idField) continue; // Don't $set the filter field
                setDoc[kvp.Key] = kvp.Value == null ? BsonNull.Value : BsonValue.Create(kvp.Value);
            }

            if (setDoc.ElementCount == 0)
            {
                _logger.LogDebug("[MongoDbIndexer] Document has no fields to update (only IdField), skipping");
                continue;
            }

            var update = new BsonDocument("$set", setDoc);

            // Also set the id field via $setOnInsert so it exists on first insert
            var setOnInsert = new BsonDocument(idField, BsonValue.Create(idVal));
            update["$setOnInsert"] = setOnInsert;

            var model = new UpdateOneModel<BsonDocument>(filter, update) { IsUpsert = true };
            models.Add(model);
        }

        if (models.Count == 0) return 0;

        var result = await _collection.BulkWriteAsync(models, new BulkWriteOptions { IsOrdered = false }, ct);
        var upsertedCount = result.Upserts?.Count ?? 0;
        var totalAffected = (int)(result.ModifiedCount + upsertedCount);

        _logger.LogDebug("[MongoDbIndexer] Bulk write: {Modified} modified, {Upserted} upserted in '{Col}'",
            result.ModifiedCount, upsertedCount, _config.Collection);

        return totalAffected;
    }

    public ValueTask DisposeAsync()
    {
        // MongoClient handles its own connection pooling — no explicit disposal needed
        return ValueTask.CompletedTask;
    }
}
