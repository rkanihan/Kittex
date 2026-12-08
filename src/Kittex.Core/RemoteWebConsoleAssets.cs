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
    .msg-body pre {
      margin: 8px 0;
      padding: 10px 12px;
      border-radius: 8px;
      background: var(--sidebar);
      border: 1px solid var(--rule);
      overflow-x: auto;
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
      padding: 14px 22px;
      border-top: 1px solid var(--rule);
      background: var(--paper);
      display: flex;
      flex-direction: column;
      gap: 8px;
    }
    .composer-row {
      display: flex;
      gap: 10px;
      align-items: flex-end;
    }
    textarea#promptInput {
      flex: 1;
      min-height: 58px;
      max-height: 180px;
      resize: vertical;
      padding: 10px 12px;
      border-radius: 10px;
      border: 1px solid var(--rule);
      background: var(--card);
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
        <label class="rail-section-label" for="projectSelect">Shared Project</label>
        <select id="projectSelect"></select>
      </div>

      <div class="field-stack">
        <label class="rail-section-label" for="connectionSelect">Host Connection</label>
        <select id="connectionSelect"></select>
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
        <div class="composer-row">
          <textarea id="promptInput" placeholder="Send an isolated Chat or Work prompt from 44.64.0.24…"></textarea>
          <div class="btn-row">
            <button type="button" class="btn btn-primary" id="sendPromptBtn">Send</button>
            <button type="button" class="btn btn-danger" id="stopRunBtn" disabled>Stop</button>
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
        streamingAbort: null
      };

      const el = id => document.getElementById(id);
      const authBanner = el('authBanner');
      const tokenInput = el('bearerTokenInput');
      const authStatusText = el('authStatusText');
      const threadList = el('threadList');
      const projectSelect = el('projectSelect');
      const connectionSelect = el('connectionSelect');
      const policySelect = el('policySelect');
      const viewport = el('streamViewport');
      const promptInput = el('promptInput');
      const sendBtn = el('sendPromptBtn');
      const stopBtn = el('stopRunBtn');
      const statusLine = el('streamStatusLine');
      const heading = el('activeThreadHeading');
      const serverPill = el('serverSummaryPill');
      const capLine = el('capabilityStatusLine');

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
            const paragraphs = parts[i].split(/\n{2,}/);
            for (const pText of paragraphs) {
              const p = document.createElement('p');
              p.textContent = pText;
              container.appendChild(p);
            }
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

      function appendActivityCard(titleText, detailText) {
        const det = document.createElement('details');
        det.className = 'activity-card';
        const sum = document.createElement('summary');
        sum.textContent = titleText;
        det.appendChild(sum);
        if (detailText) {
          const pre = document.createElement('pre');
          pre.textContent = detailText;
          det.appendChild(pre);
        }
        viewport.appendChild(det);
        viewport.scrollTop = viewport.scrollHeight;
        return det;
      }

      function appendArtifactDownloadRow(parentCard, art) {
        const row = document.createElement('div');
        row.className = 'artifact-row';
        const info = document.createElement('span');
        info.textContent = (art.fileName || art.title || 'artifact') + ' (v' + (art.revisionNumber || 1) + ')';
        const dlBtn = document.createElement('button');
        dlBtn.type = 'button';
        dlBtn.className = 'btn';
        dlBtn.textContent = 'Download artifact';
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
            a.download = art.fileName || 'artifact.bin';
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
          : [['Allow once', 'allow_once', 'btn-primary'], ['Allow for task', 'allow_task', ''], ['Deny', 'deny', 'btn-danger']];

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
        if (data.thread && data.thread.projectId) projectSelect.value = data.thread.projectId;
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
          connectionSelect.replaceChildren();
          for (const c of state.connections) {
            const opt = document.createElement('option');
            opt.value = c.id;
            opt.textContent = c.displayName + ' (' + c.model + ')';
            connectionSelect.appendChild(opt);
          }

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
        if (state.mode === 'work' && !projectSelect.value) {
          statusLine.textContent = 'Select a shared project on the left rail before running a Work prompt.';
          return;
        }

        if (!state.activeThreadId) {
          const created = await apiJson('/api/v1/remote/threads', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ projectId: projectSelect.value || null, mode: state.mode })
          });
          state.activeThreadId = created.thread.id;
        }

        promptInput.value = '';
        appendMessageCard('user', 'You (44.64.0.24)', prompt);
        const assistantEntry = appendMessageCard('assistant', state.mode === 'work' ? 'Kittex Work Agent' : 'Kittex', '');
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
              projectId: projectSelect.value,
              connectionId: connectionSelect.value || 'local-demo',
              policy: policySelect.value,
              waitForLiveApproval: true
            }
          : {
              prompt,
              connectionId: connectionSelect.value || 'local-demo',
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
                renderSafeTextBlocks(assistantEntry.body, accumulated);
              } else if (evName === 'tool_call') {
                appendActivityCard('Tool call · ' + (parsed.name || ''), parsed.argumentsJson || '');
              } else if (evName === 'activity') {
                appendActivityCard((parsed.title || parsed.kind || 'Activity') + ' · ' + (parsed.status || ''), parsed.summary || '');
              } else if (evName === 'command_delta' && parsed.delta) {
                appendActivityCard('Command ' + (parsed.stream || 'output'), parsed.delta);
              } else if (evName === 'approval_required') {
                state.activeTaskId = parsed.taskId || state.activeTaskId;
                appendApprovalBanner(parsed);
              } else if (evName === 'artifact_created') {
                appendArtifactDownloadRow(assistantEntry.card, parsed);
              } else if (evName === 'completed') {
                state.activeTaskId = parsed.taskId || state.activeTaskId;
                if (!accumulated && parsed.assistantText) {
                  accumulated = parsed.assistantText;
                  renderSafeTextBlocks(assistantEntry.body, accumulated);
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
