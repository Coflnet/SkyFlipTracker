using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

public class AuctionEnumCompatibilityTests
{
    [TestCase("""{"reforge":"future_reforge","highestBidAmount":150000000}""")]
    [TestCase("""{"tier":120,"highestBidAmount":150000000}""")]
    [TestCase("""{"enchantments":[{"type":"future_enchantment","level":4}],"highestBidAmount":150000000}""")]
    public void FutureEnumsKeepThePriceButMarkTheAuction(string json)
    {
        var auction = AuctionJson.Read(json);
        Assert.That(auction.HasUnknownEnums, Is.True);
        Assert.That(auction.HighestBidAmount, Is.EqualTo(150_000_000));
    }

    [Test]
    public void MalformedNonEnumPropertiesStillFail()
    {
        Assert.Catch<JsonException>(() => AuctionJson.Read("""{"highestBidAmount":"invalid"}"""));
    }
}
