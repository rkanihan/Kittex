using System.Net;
using System.Text;
using System.Text.Json;
using Kittex.Core;
using static OpenAiChecks;

internal static class ProviderNetworkFixtures
{
    private const string KeyA = "fixture-key-a";
    private const string KeyB = "fixture-key-b";
    private const string Prompt = "fixture-only provider prompt";
    private const string Delta = "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"partial\"}}\n\n";
    private const string Stop = "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
    private static readonly ChatConnection Connection = new("anthropic-fixture", "Claude fixture", "fixture-claude", "anthropic",
        WorkspaceId: "fixture-workspace");
    private static readonly ChatTurn[] History =
    [
        new("1", "user", "Hello café", Connection.Id, Connection.Model, "complete"),
        new("2", "assistant", "Hi!", Connection.Id, Connection.Model, "complete"),
        new("3", "user", Prompt, Connection.Id, Connection.Model, "complete")
    ];

    public static async Task RunAsync()
    {
        await CheckAnthropicStreamingAsync();
        await CheckAnthropicFailureAsync();
        await CheckAnthropicCancellationAsync();
        await CheckModelCatalogAsync();
        await CheckCatalogFailureAsync();
    }

    private static async Task CheckAnthropicStreamingAsync()
    {
        using var http = new HttpClient(new FixtureHandler(async (request, cancellationToken) =>
        {
            OpenAiChecks.Require(request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsoluteUri == "https://api.anthropic.com/v1/messages", "Claude adapter used the wrong endpoint.");
            OpenAiChecks.Require(request.Headers.Authorization is { Scheme: "Bearer", Parameter: KeyA },
                "Claude adapter did not use per-request bearer authentication.");
            OpenAiChecks.Require(request.Headers.GetValues("anthropic-version").Single() == "2026-10-21" &&
                request.Headers.GetValues("anthropic-workspace-id").Single() == Connection.WorkspaceId,
                "Claude adapter did not send the API version and configured workspace.");
            OpenAiChecks.Require(request.Headers.Accept.Any(value => value.MediaType == "text/event-stream"), "Claude adapter did not request SSE.");
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            OpenAiChecks.Require(root.GetProperty("model").GetString() == Connection.Model && root.GetProperty("stream").GetBoolean() &&
                root.GetProperty("max_tokens").GetInt32() > 0, "Claude adapter omitted model or streaming parameters.");
            var actual = root.GetProperty("messages").EnumerateArray().Select(value =>
                (value.GetProperty("role").GetString(), value.GetProperty("content").GetString()));
            OpenAiChecks.Require(actual.SequenceEqual(History.Select(turn => ((string?)turn.Role, (string?)turn.Text))) &&
                !body.Contains(KeyA, StringComparison.Ordinal), "Claude adapter changed chat history or included a credential in the payload.");

            const string events = "\ufeff: keepalive\r\n\r\n" +
                "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":4,\"cache_creation_input_tokens\":8,\"cache_read_input_tokens\":16,\"output_tokens\":0}}}\r\n\r\n" +
                "data: {\"type\":\"ping\"}\n\n" +
                "data: {\"type\":\"future_event\"}\n\n" +
                "data: {\"type\":\"content_block_start\",\"content_block\":{\"type\":\"text\",\"text\":\"café \"}}\n\n" +
                "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\ndata: \"delta\":{\"type\":\"text_delta\",\"text\":\"🌱\"}}\n\n" +
                "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":2}}\n\n" +
                "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":3}}\n\n" + Stop;
            return StreamResponse(new FixtureStream(events));
        }));

        var received = new List<StreamEvent>();
        await foreach (var item in new AnthropicChatProvider(http, () => KeyA).StreamAsync(Connection, History, CancellationToken.None))
            received.Add(item);
        OpenAiChecks.Require(received.SequenceEqual([new("", new(28, null)), new("café "), new("🌱"), new("", new(28, 2)), new("", new(28, 3))]),
            "Claude did not reconstruct fragmented SSE and UTF-8 or report cumulative usage.");
        OpenAiChecks.Require(http.DefaultRequestHeaders.Authorization is null, "Claude authentication must be scoped to the request.");
    }

    private static async Task CheckAnthropicFailureAsync()
    {
        foreach (var (events, kind) in new[]
        {
            ("", ProviderErrorKind.Incomplete),
            (Stop.TrimEnd('\n'), ProviderErrorKind.Incomplete),
            ("data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"max_tokens\"}}\n\n" + Stop, ProviderErrorKind.Incomplete),
            ("data: {\"type\":\"content_block_start\",\"content_block\":{\"type\":\"tool_use\"}}\n\n", ProviderErrorKind.UnsupportedContent),
            ($"data: {{\"type\":\"error\",\"error\":{{\"type\":\"overloaded_error\",\"message\":\"{KeyA} {Prompt}\"}}}}\n\n", ProviderErrorKind.Unavailable),
            ($"data: {KeyA} {Prompt}\n\n", ProviderErrorKind.InvalidResponse)
        })
        {
            using var http = new HttpClient(new FixtureHandler((_, _) =>
                Task.FromResult(StreamResponse(new FixtureStream(Delta + events)))));
            var actual = new StringBuilder();
            await RequireProviderFailureAsync(async () =>
            {
                await foreach (var item in new AnthropicChatProvider(http, () => KeyA).StreamAsync(Connection, History, CancellationToken.None))
                    actual.Append(item.Delta);
            }, kind);
            OpenAiChecks.Require(actual.ToString() == "partial", "Claude did not preserve output delivered before the stream failed.");
        }
    }

    private static async Task CheckAnthropicCancellationAsync()
    {
        using var http = new HttpClient(new FixtureHandler((_, _) =>
            Task.FromResult(StreamResponse(new FixtureStream(Delta, blockAtEnd: true)))));
        using var stop = new CancellationTokenSource();
        var provider = new AnthropicChatProvider(http, () => KeyA);
        await using var events = provider.StreamAsync(Connection, History, stop.Token).GetAsyncEnumerator();
        OpenAiChecks.Require(await events.MoveNextAsync() && events.Current.Delta == "partial", "Claude withheld the first delta.");
        var pending = events.MoveNextAsync().AsTask();
        stop.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("Claude did not honor cancellation.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private static async Task CheckModelCatalogAsync()
    {
        using var http = new HttpClient(new FixtureHandler((request, _) =>
        {
            OpenAiChecks.Require(request.Method == HttpMethod.Get && request.Content is null && request.RequestUri?.AbsolutePath == "/v1/models",
                "Model discovery must use the models endpoint without a chat payload.");
            var key = request.Headers.Authorization?.Parameter;
            OpenAiChecks.Require(request.Headers.Authorization?.Scheme == "Bearer" && key is KeyA or KeyB, "Model discovery used the wrong credential.");

            if (request.RequestUri!.Host == "api.openai.com")
            {
                OpenAiChecks.Require(!request.Headers.Contains("anthropic-version") && !request.Headers.Contains("anthropic-workspace-id"),
                    "OpenAI received an Anthropic-only header.");
                return Task.FromResult(JsonResponse(key == KeyA ? """{"data":[{"id":"open-a"}]}""" : """{"data":[{"id":"open-b"}]}"""));
            }

            OpenAiChecks.Require(request.RequestUri.Host == "api.anthropic.com" &&
                request.Headers.GetValues("anthropic-version").Single() == "2026-10-21", "Anthropic catalog used the wrong endpoint or version.");
            if (key == KeyB)
            {
                OpenAiChecks.Require(!request.Headers.Contains("anthropic-workspace-id"), "Anthropic account inherited another account’s workspace.");
                return Task.FromResult(JsonResponse("""{"data":[{"id":"claude-b"}],"has_more":false}"""));
            }
            OpenAiChecks.Require(request.Headers.GetValues("anthropic-workspace-id").Single() == Connection.WorkspaceId,
                "Anthropic catalog did not send the selected workspace.");
            if (request.RequestUri.Query.Length == 0)
            {
                return Task.FromResult(JsonResponse(
                    """{"data":[{"id":"claude-a"}],"has_more":true,"last_id":"https://example.test/elsewhere?x=1&z=2"}"""));
            }
            OpenAiChecks.Require(request.RequestUri.Query == "?after_id=https%3A%2F%2Fexample.test%2Felsewhere%3Fx%3D1%26z%3D2",
                "Anthropic cursor must remain an opaque query parameter on the same endpoint.");
            return Task.FromResult(JsonResponse("""{"data":[{"id":"claude-a"},{"id":"claude-a2"}],"has_more":false}"""));
        }));

        var results = await Task.WhenAll(
            ProviderModelCatalog.ListAsync(http, "anthropic", KeyA, CancellationToken.None, Connection.WorkspaceId),
            ProviderModelCatalog.ListAsync(http, "anthropic", KeyB, CancellationToken.None),
            ProviderModelCatalog.ListAsync(http, "openai", KeyA, CancellationToken.None, Connection.WorkspaceId),
            ProviderModelCatalog.ListAsync(http, "openai", KeyB, CancellationToken.None));
        OpenAiChecks.Require(results[0].SequenceEqual(["claude-a", "claude-a2"]) && results[1].SequenceEqual(["claude-b"]) &&
            results[2].SequenceEqual(["open-a"]) && results[3].SequenceEqual(["open-b"]),
            "Model discovery mixed accounts or lost a model during pagination.");
        OpenAiChecks.Require(http.DefaultRequestHeaders.Authorization is null, "Model discovery mutated client-wide authentication.");
    }

    private static async Task CheckCatalogFailureAsync()
    {
        int requests = 0;
        using var looping = new HttpClient(new FixtureHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(JsonResponse("""{"data":[{"id":"model"}],"has_more":true,"last_id":"repeated"}"""));
        }));
        await RequireProviderFailureAsync(() => ProviderModelCatalog.ListAsync(looping, "anthropic", KeyA, CancellationToken.None),
            ProviderErrorKind.InvalidResponse);
        OpenAiChecks.Require(requests == 2, "Model discovery did not detect a repeated Anthropic cursor.");
        await RequireProviderFailureAsync(() => ProviderModelCatalog.ListAsync(looping, "anthropic", KeyA, CancellationToken.None, "bad\r\nheader"),
            ProviderErrorKind.RequestRejected);
        OpenAiChecks.Require(requests == 2, "An invalid workspace ID reached the HTTP handler.");

        foreach (var (provider, status, payload, kind) in new[]
        {
            ("anthropic", HttpStatusCode.Unauthorized, """{"error":{"type":"authentication_error"}}""", ProviderErrorKind.InvalidKey),
            ("anthropic", HttpStatusCode.PaymentRequired, """{"error":{"type":"billing_error"}}""", ProviderErrorKind.QuotaExhausted),
            ("anthropic", HttpStatusCode.TooManyRequests, """{"error":{"type":"rate_limit_error","details":{"error_code":"enforced_spend_limit_reached"}}}""", ProviderErrorKind.QuotaExhausted),
            ("anthropic", HttpStatusCode.TooManyRequests, """{"error":{"type":"rate_limit_error"}}""", ProviderErrorKind.RateLimited),
            ("openai", HttpStatusCode.TooManyRequests, """{"error":{"type":"insufficient_quota"}}""", ProviderErrorKind.QuotaExhausted),
            ("openai", HttpStatusCode.TemporaryRedirect, "{}", ProviderErrorKind.RequestRejected)
        })
        {
            using var rejected = new HttpClient(new FixtureHandler((_, _) =>
            {
                var response = JsonResponse(payload, status);
                response.Headers.Location = new Uri("https://example.test/untrusted");
                return Task.FromResult(response);
            }));
            await RequireProviderFailureAsync(() => ProviderModelCatalog.ListAsync(rejected, provider, KeyA, CancellationToken.None), kind);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static async Task RequireProviderFailureAsync(Func<Task> action, ProviderErrorKind kind)
    {
        try
        {
            await action();
            throw new Exception($"Expected provider error {kind}.");
        }
        catch (ProviderServiceException error)
        {
            OpenAiChecks.Require(error.Kind == kind, $"Expected provider error {kind}, received {error.Kind}.");
            OpenAiChecks.Require(!error.ToString().Contains(KeyA, StringComparison.Ordinal) &&
                !error.ToString().Contains(Prompt, StringComparison.Ordinal), "Provider error exposed credential or prompt.");
        }
    }
}
