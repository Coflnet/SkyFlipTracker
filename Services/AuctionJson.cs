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
        {
            property.NullValueHandling = NullValueHandling.Ignore;
            property.Converter = converter;
        }
        return property;
    }

    private sealed class AuctionEnumConverter(ILogger logger) : StringEnumConverter
    {
        private readonly Dictionary<Type, HashSet<string>> reported = new();

        private bool ShouldWarn(Type type, string value)
        {
            lock (reported)
            {
                if (!reported.TryGetValue(type, out var values))
                    reported[type] = values = new();
                return values.Count < 32 && values.Add(value);
            }
        }

        public override object ReadJson(JsonReader reader, Type type, object existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType is not (JsonToken.String or JsonToken.Integer))
                return base.ReadJson(reader, type, existingValue, serializer);

            var value = reader.Value.ToString();
            if (Enum.TryParse(type, value, true, out var parsed) && Enum.IsDefined(type, parsed))
                return parsed;
            if (ShouldWarn(type, value))
                logger.LogWarning("Unknown auction {EnumType} value {Value}", type.Name, value);
            return type == typeof(ItemReferences.Reforge) ? ItemReferences.Reforge.Unknown : Activator.CreateInstance(type);
        }
    }
}
