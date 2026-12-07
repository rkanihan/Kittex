using System.Collections;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Kittex.Core;

public enum ChatAttachmentKind
{
    Image,
    Pdf,
    Text
}

public sealed record ChatAttachment(
    string Id,
    string FileName,
    string MediaType,
    ChatAttachmentKind Kind,
    long ByteLength,
    string Sha256)
{
    internal string? StoragePath { get; init; }
    internal byte[]? InlineBytes { get; init; }

    public static ChatAttachment CreateInline(string id, string fileName, string mediaType, ChatAttachmentKind kind, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        ArgumentNullException.ThrowIfNull(bytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new ChatAttachment(id, fileName, mediaType, kind, bytes.LongLength, hash) { InlineBytes = bytes };
    }

    public async ValueTask<byte[]> ReadBytesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (InlineBytes is { } inline)
            return inline;
        if (!string.IsNullOrEmpty(StoragePath))
            return await File.ReadAllBytesAsync(StoragePath, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException($"The saved content for “{FileName}” is unavailable.");
    }

    public bool Equals(ChatAttachment? other) =>
        other is not null &&
        Id == other.Id &&
        FileName == other.FileName &&
        MediaType == other.MediaType &&
        Kind == other.Kind &&
        ByteLength == other.ByteLength &&
        Sha256 == other.Sha256;

    public override int GetHashCode() => HashCode.Combine(Id, FileName, MediaType, Kind, ByteLength, Sha256);
}

[CollectionBuilder(typeof(AttachmentListBuilder), nameof(AttachmentListBuilder.Create))]
public readonly struct AttachmentList : IReadOnlyList<ChatAttachment>, IEquatable<AttachmentList>
{
    public static readonly AttachmentList Empty = default;
    private readonly ChatAttachment[]? _items;

    public AttachmentList(IEnumerable<ChatAttachment>? items)
    {
        var array = items switch
        {
            null => null,
            ChatAttachment[] { Length: 0 } => null,
            IReadOnlyCollection<ChatAttachment> { Count: 0 } => null,
            _ => items.ToArray()
        };
        _items = array is { Length: > 0 } ? array : null;
    }

    public int Count => _items?.Length ?? 0;

    public ChatAttachment this[int index] => (_items ?? [])[index];

    public IEnumerator<ChatAttachment> GetEnumerator() => ((IEnumerable<ChatAttachment>)(_items ?? [])).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(AttachmentList other) =>
        ReferenceEquals(_items, other._items) || (_items ?? []).SequenceEqual(other._items ?? []);

    public override bool Equals(object? obj) => obj is AttachmentList other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        if (_items is not null)
        {
            foreach (var item in _items)
                hash.Add(item);
        }

        return hash.ToHashCode();
    }

    public static bool operator ==(AttachmentList left, AttachmentList right) => left.Equals(right);

    public static bool operator !=(AttachmentList left, AttachmentList right) => !left.Equals(right);

    public static implicit operator AttachmentList(ChatAttachment[] items) => new(items);
}

public static class AttachmentListBuilder
{
    public static AttachmentList Create(ReadOnlySpan<ChatAttachment> items) =>
        items.IsEmpty ? AttachmentList.Empty : new AttachmentList(items.ToArray());
}

public enum ConnectionAccessKind
{
    NativeChat,
    SubscriptionSession,
    ExternalHandoff
}

public enum BillingProfileKind
{
    WorkApi,
    PersonalSubscription,
    PersonalApi,
    LocalEndpoint
}

public enum SessionLifecycleState
{
    Active,
    SignedOut,
    Cancelled,
    Expired,
    Revoked,
    QuotaExhausted
}

public enum ThinkingEffort
{
    Default = 0,
    Off = 1,
    Low = 2,
    Medium = 3,
    High = 4,
    ExtraHigh = 5
}

public sealed record ConnectionModelCatalogRecord(
    string ConnectionId,
    string Provider,
    IReadOnlyList<string> Models,
    long FetchedUtc);

public static class ThinkingEffortFormatters
{
    public static string FormatWireValue(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Default => "default",
        ThinkingEffort.Off => "off",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.ExtraHigh => "extra_high",
        _ => "default"
    };

    public static bool TryParseWireValue(string? raw, out ThinkingEffort effort)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            effort = ThinkingEffort.Default;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "default" or "auto":
                effort = ThinkingEffort.Default;
                return true;
            case "off" or "none" or "disabled":
                effort = ThinkingEffort.Off;
                return true;
            case "low" or "minimal":
                effort = ThinkingEffort.Low;
                return true;
            case "medium" or "med":
                effort = ThinkingEffort.Medium;
                return true;
            case "high":
                effort = ThinkingEffort.High;
                return true;
            case "extra_high" or "extra-high" or "extrahigh" or "xhigh" or "max" or "extra high":
                effort = ThinkingEffort.ExtraHigh;
                return true;
            default:
                effort = ThinkingEffort.Default;
                return false;
        }
    }

    public static ThinkingEffort ParseWireValue(string? raw) =>
        TryParseWireValue(raw, out var effort) ? effort : ThinkingEffort.Default;

    public static string FormatDisplayLabel(ThinkingEffort effort, string? provider = null) => effort switch
    {
        ThinkingEffort.Default => "Auto",
        ThinkingEffort.Off => "Off",
        ThinkingEffort.Low => "Low",
        ThinkingEffort.Medium => "Medium",
        ThinkingEffort.High => "High",
        ThinkingEffort.ExtraHigh =>
            string.Equals(provider, "anthropic", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase)
                ? "Max"
                : "Extra High",
        _ => "Auto"
    };
}

public sealed record EndpointCapabilities(
    bool Text = true,
    bool Streaming = true,
    bool Vision = false,
    bool Attachments = false,
    bool Tools = false,
    bool Citations = false,
    bool Audio = false);

public sealed record ChatConnection(
    string Id,
    string DisplayName,
    string Model,
    string Provider = "local",
    long CredentialRevision = 0,
    string? WorkspaceId = null,
    ConnectionAccessKind AccessKind = ConnectionAccessKind.NativeChat,
    BillingProfileKind BillingKind = BillingProfileKind.WorkApi,
    string? EndpointOrigin = null,
    string? EndpointBaseUrl = null,
    SessionLifecycleState LifecycleState = SessionLifecycleState.Active,
    EndpointCapabilities? Capabilities = null,
    string? AccountTier = null,
    ThinkingEffort ThinkingEffort = ThinkingEffort.Default);

public sealed record ChatTurn(string Id, string Role, string Text, string ConnectionId, string Model, string Status,
    string Provider = "local", string ConnectionName = "", long CredentialRevision = 0, TokenUsage? Usage = null,
    AttachmentList Attachments = default);

public sealed record ChatThread(string Id, string Title, string Draft);

public sealed record TokenUsage(long? InputTokens, long? OutputTokens);

public sealed record ChatToolDefinition(string Name, string Description, string ParametersJsonSchema);

public sealed record ChatToolCall(string Id, string Name, string ArgumentsJson, int Index = 0);

public sealed record StreamEvent(string Delta, TokenUsage? Usage = null, ChatToolCall? ToolCall = null);

public interface IChatProvider
{
    IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        CancellationToken cancellationToken);
}
