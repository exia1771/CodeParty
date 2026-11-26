using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Serialization;

/// <summary>Preserves opaque identifiers and native environment/header names across the boundary.</summary>
public sealed class ExactStringMapConverter : JsonConverter<IReadOnlyDictionary<string, string>>
{
    public override IReadOnlyDictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return result;
            if (reader.TokenType != JsonTokenType.PropertyName || result.Count >= 128) throw Invalid();
            var key = reader.GetString();
            if (key is null || key.Length is < 1 or > 128 || result.ContainsKey(key) || !reader.Read() || reader.TokenType != JsonTokenType.String)
                throw Invalid();
            var value = reader.GetString();
            if (value is null || value.Length > 4096) throw Invalid();
            result.Add(key, value);
        }
        throw Invalid();
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, string> value, JsonSerializerOptions options)
    {
        if (value is null || value.Count > 128) throw Invalid();
        writer.WriteStartObject();
        foreach (var item in value)
        {
            if (item.Key is null || item.Key.Length is < 1 or > 128 || item.Value is null || item.Value.Length > 4096) throw Invalid();
            writer.WriteString(item.Key, item.Value);
        }
        writer.WriteEndObject();
    }

    private static JsonException Invalid() => new("Expected a bounded object of unique string keys and string values.");
}
