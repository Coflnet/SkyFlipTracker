using System;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

internal static class AuctionJson
{
    private static readonly EnumResolver Resolver = new();

    internal static ApiSaveAuction Read(string json)
    {
        var unknown = false;
        var auction = JsonConvert.DeserializeObject<ApiSaveAuction>(json, new JsonSerializerSettings
        {
            ContractResolver = Resolver,
            Error = (_, args) =>
            {
                if (args.ErrorContext.Error is not UnknownAuctionEnum)
                    return;
                unknown = true;
                args.ErrorContext.Handled = true;
            }
        });
        if (auction != null)
            auction.HasUnknownEnums = unknown;
        return auction;
    }

    // Core attaches StringEnumConverter to the properties, ahead of serializer-wide converters.
    private sealed class EnumResolver : DefaultContractResolver
    {
        private readonly CheckedEnumConverter converter = new();

        protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization serialization)
        {
            var property = base.CreateProperty(member, serialization);
            if (property.PropertyType.IsEnum && property.Converter is StringEnumConverter)
                property.Converter = converter;
            return property;
        }
    }

    private sealed class CheckedEnumConverter : StringEnumConverter
    {
        public override object ReadJson(JsonReader reader, Type type, object existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType is JsonToken.String or JsonToken.Integer
                && (!Enum.TryParse(type, reader.Value.ToString(), true, out var value) || !Enum.IsDefined(type, value)))
                throw new UnknownAuctionEnum();
            return base.ReadJson(reader, type, existingValue, serializer);
        }
    }

    private sealed class UnknownAuctionEnum : JsonSerializationException { }
}
