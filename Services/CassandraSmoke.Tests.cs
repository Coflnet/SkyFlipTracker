using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Cassandra;
using Cassandra.Data.Linq;
using Coflnet.Sky.Core;
using Coflnet.Sky.SkyAuctionTracker.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

class CassandraSmokeTests
{
    [Test]
    public void RunnerPlanPinsLifecycleTimeoutsAndExplicitTest()
    {
        var projectDirectory = FindProjectDirectory();
        var runner = Path.Combine(projectDirectory, "scripts", "cassandra-smoke.sh");
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = "bash",
            ArgumentList = { runner, "--plan" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        });

        Assert.That(process, Is.Not.Null);
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.That(process.WaitForExit(5_000), Is.True, "Runner plan timed out.");
        Assert.Multiple(() =>
        {
            Assert.That(process.ExitCode, Is.Zero, error);
            Assert.That(output, Does.Contain("cassandra:4.1.7@sha256:"));
            Assert.That(output, Does.Contain("READINESS_TIMEOUT_SECONDS=180"));
            Assert.That(output, Does.Contain("TOTAL_TIMEOUT_SECONDS=420"));
            Assert.That(output, Does.Contain("RESOURCES=container,network,volume"));
            Assert.That(output, Does.Contain("CLEANUP=always"));
            Assert.That(output, Does.Contain("TIMEOUT_CLEANUP=surviving-parent"));
            Assert.That(output, Does.Contain("docker logs --tail 40"));
            Assert.That(output, Does.Contain("STARTUP_OUTPUT=bounded"));
            Assert.That(output, Does.Contain("TEST_OUTPUT=bounded"));
            Assert.That(output, Does.Contain("FullyQualifiedName=Coflnet.Sky.SkyAuctionTracker.Services.CassandraSmokeTests.CassandraServerRoundTrip"));
        });
    }

    [Test]
    public async Task GetProfitExcludesUncertainCostsAndIncludesLegacyRows()
    {
        using var cluster = Cluster.Builder().AddContactPoint("127.0.0.1").Build();
        var session = new Mock<ISession>();
        var rows = new Mock<RowSet> { CallBase = true };
        var columns = new[]
        {
            new CqlColumn { Name = "profit", Type = typeof(long), Index = 0 },
            new CqlColumn { Name = "flags", Type = typeof(int), Index = 1 }
        };
        Row[] flips = [ProfitRow(400, null), ProfitRow(-100, FlipFlags.DifferentBuyer), ProfitRow(-60_881, FlipFlags.DifferentBuyer | FlipFlags.UncertainCost)];
        rows.Setup(x => x.GetEnumerator()).Returns(() => flips.AsEnumerable().GetEnumerator());
        session.SetupGet(x => x.Cluster).Returns(cluster);
        session.Setup(x => x.PrepareAsync(It.IsAny<string>()))
            .Callback<string>(cql => rows.Object.Columns = columns.Where(c => cql.Contains(c.Name, StringComparison.OrdinalIgnoreCase)).ToArray())
            .ReturnsAsync(new PreparedStatement());
        session.Setup(x => x.ExecuteAsync(It.IsAny<IStatement>(), It.IsAny<string>())).ReturnsAsync(rows.Object);
        var service = new FlipStorageService(NullLogger<FlipStorageService>.Instance, null, session.Object);
        var end = DateTime.UtcNow;

        var profit = await service.GetProfit(Guid.NewGuid(), end, end.AddDays(-1));

        Assert.That(profit, Is.EqualTo(300));
    }

    private static Row ProfitRow(long profit, FlipFlags? flags)
    {
        var row = new Mock<Row>();
        row.Setup(x => x.IsNull(1)).Returns(flags == null);
        row.Setup(x => x.GetValue<long>(0)).Returns(profit);
        row.Setup(x => x.GetValue<int>(1)).Returns((int)flags.GetValueOrDefault());
        return row.Object;
    }

    [Test]
    [Explicit("Needs a leased keyspace through CASSANDRA_SMOKE_HOST, _PORT, _KEYSPACE, _USER and _PASSWORD.")]
    public async Task RodCreditClaimLeasedKeyspaceRoundTrip()
    {
        string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is required.");
        using var cluster = Cluster.Builder()
            .AddContactPoint(Required("CASSANDRA_SMOKE_HOST"))
            .WithPort(int.Parse(Required("CASSANDRA_SMOKE_PORT")))
            .WithCredentials(Required("CASSANDRA_SMOKE_USER"), Required("CASSANDRA_SMOKE_PASSWORD"))
            .WithSocketOptions(new SocketOptions().SetConnectTimeoutMillis(30_000).SetReadTimeoutMillis(30_000))
            .Build();
        using var session = cluster.Connect(Required("CASSANDRA_SMOKE_KEYSPACE"));
        var service = new FlipStorageService(NullLogger<FlipStorageService>.Instance, new ConfigurationBuilder().Build(), session);
        await service.Migrate();
        Task<bool> Claim(Guid rodId, Guid saleId) => (Task<bool>)((dynamic)service).TryClaimRodCredit(rodId, "STINGY_SINKER", saleId);
        var rod = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var racing = await Task.WhenAll(Claim(rod, first), Claim(rod, second));
        var winner = racing[0] ? first : second;
        var loser = racing[0] ? second : first;

        var winnerRetry = await Claim(rod, winner);
        var loserRetry = await Claim(rod, loser);

        Assert.Multiple(() =>
        {
            Assert.That(racing.Count(won => won), Is.EqualTo(1));
            Assert.That(winnerRetry, Is.True);
            Assert.That(loserRetry, Is.False);
        });
    }

    [Test]
    [Explicit("Run through scripts/cassandra-smoke.sh; it requires a disposable Cassandra container.")]
    public async Task CassandraServerRoundTrip()
    {
        var host = Environment.GetEnvironmentVariable("CASSANDRA_SMOKE_HOST")
            ?? throw new InvalidOperationException("CASSANDRA_SMOKE_HOST is required.");
        var port = int.Parse(Environment.GetEnvironmentVariable("CASSANDRA_SMOKE_PORT")
            ?? throw new InvalidOperationException("CASSANDRA_SMOKE_PORT is required."));
        using var cluster = Cluster.Builder()
            .AddContactPoint(host)
            .WithPort(port)
            .WithSocketOptions(new SocketOptions().SetConnectTimeoutMillis(30_000).SetReadTimeoutMillis(30_000))
            .Build();
        using var bootstrapSession = cluster.Connect();
        bootstrapSession.Execute(
            "CREATE KEYSPACE smoke WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1}");
        using var session = cluster.Connect("smoke");
        var service = new FlipStorageService(
            NullLogger<FlipStorageService>.Instance, new ConfigurationBuilder().Build(), session);
        var ensureTable = typeof(FlipStorageService).GetMethod(
            "EnsureUnknownFlipsTable", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(FlipStorageService), "EnsureUnknownFlipsTable");
        await (Task)ensureTable.Invoke(service, [session]);

        await VerifyPlayerIdLookup(service, session);

        var start = new DateTime(2026, 8, 31, 10, 0, 0, DateTimeKind.Utc);
        var end = start.AddMinutes(10);
        var unknown = LowPricedAuction.FinderType.UNKOWN;
        var nonzero = Enum.GetValues<LowPricedAuction.FinderType>().First(value => (int)value != 0);
        var expectedUnknown = CreateFlip(unknown, start.AddMinutes(2), 1001, "UNKNOWN_SMOKE");
        var expectedNonzero = CreateFlip(nonzero, start.AddMinutes(3), 1002, "NONZERO_SMOKE");
        var inserted = new[]
        {
            expectedUnknown,
            CreateFlip(unknown, start.AddMinutes(1), 1003, "UNKNOWN_OLDER_SMOKE"),
            CreateFlip(unknown, end.AddSeconds(1), 1004, "UNKNOWN_OUTSIDE_SMOKE"),
            expectedNonzero
        };
        foreach (var flip in inserted)
            await service.SaveUnknownFlip(flip);

        var timeBoundResult = await service.GetMissedFlips(start, end, "finder_unknown", 5);
        var limitedUnknownResult = await service.GetMissedFlips(start, end, "finder_unknown", 1);
        var limitedNonzeroResult = await service.GetMissedFlips(start, end, "blocked_or_outsped", 1);
        Assert.Multiple(() =>
        {
            Assert.That(timeBoundResult, Has.Count.EqualTo(2));
            Assert.That(timeBoundResult, Has.None.Matches<PastFlip>(flip => flip.Uid == 1004));
            Assert.That(limitedUnknownResult, Has.Count.EqualTo(1));
            Assert.That(limitedNonzeroResult, Has.Count.EqualTo(1));
            AssertRoundTrip(limitedUnknownResult.Single(), expectedUnknown);
            AssertRoundTrip(limitedNonzeroResult.Single(), expectedNonzero);
        });

        await service.GetTable(session).CreateIfNotExistsAsync();
        var uncertain = CreateFlip(unknown, start.AddMinutes(1), 1005, "UNCERTAIN_SMOKE");
        uncertain.Flags = FlipFlags.DifferentBuyer | FlipFlags.UncertainCost;
        await service.SaveFlips([expectedUnknown, uncertain]);

        var profit = await service.GetProfit(expectedUnknown.Flipper, end, start);

        Assert.That(profit, Is.EqualTo(expectedUnknown.Profit));
    }

    private static async Task VerifyPlayerIdLookup(FlipStorageService service, ISession session)
    {
        await service.EnsurePlayerIdTable(session);
        await service.EnsurePlayerIdTable(session); // idempotent, the field is assigned on every start
        var ttl = session.Execute(
            "SELECT default_time_to_live FROM system_schema.tables WHERE keyspace_name = 'smoke' AND table_name = 'player_id_lookup'")
            .Single().GetValue<int>("default_time_to_live");

        var first = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var second = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var third = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var optedOut = Guid.Parse("f3c19fb5-3ea9-40f3-921e-90faab8e2b30");
        PlayerOptOut.ResetMemory();
        await service.SavePlayerIds([(-4056057242988594664L, first), (42L, second), (long.MaxValue, third), (7L, optedOut)]);

        var found = await service.LookupPlayerIds([-4056057242988594664L, 42L, long.MaxValue, 7L, 999L, 42L]);
        var afterDelete = await service.LookupPlayerIds([-4056057242988594664L, 42L]);
        await service.DeletePlayerId(first);
        var afterDeleteFirst = await service.LookupPlayerIds([-4056057242988594664L, 42L]);
        // production hash of the deleted player is what DeletePlayerId removes, so use a row stored under it
        var hashed = TrackerService.HashId(second.ToString("N"));
        await service.SavePlayerIds([(hashed, second)]);
        await service.DeletePlayerId(second);
        var afterHashedDelete = await service.LookupPlayerIds([hashed]);
        Assert.Multiple(() =>
        {
            Assert.That(ttl, Is.EqualTo(7776000));
            Assert.That(found, Has.Count.EqualTo(3));
            Assert.That(found[-4056057242988594664L], Is.EqualTo(first));
            Assert.That(found[42L], Is.EqualTo(second));
            Assert.That(found[long.MaxValue], Is.EqualTo(third));
            Assert.That(found.ContainsKey(7L), Is.False, "opted out player must not be stored");
            Assert.That(found.ContainsKey(999L), Is.False);
            Assert.That(afterDelete, Has.Count.EqualTo(2));
            // the stored hash 42 is not the production hash of the uuid, so DeletePlayerId (hash based) leaves it alone
            Assert.That(afterDeleteFirst, Has.Count.EqualTo(2));
            Assert.That(afterHashedDelete, Is.Empty, "DeletePlayerId must remove the row of the player's production hash");
        });
    }

    private static PastFlip CreateFlip(
        LowPricedAuction.FinderType finderType, DateTime sellTime, long uid, string itemTag)
    {
        return new PastFlip
        {
            Flipper = Guid.Parse("10000000-0000-0000-0000-000000000001"),
            ItemName = itemTag,
            ItemTier = Tier.RARE,
            ItemTag = itemTag,
            PurchaseAuctionId = Guid.Parse($"20000000-0000-0000-0000-{uid:D12}"),
            PurchaseCost = 1_000,
            PurchaseTime = sellTime.AddMinutes(-1),
            TargetPrice = 1_500,
            FinderType = finderType,
            SellAuctionId = Guid.Parse($"30000000-0000-0000-0000-{uid:D12}"),
            SellPrice = 1_400,
            SellTime = sellTime,
            Uid = uid,
            Profit = 400,
            Version = 1,
            Flags = FlipFlags.None
        };
    }

    private static void AssertRoundTrip(PastFlip actual, PastFlip expected)
    {
        Assert.That(actual.FinderType, Is.EqualTo(expected.FinderType));
        Assert.That(actual.ItemTag, Is.EqualTo(expected.ItemTag));
        Assert.That(actual.PurchaseAuctionId, Is.EqualTo(expected.PurchaseAuctionId));
        Assert.That(actual.SellAuctionId, Is.EqualTo(expected.SellAuctionId));
        Assert.That(actual.SellTime, Is.EqualTo(expected.SellTime));
        Assert.That(actual.Uid, Is.EqualTo(expected.Uid));
    }

    private static string FindProjectDirectory()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "SkyFlipTracker.csproj")))
            directory = directory.Parent;
        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not locate the project source directory.");
    }
}
