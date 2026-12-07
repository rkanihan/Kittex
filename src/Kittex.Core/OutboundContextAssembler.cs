using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public static class OutboundContextAssembler
{
    public const string PrivateIsolationReason = "Private thread sends only explicitly selected context";

    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static OutboundContextPreview Assemble(
        WorkspaceProject? project,
        bool isPrivateThread,
        string userPrompt,
        IReadOnlyList<WorkspaceAsset> explicitSelectedAssets,
        IReadOnlyList<ChatAttachment> explicitAttachments,
        ChatConnection targetConnection,
        IReadOnlyList<MemoryRecord> candidateMemories,
        bool includePersonalMemories,
        IReadOnlyList<ExternalCitationRecord>? explicitExternalResources = null,
        IReadOnlyList<string>? ambientProjectConnectors = null)
    {
        ArgumentNullException.ThrowIfNull(explicitSelectedAssets);
        ArgumentNullException.ThrowIfNull(explicitAttachments);
        ArgumentNullException.ThrowIfNull(targetConnection);
        ArgumentNullException.ThrowIfNull(candidateMemories);

        string normalizedPrompt = userPrompt ?? "";
        string destinationLabel = DestinationSwitchInspector.FormatDataDestinationLabel(targetConnection);
        var modelCapabilities = ChatContextInspector.GetCapabilities(targetConnection);

        var includedAssets = new List<WorkspaceAsset>();
        var includedAttachments = new List<ChatAttachment>();
        var includedMemories = new List<MemoryRecord>();
        var includedExternalResources = new List<ExternalCitationRecord>();
        var omittedItems = new List<OutboundOmission>();

        string? includedInstructions = null;
        string[]? includedAmbientConnectors = null;

        if (isPrivateThread)
        {
            if (!string.IsNullOrWhiteSpace(project?.Instructions))
            {
                omittedItems.Add(new OutboundOmission(
                    ItemKind: "instructions",
                    ItemLabel: "Project instructions",
                    Reason: PrivateIsolationReason));
            }

            foreach (var mem in candidateMemories)
            {
                if (!mem.IsPinned)
                    continue;

                if (mem.Scope == MemoryScope.Project &&
                    (project is null || !string.Equals(mem.ProjectId, project.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                string kind = mem.Scope == MemoryScope.Personal ? "personal_memory" : "project_memory";
                string safeLabel = string.IsNullOrWhiteSpace(mem.SourceLabel) ? mem.Id : mem.SourceLabel;
                omittedItems.Add(new OutboundOmission(
                    ItemKind: kind,
                    ItemLabel: safeLabel,
                    Reason: PrivateIsolationReason));
            }

            if (ambientProjectConnectors is { Count: > 0 })
            {
                foreach (string rawConn in ambientProjectConnectors)
                {
                    if (string.IsNullOrWhiteSpace(rawConn))
                        continue;
                    omittedItems.Add(new OutboundOmission(
                        ItemKind: "connector_context",
                        ItemLabel: rawConn.Trim(),
                        Reason: PrivateIsolationReason));
                }
            }

            if (project is not null && omittedItems.Count == 0)
            {
                omittedItems.Add(new OutboundOmission(
                    ItemKind: "project_context",
                    ItemLabel: project.Name,
                    Reason: PrivateIsolationReason));
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(project?.Instructions))
            {
                includedInstructions = project.Instructions;
            }

            if (ambientProjectConnectors is { Count: > 0 })
            {
                var nonEmptyAmbient = ambientProjectConnectors
                    .Where(static s => !string.IsNullOrWhiteSpace(s))
                    .Select(static s => s.Trim())
                    .ToArray();
                if (nonEmptyAmbient.Length > 0)
                    includedAmbientConnectors = nonEmptyAmbient;
            }

            foreach (var mem in candidateMemories)
            {
                if (!mem.IsPinned)
                    continue;

                if (mem.Scope == MemoryScope.Project)
                {
                    if (project is not null && string.Equals(mem.ProjectId, project.Id, StringComparison.Ordinal))
                    {
                        includedMemories.Add(mem);
                    }
                }
                else if (mem.Scope == MemoryScope.Personal)
                {
                    if (includePersonalMemories)
                    {
                        includedMemories.Add(mem);
                    }
                    else
                    {
                        string safeLabel = string.IsNullOrWhiteSpace(mem.SourceLabel) ? mem.Id : mem.SourceLabel;
                        omittedItems.Add(new OutboundOmission(
                            ItemKind: "personal_memory",
                            ItemLabel: safeLabel,
                            Reason: "Personal memory is not enabled for this request."));
                    }
                }
            }
        }

        // Evaluate explicitly selected workspace assets against project scope, file health, and model capabilities
        foreach (var asset in explicitSelectedAssets)
        {
            if (project is null || !string.Equals(asset.ProjectId, project.Id, StringComparison.Ordinal))
            {
                omittedItems.Add(new OutboundOmission(
                    ItemKind: "asset",
                    ItemLabel: asset.FileName,
                    Reason: "outside_project_scope: Asset belongs to a different project workspace."));
            }
            else if (EvaluateAssetCompatibility(asset, targetConnection, modelCapabilities) is { } assetOmissionReason)
            {
                omittedItems.Add(new OutboundOmission(
                    ItemKind: "asset",
                    ItemLabel: asset.FileName,
                    Reason: assetOmissionReason));
            }
            else
            {
                includedAssets.Add(asset);
            }
        }

        // Evaluate explicit chat attachments against model capabilities
        foreach (var attachment in explicitAttachments)
        {
            if (ChatContextInspector.CheckAttachmentCompatibility(targetConnection, modelCapabilities, attachment) is { } issue)
            {
                omittedItems.Add(new OutboundOmission(
                    ItemKind: "attachment",
                    ItemLabel: attachment.FileName,
                    Reason: $"model_capability_unsupported: {issue}"));
            }
            else
            {
                includedAttachments.Add(attachment);
            }
        }

        // Evaluate explicit external cited resources against project scope (allowed in same-project private threads when explicitly selected)
        long externalResourceTokens = 0;
        if (explicitExternalResources is { Count: > 0 })
        {
            var seenCitations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var resource in explicitExternalResources)
            {
                if (resource is null || !seenCitations.Add(resource.Id))
                    continue;

                if (project is null || !string.Equals(resource.ProjectId, project.Id, StringComparison.Ordinal))
                {
                    omittedItems.Add(new OutboundOmission(
                        ItemKind: "external_resource",
                        ItemLabel: resource.Title,
                        Reason: "outside_project_scope: External resource belongs to a different project workspace."));
                }
                else
                {
                    includedExternalResources.Add(resource);
                    externalResourceTokens += EstimateUtf8Tokens(resource.Excerpt) + 16;
                }
            }
        }

        object[]? externalResourcePayloads = includedExternalResources.Count > 0
            ? includedExternalResources.Select(static c => (object)new
            {
                citationId = c.Id,
                sourceKind = ConnectorFormatters.FormatCitationSourceKind(c.SourceKind),
                providerId = c.ProviderId,
                providerLabel = c.ProviderLabel,
                resourceUri = c.ResourceUri,
                remoteRevisionId = c.RemoteRevisionId,
                title = c.Title,
                mediaType = c.MediaType,
                byteLength = c.ByteLength,
                sha256 = c.ContentSha256,
                excerpt = c.Excerpt
            }).ToArray()
            : null;

        var assetPayloads = new List<object>(includedAssets.Count);
        long extraBinaryBytes = 0;
        long assetTokens = 0;

        foreach (var asset in includedAssets)
        {
            bool isImage = asset.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            bool isPdf = asset.MediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
            bool isOpenXml = ChatAttachmentValidator.IsOfficeOpenXmlMediaType(asset.MediaType) ||
                             ChatAttachmentValidator.IsOfficeOpenXmlExtension(asset.FileName);
            string? textExcerpt = null;

            if (isOpenXml || (isPdf && !modelCapabilities.SupportsPdf))
            {
                if (DocumentIngestionService.TryExtractBoundedAssetExcerpt(asset.ResolvedPath, asset.FileName, asset.MediaType, maxChars: 6 * 1024, out string docExcerpt))
                {
                    textExcerpt = docExcerpt;
                    assetTokens += EstimateUtf8Tokens(docExcerpt) + 16;
                }
                else
                {
                    assetTokens += Math.Clamp((asset.ByteLength + 119L) / 120L, 250L, 12_000L);
                }
            }
            else if (!isImage && !isPdf && File.Exists(asset.ResolvedPath) &&
                !ScopedFileExplorer.ContainsTrashDirectorySegment(asset.ResolvedPath) &&
                WorkspacePreviewLoader.TryReadFileText(asset.ResolvedPath, maxBytes: 8 * 1024, out string snippet, out _))
            {
                textExcerpt = snippet;
                assetTokens += EstimateUtf8Tokens(snippet) + 12;
            }
            else if (isImage)
            {
                extraBinaryBytes += asset.ByteLength;
                assetTokens += 1_100;
            }
            else if (isPdf)
            {
                extraBinaryBytes += asset.ByteLength;
                assetTokens += Math.Clamp((asset.ByteLength + 119L) / 120L, 500L, 32_000L);
            }
            else
            {
                extraBinaryBytes += asset.ByteLength;
                assetTokens += Math.Max(16, (asset.ByteLength + 3L) / 4L);
            }

            assetPayloads.Add(new
            {
                assetId = asset.Id,
                fileName = asset.FileName,
                displayLabel = asset.DisplayLabel,
                mediaType = asset.MediaType,
                byteLength = asset.ByteLength,
                sha256 = asset.CurrentSha256,
                textExcerpt
            });
        }

        long attachmentTokens = 0;
        foreach (var att in includedAttachments)
        {
            extraBinaryBytes += ChatAttachmentValidator.IsOfficeOpenXmlMediaType(att.MediaType)
                ? Math.Min(att.ByteLength, 64 * 1024L)
                : att.ByteLength;
            attachmentTokens += att.Kind switch
            {
                ChatAttachmentKind.Image => 1_100,
                ChatAttachmentKind.Pdf => Math.Clamp((att.ByteLength + 119L) / 120L, 500L, 32_000L),
                ChatAttachmentKind.Text when ChatAttachmentValidator.IsOfficeOpenXmlMediaType(att.MediaType) =>
                    Math.Clamp((att.ByteLength + 119L) / 120L, 250L, 12_000L),
                ChatAttachmentKind.Text => (att.ByteLength + 3L) / 4L + 12L,
                _ => 100
            };
        }

        var effectiveThinking = ProviderModelCatalog.NormalizeThinkingEffort(
            targetConnection.Provider,
            targetConnection.Model,
            targetConnection.ThinkingEffort);

        string? previewThinkingEffort = effectiveThinking != ThinkingEffort.Default
            ? ThinkingEffortFormatters.FormatWireValue(effectiveThinking)
            : null;
        string normalizedProv = (targetConnection.Provider ?? "").Trim().ToLowerInvariant();

        OpenAiReasoningPreview? openAiReasoning = null;
        string? codexEffort = null;
        AnthropicThinkingPreview? anthropicThinking = null;
        GeminiGenerationConfigPreview? geminiGenConfig = null;
        string? compatReasoningEffort = null;

        if (effectiveThinking != ThinkingEffort.Default)
        {
            switch (normalizedProv)
            {
                case "openai":
                    if (OpenAiChatProvider.ResolveReasoningEffortWireValue(targetConnection.Model, targetConnection.ThinkingEffort) is { } oaEffort)
                        openAiReasoning = new OpenAiReasoningPreview(oaEffort);
                    break;
                case "codex":
                    codexEffort = effectiveThinking switch
                    {
                        ThinkingEffort.Low => "low",
                        ThinkingEffort.Medium => "medium",
                        ThinkingEffort.High => "high",
                        ThinkingEffort.ExtraHigh => "xhigh",
                        _ => null
                    };
                    break;
                case "anthropic":
                {
                    var (emitDisabled, budgetTokens, _) = AnthropicChatProvider.ResolveThinkingConfig(targetConnection.Model, targetConnection.ThinkingEffort);
                    if (emitDisabled)
                        anthropicThinking = new AnthropicThinkingPreview("disabled", null);
                    else if (budgetTokens > 0)
                        anthropicThinking = new AnthropicThinkingPreview("enabled", budgetTokens);
                    break;
                }
                case "gemini":
                    if (GeminiChatProvider.ResolveThinkingBudget(targetConnection.Model, targetConnection.ThinkingEffort) is { } gemBudget)
                        geminiGenConfig = new GeminiGenerationConfigPreview(new GeminiThinkingConfigPreview(gemBudget));
                    break;
                case "deepseek" or "grok" or "compatible":
                    compatReasoningEffort = OpenAiCompatibleChatProvider.ResolveReasoningEffortWireValue(
                        normalizedProv,
                        targetConnection.Model,
                        targetConnection.ThinkingEffort);
                    break;
            }
        }

        var payloadObject = new OutboundPayloadPreviewDto(
            Destination: destinationLabel,
            Provider: targetConnection.Provider,
            Model: targetConnection.Model,
            ThinkingEffort: previewThinkingEffort,
            Reasoning: openAiReasoning,
            Effort: codexEffort,
            Thinking: anthropicThinking,
            GenerationConfig: geminiGenConfig,
            ReasoningEffort: compatReasoningEffort,
            ProjectId: project?.Id,
            IsPrivateThread: isPrivateThread,
            Instructions: includedInstructions,
            Memories: includedMemories.Select(static m => new
            {
                memoryId = m.Id,
                scope = WorkspaceFormatters.FormatMemoryScope(m.Scope),
                factText = m.FactText,
                sourceKind = WorkspaceFormatters.FormatMemorySourceKind(m.SourceKind),
                sourceId = m.SourceId,
                sourceLabel = m.SourceLabel
            }).ToArray(),
            Assets: assetPayloads,
            Attachments: includedAttachments.Select(static a => new
            {
                attachmentId = a.Id,
                fileName = a.FileName,
                mediaType = a.MediaType,
                byteLength = a.ByteLength,
                sha256 = a.Sha256
            }).ToArray(),
            ExternalResources: externalResourcePayloads,
            AmbientConnectors: includedAmbientConnectors,
            Prompt: normalizedPrompt);

        string serializedPreview = JsonSerializer.Serialize(payloadObject, PayloadJsonOptions);
        int serializedUtf8Bytes = Encoding.UTF8.GetByteCount(serializedPreview);
        long totalBytes = serializedUtf8Bytes + extraBinaryBytes;
        int estimatedBytes = totalBytes > int.MaxValue ? int.MaxValue : (int)Math.Max(1, totalBytes);

        long totalTokens = 4 + EstimateUtf8Tokens(normalizedPrompt);
        if (includedInstructions is not null)
            totalTokens += 4 + EstimateUtf8Tokens(includedInstructions);
        foreach (var mem in includedMemories)
            totalTokens += 4 + EstimateUtf8Tokens(mem.FactText);

        totalTokens += assetTokens + attachmentTokens + externalResourceTokens;
        int estimatedTokens = totalTokens > int.MaxValue ? int.MaxValue : (int)Math.Max(1, totalTokens);

        return new OutboundContextPreview(
            ProjectId: project?.Id,
            IsPrivateThread: isPrivateThread,
            DestinationLabel: destinationLabel,
            IncludedInstructions: includedInstructions,
            IncludedAssets: includedAssets,
            IncludedAttachments: includedAttachments,
            IncludedMemories: includedMemories,
            OmittedItems: omittedItems,
            SerializedPayloadPreview: serializedPreview,
            EstimatedBytes: estimatedBytes,
            EstimatedTokens: estimatedTokens,
            IncludedExternalResources: includedExternalResources);
    }

    public static OutboundContextPreview AssembleForThread(
        WorkspaceStore workspaceStore,
        ChatStore chatStore,
        string threadId,
        string connectionId,
        string userPrompt,
        IReadOnlyList<string>? explicitAssetIds = null,
        IReadOnlyList<ChatAttachment>? explicitAttachments = null,
        bool includePersonalMemories = false,
        IReadOnlyList<string>? explicitCitationIds = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceStore);
        ArgumentNullException.ThrowIfNull(chatStore);

        if (string.IsNullOrWhiteSpace(threadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");
        if (string.IsNullOrWhiteSpace(connectionId))
            throw new WorkspaceValidationException("invalid_argument", "Connection ID is required.");

        string trimmedThreadId = threadId.Trim();
        string trimmedConnId = connectionId.Trim();

        var connection = chatStore.GetConnection(trimmedConnId)
            ?? throw new WorkspaceNotFoundException("connection_not_found", $"Connection '{trimmedConnId}' was not found.");

        var binding = workspaceStore.GetThreadBinding(trimmedThreadId);
        if (binding is null)
        {
            bool existsInChatStore = chatStore.ListThreads().Any(t => string.Equals(t.Id, trimmedThreadId, StringComparison.Ordinal));
            if (!existsInChatStore)
            {
                throw new WorkspaceNotFoundException("thread_not_found", $"Thread '{trimmedThreadId}' was not found.");
            }
        }

        WorkspaceProject? project = binding?.ProjectId is { Length: > 0 } pid
            ? workspaceStore.GetProject(pid)
            : null;
        bool isPrivate = binding?.IsPrivate ?? false;

        var selectedAssets = new List<WorkspaceAsset>();
        if (explicitAssetIds is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawId in explicitAssetIds)
            {
                if (string.IsNullOrWhiteSpace(rawId))
                    continue;

                string trimmedAssetId = rawId.Trim();
                if (!seen.Add(trimmedAssetId))
                    continue;

                var asset = workspaceStore.GetAsset(trimmedAssetId)
                    ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{trimmedAssetId}' was not found.");
                if (project is null || !string.Equals(asset.ProjectId, project.Id, StringComparison.Ordinal))
                {
                    throw new WorkspaceNotFoundException(
                        "asset_not_found",
                        project is null
                            ? $"Asset '{trimmedAssetId}' cannot be attached to an unbound non-project thread."
                            : $"Asset '{trimmedAssetId}' was not found in project '{project.Id}'.");
                }

                selectedAssets.Add(workspaceStore.RefreshAssetStatus(asset.Id));
            }
        }

        var selectedCitations = new List<ExternalCitationRecord>();
        if (explicitCitationIds is { Count: > 0 })
        {
            var seenCiteIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawCiteId in explicitCitationIds)
            {
                if (string.IsNullOrWhiteSpace(rawCiteId))
                    continue;

                string trimmedCiteId = rawCiteId.Trim();
                if (!seenCiteIds.Add(trimmedCiteId))
                    continue;

                var citation = workspaceStore.GetExternalCitation(trimmedCiteId)
                    ?? throw new WorkspaceNotFoundException("resource_not_found", $"External resource '{trimmedCiteId}' was not found.");

                if (project is null || !string.Equals(citation.ProjectId, project.Id, StringComparison.Ordinal))
                {
                    throw new WorkspaceNotFoundException(
                        "resource_not_found",
                        project is null
                            ? $"External resource '{trimmedCiteId}' cannot be attached to an unbound non-project thread."
                            : $"External resource '{trimmedCiteId}' was not found in project '{project.Id}'.");
                }

                selectedCitations.Add(citation);
            }
        }

        List<string>? ambientConnectors = null;
        if (project is not null)
        {
            var ambientList = new List<string>();
            foreach (var srv in workspaceStore.ListEnabledMcpServersForProject(project.Id))
                ambientList.Add($"MCP server: {srv.DisplayName}");
            foreach (var plug in workspaceStore.ListEnabledPluginsForProject(project.Id))
                ambientList.Add($"Plugin: {plug.DisplayName}");
            foreach (var conn in workspaceStore.ListEnabledConnectorsForProject(project.Id))
                ambientList.Add($"Cloud connector: {conn.DisplayName}");

            if (ambientList.Count > 0)
                ambientConnectors = ambientList;
        }

        var candidateMemories = new List<MemoryRecord>();
        if (project is not null)
        {
            candidateMemories.AddRange(workspaceStore.ListMemories(project.Id, MemoryScope.Project));
        }

        candidateMemories.AddRange(workspaceStore.ListMemories(projectId: null, scope: MemoryScope.Personal));

        return Assemble(
            project: project,
            isPrivateThread: isPrivate,
            userPrompt: userPrompt,
            explicitSelectedAssets: selectedAssets,
            explicitAttachments: explicitAttachments ?? [],
            targetConnection: connection,
            candidateMemories: candidateMemories,
            includePersonalMemories: includePersonalMemories,
            explicitExternalResources: selectedCitations,
            ambientProjectConnectors: ambientConnectors);
    }

    private static string? EvaluateAssetCompatibility(
        WorkspaceAsset asset,
        ChatConnection connection,
        ModelCapabilities capabilities)
    {
        if (!capabilities.SupportsChat)
        {
            return $"model_capability_unsupported: Model '{connection.Model}' does not accept chat inputs.";
        }

        if (asset.HealthStatus == AssetHealthStatus.MissingExternal ||
            !File.Exists(asset.ResolvedPath) ||
            ScopedFileExplorer.ContainsTrashDirectorySegment(asset.ResolvedPath))
        {
            return $"missing_external: External file '{asset.FileName}' is missing at '{asset.ResolvedPath}'.";
        }

        if (asset.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            if (!capabilities.SupportsImages)
            {
                return $"model_capability_unsupported: Model '{connection.Model}' does not support image/vision inputs ('{asset.FileName}').";
            }

            if (capabilities.MaxImageBytes > 0 && asset.ByteLength > capabilities.MaxImageBytes)
            {
                return $"model_capability_unsupported: Image '{asset.FileName}' ({ChatAttachmentValidator.FormatSize(asset.ByteLength)}) exceeds model image limit.";
            }

            return null;
        }

        if (asset.MediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            long maxPdfBytes = capabilities.MaxPdfBytes > 0 ? capabilities.MaxPdfBytes : ChatAttachmentValidator.MaxPdfBytes;
            if (asset.ByteLength > maxPdfBytes)
            {
                return $"model_capability_unsupported: PDF '{asset.FileName}' ({ChatAttachmentValidator.FormatSize(asset.ByteLength)}) exceeds model PDF limit.";
            }

            if (!capabilities.SupportsPdf &&
                !DocumentIngestionService.TryExtractBoundedAssetExcerpt(asset.ResolvedPath, asset.FileName, asset.MediaType, 2048, out _))
            {
                return $"model_capability_unsupported: Model '{connection.Model}' does not support PDF inputs ('{asset.FileName}').";
            }

            return null;
        }

        if (ChatAttachmentValidator.IsOfficeOpenXmlMediaType(asset.MediaType) ||
            ChatAttachmentValidator.IsOfficeOpenXmlExtension(asset.FileName))
        {
            if (asset.ByteLength > ChatAttachmentValidator.MaxDocumentBytes)
            {
                return $"model_capability_unsupported: Document '{asset.FileName}' ({ChatAttachmentValidator.FormatSize(asset.ByteLength)}) exceeds 20 MiB document limit.";
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(asset.ResolvedPath);
                string extOrType = ChatAttachmentValidator.IsOfficeOpenXmlMediaType(asset.MediaType)
                    ? asset.MediaType
                    : Path.GetExtension(asset.FileName);
                if (ChatAttachmentValidator.IsValidOfficeOpenXmlPayload(extOrType, bytes))
                    return null;
            }
            catch
            {
            }

            return $"model_capability_unsupported: Office document '{asset.FileName}' is not a valid OpenXML package.";
        }

        if (WorkspacePreviewLoader.TryReadFileText(asset.ResolvedPath, maxBytes: 4 * 1024, out _, out _))
        {
            return null;
        }

        return $"model_capability_unsupported: Binary file '{asset.FileName}' ({asset.MediaType}) is not supported as chat context.";
    }

    private static long EstimateUtf8Tokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (Encoding.UTF8.GetByteCount(text) + 3L) / 4L;

    private sealed record OpenAiReasoningPreview(string Effort);

    private sealed record AnthropicThinkingPreview(
        string Type,
        [property: JsonPropertyName("budget_tokens")] int? BudgetTokens);

    private sealed record GeminiThinkingConfigPreview(int ThinkingBudget);

    private sealed record GeminiGenerationConfigPreview(GeminiThinkingConfigPreview ThinkingConfig);

    private sealed record OutboundPayloadPreviewDto(
        string Destination,
        string? Provider,
        string? Model,
        string? ThinkingEffort,
        OpenAiReasoningPreview? Reasoning,
        string? Effort,
        AnthropicThinkingPreview? Thinking,
        GeminiGenerationConfigPreview? GenerationConfig,
        [property: JsonPropertyName("reasoning_effort")] string? ReasoningEffort,
        string? ProjectId,
        bool IsPrivateThread,
        string? Instructions,
        object[] Memories,
        List<object> Assets,
        object[] Attachments,
        object[]? ExternalResources,
        string[]? AmbientConnectors,
        string Prompt);
}
