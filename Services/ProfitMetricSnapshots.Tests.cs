using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Cassandra;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

public class ProfitMetricSnapshotsTests
{
    [Test]
    public async Task MetricsAnswersWhileTheProjectionIsStillReading()
    {
        var blocked = new TaskCompletionSource<RowSet>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Mock<ISession>();
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).Returns(() =>
        {
            readStarted.TrySetResult();
            return blocked.Task;
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["ProfitMetrics:Enabled"] = "true", ["ProfitMetrics:CoverageStartUtc"] = DateTime.UtcNow.Date.AddDays(-4).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["ProfitMetrics:Port"] = FreePort().ToString()
        }).Build();
        var projection = new ProfitMetricProjection(session.Object, config);
        projection.PrivacyLoaded();
        using var exporter = new ProfitMetricExporter(projection, config, NullLogger<ProfitMetricExporter>.Instance);
        await exporter.StartAsync(default);
        try
        {
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{config["ProfitMetrics:Port"]}"), Timeout = TimeSpan.FromSeconds(3) };
            var response = await GetOnceListening(http, "/metrics");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "A scrape never waits for a refresh; before the first snapshot it is refused quickly.");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await exporter.StopAsync(stop.Token);
            Assert.That(exporter.ExecuteTask.IsCompleted, Is.True, "Shutdown abandons a read stuck in the projection after a bounded wait.");
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await exporter.StopAsync(stop.Token);
            blocked.TrySetCanceled();
        }
    }

    [Test]
    public async Task RenderNeverWaitsForTheProjection()
    {
        var fixture = new Fixture();
        await fixture.Snapshots.RefreshIfDue(default);
        var published = fixture.Snapshots.Render();
        fixture.Clock.Now += TimeSpan.FromMinutes(6);
        var blocked = new TaskCompletionSource<ProfitMetricProjection.Snapshot>();
        fixture.Reader = (_, _) => blocked.Task;
        var refresh = fixture.Snapshots.RefreshIfDue(default);
        Assert.That(refresh.IsCompleted, Is.False, "The refresh is stuck in the projection.");
        var reads = fixture.Reads;
        Assert.That(fixture.Snapshots.Render(), Is.EqualTo(published), "A scrape answers from the last completed snapshot while a refresh is running.");
        Assert.That(fixture.Reads, Is.EqualTo(reads), "Rendering never reads the projection.");
        blocked.SetResult(Complete(fixture.Clock.Now.UtcDateTime.Date, 1));
    }

    [Test]
    public async Task UnavailableBeforeTheFirstSnapshotThenRendersIt()
    {
        var fixture = new Fixture();
        Assert.That(fixture.Snapshots.Render(), Is.Null, "No partial data before the first completed snapshot.");
        Assert.That(await fixture.Snapshots.RefreshIfDue(default), Is.True);
        Assert.That(fixture.Snapshots.Render(), Is.EqualTo(
            "# TYPE sky_fliptracker_profit_complete gauge\n"
            + "# TYPE sky_fliptracker_realized_profit_coins gauge\n"
            + "# TYPE sky_fliptracker_profit_snapshot_timestamp_seconds gauge\n"
            + "sky_fliptracker_profit_complete{day=\"2026-12-17\"} 1\n"
            + "sky_fliptracker_realized_profit_coins{day=\"2026-12-17\"} -1234\n"
            + "sky_fliptracker_profit_snapshot_timestamp_seconds{day=\"2026-12-17\"} 1797501600\n"
            + "sky_fliptracker_profit_complete{day=\"2026-12-16\"} 0\n"
            + "# TYPE sky_fliptracker_profit_coverage_start_timestamp_seconds gauge\n"
            + "sky_fliptracker_profit_coverage_start_timestamp_seconds 1796083200\n"));
        Assert.That(fixture.Snapshots.IsDue(), Is.False);
        Assert.That(await fixture.Snapshots.RefreshIfDue(default), Is.False, "A fresh snapshot is not recomputed.");
        Assert.That(fixture.Reads, Is.EqualTo(2));
    }

    [Test]
    public async Task FailedRefreshKeepsThePreviousSnapshot()
    {
        var fixture = new Fixture();
        await fixture.Snapshots.RefreshIfDue(default);
        var published = fixture.Snapshots.Render();
        fixture.Clock.Now += TimeSpan.FromMinutes(6);
        fixture.Reader = (_, _) => throw new InvalidOperationException("fixture projection failure");
        Assert.That(await fixture.Snapshots.RefreshIfDue(default), Is.False);
        Assert.That(fixture.Snapshots.Render(), Is.EqualTo(published));
        Assert.That(fixture.Snapshots.NextDelay(), Is.EqualTo(ProfitMetricSnapshots.RetryDelay), "A failed refresh is retried soon, not after a full period.");
    }

    [Test]
    public async Task DayRolloverTriggersARefresh()
    {
        var fixture = new Fixture { Clock = { Now = new DateTimeOffset(2026, 12, 17, 23, 58, 0, TimeSpan.Zero) } };
        await fixture.Snapshots.RefreshIfDue(default);
        Assert.That(fixture.Snapshots.NextDelay(), Is.EqualTo(TimeSpan.FromMinutes(2)), "The loop wakes at UTC midnight, before the snapshot is stale.");
        fixture.Clock.Now = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        Assert.That(await fixture.Snapshots.RefreshIfDue(default), Is.True);
        Assert.That(fixture.Snapshots.Render(), Does.Contain("# TYPE sky_fliptracker_profit_snapshot_timestamp_seconds gauge\nsky_fliptracker_profit_complete{day=\"2026-12-18\"} 1\n"),
            "The first exported day is the new UTC day.");
        Assert.That(fixture.Snapshots.NextDelay(), Is.EqualTo(ProfitMetricSnapshots.MaximumAge));
    }

    [Test]
    public async Task RefreshCrossingMidnightIsRepeatedImmediately()
    {
        var fixture = new Fixture { Clock = { Now = new DateTimeOffset(2026, 12, 17, 23, 59, 45, TimeSpan.Zero) } };
        var slowRead = fixture.Reader;
        fixture.Reader = (day, token) =>
        {
            fixture.Clock.Now = new DateTimeOffset(2026, 12, 18, 0, 0, 30, TimeSpan.Zero);
            return slowRead(day, token);
        };
        Assert.That(await fixture.Snapshots.RefreshIfDue(default), Is.True);
        Assert.That(fixture.Snapshots.Render(), Does.Contain("sky_fliptracker_profit_snapshot_timestamp_seconds gauge\nsky_fliptracker_profit_complete{day=\"2026-12-17\"}"));
        Assert.That(fixture.Snapshots.NextDelay(), Is.EqualTo(TimeSpan.Zero), "A successful refresh that crossed midnight is repeated at once, not after the failure retry delay.");
        Assert.That(await fixture.Snapshots.RefreshIfDue(default), Is.True);
        Assert.That(fixture.Snapshots.Render(), Does.Contain("sky_fliptracker_profit_snapshot_timestamp_seconds gauge\nsky_fliptracker_profit_complete{day=\"2026-12-18\"}"));
    }

    [Test]
    public async Task SnapshotOlderThanTheMaximumServedAgeIsNotServed()
    {
        var fixture = new Fixture();
        await fixture.Snapshots.RefreshIfDue(default);
        fixture.Clock.Now += ProfitMetricSnapshots.MaximumServedAge;
        Assert.That(fixture.Snapshots.Render(), Is.Not.Null);
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        Assert.That(fixture.Snapshots.Render(), Is.Null, "Stale business data turns into a failed scrape.");
    }

    [Test]
    public async Task FaultedRefreshLoopIsLoggedAndBecomesUnavailable()
    {
        var fixture = new Fixture();
        fixture.Clock.FailTimers = true;
        await fixture.Snapshots.RunAsync(default);
        Assert.That(fixture.Log.Errors, Is.EqualTo(new[] { "Private profit metrics refresh stopped (InvalidOperationException)" }));
        Assert.That(fixture.Snapshots.Render(), Is.Not.Null, "The snapshot completed before the loop died is still fresh.");
        fixture.Clock.Now += ProfitMetricSnapshots.MaximumServedAge + TimeSpan.FromMinutes(1);
        Assert.That(fixture.Snapshots.Render(), Is.Null, "Without a live refresh loop the exporter answers 503 once the snapshot is too old.");
    }

    private static ProfitMetricProjection.Snapshot Complete(DateTime day, long coins) => new(day, true, coins, "ok");

    private sealed class Fixture
    {
        public FixedClock Clock { get; init; } = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
        public Func<DateTime, CancellationToken, Task<ProfitMetricProjection.Snapshot>> Reader { get; set; }
        public int Reads { get; private set; }
        public RecordingLogger Log { get; } = new();
        public ProfitMetricSnapshots Snapshots { get; }

        public Fixture()
        {
            Reader = (day, _) => Task.FromResult(day == Clock.Now.UtcDateTime.Date ? Complete(day, -1234) : new(day, false, null, "pending_write"));
            Snapshots = new ProfitMetricSnapshots(Read, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), 2, Clock, Log);
        }

        private Task<ProfitMetricProjection.Snapshot> Read(DateTime day, CancellationToken token)
        {
            Reads++;
            return Reader(day, token);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public bool FailTimers { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period) =>
            FailTimers ? throw new InvalidOperationException("fixture scheduling failure") : base.CreateTimer(callback, state, dueTime, period);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Errors { get; } = [];
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errors.Add(formatter(state, exception));
        }
    }

    /// <summary>ExecuteAsync starts on a background thread, so the listener may not accept connections yet.</summary>
    private static async Task<HttpResponseMessage> GetOnceListening(HttpClient http, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await http.GetAsync(path); }
            catch (HttpRequestException) when (attempt < 20) { await Task.Delay(100); }
        }
    }

    private static int FreePort()
    {
        var reservation = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        return port;
    }
}
