using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Codex.Generator;

internal sealed class ProtocolGenerator
{
    private static readonly FrozenSet<string> RawUnions = new[] { "AskForApproval", "CodexErrorInfo", "CommandExecutionApprovalDecision", "FunctionCallOutputBody", "McpElicitationEnumSchema", "McpElicitationMultiSelectEnumSchema", "McpElicitationPrimitiveSchema", "McpElicitationSingleSelectEnumSchema", "MultiAgentMode", "SessionSource", "SubAgentSource", "ThreadItemsListCursor", "ThreadListCwdFilter" }.ToFrozenSet(StringComparer.Ordinal);
    private readonly JsonObject _schema;
    private readonly JsonObject _definitions;
    private readonly StringBuilder _types = new();
    private readonly SortedSet<string> _serializable = new(StringComparer.Ordinal);

    private ProtocolGenerator(JsonObject schema)
    {
        _schema = schema;
        _definitions = (JsonObject)schema["definitions"]!;
    }

    // This surface is deliberately smaller than the complete upstream app-server API.
    private static (string Kind, string Method, string Response)[] Surface =>
    [
        ("ClientRequest", "initialize", "InitializeResponse"),
        ("ClientRequest", "account/read", "GetAccountResponse"),
        ("ClientRequest", "account/rateLimits/read", "GetAccountRateLimitsResponse"),
        ("ClientRequest", "model/list", "ModelListResponse"),
        ("ClientRequest", "thread/start", "ThreadStartResponse"),
        ("ClientRequest", "thread/resume", "ThreadResumeResponse"),
        ("ClientRequest", "thread/read", "ThreadReadResponse"),
        ("ClientRequest", "thread/list", "ThreadListResponse"),
        ("ClientRequest", "thread/inject_items", "ThreadInjectItemsResponse"),
        ("ClientRequest", "thread/turns/list", "ThreadTurnsListResponse"),
        ("ClientRequest", "thread/items/list", "ThreadItemsListResponse"),
        ("ClientRequest", "thread/unsubscribe", "ThreadUnsubscribeResponse"),
        ("ClientRequest", "thread/compact/start", "ThreadCompactStartResponse"),
        ("ClientRequest", "thread/backgroundTerminals/list", "ThreadBackgroundTerminalsListResponse"),
        ("ClientRequest", "thread/backgroundTerminals/terminate", "ThreadBackgroundTerminalsTerminateResponse"),
        ("ClientRequest", "turn/start", "TurnStartResponse"),
        ("ClientRequest", "turn/steer", "TurnSteerResponse"),
        ("ClientRequest", "turn/interrupt", "TurnInterruptResponse"),
        ("ClientNotification", "initialized", ""),
        ("ServerRequest", "item/commandExecution/requestApproval", "CommandExecutionRequestApprovalResponse"),
        ("ServerRequest", "item/fileChange/requestApproval", "FileChangeRequestApprovalResponse"),
        ("ServerRequest", "item/tool/requestUserInput", "ToolRequestUserInputResponse"),
        ("ServerRequest", "mcpServer/elicitation/request", "McpServerElicitationRequestResponse"),
        ("ServerRequest", "item/permissions/requestApproval", "PermissionsRequestApprovalResponse"),
        ("ServerRequest", "item/tool/call", "DynamicToolCallResponse"),
        ("ServerNotification", "error", ""),
        ("ServerNotification", "thread/started", ""),
        ("ServerNotification", "thread/status/changed", ""),
        ("ServerNotification", "thread/closed", ""),
        ("ServerNotification", "thread/tokenUsage/updated", ""),
        ("ServerNotification", "turn/started", ""),
        ("ServerNotification", "turn/completed", ""),
        ("ServerNotification", "turn/diff/updated", ""),
        ("ServerNotification", "turn/plan/updated", ""),
        ("ServerNotification", "item/started", ""),
        ("ServerNotification", "item/completed", ""),
        ("ServerNotification", "item/agentMessage/delta", ""),
        ("ServerNotification", "item/plan/delta", ""),
        ("ServerNotification", "item/commandExecution/outputDelta", ""),
        ("ServerNotification", "item/commandExecution/terminalInteraction", ""),
        ("ServerNotification", "item/fileChange/outputDelta", ""),
        ("ServerNotification", "item/fileChange/patchUpdated", ""),
        ("ServerNotification", "item/mcpToolCall/progress", ""),
        ("ServerNotification", "item/reasoning/summaryTextDelta", ""),
        ("ServerNotification", "item/reasoning/summaryPartAdded", ""),
        ("ServerNotification", "item/reasoning/textDelta", ""),
        ("ServerNotification", "serverRequest/resolved", ""),
        ("ServerNotification", "thread/compacted", ""),
        ("ServerNotification", "account/updated", ""),
        ("ServerNotification", "account/rateLimits/updated", ""),
        ("ServerNotification", "model/rerouted", "")
    ];

    internal static void Import(string exportDirectory, string schemaPath, string version)
    {
        var upstream = JsonNode.Parse(File.ReadAllText(Path.Combine(exportDirectory, "codex_app_server_protocol.schemas.json")))!.AsObject();
        var source = upstream["definitions"]!.AsObject();
        var definitions = new JsonObject();
        var importedReferences = new Dictionary<string, string>(StringComparer.Ordinal);
        var methods = new JsonArray();
        foreach (var (kind, method, response) in Surface)
        {
            var envelope = source[kind]!["oneOf"]!.AsArray().Single(n => n!["properties"]!["method"]!["enum"]![0]!.GetValue<string>() == method)!;
            var parameters = envelope["properties"]!["params"];
            var parameterRef = parameters is null ? null : FindReference(parameters);
            var responseRef = response.Length == 0 ? null : source["v2"]![response] is not null ? "#/definitions/v2/" + response : "#/definitions/" + response;
            methods.Add(new JsonObject
            {
                ["kind"] = kind, ["method"] = method,
                ["parameters"] = parameterRef is null ? null : ImportReference(parameterRef),
                ["response"] = responseRef is null ? null : ImportReference(responseRef)
            });
        }
        var snapshot = new JsonObject { ["codexVersion"] = version, ["experimental"] = true, ["methods"] = methods, ["definitions"] = Sort(definitions) };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(schemaPath))!);
        File.WriteAllText(schemaPath, snapshot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return;

        string ImportReference(string reference)
        {
            var name = reference.Split('/')[^1];
            JsonNode? node = upstream;
            foreach (var part in reference[2..].Split('/')) node = node?[part];
            if (node is null) throw new InvalidOperationException($"Unresolved schema reference: {reference}");
            if (importedReferences.TryGetValue(name, out var previous))
            {
                JsonNode? previousNode = upstream;
                foreach (var part in previous[2..].Split('/')) previousNode = previousNode?[part];
                if (!JsonNode.DeepEquals(previousNode, node)) throw new InvalidOperationException($"Conflicting schema definitions named '{name}'.");
                return name;
            }
            importedReferences.Add(name, reference);
            definitions[name] = new JsonObject(); // Reserve recursive references before walking.
            var copy = node.DeepClone();
            Rewrite(copy);
            definitions[name] = copy;
            return name;
        }

        void Rewrite(JsonNode node)
        {
            if (node is JsonObject obj)
            {
                if (obj["$ref"] is JsonValue value) obj["$ref"] = "#/definitions/" + ImportReference(value.GetValue<string>());
                foreach (var pair in obj.ToArray()) if (pair.Value is not null && pair.Key != "$ref") Rewrite(pair.Value);
            }
            else if (node is JsonArray array) foreach (var child in array) if (child is not null) Rewrite(child);
        }
    }

    internal static void Generate(string schemaPath, string outputDirectory)
    {
        var bytes = File.ReadAllBytes(schemaPath);
        var generator = new ProtocolGenerator(JsonNode.Parse(bytes)!.AsObject());
        Directory.CreateDirectory(outputDirectory);
        generator.EmitTypes();
        generator.Write(outputDirectory, "CodexProtocol.Types.gen.cs", generator._types.ToString());
        generator.Write(outputDirectory, "CodexClient.Methods.gen.cs", generator.EmitMethods());
        generator.Write(outputDirectory, "CodexProtocol.Dispatch.gen.cs", generator.EmitDispatch());
        generator.Write(outputDirectory, "CodexJsonSerializerContext.gen.cs", generator.EmitContext());
        generator.Write(outputDirectory, "CodexProtocol.Metadata.gen.cs", $"/// <summary>The pinned app-server contract.</summary>\npublic static class CodexProtocol\n{{\n    /// <summary>CLI version used to export the schema.</summary>\n    public const string Version = {Literal(generator._schema["codexVersion"]!.GetValue<string>())};\n    /// <summary>SHA-256 of the checked-in schema bytes.</summary>\n    public const string SchemaSha256 = \"{Convert.ToHexStringLower(SHA256.HashData(bytes))}\";\n}}\n");
    }

    private void Write(string directory, string file, string body)
        => File.WriteAllText(Path.Combine(directory, file), "// <auto-generated/>\n#nullable enable\nusing System.Text.Json;\nusing System.Text.Json.Serialization;\n\nnamespace CodeAlta.Codex;\n\n" + body.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n') + "\n");

    private void EmitTypes()
    {
        foreach (var (name, node) in _definitions.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (name == "RequestId" || IsAlias(node!)) continue;
            EmitType(name, node!.AsObject());
        }
    }

    private void EmitType(string name, JsonObject node)
    {
        _serializable.Add(name);
        _types.AppendLine($"/// <summary>Generated {name} contract.</summary>");
        var enumVariants = (node["oneOf"] ?? node["anyOf"]) as JsonArray;
        var values = node["enum"] as JsonArray;
        if (values is null && enumVariants is not null && enumVariants.All(v => Type(Resolve(v!)) == "string" && Resolve(v!)["enum"] is JsonArray))
            values = new JsonArray(enumVariants.SelectMany(v => Resolve(v!)["enum"]!.AsArray()).Select(v => v!.DeepClone()).ToArray());
        if (values is not null)
        {
            _types.AppendLine($"[JsonConverter(typeof(JsonStringEnumConverter<{name}>))]\npublic enum {name}\n{{");
            foreach (var value in values)
            {
                var wire = value!.GetValue<string>();
                _types.AppendLine($"    /// <summary>The {EscapeXml(wire)} value.</summary>\n    [JsonStringEnumMemberName({Literal(wire)})]\n    {Identifier(wire)},");
            }
            _types.AppendLine("}\n");
            return;
        }
        if ((node["oneOf"] ?? node["anyOf"]) is JsonArray variants)
        {
            var tag = FindDiscriminator(variants);
            if (tag is not null)
            {
                _types.AppendLine($"[JsonPolymorphic(TypeDiscriminatorPropertyName = {Literal(tag)})]");
                foreach (var variant in variants)
                {
                    var schema = Resolve(variant!);
                    var wire = schema["properties"]![tag]!["enum"]![0]!.GetValue<string>();
                    var title = schema["title"]?.GetValue<string>() ?? Identifier(wire) + name + variants.IndexOf(variant);
                    _types.AppendLine($"[JsonDerivedType(typeof({name}.{title}), {Literal(wire)})]");
                }
                _types.AppendLine($"public abstract record {name}\n{{");
                EmitProperties(node, "    ", name, tag);
                foreach (var variant in variants)
                {
                    var schema = Resolve(variant!);
                    var title = schema["title"]?.GetValue<string>() ?? Identifier(schema["properties"]![tag]!["enum"]![0]!.GetValue<string>()) + name + variants.IndexOf(variant);
                    _serializable.Add(name + "." + title);
                    _types.AppendLine($"    /// <summary>The {title} variant.</summary>\n    public sealed record {title} : {name}\n    {{");
                    EmitProperties(schema, "        ", title, tag);
                    _types.AppendLine("    }");
                }
                _types.AppendLine("}\n");
                return;
            }
            // Untagged structural/token unions retain their exact JSON shape instead of inventing a discriminator.
            if (!RawUnions.Contains(name)) throw new NotSupportedException($"Union '{name}' needs an explicit representation decision.");
            _types.AppendLine($"/// <param name=\"Value\">The original untagged JSON value.</param>\n[JsonConverter(typeof({name}JsonConverter))]\npublic readonly record struct {name}(JsonElement Value)\n{{");
            foreach (var variant in variants)
                if (Resolve(variant!)["enum"] is JsonArray literals && Type(Resolve(variant!)) == "string")
                    foreach (var literal in literals)
                    {
                        var wire = literal!.GetValue<string>();
                        _types.AppendLine($"    /// <summary>The {EscapeXml(wire)} variant.</summary>\n    public static {name} {Identifier(wire)} => new(JsonSerializer.SerializeToElement({Literal(wire)}, CodexJsonSerializerContext.Default.String));");
                    }
            _types.AppendLine("}\n");
            _types.AppendLine($"internal sealed class {name}JsonConverter : JsonConverter<{name}>\n{{\n    public override {name} Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)\n    {{\n        using var document = JsonDocument.ParseValue(ref reader);\n        return new(document.RootElement.Clone());\n    }}\n    public override void Write(Utf8JsonWriter writer, {name} value, JsonSerializerOptions options) => value.Value.WriteTo(writer);\n}}\n");
            return;
        }
        if (Type(node) != "object") throw new InvalidOperationException($"Unsupported definition: {name}");
        _types.AppendLine($"public sealed record {name}\n{{");
        EmitProperties(node, "    ", name, null);
        _types.AppendLine("}\n");
    }

    private void EmitProperties(JsonObject node, string indent, string declaringType, string? discriminator)
    {
        var required = node["required"]?.AsArray().Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        // An inline anyOf on an object (e.g. image URL/fileId) adds optional fields; it is not a wire discriminator.
        var properties = new JsonObject();
        foreach (var (key, value) in node["properties"]?.AsObject() ?? []) properties[key] = value?.DeepClone();
        if (node["anyOf"] is JsonArray variants)
            foreach (var variant in variants)
                foreach (var (key, value) in Resolve(variant!)["properties"]?.AsObject() ?? [])
                    if (!properties.ContainsKey(key)) properties[key] = value?.DeepClone();
        foreach (var (wire, schema) in properties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (wire == discriminator) continue;
            var property = Identifier(wire);
            if (property == declaringType) property += "Value";
            var type = Map(schema!);
            // JSON Schema does not distinguish Rust Option<Option<string>> from an ordinary optional nullable string.
            var preservePresence = wire == "serviceTier" && declaringType is "ThreadStartParams" or "ThreadResumeParams" or "TurnStartParams";
            if (preservePresence)
            {
                if (required.Contains(wire) || type != "string?") throw new InvalidOperationException($"The presence-sensitive field '{declaringType}.{wire}' must remain an optional nullable string.");
                type = "CodexOptionalString";
                _serializable.Add(type);
            }
            else if (!required.Contains(wire) && !type.EndsWith('?')) type += "?";
            var ignoreCondition = preservePresence ? $"{indent}[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]\n" : required.Contains(wire) && type.EndsWith('?') ? $"{indent}[JsonIgnore(Condition = JsonIgnoreCondition.Never)]\n" : "";
            _types.AppendLine($"{indent}/// <summary>The {EscapeXml(wire)} field.</summary>\n{indent}[JsonPropertyName({Literal(wire)})]\n{ignoreCondition}{indent}public {(required.Contains(wire) ? "required " : "")}{type} {property} {{ get; init; }}");
        }
        if (Type(node) == "object" && node["properties"] is null && node["additionalProperties"]?.ToJsonString() != "false")
            _types.AppendLine($"{indent}/// <summary>Open object fields retained without interpretation.</summary>\n{indent}[JsonExtensionData]\n{indent}public Dictionary<string, JsonElement>? ExtensionData {{ get; set; }}");
    }

    private string Map(JsonNode node)
    {
        if (node is JsonValue) return "JsonElement";
        if (node["$ref"] is JsonValue reference)
        {
            var name = reference.GetValue<string>().Split('/')[^1];
            var definition = _definitions[name] ?? throw new InvalidOperationException($"Unresolved reference: {name}");
            return name == "RequestId" ? "CodexRequestId" : IsAlias(definition) ? Map(definition) : name;
        }
        if (node["allOf"] is JsonArray all && all.Count == 1) return Map(all[0]!);
        if (node["anyOf"] is JsonArray any && any.Count == 2 && any.Any(n => Type(n!) == "null"))
            return Map(any.Single(n => Type(n!) != "null")!) + "?";
        var type = Type(node);
        var result = type switch
        {
            "string" => "string",
            "boolean" => "bool",
            "integer" => node["format"]?.GetValue<string>() switch { "uint32" => "uint", "uint64" or "uint" => "ulong", _ => "long" },
            "number" => "double",
            "array" => Map(node["items"]!) + "[]",
            "object" when node["additionalProperties"] is JsonObject additional => "Dictionary<string, " + Map(additional) + ">",
            _ => "JsonElement"
        };
        return node["type"] is JsonArray types && types.Any(n => n!.GetValue<string>() == "null") ? result + "?" : result;
    }

    private JsonObject Resolve(JsonNode node) => node["$ref"] is JsonValue reference ? _definitions[reference.GetValue<string>().Split('/')[^1]]!.AsObject() : node.AsObject();
    private static string? Type(JsonNode node) => node["type"] is JsonArray types ? types.Select(n => n!.GetValue<string>()).FirstOrDefault(t => t != "null") : node["type"]?.GetValue<string>();
    private static bool IsAlias(JsonNode node) => node["enum"] is null && node["oneOf"] is null && node["anyOf"] is null && Type(node) is "string" or "integer" or "number" or "boolean" or "array";
    private static string? FindReference(JsonNode node) => node["$ref"]?.GetValue<string>() ?? node["anyOf"]?.AsArray().Select(n => n is null ? null : FindReference(n)).FirstOrDefault(n => n is not null);

    private string? FindDiscriminator(JsonArray variants)
    {
        var first = Resolve(variants[0]!);
        foreach (var (key, _) in first["properties"]?.AsObject() ?? [])
            if (variants.All(v => Resolve(v!)["properties"]?[key] is JsonObject property && property["enum"] is JsonArray values && values.Count == 1 && values[0] is JsonValue value && value.TryGetValue<string>(out _)) &&
                variants.Select(v => Resolve(v!)["properties"]![key]!["enum"]![0]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() == variants.Count)
                return key;
        return null;
    }

    private string EmitMethods()
    {
        var output = new StringBuilder("public sealed partial class CodexClient\n{\n");
        foreach (var node in _schema["methods"]!.AsArray())
        {
            var kind = node!["kind"]!.GetValue<string>();
            if (!kind.StartsWith("Client", StringComparison.Ordinal)) continue;
            var method = node["method"]!.GetValue<string>();
            var name = Identifier(method);
            output.AppendLine($"    /// <summary>Sends {EscapeXml(method)} to the app-server.</summary>");
            if (kind == "ClientNotification") output.AppendLine($"    public Task Notify{name}Async(CancellationToken cancellationToken = default) => _connection.NotifyAsync({Literal(method)}, cancellationToken);\n");
            else
            {
                var parameters = node["parameters"]!.GetValue<string>();
                var response = node["response"]!.GetValue<string>();
                output.AppendLine($"    /// <exception cref=\"CodexRpcException\">The server rejects the call.</exception>\n    /// <exception cref=\"IOException\">The connection fails.</exception>\n    /// <exception cref=\"OperationCanceledException\">The caller cancels the wait.</exception>\n    /// <exception cref=\"TimeoutException\">The request deadline expires.</exception>\n    public Task<{response}> {name}Async({parameters} parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<{parameters}, {response}>({Literal(method)}, parameters, cancellationToken);\n");
            }
        }
        return output.AppendLine("}").ToString();
    }

    private string EmitDispatch()
    {
        var output = new StringBuilder("internal static class CodexDispatch\n{\n    internal static CodexServerMessage? Read(string method, JsonElement parameters, CodexRequestId? id, CodexConnection connection)\n        => (method, id.HasValue) switch\n        {\n");
        foreach (var node in _schema["methods"]!.AsArray())
        {
            var kind = node!["kind"]!.GetValue<string>();
            if (!kind.StartsWith("Server", StringComparison.Ordinal)) continue;
            var method = node["method"]!.GetValue<string>();
            var parameters = node["parameters"]!.GetValue<string>();
            var constructor = kind == "ServerRequest" ? $"CodexServerRequest<{parameters}, {node["response"]!.GetValue<string>()}>(id!.Value, " : $"CodexNotification<{parameters}>(";
            output.AppendLine($"            ({Literal(method)}, {(kind == "ServerRequest" ? "true" : "false")}) => new {constructor}method, parameters, connection.Deserialize<{parameters}>(parameters){(kind == "ServerRequest" ? ", connection" : "")}),");
        }
        return output.AppendLine("            _ => null\n        };\n}").ToString();
    }

    private string EmitContext()
    {
        var output = new StringBuilder("[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowOutOfOrderMetadataProperties = true)]\n[JsonSerializable(typeof(JsonElement))]\n[JsonSerializable(typeof(string))]\n[JsonSerializable(typeof(CodexRequestId))]\n");
        foreach (var name in _serializable) output.AppendLine($"[JsonSerializable(typeof({name}))]");
        return output.AppendLine("internal partial class CodexJsonSerializerContext : JsonSerializerContext;\n").ToString();
    }

    private static JsonObject Sort(JsonObject input)
    {
        var result = new JsonObject();
        foreach (var (key, value) in input.OrderBy(p => p.Key, StringComparer.Ordinal)) result[key] = value?.DeepClone();
        return result;
    }

    private static string Identifier(string value)
    {
        var output = new StringBuilder();
        var upper = true;
        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character)) { upper = true; continue; }
            if (output.Length == 0 && char.IsDigit(character)) output.Append('_');
            output.Append(upper ? char.ToUpperInvariant(character) : character);
            upper = false;
        }
        if (output.Length == 0) throw new InvalidOperationException($"Invalid identifier: {value}");
        return output.ToString();
    }
    private static string Literal(string value) => JsonSerializer.Serialize(value);
    private static string EscapeXml(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
