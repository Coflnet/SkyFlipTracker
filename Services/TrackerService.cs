using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Client.Api;
using Coflnet.Sky.Core;
using Coflnet.Sky.SkyAuctionTracker.Models;
using Coflnet.Sky.SkyAuctionTracker.Models.Investigation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using Newtonsoft.Json;
using Prometheus;
using System.Globalization;
using Coflnet.Leaderboard.Client.Api;
using Coflnet.Sky.Settings.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

    public class TrackerService
    {
        private readonly TrackerDbContext db;
        private readonly ILogger<TrackerService> logger;
        private static readonly TimeSpan RodCreditWindow = TimeSpan.FromDays(14);
        private readonly IAuctionsApi auctionsApi;
        private static readonly AuctionJson auctionJson = new(dev.Logger.Factory.CreateLogger<AuctionJson>());
        private readonly FlipSumaryEventProducer flipSumaryEventProducer;
        private readonly IServiceScopeFactory scopeFactory;
        private readonly ProfitChangeService profitChangeService;
        private readonly FlipStorageService flipStorageService;
        private readonly IScoresApi scoresApi;
        private readonly ISettingsApi settingsApi;
        private readonly IPlayerApi playerApi;
        private readonly ActivitySource activitySource;
        private readonly PlayerState.Client.Api.IItemsApi itemsApi;
        private readonly PlayerState.Client.Api.ITransactionApi transactionApi;
        private readonly RepresentationConverter representationConverter;
        private const short Version = 1;
        private const int COIN_ID = 1_000_001;
        readonly Counter flipFoundCounter = Metrics.CreateCounter("sky_fliptracker_saved_finding", "How many found flips were saved");
        readonly Counter userFlipCounter = Metrics.CreateCounter("sky_fliptracker_user_flip", "How many flips were done by a user");

        private ConcurrentQueue<long> flipIds = new();
        // valuations of the bundles met while one batch of sells is processed, so each trade is priced once
        private static readonly AsyncLocal<ConcurrentDictionary<(Guid, DateTime), Lazy<Task<Dictionary<long, (long cost, bool uncertain)>>>>> bundleShares = new();

        public TrackerService(
            TrackerDbContext db,
            ILogger<TrackerService> logger,
            IAuctionsApi api,
            FlipSumaryEventProducer flipSumaryEventProducer,
            IServiceScopeFactory scopeFactory,
            ProfitChangeService profitChangeService,
            FlipStorageService flipStorageService,
            ActivitySource activitySource,
            IPlayerApi playerApi,
            IScoresApi scoresApi,
            ISettingsApi settingsApi,
            PlayerState.Client.Api.IItemsApi itemsApi,
            PlayerState.Client.Api.ITransactionApi transactionApi,
            RepresentationConverter representationConverter)
        {
            this.db = db;
            this.logger = logger;
            this.auctionsApi = api;
            this.flipSumaryEventProducer = flipSumaryEventProducer;
            this.scopeFactory = scopeFactory;
            this.profitChangeService = profitChangeService;
            this.flipStorageService = flipStorageService;
            this.activitySource = activitySource;
            this.playerApi = playerApi;
            this.scoresApi = scoresApi;
            this.settingsApi = settingsApi;
            this.itemsApi = itemsApi;
            this.transactionApi = transactionApi;
            this.representationConverter = representationConverter;
        }

        /// <summary>
        /// Store a flip
        /// </summary>
        /// <param name="flip">flip to store</param>
        /// <returns></returns>
        public async Task<Flip> AddFlip(Flip flip)
        {
            if (flip.Timestamp < new DateTime(2020, 1, 1))
            {
                flip.Timestamp = DateTime.Now;
            }
            var existing = await db.Flips.Where(f => f.AuctionId == flip.AuctionId && f.FinderType == flip.FinderType).FirstOrDefaultAsync();
            if (existing != null)
            {
                if (IsEarlierReport(existing, flip))
                {
                    existing.Timestamp = flip.Timestamp;
                    existing.TargetPrice = flip.TargetPrice;
                    await db.SaveChangesAsync();
                }
                return flip;
            }
            if (flip.FinderType == LowPricedAuction.FinderType.TFM)
            {
                logger.LogInformation($"TFM flip: {flip.AuctionId} {flip.Timestamp.Second}.{flip.Timestamp.Millisecond} \t{DateTime.Now}.{DateTime.Now.Millisecond}");
            }
            db.Flips.Add(flip);
            await db.SaveChangesAsync();
            return flip;
        }

        /// <summary>
        /// Whether the incoming report found the flip earlier than the stored one
        /// </summary>
        internal static bool IsEarlierReport(Flip existing, Flip incoming)
        {
            return incoming.Timestamp < existing.Timestamp;
        }

        /// <summary>
        /// Adds multiple flips to the database.
        /// </summary>
        /// <param name="flipsToSave"></param>
        /// <returns></returns>
        public async Task AddFlips(IEnumerable<Flip> flipsToSave)
        {
            DateTime minTime = new DateTime(2020, 1, 1);
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    var flips = flipsToSave.ToList();
                    var lookup = flips.Select(f => f.AuctionId).ToHashSet();
                    var existing = await db.Flips.Where(f => lookup.Contains(f.AuctionId)).ToListAsync();
                    var newFlips = GetNewFlips(flips, existing);
                    foreach (var item in newFlips)
                    {
                        if (item.Timestamp < minTime)
                            item.Timestamp = DateTime.UtcNow;
                    }
                    db.Flips.AddRange(newFlips);
                    var count = await db.SaveChangesAsync();
                    await db.Database.CommitTransactionAsync();
                    flipFoundCounter.Inc(count);
                    break;
                }
                catch (Exception e)
                {
                    logger.LogError(e, "saving flips");
                    await Task.Delay(500);
                }
            }
        }

        internal static List<Flip> GetNewFlips(IEnumerable<Flip> flips, IEnumerable<Flip> existing)
        {
            return flips.Where(f => !existing.Any(ex => ex.AuctionId == f.AuctionId && ex.FinderType == f.FinderType)).ToList();
        }

        public async Task<FlipEvent> AddEvent(FlipEvent flipEvent)
        {
            return (await AddEvents(new FlipEvent[] { flipEvent })).First();
        }

        public async Task<List<FlipEvent>> AddEvents(IEnumerable<FlipEvent> flipEvents)
        {
            foreach (var flipEvent in flipEvents)
            {
                if (flipEvent.Timestamp == default)
                {
                    flipEvent.Timestamp = DateTime.UtcNow;
                }
            }
            var affectedAuctions = flipEvents.Select(f => f.AuctionId).ToHashSet();
            var affectedPlayers = flipEvents.Select(f => f.PlayerId).ToHashSet();
            var existing = await db.FlipEvents.Where(f => affectedAuctions.Contains(f.AuctionId) && affectedPlayers.Contains(f.PlayerId))
                .ToListAsync();
            var result = new List<FlipEvent>();
            foreach (var flipEvent in flipEvents)
            {
                var eventAlreadyExists = existing.Where(f => f.AuctionId == flipEvent.AuctionId && f.Type == flipEvent.Type && f.PlayerId == flipEvent.PlayerId).FirstOrDefault();
                if (eventAlreadyExists != null)
                {
                    result.Add(eventAlreadyExists);
                    continue;
                }
                db.FlipEvents.Add(flipEvent);

            }
            await db.SaveChangesAsync();
            return result;
        }

        internal async Task AddSells(IEnumerable<SaveAuction> sells)
        {
            var lookup = sells.Select(s => s.UId).ToHashSet();
            var existing = await db.FlipEvents.Where(e => lookup.Contains(e.AuctionId) && e.Type == FlipEventType.AUCTION_SOLD).Select(e => e.AuctionId).ToListAsync();
            var found = await db.Flips.Where(e => lookup.Contains(e.AuctionId)).Select(e => e.AuctionId).ToListAsync();
            foreach (var item in sells)
            {
                if (!item.Bin || item.Bids.Count == 0)
                    continue;
                if (!found.Contains(item.UId))
                    continue;
                if (!existing.Contains(item.UId))
                    db.FlipEvents.Add(new FlipEvent()
                    {
                        AuctionId = item.UId,
                        PlayerId = GetId(item.Bids.MaxBy(b => b.Amount).Bidder),
                        Timestamp = item.Bids.MaxBy(b => b.Amount).Timestamp,
                        Type = FlipEventType.AUCTION_SOLD
                    });
            }
            logger.LogInformation($"saving sells {sells.Count()}");
            var count = await db.SaveChangesAsync();
            if (count > 0)
                Console.WriteLine($"Saved sells {count}");
            RecordPlayerIds(sells);
            await flipStorageService.DeleteActiveBasedOnStartTime(sells.Where(s => s.Bin && s.Bids.Count > 0).Select(s => s.Start));
        }

        private void RecordPlayerIds(IEnumerable<SaveAuction> sells)
        {
            try
            {
                var uuids = sells.Where(s => s.Bin && s.Bids.Count > 0)
                    .SelectMany(s => new[] { s.Bids.MaxBy(b => b.Amount).Bidder, s.AuctioneerId });
                PlayerIdRecorder.Shared.Record(uuids, flipStorageService, logger);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not record player ids of sells");
            }
        }

        public async Task PutBuySpeedOnBoard(IEnumerable<SaveAuction> sells)
        {
            var relevantSells = sells.Where(s => s.Bin && s.Bids.Count > 0).ToList();
            var relevantLookup = relevantSells.Select(s => s.UId).ToHashSet();
            var creationTimes = await db.FlipEvents
                                .Where(e => relevantLookup.Contains(e.AuctionId) && e.Type == FlipEventType.START)
                                .GroupBy(e => e.AuctionId).Select(g => g.First())
                                .ToDictionaryAsync(e => e.AuctionId, e => e.Timestamp);
            foreach (var item in relevantSells)
            {
                if (!creationTimes.TryGetValue(item.UId, out var creationTime))
                    continue;
                var timeToBuy = item.End - creationTime - TimeSpan.FromSeconds(16);
                if (timeToBuy > TimeSpan.FromSeconds(10))
                    continue;
                var playerUuid = item.Bids.First().Bidder;
                var disabled = await settingsApi.GetSettingAsync(playerUuid, "disable-buy-speed-board");
                if (!string.IsNullOrEmpty(disabled))
                {
                    logger.LogInformation($"user {playerUuid} disabled buy speed board: {disabled}");
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var leaderboardSlug = $"sky-buyspeed-{DateTime.UtcNow.RoundDown(TimeSpan.FromDays(7)):yyyy-MM-dd}";
                        await scoresApi.AddScoreAsync(leaderboardSlug, new Leaderboard.Client.Model.ScoreCreate()
                        {
                            UserId = playerUuid,
                            Score = (long)(timeToBuy.TotalSeconds * -1000),
                            HighScore = true,
                            DaysToKeep = 20
                        });
                        if (timeToBuy < TimeSpan.FromSeconds(5))
                        {
                            logger.LogInformation($"user {playerUuid} bought {item.Tag} in {timeToBuy.TotalSeconds} seconds posted toboard {leaderboardSlug}");
                        }
                    }
                    catch (System.Exception e)
                    {
                        logger.LogError(e, $"Could not post buy speed {playerUuid} {timeToBuy.TotalSeconds}");
                    }
                });
            }
        }

        /// <summary>
        /// Refreshes flips for given auctions
        /// </summary>
        /// <param name="playerId"></param>
        /// <param name="auctionIds"></param>
        /// <param name="version"></param>
        /// <returns></returns>
        public async Task RefreshFlips(Guid playerId, IEnumerable<Guid> auctionIds, int version)
        {
            var existing = await flipStorageService.GetFlipVersions(playerId, new DateTime(2020, 1, 1), DateTime.UtcNow, auctionIds);
            if (version == 0)
            {
                version = Version;
            }
            var toRefresh = auctionIds.Except(existing.Where(e => e.Item2 < version).Select(e => e.Item1)).ToList();

            var auctions = await Task.WhenAll(toRefresh.Select(async a =>
            {
                var originalResp = await auctionsApi.ApiAuctionAuctionUuidGetWithHttpInfoAsync(a.ToString("N"));
                return auctionJson.Read(originalResp.RawContent);
            }));
            logger.LogInformation("Refreshing flips {auctions}", JsonConvert.SerializeObject(auctions));
            await IndexCassandra(auctions, true);
        }

        public virtual async Task IndexCassandra(IEnumerable<SaveAuction> sells, bool extraLog = false)
        {
            var count = sells.Count();
            if (count == 0)
                return;
            using var activity = activitySource.StartActivity("IndexCassandra", ActivityKind.Server);
            try
            {
                await CalculateAndIndex(sells.ToList(), extraLog);
                return;
            }
            catch (System.Exception error)
            {
                // store/network problems are not caused by the sells, let the caller retry instead of splitting and dropping
                if (TrackerBackgroundService.IsInfrastructureError(error))
                    throw;
                if (error.Message.Contains("with the same key has already been added."))
                {
                    foreach (var item in sells.ToList())
                    {
                        await CalculateAndIndex([item], extraLog);
                    }
                    logger.LogInformation($"saved sells {count} one by one because dupplicate");
                    return;
                }
                if (count < 4)
                    dev.Logger.Instance.Error(error, $"cassandra index failed batch size {count}");

                await Task.Delay(200);
                if (count > 1)
                {
                    await IndexCassandra(sells.Take(count / 2));
                    await IndexCassandra(sells.Skip(count / 2));
                }
                else
                    throw new CoflnetException("load error", "This sell caused error: " + JsonConvert.SerializeObject(sells.FirstOrDefault()));
            }
        }

        private async Task CalculateAndIndex(List<SaveAuction> sells, bool extraLog = false)
        {
            var orderedSells = sells.Where(s => s.FlatenedNBT.Any(n => n.Key == "uid") && s.HighestBidAmount > 0)
                                .GroupBy(s => new { uid = GetItemUid(s), s.End }).Select(g => g.First())
                                .OrderBy(s => s.End).ToList();
            var sellLookup = orderedSells.GroupBy(GetItemUid).ToDictionary(g => g.Key, g => g.Last());
            bundleShares.Value = new();
            var tradeLookupTask = transactionApi.TransactionUuidItemIdPostAsync(GetItemUuids(sells));
            var buyLookupRequest = new Api.Client.Model.InventoryBatchLookup(
                sells.Select(s => s.ProfileId).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? Guid.Empty.ToString("N"),
                sells.Select(s => s.AuctioneerId).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? Guid.Empty.ToString("N"),
                sellLookup.Keys.ToList());
            var buyLookup = await auctionsApi.ApiAuctionsUidsSoldPostWithHttpInfoAsync(buyLookupRequest);
            var tradeUuidLookup = await tradeLookupTask;
            if (buyLookup.StatusCode != System.Net.HttpStatusCode.OK)
                throw new Exception("Could not reach api to load purchases " + buyLookup.StatusCode);
            var exists = buyLookup.Data;
            if (tradeUuidLookup.Count > 0)
                logger.LogInformation($"Found {tradeUuidLookup.Count} trade items");
            if (extraLog)
            {
                logger.LogInformation($"Buy lookup {JsonConvert.SerializeObject(exists)}");
                logger.LogInformation($"Sell lookup {JsonConvert.SerializeObject(sellLookup)}");
            }
            var soldAuctions = MatchPurchases(orderedSells, exists);
            if (soldAuctions.Count == 0 && tradeUuidLookup.Count == 0)
            {
                logger.LogInformation($"no purchases found {sells.Count()}");
                return;
            }
            if (extraLog)
                logger.LogInformation($"Found {soldAuctions.Count} sold auctions {JsonConvert.SerializeObject(soldAuctions)}");
            var purchaseUid = soldAuctions.Select(u => GetId(u.buy.Uuid)).ToHashSet();
            var matchedItemUids = soldAuctions.Select(match => GetItemUid(match.sell)).ToHashSet();
            foreach (var tradeSource in tradeUuidLookup)
            {
                var uid = tradeSource.Key.Split("-").Last();
                if (matchedItemUids.Contains(uid))
                    continue; // know buy properties
                var sell = sellLookup.GetValueOrDefault(uid) ?? throw new Exception($"Could not find sell for trade item {uid} {tradeSource.Key}");
                soldAuctions.Add((
                    sell,
                    new Api.Client.Model.ItemSell(
                        seller: Guid.Empty.ToString("N"),
                        uuid: tradeSource.Value.OrderByDescending(t => t).First().ToString(),
                        buyer: Guid.Empty.ToString("N"),
                        itemTag: sell.Tag,
                        highestBid: 0,
                        timestamp: sell.End),
                    (SaveAuction)null));
                matchedItemUids.Add(uid);
                if (extraLog)
                    logger.LogInformation($"Added trade source {JsonConvert.SerializeObject(tradeSource)} for sell {JsonConvert.SerializeObject(sell)}");
            }

            List<Flip> finders = new();
            if (scopeFactory != null)
            {
                using (var scope = scopeFactory.CreateScope())
                using (var dbScoped = scope.ServiceProvider.GetRequiredService<TrackerDbContext>())
                {
                    finders = await dbScoped.Flips.Where(f => purchaseUid.Contains(f.AuctionId)).ToListAsync();
                }
            }
            var parallelOptions = new ParallelOptions()
            {
                MaxDegreeOfParallelism = 3,
                CancellationToken = new CancellationTokenSource(20000).Token
            };
            var noUidTask = CheckNoIdAuctions(sells, parallelOptions);
            var savedRods = new ConcurrentBag<PastFlip>();
            await Parallel.ForEachAsync(soldAuctions, parallelOptions, async (item, token) =>
            {
                if (flipIds.Contains(item.sell.UId))
                {
                    logger.LogInformation($"Already stored {item.sell.Uuid}");
                    return;
                }
                ApiSaveAuction buy;
                try
                {
                    buy = item.batchBuy == null
                        ? await GetAuction(item.buy.Uuid, item.sell, token).ConfigureAwait(false)
                        : CopyAsApiAuction(item.batchBuy);
                }
                catch (NoTradeItemException e)
                {
                    // nothing to attribute a cost to, retrying or splitting the batch can not change that
                    logger.LogWarning("Skipping sell {sellUuid} {tag}: {reason}", item.sell.Uuid, item.sell.Tag, e.Message);
                    return;
                }
                try
                {
                    var sell = item.sell;
                    var first = sells.FirstOrDefault();
                    if (first == null)
                    {
                        logger.LogWarning("No sell found in {item}", JsonConvert.SerializeObject(item));
                        return;
                    }
                    if (!sells.All(s => s.AuctioneerId == first.AuctioneerId) && (await flipStorageService.GetFlips(Guid.Parse(sell.AuctioneerId), sell.End, sell.End)).Any())
                        return; // no refresh request and already stored, skip calculation
                    if (buy.AuctioneerId == null)
                        logger.LogInformation($"trade check {item.buy.ItemTag}");
                    (FlipFlags flags, var change) = await CheckTrade(buy, sell);
                    // a trade acquisition after the pet purchase is a real cost of its own, only skip without one
                    if (!flags.HasFlag(FlipFlags.ViaTrade) && await WasLastBoughtOnPet(sell, item.buy, token))
                    {
                        logger.LogInformation("Skipping sell {sellUuid} {tag}: last bought as held item, counted in the pet flip", sell.Uuid, sell.Tag);
                        return;
                    }
                    var removedFromRod = !flags.HasFlag(FlipFlags.ViaTrade) && await UseRodRemovalAsPurchase(buy, sell, item.buy, orderedSells, token);
                    if (removedFromRod)
                        flags &= ~FlipFlags.DifferentBuyer; // the purchase is now the seller's own rod
                    var purchaseId = GetId(buy.Uuid);
                    var flipFound = finders.Where(f => f != null && f.AuctionId == purchaseId).OrderBy(f => f.Timestamp).FirstOrDefault();
                    if (buy.AuctioneerId == null)
                        logger.LogInformation($"trade produced  {item.buy.ItemTag}");
                    List<PastFlip.ProfitChange> changes = new();
                    try
                    {
                        // The rod credit covers the part. Its unrelated standalone sale cannot establish item changes.
                        changes = buy.HighestBidAmount < 0 ? new() : await profitChangeService.GetChanges(removedFromRod ? sell : buy, sell).ConfigureAwait(false);
                        if (buy.AuctioneerId == null)
                            logger.LogInformation($"trade changes retrieved  {item.buy.ItemTag}");
                        if (buy.HighestBidAmount >= 0 && buy.End > sell.End - TimeSpan.FromDays(14))
                            await AddListingAttempts(sell, changes);
                        if (change != null)
                            changes.Insert(0, change);
                    }
                    catch (System.Exception e)
                    {
                        logger.LogError(e, "Could not load profit changes");
                        throw;
                    }
                    if (changes.Any(c => c.PriceUnavailable))
                        flags |= FlipFlags.UncertainCost;
                    var unmeasured = buy.HighestBidAmount < 0 || flags.HasFlag(FlipFlags.UncertainCost);
                    var grossProfit = sell.HighestBidAmount - buy.HighestBidAmount;
                    if (!unmeasured && !removedFromRod)
                        flipSumaryEventProducer?.Produce(new FlipSumaryEvent()
                        {
                            Flipper = sell.AuctioneerId,
                            Buy = buy,
                            Sell = sell,
                            Finder = flipFound,
                            Profit = (int)grossProfit,
                        });
                    var profit = grossProfit + changes.Sum(c => c.Amount);
                    if (unmeasured || sell.End - buy.End > TimeSpan.FromDays(14))
                        profit = 0; // Unknown and uncertain costs are flagged; older outcomes are not counted as flips.
                    var name = GetDisplayName(buy, sell);
                    if (buy.AuctioneerId == null)
                        logger.LogInformation($"trade name determined {item.buy.ItemTag}");
                    if (item.sell.UId == 0)
                        item.sell.UId = AuctionService.Instance.GetId(item.sell.Uuid);
                    var flip = new PastFlip()
                    {
                        Flipper = Guid.Parse(sell.AuctioneerId),
                        ItemName = name,
                        ItemTag = sell.Tag,
                        ItemTier = sell.Tier,
                        Profit = profit,
                        SellPrice = item.sell.HighestBidAmount,
                        SellTime = item.sell.End,
                        PurchaseCost = buy.HighestBidAmount,
                        PurchaseTime = buy.End,
                        Uid = item.sell.UId,
                        PurchaseAuctionId = Guid.Parse(buy.Uuid),
                        SellAuctionId = Guid.Parse(sell.Uuid),
                        Version = 1,
                        TargetPrice = flipFound?.TargetPrice ?? 0,
                        FinderType = flipFound?.FinderType ?? LowPricedAuction.FinderType.UNKOWN,
                        ProfitChanges = changes,
                        Flags = flags
                    };
                    await flipStorageService.SaveFlip(flip);
                    userFlipCounter.Inc();
                    if (GetRemovedPartTags(flip).Any())
                        savedRods.Add(flip);
                    if (extraLog)
                        logger.LogInformation($"Saved flip {flip.Uid} {JsonConvert.SerializeObject(flip)}");

                    if (!removedFromRod && flipFound == default && changes.Count <= 1 && profit > 1_500_000 && buy.End > DateTime.UtcNow - TimeSpan.FromDays(1))
                    {
                        logger.LogInformation(VerdictLogTemplate, flip.PurchaseAuctionId.ToString("N"), FunnelVerdict.NotFound, "none", flip.Profit,
                            0, 0, false, null, null, GetId(buy.Bids?.OrderByDescending(b => b.Amount).FirstOrDefault()?.Bidder));
                        await MissedFlip(flip, "Flip not found at all", buy);
                    }
                    if (flipFound != default && changes.Count <= 1 && profit > 600_000 && buy.End > DateTime.UtcNow - TimeSpan.FromDays(1))
                    {
                        await LogFoundFlips(buy, flip);
                    }
                    flipIds.Enqueue(sell.UId);
                    if (flipIds.Count > 100)
                        flipIds.TryDequeue(out _);
                }
                catch (Exception e)
                {
                    logger.LogError(e, $"Failed to save flip {item.buy.Uuid} -> {item.sell.Uuid} {JsonConvert.SerializeObject(item.sell)}\n{JsonConvert.SerializeObject(buy)}");
                    throw;
                }
            });
            await ReconcileRemovedParts(savedRods);
            await noUidTask;
        }

        /// <summary>
        /// The trade a sell points at contains only coins, there is no item to take a purchase from
        /// </summary>
        internal class NoTradeItemException : Exception
        {
            public NoTradeItemException(string message) : base(message) { }
        }

        private static string GetItemUid(SaveAuction auction)
        {
            return auction.FlatenedNBT.First(n => n.Key == "uid").Value;
        }

        /// <summary>
        /// True when the seller's latest acquisition of this pet item before the sell was a pet auction holding it.
        /// The batch uid lookup ignores heldItemUuid, so such a sell is matched to an older standalone purchase
        /// (<paramref name="buy"/>), while the pet's own flip already credits the item removal.
        /// </summary>
        private async Task<bool> WasLastBoughtOnPet(SaveAuction sell, Api.Client.Model.ItemSell buy, CancellationToken token)
        {
            if (sell.Tag == null || !sell.Tag.StartsWith("PET_ITEM_"))
                return false;
            try
            {
                var latest = await GetLatestAcquisition(sell);
                if (latest == null || latest.Timestamp < buy.Timestamp || !IsPetBoughtBy(latest, sell.AuctioneerId))
                    return false;
                var pet = await GetAuction(latest.Uuid, sell, token);
                return pet.FlatenedNBT.Any(n => n.Key == "heldItem" && n.Value == sell.Tag);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not check pet purchases of {sellUuid}", sell.Uuid);
                return false;
            }
        }

        /// <summary>
        /// Newest recorded sale of the sold item before the sell itself, including pet auctions holding it via heldItemUuid
        /// </summary>
        private async Task<Api.Client.Model.ItemSell> GetLatestAcquisition(SaveAuction sell)
        {
            var history = await auctionsApi.ApiAuctionsUidUidSoldGetAsync(GetItemUid(sell));
            return history?.Where(s => s.Uuid != sell.Uuid && s.Timestamp < sell.End)
                .OrderByDescending(s => s.Timestamp).FirstOrDefault();
        }

        private static bool IsPetBoughtBy(Api.Client.Model.ItemSell sale, string playerId)
        {
            var tag = sale.ItemTag ?? "";
            var isPet = tag.StartsWith("PET_") && !tag.StartsWith("PET_ITEM") && !tag.StartsWith("PET_SKIN_");
            return isPet && string.Equals(sale.Buyer, playerId, StringComparison.OrdinalIgnoreCase);
        }

        private sealed record RodPartSale(Guid Seller, string Tag, string Uid, Guid SellId, DateTime AcquiredAt, DateTime SoldAt, bool Contested);
        private sealed record RodCredit(PastFlip Rod, long Amount, bool ExactLink);

        /// <summary>
        /// Prices a rod part the seller took out of a rod at the value the rod's flip credited for it,
        /// so the part's last standalone sale does not count as a purchase and the value is counted once.
        /// </summary>
        private async Task<bool> UseRodRemovalAsPurchase(ApiSaveAuction buy, SaveAuction sell, Api.Client.Model.ItemSell lastSale, List<SaveAuction> batch, CancellationToken token)
        {
            if (GetRodPartKind(sell.Tag) == null || string.Equals(lastSale.Buyer, sell.AuctioneerId, StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                var uid = GetItemUid(sell);
                var contested = batch.Any(other => other.AuctioneerId == sell.AuctioneerId && other.Tag == sell.Tag && GetItemUid(other) != uid);
                var sale = new RodPartSale(Guid.Parse(sell.AuctioneerId), sell.Tag, uid, Guid.Parse(sell.Uuid), lastSale.Timestamp, sell.End, contested);
                var credit = await FindRodCredit(sale, token);
                if (credit == null || !await ClaimRodCredit(credit, sale))
                    return false;
                buy.Uuid = credit.Rod.PurchaseAuctionId.ToString("N");
                buy.HighestBidAmount = credit.Amount;
                buy.End = credit.Rod.PurchaseTime;
                return true;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not check rod removals of {sellUuid}", sell.Uuid);
                return false;
            }
        }

        /// <summary>
        /// A part uuid identifies one part. A rod without one is reserved atomically before anything is saved,
        /// and a retry of the same sale gets its reservation back.
        /// </summary>
        private async Task<bool> ClaimRodCredit(RodCredit credit, RodPartSale sale)
        {
            return credit.ExactLink || await flipStorageService.TryClaimRodCredit(credit.Rod.PurchaseAuctionId, sale.Tag, sale.SellId);
        }

        /// <summary>
        /// Parts can sell before their rod, so once a rod flip is stored the parts it credits are repriced.
        /// Runs after a batch so that rods and parts saved in parallel see each other.
        /// </summary>
        private async Task ReconcileRemovedParts(IEnumerable<PastFlip> rods)
        {
            using var timeout = new CancellationTokenSource(20000);
            foreach (var rod in rods)
            {
                try
                {
                    foreach (var tag in GetRemovedPartTags(rod))
                        await RepricePartsOfRod(rod, tag, timeout.Token);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Could not reconcile parts removed from {rodSale}", rod.SellAuctionId);
                }
            }
        }

        private async Task RepricePartsOfRod(PastFlip rod, string tag, CancellationToken token)
        {
            var start = rod.SellTime - RodCreditWindow > rod.PurchaseTime ? rod.SellTime - RodCreditWindow : rod.PurchaseTime;
            var end = rod.PurchaseTime + RodCreditWindow;
            if (start > end)
                return;
            var flips = await flipStorageService.GetFlips(rod.Flipper, start, end);
            foreach (var part in flips.Where(f => f.ItemTag == tag && f.PurchaseTime <= rod.PurchaseTime && f.PurchaseAuctionId != rod.PurchaseAuctionId).ToList())
            {
                if (!IsGhostPartPurchase(part) && !await IsPricedFromRod(part, token))
                    continue;
                var sold = await GetAuction(part.SellAuctionId.ToString("N"), null, token);
                var sale = new RodPartSale(rod.Flipper, tag, GetItemUid(sold), part.SellAuctionId, part.PurchaseTime, part.SellTime, false);
                var credit = await FindRodCredit(sale, token);
                if (credit?.Rod.PurchaseAuctionId != rod.PurchaseAuctionId || !await ClaimRodCredit(credit, sale))
                    continue;
                ApplyRodCredit(part, credit, sold);
                await flipStorageService.SaveFlip(part);
            }
        }

        /// <summary>
        /// An earlier rod already priced this part, so a newer rod holding it may replace that credit
        /// </summary>
        private async Task<bool> IsPricedFromRod(PastFlip part, CancellationToken token)
        {
            if (part.Flags.HasFlag(FlipFlags.ViaTrade) || part.PurchaseAuctionId == Guid.Empty)
                return false;
            var purchase = await GetAuction(part.PurchaseAuctionId.ToString("N"), null, token);
            return purchase.Tag != part.ItemTag
                && purchase.FlatenedNBT.TryGetValue($"{GetRodPartKind(part.ItemTag)}.part", out var held)
                && string.Equals(held, part.ItemTag, StringComparison.OrdinalIgnoreCase);
        }

        private static void ApplyRodCredit(PastFlip part, RodCredit credit, SaveAuction sold)
        {
            part.PurchaseAuctionId = credit.Rod.PurchaseAuctionId;
            part.PurchaseCost = credit.Amount;
            part.PurchaseTime = credit.Rod.PurchaseTime;
            part.TargetPrice = 0;
            part.FinderType = LowPricedAuction.FinderType.UNKOWN;
            part.Flags &= ~FlipFlags.DifferentBuyer;
            // Keep sale fees and any unexplained legacy flag. Replace standalone comparisons with sale warnings.
            var changes = part.ProfitChanges?.ToList() ?? [];
            if (changes.RemoveAll(c => c.Label != "ah tax" && !c.Label.StartsWith("Listing attempt ")) > 0)
                part.Flags &= ~FlipFlags.UncertainCost;
            changes.AddRange(ProfitChangeService.GetValuationWarnings(sold));
            if (changes.Any(c => c.PriceUnavailable))
                part.Flags |= FlipFlags.UncertainCost;
            part.SerialisedProfitChanges = null;
            part.ProfitChanges = changes;
            part.Profit = GetPartProfit(part);
        }

        private static long GetPartProfit(PastFlip part)
        {
            return part.Flags.HasFlag(FlipFlags.UncertainCost) || part.SellTime - part.PurchaseTime > RodCreditWindow
                ? 0
                : part.SellPrice - part.PurchaseCost + (part.ProfitChanges?.Sum(c => c.Amount) ?? 0);
        }

        private async Task<RodCredit> FindRodCredit(RodPartSale sale, CancellationToken token)
        {
            var kind = GetRodPartKind(sale.Tag);
            var label = $"{sale.Tag.ToLowerInvariant()} {kind}.part removed";
            var flips = (await flipStorageService.GetFlips(sale.Seller, sale.SoldAt - RodCreditWindow, sale.SoldAt + RodCreditWindow)).ToList();
            var candidates = flips.Where(f => CreditsRodPart(f, label, sale.AcquiredAt, sale.SoldAt) && !IsRodCreditClaimed(flips, f, sale))
                .OrderByDescending(f => f.PurchaseTime).ToList();
            if (candidates.Count == 0)
                return null;
            var earliest = candidates[^1].PurchaseTime;
            var contested = sale.Contested || flips.Any(f => f.ItemTag == sale.Tag && f.SellAuctionId != sale.SellId && f.SellTime > earliest && IsGhostPartPurchase(f));
            var (rod, exact) = await SelectRodHoldingPart(candidates, sale, kind, contested, token);
            return rod == null ? null : new(rod, rod.ProfitChanges.First(c => c.Label == label).Amount, exact);
        }

        private static string GetRodPartKind(string tag)
        {
            return tag?.Split('_').Last() switch
            {
                "HOOK" => "hook",
                "LINE" => "line",
                "SINKER" => "sinker",
                _ => null
            };
        }

        private static IEnumerable<string> GetRemovedPartTags(PastFlip flip)
        {
            return (flip.ProfitChanges ?? Enumerable.Empty<PastFlip.ProfitChange>())
                .Where(c => c.Label?.EndsWith(".part removed") == true)
                .Select(c => c.Label.Split(' ')[0].ToUpperInvariant())
                .Where(tag => GetRodPartKind(tag) != null)
                .Distinct();
        }

        /// <summary>
        /// The part's recorded purchase was won by another player and no trade explains how the seller got it
        /// </summary>
        private static bool IsGhostPartPurchase(PastFlip flip)
        {
            return flip.Flags.HasFlag(FlipFlags.DifferentBuyer) && !flip.Flags.HasFlag(FlipFlags.ViaTrade);
        }

        private static bool CreditsRodPart(PastFlip flip, string label, DateTime lastSale, DateTime partSold)
        {
            return flip.PurchaseAuctionId != Guid.Empty && flip.PurchaseTime >= lastSale && flip.PurchaseTime < partSold
                && partSold - flip.PurchaseTime <= RodCreditWindow
                && (flip.ProfitChanges?.Any(c => c.Label == label && c.Amount > 0) ?? false);
        }

        private static bool IsRodCreditClaimed(List<PastFlip> flips, PastFlip rod, RodPartSale sale)
        {
            return flips.Any(f => f.PurchaseAuctionId == rod.PurchaseAuctionId && f.ItemTag == sale.Tag && f.SellAuctionId != sale.SellId);
        }

        /// <summary>
        /// Walks the rods newest first. The part uuid in a rod's NBT is an exact link, unless a newer rod without
        /// a uuid could have held the part. A rod without a uuid is only used when nothing else could claim it.
        /// </summary>
        private async Task<(PastFlip rod, bool exact)> SelectRodHoldingPart(List<PastFlip> candidates, RodPartSale sale, string kind, bool contested, CancellationToken token)
        {
            var unlinked = new List<PastFlip>();
            foreach (var candidate in candidates)
            {
                var rod = await GetAuction(candidate.PurchaseAuctionId.ToString("N"), null, token);
                if (!rod.FlatenedNBT.TryGetValue($"{kind}.uuid", out var partUuid))
                    unlinked.Add(candidate);
                else if (partUuid.Replace("-", "").EndsWith(sale.Uid, StringComparison.OrdinalIgnoreCase))
                    return (unlinked.Count == 0 ? candidate : null, true);
            }
            return (unlinked.Count == 1 && !contested ? unlinked[0] : null, false);
        }

        private static List<(SaveAuction sell, Api.Client.Model.ItemSell buy, SaveAuction batchBuy)> MatchPurchases(
            List<SaveAuction> orderedSells, Dictionary<string, List<Api.Client.Model.ItemSell>> existingPurchases)
        {
            return orderedSells.Select(sell =>
            {
                var uid = GetItemUid(sell);
                var apiBuy = existingPurchases.GetValueOrDefault(uid)?.Where(v => v.Uuid != sell.Uuid
                                        && (v.Timestamp < sell.End || v.Timestamp > DateTime.UtcNow))
                                    .OrderByDescending(v => v.Timestamp).FirstOrDefault();
                var batchBuy = orderedSells.Where(candidate => GetItemUid(candidate) == uid
                                        && candidate.Uuid != sell.Uuid && candidate.End < sell.End)
                                    .OrderByDescending(candidate => candidate.End).FirstOrDefault();
                if (batchBuy != null && (apiBuy == null || batchBuy.End >= apiBuy.Timestamp))
                    return (sell, ToItemSell(batchBuy), batchBuy);
                return (sell, apiBuy, (SaveAuction)null);
            }).Where(match => match.Item2 != null).ToList();
        }

        private static ApiSaveAuction CopyAsApiAuction(SaveAuction auction)
        {
            return JsonConvert.DeserializeObject<ApiSaveAuction>(JsonConvert.SerializeObject(auction));
        }

        private static Api.Client.Model.ItemSell ToItemSell(SaveAuction auction)
        {
            return new Api.Client.Model.ItemSell(
                seller: auction.AuctioneerId,
                uuid: auction.Uuid,
                buyer: auction.Bids?.OrderByDescending(b => b.Amount).FirstOrDefault()?.Bidder ?? Guid.Empty.ToString("N"),
                itemTag: auction.Tag,
                highestBid: auction.HighestBidAmount,
                timestamp: auction.End);
        }

        private async Task MissedFlip(PastFlip flip, string v, SaveAuction buy)
        {
            if (flip.PurchaseCost < 0 || flip.Flags.HasFlag(FlipFlags.UnknownCost) || flip.Flags.HasFlag(FlipFlags.UncertainCost))
                return;
            logger.LogInformation(MissedLogTemplate, flip.PurchaseAuctionId.ToString("N"), v, flip.Profit);
            using var scope = scopeFactory.CreateScope();
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var webhook = configuration["UNFOUND_FLIP_WEBHOOK"];
            if (webhook == null)
                return;
            var client = new System.Net.Http.HttpClient();
            long? profitPercent = flip.PurchaseCost > 0 ? flip.Profit * 100 / flip.PurchaseCost : null;
            var percentage = profitPercent.HasValue ? $" (`{profitPercent}%`)" : "";
            var text = $"{buy.ItemName}\nFlipped for {flip.Profit:N0} coins{percentage} within {flip.SellTime - flip.PurchaseTime}";
            if (flip.SellTime - flip.PurchaseTime < TimeSpan.FromMinutes(15) && (flip.Profit > 100_000_000 || profitPercent > 10_000) && buy.FlatenedNBT.Any(n => Constants.AttributeKeys.Contains(n.Key)))
                return;
            if (buy.StartingBid == 0)
                text += $"\nPageflipped";
            if (!buy.Bin)
                text += $"\n**Auction**";

            var body = JsonConvert.SerializeObject(new
            {
                embeds = new[] { new {
                    description = text,
                    url = $"https://sky.coflnet.com/auction/{flip.PurchaseAuctionId:n}",
                    title = v,
                    footer = new { text = "SkyCofl", icon_url = "https://sky.coflnet.com/logo192.png" },
                    thumbnail = new { url = $"https://sky.coflnet.com/static/icon/{flip.ItemTag}" },
                    avatar_url = "https://sky.coflnet.com/logo192.png",
                    } }
            });
            await client.PostAsync(webhook, new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            await flipStorageService.SaveUnknownFlip(flip);
        }

        internal const string VerdictLogTemplate = "Flip {AuctionUuid} verdict {Verdict} finder {Finder} profit {Profit} receivers {ReceiverCount} clicks {ClickCount} buyerReceived {BuyerReceived} leadSeconds {FoundToSold} sendLeadSeconds {FirstReceiveToSold} buyer {BuyerHash}";
        internal const string MissedLogTemplate = "Flip {AuctionUuid} missed reason {Reason} profit {Profit}";

        private async Task LogFoundFlips(ApiSaveAuction buy, PastFlip flip)
        {
            using var scope = scopeFactory.CreateScope();
            using var dbScoped = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var mcService = scope.ServiceProvider.GetRequiredService<McConnect.Api.IConnectApi>();
            var buyerUuid = buy.Bids.OrderByDescending(b => b.Amount).First().Bidder;
            var playerId = GetId(buyerUuid);
            var purchaseUid = GetId(buy.Uuid);
            var userTask = mcService.ConnectMinecraftMcUuidGetAsync(buyerUuid); ;
            var sendEvents = await dbScoped.FlipEvents.Where(f => purchaseUid == f.AuctionId).ToListAsync();
            if (sendEvents.Count <= 1)
            {
                logger.LogInformation(VerdictLogTemplate, flip.PurchaseAuctionId.ToString("N"), FunnelVerdict.FoundNotSent, "unknown", flip.Profit,
                    sendEvents.Count(e => e.Type == FlipEventType.FLIP_RECEIVE), 0, false, null, null, playerId);
                await MissedFlip(flip, "Flip not sent to anybody (blocked)", buy);
                return;
            }
            var user = await userTask;
            var userIds = user?.Accounts?.Select(a => GetId(a.AccountUuid)).ToHashSet() ?? [];
            // only used for the verdict log line, a failure here must not fail the consumer
            List<FinderContext> contexts = null;
            var flips = new List<Flip>();
            try
            {
                contexts = (await flipStorageService.GetFinderContexts(flip.PurchaseAuctionId)).ToList();
                flips = await dbScoped.Flips.Where(f => f.AuctionId == purchaseUid).ToListAsync();
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not load finder data of {AuctionUuid} for the verdict", flip.PurchaseAuctionId.ToString("N"));
                flips = new List<Flip>();
            }
            var result = FunnelClassifier.Classify(new FunnelInput
            {
                Contexts = contexts ?? [],
                Flips = flips,
                Profit = flip.Profit,
                Now = DateTime.UtcNow
            }, sendEvents, userIds);
            var stats = EventStats.FromEvents(sendEvents, userIds);
            logger.LogInformation(VerdictLogTemplate, flip.PurchaseAuctionId.ToString("N"), result.Verdict,
                result.Findings.FirstOrDefault()?.Finder.ToString() ?? "none", flip.Profit, stats.ReceiveCount, stats.ClickCount, result.BuyerReceived,
                result.Timings.FoundToSoldSeconds, result.Timings.FirstReceiveToSoldSeconds, playerId);
            if (result.QualifiesForExempt)
            {
                // like before the classifier existed: loaded here without catch so this branch fails the same way
                contexts ??= (await flipStorageService.GetFinderContexts(flip.PurchaseAuctionId)).ToList();
                var medianSniperFinder = contexts.Where(f => f.Finder == LowPricedAuction.FinderType.SNIPER_MEDIAN).FirstOrDefault();
                if (medianSniperFinder == null)
                {
                    logger.LogInformation("Flip {AuctionUuid} exempt skipped, no sniper median context profit {Profit}", flip.PurchaseAuctionId.ToString("N"), flip.Profit);
                    return;
                }
                var key = medianSniperFinder.Context.GetValueOrDefault("key");
                if (key == null)
                {
                    logger.LogInformation("Flip {AuctionUuid} exempt skipped, no key profit {Profit}", flip.PurchaseAuctionId.ToString("N"), flip.Profit);
                    return;
                }
                await flipStorageService.SaveOutspedFlip(buy.Tag, key, flip.PurchaseAuctionId);
                await MissedFlip(flip, "Excempted now", buy);
            }
        }

        private static List<Guid> GetItemUuids(IEnumerable<SaveAuction> sells)
        {
            return sells.Select(s => s.FlatenedNBT.Where(n => n.Key == "uuid").FirstOrDefault().Value)
                .Where(v => v != default).Select(Guid.Parse).ToHashSet().ToList();
        }

        private async Task AddListingAttempts(SaveAuction sell, List<PastFlip.ProfitChange> changes)
        {
            try
            {
                var uidKv = sell.FlatenedNBT.FirstOrDefault(n => n.Key == "uid");
                var uid = uidKv.Value;
                if (string.IsNullOrEmpty(uid))
                {
                    // nothing we can query
                    return;
                }
                if (playerApi == null)
                {
                    logger.LogWarning("playerApi is not available, skipping listing attempts lookup");
                    return;
                }

                object listings;
                try
                {
                    // We don't have a stable compile-time type for the playerApi return value here
                    // (it comes from an external client package). Load it as object and use
                    // reflection below to read the properties we need. This avoids compile
                    // errors when the model type differs between packages/versions.
                    listings = await playerApi.ApiPlayerPlayerUuidAuctionsGetAsync(sell.AuctioneerId, 0, new Dictionary<string, string>() { { "UId", uid }, { "HighestBid", "0" } });
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Could not load listings for {auctioneer} uid {uid}", sell.AuctioneerId, uid);
                    return;
                }
                if (listings == null)
                    return;

                // listingObj is some enumerable (likely List<T>). Try to enumerate it safely.
                if (listings is System.Collections.IEnumerable enumListings)
                {
                    foreach (var listingObj in enumListings)
                    {
                        if (listingObj == null)
                            continue;

                        try
                        {
                            var t = listingObj.GetType();

                            // Auction id can be named AuctionId or Uuid depending on model
                            var auctionIdProp = t.GetProperty("AuctionId") ?? t.GetProperty("Uuid") ?? t.GetProperty("Uuid");
                            var auctionIdVal = auctionIdProp?.GetValue(listingObj)?.ToString();
                            if (auctionIdVal == null)
                                continue;
                            if (auctionIdVal == sell.Uuid)
                                continue;

                            // Highest bid amount: try common property names
                            var highestProp = t.GetProperty("HighestBidAmount") ?? t.GetProperty("HighestBid") ?? t.GetProperty("HighestBidAmount");
                            var startingProp = t.GetProperty("StartingBid") ?? t.GetProperty("StartingBid");

                            long highest = 0;
                            long starting = 0;

                            if (highestProp != null && highestProp.GetValue(listingObj) != null)
                                highest = Convert.ToInt64(highestProp.GetValue(listingObj));
                            if (startingProp != null && startingProp.GetValue(listingObj) != null)
                                starting = Convert.ToInt64(startingProp.GetValue(listingObj));

                            var change = profitChangeService.GetAhTax(highest, starting, sell.End);
                            change.ContextItemId = AuctionService.Instance.GetId(auctionIdVal);
                            change.Label = $"Listing attempt {starting}";
                            changes.Add(change);

                            // Try to read HighestBid for logging as well
                            var highestBidProp = t.GetProperty("HighestBid");
                            var highestBidVal = highestBidProp != null ? highestBidProp.GetValue(listingObj)?.ToString() : null;
                            Console.WriteLine($"Found listing attempt {starting} {highestBidVal ?? highest.ToString()} {auctionIdVal} for {sell.Uuid}");
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Could not parse listing object for {sell}", sell?.Uuid);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error while checking listing attempts for {sell}", sell?.Uuid);
            }
        }

        private async Task<(FlipFlags, PastFlip.ProfitChange)> CheckTrade(ApiSaveAuction buy, SaveAuction sell)
        {
            var flags = FlipFlags.None;
            var itemUuid = sell.FlatenedNBT.Where(n => n.Key == "uuid").FirstOrDefault().Value;
            if (buy.Bids == null)
            {
                if (buy.HighestBidAmount < 0)
                    return UnknownTradeCost(FlipFlags.ViaTrade | buy.TradeFlags);
                return TradeCostChange(FlipFlags.ViaTrade | buy.TradeFlags, buy.HighestBidAmount, "bought via trade");
            }
            if (buy.Bids.OrderByDescending(b => b.Amount).First().Bidder == sell.AuctioneerId || itemUuid == default)
            {
                return (flags, null);
            }
            if (sell.Uuid == Guid.Empty.ToString("N"))
                flags |= FlipFlags.ViaTrade;
            else
                flags |= FlipFlags.DifferentBuyer;

            // check trade
            var items = await itemsApi.ApiItemsFindUuidPostAsync(new(){
                            new (){
                                Tag = sell.Tag,
                                Uuid = Guid.Parse(sell.FlatenedNBT.Where(n => n.Key == "uuid").FirstOrDefault().Value ?? Guid.Empty.ToString("N"))
                            }
                        });
            if (items.Count <= 0)
            {
                return (flags, null);
            }
            // TODO: maybe make sure to use best match to sell modifiers
            var itemInfo = items.Where(f => !f.ItemName.StartsWith("§f§f")).Take(10); // probably auction listings create new wrong item ids
            var itemTrade = new List<Transaction>();
            PlayerState.Client.Model.Item itemStateAtTrade = null;
            foreach (var trade in itemInfo.OrderByDescending(i=>i.Id))
            {
                itemTrade = await transactionApi.TransactionItemItemIdGetAsync(trade.Id ?? throw new Exception("no item id"), 0);
                if (itemTrade.Count > 0)
                {
                    logger.LogInformation("Found trade info for item {item}", JsonConvert.SerializeObject(trade));
                    itemStateAtTrade = trade;
                    break;
                }
                logger.LogInformation("No trade info for item {item}", JsonConvert.SerializeObject(trade));
            }
            if (itemTrade.Count > 0)
            {
                (int itemCount, long tradeEstimate, var tradeItems) = await GetTradeValue(itemTrade, Guid.Parse(sell.AuctioneerId), sell.Start == default ? sell.End : sell.Start);
                var acquisition = GetRelevantTradeEntry(itemTrade, Guid.Parse(sell.AuctioneerId), sell.Start == default ? sell.End : sell.Start);
                (tradeEstimate, var shareFlags) = await GetCostShare(acquisition, tradeItems, tradeEstimate);
                flags |= FlipFlags.ViaTrade | shareFlags;
                buy.HighestBidAmount = tradeEstimate;
                logger.LogInformation("From trade parts {parts} got {itemCount} {estimate}", JsonConvert.SerializeObject(itemTrade), itemCount, tradeEstimate);
                // adjust buy state to match traded attributes
                representationConverter.TryUpdatingBuyState(buy, itemStateAtTrade, acquisition == null ? new() : new() { acquisition });
                if (tradeEstimate < 0)
                    return UnknownTradeCost(flags);
                return TradeCostChange(flags, tradeEstimate, "bought by trade");
            }

            return (flags, null);
        }



        // RECEIVE flag of PlayerState Transaction.TransactionType (item entered the inventory = was bought)
        private const int ReceivedFlag = 1;
        private const int TradeReceivedType = 33;

        private static Transaction GetRelevantTradeEntry(List<Transaction> itemTrade, Guid? sellerUuid = null, DateTime? before = null)
        {
            IEnumerable<Transaction> matchingEntries = itemTrade;
            if (sellerUuid.HasValue)
            {
                matchingEntries = matchingEntries.Where(t => t.PlayerUuid == sellerUuid.Value);
            }
            var candidates = matchingEntries;
            if (before.HasValue)
            {
                candidates = matchingEntries.Where(t => t.TimeStamp <= before.Value);
            }
            // Prefer the trade where the player received (bought) the item over a later trade where they
            // gave it away (sold it). Without this a trade->trade flip takes the sell trade as the buy
            // source and records the sell value as the purchase cost.
            var receivedEntry = candidates.Where(t => t.Type.HasValue && (int)t.Type.Value == TradeReceivedType)
                .OrderByDescending(t => t.TimeStamp)
                .FirstOrDefault();
            return receivedEntry;
        }

        private static (FlipFlags, PastFlip.ProfitChange) TradeCostChange(FlipFlags flags, long cost, string singleItemWording)
        {
            if (flags.HasFlag(FlipFlags.UncertainCost))
                return (flags, new PastFlip.ProfitChange($"Item was traded with other items for about {cost} coins (even share, item value unknown)", 0));
            if (flags.HasFlag(FlipFlags.MultiItemTrade))
                return (flags, new PastFlip.ProfitChange($"Item was traded with other items for about {cost} coins", 0));
            return (flags, new PastFlip.ProfitChange($"Item was {singleItemWording} for {cost} coins", -1));
        }

        private static (FlipFlags, PastFlip.ProfitChange) UnknownTradeCost(FlipFlags flags)
        {
            return (flags | FlipFlags.UnknownCost,
                new PastFlip.ProfitChange("Acquisition cost unknown: outgoing trade consideration could not be valued", 0));
        }

        private async Task<(int itemCount, long tradeEstimate, List<Transaction> items)> GetTradeValue(
            List<Transaction> itemTrade, Guid? sellerUuid = null, DateTime? before = null)
        {
            var entry = GetRelevantTradeEntry(itemTrade, sellerUuid, before);
            if (entry == null)
                return (0, -1, new());
            var items = await GetTradeItems(entry);
            var received = items.Where(t => t.ItemId != COIN_ID && IsReceived(t)).ToList();
            if (received.Count == 0)
                return (0, -1, items);
            var cost = items.Where(t => t.ItemId == COIN_ID)
                .Sum(t => IsReceived(t) ? -t.Amount : t.Amount) / 10;
            foreach (var outgoing in items.Where(t => t.ItemId != COIN_ID && !IsReceived(t)))
            {
                var basis = await GetOutgoingCost(outgoing);
                if (!basis.HasValue)
                    return (received.Count, -1, items);
                cost += basis.Value;
            }
            // Negative net consideration is not a free acquisition with a measured profit.
            return (received.Count, cost < 0 ? -1 : cost / received.Count, items);
        }

        /// <summary>
        /// Replaces the even split of a multi-item trade with the item's share of the estimated value.
        /// </summary>
        /// <returns>The item's cost and how it was determined, uncertain when the item itself could not be valued</returns>
        private async Task<(long cost, FlipFlags flags)> GetCostShare(Transaction acquisition, List<Transaction> tradeItems, long evenSplit)
        {
            var received = tradeItems.Where(t => t.ItemId != COIN_ID && IsReceived(t)).ToList();
            if (received.Count <= 1)
                return (evenSplit, FlipFlags.None);
            if (evenSplit <= 0)
                return (evenSplit, FlipFlags.MultiItemTrade);
            var shares = await GetBundleShares(acquisition, received, evenSplit);
            if (!shares.TryGetValue(acquisition.ItemId, out var share))
                return (evenSplit, FlipFlags.MultiItemTrade | FlipFlags.UncertainCost);
            return (share.cost, share.uncertain ? FlipFlags.MultiItemTrade | FlipFlags.UncertainCost : FlipFlags.MultiItemTrade);
        }

        private Task<Dictionary<long, (long cost, bool uncertain)>> GetBundleShares(Transaction acquisition, List<Transaction> received, long evenSplit)
        {
            var valued = bundleShares.Value;
            if (valued == null)
                return LoadBundleShares(received, evenSplit);
            return valued.GetOrAdd((acquisition.PlayerUuid, acquisition.TimeStamp),
                _ => new(() => LoadBundleShares(received, evenSplit))).Value;
        }

        /// <returns>The cost of each received item by id and whether that cost is only an even share</returns>
        private async Task<Dictionary<long, (long cost, bool uncertain)>> LoadBundleShares(List<Transaction> received, long evenSplit)
        {
            var states = await GetItemStates(received);
            // the even split only dropped the remainder, so this restores the trade total to within one coin per item
            var shares = await representationConverter.SplitByEstimate(states, evenSplit * received.Count);
            return received.Zip(shares).GroupBy(p => p.First.ItemId)
                .ToDictionary(g => g.Key, g => (g.Sum(p => p.Second.cost), g.Any(p => p.Second.uncertain)));
        }

        /// <returns>The state of each received item, null where it is not known</returns>
        private async Task<List<SaveAuction>> GetItemStates(List<Transaction> received)
        {
            var states = new List<SaveAuction>();
            foreach (var transaction in received)
                states.Add(await GetItemState(transaction));
            return states;
        }

        private async Task<SaveAuction> GetItemState(Transaction transaction)
        {
            PlayerState.Client.Model.Item item;
            try
            {
                item = await itemsApi.ApiItemsIdGetAsync(transaction.ItemId, 0);
            }
            catch (PlayerState.Client.Client.ApiException error) when (error.ErrorCode == 404)
            {
                return null;
            }
            if (item?.ExtraAttributes == null)
                return null;
            var state = representationConverter.FromItemRepresent(item);
            state.Count = (int)transaction.Amount;
            return state;
        }

        private static bool IsReceived(Transaction transaction)
        {
            return transaction.Type.HasValue && ((int)transaction.Type.Value & ReceivedFlag) != 0;
        }

        private async Task<List<Transaction>> GetTradeItems(Transaction entry)
        {
            var window = await transactionApi.TransactionPlayerPlayerUuidGetAsync(entry.PlayerUuid, 1, entry.TimeStamp);
            return window.Where(t => t.PlayerUuid == entry.PlayerUuid && t.TimeStamp == entry.TimeStamp).ToList();
        }

        private async Task<long?> GetOutgoingCost(Transaction outgoing)
        {
            // Only a prior, single-item coin purchase establishes an unambiguous historical basis.
            // Do not use current estimates, old linked auction NBT, or recursively value barter chains.
            List<Transaction> history;
            try
            {
                history = await transactionApi.TransactionItemItemIdGetAsync(outgoing.ItemId, 0);
            }
            catch (PlayerState.Client.Client.ApiException error) when (error.ErrorCode == 404)
            {
                return null;
            }
            var acquisition = GetRelevantTradeEntry(history ?? new(), outgoing.PlayerUuid, outgoing.TimeStamp);
            if (acquisition == null || acquisition.TimeStamp >= outgoing.TimeStamp)
                return null;
            var items = await GetTradeItems(acquisition);
            var nonCoins = items.Where(t => t.ItemId != COIN_ID).ToList();
            if (nonCoins.Count != 1 || nonCoins[0].ItemId != outgoing.ItemId
                || !IsReceived(nonCoins[0]) || nonCoins[0].Amount != outgoing.Amount)
                return null;
            var coins = items.Where(t => t.ItemId == COIN_ID).ToList();
            if (coins.Count == 0 || coins.Any(IsReceived))
                return null;
            return coins.Sum(t => t.Amount) / 10;
        }

        private async Task CheckNoIdAuctions(IEnumerable<SaveAuction> sells, ParallelOptions parallelOptions)
        {

            var noUidCheck = sells.Where(s => !s.FlatenedNBT.Where(n => n.Key == "uid").Any() && s.HighestBidAmount > 0)
                                .Where(s => s.End > DateTime.UtcNow - TimeSpan.FromDays(1)) // old not important
                                .GroupBy(s => new { s.AuctioneerId, s.Tag });
            await Parallel.ForEachAsync(noUidCheck, async (item, token) =>
            {
                var logMore = item.First().Tag == "PINK_DONUT_PERSONALITY";
                var query = new Dictionary<string, string>() {
                    { "tag", item.Key.Tag },
                    { "EndAfter", (item.First().End - TimeSpan.FromDays(14)).ToUnix().ToString() } };
                var purchases = await playerApi.ApiPlayerPlayerUuidBidsGetAsync(item.Key.AuctioneerId, 0, query);
                if (logMore)
                    logger.LogInformation($"Found {purchases.Count} purchases for {item.Key.AuctioneerId} {item.Key.Tag}");
                (Api.Client.Model.BidResult Bid, ApiSaveAuction Auction)? previousAuction = null;
                foreach (var purchase in purchases.OrderByDescending(p => p.End).Where(p => p.End < item.First().End))
                {
                    var buyResp = await GetAuction(purchase.AuctionId, null, token).ConfigureAwait(false);
                    var match = buyResp.FlatenedNBT.FirstOrDefault(n => item.Any(i => i.FlatenedNBT.Any(f => f.Key == n.Key && f.Value == n.Value)));
                    if (logMore)
                        logger.LogInformation($"Found match {match.Key} {match.Value}");
                    // some items don't have any nbt data
                    if (match.Key == null && buyResp.FlatenedNBT.Count > 0)
                        continue;
                    var sell = item.Where(i => i.FlatenedNBT.Any(f => f.Key == match.Key && f.Value == match.Value)).FirstOrDefault();
                    if (sell == null && buyResp.FlatenedNBT.Count > 0)
                        continue;
                    sell = item.First();
                    var buyPrice = buyResp.HighestBidAmount;
                    var tax = profitChangeService.GetAhTax(sell.HighestBidAmount, sell.StartingBid, sell.End);
                    var changes = new List<PastFlip.ProfitChange>() { tax };
                    if (sell.Count < buyResp.Count)
                    {
                        buyPrice = buyPrice * sell.Count / buyResp.Count;
                        var reduction = buyResp.HighestBidAmount - buyPrice;
                        changes.Add(new PastFlip.ProfitChange($"Stacked item sold partially", -reduction));
                    }
                    var profit = sell.HighestBidAmount - buyPrice;
                    profit += tax.Amount;
                    // a later purchase only belongs to this sale when this purchase alone can't fill the sold stack
                    if (previousAuction is { } previous && sell.Count > buyResp.Count)
                    {
                        profit -= previous.Bid.HighestBid;
                        var purchaseCost = new PastFlip.ProfitChange($"Item purchase (combined stack)", -previous.Bid.HighestBid)
                        {
                            ContextItemId = AuctionService.Instance.GetId(previous.Bid.AuctionId)
                        };
                        changes.Add(purchaseCost);
                        changes.AddRange(ProfitChangeService.GetValuationWarnings(previous.Auction));
                    }
                    else if (sell.Count > buyResp.Count)
                    {
                        // has sold multiple purchases in one auction
                        previousAuction = (purchase, buyResp);
                        continue;
                    }
                    if (await IsRemovedDrillPart(purchase, sell))
                        return;

                    changes.AddRange(ProfitChangeService.GetValuationWarnings(buyResp, sell));
                    var uncertain = changes.Any(c => c.PriceUnavailable);
                    if (uncertain || sell.End - buyResp.End > TimeSpan.FromDays(14))
                        profit = 0;
                    var flip = new PastFlip()
                    {
                        Flags = uncertain ? FlipFlags.UncertainCost : FlipFlags.None,
                        Flipper = Guid.Parse(sell.AuctioneerId),
                        ItemName = sell.ItemName,
                        ItemTag = sell.Tag,
                        ItemTier = sell.Tier,
                        Profit = profit,
                        SellPrice = sell.HighestBidAmount,
                        SellTime = sell.End,
                        PurchaseCost = buyResp.HighestBidAmount,
                        PurchaseTime = buyResp.End,
                        Uid = sell.UId,
                        PurchaseAuctionId = Guid.Parse(buyResp.Uuid),
                        SellAuctionId = Guid.Parse(sell.Uuid),
                        Version = 1,
                        TargetPrice = 0,
                        FinderType = LowPricedAuction.FinderType.UNKOWN,
                        ProfitChanges = changes
                    };
                    if (logMore)
                        logger.LogInformation($"Found flip {flip.Profit} {flip.ItemName} {flip.SellTime} {flip.PurchaseTime} {flip.SellAuctionId} {flip.PurchaseAuctionId}");
                    await flipStorageService.SaveFlip(flip);
                    Console.WriteLine($"Found flip https://sky.coflnet.com/a/{buyResp.Uuid} -> https://sky.coflnet.com/a/{sell.Uuid}");
                    return;
                }
            });
        }


        HashSet<string> partIds = [
            "goblin_omelette",
            "goblin_omelette_sunny_side",
            "goblin_omelette_pesto",
            "goblin_omelette_spicy",
            "starfall_seasoning",
            "goblin_omelette_blue_cheese",
            "tungsten_keychain",
            "mithril_drill_engine",
            "ruby_polished_drill_engine",
            "amber_polished_drill_engine",
            "titanium_drill_engine",
            "sapphire_polished_drill_engine",
            "mithril_fuel_tank",
            "perfectly_cut_fuel_tank",
            "gemstone_fuel_tank",
            "titanium_fuel_tank"
        ];
        private async Task<bool> IsRemovedDrillPart(Api.Client.Model.BidResult item, SaveAuction sell)
        {
            if (!partIds.Contains(sell.Tag.ToLower()))
                return false;
            logger.LogInformation($"Checking if {sell.Tag} is removed for {sell.Uuid}");
            if (sell.Tag.EndsWith("ENGINE"))
            {
                return await CheckPurchase(item, sell, "DrillPartEngine");
            }
            if (sell.Tag.EndsWith("FUEL_TANK"))
            {
                return await CheckPurchase(item, sell, "DrillPartFuelTank");
            }
            return await CheckPurchase(item, sell, "DrillPartUpgradeModule");

            async Task<bool> CheckPurchase(Api.Client.Model.BidResult item, SaveAuction sell, string filterName)
            {
                var purchases = await playerApi.ApiPlayerPlayerUuidBidsGetAsync(sell.AuctioneerId, 0, new Dictionary<string, string>() {
                    { "EndAfter", (item.End - TimeSpan.FromDays(14)).ToUnix().ToString() },
                    {filterName, sell.Tag.ToLower()} });
                return purchases.Any();
            }
        }

        private async Task<ApiSaveAuction> GetAuction(string uuid, SaveAuction sell, CancellationToken token)
        {
            if (uuid.Length >= 32 && Guid.TryParse(uuid, out _) || sell == null)
            {
                try
                {

                    var buyResp = await auctionsApi.ApiAuctionAuctionUuidGetWithHttpInfoAsync(uuid, 0, token).ConfigureAwait(false);
                    var buy = auctionJson.Read(buyResp.RawContent);
                    if (buy == null)
                        throw new Exception($"could not load buy {uuid} {buyResp.StatusCode} Content: {buyResp.RawContent}");
                    return buy;
                }
                catch (Exception)
                {
                    logger.LogError($"Could not load auction {uuid} {sell?.Tag} {sell?.UId} {sell?.Uuid}");
                    throw;
                }
            }
            logger.LogInformation($"Loading trade item for {uuid}");
            // this is a trade mock
            var itemTrade = await transactionApi.TransactionItemItemIdGetAsync(long.Parse(uuid), 0);
            if (itemTrade.Count <= 0)
                throw new Exception($"could not load trade {uuid}");
            var sellerUuid = Guid.Parse(sell.AuctioneerId);
            var relevantTradeEntry = GetRelevantTradeEntry(itemTrade, sellerUuid, sell.Start == default ? sell.End : sell.Start);
            (int itemCount, long tradeEstimate, var items) = await GetTradeValue(itemTrade, sellerUuid, sell.Start == default ? sell.End : sell.Start);
            (tradeEstimate, var tradeFlags) = await GetCostShare(relevantTradeEntry, items, tradeEstimate);
            var potentialItems = items.Where(i => i.ItemId > COIN_ID + 100).ToList();
            if (potentialItems.Count == 0)
                throw new NoTradeItemException($"No item in trade for {uuid}");
            var itemInfo = await itemsApi.ApiItemsIdGetAsync(long.Parse(uuid), 0);
            var auction = representationConverter.FromItemRepresent(itemInfo);
            auction.HighestBidAmount = tradeEstimate;
            auction.TradeFlags = tradeFlags;
            auction.End = relevantTradeEntry?.TimeStamp ?? sell.End;
            auction.Uuid = Guid.Empty.ToString("N");
            logger.LogInformation("Created virtual trade item for {playerId} {auction} from {item}",
                relevantTradeEntry?.PlayerUuid,
                JsonConvert.SerializeObject(auction),
                JsonConvert.SerializeObject(itemInfo));
            return auction;

        }


        public static string GetDisplayName(ApiSaveAuction buy, SaveAuction sell)
        {
            string name = sell.ItemName;
            if (name.Length < 10 || buy.ItemName.Length < 10)
            {
                return name;
            }
            if (sell.Tag.StartsWith("PET_") && sell.FlatenedNBT.Any(f => f.Key == "exp") && buy.FlatenedNBT.Any(f => f.Key == "exp") && sell.ItemName != buy.ItemName
                                    && ParseFloat(sell.FlatenedNBT.First(f => f.Key == "exp").Value) - ParseFloat(buy.FlatenedNBT.First(f => f.Key == "exp").Value) > 100_000)
            {
                // level changed 
                // get original level from string [Lvl 63] Bat
                var start = buy.ItemName.IndexOf(' ');
                var endIndex = buy.ItemName.IndexOf(']') - start;
                if (endIndex < 0)
                {
                    Console.Write($"Could not find level in {buy.ItemName}");
                    return name;
                }
                var level = ParseFloat(buy.ItemName.Substring(start, endIndex));
                var insertAt = name.IndexOf(' ') + 1;
                name = name.Insert(insertAt, $"{level}->");
            }

            return name;
        }

        private static float ParseFloat(string value)
        {
            return float.Parse(value, NumberStyles.Float | NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture);
        }

        internal long GetId(string uuid) => HashId(uuid);

        /// <summary>
        /// The lossy hash used for player and auction ids in events. Expects uuids in "N" format.
        /// </summary>
        internal static long HashId(string uuid)
        {
            if (uuid == null)
                return -1;
            if (uuid.Length < 16)
                return long.Parse(uuid);
            if (uuid.Length > 17)
                uuid = uuid.Substring(0, 17);
            var builder = new System.Text.StringBuilder(uuid);
            builder.Remove(12, 1);
            builder.Remove(16, uuid.Length - 17);
            var id = Convert.ToInt64(builder.ToString(), 16);
            if (id == 0)
                id = 1; // allow uId == 0 to be false if not calculated
            return id;
        }

        internal async Task AddTrades(IEnumerable<TradeModel> trades)
        {
            foreach (var trade in trades)
            {
                var auctions = await representationConverter.ConvertToDummyAuctions(trade);
                await IndexCassandra(auctions);
            }
        }


    }

    public class FlipSumaryEvent
    {
        public string SellUuid { get; set; }
        public string Flipper { get; set; }
        public int Profit { get; set; }
        public SaveAuction Sell { get; internal set; }
        public SaveAuction Buy { get; internal set; }
        public Flip Finder { get; internal set; }
    }
