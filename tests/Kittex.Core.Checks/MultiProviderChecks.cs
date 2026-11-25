using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kittex.Core;
using Microsoft.Data.Sqlite;
using static OpenAiChecks;

internal static class MultiProviderChecks
{
    private const string OpenAiKey = "fixture-openai-secret";
    private const string AnthropicKey = "fixture-anthropic-secret";
    private const string SecretPrompt = "secret-prompt-text-do-not-echo";

    private static readonly byte[] ValidPng =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];

    private static readonly byte[] ValidJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    private static readonly byte[] ValidGif = "GIF89a\u0001\u0000\u0001\u0000"u8.ToArray();

    private static readonly byte[] ValidWebp =
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x14, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P', (byte)'V', (byte)'P', (byte)'8', (byte)' '];

    private static readonly byte[] ValidPdf = "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF"u8.ToArray();

    public static async Task RunAsync()
    {
        await CheckAttachmentValidationAsync();
        await CheckAttachmentStorageAndMigrationAsync();
        CheckModelSwitchingPreview();
        await CheckStreamEdgeCasesAsync();
        await CheckOversizedContextAndUnsupportedImagesAsync();
        await CheckMultiProviderRoundTripAsync();
    }

    private static async Task CheckAttachmentValidationAsync()
    {
        Require(ChatAttachmentValidator.Validate("diagram.png", ValidPng) is { IsValid: true, Attachment: { Kind: ChatAttachmentKind.Image, MediaType: "image/png" } },
            "Valid PNG should be accepted.");
        Require(ChatAttachmentValidator.Validate("photo.JPG", ValidJpeg) is { IsValid: true, Attachment: { Kind: ChatAttachmentKind.Image, MediaType: "image/jpeg" } },
            "Valid JPEG should be accepted.");
        Require(ChatAttachmentValidator.Validate("anim.gif", ValidGif) is { IsValid: true, Attachment: { Kind: ChatAttachmentKind.Image, MediaType: "image/gif" } },
            "Valid GIF should be accepted.");
        Require(ChatAttachmentValidator.Validate("card.webp", ValidWebp) is { IsValid: true, Attachment: { Kind: ChatAttachmentKind.Image, MediaType: "image/webp" } },
            "Valid WebP should be accepted.");
        Require(ChatAttachmentValidator.Validate("spec.pdf", ValidPdf) is { IsValid: true, Attachment: { Kind: ChatAttachmentKind.Pdf, MediaType: "application/pdf" } },
            "Valid PDF should be accepted.");

        var utf8WithBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat("Café notes 🌸"u8.ToArray()).ToArray();
        var textValidation = ChatAttachmentValidator.Validate("notes.md", utf8WithBom);
        Require(textValidation is { IsValid: true, Attachment: { Kind: ChatAttachmentKind.Text, MediaType: "text/markdown" } } &&
            ChatAttachmentValidator.DecodeUtf8Text(textValidation.Attachment!.Bytes) == "Café notes 🌸",
            "UTF-8 Markdown with BOM should be accepted and decoded cleanly.");

        foreach (var (name, bytes) in new (string, byte[])[]
        {
            ("vector.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"u8.ToArray()),
            ("bitmap.bmp", [(byte)'B', (byte)'M', 0x36, 0x00, 0x00, 0x00]),
            ("scan.tiff", [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00]),
            ("disguised.png", "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"u8.ToArray()),
            ("corrupt.png", [0x01, 0x02, 0x03, 0x04]),
            ("corrupt.pdf", "not a pdf"u8.ToArray()),
            ("empty.txt", []),
            ("blank.txt", "   \r\n\t "u8.ToArray()),
            ("binary.txt", [0x48, 0x69, 0x00, 0x41]),
            ("invalid-utf8.txt", [0xFF, 0xFE, 0xFD]),
            ("archive.zip", [0x50, 0x4B, 0x03, 0x04])
        })
        {
            var rejected = ChatAttachmentValidator.Validate(name, bytes);
            Require(!rejected.IsValid && !string.IsNullOrWhiteSpace(rejected.Error) &&
                rejected.Error.Contains(name, StringComparison.Ordinal),
                $"Unsupported input {name} should be rejected with an explanation naming the file.");
        }

        var tempDir = Directory.CreateTempSubdirectory("kittex-attachment-validation-");
        try
        {
            var validPath = Path.Combine(tempDir.FullName, "readme.txt");
            await File.WriteAllTextAsync(validPath, "Local text file", Encoding.UTF8);
            Require((await ChatAttachmentValidator.ValidateFileAsync(validPath)).IsValid, "Valid file on disk should pass.");

            var oversizedTextPath = Path.Combine(tempDir.FullName, "huge.txt");
            await File.WriteAllBytesAsync(oversizedTextPath, new byte[ChatAttachmentValidator.MaxTextBytes + 10]);
            var oversizedResult = await ChatAttachmentValidator.ValidateFileAsync(oversizedTextPath);
            Require(!oversizedResult.IsValid && oversizedResult.Error!.Contains("1 MiB", StringComparison.Ordinal),
                "Oversized text file should be rejected before loading into a turn.");

            var missingResult = await ChatAttachmentValidator.ValidateFileAsync(Path.Combine(tempDir.FullName, "missing.png"));
            Require(!missingResult.IsValid && !string.IsNullOrWhiteSpace(missingResult.Error), "Missing file should return a clear error.");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static async Task CheckAttachmentStorageAndMigrationAsync()
    {
        var directory = Directory.CreateTempSubdirectory("kittex-v3-migration-");
        var dbPath = Path.Combine(directory.FullName, "conversations.db");
        try
        {
            using (var v2 = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                v2.Open();
                using var command = v2.CreateCommand();
                command.CommandText = """
                    CREATE TABLE threads (
                        id TEXT PRIMARY KEY NOT NULL, title TEXT NOT NULL, draft TEXT NOT NULL DEFAULT '',
                        auto_title INTEGER NOT NULL DEFAULT 1, touched_utc INTEGER NOT NULL
                    );
                    CREATE TABLE turns (
                        sequence INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE,
                        thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                        role TEXT NOT NULL, text TEXT NOT NULL, connection_id TEXT NOT NULL,
                        model TEXT NOT NULL, status TEXT NOT NULL,
                        provider TEXT NOT NULL DEFAULT 'unknown', connection_name TEXT NOT NULL DEFAULT '',
                        credential_revision INTEGER NOT NULL DEFAULT 0,
                        input_tokens INTEGER, output_tokens INTEGER
                    );
                    CREATE TABLE connections (
                        id TEXT PRIMARY KEY NOT NULL, display_name TEXT NOT NULL, model TEXT NOT NULL,
                        provider TEXT NOT NULL, credential_revision INTEGER NOT NULL DEFAULT 0, workspace_id TEXT
                    );
                    CREATE TABLE local_migrations (name TEXT PRIMARY KEY NOT NULL);
                    INSERT INTO connections VALUES ('oa', 'Personal', 'gpt-4o', 'openai', 0, NULL);
                    INSERT INTO threads VALUES ('t1', 'Existing v2 chat', 'Saved v2 draft', 0, 10);
                    INSERT INTO turns VALUES (1, 'u1', 't1', 'user', 'Hi', 'oa', 'gpt-4o', 'complete', 'openai', 'Personal', 0, NULL, NULL);
                    PRAGMA user_version = 2;
                    """;
                command.ExecuteNonQuery();
            }

            var png = ChatAttachmentValidator.Validate("sketch.png", ValidPng).Attachment!;
            var note = ChatAttachmentValidator.Validate("context.txt", "Project notes"u8).Attachment!;
            string attachmentThreadId;
            ChatAttachment stagedPng;
            using (var store = new ChatStore(dbPath))
            {
                Require(store.GetTurns("t1").Single().Text == "Hi", "Schema v2 turns did not survive migration to v3.");
                attachmentThreadId = store.CreateThread().Id;
                stagedPng = store.AddDraftAttachment(attachmentThreadId, png);
                var stagedNote = store.AddDraftAttachment(attachmentThreadId, note);
                store.RemoveDraftAttachment(attachmentThreadId, stagedNote.Id);
            }

            var attachmentsDir = Path.Combine(directory.FullName, "attachments");
            Require(!File.Exists(Path.Combine(attachmentsDir, note.Sha256)) &&
                File.Exists(Path.Combine(attachmentsDir, png.Sha256)),
                "Removing an unreferenced draft attachment should remove its orphaned blob while keeping active blobs.");

            using (var reopened = new ChatStore(dbPath))
            {
                var restoredDraftAttachments = reopened.GetDraftAttachments(attachmentThreadId);
                Require(restoredDraftAttachments.Single() == stagedPng, "Draft attachment metadata did not survive restart.");
                Require((await restoredDraftAttachments[0].ReadBytesAsync()).SequenceEqual(ValidPng),
                    "Draft attachment bytes did not round-trip from disk.");

                using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
                {
                    raw.Open();
                    using var trigger = raw.CreateCommand();
                    trigger.CommandText = """
                        CREATE TRIGGER fail_assistant_insert BEFORE INSERT ON turns WHEN NEW.role = 'assistant'
                        BEGIN
                            SELECT RAISE(ABORT, 'simulated failure');
                        END;
                        """;
                    trigger.ExecuteNonQuery();
                }

                var openAi = new ChatConnection("oa", "Personal", "gpt-4o", "openai");
                try
                {
                    reopened.BeginReply(attachmentThreadId, "", openAi);
                    throw new Exception("Expected simulated write failure.");
                }
                catch (SqliteException error) when (error.Message.Contains("simulated failure", StringComparison.Ordinal))
                {
                    Require(reopened.GetDraftAttachments(attachmentThreadId).Single() == stagedPng,
                        "Failed reply write lost the staged draft attachment.");
                }

                using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
                {
                    raw.Open();
                    using var drop = raw.CreateCommand();
                    drop.CommandText = "DROP TRIGGER fail_assistant_insert;";
                    drop.ExecuteNonQuery();
                }

                var reply = reopened.BeginReply(attachmentThreadId, "", openAi);
                reopened.UpdateReply(reply.Id, "Looks like a sketch.", "complete", new TokenUsage(120, 6));
                Require(reopened.GetDraftAttachments(attachmentThreadId).Count == 0, "Sending did not clear draft attachments.");
                Require(reopened.ListThreads().First(t => t.Id == attachmentThreadId).Title == "sketch.png",
                    "Attachment-only message did not title the thread after the first attachment.");
                Require(reopened.ListThreads("SKETCH.PNG").Single().Id == attachmentThreadId,
                    "Thread search did not match attachment filenames.");
                var savedTurns = reopened.GetTurns(attachmentThreadId);
                Require(savedTurns[0].Attachments.Single() == stagedPng &&
                    (await savedTurns[0].Attachments[0].ReadBytesAsync()).SequenceEqual(ValidPng),
                    "Committed turn did not retain attachment metadata and bytes.");

                reopened.DeleteThread(attachmentThreadId);
                Require(!File.Exists(Path.Combine(attachmentsDir, png.Sha256)),
                    "Deleting a thread did not clean up its unreferenced attachment files.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void CheckModelSwitchingPreview()
    {
        var diagram = ChatAttachment.CreateInline("a1", "diagram.png", "image/png", ChatAttachmentKind.Image, ValidPng);
        var report = ChatAttachment.CreateInline("a2", "report.pdf", "application/pdf", ChatAttachmentKind.Pdf, ValidPdf);
        var notes = ChatAttachment.CreateInline("a3", "notes.txt", "text/plain", ChatAttachmentKind.Text, "Summary"u8.ToArray());

        var visionOpenAi = new ChatConnection("oa-vision", "Personal", "gpt-4o", "openai");
        var textOnlyOpenAi = new ChatConnection("oa-text", "Personal", "o3-mini", "openai");
        var claudeSonnet = new ChatConnection("cl-sonnet", "Work", "claude-sonnet-4-5", "anthropic");
        var claudeHaiku3 = new ChatConnection("cl-haiku", "Work", "claude-3-haiku-20240307", "anthropic");
        var localDemo = new ChatConnection("local-demo", "Local demo", "Scripted", "local");

        ChatTurn[] history =
        [
            new("u1", "user", "Review these", visionOpenAi.Id, visionOpenAi.Model, "complete", "openai", "Personal",
                Attachments: [diagram, report, notes]),
            new("r1", "assistant", "Reviewed.", visionOpenAi.Id, visionOpenAi.Model, "complete", "openai", "Personal")
        ];

        var onSonnet = ChatContextInspector.Evaluate(claudeSonnet, history, "Follow up", []);
        Require(!onSonnet.HasBlockingIssues && !onSonnet.HasOmittedHistory,
            "Claude Sonnet 4.5 should accept earlier PNG, PDF and text attachments.");

        var onTextOnly = ChatContextInspector.Evaluate(textOnlyOpenAi, history, "Follow up", []);
        Require(!onTextOnly.HasBlockingIssues && onTextOnly.OmittedHistoryAttachments.Count == 2 &&
            onTextOnly.BuildPreviewMessage().Contains("diagram.png", StringComparison.Ordinal) &&
            onTextOnly.BuildPreviewMessage().Contains("report.pdf", StringComparison.Ordinal),
            "Switching to o3-mini should preview that earlier image and PDF attachments will be omitted.");

        var preparedForTextOnly = ChatContextInspector.PrepareHistory(textOnlyOpenAi, history);
        Require(preparedForTextOnly[0].Attachments.SequenceEqual([notes]) &&
            preparedForTextOnly[0].Text.Contains("[Omitted earlier attachment: diagram.png (image/png), report.pdf (application/pdf)]", StringComparison.Ordinal),
            "PrepareHistory should preserve compatible text attachments and note omitted binary attachments.");

        var stagedImageOnTextModel = ChatContextInspector.Evaluate(textOnlyOpenAi, history, "See new image", [diagram]);
        Require(stagedImageOnTextModel.HasBlockingIssues &&
            stagedImageOnTextModel.BlockingIssues.Any(issue => issue.Contains("o3-mini", StringComparison.Ordinal)),
            "Staged image on a text-only model should block sending with an explanation.");

        var onHaiku3 = ChatContextInspector.Evaluate(claudeHaiku3, history, "Follow up", []);
        Require(onHaiku3.OmittedHistoryAttachments.Single().Attachment == report,
            "Switching to Claude 3 Haiku should accept images and preview that the PDF will be omitted.");

        var onLocal = ChatContextInspector.Evaluate(localDemo, history, "Offline check", []);
        Require(onLocal.OmittedHistoryAttachments.Count == 2,
            "Switching to Local demo should preview omission of image and PDF attachments while keeping text attachments.");

        var fourMiBImage = new ChatAttachment("big-img", "scan.png", "image/png", ChatAttachmentKind.Image, 4_200_000, "00");
        Require(!ChatContextInspector.Evaluate(visionOpenAi, [], "Analyze", [fourMiBImage]).HasBlockingIssues &&
            ChatContextInspector.Evaluate(claudeSonnet, [], "Analyze", [fourMiBImage]).HasBlockingIssues,
            "Switching from OpenAI to Anthropic with a >3.75 MiB raw image should flag Anthropic's 5 MiB base64 limit.");

        var nonChat = new ChatConnection("oa-embed", "Personal", "whisper-1", "openai");
        Require(ChatContextInspector.Evaluate(nonChat, [], "Hello", []).HasBlockingIssues,
            "Selecting a non-chat model should preview that chat messages cannot be sent.");

        var smallContext = new ChatConnection("oa-gpt4", "Personal", "gpt-4", "openai");
        var largePrompt = new string('a', 40_000);
        var oversizedEval = ChatContextInspector.Evaluate(smallContext, [], largePrompt, []);
        Require(oversizedEval.HasBlockingIssues &&
            oversizedEval.BuildPreviewMessage().Contains("local estimate", StringComparison.Ordinal),
            "Switching to a smaller-context model should preview estimated token overflow and label it as a local estimate.");
    }

    private static async Task CheckStreamEdgeCasesAsync()
    {
        var openAiConn = new ChatConnection("oa", "OpenAI", "gpt-4o", "openai");
        var claudeConn = new ChatConnection("cl", "Claude", "claude-sonnet-4-5", "anthropic");
        ChatTurn[] prompt = [new("1", "user", SecretPrompt, "oa", "gpt-4o", "complete")];

        // 1-byte fragmented UTF-8 and multi-line SSE across both providers.
        const string openAiFragmented = "\ufeff: comment\r\n\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\r\n" +
            "data: \"delta\":\"Café ☕ \"}\r\n\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"🌸\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":9,\"output_tokens\":4}}}\n\n";
        using (var http = new HttpClient(new FixtureHandler((_, _) =>
            Task.FromResult(StreamResponse(new OneByteStream(openAiFragmented))))))
        {
            var received = new List<StreamEvent>();
            await foreach (var item in new OpenAiChatProvider(http, () => OpenAiKey).StreamAsync(openAiConn, prompt, CancellationToken.None))
                received.Add(item);
            Require(string.Concat(received.Select(e => e.Delta)) == "Café ☕ 🌸" &&
                received[^1].Usage == new TokenUsage(9, 4),
                "OpenAI failed 1-byte fragmented UTF-8 SSE reconstruction.");
        }

        const string claudeFragmented = "\ufeff: keepalive\r\n\r\n" +
            "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":11}}}\r\n\r\n" +
            "data: {\"type\":\"content_block_delta\",\n" +
            "data: \"delta\":{\"type\":\"text_delta\",\"text\":\"Café ☕ 🌸\"}}\n\n" +
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":5}}\n\n" +
            "data: {\"type\":\"message_stop\"}\n\n";
        using (var http = new HttpClient(new FixtureHandler((_, _) =>
            Task.FromResult(StreamResponse(new OneByteStream(claudeFragmented))))))
        {
            var received = new List<StreamEvent>();
            await foreach (var item in new AnthropicChatProvider(http, () => AnthropicKey).StreamAsync(claudeConn, prompt, CancellationToken.None))
                received.Add(item);
            Require(string.Concat(received.Select(e => e.Delta)) == "Café ☕ 🌸" &&
                received[^1].Usage == new TokenUsage(11, 5),
                "Anthropic failed 1-byte fragmented UTF-8 SSE reconstruction.");
        }

        // OpenAI completed output fallback when a model emits final output_text without delta events.
        const string openAiCompletedFallback =
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Final answer\"}]}],\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}}\n\n";
        using (var http = new HttpClient(new FixtureHandler((_, _) =>
            Task.FromResult(StreamResponse(new OneByteStream(openAiCompletedFallback))))))
        {
            var received = new List<StreamEvent>();
            await foreach (var item in new OpenAiChatProvider(http, () => OpenAiKey).StreamAsync(openAiConn, prompt, CancellationToken.None))
                received.Add(item);
            Require(received.SequenceEqual([new("Final answer"), new("", new(5, 2))]),
                "OpenAI should emit completed message output when no streaming text deltas were sent.");
        }

        // Streamed tool arguments & mid-stream credential failures on OpenAI.
        foreach (var (events, expectedCategory) in new[]
        {
            ("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Checking… \"}\n\n" +
             "data: {\"type\":\"response.output_item.added\",\"item\":{\"type\":\"function_call\",\"name\":\"read_file\"}}\n\n" +
             $"data: {{\"type\":\"response.function_call_arguments.delta\",\"delta\":\"{{\\\"q\\\":\\\"{SecretPrompt}\\\"}}\"}}\n\n",
             OpenAiChatError.UnsupportedContent),

            ("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Checking… \"}\n\n" +
             $"data: {{\"type\":\"response.function_call_arguments.delta\",\"delta\":\"{{\\\"key\\\":\\\"{OpenAiKey}\\\"}}\"}}\n\n",
             OpenAiChatError.UnsupportedContent),

            ("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Checking… \"}\n\n" +
             $"data: {{\"type\":\"error\",\"error\":{{\"type\":\"authentication_error\",\"code\":\"invalid_api_key\",\"message\":\"Revoked {OpenAiKey} {SecretPrompt}\"}}}}\n\n",
             OpenAiChatError.Unauthorized)
        })
        {
            using var http = new HttpClient(new FixtureHandler((_, _) =>
                Task.FromResult(StreamResponse(new OneByteStream(events)))));
            var partial = new StringBuilder();
            try
            {
                await foreach (var item in new OpenAiChatProvider(http, () => OpenAiKey).StreamAsync(openAiConn, prompt, CancellationToken.None))
                    partial.Append(item.Delta);
                throw new Exception($"Expected OpenAI stream failure {expectedCategory}.");
            }
            catch (OpenAiChatException error)
            {
                Require(error.Category == expectedCategory && partial.ToString() == "Checking… ",
                    $"OpenAI stream case {expectedCategory} did not preserve partial output.");
                RequireRedacted(error);
            }
        }

        // Streamed tool arguments (input_json_delta) & mid-stream credential failure on Anthropic.
        foreach (var (events, expectedKind) in new[]
        {
            ("data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Checking… \"}}\n\n" +
             $"data: {{\"type\":\"content_block_delta\",\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":\"{{\\\"secret\\\":\\\"{SecretPrompt}\\\"}}\"}}}}\n\n",
             ProviderErrorKind.UnsupportedContent),

            ("data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Checking… \"}}\n\n" +
             $"data: {{\"type\":\"error\",\"error\":{{\"type\":\"authentication_error\",\"message\":\"Key {AnthropicKey} revoked for {SecretPrompt}\"}}}}\n\n",
             ProviderErrorKind.InvalidKey)
        })
        {
            using var http = new HttpClient(new FixtureHandler((_, _) =>
                Task.FromResult(StreamResponse(new OneByteStream(events)))));
            var partial = new StringBuilder();
            try
            {
                await foreach (var item in new AnthropicChatProvider(http, () => AnthropicKey).StreamAsync(claudeConn, prompt, CancellationToken.None))
                    partial.Append(item.Delta);
                throw new Exception($"Expected Anthropic stream failure {expectedKind}.");
            }
            catch (ProviderServiceException error)
            {
                Require(error.Kind == expectedKind && partial.ToString() == "Checking… ",
                    $"Anthropic stream case {expectedKind} did not preserve partial output.");
                RequireRedacted(error);
            }
        }

        // Retry-After header and Anthropic workspace 403 error mapping.
        using (var rateLimited = new HttpClient(new FixtureHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"type":"rate_limit_error"}}""", Encoding.UTF8, "application/json")
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
            return Task.FromResult(response);
        })))
        {
            try
            {
                await foreach (var _ in new AnthropicChatProvider(rateLimited, () => AnthropicKey).StreamAsync(claudeConn, prompt, CancellationToken.None)) { }
                throw new Exception("Expected Anthropic rate limit.");
            }
            catch (ProviderServiceException error)
            {
                Require(error.Kind == ProviderErrorKind.RateLimited && error.Message.Contains("12s", StringComparison.Ordinal),
                    "Retry-After header was not surfaced on rate limit.");
            }
        }

        using (var workspace403 = new HttpClient(new FixtureHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(
                $"{{\"error\":{{\"type\":\"permission_error\",\"message\":\"This API key is not scoped to a workspace ({AnthropicKey})\"}}}}",
                Encoding.UTF8, "application/json")
        }))))
        {
            try
            {
                await foreach (var _ in new AnthropicChatProvider(workspace403, () => AnthropicKey).StreamAsync(claudeConn, prompt, CancellationToken.None)) { }
                throw new Exception("Expected Anthropic workspace error.");
            }
            catch (ProviderServiceException error)
            {
                Require(error.Kind == ProviderErrorKind.AccessDenied && error.Message.Contains("workspace ID", StringComparison.Ordinal),
                    "Anthropic 403 workspace scoping error was not surfaced.");
                RequireRedacted(error);
            }
        }
    }

    private static async Task CheckOversizedContextAndUnsupportedImagesAsync()
    {
        var openAiProfile = new ChatConnection("oa-profile", "Personal OpenAI", "gpt-4o", "openai");
        var anthropicProfile = new ChatConnection("cl-profile", "Work Anthropic", "claude-sonnet-4-5", "anthropic", WorkspaceId: "ws-1");

        var png = ChatAttachment.CreateInline("img-1", "chart.png", "image/png", ChatAttachmentKind.Image, ValidPng);
        var pdf = ChatAttachment.CreateInline("pdf-1", "brief.pdf", "application/pdf", ChatAttachmentKind.Pdf, ValidPdf);
        var txt = ChatAttachment.CreateInline("txt-1", "notes.txt", "text/plain", ChatAttachmentKind.Text, "Key facts"u8.ToArray());
        ChatTurn[] multimodalHistory =
        [
            new("u1", "user", "Summarize all three", openAiProfile.Id, openAiProfile.Model, "complete",
                Attachments: [png, pdf, txt])
        ];

        // Verify valid multimodal wire formats for OpenAI and Anthropic.
        using (var openAiHttp = new HttpClient(new FixtureHandler(async (request, ct) =>
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var content = doc.RootElement.GetProperty("input")[0].GetProperty("content");
            Require(content.GetArrayLength() == 4 &&
                content[0].GetProperty("type").GetString() == "input_image" &&
                content[0].GetProperty("image_url").GetString()!.StartsWith("data:image/png;base64,", StringComparison.Ordinal) &&
                content[1].GetProperty("type").GetString() == "input_file" &&
                content[1].GetProperty("filename").GetString() == "brief.pdf" &&
                content[2].GetProperty("type").GetString() == "input_text" &&
                content[3].GetProperty("text").GetString() == "Summarize all three",
                "OpenAI multimodal content blocks did not match the Responses API contract.");
            return StreamResponse(new OneByteStream(
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Done\"}\n\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n"));
        })))
        {
            var deltas = new StringBuilder();
            await foreach (var item in new OpenAiChatProvider(openAiHttp, () => OpenAiKey).StreamAsync(openAiProfile, multimodalHistory, CancellationToken.None))
                deltas.Append(item.Delta);
            Require(deltas.ToString() == "Done", "OpenAI multimodal request did not stream reply.");
        }

        using (var anthropicHttp = new HttpClient(new FixtureHandler(async (request, ct) =>
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
            Require(content.GetArrayLength() == 4 &&
                content[0].GetProperty("type").GetString() == "image" &&
                content[0].GetProperty("source").GetProperty("media_type").GetString() == "image/png" &&
                !content[0].GetProperty("source").GetProperty("data").GetString()!.StartsWith("data:", StringComparison.Ordinal) &&
                content[1].GetProperty("type").GetString() == "document" &&
                content[1].GetProperty("source").GetProperty("media_type").GetString() == "application/pdf" &&
                content[2].GetProperty("type").GetString() == "document" &&
                content[2].GetProperty("source").GetProperty("type").GetString() == "text" &&
                content[3].GetProperty("text").GetString() == "Summarize all three",
                "Anthropic multimodal content blocks did not match the Messages API contract.");
            return StreamResponse(new OneByteStream(
                "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Done\"}}\n\n" +
                "data: {\"type\":\"message_stop\"}\n\n"));
        })))
        {
            var deltas = new StringBuilder();
            await foreach (var item in new AnthropicChatProvider(anthropicHttp, () => AnthropicKey).StreamAsync(anthropicProfile, multimodalHistory, CancellationToken.None))
                deltas.Append(item.Delta);
            Require(deltas.ToString() == "Done", "Anthropic multimodal request did not stream reply.");
        }

        // Local pre-flight oversized context check on BOTH provider profiles (zero network calls).
        var neverCalled = new HttpClient(new FixtureHandler((_, _) => throw new Exception("Oversized local context should fail before network I/O.")));
        var hugeTurn = new ChatTurn("huge", "user", new string('x', 850_000), "id", "model", "complete");
        await RequireOpenAiErrorAsync(new OpenAiChatProvider(neverCalled, () => OpenAiKey), openAiProfile, [hugeTurn], OpenAiChatError.ContextTooLarge);
        await RequireAnthropicErrorAsync(new AnthropicChatProvider(neverCalled, () => AnthropicKey), anthropicProfile, [hugeTurn], ProviderErrorKind.ContextTooLarge);

        // Local pre-flight unsupported image checks on BOTH provider profiles (SVG, corrupt PNG, text-only model).
        var svgImage = ChatAttachment.CreateInline("svg", "bad.svg", "image/svg+xml", ChatAttachmentKind.Image, "<svg/>"u8.ToArray());
        var corruptPng = ChatAttachment.CreateInline("bad-png", "bad.png", "image/png", ChatAttachmentKind.Image, [1, 2, 3]);
        foreach (var badAttachment in new[] { svgImage, corruptPng })
        {
            var badTurn = new ChatTurn("u-bad", "user", SecretPrompt, "id", "model", "complete", Attachments: [badAttachment]);
            await RequireOpenAiErrorAsync(new OpenAiChatProvider(neverCalled, () => OpenAiKey), openAiProfile, [badTurn], OpenAiChatError.UnsupportedContent);
            await RequireAnthropicErrorAsync(new AnthropicChatProvider(neverCalled, () => AnthropicKey), anthropicProfile, [badTurn], ProviderErrorKind.UnsupportedContent);
        }

        var validImageTurn = new ChatTurn("u-img", "user", SecretPrompt, "id", "model", "complete", Attachments: [png]);
        await RequireOpenAiErrorAsync(new OpenAiChatProvider(neverCalled, () => OpenAiKey),
            openAiProfile with { Model = "o3-mini" }, [validImageTurn], OpenAiChatError.UnsupportedContent);
        await RequireAnthropicErrorAsync(new AnthropicChatProvider(neverCalled, () => AnthropicKey),
            anthropicProfile with { Model = "claude-2.1" }, [validImageTurn], ProviderErrorKind.UnsupportedContent);

        // Server-side oversized context & unsupported image HTTP responses on BOTH provider profiles.
        ChatTurn[] normalTurn = [new("u-ok", "user", SecretPrompt, "id", "model", "complete")];
        foreach (var (status, json, expectedOpenAi, expectedAnthropic) in new[]
        {
            (HttpStatusCode.BadRequest,
             $"{{\"error\":{{\"type\":\"invalid_request_error\",\"code\":\"context_length_exceeded\",\"message\":\"prompt is too long: {SecretPrompt} {OpenAiKey} {AnthropicKey}\"}}}}",
             OpenAiChatError.ContextTooLarge, ProviderErrorKind.ContextTooLarge),

            (HttpStatusCode.RequestEntityTooLarge,
             $"{{\"error\":{{\"type\":\"request_too_large\",\"message\":\"Request exceeds maximum size {SecretPrompt}\"}}}}",
             OpenAiChatError.ContextTooLarge, ProviderErrorKind.ContextTooLarge),

            (HttpStatusCode.BadRequest,
             $"{{\"error\":{{\"type\":\"invalid_request_error\",\"code\":\"invalid_image_format\",\"message\":\"Could not process image for {SecretPrompt} {OpenAiKey} {AnthropicKey}\"}}}}",
             OpenAiChatError.UnsupportedContent, ProviderErrorKind.UnsupportedContent)
        })
        {
            using var http = new HttpClient(new FixtureHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            })));
            await RequireOpenAiErrorAsync(new OpenAiChatProvider(http, () => OpenAiKey), openAiProfile, normalTurn, expectedOpenAi);
            await RequireAnthropicErrorAsync(new AnthropicChatProvider(http, () => AnthropicKey), anthropicProfile, normalTurn, expectedAnthropic);
        }
    }

    private static async Task CheckMultiProviderRoundTripAsync()
    {
        var directory = Directory.CreateTempSubdirectory("kittex-multiprovider-roundtrip-");
        var dbPath = Path.Combine(directory.FullName, "conversations.db");
        try
        {
            var openAi = new ChatConnection("acc-openai", "Personal OpenAI", "gpt-4o", "openai");
            var claude = new ChatConnection("acc-claude", "Work Claude", "claude-sonnet-4-5", "anthropic", WorkspaceId: "ws-prod");
            var png = ChatAttachmentValidator.Validate("architecture.png", ValidPng).Attachment!;

            using var router = new HttpClient(new FixtureHandler((request, _) =>
            {
                if (request.RequestUri!.Host == "api.openai.com")
                {
                    return Task.FromResult(StreamResponse(new OneByteStream(
                        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"OpenAI reply\"}\n\n" +
                        "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":22,\"output_tokens\":3}}}\n\n")));
                }

                return Task.FromResult(StreamResponse(new OneByteStream(
                    "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":35}}}\n\n" +
                    "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Claude reply\"}}\n\n" +
                    "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":4}}\n\n" +
                    "data: {\"type\":\"message_stop\"}\n\n")));
            }));

            string threadId;
            using (var store = new ChatStore(dbPath))
            {
                openAi = store.SaveConnection(openAi);
                claude = store.SaveConnection(claude);
                threadId = store.CreateThread().Id;
                store.AddDraftAttachment(threadId, png);

                await RunTurnAsync(store, threadId, "First turn with diagram", openAi, new OpenAiChatProvider(router, () => OpenAiKey));
                await RunTurnAsync(store, threadId, "Second turn on Claude", claude, new AnthropicChatProvider(router, () => AnthropicKey));
            }

            // Reopen offline (no HTTP calls needed to inspect full saved conversation, usage, and attachments).
            using (var offlineStore = new ChatStore(dbPath))
            {
                var turns = offlineStore.GetTurns(threadId);
                Require(turns.Count == 4, "Saved multi-provider thread should contain four turns.");
                Require(turns[0].Provider == "openai" && turns[0].Attachments.Single().FileName == "architecture.png" &&
                    turns[1].Provider == "openai" && turns[1].ConnectionName == "Personal OpenAI" &&
                    turns[1].Model == "gpt-4o" && turns[1].Text == "OpenAI reply" && turns[1].Usage == new TokenUsage(22, 3),
                    "OpenAI turn attribution, attachment or usage changed after offline reopen.");
                Require(turns[2].Provider == "anthropic" && turns[3].Provider == "anthropic" &&
                    turns[3].ConnectionName == "Work Claude" && turns[3].Model == "claude-sonnet-4-5" &&
                    turns[3].Text == "Claude reply" && turns[3].Usage == new TokenUsage(35, 4),
                    "Anthropic turn attribution or usage changed after offline reopen.");

                // Continue on either account and verify earlier attribution stays untouched.
                await RunTurnAsync(offlineStore, threadId, "Continue on OpenAI", openAi, new OpenAiChatProvider(router, () => OpenAiKey));
                await RunTurnAsync(offlineStore, threadId, "Continue on Claude", claude, new AnthropicChatProvider(router, () => AnthropicKey));

                var continued = offlineStore.GetTurns(threadId);
                Require(continued.Count == 8 &&
                    continued[1].Model == "gpt-4o" && continued[3].Model == "claude-sonnet-4-5" &&
                    continued[5].Provider == "openai" && continued[7].Provider == "anthropic",
                    "Continuing on either account did not preserve historical and new per-turn attribution.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task RunTurnAsync(ChatStore store, string threadId, string message, ChatConnection connection, IChatProvider provider)
    {
        var reply = store.BeginReply(threadId, message, connection);
        var prompt = ChatContextInspector.PrepareHistory(connection, store.GetPromptHistory(threadId));
        var text = new StringBuilder();
        TokenUsage? usage = null;
        await foreach (var item in provider.StreamAsync(connection, prompt, CancellationToken.None))
        {
            text.Append(item.Delta);
            if (item.Usage is { } reported)
                usage = new TokenUsage(reported.InputTokens ?? usage?.InputTokens, reported.OutputTokens ?? usage?.OutputTokens);
        }

        store.UpdateReply(reply.Id, text.ToString(), "complete", usage);
    }

    private static async Task RequireOpenAiErrorAsync(
        OpenAiChatProvider provider,
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        OpenAiChatError expected)
    {
        try
        {
            await foreach (var _ in provider.StreamAsync(connection, history, CancellationToken.None)) { }
            throw new Exception($"Expected OpenAI error {expected}.");
        }
        catch (OpenAiChatException error)
        {
            Require(error.Category == expected, $"Expected OpenAI error {expected}, received {error.Category}.");
            RequireRedacted(error);
        }
    }

    private static async Task RequireAnthropicErrorAsync(
        AnthropicChatProvider provider,
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        ProviderErrorKind expected)
    {
        try
        {
            await foreach (var _ in provider.StreamAsync(connection, history, CancellationToken.None)) { }
            throw new Exception($"Expected Anthropic error {expected}.");
        }
        catch (ProviderServiceException error)
        {
            Require(error.Kind == expected, $"Expected Anthropic error {expected}, received {error.Kind}.");
            RequireRedacted(error);
        }
    }

    private static void RequireRedacted(Exception error)
    {
        var text = error.ToString();
        Require(!text.Contains(OpenAiKey, StringComparison.Ordinal) &&
            !text.Contains(AnthropicKey, StringComparison.Ordinal) &&
            !text.Contains(SecretPrompt, StringComparison.Ordinal),
            "Provider exception exposed a credential or prompt.");
    }

    private static void Require(bool condition, string message) => OpenAiChecks.Require(condition, message);

    private sealed class OneByteStream(string payload) : MemoryStream(Encoding.UTF8.GetBytes(payload))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }
}
