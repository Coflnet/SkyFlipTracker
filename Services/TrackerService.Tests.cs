using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.SkyAuctionTracker.Models;
using Coflnet.Sky.Core;
using System.Collections.Generic;
using System.Linq;
using System;
using System.Diagnostics;
using System.Reflection;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

public class TrackerServiceTests
{
    /// <summary>
    /// The first arriving report won even when another instance found the flip earlier, so the stored found time was late
    /// </summary>
    [Test]
    public void EarlierTimestampReplacesStoredReport()
    {
        var stored = new Flip { Timestamp = new DateTime(2026, 6, 27, 14, 55, 5, 200) };
        var incoming = new Flip { Timestamp = new DateTime(2026, 6, 27, 14, 55, 5, 100) };

        TrackerService.IsEarlierReport(stored, incoming).Should().BeTrue();
    }

    [Test]
    public void EqualOrLaterTimestampKeepsStoredReport()
    {
        var stored = new Flip { Timestamp = new DateTime(2026, 6, 27, 14, 55, 5, 200) };

        TrackerService.IsEarlierReport(stored, new Flip { Timestamp = stored.Timestamp }).Should().BeFalse();
        TrackerService.IsEarlierReport(stored, new Flip { Timestamp = stored.Timestamp.AddMilliseconds(80) }).Should().BeFalse();
    }

    /// <summary>
    /// A purchase with an enchantment the core library did not know could not be read, so its flip was skipped
    /// </summary>
    [Test]
    public void PurchaseWithNewLootingEnchantCanBeRead()
    {
        var buy = JsonConvert.DeserializeObject<ApiSaveAuction>("""{"enchantments":[{"type":"looting_new","level":5}]}""");

        buy.Enchantments.Should().ContainSingle();
        buy.Enchantments[0].Type.ToString().Should().Be("looting_new");
        buy.Enchantments[0].Level.Should().Be(5);
    }

    [TestCase("None")]
    [TestCase("marshy")]
    [TestCase("lively")]
    [TestCase("slimy")]
    public void DecemberAuctionValuesKeepTheirIdentity(string reforge)
    {
        var json = $$"""{"reforge":"{{reforge}}","enchantments":[{"type":"butcher","level":4}]}""";
        var buy = JsonConvert.DeserializeObject<ApiSaveAuction>(json);
        buy.Reforge.ToString().Should().Be(reforge);
        buy.Enchantments.Single().Type.ToString().Should().Be("butcher");
    }

    [TestCase("""{"enchantments":[{}]}""")]
    [TestCase("""{"reforge":null,"tier":null,"category":null,"enchantments":[{"type":null}]}""")]
    public void MissingAuctionEnumsKeepCoreDefaults(string json)
    {
        var logger = new CapturingLogger<TrackerService>();
        var buy = new AuctionJson(logger).Read(json);

        buy.Reforge.Should().Be(ItemReferences.Reforge.None);
        buy.Tier.Should().Be(Tier.UNKNOWN);
        buy.Category.Should().Be(Category.UNKNOWN);
        buy.Enchantments.Single().Type.Should().Be(Enchantment.EnchantmentType.unknown);
        logger.Entries.Should().BeEmpty();
    }

    [Test]
    public void UnknownAuctionEnumsWarnOnceAndKeepOtherFields()
    {
        var logger = new CapturingLogger<TrackerService>();
        var reader = new AuctionJson(logger);
        const string json = """
            {"reforge":"future","category":"future","tier":"rare","enchantments":[{"type":"future","level":4},{"type":"growth","level":5}]}
            """;
        reader.Read(json);
        var buy = reader.Read(json);

        buy.Reforge.Should().Be(ItemReferences.Reforge.Unknown);
        buy.Category.Should().Be(Category.UNKNOWN);
        buy.Tier.Should().Be(Tier.RARE);
        buy.Enchantments.Select(e => e.Type).Should().Equal(Enchantment.EnchantmentType.unknown, Enchantment.EnchantmentType.growth);
        buy.Enchantments[0].Level.Should().Be(4);
        logger.Entries.Should().HaveCount(3);
        reader.Read("""{"reforge":9999}""").Reforge.Should().Be(ItemReferences.Reforge.Unknown);
        Assert.Throws<JsonReaderException>(() => reader.Read("""{"count":"invalid"}"""));
    }

    [Test]
    public void UnknownAuctionWarningsAreBoundedPerEnum()
    {
        var logger = new CapturingLogger<TrackerService>();
        var reader = new AuctionJson(logger);
        for (var i = 0; i < 100; i++)
            reader.Read($$"""{"reforge":"future{{i}}"}""").Reforge.Should().Be(ItemReferences.Reforge.Unknown);

        logger.Entries.Should().HaveCount(32);
        reader.Read("""{"tier":"future"}""").Tier.Should().Be(Tier.UNKNOWN);
        logger.Entries.Should().HaveCount(33);
    }

    /// <summary>
    /// Verifies that unavailable estimates fall back across every item in a multi-item trade.
    /// </summary>
    [Test]
    public async Task UnavailableTradeEstimatesSplitValueAcrossEveryItem()
    {
        // Reuse the repository's captured trade: five items sold together for 1.3B.
        var trade = JsonConvert.DeserializeObject<Models.TradeModel>(FullTrade);
        var sniper = new Mock<ISniperClient>();
        sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ReturnsAsync(new List<Sniper.Client.Model.PriceEstimate>());
        var converter = new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, sniper.Object);
        var auctions = await converter.ConvertToDummyAuctions(trade);

        auctions.Should().HaveCount(5);
        auctions.Should().OnlyContain(a => a.HighestBidAmount == 260_000_000);

        var partialSniper = new Mock<ISniperClient>();
        partialSniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>())).ReturnsAsync(
            new List<Sniper.Client.Model.PriceEstimate>
            {
                new() { Median = 55_951_748 }, null, new() { Median = 57_628_256 }
            });
        var partialConverter = new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, partialSniper.Object);
        var partialAuctions = await partialConverter.ConvertToDummyAuctions(
            JsonConvert.DeserializeObject<Models.TradeModel>(ThreeItemTrade));

        partialAuctions.Should().HaveCount(3);
        partialAuctions.Should().OnlyContain(a => a.HighestBidAmount == 47_000_000);

        var zeroSniper = new Mock<ISniperClient>();
        zeroSniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>())).ReturnsAsync(
            new List<Sniper.Client.Model.PriceEstimate> { new(), new(), new() });
        var zeroConverter = new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, zeroSniper.Object);
        var zeroAuctions = await zeroConverter.ConvertToDummyAuctions(
            JsonConvert.DeserializeObject<Models.TradeModel>(ThreeItemTrade));

        zeroAuctions.Should().HaveCount(3);
        zeroAuctions.Should().OnlyContain(a => a.HighestBidAmount == 47_000_000);
    }

    [Test]
    public void BatchKeepsValuationsForOtherAuctionsAndFinders()
    {
        var known = new Flip { AuctionId = 1, FinderType = LowPricedAuction.FinderType.SNIPER_MEDIAN };
        var otherAuction = new Flip { AuctionId = 2, FinderType = known.FinderType, TargetPrice = 12_000_000 };
        var otherFinder = new Flip { AuctionId = 1, FinderType = LowPricedAuction.FinderType.SNIPER };

        var added = TrackerService.GetNewFlips(new[] { known, otherAuction, otherFinder }, new[] { known });

        added.Should().BeEquivalentTo(new[] { otherAuction, otherFinder });
    }

    [Test]
    [TestCase("§7[Lvl 1] §6Bat", "[Lvl 60] Bat", "[Lvl 1->60] Bat")]
    [TestCase("[Lvl 30] Bat", "§7[Lvl 100] §6Bat", "§7[Lvl 30->100] §6Bat")]
    public void CheckLevelDisplay(string startName, string sellName, string expected)
    {
        var buy = new ApiSaveAuction()
        {
            ItemName = startName,
            FlatenedNBT = new() { { "exp", "500000" } },
            Tag = "PET_BAT"
        };
        var sell = new ApiSaveAuction()
        {
            ItemName = sellName,
            FlatenedNBT = new() { { "exp", "1000000.1" } },
            Tag = "PET_BAT"
        };
        var name = TrackerService.GetDisplayName(buy, sell);
        Assert.That(name, Is.EqualTo(expected));
    }

    [Test]
    public void ParseTradeItem()
    {
        var json = """
        {"Id":null,"ItemName":"§dJaded Helmet of Divan §4✦","Tag":"DIVAN_HELMET","ExtraAttributes":{"rarity_upgrades":1,
        "gems":{
            "JADE_1":{"uuid":"fc33c0c2-4611-46ef-b026-40d70a362998","quality":"FLAWLESS"},
            "JADE_0":{"uuid":"32af71e6-bebb-4dfe-90a8-5d5d40bb3399","quality":"FLAWLESS"},
            "unlocked_slots":["AMBER_0","AMBER_1","JADE_0","JADE_1","TOPAZ_0"],
            "AMBER_0":{"uuid":"07a39430-816e-4f46-a571-4df9dfa6ed82","quality":"FLAWLESS"},
            "AMBER_1":{"uuid":"659f15fc-5b01-40f8-b903-7c9ca9fddd3f","quality":"FLAWLESS"},
            "TOPAZ_0":{"uuid":"74a569a4-fc86-4bfb-9f78-9c5e4c42bd33","quality":"FLAWLESS"}},
        "modifier":"jaded","skin":"GEMSTONE_DIVAN","favorite_gemstone":4,"uid":"a68fc0f858a8","uuid":"9a03e307-926b-44ee-8df4-a68fc0f858a8","timestamp":1706457319539,"tier":8},
        "Enchantments":null,"Color":null,
        "Description":"§7§8Gemstone Divan Helmet Skin\n\n§7Health: §a+100\n§7Defense: §a+130\n§7Mining Speed: §a+290 §9(+60) §d(+150)\n§7Mining Fortune: §a+130 §9(+30) §d(+70)\n§7Pristine: §a+1.6 §d(+1.6)\n §5[§6⸕§5] §5[§a☘§5] §5[§6⸕§5] §5[§a☘§5] §5[§e✧§5]\n\n§6Ability: Color Swapper  §e§lLEFT CLICK\n§7Swaps this helmet's skin through\n§7your favorite Gemstone colors!\n\n§7Selected: §6Amber Gemstone\n\n§7§4❣ §cRequires §5Heart of the Mountain Tier 6§c.\n§d§l§ka§r §d§l§d§lMYTHIC HELMET §d§l§ka","Count":1}
        """;
        var trade = JsonConvert.DeserializeObject<PlayerState.Client.Model.Item>(json);
        var service = new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null);
        var auction = service.FromItemRepresent(trade);
        Assert.That(auction.ItemName, Is.EqualTo("§dJaded Helmet of Divan §4✦"));
        auction.FlatenedNBT.Should().Contain(new KeyValuePair<string, string>("AMBER_0", "FLAWLESS"));
    }

    [Test]
    public async Task UpdateBuyWithTradeState()
    {
        var buy = JsonConvert.DeserializeObject<ApiSaveAuction>("""
        {"enchantments":[],"uuid":"e308e8ec5b2e422ca8f0d829e7dbfdea","count":1,"startingBid":7150000,"tag":"ROD_OF_LEGENDS","itemName":"Rod of the Sea","start":"2025-07-30T20:10:22","end":"2025-07-31T16:56:16","auctioneerId":"6cbe27748b7745d2ac5be0e1e2d9f775","profileId":null,"coop":null,"coopMembers":null,"highestBidAmount":7150000,"bids":[{"bidder":"ae39c3216c764de9983e0bedaeb32781","profileId":"unknown","amount":7150000,"timestamp":"2025-07-31T16:56:16"}],"anvilUses":0,"nbtData":{"data":{"uid":"0e9fe2583dd2","uuid":"837cad89-874e-4ede-9a16-0e9fe2583dd2"}},"itemCreatedAt":"2025-07-30T20:03:36","reforge":"None","category":"MISC","tier":"EPIC","bin":true,"flatNbt":{"uid":"0e9fe2583dd2","uuid":"837cad89-874e-4ede-9a16-0e9fe2583dd2"}}
        """);
        var tradeState = JsonConvert.DeserializeObject<PlayerState.Client.Model.Item>("""
        {"id":1130753106226150,"itemName":"§dPitchin' Rod of the Sea","tag":"ROD_OF_THE_SEA","extraAttributes":{"rarity_upgrades":1,"hook.uuid":"b27abe52-53d8-455b-ba93-7345c4cf13c1","modifier":"pitchin","line.uuid":"951e2044-187b-4df0-b61e-4ef1e6c31280","uid":"0e9fe2583dd2","uuid":"837cad89-874e-4ede-9a16-0e9fe2583dd2","timestamp":1753905816274,"tier":5,"sinker.uuid":"2de65430-0769-4ac6-a26a-7e3a645e0ff6","sinker.part":"junk_sinker","line.part":"speedy_line","hook.part":"common_hook"},"enchantments":{"angler":5,"blessing":5,"caster":5,"frail":5,"impaling":3,"looting":3,"luck_of_the_sea":5,"lure":5,"magnet":5,"piscary":5,"spiked_hook":5},"color":null,"description":null,"count":1}
        """);
        var service = new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null);
        service.TryUpdatingBuyState(buy, tradeState, new(){new(){TimeStamp = DateTime.UtcNow.AddMinutes(-20)}});
        buy.ItemName.Should().Be("§dPitchin' Rod of the Sea");
        buy.FlatenedNBT.Should().Contain(new KeyValuePair<string, string>("sinker.part", "junk_sinker"));
        buy.FlatenedNBT.Should().Contain(new KeyValuePair<string, string>("line.part", "speedy_line"));
        buy.FlatenedNBT.Should().Contain(new KeyValuePair<string, string>("hook.part", "common_hook"));
        buy.Tag.Should().Be("ROD_OF_THE_SEA");
        buy.Tier.Should().Be(Tier.LEGENDARY);
    }

    [Test]
    public async Task GriffinManualXpFlipStored()
    {
        // https://sky.coflnet.com/player/c9ae33b7f1a24ecc8f11194e34bcd2e1/flips
        // sell https://sky.coflnet.com/auction/b75370d2a0804cab90fb88b4ac6aea95 (lvl 100)
        // buy  https://sky.coflnet.com/auction/eb67974a5dd3400dbe6e31773177763e (lvl 99, xp added)
        // Regression: a leveled-up pet flip must be matched by uid and stored (verified end to end
        // against the live tracker; the flip was only ever dropped by the sold-auction consumer, not here).
        var sell = new Core.SaveAuction()
        {
            Uuid = "b75370d2a0804cab90fb88b4ac6aea95",
            Tag = "PET_GRIFFIN",
            ItemName = "[Lvl 100] Griffin",
            HighestBidAmount = 194_950_348,
            StartingBid = 194_950_348,
            AuctioneerId = "c9ae33b7f1a24ecc8f11194e34bcd2e1",
            ProfileId = "0efc3901ea93453fb44b824106f45a32",
            Start = new DateTime(2026, 6, 25, 5, 34, 24),
            End = new DateTime(2026, 6, 27, 14, 55, 5),
            Tier = Core.Tier.MYTHIC,
            Reforge = Core.ItemReferences.Reforge.None,
            Bin = true,
            Bids = new() { new() { Bidder = "27f149541c2f4b91bacf29e872f0dd7d", Amount = 194_950_348, Timestamp = new DateTime(2026, 6, 27, 14, 55, 5) } },
            FlatenedNBT = new() {
                { "type", "GRIFFIN" }, { "tier", "MYTHIC" }, { "heldItem", "PET_ITEM_LUCKY_CLOVER" },
                { "candyUsed", "0" }, { "exp", "26312721.152631305" },
                { "uid", "2c9f22da49c2" }, { "uuid", "7aa35889-dcf6-485c-86fb-2c9f22da49c2" }
            }
        };
        var savedFlips = new List<PastFlip>();

        var mockFlipStorageService = new Mock<FlipStorageService>(null, null, null);
        mockFlipStorageService.Setup(x => x.SaveFlip(It.IsAny<PastFlip>()))
            .Callback<PastFlip>(flip => savedFlips.Add(flip))
            .Returns(Task.CompletedTask);
        mockFlipStorageService.Setup(x => x.GetFlips(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new List<PastFlip>());

        var mockProfitChangeService = new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null);
        mockProfitChangeService.Setup(x => x.GetChanges(It.IsAny<SaveAuction>(), It.IsAny<SaveAuction>()))
            .ReturnsAsync(new List<PastFlip.ProfitChange> { new("ah tax", -6_824_461), new("Exp cost", -441_407) });

        var mockTransactionApi = new Mock<PlayerState.Client.Api.ITransactionApi>();
        mockTransactionApi.Setup(x => x.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, List<long>>());

        var mockAuctionsApi = new Mock<Api.Client.Api.IAuctionsApi>();
        mockAuctionsApi.Setup(x => x.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<Api.Client.Model.InventoryBatchLookup>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Dictionary<string, List<Api.Client.Model.ItemSell>>>(
                System.Net.HttpStatusCode.OK,
                null,
                new Dictionary<string, List<Api.Client.Model.ItemSell>>
                {
                    {
                        "2c9f22da49c2",
                        new List<Api.Client.Model.ItemSell>
                        {
                            new(seller: "e109e4c6dffc479ea1182d2d6ecb4f62", uuid: "768f3d9e7a4b47ac8354b2529dbc7d3b", buyer: "a00cd46615d94bcf8b9688c17d67c85b", itemTag: "PET_GRIFFIN", highestBid: 193_000_000, timestamp: new DateTime(2026, 6, 3, 4, 4, 18)),
                            new(seller: "a00cd46615d94bcf8b9688c17d67c85b", uuid: "eb67974a5dd3400dbe6e31773177763e", buyer: "c9ae33b7f1a24ecc8f11194e34bcd2e1", itemTag: "PET_GRIFFIN", highestBid: 150_000_000, timestamp: new DateTime(2026, 6, 25, 5, 33, 7)),
                            new(seller: "c9ae33b7f1a24ecc8f11194e34bcd2e1", uuid: "b75370d2a0804cab90fb88b4ac6aea95", buyer: "27f149541c2f4b91bacf29e872f0dd7d", itemTag: "PET_GRIFFIN", highestBid: 194_950_348, timestamp: new DateTime(2026, 6, 27, 14, 55, 5))
                        }
                    }
                }));
        mockAuctionsApi.Setup(x => x.ApiAuctionAuctionUuidGetWithHttpInfoAsync("eb67974a5dd3400dbe6e31773177763e", It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Api.Client.Model.ColorSaveAuction>(
                System.Net.HttpStatusCode.OK, new Api.Client.Client.Multimap<string, string>(), null, GriffinBuy));

        var trackerService = new TrackerService(
            null,
            NullLogger<TrackerService>.Instance,
            mockAuctionsApi.Object,
            null,
            null,
            mockProfitChangeService.Object,
            mockFlipStorageService.Object,
            new ActivitySource("test"),
            null,
            null,
            new Mock<Settings.Client.Api.ISettingsApi>().Object,
            new Mock<PlayerState.Client.Api.IItemsApi>().Object,
            mockTransactionApi.Object,
            new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null)
        );

        await trackerService.IndexCassandra(new[] { sell });

        savedFlips.Should().ContainSingle();
        var flip = savedFlips.Single();
        flip.ItemTag.Should().Be("PET_GRIFFIN");
        flip.PurchaseCost.Should().Be(150_000_000);
        flip.SellPrice.Should().Be(194_950_348);
        flip.Profit.Should().BeGreaterThan(30_000_000);
    }

    /// <summary>
    /// Verifies that a purchase from the same consume batch takes precedence over stale lookup results.
    /// </summary>
    [Test]
    public async Task SameBatchPurchaseIsUsedBeforeDatabaseUpdate()
    {
        // Exact public auction evidence for issue #155. Both auctions contain item uid 31d93dcaa35a.
        const string purchaseAuctionId = "a7eb0485640145e7b7fa92918c925cd1";
        const string sellAuctionId = "90011186b4bd447a9fed3a438d37f19d";
        // The bounded auction evidence excludes bidder identities. Preserve the observed buyer/seller
        // relationship with pseudonyms so protected player UUIDs are not committed to the fixture.
        const string pseudonymizedOwner = "10000000000000000000000000000001";
        var purchase = new SaveAuction
        {
            Uuid = purchaseAuctionId,
            Tag = "BURNING_CRIMSON_HELMET",
            ItemName = "§dAncient Burning Crimson Helmet",
            AuctioneerId = "20000000000000000000000000000002",
            Start = new DateTime(2026, 8, 22, 19, 28, 59),
            End = new DateTime(2026, 8, 23, 19, 58, 32),
            StartingBid = 39_999_900,
            HighestBidAmount = 39_999_900,
            Tier = Tier.MYTHIC,
            Reforge = ItemReferences.Reforge.ancient,
            Bin = true,
            Bids = new() { new() { Bidder = pseudonymizedOwner, Amount = 39_999_900, Timestamp = new DateTime(2026, 8, 21, 18, 58, 20, 227) } },
            FlatenedNBT = new() { { "boss_tier", "2" }, { "hpc", "15" }, { "rarity_upgrades", "1" }, { "uid", "31d93dcaa35a" }, { "uuid", "0de48702-82b3-408c-ada5-31d93dcaa35a" } }
        };
        var sell = new SaveAuction
        {
            Uuid = sellAuctionId,
            UId = -8070149787015624791,
            Tag = "BURNING_CRIMSON_HELMET",
            ItemName = "§dAncient Burning Crimson Helmet",
            AuctioneerId = pseudonymizedOwner,
            End = new DateTime(2026, 8, 30, 21, 16, 47, 971),
            HighestBidAmount = 10_199_999,
            Tier = Tier.MYTHIC,
            Reforge = ItemReferences.Reforge.ancient,
            Bin = true,
            Bids = new() { new() { Bidder = "30000000000000000000000000000003", Amount = 10_199_999, Timestamp = new DateTime(2026, 8, 30, 21, 16, 47, 971) } },
            FlatenedNBT = new() { { "boss_tier", "2" }, { "hpc", "15" }, { "rarity_upgrades", "1" }, { "uid", "31d93dcaa35a" }, { "uuid", "0de48702-82b3-408c-ada5-31d93dcaa35a" } }
        };
        var savedFlips = new List<PastFlip>();
        var storage = new Mock<FlipStorageService>(null, null, null);
        storage.Setup(x => x.SaveFlip(It.IsAny<PastFlip>())).Callback<PastFlip>(savedFlips.Add).Returns(Task.CompletedTask);
        storage.Setup(x => x.GetFlips(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<PastFlip>());

        var changes = new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null);
        changes.Setup(x => x.GetChanges(It.IsAny<SaveAuction>(), It.IsAny<SaveAuction>()))
            .ReturnsAsync(new List<PastFlip.ProfitChange> { new("ah tax", -307_199) });
        var transactions = new Mock<PlayerState.Client.Api.ITransactionApi>();
        transactions.Setup(x => x.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, List<long>>());
        var auctions = new Mock<Api.Client.Api.IAuctionsApi>();
        auctions.Setup(x => x.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<Api.Client.Model.InventoryBatchLookup>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Dictionary<string, List<Api.Client.Model.ItemSell>>>(
                System.Net.HttpStatusCode.OK, null, new Dictionary<string, List<Api.Client.Model.ItemSell>>()));

        var tracker = new TrackerService(null, NullLogger<TrackerService>.Instance, auctions.Object, null, null,
            changes.Object, storage.Object, new ActivitySource("test"), null, null,
            new Mock<Settings.Client.Api.ISettingsApi>().Object,
            new Mock<PlayerState.Client.Api.IItemsApi>().Object, transactions.Object,
            new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null));

        await tracker.IndexCassandra(new[] { sell, purchase });

        var trackedSale = savedFlips.Should().ContainSingle(
            flip => flip.SellAuctionId == Guid.Parse(sellAuctionId)).Which;
        trackedSale.PurchaseAuctionId.Should().Be(Guid.Parse(purchaseAuctionId));
        trackedSale.PurchaseCost.Should().Be(39_999_900);
        trackedSale.Profit.Should().Be(-30_107_100);
        trackedSale.Flags.Should().NotHaveFlag(FlipFlags.ViaTrade);
    }

    /// <summary>
    /// Issue #174: a quick claw bought as the held item of a pet is counted in the pet flip,
    /// it must not be matched to an older standalone purchase of the same claw.
    /// </summary>
    [Test]
    public async Task PetItemLastBoughtOnPetIsNotMatchedToOlderPurchase()
    {
        var savedFlips = new List<PastFlip>();
        var items = new Mock<PlayerState.Client.Api.IItemsApi>();
        items.Setup(x => x.ApiItemsFindUuidPostAsync(It.IsAny<List<PlayerState.Client.Model.ItemIdSearch>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new List<PlayerState.Client.Model.Item>());
        var tracker = QuickClawTracker(savedFlips, items, new Mock<PlayerState.Client.Api.ITransactionApi>());

        await tracker.IndexCassandra(new[] { QuickClawSell() });

        savedFlips.Should().BeEmpty("the claw was last bought on the PET_SNAIL whose flip already counts its sale");
    }

    /// <summary>
    /// Same recorded claw history, but the seller traded the claw away and paid for it in a later trade:
    /// that trade is the acquisition the flip has to be priced against, the pet purchase no longer counts.
    /// </summary>
    [Test]
    public async Task PetItemReacquiredByTradeAfterPetPurchaseKeepsTradeFlip()
    {
        const long clawItemId = 1_200_000_000_000_001;
        var tradeTime = new DateTime(2026, 11, 6, 22, 13, 0);
        var savedFlips = new List<PastFlip>();
        var items = new Mock<PlayerState.Client.Api.IItemsApi>();
        items.Setup(x => x.ApiItemsFindUuidPostAsync(It.IsAny<List<PlayerState.Client.Model.ItemIdSearch>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Item>>(
                """[{"id":1200000000000001,"itemName":"Quick Claw","tag":"PET_ITEM_QUICK_CLAW","extraAttributes":{"uid":"fd9ebad77415","uuid":"b1ea4976-a0e6-4a29-86c3-fd9ebad77415"}}]"""));
        var transactions = new Mock<PlayerState.Client.Api.ITransactionApi>();
        // the seller received the claw (type 33) and gave 50m coins (type 34, amount in tenths) in one trade
        var tradeWindow = JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Transaction>>(
            """[{"playerUuid":"10000000-0000-0000-0000-000000000001","type":33,"itemId":1200000000000001,"amount":1,"timeStamp":"2026-11-06T22:13:00"},{"playerUuid":"10000000-0000-0000-0000-000000000001","type":34,"itemId":1000001,"amount":500000000,"timeStamp":"2026-11-06T22:13:00"}]""");
        transactions.Setup(x => x.TransactionItemItemIdGetAsync(clawItemId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(tradeWindow.Where(t => t.ItemId == clawItemId).ToList());
        transactions.Setup(x => x.TransactionPlayerPlayerUuidGetAsync(Guid.Parse("10000000000000000000000000000001"), 1, tradeTime, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(tradeWindow);
        var tracker = QuickClawTracker(savedFlips, items, transactions);

        await tracker.IndexCassandra(new[] { QuickClawSell() });

        var flip = savedFlips.Should().ContainSingle("the trade after the pet purchase is the real acquisition").Subject;
        flip.Flags.Should().HaveFlag(FlipFlags.ViaTrade);
        flip.PurchaseCost.Should().Be(50_000_000);
    }

    /// <summary>
    /// Issue #180: a sinker taken out of a bought rod costs what the rod flip credited for it, not its last auction sale.
    /// Synthetic figures in the reported shape.
    /// </summary>
    [Test]
    public async Task RemovedRodPartUsesRodCreditAsPurchase()
    {
        var savedFlips = new List<PastFlip>();
        var rod = RodFlip(RodPurchase);
        var tracker = RodPartTracker(savedFlips, new[] { rod }, (RodPurchase, """{"uid":"aaaaaaaaaaaa","sinker.part":"stingy_sinker","sinker.uuid":"2de65430-0769-4ac6-a26a-7e3a645e0ff6"}"""));

        await tracker.IndexCassandra(new[] { RodPartSell() });

        var flip = savedFlips.Should().ContainSingle().Subject;
        flip.PurchaseCost.Should().Be(3_375_020);
        flip.PurchaseAuctionId.Should().Be(Guid.Parse(RodPurchase));
        flip.Profit.Should().Be(3_382_998 - 3_375_020 - 68_859);
        flip.Flags.Should().NotHaveFlag(FlipFlags.DifferentBuyer);
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task RodCreditDiscardsOnlyStandalonePurchaseWarnings(bool rodFirst, bool unknownSaleReforge)
    {
        var saved = new List<PastFlip>();
        var sale = RodPartSell();
        if (unknownSaleReforge)
            sale.Reforge = ItemReferences.Reforge.Unknown;
        var faults = new RodPartFaults(UnknownPurchaseTier: true, PartSale: sale);
        var tracker = RodPartTracker(saved, rodFirst ? [RodFlip(RodPurchase)] : [], faults, (RodPurchase, LinkedRodNbt));

        await tracker.IndexCassandra([sale]);
        if (!rodFirst)
            await tracker.IndexCassandra([RodSell()]);

        var part = saved.Last(f => f.ItemTag == sale.Tag);
        part.PurchaseCost.Should().Be(3_375_020);
        part.Profit.Should().Be(unknownSaleReforge ? 0 : -60_881);
        part.Flags.Should().Be(unknownSaleReforge ? FlipFlags.UncertainCost : FlipFlags.None);
        part.ProfitChanges.Should().NotContain(c => c.Label.Contains("Unknown rarity"));
        part.ProfitChanges.Any(c => c.Label.Contains("Unknown reforge")).Should().Be(unknownSaleReforge);
    }

    /// <summary>
    /// Two rods without a part uuid could both have held the sinker, so the recorded sale keeps pricing it.
    /// </summary>
    [Test]
    public async Task RemovedRodPartKeepsLastSaleWhenRodIsAmbiguous()
    {
        var savedFlips = new List<PastFlip>();
        const string otherRod = "dddddddddddd4ddd8ddddddddddddddd";
        var noPartUuid = """{"uid":"aaaaaaaaaaaa","sinker.part":"stingy_sinker"}""";
        var tracker = RodPartTracker(savedFlips, new[] { RodFlip(RodPurchase), RodFlip(otherRod) }, (RodPurchase, noPartUuid), (otherRod, noPartUuid));

        await tracker.IndexCassandra(new[] { RodPartSell() });

        savedFlips.Should().ContainSingle().Which.PurchaseCost.Should().Be(3_900_000);
    }

    /// <summary>
    /// The sinker sold before the rod: storing the rod flip replaces the part's ghost purchase.
    /// </summary>
    [TestCase(FlipFlags.DifferentBuyer, -60_881L)]
    [TestCase(FlipFlags.DifferentBuyer | FlipFlags.UncertainCost, 0L)]
    public async Task RemovedRodPartSoldBeforeRodIsRepriced(FlipFlags flags, long expectedProfit)
    {
        var savedFlips = new List<PastFlip>();
        var ghost = new PastFlip
        {
            Flipper = Guid.Parse(RodPartOwner), ItemTag = "STINGY_SINKER", Uid = 7, Flags = flags,
            PurchaseAuctionId = Guid.Parse(StandalonePartSale), PurchaseCost = 3_900_000, PurchaseTime = RodPartSoldAt.AddDays(-2),
            SellAuctionId = Guid.Parse(RodPartSell().Uuid), SellPrice = 3_382_998, SellTime = RodPartSoldAt,
            Profit = flags.HasFlag(FlipFlags.UncertainCost) ? 0 : -585_861,
            ProfitChanges = new List<PastFlip.ProfitChange> { new("ah tax", -68_859) }
        };
        var tracker = RodPartTracker(savedFlips, new[] { ghost }, (RodPurchase, LinkedRodNbt));

        await tracker.IndexCassandra(new[] { RodSell() });

        var part = savedFlips.Should().ContainSingle(f => f.ItemTag == "STINGY_SINKER").Subject;
        part.PurchaseCost.Should().Be(3_375_020);
        part.PurchaseAuctionId.Should().Be(Guid.Parse(RodPurchase));
        part.Profit.Should().Be(expectedProfit);
        part.Flags.Should().Be(flags & ~FlipFlags.DifferentBuyer);
    }

    /// <summary>
    /// Two sinkers in one parallel batch compete for one rod without a part uuid, neither may take its credit.
    /// </summary>
    [Test]
    public async Task RemovedRodPartsInOneBatchDoNotShareRodCredit()
    {
        var savedFlips = new List<PastFlip>();
        var tracker = RodPartTracker(savedFlips, new[] { RodFlip(RodPurchase) }, (RodPurchase, """{"uid":"aaaaaaaaaaaa","sinker.part":"stingy_sinker"}"""));

        await tracker.IndexCassandra(new[] { RodPartSell(), SecondRodPartSell() });

        savedFlips.Should().HaveCount(2).And.OnlyContain(f => f.PurchaseCost == 3_900_000);
    }

    /// <summary>
    /// The part went through two rods. The rod acquired last prices it, even though the older rod sold later.
    /// </summary>
    [Test]
    public async Task RemovedRodPartUsesLatestRodAcquisition()
    {
        var savedFlips = new List<PastFlip>();
        const string newerRod = "dddddddddddd4ddd8ddddddddddddddd";
        var older = RodFlip(RodPurchase, purchasedHoursAgo: 3, soldMinutesAgo: 1);
        var newer = RodFlip(newerRod, purchasedHoursAgo: 1, soldMinutesAgo: 30, credit: 3_500_000);
        var tracker = RodPartTracker(savedFlips, new[] { older, newer }, (RodPurchase, LinkedRodNbt), (newerRod, LinkedRodNbt));

        await tracker.IndexCassandra(new[] { RodPartSell() });

        var flip = savedFlips.Should().ContainSingle().Subject;
        flip.PurchaseCost.Should().Be(3_500_000);
        flip.PurchaseAuctionId.Should().Be(Guid.Parse(newerRod));
    }

    /// <summary>
    /// An older rod already priced the sinker when the rod acquired later is stored: the newer credit replaces it.
    /// </summary>
    [Test]
    public async Task RemovedRodPartMovesToNewerRodStoredLater()
    {
        var savedFlips = new List<PastFlip>();
        const string olderRod = "dddddddddddd4ddd8ddddddddddddddd";
        var older = RodFlip(olderRod, purchasedHoursAgo: 3, soldMinutesAgo: 30, credit: 3_500_000);
        var part = new PastFlip
        {
            Flipper = Guid.Parse(RodPartOwner), ItemTag = "STINGY_SINKER", Uid = 7,
            PurchaseAuctionId = Guid.Parse(olderRod), PurchaseCost = 3_500_000, PurchaseTime = older.PurchaseTime,
            SellAuctionId = Guid.Parse(RodPartSell().Uuid), SellPrice = 3_382_998, SellTime = RodPartSoldAt,
            ProfitChanges = new List<PastFlip.ProfitChange> { new("ah tax", -68_859) }
        };
        var tracker = RodPartTracker(savedFlips, new[] { older, part }, (olderRod, LinkedRodNbt), (RodPurchase, LinkedRodNbt));

        await tracker.IndexCassandra(new[] { RodSell() });

        part.PurchaseCost.Should().Be(3_375_020);
        part.PurchaseAuctionId.Should().Be(Guid.Parse(RodPurchase));
        part.Profit.Should().Be(3_382_998 - 3_375_020 - 68_859);
    }

    /// <summary>
    /// Two batches work from stale reads that never show the other's save: the atomic claim gives the credit to one sinker.
    /// </summary>
    [Test]
    public async Task RemovedRodPartsInConcurrentBatchesDoNotShareRodCredit()
    {
        var savedFlips = new List<PastFlip>();
        var tracker = RodPartTracker(savedFlips, new[] { RodFlip(RodPurchase) }, new RodPartFaults(StaleReads: true), (RodPurchase, UnlinkedRodNbt));

        await Task.WhenAll(tracker.IndexCassandra(new[] { RodPartSell() }), tracker.IndexCassandra(new[] { SecondRodPartSell() }));

        savedFlips.Should().HaveCount(2);
        savedFlips.Should().ContainSingle(f => f.PurchaseCost == 3_375_020);
        savedFlips.Should().ContainSingle(f => f.PurchaseCost == 3_900_000 && f.Flags.HasFlag(FlipFlags.DifferentBuyer));
    }

    /// <summary>
    /// A save failing after the claim leaves the credit reserved: another sinker can not take it and the retry still gets it.
    /// </summary>
    [Test]
    public async Task RemovedRodPartRetryKeepsItsClaimAfterFailedSave()
    {
        var savedFlips = new List<PastFlip>();
        var failures = 1;
        var faults = new RodPartFaults(StaleReads: true, BeforeSave: () =>
        {
            if (System.Threading.Interlocked.Decrement(ref failures) == 0)
                throw new InvalidOperationException("save failed");
        });
        var tracker = RodPartTracker(savedFlips, new[] { RodFlip(RodPurchase) }, faults, (RodPurchase, UnlinkedRodNbt));

        Assert.ThrowsAsync<CoflnetException>(() => tracker.IndexCassandra(new[] { RodPartSell() }));
        await tracker.IndexCassandra(new[] { SecondRodPartSell() });
        await tracker.IndexCassandra(new[] { RodPartSell() });

        savedFlips.Single(f => f.SellAuctionId == Guid.Parse(SecondRodPartSell().Uuid)).PurchaseCost.Should().Be(3_900_000);
        savedFlips.Single(f => f.SellAuctionId == Guid.Parse(RodPartSell().Uuid)).PurchaseCost.Should().Be(3_375_020);
    }

    /// <summary>
    /// Without a working claim store the rod credit is not used at all.
    /// </summary>
    [Test]
    public async Task RemovedRodPartKeepsLastSaleWhenClaimFails()
    {
        var savedFlips = new List<PastFlip>();
        var faults = new RodPartFaults(BeforeClaim: () => throw new InvalidOperationException("claim unavailable"));
        var tracker = RodPartTracker(savedFlips, new[] { RodFlip(RodPurchase) }, faults, (RodPurchase, UnlinkedRodNbt));

        await tracker.IndexCassandra(new[] { RodPartSell() });

        savedFlips.Should().ContainSingle().Which.PurchaseCost.Should().Be(3_900_000);
    }

    /// <summary>
    /// The claim of a rod without part uuid is one bound single-partition lightweight transaction.
    /// </summary>
    [Test]
    public async Task RemovedRodPartClaimIsBoundLightweightTransaction()
    {
        var statements = new List<global::Cassandra.SimpleStatement>();
        var tracker = RodPartTracker(new List<PastFlip>(), new[] { RodFlip(RodPurchase) }, new RodPartFaults(Statements: statements), (RodPurchase, UnlinkedRodNbt));

        await tracker.IndexCassandra(new[] { RodPartSell() });

        var claim = statements.Should().ContainSingle().Subject;
        claim.QueryString.Should().Be("INSERT INTO rod_part_credit_claims (rod_purchase, part_tag, part_sale) VALUES (?, ?, ?) IF NOT EXISTS");
        claim.QueryString.Should().NotContain("ALLOW FILTERING");
        claim.QueryValues.Should().Equal(Guid.Parse(RodPurchase), "STINGY_SINKER", Guid.Parse(RodPartSell().Uuid));
        claim.QueryValues.Select(value => value.GetType()).Should().Equal(typeof(Guid), typeof(string), typeof(Guid));
        claim.ConsistencyLevel.Should().Be(global::Cassandra.ConsistencyLevel.Quorum);
        claim.SerialConsistencyLevel.Should().Be(global::Cassandra.ConsistencyLevel.Serial);
    }

    private sealed record RodPartFaults(bool StaleReads = false, Action BeforeSave = null, Action BeforeClaim = null,
        List<global::Cassandra.SimpleStatement> Statements = null, bool UnknownPurchaseTier = false, SaveAuction PartSale = null);
    private const string UnlinkedRodNbt = """{"uid":"aaaaaaaaaaaa","sinker.part":"stingy_sinker"}""";

    private static SaveAuction SecondRodPartSell()
    {
        var second = RodPartSell();
        second.Uuid = "ffffffffffff4fff8fffffffffffffff";
        second.End = RodPartSoldAt.AddSeconds(5);
        second.FlatenedNBT = new() { { "uid", SecondPartUid }, { "uuid", $"11111111-1111-4111-8111-{SecondPartUid}" } };
        return second;
    }

    private const string SecondPartUid = "123456789abc";
    private const string LinkedRodNbt = """{"uid":"aaaaaaaaaaaa","sinker.part":"stingy_sinker","sinker.uuid":"2de65430-0769-4ac6-a26a-7e3a645e0ff6"}""";

    private static SaveAuction RodSell() => new()
    {
        Uuid = "abababababab4bab8babababababab01",
        Tag = "ROD_OF_THE_SEA",
        ItemName = "Pitchin' Rod of the Sea",
        AuctioneerId = RodPartOwner,
        Start = RodPartSoldAt.AddMinutes(5),
        End = RodPartSoldAt.AddMinutes(10),
        StartingBid = 37_000_000,
        HighestBidAmount = 37_000_000,
        Tier = Tier.MYTHIC,
        Bin = true,
        FlatenedNBT = new() { { "uid", "aaaaaaaaaaaa" } }
    };

    private const string RodPartOwner = "10000000000000000000000000000001";
    private const string RodPurchase = "cccccccccccc4ccc8ccccccccccccccc";
    private const string StandalonePartSale = "bbbbbbbbbbbb4bbb8bbbbbbbbbbbbbbb";
    private static readonly DateTime RodPartSoldAt = new(2026, 11, 21, 16, 30, 0);

    private static SaveAuction RodPartSell() => new()
    {
        Uuid = "eeeeeeeeeeee4eee8eeeeeeeeeeeeeee",
        Tag = "STINGY_SINKER",
        ItemName = "Stingy Sinker",
        AuctioneerId = RodPartOwner,
        Start = RodPartSoldAt.AddMinutes(-5),
        End = RodPartSoldAt,
        StartingBid = 3_382_998,
        HighestBidAmount = 3_382_998,
        Tier = Tier.EPIC,
        Bin = true,
        FlatenedNBT = new() { { "uid", "7e3a645e0ff6" }, { "uuid", "2de65430-0769-4ac6-a26a-7e3a645e0ff6" } }
    };

    private static PastFlip RodFlip(string purchase, int purchasedHoursAgo = 1, int soldMinutesAgo = 1, long credit = 3_375_020) => new()
    {
        Flipper = Guid.Parse(RodPartOwner),
        ItemTag = "ROD_OF_THE_SEA",
        Uid = Guid.Parse(purchase).GetHashCode(),
        PurchaseAuctionId = Guid.Parse(purchase),
        PurchaseCost = 40_000_000,
        PurchaseTime = RodPartSoldAt.AddHours(-purchasedHoursAgo),
        SellPrice = 37_000_000,
        SellTime = RodPartSoldAt.AddMinutes(-soldMinutesAgo),
        ProfitChanges = new List<PastFlip.ProfitChange> { new("stingy_sinker sinker.part removed", credit) }
    };

    private static TrackerService RodPartTracker(List<PastFlip> savedFlips, IEnumerable<PastFlip> storedFlips, params (string uuid, string flatNbt)[] rods)
        => RodPartTracker(savedFlips, storedFlips, new RodPartFaults(), rods);

    private static TrackerService RodPartTracker(List<PastFlip> savedFlips, IEnumerable<PastFlip> storedFlips, RodPartFaults faults, params (string uuid, string flatNbt)[] rods)
    {
        const string uid = "7e3a645e0ff6";
        var lastSale = new Api.Client.Model.ItemSell(seller: "20000000000000000000000000000002", uuid: StandalonePartSale, buyer: "40000000000000000000000000000004",
            itemTag: "STINGY_SINKER", highestBid: 3_900_000, timestamp: RodPartSoldAt.AddDays(-2));
        var storage = new Mock<FlipStorageService>(null, null, RodClaimSession(faults).Object);
        var stored = new System.Collections.Concurrent.ConcurrentDictionary<(DateTime, long), PastFlip>(storedFlips.ToDictionary(f => (f.SellTime, f.Uid)));
        var staleSnapshot = storedFlips.ToList();
        storage.Setup(x => x.SaveFlip(It.IsAny<PastFlip>())).Callback<PastFlip>(flip =>
        {
            faults.BeforeSave?.Invoke();
            stored[(flip.SellTime, flip.Uid)] = flip;
            lock (savedFlips) savedFlips.Add(flip);
        }).Returns(Task.CompletedTask);
        storage.Setup(x => x.GetFlips(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync((Guid _, DateTime start, DateTime end) =>
                (IEnumerable<PastFlip>)(faults.StaleReads ? staleSnapshot : stored.Values).Where(f => f.SellTime >= start && f.SellTime <= end).ToList());
        var changes = new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null);
        changes.Setup(x => x.GetChanges(It.IsAny<SaveAuction>(), It.IsAny<SaveAuction>()))
            .ReturnsAsync((SaveAuction buy, SaveAuction sold) => sold.Tag == "ROD_OF_THE_SEA"
                ? new List<PastFlip.ProfitChange> { new("stingy_sinker sinker.part removed", 3_375_020) }
                : [new("ah tax", -68_859), .. ProfitChangeService.GetValuationWarnings(buy, sold)]);
        var transactions = new Mock<PlayerState.Client.Api.ITransactionApi>();
        transactions.Setup(x => x.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, List<long>>());
        var items = new Mock<PlayerState.Client.Api.IItemsApi>();
        items.Setup(x => x.ApiItemsFindUuidPostAsync(It.IsAny<List<PlayerState.Client.Model.ItemIdSearch>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new List<PlayerState.Client.Model.Item>());
        var auctions = new Mock<Api.Client.Api.IAuctionsApi>();
        auctions.Setup(x => x.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<Api.Client.Model.InventoryBatchLookup>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Dictionary<string, List<Api.Client.Model.ItemSell>>>(
                System.Net.HttpStatusCode.OK, null, new Dictionary<string, List<Api.Client.Model.ItemSell>>
                {
                    { uid, new() { lastSale } },
                    { SecondPartUid, new() { lastSale } },
                    { "aaaaaaaaaaaa", new() { new(seller: "50000000000000000000000000000005", uuid: RodPurchase, buyer: RodPartOwner, itemTag: "ROD_OF_THE_SEA", highestBid: 40_000_000, timestamp: RodPartSoldAt.AddHours(-1)) } }
                }));
        var partSale = faults.PartSale ?? RodPartSell();
        SetupRawAuction(auctions, partSale.Uuid, JsonConvert.SerializeObject(new { partSale.Uuid, partSale.Tag, partSale.Tier, partSale.Reforge, flatNbt = partSale.FlatenedNBT }));
        SetupRawAuction(auctions, StandalonePartSale, """{"uuid":"PART","tag":"STINGY_SINKER","itemName":"Stingy Sinker","end":"2026-11-19T16:30:00","auctioneerId":"20000000000000000000000000000002","highestBidAmount":3900000,"bids":[{"bidder":"40000000000000000000000000000004","amount":3900000,"timestamp":"2026-11-19T16:30:00"}],"tier":"EPIC","bin":true,"flatNbt":{"uid":"7e3a645e0ff6"}}""".Replace("PART", StandalonePartSale).Replace("EPIC", faults.UnknownPurchaseTier ? "9999" : "EPIC"));
        foreach (var (uuid, flatNbt) in rods)
            SetupRawAuction(auctions, uuid, """{"uuid":"RODID","tag":"ROD_OF_THE_SEA","itemName":"Pitchin Rod of the Sea","end":"2026-11-21T15:30:00","auctioneerId":"50000000000000000000000000000005","highestBidAmount":40000000,"bids":[{"bidder":"10000000000000000000000000000001","amount":40000000,"timestamp":"2026-11-21T15:30:00"}],"tier":"MYTHIC","bin":true,"flatNbt":NBT}""".Replace("RODID", uuid).Replace("NBT", flatNbt));
        return new TrackerService(null, NullLogger<TrackerService>.Instance, auctions.Object, null, null,
            changes.Object, storage.Object, new ActivitySource("test"), null, null,
            new Mock<Settings.Client.Api.ISettingsApi>().Object,
            items.Object, transactions.Object,
            new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null));
    }

    /// <summary>
    /// Session answering the claim like Cassandra: the first sale wins and a loser sees the stored winner
    /// </summary>
    private static Mock<global::Cassandra.ISession> RodClaimSession(RodPartFaults faults)
    {
        var claims = new System.Collections.Concurrent.ConcurrentDictionary<(Guid, string), Guid>();
        var session = new Mock<global::Cassandra.ISession>();
        session.Setup(x => x.ExecuteAsync(It.IsAny<global::Cassandra.IStatement>())).Returns((global::Cassandra.IStatement statement) =>
        {
            faults.BeforeClaim?.Invoke();
            var claim = (global::Cassandra.SimpleStatement)statement;
            faults.Statements?.Add(claim);
            var sale = (Guid)claim.QueryValues[2];
            var holder = claims.GetOrAdd(((Guid)claim.QueryValues[0], (string)claim.QueryValues[1]), sale);
            var row = new Mock<global::Cassandra.Row>();
            row.Setup(x => x.GetValue<bool>("[applied]")).Returns(holder == sale);
            row.Setup(x => x.GetValue<Guid>("part_sale")).Returns(holder);
            var rows = new Mock<global::Cassandra.RowSet>();
            rows.Setup(x => x.GetEnumerator()).Returns(() => new List<global::Cassandra.Row> { row.Object }.GetEnumerator());
            return Task.FromResult(rows.Object);
        });
        return session;
    }

    private static void SetupRawAuction(Mock<Api.Client.Api.IAuctionsApi> auctions, string uuid, string json)
    {
        auctions.Setup(x => x.ApiAuctionAuctionUuidGetWithHttpInfoAsync(uuid, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Api.Client.Model.ColorSaveAuction>(
                System.Net.HttpStatusCode.OK, new Api.Client.Client.Multimap<string, string>(), null, json));
    }

    /// <summary>
    /// Issue #177: a stack of 6 golden gifts bought at once and sold at once must not be charged for a
    /// stack of 3 the seller bought after listing it. Recorded auctions; player identities are pseudonyms.
    /// </summary>
    [Test]
    public async Task FullStackPurchaseIsNotCombinedWithLaterSmallerPurchase()
    {
        var flip = await IndexGoldenGifts();

        flip.ProfitChanges.Should().NotContain(c => c.Label == "Item purchase (combined stack)");
        flip.Profit.Should().Be(14_700_000 - 11_000_000 - 442_200);
        flip.Flags.Should().Be(FlipFlags.None);
    }

    [TestCase("rarity")]
    [TestCase("reforge")]
    [TestCase("enchantment")]
    [TestCase("rarity", true)]
    public async Task NoUidUnknownValuationExcludesProfit(string field, bool combined = false)
    {
        var flip = await IndexGoldenGifts(field, combined);

        flip.PurchaseCost.Should().Be(11_000_000);
        flip.Flags.Should().HaveFlag(FlipFlags.UncertainCost);
        flip.Profit.Should().Be(0);
        flip.ProfitChanges.Should().Contain(c => c.Label.Contains("price unavailable") && c.Label.Contains("Unknown " + field));
    }

    private static async Task<PastFlip> IndexGoldenGifts(string unknown = null, bool combined = false)
    {
        const string owner = "10000000000000000000000000000001";
        const string sixStackPurchase = "d97ed449e08d4208a86ed466fd180b04";
        const string laterThreeStackPurchase = "43843532a2814f69bd8cfd64863345b4";
        const string olderPurchase = "3dfe4a8ce31d42308d3d81e9ccdfd651";
        // only sells of the last day are checked, so the recorded times are moved to the recent past
        var shift = DateTime.UtcNow.AddHours(-1) - new DateTime(2026, 11, 19, 16, 12, 43);
        DateTime At(int day, int hour, int minute, int second) => new DateTime(2026, 11, day, hour, minute, second) + shift;
        var sell = new SaveAuction
        {
            Uuid = "92f499d8a158447083c140677a6b8704",
            Tag = "GOLD_GIFT",
            ItemName = "§cGolden Gift",
            AuctioneerId = owner,
            Count = 6,
            Start = At(19, 15, 7, 6),
            End = At(19, 16, 12, 43),
            StartingBid = 14_700_000,
            HighestBidAmount = 14_700_000,
            Tier = Tier.SPECIAL,
            Bin = true,
            Bids = new() { new() { Bidder = "30000000000000000000000000000003", Amount = 14_700_000, Timestamp = At(19, 16, 12, 43) } },
            FlatenedNBT = new()
        };
        if (unknown == "reforge")
            sell.Reforge = (ItemReferences.Reforge)9999;
        if (unknown == "enchantment")
            sell.Enchantments = [new((Enchantment.EnchantmentType)9999, 1)];
        var purchases = new List<Api.Client.Model.BidResult>
        {
            new(auctionId: laterThreeStackPurchase, itemName: "Golden Gift", tag: "GOLD_GIFT", highestBid: 4_000_000, end: At(19, 15, 33, 56), bin: true),
            new(auctionId: sixStackPurchase, itemName: "Golden Gift", tag: "GOLD_GIFT", highestBid: 11_000_000, end: At(19, 15, 6, 56), bin: true),
            new(auctionId: olderPurchase, itemName: "Golden Gift", tag: "GOLD_GIFT", highestBid: 1_000_000, end: At(17, 17, 1, 56), bin: true)
        };
        var players = new Mock<Api.Client.Api.IPlayerApi>();
        players.Setup(x => x.ApiPlayerPlayerUuidBidsGetAsync(owner, It.IsAny<int?>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(purchases);
        var auctions = new Mock<Api.Client.Api.IAuctionsApi>();
        SetupGoldGiftPurchase(auctions, sixStackPurchase, combined ? 3 : 6, 11_000_000, At(19, 15, 5, 55), At(19, 15, 6, 56),
            unknown == "rarity" && !combined ? "future" : "SPECIAL");
        SetupGoldGiftPurchase(auctions, laterThreeStackPurchase, 3, 4_000_000, At(19, 15, 32, 38), At(19, 15, 33, 56),
            combined ? "future" : "SPECIAL");
        var savedFlips = new List<PastFlip>();
        var storage = new Mock<FlipStorageService>(null, null, null);
        storage.Setup(x => x.SaveFlip(It.IsAny<PastFlip>())).Callback<PastFlip>(savedFlips.Add).Returns(Task.CompletedTask);
        var tracker = new TrackerService(null, NullLogger<TrackerService>.Instance, auctions.Object, null, null,
            new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null).Object, storage.Object,
            new ActivitySource("test"), players.Object, null,
            new Mock<Settings.Client.Api.ISettingsApi>().Object,
            new Mock<PlayerState.Client.Api.IItemsApi>().Object, new Mock<PlayerState.Client.Api.ITransactionApi>().Object,
            new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null));

        // a batch without any uid match returns before the no-uid check, so call it directly
        var checkNoIdAuctions = typeof(TrackerService).GetMethod("CheckNoIdAuctions", BindingFlags.Instance | BindingFlags.NonPublic);
        await (Task)checkNoIdAuctions.Invoke(tracker, new object[] { new[] { sell }, new ParallelOptions() });

        var flip = savedFlips.Should().ContainSingle().Subject;
        flip.PurchaseAuctionId.Should().Be(Guid.Parse(sixStackPurchase));
        return flip;
    }

    private static void SetupGoldGiftPurchase(Mock<Api.Client.Api.IAuctionsApi> auctions, string uuid, int count, long price, DateTime start, DateTime end, string tier)
    {
        var json = JsonConvert.SerializeObject(new
        {
            uuid,
            count,
            startingBid = price,
            highestBidAmount = price,
            tag = "GOLD_GIFT",
            start,
            end,
            auctioneerId = "20000000000000000000000000000002",
            bids = new[] { new { bidder = "10000000000000000000000000000001", amount = price, timestamp = end } },
            reforge = "None",
            tier,
            bin = true,
            flatNbt = new Dictionary<string, string>()
        });
        SetupRawAuction(auctions, uuid, json);
    }

    private const string QuickClawOwner = "10000000000000000000000000000001";
    private const string OldQuickClawPurchase = "89d57151966a47f482d64d9e2fb364e6";
    private const string SnailWithClawPurchase = "21ee3986ff4a4d3b828151952dd08143";

    /// <summary>
    /// The recorded quick claw sell of issue #174; player identities are replaced with pseudonyms
    /// </summary>
    private static SaveAuction QuickClawSell()
    {
        return new SaveAuction
        {
            Uuid = "3429e7d5ace4475cb3613116e3899811",
            Tag = "PET_ITEM_QUICK_CLAW",
            ItemName = "Quick Claw",
            AuctioneerId = QuickClawOwner,
            Start = new DateTime(2026, 11, 6, 22, 13, 54),
            End = new DateTime(2026, 11, 6, 22, 16, 53),
            StartingBid = 87_460_499,
            HighestBidAmount = 87_460_499,
            Tier = Tier.LEGENDARY,
            Bin = true,
            Bids = new() { new() { Bidder = "30000000000000000000000000000003", Amount = 87_460_499, Timestamp = new DateTime(2026, 11, 6, 22, 16, 53) } },
            FlatenedNBT = new() { { "uid", "fd9ebad77415" }, { "uuid", "b1ea4976-a0e6-4a29-86c3-fd9ebad77415" } }
        };
    }

    /// <summary>
    /// Tracker whose auction api knows the recorded sale history of the claw: an older standalone purchase by
    /// someone else, the PET_SNAIL holding it that the seller bought, and the sell itself
    /// </summary>
    private static TrackerService QuickClawTracker(List<PastFlip> savedFlips, Mock<PlayerState.Client.Api.IItemsApi> items, Mock<PlayerState.Client.Api.ITransactionApi> transactions)
    {
        var sell = QuickClawSell();
        var history = new List<Api.Client.Model.ItemSell>
        {
            new(seller: "20000000000000000000000000000002", uuid: OldQuickClawPurchase, buyer: "40000000000000000000000000000004", itemTag: "PET_ITEM_QUICK_CLAW", highestBid: 75_999_998, timestamp: new DateTime(2026, 10, 28, 0, 11, 24)),
            new(seller: "50000000000000000000000000000005", uuid: SnailWithClawPurchase, buyer: QuickClawOwner, itemTag: "PET_SNAIL", highestBid: 34_000_000, timestamp: new DateTime(2026, 11, 6, 22, 11, 31)),
            new(seller: QuickClawOwner, uuid: sell.Uuid, buyer: "30000000000000000000000000000003", itemTag: "PET_ITEM_QUICK_CLAW", highestBid: 87_460_499, timestamp: sell.End)
        };
        var storage = new Mock<FlipStorageService>(null, null, null);
        storage.Setup(x => x.SaveFlip(It.IsAny<PastFlip>())).Callback<PastFlip>(savedFlips.Add).Returns(Task.CompletedTask);
        storage.Setup(x => x.GetFlips(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<PastFlip>());
        var changes = new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null);
        changes.Setup(x => x.GetChanges(It.IsAny<SaveAuction>(), It.IsAny<SaveAuction>()))
            .ReturnsAsync(new List<PastFlip.ProfitChange> { new("ah tax", -2_625_014) });
        transactions.Setup(x => x.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, List<long>>());
        var auctions = new Mock<Api.Client.Api.IAuctionsApi>();
        // the batch lookup only matches the uid key, not heldItemUuid, so the pet purchase is missing there
        auctions.Setup(x => x.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<Api.Client.Model.InventoryBatchLookup>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Dictionary<string, List<Api.Client.Model.ItemSell>>>(
                System.Net.HttpStatusCode.OK, null, new Dictionary<string, List<Api.Client.Model.ItemSell>>
                {
                    { "fd9ebad77415", history.Where(s => s.ItemTag == "PET_ITEM_QUICK_CLAW").ToList() }
                }));
        auctions.Setup(x => x.ApiAuctionsUidUidSoldGetAsync("fd9ebad77415", It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(history);
        auctions.Setup(x => x.ApiAuctionAuctionUuidGetWithHttpInfoAsync(OldQuickClawPurchase, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Api.Client.Model.ColorSaveAuction>(
                System.Net.HttpStatusCode.OK, new Api.Client.Client.Multimap<string, string>(), null, OldQuickClawBuy));
        auctions.Setup(x => x.ApiAuctionAuctionUuidGetWithHttpInfoAsync(SnailWithClawPurchase, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Api.Client.Model.ColorSaveAuction>(
                System.Net.HttpStatusCode.OK, new Api.Client.Client.Multimap<string, string>(), null, SnailWithClawBuy));

        return new TrackerService(null, NullLogger<TrackerService>.Instance, auctions.Object, null, null,
            changes.Object, storage.Object, new ActivitySource("test"), null, null,
            new Mock<Settings.Client.Api.ISettingsApi>().Object,
            items.Object, transactions.Object,
            new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null));
    }

    private static string OldQuickClawBuy = """
    {"enchantments":[],"uuid":"89d57151966a47f482d64d9e2fb364e6","count":1,"startingBid":75999998,"tag":"PET_ITEM_QUICK_CLAW","itemName":"Quick Claw","start":"2026-10-27T23:51:26","end":"2026-10-28T00:11:24","auctioneerId":"20000000000000000000000000000002","highestBidAmount":75999998,"bids":[{"bidder":"40000000000000000000000000000004","amount":75999998,"timestamp":"2026-10-28T00:11:24"}],"anvilUses":0,"reforge":"None","category":"MISC","tier":"LEGENDARY","bin":true,"flatNbt":{"uid":"fd9ebad77415","uuid":"b1ea4976-a0e6-4a29-86c3-fd9ebad77415"}}
    """;

    /// <summary>
    /// The pet auction the seller bought holding the quick claw (flat NBT as recorded, pet uuid fields left out)
    /// </summary>
    private static string SnailWithClawBuy = """
    {"enchantments":[],"uuid":"21ee3986ff4a4d3b828151952dd08143","count":1,"startingBid":34000000,"tag":"PET_SNAIL","start":"2026-11-06T22:10:56","end":"2026-11-06T22:11:31","auctioneerId":"50000000000000000000000000000005","highestBidAmount":34000000,"bids":[{"bidder":"10000000000000000000000000000001","amount":34000000,"timestamp":"2026-11-06T22:11:31"}],"anvilUses":0,"reforge":"None","category":"MISC","tier":"LEGENDARY","bin":true,"flatNbt":{"active":"False","candyUsed":"0","exp":"37583455.36937953","heldItem":"PET_ITEM_QUICK_CLAW","hideInfo":"False","hideRightClick":"False","noMove":"False","petSoulbound":"False","tier":"LEGENDARY","type":"SNAIL","uid":"84b941b1ce4e","uuid":"c8701ef0-4bd2-4ab2-884a-84b941b1ce4e"}}
    """;

    private static string GriffinBuy = """
    {"enchantments":[],"uuid":"eb67974a5dd3400dbe6e31773177763e","count":1,"startingBid":150000000,"tag":"PET_GRIFFIN","itemName":"[Lvl 99] Griffin","start":"2026-06-25T05:30:56","end":"2026-06-25T05:33:07","auctioneerId":"a00cd46615d94bcf8b9688c17d67c85b","profileId":"cae80da3a69944ce871fbdbafd382286","highestBidAmount":150000000,"bids":[{"bidder":"c9ae33b7f1a24ecc8f11194e34bcd2e1","profileId":"0efc3901ea93453fb44b824106f45a32","amount":150000000,"timestamp":"2026-06-25T05:33:07"}],"anvilUses":0,"reforge":"None","category":"MISC","tier":"MYTHIC","bin":true,"flatNbt":{"type":"GRIFFIN","active":"False","exp":"24662721.152631305","tier":"MYTHIC","heldItem":"PET_ITEM_LUCKY_CLOVER","candyUsed":"0","uid":"2c9f22da49c2","uuid":"7aa35889-dcf6-485c-86fb-2c9f22da49c2"}}
    """;

    [Test]
    public async Task MultiItemTrade()
    {
        var trade = JsonConvert.DeserializeObject<Models.TradeModel>(FullTrade);
        var sniperclient = new Mock<ISniperClient>();
        sniperclient.Setup(s => s.GetPrices(It.IsAny<IEnumerable<Core.SaveAuction>>())).ReturnsAsync(new List<Sniper.Client.Model.PriceEstimate>
        {
            new (){Median = 200000000},
            new (){Median = 100000000},
            new (){Median = 100000000},
            new (){Median = 200000000},
            new (){Median = 50000000}
        });
        var service = new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, sniperclient.Object);
        var auction = await service.ConvertToDummyAuctions(trade);
        auction.Should().HaveCount(5);
        auction[0].ItemName.Should().Be("§dJaded Boots of Divan");
        auction[0].HighestBidAmount.Should().Be(400000000); // each item traded for double of the value
    }

    [Test]
    public async Task TradeToAuctionSaleUsesSellerTradeTimestamp()
    {
        var sell = JsonConvert.DeserializeObject<ApiSaveAuction>(TradeToAuctionSale);
        var savedFlips = new List<PastFlip>();
        var mockFlipStorageService = new Mock<FlipStorageService>(null, null, null);
        mockFlipStorageService.Setup(x => x.SaveFlip(It.IsAny<PastFlip>()))
            .Callback<PastFlip>(flip => savedFlips.Add(flip))
            .Returns(Task.CompletedTask);

        var mockProfitChangeService = new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null);
        mockProfitChangeService.Setup(x => x.GetChanges(It.IsAny<SaveAuction>(), It.IsAny<SaveAuction>()))
            .ReturnsAsync(new List<PastFlip.ProfitChange>
            {
                new("placeholder", 0),
                new("placeholder-2", 0)
            });

        var mockTransactionApi = new Mock<PlayerState.Client.Api.ITransactionApi>();
        mockTransactionApi.Setup(x => x.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, List<long>>
            {
                { "64eb3f8f-ce59-49f6-8907-6537d04453d3", new List<long> { 1378321401406987 } }
            });
        mockTransactionApi.Setup(x => x.TransactionItemItemIdGetAsync(1378321401406987, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Transaction>>(TradeItemTransactions));
        mockTransactionApi.Setup(x => x.TransactionPlayerPlayerUuidGetAsync(
                Guid.Parse("20f00ed4-5b3e-4d76-b8e1-fe9984f5f17b"),
                1,
                new DateTime(2026, 5, 15, 8, 32, 17, 387),
                It.IsAny<int>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Transaction>>(SellerTradeWindow));

        var mockAuctionsApi = new Mock<Api.Client.Api.IAuctionsApi>();
        mockAuctionsApi.Setup(x => x.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<Api.Client.Model.InventoryBatchLookup>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Dictionary<string, List<Api.Client.Model.ItemSell>>>(
                System.Net.HttpStatusCode.OK,
                null,
                new Dictionary<string, List<Api.Client.Model.ItemSell>>
                {
                    {
                        "6537d04453d3",
                        new List<Api.Client.Model.ItemSell>
                        {
                            new(
                                seller: "20f00ed45b3e4d76b8e1fe9984f5f17b",
                                uuid: "a906790fdb1045f6856eacd76b618015",
                                buyer: "fb49036bb1654dcf994a93bbaa2bf4e9",
                                itemTag: "ATOMSPLIT_KATANA",
                                highestBid: 75_000_000,
                                timestamp: new DateTime(2026, 5, 15, 8, 55, 47))
                        }
                    }
                }));

        var mockItemsApi = new Mock<PlayerState.Client.Api.IItemsApi>();
        mockItemsApi.Setup(x => x.ApiItemsIdGetAsync(1378321401406987, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<PlayerState.Client.Model.Item>(TradeItemState));

        var trackerService = new TrackerService(
            null,
            NullLogger<TrackerService>.Instance,
            mockAuctionsApi.Object,
            null,
            null,
            mockProfitChangeService.Object,
            mockFlipStorageService.Object,
            new ActivitySource("test"),
            null,
            null,
            new Mock<Settings.Client.Api.ISettingsApi>().Object,
            mockItemsApi.Object,
            mockTransactionApi.Object,
            new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null)
        );

        await trackerService.IndexCassandra(new[] { sell });

        savedFlips.Should().ContainSingle();
        var flip = savedFlips.Single();
        flip.Flags.Should().HaveFlag(FlipFlags.ViaTrade);
        flip.ItemTag.Should().Be("ATOMSPLIT_KATANA");
        flip.SellPrice.Should().Be(75_000_000);
        flip.PurchaseCost.Should().Be(60_000_000);
        flip.PurchaseTime.Should().Be(new DateTime(2026, 5, 15, 8, 32, 17, 387));
        flip.PurchaseAuctionId.Should().Be(Guid.Empty);
    }

    [Test]
    public async Task TradeToTradeUsesBuyTradeNotSellTradeForPurchaseCost()
    {
        // Reproduces a trade->trade flip that was tracked wrong: the item was bought via trade for 785m
        // and later sold via trade for 840m, but the purchase cost was recorded as 840m (the sell value)
        // because the latest trade of the item (the sell) was used as the buy source.
        const long necronItemId = 1420525896051481;
        var player = Guid.Parse("4107089e-963a-4576-9e96-f32a2d75c530");
        var buyTime = new DateTime(2026, 5, 15, 9, 54, 54, 63);
        var sellTime = new DateTime(2026, 5, 15, 10, 4, 49, 957);

        var trade = JsonConvert.DeserializeObject<Models.TradeModel>(TradeToTradeSell);
        var savedFlips = new List<PastFlip>();

        var mockFlipStorageService = new Mock<FlipStorageService>(null, null, null);
        mockFlipStorageService.Setup(x => x.SaveFlip(It.IsAny<PastFlip>()))
            .Callback<PastFlip>(flip => savedFlips.Add(flip))
            .Returns(Task.CompletedTask);
        mockFlipStorageService.Setup(x => x.GetFlips(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new List<PastFlip>());

        var mockProfitChangeService = new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null);
        mockProfitChangeService.Setup(x => x.GetChanges(It.IsAny<SaveAuction>(), It.IsAny<SaveAuction>()))
            .ReturnsAsync(new List<PastFlip.ProfitChange>());

        var mockTransactionApi = new Mock<PlayerState.Client.Api.ITransactionApi>();
        mockTransactionApi.Setup(x => x.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, List<long>>());
        // both the buy trade (receive) and the sell trade (give) of the item, sell trade being the latest
        mockTransactionApi.Setup(x => x.TransactionItemItemIdGetAsync(necronItemId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Transaction>>(NecronItemTransactions));
        // window around the buy trade -> player paid 785m
        mockTransactionApi.Setup(x => x.TransactionPlayerPlayerUuidGetAsync(player, 1, buyTime, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Transaction>>(NecronBuyWindow));
        // window around the sell trade -> player received 840m (must NOT be used as buy cost)
        mockTransactionApi.Setup(x => x.TransactionPlayerPlayerUuidGetAsync(player, 1, sellTime, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Transaction>>(NecronSellWindow));

        var mockAuctionsApi = new Mock<Api.Client.Api.IAuctionsApi>();
        mockAuctionsApi.Setup(x => x.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<Api.Client.Model.InventoryBatchLookup>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Dictionary<string, List<Api.Client.Model.ItemSell>>>(
                System.Net.HttpStatusCode.OK,
                null,
                new Dictionary<string, List<Api.Client.Model.ItemSell>>
                {
                    {
                        "abcdef012345",
                        new List<Api.Client.Model.ItemSell>
                        {
                            // the item originally came from an auction won by someone else (not the player),
                            // the player then acquired it via trade
                            new(
                                seller: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                                uuid: "945c3850f81f4e0096278eb3b22ada1b",
                                buyer: "fb49036bb1654dcf994a93bbaa2bf4e9",
                                itemTag: "NECRON_CELESTIAL",
                                highestBid: 700_000_000,
                                timestamp: new DateTime(2026, 5, 15, 9, 50, 0))
                        }
                    }
                }));
        mockAuctionsApi.Setup(x => x.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Api.Client.Client.ApiResponse<Api.Client.Model.ColorSaveAuction>(
                System.Net.HttpStatusCode.OK,
                new Api.Client.Client.Multimap<string, string>(),
                null,
                OriginAuction));

        var mockItemsApi = new Mock<PlayerState.Client.Api.IItemsApi>();
        mockItemsApi.Setup(x => x.ApiItemsFindUuidPostAsync(It.IsAny<List<PlayerState.Client.Model.ItemIdSearch>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<List<PlayerState.Client.Model.Item>>("[" + NecronItemState + "]"));
        mockItemsApi.Setup(x => x.ApiItemsIdGetAsync(necronItemId, It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(JsonConvert.DeserializeObject<PlayerState.Client.Model.Item>(NecronItemState));

        var trackerService = new TrackerService(
            null,
            NullLogger<TrackerService>.Instance,
            mockAuctionsApi.Object,
            null,
            null,
            mockProfitChangeService.Object,
            mockFlipStorageService.Object,
            new ActivitySource("test"),
            null,
            null,
            new Mock<Settings.Client.Api.ISettingsApi>().Object,
            mockItemsApi.Object,
            mockTransactionApi.Object,
            new RepresentationConverter(NullLogger<RepresentationConverter>.Instance, null)
        );

        await trackerService.AddTrades(new[] { trade });

        savedFlips.Should().ContainSingle();
        var flip = savedFlips.Single();
        flip.Flags.Should().HaveFlag(FlipFlags.ViaTrade);
        flip.ItemTag.Should().Be("NECRON_CELESTIAL");
        flip.SellPrice.Should().Be(840_000_000);
        flip.PurchaseCost.Should().Be(785_000_000); // was wrongly 840_000_000 (the sell trade value)
        flip.Profit.Should().BePositive();
    }

    private static string TradeToTradeSell = """
    {
        "UserId": "1",
        "MinecraftUuid": "4107089e-963a-4576-9e96-f32a2d75c530",
        "Spent": [
            {
                "Id": 1420525896051481,
                "ItemName": "§dCelestial Necron's Helmet Skin",
                "Tag": "NECRON_CELESTIAL",
                "ExtraAttributes": {
                    "uid": "abcdef012345",
                    "uuid": "1234abcd-1234-1234-1234-abcdef012345",
                    "timestamp": 1759236287546,
                    "tier": 5
                },
                "Enchantments": null,
                "Color": null,
                "Description": "§7Celestial Necron's Helmet Skin\n\n§d§l§ka§r §d§lMYTHIC §d§l§ka",
                "Count": 1
            }
        ],
        "Received": [
            {
                "Id": null,
                "ItemName": "§6840M coins",
                "Tag": null,
                "ExtraAttributes": null,
                "Enchantments": null,
                "Color": null,
                "Description": "§7Lump-sum amount\n\n§6Total Coins Offered:\n§7840M\n§8(840,000,000)",
                "Count": 1
            }
        ],
        "OtherSide": "someone",
        "TimeStamp": "2026-05-15T10:04:49.957Z"
    }
    """;

    private static string NecronItemTransactions = """
    [
        {
            "playerUuid": "4107089e-963a-4576-9e96-f32a2d75c530",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 33,
            "itemId": 1420525896051481,
            "amount": 1,
            "timeStamp": "2026-05-15T09:54:54.063"
        },
        {
            "playerUuid": "4107089e-963a-4576-9e96-f32a2d75c530",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 34,
            "itemId": 1420525896051481,
            "amount": 1,
            "timeStamp": "2026-05-15T10:04:49.957"
        }
    ]
    """;

    private static string NecronBuyWindow = """
    [
        {
            "playerUuid": "4107089e-963a-4576-9e96-f32a2d75c530",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 33,
            "itemId": 1420525896051481,
            "amount": 1,
            "timeStamp": "2026-05-15T09:54:54.063"
        },
        {
            "playerUuid": "4107089e-963a-4576-9e96-f32a2d75c530",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 34,
            "itemId": 1000001,
            "amount": 7850000000,
            "timeStamp": "2026-05-15T09:54:54.063"
        }
    ]
    """;

    private static string NecronSellWindow = """
    [
        {
            "playerUuid": "4107089e-963a-4576-9e96-f32a2d75c530",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 34,
            "itemId": 1420525896051481,
            "amount": 1,
            "timeStamp": "2026-05-15T10:04:49.957"
        },
        {
            "playerUuid": "4107089e-963a-4576-9e96-f32a2d75c530",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 33,
            "itemId": 1000001,
            "amount": 8400000000,
            "timeStamp": "2026-05-15T10:04:49.957"
        }
    ]
    """;

    private static string NecronItemState = """
    {
        "id": 1420525896051481,
        "itemName": "§dCelestial Necron's Helmet Skin",
        "tag": "NECRON_CELESTIAL",
        "extraAttributes": {
            "uid": "abcdef012345",
            "uuid": "1234abcd-1234-1234-1234-abcdef012345",
            "timestamp": 1759236287546,
            "tier": 5
        },
        "enchantments": {},
        "color": null,
        "description": null,
        "count": 1
    }
    """;

    private static string OriginAuction = """
    {
        "uuid": "945c3850f81f4e0096278eb3b22ada1b",
        "count": 1,
        "startingBid": 700000000,
        "tag": "NECRON_CELESTIAL",
        "itemName": "§dCelestial Necron's Helmet Skin",
        "start": "2026-05-15T09:30:00",
        "end": "2026-05-15T09:40:00",
        "auctioneerId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "highestBidAmount": 700000000,
        "bids": [{"bidder":"fb49036bb1654dcf994a93bbaa2bf4e9","amount":700000000,"timestamp":"2026-05-15T09:40:00"}],
        "nbtData": {"data": {"uid":"abcdef012345","uuid":"1234abcd-1234-1234-1234-abcdef012345"}},
        "flatNbt": {"uid":"abcdef012345","uuid":"1234abcd-1234-1234-1234-abcdef012345"},
        "tier": "MYTHIC",
        "bin": true
    }
    """;

    private static string FullTrade = """
    {
    "UserId": "627115",
    "MinecraftUuid": "5e76d11b-f0d9-463a-b233-0bba2e8213d3",
    "Spent": [
        {
            "Id": null,
            "ItemName": "§dJaded Boots of Divan",
            "Tag": "DIVAN_BOOTS",
            "ExtraAttributes": {
                "rarity_upgrades": 1,
                "gems": {
                    "JADE_1": "PERFECT",
                    "JADE_0": "PERFECT",
                    "unlocked_slots": [
                        "AMBER_0",
                        "AMBER_1",
                        "JADE_0",
                        "JADE_1",
                        "TOPAZ_0"
                    ],
                    "AMBER_0": "PERFECT",
                    "AMBER_1": "PERFECT",
                    "TOPAZ_0": "PERFECT"
                },
                "runes": {
                    "COUTURE": 3
                },
                "modifier": "jaded",
                "uid": "59f4ffdca1b9",
                "uuid": "889ace16-2794-4971-8e6d-59f4ffdca1b9",
                "timestamp": 1720685512944,
                "tier": 8
            },
            "Enchantments": {
                "depth_strider": 3,
                "rejuvenate": 5,
                "growth": 5,
                "protection": 5
            },
            "Color": null,
            "Description": "§7Health: §a+155\n§7Defense: §a+130\n§7Mining Speed: §a+340 §9(+60) §d(+200)\n§7Mining Fortune: §a+160 §9(+30) §d(+100)\n§7Pristine: §a+2 §d(+2)\n§7Health Regen: §a+10\n §6[§6⸕§6] §6[§a☘§6] §6[§6⸕§6] §6[§a☘§6] §6[§e✧§6]\n\n§9Depth Strider III\n§7Reduces how much you are slowed in\n§7the water by §a100%§7.\n§9Growth V\n§7Grants §a+75 §c❤ Health§7.\n§9Protection V\n§7Grants §a+20 §a❈ Defense§7.\n§9Rejuvenate V\n§7Grants §c+10❣ Health Regen§7.\n\n§6◆ Couture Rune III\n\n§d§l§ka§r §d§l§d§lMYTHIC BOOTS §d§l§ka",
            "Count": 1
        },
        {
            "Id": null,
            "ItemName": "§dAuspicious Titanium Drill DR-X655",
            "Tag": "TITANIUM_DRILL_4",
            "ExtraAttributes": {
                "rarity_upgrades": 1,
                "polarvoid": 5,
                "drill_fuel": 29134,
                "modifier": "auspicious",
                "compact_blocks": 146684,
                "uuid": "ed271eec-f932-4277-9a01-65600a767f2c",
                "drill_part_upgrade_module": "goblin_omelette_sunny_side",
                "drill_part_engine": "amber_polished_drill_engine",
                "gems": {
                    "JADE_0": "PERFECT",
                    "MINING_0": "PERFECT",
                    "unlocked_slots": [
                        "JADE_0",
                        "MINING_0"
                    ],
                    "AMBER_0": "PERFECT",
                    "MINING_0_gem": "TOPAZ"
                },
                "uid": "65600a767f2c",
                "drill_part_fuel_tank": "perfectly_cut_fuel_tank",
                "timestamp": 1723785055498,
                "tier": 8
            },
            "Enchantments": {
                "efficiency": 5,
                "smelting_touch": 1,
                "fortune": 4,
                "compact": 7,
                "pristine": 5,
                "ultimate_wise": 5,
                "experience": 4
            },
            "Color": null,
            "Description": "§8Breaking Power 10\n\n§7Damage: §c+75\n§7Mining Speed: §a+2,210 §9[+50] §9(+60) §d(+100)\n§7Mining Fortune: §a+373 §9(+8) §d(+50)\n§7Pristine: §a+7 §d(+2)\n§7Mining Wisdom: §a+7\n §6[§6⸕§6] §6[§a☘§6] §6[§e✦§6]\n\n§9§d§lUltimate Wise V\n§9Compact VII §8146,684\n§9Efficiency V\n§9Experience IV\n§9Fortune IV\n§9Pristine V\n§9Smelting Touch I\n\n§aPerfectly-Cut Fuel Tank\n§7Increases the fuel capacity to §2100,000§7.\n\n§aAmber-Polished Drill Engine\n§7Grants §a§6+400⸕ Mining Speed§7.\n§7Grants §a§6+100☘ Mining Fortune§7.\n\n§aSunny Side Goblin Egg Part\n§7Grants §a+50 §6☘ Mining Fortune§7, but fuel\n§7consumption is doubled.\n\n§7Fuel: §229,134§8/100k\n\n§6Ability: Mining Speed Boost  §e§lRIGHT CLICK\n§7Grants §a+§a300% §6⸕ Mining Speed §7for\n§7§a20s§7.\n§8Cooldown: §a120s\n\n§9Auspicious Bonus\n§7Grants §a+8 §6☘ Mining Fortune§7, which\n§7increases your chance for multiple\n§7drops.\n\n§d§l§ka§r §d§l§d§lMYTHIC DRILL §d§l§ka",
            "Count": 1
        },
        {
            "Id": null,
            "ItemName": "§dJaded Chestplate of Divan",
            "Tag": "DIVAN_CHESTPLATE",
            "ExtraAttributes": {
                "rarity_upgrades": 1,
                "gems": {
                    "JADE_1": "PERFECT",
                    "JADE_0": "PERFECT",
                    "unlocked_slots": [
                        "AMBER_0",
                        "AMBER_1",
                        "JADE_0",
                        "JADE_1",
                        "TOPAZ_0"
                    ],
                    "AMBER_0": "PERFECT",
                    "AMBER_1": "PERFECT",
                    "TOPAZ_0": "PERFECT"
                },
                "modifier": "jaded",
                "uid": "f5dca5b4b191",
                "uuid": "a6f85bef-2cfb-4f4b-bda2-f5dca5b4b191",
                "timestamp": 1715515396718,
                "tier": 8
            },
            "Enchantments": {
                "rejuvenate": 5,
                "growth": 5,
                "protection": 5
            },
            "Color": null,
            "Description": "§7Health: §a+275\n§7Defense: §a+150\n§7Mining Speed: §a+340 §9(+60) §d(+200)\n§7Mining Fortune: §a+160 §9(+30) §d(+100)\n§7Pristine: §a+2 §d(+2)\n§7Health Regen: §a+10\n §6[§6⸕§6] §6[§a☘§6] §6[§6⸕§6] §6[§a☘§6] §6[§e✧§6]\n\n§9Growth V\n§7Grants §a+75 §c❤ Health§7.\n§9Protection V\n§7Grants §a+20 §a❈ Defense§7.\n§9Rejuvenate V\n§7Grants §c+10❣ Health Regen§7.\n\n§d§l§ka§r §d§l§d§lMYTHIC CHESTPLATE §d§l§ka",
            "Count": 1
        },
        {
            "Id": null,
            "ItemName": "§dJaded Leggings of Divan",
            "Tag": "DIVAN_LEGGINGS",
            "ExtraAttributes": {
                "rarity_upgrades": 1,
                "gems": {
                    "JADE_1": "PERFECT",
                    "JADE_0": "PERFECT",
                    "unlocked_slots": [
                        "AMBER_0",
                        "AMBER_1",
                        "JADE_0",
                        "JADE_1",
                        "TOPAZ_0"
                    ],
                    "AMBER_0": "PERFECT",
                    "AMBER_1": "PERFECT",
                    "TOPAZ_0": "PERFECT"
                },
                "modifier": "jaded",
                "uid": "0929f98c58b9",
                "uuid": "109f4072-f178-4851-8cf6-0929f98c58b9",
                "timestamp": 1715341196073,
                "tier": 8
            },
            "Enchantments": {
                "rejuvenate": 5,
                "protection": 5,
                "growth": 5
            },
            "Color": null,
            "Description": "§7Health: §a+205\n§7Defense: §a+190\n§7Mining Speed: §a+340 §9(+60) §d(+200)\n§7Mining Fortune: §a+160 §9(+30) §d(+100)\n§7Pristine: §a+2 §d(+2)\n§7Health Regen: §a+10\n §6[§6⸕§6] §6[§a☘§6] §6[§6⸕§6] §6[§a☘§6] §6[§e✧§6]\n\n§9Growth V\n§7Grants §a+75 §c❤ Health§7.\n§9Protection V\n§7Grants §a+20 §a❈ Defense§7.\n§9Rejuvenate V\n§7Grants §c+10❣ Health Regen§7.\n\n§d§l§ka§r §d§l§d§lMYTHIC LEGGINGS §d§l§ka",
            "Count": 1
        },
        {
            "Id": null,
            "ItemName": "§dJaded Helmet of Divan",
            "Tag": "DIVAN_HELMET",
            "ExtraAttributes": {
                "rarity_upgrades": 1,
                "gems": {
                    "JADE_1": "PERFECT",
                    "JADE_0": "PERFECT",
                    "unlocked_slots": [
                        "AMBER_0",
                        "AMBER_1",
                        "JADE_0",
                        "JADE_1",
                        "TOPAZ_0"
                    ],
                    "AMBER_0": "PERFECT",
                    "AMBER_1": "PERFECT",
                    "TOPAZ_0": "PERFECT"
                },
                "modifier": "jaded",
                "uid": "3c6846979240",
                "uuid": "232aa3f5-ff5e-4538-88bc-3c6846979240",
                "timestamp": 1715884465343,
                "tier": 8
            },
            "Enchantments": {
                "rejuvenate": 5,
                "protection": 5,
                "growth": 5,
                "respiration": 3,
                "aqua_affinity": 1
            },
            "Color": null,
            "Description": "§7Health: §a+175\n§7Defense: §a+150\n§7Mining Speed: §a+340 §9(+60) §d(+200)\n§7Mining Fortune: §a+160 §9(+30) §d(+100)\n§7Pristine: §a+2 §d(+2)\n§7Health Regen: §a+10\n §6[§6⸕§6] §6[§a☘§6] §6[§6⸕§6] §6[§a☘§6] §6[§e✧§6]\n\n§9Aqua Affinity I\n§7Increases your underwater mining\n§7rate.\n§9Growth V\n§7Grants §a+75 §c❤ Health§7.\n§9Protection V\n§7Grants §a+20 §a❈ Defense§7.\n§9Rejuvenate V\n§7Grants §c+10❣ Health Regen§7.\n§9Respiration III\n§7Extends your underwater breathing\n§7time by §a45s§7.\n\n§d§l§ka§r §d§l§d§lMYTHIC HELMET §d§l§ka",
            "Count": 1
        }
    ],
    "Received": [
        {
            "Id": null,
            "ItemName": "§61B coins",
            "Tag": null,
            "ExtraAttributes": null,
            "Enchantments": null,
            "Color": null,
            "Description": "§7Lump-sum amount\n\n§6Total Coins Offered:\n§71.3B\n§8(1,300,000,000)",
            "Count": 10
        },
        {
            "Id": null,
            "ItemName": "§6300M coins",
            "Tag": null,
            "ExtraAttributes": null,
            "Enchantments": null,
            "Color": null,
            "Description": "§7Lump-sum amount\n\n§6Total Coins Offered:\n§71.3B\n§8(1,300,000,000)",
            "Count": 3
        }
    ],
    "OtherSide": "Lexingtoni",
    "TimeStamp": "2024-09-16T10:09:20.5472495Z"
    }
    """;

    [Test]
    public async Task MultiItemTradeSellEachItemStoredAsSeparateFlip()
    {
        // Arrange
        var trade = JsonConvert.DeserializeObject<Models.TradeModel>(ThreeItemTrade);
        trade.TimeStamp = DateTime.UtcNow;
        var savedFlips = new List<PastFlip>();
        
        // Mock all required services
        var mockSniperClient = new Mock<ISniperClient>();
        mockSniperClient.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ReturnsAsync(new List<Sniper.Client.Model.PriceEstimate>
            {
                new (){Median = 55951748}, 
                new (){Median = 52680000}, 
                new (){Median = 57628256}  
            });
        
        var mockRepresentationConverter = new RepresentationConverter(
            NullLogger<RepresentationConverter>.Instance, 
            mockSniperClient.Object);
        
        var mockFlipStorageService = new Mock<FlipStorageService>(null, null, null);
        mockFlipStorageService.Setup(x => x.SaveFlip(It.IsAny<PastFlip>()))
            .Callback<PastFlip>(flip => savedFlips.Add(flip))
            .Returns(Task.CompletedTask);
        mockFlipStorageService.Setup(x => x.GetFlips(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new List<PastFlip>());
        
        var mockProfitChangeService = new Mock<ProfitChangeService>(null, null, null, null, null, null, null, null, null);
        mockProfitChangeService.Setup(x => x.GetChanges(It.IsAny<SaveAuction>(), It.IsAny<SaveAuction>()))
            .ReturnsAsync(new List<PastFlip.ProfitChange>());
        
        var mockTransactionApi = new Mock<PlayerState.Client.Api.ITransactionApi>();
        mockTransactionApi.Setup(x => x.TransactionUuidItemIdPostAsync(It.IsAny<List<Guid>>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, List<long>>());
        
        var mockAuctionsApi = new Mock<Api.Client.Api.IAuctionsApi>();
        // Map UIDs from trade items to purchase UUIDs (without dashes for GetId compatibility)
        var uidToPurchaseUuid = new Dictionary<string, string>
        {
            {"6c637a2f2348", "1267927d5ab34def93416c637a2f2348"}, // Leggings
            {"cdfb42282c37", "a61dcf9372ac47aa98e8cdfb42282c37"}, // Boots
            {"56620299aee5", "d13b0ccf615c4d9093db56620299aee5"}  // Helmet
        };
        
        mockAuctionsApi.Setup(x => x.ApiAuctionsUidsSoldPostWithHttpInfoAsync(It.IsAny<Api.Client.Model.InventoryBatchLookup>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync((Api.Client.Model.InventoryBatchLookup lookup, int operationIndex, System.Threading.CancellationToken ct) =>
            {
                var data = new Dictionary<string, List<Api.Client.Model.ItemSell>>();
                foreach (var uid in lookup.Uuids)
                {
                    if (uidToPurchaseUuid.TryGetValue(uid, out var purchaseUuid))
                    {
                        data[uid] = new List<Api.Client.Model.ItemSell>
                        {
                            new Api.Client.Model.ItemSell(
                                seller: "somesellerid",
                                uuid: purchaseUuid,
                                buyer: "8fb6da3fe4ba4530bcf58c1c10740b49",
                                itemTag: "TEST_ITEM",
                                highestBid: 45_000_000,
                                timestamp: DateTime.UtcNow.AddDays(-10))
                        };
                    }
                }
                
                return new Api.Client.Client.ApiResponse<Dictionary<string, List<Api.Client.Model.ItemSell>>>(
                    System.Net.HttpStatusCode.OK,
                    null,
                    data);
            });
        
        // Mock GetAuction call for each purchase
        // create inverse mapping purchaseUuid -> uid so GetAuction mock can include the correct uid
        var purchaseToUid = uidToPurchaseUuid.ToDictionary(kv => kv.Value, kv => kv.Key);
        mockAuctionsApi.Setup(x => x.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .Returns((string uuid, int operationIndex, System.Threading.CancellationToken ct) =>
            {
                // Return different auction based on which UUID is requested
                var (tag, itemName) = uuid switch
                {
                    "1267927d5ab34def93416c637a2f2348" => ("DIVAN_LEGGINGS", "§dJaded Leggings of Divan"),
                    "a61dcf9372ac47aa98e8cdfb42282c37" => ("DIVAN_BOOTS", "§dJaded Boots of Divan"),
                    "d13b0ccf615c4d9093db56620299aee5" => ("DIVAN_HELMET", "§dJaded Helmet of Divan"),
                    _ => ("TEST_ITEM", "§fTest Item")
                };

                var uidValue = purchaseToUid.TryGetValue(uuid, out var v) ? v : "testuid-" + uuid.Substring(0, 6);
                var auction = new SaveAuction
                {
                    Uuid = uuid,
                    Tag = tag,
                    ItemName = itemName,
                    HighestBidAmount = 45000000, // Each bought for ~45M
                    End = DateTime.UtcNow.AddDays(-15),
                    AuctioneerId = "somesellerid",
                    FlatenedNBT = new() { { "uid", uidValue } },
                    Bids = new() { new() { Bidder = "8fb6da3fe4ba4530bcf58c1c10740b49", Amount = 45000000 } }
                };
                var json = JsonConvert.SerializeObject(auction);

                var response = new Api.Client.Client.ApiResponse<Api.Client.Model.ColorSaveAuction>(
                    System.Net.HttpStatusCode.OK,
                    new Api.Client.Client.Multimap<string, string>(),
                    null,
                    json
                );
                return Task.FromResult(response);
            });
        
        
        var mockSettingsApi = new Mock<Settings.Client.Api.ISettingsApi>();
        
        var trackerService = new TrackerService(
            null,
            NullLogger<TrackerService>.Instance,
            mockAuctionsApi.Object,
            null, // FlipSumaryEventProducer can be null
            null, // scopeFactory can be null, will just skip database finder lookup
            mockProfitChangeService.Object,
            mockFlipStorageService.Object,
            new ActivitySource("test"),
            null,
            null,
            mockSettingsApi.Object,
            null,
            mockTransactionApi.Object,
            mockRepresentationConverter
        );
        
        // Act
        await trackerService.AddTrades(new[] { trade });
        
        // Assert
        savedFlips.Should().HaveCount(3, "each item in the multi-item trade should be stored as a separate flip");
        
        savedFlips.Should().Contain(f => f.ItemTag == "DIVAN_LEGGINGS", "leggings should be saved");
        savedFlips.Should().Contain(f => f.ItemTag == "DIVAN_BOOTS", "boots should be saved");
        savedFlips.Should().Contain(f => f.ItemTag == "DIVAN_HELMET", "helmet should be saved");
        
        savedFlips.Should().OnlyContain(f => f.Flipper == Guid.Parse("8fb6da3fe4ba4530bcf58c1c10740b49"));
        // Ensure each saved flip has a distinct item uid so Cassandra clustering key won't overwrite entries
        var uidCounts = savedFlips.GroupBy(f => f.Uid).ToDictionary(g => g.Key, g => g.Count());
        var duplicates = uidCounts.Where(kv => kv.Value > 1).ToList();
        if (duplicates.Any())
        {
            var msg = "Duplicate UIDs found: " + string.Join(", ", duplicates.Select(d => $"{d.Key} (count={d.Value})"));
            Assert.Fail(msg);
        }

        var totalSellPrice = savedFlips.Sum(f => f.SellPrice);
        totalSellPrice.Should().BeInRange(140999990, 141000010);
    }

    private static string ThreeItemTrade = """
    {
        "UserId": "140536",
        "MinecraftUuid": "8fb6da3f-e4ba-4530-bcf5-8c1c10740b49",
        "Spent": [
            {
                "Id": 1186389063216261,
                "ItemName": "§dJaded Leggings of Divan",
                "Tag": "DIVAN_LEGGINGS",
                "ExtraAttributes": {
                    "rarity_upgrades": 1,
                    "uid": "6c637a2f2348",
                    "uuid": "1267927d-5ab3-4def-9341-6c637a2f2348",
                    "timestamp": 1759236287546,
                    "tier": 8
                },
                "Enchantments": null,
                "Color": null,
                "Description": "§7Health: §c+130\n§7Defense: §a+170\n§7Mining Speed: §6+140 §9(+60)\n§7Mining Fortune: §6+60 §9(+30)\n§7Heat Resistance: §c+10\n §8[§8⸕§8] §8[§8☘§8] §8[§8⸕§8] §8[§8☘§8] §8[§8✧§8]\n\n§d§l§ka§r §d§lMYTHIC LEGGINGS §d§l§ka",
                "Count": 1
            },
            {
                "Id": 1186590488451261,
                "ItemName": "§dJaded Boots of Divan",
                "Tag": "DIVAN_BOOTS",
                "ExtraAttributes": {
                    "rarity_upgrades": 1,
                    "gems": {
                        "JADE_1": "ROUGH",
                        "JADE_0": "ROUGH",
                        "unlocked_slots": ["AMBER_0", "AMBER_1", "JADE_0", "JADE_1", "TOPAZ_0"],
                        "AMBER_0": "ROUGH",
                        "AMBER_1": "ROUGH",
                        "TOPAZ_0": "ROUGH"
                    },
                    "uid": "cdfb42282c37",
                    "uuid": "a61dcf93-72ac-47aa-98e8-cdfb42282c37",
                    "timestamp": 1750765097654,
                    "tier": 8
                },
                "Enchantments": {
                    "depth_strider": 3,
                    "feather_falling": 5,
                    "growth": 5
                },
                "Color": null,
                "Description": "§7Health: §c+155\n§7Defense: §a+110\n§7Mining Speed: §6+188 §9(+60) §d(+48)\n§7Pristine: §5+0.4 §d(+0.4)\n§7Mining Fortune: §6+84 §9(+30) §d(+24)\n§7Heat Resistance: §c+10\n §f[§6⸕§f] §f[§a☘§f] §f[§6⸕§f] §f[§a☘§f] §f[§e✧§f]\n\n§9Depth Strider III\n§7Reduces how much you are slowed in\n§7the water by §a100%§7.\n§9Feather Falling V\n§7Increases how high you can fall\n§7before taking fall damage by §a5§7 and\n§7reduces fall damage by §a25%§7.\n§9Growth V\n§7Grants §a+75 §c❤ Health§7.\n\n§d§l§ka§r §d§lMYTHIC BOOTS §d§l§ka",
                "Count": 1
            },
            {
                "Id": 1186590570989261,
                "ItemName": "§dJaded Helmet of Divan",
                "Tag": "DIVAN_HELMET",
                "ExtraAttributes": {
                    "rarity_upgrades": 1,
                    "hot_potato_count": 10,
                    "gems": {
                        "JADE_1": "ROUGH",
                        "JADE_0": "ROUGH",
                        "unlocked_slots": ["AMBER_0", "AMBER_1", "JADE_0", "JADE_1", "TOPAZ_0"],
                        "AMBER_0": "ROUGH",
                        "AMBER_1": "ROUGH",
                        "TOPAZ_0": "ROUGH"
                    },
                    "uid": "56620299aee5",
                    "uuid": "d13b0ccf-615c-4d90-93db-56620299aee5",
                    "timestamp": 1629573420000,
                    "tier": 8
                },
                "Enchantments": {
                    "ultimate_last_stand": 5,
                    "protection": 5,
                    "growth": 5,
                    "respiration": 3,
                    "aqua_affinity": 1
                },
                "Color": null,
                "Description": "§7Health: §c+215 §e(+40)\n§7Defense: §a+170 §e(+20)\n§7Mining Speed: §6+188 §9(+60) §d(+48)\n§7Pristine: §5+0.4 §d(+0.4)\n§7Mining Fortune: §6+84 §9(+30) §d(+24)\n§7Heat Resistance: §c+10\n§7Respiration: §3+45\n §f[§6⸕§f] §f[§a☘§f] §f[§6⸕§f] §f[§a☘§f] §f[§e✧§f]\n\n§9§d§lLast Stand V\n§7Gain §a+25% §a❈ Defense §7when hit while\n§7below §c40%❤§7.\n§9Aqua Affinity I\n§7Increases your underwater mining\n§7rate.\n§9Growth V\n§7Grants §a+75 §c❤ Health§7.\n§9Protection V\n§7Grants §a+20 §a❈ Defense§7.\n§9Respiration III\n§7Grants §3+45⚶ Respiration§7, which\n§7increases the amount of time you\n§7can stay under water.\n\n§d§l§ka§r §d§lMYTHIC HELMET §d§l§ka",
                "Count": 1
            }
        ],
        "Received": [
            {
                "Id": null,
                "ItemName": "§6141M coins",
                "Tag": null,
                "ExtraAttributes": null,
                "Enchantments": null,
                "Color": null,
                "Description": "§7Lump-sum amount\n\n§6Total Coins Offered:\n§7141M\n§8(141,000,000)",
                "Count": 2
            }
        ],
        "OtherSide": "imjustcake",
        "TimeStamp": "2025-10-05T09:58:38.4644449Z"
    }
    """;

    private static string TradeItemTransactions = """
    [
        {
            "playerUuid": "e05d65be-432c-43c9-8b2f-c99684bccfc8",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 34,
            "itemId": 1378321401406987,
            "amount": 1,
            "timeStamp": "2026-05-15T06:49:36.346"
        },
        {
            "playerUuid": "20f00ed4-5b3e-4d76-b8e1-fe9984f5f17b",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 33,
            "itemId": 1378321401406987,
            "amount": 1,
            "timeStamp": "2026-05-15T08:32:17.387"
        },
        {
            "playerUuid": "9d60a2a9-39aa-4971-acba-652fcd457a45",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 34,
            "itemId": 1378321401406987,
            "amount": 1,
            "timeStamp": "2026-05-15T08:32:17.43"
        }
    ]
    """;

    private static string SellerTradeWindow = """
    [
        {
            "playerUuid": "20f00ed4-5b3e-4d76-b8e1-fe9984f5f17b",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 33,
            "itemId": 1378321401406987,
            "amount": 1,
            "timeStamp": "2026-05-15T08:32:17.387"
        },
        {
            "playerUuid": "20f00ed4-5b3e-4d76-b8e1-fe9984f5f17b",
            "profileUuid": "00000000-0000-0000-0000-000000000000",
            "type": 34,
            "itemId": 1000001,
            "amount": 600000000,
            "timeStamp": "2026-05-15T08:32:17.387"
        }
    ]
    """;

    private static string TradeItemState = """
    {
        "id": 1378321401406987,
        "itemName": "§dFabled Atomsplit Katana",
        "tag": "ATOMSPLIT_KATANA",
        "extraAttributes": {
            "rarity_upgrades": 1,
            "gems": {
                "unlocked_slots": ["JASPER_0"],
                "JASPER_0": "FINE"
            },
            "uuid": "64eb3f8f-ce59-49f6-8907-6537d04453d3",
            "champion_combat_xp": 4968301.7053270275,
            "uid": "6537d04453d3",
            "modifier": "fabled",
            "hot_potato_count": 10,
            "timestamp": 1768006632626,
            "tier": 8
        },
        "enchantments": {
            "bane_of_arthropods": 6,
            "champion": 10,
            "critical": 6,
            "cubism": 5,
            "dragon_hunter": 5,
            "ender_slayer": 6,
            "experience": 4,
            "fire_aspect": 3,
            "first_strike": 4,
            "giant_killer": 6,
            "impaling": 5,
            "lethality": 6,
            "life_steal": 4,
            "looting": 4,
            "luck": 6,
            "PROSECUTE": 5,
            "scavenger": 5,
            "sharpness": 6,
            "smite": 6,
            "thunderlord": 6,
            "ultimate_swarm": 4,
            "vampirism": 5,
            "venomous": 6
        },
        "color": null,
        "description": null,
        "count": 1
    }
    """;

    private static string TradeToAuctionSale = """
    {
        "enchantments": [
            {"color":"§d","value":7999999,"type":"ultimate_swarm","level":4},
            {"color":"§5","value":7373124,"type":"champion","level":10},
            {"color":"§9","value":699996,"type":"looting","level":4},
            {"color":"§5","value":685137,"type":"sharpness","level":6},
            {"color":"§9","value":574963,"type":"experience","level":4},
            {"color":"§5","value":430138,"type":"venomous","level":6},
            {"color":"§5","value":365144,"type":"giant_killer","level":6},
            {"color":"§5","value":283036,"type":"scavenger","level":5},
            {"color":"§5","value":197803,"type":"ender_slayer","level":6},
            {"color":"§5","value":91695,"type":"lethality","level":6},
            {"color":"§5","value":76019,"type":"thunderlord","level":6},
            {"color":"§5","value":74998,"type":"fire_aspect","level":3},
            {"color":"§9","value":63457,"type":"life_steal","level":4},
            {"color":"§5","value":56994,"type":"bane_of_arthropods","level":6},
            {"color":"§5","value":55543,"type":"smite","level":6},
            {"color":"§5","value":27998,"type":"luck","level":6},
            {"color":"§5","value":14408,"type":"critical","level":6},
            {"color":"§9","value":-1,"type":"impaling","level":5},
            {"color":"§9","value":-1,"type":"vampirism","level":5},
            {"color":"§9","value":-1,"type":"first_strike","level":4},
            {"color":"§9","value":-1,"type":"dragon_hunter","level":5},
            {"color":"§9","value":-1,"type":"cubism","level":5},
            {"color":"§9","value":-1,"type":"prosecute","level":5}
        ],
        "uuid": "a906790fdb1045f6856eacd76b618015",
        "count": 1,
        "startingBid": 75000000,
        "tag": "ATOMSPLIT_KATANA",
        "itemName": "Fabled Atomsplit Katana",
        "start": "2026-05-15T08:43:16",
        "end": "2026-05-15T08:55:47",
        "auctioneerId": "20f00ed45b3e4d76b8e1fe9984f5f17b",
        "profileId": "21d8418e7c6f423a9a93b881ec0c657d",
        "coop": null,
        "coopMembers": null,
        "highestBidAmount": 75000000,
        "bids": [
            {
                "bidder": "fb49036bb1654dcf994a93bbaa2bf4e9",
                "profileId": "5ed2d23ecf2b4cdd84af77b69874d94b",
                "amount": 75000000,
                "timestamp": "2026-05-15T08:55:47"
            }
        ],
        "anvilUses": 0,
        "nbtData": {
            "data": {
                "rarity_upgrades": 1,
                "hpc": 10,
                "gems": {
                    "JASPER_0": "FINE",
                    "unlocked_slots": ["JASPER_0"]
                },
                "champion_combat_xp": 4968301.7053270275,
                "uid": "6537d04453d3",
                "uuid": "64eb3f8f-ce59-49f6-8907-6537d04453d3"
            }
        },
        "itemCreatedAt": "2026-01-10T00:57:12",
        "reforge": "Fabled",
        "category": "UNKNOWN",
        "tier": "MYTHIC",
        "bin": true,
        "flatNbt": {
            "rarity_upgrades": "1",
            "hpc": "10",
            "JASPER_0": "FINE",
            "unlocked_slots": "JASPER_0",
            "champion_combat_xp": "4968301.7053270275",
            "uid": "6537d04453d3",
            "uuid": "64eb3f8f-ce59-49f6-8907-6537d04453d3"
        }
    }
    """;
}
