global using System;

using Coflnet.Sky.SkyAuctionTracker.Models;
using Cassandra;
using Cassandra.Mapping;
using Cassandra.Data.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using System.Linq;
using Cassandra.Mapping.TypeConversion;
using Cassandra.Mapping.Utils;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.SkyAuctionTracker.Services;
/// <summary>
/// Stores pastflips in cassandra
/// </summary>
public class FlipStorageService
{
    private SemaphoreSlim sessionOpenLock = new SemaphoreSlim(1);
    private ILogger<FlipStorageService> logger;
    private IConfiguration config;
    private Table<OutspedFlip> outspedTable;
    private Table<FinderContext> finderContexts;
    private Table<ComplicatedFlip> complicatedFlips;
    private Table<PastFlip> unknownFlips;
    private Table<UnsoldFlip> unsoldFlips;
    private Table<PlayerIdLookup> playerIds;
    private ISession session;
    private readonly ProfitMetricProjection profitMetrics;
    public FlipStorageService(ILogger<FlipStorageService> logger, IConfiguration config, ISession session) : this(logger, config, session, null) { }
    public FlipStorageService(ILogger<FlipStorageService> logger, IConfiguration config, ISession session, ProfitMetricProjection profitMetrics)
    {
        this.logger = logger;
        this.config = config;
        this.session = session;
        this.profitMetrics = profitMetrics;
    }

    public async Task<ISession> GetSession(string keyspace = null)
    {
        return session;
    }

    /// <summary>
    /// Opted out players are never stored
    /// </summary>
    internal static bool ShouldStore(Guid player) => !PlayerOptOut.IsOptedOut(player);

    /// <summary>
    /// All flips of one player (whole partition)
    /// </summary>
    public virtual async Task<IReadOnlyList<PastFlip>> GetAllFlips(Guid flipper)
    {
        var session = await GetSession();
        var table = GetFlipsTable(session);
        return (await table.Where(f => f.Flipper == flipper).ExecuteAsync()).Select(NormalizeFlipTimestamps).ToList();
    }

    /// <summary>
    /// Deletes the whole partition of a player
    /// </summary>
    public virtual async Task DeleteAllFlips(Guid flipper)
    {
        var session = await GetSession();
        var table = GetFlipsTable(session);
        if (profitMetrics == null) await table.Where(f => f.Flipper == flipper).Delete().ExecuteAsync();
        else await profitMetrics.Erase(flipper, () => table.Where(f => f.Flipper == flipper).Delete().ExecuteAsync());
    }

    public virtual async Task SaveFlip(PastFlip flip)
    {
        if (!ShouldStore(flip.Flipper))
            return;
        var session = await GetSession();
        var table = GetFlipsTable(session);
        try
        {
            var insert = table.Insert(NormalizeFlipTimestamps(flip));
            if (profitMetrics == null) await insert.ExecuteAsync();
            else await profitMetrics.Write(flip, insert);
        }
        catch (InvalidQueryException e)
        {
            if (e.Message.Contains("No keyspace has been specified"))
            {
                session.ChangeKeyspace(config["CASSANDRA:KEYSPACE"]);
            }
            throw;
        }
    }

    public async Task SaveFinderContext(LowPricedAuction flip)
    {
        RemoveNulls(flip.AdditionalProps);
        RemoveNulls(flip.Auction.Context);
        var context = new FinderContext
        {
            AuctionId = Guid.Parse(flip.Auction.Uuid),
            Finder = flip.Finder,
            FoundTime = DateTime.UtcNow,
            Context = flip.AdditionalProps,
            AuctionContext = flip.Auction.Context
        };
        await finderContexts.Insert(context).ExecuteAsync();

        static void RemoveNulls(Dictionary<string, string> dict)
        {
            if (dict == null)
                return;
            foreach (var item in dict.Keys)
            {
                if (dict[item] == null)
                {
                    dict.Remove(item);
                }
            }
        }
    }

    public async Task SaveOutspedFlip(string itemTag, string key, Guid trigger)
    {
        await outspedTable.Insert(new OutspedFlip { ItemTag = itemTag, Key = key, TriggeredBy = trigger, Time = DateTime.UtcNow }).ExecuteAsync();
    }

    public async Task<IEnumerable<OutspedFlip>> GetOutspedFlips()
    {
        return await outspedTable.ExecuteAsync();
    }

    /// <summary>
    /// Outsped flips of one item, reads a single partition instead of scanning the whole table
    /// </summary>
    public virtual async Task<IEnumerable<OutspedFlip>> GetOutspedFlips(string itemTag)
    {
        return await OutspedOfTag(outspedTable, itemTag).ExecuteAsync();
    }

    internal static CqlQuery<OutspedFlip> OutspedOfTag(Table<OutspedFlip> table, string itemTag)
        => table.Where(o => o.ItemTag == itemTag);

    internal static Map<OutspedFlip> OutspedMap() => new Map<OutspedFlip>()
            .PartitionKey(c => c.ItemTag)
            .ClusteringKey(c => c.Key)
            .Column(c => c.TriggeredBy)
            .Column(c => c.ItemTag, cm => cm.WithName("item_tag"))
            .Column(c => c.TriggeredBy, cm => cm.WithName("triggered_by"))
            .Column(c => c.Time);

    public async Task<IEnumerable<FinderContext>> GetFinderContexts(Guid auctionId)
    {
        return await finderContexts.Where(f => f.AuctionId == auctionId).ExecuteAsync();
    }

    public async Task SaveFlips(IEnumerable<PastFlip> flips)
    {
        flips = flips.Where(f => ShouldStore(f.Flipper)).ToList();
        if (flips.Count() == 0)
            return;
        var session = await GetSession();
        var table = GetFlipsTable(session);
        await Task.WhenAll(flips.Select(f => profitMetrics == null
            ? table.Insert(NormalizeFlipTimestamps(f)).ExecuteAsync()
            : profitMetrics.Write(NormalizeFlipTimestamps(f), table.Insert(f))));
    }

    private static DateTime NormalizeUtc(DateTime value)
    {
        if (value == DateTime.MinValue || value == DateTime.MaxValue)
            return value;

        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    private static PastFlip NormalizeFlipTimestamps(PastFlip flip)
    {
        if (flip == null)
            return null;

        // The DataStax driver deserializes Cassandra timestamps as unspecified DateTime values.
        flip.PurchaseTime = NormalizeUtc(flip.PurchaseTime);
        flip.SellTime = NormalizeUtc(flip.SellTime);
        return flip;
    }

    public virtual async Task<IEnumerable<PastFlip>> GetFlips(Guid flipper, DateTime start, DateTime end)
    {
        var session = await GetSession();
        var table = GetFlipsTable(session);
        return (await table.Where(f => f.Flipper == flipper && f.SellTime >= start && f.SellTime <= end).ExecuteAsync())
            .Select(NormalizeFlipTimestamps);
    }
    public async Task<PastFlip> GetFlip(Guid flipper, long uid)
    {
        var session = await GetSession();
        var table = GetFlipsTable(session);
        var end = DateTime.UtcNow;
        var start = end.AddDays(-10000);
        return NormalizeFlipTimestamps((await table.Where(f => f.Flipper == flipper && f.Uid == uid && f.SellTime > start && f.SellTime < end)
                .AllowFiltering() // bad
                .ExecuteAsync()).FirstOrDefault());
    }

    public async Task<IEnumerable<(Guid, short)>> GetFlipVersions(Guid flipper, DateTime start, DateTime end, IEnumerable<Guid> auctionIds)
    {
        var session = await GetSession();
        var table = GetFlipsTable(session);
        var asObject = await table.Where(f => f.Flipper == flipper && f.SellTime >= start && f.SellTime <= end)
            .Select(f => new { f.SellAuctionId, f.Version }).ExecuteAsync();
        return asObject.Select(f => (f.SellAuctionId, f.Version));
    }

    public async Task<long> GetProfit(Guid flipper, DateTime end, DateTime start)
    {
        var session = await GetSession();
        var table = GetFlipsTable(session);
        var result = await table.Where(f => f.Flipper == flipper && f.SellTime >= start && f.SellTime <= end)
            .Select(f => new { f.Profit, f.Flags }).ExecuteAsync();
        return result.Where(f => !f.Flags.HasFlag(FlipFlags.UncertainCost)).Sum(f => f.Profit);
    }

    private static Table<PastFlip> GetFlipsTable(ISession session)
    {
        return new Table<PastFlip>(session, new MappingConfiguration().Define(new Map<PastFlip>()
            .PartitionKey(c => c.Flipper)
            .ClusteringKey(c => c.SellTime, SortOrder.Descending)
            .ClusteringKey(c => c.Uid)
            .Column(c => c.FinderType, cm => cm.WithDbType<int>())
            .Column(c => c.ItemTier, cm => cm.WithDbType<int>())
            .Column(c => c.ProfitChanges, cm => cm.Ignore())
            .Column(o => o.Flags, c => c.WithName("flags").WithDbType<int>())
            ), "flips");
    }

    public Table<PastFlip> GetTable(ISession session) => GetFlipsTable(session);

    /// <summary>
    /// Brings the db into the current state
    /// </summary>
    /// <returns></returns>
    public async Task Migrate()
    {
        var session = await GetSession();
        var table = GetFlipsTable(session);
        await table.CreateIfNotExistsAsync();
        // before the early return below, otherwise the table field stays null on every start that returns early
        await EnsurePlayerIdTable(session);

        var tableName = "unsold_flips";
        var checkQuery = new SimpleStatement($"SELECT default_time_to_live FROM system_schema.tables WHERE keyspace_name = '{session.Keyspace}' AND table_name = '{tableName.ToLower()}'");
        var result = await session.ExecuteAsync(checkQuery);
        var row = result.FirstOrDefault();

        if (row != null && row.GetValue<int>("default_time_to_live") != 7200)
        {
            logger.LogInformation("Table {table} already exists in correct configuration, skipping creation.", tableName);
            return;
        }

        finderContexts = new Table<FinderContext>(session, new MappingConfiguration().Define(new Map<FinderContext>()
            .PartitionKey(c => c.AuctionId)
            .ClusteringKey(c => c.Finder)
            .Column(c => c.AuctionContext, cm => cm.WithDbType<Dictionary<string, string>>().WithName("auction_context"))
            .Column(c => c.Context, cm => cm.WithDbType<Dictionary<string, string>>())
            .Column(c => c.FoundTime, cm => cm.WithDbType<DateTime>().WithName("found_time"))
            .Column(c => c.Finder, cm => cm.WithDbType<int>())
            .Column(c => c.AuctionId, cm => cm.WithName("auction_id").WithDbType<Guid>())
            ), "finder_context");
        // set the table to have a ttl of 14 days and time window compaction
        session.Execute("CREATE TABLE IF NOT EXISTS finder_context (auction_id uuid, finder int, auction_context map<text, text>, context map<text, text>, found_time timestamp, PRIMARY KEY (auction_id, finder))"
         + " WITH default_time_to_live = 1209600 AND compaction = { 'class' : 'TimeWindowCompactionStrategy', 'compaction_window_size' : 1, 'compaction_window_unit' : 'DAYS' }");

        outspedTable = new Table<OutspedFlip>(session, new MappingConfiguration().Define(OutspedMap()), "outsped_flips");
        // set ttl to 30 days and time window compaction
        session.Execute("CREATE TABLE IF NOT EXISTS outsped_flips (item_tag text, key text, triggered_by uuid, time timestamp, PRIMARY KEY (item_tag, key))"
         + " WITH default_time_to_live = 2592000 AND compaction = { 'class' : 'TimeWindowCompactionStrategy', 'compaction_window_size' : 1, 'compaction_window_unit' : 'DAYS' }");

        complicatedFlips = new Table<ComplicatedFlip>(session, new MappingConfiguration().Define(new Map<ComplicatedFlip>()
            .PartitionKey(c => c.ItemTag)
            .ClusteringKey(c => c.AuctionId)
            .Column(c => c.AttributeValues, cm => cm.AsFrozen().WithName("attribute_values"))
            .Column(c => c.AuctionId, cm => cm.WithDbType<Guid>().WithName("auction_id"))
            .Column(c => c.ItemTag, cm => cm.WithName("item_tag"))
            .Column(c => c.EndedAt, cm => cm.WithDbType<DateTime>().WithName("ended_at"))
            .Column(c => c.SoldFor, cm => cm.WithDbType<long>().WithName("sold_for"))
            ), "complicated_flips");
        // set ttl to 30 days and time window compaction
        session.Execute("CREATE TABLE IF NOT EXISTS complicated_flips (item_tag text, auction_id uuid, attribute_values map<text, bigint>, ended_at timestamp, sold_for bigint, PRIMARY KEY (item_tag, auction_id))"
         + " WITH default_time_to_live = 2592000 AND compaction = { 'class' : 'TimeWindowCompactionStrategy', 'compaction_window_size' : 1, 'compaction_window_unit' : 'DAYS' }");

        await EnsureUnknownFlipsTable(session);
        // set the table to have a ttl of 14 days and time window compaction
        session.Execute("ALTER TABLE unknown_flips2 WITH default_time_to_live = 1209600 AND compaction = { 'class' : 'TimeWindowCompactionStrategy', 'compaction_window_size' : 1, 'compaction_window_unit' : 'DAYS' }");

        unsoldFlips = new Table<UnsoldFlip>(session, new MappingConfiguration().Define(new Map<UnsoldFlip>()
            .PartitionKey(c => c.Slot)
            .ClusteringKey(c => c.AuctionStart, SortOrder.Descending)
            .Column(c => c.AuctionStart, cm => cm.WithDbType<DateTime>().WithName("auction_start"))
            .Column(c => c.Slot, cm => cm.WithDbType<int>())
            .Column(c => c.Uid, cm => cm.WithDbType<long>().WithSecondaryIndex())
            .Column(c => c.SerializedAuction, cm => cm.WithDbType<byte[]>().WithName("serialized_auction"))
            .Column(c => c.Flip, cm => cm.Ignore())
            ), "unsold_flips");
        // set the table to have a ttl of 2 hours and compact every 30 minutes as it has high insert and delete rate
        await unsoldFlips.CreateIfNotExistsAsync();
        session.Execute("ALTER TABLE unsold_flips WITH default_time_to_live = 7200 AND compaction = { 'class' : 'TimeWindowCompactionStrategy', 'compaction_window_size' : 30, 'compaction_window_unit' : 'MINUTES' }");
        await session.ExecuteAsync(new SimpleStatement(RodCreditClaimsSchema));
        logger.LogInformation("Migration complete, all tables created and configured.");
    }

    internal const string RodCreditClaimsSchema = "CREATE TABLE IF NOT EXISTS rod_part_credit_claims "
        + "(rod_purchase uuid, part_tag text, part_sale uuid, PRIMARY KEY (rod_purchase, part_tag)) WITH default_time_to_live = 7776000";

    internal static SimpleStatement BuildRodCreditClaim(Guid rodPurchase, string partTag, Guid partSale)
    {
        var claim = new SimpleStatement("INSERT INTO rod_part_credit_claims (rod_purchase, part_tag, part_sale) VALUES (?, ?, ?) IF NOT EXISTS",
            rodPurchase, partTag, partSale);
        claim.SetConsistencyLevel(ConsistencyLevel.Quorum);
        claim.SetSerialConsistencyLevel(ConsistencyLevel.Serial);
        return claim;
    }

    /// <summary>
    /// Atomically reserves the credit of a rod without part uuid for one part sale.
    /// True when this sale holds the reservation, also when it already did before a retry.
    /// </summary>
    public async Task<bool> TryClaimRodCredit(Guid rodPurchase, string partTag, Guid partSale)
    {
        var session = await GetSession();
        var row = (await session.ExecuteAsync(BuildRodCreditClaim(rodPurchase, partTag, partSale))).Single();
        return row.GetValue<bool>("[applied]") || row.GetValue<Guid>("part_sale") == partSale;
    }

    /// <summary>
    /// Creates the hash to uuid table (90 day ttl) and assigns the table field
    /// </summary>
    internal async Task EnsurePlayerIdTable(ISession tableSession)
    {
        playerIds = new Table<PlayerIdLookup>(tableSession, new MappingConfiguration().Define(new Map<PlayerIdLookup>()
            .PartitionKey(c => c.Hash)
            .Column(c => c.Hash, cm => cm.WithName("hash").WithDbType<long>())
            .Column(c => c.Uuid, cm => cm.WithName("uuid").WithDbType<Guid>())
            .Column(c => c.LastSeen, cm => cm.WithName("last_seen").WithDbType<DateTime>())
            ), "player_id_lookup");
        await tableSession.ExecuteAsync(new SimpleStatement("CREATE TABLE IF NOT EXISTS player_id_lookup (hash bigint PRIMARY KEY, uuid uuid, last_seen timestamp)"
            + " WITH default_time_to_live = 7776000"));
    }

    /// <summary>
    /// Stores hash to uuid mappings, opted out players are skipped
    /// </summary>
    public virtual async Task SavePlayerIds(IEnumerable<(long, Guid)> ids)
    {
        if (playerIds == null)
            return;
        var now = DateTime.UtcNow;
        var rows = ids.Where(i => ShouldStore(i.Item2)).Select(i => new PlayerIdLookup { Hash = i.Item1, Uuid = i.Item2, LastSeen = now }).ToList();
        await Task.WhenAll(rows.Select(r => playerIds.Insert(r).ExecuteAsync()));
    }

    /// <summary>
    /// Looks up uuids of player hashes, unknown hashes are missing from the result. Does not filter opted out players.
    /// </summary>
    public virtual async Task<Dictionary<long, Guid>> LookupPlayerIds(IEnumerable<long> hashes)
    {
        var result = new Dictionary<long, Guid>();
        if (playerIds == null)
            return result;
        foreach (var chunk in hashes.Distinct().Chunk(100))
        {
            var list = chunk.ToList();
            foreach (var row in await playerIds.Where(p => list.Contains(p.Hash)).ExecuteAsync())
                result[row.Hash] = row.Uuid;
        }
        return result;
    }

    /// <summary>
    /// Removes the hash to uuid mapping of a player (opt-out and erasure)
    /// </summary>
    public virtual async Task DeletePlayerId(Guid player)
    {
        if (playerIds == null)
            return;
        var hash = TrackerService.HashId(player.ToString("N"));
        await playerIds.Where(p => p.Hash == hash).Delete().ExecuteAsync();
    }

    /// <summary>
    /// The stored unsold flip of an auction (kept 2 hours), null when none
    /// </summary>
    public virtual async Task<UnsoldFlip> GetUnsoldFlip(long uid)
    {
        if (unsoldFlips == null)
            return null;
        return (await unsoldFlips.Where(f => f.Uid == uid).ExecuteAsync()).FirstOrDefault();
    }

    internal async Task EnsureUnknownFlipsTable(ISession tableSession)
    {
        unknownFlips = new Table<PastFlip>(tableSession, new MappingConfiguration().Define(new Map<PastFlip>()
            .PartitionKey(c => c.FinderType)
            .ClusteringKey(c => c.SellTime, SortOrder.Descending)
            .ClusteringKey(c => c.Uid)
            .Column(c => c.FinderType, cm => cm.WithDbType<int>())
            .Column(c => c.ItemTier, cm => cm.WithDbType<int>())
            .Column(c => c.ProfitChanges, cm => cm.Ignore())
            .Column(o => o.Flags, c => c.WithName("flags").WithDbType<int>())
            ), "unknown_flips2");
        await unknownFlips.CreateIfNotExistsAsync();
    }

    public async Task StoreComplicated(ComplicatedFlip flip)
    {
        var insert = complicatedFlips.Insert(flip);
        insert.SetTTL(2592000); // 30 days
        await insert.ExecuteAsync();
    }

    public async Task<IEnumerable<ComplicatedFlip>> GetComplicatedFlips(string itemTag)
    {
        return await complicatedFlips.Where(f => f.ItemTag == itemTag).ExecuteAsync();
    }

    public async Task SaveUnknownFlip(PastFlip flip)
    {
        if (!ShouldStore(flip.Flipper))
            return;
        await unknownFlips.Insert(NormalizeFlipTimestamps(flip)).ExecuteAsync();
    }

    public async Task<IEnumerable<PastFlip>> GetUnknownFlips(DateTime start, DateTime end)
    {
        return (await unknownFlips.Where(f => f.FinderType == 0 && f.SellTime >= start && f.SellTime <= end).ExecuteAsync())
            .Select(NormalizeFlipTimestamps);
    }

    /// <summary>
    /// Gets a globally bounded cohort from the missed-flip table. Each selected finder partition
    /// loads at most <paramref name="limit"/> rows before the merge, which returns at most that limit.
    /// </summary>
    public virtual async Task<IReadOnlyList<PastFlip>> GetMissedFlips(DateTime start, DateTime end, string cohort, int limit)
    {
        var finderTypes = GetMissedFlipFinderTypes(cohort);
        var partitionResults = await Task.WhenAll(finderTypes.Select(finderType =>
            GetMissedFlipPartition(finderType, start, end, limit)));
        return MergeMissedFlips(partitionResults, limit);
    }

    internal static IReadOnlyList<LowPricedAuction.FinderType> GetMissedFlipFinderTypes(string cohort)
    {
        if (cohort == "finder_unknown")
            return [LowPricedAuction.FinderType.UNKOWN];
        if (cohort == "blocked_or_outsped")
            return Enum.GetValues<LowPricedAuction.FinderType>()
                .Where(finderType => (int)finderType != 0)
                .Distinct()
                .OrderBy(finderType => (int)finderType)
                .ToList();
        throw new ArgumentOutOfRangeException(nameof(cohort));
    }

    internal static IReadOnlyList<PastFlip> MergeMissedFlips(IEnumerable<IEnumerable<PastFlip>> partitions, int limit)
    {
        return partitions.SelectMany(partition => partition)
            .OrderByDescending(flip => flip.SellTime)
            .ThenBy(flip => (int)flip.FinderType)
            .ThenBy(flip => flip.Uid)
            .ThenBy(flip => flip.PurchaseAuctionId)
            .ThenBy(flip => flip.SellAuctionId)
            .Take(limit)
            .Select(NormalizeFlipTimestamps)
            .ToList();
    }

    private async Task<IEnumerable<PastFlip>> GetMissedFlipPartition(
        LowPricedAuction.FinderType finderType, DateTime start, DateTime end, int limit)
    {
        var finderTypeValue = (int)finderType;
        return await unknownFlips
            .Where(flip => (int)flip.FinderType == finderTypeValue && flip.SellTime >= start && flip.SellTime <= end)
            .Take(limit)
            .ExecuteAsync();
    }

    public async Task<IEnumerable<UnsoldFlip>> GetUnsoldFlips(DateTime olderThan, int amount)
    {
        return await unsoldFlips.Where(f => f.Slot == 0 && f.AuctionStart < olderThan).Take(amount).ExecuteAsync();
    }

    public async Task SaveUnsoldFlip(UnsoldFlip flip)
    {
        var profitPerHour = (flip.Flip.TargetPrice - flip.Flip.Auction.StartingBid) * flip.Flip.DailyVolume / 24;
        if (profitPerHour < 50_000 || profitPerHour < 500_000 && flip.Flip.Finder == LowPricedAuction.FinderType.STONKS)
            return;// uninteresting
        var insert = unsoldFlips.Insert(flip);
        insert.SetTTL(7200); // 2 hours
        await insert.ExecuteAsync();
    }

    public async Task SoldFlipUid(long uid)
    {
        var toDelete = await unsoldFlips.Where(f => f.Uid == uid).ExecuteAsync();
        foreach (var item in toDelete)
        {
            unsoldFlips.Where(u => u.Slot == 0 && u.AuctionStart == item.AuctionStart).Execute();
        }
    }

    internal async Task DeleteActiveBasedOnStartTime(IEnumerable<DateTime> enumerable)
    {
        var list = enumerable.ToList();
        if(list.Count == 0)
            return;
        var batchUpdate = session.CreateBatch();

        foreach (var item in list)
        {
            batchUpdate.Append(unsoldFlips.Where(u => u.Slot == 0 && u.AuctionStart == item).Delete());
        }
        await batchUpdate.ExecuteAsync();
        logger.LogInformation("Deleted {count} unsold flips", list.Count());
    }
}
