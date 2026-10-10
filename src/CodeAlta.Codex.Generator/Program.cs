using CodeAlta.Codex.Generator;

if (args is ["--import", var exportDirectory, var schemaPath, var version])
{
    ProtocolGenerator.Import(exportDirectory, schemaPath, version);
}
else if (args is [var schema, var output])
{
    ProtocolGenerator.Generate(schema, output);
}
else
{
    Console.Error.WriteLine("Usage: CodeAlta.Codex.Generator <schema.json> <output-directory>\n       CodeAlta.Codex.Generator --import <codex-schema-directory> <schema.json> <codex-version>");
    return 1;
}
return 0;
