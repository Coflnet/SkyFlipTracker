using Coflnet.Sky.SkyAuctionTracker.Models;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Core;
using Coflnet.Sky.Api.Client.Api;
using Coflnet.Sky.Api.Client.Model;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

public class PriceProvider : IPriceProvider
{
    private readonly IPlayerApi playerApi;
    private readonly IPricesApi pricesApi;
    private readonly ICraftsApi craftsApi;
    private readonly Dictionary<string, double> priceCache;
    private readonly IAuctionsApi auctionsApi;
    private readonly Core.SaveAuction auction;
    private readonly ILogger logger;

    public PriceProvider(IPlayerApi playerApi, IPricesApi pricesApi, Core.SaveAuction auction, IAuctionsApi auctionsApi,
        ICraftsApi craftsApi, Dictionary<string, double> prices, ILogger logger)
    {
        this.playerApi = playerApi;
        this.pricesApi = pricesApi;
        this.auction = auction;
        this.auctionsApi = auctionsApi;
        this.craftsApi = craftsApi;
        this.priceCache = prices;
        this.logger = logger;
    }


    public async Task<PastFlip.ProfitChange> CostOf(string item, string title, long amount = 1, Dictionary<string, string> filters = null)
    {
        if (amount == 0)
            return new(title, 0);
        if (item == "MOVE_JERRY")
            return new PastFlip.ProfitChange()
            {
                Label = title,
                Amount = -1
            };
        if (item == "SKYBLOCK_COIN")
            return new PastFlip.ProfitChange()
            {
                Label = title,
                Amount = -amount
            };
        if (priceCache.TryGetValue(item, out var price) && price > 0)
        {
            return new PastFlip.ProfitChange()
            {
                Label = title,
                Amount = -(long)(price * amount)
            };
        }
        List<BidResult> playerBidsResult = await GetPlayerBids(item, filters);
        foreach (var bidSample in playerBidsResult)
        {
            if (bidSample.HighestBid != bidSample.HighestOwnBid)
                continue;
            if (amount == 1)
                return new PastFlip.ProfitChange()
                {
                    Label = title,
                    ContextItemId = AuctionService.Instance.GetId(bidSample.AuctionId),
                    Amount = -bidSample.HighestOwnBid
                };
            var auctionDetails = await auctionsApi.ApiAuctionAuctionUuidGetAsync(bidSample.AuctionId);
            if (auctionDetails == null)
                continue;
            if (auctionDetails.Count == amount)
                return new PastFlip.ProfitChange()
                {
                    Label = title,
                    ContextItemId = AuctionService.Instance.GetId(bidSample.AuctionId),
                    Amount = -auctionDetails.HighestBidAmount
                };
        }
        filters?.Remove("EndAfter");
        filters?.Remove("tag");
        var median = await GetMarketPrice(item, filters);
        if (median == null || median == 500_000_000)
        {
            var craftCost = await GetCraftCost(craftsApi, item, logger);
            if (craftCost != null)
                return new(title, -(long)(craftCost.Value * amount));
        }
        if (median != null)
            return new(title, -median.Value * amount);

        logger.LogWarning("Price unavailable for {Item} for {Title}", item, title);
        return PastFlip.ProfitChange.Unavailable(title, item);
    }

    private async Task<long?> GetMarketPrice(string item, Dictionary<string, string> filters)
    {
        var price = await GetPrice(pricesApi, item, filters);
        if (price == null && filters != null)
            price = await GetPrice(pricesApi, item);
        if (price != null || !item.StartsWith("ENCHANTMENT_"))
            return price?.Median;

        var levelIndex = item.LastIndexOf('_') + 1;
        if (!int.TryParse(item.AsSpan(levelIndex), out var level) || level <= 1)
            return null;
        var levelOne = await GetPrice(pricesApi, item[..levelIndex] + "1");
        return levelOne?.Median * level;
    }

    internal static async Task<PriceSumary> GetPrice(IPricesApi api, string item, Dictionary<string, string> filters = null)
    {
        try
        {
            var price = await api.ApiItemPriceItemTagGetAsync(item, filters);
            return price?.Median > 0 ? price : null;
        }
        catch (Exception e) when (ProfitChangeService.IsItemNotFound(e))
        {
            return null;
        }
    }

    internal static async Task<double?> GetCraftCost(ICraftsApi craftsApi, string item, ILogger logger)
    {
        try
        {
            var crafts = await BulkFetchGate.Shared.Run(() => craftsApi.GetAllAsync());
            return crafts?.FirstOrDefault(c => c.ItemId == item && c.CraftCost > 0)?.CraftCost;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not load craft cost for {Item}", item);
            return null;
        }
    }

    private async Task<List<BidResult>> GetPlayerBids(string item, Dictionary<string, string> filters)
    {
        filters ??= new Dictionary<string, string>();
        filters["tag"] = item;
        filters["EndAfter"] = DateTimeOffset.UtcNow.AddDays(-14).ToUnixTimeSeconds().ToString();
        try
        {
            return await playerApi.ApiPlayerPlayerUuidBidsGetAsync(auction.AuctioneerId, 0, filters);
        }
        catch (System.Exception e)
        {
            Console.WriteLine($"getting bids from {auction.AuctioneerId} for {item}" + e);
            return new List<BidResult>();
        }
    }
}
