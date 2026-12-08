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
/// A background timer refreshes the snapshot; scrapes only serve the last published one and never touch Cassandra.
/// </summary>
public sealed class ProfitMetricExporter(ProfitMetricProjection projection, IConfiguration configuration, ILogger<ProfitMetricExporter> logger) : BackgroundService
{
    private const string ReadFailed = "read_failed";
    private sealed record Published(ProfitMetricProjection.Snapshot[] Days, DateTimeOffset ComputedAt);

    private readonly int lookback = Math.Clamp(configuration.GetValue("ProfitMetrics:LookbackDays", 8), 2, 8);
    private readonly TimeSpan refreshInterval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("ProfitMetrics:RefreshSeconds", 300), 1, 300));
    private volatile Published published;
    private int consecutiveFailures;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!projection.Enabled) return;
        published = new Published(Unknown(DateTime.UtcNow.Date), DateTimeOffset.UtcNow);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://+:{configuration.GetValue("ProfitMetrics:Port", 9092)}/");
        listener.Start();
        using var registration = stoppingToken.Register(listener.Stop);
        // Not awaited: a hung Cassandra read must neither block scrapes nor shutdown.
        _ = RefreshLoop(stoppingToken);
        await Serve(listener, stoppingToken);
    }

    private async Task Serve(HttpListener listener, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { return; }
            try { await Respond(context, stoppingToken); }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Private profit metrics could not be written ({Type})", exception.GetType().Name);
            }
            finally { context.Response.Close(); }
        }
    }

    private async Task Respond(HttpListenerContext context, CancellationToken token)
    {
        if (context.Request.HttpMethod != "GET" || context.Request.Url.AbsolutePath != "/metrics")
        {
            context.Response.StatusCode = 404;
            return;
        }
        var payload = Encoding.UTF8.GetBytes(Render(published));
        context.Response.ContentType = "text/plain; version=0.0.4";
        await context.Response.OutputStream.WriteAsync(payload, token);
    }

    private async Task RefreshLoop(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshOnce(stoppingToken);
            try { await Task.Delay(UntilNextRefresh(), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Wait the regular cadence, but wake at UTC midnight so the new day appears promptly.</summary>
    private TimeSpan UntilNextRefresh()
    {
        var now = DateTime.UtcNow;
        var untilMidnight = now.Date.AddDays(1) - now + TimeSpan.FromSeconds(1);
        return untilMidnight < refreshInterval ? untilMidnight : refreshInterval;
    }

    private async Task RefreshOnce(CancellationToken token)
    {
        try
        {
            var (days, failed) = await ReadDays(DateTime.UtcNow.Date, token);
            published = new Published(days, DateTimeOffset.UtcNow);
            if (failed) RecordFailure(null);
            else Interlocked.Exchange(ref consecutiveFailures, 0);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            // The opt-out set is unreadable: keep serving the last good snapshot.
            RecordFailure(exception);
        }
    }

    private async Task<(ProfitMetricProjection.Snapshot[] Days, bool Failed)> ReadDays(DateTime currentDay, CancellationToken token)
    {
        var erased = await projection.ReadErased();
        var days = new ProfitMetricProjection.Snapshot[lookback];
        for (var offset = 0; offset < lookback; offset++)
            days[offset] = await ReadDay(currentDay.AddDays(-offset), erased, token);
        return (days, days.Any(day => day.Reason == ReadFailed));
    }

    private async Task<ProfitMetricProjection.Snapshot> ReadDay(DateTime day, IReadOnlySet<Guid> erased, CancellationToken token)
    {
        try { return await projection.Read(day, erased, token); }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Private profit metrics could not read {Day:yyyy-MM-dd} ({Type})", day, exception.GetType().Name);
            return new(day, false, null, ReadFailed);
        }
    }

    private void RecordFailure(Exception exception)
    {
        Interlocked.Increment(ref consecutiveFailures);
        if (exception != null)
            logger.LogWarning("Private profit metrics refresh failed ({Type})", exception.GetType().Name);
    }

    private ProfitMetricProjection.Snapshot[] Unknown(DateTime currentDay) => Enumerable.Range(0, lookback)
        .Select(offset => new ProfitMetricProjection.Snapshot(currentDay.AddDays(-offset), false, null, "not_loaded")).ToArray();

    private string Render(Published snapshot)
    {
        var text = new StringBuilder("# TYPE sky_fliptracker_profit_complete gauge\n# TYPE sky_fliptracker_realized_profit_coins gauge\n# TYPE sky_fliptracker_profit_snapshot_timestamp_seconds gauge\n");
        // Checked on every scrape, so stale opt-out data suppresses coins even while a refresh fails or hangs.
        var privacyCurrent = projection.PrivacyCurrent;
        foreach (var day in snapshot.Days)
            AppendDay(text, day, snapshot.ComputedAt, privacyCurrent);
        text.Append($"# TYPE sky_fliptracker_profit_coverage_start_timestamp_seconds gauge\nsky_fliptracker_profit_coverage_start_timestamp_seconds {new DateTimeOffset(projection.CoverageStart).ToUnixTimeSeconds()}\n");
        text.Append($"# TYPE sky_fliptracker_profit_snapshot_age_seconds gauge\nsky_fliptracker_profit_snapshot_age_seconds {(long)(DateTimeOffset.UtcNow - snapshot.ComputedAt).TotalSeconds}\n");
        text.Append($"# TYPE sky_fliptracker_profit_refresh_failures gauge\nsky_fliptracker_profit_refresh_failures {Volatile.Read(ref consecutiveFailures)}\n");
        return text.ToString();
    }

    private static void AppendDay(StringBuilder text, ProfitMetricProjection.Snapshot snapshot, DateTimeOffset computedAt, bool privacyCurrent)
    {
        var day = snapshot.Day.ToString("yyyy-MM-dd");
        var complete = snapshot.Complete && privacyCurrent;
        text.Append($"sky_fliptracker_profit_complete{{day=\"{day}\"}} {(complete ? 1 : 0)}\n");
        if (!complete) return;
        text.Append($"sky_fliptracker_realized_profit_coins{{day=\"{day}\"}} {snapshot.Coins}\n"
            + $"sky_fliptracker_profit_snapshot_timestamp_seconds{{day=\"{day}\"}} {computedAt.ToUnixTimeSeconds()}\n");
    }
}
