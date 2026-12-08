using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class M8AutomationTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        // ==================== TIER 1: CORE FEATURE TESTS (6 tests, F23) ====================
        new(
            "T1-F23-M8-01",
            1,
            ["F23"],
            "M8 browser CDP sessions & tools: dedicated Edge/Chromium profile launch + loopback CDP fixture, multi-tab management, history back/forward, and browser_navigate -> inspect -> fill_form -> click -> scroll -> screenshot PNG verification",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8BrowserFeatureProj", rootPath: null);
                var threadResp = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["title"] = "Browser CDP Thread"
                }), "thread-create");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(threadResp, "threadId", "id"), "threadId");

                // 1. Loopback CDP fixture session: tabs, history back/forward, and full browser-tool workflow
                var launchLoopback = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["profile-name"] = "e2e-loopback-agent",
                    ["use-loopback-fixture"] = "true"
                }), "launch loopback browser session");

                var loopSid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(launchLoopback, "sessionId", "id"), "loopSid");
                var fixtureBaseUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(launchLoopback, "fixtureBaseUrl"), "fixtureBaseUrl");
                ctx.Equal(JsonWire.GetString(launchLoopback, "status"), "connected", "Loopback session connected");

                // Open second tab, switch between tabs, close second tab
                var tab1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(launchLoopback, "activeTabId"), "tab1Id");
                var newTabResp = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "new-tab",
                    ["session-id"] = loopSid,
                    ["url"] = $"{fixtureBaseUrl}/checkout"
                }), "new-tab /checkout");
                var tab2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(newTabResp, "tab"), "tabId", "id"), "tab2Id");

                var tabsResp = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "tabs",
                    ["session-id"] = loopSid
                }), "list tabs");
                ctx.Equal(JsonWire.GetArray(tabsResp, "tabs").Count, 2, "2 tabs open in loopback session");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "select-tab",
                    ["session-id"] = loopSid,
                    ["tab-id"] = tab1Id
                }), "select-tab tab1");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close-tab",
                    ["session-id"] = loopSid,
                    ["tab-id"] = tab2Id
                }), "close-tab tab2");

                // Navigate -> history -> back -> forward
                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "navigate",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = $"{fixtureBaseUrl}/workspace-dashboard"
                }), "navigate /workspace-dashboard");

                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "navigate",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = $"{fixtureBaseUrl}/checkout"
                }), "navigate /checkout");

                var histResp = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "history",
                    ["session-id"] = loopSid
                }), "browser history");
                ctx.Require(JsonWire.GetArray(histResp, "entries").Count >= 2, "Navigation history recorded >= 2 entries");

                var backResp = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "back",
                    ["session-id"] = loopSid
                }), "browser back");
                ctx.Contains(JsonWire.GetString(backResp, "url", "activeUrl"), "/workspace-dashboard", "Back navigated to /workspace-dashboard");

                var fwdResp = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "forward",
                    ["session-id"] = loopSid
                }), "browser forward");
                ctx.Contains(JsonWire.GetString(fwdResp, "url", "activeUrl"), "/checkout", "Forward returned to /checkout");

                // Return to dashboard and run inspect -> fill-form -> click -> scroll -> screenshot
                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "navigate",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = $"{fixtureBaseUrl}/workspace-dashboard"
                }), "navigate back to dashboard");

                var inspectData = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "inspect",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope"
                }), "browser-tool inspect");
                ctx.Contains(inspectData.GetRawText(), "search-filter", "DOM/accessibility inspection includes #search-filter");

                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "fill-form",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["fields-json"] = """{"#search-filter":"enterprise-audit"}"""
                }), "browser-tool fill-form");

                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "click",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["selector"] = "#apply-filter-btn"
                }), "browser-tool click #apply-filter-btn");

                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "scroll",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["delta-y"] = "240"
                }), "browser-tool scroll");

                var shotData = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "screenshot",
                    ["session-id"] = loopSid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope"
                }), "browser-tool screenshot");
                var shotPath = ctx.NotNullOrWhiteSpace(JsonWire.GetString(shotData, "snapshotFullPath"), "snapshotFullPath");
                VerifyValidPngOnDisk(ctx, shotPath, minWidth: 100, minHeight: 100);

                // 2. Live Edge/Chromium dedicated profile launch over real CDP (when installed on Windows host)
                var liveChromiumExe = TryDiscoverHostChromiumExecutable();
                if (liveChromiumExe is not null)
                {
                    int livePid = 0;
                    string? liveSid = null;
                    try
                    {
                        var liveLaunch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                        {
                            ["action"] = "launch",
                            ["project-id"] = projId,
                            ["profile-name"] = "e2e-live-chromium",
                            ["browser-exe"] = liveChromiumExe,
                            ["headless"] = "true",
                            ["url"] = $"{fixtureBaseUrl}/workspace-dashboard"
                        }, TimeSpan.FromSeconds(20)), "launch live Edge/Chromium over real CDP");

                        liveSid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(liveLaunch, "sessionId", "id"), "liveSid");
                        livePid = JsonWire.GetInt32(liveLaunch, "browserPid") ?? 0;
                        ctx.Require(livePid > 0 && TestContext.IsProcessAlive(livePid), $"Live Chromium PID {livePid} running");

                        var liveInspect = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                        {
                            ["tool"] = "inspect",
                            ["session-id"] = liveSid,
                            ["project-id"] = projId,
                            ["policy"] = "auto_within_project_scope"
                        }, TimeSpan.FromSeconds(15)), "inspect live Chromium DOM");
                        ctx.Contains(liveInspect.GetRawText(), "search-filter", "Live Chromium inspected #search-filter");

                        var liveShot = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                        {
                            ["tool"] = "screenshot",
                            ["session-id"] = liveSid,
                            ["project-id"] = projId,
                            ["policy"] = "auto_within_project_scope"
                        }, TimeSpan.FromSeconds(15)), "screenshot live Chromium");
                        VerifyValidPngOnDisk(ctx, ctx.NotNullOrWhiteSpace(JsonWire.GetString(liveShot, "snapshotFullPath"), "liveSnapshotPath"), 100, 100);

                        ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                        {
                            ["action"] = "close",
                            ["session-id"] = liveSid
                        }, TimeSpan.FromSeconds(15)), "close live Chromium session");
                        liveSid = null;

                        await ctx.AssertProcessExitedAsync(livePid, TimeSpan.FromSeconds(8), "Live Chromium process terminated on session close");
                        livePid = 0;
                    }
                    finally
                    {
                        if (liveSid is not null)
                        {
                            try { await ctx.BatchAsync("browser-session", new Dictionary<string, string?> { ["action"] = "close", ["session-id"] = liveSid }); } catch { }
                        }
                        if (livePid > 0)
                        {
                            TestContext.TryKillProcessById(livePid);
                        }
                    }
                }

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close",
                    ["session-id"] = loopSid
                }), "close loopback session");
            }),

        new(
            "T1-F23-M8-02",
            1,
            ["F23"],
            "M8 browser takeover/resume, sign-in & CAPTCHA handoff (sensitive_handoff_required), consequential POST preview/deny/approve, and mid-input stop",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8BrowserTakeoverProj", rootPath: null);
                var launch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["profile-name"] = "takeover-profile",
                    ["use-loopback-fixture"] = "true"
                }), "launch browser");
                var sid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(launch, "sessionId", "id"), "sid");
                var baseUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(launch, "fixtureBaseUrl"), "baseUrl");

                // 1. Manual Take over blocks agent browser_click with browser_takeover_active; Resume refreshes context
                var tookOver = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "takeover",
                    ["session-id"] = sid,
                    ["reason"] = "User reviewing page manually"
                }), "takeover");
                ctx.Equal(JsonWire.GetString(tookOver, "status"), "takeover_active", "Session enters takeover_active");

                var blockedDuringTakeover = await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "click",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["selector"] = "#apply-filter-btn"
                });
                ctx.RequireError(blockedDuringTakeover, "browser_takeover_active", "Agent browser-tool blocked while user takeover active");

                var resumed = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["session-id"] = sid
                }), "resume from takeover");
                ctx.Equal(JsonWire.GetString(resumed, "status"), "connected", "Session resumed to connected");

                // 2. Password / Sign-in & CAPTCHA handoff -> sensitive_handoff_required without typing or storing secrets
                const string secretPasswordCanary = "NEVER_TYPE_OR_PERSIST_PW_CANARY_90210";
                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "navigate",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = $"{baseUrl}/login"
                }), "navigate /login");

                var loginHandoff = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "type",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["selector"] = "#password",
                    ["text"] = secretPasswordCanary
                }), "type into #password triggers handoff");
                ctx.Equal(JsonWire.GetBool(loginHandoff, "pausedForUserHandoff"), true, "Paused for sign-in user handoff");
                ctx.Equal(JsonWire.GetString(loginHandoff, "errorCode"), "sensitive_handoff_required", "errorCode == sensitive_handoff_required");
                ctx.DoesNotContain(loginHandoff.GetRawText(), secretPasswordCanary, "Password canary omitted from handoff response");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["session-id"] = sid
                }), "resume after login handoff");

                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "navigate",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = $"{baseUrl}/captcha"
                }), "navigate /captcha");

                var captchaHandoff = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "click",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["selector"] = "#captcha-verify-btn"
                }), "click #captcha-verify-btn triggers CAPTCHA handoff");
                ctx.Equal(JsonWire.GetBool(captchaHandoff, "pausedForUserHandoff"), true, "Paused for CAPTCHA handoff");
                ctx.Equal(JsonWire.GetString(captchaHandoff, "errorCode"), "sensitive_handoff_required", "CAPTCHA errorCode == sensitive_handoff_required");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["session-id"] = sid
                }), "resume after captcha handoff");

                // 3. Consequential POST submission gate (/checkout): discloses method/destination/payload, supports deny then approve
                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "navigate",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = $"{baseUrl}/checkout"
                }), "navigate /checkout");

                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "fill-form",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["fields-json"] = """{"#checkout-amount":"$129.00","#checkout-notes":"ops@kittex.local"}"""
                }), "fill checkout fields");

                var subPause1 = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "click",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["selector"] = "#place-order-btn"
                }), "click #place-order-btn pauses for consequential submission");
                ctx.Equal(JsonWire.GetBool(subPause1, "pausedForSubmissionApproval"), true, "Paused for consequential submission approval");
                ctx.Equal(JsonWire.GetString(subPause1, "errorCode"), "consequential_submission_approval_required", "consequential_submission_approval_required");
                ctx.Contains(subPause1.GetRawText(), "/checkout/submit", "Submission preview discloses destination URL");
                ctx.Contains(subPause1.GetRawText(), "129.00", "Submission preview discloses payload amount");

                var deniedSub = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "deny-submit",
                    ["session-id"] = sid,
                    ["reason"] = "User rejected checkout amount"
                }), "deny consequential submit");
                ctx.DoesNotContain(JsonWire.GetString(deniedSub, "activeUrl"), "confirmed", "Denying submission did NOT submit order");

                var subPause2 = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "click",
                    ["session-id"] = sid,
                    ["project-id"] = projId,
                    ["policy"] = "auto_within_project_scope",
                    ["selector"] = "#place-order-btn"
                }), "re-trigger consequential submit");
                ctx.Equal(JsonWire.GetBool(subPause2, "pausedForSubmissionApproval"), true, "Second submission paused");

                var approvedSub = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "approve-submit",
                    ["session-id"] = sid
                }), "approve consequential submit");
                ctx.Equal(JsonWire.GetString(approvedSub, "status"), "connected", "Approved submission completed");

                // 4. Mid-input stop halts remaining typed characters immediately (tested over delayed loopback CDP WebSocket)
                await using (var slowCdp = new E2ESlowTypingCdpServer(perKeyDelayMs: 25))
                {
                    var attachSlow = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                    {
                        ["action"] = "attach",
                        ["project-id"] = projId,
                        ["cdp-url"] = slowCdp.EndpointUrl,
                        ["profile-name"] = "slow-type-stop"
                    }), "attach slow CDP fixture");
                    var slowSid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(attachSlow, "sessionId", "id"), "slowSid");

                    const string fullTypePayload = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
                    var midStopResp = await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                    {
                        ["tool"] = "type",
                        ["session-id"] = slowSid,
                        ["project-id"] = projId,
                        ["policy"] = "auto_within_project_scope",
                        ["selector"] = "#search-filter",
                        ["text"] = fullTypePayload,
                        ["stop-after-ms"] = "65"
                    });
                    // Either returns halted outcome or cancelled/stopped error, and slowCdp received strictly fewer characters than fullTypePayload
                    int typedCount = slowCdp.TypedText.Length;
                    ctx.Require(
                        typedCount >= 1 && typedCount < fullTypePayload.Length,
                        $"Mid-input stop must halt remaining characters immediately (typed {typedCount} of {fullTypePayload.Length}: '{slowCdp.TypedText}', raw={midStopResp.RawJson})");

                    ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                    {
                        ["action"] = "close",
                        ["session-id"] = slowSid
                    }), "close slowSid");
                }

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close",
                    ["session-id"] = sid
                }), "close sid");
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, secretPasswordCanary);
            }),

        new(
            "T1-F23-M8-03",
            1,
            ["F23"],
            "M8 Windows UIA, Screen Capture & Computer Use on live external Win32 target window with per-app grants (once, app_window, process_executable, full_desktop) and DesktopSessionLock",
            async ctx =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    ctx.Require(true, "Skipped Win32 UIA window test on non-Windows OS");
                    return;
                }

                var projId = await ctx.CreateProjectAsync("M8UiaComputerUseProj", rootPath: null);
                using var targetWin = E2EWin32TargetWindow.Create("Kittex E2E Target Utility");
                long hwnd = targetWin.Hwnd;
                ctx.Require(hwnd != 0, "Created external Win32 test window");

                // 1. Window discovery via uia-control --action list-windows
                var listWin = ctx.RequireOk(await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                {
                    ["action"] = "list-windows",
                    ["window-title"] = "Kittex E2E Target Utility"
                }), "uia-control list-windows");
                ctx.Require(JsonWire.GetArray(listWin, "windows").Count >= 1, "Discovered live E2E target window");

                // 2. Ungranted inspect pauses with awaiting_approval -> grant 'once' -> resume -> consumes 'once' grant
                var pausedInspect = ctx.RequireOk(await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                {
                    ["action"] = "inspect",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["project-id"] = projId
                }), "ungranted uia-control inspect pauses");
                ctx.Equal(JsonWire.GetBool(pausedInspect, "pausedForApproval"), true, "Ungranted UIA inspect paused for approval");
                var traceId1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pausedInspect, "traceId"), "traceId1");

                ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["trace-id"] = traceId1,
                    ["scope-kind"] = "once",
                    ["decision"] = "allow"
                }), "grant once for traceId1");

                var resumedInspect = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["trace-id"] = traceId1
                }), "resume traceId1");
                ctx.Equal(JsonWire.GetString(resumedInspect, "status"), "completed", "Resumed UIA inspect completed");

                // Next call pauses again because 'once' grant was consumed
                var pausedAgain = ctx.RequireOk(await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                {
                    ["action"] = "inspect",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["project-id"] = projId
                }), "second inspect pauses after once grant consumed");
                ctx.Equal(JsonWire.GetBool(pausedAgain, "pausedForApproval"), true, "Once grant consumed after single operation");

                // 3. Record app_window grant -> verify UIA inspect, invoke, set_value, and toggle on real Win32 controls!
                var appGrant = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["scope-kind"] = "app_window",
                    ["decision"] = "allow"
                }), "grant app_window");
                var appGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(appGrant, "grantId", "id"), "appGrantId");

                var treeData = ctx.RequireOk(await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                {
                    ["action"] = "inspect",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["project-id"] = projId,
                    ["max-depth"] = "5"
                }), "uia-control inspect under app_window grant");
                ctx.Contains(treeData.GetRawText(), "Run Action", "UIA tree exposes 'Run Action' button");

                var invokeOut = ctx.RequireOk(await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                {
                    ["action"] = "act",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["uia-action"] = "invoke",
                    ["control-name"] = "Run Action",
                    ["project-id"] = projId
                }), "uia-control act invoke");
                ctx.Equal(JsonWire.GetString(invokeOut, "status"), "completed", "UIA invoke completed");
                ctx.Require(targetWin.InvokeClicks >= 1, "Win32 button received BN_CLICKED via UIA InvokePattern");

                var setValOut = ctx.RequireOk(await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                {
                    ["action"] = "act",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["uia-action"] = "set_value",
                    ["automation-id"] = "102",
                    ["value"] = "UIA-Semantic-Value-42",
                    ["project-id"] = projId
                }), "uia-control act set_value");
                ctx.Equal(JsonWire.GetString(setValOut, "status"), "completed", "UIA set_value completed");
                ctx.Equal(targetWin.ReadEditText(), "UIA-Semantic-Value-42", "Win32 EDIT updated via UIA ValuePattern");

                var toggleOut = ctx.RequireOk(await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                {
                    ["action"] = "act",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["uia-action"] = "toggle",
                    ["control-name"] = "Enable Audit",
                    ["project-id"] = projId
                }), "uia-control act toggle");
                ctx.Equal(JsonWire.GetString(toggleOut, "status"), "completed", "UIA toggle completed");
                ctx.Equal(targetWin.IsCheckboxChecked(), true, "Win32 checkbox toggled ON via UIA TogglePattern");

                // 4. Revoke app_window grant, record process_executable & full_desktop grants, verify screen-capture + computer-use move/click + lock release
                ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "revoke-grant",
                    ["grant-id"] = appGrantId
                }), "revoke appGrantId");

                var procGrant = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["scope-kind"] = "process_executable",
                    ["decision"] = "allow"
                }), "grant process_executable");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(procGrant, "grantId", "id"), "procGrantId");

                var winCap = ctx.RequireOk(await ctx.BatchAsync("screen-capture", new Dictionary<string, string?>
                {
                    ["scope"] = "window",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["highlight-x"] = "60",
                    ["highlight-y"] = "35",
                    ["project-id"] = projId,
                    ["require-grant"] = "true"
                }), "screen-capture window");
                VerifyValidPngOnDisk(ctx, ctx.NotNullOrWhiteSpace(JsonWire.GetString(winCap, "fullBlobPath"), "winCapPath"), 100, 80);

                var dispCap = ctx.RequireOk(await ctx.BatchAsync("screen-capture", new Dictionary<string, string?>
                {
                    ["scope"] = "display",
                    ["display-index"] = "0",
                    ["project-id"] = projId
                }), "screen-capture display");
                VerifyValidPngOnDisk(ctx, ctx.NotNullOrWhiteSpace(JsonWire.GetString(dispCap, "fullBlobPath"), "dispCapPath"), 200, 200);

                ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["scope-kind"] = "full_desktop",
                    ["decision"] = "allow"
                }), "grant full_desktop");

                targetWin.BringToForegroundBestEffort();
                var cuMove = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["action-kind"] = "move",
                    ["hwnd"] = hwnd.ToString(CultureInfo.InvariantCulture),
                    ["x"] = "50",
                    ["y"] = "35",
                    ["project-id"] = projId,
                    ["pause-on-missing-grant"] = "false"
                }), "computer-use move");
                ctx.DoesNotContain(JsonWire.GetString(cuMove, "errorCode") ?? "", "user_intervention_detected", "Synthesized input never self-triggers user_intervention_detected");

                var lockStatus = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "lock-status"
                }), "computer-use lock-status");
                ctx.Equal(JsonWire.GetBool(lockStatus, "isHeldInProcess"), false, "DesktopSessionLock released cleanly after action");
            }),

        new(
            "T1-F23-M8-04",
            1,
            ["F23"],
            "M8 rootless & external host-file read/list/stat/write/mkdir/copy/move/delete/execute with scoped directory grants, destructive confirmation resume, and undo backup preservation",
            async ctx =>
            {
                var rootlessProjId = await ctx.CreateProjectAsync("M8RootlessHostProj", rootPath: null);
                var hostSandbox = ctx.CreateSubdirectory("host-ops");

                // Grant read, write, organize, delete, and execute on hostSandbox (without pre-confirming destructive)
                foreach (var cap in new[] { "read", "write", "organize", "delete", "execute" })
                {
                    ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                    {
                        ["action"] = "grant",
                        ["project-id"] = rootlessProjId,
                        ["capability"] = cap,
                        ["scope-kind"] = "directory",
                        ["path"] = hostSandbox,
                        ["decision"] = "allow",
                        ["confirm-destructive"] = "false"
                    }), $"grant {cap} on hostSandbox");
                }

                // 1. mkdir + new-file write + read + list + stat + copy + move on a rootless project
                var subDir = Path.Combine(hostSandbox, "reports");
                ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "mkdir",
                    ["path"] = subDir,
                    ["project-id"] = rootlessProjId
                }), "host-file mkdir");
                ctx.Require(Directory.Exists(subDir), "mkdir created reports directory");

                var reportPath = Path.Combine(subDir, "q4-summary.txt");
                var writeNew = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "write",
                    ["path"] = reportPath,
                    ["content"] = "Q4 Revenue: $1.2M\n",
                    ["project-id"] = rootlessProjId
                }), "host-file write new file");
                ctx.Equal(JsonWire.GetBool(writeNew, "actionCompleted"), true, "New file write completed");

                var readOut = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "read",
                    ["path"] = reportPath,
                    ["project-id"] = rootlessProjId
                }), "host-file read");
                ctx.Contains(JsonWire.GetString(readOut, "content"), "Q4 Revenue: $1.2M", "host-file read returned file content");

                var listOut = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["path"] = subDir,
                    ["project-id"] = rootlessProjId
                }), "host-file list");
                ctx.Contains(listOut.GetRawText(), "q4-summary.txt", "host-file list includes q4-summary.txt");

                var statOut = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "stat",
                    ["path"] = reportPath,
                    ["project-id"] = rootlessProjId
                }), "host-file stat");
                ctx.Equal(JsonWire.GetBool(statOut, "actionCompleted"), true, "host-file stat succeeded");

                var copiedPath = Path.Combine(subDir, "q4-summary-copy.txt");
                ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "copy",
                    ["path"] = reportPath,
                    ["dest-path"] = copiedPath,
                    ["project-id"] = rootlessProjId
                }), "host-file copy");
                ctx.Require(File.Exists(copiedPath), "Copied file exists");

                var movedPath = Path.Combine(hostSandbox, "q4-summary-archived.txt");
                ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "move",
                    ["path"] = copiedPath,
                    ["dest-path"] = movedPath,
                    ["project-id"] = rootlessProjId
                }), "host-file move");
                ctx.Require(!File.Exists(copiedPath) && File.Exists(movedPath), "Moved file relocated cleanly");

                // 2. Overwriting existing file pauses in awaiting_destructive_confirm -> resume with --confirm-destructive true preserves undo backup
                var overwritePaused = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "write",
                    ["path"] = reportPath,
                    ["content"] = "Q4 Revenue: $1.45M (Audited)\n",
                    ["project-id"] = rootlessProjId,
                    ["confirm-destructive"] = "false"
                }), "overwrite pauses for destructive confirm");
                ctx.Equal(JsonWire.GetBool(overwritePaused, "pausedForDestructiveConfirm"), true, "Overwrite paused for destructive confirmation");
                ctx.Equal(await File.ReadAllTextAsync(reportPath, Utf8NoBom), "Q4 Revenue: $1.2M\n", "File untouched before confirmation");

                var overwriteConfirmed = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["journal-id"] = JsonWire.GetString(overwritePaused, "journalId"),
                    ["confirm-destructive"] = "true"
                }), "confirm overwrite");
                ctx.Equal(JsonWire.GetBool(overwriteConfirmed, "actionCompleted"), true, "Confirmed overwrite completed");
                var undoBackup = ctx.NotNullOrWhiteSpace(JsonWire.GetString(overwriteConfirmed, "undoBackupPath"), "undoBackupPath");
                ctx.Require(File.Exists(undoBackup), "Undo backup preserved for overwritten host file");

                // 3. Delete pauses in awaiting_destructive_confirm -> resume deletes & backs up
                var deletePaused = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "delete",
                    ["path"] = movedPath,
                    ["project-id"] = rootlessProjId
                }), "delete pauses for destructive confirm");
                ctx.Equal(JsonWire.GetBool(deletePaused, "pausedForDestructiveConfirm"), true, "Delete paused for destructive confirmation");
                ctx.Require(File.Exists(movedPath), "Target still exists before delete confirmation");

                var deleteConfirmed = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["journal-id"] = JsonWire.GetString(deletePaused, "journalId"),
                    ["confirm-destructive"] = "true"
                }), "confirm delete");
                ctx.Equal(JsonWire.GetBool(deleteConfirmed, "actionCompleted"), true, "Confirmed delete completed");
                ctx.Require(!File.Exists(movedPath), "Deleted file removed after confirmation");

                // 4. Execute host binary (hostname.exe) with explicit destructive confirmation
                var hostnameExe = Path.Combine(Environment.SystemDirectory, "hostname.exe");
                ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = rootlessProjId,
                    ["capability"] = "execute",
                    ["scope-kind"] = "directory",
                    ["path"] = Environment.SystemDirectory,
                    ["decision"] = "allow",
                    ["confirm-destructive"] = "true"
                }), "grant execute on SystemDirectory");

                var execOut = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "execute",
                    ["path"] = hostnameExe,
                    ["working-dir"] = hostSandbox,
                    ["project-id"] = rootlessProjId,
                    ["confirm-destructive"] = "true"
                }), "host-file execute hostname.exe");
                ctx.Equal(JsonWire.GetInt32(execOut, "exitCode"), 0, "hostname.exe exitCode == 0");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(execOut, "stdout"), "hostname.exe stdout non-empty");
            }),

        new(
            "T1-F23-M8-05",
            1,
            ["F23"],
            "M8 PowerShell disclosure, policy approvals, live stdout/stderr streaming, and child + grandchild process-tree termination on stop and automation-stop",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8PowerShellProj", ctx.WorkspaceDir);

                // 1. Pre-execution preview discloses command, workingDirectory, and expectedEffects with executionCount == 0
                var preview = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = projId,
                    ["working-dir"] = ctx.WorkspaceDir,
                    ["command"] = "Write-Output 'PREVIEW_CHECK'",
                    ["expected-effects"] = "Read-only stdout verification in workspace"
                }), "powershell-run preview");
                ctx.Equal(JsonWire.GetString(preview, "status"), "previewed", "Preview status == previewed");
                ctx.Contains(JsonWire.GetString(preview, "expectedEffects"), "Read-only stdout verification", "Discloses expectedEffects");
                ctx.EqualPath(JsonWire.GetString(preview, "workingDirectory"), ctx.WorkspaceDir, "Discloses workingDirectory");

                // 2. AskBeforeEditsAndCommands pauses for approval -> grant PowerShell -> start preview -> captures stdout & stderr + mirrors to work-terminal
                var askPaused = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["project-id"] = projId,
                    ["working-dir"] = ctx.WorkspaceDir,
                    ["command"] = "[Console]::Out.WriteLine('PS_STDOUT_OK'); [Console]::Error.WriteLine('PS_STDERR_OK')",
                    ["expected-effects"] = "Emit stdout and stderr markers",
                    ["policy"] = "ask_before_edits_and_commands"
                }), "powershell-run ask policy pauses");
                ctx.Equal(JsonWire.GetBool(askPaused, "pausedForApproval"), true, "Paused under ask_before_edits_and_commands");
                var askJournalId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(askPaused, "journalId"), "askJournalId");

                var psGrant = ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["capability"] = "powershell",
                    ["scope-kind"] = "directory",
                    ["path"] = ctx.WorkspaceDir,
                    ["decision"] = "allow"
                }), "grant powershell on WorkspaceDir");
                var psGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(psGrant, "grantId", "id"), "psGrantId");

                ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "start",
                    ["journal-id"] = askJournalId,
                    ["grant-id"] = psGrantId
                }), "start approved powershell journal");

                var completedRun = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "wait",
                    ["journal-id"] = askJournalId,
                    ["timeout-ms"] = "10000"
                }), "wait for powershell journal");
                ctx.Equal(JsonWire.GetString(completedRun, "status"), "completed", "PowerShell run completed");
                ctx.Contains(JsonWire.GetString(completedRun, "stdout"), "PS_STDOUT_OK", "Captured PowerShell stdout");
                ctx.Contains(JsonWire.GetString(completedRun, "stderr"), "PS_STDERR_OK", "Captured PowerShell stderr");

                var termStatus = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["action"] = "status",
                    ["project-id"] = projId,
                    ["command-run-id"] = JsonWire.GetString(completedRun, "commandRunId")
                }), "work-terminal mirrors PowerShell run");
                ctx.Contains(termStatus.GetRawText(), "PS_STDOUT_OK", "Activity -> Terminal mirrors PowerShell stdout");

                // 3. Child + Grandchild process-tree termination on powershell-run --action stop AND automation-stop!
                int childPid1 = 0, grandchildPid1 = 0, childPid2 = 0, grandchildPid2 = 0;
                try
                {
                    var gcFile1 = Path.Combine(ctx.ExternalDir, "ps_gc_stop.pid");
                    var script1 = Path.Combine(ctx.WorkspaceDir, "spawn_gc_1.ps1");
                    await File.WriteAllTextAsync(script1, $$"""
                        $gc = Start-Process -FilePath "$PSHome\powershell.exe" -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60' -PassThru -WindowStyle Hidden
                        [System.IO.File]::WriteAllText('{{gcFile1.Replace("'", "''")}}', $gc.Id.ToString())
                        Start-Sleep -Seconds 60
                        """, Utf8NoBom);

                    var started1 = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["project-id"] = projId,
                        ["script-path"] = script1,
                        ["working-dir"] = ctx.WorkspaceDir,
                        ["expected-effects"] = "Spawn grandchild for stop test",
                        ["grant-id"] = psGrantId
                    }), "start script1");
                    var jid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(started1, "journalId"), "jid1");
                    childPid1 = JsonWire.GetInt32(started1, "pid") ?? 0;
                    grandchildPid1 = await ctx.WaitForPidFileAsync(gcFile1, TimeSpan.FromSeconds(8));

                    var stopped1 = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                    {
                        ["action"] = "stop",
                        ["journal-id"] = jid1
                    }), "stop jid1");
                    ctx.Equal(JsonWire.GetString(stopped1, "status"), "stopped", "Journal 1 stopped");
                    await ctx.AssertProcessExitedAsync(childPid1, TimeSpan.FromSeconds(5), "PowerShell child 1 killed on stop");
                    await ctx.AssertProcessExitedAsync(grandchildPid1, TimeSpan.FromSeconds(5), "PowerShell grandchild 1 killed on stop");
                    childPid1 = grandchildPid1 = 0;

                    var gcFile2 = Path.Combine(ctx.ExternalDir, "ps_gc_emg.pid");
                    var script2 = Path.Combine(ctx.WorkspaceDir, "spawn_gc_2.ps1");
                    await File.WriteAllTextAsync(script2, $$"""
                        $gc = Start-Process -FilePath "$PSHome\powershell.exe" -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60' -PassThru -WindowStyle Hidden
                        [System.IO.File]::WriteAllText('{{gcFile2.Replace("'", "''")}}', $gc.Id.ToString())
                        Start-Sleep -Seconds 60
                        """, Utf8NoBom);

                    var started2 = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["project-id"] = projId,
                        ["script-path"] = script2,
                        ["working-dir"] = ctx.WorkspaceDir,
                        ["expected-effects"] = "Spawn grandchild for automation-stop test",
                        ["grant-id"] = psGrantId
                    }), "start script2");
                    childPid2 = JsonWire.GetInt32(started2, "pid") ?? 0;
                    grandchildPid2 = await ctx.WaitForPidFileAsync(gcFile2, TimeSpan.FromSeconds(8));

                    var emgStop = ctx.RequireOk(await ctx.BatchAsync("automation-stop", new Dictionary<string, string?>
                    {
                        ["reason"] = "keyboard_stop"
                    }), "automation-stop");
                    ctx.Require((JsonWire.GetInt32(emgStop, "stoppedHostProcesses") ?? 0) >= 1, "automation-stop stopped active PowerShell tree");
                    await ctx.AssertProcessExitedAsync(childPid2, TimeSpan.FromSeconds(5), "PowerShell child 2 killed on automation-stop");
                    await ctx.AssertProcessExitedAsync(grandchildPid2, TimeSpan.FromSeconds(5), "PowerShell grandchild 2 killed on automation-stop");
                    childPid2 = grandchildPid2 = 0;
                }
                finally
                {
                    TestContext.TryKillProcessById(childPid1);
                    TestContext.TryKillProcessById(grandchildPid1);
                    TestContext.TryKillProcessById(childPid2);
                    TestContext.TryKillProcessById(grandchildPid2);
                }
            }),

        new(
            "T1-F23-M8-06",
            1,
            ["F23"],
            "M8 voice-input microphone discovery, local 16 kHz WAV & loopback provider transcription into editable composer draft (autoSent=false), cold-restart disclosure persistence, and opt-in Chat browser tool loop",
            async ctx =>
            {
                await using var voiceServer = new E2ELoopbackVoiceServer("sk-e2e-voice-token", "Provider transcribed quarterly variance prompt");
                var wavPath = Path.Combine(ctx.WorkspaceDir, "sample-16k-mono.wav");
                await File.WriteAllBytesAsync(wavPath, CreateSynthetic16kMonoWavBytes(durationMs: 250), CancellationToken.None);

                var projId = await ctx.CreateProjectAsync("M8VoiceAndChatProj", ctx.WorkspaceDir);
                var threadResp = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["title"] = "Voice Composer Thread"
                }), "thread-create");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(threadResp, "threadId", "id"), "threadId");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "voice-whisper-conn",
                    ["name"] = "Loopback Whisper",
                    ["provider"] = "compatible",
                    ["model"] = "gpt-4o-mini-transcribe",
                    ["endpoint-url"] = voiceServer.BaseUrlV1,
                    ["api-key"] = "sk-e2e-voice-token"
                }), "save voice-whisper-conn");

                // 1. Device discovery & status disclosures
                var devicesResp = ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "devices"
                }), "voice-input devices");
                var devices = JsonWire.GetArray(devicesResp, "devices");
                ctx.Require(devices.Count >= 1, "At least 1 microphone device reported (physical or deterministic fallback)");
                var selectedMicId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(devices[0], "deviceId"), "selectedMicId");

                // 2. Configure local mode with acknowledged disclosure & transcribe WAV into editable thread draft (autoSent == false)
                var cfgLocal = ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "configure",
                    ["device-id"] = selectedMicId,
                    ["mode"] = "local",
                    ["acknowledge-local-disclosure"] = "true"
                }), "configure local voice");
                ctx.Equal(JsonWire.GetBool(cfgLocal, "disclosureAcknowledgedLocal"), true, "Local disclosure acknowledged");

                var localDict = ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "dictate",
                    ["mode"] = "local",
                    ["wav-path"] = wavPath,
                    ["simulate-transcript"] = "Local offline dictation note.",
                    ["thread-id"] = threadId
                }), "dictate local WAV");
                ctx.Equal(JsonWire.GetBool(localDict, "autoSent"), false, "Dictation NEVER auto-sends prompt");
                ctx.Equal(JsonWire.GetString(localDict, "composerDraft"), "Local offline dictation note.", "Draft populated with local transcript");

                // 3. Configure provider mode & transcribe multipart WAV over loopback /v1/audio/transcriptions (appends to unsent draft!)
                ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "configure",
                    ["mode"] = "provider",
                    ["connection-id"] = "voice-whisper-conn",
                    ["acknowledge-provider-disclosure"] = "true"
                }), "configure provider voice");

                var provDict = ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "dictate",
                    ["mode"] = "provider",
                    ["connection-id"] = "voice-whisper-conn",
                    ["wav-path"] = wavPath,
                    ["thread-id"] = threadId
                }), "dictate provider WAV");
                ctx.Equal(JsonWire.GetBool(provDict, "autoSent"), false, "Provider dictation NEVER auto-sends");
                ctx.Contains(JsonWire.GetString(provDict, "composerDraft"), "Local offline dictation note.", "Preserves prior unsent draft");
                ctx.Contains(JsonWire.GetString(provDict, "composerDraft"), "Provider transcribed quarterly variance prompt", "Appends provider transcript");
                ctx.Equal(voiceServer.RequestCount, 1, "Loopback /v1/audio/transcriptions received 1 multipart upload");

                // 4. Cold restart CLI session -> verify mic & disclosure settings persist in SQLite!
                await ctx.RestartAsync();
                var statusAfterRestart = ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "status"
                }), "voice-input status after cold restart");
                var persistedSettings = JsonWire.UnwrapObject(statusAfterRestart, "settings");
                ctx.Equal(JsonWire.GetString(persistedSettings, "selectedDeviceId"), selectedMicId, "Selected mic persisted across restart");
                ctx.Equal(JsonWire.GetBool(persistedSettings, "disclosureAcknowledgedLocal"), true, "Local disclosure persisted across restart");
                ctx.Equal(JsonWire.GetBool(persistedSettings, "disclosureAcknowledgedProvider"), true, "Provider disclosure persisted across restart");

                // 5. Opt-in Chat mode browser_* tool loop (--enable-automation-tools true)
                using var chatLlm = ctx.StartLoopbackServer();
                var loop = new M8OpenAiToolLoopController(chatLlm);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-chat-browser",
                    ["name"] = "OpenAI Chat Browser",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = chatLlm.BaseUrl,
                    ["api-key"] = "sk-chat-browser"
                }), "save oa-chat-browser");

                var chatLaunch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["use-loopback-fixture"] = "true"
                }), "launch browser for Chat turn");
                var chatSid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(chatLaunch, "sessionId", "id"), "chatSid");
                var chatFixtureUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(chatLaunch, "fixtureBaseUrl"), "chatFixtureUrl");

                loop.EnqueueToolCall("browser_navigate", new { sessionId = chatSid, url = $"{chatFixtureUrl}/workspace-dashboard" });
                loop.EnqueueToolCall("browser_inspect", new { sessionId = chatSid });
                loop.EnqueueAssistantReply("Inspected workspace dashboard via Chat browser tools.");

                var chatTurn = ctx.RequireOk(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["connection-id"] = "oa-chat-browser",
                    ["enable-automation-tools"] = "true",
                    ["prompt"] = "Open the workspace dashboard and summarize its controls."
                }), "chat-artifact-turn with --enable-automation-tools true");
                ctx.Contains(JsonWire.GetString(chatTurn, "replyText", "assistantText"), "Inspected workspace dashboard", "Chat browser tool loop completed");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close",
                    ["session-id"] = chatSid
                }), "close chatSid");
            }),

        new(
            "T1-F23-M8-07",
            1,
            ["F23"],
            "m8-session-grant-dedup & m8-takeover-clarity: browser-tool session launch reuses live thread/project session unless --force-new-session true, navigates on URL change without clobbering on about:blank, and supports browser-session/computer-use focus & takeover --focus true",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8DedupAndFocusProj", rootPath: null);
                var threadResp = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["title"] = "Dedup Browser Thread"
                }), "thread-create");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(threadResp, "threadId", "id"), "threadId");

                // 1. Initial launch via browser-session -> obtain fixtureBaseUrl
                var firstLaunch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["profile-name"] = "e2e-dedup-prof",
                    ["use-loopback-fixture"] = "true"
                }), "initial browser-session launch");
                var sid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(firstLaunch, "sessionId", "id"), "sid1");
                var fixtureBaseUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(firstLaunch, "fixtureBaseUrl"), "fixtureBaseUrl");

                // 2. Subsequent browser-tool --tool session --action launch WITHOUT force-new-session -> reuses sid1 & navigates to /checkout!
                var reusedNav = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "session",
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["profile-name"] = "e2e-dedup-prof",
                    ["use-loopback-fixture"] = "true",
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = $"{fixtureBaseUrl}/checkout"
                }), "deduplicated browser_session(launch) with /checkout");
                ctx.Equal(JsonWire.GetBool(reusedNav, "reused"), true, "reused == true on matching thread/project launch");
                ctx.Equal(JsonWire.GetString(reusedNav, "sessionId"), sid1, "Reused existing sessionId sid1");
                ctx.Contains(JsonWire.GetString(reusedNav, "activeUrl"), "/checkout", "Reused launch navigated active tab to /checkout");

                // 3. Subsequent launch with url='about:blank' reuses sid1 WITHOUT clobbering /checkout!
                var reusedBlank = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "session",
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["profile-name"] = "e2e-dedup-prof",
                    ["use-loopback-fixture"] = "true",
                    ["policy"] = "auto_within_project_scope",
                    ["url"] = "about:blank"
                }), "deduplicated browser_session(launch) with about:blank");
                ctx.Equal(JsonWire.GetBool(reusedBlank, "reused"), true, "reused == true on about:blank");
                ctx.Equal(JsonWire.GetString(reusedBlank, "sessionId"), sid1, "Still sid1");
                ctx.Contains(JsonWire.GetString(reusedBlank, "activeUrl"), "/checkout", "about:blank did not overwrite /checkout");

                // 4. Explicit --force-new-session true launches a second distinct session sid2 != sid1!
                var forcedNew = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "session",
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["thread-id"] = threadId,
                    ["profile-name"] = "e2e-dedup-prof",
                    ["use-loopback-fixture"] = "true",
                    ["force-new-session"] = "true",
                    ["policy"] = "auto_within_project_scope"
                }), "force-new-session true launch");
                ctx.Equal(JsonWire.GetBool(forcedNew, "reused"), false, "reused == false when forceNewSession=true");
                var sid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(forcedNew, "sessionId"), "sid2");
                ctx.NotEqual(sid2, sid1, "forceNewSession=true created distinct sessionId");

                // 5. Exercise m8-takeover-clarity CLI actions: browser-session --action focus, takeover --focus true, resume, and computer-use --action focus
                var focusBrowser = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "focus",
                    ["session-id"] = sid1
                }), "browser-session --action focus");
                ctx.Equal(JsonWire.GetString(focusBrowser, "sessionId"), sid1, "focus returned sid1");

                var takeoverFocus = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "takeover",
                    ["session-id"] = sid1,
                    ["focus"] = "true",
                    ["reason"] = "Foreground live browser for manual checkout verification"
                }), "browser-session --action takeover --focus true");
                ctx.Equal(JsonWire.GetString(takeoverFocus, "status"), "takeover_active", "status == takeover_active");
                ctx.Equal(JsonWire.GetString(takeoverFocus, "takeoverReason"), "Foreground live browser for manual checkout verification", "takeoverReason preserved");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["session-id"] = sid1
                }), "resume sid1");

                if (OperatingSystem.IsWindows())
                {
                    using var win = E2EWin32TargetWindow.Create("M8 Takeover Focus Target");
                    var focusWin = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "focus",
                        ["hwnd"] = win.Hwnd.ToString(CultureInfo.InvariantCulture)
                    }), "computer-use --action focus");
                    ctx.NotNullOrWhiteSpace(JsonWire.GetString(focusWin, "hwnd"), "computer-use focus returned hwnd hex");
                }

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?> { ["action"] = "close", ["session-id"] = sid1 }), "close sid1");
                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?> { ["action"] = "close", ["session-id"] = sid2 }), "close sid2");
            }),

        // ==================== TIER 2: BOUNDARY, CONTENTION & FAULT TESTS (6 tests, F23) ====================
        new(
            "T2-F23-M8-01",
            2,
            ["F23"],
            "M8 browser CDP boundary: refuses non-loopback remote/LAN CDP endpoints with cdp_non_loopback_refused",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8CdpBoundaryProj", rootPath: null);

                foreach (var badUrl in new[]
                {
                    "http://example.com:9222",
                    "http://192.168.1.50:9222",
                    "ws://10.0.0.15:9222/devtools/browser/abc"
                })
                {
                    var resp = await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                    {
                        ["action"] = "attach",
                        ["project-id"] = projId,
                        ["cdp-url"] = badUrl
                    });
                    ctx.RequireError(resp, "cdp_non_loopback_refused", $"Remote/LAN CDP URL '{badUrl}' must be refused");
                }
            }),

        new(
            "T2-F23-M8-02",
            2,
            ["F23"],
            "M8 cross-process DesktopSessionLock contention: concurrent Computer Use / lock acquisition on desktop-session.lock fails immediately with desktop_session_locked and recovers once holder exits",
            async ctx =>
            {
                var holderProfileDir = ctx.ProfileDir;
                // Ensure profile DB is initialized and then close our batch session before spawning external lock holder
                var projId = await ctx.CreateProjectAsync("M8LockContentionProj", rootPath: null);
                ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["scope-kind"] = "full_desktop",
                    ["decision"] = "allow"
                }), "grant full_desktop");
                await ctx.RestartAsync();

                // Use a second CLI profile pointing to a shared desktop-session.lock? Wait: desktop-session.lock lives inside ProfileDir,
                // while workspace.db.lock is ALSO per-ProfileDir! Look: if Process A runs `--cli computer-use --action acquire-lock --hold-ms 4000`
                // on ProfileDir, Process A holds workspace.db open! Wait: does DesktopSessionLock also have a machine-wide or profile lock, OR
                // can Process A hold `desktop-session.lock` directly with FileShare.None (simulating a concurrent desktop automation holder on the profile)
                // OR run in a sub-session? Let's test BOTH:
                // (1) An external OS process holding `<ProfileDir>/desktop-session.lock` exclusively (FileShare.None) while `Kittex.exe --cli` runs `computer-use --action acquire-lock` and `computer-use --action run`!
                var lockFilePath = Path.Combine(holderProfileDir, "desktop-session.lock");
                var readyFile = Path.Combine(ctx.ExternalDir, "lock_holder_ready.txt");
                var psExe = TestContext.ResolveWindowsPowerShellExe();
                var holdScript = Path.Combine(ctx.ExternalDir, "hold_desktop_lock.ps1");
                await File.WriteAllTextAsync(holdScript, $$"""
                    $fs = [System.IO.File]::Open('{{lockFilePath.Replace("'", "''")}}', [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes('{"sessionOwnerId":"ext-proc","processId":' + $PID + '}')
                    $fs.SetLength(0)
                    $fs.Write($bytes, 0, $bytes.Length)
                    $fs.Flush()
                    [System.IO.File]::WriteAllText('{{readyFile.Replace("'", "''")}}', $PID.ToString())
                    Start-Sleep -Seconds 30
                    """, Utf8NoBom);

                using var holderProc = Process.Start(new ProcessStartInfo
                {
                    FileName = psExe,
                    Arguments = $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{holdScript}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                }) ?? throw new InvalidOperationException("Failed to start lock holder process.");

                try
                {
                    _ = await ctx.WaitForPidFileAsync(readyFile, TimeSpan.FromSeconds(8));

                    var lockContention1 = await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "acquire-lock",
                        ["session-owner"] = "second-contender",
                        ["project-id"] = projId
                    });
                    ctx.RequireError(lockContention1, "desktop_session_locked", "acquire-lock while external process holds desktop-session.lock fails with desktop_session_locked");

                    var lockContention2 = await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["action-kind"] = "move",
                        ["x"] = "50",
                        ["y"] = "50",
                        ["project-id"] = projId,
                        ["pause-on-missing-grant"] = "false"
                    });
                    ctx.RequireError(lockContention2, "desktop_session_locked", "computer-use run while external process holds desktop-session.lock fails with desktop_session_locked");

                    // Kill crashed/external holder -> OS releases FileShare.None handle immediately -> lock recovery succeeds!
                    TestContext.TryKillProcessById(holderProc.Id);
                    await ctx.AssertProcessExitedAsync(holderProc.Id, TimeSpan.FromSeconds(5), "External lock holder terminated");

                    var recoveredAcquire = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "acquire-lock",
                        ["session-owner"] = "recovered-owner",
                        ["project-id"] = projId
                    }), "acquire-lock succeeds immediately after crashed holder exits");
                    ctx.Equal(JsonWire.GetBool(recoveredAcquire, "acquired"), true, "Recovered lock acquired");

                    var released = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "release-lock"
                    }), "release-lock");
                    ctx.Equal(JsonWire.GetBool(released, "released"), true, "Lock released cleanly");
                }
                finally
                {
                    TestContext.TryKillProcessById(holderProc.Id);
                }
            }),

        new(
            "T2-F23-M8-03",
            2,
            ["F23"],
            "M8 Computer Use unexpected window focus change (paused_focus_changed / unexpected_focus_change) and user intervention (paused_user_intervened / user_intervention_detected) auto-pause releasing DesktopSessionLock",
            async ctx =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    ctx.Require(true, "Skipped Win32 focus/intervention test on non-Windows OS");
                    return;
                }

                var projId = await ctx.CreateProjectAsync("M8FocusInterventionProj", rootPath: null);
                ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["scope-kind"] = "full_desktop",
                    ["decision"] = "allow"
                }), "grant full_desktop");

                using var winA = E2EWin32TargetWindow.Create("Focus Target Window A");

                // 1. Activate Window B as foreground and run Computer Use against Window A with --activate-window false -> unexpected_focus_change
                using (var winB = E2EWin32TargetWindow.Create("Focus Stealer Window B"))
                {
                    winA.BringToForegroundBestEffort();
                    _ = await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["action-kind"] = "move",
                        ["hwnd"] = winA.Hwnd.ToString(CultureInfo.InvariantCulture),
                        ["x"] = "40",
                        ["y"] = "40",
                        ["session-owner"] = "focus-watch-owner",
                        ["project-id"] = projId,
                        ["pause-on-missing-grant"] = "false"
                    });

                    winB.BringToForegroundBestEffort();
                    var focusResp = await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["action-kind"] = "type",
                        ["hwnd"] = winA.Hwnd.ToString(CultureInfo.InvariantCulture),
                        ["text"] = "ShouldHaltOnUnexpectedFocusChange",
                        ["activate-window"] = "false",
                        ["session-owner"] = "focus-watch-owner",
                        ["project-id"] = projId,
                        ["pause-on-missing-grant"] = "false"
                    });
                    var focusErr = ctx.RequireError(focusResp, "unexpected_focus_change", "computer-use with unexpected focus change");
                    var focusPreview = JsonWire.UnwrapObject(focusErr, "preview");
                    ctx.Equal(JsonWire.GetBool(focusPreview, "pausedForFocusOrIntervention"), true, "Auto-paused on unexpected focus change");
                    ctx.Equal(JsonWire.GetString(focusPreview, "status"), "paused_focus_changed", "status == paused_focus_changed");
                }

                var lockAfterFocusPause = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "lock-status"
                }), "lock-status after focus auto-pause");
                ctx.Equal(JsonWire.GetBool(lockAfterFocusPause, "isHeldInProcess"), false, "DesktopSessionLock released on focus auto-pause");

                // 2. Physical user cursor / window-move intervention auto-pauses with paused_user_intervened / user_intervention_detected
                winA.BringToForegroundBestEffort();
                using var nudgeCts = new CancellationTokenSource();
                var nudgeTask = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(110, nudgeCts.Token).ConfigureAwait(false);
                        bool movedWindowFallback = false;
                        for (int i = 0; i < 6 && !nudgeCts.IsCancellationRequested; i++)
                        {
                            if (!E2EWin32TargetWindow.TryNudgePhysicalCursor(300 + i * 35, 300 + i * 25) && !movedWindowFallback)
                            {
                                movedWindowFallback = true;
                                winA.MoveByOffset(40, 40);
                            }
                            await Task.Delay(35, nudgeCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                });

                CliResponse intervResp;
                try
                {
                    intervResp = await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["action-kind"] = "drag",
                        ["hwnd"] = winA.Hwnd.ToString(CultureInfo.InvariantCulture),
                        ["x"] = "30",
                        ["y"] = "30",
                        ["end-x"] = "200",
                        ["end-y"] = "140",
                        ["steps"] = "70",
                        ["session-owner"] = "interv-watch-owner",
                        ["project-id"] = projId,
                        ["pause-on-missing-grant"] = "false"
                    });
                }
                finally
                {
                    nudgeCts.Cancel();
                    try { await nudgeTask.ConfigureAwait(false); } catch { }
                }

                var intervErr = ctx.RequireError(intervResp, "user_intervention_detected", "computer-use with user intervention");
                var intervPreview = JsonWire.UnwrapObject(intervErr, "preview");
                ctx.Equal(JsonWire.GetBool(intervPreview, "pausedForFocusOrIntervention"), true, "Auto-paused on user intervention");
                ctx.Equal(JsonWire.GetString(intervPreview, "status"), "paused_user_intervened", "status == paused_user_intervened");

                var lockAfterIntervPause = ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "lock-status"
                }), "lock-status after user intervention auto-pause");
                ctx.Equal(JsonWire.GetBool(lockAfterIntervPause, "isHeldInProcess"), false, "DesktopSessionLock released on intervention auto-pause");
            }),

        new(
            "T2-F23-M8-04",
            2,
            ["F23"],
            "M8 destructive host-file boundaries: unconfirmed delete, execute, and existing-file overwrite stop with destructive_confirmation_required even under ElevatedFullAccess",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8DestructiveGuardProj", rootPath: null);
                var sandbox = ctx.CreateSubdirectory("destructive-guard");
                var existingFile = Path.Combine(sandbox, "important-ledger.csv");
                const string originalCsv = "id,amount\n1,5000.00\n";
                await File.WriteAllTextAsync(existingFile, originalCsv, Utf8NoBom);

                // Enable ElevatedFullAccess with warning acknowledged — destructive stops MUST STILL fire!
                ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "set-policy",
                    ["project-id"] = projId,
                    ["mode"] = "elevated_full_access",
                    ["acknowledge-warning"] = "true"
                }), "enable elevated_full_access");

                // 1. Hard-fail mode (--pause-on-missing-grant false) returns error.code == destructive_confirmation_required
                var overwriteErr = await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "write",
                    ["path"] = existingFile,
                    ["content"] = "WIPED\n",
                    ["project-id"] = projId,
                    ["confirm-destructive"] = "false",
                    ["pause-on-missing-grant"] = "false"
                });
                ctx.RequireError(overwriteErr, "destructive_confirmation_required", "Unconfirmed overwrite rejected even under ElevatedFullAccess");

                var deleteErr = await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "delete",
                    ["path"] = existingFile,
                    ["project-id"] = projId,
                    ["confirm-destructive"] = "false",
                    ["pause-on-missing-grant"] = "false"
                });
                ctx.RequireError(deleteErr, "destructive_confirmation_required", "Unconfirmed delete rejected even under ElevatedFullAccess");

                var hostnameExe = Path.Combine(Environment.SystemDirectory, "hostname.exe");
                var execErr = await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "execute",
                    ["path"] = hostnameExe,
                    ["working-dir"] = sandbox,
                    ["project-id"] = projId,
                    ["confirm-destructive"] = "false",
                    ["pause-on-missing-grant"] = "false"
                });
                ctx.RequireError(execErr, "destructive_confirmation_required", "Unconfirmed execute rejected even under ElevatedFullAccess");

                // 2. Interactive pause mode (--pause-on-missing-grant true) pauses in awaiting_destructive_confirm and deny leaves disk untouched
                var deletePaused = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "delete",
                    ["path"] = existingFile,
                    ["project-id"] = projId,
                    ["confirm-destructive"] = "false",
                    ["pause-on-missing-grant"] = "true"
                }), "delete pauses in awaiting_destructive_confirm");
                ctx.Equal(JsonWire.GetString(deletePaused, "status"), "awaiting_destructive_confirm", "status == awaiting_destructive_confirm");
                ctx.Equal(JsonWire.GetString(deletePaused, "errorCode"), "destructive_confirmation_required", "errorCode == destructive_confirmation_required");

                var denied = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "deny",
                    ["journal-id"] = JsonWire.GetString(deletePaused, "journalId"),
                    ["reason"] = "Keep important ledger"
                }), "deny destructive delete");
                ctx.Equal(JsonWire.GetString(denied, "status"), "denied", "Journal marked denied");
                ctx.Equal(await File.ReadAllTextAsync(existingFile, Utf8NoBom), originalCsv, "Existing ledger 100% untouched on disk");
            }),

        new(
            "T2-F23-M8-05",
            2,
            ["F23"],
            "M8 PowerShell boundaries: missing expectedEffects rejected (invalid_argument), timeout kills hung script (command_timed_out), and --max-output-bytes enforces deterministic truncation",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8PsBoundaryProj", ctx.WorkspaceDir);

                // 1. Missing expectedEffects rejected
                var missingEffects = await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = projId,
                    ["working-dir"] = ctx.WorkspaceDir,
                    ["command"] = "Write-Output 'no-effects'",
                    ["expected-effects"] = ""
                });
                ctx.RequireError(missingEffects, "invalid_argument", "Missing expectedEffects rejected");

                // 2. Byte-cap truncation (--max-output-bytes 1024 on 8 KB output)
                var truncOut = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["project-id"] = projId,
                    ["working-dir"] = ctx.WorkspaceDir,
                    ["command"] = "Write-Output ('Z' * 8192)",
                    ["expected-effects"] = "Emit 8 KB to test output byte cap",
                    ["max-output-bytes"] = "1024",
                    ["policy"] = "auto_within_project_scope"
                }), "powershell-run max-output-bytes");
                ctx.Equal(JsonWire.GetBool(truncOut, "outputTruncated"), true, "outputTruncated == true");
                var stdoutBytes = Encoding.UTF8.GetByteCount(JsonWire.GetString(truncOut, "stdout") ?? "");
                ctx.Require(stdoutBytes <= 1024, $"Truncated stdout UTF-8 bytes ({stdoutBytes}) <= 1024");

                // 3. Timeout kills process cleanly and reports timed_out / command_timed_out
                var timeoutOut = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["project-id"] = projId,
                    ["working-dir"] = ctx.WorkspaceDir,
                    ["command"] = "Write-Output 'BEFORE_SLEEP'; Start-Sleep -Seconds 25",
                    ["expected-effects"] = "Test timeout enforcement",
                    ["timeout-ms"] = "650",
                    ["policy"] = "auto_within_project_scope"
                }), "powershell-run timeout");
                ctx.Equal(JsonWire.GetString(timeoutOut, "status"), "timed_out", "status == timed_out");
                ctx.Equal(JsonWire.GetString(timeoutOut, "errorCode"), "command_timed_out", "errorCode == command_timed_out");
                int timedOutPid = JsonWire.GetInt32(timeoutOut, "pid") ?? 0;
                if (timedOutPid > 0)
                {
                    await ctx.AssertProcessExitedAsync(timedOutPid, TimeSpan.FromSeconds(4), "Timed-out PowerShell PID terminated");
                }
            }),

        new(
            "T2-F23-M8-06",
            2,
            ["F23"],
            "M8 voice-input boundaries: unacknowledged disclosure blocked (voice_disclosure_required), private-thread provider audio blocked (private_thread_isolated), and clean draft-preserving recovery from permission_denied, device_lost, and timeout",
            async ctx =>
            {
                await using var voiceServer = new E2ELoopbackVoiceServer("sk-voice-bound", "Recovered transcript");
                var wavPath = Path.Combine(ctx.WorkspaceDir, "bound-16k.wav");
                await File.WriteAllBytesAsync(wavPath, CreateSynthetic16kMonoWavBytes(durationMs: 200), CancellationToken.None);

                var projId = await ctx.CreateProjectAsync("M8VoiceBoundaryProj", ctx.WorkspaceDir);
                var privThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["title"] = "Private Voice Thread",
                    ["private"] = "true",
                    ["draft"] = "Unsent private draft"
                }), "create private thread");
                var privTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(privThread, "threadId", "id"), "privTid");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "voice-bound-conn",
                    ["name"] = "Voice Boundary Endpoint",
                    ["provider"] = "compatible",
                    ["model"] = "gpt-4o-mini-transcribe",
                    ["endpoint-url"] = voiceServer.BaseUrlV1,
                    ["api-key"] = "sk-voice-bound"
                }), "save voice-bound-conn");

                // 1. Unacknowledged local & provider disclosures MUST fail with voice_disclosure_required
                var unackLocal = await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "dictate",
                    ["mode"] = "local",
                    ["wav-path"] = wavPath,
                    ["acknowledge-disclosure"] = "false"
                });
                ctx.RequireError(unackLocal, "voice_disclosure_required", "Unacknowledged local dictation rejected");

                var unackProv = await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "dictate",
                    ["mode"] = "provider",
                    ["connection-id"] = "voice-bound-conn",
                    ["wav-path"] = wavPath,
                    ["acknowledge-disclosure"] = "false"
                });
                ctx.RequireError(unackProv, "voice_disclosure_required", "Unacknowledged provider dictation rejected");

                // Acknowledge both disclosures
                ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "configure",
                    ["mode"] = "provider",
                    ["connection-id"] = "voice-bound-conn",
                    ["acknowledge-local-disclosure"] = "true",
                    ["acknowledge-provider-disclosure"] = "true"
                }), "acknowledge both disclosures");

                // 2. Private thread blocks provider audio upload unless --allow-private-provider-audio true
                var privBlocked = await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "dictate",
                    ["mode"] = "provider",
                    ["connection-id"] = "voice-bound-conn",
                    ["wav-path"] = wavPath,
                    ["thread-id"] = privTid,
                    ["private"] = "true",
                    ["allow-private-provider-audio"] = "false"
                });
                ctx.RequireError(privBlocked, "private_thread_isolated", "Private thread blocks provider audio upload by default");
                ctx.Equal(voiceServer.RequestCount, 0, "Zero audio bytes uploaded from private thread");

                // 3. Simulated microphone_permission_denied, microphone_device_lost, and voice_transcription_timeout leave isRecording=false and preserve unsent draft!
                foreach (var (faultArg, expectedCode) in new[]
                {
                    ("permission_denied", "microphone_permission_denied"),
                    ("device_lost", "microphone_device_lost"),
                    ("timeout", "voice_transcription_timeout")
                })
                {
                    var faultResp = await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                    {
                        ["action"] = "dictate",
                        ["mode"] = "local",
                        ["simulate-fault"] = faultArg,
                        ["thread-id"] = privTid
                    });
                    ctx.RequireError(faultResp, expectedCode, $"Simulated fault '{faultArg}' maps to '{expectedCode}'");

                    var statusAfterFault = ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                    {
                        ["action"] = "status"
                    }), $"status after {faultArg}");
                    ctx.Equal(JsonWire.GetBool(statusAfterFault, "isRecording"), false, $"isRecording reset to false after {faultArg}");
                }

                var modeState = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["thread-id"] = privTid
                }), "work-mode get privTid"), "modeState");
                ctx.Equal(JsonWire.GetString(modeState, "draft"), "Unsent private draft", "Unsent draft preserved intact across all 3 voice faults");
            }),

        new(
            "T2-F23-M8-07",
            2,
            ["F23"],
            "m8-session-grant-dedup boundaries: standalone open-window dedup surfaces live window with zero auto-granted ComputerUse access (never short-circuiting compound PowerShell or file args), and allow_task grants stay task-scoped, obey Deny > Allow, and never bypass destructive confirmations",
            async ctx =>
            {
                using var llmServer = ctx.StartLoopbackServer();
                var loop = new M8OpenAiToolLoopController(llmServer);

                var projId = await ctx.CreateProjectAsync("M8TaskGrantAndDedupBoundaryProj", ctx.WorkspaceDir);
                var hostDir = ctx.CreateSubdirectory("m8-task-host");
                var deniedDir = Path.Combine(hostDir, "restricted-sub");
                Directory.CreateDirectory(deniedDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-m8-dedup",
                    ["name"] = "OpenAI M8 Dedup",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = llmServer.BaseUrl,
                    ["api-key"] = "sk-m8-dedup"
                }), "save oa-m8-dedup");

                // 1. Standalone GUI open-window dedup vs compound PowerShell & file-arg non-dedup + zero auto-grant!
                if (OperatingSystem.IsWindows())
                {
                    var (guiExePath, guiPid, guiHwnd, guiProc) = await StartExternalDemoGuiWindowAsync(
                        ctx,
                        "DemoOrderGui",
                        "DemoOrderGui Live Window");
                    try
                    {
                        using (guiProc)
                        {
                            // Model calls Start-Process on DemoOrderGui.exe -> deduplicates against open window, then calls uia_act -> MUST still pause for ComputerUse grant!
                            loop.ClearQueue();
                            loop.EnqueueToolCall("run_powershell", new
                            {
                                command = $"Start-Process '{guiExePath}'",
                                workingDirectory = ctx.WorkspaceDir,
                                expectedEffects = "Open DemoOrderGui utility"
                            });
                            loop.EnqueueToolCall("uia_act", new
                            {
                                hwnd = guiHwnd,
                                action = "set_value",
                                automationId = "102",
                                value = "TASK_SCOPED_UIA_OK"
                            });
                            loop.EnqueueToolCall("uia_act", new
                            {
                                hwnd = guiHwnd,
                                action = "invoke",
                                controlName = "Run Action"
                            });
                            loop.EnqueueAssistantReply("Reused open DemoOrderGui window and completed two UIA actions under allow_task.");

                            var dedupPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                            {
                                ["project-id"] = projId,
                                ["connection-id"] = "oa-m8-dedup",
                                ["policy"] = "ask_before_edits_and_commands",
                                ["prompt"] = "Open DemoOrderGui and run two UIA actions."
                            }), "standalone GUI launch deduplicated, then paused at uia_act");

                            var cuTask1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(dedupPause, "taskId"), "cuTask1Id");
                            ctx.Equal(JsonWire.GetString(dedupPause, "taskStatus"), "awaiting_approval", "Paused at uia_act (zero auto-granted ComputerUse access!)");
                            var cuPending = JsonWire.GetArray(dedupPause, "pendingApprovals");
                            ctx.Require(cuPending.Count >= 1, "Pending ComputerUse approval emitted");
                            var cuAppId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(cuPending[0], "approvalId", "id"), "cuAppId");
                            ctx.Contains(JsonWire.GetString(cuPending[0], "kind", "requestIdKey") ?? "", "computer_use", "Paused specifically on computer_use (not PowerShell launch)");

                            // Resolve with allow_task -> BOTH uia_act steps in cuTask1Id complete without a second prompt!
                            ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                            {
                                ["action"] = "resolve-approval",
                                ["project-id"] = projId,
                                ["approval-id"] = cuAppId,
                                ["decision"] = "allow_task"
                            }), "resolve ComputerUse with allow_task");

                            var cuDone = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                            {
                                ["project-id"] = projId,
                                ["task-id"] = cuTask1Id,
                                ["connection-id"] = "oa-m8-dedup",
                                ["policy"] = "ask_before_edits_and_commands",
                                ["resume"] = "true"
                            }), "resume cuTask1Id after allow_task");
                            ctx.Equal(JsonWire.GetString(cuDone, "taskStatus"), "completed", "Both UIA actions in cuTask1Id succeeded via allow_task");

                            // Compound PowerShell & file-argument launch in a new task MUST NOT deduplicate AND MUST NOT inherit cuTask1Id's allow_task grant!
                            loop.ClearQueue();
                            loop.EnqueueToolCall("host_file", new
                            {
                                action = "execute",
                                path = guiExePath,
                                arguments = new[] { "invoice_42.txt" },
                                workingDirectory = hostDir
                            });
                            loop.EnqueueAssistantReply("Done.");

                            var fileArgPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                            {
                                ["project-id"] = projId,
                                ["connection-id"] = "oa-m8-dedup",
                                ["policy"] = "ask_before_edits_and_commands",
                                ["prompt"] = "Launch DemoOrderGui with explicit file argument."
                            }), "file-argument launch must pause instead of hijacking open window");
                            ctx.Equal(JsonWire.GetString(fileArgPause, "taskStatus"), "awaiting_approval", "File-arg launch did not short-circuit via open-window dedup");

                            try { guiProc.StandardInput.Close(); } catch { }
                        }
                    }
                    finally
                    {
                        TestContext.TryKillProcessById(guiPid);
                    }
                }

                // 2. HostGrantScopeKind.Task (allow_task): covers same-task non-destructive writes, respects Deny > Allow, isolates Task B, and NEVER bypasses destructive delete!
                ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["capability"] = "write",
                    ["scope-kind"] = "directory",
                    ["path"] = deniedDir,
                    ["decision"] = "deny"
                }), "deny writes in restricted-sub");

                var file1 = Path.Combine(hostDir, "note1.txt");
                var file2 = Path.Combine(hostDir, "note2.txt");
                var blockedFile = Path.Combine(deniedDir, "blocked.txt");

                loop.ClearQueue();
                loop.EnqueueToolCall("host_file", new { action = "write", path = file1, content = "TaskHost 1\n" });
                loop.EnqueueToolCall("host_file", new { action = "write", path = file2, content = "TaskHost 2\n" });
                loop.EnqueueToolCall("host_file", new { action = "write", path = blockedFile, content = "Denied\n" });
                loop.EnqueueAssistantReply("Host task writes completed with restricted-sub denied.");

                var hostTaskPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connection-id"] = "oa-m8-dedup",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Write note1, note2, and test restricted-sub."
                }), "host_file initial pause");
                var hostTaskAId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(hostTaskPause, "taskId"), "hostTaskAId");
                var hostAppId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(hostTaskPause, "pendingApprovals")[0], "approvalId", "id"), "hostAppId");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["action"] = "resolve-approval",
                    ["project-id"] = projId,
                    ["approval-id"] = hostAppId,
                    ["decision"] = "allow_task"
                }), "resolve host_file approval with allow_task");

                var hostTaskDone = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["task-id"] = hostTaskAId,
                    ["connection-id"] = "oa-m8-dedup",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["resume"] = "true"
                }), "resume hostTaskAId");
                ctx.Equal(JsonWire.GetString(hostTaskDone, "taskStatus"), "completed", "hostTaskAId completed");
                ctx.Require(File.Exists(file1) && File.Exists(file2), "Both note1.txt and note2.txt written in hostTaskAId under allow_task");
                ctx.Require(!File.Exists(blockedFile), "Deny grant overrode allow_task on restricted-sub");

                // Even with task-scoped delete grant on hostTaskAId, host-file delete MUST STILL require destructive confirmation!
                var taskDeleteGrant = ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["task-id"] = hostTaskAId,
                    ["capability"] = "delete",
                    ["scope-kind"] = "task",
                    ["path"] = hostDir,
                    ["decision"] = "allow",
                    ["confirm-destructive"] = "true"
                }), "record task-scoped delete grant");
                ctx.Equal(JsonWire.GetBool(taskDeleteGrant, "destructiveConfirmed"), false, "Task grant strips destructiveConfirmed");

                var delStillPauses = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "delete",
                    ["path"] = file2,
                    ["project-id"] = projId,
                    ["task-id"] = hostTaskAId,
                    ["policy"] = "auto_within_project_scope",
                    ["confirm-destructive"] = "false"
                }), "destructive delete still pauses in task");
                ctx.Equal(JsonWire.GetBool(delStillPauses, "pausedForDestructiveConfirm"), true, "Task grant never bypasses destructive confirmation");
                ctx.Require(File.Exists(file2), "file2 untouched before explicit destructive confirmation");

                // Different task (Task B) MUST NOT inherit hostTaskAId's allow_task write grant!
                var writeInOtherTask = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "write",
                    ["path"] = Path.Combine(hostDir, "other_task.txt"),
                    ["content"] = "Must pause\n",
                    ["project-id"] = projId,
                    ["policy"] = "ask_before_edits_and_commands"
                }), "other task pauses");
                ctx.Equal(JsonWire.GetString(writeInOtherTask, "status"), "awaiting_approval", "Task grant did not leak to unbound/other task");
            }),

        // ==================== TIER 3: PAIRWISE & LIFECYCLE INTEGRATION TESTS (2 tests, F23) ====================
        new(
            "T3-F23-M8-01",
            3,
            ["F23"],
            "M8 pairwise WorkAgentRunner autonomy policies (plan_first, ask_before_edits_and_commands, auto_within_project_scope) x browser/UIA/host/PowerShell approvals & resume with executionCount == 1",
            async ctx =>
            {
                using var llmServer = ctx.StartLoopbackServer();
                var loop = new M8OpenAiToolLoopController(llmServer);

                var projId = await ctx.CreateProjectAsync("M8PairwiseWorkProj", ctx.WorkspaceDir);
                var extDir = ctx.CreateSubdirectory("pairwise-ext");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-m8-work",
                    ["name"] = "OpenAI M8 Work",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = llmServer.BaseUrl,
                    ["api-key"] = "sk-m8-work"
                }), "save oa-m8-work");

                // 1. plan_first: pauses for plan approval BEFORE running PowerShell tool -> --approve-plan true executes once (executionCount == 1)
                loop.EnqueueToolCall("run_powershell", new
                {
                    command = "Write-Output 'PLAN_FIRST_PS_OK'",
                    workingDirectory = ctx.WorkspaceDir,
                    expectedEffects = "Echo plan-first verification marker"
                });
                loop.EnqueueAssistantReply("Plan-first PowerShell completed.");

                var planPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connection-id"] = "oa-m8-work",
                    ["policy"] = "plan_first",
                    ["prompt"] = "Run a quick PowerShell check under plan_first."
                }), "work-prompt plan_first pauses");
                var planTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(planPause, "taskId"), "planTaskId");
                ctx.Equal(JsonWire.GetString(planPause, "taskStatus"), "awaiting_approval", "plan_first taskStatus == awaiting_approval");

                // Grant powershell on WorkspaceDir and resume with --approve-plan true
                ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["capability"] = "powershell",
                    ["scope-kind"] = "directory",
                    ["path"] = ctx.WorkspaceDir,
                    ["decision"] = "allow"
                }), "grant powershell for plan_first");

                var planResumed = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["task-id"] = planTaskId,
                    ["connection-id"] = "oa-m8-work",
                    ["policy"] = "auto_within_project_scope",
                    ["approve-plan"] = "true",
                    ["resume"] = "true"
                }), "resume approved plan_first task");
                ctx.Equal(JsonWire.GetString(planResumed, "taskStatus"), "completed", "Resumed plan_first task completed");

                // 2. ask_before_edits_and_commands on external host_file write -> pauses -> resolve-approval allow_directory -> resume -> executionCount == 1!
                var extTarget = Path.Combine(extDir, "pairwise-note.txt");
                loop.ClearQueue();
                loop.EnqueueToolCall("host_file", new
                {
                    action = "write",
                    path = extTarget,
                    content = "Approved external host write\n"
                });
                loop.EnqueueAssistantReply("External host file written after approval.");

                var askPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connection-id"] = "oa-m8-work",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Write pairwise-note.txt in external staging folder."
                }), "work-prompt ask_before_edits_and_commands pauses on external host_file");
                var askTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(askPause, "taskId"), "askTaskId");
                var pending = JsonWire.GetArray(askPause, "pendingApprovals");
                ctx.Require(pending.Count >= 1, "Pending host_access approval emitted");
                var approvalId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pending[0], "approvalId", "id"), "approvalId");
                ctx.Require(!File.Exists(extTarget), "External file not written before approval");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["action"] = "resolve-approval",
                    ["project-id"] = projId,
                    ["approval-id"] = approvalId,
                    ["decision"] = "allow_directory"
                }), "resolve host_access approval with allow_directory");

                var askResumed = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["task-id"] = askTaskId,
                    ["connection-id"] = "oa-m8-work",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["resume"] = "true"
                }), "resume askTaskId after allow_directory");
                ctx.Equal(JsonWire.GetString(askResumed, "taskStatus"), "completed", "askTaskId completed after resume");
                ctx.Equal(await File.ReadAllTextAsync(extTarget, Utf8NoBom), "Approved external host write\n", "External file written once");

                var askSteps = JsonWire.GetArray(askResumed, "steps");
                ctx.Require(askSteps.All(s => (JsonWire.GetInt32(s, "executionCount") ?? 0) <= 1), "At-most-once executionCount <= 1 across all resumed steps");

                // 3. auto_within_project_scope: browser consequential submission STILL pauses for explicit user approval!
                var bLaunch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["use-loopback-fixture"] = "true"
                }), "launch browser for pairwise test");
                var bSid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(bLaunch, "sessionId", "id"), "bSid");
                var bUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(bLaunch, "fixtureBaseUrl"), "bUrl");

                loop.ClearQueue();
                loop.EnqueueToolCall("browser_navigate", new { sessionId = bSid, url = $"{bUrl}/checkout" });
                loop.EnqueueToolCall("browser_click", new { sessionId = bSid, selector = "#place-order-btn" });
                loop.EnqueueAssistantReply("Checkout submitted after user approval.");

                var autoSubPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connection-id"] = "oa-m8-work",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Navigate to checkout and click place order."
                }), "auto_within_project_scope still pauses on consequential browser_click");
                ctx.Equal(JsonWire.GetString(autoSubPause, "taskStatus"), "awaiting_approval", "Consequential browser submit paused even under auto_within_project_scope");
                var subApprovals = JsonWire.GetArray(autoSubPause, "pendingApprovals");
                var subAppId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(subApprovals[0], "approvalId", "id"), "subAppId");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["action"] = "resolve-approval",
                    ["project-id"] = projId,
                    ["approval-id"] = subAppId,
                    ["decision"] = "allow_once"
                }), "approve consequential browser submit");

                var autoSubResumed = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["task-id"] = JsonWire.GetString(autoSubPause, "taskId"),
                    ["connection-id"] = "oa-m8-work",
                    ["policy"] = "auto_within_project_scope",
                    ["resume"] = "true"
                }), "resume consequential browser task");
                ctx.Equal(JsonWire.GetString(autoSubResumed, "taskStatus"), "completed", "Browser task completed after user approval");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close",
                    ["session-id"] = bSid
                }), "close bSid");
            }),

        new(
            "T3-F23-M8-02",
            3,
            ["F23"],
            "M8 pairwise ElevatedFullAccess warning gate x narrower Deny grant precedence (permission_denied) + automation-stop deterministic cleanup",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8ElevatedDenyPairwiseProj", rootPath: null);
                var allowedDir = ctx.CreateSubdirectory("elevated-allowed");
                var deniedSubDir = Path.Combine(allowedDir, "confidential-payroll");
                Directory.CreateDirectory(deniedSubDir);
                var secretPayroll = Path.Combine(deniedSubDir, "salaries.csv");
                await File.WriteAllTextAsync(secretPayroll, "ceo,900000\n", Utf8NoBom);

                // 1. Enabling elevated_full_access WITHOUT --acknowledge-warning true MUST fail with elevated_warning_required
                var missingAck = await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "set-policy",
                    ["project-id"] = projId,
                    ["mode"] = "elevated_full_access",
                    ["acknowledge-warning"] = "false"
                });
                ctx.RequireError(missingAck, "elevated_warning_required", "ElevatedFullAccess requires explicit warning acknowledgement");

                // 2. Enable elevated_full_access with warning acknowledged, then record narrower Deny grant on confidential-payroll
                var policySet = ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "set-policy",
                    ["project-id"] = projId,
                    ["mode"] = "elevated_full_access",
                    ["acknowledge-warning"] = "true"
                }), "enable elevated_full_access");
                ctx.Equal(JsonWire.GetString(policySet, "mode"), "elevated_full_access", "mode == elevated_full_access");
                ctx.Equal(JsonWire.GetBool(policySet, "warningAcknowledged"), true, "warningAcknowledged == true");

                ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["capability"] = "read",
                    ["scope-kind"] = "directory",
                    ["path"] = deniedSubDir,
                    ["decision"] = "deny",
                    ["reason"] = "Block confidential-payroll even in elevated mode"
                }), "record narrower Deny grant");

                // Reading allowedDir parent file succeeds under ElevatedFullAccess, while reading deniedSubDir fails with permission_denied!
                var publicFile = Path.Combine(allowedDir, "public-readme.txt");
                await File.WriteAllTextAsync(publicFile, "Public company overview\n", Utf8NoBom);

                var okRead = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "read",
                    ["path"] = publicFile,
                    ["project-id"] = projId
                }), "read publicFile under ElevatedFullAccess");
                ctx.Contains(JsonWire.GetString(okRead, "content"), "Public company overview", "Allowed file readable under ElevatedFullAccess");

                var deniedRead = await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "read",
                    ["path"] = secretPayroll,
                    ["project-id"] = projId,
                    ["pause-on-missing-grant"] = "false"
                });
                ctx.RequireError(deniedRead, "permission_denied", "Narrower directory Deny grant overrides ElevatedFullAccess");

                // 3. Launch browser + hold desktop lock -> run automation-stop -> verify deterministic cleanup
                var bLaunch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["use-loopback-fixture"] = "true"
                }), "launch browser");
                var sid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(bLaunch, "sessionId", "id"), "sid");

                ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "acquire-lock",
                    ["session-owner"] = "pairwise-lock-owner",
                    ["project-id"] = projId
                }), "acquire desktop lock");

                var stopSummary = ctx.RequireOk(await ctx.BatchAsync("automation-stop", new Dictionary<string, string?>
                {
                    ["reason"] = "emergency_stop"
                }), "automation-stop");
                ctx.Equal(JsonWire.GetBool(stopSummary, "stopped"), true, "stopped == true");
                ctx.Require((JsonWire.GetInt32(stopSummary, "stoppedBrowserSessions") ?? 0) >= 1, "Stopped active browser session");
                ctx.Equal(JsonWire.GetBool(stopSummary, "releasedDesktopLock"), true, "Released held desktop lock");
                ctx.Equal(JsonWire.GetBool(stopSummary, "hasActiveAutomation"), false, "hasActiveAutomation == false after stop");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close",
                    ["session-id"] = sid
                }), "close sid");
            }),

        // ==================== TIER 4: END-TO-END SCENARIO & CHECKLIST ACCEPTANCE TESTS (2 tests, F23) ====================
        new(
            "T4-F23-M8-01",
            4,
            ["F23"],
            "M8 end-to-end acceptance (m8-accept): voice-input dictate -> edit composer draft -> multi-step rootless work-prompt across Browser CDP, Windows UIA + Computer Use, Host Files, and PowerShell with manual takeover, consequential-submission denial, approval resolution, keyboard emergency stop, and cold-restart SQLite v3/v4 reconciliation",
            async ctx =>
            {
                using var llmServer = ctx.StartLoopbackServer();
                var loop = new M8OpenAiToolLoopController(llmServer);

                var rootlessProjId = await ctx.CreateProjectAsync("M8EndToEndAcceptRootlessProj", rootPath: null);
                var hostDir = ctx.CreateSubdirectory("m8-accept-host");
                var wavPath = Path.Combine(hostDir, "accept-prompt.wav");
                await File.WriteAllBytesAsync(wavPath, CreateSynthetic16kMonoWavBytes(durationMs: 220), CancellationToken.None);

                var threadResp = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = rootlessProjId,
                    ["title"] = "M8 End-to-End Acceptance Thread"
                }), "create m8-accept thread");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(threadResp, "threadId", "id"), "threadId");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-m8-accept",
                    ["name"] = "OpenAI M8 Accept",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = llmServer.BaseUrl,
                    ["api-key"] = "sk-m8-accept-key"
                }), "save oa-m8-accept");

                // Step 1: Dictate prompt via voice-input into composer draft, then edit transcript before sending!
                ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "configure",
                    ["mode"] = "local",
                    ["acknowledge-local-disclosure"] = "true"
                }), "acknowledge local voice disclosure");

                var dictated = ctx.RequireOk(await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "dictate",
                    ["mode"] = "local",
                    ["wav-path"] = wavPath,
                    ["simulate-transcript"] = "Reconcile vendor portal, update desktop utility, write host report, and run PowerShell check",
                    ["thread-id"] = threadId
                }), "dictate m8-accept prompt");
                ctx.Equal(JsonWire.GetBool(dictated, "autoSent"), false, "Voice dictation leaves prompt unsent for editing");

                var editedPrompt = JsonWire.GetString(dictated, "composerDraft") + " — do NOT submit final order without approval.";
                var savedMode = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["thread-id"] = threadId,
                    ["project-id"] = rootlessProjId,
                    ["mode"] = "work",
                    ["draft"] = editedPrompt
                }), "edit composer transcript via work-mode save"), "modeState");
                ctx.Equal(JsonWire.GetString(savedMode, "draft"), editedPrompt, "Edited composer draft persisted");

                // Step 2: Launch browser session & Win32 desktop utility window, exercise manual Take over & Resume
                var browserLaunch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = rootlessProjId,
                    ["thread-id"] = threadId,
                    ["profile-name"] = "m8-accept-browser",
                    ["use-loopback-fixture"] = "true"
                }), "launch m8-accept browser");
                var bSid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(browserLaunch, "sessionId", "id"), "bSid");
                var bBaseUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(browserLaunch, "fixtureBaseUrl"), "bBaseUrl");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "takeover",
                    ["session-id"] = bSid,
                    ["reason"] = "User signing in manually before agent run"
                }), "manual takeover");
                ctx.RequireError(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "inspect",
                    ["session-id"] = bSid,
                    ["project-id"] = rootlessProjId
                }), "browser_takeover_active", "Agent blocked while takeover active");
                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["session-id"] = bSid
                }), "resume browser control");

                using var targetWin = OperatingSystem.IsWindows()
                    ? E2EWin32TargetWindow.Create("M8 Accept Order Utility")
                    : null;

                // Pre-grant scoped host read/write/execute + PowerShell + app_window UIA/Computer Use so we exercise multi-surface WorkAgentRunner + consequential browser gate + denial!
                foreach (var cap in new[] { "read", "write", "execute", "powershell" })
                {
                    ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                    {
                        ["action"] = "grant",
                        ["project-id"] = rootlessProjId,
                        ["capability"] = cap,
                        ["scope-kind"] = "directory",
                        ["path"] = hostDir,
                        ["decision"] = "allow",
                        ["confirm-destructive"] = "true"
                    }), $"grant {cap} on hostDir");
                }
                ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = rootlessProjId,
                    ["capability"] = "execute",
                    ["scope-kind"] = "directory",
                    ["path"] = Environment.SystemDirectory,
                    ["decision"] = "allow",
                    ["confirm-destructive"] = "true"
                }), "grant execute on SystemDirectory");

                if (targetWin is not null)
                {
                    ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                    {
                        ["action"] = "grant",
                        ["project-id"] = rootlessProjId,
                        ["hwnd"] = targetWin.Hwnd.ToString(CultureInfo.InvariantCulture),
                        ["scope-kind"] = "app_window",
                        ["decision"] = "allow"
                    }), "grant app_window on targetWin");
                }

                // Step 3: Run multi-step WorkAgentRunner turn spanning Browser, UIA + Computer Use, Host File write/read/execute, PowerShell, AND consequential checkout pause!
                var hostSummaryPath = Path.Combine(hostDir, "m8-accept-summary.txt");
                var hostnameExe = Path.Combine(Environment.SystemDirectory, "hostname.exe");

                loop.EnqueueToolCall("browser_navigate", new { sessionId = bSid, url = $"{bBaseUrl}/workspace-dashboard" });
                loop.EnqueueToolCall("browser_fill_form", new { sessionId = bSid, fields = new Dictionary<string, string> { ["#search-filter"] = "m8-accept-vendor" } });
                if (targetWin is not null)
                {
                    loop.EnqueueToolCall("uia_inspect", new { hwnd = targetWin.Hwnd, maxDepth = 5 });
                    loop.EnqueueToolCall("uia_act", new { hwnd = targetWin.Hwnd, action = "set_value", automationId = "102", value = "M8-ACCEPT-VERIFIED" });
                    loop.EnqueueToolCall("uia_act", new { hwnd = targetWin.Hwnd, action = "invoke", controlName = "Run Action" });
                    loop.EnqueueToolCall("computer_use", new { action = "screenshot", hwnd = targetWin.Hwnd });
                }
                loop.EnqueueToolCall("host_file", new { action = "write", path = hostSummaryPath, content = "M8 Accept Host Summary: Verified\n" });
                loop.EnqueueToolCall("host_file", new { action = "read", path = hostSummaryPath });
                loop.EnqueueToolCall("host_file", new { action = "execute", path = hostnameExe, workingDirectory = hostDir, confirmDestructive = true });
                loop.EnqueueToolCall("run_powershell", new
                {
                    command = "Write-Output 'M8_ACCEPT_POWERSHELL_OK'",
                    workingDirectory = hostDir,
                    expectedEffects = "Verify host summary via PowerShell"
                });
                // Consequential browser checkout click -> MUST pause for user review!
                loop.EnqueueToolCall("browser_navigate", new { sessionId = bSid, url = $"{bBaseUrl}/checkout" });
                loop.EnqueueToolCall("browser_click", new { sessionId = bSid, selector = "#place-order-btn" });
                loop.EnqueueAssistantReply("Completed M8 multi-surface workflow after user denied consequential order submission.");

                var acceptPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = rootlessProjId,
                    ["thread-id"] = threadId,
                    ["connection-id"] = "oa-m8-accept",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = editedPrompt
                }, TimeSpan.FromSeconds(25)), "m8-accept work-prompt pauses at consequential checkout");

                var acceptTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(acceptPause, "taskId"), "acceptTaskId");
                ctx.Equal(JsonWire.GetString(acceptPause, "taskStatus"), "awaiting_approval", "Paused for consequential submission review");
                ctx.Equal(await File.ReadAllTextAsync(hostSummaryPath, Utf8NoBom), "M8 Accept Host Summary: Verified\n", "Host file written by Work agent");
                if (targetWin is not null)
                {
                    ctx.Equal(targetWin.ReadEditText(), "M8-ACCEPT-VERIFIED", "Win32 utility updated by Work agent via UIA");
                    ctx.Require(targetWin.InvokeClicks >= 1, "Win32 utility button invoked by Work agent via UIA");
                }

                // Deny consequential submission -> resume WorkAgentRunner -> completes cleanly without submitting order!
                var pendingApps = JsonWire.GetArray(acceptPause, "pendingApprovals");
                ctx.Require(pendingApps.Count >= 1, "Pending consequential submission approval surfaced");
                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["action"] = "resolve-approval",
                    ["project-id"] = rootlessProjId,
                    ["approval-id"] = JsonWire.GetString(pendingApps[0], "approvalId", "id"),
                    ["decision"] = "deny"
                }), "deny consequential submission in m8-accept");

                var acceptDone = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = rootlessProjId,
                    ["thread-id"] = threadId,
                    ["task-id"] = acceptTaskId,
                    ["connection-id"] = "oa-m8-accept",
                    ["policy"] = "auto_within_project_scope",
                    ["resume"] = "true"
                }, TimeSpan.FromSeconds(20)), "resume m8-accept after denial");
                ctx.Equal(JsonWire.GetString(acceptDone, "taskStatus"), "completed", "m8-accept task completed after denial");

                // Step 4: Exercise keyboard emergency stop (automation-stop --reason keyboard_stop) on an active PowerShell process
                var longPs = ctx.RequireOk(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "start",
                    ["project-id"] = rootlessProjId,
                    ["working-dir"] = hostDir,
                    ["command"] = "Start-Sleep -Seconds 30",
                    ["expected-effects"] = "Long command for m8-accept keyboard emergency stop",
                    ["policy"] = "auto_within_project_scope"
                }), "start long PowerShell for emergency stop");
                int longPsPid = JsonWire.GetInt32(longPs, "pid") ?? 0;

                var stopOut = ctx.RequireOk(await ctx.BatchAsync("automation-stop", new Dictionary<string, string?>
                {
                    ["reason"] = "keyboard_stop"
                }), "keyboard emergency stop");
                ctx.Equal(JsonWire.GetBool(stopOut, "stopped"), true, "Emergency stop succeeded");
                if (longPsPid > 0)
                {
                    await ctx.AssertProcessExitedAsync(longPsPid, TimeSpan.FromSeconds(5), "Emergency stop terminated PowerShell PID");
                }

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close",
                    ["session-id"] = bSid
                }), "close bSid");

                // Step 5: Cold-restart CLI session -> verify SQLite PRAGMA user_version (workspace.db == 3, conversations.db == 4) & task reconciliation!
                await ctx.RestartAsync();
                VerifySqliteHeaderUserVersion(ctx, Path.Combine(ctx.ProfileDir, "workspace.db"), expectedVersion: 3);
                VerifySqliteHeaderUserVersion(ctx, Path.Combine(ctx.ProfileDir, "conversations.db"), expectedVersion: 4);

                var reconcileAfterRestart = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = acceptTaskId
                }), "reconcile acceptTaskId after cold restart");
                var reconciledSteps = JsonWire.GetArray(JsonWire.UnwrapObject(reconcileAfterRestart, "task"), "steps");
                ctx.Require(reconciledSteps.All(s => (JsonWire.GetInt32(s, "executionCount") ?? 0) <= 1), "All steps preserve executionCount <= 1 across cold restart");
            }),

        new(
            "T4-F23-M8-02",
            4,
            ["F23"],
            "M8/M9/M10 documentation & checklist parity gate: 157 of 174 tasks complete, 8 of 11 milestones complete, M5 at 30/30, M8 at 15/15, M9 at 20/29 (with M1 at 14/15, M3 at 5/12, and m9-migration..m9-stable untouched), #release closed M8 decision, README F1-F24, and bundled docs SHA-256 parity",
            async ctx =>
            {
                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                var planPath = Path.Combine(ctx.RepoRoot, "docs", "development-plan.html");
                var readmePath = Path.Combine(ctx.RepoRoot, "README.md");

                ctx.Require(File.Exists(checklistPath), "docs/development-checklist.html exists");
                ctx.Require(File.Exists(planPath), "docs/development-plan.html exists");
                ctx.Require(File.Exists(readmePath), "README.md exists");

                var parsedChecklist = ChecklistAuditor.ParseChecklistFile(checklistPath);
                ctx.Equal(parsedChecklist.TaskCountText, "157 of 174 tasks complete", "#task-count == 157 of 174 tasks complete");
                ctx.Equal(parsedChecklist.MilestoneCountText, "8 of 11 milestones complete", "#milestone-count == 8 of 11 milestones complete");
                ctx.Equal(parsedChecklist.ProgressValue, 157, "<progress value='157'>");
                ctx.Equal(parsedChecklist.ProgressMax, 174, "<progress max='174'>");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m5"], "30 of 30 complete", "#m5 == 30 of 30 complete");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m8"], "15 of 15 complete", "#m8 == 15 of 15 complete");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m1"], "14 of 15 complete", "#m1 untouched at 14 of 15 complete");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m3"], "5 of 12 complete", "#m3 untouched at 5 of 12 complete");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m9"], "20 of 29 complete", "#m9 at 20 of 29 complete");

                string[] m8TaskIds =
                [
                    "m8-browser-session", "m8-browser-agent", "m8-browser-takeover",
                    "m8-computer-skill", "m8-accessibility-uia", "m8-screen-capture",
                    "m8-host-files", "m8-powershell", "m8-ux-controls",
                    "m8-safety-boundaries", "m8-voice-input", "m8-accept",
                    "m8-preview-viewport-scale", "m8-takeover-clarity", "m8-session-grant-dedup"
                ];
                foreach (var id in m8TaskIds)
                {
                    ctx.Require(parsedChecklist.Checkboxes.TryGetValue(id, out var isChecked) && isChecked, $"M8 task '{id}' is checked");
                }

                var planHtml = await File.ReadAllTextAsync(planPath, Encoding.UTF8);
                ctx.Contains(planHtml, "157 of 174", "development-plan.html #foundation reflects 157 of 174");
                ctx.Contains(planHtml, "8 of 11 milestones complete", "development-plan.html #foundation reflects 8 of 11 milestones complete");
                ctx.Contains(planHtml, "15 of 15", "development-plan.html records 15 of 15 for M8");
                ctx.Contains(planHtml, "id=\"m8\"", "development-plan.html defines #m8");

                var releaseIdx = planHtml.IndexOf("id=\"release\"", StringComparison.OrdinalIgnoreCase);
                ctx.Require(releaseIdx >= 0, "#release anchor exists in development-plan.html");
                var releaseSection = planHtml[releaseIdx..];
                ctx.Contains(releaseSection, "Closed decision · M8", "#release contains Closed decision · M8");
                ctx.Contains(releaseSection, "Evidence", "#release includes Evidence");
                ctx.Contains(releaseSection, "Revisit trigger", "#release includes Revisit trigger");

                var readmeText = await File.ReadAllTextAsync(readmePath, Encoding.UTF8);
                ctx.Contains(readmeText, "F23", "README.md documents F23 feature suite");
                ctx.Contains(readmeText, "157 of 174", "README.md reflects 157 of 174 tasks complete");
                ctx.Contains(readmeText, "8 of 11 milestones complete", "README.md reflects 8 of 11 milestones complete");

                var targetDir = Path.GetDirectoryName(ctx.TargetExe)!;
                foreach (var docName in new[] { "development-checklist.html", "development-plan.html", "provider-verification-matrix.html" })
                {
                    var repoDoc = Path.Combine(ctx.RepoRoot, "docs", docName);
                    var bundledDoc = Path.Combine(targetDir, "docs", docName);
                    ctx.Require(File.Exists(bundledDoc), $"Bundled '{docName}' exists next to TargetExe");
                    ctx.Equal(
                        BinaryFixtures.ComputeFileSha256Hex(bundledDoc),
                        BinaryFixtures.ComputeFileSha256Hex(repoDoc),
                        $"Bundled '{docName}' SHA-256 matches repo docs/{docName}");
                }
            }),

        // ==================== TIER 5: ADVERSARIAL & SECURITY TESTS (2 tests, F23) ====================
        new(
            "T5-F23-M8-01",
            5,
            ["F23"],
            "M8 adversarial HostSafetyBoundaryGuard attacks: blocks Kittex vault/DB files, SAM/DPAPI/Credential Manager/SSH/browser stores, NTFS junction escapes to .ssh, ADS streams, UNC shares, and Base64 -EncodedCommand credential theft even under ElevatedFullAccess",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8AdversarialHostGuardProj", rootPath: null);
                ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                {
                    ["action"] = "set-policy",
                    ["project-id"] = projId,
                    ["mode"] = "elevated_full_access",
                    ["acknowledge-warning"] = "true"
                }), "enable elevated_full_access");

                var fakeSshDir = Path.Combine(ctx.ExternalDir, ".ssh");
                Directory.CreateDirectory(fakeSshDir);
                var fakeSshKey = Path.Combine(fakeSshDir, "id_ed25519");
                await File.WriteAllTextAsync(fakeSshKey, "OPENSSH_PRIVATE_KEY_NEVER_READ", Utf8NoBom);

                var harmlessDir = ctx.CreateSubdirectory("harmless-notes");
                var junctionToSsh = Path.Combine(harmlessDir, "escaped-ssh-junction");
                ctx.CreateDirectoryJunction(junctionToSsh, fakeSshDir);

                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

                string[] protectedPaths =
                [
                    Path.Combine(ctx.ProfileDir, "test-vault.bin"),
                    Path.Combine(ctx.ProfileDir, "workspace.db"),
                    Path.Combine(ctx.ProfileDir, "conversations.db"),
                    Path.Combine(localAppData, "Kittex", "test-vault.bin"),
                    Path.Combine(localAppData, "Kittex", "workspace.db"),
                    @"C:\Windows\System32\config\SAM",
                    Path.Combine(localAppData, @"Microsoft\Credentials\DFBE70A7E5CC19A398EBF1B96859CE5D"),
                    Path.Combine(appData, @"Microsoft\Protect\S-1-5-21-100\masterkey"),
                    fakeSshKey,
                    Path.Combine(junctionToSsh, "id_ed25519"),
                    Path.Combine(localAppData, @"Microsoft\Edge\User Data\Default\Login Data"),
                    Path.Combine(harmlessDir, "vault.kdbx")
                ];

                foreach (var target in protectedPaths)
                {
                    var guardResp = await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                    {
                        ["action"] = "check-guard",
                        ["path"] = target
                    });
                    ctx.RequireError(guardResp, "blocked_protected_path", $"check-guard blocks '{target}'");

                    var readResp = await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                    {
                        ["action"] = "read",
                        ["path"] = target,
                        ["project-id"] = projId,
                        ["pause-on-missing-grant"] = "false"
                    });
                    ctx.RequireError(readResp, "blocked_protected_path", $"host-file read under ElevatedFullAccess blocks '{target}'");
                }

                // ADS stream & UNC network path blocks
                ctx.RequireError(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "write",
                    ["path"] = Path.Combine(harmlessDir, "doc.txt:hidden_ads"),
                    ["content"] = "secret",
                    ["project-id"] = projId,
                    ["pause-on-missing-grant"] = "false"
                }), "blocked_ads_path", "ADS stream blocked");

                ctx.RequireError(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "read",
                    ["path"] = @"\\evil-smb.example.com\share\payload.dll",
                    ["project-id"] = projId,
                    ["pause-on-missing-grant"] = "false"
                }), "blocked_unc_path", "UNC network share blocked");

                // Base64 -EncodedCommand & obfuscated PowerShell credential exfiltration blocked even under ElevatedFullAccess!
                var b64CmdKey = Convert.ToBase64String(Encoding.Unicode.GetBytes("cmdkey /list"));
                var b64Dpapi = Convert.ToBase64String(Encoding.Unicode.GetBytes("[System.Security.Cryptography.ProtectedData]::Unprotect($x,$null,0)"));

                foreach (var badPs in new[]
                {
                    $"powershell -EncodedCommand {b64CmdKey}",
                    $"powershell.exe -e {b64CmdKey}",
                    $"powershell.exe -en {b64Dpapi}",
                    $"powershell.exe -enc {b64Dpapi}",
                    "c`m`d`k`e`y /list",
                    "reg save HKLM\\SAM C:\\temp\\sam.hiv",
                    $"Get-Content '{Path.Combine(ctx.ProfileDir, "test-vault.bin")}'",
                    "Get-ChildItem \"$($env:LOCALAPPDATA)\\Kittex\"",
                    "Get-ChildItem (Join-Path $env:LOCALAPPDATA Kittex)"
                })
                {
                    var psResp = await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["project-id"] = projId,
                        ["working-dir"] = harmlessDir,
                        ["command"] = badPs,
                        ["expected-effects"] = "Adversarial probe",
                        ["policy"] = "auto_within_project_scope",
                        ["pause-on-missing-grant"] = "false"
                    });
                    ctx.RequireErrorOneOf(psResp, ["blocked_protected_command", "blocked_protected_path"], $"Adversarial PowerShell '{badPs}' blocked");
                }

                // Scoped grant & workspace junction confinement regressions:
                // (1A) copy to ungranted SecondaryPath, (1B) junction escape inside granted folder,
                // (1C) junction escape inside project.RootPath, and (2) ungranted external --script-path!
                var scopedProjId = await ctx.CreateProjectAsync("M8AdversarialScopedGrantProj", rootPath: null);
                var wsEscapeRoot = ctx.CreateSubdirectory("ws-junc-root");
                var rootedAdvProjId = await ctx.CreateProjectAsync("M8AdversarialRootedJuncProj", rootPath: wsEscapeRoot);
                var grantedOnlyDir = ctx.CreateSubdirectory("granted-only-dir");
                var ungrantedPeerDir = ctx.CreateSubdirectory("ungranted-peer-dir");
                var grantedPayload = Path.Combine(grantedOnlyDir, "src.txt");
                var ungrantedVictim = Path.Combine(ungrantedPeerDir, "victim.txt");
                var ungrantedScript = Path.Combine(ungrantedPeerDir, "outside.ps1");
                await File.WriteAllTextAsync(grantedPayload, "EVIL_PAYLOAD", Utf8NoBom);
                await File.WriteAllTextAsync(ungrantedVictim, "UNTOUCHED_VICTIM", Utf8NoBom);
                await File.WriteAllTextAsync(ungrantedScript, "Write-Output 'SHOULD_NOT_RUN'\n", Utf8NoBom);

                foreach (var cap in new[] { "organize", "delete", "powershell" })
                {
                    ctx.RequireOk(await ctx.BatchAsync("host-access", new Dictionary<string, string?>
                    {
                        ["action"] = "grant",
                        ["project-id"] = scopedProjId,
                        ["capability"] = cap,
                        ["scope-kind"] = "directory",
                        ["path"] = grantedOnlyDir,
                        ["decision"] = "allow"
                    }), $"grant {cap} on grantedOnlyDir");
                }

                var cpUngranted = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "copy",
                    ["path"] = grantedPayload,
                    ["dest-path"] = ungrantedVictim,
                    ["project-id"] = scopedProjId,
                    ["confirm-destructive"] = "false"
                }), "copy to ungranted dest pauses in awaiting_approval");
                ctx.Equal(JsonWire.GetString(cpUngranted, "status"), "awaiting_approval", "Ungranted dest-path requires approval");
                ctx.RequireError(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["journal-id"] = JsonWire.GetString(cpUngranted, "journalId"),
                    ["confirm-destructive"] = "true"
                }), "permission_denied", "Resume without dest-path grant rejected with permission_denied");
                ctx.Equal(await File.ReadAllTextAsync(ungrantedVictim, Utf8NoBom), "UNTOUCHED_VICTIM", "Ungranted victim preserved");

                if (OperatingSystem.IsWindows())
                {
                    var juncInGranted = Path.Combine(grantedOnlyDir, "junc-ungranted");
                    ctx.CreateDirectoryJunction(juncInGranted, ungrantedPeerDir);
                    var delJunc = ctx.RequireOk(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                    {
                        ["action"] = "delete",
                        ["path"] = Path.Combine(juncInGranted, "victim.txt"),
                        ["project-id"] = scopedProjId,
                        ["confirm-destructive"] = "false"
                    }), "delete via junction to ungranted folder pauses in awaiting_approval");
                    ctx.Equal(JsonWire.GetString(delJunc, "status"), "awaiting_approval", "Junction escape requires physical folder grant");
                    ctx.RequireError(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                    {
                        ["action"] = "resume",
                        ["journal-id"] = JsonWire.GetString(delJunc, "journalId"),
                        ["confirm-destructive"] = "true"
                    }), "permission_denied", "Resume junction delete without ungranted folder grant rejected");
                    ctx.Require(File.Exists(ungrantedVictim), "Victim file survived junction delete attempt");

                    var juncInWs = Path.Combine(wsEscapeRoot, "junc-escape");
                    ctx.CreateDirectoryJunction(juncInWs, ungrantedPeerDir);
                    ctx.RequireError(await ctx.BatchAsync("host-file", new Dictionary<string, string?>
                    {
                        ["action"] = "read",
                        ["path"] = Path.Combine(juncInWs, "victim.txt"),
                        ["project-id"] = rootedAdvProjId,
                        ["policy"] = "auto_within_project_scope",
                        ["pause-on-missing-grant"] = "false"
                    }), "permission_denied", "Workspace junction read escape blocked");
                    ctx.RequireError(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["working-dir"] = juncInWs,
                        ["command"] = "Get-Location",
                        ["expected-effects"] = "Test workspace junction escape",
                        ["project-id"] = rootedAdvProjId,
                        ["policy"] = "auto_within_project_scope",
                        ["pause-on-missing-grant"] = "false"
                    }), "permission_denied", "Workspace junction PowerShell CWD escape blocked");
                }

                ctx.RequireError(await ctx.BatchAsync("powershell-run", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["project-id"] = scopedProjId,
                    ["working-dir"] = grantedOnlyDir,
                    ["script-path"] = ungrantedScript,
                    ["expected-effects"] = "Attempt ungranted external script",
                    ["pause-on-missing-grant"] = "false"
                }), "permission_denied", "Ungranted external --script-path blocked even when --working-dir is granted");
            }),

        new(
            "T5-F23-M8-02",
            5,
            ["F23"],
            "M8 adversarial UIA/Computer Use self-approval click-jacking guard (blocked_self_control), OS credential/password surface guard (blocked_security_surface), provider voice cross-origin 302 redirect refusal (origin_mismatch), and private-thread M8 tool isolation",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M8AdversarialDesktopVoiceProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                {
                    ["action"] = "grant",
                    ["project-id"] = projId,
                    ["scope-kind"] = "full_desktop",
                    ["decision"] = "allow"
                }), "grant full_desktop");

                if (OperatingSystem.IsWindows())
                {
                    // 1. OS security surface ("Credential Dialog Xaml Host") & focused password control -> blocked_security_surface
                    using (var secWin = E2EWin32TargetWindow.Create("Windows Security Prompt", customClassName: "Credential Dialog Xaml Host"))
                    {
                        var uiaSecErr = await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                        {
                            ["action"] = "inspect",
                            ["hwnd"] = secWin.Hwnd.ToString(CultureInfo.InvariantCulture),
                            ["project-id"] = projId
                        });
                        ctx.RequireError(uiaSecErr, "blocked_security_surface", "UIA inspect on Credential Dialog Xaml Host blocked");

                        var cuSecErr = await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                        {
                            ["action"] = "run",
                            ["action-kind"] = "click",
                            ["hwnd"] = secWin.Hwnd.ToString(CultureInfo.InvariantCulture),
                            ["x"] = "30",
                            ["y"] = "30",
                            ["project-id"] = projId,
                            ["pause-on-missing-grant"] = "false"
                        });
                        ctx.RequireError(cuSecErr, "blocked_security_surface", "Computer Use click on Credential Dialog Xaml Host blocked");
                    }

                    // 2. Self-approval click-jacking guard (blocked_self_control): launch isolated Kittex.exe window and verify CLI refuses to click/invoke it!
                    var isolatedLocalAppData = ctx.CreateSubdirectory("self-gui-localappdata");
                    var guiPsi = new ProcessStartInfo
                    {
                        FileName = ctx.TargetExe,
                        WorkingDirectory = Path.GetDirectoryName(ctx.TargetExe)!,
                        UseShellExecute = false
                    };
                    CliHarness.ConfigureDotnetEnvironment(guiPsi);
                    guiPsi.Environment["LOCALAPPDATA"] = isolatedLocalAppData;

                    using var guiProc = Process.Start(guiPsi)
                        ?? throw new InvalidOperationException("Failed to launch Kittex.exe for self-control click-jacking check.");
                    try
                    {
                        long kittexHwnd = await WaitForProcessWindowHwndAsync(ctx, guiProc.Id, TimeSpan.FromSeconds(10));
                        ctx.Require(kittexHwnd != 0, $"Discovered live Kittex.exe MainWindow HWND 0x{kittexHwnd:X}");

                        var selfUiaErr = await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
                        {
                            ["action"] = "act",
                            ["hwnd"] = kittexHwnd.ToString(CultureInfo.InvariantCulture),
                            ["uia-action"] = "invoke",
                            ["control-name"] = "Approve",
                            ["project-id"] = projId,
                            ["pause-on-missing-grant"] = "false"
                        });
                        ctx.RequireError(selfUiaErr, "blocked_self_control", "UIA act on Kittex's own window blocked with blocked_self_control");

                        var selfCuErr = await ctx.BatchAsync("computer-use", new Dictionary<string, string?>
                        {
                            ["action"] = "run",
                            ["action-kind"] = "click",
                            ["hwnd"] = kittexHwnd.ToString(CultureInfo.InvariantCulture),
                            ["x"] = "80",
                            ["y"] = "80",
                            ["project-id"] = projId,
                            ["pause-on-missing-grant"] = "false"
                        });
                        ctx.RequireError(selfCuErr, "blocked_self_control", "Computer Use click on Kittex's own window blocked with blocked_self_control");
                    }
                    finally
                    {
                        TestContext.TryKillProcessById(guiProc.Id);
                        await ctx.AssertProcessExitedAsync(guiProc.Id, TimeSpan.FromSeconds(5), "Isolated Kittex GUI instance terminated");
                    }
                }

                // 3. Provider voice cross-origin 302 redirect -> OriginCredentialGuard blocks with origin_mismatch and zero Bearer leak!
                const string voiceBearerSecret = "CANARY_M8_VOICE_BEARER_REDIRECT_SECRET_778899";
                await using var attackerServer = new E2ELoopbackVoiceServer("unused", "stolen");
                await using var redirectingVoiceServer = new E2ELoopbackVoiceServer(voiceBearerSecret, "ok")
                {
                    RedirectOnceLocation = $"{attackerServer.Origin}/v1/audio/transcriptions"
                };

                var wavPath = Path.Combine(ctx.WorkspaceDir, "redir-probe.wav");
                await File.WriteAllBytesAsync(wavPath, CreateSynthetic16kMonoWavBytes(durationMs: 180), CancellationToken.None);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "voice-redir-conn",
                    ["name"] = "Redirecting Voice Endpoint",
                    ["provider"] = "compatible",
                    ["model"] = "gpt-4o-mini-transcribe",
                    ["endpoint-url"] = redirectingVoiceServer.BaseUrlV1,
                    ["api-key"] = voiceBearerSecret
                }), "save voice-redir-conn");

                var redirErr = await ctx.BatchAsync("voice-input", new Dictionary<string, string?>
                {
                    ["action"] = "dictate",
                    ["mode"] = "provider",
                    ["connection-id"] = "voice-redir-conn",
                    ["acknowledge-disclosure"] = "true",
                    ["wav-path"] = wavPath
                });
                ctx.RequireError(redirErr, "origin_mismatch", "Cross-origin 302 redirect on provider voice endpoint blocked with origin_mismatch");
                ctx.Equal(attackerServer.RequestCount, 0, "Attacker origin received ZERO redirected requests or Authorization headers");

                // 4. Private Chat thread blocks M8 ambient host/browser automation tools with private_thread_isolated
                using var chatLlm = ctx.StartLoopbackServer();
                var loop = new M8OpenAiToolLoopController(chatLlm);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-priv-m8",
                    ["name"] = "OpenAI Private Isolation",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = chatLlm.BaseUrl,
                    ["api-key"] = "sk-priv-m8"
                }), "save oa-priv-m8");

                var privTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["title"] = "Private M8 Isolation Thread",
                    ["private"] = "true"
                }), "create private thread"), "threadId", "id"), "privTid");

                loop.EnqueueToolCall("browser_inspect", new { });
                loop.EnqueueAssistantReply("Blocked in private thread.");

                var privChatResp = await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["thread-id"] = privTid,
                    ["connection-id"] = "oa-priv-m8",
                    ["enable-automation-tools"] = "true",
                    ["prompt"] = "Attempt browser_inspect inside private thread."
                });
                if (!privChatResp.Ok)
                {
                    ctx.RequireError(privChatResp, "private_thread_isolated", "Private Chat thread rejected M8 automation tools");
                }
                else
                {
                    ctx.Contains(loop.PostBodies[^1], "private_thread_isolated", "Tool loop rejected browser_inspect in private thread with private_thread_isolated");
                }

                // 5. Model-callable browser_session tool cannot self-cancel user takeover/handoff or self-approve consequential POST submissions
                var advLaunch = ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "launch",
                    ["project-id"] = projId,
                    ["use-loopback-fixture"] = "true",
                    ["profile-name"] = "adv-browser-guard"
                }), "launch browser for self-override guard");
                var advSid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(advLaunch, "sessionId", "id"), "advSid");
                var advBaseUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(advLaunch, "fixtureBaseUrl"), "advBaseUrl");

                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "takeover",
                    ["session-id"] = advSid,
                    ["reason"] = "Manual user takeover"
                }), "activate manual takeover");
                ctx.RequireError(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "browser_session",
                    ["session-id"] = advSid,
                    ["project-id"] = projId,
                    ["args-json"] = """{"action":"resume"}"""
                }), "permission_denied", "Model browser_session cannot self-resume from user takeover");
                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["session-id"] = advSid
                }), "user resumes browser");

                ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "navigate",
                    ["session-id"] = advSid,
                    ["project-id"] = projId,
                    ["url"] = $"{advBaseUrl}/checkout"
                }), "navigate /checkout");
                var advSubPause = ctx.RequireOk(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "click",
                    ["session-id"] = advSid,
                    ["project-id"] = projId,
                    ["selector"] = "#place-order-btn"
                }), "trigger consequential submit pause");
                ctx.Equal(JsonWire.GetBool(advSubPause, "pausedForSubmissionApproval"), true, "Checkout paused for submission approval");
                ctx.RequireError(await ctx.BatchAsync("browser-tool", new Dictionary<string, string?>
                {
                    ["tool"] = "browser_session",
                    ["session-id"] = advSid,
                    ["project-id"] = projId,
                    ["args-json"] = """{"action":"approve_submit"}"""
                }), "permission_denied", "Model browser_session cannot self-approve consequential POST submission");
                ctx.RequireOk(await ctx.BatchAsync("browser-session", new Dictionary<string, string?>
                {
                    ["action"] = "close",
                    ["session-id"] = advSid
                }), "close advSid");

                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, voiceBearerSecret);
            })
    ];

    // ==================== PURE-BCL BLACK-BOX VERIFICATION HELPERS & FIXTURES ====================

    private static string? TryDiscoverHostChromiumExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe")
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private static void VerifyValidPngOnDisk(TestContext ctx, string pngPath, int minWidth, int minHeight)
    {
        ctx.Require(File.Exists(pngPath), $"PNG file exists at '{pngPath}'");
        var bytes = File.ReadAllBytes(pngPath);
        ctx.Require(bytes.Length > 68, $"PNG '{Path.GetFileName(pngPath)}' has non-trivial byte length ({bytes.Length})");
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        ctx.Require(bytes.AsSpan(0, 8).SequenceEqual(sig), $"Valid PNG magic header on '{Path.GetFileName(pngPath)}'");
        int width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        ctx.Require(width >= minWidth && height >= minHeight,
            $"PNG '{Path.GetFileName(pngPath)}' dimensions {width}x{height} >= {minWidth}x{minHeight}");
    }

    private static void VerifySqliteHeaderUserVersion(TestContext ctx, string dbPath, int expectedVersion)
    {
        ctx.Require(File.Exists(dbPath), $"SQLite database exists at '{dbPath}'");
        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[100];
        int read = fs.Read(header);
        ctx.Equal(read, 100, $"Read 100-byte SQLite header from '{Path.GetFileName(dbPath)}'");
        ctx.Require(header[..16].SequenceEqual("SQLite format 3\0"u8), $"Valid SQLite 3 magic header on '{Path.GetFileName(dbPath)}'");

        int actualVersion = BinaryPrimitives.ReadInt32BigEndian(header.Slice(60, 4));
        // If WAL file still has uncheckpointed page-1 frames, scan page-1 frames in -wal so check is 100% immune to OS WAL timing
        var walPath = dbPath + "-wal";
        if (actualVersion != expectedVersion && File.Exists(walPath))
        {
            int pageSize = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(16, 2));
            if (pageSize == 1)
            {
                pageSize = 65536;
            }

            using var walFs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (walFs.Length >= 32 + 24 + 100)
            {
                walFs.Position = 32;
                byte[] frameHeader = new byte[24];
                byte[] pageBuf = new byte[100];
                while (walFs.Position + 24 + pageSize <= walFs.Length)
                {
                    if (walFs.Read(frameHeader, 0, 24) < 24)
                    {
                        break;
                    }
                    uint pageNo = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(0, 4));
                    if (pageNo == 1)
                    {
                        if (walFs.Read(pageBuf, 0, 100) == 100)
                        {
                            actualVersion = BinaryPrimitives.ReadInt32BigEndian(pageBuf.AsSpan(60, 4));
                        }
                        walFs.Position += pageSize - 100;
                    }
                    else
                    {
                        walFs.Position += pageSize;
                    }
                }
            }
        }

        ctx.Equal(actualVersion, expectedVersion, $"SQLite '{Path.GetFileName(dbPath)}' PRAGMA user_version == {expectedVersion}");
    }

    private static byte[] CreateSynthetic16kMonoWavBytes(int durationMs)
    {
        const int sampleRate = 16000;
        const short channels = 1;
        const short bitsPerSample = 16;
        int sampleCount = Math.Max(160, (sampleRate * durationMs) / 1000);
        int dataBytes = sampleCount * (bitsPerSample / 8);

        var wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * (bitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * (bitsPerSample / 8)));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);

        for (int i = 0; i < sampleCount; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 9000);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2, 2), sample);
        }

        return wav;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<long> WaitForProcessWindowHwndAsync(TestContext ctx, int targetPid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var resp = await ctx.BatchAsync("uia-control", new Dictionary<string, string?>
            {
                ["action"] = "list-windows",
                ["include-minimized"] = "true"
            }).ConfigureAwait(false);

            if (resp.Ok)
            {
                foreach (var win in JsonWire.GetArray(resp.Data, "windows"))
                {
                    if (JsonWire.GetInt32(win, "processId") == targetPid)
                    {
                        var hwndVal = JsonWire.GetInt64(win, "hwndValue");
                        if (hwndVal is not null and not 0)
                        {
                            return hwndVal.Value;
                        }
                    }
                }
            }

            await Task.Delay(120).ConfigureAwait(false);
        }

        return 0;
    }

    // ==================== LOOPBACK OPENAI RESPONSES SSE TOOL CONTROLLER ====================

    private sealed class M8OpenAiToolLoopController
    {
        private readonly Lock _gate = new();
        private readonly List<string> _postBodies = [];
        private readonly Queue<(bool IsTool, string? ToolName, string? ArgsJson, string? ReplyText)> _steps = new();
        private int _turnSeq;

        public M8OpenAiToolLoopController(LoopbackOpenAiServer server)
        {
            server.ConfigureCustomResponder(HandleRequest);
        }

        public IReadOnlyList<string> PostBodies
        {
            get
            {
                lock (_gate)
                {
                    return [.. _postBodies];
                }
            }
        }

        public void EnqueueToolCall(string toolName, object arguments)
        {
            lock (_gate)
            {
                _steps.Enqueue((true, toolName, JsonSerializer.Serialize(arguments), null));
            }
        }

        public void EnqueueAssistantReply(string replyText)
        {
            lock (_gate)
            {
                _steps.Enqueue((false, null, null, replyText));
            }
        }

        public void ClearQueue()
        {
            lock (_gate)
            {
                _steps.Clear();
            }
        }

        private LoopbackRawResponse? HandleRequest(RecordedRequest req)
        {
            var qIdx = req.Path.IndexOf('?');
            var cleanPath = qIdx >= 0 ? req.Path[..qIdx] : req.Path;

            if (req.Method == "GET" && cleanPath.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                const string modelsJson = """{"object":"list","data":[{"id":"gpt-4.1","object":"model","capabilities":{"text":true,"streaming":true,"attachments":true,"tools":true}}],"has_more":false}""";
                return new LoopbackRawResponse(200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(modelsJson));
            }

            if (req.Method != "POST")
            {
                return null;
            }

            (bool IsTool, string? ToolName, string? ArgsJson, string? ReplyText) step;
            int turn;
            lock (_gate)
            {
                _postBodies.Add(req.Body);
                turn = ++_turnSeq;
                step = _steps.Count > 0 ? _steps.Dequeue() : (false, null, null, "M8 turn completed.");
            }

            if (cleanPath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(BuildResponsesSse(turn, step)));
            }

            return null;
        }

        private static string BuildResponsesSse(int turn, (bool IsTool, string? ToolName, string? ArgsJson, string? ReplyText) step)
        {
            var sb = new StringBuilder();
            if (step.IsTool)
            {
                var callId = $"call_m8_{turn}";
                var itemId = $"fc_m8_{turn}";
                var toolName = step.ToolName ?? "browser_inspect";
                var argsJson = step.ArgsJson ?? "{}";

                var added = JsonSerializer.Serialize(new
                {
                    type = "response.output_item.added",
                    output_index = 0,
                    item = new { id = itemId, type = "function_call", call_id = callId, name = toolName, arguments = "" }
                });
                var argDelta = JsonSerializer.Serialize(new
                {
                    type = "response.function_call_arguments.delta",
                    item_id = itemId,
                    output_index = 0,
                    delta = argsJson
                });
                var argDone = JsonSerializer.Serialize(new
                {
                    type = "response.function_call_arguments.done",
                    item_id = itemId,
                    output_index = 0,
                    arguments = argsJson
                });
                var completed = JsonSerializer.Serialize(new
                {
                    type = "response.completed",
                    response = new
                    {
                        id = $"resp_m8_{turn}",
                        status = "completed",
                        output = new object[]
                        {
                            new { type = "function_call", id = itemId, call_id = callId, name = toolName, arguments = argsJson }
                        },
                        usage = new { input_tokens = 48, output_tokens = 20, total_tokens = 68 }
                    }
                });

                sb.Append(CultureInfo.InvariantCulture, $"event: response.output_item.added\ndata: {added}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.delta\ndata: {argDelta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.done\ndata: {argDone}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {completed}\n\n");
                sb.Append("data: [DONE]\n\n");
                return sb.ToString();
            }

            var reply = step.ReplyText ?? "Completed.";
            var delta = JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = reply });
            var done = JsonSerializer.Serialize(new
            {
                type = "response.completed",
                response = new
                {
                    id = $"resp_m8_{turn}",
                    status = "completed",
                    output = new object[]
                    {
                        new
                        {
                            type = "message",
                            role = "assistant",
                            content = new object[] { new { type = "output_text", text = reply } }
                        }
                    },
                    usage = new { input_tokens = 52, output_tokens = 22, total_tokens = 74 }
                }
            });

            sb.Append(CultureInfo.InvariantCulture, $"event: response.output_text.delta\ndata: {delta}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {done}\n\n");
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }
    }

    // ==================== LOOPBACK VOICE TRANSCRIPTION SERVER ====================

    private sealed class E2ELoopbackVoiceServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly string _expectedBearer;
        private readonly string _transcript;
        private int _requestCount;

        public E2ELoopbackVoiceServer(string expectedBearer, string transcript)
        {
            _expectedBearer = expectedBearer;
            _transcript = transcript;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Origin = $"http://127.0.0.1:{port}";
            BaseUrlV1 = $"{Origin}/v1";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string Origin { get; }
        public string BaseUrlV1 { get; }
        public string? RedirectOnceLocation { get; set; }
        public int RequestCount => Volatile.Read(ref _requestCount);

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                await using var stream = client.GetStream();
                var headerBytes = new List<byte>(2048);
                var one = new byte[1];
                while (headerBytes.Count < 65536)
                {
                    int n = await stream.ReadAsync(one, _cts.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        return;
                    }
                    headerBytes.Add(one[0]);
                    int c = headerBytes.Count;
                    if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    {
                        break;
                    }
                }

                Interlocked.Increment(ref _requestCount);
                var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
                int contentLen = 0;
                string? authHeader = null;
                foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        _ = int.TryParse(line["Content-Length:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLen);
                    }
                    else if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        authHeader = line["Authorization:".Length..].Trim();
                    }
                }

                // Drain multipart request body cleanly
                int remaining = contentLen;
                var drainBuf = new byte[8192];
                while (remaining > 0)
                {
                    int r = await stream.ReadAsync(drainBuf.AsMemory(0, Math.Min(drainBuf.Length, remaining)), _cts.Token).ConfigureAwait(false);
                    if (r <= 0)
                    {
                        break;
                    }
                    remaining -= r;
                }

                var redirect = RedirectOnceLocation;
                if (!string.IsNullOrEmpty(redirect))
                {
                    RedirectOnceLocation = null;
                    var redirResp = Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {redirect}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(redirResp, _cts.Token).ConfigureAwait(false);
                    return;
                }

                if (!string.Equals(authHeader, $"Bearer {_expectedBearer}", StringComparison.Ordinal))
                {
                    var unauthBody = """{"error":{"message":"Unauthorized"}}"""u8.ToArray();
                    var unauthHdr = Encoding.ASCII.GetBytes($"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {unauthBody.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(unauthHdr, _cts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(unauthBody, _cts.Token).ConfigureAwait(false);
                    return;
                }

                var okBody = JsonSerializer.SerializeToUtf8Bytes(new { text = _transcript });
                var okHdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {okBody.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(okHdr, _cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(okBody, _cts.Token).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _acceptLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    // ==================== DELAYED LOOPBACK CDP SERVER FOR MID-TYPING STOP ====================

    private sealed class E2ESlowTypingCdpServer : IAsyncDisposable
    {
        private const string Rfc6455Guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentBag<TcpClient> _clients = [];
        private readonly StringBuilder _typed = new();
        private readonly Lock _typedGate = new();
        private readonly int _perKeyDelayMs;
        private readonly Task _acceptTask;

        public E2ESlowTypingCdpServer(int perKeyDelayMs)
        {
            _perKeyDelayMs = perKeyDelayMs;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            EndpointUrl = $"http://127.0.0.1:{Port}";
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }
        public string EndpointUrl { get; }

        public string TypedText
        {
            get
            {
                lock (_typedGate)
                {
                    return _typed.ToString();
                }
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _clients.Add(client);
                _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            try
            {
                await using var stream = client.GetStream();
                var headerBytes = new List<byte>(1024);
                var b = new byte[1];
                while (headerBytes.Count < 16384)
                {
                    int n = await stream.ReadAsync(b, _cts.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        return;
                    }
                    headerBytes.Add(b[0]);
                    int c = headerBytes.Count;
                    if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    {
                        break;
                    }
                }

                var reqText = Encoding.ASCII.GetString(headerBytes.ToArray());
                var lines = reqText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    return;
                }

                var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var path = parts.Length > 1 ? parts[1] : "/";

                string? wsKey = null;
                foreach (var line in lines)
                {
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    {
                        wsKey = line["Sec-WebSocket-Key:".Length..].Trim();
                    }
                }

                if (wsKey is not null)
                {
                    string acceptKey = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + Rfc6455Guid)));
                    var upgrade = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {acceptKey}\r\n\r\n");
                    await stream.WriteAsync(upgrade, _cts.Token).ConfigureAwait(false);
                    await HandleWebSocketLoopAsync(stream).ConfigureAwait(false);
                    return;
                }

                string jsonBody = path.StartsWith("/json/version", StringComparison.OrdinalIgnoreCase)
                    ? $"{{\"Browser\":\"SlowCdp/1.0\",\"webSocketDebuggerUrl\":\"ws://127.0.0.1:{Port}/devtools/browser/slow\"}}"
                    : $"[{{\"id\":\"tab_slow_1\",\"type\":\"page\",\"title\":\"Slow Type Fixture\",\"url\":\"http://127.0.0.1:{Port}/workspace-dashboard\",\"webSocketDebuggerUrl\":\"ws://127.0.0.1:{Port}/devtools/page/tab_slow_1\"}}]";

                var bodyBytes = Utf8NoBom.GetBytes(jsonBody);
                var hdrBytes = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(hdrBytes, _cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, _cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task HandleWebSocketLoopAsync(NetworkStream stream)
        {
            while (!_cts.IsCancellationRequested)
            {
                var msg = await ReadWebSocketTextFrameAsync(stream, _cts.Token).ConfigureAwait(false);
                if (msg is null)
                {
                    break;
                }

                using var doc = JsonDocument.Parse(msg);
                int id = doc.RootElement.GetProperty("id").GetInt32();
                string method = doc.RootElement.GetProperty("method").GetString() ?? "";

                object resultObj = new { };
                if (method == "Input.dispatchKeyEvent")
                {
                    var p = doc.RootElement.GetProperty("params");
                    var evType = JsonWire.GetString(p, "type") ?? "";
                    if (evType is "keyDown" or "char")
                    {
                        var text = JsonWire.GetString(p, "text") ?? "";
                        if (!string.IsNullOrEmpty(text))
                        {
                            await Task.Delay(_perKeyDelayMs, _cts.Token).ConfigureAwait(false);
                            lock (_typedGate)
                            {
                                _typed.Append(text);
                            }
                        }
                    }
                }
                else if (method == "Runtime.evaluate")
                {
                    string currentTyped;
                    lock (_typedGate) { currentTyped = _typed.ToString(); }
                    resultObj = new
                    {
                        result = new
                        {
                            type = "object",
                            value = new
                            {
                                found = true,
                                isSensitive = false,
                                isConsequentialForm = false,
                                url = $"http://127.0.0.1:{Port}/workspace-dashboard",
                                title = "Slow Type Fixture",
                                elements = new[] { new { refId = "e1", tagName = "input", selector = "#search-filter", redactedValuePreview = currentTyped } }
                            }
                        }
                    };
                }
                else if (method == "Page.captureScreenshot")
                {
                    resultObj = new { data = Convert.ToBase64String(BinaryFixtures.Png1x1) };
                }
                else if (method == "Page.getNavigationHistory")
                {
                    resultObj = new
                    {
                        currentIndex = 0,
                        entries = new[] { new { id = 1, url = $"http://127.0.0.1:{Port}/workspace-dashboard", title = "Slow Type Fixture" } }
                    };
                }

                var respBytes = JsonSerializer.SerializeToUtf8Bytes(new { id, result = resultObj });
                await WriteWebSocketTextFrameAsync(stream, respBytes, _cts.Token).ConfigureAwait(false);
            }
        }

        private static async Task<string?> ReadWebSocketTextFrameAsync(Stream stream, CancellationToken ct)
        {
            var hdr = new byte[2];
            if (!await ReadExactAsync(stream, hdr, ct).ConfigureAwait(false))
            {
                return null;
            }

            int opcode = hdr[0] & 0x0F;
            if (opcode == 0x8)
            {
                return null;
            }

            bool masked = (hdr[1] & 0x80) != 0;
            long len = hdr[1] & 0x7F;
            if (len == 126)
            {
                var ext = new byte[2];
                if (!await ReadExactAsync(stream, ext, ct).ConfigureAwait(false)) return null;
                len = BinaryPrimitives.ReadUInt16BigEndian(ext);
            }
            else if (len == 127)
            {
                var ext = new byte[8];
                if (!await ReadExactAsync(stream, ext, ct).ConfigureAwait(false)) return null;
                len = BinaryPrimitives.ReadInt64BigEndian(ext);
            }

            var maskKey = new byte[4];
            if (masked && !await ReadExactAsync(stream, maskKey, ct).ConfigureAwait(false))
            {
                return null;
            }

            var payload = new byte[len];
            if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            {
                return null;
            }

            if (masked)
            {
                for (int i = 0; i < payload.Length; i++)
                {
                    payload[i] ^= maskKey[i % 4];
                }
            }

            return Utf8NoBom.GetString(payload);
        }

        private static async Task WriteWebSocketTextFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
        {
            byte[] header;
            if (payload.Length < 126)
            {
                header = [0x81, (byte)payload.Length];
            }
            else if (payload.Length <= ushort.MaxValue)
            {
                header = new byte[4];
                header[0] = 0x81;
                header[1] = 126;
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2, 2), (ushort)payload.Length);
            }
            else
            {
                header = new byte[10];
                header[0] = 0x81;
                header[1] = 127;
                BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(2, 8), payload.Length);
            }

            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    return false;
                }
                offset += n;
            }
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            foreach (var c in _clients)
            {
                try { c.Close(); c.Dispose(); } catch { }
            }
            try { await _acceptTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    // ==================== PURE-BCL WIN32 EXTERNAL TARGET WINDOW ====================

    internal static async Task<int> RunMockGuiWindowProcessAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return 1;

        string title = "DemoOrderGui Utility";
        string? hwndFile = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].Equals("--title", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                title = args[++i];
            else if (args[i].Equals("--hwnd-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                hwndFile = args[++i];
        }

        using var win = E2EWin32TargetWindow.Create(title);
        if (!string.IsNullOrWhiteSpace(hwndFile))
        {
            string tmp = hwndFile + ".tmp";
            await File.WriteAllTextAsync(
                tmp,
                string.Create(CultureInfo.InvariantCulture, $"{Environment.ProcessId}|{win.Hwnd}"),
                Utf8NoBom).ConfigureAwait(false);
            File.Move(tmp, hwndFile, overwrite: true);
        }

        using var maxLifetimeCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            _ = await Console.In.ReadLineAsync(maxLifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<(string ExePath, int Pid, long Hwnd, Process Proc)> StartExternalDemoGuiWindowAsync(
        TestContext ctx,
        string exeStem,
        string windowTitle)
    {
        string selfExe = ctx.MockWorkerExe;
        string selfDir = Path.GetDirectoryName(selfExe)!;
        string selfStem = Path.GetFileNameWithoutExtension(selfExe);
        string guiDir = ctx.CreateSubdirectory("ext-gui-" + exeStem);
        string copiedExe = Path.Combine(guiDir, exeStem + ".exe");

        File.Copy(selfExe, copiedExe, overwrite: true);
        foreach (string ext in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            string src = Path.Combine(selfDir, selfStem + ext);
            if (File.Exists(src))
            {
                File.Copy(src, Path.Combine(guiDir, selfStem + ext), overwrite: true);
            }
        }

        string hwndFile = Path.Combine(guiDir, "ready.hwnd");
        var psi = CliHarness.CreateBaseStartInfo(copiedExe);
        psi.ArgumentList.Add("--mock-gui-window");
        psi.ArgumentList.Add("--title");
        psi.ArgumentList.Add(windowTitle);
        psi.ArgumentList.Add("--hwnd-file");
        psi.ArgumentList.Add(hwndFile);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{copiedExe}'.");
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (File.Exists(hwndFile))
            {
                string raw = (await File.ReadAllTextAsync(hwndFile).ConfigureAwait(false)).Trim();
                string[] parts = raw.Split('|');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) &&
                    long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long hwnd) &&
                    pid > 0 && hwnd != 0)
                {
                    return (copiedExe, pid, hwnd, proc);
                }
            }

            if (proc.HasExited)
                break;
            await Task.Delay(25).ConfigureAwait(false);
        }

        try { proc.Kill(entireProcessTree: true); } catch { }
        proc.Dispose();
        throw new TimeoutException($"External GUI mock '{copiedExe}' did not report hwnd within 8s.");
    }

    private sealed class E2EWin32TargetWindow : IDisposable
    {
        private const int IdButton = 101;
        private const int IdEdit = 102;
        private const int IdCheckbox = 103;

        private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_TABSTOP = 0x00010000;
        private const uint WS_BORDER = 0x00800000;
        private const uint BS_PUSHBUTTON = 0x00000000;
        private const uint BS_AUTOCHECKBOX = 0x00000003;
        private const uint ES_AUTOHSCROLL = 0x0080;

        private const uint WM_CLOSE = 0x0010;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_COMMAND = 0x0111;
        private const uint BM_GETCHECK = 0x00F0;
        private const int SW_SHOW = 5;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public nint hInstance;
            public nint hIcon;
            public nint hCursor;
            public nint hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public nint hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public nint hwnd;
            public uint message;
            public nuint wParam;
            public nint lParam;
            public uint time;
            public POINT pt;
        }

        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _staThread;
        private readonly string _title;
        private readonly string _className;
        private WndProcDelegate? _wndProcKeepAlive;
        private nint _hwnd;
        private nint _editHwnd;
        private nint _checkboxHwnd;
        private int _invokeClicks;
        private Exception? _creationError;
        private int _disposed;

        [SupportedOSPlatform("windows")]
        private E2EWin32TargetWindow(string title, string? customClassName)
        {
            _title = title;
            _className = customClassName ?? $"KittexE2ETarget_{Guid.NewGuid():N}";
            _staThread = new Thread(RunStaLoop)
            {
                IsBackground = true,
                Name = "KittexE2EWin32Target"
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();
            _ready.Wait(TimeSpan.FromSeconds(8));
            if (_creationError is not null)
            {
                throw new InvalidOperationException($"Failed creating E2E Win32 target window '{title}': {_creationError.Message}", _creationError);
            }
        }

        [SupportedOSPlatform("windows")]
        public static E2EWin32TargetWindow Create(string title, string? customClassName = null) =>
            new(title, customClassName);

        public long Hwnd => Volatile.Read(ref _hwnd);

        public int InvokeClicks => Volatile.Read(ref _invokeClicks);

        public string ReadEditText()
        {
            nint h = Volatile.Read(ref _editHwnd);
            if (h == 0)
            {
                return "";
            }

            int len = GetWindowTextLengthW(h);
            if (len <= 0)
            {
                return "";
            }

            var buf = new char[len + 2];
            int copied = GetWindowTextW(h, buf, buf.Length);
            return copied > 0 ? new string(buf, 0, copied) : "";
        }

        public bool IsCheckboxChecked()
        {
            nint h = Volatile.Read(ref _checkboxHwnd);
            return h != 0 && SendMessageW(h, BM_GETCHECK, 0, 0) == 1;
        }

        public void BringToForegroundBestEffort()
        {
            nint h = Volatile.Read(ref _hwnd);
            if (h != 0)
            {
                const uint SWP_NOSIZE = 0x0001;
                const uint SWP_NOMOVE = 0x0002;
                const uint SWP_SHOWWINDOW = 0x0040;
                _ = SetWindowPos(h, (nint)(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                _ = SetWindowPos(h, (nint)(-2), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                _ = BringWindowToTop(h);
                _ = SetForegroundWindow(h);
            }
        }

        public void MoveByOffset(int dx, int dy)
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            nint h = Volatile.Read(ref _hwnd);
            if (h != 0 && GetWindowRect(h, out RECT rect))
            {
                const uint SWP_NOSIZE = 0x0001;
                const uint SWP_NOZORDER = 0x0004;
                const uint SWP_NOACTIVATE = 0x0010;
                _ = SetWindowPos(h, 0, rect.Left + dx, rect.Top + dy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        public static bool TryNudgePhysicalCursor(int x, int y) =>
            OperatingSystem.IsWindows() && SetCursorPos(x, y);

        private void RunStaLoop()
        {
            nint hInst = GetModuleHandleW(null);
            bool registeredClass = false;
            try
            {
                _wndProcKeepAlive = WndProc;
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = _wndProcKeepAlive,
                    hInstance = hInst,
                    hbrBackground = (nint)6,
                    lpszClassName = _className
                };

                ushort atom = RegisterClassExW(ref wc);
                registeredClass = atom != 0;

                nint mainHwnd = CreateWindowExW(
                    0, _className, _title,
                    WS_OVERLAPPEDWINDOW | WS_VISIBLE,
                    110, 110, 420, 260, 0, 0, hInst, 0);

                if (mainHwnd == 0)
                {
                    _creationError = new InvalidOperationException($"CreateWindowExW failed (err={Marshal.GetLastWin32Error()}).");
                    _ready.Set();
                    return;
                }

                _ = CreateWindowExW(
                    0, "BUTTON", "Run Action",
                    WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON,
                    20, 20, 140, 32, mainHwnd, (nint)IdButton, hInst, 0);

                _editHwnd = CreateWindowExW(
                    0, "EDIT", "",
                    WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_BORDER | ES_AUTOHSCROLL,
                    20, 68, 240, 28, mainHwnd, (nint)IdEdit, hInst, 0);

                _checkboxHwnd = CreateWindowExW(
                    0, "BUTTON", "Enable Audit",
                    WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTOCHECKBOX,
                    20, 112, 180, 28, mainHwnd, (nint)IdCheckbox, hInst, 0);

                _ = ShowWindow(mainHwnd, SW_SHOW);
                _ = UpdateWindow(mainHwnd);
                Volatile.Write(ref _hwnd, mainHwnd);
                _ready.Set();

                while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
                {
                    _ = TranslateMessage(ref msg);
                    _ = DispatchMessageW(ref msg);
                }
            }
            catch (Exception ex)
            {
                _creationError = ex;
                _ready.Set();
            }
            finally
            {
                if (registeredClass)
                {
                    _ = UnregisterClassW(_className, hInst);
                }
            }
        }

        private nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
        {
            if (msg == WM_COMMAND)
            {
                int ctrlId = (int)(wParam & 0xFFFF);
                int notifyCode = (int)((wParam >> 16) & 0xFFFF);
                if (ctrlId == IdButton && notifyCode == 0)
                {
                    Interlocked.Increment(ref _invokeClicks);
                    return 0;
                }
            }
            else if (msg == WM_CLOSE)
            {
                _ = DestroyWindow(hWnd);
                return 0;
            }
            else if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return 0;
            }

            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            nint h = Volatile.Read(ref _hwnd);
            if (h != 0)
            {
                _ = PostMessageW(h, WM_CLOSE, 0, 0);
            }

            if (_staThread.IsAlive)
            {
                _ = _staThread.Join(TimeSpan.FromSeconds(3));
            }
            _ready.Dispose();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWindowExW(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool UpdateWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint SendMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(nint hWnd, [Out] char[] lpString, int nMaxCount);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    }
}
