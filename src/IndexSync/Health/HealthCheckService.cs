using System.Net;
using System.Text;
using IndexSync.Configuration;

namespace IndexSync.Health;

/// <summary>
/// Simple HTTP health check endpoint.
/// Responds on /health with 200 OK.
/// </summary>
public class HealthCheckService : BackgroundService
{
    private readonly HealthConfig _config;
    private readonly ILogger<HealthCheckService> _logger;

    public HealthCheckService(HealthConfig config, ILogger<HealthCheckService> logger)
    {
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.Enabled) return;

        var listener = new HttpListener();
        listener.Prefixes.Add($"http://+:{_config.Port}/");

        try
        {
            listener.Start();
            _logger.LogInformation("Health check listening on port {Port}", _config.Port);

            while (!stoppingToken.IsCancellationRequested)
            {
                var contextTask = listener.GetContextAsync();
                var ct = Task.Delay(Timeout.Infinite, stoppingToken);
                var completed = await Task.WhenAny(contextTask, ct);

                if (completed == ct) break;

                var context = await contextTask;
                var response = context.Response;

                if (context.Request.Url?.AbsolutePath == "/health")
                {
                    response.StatusCode = 200;
                    var body = Encoding.UTF8.GetBytes("{\"status\":\"healthy\"}");
                    response.ContentType = "application/json";
                    response.ContentLength64 = body.Length;
                    await response.OutputStream.WriteAsync(body, stoppingToken);
                }
                else
                {
                    response.StatusCode = 404;
                }

                response.Close();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Health check service error");
        }
        finally
        {
            listener.Stop();
        }
    }
}
