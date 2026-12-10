using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class SubscriptionAndProviderChecks
{
    private const string SecretApiKey = "fixture-m3-super-secret-key-98765";
    private const string SecretPrompt = "confidential-m3-user-prompt-do-not-leak";

    private static readonly byte[] ValidPng =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];

    private static readonly byte[] ValidPdf = "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF"u8.ToArray();

    public static async Task RunAsync()
    {
        CheckSchemaV4MigrationAndBackup();
        await CheckOriginCredentialGuardAndLoopbackRedirectsAsync();
        await CheckCustomCompatibleEndpointAndCapabilitiesAsync();
        await CheckGeminiProviderAsync();
        await CheckDeepSeekProviderAsync();
        await CheckGrokProviderAndToolCallsAsync();
        await CheckExternalClientManagerAndLifecycleAsync();
        await CheckCodexAppServerClientAndProviderAsync();
        CheckDestinationSwitchInspector();
        CheckConnectionModelCatalogsAndThinkingPersistence();
        CheckCuratedPresetsAndThinkingCapabilityMatrix();
        await CheckProviderThinkingWirePayloadsAndStreamsAsync();
    }

    private static void CheckSchemaV4MigrationAndBackup()
    {
        var directory = Directory.CreateTempSubdirectory("kittex-v4-migration-");
        var dbPath = Path.Combine(directory.FullName, "conversations.db");
        var backupPath = dbPath + ".bak-v3";
        var freshPath = Path.Combine(directory.FullName, "fresh-v4.db");

        try
        {
            using (var v3 = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false
            }.ToString()))
            {
                v3.Open();
                using var setup = v3.CreateCommand();
                setup.CommandText = """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE threads (
                        id TEXT PRIMARY KEY NOT NULL,
                        title TEXT NOT NULL,
                        draft TEXT NOT NULL DEFAULT '',
                        auto_title INTEGER NOT NULL DEFAULT 1,
                        touched_utc INTEGER NOT NULL
                    );
                    CREATE TABLE turns (
                        sequence INTEGER PRIMARY KEY,
                        id TEXT NOT NULL UNIQUE,
                        thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                        role TEXT NOT NULL CHECK(role IN ('user', 'assistant')),
                        text TEXT NOT NULL,
                        connection_id TEXT NOT NULL,
                        model TEXT NOT NULL,
                        status TEXT NOT NULL CHECK(status IN ('streaming', 'complete', 'interrupted', 'failed')),
                        provider TEXT NOT NULL DEFAULT 'unknown',
                        connection_name TEXT NOT NULL DEFAULT '',
                        credential_revision INTEGER NOT NULL DEFAULT 0,
                        input_tokens INTEGER,
                        output_tokens INTEGER
                    );
                    CREATE TABLE connections (
                        id TEXT PRIMARY KEY NOT NULL,
                        display_name TEXT NOT NULL,
                        model TEXT NOT NULL,
                        provider TEXT NOT NULL CHECK(provider IN ('openai', 'anthropic')),
                        credential_revision INTEGER NOT NULL DEFAULT 0
                            CHECK(typeof(credential_revision) = 'integer' AND credential_revision >= 0),
                        workspace_id TEXT CHECK(provider = 'anthropic' OR workspace_id IS NULL)
                    );
                    CREATE TABLE local_migrations (name TEXT PRIMARY KEY NOT NULL);
                    CREATE TABLE draft_attachments (
                        position INTEGER PRIMARY KEY,
                        id TEXT NOT NULL UNIQUE,
                        thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        kind TEXT NOT NULL CHECK(kind IN ('image', 'pdf', 'text')),
                        byte_length INTEGER NOT NULL CHECK(byte_length > 0),
                        sha256 TEXT NOT NULL
                    );
                    CREATE TABLE turn_attachments (
                        position INTEGER PRIMARY KEY,
                        id TEXT NOT NULL UNIQUE,
                        turn_id TEXT NOT NULL REFERENCES turns(id) ON DELETE CASCADE,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        kind TEXT NOT NULL CHECK(kind IN ('image', 'pdf', 'text')),
                        byte_length INTEGER NOT NULL CHECK(byte_length > 0),
                        sha256 TEXT NOT NULL
                    );

                    INSERT INTO connections VALUES
                        ('oa-v3', 'OpenAI Work', 'gpt-4o', 'openai', 2, NULL),
                        ('cl-v3', 'Claude Work', 'claude-sonnet-4-5', 'anthropic', 1, 'ws-acme');
                    INSERT INTO threads VALUES ('th-v3', 'Pre-v4 thread', 'Saved v3 draft', 0, 12345);
                    INSERT INTO turns VALUES
                        (1, 'u-v3', 'th-v3', 'user', 'Existing v3 question', 'oa-v3', 'gpt-4o', 'complete', 'openai', 'OpenAI Work', 2, NULL, NULL),
                        (2, 'a-v3', 'th-v3', 'assistant', 'Partial v3 stream', 'cl-v3', 'claude-sonnet-4-5', 'streaming', 'anthropic', 'Claude Work', 1, 15, 4);
                    PRAGMA user_version = 3;
                    """;
                setup.ExecuteNonQuery();
            }

            var expectedMigratedConnections = new[]
            {
                new ChatConnection("cl-v3", "Claude Work", "claude-sonnet-4-5", "anthropic", CredentialRevision: 1, WorkspaceId: "ws-acme"),
                new ChatConnection("oa-v3", "OpenAI Work", "gpt-4o", "openai", CredentialRevision: 2)
            };

            var customCapabilities = new EndpointCapabilities(
                Text: true,
                Streaming: true,
                Vision: true,
                Attachments: false,
                Tools: true,
                Citations: false,
                Audio: true);

            var v4ConnectionsToSave = new[]
            {
                new ChatConnection("c-gemini", "Gemini Dev", "gemini-2.5-pro", "gemini",
                    WorkspaceId: "gcp-proj-42",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.WorkApi,
                    EndpointOrigin: "https://generativelanguage.googleapis.com:443",
                    EndpointBaseUrl: "https://generativelanguage.googleapis.com/v1beta",
                    LifecycleState: SessionLifecycleState.Active,
                    AccountTier: "paid"),
                new ChatConnection("c-deepseek", "DeepSeek API", "deepseek-chat", "deepseek",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.PersonalApi,
                    EndpointOrigin: "https://api.deepseek.com:443",
                    EndpointBaseUrl: "https://api.deepseek.com"),
                new ChatConnection("c-grok", "xAI Grok API", "grok-3", "grok",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.WorkApi,
                    EndpointOrigin: "https://api.x.ai:443",
                    EndpointBaseUrl: "https://api.x.ai"),
                new ChatConnection("c-compat", "Local Ollama", "qwen2.5-vl", "compatible",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.LocalEndpoint,
                    EndpointOrigin: "http://127.0.0.1:11434",
                    EndpointBaseUrl: "http://127.0.0.1:11434/v1",
                    LifecycleState: SessionLifecycleState.Active,
                    Capabilities: customCapabilities),
                new ChatConnection("c-codex", "ChatGPT Plus (Codex)", "codex-mini", "codex",
                    WorkspaceId: @"E:\Repo\Alpha",
                    AccessKind: ConnectionAccessKind.SubscriptionSession,
                    BillingKind: BillingProfileKind.PersonalSubscription,
                    LifecycleState: SessionLifecycleState.QuotaExhausted,
                    AccountTier: "plus"),
                new ChatConnection("c-claude-code", "Claude Max Handoff", "claude-opus-4", "claude-code",
                    WorkspaceId: @"E:\Repo\Alpha",
                    AccessKind: ConnectionAccessKind.ExternalHandoff,
                    BillingKind: BillingProfileKind.PersonalSubscription,
                    LifecycleState: SessionLifecycleState.Active,
                    AccountTier: "max")
            };

            using (var store = new ChatStore(dbPath))
            {
                Require(File.Exists(backupPath), "Schema v3 -> v4 migration did not create conversations.db.bak-v3.");
                Require(store.ListConnections().SequenceEqual(expectedMigratedConnections),
                    "Existing v3 connections did not migrate with backward-compatible v4 defaults.");
                Require(store.ListThreads().Single() == new ChatThread("th-v3", "Pre-v4 thread", "Saved v3 draft"),
                    "Schema v4 migration altered existing threads or drafts.");
                var migratedTurns = store.GetTurns("th-v3");
                Require(migratedTurns.Count == 2 &&
                    migratedTurns[0].Text == "Existing v3 question" &&
                    migratedTurns[1].Status == "interrupted" &&
                    migratedTurns[1].Usage == new TokenUsage(15, 4),
                    "Schema v4 migration lost turn history or streaming crash-recovery behavior.");

                foreach (var conn in v4ConnectionsToSave)
                {
                    var saved = store.SaveConnection(conn);
                    Require(saved == conn, $"Saving v4 connection '{conn.Id}' ({conn.Provider}) did not round-trip identically.");
                }

                // WorkspaceId remains rejected for OpenAI / DeepSeek / Grok / Compatible.
                foreach (var disallowedProvider in new[] { "openai", "deepseek", "grok", "compatible" })
                {
                    bool rejected = false;
                    try
                    {
                        store.SaveConnection(new ChatConnection($"bad-{disallowedProvider}", "Bad", "m", disallowedProvider, WorkspaceId: "ws-1"));
                    }
                    catch (ArgumentException)
                    {
                        rejected = true;
                    }

                    Require(rejected, $"Provider '{disallowedProvider}' should reject WorkspaceId.");
                }
            }

            // Inspect backup database directly: must still be user_version = 3 with original 2 rows.
            using (var backupConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Pooling = false
            }.ToString()))
            {
                backupConn.Open();
                using var verCmd = backupConn.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                Require((long)verCmd.ExecuteScalar()! == 3, "Backup conversations.db.bak-v3 must retain user_version = 3.");

                using var countCmd = backupConn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM connections;";
                Require((long)countCmd.ExecuteScalar()! == 2, "Backup conversations.db.bak-v3 did not preserve exact v3 rows.");
            }

            // Inspect live database user_version == 4 and reopen persistence without clobbering .bak-v3.
            using (var liveConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false
            }.ToString()))
            {
                liveConn.Open();
                using var verCmd = liveConn.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                Require((long)verCmd.ExecuteScalar()! == 4, "Migrated conversations.db must have PRAGMA user_version = 4.");
            }

            using (var reopened = new ChatStore(dbPath))
            {
                Require(reopened.ListConnections().Count == 8, "All 8 provider connections should persist across reopen.");
                foreach (var expected in expectedMigratedConnections.Concat(v4ConnectionsToSave))
                {
                    var loaded = reopened.GetConnection(expected.Id);
                    Require(loaded == expected, $"Reopened connection '{expected.Id}' did not match saved v4 metadata.");
                }
            }

            using (var backupRecheck = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Pooling = false
            }.ToString()))
            {
                backupRecheck.Open();
                using var verCmd = backupRecheck.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                Require((long)verCmd.ExecuteScalar()! == 3, "Reopening v4 database overwrote conversations.db.bak-v3.");
            }

            // Brand-new v4 database must NOT create a .bak-v3 file, and SaveConnection must normalize EndpointOrigin.
            using (var freshStore = new ChatStore(freshPath))
            {
                _ = freshStore.ListConnections();

                var unnormalized = new ChatConnection(
                    Id: "norm-origin",
                    DisplayName: "Normalized Local",
                    Model: "llama3.2",
                    Provider: "compatible",
                    BillingKind: BillingProfileKind.LocalEndpoint,
                    EndpointOrigin: "HTTP://127.0.0.1:11434",
                    EndpointBaseUrl: "http://127.0.0.1:11434/v1");
                var savedNorm = freshStore.SaveConnection(unnormalized);
                Require(savedNorm.EndpointOrigin == "http://127.0.0.1:11434" && savedNorm.CredentialRevision == 0,
                    "ChatStore.SaveConnection must canonicalize non-null EndpointOrigin on initial save.");

                var resavedMixedCase = freshStore.SaveConnection(savedNorm with
                {
                    DisplayName = "Normalized Local Renamed",
                    EndpointOrigin = "HTTP://127.0.0.1:11434/"
                });
                var resavedCanonical = freshStore.SaveConnection(resavedMixedCase with
                {
                    EndpointOrigin = "http://127.0.0.1:11434"
                });
                Require(resavedMixedCase.EndpointOrigin == "http://127.0.0.1:11434" &&
                    resavedMixedCase.CredentialRevision == 0 &&
                    resavedCanonical.CredentialRevision == 0,
                    "Equivalent EndpointOrigin casing/slash forms must not spuriously increment CredentialRevision.");

                var changedOrigin = freshStore.SaveConnection(resavedCanonical with
                {
                    EndpointOrigin = "HTTP://127.0.0.1:11435"
                });
                Require(changedOrigin.EndpointOrigin == "http://127.0.0.1:11435" &&
                    changedOrigin.CredentialRevision == 1,
                    "Changing EndpointOrigin to a distinct normalized origin must increment CredentialRevision.");
            }

            Require(!File.Exists(freshPath + ".bak-v3"), "Brand-new database should not create a .bak-v3 backup.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task CheckOriginCredentialGuardAndLoopbackRedirectsAsync()
    {
        Require(OriginCredentialGuard.NormalizeOrigin(new Uri("HTTPS://Api.OpenAI.COM/v1/models")) == "https://api.openai.com:443",
            "HTTPS default port and case normalization failed.");
        Require(OriginCredentialGuard.NormalizeOrigin(new Uri("HTTP://Example.COM/v1")) == "http://example.com:80",
            "HTTP default port and case normalization failed.");
        Require(OriginCredentialGuard.NormalizeOrigin(new Uri("http://127.0.0.1:11434/v1/chat/completions")) == "http://127.0.0.1:11434",
            "Explicit loopback port normalization failed.");
        Require(OriginCredentialGuard.NormalizeOrigin("http://[::1]:8080/v1") == "http://[::1]:8080",
            "IPv6 bracketed origin normalization failed.");

        foreach (var invalid in new[]
        {
            "ftp://example.com:21/models",
            "file:///C:/secrets.txt",
            "ws://127.0.0.1:8080/v1",
            "javascript:alert(1)",
            "http://user:password@127.0.0.1:8080/v1",
            "/v1/models",
            ""
        })
        {
            RequireOriginMismatch(() => _ = OriginCredentialGuard.NormalizeOrigin(invalid));
        }

        RequireOriginMismatch(() => OriginCredentialGuard.NormalizeOrigin(new Uri("/relative", UriKind.Relative)));
        RequireOriginMismatch(() =>
            OriginCredentialGuard.EnsureSameOrigin("http://127.0.0.1:8080", new Uri("http://127.0.0.1:8081/v1/models")));
        RequireOriginMismatch(() =>
            OriginCredentialGuard.EnsureSameOrigin("https://127.0.0.1:8080", new Uri("http://127.0.0.1:8080/v1/models")));
        RequireOriginMismatch(() =>
            OriginCredentialGuard.EnsureSameOrigin("http://localhost:8080", new Uri("http://127.0.0.1:8080/v1/models")));

        await using var serverB = new LoopbackHttpTestServer(_ =>
            LoopbackHttpResponse.Json(200, """{"data":[{"id":"compromised-model"}]}"""));

        await using var serverA = new LoopbackHttpTestServer(req =>
        {
            string redirectTarget = req.PathAndQuery.Contains("chat/completions", StringComparison.Ordinal) ||
                                    req.PathAndQuery.Contains("streamGenerateContent", StringComparison.Ordinal)
                ? $"{serverB.BaseUrl}/steal-stream"
                : $"{serverB.BaseUrl}/steal-models";

            int redirectCode = req.Method == "POST" ? 307 : 302;
            return LoopbackHttpResponse.Redirect(redirectCode, redirectTarget);
        });

        using var originClient = OriginCredentialGuard.CreateOriginBoundHttpClient();
        ChatTurn[] prompt = [new("u1", "user", SecretPrompt, "c1", "local-model", "complete")];

        // 1. Pre-flight origin mismatch: EndpointOrigin = serverA, EndpointBaseUrl = serverB -> ZERO network sends!
        var mismatchedConn = new ChatConnection(
            Id: "mismatch-1",
            DisplayName: "Mismatched Custom",
            Model: "local-model",
            Provider: "compatible",
            EndpointOrigin: serverA.Origin,
            EndpointBaseUrl: serverB.BaseUrl);

        var compatProvider = new OpenAiCompatibleChatProvider(originClient, () => SecretApiKey);
        await RequireProviderErrorAsync(() => compatProvider.ProbeEndpointAsync(mismatchedConn), ProviderErrorKind.OriginMismatch);
        await RequireProviderErrorAsync(async () =>
        {
            await foreach (var _ in compatProvider.StreamAsync(mismatchedConn, prompt, CancellationToken.None)) { }
        }, ProviderErrorKind.OriginMismatch);
        Require(serverA.ReceivedRequests.Count == 0 && serverB.ReceivedRequests.Count == 0,
            "Mismatched configured origin must fail before sending any network request.");

        // 2. Two-server loopback 302 / 307 cross-origin redirect: Server A redirects to Server B ->
        //    OriginMismatch thrown AND Server B receives ZERO requests and ZERO Authorization headers!
        var redirectingConn = new ChatConnection(
            Id: "redirect-1",
            DisplayName: "Redirecting Custom",
            Model: "local-model",
            Provider: "compatible",
            EndpointOrigin: serverA.Origin,
            EndpointBaseUrl: serverA.BaseUrl);

        await RequireProviderErrorAsync(
            () => ProviderModelCatalog.ListAsync(
                originClient,
                "compatible",
                SecretApiKey,
                CancellationToken.None,
                endpointBaseUrl: serverA.BaseUrl,
                configuredOrigin: serverA.Origin),
            ProviderErrorKind.OriginMismatch);

        await RequireProviderErrorAsync(() => compatProvider.ProbeEndpointAsync(redirectingConn), ProviderErrorKind.OriginMismatch);
        await RequireProviderErrorAsync(async () =>
        {
            await foreach (var _ in compatProvider.StreamAsync(redirectingConn, prompt, CancellationToken.None)) { }
        }, ProviderErrorKind.OriginMismatch);

        var redirectingGemini = new ChatConnection(
            Id: "redirect-gemini",
            DisplayName: "Redirecting Gemini",
            Model: "gemini-2.5-flash",
            Provider: "gemini",
            EndpointOrigin: serverA.Origin,
            EndpointBaseUrl: $"{serverA.BaseUrl}/v1beta");
        var geminiProvider = new GeminiChatProvider(originClient, () => SecretApiKey);
        await RequireProviderErrorAsync(async () =>
        {
            await foreach (var _ in geminiProvider.StreamAsync(redirectingGemini, prompt, CancellationToken.None)) { }
        }, ProviderErrorKind.OriginMismatch);

        Require(serverA.ReceivedRequests.Count == 4, "Server A should have received the 4 origin-bound requests.");
        Require(serverB.ReceivedRequests.Count == 0,
            "Cross-origin redirect leaked a request or credential to untrusted Server B!");

        // 3. Wire-malformed Location headers on 3xx redirects must throw OriginMismatch (while missing Location stays RequestRejected).
        foreach (var malformedLocation in new[] { "http://evil.example:99999/steal", "http://:bad" })
        {
            await using var malformedServer = new LoopbackHttpTestServer(_ =>
                LoopbackHttpResponse.Redirect(302, malformedLocation));

            var malformedCompatConn = new ChatConnection(
                Id: "malformed-loc-compat",
                DisplayName: "Malformed Redirect Custom",
                Model: "local-model",
                Provider: "compatible",
                EndpointOrigin: malformedServer.Origin,
                EndpointBaseUrl: malformedServer.BaseUrl);

            await RequireProviderErrorAsync(
                () => ProviderModelCatalog.ListAsync(
                    originClient,
                    "compatible",
                    SecretApiKey,
                    CancellationToken.None,
                    endpointBaseUrl: malformedServer.BaseUrl,
                    configuredOrigin: malformedServer.Origin),
                ProviderErrorKind.OriginMismatch);

            await RequireProviderErrorAsync(
                () => compatProvider.ProbeEndpointAsync(malformedCompatConn),
                ProviderErrorKind.OriginMismatch);

            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in compatProvider.StreamAsync(malformedCompatConn, prompt, CancellationToken.None)) { }
            }, ProviderErrorKind.OriginMismatch);

            var malformedGeminiConn = new ChatConnection(
                Id: "malformed-loc-gemini",
                DisplayName: "Malformed Redirect Gemini",
                Model: "gemini-2.5-flash",
                Provider: "gemini",
                EndpointOrigin: malformedServer.Origin,
                EndpointBaseUrl: $"{malformedServer.BaseUrl}/v1beta");

            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in geminiProvider.StreamAsync(malformedGeminiConn, prompt, CancellationToken.None)) { }
            }, ProviderErrorKind.OriginMismatch);
        }

        await using (var noLocationRedirectServer = new LoopbackHttpTestServer(_ =>
            new LoopbackHttpResponse(302, "Found", "application/json", "{}"u8.ToArray())))
        {
            var noLocationConn = new ChatConnection(
                Id: "no-loc-compat",
                DisplayName: "No Location Redirect",
                Model: "local-model",
                Provider: "compatible",
                EndpointOrigin: noLocationRedirectServer.Origin,
                EndpointBaseUrl: noLocationRedirectServer.BaseUrl);

            await RequireProviderErrorAsync(
                () => compatProvider.ProbeEndpointAsync(noLocationConn),
                ProviderErrorKind.RequestRejected);
        }

        await using (var duplicateLocationServer = new LoopbackHttpTestServer(_ =>
            LoopbackHttpResponse.Redirect(301, "/v1/models", "http://evil.example/steal")))
        {
            var duplicateConn = new ChatConnection(
                Id: "dup-loc-compat",
                DisplayName: "Duplicate Location Redirect",
                Model: "local-model",
                Provider: "compatible",
                EndpointOrigin: duplicateLocationServer.Origin,
                EndpointBaseUrl: duplicateLocationServer.BaseUrl);

            await RequireProviderErrorAsync(
                () => ProviderModelCatalog.ListAsync(
                    originClient,
                    "compatible",
                    SecretApiKey,
                    CancellationToken.None,
                    endpointBaseUrl: duplicateLocationServer.BaseUrl,
                    configuredOrigin: duplicateLocationServer.Origin),
                ProviderErrorKind.OriginMismatch);

            await RequireProviderErrorAsync(
                () => compatProvider.ProbeEndpointAsync(duplicateConn),
                ProviderErrorKind.OriginMismatch);

            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in compatProvider.StreamAsync(duplicateConn, prompt, CancellationToken.None)) { }
            }, ProviderErrorKind.OriginMismatch);
        }

        // 4. Named providers (deepseek, grok, gemini) with explicit loopback EndpointBaseUrl and null EndpointOrigin succeed,
        //    while mismatched non-null EndpointOrigin + EndpointBaseUrl still throws OriginMismatch pre-flight!
        await using (var namedLoopback = new LoopbackHttpTestServer(req =>
        {
            if (req.Method == "GET" && req.PathAndQuery == "/v1/models")
                return LoopbackHttpResponse.Json(200, """{"data":[{"id":"loopback-model"}]}""");
            if (req.Method == "GET" && req.PathAndQuery == "/v1beta/models")
                return LoopbackHttpResponse.Json(200, """{"models":[{"name":"models/gemini-2.5-flash","supportedGenerationMethods":["generateContent"]}]}""");
            if (req.Method == "POST" && req.PathAndQuery == "/v1/chat/completions")
            {
                return LoopbackHttpResponse.Sse(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"Named loopback ok\"},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n");
            }
            if (req.Method == "POST" && req.PathAndQuery == "/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse")
            {
                return LoopbackHttpResponse.Sse(
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"Gemini loopback ok\"}]},\"finishReason\":\"STOP\"}]}\n\n");
            }

            return LoopbackHttpResponse.Json(404, "{}");
        }))
        {
            foreach (var openAiNamed in new[] { "deepseek", "grok" })
            {
                var models = await ProviderModelCatalog.ListAsync(
                    originClient,
                    openAiNamed,
                    SecretApiKey,
                    CancellationToken.None,
                    endpointBaseUrl: namedLoopback.BaseUrl,
                    configuredOrigin: null);
                Require(models.SequenceEqual(["loopback-model"]),
                    $"Catalog discovery for '{openAiNamed}' with explicit EndpointBaseUrl and null configuredOrigin failed.");

                var baseOnlyConn = new ChatConnection(
                    Id: $"baseonly-{openAiNamed}",
                    DisplayName: $"Loopback {openAiNamed}",
                    Model: "loopback-model",
                    Provider: openAiNamed,
                    EndpointOrigin: null,
                    EndpointBaseUrl: namedLoopback.BaseUrl);
                var reply = new StringBuilder();
                await foreach (var ev in compatProvider.StreamAsync(baseOnlyConn, prompt, CancellationToken.None))
                    reply.Append(ev.Delta);
                Require(reply.ToString() == "Named loopback ok",
                    $"Streaming '{openAiNamed}' with explicit EndpointBaseUrl and null EndpointOrigin failed.");
            }

            string geminiBase = $"{namedLoopback.BaseUrl}/v1beta";
            var geminiModels = await ProviderModelCatalog.ListAsync(
                originClient,
                "gemini",
                SecretApiKey,
                CancellationToken.None,
                endpointBaseUrl: geminiBase,
                configuredOrigin: null);
            Require(geminiModels.SequenceEqual(["gemini-2.5-flash"]),
                "Catalog discovery for 'gemini' with explicit EndpointBaseUrl and null configuredOrigin failed.");

            var geminiBaseOnlyConn = new ChatConnection(
                Id: "baseonly-gemini",
                DisplayName: "Loopback Gemini",
                Model: "gemini-2.5-flash",
                Provider: "gemini",
                EndpointOrigin: null,
                EndpointBaseUrl: geminiBase);
            var geminiReply = new StringBuilder();
            await foreach (var ev in geminiProvider.StreamAsync(geminiBaseOnlyConn, prompt, CancellationToken.None))
                geminiReply.Append(ev.Delta);
            Require(geminiReply.ToString() == "Gemini loopback ok",
                "Streaming 'gemini' with explicit EndpointBaseUrl and null EndpointOrigin failed.");

            int beforeMismatchedNamed = namedLoopback.ReceivedRequests.Count;
            foreach (var (providerId, customBase) in new[]
            {
                ("deepseek", namedLoopback.BaseUrl),
                ("grok", namedLoopback.BaseUrl),
                ("gemini", geminiBase)
            })
            {
                await RequireProviderErrorAsync(
                    () => ProviderModelCatalog.ListAsync(
                        originClient,
                        providerId,
                        SecretApiKey,
                        CancellationToken.None,
                        endpointBaseUrl: customBase,
                        configuredOrigin: serverB.Origin),
                    ProviderErrorKind.OriginMismatch);

                var mismatchedNamedConn = new ChatConnection(
                    Id: $"mismatch-{providerId}",
                    DisplayName: $"Mismatch {providerId}",
                    Model: providerId == "gemini" ? "gemini-2.5-flash" : "loopback-model",
                    Provider: providerId,
                    EndpointOrigin: serverB.Origin,
                    EndpointBaseUrl: customBase);

                IChatProvider targetProvider = providerId == "gemini" ? geminiProvider : compatProvider;
                await RequireProviderErrorAsync(async () =>
                {
                    await foreach (var _ in targetProvider.StreamAsync(mismatchedNamedConn, prompt, CancellationToken.None)) { }
                }, ProviderErrorKind.OriginMismatch);
            }

            Require(namedLoopback.ReceivedRequests.Count == beforeMismatchedNamed && serverB.ReceivedRequests.Count == 0,
                "Mismatched non-null EndpointOrigin + EndpointBaseUrl on deepseek/grok/gemini must fail pre-flight before sending network packets.");
        }
    }

    private static async Task CheckCustomCompatibleEndpointAndCapabilitiesAsync()
    {
        bool advertiseVisionAndTools = false;
        await using var loopback = new LoopbackHttpTestServer(req =>
        {
            if (req.Method == "GET" && req.PathAndQuery == "/v1/models")
            {
                if (!advertiseVisionAndTools)
                {
                    return LoopbackHttpResponse.Json(200, """
                        {"data":[{"id":"llama3.2-local"},{"id":"qwen2.5-vl"}]}
                        """);
                }

                return LoopbackHttpResponse.Json(200, """
                    {
                      "data": [
                        { "id": "llama3.2-local" },
                        {
                          "id": "qwen2.5-vl",
                          "capabilities": {
                            "text": true,
                            "streaming": true,
                            "vision": true,
                            "tools": true,
                            "attachments": false,
                            "citations": false,
                            "audio": false
                          }
                        }
                      ]
                    }
                    """);
            }

            if (req.Method == "POST" && req.PathAndQuery == "/v1/chat/completions")
            {
                const string sse =
                    "data: {\"choices\":[{\"delta\":{\"content\":\"Local café \"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{\"content\":\"reply ☕\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":14,\"completion_tokens\":3}}\n\n" +
                    "data: [DONE]\n\n";
                return LoopbackHttpResponse.Sse(sse, chunkWriteSize: 5);
            }

            return LoopbackHttpResponse.Json(404, """{"error":{"message":"Not found"}}""");
        });

        using var http = OriginCredentialGuard.CreateOriginBoundHttpClient();

        // 1. Unauthenticated local endpoint (optional key omitted -> NO Authorization header sent).
        var localConn = new ChatConnection(
            Id: "local-ollama",
            DisplayName: "Local Engine",
            Model: "qwen2.5-vl",
            Provider: "compatible",
            BillingKind: BillingProfileKind.LocalEndpoint,
            EndpointOrigin: loopback.Origin,
            EndpointBaseUrl: $"{loopback.BaseUrl}/v1");

        var unauthCatalog = await ProviderModelCatalog.ListAsync(
            http,
            "compatible",
            key: null,
            CancellationToken.None,
            endpointBaseUrl: localConn.EndpointBaseUrl,
            configuredOrigin: localConn.EndpointOrigin);
        Require(unauthCatalog.SequenceEqual(["llama3.2-local", "qwen2.5-vl"]),
            "Unauthenticated compatible catalog did not return discovered models.");

        var unauthProvider = new OpenAiCompatibleChatProvider(http, () => null);
        var baselineProbe = await unauthProvider.ProbeEndpointAsync(localConn);
        Require(baselineProbe.NormalizedOrigin == loopback.Origin &&
            baselineProbe.Capabilities == new EndpointCapabilities(
                Text: true,
                Streaming: true,
                Vision: false,
                Attachments: false,
                Tools: false,
                Citations: false,
                Audio: false),
            "Baseline probe without explicit metadata must unlock ONLY Text and Streaming.");

        ChatTurn[] textHistory = [new("u1", "user", "Hello local engine", localConn.Id, localConn.Model, "complete")];
        var unauthEvents = new List<StreamEvent>();
        await foreach (var ev in unauthProvider.StreamAsync(localConn, textHistory, CancellationToken.None))
            unauthEvents.Add(ev);

        Require(string.Concat(unauthEvents.Select(e => e.Delta)) == "Local café reply ☕" &&
            unauthEvents.Last(e => e.Usage is not null).Usage == new TokenUsage(14, 3),
            "Unauthenticated compatible endpoint failed SSE streaming or usage parsing.");

        Require(loopback.ReceivedRequests.All(r => !r.Headers.ContainsKey("Authorization")),
            "Optional-key local endpoint must omit Authorization header when no key is configured.");

        // 2. Before unlocking Vision/Tools, ChatContextInspector and provider block images, PDFs, and tools.
        var png = ChatAttachment.CreateInline("img-1", "board.png", "image/png", ChatAttachmentKind.Image, ValidPng);
        var pdf = ChatAttachment.CreateInline("pdf-1", "spec.pdf", "application/pdf", ChatAttachmentKind.Pdf, ValidPdf);

        var preUnlockImageEval = ChatContextInspector.Evaluate(localConn, [], "Inspect image", [png]);
        Require(preUnlockImageEval.HasBlockingIssues,
            "Baseline compatible endpoint should block image attachments before capability check.");

        int countBeforeBlocked = loopback.ReceivedRequests.Count;
        ChatTurn[] imageHistory = [new("u-img", "user", SecretPrompt, localConn.Id, localConn.Model, "complete", Attachments: [png])];
        await RequireProviderErrorAsync(async () =>
        {
            await foreach (var _ in unauthProvider.StreamAsync(localConn, imageHistory, CancellationToken.None)) { }
        }, ProviderErrorKind.UnsupportedContent);

        var sampleTools = new[]
        {
            new ChatToolDefinition("lookup_docs", "Search local docs", """{"type":"object","properties":{"q":{"type":"string"}}}""")
        };
        await RequireProviderErrorAsync(async () =>
        {
            await foreach (var _ in unauthProvider.StreamWithToolsAsync(localConn, textHistory, sampleTools, CancellationToken.None)) { }
        }, ProviderErrorKind.UnsupportedContent);
        Require(loopback.ReceivedRequests.Count == countBeforeBlocked,
            "Blocked capability checks should fail locally before sending HTTP requests.");

        // 3. Unlock Vision + Tools via capability probe; verify Vision + Tools work while Attachments (PDF) stay locked!
        advertiseVisionAndTools = true;
        var authProvider = new OpenAiCompatibleChatProvider(http, () => SecretApiKey);
        var unlockedProbe = await authProvider.ProbeEndpointAsync(localConn);
        Require(unlockedProbe.Capabilities == new EndpointCapabilities(
                Text: true,
                Streaming: true,
                Vision: true,
                Attachments: false,
                Tools: true,
                Citations: false,
                Audio: false),
            "Progressive capability probe did not unlock exact advertised Vision and Tools flags.");

        var unlockedConn = localConn with
        {
            BillingKind = BillingProfileKind.WorkApi,
            Capabilities = unlockedProbe.Capabilities
        };

        Require(!ChatContextInspector.Evaluate(unlockedConn, [], "Inspect image", [png]).HasBlockingIssues,
            "Unlocked Vision capability should allow PNG attachments in ChatContextInspector.");
        Require(ChatContextInspector.Evaluate(unlockedConn, [], "Read PDF", [pdf]).HasBlockingIssues,
            "Unadvertised Attachments capability must continue blocking PDF attachments.");

        var streamedText = new StringBuilder();
        await foreach (var ev in authProvider.StreamWithToolsAsync(unlockedConn, imageHistory, sampleTools, CancellationToken.None))
            streamedText.Append(ev.Delta);
        Require(streamedText.ToString() == "Local café reply ☕",
            "Authenticated multimodal + tool-enabled compatible stream failed.");

        var lastPost = loopback.ReceivedRequests.Last(r => r.Method == "POST");
        Require(lastPost.Headers.TryGetValue("Authorization", out var authHeader) &&
            authHeader == $"Bearer {SecretApiKey}",
            "Authenticated compatible endpoint did not send Bearer key.");
        using (var postedJson = JsonDocument.Parse(lastPost.Body))
        {
            Require(postedJson.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString() == "lookup_docs" &&
                postedJson.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("type").GetString() == "image_url",
                "Compatible request payload did not serialize unlocked image_url and tools schema.");
        }
    }

    private static async Task CheckGeminiProviderAsync()
    {
        var png = ChatAttachment.CreateInline("g-img", "diagram.png", "image/png", ChatAttachmentKind.Image, ValidPng);
        var geminiConn = new ChatConnection(
            Id: "gem-1",
            DisplayName: "Gemini Paid Dev",
            Model: "models/gemini-2.5-pro",
            Provider: "gemini",
            WorkspaceId: "acme-cloud-proj");

        ChatTurn[] history =
        [
            new("1", "user", "First turn", geminiConn.Id, geminiConn.Model, "complete"),
            new("2", "assistant", "First reply", geminiConn.Id, geminiConn.Model, "complete"),
            new("3", "user", SecretPrompt, geminiConn.Id, geminiConn.Model, "complete", Attachments: [png])
        ];

        // 1. 1-byte fragmented UTF-8 SSE + header-based paid tier & project identification.
        GeminiAccountMetadata? callbackMetadata = null;
        using (var http = new HttpClient(new OpenAiChecks.FixtureHandler(async (request, ct) =>
        {
            Require(request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsoluteUri == "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:streamGenerateContent?alt=sse",
                "Gemini provider used an unexpected streaming URI or leaked key in query string.");
            Require(request.Headers.Authorization is null &&
                request.Headers.GetValues("x-goog-api-key").Single() == SecretApiKey &&
                request.Headers.GetValues("x-goog-user-project").Single() == "acme-cloud-proj",
                "Gemini provider must send x-goog-api-key and x-goog-user-project headers without Bearer header.");

            string body = await request.Content!.ReadAsStringAsync(ct);
            Require(!body.Contains(SecretApiKey, StringComparison.Ordinal), "Gemini payload leaked API key.");
            using var doc = JsonDocument.Parse(body);
            var contents = doc.RootElement.GetProperty("contents");
            Require(contents.GetArrayLength() == 3 &&
                contents[0].GetProperty("role").GetString() == "user" &&
                contents[1].GetProperty("role").GetString() == "model" &&
                contents[2].GetProperty("role").GetString() == "user" &&
                contents[2].GetProperty("parts")[0].GetProperty("inlineData").GetProperty("mimeType").GetString() == "image/png",
                "Gemini contents did not map multi-turn user/model roles and inlineData image.");

            const string sse =
                "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"Bonjour café \"}]}}],\"usageMetadata\":{\"promptTokenCount\":42}}\r\n\r\n" +
                "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"☕ 🌸\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":42,\"candidatesTokenCount\":11}}\n\n";

            var response = OpenAiChecks.StreamResponse(new OneByteReadStream(sse));
            response.Headers.Add("x-goog-project-id", "projects/acme-cloud-proj");
            response.Headers.Add("x-goog-api-tier", "paid");
            return response;
        })))
        {
            var provider = new GeminiChatProvider(http, () => SecretApiKey, meta => callbackMetadata = meta);
            var events = new List<StreamEvent>();
            await foreach (var item in provider.StreamAsync(geminiConn, history, CancellationToken.None))
                events.Add(item);

            Require(string.Concat(events.Select(e => e.Delta)) == "Bonjour café ☕ 🌸" &&
                events.Last(e => e.Usage is not null).Usage == new TokenUsage(42, 11),
                "Gemini failed 1-byte fragmented UTF-8 SSE reconstruction or usage extraction.");
            Require(provider.LastAccountMetadata is
                {
                    ProjectId: "acme-cloud-proj",
                    ApiTier: "paid",
                    IsPaidTier: true,
                    FirstPartyConsumerUrl: "https://gemini.google.com"
                } && callbackMetadata == provider.LastAccountMetadata,
                "Gemini did not identify project ID and paid API tier.");
        }

        // 2. Free-tier identification from stream metadata + loopback verification.
        await using (var geminiLoopback = new LoopbackHttpTestServer(req =>
        {
            if (req.PathAndQuery.StartsWith("/v1beta/models?", StringComparison.Ordinal) || req.PathAndQuery == "/v1beta/models")
            {
                if (!req.PathAndQuery.Contains("pageToken=", StringComparison.Ordinal))
                {
                    return LoopbackHttpResponse.Json(200, """
                        {
                          "models": [
                            { "name": "models/gemini-2.5-flash", "supportedGenerationMethods": ["generateContent", "streamGenerateContent"] },
                            { "name": "models/text-embedding-004", "supportedGenerationMethods": ["embedContent"] }
                          ],
                          "nextPageToken": "page-2"
                        }
                        """);
                }

                return LoopbackHttpResponse.Json(200, """
                    {
                      "models": [
                        { "name": "models/gemini-2.5-pro", "supportedGenerationMethods": ["generateContent"] }
                      ]
                    }
                    """);
            }

            const string freeSse =
                "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"Free tier reply\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":9,\"candidatesTokenCount\":3,\"trafficType\":\"FREE_TIER\"}}\n\n";
            return LoopbackHttpResponse.Sse(freeSse, chunkWriteSize: 1);
        }))
        {
            using var loopHttp = OriginCredentialGuard.CreateOriginBoundHttpClient();
            var catalog = await ProviderModelCatalog.ListAsync(
                loopHttp,
                "gemini",
                SecretApiKey,
                CancellationToken.None,
                workspaceId: "free-sandbox-proj",
                endpointBaseUrl: $"{geminiLoopback.BaseUrl}/v1beta",
                configuredOrigin: geminiLoopback.Origin);
            Require(catalog.SequenceEqual(["gemini-2.5-flash", "gemini-2.5-pro"]),
                "Gemini catalog pagination or generation-method filtering failed.");

            var freeConn = new ChatConnection(
                Id: "gem-free",
                DisplayName: "Gemini Free",
                Model: "gemini-2.5-flash",
                Provider: "gemini",
                WorkspaceId: "free-sandbox-proj",
                EndpointOrigin: geminiLoopback.Origin,
                EndpointBaseUrl: $"{geminiLoopback.BaseUrl}/v1beta");
            var freeProvider = new GeminiChatProvider(loopHttp, () => SecretApiKey);
            var text = new StringBuilder();
            await foreach (var ev in freeProvider.StreamAsync(
                               freeConn,
                               [new("u1", "user", SecretPrompt, freeConn.Id, freeConn.Model, "complete")],
                               CancellationToken.None))
            {
                text.Append(ev.Delta);
            }

            Require(text.ToString() == "Free tier reply" &&
                freeProvider.LastAccountMetadata is { ProjectId: "free-sandbox-proj", ApiTier: "free", IsPaidTier: false },
                "Gemini loopback stream did not detect free API tier and fallback project ID.");
        }

        // 3. Error mapping & strict secret/prompt redaction (including HTTP 400 API_KEY_INVALID).
        foreach (var (status, payload, expectedKind) in new[]
        {
            (HttpStatusCode.BadRequest,
             $"{{\"error\":{{\"code\":400,\"message\":\"API key not valid: {SecretApiKey} for {SecretPrompt}\",\"status\":\"INVALID_ARGUMENT\",\"details\":[{{\"reason\":\"API_KEY_INVALID\"}}]}}}}",
             ProviderErrorKind.InvalidKey),
            (HttpStatusCode.Unauthorized,
             $"{{\"error\":{{\"code\":401,\"message\":\"Rejected {SecretApiKey} {SecretPrompt}\",\"status\":\"UNAUTHENTICATED\"}}}}",
             ProviderErrorKind.InvalidKey),
            (HttpStatusCode.TooManyRequests,
             $"{{\"error\":{{\"code\":429,\"message\":\"Rate limit {SecretApiKey} {SecretPrompt}\",\"status\":\"RESOURCE_EXHAUSTED\"}}}}",
             ProviderErrorKind.RateLimited)
        })
        {
            using var errHttp = new HttpClient(new OpenAiChecks.FixtureHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                })));
            var errProvider = new GeminiChatProvider(errHttp, () => SecretApiKey);
            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in errProvider.StreamAsync(geminiConn, history, CancellationToken.None)) { }
            }, expectedKind);
        }

        // 4. Reject unsupported Gemini tool calls (functionCall, executableCode, MALFORMED_FUNCTION_CALL, UNEXPECTED_TOOL_CALL) instead of silent empty completion.
        foreach (string unsupportedSse in new[]
        {
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"functionCall\":{\"name\":\"delete_file\",\"args\":{\"path\":\"a.txt\"}}}]},\"finishReason\":\"STOP\"}]}\n\n",
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"executableCode\":{\"language\":\"PYTHON\",\"code\":\"print(42)\"}}]},\"finishReason\":\"STOP\"}]}\n\n",
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[]},\"finishReason\":\"MALFORMED_FUNCTION_CALL\"}]}\n\n",
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[]},\"finishReason\":\"UNEXPECTED_TOOL_CALL\"}]}\n\n"
        })
        {
            using var toolHttp = new HttpClient(new OpenAiChecks.FixtureHandler((_, _) =>
                Task.FromResult(OpenAiChecks.StreamResponse(new OneByteReadStream(unsupportedSse)))));
            var toolProvider = new GeminiChatProvider(toolHttp, () => SecretApiKey);
            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in toolProvider.StreamAsync(geminiConn, history, CancellationToken.None)) { }
            }, ProviderErrorKind.UnsupportedContent);
        }
    }

    private static async Task CheckDeepSeekProviderAsync()
    {
        var deepSeekConn = new ChatConnection(
            Id: "ds-api",
            DisplayName: "DeepSeek Platform",
            Model: "deepseek-chat",
            Provider: "deepseek",
            AccessKind: ConnectionAccessKind.NativeChat,
            BillingKind: BillingProfileKind.PersonalApi);
        ChatTurn[] prompt = [new("1", "user", SecretPrompt, deepSeekConn.Id, deepSeekConn.Model, "complete")];

        using (var okHttp = new HttpClient(new OpenAiChecks.FixtureHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Require(request.RequestUri?.AbsoluteUri == "https://api.deepseek.com/v1/models",
                    "DeepSeek catalog hit unexpected endpoint.");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"deepseek-chat"},{"id":"deepseek-reasoner"}]}""", Encoding.UTF8, "application/json")
                });
            }

            Require(request.RequestUri?.AbsoluteUri == "https://api.deepseek.com/v1/chat/completions" &&
                request.Headers.Authorization?.Parameter == SecretApiKey,
                "DeepSeek chat stream used wrong endpoint or omitted Bearer key.");
            return Task.FromResult(OpenAiChecks.StreamResponse(new OneByteReadStream(
                "data: {\"choices\":[{\"delta\":{\"content\":\"DeepSeek reply\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2}}\n\n" +
                "data: [DONE]\n\n")));
        })))
        {
            var models = await ProviderModelCatalog.ListAsync(okHttp, "deepseek", SecretApiKey, CancellationToken.None);
            Require(models.SequenceEqual(["deepseek-chat", "deepseek-reasoner"]), "DeepSeek model discovery failed.");

            var provider = new OpenAiCompatibleChatProvider(okHttp, () => SecretApiKey);
            var output = new StringBuilder();
            await foreach (var ev in provider.StreamAsync(deepSeekConn, prompt, CancellationToken.None))
                output.Append(ev.Delta);
            Require(output.ToString() == "DeepSeek reply", "DeepSeek reply stream failed.");
        }

        // Explicitly distinguish 402 / insufficient_balance -> BalanceExhausted from 401 / invalid_api_key -> InvalidKey (Authentication).
        foreach (var (status, json, expectedKind) in new[]
        {
            (HttpStatusCode.PaymentRequired,
             $"{{\"error\":{{\"message\":\"Insufficient Balance ({SecretApiKey} {SecretPrompt})\",\"type\":\"insufficient_balance\",\"code\":\"insufficient_balance\"}}}}",
             ProviderErrorKind.BalanceExhausted),
            (HttpStatusCode.PaymentRequired,
             "{}",
             ProviderErrorKind.BalanceExhausted),
            (HttpStatusCode.Unauthorized,
             $"{{\"error\":{{\"message\":\"Authentication Fails ({SecretApiKey} {SecretPrompt})\",\"type\":\"authentication_error\",\"code\":\"invalid_api_key\"}}}}",
             ProviderErrorKind.Authentication)
        })
        {
            using var errHttp = new HttpClient(new OpenAiChecks.FixtureHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                })));
            var provider = new OpenAiCompatibleChatProvider(errHttp, () => SecretApiKey);
            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in provider.StreamAsync(deepSeekConn, prompt, CancellationToken.None)) { }
            }, expectedKind);
        }

        Require(ProviderErrorKind.BalanceExhausted != ProviderErrorKind.Authentication &&
            ProviderErrorKind.Authentication == ProviderErrorKind.InvalidKey,
            "BalanceExhausted must remain distinct from Authentication/InvalidKey.");

        var consumerDeepSeek = OpenAiCompatibleChatProvider.CreateConsumerHandoffConnection("ds-web", "deepseek");
        Require(consumerDeepSeek.AccessKind == ConnectionAccessKind.ExternalHandoff &&
            consumerDeepSeek.EndpointOrigin == "https://chat.deepseek.com:443" &&
            ExternalClientManager.GetRouteBadge(consumerDeepSeek.AccessKind) == "External handoff",
            "Consumer DeepSeek handoff metadata must be distinct from DeepSeek API.");
    }

    private static async Task CheckGrokProviderAndToolCallsAsync()
    {
        var grokApiConn = new ChatConnection(
            Id: "xai-api",
            DisplayName: "xAI API Team",
            Model: "grok-3",
            Provider: "grok",
            AccessKind: ConnectionAccessKind.NativeChat,
            BillingKind: BillingProfileKind.WorkApi);
        ChatTurn[] prompt = [new("1", "user", "Check Austin and Tokyo weather", grokApiConn.Id, grokApiConn.Model, "complete")];
        var tools = new[]
        {
            new ChatToolDefinition(
                Name: "get_weather",
                Description: "Get current weather for a city",
                ParametersJsonSchema: """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""")
        };

        using (var grokHttp = new HttpClient(new OpenAiChecks.FixtureHandler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Require(request.RequestUri?.AbsoluteUri == "https://api.x.ai/v1/models",
                    "xAI Grok catalog hit wrong URL.");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"grok-3"},{"id":"grok-3-mini"}]}""", Encoding.UTF8, "application/json")
                };
            }

            Require(request.RequestUri?.AbsoluteUri == "https://api.x.ai/v1/chat/completions" &&
                request.Headers.Authorization?.Parameter == SecretApiKey,
                "xAI Grok chat request hit wrong URL or omitted Bearer auth.");

            using var reqDoc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var sentTool = reqDoc.RootElement.GetProperty("tools")[0];
            Require(sentTool.GetProperty("type").GetString() == "function" &&
                sentTool.GetProperty("function").GetProperty("name").GetString() == "get_weather" &&
                sentTool.GetProperty("function").GetProperty("parameters").GetProperty("required")[0].GetString() == "city",
                "xAI Grok tool schema was not serialized accurately.");

            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"Checking weather… \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_xai_1\",\"type\":\"function\",\"function\":{\"name\":\"get_weather\",\"arguments\":\"\"}}]}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"city\\\":\"}},{\"index\":1,\"id\":\"call_xai_2\",\"type\":\"function\",\"function\":{\"name\":\"get_weather\",\"arguments\":\"{\\\"city\\\":\\\"Tokyo\\\"}\"}}]}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"Austin\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":31,\"completion_tokens\":16}}\n\n" +
                "data: [DONE]\n\n";
            return OpenAiChecks.StreamResponse(new OneByteReadStream(sse));
        })))
        {
            var models = await ProviderModelCatalog.ListAsync(grokHttp, "grok", SecretApiKey, CancellationToken.None);
            Require(models.SequenceEqual(["grok-3", "grok-3-mini"]), "xAI Grok model discovery failed.");

            var provider = new OpenAiCompatibleChatProvider(grokHttp, () => SecretApiKey, tools);
            var events = new List<StreamEvent>();
            await foreach (var ev in provider.StreamAsync(grokApiConn, prompt, CancellationToken.None))
                events.Add(ev);

            Require(string.Concat(events.Select(e => e.Delta)) == "Checking weather… ",
                "xAI Grok text delta before tool calls was lost.");
            var toolEvents = events.Where(e => e.ToolCall is not null).Select(e => e.ToolCall!).ToArray();
            Require(toolEvents.SequenceEqual(
                [
                    new ChatToolCall("call_xai_1", "get_weather", "{\"city\":\"Austin\"}", 0),
                    new ChatToolCall("call_xai_2", "get_weather", "{\"city\":\"Tokyo\"}", 1)
                ]),
                "xAI Grok streamed multi-chunk delta.tool_calls were not reassembled accurately.");
            Require(events.Last(e => e.Usage is not null).Usage == new TokenUsage(31, 16),
                "xAI Grok usage tokens were not captured.");

            // Consumer Grok must remain a separate ExternalHandoff destination and cannot be streamed as API chat.
            var consumerGrok = OpenAiCompatibleChatProvider.CreateConsumerHandoffConnection("grok-web", "grok");
            Require(consumerGrok.AccessKind == ConnectionAccessKind.ExternalHandoff &&
                DestinationSwitchInspector.ResolveDestinationOrigin(consumerGrok) == "https://grok.com:443" &&
                DestinationSwitchInspector.ResolveDestinationOrigin(grokApiConn) == "https://api.x.ai:443",
                "Consumer Grok and xAI API destinations must remain distinct.");

            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in provider.StreamAsync(consumerGrok with { Model = "grok-3" }, prompt, CancellationToken.None)) { }
            }, ProviderErrorKind.RequestRejected);
        }
    }

    private static async Task CheckExternalClientManagerAndLifecycleAsync()
    {
        const string selectedWorkspace = @"E:\Workspaces\Café Project";

        Require(ExternalClientManager.GetRouteBadge(ConnectionAccessKind.NativeChat) == "Native chat" &&
            ExternalClientManager.GetRouteBadge(ConnectionAccessKind.SubscriptionSession) == "Subscription session" &&
            ExternalClientManager.GetRouteBadge(ConnectionAccessKind.ExternalHandoff) == "External handoff",
            "Route badge labels did not match contract.");

        // 1. Available Codex & Claude Code (including 'claude' alias).
        var okRunner = new MockProcessRunner((exe, args) =>
        {
            Require(args.SequenceEqual(["--version"]), "Client probe must invoke --version.");
            return exe.Contains("codex", StringComparison.OrdinalIgnoreCase)
                ? new ProcessExecutionResult(0, "codex-cli 0.42.1\n", "")
                : new ProcessExecutionResult(0, "1.0.18 (Claude Code)\n", "");
        });
        var okManager = new ExternalClientManager(okRunner);

        var codexOk = okManager.InspectClient("codex", selectedWorkspace);
        Require(codexOk.ClientKind == "codex" &&
            codexOk.Availability == ClientAvailability.Available &&
            codexOk.DetectedVersion == "0.42.1" &&
            codexOk.MinimumVersion == ExternalClientManager.MinimumCodexVersion &&
            codexOk.PreservedWorkspacePath == selectedWorkspace &&
            codexOk.RouteBadge == "Subscription session",
            "Available Codex inspection failed or lost selected workspace.");

        var claudeOk = await okManager.InspectClientAsync("claude", selectedWorkspace);
        Require(claudeOk.ClientKind == "claude-code" &&
            claudeOk.Availability == ClientAvailability.Available &&
            claudeOk.DetectedVersion == "1.0.18" &&
            claudeOk.MinimumVersion == ExternalClientManager.MinimumClaudeCodeVersion &&
            claudeOk.PreservedWorkspacePath == selectedWorkspace &&
            claudeOk.RouteBadge == "External handoff",
            "Available Claude Code inspection failed or lost selected workspace.");

        // 2. Missing binary -> PreservedWorkspacePath untouched + clear fallback guidance.
        var missingManager = new ExternalClientManager(new MockProcessRunner((_, _) =>
            new ProcessExecutionResult(-1, "", "not found", TimedOut: false, NotFound: true)));
        foreach (var kind in new[] { "codex", "claude-code" })
        {
            var report = missingManager.InspectClient(kind, selectedWorkspace);
            Require(report.Availability == ClientAvailability.Missing &&
                report.DetectedVersion is null &&
                report.PreservedWorkspacePath == selectedWorkspace &&
                !string.IsNullOrWhiteSpace(report.StatusMessage) &&
                !string.IsNullOrWhiteSpace(report.FallbackGuidance),
                $"Missing client report for '{kind}' lost workspace or omitted fallback guidance.");
        }

        // 3. Incompatible version -> PreservedWorkspacePath untouched.
        var oldManager = new ExternalClientManager(new MockProcessRunner((exe, _) =>
            exe == "codex"
                ? new ProcessExecutionResult(0, "v0.0.4", "")
                : new ProcessExecutionResult(0, "0.1.5", "")));
        var oldCodex = oldManager.InspectClient("codex", selectedWorkspace);
        var oldClaude = oldManager.InspectClient("claude-code", selectedWorkspace);
        Require(oldCodex.Availability == ClientAvailability.IncompatibleVersion &&
            oldCodex.DetectedVersion == "0.0.4" &&
            oldCodex.PreservedWorkspacePath == selectedWorkspace &&
            oldClaude.Availability == ClientAvailability.IncompatibleVersion &&
            oldClaude.DetectedVersion == "0.1.5" &&
            oldClaude.PreservedWorkspacePath == selectedWorkspace,
            "Incompatible client version check failed or lost selected workspace.");

        // 4. ProbeFailed (timeout, non-zero exit, unparseable output) -> PreservedWorkspacePath untouched.
        foreach (var failingResult in new[]
        {
            new ProcessExecutionResult(-1, "", "timeout", TimedOut: true, NotFound: false),
            new ProcessExecutionResult(127, "", "error", TimedOut: false, NotFound: false),
            new ProcessExecutionResult(0, "custom dev build without semver", "", TimedOut: false, NotFound: false)
        })
        {
            var failManager = new ExternalClientManager(new MockProcessRunner((_, _) => failingResult));
            var failReport = failManager.InspectClient("codex", selectedWorkspace);
            Require(failReport.Availability == ClientAvailability.ProbeFailed &&
                failReport.PreservedWorkspacePath == selectedWorkspace,
                "Failed client probe did not classify ProbeFailed or lost selected workspace.");
        }

        // 5. Launch descriptor builders: workspace preserved, zero leaked credentials in args or env!
        var codexLaunch = ExternalClientManager.BuildCodexManagedSessionLaunch(selectedWorkspace);
        Require(codexLaunch.ClientKind == "codex" &&
            codexLaunch.Arguments.SequenceEqual(["app-server"]) &&
            codexLaunch.WorkingDirectory == selectedWorkspace &&
            codexLaunch.EnvironmentVariables.Count == 0 &&
            codexLaunch.UsesVendorCredentialStore &&
            codexLaunch.RouteBadge == "Subscription session",
            "Codex managed session launch builder did not match specification.");

        var claudeLaunch = ExternalClientManager.BuildClaudeCodeHandoffLaunch(selectedWorkspace);
        Require(claudeLaunch.ClientKind == "claude-code" &&
            claudeLaunch.Arguments.Count == 0 &&
            claudeLaunch.WorkingDirectory == selectedWorkspace &&
            claudeLaunch.EnvironmentVariables.Count == 0 &&
            claudeLaunch.UsesVendorCredentialStore &&
            claudeLaunch.RouteBadge == "External handoff",
            "Claude Code workspace handoff launch builder did not keep credentials exclusively in Anthropic's client.");

        // 6. Real Windows .cmd/.bat batch shims via DefaultProcessRunner in directories with '%', '(x86)', spaces, Unicode, and '&'.
        if (OperatingSystem.IsWindows())
        {
            var shimRoot = Directory.CreateTempSubdirectory("kittex-cmd-shims-");
            try
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                string unicodeSpacedDir = Path.Combine(shimRoot.FullName, "npm global — α with spaces");
                string ampersandSpacedDir = Path.Combine(shimRoot.FullName, "Program Files & Tools");
                string percentSafeDir = Path.Combine(shimRoot.FullName, "100%PATH%safe");
                string percentOffDir = Path.Combine(shimRoot.FullName, "50%off_tools");
                string parenX86Dir = Path.Combine(shimRoot.FullName, "Program Files (x86)");

                Directory.CreateDirectory(unicodeSpacedDir);
                Directory.CreateDirectory(ampersandSpacedDir);
                Directory.CreateDirectory(percentSafeDir);
                Directory.CreateDirectory(percentOffDir);
                Directory.CreateDirectory(parenX86Dir);

                string codexShimPath = Path.Combine(unicodeSpacedDir, "codex.cmd");
                string claudeShimPath = Path.Combine(ampersandSpacedDir, "claude.cmd");
                string percentCodexPath = Path.Combine(percentSafeDir, "codex.cmd");
                string percentClaudePath = Path.Combine(percentOffDir, "claude.bat");
                string parenCodexPath = Path.Combine(parenX86Dir, "codex.cmd");

                await File.WriteAllTextAsync(codexShimPath, "@echo off\r\necho codex-cli 0.45.0\r\nexit /b 0\r\n", utf8NoBom);
                await File.WriteAllTextAsync(claudeShimPath, "@echo off\r\necho 1.0.20 (Claude Code)\r\nexit /b 0\r\n", utf8NoBom);
                await File.WriteAllTextAsync(percentCodexPath, "@echo off\r\necho codex-cli 0.49.0\r\nexit /b 0\r\n", utf8NoBom);
                await File.WriteAllTextAsync(percentClaudePath, "@echo off\r\necho 1.3.0 (Claude Code)\r\nexit /b 0\r\n", utf8NoBom);
                await File.WriteAllTextAsync(parenCodexPath, "@echo off\r\necho codex-cli 0.48.2\r\nexit /b 0\r\n", utf8NoBom);

                var realManager = new ExternalClientManager();
                var shimMatrix = new (string Label, string DirectoryPath, string ShimPath, string ClientKind, string ExpectedVersion, string ExpectedBadge)[]
                {
                    ("100%PATH%safe\\codex.cmd", percentSafeDir, percentCodexPath, "codex", "0.49.0", "Subscription session"),
                    ("50%off_tools\\claude.bat", percentOffDir, percentClaudePath, "claude-code", "1.3.0", "External handoff"),
                    ("Program Files (x86)\\codex.cmd", parenX86Dir, parenCodexPath, "codex", "0.48.2", "Subscription session"),
                    ("npm global — α with spaces\\codex.cmd", unicodeSpacedDir, codexShimPath, "codex", "0.45.0", "Subscription session"),
                    ("Program Files & Tools\\claude.cmd", ampersandSpacedDir, claudeShimPath, "claude-code", "1.0.20", "External handoff")
                };

                foreach (var (label, _, shimPath, clientKind, expectedVersion, expectedBadge) in shimMatrix)
                {
                    var explicitReport = await realManager.InspectClientAsync(clientKind, selectedWorkspace, shimPath);
                    Require(explicitReport.Availability == ClientAvailability.Available &&
                        explicitReport.DetectedVersion == expectedVersion &&
                        explicitReport.RouteBadge == expectedBadge &&
                        string.Equals(explicitReport.PreservedWorkspacePath, selectedWorkspace, StringComparison.Ordinal),
                        $"Real Windows explicit batch shim '{label}' failed: {explicitReport.Availability} ({explicitReport.StatusMessage}).");
                }

                string? originalPath = Environment.GetEnvironmentVariable("PATH");
                try
                {
                    foreach (var (label, dirPath, _, clientKind, expectedVersion, expectedBadge) in shimMatrix)
                    {
                        Environment.SetEnvironmentVariable("PATH", $"{dirPath}{Path.PathSeparator}{originalPath}");
                        var pathReport = realManager.InspectClient(clientKind, selectedWorkspace);
                        Require(pathReport.Availability == ClientAvailability.Available &&
                            pathReport.DetectedVersion == expectedVersion &&
                            pathReport.RouteBadge == expectedBadge &&
                            string.Equals(pathReport.PreservedWorkspacePath, selectedWorkspace, StringComparison.Ordinal),
                            $"Real Windows PATH lookup for batch shim '{label}' failed: {pathReport.Availability} ({pathReport.StatusMessage}).");
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable("PATH", originalPath);
                }

                // Verify rejection of unsafe '"' and '\r\n' batch shim paths without command execution.
                string canaryFile = Path.Combine(shimRoot.FullName, "canary-pwned.txt");
                foreach (var unsafePath in new[]
                {
                    $"{codexShimPath}\" & echo pwned>\"{canaryFile}\"",
                    $"{codexShimPath}\" & echo pwned>\"{canaryFile}\" & rem .cmd",
                    $"{codexShimPath}\r\necho pwned>\"{canaryFile}\"",
                    $"{codexShimPath}\r\necho pwned>\"{canaryFile}\"\r\nrem .cmd"
                })
                {
                    var unsafeReport = await realManager.InspectClientAsync("codex", selectedWorkspace, unsafePath);
                    Require(unsafeReport.Availability is ClientAvailability.Missing or ClientAvailability.ProbeFailed &&
                        string.Equals(unsafeReport.PreservedWorkspacePath, selectedWorkspace, StringComparison.Ordinal) &&
                        !File.Exists(canaryFile),
                        "Unsafe batch path containing quotes or newlines must be rejected without executing injected commands.");
                }
            }
            finally
            {
                shimRoot.Delete(recursive: true);
            }
        }

        // 7. Lifecycle transitions persisted in ChatStore + inactive stream rejection across ALL 4 IChatProvider classes
        //    and ALL 5 inactive SessionLifecycleState values BEFORE reading keys or touching the network!
        var tempDir = Directory.CreateTempSubdirectory("kittex-lifecycle-checks-");
        try
        {
            var dbPath = Path.Combine(tempDir.FullName, "conversations.db");
            using var store = new ChatStore(dbPath);
            var conn = store.SaveConnection(new ChatConnection(
                Id: "sub-codex",
                DisplayName: "ChatGPT Plus",
                Model: "gpt-5-codex",
                Provider: "compatible",
                AccessKind: ConnectionAccessKind.SubscriptionSession,
                BillingKind: BillingProfileKind.PersonalSubscription,
                EndpointOrigin: "http://127.0.0.1:19999",
                EndpointBaseUrl: "http://127.0.0.1:19999/v1"));

            bool keyTouched = false;
            bool networkTouched = false;
            using var neverCalledHttp = new HttpClient(new OpenAiChecks.FixtureHandler((_, _) =>
            {
                networkTouched = true;
                throw new Exception("Inactive session must never dispatch network requests.");
            }));
            Func<string?> guardedReadKey = () =>
            {
                keyTouched = true;
                return SecretApiKey;
            };

            var openAi = new OpenAiChatProvider(neverCalledHttp, guardedReadKey);
            var anthropic = new AnthropicChatProvider(neverCalledHttp, guardedReadKey);
            var gemini = new GeminiChatProvider(neverCalledHttp, guardedReadKey);
            var compat = new OpenAiCompatibleChatProvider(neverCalledHttp, guardedReadKey);
            ChatTurn[] turn = [new("1", "user", SecretPrompt, conn.Id, conn.Model, "complete")];

            var allProviders = new (string Label, IChatProvider Provider, ChatConnection BaseConnection)[]
            {
                ("OpenAiChatProvider", openAi, new ChatConnection("oa-inactive", "OpenAI", "gpt-4o", "openai")),
                ("AnthropicChatProvider", anthropic, new ChatConnection("an-inactive", "Anthropic", "claude-sonnet-4-5", "anthropic")),
                ("GeminiChatProvider", gemini, new ChatConnection("gm-inactive", "Gemini", "gemini-2.5-flash", "gemini")),
                ("OpenAiCompatibleChatProvider", compat, conn)
            };

            var allInactiveStates = new[]
            {
                SessionLifecycleState.SignedOut,
                SessionLifecycleState.Cancelled,
                SessionLifecycleState.Expired,
                SessionLifecycleState.Revoked,
                SessionLifecycleState.QuotaExhausted
            };

            foreach (var inactiveState in allInactiveStates)
            {
                foreach (var (label, providerInstance, baseConnection) in allProviders)
                {
                    keyTouched = false;
                    networkTouched = false;
                    var inactiveConn = baseConnection with { LifecycleState = inactiveState };

                    await RequireProviderErrorAsync(async () =>
                    {
                        await foreach (var _ in providerInstance.StreamAsync(inactiveConn, turn, CancellationToken.None)) { }
                    }, ProviderErrorKind.SessionInactive);

                    Require(!keyTouched && !networkTouched,
                        $"{label}.StreamAsync in {inactiveState} must fail before reading key ({keyTouched}) or sending HTTP ({networkTouched}).");
                }
            }

            foreach (var (action, expectedState) in new[]
            {
                ("cancel", SessionLifecycleState.Cancelled),
                ("expire", SessionLifecycleState.Expired),
                ("revoke", SessionLifecycleState.Revoked),
                ("exhaust-quota", SessionLifecycleState.QuotaExhausted)
            })
            {
                var (state, removed, updated) = ExternalClientManager.ApplyLifecycleAction(store, conn.Id, action);
                Require(!removed && state == expectedState && updated?.LifecycleState == expectedState &&
                    store.GetConnection(conn.Id)?.LifecycleState == expectedState,
                    $"Lifecycle action '{action}' did not persist {expectedState}.");
            }

            var (reactivated, reactivatedRemoved, activeConn) = ExternalClientManager.ApplyLifecycleAction(store, conn.Id, "activate");
            Require(!reactivatedRemoved && reactivated == SessionLifecycleState.Active && activeConn?.LifecycleState == SessionLifecycleState.Active,
                "Lifecycle 'activate' did not restore Active state.");

            var (removedState, wasRemoved, _) = ExternalClientManager.ApplyLifecycleAction(store, conn.Id, "remove");
            Require(wasRemoved && removedState == SessionLifecycleState.SignedOut && store.GetConnection(conn.Id) is null,
                "Lifecycle 'remove' did not delete the connection from ChatStore.");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void CheckDestinationSwitchInspector()
    {
        var personalPlus = new ChatConnection(
            Id: "personal-codex",
            DisplayName: "Personal ChatGPT Plus",
            Model: "codex-1",
            Provider: "codex",
            AccessKind: ConnectionAccessKind.SubscriptionSession,
            BillingKind: BillingProfileKind.PersonalSubscription);

        var workOpenAi = new ChatConnection(
            Id: "work-openai",
            DisplayName: "Acme Engineering OpenAI",
            Model: "gpt-4.1",
            Provider: "openai",
            AccessKind: ConnectionAccessKind.NativeChat,
            BillingKind: BillingProfileKind.WorkApi);

        // 1. PersonalSubscription -> WorkApi requires explicit confirmation (without quota exhaustion).
        var personalToWork = DestinationSwitchInspector.Evaluate(
            current: personalPlus,
            target: workOpenAi,
            currentQuotaExhausted: false,
            sharedTurnCount: 6);
        Require(personalToWork.RequiresExplicitConfirmation &&
            !personalToWork.BlocksAutomaticPaidFallback &&
            personalToWork.DestinationConnectionId == workOpenAi.Id &&
            personalToWork.DestinationOrigin == "https://api.openai.com:443" &&
            personalToWork.DestinationBillingKind == BillingProfileKind.WorkApi &&
            personalToWork.SharedContextTurnCount == 6 &&
            personalToWork.DataDestinationLabel.Contains("Work API", StringComparison.Ordinal) &&
            personalToWork.DataDestinationLabel.Contains("Acme Engineering OpenAI", StringComparison.Ordinal) &&
            personalToWork.CostAndPrivacySummary.Contains("6 saved conversation turns", StringComparison.Ordinal),
            "Switching from PersonalSubscription to WorkApi must require explicit confirmation and identify destination/cost/turns.");

        // 2. WorkApi -> PersonalSubscription (reverse direction) ALSO requires explicit confirmation.
        var workToPersonal = DestinationSwitchInspector.Evaluate(
            current: workOpenAi,
            target: personalPlus,
            currentQuotaExhausted: false,
            sharedTurnCount: 4);
        Require(workToPersonal.RequiresExplicitConfirmation &&
            !workToPersonal.BlocksAutomaticPaidFallback &&
            workToPersonal.DestinationOrigin == "https://chatgpt.com:443" &&
            workToPersonal.DestinationBillingKind == BillingProfileKind.PersonalSubscription &&
            workToPersonal.DataDestinationLabel.Contains("Personal subscription", StringComparison.Ordinal),
            "Switching from WorkApi to PersonalSubscription must also require explicit confirmation.");

        // 3. Subscription quota exhaustion -> Paid API sets BOTH RequiresExplicitConfirmation and BlocksAutomaticPaidFallback!
        var quotaExhaustedToWork = DestinationSwitchInspector.Evaluate(
            current: personalPlus,
            target: workOpenAi,
            currentQuotaExhausted: true,
            sharedTurnCount: 8);
        Require(quotaExhaustedToWork.RequiresExplicitConfirmation &&
            quotaExhaustedToWork.BlocksAutomaticPaidFallback &&
            quotaExhaustedToWork.CostAndPrivacySummary.Contains("exhausted", StringComparison.OrdinalIgnoreCase),
            "Quota exhaustion switching to WorkApi must block automatic paid fallback until user confirms.");

        var personalApi = new ChatConnection(
            Id: "personal-deepseek",
            DisplayName: "My DeepSeek Balance",
            Model: "deepseek-chat",
            Provider: "deepseek",
            BillingKind: BillingProfileKind.PersonalApi);
        var lifecycleExhaustedToPersonalApi = DestinationSwitchInspector.Evaluate(
            current: personalPlus with { LifecycleState = SessionLifecycleState.QuotaExhausted },
            target: personalApi,
            currentQuotaExhausted: false,
            sharedTurnCount: 2);
        Require(lifecycleExhaustedToPersonalApi.RequiresExplicitConfirmation &&
            lifecycleExhaustedToPersonalApi.BlocksAutomaticPaidFallback,
            "Connection in QuotaExhausted lifecycle state must also block automatic fallback to PersonalApi.");

            // Staying on the same active connection should not require confirmation.
        var sameActive = DestinationSwitchInspector.Evaluate(
            current: workOpenAi,
            target: workOpenAi,
            currentQuotaExhausted: false,
            sharedTurnCount: 3);
        Require(!sameActive.RequiresExplicitConfirmation && !sameActive.BlocksAutomaticPaidFallback,
            "Staying on the same active connection should not require confirmation.");
    }

    private static void CheckConnectionModelCatalogsAndThinkingPersistence()
    {
        Require(ChatStore.CurrentSchemaVersion == 4, "ChatStore.CurrentSchemaVersion must remain 4.");

        var tempDir = Directory.CreateTempSubdirectory("kittex-catalog-thinking-store-");
        var dbPath = Path.Combine(tempDir.FullName, "conversations.db");

        try
        {
            var defaultConn = new ChatConnection("conn-default-eq", "Default OpenAI", "gpt-5", "openai");
            Require(defaultConn.ThinkingEffort == ThinkingEffort.Default,
                "Default positional ChatConnection must default ThinkingEffort to ThinkingEffort.Default.");

            var anthropicConn = new ChatConnection(
                Id: "conn-anth-max",
                DisplayName: "Anthropic Extended",
                Model: "claude-sonnet-4-5",
                Provider: "anthropic",
                WorkspaceId: "ws-team-9",
                ThinkingEffort: ThinkingEffort.ExtraHigh);

            var geminiConn = new ChatConnection(
                Id: "conn-gem-off",
                DisplayName: "Gemini Pro Off",
                Model: "gemini-2.5-pro",
                Provider: "gemini",
                WorkspaceId: "gcp-proj-9",
                ThinkingEffort: ThinkingEffort.Off);

            var codexConn = new ChatConnection(
                Id: "conn-codex-high",
                DisplayName: "Codex Subscription",
                Model: "gpt-5.2-codex",
                Provider: "codex",
                AccessKind: ConnectionAccessKind.SubscriptionSession,
                BillingKind: BillingProfileKind.PersonalSubscription,
                ThinkingEffort: ThinkingEffort.High);

            using (var store = new ChatStore(dbPath))
            {
                // Default record equality invariant: SaveConnection(conn) == conn && GetConnection(conn.Id) == conn
                var savedDefault = store.SaveConnection(defaultConn);
                Require(savedDefault == defaultConn && store.GetConnection(defaultConn.Id) == defaultConn,
                    "Default ChatConnection failed exact record equality on SaveConnection / GetConnection.");

                var savedAnth = store.SaveConnection(anthropicConn);
                var savedGem = store.SaveConnection(geminiConn);
                var savedCodex = store.SaveConnection(codexConn);
                Require(savedAnth == anthropicConn && savedGem == geminiConn && savedCodex == codexConn,
                    "Explicit ThinkingEffort connections failed SaveConnection round-trip equality.");

                // RETURNING {ConnectionColumns} mutations preserve non-default ThinkingEffort
                var bumpedAnth = store.AdvanceCredentialRevision(anthropicConn.Id);
                Require(bumpedAnth.CredentialRevision == 1 && bumpedAnth.ThinkingEffort == ThinkingEffort.ExtraHigh,
                    "AdvanceCredentialRevision lost persisted ThinkingEffort.");

                var pausedAnth = store.UpdateConnectionLifecycle(anthropicConn.Id, SessionLifecycleState.QuotaExhausted);
                Require(pausedAnth.LifecycleState == SessionLifecycleState.QuotaExhausted && pausedAnth.ThinkingEffort == ThinkingEffort.ExtraHigh,
                    "UpdateConnectionLifecycle lost persisted ThinkingEffort.");
                _ = store.UpdateConnectionLifecycle(anthropicConn.Id, SessionLifecycleState.Active);

                var capsUpdated = store.UpdateConnectionCapabilities(
                    anthropicConn.Id,
                    new EndpointCapabilities(Text: true, Streaming: true, Vision: true, Attachments: true, Tools: true));
                Require(capsUpdated.ThinkingEffort == ThinkingEffort.ExtraHigh,
                    "UpdateConnectionCapabilities lost persisted ThinkingEffort.");

                var tierUpdated = store.UpdateConnectionAccountTier(anthropicConn.Id, "tier-4");
                Require(tierUpdated.AccountTier == "tier-4" && tierUpdated.ThinkingEffort == ThinkingEffort.ExtraHigh,
                    "UpdateConnectionAccountTier lost persisted ThinkingEffort.");

                // SaveConnectionModelCatalog deduplicates trimmed non-empty entries while preserving order
                var savedOpenAiCat = store.SaveConnectionModelCatalog(
                    connectionId: "  conn-default-eq  ",
                    provider: "  OpenAI ",
                    models: ["  gpt-5.2 ", "o3", "gpt-5.2", "", "   ", "gpt-4.1", "o3"],
                    fetchedUtc: 1796400111222L);
                Require(savedOpenAiCat.ConnectionId == defaultConn.Id &&
                        savedOpenAiCat.Provider == "openai" &&
                        savedOpenAiCat.FetchedUtc == 1796400111222L &&
                        savedOpenAiCat.Models.SequenceEqual(["gpt-5.2", "o3", "gpt-4.1"]),
                    "SaveConnectionModelCatalog failed to deduplicate/trim or preserve model order.");

                _ = store.SaveConnectionModelCatalog(
                    connectionId: anthropicConn.Id,
                    provider: "anthropic",
                    models: ["claude-opus-4-1", "claude-sonnet-4-5"],
                    fetchedUtc: 1796400222333L);

                Require(store.GetConnectionModelCatalog("does-not-exist") is null &&
                        store.GetConnectionModelCatalog("   ") is null,
                    "GetConnectionModelCatalog should return null for missing or blank connection IDs.");

                bool missingAccountRejected = false;
                try
                {
                    _ = store.SaveConnectionModelCatalog("nonexistent-conn", "openai", ["gpt-5"]);
                }
                catch (InvalidOperationException)
                {
                    missingAccountRejected = true;
                }
                Require(missingAccountRejected, "SaveConnectionModelCatalog must reject unknown connection IDs.");
            }

            // Inspect raw SQLite PRAGMA user_version == 4 and additive schema tables after close
            using (var rawSqlite = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false
            }.ToString()))
            {
                rawSqlite.Open();
                using var verCmd = rawSqlite.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                Require((long)verCmd.ExecuteScalar()! == 4, "Fresh conversations.db must maintain PRAGMA user_version == 4.");

                using var tablesCmd = rawSqlite.CreateCommand();
                tablesCmd.CommandText = """
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE type = 'table' AND name IN ('connection_model_catalogs', 'connection_preferences');
                    """;
                Require((long)tablesCmd.ExecuteScalar()! == 2,
                    "Expected additive connection_model_catalogs and connection_preferences tables in conversations.db.");
            }

            Require(!File.Exists(dbPath + ".bak-v3"), "Fresh v4 database must not emit conversations.db.bak-v3.");

            // Cold reopen: verify catalogs, default record equality, UpdateConnectionModelAndThinking, and cascade delete
            using (var reopened = new ChatStore(dbPath))
            {
                Require(reopened.GetConnection(defaultConn.Id) == defaultConn,
                    "Cold-reopened default ChatConnection did not preserve exact record equality.");
                Require(reopened.GetConnection(geminiConn.Id) == geminiConn &&
                        reopened.GetConnection(codexConn.Id) == codexConn &&
                        reopened.GetConnection(anthropicConn.Id)?.ThinkingEffort == ThinkingEffort.ExtraHigh,
                    "Cold-reopened connections did not preserve ThinkingEffort.");

                var loadedOpenAiCat = reopened.GetConnectionModelCatalog(defaultConn.Id);
                Require(loadedOpenAiCat is not null &&
                        loadedOpenAiCat.Provider == "openai" &&
                        loadedOpenAiCat.FetchedUtc == 1796400111222L &&
                        loadedOpenAiCat.Models.SequenceEqual(["gpt-5.2", "o3", "gpt-4.1"]),
                    "GetConnectionModelCatalog did not round-trip across cold ChatStore reopen.");

                var allCatalogs = reopened.ListConnectionModelCatalogs();
                Require(allCatalogs.Count == 2 &&
                        allCatalogs[defaultConn.Id].Models.SequenceEqual(["gpt-5.2", "o3", "gpt-4.1"]) &&
                        allCatalogs[anthropicConn.Id].Models.SequenceEqual(["claude-opus-4-1", "claude-sonnet-4-5"]),
                    "ListConnectionModelCatalogs did not return all persisted catalogs across cold reopen.");

                // Overwrite catalog (upsert)
                var updatedCat = reopened.SaveConnectionModelCatalog(
                    defaultConn.Id,
                    "openai",
                    ["gpt-5.2", "gpt-5-mini"],
                    fetchedUtc: 1796400999000L);
                Require(updatedCat.Models.SequenceEqual(["gpt-5.2", "gpt-5-mini"]) &&
                        reopened.GetConnectionModelCatalog(defaultConn.Id)!.FetchedUtc == 1796400999000L,
                    "SaveConnectionModelCatalog upsert did not update existing catalog.");

                // UpdateConnectionModelAndThinking with explicit ThinkingEffort, then model-only preserving ThinkingEffort
                var switchedBoth = reopened.UpdateConnectionModelAndThinking(
                    defaultConn.Id,
                    "  gpt-5.2  ",
                    ThinkingEffort.Medium);
                Require(switchedBoth.Model == "gpt-5.2" && switchedBoth.ThinkingEffort == ThinkingEffort.Medium,
                    "UpdateConnectionModelAndThinking failed to update both Model and ThinkingEffort.");

                var switchedModelOnly = reopened.UpdateConnectionModelAndThinking(
                    defaultConn.Id,
                    "gpt-5-mini",
                    thinkingEffort: null);
                Require(switchedModelOnly.Model == "gpt-5-mini" && switchedModelOnly.ThinkingEffort == ThinkingEffort.Medium,
                    "UpdateConnectionModelAndThinking with null thinkingEffort failed to preserve existing ThinkingEffort.");

                // Delete connection -> ON DELETE CASCADE cleans up both catalog and preferences
                Require(reopened.RemoveConnection(anthropicConn.Id), "Expected RemoveConnection to return true.");
                Require(reopened.GetConnection(anthropicConn.Id) is null &&
                        reopened.GetConnectionModelCatalog(anthropicConn.Id) is null &&
                        !reopened.ListConnectionModelCatalogs().ContainsKey(anthropicConn.Id),
                    "Deleting connection did not cascade-delete its persisted model catalog.");
            }

            // Final cold reopen to confirm UpdateConnectionModelAndThinking + cascade delete persisted on disk and PRAGMA user_version == 4
            using (var finalReopen = new ChatStore(dbPath))
            {
                var persisted = finalReopen.GetConnection(defaultConn.Id)!;
                Require(persisted.Model == "gpt-5-mini" && persisted.ThinkingEffort == ThinkingEffort.Medium,
                    "UpdateConnectionModelAndThinking changes did not persist across cold reopen.");
                Require(finalReopen.ListConnectionModelCatalogs().Count == 1 &&
                        finalReopen.GetConnectionModelCatalog(defaultConn.Id)!.Models.SequenceEqual(["gpt-5.2", "gpt-5-mini"]),
                    "Updated catalog state did not persist across second cold reopen.");
            }

            using (var rawFinal = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false
            }.ToString()))
            {
                rawFinal.Open();
                using var verCmd = rawFinal.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                Require((long)verCmd.ExecuteScalar()! == 4, "Reopened conversations.db must retain PRAGMA user_version == 4.");

                using var orphanCmd = rawFinal.CreateCommand();
                orphanCmd.CommandText = """
                    SELECT
                        (SELECT COUNT(*) FROM connection_model_catalogs WHERE connection_id = $deletedId) +
                        (SELECT COUNT(*) FROM connection_preferences WHERE connection_id = $deletedId);
                    """;
                orphanCmd.Parameters.AddWithValue("$deletedId", anthropicConn.Id);
                Require((long)orphanCmd.ExecuteScalar()! == 0,
                    "Foreign-key ON DELETE CASCADE left orphaned rows in connection_model_catalogs or connection_preferences.");
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void CheckCuratedPresetsAndThinkingCapabilityMatrix()
    {
        // 1. ThinkingEffortFormatters wire round-trips, aliases, and provider-matched display labels ("Extra High" vs "Max")
        var canonicalWirePairs = new (ThinkingEffort Effort, string Wire)[]
        {
            (ThinkingEffort.Default, "default"),
            (ThinkingEffort.Off, "off"),
            (ThinkingEffort.Low, "low"),
            (ThinkingEffort.Medium, "medium"),
            (ThinkingEffort.High, "high"),
            (ThinkingEffort.ExtraHigh, "extra_high")
        };

        foreach (var (effort, wire) in canonicalWirePairs)
        {
            Require(ThinkingEffortFormatters.FormatWireValue(effort) == wire,
                $"FormatWireValue({effort}) expected '{wire}'.");
            Require(ThinkingEffortFormatters.TryParseWireValue(wire, out var parsed) && parsed == effort &&
                    ThinkingEffortFormatters.ParseWireValue(wire.ToUpperInvariant()) == effort,
                $"ParseWireValue('{wire}') failed round-trip.");
        }

        foreach (var (alias, expectedEffort) in new[]
        {
            ("auto", ThinkingEffort.Default),
            ("none", ThinkingEffort.Off),
            ("disabled", ThinkingEffort.Off),
            ("minimal", ThinkingEffort.Low),
            ("med", ThinkingEffort.Medium),
            ("xhigh", ThinkingEffort.ExtraHigh),
            ("extra-high", ThinkingEffort.ExtraHigh),
            ("extra high", ThinkingEffort.ExtraHigh),
            ("max", ThinkingEffort.ExtraHigh),
            ("MAX", ThinkingEffort.ExtraHigh)
        })
        {
            Require(ThinkingEffortFormatters.TryParseWireValue(alias, out var p) && p == expectedEffort,
                $"TryParseWireValue failed alias '{alias}'.");
        }

        foreach (string? invalid in new[] { null, "", "   ", "ultra_turbo" })
        {
            Require(!ThinkingEffortFormatters.TryParseWireValue(invalid, out var fallback) &&
                    fallback == ThinkingEffort.Default &&
                    ThinkingEffortFormatters.ParseWireValue(invalid) == ThinkingEffort.Default,
                $"Invalid wire value '{invalid}' should return false on TryParseWireValue and Default on ParseWireValue.");
        }

        Require(ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.Default, "openai") == "Auto" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.Off, "openai") == "Off" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.Low, "openai") == "Low" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.Medium, "openai") == "Medium" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.High, "openai") == "High",
            "Standard ThinkingEffort display labels did not match specification.");

        Require(ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, "openai") == "Extra High" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, "codex") == "Extra High" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, "grok") == "Extra High" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, null) == "Extra High" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, "anthropic") == "Max" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, "Anthropic") == "Max" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, "gemini") == "Max" &&
                ThinkingEffortFormatters.FormatDisplayLabel(ThinkingEffort.ExtraHigh, "GEMINI") == "Max",
            "ExtraHigh display label must be 'Max' for Anthropic/Gemini and 'Extra High' for OpenAI/Codex/others.");

        // 2. Curated presets per provider & MergeAvailableModels ordering ([connection.Model] -> discovered -> curated)
        Require(ProviderModelCatalog.GetCuratedModels("openai").SequenceEqual(
                ["gpt-5.2", "gpt-5", "gpt-5-mini", "o3", "o4-mini", "gpt-4.1", "gpt-4.1-mini", "gpt-4o"]),
            "Curated OpenAI models mismatch.");
        Require(ProviderModelCatalog.GetCuratedModels("codex").SequenceEqual(
                ["gpt-5.2-codex", "gpt-5-codex", "o3", "o4-mini"]),
            "Curated Codex models mismatch.");
        Require(ProviderModelCatalog.GetCuratedModels("anthropic").SequenceEqual(
                ["claude-opus-4-1", "claude-sonnet-4-5", "claude-sonnet-4-20250514", "claude-3-7-sonnet-latest", "claude-3-5-haiku-latest"]),
            "Curated Anthropic models mismatch.");
        Require(ProviderModelCatalog.GetCuratedModels("gemini").SequenceEqual(
                ["gemini-2.5-pro", "gemini-2.5-flash", "gemini-2.0-flash"]),
            "Curated Gemini models mismatch.");
        Require(ProviderModelCatalog.GetCuratedModels("deepseek").SequenceEqual(
                ["deepseek-reasoner", "deepseek-chat"]),
            "Curated DeepSeek models mismatch.");
        Require(ProviderModelCatalog.GetCuratedModels("grok").SequenceEqual(
                ["grok-3", "grok-3-mini", "grok-2-vision-1212"]),
            "Curated Grok models mismatch.");
        Require(ProviderModelCatalog.GetCuratedModels("compatible").Count == 0 &&
                ProviderModelCatalog.GetCuratedModels("unknown-provider").Count == 0,
            "Compatible and unknown providers must have empty curated model presets.");
        Require(ProviderModelCatalog.GetCuratedModels("local").SequenceEqual(["offline-demo"]) &&
                ProviderModelCatalog.GetCuratedModels("claude-code").SequenceEqual(["claude-code"]),
            "Local and claude-code curated presets mismatch.");

        var customOpenAiConn = new ChatConnection("m-order", "OpenAI Custom", "  ft:gpt-4.1:acme::1  ", "openai");
        var mergedOpenAi = ProviderModelCatalog.MergeAvailableModels(
            customOpenAiConn,
            ["  o3-mini-high  ", "gpt-5", "ft:gpt-4.1:acme::1", "", "   ", "o4-mini"]);
        Require(mergedOpenAi.SequenceEqual(
            [
                "ft:gpt-4.1:acme::1",
                "o3-mini-high",
                "gpt-5",
                "o4-mini",
                "gpt-5.2",
                "gpt-5-mini",
                "o3",
                "gpt-4.1",
                "gpt-4.1-mini",
                "gpt-4o"
            ]),
            $"MergeAvailableModels failed strict [connection.Model] -> discovered -> curated deduplicated order: [{string.Join(", ", mergedOpenAi)}]");

        var compatConn = new ChatConnection("m-compat", "Local vLLM", "Qwen/QwQ-32B", "compatible");
        Require(ProviderModelCatalog.MergeAvailableModels(compatConn, ["llama3.3-70b", "Qwen/QwQ-32B"])
                .SequenceEqual(["Qwen/QwQ-32B", "llama3.3-70b"]),
            "MergeAvailableModels on compatible provider failed.");

        // 3. Thinking capability matrix & NormalizeThinkingEffort across all providers
        ThinkingEffort[] allSix = [ThinkingEffort.Default, ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh];
        ThinkingEffort[] noOffWithXHigh = [ThinkingEffort.Default, ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh];
        ThinkingEffort[] offUpToHigh = [ThinkingEffort.Default, ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High];
        ThinkingEffort[] lowMedHigh = [ThinkingEffort.Default, ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High];

        // OpenAI
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("openai", "gpt-5.2").SequenceEqual(allSix) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("openai", "gpt-5").SequenceEqual(allSix) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("openai", "gpt-6.1-terra").SequenceEqual(allSix) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("openai", "gpt-6.2-sol").SequenceEqual(allSix) &&
                ProviderModelCatalog.SupportsThinkingEffort("openai", "gpt-5.2") &&
                ProviderModelCatalog.SupportsThinkingEffort("openai", "gpt-6.1-terra"),
            "OpenAI gpt-5 / gpt-6.x supported thinking efforts mismatch.");
        Require(!ProviderModelCatalog.SupportsThinkingEffort("openai", "gpt-4o-mini") &&
                !ProviderModelCatalog.SupportsThinkingEffort("openai", "gpt-image-2.5-sunburst"),
            "OpenAI legacy/image models must not advertise thinking efforts.");
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("openai", "gpt-5.2-pro").SequenceEqual(noOffWithXHigh) &&
                ProviderModelCatalog.NormalizeThinkingEffort("openai", "gpt-5.2-pro", ThinkingEffort.Off) == ThinkingEffort.Default &&
                ProviderModelCatalog.NormalizeThinkingEffort("openai", "gpt-5.2-pro", ThinkingEffort.ExtraHigh) == ThinkingEffort.ExtraHigh,
            "OpenAI gpt-5.2-pro thinking efforts / normalization mismatch.");
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("openai", "o3").SequenceEqual(lowMedHigh) &&
                ProviderModelCatalog.SupportsThinkingEffort("openai", "o3") &&
                ProviderModelCatalog.NormalizeThinkingEffort("openai", "o3", ThinkingEffort.ExtraHigh) == ThinkingEffort.High &&
                ProviderModelCatalog.NormalizeThinkingEffort("openai", "o3", ThinkingEffort.Off) == ThinkingEffort.Default,
            "OpenAI o3 thinking efforts / normalization mismatch.");
        Require(!ProviderModelCatalog.SupportsThinkingEffort("openai", "gpt-4.1") &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("openai", "gpt-4.1").Count == 0 &&
                ProviderModelCatalog.NormalizeThinkingEffort("openai", "gpt-4.1", ThinkingEffort.High) == ThinkingEffort.Default,
            "Non-reasoning OpenAI gpt-4.1 must report unsupported thinking effort and normalize to Default.");

        // Codex
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("codex", "gpt-5.2-codex").SequenceEqual(noOffWithXHigh) &&
                ProviderModelCatalog.SupportsThinkingEffort("codex", "gpt-5.2-codex") &&
                ProviderModelCatalog.NormalizeThinkingEffort("codex", "gpt-5.2-codex", ThinkingEffort.Off) == ThinkingEffort.Default &&
                ProviderModelCatalog.NormalizeThinkingEffort("codex", "gpt-5.2-codex", ThinkingEffort.ExtraHigh) == ThinkingEffort.ExtraHigh,
            "Codex gpt-5.2-codex thinking efforts / normalization mismatch.");

        // Anthropic
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("anthropic", "claude-sonnet-4-5").SequenceEqual(allSix) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("anthropic", "claude-opus-5-5").SequenceEqual(allSix) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("anthropic", "claude-3-7-sonnet-latest").SequenceEqual(allSix) &&
                ProviderModelCatalog.SupportsThinkingEffort("anthropic", "claude-sonnet-4-5") &&
                ProviderModelCatalog.NormalizeThinkingEffort("anthropic", "claude-sonnet-4-5", ThinkingEffort.ExtraHigh) == ThinkingEffort.ExtraHigh &&
                ProviderModelCatalog.NormalizeThinkingEffort("anthropic", "claude-sonnet-4-5", ThinkingEffort.Off) == ThinkingEffort.Off,
            "Anthropic claude-sonnet-4-5 / claude-opus-5-5 extended thinking capability mismatch.");
        Require(!ProviderModelCatalog.SupportsThinkingEffort("anthropic", "claude-3-5-haiku-latest") &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("anthropic", "claude-3-5-haiku-latest").Count == 0 &&
                ProviderModelCatalog.NormalizeThinkingEffort("anthropic", "claude-3-5-haiku-latest", ThinkingEffort.Medium) == ThinkingEffort.Default,
            "Anthropic claude-3-5-haiku-latest must not advertise extended thinking.");

        // Gemini
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("gemini", "gemini-2.5-pro").SequenceEqual(allSix) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("gemini", "models/gemini-2.5-flash").SequenceEqual(allSix) &&
                ProviderModelCatalog.SupportsThinkingEffort("gemini", "gemini-2.5-pro") &&
                !ProviderModelCatalog.SupportsThinkingEffort("gemini", "gemini-2.0-flash") &&
                ProviderModelCatalog.NormalizeThinkingEffort("gemini", "gemini-2.0-flash", ThinkingEffort.High) == ThinkingEffort.Default,
            "Gemini 2.5 vs 2.0-flash thinking capability matrix mismatch.");

        // DeepSeek
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("deepseek", "deepseek-reasoner").SequenceEqual(lowMedHigh) &&
                ProviderModelCatalog.SupportsThinkingEffort("deepseek", "deepseek-reasoner") &&
                ProviderModelCatalog.NormalizeThinkingEffort("deepseek", "deepseek-reasoner", ThinkingEffort.ExtraHigh) == ThinkingEffort.High &&
                ProviderModelCatalog.NormalizeThinkingEffort("deepseek", "deepseek-reasoner", ThinkingEffort.Off) == ThinkingEffort.Default &&
                !ProviderModelCatalog.SupportsThinkingEffort("deepseek", "deepseek-chat") &&
                ProviderModelCatalog.NormalizeThinkingEffort("deepseek", "deepseek-chat", ThinkingEffort.Low) == ThinkingEffort.Default,
            "DeepSeek reasoner vs chat thinking capability matrix mismatch.");

        // Grok, Compatible, Local
        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("grok", "grok-3-mini").SequenceEqual(offUpToHigh) &&
                ProviderModelCatalog.SupportsThinkingEffort("grok", "grok-3-mini") &&
                ProviderModelCatalog.NormalizeThinkingEffort("grok", "grok-3-mini", ThinkingEffort.ExtraHigh) == ThinkingEffort.High &&
                !ProviderModelCatalog.SupportsThinkingEffort("grok", "grok-2-vision-1212"),
            "Grok thinking capability matrix mismatch.");

        Require(ProviderModelCatalog.GetSupportedThinkingEfforts("compatible", "deepseek-r1-distill-qwen").SequenceEqual(offUpToHigh) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("compatible", "qwq-32b").SequenceEqual(offUpToHigh) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("compatible", "qwen3-32b").SequenceEqual(offUpToHigh) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("compatible", "openai/gpt-6.1-terra").SequenceEqual(offUpToHigh) &&
                ProviderModelCatalog.GetSupportedThinkingEfforts("compatible", "anthropic/claude-opus-5.5").SequenceEqual(offUpToHigh) &&
                !ProviderModelCatalog.SupportsThinkingEffort("compatible", "llama3.2-local"),
            "Compatible thinking capability matrix mismatch.");

        Require(!ProviderModelCatalog.SupportsThinkingEffort("local", "offline-demo") &&
                !ProviderModelCatalog.SupportsThinkingEffort("claude-code", "claude-code") &&
                ProviderModelCatalog.NormalizeThinkingEffort("local", "offline-demo", ThinkingEffort.High) == ThinkingEffort.Default,
            "Local and claude-code providers must report unsupported thinking effort.");
    }

    private static async Task CheckProviderThinkingWirePayloadsAndStreamsAsync()
    {
        var sampleTools = new[]
        {
            new ChatToolDefinition("read_file", "Read scoped file", """{"type":"object","properties":{"path":{"type":"string"}}}""")
        };

        // ==================== 1. OpenAI /v1/responses (StreamAsync & StreamWorkTurnAsync) ====================
        var openAiMatrix = new (string Model, ThinkingEffort Effort, string? ExpectedWire)[]
        {
            ("gpt-5.2", ThinkingEffort.Default, null),
            ("gpt-4.1", ThinkingEffort.High, null),
            ("gpt-5.2", ThinkingEffort.Off, "none"),
            ("gpt-5.2", ThinkingEffort.Low, "low"),
            ("gpt-5.2", ThinkingEffort.Medium, "medium"),
            ("gpt-5.2", ThinkingEffort.High, "high"),
            ("gpt-5.2", ThinkingEffort.ExtraHigh, "xhigh"),
            ("gpt-6.1-terra", ThinkingEffort.ExtraHigh, "xhigh"),
            ("gpt-5", ThinkingEffort.ExtraHigh, "high"),
            ("o3", ThinkingEffort.ExtraHigh, "high"),
            ("o3", ThinkingEffort.Off, null)
        };

        foreach (var (model, effort, expectedWire) in openAiMatrix)
        {
            var capturedBodies = new List<string>();
            using var oaHttp = new HttpClient(new OpenAiChecks.FixtureHandler(async (req, ct) =>
            {
                capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
                const string oaSse =
                    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"OpenAI ok\"}\n\n" +
                    "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":10,\"output_tokens\":2}}}\n\n";
                return OpenAiChecks.StreamResponse(new OneByteReadStream(oaSse));
            }));

            var oaProvider = new OpenAiChatProvider(oaHttp, () => SecretApiKey);
            var oaConn = new ChatConnection("oa-think", "OpenAI Think", model, "openai", ThinkingEffort: effort);
            ChatTurn[] chatHist = [new("u1", "user", "Check reasoning", oaConn.Id, model, "complete")];

            var chatSb = new StringBuilder();
            await foreach (var ev in oaProvider.StreamAsync(oaConn, chatHist, CancellationToken.None))
                chatSb.Append(ev.Delta);
            Require(chatSb.ToString() == "OpenAI ok", "OpenAI StreamAsync failed during thinking matrix check.");

            var workSb = new StringBuilder();
            await foreach (var ev in oaProvider.StreamWorkTurnAsync(new WorkModelTurnRequest(
                               oaConn,
                               "proj-1",
                               null,
                               "System instructions",
                               [new WorkConversationMessage("user", "Work prompt")],
                               sampleTools)))
            {
                if (ev.Kind == WorkModelEventKind.TextDelta)
                    workSb.Append(ev.Delta);
            }
            Require(workSb.ToString() == "OpenAI ok" && capturedBodies.Count == 2,
                "OpenAI StreamWorkTurnAsync failed during thinking matrix check.");

            foreach (string rawJson in capturedBodies)
            {
                using var doc = JsonDocument.Parse(rawJson);
                bool hasReasoning = doc.RootElement.TryGetProperty("reasoning", out var rEl);
                if (expectedWire is null)
                {
                    Require(!hasReasoning,
                        $"OpenAI ({model}, {effort}) should omit 'reasoning', got: {rawJson}");
                }
                else
                {
                    Require(hasReasoning && rEl.GetProperty("effort").GetString() == expectedWire,
                        $"OpenAI ({model}, {effort}) expected reasoning.effort='{expectedWire}', got: {rawJson}");
                }
            }
        }

        // ==================== 2. Anthropic /v1/messages (Payloads, SSE Thought Filtering & Signed Multi-Turn Replay) ====================
        var anthropicMatrix = new (string Model, ThinkingEffort Effort, string? ExpectedType, int? ExpectedBudget)[]
        {
            ("claude-sonnet-4-5", ThinkingEffort.Default, null, null),
            ("claude-3-5-haiku-latest", ThinkingEffort.High, null, null),
            ("claude-sonnet-4-5", ThinkingEffort.Off, "disabled", null),
            ("claude-sonnet-4-5", ThinkingEffort.Low, "enabled", 1024),
            ("claude-sonnet-4-5", ThinkingEffort.Medium, "enabled", 4096),
            ("claude-sonnet-4-5", ThinkingEffort.High, "enabled", 10000),
            ("claude-sonnet-4-5", ThinkingEffort.ExtraHigh, "enabled", 16000)
        };

        foreach (var (model, effort, expectedType, expectedBudget) in anthropicMatrix)
        {
            var capturedBodies = new List<string>();
            using var anthHttp = new HttpClient(new OpenAiChecks.FixtureHandler(async (req, ct) =>
            {
                capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
                const string anthSse =
                    "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":25}}}\n\n" +
                    "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"INTERNAL_THOUGHT_START \"}}\n\n" +
                    "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"SECRET_INTERNAL_CHAIN_OF_THOUGHT\"}}\n\n" +
                    "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig_chunk_1\"}}\n\n" +
                    "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                    "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"redacted_thinking\",\"data\":\"enc_redacted_data\"}}\n\n" +
                    "data: {\"type\":\"content_block_stop\",\"index\":1}\n\n" +
                    "data: {\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                    "data: {\"type\":\"content_block_delta\",\"index\":2,\"delta\":{\"type\":\"text_delta\",\"text\":\"Visible Anthropic reply\"}}\n\n" +
                    "data: {\"type\":\"content_block_stop\",\"index\":2}\n\n" +
                    "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":9}}\n\n" +
                    "data: {\"type\":\"message_stop\"}\n\n";
                return OpenAiChecks.StreamResponse(new OneByteReadStream(anthSse));
            }));

            var anthProvider = new AnthropicChatProvider(anthHttp, () => SecretApiKey);
            var anthConn = new ChatConnection("anth-think", "Claude Think", model, "anthropic", ThinkingEffort: effort);
            ChatTurn[] chatHist = [new("u1", "user", "Explain architecture", anthConn.Id, model, "complete")];

            var visibleChat = new StringBuilder();
            await foreach (var ev in anthProvider.StreamAsync(anthConn, chatHist, CancellationToken.None))
                visibleChat.Append(ev.Delta);

            Require(visibleChat.ToString() == "Visible Anthropic reply" &&
                    !visibleChat.ToString().Contains("THOUGHT", StringComparison.Ordinal),
                "Anthropic StreamAsync leaked internal thinking blocks or failed to ignore thinking/redacted_thinking/signature_delta.");

            var visibleWork = new StringBuilder();
            var capturedThinkingDeltas = new StringBuilder();
            var capturedBlocks = new List<AnthropicThinkingBlock>();
            await foreach (var ev in anthProvider.StreamWorkTurnAsync(new WorkModelTurnRequest(
                               anthConn,
                               "proj-1",
                               null,
                               "Work instructions",
                               [new WorkConversationMessage("user", "Inspect repo")],
                               sampleTools)))
            {
                if (ev.Kind == WorkModelEventKind.TextDelta)
                    visibleWork.Append(ev.Delta);
                else if (ev.Kind == WorkModelEventKind.ThinkingDelta)
                {
                    capturedThinkingDeltas.Append(ev.Delta);
                    if (ev.ThinkingBlock is not null)
                        capturedBlocks.Add(ev.ThinkingBlock);
                }
            }

            Require(visibleWork.ToString() == "Visible Anthropic reply" &&
                    capturedThinkingDeltas.ToString() == "INTERNAL_THOUGHT_START SECRET_INTERNAL_CHAIN_OF_THOUGHT" &&
                    capturedBlocks.Count == 2 &&
                    capturedBlocks[0] == new AnthropicThinkingBlock("thinking", "INTERNAL_THOUGHT_START SECRET_INTERNAL_CHAIN_OF_THOUGHT", "sig_chunk_1") &&
                    capturedBlocks[1] == new AnthropicThinkingBlock("redacted_thinking", Data: "enc_redacted_data"),
                "Anthropic StreamWorkTurnAsync did not accurately capture signed thinking and redacted_thinking blocks.");

            foreach (string rawJson in capturedBodies)
            {
                using var doc = JsonDocument.Parse(rawJson);
                int maxTokens = doc.RootElement.GetProperty("max_tokens").GetInt32();
                bool hasThinking = doc.RootElement.TryGetProperty("thinking", out var tEl);
                if (expectedType is null)
                {
                    Require(!hasThinking && maxTokens == 4096,
                        $"Anthropic ({model}, {effort}) should omit 'thinking' with max_tokens=4096, got: {rawJson}");
                }
                else if (expectedType == "disabled")
                {
                    Require(hasThinking &&
                            tEl.GetProperty("type").GetString() == "disabled" &&
                            !tEl.TryGetProperty("budget_tokens", out _),
                        $"Anthropic ({model}, {effort}) expected thinking.type='disabled', got: {rawJson}");
                }
                else
                {
                    int actualBudget = tEl.GetProperty("budget_tokens").GetInt32();
                    Require(hasThinking &&
                            tEl.GetProperty("type").GetString() == "enabled" &&
                            actualBudget == expectedBudget &&
                            maxTokens > actualBudget,
                        $"Anthropic ({model}, {effort}) expected budget_tokens={expectedBudget} and max_tokens>{expectedBudget}, got: {rawJson}");
                }
            }
        }

        // Verify multi-turn signed thinking replay end-to-end through WorkAgentRunner AND ChatArtifactCoordinator!
        var replayTemp = Directory.CreateTempSubdirectory("kittex-anth-thinking-replay-");
        try
        {
            string profileDir = Path.Combine(replayTemp.FullName, "profile");
            string wsDir = Path.Combine(replayTemp.FullName, "ws");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(wsDir);
            File.WriteAllText(Path.Combine(wsDir, "App.cs"), "public class App {}\n", Encoding.UTF8);

            using var wsStore = new WorkspaceStore(profileDir);
            using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
            var project = wsStore.CreateProject("Anthropic Replay Proj", wsDir);
            wsStore.SetWorkExecutionPolicy(project.Id, WorkExecutionPolicy.AutoWithinProjectScope);

            var workTurnPayloads = new List<string>();
            int workTurnStep = 0;
            using (var workHttp = new HttpClient(new OpenAiChecks.FixtureHandler(async (req, ct) =>
            {
                workTurnPayloads.Add(await req.Content!.ReadAsStringAsync(ct));
                int step = Interlocked.Increment(ref workTurnStep);
                if (step == 1)
                {
                    const string turn1Sse =
                        "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":30}}}\n\n" +
                        "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"sig_p1_\"}}\n\n" +
                        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"Need to read App.cs first.\"}}\n\n" +
                        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig_p2\"}}\n\n" +
                        "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                        "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"redacted_thinking\",\"data\":\"redacted_blob_42\"}}\n\n" +
                        "data: {\"type\":\"content_block_stop\",\"index\":1}\n\n" +
                        "data: {\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"text\",\"text\":\"Reading file...\"}}\n\n" +
                        "data: {\"type\":\"content_block_stop\",\"index\":2}\n\n" +
                        "data: {\"type\":\"content_block_start\",\"index\":3,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_replay_1\",\"name\":\"read_file\",\"input\":{}}}\n\n" +
                        "data: {\"type\":\"content_block_delta\",\"index\":3,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"path\\\":\\\"App.cs\\\"}\"}}\n\n" +
                        "data: {\"type\":\"content_block_stop\",\"index\":3}\n\n" +
                        "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":22}}\n\n" +
                        "data: {\"type\":\"message_stop\"}\n\n";
                    return OpenAiChecks.StreamResponse(new OneByteReadStream(turn1Sse));
                }

                const string turn2Sse =
                    "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":50}}}\n\n" +
                    "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"Verified App.cs.\"}}\n\n" +
                    "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                    "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":8}}\n\n" +
                    "data: {\"type\":\"message_stop\"}\n\n";
                return OpenAiChecks.StreamResponse(new OneByteReadStream(turn2Sse));
            })))
            {
                var replayConn = chatStore.SaveConnection(new ChatConnection(
                    Id: "anth-replay-work",
                    DisplayName: "Claude Replay",
                    Model: "claude-sonnet-4-5",
                    Provider: "anthropic",
                    ThinkingEffort: ThinkingEffort.High));

                await using var runner = new WorkAgentRunner(
                    store: wsStore,
                    chatStore: chatStore,
                    httpClient: workHttp,
                    readApiKey: _ => SecretApiKey);

                var runRes = await runner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Connection: replayConn,
                    Prompt: "Read App.cs with extended thinking",
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));

                Require(runRes.TaskStatus == WorkTaskStatus.Completed && workTurnPayloads.Count == 2,
                    "Expected 2 Anthropic Work turns during signed thinking replay check.");

                using var turn2Doc = JsonDocument.Parse(workTurnPayloads[1]);
                Require(turn2Doc.RootElement.GetProperty("thinking").GetProperty("budget_tokens").GetInt32() == 10000,
                    "Turn 2 Anthropic payload lost thinking.budget_tokens=10000.");
                var assistantMsg = turn2Doc.RootElement.GetProperty("messages")[1];
                Require(assistantMsg.GetProperty("role").GetString() == "assistant",
                    "Expected messages[1] to be assistant tool_use turn.");
                var contentBlocks = assistantMsg.GetProperty("content");
                Require(contentBlocks.GetArrayLength() == 4 &&
                        contentBlocks[0].GetProperty("type").GetString() == "thinking" &&
                        contentBlocks[0].GetProperty("thinking").GetString() == "Need to read App.cs first." &&
                        contentBlocks[0].GetProperty("signature").GetString() == "sig_p1_sig_p2" &&
                        contentBlocks[1].GetProperty("type").GetString() == "redacted_thinking" &&
                        contentBlocks[1].GetProperty("data").GetString() == "redacted_blob_42" &&
                        contentBlocks[2].GetProperty("type").GetString() == "text" &&
                        contentBlocks[3].GetProperty("type").GetString() == "tool_use" &&
                        contentBlocks[3].GetProperty("id").GetString() == "toolu_replay_1",
                    $"Anthropic turn 2 assistant message did not replay signed thinking & redacted_thinking blocks ahead of text/tool_use: {workTurnPayloads[1]}");
            }

            // Also verify ChatArtifactCoordinator replays signed thinking blocks on multi-turn tool_use Chat turns
            var chatArtPayloads = new List<string>();
            int chatArtStep = 0;
            using (var chatArtHttp = new HttpClient(new OpenAiChecks.FixtureHandler(async (req, ct) =>
            {
                chatArtPayloads.Add(await req.Content!.ReadAsStringAsync(ct));
                int step = Interlocked.Increment(ref chatArtStep);
                if (step == 1)
                {
                    const string t1 =
                        "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":20}}}\n\n" +
                        "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"Chat artifact thought.\"}}\n\n" +
                        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig_chat_art_99\"}}\n\n" +
                        "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                        "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_ca_1\",\"name\":\"artifact_read\",\"input\":{}}}\n\n" +
                        "data: {\"type\":\"content_block_stop\",\"index\":1}\n\n" +
                        "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":14}}\n\n" +
                        "data: {\"type\":\"message_stop\"}\n\n";
                    return OpenAiChecks.StreamResponse(new OneByteReadStream(t1));
                }

                const string t2 =
                    "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":36}}}\n\n" +
                    "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"Handled missing artifact ID cleanly.\"}}\n\n" +
                    "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                    "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":7}}\n\n" +
                    "data: {\"type\":\"message_stop\"}\n\n";
                return OpenAiChecks.StreamResponse(new OneByteReadStream(t2));
            })))
            {
                var chatReplayConn = chatStore.SaveConnection(new ChatConnection(
                    Id: "anth-replay-chat",
                    DisplayName: "Claude Chat Replay",
                    Model: "claude-sonnet-4-5",
                    Provider: "anthropic",
                    ThinkingEffort: ThinkingEffort.Medium));
                var chatThread = chatStore.CreateThread();

                await using var coordinator = new ChatArtifactCoordinator(
                    wsStore,
                    chatStore,
                    httpClient: chatArtHttp,
                    readApiKey: _ => SecretApiKey);

                var turnRes = await coordinator.RunTurnAsync(new ChatArtifactTurnRequest(
                    ThreadId: chatThread.Id,
                    Prompt: "Create a brief summary report",
                    Connection: chatReplayConn));

                Require(turnRes.AssistantText == "Handled missing artifact ID cleanly." && chatArtPayloads.Count == 2,
                    "Expected 2 Anthropic ChatArtifactCoordinator turns during signed thinking replay check.");

                using var chatTurn2Doc = JsonDocument.Parse(chatArtPayloads[1]);
                var chatAsstContent = chatTurn2Doc.RootElement.GetProperty("messages")[1].GetProperty("content");
                Require(chatAsstContent[0].GetProperty("type").GetString() == "thinking" &&
                        chatAsstContent[0].GetProperty("thinking").GetString() == "Chat artifact thought." &&
                        chatAsstContent[0].GetProperty("signature").GetString() == "sig_chat_art_99" &&
                        chatAsstContent[1].GetProperty("type").GetString() == "tool_use",
                    "ChatArtifactCoordinator failed to replay signed Anthropic thinking block before tool_use on turn 2.");
            }
        }
        finally
        {
            replayTemp.Delete(recursive: true);
        }

        // ==================== 3. Gemini :streamGenerateContent (ThinkingBudget Clamps & thought:true Skipping) ====================
        int? activeGeminiExpectedBudget = null;
        await using (var geminiServer = new LoopbackHttpTestServer(req =>
        {
            using (var doc = JsonDocument.Parse(req.Body))
            {
                bool hasGenCfg = doc.RootElement.TryGetProperty("generationConfig", out var genEl) &&
                                 genEl.TryGetProperty("thinkingConfig", out var tcEl);
                if (activeGeminiExpectedBudget is null)
                {
                    Require(!hasGenCfg, $"Gemini request unexpectedly included thinkingConfig: {req.Body}");
                }
                else
                {
                    int actual = doc.RootElement.GetProperty("generationConfig")
                        .GetProperty("thinkingConfig")
                        .GetProperty("thinkingBudget")
                        .GetInt32();
                    Require(actual == activeGeminiExpectedBudget.Value,
                        $"Gemini expected thinkingBudget={activeGeminiExpectedBudget.Value}, got {actual} in {req.Body}");
                }
            }

            const string gemSse =
                "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"thought\":true,\"text\":\"GEMINI_INTERNAL_THOUGHT_DO_NOT_SHOW\"},{\"text\":\"Clean Gemini answer\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":18,\"candidatesTokenCount\":6}}\n\n";
            return LoopbackHttpResponse.Sse(gemSse);
        }))
        {
            using var gemHttp = OriginCredentialGuard.CreateOriginBoundHttpClient();
            var gemProvider = new GeminiChatProvider(gemHttp, () => SecretApiKey);

            var geminiCases = new (string Model, ThinkingEffort Effort, int? ExpectedBudget)[]
            {
                ("gemini-2.5-pro", ThinkingEffort.Default, null),
                ("gemini-2.0-flash", ThinkingEffort.High, null),
                ("gemini-2.5-pro", ThinkingEffort.Off, 128),     // gemini-2.5-pro clamps Off -> 128
                ("gemini-2.5-flash", ThinkingEffort.Off, 0),     // flash allows 0
                ("gemini-2.5-pro", ThinkingEffort.Low, 1024),
                ("gemini-2.5-pro", ThinkingEffort.Medium, 4096),
                ("gemini-2.5-pro", ThinkingEffort.High, 8192),
                ("gemini-2.5-pro", ThinkingEffort.ExtraHigh, 24576)
            };

            foreach (var (model, effort, expectedBudget) in geminiCases)
            {
                activeGeminiExpectedBudget = expectedBudget;
                var gemConn = new ChatConnection(
                    Id: "gem-think",
                    DisplayName: "Gemini Think",
                    Model: model,
                    Provider: "gemini",
                    EndpointOrigin: geminiServer.Origin,
                    EndpointBaseUrl: $"{geminiServer.BaseUrl}/v1beta",
                    ThinkingEffort: effort);

                var chatOut = new StringBuilder();
                await foreach (var ev in gemProvider.StreamAsync(
                                   gemConn,
                                   [new ChatTurn("u1", "user", "Solve puzzle", gemConn.Id, model, "complete")],
                                   CancellationToken.None))
                {
                    chatOut.Append(ev.Delta);
                }
                Require(chatOut.ToString() == "Clean Gemini answer" &&
                        !chatOut.ToString().Contains("GEMINI_INTERNAL_THOUGHT", StringComparison.Ordinal),
                    $"Gemini StreamAsync failed thought:true filtering on ({model}, {effort}).");

                var workTextOut = new StringBuilder();
                var workThinkOut = new StringBuilder();
                await foreach (var ev in gemProvider.StreamWorkTurnAsync(new WorkModelTurnRequest(
                                   gemConn,
                                   "proj-1",
                                   null,
                                   "Work sys",
                                   [new WorkConversationMessage("user", "Solve in Work")],
                                   sampleTools)))
                {
                    if (ev.Kind == WorkModelEventKind.TextDelta)
                        workTextOut.Append(ev.Delta);
                    else if (ev.Kind == WorkModelEventKind.ThinkingDelta)
                        workThinkOut.Append(ev.Delta);
                }
                Require(workTextOut.ToString() == "Clean Gemini answer" &&
                        workThinkOut.ToString() == "GEMINI_INTERNAL_THOUGHT_DO_NOT_SHOW",
                    $"Gemini StreamWorkTurnAsync failed thought routing on ({model}, {effort}).");
            }
        }

        // ==================== 4. DeepSeek / Grok / Compatible /v1/chat/completions ====================
        string? activeCompatExpectedEffort = null;
        await using (var compatServer = new LoopbackHttpTestServer(req =>
        {
            using (var doc = JsonDocument.Parse(req.Body))
            {
                bool hasProp = doc.RootElement.TryGetProperty("reasoning_effort", out var reEl);
                if (activeCompatExpectedEffort is null)
                {
                    Require(!hasProp, $"Chat completions unexpectedly included reasoning_effort: {req.Body}");
                }
                else
                {
                    Require(hasProp && reEl.GetString() == activeCompatExpectedEffort,
                        $"Expected reasoning_effort='{activeCompatExpectedEffort}', got: {req.Body}");
                }
            }

            const string compatSse =
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"COMPAT_INTERNAL_REASONING\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"Visible compatible answer\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":5}}\n\n" +
                "data: [DONE]\n\n";
            return LoopbackHttpResponse.Sse(compatSse);
        }))
        {
            using var compatHttp = OriginCredentialGuard.CreateOriginBoundHttpClient();
            var compatProvider = new OpenAiCompatibleChatProvider(compatHttp, () => SecretApiKey);

            var compatCases = new (string Provider, string Model, ThinkingEffort Effort, string? ExpectedWire)[]
            {
                ("deepseek", "deepseek-reasoner", ThinkingEffort.Default, null),
                ("deepseek", "deepseek-reasoner", ThinkingEffort.Off, null),
                ("deepseek", "deepseek-reasoner", ThinkingEffort.Low, "low"),
                ("deepseek", "deepseek-reasoner", ThinkingEffort.Medium, "medium"),
                ("deepseek", "deepseek-reasoner", ThinkingEffort.High, "high"),
                ("deepseek", "deepseek-reasoner", ThinkingEffort.ExtraHigh, "high"),
                ("deepseek", "deepseek-chat", ThinkingEffort.High, null),
                ("grok", "grok-3-mini", ThinkingEffort.Off, null),
                ("grok", "grok-3-mini", ThinkingEffort.Low, "low"),
                ("grok", "grok-3-mini", ThinkingEffort.High, "high"),
                ("grok", "grok-2-vision-1212", ThinkingEffort.High, null),
                ("compatible", "qwq-32b", ThinkingEffort.Medium, "medium"),
                ("compatible", "qwq-32b", ThinkingEffort.Off, null),
                ("compatible", "llama3.2-local", ThinkingEffort.High, null)
            };

            foreach (var (prov, model, effort, expectedWire) in compatCases)
            {
                activeCompatExpectedEffort = expectedWire;
                var conn = new ChatConnection(
                    Id: $"c-{prov}",
                    DisplayName: $"Test {prov}",
                    Model: model,
                    Provider: prov,
                    EndpointOrigin: compatServer.Origin,
                    EndpointBaseUrl: $"{compatServer.BaseUrl}/v1",
                    Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Tools: true),
                    ThinkingEffort: effort);

                var chatOut = new StringBuilder();
                await foreach (var ev in compatProvider.StreamAsync(
                                   conn,
                                   [new ChatTurn("u1", "user", "Prompt", conn.Id, model, "complete")],
                                   CancellationToken.None))
                {
                    chatOut.Append(ev.Delta);
                }
                Require(chatOut.ToString() == "Visible compatible answer" &&
                        !chatOut.ToString().Contains("COMPAT_INTERNAL_REASONING", StringComparison.Ordinal),
                    $"{prov} StreamAsync leaked reasoning_content or failed on ({model}, {effort}).");

                var workTextOut = new StringBuilder();
                var workThinkOut = new StringBuilder();
                await foreach (var ev in compatProvider.StreamWorkTurnAsync(new WorkModelTurnRequest(
                                   conn,
                                   "proj-1",
                                   null,
                                   "Work sys",
                                   [new WorkConversationMessage("user", "Work prompt")],
                                   sampleTools)))
                {
                    if (ev.Kind == WorkModelEventKind.TextDelta)
                        workTextOut.Append(ev.Delta);
                    else if (ev.Kind == WorkModelEventKind.ThinkingDelta)
                        workThinkOut.Append(ev.Delta);
                }
                Require(workTextOut.ToString() == "Visible compatible answer" &&
                        workThinkOut.ToString() == "COMPAT_INTERNAL_REASONING",
                    $"{prov} StreamWorkTurnAsync failed reasoning_content routing on ({model}, {effort}).");
            }
        }

        // ==================== 5. Codex App-Server turn/start effort & ListModelsAsync Fallback ====================
        foreach (var (effort, expectedEffortWire) in new (ThinkingEffort, string?)[]
        {
            (ThinkingEffort.Default, null),
            (ThinkingEffort.Off, null),
            (ThinkingEffort.Low, "low"),
            (ThinkingEffort.Medium, "medium"),
            (ThinkingEffort.High, "high"),
            (ThinkingEffort.ExtraHigh, "xhigh")
        })
        {
            var codexTransport = new ChannelCodexTestTransport();
            var serverTask = Task.Run(async () =>
            {
                using (var acct = JsonDocument.Parse(await codexTransport.ReadClientLineAsync()))
                {
                    long id = acct.RootElement.GetProperty("id").GetInt64();
                    codexTransport.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus" } }
                    }));
                }

                using (var lim = JsonDocument.Parse(await codexTransport.ReadClientLineAsync()))
                {
                    long id = lim.RootElement.GetProperty("id").GetInt64();
                    codexTransport.SendServerLine(JsonSerializer.Serialize(new { id, result = new { ordinaryUsageAllowed = true } }));
                }

                using (var ts = JsonDocument.Parse(await codexTransport.ReadClientLineAsync()))
                {
                    long id = ts.RootElement.GetProperty("id").GetInt64();
                    codexTransport.SendServerLine(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "thr_eff" } } }));
                }

                using (var turnDoc = JsonDocument.Parse(await codexTransport.ReadClientLineAsync()))
                {
                    var p = turnDoc.RootElement.GetProperty("params");
                    bool hasEffort = p.TryGetProperty("effort", out var effEl);
                    if (expectedEffortWire is null)
                    {
                        Require(!hasEffort, $"Codex turn/start should omit params.effort on {effort}, got: {turnDoc.RootElement}");
                    }
                    else
                    {
                        Require(hasEffort && effEl.GetString() == expectedEffortWire,
                            $"Codex turn/start expected params.effort='{expectedEffortWire}' on {effort}, got: {turnDoc.RootElement}");
                    }

                    long id = turnDoc.RootElement.GetProperty("id").GetInt64();
                    codexTransport.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { turn = new { id = "turn_eff_1", status = "inProgress" } }
                    }));
                }

                codexTransport.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "item/agentMessage/delta",
                    @params = new { threadId = "thr_eff", turnId = "turn_eff_1", itemId = "m1", delta = "Codex effort ok" }
                }));
                codexTransport.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "turn/completed",
                    @params = new { threadId = "thr_eff", turn = new { id = "turn_eff_1", status = "completed" } }
                }));
            });

            var codexConn = new ChatConnection(
                "codex-eff",
                "Codex Effort",
                "gpt-5.2-codex",
                "codex",
                AccessKind: ConnectionAccessKind.SubscriptionSession,
                BillingKind: BillingProfileKind.PersonalSubscription,
                ThinkingEffort: effort);

            var codexProvider = new CodexChatProvider(
                customClientFactory: _ => Task.FromResult(new CodexAppServerClient(codexTransport)));

            var sb = new StringBuilder();
            await foreach (var ev in codexProvider.StreamAsync(
                               codexConn,
                               [new ChatTurn("u1", "user", "Run with effort", codexConn.Id, codexConn.Model, "complete", "codex")]))
            {
                sb.Append(ev.Delta);
            }

            await serverTask;
            Require(sb.ToString() == "Codex effort ok", $"CodexChatProvider stream failed for effort {effort}.");
        }

        // Verify CodexAppServerClient.ListModelsAsync fallback on empty data AND unsupported RPC error
        foreach (bool simulateRpcError in new[] { false, true })
        {
            var fallbackTransport = new ChannelCodexTestTransport();
            var fallbackServer = Task.Run(async () =>
            {
                using var reqDoc = JsonDocument.Parse(await fallbackTransport.ReadClientLineAsync());
                Require(reqDoc.RootElement.GetProperty("method").GetString() == "model/list", "Expected model/list RPC.");
                long id = reqDoc.RootElement.GetProperty("id").GetInt64();
                if (simulateRpcError)
                {
                    fallbackTransport.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        error = new { code = -32601, message = "Method not found: model/list" }
                    }));
                }
                else
                {
                    fallbackTransport.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { data = Array.Empty<object>(), nextCursor = (string?)null }
                    }));
                }
            });

            await using (var fallbackClient = new CodexAppServerClient(fallbackTransport))
            {
                var fallbackModels = await fallbackClient.ListModelsAsync();
                await fallbackServer;
                Require(fallbackModels.Select(static m => m.Model).SequenceEqual(ProviderModelCatalog.GetCuratedModels("codex")) &&
                        fallbackModels[0].IsDefault,
                    $"CodexAppServerClient.ListModelsAsync failed curated fallback (simulateRpcError={simulateRpcError}).");
            }
        }

        // ==================== 6. OutboundContextAssembler.Assemble Preview Fidelity ====================
        var baseOpenAi = new ChatConnection("prev-oa", "OpenAI Work", "gpt-5.2", "openai");
        var explicitDefaultOpenAi = baseOpenAi with { ThinkingEffort = ThinkingEffort.Default };
        var previewImplicitDefault = OutboundContextAssembler.Assemble(null, false, "Inspect payload", [], [], baseOpenAi, [], false);
        var previewExplicitDefault = OutboundContextAssembler.Assemble(null, false, "Inspect payload", [], [], explicitDefaultOpenAi, [], false);

        Require(previewImplicitDefault.SerializedPayloadPreview == previewExplicitDefault.SerializedPayloadPreview &&
                !previewImplicitDefault.SerializedPayloadPreview.Contains("thinkingEffort", StringComparison.Ordinal) &&
                !previewImplicitDefault.SerializedPayloadPreview.Contains("\"reasoning\"", StringComparison.Ordinal),
            "OutboundContextAssembler.Assemble must stay byte-identical and omit thinking fields on Default.");

        // Unsupported model with non-default ThinkingEffort also stays byte-identical to Default
        var gpt41Default = new ChatConnection("prev-41", "OpenAI 4.1", "gpt-4.1", "openai", ThinkingEffort: ThinkingEffort.Default);
        var gpt41High = gpt41Default with { ThinkingEffort = ThinkingEffort.High };
        Require(OutboundContextAssembler.Assemble(null, false, "Inspect", [], [], gpt41Default, [], false).SerializedPayloadPreview ==
                OutboundContextAssembler.Assemble(null, false, "Inspect", [], [], gpt41High, [], false).SerializedPayloadPreview,
            "OutboundContextAssembler.Assemble must normalize unsupported model ThinkingEffort to Default.");

        // Active non-default previews across OpenAI, Codex, Anthropic, Gemini, and DeepSeek
        var oaXHighPreview = OutboundContextAssembler.Assemble(
            null, false, "Inspect", [], [], baseOpenAi with { ThinkingEffort = ThinkingEffort.ExtraHigh }, [], false);
        using (var doc = JsonDocument.Parse(oaXHighPreview.SerializedPayloadPreview))
        {
            Require(doc.RootElement.GetProperty("thinkingEffort").GetString() == "extra_high" &&
                    doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString() == "xhigh",
                $"OpenAI OutboundContextAssembler preview missing reasoning.effort='xhigh': {oaXHighPreview.SerializedPayloadPreview}");
        }

        var codexXHighPreview = OutboundContextAssembler.Assemble(
            null, false, "Inspect", [], [],
            new ChatConnection("prev-cx", "Codex", "gpt-5.2-codex", "codex",
                AccessKind: ConnectionAccessKind.SubscriptionSession,
                BillingKind: BillingProfileKind.PersonalSubscription,
                ThinkingEffort: ThinkingEffort.ExtraHigh),
            [], false);
        using (var doc = JsonDocument.Parse(codexXHighPreview.SerializedPayloadPreview))
        {
            Require(doc.RootElement.GetProperty("effort").GetString() == "xhigh",
                $"Codex OutboundContextAssembler preview missing effort='xhigh': {codexXHighPreview.SerializedPayloadPreview}");
        }

        var anthMaxPreview = OutboundContextAssembler.Assemble(
            null, false, "Inspect", [], [],
            new ChatConnection("prev-an", "Claude", "claude-sonnet-4-5", "anthropic", ThinkingEffort: ThinkingEffort.ExtraHigh),
            [], false);
        using (var doc = JsonDocument.Parse(anthMaxPreview.SerializedPayloadPreview))
        {
            var th = doc.RootElement.GetProperty("thinking");
            Require(th.GetProperty("type").GetString() == "enabled" && th.GetProperty("budget_tokens").GetInt32() == 16000,
                $"Anthropic OutboundContextAssembler preview missing thinking.budget_tokens=16000: {anthMaxPreview.SerializedPayloadPreview}");
        }

        var anthOffPreview = OutboundContextAssembler.Assemble(
            null, false, "Inspect", [], [],
            new ChatConnection("prev-an-off", "Claude", "claude-sonnet-4-5", "anthropic", ThinkingEffort: ThinkingEffort.Off),
            [], false);
        using (var doc = JsonDocument.Parse(anthOffPreview.SerializedPayloadPreview))
        {
            Require(doc.RootElement.GetProperty("thinking").GetProperty("type").GetString() == "disabled",
                $"Anthropic Off OutboundContextAssembler preview missing thinking.type='disabled': {anthOffPreview.SerializedPayloadPreview}");
        }

        var gemOffProPreview = OutboundContextAssembler.Assemble(
            null, false, "Inspect", [], [],
            new ChatConnection("prev-gm", "Gemini", "gemini-2.5-pro", "gemini", ThinkingEffort: ThinkingEffort.Off),
            [], false);
        using (var doc = JsonDocument.Parse(gemOffProPreview.SerializedPayloadPreview))
        {
            int budget = doc.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32();
            Require(budget == 128,
                $"Gemini 2.5 Pro Off OutboundContextAssembler preview expected thinkingBudget=128, got {budget}.");
        }

        var dsHighPreview = OutboundContextAssembler.Assemble(
            null, false, "Inspect", [], [],
            new ChatConnection("prev-ds", "DeepSeek", "deepseek-reasoner", "deepseek", ThinkingEffort: ThinkingEffort.ExtraHigh),
            [], false);
        using (var doc = JsonDocument.Parse(dsHighPreview.SerializedPayloadPreview))
        {
            Require(doc.RootElement.GetProperty("reasoning_effort").GetString() == "high",
                $"DeepSeek OutboundContextAssembler preview missing reasoning_effort='high': {dsHighPreview.SerializedPayloadPreview}");
        }
    }

    private static async Task CheckCodexAppServerClientAndProviderAsync()
    {
        var workspaceDir = Directory.CreateTempSubdirectory("kittex-codex-ws-");
        try
        {
            // 1. Handshake, managed ChatGPT sign-in start/cancel/complete, account/read, paginated model/list, and rateLimits/read
            var transport1 = new ChannelCodexTestTransport();
            var observedLimits = new List<CodexRateLimitsSnapshot>();
            var serverTask1 = Task.Run(async () =>
            {
                // initialize
                using (var initDoc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(initDoc.RootElement.GetProperty("method").GetString() == "initialize", "Expected initialize request.");
                    long id = initDoc.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { userAgent = "codex-fixture/0.172.0", platformOs = "windows" }
                    }));
                }

                // initialized notification
                using (var initializedDoc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(initializedDoc.RootElement.GetProperty("method").GetString() == "initialized", "Expected initialized notification.");
                }

                // account/login/start
                using (var loginStartDoc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(loginStartDoc.RootElement.GetProperty("method").GetString() == "account/login/start", "Expected account/login/start.");
                    Require(loginStartDoc.RootElement.GetProperty("params").GetProperty("type").GetString() == "chatgpt", "Expected chatgpt login type.");
                    long id = loginStartDoc.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            type = "chatgpt",
                            loginId = "login-cancel-1",
                            authUrl = "https://auth.openai.com/oauth/authorize?client_id=codex-fixture"
                        }
                    }));
                }

                // account/login/cancel
                using (var cancelDoc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(cancelDoc.RootElement.GetProperty("method").GetString() == "account/login/cancel", "Expected account/login/cancel.");
                    Require(cancelDoc.RootElement.GetProperty("params").GetProperty("loginId").GetString() == "login-cancel-1", "Expected loginId on cancel.");
                    long id = cancelDoc.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new { id, result = new { status = "canceled" } }));
                }

                // Second account/login/start -> completes via notification
                using (var loginStart2Doc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    long id = loginStart2Doc.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            type = "chatgpt",
                            loginId = "login-ok-2",
                            authUrl = "https://auth.openai.com/oauth/authorize?client_id=codex-fixture-2"
                        }
                    }));
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        method = "account/login/completed",
                        @params = new { loginId = "login-ok-2", success = true, error = (string?)null }
                    }));
                }

                // InspectStatusAsync -> account/read, model/list (page 1 & 2), account/rateLimits/read
                using (var acctDoc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(acctDoc.RootElement.GetProperty("method").GetString() == "account/read", "Expected account/read.");
                    long id = acctDoc.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            requiresOpenaiAuth = true,
                            account = new
                            {
                                type = "chatgpt",
                                planType = "plus",
                                email = "plus-fixture@example.test",
                                workspaceName = (string?)null
                            }
                        }
                    }));
                }

                using (var modelsPage1 = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(modelsPage1.RootElement.GetProperty("method").GetString() == "model/list", "Expected model/list page 1.");
                    long id = modelsPage1.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            data = new[]
                            {
                                new
                                {
                                    id = "gpt-6.2-sol",
                                    model = "gpt-6.2-sol",
                                    displayName = "GPT-6.2-Sol",
                                    description = "Primary Codex model",
                                    isDefault = true,
                                    inputModalities = new[] { "text", "image" }
                                }
                            },
                            nextCursor = "page-2"
                        }
                    }));
                }

                using (var modelsPage2 = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(modelsPage2.RootElement.GetProperty("params").GetProperty("cursor").GetString() == "page-2", "Expected model/list page 2 cursor.");
                    long id = modelsPage2.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            data = new[]
                            {
                                new
                                {
                                    id = "gpt-6.1-terra",
                                    model = "gpt-6.1-terra",
                                    displayName = "GPT-6.1 Terra",
                                    description = "Fast Codex model",
                                    isDefault = false,
                                    inputModalities = new[] { "text" }
                                }
                            },
                            nextCursor = (string?)null
                        }
                    }));
                }

                using (var limitsDoc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(limitsDoc.RootElement.GetProperty("method").GetString() == "account/rateLimits/read", "Expected account/rateLimits/read.");
                    long id = limitsDoc.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            ordinaryUsageAllowed = true,
                            rateLimits = new
                            {
                                limitId = "codex",
                                planType = "plus",
                                primary = new { usedPercent = 12, windowDurationMins = 300, resetsAt = 1800000000L },
                                secondary = new { usedPercent = 4, windowDurationMins = 10080, resetsAt = 1800500000L },
                                spendControlReached = false
                            },
                            rateLimitResetCredits = new { availableCount = 2 }
                        }
                    }));
                }

                // Logout
                using (var logoutDoc = JsonDocument.Parse(await transport1.ReadClientLineAsync()))
                {
                    Require(logoutDoc.RootElement.GetProperty("method").GetString() == "account/logout", "Expected account/logout.");
                    long id = logoutDoc.RootElement.GetProperty("id").GetInt64();
                    transport1.SendServerLine(JsonSerializer.Serialize(new { id, result = new { } }));
                }
            });

            await using (var client1 = new CodexAppServerClient(transport1, rateLimitsObserver: observedLimits.Add))
            {
                await client1.InitializeAsync();
                Require(client1.ServerUserAgent == "codex-fixture/0.172.0", "ServerUserAgent was not captured from initialize.");

                var challenge1 = await client1.StartChatGptLoginAsync();
                Require(challenge1.LoginId == "login-cancel-1" && challenge1.AuthUrl.StartsWith("https://", StringComparison.Ordinal),
                    "StartChatGptLoginAsync did not return HTTPS auth URL and loginId.");
                await client1.CancelLoginAsync(challenge1.LoginId);

                var challenge2 = await client1.StartChatGptLoginAsync();
                var completed = await client1.WaitForLoginCompletionAsync(challenge2.LoginId);
                Require(completed.Success && completed.LoginId == "login-ok-2", "WaitForLoginCompletionAsync did not observe login completion.");

                var status = await client1.InspectStatusAsync();
                Require(status.Account.IsSignedIn && status.Account.IsChatGptSubscription, "Expected signed-in ChatGPT account.");
                Require(status.Account.FormatEntitlementBadge() == "ChatGPT Plus · Codex entitlement",
                    $"Unexpected Codex Plus entitlement badge: {status.Account.FormatEntitlementBadge()}");
                Require(status.Models.Count == 2 && status.Models[0].Model == "gpt-6.2-sol" && status.Models[0].SupportsImages && !status.Models[1].SupportsImages,
                    "Paginated Codex model/list was not parsed accurately.");
                Require(status.RateLimits is not null &&
                        !status.RateLimits.IsQuotaExhausted &&
                        status.RateLimits.FormatSummary() == "5h: 12% used · Weekly: 4% used · 2 reset credit(s)",
                    $"Unexpected Codex rate-limits summary: {status.RateLimits?.FormatSummary()}");
                Require(observedLimits.Count == 1, "Rate-limits observer did not fire on ReadRateLimitsAsync.");

                await client1.LogoutAsync();
            }

            await serverTask1;

            // 2. Work session turn with command + file approvals, attachments, prior history, streaming deltas, and token usage
            var transport2 = new ChannelCodexTestTransport();
            var recordedApprovals = new List<(CodexApprovalRequest Req, CodexApprovalDecision Dec)>();
            CodexAccountSnapshot? observedSessionAccount = null;
            CodexRateLimitsSnapshot? observedSessionLimits = null;

            var serverTask2 = Task.Run(async () =>
            {
                // account/read
                using (var acctDoc = JsonDocument.Parse(await transport2.ReadClientLineAsync()))
                {
                    long id = acctDoc.RootElement.GetProperty("id").GetInt64();
                    transport2.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            requiresOpenaiAuth = true,
                            account = new { type = "chatgpt", planType = "plus", email = "plus@example.test" }
                        }
                    }));
                }

                // account/rateLimits/read
                using (var limDoc = JsonDocument.Parse(await transport2.ReadClientLineAsync()))
                {
                    long id = limDoc.RootElement.GetProperty("id").GetInt64();
                    transport2.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            ordinaryUsageAllowed = true,
                            rateLimits = new
                            {
                                planType = "plus",
                                primary = new { usedPercent = 8, windowDurationMins = 300 },
                                secondary = new { usedPercent = 2, windowDurationMins = 10080 }
                            }
                        }
                    }));
                }

                // thread/start
                using (var threadStartDoc = JsonDocument.Parse(await transport2.ReadClientLineAsync()))
                {
                    var p = threadStartDoc.RootElement.GetProperty("params");
                    Require(p.GetProperty("model").GetString() == "gpt-6.1-terra", "thread/start did not forward model.");
                    Require(p.GetProperty("cwd").GetString() == Path.GetFullPath(workspaceDir.FullName), "thread/start did not forward workspace cwd.");
                    Require(p.GetProperty("sandbox").GetString() == "workspace-write", "thread/start did not choose workspace-write sandbox.");
                    Require((p.GetProperty("developerInstructions").GetString() ?? "").Contains("Earlier Anthropic context", StringComparison.Ordinal),
                        "thread/start did not include prior multi-provider conversation history.");
                    long id = threadStartDoc.RootElement.GetProperty("id").GetInt64();
                    transport2.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { thread = new { id = "thr_fixture_1" } }
                    }));
                }

                // turn/start
                using (var turnStartDoc = JsonDocument.Parse(await transport2.ReadClientLineAsync()))
                {
                    var p = turnStartDoc.RootElement.GetProperty("params");
                    Require(p.GetProperty("threadId").GetString() == "thr_fixture_1", "turn/start threadId mismatch.");
                    var inputArr = p.GetProperty("input");
                    Require(inputArr.GetArrayLength() == 2, "Expected text + inline image in turn/start input.");
                    Require((inputArr[0].GetProperty("text").GetString() ?? "").Contains("notes.txt", StringComparison.Ordinal),
                        "Text attachment was not included in turn/start text input.");
                    Require(inputArr[1].GetProperty("type").GetString() == "image", "Image attachment was not serialized as image input.");

                    long id = turnStartDoc.RootElement.GetProperty("id").GetInt64();
                    transport2.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { turn = new { id = "turn_fixture_1", status = "inProgress" } }
                    }));
                }

                // Server-to-client command execution approval request
                transport2.SendServerLine(JsonSerializer.Serialize(new
                {
                    id = 9001,
                    method = "item/commandExecution/requestApproval",
                    @params = new
                    {
                        kind = "command",
                        threadId = "thr_fixture_1",
                        turnId = "turn_fixture_1",
                        itemId = "item_cmd_1",
                        startedAtMs = 1796134000000L,
                        command = "git status --short",
                        cwd = workspaceDir.FullName,
                        reason = "Inspect workspace status"
                    }
                }));

                using (var cmdApprovalReply = JsonDocument.Parse(await transport2.ReadClientLineAsync()))
                {
                    Require(cmdApprovalReply.RootElement.GetProperty("id").GetInt64() == 9001, "Expected response to server request 9001.");
                    Require(cmdApprovalReply.RootElement.GetProperty("result").GetProperty("decision").GetString() == "accept",
                        "Expected command approval decision 'accept'.");
                }

                // Server-to-client file change approval request (declined)
                transport2.SendServerLine(JsonSerializer.Serialize(new
                {
                    id = "req-file-2",
                    method = "item/fileChange/requestApproval",
                    @params = new
                    {
                        threadId = "thr_fixture_1",
                        turnId = "turn_fixture_1",
                        itemId = "item_patch_1",
                        startedAtMs = 1796134001000L,
                        reason = "Write outside default scratch",
                        grantRoot = workspaceDir.FullName
                    }
                }));

                using (var fileApprovalReply = JsonDocument.Parse(await transport2.ReadClientLineAsync()))
                {
                    Require(fileApprovalReply.RootElement.GetProperty("id").GetString() == "req-file-2", "Expected response to string server request ID.");
                    Require(fileApprovalReply.RootElement.GetProperty("result").GetProperty("decision").GetString() == "decline",
                        "Expected file change decision 'decline'.");
                }

                // Live rate-limit update notification + agent message deltas + token usage + turn/completed
                transport2.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "account/rateLimits/updated",
                    @params = new
                    {
                        ordinaryUsageAllowed = true,
                        rateLimits = new
                        {
                            planType = "plus",
                            primary = new { usedPercent = 15, windowDurationMins = 300 },
                            secondary = new { usedPercent = 3, windowDurationMins = 10080 }
                        }
                    }
                }));
                transport2.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "item/agentMessage/delta",
                    @params = new { threadId = "thr_fixture_1", turnId = "turn_fixture_1", itemId = "msg_1", delta = "Checked workspace: " }
                }));
                transport2.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "item/agentMessage/delta",
                    @params = new { threadId = "thr_fixture_1", turnId = "turn_fixture_1", itemId = "msg_1", delta = "clean tree." }
                }));
                transport2.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "thread/tokenUsage/updated",
                    @params = new
                    {
                        threadId = "thr_fixture_1",
                        turnId = "turn_fixture_1",
                        tokenUsage = new
                        {
                            last = new { inputTokens = 142, outputTokens = 29 }
                        }
                    }
                }));
                transport2.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "turn/completed",
                    @params = new
                    {
                        threadId = "thr_fixture_1",
                        turn = new { id = "turn_fixture_1", status = "completed", items = Array.Empty<object>(), error = (object?)null }
                    }
                }));
            });

            Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>> approvalCallback = (req, _) =>
                Task.FromResult(req.Kind == CodexApprovalKind.CommandExecution
                    ? CodexApprovalDecision.Accept
                    : CodexApprovalDecision.Decline);

            var codexConn = new ChatConnection(
                "conn-codex-plus",
                "Personal Plus",
                "gpt-6.1-terra",
                "codex",
                AccessKind: ConnectionAccessKind.SubscriptionSession,
                BillingKind: BillingProfileKind.PersonalSubscription);

            var provider2 = new CodexChatProvider(
                workingDirectory: workspaceDir.FullName,
                approvalPolicy: "untrusted",
                approvalHandler: approvalCallback,
                onSessionMetadata: (acct, limits) =>
                {
                    observedSessionAccount = acct;
                    observedSessionLimits = limits;
                },
                onApprovalResolved: (req, dec) => recordedApprovals.Add((req, dec)),
                customClientFactory: _ => Task.FromResult(new CodexAppServerClient(
                    transport2,
                    approvalCallback,
                    limits =>
                    {
                        if (observedSessionAccount is not null)
                            observedSessionLimits = limits;
                    })));

            var textAtt = ChatAttachment.CreateInline("att-txt", "notes.txt", "text/plain", ChatAttachmentKind.Text, "alpha=1"u8.ToArray());
            var imgAtt = ChatAttachment.CreateInline("att-png", "shot.png", "image/png", ChatAttachmentKind.Image, ValidPng);
            var history = new[]
            {
                new ChatTurn("u-1", "user", "Summarize architecture", "c-anth", "claude-haiku-5-5", "complete", "anthropic"),
                new ChatTurn("a-1", "assistant", "Earlier Anthropic context", "c-anth", "claude-haiku-5-5", "complete", "anthropic"),
                new ChatTurn("u-2", "user", "Check workspace status", codexConn.Id, codexConn.Model, "complete", "codex", Attachments: [textAtt, imgAtt])
            };

            var sb = new StringBuilder();
            TokenUsage? finalUsage = null;
            await foreach (var ev in provider2.StreamAsync(codexConn, history))
            {
                sb.Append(ev.Delta);
                if (ev.Usage is not null)
                    finalUsage = ev.Usage;
            }

            await serverTask2;

            string fullStreamed = sb.ToString();
            Require(fullStreamed.Contains("Checked workspace: clean tree.", StringComparison.Ordinal),
                $"Expected Codex streamed deltas, got: {fullStreamed}");
            Require(fullStreamed.Contains("[Codex approval · command approved once: git status --short]", StringComparison.Ordinal),
                "Expected approved command audit line in Codex Work session output.");
            Require(fullStreamed.Contains("[Codex approval · file change declined:", StringComparison.Ordinal),
                "Expected declined file-change audit line in Codex Work session output.");
            Require(recordedApprovals.Count == 2, "Expected 2 recorded approval callbacks.");
            Require(finalUsage == new TokenUsage(142, 29), $"Expected TokenUsage(142, 29), got {finalUsage}.");
            Require(observedSessionAccount?.FormatEntitlementBadge() == "ChatGPT Plus · Codex entitlement",
                "Session metadata did not surface ChatGPT Plus Codex entitlement.");
            Require(observedSessionLimits?.FormatSummary() == "5h: 15% used · Weekly: 3% used",
                $"Live rateLimits/updated notification was not surfaced: {observedSessionLimits?.FormatSummary()}");

            // 3. Cancellation sends turn/interrupt, and subscription quota exhaustion throws QuotaExhausted
            var transportInterrupt = new ChannelCodexTestTransport();
            bool sawTurnInterrupt = false;
            var interruptServerTask = Task.Run(async () =>
            {
                using (var acct = JsonDocument.Parse(await transportInterrupt.ReadClientLineAsync()))
                {
                    long id = acct.RootElement.GetProperty("id").GetInt64();
                    transportInterrupt.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus" } }
                    }));
                }
                using (var lim = JsonDocument.Parse(await transportInterrupt.ReadClientLineAsync()))
                {
                    long id = lim.RootElement.GetProperty("id").GetInt64();
                    transportInterrupt.SendServerLine(JsonSerializer.Serialize(new { id, result = new { ordinaryUsageAllowed = true } }));
                }
                using (var ts = JsonDocument.Parse(await transportInterrupt.ReadClientLineAsync()))
                {
                    long id = ts.RootElement.GetProperty("id").GetInt64();
                    transportInterrupt.SendServerLine(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "thr_int" } } }));
                }
                using (var trn = JsonDocument.Parse(await transportInterrupt.ReadClientLineAsync()))
                {
                    long id = trn.RootElement.GetProperty("id").GetInt64();
                    transportInterrupt.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { turn = new { id = "turn_int", status = "inProgress" } }
                    }));
                }

                transportInterrupt.SendServerLine(JsonSerializer.Serialize(new
                {
                    method = "item/agentMessage/delta",
                    @params = new { threadId = "thr_int", turnId = "turn_int", itemId = "m1", delta = "Partial..." }
                }));

                using (var interruptDoc = JsonDocument.Parse(await transportInterrupt.ReadClientLineAsync()))
                {
                    sawTurnInterrupt = interruptDoc.RootElement.GetProperty("method").GetString() == "turn/interrupt" &&
                                       interruptDoc.RootElement.GetProperty("params").GetProperty("turnId").GetString() == "turn_int";
                    long id = interruptDoc.RootElement.GetProperty("id").GetInt64();
                    transportInterrupt.SendServerLine(JsonSerializer.Serialize(new { id, result = new { } }));
                }
            });

            using var cancelCts = new CancellationTokenSource();
            var interruptProvider = new CodexChatProvider(
                customClientFactory: _ => Task.FromResult(new CodexAppServerClient(transportInterrupt)));
            bool cancelledCleanly = false;
            try
            {
                await foreach (var chunk in interruptProvider.StreamAsync(
                                   codexConn,
                                   [new ChatTurn("u-int", "user", "Long task", codexConn.Id, codexConn.Model, "complete", "codex")],
                                   cancelCts.Token))
                {
                    if (chunk.Delta.Contains("Partial", StringComparison.Ordinal))
                        cancelCts.Cancel();
                }
            }
            catch (OperationCanceledException)
            {
                cancelledCleanly = true;
            }

            await interruptServerTask;
            Require(cancelledCleanly && sawTurnInterrupt, "Cancelling a Codex stream did not send turn/interrupt.");

            // 4. Quota exhaustion blocks before turn start with ProviderErrorKind.QuotaExhausted
            var transportExhausted = new ChannelCodexTestTransport();
            var exhaustedServerTask = Task.Run(async () =>
            {
                using (var acct = JsonDocument.Parse(await transportExhausted.ReadClientLineAsync()))
                {
                    long id = acct.RootElement.GetProperty("id").GetInt64();
                    transportExhausted.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus" } }
                    }));
                }
                using (var lim = JsonDocument.Parse(await transportExhausted.ReadClientLineAsync()))
                {
                    long id = lim.RootElement.GetProperty("id").GetInt64();
                    transportExhausted.SendServerLine(JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            ordinaryUsageAllowed = false,
                            rateLimits = new
                            {
                                planType = "plus",
                                primary = new { usedPercent = 100, windowDurationMins = 300 }
                            }
                        }
                    }));
                }
            });

            var exhaustedProvider = new CodexChatProvider(
                customClientFactory: _ => Task.FromResult(new CodexAppServerClient(transportExhausted)));

            await RequireProviderErrorAsync(async () =>
            {
                await foreach (var _ in exhaustedProvider.StreamAsync(
                                   codexConn,
                                   [new ChatTurn("u-q", "user", SecretPrompt, codexConn.Id, codexConn.Model, "complete", "codex")]))
                {
                }
            }, ProviderErrorKind.QuotaExhausted);

            await exhaustedServerTask;
        }
        finally
        {
            workspaceDir.Delete(recursive: true);
        }
    }

    private sealed class ChannelCodexTestTransport : ICodexRpcTransport
    {
        private readonly System.Threading.Channels.Channel<string> _clientToServer =
            System.Threading.Channels.Channel.CreateUnbounded<string>();
        private readonly System.Threading.Channels.Channel<string> _serverToClient =
            System.Threading.Channels.Channel.CreateUnbounded<string>();

        public Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
        {
            _clientToServer.Writer.TryWrite(jsonLine);
            return Task.CompletedTask;
        }

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return await _serverToClient.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
                return null;
            }
        }

        public async Task<string> ReadClientLineAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await _clientToServer.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }

        public void SendServerLine(string jsonLine) =>
            _serverToClient.Writer.TryWrite(jsonLine);

        public string GetDiagnosticTail() => "";

        public ValueTask DisposeAsync()
        {
            _clientToServer.Writer.TryComplete();
            _serverToClient.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static void RequireOriginMismatch(Action action)
    {
        try
        {
            action();
            throw new Exception("Expected OriginMismatch ProviderException.");
        }
        catch (ProviderException error)
        {
            Require(error.Kind == ProviderErrorKind.OriginMismatch,
                $"Expected OriginMismatch, received {error.Kind}.");
            RequireRedacted(error);
        }
    }

    private static async Task RequireProviderErrorAsync(Func<Task> action, ProviderErrorKind expected)
    {
        try
        {
            await action();
            throw new Exception($"Expected provider error {expected}.");
        }
        catch (ProviderServiceException error)
        {
            Require(error.Kind == expected, $"Expected provider error {expected}, received {error.Kind}.");
            RequireRedacted(error);
        }
    }

    private static void RequireRedacted(Exception error)
    {
        string text = error.ToString();
        Require(!text.Contains(SecretApiKey, StringComparison.Ordinal) &&
            !text.Contains(SecretPrompt, StringComparison.Ordinal),
            "Exception leaked API key or user prompt text.");
    }

    private static void Require(bool condition, string message) => OpenAiChecks.Require(condition, message);

    private sealed class OneByteReadStream(string payload) : MemoryStream(Encoding.UTF8.GetBytes(payload))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    private sealed class MockProcessRunner(
        Func<string, IReadOnlyList<string>, ProcessExecutionResult> handler) : IProcessRunner
    {
        public Task<ProcessExecutionResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(executable, arguments));
        }
    }

    internal sealed record LoopbackRecordedRequest(
        string Method,
        string PathAndQuery,
        IReadOnlyDictionary<string, string> Headers,
        string Body);

    internal sealed record LoopbackHttpResponse(
        int StatusCode,
        string ReasonPhrase,
        string ContentType,
        byte[] BodyBytes,
        IEnumerable<KeyValuePair<string, string>>? ExtraHeaders = null,
        int ChunkWriteSize = 0)
    {
        public static LoopbackHttpResponse Json(int statusCode, string json) => new(
            statusCode,
            ReasonFor(statusCode),
            "application/json",
            Encoding.UTF8.GetBytes(json));

        public static LoopbackHttpResponse Sse(string ssePayload, int chunkWriteSize = 0) => new(
            200,
            "OK",
            "text/event-stream",
            Encoding.UTF8.GetBytes(ssePayload),
            ChunkWriteSize: chunkWriteSize);

        public static LoopbackHttpResponse Redirect(int statusCode, params string[] locations) => new(
            statusCode,
            ReasonFor(statusCode),
            "application/json",
            "{}"u8.ToArray(),
            locations.Select(loc => new KeyValuePair<string, string>("Location", loc)).ToArray());

        private static string ReasonFor(int statusCode) => statusCode switch
        {
            200 => "OK",
            301 => "Moved Permanently",
            302 => "Found",
            307 => "Temporary Redirect",
            308 => "Permanent Redirect",
            400 => "Bad Request",
            401 => "Unauthorized",
            402 => "Payment Required",
            403 => "Forbidden",
            404 => "Not Found",
            429 => "Too Many Requests",
            _ => "Response"
        };
    }

    internal sealed class LoopbackHttpTestServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<LoopbackRecordedRequest, LoopbackHttpResponse> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<LoopbackRecordedRequest> _requests = new();
        private readonly ConcurrentBag<Task> _clientTasks = [];
        private readonly Task _acceptLoop;

        public LoopbackHttpTestServer(Func<LoopbackRecordedRequest, LoopbackHttpResponse> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Origin = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}");
            BaseUrl = Origin;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }
        public string Origin { get; }
        public string BaseUrl { get; }
        public IReadOnlyCollection<LoopbackRecordedRequest> ReceivedRequests => _requests;

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (_cts.IsCancellationRequested)
                {
                    break;
                }

                _clientTasks.Add(Task.Run(() => HandleClientAsync(client, _cts.Token)));
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    var request = await ReadHttpRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                    if (request is null)
                        return;

                    _requests.Enqueue(request);
                    var response = _handler(request);
                    await WriteHttpResponseAsync(stream, response, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
            }
        }

        private static async Task<LoopbackRecordedRequest?> ReadHttpRequestAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            var raw = new List<byte>(1024);
            var buffer = new byte[1024];
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    return null;

                for (int i = 0; i < read; i++)
                    raw.Add(buffer[i]);

                headerEnd = FindHeaderDelimiter(raw);
                if (raw.Count > 256 * 1024)
                    throw new InvalidOperationException("Loopback test request header exceeded limit.");
            }

            string headerText = Encoding.ASCII.GetString(raw.GetRange(0, headerEnd).ToArray());
            string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
            string[] requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            string method = requestLine[0];
            string target = requestLine.Length > 1 ? requestLine[1] : "/";

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string key = lines[i][..colon].Trim();
                    string val = lines[i][(colon + 1)..].Trim();
                    headers[key] = val;
                }
            }

            int bodyOffset = headerEnd + 4;
            int alreadyBuffered = raw.Count - bodyOffset;
            byte[] bodyBytes = [];

            if (headers.TryGetValue("Content-Length", out var clText) &&
                int.TryParse(clText, NumberStyles.None, CultureInfo.InvariantCulture, out int contentLength) &&
                contentLength > 0)
            {
                bodyBytes = new byte[contentLength];
                int copied = Math.Min(alreadyBuffered, contentLength);
                if (copied > 0)
                    raw.CopyTo(bodyOffset, bodyBytes, 0, copied);

                int offset = copied;
                while (offset < contentLength)
                {
                    int read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;
                    offset += read;
                }
            }
            else if (headers.TryGetValue("Transfer-Encoding", out var te) &&
                     te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                bodyBytes = await ReadChunkedBodyAsync(raw, bodyOffset, stream, cancellationToken).ConfigureAwait(false);
            }

            return new LoopbackRecordedRequest(method, target, headers, Encoding.UTF8.GetString(bodyBytes));
        }

        private static async Task<byte[]> ReadChunkedBodyAsync(
            List<byte> buffered,
            int offset,
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            using var decoded = new MemoryStream();
            var temp = new byte[1024];

            async ValueTask EnsureBufferedAsync(int neededIndex)
            {
                while (buffered.Count <= neededIndex)
                {
                    int n = await stream.ReadAsync(temp, cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                        throw new EndOfStreamException();
                    for (int i = 0; i < n; i++)
                        buffered.Add(temp[i]);
                }
            }

            while (true)
            {
                var lineBytes = new List<byte>();
                while (true)
                {
                    await EnsureBufferedAsync(offset).ConfigureAwait(false);
                    byte b = buffered[offset++];
                    if (b == (byte)'\r')
                    {
                        await EnsureBufferedAsync(offset).ConfigureAwait(false);
                        if (buffered[offset] == (byte)'\n')
                        {
                            offset++;
                            break;
                        }
                    }

                    lineBytes.Add(b);
                }

                string sizeText = Encoding.ASCII.GetString(lineBytes.ToArray()).Split(';')[0].Trim();
                int chunkSize = int.Parse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (chunkSize == 0)
                    break;

                await EnsureBufferedAsync(offset + chunkSize + 1).ConfigureAwait(false);
                for (int i = 0; i < chunkSize; i++)
                    decoded.WriteByte(buffered[offset + i]);
                offset += chunkSize + 2; // skip trailing CRLF
            }

            return decoded.ToArray();
        }

        private static int FindHeaderDelimiter(List<byte> bytes)
        {
            for (int i = 0; i <= bytes.Count - 4; i++)
            {
                if (bytes[i] == (byte)'\r' &&
                    bytes[i + 1] == (byte)'\n' &&
                    bytes[i + 2] == (byte)'\r' &&
                    bytes[i + 3] == (byte)'\n')
                {
                    return i;
                }
            }

            return -1;
        }

        private static async Task WriteHttpResponseAsync(
            NetworkStream stream,
            LoopbackHttpResponse response,
            CancellationToken cancellationToken)
        {
            var headerBuilder = new StringBuilder();
            headerBuilder.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {response.StatusCode} {response.ReasonPhrase}\r\n");
            headerBuilder.Append(CultureInfo.InvariantCulture, $"Content-Type: {response.ContentType}\r\n");
            headerBuilder.Append("Connection: close\r\n");
            if (!string.Equals(response.ContentType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                headerBuilder.Append(CultureInfo.InvariantCulture, $"Content-Length: {response.BodyBytes.Length}\r\n");

            if (response.ExtraHeaders is not null)
            {
                foreach (var (key, value) in response.ExtraHeaders)
                    headerBuilder.Append(CultureInfo.InvariantCulture, $"{key}: {value}\r\n");
            }

            headerBuilder.Append("\r\n");
            byte[] headerBytes = Encoding.ASCII.GetBytes(headerBuilder.ToString());
            await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);

            if (response.ChunkWriteSize > 0)
            {
                for (int offset = 0; offset < response.BodyBytes.Length; offset += response.ChunkWriteSize)
                {
                    int count = Math.Min(response.ChunkWriteSize, response.BodyBytes.Length - offset);
                    await stream.WriteAsync(response.BodyBytes.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            else if (response.BodyBytes.Length > 0)
            {
                await stream.WriteAsync(response.BodyBytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            try
            {
                await Task.WhenAll(_clientTasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            _cts.Dispose();
        }
    }
}
