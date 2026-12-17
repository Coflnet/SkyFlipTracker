using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

/// <summary>
/// Holds the last completed profit snapshot. A background loop refreshes it; rendering never reads the projection,
/// so a slow projection cannot delay a scrape.
/// </summary>
public sealed class ProfitMetricSnapshots(
    Func<DateTime, CancellationToken, Task<ProfitMetricProjection.Snapshot>> read,
    DateTime coverageStart, int lookback, TimeProvider clock, ILogger logger)
{
    /// <summary>A snapshot older than this is recomputed.</summary>
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(5);
    /// <summary>Wait before retrying a refresh that failed.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    /// <summary>
    /// An older snapshot is not served (four refresh intervals): a dead loop or repeated refresh failures
    /// turn into failed scrapes and the target-down alert instead of stale data.
    /// </summary>
    public static readonly TimeSpan MaximumServedAge = TimeSpan.FromMinutes(20);

    /// <summary>Immutable once published; replaced as a whole so readers never see a partial refresh.</summary>
    private sealed record Published(IReadOnlyList<ProfitMetricProjection.Snapshot> Days, DateTime Today, DateTimeOffset ComputedAt)
    {
        public DateTimeOffset DueAt
        {
            get
            {
                var nextDay = new DateTimeOffset(Today.Ticks, TimeSpan.Zero).AddDays(1);
                var stale = ComputedAt + MaximumAge;
                return stale < nextDay ? stale : nextDay;
            }
        }
    }

    private volatile Published latest;
    private volatile bool lastRefreshFailed;

    /// <summary>Refresh loop: recompute when due, then sleep until the next due time. Ends only on cancellation or a logged fault.</summary>
    public async Task RunAsync(CancellationToken token)
    {
        try { await RefreshLoop(token); }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogError("Private profit metrics refresh stopped ({Type})", exception.GetType().Name);
        }
    }

    private async Task RefreshLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await RefreshIfDue(token);
            await Task.Delay(NextDelay(), clock, token);
        }
    }

    /// <summary>Refresh when stale or when the UTC day rolled over; a failure keeps the previous snapshot.</summary>
    public async Task<bool> RefreshIfDue(CancellationToken token)
    {
        if (!IsDue()) return false;
        try
        {
            latest = await Compute(token);
            lastRefreshFailed = false;
            return true;
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            lastRefreshFailed = true;
            logger.LogWarning("Private profit metrics are unavailable ({Type})", exception.GetType().Name);
            return false;
        }
    }

    /// <summary>True before the first snapshot, after <see cref="MaximumAge"/> or once the UTC day changed.</summary>
    public bool IsDue()
    {
        var current = latest;
        return current == null || clock.GetUtcNow() >= current.DueAt;
    }

    /// <summary>
    /// Retry delay after a failed refresh; otherwise the time until the next refresh is due,
    /// zero when a successful refresh crossed UTC midnight.
    /// </summary>
    public TimeSpan NextDelay()
    {
        if (lastRefreshFailed) return RetryDelay;
        var current = latest;
        if (current == null) return TimeSpan.Zero;
        var delay = current.DueAt - clock.GetUtcNow();
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }

    /// <summary>The exposition text of the last completed snapshot, or null before the first one or once it is too old.</summary>
    public string Render()
    {
        var current = latest;
        if (current == null || clock.GetUtcNow() - current.ComputedAt > MaximumServedAge) return null;
        var text = new StringBuilder("# TYPE sky_fliptracker_profit_complete gauge\n# TYPE sky_fliptracker_realized_profit_coins gauge\n# TYPE sky_fliptracker_profit_snapshot_timestamp_seconds gauge\n");
        foreach (var snapshot in current.Days)
            AppendDay(text, snapshot, current.ComputedAt);
        text.Append($"# TYPE sky_fliptracker_profit_coverage_start_timestamp_seconds gauge\nsky_fliptracker_profit_coverage_start_timestamp_seconds {new DateTimeOffset(coverageStart).ToUnixTimeSeconds()}\n");
        return text.ToString();
    }

    private static void AppendDay(StringBuilder text, ProfitMetricProjection.Snapshot snapshot, DateTimeOffset computedAt)
    {
        var day = snapshot.Day.ToString("yyyy-MM-dd");
        text.Append($"sky_fliptracker_profit_complete{{day=\"{day}\"}} {(snapshot.Complete ? 1 : 0)}\n");
        if (!snapshot.Complete) return;
        text.Append($"sky_fliptracker_realized_profit_coins{{day=\"{day}\"}} {snapshot.Coins}\n");
        text.Append($"sky_fliptracker_profit_snapshot_timestamp_seconds{{day=\"{day}\"}} {computedAt.ToUnixTimeSeconds()}\n");
    }

    private async Task<Published> Compute(CancellationToken token)
    {
        var today = clock.GetUtcNow().UtcDateTime.Date;
        var days = new ProfitMetricProjection.Snapshot[lookback];
        for (var offset = 0; offset < lookback; offset++)
        {
            token.ThrowIfCancellationRequested();
            days[offset] = await read(today.AddDays(-offset), token);
        }
        return new Published(days, today, clock.GetUtcNow());
    }
}
