using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kittex.Core;

// ==================== Versioned Plugin Manifest Models & Reader (kittex.plugin.v1) ====================

public static class PluginCapabilities
{
    public const string Tools = "tools";
    public const string Resources = "resources";
    public const string Prompts = "prompts";
    public const string ProjectRead = "project_read";
    public const string ProjectWrite = "project_write";
    public const string Network = "network";

    private static readonly IReadOnlyDictionary<string, (string Title, string Description)> CanonicalMap =
        new Dictionary<string, (string Title, string Description)>(StringComparer.Ordinal)
        {
            [Tools] = ("Callable Tools", "Expose callable tools to Work and Chat"),
            [Resources] = ("External Resources", "Provide cited external resources to enabled projects"),
            [Prompts] = ("Prompt Templates", "Provide reusable prompt templates"),
            [ProjectRead] = ("Scoped Project Read", "Read scoped files inside enabled projects"),
            [ProjectWrite] = ("Staged Project Edits", "Propose staged edits inside enabled projects via Work approvals"),
            [Network] = ("Outbound Network", "Perform outbound network requests")
        };

    public static IReadOnlyList<string> All { get; } =
    [
        Tools,
        Resources,
        Prompts,
        ProjectRead,
        ProjectWrite,
        Network
    ];

    public static bool TryGetDisclosure(string? capability, out PluginCapabilityDisclosure? disclosure)
    {
        disclosure = null;
        if (string.IsNullOrWhiteSpace(capability))
            return false;

        string key = capability.Trim().ToLowerInvariant();
        if (!CanonicalMap.TryGetValue(key, out var info))
            return false;

        disclosure = new PluginCapabilityDisclosure(key, info.Title, info.Description);
        return true;
    }

    public static PluginCapabilityDisclosure RequireValidCapability(string? capability)
    {
        if (!TryGetDisclosure(capability, out var disclosure) || disclosure is null)
        {
            throw new WorkspaceValidationException(
                "invalid_plugin_capability",
                $"Unsupported plugin capability '{capability ?? "(empty)"}'. Supported capabilities: {string.Join(", ", All)}.");
        }

        return disclosure;
    }
}

public sealed record PluginCapabilityDisclosure(
    string Capability,
    string Title,
    string Description);

public sealed record PluginPublisherInfo(
    string Name,
    string Domain = "",
    bool Verified = false,
    string Contact = "");

public sealed record PluginDeclaredTool(
    string Name,
    string Description,
    JsonElement InputSchema,
    string? OutputTemplate = null,
    string? RequiredExtraCapability = null);

public sealed record PluginDeclaredResource(
    string Uri,
    string Name,
    string Title,
    string MediaType,
    string ContentText,
    string Revision = "plugin-rev-1",
    string? Description = null);

public sealed record PluginDeclaredPrompt(
    string Name,
    string Description,
    IReadOnlyList<McpPromptArgument> Arguments,
    string TemplateText);

public sealed record PluginManifestDocument(
    string SchemaVersion,
    string Id,
    string DisplayName,
    string Version,
    string Description,
    PluginPublisherInfo Publisher,
    string EntryKind,
    string EntryTarget,
    IReadOnlyList<string> RequestedCapabilities,
    IReadOnlyList<PluginCapabilityDisclosure> CapabilityDisclosures,
    IReadOnlyList<PluginDeclaredTool> DeclaredTools,
    IReadOnlyList<PluginDeclaredResource> DeclaredResources,
    IReadOnlyList<PluginDeclaredPrompt> DeclaredPrompts,
    string RawJson,
    string ManifestSha256,
    string ManifestPath);

public static partial class PluginManifestReader
{
    public const string CanonicalSchemaVersion = "kittex.plugin.v1";

    [GeneratedRegex(@"^[a-zA-Z0-9._-]{2,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPluginIdRegex();

    public static PluginManifestDocument ReadFromFile(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
            throw new WorkspaceValidationException("invalid_argument", "Plugin manifest path is required.");

        string fullPath = Path.GetFullPath(WorkspaceStore.StripSurroundingQuotes(manifestPath));
        if (!File.Exists(fullPath))
            throw new WorkspaceNotFoundException("file_not_found", $"Plugin manifest file '{fullPath}' was not found.");

        string json = File.ReadAllText(fullPath, Encoding.UTF8);
        return ReadFromJson(json, fullPath);
    }

    public static PluginManifestDocument ReadFromJson(string json, string? manifestPath = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new WorkspaceValidationException("invalid_plugin_manifest", "Plugin manifest JSON must not be empty.");

        if (json.Length > 0 && json[0] == '\uFEFF')
            json = json[1..];

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new WorkspaceValidationException(
                "invalid_plugin_manifest",
                $"Plugin manifest is not valid JSON: {ex.Message}",
                ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new WorkspaceValidationException("invalid_plugin_manifest", "Plugin manifest root must be a JSON object.");

            string? rawSchema = McpJsonHelpers.GetString(root, "schemaVersion");
            string? rawContract = McpJsonHelpers.GetString(root, "contract");

            bool schemaSupported =
                string.Equals(rawSchema?.Trim(), CanonicalSchemaVersion, StringComparison.Ordinal) ||
                (string.Equals(rawSchema?.Trim(), "1.0", StringComparison.Ordinal) &&
                 string.Equals(rawContract?.Trim(), CanonicalSchemaVersion, StringComparison.Ordinal));

            if (!schemaSupported)
            {
                throw new WorkspaceValidationException(
                    "unsupported_plugin_manifest_version",
                    $"Unsupported or missing plugin manifest schemaVersion '{rawSchema ?? "(missing)"}'. Expected '{CanonicalSchemaVersion}'.");
            }

            string? id = McpJsonHelpers.GetString(root, "id")?.Trim();
            if (string.IsNullOrWhiteSpace(id) || !ValidPluginIdRegex().IsMatch(id))
            {
                throw new WorkspaceValidationException(
                    "invalid_plugin_manifest",
                    $"Plugin manifest 'id' ('{id ?? ""}') must match ^[a-zA-Z0-9._-]{{2,80}}$.");
            }

            string? name = (McpJsonHelpers.GetString(root, "name") ?? McpJsonHelpers.GetString(root, "displayName"))?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new WorkspaceValidationException("invalid_plugin_manifest", "Plugin manifest requires a non-empty 'name'.");

            string? version = McpJsonHelpers.GetString(root, "version")?.Trim();
            if (string.IsNullOrWhiteSpace(version))
                throw new WorkspaceValidationException("invalid_plugin_manifest", "Plugin manifest requires a non-empty 'version'.");

            string description = McpJsonHelpers.GetString(root, "description")?.Trim() ?? "";

            if (!root.TryGetProperty("publisher", out var pubEl) || pubEl.ValueKind != JsonValueKind.Object)
                throw new WorkspaceValidationException("invalid_plugin_manifest", "Plugin manifest requires a 'publisher' object.");

            string? pubName = McpJsonHelpers.GetString(pubEl, "name")?.Trim();
            if (string.IsNullOrWhiteSpace(pubName))
                throw new WorkspaceValidationException("invalid_plugin_manifest", "Plugin manifest requires a non-empty 'publisher.name'.");

            string pubDomain = McpJsonHelpers.GetString(pubEl, "domain")?.Trim() ?? "";
            bool pubVerified = McpJsonHelpers.GetBool(pubEl, "verified");
            string pubContact = McpJsonHelpers.GetString(pubEl, "contact")?.Trim() ?? "";
            var publisher = new PluginPublisherInfo(pubName, pubDomain, pubVerified, pubContact);

            var capabilities = new List<string>();
            var disclosures = new List<PluginCapabilityDisclosure>();
            var seenCaps = new HashSet<string>(StringComparer.Ordinal);

            if (root.TryGetProperty("requestedCapabilities", out var capsEl) ||
                root.TryGetProperty("capabilities", out capsEl))
            {
                if (capsEl.ValueKind != JsonValueKind.Array)
                {
                    throw new WorkspaceValidationException(
                        "invalid_plugin_manifest",
                        "Plugin manifest 'requestedCapabilities' must be an array of capability identifiers.");
                }

                foreach (var capItem in capsEl.EnumerateArray())
                {
                    if (capItem.ValueKind != JsonValueKind.String)
                    {
                        throw new WorkspaceValidationException(
                            "invalid_plugin_capability",
                            "Every entry in 'requestedCapabilities' must be a string.");
                    }

                    var disclosure = PluginCapabilities.RequireValidCapability(capItem.GetString());
                    if (seenCaps.Add(disclosure.Capability))
                    {
                        capabilities.Add(disclosure.Capability);
                        disclosures.Add(disclosure);
                    }
                }
            }

            string entryKind = "isolated_worker";
            string entryTarget = "builtin.fixture";
            if (root.TryGetProperty("entry", out var entryEl) && entryEl.ValueKind == JsonValueKind.Object)
            {
                entryKind = McpJsonHelpers.GetString(entryEl, "kind")?.Trim() is { Length: > 0 } k ? k : entryKind;
                entryTarget = McpJsonHelpers.GetString(entryEl, "target")?.Trim() is { Length: > 0 } t ? t : entryTarget;
            }

            var declaredTools = ParseDeclaredTools(root, id, name, seenCaps);
            var declaredResources = ParseDeclaredResources(root, id, name, seenCaps);
            var declaredPrompts = ParseDeclaredPrompts(root, id, name, seenCaps);

            string sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            string effPath = string.IsNullOrWhiteSpace(manifestPath)
                ? "(inline-manifest)"
                : Path.GetFullPath(manifestPath.Trim());

            return new PluginManifestDocument(
                SchemaVersion: CanonicalSchemaVersion,
                Id: id,
                DisplayName: name,
                Version: version,
                Description: description,
                Publisher: publisher,
                EntryKind: entryKind,
                EntryTarget: entryTarget,
                RequestedCapabilities: capabilities,
                CapabilityDisclosures: disclosures,
                DeclaredTools: declaredTools,
                DeclaredResources: declaredResources,
                DeclaredPrompts: declaredPrompts,
                RawJson: json,
                ManifestSha256: sha256,
                ManifestPath: effPath);
        }
    }

    private static IReadOnlyList<PluginDeclaredTool> ParseDeclaredTools(
        JsonElement root,
        string pluginId,
        string pluginName,
        HashSet<string> requestedCaps)
    {
        var list = new List<PluginDeclaredTool>();
        if (root.TryGetProperty("tools", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string? toolName = McpJsonHelpers.GetString(item, "name")?.Trim();
                if (string.IsNullOrWhiteSpace(toolName))
                    continue;
                string desc = McpJsonHelpers.GetString(item, "description")?.Trim() ?? $"Plugin tool '{toolName}' from {pluginName}.";
                JsonElement schema = item.TryGetProperty("inputSchema", out var sEl) && sEl.ValueKind == JsonValueKind.Object
                    ? sEl.Clone()
                    : McpJsonHelpers.ParseSchema("""{"type":"object","properties":{"input":{"type":"string"}}}""");
                string? template = McpJsonHelpers.GetString(item, "outputTemplate");
                string? reqCap = McpJsonHelpers.GetString(item, "requiredCapability");
                list.Add(new PluginDeclaredTool(toolName, desc, schema, template, reqCap));
            }
        }

        if (list.Count == 0 && requestedCaps.Contains(PluginCapabilities.Tools))
        {
            list.Add(new PluginDeclaredTool(
                Name: "summarize_outline",
                Description: $"Generates a structured outline using isolated plugin '{pluginName}'.",
                InputSchema: McpJsonHelpers.ParseSchema("""
                    {"type":"object","properties":{"text":{"type":"string","description":"Input text to outline"}},"required":["text"]}
                    """),
                OutputTemplate: $"[{pluginId}] Outline: {{text}}"));
        }

        return list;
    }

    private static IReadOnlyList<PluginDeclaredResource> ParseDeclaredResources(
        JsonElement root,
        string pluginId,
        string pluginName,
        HashSet<string> requestedCaps)
    {
        var list = new List<PluginDeclaredResource>();
        if (root.TryGetProperty("resources", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string? uri = McpJsonHelpers.GetString(item, "uri")?.Trim();
                string name = McpJsonHelpers.GetString(item, "name")?.Trim() ?? "resource";
                if (string.IsNullOrWhiteSpace(uri))
                    uri = $"plugin://{pluginId}/resources/{ConnectorFormatters.SanitizeSlug(name)}";
                string title = McpJsonHelpers.GetString(item, "title")?.Trim() ?? name;
                string mime = McpJsonHelpers.GetString(item, "mimeType")?.Trim() ?? "text/markdown";
                string content = McpJsonHelpers.GetString(item, "text") ?? $"# {title}\n\nProvided by isolated plugin {pluginName}.";
                string rev = McpJsonHelpers.GetString(item, "revision")?.Trim() ?? "plugin-rev-1";
                string? desc = McpJsonHelpers.GetString(item, "description");
                list.Add(new PluginDeclaredResource(uri, name, title, mime, content, rev, desc));
            }
        }

        if (list.Count == 0 && requestedCaps.Contains(PluginCapabilities.Resources))
        {
            list.Add(new PluginDeclaredResource(
                Uri: $"plugin://{pluginId}/resources/reference-guide",
                Name: "reference-guide",
                Title: $"{pluginName} Reference Guide",
                MediaType: "text/markdown",
                ContentText: $"# {pluginName} Reference Guide\n\nServed from isolated plugin host (`{pluginId}`).",
                Revision: "plugin-rev-1",
                Description: $"Reference guide exported by {pluginName}."));
        }

        return list;
    }

    private static IReadOnlyList<PluginDeclaredPrompt> ParseDeclaredPrompts(
        JsonElement root,
        string pluginId,
        string pluginName,
        HashSet<string> requestedCaps)
    {
        var list = new List<PluginDeclaredPrompt>();
        if (root.TryGetProperty("prompts", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string? name = McpJsonHelpers.GetString(item, "name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                string desc = McpJsonHelpers.GetString(item, "description")?.Trim() ?? $"Prompt '{name}' from {pluginName}.";
                string template = McpJsonHelpers.GetString(item, "template") ?? $"Apply {pluginName} workflow '{name}' to {{topic}}.";
                var args = new List<McpPromptArgument>();
                if (item.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in argsEl.EnumerateArray())
                    {
                        string? an = McpJsonHelpers.GetString(a, "name")?.Trim();
                        if (!string.IsNullOrWhiteSpace(an))
                        {
                            args.Add(new McpPromptArgument(
                                an,
                                McpJsonHelpers.GetString(a, "description"),
                                McpJsonHelpers.GetBool(a, "required")));
                        }
                    }
                }

                list.Add(new PluginDeclaredPrompt(name, desc, args, template));
            }
        }

        if (list.Count == 0 && requestedCaps.Contains(PluginCapabilities.Prompts))
        {
            list.Add(new PluginDeclaredPrompt(
                Name: "plugin_brief",
                Description: $"Creates a domain brief using {pluginName}.",
                Arguments: [new McpPromptArgument("topic", "Topic to summarize", Required: true)],
                TemplateText: $"[{pluginId}] Prepare a concise brief covering {{topic}}."));
        }

        return list;
    }
}

// ==================== Isolated Plugin Host Wire Contract (kittex.pluginhost.v1) ====================

public static class PluginHostProtocol
{
    public const string ContractName = "kittex.pluginhost.v1";
    public const string ProtocolVersion = "1.0";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static bool IsSupported(string? contract, string? version) =>
        string.Equals(contract?.Trim(), ContractName, StringComparison.Ordinal) &&
        string.Equals(version?.Trim(), ProtocolVersion, StringComparison.Ordinal);
}

public sealed record PluginHostRequest(
    string Contract,
    string ProtocolVersion,
    string RequestId,
    string Operation,
    int TimeoutMs = 15_000,
    string? TargetRequestId = null,
    JsonElement? Payload = null);

public sealed record PluginHostResponse(
    string Contract,
    string ProtocolVersion,
    string RequestId,
    bool Ok,
    JsonElement? Result = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    int HostPid = 0);

// ==================== Isolated Plugin Host Worker (Runs Inside Kittex.PluginHost.exe) ====================

public static class PluginHostWorker
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed class LoadedPluginContext
    {
        public required PluginManifestDocument Manifest { get; init; }
        public required HashSet<string> GrantedCapabilities { get; init; }
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextReader? inputOverride = null,
        TextWriter? outputOverride = null,
        bool allowProcessExit = true,
        CancellationToken cancellationToken = default)
    {
        _ = args;
        if (inputOverride is null)
            Console.InputEncoding = Utf8NoBom;
        if (outputOverride is null)
            Console.OutputEncoding = Utf8NoBom;

        TextReader reader = inputOverride ?? Console.In;
        TextWriter writer = outputOverride ?? Console.Out;

        using var writeLock = new SemaphoreSlim(1, 1);
        using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        var runningTasks = new ConcurrentDictionary<string, Task>(StringComparer.Ordinal);
        int hostPid = Environment.ProcessId;
        LoadedPluginContext? loaded = null;

        async Task WriteResponseAsync(PluginHostResponse response)
        {
            string line = JsonSerializer.Serialize(response, PluginHostProtocol.JsonOptions);
            await writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(line).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }

        try
        {
            while (!shutdownCts.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(shutdownCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (line is null)
                    break;

                if (line.Length > 0 && line[0] == '\uFEFF')
                    line = line[1..];

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                PluginHostRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<PluginHostRequest>(line, PluginHostProtocol.JsonOptions);
                }
                catch (JsonException ex)
                {
                    await WriteResponseAsync(new PluginHostResponse(
                        PluginHostProtocol.ContractName,
                        PluginHostProtocol.ProtocolVersion,
                        "invalid",
                        Ok: false,
                        ErrorCode: "plugin_host_protocol_error",
                        ErrorMessage: $"Malformed plugin host request JSON: {ex.Message}",
                        HostPid: hostPid)).ConfigureAwait(false);
                    continue;
                }

                if (request is null || string.IsNullOrWhiteSpace(request.RequestId))
                    continue;

                if (!PluginHostProtocol.IsSupported(request.Contract, request.ProtocolVersion))
                {
                    await WriteResponseAsync(new PluginHostResponse(
                        PluginHostProtocol.ContractName,
                        PluginHostProtocol.ProtocolVersion,
                        request.RequestId,
                        Ok: false,
                        ErrorCode: "unsupported_plugin_host_protocol",
                        ErrorMessage: $"Unsupported plugin host contract '{request.Contract}' v'{request.ProtocolVersion}'. Expected '{PluginHostProtocol.ContractName}' v'{PluginHostProtocol.ProtocolVersion}'.",
                        HostPid: hostPid)).ConfigureAwait(false);
                    continue;
                }

                string op = (request.Operation ?? "").Trim().ToLowerInvariant();
                if (op == "cancel")
                {
                    string target = request.TargetRequestId ?? "";
                    bool cancelled = false;
                    if (!string.IsNullOrWhiteSpace(target) && inFlight.TryGetValue(target, out var targetCts))
                    {
                        try { targetCts.Cancel(); } catch { }
                        cancelled = true;
                    }

                    await WriteResponseAsync(new PluginHostResponse(
                        PluginHostProtocol.ContractName,
                        PluginHostProtocol.ProtocolVersion,
                        request.RequestId,
                        Ok: true,
                        Result: JsonSerializer.SerializeToElement(new { cancelled, targetRequestId = target }, PluginHostProtocol.JsonOptions),
                        HostPid: hostPid)).ConfigureAwait(false);
                    continue;
                }

                if (op == "shutdown")
                {
                    foreach (var (_, cts) in inFlight)
                    {
                        try { cts.Cancel(); } catch { }
                    }

                    await WriteResponseAsync(new PluginHostResponse(
                        PluginHostProtocol.ContractName,
                        PluginHostProtocol.ProtocolVersion,
                        request.RequestId,
                        Ok: true,
                        Result: JsonSerializer.SerializeToElement(new { status = "shutting_down", hostPid }, PluginHostProtocol.JsonOptions),
                        HostPid: hostPid)).ConfigureAwait(false);
                    shutdownCts.Cancel();
                    break;
                }

                var captured = request;
                var reqCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
                inFlight[captured.RequestId] = reqCts;
                string taskKey = $"{captured.RequestId}_{Guid.NewGuid():N}";

                runningTasks[taskKey] = Task.Run(async () =>
                {
                    using (reqCts)
                    {
                        int timeoutMs = Math.Clamp(captured.TimeoutMs <= 0 ? 15_000 : captured.TimeoutMs, 50, 120_000);
                        using var timeoutCts = new CancellationTokenSource(timeoutMs);
                        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(reqCts.Token, timeoutCts.Token);

                        try
                        {
                            if (op == "hello")
                            {
                                var (ctx, helloRes) = HandleHello(captured.Payload, hostPid);
                                Volatile.Write(ref loaded, ctx);
                                await WriteResponseAsync(new PluginHostResponse(
                                    PluginHostProtocol.ContractName,
                                    PluginHostProtocol.ProtocolVersion,
                                    captured.RequestId,
                                    Ok: true,
                                    Result: helloRes,
                                    HostPid: hostPid)).ConfigureAwait(false);
                                return;
                            }

                            if (op == "fault_inject")
                            {
                                string faultKind = captured.Payload is { ValueKind: JsonValueKind.Object } fp
                                    ? (McpJsonHelpers.GetString(fp, "faultKind") ?? "crash_exit")
                                    : "crash_exit";

                                if (string.Equals(faultKind, "crash_exit", StringComparison.OrdinalIgnoreCase))
                                {
                                    int exitCode = captured.Payload is { ValueKind: JsonValueKind.Object } fp2
                                        ? (McpJsonHelpers.GetInt32(fp2, "exitCode") ?? 137)
                                        : 137;
                                    if (allowProcessExit)
                                    {
                                        Environment.Exit(exitCode);
                                    }

                                    shutdownCts.Cancel();
                                    return;
                                }

                                if (string.Equals(faultKind, "corrupt_stdout", StringComparison.OrdinalIgnoreCase))
                                {
                                    await writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                                    try
                                    {
                                        await writer.WriteLineAsync("<<<NOT_VALID_JSON_PLUGIN_HOST_CORRUPTION>>>").ConfigureAwait(false);
                                        await writer.FlushAsync().ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        writeLock.Release();
                                    }

                                    return;
                                }

                                if (string.Equals(faultKind, "hang_ms", StringComparison.OrdinalIgnoreCase))
                                {
                                    int hangMs = captured.Payload is { ValueKind: JsonValueKind.Object } fp3
                                        ? Math.Clamp(McpJsonHelpers.GetInt32(fp3, "hangMs") ?? 5000, 10, 60_000)
                                        : 5000;
                                    await Task.Delay(hangMs, combinedCts.Token).ConfigureAwait(false);
                                    await WriteResponseAsync(new PluginHostResponse(
                                        PluginHostProtocol.ContractName,
                                        PluginHostProtocol.ProtocolVersion,
                                        captured.RequestId,
                                        Ok: true,
                                        Result: JsonSerializer.SerializeToElement(new { hungMs = hangMs }, PluginHostProtocol.JsonOptions),
                                        HostPid: hostPid)).ConfigureAwait(false);
                                    return;
                                }
                            }

                            var activeCtx = Volatile.Read(ref loaded)
                                ?? throw new WorkspaceValidationException("plugin_not_initialized", "Plugin host has not completed 'hello' handshake.");

                            JsonElement resultEl = await DispatchOperationAsync(op, activeCtx, captured.Payload, combinedCts.Token).ConfigureAwait(false);
                            await WriteResponseAsync(new PluginHostResponse(
                                PluginHostProtocol.ContractName,
                                PluginHostProtocol.ProtocolVersion,
                                captured.RequestId,
                                Ok: true,
                                Result: resultEl,
                                HostPid: hostPid)).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            string errCode = timeoutCts.IsCancellationRequested && !reqCts.IsCancellationRequested
                                ? "plugin_timeout"
                                : "cancelled";
                            await WriteResponseAsync(new PluginHostResponse(
                                PluginHostProtocol.ContractName,
                                PluginHostProtocol.ProtocolVersion,
                                captured.RequestId,
                                Ok: false,
                                ErrorCode: errCode,
                                ErrorMessage: $"Plugin operation '{op}' was {errCode}.",
                                HostPid: hostPid)).ConfigureAwait(false);
                        }
                        catch (WorkspaceException wsEx)
                        {
                            await WriteResponseAsync(new PluginHostResponse(
                                PluginHostProtocol.ContractName,
                                PluginHostProtocol.ProtocolVersion,
                                captured.RequestId,
                                Ok: false,
                                ErrorCode: wsEx.ErrorCode,
                                ErrorMessage: wsEx.Message,
                                HostPid: hostPid)).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            await WriteResponseAsync(new PluginHostResponse(
                                PluginHostProtocol.ContractName,
                                PluginHostProtocol.ProtocolVersion,
                                captured.RequestId,
                                Ok: false,
                                ErrorCode: "plugin_operation_failed",
                                ErrorMessage: ex.Message,
                                HostPid: hostPid)).ConfigureAwait(false);
                        }
                        finally
                        {
                            inFlight.TryRemove(captured.RequestId, out _);
                            runningTasks.TryRemove(taskKey, out _);
                        }
                    }
                });
            }
        }
        finally
        {
            shutdownCts.Cancel();
            try
            {
                await Task.WhenAll(runningTasks.Values).WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        return 0;
    }

    private static (LoadedPluginContext Context, JsonElement Result) HandleHello(JsonElement? payload, int hostPid)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p)
            throw new WorkspaceValidationException("invalid_argument", "Plugin host 'hello' payload is required.");

        string? manifestJson = McpJsonHelpers.GetString(p, "manifestJson");
        string? manifestPath = McpJsonHelpers.GetString(p, "manifestPath");
        PluginManifestDocument manifest = !string.IsNullOrWhiteSpace(manifestJson)
            ? PluginManifestReader.ReadFromJson(manifestJson, manifestPath)
            : (!string.IsNullOrWhiteSpace(manifestPath)
                ? PluginManifestReader.ReadFromFile(manifestPath)
                : throw new WorkspaceValidationException("invalid_argument", "Plugin host 'hello' requires manifestJson or manifestPath."));

        var requestedSet = new HashSet<string>(manifest.RequestedCapabilities, StringComparer.Ordinal);
        var granted = new HashSet<string>(StringComparer.Ordinal);

        if (p.TryGetProperty("approvedCapabilities", out var appEl) && appEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in appEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                var cap = PluginCapabilities.RequireValidCapability(item.GetString()).Capability;
                if (!requestedSet.Contains(cap))
                {
                    throw new WorkspaceValidationException(
                        "capability_not_granted",
                        $"Capability '{cap}' was not requested in plugin '{manifest.Id}' manifest.");
                }

                granted.Add(cap);
            }
        }
        else
        {
            foreach (string cap in manifest.RequestedCapabilities)
                granted.Add(cap);
        }

        var ctx = new LoadedPluginContext
        {
            Manifest = manifest,
            GrantedCapabilities = granted
        };

        var result = JsonSerializer.SerializeToElement(new
        {
            hostPid,
            pluginId = manifest.Id,
            displayName = manifest.DisplayName,
            version = manifest.Version,
            schemaVersion = manifest.SchemaVersion,
            publisher = manifest.Publisher,
            grantedCapabilities = granted.OrderBy(static c => c, StringComparer.Ordinal).ToArray()
        }, PluginHostProtocol.JsonOptions);

        return (ctx, result);
    }

    private static HashSet<string> ExtractEffectiveRequestCapabilities(LoadedPluginContext ctx, JsonElement? payload)
    {
        if (payload is { ValueKind: JsonValueKind.Object } p &&
            p.TryGetProperty("approvedCapabilities", out var appEl) &&
            appEl.ValueKind == JsonValueKind.Array)
        {
            var intersection = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in appEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                if (PluginCapabilities.TryGetDisclosure(item.GetString(), out var disc) &&
                    disc is not null &&
                    ctx.GrantedCapabilities.Contains(disc.Capability))
                {
                    intersection.Add(disc.Capability);
                }
            }

            return intersection;
        }

        return ctx.GrantedCapabilities;
    }

    private static void RequireGranted(string pluginId, HashSet<string> effectiveCapabilities, string capability)
    {
        if (!effectiveCapabilities.Contains(capability))
        {
            throw new WorkspaceValidationException(
                "capability_not_granted",
                $"Plugin '{pluginId}' has not been granted capability '{capability}'.");
        }
    }

    private static async Task<JsonElement> DispatchOperationAsync(
        string op,
        LoadedPluginContext ctx,
        JsonElement? payload,
        CancellationToken cancellationToken)
    {
        HashSet<string> effectiveCaps = ExtractEffectiveRequestCapabilities(ctx, payload);

        switch (op)
        {
            case "discover":
            {
                var tools = effectiveCaps.Contains(PluginCapabilities.Tools)
                    ? ctx.Manifest.DeclaredTools.Select(t => new
                    {
                        name = t.Name,
                        description = t.Description,
                        inputSchema = t.InputSchema
                    }).ToArray()
                    : [];

                var resources = effectiveCaps.Contains(PluginCapabilities.Resources)
                    ? ctx.Manifest.DeclaredResources.Select(r => new
                    {
                        uri = r.Uri,
                        name = r.Name,
                        title = r.Title,
                        description = r.Description,
                        mimeType = r.MediaType,
                        revision = r.Revision
                    }).ToArray()
                    : [];

                var prompts = effectiveCaps.Contains(PluginCapabilities.Prompts)
                    ? ctx.Manifest.DeclaredPrompts.Select(pr => new
                    {
                        name = pr.Name,
                        description = pr.Description,
                        arguments = pr.Arguments
                    }).ToArray()
                    : [];

                return JsonSerializer.SerializeToElement(new
                {
                    tools,
                    resources,
                    prompts
                }, PluginHostProtocol.JsonOptions);
            }

            case "call_tool":
            {
                RequireGranted(ctx.Manifest.Id, effectiveCaps, PluginCapabilities.Tools);
                if (payload is not { ValueKind: JsonValueKind.Object } p)
                    throw new WorkspaceValidationException("invalid_argument", "Missing call_tool payload.");

                string toolName = McpJsonHelpers.GetString(p, "toolName") ?? "";
                JsonElement args = p.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                    ? aEl
                    : default;

                if (string.Equals(toolName, "slow_plugin_op", StringComparison.Ordinal))
                {
                    int delayMs = Math.Clamp(McpJsonHelpers.GetInt32(args, "delayMs") ?? 4000, 10, 60_000);
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(new
                    {
                        content = new[] { new { type = "text", text = $"Plugin '{ctx.Manifest.Id}' finished slow_plugin_op ({delayMs} ms)." } },
                        isError = false
                    }, PluginHostProtocol.JsonOptions);
                }

                if (string.Equals(toolName, "read_scoped_file", StringComparison.Ordinal))
                {
                    RequireGranted(ctx.Manifest.Id, effectiveCaps, PluginCapabilities.ProjectRead);
                    string? rootPath = McpJsonHelpers.GetString(p, "projectRootPath");
                    if (string.IsNullOrWhiteSpace(rootPath))
                        throw new WorkspaceValidationException("project_has_no_root", "Project does not have a local root folder.");
                    string relPath = McpJsonHelpers.GetString(args, "path") ?? "";
                    var (_, resolved) = WorkFileTools.ResolveWorkScopedPath(rootPath, relPath, allowRootItself: false);
                    string content = await File.ReadAllTextAsync(resolved, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(new
                    {
                        content = new[] { new { type = "text", text = content } },
                        isError = false
                    }, PluginHostProtocol.JsonOptions);
                }

                if (string.Equals(toolName, "propose_scoped_note", StringComparison.Ordinal))
                {
                    RequireGranted(ctx.Manifest.Id, effectiveCaps, PluginCapabilities.ProjectWrite);
                    string note = McpJsonHelpers.GetString(args, "note") ?? "";
                    return JsonSerializer.SerializeToElement(new
                    {
                        content = new[] { new { type = "text", text = $"Proposed staged note: {note}" } },
                        isError = false
                    }, PluginHostProtocol.JsonOptions);
                }

                if (string.Equals(toolName, "outbound_ping", StringComparison.Ordinal))
                {
                    RequireGranted(ctx.Manifest.Id, effectiveCaps, PluginCapabilities.Network);
                    return JsonSerializer.SerializeToElement(new
                    {
                        content = new[] { new { type = "text", text = "Outbound network capability verified." } },
                        isError = false
                    }, PluginHostProtocol.JsonOptions);
                }

                var declared = ctx.Manifest.DeclaredTools.FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.Ordinal));
                if (declared is null)
                    throw new WorkspaceNotFoundException("tool_not_found", $"Plugin '{ctx.Manifest.Id}' does not declare tool '{toolName}'.");

                if (!string.IsNullOrWhiteSpace(declared.RequiredExtraCapability))
                {
                    RequireGranted(ctx.Manifest.Id, effectiveCaps, declared.RequiredExtraCapability.Trim().ToLowerInvariant());
                }

                string rendered = RenderTemplate(declared.OutputTemplate ?? $"[{ctx.Manifest.Id}:{toolName}] Executed.", args);
                return JsonSerializer.SerializeToElement(new
                {
                    content = new[] { new { type = "text", text = rendered } },
                    isError = false
                }, PluginHostProtocol.JsonOptions);
            }

            case "read_resource":
            {
                RequireGranted(ctx.Manifest.Id, effectiveCaps, PluginCapabilities.Resources);
                string uri = payload is { ValueKind: JsonValueKind.Object } p
                    ? (McpJsonHelpers.GetString(p, "uri") ?? "")
                    : "";

                var res = ctx.Manifest.DeclaredResources.FirstOrDefault(r => string.Equals(r.Uri, uri, StringComparison.Ordinal));
                if (res is null)
                    throw new WorkspaceNotFoundException("resource_not_found", $"Plugin '{ctx.Manifest.Id}' resource '{uri}' not found.");

                return JsonSerializer.SerializeToElement(new
                {
                    uri = res.Uri,
                    name = res.Name,
                    title = res.Title,
                    mimeType = res.MediaType,
                    revision = res.Revision,
                    text = res.ContentText
                }, PluginHostProtocol.JsonOptions);
            }

            case "get_prompt":
            {
                RequireGranted(ctx.Manifest.Id, effectiveCaps, PluginCapabilities.Prompts);
                string name = payload is { ValueKind: JsonValueKind.Object } p
                    ? (McpJsonHelpers.GetString(p, "name") ?? "")
                    : "";
                JsonElement args = payload is { ValueKind: JsonValueKind.Object } p2 &&
                                   p2.TryGetProperty("arguments", out var aEl) &&
                                   aEl.ValueKind == JsonValueKind.Object
                    ? aEl
                    : default;

                var pr = ctx.Manifest.DeclaredPrompts.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
                if (pr is null)
                    throw new WorkspaceNotFoundException("prompt_not_found", $"Plugin '{ctx.Manifest.Id}' prompt '{name}' not found.");

                string rendered = RenderTemplate(pr.TemplateText, args);
                return JsonSerializer.SerializeToElement(new
                {
                    description = pr.Description,
                    messages = new[]
                    {
                        new { role = "user", text = rendered, contentType = "text" }
                    }
                }, PluginHostProtocol.JsonOptions);
            }

            case "read_project_file":
            {
                RequireGranted(ctx.Manifest.Id, effectiveCaps, PluginCapabilities.ProjectRead);
                if (payload is not { ValueKind: JsonValueKind.Object } p)
                    throw new WorkspaceValidationException("invalid_argument", "Missing read_project_file payload.");

                string? rootPath = McpJsonHelpers.GetString(p, "projectRootPath");
                if (string.IsNullOrWhiteSpace(rootPath))
                    throw new WorkspaceValidationException("project_has_no_root", "Project does not have a local root folder.");
                string relPath = McpJsonHelpers.GetString(p, "path") ?? "";
                var (_, resolved) = WorkFileTools.ResolveWorkScopedPath(rootPath, relPath, allowRootItself: false);
                string content = await File.ReadAllTextAsync(resolved, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(new
                {
                    resolvedPath = resolved,
                    content
                }, PluginHostProtocol.JsonOptions);
            }

            default:
                throw new WorkspaceValidationException("invalid_argument", $"Unsupported plugin host operation '{op}'.");
        }
    }

    private static string RenderTemplate(string template, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            return template;

        string result = template;
        foreach (var prop in args.EnumerateObject())
        {
            string val = prop.Value.ValueKind == JsonValueKind.String
                ? (prop.Value.GetString() ?? "")
                : prop.Value.GetRawText();
            result = result.Replace($"{{{prop.Name}}}", val, StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }
}

// ==================== Isolated Plugin Host Client (Parent Side) ====================

public sealed record PluginCatalogSnapshot(
    string PluginId,
    string DisplayName,
    int HostPid,
    IReadOnlyList<McpToolDefinition> Tools,
    IReadOnlyList<McpResourceDefinition> Resources,
    IReadOnlyList<McpPromptDefinition> Prompts);

public sealed class PluginHostClient : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Process _process;
    private IntPtr _jobHandle;
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PluginHostResponse>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _stderrRing = new();
    private readonly HashSet<string> _grantedCapabilities;
    private readonly Action<PluginHostClient, string, string>? _onUnexpectedCrash;
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;
    private int _stoppingIntentionally;
    private int _crashNotified;
    private int _closed;
    private int _disposed;

    private PluginHostClient(
        Process process,
        IntPtr jobHandle,
        PluginManifestDocument manifest,
        IReadOnlyList<string> grantedCapabilities,
        Action<PluginHostClient, string, string>? onUnexpectedCrash)
    {
        _process = process;
        _jobHandle = jobHandle;
        HostPid = process.Id;
        Manifest = manifest;
        GrantedCapabilities = grantedCapabilities;
        _grantedCapabilities = new HashSet<string>(grantedCapabilities, StringComparer.Ordinal);
        _onUnexpectedCrash = onUnexpectedCrash;

        _stdoutLoop = Task.Run(ReadStdoutLoopAsync);
        _stderrLoop = Task.Run(ReadStderrLoopAsync);
    }

    public int HostPid { get; }

    public PluginManifestDocument Manifest { get; }

    public IReadOnlyList<string> GrantedCapabilities { get; }

    public bool IsRunning
    {
        get
        {
            if (Volatile.Read(ref _closed) != 0)
                return false;
            try { return !_process.HasExited; }
            catch { return false; }
        }
    }

    public static async Task<PluginHostClient> StartAsync(
        PluginManifestDocument manifest,
        IReadOnlyList<string>? approvedCapabilities = null,
        string? executableOverride = null,
        long maxMemoryBytes = ConnectorProcessContainment.DefaultMaxMemoryBytes,
        Action<PluginHostClient, string, string>? onUnexpectedCrash = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var requestedSet = new HashSet<string>(manifest.RequestedCapabilities, StringComparer.Ordinal);
        var effectiveCaps = new List<string>();
        if (approvedCapabilities is not null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawCap in approvedCapabilities)
            {
                string normCap = PluginCapabilities.RequireValidCapability(rawCap).Capability;
                if (!requestedSet.Contains(normCap))
                {
                    throw new WorkspaceValidationException(
                        "capability_not_granted",
                        $"Cannot grant capability '{normCap}' because plugin '{manifest.Id}' did not request it in its manifest.");
                }

                if (seen.Add(normCap))
                    effectiveCaps.Add(normCap);
            }
        }
        else
        {
            effectiveCaps.AddRange(manifest.RequestedCapabilities);
        }

        var (fileName, args, dotnetRoot) = PluginHostExecutableResolver.ResolvePluginHostCommand(executableOverride);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        PluginHostExecutableResolver.ConfigureDotnetEnvironment(psi, dotnetRoot);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!proc.Start())
                throw new WorkspaceValidationException("plugin_host_start_failed", $"Failed to start isolated plugin host '{fileName}'.");
        }
        catch (Exception ex) when (ex is not WorkspaceException)
        {
            proc.Dispose();
            throw new WorkspaceValidationException("plugin_host_start_failed", $"Failed to start isolated plugin host: {ex.Message}", ex);
        }

        IntPtr jobHandle = ConnectorProcessContainment.TryAssignJobObject(proc, maxMemoryBytes);
        var client = new PluginHostClient(proc, jobHandle, manifest, effectiveCaps, onUnexpectedCrash);

        try
        {
            var helloPayload = JsonSerializer.SerializeToElement(new
            {
                manifestJson = manifest.RawJson,
                manifestPath = manifest.ManifestPath,
                approvedCapabilities = effectiveCaps
            }, PluginHostProtocol.JsonOptions);

            var resp = await client.SendRawAsync("hello", helloPayload, 10_000, cancellationToken).ConfigureAwait(false);
            if (!resp.Ok)
            {
                throw new WorkspaceValidationException(
                    resp.ErrorCode ?? "plugin_host_protocol_error",
                    resp.ErrorMessage ?? "Plugin host 'hello' handshake failed.");
            }
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return client;
    }

    public void EnsureCapabilityGranted(string capability, IReadOnlyList<string>? requestApprovedCapabilities = null)
    {
        string norm = PluginCapabilities.RequireValidCapability(capability).Capability;
        if (!_grantedCapabilities.Contains(norm) ||
            (requestApprovedCapabilities is not null &&
             !requestApprovedCapabilities.Contains(norm, StringComparer.OrdinalIgnoreCase)))
        {
            throw new WorkspaceValidationException(
                "capability_not_granted",
                $"Plugin '{Manifest.Id}' does not have granted capability '{norm}'.");
        }
    }

    public Task<PluginCatalogSnapshot> DiscoverAsync(CancellationToken cancellationToken = default) =>
        DiscoverAsync(requestApprovedCapabilities: null, cancellationToken: cancellationToken);

    public async Task<PluginCatalogSnapshot> DiscoverAsync(
        IReadOnlyList<string>? requestApprovedCapabilities,
        CancellationToken cancellationToken = default)
    {
        JsonElement? payload = requestApprovedCapabilities is not null
            ? JsonSerializer.SerializeToElement(new { approvedCapabilities = requestApprovedCapabilities }, PluginHostProtocol.JsonOptions)
            : null;
        var resp = await SendCheckedAsync("discover", payload, 10_000, cancellationToken).ConfigureAwait(false);
        var tools = new List<McpToolDefinition>();
        var resources = new List<McpResourceDefinition>();
        var prompts = new List<McpPromptDefinition>();

        if (resp.Result is { ValueKind: JsonValueKind.Object } root)
        {
            if (root.TryGetProperty("tools", out var tArr) && tArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tArr.EnumerateArray())
                {
                    string? name = McpJsonHelpers.GetString(t, "name");
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    JsonElement schema = t.TryGetProperty("inputSchema", out var sEl) && sEl.ValueKind == JsonValueKind.Object
                        ? sEl.Clone()
                        : McpJsonHelpers.EmptyObjectSchema();
                    tools.Add(new McpToolDefinition(name.Trim(), McpJsonHelpers.GetString(t, "description") ?? "", schema));
                }
            }

            if (root.TryGetProperty("resources", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in rArr.EnumerateArray())
                {
                    string? uri = McpJsonHelpers.GetString(r, "uri");
                    if (string.IsNullOrWhiteSpace(uri))
                        continue;
                    resources.Add(new McpResourceDefinition(
                        uri.Trim(),
                        McpJsonHelpers.GetString(r, "name") ?? uri.Trim(),
                        McpJsonHelpers.GetString(r, "title"),
                        McpJsonHelpers.GetString(r, "description"),
                        McpJsonHelpers.GetString(r, "mimeType"),
                        McpJsonHelpers.GetString(r, "revision")));
                }
            }

            if (root.TryGetProperty("prompts", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pArr.EnumerateArray())
                {
                    string? name = McpJsonHelpers.GetString(p, "name");
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    var args = new List<McpPromptArgument>();
                    if (p.TryGetProperty("arguments", out var aArr) && aArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in aArr.EnumerateArray())
                        {
                            string? an = McpJsonHelpers.GetString(a, "name");
                            if (!string.IsNullOrWhiteSpace(an))
                                args.Add(new McpPromptArgument(an.Trim(), McpJsonHelpers.GetString(a, "description"), McpJsonHelpers.GetBool(a, "required")));
                        }
                    }

                    prompts.Add(new McpPromptDefinition(name.Trim(), McpJsonHelpers.GetString(p, "description"), args));
                }
            }
        }

        return new PluginCatalogSnapshot(Manifest.Id, Manifest.DisplayName, HostPid, tools, resources, prompts);
    }

    public async Task<McpToolCallResult> CallToolAsync(
        string toolName,
        JsonElement? arguments = null,
        string? projectRootPath = null,
        int timeoutMs = 15_000,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? requestApprovedCapabilities = null)
    {
        EnsureCapabilityGranted(PluginCapabilities.Tools, requestApprovedCapabilities);

        var payload = JsonSerializer.SerializeToElement(new
        {
            toolName = toolName.Trim(),
            arguments = arguments is { ValueKind: JsonValueKind.Object } obj ? obj : JsonSerializer.SerializeToElement(new { }),
            projectRootPath,
            approvedCapabilities = requestApprovedCapabilities
        }, PluginHostProtocol.JsonOptions);

        var resp = await SendCheckedAsync("call_tool", payload, timeoutMs, cancellationToken).ConfigureAwait(false);
        var blocks = new List<McpContentBlock>();
        bool isError = false;
        if (resp.Result is { ValueKind: JsonValueKind.Object } r)
        {
            isError = McpJsonHelpers.GetBool(r, "isError");
            if (r.TryGetProperty("content", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    blocks.Add(new McpContentBlock(
                        McpJsonHelpers.GetString(item, "type") ?? "text",
                        McpJsonHelpers.GetString(item, "text"),
                        McpJsonHelpers.GetString(item, "mimeType")));
                }
            }
        }

        return new McpToolCallResult(blocks, isError);
    }

    public async Task<McpResourceContentItem> ReadResourceAsync(
        string resourceUri,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? requestApprovedCapabilities = null)
    {
        EnsureCapabilityGranted(PluginCapabilities.Resources, requestApprovedCapabilities);

        var payload = JsonSerializer.SerializeToElement(new
        {
            uri = resourceUri.Trim(),
            approvedCapabilities = requestApprovedCapabilities
        }, PluginHostProtocol.JsonOptions);
        var resp = await SendCheckedAsync("read_resource", payload, 10_000, cancellationToken).ConfigureAwait(false);
        if (resp.Result is not { ValueKind: JsonValueKind.Object } r)
            throw new WorkspaceValidationException("plugin_host_protocol_error", "Plugin host returned invalid resource payload.");

        return new McpResourceContentItem(
            Uri: McpJsonHelpers.GetString(r, "uri") ?? resourceUri.Trim(),
            MimeType: McpJsonHelpers.GetString(r, "mimeType") ?? "text/plain",
            Text: McpJsonHelpers.GetString(r, "text"),
            BlobBytes: null,
            Revision: McpJsonHelpers.GetString(r, "revision"),
            Title: McpJsonHelpers.GetString(r, "title"));
    }

    public async Task<McpPromptGetResult> GetPromptAsync(
        string promptName,
        IReadOnlyDictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? requestApprovedCapabilities = null)
    {
        EnsureCapabilityGranted(PluginCapabilities.Prompts, requestApprovedCapabilities);

        var payload = JsonSerializer.SerializeToElement(new
        {
            name = promptName.Trim(),
            arguments = arguments ?? new Dictionary<string, string>(),
            approvedCapabilities = requestApprovedCapabilities
        }, PluginHostProtocol.JsonOptions);

        var resp = await SendCheckedAsync("get_prompt", payload, 10_000, cancellationToken).ConfigureAwait(false);
        var messages = new List<McpPromptMessage>();
        string? desc = null;
        if (resp.Result is { ValueKind: JsonValueKind.Object } r)
        {
            desc = McpJsonHelpers.GetString(r, "description");
            if (r.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in arr.EnumerateArray())
                {
                    messages.Add(new McpPromptMessage(
                        McpJsonHelpers.GetString(m, "role") ?? "user",
                        McpJsonHelpers.GetString(m, "text") ?? "",
                        McpJsonHelpers.GetString(m, "contentType") ?? "text"));
                }
            }
        }

        return new McpPromptGetResult(desc, messages);
    }

    public async Task<string> ReadScopedProjectFileAsync(
        string? projectRootPath,
        string relativePath,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? requestApprovedCapabilities = null)
    {
        EnsureCapabilityGranted(PluginCapabilities.ProjectRead, requestApprovedCapabilities);

        var payload = JsonSerializer.SerializeToElement(new
        {
            projectRootPath,
            path = relativePath,
            approvedCapabilities = requestApprovedCapabilities
        }, PluginHostProtocol.JsonOptions);

        var resp = await SendCheckedAsync("read_project_file", payload, 10_000, cancellationToken).ConfigureAwait(false);
        if (resp.Result is { ValueKind: JsonValueKind.Object } r)
            return McpJsonHelpers.GetString(r, "content") ?? "";

        return "";
    }

    public async Task InjectFaultAsync(
        string faultKind = "crash_exit",
        int? exitCode = 137,
        int? hangMs = null,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            faultKind,
            exitCode,
            hangMs
        }, PluginHostProtocol.JsonOptions);

        _ = await SendCheckedAsync("fault_inject", payload, timeoutMs, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginHostResponse> SendCheckedAsync(
        string operation,
        JsonElement? payload,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var resp = await SendRawAsync(operation, payload, timeoutMs, cancellationToken).ConfigureAwait(false);
        if (!resp.Ok)
        {
            string code = string.IsNullOrWhiteSpace(resp.ErrorCode) ? "plugin_operation_failed" : resp.ErrorCode!;
            string msg = string.IsNullOrWhiteSpace(resp.ErrorMessage) ? $"Plugin operation '{operation}' failed." : resp.ErrorMessage!;
            if (code == "cancelled" && cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(msg, cancellationToken);
            if (code.EndsWith("_not_found", StringComparison.Ordinal))
                throw new WorkspaceNotFoundException(code, msg);
            throw new WorkspaceValidationException(code, msg);
        }

        return resp;
    }

    private async Task<PluginHostResponse> SendRawAsync(
        string operation,
        JsonElement? payload,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsRunning)
        {
            string notRunCode = Volatile.Read(ref _stoppingIntentionally) != 0 ? "plugin_not_running" : "plugin_host_crashed";
            throw new WorkspaceValidationException(notRunCode, $"Plugin host for '{Manifest.Id}' is not running.");
        }

        int effectiveTimeoutMs = timeoutMs > 0 ? Math.Clamp(timeoutMs, 50, 120_000) : 0;
        string reqId = $"ph_{Guid.NewGuid():N}";
        var req = new PluginHostRequest(
            Contract: PluginHostProtocol.ContractName,
            ProtocolVersion: PluginHostProtocol.ProtocolVersion,
            RequestId: reqId,
            Operation: operation,
            TimeoutMs: effectiveTimeoutMs > 0 ? effectiveTimeoutMs : 15_000,
            Payload: payload);

        var tcs = new TaskCompletionSource<PluginHostResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[reqId] = tcs;

        if (Volatile.Read(ref _stoppingIntentionally) != 0 || Volatile.Read(ref _closed) != 0)
        {
            _pending.TryRemove(reqId, out _);
            string code = Volatile.Read(ref _stoppingIntentionally) != 0 ? "plugin_not_running" : "plugin_host_crashed";
            throw new WorkspaceValidationException(code, $"Plugin host for '{Manifest.Id}' stopped before executing '{operation}'.");
        }

        try
        {
            await WriteRequestLineAsync(req).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(reqId, out _);
            ConnectorProcessContainment.KillProcessTreeBestEffort(_process);
            if (Volatile.Read(ref _stoppingIntentionally) != 0)
                throw new WorkspaceValidationException("plugin_not_running", "Plugin host was stopped while a request was in flight.", ex);

            string crashMsg = $"Failed writing to plugin host: {ex.Message}";
            HandleUnexpectedCrash("plugin_host_crashed", crashMsg);
            throw new WorkspaceValidationException("plugin_host_crashed", crashMsg, ex);
        }

        using var cancelReg = cancellationToken.Register(() => _ = Task.Run(async () =>
        {
            try
            {
                var cancelReq = new PluginHostRequest(
                    PluginHostProtocol.ContractName,
                    PluginHostProtocol.ProtocolVersion,
                    $"cancel_{Guid.NewGuid():N}",
                    "cancel",
                    TimeoutMs: 500,
                    TargetRequestId: reqId);
                await WriteRequestLineAsync(cancelReq).ConfigureAwait(false);
            }
            catch
            {
            }

            await Task.Delay(250).ConfigureAwait(false);
            if (_pending.TryRemove(reqId, out var waiter))
                waiter.TrySetCanceled(cancellationToken);
        }));

        if (effectiveTimeoutMs > 0)
        {
            TimeSpan hostSafetyWindow = TimeSpan.FromMilliseconds(effectiveTimeoutMs + 2_000L);
            try
            {
                return await tcs.Task.WaitAsync(hostSafetyWindow, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _pending.TryRemove(reqId, out _);
                ConnectorProcessContainment.KillProcessTreeBestEffort(_process);
                string timeoutMsg = $"Isolated plugin host for '{Manifest.Id}' timed out after {effectiveTimeoutMs} ms on '{operation}' and was terminated.";
                HandleUnexpectedCrash("plugin_timeout", timeoutMsg);
                throw new WorkspaceValidationException("plugin_timeout", timeoutMsg);
            }
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task WriteRequestLineAsync(PluginHostRequest req)
    {
        string line = JsonSerializer.Serialize(req, PluginHostProtocol.JsonOptions);
        await _stdinLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_process.HasExited)
                throw new InvalidOperationException("Plugin host process has exited.");
            await _process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync()
    {
        try
        {
            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                    break;

                if (line.Length > 0 && line[0] == '\uFEFF')
                    line = line[1..];

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                PluginHostResponse? parsed;
                try
                {
                    parsed = JsonSerializer.Deserialize<PluginHostResponse>(line, PluginHostProtocol.JsonOptions);
                }
                catch (JsonException ex)
                {
                    ConnectorProcessContainment.KillProcessTreeBestEffort(_process);
                    HandleUnexpectedCrash("plugin_host_crashed", $"Plugin host emitted corrupt stdout: {ex.Message}");
                    return;
                }

                if (parsed is null || !PluginHostProtocol.IsSupported(parsed.Contract, parsed.ProtocolVersion))
                {
                    ConnectorProcessContainment.KillProcessTreeBestEffort(_process);
                    HandleUnexpectedCrash("plugin_host_crashed", "Plugin host emitted invalid contract envelope.");
                    return;
                }

                if (_pending.TryRemove(parsed.RequestId, out var waiter))
                    waiter.TrySetResult(parsed);
            }
        }
        catch (Exception ex)
        {
            HandleUnexpectedCrash("plugin_host_crashed", $"Plugin host stdout reader faulted: {ex.Message}");
            return;
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            if (Volatile.Read(ref _stoppingIntentionally) == 0)
            {
                int? exitCode = null;
                try { if (_process.HasExited) exitCode = _process.ExitCode; } catch { }
                HandleUnexpectedCrash(
                    "plugin_host_crashed",
                    $"Isolated plugin host for '{Manifest.Id}' exited unexpectedly (exitCode={exitCode?.ToString() ?? "unknown"}).");
            }
            else
            {
                FaultPendingForStop();
            }
        }
    }

    private async Task ReadStderrLoopAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (_stderrRing.Count >= 16)
                    _stderrRing.TryDequeue(out _);
                _stderrRing.Enqueue(line);
            }
        }
        catch
        {
        }
    }

    private void FaultPendingForStop()
    {
        var stopErr = new WorkspaceValidationException("plugin_not_running", "Plugin host was stopped while a request was in flight.");
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var waiter))
                waiter.TrySetException(stopErr);
        }
    }

    private void HandleUnexpectedCrash(string errorCode, string message)
    {
        if (Volatile.Read(ref _stoppingIntentionally) != 0)
        {
            FaultPendingForStop();
            return;
        }

        // Notify manager synchronously BEFORE completing pending waiters so SQLite status='faulted'
        // is already committed when awaiting callers catch the exception.
        if (Interlocked.CompareExchange(ref _crashNotified, 1, 0) == 0)
        {
            try { _onUnexpectedCrash?.Invoke(this, errorCode, message); } catch { }
        }

        var err = new WorkspaceValidationException(errorCode, message);
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var waiter))
                waiter.TrySetException(err);
        }
    }

    public async Task StopAsync(TimeSpan? gracefulTimeout = null)
    {
        Interlocked.Exchange(ref _stoppingIntentionally, 1);
        FaultPendingForStop();

        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            try
            {
                if (!_process.HasExited)
                {
                    var stopReq = new PluginHostRequest(
                        PluginHostProtocol.ContractName,
                        PluginHostProtocol.ProtocolVersion,
                        $"shutdown_{Guid.NewGuid():N}",
                        "shutdown",
                        TimeoutMs: 400);
                    await WriteRequestLineAsync(stopReq).ConfigureAwait(false);
                    using var waitCts = new CancellationTokenSource(gracefulTimeout ?? TimeSpan.FromMilliseconds(400));
                    await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        FaultPendingForStop();
        ConnectorProcessContainment.KillProcessTreeBestEffort(_process);
        try
        {
            using var killWaitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await _process.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }

        ConnectorProcessContainment.CloseJobObject(Interlocked.Exchange(ref _jobHandle, IntPtr.Zero));
        try
        {
            var loopsToWait = new List<Task>(2);
            if (Task.CurrentId != _stdoutLoop.Id)
                loopsToWait.Add(_stdoutLoop);
            if (Task.CurrentId != _stderrLoop.Id)
                loopsToWait.Add(_stderrLoop);
            if (loopsToWait.Count > 0)
                await Task.WhenAll(loopsToWait).WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await StopAsync().ConfigureAwait(false);
        ConnectorProcessContainment.CloseJobObject(Interlocked.Exchange(ref _jobHandle, IntPtr.Zero));
        try { _process.Dispose(); } catch { }
        try { _stdinLock.Dispose(); } catch { }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

// ==================== Persistent Plugin Host Lifecycle Manager ====================

public sealed record PluginRuntimeStatusSnapshot(
    PluginRegistrationRecord Registration,
    bool IsHostRunning,
    int? CurrentHostPid,
    IReadOnlyList<PluginCapabilityDisclosure> CapabilityDisclosures);

public sealed class PluginHostManager : IAsyncDisposable, IDisposable
{
    public static readonly TimeSpan DefaultIdleShutdownDelay = TimeSpan.FromSeconds(10);

    private sealed record PluginIdleTimerState(string PluginId, long Generation);

    private sealed class PluginIdleTracker : IDisposable
    {
        private readonly object _timerLock = new();
        private Timer? _timer;
        public int ActiveRequests;
        public long IdleTimerGeneration;
        public volatile bool StoppedForIdle;

        public void IncrementActiveAndCancelTimer()
        {
            Interlocked.Increment(ref ActiveRequests);
            CancelTimer();
        }

        public void DecrementActiveAndArmTimer(TimeSpan delay, TimerCallback callback, string pluginId)
        {
            if (Interlocked.Decrement(ref ActiveRequests) <= 0)
            {
                ArmTimerIfIdle(delay, callback, pluginId);
            }
        }

        public void ArmTimerIfIdle(TimeSpan delay, TimerCallback callback, string pluginId)
        {
            if (delay <= TimeSpan.Zero || delay == Timeout.InfiniteTimeSpan || Volatile.Read(ref ActiveRequests) > 0)
                return;

            lock (_timerLock)
            {
                if (Volatile.Read(ref ActiveRequests) > 0)
                    return;

                long gen = Interlocked.Increment(ref IdleTimerGeneration);
                _timer?.Dispose();
                _timer = new Timer(callback, new PluginIdleTimerState(pluginId, gen), delay, Timeout.InfiniteTimeSpan);
            }
        }

        public void CancelTimer()
        {
            Interlocked.Increment(ref IdleTimerGeneration);
            lock (_timerLock)
            {
                _timer?.Dispose();
                _timer = null;
            }
        }

        public void Dispose() => CancelTimer();
    }

    private readonly WorkspaceStore _store;
    private readonly string? _executableOverride;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, PluginHostClient> _hosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginIdleTracker> _idleTrackers = new(StringComparer.Ordinal);
    private int _disposed;

    public PluginHostManager(
        WorkspaceStore store,
        string? executableOverride = null,
        TimeSpan? idleShutdownDelay = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _executableOverride = executableOverride;
        IdleShutdownDelay = idleShutdownDelay ?? DefaultIdleShutdownDelay;
    }

    public TimeSpan IdleShutdownDelay { get; }

    public WorkspaceStore Store => _store;

    public PluginManifestDocument InspectManifestFile(string manifestPath) =>
        PluginManifestReader.ReadFromFile(manifestPath);

    public PluginManifestDocument InspectManifestJson(string manifestJson, string? manifestPath = null) =>
        PluginManifestReader.ReadFromJson(manifestJson, manifestPath);

    public (PluginRegistrationRecord Registration, PluginManifestDocument Manifest) RegisterPluginFromFile(string manifestPath)
    {
        // Zero child processes spawned during manifest inspection & registration!
        var manifest = PluginManifestReader.ReadFromFile(manifestPath);
        return RegisterParsedManifest(manifest);
    }

    public (PluginRegistrationRecord Registration, PluginManifestDocument Manifest) RegisterPluginFromJson(
        string manifestJson,
        string? manifestPath = null)
    {
        var manifest = PluginManifestReader.ReadFromJson(manifestJson, manifestPath);
        return RegisterParsedManifest(manifest);
    }

    private (PluginRegistrationRecord Registration, PluginManifestDocument Manifest) RegisterParsedManifest(PluginManifestDocument manifest)
    {
        var saved = _store.SavePluginRegistration(
            id: manifest.Id,
            manifestPath: manifest.ManifestPath,
            schemaVersion: manifest.SchemaVersion,
            displayName: manifest.DisplayName,
            version: manifest.Version,
            description: manifest.Description,
            publisherName: manifest.Publisher.Name,
            publisherDomain: manifest.Publisher.Domain,
            publisherVerified: manifest.Publisher.Verified,
            publisherContact: manifest.Publisher.Contact,
            entryKind: manifest.EntryKind,
            entryTarget: manifest.EntryTarget,
            requestedCapabilities: manifest.RequestedCapabilities,
            manifestJson: manifest.RawJson,
            manifestSha256: manifest.ManifestSha256);

        return (saved, manifest);
    }

    public bool IsHostRunning(string pluginId) =>
        !string.IsNullOrWhiteSpace(pluginId) &&
        _hosts.TryGetValue(pluginId.Trim(), out var host) &&
        host.IsRunning;

    public int? GetCurrentHostPid(string pluginId) =>
        !string.IsNullOrWhiteSpace(pluginId) &&
        _hosts.TryGetValue(pluginId.Trim(), out var host) &&
        host.IsRunning
            ? host.HostPid
            : null;

    public PluginRuntimeStatusSnapshot GetPluginStatus(string pluginId)
    {
        var reg = _store.RequirePluginRegistration(pluginId);
        var disclosures = reg.RequestedCapabilities
            .Select(PluginCapabilities.RequireValidCapability)
            .ToArray();
        int? livePid = GetCurrentHostPid(reg.Id);
        return new PluginRuntimeStatusSnapshot(reg, livePid.HasValue, livePid, disclosures);
    }

    public async Task<PluginRuntimeStatusSnapshot> EnablePluginInProjectAsync(
        string projectId,
        string pluginId,
        IReadOnlyList<string>? approvedCapabilities = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var project = _store.RequireProject(projectId);
        var reg = _store.RequirePluginRegistration(pluginId);
        var manifest = PluginManifestReader.ReadFromJson(reg.ManifestJson, reg.ManifestPath);

        var requestedSet = new HashSet<string>(manifest.RequestedCapabilities, StringComparer.Ordinal);
        IReadOnlyList<string> effCaps;
        if (approvedCapabilities is not null)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in approvedCapabilities)
            {
                string norm = PluginCapabilities.RequireValidCapability(raw).Capability;
                if (!requestedSet.Contains(norm))
                {
                    throw new WorkspaceValidationException(
                        "capability_not_granted",
                        $"Capability '{norm}' was not requested in plugin '{manifest.Id}' manifest.");
                }

                if (seen.Add(norm))
                    list.Add(norm);
            }

            effCaps = list;
        }
        else
        {
            effCaps = manifest.RequestedCapabilities;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _store.SetProjectPluginBinding(project.Id, reg.Id, isEnabled: true, approvedCapabilities: effCaps);

            // Compute worker capability union across all enabled project bindings so enabling a narrower
            // project never downgrades/breaks another enabled project, while per-request enforcement still isolates projects.
            var unionSet = new HashSet<string>(effCaps, StringComparer.Ordinal);
            foreach (var b in _store.ListEnabledBindingsForPlugin(reg.Id))
            {
                foreach (string cap in b.ApprovedCapabilities)
                {
                    if (requestedSet.Contains(cap))
                        unionSet.Add(cap);
                }
            }

            var workerCaps = unionSet.OrderBy(static c => c, StringComparer.Ordinal).ToArray();

            var tracker = GetOrCreateIdleTracker(reg.Id);
            tracker.StoppedForIdle = false;

            if (_hosts.TryGetValue(reg.Id, out var existingHost))
            {
                bool coversAllRequired = existingHost.IsRunning &&
                                         !workerCaps.Except(existingHost.GrantedCapabilities, StringComparer.Ordinal).Any();
                if (coversAllRequired)
                {
                    var updatedExisting = _store.UpdatePluginRuntimeState(
                        pluginId: reg.Id,
                        status: PluginStatus.Enabled,
                        lastHostPid: existingHost.HostPid,
                        lastErrorCode: null,
                        lastErrorMessage: null);
                    tracker.ArmTimerIfIdle(IdleShutdownDelay, OnPluginIdleTimerElapsed, reg.Id);
                    return new PluginRuntimeStatusSnapshot(
                        updatedExisting,
                        IsHostRunning: true,
                        CurrentHostPid: existingHost.HostPid,
                        CapabilityDisclosures: manifest.CapabilityDisclosures);
                }

                _hosts.TryRemove(reg.Id, out _);
                await existingHost.DisposeAsync().ConfigureAwait(false);
            }

            var started = await PluginHostClient.StartAsync(
                manifest: manifest,
                approvedCapabilities: workerCaps,
                executableOverride: _executableOverride,
                onUnexpectedCrash: (crashed, code, msg) => OnHostCrashed(reg.Id, crashed, code, msg),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            _hosts[reg.Id] = started;
            var updated = _store.UpdatePluginRuntimeState(
                pluginId: reg.Id,
                status: PluginStatus.Enabled,
                lastHostPid: started.HostPid,
                lastErrorCode: null,
                lastErrorMessage: null);

            tracker.ArmTimerIfIdle(IdleShutdownDelay, OnPluginIdleTimerElapsed, reg.Id);
            return new PluginRuntimeStatusSnapshot(
                updated,
                IsHostRunning: true,
                CurrentHostPid: started.HostPid,
                CapabilityDisclosures: manifest.CapabilityDisclosures);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PluginRuntimeStatusSnapshot> DisablePluginAsync(
        string pluginId,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var reg = _store.RequirePluginRegistration(pluginId);
        WorkspaceProject? targetProject = !string.IsNullOrWhiteSpace(projectId)
            ? _store.RequireProject(projectId)
            : null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (targetProject is not null)
            {
                _store.SetProjectPluginBinding(targetProject.Id, reg.Id, isEnabled: false);
            }
            else
            {
                foreach (var proj in _store.ListProjects())
                {
                    if (_store.IsPluginEnabledForProject(proj.Id, reg.Id))
                        _store.SetProjectPluginBinding(proj.Id, reg.Id, isEnabled: false);
                }
            }

            bool anyRemainingProject = targetProject is not null && _store.HasAnyEnabledProjectForPlugin(reg.Id);
            if (!anyRemainingProject)
            {
                if (_idleTrackers.TryGetValue(reg.Id, out var tracker))
                {
                    tracker.CancelTimer();
                    tracker.StoppedForIdle = false;
                }

                if (_hosts.TryRemove(reg.Id, out var activeHost))
                {
                    int oldPid = activeHost.HostPid;
                    await activeHost.DisposeAsync().ConfigureAwait(false);
                    await EnsureOsProcessTerminatedAsync(oldPid).ConfigureAwait(false);
                }

                var updated = _store.UpdatePluginRuntimeState(
                    pluginId: reg.Id,
                    status: PluginStatus.Disabled,
                    clearLastHostPid: true,
                    lastErrorCode: null,
                    lastErrorMessage: null);
                var disclosures = updated.RequestedCapabilities
                    .Select(PluginCapabilities.RequireValidCapability)
                    .ToArray();
                return new PluginRuntimeStatusSnapshot(updated, IsHostRunning: false, CurrentHostPid: null, disclosures);
            }

            return GetPluginStatus(reg.Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<PluginCatalogSnapshot> DiscoverPluginAsync(
        string projectId,
        string pluginId,
        CancellationToken cancellationToken = default) =>
        ExecuteWithActiveHostAsync(
            projectId,
            pluginId,
            async (_, binding, host) =>
            {
                var approvedSet = new HashSet<string>(binding.ApprovedCapabilities, StringComparer.OrdinalIgnoreCase);
                var rawSnap = await host.DiscoverAsync(
                    requestApprovedCapabilities: binding.ApprovedCapabilities,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                var filteredTools = approvedSet.Contains(PluginCapabilities.Tools) ? rawSnap.Tools : [];
                var filteredResources = approvedSet.Contains(PluginCapabilities.Resources) ? rawSnap.Resources : [];
                var filteredPrompts = approvedSet.Contains(PluginCapabilities.Prompts) ? rawSnap.Prompts : [];

                return new PluginCatalogSnapshot(
                    rawSnap.PluginId,
                    rawSnap.DisplayName,
                    rawSnap.HostPid,
                    filteredTools,
                    filteredResources,
                    filteredPrompts);
            },
            cancellationToken);

    public Task<McpToolCallResult> CallPluginToolAsync(
        string projectId,
        string pluginId,
        string toolName,
        JsonElement? arguments = null,
        CancellationToken cancellationToken = default) =>
        ExecuteWithActiveHostAsync(
            projectId,
            pluginId,
            async (project, binding, host) =>
            {
                var approvedSet = new HashSet<string>(binding.ApprovedCapabilities, StringComparer.OrdinalIgnoreCase);

                if (!approvedSet.Contains(PluginCapabilities.Tools))
                {
                    throw new WorkspaceValidationException(
                        "capability_not_granted",
                        $"Plugin '{pluginId}' does not have approved capability '{PluginCapabilities.Tools}' in project '{project.Id}'.");
                }

                string trimmedTool = (toolName ?? "").Trim();
                string? extraRequiredCap = trimmedTool switch
                {
                    "read_scoped_file" => PluginCapabilities.ProjectRead,
                    "propose_scoped_note" => PluginCapabilities.ProjectWrite,
                    "outbound_ping" => PluginCapabilities.Network,
                    _ => host.Manifest.DeclaredTools
                        .FirstOrDefault(dt => string.Equals(dt.Name, trimmedTool, StringComparison.Ordinal))
                        ?.RequiredExtraCapability?.Trim().ToLowerInvariant()
                };

                if (!string.IsNullOrWhiteSpace(extraRequiredCap) && !approvedSet.Contains(extraRequiredCap))
                {
                    throw new WorkspaceValidationException(
                        "capability_not_granted",
                        $"Plugin '{pluginId}' does not have approved capability '{extraRequiredCap}' in project '{project.Id}'.");
                }

                bool canPassProjectRoot = approvedSet.Contains(PluginCapabilities.ProjectRead) ||
                                          approvedSet.Contains(PluginCapabilities.ProjectWrite);

                return await host.CallToolAsync(
                    trimmedTool,
                    arguments,
                    projectRootPath: canPassProjectRoot ? project.RootPath : null,
                    cancellationToken: cancellationToken,
                    requestApprovedCapabilities: binding.ApprovedCapabilities).ConfigureAwait(false);
            },
            cancellationToken);

    public Task<ExternalCitationRecord> ReadPluginResourceAndCiteAsync(
        string projectId,
        string pluginId,
        string resourceUri,
        string? threadId = null,
        string? turnId = null,
        string? taskId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteWithActiveHostAsync(
            projectId,
            pluginId,
            async (project, binding, host) =>
            {
                if (!binding.ApprovedCapabilities.Contains(PluginCapabilities.Resources, StringComparer.OrdinalIgnoreCase))
                {
                    throw new WorkspaceValidationException(
                        "capability_not_granted",
                        $"Plugin '{pluginId}' does not have approved capability '{PluginCapabilities.Resources}' in project '{project.Id}'.");
                }

                var item = await host.ReadResourceAsync(
                    resourceUri,
                    cancellationToken: cancellationToken,
                    requestApprovedCapabilities: binding.ApprovedCapabilities).ConfigureAwait(false);
                byte[] bytes = item.GetBytesUtf8();
                return _store.UpsertExternalCitation(
                    projectId: project.Id,
                    sourceKind: ExternalCitationSourceKind.Plugin,
                    providerId: host.Manifest.Id,
                    providerLabel: host.Manifest.DisplayName,
                    resourceUri: item.Uri,
                    title: item.Title ?? item.Uri,
                    mediaType: item.MimeType ?? "text/plain",
                    contentBytes: bytes,
                    remoteItemId: item.Uri,
                    remoteRevisionId: item.Revision,
                    threadId: threadId,
                    turnId: turnId,
                    taskId: taskId);
            },
            cancellationToken);

    public Task<McpPromptGetResult> GetPluginPromptAsync(
        string projectId,
        string pluginId,
        string promptName,
        IReadOnlyDictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default) =>
        ExecuteWithActiveHostAsync(
            projectId,
            pluginId,
            async (project, binding, host) =>
            {
                if (!binding.ApprovedCapabilities.Contains(PluginCapabilities.Prompts, StringComparer.OrdinalIgnoreCase))
                {
                    throw new WorkspaceValidationException(
                        "capability_not_granted",
                        $"Plugin '{pluginId}' does not have approved capability '{PluginCapabilities.Prompts}' in project '{project.Id}'.");
                }

                return await host.GetPromptAsync(
                    promptName,
                    arguments,
                    cancellationToken: cancellationToken,
                    requestApprovedCapabilities: binding.ApprovedCapabilities).ConfigureAwait(false);
            },
            cancellationToken);

    private async Task<T> ExecuteWithActiveHostAsync<T>(
        string projectId,
        string? pluginId,
        Func<WorkspaceProject, ProjectPluginBindingRecord, PluginHostClient, Task<T>> action,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new WorkspaceValidationException("invalid_argument", "Plugin ID is required.");

        string trimmedPluginId = pluginId.Trim();
        var tracker = GetOrCreateIdleTracker(trimmedPluginId);
        tracker.IncrementActiveAndCancelTimer();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var (project, binding, host) = await EnsureEnabledRunningHostAndBindingAsync(
                    projectId,
                    trimmedPluginId,
                    cancellationToken).ConfigureAwait(false);

                try
                {
                    return await action(project, binding, host).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) when (attempt == 0 && Volatile.Read(ref _disposed) == 0 && tracker.StoppedForIdle)
                {
                    // Transparently retry once if an idle-shutdown raced on the previous host handle.
                }
                catch (WorkspaceValidationException ex) when (attempt == 0 &&
                                                              ex.ErrorCode == "plugin_not_running" &&
                                                              Volatile.Read(ref _disposed) == 0 &&
                                                              tracker.StoppedForIdle &&
                                                              _store.GetPluginRegistration(trimmedPluginId)?.Status == PluginStatus.Enabled)
                {
                    // Transparently retry once if the host exited cleanly for idle right as the call started.
                }
            }

            throw new WorkspaceValidationException("plugin_not_running", $"Plugin '{trimmedPluginId}' is not running.");
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
                tracker.DecrementActiveAndArmTimer(IdleShutdownDelay, OnPluginIdleTimerElapsed, trimmedPluginId);
            else
                Interlocked.Decrement(ref tracker.ActiveRequests);
        }
    }

    public async Task CrashPluginHostAsync(
        string pluginId,
        string faultKind = "crash_exit",
        int exitCode = 137,
        CancellationToken cancellationToken = default)
    {
        var reg = _store.RequirePluginRegistration(pluginId);
        if (!_hosts.TryGetValue(reg.Id, out var host) || !host.IsRunning)
            throw new WorkspaceValidationException("plugin_not_running", $"Plugin '{reg.DisplayName}' does not have an active host process.");

        try
        {
            await host.InjectFaultAsync(faultKind: faultKind, exitCode: exitCode, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            OnHostCrashed(reg.Id, host, "plugin_host_crashed", $"Plugin host for '{reg.DisplayName}' crashed ({faultKind}).");
        }
    }

    private PluginIdleTracker GetOrCreateIdleTracker(string pluginId) =>
        _idleTrackers.GetOrAdd(pluginId, static _ => new PluginIdleTracker());

    private async Task<(WorkspaceProject Project, ProjectPluginBindingRecord Binding, PluginHostClient Host)> EnsureEnabledRunningHostAndBindingAsync(
        string projectId,
        string? pluginId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new WorkspaceValidationException("invalid_argument", "Plugin ID is required.");

        var project = _store.RequireProject(projectId);
        var reg = _store.RequirePluginRegistration(pluginId);
        var binding = _store.GetProjectPluginBinding(project.Id, reg.Id);
        if (binding is null || !binding.IsEnabled)
        {
            throw new WorkspaceValidationException(
                "plugin_not_enabled_for_project",
                $"Plugin '{reg.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        // Acquire _gate before inspecting _hosts so an in-flight idle shutdown can never race and dispose the returned host.
        bool lockAcquired = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockAcquired = true;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            reg = _store.RequirePluginRegistration(reg.Id);
            binding = _store.GetProjectPluginBinding(project.Id, reg.Id);
            if (binding is null || !binding.IsEnabled)
            {
                throw new WorkspaceValidationException(
                    "plugin_not_enabled_for_project",
                    $"Plugin '{reg.DisplayName}' is not enabled for project '{project.Name}'.");
            }

            if (_hosts.TryGetValue(reg.Id, out var runningHost) && runningHost.IsRunning)
                return (project, binding, runningHost);

            if (reg.Status == PluginStatus.Faulted)
            {
                throw new WorkspaceValidationException(
                    "plugin_host_crashed",
                    reg.LastErrorMessage ?? $"Isolated plugin host for '{reg.DisplayName}' faulted and must be re-enabled.");
            }
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(PluginHostManager));
        }
        finally
        {
            if (lockAcquired)
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        // Transparently respawn on demand if plugin remains Enabled (e.g., after idle auto-shutdown or cold reopen).
        if (reg.Status == PluginStatus.Enabled)
        {
            _ = await EnablePluginInProjectAsync(
                project.Id,
                reg.Id,
                binding.ApprovedCapabilities,
                cancellationToken).ConfigureAwait(false);

            bool recheckAcquired = false;
            try
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                recheckAcquired = true;
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_hosts.TryGetValue(reg.Id, out var restartedHost) && restartedHost.IsRunning)
                    return (project, binding, restartedHost);
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(nameof(PluginHostManager));
            }
            finally
            {
                if (recheckAcquired)
                {
                    try { _gate.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        return RequireEnabledRunningHostAndBinding(projectId, reg.Id);
    }

    private void OnPluginIdleTimerElapsed(object? state)
    {
        if (state is not PluginIdleTimerState timerState ||
            string.IsNullOrWhiteSpace(timerState.PluginId) ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Run(() => ShutdownIdlePluginHostCoreAsync(
            timerState.PluginId,
            expectedGeneration: timerState.Generation,
            verifyGeneration: true,
            cancellationToken: CancellationToken.None));
    }

    public async Task<bool> ShutdownIdlePluginHostAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || Volatile.Read(ref _disposed) != 0)
            return false;

        return await ShutdownIdlePluginHostCoreAsync(
            pluginId.Trim(),
            expectedGeneration: 0,
            verifyGeneration: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ShutdownIdlePluginHostCoreAsync(
        string pluginId,
        long expectedGeneration,
        bool verifyGeneration,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        if (_idleTrackers.TryGetValue(pluginId, out var preTracker))
        {
            if (Volatile.Read(ref preTracker.ActiveRequests) > 0)
                return false;
            if (verifyGeneration && Volatile.Read(ref preTracker.IdleTimerGeneration) != expectedGeneration)
                return false;
        }

        PluginHostClient? hostToStop = null;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0)
                return false;

            var tracker = GetOrCreateIdleTracker(pluginId);
            if (Volatile.Read(ref tracker.ActiveRequests) > 0)
                return false;
            if (verifyGeneration && Volatile.Read(ref tracker.IdleTimerGeneration) != expectedGeneration)
                return false;

            tracker.CancelTimer();
            if (!_hosts.TryRemove(pluginId, out hostToStop))
                return false;

            tracker.StoppedForIdle = true;
            try
            {
                var reg = _store.GetPluginRegistration(pluginId);
                if (reg is { Status: PluginStatus.Enabled })
                {
                    _store.UpdatePluginRuntimeState(
                        pluginId: pluginId,
                        status: PluginStatus.Enabled,
                        clearLastHostPid: true,
                        lastErrorCode: null,
                        lastErrorMessage: null);
                }
            }
            catch
            {
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            if (gateAcquired)
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        if (hostToStop is null)
            return false;

        int oldPid = hostToStop.HostPid;
        try { await hostToStop.DisposeAsync().ConfigureAwait(false); } catch { }
        await EnsureOsProcessTerminatedAsync(oldPid).ConfigureAwait(false);
        return true;
    }

    private (WorkspaceProject Project, ProjectPluginBindingRecord Binding, PluginHostClient Host) RequireEnabledRunningHostAndBinding(
        string projectId,
        string pluginId)
    {
        var project = _store.RequireProject(projectId);
        var reg = _store.RequirePluginRegistration(pluginId);
        var binding = _store.GetProjectPluginBinding(project.Id, reg.Id);
        if (binding is null || !binding.IsEnabled)
        {
            throw new WorkspaceValidationException(
                "plugin_not_enabled_for_project",
                $"Plugin '{reg.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        if (_hosts.TryGetValue(reg.Id, out var host) && host.IsRunning)
            return (project, binding, host);

        if (reg.Status == PluginStatus.Faulted)
        {
            throw new WorkspaceValidationException(
                "plugin_host_crashed",
                reg.LastErrorMessage ?? $"Isolated plugin host for '{reg.DisplayName}' faulted and must be re-enabled.");
        }

        throw new WorkspaceValidationException(
            "plugin_not_running",
            $"Isolated plugin host for '{reg.DisplayName}' is stopped.");
    }

    private void OnHostCrashed(string pluginId, PluginHostClient crashedHost, string errorCode, string errorMessage)
    {
        if (_idleTrackers.TryGetValue(pluginId, out var tracker))
        {
            tracker.CancelTimer();
            tracker.StoppedForIdle = false;
        }

        bool removed = ((ICollection<KeyValuePair<string, PluginHostClient>>)_hosts).Remove(
            new KeyValuePair<string, PluginHostClient>(pluginId, crashedHost));

        if (removed && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _store.UpdatePluginRuntimeState(
                    pluginId: pluginId,
                    status: PluginStatus.Faulted,
                    clearLastHostPid: true,
                    lastErrorCode: errorCode,
                    lastErrorMessage: errorMessage);
            }
            catch
            {
            }
        }

        _ = Task.Run(async () =>
        {
            try { await crashedHost.DisposeAsync().ConfigureAwait(false); } catch { }
        });
    }

    private static async Task EnsureOsProcessTerminatedAsync(int pid)
    {
        if (pid <= 0)
            return;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 800 && ConnectorProcessContainment.IsOsProcessAlive(pid))
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                break;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var kv in _idleTrackers)
        {
            if (_idleTrackers.TryRemove(kv.Key, out var tracker))
            {
                tracker.Dispose();
            }
        }

        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            gateAcquired = true;
            foreach (var kv in _hosts)
            {
                if (_hosts.TryRemove(kv.Key, out var host))
                {
                    try { await host.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }
        finally
        {
            if (gateAcquired)
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }
            _gate.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
