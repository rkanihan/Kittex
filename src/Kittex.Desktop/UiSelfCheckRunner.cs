using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Kittex.Core;
using Microsoft.Data.Sqlite;

namespace Kittex.Desktop;

internal static class UiSelfCheckRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static string _currentPhase = "startup";

    public static int Run(string[] args)
    {
        Console.OutputEncoding = Utf8NoBom;

        string? customScratchRoot = null;
        string? snapshotDir = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (i + 1 < args.Length &&
                (string.Equals(args[i], "--scratch-dir", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(args[i], "--profile-dir", StringComparison.OrdinalIgnoreCase)))
            {
                customScratchRoot = args[i + 1];
            }
            else if (i + 1 < args.Length &&
                     (string.Equals(args[i], "--ui-snapshot-dir", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(args[i], "--snapshot-dir", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(args[i], "--export-visual-audit", StringComparison.OrdinalIgnoreCase)))
            {
                snapshotDir = Path.GetFullPath(args[i + 1]);
            }
            else if (args[i].StartsWith("--ui-snapshot-dir=", StringComparison.OrdinalIgnoreCase))
            {
                snapshotDir = Path.GetFullPath(args[i]["--ui-snapshot-dir=".Length..]);
            }
            else if (args[i].StartsWith("--snapshot-dir=", StringComparison.OrdinalIgnoreCase))
            {
                snapshotDir = Path.GetFullPath(args[i]["--snapshot-dir=".Length..]);
            }
            else if (args[i].StartsWith("--export-visual-audit=", StringComparison.OrdinalIgnoreCase))
            {
                snapshotDir = Path.GetFullPath(args[i]["--export-visual-audit=".Length..]);
            }
        }

        if (string.IsNullOrWhiteSpace(snapshotDir) &&
            Environment.GetEnvironmentVariable("KITTEX_SELF_CHECK_SNAPSHOT_DIR") is { Length: > 0 } envSnapshotDir)
        {
            snapshotDir = Path.GetFullPath(envSnapshotDir);
        }

        string baseScratch = !string.IsNullOrWhiteSpace(customScratchRoot)
            ? Path.GetFullPath(customScratchRoot)
            : Environment.GetEnvironmentVariable("KITTEX_SELF_CHECK_TMP") is { Length: > 0 } envTmp
                ? Path.GetFullPath(envTmp)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kittex-SelfCheck-Tmp");

        string runDir = Path.Combine(baseScratch, "run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);

        try
        {
            if (Avalonia.Application.Current is null)
                Program.BuildAvaloniaApp().SetupWithoutStarting();

            int watchdogSeconds = string.IsNullOrWhiteSpace(snapshotDir) ? 45 : 90;
            using var hardWatchdog = new System.Threading.Timer(_ =>
            {
                string stalledPhase = Volatile.Read(ref _currentPhase);
                string msg = $"UiSelfCheckRunner watchdog expired after {watchdogSeconds}s in phase '{stalledPhase}'.";
                try
                {
                    Console.Error.WriteLine(msg);
                    Console.Error.Flush();
                    Console.Out.WriteLine(JsonSerializer.Serialize(new
                    {
                        ok = false,
                        error = msg,
                        exceptionType = nameof(TimeoutException)
                    }));
                    Console.Out.Flush();
                }
                catch
                {
                }
                Environment.Exit(2);
            }, null, TimeSpan.FromSeconds(watchdogSeconds), Timeout.InfiniteTimeSpan);

            using var loopCts = new CancellationTokenSource(TimeSpan.FromSeconds(watchdogSeconds + 5));
            Exception? capturedError = null;
            int checksPassed = 0;
            var timingsMs = new Dictionary<string, long>(StringComparer.Ordinal);
            bool finished = false;

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    checksPassed = await ExecuteChecksAsync(runDir, snapshotDir, timingsMs);
                    finished = true;
                }
                catch (Exception ex)
                {
                    capturedError = ex;
                    finished = true;
                }
                finally
                {
                    loopCts.Cancel();
                }
            });

            try
            {
                Dispatcher.UIThread.MainLoop(loopCts.Token);
            }
            catch (OperationCanceledException)
            {
            }

            if (capturedError is not null)
                throw capturedError;
            if (!finished)
                throw new TimeoutException("Desktop UI self-check timed out waiting for Avalonia dispatcher loop.");

            string json = JsonSerializer.Serialize(new
            {
                ok = true,
                checksPassed,
                snapshotDir,
                timingsMs
            });
            Console.Out.WriteLine(json);
            Console.Out.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            string json = JsonSerializer.Serialize(new
            {
                ok = false,
                error = ex.Message,
                exceptionType = ex.GetType().Name
            });
            Console.Out.WriteLine(json);
            Console.Out.Flush();
            return 1;
        }
        finally
        {
            TryCleanupDirectory(runDir);
            TryRemoveEmptyDirectory(baseScratch);
        }
    }

    private static async Task<int> ExecuteChecksAsync(
        string runDir,
        string? snapshotDir = null,
        Dictionary<string, long>? timingsMs = null)
    {
        var swPhase = Stopwatch.StartNew();
        int passed = 0;

        // ==================== Milestone 9 R1–R4 Remediation, Visual Polish, Multi-Width/Multi-DPI Audit & A11y Self-Checks (14a–14e) ====================
        // Run first while only 1 MainWindow exists in-process so HighContrast ThemeVariant switching stays instantaneous.
        Volatile.Write(ref _currentPhase, "s14_m9");
        passed += await ExecuteM9VisualPolishAndAuditChecksAsync(runDir, snapshotDir);
        if (timingsMs is not null) { timingsMs["s14_m9"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        // ==================== Milestone 10 Encrypted Remote Session Viewer, Pairing, Themes & Strict Isolation Self-Checks (15a–15d) ====================
        Volatile.Write(ref _currentPhase, "s15_m10");
        passed += await ExecuteM10RemoteControlUiChecksAsync(runDir, snapshotDir);
        if (timingsMs is not null) { timingsMs["s15_m10"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        Volatile.Write(ref _currentPhase, "s1_core_m5");
        string profileDir = Path.Combine(runDir, "profile");
        string wsAlphaDir = Path.Combine(runDir, "ws-alpha");
        string wsBetaDir = Path.Combine(runDir, "ws-beta");
        string externalDir = Path.Combine(runDir, "external-files");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsAlphaDir);
        Directory.CreateDirectory(wsBetaDir);
        Directory.CreateDirectory(externalDir);

        // 1. Verify real Win32 DPAPI isolated vault (CryptProtectData / CryptUnprotectData)
        var vault = new DpapiIsolatedCredentialStore(profileDir);
        const string dpapiCanarySecret = "sk-ui-selfcheck-dpapi-canary-847291";
        vault.SaveKey("conn-openai-work", dpapiCanarySecret);
        vault.SaveKey("conn-compatible-local", "sk-compat-local-token");
        Require(File.Exists(vault.VaultPath), "DPAPI test-vault.bin was not created.");
        byte[] rawVaultBytes = await File.ReadAllBytesAsync(vault.VaultPath);
        Require(!ContainsBytes(rawVaultBytes, Encoding.UTF8.GetBytes(dpapiCanarySecret)),
            "DPAPI vault leaked plaintext UTF-8 secret bytes.");
        Require(!ContainsBytes(rawVaultBytes, Encoding.Unicode.GetBytes(dpapiCanarySecret)),
            "DPAPI vault leaked plaintext UTF-16LE secret bytes.");
        Require(vault.HasKey("conn-openai-work") && vault.ReadKey("conn-openai-work") == dpapiCanarySecret,
            "DPAPI vault failed round-trip decryption.");
        passed++;

        // Seed sample workspace & external files (1x1 PNG, 2x2 24-bit BMP, UTF-8 text)
        string alphaNotesPath = Path.Combine(wsAlphaDir, "notes.md");
        await File.WriteAllTextAsync(alphaNotesPath, "# AlphaHeading\nThis file contains uniqueftskeyword for scoped search.\n", Utf8NoBom);
        string alphaPngPath = Path.Combine(wsAlphaDir, "pixel.png");
        await File.WriteAllBytesAsync(alphaPngPath, CreateSamplePngBytes());
        string alphaBmpPath = Path.Combine(wsAlphaDir, "diagram.bmp");
        await File.WriteAllBytesAsync(alphaBmpPath, CreateSampleBmpBytes());

        string betaNotesPath = Path.Combine(wsBetaDir, "beta-readme.md");
        await File.WriteAllTextAsync(betaNotesPath, "# Beta workspace notes\nScoped exclusively to Beta.\n", Utf8NoBom);

        string externalDocPath = Path.Combine(externalDir, "external-spec.txt");
        await File.WriteAllTextAsync(externalDocPath, "Initial external specification v1 content.", Utf8NoBom);
        string sharedOriginalPath = Path.Combine(externalDir, "shared-handbook.md");
        await File.WriteAllTextAsync(sharedOriginalPath, "Reusable engineering handbook shared across projects.", Utf8NoBom);

        var fixtureHandler = new SelfCheckLoopbackHandler();
        ProcessStartInfo? capturedRevealPsi = null;
        var switchPreviews = new List<DestinationSwitchPreview>();
        bool approveNextSwitch = false;

        var window = new MainWindow(
            fixtureHandler,
            vault,
            profileDir,
            customRevealLauncher: psi => capturedRevealPsi = psi);
        bool firstWindowDisposed = false;
        string projAlphaId = "";
        string codexApprovalTaskId = "";
        string acceptanceTaskId = "";
        string acceptanceStep1Id = "";
        string acceptanceCrashLandedStepId = "";
        string acceptanceStep2Id = "";

        try
        {
            await window.InitializeForSelfCheckAsync(preview =>
            {
                switchPreviews.Add(preview);
                return Task.FromResult(approveNextSwitch);
            });

            // 2. Verify baseline accessibility contract (Composer AutomationProperties.Name == "Message") & lazy subsystem startup (m9-launch, m9-idle, m10-remote-viewer-ui)
            Require(!window.IsAutomationRuntimeInitialized &&
                    !window.IsConnectorRuntimeInitialized &&
                    !window.IsDocumentWorkerInitialized &&
                    !window.IsWorkRunnerInitialized &&
                    !window.IsActiveControlOverlayInitialized,
                "Optional M6/M7/M8/Work runtimes eagerly initialized on empty Chat startup instead of staying lazy.");
            Require(window.CustomRemoteControlPortForSelfCheck is null &&
                    window.RemoteControlHostForSelfCheck is { AreSessionStoresInitialized: false } &&
                    window.RemoteControlServerForSelfCheck is { State: RemoteServerLifecycleState.Listening or RemoteServerLifecycleState.PortInUse },
                $"Default MainWindow startup violated M10 lazy session store or Phase 2 listener contract (host={window.RemoteControlHostForSelfCheck?.AreSessionStoresInitialized}, serverState={window.RemoteControlServerForSelfCheck?.State}).");
            Require(AutomationProperties.GetName(window.Composer) == "Message",
                "Composer lost AutomationProperties.Name='Message' required by Measure-ChatBaseline.ps1.");
            Require(window.Composer.IsEnabled, "Composer was not enabled after profile initialization.");
            passed++;

            // 3. Seed all 8 provider connections & verify route badges + destination labels + overlap switch guard
            var (codexConn, openaiWorkConn, compatConn) = await window.RunInStoresForSelfCheckAsync((chat, unusedWs) =>
            {
                _ = unusedWs;
                var cOpenAi = chat.SaveConnection(new ChatConnection(
                    "conn-openai-work", "Work OpenAI", "gpt-5", "openai",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.WorkApi));
                chat.SaveConnection(new ChatConnection(
                    "conn-anthropic", "Work Anthropic", "claude-sonnet-4-20250514", "anthropic",
                    WorkspaceId: "ws-eng",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.WorkApi));
                chat.SaveConnection(new ChatConnection(
                    "conn-gemini", "Gemini Dev", "gemini-2.5-pro", "gemini",
                    WorkspaceId: "gcp-proj-42",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.PersonalApi,
                    AccountTier: "paid"));
                chat.SaveConnection(new ChatConnection(
                    "conn-deepseek", "DeepSeek Account", "deepseek-chat", "deepseek",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.PersonalApi));
                chat.SaveConnection(new ChatConnection(
                    "conn-grok", "xAI Grok", "grok-3", "grok",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.WorkApi));
                var cCompat = chat.SaveConnection(new ChatConnection(
                    "conn-compatible-local", "Local Compatible", "qwen2.5-vl", "compatible",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.LocalEndpoint,
                    EndpointOrigin: "http://127.0.0.1:11434",
                    EndpointBaseUrl: "http://127.0.0.1:11434/v1",
                    Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: true, Attachments: true, Tools: true, Citations: false, Audio: false)));
                var cCodex = chat.SaveConnection(new ChatConnection(
                    "conn-codex-plus", "Personal Plus", "gpt-5-codex", "codex",
                    AccessKind: ConnectionAccessKind.SubscriptionSession,
                    BillingKind: BillingProfileKind.PersonalSubscription));
                chat.SaveConnection(new ChatConnection(
                    "conn-claude-max", "Claude Max", "claude-code", "claude-code",
                    AccessKind: ConnectionAccessKind.ExternalHandoff,
                    BillingKind: BillingProfileKind.PersonalSubscription));
                return (cCodex, cOpenAi, cCompat);
            });

            await window.LoadConnectionsAsync();
            Require(window.AllMenuConnectionsForSelfCheck.Count == 9,
                $"Expected 9 menu connections (demo + 8 routes), got {window.AllMenuConnectionsForSelfCheck.Count}.");

            var pickerNames = window.AllMenuConnectionsForSelfCheck
                .Select(MainWindow.AccountLabel)
                .ToArray();
            Require(pickerNames.Any(n => n.Contains("Native chat", StringComparison.Ordinal)), "Missing 'Native chat' route badge in composer model menu.");
            Require(pickerNames.Any(n => n.Contains("Subscription session", StringComparison.Ordinal)), "Missing 'Subscription session' route badge in composer model menu.");
            Require(pickerNames.Any(n => n.Contains("External handoff", StringComparison.Ordinal)), "Missing 'External handoff' route badge in composer model menu.");
            passed++;

            // Select PersonalSubscription (Codex), then test blocked & approved switch to WorkApi (OpenAI)
            bool codexSelected = await window.ApplyConnectionSelectionAsync(window.SelectedConnection, codexConn);
            Require(codexSelected && window.SelectedConnection.Id == codexConn.Id, "Failed to select Codex connection.");
            Require((window.ComposerRouteStatusLabel.Text ?? "").Contains(DestinationSwitchInspector.FormatDataDestinationLabel(codexConn), StringComparison.Ordinal),
                "ComposerRouteStatusLabel did not display Codex data destination label.");
            Require(window.ClientStatusButton.IsVisible, "ClientStatusButton was not visible for Codex route.");

            approveNextSwitch = false;
            bool rejectedSwitch = await window.ApplyConnectionSelectionAsync(codexConn, openaiWorkConn);
            Require(!rejectedSwitch && window.SelectedConnection.Id == codexConn.Id && switchPreviews.Count == 1 && switchPreviews[0].RequiresExplicitConfirmation,
                "Switching PersonalSubscription -> WorkApi did not enforce explicit confirmation and revert on cancel.");

            approveNextSwitch = true;
            bool approvedSwitch = await window.ApplyConnectionSelectionAsync(codexConn, openaiWorkConn);
            Require(approvedSwitch && window.SelectedConnection.Id == openaiWorkConn.Id,
                "Approved switch to WorkApi did not update SelectedConnection.");
            Require((window.ComposerRouteStatusLabel.Text ?? "").Contains(DestinationSwitchInspector.FormatDataDestinationLabel(openaiWorkConn), StringComparison.Ordinal),
                "ComposerRouteStatusLabel did not update to WorkApi data destination label.");
            passed++;

            // 4. Projects, file-as-root guard, external client workspace preservation, scoped threads & drafts
            bool caughtFileAsRoot = false;
            try
            {
                ProviderRoutingHelper.ValidateProjectRootNotFile(alphaNotesPath);
            }
            catch (WorkspaceException ex) when (ex.ErrorCode == "not_a_directory")
            {
                caughtFileAsRoot = true;
            }
            Require(caughtFileAsRoot, "ValidateProjectRootNotFile did not reject a file path with not_a_directory.");

            var projAlpha = await window.CreateAndActivateProjectAsync("Alpha Project", wsAlphaDir, "Follow Alpha architecture rules.");
            projAlphaId = projAlpha.Id;
            var projBeta = await window.CreateAndActivateProjectAsync("Beta Project", wsBetaDir, "Follow Beta style rules.");
            Require(window.ProjectPicker.Items.Count == 3, "ProjectPicker did not populate All + 2 projects.");
            Require(window.ActiveProject?.Id == projBeta.Id, "ActiveProject did not switch to Beta Project.");

            // Verify opening ProjectPicker popup never triggers dual-visual-parent exceptions
            window.ProjectPicker.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.ProjectPicker.IsDropDownOpen = false;
            Dispatcher.UIThread.RunJobs();

            var clientMgr = new ExternalClientManager();
            var missingReport = await clientMgr.InspectClientAsync(
                "codex",
                window.ActiveProject!.RootPath,
                Path.Combine(runDir, "nonexistent-codex.exe"));
            Require(missingReport.Availability == ClientAvailability.Missing && missingReport.PreservedWorkspacePath == Path.GetFullPath(wsBetaDir),
                "Missing external client check did not preserve active workspace path.");

            await window.SwitchProjectContextAsync(projAlpha.Id);
            string alphaThreadId = window.CurrentThread!.Id;
            window.Composer.Text = "Alpha unsent draft text";
            await window.FlushDraftAsync();

            await window.SwitchProjectContextAsync(projBeta.Id);
            Require(window.CurrentThread!.Id != alphaThreadId, "Beta Project reused Alpha Project's scoped thread.");
            Require(string.IsNullOrEmpty(window.Composer.Text), "Beta Project leaked Alpha Project's draft.");

            await window.SwitchProjectContextAsync(projAlpha.Id);
            Require(window.CurrentThread!.Id == alphaThreadId && window.Composer.Text == "Alpha unsent draft text",
                "Switching back to Alpha Project did not restore its active thread and unsent draft.");
            passed++;

            // 5. On-demand Workspace Inspector, lazy Explorer, filter, and file actions (rename, move, reveal, trash)
            Require(!window.WorkspaceInspectorPane.IsVisible, "WorkspaceInspectorPane should be hidden by default.");
            await window.ToggleWorkspaceInspectorAsync();
            Require(window.WorkspaceInspectorPane.IsVisible, "ToggleWorkspaceInspectorAsync did not open WorkspaceInspectorPane.");
            Require(window.ExplorerList.Items.Count >= 3, "ExplorerList did not lazily enumerate Alpha workspace files.");

            await window.FilterExplorerEntriesAsync("diagram");
            Require(window.ExplorerList.Items.Count == 1, "FilterExplorerEntriesAsync did not narrow ExplorerList.");
            await window.RefreshExplorerAsync();

            string actionFile = Path.Combine(wsAlphaDir, "scratch-item.txt");
            await File.WriteAllTextAsync(actionFile, "temp item", Utf8NoBom);
            Directory.CreateDirectory(Path.Combine(wsAlphaDir, "sub"));

            var renameRes = await window.ExecuteExplorerActionInternalAsync(wsAlphaDir, "rename", "scratch-item.txt", "renamed-item.txt");
            Require(renameRes.ResultPath is not null && File.Exists(renameRes.ResultPath), "Explorer rename action did not rename file.");

            var moveRes = await window.ExecuteExplorerActionInternalAsync(wsAlphaDir, "move", "renamed-item.txt", "sub");
            Require(moveRes.ResultPath is not null && File.Exists(moveRes.ResultPath), "Explorer move action did not move file into subfolder.");

            var revealRes = await window.ExecuteExplorerActionInternalAsync(wsAlphaDir, "reveal", "sub/renamed-item.txt", null, launchReveal: true);
            Require(capturedRevealPsi is not null && revealRes.ResultPath is not null && revealRes.ResultPath.EndsWith("renamed-item.txt", StringComparison.OrdinalIgnoreCase),
                "Explorer reveal action did not invoke reveal launcher.");

            var trashRes = await window.ExecuteExplorerActionInternalAsync(wsAlphaDir, "trash", "sub/renamed-item.txt", null);
            Require(!File.Exists(moveRes.ResultPath!) && trashRes.ResultPath is not null && File.Exists(trashRes.ResultPath),
                "Explorer trash action did not stage file into .kittex-trash.");
            passed++;

            // 6. Asset imports (ProjectCopy, ExternalLink, LibraryReference), shared library deduplication, previews, annotations, stale & relink
            var copyAsset = await window.ImportProjectAssetAsync(projAlpha.Id, AssetLinkKind.ProjectCopy, alphaNotesPath);
            var linkAsset = await window.ImportProjectAssetAsync(projAlpha.Id, AssetLinkKind.ExternalLink, externalDocPath);
            var libAssetAlpha = await window.ImportProjectAssetAsync(projAlpha.Id, AssetLinkKind.LibraryReference, sharedOriginalPath);
            var pngAsset = await window.ImportProjectAssetAsync(projAlpha.Id, AssetLinkKind.ProjectCopy, alphaPngPath);
            var bmpAsset = await window.ImportProjectAssetAsync(projAlpha.Id, AssetLinkKind.ProjectCopy, alphaBmpPath);

            Require(copyAsset.DisplayLabel == "Project copy" && linkAsset.DisplayLabel == "External link" && libAssetAlpha.DisplayLabel == "Shared library",
                "Imported assets did not carry distinct provenance labels.");
            Require(window.ProjectAssetsList.Items.Count == 5, "ProjectAssetsList did not render all 5 Alpha assets.");

            // Reuse same shared library item in Beta without duplicating physical blob
            var libAssetBeta = await window.ImportProjectAssetAsync(projBeta.Id, AssetLinkKind.LibraryReference, libraryItemId: libAssetAlpha.LibraryItemId);
            string libraryBlobsDir = Path.Combine(profileDir, "library");
            int physicalLibraryFiles = Directory.GetFiles(libraryBlobsDir, "*", SearchOption.AllDirectories).Length;
            Require(libAssetBeta.ResolvedPath == libAssetAlpha.ResolvedPath && physicalLibraryFiles == 1,
                "Shared library item was duplicated instead of referenced across Alpha and Beta.");

            // Verify Task 7 cross-project sharing & link/copy trial tracking + unattached Explorer preview prompt
            var trialOverview = await window.RunInStoresForSelfCheckAsync((_, ws) =>
            {
                ws.RecordLibraryTrialObservation(projAlpha.Id, "Verified Alpha and Beta share 1 library original with 0 duplicate bytes.");
                return (Overview: ws.GetLibrarySharingOverview(), Markdown: ws.ExportLibraryTrialReport("markdown"));
            });
            Require(trialOverview.Overview.CrossProjectSharedOriginalsCount == 1 &&
                    trialOverview.Overview.TotalDeduplicatedBytesSaved > 0 &&
                    trialOverview.Overview.TrialEvents.Any(ev => ev.EventKind == "library_shared_across_projects") &&
                    trialOverview.Markdown.Contains("Alpha Project, Beta Project", StringComparison.Ordinal),
                "Cross-project library sharing overview or trial report did not record shared usage.");

            string unattachedFile = Path.Combine(wsAlphaDir, "unattached-note.txt");
            await File.WriteAllTextAsync(unattachedFile, "Line1\r\nLine2Selected\r\n", Utf8NoBom);
            await window.OpenWorkspacePathPreviewAsync(wsAlphaDir, "unattached-note.txt");
            Require(window.PreviewAttachPromptBox.IsVisible && !window.AnnotationComposerBox.IsVisible,
                "Previewing an unattached Explorer file did not surface PreviewAttachPromptBox.");

            // Text preview + text-range annotation
            var textPreview = await window.OpenAssetPreviewAsync(copyAsset);
            Require(textPreview.Kind == WorkspacePreviewKind.Text && window.PreviewTextViewer.IsVisible &&
                    (window.PreviewTextViewer.Text ?? "").Contains("AlphaHeading", StringComparison.Ordinal),
                "Text preview did not populate PreviewTextViewer.");
            var textPreviewCached = await window.OpenAssetPreviewAsync(copyAsset);
            Require(textPreviewCached.FromCache, "Second preview read did not hit WorkspacePreviewLoader cache.");

            var linkTextAnn = await window.SaveAnnotationDirectAsync(
                projAlpha.Id, linkAsset.Id, AnnotationTargetKind.TextRange, "Check v1 header", 0, 7, null);
            Require(!linkTextAnn.IsStale, "Fresh annotation was unexpectedly marked stale.");

            // PNG & BMP image previews + image-region annotation + BMP -> PNG wire transcoding
            var pngPreview = await window.OpenAssetPreviewAsync(pngAsset);
            Require(pngPreview.Kind == WorkspacePreviewKind.Image && window.PreviewImageContainer.IsVisible && window.PreviewImageViewer.Source is not null,
                "PNG preview did not render Bitmap into PreviewImageViewer.");

            var bmpPreview = await window.OpenAssetPreviewAsync(bmpAsset);
            Require(bmpPreview.Kind == WorkspacePreviewKind.Image && window.PreviewImageContainer.IsVisible && window.PreviewImageViewer.Source is not null,
                "BMP preview did not render Bitmap into PreviewImageViewer.");

            var imgAnn = await window.SaveAnnotationDirectAsync(
                projAlpha.Id, bmpAsset.Id, AnnotationTargetKind.ImageRegion, "Diagram region", null, null, new NormalizedRect(0.1, 0.1, 0.5, 0.5));
            Require(!imgAnn.IsStale && window.AnnotationsListPanel.Children.Count == 1,
                "Image annotation did not render in AnnotationsListPanel.");

            // Oversized raster preview guard (> 32 MiB): must skip File.ReadAllBytes and show friendly limit message
            var oversizedMetaPreview = new WorkspacePreview(
                WorkspacePreviewKind.Image,
                "image/bmp",
                MainWindow.MaxRasterPreviewBytes + 1024,
                null,
                null,
                false,
                8192,
                8192,
                false);
            window.ApplyPreviewToUi("oversized-diagram.bmp", alphaBmpPath, oversizedMetaPreview, bmpAsset);
            Require(!window.PreviewImageContainer.IsVisible &&
                    window.PreviewImageViewer.Source is null &&
                    window.PreviewUnsupportedLabel.IsVisible &&
                    window.PreviewUnsupportedLabel.Text == "Image file exceeds 32 MiB preview limit and cannot be rendered inline.",
                "Oversized raster preview metadata did not block File.ReadAllBytes and render 32 MiB limit message.");

            string oversizedScratchBmp = Path.Combine(wsAlphaDir, "oversized-temp.bmp");
            try
            {
                await using (var fs = new FileStream(oversizedScratchBmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] header = CreateSampleBmpBytes();
                    await fs.WriteAsync(header);
                    fs.SetLength(MainWindow.MaxRasterPreviewBytes + 4096);
                }

                var loadedOversized = await window.OpenWorkspacePathPreviewAsync(wsAlphaDir, "oversized-temp.bmp");
                Require(loadedOversized.Kind == WorkspacePreviewKind.Image &&
                        loadedOversized.ByteLength > MainWindow.MaxRasterPreviewBytes &&
                        !window.PreviewImageContainer.IsVisible &&
                        window.PreviewImageViewer.Source is null &&
                        window.PreviewUnsupportedLabel.IsVisible &&
                        window.PreviewUnsupportedLabel.Text == "Image file exceeds 32 MiB preview limit and cannot be rendered inline.",
                    "OpenWorkspacePathPreviewAsync on >32 MiB BMP did not trigger inline raster size guard.");

                var zeroLengthFallbackPreview = new WorkspacePreview(
                    WorkspacePreviewKind.Image, "image/bmp", 0, null, null, false, 8192, 8192, false);
                window.ApplyPreviewToUi("fallback-oversized.bmp", oversizedScratchBmp, zeroLengthFallbackPreview, null);
                Require(!window.PreviewImageContainer.IsVisible &&
                        window.PreviewImageViewer.Source is null &&
                        window.PreviewUnsupportedLabel.IsVisible &&
                        window.PreviewUnsupportedLabel.Text == "Image file exceeds 32 MiB preview limit and cannot be rendered inline.",
                    "FileInfo.Length fallback in ApplyPreviewToUi did not trigger 32 MiB limit message.");
            }
            finally
            {
                if (File.Exists(oversizedScratchBmp))
                    File.Delete(oversizedScratchBmp);
            }

            await window.OpenAssetPreviewAsync(bmpAsset);
            passed++;

            var wireBmp = MainWindow.ValidateOrConvertWorkspaceAssetForWire(bmpAsset);
            Require(wireBmp.IsValid && wireBmp.Attachment!.MediaType == "image/png",
                "ValidateOrConvertWorkspaceAssetForWire did not transcode BMP workspace asset to PNG.");

            // Pre-read size guards on ValidateOrConvertWorkspaceAssetForWire (>32 MiB BMP, >20 MiB PNG, >2 MiB TXT, 0-byte file)
            string wireGuardDir = Path.Combine(wsAlphaDir, "wire-guards");
            Directory.CreateDirectory(wireGuardDir);
            try
            {
                string hugeWireBmp = Path.Combine(wireGuardDir, "huge33m.bmp");
                await using (var fs = new FileStream(hugeWireBmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await fs.WriteAsync(CreateSampleBmpBytes());
                    fs.SetLength(MainWindow.MaxRasterPreviewBytes + 4096);
                }

                string hugeWirePng = Path.Combine(wireGuardDir, "huge21m.png");
                await using (var fs = new FileStream(hugeWirePng, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await fs.WriteAsync(CreateSamplePngBytes());
                    fs.SetLength(21L * 1024 * 1024);
                }

                string hugeWireTxt = Path.Combine(wireGuardDir, "huge3m.txt");
                await using (var fs = new FileStream(hugeWireTxt, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.SetLength(3L * 1024 * 1024);
                }

                string emptyWireTxt = Path.Combine(wireGuardDir, "empty.txt");
                await File.WriteAllBytesAsync(emptyWireTxt, []);

                foreach (var (guardPath, guardMime) in new[]
                {
                    (hugeWireBmp, "image/bmp"),
                    (hugeWirePng, "image/png"),
                    (hugeWireTxt, "text/plain"),
                    (emptyWireTxt, "text/plain")
                })
                {
                    var probeAsset = copyAsset with
                    {
                        FileName = Path.GetFileName(guardPath),
                        MediaType = guardMime,
                        ResolvedPath = guardPath
                    };
                    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                    var guardRes = MainWindow.ValidateOrConvertWorkspaceAssetForWire(probeAsset);
                    long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                    Require(!guardRes.IsValid, $"ValidateOrConvertWorkspaceAssetForWire unexpectedly accepted '{probeAsset.FileName}'.");
                    Require(allocDelta < 1 * 1024 * 1024,
                        $"ValidateOrConvertWorkspaceAssetForWire allocated {allocDelta} bytes (>= 1 MiB) before rejecting '{probeAsset.FileName}'.");
                }
                passed++;

                // Strict UTF-16 BOM validation (reject odd byte lengths & lone surrogates; accept valid UTF-16LE/BE) + cross-project UI preview guard
                string badUtf16Odd = Path.Combine(wireGuardDir, "corrupt-odd-utf16.txt");
                await File.WriteAllBytesAsync(badUtf16Odd, [0xFF, 0xFE, 0x00, 0xD8, 0x41]);
                Require(!MainWindow.ValidateOrConvertWorkspaceAssetForWire(copyAsset with
                {
                    FileName = "corrupt-odd-utf16.txt",
                    MediaType = "text/plain",
                    ResolvedPath = badUtf16Odd
                }).IsValid, "ValidateOrConvertWorkspaceAssetForWire accepted corrupt odd-length UTF-16LE BOM file.");

                string badUtf16Surrogate = Path.Combine(wireGuardDir, "corrupt-surrogate-utf16.txt");
                await File.WriteAllBytesAsync(badUtf16Surrogate, [0xFF, 0xFE, 0x00, 0xD8]);
                Require(!MainWindow.ValidateOrConvertWorkspaceAssetForWire(copyAsset with
                {
                    FileName = "corrupt-surrogate-utf16.txt",
                    MediaType = "text/plain",
                    ResolvedPath = badUtf16Surrogate
                }).IsValid, "ValidateOrConvertWorkspaceAssetForWire accepted lone-surrogate UTF-16LE BOM file.");

                string badUtf16Be = Path.Combine(wireGuardDir, "corrupt-utf16be.txt");
                await File.WriteAllBytesAsync(badUtf16Be, [0xFE, 0xFF, 0xD8, 0x00]);
                Require(!MainWindow.ValidateOrConvertWorkspaceAssetForWire(copyAsset with
                {
                    FileName = "corrupt-utf16be.txt",
                    MediaType = "text/plain",
                    ResolvedPath = badUtf16Be
                }).IsValid, "ValidateOrConvertWorkspaceAssetForWire accepted lone-surrogate UTF-16BE BOM file.");

                string goodUtf16Le = Path.Combine(wireGuardDir, "valid-utf16le.txt");
                await File.WriteAllBytesAsync(goodUtf16Le, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Hello UTF-16")]);
                var validLeRes = MainWindow.ValidateOrConvertWorkspaceAssetForWire(copyAsset with
                {
                    FileName = "valid-utf16le.txt",
                    MediaType = "text/plain",
                    ResolvedPath = goodUtf16Le
                });
                Require(validLeRes.IsValid && Encoding.UTF8.GetString(validLeRes.Attachment!.Bytes) == "Hello UTF-16",
                    "ValidateOrConvertWorkspaceAssetForWire failed valid UTF-16LE -> UTF-8 conversion.");

                string goodUtf16Be = Path.Combine(wireGuardDir, "valid-utf16be.txt");
                await File.WriteAllBytesAsync(goodUtf16Be, [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("Hello UTF-16 BE")]);
                var validBeRes = MainWindow.ValidateOrConvertWorkspaceAssetForWire(copyAsset with
                {
                    FileName = "valid-utf16be.txt",
                    MediaType = "text/plain",
                    ResolvedPath = goodUtf16Be
                });
                Require(validBeRes.IsValid && Encoding.UTF8.GetString(validBeRes.Attachment!.Bytes) == "Hello UTF-16 BE",
                    "ValidateOrConvertWorkspaceAssetForWire failed valid UTF-16BE -> UTF-8 conversion.");

                window.SetSelectedTurnAssets([libAssetBeta.Id]);
                var crossProjectPreview = await window.BuildCurrentOutboundPreviewAsync();
                Require(crossProjectPreview is not null && crossProjectPreview.IncludedAssets.Count == 0,
                    "BuildCurrentOutboundPreviewAsync allowed cross-project asset ID into Alpha outbound preview.");
                window.SetSelectedTurnAssets([]);
                passed++;
            }
            finally
            {
                if (Directory.Exists(wireGuardDir))
                    Directory.Delete(wireGuardDir, recursive: true);
            }

            // External file edit -> stale annotation detection -> external file move -> relink
            await File.WriteAllTextAsync(externalDocPath, "Updated external specification v2 content with new hash!", Utf8NoBom);
            await window.RefreshAllActiveAssetsAsync();
            var refreshedAnns = await window.RenderAnnotationsListAsync(linkAsset);
            Require(refreshedAnns.Single().IsStale, "Annotation on revised external file was not flagged stale.");

            string movedExternalPath = Path.Combine(externalDir, "external-spec-relocated.txt");
            File.Move(externalDocPath, movedExternalPath);
            await window.RefreshAllActiveAssetsAsync();
            var missingAssetState = await window.RunInStoresForSelfCheckAsync((_, ws) => ws.GetAsset(linkAsset.Id)!);
            Require(missingAssetState.HealthStatus == AssetHealthStatus.MissingExternal,
                "Moved external file was not detected as MissingExternal.");

            var relinkedAsset = await window.RelinkAssetDirectAsync(linkAsset.Id, movedExternalPath);
            Require(relinkedAsset.HealthStatus == AssetHealthStatus.Ok,
                "RelinkAssetDirectAsync did not restore ExternalLink health.");
            passed++;

            // 7. Scoped FTS5 search, source-backed memories (pin/edit/export/forget), outbound preview, private thread & full turn stream
            var ftsHits = await window.ExecuteWorkspaceSearchAsync("uniqueftskeyword");
            Require(ftsHits.Count >= 1 && window.WorkspaceSearchHitsList.Items.Count >= 1,
                "ExecuteWorkspaceSearchAsync did not return scoped FTS5 hit in Alpha Project.");

            await window.SwitchProjectContextAsync(projBeta.Id);
            var betaCrossHits = await window.ExecuteWorkspaceSearchAsync("uniqueftskeyword");
            Require(betaCrossHits.Count == 0, "Scoped FTS5 search leaked Alpha Project content into Beta Project.");
            await window.SwitchProjectContextAsync(projAlpha.Id);

            var (projMem, persMem) = await window.RunInStoresForSelfCheckAsync((_, ws) =>
            {
                var mProj = ws.PinMemory(MemoryScope.Project, projAlpha.Id, "Use strict deterministic SQLite locks.", MemorySourceKind.ConversationTurn, alphaThreadId, "Alpha Turn #1");
                var mPers = ws.PinMemory(MemoryScope.Personal, null, "Prefer concise engineering prose.", MemorySourceKind.ManualNote, "note-1", "Personal Prefs");
                var mTemp = ws.PinMemory(MemoryScope.Project, projAlpha.Id, "Ephemeral secret codeword xylophone99.", MemorySourceKind.ManualNote, "note-2", "Temp");
                mProj = ws.EditMemory(mProj.Id, "Use strict deterministic SQLite locks and WAL.", "Alpha Architecture");
                string exportedJson = ws.ExportMemories("json", projAlpha.Id, MemoryScope.Project);
                string exportedMd = ws.ExportMemories("markdown", projAlpha.Id, MemoryScope.Project);
                Require(exportedJson.Contains("WAL", StringComparison.Ordinal) && exportedMd.Contains("Alpha Architecture", StringComparison.Ordinal),
                    "Memory export did not include edited fact and source attribution.");
                ws.ForgetMemory(mTemp.Id);
                Require(ws.SearchMemories("xylophone99", projAlpha.Id, MemoryScope.Project).Count == 0,
                    "Forgotten memory remained in memory search.");
                return (mProj, mPers);
            });

            var ftsForgotten = await window.ExecuteWorkspaceSearchAsync("xylophone99");
            Require(ftsForgotten.Count == 0, "Forgotten memory remained in FTS5 search index.");

            window.SetIncludePersonalMemories(false);
            window.SetSelectedTurnAssets([bmpAsset.Id]);
            window.Composer.Text = "Review this diagram.";

            var normalOutbound = await window.BuildCurrentOutboundPreviewAsync();
            Require(normalOutbound is not null &&
                    !normalOutbound.IsPrivateThread &&
                    (normalOutbound.IncludedInstructions ?? "").Contains("Alpha architecture", StringComparison.Ordinal) &&
                    normalOutbound.IncludedMemories.Any(m => m.Id == projMem.Id) &&
                    normalOutbound.OmittedItems.Any(o => o.ItemKind == "personal_memory"),
                "Outbound preview on normal thread did not include project context while excluding opt-in personal memory.");

            window.SetIncludePersonalMemories(true);
            var optInOutbound = await window.BuildCurrentOutboundPreviewAsync();
            Require(optInOutbound is not null && optInOutbound.IncludedMemories.Any(m => m.Id == persMem.Id),
                "Outbound preview did not include personal memory when PersonalMemoryToggle was enabled.");

            await window.SetCurrentThreadPrivateAsync(window.CurrentThread!, true);
            Require(window.PrivateThreadBadge.IsVisible, "PrivateThreadBadge was not visible on private thread.");
            var privateOutbound = await window.BuildCurrentOutboundPreviewAsync();
            Require(privateOutbound is not null &&
                    privateOutbound.IsPrivateThread &&
                    string.IsNullOrEmpty(privateOutbound.IncludedInstructions) &&
                    privateOutbound.IncludedMemories.Count == 0 &&
                    privateOutbound.IncludedAssets.Count == 1,
                "Private thread outbound preview leaked ambient project instructions or memories.");

            // Switch back to non-private, select compatible local endpoint, and stream a real turn with transcoded BMP attachment
            await window.SetCurrentThreadPrivateAsync(window.CurrentThread!, false);
            approveNextSwitch = true;
            await window.ApplyConnectionSelectionAsync(window.SelectedConnection, compatConn);
            window.SetSelectedTurnAssets([bmpAsset.Id]);
            window.Composer.Text = "Summarize diagram.";
            await window.StartReplyAsync(regenerate: false);
            await window.WaitForStreamForSelfCheckAsync();

            Require(fixtureHandler.LastRequestBody is not null &&
                    fixtureHandler.LastRequestBody.Contains("Follow Alpha architecture rules.", StringComparison.Ordinal) &&
                    fixtureHandler.LastRequestBody.Contains("data:image/png;base64,", StringComparison.Ordinal),
                "Interactive StartReplyAsync did not dispatch project context and PNG-transcoded BMP over wire.");

            var savedTurns = await window.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(window.CurrentThread!.Id));
            Require(savedTurns.Count == 2 &&
                    savedTurns[1].Status == "complete" &&
                    savedTurns[1].Text.Contains("Self-check reply complete.", StringComparison.Ordinal),
                "Streamed assistant reply was not persisted cleanly in ChatStore.");
            passed++;

            // 7b. Codex subscription Work session in MainWindow: surfaces Plus entitlement, rate limits, interactive approval, and quota-exhausted pause
            var codexUiApprovals = new List<CodexApprovalRequest>();
            bool simulateCodexQuotaExhausted = false;
            window.ConfigureCodexOverridesForSelfCheck(
                clientFactory: _ =>
                {
                    var pipe = new SelfCheckCodexTransport(simulateCodexQuotaExhausted);
                    return Task.FromResult(new CodexAppServerClient(
                        pipe,
                        approvalHandler: (req, _) =>
                        {
                            codexUiApprovals.Add(req);
                            return Task.FromResult(CodexApprovalDecision.Accept);
                        }));
                },
                approvalApprover: (req, _) =>
                {
                    codexUiApprovals.Add(req);
                    return Task.FromResult(CodexApprovalDecision.Accept);
                });

            approveNextSwitch = true;
            bool switchedToCodex = await window.ApplyConnectionSelectionAsync(window.SelectedConnection, codexConn);
            Require(switchedToCodex && window.SelectedConnection.Id == codexConn.Id, "Failed to switch back to Codex connection.");

            var codexThread = await window.CreateNewThreadInternalAsync();
            window.Composer.Text = "Run Codex Plus Work check";
            await window.StartReplyAsync(regenerate: false);
            await window.WaitForStreamForSelfCheckAsync();

            var turnsAfterCodex = await window.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(codexThread.Id));
            var lastCodexAssistant = turnsAfterCodex.LastOrDefault(t => t.Role == "assistant");
            Require(lastCodexAssistant is not null &&
                    lastCodexAssistant.Status == "complete" &&
                    lastCodexAssistant.Text.Contains("Codex Plus Work session verified.", StringComparison.Ordinal) &&
                    lastCodexAssistant.Text.Contains("[Codex approval · command approved once:", StringComparison.Ordinal),
                "Codex Work session reply or approval audit was not persisted in MainWindow.");
            Require(codexUiApprovals.Count == 1, $"Expected 1 Codex UI approval prompt, got {codexUiApprovals.Count}.");
            Require((window.ComposerRouteStatusLabel.Text ?? "").Contains("ChatGPT Plus · Codex entitlement", StringComparison.Ordinal) &&
                    (window.ComposerRouteStatusLabel.Text ?? "").Contains("5h: 10% used", StringComparison.Ordinal),
                $"ComposerRouteStatusLabel did not surface Codex Plus entitlement and rate limits: {window.ComposerRouteStatusLabel.Text}");

            // Simulate subscription quota exhaustion on next Codex turn -> transitions connection to QuotaExhausted and pauses paid fallback
            simulateCodexQuotaExhausted = true;
            window.Composer.Text = "Trigger Codex allowance limit";
            await window.StartReplyAsync(regenerate: false);
            await window.WaitForStreamForSelfCheckAsync();
            Require(window.SelectedConnection.LifecycleState == SessionLifecycleState.QuotaExhausted &&
                    (window.ComposerRouteStatusLabel.Text ?? "").Contains("subscription quota exhausted", StringComparison.Ordinal),
                "Codex quota exhaustion did not transition connection lifecycle to QuotaExhausted in MainWindow.");
            window.ConfigureCodexOverridesForSelfCheck(null, null);
            passed++;

            // 8a. Milestone 5 — Lossless Chat <-> Work mode switching (m5-mode-switch)
            await window.SwitchProjectContextAsync(projAlpha.Id);
            await window.RefreshExplorerAsync();
            var modeSwitchThread = await window.CreateNewThreadInternalAsync();
            await window.RunInStoresForSelfCheckAsync((chat, _) =>
            {
                string tallReply = string.Join(
                    "\n\n",
                    Enumerable.Range(1, 55).Select(i => $"Paragraph {i:00}: Detailed architectural review line for scroll offset preservation across Chat and Work surfaces."));
                var seededReply = chat.BeginReply(modeSwitchThread.Id, "Generate multi-page scroll transcript.", compatConn);
                chat.UpdateReply(seededReply.Id, tallReply, "complete", new TokenUsage(40, 220));
                return true;
            });
            var refreshedModeThread = await window.RunInStoresForSelfCheckAsync((chat, _) =>
                chat.ListThreads().First(t => t.Id == modeSwitchThread.Id));
            await window.LoadThreadAsync(refreshedModeThread);

            var notesExplorerEntry = window.ExplorerList.Items
                .OfType<ExplorerEntry>()
                .FirstOrDefault(static i => i.Name == "notes.md");
            Require(notesExplorerEntry is not null &&
                    window.CurrentExplorerEntries.Any(static e => e.Name == "notes.md"),
                "ExplorerList did not contain notes.md ExplorerEntry in Alpha workspace.");
            window.ExplorerList.SelectedItem = notesExplorerEntry;

            var libAssetItem = window.ProjectAssetsList.Items
                .OfType<ListBoxItem>()
                .FirstOrDefault(i => i.Tag is WorkspaceAsset a && a.Id == libAssetAlpha.Id);
            Require(libAssetItem is not null, "ProjectAssetsList did not contain libAssetAlpha.");
            window.ProjectAssetsList.SelectedItem = libAssetItem;
            window.SetSelectedTurnAssets([copyAsset.Id]);

            const string unicodeDraft = "Draft 🌸 line 1\nInspect & stage Alpha notes v2";
            window.Composer.Text = unicodeDraft;
            window.Composer.SelectionStart = 15;
            window.Composer.SelectionEnd = 6;

            window.EnsureLayoutForScrollRestore();
            window.Transcript.Offset = new Avalonia.Vector(0, 140);
            double expectedChatOffsetY = window.Transcript.Offset.Y;
            Require(expectedChatOffsetY >= 100, $"Expected scrollable Transcript.Offset.Y >= 100, got {expectedChatOffsetY}.");

            await window.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            Require(window.ActiveSurfaceMode == WorkSurfaceMode.Work &&
                    !window.Transcript.IsVisible &&
                    !window.Welcome.IsVisible &&
                    window.WorkScrollViewer.IsVisible,
                "SwitchSurfaceModeAsync(Work) did not toggle WorkScrollViewer exclusively visible.");
            Require(AutomationProperties.GetName(window.Composer) == "Message",
                "Composer lost AutomationProperties.Name='Message' in Work mode.");
            Require(window.Composer.Text == unicodeDraft &&
                    window.Composer.SelectionStart == 15 &&
                    window.Composer.SelectionEnd == 6,
                $"Chat -> Work did not preserve multiline Unicode draft & backward selection ({window.Composer.SelectionStart}..{window.Composer.SelectionEnd}).");

            var modeTask = await window.CreateWorkTaskInUiAsync(
                "Alpha Work Plan",
                bindToCurrentThread: true,
                initialSteps:
                [
                    new WorkStepDraft("Read Alpha notes", WorkStepKind.Read, "notes.md", "Inspect source baseline and verify SHA-256 revision header before staging edits.", "op-m5-read-1"),
                    new WorkStepDraft("Search FTS keyword", WorkStepKind.Search, ".", "Verify scoped full-text search across workspace folders and assets.", "op-m5-search-1"),
                    new WorkStepDraft("Temp removable note", WorkStepKind.Note, null, "Pending multi-line planning note:\n1. Verify draft & selection.\n2. Verify Chat and Work scroll offset preservation.\n3. Test pending step edit, reorder, and removal.\n4. Confirm completed steps remain locked.")
                ]);
            Require(modeTask.Steps.Count == 3 && window.SelectedWorkTask?.Steps.Count == 3,
                "CreateWorkTaskInUiAsync did not populate SelectedWorkTask with 3 initial steps.");

            window.SelectWorkStepIndexInUi(1);
            string expectedStepId = modeTask.Steps[1].Id;
            window.EnsureLayoutForScrollRestore();
            window.WorkScrollViewer.Offset = new Avalonia.Vector(0, 160);
            double expectedWorkOffsetY = window.WorkScrollViewer.Offset.Y;
            Require(expectedWorkOffsetY >= 100, $"Expected scrollable WorkScrollViewer.Offset.Y >= 100, got {expectedWorkOffsetY}.");

            await window.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            Require(window.ActiveSurfaceMode == WorkSurfaceMode.Chat &&
                    window.Transcript.IsVisible &&
                    !window.WorkScrollViewer.IsVisible,
                "SwitchSurfaceModeAsync(Chat) did not restore Transcript visibility.");
            Require(Math.Abs(window.Transcript.Offset.Y - expectedChatOffsetY) < 1.0,
                $"Work -> Chat did not preserve Transcript.Offset.Y (expected {expectedChatOffsetY}, got {window.Transcript.Offset.Y}).");
            Require(window.Composer.Text == unicodeDraft &&
                    window.Composer.SelectionStart == 15 &&
                    window.Composer.SelectionEnd == 6,
                "Work -> Chat did not preserve multiline Unicode draft & selection.");

            await window.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            Require(Math.Abs(window.WorkScrollViewer.Offset.Y - expectedWorkOffsetY) < 1.0,
                $"Chat -> Work did not preserve WorkScrollViewer.Offset.Y (expected {expectedWorkOffsetY}, got {window.WorkScrollViewer.Offset.Y}).");
            Require(window.SelectedWorkTask?.Id == modeTask.Id && window.SelectedWorkStepId == expectedStepId,
                "Chat -> Work -> Chat -> Work did not preserve selected Work task and step.");
            Require(window.ExplorerList.SelectedItem is ExplorerEntry { Name: "notes.md" } &&
                    (window.ProjectAssetsList.SelectedItem as ListBoxItem)?.Tag is WorkspaceAsset selAsset &&
                    selAsset.Id == libAssetAlpha.Id,
                "Mode switching did not preserve ExplorerList and ProjectAssetsList selections.");
            var outboundAfterSwitch = await window.BuildCurrentOutboundPreviewAsync();
            Require(outboundAfterSwitch is not null && outboundAfterSwitch.IncludedAssets.Any(a => a.Id == copyAsset.Id),
                "Mode switching did not preserve _selectedTurnAssetIds.");
            passed++;

            // 8b. Milestone 5 — Editable plan steps, persistent journal, scoped reads/search, once/project grants & junction escape block (m5-plan, m5-journal, m5-reads, m5-grants)
            var removableStep = modeTask.Steps[2];
            var editedStep = await window.UpdateWorkStepInUiAsync(
                removableStep.Id,
                title: "Edited pending step title",
                description: "Updated description before reorder");
            Require(editedStep.Title == "Edited pending step title", "UpdateWorkStepInUiAsync did not update pending step title.");

            window.SelectWorkStepIndexInUi(2);
            var reorderedSteps = await window.MoveSelectedWorkStepAsync(-1);
            Require(reorderedSteps[1].Id == removableStep.Id, "MoveSelectedWorkStepAsync(-1) did not move step up.");

            var afterRemoveTask = await window.RemoveWorkStepInUiAsync(removableStep.Id);
            Require(afterRemoveTask.Steps.Count == 2 && window.SelectedWorkTask?.Steps.Count == 2,
                "RemoveWorkStepInUiAsync did not remove pending step.");

            var readStep = afterRemoveTask.Steps[0];
            var deniedReadRes = await window.ExecuteWorkReadInUiAsync(
                "notes.md", "file", modeTask.Id, readStep.Id, readStep.OperationId, throwOnError: false);
            Require(deniedReadRes is null && window.WorkPendingGrantBanner.IsVisible,
                "Reading without grant did not surface WorkPendingGrantBanner.");

            var onceReadGrant = await window.ResolvePendingGrantBannerAsync(WorkGrantScopeKind.Once, WorkGrantDecision.Allow);
            Require(onceReadGrant is not null &&
                    !window.WorkPendingGrantBanner.IsVisible &&
                    !window.NoticePanel.IsVisible,
                "Allowing once grant on WorkPendingGrantBanner did not execute read cleanly.");

            var completedReadStep = window.SelectedWorkTask!.Steps.First(s => s.Id == readStep.Id);
            Require(completedReadStep.Status == WorkStepStatus.Completed &&
                    completedReadStep.ExecutionCount == 1 &&
                    !string.IsNullOrWhiteSpace(completedReadStep.SourceSha256),
                "Completed read step did not record ExecutionCount == 1 and SourceSha256 in journal.");

            window.SelectWorkStepIndexInUi(0);
            Require(window.GetEditableSelectedTaskAndStepIds().StepId is null,
                "Completed step did not lock editable step selection.");

            bool lockedStepRejectedEdit = false;
            try
            {
                await window.UpdateWorkStepInUiAsync(completedReadStep.Id, title: "Illegal edit on completed step");
            }
            catch (WorkspaceException ex) when (ex.ErrorCode == "invalid_step_state")
            {
                lockedStepRejectedEdit = true;
            }
            Require(lockedStepRejectedEdit, "Completed step allowed mutation instead of throwing invalid_step_state.");

            // Verify once grant was consumed on single use
            var secondReadAttempt = await window.ExecuteWorkReadInUiAsync("notes.md", "file", throwOnError: false);
            Require(secondReadAttempt is null && window.WorkPendingGrantBanner.IsVisible,
                "Consumed once grant unexpectedly permitted a second read operation.");

            // Scoped project search grant + revocation
            var searchStep = window.SelectedWorkTask!.Steps.First(s => s.Kind == WorkStepKind.Search);
            var projSearchGrant = await window.RecordWorkGrantInUiAsync(
                WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".", null, modeTask.Id, searchStep.Id);
            var searchRes = await window.ExecuteWorkSearchInUiAsync(
                "uniqueftskeyword", ".", modeTask.Id, searchStep.Id, searchStep.OperationId, throwOnError: true);
            Require(searchRes is not null && searchRes.Hits.Count >= 1 &&
                    searchRes.Hits.Any(static h => h.RelativePath.Contains("notes.md", StringComparison.OrdinalIgnoreCase)),
                "Scoped Work search did not find uniqueftskeyword in notes.md.");

            var revokedSearchGrant = await window.RevokeWorkGrantInUiAsync(projSearchGrant.Id);
            Require(revokedSearchGrant.Revoked, "RevokeWorkGrantInUiAsync did not mark grant revoked.");
            var afterRevokeSearch = await window.ExecuteWorkSearchInUiAsync("uniqueftskeyword", ".", throwOnError: false);
            Require(afterRevokeSearch is null && window.WorkPendingGrantBanner.IsVisible,
                "Revoked project_scope search grant still permitted search.");

            // Real NTFS directory junction pointing outside workspace -> must reject with outside_workspace_scope
            await window.RecordWorkGrantInUiAsync(
                WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

            // Verify ad-hoc Work read succeeds cleanly even when a Completed step is selected (BUG-M4T5-11)
            window.SelectWorkStepIndexInUi(0);
            var editableWithCompletedStep = window.GetEditableSelectedTaskAndStepIds();
            Require(editableWithCompletedStep.TaskId == modeTask.Id && editableWithCompletedStep.StepId is null,
                "GetEditableSelectedTaskAndStepIds did not sanitize Completed step selection to null.");
            var adHocReadOnCompleted = await window.ExecuteWorkReadInUiAsync(
                "notes.md", "file", editableWithCompletedStep.TaskId, editableWithCompletedStep.StepId, throwOnError: true);
            Require(adHocReadOnCompleted is not null &&
                    !window.NoticePanel.IsVisible &&
                    (adHocReadOnCompleted.Content ?? "").Contains("AlphaHeading", StringComparison.Ordinal),
                "Ad-hoc Work read failed or raised an invalid_step_state notice when a Completed step was selected.");
            string escapeJunctionPath = Path.Combine(wsAlphaDir, "escape-junc");
            try
            {
                CreateDirectoryJunctionForSelfCheck(escapeJunctionPath, externalDir);
                bool blockedJunctionEscape = false;
                try
                {
                    await window.ExecuteWorkReadInUiAsync("escape-junc/external-spec-relocated.txt", "file", throwOnError: true);
                }
                catch (WorkspaceScopeException ex) when (ex.ErrorCode == "outside_workspace_scope")
                {
                    blockedJunctionEscape = true;
                }
                Require(blockedJunctionEscape, "Scoped Work read did not block NTFS junction escaping workspace with outside_workspace_scope.");
            }
            finally
            {
                if (Directory.Exists(escapeJunctionPath))
                    Directory.Delete(escapeJunctionPath, recursive: false);
            }
            Require(File.Exists(movedExternalPath), "Unlinking NTFS junction deleted external target file.");
            passed++;

            // 8c. Milestone 5 — Staged unified diffs, atomic commit, undo, deny & concurrent external edit guard (m5-diff, m5-commit)
            string originalNotesText = await File.ReadAllTextAsync(alphaNotesPath, Encoding.UTF8);
            string proposedNotesV2 = "# AlphaHeading v2\nThis file contains uniqueftskeyword and verified staged changes.\n";
            var writeStep = await window.AddWorkStepInUiAsync(
                modeTask.Id,
                new WorkStepDraft("Stage and commit notes.md v2", WorkStepKind.Write, "notes.md", "Atomic commit check", "op-m5-write-1"));

            var stagedV2 = await window.StageWorkFileChangeInUiAsync(
                "notes.md", proposedNotesV2, modeTask.Id, writeStep.Id, writeStep.OperationId);
            Require((await File.ReadAllTextAsync(alphaNotesPath, Encoding.UTF8)) == originalNotesText,
                "Staging a file change modified live workspace file before approval.");
            Require(window.WorkSelectedDiffPanel.IsVisible &&
                    (window.WorkDiffViewer.Text ?? "").Contains("-# AlphaHeading", StringComparison.Ordinal) &&
                    (window.WorkDiffViewer.Text ?? "").Contains("+# AlphaHeading v2", StringComparison.Ordinal),
                "WorkDiffViewer did not render unified diff against source revision.");

            await window.RecordWorkGrantInUiAsync(
                WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "notes.md", stagedV2.OperationId, modeTask.Id, writeStep.Id);
            var commitRes = await window.CommitSelectedStagedChangeAsync(throwOnError: true);
            Require(commitRes is not null &&
                    commitRes.Status == "committed" &&
                    commitRes.ExecutionCount == 1 &&
                    (await File.ReadAllTextAsync(alphaNotesPath, Encoding.UTF8)) == proposedNotesV2,
                "CommitSelectedStagedChangeAsync did not atomically commit proposed content.");

            var undoRes = await window.UndoSelectedCommittedChangeAsync(throwOnError: true);
            Require(undoRes is not null &&
                    undoRes.Status == "undone" &&
                    (await File.ReadAllTextAsync(alphaNotesPath, Encoding.UTF8)) == originalNotesText,
                "UndoSelectedCommittedChangeAsync did not restore pre-commit source bytes.");

            // Re-stage & commit v2 with project_scope write grant, then verify Deny and Concurrent Modification protection
            await window.RecordWorkGrantInUiAsync(
                WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            _ = await window.StageWorkFileChangeInUiAsync("notes.md", proposedNotesV2, modeTask.Id);
            var recommitRes = await window.CommitSelectedStagedChangeAsync(throwOnError: true);
            Require(recommitRes is not null && commitRes is not null && recommitRes.RevisionNumber > commitRes.RevisionNumber,
                "Re-committing after undo did not increment file revision number.");

            var denyStep = await window.AddWorkStepInUiAsync(
                modeTask.Id,
                new WorkStepDraft("Denied edit proposal", WorkStepKind.Write, "notes.md", null, "op-m5-deny-1"));
            await window.StageWorkFileChangeInUiAsync("notes.md", "# Rejected content\n", modeTask.Id, denyStep.Id, denyStep.OperationId);
            var denyRes = await window.DenySelectedStagedChangeAsync("Rejected during review");
            Require(denyRes is not null && denyRes.Status == "denied" &&
                    (await File.ReadAllTextAsync(alphaNotesPath, Encoding.UTF8)) == proposedNotesV2 &&
                    window.SelectedWorkTask!.Steps.First(s => s.Id == denyStep.Id).ExecutionCount == 0,
                "DenySelectedStagedChangeAsync did not leave workspace untouched with ExecutionCount == 0.");

            await window.StageWorkFileChangeInUiAsync("notes.md", "# Stale staged proposal\n", modeTask.Id);
            string externalConcurrentEdit = "# AlphaHeading v3 (edited externally)\nExternal concurrent modification.\n";
            await File.WriteAllTextAsync(alphaNotesPath, externalConcurrentEdit, Utf8NoBom);

            bool caughtConcurrentMod = false;
            try
            {
                await window.CommitSelectedStagedChangeAsync(throwOnError: true);
            }
            catch (WorkspaceException ex) when (ex.ErrorCode == "concurrent_modification")
            {
                caughtConcurrentMod = true;
            }
            Require(caughtConcurrentMod &&
                    (await File.ReadAllTextAsync(alphaNotesPath, Encoding.UTF8)) == externalConcurrentEdit,
                "CommitSelectedStagedChangeAsync did not abort with concurrent_modification when live file diverged.");
            passed++;

            // 8d. Milestone 5 — Pre-execution command preview, bounded output, task pause & live child-process tree stop (m5-command, m5-cancel)
            string cmdExePath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var cmdStep = await window.AddWorkStepInUiAsync(
                modeTask.Id,
                new WorkStepDraft("Echo verification", WorkStepKind.Command, ".", "Bounded command check", "op-m5-cmd-1"));
            var echoPreview = await window.CreateCommandPreviewInUiAsync(
                executable: cmdExePath,
                arguments: ["/c", "echo", "kittex-bounded-cmd-ok"],
                workingDirectory: ".",
                expectedEffects: "Read-only stdout echo verification",
                timeoutMs: 10000,
                maxOutputBytes: 8192,
                taskId: modeTask.Id,
                stepId: cmdStep.Id,
                operationId: cmdStep.OperationId);

            Require(echoPreview.Status == WorkCommandStatus.Previewed &&
                    echoPreview.ExecutionCount == 0 &&
                    window.WorkSelectedCommandPanel.IsVisible &&
                    (window.WorkCommandDisplayLabel.Text ?? "").Contains("cmd.exe", StringComparison.OrdinalIgnoreCase) &&
                    (window.WorkCommandPreviewMetaLabel.Text ?? "").Contains("Read-only stdout echo verification", StringComparison.Ordinal) &&
                    (window.WorkCommandPreviewMetaLabel.Text ?? "").Contains("10000 ms", StringComparison.Ordinal),
                "CreateCommandPreviewInUiAsync did not surface command, cwd, expected effects, and limits BEFORE execution.");

            await window.RecordWorkGrantInUiAsync(
                WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var echoStarted = await window.StartCommandPreviewInUiAsync(echoPreview.CommandRunId, throwOnError: true);
            Require(echoStarted is not null, "StartCommandPreviewInUiAsync failed to start granted command.");
            await window.WaitForActiveWorkOperationForSelfCheckAsync();
            Require((window.WorkCommandOutputViewer.Text ?? "").Contains("kittex-bounded-cmd-ok", StringComparison.Ordinal),
                "WorkCommandOutputViewer did not display bounded command stdout.");

            var pausedState = await window.PauseSelectedWorkTaskAsync();
            Require(pausedState is not null && pausedState.Status == WorkTaskStatus.Paused &&
                    window.SelectedWorkTask?.Status == WorkTaskStatus.Paused,
                "PauseSelectedWorkTaskAsync did not transition Work task to paused.");

            var cancelTask = await window.CreateWorkTaskInUiAsync("Cancellable Long Command Task", bindToCurrentThread: true);
            var longStep = await window.AddWorkStepInUiAsync(
                cancelTask.Id,
                new WorkStepDraft("Long ping command", WorkStepKind.Command, ".", "Test child process tree kill", "op-m5-cancel-1"));
            string pingExePath = Path.Combine(Environment.SystemDirectory, "ping.exe");
            var longPreview = await window.CreateCommandPreviewInUiAsync(
                executable: pingExePath,
                arguments: ["-n", "30", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Wait until user stops child process tree",
                timeoutMs: 30000,
                maxOutputBytes: 65536,
                taskId: cancelTask.Id,
                stepId: longStep.Id,
                operationId: longStep.OperationId);

            var longStarted = await window.StartCommandPreviewInUiAsync(longPreview.CommandRunId, throwOnError: true);
            Require(longStarted is not null && longStarted.Pid > 0 && window.StopRunningCommandButton.IsVisible,
                "Running command did not expose PID and StopRunningCommandButton.");

            var cancelResult = await window.StopSelectedWorkTaskOrCommandsAsync();
            Require(cancelResult is not null &&
                    cancelResult.StoppedProcess &&
                    cancelResult.Task.Status == WorkTaskStatus.Cancelled,
                "StopSelectedWorkTaskOrCommandsAsync did not kill child process tree and transition task to Cancelled.");
            passed++;

            // 8e. Milestone 5 — Provider-native CodexApprovalRequest in Work task history with interactive UI resolution (m5-approvals)
            var reactivatedCodex = await window.RunInStoresForSelfCheckAsync((chat, _) =>
                chat.UpdateConnectionLifecycle(codexConn.Id, SessionLifecycleState.Active));
            await window.LoadConnectionsAsync();
            approveNextSwitch = true;
            bool reselectedCodex = await window.ApplyConnectionSelectionAsync(window.SelectedConnection, reactivatedCodex);
            Require(reselectedCodex && window.SelectedConnection.Id == reactivatedCodex.Id,
                "Failed to re-select active Codex connection for Work approval self-check.");

            var codexWorkThread = await window.CreateNewThreadInternalAsync();
            await window.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            var codexApprovalTask = await window.CreateWorkTaskInUiAsync("Codex Native Approval History Task", bindToCurrentThread: true);
            codexApprovalTaskId = codexApprovalTask.Id;

            window.ConfigureCodexOverridesForSelfCheck(
                clientFactory: _ => Task.FromResult(new CodexAppServerClient(new SelfCheckCodexTransport(exhaustQuota: false))),
                approvalApprover: null);

            window.Composer.Text = "Verify provider-native approval in Work task history";
            await window.StartReplyAsync(regenerate: false);

            var approvalWaitSw = Stopwatch.StartNew();
            while (window.PendingWorkApprovalCount == 0 && approvalWaitSw.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(15);
            }
            Require(window.PendingWorkApprovalCount == 1 &&
                    !window.WorkApprovalsPanel.IsVisible &&
                    window.WorkApprovalsPanel.Children.Count == 0 &&
                    CollectAllVisibleText(window.WorkStreamItemsPanel).Contains("dotnet --info", StringComparison.Ordinal) &&
                    window.WorkAttentionQueuePanel.Children.Count >= 1,
                "Work mode Codex turn did not render synthesized inline CodexApprovalRequest card in WorkStreamItemsPanel + WorkAttentionQueuePanel while keeping WorkApprovalsPanel hidden.");

            var pendingApprovalRec = window.SelectedTaskApprovals.Single(a => a.Status == WorkApprovalStatus.Pending);
            Require(pendingApprovalRec.Source == WorkApprovalSource.CodexNative &&
                    pendingApprovalRec.Kind == CodexApprovalKind.CommandExecution &&
                    pendingApprovalRec.Command == "dotnet --info",
                "Pending WorkApprovalRecord did not capture CodexNative CommandExecution metadata.");

            var resolvedApprovalRec = await window.ResolvePendingWorkApprovalAsync(
                pendingApprovalRec.Id, CodexApprovalDecision.Accept);
            Require(resolvedApprovalRec is not null &&
                    resolvedApprovalRec.Status == WorkApprovalStatus.Resolved &&
                    resolvedApprovalRec.Decision == CodexApprovalDecision.Accept,
                "ResolvePendingWorkApprovalAsync did not resolve pending approval to Accept.");

            await window.WaitForStreamForSelfCheckAsync();
            window.ConfigureCodexOverridesForSelfCheck(null, null);

            var codexWorkTurns = await window.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(codexWorkThread.Id));
            Require(codexWorkTurns.Last().Status == "complete" &&
                    window.PendingWorkApprovalCount == 0 &&
                    window.SelectedTaskApprovals.Any(a => a.Id == pendingApprovalRec.Id && a.Decision == CodexApprovalDecision.Accept),
                "Completed Work mode Codex turn did not persist resolved approval in task history.");

            // Verify Work-mode Codex approval non-deadlock when the selected task or selected step on the thread is Cancelled (BUG-M4T5-05)
            var cancelledCodexThread = await window.CreateNewThreadInternalAsync();
            await window.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            var cancelledPriorTask = await window.CreateWorkTaskInUiAsync("Cancelled Prior Codex Task", bindToCurrentThread: true);
            var cancelledPriorResult = await window.StopSelectedWorkTaskOrCommandsAsync();
            Require(cancelledPriorResult is not null &&
                    window.SelectedWorkTask?.Id == cancelledPriorTask.Id &&
                    window.SelectedWorkTask.Status == WorkTaskStatus.Cancelled,
                "Failed to prepare Cancelled selected Work task for Codex approval non-deadlock check.");
            var blockedReconcileOnCancelled = await window.ReconcileSelectedWorkTaskAsync();
            Require(blockedReconcileOnCancelled is null && window.NoticePanel.IsVisible,
                "ReconcileSelectedWorkTaskAsync on Cancelled task did not surface WorkspaceException notice cleanly.");
            var editableOnCancelledTask = window.GetEditableSelectedTaskAndStepIds();
            Require(editableOnCancelledTask.TaskId is null && editableOnCancelledTask.StepId is null,
                "GetEditableSelectedTaskAndStepIds did not sanitize Cancelled task selection to null.");
            window.ClearNoticeInUi();
            var adHocReadOnCancelled = await window.ExecuteWorkReadInUiAsync(
                "notes.md", "file", editableOnCancelledTask.TaskId, editableOnCancelledTask.StepId, throwOnError: true);
            Require(adHocReadOnCancelled is not null &&
                    !window.NoticePanel.IsVisible &&
                    (adHocReadOnCancelled.Content ?? "").Contains("AlphaHeading", StringComparison.Ordinal),
                "Ad-hoc Work read failed or raised an error notice when a Cancelled task was selected.");

            window.ConfigureCodexOverridesForSelfCheck(
                clientFactory: _ => Task.FromResult(new CodexAppServerClient(new SelfCheckCodexTransport(exhaustQuota: false))),
                approvalApprover: null);
            window.Composer.Text = "Verify Codex turn attaches cleanly after cancelling prior task";
            await window.StartReplyAsync(regenerate: false);

            approvalWaitSw.Restart();
            while (window.PendingWorkApprovalCount == 0 && approvalWaitSw.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(15);
            }
            Require(window.PendingWorkApprovalCount == 1 &&
                    window.SelectedWorkTask is not null &&
                    window.SelectedWorkTask.Id != cancelledPriorTask.Id &&
                    window.SelectedWorkTask.Status != WorkTaskStatus.Cancelled,
                "Work mode Codex turn deadlocked or failed to attach approval to a non-cancelled task after prior task cancellation.");

            var postCancelTask = window.SelectedWorkTask!;
            var postCancelPending = window.SelectedTaskApprovals.Single(a => a.Status == WorkApprovalStatus.Pending);
            _ = await window.ResolvePendingWorkApprovalAsync(postCancelPending.Id, CodexApprovalDecision.Accept);
            await window.WaitForStreamForSelfCheckAsync();

            var cancelledStepDraft = await window.AddWorkStepInUiAsync(
                postCancelTask.Id,
                new WorkStepDraft("Individually cancelled step", WorkStepKind.Command, ".", "Test cancelled step selection", "op-m5-codex-cstep"));
            var cstepPreview = await window.CreateCommandPreviewInUiAsync(
                executable: pingExePath,
                arguments: ["-n", "20", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Stop single command step before Codex prompt",
                timeoutMs: 25000,
                maxOutputBytes: 8192,
                taskId: postCancelTask.Id,
                stepId: cancelledStepDraft.Id,
                operationId: cancelledStepDraft.OperationId);
            _ = await window.StartCommandPreviewInUiAsync(cstepPreview.CommandRunId, throwOnError: true);
            _ = await window.StopRunningCommandInUiAsync(cstepPreview.CommandRunId);
            Require(window.SelectedWorkTask?.Id == postCancelTask.Id &&
                    window.SelectedWorkTask.Status != WorkTaskStatus.Cancelled &&
                    window.SelectedWorkTask.Steps.Single(s => s.Id == cancelledStepDraft.Id).Status == WorkStepStatus.Cancelled,
                "Expected individually Cancelled step on active Work task.");

            window.ConfigureCodexOverridesForSelfCheck(
                clientFactory: _ => Task.FromResult(new CodexAppServerClient(new SelfCheckCodexTransport(exhaustQuota: false))),
                approvalApprover: (_, _) => Task.FromResult(CodexApprovalDecision.Accept));
            window.Composer.Text = "Verify Codex turn ignores selected Cancelled step without deadlocking";
            await window.StartReplyAsync(regenerate: false);
            await window.WaitForStreamForSelfCheckAsync();
            window.ConfigureCodexOverridesForSelfCheck(null, null);

            var afterCancelledStepTurns = await window.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(cancelledCodexThread.Id));
            Require(afterCancelledStepTurns.Last().Status == "complete" &&
                    window.SelectedTaskApprovals.Count == 2 &&
                    window.SelectedTaskApprovals.All(a => a.StepId != cancelledStepDraft.Id && a.Status == WorkApprovalStatus.Resolved),
                "Work mode Codex turn with Cancelled step selected deadlocked or bound approval to a Cancelled step.");
            passed++;

            // 8f. Milestone 5 — Cross-project isolation, cold-restart recovery, reconciliation & single execution per approved action (m5-resume, m5-accept)
            await window.SwitchProjectContextAsync(projBeta.Id);
            await window.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            Require(window.CurrentProjectTasksForSelfCheck.Count == 0 &&
                    window.TasksPopoverButton.Content?.ToString() == "Tasks",
                "Switching to Beta Project leaked Alpha Project Work tasks.");

            await window.SwitchProjectContextAsync(projAlpha.Id);
            Require(window.ActiveSurfaceMode == WorkSurfaceMode.Work && window.WorkScrollViewer.IsVisible,
                "Switching back to Alpha Project did not restore Work surface mode.");

            var acceptTask = await window.CreateWorkTaskInUiAsync("End-to-End Release Acceptance Task", bindToCurrentThread: true);
            acceptanceTaskId = acceptTask.Id;
            var acceptStep1 = await window.AddWorkStepInUiAsync(
                acceptTask.Id,
                new WorkStepDraft("Inspect notes.md baseline", WorkStepKind.Read, "notes.md", null, "op-accept-read-1"));
            acceptanceStep1Id = acceptStep1.Id;
            var acceptRead = await window.ExecuteWorkReadInUiAsync(
                "notes.md", "file", acceptTask.Id, acceptStep1.Id, acceptStep1.OperationId, throwOnError: true);
            Require(acceptRead is not null, "Acceptance Step 1 read failed.");

            var acceptCrashStep = await window.AddWorkStepInUiAsync(
                acceptTask.Id,
                new WorkStepDraft("Crash-window landed write", WorkStepKind.Write, "CRASH_LANDED.md", null, "op-accept-crash-landed"));
            acceptanceCrashLandedStepId = acceptCrashStep.Id;
            const string crashLandedContent = "# Crash Window Landed\nReconciled from disk SHA-256 without duplicate write.\n";
            await window.StageWorkFileChangeInUiAsync(
                "CRASH_LANDED.md",
                crashLandedContent,
                acceptTask.Id,
                acceptCrashStep.Id,
                acceptCrashStep.OperationId);

            var acceptStep2 = await window.AddWorkStepInUiAsync(
                acceptTask.Id,
                new WorkStepDraft("Commit RELEASE_ACCEPT.md", WorkStepKind.Write, "RELEASE_ACCEPT.md", null, "op-accept-write-2"));
            acceptanceStep2Id = acceptStep2.Id;
            await window.StageWorkFileChangeInUiAsync(
                "RELEASE_ACCEPT.md",
                "# Milestone 5 Release Acceptance\nAll approved operations executed exactly once.\n",
                acceptTask.Id,
                acceptStep2.Id,
                acceptStep2.OperationId);

            await Task.Delay(10);
            window.Composer.Text = "Cold restart 🌸 draft";
            window.Composer.SelectionStart = 15;
            window.Composer.SelectionEnd = 5;

            await window.DisposeStoresForSelfCheckAsync();
            firstWindowDisposed = true;
        }
        finally
        {
            if (!firstWindowDisposed)
                await window.DisposeStoresForSelfCheckAsync();
        }

        // Simulate both a crash-window landed write (CRASH_LANDED.md already on disk while step='committing')
        // and an interrupted uncommitted step (acceptanceStep2Id='running') before reopening cold MainWindow (window2)
        await File.WriteAllTextAsync(
            Path.Combine(wsAlphaDir, "CRASH_LANDED.md"),
            "# Crash Window Landed\nReconciled from disk SHA-256 without duplicate write.\n",
            Utf8NoBom);
        using (var crashConn = new SqliteConnection($"Data Source={Path.Combine(profileDir, "workspace.db")};Pooling=False"))
        {
            crashConn.Open();
            using var cmd = crashConn.CreateCommand();
            cmd.CommandText = """
                UPDATE work_steps SET status = 'committing' WHERE id = $cid;
                UPDATE work_steps SET status = 'running' WHERE id = $sid;
                UPDATE work_tasks SET status = 'running' WHERE id = $tid;
                """;
            cmd.Parameters.AddWithValue("$cid", acceptanceCrashLandedStepId);
            cmd.Parameters.AddWithValue("$sid", acceptanceStep2Id);
            cmd.Parameters.AddWithValue("$tid", acceptanceTaskId);
            cmd.ExecuteNonQuery();
        }

        var window2 = new MainWindow(fixtureHandler, vault, profileDir);
        try
        {
            await window2.InitializeForSelfCheckAsync();
            Require(window2.ActiveProject?.Id == projAlphaId,
                "Cold MainWindow reopen did not restore Alpha Project.");
            Require(window2.ActiveSurfaceMode == WorkSurfaceMode.Work && window2.WorkScrollViewer.IsVisible,
                "Cold MainWindow reopen did not restore Work surface mode.");
            Require(window2.Composer.Text == "Cold restart 🌸 draft" &&
                    window2.Composer.SelectionStart == 15 &&
                    window2.Composer.SelectionEnd == 5,
                $"Cold MainWindow reopen did not restore Unicode draft & selection ('{window2.Composer.Text}', {window2.Composer.SelectionStart}..{window2.Composer.SelectionEnd}).");

            var persistedCodexApprovals = await window2.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.ListWorkApprovals(codexApprovalTaskId));
            Require(persistedCodexApprovals.Count == 1 &&
                    persistedCodexApprovals[0].Source == WorkApprovalSource.CodexNative &&
                    persistedCodexApprovals[0].Decision == CodexApprovalDecision.Accept,
                "CodexNative approval record did not survive cold restart in workspace.db.");

            Require(window2.SelectedWorkTask?.Id == acceptanceTaskId,
                "Cold MainWindow reopen did not restore selected acceptance Work task.");

            var recReport = await window2.ReconcileSelectedWorkTaskAsync();
            Require(recReport is not null &&
                    recReport.AlreadyCompletedStepIds.Contains(acceptanceStep1Id) &&
                    recReport.ReconciledFromDiskStepIds.Contains(acceptanceCrashLandedStepId) &&
                    recReport.PendingRetryStepIds.Contains(acceptanceStep2Id),
                "ReconcileSelectedWorkTaskAsync did not distinguish already-completed, disk-reconciled, and pending-retry steps.");

            var resumeReport = await window2.ResumeSelectedWorkTaskAsync();
            string releaseAcceptPath = Path.Combine(wsAlphaDir, "RELEASE_ACCEPT.md");
            Require(resumeReport is not null &&
                    resumeReport.SkippedStepIds.Contains(acceptanceStep1Id) &&
                    resumeReport.SkippedStepIds.Contains(acceptanceCrashLandedStepId) &&
                    resumeReport.ExecutedStepIds.Count == 1 &&
                    resumeReport.ExecutedStepIds.Contains(acceptanceStep2Id) &&
                    resumeReport.Task.Status == WorkTaskStatus.Completed &&
                    File.Exists(releaseAcceptPath),
                "ResumeSelectedWorkTaskAsync did not skip reconciled completed steps and finish remaining approved step.");
            Require(resumeReport is not null &&
                    resumeReport.Task.Steps.All(s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                "Approved steps in resumed task did not maintain ExecutionCount == 1 (at-most-once execution violated).");
            passed++;
        }
        finally
        {
            await window2.DisposeStoresForSelfCheckAsync();
        }

        // 8. Confirm deterministic lock disposal (stores can immediately reopen without IOException)
        using (var reopenedChat = new ChatStore(Path.Combine(profileDir, "conversations.db")))
        using (var reopenedWs = new WorkspaceStore(profileDir))
        {
            Require(reopenedChat.ListConnections().Count == 8, "Connections did not persist after MainWindow disposal.");
            Require(reopenedWs.ListProjects().Count == 2, "Projects did not persist after MainWindow disposal.");
        }
        passed++;
        if (timingsMs is not null) { timingsMs["s1_core_m5"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        // ==================== M3 Agentic Work UI Self-Checks (8g–8k) ====================
        Volatile.Write(ref _currentPhase, "s8_m3");
        passed += await ExecuteM3AgenticUiChecksAsync(runDir);
        if (timingsMs is not null) { timingsMs["s8_m3"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        // ==================== M6 Artifact & Interactive Document Preview UI Self-Checks (9a–9d) ====================
        Volatile.Write(ref _currentPhase, "s9_m6");
        passed += await ExecuteM6ArtifactPreviewChecksAsync(runDir);
        if (timingsMs is not null) { timingsMs["s9_m6"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        // ==================== Milestone 2A UX Overhaul & Artifact Stream Polish Self-Checks (10a–10e) ====================
        Volatile.Write(ref _currentPhase, "s10_m2a");
        passed += await ExecuteM5M6Milestone2AUiChecksAsync(runDir);
        if (timingsMs is not null) { timingsMs["s10_m2a"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        // ==================== Milestone 2B Contextual Workbench, Scaling & Vector PDF Self-Checks (11a–11d) ====================
        Volatile.Write(ref _currentPhase, "s11_m2b");
        passed += await ExecuteM5M6Milestone2BUiChecksAsync(runDir);
        if (timingsMs is not null) { timingsMs["s11_m2b"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        // ==================== Milestone 7 Connectors, Isolated Plugin Host & MCP Self-Checks (12a–12e) ====================
        Volatile.Write(ref _currentPhase, "s12_m7");
        passed += await ExecuteM7ConnectorUiChecksAsync(runDir);
        if (timingsMs is not null) { timingsMs["s12_m7"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        // ==================== Milestone 8 Browser, Computer Use / UIA, Host, PowerShell & Voice Self-Checks (13a–13e) ====================
        Volatile.Write(ref _currentPhase, "s13_m8");
        passed += await ExecuteM8AutomationUiChecksAsync(runDir, snapshotDir);
        if (timingsMs is not null) { timingsMs["s13_m8"] = swPhase.ElapsedMilliseconds; swPhase.Restart(); }

        Volatile.Write(ref _currentPhase, "completed");

        return passed;
    }

    private static async Task WaitForPendingWorkApprovalAsync(
        MainWindow win,
        string? previousApprovalIdToClear = null,
        int timeoutMs = 6000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            bool hasFreshPending = win.SelectedTaskApprovals.Any(a =>
                a.Status == WorkApprovalStatus.Pending &&
                (previousApprovalIdToClear is null || !string.Equals(a.Id, previousApprovalIdToClear, StringComparison.Ordinal)));
            if (hasFreshPending)
            {
                await win.RefreshWorkSurfaceAsync(preferTaskId: win.SelectedWorkTask?.Id);
                Dispatcher.UIThread.RunJobs();
                return;
            }
            await Task.Delay(15);
        }

        throw new TimeoutException(
            $"Timed out after {timeoutMs} ms waiting for pending Work approval (taskStatus={win.SelectedWorkTask?.Status}, pendingCount={win.PendingWorkApprovalCount}).");
    }

    private static bool ContainsLogicalDescendant(Avalonia.LogicalTree.ILogical? root, Control target)
    {
        if (root is null)
            return false;
        if (ReferenceEquals(root, target))
            return true;

        foreach (var child in root.LogicalChildren)
        {
            if (ContainsLogicalDescendant(child, target))
                return true;
        }
        return false;
    }

    private static Control? FindLogicalDescendantByTag(Avalonia.LogicalTree.ILogical? root, object expectedTag)
    {
        if (root is Control ctrl && Equals(ctrl.Tag, expectedTag))
            return ctrl;
        if (root is null)
            return null;

        foreach (var child in root.LogicalChildren)
        {
            if (FindLogicalDescendantByTag(child, expectedTag) is { } match)
                return match;
        }
        return null;
    }

    private static WorkProjectTreeNode? FindTreeNodeByPath(IReadOnlyList<WorkProjectTreeNode> nodes, string relPath)
    {
        foreach (var n in nodes)
        {
            if (string.Equals(n.RelativePath.Replace('\\', '/'), relPath, StringComparison.OrdinalIgnoreCase))
                return n;
            if (n.Children.Count > 0 && FindTreeNodeByPath(n.Children, relPath) is { } childMatch)
                return childMatch;
        }
        return null;
    }

    private static async Task<int> ExecuteM3AgenticUiChecksAsync(string runDir)
    {
        int m3Passed = 0;
        string m3ProfileDir = Path.Combine(runDir, "profile-m3-agentic");
        string wsGammaDir = Path.Combine(runDir, "ws-gamma");
        Directory.CreateDirectory(m3ProfileDir);
        Directory.CreateDirectory(Path.Combine(wsGammaDir, "src"));
        Directory.CreateDirectory(Path.Combine(wsGammaDir, "docs"));
        Directory.CreateDirectory(Path.Combine(wsGammaDir, "secret"));
        Directory.CreateDirectory(Path.Combine(wsGammaDir, "assets"));

        string gammaCodePath = Path.Combine(wsGammaDir, "src", "gamma.cs");
        const string initialGammaCode = "namespace Gamma;\npublic sealed class Service\n{\n    public int Compute() => 1;\n}\n";
        await File.WriteAllTextAsync(gammaCodePath, initialGammaCode, Utf8NoBom);

        string gammaDocPath = Path.Combine(wsGammaDir, "docs", "guide.md");
        const string initialGammaDoc = "# Gamma Guide\n\nInitial prose architecture paragraph for document diff verification.\n";
        await File.WriteAllTextAsync(gammaDocPath, initialGammaDoc, Utf8NoBom);

        string secretKeyPath = Path.Combine(wsGammaDir, "secret", "key.txt");
        await File.WriteAllTextAsync(secretKeyPath, "TOP_SECRET_CANARY_99", Utf8NoBom);

        string binaryBlobPath = Path.Combine(wsGammaDir, "assets", "blob.bin");
        await File.WriteAllBytesAsync(binaryBlobPath, [0x00, 0xFF, 0x89, 0x50, 0x4E, 0x47, 0xDE, 0xAD]);

        string outsideEscapePath = Path.Combine(runDir, "outside.txt");
        await File.WriteAllTextAsync(outsideEscapePath, "OUTSIDE_WORKSPACE_CANARY", Utf8NoBom);

        var m3Vault = new DpapiIsolatedCredentialStore(m3ProfileDir);
        m3Vault.SaveKey("conn-m3-compat", "sk-m3-compat-key");
        var m3Handler = new SelfCheckLoopbackHandler();
        var windowM3 = new MainWindow(m3Handler, m3Vault, m3ProfileDir);

        try
        {
            await windowM3.InitializeForSelfCheckAsync(_ => Task.FromResult(true));

            // 8g. Unified Work stream, always-visible ComposerModelButton, WorkPolicyPicker, PlanFirst/Ask/Auto, API/Codex loops & @-mention/Deny guards
            Require(windowM3.ComposerModelButton.IsVisible && windowM3.ComposerModelMenuPanel.Children.Count >= 1,
                "ComposerModelButton was not visible in Chat mode when local DemoConnection was selected.");

            var (compatM3Conn, codexM3Conn) = await windowM3.RunInStoresForSelfCheckAsync((chat, _) =>
            {
                var cCompat = chat.SaveConnection(new ChatConnection(
                    "conn-m3-compat", "M3 Loopback API", "qwen2.5-coder", "compatible",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.LocalEndpoint,
                    EndpointOrigin: "http://127.0.0.1:11434",
                    EndpointBaseUrl: "http://127.0.0.1:11434/v1",
                    Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: true, Attachments: true, Tools: true, Citations: false, Audio: false)));
                var cCodex = chat.SaveConnection(new ChatConnection(
                    "conn-m3-codex", "M3 Codex Session", "gpt-5-codex", "codex",
                    AccessKind: ConnectionAccessKind.SubscriptionSession,
                    BillingKind: BillingProfileKind.PersonalSubscription));
                return (cCompat, cCodex);
            });
            await windowM3.LoadConnectionsAsync();

            var projGamma = await windowM3.CreateAndActivateProjectAsync("Gamma Project", wsGammaDir, "Keep Gamma clean and deterministic.");
            await windowM3.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);

            Require(windowM3.ComposerModelButton.IsVisible && windowM3.WorkPolicyPicker.IsVisible && windowM3.WorkPolicyPicker.Items.Count == 3,
                "ComposerModelButton and 3-option WorkPolicyPicker were not visible in Work mode.");
            Require(AutomationProperties.GetName(windowM3.Composer) == "Message",
                "Composer lost AutomationProperties.Name='Message' in unified Work surface.");
            Require(!ContainsLogicalDescendant(windowM3.WorkScrollViewer, windowM3.WorkStagedChangesPicker) &&
                    !ContainsLogicalDescendant(windowM3.WorkScrollViewer, windowM3.WorkCommandRunsPicker) &&
                    ContainsLogicalDescendant(windowM3.WorkScrollViewer, windowM3.WorkStreamItemsPanel),
                "WorkScrollViewer still contained stacked manual CRUD form controls instead of unified conversation stream.");

            // 8g.1 PlanFirst: explores & updates plan banner, pauses before edits/commands until approved
            await windowM3.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.PlanFirst);
            Require(windowM3.SelectedWorkExecutionPolicy == WorkExecutionPolicy.PlanFirst, "Failed to select PlanFirst policy.");

            windowM3.Composer.Text = "Explore @src/gamma.cs and update implementation";
            await windowM3.StartReplyAsync(regenerate: false);
            await WaitForPendingWorkApprovalAsync(windowM3);

            Require(windowM3.SelectedWorkTask is not null &&
                    windowM3.SelectedWorkTask.Status == WorkTaskStatus.AwaitingApproval &&
                    windowM3.SelectedWorkTask.Steps.Count >= 3 &&
                    windowM3.ApprovePlanBannerButton.IsVisible &&
                    !windowM3.WorkApprovalsPanel.IsVisible &&
                    windowM3.WorkApprovalsPanel.Children.Count == 0 &&
                    CollectAllVisibleText(windowM3.WorkStreamItemsPanel).Contains("Approve plan", StringComparison.OrdinalIgnoreCase) &&
                    windowM3.WorkAttentionQueuePanel.Children.Count >= 1,
                "PlanFirst did not auto-populate task steps and pause with inline plan approval in WorkStreamItemsPanel + banner + attention queue.");
            Require((await File.ReadAllTextAsync(gammaCodePath, Utf8NoBom)) == initialGammaCode,
                "PlanFirst modified src/gamma.cs on disk before plan approval.");

            var pendingPlanApproval = windowM3.SelectedTaskApprovals.Single(static a => a.Status == WorkApprovalStatus.Pending);
            _ = await windowM3.ResolveWorkPolicyApprovalInUiAsync(pendingPlanApproval.Id, "allow_once", autoResume: true);
            await windowM3.WaitForStreamForSelfCheckAsync();

            Require(windowM3.SelectedWorkTask!.Status == WorkTaskStatus.Completed &&
                    (await File.ReadAllTextAsync(gammaCodePath, Utf8NoBom)) != initialGammaCode,
                "Approving plan in UI did not auto-resume and complete src/gamma.cs update.");

            // 8g.2 AskBeforeEditsAndCommands: auto-explores, pauses at write approval, then pauses at command approval on a single continuous agent run
            var askProjDir = Path.Combine(runDir, "ws-gamma-ask");
            Directory.CreateDirectory(askProjDir);
            string askDocPath = Path.Combine(askProjDir, "notes.md");
            const string initialAskDoc = "# Ask Mode Notes\nBaseline line.\n";
            await File.WriteAllTextAsync(askDocPath, initialAskDoc, Utf8NoBom);

            var projAsk = await windowM3.CreateAndActivateProjectAsync("Gamma Ask Project", askProjDir, "");
            await windowM3.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await windowM3.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AskBeforeEditsAndCommands);

            windowM3.Composer.Text = "Update @notes.md and run verification check";
            await windowM3.StartReplyAsync(regenerate: false);
            await WaitForPendingWorkApprovalAsync(windowM3);

            Require(windowM3.SelectedWorkTask is { Status: WorkTaskStatus.AwaitingApproval } &&
                    (await File.ReadAllTextAsync(askDocPath, Utf8NoBom)) == initialAskDoc,
                "AskBeforeEditsAndCommands did not pause before writing notes.md.");
            var writeApproval = windowM3.SelectedTaskApprovals.Single(static a => a.Status == WorkApprovalStatus.Pending);
            Require(writeApproval.RequestIdKey.StartsWith("write:", StringComparison.OrdinalIgnoreCase),
                $"Expected pending write approval, got '{writeApproval.RequestIdKey}'.");

            _ = await windowM3.ResolveWorkPolicyApprovalInUiAsync(writeApproval.Id, "allow_project", autoResume: true);
            await WaitForPendingWorkApprovalAsync(windowM3, previousApprovalIdToClear: writeApproval.Id);

            Require(windowM3.SelectedWorkTask is { Status: WorkTaskStatus.AwaitingApproval } &&
                    (await File.ReadAllTextAsync(askDocPath, Utf8NoBom)) != initialAskDoc,
                "Resolving write approval did not commit notes.md and pause at command approval.");
            var cmdApproval = windowM3.SelectedTaskApprovals.Single(static a => a.Status == WorkApprovalStatus.Pending);
            Require(cmdApproval.RequestIdKey.StartsWith("command:", StringComparison.OrdinalIgnoreCase),
                $"Expected pending command approval, got '{cmdApproval.RequestIdKey}'.");

            _ = await windowM3.ResolveWorkPolicyApprovalInUiAsync(cmdApproval.Id, "allow_once", autoResume: true);
            await windowM3.WaitForStreamForSelfCheckAsync();
            Require(windowM3.SelectedWorkTask is { Status: WorkTaskStatus.Completed } &&
                    windowM3.CurrentProjectAgentRuns.Count(r => r.TaskId == windowM3.SelectedWorkTask.Id && r.ParentAgentRunId is null) == 1,
                "Resolving command approval did not complete AskBeforeEditsAndCommands Work task on a single Primary Work Agent run.");

            // Switch back to Gamma Project & AutoWithinProjectScope: verify collapsible stream blocks, API tool loop, Codex adapter & scope/Deny guards
            await windowM3.SwitchProjectContextAsync(projGamma.Id);
            await windowM3.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await windowM3.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);

            windowM3.Composer.Text = "Update @docs/guide.md prose documentation and run check";
            await windowM3.StartReplyAsync(regenerate: false);
            await windowM3.WaitForStreamForSelfCheckAsync();

            var streamActivities = windowM3.CurrentWorkStreamActivities;
            Require(streamActivities.Any(static a => a.Kind == WorkActivityKind.Thinking) &&
                    streamActivities.Any(static a => a.Kind == WorkActivityKind.Read) &&
                    streamActivities.Any(static a => a.Kind == WorkActivityKind.Search) &&
                    streamActivities.Any(static a => a.Kind == WorkActivityKind.Edit && (a.LinesAdded > 0 || a.LinesRemoved > 0)) &&
                    streamActivities.Any(static a => a.Kind == WorkActivityKind.Command) &&
                    streamActivities.Any(static a => a.Kind == WorkActivityKind.Subagent),
                "Unified Work stream did not record Thinking, Read, Search, Edit (+/-), Command, and Subagent activities.");
            Require(FindLogicalDescendantByTag(windowM3.WorkStreamItemsPanel, "edited-files-summary") is not null,
                "Unified Work stream did not render inline 'Edited N files (+X -Y)' summary card.");

            windowM3.ScrollWorkStreamToBottom();
            Dispatcher.UIThread.RunJobs();
            var thinkingAct = streamActivities.Last(static a => a.Kind == WorkActivityKind.Thinking);
            Require(!windowM3.IsActivityBlockExpanded(thinkingAct.Id), "Thinking activity block should be collapsed by default.");
            Require(windowM3.ToggleActivityBlockExpandedInUi(thinkingAct.Id) &&
                    FindLogicalDescendantByTag(windowM3.WorkStreamItemsPanel, "activity-body:" + thinkingAct.Id) is { IsVisible: true },
                "Toggling Thinking block did not expand its reasoning body in WorkStreamItemsPanel.");
            Require(!windowM3.ToggleActivityBlockExpandedInUi(thinkingAct.Id) &&
                    FindLogicalDescendantByTag(windowM3.WorkStreamItemsPanel, "activity-body:" + thinkingAct.Id) is { IsVisible: false },
                "Re-toggling Thinking block did not collapse its body.");

            Require(windowM3.CurrentWorkStepGroupKeys.Count >= 1,
                "Consecutive completed exploratory/command tool steps did not collapse into a quiet step group.");
            var groupedReadAct = streamActivities.Last(static a => a.Kind == WorkActivityKind.Read);
            string latestGroupKey = "step-group:" + groupedReadAct.Id;
            Require(windowM3.CurrentWorkStepGroupKeys.Contains(latestGroupKey, StringComparer.Ordinal) &&
                    FindLogicalDescendantByTag(windowM3.WorkStreamItemsPanel, "step-group-body:" + latestGroupKey) is { IsVisible: false },
                "Collapsible Read+Search step group should be collapsed by default.");
            Require(windowM3.ToggleActivityBlockExpandedInUi(groupedReadAct.Id) &&
                    FindLogicalDescendantByTag(windowM3.WorkStreamItemsPanel, "step-group-body:" + latestGroupKey) is { IsVisible: true } &&
                    FindLogicalDescendantByTag(windowM3.WorkStreamItemsPanel, "activity-body:" + groupedReadAct.Id) is { IsVisible: true },
                "Toggling grouped Read activity did not auto-expand parent step group and expand child body.");
            Require(!windowM3.ToggleActivityBlockExpandedInUi(groupedReadAct.Id) &&
                    !windowM3.ToggleStepGroupExpandedInUi(latestGroupKey) &&
                    FindLogicalDescendantByTag(windowM3.WorkStreamItemsPanel, "step-group-body:" + latestGroupKey) is { IsVisible: false },
                "ToggleStepGroupExpandedInUi did not collapse expanded step group.");

            // API loopback multi-turn tool loop in Work mode
            m3Handler.EnqueueSse(
                "data: {\"id\":\"cmpl-w1\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"Reading src/gamma.cs first.\"}}]}\n\n" +
                "data: {\"id\":\"cmpl-w1\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_gamma_1\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"src/gamma.cs\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                "data: [DONE]\n\n");
            m3Handler.EnqueueSse(
                "data: {\"id\":\"cmpl-w2\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"API loopback Work tool loop verified gamma.cs.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":48,\"completion_tokens\":12}}\n\n" +
                "data: [DONE]\n\n");

            _ = await windowM3.CreateNewThreadInternalAsync();
            await windowM3.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await windowM3.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);
            _ = await windowM3.ApplyConnectionSelectionAsync(windowM3.SelectedConnection, compatM3Conn);
            Require(windowM3.ComposerModelButton.IsVisible, "ComposerModelButton hid when switching to single-model API connection.");
            windowM3.Composer.Text = "Inspect src/gamma.cs via API tool loop";
            await windowM3.StartReplyAsync(regenerate: false);
            await windowM3.WaitForStreamForSelfCheckAsync();
            var apiTurns = await windowM3.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(windowM3.CurrentThread!.Id));
            Require(apiTurns.Last().Text.Contains("API loopback Work tool loop verified gamma.cs.", StringComparison.Ordinal),
                "Work mode API tool loop did not complete multi-turn tool call and assistant synthesis.");

            // CodexWorkSessionAdapter route in Work mode (without legacy _codexClientFactoryOverride)
            _ = await windowM3.CreateNewThreadInternalAsync();
            await windowM3.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await windowM3.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);
            windowM3.ConfigureCodexOverridesForSelfCheck(
                clientFactory: null,
                approvalApprover: (_, _) => Task.FromResult(CodexApprovalDecision.Accept));
            windowM3.ConfigureCodexWorkTransportForSelfCheck(
                (_, _, _) => Task.FromResult<ICodexRpcTransport>(new SelfCheckCodexTransport(exhaustQuota: false)));
            _ = await windowM3.ApplyConnectionSelectionAsync(windowM3.SelectedConnection, codexM3Conn);
            windowM3.Composer.Text = "Run CodexWorkSessionAdapter turn";
            await windowM3.StartReplyAsync(regenerate: false);
            await windowM3.WaitForStreamForSelfCheckAsync();
            windowM3.ConfigureCodexWorkTransportForSelfCheck(null);
            windowM3.ConfigureCodexOverridesForSelfCheck(null, null);
            var codexAdapterTurns = await windowM3.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(windowM3.CurrentThread!.Id));
            Require(codexAdapterTurns.Last().Text.Contains("Codex Plus Work session verified.", StringComparison.Ordinal),
                "CodexWorkSessionAdapter did not complete Work turn via MainWindow.");

            // Switch back to local DemoConnection & verify @../outside.txt escape guard + narrower Read Deny precedence
            _ = await windowM3.CreateNewThreadInternalAsync();
            await windowM3.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await windowM3.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);
            var localDemoConn = windowM3.AllMenuConnectionsForSelfCheck.First(static c => c.Provider == "local");
            _ = await windowM3.ApplyConnectionSelectionAsync(windowM3.SelectedConnection, localDemoConn);

            windowM3.Composer.Text = "Read @../outside.txt and summarize";
            await windowM3.StartReplyAsync(regenerate: false);
            await windowM3.WaitForStreamForSelfCheckAsync();
            Require(windowM3.NoticePanel.IsVisible &&
                    !(windowM3.Notice.Text ?? "").Contains("OUTSIDE_WORKSPACE_CANARY", StringComparison.Ordinal),
                "AutoWithinProjectScope did not block @../outside.txt escape with notice.");

            _ = await windowM3.RecordWorkGrantInUiAsync(
                WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secret/key.txt", reason: "Protect secret directory");
            windowM3.Composer.Text = "Inspect @secret/key.txt";
            await windowM3.StartReplyAsync(regenerate: false);
            await windowM3.WaitForStreamForSelfCheckAsync();
            var turnsAfterSecret = await windowM3.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(windowM3.CurrentThread!.Id));
            Require(turnsAfterSecret.All(static t => !t.Text.Contains("TOP_SECRET_CANARY_99", StringComparison.Ordinal)),
                "Narrower Read Deny grant failed to prevent reading secret/key.txt in AutoWithinProjectScope.");
            m3Passed++;

            // 8h. Agents & Thinking menu & inspector: parent -> child -> grandchild + sibling hierarchy, telemetry & independent subtree Stop
            await windowM3.OpenWorkDockTabAsync("agents");
            string? activeTaskId = windowM3.SelectedWorkTask?.Id;

            var parentAgent = await windowM3.StartSubagentInUiAsync(new WorkSubagentRequest(
                ProjectId: projGamma.Id,
                TaskId: activeTaskId,
                ThreadId: windowM3.CurrentThread?.Id,
                RoleName: "Lead Coordinator",
                Objective: "Coordinate Gamma subsystem verification",
                SimulateDurationMs: 400), background: true);

            var child1Agent = await windowM3.StartSubagentInUiAsync(new WorkSubagentRequest(
                ProjectId: projGamma.Id,
                TaskId: activeTaskId,
                ThreadId: windowM3.CurrentThread?.Id,
                ParentAgentRunId: parentAgent.Id,
                RoleName: "Backend Worker",
                Objective: "Analyze src/gamma.cs call graph",
                SimulateDurationMs: 400), background: true);

            var grandchildAgent = await windowM3.StartSubagentInUiAsync(new WorkSubagentRequest(
                ProjectId: projGamma.Id,
                TaskId: activeTaskId,
                ThreadId: windowM3.CurrentThread?.Id,
                ParentAgentRunId: child1Agent.Id,
                RoleName: "Deep Subworker",
                Objective: "Inspect edge-case invariants",
                SimulateDurationMs: 400), background: true);

            var child2Completed = await windowM3.StartSubagentInUiAsync(new WorkSubagentRequest(
                ProjectId: projGamma.Id,
                TaskId: activeTaskId,
                ThreadId: windowM3.CurrentThread?.Id,
                ParentAgentRunId: parentAgent.Id,
                RoleName: "Fast Sibling Auditor",
                Objective: "Quick lint check on docs/guide.md",
                SimulateDurationMs: 0), background: false);

            await windowM3.RefreshWorkSurfaceAsync(preferTaskId: activeTaskId);

            Require((windowM3.AgentsSummaryLabel.Text ?? "").Contains("active", StringComparison.OrdinalIgnoreCase),
                $"AgentsSummaryLabel did not display active subagent count: '{windowM3.AgentsSummaryLabel.Text}'.");
            Require(windowM3.AgentsHierarchyPanel.Children.Count >= 4 &&
                    windowM3.SelectedAgentInspectorPanel.IsVisible &&
                    (windowM3.SelectedAgentTokensLabel.Text ?? "").Contains("Total:", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(windowM3.SelectedAgentReasoningViewer.Text) &&
                    !string.IsNullOrWhiteSpace(windowM3.SelectedAgentToolOutputViewer.Text) &&
                    child2Completed.TotalTokens > 0,
                "Agents & Thinking inspector did not render hierarchy tree, model/token telemetry, reasoning trace, and tool outputs.");

            bool stoppedSubtree = await windowM3.StopAgentRunInUiAsync(child1Agent.Id);
            Require(stoppedSubtree, "StopAgentRunInUiAsync(child1) returned false.");

            var runsAfterChildStop = windowM3.CurrentProjectAgentRuns.ToDictionary(static r => r.Id, StringComparer.Ordinal);
            Require(runsAfterChildStop[child1Agent.Id].Status == WorkAgentRunStatus.Stopped &&
                    runsAfterChildStop[grandchildAgent.Id].Status == WorkAgentRunStatus.Stopped &&
                    runsAfterChildStop[parentAgent.Id].Status == WorkAgentRunStatus.Running &&
                    runsAfterChildStop[child2Completed.Id].Status == WorkAgentRunStatus.Completed,
                "Per-agent Stop on child1 did not stop child1+grandchild while leaving parent Running and sibling child2 Completed.");

            _ = await windowM3.StopAgentRunInUiAsync(parentAgent.Id);
            Require(windowM3.CurrentProjectAgentRuns.First(r => r.Id == parentAgent.Id).Status == WorkAgentRunStatus.Stopped,
                "Stopping parent agent run did not mark parent Stopped.");
            m3Passed++;

            // 8i. Resizable InspectorSplitter column-driven width clamping, close recovery & SQLite persistence + Tree panel + Changes panel
            Require(double.IsNaN(windowM3.WorkspaceInspectorPane.Width) &&
                    windowM3.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar &&
                    Math.Abs(windowM3.RootLayoutGrid.ColumnDefinitions[1].Width.Value - 1.0) < 0.01,
                "WorkspaceInspectorPane.Width must remain NaN and RootLayoutGrid Column 1 must remain 1* before resize.");
            var clampedLow = await windowM3.SetInspectorDockWidthInUiAsync(120, isOpen: true);
            Require(clampedLow is not null &&
                    double.IsNaN(windowM3.WorkspaceInspectorPane.Width) &&
                    windowM3.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar &&
                    Math.Abs(windowM3.GetEffectiveInspectorDockWidth() - MainWindow.MinInspectorDockWidth) < 0.5,
                $"Expected dock MinInspectorDockWidth clamp to {MainWindow.MinInspectorDockWidth}, got {windowM3.GetEffectiveInspectorDockWidth()}.");
            var resized520 = await windowM3.SetInspectorDockWidthInUiAsync(520, isOpen: true);
            Require(resized520 is not null &&
                    windowM3.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar &&
                    Math.Abs(windowM3.GetEffectiveInspectorDockWidth() - 520.0) < 0.5,
                $"Expected dock width 520, got {windowM3.GetEffectiveInspectorDockWidth()}.");
            var clampedHigh = await windowM3.SetInspectorDockWidthInUiAsync(1600, isOpen: true);
            double expectedMaxDock = windowM3.ComputeMaxInspectorDockWidth();
            Require(clampedHigh is not null &&
                    Math.Abs(windowM3.GetEffectiveInspectorDockWidth() - expectedMaxDock) < 0.5,
                $"Expected dock MaxWidth clamp to {expectedMaxDock}, got {windowM3.GetEffectiveInspectorDockWidth()}.");

            // Close dock after resize -> Column 2 & Column 3 collapse to 0 and center surface recovers 100% width with zero blank gap
            windowM3.ForceLayoutForSelfCheck(1360, 860);
            windowM3.RootLayoutGrid.Measure(new Size(1360, 860));
            windowM3.RootLayoutGrid.Arrange(new Rect(0, 0, 1360, 860));
            _ = await windowM3.SetInspectorDockWidthInUiAsync(520, isOpen: true);
            windowM3.RootLayoutGrid.Measure(new Size(1360, 860));
            windowM3.RootLayoutGrid.Arrange(new Rect(0, 0, 1360, 860));
            _ = await windowM3.SetInspectorDockWidthInUiAsync(520, isOpen: false);
            windowM3.RootLayoutGrid.Measure(new Size(1360, 860));
            windowM3.RootLayoutGrid.Arrange(new Rect(0, 0, 1360, 860));
            var centerSurfaceGrid = (Control)windowM3.RootLayoutGrid.Children[1];
            double sidebarActual = windowM3.LeftSidebarBorder.Bounds.Width;
            double rootActual = windowM3.RootLayoutGrid.Bounds.Width;
            Require(!windowM3.WorkspaceInspectorPane.IsVisible &&
                    !windowM3.InspectorSplitter.IsVisible &&
                    windowM3.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar &&
                    windowM3.RootLayoutGrid.ColumnDefinitions[2].Width.Value == 0.0 &&
                    windowM3.RootLayoutGrid.ColumnDefinitions[3].Width.Value == 0.0 &&
                    rootActual >= 1358.0 &&
                    Math.Abs(centerSurfaceGrid.Bounds.Width - (rootActual - sidebarActual)) < 2.0,
                $"Closing WorkspaceInspectorPane after resize left blank gap (rootW={rootActual:0.#}, centerW={centerSurfaceGrid.Bounds.Width:0.#}, sidebarW={sidebarActual:0.#}).");

            var savedDock = await windowM3.SetInspectorDockWidthInUiAsync(464, isOpen: true, activeTab: "tree");
            var dbDock = await windowM3.RunInStoresForSelfCheckAsync((_, ws) => ws.GetWorkUiPanelState(projGamma.Id));
            Require(savedDock is not null && dbDock is not null &&
                    Math.Abs(dbDock.DockWidth - 464.0) < 0.5 &&
                    dbDock.ActiveTab == "files" &&
                    dbDock.IsDockOpen &&
                    windowM3.InspectorSplitter.IsVisible,
                "Dock width and normalized active view did not persist to work_ui_panel_states or show InspectorSplitter.");

            var builtTree = await windowM3.RefreshWorkTreePanelAsync();
            Require(builtTree is not null, "RefreshWorkTreePanelAsync returned null.");
            var gammaNode = FindTreeNodeByPath(builtTree!.Nodes, "src/gamma.cs");
            Require(gammaNode is not null && gammaNode.WasRead && gammaNode.ChangeState != "none" && gammaNode.LinesAdded > 0,
                "Tree panel did not surface live Read and Modified (+LinesAdded) indicators on src/gamma.cs.");

            int rowsBeforeCollapse = windowM3.GetProjectTreeItemCount();
            bool srcExpandedAfterFirstToggle = await windowM3.ToggleTreeDirectoryExpandedInUiAsync("src");
            int rowsWhileCollapsed = windowM3.GetProjectTreeItemCount();
            bool srcExpandedAfterSecondToggle = await windowM3.ToggleTreeDirectoryExpandedInUiAsync("src");
            Require(!srcExpandedAfterFirstToggle && rowsWhileCollapsed < rowsBeforeCollapse &&
                    srcExpandedAfterSecondToggle && windowM3.GetProjectTreeItemCount() == rowsBeforeCollapse &&
                    windowM3.GetRealizedProjectTreeContainerCount() > 0,
                "Tree directory collapse/expand did not hide and restore nested file rows.");

            var quickTextPrev = await windowM3.PreviewTreeNodeInUiAsync("src/gamma.cs");
            Require(quickTextPrev is not null &&
                    windowM3.TreeQuickPreviewBox.IsVisible &&
                    (windowM3.TreeQuickPreviewViewer.Text ?? "").Contains("namespace Gamma", StringComparison.Ordinal),
                "Tree quick preview did not render text content for src/gamma.cs.");

            // Verify 32 MiB raster preview guard when previewing an image from Tree panel
            string oversizedTreeBmp = Path.Combine(wsGammaDir, "oversized-tree.bmp");
            try
            {
                await using (var fs = new FileStream(oversizedTreeBmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await fs.WriteAsync(CreateSampleBmpBytes());
                    fs.SetLength(MainWindow.MaxRasterPreviewBytes + 4096);
                }
                _ = await windowM3.PreviewTreeNodeInUiAsync("oversized-tree.bmp");
                Require(!windowM3.PreviewImageContainer.IsVisible &&
                        windowM3.PreviewUnsupportedLabel.IsVisible &&
                        (windowM3.PreviewUnsupportedLabel.Text ?? "").Contains("32 MiB", StringComparison.Ordinal),
                    "Tree image preview bypassed 32 MiB MaxRasterPreviewBytes guard.");
            }
            finally
            {
                if (File.Exists(oversizedTreeBmp))
                    File.Delete(oversizedTreeBmp);
            }

            windowM3.Composer.Text = "Check file ";
            windowM3.Composer.CaretIndex = windowM3.Composer.Text.Length;
            var mentionRes = await windowM3.InsertProjectMentionInUiAsync("src/gamma.cs");
            Require(mentionRes.MentionToken == "@src/gamma.cs" &&
                    (windowM3.Composer.Text ?? "").Contains("@src/gamma.cs", StringComparison.Ordinal),
                "Tree @-mention insertion did not insert @src/gamma.cs into Composer.");

            // Verify mid-surrogate CaretIndex (e.g. "@🚀" at CaretIndex = 2) clamps cleanly without splitting UTF-16 surrogates
            windowM3.Composer.Text = "@\uD83D\uDE80";
            windowM3.Composer.CaretIndex = 2;
            var surrogateMentionRes = await windowM3.InsertProjectMentionInUiAsync("src/gamma.cs");
            string surrogateText = windowM3.Composer.Text ?? "";
            bool validSurrogates = true;
            for (int ci = 0; ci < surrogateText.Length; ci++)
            {
                if (char.IsHighSurrogate(surrogateText[ci]))
                {
                    if (ci + 1 >= surrogateText.Length || !char.IsLowSurrogate(surrogateText[ci + 1]))
                    {
                        validSurrogates = false;
                        break;
                    }
                    ci++;
                }
                else if (char.IsLowSurrogate(surrogateText[ci]))
                {
                    validSurrogates = false;
                    break;
                }
            }
            Require(validSurrogates &&
                    surrogateMentionRes.MentionToken == "@src/gamma.cs" &&
                    surrogateText.Contains("@src/gamma.cs", StringComparison.Ordinal) &&
                    surrogateText.Contains("\uD83D\uDE80", StringComparison.Ordinal),
                $"Mid-surrogate @-mention insertion produced invalid UTF-16 or dropped emoji: '{surrogateText}'.");
            windowM3.Composer.Text = "";

            windowM3.ClearNoticeInUi();
            Require(!windowM3.NoticePanel.IsVisible, "ClearNoticeInUi did not hide NoticePanel before SafeInsertProjectMentionInUiAsync check.");
            await windowM3.SafeInsertProjectMentionInUiAsync("../outside.txt");
            Require(windowM3.NoticePanel.IsVisible &&
                    !string.IsNullOrWhiteSpace(windowM3.Notice.Text) &&
                    string.IsNullOrEmpty(windowM3.Composer.Text) &&
                    windowM3.LastDiagnosticForSelfCheck == ("work_mention", "outside_workspace_scope"),
                "SafeInsertProjectMentionInUiAsync('../outside.txt') did not surface outside_workspace_scope work_mention notice without throwing.");
            windowM3.ClearNoticeInUi();

            // Changes side panel: +/- counts + one-click Apply & Revert
            await windowM3.OpenWorkDockTabAsync("changes");
            Require(windowM3.CurrentWorkChangesSummary is { TouchedFilesCount: >= 2, TotalLinesAdded: > 0 } &&
                    windowM3.ChangesFilesListPanel.Children.Count >= 2,
                "Changes panel did not display touched files and aggregate +/- line counts.");

            string beforeManualStageDoc = await File.ReadAllTextAsync(gammaDocPath, Utf8NoBom);
            const string stagedGuideV3 = "# Gamma Guide v3\n\nStaged paragraph applied and reverted from Changes panel.\n";
            var stagedGuide = await windowM3.StageWorkFileChangeInUiAsync("docs/guide.md", stagedGuideV3);
            var applyMut = await windowM3.ApplyChangeInUiAsync(stagedGuide.Id);
            Require(applyMut is { Succeeded: true, Status: "committed" } &&
                    (await File.ReadAllTextAsync(gammaDocPath, Utf8NoBom)) == stagedGuideV3,
                "Changes panel Apply did not commit staged change to disk.");

            var revertMut = await windowM3.RevertChangeInUiAsync(stagedGuide.Id);
            Require(revertMut is { Succeeded: true, Status: "undone" } &&
                    (await File.ReadAllTextAsync(gammaDocPath, Utf8NoBom)) == beforeManualStageDoc,
                "Changes panel Revert did not restore pre-apply disk content.");
            m3Passed++;

            // 8j. Version Diff (Unified & Side-by-Side across Rev 1..N & disk, Coding vs Document + Binary) & Terminal & Attention
            await windowM3.OpenWorkDockTabAsync("diff");

            var codeUnifiedDiff = await windowM3.CompareRevisionsInUiAsync(
                "src/gamma.cs", "rev:1", "rev:2", WorkDiffLayoutKind.Unified);
            Require(codeUnifiedDiff is { PresentationKind: WorkDiffPresentationKind.Coding, LinesAdded: > 0 } &&
                    windowM3.DiffUnifiedViewer.IsVisible &&
                    !string.IsNullOrWhiteSpace(windowM3.DiffUnifiedViewer.Text),
                "Version Diff Unified Coding view did not render rev:1 vs rev:2 diff for src/gamma.cs.");

            var codeSplitDiff = await windowM3.CompareRevisionsInUiAsync(
                "src/gamma.cs", "rev:1", "disk", WorkDiffLayoutKind.SideBySide);
            Require(codeSplitDiff is { PresentationKind: WorkDiffPresentationKind.Coding, Layout: WorkDiffLayoutKind.SideBySide } &&
                    codeSplitDiff.SideBySideRows.Count > 0 &&
                    windowM3.DiffSideBySideContainer.IsVisible &&
                    windowM3.DiffSideBySideRowsPanel.Children.Count > 0,
                "Version Diff Side-by-Side Coding view did not render side-by-side rows for src/gamma.cs.");

            var docUnifiedDiff = await windowM3.CompareRevisionsInUiAsync(
                "docs/guide.md", "rev:1", "disk", WorkDiffLayoutKind.Unified);
            Require(docUnifiedDiff is { PresentationKind: WorkDiffPresentationKind.Document } &&
                    !string.IsNullOrWhiteSpace(docUnifiedDiff.DocumentReadableDiffText) &&
                    windowM3.DiffDocumentViewer.IsVisible,
                "Version Diff Document view did not adapt to prose comparison for docs/guide.md.");

            var binDiff = await windowM3.CompareRevisionsInUiAsync(
                "assets/blob.bin", "baseline", "disk", WorkDiffLayoutKind.Unified);
            Require(binDiff is { PresentationKind: WorkDiffPresentationKind.Binary } &&
                    windowM3.DiffBinaryFallbackPanel.IsVisible,
                "Version Diff did not render structured binary fallback panel for assets/blob.bin.");

            // Terminal & Attention panel: bounded streaming output, truncation banner, exit code & child-process tree Stop
            await windowM3.OpenWorkDockTabAsync("terminal");
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            _ = await windowM3.RecordWorkGrantInUiAsync(
                WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

            var noisyPreview = await windowM3.CreateCommandPreviewInUiAsync(
                executable: cmdExe,
                arguments: ["/c", "for /L %i in (1,1,35) do @echo kittex-terminal-stream-line-%i"],
                workingDirectory: ".",
                expectedEffects: "Bounded noisy stdout truncation check",
                timeoutMs: 10000,
                maxOutputBytes: 160);
            _ = await windowM3.StartCommandPreviewInUiAsync(noisyPreview.CommandRunId, throwOnError: true);
            await windowM3.WaitForActiveWorkOperationForSelfCheckAsync();

            Require(windowM3.WorkSelectedCommandPanel.IsVisible &&
                    (windowM3.WorkCommandOutputViewer.Text ?? "").Contains("kittex-terminal-stream-line-1", StringComparison.Ordinal) &&
                    windowM3.TerminalTruncationBanner.IsVisible &&
                    (windowM3.TerminalPidExitLabel.Text ?? "").Contains("Exit 0", StringComparison.Ordinal),
                "Terminal panel did not surface bounded command output, truncation banner, and Exit 0 status.");

            string pingExeM3 = Path.Combine(Environment.SystemDirectory, "ping.exe");
            var termStopPreview = await windowM3.CreateCommandPreviewInUiAsync(
                executable: pingExeM3,
                arguments: ["-n", "25", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Live terminal process tree stop check",
                timeoutMs: 25000,
                maxOutputBytes: 16384);
            var termStarted = await windowM3.StartCommandPreviewInUiAsync(termStopPreview.CommandRunId, throwOnError: true);
            Require(termStarted is not null && termStarted.Pid > 0 && windowM3.StopRunningCommandButton.IsVisible,
                "Terminal panel did not expose running PID and Stop button.");
            var termStopped = await windowM3.StopRunningCommandInUiAsync(termStopPreview.CommandRunId);
            Require(termStopped is { StoppedProcess: true },
                "Terminal panel Stop did not terminate child process tree.");
            m3Passed++;
        }
        finally
        {
            await windowM3.DisposeStoresForSelfCheckAsync();
        }

        // 8k. Full UI m5-agent-accept end-to-end conversational flow + cold-restart persistence & at-most-once reconciliation
        string acceptProfileDir = Path.Combine(runDir, "profile-m3-accept");
        string wsAcceptDir = Path.Combine(runDir, "ws-m3-accept");
        Directory.CreateDirectory(acceptProfileDir);
        Directory.CreateDirectory(Path.Combine(wsAcceptDir, "src"));
        string acceptServicePath = Path.Combine(wsAcceptDir, "src", "service.cs");
        await File.WriteAllTextAsync(
            acceptServicePath,
            "namespace AcceptApp;\npublic sealed class OrderService\n{\n    public string GetStatus() => \"v1\";\n}\n",
            Utf8NoBom);

        var acceptVault = new DpapiIsolatedCredentialStore(acceptProfileDir);
        var acceptHandler = new SelfCheckLoopbackHandler();
        string acceptProjectId = "";
        string acceptTaskId = "";
        string crashStepId = "";
        string retryStepId = "";

        var windowAccept1 = new MainWindow(acceptHandler, acceptVault, acceptProfileDir);
        try
        {
            await windowAccept1.InitializeForSelfCheckAsync(_ => Task.FromResult(true));
            var projAccept = await windowAccept1.CreateAndActivateProjectAsync("M5 Agent Accept Project", wsAcceptDir, "Verify end-to-end agentic Work flow.");
            acceptProjectId = projAccept.Id;

            await windowAccept1.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await windowAccept1.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);
            _ = await windowAccept1.SetInspectorDockWidthInUiAsync(452, isOpen: true, activeTab: "changes");

            windowAccept1.Composer.Text =
                "Explore @src/service.cs, delegate a subagent, update src/service.cs and compare revisions, and run a verification check";
            await windowAccept1.StartReplyAsync(regenerate: false);
            await windowAccept1.WaitForStreamForSelfCheckAsync();

            Require(windowAccept1.SelectedWorkTask is { Status: WorkTaskStatus.Completed } completedTask,
                "Single-prompt m5-agent-accept flow did not complete Work task.");
            acceptTaskId = windowAccept1.SelectedWorkTask!.Id;

            var acceptTree = await windowAccept1.RefreshWorkTreePanelAsync();
            var serviceNode = acceptTree is not null ? FindTreeNodeByPath(acceptTree.Nodes, "src/service.cs") : null;
            Require(serviceNode is { WasRead: true, LinesAdded: > 0 },
                "m5-agent-accept did not record read and modified +LinesAdded indicators on src/service.cs.");

            Require(windowAccept1.CurrentProjectAgentRuns.Count >= 2 &&
                    windowAccept1.CurrentProjectAgentRuns.Any(static r => r.ParentAgentRunId is not null && r.Status == WorkAgentRunStatus.Completed && r.TotalTokens > 0),
                "m5-agent-accept did not delegate and complete a child subagent with token telemetry.");

            Require(windowAccept1.CurrentWorkChangesSummary is { TouchedFilesCount: >= 1, TotalLinesAdded: > 0 },
                "m5-agent-accept did not record touched files with +LinesAdded in Changes summary.");

            var acceptCommands = await windowAccept1.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.ListWorkCommandRuns(acceptProjectId, acceptTaskId));
            Require(acceptCommands.Any(static c => c.Status == WorkCommandStatus.Completed && c.ExitCode == 0),
                "m5-agent-accept did not execute bounded verification check with ExitCode == 0.");

            var acceptRevDiff = await windowAccept1.CompareRevisionsInUiAsync(
                "src/service.cs", "rev:1", "rev:2", WorkDiffLayoutKind.SideBySide);
            Require(acceptRevDiff is { LinesAdded: > 0 } && acceptRevDiff.SideBySideRows.Count > 0,
                "m5-agent-accept could not diff rev:1 vs rev:2 of src/service.cs.");

            Require(windowAccept1.WorkStreamItemsPanel.Children.Count >= 4,
                "m5-agent-accept did not populate chronological unified stream cards.");

            // Seed interrupted crash-window steps to verify cold-restart UI restoration + at-most-once reconciliation
            _ = await windowAccept1.RecordWorkGrantInUiAsync(
                WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var crashStep = await windowAccept1.AddWorkStepInUiAsync(
                acceptTaskId,
                new WorkStepDraft("Crash landed accept doc", WorkStepKind.Write, "CRASH_ACCEPT.md", null, "op-m3-accept-crash"));
            crashStepId = crashStep.Id;
            const string crashAcceptBody = "# Crash Landed Accept\nAlready written before process exit.\n";
            _ = await windowAccept1.StageWorkFileChangeInUiAsync(
                "CRASH_ACCEPT.md", crashAcceptBody, acceptTaskId, crashStep.Id, crashStep.OperationId);

            var retryStep = await windowAccept1.AddWorkStepInUiAsync(
                acceptTaskId,
                new WorkStepDraft("Pending retry accept doc", WorkStepKind.Write, "FINAL_ACCEPT.md", null, "op-m3-accept-final"));
            retryStepId = retryStep.Id;
            _ = await windowAccept1.StageWorkFileChangeInUiAsync(
                "FINAL_ACCEPT.md", "# Final Accept\nCommitted cleanly after cold restart.\n", acceptTaskId, retryStep.Id, retryStep.OperationId);
        }
        finally
        {
            await windowAccept1.DisposeStoresForSelfCheckAsync();
        }

        await File.WriteAllTextAsync(
            Path.Combine(wsAcceptDir, "CRASH_ACCEPT.md"),
            "# Crash Landed Accept\nAlready written before process exit.\n",
            Utf8NoBom);
        using (var crashDb = new SqliteConnection($"Data Source={Path.Combine(acceptProfileDir, "workspace.db")};Pooling=False"))
        {
            crashDb.Open();
            using var cmd = crashDb.CreateCommand();
            cmd.CommandText = """
                UPDATE work_steps SET status = 'committing' WHERE id = $cid;
                UPDATE work_steps SET status = 'running' WHERE id = $rid;
                UPDATE work_tasks SET status = 'running' WHERE id = $tid;
                """;
            cmd.Parameters.AddWithValue("$cid", crashStepId);
            cmd.Parameters.AddWithValue("$rid", retryStepId);
            cmd.Parameters.AddWithValue("$tid", acceptTaskId);
            cmd.ExecuteNonQuery();
        }

        var windowAccept2 = new MainWindow(acceptHandler, acceptVault, acceptProfileDir);
        try
        {
            await windowAccept2.InitializeForSelfCheckAsync(_ => Task.FromResult(true));

            Require(windowAccept2.ActiveProject?.Id == acceptProjectId &&
                    windowAccept2.ActiveSurfaceMode == WorkSurfaceMode.Work &&
                    windowAccept2.WorkspaceInspectorPane.IsVisible &&
                    double.IsNaN(windowAccept2.WorkspaceInspectorPane.Width) &&
                    Math.Abs(windowAccept2.GetEffectiveInspectorDockWidth() - 452.0) < 0.5,
                $"Cold MainWindow reopen did not restore Work mode and dock width 452 (got {windowAccept2.GetEffectiveInspectorDockWidth()}).");

            Require(windowAccept2.WorkStreamItemsPanel.Children.Count >= 4 &&
                    windowAccept2.CurrentProjectAgentRuns.Count >= 2,
                "Cold MainWindow reopen did not restore unified stream items and subagent hierarchy.");

            var coldRevDiff = await windowAccept2.CompareRevisionsInUiAsync(
                "src/service.cs", "rev:1", "rev:2", WorkDiffLayoutKind.Unified);
            Require(coldRevDiff is { LinesAdded: > 0 } && !string.IsNullOrWhiteSpace(coldRevDiff.UnifiedDiffText),
                "Historical rev:1 vs rev:2 diff did not survive cold MainWindow restart.");

            var rec = await windowAccept2.ReconcileSelectedWorkTaskAsync();
            Require(rec is not null &&
                    rec.ReconciledFromDiskStepIds.Contains(crashStepId) &&
                    rec.PendingRetryStepIds.Contains(retryStepId),
                "Cold restart reconciliation did not recover CRASH_ACCEPT.md from disk and queue FINAL_ACCEPT.md.");

            var resumed = await windowAccept2.ResumeSelectedWorkTaskAsync();
            Require(resumed is not null &&
                    resumed.Task.Status == WorkTaskStatus.Completed &&
                    File.Exists(Path.Combine(wsAcceptDir, "FINAL_ACCEPT.md")) &&
                    resumed.Task.Steps.All(static s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                "Cold restart resume did not finish remaining step with ExecutionCount == 1 across all task steps.");
            m3Passed++;
        }
        finally
        {
            await windowAccept2.DisposeStoresForSelfCheckAsync();
            await windowAccept2.SafeInsertProjectMentionInUiAsync("src/service.cs");
        }

        return m3Passed;
    }

    private static List<Control> FindAllLogicalDescendantsWithArtifactCard(Avalonia.LogicalTree.ILogical? root)
    {
        var results = new List<Control>();
        CollectArtifactCards(root, results);
        return results;

        static void CollectArtifactCards(Avalonia.LogicalTree.ILogical? node, List<Control> sink)
        {
            if (node is null)
                return;
            if (node is Control { Tag: ConversationArtifactCard } ctrl)
                sink.Add(ctrl);
            foreach (var child in node.LogicalChildren)
                CollectArtifactCards(child, sink);
        }
    }

    private static bool ContainsAnyBitmapImage(Avalonia.LogicalTree.ILogical? root)
    {
        if (root is Image { Source: Avalonia.Media.Imaging.Bitmap { PixelSize.Width: > 0, PixelSize.Height: > 0 } })
            return true;
        if (root is null)
            return false;

        foreach (var child in root.LogicalChildren)
        {
            if (ContainsAnyBitmapImage(child))
                return true;
        }
        return false;
    }

    private static async Task<int> ExecuteM6ArtifactPreviewChecksAsync(string runDir)
    {
        int m6Passed = 0;
        string m6ProfileDir = Path.Combine(runDir, "profile-m6-artifacts");
        string wsM6Dir = Path.Combine(runDir, "ws-m6");
        string externalM6Dir = Path.Combine(runDir, "ext-m6");
        string exportsM6Dir = Path.Combine(wsM6Dir, "exports");
        Directory.CreateDirectory(m6ProfileDir);
        Directory.CreateDirectory(wsM6Dir);
        Directory.CreateDirectory(externalM6Dir);
        Directory.CreateDirectory(exportsM6Dir);

        // Seed 8-format sample corpus into workspace + shared library deck + encrypted PDF placeholder
        SampleArtifactCorpus.EnsureCorpusFiles(wsM6Dir, overwrite: true);
        string docxCorpusPath = Path.Combine(wsM6Dir, "quarterly-brief.docx");
        string xlsxCorpusPath = Path.Combine(wsM6Dir, "revenue-forecast.xlsx");
        string pptxCorpusPath = Path.Combine(wsM6Dir, "product-roadmap.pptx");
        string pdfCorpusPath = Path.Combine(wsM6Dir, "architecture-overview.pdf");
        string csvCorpusPath = Path.Combine(wsM6Dir, "metrics.csv");
        string mdCorpusPath = Path.Combine(wsM6Dir, "design-notes.md");
        string jsonCorpusPath = Path.Combine(wsM6Dir, "service-config.json");

        string sharedPptxPath = Path.Combine(externalM6Dir, "shared-roadmap.pptx");
        File.Copy(pptxCorpusPath, sharedPptxPath, overwrite: true);

        string encryptedPdfPath = Path.Combine(wsM6Dir, "encrypted-sample.pdf");
        await File.WriteAllTextAsync(
            encryptedPdfPath,
            "%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n3 0 obj\n<< /Filter /Standard /V 4 /R 4 /Length 128 >>\nendobj\ntrailer\n<< /Size 4 /Root 1 0 R /Encrypt 3 0 R >>\n%%EOF\n",
            Encoding.ASCII);

        static string ComputeFileSha256(string path) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

        string origDocxSha = ComputeFileSha256(docxCorpusPath);
        string origXlsxSha = ComputeFileSha256(xlsxCorpusPath);
        string origPptxSha = ComputeFileSha256(pptxCorpusPath);
        string origPdfSha = ComputeFileSha256(pdfCorpusPath);
        string origSharedPptxSha = ComputeFileSha256(sharedPptxPath);

        var m6Vault = new DpapiIsolatedCredentialStore(m6ProfileDir);
        var m6Handler = new SelfCheckLoopbackHandler();
        int? observedWorkerPid = null;
        string persistedDocxArtId = "";
        string persistedPdfArtId = "";

        var windowM6 = new MainWindow(m6Handler, m6Vault, m6ProfileDir);
        try
        {
            await windowM6.InitializeForSelfCheckAsync(_ => Task.FromResult(true));

            // 9a. Dock menu invariants + opening Document Preview from all 4 required entry points (Chat/Work cards, attachment, Explorer/Tree file, shared Library item)
            Require(AutomationProperties.GetName(windowM6.Composer) == "Message",
                "M6 check: Composer lost AutomationProperties.Name='Message'.");
            Require(!windowM6.TasksPopoverButton.IsVisible &&
                    AutomationProperties.GetName(windowM6.TasksPopoverButton) == "Work tasks switcher",
                "TasksPopoverButton should be hidden in Chat mode with AutomationProperties.Name='Work tasks switcher'.");
            Require(windowM6.InspectorTabs.Items.Count == 4 &&
                    windowM6.InspectorTabs.Items[0] is TabItem { Header: "Preview", Tag: "preview" } &&
                    windowM6.InspectorTabs.Items[1] is TabItem { Header: "Files", Tag: "files" } &&
                    windowM6.InspectorTabs.Items[2] is TabItem { Header: "Changes", Tag: "changes" } &&
                    windowM6.InspectorTabs.Items[3] is TabItem { Header: "Activity", Tag: "activity" },
                $"Expected 4 contextual InspectorTabs (Preview, Files, Changes, Activity), got count {windowM6.InspectorTabs.Items.Count}.");

            var projM6 = await windowM6.CreateAndActivateProjectAsync(
                "M6 Artifact Studio",
                wsM6Dir,
                "Preserve original files while authoring rich Office and PDF artifacts.");

            // Verify PDF & OpenXML pre-flight compatibility on !SupportsPdf models (e.g. deepseek-chat) while still blocking images on !SupportsImages
            var deepSeekConn = new ChatConnection("conn-ds-m6", "DeepSeek Text", "deepseek-chat", "deepseek");
            var dsCaps = ChatContextInspector.GetCapabilities(deepSeekConn);
            var pdfValidation = await ChatAttachmentValidator.ValidateFileAsync(pdfCorpusPath);
            var docxValidation = await ChatAttachmentValidator.ValidateFileAsync(docxCorpusPath);
            Require(pdfValidation.IsValid && docxValidation.IsValid, "Failed to validate corpus PDF and DOCX attachments.");
            var inlinePdfAtt = ChatAttachment.CreateInline("att-pdf", "architecture-overview.pdf", "application/pdf", ChatAttachmentKind.Pdf, pdfValidation.Attachment!.Bytes);
            var inlineDocxAtt = ChatAttachment.CreateInline("att-docx", "quarterly-brief.docx", docxValidation.Attachment!.MediaType, ChatAttachmentKind.Text, docxValidation.Attachment.Bytes);
            var inlinePngAtt = ChatAttachment.CreateInline("att-png", "pixel.png", "image/png", ChatAttachmentKind.Image, CreateSamplePngBytes());

            Require(MainWindow.CheckUiAttachmentCompatibility(deepSeekConn, dsCaps, inlinePdfAtt) is null &&
                    MainWindow.CheckUiAttachmentCompatibility(deepSeekConn, dsCaps, inlineDocxAtt) is null &&
                    !MainWindow.EvaluateUiContext(deepSeekConn, [], "Summarize brief", [inlinePdfAtt, inlineDocxAtt]).HasBlockingIssues,
                "M6 UI pre-flight blocked PDF or DOCX on a chat-capable !SupportsPdf connection.");
            Require(MainWindow.CheckUiAttachmentCompatibility(deepSeekConn, dsCaps, inlinePngAtt) is not null &&
                    MainWindow.EvaluateUiContext(deepSeekConn, [], "Inspect image", [inlinePngAtt]).HasBlockingIssues,
                "M6 UI pre-flight failed to block an image attachment on a non-vision model.");

            // Entry point 1a: Inline clickable ConversationArtifactCard in Chat mode (offline local provider)
            await windowM6.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            windowM6.Composer.Text = "Create a DOCX artifact titled Q1 Engineering Spec summarizing local worker isolation.";
            await windowM6.StartReplyAsync(regenerate: false);
            await windowM6.WaitForStreamForSelfCheckAsync();

            windowM6.ScrollChatStreamToBottom();
            Dispatcher.UIThread.RunJobs();
            var chatCardControls = FindAllLogicalDescendantsWithArtifactCard(windowM6.MessageCards);
            var chatCardControl = chatCardControls.LastOrDefault();
            Require(chatCardControl is { Tag: ConversationArtifactCard chatEmittedCard } &&
                    chatEmittedCard.Format == ArtifactFormat.Docx,
                "Chat artifact prompt did not render clickable inline ConversationArtifactCard in MessageCards.");
            var chatCard = (ConversationArtifactCard)chatCardControl!.Tag!;
            await windowM6.OpenArtifactCardInDocumentPreviewAsync(chatCard);
            Require(windowM6.WorkspaceInspectorPane.IsVisible &&
                    windowM6.InspectorTabs.SelectedIndex == 0 &&
                    windowM6.DocPreviewHostGrid.IsVisible &&
                    windowM6.DocPreviewDocxPanel.IsVisible &&
                    windowM6.CurrentDocumentPreviewArtifact?.Id == chatCard.ArtifactId,
                "Opening Chat ConversationArtifactCard did not focus Preview tab at index 0 with DOCX panel.");

            // Entry point 1b: Inline clickable ConversationArtifactCard in Work mode
            await windowM6.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await windowM6.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);
            windowM6.Composer.Text = "Create an XLSX spreadsheet artifact titled Sprint Capacity Plan with Q1 and Q2 columns.";
            await windowM6.StartReplyAsync(regenerate: false);
            await windowM6.WaitForStreamForSelfCheckAsync();
            windowM6.ScrollWorkStreamToBottom();
            Dispatcher.UIThread.RunJobs();

            var workCardControls = FindAllLogicalDescendantsWithArtifactCard(windowM6.WorkStreamItemsPanel);
            var workCardControl = workCardControls.LastOrDefault(static c => c.Tag is ConversationArtifactCard { Format: ArtifactFormat.Xlsx });
            Require(workCardControl is { Tag: ConversationArtifactCard },
                "Work artifact prompt did not render clickable inline XLSX ConversationArtifactCard in WorkStreamItemsPanel.");
            await windowM6.OpenArtifactCardInDocumentPreviewAsync((ConversationArtifactCard)workCardControl!.Tag!);
            Require(windowM6.InspectorTabs.SelectedIndex == 0 && windowM6.DocPreviewXlsxPanel.IsVisible,
                "Opening Work ConversationArtifactCard did not render XLSX panel in Preview.");

            // Entry point 2: Turn / draft attachment chip -> Document Preview
            await windowM6.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            await windowM6.OpenAttachmentInDocumentPreviewAsync(inlineDocxAtt);
            Require(windowM6.DocPreviewProvenanceLabel.Text == "Turn attachment" &&
                    windowM6.DocPreviewDocxPanel.IsVisible &&
                    windowM6.CurrentDocumentPreviewArtifact is null,
                "Opening attachment in Document Preview did not show 'Turn attachment' provenance without premature DB import.");

            // Entry point 3: Explorer / Work Tree project file -> Document Preview
            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "revenue-forecast.xlsx");
            Require(windowM6.DocPreviewProvenanceLabel.Text == "Project file" &&
                    windowM6.DocPreviewXlsxPanel.IsVisible &&
                    windowM6.CurrentDocumentPreviewArtifact is null,
                "Opening Explorer project file in Document Preview did not show 'Project file' provenance.");

            // Entry point 4: Shared Library item & Project Asset -> Document Preview
            var sharedDeckAsset = await windowM6.ImportProjectAssetAsync(projM6.Id, AssetLinkKind.LibraryReference, sharedPptxPath);
            string libPhysicalBlobPath = sharedDeckAsset.ResolvedPath!;
            string origLibBlobSha = ComputeFileSha256(libPhysicalBlobPath);

            await windowM6.OpenAssetInDocumentPreviewAsync(sharedDeckAsset);
            Require(windowM6.DocPreviewProvenanceLabel.Text == "Shared library" &&
                    windowM6.DocPreviewPptxPanel.IsVisible,
                "Opening Shared library asset in Document Preview did not show 'Shared library' provenance.");
            await windowM6.OpenLibraryItemInDocumentPreviewAsync(sharedDeckAsset.LibraryItemId!);
            windowM6.SelectPptxSlideInPreview(2);
            Require(ContainsAnyBitmapImage(windowM6.DocPreviewPptxCanvas),
                "PPTX slide 2 in Document Preview did not render decoded Bitmap placed image on DocPreviewPptxCanvas.");
            m6Passed++;

            // 9b. Direct in-place user editing saved as new revisions across all 5 format groups while preserving original files
            // (1) DOCX paragraph edit with tracked changes (w:ins / w:del)
            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "quarterly-brief.docx");
            Require(windowM6.DocPreviewDocxBlocksPanel.Children.Count >= 6,
                "DOCX preview did not render styled paragraphs and embedded table.");
            var docxRev2 = await windowM6.SaveDocxParagraphEditInPreviewAsync(
                paragraphIndex: 2,
                newText: "Quarterly ARR grew 31% year-over-year with 99.99% isolated document worker uptime.",
                trackChanges: true);
            Require(docxRev2 is { RevisionNumber: 2, AuthorKind: ArtifactAuthorKind.User } &&
                    windowM6.CurrentDocumentPreviewModel?.Docx is { TrackedInsertionsCount: > 0, TrackedDeletionsCount: > 0 },
                "In-place DOCX paragraph edit did not create v2 with tracked insertions and deletions.");
            persistedDocxArtId = windowM6.CurrentDocumentPreviewArtifact!.Id;
            Require(ComputeFileSha256(docxCorpusPath) == origDocxSha,
                "Editing project DOCX in Document Preview mutated original workspace file on disk.");

            // (2) XLSX multi-sheet cell edit recalculating cross-sheet formulas & chart series
            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "revenue-forecast.xlsx");
            Require(windowM6.DocPreviewXlsxSheetPicker.Items.Count == 2 &&
                    windowM6.DocPreviewXlsxChartsPanel.Children.Count >= 1,
                "XLSX preview did not populate 2 sheets and embedded chart summary.");
            var xlsxRev2 = await windowM6.SaveXlsxCellEditInPreviewAsync("Regional", "B2", "2050");
            string xlsxEditedArtId = windowM6.CurrentDocumentPreviewArtifact!.Id;
            var summarySheetAfter = windowM6.CurrentDocumentPreviewModel?.Xlsx?.Sheets.FirstOrDefault(static s => s.Name == "Summary");
            var b5After = summarySheetAfter?.Cells.FirstOrDefault(static c => c.CellRef == "B5");
            var b6After = summarySheetAfter?.Cells.FirstOrDefault(static c => c.CellRef == "B6");
            Require(xlsxRev2 is { RevisionNumber: 2 } &&
                    b5After?.DisplayValue == "3170" &&
                    b6After?.DisplayValue == "7500" &&
                    summarySheetAfter?.Charts[0].Series[0].Values.Contains(3170) == true &&
                    summarySheetAfter.Charts[0].AllReferencesIntact,
                $"In-place XLSX edit Regional!B2=2050 did not recalculate Summary!B5=3170, Summary!B6=7500, and chart series (got B5={b5After?.DisplayValue}, B6={b6After?.DisplayValue}).");
            Require(ComputeFileSha256(xlsxCorpusPath) == origXlsxSha,
                "Editing project XLSX in Document Preview mutated original workspace file on disk.");

            // (3) PPTX target slide edit preserving untouched slides & shared library blob
            await windowM6.OpenLibraryItemInDocumentPreviewAsync(sharedDeckAsset.LibraryItemId!);
            var pptxRev2 = await windowM6.SavePptxSlideEditInPreviewAsync(
                slideNumber: 2,
                newTitle: "Hardened Worker Sandbox v2",
                newBody: "256 MiB Job Object memory cap\nAutomatic crash recovery on next request",
                newNotes: "Updated speaker notes for Slide 2");
            string pptxEditedArtId = windowM6.CurrentDocumentPreviewArtifact!.Id;
            var slidesAfter = windowM6.CurrentDocumentPreviewModel?.Pptx?.Slides;
            Require(pptxRev2 is { RevisionNumber: 2 } &&
                    slidesAfter is { Count: 3 } &&
                    slidesAfter[0].Title == "Kittex Product Roadmap 2026" &&
                    slidesAfter[1].Title == "Hardened Worker Sandbox v2" &&
                    slidesAfter[2].Title == "Release Milestones & Delivery",
                "In-place PPTX slide 2 edit did not update slide 2 while preserving slides 1 and 3.");
            Require(ComputeFileSha256(libPhysicalBlobPath) == origLibBlobSha &&
                    ComputeFileSha256(sharedPptxPath) == origSharedPptxSha,
                "Editing Shared library PPTX in Document Preview mutated shared library blob on disk.");

            // (4) PDF paginated vector/fallback preview, supported text edit, and unsupported edit banner guard
            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "architecture-overview.pdf");
            Require(windowM6.DocPreviewPdfPagePicker.Items.Count == 3 &&
                    IsPdfPagePreviewRenderedOnUi(windowM6) &&
                    (windowM6.DocPreviewPdfPageTextViewer.Text ?? "").Contains("Kittex Architecture Overview", StringComparison.Ordinal),
                "PDF preview did not render active page (vector canvas or raster fallback) and extracted text on Page 1.");
            windowM6.SelectPdfPageInPreview(2);
            Require((windowM6.DocPreviewPdfPageTextViewer.Text ?? "").Contains("Worker Protocol", StringComparison.Ordinal) &&
                    IsPdfPagePreviewRenderedOnUi(windowM6),
                "PDF page navigation to Page 2 did not update text and active page surface.");
            windowM6.SelectPdfPageInPreview(1);

            var pdfRev2 = await windowM6.SavePdfTextEditInPreviewAsync(
                pageNumber: 1,
                findText: "Baseline Draft Pending Review",
                replaceText: "Approved Release Candidate v2");
            persistedPdfArtId = windowM6.CurrentDocumentPreviewArtifact!.Id;
            Require(pdfRev2 is { RevisionNumber: 2 } &&
                    (windowM6.DocPreviewPdfPageTextViewer.Text ?? "").Contains("Approved Release Candidate v2", StringComparison.Ordinal) &&
                    IsPdfPagePreviewRenderedOnUi(windowM6),
                "Supported PDF text edit did not save v2 and refresh page text & active page surface.");

            // Unsupported PDF multi-line reflow edit -> must surface explanation banner WITHOUT saving v3
            var unsupportedReflow = await windowM6.SavePdfTextEditInPreviewAsync(
                pageNumber: 1,
                findText: "Approved Release Candidate v2",
                replaceText: "Multi-line paragraph reflow\nthat is unsupported in direct PDF stream edit");
            Require(unsupportedReflow is null &&
                    windowM6.DocPreviewUnsupportedBanner.IsVisible &&
                    !string.IsNullOrWhiteSpace(windowM6.DocPreviewUnsupportedLabel.Text) &&
                    windowM6.CurrentDocumentPreviewArtifact!.CurrentRevisionNumber == 2,
                "Unsupported multi-line PDF edit did not surface DocPreviewUnsupportedBanner without saving a corrupt revision.");

            // Encrypted PDF -> surfaces banner and refuses edit without importing/corrupting
            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "encrypted-sample.pdf");
            Require(windowM6.DocPreviewUnsupportedBanner.IsVisible,
                "Encrypted PDF did not surface DocPreviewUnsupportedBanner on open.");
            var blockedEncryptedEdit = await windowM6.SavePdfTextEditInPreviewAsync(1, "Test", "Replaced");
            Require(blockedEncryptedEdit is null && windowM6.CurrentDocumentPreviewArtifact is null,
                "Encrypted PDF edit unexpectedly saved an artifact revision.");

            // (5) Markdown / CSV / JSON rendered & source modes + in-place edit saving v2
            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "metrics.csv");
            Require(windowM6.DocPreviewTextPanel.IsVisible && windowM6.DocPreviewRenderedContentPanel.Children.Count >= 2,
                "CSV preview did not render structured table rows.");
            windowM6.SetDocumentPreviewTextMode(sourceMode: true);
            Require(windowM6.DocPreviewTextSourceEditor.IsVisible, "SetDocumentPreviewTextMode(true) did not reveal source editor.");

            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "service-config.json");
            Require(windowM6.DocPreviewRenderedContentPanel.Children.Count >= 2,
                "Structured JSON preview did not render key-path entries.");

            await windowM6.OpenWorkspaceFileInDocumentPreviewAsync(wsM6Dir, "design-notes.md");
            string updatedMdText = (windowM6.DocPreviewTextSourceEditor.Text ?? "") + "\n\n## UI Self-Check Addendum\nVerified rendered and source editing.\n";
            var mdRev2 = await windowM6.SaveTextEditInPreviewAsync(updatedMdText);
            string mdEditedArtId = windowM6.CurrentDocumentPreviewArtifact!.Id;
            Require(mdRev2 is { RevisionNumber: 2 } &&
                    (windowM6.CurrentDocumentPreviewModel?.PlainText ?? "").Contains("UI Self-Check Addendum", StringComparison.Ordinal),
                "Markdown in-place edit did not save v2 and update rendered preview.");
            m6Passed++;

            // 9c. Revision switching, Pre-export Compare Revisions, Anchored Annotations (including embedded PDF /Annot + stale detection), and Targeted Ask-Model Prompt
            await windowM6.OpenArtifactInDocumentPreviewAsync(persistedDocxArtId, revisionNumber: 1);
            Require(windowM6.CurrentDocumentPreviewRevisionNumber == 1 &&
                    windowM6.CurrentDocumentPreviewModel?.Docx?.TrackedInsertionsCount == 0,
                "SwitchDocumentPreviewRevisionAsync(1) did not load unmodified v1 baseline.");
            await windowM6.SwitchDocumentPreviewRevisionAsync(2);
            Require(windowM6.CurrentDocumentPreviewRevisionNumber == 2 &&
                    windowM6.CurrentDocumentPreviewModel?.Docx?.TrackedInsertionsCount > 0,
                "SwitchDocumentPreviewRevisionAsync(2) did not restore tracked-change v2.");

            var docxCmp = await windowM6.CompareArtifactRevisionsInPreviewAsync(1, 2);
            Require(windowM6.DocPreviewComparePanel.IsVisible &&
                    docxCmp.ChangedItems.Count >= 1 &&
                    !string.IsNullOrWhiteSpace(windowM6.DocPreviewCompareOutputViewer.Text),
                "CompareArtifactRevisionsInPreviewAsync(1, 2) did not populate DocPreviewComparePanel.");

            // Anchored annotations on DOCX (p1 untouched, p5 == paragraphIndex 4 edited next -> stale!)
            var keepActiveAnn = await windowM6.AddArtifactAnnotationInPreviewAsync(
                ArtifactAnchorKind.Paragraph, "p1", "Heading looks crisp.");
            var soonStaleAnn = await windowM6.AddArtifactAnnotationInPreviewAsync(
                ArtifactAnchorKind.Paragraph, "p5", "Update job count figure.");
            Require(keepActiveAnn is { IsStale: false } && soonStaleAnn is { IsStale: false },
                "Fresh DOCX paragraph annotations were unexpectedly marked stale.");

            var docxRev3 = await windowM6.SaveDocxParagraphEditInPreviewAsync(
                paragraphIndex: 4,
                newText: "Zero host crashes across 250,000 isolated document worker jobs.",
                trackChanges: true);
            Require(docxRev3 is { RevisionNumber: 3 }, "Expected DOCX v3 after editing paragraph p5 (index 4).");
            Require(windowM6.CurrentDocumentPreviewAnnotations.Any(a => a.Id == soonStaleAnn!.Id && a.IsStale) &&
                    windowM6.CurrentDocumentPreviewAnnotations.Any(a => a.Id == keepActiveAnn!.Id && !a.IsStale),
                "Editing anchored paragraph p5 did not mark p5 annotation Stale while keeping p1 annotation Active.");

            // User-added PDF page annotation -> embeds /Annot (/Rect + /Contents) into new PDF revision v3 & re-renders page PNG!
            await windowM6.OpenArtifactInDocumentPreviewAsync(persistedPdfArtId, revisionNumber: 2);
            var pdfEmbeddedAnn = await windowM6.AddArtifactAnnotationInPreviewAsync(
                ArtifactAnchorKind.Page,
                "2",
                "Confirm 15s worker timeout in release notes",
                new ArtifactRect(80, 620, 240, 34));
            Require(pdfEmbeddedAnn is { RevisionNumber: 3, AnchorKind: ArtifactAnchorKind.Page } &&
                    windowM6.CurrentDocumentPreviewRevisionNumber == 3 &&
                    IsPdfPagePreviewRenderedOnUi(windowM6),
                "Adding PDF annotation in Document Preview did not create v3 and refresh active page surface.");

            // Selection -> Targeted Ask-Model revision prompt in Chat mode
            await windowM6.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            await windowM6.OpenArtifactInDocumentPreviewAsync(mdEditedArtId);
            windowM6.SelectDocumentPreviewAnchor(ArtifactAnchorKind.LineRange, "L1-L3", "Design notes header");
            var askCardsChat = await windowM6.SendTargetedAskModelRevisionFromPreviewAsync(
                "Revise this Markdown artifact to add an Executive Sign-Off section.");
            Require(askCardsChat.Count >= 1 &&
                    windowM6.CurrentDocumentPreviewRevisionNumber >= 3,
                "SendTargetedAskModelRevisionFromPreviewAsync in Chat mode did not emit card and advance artifact to v3+.");
            m6Passed++;

            // 9d. Original-file overwrite refusal, Export + IndependentArtifactReaders verification across all formats, Redacted Diagnostics & Cold Restart
            await windowM6.OpenArtifactInDocumentPreviewAsync(persistedDocxArtId);
            bool blockedSourceOverwrite = false;
            try
            {
                _ = await windowM6.ExportCurrentDocumentPreviewAsync(docxCorpusPath, allowOverwriteOriginal: false);
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "overwrite_original_denied")
            {
                blockedSourceOverwrite = true;
            }
            Require(blockedSourceOverwrite &&
                    windowM6.DocPreviewUnsupportedBanner.IsVisible &&
                    ComputeFileSha256(docxCorpusPath) == origDocxSha,
                "ExportCurrentDocumentPreviewAsync did not refuse overwriting original source file by default.");

            string exportedDocxPath = Path.Combine(exportsM6Dir, "brief-v3.docx");
            var expDocx = await windowM6.ExportCurrentDocumentPreviewAsync(exportedDocxPath);
            byte[] expDocxBytes = await File.ReadAllBytesAsync(expDocx.ExportedPath);
            byte[] baseDocxBytes = await File.ReadAllBytesAsync(docxCorpusPath);
            var indDocx = IndependentDocxReader.Inspect(expDocxBytes);
            var verDocx = IndependentArtifactVerifier.Verify("brief-v3.docx", expDocxBytes, baseDocxBytes, [2, 4]);
            Require(indDocx.Paragraphs.Count >= 6 && indDocx.TrackedChangesCount > 0 && verDocx.IsValid && verDocx.UntouchedContentIdentical == true,
                $"IndependentDocxReader failed on UI-exported DOCX: {string.Join("; ", verDocx.Issues)}");

            await windowM6.OpenArtifactInDocumentPreviewAsync(xlsxEditedArtId);
            string exportedXlsxPath = Path.Combine(exportsM6Dir, "forecast-v2.xlsx");
            var expXlsx = await windowM6.ExportCurrentDocumentPreviewAsync(exportedXlsxPath);
            byte[] expXlsxBytes = await File.ReadAllBytesAsync(expXlsx.ExportedPath);
            var indXlsx = IndependentXlsxReader.Inspect(expXlsxBytes);
            var verXlsx = IndependentArtifactVerifier.Verify("forecast-v2.xlsx", expXlsxBytes);
            Require(indXlsx.AllFormulasMatchCache && indXlsx.AllChartsIntact && verXlsx.IsValid,
                $"IndependentXlsxReader failed on UI-exported XLSX: {string.Join("; ", verXlsx.Issues)}");

            await windowM6.OpenArtifactInDocumentPreviewAsync(pptxEditedArtId);
            string exportedPptxPath = Path.Combine(exportsM6Dir, "roadmap-v2.pptx");
            var expPptx = await windowM6.ExportCurrentDocumentPreviewAsync(exportedPptxPath);
            byte[] expPptxBytes = await File.ReadAllBytesAsync(expPptx.ExportedPath);
            byte[] basePptxBytes = await File.ReadAllBytesAsync(sharedPptxPath);
            var indPptx = IndependentPptxReader.Inspect(expPptxBytes);
            var verPptx = IndependentArtifactVerifier.Verify("roadmap-v2.pptx", expPptxBytes, basePptxBytes, [2]);
            Require(indPptx.Slides.Count == 3 &&
                    indPptx.Slides.Any(static s => s.Shapes.Any(static sh => sh.IsPicture && sh.MediaByteLength > 0)) &&
                    verPptx.IsValid &&
                    verPptx.UntouchedContentIdentical == true,
                $"IndependentPptxReader failed on UI-exported PPTX: {string.Join("; ", verPptx.Issues)}");

            await windowM6.OpenArtifactInDocumentPreviewAsync(persistedPdfArtId);
            string exportedPdfPath = Path.Combine(exportsM6Dir, "architecture-v3.pdf");
            var expPdf = await windowM6.ExportCurrentDocumentPreviewAsync(exportedPdfPath);
            byte[] expPdfBytes = await File.ReadAllBytesAsync(expPdf.ExportedPath);
            byte[] basePdfBytes = await File.ReadAllBytesAsync(pdfCorpusPath);
            var indPdf = IndependentPdfReader.Inspect(expPdfBytes);
            var verPdf = IndependentArtifactVerifier.Verify("architecture-v3.pdf", expPdfBytes, basePdfBytes, [1, 2]);
            Require(indPdf.PageCount == 3 &&
                    indPdf.Pages[0].ExtractedText.Contains("Approved Release Candidate v2", StringComparison.Ordinal) &&
                    indPdf.Pages[1].Annotations.Any(static a => a.Contents.Contains("Confirm 15s worker timeout", StringComparison.Ordinal)) &&
                    verPdf.IsValid &&
                    verPdf.UntouchedContentIdentical == true,
                $"IndependentPdfReader failed on UI-exported PDF: {string.Join("; ", verPdf.Issues)}");

            Require(ComputeFileSha256(docxCorpusPath) == origDocxSha &&
                    ComputeFileSha256(xlsxCorpusPath) == origXlsxSha &&
                    ComputeFileSha256(pptxCorpusPath) == origPptxSha &&
                    ComputeFileSha256(pdfCorpusPath) == origPdfSha &&
                    ComputeFileSha256(libPhysicalBlobPath) == origLibBlobSha,
                "One or more original corpus or shared library files were mutated during M6 UI workflow.");

            // Verify diagnostic redaction & capture worker PID before window disposal
            Require(windowM6.LastDiagnosticForSelfCheck is { } lastDiag &&
                    !lastDiag.Action.Contains("quarterly", StringComparison.OrdinalIgnoreCase) &&
                    !lastDiag.Status.Contains("quarterly", StringComparison.OrdinalIgnoreCase) &&
                    !lastDiag.Status.Contains(wsM6Dir, StringComparison.OrdinalIgnoreCase),
                "MainWindow diagnostic event leaked document filename or workspace path.");
            observedWorkerPid = windowM6.DocumentWorkerForSelfCheck?.CurrentWorkerPid;
        }
        finally
        {
            await windowM6.DisposeStoresForSelfCheckAsync();
        }

        // Verify worker child process was cleanly shut down on MainWindow disposal
        if (observedWorkerPid is > 0)
        {
            bool workerExited = true;
            try
            {
                using var proc = Process.GetProcessById(observedWorkerPid.Value);
                workerExited = proc.WaitForExit(3000);
            }
            catch (ArgumentException)
            {
                workerExited = true;
            }
            Require(workerExited, $"Document worker PID {observedWorkerPid} lingered after MainWindow disposal.");
        }

        // Reopen cold MainWindow and verify persisted artifact revisions, stale/active annotations, and preview
        var windowM6Cold = new MainWindow(m6Handler, m6Vault, m6ProfileDir);
        try
        {
            await windowM6Cold.InitializeForSelfCheckAsync(_ => Task.FromResult(true));
            await windowM6Cold.OpenArtifactInDocumentPreviewAsync(persistedDocxArtId);
            Require(windowM6Cold.CurrentDocumentPreviewRevisionNumber == 3 &&
                    windowM6Cold.CurrentDocumentPreviewAnnotations.Count == 2 &&
                    windowM6Cold.CurrentDocumentPreviewAnnotations.Any(static a => a.IsStale) &&
                    windowM6Cold.CurrentDocumentPreviewAnnotations.Any(static a => !a.IsStale),
                "Cold MainWindow reopen did not restore DOCX v3 and stale/active anchored annotations.");

            await windowM6Cold.OpenArtifactInDocumentPreviewAsync(persistedPdfArtId);
            Require(windowM6Cold.CurrentDocumentPreviewRevisionNumber == 3 &&
                    IsPdfPagePreviewRenderedOnUi(windowM6Cold),
                "Cold MainWindow reopen did not restore PDF v3 and rendered page surface.");
            m6Passed++;
        }
        finally
        {
            await windowM6Cold.DisposeStoresForSelfCheckAsync();
        }

        return m6Passed;
    }

    private static List<Button> FindAllButtonsByTagPrefix(Avalonia.LogicalTree.ILogical? root, string prefix)
    {
        var results = new List<Button>();
        Collect(root, prefix, results);
        return results;

        static void Collect(Avalonia.LogicalTree.ILogical? node, string pfx, List<Button> sink)
        {
            if (node is null)
                return;
            if (node is Button { Tag: string tagStr } btn && tagStr.StartsWith(pfx, StringComparison.Ordinal))
                sink.Add(btn);
            foreach (var child in node.LogicalChildren)
                Collect(child, pfx, sink);
        }
    }

    private static async Task<int> ExecuteM5M6Milestone2AUiChecksAsync(string runDir)
    {
        int m2aPassed = 0;
        string m2aProfileDir = Path.Combine(runDir, "profile-m2a-ux");
        string wsM2ADir = Path.Combine(runDir, "ws-m2a-ux");
        Directory.CreateDirectory(m2aProfileDir);
        Directory.CreateDirectory(wsM2ADir);
        await File.WriteAllTextAsync(Path.Combine(wsM2ADir, "spec.md"), "# Spec\nInitial spec.\n", Utf8NoBom);

        var m2aVault = new DpapiIsolatedCredentialStore(m2aProfileDir);
        m2aVault.SaveKey("conn-m2a-openai", "sk-m2a-openai-test");
        m2aVault.SaveKey("conn-m2a-anthropic", "sk-m2a-anthropic-test");
        m2aVault.SaveKey("conn-m2a-gemini", "sk-m2a-gemini-test");
        m2aVault.SaveKey("conn-m2a-deepseek", "sk-m2a-deepseek-test");

        var m2aHandler = new SelfCheckLoopbackHandler();
        var switchPreviews = new List<DestinationSwitchPreview>();
        bool approveSwitch = false;

        var win1 = new MainWindow(m2aHandler, m2aVault, m2aProfileDir);
        string openaiConnId = "conn-m2a-openai";
        try
        {
            await win1.InitializeForSelfCheckAsync(preview =>
            {
                switchPreviews.Add(preview);
                return Task.FromResult(approveSwitch);
            });

            // 10a. TasksPopoverButton visibility, collapsed-by-default flyout, task switching & Stop ONLY on running task
            Require(!win1.TasksPopoverButton.IsVisible &&
                    win1.TasksPopoverFlyout?.IsOpen != true,
                "TasksPopoverButton must be hidden in Chat mode and collapsed by default.");

            var projM2A = await win1.CreateAndActivateProjectAsync("M2A UX Project", wsM2ADir, "Clean UX rules.");
            await win1.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            Require(win1.TasksPopoverButton.IsVisible &&
                    win1.TasksPopoverFlyout?.IsOpen != true &&
                    win1.TasksPopoverButton.Content?.ToString() == "Tasks",
                "TasksPopoverButton did not become visible (while remaining collapsed) in Work mode.");

            var pastDoneTask = await win1.CreateWorkTaskInUiAsync("Completed Audit Task", bindToCurrentThread: true);
            await win1.RunInStoresForSelfCheckAsync((_, ws) =>
            {
                using var db = new SqliteConnection($"Data Source={Path.Combine(m2aProfileDir, "workspace.db")};Pooling=False");
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE work_tasks SET status = 'completed' WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", pastDoneTask.Id);
                cmd.ExecuteNonQuery();
                return true;
            });

            var runningTask = await win1.CreateWorkTaskInUiAsync("Live Indexing Task", bindToCurrentThread: true);
            await win1.RunInStoresForSelfCheckAsync((_, ws) =>
            {
                using var db = new SqliteConnection($"Data Source={Path.Combine(m2aProfileDir, "workspace.db")};Pooling=False");
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE work_tasks SET status = 'running' WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", runningTask.Id);
                cmd.ExecuteNonQuery();
                return true;
            });
            await win1.RefreshWorkSurfaceAsync(preferTaskId: runningTask.Id);

            Require((win1.TasksPopoverButton.Content?.ToString() ?? "").Contains("Running", StringComparison.Ordinal),
                $"TasksPopoverButton did not display Running indicator: '{win1.TasksPopoverButton.Content}'.");
            var selectTaskBtns = FindAllButtonsByTagPrefix(win1.TasksPopoverListPanel, "task-select:");
            var stopTaskBtns = FindAllButtonsByTagPrefix(win1.TasksPopoverListPanel, "task-stop:");
            Require(selectTaskBtns.Count == 2 &&
                    stopTaskBtns.Count == 1 &&
                    Equals(stopTaskBtns[0].Tag, "task-stop:" + runningTask.Id),
                $"Expected 2 task rows and exactly 1 Stop button solely on runningTask, got {selectTaskBtns.Count} select / {stopTaskBtns.Count} stop.");

            var switchedToPast = await win1.SelectWorkTaskFromPopoverAsync(pastDoneTask.Id);
            Require(switchedToPast?.Id == pastDoneTask.Id && win1.SelectedWorkTask?.Id == pastDoneTask.Id,
                "SelectWorkTaskFromPopoverAsync did not switch active Work task.");

            var stoppedRunning = await win1.StopWorkTaskByIdAsync(runningTask.Id);
            Require(stoppedRunning is not null &&
                    stoppedRunning.Task.Status == WorkTaskStatus.Cancelled &&
                    FindAllButtonsByTagPrefix(win1.TasksPopoverListPanel, "task-stop:").Count == 0,
                "StopWorkTaskByIdAsync did not cancel running task and remove all Stop buttons from TasksPopoverListPanel.");
            m2aPassed++;

            // 10b. Bottom Composer Model Chooser, persisted SQLite catalogs, live refresh, custom model ID, cross-account guard & Thinking selector
            var (oaiConn, anthConn, gemConn, dsConn) = await win1.RunInStoresForSelfCheckAsync((chat, _) =>
            {
                var cOai = chat.SaveConnection(new ChatConnection(
                    openaiConnId, "Work OpenAI", "gpt-5", "openai",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.WorkApi,
                    EndpointOrigin: "http://127.0.0.1:18440",
                    EndpointBaseUrl: "http://127.0.0.1:18440/v1",
                    ThinkingEffort: ThinkingEffort.Medium));
                chat.SaveConnectionModelCatalog(openaiConnId, "openai", ["gpt-5", "gpt-4.1", "o3"]);

                var cAnth = chat.SaveConnection(new ChatConnection(
                    "conn-m2a-anthropic", "Personal Claude", "claude-sonnet-4-5", "anthropic",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.PersonalApi));
                var cGem = chat.SaveConnection(new ChatConnection(
                    "conn-m2a-gemini", "Personal Gemini", "gemini-2.5-pro", "gemini",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.PersonalApi));
                var cDs = chat.SaveConnection(new ChatConnection(
                    "conn-m2a-deepseek", "Personal DeepSeek", "deepseek-chat", "deepseek",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.PersonalApi));
                return (cOai, cAnth, cGem, cDs);
            });
            await win1.LoadConnectionsAsync();

            // Local demo has 0 supported thinking efforts -> ComposerThinkingButton hidden
            Require(!win1.ComposerThinkingButton.IsVisible,
                "ComposerThinkingButton should be hidden when offline-demo is active.");

            approveSwitch = true;
            Require(await win1.SelectComposerModelChoiceInUiAsync(oaiConn, "gpt-5") &&
                    win1.SelectedConnection.Id == openaiConnId &&
                    win1.SelectedConnection.Model == "gpt-5",
                "SelectComposerModelChoiceInUiAsync did not select Work OpenAI · gpt-5.");
            Require(win1.ComposerThinkingButton.IsVisible &&
                    win1.ComposerThinkingMenuPanel.Children.OfType<Button>().Any(static b => (b.Content?.ToString() ?? "").Contains("Extra High", StringComparison.Ordinal)),
                "ComposerThinkingButton did not expose 'Extra High' for OpenAI gpt-5.");

            // One-click same-provider switch to gpt-4.1 without cross-account prompt & hides Thinking button!
            int switchCountBeforeSameProvider = switchPreviews.Count;
            approveSwitch = false;
            Require(await win1.SelectComposerModelChoiceInUiAsync(win1.SelectedConnection, "gpt-4.1") &&
                    win1.SelectedConnection.Model == "gpt-4.1" &&
                    switchPreviews.Count == switchCountBeforeSameProvider &&
                    !win1.ComposerThinkingButton.IsVisible,
                "Same-connection switch to gpt-4.1 unexpectedly prompted or failed to hide ComposerThinkingButton.");

            // Switch back to gpt-5, set ThinkingEffort.High, and verify outbound HTTP payload includes reasoning effort
            Require(await win1.SelectComposerModelChoiceInUiAsync(win1.SelectedConnection, "gpt-5") &&
                    win1.ComposerThinkingButton.IsVisible,
                "Same-connection switch back to gpt-5 failed.");
            var updatedHigh = await win1.SetThinkingEffortInUiAsync(ThinkingEffort.High);
            Require(updatedHigh.ThinkingEffort == ThinkingEffort.High &&
                    (win1.ComposerThinkingButton.Content?.ToString() ?? "").Contains("High", StringComparison.Ordinal),
                "SetThinkingEffortInUiAsync(High) did not update SelectedConnection and ComposerThinkingButton label.");

            await win1.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            win1.Composer.Text = "Verify high reasoning effort on wire";
            await win1.StartReplyAsync(regenerate: false);
            await win1.WaitForStreamForSelfCheckAsync();
            string wireBody = m2aHandler.LastRequestBody ?? "";
            Require(wireBody.Contains("\"reasoning_effort\":\"high\"", StringComparison.Ordinal) ||
                    wireBody.Contains("\"effort\":\"high\"", StringComparison.Ordinal),
                $"OpenAI wire payload did not include high reasoning effort: {wireBody}");

            // Cross-account switch guard from WorkApi (OpenAI) -> PersonalApi (Anthropic)
            approveSwitch = false;
            bool blockedCrossAccount = await win1.SelectComposerModelChoiceInUiAsync(anthConn, "claude-sonnet-4-5");
            Require(!blockedCrossAccount && win1.SelectedConnection.Id == openaiConnId,
                "Cross-account model selection bypassed DestinationSwitchInspector confirmation when rejected.");

            approveSwitch = true;
            Require(await win1.SelectComposerModelChoiceInUiAsync(anthConn, "claude-sonnet-4-5") &&
                    win1.ComposerThinkingButton.IsVisible &&
                    win1.ComposerThinkingMenuPanel.Children.OfType<Button>().Any(static b => (b.Content?.ToString() ?? "").Contains("Max", StringComparison.Ordinal)),
                "Anthropic claude-sonnet-4-5 did not expose 'Max' label in ComposerThinkingMenuPanel.");

            Require(await win1.SelectComposerModelChoiceInUiAsync(dsConn, "deepseek-chat") &&
                    !win1.ComposerThinkingButton.IsVisible,
                "deepseek-chat should hide ComposerThinkingButton.");
            Require(await win1.SelectComposerModelChoiceInUiAsync(dsConn, "deepseek-reasoner") &&
                    win1.ComposerThinkingButton.IsVisible,
                "deepseek-reasoner should show ComposerThinkingButton.");

            // Live catalog refresh over loopback /v1/models + Custom model ID entry
            Require(await win1.SelectComposerModelChoiceInUiAsync(oaiConn, "gpt-5"), "Failed to switch back to Work OpenAI.");
            m2aHandler.EnqueueJsonResponse("{\"data\":[{\"id\":\"gpt-5\"},{\"id\":\"gpt-5-mini\"},{\"id\":\"o4-mini-live\"}]}");
            var refreshedModels = await win1.RefreshComposerModelCatalogInUiAsync();
            Require(refreshedModels.Contains("o4-mini-live", StringComparer.Ordinal) &&
                    win1.PersistedModelCatalogsForSelfCheck[openaiConnId].Contains("o4-mini-live", StringComparer.Ordinal),
                "RefreshComposerModelCatalogInUiAsync did not persist live-discovered 'o4-mini-live' model.");

            Require(await win1.ApplyCustomModelFromComposerInUiAsync("ft:gpt-4.1:acme::custom1") &&
                    win1.SelectedConnection.Model == "ft:gpt-4.1:acme::custom1" &&
                    win1.PersistedModelCatalogsForSelfCheck[openaiConnId].Contains("ft:gpt-4.1:acme::custom1", StringComparer.Ordinal),
                "ApplyCustomModelFromComposerInUiAsync did not activate and persist custom model ID.");
            m2aPassed++;

            // 10c. Unified '+' Menu items, @-mention autocomplete in Chat mode, MessageRegenerateButton on latest assistant card only, NoticePanel × & auto-dismiss
            Require(AutomationProperties.GetName(win1.ComposerPlusButton) == "Add files and context" &&
                    win1.PlusUploadFilesButton is not null &&
                    win1.PlusProjectLibraryButton.IsEnabled &&
                    win1.PlusMentionFileButton.IsEnabled &&
                    win1.PlusPersonalMemoryToggle is not null &&
                    win1.PlusOutboundPreviewButton.IsEnabled,
                "ComposerPlusButton menu items were missing or disabled in active project workspace.");

            win1.SetIncludePersonalMemories(true);
            Require(win1.PlusPersonalMemoryToggle?.IsChecked == true, "SetIncludePersonalMemories(true) did not check PlusPersonalMemoryToggle.");
            win1.SetIncludePersonalMemories(false);

            // Verify '@' autocomplete works in Chat mode too
            await win1.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            win1.Composer.Text = "@spec";
            win1.Composer.CaretIndex = 5;
            var mentionWait = Stopwatch.StartNew();
            while (!win1.MentionAutocompletePopup.IsVisible && mentionWait.ElapsedMilliseconds < 2000)
            {
                await Task.Delay(15);
            }
            Require(win1.MentionAutocompletePopup.IsVisible && win1.MentionSuggestionsList.Items.Count >= 1,
                "Typing '@spec' in Chat mode did not open MentionAutocompletePopup.");
            win1.Composer.Text = "";

            // Generate 2 assistant turns over loopback SSE -> Regenerate button visible ONLY on latest assistant MessageCard
            var demoConn = win1.AllMenuConnectionsForSelfCheck.First(static c => c.Provider == "local");
            _ = await win1.SelectComposerModelChoiceInUiAsync(oaiConn, "gpt-4.1");
            _ = await win1.CreateNewThreadInternalAsync();

            win1.Composer.Text = "First prompt for regenerate check";
            await win1.StartReplyAsync(regenerate: false);
            await win1.WaitForStreamForSelfCheckAsync();

            win1.Composer.Text = "Second prompt for regenerate check";
            await win1.StartReplyAsync(regenerate: false);
            await win1.WaitForStreamForSelfCheckAsync();

            var assistantCards = win1.GetRealizedMessageCards().Where(static c => c.IsAssistant).ToArray();
            Require(assistantCards.Length == 2 &&
                    !assistantCards[0].RegenerateButton.IsVisible &&
                    assistantCards[1].RegenerateButton.IsVisible,
                "MessageRegenerateButton was not restricted to the latest assistant MessageCard.");

            // NoticePanel: Info auto-dismisses after NoticeAutoDismissDelay; Error stays visible until explicitly dismissed
            win1.NoticeAutoDismissDelay = TimeSpan.FromMilliseconds(55);
            win1.ShowNotice("Exported report.pdf.", NoticeSeverity.Info);
            Require(win1.NoticePanel.IsVisible && win1.NoticeDismissButton.IsVisible,
                "ShowNotice(Info) did not display NoticePanel with NoticeDismissButton.");
            var infoDismissSw = Stopwatch.StartNew();
            while (win1.NoticePanel.IsVisible && infoDismissSw.ElapsedMilliseconds < 2000)
            {
                await Task.Delay(15);
            }
            Require(!win1.NoticePanel.IsVisible, "Info notice did not auto-dismiss after NoticeAutoDismissDelay.");

            win1.ShowNotice("Authentication failed with 401.", NoticeSeverity.Error);
            await Task.Delay(110);
            Require(win1.NoticePanel.IsVisible, "Error notice auto-dismissed instead of remaining visible until dismissed.");
            win1.ClearNoticeInUi();
            Require(!win1.NoticePanel.IsVisible, "Dismissing Error notice did not hide NoticePanel.");
            m2aPassed++;

            // 10d. <artifact_markdown> fallback materialization, sandbox:/mnt/data/... link interception & +0 -0 binary diff suppression
            var artThread = await win1.CreateNewThreadInternalAsync();
            await win1.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            m2aHandler.EnqueueSse(
                "data: {\"id\":\"cmpl-fb\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Here is the requested spec:\\n\\n<artifact_markdown title=\\\"Fallback Spec\\\" format=\\\"md\\\">\\n# Fallback Spec\\n\\n| Metric | Target |\\n| --- | --- |\\n| Latency | 12 ms |\\n</artifact_markdown>\"},\"finish_reason\":\"stop\"}]}\n\n" +
                "data: [DONE]\n\n");
            win1.Composer.Text = "Draft the Fallback Spec";
            await win1.StartReplyAsync(regenerate: false);
            await win1.WaitForStreamForSelfCheckAsync();

            win1.ScrollChatStreamToBottom();
            var fbCardControls = FindAllLogicalDescendantsWithArtifactCard(win1.MessageCards);
            var fbAssistantCard = win1.GetRealizedMessageCards().Last();
            Require(fbCardControls.Count >= 1 &&
                    !fbAssistantCard.DisplayedBodyText.Contains("<artifact_markdown", StringComparison.OrdinalIgnoreCase) &&
                    !fbAssistantCard.DisplayedBodyText.Contains("</artifact_markdown", StringComparison.OrdinalIgnoreCase),
                "Fallback <artifact_markdown> block did not materialize ConversationArtifactCard or leaked raw XML tags.");

            // Inject an assistant reply with a sandbox:/mnt/data/... link on the thread that has the materialized ConversationArtifactCard
            var sandboxCard = await win1.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.ListConversationArtifactCards(threadId: artThread.Id).Last());
            await win1.RunInStoresForSelfCheckAsync((chat, _) =>
            {
                var turn = chat.BeginReply(artThread.Id, "Share the download link", demoConn);
                chat.UpdateReply(
                    turn.Id,
                    $"Download the brief here: [Fallback Spec](sandbox:/mnt/data/{sandboxCard.FileName})",
                    "complete",
                    null);
                return true;
            });
            var reloadedArtThread = await win1.RunInStoresForSelfCheckAsync((chat, _) =>
                chat.ListThreads().First(t => t.Id == artThread.Id));
            await win1.LoadThreadAsync(reloadedArtThread);

            win1.ScrollChatStreamToBottom();
            var latestSandboxMsgCard = win1.GetRealizedMessageCards().Last();
            Require(!latestSandboxMsgCard.DisplayedBodyText.Contains("sandbox:/mnt/data", StringComparison.OrdinalIgnoreCase),
                $"MessageCard leaked raw sandbox:/mnt/data URL in prose: '{latestSandboxMsgCard.DisplayedBodyText}'.");
            var sandboxLinkBtns = FindAllButtonsByTagPrefix(latestSandboxMsgCard, "sandbox-link:");
            Require(sandboxLinkBtns.Count == 1, $"Expected 1 interactive sandbox-link button, got {sandboxLinkBtns.Count}.");
            bool openedViaSandboxLink = await win1.HandleMessageLinkClickAsync($"sandbox:/mnt/data/{sandboxCard.FileName}");
            Require(openedViaSandboxLink &&
                    win1.WorkspaceInspectorPane.IsVisible &&
                    win1.CurrentDocumentPreviewArtifact?.Id == sandboxCard.ArtifactId,
                "Clicking sandbox:/mnt/data/... link did not open matching ConversationArtifactCard in Document Preview.");

            // Verify WorkStreamItemsPanel filters +0 -0 binary artifact edits so no 'Edited 1 file (+0 -0)' card renders
            await win1.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            var binCheckTask = await win1.CreateWorkTaskInUiAsync("Binary Artifact Stream Filter Task", bindToCurrentThread: true);
            await win1.RunInStoresForSelfCheckAsync((_, ws) =>
            {
                ws.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: "act_bin_zero_" + Guid.NewGuid().ToString("N"),
                    ProjectId: projM2A.Id,
                    TaskId: binCheckTask.Id,
                    ThreadId: win1.CurrentThread!.Id,
                    TurnId: null,
                    AgentRunId: null,
                    SequenceOrder: 1,
                    Kind: WorkActivityKind.Edit,
                    Title: "Generated report.pdf",
                    Summary: "created",
                    BodyText: "",
                    TargetPath: "exports/report.pdf",
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "completed",
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                return true;
            });
            await win1.RefreshWorkSurfaceAsync(preferTaskId: binCheckTask.Id);
            Require(FindLogicalDescendantByTag(win1.WorkStreamItemsPanel, "edited-files-summary") is null,
                "WorkStreamItemsPanel rendered an 'Edited N files (+0 -0)' diff summary card for a zero-stat binary .pdf artifact.");
            m2aPassed++;
        }
        finally
        {
            await win1.DisposeStoresForSelfCheckAsync();
        }

        // Verify persisted model catalog & custom model ID reload cleanly after cold MainWindow restart without network probe
        var win2 = new MainWindow(new SelfCheckLoopbackHandler(), m2aVault, m2aProfileDir);
        try
        {
            await win2.InitializeForSelfCheckAsync(_ => Task.FromResult(true));
            Require(win2.PersistedModelCatalogsForSelfCheck.TryGetValue(openaiConnId, out var coldModels) &&
                    coldModels.Contains("ft:gpt-4.1:acme::custom1", StringComparer.Ordinal) &&
                    coldModels.Contains("o4-mini-live", StringComparer.Ordinal),
                "Cold MainWindow restart did not reload persisted SQLite connection_model_catalogs.");
            m2aPassed++;
        }
        finally
        {
            await win2.DisposeStoresForSelfCheckAsync();
        }

        // 10e. CLI verification: connection-save --thinking-effort, connection-list, and connection-catalog (batch subprocess)
        if (Environment.ProcessPath is { Length: > 0 } selfExe && File.Exists(selfExe))
        {
            string cliProfileDir = Path.Combine(runDir, "profile-m2a-cli");
            Directory.CreateDirectory(cliProfileDir);

            const string cliBatchInput =
                "{\"command\":\"connection-save\",\"args\":{\"id\":\"c-cli-1\",\"name\":\"CLI OpenAI\",\"provider\":\"openai\",\"model\":\"gpt-5\",\"thinkingEffort\":\"extra_high\"}}\n" +
                "{\"command\":\"connection-catalog\",\"args\":{\"action\":\"save\",\"connectionId\":\"c-cli-1\",\"models\":\"gpt-5,o4-mini-cli\"}}\n" +
                "{\"command\":\"connection-list\",\"args\":{}}\n" +
                "{\"command\":\"connection-catalog\",\"args\":{\"action\":\"get\",\"connectionId\":\"c-cli-1\"}}\n" +
                "{\"command\":\"connection-catalog\",\"args\":{\"action\":\"presets\",\"provider\":\"anthropic\",\"model\":\"claude-sonnet-4-5\"}}\n";
            var (batchExit, batchStdout) = await RunCliSubprocessForSelfCheckAsync(
                selfExe,
                ["--cli", "batch", "--profile-dir", cliProfileDir, "--isolated-vault"],
                stdinText: cliBatchInput);
            Require(batchExit == 0, $"CLI batch connection-save/list/catalog failed ({batchExit}): {batchStdout}");
            var batchLines = batchStdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Require(batchLines.Length == 5, $"Expected 5 NDJSON lines from batch CLI check, got {batchLines.Length}: {batchStdout}");
            using (var docSave = JsonDocument.Parse(batchLines[0]))
            using (var docCatSave = JsonDocument.Parse(batchLines[1]))
            using (var doc0 = JsonDocument.Parse(batchLines[2]))
            using (var doc1 = JsonDocument.Parse(batchLines[3]))
            using (var doc2 = JsonDocument.Parse(batchLines[4]))
            {
                var savedData = docSave.RootElement.GetProperty("data");
                Require(savedData.GetProperty("thinkingEffort").GetString() == "extra_high" &&
                        savedData.GetProperty("supportedThinkingEfforts").EnumerateArray().Any(static e => e.GetString() == "extra_high"),
                    $"CLI connection-save did not return thinkingEffort=extra_high and supportedThinkingEfforts: {batchLines[0]}");
                Require(docCatSave.RootElement.GetProperty("mergedModels").EnumerateArray().Any(static e => e.GetString() == "o4-mini-cli") &&
                        docCatSave.RootElement.GetProperty("curatedModels").EnumerateArray().Any(static e => e.GetString() == "gpt-5.2"),
                    $"CLI connection-catalog save response missing mergedModels/curatedModels: {batchLines[1]}");

                var firstConn = doc0.RootElement.GetProperty("data").GetProperty("connections")[0];
                Require(firstConn.GetProperty("thinkingEffort").GetString() == "extra_high",
                    $"Batch connection-list did not preserve thinkingEffort=extra_high: {batchLines[2]}");
                Require(doc1.RootElement.GetProperty("discoveredModels").EnumerateArray().Any(static e => e.GetString() == "o4-mini-cli"),
                    $"Batch connection-catalog get did not reload SQLite discoveredModels: {batchLines[3]}");
                Require(doc2.RootElement.GetProperty("curatedModels").EnumerateArray().Any(static e => e.GetString() == "claude-sonnet-4-5") &&
                        doc2.RootElement.GetProperty("supportedThinkingEfforts").EnumerateArray().Any(static e => e.GetString() == "extra_high"),
                    $"Batch connection-catalog presets for anthropic missing curatedModels/supportedThinkingEfforts: {batchLines[4]}");
            }
            m2aPassed++;
        }

        return m2aPassed;
    }

    private static bool IsPdfPagePreviewRenderedOnUi(MainWindow w)
    {
        var page = w.CurrentDocumentPreviewModel?.Pdf?.Pages
                       .FirstOrDefault(p => p.PageNumber == w.ActivePdfPageNumberForSelfCheck)
                   ?? w.CurrentDocumentPreviewModel?.Pdf?.Pages.FirstOrDefault();

        if (page is { HasVectorPrimitives: true })
        {
            return w.DocPreviewPdfVectorCanvas.IsVisible &&
                   !w.DocPreviewPdfPageImage.IsVisible &&
                   w.DocPreviewPdfVectorCanvas.Page is { HasVectorPrimitives: true } vp &&
                   ((vp.VectorTextRuns?.Count ?? 0) > 0 || (vp.VectorRects?.Count ?? 0) > 0 || (vp.VectorLines?.Count ?? 0) > 0);
        }

        return w.DocPreviewPdfPageImage.IsVisible &&
               !w.DocPreviewPdfVectorCanvas.IsVisible &&
               w.DocPreviewPdfPageImage.Source is Avalonia.Media.Imaging.Bitmap { PixelSize.Width: > 0, PixelSize.Height: > 0 };
    }

    private static async Task<int> ExecuteM5M6Milestone2BUiChecksAsync(string runDir)
    {
        int m2bPassed = 0;
        string m2bProfileDir = Path.Combine(runDir, "profile-m2b-workbench");
        string wsM2BDir = Path.Combine(runDir, "ws-m2b-workbench");
        Directory.CreateDirectory(m2bProfileDir);
        Directory.CreateDirectory(wsM2BDir);
        SampleArtifactCorpus.EnsureCorpusFiles(wsM2BDir, overwrite: true);
        await File.WriteAllTextAsync(
            Path.Combine(wsM2BDir, "module.cs"),
            "namespace WorkbenchCheck;\npublic static class Engine { public static int Version => 1; }\n",
            Utf8NoBom);

        // 11a. NormalizeInspectorView mapping across all 10 legacy & canonical tab names
        Require(WorkspaceStore.NormalizeInspectorView("preview") == "preview" &&
                WorkspaceStore.NormalizeInspectorView("document-preview") == "preview" &&
                WorkspaceStore.NormalizeInspectorView("document_preview") == "preview" &&
                WorkspaceStore.NormalizeInspectorView("doc_preview") == "preview" &&
                WorkspaceStore.NormalizeInspectorView("files") == "files" &&
                WorkspaceStore.NormalizeInspectorView("explorer") == "files" &&
                WorkspaceStore.NormalizeInspectorView("tree") == "files" &&
                WorkspaceStore.NormalizeInspectorView("search") == "files" &&
                WorkspaceStore.NormalizeInspectorView("library") == "files" &&
                WorkspaceStore.NormalizeInspectorView("changes") == "changes" &&
                WorkspaceStore.NormalizeInspectorView("diff") == "changes" &&
                WorkspaceStore.NormalizeInspectorView("activity") == "activity" &&
                WorkspaceStore.NormalizeInspectorView("agents") == "activity" &&
                WorkspaceStore.NormalizeInspectorView("terminal") == "activity" &&
                WorkspaceStore.NormalizeInspectorView(null) == "files",
            "WorkspaceStore.NormalizeInspectorView did not map all legacy and canonical view names to {preview, files, changes, activity}.");

        var m2bVault = new DpapiIsolatedCredentialStore(m2bProfileDir);
        var m2bHandler = new SelfCheckLoopbackHandler();
        var win = new MainWindow(m2bHandler, m2bVault, m2bProfileDir);
        try
        {
            await win.InitializeForSelfCheckAsync(_ => Task.FromResult(true));
            var proj = await win.CreateAndActivateProjectAsync("M2B Workbench Project", wsM2BDir, "Contextual 4-view workbench.");

            // Verify exact 4-view tab strip & Files submodes + dynamic contextual auto-focus
            Require(win.InspectorTabs.Items.Count == 4 &&
                    win.InspectorTabs.Items[0] is TabItem { Header: "Preview", Tag: "preview" } &&
                    win.InspectorTabs.Items[1] is TabItem { Header: "Files", Tag: "files" } &&
                    win.InspectorTabs.Items[2] is TabItem { Header: "Changes", Tag: "changes" } &&
                    win.InspectorTabs.Items[3] is TabItem { Header: "Activity", Tag: "activity" },
                "InspectorTabs did not expose exact 4 contextual views (Preview, Files, Changes, Activity).");

            await win.OpenWorkDockTabAsync("explorer");
            Require(win.InspectorTabs.SelectedIndex == 1 &&
                    win.ActiveFilesSubmode == "folder" &&
                    win.FilesExplorerViewContainer.IsVisible &&
                    !win.FilesTreeViewContainer.IsVisible,
                "Opening 'explorer' did not route to Files (index 1) in folder submode.");

            await win.OpenWorkDockTabAsync("search");
            Require(win.InspectorTabs.SelectedIndex == 1 &&
                    win.ActiveFilesSubmode == "search" &&
                    win.FilesSearchViewContainer.IsVisible,
                "Opening 'search' did not route to Files (index 1) in search submode.");

            var importedCodeAsset = await win.ImportProjectAssetAsync(
                proj.Id, AssetLinkKind.ProjectCopy, Path.Combine(wsM2BDir, "module.cs"));
            Require(win.InspectorTabs.SelectedIndex == 1 &&
                    win.ActiveFilesSubmode == "library" &&
                    win.FilesLibraryViewContainer.IsVisible &&
                    win.FilesAddMenuButton.IsVisible,
                "ImportProjectAssetAsync did not route to Files (index 1) in library submode.");

            await win.OpenWorkspaceFileInDocumentPreviewAsync(wsM2BDir, "quarterly-brief.docx");
            Require(win.InspectorTabs.SelectedIndex == 0 &&
                    win.DocPreviewHostGrid.IsVisible &&
                    !win.RawFilePreviewHostGrid.IsVisible &&
                    win.DocPreviewDocxPanel.IsVisible,
                "Opening DOCX did not auto-focus Preview (index 0) with DocPreviewHostGrid.");

            _ = await win.OpenAssetPreviewAsync(importedCodeAsset);
            Require(win.InspectorTabs.SelectedIndex == 0 &&
                    win.RawFilePreviewHostGrid.IsVisible &&
                    !win.DocPreviewHostGrid.IsVisible &&
                    win.RawPreviewBackToDocButton.IsVisible,
                "OpenAssetPreviewAsync did not auto-focus Preview (index 0) with RawFilePreviewHostGrid and Artifact view back button.");
            win.ShowDocumentPreviewSurfaceOnUi();
            Require(win.DocPreviewHostGrid.IsVisible && !win.RawFilePreviewHostGrid.IsVisible,
                "ShowDocumentPreviewSurfaceOnUi did not switch Preview back from raw file surface to DocPreviewHostGrid.");

            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            _ = await win.StageWorkFileChangeInUiAsync(
                "module.cs",
                "namespace WorkbenchCheck;\npublic static class Engine { public static int Version => 2; }\n");
            await win.OpenDiffForFileInUiAsync("module.cs");
            Require(win.InspectorTabs.SelectedIndex == 2 &&
                    win.GetActiveInspectorTabTag() == "changes",
                "OpenDiffForFileInUiAsync did not auto-focus Changes view (index 2).");

            await win.OpenWorkDockTabAsync("agents");
            Require(win.InspectorTabs.SelectedIndex == 3 &&
                    win.GetActiveInspectorTabTag() == "activity",
                "OpenWorkDockTabAsync('agents') did not auto-focus Activity view (index 3).");
            await win.OpenWorkDockTabAsync("terminal");
            Require(win.InspectorTabs.SelectedIndex == 3 &&
                    win.GetActiveInspectorTabTag() == "activity",
                "OpenWorkDockTabAsync('terminal') did not auto-focus Activity view (index 3).");
            m2bPassed++;

            // 11b. Clean on-demand Preview toolbar (drawers collapsed by default; mutually exclusive toggling)
            await win.OpenWorkspaceFileInDocumentPreviewAsync(wsM2BDir, "quarterly-brief.docx");
            _ = await win.SaveDocxParagraphEditInPreviewAsync(
                paragraphIndex: 2,
                newText: "Updated paragraph for M2B compare drawer verification.",
                trackChanges: true);

            // Immediately after opening/saving revision, all 4 bottom drawers must be collapsed so document fills viewport
            Require(win.CurrentDocumentPreviewDrawer == PreviewActiveDrawer.None &&
                    !win.DocPreviewEditDrawer.IsVisible &&
                    !win.DocPreviewAnnotationsPanel.IsVisible &&
                    !win.DocPreviewComparePanel.IsVisible &&
                    !win.DocPreviewAskModelBar.IsVisible,
                "Preview opened with a bottom drawer expanded instead of keeping all drawers collapsed by default.");

            win.SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.Edit);
            Require(win.DocPreviewEditDrawer.IsVisible &&
                    win.DocPreviewDocxEditSection.IsVisible &&
                    !win.DocPreviewAnnotationsPanel.IsVisible &&
                    !win.DocPreviewComparePanel.IsVisible &&
                    !win.DocPreviewAskModelBar.IsVisible,
                "Activating Edit drawer did not exclusively show DocPreviewEditDrawer + DocPreviewDocxEditSection.");

            win.SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.Comment);
            Require(!win.DocPreviewEditDrawer.IsVisible &&
                    win.DocPreviewAnnotationsPanel.IsVisible &&
                    !win.DocPreviewComparePanel.IsVisible &&
                    !win.DocPreviewAskModelBar.IsVisible,
                "Switching to Comment drawer did not hide Edit drawer and show DocPreviewAnnotationsPanel.");

            _ = await win.CompareArtifactRevisionsInPreviewAsync(1, 2);
            Require(win.CurrentDocumentPreviewDrawer == PreviewActiveDrawer.Compare &&
                    !win.DocPreviewEditDrawer.IsVisible &&
                    !win.DocPreviewAnnotationsPanel.IsVisible &&
                    win.DocPreviewComparePanel.IsVisible &&
                    !win.DocPreviewAskModelBar.IsVisible,
                "CompareArtifactRevisionsInPreviewAsync did not exclusively activate Compare drawer.");

            win.SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.AskAi);
            Require(!win.DocPreviewEditDrawer.IsVisible &&
                    !win.DocPreviewAnnotationsPanel.IsVisible &&
                    !win.DocPreviewComparePanel.IsVisible &&
                    win.DocPreviewAskModelBar.IsVisible,
                "Switching to AskAi drawer did not exclusively show DocPreviewAskModelBar.");

            win.SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.None);
            Require(!win.DocPreviewEditDrawer.IsVisible &&
                    !win.DocPreviewAnnotationsPanel.IsVisible &&
                    !win.DocPreviewComparePanel.IsVisible &&
                    !win.DocPreviewAskModelBar.IsVisible,
                "Closing Preview drawers to None left a drawer visible.");
            m2bPassed++;

            // 11c. Full-scale responsive layout at 420 px -> 960 px -> 1140 px without postage-stamp clipping
            win.ForceLayoutForSelfCheck(1600, 900);
            _ = await win.SetInspectorDockWidthInUiAsync(420, isOpen: true, activeTab: "preview");
            win.ForceLayoutForSelfCheck(1600, 900);
            double viewportW420 = win.DocPreviewViewportHost.Bounds.Width;
            double viewportH420 = win.DocPreviewViewportHost.Bounds.Height;
            Require(viewportW420 >= 360 && viewportH420 >= 640,
                $"Expected full-height Preview viewport at 420x900 (>=360x640), got {viewportW420:0.#}x{viewportH420:0.#}.");

            _ = await win.SetInspectorDockWidthInUiAsync(960, isOpen: true, activeTab: "preview");
            win.ForceLayoutForSelfCheck(1600, 900);
            double viewportW960 = win.DocPreviewViewportHost.Bounds.Width;
            Require(viewportW960 >= 900 && viewportW960 > viewportW420 + 480,
                $"Widening dock from 420 -> 960 did not scale DocPreviewViewportHost across full width (got {viewportW420:0.#} -> {viewportW960:0.#}).");

            win.ForceLayoutForSelfCheck(1800, 900);
            _ = await win.SetInspectorDockWidthInUiAsync(1140, isOpen: true, activeTab: "changes");
            _ = await win.CompareRevisionsInUiAsync("module.cs", "baseline", "staged", WorkDiffLayoutKind.SideBySide);
            win.ForceLayoutForSelfCheck(1800, 900);
            Require(win.ChangesDiffViewportHost.Bounds.Width >= 1080 && win.ChangesDiffViewportHost.Bounds.Height >= 420,
                $"ChangesDiffViewportHost did not scale to 1140 px dock width (got {win.ChangesDiffViewportHost.Bounds.Width:0.#}x{win.ChangesDiffViewportHost.Bounds.Height:0.#}).");
            m2bPassed++;

            // 11d. Crisp PdfVectorPageControl rendering, responsive FitWidth / FitPage / ExplicitZoom scaling, annotation click & raster fallback
            var vectorPage = new PdfPagePreview(
                PageNumber: 1,
                AnchorRef: "page1",
                WidthPt: 612,
                HeightPt: 792,
                ExtractedText: "Kittex Vector Architecture\nSharp anti-aliased typography at every zoom level.",
                SupportsDirectTextEdit: true,
                PreviewPngPath: null,
                PreviewPngBase64: null,
                Annotations:
                [
                    new PdfAnnotationPreview(1, "Text", new ArtifactRect(72, 620, 220, 28), "Vector callout note", "Reviewer")
                ],
                VectorRects:
                [
                    new PdfVectorRect(48, 48, 516, 56, "#1E293B", "#0F172A", 1.0),
                    new PdfVectorRect(48, 130, 516, 120, "#F8FAFC", "#CBD5E1", 0.75)
                ],
                VectorLines:
                [
                    new PdfVectorLine(48, 116, 564, 116, "#94A3B8", 1.25)
                ],
                VectorTextRuns:
                [
                    new PdfVectorTextRun("Kittex Vector Architecture", 64, 66, 220, 18, "F2", IsBold: true, IsItalic: false, IsMonospace: false, FillHex: "#FFFFFF"),
                    new PdfVectorTextRun("Sharp anti-aliased typography at every zoom level.", 64, 152, 290, 11.5, "F1", IsBold: false, IsItalic: false, IsMonospace: false, FillHex: "#1F2328"),
                    new PdfVectorTextRun(" worker.RenderPreviewAsync(bytes) -> VectorTextRuns ", 64, 178, 310, 10, "F3", IsBold: false, IsItalic: false, IsMonospace: true, FillHex: "#334155")
                ],
                HasVectorPrimitives: true);

            var vectorPreviewModel = new ArtifactPreviewModel(
                Format: ArtifactFormat.Pdf,
                Title: "Vector Architecture Spec",
                FileName: "vector-spec.pdf",
                MediaType: "application/pdf",
                ByteLength: 4096,
                Sha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                PlainText: vectorPage.ExtractedText,
                SourceText: vectorPage.ExtractedText,
                Docx: null,
                Xlsx: null,
                Pptx: null,
                Pdf: new PdfPreviewModel("1.7", 1, false, true, null, [vectorPage]),
                Csv: null,
                MarkdownBlocks: null,
                StructuredEntries: null);

            _ = await win.SetInspectorDockWidthInUiAsync(420, isOpen: true, activeTab: "preview");
            win.ApplyPreviewModelForSelfCheck(vectorPreviewModel, provenance: "Vector self-check");
            win.ForceLayoutForSelfCheck(1600, 900);

            double zoomAt420 = win.CurrentDocumentPreviewZoomFactor;
            Require(win.DocPreviewPdfVectorCanvas.IsVisible &&
                    !win.DocPreviewPdfPageImage.IsVisible &&
                    win.DocPreviewPdfPageImage.Source is null &&
                    zoomAt420 > 0.45 && zoomAt420 < 0.85,
                $"Vector PDF model at 420 px dock did not activate PdfVectorPageControl without raster Bitmap (zoom={zoomAt420:0.###}).");

            _ = await win.SetInspectorDockWidthInUiAsync(960, isOpen: true, activeTab: "preview");
            win.ForceLayoutForSelfCheck(1600, 900);

            double zoomAt960 = win.CurrentDocumentPreviewZoomFactor;
            Require(zoomAt960 > zoomAt420 * 1.8 &&
                    win.DocPreviewPdfVectorCanvas.Bounds.Width > 750,
                $"Widening dock 420 -> 960 in FitWidth mode did not dynamically scale PdfVectorPageControl ZoomFactor ({zoomAt420:0.###} -> {zoomAt960:0.###}, boundsW={win.DocPreviewPdfVectorCanvas.Bounds.Width:0.#}).");

            // Execute actual Skia drawing pass on PdfVectorPageControl to prove vector rects, lines, text runs & annotations render cleanly
            int rtW = Math.Max(320, (int)Math.Ceiling(win.DocPreviewPdfVectorCanvas.Bounds.Width));
            int rtH = Math.Max(400, (int)Math.Ceiling(win.DocPreviewPdfVectorCanvas.Bounds.Height));
            using (var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(rtW, rtH)))
            {
                rtb.Render(win.DocPreviewPdfVectorCanvas);
            }
            Require(win.DocPreviewPdfVectorCanvas.RenderedCardSize.Width > 750 &&
                    win.DocPreviewPdfVectorCanvas.LastRenderedRectCount == 2 &&
                    win.DocPreviewPdfVectorCanvas.LastRenderedLineCount == 1 &&
                    win.DocPreviewPdfVectorCanvas.LastRenderedTextRunCount == 3 &&
                    win.DocPreviewPdfVectorCanvas.LastRenderedAnnotationCount == 1,
                $"PdfVectorPageControl.Render did not draw expected vector primitives (cardW={win.DocPreviewPdfVectorCanvas.RenderedCardSize.Width:0.#}, rects={win.DocPreviewPdfVectorCanvas.LastRenderedRectCount}, lines={win.DocPreviewPdfVectorCanvas.LastRenderedLineCount}, runs={win.DocPreviewPdfVectorCanvas.LastRenderedTextRunCount}, anns={win.DocPreviewPdfVectorCanvas.LastRenderedAnnotationCount}).");

            win.SetDocumentPreviewFitModeInUi(PreviewZoomMode.FitPage);
            double fitPageZoom = win.CurrentDocumentPreviewZoomFactor;
            Require(win.CurrentDocumentPreviewZoomMode == PreviewZoomMode.FitPage && fitPageZoom < zoomAt960,
                $"FitPage mode did not fit full 792pt page height inside 900px window (fitPage={fitPageZoom:0.###}, fitWidth={zoomAt960:0.###}).");

            win.SetDocumentPreviewZoomInUi(1.5);
            Require(win.CurrentDocumentPreviewZoomMode == PreviewZoomMode.ExplicitZoom &&
                    Math.Abs(win.CurrentDocumentPreviewZoomFactor - 1.5) < 0.01 &&
                    win.DocPreviewZoomLabel.Text == "150%",
                $"Explicit 1.5x zoom did not update ZoomFactor and DocPreviewZoomLabel='150%' (got '{win.DocPreviewZoomLabel.Text}').");

            // Clicking an embedded PDF annotation on PdfVectorPageControl opens Comment drawer anchored to that page
            win.DocPreviewPdfVectorCanvas.AnnotationClicked?.Invoke(vectorPage.Annotations[0]);
            Require(win.CurrentDocumentPreviewDrawer == PreviewActiveDrawer.Comment &&
                    win.DocPreviewAnnotationsPanel.IsVisible &&
                    win.DocPreviewAnchorRefInput.Text == "1",
                "Clicking PDF annotation on PdfVectorPageControl did not open Comment drawer anchored to page 1.");

            // Raster fallback when HasVectorPrimitives == false (image-only/scanned PDF)
            var rasterOnlyPage = new PdfPagePreview(
                PageNumber: 1,
                AnchorRef: "page1",
                WidthPt: 612,
                HeightPt: 792,
                ExtractedText: "",
                SupportsDirectTextEdit: false,
                PreviewPngPath: null,
                PreviewPngBase64: null,
                Annotations: [],
                HasVectorPrimitives: false);
            var rasterOnlyModel = vectorPreviewModel with
            {
                Title = "Scanned Fallback PDF",
                FileName = "scanned-fallback.pdf",
                Pdf = new PdfPreviewModel("1.7", 1, false, false, "Scanned image-only PDF.", [rasterOnlyPage])
            };
            win.ApplyPreviewModelForSelfCheck(rasterOnlyModel, pagePngs: [CreateSamplePngBytes()], provenance: "Scanned fallback");
            Require(!win.DocPreviewPdfVectorCanvas.IsVisible &&
                    win.DocPreviewPdfPageImage.IsVisible &&
                    win.DocPreviewPdfPageImage.Source is Avalonia.Media.Imaging.Bitmap,
                "PDF page with HasVectorPrimitives=false did not fall back cleanly to DocPreviewPdfPageImage Bitmap.");
            m2bPassed++;
        }
        finally
        {
            await win.DisposeStoresForSelfCheckAsync();
        }

        return m2bPassed;
    }

    private static async Task<int> ExecuteM7ConnectorUiChecksAsync(string runDir)
    {
        int m7Passed = 0;
        string m7ProfileDir = Path.Combine(runDir, "profile-m7-connectors");
        string wsAlphaM7Dir = Path.Combine(runDir, "ws-m7-alpha");
        string wsIsoM7Dir = Path.Combine(runDir, "ws-m7-isolated");
        string pluginFixturesDir = Path.Combine(runDir, "m7-plugins");
        Directory.CreateDirectory(m7ProfileDir);
        Directory.CreateDirectory(wsAlphaM7Dir);
        Directory.CreateDirectory(wsIsoM7Dir);
        Directory.CreateDirectory(pluginFixturesDir);

        string localReadmePath = Path.Combine(wsAlphaM7Dir, "local-notes.md");
        await File.WriteAllTextAsync(localReadmePath, "# Local Alpha Notes\nLocal file baseline.\n", Utf8NoBom);
        string stdioTracePath = Path.Combine(runDir, "m7-stdio-cancel-trace.log");

        var m7Vault = new DpapiIsolatedCredentialStore(m7ProfileDir);
        await using var httpMcpServer = new LoopbackMcpHttpServer();
        const string expectedMcpBearer = "mcp-http-secret-token-m7-991122";
        httpMcpServer.SetExpectedBearerToken(expectedMcpBearer);

        await using var cloudServer = new PilotCloudLoopbackServer(seedDefaultFiles: true);

        var win = new MainWindow(OriginCredentialGuard.CreateOriginBoundHandler(), m7Vault, m7ProfileDir);
        int? lingerCheckPluginPid = null;
        int? lingerCheckStdioPid = null;

        try
        {
            await win.InitializeForSelfCheckAsync(_ => Task.FromResult(true));
            var runtime = win.ConnectorRuntimeForSelfCheck
                ?? throw new InvalidOperationException("MainWindow did not initialize ConnectorRuntimeManager.");

            // 12a. Clean layout, accessibility & contextual Write-back visibility invariants
            Require(AutomationProperties.GetName(win.Composer) == "Message",
                "M7 regression: Composer lost AutomationProperties.Name='Message'.");
            Require(win.InspectorTabs.Items.Count == 4 &&
                    win.InspectorTabs.Items[0] is TabItem { Header: "Preview", Tag: "preview" } &&
                    win.InspectorTabs.Items[1] is TabItem { Header: "Files", Tag: "files" } &&
                    win.InspectorTabs.Items[2] is TabItem { Header: "Changes", Tag: "changes" } &&
                    win.InspectorTabs.Items[3] is TabItem { Header: "Activity", Tag: "activity" },
                "M7 regression: InspectorTabs must retain exact 4 contextual tabs (Preview, Files, Changes, Activity).");
            Require(win.CurrentDocumentPreviewDrawer == PreviewActiveDrawer.None,
                "M7 regression: Document Preview drawers must remain collapsed by default.");
            Require(win.ConnectorsButton is not null &&
                    AutomationProperties.GetName(win.ConnectorsButton) == "Connectors, plugins and MCP" &&
                    win.PlusConnectorResourcesButton is not null &&
                    AutomationProperties.GetName(win.PlusConnectorResourcesButton) == "Add cited resource or prompt from connectors and MCP" &&
                    win.PlusManageConnectorsButton is not null &&
                    AutomationProperties.GetName(win.PlusManageConnectorsButton) == "Manage connectors, plugins and MCP" &&
                    win.DocPreviewWriteBackButton is not null &&
                    !win.DocPreviewWriteBackButton.IsVisible &&
                    AutomationProperties.GetName(win.DocPreviewWriteBackButton) == "Write back revision to cloud connector",
                "M7 entry points in MainWindow (ConnectorsButton, Plus menu items, hidden-by-default DocPreviewWriteBackButton) missing or mislabeled.");

            var projAlpha = await win.CreateAndActivateProjectAsync("M7 Alpha Workspace", wsAlphaM7Dir, "Cite external MCP and cloud sources accurately.");
            var projIsolated = await win.CreateAndActivateProjectAsync("M7 Isolated Workspace", wsIsoM7Dir, "No connectors enabled.");
            await win.SwitchProjectContextAsync(projAlpha.Id);

            await win.OpenWorkspaceFileInDocumentPreviewAsync(wsAlphaM7Dir, "local-notes.md");
            Require(win.DocPreviewWriteBackButton is { IsVisible: false },
                "DocPreviewWriteBackButton must stay hidden when previewing a local project file.");
            m7Passed++;

            // 12b. Versioned plugin manifest disclosure (m7-manifest) & isolated plugin host start/stop (m7-host)
            bool rejectedBadVersion = false;
            try
            {
                _ = runtime.InspectPluginManifestJson("""
                    {
                      "schemaVersion": "kittex.plugin.v2",
                      "id": "bad.version",
                      "name": "Unsupported V2",
                      "version": "2.0.0",
                      "publisher": { "name": "Test" },
                      "requestedCapabilities": ["tools"]
                    }
                    """);
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "unsupported_plugin_manifest_version")
            {
                rejectedBadVersion = true;
            }
            Require(rejectedBadVersion, "PluginManifestReader did not reject unsupported schemaVersion kittex.plugin.v2.");

            string manifestPath = Path.Combine(pluginFixturesDir, "notes-helper.plugin.json");
            string validManifestJson = """
                {
                  "schemaVersion": "kittex.plugin.v1",
                  "id": "kittex.notes-helper",
                  "name": "Kittex Notes Helper",
                  "version": "1.2.0",
                  "description": "Isolated research helper providing tools, cited reference notes, and prompts.",
                  "publisher": {
                    "name": "Kittex Labs",
                    "domain": "kittex.dev",
                    "verified": true,
                    "contact": "security@kittex.dev"
                  },
                  "requestedCapabilities": ["tools", "resources", "prompts", "project_read"],
                  "tools": [
                    {
                      "name": "summarize_topic",
                      "description": "Summarize a topic inside the isolated plugin host",
                      "inputSchema": { "type": "object", "properties": { "topic": { "type": "string" } } },
                      "outputTemplate": "Isolated plugin summary for {{topic}}"
                    }
                  ],
                  "resources": [
                    {
                      "uri": "plugin://kittex.notes-helper/handbook",
                      "name": "handbook",
                      "title": "Plugin Engineering Handbook",
                      "mediaType": "text/markdown",
                      "contentText": "# Plugin Engineering Handbook\nIsolated host capability boundary.",
                      "revision": "plug-rev-1"
                    }
                  ],
                  "prompts": [
                    {
                      "name": "audit_checklist",
                      "description": "Generate a security audit checklist",
                      "arguments": [{ "name": "service", "description": "Service name", "required": true }],
                      "templateText": "Run a capability audit for {{service}}."
                    }
                  ]
                }
                """;
            await File.WriteAllTextAsync(manifestPath, validManifestJson, Utf8NoBom);

            var inspectedManifest = runtime.InspectPluginManifestFile(manifestPath);
            Require(inspectedManifest.SchemaVersion == "kittex.plugin.v1" &&
                    inspectedManifest.Publisher.Name == "Kittex Labs" &&
                    inspectedManifest.Publisher.Domain == "kittex.dev" &&
                    inspectedManifest.Publisher.Verified &&
                    inspectedManifest.CapabilityDisclosures.Count == 4 &&
                    !runtime.Plugins.IsHostRunning(inspectedManifest.Id),
                "InspectPluginManifestFile did not return publisher & 4 capability disclosures with zero running host processes.");

            var manifestDialog = ConnectorDialogs.CreatePluginManifestDisclosureDialog(inspectedManifest, projAlpha);
            manifestDialog.Measure(new Avalonia.Size(560, 680));
            manifestDialog.Arrange(new Avalonia.Rect(0, 0, 560, 680));
            string manifestDialogText = CollectAllVisibleText(manifestDialog);
            Require(manifestDialogText.Contains("Kittex Labs", StringComparison.Ordinal) &&
                    manifestDialogText.Contains("Verified publisher", StringComparison.Ordinal) &&
                    manifestDialogText.Contains("kittex.plugin.v1", StringComparison.Ordinal) &&
                    manifestDialogText.Contains("Callable Tools", StringComparison.Ordinal) &&
                    manifestDialogText.Contains("Scoped Project Read", StringComparison.Ordinal),
                $"PluginManifestDisclosureDialog did not render publisher and plain-language capability disclosures: {manifestDialogText}");

            var (pluginReg, _) = runtime.RegisterPluginFromFile(manifestPath);
            Require(pluginReg.Status == PluginStatus.Disabled && !runtime.Plugins.IsHostRunning(pluginReg.Id),
                "RegisterPluginFromFile must register plugin disabled without starting a host process.");

            var enabledSnap = await runtime.EnablePluginInProjectAsync(projAlpha.Id, pluginReg.Id);
            int firstPluginPid = enabledSnap.CurrentHostPid ?? 0;
            Require(enabledSnap.IsHostRunning && firstPluginPid > 0 && ConnectorProcessContainment.IsOsProcessAlive(firstPluginPid),
                $"Enabling plugin did not start live isolated Kittex.PluginHost OS process (pid={firstPluginPid}).");

            var mgmtHandles = ConnectorDialogs.CreateManagementDialog(win, runtime, projAlpha, win.CurrentThread?.Id, initialTabIndex: 1);
            await mgmtHandles.RefreshAsync();
            Require(mgmtHandles.Tabs.Items.Count == 3 &&
                    CollectAllVisibleText(mgmtHandles.PluginCardsPanel).Contains($"Isolated host · PID {firstPluginPid}", StringComparison.Ordinal),
                "Connectors management dialog did not display live 'Isolated host · PID' badge on enabled plugin card.");

            var disabledSnap = await runtime.DisablePluginAsync(pluginReg.Id, projAlpha.Id);
            await mgmtHandles.RefreshAsync();
            Require(!disabledSnap.IsHostRunning &&
                    disabledSnap.CurrentHostPid is null &&
                    !ConnectorProcessContainment.IsOsProcessAlive(firstPluginPid) &&
                    CollectAllVisibleText(mgmtHandles.PluginCardsPanel).Contains("Stopped", StringComparison.Ordinal),
                $"Disabling plugin did not deterministically stop OS PID {firstPluginPid} and update card to Stopped.");

            // Re-enable plugin for project-scoped catalog & crash checks
            var reenabledSnap = await runtime.EnablePluginInProjectAsync(projAlpha.Id, pluginReg.Id);
            Require(reenabledSnap.IsHostRunning && reenabledSnap.CurrentHostPid is > 0,
                "Failed to re-enable isolated plugin host.");
            m7Passed++;

            // 12c. Local stdio MCP (m7-stdio), authenticated Streamable HTTP MCP (m7-http), project discovery (m7-discover), Work permissions & cancellation (m7-invoke)
            var (fixtureExe, fixtureArgs, _) = PluginHostExecutableResolver.ResolveMcpFixtureServerCommand(
                negotiateVersion: McpProtocolVersions.Latest,
                traceFilePath: stdioTracePath);
            var stdioSaved = runtime.SaveMcpServer(
                id: "mcp-stdio-alpha",
                displayName: "Local Stdio Fixture",
                transportKind: McpTransportKind.Stdio,
                command: fixtureExe,
                arguments: fixtureArgs,
                requestedProtocolVersion: McpProtocolVersions.Latest,
                projectId: projAlpha.Id,
                enableInProject: true);
            var stdioConnected = await runtime.ConnectMcpServerAsync(stdioSaved.Id);
            Require(stdioConnected.Status == McpServerStatus.Connected &&
                    stdioConnected.NegotiatedProtocolVersion == McpProtocolVersions.Latest &&
                    stdioConnected.LastPid is > 0,
                "Failed to connect local stdio MCP fixture server with negotiated 2025-03-26 revision.");

            // Verify wrong Bearer token maps cleanly to AuthRequired before connecting with valid Bearer token
            var httpSavedBad = runtime.SaveMcpServer(
                id: "mcp-http-alpha",
                displayName: "Remote Streamable HTTP MCP",
                transportKind: McpTransportKind.StreamableHttp,
                endpointUrl: httpMcpServer.EndpointUrl,
                bearerToken: "wrong-token",
                requestedProtocolVersion: McpProtocolVersions.Latest,
                projectId: projAlpha.Id,
                enableInProject: true);
            bool caughtAuthFailed = false;
            try
            {
                _ = await runtime.ConnectMcpServerAsync(httpSavedBad.Id);
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "mcp_auth_failed")
            {
                caughtAuthFailed = true;
            }
            Require(caughtAuthFailed && runtime.Store.RequireMcpServer(httpSavedBad.Id).Status == McpServerStatus.AuthRequired,
                "Streamable HTTP 401 did not throw mcp_auth_failed and mark server status AuthRequired.");

            _ = runtime.SaveMcpServer(
                id: httpSavedBad.Id,
                displayName: "Remote Streamable HTTP MCP",
                transportKind: McpTransportKind.StreamableHttp,
                endpointUrl: httpMcpServer.EndpointUrl,
                bearerToken: expectedMcpBearer,
                requestedProtocolVersion: McpProtocolVersions.Latest,
                projectId: projAlpha.Id,
                enableInProject: true);
            httpMcpServer.SetRespondWithSse(true);
            var httpConnected = await runtime.ConnectMcpServerAsync(httpSavedBad.Id);
            Require(httpConnected.Status == McpServerStatus.Connected &&
                    httpConnected.NegotiatedProtocolVersion == McpProtocolVersions.Latest,
                "Failed to connect authenticated Streamable HTTP MCP server.");

            await mgmtHandles.RefreshAsync();
            string mcpCardsText = CollectAllVisibleText(mgmtHandles.McpCardsPanel);
            Require(mcpCardsText.Contains("Local Stdio Fixture", StringComparison.Ordinal) &&
                    mcpCardsText.Contains("Remote Streamable HTTP MCP", StringComparison.Ordinal) &&
                    mcpCardsText.Contains("MCP 2025-03-26", StringComparison.Ordinal) &&
                    mcpCardsText.Contains("Connected", StringComparison.Ordinal),
                $"Management dialog MCP tab did not display connected stdio and Streamable HTTP cards: {mcpCardsText}");

            // Project-scoped discovery: Alpha sees stdio + HTTP + plugin; Isolated project sees zero!
            var alphaCatalog = await runtime.DiscoverProjectCatalogAsync(projAlpha.Id, forceRefresh: true);
            var isolatedCatalog = await runtime.DiscoverProjectCatalogAsync(projIsolated.Id, forceRefresh: true);
            Require(alphaCatalog.Tools.Count >= 5 &&
                    alphaCatalog.Resources.Count >= 5 &&
                    alphaCatalog.Prompts.Count >= 3 &&
                    alphaCatalog.Tools.Any(static t => t.SourceKind == "mcp_stdio") &&
                    alphaCatalog.Tools.Any(static t => t.SourceKind == "mcp_http") &&
                    alphaCatalog.Tools.Any(static t => t.SourceKind == "plugin"),
                "DiscoverProjectCatalogAsync in Alpha did not aggregate stdio MCP, Streamable HTTP MCP, and isolated plugin surfaces.");
            Require(isolatedCatalog.Tools.Count == 0 && isolatedCatalog.Resources.Count == 0 && isolatedCatalog.Prompts.Count == 0,
                "DiscoverProjectCatalogAsync leaked tools/resources/prompts into an unenabled project.");

            // Rootless project Work permission approval routing (AskBeforeEditsAndCommands -> inline approval card -> Allow once)
            var projRootless = await win.CreateAndActivateProjectAsync("M7 Cloud-Only Rootless", rootPath: null, "Rootless connector workspace.");
            runtime.Store.SetProjectMcpBinding(projRootless.Id, stdioConnected.Id, isEnabled: true);
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            _ = await win.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AskBeforeEditsAndCommands);

            var echoArgs = JsonSerializer.SerializeToElement(new { message = "Rootless approval test" });
            var pausedCall = await runtime.InvokeMcpToolThroughWorkAsync(
                projectId: projRootless.Id,
                serverId: stdioConnected.Id,
                toolName: "echo_context",
                arguments: echoArgs,
                threadId: win.CurrentThread!.Id,
                policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
            Require(pausedCall.PausedForApproval && pausedCall.PendingApproval is not null,
                "InvokeMcpToolThroughWorkAsync under AskBeforeEditsAndCommands did not pause for Work approval.");

            await win.RefreshWorkSurfaceAsync(preferTaskId: pausedCall.TaskId);
            string rootlessStreamText = CollectAllVisibleText(win.WorkStreamItemsPanel);
            Require(!win.WorkApprovalsPanel.IsVisible &&
                    win.PendingWorkApprovalCount == 1 &&
                    rootlessStreamText.Contains("Allow once", StringComparison.Ordinal) &&
                    rootlessStreamText.Contains("Allow for this task", StringComparison.Ordinal) &&
                    win.WorkAttentionQueuePanel.Children.Count >= 1,
                "WorkStreamItemsPanel and WorkAttentionQueuePanel did not surface inline pending MCP tool approval on rootless project.");

            var resolvedApproval = await win.ResolveWorkPolicyApprovalInUiAsync(pausedCall.PendingApproval!.Id, "allow_once", autoResume: true);
            var completedRootlessStep = runtime.Store.RequireWorkTask(pausedCall.TaskId).Steps.Single(s => s.Id == pausedCall.Step.Id);
            Require(resolvedApproval is not null &&
                    completedRootlessStep.Status == WorkStepStatus.Completed &&
                    completedRootlessStep.ExecutionCount == 1,
                $"Approving inline MCP tool card on rootless project did not execute step once to Completed (got {completedRootlessStep.Status}).");

            // End-to-end user cancellation propagation (notifications/cancelled + WorkStep Cancelled)
            await win.SwitchProjectContextAsync(projAlpha.Id);
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            _ = await win.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);

            var cancelTask = await win.CreateWorkTaskInUiAsync("Cancelable MCP call");
            var slowArgs = JsonSerializer.SerializeToElement(new { delayMs = 10000, label = "ui-cancel-check" });
            var startedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            var inFlightTask = Task.Run(() => runtime.InvokeMcpToolThroughWorkAsync(
                projectId: projAlpha.Id,
                serverId: httpConnected.Id,
                toolName: "slow_cancellable_op",
                arguments: slowArgs,
                taskId: cancelTask.Id,
                threadId: win.CurrentThread!.Id,
                policyOverride: WorkExecutionPolicy.AutoWithinProjectScope,
                onRequestIdAssigned: reqId => startedTcs.TrySetResult(reqId)));

            string assignedRpcId = await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(80);
            await runtime.CancelTaskOperationsAsync(cancelTask.Id);

            bool threwCancelled = false;
            try
            {
                _ = await inFlightTask;
            }
            catch (OperationCanceledException)
            {
                threwCancelled = true;
            }
            var cancelledStep = runtime.Store.RequireWorkTask(cancelTask.Id).Steps.Last();
            Require(threwCancelled &&
                    cancelledStep.Status == WorkStepStatus.Cancelled &&
                    httpMcpServer.CancelledRequests.Any(c => c.RequestId == assignedRpcId),
                $"Cancelling in-flight MCP tool call did not propagate notifications/cancelled for requestId={assignedRpcId} and mark WorkStep Cancelled.");
            m7Passed++;

            // 12d. Pilot cloud-file connector OAuth PKCE (m7-oauth), multi-source citations (m7-read), private isolation & conflict-safe write-back (m7-write)
            const string cloudConnectorId = "pilot-cloud-m7";
            var cloudSaved = runtime.SaveCloudConnector(
                id: cloudConnectorId,
                displayName: "Pilot Cloud Drive",
                endpointBaseUrl: cloudServer.BaseUrl,
                authorizationEndpoint: cloudServer.AuthorizationEndpoint,
                tokenEndpoint: cloudServer.TokenEndpoint,
                revocationEndpoint: cloudServer.RevocationEndpoint,
                clientId: "kittex-ui-selfcheck",
                projectId: projAlpha.Id,
                enableInProject: true);

            var initialConsentDialog = ConnectorDialogs.CreateOAuthScopeConsentDialog(cloudSaved, [], [PilotCloudScopes.FilesRead]);
            string initialConsentText = CollectAllVisibleText(initialConsentDialog);
            Require(initialConsentText.Contains(cloudSaved.EndpointOrigin, StringComparison.Ordinal) &&
                    initialConsentText.Contains("files.read", StringComparison.Ordinal),
                "Initial OAuth consent dialog did not disclose origin and files.read scope.");

            // Tampered OAuth state must fail with oauth_state_mismatch
            bool rejectedTamperedState = false;
            var tamperSession = runtime.BeginConnectorConsentFlow(cloudSaved.Id, [PilotCloudScopes.FilesRead]);
            var (tamperCode, _) = await cloudServer.ApproveConsentOverHttpAsync(tamperSession.AuthorizationUrl);
            try
            {
                _ = await runtime.CompleteConnectorConsentFlowAsync(tamperSession.SessionId, tamperCode, "tampered-state-value");
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "oauth_state_mismatch")
            {
                rejectedTamperedState = true;
            }
            Require(rejectedTamperedState, "CompleteConnectorConsentFlowAsync did not reject mismatched OAuth state.");

            var readConsentSession = runtime.BeginConnectorConsentFlow(cloudSaved.Id, [PilotCloudScopes.FilesRead]);
            var (authCode1, authState1) = await cloudServer.ApproveConsentOverHttpAsync(readConsentSession.AuthorizationUrl, "ryan@kittex.dev");
            var cloudActiveReadOnly = await runtime.CompleteConnectorConsentFlowAsync(readConsentSession.SessionId, authCode1, authState1);
            Require(cloudActiveReadOnly.LifecycleState == CloudConnectorLifecycleState.Active &&
                    cloudActiveReadOnly.GrantedScopes.SequenceEqual([PilotCloudScopes.FilesRead]) &&
                    cloudActiveReadOnly.AccountLabel == "ryan@kittex.dev",
                "Pilot cloud connector did not activate with read-only files.read scope.");

            // Verify zero plaintext secret persistence in SQLite (db + wal) or DPAPI vault binary
            byte[] wsDbBytes = await ReadSharedFileBytesAsync(Path.Combine(m7ProfileDir, "workspace.db"));
            string wsWalPath = Path.Combine(m7ProfileDir, "workspace.db-wal");
            byte[] wsWalBytes = File.Exists(wsWalPath) ? await ReadSharedFileBytesAsync(wsWalPath) : [];
            byte[] vaultRaw = await ReadSharedFileBytesAsync(m7Vault.VaultPath);
            Require(!ContainsBytes(wsDbBytes, Encoding.UTF8.GetBytes(expectedMcpBearer)) &&
                    !ContainsBytes(wsWalBytes, Encoding.UTF8.GetBytes(expectedMcpBearer)) &&
                    !ContainsBytes(vaultRaw, Encoding.UTF8.GetBytes(expectedMcpBearer)),
                "MCP bearer token leaked in plaintext to workspace.db, workspace.db-wal, or test-vault.bin.");

            // Retrieve cited resources from ALL THREE sources (stdio MCP, Streamable HTTP MCP, Pilot Cloud Connector) into Alpha
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            string activeChatThreadId = win.CurrentThread!.Id;
            var stdioCitation = await runtime.ReadMcpResourceAndCiteAsync(
                projAlpha.Id, stdioConnected.Id, "mcp://stdio-fixture/docs/architecture-brief", threadId: activeChatThreadId);
            var httpCitation = await runtime.ReadMcpResourceAndCiteAsync(
                projAlpha.Id, httpConnected.Id, "mcp://http-fixture/docs/cloud-architecture", threadId: activeChatThreadId);
            var cloudRead = await runtime.ReadCloudFileAndCiteAsync(
                projAlpha.Id, cloudActiveReadOnly.Id, "file_product_roadmap", threadId: activeChatThreadId);
            var cloudCitation = cloudRead.Citation;

            win.SetSelectedTurnCitationsInUi([stdioCitation.Id, httpCitation.Id, cloudCitation.Id]);
            Require(win.SelectedAssetsPanel.IsVisible && win.SelectedAssetsPanel.Children.Count == 3,
                $"Expected 3 citation chips in SelectedAssetsPanel, got {win.SelectedAssetsPanel.Children.Count}.");

            // Preview MCP citation vs Cloud citation -> DocPreviewWriteBackButton strictly visible ONLY on cloud_connector
            await win.OpenCitationInDocumentPreviewAsync(stdioCitation);
            Require(win.InspectorTabs.SelectedIndex == 0 && win.DocPreviewWriteBackButton is { IsVisible: false },
                "Opening stdio MCP citation in Preview must NOT show DocPreviewWriteBackButton.");

            await win.OpenCitationInDocumentPreviewAsync(httpCitation);
            Require(win.InspectorTabs.SelectedIndex == 0 && win.DocPreviewWriteBackButton is { IsVisible: false },
                "Opening Streamable HTTP MCP citation in Preview must NOT show DocPreviewWriteBackButton.");

            await win.OpenCitationInDocumentPreviewAsync(cloudCitation);
            Require(win.InspectorTabs.SelectedIndex == 0 && win.DocPreviewWriteBackButton is { IsVisible: true },
                "Opening cloud_connector citation in Preview MUST show DocPreviewWriteBackButton.");

            // Private-thread outbound preview omits ambient connectors while preserving explicit citations
            await win.SetCurrentThreadPrivateAsync(win.CurrentThread!, isPrivate: true);
            var privateOutPreview = await win.BuildCurrentOutboundPreviewAsync();
            Require(privateOutPreview is not null &&
                    privateOutPreview.IsPrivateThread &&
                    (privateOutPreview.IncludedExternalResources?.Count ?? 0) == 3 &&
                    privateOutPreview.OmittedItems.Any(static o => o.ItemKind == "connector_context" && o.Reason == OutboundContextAssembler.PrivateIsolationReason),
                "Private-thread OutboundContextPreview did not isolate ambient connectors while keeping explicit external citations.");
            await win.SetCurrentThreadPrivateAsync(win.CurrentThread!, isPrivate: false);

            // Send Chat turn with the 3 citations -> verify clickable citation badges on MessageCard open cached snapshot in Preview
            var fastCodexM7 = await win.RunInStoresForSelfCheckAsync((chat, _) =>
                chat.SaveConnection(new ChatConnection(
                    "conn-m7-codex-fast", "M7 Fast Session", "gpt-5-codex", "codex",
                    AccessKind: ConnectionAccessKind.SubscriptionSession,
                    BillingKind: BillingProfileKind.PersonalSubscription)));
            win.ConfigureCodexOverridesForSelfCheck(
                clientFactory: _ => Task.FromResult(new CodexAppServerClient(
                    new SelfCheckCodexTransport(exhaustQuota: false),
                    approvalHandler: (_, _) => Task.FromResult(CodexApprovalDecision.Accept))),
                approvalApprover: (_, _) => Task.FromResult(CodexApprovalDecision.Accept));
            await win.LoadConnectionsAsync();
            _ = await win.ApplyConnectionSelectionAsync(win.SelectedConnection, fastCodexM7);
            win.SetSelectedTurnCitationsInUi([stdioCitation.Id, httpCitation.Id, cloudCitation.Id]);
            win.Composer.Text = "Synthesize the cited stdio, HTTP, and cloud architecture notes.";
            await win.StartReplyAsync(regenerate: false);
            await win.WaitForStreamForSelfCheckAsync();
            win.ConfigureCodexOverridesForSelfCheck(null, null);

            win.ScrollChatStreamToBottom();
            var renderedCards = win.GetRealizedMessageCards().ToArray();
            Require(renderedCards.Length >= 2 && renderedCards.Any(static mc => mc.Citations.Count >= 3 && mc.CitationsPanel.IsVisible),
                "MessageCard did not render clickable citation badges for the 3 external sources.");
            var badgeButtons = renderedCards.SelectMany(static mc => mc.CitationsPanel.Children.OfType<Button>()).ToArray();
            Require(badgeButtons.Any(b => (b.Content as string ?? "").Contains("Pilot Cloud Drive · Product Roadmap Q4.md · etag-v1", StringComparison.Ordinal)),
                "MessageCard citation badge did not format '[ProviderLabel · Title · rev]'.");

            // Attempting write-back without files.write throws ConnectorScopeConsentRequiredException -> incremental scope consent -> 200 OK write-back -> 409 Conflict preservation
            ConnectorScopeConsentRequiredException? caughtScopeEx = null;
            try
            {
                _ = await win.StageOrExecuteCloudWriteBackInUiAsync(
                    projAlpha.Id,
                    cloudActiveReadOnly.Id,
                    "file_product_roadmap",
                    cloudCitation.RemoteRevisionId!,
                    Utf8NoBom.GetBytes("# Product Roadmap Q4\n\n- Approved revision 2.\n"),
                    citationId: cloudCitation.Id,
                    approveImmediately: true);
            }
            catch (ConnectorScopeConsentRequiredException ex)
            {
                caughtScopeEx = ex;
            }
            Require(caughtScopeEx is not null &&
                    caughtScopeEx.ErrorCode == "scope_consent_required" &&
                    caughtScopeEx.CurrentScopes.Contains(PilotCloudScopes.FilesRead) &&
                    caughtScopeEx.MissingScopes.Contains(PilotCloudScopes.FilesWrite),
                "Write-back with read-only token did not throw ConnectorScopeConsentRequiredException for files.write.");

            var upgradeDialog = ConnectorDialogs.CreateOAuthScopeConsentDialog(
                cloudActiveReadOnly,
                caughtScopeEx!.CurrentScopes,
                caughtScopeEx.RequiredScopes);
            string upgradeDialogText = CollectAllVisibleText(upgradeDialog);
            Require(upgradeDialogText.Contains("files.read", StringComparison.Ordinal) &&
                    upgradeDialogText.Contains("files.write", StringComparison.Ordinal) &&
                    upgradeDialogText.Contains("New permission", StringComparison.Ordinal),
                $"Incremental OAuth scope consent dialog did not clearly disclose existing files.read and new files.write: {upgradeDialogText}");

            // Cancelling expanded consent must keep existing files.read active!
            var cancelledUpgradeSession = runtime.BeginConnectorConsentFlow(
                cloudActiveReadOnly.Id,
                [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);
            var afterCancelUpgrade = runtime.CancelConnectorConsentFlow(cancelledUpgradeSession.SessionId);
            Require(afterCancelUpgrade.LifecycleState == CloudConnectorLifecycleState.Active &&
                    afterCancelUpgrade.GrantedScopes.Contains(PilotCloudScopes.FilesRead),
                "Cancelling incremental write-scope consent broke existing read-only connector access.");

            // Complete expanded files.read + files.write consent
            var writeConsentSession = runtime.BeginConnectorConsentFlow(
                cloudActiveReadOnly.Id,
                [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);
            var (authCode2, authState2) = await cloudServer.ApproveConsentOverHttpAsync(writeConsentSession.AuthorizationUrl, "ryan@kittex.dev");
            var cloudWithWrite = await runtime.CompleteConnectorConsentFlowAsync(writeConsentSession.SessionId, authCode2, authState2);
            Require(cloudWithWrite.GrantedScopes.Contains(PilotCloudScopes.FilesRead) &&
                    cloudWithWrite.GrantedScopes.Contains(PilotCloudScopes.FilesWrite),
                "Expanded OAuth consent did not grant both files.read and files.write.");

            // Clean write-back (200 OK -> etag-v2)
            const string cleanRev2Text = "# Product Roadmap Q4\n\n- Ship Milestone 7 cleanly.\n- Clean write-back v2 committed.\n";
            var diffPreview = ConnectorDialogs.ComputeCloudWriteBackDiff(
                cloudCitation.Title,
                Utf8NoBom.GetBytes(cloudRead.TextPreview),
                Utf8NoBom.GetBytes(cleanRev2Text));
            var wbPreviewDialog = ConnectorDialogs.CreateCloudWriteBackPreviewDialog(
                cloudCitation,
                cloudCitation.RemoteRevisionId!,
                diffPreview.UnifiedDiff,
                diffPreview.LinesAdded,
                diffPreview.LinesRemoved);
            Require(CollectAllVisibleText(wbPreviewDialog).Contains("etag-v1", StringComparison.Ordinal),
                "Cloud write-back preview dialog did not display base revision.");

            var committedWb = await win.StageOrExecuteCloudWriteBackInUiAsync(
                projAlpha.Id,
                cloudWithWrite.Id,
                "file_product_roadmap",
                cloudCitation.RemoteRevisionId!,
                Utf8NoBom.GetBytes(cleanRev2Text),
                citationId: cloudCitation.Id,
                approveImmediately: true);
            await win.ApplyCloudWriteBackOutcomeToUiAsync(committedWb);
            Require(committedWb.Status == "committed" &&
                    !committedWb.ConflictDetected &&
                    cloudServer.InspectServerFile("file_product_roadmap").ContentText == cleanRev2Text,
                "Approved non-conflicting cloud write-back did not commit v2 cleanly.");

            // Conflicting remote edit -> 409 Conflict preserves BOTH remote latest (v1) and local proposed (v2) and opens Preview -> Compare!
            const string remoteConcurrentText = "# Product Roadmap Q4\n\n- Concurrent remote edit by teammate (etag-v3).\n";
            const string localConflictingText = "# Product Roadmap Q4\n\n- Local approved edit based on etag-v2.\n";
            var remoteEditedSummary = cloudServer.SimulateExternalRemoteEdit("file_product_roadmap", remoteConcurrentText);
            Require(remoteEditedSummary.RevisionId == "etag-v3", "Simulated remote edit did not advance server ETag to etag-v3.");

            var conflictWb = await win.StageOrExecuteCloudWriteBackInUiAsync(
                projAlpha.Id,
                cloudWithWrite.Id,
                "file_product_roadmap",
                committedWb.Record.ResultingRevisionId!, // stale etag-v2!
                Utf8NoBom.GetBytes(localConflictingText),
                citationId: cloudCitation.Id,
                approveImmediately: true);
            await win.ApplyCloudWriteBackOutcomeToUiAsync(conflictWb);

            var (_, serverPrimaryAfterConflict) = cloudServer.InspectServerFile("file_product_roadmap");
            var allCloudFilesAfterConflict = cloudServer.InspectAllServerFiles();
            Require(conflictWb.Status == "conflict_preserved" &&
                    conflictWb.ConflictDetected &&
                    conflictWb.RemoteVersionPreserved &&
                    conflictWb.LocalVersionPreserved &&
                    conflictWb.ConflictArtifact is not null &&
                    serverPrimaryAfterConflict == remoteConcurrentText &&
                    allCloudFilesAfterConflict.Count >= 3,
                "Conflicting cloud write-back did not preserve untouched remote primary file, remote conflict copy, and 2-revision local ConflictArtifact.");
            Require(win.CurrentDocumentPreviewArtifact?.Id == conflictWb.ConflictArtifact!.Id &&
                    win.CurrentDocumentPreviewDrawer == PreviewActiveDrawer.Compare &&
                    win.DocPreviewComparePanel.IsVisible &&
                    !string.IsNullOrWhiteSpace(win.DocPreviewCompareOutputViewer.Text) &&
                    win.NoticePanel.IsVisible &&
                    win.ActiveNoticeSeverity == NoticeSeverity.Warning,
                "ApplyCloudWriteBackOutcomeToUiAsync on 409 Conflict did not open ConflictArtifact in Preview -> Compare with a calm Warning notice.");
            m7Passed++;

            // 12e. Disconnect revocation & deliberate server/plugin host crash resilience (m7-accept) + deterministic child teardown
            var disconnectedHttp = await win.DisconnectMcpServerInUiAsync(httpConnected.Id, markRevoked: true);
            var disconnectedCloud = await win.DisconnectCloudConnectorInUiAsync(cloudWithWrite.Id, markRevoked: true);
            Require(disconnectedHttp.Status == McpServerStatus.Revoked &&
                    !m7Vault.HasKey(ConnectorSecretCodec.GetMcpAuthKeyId(httpConnected.Id)) &&
                    disconnectedCloud.LifecycleState == CloudConnectorLifecycleState.Revoked &&
                    disconnectedCloud.GrantedScopes.Count == 0 &&
                    !m7Vault.HasKey(ConnectorSecretCodec.GetConnectorOAuthKeyId(cloudWithWrite.Id)),
                "Disconnecting MCP server and cloud connector did not purge vault secrets and mark revoked.");

            bool blockedDisconnectedMcp = false;
            try
            {
                _ = await runtime.ReadMcpResourceAndCiteAsync(projAlpha.Id, httpConnected.Id, "mcp://http-fixture/docs/cloud-architecture");
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "mcp_server_disconnected")
            {
                blockedDisconnectedMcp = true;
            }
            bool blockedDisconnectedCloud = false;
            try
            {
                _ = await runtime.ReadCloudFileAndCiteAsync(projAlpha.Id, cloudWithWrite.Id, "file_product_roadmap");
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "connector_disconnected")
            {
                blockedDisconnectedCloud = true;
            }
            Require(blockedDisconnectedMcp && blockedDisconnectedCloud,
                "Disconnected MCP server or cloud connector allowed subsequent resource reads.");

            // Deliberately crash BOTH the live stdio MCP server AND the isolated plugin host!
            var faultedMcp = await win.CrashMcpServerInUiAsync(stdioConnected.Id, exitCode: 137);
            var faultedPlugin = await win.CrashPluginHostInUiAsync(pluginReg.Id, faultKind: "crash_exit", exitCode: 137);
            Require(faultedMcp.Status == McpServerStatus.Faulted &&
                    faultedPlugin.Registration.Status == PluginStatus.Faulted &&
                    !faultedPlugin.IsHostRunning,
                "Deliberate crashes did not transition stdio MCP server and isolated plugin host to Faulted.");
            Require(win.NoticePanel.IsVisible &&
                    win.ActiveNoticeSeverity == NoticeSeverity.Warning &&
                    win.NoticeDismissButton.IsVisible,
                "Deliberate crash did not surface a closeable non-blocking Warning in NoticePanel.");

            // Dismiss notice and verify 100% UI responsiveness across Composer, Chat/Work mode toggle, thread switching & Preview!
            win.ClearNoticeInUi();
            Require(!win.NoticePanel.IsVisible, "Dismissing crash warning notice did not hide NoticePanel.");

            Dispatcher.UIThread.RunJobs();
            Require(win.Composer.IsEnabled, "Composer was disabled after MCP/plugin crash.");
            win.Composer.Text = "Desktop remains 100% responsive after server and plugin crashes.";
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            Require(win.ActiveSurfaceMode == WorkSurfaceMode.Work &&
                    win.Composer.Text == "Desktop remains 100% responsive after server and plugin crashes.",
                "Switching to Work mode failed or lost draft after crash.");
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            Require(win.ActiveSurfaceMode == WorkSurfaceMode.Chat, "Switching back to Chat mode failed after crash.");

            string prevThreadId = win.CurrentThread!.Id;
            var secondThread = await win.CreateNewThreadInternalAsync();
            Require(secondThread.Id != prevThreadId && win.CurrentThread!.Id == secondThread.Id,
                "Creating/switching threads failed after MCP/plugin crash.");

            await win.OpenCitationInDocumentPreviewAsync(stdioCitation);
            Require(win.InspectorTabs.SelectedIndex == 0 &&
                    (win.DocPreviewTitleLabel.Text ?? "").Contains("Stdio Architecture Brief", StringComparison.Ordinal),
                "Opening cached citation snapshot in Preview failed after server crash.");

            // Start fresh stdio + plugin sessions right before window disposal to prove DisposeStoresForSelfCheckAsync terminates child OS PIDs
            var reconnectedStdio = await runtime.ConnectMcpServerAsync(stdioConnected.Id);
            var restartedPlugin = await runtime.EnablePluginInProjectAsync(projAlpha.Id, pluginReg.Id);
            lingerCheckStdioPid = reconnectedStdio.LastPid;
            lingerCheckPluginPid = restartedPlugin.CurrentHostPid;
            Require(lingerCheckStdioPid is > 0 && lingerCheckPluginPid is > 0,
                "Expected live stdio and plugin PIDs prior to MainWindow disposal check.");
            m7Passed++;
        }
        finally
        {
            await win.DisposeStoresForSelfCheckAsync();
        }

        if (lingerCheckPluginPid is > 0)
        {
            Require(!ConnectorProcessContainment.IsOsProcessAlive(lingerCheckPluginPid.Value),
                $"Isolated Kittex.PluginHost PID {lingerCheckPluginPid} lingered after MainWindow.DisposeStoresForSelfCheckAsync().");
        }
        if (lingerCheckStdioPid is > 0)
        {
            Require(!ConnectorProcessContainment.IsOsProcessAlive(lingerCheckStdioPid.Value),
                $"Stdio MCP server PID {lingerCheckStdioPid} lingered after MainWindow.DisposeStoresForSelfCheckAsync().");
        }

        return m7Passed;
    }

    private static async Task<int> ExecuteM8AutomationUiChecksAsync(string runDir, string? snapshotDir)
    {
        int m8Passed = 0;
        string m8ProfileDir = Path.Combine(runDir, "profile-m8-automation");
        string wsM8Dir = Path.Combine(runDir, "ws-m8-project");
        string extHostDir = Path.Combine(runDir, "host-m8-external");
        Directory.CreateDirectory(m8ProfileDir);
        Directory.CreateDirectory(wsM8Dir);
        Directory.CreateDirectory(extHostDir);

        SampleArtifactCorpus.EnsureCorpusFiles(wsM8Dir, overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(wsM8Dir, "product-notes.md"), "# Product Notes\nBaseline notes.\n", Utf8NoBom);
        string hostNotesFile = Path.Combine(extHostDir, "vendor-reconciliation.txt");
        await File.WriteAllTextAsync(hostNotesFile, "Vendor Batch #402 — $49.00 pending confirmation.\n", Utf8NoBom);
        string hostDeleteCandidate = Path.Combine(extHostDir, "obsolete-staging-export.csv");
        await File.WriteAllTextAsync(hostDeleteCandidate, "id,amount,status\n402,49.00,obsolete\n", Utf8NoBom);

        if (!string.IsNullOrWhiteSpace(snapshotDir))
            Directory.CreateDirectory(snapshotDir);

        var m8Vault = new DpapiIsolatedCredentialStore(m8ProfileDir);
        const string voiceBearer = "sk-m8-voice-loopback-token";
        m8Vault.SaveKey("conn-m8-voice-openai", voiceBearer);

        await using var voiceServer = new LoopbackVoiceTranscriptionServer(
            expectedBearer: voiceBearer,
            cannedTranscript: "Verify checkout total on vendor portal and export summary.");

        var win = new MainWindow(OriginCredentialGuard.CreateOriginBoundHandler(), m8Vault, m8ProfileDir);
        Window? sandboxTargetWindow = null;
        nint sandboxTargetHwnd = 0;
        int? emergencyStopPowerShellPid = null;

        try
        {
            await win.InitializeForSelfCheckAsync(_ => Task.FromResult(true));
            var runtime = win.AutomationRuntimeForSelfCheck
                ?? throw new InvalidOperationException("MainWindow did not initialize M8AutomationRuntime.");

            // 13a. Uncluttered UX invariants: Composer ('Message'), 3-item WorkPolicyPicker, 4-tab InspectorTabs, quiet + menu & mic controls
            Require(AutomationProperties.GetName(win.Composer) == "Message",
                "M8 regression: Composer lost AutomationProperties.Name='Message'.");
            Require(win.InspectorTabs.Items.Count == 4 &&
                    win.InspectorTabs.Items[0] is TabItem { Header: "Preview", Tag: "preview" } &&
                    win.InspectorTabs.Items[1] is TabItem { Header: "Files", Tag: "files" } &&
                    win.InspectorTabs.Items[2] is TabItem { Header: "Changes", Tag: "changes" } &&
                    win.InspectorTabs.Items[3] is TabItem { Header: "Activity", Tag: "activity" },
                "M8 regression: InspectorTabs must retain exact 4 contextual views (Preview, Files, Changes, Activity).");
            Require(!win.ActiveControlBanner.IsVisible &&
                    !win.ElevatedAccessBanner.IsVisible &&
                    !win.VoiceInlineDisclosureCard.IsVisible,
                "M8 banners/disclosure card must be hidden at rest for zero composer clutter.");
            Require(AutomationProperties.GetName(win.ComposerMicButton) == "Voice dictation" &&
                    AutomationProperties.GetName(win.ComposerMicOptionsButton) == "Voice input options" &&
                    AutomationProperties.GetName(win.PlusBrowserSessionButton) == "Open agentic browser session" &&
                    AutomationProperties.GetName(win.PlusHostAccessButton) == "Manage host folder and desktop permissions",
                "M8 composer voice dictation or + menu buttons are missing expected AutomationProperties.Name values.");

            var projM8 = await win.CreateAndActivateProjectAsync(
                "Vendor Portal & Ops",
                wsM8Dir,
                "Verify browser checkout flows, UIA order tools, and host PowerShell reports.");
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            Require(win.WorkPolicyPicker.IsVisible && win.WorkPolicyPicker.Items.Count == 3,
                $"M8 regression: WorkPolicyPicker.Items.Count must remain 3, got {win.WorkPolicyPicker.Items.Count}.");
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            m8Passed++;

            // 13b. Voice input: pre-capture disclosure gate, local & loopback-provider transcription, editable Composer.Text (never auto-sent), and fault recovery
            // Seed a clean initial conversation turn so UI is realistic and non-empty
            string voiceSeedThreadId = win.CurrentThread!.Id;
            var seedDemoConn = new ChatConnection("local-demo", "Local demo", "Scripted");
            await win.RunInStoresForSelfCheckAsync((chat, _) =>
            {
                var seeded = chat.BeginReply(voiceSeedThreadId, "Plan today's vendor audit.", seedDemoConn);
                chat.UpdateReply(seeded.Id, "Ready to inspect vendor checkout and staging rows.", "complete", null);
                return true;
            });
            var reloadedVoiceThread = await win.RunInStoresForSelfCheckAsync((chat, _) =>
                chat.ListThreads().First(t => t.Id == voiceSeedThreadId));
            await win.LoadThreadAsync(reloadedVoiceThread);
            Dispatcher.UIThread.RunJobs();
            int turnCountBeforeVoice = win.ChatStreamItemCount;
            Require(turnCountBeforeVoice >= 2 && win.GetRealizedChatContainerCount() >= 2, "Expected initial user + assistant cards before voice check.");

            // Unacknowledged local dictation opens VoiceInlineDisclosureCard without altering draft or sending
            win.Composer.Text = "";
            var unackedRes = await win.RunVoiceDictationInUiAsync(
                modeOverride: VoiceTranscriptionMode.Local,
                acknowledgeDisclosure: false,
                simulatedTranscript: "Should not insert before disclosure acknowledgement");
            Require(unackedRes is null &&
                    win.VoiceInlineDisclosureCard.IsVisible &&
                    (win.Composer.Text ?? "").Length == 0 &&
                    win.ChatStreamItemCount == turnCountBeforeVoice,
                "Unacknowledged local dictation did not block with visible VoiceInlineDisclosureCard.");

            // Dismiss transient warning banner before capturing clean voice-disclosure snapshot so card stands out cleanly
            win.ClearNoticeInUi();
            win.Composer.Text = "Audit Q4 vendor invoices — ";
            win.Composer.CaretIndex = win.Composer.Text.Length;
            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                ExportMainWindowSnapshotPng(win, snapshotDir, "01_composer_voice_disclosure.png");
            }

            // Acknowledge local disclosure & dictate into editable Composer.Text (verify NOT auto-sent!)
            var localVoiceRes = await win.RunVoiceDictationInUiAsync(
                modeOverride: VoiceTranscriptionMode.Local,
                acknowledgeDisclosure: true,
                simulatedTranscript: "open the checkout dashboard and pause before submitting.");
            Require(localVoiceRes is not null &&
                    !win.VoiceInlineDisclosureCard.IsVisible &&
                    (win.Composer.Text ?? "").Contains("open the checkout dashboard and pause before submitting.", StringComparison.Ordinal) &&
                    win.ChatStreamItemCount == turnCountBeforeVoice,
                "Acknowledged local voice dictation did not insert editable text into Composer without auto-sending.");

            // User edits dictated transcript freely
            win.Composer.Text = (win.Composer.Text ?? "").Replace("checkout dashboard", "vendor checkout portal", StringComparison.Ordinal);
            Require((win.Composer.Text ?? "").Contains("vendor checkout portal", StringComparison.Ordinal),
                "Edited voice transcript in Composer did not persist.");

            // Configure loopback provider connection & test provider audio transcription over HTTP multipart
            var voiceProviderConn = await win.RunInStoresForSelfCheckAsync((chat, _) =>
                chat.SaveConnection(new ChatConnection(
                    "conn-m8-voice-openai",
                    "Local Whisper Endpoint",
                    "gpt-4o-mini-transcribe",
                    "compatible",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.LocalEndpoint,
                    EndpointOrigin: voiceServer.Origin,
                    EndpointBaseUrl: voiceServer.BaseUrlV1,
                    Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: false, Attachments: false, Tools: true, Citations: false, Audio: true))));
            await win.LoadConnectionsAsync();
            _ = await win.SelectComposerModelChoiceInUiAsync(voiceProviderConn, "gpt-4o-mini-transcribe");

            byte[] sampleWav = CreateSyntheticToneWavBytes(durationMs: 240);
            var unackedProv = await win.RunVoiceDictationInUiAsync(
                modeOverride: VoiceTranscriptionMode.Provider,
                acknowledgeDisclosure: false,
                preRecordedWavBytes: sampleWav);
            Require(unackedProv is null &&
                    win.VoiceInlineDisclosureCard.IsVisible &&
                    (win.VoiceInlineDisclosureLabel.Text ?? "").Contains("Local Whisper Endpoint", StringComparison.Ordinal),
                "Provider voice mode did not require separate provider-specific privacy disclosure.");

            win.Composer.Text = "";
            var provVoiceRes = await win.RunVoiceDictationInUiAsync(
                modeOverride: VoiceTranscriptionMode.Provider,
                acknowledgeDisclosure: true,
                preRecordedWavBytes: sampleWav);
            Require(provVoiceRes is not null &&
                    voiceServer.RequestCount >= 1 &&
                    (win.Composer.Text ?? "") == "Verify checkout total on vendor portal and export summary." &&
                    win.ChatStreamItemCount == turnCountBeforeVoice,
                "Provider voice dictation did not transcribe WAV over loopback endpoint into Composer without auto-sending.");

            // Switch back to local Demo connection for deterministic offline runs
            var demoConn = new ChatConnection("local-demo", "Local demo", "Scripted");
            _ = await win.SelectComposerModelChoiceInUiAsync(demoConn, demoConn.Model);

            // Fault recovery: permission_denied, device_lost, timeout preserve unsent draft and show dismissible Warning notice
            const string preservedUnsentDraft = "Critical unsent draft that must survive microphone faults.";
            win.Composer.Text = preservedUnsentDraft;
            foreach (string faultKind in new[] { "permission_denied", "device_lost", "timeout" })
            {
                win.ClearNoticeInUi();
                var faultRes = await win.RunVoiceDictationInUiAsync(
                    modeOverride: VoiceTranscriptionMode.Local,
                    acknowledgeDisclosure: true,
                    simulatedFault: faultKind);
                Require(faultRes is null &&
                        win.NoticePanel.IsVisible &&
                        win.ActiveNoticeSeverity == NoticeSeverity.Warning &&
                        win.Composer.Text == preservedUnsentDraft &&
                        win.Composer.IsEnabled,
                    $"Simulated voice fault '{faultKind}' did not preserve unsent Composer draft with a dismissible Warning notice.");
                win.ClearNoticeInUi();
                Require(!win.NoticePanel.IsVisible, $"Dismissing voice fault '{faultKind}' notice did not hide NoticePanel.");
            }
            m8Passed++;

            // 13c. Browser CDP session, Preview mutual exclusion, tabs/history, Take over/Continue, /login handoff & /checkout consequential submission
            await win.OpenWorkspaceFileInDocumentPreviewAsync(wsM8Dir, "product-notes.md");
            Require(win.DocPreviewHostGrid.IsVisible &&
                    !win.RawFilePreviewHostGrid.IsVisible &&
                    !win.AutomationPreviewHostGrid.IsVisible,
                "Opening Markdown document before browser launch did not exclusively show DocPreviewHostGrid.");

            var browserSess = await win.LaunchOrAttachBrowserSessionInUiAsync(
                profileName: "vendor-audit",
                initialUrl: "/workspace-dashboard",
                useLoopbackFixture: true,
                openInPreview: true);

            Require(win.InspectorTabs.SelectedIndex == 0 &&
                    win.AutomationPreviewHostGrid.IsVisible &&
                    !win.DocPreviewHostGrid.IsVisible &&
                    !win.RawFilePreviewHostGrid.IsVisible &&
                    win.PreviewSwitchToDocButton.IsVisible &&
                    win.ActiveControlBanner.IsVisible &&
                    (win.AutomationPreviewModeBadgeLabel.Text ?? "") == "Browser · CDP",
                "Launching browser session did not switch Preview exclusively to AutomationPreviewHostGrid with ActiveControlBanner.");

            // Switch Preview between Document view and Live automation view cleanly without stacking
            win.ShowDocumentPreviewSurfaceOnUi();
            Require(win.DocPreviewHostGrid.IsVisible &&
                    !win.AutomationPreviewHostGrid.IsVisible &&
                    win.DocPreviewSwitchToAutomationButton.IsVisible,
                "ShowDocumentPreviewSurfaceOnUi did not hide AutomationPreviewHostGrid and expose DocPreviewSwitchToAutomationButton.");
            win.ShowAutomationPreviewSurfaceOnUi();
            Require(win.AutomationPreviewHostGrid.IsVisible && !win.DocPreviewHostGrid.IsVisible,
                "ShowAutomationPreviewSurfaceOnUi did not restore AutomationPreviewHostGrid exclusively.");

            // Multi-tab creation, tab switching & back/forward navigation history
            var checkoutTab = await runtime.BrowserSessions.OpenTabAsync(browserSess.Id, "/checkout");
            await win.OpenBrowserSessionInPreviewAsync(browserSess.Id);
            Require(win.BrowserTabPicker.Items.Count == 2,
                $"Expected 2 tabs in BrowserTabPicker after OpenTabAsync, got {win.BrowserTabPicker.Items.Count}.");

            _ = await runtime.BrowserSessions.SelectTabAsync(browserSess.Id, browserSess.ActiveTabId!);
            _ = await runtime.BrowserSessions.NavigateAsync(browserSess.Id, "/captcha");
            var backInsp = await runtime.BrowserSessions.NavigateHistoryAsync(browserSess.Id, "back");
            Require(backInsp.Url.EndsWith("/workspace-dashboard", StringComparison.OrdinalIgnoreCase),
                $"Expected back navigation to return to /workspace-dashboard, got '{backInsp.Url}'.");
            var fwdInsp = await runtime.BrowserSessions.NavigateHistoryAsync(browserSess.Id, "forward");
            Require(fwdInsp.Url.EndsWith("/captcha", StringComparison.OrdinalIgnoreCase),
                $"Expected forward navigation to return to /captcha, got '{fwdInsp.Url}'.");
            _ = await runtime.BrowserSessions.NavigateAsync(browserSess.Id, "/workspace-dashboard");
            await win.OpenBrowserSessionInPreviewAsync(browserSess.Id);

            // Manual Take over blocks agent browser tools with browser_takeover_active; Resume agent resumes cleanly
            Require(MainWindow.FormatBrowserTakeoverActionLabel(browserSess with { BrowserExecutable = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", Status = BrowserSessionStatus.Connected }) == "Take over in Edge ↗" &&
                    MainWindow.FormatBrowserTakeoverActionLabel(browserSess with { BrowserExecutable = "", Status = BrowserSessionStatus.Connected }) == "Take over in Browser ↗",
                "FormatBrowserTakeoverActionLabel did not distinguish 'Take over in Edge ↗' and 'Take over in Browser ↗'.");
            string expectedInitialTakeOverLabel = MainWindow.FormatBrowserTakeoverActionLabel(browserSess with { Status = BrowserSessionStatus.Connected });
            Require(Equals(win.TakeOverAutomationButton.Content, expectedInitialTakeOverLabel) &&
                    Equals(win.PreviewTakeOverButton.Content, expectedInitialTakeOverLabel) &&
                    Equals(win.AutomationFocusWindowButton.Content, "Focus window ↗") &&
                    Equals(win.ActiveControlFocusWindowButton.Content, "Focus window ↗") &&
                    win.AutomationMirrorStatusBanner.IsVisible &&
                    AutomationProperties.GetLiveSetting(win.AutomationMirrorStatusLabel) == AutomationLiveSetting.Polite,
                "Connected browser Preview did not show explicit Take over label, Focus window ↗ buttons, and polite AutomationMirrorStatusBanner.");

            var takeoverState = await win.ToggleBrowserTakeoverInUiAsync(browserSess.Id, "Reviewing vendor filter manually");
            Require(takeoverState is { Status: BrowserSessionStatus.TakeoverActive } &&
                    Equals(win.TakeOverAutomationButton.Content, "Resume agent") &&
                    Equals(win.PreviewTakeOverButton.Content, "Resume agent") &&
                    win.AutomationFocusWindowButton.IsVisible &&
                    win.ActiveControlFocusWindowButton.IsVisible &&
                    win.AutomationMirrorStatusBanner.IsVisible &&
                    (win.AutomationMirrorStatusLabel.Text ?? "").Contains("Manual takeover active", StringComparison.Ordinal),
                "Activating manual browser takeover did not switch buttons to 'Resume agent', show 'Focus window ↗', and update AutomationMirrorStatusBanner.");

            using (var clickArgsDoc = JsonDocument.Parse($"{{\"sessionId\":\"{browserSess.Id}\",\"selector\":\"#apply-filter-btn\"}}"))
            {
                var blockedDuringTakeover = await runtime.BrowserTools.ExecuteToolAsync(
                    M8ToolCatalog.BrowserClick,
                    clickArgsDoc.RootElement,
                    projM8.Id,
                    taskId: null,
                    win.CurrentThread?.Id,
                    WorkExecutionPolicy.AutoWithinProjectScope);
                Require(blockedDuringTakeover.IsError &&
                        blockedDuringTakeover.OutputJson.Contains("browser_takeover_active", StringComparison.Ordinal),
                    $"Agent browser_click was not blocked with browser_takeover_active during manual takeover: {blockedDuringTakeover.OutputJson}");
            }

            win.SetAutomationInspectionDrawerVisibleInUi(visible: true, subTab: "elements");
            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                _ = await win.SetInspectorDockWidthInUiAsync(580, isOpen: true, activeTab: "preview");
                win.Composer.Text = "Filter Q4 vendor items and pause before submitting checkout.";
                win.ClearNoticeInUi();
                win.SetAutomationSnapshotBytesForSelfCheck(RenderBrowserInspectionPreviewPng(
                    win.LastBrowserInspectionForSelfCheck,
                    "Vendor Operations Portal — Workspace Dashboard",
                    browserSess.ActiveUrl));
                ExportMainWindowSnapshotPng(win, snapshotDir, "02_browser_preview_takeover.png");
            }
            win.SetAutomationInspectionDrawerVisibleInUi(visible: false);

            var resumedState = await win.ToggleBrowserTakeoverInUiAsync(browserSess.Id);
            Require(resumedState is { Status: BrowserSessionStatus.Connected } &&
                    Equals(win.TakeOverAutomationButton.Content, expectedInitialTakeOverLabel) &&
                    Equals(win.PreviewTakeOverButton.Content, expectedInitialTakeOverLabel) &&
                    (win.AutomationMirrorStatusLabel.Text ?? "").Contains("Live snapshot mirror", StringComparison.Ordinal),
                $"Selecting Resume agent did not return browser session to Connected status with '{expectedInitialTakeOverLabel}'.");

            // Verify mirror timer stops immediately when switching away from Preview or closing inspector (0% idle CPU)
            await win.OpenWorkDockTabAsync("files");
            Require(!win.IsAutomationMirrorTimerRunning,
                "Automation mirror timer continued running after switching InspectorTabs away from Preview.");
            _ = await win.SetInspectorDockWidthInUiAsync(580, isOpen: false);
            Require(!win.IsAutomationMirrorTimerRunning,
                "Automation mirror timer continued running after closing WorkspaceInspectorPane.");
            await win.OpenBrowserSessionInPreviewAsync(browserSess.Id);

            // Sensitive /login password field pauses for user handoff with zero password characters typed
            _ = await runtime.BrowserSessions.NavigateAsync(browserSess.Id, "/login");
            using (var loginTypeDoc = JsonDocument.Parse($"{{\"sessionId\":\"{browserSess.Id}\",\"selector\":\"#password\",\"text\":\"SuperSecret123!\"}}"))
            {
                var loginPause = await runtime.BrowserTools.ExecuteToolAsync(
                    M8ToolCatalog.BrowserType,
                    loginTypeDoc.RootElement,
                    projM8.Id,
                    taskId: null,
                    win.CurrentThread?.Id,
                    WorkExecutionPolicy.AskBeforeEditsAndCommands);
                Require(loginPause.PausedForApproval &&
                        loginPause.OutputJson.Contains("sensitive_handoff_required", StringComparison.Ordinal) &&
                        !loginPause.OutputJson.Contains("SuperSecret123!", StringComparison.Ordinal),
                    $"Typing into password input did not trigger sensitive_handoff_required without leaking secret: {loginPause.OutputJson}");
            }
            _ = await runtime.BrowserSessions.ResumeAsync(browserSess.Id);

            // Consequential /checkout submission pauses with destination + payload preview; test Deny then Approve & submit
            _ = await runtime.BrowserSessions.SelectTabAsync(browserSess.Id, checkoutTab.TabId);
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            var m8Task = await win.CreateWorkTaskInUiAsync("Vendor Checkout & Host Verification", bindToCurrentThread: true);

            using (var fillDoc = JsonDocument.Parse($"{{\"sessionId\":\"{browserSess.Id}\",\"fields\":{{\"item\":\"Kittex Team Seat\",\"amount\":\"$49.00\"}},\"submit\":false}}"))
            {
                var fillRes = await runtime.BrowserTools.ExecuteToolAsync(
                    M8ToolCatalog.BrowserFillForm,
                    fillDoc.RootElement,
                    projM8.Id,
                    m8Task.Id,
                    win.CurrentThread?.Id,
                    WorkExecutionPolicy.AskBeforeEditsAndCommands);
                Require(!fillRes.IsError && !fillRes.PausedForApproval, $"Filling non-secret checkout fields failed: {fillRes.OutputJson}");
            }

            WorkApprovalRecord? submitApproval1;
            using (var submitDoc = JsonDocument.Parse($"{{\"sessionId\":\"{browserSess.Id}\",\"selector\":\"#place-order-btn\"}}"))
            {
                var subPause1 = await runtime.BrowserTools.ExecuteToolAsync(
                    M8ToolCatalog.BrowserClick,
                    submitDoc.RootElement,
                    projM8.Id,
                    m8Task.Id,
                    win.CurrentThread?.Id,
                    WorkExecutionPolicy.AskBeforeEditsAndCommands);
                submitApproval1 = subPause1.PendingApproval;
                Require(subPause1.PausedForApproval &&
                        submitApproval1 is not null &&
                        subPause1.OutputJson.Contains("consequential_submission_approval_required", StringComparison.Ordinal) &&
                        subPause1.OutputJson.Contains("/checkout/submit", StringComparison.Ordinal),
                    $"Clicking checkout submit button did not pause with consequential_submission_approval_required: {subPause1.OutputJson}");
            }

            await win.RefreshWorkSurfaceAsync(preferTaskId: m8Task.Id);
            string workStreamTextWithSubmit = CollectAllVisibleText(win.WorkStreamItemsPanel) + "\n" + CollectAllVisibleText(win.WorkAttentionQueuePanel);
            Require(!win.WorkApprovalsPanel.IsVisible &&
                    workStreamTextWithSubmit.Contains("POST", StringComparison.OrdinalIgnoreCase) &&
                    workStreamTextWithSubmit.Contains("/checkout/submit", StringComparison.OrdinalIgnoreCase) &&
                    workStreamTextWithSubmit.Contains("49.00", StringComparison.OrdinalIgnoreCase),
                $"Consequential submission approval card did not disclose POST method, destination URL, and payload fields inline in WorkStreamItemsPanel: {workStreamTextWithSubmit}");

            // Deny first submission -> zero POST sent
            await win.ResolveWorkPolicyApprovalInUiAsync(submitApproval1!.Id, "deny", autoResume: false);
            var afterDenySess = await win.RunInStoresForSelfCheckAsync((_, ws) => ws.RequireBrowserSession(browserSess.Id));
            Require(!afterDenySess.ActiveUrl.Contains("/checkout/confirmed", StringComparison.OrdinalIgnoreCase),
                "Denying consequential browser submission still navigated to confirmation URL.");

            // Re-trigger consequential submission so we can also verify Approve & submit (and capture Activity snapshot 03)
            WorkApprovalRecord? submitApproval2;
            using (var submitDoc2 = JsonDocument.Parse($"{{\"sessionId\":\"{browserSess.Id}\",\"selector\":\"#place-order-btn\"}}"))
            {
                var subPause2 = await runtime.BrowserTools.ExecuteToolAsync(
                    M8ToolCatalog.BrowserClick,
                    submitDoc2.RootElement,
                    projM8.Id,
                    m8Task.Id,
                    win.CurrentThread?.Id,
                    WorkExecutionPolicy.AskBeforeEditsAndCommands);
                submitApproval2 = subPause2.PendingApproval;
                Require(subPause2.PausedForApproval && submitApproval2 is not null, "Second consequential submission did not pause for approval.");
            }
            m8Passed++;

            // 13d. Destructive host file confirmation + live PowerShell streaming in Activity -> Terminal (plus Snapshot 03)
            // Seed unconfirmed directory Delete grant first so delete triggers mandatory host_destructive confirmation gate ("Confirm delete")
            await win.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_del_scope_{Guid.NewGuid():N}",
                    ProjectId: projM8.Id,
                    ThreadId: null,
                    TaskId: m8Task.Id,
                    ScopeKind: HostGrantScopeKind.Directory,
                    Capability: HostCapability.Delete,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: extHostDir,
                    OperationId: null,
                    DestructiveConfirmed: false,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Directory scope grant without pre-confirmed destructive flag",
                    CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));

            var destructivePause = await runtime.HostFiles.ExecuteAsync(
                action: "delete",
                path: hostDeleteCandidate,
                projectId: projM8.Id,
                taskId: m8Task.Id,
                threadId: win.CurrentThread?.Id,
                policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                destructiveConfirmed: false,
                pauseOnMissingGrant: true);
            Require(destructivePause.PausedForApproval &&
                    destructivePause.PausedForDestructiveConfirm &&
                    destructivePause.PendingApproval is not null &&
                    destructivePause.PendingApproval.RequestIdKey.StartsWith("host_destructive:", StringComparison.Ordinal) &&
                    File.Exists(hostDeleteCandidate),
                "Unconfirmed host file delete did not pause with host_destructive confirmation before deleting target file.");

            // Grant PowerShell on extHostDir and run a real PowerShell command streaming stdout into Activity -> Terminal
            await win.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_ps_{Guid.NewGuid():N}",
                    ProjectId: projM8.Id,
                    ThreadId: null,
                    TaskId: m8Task.Id,
                    ScopeKind: HostGrantScopeKind.Directory,
                    Capability: HostCapability.PowerShell,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: extHostDir,
                    OperationId: null,
                    DestructiveConfirmed: false,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Self-check PowerShell directory grant",
                    CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));

            var psRunOutcome = await runtime.PowerShellRunner.RunOrPauseAsync(new HostPowerShellRequest(
                Command: "Write-Output 'M8-POWERSHELL-STREAM-OK: reconciled 2 vendor rows ($49.00)'; Write-Output 'Host directory: verified'",
                WorkingDirectory: extHostDir,
                ExpectedEffects: "Summarize vendor reconciliation rows in staging folder",
                ProjectId: projM8.Id,
                TaskId: m8Task.Id,
                ThreadId: win.CurrentThread?.Id,
                Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                PauseOnMissingGrant: false));
            Require(psRunOutcome.Ok &&
                    psRunOutcome.MirroredCommandRun is not null &&
                    psRunOutcome.Journal.Stdout.Contains("M8-POWERSHELL-STREAM-OK", StringComparison.Ordinal),
                $"PowerShell run did not complete with expected stdout: {psRunOutcome.Summary}");

            await win.OpenWorkDockTabAsync("terminal");
            await win.RefreshWorkSurfaceAsync(preferTaskId: m8Task.Id, preferCommandRunId: psRunOutcome.MirroredCommandRun!.CommandRunId);
            Dispatcher.UIThread.RunJobs();
            Require(win.InspectorTabs.SelectedIndex == 3 &&
                    (win.WorkCommandOutputViewer.Text ?? "").Contains("M8-POWERSHELL-STREAM-OK", StringComparison.Ordinal),
                $"Activity -> Terminal did not display live PowerShell stdout: '{win.WorkCommandOutputViewer.Text}'");

            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                _ = await win.SetInspectorDockWidthInUiAsync(600, isOpen: true, activeTab: "activity");
                await win.RefreshWorkSurfaceAsync(preferTaskId: m8Task.Id, preferCommandRunId: psRunOutcome.MirroredCommandRun!.CommandRunId);
                win.ClearNoticeInUi();
                ExportMainWindowSnapshotPng(win, snapshotDir, "03_activity_approvals_submission_powershell.png");
            }

            // Approve consequential submission #2 & confirm destructive host delete via UI approval resolution
            await win.ResolveWorkPolicyApprovalInUiAsync(submitApproval2!.Id, "allow_once", autoResume: true);
            var afterApproveSub = await win.RunInStoresForSelfCheckAsync((_, ws) => ws.RequireBrowserSession(browserSess.Id));
            Require(afterApproveSub.Status == BrowserSessionStatus.Connected,
                $"Approving consequential submission did not complete and return session to Connected (got {afterApproveSub.Status}).");

            // Grant Delete capability on extHostDir & confirm destructive delete approval
            await win.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_del_{Guid.NewGuid():N}",
                    ProjectId: projM8.Id,
                    ThreadId: null,
                    TaskId: m8Task.Id,
                    ScopeKind: HostGrantScopeKind.Directory,
                    Capability: HostCapability.Delete,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: extHostDir,
                    OperationId: null,
                    DestructiveConfirmed: true,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Confirmed delete in self-check",
                    CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            await win.ResolveWorkPolicyApprovalInUiAsync(destructivePause.PendingApproval!.Id, "confirm_destructive", autoResume: true);
            Require(!File.Exists(hostDeleteCandidate),
                "Confirming destructive host delete approval did not delete obsolete-staging-export.csv.");
            m8Passed++;

            // 13e. Computer Use / Windows UIA sandbox window, ActiveControlOverlayWindow click-through invariants, blocked_self_control, ElevatedAccessBanner, rootless Work prompt & keyboard emergency stop
            bool applyFilterClicked = false;
            var applyFilterBtn = new Button
            {
                Content = "Apply Vendor Filter",
                Padding = new Avalonia.Thickness(12, 6)
            };
            AutomationProperties.SetName(applyFilterBtn, "Apply Vendor Filter");
            AutomationProperties.SetAutomationId(applyFilterBtn, "ApplyFilterBtn");
            applyFilterBtn.Click += (_, _) => applyFilterClicked = true;

            var customerNotesBox = new TextBox
            {
                Text = "Initial batch note",
                Width = 280
            };
            AutomationProperties.SetName(customerNotesBox, "Customer Notes");
            AutomationProperties.SetAutomationId(customerNotesBox, "CustomerNotesBox");

            var priorityCheck = new CheckBox
            {
                Content = "Expedite vendor payout",
                IsChecked = false
            };
            AutomationProperties.SetName(priorityCheck, "Expedite vendor payout");
            AutomationProperties.SetAutomationId(priorityCheck, "PriorityCheck");

            sandboxTargetWindow = new Window
            {
                Title = "Kittex Sandbox Target — Order Entry",
                Width = 420,
                Height = 260,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = new Avalonia.PixelPoint(120, 120),
                Background = Avalonia.Media.Brush.Parse("#FFFCF8"),
                Content = new Border
                {
                    Padding = new Avalonia.Thickness(18),
                    Child = new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "Order Entry & Reconciliation Utility",
                                FontSize = 15,
                                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                                Foreground = Avalonia.Media.Brush.Parse("#413238")
                            },
                            customerNotesBox,
                            priorityCheck,
                            applyFilterBtn
                        }
                    }
                }
            };
            sandboxTargetWindow.Show();
            Dispatcher.UIThread.RunJobs();
            sandboxTargetHwnd = sandboxTargetWindow.TryGetPlatformHandle()?.Handle ?? 0;
            Require(sandboxTargetHwnd != 0, "Failed to obtain Win32 HWND for sandbox UIA target window.");

            // Before registering in RegisterAllowedSelfTestWindow, targeting same-process window MUST throw blocked_self_control!
            WorkspaceValidationException? selfControlBlockedEx = null;
            try
            {
                _ = await runtime.ComputerUse.ExecuteUiaActionAsync(
                    hwnd: (long)sandboxTargetHwnd,
                    action: "invoke",
                    automationId: "ApplyFilterBtn",
                    projectId: projM8.Id,
                    pauseOnMissingGrant: false);
            }
            catch (WorkspaceValidationException ex)
            {
                selfControlBlockedEx = ex;
            }
            Require(selfControlBlockedEx is { ErrorCode: "blocked_self_control" },
                $"Unregistered same-process window did not reject UIA action with blocked_self_control (got '{selfControlBlockedEx?.ErrorCode}').");

            // Register dedicated sandbox test window (NEVER MainWindow!) and verify per-app permission prompt + UIA inspect/invoke/set_value + screen capture
            runtime.ComputerUse.RegisterAllowedSelfTestWindow(sandboxTargetHwnd);

            var uiaPaused = await runtime.ComputerUse.InspectWindowAsync(
                hwnd: (long)sandboxTargetHwnd,
                maxDepth: 5,
                maxNodes: 80,
                projectId: projM8.Id,
                taskId: m8Task.Id,
                threadId: win.CurrentThread?.Id,
                policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                pauseOnMissingGrant: true);
            Require(uiaPaused.PausedForApproval &&
                    uiaPaused.PendingApproval is not null &&
                    uiaPaused.PendingApproval.RequestIdKey.StartsWith("computer_use:", StringComparison.Ordinal),
                "Inspecting ungranted desktop window did not pause with per-application computer_use approval.");

            await win.RefreshWorkSurfaceAsync(preferTaskId: m8Task.Id);
            string cuCardText = CollectAllVisibleText(win.WorkStreamItemsPanel);
            Require(!win.WorkApprovalsPanel.IsVisible &&
                    cuCardText.Contains("Allow once", StringComparison.Ordinal) &&
                    cuCardText.Contains("Allow for this task", StringComparison.Ordinal) &&
                    cuCardText.Contains("Allow app", StringComparison.Ordinal),
                $"Computer Use inline permission card did not render Allow once / Allow for this task / Allow app actions: {cuCardText}");

            // Grant window access via UI approval resolution -> inspect & act on real Win32 UIA controls (off-UI-thread so MTA worker pumps STA window cleanly!)
            await win.ResolveWorkPolicyApprovalInUiAsync(uiaPaused.PendingApproval!.Id, "allow_window", autoResume: true);

            var uiaInspectOk = await Task.Run(() => runtime.ComputerUse.InspectWindowAsync(
                hwnd: (long)sandboxTargetHwnd,
                maxDepth: 6,
                maxNodes: 100,
                projectId: projM8.Id,
                taskId: m8Task.Id,
                threadId: win.CurrentThread?.Id,
                pauseOnMissingGrant: false));
            Require(uiaInspectOk.Ok && uiaInspectOk.RootControl is not null,
                $"Windows UIA inspection failed on granted sandbox window: {uiaInspectOk.Summary}");

            var uiaInvokeOk = await Task.Run(() => runtime.ComputerUse.ExecuteUiaActionAsync(
                hwnd: (long)sandboxTargetHwnd,
                action: "invoke",
                automationId: "ApplyFilterBtn",
                controlName: "Apply Vendor Filter",
                projectId: projM8.Id,
                taskId: m8Task.Id,
                threadId: win.CurrentThread?.Id,
                pauseOnMissingGrant: false));
            Dispatcher.UIThread.RunJobs();
            Require(uiaInvokeOk.Ok && applyFilterClicked,
                $"Windows UIA InvokePattern did not click ApplyFilterBtn on sandbox window: {uiaInvokeOk.Summary}");

            var winCap = await Task.Run(() => runtime.ComputerUse.CaptureScreenAsync(
                scope: "window",
                hwnd: (long)sandboxTargetHwnd,
                highlightPoint: (110, 140),
                projectId: projM8.Id,
                taskId: m8Task.Id,
                threadId: win.CurrentThread?.Id));
            Require(winCap.Ok &&
                    winCap.Capture is { PngBytes.Length: > 64 } &&
                    PngCodec.TryReadPngDimensions(winCap.Capture.PngBytes, out int capW, out int capH) &&
                    capW > 0 && capH > 0,
                "Window screen capture did not return a valid PNG with positive dimensions.");

            await win.OpenComputerUseSnapshotInPreviewAsync(winCap.Capture!, uiaInspectOk.Window, uiaInspectOk.RootControl);
            Require(win.AutomationPreviewHostGrid.IsVisible &&
                    (win.AutomationPreviewModeBadgeLabel.Text ?? "") == "Computer Use · UIA" &&
                    win.AutomationPreviewSnapshotImage.Source is Avalonia.Media.Imaging.Bitmap,
                "OpenComputerUseSnapshotInPreviewAsync did not display captured window PNG in Computer Use · UIA Preview mode.");

            // Verify ActiveControlOverlayWindow non-activating click-through invariants
            var overlay = win.ActiveControlOverlayForSelfCheck
                ?? throw new InvalidOperationException("MainWindow did not create ActiveControlOverlayWindow.");
            Require(overlay.ShowActivated == false && overlay.IsHitTestVisible == false,
                "ActiveControlOverlayWindow must have ShowActivated=false and IsHitTestVisible=false.");
            overlay.ShowForBounds(120, 120, 420, 260, "Kittex Sandbox Target — Order Entry");
            Dispatcher.UIThread.RunJobs();
            Require(overlay.IsVisible &&
                    (!OperatingSystem.IsWindows() || overlay.HasAppliedWin32ClickThroughStyles) &&
                    win.ActiveControlBanner.IsVisible,
                "ActiveControlOverlayWindow.ShowForBounds did not show non-activating click-through indicator and ActiveControlBanner.");

            // Verify ElevatedFullAccess warning confirmation gate + ElevatedAccessBanner + Snapshot 04
            WorkspaceValidationException? missingWarnEx = null;
            try
            {
                _ = await win.SetHostAccessModeInUiAsync(HostAccessMode.ElevatedFullAccess, acknowledgeWarning: false);
            }
            catch (WorkspaceValidationException ex)
            {
                missingWarnEx = ex;
            }
            Require(missingWarnEx is { ErrorCode: "elevated_warning_required" },
                "Enabling ElevatedFullAccess without warning acknowledgement did not throw elevated_warning_required.");

            _ = await win.SetHostAccessModeInUiAsync(HostAccessMode.ElevatedFullAccess, acknowledgeWarning: true);
            Require(win.ElevatedAccessBanner.IsVisible &&
                    AutomationProperties.GetName(win.ElevatedAccessBanner) == "Elevated host access warning",
                "Enabling ElevatedFullAccess did not display ElevatedAccessBanner.");

            win.SetAutomationInspectionDrawerVisibleInUi(visible: true, subTab: "elements");
            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                _ = await win.SetInspectorDockWidthInUiAsync(580, isOpen: true, activeTab: "preview");
                win.ClearNoticeInUi();
                ExportMainWindowSnapshotPng(win, snapshotDir, "04_computer_use_elevated_warning.png");
            }
            win.SetAutomationInspectionDrawerVisibleInUi(visible: false);
            overlay.Hide();
            Dispatcher.UIThread.RunJobs();
            Require(!overlay.IsVisible, "ActiveControlOverlayWindow.Hide() did not hide overlay.");

            _ = await win.SetHostAccessModeInUiAsync(HostAccessMode.ScopedGrants, acknowledgeWarning: false);
            Require(!win.ElevatedAccessBanner.IsVisible,
                "Returning to scoped grants did not hide ElevatedAccessBanner.");

            // Verify rootless project Work prompt runs cleanly without failing on RootPath == null
            var rootlessProj = await win.CreateAndActivateProjectAsync("Rootless Host Session", rootPath: null, "Folderless automation project.");
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await win.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AutoWithinProjectScope);
            await win.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_rootless_{Guid.NewGuid():N}",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: HostGrantScopeKind.Directory,
                    Capability: HostCapability.Read,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: extHostDir,
                    OperationId: null,
                    DestructiveConfirmed: false,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Rootless read grant",
                    CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            win.Composer.Text = $"Read host file \"{hostNotesFile}\" and summarize its status.";
            await win.StartReplyAsync(regenerate: false);
            await win.WaitForStreamForSelfCheckAsync();
            Require(win.SelectedWorkTask is not null &&
                    win.SelectedWorkTask.ProjectId == rootlessProj.Id &&
                    win.SelectedWorkTask.Status != WorkTaskStatus.Failed,
                $"Rootless project Work prompt failed unexpectedly (status={win.SelectedWorkTask?.Status}).");

            // Emergency stop (Escape / Ctrl+Shift+Backspace) kills live PowerShell child process tree and releases locks immediately
            await win.RunInStoresForSelfCheckAsync((_, ws) =>
                ws.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_rootless_ps_{Guid.NewGuid():N}",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: HostGrantScopeKind.Directory,
                    Capability: HostCapability.PowerShell,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: extHostDir,
                    OperationId: null,
                    DestructiveConfirmed: false,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Rootless PowerShell grant for stop check",
                    CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));

            var (longPreview, _, _) = runtime.PowerShellRunner.CreatePreview(new HostPowerShellRequest(
                Command: "Write-Output 'STARTED-LONG-PS'; Start-Sleep -Seconds 30",
                WorkingDirectory: extHostDir,
                ExpectedEffects: "Long-running PowerShell process for emergency stop verification",
                ProjectId: rootlessProj.Id,
                ThreadId: win.CurrentThread?.Id,
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            var (_, startedPsPid, _) = await runtime.PowerShellRunner.StartAsync(longPreview.Id);
            emergencyStopPowerShellPid = startedPsPid;
            Require(startedPsPid > 0 && ConnectorProcessContainment.IsOsProcessAlive(startedPsPid),
                $"Expected live PowerShell PID > 0 before emergency stop, got {startedPsPid}.");

            var stopSummary = await win.TriggerEmergencyStopInUiAsync("keyboard_stop");
            Require(stopSummary.StoppedHostProcesses >= 1 &&
                    !runtime.DesktopLock.IsHeldInProcess &&
                    !overlay.IsVisible,
                "TriggerEmergencyStopInUiAsync did not stop running PowerShell process and clear desktop lock/overlay.");

            var swKill = Stopwatch.StartNew();
            while (ConnectorProcessContainment.IsOsProcessAlive(startedPsPid) && swKill.ElapsedMilliseconds < 2500)
            {
                await Task.Delay(40);
            }
            Require(!ConnectorProcessContainment.IsOsProcessAlive(startedPsPid),
                $"PowerShell process PID {startedPsPid} survived keyboard emergency stop.");
            m8Passed++;
        }
        finally
        {
            if (sandboxTargetHwnd != 0 && win.AutomationRuntimeForSelfCheck is { } rt)
            {
                rt.ComputerUse.UnregisterAllowedSelfTestWindow(sandboxTargetHwnd);
            }
            if (sandboxTargetWindow is not null)
            {
                try { sandboxTargetWindow.Close(); } catch { }
            }
            await win.DisposeStoresForSelfCheckAsync();
        }

        if (emergencyStopPowerShellPid is > 0)
        {
            Require(!ConnectorProcessContainment.IsOsProcessAlive(emergencyStopPowerShellPid.Value),
                $"PowerShell PID {emergencyStopPowerShellPid} lingered after MainWindow disposal.");
        }

        // Verify desktop-session.lock and SQLite stores are 100% released after MainWindow disposal
        using (var postDisposeLock = new DesktopSessionLock(m8ProfileDir))
        using (var lease = postDisposeLock.Acquire("post-dispose-verify"))
        using (var reopenedWs = new WorkspaceStore(m8ProfileDir))
        {
            Require(lease.SessionOwnerId == "post-dispose-verify" && reopenedWs.ListProjects().Count >= 2,
                "DesktopSessionLock or WorkspaceStore remained locked after MainWindow.DisposeStoresForSelfCheckAsync().");
        }

        return m8Passed;
    }

    private static async Task<int> ExecuteM9VisualPolishAndAuditChecksAsync(string runDir, string? snapshotDir)
    {
        int m9Passed = 0;
        string m9ProfileDir = Path.Combine(runDir, "profile-m9-polish");
        string wsM9Dir = Path.Combine(runDir, "ws-m9-studio");
        Directory.CreateDirectory(m9ProfileDir);
        Directory.CreateDirectory(Path.Combine(wsM9Dir, "src"));
        Directory.CreateDirectory(Path.Combine(wsM9Dir, "docs"));

        string calcPath = Path.Combine(wsM9Dir, "src", "calc.cs");
        const string initialCalcCode = "namespace Studio;\npublic static class Calc\n{\n    public static int Add(int a, int b) => a + b;\n}\n";
        await File.WriteAllTextAsync(calcPath, initialCalcCode, Utf8NoBom);
        string readmePath = Path.Combine(wsM9Dir, "README.md");
        await File.WriteAllTextAsync(readmePath, "# Studio Workspace\nInitial notes.\n", Utf8NoBom);

        if (!string.IsNullOrWhiteSpace(snapshotDir))
            Directory.CreateDirectory(snapshotDir);

        var m9Vault = new DpapiIsolatedCredentialStore(m9ProfileDir);
        m9Vault.SaveKey("conn-m9-compat", "sk-m9-loopback-key");
        var m9Handler = new SelfCheckLoopbackHandler();
        var win = new MainWindow(m9Handler, m9Vault, m9ProfileDir);

        try
        {
            await win.InitializeForSelfCheckAsync(_ => Task.FromResult(true));

            // 14a. R3 Design tokens, WCAG AA/AAA contrast (Light + HighContrast), KittexIcons, shell rail & overflow menu, and brand accents
            string[] expectedTokenPairs =
            [
                "Paper:#FFFCF8",
                "Sidebar:#F8EEEA",
                "Card:#FFFEFC",
                "UserBubble:#F6ECE8",
                "Ink:#413238",
                "InkSoft:#49383E",
                "SecondaryInk:#6E575F",
                "MutedInk:#8C737B",
                "AccentRose:#83475A",
                "FocusRing:#83475A",
                "Blossom:#F1C8CD",
                "Blush:#F1E5E1",
                "Rule:#DFCECC"
            ];
            foreach (string pair in expectedTokenPairs)
            {
                string[] parts = pair.Split(':');
                var resolved = App.ResolveBrush(parts[0], "#000000") as Avalonia.Media.ISolidColorBrush;
                var expectedColor = Avalonia.Media.Color.Parse(parts[1]);
                Require(resolved is not null && resolved.Color == expectedColor,
                    $"App.ResolveBrush('{parts[0]}') expected {parts[1]}, got {resolved?.Color}.");
            }

            // Verify WCAG AA (>= 4.5:1) contrast in Light default theme
            (string FgKey, string BgKey)[] contrastChecks =
            [
                ("Ink", "Paper"),
                ("InkSoft", "Paper"),
                ("SecondaryInk", "Paper"),
                ("SecondaryInk", "Sidebar"),
                ("Ink", "UserBubble"),
                ("AccentRose", "Card"),
                ("StatusSuccessInk", "StatusSuccessBg"),
                ("StatusWarningInk", "StatusWarningBg"),
                ("StatusDangerInk", "StatusDangerBg")
            ];
            foreach (var (fgKey, bgKey) in contrastChecks)
            {
                double ratio = KittexBrandAccents.ComputeContrastRatio(App.ResolveBrush(fgKey), App.ResolveBrush(bgKey));
                Require(ratio >= 4.5,
                    $"Light theme WCAG AA contrast failure for {fgKey} on {bgKey}: {ratio:0.##}:1 (< 4.5:1).");
            }

            // Verify HighContrast theme switches cleanly and meets WCAG AAA (>= 7.0:1) contrast, then restore Light
            try
            {
                App.SetHighContrastTheme(true);
                Dispatcher.UIThread.RunJobs();
                Require(App.IsHighContrastVariant(Avalonia.Application.Current?.RequestedThemeVariant),
                    "App.SetHighContrastTheme(true) did not activate HighContrast ThemeVariant.");
                foreach (var (fgKey, bgKey) in contrastChecks)
                {
                    double hcRatio = KittexBrandAccents.ComputeContrastRatio(App.ResolveBrush(fgKey), App.ResolveBrush(bgKey));
                    Require(hcRatio >= 7.0,
                        $"HighContrast theme contrast failure for {fgKey} on {bgKey}: {hcRatio:0.##}:1 (< 7.0:1).");
                }

                if (!string.IsNullOrWhiteSpace(snapshotDir))
                {
                    ExportMainWindowSnapshotPng(win, snapshotDir, "m9_welcome_1360_150dpi_highcontrast.png", 1360, 860, 1.5);
                }
            }
            finally
            {
                App.SetHighContrastTheme(false);
                Dispatcher.UIThread.RunJobs();
            }
            Require(!App.IsHighContrastVariant(Avalonia.Application.Current?.RequestedThemeVariant) &&
                    (App.ResolveBrush("Paper") as Avalonia.Media.ISolidColorBrush)?.Color == Avalonia.Media.Color.Parse("#FFFCF8"),
                "App.SetHighContrastTheme(false) did not restore warm-paper Light theme.");

            // Verify MainWindow.MinWidth == 720, KittexIcons catalog & all 6 sidebar footer rail buttons + borderless ThreadList + ThreadOverflowButton
            Require(Math.Abs(win.MinWidth - 720.0) < 0.5,
                $"Expected MainWindow.MinWidth == 720 for narrow 720x640 layout support, got {win.MinWidth:0.#}.");
            Require(KittexIcons.Catalog.Count >= 28,
                $"Expected >= 28 cohesive vector geometries in KittexIcons.Catalog, got {KittexIcons.Catalog.Count}.");
            Require(win.ThreadList.BorderThickness == new Avalonia.Thickness(0),
                $"ThreadList must be borderless (BorderThickness == 0), got {win.ThreadList.BorderThickness}.");

            Button[] railFooterButtons =
            [
                win.WorkspaceToggleButton,
                win.MemoryButton,
                win.ConnectionButton,
                win.ConnectorsButton,
                win.DevelopmentPlanButton,
                win.DiagnosticButton
            ];
            foreach (var railBtn in railFooterButtons)
            {
                Require(railBtn is not null &&
                        railBtn.Classes.Contains("rail-item") &&
                        KittexIcons.GetIcon(railBtn) is not null &&
                        railBtn.Content is string { Length: > 0 },
                    $"Sidebar footer button '{railBtn?.Name}' is missing rail-item class, KittexIcons.Icon, or string Content.");
            }

            Require(win.ThreadOverflowButton is not null &&
                    Equals(win.ThreadOverflowButton.Content, "⋯") &&
                    AutomationProperties.GetName(win.ThreadOverflowButton) == "Conversation actions" &&
                    win.RenameButton is not null &&
                    win.ExportDiagnosticsMenuButton is not null &&
                    win.DeleteButton is not null,
                "ThreadOverflowButton ('⋯') or its Rename / Export diagnostics / Delete actions are missing.");

            // Verify clean branch-free Welcome SleepingKitten + continuous CenterFallingPetalsLayer across Welcome/Chat/Work + reduced-motion compliance
            Require(CountVisualOrLogicalInstances<BlossomSprigAccent>(win.Welcome) == 0 &&
                    CountVisualOrLogicalInstances<SleepingKitten>(win.Welcome) == 1 &&
                    win.CenterFallingPetalsLayer is not null &&
                    win.CenterFallingPetalsLayer.PetalCount >= 16 &&
                    CountVisualOrLogicalInstances<BlossomSprigAccent>(win.LeftSidebarBorder) >= 1,
                "Welcome / LeftSidebarBorder missing clean SleepingKitten, CenterFallingPetalsLayer, or restrained BlossomSprigAccent vector accents.");
            var petalsLayer = win.CenterFallingPetalsLayer!;
            var petalPosWelcome = petalsLayer.GetSamplePetalPosition(0);
            petalsLayer.AdvanceSimulation(0.6);
            var petalPosAfterWelcome = petalsLayer.GetSamplePetalPosition(0);
            double elapsedAtWelcome = petalsLayer.SimulationElapsedSeconds;
            Require(Math.Abs(petalPosAfterWelcome.Y - petalPosWelcome.Y) > 1.0 && elapsedAtWelcome > 0.5,
                "CenterFallingPetalsLayer did not advance petal drift simulation smoothly on Welcome screen.");
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            Require(Math.Abs(petalsLayer.SimulationElapsedSeconds - elapsedAtWelcome) < 0.001,
                "Switching Welcome -> Work reset continuous CenterFallingPetalsLayer state.");
            petalsLayer.AdvanceSimulation(0.4);
            double elapsedAtWork = petalsLayer.SimulationElapsedSeconds;
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            Require(Math.Abs(petalsLayer.SimulationElapsedSeconds - elapsedAtWork) < 0.001 &&
                    petalsLayer.IsVisible,
                "Switching Work -> Chat interrupted or hid continuous CenterFallingPetalsLayer.");
            try
            {
                KittexBrandAccents.ReducedMotionOverride = true;
                Require(KittexBrandAccents.IsReducedMotionEnabled(),
                    "KittexBrandAccents.IsReducedMotionEnabled() did not honor ReducedMotionOverride = true.");
            }
            finally
            {
                KittexBrandAccents.ReducedMotionOverride = null;
            }

            // Capture empty Welcome state across multi-width & multi-DPI before creating project/turns
            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_01_empty_welcome", inspectorOpen: false);
            m9Passed++;

            // 14b. R3.4 Rich safe Markdig Markdown rendering in Chat (headings, bold/italic/code, fenced Copy code, lists, blockquote, table, HTML escaping & URI safety)
            var projM9 = await win.CreateAndActivateProjectAsync(
                "Kittex Release Studio",
                wsM9Dir,
                "Deliver crisp Markdown formatting, continuous agent runs, and responsive inspector views.");

            var compatM9Conn = await win.RunInStoresForSelfCheckAsync((chat, _) =>
                chat.SaveConnection(new ChatConnection(
                    "conn-m9-compat",
                    "Studio Loopback API",
                    "gpt-5.2",
                    "compatible",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.WorkApi,
                    EndpointOrigin: "http://127.0.0.1:11434",
                    EndpointBaseUrl: "http://127.0.0.1:11434/v1",
                    Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: true, Attachments: true, Tools: true, Citations: false, Audio: false))));
            await win.LoadConnectionsAsync();
            _ = await win.ApplyConnectionSelectionAsync(win.SelectedConnection, compatM9Conn);

            const string richMarkdownReply =
                "# Architecture Review\n\n" +
                "## Executive Summary\n\n" +
                "### Token Discipline\n\n" +
                "#### Contrast Verification\n\n" +
                "Warm paper surfaces pair **bold emphasis**, *editorial italics*, ~~retired chrome~~, and `VirtualizedStreamPanel` inline code.\n\n" +
                "- Bullet item alpha\n" +
                "- [x] Completed verification gate\n" +
                "1. Ordered step one\n\n" +
                "> Preserve calm reading flow and deterministic SQLite durability.\n\n" +
                "| Surface | Target | Measured |\n" +
                "| --- | --- | --- |\n" +
                "| Cold launch | <= 2,000 ms | Pass |\n" +
                "| Idle memory | <= 150 MiB | Pass |\n\n" +
                "```csharp\n" +
                "public static int ComputeSum(int x, int y) => x + y;\n" +
                "```\n\n" +
                "Literal HTML check: <script>alert(1)</script> and <b>escapedTag</b>.\n\n" +
                "Links: [Documentation](https://kittex.dev/docs) · [BlockedJs](javascript:alert(1)) · [BlockedFile](file:///C:/secret.txt)";

            string escapedForJson = JsonSerializer.Serialize(richMarkdownReply);
            m9Handler.EnqueueSse(
                $"data: {{\"id\":\"cmpl-md1\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{escapedForJson}}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":64,\"completion_tokens\":148}}}}\n\n" +
                "data: [DONE]\n\n");

            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
            win.Composer.Text = "Summarize the Milestone 9 visual design system, code snippet, and performance table.";
            await win.StartReplyAsync(regenerate: false);
            await win.WaitForStreamForSelfCheckAsync();
            win.ScrollChatStreamToBottom();
            Dispatcher.UIThread.RunJobs();

            var mdCard = win.GetRealizedMessageCards().Last(static c => c.IsAssistant);
            string plainBody = mdCard.DisplayedBodyText;
            Require(!plainBody.Contains("**", StringComparison.Ordinal) &&
                    !plainBody.Contains("```", StringComparison.Ordinal) &&
                    plainBody.Contains("Architecture Review", StringComparison.Ordinal) &&
                    plainBody.Contains("ComputeSum", StringComparison.Ordinal) &&
                    plainBody.Contains("Cold launch", StringComparison.Ordinal) &&
                    plainBody.Contains("<script>alert(1)</script>", StringComparison.Ordinal) &&
                    plainBody.Contains("<b>escapedTag</b>", StringComparison.Ordinal),
                $"MarkdownMessagePresenter leaked raw Markdown markers or failed literal HTML escaping: '{plainBody}'");

            // Verify URI validation & one-click Copy code + preserved raw Markdown for Copy reply + only 2 footer actions
            Require(MarkdownMessagePresenter.TryValidateExternalHttpUri("https://kittex.dev/docs", out var validHttps) &&
                    validHttps is not null &&
                    MarkdownMessagePresenter.TryValidateExternalHttpUri("http://example.com/path", out _) &&
                    !MarkdownMessagePresenter.TryValidateExternalHttpUri("javascript:alert(1)", out _) &&
                    !MarkdownMessagePresenter.TryValidateExternalHttpUri("file:///C:/Windows/win.ini", out _) &&
                    !MarkdownMessagePresenter.TryValidateExternalHttpUri("ms-settings:display", out _),
                "MarkdownMessagePresenter.TryValidateExternalHttpUri failed http/https allowlist or unsafe scheme rejection.");

            string? copiedSnippet = null;
            mdCard.MarkdownPresenter.CopyCodeHandler = code =>
            {
                copiedSnippet = code;
                return Task.CompletedTask;
            };
            var copyCodeBtn = FindFirstButtonByContentContains(mdCard.MarkdownPresenter, "Copy code");
            Require(copyCodeBtn is not null, "Fenced code block did not render a 'Copy code' button.");
            copyCodeBtn!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(copiedSnippet is not null &&
                    copiedSnippet.Contains("ComputeSum", StringComparison.Ordinal) &&
                    (mdCard.MarkdownPresenter.LastCopiedCode ?? "").Contains("ComputeSum", StringComparison.Ordinal),
                $"Clicking 'Copy code' did not capture fenced C# code snippet (got '{copiedSnippet}').");
            Require(mdCard.CleanMarkdownText.Contains("```csharp", StringComparison.Ordinal) &&
                    mdCard.CopyButton.IsVisible &&
                    Equals(mdCard.CopyButton.Content, "Copy reply") &&
                    mdCard.RegenerateButton.IsVisible &&
                    Equals(mdCard.RegenerateButton.Content, "Regenerate") &&
                    FindFirstButtonByContentContains(mdCard, "Branch") is null &&
                    FindFirstButtonByContentContains(mdCard, "Remember") is null,
                "MessageCard did not preserve raw Markdown for Copy reply or added unrequested footer buttons.");

            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_02_chat_rich_markdown", inspectorOpen: false);
            m9Passed++;

            // 14c. R1 Full-scale AutomationPreviewScrollViewer zoom modes & active-only mirror timer (m8-preview-viewport-scale)
            _ = win.AutomationRuntimeForSelfCheck
                ?? throw new InvalidOperationException("M8AutomationRuntime was null in M9 check.");

            win.ForceLayoutForSelfCheck(1360, 860);
            _ = await win.SetInspectorDockWidthInUiAsync(580, isOpen: true, activeTab: "preview");
            win.AutomationPreviewModeBadgeLabel.Text = "Browser · CDP";
            win.AutomationPreviewTargetLabel.Text = "http://127.0.0.1/workspace-dashboard";
            win.AutomationPreviewStatusBadgeLabel.Text = "Connected";
            win.PreviewTakeOverButton.IsVisible = true;
            win.PreviewTakeOverButton.Content = "Take over in Edge ↗";
            win.AutomationFocusWindowButton.IsVisible = true;
            win.AutomationMirrorStatusBanner.IsVisible = true;
            win.AutomationMirrorStatusLabel.Text = "Live snapshot mirror · Click ‘Take over in Edge ↗’ to interact directly in the real browser window.";
            byte[] m9DashboardPng = !string.IsNullOrWhiteSpace(snapshotDir)
                ? RenderBrowserInspectionPreviewPng(
                    null,
                    "Release Readiness Dashboard — Full-Width Viewport",
                    "http://127.0.0.1/workspace-dashboard")
                : PngCodec.EncodeSolidPng(920, 620, 0xFF, 0xFC, 0xF8);
            win.ShowAutomationPreviewSurfaceOnUi();
            win.SetAutomationSnapshotBytesForSelfCheck(m9DashboardPng);
            win.ForceLayoutForSelfCheck(1360, 860);

            double scrollViewportW = win.AutomationPreviewScrollViewer.Bounds.Width;
            double scrollViewportH = win.AutomationPreviewScrollViewer.Bounds.Height;
            Require(win.CurrentAutomationPreviewZoomMode == AutomationPreviewZoomMode.FitWidth &&
                    win.AutomationPreviewSnapshotImage.IsVisible &&
                    win.AutomationPreviewSnapshotImage.VerticalAlignment == Avalonia.Layout.VerticalAlignment.Top &&
                    win.AutomationPreviewSnapshotImage.Width >= scrollViewportW - 16.0,
                $"Landscape capture in FitWidth mode did not fill AutomationPreviewScrollViewer width (imgW={win.AutomationPreviewSnapshotImage.Width:0.#}, vpW={scrollViewportW:0.#}).");

            // Load a tall page capture -> FitWidth keeps full width and enables vertical scrolling without shrinking to a thumbnail!
            byte[] tallCapturePng = !string.IsNullOrWhiteSpace(snapshotDir)
                ? RenderTallBrowserPreviewPng()
                : PngCodec.EncodeSolidPng(640, 1360, 0xFF, 0xFC, 0xF8);
            win.SetAutomationSnapshotBytesForSelfCheck(tallCapturePng);
            win.ForceLayoutForSelfCheck(1360, 860);
            double tallFitWidthW = win.AutomationPreviewSnapshotImage.Width;
            double tallFitWidthH = win.AutomationPreviewSnapshotImage.Height;
            Require(tallFitWidthW >= scrollViewportW - 16.0 &&
                    tallFitWidthH > scrollViewportH * 1.15,
                $"Tall capture in FitWidth mode shrunk into a thumbnail instead of filling width (img={tallFitWidthW:0.#}x{tallFitWidthH:0.#}, vp={scrollViewportW:0.#}x{scrollViewportH:0.#}).");

            // Fit window, 100%, Zoom out (−), and Zoom in (+)
            win.SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.FitPage);
            Require(win.CurrentAutomationPreviewZoomMode == AutomationPreviewZoomMode.FitPage &&
                    win.AutomationPreviewSnapshotImage.Height <= scrollViewportH + 2.0 &&
                    (win.AutomationPreviewZoomLabel.Text ?? "").Contains("Fit window", StringComparison.Ordinal),
                $"FitPage ('Fit window') did not fit tall snapshot height into viewport (imgH={win.AutomationPreviewSnapshotImage.Height:0.#}, vpH={scrollViewportH:0.#}).");

            win.SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.ManualZoom, 1.0);
            double widthAt100 = win.AutomationPreviewSnapshotImage.Width;
            Require(win.CurrentAutomationPreviewZoomMode == AutomationPreviewZoomMode.ManualZoom &&
                    (win.AutomationPreviewZoomLabel.Text ?? "") == "100%",
                $"100% zoom mode did not set AutomationPreviewZoomLabel to '100%' (got '{win.AutomationPreviewZoomLabel.Text}').");

            win.AutomationPreviewZoomOutButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            double widthZoomedOut = win.AutomationPreviewSnapshotImage.Width;
            win.AutomationPreviewZoomInButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            win.AutomationPreviewZoomInButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            double widthZoomedIn = win.AutomationPreviewSnapshotImage.Width;
            Require(widthZoomedOut < widthAt100 && widthZoomedIn > widthAt100,
                $"Zoom out/in buttons did not scale AutomationPreviewSnapshotImage ({widthZoomedOut:0.#} < {widthAt100:0.#} < {widthZoomedIn:0.#}).");

            // Verify at 200% scaling (2.0x) that clicking '+' (AutomationPreviewZoomInButton) directly from FitWidth strictly increases width
            byte[] hiDpi1920Png = PngCodec.EncodeSolidPng(1920, 1080, 0xFF, 0xFC, 0xF8);
            try
            {
                win.RenderScalingOverrideForSelfCheck = 2.0;
                win.SetAutomationSnapshotBytesForSelfCheck(hiDpi1920Png);
                win.SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.FitWidth);
                win.ForceLayoutForSelfCheck(1360, 860);
                double fitWidthBeforePlus = win.AutomationPreviewSnapshotImage.Width;
                win.AutomationPreviewZoomInButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                double widthAfterPlusFromFit = win.AutomationPreviewSnapshotImage.Width;
                Require(win.CurrentAutomationPreviewZoomMode == AutomationPreviewZoomMode.ManualZoom &&
                        widthAfterPlusFromFit > fitWidthBeforePlus * 1.15,
                    $"At 200% (2.0x) scaling, clicking '+' from FitWidth on 1920x1080 capture shrank or failed to enlarge image ({fitWidthBeforePlus:0.#} -> {widthAfterPlusFromFit:0.#}).");
            }
            finally
            {
                win.RenderScalingOverrideForSelfCheck = null;
            }

            // Verify narrow 720x640 open-inspector auto-collapses LeftSidebarBorder (preserving >= 360 px center) and restores LeftSidebarBorder on close
            win.ForceLayoutForSelfCheck(720, 640);
            _ = await win.SetInspectorDockWidthInUiAsync(MainWindow.MinInspectorDockWidth, isOpen: true, activeTab: "preview");
            win.ForceLayoutForSelfCheck(720, 640);
            double narrowSidebarOpenW = win.LeftSidebarBorder.IsVisible ? win.LeftSidebarBorder.Bounds.Width : 0.0;
            double narrowCenterOpenW = win.RootLayoutGrid.ColumnDefinitions[1].ActualWidth;
            Require(narrowSidebarOpenW <= 1.0 &&
                    narrowCenterOpenW >= 360.0 &&
                    win.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar &&
                    win.WorkspaceInspectorPane.Bounds.Width >= MainWindow.MinInspectorDockWidth - 1.0,
                $"At 720x640 with open inspector, sidebar did not auto-collapse or Column 1 crushed below 360 px (sidebarW={narrowSidebarOpenW:0.#}, centerW={narrowCenterOpenW:0.#}, dockW={win.WorkspaceInspectorPane.Bounds.Width:0.#}).");

            _ = await win.SetInspectorDockWidthInUiAsync(MainWindow.MinInspectorDockWidth, isOpen: false);
            win.ForceLayoutForSelfCheck(720, 640);
            Require(win.LeftSidebarBorder.IsVisible &&
                    win.LeftSidebarBorder.Bounds.Width >= 240.0 &&
                    win.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar &&
                    win.RootLayoutGrid.ColumnDefinitions[2].Width.Value == 0.0 &&
                    win.RootLayoutGrid.ColumnDefinitions[3].Width.Value == 0.0,
                $"Closing WorkspaceInspectorPane at 720x640 did not restore LeftSidebarBorder and 1* center column (sidebarVis={win.LeftSidebarBorder.IsVisible}, sidebarW={win.LeftSidebarBorder.Bounds.Width:0.#}).");

            win.ForceLayoutForSelfCheck(1360, 860);
            _ = await win.SetInspectorDockWidthInUiAsync(580, isOpen: true, activeTab: "preview");
            win.SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.FitWidth);
            win.SetAutomationSnapshotBytesForSelfCheck(m9DashboardPng);
            win.ForceLayoutForSelfCheck(1360, 860);
            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_03_browser_preview_fitwidth", inspectorOpen: true);

            await win.OpenWorkDockTabAsync("files");
            Require(!win.IsAutomationMirrorTimerRunning,
                "Automation mirror timer continued running after switching InspectorTabs away from Preview.");
            _ = await win.SetInspectorDockWidthInUiAsync(580, isOpen: false);
            Require(!win.IsAutomationMirrorTimerRunning,
                "Automation mirror timer continued running after closing WorkspaceInspectorPane.");
            m9Passed++;

            // 14d. R2 Single continuous Primary Work Agent run across live inline approvals, 'allow_task' grant reuse, chronology & contextual links
            var contThread = await win.CreateNewThreadInternalAsync();
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await win.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AskBeforeEditsAndCommands);
            _ = await win.ApplyConnectionSelectionAsync(win.SelectedConnection, compatM9Conn);

            string cmdExePath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            string round1ToolCallsJson = JsonSerializer.Serialize(new object[]
            {
                new
                {
                    index = 0,
                    id = "call_m9_r1_read",
                    type = "function",
                    function = new { name = "read_file", arguments = "{\"path\":\"src/calc.cs\"}" }
                },
                new
                {
                    index = 1,
                    id = "call_m9_r1_search",
                    type = "function",
                    function = new { name = "search_project", arguments = "{\"query\":\"Add\"}" }
                },
                new
                {
                    index = 2,
                    id = "call_m9_r1_write1",
                    type = "function",
                    function = new
                    {
                        name = "edit_file",
                        arguments = JsonSerializer.Serialize(new
                        {
                            path = "src/calc.cs",
                            content = "namespace Studio;\npublic static class Calc\n{\n    public static int Add(int a, int b) => a + b;\n    public static int Multiply(int a, int b) => a * b;\n}\n"
                        })
                    }
                }
            });
            string round2ToolCallsJson = JsonSerializer.Serialize(new object[]
            {
                new
                {
                    index = 0,
                    id = "call_m9_r2_write2",
                    type = "function",
                    function = new
                    {
                        name = "edit_file",
                        arguments = JsonSerializer.Serialize(new
                        {
                            path = "README.md",
                            content = "# Studio Workspace\nUpdated under same-task allow_task grant without re-prompting.\n"
                        })
                    }
                },
                new
                {
                    index = 1,
                    id = "call_m9_r2_cmd",
                    type = "function",
                    function = new
                    {
                        name = "run_command",
                        arguments = JsonSerializer.Serialize(new
                        {
                            executable = cmdExePath,
                            arguments = new[] { "/c", "echo M9-CONTINUOUS-RUN-OK" },
                            workingDirectory = ".",
                            expectedEffects = "Verify continuous single-run command execution"
                        })
                    }
                }
            });

            m9Handler.EnqueueSse(
                $"data: {{\"id\":\"cmpl-m9-1\",\"choices\":[{{\"index\":0,\"delta\":{{\"reasoning_content\":\"Inspecting calc.cs and staging Multiply helper.\"}}}}]}}\n\n" +
                $"data: {{\"id\":\"cmpl-m9-1\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":{round1ToolCallsJson}}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":52,\"completion_tokens\":28}}}}\n\n" +
                "data: [DONE]\n\n");
            m9Handler.EnqueueSse(
                $"data: {{\"id\":\"cmpl-m9-2\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":{round2ToolCallsJson}}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":74,\"completion_tokens\":24}}}}\n\n" +
                "data: [DONE]\n\n");
            m9Handler.EnqueueSse(
                "data: {\"id\":\"cmpl-m9-3\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"### Continuous Work Summary\\n\\nCompleted **two** file updates and `M9-CONTINUOUS-RUN-OK` verification on a single `Primary Work Agent` run.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":96,\"completion_tokens\":22}}\n\n" +
                "data: [DONE]\n\n");

            win.Composer.Text = "Add Multiply to @src/calc.cs, update @README.md, and run verification command.";
            await win.StartReplyAsync(regenerate: false);

            // Wait for inline approval #1 (write:src/calc.cs) while run is suspended in-place on WaitForLiveApproval
            await WaitForPendingWorkApprovalAsync(win);
            var waitAppSw = Stopwatch.StartNew();
            while (waitAppSw.ElapsedMilliseconds < 2000)
            {
                var curRoot = win.CurrentProjectAgentRuns
                    .FirstOrDefault(r => r.TaskId == win.SelectedWorkTask?.Id && r.ParentAgentRunId is null);
                if (curRoot?.Status == WorkAgentRunStatus.WaitingApproval)
                    break;
                await Task.Delay(15);
                await win.RefreshWorkSurfaceAsync(preferTaskId: win.SelectedWorkTask?.Id);
            }
            Require(win.PendingWorkApprovalCount == 1, "Continuous Work run did not pause at first write approval.");
            var pendingWriteApp = win.SelectedTaskApprovals.Single(static a => a.Status == WorkApprovalStatus.Pending);
            Require(pendingWriteApp.RequestIdKey.StartsWith("write:", StringComparison.OrdinalIgnoreCase),
                $"Expected first approval to be write:, got '{pendingWriteApp.RequestIdKey}'.");

            var rootRunsAtPause1 = win.CurrentProjectAgentRuns
                .Where(r => r.TaskId == win.SelectedWorkTask!.Id && r.ParentAgentRunId is null)
                .ToArray();
            Require(rootRunsAtPause1.Length == 1 && rootRunsAtPause1[0].Status == WorkAgentRunStatus.WaitingApproval,
                $"Expected 1 root Primary Work Agent in WaitingApproval at pause #1, got {rootRunsAtPause1.Length} ({rootRunsAtPause1.FirstOrDefault()?.Status}).");
            string singleRootAgentId = rootRunsAtPause1[0].Id;

            string pause1StreamText = CollectAllVisibleText(win.WorkStreamItemsPanel);
            Require(!win.WorkApprovalsPanel.IsVisible &&
                    pause1StreamText.Contains("Allow once", StringComparison.Ordinal) &&
                    pause1StreamText.Contains("Allow for this task", StringComparison.Ordinal) &&
                    pause1StreamText.Contains("Allow in project", StringComparison.Ordinal),
                $"Inline write approval card missing Allow once / Allow for this task / Allow in project: {pause1StreamText}");

            // Capture Work stream with grouped exploratory steps + live inline approval card across widths/DPIs
            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_04_work_grouped_inline_approval", inspectorOpen: false);

            // Approve with 'allow_task' -> Round 2's edit_file(README.md) must auto-pass under task grant and pause ONLY at run_command!
            _ = await win.ResolveWorkPolicyApprovalInUiAsync(pendingWriteApp.Id, "allow_task", autoResume: true);

            await WaitForPendingWorkApprovalAsync(win, previousApprovalIdToClear: pendingWriteApp.Id);
            Require(win.PendingWorkApprovalCount == 1,
                "After allow_task on write #1, run did not auto-commit write #2 and pause at command approval.");
            var pendingCmdApp = win.SelectedTaskApprovals.Single(static a => a.Status == WorkApprovalStatus.Pending);
            Require(pendingCmdApp.RequestIdKey.StartsWith("command:", StringComparison.OrdinalIgnoreCase) &&
                    (await File.ReadAllTextAsync(readmePath, Utf8NoBom)).Contains("allow_task grant", StringComparison.Ordinal),
                $"allow_task write grant did not cover follow-up README.md write in the same task before pausing at command: '{pendingCmdApp.RequestIdKey}'.");

            var rootRunsAtPause2 = win.CurrentProjectAgentRuns
                .Where(r => r.TaskId == win.SelectedWorkTask!.Id && r.ParentAgentRunId is null)
                .ToArray();
            Require(rootRunsAtPause2.Length == 1 && rootRunsAtPause2[0].Id == singleRootAgentId,
                $"Approval #1 spawned duplicate Primary Work Agent runs (count={rootRunsAtPause2.Length}).");

            _ = await win.ResolveWorkPolicyApprovalInUiAsync(pendingCmdApp.Id, "allow_once", autoResume: true);
            await win.WaitForStreamForSelfCheckAsync();
            Dispatcher.UIThread.RunJobs();

            string activeContTaskId = win.SelectedWorkTask!.Id;
            var finalRootRuns = win.CurrentProjectAgentRuns
                .Where(r => r.TaskId == activeContTaskId && r.ParentAgentRunId is null)
                .ToArray();
            Require(win.SelectedWorkTask.Status == WorkTaskStatus.Completed &&
                    finalRootRuns.Length == 1 &&
                    finalRootRuns[0].Id == singleRootAgentId &&
                    finalRootRuns[0].Status == WorkAgentRunStatus.Completed &&
                    finalRootRuns[0].TotalTokens >= 150,
                $"Continuous multi-approval Work turn did not complete on the single Primary Work Agent run (runs={finalRootRuns.Length}, status={finalRootRuns.FirstOrDefault()?.Status}).");

            var persistedContTurns = await win.RunInStoresForSelfCheckAsync((chat, _) => chat.GetTurns(contThread.Id));
            Require(persistedContTurns.Count(static t => t.Role == "user") == 1 &&
                    persistedContTurns.All(static t => !t.Text.StartsWith("Approve ", StringComparison.OrdinalIgnoreCase)) &&
                    !CollectAllVisibleText(win.WorkStreamItemsPanel).Contains("You · Work prompt", StringComparison.Ordinal) &&
                    win.CurrentWorkStepGroupKeys.Count >= 1,
                "Work stream contained duplicate user prompts, synthetic 'Approve ...' assistant bubbles, or ungrouped exploratory steps.");

            // Verify contextual action buttons: 'Terminal' ONLY when CommandRunId != null; 'Preview' on browser step without CommandRunId
            string browserStepActId = "act_m9_browser_step";
            await win.RunInStoresForSelfCheckAsync((_, ws) =>
            {
                ws.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: browserStepActId,
                    ProjectId: projM9.Id,
                    TaskId: activeContTaskId,
                    ThreadId: contThread.Id,
                    TurnId: null,
                    AgentRunId: singleRootAgentId,
                    SequenceOrder: 950,
                    Kind: WorkActivityKind.Command,
                    Title: "Browser navigate · http://127.0.0.1/dashboard",
                    Summary: "Opened vendor dashboard snapshot",
                    BodyText: "Navigated tab to /dashboard",
                    TargetPath: "http://127.0.0.1/dashboard",
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "completed",
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                return true;
            });
            await win.RefreshWorkSurfaceAsync(preferTaskId: activeContTaskId);
            win.ScrollWorkStreamToBottom();
            Dispatcher.UIThread.RunJobs();

            var browserActCard = FindControlWithDataOrTag(win.WorkStreamItemsPanel, browserStepActId);
            var realCmdAct = win.CurrentWorkStreamActivities.First(static a => a.Kind == WorkActivityKind.Command && !string.IsNullOrWhiteSpace(a.CommandRunId));
            var realCmdCard = FindControlWithDataOrTag(win.WorkStreamItemsPanel, realCmdAct.Id);
            Require(browserActCard is not null &&
                    FindFirstButtonByContentContains(browserActCard, "Terminal") is null &&
                    FindFirstButtonByContentContains(browserActCard, "Preview") is not null &&
                    realCmdCard is not null &&
                    FindFirstButtonByContentContains(realCmdCard, "Terminal") is not null,
                "Work activity contextual link rule violated: 'Terminal' appeared on a non-CommandRunId step or was missing on a real CommandRunId step.");
            m9Passed++;

            // 14e. R3.6 & R4.6 Inspector views (Document Preview, Files, Side-by-Side Changes, Activity single-line metadata), Modal Dialogs & A11y
            var m9PdfPage = new PdfPagePreview(
                PageNumber: 1,
                AnchorRef: "page1",
                WidthPt: 612,
                HeightPt: 792,
                ExtractedText: "Kittex Release Readiness Overview\nWarm-paper typography, continuous Work streams, and zero-idle worker shutdown.",
                SupportsDirectTextEdit: true,
                PreviewPngPath: null,
                PreviewPngBase64: null,
                Annotations: [],
                VectorRects:
                [
                    new PdfVectorRect(44, 44, 524, 62, "#413238", "#413238", 1.0),
                    new PdfVectorRect(44, 126, 524, 148, "#FFFEFC", "#DFCECC", 0.9)
                ],
                VectorLines:
                [
                    new PdfVectorLine(44, 114, 568, 114, "#F1C8CD", 1.5)
                ],
                VectorTextRuns:
                [
                    new PdfVectorTextRun("Kittex Release Readiness Overview", 62, 66, 280, 18, "F2", IsBold: true, IsItalic: false, IsMonospace: false, FillHex: "#FFFCF8"),
                    new PdfVectorTextRun("Warm-paper surfaces (#FFFCF8), crisp Markdig typography, and WCAG AA contrast.", 62, 152, 410, 11.5, "F1", IsBold: false, IsItalic: false, IsMonospace: false, FillHex: "#413238"),
                    new PdfVectorTextRun("FitWidth vector PDF scaling adapts dynamically across resizable inspector widths.", 62, 178, 410, 11.0, "F1", IsBold: false, IsItalic: false, IsMonospace: false, FillHex: "#6E575F"),
                    new PdfVectorTextRun("p95 cold <= 2,000 ms · settled idle <= 150 MiB · < 1% CPU", 62, 210, 360, 10.0, "F3", IsBold: false, IsItalic: false, IsMonospace: true, FillHex: "#83475A")
                ],
                HasVectorPrimitives: true);
            var m9PdfModel = new ArtifactPreviewModel(
                Format: ArtifactFormat.Pdf,
                Title: "Release Readiness Overview",
                FileName: "architecture-overview.pdf",
                MediaType: "application/pdf",
                ByteLength: 4096,
                Sha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                PlainText: m9PdfPage.ExtractedText,
                SourceText: m9PdfPage.ExtractedText,
                Docx: null,
                Xlsx: null,
                Pptx: null,
                Pdf: new PdfPreviewModel("1.7", 1, false, true, null, [m9PdfPage]),
                Csv: null,
                MarkdownBlocks: null,
                StructuredEntries: null);
            _ = await win.SetInspectorDockWidthInUiAsync(540, isOpen: true, activeTab: "preview");
            win.ShowDocumentPreviewSurfaceOnUi();
            win.ApplyPreviewModelForSelfCheck(m9PdfModel, provenance: "Workspace · architecture-overview.pdf");
            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_05_doc_preview_vector_pdf", inspectorOpen: true);

            await win.OpenWorkDockTabAsync("files");
            _ = await win.RefreshWorkTreePanelAsync();
            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_06_inspector_files_tree", inspectorOpen: true);

            await win.OpenWorkDockTabAsync("changes");
            _ = await win.CompareRevisionsInUiAsync("src/calc.cs", "rev:1", "disk", WorkDiffLayoutKind.SideBySide);
            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_07_inspector_changes_splitdiff", inspectorOpen: true);

            // Delegate a completed child subagent so Activity hierarchy has parent + child single-line tabular metadata
            _ = await win.StartSubagentInUiAsync(new WorkSubagentRequest(
                ProjectId: projM9.Id,
                TaskId: activeContTaskId,
                ThreadId: contThread.Id,
                ParentAgentRunId: singleRootAgentId,
                RoleName: "Verification Auditor",
                Objective: "Audit side-by-side diff and token telemetry",
                SimulateDurationMs: 0), background: false);
            await win.OpenWorkDockTabAsync("activity");
            await win.RefreshWorkSurfaceAsync(preferTaskId: activeContTaskId);
            Require(win.AgentsHierarchyPanel.Children.Count >= 2 &&
                    HasDescendantWithClass(win.AgentsHierarchyPanel, "tabular"),
                "Activity agent hierarchy did not render single-line tabular-nums metadata rows.");
            await AuditWindowLayoutAcrossWidthsAndDpisAsync(win, snapshotDir, "m9_08_inspector_activity_agents", inspectorOpen: true);

            // Keyboard resize on InspectorSplitter (Left +24 px, Right -24 px) & live-region Polite vs Assertive announcements
            win.ForceLayoutForSelfCheck(1360, 860);
            _ = await win.SetInspectorDockWidthInUiAsync(460, isOpen: true, activeTab: "activity");
            win.ForceLayoutForSelfCheck(1360, 860);
            double widthBeforeKey = win.GetEffectiveInspectorDockWidth();
            win.InspectorSplitter.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Left
            });
            double widthAfterLeft = win.GetEffectiveInspectorDockWidth();
            win.InspectorSplitter.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Right
            });
            double widthAfterRight = win.GetEffectiveInspectorDockWidth();
            Require(Math.Abs((widthAfterLeft - widthBeforeKey) - 24.0) < 1.0 &&
                    Math.Abs(widthAfterRight - widthBeforeKey) < 1.0 &&
                    win.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar,
                $"InspectorSplitter keyboard Left/Right did not resize dock by +-24 px ({widthBeforeKey:0.#} -> {widthAfterLeft:0.#} -> {widthAfterRight:0.#}).");

            win.ShowNotice("Workspace state saved.", NoticeSeverity.Info);
            Require(AutomationProperties.GetLiveSetting(win.NoticePanel) == AutomationLiveSetting.Polite &&
                    AutomationProperties.GetLiveSetting(win.Notice) == AutomationLiveSetting.Polite,
                "Info notice did not set Polite AutomationLiveSetting.");
            win.ShowNotice("Simulated connection error.", NoticeSeverity.Error);
            Require(AutomationProperties.GetLiveSetting(win.NoticePanel) == AutomationLiveSetting.Assertive &&
                    AutomationProperties.GetLiveSetting(win.Notice) == AutomationLiveSetting.Assertive,
                "Error notice did not escalate AutomationLiveSetting to Assertive.");
            win.ClearNoticeInUi();

            // Audit modal dialog surfaces (ChatDialog Project/Connection style + Connectors & MCP 3-tab dialog)
            var connRuntimeM9 = win.ConnectorRuntimeForSelfCheck!;
            var mgmtModal = ConnectorDialogs.CreateManagementDialog(win, connRuntimeM9, projM9, contThread.Id, initialTabIndex: 0);
            await mgmtModal.RefreshAsync();
            AuditDialogLayoutAndOptionalSnapshot(win, mgmtModal.Dialog, 680, 560, snapshotDir, "m9_09_modal_connectors_mcp_150dpi.png", 1.5);

            var sampleProjectDialog = new ChatDialog("Project settings", width: 520);
            sampleProjectDialog.AddText("Configure workspace folder, scoped instructions, and default autonomy preferences.");
            sampleProjectDialog.AddField("Project name", new TextBox { Text = "Kittex Release Studio" });
            sampleProjectDialog.AddField("Workspace folder", new TextBox { Text = wsM9Dir });
            sampleProjectDialog.AddField("Project instructions", new TextBox
            {
                Text = "Use warm paper tokens (#FFFCF8), Lora headings, and strict SQLite transactions.",
                AcceptsReturn = true,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MinHeight = 72
            });
            sampleProjectDialog.AddCancel();
            sampleProjectDialog.AddButton("Save project", primary: true);
            AuditDialogLayoutAndOptionalSnapshot(win, sampleProjectDialog, 520, 440, snapshotDir, "m9_10_modal_project_settings_150dpi.png", 1.5);

            m9Passed++;

            // 14h. M9 Visual Craft: concentric pills, 12 botanical/feline variants, SidebarDividerCat, margin vines, Diagnostics icon, Lora & native Markdown links/selection
            Volatile.Write(ref _currentPhase, "m9-14h-visual-craft-and-markdown-selection");
            await VerifyM9VisualCraftAndMarkdownSelectionAsync(win, m9Handler, compatM9Conn, snapshotDir);
            m9Passed++;

            // 14f. R4.6 Keyboard Tab/Shift+Tab traversal & deterministic focus restoration across dialogs, flyouts, drawers & inspector
            Volatile.Write(ref _currentPhase, "m9-14f-focus-restoration");
            await VerifyKeyboardNavigationAndFocusRestorationAsync(win, m9PdfModel, m9DashboardPng);
            m9Passed++;

            // 14g. R4.3/R4.4/R3.4 10,000-message active ~60 Hz streaming delta-to-paint & Challenger recycling/nesting/URI regressions
            Volatile.Write(ref _currentPhase, "m9-14g-10k-stream-and-recycling");
            await Verify10kActiveStreamingAndRecyclingRegressionsAsync(win, m9Handler, compatM9Conn, runDir);
            m9Passed++;
        }
        finally
        {
            App.SetHighContrastTheme(false);
            KittexBrandAccents.ReducedMotionOverride = null;
            await win.DisposeStoresForSelfCheckAsync();
        }

        return m9Passed;
    }

    private static async Task<int> ExecuteM10RemoteControlUiChecksAsync(string runDir, string? snapshotDir)
    {
        int m10Passed = 0;
        string m10ProfileDir = Path.Combine(runDir, "profile-m10-remote");
        string wsM10Dir = Path.Combine(runDir, "ws-m10-remote");
        Directory.CreateDirectory(m10ProfileDir);
        Directory.CreateDirectory(wsM10Dir);
        await File.WriteAllTextAsync(Path.Combine(wsM10Dir, "notes.md"), "# M10 Workspace\nInitial baseline.\n", Utf8NoBom);

        var m10Vault = new DpapiIsolatedCredentialStore(m10ProfileDir);
        const string m10ApiKey = "sk-m10-ui-selfcheck-key";
        m10Vault.SaveKey("conn-m10-compat", m10ApiKey);
        var m10Handler = new SelfCheckLoopbackHandler();

        var win = new MainWindow(m10Handler, m10Vault, m10ProfileDir)
        {
            CustomRemoteControlPortForSelfCheck = 0,
            AllowRemoteLoopbackForSelfCheck = true
        };

        try
        {
            await win.InitializeForSelfCheckAsync(_ => Task.FromResult(true));

            // 15a. Dedicated M10 MainWindow listener bind, lazy session store invariant & RemoteControlRailButton contract
            var server = win.RemoteControlServerForSelfCheck
                ?? throw new InvalidOperationException("MainWindow did not initialize RemoteControlServerForSelfCheck in Phase 2.");
            var host = win.RemoteControlHostForSelfCheck
                ?? throw new InvalidOperationException("MainWindow did not initialize RemoteControlHostForSelfCheck in Phase 2.");

            Require(server.State == RemoteServerLifecycleState.Listening && server.BoundPort is > 0,
                $"Expected dedicated M10 RemoteControlServer Listening on ephemeral port > 0, got State={server.State}, BoundPort={server.BoundPort}.");
            Require(!host.AreSessionStoresInitialized &&
                    !win.IsAutomationRuntimeInitialized &&
                    !win.IsConnectorRuntimeInitialized &&
                    !win.IsDocumentWorkerInitialized &&
                    !win.IsWorkRunnerInitialized,
                "Dedicated M10 MainWindow startup eagerly initialized isolated remote session stores or optional local runtimes.");
            Require(CountVisualOrLogicalInstances<ToggleSwitch>(win) == 0 &&
                    !Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win).OfType<ToggleSwitch>().Any(),
                "MainWindow must contain zero ToggleSwitch enable/disable controls.");

            int boundPort = server.BoundPort!.Value;
            string portText = boundPort.ToString(CultureInfo.InvariantCulture);

            Require(win.RemoteControlRailButton is not null &&
                    win.RemoteControlRailButton.Classes.Contains("rail-item") &&
                    ReferenceEquals(KittexIcons.GetIcon(win.RemoteControlRailButton), KittexIcons.Radio) &&
                    Equals(win.RemoteControlRailButton.Content, "Remote sessions…") &&
                    AutomationProperties.GetName(win.RemoteControlRailButton) == "Remote sessions",
                "RemoteControlRailButton failed rail-item, KittexIcons.Radio, 'Remote sessions…', or AutomationProperties.Name contract.");

            // Seed 1 host connection, 1 host project, and 1 local host thread for strict isolation verification
            await win.RunInStoresForSelfCheckAsync((chat, _) =>
            {
                chat.SaveConnection(new ChatConnection(
                    "conn-m10-compat",
                    "M10 Loopback API",
                    "qwen2.5-coder",
                    "compatible",
                    AccessKind: ConnectionAccessKind.NativeChat,
                    BillingKind: BillingProfileKind.LocalEndpoint,
                    EndpointOrigin: "http://127.0.0.1:11434",
                    EndpointBaseUrl: "http://127.0.0.1:11434/v1",
                    Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: true, Attachments: true, Tools: true, Citations: false, Audio: false)));
                return true;
            });
            await win.LoadConnectionsAsync();

            var projM10 = await win.CreateAndActivateProjectAsync("M10 Remote Studio", wsM10Dir, "Clean isolated workspace.");
            string localHostThreadId = win.CurrentThread!.Id;
            await win.RunInStoresForSelfCheckAsync((chat, ws) =>
            {
                chat.RenameThread(localHostThreadId, "Local Host Thread");
                if (ws.GetThreadBinding(localHostThreadId) is { } b)
                    ws.BindThread(localHostThreadId, b.ProjectId, b.IsPrivate, b.Draft, "Local Host Thread");
                return true;
            });
            await win.RefreshThreadListAsync();
            int baselineHostDbThreads = await win.RunInStoresForSelfCheckAsync((chat, _) => chat.ListThreads().Count);
            Require(win.ThreadList.ItemCount == 1 && baselineHostDbThreads >= 1,
                $"Expected 1 project-scoped local host thread before remote turns, got {win.ThreadList.ItemCount}.");

            // Click RemoteControlRailButton to open RemoteControlWindow
            win.RemoteControlRailButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var swOpen = Stopwatch.StartNew();
            while (win.RemoteControlWindowForSelfCheck is null && swOpen.ElapsedMilliseconds < 2000)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            var remoteWin = win.RemoteControlWindowForSelfCheck
                ?? throw new InvalidOperationException("Clicking RemoteControlRailButton did not open RemoteControlWindow.");
            await remoteWin.RefreshNowForSelfCheckAsync();
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
            Dispatcher.UIThread.RunJobs();
            m10Passed++;

            // 15b. RemoteControlWindow Sessions + Pairing & Access views, 44.64.0.24 + bound port display, zero ToggleSwitch, zero IP TextBox & Light/Warm/Dark/HighContrast rendering
            Require(remoteWin.RemoteSessionsTabButton is not null &&
                    remoteWin.RemoteSessionsTabButton.Classes.Contains("segmented") &&
                    Equals(remoteWin.RemoteSessionsTabButton.Content, "Sessions") &&
                    remoteWin.RemotePairingTabButton is not null &&
                    remoteWin.RemotePairingTabButton.Classes.Contains("segmented") &&
                    Equals(remoteWin.RemotePairingTabButton.Content, "Pairing & Access"),
                "RemoteControlWindow missing segmented 'Sessions' and 'Pairing & Access' tab buttons.");

            string badgeText = remoteWin.RemoteLiveStatusBadgeText?.Text ?? "";
            Require(badgeText.Contains("44.64.0.24", StringComparison.Ordinal) &&
                    badgeText.Contains(portText, StringComparison.Ordinal),
                $"RemoteLiveStatusBadgeText did not display '44.64.0.24' and bound port '{portText}': '{badgeText}'.");

            remoteWin.SwitchTabInUi(showPairingTab: true);
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
            Dispatcher.UIThread.RunJobs();
            Require(remoteWin.IsPairingTabActiveForSelfCheck &&
                    remoteWin.RemotePairingViewScrollViewer.IsVisible &&
                    !remoteWin.RemoteSessionsViewGrid.IsVisible,
                "SwitchTabInUi(true) did not activate Pairing & Access view.");

            string endpointStatus = remoteWin.RemoteEndpointStatusText?.Text ?? "";
            string certFpUi = remoteWin.RemoteCertFingerprintText?.Text ?? "";
            string tokenHintUi = remoteWin.RemoteTokenHintText?.Text ?? "";
            Require(endpointStatus.Contains("44.64.0.24", StringComparison.Ordinal) &&
                    endpointStatus.Contains(portText, StringComparison.Ordinal) &&
                    certFpUi.StartsWith("sha256:", StringComparison.Ordinal) &&
                    tokenHintUi.StartsWith("ktx_rc_", StringComparison.Ordinal),
                $"Pairing & Access view missing 44.64.0.24, port '{portText}', sha256: fingerprint, or ktx_rc_ token hint (status='{endpointStatus}', fp='{certFpUi}', tok='{tokenHintUi}').");

            // Zero ToggleSwitch enable/disable controls and zero editable IP/port TextBoxes in RemoteControlWindow
            Require(CountVisualOrLogicalInstances<ToggleSwitch>(remoteWin) == 0 &&
                    !Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(remoteWin).OfType<ToggleSwitch>().Any() &&
                    CountVisualOrLogicalInstances<TextBox>(remoteWin) == 0 &&
                    !Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(remoteWin).OfType<TextBox>().Any(),
                "RemoteControlWindow contained forbidden ToggleSwitch or editable IP/port TextBox controls.");

            string? copiedPairCmd = null;
            remoteWin.CustomClipboardSetterForSelfCheck = text =>
            {
                copiedPairCmd = text;
                return Task.CompletedTask;
            };
            remoteWin.CopyUbuntuPairCommandButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var swCopy = Stopwatch.StartNew();
            while (copiedPairCmd is null && swCopy.ElapsedMilliseconds < 1000)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(5);
            }
            var pairBundle = host.ControlStore.BuildPairingBundle(portOverride: boundPort);
            Require(!string.IsNullOrWhiteSpace(copiedPairCmd) &&
                    copiedPairCmd!.Contains("kittex-remote pair", StringComparison.Ordinal) &&
                    copiedPairCmd.Contains($"--port {portText}", StringComparison.Ordinal) &&
                    copiedPairCmd.Contains(pairBundle.CertificateFingerprint, StringComparison.Ordinal) &&
                    copiedPairCmd.Contains(pairBundle.BearerToken, StringComparison.Ordinal),
                $"CopyUbuntuPairCommandButton did not copy valid pairing command: '{copiedPairCmd}'.");

            // Verify Light, Warm, Dark (>= 4.5:1) and HighContrast (>= 7.0:1) contrast & bitmap rendering on RemoteControlWindow
            try
            {
                (string Name, Func<Task> Activate, double MinRatio)[] themeChecks =
                [
                    ("Light", () => win.SetVisualModeAsync(KittexVisualMode.Light, persist: false), 4.5),
                    ("Warm", () => win.SetVisualModeAsync(KittexVisualMode.Warm, persist: false), 4.5),
                    ("Dark", () => win.SetVisualModeAsync(KittexVisualMode.Dark, persist: false), 4.5),
                    ("HighContrast", () => { App.SetHighContrastTheme(true); return Task.CompletedTask; }, 7.0)
                ];

                foreach (var (themeName, activateTheme, minRatio) in themeChecks)
                {
                    await activateTheme();
                    Dispatcher.UIThread.RunJobs();

                    remoteWin.SwitchTabInUi(showPairingTab: true);
                    remoteWin.ForceLayoutForSelfCheck(1040, 700);
                    Dispatcher.UIThread.RunJobs();
                    double endpointRatio = KittexBrandAccents.ComputeContrastRatio(
                        remoteWin.RemoteEndpointStatusText?.Foreground,
                        App.ResolveBrush("Card"));
                    double fpRatio = KittexBrandAccents.ComputeContrastRatio(
                        remoteWin.RemoteCertFingerprintText?.Foreground,
                        App.ResolveBrush("Card"));

                    remoteWin.SwitchTabInUi(showPairingTab: false);
                    remoteWin.ForceLayoutForSelfCheck(1040, 700);
                    Dispatcher.UIThread.RunJobs();
                    double titleRatio = KittexBrandAccents.ComputeContrastRatio(
                        remoteWin.RemoteWindowTitleHeading?.Foreground,
                        App.ResolveBrush("Sidebar"));
                    double headingRatio = KittexBrandAccents.ComputeContrastRatio(
                        remoteWin.RemoteSelectedThreadHeading?.Foreground,
                        App.ResolveBrush("Paper"));
                    double badgeRatio = KittexBrandAccents.ComputeContrastRatio(
                        remoteWin.RemoteLiveStatusBadgeText?.Foreground,
                        remoteWin.RemoteLiveStatusBadge?.Background);

                    Require(endpointRatio >= minRatio &&
                            fpRatio >= minRatio &&
                            titleRatio >= minRatio &&
                            headingRatio >= minRatio &&
                            badgeRatio >= minRatio,
                        $"RemoteControlWindow {themeName} contrast fell below {minRatio:0.0}:1 (title={titleRatio:0.##}, heading={headingRatio:0.##}, badge={badgeRatio:0.##}, endpoint={endpointRatio:0.##}, fp={fpRatio:0.##}).");

                    if (remoteWin.Content is Control remoteRoot)
                    {
                        using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
                            new Avalonia.PixelSize(1040, 700),
                            new Avalonia.Vector(96, 96));
                        var suspended = SuspendBoxShadowsForImmediateRender(remoteRoot);
                        try
                        {
                            rtb.Render(remoteRoot);
                        }
                        finally
                        {
                            RestoreSuspendedBoxShadows(suspended);
                        }

                        if (!string.IsNullOrWhiteSpace(snapshotDir) && themeName is "Light" or "Dark")
                        {
                            File.WriteAllBytes(
                                Path.Combine(snapshotDir, $"m10_remote_sessions_{themeName.ToLowerInvariant()}_100dpi.png"),
                                EncodeRenderTargetBitmapToPng(rtb));
                        }
                    }
                }
            }
            finally
            {
                App.SetHighContrastTheme(false);
                await win.SetVisualModeAsync(KittexVisualMode.Light, persist: false);
                remoteWin.SwitchTabInUi(showPairingTab: false);
                remoteWin.ForceLayoutForSelfCheck(1040, 700);
                Dispatcher.UIThread.RunJobs();
            }
            m10Passed++;

            // 15c. Live remote Chat turn + Live remote Work turn (resolved via HostApproveOnceButton) over loopback TLS
            _ = host.ControlStore.UpdatePolicy(
                capabilityCeiling: RemoteCapabilityCeiling.WorkspaceWork,
                approvalPolicy: RemoteApprovalPolicy.RequireHostApproval,
                autoShareProjects: true,
                actor: "ui-self-check");
            await remoteWin.RefreshNowForSelfCheckAsync();
            remoteWin.SwitchTabInUi(showPairingTab: false);
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
            Dispatcher.UIThread.RunJobs();

            string bearerToken = pairBundle.BearerToken;
            string expectedCertFp = pairBundle.CertificateFingerprint;

            // Live Remote Chat Turn
            string createChatResp = await SendM10LoopbackTlsJsonAsync(
                boundPort,
                "POST",
                "/api/v1/remote/threads",
                bearerToken,
                JsonSerializer.Serialize(new { title = "Ubuntu Remote Chat", projectId = projM10.Id, mode = "chat" }),
                expectedCertFp);
            string remoteChatThreadId;
            using (var doc = JsonDocument.Parse(createChatResp))
            {
                remoteChatThreadId = doc.RootElement.GetProperty("thread").GetProperty("id").GetString()!;
            }

            m10Handler.EnqueueSse(
                "data: {\"id\":\"cmpl-m10-chat\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Encrypted remote reply from 44.64.0.24 verified.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":22,\"completion_tokens\":9}}\n\n" +
                "data: [DONE]\n\n");

            var chatSseTask = ReadM10LoopbackTlsSseAsync(
                boundPort,
                $"/api/v1/remote/threads/{Uri.EscapeDataString(remoteChatThreadId)}/chat",
                bearerToken,
                JsonSerializer.Serialize(new
                {
                    prompt = "Verify isolated remote chat turn",
                    connectionId = "conn-m10-compat",
                    projectId = projM10.Id
                }),
                expectedCertFp);

            var swChat = Stopwatch.StartNew();
            while (!chatSseTask.IsCompleted && swChat.ElapsedMilliseconds < 4000)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            var chatFrames = await chatSseTask;
            Dispatcher.UIThread.RunJobs();
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
            Dispatcher.UIThread.RunJobs();

            Require(chatFrames.Any(static f => f.EventName == "completed") &&
                    remoteWin.RemoteThreadsListBox.ItemCount == 1 &&
                    CollectAllVisibleText(remoteWin.RemoteTranscriptItemsPanel).Contains("Encrypted remote reply from 44.64.0.24 verified.", StringComparison.Ordinal),
                $"Remote Chat turn did not update RemoteThreadsListBox and RemoteTranscriptItemsPanel live (items={remoteWin.RemoteThreadsListBox.ItemCount}, text='{CollectAllVisibleText(remoteWin.RemoteTranscriptItemsPanel)}').");

            // Live Remote Work Turn with pending approval resolved via HostApproveOnceButton in RemoteControlWindow
            string createWorkResp = await SendM10LoopbackTlsJsonAsync(
                boundPort,
                "POST",
                "/api/v1/remote/threads",
                bearerToken,
                JsonSerializer.Serialize(new { title = "Ubuntu Remote Work", projectId = projM10.Id, mode = "work" }),
                expectedCertFp);
            string remoteWorkThreadId;
            using (var doc = JsonDocument.Parse(createWorkResp))
            {
                remoteWorkThreadId = doc.RootElement.GetProperty("thread").GetProperty("id").GetString()!;
            }

            string workToolCallsJson = JsonSerializer.Serialize(new object[]
            {
                new
                {
                    index = 0,
                    id = "call_m10_edit_1",
                    type = "function",
                    function = new
                    {
                        name = "edit_file",
                        arguments = JsonSerializer.Serialize(new
                        {
                            path = "remote-approved.md",
                            content = "# Approved From Windows Host\nLive approval verified.\n"
                        })
                    }
                }
            });
            m10Handler.EnqueueSse(
                $"data: {{\"id\":\"cmpl-m10-w1\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":{workToolCallsJson}}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":36,\"completion_tokens\":20}}}}\n\n" +
                "data: [DONE]\n\n");
            m10Handler.EnqueueSse(
                "data: {\"id\":\"cmpl-m10-w2\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Completed remote workspace edit after host approval.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":54,\"completion_tokens\":12}}\n\n" +
                "data: [DONE]\n\n");

            var workSseTask = ReadM10LoopbackTlsSseAsync(
                boundPort,
                $"/api/v1/remote/threads/{Uri.EscapeDataString(remoteWorkThreadId)}/work",
                bearerToken,
                JsonSerializer.Serialize(new
                {
                    prompt = "Create remote-approved.md in workspace",
                    projectId = projM10.Id,
                    connectionId = "conn-m10-compat",
                    policy = "ask_before_edits_and_commands",
                    waitForLiveApproval = true
                }),
                expectedCertFp);

            var swWaitApp = Stopwatch.StartNew();
            while (swWaitApp.ElapsedMilliseconds < 4000)
            {
                Dispatcher.UIThread.RunJobs();
                if (remoteWin.RemotePendingApprovalBanner is { IsVisible: true } &&
                    remoteWin.HostApproveOnceButton is { IsVisible: true, IsEnabled: true })
                {
                    break;
                }
                if (workSseTask.IsFaulted)
                    await workSseTask;
                await Task.Delay(10);
            }

            Require(remoteWin.RemotePendingApprovalBanner.IsVisible &&
                    remoteWin.HostApproveOnceButton.IsVisible &&
                    (remoteWin.RemotePendingApprovalPolicyHintText?.Text ?? "").Contains("Host approval required", StringComparison.Ordinal),
                "RemoteControlWindow did not display RemotePendingApprovalBanner and HostApproveOnceButton when remote Work paused for approval.");

            // Click HostApproveOnceButton in RemoteControlWindow to unblock the live remote SSE stream!
            remoteWin.HostApproveOnceButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

            var swWorkDone = Stopwatch.StartNew();
            while (!workSseTask.IsCompleted && swWorkDone.ElapsedMilliseconds < 5000)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            var workFrames = await workSseTask;
            Dispatcher.UIThread.RunJobs();
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
            Dispatcher.UIThread.RunJobs();

            string approvedFilePath = Path.Combine(wsM10Dir, "remote-approved.md");
            string remoteTranscriptText = CollectAllVisibleText(remoteWin.RemoteTranscriptItemsPanel);
            Require(workFrames.Any(static f => f.EventName == "approval_required") &&
                    workFrames.Any(static f => f.EventName == "approval_resolved") &&
                    workFrames.Any(static f => f.EventName == "completed") &&
                    File.Exists(approvedFilePath) &&
                    !remoteWin.RemotePendingApprovalBanner.IsVisible &&
                    remoteWin.RemoteThreadsListBox.ItemCount == 2 &&
                    remoteTranscriptText.Contains("Completed remote workspace edit after host approval.", StringComparison.Ordinal),
                $"HostApproveOnceButton resolution did not complete live remote Work stream and update RemoteControlWindow (items={remoteWin.RemoteThreadsListBox.ItemCount}, bannerVis={remoteWin.RemotePendingApprovalBanner.IsVisible}, fileExists={File.Exists(approvedFilePath)}, transcript='{remoteTranscriptText}').");

            // Regression check (Gate 2 Shard 2): command_delta live streaming + completed command BodyText deduplication & buffer eviction
            string cmdExeForM10 = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            string cmdToolCallsJson = JsonSerializer.Serialize(new object[]
            {
                new
                {
                    index = 0,
                    id = "call_m10_cmd_dedup_1",
                    type = "function",
                    function = new
                    {
                        name = "run_command",
                        arguments = JsonSerializer.Serialize(new
                        {
                            executable = cmdExeForM10,
                            arguments = new[] { "/V:ON", "/c", "set A=M10_STDOUT& set B=_DEDUP_CANARY_9941& echo !A!!B!" },
                            workingDirectory = ".",
                            expectedEffects = "Verify live command_delta eviction and stdout deduplication"
                        })
                    }
                }
            });
            m10Handler.EnqueueSse(
                $"data: {{\"id\":\"cmpl-m10-cmd1\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":{cmdToolCallsJson}}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":40,\"completion_tokens\":24}}}}\n\n" +
                "data: [DONE]\n\n");
            m10Handler.EnqueueSse(
                "data: {\"id\":\"cmpl-m10-cmd2\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Command output verified once.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":62,\"completion_tokens\":10}}\n\n" +
                "data: [DONE]\n\n");

            var cmdWorkSseTask = ReadM10LoopbackTlsSseAsync(
                boundPort,
                $"/api/v1/remote/threads/{Uri.EscapeDataString(remoteWorkThreadId)}/work",
                bearerToken,
                JsonSerializer.Serialize(new
                {
                    prompt = "Run command stdout deduplication check",
                    projectId = projM10.Id,
                    connectionId = "conn-m10-compat",
                    policy = "auto_within_project_scope",
                    waitForLiveApproval = false
                }),
                expectedCertFp);

            var swCmdDone = Stopwatch.StartNew();
            while (!cmdWorkSseTask.IsCompleted && swCmdDone.ElapsedMilliseconds < 5000)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            var cmdWorkFrames = await cmdWorkSseTask;
            Dispatcher.UIThread.RunJobs();
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
            Dispatcher.UIThread.RunJobs();

            // Expand any collapsed command details cards in RemoteTranscriptItemsPanel so codeBorder stdout is visible
            while (FindFirstButtonByContentContains(remoteWin.RemoteTranscriptItemsPanel, "Show details") is { } showDetailsBtn)
            {
                showDetailsBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
            Dispatcher.UIThread.RunJobs();

            string expandedCmdTranscript = CollectAllVisibleText(remoteWin.RemoteTranscriptItemsPanel);
            const string dedupCanary = "M10_STDOUT_DEDUP_CANARY_9941";
            int canaryOccurrences = 0;
            int searchIdx = 0;
            while ((searchIdx = expandedCmdTranscript.IndexOf(dedupCanary, searchIdx, StringComparison.Ordinal)) >= 0)
            {
                canaryOccurrences++;
                searchIdx += dedupCanary.Length;
            }

            Require(cmdWorkFrames.Any(static f => f.EventName == "command_delta") &&
                    cmdWorkFrames.Any(static f => f.EventName == "completed") &&
                    canaryOccurrences == 1 &&
                    remoteWin.LiveCommandBufferCountForSelfCheck == 0,
                $"RemoteControlWindow command_delta deduplication or eviction failed (hasCommandDelta={cmdWorkFrames.Any(static f => f.EventName == "command_delta")}, canaryOccurrences={canaryOccurrences}, liveBufCount={remoteWin.LiveCommandBufferCountForSelfCheck}, transcript='{expandedCmdTranscript}').");
            m10Passed++;

            // 15d. Strict Zero-Leakage into MainWindow (ThreadList, SearchInput, TasksPopoverButton, and host SQLite stores)
            await win.RefreshThreadListAsync();
            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await win.RefreshWorkSurfaceAsync();
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();

            string hostThreadListText = CollectAllVisibleText(win.ThreadList);
            Require(win.ThreadList.ItemCount == 1 &&
                    hostThreadListText.Contains("Local Host Thread", StringComparison.Ordinal) &&
                    !hostThreadListText.Contains("Ubuntu Remote", StringComparison.Ordinal),
                $"Remote threads leaked into MainWindow.ThreadList (count={win.ThreadList.ItemCount}, text='{hostThreadListText}').");

            string tasksPopoverText = CollectAllVisibleText(win.TasksPopoverListPanel);
            Require(win.SelectedWorkTask is null &&
                    FindAllButtonsByTagPrefix(win.TasksPopoverListPanel, "task-select:").Count == 0 &&
                    tasksPopoverText.Contains("No running or past Work tasks yet", StringComparison.Ordinal) &&
                    Equals(win.TasksPopoverButton.Content, "Tasks"),
                $"Remote Work tasks leaked into MainWindow.TasksPopoverButton or SelectedWorkTask (selectedTask={win.SelectedWorkTask?.Id}, popoverText='{tasksPopoverText}', btnContent='{win.TasksPopoverButton.Content}').");

            win.SearchInput.Text = "Ubuntu Remote";
            Dispatcher.UIThread.RunJobs();
            await win.RefreshThreadListAsync();
            Dispatcher.UIThread.RunJobs();
            Require(win.ThreadList.ItemCount == 0 && win.NoThreads.IsVisible,
                $"Searching 'Ubuntu Remote' in MainWindow.SearchInput matched isolated remote threads (items={win.ThreadList.ItemCount}, noThreadsVis={win.NoThreads.IsVisible})!");

            win.SearchInput.Text = "Encrypted remote reply";
            Dispatcher.UIThread.RunJobs();
            await win.RefreshThreadListAsync();
            Dispatcher.UIThread.RunJobs();
            Require(win.ThreadList.ItemCount == 0,
                "Searching remote assistant reply text in MainWindow.SearchInput matched isolated remote turns!");

            win.SearchInput.Text = "";
            Dispatcher.UIThread.RunJobs();
            await win.RefreshThreadListAsync();
            Dispatcher.UIThread.RunJobs();
            Require(win.ThreadList.ItemCount == 1,
                "Clearing MainWindow.SearchInput did not restore single Local Host Thread.");

            var (hostDbThreads, hostRemoteTitleMatch, hostDbTasks, hostDbCards) = await win.RunInStoresForSelfCheckAsync((chat, ws) =>
            {
                var allHostThreads = chat.ListThreads();
                bool anyRemoteTitle = allHostThreads.Any(static t => t.Title.Contains("Ubuntu Remote", StringComparison.OrdinalIgnoreCase));
                return (allHostThreads.Count, anyRemoteTitle, ws.ListWorkTasks(projM10.Id).Count, ws.ListConversationArtifactCards().Count);
            });
            Require(hostDbThreads == baselineHostDbThreads && !hostRemoteTitleMatch && hostDbTasks == 0 && hostDbCards == 0,
                $"Host SQLite stores contaminated by remote session (threads={hostDbThreads} vs baseline={baselineHostDbThreads}, anyRemoteTitle={hostRemoteTitleMatch}, tasks={hostDbTasks}, cards={hostDbCards}).");
            m10Passed++;
        }
        finally
        {
            App.SetHighContrastTheme(false);
            await win.DisposeStoresForSelfCheckAsync();
        }

        return m10Passed;
    }

    private static async Task<string> SendM10LoopbackTlsJsonAsync(
        int port,
        string method,
        string path,
        string bearerToken,
        string? jsonBody,
        string expectedFingerprint)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        string? actualFp = null;
        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) =>
            {
                if (cert is not null)
                {
                    using var cert2 = cert as X509Certificate2 ?? new X509Certificate2(cert);
                    actualFp = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(cert2.RawDataMemory.Span));
                }
                return string.Equals(actualFp, expectedFingerprint, StringComparison.OrdinalIgnoreCase);
            });

        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }).ConfigureAwait(false);

        byte[] bodyBytes = jsonBody is null ? [] : Utf8NoBom.GetBytes(jsonBody);
        var req = new StringBuilder();
        req.Append($"{method} {path} HTTP/1.1\r\n");
        req.Append($"Host: 127.0.0.1:{port}\r\n");
        req.Append($"Authorization: Bearer {bearerToken}\r\n");
        req.Append("Connection: close\r\n");
        if (bodyBytes.Length > 0)
        {
            req.Append("Content-Type: application/json; charset=utf-8\r\n");
            req.Append($"Content-Length: {bodyBytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n");
        }
        req.Append("\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(req.ToString());
        await ssl.WriteAsync(headerBytes).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
            await ssl.WriteAsync(bodyBytes).ConfigureAwait(false);
        await ssl.FlushAsync().ConfigureAwait(false);

        using var ms = new MemoryStream();
        await ssl.CopyToAsync(ms).ConfigureAwait(false);
        string rawResp = Utf8NoBom.GetString(ms.ToArray());
        int splitIdx = rawResp.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Require(splitIdx > 0, $"Malformed HTTP response from {path}: {rawResp}");
        string statusLine = rawResp[..rawResp.IndexOf("\r\n", StringComparison.Ordinal)];
        Require(statusLine.Contains(" 200 ", StringComparison.Ordinal) || statusLine.Contains(" 201 ", StringComparison.Ordinal),
            $"Expected HTTP 200/201 from {method} {path}, got '{statusLine}': {rawResp[(splitIdx + 4)..]}");
        return rawResp[(splitIdx + 4)..];
    }

    private static async Task<List<(string EventName, string DataJson)>> ReadM10LoopbackTlsSseAsync(
        int port,
        string path,
        string bearerToken,
        string jsonBody,
        string expectedFingerprint)
    {
        return await Task.Run(async () =>
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
            string? actualFp = null;
            await using var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, cert, _, _) =>
                {
                    if (cert is not null)
                    {
                        using var cert2 = cert as X509Certificate2 ?? new X509Certificate2(cert);
                        actualFp = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(cert2.RawDataMemory.Span));
                    }
                    return string.Equals(actualFp, expectedFingerprint, StringComparison.OrdinalIgnoreCase);
                });

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }).ConfigureAwait(false);

            byte[] bodyBytes = Utf8NoBom.GetBytes(jsonBody);
            string reqHeaders =
                $"POST {path} HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"Authorization: Bearer {bearerToken}\r\n" +
                "Accept: text/event-stream\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {bodyBytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n" +
                "Connection: close\r\n\r\n";

            await ssl.WriteAsync(Encoding.ASCII.GetBytes(reqHeaders)).ConfigureAwait(false);
            await ssl.WriteAsync(bodyBytes).ConfigureAwait(false);
            await ssl.FlushAsync().ConfigureAwait(false);

            using var reader = new StreamReader(ssl, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            string? statusLine = await reader.ReadLineAsync().ConfigureAwait(false);
            Require(statusLine is not null && statusLine.Contains(" 200 ", StringComparison.Ordinal),
                $"Expected HTTP 200 SSE stream on {path}, got '{statusLine}'.");

            while (true)
            {
                string? hdr = await reader.ReadLineAsync().ConfigureAwait(false);
                if (string.IsNullOrEmpty(hdr))
                    break;
            }

            var frames = new List<(string EventName, string DataJson)>();
            string currentEvent = "message";
            var dataSb = new StringBuilder();

            while (true)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                    break;
                if (line.Length == 0)
                {
                    if (dataSb.Length > 0)
                    {
                        string payload = dataSb.ToString().TrimEnd('\r', '\n');
                        frames.Add((currentEvent, payload));
                        dataSb.Clear();
                        if (string.Equals(currentEvent, "done", StringComparison.Ordinal))
                            break;
                        currentEvent = "message";
                    }
                    continue;
                }
                if (line.StartsWith(':'))
                    continue;
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    currentEvent = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    dataSb.AppendLine(line["data:".Length..].TrimStart());
                }
            }

            return frames;
        }).ConfigureAwait(false);
    }

    private static async Task VerifyM9VisualCraftAndMarkdownSelectionAsync(
        MainWindow win,
        SelfCheckLoopbackHandler handler,
        ChatConnection conn,
        string? snapshotDir)
    {
        // 1. Concentric segmented pills, zero '● ' prefixes, and hidden PART_SelectedPipe on InspectorTabs
        Button[] allSegmented =
        [
            win.ChatModeButton,
            win.WorkModeButton,
            win.FilesTreeModeButton,
            win.FilesFolderModeButton,
            win.FilesSearchModeButton,
            win.FilesLibraryModeButton,
            win.AutomationInspectElementsTabButton,
            win.AutomationInspectHistoryTabButton
        ];
        foreach (var segBtn in allSegmented)
        {
            string label = segBtn.Content?.ToString() ?? "";
            Require(segBtn.Classes.Contains("segmented") && !label.Contains('●'),
                $"Segmented button '{segBtn.Name}' missing 'segmented' class or contained '●' prefix: '{label}'.");
        }

        _ = await win.SetInspectorDockWidthInUiAsync(440, isOpen: true, activeTab: "files");
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();
        foreach (var tabItem in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win.InspectorTabs).OfType<TabItem>())
        {
            foreach (var border in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tabItem).OfType<Border>())
            {
                if (border.Name == "PART_SelectedPipe")
                {
                    Require(!border.IsVisible,
                        $"InspectorTabs TabItem '{tabItem.Header}' showed competing bottom PART_SelectedPipe bar.");
                }
            }
        }

        // 2. All 12 KittexArtVariant vector motifs, deterministic ChatDialog mapping, Diagnostics icon & Lora tokens
        KittexArtVariant[] allVariants = Enum.GetValues<KittexArtVariant>();
        Require(allVariants.Length == 12, $"Expected 12 KittexArtVariant values, got {allVariants.Length}.");
        var specimenGrid = new WrapPanel { Width = 860, Orientation = Avalonia.Layout.Orientation.Horizontal };
        foreach (KittexArtVariant variant in allVariants)
        {
            var sample = new BlossomSprigAccent { ArtVariant = variant };
            if (variant == KittexArtVariant.SidebarDividerCat)
                sample.Width = 182;
            Require(sample.EffectiveArtVariant == variant &&
                    !sample.IsHitTestVisible &&
                    !sample.Focusable &&
                    AutomationProperties.GetAccessibilityView(sample) == AccessibilityView.Raw,
                $"BlossomSprigAccent '{variant}' violated EffectiveArtVariant or non-interactive raw accessibility contract.");

            specimenGrid.Children.Add(new Border
            {
                Width = 205,
                Height = 112,
                Margin = new Avalonia.Thickness(4),
                Padding = new Avalonia.Thickness(10, 8),
                Background = App.ResolveBrush("Card"),
                BorderBrush = App.ResolveBrush("Rule"),
                BorderThickness = new Avalonia.Thickness(1),
                CornerRadius = new Avalonia.CornerRadius(10),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = variant.ToString(),
                            FontSize = 11,
                            FontWeight = Avalonia.Media.FontWeight.SemiBold,
                            Foreground = App.ResolveBrush("SecondaryInk")
                        },
                        new Border
                        {
                            Height = 72,
                            Child = sample
                        }
                    }
                }
            });
        }
        specimenGrid.Measure(new Size(860, 520));
        specimenGrid.Arrange(new Rect(0, 0, 860, 520));

        Require(KittexBrandAccents.ResolveDialogArtVariant("Connectors, plugins & MCP") == KittexArtVariant.StarJasmineVine &&
                KittexBrandAccents.ResolveDialogArtVariant("Memories") == KittexArtVariant.WildflowerFern &&
                KittexBrandAccents.ResolveDialogArtVariant("Manage connections") == KittexArtVariant.TwinSakuraBuds &&
                KittexBrandAccents.ResolveDialogArtVariant("Create project workspace") == KittexArtVariant.CamelliaBranch &&
                KittexBrandAccents.ResolveDialogArtVariant("Rename conversation") == KittexArtVariant.RosehipCluster,
            "KittexBrandAccents.ResolveDialogArtVariant failed category mapping.");

        var hostPermDlg = win.CreateHostPermissionsDialog(out _, out _, out _, out _, out _);
        Require(hostPermDlg.HeaderArtVariant == KittexArtVariant.RosehipCluster,
            $"Host permissions dialog expected RosehipCluster, got {hostPermDlg.HeaderArtVariant}.");

        Require(ReferenceEquals(KittexIcons.Stethoscope, KittexIcons.Diagnostics) &&
                KittexIcons.Catalog.ContainsKey("Diagnostics") &&
                ReferenceEquals(KittexIcons.GetIcon(win.DiagnosticButton), KittexIcons.Diagnostics) &&
                ReferenceEquals(KittexIcons.GetIcon(win.ExportDiagnosticsMenuButton), KittexIcons.Diagnostics),
            "Diagnostics ECG icon was not wired to DiagnosticButton, ExportDiagnosticsMenuButton, and KittexIcons.Catalog.");

        Require(win.SidebarDividerCatAccent.EffectiveArtVariant == KittexArtVariant.SidebarDividerCat &&
                Math.Abs(win.SidebarDividerCatAccent.Opacity - 1.0) < 0.01 &&
                win.SidebarDividerCatAccent.Bounds.Width >= 200.0 &&
                Math.Abs(win.ThreadHeading.FontSize - 18.5) < 0.01 &&
                win.ThreadHeading.FontWeight == Avalonia.Media.FontWeight.Medium,
            "SidebarDividerCat or ThreadHeading Lora metrics did not match M9 visual contract.");

        // 3. Auto-collapsing CenterLeftMarginVine & CenterRightMarginVine across widths, inspector states & HighContrast
        _ = await win.SetInspectorDockWidthInUiAsync(440, isOpen: false);
        win.ForceLayoutForSelfCheck(1360, 860);
        Require(win.CenterLeftMarginVine.IsVisible && win.CenterRightMarginVine.IsVisible,
            "Margin vines should be visible at 1360x860 when inspector is closed (center = 1096 >= 820).");

        _ = await win.SetInspectorDockWidthInUiAsync(580, isOpen: true, activeTab: "files");
        win.ForceLayoutForSelfCheck(1360, 860);
        Require(!win.CenterLeftMarginVine.IsVisible && !win.CenterRightMarginVine.IsVisible,
            "Margin vines must auto-collapse at 1360x860 when 580 px inspector reduces center below 820 px.");

        win.ForceLayoutForSelfCheck(1920, 1080);
        Require(win.CenterLeftMarginVine.IsVisible && win.CenterRightMarginVine.IsVisible,
            "Margin vines should reappear at 1920x1080 even with 580 px inspector open (center >= 820).");

        _ = await win.SetInspectorDockWidthInUiAsync(440, isOpen: false);
        win.ForceLayoutForSelfCheck(720, 640);
        Require(!win.CenterLeftMarginVine.IsVisible && !win.CenterRightMarginVine.IsVisible,
            "Margin vines must auto-collapse at narrow 720x640 window width (< 960).");

        try
        {
            App.SetHighContrastTheme(true);
            win.ForceLayoutForSelfCheck(1360, 860);
            Require(!win.CenterLeftMarginVine.IsVisible && !win.CenterRightMarginVine.IsVisible,
                "Margin vines must hide in HighContrast theme.");
        }
        finally
        {
            App.SetHighContrastTheme(false);
            win.ForceLayoutForSelfCheck(1360, 860);
        }

        await VerifyM9VisualModesLightWarmDarkAsync(win, snapshotDir);
        await VerifyM9MarkdownNativeLinksAndCrossBlockSelectionAsync(win, handler, conn, specimenGrid, snapshotDir);
    }

    private static async Task VerifyM9VisualModesLightWarmDarkAsync(MainWindow win, string? snapshotDir)
    {
        static double SrgbChannelToLinear(byte channel)
        {
            double c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        static double RelativeLuminance(Avalonia.Media.Color color) =>
            (0.2126 * SrgbChannelToLinear(color.R)) +
            (0.7152 * SrgbChannelToLinear(color.G)) +
            (0.0722 * SrgbChannelToLinear(color.B));

        static double ContrastRatio(Avalonia.Media.Color fg, Avalonia.Media.Color bg)
        {
            double l1 = RelativeLuminance(fg);
            double l2 = RelativeLuminance(bg);
            double lighter = Math.Max(l1, l2);
            double darker = Math.Min(l1, l2);
            return (lighter + 0.05) / (darker + 0.05);
        }

        static Avalonia.Media.Color BrushColor(string key) =>
            (App.ResolveBrush(key) as Avalonia.Media.ISolidColorBrush)?.Color
            ?? throw new InvalidOperationException($"Expected SolidColorBrush for palette key '{key}'.");

        try
        {
            await win.SetVisualModeAsync(KittexVisualMode.Light, persist: true);
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();
            double lightPaperLum = RelativeLuminance(BrushColor("Paper"));
            Require(App.GetCurrentVisualMode() == KittexVisualMode.Light &&
                    lightPaperLum > 0.94 &&
                    ReferenceEquals(KittexIcons.GetIcon(win.VisualModeHeaderButton), KittexIcons.Sun) &&
                    (win.VisualModeRailButton.Content?.ToString() ?? "").Contains("Light", StringComparison.Ordinal),
                $"Light visual mode check failed (lum={lightPaperLum:0.###}).");

            // Switch to Warm mode: tinted low-glare light theme in same palette + WCAG AA >= 4.5:1 contrast + SQLite persistence
            await win.SetVisualModeAsync(KittexVisualMode.Warm, persist: true);
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();

            var warmPaper = BrushColor("Paper");
            var warmSidebar = BrushColor("Sidebar");
            var warmCard = BrushColor("Card");
            double warmPaperLum = RelativeLuminance(warmPaper);
            double warmCardLum = RelativeLuminance(warmCard);
            string? savedWarmPref = await win.RunInStoresForSelfCheckAsync((chat, _) => chat.GetAppPreference(ChatStore.VisualModePreferenceKey));

            Require(App.GetCurrentVisualMode() == KittexVisualMode.Warm &&
                    App.IsWarmVariant(win.ActualThemeVariant) &&
                    savedWarmPref == "warm" &&
                    ReferenceEquals(KittexIcons.GetIcon(win.VisualModeHeaderButton), KittexIcons.WarmGlow) &&
                    (win.VisualModeRailButton.Content?.ToString() ?? "").Contains("Warm", StringComparison.Ordinal) &&
                    warmPaperLum is >= 0.65 and <= 0.84 &&
                    warmCardLum < lightPaperLum - 0.08 &&
                    warmPaper.R > warmPaper.G && warmPaper.G > warmPaper.B,
                $"Warm visual mode did not apply warm low-glare light palette or persist (pref='{savedWarmPref}', paperLum={warmPaperLum:0.###}, cardLum={warmCardLum:0.###}).");

            foreach (string fgKey in new[] { "Ink", "SecondaryInk", "MutedReadableInk", "AccentRose" })
            {
                var fg = BrushColor(fgKey);
                foreach (var (bgName, bg) in new[] { ("Paper", warmPaper), ("Sidebar", warmSidebar), ("Card", warmCard) })
                {
                    double ratio = ContrastRatio(fg, bg);
                    Require(ratio >= 4.5, $"Warm visual mode contrast {fgKey} on {bgName} fell below 4.5:1 ({ratio:0.##}:1).");
                }
            }

            // Verify HighContrast override restores Warm when exited
            App.SetHighContrastTheme(true);
            Dispatcher.UIThread.RunJobs();
            Require(App.IsHighContrastVariant(win.ActualThemeVariant), "HighContrast did not override Warm visual mode.");
            App.SetHighContrastTheme(false);
            Dispatcher.UIThread.RunJobs();
            Require(App.IsWarmVariant(win.ActualThemeVariant) && App.GetCurrentVisualMode() == KittexVisualMode.Warm,
                "Exiting HighContrast did not restore selected Warm visual mode.");

            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
                _ = await win.SetInspectorDockWidthInUiAsync(440, isOpen: false);
                ExportMainWindowSnapshotPng(win, snapshotDir, "m9_theme_warm_1360w_150dpi.png", 1360, 860, 1.5);
            }

            // Switch to Dark mode: nocturnal plum surfaces + warm cream ink + WCAG AA >= 4.5:1 contrast + SQLite persistence
            await win.SetVisualModeAsync(KittexVisualMode.Dark, persist: true);
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();

            var darkPaper = BrushColor("Paper");
            var darkSidebar = BrushColor("Sidebar");
            var darkCard = BrushColor("Card");
            double darkPaperLum = RelativeLuminance(darkPaper);
            string? savedDarkPref = await win.RunInStoresForSelfCheckAsync((chat, _) => chat.GetAppPreference(ChatStore.VisualModePreferenceKey));

            Require(App.GetCurrentVisualMode() == KittexVisualMode.Dark &&
                    App.IsDarkVariant(win.ActualThemeVariant) &&
                    savedDarkPref == "dark" &&
                    ReferenceEquals(KittexIcons.GetIcon(win.VisualModeHeaderButton), KittexIcons.Moon) &&
                    (win.VisualModeRailButton.Content?.ToString() ?? "").Contains("Dark", StringComparison.Ordinal) &&
                    darkPaperLum < 0.04 &&
                    RelativeLuminance(BrushColor("Ink")) > 0.78,
                $"Dark visual mode did not apply nocturnal plum palette or persist (pref='{savedDarkPref}', paperLum={darkPaperLum:0.###}).");

            foreach (string fgKey in new[] { "Ink", "SecondaryInk", "MutedReadableInk", "AccentRose" })
            {
                var fg = BrushColor(fgKey);
                foreach (var (bgName, bg) in new[] { ("Paper", darkPaper), ("Sidebar", darkSidebar), ("Card", darkCard) })
                {
                    double ratio = ContrastRatio(fg, bg);
                    Require(ratio >= 4.5, $"Dark visual mode contrast {fgKey} on {bgName} fell below 4.5:1 ({ratio:0.##}:1).");
                }
            }

            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
                _ = await win.SetInspectorDockWidthInUiAsync(440, isOpen: false);
                ExportMainWindowSnapshotPng(win, snapshotDir, "m9_theme_dark_1360w_150dpi.png", 1360, 860, 1.5);
            }
        }
        finally
        {
            await win.SetVisualModeAsync(KittexVisualMode.Light, persist: true);
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task VerifyM9MarkdownNativeLinksAndCrossBlockSelectionAsync(
        MainWindow win,
        SelfCheckLoopbackHandler handler,
        ChatConnection conn,
        Control specimenGrid,
        string? snapshotDir)
    {
        var hnThread = await win.CreateNewThreadInternalAsync();
        await win.LoadThreadAsync(hnThread);
        await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
        _ = await win.ApplyConnectionSelectionAsync(win.SelectedConnection, conn);
        _ = await win.SetInspectorDockWidthInUiAsync(440, isOpen: false);

        const string hnMarkdown =
            "# Daily Briefing\n\n" +
            "Top 3 Hacker News story titles (from https://news.ycombinator.com):\n\n" +
            "1. **Native Avalonia Typography** — crisp `y`, `g`, `p` descenders in every story.\n" +
            "2. **Concentric Controls** — see [HN Guidelines](https://news.ycombinator.com/newsguidelines.html) for submission rules.\n" +
            "3. **Cross-Block Selection** — highlight prose, code, and tables seamlessly.\n\n" +
            "> Editorial quote preserving warm contrast and continuous selection flow.\n\n" +
            "```csharp\n" +
            "var topStory = \"Descender-safe inline links\";\n" +
            "```\n\n" +
            "| Rank | Story | Status |\n" +
            "| --- | --- | --- |\n" +
            "| 1 | Native Run Links | Verified |\n" +
            "| 2 | Full-Reply Copy | Verified |\n\n" +
            "Trailing paragraph verifying story, typography, and query descenders.";

        string hnEscaped = JsonSerializer.Serialize(hnMarkdown);
        handler.EnqueueSse(
            $"data: {{\"id\":\"cmpl-hn\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{hnEscaped}}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":48,\"completion_tokens\":112}}}}\n\n" +
            "data: [DONE]\n\n");

        win.Composer.Text = "Fetch top 3 Hacker News story titles and summarize.";
        await win.StartReplyAsync(regenerate: false);
        await win.WaitForStreamForSelfCheckAsync();
        win.ScrollChatStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        var hnCard = win.GetRealizedMessageCards().Last(static c => c.IsAssistant);
        var presenter = hnCard.MarkdownPresenter;
        var blocks = presenter.GetSelectableBlocksForSelfCheck();
        Require(blocks.Count >= 4,
            $"Expected >= 4 selectable segments across prose + code + table + prose, got {blocks.Count}.");

        foreach (var tb in blocks)
        {
            string segText = tb.Inlines is { Count: > 0 } inl ? (inl.Text ?? "") : (tb.Text ?? "");
            Require(!segText.Contains('\uFFFC') &&
                    tb.SelectionForegroundBrush is null &&
                    !tb.Focusable &&
                    !tb.IsTabStop &&
                    !tb.ClipToBounds,
                $"MarkdownMessagePresenter child SelectableTextBlock violated invariant (ufffc={segText.Contains('\uFFFC')}, selFg={tb.SelectionForegroundBrush is not null}, focusable={tb.Focusable}, tabStop={tb.IsTabStop}, clip={tb.ClipToBounds}).");
            if (tb.Inlines is { Count: > 0 } inlines)
            {
                Require(!inlines.OfType<Avalonia.Controls.Documents.InlineUIContainer>().Any(),
                    "MarkdownMessagePresenter still emitted an InlineUIContainer!");
            }
        }

        // Contiguous prose coalescing: H1 + intro paragraph + 3 ordered items + blockquote all live in blocks[0]
        string firstProseText = blocks[0].Inlines?.Text ?? blocks[0].Text ?? "";
        Require(firstProseText.Contains("Daily Briefing", StringComparison.Ordinal) &&
                firstProseText.Contains("Top 3 Hacker News story titles (from https://news.ycombinator.com):", StringComparison.Ordinal) &&
                firstProseText.Contains("1. Native Avalonia Typography", StringComparison.Ordinal) &&
                firstProseText.Contains("Editorial quote preserving warm contrast", StringComparison.Ordinal) &&
                blocks[0].Padding.Bottom >= 3.0 &&
                blocks[0].LineHeight >= 24.0,
            $"Contiguous prose coalescing or descender padding failed on blocks[0]: '{firstProseText}'.");

        var renderedLinks = presenter.GetRenderedLinks();
        Require(renderedLinks.Count == 2 &&
                renderedLinks[0].Uri.AbsoluteUri.StartsWith("https://news.ycombinator.com", StringComparison.Ordinal) &&
                firstProseText.Substring(renderedLinks[0].StartChar, renderedLinks[0].EndChar - renderedLinks[0].StartChar) == renderedLinks[0].DisplayLabel,
            "GetRenderedLinks() UTF-16 span did not match exact DisplayLabel in blocks[0].Inlines.Text.");

        // Hit-test < 4 px clean link click vs >= 4 px cross-block drag selection
        var launchedUris = new List<Uri>();
        presenter.ExternalLinkHandler = uri =>
        {
            launchedUris.Add(uri);
            return Task.CompletedTask;
        };

        Rect charRect = blocks[0].TextLayout.HitTestTextPosition(renderedLinks[0].StartChar + 6);
        var seg0Origin = blocks[0].TranslatePoint(default, presenter) ?? default;
        var linkHitPt = new Point(
            seg0Origin.X + blocks[0].Padding.Left + charRect.X + Math.Max(2.0, charRect.Width * 0.5),
            seg0Origin.Y + blocks[0].Padding.Top + charRect.Y + (charRect.Height * 0.5));

        bool cleanClicked = await presenter.SimulatePointerGestureForSelfCheckAsync(
            linkHitPt,
            new Point(linkHitPt.X + 1.5, linkHitPt.Y));
        Require(cleanClicked &&
                launchedUris.Count == 1 &&
                launchedUris[0].Host.Equals("news.ycombinator.com", StringComparison.OrdinalIgnoreCase) &&
                !presenter.HasNonEmptySelection(),
            $"Clean < 4 px click on native Run link failed (clicked={cleanClicked}, count={launchedUris.Count}).");

        double layoutHeightUnselected = blocks[0].TextLayout.Height;
        var lastSeg = blocks[^1];
        var lastOrigin = lastSeg.TranslatePoint(default, presenter) ?? new Point(0, presenter.Bounds.Height - 12);
        var dragEndPt = new Point(lastOrigin.X + 260, lastOrigin.Y + 10);

        bool dragLaunched = await presenter.SimulatePointerGestureForSelfCheckAsync(linkHitPt, dragEndPt);
        double layoutHeightSelected = blocks[0].TextLayout.Height;
        string copiedCrossBlock = await presenter.CopySelectionAsync();
        Require(!dragLaunched &&
                launchedUris.Count == 1 &&
                presenter.HasNonEmptySelection() &&
                Math.Abs(layoutHeightSelected - layoutHeightUnselected) < 1.5 &&
                copiedCrossBlock.Contains("ycombinator.com", StringComparison.Ordinal) &&
                copiedCrossBlock.Contains("var topStory", StringComparison.Ordinal) &&
                copiedCrossBlock.Contains("Native Run Links", StringComparison.Ordinal) &&
                copiedCrossBlock.Contains("Trailing paragraph", StringComparison.Ordinal),
            $"Cross-block drag selection across link + code + table + prose failed: '{copiedCrossBlock}'.");

        if (!string.IsNullOrWhiteSpace(snapshotDir))
        {
            presenter.SelectAcrossSegmentsForSelfCheck(0, 0, blocks.Count - 1, 42);
            ExportMainWindowSnapshotPng(
                win,
                snapshotDir,
                "m9_11_markdown_links_and_crossblock_selection_150dpi.png",
                logicalWidth: 1360,
                logicalHeight: 860,
                dpiScale: 1.5);
        }

        presenter.ClearSelection();
        _ = await win.SetInspectorDockWidthInUiAsync(400, isOpen: true, activeTab: "files");
        win.ForceLayoutForSelfCheck(1360, 860);
        if (!string.IsNullOrWhiteSpace(snapshotDir))
        {
            ExportMainWindowSnapshotPng(
                win,
                snapshotDir,
                "m9_12_sidebar_cat_and_diagnostics_200dpi.png",
                logicalWidth: 1360,
                logicalHeight: 860,
                dpiScale: 2.0);
            ExportControlSpecimenPng(win, specimenGrid, 880, 420, snapshotDir, "m9_13_botanical_feline_12_variants_200dpi.png", 2.0);
        }

        _ = await win.SetInspectorDockWidthInUiAsync(400, isOpen: false);
        win.ForceLayoutForSelfCheck(1360, 860);

        // WorkSurfaceMode.Work cross-block selection & copy parity on the same multi-block reply
        await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
        win.ScrollWorkStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        var workPresenter = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win.WorkStreamItemsPanel)
            .OfType<MarkdownMessagePresenter>()
            .LastOrDefault(static p => p.PlainText.Contains("Daily Briefing", StringComparison.Ordinal));
        Require(workPresenter is not null && workPresenter.SelectableSegmentCount >= 4,
            "WorkSurfaceMode.Work did not realize assistant MarkdownMessagePresenter with >= 4 selectable segments.");
        workPresenter!.SelectAllText();
        string workCopied = await workPresenter.CopySelectionAsync();
        workPresenter.ClearSelection();
        Require(workCopied.Contains("ycombinator.com", StringComparison.Ordinal) &&
                workCopied.Contains("var topStory", StringComparison.Ordinal) &&
                workCopied.Contains("Native Run Links", StringComparison.Ordinal) &&
                workCopied.Contains("Trailing paragraph", StringComparison.Ordinal),
            $"WorkSurfaceMode.Work cross-block selection copy missed expected blocks: '{workCopied}'.");

        await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
        win.ForceLayoutForSelfCheck(1360, 860);

        // In-place recycling, emoji UTF-16 spans, half-glyph link boundaries & right-aligned table hit-test/selection
        var probeStack = new StackPanel { Width = 620, Spacing = 10 };
        var recyclePresenter = new MarkdownMessagePresenter { AllowDefaultBrowserNavigation = false };
        var edgePresenter = new MarkdownMessagePresenter { AllowDefaultBrowserNavigation = false };
        probeStack.Children.Add(recyclePresenter);
        probeStack.Children.Add(edgePresenter);

        object? savedHostContent = win.Content;
        win.Content = probeStack;
        try
        {
            Dispatcher.UIThread.RunJobs();
            const string identicalLinkMd = "See [HN](https://news.ycombinator.com)";
            recyclePresenter.SetMarkdown(identicalLinkMd, isStreaming: false);
            Dispatcher.UIThread.RunJobs();
            recyclePresenter.ResetForRecycle();
            recyclePresenter.SetMarkdown(identicalLinkMd, isStreaming: false);
            win.ForceLayoutForSelfCheck(760, 560);
            Dispatcher.UIThread.RunJobs();

            Require(recyclePresenter.GetRenderedLinks().Count == 1 &&
                    recyclePresenter.SelectableSegmentCount == 1 &&
                    await recyclePresenter.ActivateRenderedLinkAsync(0) &&
                    recyclePresenter.LastActivatedExternalUri?.Host == "news.ycombinator.com",
                "In-place ResetForRecycle() -> SetMarkdown(identical) failed to restore rendered links and selectable segments.");

            var edgeLaunched = new List<Uri>();
            edgePresenter.ExternalLinkHandler = u =>
            {
                edgeLaunched.Add(u);
                return Task.CompletedTask;
            };
            edgePresenter.SetMarkdown(
                "🌸 Emoji lead [1](https://example.com) tail\n\n| Ref |\n| ---: |\n| [HN](https://news.ycombinator.com) |\n| 42,000 |",
                isStreaming: false);
            win.ForceLayoutForSelfCheck(760, 560);
            Dispatcher.UIThread.RunJobs();

            var edgeBlocks = edgePresenter.GetSelectableBlocksForSelfCheck();
            var edgeLinks = edgePresenter.GetRenderedLinks();
            string emojiSegText = edgeBlocks[0].Inlines?.Text ?? "";
            var hnCellTb = edgeBlocks[edgeLinks[1].SegmentIndex];
            string hnCellText = hnCellTb.Inlines?.Text ?? "";
            Require(edgeLinks.Count == 2 &&
                    emojiSegText.Substring(edgeLinks[0].StartChar, edgeLinks[0].EndChar - edgeLinks[0].StartChar) == "1" &&
                    hnCellText.Substring(edgeLinks[1].StartChar, edgeLinks[1].EndChar - edgeLinks[1].StartChar) == "HN",
                "Emoji surrogate-pair or table link UTF-16 StartChar..EndChar offsets drifted.");

            static Rect GetGlyphSpanRect(SelectableTextBlock block, int start, int length)
            {
                Rect r = block.TextLayout.HitTestTextRange(start, length).FirstOrDefault();
                if (r.Width > 0.2 && r.Height > 0.2)
                    return r;
                Rect c0 = block.TextLayout.HitTestTextPosition(start);
                Rect c1 = block.TextLayout.HitTestTextPosition(start + length);
                double left = Math.Min(c0.X, c1.X);
                double width = Math.Max(3.0, Math.Abs(c1.X - c0.X));
                double height = Math.Max(12.0, c0.Height);
                return new Rect(left, c0.Y, width, height);
            }

            // Half-glyph mid-line link boundary: right half of '1' activates; right half of preceding space does NOT
            Point seg0Pt = edgeBlocks[0].TranslatePoint(default, edgePresenter) ?? default;
            Rect oneGlyph = GetGlyphSpanRect(edgeBlocks[0], edgeLinks[0].StartChar, 1);
            Point oneRightHalf = new(
                seg0Pt.X + edgeBlocks[0].Padding.Left + oneGlyph.X + (oneGlyph.Width * 0.75),
                seg0Pt.Y + edgeBlocks[0].Padding.Top + oneGlyph.Y + (oneGlyph.Height * 0.5));
            bool oneActivated = await edgePresenter.SimulatePointerGestureForSelfCheckAsync(oneRightHalf, oneRightHalf);
            Require(oneActivated && edgeLaunched.Count == 1 && edgeLaunched[0].Host == "example.com",
                $"Clicking right half of single-character mid-line link [1] failed to activate (glyph={oneGlyph}, pt={oneRightHalf}).");

            Rect spaceGlyph = GetGlyphSpanRect(edgeBlocks[0], edgeLinks[0].StartChar - 1, 1);
            Point spaceRightHalf = new(
                seg0Pt.X + edgeBlocks[0].Padding.Left + spaceGlyph.X + (spaceGlyph.Width * 0.75),
                seg0Pt.Y + edgeBlocks[0].Padding.Top + spaceGlyph.Y + (spaceGlyph.Height * 0.5));
            bool spaceActivated = await edgePresenter.SimulatePointerGestureForSelfCheckAsync(spaceRightHalf, spaceRightHalf);
            Require(!spaceActivated && edgeLaunched.Count == 1,
                $"Clicking right half of space preceding [1] falsely triggered link launch (glyph={spaceGlyph}, pt={spaceRightHalf}).");

            // Right-aligned table cell (| ---: |) link click & '42,000' drag selection
            Rect hnGlyph = GetGlyphSpanRect(hnCellTb, edgeLinks[1].StartChar, edgeLinks[1].EndChar - edgeLinks[1].StartChar);
            Point hnOrigin = hnCellTb.TranslatePoint(default, edgePresenter) ?? default;
            Point hnRightAlignedPt = new(
                hnOrigin.X + hnCellTb.Padding.Left + hnGlyph.X + (hnGlyph.Width * 0.6),
                hnOrigin.Y + hnCellTb.Padding.Top + hnGlyph.Y + (hnGlyph.Height * 0.5));
            bool hnTableClicked = await edgePresenter.SimulatePointerGestureForSelfCheckAsync(hnRightAlignedPt, hnRightAlignedPt);
            Require(hnTableClicked && edgeLaunched.Count == 2 && edgeLaunched[1].Host == "news.ycombinator.com",
                $"Right-aligned table cell [HN] link click failed to hit-test and launch (glyph={hnGlyph}, pt={hnRightAlignedPt}).");

            var numCellTb = edgeBlocks.FirstOrDefault(static b => (b.Inlines?.Text ?? b.Text ?? "").Contains("42,000", StringComparison.Ordinal))
                            ?? throw new InvalidOperationException("Missing '42,000' right-aligned table cell.");
            string numText = numCellTb.Inlines?.Text ?? numCellTb.Text ?? "42,000";
            Rect numRangeRect = GetGlyphSpanRect(numCellTb, 0, numText.Length);
            Point numOrigin = numCellTb.TranslatePoint(default, edgePresenter) ?? default;
            Point drag42Start = new(numOrigin.X + numCellTb.Padding.Left + numRangeRect.X + 0.5, numOrigin.Y + numCellTb.Padding.Top + numRangeRect.Y + (numRangeRect.Height * 0.5));
            Point drag42End = new(numOrigin.X + numCellTb.Padding.Left + numRangeRect.Right + 2.0, numOrigin.Y + numCellTb.Padding.Top + numRangeRect.Y + (numRangeRect.Height * 0.5));
            bool drag42Launched = await edgePresenter.SimulatePointerGestureForSelfCheckAsync(drag42Start, drag42End);
            Require(!drag42Launched && edgePresenter.GetSelectedText() == "42,000",
                $"Right-aligned table cell drag selection expected '42,000', got '{edgePresenter.GetSelectedText()}'.");

            edgePresenter.SelectAcrossSegmentsForSelfCheck(0, 0, 0, 2);
            Require(await edgePresenter.CopySelectionAsync() == "🌸", "Emoji surrogate-pair selection failed.");
            edgePresenter.ClearSelection();
        }
        finally
        {
            probeStack.Children.Clear();
            win.Content = savedHostContent;
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void ExportControlSpecimenPng(
        MainWindow hostWin,
        Control content,
        int logicalWidth,
        int logicalHeight,
        string snapshotDir,
        string fileName,
        double dpiScale)
    {
        var frame = new Border
        {
            Width = logicalWidth,
            Height = logicalHeight,
            Padding = new Avalonia.Thickness(10),
            Background = App.ResolveBrush("Paper"),
            Child = content
        };
        object? savedContent = hostWin.Content;
        hostWin.Content = frame;
        try
        {
            Dispatcher.UIThread.RunJobs();
            frame.Measure(new Size(logicalWidth, logicalHeight));
            frame.Arrange(new Rect(0, 0, logicalWidth, logicalHeight));
            Dispatcher.UIThread.RunJobs();
            using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new Avalonia.PixelSize((int)Math.Round(logicalWidth * dpiScale), (int)Math.Round(logicalHeight * dpiScale)),
                new Avalonia.Vector(96.0 * dpiScale, 96.0 * dpiScale));
            rtb.Render(frame);
            File.WriteAllBytes(Path.Combine(snapshotDir, fileName), EncodeRenderTargetBitmapToPng(rtb));
        }
        finally
        {
            hostWin.Content = savedContent;
            frame.Child = null;
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task VerifyKeyboardNavigationAndFocusRestorationAsync(
        MainWindow win,
        ArtifactPreviewModel pdfModel,
        byte[] automationPng)
    {
        bool wasShown = win.IsVisible;
        var prevPosition = win.Position;
        bool prevShowInTaskbar = win.ShowInTaskbar;
        bool prevShowActivated = win.ShowActivated;
        var prevStartupLoc = win.WindowStartupLocation;
        try
        {
            win.ShowInTaskbar = false;
            win.ShowActivated = false;
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Position = new PixelPoint(-24000, -24000);
            if (!wasShown)
            {
                win.Show();
                Dispatcher.UIThread.RunJobs();
            }

            await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            _ = await win.SetInspectorDockWidthInUiAsync(500, isOpen: false);
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();

            // 1. Tab & Shift+Tab keyboard traversal across composer controls
            win.ComposerPlusButton.Focus();
            Dispatcher.UIThread.RunJobs();
            Require(ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.ComposerPlusButton),
                "ComposerPlusButton did not accept keyboard focus.");

            win.ComposerPlusButton.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Tab,
                KeyModifiers = Avalonia.Input.KeyModifiers.None
            });
            Dispatcher.UIThread.RunJobs();
            var focusedAfterTab = win.FocusManager?.GetFocusedElement() as Avalonia.Input.InputElement;
            Require(focusedAfterTab is not null && !ReferenceEquals(focusedAfterTab, win.ComposerPlusButton),
                $"Tab key did not advance focus from ComposerPlusButton (focused={focusedAfterTab}).");

            focusedAfterTab!.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Tab,
                KeyModifiers = Avalonia.Input.KeyModifiers.Shift
            });
            Dispatcher.UIThread.RunJobs();
            Require(ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.ComposerPlusButton),
                $"Shift+Tab did not return focus to ComposerPlusButton (focused={win.FocusManager?.GetFocusedElement()}).");

            // 2. Modal ChatDialog Tab traversal + deterministic focus restoration to invoking button
            win.ConnectionButton.Focus();
            Dispatcher.UIThread.RunJobs();
            Require(ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.ConnectionButton),
                "ConnectionButton did not accept focus before opening ChatDialog.");

            var focusModal = new ChatDialog("Keyboard Focus Restoration", width: 420)
            {
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = new PixelPoint(-24000, -24000)
            };
            var modalInput = new TextBox { Text = "Initial value" };
            focusModal.AddField("Setting", modalInput);
            focusModal.AddCancel();
            focusModal.AddButton("Confirm", primary: true);
            bool modalTabMovedFocus = false;
            focusModal.Opened += (_, _) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    modalInput.Focus();
                    Dispatcher.UIThread.RunJobs();
                    modalInput.RaiseEvent(new Avalonia.Input.KeyEventArgs
                    {
                        RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                        Key = Avalonia.Input.Key.Tab,
                        KeyModifiers = Avalonia.Input.KeyModifiers.None
                    });
                    Dispatcher.UIThread.RunJobs();
                    modalTabMovedFocus = !ReferenceEquals(focusModal.FocusManager?.GetFocusedElement(), modalInput);
                    focusModal.Close();
                }, DispatcherPriority.Background);
            };
            await focusModal.ShowDialog(win);
            Dispatcher.UIThread.RunJobs();
            Require(modalTabMovedFocus &&
                    ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.ConnectionButton),
                $"Closing ChatDialog did not restore focus to ConnectionButton (tabMoved={modalTabMovedFocus}, focused={win.FocusManager?.GetFocusedElement()}).");

            // 3. ThreadOverflowButton flyout non-tautological focus restoration (start from Composer -> open flyout -> focus RenameButton -> Hide -> ThreadOverflowButton)
            var overflowFlyout = win.ThreadOverflowFlyout
                ?? throw new InvalidOperationException("ThreadOverflowFlyout was null.");
            win.Composer.Focus();
            Dispatcher.UIThread.RunJobs();
            overflowFlyout.ShowAt(win.ThreadOverflowButton);
            Dispatcher.UIThread.RunJobs();
            win.RenameButton.Focus();
            Dispatcher.UIThread.RunJobs();
            overflowFlyout.Hide();
            Dispatcher.UIThread.RunJobs();
            Require(ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.ThreadOverflowButton),
                $"Closing ThreadOverflowFlyout did not restore focus to ThreadOverflowButton (focused={win.FocusManager?.GetFocusedElement()}).");

            // 4. TasksPopoverButton flyout non-tautological focus restoration
            var tasksFlyoutBase = win.TasksPopoverFlyout
                ?? throw new InvalidOperationException("TasksPopoverFlyout was null.");
            win.Composer.Focus();
            Dispatcher.UIThread.RunJobs();
            tasksFlyoutBase.ShowAt(win.TasksPopoverButton);
            Dispatcher.UIThread.RunJobs();
            if (tasksFlyoutBase is Flyout tasksFlyout &&
                FindFirstFocusableButton(tasksFlyout.Content as Avalonia.LogicalTree.ILogical) is { } taskFlyoutBtn)
            {
                taskFlyoutBtn.Focus();
                Dispatcher.UIThread.RunJobs();
            }
            tasksFlyoutBase.Hide();
            Dispatcher.UIThread.RunJobs();
            Require(ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.TasksPopoverButton),
                $"Closing TasksPopoverFlyout did not restore focus to TasksPopoverButton (focused={win.FocusManager?.GetFocusedElement()}).");

            // 5. ComposerPlusButton flyout non-tautological focus restoration
            var plusFlyout = win.ComposerPlusFlyout
                ?? throw new InvalidOperationException("ComposerPlusFlyout was null.");
            win.Composer.Focus();
            Dispatcher.UIThread.RunJobs();
            plusFlyout.ShowAt(win.ComposerPlusButton);
            Dispatcher.UIThread.RunJobs();
            win.PlusOutboundPreviewButton.Focus();
            Dispatcher.UIThread.RunJobs();
            plusFlyout.Hide();
            Dispatcher.UIThread.RunJobs();
            Require(ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.ComposerPlusButton),
                $"Closing ComposerPlusFlyout did not restore focus to ComposerPlusButton (focused={win.FocusManager?.GetFocusedElement()}).");

            // 6. DocumentPreview Edit drawer ('DocPreviewEditToggleButton' -> '×' close -> 'DocPreviewEditToggleButton')
            _ = await win.SetInspectorDockWidthInUiAsync(520, isOpen: true, activeTab: "preview");
            win.ShowDocumentPreviewSurfaceOnUi();
            win.ApplyPreviewModelForSelfCheck(pdfModel, provenance: "Workspace · architecture-overview.pdf");
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();

            win.DocPreviewEditToggleButton.Focus();
            Dispatcher.UIThread.RunJobs();
            win.DocPreviewEditToggleButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();
            Require(win.DocPreviewEditDrawer.IsVisible, "DocPreviewEditDrawer did not open on Edit toggle click.");

            var docDrawerCloseBtn = FindFirstButtonByContentContains(win.DocPreviewEditDrawer, "×")
                ?? throw new InvalidOperationException("DocPreviewEditDrawer close '×' button not found.");
            docDrawerCloseBtn.Focus();
            Dispatcher.UIThread.RunJobs();
            docDrawerCloseBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(!win.DocPreviewEditDrawer.IsVisible &&
                    ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.DocPreviewEditToggleButton),
                $"Closing DocPreviewEditDrawer via '×' did not restore focus to DocPreviewEditToggleButton (focused={win.FocusManager?.GetFocusedElement()}).");

            // 7. AutomationPreview Inspect drawer ('AutomationPreviewInspectToggleButton' -> '×' close -> 'AutomationPreviewInspectToggleButton')
            win.ShowAutomationPreviewSurfaceOnUi();
            win.SetAutomationSnapshotBytesForSelfCheck(automationPng);
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();

            win.AutomationPreviewInspectToggleButton.Focus();
            Dispatcher.UIThread.RunJobs();
            win.AutomationPreviewInspectToggleButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            win.ForceLayoutForSelfCheck(1360, 860);
            Dispatcher.UIThread.RunJobs();
            Require(win.AutomationPreviewInspectBox.IsVisible, "AutomationPreviewInspectBox did not open on Inspect toggle click.");

            var autoDrawerCloseBtn = FindFirstButtonByContentContains(win.AutomationPreviewInspectBox, "×")
                ?? throw new InvalidOperationException("AutomationPreviewInspectBox close '×' button not found.");
            autoDrawerCloseBtn.Focus();
            Dispatcher.UIThread.RunJobs();
            autoDrawerCloseBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(!win.AutomationPreviewInspectBox.IsVisible &&
                    ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.AutomationPreviewInspectToggleButton),
                $"Closing AutomationPreviewInspectBox via '×' did not restore focus to AutomationPreviewInspectToggleButton (focused={win.FocusManager?.GetFocusedElement()}).");

            // 8. WorkspaceInspectorPane close button ('Close workspace inspector' -> 'WorkspaceHeaderButton')
            var inspectorCloseBtn = FindFirstButtonByAutomationName(win.WorkspaceInspectorPane, "Close workspace inspector")
                                    ?? FindFirstButtonByContentContains(win.WorkspaceInspectorPane, "×")
                                    ?? throw new InvalidOperationException("WorkspaceInspectorPane close button not found.");
            inspectorCloseBtn.Focus();
            Dispatcher.UIThread.RunJobs();
            await win.ToggleWorkspaceInspectorAsync();
            Dispatcher.UIThread.RunJobs();
            Require(!win.WorkspaceInspectorPane.IsVisible &&
                    ReferenceEquals(win.FocusManager?.GetFocusedElement(), win.WorkspaceHeaderButton),
                $"Closing WorkspaceInspectorPane did not restore focus to WorkspaceHeaderButton (focused={win.FocusManager?.GetFocusedElement()}).");
        }
        finally
        {
            if (!wasShown && win.IsVisible)
            {
                win.Hide();
                Dispatcher.UIThread.RunJobs();
            }
            win.WindowStartupLocation = prevStartupLoc;
            win.Position = prevPosition;
            win.ShowInTaskbar = prevShowInTaskbar;
            win.ShowActivated = prevShowActivated;
        }
    }

    private static async Task Verify10kActiveStreamingAndRecyclingRegressionsAsync(
        MainWindow win,
        SelfCheckLoopbackHandler handler,
        ChatConnection perfConn,
        string runDir)
    {
        // A. Challenger Defect 4: 800-level nested blockquote & 200-level nested list without StackOverflow or 0-width collapse
        var nestedListBuilder = new StringBuilder();
        for (int depth = 0; depth < 200; depth++)
        {
            nestedListBuilder.Append(' ', depth * 2).Append("- Nested level ").Append(depth).Append('\n');
        }
        nestedListBuilder.Append(' ', 200 * 2).Append("- Surviving deep list leaf");
        string deepMd = new string('>', 800) + " Surviving deep quote\n\n" + nestedListBuilder;

        var deepPresenter = new MarkdownMessagePresenter();
        deepPresenter.SetMarkdown(deepMd, isStreaming: false);
        deepPresenter.Measure(new Size(760, 600));
        deepPresenter.Arrange(new Rect(0, 0, 760, 600));
        Require(deepPresenter.PlainText.Contains("Surviving deep quote", StringComparison.Ordinal) &&
                deepPresenter.PlainText.Contains("Surviving deep list leaf", StringComparison.Ordinal) &&
                deepPresenter.Bounds.Width > 120.0,
            $"Deeply nested 800-quote / 200-list Markdown failed to render or collapsed to zero width (bounds={deepPresenter.Bounds}).");

        // Challenger Shard 2 fence + trailing 800-quote check: fenced code block must preserve 28 leading spaces & 27 '>' chars verbatim while trailing 800-quote renders formatted Markdown
        string mixedFenceAndDeepQuoteMd =
            "`config.yaml`:\n\n```\n                            - deep_yaml_item: 1\n>>>>>>>>>>>>>>>>>>>>>>>>>>>\n```\n\n" +
            new string('>', 800) + " Formatted **bold** quote";
        var mixedPresenter = new MarkdownMessagePresenter();
        mixedPresenter.SetMarkdown(mixedFenceAndDeepQuoteMd, isStreaming: false);
        mixedPresenter.FlushPendingRender();
        string mixedBlocksVisibleText = CollectAllVisibleText(mixedPresenter.BlocksPanel);
        string mixedPlainText = mixedPresenter.PlainText;
        Require(mixedBlocksVisibleText.Contains("                            - deep_yaml_item: 1", StringComparison.Ordinal) &&
                mixedBlocksVisibleText.Contains(new string('>', 27), StringComparison.Ordinal) &&
                mixedPlainText.Contains("Formatted bold quote", StringComparison.Ordinal) &&
                !mixedPlainText.Contains("**bold**", StringComparison.Ordinal),
            $"Mixed fenced YAML/quotes + 800-deep quote corrupted fenced indentation/quotes or fell back to raw Markdown (blocks='{mixedBlocksVisibleText}', plain='{mixedPlainText}').");

        // B. Challenger Defect 6: Parenthesized & CommonMark angle-bracket / padded / balanced-paren sandbox:/attachment:/mnt/data URIs
        const string trickySandboxMd =
            "See (sandbox:/mnt/data/report.pdf), (sandbox:chart.png), (attachment:slides.pptx), " +
            "[Doc](<sandbox:/mnt/data/Q4 Report.docx>), [Trim]( sandbox:/mnt/data/a.pdf ), and [Paren](sandbox:/mnt/data/v(1).pdf).";
        var sandboxTurn = new ChatTurn(
            Id: "turn-sandbox-audit",
            Role: "assistant",
            Text: trickySandboxMd,
            ConnectionId: perfConn.Id,
            Model: perfConn.Model,
            Status: "complete",
            Provider: perfConn.Provider,
            ConnectionName: perfConn.DisplayName);
        var sandboxCard = new MessageCard(sandboxTurn, _ => Task.CompletedTask);
        string cleanCopyText = sandboxCard.CleanMarkdownText;
        string displayedCardText = sandboxCard.DisplayedBodyText;
        Require(!cleanCopyText.Contains("sandbox:", StringComparison.OrdinalIgnoreCase) &&
                !cleanCopyText.Contains("attachment:", StringComparison.OrdinalIgnoreCase) &&
                !cleanCopyText.Contains("/mnt/data/", StringComparison.OrdinalIgnoreCase) &&
                !displayedCardText.Contains("sandbox:", StringComparison.OrdinalIgnoreCase) &&
                !displayedCardText.Contains("attachment:", StringComparison.OrdinalIgnoreCase) &&
                !displayedCardText.Contains("/mnt/data/", StringComparison.OrdinalIgnoreCase),
            $"Dead sandbox:/attachment:/mnt/data URI leaked into CleanMarkdownText ('{cleanCopyText}') or DisplayedBodyText ('{displayedCardText}').");

        // C. Challenger Defect 7: VirtualizedStreamPanel height-shrink viewport fill + offscreen expand height refresh + detached MarkdownMessagePresenter state
        var shrinkPanel = new VirtualizedStreamPanel();
        var shrinkEntries = Enumerable.Range(0, 20)
            .Select(i => new VirtualStreamEntry(
                Key: $"art-collapse-{i}",
                PoolKey: "shrink-card",
                EstimatedHeight: 840.0,
                CreateControl: static () => new Border { Height = 92.0 }))
            .ToArray();
        shrinkPanel.SetVirtualizedItems(shrinkEntries, scrollToEnd: false);
        shrinkPanel.Measure(new Size(900, 1080));
        shrinkPanel.Arrange(new Rect(0, 0, 900, 1080));
        Require(shrinkPanel.RealizedCount >= 10,
            $"VirtualizedStreamPanel under-realized viewport when 840 px estimates shrank to 92 px (realized={shrinkPanel.RealizedCount}, expected >= 10).");

        double extentBeforeOffscreenExpand = shrinkPanel.Extent.Height;
        var expandedEntries = shrinkEntries.ToArray();
        expandedEntries[19] = expandedEntries[19] with { EstimatedHeight = 1240.0 };
        shrinkPanel.SetVirtualizedItems(expandedEntries, scrollToEnd: false);
        shrinkPanel.Measure(new Size(900, 1080));
        Require(shrinkPanel.Extent.Height > extentBeforeOffscreenExpand + 250.0,
            $"VirtualizedStreamPanel retained stale cached height for offscreen toggled entry (before={extentBeforeOffscreenExpand:0.#}, after={shrinkPanel.Extent.Height:0.#}).");

        var detachHost = new StackPanel();
        var savedWinContent = win.Content;
        var detachPresenter = new MarkdownMessagePresenter
        {
            CopyCodeHandler = static _ => Task.CompletedTask
        };
        detachPresenter.SetMarkdown("```csharp\nvar token = 42;\n```", isStreaming: false);
        win.Content = detachHost;
        try
        {
            detachHost.Children.Add(detachPresenter);
            Dispatcher.UIThread.RunJobs();
            var copyBtnBefore = FindFirstButtonByContentContains(detachPresenter, "Copy code")
                ?? throw new InvalidOperationException("Missing Copy code button on detachPresenter.");
            copyBtnBefore.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(FindFirstButtonByContentContains(detachPresenter, "Copied") is not null,
                "Clicking Copy code did not enter 'Copied' feedback state.");

            // Detach while 'Copied' feedback timer is active -> re-attach must reset button to 'Copy code'
            detachHost.Children.Remove(detachPresenter);
            Dispatcher.UIThread.RunJobs();
            detachHost.Children.Add(detachPresenter);
            Dispatcher.UIThread.RunJobs();
            Require(FindFirstButtonByContentContains(detachPresenter, "Copied") is null &&
                    FindFirstButtonByContentContains(detachPresenter, "Copy code") is not null,
                "Detaching MarkdownMessagePresenter left Copy code button stuck in 'Copied' state.");

            // Queue a coalesced streaming tail (< 16 ms), detach before timer fires, then re-attach -> must flush into BlocksPanel
            detachPresenter.SetMarkdown("First streaming chunk.", isStreaming: true);
            detachPresenter.SetMarkdown("First streaming chunk. Pending coalesced tail flushed on attach.", isStreaming: true);
            detachHost.Children.Remove(detachPresenter);
            Dispatcher.UIThread.RunJobs();
            detachHost.Children.Add(detachPresenter);
            Dispatcher.UIThread.RunJobs();
            string attachedBlocksText = CollectAllVisibleText(detachPresenter.BlocksPanel);
            Require(attachedBlocksText.Contains("Pending coalesced tail flushed on attach.", StringComparison.Ordinal),
                $"Re-attaching MarkdownMessagePresenter did not flush pending streaming Markdown into BlocksPanel: '{attachedBlocksText}'.");
        }
        finally
        {
            detachHost.Children.Clear();
            win.Content = savedWinContent;
            Dispatcher.UIThread.RunJobs();
        }

        // D. Challenger Defect 1: ExplorerList 250-file virtualized scroll recycling ('file_249.txt' visible TextBlock)
        string wsRecycleDir = Path.Combine(runDir, "ws-explorer-250");
        Directory.CreateDirectory(Path.Combine(wsRecycleDir, "000_subdir"));
        for (int i = 0; i < 250; i++)
        {
            File.WriteAllText(Path.Combine(wsRecycleDir, $"file_{i:D3}.txt"), $"Payload {i}", Utf8NoBom);
        }

        _ = await win.CreateAndActivateProjectAsync("Explorer 250 Recycle Audit", wsRecycleDir, "");
        _ = await win.ApplyConnectionSelectionAsync(win.SelectedConnection, perfConn);
        _ = await win.SetInspectorDockWidthInUiAsync(460, isOpen: true, activeTab: "explorer");
        var waitExplorerSw = Stopwatch.StartNew();
        while (win.CurrentExplorerEntries.Count < 251 && waitExplorerSw.ElapsedMilliseconds < 3000)
        {
            await Task.Delay(15);
            Dispatcher.UIThread.RunJobs();
        }
        Require(win.CurrentExplorerEntries.Count >= 251,
            $"Expected 251 entries (1 dir + 250 files) in ExplorerList, got {win.CurrentExplorerEntries.Count}.");

        win.ForceLayoutForSelfCheck(1360, 640);
        Dispatcher.UIThread.RunJobs();
        var targetEntry249 = win.CurrentExplorerEntries.First(static e => e.Name == "file_249.txt");
        win.ExplorerList.ScrollIntoView(targetEntry249);
        win.ForceLayoutForSelfCheck(1360, 640);
        Dispatcher.UIThread.RunJobs();
        if (Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win.ExplorerList).OfType<ScrollViewer>().FirstOrDefault() is { } expSv)
        {
            expSv.Offset = new Vector(0, Math.Max(0, expSv.Extent.Height - expSv.Viewport.Height));
            win.ForceLayoutForSelfCheck(1360, 640);
            Dispatcher.UIThread.RunJobs();
        }

        var realizedItem249 = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win.ExplorerList)
            .OfType<ListBoxItem>()
            .FirstOrDefault(static item => item.DataContext is ExplorerEntry { Name: "file_249.txt" });
        string item249Text = realizedItem249 is not null ? CollectAllVisibleText(realizedItem249) : "";
        Require(realizedItem249 is not null &&
                item249Text.Contains("file_249.txt", StringComparison.Ordinal) &&
                !item249Text.Contains("file_000.txt", StringComparison.Ordinal) &&
                !item249Text.Contains("000_subdir", StringComparison.Ordinal),
            $"ExplorerList virtualized recycling displayed stale filename for file_249.txt: '{item249Text}'.");

        _ = await win.SetInspectorDockWidthInUiAsync(460, isOpen: false);
        win.ForceLayoutForSelfCheck(1360, 860);

        // E. Challenger Defect 2: Chat mid-stream scroll to Offset.Y == 0 without corrupting upper turns or Regenerate visibility
        var scrollRaceThread = await win.CreateNewThreadInternalAsync();
        int seeded200 = await win.RunInStoresForSelfCheckAsync((chat, _) => chat.SeedSyntheticTurns(scrollRaceThread.Id, 200, perfConn));
        Require(seeded200 == 200, $"Expected 200 seeded turns for scroll-race check, got {seeded200}.");
        await win.LoadThreadAsync(scrollRaceThread);
        await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
        win.SetChatScrollOffsetY(0);
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        var topSnapshotBefore = win.GetRealizedMessageCards()
            .Take(6)
            .Select(static c => (c.TurnId, Text: c.DisplayedBodyText, c.IsAssistant))
            .ToArray();
        Require(topSnapshotBefore.Length >= 4, "Expected >= 4 realized cards at Offset.Y == 0 before mid-stream scroll test.");

        win.ScrollChatStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        var raceFrames = Enumerable.Range(0, 10)
            .Select(i => i < 9
                ? $"data: {{\"id\":\"cmpl-race\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"MidStreamLeakGuard_{i:D2} \"}}}}]}}\n\n"
                : "data: {\"id\":\"cmpl-race\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"MidStreamLeakGuard_DONE\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":20}}\n\ndata: [DONE]\n\n")
            .ToArray();
        int raceEmittedCount = 0;
        handler.EnqueuePacedSse(raceFrames, delayMs: 16, onFrameEmitted: _ => Interlocked.Increment(ref raceEmittedCount));

        win.Composer.Text = "Stream while user scrolls to Offset.Y == 0";
        await win.StartReplyAsync(regenerate: false);

        var waitStartSw = Stopwatch.StartNew();
        while (Volatile.Read(ref raceEmittedCount) < 1 && waitStartSw.ElapsedMilliseconds < 1500)
        {
            await Task.Delay(4);
            Dispatcher.UIThread.RunJobs();
        }

        // Scroll immediately to top while remaining SSE frames stream & 16 ms renderTimer ticks!
        win.SetChatScrollOffsetY(0);
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        await win.WaitForStreamForSelfCheckAsync();
        win.SetChatScrollOffsetY(0);
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        var topCardsAfter = win.GetRealizedMessageCards();
        foreach (var (expectedTurnId, expectedText, _) in topSnapshotBefore)
        {
            var matchingTop = topCardsAfter.FirstOrDefault(c => c.TurnId == expectedTurnId);
            Require(matchingTop is not null &&
                    string.Equals(matchingTop.DisplayedBodyText, expectedText, StringComparison.Ordinal) &&
                    !matchingTop.DisplayedBodyText.Contains("MidStreamLeakGuard", StringComparison.Ordinal) &&
                    !matchingTop.RegenerateButton.IsVisible,
                $"Mid-stream scroll to Offset.Y==0 corrupted historical turn '{expectedTurnId}' ('{matchingTop?.DisplayedBodyText}', regenVis={matchingTop?.RegenerateButton.IsVisible}).");
        }

        win.ScrollChatStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();
        var completedBottomCard = win.GetRealizedMessageCards().Last(static c => c.IsAssistant);
        Require(completedBottomCard.DisplayedBodyText.Contains("MidStreamLeakGuard_DONE", StringComparison.Ordinal) &&
                completedBottomCard.RegenerateButton.IsVisible,
            "Bottom completed assistant card after mid-stream scroll-to-top lacked final text or Regenerate button.");

        // F. m9-latency: Seed 10,000-message thread & verify ~60 Hz active streaming delta-to-paint + scroll + composer input across BOTH Chat and Work (realized < 120, p95 <= 50 ms)
        var thread10k = await win.CreateNewThreadInternalAsync();
        int seeded10k = await win.RunInStoresForSelfCheckAsync((chat, _) => chat.SeedSyntheticTurns(thread10k.Id, 10_000, perfConn));
        Require(seeded10k == 10_000, $"Expected SeedSyntheticTurns to insert 10,000 turns, got {seeded10k}.");
        await win.LoadThreadAsync(thread10k);

        // F1. 10,000-message Chat mode ~60 Hz delta-to-paint + composer input + mid-stream scroll
        await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Chat);
        win.ScrollChatStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();
        Require(win.ChatStreamItemCount == 10_000 &&
                win.GetRealizedChatContainerCount() is > 0 and < 120,
            $"10,000-turn Chat stream violated container virtualization bound (items={win.ChatStreamItemCount}, realized={win.GetRealizedChatContainerCount()}).");

        const int streamFrameCount = 20;
        var chatEmitTs = new long[streamFrameCount];
        var chatPainted = new bool[streamFrameCount];
        var chatDeltaPaintMs = new List<double>(streamFrameCount);
        var chatComposerInputMs = new List<double>(12);

        string[] chat10kFrames = Enumerable.Range(0, streamFrameCount)
            .Select(k => k < streamFrameCount - 1
                ? $"data: {{\"id\":\"cmpl-10k-chat\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"Chat10kDelta_{k:D2} \"}}}}]}}\n\n"
                : "data: {\"id\":\"cmpl-10k-chat\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Chat10kDelta_19_END\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":40}}\n\ndata: [DONE]\n\n")
            .ToArray();
        handler.EnqueuePacedSse(
            chat10kFrames,
            delayMs: 16,
            onFrameEmitted: k => Volatile.Write(ref chatEmitTs[k], Stopwatch.GetTimestamp()),
            initialDelayMs: 55);

        win.Composer.Text = "Verify 10,000-turn Chat ~60 Hz coalesced delta-to-paint latency.";
        await win.StartReplyAsync(regenerate: false);

        bool didChat10kMidScroll = false;
        int chatInputStep = 0;
        while (!win.WaitForStreamForSelfCheckAsync().IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (win.MessageCards.Bounds.Width > 0 && win.MessageCards.Bounds.Height > 0)
            {
                win.MessageCards.Measure(win.MessageCards.Bounds.Size);
                win.MessageCards.Arrange(new Rect(win.MessageCards.Bounds.Size));
            }

            if (!didChat10kMidScroll)
            {
                string latestBody = win.GetRealizedMessageCards().LastOrDefault(static c => c.IsAssistant)?.DisplayedBodyText ?? "";
                int newestPaintedIdx = -1;
                for (int k = 0; k < 16; k++)
                {
                    if (!chatPainted[k] && latestBody.Contains($"Chat10kDelta_{k:D2}", StringComparison.Ordinal))
                    {
                        chatPainted[k] = true;
                        newestPaintedIdx = k;
                    }
                }
                if (newestPaintedIdx >= 0)
                {
                    long emittedAt = Volatile.Read(ref chatEmitTs[newestPaintedIdx]);
                    if (emittedAt > 0)
                        chatDeltaPaintMs.Add(Stopwatch.GetElapsedTime(emittedAt).TotalMilliseconds);
                }

                if (chatInputStep < 10 && chatDeltaPaintMs.Count > chatInputStep / 2)
                {
                    var swType = Stopwatch.StartNew();
                    win.Composer.Text = $"Draft keystroke {chatInputStep} on 10k Chat";
                    Dispatcher.UIThread.RunJobs();
                    swType.Stop();
                    chatComposerInputMs.Add(swType.Elapsed.TotalMilliseconds);
                    chatInputStep++;
                }

                if (chatPainted[14])
                {
                    didChat10kMidScroll = true;
                    win.SetChatScrollOffsetY(4800);
                    win.ForceLayoutForSelfCheck(1360, 860);
                    Require(win.GetRealizedChatContainerCount() is > 0 and < 120,
                        $"Mid-stream scroll on 10k Chat exceeded 120 realized containers ({win.GetRealizedChatContainerCount()}).");
                    win.ScrollChatStreamToBottom();
                    win.ForceLayoutForSelfCheck(1360, 860);
                }
            }

            await Task.Delay(3);
        }

        await win.WaitForStreamForSelfCheckAsync();
        win.Composer.Text = "";
        win.ScrollChatStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        double chatPaintP95 = ComputePercentile95(chatDeltaPaintMs);
        double chatInputP95 = ComputePercentile95(chatComposerInputMs);
        Require(win.GetRealizedChatContainerCount() is > 0 and < 120 &&
                chatDeltaPaintMs.Count >= 4 &&
                chatPaintP95 <= 50.0 &&
                chatComposerInputMs.Count >= 5 &&
                chatInputP95 <= 50.0 &&
                (win.GetRealizedMessageCards().LastOrDefault(static c => c.IsAssistant)?.DisplayedBodyText ?? "")
                    .Contains("Chat10kDelta_19_END", StringComparison.Ordinal),
            $"10k Chat ~60 Hz latency gate failed (realized={win.GetRealizedChatContainerCount()}, paintSamples={chatDeltaPaintMs.Count}, paintP95={chatPaintP95:0.##} ms, inputP95={chatInputP95:0.##} ms).");

        // Also exercise MainWindow.SimulateLiveStreamDeltaInUi across 20 direct O(1) deltas on 10k Chat
        var chatDirectSimMs = new List<double>(20);
        for (int s = 0; s < 20; s++)
        {
            chatDirectSimMs.Add(win.SimulateLiveStreamDeltaInUi($"[SimChat_{s:D2}] ", workMode: false, measureLayout: true));
        }
        Require(ComputePercentile95(chatDirectSimMs) <= 50.0,
            $"SimulateLiveStreamDeltaInUi on 10k Chat exceeded 50 ms p95 ({ComputePercentile95(chatDirectSimMs):0.##} ms).");

        // F2. 10,000-message Work mode ~60 Hz delta-to-paint + composer input + mid-stream scroll
        await win.SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
        await win.SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy.AskBeforeEditsAndCommands);
        win.ScrollWorkStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();
        Require(win.WorkStreamItemCount >= 10_000 &&
                win.GetRealizedWorkContainerCount() is > 0 and < 120,
            $"10,000-turn Work stream violated container virtualization bound (items={win.WorkStreamItemCount}, realized={win.GetRealizedWorkContainerCount()}).");

        var workEmitTs = new long[streamFrameCount];
        var workPainted = new bool[streamFrameCount];
        var workDeltaPaintMs = new List<double>(streamFrameCount);
        var workComposerInputMs = new List<double>(12);

        string[] work10kFrames = Enumerable.Range(0, streamFrameCount)
            .Select(k => k < streamFrameCount - 1
                ? $"data: {{\"id\":\"cmpl-10k-work\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"Work10kDelta_{k:D2} \"}}}}]}}\n\n"
                : "data: {\"id\":\"cmpl-10k-work\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Work10kDelta_19_END\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":140,\"completion_tokens\":42}}\n\ndata: [DONE]\n\n")
            .ToArray();
        handler.EnqueuePacedSse(
            work10kFrames,
            delayMs: 16,
            onFrameEmitted: k => Volatile.Write(ref workEmitTs[k], Stopwatch.GetTimestamp()),
            initialDelayMs: 95);

        win.Composer.Text = "Verify 10,000-turn Work ~60 Hz coalesced delta-to-paint latency.";
        await win.StartReplyAsync(regenerate: false);

        bool didWork10kMidScroll = false;
        int workInputStep = 0;
        while (!win.WaitForStreamForSelfCheckAsync().IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (win.WorkStreamItemsPanel.Bounds.Width > 0 && win.WorkStreamItemsPanel.Bounds.Height > 0)
            {
                win.WorkStreamItemsPanel.Measure(win.WorkStreamItemsPanel.Bounds.Size);
                win.WorkStreamItemsPanel.Arrange(new Rect(win.WorkStreamItemsPanel.Bounds.Size));
            }

            if (!didWork10kMidScroll)
            {
                string visibleWorkText = CollectAllVisibleText(win.WorkStreamItemsPanel);
                int newestWorkIdx = -1;
                for (int k = 0; k < 16; k++)
                {
                    if (!workPainted[k] && visibleWorkText.Contains($"Work10kDelta_{k:D2}", StringComparison.Ordinal))
                    {
                        workPainted[k] = true;
                        newestWorkIdx = k;
                    }
                }
                if (newestWorkIdx >= 0)
                {
                    long emittedAt = Volatile.Read(ref workEmitTs[newestWorkIdx]);
                    if (emittedAt > 0)
                        workDeltaPaintMs.Add(Stopwatch.GetElapsedTime(emittedAt).TotalMilliseconds);
                }

                if (workInputStep < 10 && workDeltaPaintMs.Count > workInputStep / 2)
                {
                    var swType = Stopwatch.StartNew();
                    win.Composer.Text = $"Draft keystroke {workInputStep} on 10k Work";
                    Dispatcher.UIThread.RunJobs();
                    swType.Stop();
                    workComposerInputMs.Add(swType.Elapsed.TotalMilliseconds);
                    workInputStep++;
                }

                if (workPainted[14])
                {
                    didWork10kMidScroll = true;
                    win.SetWorkScrollOffsetY(4800);
                    win.ForceLayoutForSelfCheck(1360, 860);
                    Require(win.GetRealizedWorkContainerCount() is > 0 and < 120,
                        $"Mid-stream scroll on 10k Work exceeded 120 realized containers ({win.GetRealizedWorkContainerCount()}).");
                    win.ScrollWorkStreamToBottom();
                    win.ForceLayoutForSelfCheck(1360, 860);
                }
            }

            await Task.Delay(3);
        }

        await win.WaitForStreamForSelfCheckAsync();
        win.Composer.Text = "";
        win.ScrollWorkStreamToBottom();
        win.ForceLayoutForSelfCheck(1360, 860);
        Dispatcher.UIThread.RunJobs();

        double workPaintP95 = ComputePercentile95(workDeltaPaintMs);
        double workInputP95 = ComputePercentile95(workComposerInputMs);
        Require(win.GetRealizedWorkContainerCount() is > 0 and < 120 &&
                workDeltaPaintMs.Count >= 4 &&
                workPaintP95 <= 50.0 &&
                workComposerInputMs.Count >= 5 &&
                workInputP95 <= 50.0 &&
                CollectAllVisibleText(win.WorkStreamItemsPanel).Contains("Work10kDelta_19_END", StringComparison.Ordinal),
            $"10k Work ~60 Hz latency gate failed (realized={win.GetRealizedWorkContainerCount()}, paintSamples={workDeltaPaintMs.Count}, paintP95={workPaintP95:0.##} ms, inputP95={workInputP95:0.##} ms).");

        var workDirectSimMs = new List<double>(20);
        for (int s = 0; s < 20; s++)
        {
            workDirectSimMs.Add(win.SimulateLiveStreamDeltaInUi($"[SimWork_{s:D2}] ", workMode: true, measureLayout: true));
        }
        Require(ComputePercentile95(workDirectSimMs) <= 50.0,
            $"SimulateLiveStreamDeltaInUi on 10k Work exceeded 50 ms p95 ({ComputePercentile95(workDirectSimMs):0.##} ms).");
    }

    private static double ComputePercentile95(List<double> samples)
    {
        if (samples.Count == 0)
            return double.MaxValue;
        double[] sorted = [.. samples];
        Array.Sort(sorted);
        int idx = Math.Clamp((int)Math.Ceiling(sorted.Length * 0.95) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static Button? FindFirstButtonByAutomationName(Avalonia.LogicalTree.ILogical? root, string automationName)
    {
        if (root is null)
            return null;
        if (root is Button btn && string.Equals(AutomationProperties.GetName(btn), automationName, StringComparison.Ordinal))
            return btn;
        foreach (var child in root.LogicalChildren)
        {
            if (FindFirstButtonByAutomationName(child, automationName) is { } match)
                return match;
        }
        return null;
    }

    private static Button? FindFirstFocusableButton(Avalonia.LogicalTree.ILogical? root)
    {
        if (root is null)
            return null;
        if (root is Button { IsVisible: true, IsEnabled: true, Focusable: true } btn)
            return btn;
        foreach (var child in root.LogicalChildren)
        {
            if (FindFirstFocusableButton(child) is { } match)
                return match;
        }
        return null;
    }

    private static async Task AuditWindowLayoutAcrossWidthsAndDpisAsync(
        MainWindow win,
        string? snapshotDir,
        string statePrefix,
        bool inspectorOpen)
    {
        Require(win.MinWidth <= 720.5,
            $"MainWindow.MinWidth must be <= 720 to allow narrow 720x640 layout (actual MinWidth={win.MinWidth:0.#}).");

        (int Width, int Height, string Label)[] sizes =
        [
            (720, 640, "720w"),
            (1360, 860, "1360w"),
            (1920, 1080, "1920w")
        ];
        (double Scale, string Label)[] scales =
        [
            (1.0, "100dpi"),
            (1.5, "150dpi"),
            (2.0, "200dpi")
        ];

        bool wasInspectorVisible = win.WorkspaceInspectorPane.IsVisible;
        double savedDockWidth = win.GetEffectiveInspectorDockWidth() > 0 ? win.GetEffectiveInspectorDockWidth() : 540.0;
        try
        {
            foreach (var (w, h, sizeLabel) in sizes)
            {
                bool openAtThisWidth = inspectorOpen;
                win.ForceLayoutForSelfCheck(w, h);

                double desiredDockW = w < 936 ? MainWindow.MinInspectorDockWidth : savedDockWidth;
                double maxDockAtW = Math.Max(MainWindow.MinInspectorDockWidth, win.ComputeMaxInspectorDockWidth());
                double targetDockW = openAtThisWidth
                    ? Math.Clamp(desiredDockW, MainWindow.MinInspectorDockWidth, maxDockAtW)
                    : savedDockWidth;

                if (win.WorkspaceInspectorPane.IsVisible != openAtThisWidth ||
                    (openAtThisWidth && Math.Abs(win.GetEffectiveInspectorDockWidth() - targetDockW) > 1.0))
                {
                    _ = await win.SetInspectorDockWidthInUiAsync(targetDockW, isOpen: openAtThisWidth);
                }

                win.ForceLayoutForSelfCheck(w, h);
                if (win.AutomationPreviewHostGrid.IsVisible)
                {
                    win.ScheduleAutomationViewportRefit();
                    Dispatcher.UIThread.RunJobs();
                    win.ForceLayoutForSelfCheck(w, h);
                }

                Require(win.RootLayoutGrid.ColumnDefinitions[1].Width.IsStar &&
                        win.ThreadList.BorderThickness == new Avalonia.Thickness(0),
                    $"[{statePrefix}@{sizeLabel}] Column 1 lost 1* Star sizing or ThreadList gained a border.");

                var inspPt = openAtThisWidth
                    ? win.WorkspaceInspectorPane.TranslatePoint(new Avalonia.Point(0, 0), win.RootLayoutGrid)
                    : null;

                if (openAtThisWidth)
                {
                    Require(win.WorkspaceInspectorPane.Bounds.Width >= MainWindow.MinInspectorDockWidth - 1.0 &&
                            inspPt is { X: >= 350.0 } &&
                            inspPt.Value.X + win.WorkspaceInspectorPane.Bounds.Width <= w + 2.0,
                        $"[{statePrefix}@{sizeLabel}] WorkspaceInspectorPane overflowed or crushed center column at width {w} (pt={inspPt}, bounds={win.WorkspaceInspectorPane.Bounds}).");
                }

                if (openAtThisWidth && w < 936)
                {
                    double collapsedRailW = win.LeftSidebarBorder.IsVisible ? win.LeftSidebarBorder.Bounds.Width : 0.0;
                    Require(collapsedRailW <= 1.0,
                        $"[{statePrefix}@{sizeLabel}] LeftSidebarBorder did not auto-collapse when WorkspaceInspectorPane opened at narrow width {w} (railW={collapsedRailW:0.#}).");
                }
                else
                {
                    var railPt = win.LeftSidebarBorder.TranslatePoint(new Avalonia.Point(0, 0), win.RootLayoutGrid);
                    Require(win.LeftSidebarBorder.IsVisible &&
                            win.LeftSidebarBorder.Bounds.Width >= 240.0 &&
                            railPt is { X: >= -1.5 } &&
                            railPt.Value.X + win.LeftSidebarBorder.Bounds.Width <= w + 2.0,
                        $"[{statePrefix}@{sizeLabel}] LeftSidebarBorder missing or clipped at width {w} (vis={win.LeftSidebarBorder.IsVisible}, bounds={win.LeftSidebarBorder.Bounds}).");
                }

                Control[] centerControls =
                [
                    win.ModeSwitcherBorder,
                    win.VisualModeHeaderButton,
                    win.WorkspaceHeaderButton,
                    win.ThreadOverflowButton,
                    win.ComposerCardBorder,
                    win.SendButton
                ];
                double maxCenterRight = openAtThisWidth && inspPt.HasValue ? inspPt.Value.X + 2.0 : w + 2.0;
                foreach (var ctrl in centerControls)
                {
                    if (!ctrl.IsVisible)
                        continue;
                    var topLeft = ctrl.TranslatePoint(new Avalonia.Point(0, 0), win.RootLayoutGrid);
                    Require(ctrl.Bounds.Width > 14.0 &&
                            ctrl.Bounds.Height > 14.0 &&
                            topLeft is { X: >= -1.5 } pt &&
                            pt.X + ctrl.Bounds.Width <= maxCenterRight,
                        $"[{statePrefix}@{sizeLabel}] Control '{ctrl.Name}' clipped or overlapped inspector at width {w} (pt={topLeft}, bounds={ctrl.Bounds}, maxRight={maxCenterRight:0.#}).");
                }

                if (!string.IsNullOrWhiteSpace(snapshotDir))
                {
                    foreach (var (scale, dpiLabel) in scales)
                    {
                        bool shouldExport =
                            (statePrefix is "m9_02_chat_rich_markdown" or "m9_04_work_grouped_inline_approval") ||
                            (scale == 1.5 && (sizeLabel == "1360w" || statePrefix is "m9_01_empty_welcome" or "m9_03_browser_preview_fitwidth")) ||
                            (statePrefix == "m9_01_empty_welcome" && sizeLabel == "720w" && scale == 2.0) ||
                            (statePrefix == "m9_03_browser_preview_fitwidth" && sizeLabel is "720w" or "1920w" && scale == 2.0);
                        if (shouldExport)
                        {
                            ExportMainWindowSnapshotPng(
                                win,
                                snapshotDir,
                                $"{statePrefix}_{sizeLabel}_{dpiLabel}.png",
                                logicalWidth: w,
                                logicalHeight: h,
                                dpiScale: scale);
                        }
                    }
                }
            }
        }
        finally
        {
            win.ForceLayoutForSelfCheck(1360, 860);
            if (win.WorkspaceInspectorPane.IsVisible != wasInspectorVisible ||
                (wasInspectorVisible && Math.Abs(win.GetEffectiveInspectorDockWidth() - savedDockWidth) > 1.0))
            {
                _ = await win.SetInspectorDockWidthInUiAsync(savedDockWidth, isOpen: wasInspectorVisible);
            }
            win.ForceLayoutForSelfCheck(1360, 860);
        }
    }

    private static void AuditDialogLayoutAndOptionalSnapshot(
        MainWindow hostWin,
        ChatDialog dialog,
        int logicalWidth,
        int logicalHeight,
        string? snapshotDir,
        string fileName,
        double dpiScale)
    {
        var scrollViewer = dialog.Content as ScrollViewer;
        Control innerBody = scrollViewer?.Content as Control ?? dialog.Content as Control ?? dialog;
        if (scrollViewer is not null && ReferenceEquals(scrollViewer.Content, innerBody))
            scrollViewer.Content = null;
        else if (!ReferenceEquals(innerBody, dialog))
            dialog.Content = null;

        var rootBorder = new Border
        {
            Width = logicalWidth,
            Height = logicalHeight,
            Background = dialog.Background ?? App.ResolveBrush("Paper"),
            BorderBrush = App.ResolveBrush("Rule"),
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(14),
            ClipToBounds = true,
            Child = innerBody
        };
        object? savedHostContent = hostWin.Content;
        hostWin.Content = rootBorder;
        try
        {
            Dispatcher.UIThread.RunJobs();
            rootBorder.Measure(new Avalonia.Size(logicalWidth, logicalHeight));
            rootBorder.Arrange(new Avalonia.Rect(0, 0, logicalWidth, logicalHeight));
            Dispatcher.UIThread.RunJobs();

            Require(CountVisualOrLogicalInstances<BlossomSprigAccent>(rootBorder) >= 1 &&
                    rootBorder.Bounds.Width == logicalWidth,
                $"Dialog '{dialog.Title}' failed layout or missed corner BlossomSprigAccent.");

            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                int pxW = Math.Max(1, (int)Math.Round(logicalWidth * dpiScale));
                int pxH = Math.Max(1, (int)Math.Round(logicalHeight * dpiScale));
                double dpi = 96.0 * dpiScale;
                using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
                    new Avalonia.PixelSize(pxW, pxH),
                    new Avalonia.Vector(dpi, dpi));
                var suspendedShadows = SuspendBoxShadowsForImmediateRender(rootBorder);
                try
                {
                    rtb.Render(rootBorder);
                }
                finally
                {
                    RestoreSuspendedBoxShadows(suspendedShadows);
                }
                File.WriteAllBytes(Path.Combine(snapshotDir, fileName), EncodeRenderTargetBitmapToPng(rtb));
            }
        }
        finally
        {
            hostWin.Content = savedHostContent;
            rootBorder.Child = null;
            if (scrollViewer is not null)
            {
                scrollViewer.Content = innerBody;
                dialog.Content = scrollViewer;
            }
            else if (!ReferenceEquals(innerBody, dialog))
            {
                dialog.Content = innerBody;
            }
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static List<(Border Border, Avalonia.Media.BoxShadows Shadows)> SuspendBoxShadowsForImmediateRender(Avalonia.Visual root)
    {
        var saved = new List<(Border Border, Avalonia.Media.BoxShadows Shadows)>();
        Collect(root, saved);
        return saved;

        static void Collect(Avalonia.Visual node, List<(Border, Avalonia.Media.BoxShadows)> acc)
        {
            if (node is Border b && b.BoxShadow.Count > 0)
            {
                acc.Add((b, b.BoxShadow));
                b.BoxShadow = default;
            }
            foreach (var child in Avalonia.VisualTree.VisualExtensions.GetVisualChildren(node))
            {
                Collect(child, acc);
            }
        }
    }

    private static void RestoreSuspendedBoxShadows(List<(Border Border, Avalonia.Media.BoxShadows Shadows)> saved)
    {
        foreach (var (border, shadows) in saved)
        {
            border.BoxShadow = shadows;
        }
    }

    private static byte[] RenderTallBrowserPreviewPng()
    {
        var rows = new StackPanel { Spacing = 12 };
        for (int i = 1; i <= 18; i++)
        {
            rows.Children.Add(new Border
            {
                Background = Avalonia.Media.Brush.Parse("#FFFEFC"),
                BorderBrush = Avalonia.Media.Brush.Parse("#DFCECC"),
                BorderThickness = new Avalonia.Thickness(1),
                CornerRadius = new Avalonia.CornerRadius(8),
                Padding = new Avalonia.Thickness(14, 10),
                Child = new TextBlock
                {
                    Text = $"Section {i:00} · Tall web document capture row verifying top-aligned full-width Preview scaling",
                    FontSize = 13,
                    Foreground = Avalonia.Media.Brush.Parse("#413238")
                }
            });
        }

        var tallPage = new Border
        {
            Width = 640,
            Height = 1360,
            Background = Avalonia.Media.Brush.Parse("#FFFCF8"),
            Padding = new Avalonia.Thickness(24),
            Child = rows
        };
        tallPage.Measure(new Avalonia.Size(640, 1360));
        tallPage.Arrange(new Avalonia.Rect(0, 0, 640, 1360));
        using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
            new Avalonia.PixelSize(640, 1360),
            new Avalonia.Vector(96, 96));
        rtb.Render(tallPage);
        return EncodeRenderTargetBitmapToPng(rtb);
    }

    private static int CountVisualOrLogicalInstances<T>(Avalonia.LogicalTree.ILogical? root)
    {
        int count = 0;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Walk(root, seen, ref count);
        return count;

        static void Walk(Avalonia.LogicalTree.ILogical? node, HashSet<object> visited, ref int total)
        {
            if (node is null || !visited.Add(node))
                return;
            if (node is T)
                total++;
            foreach (var child in node.LogicalChildren)
                Walk(child, visited, ref total);
        }
    }

    private static Button? FindFirstButtonByContentContains(Avalonia.LogicalTree.ILogical? root, string substring)
    {
        if (root is null)
            return null;
        if (root is Button btn)
        {
            string text = CollectAllVisibleText(btn);
            if (text.Contains(substring, StringComparison.OrdinalIgnoreCase))
                return btn;
        }
        foreach (var child in root.LogicalChildren)
        {
            if (FindFirstButtonByContentContains(child, substring) is { } match)
                return match;
        }
        return null;
    }

    private static Control? FindControlWithDataOrTag(Avalonia.LogicalTree.ILogical? root, string activityId)
    {
        if (root is null)
            return null;
        if (root is Control ctrl)
        {
            if (ctrl.Tag is WorkActivityItemRecord rec && rec.Id == activityId)
                return ctrl;
            if (Equals(ctrl.Tag, "activity-card:" + activityId) || Equals(ctrl.Tag, activityId))
                return ctrl;
        }
        foreach (var child in root.LogicalChildren)
        {
            if (FindControlWithDataOrTag(child, activityId) is { } match)
                return match;
        }
        return null;
    }

    private static bool HasDescendantWithClass(Avalonia.LogicalTree.ILogical? root, string className)
    {
        if (root is null)
            return false;
        if (root is Avalonia.StyledElement se && se.Classes.Contains(className))
            return true;
        foreach (var child in root.LogicalChildren)
        {
            if (HasDescendantWithClass(child, className))
                return true;
        }
        return false;
    }

    private static byte[] CreateSyntheticToneWavBytes(int sampleRate = 16_000, int durationMs = 250)
    {
        int numSamples = Math.Max(160, (sampleRate * durationMs) / 1000);
        int dataBytes = numSamples * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < numSamples; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 6000);
            bw.Write(sample);
        }
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] RenderBrowserInspectionPreviewPng(
        BrowserPageInspection? inspection,
        string fallbackTitle,
        string? fallbackUrl)
    {
        string title = !string.IsNullOrWhiteSpace(inspection?.Title) ? inspection!.Title : fallbackTitle;
        string url = !string.IsNullOrWhiteSpace(inspection?.Url) ? inspection!.Url : (fallbackUrl ?? "http://127.0.0.1/workspace-dashboard");
        string excerpt = !string.IsNullOrWhiteSpace(inspection?.TextExcerpt)
            ? inspection!.TextExcerpt
            : "Active vendor workflow items, search filters, and pending checkout verification.";

        var elementsStack = new StackPanel { Spacing = 8 };
        if (inspection?.Elements is { Count: > 0 } elems)
        {
            foreach (var el in elems.Take(6))
            {
                var row = new Border
                {
                    Background = Avalonia.Media.Brush.Parse("#FFFEFC"),
                    BorderBrush = Avalonia.Media.Brush.Parse(el.IsConsequentialSubmit ? "#83475A" : "#DFCECC"),
                    BorderThickness = new Avalonia.Thickness(el.IsConsequentialSubmit ? 1.5 : 1),
                    CornerRadius = new Avalonia.CornerRadius(6),
                    Padding = new Avalonia.Thickness(12, 8),
                    Child = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                        ColumnSpacing = 10,
                        Children =
                        {
                            new Border
                            {
                                Background = Avalonia.Media.Brush.Parse("#F1E5E1"),
                                CornerRadius = new Avalonia.CornerRadius(4),
                                Padding = new Avalonia.Thickness(6, 2),
                                Child = new TextBlock
                                {
                                    Text = $"{el.RefId} · <{el.TagName}>",
                                    FontSize = 11,
                                    FontWeight = Avalonia.Media.FontWeight.SemiBold,
                                    Foreground = Avalonia.Media.Brush.Parse("#83475A")
                                }
                            },
                            new TextBlock
                            {
                                [Grid.ColumnProperty] = 1,
                                Text = string.IsNullOrWhiteSpace(el.Name) ? el.Selector : el.Name,
                                FontSize = 12,
                                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                                Foreground = Avalonia.Media.Brush.Parse("#413238")
                            },
                            new TextBlock
                            {
                                [Grid.ColumnProperty] = 2,
                                Text = el.Selector,
                                FontSize = 11,
                                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                                Foreground = Avalonia.Media.Brush.Parse("#705A60")
                            }
                        }
                    }
                };
                elementsStack.Children.Add(row);
            }
        }

        var pageCard = new Border
        {
            Width = 920,
            Height = 620,
            Background = Avalonia.Media.Brush.Parse("#FFFCF8"),
            BorderBrush = Avalonia.Media.Brush.Parse("#DFCECC"),
            BorderThickness = new Avalonia.Thickness(1),
            Padding = new Avalonia.Thickness(28),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new Border
                    {
                        Background = Avalonia.Media.Brush.Parse("#F8EEEA"),
                        BorderBrush = Avalonia.Media.Brush.Parse("#DFCECC"),
                        BorderThickness = new Avalonia.Thickness(1),
                        CornerRadius = new Avalonia.CornerRadius(6),
                        Padding = new Avalonia.Thickness(12, 7),
                        Child = new TextBlock
                        {
                            Text = $"CDP Viewport · {url}",
                            FontSize = 12,
                            Foreground = Avalonia.Media.Brush.Parse("#705A60")
                        }
                    },
                    new TextBlock
                    {
                        Text = title,
                        FontSize = 22,
                        FontWeight = Avalonia.Media.FontWeight.SemiBold,
                        Foreground = Avalonia.Media.Brush.Parse("#413238")
                    },
                    new TextBlock
                    {
                        Text = excerpt,
                        FontSize = 13,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Foreground = Avalonia.Media.Brush.Parse("#59474D")
                    },
                    new TextBlock
                    {
                        Text = "Interactive Page Controls",
                        FontSize = 12,
                        FontWeight = Avalonia.Media.FontWeight.SemiBold,
                        Foreground = Avalonia.Media.Brush.Parse("#83475A"),
                        Margin = new Avalonia.Thickness(0, 6, 0, 0)
                    },
                    elementsStack
                }
            }
        };

        pageCard.Measure(new Avalonia.Size(920, 620));
        pageCard.Arrange(new Avalonia.Rect(0, 0, 920, 620));
        using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(1380, 930), new Avalonia.Vector(144, 144));
        rtb.Render(pageCard);
        return EncodeRenderTargetBitmapToPng(rtb);
    }

    private static void ExportMainWindowSnapshotPng(
        MainWindow win,
        string snapshotDir,
        string fileName,
        int logicalWidth = 1480,
        int logicalHeight = 920,
        double dpiScale = 1.5)
    {
        Require(win.MinWidth <= logicalWidth + 0.5 && win.MinHeight <= logicalHeight + 0.5,
            $"Snapshot target {logicalWidth}x{logicalHeight} is smaller than MainWindow MinWidth/MinHeight ({win.MinWidth:0.#}x{win.MinHeight:0.#}).");

        Dispatcher.UIThread.RunJobs();
        win.ForceLayoutForSelfCheck(logicalWidth, logicalHeight);
        Dispatcher.UIThread.RunJobs();

        Control target = win.Content as Control ?? win;
        if (target is Panel p && win.Background is not null)
        {
            p.Background = win.Background;
        }
        target.Measure(new Avalonia.Size(logicalWidth, logicalHeight));
        target.Arrange(new Avalonia.Rect(0, 0, logicalWidth, logicalHeight));
        Dispatcher.UIThread.RunJobs();

        int pxW = Math.Max(1, (int)Math.Round(logicalWidth * dpiScale));
        int pxH = Math.Max(1, (int)Math.Round(logicalHeight * dpiScale));
        double dpi = 96.0 * dpiScale;
        using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
            new Avalonia.PixelSize(pxW, pxH),
            new Avalonia.Vector(dpi, dpi));
        var suspendedShadows = SuspendBoxShadowsForImmediateRender(target);
        try
        {
            rtb.Render(target);
        }
        finally
        {
            RestoreSuspendedBoxShadows(suspendedShadows);
        }

        string outPath = Path.Combine(snapshotDir, fileName);
        File.WriteAllBytes(outPath, EncodeRenderTargetBitmapToPng(rtb));
    }

    private static byte[] EncodeRenderTargetBitmapToPng(Avalonia.Media.Imaging.RenderTargetBitmap rtb)
    {
        int w = rtb.PixelSize.Width;
        int h = rtb.PixelSize.Height;
        int stride = w * 4;
        byte[] bgra = new byte[stride * h];
        nint unmanagedBuf = System.Runtime.InteropServices.Marshal.AllocHGlobal(bgra.Length);
        try
        {
            rtb.CopyPixels(new Avalonia.PixelRect(0, 0, w, h), unmanagedBuf, bgra.Length, stride);
            System.Runtime.InteropServices.Marshal.Copy(unmanagedBuf, bgra, 0, bgra.Length);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(unmanagedBuf);
        }

        // Composite transparent root pixels onto active Paper brush (#000000 in HighContrast, #FFFCF8 in Light)
        var paperColor = (App.ResolveBrush("Paper", "#FFFCF8") as Avalonia.Media.ISolidColorBrush)?.Color
                         ?? Avalonia.Media.Color.Parse("#FFFCF8");
        byte paperB = paperColor.B;
        byte paperG = paperColor.G;
        byte paperR = paperColor.R;

        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a == 255)
                continue;
            if (a == 0)
            {
                bgra[i] = paperB;
                bgra[i + 1] = paperG;
                bgra[i + 2] = paperR;
                bgra[i + 3] = 0xFF;
            }
            else
            {
                int invA = 255 - a;
                bgra[i] = (byte)Math.Clamp(bgra[i] + ((paperB * invA + 127) / 255), 0, 255);
                bgra[i + 1] = (byte)Math.Clamp(bgra[i + 1] + ((paperG * invA + 127) / 255), 0, 255);
                bgra[i + 2] = (byte)Math.Clamp(bgra[i + 2] + ((paperR * invA + 127) / 255), 0, 255);
                bgra[i + 3] = 0xFF;
            }
        }

        return PngCodec.EncodeBgra32ToPng(bgra, w, h, stride);
    }

    private sealed class LoopbackVoiceTranscriptionServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly string _expectedBearer;
        private readonly string _cannedTranscript;
        private int _requestCount;

        public LoopbackVoiceTranscriptionServer(string expectedBearer, string cannedTranscript)
        {
            _expectedBearer = expectedBearer;
            _cannedTranscript = cannedTranscript;

            using var sock = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            sock.Start();
            int port = ((IPEndPoint)sock.LocalEndpoint).Port;
            sock.Stop();

            Origin = $"http://127.0.0.1:{port}";
            BaseUrlV1 = $"{Origin}/v1";
            _listener.Prefixes.Add($"{Origin}/");
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string Origin { get; }
        public string BaseUrlV1 { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        Interlocked.Increment(ref _requestCount);
                        string? auth = ctx.Request.Headers["Authorization"];
                        if (!string.Equals(auth, $"Bearer {_expectedBearer}", StringComparison.Ordinal))
                        {
                            ctx.Response.StatusCode = 401;
                            byte[] err = Utf8NoBom.GetBytes("{\"error\":{\"message\":\"Unauthorized\"}}");
                            await ctx.Response.OutputStream.WriteAsync(err).ConfigureAwait(false);
                            ctx.Response.Close();
                            return;
                        }

                        using (var drain = new MemoryStream())
                        {
                            await ctx.Request.InputStream.CopyToAsync(drain).ConfigureAwait(false);
                        }

                        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { text = _cannedTranscript });
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json; charset=utf-8";
                        await ctx.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
                        ctx.Response.Close();
                    }
                    catch
                    {
                        try { ctx.Response.Abort(); } catch { }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    private static async Task<byte[]> ReadSharedFileBytesAsync(string path)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static string CollectAllVisibleText(object? root)
    {
        var sb = new StringBuilder();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Walk(root, sb, visited, isRootWindow: root is Window);
        return sb.ToString();

        static void Walk(object? node, StringBuilder acc, HashSet<object> seen, bool isRootWindow = false)
        {
            if (node is null)
                return;

            if (node is string rawStr)
            {
                if (!string.IsNullOrWhiteSpace(rawStr))
                    acc.AppendLine(rawStr);
                return;
            }

            if (!seen.Add(node))
                return;

            if (!isRootWindow && node is Avalonia.Visual { IsVisible: false })
                return;

            switch (node)
            {
                case TextBlock tb:
                {
                    string? textVal = !string.IsNullOrWhiteSpace(tb.Text) ? tb.Text : tb.Inlines?.Text;
                    if (!string.IsNullOrWhiteSpace(textVal))
                        acc.AppendLine(textVal);
                    break;
                }
                case TextBox tbx when !string.IsNullOrWhiteSpace(tbx.Text):
                    acc.AppendLine(tbx.Text);
                    break;
            }

            if (node is TabItem ti && ti.Header is not null)
                Walk(ti.Header, acc, seen);

            if (node is ContentControl cc && cc.Content is not null)
                Walk(cc.Content, acc, seen);

            if (node is ContentControl { Presenter.Child: { } presenterChild })
                Walk(presenterChild, acc, seen);

            if (node is Avalonia.Controls.Presenters.ContentPresenter { Child: { } cpChild })
                Walk(cpChild, acc, seen);

            if (node is Decorator dec && dec.Child is not null)
                Walk(dec.Child, acc, seen);

            if (node is Panel panel)
            {
                foreach (var child in panel.Children)
                    Walk(child, acc, seen);
            }

            if (node is ItemsControl ic)
            {
                foreach (var item in ic.Items)
                    Walk(item, acc, seen);
            }

            if (node is Avalonia.LogicalTree.ILogical logical)
            {
                foreach (var child in logical.LogicalChildren)
                    Walk(child, acc, seen);
            }
        }
    }

    private static async Task<(int ExitCode, string Stdout)> RunCliSubprocessForSelfCheckAsync(
        string exePath,
        IReadOnlyList<string> arguments,
        string? stdinText = null)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdinText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to spawn CLI self-check subprocess.");
        if (stdinText is not null)
        {
            await proc.StandardInput.WriteAsync(stdinText);
            proc.StandardInput.Close();
        }

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return (proc.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
    }

    private static byte[] CreateSamplePngBytes() =>
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");

    private static byte[] CreateSampleBmpBytes()
    {
        // Minimal valid 2x2 24-bit uncompressed BMP (70 bytes)
        byte[] bmp = new byte[70];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), 70);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), 2);  // width = 2
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), 2);  // height = 2
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);  // planes = 1
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24); // 24 bpp
        BitConverter.TryWriteBytes(bmp.AsSpan(34, 4), 16); // image size (2 rows * 8 bytes padded)
        // Pixel data (BGR)
        bmp[54] = 0x5A; bmp[55] = 0x47; bmp[56] = 0x83;
        bmp[57] = 0xF8; bmp[58] = 0xFC; bmp[59] = 0xFF;
        bmp[62] = 0x38; bmp[63] = 0x32; bmp[64] = 0x41;
        bmp[65] = 0xCC; bmp[66] = 0xCE; bmp[67] = 0xDF;
        return bmp;
    }

    private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        needle.Length > 0 && haystack.IndexOf(needle) >= 0;

    private static void CreateDirectoryJunctionForSelfCheck(string junctionPath, string targetDir)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(junctionPath);
        psi.ArgumentList.Add(targetDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0 || !Directory.Exists(junctionPath))
        {
            throw new InvalidOperationException($"mklink /J failed (exit {proc.ExitCode}): {stdout} {stderr}");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void TryCleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static void TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path, recursive: false);
        }
        catch
        {
        }
    }

    private sealed class SelfCheckLoopbackHandler : HttpMessageHandler
    {
        private readonly Queue<string> _queuedSsePayloads = new();
        private readonly Queue<string> _queuedJsonResponses = new();
        private readonly Queue<(IReadOnlyList<string> Frames, int DelayMs, Action<int>? OnFrameEmitted, int InitialDelayMs)> _pacedSsePayloads = new();

        public string? LastRequestBody { get; private set; }

        public void EnqueueSse(string ssePayload) => _queuedSsePayloads.Enqueue(ssePayload);

        public void EnqueuePacedSse(
            IReadOnlyList<string> frames,
            int delayMs = 16,
            Action<int>? onFrameEmitted = null,
            int initialDelayMs = 0) =>
            _pacedSsePayloads.Enqueue((frames, delayMs, onFrameEmitted, initialDelayMs));

        public void EnqueueJsonResponse(string jsonPayload) => _queuedJsonResponses.Enqueue(jsonPayload);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get &&
                request.RequestUri is { } uri &&
                uri.AbsolutePath.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Content is not null)
                    LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                string jsonBody = _queuedJsonResponses.Count > 0
                    ? _queuedJsonResponses.Dequeue()
                    : "{\"data\":[{\"id\":\"gpt-5\"},{\"id\":\"gpt-4.1\"}]}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };
            }

            if (_pacedSsePayloads.Count > 0)
            {
                var (frames, delayMs, onFrameEmitted, initialDelayMs) = _pacedSsePayloads.Dequeue();
                var sseStream = new ChannelSseStream(frames, delayMs, onFrameEmitted, initialDelayMs, cancellationToken);
                var streamContent = new StreamContent(sseStream);
                streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = streamContent
                };
            }

            if (request.Content is not null)
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            bool isResponsesEndpoint = request.RequestUri is { } postUri &&
                                       postUri.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase);

            string ssePayload = _queuedSsePayloads.Count > 0
                ? _queuedSsePayloads.Dequeue()
                : isResponsesEndpoint
                    ? "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Self-check reply complete.\"}\n\n" +
                      "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":24,\"output_tokens\":4}}}\n\n"
                    : "data: {\"id\":\"chatcmpl-sc\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Self-check \"}}]}\n\n" +
                      "data: {\"id\":\"chatcmpl-sc\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"reply complete.\"}}],\"usage\":{\"prompt_tokens\":24,\"completion_tokens\":4}}\n\n" +
                      "data: [DONE]\n\n";

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
            };
            return response;
        }
    }

    private sealed class ChannelSseStream : Stream
    {
        private readonly System.Threading.Channels.Channel<byte[]> _channel =
            System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private byte[]? _currentChunk;
        private int _currentOffset;

        public ChannelSseStream(
            IReadOnlyList<string> frames,
            int delayMs,
            Action<int>? onFrameEmitted,
            int initialDelayMs,
            CancellationToken requestToken)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (initialDelayMs > 0)
                    {
                        await Task.Delay(initialDelayMs, requestToken).ConfigureAwait(false);
                    }
                    for (int i = 0; i < frames.Count; i++)
                    {
                        requestToken.ThrowIfCancellationRequested();
                        onFrameEmitted?.Invoke(i);
                        byte[] payload = Utf8NoBom.GetBytes(frames[i]);
                        _channel.Writer.TryWrite(payload);
                        if (delayMs > 0 && i + 1 < frames.Count)
                        {
                            await Task.Delay(delayMs, requestToken).ConfigureAwait(false);
                        }
                    }
                    _channel.Writer.TryComplete();
                }
                catch (Exception ex)
                {
                    _channel.Writer.TryComplete(ex);
                }
            }, CancellationToken.None);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
                return 0;

            byte[]? chunk = _currentChunk;
            while (chunk is null || _currentOffset >= chunk.Length)
            {
                if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;

                if (_channel.Reader.TryRead(out var next) && next.Length > 0)
                {
                    chunk = next;
                    _currentChunk = next;
                    _currentOffset = 0;
                    break;
                }
            }

            int toCopy = Math.Min(buffer.Length, chunk.Length - _currentOffset);
            chunk.AsMemory(_currentOffset, toCopy).CopyTo(buffer);
            _currentOffset += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SelfCheckCodexTransport : ICodexRpcTransport
    {
        private readonly bool _exhaustQuota;
        private readonly System.Threading.Channels.Channel<string> _serverToClient =
            System.Threading.Channels.Channel.CreateUnbounded<string>();

        public SelfCheckCodexTransport(bool exhaustQuota) => _exhaustQuota = exhaustQuota;

        public Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (root.TryGetProperty("method", out var mEl) && root.TryGetProperty("id", out var idEl))
            {
                long id = idEl.GetInt64();
                string method = mEl.GetString() ?? "";
                switch (method)
                {
                    case "account/read":
                        Enqueue(new
                        {
                            id,
                            result = new
                            {
                                requiresOpenaiAuth = true,
                                account = new { type = "chatgpt", planType = "plus" }
                            }
                        });
                        break;
                    case "account/rateLimits/read":
                        Enqueue(new
                        {
                            id,
                            result = new
                            {
                                ordinaryUsageAllowed = !_exhaustQuota,
                                rateLimits = new
                                {
                                    planType = "plus",
                                    primary = new { usedPercent = _exhaustQuota ? 100 : 10, windowDurationMins = 300 },
                                    secondary = new { usedPercent = 4, windowDurationMins = 10080 }
                                }
                            }
                        });
                        break;
                    case "initialize":
                        Enqueue(new { id, result = new { userAgent = "self-check/1.0" } });
                        break;
                    case "thread/start":
                    case "thread/resume":
                        Enqueue(new { id, result = new { thread = new { id = "thr_sc" } } });
                        break;
                    case "turn/start":
                        Enqueue(new { id, result = new { turn = new { id = "turn_sc", status = "inProgress" } } });
                        Enqueue(new
                        {
                            id = 77,
                            method = "item/commandExecution/requestApproval",
                            @params = new
                            {
                                kind = "command",
                                threadId = "thr_sc",
                                turnId = "turn_sc",
                                itemId = "cmd_sc",
                                startedAtMs = 1L,
                                command = "dotnet --info",
                                reason = "Check SDK"
                            }
                        });
                        break;
                }
            }
            else if (root.TryGetProperty("id", out var respId) && respId.ValueKind == System.Text.Json.JsonValueKind.Number && respId.GetInt64() == 77)
            {
                Enqueue(new
                {
                    method = "item/agentMessage/delta",
                    @params = new { threadId = "thr_sc", turnId = "turn_sc", itemId = "msg_sc", delta = "Codex Plus Work session verified." }
                });
                Enqueue(new
                {
                    method = "thread/tokenUsage/updated",
                    @params = new { threadId = "thr_sc", turnId = "turn_sc", tokenUsage = new { last = new { inputTokens = 30, outputTokens = 8 } } }
                });
                Enqueue(new
                {
                    method = "turn/completed",
                    @params = new { threadId = "thr_sc", turn = new { id = "turn_sc", status = "completed", items = Array.Empty<object>(), error = (object?)null } }
                });
            }

            return Task.CompletedTask;
        }

        private void Enqueue(object payload) =>
            _serverToClient.Writer.TryWrite(System.Text.Json.JsonSerializer.Serialize(payload));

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

        public string GetDiagnosticTail() => "";

        public ValueTask DisposeAsync()
        {
            _serverToClient.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
