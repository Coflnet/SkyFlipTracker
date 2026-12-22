using Coflnet.Sky.SkyAuctionTracker.Models;
using Coflnet.Sky.Api.Client.Model;
using Coflnet.Sky.Api.Client.Api;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Items.Client.Api;
using System.Text.RegularExpressions;
using Coflnet.Sky.Core;
using System.Runtime.Serialization;
using Coflnet.Sky.Core.Services;
using System.Security.Cryptography;
using Newtonsoft.Json;

namespace Coflnet.Sky.SkyAuctionTracker.Services;


/// <summary>
/// Organizses any and every profit changes
/// </summary>
public class ProfitChangeService
{
    internal const int ExpPetMaxLevel = 25353230;
    internal const int ExpMaxLevelGoldenDragon = 210255385;
    private Coflnet.Sky.Api.Client.Api.IPricesApi pricesApi;
    private Crafts.Client.Api.IKatApi katApi;
    private ICraftsApi craftsApi;
    private IItemsApi itemApi;
    private readonly ILogger<ProfitChangeService> logger;
    private Core.PropertyMapper mapper = new();
    private Bazaar.Client.Api.IBazaarApi bazaarApi;
    private HypixelItemService hypixelItemService;
    private IPriceProviderFactory priceProviderFactory;
    private IAuctionsApi auctionsApi;
    // Item tier/category is static per tag; cache it process-wide (service is a singleton) to avoid a
    // network round-trip per unknown-tier auction - that lookup was a multi-second outlier in tracing.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Items.Client.Model.Item> itemMetadataCache = new();
    private string[] CrisonArmor = new string[] { "CRIMSON", "TERROR", "AURORA", "FERVOR", "HOLLOW" };
    private static readonly Dictionary<Core.Enchantment.EnchantmentType, long> NpcEnchantPrices = new()
    {
        { Core.Enchantment.EnchantmentType.divine_gift, 25_000_000 }
    };

    /// <summary>
    /// Keys containing itemTags that can be removed
    /// </summary>
    private readonly HashSet<string> ItemKeys = new()
        {
            "drill_part_engine",
            "drill_part_fuel_tank",
            "drill_part_upgrade_module",
            "hook.part",
            "sinker.part",
            "line.part"
        };

    private static readonly Dictionary<string, string> DrillPartAliases = new()
    {
        { "engine.id", "drill_part_engine" },
        { "fuel_tank.id", "drill_part_fuel_tank" },
        { "upgrade_module.id", "drill_part_upgrade_module" }
    };

    /// <summary>
    /// 
    /// </summary>
    /// <param name="pricesApi"></param>
    /// <param name="katApi"></param>
    /// <param name="craftsApi"></param>
    /// <param name="logger"></param>
    /// <param name="itemApi"></param>
    /// <param name="hypixelItemService"></param>
    /// <param name="bazaarApi"></param>
    /// <param name="priceProviderFactory"></param>
    public ProfitChangeService(
        Coflnet.Sky.Api.Client.Api.IPricesApi pricesApi,
        Crafts.Client.Api.IKatApi katApi,
        ICraftsApi craftsApi,
        ILogger<ProfitChangeService> logger,
        IItemsApi itemApi,
        HypixelItemService hypixelItemService,
        Bazaar.Client.Api.IBazaarApi bazaarApi,
        IPriceProviderFactory priceProviderFactory,
        IAuctionsApi auctionsApi)
    {
        this.pricesApi = pricesApi;
        this.katApi = katApi;
        this.craftsApi = craftsApi;
        this.logger = logger;
        this.itemApi = itemApi;
        this.hypixelItemService = hypixelItemService;
        this.bazaarApi = bazaarApi;
        this.priceProviderFactory = priceProviderFactory;
        this.auctionsApi = auctionsApi;
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="buy"></param>
    /// <param name="sell"></param>
    /// <returns></returns>
    public virtual async Task<List<PastFlip.ProfitChange>> GetChanges(Coflnet.Sky.Core.SaveAuction buy, Coflnet.Sky.Core.SaveAuction sell)
    {
        var list = new List<PastFlip.ProfitChange>();
        await foreach (var item in GetChangesAsync(buy, sell))
        {
            list.Add(item);
        }
        return list.GroupBy(l => l.Label).Select(g =>
        {
            var label = g.Key;
            if (g.Count() > 1)
            {
                label += $" (x{g.Count()})";
            }
            return new PastFlip.ProfitChange()
            {
                Label = label,
                Amount = g.Sum(l => l.Amount),
                PriceUnavailable = g.Any(l => l.PriceUnavailable)
            };
        }).ToList();
    }

    private async IAsyncEnumerable<PastFlip.ProfitChange> GetChangesAsync(Coflnet.Sky.Core.SaveAuction buy, Coflnet.Sky.Core.SaveAuction sell)
    {
        if (IsAuction(sell)) // no fees on trades
            yield return GetAhTax(sell.HighestBidAmount, sell.StartingBid, sell.End);
        var priceProvider = priceProviderFactory.Create(sell);
        if (IsNotcaluclateable(sell))
            yield break;
        if (buy.Tier == Core.Tier.UNKNOWN)
        {
            var itemMetadata = await GetItemMetadata(buy.Tag);
            buy.Tier = (Core.Tier)itemMetadata.Tier;
        }
        if (sell.Tier == Core.Tier.UNKNOWN)
        {
            var itemMetadata = await GetItemMetadata(sell.Tag);
            sell.Tier = (Core.Tier)itemMetadata.Tier - 1;
        }
        var tagOnPurchase = buy.Tag;
        if (tagOnPurchase != sell.Tag)
        {
            await foreach (var item in GetCraftCosts(buy, sell, priceProvider))
            {
                yield return item;
            }
        }

        if (buy.Tier == Core.Tier.UNKNOWN && IsPet(buy.Tag))
        {
            if (Enum.TryParse(buy.FlatenedNBT.Where(l => l.Key == "tier").FirstOrDefault().Value, out Core.Tier tier))
                buy.Tier = tier;
            logger.LogInformation($"upgraded rarity to {buy.Tier} of {buy.Uuid} due to pet tier");
        }
        var targetTier = sell.Tier;
        if (buy.FlatenedNBT.Any(f => f.Key == "heldItem" && f.Value == "PET_ITEM_TIER_BOOST")
         && !sell.FlatenedNBT.Any(f => f.Key == "heldItem" && f.Value == "PET_ITEM_TIER_BOOST"))
        {
            buy.Tier--;
        }

        var buyHeldItem = buy.FlatenedNBT.FirstOrDefault(f => f.Key == "heldItem").Value;
        var sellHeldItem = sell.FlatenedNBT.FirstOrDefault(f => f.Key == "heldItem").Value;

        if (IsPet(buy.Tag) && buyHeldItem != null && buyHeldItem != sellHeldItem)
        {
            var change = await GetPetItemRemovedValue(buy, sell, buyHeldItem, priceProvider);
            yield return change;
        }

        if ((int)buy.Tier < (int)sell.Tier)
            if (IsPet(sell.Tag))
            {
                await foreach (var item in GetPetRarityUpgrades(buy, sell, priceProvider))
                {
                    yield return item;
                }
            }
            else
            {
                var isrecombobulated = sell.FlatenedNBT.Where(l => l.Key == "rarity_upgrades").Any();
                var wasRecombobulated = buy.FlatenedNBT.Where(l => l.Key == "rarity_upgrades").Any();
                if (isrecombobulated && !wasRecombobulated)
                {
                    yield return await priceProvider.CostOf("RECOMBOBULATOR_3000", "Recombobulator");
                    targetTier--;
                }
                if (sell.Tag == "PULSE_RING")
                {
                    var currentCharge = sell.FlatenedNBT.FirstOrDefault(f => f.Key == "thunder_charge").Value ?? "0";
                    if (wasRecombobulated)
                        targetTier--;
                    var toibCount = (int.Parse(currentCharge) - buy.GetNbtValue("thunder_charge")) / 50_000;
                    if (toibCount > 0)
                        yield return await priceProvider.CostOf("THUNDER_IN_A_BOTTLE", $"{toibCount}x Thunder in a bottle", toibCount);
                    targetTier = buy.Tier; // handled conversion, don't log
                }
                if ((int)buy.Tier != (int)targetTier)
                    logger.LogWarning($"could not find rarity change source for {sell.Tag} {buy.Uuid} -> {sell.Uuid}");
            }
        var gemsOnPurchase = GetGems(buy);
        var gemsOnSell = GetGems(sell);
        List<string> gemsAdded = GemsMissingFromFirstInSecond(gemsOnPurchase, gemsOnSell);
        var gemsRemoved = GemsMissingFromFirstInSecond(gemsOnSell, gemsOnPurchase);
        foreach (var itemKey in gemsAdded)
        {
            var parts = itemKey.Split('_');
            yield return await priceProvider.CostOf(itemKey, $"{parts[0]} {parts[1]} gem added");
        }
        foreach (var itemKey in gemsRemoved)
        {
            var parts = itemKey.Split('_');
            var rarity = parts[0];
            var gemValue = await ValueOf(itemKey, $"{rarity} {parts[1]} gem removed");
            if (gemValue == null)
                continue;
            gemValue.Amount -= rarity switch
            {
                "PERFECT" => 500_000,
                "FLAWLESS" => 100_000,
                "FINE" => 10_000,
                "FLAWED" => 100,
                _ => 0
            };
            yield return gemValue;
        }

        var itemsOnPurchase = buy.FlatenedNBT.Where(f => ItemKeys.Contains(f.Key)).ToList();
        var itemsOnSell = sell.FlatenedNBT.Where(f => ItemKeys.Contains(f.Key)).ToList();
        var itemsAdded = itemsOnSell.Except(itemsOnPurchase).ToList();
        var itemsRemoved = itemsOnPurchase.Except(itemsOnSell).ToList();
        foreach (var item in itemsAdded)
        {
            yield return await priceProvider.CostOf(item.Value, $"{item.Value} {item.Key} added");
        }
        foreach (var item in itemsRemoved)
        {
            var removalValue = await ValueOf(item.Value, $"{item.Value} {item.Key} removed");
            if (removalValue == null)
                continue;
            if (item.Key == "hook.part" || item.Key == "sinker.part" || item.Key == "line.part")
            {
                removalValue.Amount -= 5000;
            }
            else if (item.Key.StartsWith("drill_part_"))
            {
                removalValue.Amount -= 9_999;
            }
            yield return removalValue;
        }
        const Core.Enchantment.EnchantmentType unknownEnchant = Core.Enchantment.EnchantmentType.unknown;
        var buyEnchants = buy.Enchantments ?? [];
        var sellEnchants = sell.Enchantments ?? [];
        var pricedEnchants = new List<(Core.Enchantment Enchant, PastFlip.ProfitChange Cost)>();
        var turboMaterials = new Dictionary<PastFlip.ProfitChange, (long Gourd, long EnchantedGourd)>();
        foreach (var enchant in sellEnchants.Where(e => e.Type != unknownEnchant && !buyEnchants.Any(b => b.Type == e.Type && b.Level == e.Level)))
            pricedEnchants.Add((enchant, await GetCostForEnchant(enchant, buy, sell, turboMaterials)));

        // A stored unknown can account for one sale enchantment of the same level.
        var unknownLevels = buyEnchants.Where(e => e.Type == unknownEnchant).Select(e => e.Level).ToList();
        foreach (var enchant in sellEnchants.Where(e => e.Type == unknownEnchant))
            unknownLevels.Remove(enchant.Level);
        foreach (var level in unknownLevels)
        {
            var match = pricedEnchants
                .Where(e => e.Enchant.Level == level && (e.Cost == null || e.Cost is { Amount: <= 0, PriceUnavailable: false })
                    && !buyEnchants.Any(b => b.Type == e.Enchant.Type))
                .OrderByDescending(e => e.Cost?.Amount ?? 0)
                .FirstOrDefault();
            pricedEnchants.Remove(match);
        }
        var paidGourd = false;
        var paidEnchantedGourd = false;
        foreach (var (_, cost) in pricedEnchants)
        {
            if (cost == null)
                continue;
            // Each Gourd upgrades all eligible crops on the tool at once.
            if (turboMaterials.TryGetValue(cost, out var turbo))
            {
                cost.Amount += (paidGourd ? turbo.Gourd : 0) + (paidEnchantedGourd ? turbo.EnchantedGourd : 0);
                paidGourd |= turbo.Gourd > 0;
                paidEnchantedGourd |= turbo.EnchantedGourd > 0;
            }
            yield return cost;
        }
        var reforgeName = sell.Reforge.ToString().ToLower().Replace("_", "");
        if (sell.Reforge == Core.ItemReferences.Reforge.warped_on_aote)
        {
            // special case for alias
            reforgeName = "aotestone";
        }
        if (buy.Reforge != sell.Reforge && buy.Reforge != ItemReferences.Reforge.Unknown)
        {
            var reforgeItem = mapper.GetReforgeCost(sell.Reforge, sell.Tier);
            if (reforgeItem.Item1 != string.Empty)
            {
                var itemCost = await priceProvider.CostOf(reforgeItem.Item1, $"Reforge {sell.Reforge} added");
                itemCost.Amount -= reforgeItem.Item2;
                yield return itemCost;
            }
        }
        foreach (var item in sell.FlatenedNBT.Where(s => !buy.FlatenedNBT.Any(b => b.Key == s.Key && b.Value == s.Value)))
        {
            if (ItemKeys.Contains(item.Key) || IsDuplicateDrillPartAlias(sell, item))
                continue; // already handled
            await foreach (var res in GetRemainingDifference(buy, sell, item, priceProvider))
            {
                yield return res;
            }
        }

        List<string> GetGems(Core.SaveAuction buy)
        {
            // determine gem differences 
            return buy.FlatenedNBT.Where(f => f.Value == "PERFECT" || f.Value == "FLAWLESS" || f.Value == "FINE").Select(f =>
                this.mapper.GetItemKeyForGem(f, buy.FlatenedNBT)
            ).ToList();
        }

        static List<string> GemsMissingFromFirstInSecond(List<string> gemsOnPurchase, List<string> gemsOnSell)
        {
            // remove each occurance only once from the list
            var newList = new List<string>(gemsOnSell);
            foreach (var gem in gemsOnPurchase)
            {
                newList.Remove(gem);
            }
            return newList;
        }
    }

    private static bool IsAuction(Core.SaveAuction sell)
    {
        return sell.Uuid != Guid.Empty.ToString("n");
    }

    private static bool IsDuplicateDrillPartAlias(Core.SaveAuction auction, KeyValuePair<string, string> item)
    {
        return DrillPartAliases.TryGetValue(item.Key, out var legacyKey)
            && auction.FlatenedNBT.TryGetValue(legacyKey, out var legacyValue)
            && string.Equals(legacyValue, item.Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether to apply temporary event fees (can be set to false for testing)
    /// </summary>
    public virtual bool ApplyTemporaryEventFees => true;
    private readonly static DateTime AuraStart = new DateTime(2025, 11, 22);
    // Fundraising was interrupted at launch. Use the first dated report of it working again.
    private static readonly DateTime AuraKatStart = new(2025, 11, 29, 17, 21, 59, DateTimeKind.Utc);
    private readonly static DateTime AuraEnd = new DateTime(2026, 1, 19, 19, 15, 0, DateTimeKind.Utc);

    public PastFlip.ProfitChange GetAhTax(long highestBid, long startingBid = 0, DateTime? timeOfSale = null)
    {
        var listCostFactor = 1f;
        if (startingBid == 0)
            startingBid = highestBid;
        if (startingBid > 10_000_000)
            listCostFactor = 2;
        if (startingBid >= 100_000_000)
            listCostFactor = 2.5f;
        timeOfSale ??= DateTime.UtcNow;
        if (ApplyTemporaryEventFees && timeOfSale > AuraStart && timeOfSale < AuraEnd && startingBid >= 1_000_000)
        {
            // aura extra fees
            listCostFactor += 1;
        }
        var ahTax = new PastFlip.ProfitChange()
        {
            Amount = (long)-(
                startingBid * listCostFactor / 100 // listing fee
                + (highestBid > 1_000_000 ? highestBid * 0.01 : 0) // claiming fee
                + 1200 // time fee
                ),
            Label = "ah tax"
        };
        return ahTax;
    }

    private async IAsyncEnumerable<PastFlip.ProfitChange> GetCraftCosts(Core.SaveAuction buy, Core.SaveAuction sell, IPriceProvider priceProvider)
    {

        string[] armorPieces = ["HELMET", "CHESTPLATE", "LEGGINGS", "BOOTS"];
        string[] tiers = ["HOT_", "BURNING_", "FIERY_", "INFERNAL_"];
        var tagOnPurchase = buy.Tag;
        if (tagOnPurchase.Contains("_WITHER_"))
        {
            // special case for wither items they are craftable into one another
            tagOnPurchase = tagOnPurchase.Substring(tagOnPurchase.IndexOf('_') + 1);
        }
        if (tagOnPurchase == "HYPERION" || tagOnPurchase == "ASTRAEA" || tagOnPurchase == "SCYLLA" || tagOnPurchase == "VALKYRIE")
        {
            tagOnPurchase = "NECRON_BLADE";
        }
        if (CrisonArmor.Contains(sell.Tag.Split('_').First()) && (float)buy.HighestBidAmount / sell.HighestBidAmount < 0.5)
        {
            // probably used a godroll to convert
            var attributes = sell.FlatenedNBT.Where(f => Constants.AttributeKeys.Contains(f.Key)).ToList();
            var filter = new Dictionary<string, string>();
            foreach (var item in attributes)
            {
                filter.Add(item.Key, $"1-{item.Value}");
            }
            yield return await priceProvider.CostOf(sell.Tag, $"{ItemReferences.RemoveReforgesAndLevel(sell.ItemName)} godroll", 1, filter);
            yield break;
        }
        string[] kuudraTiers = ["INFERNAL_", "FIERY_", "BURNING_", "HOT_", ""];
        string GetKuudraBase(string tag)
        {
            var prefixMatch = kuudraTiers.FirstOrDefault(t => tag.StartsWith(t));
            if (prefixMatch == null) return null;
            var b = tag.Substring(prefixMatch.Length);
            if (armorPieces.Any(p => b.EndsWith(p)) && CrisonArmor.Any(c => b.StartsWith(c))) return b;
            return null;
        }

        var buyBase = GetKuudraBase(tagOnPurchase);
        var sellBase = GetKuudraBase(sell.Tag);

        if (buyBase != null && sellBase != null)
        {
            if (buyBase != sellBase)
            {
                // Type changed (e.g., TERROR_CHESTPLATE → CRIMSON_CHESTPLATE) - kuudra transfer, since crafting service mocks prestige upgrade as craft we can depend on that
                yield return new PastFlip.ProfitChange("/kuudratransfer cost", -100_000);

                // Get clean base armor piece with "clean" filters, seemingly drops with at least one star
                var filters = new Dictionary<string, string>()
                {
                    {"Stars", "0-1" },
                    { "HasAttribute", "false" }
                };
                yield return await priceProvider.CostOf(sellBase, "Conversion Armor piece " + sellBase, 1, filters);

                var buyTierPrefix = kuudraTiers.First(t => tagOnPurchase.StartsWith(t));
                tagOnPurchase = buyTierPrefix + sellBase;
            }
            if (tagOnPurchase == sell.Tag) yield break;
        }
        var allCrafts = await BulkFetchGate.Shared.Run(() => craftsApi.GetAllAsync());
        var craft = allCrafts.Where(c => c.ItemId == sell.Tag).FirstOrDefault();
        if (craft == null)
        {
            logger.LogWarning($"could not find craft for {sell.Tag} {buy.Uuid} -> {sell.Uuid}");
            yield break;
        }
        var allIngredients = craft.Ingredients.ToList();
        AddCraftPathIngredients(tagOnPurchase, allCrafts, allIngredients);

        // Kuudra prestige: the recipe includes star costs for the buy tag; subtract them
        // since prestige strips all stars and those costs were already on the buy item.
        // Applies to transfers too, stars carry over to the new type before the prestige strips them
        // (tagOnPurchase was rewritten to the sell type above).
        if (buyBase != null && sellBase != null
            && buy.FlatenedNBT.TryGetValue("upgrade_level", out var buyUpgradeLevelStr))
        {
            var buyStarLevel = int.Parse(buyUpgradeLevelStr);
            if (buyStarLevel > 0)
            {
                var starCosts = await hypixelItemService.GetStarCost(tagOnPurchase, 0, buyStarLevel);
                var essenceGroups = starCosts.Where(c => c.Type == "ESSENCE").GroupBy(c => $"ESSENCE_{c.EssenceType}").ToList();
                var itemGroups = starCosts.Where(c => c.Type == "ITEM").GroupBy(c => c.ItemId).ToList();

                // Only subtract if the recipe actually includes star costs (has enough of each ingredient)
                bool recipeIncludesStarCosts = essenceGroups.All(eg =>
                {
                    var ingredient = allIngredients.FirstOrDefault(i => i.ItemId == eg.Key);
                    return ingredient != null && ingredient.Count >= eg.Sum(c => c.Amount);
                });
                if (recipeIncludesStarCosts)
                {
                    foreach (var essence in essenceGroups)
                    {
                        var ingredient = allIngredients.FirstOrDefault(i => i.ItemId == essence.Key);
                        if (ingredient != null)
                            ingredient.Count -= essence.Sum(c => c.Amount);
                    }
                    foreach (var itemCost in itemGroups)
                    {
                        var ingredient = allIngredients.FirstOrDefault(i => i.ItemId == itemCost.Key);
                        if (ingredient != null)
                            ingredient.Count -= itemCost.Sum(c => c.Amount);
                    }
                }
                // Reset so GetRemainingDifference uses base 0 for any stars on the sell
                buy.FlatenedNBT["upgrade_level"] = "0";
            }
        }

        foreach (var item in allIngredients)
        {
            var count = item.Count;
            if (item.ItemId == tagOnPurchase)
                count--;
            if (item.ItemId == "SKYBLOCK_COIN")
            {
                yield return new PastFlip.ProfitChange("Coins", -(long)item.Cost);
                continue;
            }
            if (count <= 0)
                continue;
            if (item.ItemId == "SKYBLOCK_CHOCOLATE")
            {
                var chocolateStickCost = await priceProvider.CostOf("NIBBLE_CHOCOLATE_STICK", "Chocolate stick");
                yield return chocolateStickCost.PriceUnavailable ? chocolateStickCost
                    : new PastFlip.ProfitChange($"{count} Chocolate", chocolateStickCost.Amount * count / 250_000_000);
                continue;
            }
            var title = $"crafting material {item.ItemId}" + (count > 1 ? $" x{count}" : "");
            PastFlip.ProfitChange change;
            try
            {
                change = await priceProvider.CostOf(item.ItemId, title, count);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not find craft cost for {Item}", item.ItemId);
                change = PastFlip.ProfitChange.Unavailable(title, item.ItemId);
            }
            if (change.Amount != 0 || change.PriceUnavailable)
                yield return change;
        }
        var itemMetadata = await GetItemMetadata(sell.Tag);
        if ((int)buy.Tier < (int)sell.Tier)
        {
            if ((int)sell.Tier + 1 == (int)itemMetadata.Tier.Value)
            {
                // the rarity upgraded due to craft
                buy.Tier++;
                logger.LogInformation($"upgraded rarity of {buy.Uuid} due to craft");
            }
        }
    }

    internal static bool IsItemNotFound(System.Exception e)
    {
        for (var current = e; current != null; current = current.InnerException)
            if (current.Message.Contains("item_not_found"))
                return true;
        return false;
    }

    private async IAsyncEnumerable<PastFlip.ProfitChange> GetRemainingDifference(Core.SaveAuction buy, Core.SaveAuction sell, KeyValuePair<string, string> item, IPriceProvider priceProvider)
    {
        if (item.Key == "rarity_upgrades")
            yield break;
        var valueOnBuy = buy.FlatenedNBT.Where(f => f.Key == item.Key).FirstOrDefault();
        if (item.Key == "unlocked_slots")
        {
            var slotCost = await hypixelItemService.GetSlotCost(
                sell.Tag,
                buy.FlatenedNBT.Where(f => f.Key == "unlocked_slots").SelectMany(f => f.Value.Split(',')).ToList(),
                item.Value.Split(',').ToList());
            foreach (var cost in slotCost)
            {
                if (cost.Coins != 0)
                    yield return new PastFlip.ProfitChange()
                    {
                        Label = "Slot unlock cost",
                        Amount = -cost.Coins
                    };
                else if (cost.Type == "ITEM")
                    yield return await priceProvider.CostOf(cost.ItemId, $"Slot unlock item {cost.ItemId}x{cost.Amount}", cost.Amount ?? 1);
            }
        }
        if (item.Key == "runic_kills")
        {
            var kills = int.Parse(item.Value);
            var previousKills = int.Parse(valueOnBuy.Value ?? "0");
            var difference = Math.Min(kills - previousKills, 1000);
            if (difference > 0)
            {
                yield return new()
                {
                    Amount = -difference * 1000,
                    Label = $"{difference} Runic mob kills"
                };
            }
        }
        if (item.Key.StartsWith("MASTER_CRYPT_TANK_ZOMBIE"))
        {
            var count = int.Parse(item.Value);
            var previousCount = int.Parse(valueOnBuy.Value ?? "0");
            var difference = Math.Min(count - previousCount, 10);
            if (difference > 0)
            {
                yield return new()
                {
                    Amount = -difference * 100_000,
                    Label = $"{difference} Crypt Tank Zombie captured"
                };
            }
        }
        if (item.Key == "upgrade_level")
        {
            var baseLevel = int.Parse(valueOnBuy.Value ?? buy.FlatenedNBT.GetValueOrDefault("dungeon_item_level") ?? "0");
            var upgradeCost = await hypixelItemService.GetStarCost(sell.Tag, baseLevel, int.Parse(item.Value));
            var essenceGruped = upgradeCost.Where(u => u.Type == "ESSENCE").GroupBy(u => "" + u.EssenceType);
            foreach (var essence in essenceGruped)
            {
                var type = essence.Key;
                var amount = essence.Sum(e => e.Amount);
                yield return await priceProvider.CostOf($"ESSENCE_{type}", $"{type} essence x{amount} to add {essence.Count()} stars", amount);
            }
            foreach (var cost in upgradeCost)
            {
                if (cost.Type == "ITEM")
                    yield return await priceProvider.CostOf(cost.ItemId, $"{cost.ItemId}x{cost.Amount} for star", cost.Amount);
            }
            if (!hypixelItemService.IsDungeonItemSync(sell.Tag))
                yield break;
        }
        if (item.Key == "exp")
        {
            var endLevel = "100";
            var maxExpForPet = ExpPetMaxLevel;
            if (sell.Tag == "PET_GOLDEN_DRAGON")
            {
                endLevel = "200";
                maxExpForPet = ExpMaxLevelGoldenDragon;
            }
            var level1Cost = await pricesApi.ApiItemPriceItemTagGetAsync(sell.Tag, new() { { "PetLevel", "1" }, { "Rarity", "LEGENDARY" } });
            var level100Cost = await pricesApi.ApiItemPriceItemTagGetAsync(sell.Tag,
                    new() { { "PetLevel", endLevel }, { "Rarity", "LEGENDARY" }, { "PetItem", "NOT_TIER_BOOST" } }) ?? new();
            var perExpCost = (float)((level100Cost?.Median ?? 10) - (level1Cost?.Median ?? 0)) / maxExpForPet;
            var currentExp = ParseFloat(item.Value);
            float addedExp = Math.Min(currentExp, maxExpForPet) - ParseFloat(valueOnBuy.Value ?? "0");
            if (sell.Tag.EndsWith("_WISP"))
            {
                // can get exp with hypergolic gabagool
                var gabagoolCost = await pricesApi.ApiItemPriceItemTagGetAsync("HYPERGOLIC_GABAGOOL");
                perExpCost = Math.Min(perExpCost, gabagoolCost.Median / 3276800);
                if (buy.Tier < Core.Tier.RARE && sell.Tier >= Core.Tier.RARE)
                    addedExp += 2055220; // exp to get uncommon to lvl 80 and upgrade
                if (buy.Tier < Core.Tier.EPIC && sell.Tier >= Core.Tier.EPIC)
                    addedExp += 2957665; // exp to get rare to lvl 80 and upgrade
                if (buy.Tier < Core.Tier.LEGENDARY && sell.Tier >= Core.Tier.LEGENDARY)
                    addedExp += 4234500; // exp to get epic to lvl 80 and upgrade
            }
            if (addedExp > 0)
                yield return new PastFlip.ProfitChange()
                {
                    Label = $"Exp cost for {addedExp} exp",
                    Amount = -(long)(perExpCost * addedExp)
                };
        }
        if (Constants.AttributeKeys.Contains(item.Key))
        {
            var baseLevel = ParseFloat(valueOnBuy.Value ?? "0");
            if (baseLevel == 0) // wheel of fate applied
            {
                var previousAttributes = buy.FlatenedNBT.Where(f => Constants.AttributeKeys.Contains(f.Key)).ToList();
                if (previousAttributes.Count == 0)
                    yield break;
                var currentAttri = sell.FlatenedNBT.Where(f => Constants.AttributeKeys.Contains(f.Key)).ToList();
                if (currentAttri.First().Key == item.Key)
                {
                    // add only for first attribute
                    yield return await priceProvider.CostOf("WHEEL_OF_FATE", "Wheel of fate cost");
                }
                var val = previousAttributes.Select(f => (f, ParseFloat(f.Value), diff: Math.Abs(ParseFloat(f.Value) - ParseFloat(item.Value))))
                        .OrderBy(f => f.diff).First();
                Console.WriteLine($"base level {val} for {baseLevel}");
                if (val.diff == 0)
                    yield break;
                baseLevel = ParseFloat(val.f.Value);
            }
            var sellLevel = ParseFloat(item.Value);
            var difference = sellLevel - baseLevel;
            var basedOnLvl2 = 2;
            var attributeShardCost = await pricesApi.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { item.Key, basedOnLvl2.ToString() } });
            var costOfLvl2 = await pricesApi.ApiItemPriceItemTagGetAsync(sell.Tag, new() { { item.Key, basedOnLvl2.ToString() } });
            var level2Cost = costOfLvl2?.Median ?? attributeShardCost?.Median ?? 2_000_000;
            if (level2Cost == 0)
                level2Cost = 2_000_000;
            if (buy.Tag != sell.Tag)
            {
                // check for other tag
                var costOfLvl2Other = await pricesApi.ApiItemPriceItemTagGetAsync(buy.Tag, new() { { item.Key, basedOnLvl2.ToString() } });
                if (costOfLvl2Other?.Median > 0)
                    level2Cost = costOfLvl2Other.Median;
            }
            var target = Math.Min(((attributeShardCost?.Median ?? 0) == 0) ? 2_000_000 : attributeShardCost.Median, level2Cost);
            if (target == 0)
            {
                logger.LogInformation($"could not find attribute cost for {item.Key} lvl {basedOnLvl2} on {sell.Tag}");
                yield break;
            }
            var sellValue = Math.Pow(2, sellLevel - basedOnLvl2) * target;
            var buyValue = Math.Pow(2, baseLevel - basedOnLvl2) * target;
            if (sellLevel > 5)
            {
                // check for higher level
                var costOfLvl5 = await pricesApi.ApiItemPriceItemTagGetAsync(sell.Tag, new() { { item.Key, "5" } });
                var needed = Math.Pow(2, sellLevel - 5);
                if (costOfLvl5?.Median > 0)
                    sellValue = Math.Min(needed * (costOfLvl5?.Median ?? int.MaxValue), sellValue);
                var costOfLvl5Other = await pricesApi.ApiItemPriceItemTagGetAsync(buy.Tag, new() { { item.Key, "5" } });
                if (baseLevel < 5 && costOfLvl5Other?.Median > 0)
                {
                    buyValue = Math.Min(buyValue, costOfLvl5Other.Median / 2);
                }
                if (buyValue > sellValue)
                {
                    // check for buyprice based on level 5 as well
                    var buyNeeded = Math.Pow(2, baseLevel - 5);
                    if (costOfLvl5Other?.Median > 0)
                        buyValue = Math.Min(buyNeeded * costOfLvl5Other.Median, sellValue);
                }
            }

            yield return new PastFlip.ProfitChange()
            {
                Label = $"Cost for {item.Key} lvl {item.Value}",
                Amount = -(long)(sellValue - buyValue)
            };

        }
        if (item.Key == "additional_coins")
        {
            var coins = ParseFloat(item.Value);
            var previous = ParseFloat(valueOnBuy.Value ?? "0");
            var sum = -(long)(coins - previous);
            if (sum != 0)
            {
                yield return new PastFlip.ProfitChange()
                {
                    Label = "Additional coins",
                    Amount = sum
                };
                yield return await priceProvider.CostOf("STOCK_OF_STONKS", "Stock of Stonks", 3);
            }
        }
        // missing nbt
        if (!mapper.TryGetIngredients(sell.Tag, item.Key, item.Value, valueOnBuy.Value, out var items))
            yield break;
        if (item.Key == "upgrade_level")
            yield break; // already handled

        foreach (var ingredient in items.GroupBy(i => i).Select(g => (g.Key, count: g.Count())))
        {
            if (item.Value == "PET_ITEM_TIER_BOOST")
                continue; // already handled
            if (item.Key.StartsWith("RUNE_"))
            {
                if (item.Key != ingredient.Key)
                    continue; // rune mapping returns exact, generic and unique variants

                // Combined runes consume tier-one ingredients. Non-combinable runes have a
                // single ingredient and must retain the tier at which they are applied.
                var ingredientTier = ingredient.count == 1 ? item.Value : "1";
                var label = ingredient.count == 1
                    ? $"Used {ingredient.Key} to upgraded {item.Key} to {item.Value}"
                    : $"Used {ingredient.count}x {ingredient.Key} to upgraded {item.Key} to {item.Value}";
                yield return await priceProvider.CostOf(
                    ingredient.Key,
                    label,
                    ingredient.count,
                    new() { { item.Key, ingredientTier } });
                continue;
            }
            if (item.Key == "ability_scroll")
            {
                yield return await priceProvider.CostOf(ingredient.Key, $"Applied {ingredient.Key}");
                continue;
            }
            if (item.Key == "skin" && IsPet(sell.Tag))
            {
                yield return await priceProvider.CostOf($"PET_SKIN_" + ingredient.Key, $"Applied {ingredient.Key}");
                continue;
            }
            if (ingredient.count == 1)
                yield return await priceProvider.CostOf(ingredient.Key, $"Used {ingredient.Key} to upgraded {item.Key} to {item.Value}", ingredient.count);
            else
                yield return await priceProvider.CostOf(ingredient.Key, $"Used {ingredient.count}x {ingredient.Key} to upgraded {item.Key} to {item.Value}", ingredient.count);
        }
    }

    /// <summary>
    /// Tags starting with PET_ that are not pets (skins, pet items, cake, satchel) and have no kat upgrades
    /// </summary>
    internal static bool IsPet(string tag)
    {
        if (tag == null || !tag.StartsWith("PET_"))
            return false;
        return !(tag.StartsWith("PET_SKIN_") || tag.StartsWith("PET_ITEM_") || tag == "PET_ITEM" || tag == "PET_CAKE" || tag == "PET_SATCHEL");
    }

    // Last pre-0.28 SkyCrafts/Data/KatUpgrade.json (4fc360c). Never overwrite with live observations.
    private static readonly Lazy<List<Crafts.Client.Model.KatUpgradeCost>> BeforePetRework = new(() =>
    {
        using var reader = new System.IO.StreamReader(typeof(ProfitChangeService).Assembly.GetManifestResourceStream("Kat-0.27.json"));
        return JsonConvert.DeserializeObject<List<Crafts.Client.Model.KatUpgradeCost>>(reader.ReadToEnd());
    });

    private async IAsyncEnumerable<PastFlip.ProfitChange> GetPetRarityUpgrades(Core.SaveAuction buy, Core.SaveAuction sell, IPriceProvider priceProvider)
    {
        var sellTier = sell.Tier;
        if (sell.FlatenedNBT.Where(l => l.Key == "heldItem" && l.Value == "PET_ITEM_TIER_BOOST").Any())
        {
            yield return await priceProvider.CostOf("PET_ITEM_TIER_BOOST", "tier Boost cost");
            if (buy.Tier >= sell.Tier - 1 || buy.Tier == Core.Tier.LEGENDARY)
                yield break;
            sellTier--;
        }
        List<Crafts.Client.Model.KatUpgradeResult> allCosts = [];
        List<Crafts.Client.Model.KatUpgradeCost> rawCosts = null;
        // A sale before 0.28 cannot have used the new recipes. The actual upgrade timestamp isn't recorded.
        if (sell.End != default && sell.End < new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc))
            rawCosts = BeforePetRework.Value;
        else
            allCosts = await BulkFetchGate.Shared.Run(() => katApi.GetAllKatAsync(0, default))
                ?? throw new System.Net.Http.HttpRequestException("could not get kat costs from crafts api");
        // The pet is levelled anyway (exp cost is counted separately), so use the higher level for the Kat discount.
        var level = Math.Max(ParsePetLevel(buy.ItemName), ParsePetLevel(sell.ItemName));
        for (int i = (int)buy.Tier; i < (int)sellTier; i++)
        {
            var target = i >= (int)Core.Tier.LEGENDARY ? sellTier : (Core.Tier)i + 1;
            // Live offers can omit a step when either rarity has no auctions.
            var cost = allCosts.FirstOrDefault(c => c.CoreData.ItemTag == sell.Tag
                && (int)c.CoreData.BaseRarity == i && (int)c.TargetRarity == (int)target);
            var tierName = target.ToString();
            var materialTitle = $"Kat materials for {tierName}";
            int baseCost;
            var useRecipe = cost == null || cost.MaterialCost >= 1_000_000 || level > 2;
            if (useRecipe)
            {
                var rarityInt = i;
                if (i > (int)Core.Tier.LEGENDARY)
                    break;
                Console.WriteLine($"kat upgrade cost {(Core.Tier)rarityInt}({rarityInt}) {cost?.TargetRarity} {sell.Tier}");
                if (i == 5 && sell.Tag == "PET_JERRY")
                {
                    yield return await priceProvider.CostOf("PET_ITEM_TOY_JERRY", "Jerry 3d glasses");
                    break;
                }
                // special pet upgrades 
                if (sell.Tag.EndsWith("_WISP"))
                {
                    var allCrafts = await BulkFetchGate.Shared.Run(() => craftsApi.GetAllAsync());
                    Console.WriteLine($"wisp upgrade stone for {i}({(Core.Tier)rarityInt}) {sell.Tag}");
                    var kind = (Core.Tier)i switch
                    {
                        Core.Tier.UNCOMMON => "FROST",
                        Core.Tier.RARE => "GLACIAL",
                        Core.Tier.EPIC => "SUBZERO",
                        _ => null
                    };
                    if (kind == null)
                    {
                        logger.LogWarning("could not find wisp upgrade stone for tier {tier}({tierName}) and tag {tag}, skipping cost", i, (Core.Tier)rarityInt, sell.Tag);
                        continue;
                    }
                    // craft cost is used because subZero can't be/isn't traded
                    var craft = allCrafts.Where(c => c.ItemId == $"UPGRADE_STONE_{kind}").FirstOrDefault();
                    if (craft == null)
                    {
                        logger.LogWarning("could not find craft for wisp UPGRADE_STONE_{kind} on tag {tag}, skipping cost", kind, sell.Tag);
                        continue;
                    }
                    yield return new PastFlip.ProfitChange()
                    {
                        Label = $"Wisp upgrade stone for {kind}",
                        Amount = (long)-craft.CraftCost
                    };
                    continue;
                }
                rawCosts ??= await BulkFetchGate.Shared.Run(() => katApi.GetUpgradeDataAsync());
                var raw = rawCosts.FirstOrDefault(c => (int)c.BaseRarity == i
                    && string.Equals(sell.Tag, "PET_" + c.Name.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase));
                if (raw == null)
                {
                    // missing price data must not fail the whole flip, treat the upgrade cost as unknown
                    logger.LogWarning("could not find kat cost for tier {tier}({tierName}) and tag {tag} {buy} -> {sell}, skipping cost", i, (Core.Tier)rarityInt, sell.Tag, buy.Uuid, sell.Uuid);
                    continue;
                }
                baseCost = raw.Cost;
                foreach (var (tag, count) in new[] { (raw.Material, raw.Amount), (raw.Material2, raw.Amount2),
                    (raw.Material3, raw.Amount3), (raw.Material4, raw.Amount4) })
                    if (tag != null && count > 0)
                        yield return await priceProvider.CostOf(tag, materialTitle, count);
            }
            else
                baseCost = cost.CoreData.Cost;
            var upgradeCost = baseCost * (1.0 - 0.003 * level);
            // The upgrade time is unavailable, so use the recorded sale time on recalculation.
            if (sell.End >= AuraKatStart && sell.End < AuraEnd)
                upgradeCost *= 1.5;
            if (upgradeCost > 2_000_000)
                Console.WriteLine($"kat upgrade cost for {tierName} {sell.Tag} {sell.Uuid} is {upgradeCost} at level {level} {JsonConvert.SerializeObject(cost?.CoreData)}");
            yield return new($"Kat cost for {tierName}", (long)-upgradeCost);
            if (!useRecipe && cost.MaterialCost > 0)
                yield return new(materialTitle, (long)-cost.MaterialCost);
            if (i == (int)Core.Tier.LEGENDARY)
                break;
        }

    }

    private int ParsePetLevel(string itemName)
    {
        try
        {
            return string.IsNullOrEmpty(itemName) ? 1 : int.Parse(Regex.Replace(itemName.Split(' ')[1], @"[^\d]", ""));
        }
        catch (Exception)
        {
            logger.LogWarning($"could not parse level from {itemName}");
            return 1;
        }
    }

    private float ParseFloat(string value)
    {
        return float.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private readonly object bazaarLock = new();
    private DateTime bazaarFetched;
    private Task<List<Bazaar.Client.Model.ItemPrice>> bazaarPrices;
    internal static readonly TimeSpan BazaarCacheTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// All bazaar prices, shared for <see cref="BazaarCacheTime"/>. Every new enchant of every sell used to download the full list again.
    /// The list is only read, callers copy what they change. A failed fetch is not kept.
    /// </summary>
    internal Task<List<Bazaar.Client.Model.ItemPrice>> GetBazaarPrices()
    {
        Task<List<Bazaar.Client.Model.ItemPrice>> current;
        lock (bazaarLock)
        {
            if (bazaarPrices == null || bazaarPrices.IsFaulted || bazaarPrices.IsCanceled || DateTime.UtcNow - bazaarFetched > BazaarCacheTime)
            {
                bazaarFetched = DateTime.UtcNow;
                bazaarPrices = BulkFetchGate.Shared.Run(() => bazaarApi.GetAllPricesAsync());
            }
            current = bazaarPrices;
        }
        return current;
    }

    private async Task<PastFlip.ProfitChange> GetCostForEnchant(Core.Enchantment item, Core.SaveAuction buy, Core.SaveAuction sell,
        Dictionary<PastFlip.ProfitChange, (long Gourd, long EnchantedGourd)> turboMaterials)
    {
        if (item.Type == Core.Enchantment.EnchantmentType.telekinesis)
            return null; // not a book anymore
        if (sell.Tag == "PROMISING_SPADE" && item.Type == Core.Enchantment.EnchantmentType.efficiency)
        {
            var difference = buy.GetNbtValue("blocksBroken") - Math.Min(sell.GetNbtValue("blocksBroken"), 20_000);
            return new PastFlip.ProfitChange()
            {
                Label = $"Mined {difference} blocks",
                Amount = difference
            };
        }
        PastFlip.ProfitChange found = null;
        try
        {
            var allBazaar = await GetBazaarPrices();
            var itemValues = allBazaar.GroupBy(a => a.ProductId).ToDictionary(b => b.Key, b => b.Max(x => x.SellPrice));
            if (NpcEnchantPrices.TryGetValue(item.Type, out var npcPrice))
            {
                var prefix = $"ENCHANTMENT_{item.Type.ToString().ToUpper()}";
                for (var level = 1; level <= item.Level; level++)
                    itemValues[$"{prefix}_{level}"] = npcPrice * Math.Pow(2, level - 1);
            }
            var enchantAtBuy = buy.Enchantments?.FirstOrDefault(e => e.Type == item.Type);
            var startLevel = enchantAtBuy?.Level ?? 0;
            var upgradeItem = PropertyMapper.EnchantUpgradeItem(item);
            if (upgradeItem != null && startLevel < item.Level)
            {
                var upgradeAvailableAtSale = upgradeItem switch
                {
                    "POINTY_EYE" => sell.End >= new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc), // 0.28
                    "ENDSTONE_IDOL" => sell.End >= new DateTime(2025, 8, 5, 0, 0, 0, DateTimeKind.Utc), // 0.23.3
                    "TURBO_GOURD" or "ENCHANTED_TURBO_GOURD" => sell.End >= new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc), // 0.24.4
                    _ => true
                };
                var label = $"Enchant {item.Type} {item.Level}";
                var prefix = $"ENCHANTMENT_{item.Type.ToString().ToUpperInvariant()}_";
                if (upgradeAvailableAtSale)
                {
                    var materialPrice = itemValues.GetValueOrDefault(upgradeItem);
                    var isSilex = upgradeItem == "SIL_EX";
                    var materialCount = isSilex ? item.Level - Math.Max(startLevel, Constants.MaxEnchantmentTableLevel[item.Type]) : 1;
                    var needsFirstGourd = upgradeItem == "ENCHANTED_TURBO_GOURD" && startLevel < item.Level - 1;
                    var firstGourdPrice = needsFirstGourd ? itemValues.GetValueOrDefault("TURBO_GOURD") : 0;
                    var baseLevel = item.Level - (needsFirstGourd ? 2 : 1);
                    var needsBook = !isSilex && startLevel < baseLevel;
                    var bookPrice = needsBook ? itemValues.GetValueOrDefault(prefix + baseLevel) : 0;
                    if (IsQuote(materialPrice) && (!needsFirstGourd || IsQuote(firstGourdPrice)) && (!needsBook || IsQuote(bookPrice)))
                    {
                        var upgradeLabel = enchantAtBuy == null ? label : $"Enchant {item.Type} from {startLevel} to {item.Level}";
                        var cost = new PastFlip.ProfitChange(upgradeLabel, -(long)(materialPrice * materialCount) - (long)firstGourdPrice - (long)bookPrice);
                        if (upgradeItem == "TURBO_GOURD")
                            turboMaterials[cost] = ((long)materialPrice, 0);
                        else if (upgradeItem == "ENCHANTED_TURBO_GOURD")
                            turboMaterials[cost] = ((long)firstGourdPrice, (long)materialPrice);
                        return cost;
                    }
                }

                // A quoted finished book is another acquisition path. An incomplete recipe is not a quote.
                var finishedBook = itemValues.GetValueOrDefault(prefix + item.Level);
                if (IsQuote(finishedBook))
                    return new(label, -finishedBook);
                return PastFlip.ProfitChange.Unavailable(label, sell.Tag);
            }
            var sellValue = GetCostForEnchant(item, sell, itemValues, item); //mapper.EnchantValue(item, sell.FlatenedNBT, itemValues);
            var buyValue = 0L;
            if (enchantAtBuy != default && (enchantAtBuy.Level != item.Level - 1 //&& item.Level < 7
                || Constants.EnchantToAttribute.ContainsKey(item.Type)))
            {
                buyValue = mapper.EnchantValue(enchantAtBuy, buy.FlatenedNBT, itemValues, sell.Tag);
                found = new PastFlip.ProfitChange()
                {
                    Label = $"Enchant {item.Type} from {enchantAtBuy.Level} to {item.Level}",
                    Amount = buyValue - sellValue
                };
            }
            else if (enchantAtBuy != default && enchantAtBuy.Level == item.Level - 1 && IsProbablyCombinable(item))
            {
                // only requires another book of the same level
                var enchantDummy = new Core.Enchantment()
                {
                    Type = item.Type,
                    Level = (byte)(item.Level - 1)
                };
                long change = GetCostForEnchant(item, buy, itemValues, enchantDummy);
                if (change == -1)
                    return null; // no price available, ignore
                return new PastFlip.ProfitChange()
                {
                    Label = $"Enchant {item.Type} {item.Level} upgraded",
                    Amount = -change
                };
            }
            else
            {
                if (sellValue == -1)
                    return null; // enchant not on bazaar, ignore
                return new PastFlip.ProfitChange()
                {
                    Label = $"Enchant {item.Type} {item.Level}",
                    Amount = -sellValue
                };
            }
        }
        catch (System.Exception e)
        {
            logger.LogError(e, $"could not find enchant cost for {item.Type}");
        }

        return found;

        static bool IsQuote(double price) => price is > 0 and < 500_000_000;

        static bool IsProbablyCombinable(Core.Enchantment item)
        {
            return item.Level < 6 && (!Constants.VeryValuableEnchant.TryGetValue(item.Type, out var value)
                || value < item.Level || item.Type.ToString().Contains("ultimate"));
        }
    }

    private long GetCostForEnchant(Core.Enchantment item, Core.SaveAuction buy, Dictionary<string, double> itemValues, Core.Enchantment enchantDummy)
    {
        var lvl1Dummy = new Core.Enchantment()
        {
            Type = item.Type,
            Level = 1
        };
        var lvl1Worth = mapper.EnchantValue(lvl1Dummy, buy.FlatenedNBT, itemValues, buy.Tag);
        var change = mapper.EnchantValue(enchantDummy, buy.FlatenedNBT, itemValues, buy.Tag);
        if (change == -1)
            return -1; // no price available, ignore
        if (Constants.EnchantToAttribute.ContainsKey(item.Type))
            return change;
        var scaled = lvl1Worth * Math.Pow(2, enchantDummy.Level - 1);
        return Math.Max(change, (long)(scaled * 0.95));
    }

    private static Crafts.Client.Model.ProfitableCraft AddCraftPathIngredients(string tagOnPurchase, List<Crafts.Client.Model.ProfitableCraft> allCrafts, List<Crafts.Client.Model.Ingredient> allIngredients, int depth = 0)
    {
        if (allIngredients.Where(i => i.ItemId == tagOnPurchase).Any())
            return null;
        if (depth > 10)
            return null;
        // search deeper
        foreach (var item in allIngredients.ToList())
        {
            var subCraft = allCrafts.Where(c => c.ItemId == item.ItemId).FirstOrDefault();
            if (subCraft == null)
                continue;
            if (subCraft.Ingredients.Where(i => i.ItemId == tagOnPurchase).Any())
            {
                var toAdd = subCraft.Ingredients.Where(i => i.ItemId != subCraft.ItemId);
                allIngredients.AddRange(toAdd);
                RemoveItem(allIngredients, item);
                return subCraft;
            }
            var foundSubCraft = AddCraftPathIngredients(tagOnPurchase, allCrafts, subCraft.Ingredients, depth + 1);
            if (foundSubCraft != null)
            {
                allIngredients.AddRange(subCraft.Ingredients.Where(i => i.ItemId != subCraft.ItemId));
                RemoveItem(allIngredients, item);
                var subCaftToRemove = foundSubCraft.Ingredients.Where(i => i.ItemId == foundSubCraft.ItemId).FirstOrDefault();
                if (subCaftToRemove != null)
                    RemoveItem(allIngredients, subCaftToRemove);
                return subCraft;
            }
        }
        return null;

        static void RemoveItem(List<Crafts.Client.Model.Ingredient> allIngredients, Crafts.Client.Model.Ingredient item)
        {
            var matchingIngredient = allIngredients.Where(i => i.ItemId == item.ItemId).FirstOrDefault();
            if (matchingIngredient != null)
                if (matchingIngredient.Count > 1)
                    matchingIngredient.Count--;
                else
                    allIngredients.Remove(matchingIngredient);
        }
    }

    private string GetCorrectKey(KeyValuePair<string, string> gem, Dictionary<string, string> flat)
    {
        return mapper.GetItemKeyForGem(gem, flat);
    }

    private static bool IsNotcaluclateable(Core.SaveAuction sell)
    {
        return sell.Tag?.EndsWith("_GIFT_TALISMAN") ?? true;
    }

    private async Task<Items.Client.Model.Item> GetItemMetadata(string tag)
    {
        if (itemMetadataCache.TryGetValue(tag, out var cached))
            return cached;
        var itemMetadata = await itemApi.ItemItemTagGetAsync(tag, true);
        if (itemMetadata == null)
            throw new Exception($"could not find item metadata for {tag}");
        itemMetadataCache[tag] = itemMetadata;
        return itemMetadata;
    }

    /// <summary>
    /// Calculate the value of a pet item that was removed from a pet.
    /// Uses the flipper's own AH sale, identified via heldItemUuid, when one is visible.
    /// Falls back to a market price estimate if the item was transferred, traded, or not sold on AH.
    /// </summary>
    internal async Task<PastFlip.ProfitChange> GetPetItemRemovedValue(
        Core.SaveAuction buy, Core.SaveAuction sell, string buyHeldItem, IPriceProvider priceProvider)
    {
        var removalCost = hypixelItemService.GetPetItemRemovalCost(buyHeldItem);
        var heldItemUuid = buy.FlatenedNBT.FirstOrDefault(f => f.Key == "heldItemUuid").Value;
        if (heldItemUuid != null && heldItemUuid.Length >= 12)
        {
            var uid = heldItemUuid.Substring(heldItemUuid.Length - 12);
            try
            {
                var sales = await auctionsApi.ApiAuctionsUidUidSoldGetAsync(uid);
                // Only trust the flipper's own AH sale; transferred or traded items must fall back to an estimate.
                var petItemSale = sales?
                    .Where(s => s.Seller == sell.AuctioneerId && s.ItemTag == buyHeldItem && s.Timestamp > buy.End)
                    .OrderBy(s => s.Timestamp)
                    .FirstOrDefault();
                if (petItemSale != null)
                {
                    var saleAmount = petItemSale.HighestBid;
                    var tax = GetAhTax(saleAmount, 0, petItemSale.Timestamp);
                    return new PastFlip.ProfitChange()
                    {
                        Label = $"Removed {buyHeldItem}",
                        Amount = saleAmount + tax.Amount - removalCost,
                        ContextItemId = AuctionService.Instance.GetId(petItemSale.Uuid)
                    };
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Failed to look up pet item sale for {heldItemUuid}", heldItemUuid);
            }
        }
        // Fallback to market price estimate
        var change = await priceProvider.CostOf(buyHeldItem, $"Removed {buyHeldItem}", 1);
        change.Amount = -change.Amount - removalCost;
        return change;
    }

    /// <summary>
    /// Value of an item, null if no price is known (the caller skips the change instead of failing the flip)
    /// </summary>
    private async Task<PastFlip.ProfitChange> ValueOf(string item, string title, int amount = 1)
    {
        var price = await pricesApi.ApiItemPriceItemTagGetAsync(item);
        if (price == null)
        {
            logger.LogWarning("could not find price for {item}, skipping {title}", item, title);
            return null;
        }
        return new PastFlip.ProfitChange()
        {
            Label = title,
            Amount = (long)price.Median * amount * 98 / 100
        };
    }
}

public class ApiSaveAuction : Core.SaveAuction
{
    [IgnoreDataMember, Newtonsoft.Json.JsonIgnore, MessagePack.IgnoreMember]
    internal bool HasUnknownEnums { get; set; }

    /// <summary>
    /// 
    /// </summary>
    [DataMember(Name = "flatNbt", EmitDefaultValue = true)]
    public override Dictionary<string, string> FlatenedNBT { get; set; }

    /// <summary>
    /// How the cost of a purchase reconstructed from a trade was determined, never serialized
    /// </summary>
    [IgnoreDataMember, Newtonsoft.Json.JsonIgnore, MessagePack.IgnoreMember]
    public Models.FlipFlags TradeFlags { get; set; }
}

public static class AuctionShortcuts
{
    public static int GetNbtValue(this Core.SaveAuction auction, string key)
    {
        return int.Parse(auction.FlatenedNBT.Where(f => f.Key == key).FirstOrDefault().Value ?? "0");
    }
}
