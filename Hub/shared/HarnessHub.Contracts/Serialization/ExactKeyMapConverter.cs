using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Serialization;

/// <summary>Preserves opaque field, question and option identifiers instead of applying the wire naming policy.</summary>
public sealed class ExactKeyMapConverter<T> : JsonConverter<IReadOnlyDictionary<string, T>>
{
    public override IReadOnlyDictionary<string, T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected an object.");
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return result;
            if (reader.TokenType != JsonTokenType.PropertyName || result.Count >= 1024)
                throw new JsonException("Expected a bounded map.");
            var key = reader.GetString();
            if (string.IsNullOrEmpty(key) || key.Length > 512 || result.ContainsKey(key) || !reader.Read())
                throw new JsonException("The map contains an invalid or duplicate key.");
            var value = JsonSerializer.Deserialize<T>(ref reader, options);
            if (value is null) throw new JsonException("The map contains a null value.");
            result.Add(key, value);
        }
        throw new JsonException("Incomplete map.");
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, T> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var entry in value)
        {
            writer.WritePropertyName(entry.Key);
            JsonSerializer.Serialize(writer, entry.Value, options);
        }
        writer.WriteEndObject();
    }
}
