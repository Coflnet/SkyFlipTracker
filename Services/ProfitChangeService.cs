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
using Enchant = Coflnet.Sky.Core.Enchantment.EnchantmentType;

namespace Coflnet.Sky.SkyAuctionTracker.Services;


/// <summary>
/// Organizses any and every profit changes
/// </summary>
public class ProfitChangeService
{
    internal const int ExpPetMaxLevel = 25353230;
    internal const int ExpMaxLevelGoldenDragon = 210255385;
    private const string TierBoost = "PET_ITEM_TIER_BOOST";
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
    // Cache base rarity by tag to avoid repeated item lookups on craft upgrades.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Items.Client.Model.Item> itemMetadataCache = new();
    private string[] CrisonArmor = new string[] { "CRIMSON", "TERROR", "AURORA", "FERVOR", "HOLLOW" };
    private static readonly Dictionary<Core.Enchantment.EnchantmentType, long> NpcEnchantPrices = new()
    {
        { Core.Enchantment.EnchantmentType.divine_gift, 25_000_000 }
    };

    // https://hypixelskyblock.minecraft.wiki/w/Enchantments#List_of_Enchantments
    private static readonly IReadOnlyDictionary<Enchant, int> MaxEnchantmentTableLevel =
        Constants.MaxEnchantmentTableLevel.SetItems(new Dictionary<Enchant, int>
        {
            [Enchant.aiming] = 5, // Dragon Tracer
            [Enchant.fire_aspect] = 2,
            [Enchant.flame] = 2,
            [Enchant.frail] = 5,
            [Enchant.infinite_quiver] = 5,
            [Enchant.knockback] = 2,
            [Enchant.luck_of_the_sea] = 5,
            [Enchant.lure] = 5,
            [Enchant.magnet] = 5,
            [Enchant.piercing] = 1,
            [Enchant.power] = 5,
            [Enchant.punch] = 2,
            [Enchant.rainbow] = 1,
            [Enchant.scavenger] = 3,
            [Enchant.snipe] = 3,
            [Enchant.spiked_hook] = 5,
        });

    // Historical sales use the live release dates, including the old caps for legacy IDs.
    private static int TableLevel(Enchant type, DateTime soldAt) => type switch
    {
        // https://hypixelskyblock.minecraft.wiki/w/Angler#History and /w/Chance#History
        Enchant.angler or Enchant.blessing or Enchant.caster => soldAt >= new DateTime(2019, 7, 2) ? 5 : 0,
        Enchant.chance => soldAt >= new DateTime(2020, 12, 4) ? 3 : 0,
        // Woodsplitter, Gravity and Impaling IV–V. https://hypixelskyblock.minecraft.wiki/w/Changelog/2025/August_5/0
        Enchant.arcane or Enchant.dragon_hunter => soldAt >= new DateTime(2025, 8, 5) ? 5 : 0,
        Enchant.impaling => soldAt >= new DateTime(2025, 8, 5) ? 5 : 3,
        // https://hypixelskyblock.minecraft.wiki/w/Changelog/2026/May_26
        Enchant.magmarizer => soldAt >= new DateTime(2026, 5, 26) ? 5 : 0,
        // https://hypixelskyblock.minecraft.wiki/w/Smoldering#History and /w/Looting#History
        Enchant.smoldering or Enchant.looting_new => soldAt >= new DateTime(2026, 11, 17) ? 5 : 0,
        _ => MaxEnchantmentTableLevel.GetValueOrDefault(type)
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

    private static bool IsUnknown(Core.Tier tier) => tier == Core.Tier.UNKNOWN || !Enum.IsDefined(tier);
    private static bool IsUnknown(ItemReferences.Reforge reforge) => reforge == ItemReferences.Reforge.Unknown || !Enum.IsDefined(reforge);
    private static bool IsUnknown(Core.Enchantment enchant) => enchant.Type == Core.Enchantment.EnchantmentType.unknown || !Enum.IsDefined(enchant.Type);

    // Pet NBT records the base tier. Auction rarity includes the held item.
    // https://hypixelskyblock.minecraft.wiki/w/Tier_Boost#Usage
    private static Core.Tier EffectivePetTier(Core.SaveAuction pet, Core.Tier tier)
    {
        if (pet.FlatenedNBT.GetValueOrDefault("heldItem") != TierBoost)
            return tier;
        if (tier == Core.Tier.LEGENDARY && pet.Tag == "PET_BINGO")
            return Core.Tier.MYTHIC;
        return tier < Core.Tier.LEGENDARY ? tier + 1 : tier;
    }

    private static Core.Tier BasePetTier(Core.SaveAuction pet)
    {
        if (pet.FlatenedNBT.GetValueOrDefault("heldItem") != TierBoost || IsUnknown(pet.Tier))
            return pet.Tier;
        if (Enum.TryParse(pet.FlatenedNBT.GetValueOrDefault("tier"), true, out Core.Tier tier) && !IsUnknown(tier))
            return tier;
        // Without NBT only the displayed rarity is available. MYTHIC is not adjacent to LEGENDARY.
        return pet.Tier == Core.Tier.MYTHIC ? Core.Tier.LEGENDARY : pet.Tier - 1;
    }

    internal static IEnumerable<PastFlip.ProfitChange> GetValuationWarnings(params Core.SaveAuction[] auctions)
    {
        foreach (var auction in auctions)
        {
            if (IsUnknown(auction.Tier) && IsPet(auction.Tag)
                && Enum.TryParse(auction.FlatenedNBT.GetValueOrDefault("tier"), true, out Core.Tier tier) && !IsUnknown(tier))
                auction.Tier = EffectivePetTier(auction, tier);
        }
        var tag = auctions[^1].Tag;
        if (auctions.Any(a => IsUnknown(a.Tier)))
            yield return PastFlip.ProfitChange.Unavailable("Unknown rarity", tag);
        if (auctions.Any(a => a.Enchantments?.Any(IsUnknown) == true))
            yield return PastFlip.ProfitChange.Unavailable("Unknown enchantment", tag);
        if (auctions.Any(a => IsUnknown(a.Reforge)))
            yield return PastFlip.ProfitChange.Unavailable("Unknown reforge", tag);
    }

    private async IAsyncEnumerable<PastFlip.ProfitChange> GetChangesAsync(Coflnet.Sky.Core.SaveAuction buy, Coflnet.Sky.Core.SaveAuction sell)
    {
        if (IsAuction(sell)) // no fees on trades
            yield return GetAhTax(sell.HighestBidAmount, sell.StartingBid, sell.End);
        var priceProvider = priceProviderFactory.Create(sell);
        foreach (var warning in GetValuationWarnings(buy, sell))
            yield return warning;
        if (IsNotcaluclateable(sell))
            yield break;
        if (buy.Tag != sell.Tag && !sell.Tag.EndsWith("_WISP"))
        {
            await foreach (var item in GetCraftCosts(buy, sell, priceProvider))
                yield return item;
        }

        var buyHeldItem = buy.FlatenedNBT.GetValueOrDefault("heldItem");
        var sellHeldItem = sell.FlatenedNBT.GetValueOrDefault("heldItem");
        if (IsPet(buy.Tag) && buyHeldItem != null && buyHeldItem != sellHeldItem)
            yield return await GetPetItemRemovedValue(buy, sell, buyHeldItem, priceProvider);

        if (IsPet(sell.Tag))
        {
            if (sellHeldItem == TierBoost && buyHeldItem != TierBoost)
                yield return await priceProvider.CostOf(TierBoost, "tier Boost cost");
            await foreach (var item in GetPetRarityUpgrades(buy, sell, priceProvider))
                yield return item;
        }
        else if (!IsUnknown(buy.Tier) && !IsUnknown(sell.Tier) && buy.Tier < sell.Tier)
        {
            var targetTier = sell.Tier;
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
        foreach (var enchantCost in await GetEnchantCosts(buy, sell))
            yield return enchantCost;
        if (buy.Reforge != sell.Reforge && !IsUnknown(buy.Reforge) && !IsUnknown(sell.Reforge))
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
        if (IsUnknown(buy.Tier) || IsUnknown(sell.Tier) || buy.Tier >= sell.Tier)
            yield break;
        var itemMetadata = await GetItemMetadata(sell.Tag);
        if ((int)sell.Tier + 1 == (int)itemMetadata.Tier.Value)
        {
            // the rarity upgraded due to craft
            buy.Tier++;
            logger.LogInformation($"upgraded rarity of {buy.Uuid} due to craft");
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
            var expCost = await GetPetExpCost(buy, sell, ParseFloat(item.Value), ParseFloat(valueOnBuy.Value ?? "0"));
            if (expCost != null)
                yield return expCost;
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
            yield return await GetAttributeCost(buy.Tag, sell.Tag, item, baseLevel);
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
            if (item.Value == TierBoost)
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

    private async Task<PastFlip.ProfitChange> GetAttributeCost(string buyTag, string sellTag, KeyValuePair<string, string> item, float baseLevel)
    {
        async Task<long?> Price(string tag, string level) =>
            (await GetPrice(tag, new() { { item.Key, level } }))?.Median;

        var label = $"Cost for {item.Key} lvl {item.Value}";
        var sellLevel = ParseFloat(item.Value);
        var shard = await Price("ATTRIBUTE_SHARD", "2");
        var destination = await Price(sellTag, "2");
        var source = buyTag == sellTag ? destination : await Price(buyTag, "2");
        var itemPrice = source ?? destination;
        double? levelTwo = shard.HasValue && itemPrice.HasValue ? Math.Min(shard.Value, itemPrice.Value) : shard ?? itemPrice;
        var sellFive = sellLevel > 5 ? await Price(sellTag, "5") : null;
        var buyFive = sellLevel > 5 && buyTag != sellTag ? await Price(buyTag, "5") : sellFive;
        // Use the same doubling model when only a level-five quote is available.
        levelTwo ??= (buyFive ?? sellFive) / 8d;
        if (!levelTwo.HasValue)
            return PastFlip.ProfitChange.Unavailable(label, sellTag);

        // Cap the unit price before scaling either side of the upgrade.
        var unit = sellFive <= levelTwo * 8 ? sellFive.Value / 8d : levelTwo.Value;
        var sellValue = Math.Pow(2, sellLevel - 2) * unit;
        var buyValue = Math.Pow(2, baseLevel - 2) * unit;
        if (baseLevel < 5 && buyFive.HasValue)
            buyValue = Math.Min(buyValue, buyFive.Value / 2d);
        if (buyFive.HasValue || sellFive.HasValue)
            buyValue = Math.Min(buyValue, sellValue);
        return new(label, -(long)(sellValue - buyValue));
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

    // https://hypixelskyblock.minecraft.wiki/w/Bee_Pet#Kat_Caretaking_Costs
    private static Crafts.Client.Model.KatUpgradeCost BeeRecipe(Core.Tier target)
    {
        var material = target switch
        {
            Core.Tier.UNCOMMON => "SMALL_HONEY_DIPPER",
            Core.Tier.RARE => "MEDIUM_HONEY_DIPPER",
            Core.Tier.EPIC => "LARGE_HONEY_DIPPER",
            Core.Tier.LEGENDARY => "GIANT_HONEY_DIPPER",
            Core.Tier.MYTHIC => "ROYAL_JELLY",
            _ => null
        };
        return material == null ? null : new() { Material = material, Amount = 1, Cost = target == Core.Tier.MYTHIC ? 10_000_000 : 0 };
    }

    // Wisps upgrade with stones instead of Kat. https://hypixelskyblock.minecraft.wiki/w/Wisp_Pet#Upgrading
    private async Task<PastFlip.ProfitChange> GetWispStoneCost(Core.Tier target, string tag)
    {
        var kind = target switch
        {
            Core.Tier.RARE => "FROST",
            Core.Tier.EPIC => "GLACIAL",
            Core.Tier.LEGENDARY => "SUBZERO",
            _ => null
        };
        if (kind == null)
            return PastFlip.ProfitChange.Unavailable($"Wisp upgrade stone for {target}", tag);
        var stone = $"UPGRADE_STONE_{kind}";
        var title = $"Wisp upgrade stone for {kind}";
        var cost = await PriceProvider.GetCraftCost(craftsApi, stone, logger);
        return cost.HasValue ? new(title, -cost.Value) : PastFlip.ProfitChange.Unavailable(title, stone);
    }

    private async IAsyncEnumerable<PastFlip.ProfitChange> GetPetRarityUpgrades(Core.SaveAuction buy, Core.SaveAuction sell, IPriceProvider priceProvider)
    {
        var buyTier = BasePetTier(buy);
        var sellTier = BasePetTier(sell);
        if (IsUnknown(buyTier) || IsUnknown(sellTier) || buyTier >= sellTier)
            yield break;

        List<Crafts.Client.Model.KatUpgradeResult> allCosts = [];
        List<Crafts.Client.Model.KatUpgradeCost> rawCosts = null;
        // A sale before 0.28 cannot have used the new recipes. The actual upgrade timestamp isn't recorded.
        var historical = sell.End != default && sell.End < new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);
        var wisp = sell.Tag.EndsWith("_WISP");
        var bee = sell.Tag == "PET_BEE"
            && (sell.End == default || sell.End >= new DateTime(2026, 7, 22, 0, 0, 0, DateTimeKind.Utc));
        if (historical)
            rawCosts = BeforePetRework.Value;
        else if (!wisp && !bee)
            allCosts = await BulkFetchGate.Shared.Run(() => katApi.GetAllKatAsync(0, default)) ?? [];
        // The pet is levelled anyway (exp cost is counted separately), so use the higher level for the Kat discount.
        var level = Math.Max(ParsePetLevel(buy.ItemName), ParsePetLevel(sell.ItemName));
        for (int i = (int)buyTier; i < (int)sellTier; i++)
        {
            var target = i >= (int)Core.Tier.LEGENDARY ? sellTier : (Core.Tier)i + 1;
            if (wisp)
            {
                yield return await GetWispStoneCost(target, sell.Tag);
                continue;
            }
            // Live offers can omit a step when either rarity has no auctions.
            var cost = allCosts.FirstOrDefault(c => c.CoreData.ItemTag == sell.Tag
                && (int)c.CoreData.BaseRarity == i && (int)c.TargetRarity == (int)target);
            var tierName = target.ToString();
            var materialTitle = $"Kat materials for {tierName}";
            var recipe = bee ? BeeRecipe(target) : cost?.CoreData;
            var useRecipe = cost == null || cost.MaterialCost >= 1_000_000 || level > 2;
            if (useRecipe && !bee)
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
                rawCosts ??= await BulkFetchGate.Shared.Run(() => katApi.GetUpgradeDataAsync()) ?? [];
                recipe = rawCosts.FirstOrDefault(c => (int)c.BaseRarity == i
                    && string.Equals(sell.Tag, "PET_" + c.Name.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase));
            }
            if (recipe == null)
            {
                logger.LogWarning("Missing Kat recipe for {Tag} to {Tier} on {Sell}", sell.Tag, target, sell.Uuid);
                yield return PastFlip.ProfitChange.Unavailable($"Kat cost for {tierName}", sell.Tag);
                continue;
            }
            var material = historical || bee ? recipe.Material : GetLiveKatPrimaryMaterialTag(sell.Tag, recipe);
            // The live total was computed with the same incorrect IDs as the recipe.
            var priceMaterials = useRecipe || material != recipe.Material;
            if (priceMaterials)
            {
                foreach (var (tag, count) in new (string Tag, int Count)[]
                    { (material, recipe.Amount), (recipe.Material2, recipe.Amount2), (recipe.Material3, recipe.Amount3), (recipe.Material4, recipe.Amount4) }
                    .Where(m => m.Tag != null && m.Count > 0))
                    yield return await priceProvider.CostOf(GetKatMaterialTag(tag), materialTitle, count);
            }
            var upgradeCost = recipe.Cost * (1.0 - 0.003 * level);
            // The upgrade time is unavailable, so use the recorded sale time on recalculation.
            if (sell.End >= AuraKatStart && sell.End < AuraEnd)
                upgradeCost *= 1.5;
            if (upgradeCost > 2_000_000)
                Console.WriteLine($"kat upgrade cost for {tierName} {sell.Tag} {sell.Uuid} is {upgradeCost} at level {level} {JsonConvert.SerializeObject(cost?.CoreData)}");
            yield return new($"Kat cost for {tierName}", (long)-upgradeCost);
            if (!priceMaterials && cost.MaterialCost > 0)
                yield return new(materialTitle, (long)-cost.MaterialCost);
            if (i == (int)Core.Tier.LEGENDARY)
                break;
        }

    }

    // The packaged Sheep recipes used the raw item ID for three enchanted upgrades.
    private static string GetLiveKatPrimaryMaterialTag(string petTag, Crafts.Client.Model.KatUpgradeCost recipe) =>
        (petTag, (Core.Tier)recipe.BaseRarity, recipe.Material, recipe.Amount) switch
        {
            (_, _, "END_STONE", _) => "ENDER_STONE",
            (_, _, "RAW_MUTTON", _) => "MUTTON",
            ("PET_SHEEP", Core.Tier.UNCOMMON, "MUTTON", 8)
                or ("PET_SHEEP", Core.Tier.RARE, "MUTTON", 16)
                or ("PET_SHEEP", Core.Tier.EPIC, "MUTTON", 32) => "ENCHANTED_MUTTON",
            _ => recipe.Material
        };

    private static string GetKatMaterialTag(string tag) => tag switch
    {
        "RAW_RABBIT" => "RABBIT",
        "ENCHANTED_RAW_PORKCHOP" => "ENCHANTED_PORK",
        "JUNGLE_WOOD" => "LOG:3",
        _ => tag
    };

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

    /// <summary>
    /// Costs of the enchantments the sell has and the buy did not.
    /// An enchantment the core did not know when the purchase was stored is saved as unknown with its level.
    /// Each such unknown stands for exactly one new enchantment of that level, the cheapest one, so the others are still charged.
    /// </summary>
    private async Task<List<PastFlip.ProfitChange>> GetEnchantCosts(Core.SaveAuction buy, Core.SaveAuction sell)
    {
        var buyEnchants = buy.Enchantments ?? [];
        var added = (sell.Enchantments ?? [])
            .Where(item => !IsUnknown(item) && !buyEnchants.Any(e => e.Type == item.Type && e.Level == item.Level))
            .ToList();
        var priced = new List<(Core.Enchantment enchant, PastFlip.ProfitChange cost)>();
        foreach (var item in added)
            priced.Add((item, await GetCostForEnchant(item, buy, sell)));
        foreach (var level in UnmatchedUnknownLevels(buyEnchants, sell.Enchantments ?? []))
            RemoveCheapestOfLevel(priced, level, buyEnchants);
        return priced.Where(p => p.cost != null).Select(p => p.cost).ToList();
    }

    /// <summary>
    /// Levels of unknown enchantments on the buy that no unknown enchantment of the sell already accounts for
    /// </summary>
    private static List<byte> UnmatchedUnknownLevels(List<Core.Enchantment> buyEnchants, List<Core.Enchantment> sellEnchants)
    {
        var levels = buyEnchants.Where(IsUnknown).Select(e => e.Level).ToList();
        foreach (var sellUnknown in sellEnchants.Where(IsUnknown))
            levels.Remove(sellUnknown.Level);
        return levels;
    }

    /// <summary>
    /// Takes the new enchantment an unknown on the buy can stand for out of the priced list.
    /// Only types the buy did not have at all and no credits qualify, an unpriced candidate goes first as it adds no known cost.
    /// </summary>
    private static void RemoveCheapestOfLevel(List<(Core.Enchantment enchant, PastFlip.ProfitChange cost)> priced, byte level, List<Core.Enchantment> buyEnchants)
    {
        var candidates = priced
            .Where(p => p.enchant.Level == level && !buyEnchants.Any(e => e.Type == p.enchant.Type))
            .Where(p => p.cost == null || p.cost.Amount <= 0)
            .ToList();
        if (candidates.Count == 0)
            return;
        var cheapest = candidates.OrderByDescending(p => p.cost == null || p.cost.PriceUnavailable).ThenByDescending(p => p.cost?.Amount ?? 0).First();
        priced.Remove(cheapest);
    }

    private async Task<PastFlip.ProfitChange> GetCostForEnchant(Core.Enchantment item, Core.SaveAuction buy, Core.SaveAuction sell)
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
        var tableLevel = TableLevel(item.Type, sell.End);
        if (item.Level <= tableLevel)
            return null;
        var label = $"Enchant {item.Type} {item.Level}";
        try
        {
            var allBazaar = await GetBazaarPrices();
            var prices = (allBazaar ?? []).GroupBy(a => a.ProductId).ToDictionary(b => b.Key, b => b.Max(x => x.SellPrice));
            if (NpcEnchantPrices.TryGetValue(item.Type, out var npcPrice))
            {
                var prefix = $"ENCHANTMENT_{item.Type.ToString().ToUpperInvariant()}";
                for (var level = 1; level <= item.Level; level++)
                    prices[$"{prefix}_{level}"] = npcPrice * Math.Pow(2, level - 1);
            }

            var previous = buy.Enchantments?.FirstOrDefault(e => e.Type == item.Type && e.Level > tableLevel);
            var startLevel = previous?.Level ?? tableLevel;
            var baseEnchant = item;
            long upgradeCost = 0;
            while (baseEnchant.Level > startLevel && PropertyMapper.EnchantUpgradeItem(baseEnchant) is string upgrade)
            {
                var price = prices.GetValueOrDefault(upgrade);
                if (price is not (> 0 and < 500_000_000))
                    return Unavailable();
                upgradeCost += (long)price;
                baseEnchant = new(item.Type, (byte)(baseEnchant.Level - 1));
            }
            if (baseEnchant.Level < item.Level)
            {
                // Only buy a base book if neither the purchase nor the table supplies it.
                var upgradeLabel = $"Enchant {item.Type} from {startLevel} to {item.Level}";
                if (baseEnchant.Level == startLevel)
                    return new(upgradeLabel, -upgradeCost);
                var book = GetEnchantValue(baseEnchant, sell, prices);
                return book > 0 ? new(upgradeLabel, -upgradeCost - book) : Unavailable();
            }

            var singleLevel = previous?.Level == item.Level - 1 && !Constants.EnchantToAttribute.ContainsKey(item.Type);
            if (singleLevel && IsProbablyCombinable(item))
            {
                // Combining consumes one more book at the previous level.
                var book = GetEnchantValue(previous, buy, prices);
                return book > 0 ? new($"{label} upgraded", -book) : Unavailable();
            }

            var cost = GetEnchantValue(item, sell, prices);
            if (cost <= 0)
                return Unavailable();
            if (previous == null || singleLevel)
                return new(label, -cost);

            var credit = mapper.EnchantValue(previous, buy.FlatenedNBT, prices, buy.Tag);
            if (credit <= 0)
                return Unavailable();
            return new($"Enchant {item.Type} from {previous.Level} to {item.Level}", credit - cost);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not find enchant cost for {Enchant}", item.Type);
            return Unavailable();
        }

        PastFlip.ProfitChange Unavailable() => PastFlip.ProfitChange.Unavailable(label, sell.Tag);

        static bool IsProbablyCombinable(Core.Enchantment item)
        {
            return item.Level < 6 && (!Constants.VeryValuableEnchant.TryGetValue(item.Type, out var value)
                || value < item.Level || item.Type.ToString().Contains("ultimate"));
        }
    }

    private long GetEnchantValue(Core.Enchantment enchant, Core.SaveAuction auction, Dictionary<string, double> prices)
    {
        var value = mapper.EnchantValue(enchant, auction.FlatenedNBT, prices, auction.Tag);
        if (value < 0 || Constants.EnchantToAttribute.ContainsKey(enchant.Type))
            return value;
        var levelOne = mapper.EnchantValue(new(enchant.Type, 1), auction.FlatenedNBT, prices, auction.Tag);
        var scaled = levelOne * Math.Pow(2, enchant.Level - 1);
        return Math.Max(value, (long)(scaled * 0.95));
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

    private Task<PriceSumary> GetPrice(string tag, Dictionary<string, string> filters = null) =>
        PriceProvider.GetPrice(pricesApi, tag, filters);

    private async Task<PastFlip.ProfitChange> ValueOf(string item, string title)
    {
        var price = await GetPrice(item);
        var value = price?.Median ?? await PriceProvider.GetCraftCost(craftsApi, item, logger);
        return value == null ? PastFlip.ProfitChange.Unavailable(title, item)
            : new(title, (long)value.Value * 98 / 100);
    }

    private async Task<PastFlip.ProfitChange> GetPetExpCost(Core.SaveAuction buy, Core.SaveAuction sell, float current, float previous)
    {
        var goldenDragon = sell.Tag == "PET_GOLDEN_DRAGON";
        var maxExp = goldenDragon ? ExpMaxLevelGoldenDragon : ExpPetMaxLevel;
        var addedExp = Math.Min(current, maxExp) - previous;
        var wisp = sell.Tag.EndsWith("_WISP");
        if (wisp)
        {
            var buyTier = BasePetTier(buy);
            var sellTier = BasePetTier(sell);
            if (buyTier < Core.Tier.RARE && sellTier >= Core.Tier.RARE)
                addedExp += 2055220; // exp to reach level 80 before each upgrade
            if (buyTier < Core.Tier.EPIC && sellTier >= Core.Tier.EPIC)
                addedExp += 2957665;
            if (buyTier < Core.Tier.LEGENDARY && sellTier >= Core.Tier.LEGENDARY)
                addedExp += 4234500;
        }
        if (addedExp <= 0)
            return null;

        var title = $"Exp cost for {addedExp} exp";
        var start = await GetPrice(sell.Tag, new() { { "PetLevel", "1" }, { "Rarity", "LEGENDARY" } });
        var end = await GetPrice(sell.Tag, new() { { "PetLevel", goldenDragon ? "200" : "100" },
            { "Rarity", "LEGENDARY" }, { "PetItem", "NOT_TIER_BOOST" } });
        if (start == null || end == null)
            return PastFlip.ProfitChange.Unavailable(title, sell.Tag);
        var perExpCost = (float)(end.Median - start.Median) / maxExp;
        if (wisp)
        {
            var gabagool = await GetPrice("HYPERGOLIC_GABAGOOL");
            if (gabagool == null)
                return PastFlip.ProfitChange.Unavailable(title, "HYPERGOLIC_GABAGOOL");
            perExpCost = Math.Min(perExpCost, gabagool.Median / 3276800);
        }
        return new(title, -(long)(perExpCost * addedExp));
    }
}

public class ApiSaveAuction : Core.SaveAuction
{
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
