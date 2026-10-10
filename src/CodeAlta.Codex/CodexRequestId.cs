using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Codex;

/// <summary>A numeric or string app-server request ID, preserving its wire type.</summary>
[JsonConverter(typeof(CodexRequestIdConverter))]
public readonly record struct CodexRequestId
{
    private readonly string? _text;
    private readonly long _number;

    /// <summary>Creates a numeric ID.</summary>
    public CodexRequestId(long number) => _number = number;

    /// <summary>Creates a string ID.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public CodexRequestId(string text) => _text = text ?? throw new ArgumentNullException(nameof(text));

    /// <summary>Returns the wire value as text for display.</summary>
    public override string ToString() => _text ?? _number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal bool TryGetNumber(out long value) { value = _number; return _text is null; }
    internal void Write(Utf8JsonWriter writer)
    {
        if (_text is null) writer.WriteNumberValue(_number);
        else writer.WriteStringValue(_text);
    }

    internal static CodexRequestId Read(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => new(element.GetString()!),
        JsonValueKind.Number when element.TryGetInt64(out var number) => new(number),
        _ => throw new JsonException("An app-server request ID must be a string or 64-bit integer.")
    };
}

internal sealed class CodexRequestIdConverter : JsonConverter<CodexRequestId>
{
    public override CodexRequestId Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return CodexRequestId.Read(document.RootElement);
    }
    public override void Write(Utf8JsonWriter writer, CodexRequestId value, JsonSerializerOptions options) => value.Write(writer);
}
