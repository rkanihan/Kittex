using Kittex.Core;

if (args.Any(static a => string.Equals(a, "--mcp-fixture-server", StringComparison.OrdinalIgnoreCase)))
{
    return await McpStdioFixtureServer.RunAsync(args).ConfigureAwait(false);
}

return await PluginHostWorker.RunAsync(args).ConfigureAwait(false);
