using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

/// <summary>
/// Private listener: business metrics never enter the public application registry.
/// Snapshots are refreshed in the background; a scrape only renders the last completed one.
/// </summary>
public sealed class ProfitMetricExporter(ProfitMetricProjection projection, IConfiguration configuration, ILogger<ProfitMetricExporter> logger) : BackgroundService
{
    /// <summary>A read stuck in the projection is abandoned after this on shutdown.</summary>
    public static readonly TimeSpan RefreshShutdownWait = TimeSpan.FromSeconds(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!projection.Enabled) return;
        var port = configuration.GetValue("ProfitMetrics:Port", 9092);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://+:{port}/");
        listener.Start();
        using var registration = stoppingToken.Register(listener.Stop);
        var lookback = Math.Clamp(configuration.GetValue("ProfitMetrics:LookbackDays", 8), 2, 8);
        var snapshots = new ProfitMetricSnapshots(projection.Read, projection.CoverageStart, lookback, TimeProvider.System, logger);
        using var refreshStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var refresh = Task.Run(() => snapshots.RunAsync(refreshStop.Token), refreshStop.Token);
        try { await Serve(listener, snapshots, stoppingToken); }
        finally { await StopRefresh(refreshStop, refresh); }
    }

    private async Task Serve(HttpListener listener, ProfitMetricSnapshots snapshots, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { return; }
            await Respond(context, snapshots, stoppingToken);
        }
    }

    private async Task Respond(HttpListenerContext context, ProfitMetricSnapshots snapshots, CancellationToken stoppingToken)
    {
        try
        {
            if (context.Request.HttpMethod != "GET" || context.Request.Url.AbsolutePath != "/metrics")
            {
                context.Response.StatusCode = 404;
                return;
            }
            var text = snapshots.Render();
            if (text == null)
            {
                context.Response.StatusCode = 503;
                return;
            }
            var payload = Encoding.UTF8.GetBytes(text);
            context.Response.ContentType = "text/plain; version=0.0.4";
            await context.Response.OutputStream.WriteAsync(payload, stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Private profit metrics are unavailable ({Type})", exception.GetType().Name);
            context.Response.StatusCode = 503;
        }
        finally { context.Response.Close(); }
    }

    private static async Task StopRefresh(CancellationTokenSource refreshStop, Task refresh)
    {
        // The loop logs its own faults; anything that still faulted it before shutdown is surfaced, not swallowed.
        if (refresh.IsFaulted) await refresh;
        refreshStop.Cancel();
        // After cancellation a stuck or cancelled read is abandoned.
        try { await refresh.WaitAsync(RefreshShutdownWait); }
        catch (Exception) { }
    }
}
