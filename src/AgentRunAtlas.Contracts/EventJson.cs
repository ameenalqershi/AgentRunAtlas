using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentRunAtlas.Contracts;

public static class EventJson
{
    public const int MaxBytes = 16 * 1024;
    public const int MaxDepth = 8;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = MaxDepth,
        Converters = { new ExplicitOffsetTimestampConverter() }
    };

    public static AgentEventDto Deserialize(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxBytes)
            throw new JsonException("Event input exceeds the byte limit.");
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = MaxDepth });
            ValidateJson(document.RootElement);
            return document.RootElement.Deserialize<AgentEventDto>(Options)
                ?? throw new JsonException("An event must be an object.");
        }
        catch (InvalidOperationException)
        {
            // JsonDocument defers string decoding and throws this for invalid UTF-8/surrogates.
            // Normalize it here without retaining the original text or exception.
            throw new JsonException("Event JSON contains invalid text encoding.");
        }
    }

    public static byte[] Serialize(AgentEventDto value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    private static void ValidateJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new JsonException("Duplicate event properties are not allowed.");
                ValidateJson(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                ValidateJson(item);
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            // Validate even ignored extension values before discarding them.
            _ = element.GetString();
        }
    }

    private sealed class ExplicitOffsetTimestampConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("A timestamp must be a string.");
            var value = reader.GetString()!;
            var hasOffset = value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':';
            if (!hasOffset || !value.Contains('T') || !reader.TryGetDateTimeOffset(out var timestamp))
                throw new JsonException("A timestamp must include an explicit UTC offset.");
            return timestamp;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}
