namespace Kittex.Core;

public static class RemoteWebConsoleAssets
{
    public const string ContentSecurityPolicyHeaderValue =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; font-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static string HtmlDocument { get; } = """
<!DOCTYPE html>
<html lang="en" data-theme="light">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Kittex · Remote Console (44.64.0.24)</title>
  <style>
    :root, [data-theme="light"] {
      --paper: #FFFCF8;
      --sidebar: #F8EEEA;
      --card: #FFFEFC;
      --user-bubble: #F6ECE8;
      --ink: #413238;
      --secondary-ink: #6E575F;
      --rose: #83475A;
      --blossom: #F1C8CD;
      --rule: #DFCECC;
      --danger: #9E3B4B;
      --ok: #3B6E52;
    }
    [data-theme="warm"] {
      --paper: #EDE2DA;
      --sidebar: #E5D7CE;
      --card: #F3EAE3;
      --user-bubble: #E6D8CF;
      --ink: #38292F;
      --secondary-ink: #634D55;
      --rose: #7A3E51;
      --blossom: #E6BCC3;
      --rule: #D2C0BA;
      --danger: #963544;
      --ok: #35634A;
    }
    [data-theme="dark"] {
      --paper: #1C1619;
      --sidebar: #161114;
      --card: #261E22;
      --user-bubble: #2D2328;
      --ink: #F3EAE5;
      --secondary-ink: #BDAAB1;
      --rose: #E497A8;
      --blossom: #4A2E36;
      --rule: #3B2E34;
      --danger: #F08A9B;
      --ok: #84C9A3;
    }
    * { box-sizing: border-box; }
    html, body {
      margin: 0;
      padding: 0;
      height: 100%;
      background: var(--paper);
      color: var(--ink);
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", system-ui, sans-serif;
      font-size: 14px;
      line-height: 1.55;
    }
    h1, h2, h3, .serif-heading {
      font-family: "Lora", "Iowan Old Style", Georgia, serif;
      font-weight: 600;
      margin: 0;
      letter-spacing: -0.01em;
    }
    code, pre {
      font-family: "Cascadia Code", "SFMono-Regular", Consolas, "Liberation Mono", monospace;
      font-size: 12.5px;
    }
    button, select, input, textarea {
      font: inherit;
      color: var(--ink);
    }
    button:focus-visible, select:focus-visible, input:focus-visible, textarea:focus-visible {
      outline: 2px solid var(--rose);
      outline-offset: 2px;
    }
    .app-shell {
      display: grid;
      grid-template-columns: 288px 1fr;
      height: 100vh;
      overflow: hidden;
    }
    .left-rail {
      background: var(--sidebar);
      border-right: 1px solid var(--rule);
      display: flex;
      flex-direction: column;
      padding: 16px 14px;
      gap: 12px;
      overflow-y: auto;
    }
    .brand-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
    }
    .brand-title {
      display: flex;
      align-items: center;
      gap: 8px;
      font-size: 18px;
    }
    .sprig-svg {
      width: 56px;
      height: 24px;
      flex-shrink: 0;
    }
    .peer-pill {
      font-size: 11.5px;
      padding: 3px 9px;
      border-radius: 999px;
      background: var(--card);
      border: 1px solid var(--rule);
      color: var(--secondary-ink);
    }
    .rail-section-label {
      font-size: 11px;
      text-transform: uppercase;
      letter-spacing: 0.06em;
      color: var(--secondary-ink);
      margin-top: 4px;
    }
    .field-stack {
      display: flex;
      flex-direction: column;
      gap: 6px;
    }
    .control-input, select {
      width: 100%;
      padding: 7px 10px;
      border-radius: 8px;
      border: 1px solid var(--rule);
      background: var(--card);
    }
    .btn {
      padding: 7px 12px;
      border-radius: 8px;
      border: 1px solid var(--rule);
      background: var(--card);
      cursor: pointer;
      transition: background 120ms ease, border-color 120ms ease;
    }
    .btn:hover { border-color: var(--rose); }
    .btn-primary {
      background: var(--rose);
      color: #FFFCF8;
      border-color: var(--rose);
      font-weight: 500;
    }
    [data-theme="dark"] .btn-primary { color: #1C1619; }
    .btn-danger {
      border-color: var(--danger);
      color: var(--danger);
    }
    .btn-row {
      display: flex;
      gap: 6px;
      flex-wrap: wrap;
    }
    .segmented {
      display: inline-flex;
      background: var(--card);
      border: 1px solid var(--rule);
      border-radius: 999px;
      padding: 2px;
      gap: 2px;
    }
    .segmented button {
      border: none;
      background: transparent;
      padding: 4px 10px;
      border-radius: 999px;
      cursor: pointer;
      font-size: 12px;
      color: var(--secondary-ink);
    }
    .segmented button.active {
      background: var(--blossom);
      color: var(--ink);
      font-weight: 600;
    }
    .thread-list {
      flex: 1;
      overflow-y: auto;
      display: flex;
      flex-direction: column;
      gap: 4px;
      min-height: 120px;
    }
    .thread-item {
      text-align: left;
      padding: 8px 10px;
      border-radius: 8px;
      border: 1px solid transparent;
      background: transparent;
      cursor: pointer;
      display: flex;
      flex-direction: column;
      gap: 3px;
    }
    .thread-item:hover { background: var(--card); }
    .thread-item.selected {
      background: var(--card);
      border-color: var(--rose);
    }
    .thread-item-top {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 6px;
    }
    .thread-title {
      font-weight: 500;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .badge {
      font-size: 10.5px;
      padding: 1px 6px;
      border-radius: 999px;
      border: 1px solid var(--rule);
      color: var(--secondary-ink);
      text-transform: uppercase;
    }
    .main-pane {
      display: flex;
      flex-direction: column;
      height: 100vh;
      overflow: hidden;
    }
    .top-bar {
      padding: 12px 22px;
      border-bottom: 1px solid var(--rule);
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 12px;
      background: var(--paper);
    }
    .auth-banner {
      padding: 12px 22px;
      background: var(--sidebar);
      border-bottom: 1px solid var(--rule);
      display: flex;
      align-items: center;
      gap: 10px;
      flex-wrap: wrap;
    }
    .auth-banner.hidden { display: none; }
    .stream-viewport {
      flex: 1;
      overflow-y: auto;
      padding: 22px 28px;
      display: flex;
      flex-direction: column;
      gap: 14px;
    }
    .msg-card {
      max-width: 820px;
      padding: 13px 16px;
      border-radius: 12px;
      border: 1px solid var(--rule);
      background: var(--card);
    }
    .msg-card.user {
      align-self: flex-end;
      background: var(--user-bubble);
    }
    .msg-meta {
      font-size: 11.5px;
      color: var(--secondary-ink);
      margin-bottom: 6px;
      display: flex;
      justify-content: space-between;
      gap: 10px;
    }
    .msg-body p { margin: 0 0 8px 0; white-space: pre-wrap; word-break: break-word; }
    .msg-body p:last-child { margin-bottom: 0; }
    .msg-body h1, .msg-body h2, .msg-body h3, .msg-body h4 {
      margin: 10px 0 6px 0;
      line-height: 1.3;
    }
    .msg-body h1:first-child, .msg-body h2:first-child, .msg-body h3:first-child, .msg-body h4:first-child {
      margin-top: 0;
    }
    .msg-body h1 { font-size: 18px; }
    .msg-body h2 { font-size: 16px; }
    .msg-body h3 { font-size: 14.5px; }
    .msg-body h4 { font-size: 14px; }
    .msg-body ul, .msg-body ol {
      margin: 4px 0 8px 0;
      padding-left: 20px;
    }
    .msg-body li { margin: 2px 0; word-break: break-word; }
    .msg-body li > ul, .msg-body li > ol { margin: 2px 0 2px 0; }
    .msg-body code {
      padding: 1px 5px;
      border-radius: 5px;
      background: var(--sidebar);
      border: 1px solid var(--rule);
    }
    .msg-body pre {
      margin: 8px 0;
      padding: 10px 12px;
      border-radius: 8px;
      background: var(--sidebar);
      border: 1px solid var(--rule);
      overflow-x: auto;
    }
    .msg-body pre code {
      padding: 0;
      border: none;
      background: transparent;
    }
    .msg-body blockquote {
      margin: 6px 0;
      padding: 4px 12px;
      border-left: 3px solid var(--rose);
      color: var(--secondary-ink);
    }
    .msg-body hr {
      border: none;
      border-top: 1px solid var(--rule);
      margin: 10px 0;
    }
    .msg-body a {
      color: var(--rose);
      text-decoration: underline;
    }
    details.activity-card {
      max-width: 820px;
      border: 1px solid var(--rule);
      border-radius: 10px;
      background: var(--card);
      padding: 8px 12px;
    }
    details.activity-card summary {
      cursor: pointer;
      font-size: 13px;
      color: var(--secondary-ink);
      font-weight: 500;
    }
    .approval-box {
      max-width: 820px;
      border: 1.5px solid var(--rose);
      border-radius: 12px;
      background: var(--card);
      padding: 12px 15px;
      display: flex;
      flex-direction: column;
      gap: 8px;
    }
    .artifact-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 10px;
      padding: 8px 12px;
      border-radius: 8px;
      border: 1px solid var(--rule);
      background: var(--sidebar);
      margin-top: 8px;
    }
    .composer-bar {
      padding: 12px 22px 14px 22px;
      border-top: 1px solid var(--rule);
      background: var(--paper);
      display: flex;
      flex-direction: column;
      gap: 8px;
    }
    .composer-shell {
      border: 1px solid var(--rule);
      border-radius: 14px;
      background: var(--card);
      padding: 10px 12px;
      display: flex;
      flex-direction: column;
      gap: 8px;
    }
    textarea#promptInput {
      width: 100%;
      min-height: 52px;
      max-height: 180px;
      resize: vertical;
      padding: 2px 2px;
      border: none;
      outline: none;
      background: transparent;
    }
    .composer-controls-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 10px;
      flex-wrap: wrap;
    }
    .composer-pills-left {
      display: flex;
      align-items: center;
      gap: 8px;
      flex-wrap: wrap;
    }
    .flyout-anchor {
      position: relative;
      display: inline-flex;
    }
    .pill-btn {
      padding: 5px 11px;
      border-radius: 999px;
      border: 1px solid var(--rule);
      background: var(--sidebar);
      color: var(--ink);
      font-size: 12px;
      cursor: pointer;
      white-space: nowrap;
      transition: border-color 120ms ease, background 120ms ease;
    }
    .pill-btn:hover { border-color: var(--rose); }
    .pill-btn.hidden { display: none; }
    .flyout-menu {
      position: absolute;
      bottom: calc(100% + 8px);
      left: 0;
      z-index: 50;
      background: var(--card);
      border: 1px solid var(--rule);
      border-radius: 12px;
      box-shadow: 0 10px 30px rgba(0, 0, 0, 0.28);
      padding: 10px;
      display: flex;
      flex-direction: column;
      gap: 6px;
    }
    .flyout-menu.hidden { display: none; }
    .model-flyout {
      width: 360px;
      max-width: calc(100vw - 48px);
    }
    .thinking-flyout {
      min-width: 175px;
    }
    .flyout-header {
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: 8px;
      padding: 2px 4px 6px 4px;
      border-bottom: 1px solid var(--rule);
    }
    .flyout-header-meta {
      font-size: 11px;
      color: var(--secondary-ink);
      line-height: 1.35;
      word-break: break-word;
    }
    .flyout-refresh-btn {
      border: none;
      background: transparent;
      color: var(--ink);
      font-size: 11.5px;
      cursor: pointer;
      padding: 2px 6px;
      border-radius: 6px;
      white-space: nowrap;
      flex-shrink: 0;
    }
    .flyout-refresh-btn:hover { background: var(--sidebar); }
    .flyout-scroll {
      max-height: 300px;
      overflow-y: auto;
      display: flex;
      flex-direction: column;
      gap: 2px;
      padding-right: 2px;
    }
    .conn-group-hdr {
      padding: 6px 6px 2px 6px;
      display: flex;
      flex-direction: column;
      gap: 1px;
    }
    .conn-group-title {
      font-size: 11px;
      font-weight: 600;
      color: var(--secondary-ink);
    }
    .conn-group-title.active { color: var(--rose); }
    .conn-group-sub {
      font-size: 10px;
      color: var(--secondary-ink);
    }
    .flyout-opt-btn {
      width: 100%;
      text-align: left;
      border: none;
      background: transparent;
      color: var(--ink);
      font-size: 12px;
      padding: 5px 10px;
      border-radius: 7px;
      cursor: pointer;
    }
    .flyout-opt-btn:hover { background: var(--sidebar); }
    .flyout-opt-btn.selected { font-weight: 600; }
    .flyout-custom-row {
      display: flex;
      gap: 6px;
      padding-top: 6px;
      border-top: 1px solid var(--rule);
    }
    .flyout-custom-row input {
      flex: 1;
      min-width: 0;
      padding: 5px 9px;
      font-size: 12px;
      border-radius: 7px;
      border: 1px solid var(--rule);
      background: var(--sidebar);
    }
    .status-line {
      font-size: 12px;
      color: var(--secondary-ink);
    }
  </style>
</head>
<body>
  <div class="app-shell">
    <aside class="left-rail" aria-label="Remote Console Navigation">
      <div class="brand-row">
        <div class="brand-title serif-heading">
          <span>Kittex Remote</span>
          <svg class="sprig-svg" viewBox="0 0 96 40" aria-hidden="true">
            <path d="M 8,31 Q 30,27 52,19 Q 70,13 88,9 M 38,24 Q 33,17 26,14 M 62,16 Q 67,23 75,25"
                  fill="none" stroke="var(--rose)" stroke-width="1.4" stroke-linecap="round" />
            <circle cx="52" cy="14" r="5" fill="var(--blossom)" stroke="var(--rose)" stroke-width="1.1" />
            <circle cx="77" cy="10" r="4" fill="var(--blossom)" stroke="var(--rose)" stroke-width="1.1" />
          </svg>
        </div>
      </div>
      <div class="peer-pill" id="serverSummaryPill">TLS 1.3 · Peer 44.64.0.24</div>

      <div class="btn-row">
        <button type="button" class="btn btn-primary" id="newSessionBtn">+ New remote session</button>
        <button type="button" class="btn" id="clearHistoryBtn">Clear history</button>
      </div>

      <div class="field-stack">
        <label class="rail-section-label" for="modeSelect">Session Mode</label>
        <div class="segmented" role="group" aria-label="Session Mode">
          <button type="button" id="modeChatBtn" class="active">Chat</button>
          <button type="button" id="modeWorkBtn">Work</button>
        </div>
      </div>

      <div class="field-stack">
        <label class="rail-section-label" for="projectSelect">Shared Project (Optional)</label>
        <select id="projectSelect"></select>
      </div>

      <div class="field-stack" id="workPolicyGroup">
        <label class="rail-section-label" for="policySelect">Work Autonomy Policy</label>
        <select id="policySelect">
          <option value="ask_before_edits_and_commands">Ask before edits &amp; commands</option>
          <option value="plan_first">Plan first</option>
          <option value="auto_within_project_scope">Auto within project</option>
        </select>
      </div>

      <div class="rail-section-label">Isolated Remote Sessions</div>
      <div class="thread-list" id="threadList" role="listbox" aria-label="Remote conversations"></div>
    </aside>

    <main class="main-pane">
      <header class="top-bar">
        <div>
          <h1 id="activeThreadHeading" style="font-size: 19px;">Remote Session</h1>
          <div class="status-line" id="capabilityStatusLine">Isolated remote store · Zero host thread leakage</div>
        </div>
        <div class="btn-row" style="align-items: center;">
          <div class="segmented" role="group" aria-label="Visual Mode">
            <button type="button" data-theme-choice="light" class="active">Light</button>
            <button type="button" data-theme-choice="warm">Warm</button>
            <button type="button" data-theme-choice="dark">Dark</button>
          </div>
          <button type="button" class="btn" id="signOutTokenBtn">Token…</button>
        </div>
      </header>

      <section class="auth-banner" id="authBanner" aria-label="Bearer Token Sign-In">
        <label for="bearerTokenInput" style="font-weight: 500;">Bearer Token:</label>
        <input type="password" id="bearerTokenInput" class="control-input" style="max-width: 340px;"
               placeholder="ktx_rc_..." autocomplete="off" />
        <button type="button" class="btn btn-primary" id="connectTokenBtn">Connect</button>
        <span class="status-line" id="authStatusText">Stored in sessionStorage only (never in URL).</span>
      </section>

      <section class="stream-viewport" id="streamViewport" aria-live="polite"></section>

      <footer class="composer-bar">
        <div class="composer-shell">
          <textarea id="promptInput" placeholder="Send an isolated Chat or Work prompt from 44.64.0.24…"></textarea>
          <div class="composer-controls-row">
            <div class="composer-pills-left">
              <div class="flyout-anchor" id="modelFlyoutAnchor">
                <button type="button" class="pill-btn" id="composerModelBtn" aria-haspopup="true">Local demo · Scripted ▾</button>
                <div class="flyout-menu model-flyout hidden" id="composerModelFlyout" role="dialog" aria-label="Choose connection and model">
                  <div class="flyout-header">
                    <div class="flyout-header-meta" id="composerModelHeaderMeta">Local demo · Scripted</div>
                    <button type="button" class="flyout-refresh-btn" id="composerRefreshModelsBtn">↻ Refresh models</button>
                  </div>
                  <div class="flyout-scroll" id="composerModelList"></div>
                  <div class="flyout-custom-row">
                    <input type="text" id="composerCustomModelInput" placeholder="Custom model ID..." autocomplete="off" />
                    <button type="button" class="btn" id="composerUseCustomModelBtn" style="padding: 5px 10px; font-size: 12px;">Use model</button>
                  </div>
                </div>
              </div>

              <div class="flyout-anchor" id="thinkingFlyoutAnchor">
                <button type="button" class="pill-btn hidden" id="composerThinkingBtn" aria-haspopup="true">Thinking: Auto ▾</button>
                <div class="flyout-menu thinking-flyout hidden" id="composerThinkingFlyout" role="menu" aria-label="Choose thinking effort">
                  <div id="composerThinkingList" style="display: flex; flex-direction: column; gap: 2px;"></div>
                </div>
              </div>
            </div>

            <div class="btn-row">
              <button type="button" class="btn btn-primary" id="sendPromptBtn">↑ Send</button>
              <button type="button" class="btn btn-danger" id="stopRunBtn" disabled>Stop</button>
            </div>
          </div>
        </div>
        <div class="status-line" id="streamStatusLine">Ready.</div>
      </footer>
    </main>
  </div>

  <script>
    (() => {
      const TOKEN_KEY = 'kittex_remote_token';
      const THEME_KEY = 'kittex_remote_theme';

      const state = {
        token: sessionStorage.getItem(TOKEN_KEY) || '',
        mode: 'chat',
        threads: [],
        activeThreadId: null,
        activeTaskId: null,
        projects: [],
        connections: [],
        selectedConnectionId: 'local-demo',
        selectedModel: 'Scripted',
        selectedThinkingEffort: 'default',
        streamingAbort: null
      };

      const el = id => document.getElementById(id);
      const authBanner = el('authBanner');
      const tokenInput = el('bearerTokenInput');
      const authStatusText = el('authStatusText');
      const threadList = el('threadList');
      const projectSelect = el('projectSelect');
      const policySelect = el('policySelect');
      const composerModelBtn = el('composerModelBtn');
      const composerModelFlyout = el('composerModelFlyout');
      const composerModelHeaderMeta = el('composerModelHeaderMeta');
      const composerRefreshModelsBtn = el('composerRefreshModelsBtn');
      const composerModelList = el('composerModelList');
      const composerCustomModelInput = el('composerCustomModelInput');
      const composerUseCustomModelBtn = el('composerUseCustomModelBtn');
      const composerThinkingBtn = el('composerThinkingBtn');
      const composerThinkingFlyout = el('composerThinkingFlyout');
      const composerThinkingList = el('composerThinkingList');
      const viewport = el('streamViewport');
      const promptInput = el('promptInput');
      const sendBtn = el('sendPromptBtn');
      const stopBtn = el('stopRunBtn');
      const statusLine = el('streamStatusLine');
      const heading = el('activeThreadHeading');
      const serverPill = el('serverSummaryPill');
      const capLine = el('capabilityStatusLine');

      function formatEffortLabel(wireEffort, provider) {
        switch (wireEffort) {
          case 'off': return 'Off';
          case 'low': return 'Low';
          case 'medium': return 'Medium';
          case 'high': return 'High';
          case 'extra_high':
            return (provider === 'anthropic' || provider === 'gemini') ? 'Max' : 'Extra High';
          default:
            return 'Auto';
        }
      }

      function getActiveConnection() {
        return state.connections.find(c => c.id === state.selectedConnectionId)
          || state.connections[0]
          || { id: 'local-demo', displayName: 'Local demo', provider: 'local', model: 'Scripted', thinkingEffort: 'default', availableModels: ['Scripted', 'offline-demo'], supportedThinkingEfforts: [], modelThinkingEfforts: {} };
      }

      function getSupportedEffortsForActive() {
        const conn = getActiveConnection();
        const model = state.selectedModel || conn.model || '';
        if (conn.modelThinkingEfforts && Array.isArray(conn.modelThinkingEfforts[model])) {
          return conn.modelThinkingEfforts[model];
        }
        if (model === conn.model && Array.isArray(conn.supportedThinkingEfforts)) {
          return conn.supportedThinkingEfforts;
        }
        return [];
      }

      function closeAllFlyouts() {
        composerModelFlyout.classList.add('hidden');
        composerThinkingFlyout.classList.add('hidden');
      }

      function renderComposerModelAndThinkingPills() {
        const active = getActiveConnection();
        state.selectedConnectionId = active.id;
        if (!state.selectedModel) {
          state.selectedModel = active.model || (active.provider === 'local' ? 'Scripted' : '');
        }
        const modelLabel = state.selectedModel || (active.provider === 'local' ? 'Scripted' : 'Choose model');
        composerModelBtn.textContent = active.displayName + ' · ' + modelLabel + ' ▾';

        const destSuffix = active.destinationLabel ? (' · ' + active.destinationLabel) : '';
        composerModelHeaderMeta.textContent = modelLabel + destSuffix;
        const canRefresh = active.provider && active.provider !== 'local' && active.provider !== 'claude-code' && active.provider !== 'codex' && active.accessKind !== 'external_handoff';
        composerRefreshModelsBtn.disabled = !canRefresh;
        composerCustomModelInput.disabled = active.provider === 'local';
        composerUseCustomModelBtn.disabled = active.provider === 'local';

        composerModelList.replaceChildren();
        for (const conn of state.connections) {
          const isSelectedConn = conn.id === active.id;
          const hdr = document.createElement('div');
          hdr.className = 'conn-group-hdr';
          const title = document.createElement('div');
          title.className = 'conn-group-title' + (isSelectedConn ? ' active' : '');
          title.textContent = conn.accountLabel || conn.displayName;
          hdr.appendChild(title);
          if (conn.destinationLabel) {
            const sub = document.createElement('div');
            sub.className = 'conn-group-sub';
            sub.textContent = conn.destinationLabel;
            hdr.appendChild(sub);
          }
          composerModelList.appendChild(hdr);

          const models = Array.isArray(conn.availableModels) && conn.availableModels.length > 0
            ? conn.availableModels
            : (conn.model ? [conn.model] : []);
          if (models.length === 0) {
            const emptyBtn = document.createElement('button');
            emptyBtn.type = 'button';
            emptyBtn.className = 'flyout-opt-btn' + (isSelectedConn ? ' selected' : '');
            emptyBtn.textContent = isSelectedConn ? '● Enter custom model ID below…' : 'Select connection…';
            emptyBtn.addEventListener('click', () => {
              closeAllFlyouts();
              selectConnectionAndModel(conn.id, '', state.selectedThinkingEffort);
            });
            composerModelList.appendChild(emptyBtn);
          } else {
            for (const mId of models) {
              const isCurrent = isSelectedConn && mId === state.selectedModel;
              const optBtn = document.createElement('button');
              optBtn.type = 'button';
              optBtn.className = 'flyout-opt-btn' + (isCurrent ? ' selected' : '');
              optBtn.textContent = isCurrent ? ('● ' + mId) : mId;
              optBtn.addEventListener('click', () => {
                closeAllFlyouts();
                selectConnectionAndModel(conn.id, mId, state.selectedThinkingEffort);
              });
              composerModelList.appendChild(optBtn);
            }
          }
        }

        const supported = getSupportedEffortsForActive();
        composerThinkingList.replaceChildren();
        if (!supported || supported.length === 0) {
          composerThinkingBtn.classList.add('hidden');
          composerThinkingFlyout.classList.add('hidden');
          state.selectedThinkingEffort = 'default';
          return;
        }

        if (!supported.includes(state.selectedThinkingEffort)) {
          if (state.selectedThinkingEffort === 'extra_high' && supported.includes('high')) {
            state.selectedThinkingEffort = 'high';
          } else {
            state.selectedThinkingEffort = 'default';
          }
        }

        composerThinkingBtn.classList.remove('hidden');
        const activeThinkLabel = formatEffortLabel(state.selectedThinkingEffort, active.provider);
        composerThinkingBtn.textContent = 'Thinking: ' + activeThinkLabel + ' ▾';

        for (const eff of supported) {
          const isCurEff = eff === state.selectedThinkingEffort;
          const lbl = formatEffortLabel(eff, active.provider);
          const effBtn = document.createElement('button');
          effBtn.type = 'button';
          effBtn.className = 'flyout-opt-btn' + (isCurEff ? ' selected' : '');
          effBtn.textContent = isCurEff ? ('● ' + lbl) : lbl;
          effBtn.addEventListener('click', () => {
            closeAllFlyouts();
            selectConnectionAndModel(active.id, state.selectedModel, eff);
          });
          composerThinkingList.appendChild(effBtn);
        }
      }

      async function selectConnectionAndModel(connectionId, modelId, thinkingEffort) {
        try {
          const res = await apiJson('/api/v1/remote/connections/select', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
              connectionId,
              model: modelId || null,
              thinkingEffort: thinkingEffort || null
            })
          });
          if (Array.isArray(res.connections)) {
            state.connections = res.connections;
          }
          if (res.connection) {
            state.selectedConnectionId = res.connection.id;
            state.selectedModel = res.connection.model || '';
            state.selectedThinkingEffort = res.connection.thinkingEffort || 'default';
          }
          renderComposerModelAndThinkingPills();
        } catch (err) {
          statusLine.textContent = err.message;
        }
      }

      composerModelBtn.addEventListener('click', e => {
        e.stopPropagation();
        const willOpen = composerModelFlyout.classList.contains('hidden');
        closeAllFlyouts();
        if (willOpen) {
          renderComposerModelAndThinkingPills();
          composerModelFlyout.classList.remove('hidden');
        }
      });

      composerThinkingBtn.addEventListener('click', e => {
        e.stopPropagation();
        const willOpen = composerThinkingFlyout.classList.contains('hidden');
        closeAllFlyouts();
        if (willOpen) {
          renderComposerModelAndThinkingPills();
          composerThinkingFlyout.classList.remove('hidden');
        }
      });

      composerModelFlyout.addEventListener('click', e => e.stopPropagation());
      composerThinkingFlyout.addEventListener('click', e => e.stopPropagation());
      document.addEventListener('click', () => closeAllFlyouts());
      document.addEventListener('keydown', e => {
        if (e.key === 'Escape') closeAllFlyouts();
      });

      composerRefreshModelsBtn.addEventListener('click', async () => {
        const active = getActiveConnection();
        if (!active || active.provider === 'local') return;
        try {
          statusLine.textContent = 'Refreshing models for ' + active.displayName + '…';
          const res = await apiJson('/api/v1/remote/connections/refresh', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ connectionId: active.id })
          });
          if (Array.isArray(res.connections)) state.connections = res.connections;
          renderComposerModelAndThinkingPills();
          const count = (res.connection && Array.isArray(res.connection.availableModels)) ? res.connection.availableModels.length : 0;
          statusLine.textContent = 'Refreshed ' + count + ' model(s) for ' + active.displayName + '.';
        } catch (err) {
          statusLine.textContent = err.message;
        }
      });

      async function applyCustomModelId() {
        const entered = composerCustomModelInput.value.trim();
        if (!entered) return;
        const active = getActiveConnection();
        if (!active || active.provider === 'local') {
          statusLine.textContent = 'Select an API or endpoint connection before applying a custom model ID.';
          return;
        }
        await selectConnectionAndModel(active.id, entered, state.selectedThinkingEffort);
        composerCustomModelInput.value = '';
        closeAllFlyouts();
      }

      composerUseCustomModelBtn.addEventListener('click', applyCustomModelId);
      composerCustomModelInput.addEventListener('keydown', e => {
        if (e.key === 'Enter') {
          e.preventDefault();
          applyCustomModelId();
        }
      });

      function applyTheme(theme) {
        const clean = (theme === 'warm' || theme === 'dark') ? theme : 'light';
        document.documentElement.setAttribute('data-theme', clean);
        try { localStorage.setItem(THEME_KEY, clean); } catch (_) {}
        document.querySelectorAll('[data-theme-choice]').forEach(btn => {
          btn.classList.toggle('active', btn.getAttribute('data-theme-choice') === clean);
        });
      }

      document.querySelectorAll('[data-theme-choice]').forEach(btn => {
        btn.addEventListener('click', () => applyTheme(btn.getAttribute('data-theme-choice')));
      });
      try { applyTheme(localStorage.getItem(THEME_KEY) || 'light'); } catch (_) { applyTheme('light'); }

      function setMode(mode) {
        state.mode = mode === 'work' ? 'work' : 'chat';
        el('modeChatBtn').classList.toggle('active', state.mode === 'chat');
        el('modeWorkBtn').classList.toggle('active', state.mode === 'work');
      }
      el('modeChatBtn').addEventListener('click', () => setMode('chat'));
      el('modeWorkBtn').addEventListener('click', () => setMode('work'));

      function authHeaders(extra) {
        const h = Object.assign({ 'Authorization': 'Bearer ' + state.token }, extra || {});
        return h;
      }

      async function apiJson(path, options) {
        const opts = Object.assign({}, options || {});
        opts.headers = authHeaders(opts.headers);
        const res = await fetch(path, opts);
        const data = await res.json().catch(() => ({ ok: false, error: { message: 'Invalid JSON response' } }));
        if (res.status === 401) {
          authBanner.classList.remove('hidden');
          authStatusText.textContent = (data.error && data.error.message) || 'Authentication required.';
        }
        if (!res.ok || data.ok === false) {
          const msg = (data.error && data.error.message) || ('HTTP ' + res.status);
          throw new Error(msg);
        }
        return data;
      }

      function appendInlineMarkdown(parent, raw, depth) {
        const text = String(raw || '');
        if (!text) return;
        if ((depth || 0) > 6) {
          parent.appendChild(document.createTextNode(text));
          return;
        }

        const patterns = [
          { kind: 'code', re: /`([^`\n]+)`/ },
          { kind: 'link', re: /\[([^\]]+)\]\((https?:\/\/[^\s)]+)\)/ },
          { kind: 'bold', re: /\*\*([\s\S]+?)\*\*/ },
          { kind: 'bold_u', re: /(?<![A-Za-z0-9_])__([\s\S]+?)__(?![A-Za-z0-9_])/ },
          { kind: 'strike', re: /~~([^~\n]+?)~~/ },
          { kind: 'italic', re: /(?<![A-Za-z0-9*])\*([^*\n]+?)\*(?![A-Za-z0-9*])/ },
          { kind: 'italic_u', re: /(?<![A-Za-z0-9_])_([^_\n]+?)_(?![A-Za-z0-9_])/ }
        ];

        let rest = text;
        while (rest.length > 0) {
          let best = null;
          let bestKind = '';
          for (const p of patterns) {
            const m = p.re.exec(rest);
            if (m && (best === null || m.index < best.index)) {
              best = m;
              bestKind = p.kind;
            }
          }

          if (!best) {
            parent.appendChild(document.createTextNode(rest));
            break;
          }

          if (best.index > 0) {
            parent.appendChild(document.createTextNode(rest.slice(0, best.index)));
          }

          const nextDepth = (depth || 0) + 1;
          if (bestKind === 'code') {
            const c = document.createElement('code');
            c.textContent = best[1];
            parent.appendChild(c);
          } else if (bestKind === 'link') {
            const a = document.createElement('a');
            a.href = best[2];
            a.target = '_blank';
            a.rel = 'noopener noreferrer';
            appendInlineMarkdown(a, best[1], nextDepth);
            parent.appendChild(a);
          } else if (bestKind === 'bold' || bestKind === 'bold_u') {
            const s = document.createElement('strong');
            appendInlineMarkdown(s, best[1], nextDepth);
            parent.appendChild(s);
          } else if (bestKind === 'strike') {
            const d = document.createElement('del');
            appendInlineMarkdown(d, best[1], nextDepth);
            parent.appendChild(d);
          } else {
            const em = document.createElement('em');
            appendInlineMarkdown(em, best[1], nextDepth);
            parent.appendChild(em);
          }

          rest = rest.slice(best.index + best[0].length);
        }
      }

      function renderMarkdownSection(container, sectionText) {
        const lines = String(sectionText || '').replace(/\r\n/g, '\n').split('\n');
        let paraLines = [];
        let listEl = null;
        let listOrdered = false;
        let subListEl = null;

        const flushPara = () => {
          if (paraLines.length === 0) return;
          const p = document.createElement('p');
          for (let idx = 0; idx < paraLines.length; idx++) {
            if (idx > 0) p.appendChild(document.createElement('br'));
            appendInlineMarkdown(p, paraLines[idx], 0);
          }
          container.appendChild(p);
          paraLines = [];
        };

        const flushList = () => {
          listEl = null;
          subListEl = null;
        };

        for (const rawLine of lines) {
          const trimmed = rawLine.trim();
          if (trimmed.length === 0) {
            flushPara();
            flushList();
            continue;
          }

          if (/^(---|\*\*\*|___)\s*$/.test(trimmed)) {
            flushPara();
            flushList();
            container.appendChild(document.createElement('hr'));
            continue;
          }

          const headingMatch = /^(#{1,4})\s+(.+)$/.exec(trimmed);
          if (headingMatch) {
            flushPara();
            flushList();
            const level = Math.min(4, headingMatch[1].length);
            const h = document.createElement('h' + level);
            h.className = 'serif-heading';
            appendInlineMarkdown(h, headingMatch[2], 0);
            container.appendChild(h);
            continue;
          }

          const quoteMatch = /^>\s?(.*)$/.exec(trimmed);
          if (quoteMatch) {
            flushPara();
            flushList();
            const bq = document.createElement('blockquote');
            appendInlineMarkdown(bq, quoteMatch[1], 0);
            container.appendChild(bq);
            continue;
          }

          const indent = rawLine.match(/^\s*/)[0].length;
          const ulMatch = /^[-*+]\s+(.+)$/.exec(trimmed);
          const olMatch = !ulMatch ? /^(\d+)\.\s+(.+)$/.exec(trimmed) : null;
          if (ulMatch || olMatch) {
            flushPara();
            const isOrd = Boolean(olMatch);
            const itemText = ulMatch ? ulMatch[1] : olMatch[2];
            if (indent >= 2 && listEl && listEl.lastElementChild) {
              if (!subListEl || (subListEl.tagName === 'OL') !== isOrd) {
                subListEl = document.createElement(isOrd ? 'ol' : 'ul');
                listEl.lastElementChild.appendChild(subListEl);
              }
              const subLi = document.createElement('li');
              appendInlineMarkdown(subLi, itemText, 0);
              subListEl.appendChild(subLi);
            } else {
              subListEl = null;
              if (!listEl || listOrdered !== isOrd) {
                listEl = document.createElement(isOrd ? 'ol' : 'ul');
                listOrdered = isOrd;
                container.appendChild(listEl);
              }
              const li = document.createElement('li');
              appendInlineMarkdown(li, itemText, 0);
              listEl.appendChild(li);
            }
            continue;
          }

          flushList();
          paraLines.push(rawLine);
        }

        flushPara();
      }

      function renderSafeTextBlocks(container, rawText) {
        container.replaceChildren();
        const text = String(rawText || '');
        const parts = text.split(/```([\s\S]*?)```/g);
        for (let i = 0; i < parts.length; i++) {
          if (i % 2 === 1) {
            const pre = document.createElement('pre');
            const code = document.createElement('code');
            code.textContent = parts[i].replace(/^[a-zA-Z0-9_-]+\n/, '');
            pre.appendChild(code);
            container.appendChild(pre);
          } else if (parts[i].trim().length > 0) {
            renderMarkdownSection(container, parts[i]);
          }
        }
      }

      function appendMessageCard(role, metaLabel, initialText) {
        const card = document.createElement('article');
        card.className = 'msg-card ' + (role === 'user' ? 'user' : 'assistant');
        const meta = document.createElement('div');
        meta.className = 'msg-meta';
        const roleSpan = document.createElement('span');
        roleSpan.textContent = metaLabel || (role === 'user' ? 'You (44.64.0.24)' : 'Kittex');
        meta.appendChild(roleSpan);
        const body = document.createElement('div');
        body.className = 'msg-body';
        renderSafeTextBlocks(body, initialText || '');
        card.appendChild(meta);
        card.appendChild(body);
        viewport.appendChild(card);
        viewport.scrollTop = viewport.scrollHeight;
        return { card, body };
      }

      function appendActivityCard(titleText, detailText, existingDet) {
        const det = existingDet || document.createElement('details');
        if (!existingDet) {
          det.className = 'activity-card';
          const sum = document.createElement('summary');
          det.appendChild(sum);
          viewport.appendChild(det);
        }
        const sum = det.querySelector('summary');
        if (sum) sum.textContent = titleText;
        let pre = det.querySelector('pre');
        if (detailText) {
          if (!pre) {
            pre = document.createElement('pre');
            det.appendChild(pre);
          }
          pre.textContent = detailText;
        }
        viewport.scrollTop = viewport.scrollHeight;
        return det;
      }

      function formatByteSize(bytes) {
        const n = Number(bytes || 0);
        if (!Number.isFinite(n) || n <= 0) return '';
        if (n < 1024) return ' · ' + n + ' B';
        if (n < 1024 * 1024) return ' · ' + (n / 1024).toFixed(1) + ' KB';
        return ' · ' + (n / (1024 * 1024)).toFixed(2) + ' MB';
      }

      function appendArtifactDownloadRow(parentCard, art) {
        const row = document.createElement('div');
        row.className = 'artifact-row';
        const fname = art.fileName || art.title || 'artifact';
        const info = document.createElement('span');
        info.textContent = fname + ' (v' + (art.revisionNumber || 1) + ')' + formatByteSize(art.byteLength);
        const dlBtn = document.createElement('button');
        dlBtn.type = 'button';
        dlBtn.className = 'btn btn-primary';
        dlBtn.textContent = 'Download ' + fname;
        dlBtn.addEventListener('click', async () => {
          try {
            const res = await fetch('/api/v1/remote/artifacts/' + encodeURIComponent(art.artifactId) + '/download', {
              headers: authHeaders()
            });
            if (!res.ok) throw new Error('Download failed (' + res.status + ')');
            const blob = await res.blob();
            const url = URL.createObjectURL(blob);
            const a = document.createElement('a');
            a.href = url;
            a.download = fname;
            document.body.appendChild(a);
            a.click();
            a.remove();
            setTimeout(() => URL.revokeObjectURL(url), 2000);
          } catch (err) {
            statusLine.textContent = 'Artifact download error: ' + err.message;
          }
        });
        row.appendChild(info);
        row.appendChild(dlBtn);
        parentCard.appendChild(row);
      }

      function appendApprovalBanner(app) {
        const box = document.createElement('div');
        box.className = 'approval-box';
        const title = document.createElement('strong');
        title.textContent = 'Approval required · ' + (app.kind || 'action');
        const desc = document.createElement('div');
        desc.textContent = app.reason || app.command || app.grantRoot || 'Review pending tool execution.';
        box.appendChild(title);
        box.appendChild(desc);

        const statusNote = document.createElement('div');
        statusNote.className = 'status-line';
        if (app.requiresHostApproval) {
          statusNote.textContent = 'Host policy requires Allow in the Windows Kittex Remote Sessions window (you may still Deny from here).';
        }
        box.appendChild(statusNote);

        const row = document.createElement('div');
        row.className = 'btn-row';
        const decisions = app.requiresHostApproval
          ? [['Deny', 'deny', 'btn-danger']]
          : [['Allow once', 'allow_once', 'btn-primary'], ['Allow folder', 'allow_directory', ''], ['Allow for task', 'allow_task', ''], ['Deny', 'deny', 'btn-danger']];

        for (const [label, decision, cls] of decisions) {
          const b = document.createElement('button');
          b.type = 'button';
          b.className = 'btn ' + cls;
          b.textContent = label;
          b.addEventListener('click', async () => {
            try {
              row.querySelectorAll('button').forEach(x => x.disabled = true);
              await apiJson('/api/v1/remote/approvals/' + encodeURIComponent(app.approvalId || app.id) + '/resolve', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ decision, projectId: app.projectId || null })
              });
              statusNote.textContent = 'Resolved: ' + decision;
            } catch (err) {
              row.querySelectorAll('button').forEach(x => x.disabled = false);
              statusNote.textContent = err.message;
            }
          });
          row.appendChild(b);
        }
        box.appendChild(row);
        viewport.appendChild(box);
        viewport.scrollTop = viewport.scrollHeight;
      }

      function renderThreadList() {
        threadList.replaceChildren();
        for (const t of state.threads) {
          const item = document.createElement('button');
          item.type = 'button';
          item.className = 'thread-item' + (t.id === state.activeThreadId ? ' selected' : '');
          const top = document.createElement('div');
          top.className = 'thread-item-top';
          const title = document.createElement('span');
          title.className = 'thread-title';
          title.textContent = t.title || 'New conversation';
          const badge = document.createElement('span');
          badge.className = 'badge';
          badge.textContent = t.mode || 'chat';
          top.appendChild(title);
          top.appendChild(badge);
          const sub = document.createElement('div');
          sub.className = 'status-line';
          sub.textContent = (t.projectName ? t.projectName + ' · ' : '') + (t.liveStatus || 'idle');
          item.appendChild(top);
          item.appendChild(sub);
          item.addEventListener('click', () => selectThread(t.id));
          threadList.appendChild(item);
        }
      }

      async function selectThread(threadId) {
        state.activeThreadId = threadId;
        renderThreadList();
        const data = await apiJson('/api/v1/remote/threads/' + encodeURIComponent(threadId) + '/messages');
        heading.textContent = (data.thread && data.thread.title) || 'Remote Session';
        if (data.thread && data.thread.mode) setMode(data.thread.mode);
        projectSelect.value = (data.thread && data.thread.projectId) || '';
        if (data.thread && data.thread.connectionId) {
          const matchedConn = state.connections.find(c => c.id === data.thread.connectionId);
          if (matchedConn) {
            state.selectedConnectionId = matchedConn.id;
            state.selectedModel = data.thread.model || matchedConn.model || '';
            state.selectedThinkingEffort = matchedConn.thinkingEffort || 'default';
            renderComposerModelAndThinkingPills();
          }
        }
        state.activeTaskId = (data.task && data.task.id) || (data.thread && data.thread.latestTaskId) || null;

        viewport.replaceChildren();
        for (const turn of (data.turns || [])) {
          appendMessageCard(turn.role, turn.role === 'user' ? 'You (44.64.0.24)' : (turn.model || 'Kittex'), turn.text);
        }
        for (const act of (data.activities || [])) {
          if (act.kind === 'user_prompt' || act.kind === 'assistant_message') continue;
          appendActivityCard((act.title || act.kind) + ' · ' + (act.status || ''), act.summary || '');
        }
        for (const app of (data.pendingApprovals || [])) {
          appendApprovalBanner(app);
        }
        if ((data.artifacts || []).length > 0) {
          const artHolder = document.createElement('div');
          artHolder.style.maxWidth = '820px';
          artHolder.style.display = 'flex';
          artHolder.style.flexDirection = 'column';
          artHolder.style.gap = '6px';
          for (const art of data.artifacts) appendArtifactDownloadRow(artHolder, art);
          viewport.appendChild(artHolder);
        }
      }

      async function refreshMetadata() {
        if (!state.token) {
          authBanner.classList.remove('hidden');
          return;
        }
        try {
          const [st, conns, projs, threads] = await Promise.all([
            apiJson('/api/v1/remote/status'),
            apiJson('/api/v1/remote/connections'),
            apiJson('/api/v1/remote/projects'),
            apiJson('/api/v1/remote/threads')
          ]);
          authBanner.classList.add('hidden');
          const srv = st.server || {};
          serverPill.textContent = (srv.tlsProtocol || 'TLS 1.3') + ' · Port ' + (srv.port || 47831) + ' · ' + (srv.authorizedPeerIp || '44.64.0.24');
          capLine.textContent = 'Capability ceiling: ' + (srv.capabilityCeiling || 'workspace_work') + ' · Approval policy: ' + (srv.approvalPolicy || 'remote_or_host');

          state.connections = conns.connections || [];
          const existingSel = state.connections.find(c => c.id === state.selectedConnectionId);
          if (existingSel) {
            if (!state.selectedModel || existingSel.provider === 'local') {
              state.selectedModel = existingSel.model || 'Scripted';
            }
            if (!state.selectedThinkingEffort) {
              state.selectedThinkingEffort = existingSel.thinkingEffort || 'default';
            }
          } else {
            const preferred = state.connections.find(c => c.provider !== 'local' && c.isReady) || state.connections[0];
            if (preferred) {
              state.selectedConnectionId = preferred.id;
              state.selectedModel = preferred.model || (preferred.provider === 'local' ? 'Scripted' : '');
              state.selectedThinkingEffort = preferred.thinkingEffort || 'default';
            }
          }
          renderComposerModelAndThinkingPills();

          state.projects = projs.projects || [];
          projectSelect.replaceChildren();
          const noneOpt = document.createElement('option');
          noneOpt.value = '';
          noneOpt.textContent = '(No project)';
          projectSelect.appendChild(noneOpt);
          for (const p of state.projects) {
            const opt = document.createElement('option');
            opt.value = p.id;
            opt.textContent = p.name;
            projectSelect.appendChild(opt);
          }

          state.threads = threads.threads || [];
          renderThreadList();
          if (!state.activeThreadId && state.threads.length > 0) {
            await selectThread(state.threads[0].id);
          }
        } catch (err) {
          statusLine.textContent = 'Connection check failed: ' + err.message;
        }
      }

      el('connectTokenBtn').addEventListener('click', async () => {
        const val = tokenInput.value.trim();
        if (!val) return;
        state.token = val;
        sessionStorage.setItem(TOKEN_KEY, val);
        tokenInput.value = '';
        await refreshMetadata();
      });

      el('signOutTokenBtn').addEventListener('click', () => {
        authBanner.classList.toggle('hidden');
      });

      el('newSessionBtn').addEventListener('click', async () => {
        try {
          const res = await apiJson('/api/v1/remote/threads', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
              projectId: projectSelect.value || null,
              mode: state.mode
            })
          });
          await refreshMetadata();
          if (res.thread && res.thread.id) await selectThread(res.thread.id);
        } catch (err) {
          statusLine.textContent = err.message;
        }
      });

      el('clearHistoryBtn').addEventListener('click', async () => {
        try {
          await apiJson('/api/v1/remote/threads/clear', { method: 'POST' });
          state.activeThreadId = null;
          viewport.replaceChildren();
          await refreshMetadata();
        } catch (err) {
          statusLine.textContent = err.message;
        }
      });

      stopBtn.addEventListener('click', async () => {
        const targetId = state.activeTaskId || state.activeThreadId;
        if (targetId) {
          try {
            await apiJson('/api/v1/remote/tasks/' + encodeURIComponent(targetId) + '/cancel', { method: 'POST' });
          } catch (_) {}
        }
        if (state.streamingAbort) state.streamingAbort.abort();
      });

      async function sendPrompt() {
        const prompt = promptInput.value.trim();
        if (!prompt) return;

        if (!state.activeThreadId) {
          const created = await apiJson('/api/v1/remote/threads', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ projectId: projectSelect.value || null, mode: state.mode })
          });
          state.activeThreadId = created.thread.id;
        }

        const activeConn = getActiveConnection();
        const chosenConnId = activeConn.id || 'local-demo';
        const chosenModel = state.selectedModel || activeConn.model || null;
        const chosenThinking = state.selectedThinkingEffort || 'default';

        promptInput.value = '';
        appendMessageCard('user', 'You (44.64.0.24)', prompt);
        let assistantEntry = state.mode === 'chat'
          ? appendMessageCard('assistant', chosenModel || 'Kittex', '')
          : null;
        const ensureAssistantCardAtBottom = () => {
          if (!assistantEntry) {
            assistantEntry = appendMessageCard('assistant', state.mode === 'work' ? 'Kittex Work Agent' : (chosenModel || 'Kittex'), '');
          } else if (viewport.lastElementChild !== assistantEntry.card) {
            viewport.appendChild(assistantEntry.card);
          }
          return assistantEntry;
        };
        const activityCardMap = new Map();
        const commandDeltaMap = new Map();
        const renderedArtifactIds = new Set();
        let accumulated = '';

        const abortCtrl = new AbortController();
        state.streamingAbort = abortCtrl;
        sendBtn.disabled = true;
        stopBtn.disabled = false;
        statusLine.textContent = 'Streaming over TLS…';

        const endpoint = '/api/v1/remote/threads/' + encodeURIComponent(state.activeThreadId) + '/' + state.mode;
        const payload = state.mode === 'work'
          ? {
              prompt,
              projectId: projectSelect.value || null,
              connectionId: chosenConnId,
              model: chosenModel,
              thinkingEffort: chosenThinking,
              policy: policySelect.value,
              waitForLiveApproval: true
            }
          : {
              prompt,
              connectionId: chosenConnId,
              model: chosenModel,
              thinkingEffort: chosenThinking,
              projectId: projectSelect.value || null
            };

        try {
          const res = await fetch(endpoint, {
            method: 'POST',
            headers: authHeaders({ 'Content-Type': 'application/json' }),
            body: JSON.stringify(payload),
            signal: abortCtrl.signal
          });

          if (!res.ok) {
            const errJson = await res.json().catch(() => ({}));
            throw new Error((errJson.error && errJson.error.message) || ('HTTP ' + res.status));
          }

          const reader = res.body.getReader();
          const decoder = new TextDecoder();
          let buffer = '';

          while (true) {
            const { value, done } = await reader.read();
            if (done) break;
            buffer += decoder.decode(value, { stream: true });
            let boundary;
            while ((boundary = buffer.indexOf('\n\n')) >= 0) {
              const rawFrame = buffer.slice(0, boundary);
              buffer = buffer.slice(boundary + 2);
              let evName = 'message';
              let dataLines = [];
              for (const line of rawFrame.split('\n')) {
                if (line.startsWith('event:')) evName = line.slice(6).trim();
                else if (line.startsWith('data:')) dataLines.push(line.slice(5).trim());
              }
              if (dataLines.length === 0) continue;
              let parsed = {};
              try { parsed = JSON.parse(dataLines.join('\n')); } catch (_) {}

              if (evName === 'text_delta' && parsed.delta) {
                accumulated += parsed.delta;
                renderSafeTextBlocks(ensureAssistantCardAtBottom().body, accumulated);
              } else if (evName === 'tool_call') {
                appendActivityCard('Tool call · ' + (parsed.name || ''), parsed.argumentsJson || '');
              } else if (evName === 'activity') {
                const actId = parsed.id || '';
                const existingAct = actId ? activityCardMap.get(actId) : null;
                const detailBody = parsed.bodyText || parsed.summary || '';
                const det = appendActivityCard((parsed.title || parsed.kind || 'Activity') + ' · ' + (parsed.status || ''), detailBody, existingAct);
                if (actId) activityCardMap.set(actId, det);
              } else if (evName === 'command_delta' && parsed.delta) {
                const cmdKey = (parsed.commandRunId || 'default') + ':' + (parsed.stream || 'stdout');
                const prev = commandDeltaMap.get(cmdKey) || { text: '', det: null };
                prev.text += parsed.delta;
                prev.det = appendActivityCard('Command ' + (parsed.stream || 'output'), prev.text, prev.det);
                commandDeltaMap.set(cmdKey, prev);
              } else if (evName === 'approval_required') {
                state.activeTaskId = parsed.taskId || state.activeTaskId;
                appendApprovalBanner(parsed);
              } else if (evName === 'artifact_created') {
                const aId = parsed.artifactId || parsed.id || '';
                if (!aId || !renderedArtifactIds.has(aId)) {
                  if (aId) renderedArtifactIds.add(aId);
                  appendArtifactDownloadRow(ensureAssistantCardAtBottom().card, parsed);
                }
              } else if (evName === 'completed') {
                state.activeTaskId = parsed.taskId || state.activeTaskId;
                if (!accumulated && parsed.assistantText) {
                  accumulated = parsed.assistantText;
                  renderSafeTextBlocks(ensureAssistantCardAtBottom().body, accumulated);
                }
                if (Array.isArray(parsed.artifacts)) {
                  for (const art of parsed.artifacts) {
                    const aId = art.artifactId || art.id || '';
                    if (!aId || !renderedArtifactIds.has(aId)) {
                      if (aId) renderedArtifactIds.add(aId);
                      appendArtifactDownloadRow(ensureAssistantCardAtBottom().card, art);
                    }
                  }
                }
                statusLine.textContent = 'Completed (' + (parsed.taskStatus || 'ok') + ').';
              } else if (evName === 'error') {
                statusLine.textContent = 'Error (' + (parsed.code || 'error') + '): ' + (parsed.message || '');
              }
            }
          }
        } catch (err) {
          if (err.name !== 'AbortError') {
            statusLine.textContent = 'Stream failed: ' + err.message;
          } else {
            statusLine.textContent = 'Stopped.';
          }
        } finally {
          state.streamingAbort = null;
          sendBtn.disabled = false;
          stopBtn.disabled = true;
          await refreshMetadata();
        }
      }

      sendBtn.addEventListener('click', sendPrompt);
      promptInput.addEventListener('keydown', e => {
        if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) {
          e.preventDefault();
          sendPrompt();
        }
      });

      if (state.token) {
        refreshMetadata();
      }
    })();
  </script>
</body>
</html>
""";
}
