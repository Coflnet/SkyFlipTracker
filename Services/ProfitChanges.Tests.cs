using Coflnet.Sky.Api.Client.Model;
using System.Globalization;
using Coflnet.Sky.SkyAuctionTracker.Models;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Coflnet.Sky.Api.Client.Api;
using Coflnet.Sky.Crafts.Client.Model;
using NUnit.Framework;
using Moq;
using Newtonsoft.Json;
using Coflnet.Sky.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Enchant = Coflnet.Sky.Core.Enchantment.EnchantmentType;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

/// <summary>
/// Test subclass that disables temporary event fees for consistent test results
/// </summary>
public class TestProfitChangeService : ProfitChangeService
{
    public TestProfitChangeService(
        Coflnet.Sky.Api.Client.Api.IPricesApi pricesApi,
        Crafts.Client.Api.IKatApi katApi,
        Crafts.Client.Api.ICraftsApi craftsApi,
        ILogger<ProfitChangeService> logger,
        Items.Client.Api.IItemsApi itemApi,
        HypixelItemService hypixelItemService,
        Bazaar.Client.Api.IBazaarApi bazaarApi,
        IPriceProviderFactory priceProviderFactory,
        IAuctionsApi auctionsApi)
        : base(pricesApi, katApi, craftsApi, logger, itemApi, hypixelItemService, bazaarApi, priceProviderFactory, auctionsApi)
    {
    }

    public override bool ApplyTemporaryEventFees => false;
}

public class ProfitChangeTests
{
    ProfitChangeService service;
    Mock<IPricesApi> pricesApi = new();
    Mock<Crafts.Client.Api.ICraftsApi> craftsApi = new();
    Mock<Items.Client.Api.IItemsApi> itemsApi = new();
    Mock<Crafts.Client.Api.IKatApi> katApi = new();
    Mock<Bazaar.Client.Api.IBazaarApi> bazaarApi = new();
    Mock<IPlayerApi> playerapi = new();
    Mock<IAuctionsApi> auctionsApi = new();
    [SetUp]
    public void Setup()
    {
        pricesApi = new();
        craftsApi = new();
        itemsApi = new();
        katApi = new();
        bazaarApi = new();
        playerapi = new();
        auctionsApi = new();
        var itemService = new HypixelItemService(new System.Net.Http.HttpClient(), NullLogger<HypixelItemService>.Instance);
        var priveProviderFactory = new PriceProviderFactory(playerapi.Object, pricesApi.Object, craftsApi.Object, auctionsApi.Object, bazaarApi.Object, NullLogger<PriceProviderFactory>.Instance);
        playerapi.Setup(p => p.ApiPlayerPlayerUuidBidsGetAsync(It.IsAny<string>(), 0, It.IsAny<Dictionary<string, string>>(), 0, default)).ReturnsAsync(() => new List<BidResult>());
        service = new TestProfitChangeService(pricesApi.Object, katApi.Object, craftsApi.Object, NullLogger<ProfitChangeService>.Instance, itemsApi.Object, itemService, bazaarApi.Object, priveProviderFactory, auctionsApi.Object);
    }

    [Test]
    public async Task EnderRelicToArtifactRecombed()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ENDER_ARTIFACT",
            HighestBidAmount = 1000,
            FlatenedNBT = new() { { "rarity_upgrades", "1" } },
            Tier = Core.Tier.LEGENDARY
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ENDER_RELIC",
            HighestBidAmount = 10000,
            FlatenedNBT = new() { { "rarity_upgrades", "1" } },
            Tier = Core.Tier.MYTHIC
        };
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
            new() { ItemId = "ENDER_RELIC", Ingredients = new() {
                new() { ItemId = "ENDER_ARTIFACT", Count = 1 },
                new() { ItemId = "ENCHANTED_OBSIDIAN", Count = 128 },
                new() { ItemId = "ENCHANTED_EYE_OF_ENDER", Count = 96 },
                new() { ItemId = "EXCEEDINGLY_RARE_ENDER_ARTIFACT_UPGRADER", Count = 1 },
            } } });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 200_000_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("ENDER_RELIC", It.IsAny<bool?>(), It.IsAny<int>(), default))
                .ReturnsAsync(() => new() { Tag = "ENDER_RELIC", Tier = Items.Client.Model.Tier.LEGENDARY });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(4));
    }
    [Test]
    public async Task PetSkinSellDoesNotThrowOrGetKatCost()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_SKIN_BLACK_CAT_CATGIRL",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.COMMON
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_SKIN_BLACK_CAT_CATGIRL",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse());
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>());

        var changes = await service.GetChanges(buy, sell);

        changes.Any(c => c.Label.StartsWith("Kat")).Should().BeFalse(JsonConvert.SerializeObject(changes));
    }

    [Test]
    public async Task PetWithoutKatCostEntryReturnsUnavailableAdjustment()
    {
        var buy = CreateAuction("PET_NOT_IN_KAT_DATA", tier: Core.Tier.RARE);
        var sell = CreateAuction(buy.Tag, tier: Core.Tier.EPIC);
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse());
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>());

        var changes = await service.GetChanges(buy, sell);

        changes.Should().Contain(c => c.PriceUnavailable && c.Label.Contains("EPIC"));
    }

    [TestCase("PET_SKIN_BLACK_CAT_CATGIRL", false)]
    [TestCase("PET_ITEM_TIER_BOOST", false)]
    [TestCase("PET_CAKE", false)]
    [TestCase("PET_SATCHEL", false)]
    [TestCase("PET_ENDERMAN", true)]
    [TestCase("PET_GOLDEN_DRAGON", true)]
    [TestCase("ASPECT_OF_THE_END", false)]
    public void IsPetExcludesPetPrefixedNonPets(string tag, bool expected)
    {
        ProfitChangeService.IsPet(tag).Should().Be(expected);
    }

    [Test]
    public async Task EndermanMultiLevel()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_ENDERMAN",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_ENDERMAN",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.MYTHIC
        };

        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse());
        Console.WriteLine(JsonConvert.SerializeObject(KatResponse()));
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(3 * 2 + 1), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[0].Amount, Is.EqualTo(-1210));
        Assert.That(changes[1].Amount, Is.EqualTo(-100_000 * 0.997), changes[1].Label);
        Assert.That(changes[2].Label, Is.EqualTo("Kat materials for EPIC"));
        Assert.That(changes[2].Amount, Is.EqualTo(-50));
        var index = 1;
        foreach (var item in changes.Where((x, i) => i % 2 == 1).Take(2))
        {
            Assert.That(item.Label, Is.EqualTo("Kat cost for " + (Core.Tier.RARE + index++)));
        }
        Assert.That(changes.Last().Label, Is.EqualTo("Kat materials for " + Core.Tier.MYTHIC));
        Console.WriteLine(JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-40978060));
    }

    [Test]
    public async Task EnderDragonSingleLevel()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_ENDER_DRAGON",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_ENDER_DRAGON",
            HighestBidAmount = 2000,
            FlatenedNBT = new(),
            Tier = Core.Tier.LEGENDARY
        };
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse("PET_ENDER_DRAGON"));
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(3));
        Assert.That(changes[0].Amount, Is.EqualTo(-1220));
        Assert.That(changes[2].Label, Is.EqualTo("Kat materials for LEGENDARY"));
        Assert.That(changes[1].Amount, Is.EqualTo(-40000000 * 0.997), changes[1].Label);
    }


    [TestCase("2025-11-29T04:00:00Z", true, 280_000_000)]
    [TestCase("2025-11-29T17:21:59Z", true, 420_000_000)]
    [TestCase("2025-12-15", true, 420_000_000)]
    [TestCase("2026-01-19T19:14:59Z", true, 420_000_000)]
    [TestCase("2026-01-19T19:15:00Z", true, 280_000_000)]
    [TestCase("2026-11-29", true, 280_000_000)]
    [TestCase("2025-11-28", false, 398_800_000)]
    [TestCase("2025-12-15", false, 598_200_000)]
    [TestCase("2026-11-29", false, 398_800_000)]
    public async Task KatAuraSurchargeOnlyAppliesDuringHistoricalEvent(string date, bool maxLevel, long expectedCoins)
    {
        var level = maxLevel ? 100 : 1;
        var buy = CreateAuction("PET_ENDER_DRAGON", $"[Lvl {level}] Ender Dragon");
        var sell = CreateAuction("PET_ENDER_DRAGON", $"[Lvl {level}] Ender Dragon", tier: Core.Tier.LEGENDARY);
        sell.End = DateTime.Parse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        buy.End = sell.End.AddDays(-1);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("SUMMONING_EYE", null, 0, default))
            .ReturnsAsync(() => new() { Median = 100_000 });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Single(c => c.Label == "Kat cost for LEGENDARY").Amount, Is.EqualTo(-expectedCoins));
        Assert.That(changes.Single(c => c.Label == "Kat materials for LEGENDARY").Amount, Is.EqualTo(-800_000));
    }

    private static List<Crafts.Client.Model.KatUpgradeCost> ScathaCosts() =>
    [
        new() { Name = "Scatha", BaseRarity = Crafts.Client.Model.Tier.COMMON, Cost = 50_000, Material = "GEMSTONE_MIXTURE", Amount = 4 },
        new() { Name = "Scatha", BaseRarity = Crafts.Client.Model.Tier.UNCOMMON, Cost = 100_000, Material = "GEMSTONE_MIXTURE", Amount = 8 },
        new() { Name = "Scatha", BaseRarity = Crafts.Client.Model.Tier.RARE, Cost = 250_000, Material = "GEMSTONE_MIXTURE", Amount = 16 },
        new() { Name = "Scatha", BaseRarity = Crafts.Client.Model.Tier.EPIC, Cost = 500_000, Material = "GEMSTONE_MIXTURE", Amount = 32 }
    ];

    [Test]
    public async Task ScathaUsesEachRecipeOnceWhenOnlyRareToEpicHasLiveAuctions()
    {
        var buy = CreateAuction("PET_SCATHA", "[Lvl 1] Scatha", 93_000_000, Core.Tier.COMMON);
        var sell = CreateAuction("PET_SCATHA", "[Lvl 1] Scatha", 272_650_000, Core.Tier.LEGENDARY);
        sell.End = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
        var live = KatResponse("PET_SCATHA").Single(c => c.TargetRarity == Crafts.Client.Model.Tier.EPIC);
        live.CoreData.Cost = 250_000;
        live.GetType().GetProperty("MaterialCost").SetValue(live, 16_000);
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(new List<KatUpgradeResult> { live });
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(ScathaCosts());
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("GEMSTONE_MIXTURE", null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000 });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Where(c => c.Label.StartsWith("Kat cost")).Select(c => c.Amount),
            Is.EqualTo(new[] { -49_850, -99_700, -249_250, -498_500 }));
        Assert.That(changes.Where(c => c.Label.StartsWith("Kat materials")).Select(c => c.Amount),
            Is.EqualTo(new[] { -4_000, -8_000, -16_000, -32_000 }));
    }

    /// <summary>
    /// A pet bought at level 1 and sold at level 100 was levelled before the kat upgrade, so the level 100 discount applies (issue #176)
    /// </summary>
    [TestCase("2026-12-07", 87_500_000, "ENCHANTED_HARD_STONE", 64)]
    [TestCase("2026-12-09", 175_000, "GEMSTONE_MIXTURE", 16)]
    public async Task ScathaLevelledBeforeUpgradeGetsLevelDiscount(string date, long coins, string material, int amount)
    {
        var buy = CreateAuction("PET_SCATHA", "[Lvl 1] Scatha", 79_700_000, Core.Tier.RARE);
        var sell = CreateAuction("PET_SCATHA", "[Lvl 100] Scatha", 427_000_000, Core.Tier.EPIC);
        sell.End = DateTime.Parse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse("PET_ENDER_DRAGON"));
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(ScathaCosts());
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(material, null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000 });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Single(c => c.Label == "Kat cost for EPIC").Amount, Is.EqualTo(-coins));
        Assert.That(changes.Single(c => c.Label == "Kat materials for EPIC").Amount, Is.EqualTo(-amount * 1_000));
    }

    [Test]
    public async Task BeforeReworkUsesHistoricalRecipeInsteadOfCurrentOffers()
    {
        var buy = CreateAuction("PET_ENDERMAN", "[Lvl 1] Enderman");
        var sell = CreateAuction("PET_ENDERMAN", "[Lvl 1] Enderman", tier: Core.Tier.LEGENDARY);
        sell.End = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ENCHANTED_EYE_OF_ENDER", null, 0, default)).ReturnsAsync(() => new() { Median = 100 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Single(c => c.Label == "Kat cost for LEGENDARY").Amount, Is.EqualTo(-39_880_000));
        Assert.That(changes.Single(c => c.Label == "Kat materials for LEGENDARY").Amount, Is.EqualTo(-800));
    }

    [TestCase("PET_RABBIT", "RAW_RABBIT", "RABBIT", 512 * 100 + 256 + 256)]
    [TestCase("PET_PIGMAN", "ENCHANTED_RAW_PORKCHOP", "ENCHANTED_PORK", 16 * 100)]
    [TestCase("PET_OCELOT", "JUNGLE_WOOD", "LOG:3", 512 * 100)]
    public async Task HistoricalKatRecipePricesCanonicalMaterial(string pet, string alias, string tag, int expectedCost)
    {
        var buy = CreateAuction(pet, "[Lvl 1] Pet", tier: Core.Tier.COMMON);
        var sell = CreateAuction(pet, "[Lvl 1] Pet", tier: Core.Tier.UNCOMMON);
        sell.End = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 1 }); // Rabbit hide and foot
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(alias, null, 0, default))
            .ThrowsAsync(new Coflnet.Sky.Api.Client.Client.ApiException(404, "{\"slug\":\"item_not_found\"}"));
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(tag, null, 0, default))
            .ReturnsAsync(() => new() { Median = 100 });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Single(c => c.Label.StartsWith("Kat materials for")).Amount, Is.EqualTo(-expectedCost));
    }

    [TestCase(7, 5000)]
    [TestCase(9, 5000)]
    [TestCase(9, 0)]
    public async Task BeeRareUpgradeRequiresOneMediumHoneyDipperAndNoCoins(int day, long price)
    {
        var buy = CreateAuction("PET_BEE", "[Lvl 1] Bee", tier: Core.Tier.UNCOMMON);
        var sell = CreateAuction("PET_BEE", "[Lvl 1] Bee", tier: Core.Tier.RARE);
        sell.End = new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc);
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse(sell.Tag));
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("MEDIUM_HONEY_DIPPER", null, 0, default))
            .ReturnsAsync(() => new() { Median = price });

        var changes = await service.GetChanges(buy, sell);

        var material = changes.Single(c => c.Label.StartsWith("Kat materials for RARE"));
        Assert.That(material.Amount, Is.EqualTo(-price));
        Assert.That(material.PriceUnavailable, Is.EqualTo(price == 0));
        Assert.That(changes.Where(c => c.Label.StartsWith("Kat cost")).Sum(c => c.Amount), Is.Zero);
    }

    [TestCase(21, "ENCHANTED_COAL_BLOCK", -9_000, -149_550)]
    [TestCase(22, "LARGE_HONEY_DIPPER", -1_000, 0)]
    public async Task BeeRecipeChangesOnJuly22Sale(int day, string material, long amount, long fee)
    {
        var buy = CreateAuction("PET_BEE", "[Lvl 1] Bee", tier: Core.Tier.RARE);
        var sell = CreateAuction(buy.Tag, buy.ItemName, tier: Core.Tier.EPIC);
        sell.End = new DateTime(2026, 7, day, 0, 0, 0, DateTimeKind.Utc);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(material, null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000 });

        var changes = await service.GetChanges(buy, sell);

        changes.Should().ContainSingle(c => c.Label == "Kat materials for EPIC" && c.Amount == amount);
        changes.Should().ContainSingle(c => c.Label == "Kat cost for EPIC" && c.Amount == fee);
    }

    [TestCase(7, Core.Tier.UNCOMMON, Core.Tier.EPIC)]
    [TestCase(7, Core.Tier.COMMON, Core.Tier.MYTHIC)]
    [TestCase(9, Core.Tier.COMMON, Core.Tier.MYTHIC)]
    public async Task BeeMultiStepUpgradeUsesUpdatedKatRecipes(int day, Core.Tier from, Core.Tier to)
    {
        var buy = CreateAuction("PET_BEE", "[Lvl 1] Bee", tier: from);
        var sell = CreateAuction(buy.Tag, buy.ItemName, tier: to);
        sell.End = new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc);
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse(sell.Tag));
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000 });
        var recipes = new (Core.Tier Tier, string Material)[]
        {
            (Core.Tier.UNCOMMON, "SMALL_HONEY_DIPPER"),
            (Core.Tier.RARE, "MEDIUM_HONEY_DIPPER"),
            (Core.Tier.EPIC, "LARGE_HONEY_DIPPER"),
            (Core.Tier.LEGENDARY, "GIANT_HONEY_DIPPER"),
            (Core.Tier.MYTHIC, "ROYAL_JELLY")
        };

        var changes = await service.GetChanges(buy, sell);

        foreach (var (tier, material) in recipes.Where(r => r.Tier > from && r.Tier <= to))
        {
            changes.Should().ContainSingle(c => c.Label == $"Kat materials for {tier}" && c.Amount == -1_000);
            pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync(material, null, 0, default), Times.Once);
        }
        changes.Should().NotContain(c => c.PriceUnavailable);
        var coinFees = changes.Where(c => c.Label.StartsWith("Kat cost")).Sum(c => c.Amount);
        coinFees.Should().Be(to == Core.Tier.MYTHIC ? -9_970_000 : 0);
    }

    [TestCase("missing")]
    [TestCase("zero")]
    [TestCase("error")]
    public async Task WispUpgradeWithoutStonePriceReturnsUnavailableAdjustment(string response)
    {
        const string stone = "UPGRADE_STONE_FROST";
        var buy = CreateAuction("PET_DROPLET_WISP", "[Lvl 1] Droplet Wisp", tier: Core.Tier.UNCOMMON);
        var sell = CreateAuction("PET_FROST_WISP", "[Lvl 1] Frost Wisp", tier: Core.Tier.RARE);
        var crafts = craftsApi.Setup(c => c.GetAllAsync(0, default));
        if (response == "error")
            crafts.ThrowsAsync(new InvalidOperationException("Crafts unavailable"));
        else
            crafts.ReturnsAsync(() => response == "zero" ? [new() { ItemId = stone, CraftCost = 0 }] : []);
        MissingPrice(stone, emptySummary: true);

        var changes = await service.GetChanges(buy, sell);

        changes.Should().Contain(c => c.PriceUnavailable && c.Label.Contains(stone));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SheepUpgradeUsesRarityRecoveredFromPetMetadata(bool onPurchase)
    {
        var buy = CreateAuction("PET_SHEEP", "[Lvl 1] Sheep", tier: Core.Tier.EPIC);
        var sell = CreateAuction(buy.Tag, buy.ItemName, tier: Core.Tier.LEGENDARY);
        var incomplete = onPurchase ? buy : sell;
        incomplete.FlatenedNBT["tier"] = incomplete.Tier.ToString();
        incomplete.Tier = Core.Tier.UNKNOWN;
        sell.End = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000 });

        var changes = await service.GetChanges(buy, sell);

        changes.Should().ContainSingle(c => c.Label == "Kat cost for LEGENDARY" && c.Amount == -49_850);
        changes.Should().ContainSingle(c => c.Label == "Kat materials for LEGENDARY (x2)" && c.Amount == -64_000);
        changes.Should().NotContain(c => c.PriceUnavailable);
    }

    [Test]
    public async Task MissingKatRecipeExcludesProfit()
    {
        var sell = CreateAuction("PET_SHEEP", "[Lvl 1] Sheep", 13_000_000, Core.Tier.LEGENDARY);
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(new List<KatUpgradeResult>());
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>());

        var flip = await IndexAuction(sell);

        flip.Profit.Should().Be(0);
        flip.Flags.Should().HaveFlag(Models.FlipFlags.UncertainCost);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains("LEGENDARY") && c.Label.Contains("price unavailable"));
    }

    [TestCase("PET_ENDERMITE", Core.Tier.COMMON, "END_STONE", "ENDER_STONE", 512, null)]
    [TestCase("PET_SHEEP", Core.Tier.COMMON, "RAW_MUTTON", "MUTTON", 512, "WOOL")]
    [TestCase("PET_SHEEP", Core.Tier.UNCOMMON, "MUTTON", "ENCHANTED_MUTTON", 8, "ENCHANTED_WOOL")]
    [TestCase("PET_SHEEP", Core.Tier.RARE, "MUTTON", "ENCHANTED_MUTTON", 16, "ENCHANTED_WOOL")]
    [TestCase("PET_SHEEP", Core.Tier.EPIC, "MUTTON", "ENCHANTED_MUTTON", 32, "ENCHANTED_WOOL")]
    public async Task KatPricesCorrectEndermiteAndSheepMaterials(string pet, Core.Tier from, string legacyTag, string tag, int count, string wool)
    {
        var target = from + 1;
        var buy = CreateAuction(pet, "[Lvl 1] Pet", tier: from);
        var sell = CreateAuction(pet, "[Lvl 1] Pet", tier: target);
        var recipe = new Crafts.Client.Model.KatUpgradeCost
        {
            BaseRarity = (Crafts.Client.Model.Tier)from, Material = legacyTag, Amount = count,
            Material2 = wool, Amount2 = count
        };
        var offer = new KatUpgradeResult { CoreData = recipe, TargetRarity = (Crafts.Client.Model.Tier)target };
        recipe.GetType().GetProperty(nameof(recipe.ItemTag)).SetValue(recipe, pet);
        typeof(KatUpgradeResult).GetProperty(nameof(KatUpgradeResult.MaterialCost)).SetValue(offer, (wool == null ? 3d : 253d) * count);
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(new List<KatUpgradeResult> { offer });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(legacyTag, null, 0, default)).ReturnsAsync(() => new() { Median = 3 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(tag, null, 0, default)).ReturnsAsync(() => new() { Median = 100 });
        if (wool != null)
            pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(wool, null, 0, default)).ReturnsAsync(() => new() { Median = 250 });
        var expected = -(wool == null ? 100L : 350L) * count;
        var label = $"Kat materials for {target}";

        sell.End = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        var historicalChanges = await service.GetChanges(buy, sell);
        sell.End = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        var currentChanges = await service.GetChanges(buy, sell);
        Assert.Multiple(() =>
        {
            Assert.That(historicalChanges.Single(c => c.Label.StartsWith(label)).Amount, Is.EqualTo(expected), "Historical recipe");
            Assert.That(currentChanges.Single(c => c.Label.StartsWith(label)).Amount, Is.EqualTo(expected), "Live offer");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingMarketPriceUsesAvailableCraftCost(bool itemNotFound)
    {
        var factory = new PriceProviderFactory(playerapi.Object, pricesApi.Object, craftsApi.Object, auctionsApi.Object,
            bazaarApi.Object, NullLogger<PriceProviderFactory>.Instance);
        if (itemNotFound)
            MissingPrice("MUTTON");
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() { new() { ItemId = "MUTTON", CraftCost = 25.75 } });

        var cost = await factory.Create(new Core.SaveAuction()).CostOf("MUTTON", "Kat materials", 16);

        Assert.That(cost.Amount, Is.EqualTo(-412));
        Assert.That(cost.Label, Is.EqualTo("Kat materials"));
    }

    private void MissingPrice(string tag, bool emptySummary = false)
    {
        var request = pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(tag, It.IsAny<Dictionary<string, string>>(), 0, default));
        if (emptySummary)
            request.ReturnsAsync(() => new() { Median = 0 });
        else
            request.ThrowsAsync(new Api.Client.Client.ApiException(404, "item_not_found"));
    }

    [Test]
    public async Task ZeroQuantitySkipsPriceLookups()
    {
        var provider = new PriceProvider(playerapi.Object, pricesApi.Object, new(), auctionsApi.Object, craftsApi.Object,
            new(), NullLogger.Instance);

        var change = await provider.CostOf("ESSENCE_WITHER", "Star upgrade", 0);

        change.PriceUnavailable.Should().BeFalse();
        change.Amount.Should().Be(0);
        playerapi.VerifyNoOtherCalls();
        pricesApi.VerifyNoOtherCalls();
        craftsApi.VerifyNoOtherCalls();
    }

    [TestCase("MUTTON", true)]
    [TestCase("ENCHANTMENT_SHARPNESS_3", false)]
    public async Task EmptyMarketFallbacksDoNotPriceItemsAtZero(string item, bool cached)
    {
        MissingPrice(item, emptySummary: true);
        MissingPrice("ENCHANTMENT_SHARPNESS_1", emptySummary: true);
        var provider = new PriceProvider(playerapi.Object, pricesApi.Object, new(), auctionsApi.Object, craftsApi.Object,
            cached ? new() { [item] = 0 } : new(), NullLogger.Instance);

        var cost = await provider.CostOf(item, "Materials");

        Assert.That(cost.PriceUnavailable, Is.True);
    }

    [Test]
    public async Task EmptyMarketWithFiltersRetriesWithoutFilters()
    {
        MissingPrice("RUNE_HEARTSPLOSION", emptySummary: true);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("RUNE_HEARTSPLOSION", null, 0, default))
            .ReturnsAsync(() => new() { Median = 123 });
        var provider = new PriceProvider(playerapi.Object, pricesApi.Object, new(), auctionsApi.Object, craftsApi.Object,
            new(), NullLogger.Instance);

        var cost = await provider.CostOf("RUNE_HEARTSPLOSION", "Rune", filters: new() { ["RUNE_HEARTSPLOSION"] = "1" });

        Assert.That(cost.Amount, Is.EqualTo(-123));
    }

    [TestCase("future", 0, Models.FlipFlags.UncertainCost)]
    [TestCase("EPIC", 2_608_800, Models.FlipFlags.None)]
    public async Task GiftTalismanChecksPurchaseRarity(string tier, long profit, Models.FlipFlags flags)
    {
        var sell = CreateAuction("PURPLE_GIFT_TALISMAN", highestBidAmount: 13_000_000);

        var flip = await IndexAuction(sell, buyTier: tier);

        flip.Profit.Should().Be(profit);
        flip.Flags.Should().Be(flags);
        flip.ProfitChanges.Any(c => c.Label.Contains("Unknown rarity")).Should().Be(flags == Models.FlipFlags.UncertainCost);
        flip.ProfitChanges.Should().Contain(c => c.Label == "ah tax" && c.Amount == -391_200);
    }

    [TestCase("PURPLE_GIFT_TALISMAN")]
    [TestCase(null)]
    public async Task SkippedUpgradesStillCheckPurchaseAndSale(string tag)
    {
        var buy = CreateAuction(tag);
        buy.Reforge = Core.ItemReferences.Reforge.Unknown;
        var sell = CreateAuction(tag);
        sell.Enchantments.Add(new(Enchant.unknown, 1));

        var changes = await service.GetChanges(buy, sell);

        changes.Should().Contain(c => c.PriceUnavailable && c.Label.Contains("Unknown reforge"));
        changes.Should().Contain(c => c.PriceUnavailable && c.Label.Contains("Unknown enchantment"));
    }

    [TestCase("future", "None", "EPIC", "Unknown reforge")]
    [TestCase("None", "future", "EPIC", "Unknown reforge")]
    [TestCase("None", "None", "future", "Unknown rarity")]
    [TestCase("None", "lively", "EPIC", "LIVING_ALLOY")]
    public async Task UnavailableUpgradeKeepsPurchaseAndExcludesProfit(string buyReforge, string sellReforge, string tier, string warning)
    {
        MissingPrice("LIVING_ALLOY");
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() { new() { ItemId = "LIVING_ALLOY", CraftCost = 0 } });
        var sell = new AuctionJson(NullLogger.Instance).Read($$"""
            {"reforge":"{{sellReforge}}","tier":"{{tier}}","tag":"ROD_OF_LEGENDS","itemName":"Rod",
             "highestBidAmount":13000000,"flatNbt":{"runic_kills":"10"} }
            """);

        var flip = await IndexAuction(sell, buyReforge);

        flip.PurchaseCost.Should().Be(10_000_000);
        flip.Flags.Should().HaveFlag(Models.FlipFlags.UncertainCost);
        flip.Profit.Should().Be(0);
        ProfitMetricProjection.MeasuredProfit(flip).Should().Be(0);
        flip.ProfitChanges.Should().Contain(c => c.Label == "10 Runic mob kills" && c.Amount == -10_000);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains(warning) && c.Label.Contains("price unavailable"));
        if (sellReforge == "lively")
            flip.ProfitChanges.Single(c => c.Label.Contains(warning)).Amount.Should().Be(-25_000);
    }

    [TestCase("reforge")]
    [TestCase("rarity")]
    [TestCase("enchantment")]
    public async Task UndefinedMessagePackEnumExcludesProfit(string field)
    {
        var sell = CreateAuction("ROD_OF_LEGENDS", highestBidAmount: 13_000_000);
        if (field == "reforge")
            sell.Reforge = (Core.ItemReferences.Reforge)9999;
        if (field == "rarity")
            sell.Tier = (Core.Tier)9999;
        if (field == "enchantment")
            sell.Enchantments.Add(new() { Type = (Core.Enchantment.EnchantmentType)9999, Level = 3 });
        var bytes = Core.SerializerFactory.GetSerializer<Core.SaveAuction>().Serialize(sell, default);
        var decoded = Core.SerializerFactory.GetDeserializer<Core.SaveAuction>().Deserialize(bytes, false, default);

        var flip = await IndexAuction(decoded);

        flip.Profit.Should().Be(0);
        flip.Flags.Should().HaveFlag(Models.FlipFlags.UncertainCost);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains("Unknown " + field) && c.Label.Contains("price unavailable"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AvailableCraftCostKeepsProfitMeasured(bool emptySummary)
    {
        MissingPrice("LIVING_ALLOY", emptySummary);
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() { new() { ItemId = "LIVING_ALLOY", CraftCost = 500_000 } });
        var sell = CreateAuction("ROD_OF_LEGENDS", highestBidAmount: 13_000_000);
        sell.Reforge = Core.ItemReferences.Reforge.lively;

        var flip = await IndexAuction(sell);

        flip.Flags.Should().Be(Models.FlipFlags.None);
        ProfitMetricProjection.MeasuredProfit(flip).Should().Be(3_000_000 - 525_000 - 391_200);
    }

    [TestCase(true, 100_000_000, -97_391_200)]
    [TestCase(false, 100_000_000, -97_391_200)]
    [TestCase(false, 0, 0)]
    [TestCase(true, 0, 0)]
    public async Task AddedChimeraRequiresBookPrice(bool nullList, long price, long profit)
    {
        var sell = CreateAuction("HYPERION", highestBidAmount: 13_000_000);
        sell.Enchantments.Add(new(Core.Enchantment.EnchantmentType.ultimate_chimera, 1));
        bazaarApi.Setup(b => b.GetAllPricesAsync(0, default)).ReturnsAsync(() =>
            price == 0 ? [] : [new("ENCHANTMENT_ULTIMATE_CHIMERA_1", price, sellPrice: price)]);

        var flip = await IndexAuction(sell, buyEnchants: nullList ? null : []);

        flip.Profit.Should().Be(profit);
        flip.Flags.Should().Be(price == 0 ? Models.FlipFlags.UncertainCost : Models.FlipFlags.None);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains("ultimate_chimera") && c.Amount == -price);
    }

    [TestCase(Enchant.sharpness, 5)]
    [TestCase(Enchant.aiming, 5)]
    [TestCase(Enchant.angler, 5)]
    [TestCase(Enchant.arcane, 5)]
    [TestCase(Enchant.blessing, 5)]
    [TestCase(Enchant.caster, 5)]
    [TestCase(Enchant.chance, 3)]
    [TestCase(Enchant.dragon_hunter, 5)]
    [TestCase(Enchant.fire_aspect, 2)]
    [TestCase(Enchant.flame, 2)]
    [TestCase(Enchant.frail, 5)]
    [TestCase(Enchant.impaling, 5)]
    [TestCase(Enchant.infinite_quiver, 5)]
    [TestCase(Enchant.knockback, 2)]
    [TestCase(Enchant.looting_new, 5)]
    [TestCase(Enchant.luck_of_the_sea, 5)]
    [TestCase(Enchant.lure, 5)]
    [TestCase(Enchant.magmarizer, 5)]
    [TestCase(Enchant.magnet, 5)]
    [TestCase(Enchant.piercing, 1)]
    [TestCase(Enchant.power, 5)]
    [TestCase(Enchant.punch, 2)]
    [TestCase(Enchant.rainbow, 1)]
    [TestCase(Enchant.scavenger, 3)]
    [TestCase(Enchant.smoldering, 5)]
    [TestCase(Enchant.snipe, 3)]
    [TestCase(Enchant.spiked_hook, 5)]
    public async Task TableEnchantDoesNotRequireBookPrice(Enchant type, byte level)
    {
        var sell = CreateAuction("HYPERION", highestBidAmount: 13_000_000);
        sell.Enchantments.Add(new(type, level));
        bazaarApi.Setup(b => b.GetAllPricesAsync(0, default)).ReturnsAsync(() => []);

        var flip = await IndexAuction(sell);

        flip.Flags.Should().Be(Models.FlipFlags.None);
        flip.Profit.Should().Be(2_608_800);
    }

    [TestCase(Enchant.angler, 5, "2019-07-01", 608_800)]
    [TestCase(Enchant.blessing, 5, "2019-07-01", 608_800)]
    [TestCase(Enchant.caster, 5, "2019-07-01", 608_800)]
    [TestCase(Enchant.angler, 5, "2019-07-02", 2_608_800)]
    [TestCase(Enchant.chance, 3, "2020-12-03", 608_800)]
    [TestCase(Enchant.chance, 3, "2020-12-04", 2_608_800)]
    [TestCase(Enchant.smoldering, 5, "2026-10-10", 608_800)]
    [TestCase(Enchant.smoldering, 1, "2026-11-16", 608_800)]
    [TestCase(Enchant.smoldering, 5, "2026-11-17", 2_608_800)]
    [TestCase(Enchant.smoldering, 6, "2026-11-17", 608_800)]
    [TestCase(Enchant.looting_new, 5, "2026-11-16", 608_800)]
    [TestCase(Enchant.looting_new, 5, "2026-11-17", 2_608_800)]
    [TestCase(Enchant.dragon_hunter, 5, "2025-08-04", 608_800)]
    [TestCase(Enchant.dragon_hunter, 5, "2025-08-05", 2_608_800)]
    [TestCase(Enchant.arcane, 5, "2025-08-04", 608_800)]
    [TestCase(Enchant.arcane, 5, "2025-08-05", 2_608_800)]
    [TestCase(Enchant.impaling, 3, "2025-08-04", 2_608_800)]
    [TestCase(Enchant.impaling, 4, "2025-08-04", 608_800)]
    [TestCase(Enchant.impaling, 5, "2025-08-05", 2_608_800)]
    [TestCase(Enchant.magmarizer, 5, "2026-05-25", 608_800)]
    [TestCase(Enchant.magmarizer, 5, "2026-05-26", 2_608_800)]
    public async Task TableExemptionUsesSaleDate(Enchant type, byte level, string date, long expectedProfit)
    {
        var sell = CreateAuction("HYPERION", highestBidAmount: 13_000_000);
        sell.Enchantments.Add(new(type, level));
        bazaarApi.Setup(b => b.GetAllPricesAsync(0, default)).ReturnsAsync(() =>
            [new($"ENCHANTMENT_{type.ToString().ToUpperInvariant()}_{level}", 0, sellPrice: 2_000_000)]);

        var flip = await IndexAuction(sell, soldAt: DateTime.Parse(date, CultureInfo.InvariantCulture));

        flip.Profit.Should().Be(expectedProfit);
    }

    [TestCase(Enchant.power, 5, 6)]
    [TestCase(Enchant.fire_aspect, 2, 3)]
    [TestCase(Enchant.scavenger, 2, 4)]
    public async Task UpgradeAboveTableLimitChargesPaidBook(Enchant type, byte from, byte to)
    {
        var sell = CreateAuction("HYPERION", highestBidAmount: 13_000_000);
        sell.Enchantments.Add(new(type, to));
        bazaarApi.Setup(b => b.GetAllPricesAsync(0, default)).ReturnsAsync(() =>
            [new($"ENCHANTMENT_{type.ToString().ToUpperInvariant()}_{to}", 0, sellPrice: 1_000_000)]);

        var flip = await IndexAuction(sell, buyEnchants: [new(type, from)]);

        flip.Flags.Should().Be(Models.FlipFlags.None);
        flip.Profit.Should().Be(1_608_800);
    }

    [TestCase(1, 2, false)]
    [TestCase(1, 3, false)]
    [TestCase(1, 3, true)]
    public async Task MissingEnchantUpgradePriceExcludesProfit(byte from, byte to, bool lookupFails)
    {
        const Core.Enchantment.EnchantmentType chimera = Core.Enchantment.EnchantmentType.ultimate_chimera;
        var sell = CreateAuction("HYPERION", highestBidAmount: 13_000_000);
        sell.Enchantments.Add(new(chimera, to));
        var lookup = bazaarApi.Setup(b => b.GetAllPricesAsync(0, default));
        if (lookupFails)
            lookup.ThrowsAsync(new InvalidOperationException("Bazaar unavailable"));
        else
            lookup.ReturnsAsync(() => [new($"ENCHANTMENT_ULTIMATE_CHIMERA_{to}", 0, sellPrice: 100_000_000)]);

        var flip = await IndexAuction(sell, buyEnchants: [new(chimera, from)]);

        flip.Flags.Should().HaveFlag(Models.FlipFlags.UncertainCost);
        flip.Profit.Should().Be(0);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains("price unavailable") && c.Label.Contains("ultimate_chimera"));
    }

    private async Task<PastFlip> IndexAuction(Core.SaveAuction sell, string buyReforge = "None", Dictionary<string, string> buyNbt = null,
        List<Core.Enchantment> buyEnchants = null, DateTime? soldAt = null, string buyTier = "EPIC")
    {
        sell.Uuid = Guid.NewGuid().ToString("N");
        sell.AuctioneerId = Guid.NewGuid().ToString("N");
        sell.End = soldAt ?? new DateTime(2026, 12, 10);
        const string uid = "123456789abc";
        sell.FlatenedNBT["uid"] = uid;
        buyNbt ??= new();
        buyNbt["uid"] = uid;
        var purchase = new ItemSell(uuid: Guid.NewGuid().ToString("N"), itemTag: sell.Tag, buyer: sell.AuctioneerId,
            seller: Guid.NewGuid().ToString("N"), highestBid: 10_000_000, timestamp: sell.End.AddDays(-1));
        var json = JsonConvert.SerializeObject(new
        {
            purchase.Uuid, tag = sell.Tag, sell.ItemName, end = purchase.Timestamp, auctioneerId = purchase.Seller,
            highestBidAmount = purchase.HighestBid, bids = new[] { new { bidder = purchase.Buyer } },
            reforge = buyReforge, tier = buyTier, flatNbt = buyNbt, enchantments = buyEnchants
        });
        auctionsApi.Setup(a => a.ApiAuctionAuctionUuidGetWithHttpInfoAsync(purchase.Uuid, 0, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<ColorSaveAuction>(System.Net.HttpStatusCode.OK, new(), null, json));
        var history = new Dictionary<string, List<ItemSell>> { [uid] = [purchase] };
        auctionsApi.Setup(a => a.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<InventoryBatchLookup>(), 0, default))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Dictionary<string, List<ItemSell>>>(System.Net.HttpStatusCode.OK, null, history));
        var transactions = new Mock<PlayerState.Client.Api.ITransactionApi>();
        transactions.Setup(t => t.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), 0, default)).ReturnsAsync(new Dictionary<string, List<long>>());
        var storage = new Mock<FlipStorageService>(null, null, null);
        var saved = new List<PastFlip>();
        storage.Setup(s => s.SaveFlip(It.IsAny<PastFlip>())).Callback<PastFlip>(saved.Add).Returns(Task.CompletedTask);
        using var activity = new System.Diagnostics.ActivitySource("test");
        var tracker = new TrackerService(null, NullLogger<TrackerService>.Instance, auctionsApi.Object, null, null, service,
            storage.Object, activity, null, null, null, null, transactions.Object, null);

        await tracker.IndexCassandra([sell]);
        return saved.Single();
    }

    [TestCase("TOPAZ_0", "PERFECT", "PERFECT_TOPAZ_GEM", 500_000, false)]
    [TestCase("drill_part_engine", "TEST_ENGINE", "TEST_ENGINE", 9_999, false)]
    [TestCase("drill_part_engine", "TEST_ENGINE", "TEST_ENGINE", 9_999, true)]
    public async Task MissingRemovalPriceKeepsFee(string key, string value, string item, int fee, bool emptySummary)
    {
        MissingPrice(item, emptySummary);

        var flip = await IndexAuction(CreateAuction("DRILL"), buyNbt: new() { [key] = value });

        flip.Flags.Should().HaveFlag(Models.FlipFlags.UncertainCost);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains(item + " price unavailable") && c.Amount == -fee);
        flip.ProfitChanges.Should().Contain(c => c.Label == "ah tax");
    }

    [Test]
    public async Task EmptyMaxLevelPriceDoesNotCreditPetExperience()
    {
        var sell = CreateAuction("PET_BAT", highestBidAmount: 13_000_000);
        sell.FlatenedNBT["exp"] = ProfitChangeService.ExpPetMaxLevel.ToString();
        MissingPrice(sell.Tag, emptySummary: true);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(sell.Tag,
            It.Is<Dictionary<string, string>>(f => f["PetLevel"] == "1"), 0, default))
            .ReturnsAsync(() => new() { Median = 5_000_000 });

        var flip = await IndexAuction(sell);

        flip.Profit.Should().Be(0);
        flip.Flags.Should().HaveFlag(Models.FlipFlags.UncertainCost);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains("PET_BAT price unavailable") && c.Amount == 0);
    }

    [TestCase("1")]
    [TestCase("100")]
    public async Task MissingPetLevelPriceKeepsTax(string missingLevel)
    {
        var sell = CreateAuction("PET_BAT");
        sell.FlatenedNBT["exp"] = "500000";
        SetupPetLevelService();
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(sell.Tag,
            It.Is<Dictionary<string, string>>(f => f["PetLevel"] == missingLevel), 0, default))
            .ThrowsAsync(new Api.Client.Client.ApiException(404, "item_not_found"));

        var flip = await IndexAuction(sell);

        flip.Flags.Should().HaveFlag(Models.FlipFlags.UncertainCost);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains("PET_BAT price unavailable") && c.Amount == 0);
        flip.ProfitChanges.Should().Contain(c => c.Label == "ah tax");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingAttributePricesKeepWarning(bool emptySummary)
    {
        var buy = CreateAuction("AURORA_CHESTPLATE");
        var sell = CreateAuction(buy.Tag);
        buy.FlatenedNBT["mana_pool"] = "2";
        sell.FlatenedNBT["mana_pool"] = "3";
        MissingPrice("ATTRIBUTE_SHARD", emptySummary);
        MissingPrice(sell.Tag, emptySummary);

        var changes = await service.GetChanges(buy, sell);

        changes.Should().Contain(c => c.Label.Contains("mana_pool") && c.Label.Contains("price unavailable"));
    }

    [TestCase("3", "2", 250_000, -250_000)]
    [TestCase("6", "5", 2_000_000, -3_750_000)]
    public async Task AttributeUpgradeUsesAvailableSourceItemPrice(string target, string pricedLevel, long price, long expected)
    {
        var buy = CreateAuction("AURORA_CHESTPLATE");
        var sell = CreateAuction("HOT_AURORA_CHESTPLATE");
        buy.FlatenedNBT["mana_pool"] = "2";
        sell.FlatenedNBT["mana_pool"] = target;
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => []);
        MissingPrice("ATTRIBUTE_SHARD");
        MissingPrice(sell.Tag, emptySummary: true);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(buy.Tag, new() { { "mana_pool", pricedLevel } }, 0, default))
            .ReturnsAsync(() => new() { Median = price });

        var changes = await service.GetChanges(buy, sell);

        changes.Should().Contain(c => c.Label.Contains("mana_pool") && c.Amount == expected && !c.PriceUnavailable);
    }

    [TestCase("mana_pool", "AURORA_CHESTPLATE", "5", -10_000_000)]
    [TestCase("mana_pool", "AURORA_CHESTPLATE", "5", -10_000_000, 20_000_000)]
    [TestCase("mana_pool", "AURORA_CHESTPLATE", "4", -19_000_000, 2_000_000)]
    [TestCase("mana_pool", "ATTRIBUTE_SHARD", "4", -15_000_000)]
    [TestCase("breeze", "HOT_AURORA_CHESTPLATE", "5", -10_000_000)]
    public async Task AttributeUpgradeUsesDestinationCapOnBothSides(string original, string quoteTag, string level, long expected, long sourceFive = 0)
    {
        var buy = CreateAuction("AURORA_CHESTPLATE");
        var sell = CreateAuction("HOT_AURORA_CHESTPLATE");
        buy.FlatenedNBT[original] = level;
        sell.FlatenedNBT["mana_pool"] = "6";
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => []);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(quoteTag, new() { { "mana_pool", "2" } }, 0, default))
            .ReturnsAsync(() => new() { Median = level == "5" ? 3_000_000 : 6_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(sell.Tag, new() { { "mana_pool", "5" } }, 0, default))
            .ReturnsAsync(() => new() { Median = 10_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(buy.Tag, new() { { "mana_pool", "5" } }, 0, default))
            .ReturnsAsync(() => new() { Median = sourceFive });

        var changes = await service.GetChanges(buy, sell);

        changes.Single(c => c.Label == "Cost for mana_pool lvl 6").Amount.Should().Be(expected);
    }

    [TestCase("AURORA_CHESTPLATE", 15_999_999, -23_999_998)]
    [TestCase("AURORA_CHESTPLATE", 16_000_000, -24_000_000)]
    [TestCase("AURORA_CHESTPLATE", 16_000_001, -24_000_000)]
    [TestCase("HOT_AURORA_CHESTPLATE", 15_999_999, -26_999_998)]
    [TestCase("HOT_AURORA_CHESTPLATE", 16_000_000, -27_000_000)]
    [TestCase("HOT_AURORA_CHESTPLATE", 16_000_001, -27_000_000)]
    public async Task AttributeUpgradeIsContinuousAtLevelFiveCap(string sellTag, long destinationFive, long expected)
    {
        var buy = CreateAuction("AURORA_CHESTPLATE");
        var sell = CreateAuction(sellTag);
        buy.FlatenedNBT["mana_pool"] = "4";
        sell.FlatenedNBT["mana_pool"] = "6";
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => []);
        MissingPrice("ATTRIBUTE_SHARD");
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(buy.Tag, new() { { "mana_pool", "2" } }, 0, default))
            .ReturnsAsync(() => new() { Median = 2_000_000 });
        if (buy.Tag != sell.Tag)
            pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(buy.Tag, new() { { "mana_pool", "5" } }, 0, default))
                .ReturnsAsync(() => new() { Median = 10_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(sell.Tag, new() { { "mana_pool", "5" } }, 0, default))
            .ReturnsAsync(() => new() { Median = destinationFive });

        var changes = await service.GetChanges(buy, sell);

        changes.Single(c => c.Label == "Cost for mana_pool lvl 6").Amount.Should().Be(expected);
    }

    [Test]
    public async Task UnknownEnchantKeepsWarning()
    {
        var buy = CreateAuction("ROD_OF_LEGENDS");
        var sell = CreateAuction(buy.Tag);
        sell.Enchantments.Add(new() { Type = Core.Enchantment.EnchantmentType.unknown, Level = 3 });

        var changes = await service.GetChanges(buy, sell);

        changes.Should().Contain(c => c.Label.Contains("Unknown enchantment") && c.Label.Contains("price unavailable"));
    }

    [Test]
    public async Task MissingKatMaterialPriceKeepsOtherCosts()
    {
        var buy = CreateAuction("PET_SHEEP", "[Lvl 1] Sheep", tier: Core.Tier.RARE);
        var sell = CreateAuction("PET_SHEEP", "[Lvl 1] Sheep");
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(new List<KatUpgradeResult>());
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>
        {
            new() { Name = "Sheep", BaseRarity = Crafts.Client.Model.Tier.RARE, Cost = 25_000,
                Material = "UNKNOWN_MATERIAL", Amount = 8, Material2 = "MUTTON", Amount2 = 16 }
        });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("UNKNOWN_MATERIAL", null, 0, default))
            .ThrowsAsync(new Coflnet.Sky.Api.Client.Client.ApiException(404, "{\"slug\":\"item_not_found\"}"));
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("MUTTON", null, 0, default))
            .ReturnsAsync(() => new() { Median = 100 });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Single(c => c.Label == "Kat materials for EPIC (UNKNOWN_MATERIAL price unavailable)").Amount, Is.Zero);
        Assert.That(changes.Single(c => c.Label == "Kat materials for EPIC").Amount, Is.EqualTo(-1_600));
        Assert.That(changes.Single(c => c.Label == "Kat cost for EPIC").Amount, Is.EqualTo(-24_925));
    }

    [Test]
    public async Task KatRecipeIncludesEveryMaterialOnce()
    {
        var buy = CreateAuction("PET_SHEEP", "[Lvl 1] Sheep", tier: Core.Tier.RARE);
        var sell = CreateAuction("PET_SHEEP", "[Lvl 1] Sheep");
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(new List<KatUpgradeResult>());
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>
        {
            new() { Name = "Sheep", BaseRarity = Crafts.Client.Model.Tier.RARE, Cost = 25_000,
                Material = "MUTTON", Amount = 16, Material2 = "ENCHANTED_WOOL", Amount2 = 16 }
        });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ENCHANTED_MUTTON", null, 0, default)).ReturnsAsync(() => new() { Median = 100 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ENCHANTED_WOOL", null, 0, default)).ReturnsAsync(() => new() { Median = 250 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Single(c => c.Label == "Kat materials for EPIC (x2)").Amount, Is.EqualTo(-5_600));
    }

    [Test]
    public async Task BatUpgrade()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_BAT",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.LEGENDARY
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_BAT",
            HighestBidAmount = 200_000_000,
            FlatenedNBT = new(),
            Tier = Core.Tier.MYTHIC
        };
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse("PET_ENDER_DRAGON"));
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>()
        {
            new Crafts.Client.Model.KatUpgradeCost()
            {
                Name = "Bat",
                BaseRarity = Crafts.Client.Model.Tier.LEGENDARY,
                Hours = 168,
                Cost = 125000000,
                Material = "ENCHANTED_HARD_STONE",
                Amount = 64
            }
        });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 1_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Console.WriteLine(JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Count, Is.EqualTo(3), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[0].Amount, Is.EqualTo(-7_001_200));
        Assert.That(changes[1].Amount, Is.EqualTo(-64000000), changes[1].Label);
        Assert.That(changes[2].Label, Is.EqualTo("Kat cost for MYTHIC"));
        Assert.That(changes[2].Amount, Is.EqualTo(-125000000 * 0.997));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-195626200));
    }

    [Test]
    public async Task DropletWispUpgrade()
    {
        // {"enchantments":[],"uuid":"00fdf0dffe0f4f4497b60f12192df007","count":1,"startingBid":18799000,"tag":"PET_DROPLET_WISP","itemName":"[Lvl 25] Droplet Wisp","start":"2023-05-25T20:56:53","end":"2023-05-27T00:48:02","auctioneerId":"92a06abd576c4e56bde3b4298016ec57","profileId":null,"coop":null,"coopMembers":null,"highestBidAmount":18799000,"bids":[{"bidder":"e93dc3450d1f428a9acd60ee768ad750","profileId":"unknown","amount":18799000,"timestamp":"2023-05-27T00:48:02"}],"anvilUses":0,"nbtData":{"data":{"petInfo":"{\"type\":\"DROPLET_WISP\",\"active\":false,\"exp\":15616.0,\"tier\":\"UNCOMMON\",\"hideInfo\":false,\"candyUsed\":0,\"uuid\":\"94b9855c-72d6-4cc0-b046-345863b9ee51\",\"hideRightClick\":false,\"extraData\":{\"blaze_kills\":200500}}","uid":"345863b9ee51"}},"itemCreatedAt":"2023-05-25T16:55:00","reforge":"None","category":"MISC","tier":"UNCOMMON","bin":true,"flatNbt":{"type":"DROPLET_WISP","active":"False","exp":"15616","tier":"UNCOMMON","hideInfo":"False","candyUsed":"0","uuid":"94b9855c-72d6-4cc0-b046-345863b9ee51","hideRightClick":"False","uid":"345863b9ee51","blaze_kills":"200500"}}
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_DROPLET_WISP",
            HighestBidAmount = 1000,
            FlatenedNBT = new() { { "exp", "1" } },
            Tier = Core.Tier.UNCOMMON
        };
        // {"enchantments":[],"uuid":"0d328f25303f49e189805d9507a73ced","count":1,"startingBid":200000000,"tag":"PET_FROST_WISP","itemName":"[Lvl 100] Frost Wisp","start":"2023-07-28T10:53:18","end":"2023-07-28T10:53:54","auctioneerId":"e93dc3450d1f428a9acd60ee768ad750","profileId":null,"coop":null,"coopMembers":null,"highestBidAmount":200000000,"bids":[{"bidder":"75eaf1d0664f49e69d1b61857b864393","profileId":"5fa85f9232b3405f93780fa5e7a0bf31","amount":200000000,"timestamp":"2023-07-28T10:53:58"}],"anvilUses":0,"nbtData":{"data":{"petInfo":"{\"type\":\"FROST_WISP\",\"active\":false,\"exp\":1.2773376E7,\"tier\":\"RARE\",\"hideInfo\":false,\"heldItem\":\"CROCHET_TIGER_PLUSHIE\",\"candyUsed\":0,\"uuid\":\"94b9855c-72d6-4cc0-b046-345863b9ee51\",\"hideRightClick\":false,\"extraData\":{\"blaze_kills\":205712.0}}","uid":"345863b9ee51"}},"itemCreatedAt":"2023-07-27T22:45:00","reforge":"None","category":"MISC","tier":"RARE","bin":true,"flatNbt":{"type":"FROST_WISP","active":"False","exp":"12773376","tier":"RARE","hideInfo":"False","heldItem":"CROCHET_TIGER_PLUSHIE","candyUsed":"0","uuid":"94b9855c-72d6-4cc0-b046-345863b9ee51","hideRightClick":"False","uid":"345863b9ee51","blaze_kills":"205712"}}
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_SUBSERO_WISP",
            HighestBidAmount = 1000,
            FlatenedNBT = new() { { "exp", "2" } },
            Tier = Core.Tier.LEGENDARY
        };
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse("PET_ENDER_DRAGON"));
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>()
        {
            new Crafts.Client.Model.KatUpgradeCost()
            {
                Name = "Droplet Wisp",
                BaseRarity = Crafts.Client.Model.Tier.RARE,
                Hours = 168,
                Cost = 125000000,
                Material = "ENCHANTED_HARD_STONE",
                Amount = 64
            }
        });
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
            new() { ItemId = "UPGRADE_STONE_GLACIAL", CraftCost = 100_000_000},
            new() { ItemId = "UPGRADE_STONE_FROST", CraftCost = 11_500_000},
            new() { ItemId = "UPGRADE_STONE_SUBZERO", CraftCost = 270_000_000}});
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 6_000_000 });
        SetupPetLevelService("PET_SUBSERO_WISP");
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(5));
        Assert.That(changes[1].Amount, Is.EqualTo(-11500000));
        Assert.That(changes[1].Label, Is.EqualTo("Wisp upgrade stone for FROST"));
        Assert.That(changes[4].Label, Is.EqualTo("Exp cost for 9247386 exp"));
    }

    [Test]
    public async Task RecoveredSaleTierIncludesNewTierBoost()
    {
        var sell = CreateAuction("PET_ENDER_DRAGON", highestBidAmount: 400_000_000, tier: (Core.Tier)9999);
        sell.FlatenedNBT["tier"] = "EPIC";
        sell.FlatenedNBT["heldItem"] = "PET_ITEM_TIER_BOOST";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_ITEM_TIER_BOOST", null, 0, default))
            .ReturnsAsync(() => new() { Median = 90_000_000 });

        var flip = await IndexAuction(sell);

        flip.Profit.Should().Be(285_998_800);
        flip.ItemTier.Should().Be(Core.Tier.LEGENDARY);
        flip.Flags.Should().Be(Models.FlipFlags.None);
    }

    [TestCase("PET_SHEEP", "COMMON", Core.Tier.UNCOMMON)]
    [TestCase("PET_SHEEP", "UNCOMMON", Core.Tier.RARE)]
    [TestCase("PET_SHEEP", "RARE", Core.Tier.EPIC)]
    [TestCase("PET_SHEEP", "LEGENDARY", Core.Tier.LEGENDARY)]
    [TestCase("PET_BINGO", "LEGENDARY", Core.Tier.MYTHIC)]
    public void RecoveredBoostedRarityRespectsPetCap(string tag, string tier, Core.Tier expected)
    {
        var pet = CreateAuction(tag, tier: Core.Tier.UNKNOWN);
        pet.FlatenedNBT["tier"] = tier;
        pet.FlatenedNBT["heldItem"] = "PET_ITEM_TIER_BOOST";

        ProfitChangeService.GetValuationWarnings(pet).Should().BeEmpty();
        pet.Tier.Should().Be(expected);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RecoveredPurchaseBoostOnlyChargesBaseKatStep(bool retained)
    {
        var buy = CreateAuction("PET_SHEEP", "[Lvl 1] Sheep", tier: Core.Tier.UNKNOWN);
        buy.FlatenedNBT["tier"] = "RARE";
        buy.FlatenedNBT["heldItem"] = "PET_ITEM_TIER_BOOST";
        var sell = CreateAuction(buy.Tag, buy.ItemName, tier: retained ? Core.Tier.LEGENDARY : Core.Tier.EPIC);
        if (retained)
            sell.FlatenedNBT["heldItem"] = "PET_ITEM_TIER_BOOST";
        sell.End = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000 });

        var changes = await service.GetChanges(buy, sell);

        changes.Where(c => c.Label.StartsWith("Kat cost")).Select(c => c.Label).Should().Equal("Kat cost for EPIC");
        changes.Should().NotContain(c => c.Label == "tier Boost cost" || c.PriceUnavailable);
        buy.Tier.Should().Be(Core.Tier.EPIC);
    }

    [Test]
    public async Task TierBoostDoesNotCountAsWispEvolution()
    {
        var buy = CreateAuction("PET_FROST_WISP", tier: Core.Tier.RARE);
        var sell = CreateAuction(buy.Tag, tier: Core.Tier.EPIC);
        sell.FlatenedNBT["heldItem"] = "PET_ITEM_TIER_BOOST";
        sell.FlatenedNBT["exp"] = "1000";
        SetupPetLevelService(sell.Tag);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 8_000_000 });

        var changes = await service.GetChanges(buy, sell);

        changes.Should().ContainSingle(c => c.Label == "Exp cost for 1000 exp");
        changes.Should().NotContain(c => c.Label.Contains("stone"));
    }

    [Test]
    public async Task TierBoostAddition()
    {
        var buy = CreateAuction("PET_ENDERMAN", "", 1000, Core.Tier.LEGENDARY);
        var sell = CreateAuction("PET_ENDERMAN", "Enderman", 1000, Core.Tier.MYTHIC);
        sell.FlatenedNBT.Add("heldItem", "PET_ITEM_TIER_BOOST");
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 100_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-100001210));
    }

    [Test]
    public async Task TierBoostPlusKatUpgrade()
    {
        var buy = CreateAuction("PET_SCATHA", "", 1000, Core.Tier.RARE);
        var sell = CreateAuction("PET_SCATHA", "Scatha", 10000, Core.Tier.LEGENDARY);
        sell.FlatenedNBT.Add("heldItem", "PET_ITEM_TIER_BOOST");
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse("PET_SCATHA"));
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 100_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(4), JsonConvert.SerializeObject(changes, Formatting.Indented));
    }


    [Test]
    public async Task TierBoostRemoved()
    {
        var buy = CreateAuction("PET_ENDER_DRAGON", "PET_ITEM_TIER_BOOST", 1000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_TIER_BOOST");
        var sell = CreateAuction("PET_ENDER_DRAGON", "", 1000, Core.Tier.LEGENDARY);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 5_000_000 });
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse("PET_ENDER_DRAGON"));

        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(4), JsonConvert.SerializeObject(changes));
        Assert.That(changes.Any(c => c.Label == "Removed PET_ITEM_TIER_BOOST" && c.Amount == 4_950_000), JsonConvert.SerializeObject(changes));
        Assert.That(changes.Any(c => c.Label == "Kat cost for LEGENDARY" && c.Amount == (long)(-40_000_000 * 0.997)), JsonConvert.SerializeObject(changes));
    }

    [Test]
    public async Task PetItemRemoved()
    {
        var buy = CreateAuction("PET_OCELOT", "[Lvl 85] Ocelot", 7000000, Core.Tier.EPIC);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_FORAGING_SKILL_BOOST_EPIC");
        buy.FlatenedNBT.Add("exp", "6454188.694268968");
        
        var sell = CreateAuction("PET_OCELOT", "[Lvl 85] Ocelot", 2560000, Core.Tier.EPIC);
        sell.FlatenedNBT.Add("exp", "6454188.694268968");

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_ITEM_FORAGING_SKILL_BOOST_EPIC", null, 0, default))
            .ReturnsAsync(() => new() { Median = 7_000_000 });

        var changes = await service.GetChanges(buy, sell);
        
        var itemChange = changes.FirstOrDefault(c => c.Label.Contains("Removed PET_ITEM_FORAGING_SKILL_BOOST_EPIC"));
        Assert.That(itemChange, Is.Not.Null, "Expected a change for removing the pet item.");
        var removalCost = 50_000;
        Assert.That(itemChange.Amount, Is.EqualTo(7_000_000 - removalCost));
    }

    [Test]
    public async Task TierBoostRemovedWithRestoredHeldItem_ShouldIncludeTierBoostRemovalAndGoldClawsCost()
    {
        // Buy mirrors https://sky.coflnet.com/api/auction/7df67d6b4471461cba2010fa19eabbe2
        var buy = CreateAuction("PET_ENDER_DRAGON", "[Lvl 100] Ender Dragon", 320_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT.Add("tier", "EPIC");
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_TIER_BOOST");
        buy.FlatenedNBT.Add("heldItemUuid", "44658739-a488-4380-8665-1ec97dbb31c1");
        buy.FlatenedNBT.Add("exp", "26358526.281362496");

        // Sell mirrors https://sky.coflnet.com/api/auction/20feff6831dc48cdbdccd62308701b36
        var sell = CreateAuction("PET_ENDER_DRAGON", "[Lvl 100] Ender Dragon", 516_100_000, Core.Tier.LEGENDARY);
        sell.FlatenedNBT.Add("tier", "LEGENDARY");
        sell.FlatenedNBT.Add("heldItem", "GOLD_CLAWS");
        sell.FlatenedNBT.Add("heldItemUuid", "7f9ac20c-c4db-466f-8c1e-6e02d5016b55");
        sell.FlatenedNBT.Add("exp", "27160695.556221604");

        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.ProfitableCraft>());
        katApi.Setup(k => k.GetAllKatAsync(0, default)).ReturnsAsync(KatResponse("PET_ENDER_DRAGON"));
        katApi.Setup(k => k.GetUpgradeDataAsync(0, default)).ReturnsAsync(new List<Crafts.Client.Model.KatUpgradeCost>()
        {
            new()
            {
                Name = "Ender Dragon",
                BaseRarity = Crafts.Client.Model.Tier.EPIC,
                Hours = 288,
                Cost = 40_000_000,
                Material = "ENCHANTED_EYE_OF_ENDER",
                Amount = 8
            }
        });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 100_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_ITEM_TIER_BOOST", null, 0, default))
            .ReturnsAsync(() => new() { Median = 90_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("GOLD_CLAWS", null, 0, default))
            .ReturnsAsync(() => new() { Median = 6_600_000 });

        var changes = await service.GetChanges(buy, sell);

        var tierBoostRemoval = changes.FirstOrDefault(c => c.Label.Contains("Removed PET_ITEM_TIER_BOOST"));
        Assert.That(tierBoostRemoval, Is.Not.Null, JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(tierBoostRemoval.Amount, Is.GreaterThan(0), JsonConvert.SerializeObject(changes, Formatting.Indented));

        var goldClawsCost = changes.FirstOrDefault(c => c.Label.Contains("GOLD_CLAWS"));
        Assert.That(goldClawsCost, Is.Not.Null, JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(goldClawsCost.Amount, Is.LessThan(0), JsonConvert.SerializeObject(changes, Formatting.Indented));
    }

    [Test]
    public async Task GemRemoved()
    {
        var buy = CreateAuction("DIVAN_CHESTPLATE");
        buy.FlatenedNBT.Add("TOPAZ_0", "PERFECT");
        var sell = CreateAuction("DIVAN_CHESTPLATE");
        var value = Random.Shared.Next(4_000_000, 5_000_000);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PERFECT_TOPAZ_GEM", null, 0, default))
                .ReturnsAsync(() => new() { Median = value });

        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes[1].Label, Is.EqualTo("PERFECT TOPAZ gem removed"));
        Assert.That(changes[1].Amount, Is.EqualTo(value * 98 / 100 - 500_000), "gem removal cost is 500k");
    }
    [Test]
    public async Task GemTypeSwitched()
    {
        var buy = CreateAuction("DIVAN_CHESTPLATE");
        buy.FlatenedNBT.Add("COMBAT_0", "PERFECT");
        buy.FlatenedNBT.Add("COMBAT_0_gem", "JASPER");
        buy.FlatenedNBT.Add("COMBAT_1", "PERFECT");
        buy.FlatenedNBT.Add("COMBAT_1_gem", "JASPER");
        var sell = CreateAuction("DIVAN_CHESTPLATE");
        sell.FlatenedNBT.Add("COMBAT_0", "PERFECT");
        sell.FlatenedNBT.Add("COMBAT_0_gem", "RUBY");
        sell.FlatenedNBT.Add("JASPER_0", "FLAWLESS");
        long value = Random.Shared.Next(34_000_000, 35_000_000);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PERFECT_JASPER_GEM", null, 0, default))
                .ReturnsAsync(() => new() { Median = value });
        var value2 = Random.Shared.Next(9_000_000, 12_000_000);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PERFECT_RUBY_GEM", null, 0, default))
                .ReturnsAsync(() => new() { Median = value2 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("FLAWLESS_JASPER_GEM", null, 0, default))
                .ReturnsAsync(() => new() { Median = value2 / 2 });

        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes[3].Label, Is.EqualTo("PERFECT JASPER gem removed (x2)"));
        Assert.That(changes[3].Amount, Is.EqualTo(((value * 98 / 100) - 500_000) * 2), "gem removal cost is 500k");
        Assert.That(changes[1].Label, Is.EqualTo("PERFECT RUBY gem added"));
        Assert.That(changes[1].Amount, Is.EqualTo(-value2));
        Assert.That(changes.Count, Is.EqualTo(4));
    }

    [Test]
    public async Task TierBoostKeep()
    {
        var buy = CreateAuction("PET_ENDER_DRAGON", "PET_ITEM_TIER_BOOST", 1000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_TIER_BOOST");
        var sell = CreateAuction("PET_ENDER_DRAGON", "PET_ITEM_TIER_BOOST", 1000, Core.Tier.LEGENDARY);
        sell.FlatenedNBT.Add("heldItem", "PET_ITEM_TIER_BOOST");
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(1), JsonConvert.SerializeObject(changes));
    }

    [Test]
    public async Task ReforgeChange()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "FERMENTO_BOOTS",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "FERMENTO_BOOTS",
            HighestBidAmount = 10_000_000,
            Reforge = Core.ItemReferences.Reforge.mossy,
            Tier = Core.Tier.MYTHIC
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 5_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-(5_000_000 + 600_000 + 201200)));
    }
    [Test]
    public async Task AddFullHotFumingPotatoBooks()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "LIVID_DAGGER",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.MYTHIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "LIVID_DAGGER",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new()
                {
                    { "hpc", "15" }
                },
            Tier = Core.Tier.MYTHIC
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("HOT_POTATO_BOOK", null, 0, default))
                .ReturnsAsync(() => new() { Median = 80_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("FUMING_POTATO_BOOK", null, 0, default))
                .ReturnsAsync(() => new() { Median = 1_180_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(3));
        Assert.That(changes[2].Amount, Is.EqualTo(-80_000 * 10));
        Assert.That(changes[1].Amount, Is.EqualTo(-1_180_000 * 5));
    }
    [Test]
    public async Task RuneAdded()
    {
        // {"uuid":"2a4dc80a8b264ff7a322979bf2431151","count":1,"startingBid":0,"tag":"LIVID_DAGGER","itemName":"§6Fabled Livid Dagger §6✪§6✪§6✪","start":"0001-01-01T00:00:00Z","end":"2024-01-05T17:07:52.479Z","auctioneerId":"2b751a1a45f04fa4bd10fcdd8afb79bc","profileId":null,"Coop":null,"CoopMembers":null,"highestBidAmount":10394641,"bids":[{"bidder":"e386a859fedb494681d52370152a0ccb","profileId":"unknown","amount":10394641,"timestamp":"2024-01-05T17:07:52.479Z"}],"anvilUses":0,"enchantments":[{"type":"impaling","level":3},{"type":"luck","level":5},{"type":"critical","level":6},{"type":"ultimate_combo","level":5},{"type":"looting","level":3},{"type":"syphon","level":3},{"type":"ender_slayer","level":5},{"type":"telekinesis","level":1},{"type":"scavenger","level":3},{"type":"fire_aspect","level":2},{"type":"vampirism","level":5},{"type":"giant_killer","level":5},{"type":"venomous","level":5},{"type":"first_strike","level":4},{"type":"thunderlord","level":5},{"type":"sharpness","level":5},{"type":"cubism","level":5},{"type":"lethality","level":5},{"type":"prosecute","level":5}],"nbtData":{"Data":{"hpc":10,"runes":{"SOULTWIST":1},"upgrade_level":3,"uid":"51a63082b961","uuid":"3894dafe-22eb-4379-b062-51a63082b961"}},"itemCreatedAt":"2022-04-21T12:10:00Z","reforge":"Fabled","category":"UNKNOWN","tier":"LEGENDARY","bin":false,"flatNbt":{"hpc":"10","upgrade_level":"3","uid":"51a63082b961","uuid":"3894dafe-22eb-4379-b062-51a63082b961","RUNE_SOULTWIST":"1"}}
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "LIVID_DAGGER",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "LIVID_DAGGER",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new()
                {
                    { "RUNE_SOULTWIST", "1" }
                },
            Tier = Core.Tier.MYTHIC
        };
        var price = Random.Shared.Next(1, 5_000_000);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(
                "RUNE_SOULTWIST",
                It.Is<Dictionary<string, string>>(filters => filters.Count == 1 && filters["RUNE_SOULTWIST"] == "1"),
                0,
                default))
            .ReturnsAsync(() => new() { Median = price });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2));
        Assert.That(changes.Last().Amount, Is.EqualTo(-price));
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("RUNE_SOULTWIST", null, 0, default), Times.Never);
    }
    [TestCase("RUNE_PRIMAL_FEAR", "3", 80_000_000)]
    [TestCase("RUNE_SOULTWIST", "1", 960000000)]
    public async Task HigherLevelUniqueRuneAddedStaysAtlvl3(string runeTag, string ingredientTier, int targetChange)
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "LIVID_DAGGER",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "LIVID_DAGGER",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new()
                {
                    { runeTag, "3" }
                },
            Tier = Core.Tier.MYTHIC
        };
        var price = 80_000_000;
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(
                runeTag,
                It.Is<Dictionary<string, string>>(filters => filters.Count == 1 && filters[runeTag] == ingredientTier),
                0,
                default))
            .ReturnsAsync(() => new() { Median = price });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2));
        Assert.That(changes.Last().Amount, Is.EqualTo(-targetChange));
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync(runeTag, null, 0, default), Times.Never);
    }

    /// <summary>
    /// A tier-three Heartsplosion rune is assembled from twelve tier-one runes.
    /// </summary>
    [Test]
    public async Task HeartsplosionRuneUsesTierOneIngredientPrice()
    {
        // Production auction evidence for tracked flip -1879660086103514038.
        var buy = new Core.SaveAuction
        {
            Uuid = "28f42c93f2ea4415bb2f7fb91ea58354",
            Count = 1,
            StartingBid = 520_000_000,
            HighestBidAmount = 520_000_000,
            Start = DateTime.Parse("2026-08-05T15:08:29Z").ToUniversalTime(),
            End = DateTime.Parse("2026-08-05T15:38:16Z").ToUniversalTime(),
            AuctioneerId = "00000000000000000000000000000001",
            Tag = "HYPERION",
            Reforge = Core.ItemReferences.Reforge.Heroic,
            Category = Core.Category.WEAPON,
            Tier = Core.Tier.MYTHIC,
            Bin = true,
            FlatenedNBT = new()
            {
                { "hpc", "10" },
                { "rarity_upgrades", "1" },
                { "uid", "eab15910cd55" },
                { "upgrade_level", "5" },
                { "uuid", "2a1fb080-22b3-46b9-a304-eab15910cd55" }
            },
            Enchantments = HyperionPurchaseEnchantments()
        };
        var sell = new Core.SaveAuction
        {
            Uuid = "e5ea1b1c4d514e44a38dfc1d96749c9b",
            Count = 1,
            StartingBid = 1_125_000_000,
            HighestBidAmount = 1_125_000_000,
            Start = DateTime.Parse("2026-08-05T17:39:52Z").ToUniversalTime(),
            End = DateTime.Parse("2026-08-05T20:01:09Z").ToUniversalTime(),
            AuctioneerId = "00000000000000000000000000000002",
            Tag = "HYPERION",
            ItemName = "§dHeroic Hyperion §6✪✪✪✪✪§c➌",
            Reforge = Core.ItemReferences.Reforge.Heroic,
            Category = Core.Category.WEAPON,
            Tier = Core.Tier.MYTHIC,
            Bin = true,
            FlatenedNBT = new()
            {
                { "COMBAT_0", "PERFECT" },
                { "COMBAT_0_gem", "SAPPHIRE" },
                { "RUNE_HEARTSPLOSION", "3" },
                { "SAPPHIRE_0", "PERFECT" },
                { "art_of_war_count", "1" },
                { "champion_combat_xp", "3000000" },
                { "hpc", "15" },
                { "rarity_upgrades", "1" },
                { "uid", "eab15910cd55" },
                { "unlocked_slots", "COMBAT_0,SAPPHIRE_0" },
                { "upgrade_level", "8" },
                { "uuid", "2a1fb080-22b3-46b9-a304-eab15910cd55" }
            },
            Enchantments = HyperionSellEnchantments()
        };

        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new());
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 0 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(
                "RUNE_HEARTSPLOSION",
                It.Is<Dictionary<string, string>>(filters => filters.Count == 1 && filters["RUNE_HEARTSPLOSION"] == "1"),
                0,
                default))
            .ReturnsAsync(() => new() { Median = 1_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("RUNE_HEARTSPLOSION", null, 0, default))
            .ReturnsAsync(() => new() { Median = 64_000_000 });

        var changes = await service.GetChanges(buy, sell);
        var runeChange = changes.Single(c => c.Label == "Used 12x RUNE_HEARTSPLOSION to upgraded RUNE_HEARTSPLOSION to 3");

        Assert.That(runeChange.Amount, Is.EqualTo(-12_000_000), JsonConvert.SerializeObject(changes, Formatting.Indented));
    }

    private static List<Core.Enchantment> HyperionPurchaseEnchantments() => new()
    {
        new() { Type = Core.Enchantment.EnchantmentType.venomous, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.sharpness, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.life_steal, Level = 4 },
        new() { Type = Core.Enchantment.EnchantmentType.giant_killer, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.scavenger, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.ultimate_wise, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.smite, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.looting, Level = 4 },
        new() { Type = Core.Enchantment.EnchantmentType.luck, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.critical, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.fire_aspect, Level = 3 },
        new() { Type = Core.Enchantment.EnchantmentType.bane_of_arthropods, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.ender_slayer, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.impaling, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.cleave, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.knockback, Level = 2 },
        new() { Type = Core.Enchantment.EnchantmentType.experience, Level = 3 },
        new() { Type = Core.Enchantment.EnchantmentType.vampirism, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.execute, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.first_strike, Level = 4 },
        new() { Type = Core.Enchantment.EnchantmentType.dragon_hunter, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.thunderlord, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.cubism, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.lethality, Level = 5 }
    };

    private static List<Core.Enchantment> HyperionSellEnchantments() => new()
    {
        new() { Type = Core.Enchantment.EnchantmentType.cleave, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.tabasco, Level = 3 },
        new() { Type = Core.Enchantment.EnchantmentType.titan_killer, Level = 7 },
        new() { Type = Core.Enchantment.EnchantmentType.venomous, Level = 7 },
        new() { Type = Core.Enchantment.EnchantmentType.champion, Level = 10 },
        new() { Type = Core.Enchantment.EnchantmentType.thunderlord, Level = 7 },
        new() { Type = Core.Enchantment.EnchantmentType.dragon_hunter, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.sharpness, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.vampirism, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.scavenger, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.ultimate_wise, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.experience, Level = 4 },
        new() { Type = Core.Enchantment.EnchantmentType.mana_steal, Level = 3 },
        new() { Type = Core.Enchantment.EnchantmentType.lethality, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.looting, Level = 4 },
        new() { Type = Core.Enchantment.EnchantmentType.luck, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.critical, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.fire_aspect, Level = 3 },
        new() { Type = Core.Enchantment.EnchantmentType.ender_slayer, Level = 6 },
        new() { Type = Core.Enchantment.EnchantmentType.impaling, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.smite, Level = 7 },
        new() { Type = Core.Enchantment.EnchantmentType.knockback, Level = 2 },
        new() { Type = Core.Enchantment.EnchantmentType.magmarizer, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.cubism, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.bane_of_arthropods, Level = 7 },
        new() { Type = Core.Enchantment.EnchantmentType.execute, Level = 5 },
        new() { Type = Core.Enchantment.EnchantmentType.first_strike, Level = 4 }
    };

    [Test]
    public async Task AoteReforgeNaming()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "AOTE",
            HighestBidAmount = 1000,
            Reforge = Core.ItemReferences.Reforge.aote_stone,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "AOTE",
            HighestBidAmount = 10_000_000,
            Reforge = Core.ItemReferences.Reforge.warped_on_aote,
            Tier = Core.Tier.MYTHIC
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
                .ReturnsAsync(() => new() { Median = 5_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(1), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-201200));
    }

    [Test]
    public async Task AbilityScrolls()
    {
        // {"enchantments":[],"uuid":"8748045335304745869fa27afd7cf781","count":1,"startingBid":649999979,"tag":"NECRON_HANDLE","itemName":"Necron's Handle","start":"2023-01-20T06:14:58","end":"2023-01-20T06:29:09","auctioneerId":"0ca2593d6806476780068c4e45bd1006","profileId":"aee34ca707784cc0b1506466177ccb19","coopMembers":null,"highestBidAmount":649999979,"bids":[{"bidder":"7c5ff00eb1e04f50acd28554c911dbb4","profileId":"unknown","amount":649999979,"timestamp":"2023-01-20T06:28:37"}],"anvilUses":0,"nbtData":{"data":{"uid":"e5337b00fecb"}},"itemCreatedAt":"2023-01-20T00:43:00","reforge":"None","category":"MISC","tier":"EPIC","bin":true,"flatNbt":{"uid":"e5337b00fecb"}}
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "NECRON_HANDLE",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        // {"enchantments":[],"uuid":"247f6a20f72448369fcd4acd8876d3c7","count":1,"startingBid":1619999000,"tag":"HYPERION","itemName":"Heroic Hyperion ✪✪✪✪✪","start":"2023-01-20T06:30:51","end":"2023-01-20T21:07:09","auctioneerId":"7c5ff00eb1e04f50acd28554c911dbb4","profileId":"81d6550f356d4304815cbd795cd27b3f","coopMembers":null,"highestBidAmount":1619999000,"bids":[{"bidder":"4bbd3840b07d49a78b1c313fd8e63d1c","profileId":"unknown","amount":1619999000,"timestamp":"2023-01-20T21:05:31"}],"anvilUses":0,"nbtData":{"data":{"rarity_upgrades":1,"hpc":15,"upgrade_level":5,"uid":"e5337b00fecb","ability_scroll":["IMPLOSION_SCROLL","SHADOW_WARP_SCROLL","WITHER_SHIELD_SCROLL"]}},"itemCreatedAt":"2023-01-20T00:43:00","reforge":"Heroic","category":"WEAPON","tier":"MYTHIC","bin":true,"flatNbt":{"rarity_upgrades":"1","hpc":"15","upgrade_level":"5","uid":"e5337b00fecb","ability_scroll":"IMPLOSION_SCROLL SHADOW_WARP_SCROLL WITHER_SHIELD_SCROLL"}}
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 1000,
            FlatenedNBT = new()
                {
                    { "ability_scroll", "IMPLOSION_SCROLL SHADOW_WARP_SCROLL WITHER_SHIELD_SCROLL" }
                },
            Tier = Core.Tier.LEGENDARY
        };
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                new() { ItemId = "HYPERION", Ingredients = new() { new() { ItemId = "NECRON_HANDLE", Count = 1 }
                } } });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 200_000_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("HYPERION", It.IsAny<bool?>(), It.IsAny<int>(), default)).ReturnsAsync(() => new() { Tag = "HYPERION", Tier = Items.Client.Model.Tier.LEGENDARY });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(4), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-600001210));
        Assert.That(changes[1].Label, Is.EqualTo("Applied IMPLOSION_SCROLL"));
    }

    [Test]
    public async Task MultiLevelCombineSame()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "MASTER_SKULL_TIER_4",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "MASTER_SKULL_TIER_7",
            HighestBidAmount = 40_000_000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default))
            .ReturnsAsync(() => new() { Median = 5_000_000 });
        craftsApi.Setup(p => p.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                new() { ItemId = "MASTER_SKULL_TIER_6", Ingredients = new() { new() { ItemId = "MASTER_SKULL_TIER_5", Count = 4 } } },
                new() { ItemId = "MASTER_SKULL_TIER_5", Ingredients = new() { new() { ItemId = "MASTER_SKULL_TIER_4", Count = 4 } } },
                new() { ItemId = "MASTER_SKULL_TIER_7", Ingredients = new() { new() { ItemId = "MASTER_SKULL_TIER_6", Count = 4 } } }
            });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("MASTER_SKULL_TIER_7", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "MASTER_SKULL_TIER_7", Tier = Items.Client.Model.Tier.EPIC });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(4), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Any(c => c.Label == "crafting material MASTER_SKULL_TIER_4 x3"), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Any(c => c.Label == "crafting material MASTER_SKULL_TIER_5 x3"), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Any(c => c.Label == "crafting material MASTER_SKULL_TIER_6 x3"), JsonConvert.SerializeObject(changes, Formatting.Indented));
    }

    [Test]
    public async Task RarityUpgrade()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new()
                {
                    { "rarity_upgrades", "1" }
                },
            Tier = Core.Tier.LEGENDARY
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 200_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
    }

    [Test]
    public async Task AppliedSkinToPet()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_BAT",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_BAT",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new()
                {
                    { "skin", "ENDERMITE_DYNAMITE" }
                },
            Tier = Core.Tier.EPIC
        };
        var price = Random.Shared.Next();
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_SKIN_ENDERMITE_DYNAMITE", null, 0, default)).ReturnsAsync(() => new() { Median = price });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Last().Amount, Is.EqualTo(-price));
    }

    [Test]
    public async Task NotAddedEthermerge()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ASPECT_OF_THE_VOID",
            HighestBidAmount = 1000,
            FlatenedNBT = new() { { "ethermerge", "1" } },
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ASPECT_OF_THE_VOID",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() { { "ethermerge", "1" } },
            Tier = Core.Tier.EPIC
        };
        var json = JsonConvert.SerializeObject(buy);
        buy = JsonConvert.DeserializeObject<ApiSaveAuction>(json);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 200_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Console.WriteLine(json);
        Console.WriteLine(JsonConvert.SerializeObject(buy, Formatting.Indented));
        Assert.That(changes.Count, Is.EqualTo(1), JsonConvert.SerializeObject(changes, Formatting.Indented));
    }

    [Test]
    public async Task RecombobulatedPulseRingNeedsNoBottlesForUnchangedCharge()
    {
        var sell = CreateAuction("PULSE_RING", highestBidAmount: 25_000_000, tier: Core.Tier.LEGENDARY);
        sell.FlatenedNBT["thunder_charge"] = "1000000";
        sell.FlatenedNBT["rarity_upgrades"] = "1";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("RECOMBOBULATOR_3000", null, 0, default))
            .ReturnsAsync(() => new() { Median = 8_000_000 });

        var flip = await IndexAuction(sell, buyNbt: new() { ["thunder_charge"] = "1000000" });

        flip.Profit.Should().Be(6_248_800);
        flip.Flags.Should().Be(Models.FlipFlags.None);
        flip.ProfitChanges.Should().NotContain(c => c.Label.Contains("Thunder"));
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("THUNDER_IN_A_BOTTLE", null, 0, default), Times.Never);
    }

    [Test]
    public async Task PulseRingUpgrade()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PULSE_RING",
            HighestBidAmount = 1000,
            FlatenedNBT = new() { { "thunder_charge", "1000000" } },
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PULSE_RING",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() { { "thunder_charge", "5000000" } },
            Tier = Core.Tier.LEGENDARY
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 1_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-80201200));
        Assert.That(changes[1].Label, Is.EqualTo("80x Thunder in a bottle"));
    }

    [Test]
    public async Task PulseRingUpgradeRecombobulatedWithPresentCharge()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PULSE_RING",
            HighestBidAmount = 1000,
            FlatenedNBT = new() { { "rarity_upgrades", "1" }, { "thunder_charge", "550000" } },
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PULSE_RING",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() { { "rarity_upgrades", "1" }, { "thunder_charge", "1000000" } },
            Tier = Core.Tier.LEGENDARY
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 1_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-9201200));
        Assert.That(changes[1].Label, Is.EqualTo("9x Thunder in a bottle"));
    }
    [Test]
    public async Task PulseRingUpgradeFull()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PULSE_RING",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.UNCOMMON
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PULSE_RING",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() { { "thunder_charge", "5000000" } },
            Tier = Core.Tier.MYTHIC
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 1_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-100201200));
        Assert.That(changes[1].Label, Is.EqualTo("100x Thunder in a bottle"));
    }

    [Test]
    public async Task CombinedAttributes()
    {
        var buy = CreateAuction("ATTRIBUTE_SHARD");
        buy.FlatenedNBT["mana_pool"] = "2";
        var sell = CreateAuction("ATTRIBUTE_SHARD");
        sell.FlatenedNBT["mana_pool"] = "3";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { "mana_pool", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 5000 });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result[1].Amount, Is.EqualTo(-5000));
        sell.FlatenedNBT["mana_pool"] = "5";
        result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result[1].Amount, Is.EqualTo(-35000));
    }
    [Test]
    public async Task AddAttributesToCraftFlip()
    {
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                new() { ItemId = "VANQUISHED_GHAST_CLOAK", Ingredients = new() { new() { ItemId = "GHAST_CLOAK", Count = 1 }, new(){ItemId="SILVER_FANG", Count=256} } }
            });
        var buy = CreateAuction("GHAST_CLOAK");
        buy.FlatenedNBT["veteran"] = "1";
        buy.FlatenedNBT["mending"] = "1";
        var sell = CreateAuction("VANQUISHED_GHAST_CLOAK");
        sell.FlatenedNBT["veteran"] = "7";
        sell.FlatenedNBT["mending"] = "7";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { "veteran", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 500000 });
        // issue was caused by no sells for the item with the same attribute making median 0
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("VANQUISHED_GHAST_CLOAK", new() { { "veteran", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 0 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("GHAST_CLOAK", new() { { "veteran", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 200000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { "mending", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 500000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("SILVER_FANG", null, 0, default)).ReturnsAsync(() => new() { Median = 200 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("VANQUISHED_GHAST_CLOAK", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "VANQUISHED_GHAST_CLOAK", Tier = Items.Client.Model.Tier.EPIC });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(4));
        Assert.That(result[2].Amount, Is.EqualTo(-6300000), JsonConvert.SerializeObject(result, Formatting.Indented));
        Assert.That(result[3].Amount, Is.EqualTo(-15750000), "no cheaper median on buy item type");
    }
    [Test]
    public async Task CombineHighLevelAttribut()
    {
        var buy = CreateAuction("AURORA_CHESTPLATE");
        buy.FlatenedNBT["magic_find"] = "4";
        buy.FlatenedNBT["mana_pool"] = "4";
        var sell = CreateAuction("AURORA_CHESTPLATE");
        sell.FlatenedNBT["mana_pool"] = "10";
        sell.FlatenedNBT["magic_find"] = "7";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { "mana_pool", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 2_000_000 });
        // there is no shard for magic find 2
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { "magic_find", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 0 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("AURORA_CHESTPLATE", new() { { "magic_find", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 2_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("AURORA_CHESTPLATE", new() { { "mana_pool", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 5_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("AURORA_CHESTPLATE", new() { { "mana_pool", "5" } }, 0, default)).ReturnsAsync(() => new() { Median = 10_000_000 });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(3));
        Assert.That(result[1].Amount, Is.EqualTo(-315000000));
        Assert.That(result[2].Amount, Is.EqualTo(-56000000));
    }
    [Test]
    public async Task WheelOfFateChangesAttributeType()
    {
        var buy = CreateAuction("MOLTEN_CLOAK");
        buy.FlatenedNBT["blazing_resistance"] = "5";
        buy.FlatenedNBT["breeze"] = "4";
        var sell = new Core.SaveAuction(buy);
        sell.FlatenedNBT = new(){
                {"mana_regeneration","4"},
                {"dominance","5"}
            };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("WHEEL_OF_FATE", null, 0, default)).ReturnsAsync(() => new() { Median = 12_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("MOLTEN_CLOAK", new() { { "mana_regeneration", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 5000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("MOLTEN_CLOAK", new() { { "dominance", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 5000 });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result[1].Amount, Is.EqualTo(-12000000));
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), 0, default), Times.Once);
    }

    [Test]
    public async Task UseShardCostIfCheaper()
    {
        var buy = CreateAuction("GAUNTLET_OF_CONTAGION");
        buy.FlatenedNBT["mana_regeneration"] = "2";
        var sell = CreateAuction("GAUNTLET_OF_CONTAGION");
        sell.FlatenedNBT["mana_regeneration"] = "3";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("GAUNTLET_OF_CONTAGION", new() { { "mana_regeneration", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 13_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { "mana_regeneration", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = 2_000_000 });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result[1].Amount, Is.EqualTo(-2000000));
    }
    [TestCase("5", 3_999_999, 16_000_000, -16_000_000, 0)]
    [TestCase("5", 4_000_000, 16_000_000, -16_000_000, 0)]
    [TestCase("5", 4_000_001, 16_000_000, -16_000_000, 0)]
    [TestCase("3", 3_000_000, 16_000_000, -28_000_000, 0)]
    [TestCase("5", 22_000_000, 14_000_000, -14000000, 5_000_000)]
    [TestCase("4", 63_000_000, 0, -24000000, 2_000_000)]
    public async Task HigherlevelAttributeCheaper(string startLevel, int lvl2Price, int lvl5Price, int target, int shardPrice)
    {
        var buy = CreateAuction("AURORA_CHESTPLATE");
        buy.FlatenedNBT["mana_pool"] = startLevel;
        var sell = CreateAuction("AURORA_CHESTPLATE");
        sell.FlatenedNBT["mana_pool"] = "6";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("AURORA_CHESTPLATE", new() { { "mana_pool", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = lvl2Price });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("AURORA_CHESTPLATE", new() { { "mana_pool", "5" } }, 0, default)).ReturnsAsync(() => new() { Median = lvl5Price });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ATTRIBUTE_SHARD", new() { { "mana_pool", "2" } }, 0, default)).ReturnsAsync(() => new() { Median = shardPrice });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result[1].Amount, Is.EqualTo(target));
    }

    [Test]
    public async Task Enchantments()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.ultimate_wisdom, Level = 5 } },
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new(),
            Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.sharpness, Level = 6 },
                    new(){Type = Core.Enchantment.EnchantmentType.ultimate_wisdom, Level = 5} },
            Tier = Core.Tier.LEGENDARY
        };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default))
            .ReturnsAsync(() => new() { new("ENCHANTMENT_SHARPNESS_6", 3_000_000, sellPrice: 2_000_000) });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-2_201_200));
    }

    [TestCase(2, -1879080000)]
    [TestCase(4, -1010040000)]
    public async Task NoVolumeEnchantFallbackToLvl1(byte startLevel, long loss)
    {
        var buy = CreateAuction("HYPERION");
        buy.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.ultimate_chimera, Level = startLevel } };
        var sell = CreateAuction("HYPERION");
        sell.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.ultimate_chimera, Level = 5 } };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new() {
                new("ENCHANTMENT_ULTIMATE_CHIMERA_1", 130_000_000, sellPrice:132900000),
                new("ENCHANTMENT_ULTIMATE_CHIMERA_2", 0, sellPrice:141_000_000),
                new("ENCHANTMENT_ULTIMATE_CHIMERA_3", 0, sellPrice:44_000_000),
                new("ENCHANTMENT_ULTIMATE_CHIMERA_4", 0, sellPrice:190_000_000),
                new("ENCHANTMENT_ULTIMATE_CHIMERA_5", 0, sellPrice:330_000_000),
                });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result[1].Amount, Is.EqualTo(loss));
    }

    [TestCase(Core.Enchantment.EnchantmentType.ultimate_chimera, 3, 4, "ENCHANTMENT_ULTIMATE_CHIMERA_3")]
    [TestCase(Core.Enchantment.EnchantmentType.ultimate_legion, 4, 5, "ENCHANTMENT_ULTIMATE_LEGION_4")]
    public async Task EnchantmentUpgrade(Core.Enchantment.EnchantmentType type, byte start, byte end, string bazaarItem)
    {
        var buy = CreateAuction("HYPERION");
        buy.Enchantments = new() { new() { Type = type, Level = start },
                new() { Type = Core.Enchantment.EnchantmentType.fire_aspect, Level = 2 } };
        var sell = CreateAuction("HYPERION", highestBidAmount: 10_000_000);
        sell.Enchantments = new() { new() { Type = type, Level = end },
                new() { Type = Core.Enchantment.EnchantmentType.fire_aspect, Level = 3 } };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default))
            .ReturnsAsync(() => new() { new(bazaarItem, 30_000_000, sellPrice: 20_000_000) });

        var changes = await service.GetChanges(buy, sell);

        changes.Count(c => !c.PriceUnavailable).Should().Be(2);
        changes.Should().ContainSingle(c => c.PriceUnavailable && c.Label.Contains("fire_aspect"));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-20_201_200));
    }

    [Test]
    public async Task DivineGiftUpgradeUsesNpcPrice()
    {
        var buy = CreateAuction("HYPERION");
        buy.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.divine_gift, Level = 1 } };
        var sell = CreateAuction("HYPERION");
        sell.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.divine_gift, Level = 3 } };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new() {
            new("ENCHANTMENT_DIVINE_GIFT_1", 25_999_986.4, 32, 5, 16_072_503.3),
            new("ENCHANTMENT_DIVINE_GIFT_2", 75_499_999.6, 18, 18, 40_000_002.1),
            new("ENCHANTMENT_DIVINE_GIFT_3", 104_999_996.3, 12, 1, 95_000_000)
        });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes[1].Amount, Is.EqualTo(-75_000_000));
    }

    private const string ShadowFuryCommonEnchants = "cleave 5,critical 5,cubism 5,ender_slayer 5,execute 5,experience 3,fire_aspect 2,first_strike 5,giant_killer 5,lethality 5,scavenger 3,sharpness 6,smite 6,syphon 4,thunderlord 5,vampirism 5,venomous 5";

    private static List<Core.Enchantment> ParseEnchants(string list)
    {
        return list.Split(',').Select(e => e.Split(' ')).Select(p => new Core.Enchantment()
        {
            Type = Enum.Parse<Enchant>(p[0]),
            Level = byte.Parse(p[1])
        }).ToList();
    }

    private static List<PastFlip.ProfitChange> EnchantChanges(List<PastFlip.ProfitChange> changes)
    {
        return changes.Where(c => c.Label.StartsWith("Enchant") || c.Label.StartsWith("Mined")).ToList();
    }

    /// <summary>
    /// Flip d328116f -> 7e5ddf85: the purchase was stored before looting_new was known, so it reads unknown 5.
    /// That unknown used to hide every new level 5 enchantment, also the 18m Soul Eater that replaced Combo.
    /// </summary>
    [Test]
    public async Task UnknownEnchantOnPurchaseHidesOnlyOneNewEnchantOfItsLevel()
    {
        var buy = CreateAuction("STARRED_SHADOW_FURY", highestBidAmount: 95_000_000);
        buy.Enchantments = ParseEnchants(ShadowFuryCommonEnchants + ",ultimate_combo 5,unknown 5");
        var sell = CreateAuction("STARRED_SHADOW_FURY", highestBidAmount: 300_000_000);
        sell.End = new DateTime(2026, 12, 12, 2, 16, 48, DateTimeKind.Utc);
        sell.Enchantments = ParseEnchants(ShadowFuryCommonEnchants + ",looting_new 5,ultimate_soul_eater 5");
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new() {
            new("ENCHANTMENT_ULTIMATE_SOUL_EATER_5", 20_120_400, sellPrice: 17_895_068.9) });

        var changes = await service.GetChanges(buy, sell);

        EnchantChanges(changes).Should().ContainSingle(JsonConvert.SerializeObject(changes))
            .Which.Should().BeEquivalentTo(new PastFlip.ProfitChange("Enchant ultimate_soul_eater 5", -17_895_068));
    }

    [Test]
    public async Task UnknownEnchantOnPurchaseStillHidesItsSingleMatch()
    {
        var buy = CreateAuction("ATOMSPLIT_KATANA");
        buy.Enchantments = ParseEnchants("impaling 5,unknown 7");
        var sell = CreateAuction("ATOMSPLIT_KATANA");
        sell.Enchantments = ParseEnchants("impaling 5,looting_new 7");
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new() {
            new("ENCHANTMENT_LOOTING_NEW_7", 30_091_621, sellPrice: 29_116_233) });

        var changes = await service.GetChanges(buy, sell);

        EnchantChanges(changes).Should().BeEmpty(JsonConvert.SerializeObject(changes));
    }

    /// <summary>
    /// The unknown can't be sharpness, the purchase already had sharpness, so the cheaper sharpness upgrade stays charged
    /// </summary>
    [Test]
    public async Task UnknownEnchantOnPurchaseIsNotATypeThePurchaseHad()
    {
        var buy = CreateAuction("HYPERION");
        buy.Enchantments = ParseEnchants("sharpness 5,unknown 6");
        var sell = CreateAuction("HYPERION");
        sell.Enchantments = ParseEnchants("sharpness 6,looting_new 6");
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new() {
            new("ENCHANTMENT_SHARPNESS_6", 1_100_000, sellPrice: 1_000_000),
            new("ENCHANTMENT_LOOTING_NEW_6", 2_100_000, sellPrice: 2_000_000) });

        var changes = await service.GetChanges(buy, sell);

        EnchantChanges(changes).Should().ContainSingle(JsonConvert.SerializeObject(changes))
            .Which.Should().BeEquivalentTo(new PastFlip.ProfitChange("Enchant sharpness 6", -1_000_000));
    }

    [Test]
    public async Task UnknownEnchantOnPurchaseDoesNotAbsorbACredit()
    {
        var buy = CreateAuction("PROMISING_SPADE");
        buy.FlatenedNBT["blocksBroken"] = "25000";
        buy.Enchantments = ParseEnchants("unknown 5");
        var sell = CreateAuction("PROMISING_SPADE");
        sell.FlatenedNBT["blocksBroken"] = "20000";
        sell.Enchantments = ParseEnchants("efficiency 5,ultimate_soul_eater 5");
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new() {
            new("ENCHANTMENT_ULTIMATE_SOUL_EATER_5", 20_120_400, sellPrice: 17_895_068.9) });

        var changes = await service.GetChanges(buy, sell);

        EnchantChanges(changes).Should().ContainSingle(JsonConvert.SerializeObject(changes))
            .Which.Should().BeEquivalentTo(new PastFlip.ProfitChange("Mined 5000 blocks", 5000));
    }

    /// <summary>
    /// An unknown the sale still carries is the same enchantment, it can't also stand for a new one
    /// </summary>
    [Test]
    public async Task UnknownEnchantOnBothSidesDoesNotHideANewEnchant()
    {
        var buy = CreateAuction("STARRED_SHADOW_FURY");
        buy.Enchantments = ParseEnchants("unknown 5");
        var sell = CreateAuction("STARRED_SHADOW_FURY");
        sell.Enchantments = ParseEnchants("unknown 5,ultimate_soul_eater 5");
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new() {
            new("ENCHANTMENT_ULTIMATE_SOUL_EATER_5", 20_120_400, sellPrice: 17_895_068.9) });

        var changes = await service.GetChanges(buy, sell);

        EnchantChanges(changes).Should().ContainSingle(JsonConvert.SerializeObject(changes))
            .Which.Should().BeEquivalentTo(new PastFlip.ProfitChange("Enchant ultimate_soul_eater 5", -17_895_068));
    }

    [Test]
    public async Task EnchantUpgradeNonCobineDedication()
    {
        var buy = CreateAuction("HYPERION");
        buy.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.dedication, Level = 3 } };
        var sell = CreateAuction("HYPERION", highestBidAmount: 170_000_000);
        sell.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.dedication, Level = 4 } };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default))
            .ReturnsAsync(() => new() { new("ENCHANTMENT_DEDICATION_3", 3_900_000, sellPrice: 3_000_000),
            new("ENCHANTMENT_DEDICATION_4", 100_000_000, sellPrice: 100_000_000) });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-100_000_000));
    }

    [Test]
    public async Task BazaarLimitEnchantUpgrade()
    {
        var buy = CreateAuction("HYPERION");
        var sell = CreateAuction("HYPERION", highestBidAmount: 10_000_000);
        sell.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.ultimate_chimera, Level = 5 } };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default))
            .ReturnsAsync(() => new() {
                    new("ENCHANTMENT_ULTIMATE_CHIMERA_1", 103_000_000, sellPrice:102_000_000),
                    new("ENCHANTMENT_ULTIMATE_CHIMERA_5", 500_000_000, sellPrice:500_000_000) });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-1632000000));
    }

    [Test]
    public async Task SharpnessUpgradeChargesFullLevelSevenBook()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.sharpness, Level = 6 } },
            Tier = Core.Tier.LEGENDARY
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new(),
            Enchantments = new() {
                    new(){Type = Core.Enchantment.EnchantmentType.sharpness, Level = 7} },
            Tier = Core.Tier.LEGENDARY
        };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new()
        {
            new("ENCHANTMENT_SHARPNESS_6", 1_000_000, sellPrice: 1_000_000),
            new("ENCHANTMENT_SHARPNESS_7", 20_000_000, sellPrice: 20_000_000)
        });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-20_201_200));
    }

    /// <summary>
    /// Some enchants upgrade based on an attribute 
    /// (their value increases nonexponential based on level)
    /// </summary>
    [TestCase(Core.Enchantment.EnchantmentType.hecatomb, 6_000_000, "hecatomb_s_runs", 97, 100, -600000)]
    [TestCase(Core.Enchantment.EnchantmentType.compact, 6_000_000, "compact_blocks", 900_000, 1_000_000, -600000)]
    [TestCase(Core.Enchantment.EnchantmentType.expertise, 6_000_000, "expertise_kills", 10_000, 15_000, -5000000)]
    public async Task LinearEnchantUpgrade(Core.Enchantment.EnchantmentType ench, int bazaarPrice, string attribName, int attrStart, int attrEnd, int expectedDiff)
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "SHADOW_GOGGLES",
            HighestBidAmount = 1000,
            FlatenedNBT = new() { { attribName, attrStart.ToString() } },
            Enchantments = new() {
                    new(){Type = ench, Level = 9},
                },
            Tier = Core.Tier.LEGENDARY
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "SHADOW_GOGGLES",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() { { attribName, attrEnd.ToString() } },
            Enchantments = new() {
                    new(){Type = ench, Level = 10},
                },
            Tier = Core.Tier.LEGENDARY
        };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default))
            .ReturnsAsync(() => new() { new($"ENCHANTMENT_{ench.ToString().ToUpper()}_1", bazaarPrice, sellPrice: bazaarPrice) });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Skip(1).First().Amount, Is.EqualTo(expectedDiff));
    }

    [Test]
    public async Task FieryKuudraCore()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "BURNING_KUUDRA_CORE",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Enchantments = new(),
            Tier = Core.Tier.RARE
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "FIERY_KUUDRA_CORE",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new(),
            Enchantments = new(),
            Tier = Core.Tier.EPIC
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 20_000_000 });
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                new() { ItemId = "FIERY_KUUDRA_CORE", Ingredients = new() {
                    new() { ItemId = "BURNING_KUUDRA_CORE", Count = 4 }
                    }}});
        itemsApi.Setup(i => i.ItemItemTagGetAsync("FIERY_KUUDRA_CORE", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "FIERY_KUUDRA_CORE", Tier = Items.Client.Model.Tier.EPIC });

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-60201200));
    }

    [Test]
    public async Task SosFlareCraft()
    {
        var craftCost = 3_000_000_000 + Random.Shared.Next(0, 100_000_000);
        var ahFees = 135101200;
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "WARNING_FLARE",
            HighestBidAmount = 5_000_000,
            FlatenedNBT = new(),
            Enchantments = new(),
            Tier = Core.Tier.UNCOMMON
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "SOS_FLARE",
            HighestBidAmount = 3_860_000_000,
            FlatenedNBT = new() {
                    {"mana_disintegrator_count", "10"},
                    {"jalapeno_count", "1"}
                },
            Enchantments = new(),
            Tier = Core.Tier.LEGENDARY
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("INFERNO_APEX", null, 0, default)).ReturnsAsync(() => new() { Median = 500_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("WARNING_FLARE", null, 0, default)).ReturnsAsync(() => new() { Median = 5_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("MANA_DISINTEGRATOR", null, 0, default)).ReturnsAsync(() => new() { Median = 100_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("JALAPENO_BOOK", null, 0, default)).ReturnsAsync(() => new() { Median = 3_000_000 });
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                new() { ItemId = "SOS_FLARE", Ingredients = new() {
                    new() { ItemId = "WARNING_FLARE", Count = 1 },
                    new(){ItemId = "INFERNO_APEX", Count = 1},
                    }},
                    new(){ItemId = "INFERNO_APEX", CraftCost = craftCost,
                     Ingredients = new() {
                        new() { ItemId = "INFERNO_VERTEX", Count = 64 }
                    }}});
        itemsApi.Setup(i => i.ItemItemTagGetAsync("SOS_FLARE", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "SOS_FLARE", Tier = Items.Client.Model.Tier.LEGENDARY });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(4), JsonConvert.SerializeObject(changes, Formatting.Indented));
        var upgradeCost = 2_000_000 + 20 * 100_000;
        Assert.That(-changes.Sum(c => c.Amount), Is.EqualTo(craftCost + ahFees + upgradeCost));
    }

    [TestCase(true, 1)]
    [TestCase(false, 2)]
    public async Task StatsBookKeep(bool hadBook, int expectedChangecount)
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ATOMSPLIT_KATANA",
            HighestBidAmount = 5_000_000,
            FlatenedNBT = new() { { "stats_book", "2000" } },
            Enchantments = new(),
            Tier = Core.Tier.LEGENDARY
        };
        if (!hadBook)
            buy.FlatenedNBT.Remove("stats_book");
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ATOMSPLIT_KATANA",
            HighestBidAmount = 13_000_000,
            FlatenedNBT = new() {
                     { "stats_book", "2010" }
                },
            Enchantments = new(),
            Tier = Core.Tier.LEGENDARY
        };
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("BOOK_OF_STATS", null, 0, default)).ReturnsAsync(() => new() { Median = 1_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(expectedChangecount), JsonConvert.SerializeObject(changes));
        if (changes.Count == 2)
            Assert.That(changes[1].Amount, Is.EqualTo(-1_000_000));
    }

    [TestCase(0, 10, 5)]
    [TestCase(5, 10, 5)]
    [TestCase(7, 10, 3)]
    [TestCase(0, 6, 1)]
    public async Task EfficiencyUpgradeSilex(byte startingLevel, byte targetLevel, int count)
    {
        var buy = CreateAuction("DRILL", "drill", 1_000_000);
        var sell = CreateAuction("DRILL", "drill", 100_000_000);
        sell.Enchantments = [new(Enchant.efficiency, targetLevel)];
        if (startingLevel > 0)
            buy.Enchantments = [new(Enchant.efficiency, startingLevel)];
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new()
        {
            new("SIL_EX", 17_000_000, sellPrice: 16_000_000),
            new("ENCHANTMENT_EFFICIENCY_5", 100_000, sellPrice: 90_000)
        });

        var change = EnchantChanges(await service.GetChanges(buy, sell)).Single();
        change.Amount.Should().Be(-16_000_000 * count);
        change.Label.Should().Be($"Enchant efficiency from {Math.Max(5, (int)startingLevel)} to {targetLevel}");
    }

    [TestCase(0, 2_100_000)]
    [TestCase(5, 2_000_000)]
    [TestCase(6, 1_600_000)]
    [TestCase(5, 0, false)]
    public async Task TurboUpgradeChargesOnlyRequiredSteps(byte start, int cost, bool hasGourd = true)
    {
        var buy = CreateAuction("HOE");
        if (start > 0)
            buy.Enchantments = [new(Enchant.turbo_wheat, start)];
        var sell = CreateAuction("HOE");
        sell.Enchantments = [new(Enchant.turbo_wheat, 7)];
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new()
        {
            new("ENCHANTMENT_TURBO_WHEAT_5", 100_000, sellPrice: 100_000),
            new("TURBO_GOURD", 400_000, sellPrice: hasGourd ? 400_000 : 0),
            new("ENCHANTED_TURBO_GOURD", 1_600_000, sellPrice: 1_600_000)
        });

        var change = EnchantChanges(await service.GetChanges(buy, sell)).Single();
        change.PriceUnavailable.Should().Be(!hasGourd);
        change.Amount.Should().Be(-cost);
    }

    [Test]
    public async Task GoldenBountyScavengerUpgrade()
    {
        var buy = CreateAuction("DRILL", "drill", 1_000_000);
        var sell = CreateAuction("DRILL", "drill", 100_000_000);
        sell.Enchantments = new(){
                    new() { Type = Core.Enchantment.EnchantmentType.scavenger, Level = 6  }};
        buy.Enchantments = new() { new() { Type = Core.Enchantment.EnchantmentType.scavenger, Level = 5 } };
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default))
            .ReturnsAsync(() => new() { new("GOLDEN_BOUNTY", 27_000_000, sellPrice: 26_000_000) });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-29501200));
        Assert.That(changes[1].Label, Is.EqualTo("Enchant scavenger from 5 to 6"));
    }

    [Test]
    public async Task AdditionalMiddasCoins()
    {
        var buy = CreateAuction("STARRED_MIDAS_STAFF", "staff", 100_000_000);
        var sell = CreateAuction("STARRED_MIDAS_STAFF", "staff", 500_000_000);
        sell.FlatenedNBT["additional_coins"] = "206660000";
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default))
            .ReturnsAsync(() => new() { new("STOCK_OF_STONKS", 3_000_000, sellPrice: 3_000_000) });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("STOCK_OF_STONKS", null, 0, default)).ReturnsAsync(() => new() { Median = 3_000_000 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(3), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-233161200));
        Assert.That(changes[1].Label, Is.EqualTo("Additional coins"));
        Assert.That(changes[2].Label, Is.EqualTo("Stock of Stonks"));
    }

    [Test]
    public async Task OnlyRemovingDrillPartsOnce()
    {
        var buy = CreateAuction("DRILL", "drill", 1_000_000);
        var sell = CreateAuction("DRILL", "drill", 100_000_000);
        sell.FlatenedNBT["drill_part_engine"] = "amber_polished_drill_engine";
        SetupItemPrice(5_000_000);
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-5000000));
    }

    [Test]
    public async Task DrillPartAliasesAreNotDoubleCounted()
    {
        var buy = CreateAuction("DRILL", "drill", 1_000_000);
        var sell = CreateAuction("DRILL", "drill", 100_000_000);
        sell.FlatenedNBT["drill_part_engine"] = "mithril_drill_engine";
        sell.FlatenedNBT["engine.id"] = "MITHRIL_DRILL_ENGINE";
        SetupItemPrice(5_000_000);

        var changes = await service.GetChanges(buy, sell);

        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        changes.Should().NotContain(c => c.Label.Contains("engine.id"));
        Assert.That(changes[1].Label, Is.EqualTo("mithril_drill_engine drill_part_engine added"));
        Assert.That(changes[1].Amount, Is.EqualTo(-5_000_000));
    }

    [Test]
    public async Task AddedMasterStars()
    {
        var tag = "HYPERION";
        (var buy, var sell) = SetupStarsFlip(tag);
        Mock<IPricesApi> pricesApi = SetupItemPrice(10_000_000);
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(7), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-32084266200));
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("FOURTH_MASTER_STAR", null, 0, default), Times.Once);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("THIRD_MASTER_STAR", null, 0, default), Times.Once);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("SECOND_MASTER_STAR", null, 0, default), Times.Once);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("FIRST_MASTER_STAR", null, 0, default), Times.Once);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("THE_ART_OF_WAR", null, 0, default), Times.Once);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_WITHER", null, 0, default), Times.Exactly(1));

        Assert.That(changes[1].Label, Is.EqualTo("WITHER essence x3200 to add 4 stars"));
        Assert.That(changes[4].Label, Is.EqualTo("SECOND_MASTER_STARx1 for star"));
    }
    [Test]
    public async Task AddedMasterStarsCrimson()
    {
        (var buy, var sell) = SetupStarsFlip("TERROR_HELMET");
        Mock<IPricesApi> pricesApi = SetupItemPrice(2_000_000);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default)).ReturnsAsync(() => new() { Median = 2200 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(5), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-47223200));
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("FOURTH_MASTER_STAR", null, 0, default), Times.Never);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("THE_ART_OF_WAR", null, 0, default), Times.Once);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default), Times.Exactly(1));

        Assert.That(changes[1].Label, Is.EqualTo("CRIMSON essence x435 to add 8 stars"));
        Assert.That(changes[3].Label, Is.EqualTo("HEAVY_PEARLx3 for star"));
    }


    [Test]
    public async Task KuudraTransferTypeChange()
    {
        Mock<IPricesApi> pricesApi = SetupItemPrice(200_000);
        var buy = CreateAuction("HOT_TERROR_LEGGINGS", "Ancient Hot Terror Leggings ✪✪✪✪✪", 15_000_000);
        var sell = CreateAuction("HOT_CRIMSON_LEGGINGS", "Ancient Hot Crimson Leggings ✪✪✪✪✪", 20_000_000);
        var changes = await service.GetChanges(buy, sell);
        changes.Count.Should().Be(3, "ah fees and transfer cost");
        changes[1].Amount.Should().Be(-100000, "transfer cost");
        changes[2].Amount.Should().Be(-200000, "piece cost");
    }
    /// <summary>
    /// Hellfire rod doesn't use master stars to upgrade
    /// </summary>
    /// <returns></returns>
    [Test]
    public async Task AddedMasterStarsHellFireRod()
    {
        (var buy, var sell) = SetupStarsFlip("HELLFIRE_ROD");
        Mock<IPricesApi> pricesApi = SetupItemPrice(2_000_000);
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default)).ReturnsAsync(() => new() { Median = 2200 });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(21), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-1417834200));
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("FOURTH_MASTER_STAR", null, 0, default), Times.Never);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("THE_ART_OF_WAR", null, 0, default), Times.Once);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default), Times.Exactly(1));

        Assert.That(changes[1].Label, Is.EqualTo("CRIMSON essence x3440 to add 8 stars"));
        Assert.That(changes[3].Label, Is.EqualTo("MAGMA_FISH_SILVERx2 for star"));
    }

    private static (Core.SaveAuction buy, Core.SaveAuction sell) SetupStarsFlip(string tag)
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = tag,
            HighestBidAmount = 879_000_000,
            FlatenedNBT = new(){
                    {"upgrade_level", "1"}},
            Enchantments = new(),
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = tag,
            HighestBidAmount = 979_000_000,
            FlatenedNBT = new() {
                    {"upgrade_level", "9"},
                    {"art_of_war_count", "1"}
                },
            Enchantments = new(),
            Tier = Core.Tier.LEGENDARY
        };
        return (buy, sell);
    }

    [Test]
    public async Task OldStarStart()
    {
        var buy = CreateAuction("HYPERION", "Hyperion", 879_000_000);
        buy.FlatenedNBT["dungeon_item_level"] = "4";
        var sell = CreateAuction("HYPERION", "Hyperion", 979_000_000);
        sell.FlatenedNBT["upgrade_level"] = "5";
        sell.FlatenedNBT["dungeon_item_level"] = "4";
        SetupItemPrice(10_000_000);
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), "dungeon item level used as start");

    }

    private Mock<IPricesApi> SetupItemPrice(int price)
    {
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = price });
        return pricesApi;
    }
    [Test]
    public async Task RemovedHookPartHasRemovalFee()
    {
        var buy = CreateAuction("PITCHIN_HELLFIRE_ROD", "rod", 1_000_000);
        var sell = CreateAuction("PITCHIN_HELLFIRE_ROD", "rod", 100_000_000);
        buy.FlatenedNBT["hook.part"] = "hotspot_hook";
        SetupItemPrice(1_000_000);
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(1_000_000 * 98 / 100 - 5000));
        Assert.That(changes[1].Label, Is.EqualTo("hotspot_hook hook.part removed"));
    }

    [Test]
    public async Task PromisingShovelSelfUpgradesEnchants()
    {
        var buy = CreateAuction("PROMISING_SPADE", "Promising Shovel", 10_000);
        buy.FlatenedNBT["blocksBroken"] = "5";
        var sell = CreateAuction("PROMISING_SPADE", "Promising Shovel", 100_000);
        sell.FlatenedNBT["blocksBroken"] = "20001";
        sell.Enchantments.Add(new() { Type = Core.Enchantment.EnchantmentType.efficiency, Level = 10 });
        SetupItemPrice(500_000);
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-19995));
    }

    [Test]
    public async Task AddedExp()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_BAT",
            HighestBidAmount = 5_000_000,
            FlatenedNBT = new(){
                        {"exp", "500000"}},
            Enchantments = new(),
            ItemName = "[Lvl 30] Bat",
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_BAT",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() {
                        {"exp", "1000000.1"}
                    },
            Enchantments = new(),
            ItemName = "[Lvl 60] Bat",
            Tier = Core.Tier.EPIC
        };
        SetupPetLevelService();
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-398413));
    }
    [Test]
    public async Task KeepExp()
    {
        /*
        "flatNbt": {
    "type": "SKELETON",
    "active": "False",
    "exp": "5231125.526989745",
    "tier": "LEGENDARY",
    "hideInfo": "False",
    "heldItem": "DWARF_TURTLE_SHELMET",
    "candyUsed": "0",
    "uniqueId": "effdd5de-d6ae-45aa-94b2-6d950b9d097f",
    "hideRightClick": "False",
    "noMove": "False",
    "uid": "c5229265c806",
    "uuid": "dae5b255-b0ae-4814-8301-c5229265c806"
  }
  */
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_SKELETON",
            HighestBidAmount = 5_000_000,
            FlatenedNBT = new(){
                        {"exp", "5231125.526989745"},
                        {"heldItem", "DWARF_TURTLE_SHELMET"},
                        {"candyUsed", "0"},
                        {"uniqueId", "effdd5de-d6ae-45aa-94b2-6d950b9d097f"},
                        {"uid", "c5229265c806"},
                        {"uuid", "dae5b255-b0ae-4814-8301-c5229265c806"} },
            Enchantments = new(),
            ItemName = "[Lvl 78] Skeleton",
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_SKELETON",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() {
                        {"exp", "5231125.526989745"},
                        {"heldItem", "DWARF_TURTLE_SHELMET"},
                        {"candyUsed", "0"},
                    },
            Enchantments = new(),
            ItemName = "[Lvl 78] Skeleton",
            Tier = Core.Tier.EPIC
        };
        SetupPetLevelService();
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(1), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-201200));
    }
    [Test]
    public async Task SubzeroWispUpgradeWithHypergolicGabagool()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_SUBZERO_WISP",
            HighestBidAmount = 5_000_000,
            FlatenedNBT = new(){
                        {"exp", "0"}},
            Enchantments = new(),
            ItemName = "Subzero Wisp",
            Tier = Core.Tier.LEGENDARY
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "PET_SUBZERO_WISP",
            HighestBidAmount = 10_000_000,
            FlatenedNBT = new() {
                        {"exp", "30088396.8"}
                    },
            Enchantments = new(),
            ItemName = "Subzero Wisp",
            Tier = Core.Tier.LEGENDARY
        };
        SetupPetLevelService("PET_SUBZERO_WISP",
            pricesApi => pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("HYPERGOLIC_GABAGOOL", null, 0, default)).ReturnsAsync(() => new() { Median = 8_000_000 })
            , 800_000_000);
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-50907660));
    }

    [Test]
    public async Task RunicKillsUpgrade()
    {
        var buy = CreateAuction("RUNEBOOK", "Runebook", 15_000_000, Core.Tier.COMMON);
        var sell = CreateAuction("RUNEBOOK", "Runebook", 100_000_000, Core.Tier.LEGENDARY);
        sell.FlatenedNBT["runic_kills"] = "1032";
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-1000000));
    }
    [Test]
    public async Task AddedExpOverLvl100()
    {
        var buy = CreateAuction("PET_BAT", "[Lvl 30] Bat", 5_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT["exp"] = "125996318";
        var sell = CreateAuction("PET_BAT", "[Lvl 60] Bat", 10_000_000, Core.Tier.LEGENDARY);
        sell.FlatenedNBT["exp"] = "128176815.6";
        SetupPetLevelService();
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(1), JsonConvert.SerializeObject(changes, Formatting.Indented));
    }
    [Test]
    public async Task AddedExpOverLvl100GoldenDragon()
    {
        var buy = CreateAuction("PET_GOLDEN_DRAGON", "[Lvl 102] Golden Dragon", 5_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT["exp"] = "25360717.32";
        var sell = CreateAuction("PET_GOLDEN_DRAGON", "[Lvl 103] Golden Dragon", 10_000_000, Core.Tier.LEGENDARY);
        sell.FlatenedNBT["exp"] = "29095472.42";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_GOLDEN_DRAGON", new() { { "PetLevel", "1" }, { "Rarity", "LEGENDARY" } }, 0, default)).ReturnsAsync(() => new() { Median = 600_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_GOLDEN_DRAGON", new() { { "PetLevel", "200" }, { "Rarity", "LEGENDARY" }, { "PetItem", "NOT_TIER_BOOST" } }, 0, default)).ReturnsAsync(() => new() { Median = 1200_000_000 });
        var changes = await service.GetChanges(buy, sell);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("PET_GOLDEN_DRAGON", new() { { "PetLevel", "200" }, { "Rarity", "LEGENDARY" }, { "PetItem", "NOT_TIER_BOOST" } }, 0, default), Times.Once);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-10657764));
    }
    [Test]
    public async Task CrimsonToAuroraGodroll()
    {
        var buy = CreateAuction("CRIMSON_CHESTPLATE", "Crimson Chestplate", 20_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT["mana_pool"] = "7";
        buy.FlatenedNBT["mana_regeneration"] = "5";
        var sell = CreateAuction("AURORA_CHESTPLATE", "Loving Aurora Chestplate ✪✪✪✪✪", 200_000_000, Core.Tier.LEGENDARY);
        sell.FlatenedNBT["mana_pool"] = "7";
        sell.FlatenedNBT["mana_regeneration"] = "7";
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("AURORA_CHESTPLATE", new() { { "mana_pool", "1-7" }, { "mana_regeneration", "1-7" } }, 0, default)).ReturnsAsync(() => new() { Median = 160_000_000 });
        var changes = await service.GetChanges(buy, sell);
        pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("AURORA_CHESTPLATE", new() { { "mana_pool", "1-7" }, { "mana_regeneration", "1-7" } }, 0, default), Times.Once);
        Assert.That(changes.Count, Is.EqualTo(3), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-160000000));
        Assert.That(changes[1].Label, Is.EqualTo("Aurora Chestplate godroll"));
    }

    [Test]
    public async Task MultiLevelCraft()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "NECRON_HANDLE",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.LEGENDARY
        };
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                    new() { ItemId = "HYPERION", Ingredients = new() {
                        new() { ItemId = "MadeUpForDepth", Count = 1 },
                        new() { ItemId = "GIANT_FRAGMENT_LASER", Count = 8}}},
                    new() { ItemId = "MadeUpForDepth", Ingredients = new() {
                        new() { ItemId = "NECRON_BLADE", Count = 1 },
                        new() { ItemId = "INCLUDE", Count = 10 }}},
                    new() { ItemId = "GIANT_FRAGMENT_LASER", Ingredients = new() {
                        new() { ItemId = "SHOULDNOTINCLUDE", Count = 10 }}},
                    new() { ItemId = "NECRON_BLADE", Ingredients = new() {
                        new() { ItemId = "NECRON_HANDLE", Count = 1 },
                        new() { ItemId = "WITHER_CATALYST", Count = 24}} }
                     });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 1_000_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("HYPERION", It.IsAny<bool?>(), It.IsAny<int>(), default)).ReturnsAsync(() => new() { Tag = "HYPERION", Tier = Items.Client.Model.Tier.LEGENDARY });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(4), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Label, Is.EqualTo("crafting material GIANT_FRAGMENT_LASER x8"));
        Assert.That(changes[1].Amount, Is.EqualTo(-8_000_000));
        Assert.That(changes[2].Label, Is.EqualTo("crafting material INCLUDE x10"));
        Assert.That(changes[2].Amount, Is.EqualTo(-10_000_000));
        Assert.That(changes[3].Label, Is.EqualTo("crafting material WITHER_CATALYST x24"));
        Assert.That(changes[3].Amount, Is.EqualTo(-24_000_000));
        Assert.That(changes.Sum(c => c.Amount), Is.EqualTo(-42001210));
    }

    [TestCase(false, 4_500_000_000)]
    [TestCase(true, 4_500_000_000)]
    [TestCase(true, 0)]
    public async Task ChocolateUpgrade(bool missingStick, long chocolate)
    {
        var buy = CreateAuction("GANACHE_CHOCOLATE_SLAB", "Slab", 20_000_000, Core.Tier.EPIC);
        var sell = CreateAuction("PRESTIGE_CHOCOLATE_REALM", "Realm", 80000000, Core.Tier.LEGENDARY);
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                    new() { ItemId = "PRESTIGE_CHOCOLATE_REALM", Ingredients = new() {
                        new() { ItemId = "GANACHE_CHOCOLATE_SLAB", Count = 4 },
                        new() { ItemId = "SKYBLOCK_CHOCOLATE", Count = chocolate }}}
                    });
        if (missingStick)
            MissingPrice("NIBBLE_CHOCOLATE_STICK");
        else
            pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("NIBBLE_CHOCOLATE_STICK", null, 0, default)).ReturnsAsync(() => new() { Median = 220_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("PRESTIGE_CHOCOLATE_REALM", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "PRESTIGE_CHOCOLATE_REALM", Tier = Items.Client.Model.Tier.LEGENDARY });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(chocolate == 0 ? 2 : 3), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Label, Does.Contain("GANACHE_CHOCOLATE_SLAB price unavailable"));
        if (chocolate == 0)
            pricesApi.Verify(p => p.ApiItemPriceItemTagGetAsync("NIBBLE_CHOCOLATE_STICK", null, 0, default), Times.Never);
        else if (missingStick)
            Assert.That(changes[2].Label, Does.Contain("NIBBLE_CHOCOLATE_STICK price unavailable"));
        else
            Assert.That(changes[2].Amount, Is.EqualTo(-3_960_000));
    }

    [TestCase(null, "magic_find", "TALISMAN_ENRICHMENT_MAGIC_FIND")]
    [TestCase("magic_find", "magic_find", null)]
    [TestCase("magic_fin", "magic_find", "TALISMAN_ENRICHMENT_SWAPPER")]
    public async Task EnrichmentAdded(string present, string property, string itemname)
    {
        var buy = CreateAuction("WITHER_RELIC");
        if (present != null)
            buy.FlatenedNBT["talisman_enrichment"] = present;
        var sell = CreateAuction("WITHER_RELIC");
        sell.FlatenedNBT["talisman_enrichment"] = property;
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(itemname, null, 0, default)).ReturnsAsync(() => new() { Median = 1_000_000 });
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(itemname == null ? 1 : 2));
        if (itemname != null)
            Assert.That(result[1].Amount, Is.EqualTo(-1000000));
    }

    [Test]
    public async Task CapturcedMasterCryptTankZombie()
    {
        var buy = CreateAuction("SWORD");
        var sell = CreateAuction("SWORD");
        sell.FlatenedNBT["MASTER_CRYPT_TANK_ZOMBIE_70"] = "5";
        var result = await service.GetChanges(buy, sell);
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result[1].Amount, Is.EqualTo(-500000));
    }

    [Test]
    public async Task MultiLevelCraftOriginal()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "NECRON_HANDLE",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.EPIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "HYPERION",
            HighestBidAmount = 1000,
            FlatenedNBT = new(),
            Tier = Core.Tier.LEGENDARY
        };
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                    new() { ItemId = "HYPERION", Ingredients = new() {
                        new() { ItemId = "NECRON_BLADE", Count = 1 },
                        new() { ItemId = "WITHER_CATALYST", Count = 10 }}},
                    new() { ItemId = "NECRON_BLADE", Ingredients = new() {
                        new() { ItemId = "NECRON_HANDLE", Count = 1 },
                        new() { ItemId = "WITHER_CATALYST", Count = 24}} }
                     });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), null, 0, default)).ReturnsAsync(() => new() { Median = 1_000_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("HYPERION", It.IsAny<bool?>(), It.IsAny<int>(), default)).ReturnsAsync(() => new() { Tag = "HYPERION", Tier = Items.Client.Model.Tier.LEGENDARY });
        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(3), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Label, Is.EqualTo("crafting material WITHER_CATALYST x10"));
    }
    [Test]
    public async Task ChecksPlayerPurchase()
    {
        var flipperId = Guid.NewGuid().ToString("N");
        var buy = CreateAuction("INTIMIDATION_ARTIFACT", "Slab", 5_000_000, Core.Tier.EPIC);
        var sell = CreateAuction("INTIMIDATION_RELIC", "Realm", 45_000_000, Core.Tier.LEGENDARY);
        sell.AuctioneerId = flipperId;
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new() {
                    new() { ItemId = "INTIMIDATION_RELIC", Ingredients = new() {
                        new() { ItemId = "INTIMIDATION_ARTIFACT", Count = 1 },
                        new() { ItemId = "SCARE_FRAGMENT", Count = 8 }}}
                    });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("SCARE_FRAGMENT", null, 0, default)).ReturnsAsync(() => new() { Median = 4_220_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("INTIMIDATION_RELIC", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "INTIMIDATION_RELIC", Tier = Items.Client.Model.Tier.LEGENDARY });
        playerapi.Setup(p => p.ApiPlayerPlayerUuidBidsGetAsync(flipperId, 0, It.IsAny<Dictionary<string, string>>(), 0, default))
            .ReturnsAsync(() => [new BidResult(5_000_000, buy.Uuid, 5_000_000, buy.ItemName, buy.Tag, DateTime.UtcNow, 5_000_000, true)]);
        auctionsApi.Setup(a => a.ApiAuctionAuctionUuidGetAsync(buy.Uuid, 0, default))
            .ReturnsAsync(() => new ColorSaveAuction(
                enchantments: null,
                uuid: buy.Uuid,
                count: 8,
                startingBid: 5_000_000,
                tag: buy.Tag,
                itemName: buy.ItemName,
                start: DateTime.UtcNow.AddDays(-1),
                end: DateTime.UtcNow,
                auctioneerId: flipperId,
                profileId: Guid.Empty.ToString("N"),
                coop: null,
                coopMembers: null,
                highestBidAmount: 5_000_000,
                bids: null,
                anvilUses: 0,
                nbtData: null,
                itemCreatedAt: DateTime.UtcNow.AddDays(-2),
                reforge: Coflnet.Sky.Api.Client.Model.Reforge.None,
                category: Coflnet.Sky.Api.Client.Model.Category.UNKNOWN,
                tier: Coflnet.Sky.Api.Client.Model.Tier.EPIC,
                bin: true,
                flatNbt: new Dictionary<string, string>()));

        var changes = await service.GetChanges(buy, sell);
        Assert.That(changes.Count, Is.EqualTo(2), JsonConvert.SerializeObject(changes, Formatting.Indented));
        Assert.That(changes[1].Amount, Is.EqualTo(-5_000_000));
    }

    private void SetupPetLevelService(string petType = "PET_BAT", Action<Mock<IPricesApi>> setup = null, int lvl100Value = 20_000_000)
    {
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(petType, new() { { "PetLevel", "1" }, { "Rarity", "LEGENDARY" } }, 0, default)).ReturnsAsync(() => new() { Median = 10_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(petType, new() { { "PetLevel", "100" }, { "Rarity", "LEGENDARY" }, { "PetItem", "NOT_TIER_BOOST" } }, 0, default))
                .ReturnsAsync(() => new() { Median = lvl100Value });
        setup?.Invoke(pricesApi);
    }

    private static Core.SaveAuction CreateAuction(string tag, string itemName = "test", int highestBidAmount = 1000, Core.Tier tier = Core.Tier.EPIC)
    {
        return new()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = tag,
            HighestBidAmount = highestBidAmount,
            Enchantments = new(),
            FlatenedNBT = new(),
            ItemName = itemName,
            Tier = tier
        };
    }
    private List<KatUpgradeResult> KatResponse(string petTag = "PET_ENDERMAN")
    {
        var all = new List<KatUpgradeResult>()
        {
            new ()
            {
                PurchaseCost = 5000,
                TargetRarity = Crafts.Client.Model.Tier.RARE,
                CoreData = new ()
                {
                    Name = "Enderman",
                    BaseRarity = Crafts.Client.Model.Tier.UNCOMMON,
                    Hours = 48,
                    Cost = 5000
                }
            },
            new ()
            {
                PurchaseCost = 100000,
                TargetRarity = Crafts.Client.Model.Tier.EPIC,
                CoreData = new ()
                {
                    Name = "Enderman",
                    BaseRarity = Crafts.Client.Model.Tier.RARE,
                    Hours = 144,
                    Cost = 100000
                }
            },
            new ()
            {
                PurchaseCost = 40000000,
                TargetRarity = Crafts.Client.Model.Tier.LEGENDARY,
                CoreData = new ()
                {
                    Name = "Enderman",
                    BaseRarity = Crafts.Client.Model.Tier.EPIC,
                    Hours = 288,
                    Cost = 40000000,
                    Material = "ENCHANTED_EYE_OF_ENDER",
                    Amount = 8
                }
            },
            new ()
            {
                PurchaseCost = 1000000,
                TargetRarity = Crafts.Client.Model.Tier.MYTHIC,
                CoreData = new ()
                {
                    Name = "Enderman",
                    BaseRarity = Crafts.Client.Model.Tier.LEGENDARY,
                    Hours = 1,
                    Cost = 1000000,
                    Material = "ENDERMAN_CORTEX_REWRITER",
                    Amount = 1
                }
            }
        };
        foreach (var item in all)
        {
            var tagProp = item.CoreData.GetType().GetProperty("ItemTag");
            tagProp.SetValue(item.CoreData, petTag);
            var materialCostProp = item.GetType().GetProperty("MaterialCost");
            materialCostProp.SetValue(item, 50);
            var upgradeCost = item.GetType().GetProperty("UpgradeCost");
            upgradeCost.SetValue(item, item.CoreData.Cost);
        }
        return all;
    }

    /// <summary>
    /// Test for crimson armor tier upgrade (e.g., FIERY -> INFERNAL)
    /// Reproduces the error where invalid item tag "AL_CRIMSON_CHESTPLATE" was generated
    /// </summary>
    [Test]
    public async Task CrimsonArmorTierUpgrade_ShouldNotThrowApiException()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = "d4e5e5157e7d428c90e82f88b32ff64e",
            Tag = "FIERY_CRIMSON_CHESTPLATE",
            ItemName = "Renowned Fiery Crimson Chestplate ✪✪✪✪✪",
            HighestBidAmount = 100_000_000,
            FlatenedNBT = new()
            {
                { "rarity_upgrades", "1" },
                { "hpc", "15" },
                { "unlocked_slots", "COMBAT_0,COMBAT_1" },
                { "upgrade_level", "10" },
                { "uid", "a5ed78627503" },
                { "boss_tier", "3" },
                { "uuid", "27d3b95a-14cb-4bf5-b356-a5ed78627503" },
                { "color", "255:111:12" },
                { "cc", "1" }
            },
            Tier = Core.Tier.MYTHIC
        };

        var sell = new Core.SaveAuction()
        {
            Uuid = "3693dbdce7e449bea132f08c202a1548",
            Tag = "INFERNAL_CRIMSON_CHESTPLATE",
            ItemName = "§dRenowned Infernal Crimson Chestplate",
            HighestBidAmount = 299_999_999,
            FlatenedNBT = new()
            {
                { "rarity_upgrades", "1" },
                { "hpc", "15" },
                { "unlocked_slots", "COMBAT_0,COMBAT_1" },
                { "COMBAT_1_gem", "JASPER" },
                { "COMBAT_0_gem", "JASPER" },
                { "uid", "a5ed78627503" },
                { "boss_tier", "3" },
                { "uuid", "27d3b95a-14cb-4bf5-b356-a5ed78627503" },
                { "color", "255:111:12" },
                { "cc", "1" },
                { "COMBAT_0", "FLAWLESS" },
                { "COMBAT_0.uuid", "a414e08d-ac39-4f41-9ae2-c2975cf48ad9" },
                { "COMBAT_1", "FLAWLESS" },
                { "COMBAT_1.uuid", "2e58b7ce-346f-4538-bfa6-d6b83d9aa60c" }
            },
            Tier = Core.Tier.MYTHIC
        };

        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new()
        {
            new() { ItemId = "INFERNAL_CRIMSON_CHESTPLATE", Ingredients = new()
            {
                new() { ItemId = "FIERY_CRIMSON_CHESTPLATE", Count = 1 },
                new() { ItemId = "ESSENCE_CRIMSON", Count = 4000 },
                new() { ItemId = "KUUDRA_TEETH", Count = 100 }
            }}
        });

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default))
            .ReturnsAsync(() => new() { Median = 800 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("KUUDRA_TEETH", null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("FLAWLESS_JASPER_GEM", null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("INFERNAL_CRIMSON_CHESTPLATE", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "INFERNAL_CRIMSON_CHESTPLATE", Tier = Items.Client.Model.Tier.MYTHIC });

        var result = await service.GetChanges(buy, sell);

        result.Should().NotBeNull();
        result.Should().Contain(c => c.Label.Contains("crafting material ESSENCE_CRIMSON"),
            "prestige upgrade should include essence cost via craft");
        result.Should().Contain(c => c.Label.Contains("crafting material KUUDRA_TEETH"),
            "prestige upgrade should include Kuudra Teeth cost via craft");
        result.Should().NotContain(c => c.Label == "/kuudratransfer cost",
            "same-type prestige should not have kuudra transfer cost");
    }

    /// <summary>
    /// Test for combined prestige + kuudra transfer
    /// FIERY_CRIMSON_HELMET → INFERNAL_AURORA_HELMET involves both a tier upgrade (prestige)
    /// and a type change (kuudra transfer)
    /// </summary>
    [Test]
    public async Task CrimsonToAuroraPrestigeAndTransfer_ShouldIncludeBothCosts()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = "3808ceb1d2ec41a6845c6ed98e3add29",
            Tag = "FIERY_CRIMSON_HELMET",
            ItemName = "Renowned Fiery Crimson Helmet ✪✪✪✪✪",
            HighestBidAmount = 175_000_000,
            FlatenedNBT = new()
            {
                { "rarity_upgrades", "1" },
                { "hpc", "15" },
                { "COMBAT_0", "FINE" },
                { "unlocked_slots", "COMBAT_0,COMBAT_1" },
                { "COMBAT_1_gem", "ONYX" },
                { "COMBAT_0_gem", "ONYX" },
                { "COMBAT_1", "FINE" },
                { "upgrade_level", "10" },
                { "uid", "b63b4b253b9a" },
                { "boss_tier", "1" },
                { "uuid", "b11c7477-b5e8-4a69-83b1-b63b4b253b9a" }
            },
            Tier = Core.Tier.MYTHIC
        };

        var sell = new Core.SaveAuction()
        {
            Uuid = "a7cfe98c730f462089997958bd390b26",
            Tag = "INFERNAL_AURORA_HELMET",
            ItemName = "Renowned Infernal Aurora Helmet",
            HighestBidAmount = 333_333_333,
            FlatenedNBT = new()
            {
                { "rarity_upgrades", "1" },
                { "hpc", "15" },
                { "COMBAT_0", "PERFECT" },
                { "unlocked_slots", "COMBAT_0,COMBAT_1" },
                { "COMBAT_1_gem", "SAPPHIRE" },
                { "COMBAT_0_gem", "SAPPHIRE" },
                { "COMBAT_1", "PERFECT" },
                { "uid", "b63b4b253b9a" },
                { "boss_tier", "1" },
                { "uuid", "b11c7477-b5e8-4a69-83b1-b63b4b253b9a" }
            },
            Tier = Core.Tier.MYTHIC
        };

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("AURORA_HELMET", null, 0, default))
            .ReturnsAsync(() => new() { Median = 5_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("CRIMSON_HELMET", null, 0, default))
            .ReturnsAsync(() => new() { Median = 5_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default))
            .ReturnsAsync(() => new() { Median = 800 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("KUUDRA_TEETH", null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PERFECT_SAPPHIRE_GEM", null, 0, default))
            .ReturnsAsync(() => new() { Median = 2_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("FINE_ONYX_GEM", null, 0, default))
            .ReturnsAsync(() => new() { Median = 500_000 });

        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new()
        {
            new() { ItemId = "INFERNAL_AURORA_HELMET", Ingredients = new()
            {
                new() { ItemId = "FIERY_AURORA_HELMET", Count = 1 },
                new() { ItemId = "ESSENCE_CRIMSON", Count = 4000 },
                new() { ItemId = "KUUDRA_TEETH", Count = 100 }
            }}
        });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("INFERNAL_AURORA_HELMET", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "INFERNAL_AURORA_HELMET", Tier = Items.Client.Model.Tier.MYTHIC });

        var result = await service.GetChanges(buy, sell);

        result.Should().NotBeNull();
        // Should have kuudra transfer cost (type changed CRIMSON → AURORA)
        result.Should().Contain(c => c.Label == "/kuudratransfer cost",
            "type change should include kuudra transfer cost");
        result.Should().Contain(c => c.Label.Contains("Conversion Armor piece"),
            "type change should include armor piece cost");
        // Should have prestige costs (tier changed FIERY → INFERNAL)
        result.Should().Contain(c => c.Label.Contains("crafting material ESSENCE_CRIMSON"),
            "prestige upgrade should include essence cost via craft");
        result.Should().Contain(c => c.Label.Contains("crafting material KUUDRA_TEETH"),
            "prestige upgrade should include Kuudra Teeth cost via craft");
    }

    /// <summary>
    /// Test that trade sells do not include AH tax
    /// Trades are direct player-to-player exchanges with no auction house fees
    /// Trade sells have an EMPTY UUID to distinguish them from auction sells
    /// </summary>
    [Test]
    public async Task TradeSell_ShouldNotIncludeAhTax()
    {
        // Arrange: A flip where the sell was via trade (has an EMPTY UUID)
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ASPECT_OF_THE_END",
            ItemName = "Aspect of the End",
            HighestBidAmount = 1_000_000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };

        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.Empty.ToString("N"), // Trade sells have an EMPTY UUID
            Tag = "ASPECT_OF_THE_END",
            ItemName = "Aspect of the End",
            HighestBidAmount = 2_000_000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };

        // Act
        var result = await service.GetChanges(buy, sell);

        // Assert
        result.Should().NotBeNull();
        result.Should().NotContain(c => c.Label == "ah tax",
            "trade sells should not include auction house tax as they are direct player-to-player exchanges");
    }

    /// <summary>
    /// Test that auction sells DO include AH tax
    /// Auction sells have a non-empty UUID
    /// </summary>
    [Test]
    public async Task AuctionSell_ShouldIncludeAhTax()
    {
        // Arrange: A flip where the sell was via auction house (non-empty UUID)
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "ASPECT_OF_THE_END",
            ItemName = "Aspect of the End",
            HighestBidAmount = 1_000_000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };

        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"), // Auction sells have a non-empty UUID
            Tag = "ASPECT_OF_THE_END",
            ItemName = "Aspect of the End",
            HighestBidAmount = 2_000_000,
            StartingBid = 1_800_000,
            FlatenedNBT = new(),
            Tier = Core.Tier.RARE
        };

        // Act
        var result = await service.GetChanges(buy, sell);

        // Assert
        result.Should().NotBeNull();
        result.Should().Contain(c => c.Label == "ah tax",
            "auction house sells should include auction house tax");

        var ahTax = result.First(c => c.Label == "ah tax");
        ahTax.Amount.Should().BeNegative("AH tax is a cost");
    }

    [TestCase(Enchant.venomous, "FATEFUL_STINGER")]
    [TestCase(Enchant.critical, "POINTY_EYE")]
    [TestCase(Enchant.ender_slayer, "ENDSTONE_IDOL")]
    public async Task UpgradeUsesExistingLevelSixBook(Enchant type, string upgrade)
    {
        var buy = CreateAuction("ASPECT_OF_THE_END", "weapon", 1_000_000);
        buy.Enchantments = [new(type, 6)];
        var sell = CreateAuction("ASPECT_OF_THE_END", "weapon", 100_000_000);
        sell.Enchantments = [new(type, 7)];
        bazaarApi.Setup(p => p.GetAllPricesAsync(0, default)).ReturnsAsync(() => new()
        {
            new(upgrade, 27_000_000, sellPrice: 26_000_000),
            new($"ENCHANTMENT_{type.ToString().ToUpperInvariant()}_6", 20_000_000, sellPrice: 19_000_000)
        });

        var change = EnchantChanges(await service.GetChanges(buy, sell)).Single();
        change.Amount.Should().Be(-26_000_000);
    }

    /// <summary>
    /// A TERROR_CHESTPLATE flipped to FIERY_CRIMSON_CHESTPLATE via crafting.
    /// The intermediate BURNING_CRIMSON_CHESTPLATE is an internal craft step — it should
    /// NOT appear as a separate crafting material cost because the upgrade path is fully
    /// resolved through ESSENCE_CRIMSON etc. all the way back to the purchased TERROR_CHESTPLATE.
    /// Expected 6 profit changes: ah tax, ESSENCE_CRIMSON, HEAVY_PEARL, KUUDRA_TEETH, Coins, Reforge ancient.
    /// </summary>
    [Test]
    public async Task TerrorToFieryCrimsonChestplateNoBurningCrimsonCost()
    {
        // Arrange
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "TERROR_CHESTPLATE",
            ItemName = "Loving Terror Chestplate",
            HighestBidAmount = 21_000_000,
            StartingBid = 21_000_000,
            Reforge = Core.ItemReferences.Reforge.Loving,
            FlatenedNBT = new() { { "rarity_upgrades", "1" }, { "boss_tier", "4" } },
            Enchantments = new(),
            Tier = Core.Tier.MYTHIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "FIERY_CRIMSON_CHESTPLATE",
            ItemName = "Ancient Fiery Crimson Chestplate",
            HighestBidAmount = 99_999_000,
            StartingBid = 99_999_000,
            Reforge = Core.ItemReferences.Reforge.ancient,
            FlatenedNBT = new() { { "rarity_upgrades", "1" }, { "boss_tier", "4" } },
            Enchantments = new(),
            Tier = Core.Tier.MYTHIC
        };

        // Craft chain: FIERY_CRIMSON_CHESTPLATE needs BURNING_CRIMSON_CHESTPLATE (intermediate)
        // plus essences/pearls/teeth/coins. BURNING_CRIMSON_CHESTPLATE correctly upgrades from
        // HOT_CRIMSON_CHESTPLATE, which stems from CRIMSON_CHESTPLATE.
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new()
        {
            new() { ItemId = "FIERY_CRIMSON_CHESTPLATE", Ingredients = new()
            {
                new() { ItemId = "BURNING_CRIMSON_CHESTPLATE", Count = 1 },
                new() { ItemId = "ESSENCE_CRIMSON", Count = 20845 },
                new() { ItemId = "HEAVY_PEARL",     Count = 12 },
                new() { ItemId = "KUUDRA_TEETH",    Count = 50 },
                new() { ItemId = "SKYBLOCK_COIN",   Count = 1, Cost = 15_740_000 },
            }},
            new() { ItemId = "BURNING_CRIMSON_CHESTPLATE", Ingredients = new()
            {
                new() { ItemId = "HOT_CRIMSON_CHESTPLATE", Count = 1 },
            }},
            new() { ItemId = "HOT_CRIMSON_CHESTPLATE", Ingredients = new()
            {
                new() { ItemId = "CRIMSON_CHESTPLATE", Count = 1 },
            }},
        });

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_162 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("HEAVY_PEARL", null, 0, default))
            .ReturnsAsync(() => new() { Median = 333_493 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("KUUDRA_TEETH", null, 0, default))
            .ReturnsAsync(() => new() { Median = 10_390 });
        // ancient reforge stone — give it a small price so the reforge change is included
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.Is<string>(s => s != "ESSENCE_CRIMSON" && s != "HEAVY_PEARL" && s != "KUUDRA_TEETH"), null, 0, default))
            .ReturnsAsync(() => new() { Median = 700_000 });

        itemsApi.Setup(i => i.ItemItemTagGetAsync("FIERY_CRIMSON_CHESTPLATE", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "FIERY_CRIMSON_CHESTPLATE", Tier = Items.Client.Model.Tier.MYTHIC });

        // Act
        var result = await service.GetChanges(buy, sell);

        // Assert
        result.Should().NotContain(c => c.Label.Contains("BURNING_CRIMSON_CHESTPLATE"),
            "BURNING_CRIMSON_CHESTPLATE is an internal crafting step resolved by CRIMSON_CHESTPLATE — it must not appear as a separate cost");
        result.Count.Should().Be(8, JsonConvert.SerializeObject(result, Formatting.Indented));
        var netProfit = sell.HighestBidAmount - buy.HighestBidAmount + result.Sum(c => c.Amount);
        netProfit.Should().BePositive("the flip is profitable after accounting for all crafting costs");
    }

    /// <summary>
    /// Prestige upgrade from BURNING→FIERY should only count the prestige cost (10m coins + 4500 essence),
    /// not the already existing 5 stars (upgrade_level 10) on the purchased item.
    /// The crafts API recipe includes both prestige AND star costs; the star portion must be subtracted.
    /// </summary>
    [Test]
    public async Task PrestigeUpgradeDoesNotCountExistingStars()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "BURNING_CRIMSON_BOOTS",
            ItemName = "Burning Crimson Boots ✪✪✪✪✪",
            HighestBidAmount = 37_000_000,
            StartingBid = 37_000_000,
            FlatenedNBT = new()
            {
                { "upgrade_level", "10" },
                { "uid", "b9187a173c8d" },
                { "boss_tier", "0" },
                { "uuid", "512a0d63-b115-4740-af3b-b9187a173c8d" },
                { "color", "230:83:0" },
                { "cc", "1" }
            },
            Enchantments = new(),
            Reforge = Core.ItemReferences.Reforge.None,
            Tier = Core.Tier.LEGENDARY
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "FIERY_CRIMSON_BOOTS",
            ItemName = "Fiery Crimson Boots",
            HighestBidAmount = 69_999_000,
            StartingBid = 69_999_000,
            FlatenedNBT = new()
            {
                { "uid", "b9187a173c8d" },
                { "boss_tier", "0" },
                { "uuid", "512a0d63-b115-4740-af3b-b9187a173c8d" },
                { "color", "230:83:0" },
                { "cc", "1" }
            },
            Enchantments = new(),
            Reforge = Core.ItemReferences.Reforge.None,
            Tier = Core.Tier.LEGENDARY
        };

        // Use realistic production recipe which includes prestige + star costs
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new()
        {
            new() { ItemId = "FIERY_CRIMSON_BOOTS", Ingredients = new()
            {
                new() { ItemId = "BURNING_CRIMSON_BOOTS", Count = 1 },
                new() { ItemId = "ESSENCE_CRIMSON", Count = 20845 },
                new() { ItemId = "HEAVY_PEARL", Count = 12 },
                new() { ItemId = "KUUDRA_TEETH", Count = 50 },
                new() { ItemId = "SKYBLOCK_COIN", Count = 1, Cost = 10_000_000 },
            }}
        });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default))
            .ReturnsAsync(() => new() { Median = 2200 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.Is<string>(s => s != "ESSENCE_CRIMSON"), null, 0, default))
            .ReturnsAsync(() => new() { Median = 500_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("FIERY_CRIMSON_BOOTS", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "FIERY_CRIMSON_BOOTS", Tier = Items.Client.Model.Tier.LEGENDARY });

        var changes = await service.GetChanges(buy, sell);

        var all = JsonConvert.SerializeObject(changes, Formatting.Indented);
        // Should only charge prestige cost, not the star costs already on the buy
        var essenceChange = changes.FirstOrDefault(c => c.Label.Contains("ESSENCE_CRIMSON"));
        essenceChange.Should().NotBeNull($"should have essence cost, got: {all}");
        essenceChange!.Amount.Should().Be(-4500 * 2200, $"only 4500 prestige essence (not 20845 which includes stars), got: {all}");
        var coinsChange = changes.First(c => c.Label == "Coins");
        coinsChange.Amount.Should().Be(-10_000_000, "prestige costs 10m coins");
    }

    /// <summary>
    /// Replicates https://sky.coflnet.com/player/b0d2b110e51e479aae4773d6ec9f10f0/flips/-6f467c0f9a7a28
    /// Buy https://sky.coflnet.com/api/auction/b092996f9f224977bbd527931add9a18 (10 star BURNING_AURORA_LEGGINGS)
    /// sold as https://sky.coflnet.com/api/auction/ff90b983f065485d93065c1cd83a7b14 (0 star FIERY_CRIMSON_LEGGINGS).
    /// Prestige strips the stars, so the star portion of the recipe was already paid for on the buy and
    /// must be subtracted - even though the armor type changed (kuudra transfer) on top of the prestige.
    /// </summary>
    [Test]
    public async Task PrestigeWithTransferDoesNotCountExistingStars()
    {
        var buy = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "BURNING_AURORA_LEGGINGS",
            ItemName = "Necrotic Burning Aurora Leggings ✪✪✪✪✪",
            HighestBidAmount = 87_000_000,
            StartingBid = 87_000_000,
            FlatenedNBT = new()
            {
                { "rarity_upgrades", "1" },
                { "hpc", "15" },
                { "COMBAT_0", "FLAWLESS" },
                { "unlocked_slots", "COMBAT_0,COMBAT_1" },
                { "COMBAT_1_gem", "SAPPHIRE" },
                { "COMBAT_0_gem", "SAPPHIRE" },
                { "COMBAT_1", "FLAWLESS" },
                { "upgrade_level", "10" },
                { "uid", "10aa86bfc798" },
                { "boss_tier", "3" },
                { "uuid", "5b951baf-c0bb-4271-83f5-10aa86bfc798" },
                { "color", "63:86:251" },
                { "cc", "1" }
            },
            Enchantments = new(),
            Reforge = Core.ItemReferences.Reforge.Necrotic,
            Tier = Core.Tier.MYTHIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Tag = "FIERY_CRIMSON_LEGGINGS",
            ItemName = "Ancient Fiery Crimson Leggings",
            HighestBidAmount = 115_000_000,
            StartingBid = 115_000_000,
            FlatenedNBT = new()
            {
                { "rarity_upgrades", "1" },
                { "hpc", "15" },
                { "COMBAT_0", "FINE" },
                { "unlocked_slots", "COMBAT_0,COMBAT_1" },
                { "COMBAT_1_gem", "JASPER" },
                { "COMBAT_0_gem", "JASPER" },
                { "COMBAT_1", "FINE" },
                { "uid", "10aa86bfc798" },
                { "boss_tier", "3" },
                { "uuid", "5b951baf-c0bb-4271-83f5-10aa86bfc798" },
                { "color", "230:97:5" },
                { "cc", "1" }
            },
            Enchantments = new(),
            Reforge = Core.ItemReferences.Reforge.ancient,
            Tier = Core.Tier.MYTHIC
        };

        // production recipe, includes the prestige cost as well as the star costs of the burning item
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new()
        {
            new() { ItemId = "FIERY_CRIMSON_LEGGINGS", Ingredients = new()
            {
                new() { ItemId = "BURNING_CRIMSON_LEGGINGS", Count = 1 },
                new() { ItemId = "ESSENCE_CRIMSON", Count = 20845 },
                new() { ItemId = "HEAVY_PEARL", Count = 12 },
                new() { ItemId = "KUUDRA_TEETH", Count = 50 },
                new() { ItemId = "SKYBLOCK_COIN", Count = 1, Cost = 11_935_000 },
            }}
        });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), 0, default))
            .ReturnsAsync(() => new() { Median = 1_000_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("ESSENCE_CRIMSON", null, 0, default))
            .ReturnsAsync(() => new() { Median = 1214 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("KUUDRA_TEETH", null, 0, default))
            .ReturnsAsync(() => new() { Median = 11_600 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("HEAVY_PEARL", null, 0, default))
            .ReturnsAsync(() => new() { Median = 324_700 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("FIERY_CRIMSON_LEGGINGS", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "FIERY_CRIMSON_LEGGINGS", Tier = Items.Client.Model.Tier.MYTHIC });

        var changes = await service.GetChanges(buy, sell);

        var all = JsonConvert.SerializeObject(changes, Formatting.Indented);
        changes.Should().Contain(c => c.Label == "/kuudratransfer cost", $"the armor type changed, got: {all}");
        var essenceChange = changes.FirstOrDefault(c => c.Label.Contains("ESSENCE_CRIMSON"));
        essenceChange.Should().NotBeNull($"should have essence cost, got: {all}");
        essenceChange!.Label.Should().Be("crafting material ESSENCE_CRIMSON x4500",
            $"only the prestige essence, the 16345 essence for the 10 stars were paid on the buy, got: {all}");
        // the whole upgrade (transfer, conversion piece and prestige) has to stay below what the stars alone would cost
        var upgradeCost = changes.Where(c => c.Label != "ah tax" && !c.Label.Contains("gem") && !c.Label.Contains("Reforge"))
            .Sum(c => c.Amount);
        upgradeCost.Should().BeGreaterThan(-25_000_000, $"upgrading a 10 star burning to fiery is roughly 16m + conversion piece, got: {all}");
    }

    [Test]
    public async Task PetItemRemoved_UsesActualSalePrice()
    {
        var flipperId = Guid.NewGuid().ToString("N");
        var heldItemUuid = "de0d5b9f-3322-410b-bc69-903a78509554";
        var buy = CreateAuction("PET_TYRANNOSAURUS", "[Lvl 96] T-Rex", 20_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_COMBAT_SKILL_BOOST_EPIC");
        buy.FlatenedNBT.Add("heldItemUuid", heldItemUuid);
        buy.FlatenedNBT.Add("exp", "19357147.31352516");
        buy.End = new DateTime(2026, 4, 12, 14, 24, 53);

        var sell = CreateAuction("PET_TYRANNOSAURUS", "[Lvl 96] T-Rex", 27_310_000, Core.Tier.LEGENDARY);
        sell.AuctioneerId = flipperId;
        sell.FlatenedNBT.Add("heldItem", "CROCHET_TIGER_PLUSHIE");
        sell.FlatenedNBT.Add("exp", "19357147.31352516");

        var petItemSaleUuid = Guid.NewGuid().ToString("N");
        var petItemBuyer = Guid.NewGuid().ToString("N");
        auctionsApi.Setup(a => a.ApiAuctionsUidUidSoldGetAsync("903a78509554", 0, default))
            .ReturnsAsync(new List<ItemSell>
            {
                new ItemSell(
                    seller: flipperId,
                    uuid: petItemSaleUuid,
                    buyer: petItemBuyer,
                    itemTag: "PET_ITEM_COMBAT_SKILL_BOOST_EPIC",
                    highestBid: 9_200_000,
                    timestamp: new DateTime(2026, 4, 12, 15, 28, 45))
            });

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("CROCHET_TIGER_PLUSHIE", null, 0, default))
            .ReturnsAsync(() => new() { Median = 500_000 });

        var changes = await service.GetChanges(buy, sell);

        var removedChange = changes.FirstOrDefault(c => c.Label.Contains("Removed PET_ITEM_COMBAT_SKILL_BOOST_EPIC"));
        Assert.That(removedChange, Is.Not.Null, "Expected a change for removing the pet item");
        // Amount should be actual sale price minus ah tax minus removal cost
        var expectedTax = service.GetAhTax(9_200_000);
        var removalCost = 50_000;
        Assert.That(removedChange.Amount, Is.EqualTo(9_200_000 + expectedTax.Amount - removalCost),
            $"Should use actual sale price (9.2M) minus tax minus removal cost, got {removedChange.Amount}");
    }

    [Test]
    public async Task PetItemRemoved_FallsBackToMarketPrice_WhenNoSaleFound()
    {
        var flipperId = Guid.NewGuid().ToString("N");
        var heldItemUuid = "de0d5b9f-3322-410b-bc69-903a78509554";
        var buy = CreateAuction("PET_TYRANNOSAURUS", "[Lvl 96] T-Rex", 20_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_COMBAT_SKILL_BOOST_EPIC");
        buy.FlatenedNBT.Add("heldItemUuid", heldItemUuid);
        buy.FlatenedNBT.Add("exp", "19357147.31352516");
        buy.End = new DateTime(2026, 4, 12, 14, 24, 53);

        var sell = CreateAuction("PET_TYRANNOSAURUS", "[Lvl 96] T-Rex", 27_310_000, Core.Tier.LEGENDARY);
        sell.AuctioneerId = flipperId;
        sell.FlatenedNBT.Add("heldItem", "CROCHET_TIGER_PLUSHIE");
        sell.FlatenedNBT.Add("exp", "19357147.31352516");

        // No matching sale for the pet item
        auctionsApi.Setup(a => a.ApiAuctionsUidUidSoldGetAsync("903a78509554", 0, default))
            .ReturnsAsync(new List<ItemSell>());

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_ITEM_COMBAT_SKILL_BOOST_EPIC", null, 0, default))
            .ReturnsAsync(() => new() { Median = 7_750_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("CROCHET_TIGER_PLUSHIE", null, 0, default))
            .ReturnsAsync(() => new() { Median = 500_000 });

        var changes = await service.GetChanges(buy, sell);

        var removedChange = changes.FirstOrDefault(c => c.Label.Contains("Removed PET_ITEM_COMBAT_SKILL_BOOST_EPIC"));
        Assert.That(removedChange, Is.Not.Null, "Expected a change for removing the pet item");
        var removalCost = 50_000;
        Assert.That(removedChange.Amount, Is.EqualTo(7_750_000 - removalCost),
            "Should fallback to market price when no actual sale found");
    }

    [Test]
    public async Task PetItemRemoved_PetSoldFirst_ThenPetItemSold()
    {
        // Scenario: Pet is sold first, then pet item is sold later
        // The profit change should still reference the pet item sale
        var flipperId = Guid.NewGuid().ToString("N");
        var heldItemUuid = "ab12cd34-ef56-7890-abcd-ef1234567890";
        var buy = CreateAuction("PET_ENDERMAN", "[Lvl 100] Enderman", 50_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_COMBAT_SKILL_BOOST_EPIC");
        buy.FlatenedNBT.Add("heldItemUuid", heldItemUuid);
        buy.FlatenedNBT.Add("exp", "25353230");
        buy.End = new DateTime(2026, 4, 10, 10, 0, 0);

        var sell = CreateAuction("PET_ENDERMAN", "[Lvl 100] Enderman", 60_000_000, Core.Tier.LEGENDARY);
        sell.AuctioneerId = flipperId;
        sell.FlatenedNBT.Add("exp", "25353230");
        sell.End = new DateTime(2026, 4, 10, 12, 0, 0);

        var petItemSaleUuid = Guid.NewGuid().ToString("N");
        var petItemBuyer = Guid.NewGuid().ToString("N");
        // Pet item sold AFTER the pet was sold
        auctionsApi.Setup(a => a.ApiAuctionsUidUidSoldGetAsync("ef1234567890", 0, default))
            .ReturnsAsync(new List<ItemSell>
            {
                new ItemSell(
                    seller: flipperId,
                    uuid: petItemSaleUuid,
                    buyer: petItemBuyer,
                    itemTag: "PET_ITEM_COMBAT_SKILL_BOOST_EPIC",
                    highestBid: 8_000_000,
                    timestamp: new DateTime(2026, 4, 10, 14, 0, 0)) // sold after pet
            });

        var changes = await service.GetChanges(buy, sell);

        var removedChange = changes.FirstOrDefault(c => c.Label.Contains("Removed PET_ITEM_COMBAT_SKILL_BOOST_EPIC"));
        Assert.That(removedChange, Is.Not.Null, "Expected a change for removing the pet item");
        var expectedTax = service.GetAhTax(8_000_000);
        var removalCost = 50_000;
        Assert.That(removedChange.Amount, Is.EqualTo(8_000_000 + expectedTax.Amount - removalCost));
    }

    [Test]
    public async Task PetItemRemoved_WithoutHeldItemUuid_FallsBackToMarketPrice()
    {
        // Older auctions may not have heldItemUuid in flatNbt
        var buy = CreateAuction("PET_OCELOT", "[Lvl 85] Ocelot", 7_000_000, Core.Tier.EPIC);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_FORAGING_SKILL_BOOST_EPIC");
        buy.FlatenedNBT.Add("exp", "6454188.694268968");

        var sell = CreateAuction("PET_OCELOT", "[Lvl 85] Ocelot", 2_560_000, Core.Tier.EPIC);
        sell.FlatenedNBT.Add("exp", "6454188.694268968");

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_ITEM_FORAGING_SKILL_BOOST_EPIC", null, 0, default))
            .ReturnsAsync(() => new() { Median = 7_000_000 });

        var changes = await service.GetChanges(buy, sell);

        var itemChange = changes.FirstOrDefault(c => c.Label.Contains("Removed PET_ITEM_FORAGING_SKILL_BOOST_EPIC"));
        Assert.That(itemChange, Is.Not.Null, "Expected a change for removing the pet item.");
        var removalCost = 50_000;
        Assert.That(itemChange.Amount, Is.EqualTo(7_000_000 - removalCost),
            "Without heldItemUuid should fallback to market price");
    }

    [Test]
    public async Task PetItemRemoved_FallsBackToMarketPrice_WhenNoOwnAuctionSaleExists()
    {
        // If the flipper traded or transferred the item away, someone else may later auction it.
        // We must not attribute that later sale to the original flipper.
        var flipperId = Guid.NewGuid().ToString("N");
        var otherPlayerId = Guid.NewGuid().ToString("N");
        var heldItemUuid = "de0d5b9f-3322-410b-bc69-903a78509554";
        var buy = CreateAuction("PET_TYRANNOSAURUS", "[Lvl 96] T-Rex", 20_000_000, Core.Tier.LEGENDARY);
        buy.FlatenedNBT.Add("heldItem", "PET_ITEM_COMBAT_SKILL_BOOST_EPIC");
        buy.FlatenedNBT.Add("heldItemUuid", heldItemUuid);
        buy.FlatenedNBT.Add("exp", "19357147.31352516");
        buy.End = new DateTime(2026, 4, 12, 14, 24, 53);

        var sell = CreateAuction("PET_TYRANNOSAURUS", "[Lvl 96] T-Rex", 27_310_000, Core.Tier.LEGENDARY);
        sell.AuctioneerId = flipperId;
        sell.FlatenedNBT.Add("heldItem", "CROCHET_TIGER_PLUSHIE");
        sell.FlatenedNBT.Add("exp", "19357147.31352516");

        // Sale by a different player - should be ignored
        auctionsApi.Setup(a => a.ApiAuctionsUidUidSoldGetAsync("903a78509554", 0, default))
            .ReturnsAsync(new List<ItemSell>
            {
                new ItemSell(
                    seller: otherPlayerId,
                    uuid: Guid.NewGuid().ToString("N"),
                    buyer: Guid.NewGuid().ToString("N"),
                    itemTag: "PET_ITEM_COMBAT_SKILL_BOOST_EPIC",
                    highestBid: 9_200_000,
                    timestamp: new DateTime(2026, 4, 12, 15, 28, 45))
            });

        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("PET_ITEM_COMBAT_SKILL_BOOST_EPIC", null, 0, default))
            .ReturnsAsync(() => new() { Median = 7_750_000 });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("CROCHET_TIGER_PLUSHIE", null, 0, default))
            .ReturnsAsync(() => new() { Median = 500_000 });

        var changes = await service.GetChanges(buy, sell);

        var removedChange = changes.FirstOrDefault(c => c.Label.Contains("Removed PET_ITEM_COMBAT_SKILL_BOOST_EPIC"));
        Assert.That(removedChange, Is.Not.Null);
        var removalCost = 50_000;
        Assert.That(removedChange.Amount, Is.EqualTo(7_750_000 - removalCost),
            "Should fallback to market price when no own AH sale is visible");
    }
    /// <summary>
    /// An unavailable ingredient must keep its warning alongside known ingredient costs.
    /// </summary>
    [Test]
    public async Task MissingCraftIngredientKeepsWarningAndOtherCosts()
    {
        var logger = new CapturingLogger<ProfitChangeService>();
        var itemService = new HypixelItemService(new System.Net.Http.HttpClient(), NullLogger<HypixelItemService>.Instance);
        var factory = new PriceProviderFactory(playerapi.Object, pricesApi.Object, craftsApi.Object, auctionsApi.Object, bazaarApi.Object, NullLogger<PriceProviderFactory>.Instance);
        var logged = new TestProfitChangeService(pricesApi.Object, katApi.Object, craftsApi.Object, logger, itemsApi.Object, itemService, bazaarApi.Object, factory, auctionsApi.Object);
        var buy = new Core.SaveAuction()
        {
            Uuid = "d4e5e5157e7d428c90e82f88b32ff64e",
            Tag = "FIERY_CRIMSON_CHESTPLATE",
            ItemName = "Fiery Crimson Chestplate",
            HighestBidAmount = 100_000_000,
            FlatenedNBT = new() { { "uid", "a5ed78627503" } },
            Tier = Core.Tier.MYTHIC
        };
        var sell = new Core.SaveAuction()
        {
            Uuid = "3693dbdce7e449bea132f08c202a1548",
            Tag = "INFERNAL_CRIMSON_CHESTPLATE",
            ItemName = "Infernal Crimson Chestplate",
            HighestBidAmount = 299_999_999,
            FlatenedNBT = new() { { "uid", "a5ed78627503" } },
            Tier = Core.Tier.MYTHIC
        };
        craftsApi.Setup(c => c.GetAllAsync(0, default)).ReturnsAsync(() => new()
        {
            new() { ItemId = "INFERNAL_CRIMSON_CHESTPLATE", Ingredients = new()
            {
                new() { ItemId = "FIERY_CRIMSON_CHESTPLATE", Count = 1 },
                new() { ItemId = "SKYBLOCK_COPPER", Count = 5 },
                new() { ItemId = "KUUDRA_TEETH", Count = 100 }
            }}
        });
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("SKYBLOCK_COPPER", null, 0, default))
            .ThrowsAsync(new Coflnet.Sky.Api.Client.Client.ApiException(404, "Error calling ApiItemPriceItemTagGet: {\"slug\":\"item_not_found\",\"message\":\"item not found\"}"));
        pricesApi.Setup(p => p.ApiItemPriceItemTagGetAsync("KUUDRA_TEETH", null, 0, default))
            .ReturnsAsync(() => new() { Median = 1_000_000 });
        itemsApi.Setup(i => i.ItemItemTagGetAsync("INFERNAL_CRIMSON_CHESTPLATE", It.IsAny<bool?>(), It.IsAny<int>(), default))
            .ReturnsAsync(() => new() { Tag = "INFERNAL_CRIMSON_CHESTPLATE", Tier = Items.Client.Model.Tier.MYTHIC });

        var result = await logged.GetChanges(buy, sell);

        result.Should().Contain(c => c.Label.Contains("crafting material KUUDRA_TEETH"));
        result.Should().Contain(c => c.Label.Contains("SKYBLOCK_COPPER price unavailable") && c.Amount == 0);
        logger.Entries.Should().NotContain(e => e.level >= LogLevel.Warning && e.message.Contains("SKYBLOCK_COPPER"));
    }

    [Test]
    public void ItemNotFoundIsRecognizedThroughWrapping()
    {
        ProfitChangeService.IsItemNotFound(new Exception("outer", new Exception("{\"slug\":\"item_not_found\"}"))).Should().BeTrue();
        ProfitChangeService.IsItemNotFound(new Exception("timeout")).Should().BeFalse();
    }
}

/// <summary>Collects log entries for assertions</summary>
public class CapturingLogger<T> : ILogger<T>
{
    public System.Collections.Concurrent.ConcurrentQueue<(LogLevel level, string message)> Entries { get; } = new();
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        => Entries.Enqueue((logLevel, formatter(state, exception) + exception));
}
