namespace IndexSync.Configuration;

public class ElasticsearchConfig
{
    public List<string> Urls { get; set; } = ["http://localhost:9200"];
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int MaxRetries { get; set; } = 3;
    public int RetryDelaySeconds { get; set; } = 5;
    public string MappingsDirectory { get; set; } = "mappings";
    /// <summary>Disable SSL certificate validation. Use only in dev/test environments.</summary>
    public bool IgnoreSslErrors { get; set; } = false;
}

public class CheckpointConfig
{
    public string ConnectionString { get; set; } = "Data Source=data/checkpoint.db";
}

public class HealthConfig
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 8080;
}

public class TikaConfig
{
    public string? Url { get; set; }
    /// <summary>Disable SSL certificate validation. Use only in dev/test environments.</summary>
    public bool IgnoreSslErrors { get; set; } = false;
}

public class MinioConfig
{
    public string? Endpoint { get; set; }
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }
    public string? DefaultBucket { get; set; }
    public bool UseSsl { get; set; } = false;
    /// <summary>Disable SSL certificate validation. Use only in dev/test environments.</summary>
    public bool IgnoreSslErrors { get; set; } = false;
}

public class SyncConfig
{
    public ElasticsearchConfig Elasticsearch { get; set; } = new();
    public CheckpointConfig Checkpoint { get; set; } = new();
    public HealthConfig Health { get; set; } = new();
    public DevModeConfig DevMode { get; set; } = new();
    public TikaConfig Tika { get; set; } = new();
    public MinioConfig Minio { get; set; } = new();
    public string LogLevel { get; set; } = "Information";
    public List<JobConfig> Jobs { get; set; } = [];
}
