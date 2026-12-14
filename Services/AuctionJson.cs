using System.Collections.Concurrent;
using System.Reflection;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;

namespace Coflnet.Sky.SkyAuctionTracker.Services;

// Core sets StringEnumConverter directly on auction properties, ahead of serializer-wide converters.
internal sealed class AuctionJson(ILogger logger) : DefaultContractResolver
{
    private readonly AuctionEnumConverter converter = new(logger);

    internal ApiSaveAuction Read(string json) =>
        JsonConvert.DeserializeObject<ApiSaveAuction>(json, new JsonSerializerSettings { ContractResolver = this });

    protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization serialization)
    {
        var property = base.CreateProperty(member, serialization);
        if (property.PropertyType.IsEnum && property.Converter is StringEnumConverter)
            property.Converter = converter;
        return property;
    }

    private sealed class AuctionEnumConverter(ILogger logger) : StringEnumConverter
    {
        private readonly ConcurrentDictionary<(Type, string), byte> reported = new();

        public override object ReadJson(JsonReader reader, Type type, object existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType is not (JsonToken.String or JsonToken.Integer))
                return base.ReadJson(reader, type, existingValue, serializer);

            var value = reader.Value.ToString();
            if (Enum.TryParse(type, value, true, out var parsed) && Enum.IsDefined(type, parsed))
                return parsed;
            if (reported.TryAdd((type, value), 0))
                logger.LogWarning("Unknown auction {EnumType} value {Value}", type.Name, value);
            return type == typeof(ItemReferences.Reforge) ? ItemReferences.Reforge.Unknown : Activator.CreateInstance(type);
        }
    }
}
