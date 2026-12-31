using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.CodexAppServer.Protocol;

/// <summary>An optional string that distinguishes omission from an explicit null.</summary>
/// <remarks>The default value is unspecified and is omitted by generated request properties.</remarks>
[JsonConverter(typeof(CodexOptionalStringConverter))]
public readonly record struct CodexOptionalString
{
    /// <summary>Creates a specified string or explicit null.</summary>
    public CodexOptionalString(string? value) { IsSpecified = true; Value = value; }

    /// <summary>Whether the field was specified, including an explicit null.</summary>
    public bool IsSpecified { get; }

    /// <summary>The specified value, or null when unspecified or explicitly null.</summary>
    public string? Value { get; }

    /// <summary>Nullable string assignments retain omission semantics. Use the constructor to send an explicit null.</summary>
    public static implicit operator CodexOptionalString(string? value) => value is null ? default : new(value);
}

internal sealed class CodexOptionalStringConverter : JsonConverter<CodexOptionalString>
{
    public override CodexOptionalString Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Null => new(null),
        JsonTokenType.String => new(reader.GetString()),
        _ => throw new JsonException("An optional app-server string must be a string or null.")
    };

    public override void Write(Utf8JsonWriter writer, CodexOptionalString value, JsonSerializerOptions options)
    {
        if (!value.IsSpecified) throw new JsonException("An unspecified optional app-server string must be omitted.");
        writer.WriteStringValue(value.Value);
    }
}
