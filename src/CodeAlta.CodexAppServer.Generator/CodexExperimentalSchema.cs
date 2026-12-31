using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.CodexAppServer.Generator;

/// <summary>Extends the stable schema with the opt-in fields and operations of the native provider.</summary>
internal sealed record CodexExperimentalSchema(string SchemaDirectory, JsonElement Properties)
{
    // The full experimental export changes existing types, including thread history when images are
    // deferred. Keep the stable shapes and add only properties named by the map. The schema walker
    // discards any new definitions the selected methods and properties do not reach.
    public void MergeInto(JsonObject definitions)
    {
        var bundle = Path.Combine(SchemaDirectory, "codex_app_server_protocol.v2.schemas.json");
        var export = JsonNode.Parse(File.ReadAllText(bundle))?.AsObject()
            ?? throw new InvalidOperationException($"No experimental definitions in '{bundle}'.");
        // Server requests such as command approvals live in separate schema files.
        SchemaWalker.MergeSupplementalSchemas(export, bundle);
        var extra = export["definitions"]!.AsObject();
        foreach (var (name, definition) in extra)
        {
            if (!definitions.ContainsKey(name))
            {
                definitions[name] = definition?.DeepClone();
            }
        }

        foreach (var type in Properties.EnumerateObject())
        {
            var target = definitions[type.Name]?["properties"]?.AsObject()
                ?? throw new InvalidOperationException($"No properties on '{type.Name}' in the schema.");
            foreach (var entry in type.Value.EnumerateArray())
            {
                var name = entry.GetString()!;
                var property = extra[type.Name]?["properties"]?[name]
                    ?? throw new InvalidOperationException($"The experimental schema has no '{type.Name}.{name}'.");
                target.TryAdd(name, property.DeepClone());
            }
        }
    }
}
