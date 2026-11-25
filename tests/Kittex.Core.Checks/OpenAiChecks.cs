using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kittex.Core;

internal static class OpenAiChecks
{
    private const string Key = "fixture-api-key";
    private const string Prompt = "fixture-only prompt";
    private const string Delta = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n";
    private const string Completed = "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n";
    private static readonly ChatConnection Connection = new("fixture", "Fixture", "fixture-model");
    private static readonly ChatTurn[] History =
    [
        new("fixture-user", "user", "Hello", Connection.Id, Connection.Model, "completed"),
        new("fixture-assistant", "assistant", "Hi!", Connection.Id, Connection.Model, "completed"),
        new("fixture-latest", "user", Prompt, Connection.Id, Connection.Model, "completed")
    ];

    public static async Task RunAsync()
    {
        await CheckStreamingRequestAsync();
        await CheckRejectedKeyAsync();
        await CheckStreamErrorsAsync();
        await CheckCancellationAsync();
    }

    private static async Task CheckStreamingRequestAsync()
    {
        string key = Key;
        using var http = new HttpClient(new FixtureHandler(async (request, cancellationToken) =>
        {
            Require(request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == "https://api.openai.com/v1/responses",
                "OpenAI request should POST to the Responses API.");
            Require(request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization.Parameter == key,
                "OpenAI request should use the current key as the bearer credential.");
            Require(request.Headers.Accept.Any(option => option.MediaType == "text/event-stream"),
                "OpenAI request should accept SSE.");

            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            Require(root.GetProperty("model").GetString() == Connection.Model &&
                root.GetProperty("stream").GetBoolean() && !root.GetProperty("store").GetBoolean(),
                "OpenAI request should use the selected model and disable API response storage.");
            var input = root.GetProperty("input");
            Require(input.GetArrayLength() == History.Length, "OpenAI request should contain the conversation history.");
            for (int index = 0; index < History.Length; index++)
            {
                Require(input[index].GetProperty("role").GetString() == History[index].Role &&
                    input[index].GetProperty("content").GetString() == History[index].Text,
                    "OpenAI request should preserve history order, role, and text.");
            }
            Require(!body.Contains(key, StringComparison.Ordinal), "OpenAI request body included the API key.");

            const string events = "\ufeff: keepalive\r\n\r\n" +
                "event: response.output_text.delta\r\n" +
                "data: {\"type\":\"response.output_text.delta\",\r\n" +
                "data: \"delta\":\"café \"}\r\n\r\n" +
                "data: {\"type\":\"response.output_text.done\",\"text\":\"ignored\"}\n\n" +
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"🌱\"}\n\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":17,\"output_tokens\":2}}}\n\n";
            return StreamResponse(new FixtureStream(events));
        }));

        var provider = new OpenAiChatProvider(http, () => key);
        Require((await ReadAllAsync(provider)).SequenceEqual([new("café "), new("🌱"), new("", new(17, 2))]),
            "OpenAI should stream each delta once in order and report terminal token usage.");
        key = "fixture-key-rotated";
        Require((await ReadAllAsync(provider)).Count == 3, "OpenAI stream should work after changing the fixture key.");
        Require(http.DefaultRequestHeaders.Authorization is null, "OpenAI authentication must be scoped to the request.");
    }

    private static async Task CheckRejectedKeyAsync()
    {
        using var http = new HttpClient(new FixtureHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent($"The server echoed {Key} and {Prompt}.")
        })));
        await RequireFailureAsync(new OpenAiChatProvider(http, () => Key), OpenAiChatError.Unauthorized);
        await RequireFailureAsync(new OpenAiChatProvider(http, () => Key + "\r\n"), OpenAiChatError.Configuration);
        await RequireFailureAsync(new OpenAiChatProvider(http, () => throw new InvalidOperationException(Key)),
            OpenAiChatError.Configuration);
        foreach (var (status, code, expected) in new[]
        {
            (HttpStatusCode.TooManyRequests, "rate_limit_exceeded", OpenAiChatError.RateLimit),
            (HttpStatusCode.TooManyRequests, "credit_balance_exhausted", OpenAiChatError.QuotaExhausted),
            (HttpStatusCode.PaymentRequired, "billing_error", OpenAiChatError.QuotaExhausted)
        })
        {
            using var rejected = new HttpClient(new FixtureHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent($"{{\"error\":{{\"code\":\"{code}\",\"message\":\"{Key} {Prompt}\"}}}}")
            })));
            await RequireFailureAsync(new OpenAiChatProvider(rejected, () => Key), expected);
        }
    }

    private static async Task CheckStreamErrorsAsync()
    {
        foreach (var (events, expected) in new[]
        {
            (Delta + "data: [DONE]\n\n", OpenAiChatError.Incomplete),
            (Delta + Completed.TrimEnd('\n'), OpenAiChatError.Incomplete),
            (Delta + "data: {\"type\":\"response.incomplete\"}\n\n", OpenAiChatError.Incomplete),
            (Delta + "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"failed\"}}\n\n", OpenAiChatError.InvalidResponse),
            (Delta + $"data: {Key} {Prompt}\n\n", OpenAiChatError.InvalidResponse),
            (Delta + $"data: {{\"type\":\"error\",\"code\":\"invalid_api_key\",\"message\":\"{Key} {Prompt}\"}}\n\n", OpenAiChatError.Unauthorized)
        })
        {
            using var http = new HttpClient(new FixtureHandler((_, _) => Task.FromResult(StreamResponse(new FixtureStream(events)))));
            await RequireFailureAsync(new OpenAiChatProvider(http, () => Key), expected, "partial");
        }
    }

    private static async Task CheckCancellationAsync()
    {
        using var http = new HttpClient(new FixtureHandler((_, _) =>
            Task.FromResult(StreamResponse(new FixtureStream(Delta, blockAtEnd: true)))));
        using var cancellation = new CancellationTokenSource();
        var provider = new OpenAiChatProvider(http, () => Key);
        await using var stream = provider.StreamAsync(Connection, History, cancellation.Token).GetAsyncEnumerator();
        Require(await stream.MoveNextAsync() && stream.Current.Delta == "partial", "The initial delta should arrive before completion.");

        Task<bool> waiting = stream.MoveNextAsync().AsTask();
        cancellation.Cancel();
        try
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("The OpenAI stream should stop on cancellation.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private static async Task<List<StreamEvent>> ReadAllAsync(OpenAiChatProvider provider)
    {
        var events = new List<StreamEvent>();
        await foreach (var item in provider.StreamAsync(Connection, History, CancellationToken.None))
            events.Add(item);
        return events;
    }

    private static async Task RequireFailureAsync(OpenAiChatProvider provider, OpenAiChatError expected, string? expectedPartial = null)
    {
        var partial = new StringBuilder();
        try
        {
            await foreach (var item in provider.StreamAsync(Connection, History, CancellationToken.None))
                partial.Append(item.Delta);
        }
        catch (OpenAiChatException error)
        {
            Require(error.Category == expected, $"Expected OpenAI error {expected}, received {error.Category}.");
            Require(partial.ToString() == (expectedPartial ?? ""), "The expected partial output should arrive before the error.");
            Require(!error.ToString().Contains(Key, StringComparison.Ordinal) &&
                !error.ToString().Contains(Prompt, StringComparison.Ordinal), "OpenAI error text should omit credentials and prompts.");
            return;
        }

        throw new Exception($"Expected OpenAI error {expected}.");
    }

    internal static HttpResponseMessage StreamResponse(Stream stream) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(stream) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } }
    };

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    internal sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    internal sealed class FixtureStream(string events, bool blockAtEnd = false) : MemoryStream(Encoding.UTF8.GetBytes(events))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (blockAtEnd && Position == Length)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            return await base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
        }
    }
}
