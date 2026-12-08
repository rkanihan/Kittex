# Kittex Remote Control & Ubuntu VM (`44.64.0.24`) Setup Guide

Kittex Milestone 10 provides an always-on, user-mode TLS 1.3 Remote Control server inside `Kittex.exe` on Windows paired with a Windows installer (`KittexSetup.exe`), an embedded HTTPS Remote Web Console, a dedicated Windows host `Remote sessions…` viewer, and a zero-dependency Python 3 companion CLI/REPL (`kittex-remote`) for the authorized Ubuntu VM (`44.64.0.24`).

---

## 1. Security & Isolation Architecture

- **One-time installer UAC, zero runtime UAC:** `KittexSetup.exe` embeds `requireAdministrator` (`uiAccess="false"`) so Windows prompts for elevation **once** at install or uninstall time. Installed `Kittex.exe` embeds `asInvoker` (`uiAccess="false"`) and runs entirely in standard user mode on TCP port `47831`—launching and operating Kittex never triggers a runtime UAC prompt.
- **Two-layer exclusive peer lock (`44.64.0.24`):**
  1. **OS firewall layer:** With install-time Firewall Consent enabled, `KittexSetup.exe` registers the inbound Windows Defender Firewall rule `Kittex Remote Control (TCP-In)` scoped to `Program=C:\Program Files\Kittex\Kittex.exe`, `Protocol=TCP`, `LocalPort=47831`, and `RemoteAddress=44.64.0.24/32`.
  2. **Pre-TLS socket layer:** `KittexRemoteControlServer` starts automatically in Phase 2 startup hydration (always on; no enable/disable toggle and no editable IP list) and inspects `RemoteEndPoint` immediately upon TCP accept. Any connection not originating from `44.64.0.24` (or IPv4-mapped `::ffff:44.64.0.24`) is closed immediately **before** the TLS handshake—exposing zero TLS `ServerHello`, certificate, or HTTP bytes—and recorded as `peer_ip_rejected` in `remote_control_audit_log`.
- **ECDSA P-256 TLS 1.3 + pre-header SHA-256 certificate pinning + 256-bit bearer auth:**
  - Kittex auto-provisions a 3-year ECDSA P-256 X.509 server certificate (`CN=Kittex Remote Control, O=Kittex`, protected on disk via Win32 DPAPI at `<profileDir>\remote-control\remote-cert.pfx.dpapi`) and a 256-bit CSPRNG bearer token (`ktx_rc_...`, DPAPI-protected at `<profileDir>\remote-control\remote-secrets.dpapi`).
  - On Ubuntu, `PinnedHTTPSConnection` in `kittex_remote.py` computes `"sha256:" + sha256(der).hexdigest()` on the peer certificate inside `connect()` and verifies it with `hmac.compare_digest` **before** `http.client` transmits any HTTP request line or `Authorization: Bearer` header. On mismatch, `kittex-remote` closes the socket immediately and exits with code `3` (`CertificatePinMismatchError`).
  - On Windows, all `/api/v1/remote/*` endpoints verify `Authorization: Bearer ktx_rc_...` in constant time (`CryptographicOperations.FixedTimeEquals`) with per-peer failed-auth rate limiting (`HTTP 429` + `Retry-After`).
- **Strict session isolation (`<profileDir>\remote-control\`):**
  - Remote threads, turns, Work tasks, staged diffs, command runs, approvals, and artifacts are stored in an isolated store pair under `%LOCALAPPDATA%\Kittex\remote-control\` (`conversations.db`, `workspace.db`, and `remote_control.db`).
  - Zero remote sessions ever appear in `MainWindow`'s normal conversation list, search box, or `Tasks` popover. Instead, the Windows operator can observe live streams, stop runs, approve or deny pending actions, and export artifacts from **`Remote sessions…`** in the left sidebar while reusing authorized host provider connections (without exposing raw API keys) and shared workspace projects.

---

## 2. Build `KittexSetup.exe` from Source (Windows PowerShell 5.1+)

From the repository root (`e:\Projects\Kittex`), run the single installer packaging script:

```powershell
powershell -ExecutionPolicy Bypass -File .\eng\Build-KittexInstaller.ps1
```

This script uses the repository-local `.NET 10` SDK (`.dotnet`), preserves all git-tracked `packages.lock.json` files unchanged, publishes self-contained `win-x64` binaries for `Kittex.exe`, `Kittex.DocumentWorker.exe`, `Kittex.PluginHost.exe`, and `KittexUninstall.exe` alongside `docs/` and `tools/kittex-remote/`, embeds the compressed payload, and produces the single-file installer at:

```text
artifacts\installer\KittexSetup.exe
```

---

## 3. Install Kittex on Windows

### Interactive Wizard Installation

1. Launch `artifacts\installer\KittexSetup.exe` and approve the **one-time Windows UAC prompt**.
2. **Step 1 — Location & Shortcuts:** Choose the installation folder (default `C:\Program Files\Kittex`) and Start Menu / Desktop shortcut preferences.
3. **Step 2 — Firewall Consent:** Keep the firewall consent checkbox enabled to register the scoped inbound Windows Defender Firewall rule:
   - **Rule name:** `Kittex Remote Control (TCP-In)`
   - **Direction / Action:** Inbound · Allow
   - **Program:** `C:\Program Files\Kittex\Kittex.exe`
   - **Protocol & Local Port:** `TCP` · `47831`
   - **Remote IP Scope:** `44.64.0.24/32` (Ubuntu VM only)
4. **Step 3 — Install & Finish:** Click **Install**. When installation finishes, leave **Launch Kittex** checked—`KittexSetup.exe` launches `Kittex.exe` de-elevated under your standard desktop token (`asInvoker`). All subsequent launches from the Start Menu or Desktop run with **zero UAC prompts**.

### Silent / Scripted Installation & Uninstallation

From an elevated PowerShell or Command Prompt:

```powershell
# Silent install with 44.64.0.24 firewall rule enabled
.\artifacts\installer\KittexSetup.exe --silent --install-dir "C:\Program Files\Kittex" --firewall-consent true

# Uninstall via Windows Installed Apps or CLI (keeps %LOCALAPPDATA%\Kittex user data by default)
"C:\Program Files\Kittex\KittexUninstall.exe" --uninstall --silent --remove-user-data false

# Uninstall and permanently delete %LOCALAPPDATA%\Kittex local & remote profile data
"C:\Program Files\Kittex\KittexUninstall.exe" --uninstall --silent --remove-user-data true
```

---

## 4. Copy the Ubuntu Pairing Command on Windows

Once `Kittex.exe` is running, the Remote Control listener automatically binds TCP `47831`. You can retrieve your one-line pairing command from either the desktop UI or the CLI:

### Option A — Desktop UI (`Remote sessions…`)

1. In the bottom-left sidebar of `Kittex`, click **`Remote sessions…`**.
2. Select the **`Pairing & Access`** tab at the top.
3. Confirm the status banner shows `Listening on TCP 47831 · TLS 1.3 · Authorized peer: 44.64.0.24`.
4. Click **`Copy Ubuntu pairing command`**. Kittex copies a complete command pre-filled with your Windows LAN IP, TCP port `47831`, `sha256:...` certificate fingerprint, and `ktx_rc_...` bearer token.

### Option B — Command Line (`--cli remote`)

```powershell
# Print pairing bundle JSON (including ubuntuPairCommand)
"C:\Program Files\Kittex\Kittex.exe" --cli remote pair-info --host <windows-ip-reachable-from-ubuntu>

# Inspect listener / policy / token revision status
"C:\Program Files\Kittex\Kittex.exe" --cli remote status
```

---

## 5. Install & Pair on Ubuntu VM (`44.64.0.24`)

### 5.1 Install `kittex-remote`

Copy `tools/kittex-remote/kittex_remote.py` and `tools/kittex-remote/install-ubuntu.sh` (available in the repository under `tools/kittex-remote/` and in an installed Windows copy under `C:\Program Files\Kittex\tools\kittex-remote\`) to your Ubuntu VM (`44.64.0.24`), then run:

```bash
chmod +x ./install-ubuntu.sh
./install-ubuntu.sh
```

`install-ubuntu.sh` verifies `python3 >= 3.10` (requiring zero `pip` packages), installs `~/.local/bin/kittex-remote` (`0755`), and creates `~/.config/kittex-remote` (`0700`). If `~/.local/bin` is not yet on your `PATH`, add it to `~/.bashrc`:

```bash
export PATH="$HOME/.local/bin:$PATH"
```

### 5.2 Pair with Your Windows Host

Paste and run the pairing command copied in Step 4:

```bash
kittex-remote pair \
  --host <windows-host-ip> \
  --port 47831 \
  --fingerprint sha256:<64-hex-certificate-fingerprint> \
  --token ktx_rc_<your-bearer-token>
```

`kittex-remote pair` writes `~/.config/kittex-remote/config.json` with `0600` permissions and immediately verifies `/api/v1/remote/status` over TLS 1.3 using pre-header DER SHA-256 certificate pinning.

Check available provider connections, capability policy, and shared projects at any time:

```bash
kittex-remote status
```

---

## 6. Everyday Remote Workflows from `44.64.0.24`

### 6.1 Interactive Streaming REPL (`kittex-remote repl`)

```bash
# Start in Chat mode
kittex-remote repl

# Start directly in agentic Work mode against a shared project
kittex-remote repl --mode work --project <project-id> --connection <connection-id>
```

Supported slash commands inside `repl`:
- `/mode chat|work` — Switch between Chat and agentic Work modes
- `/project [project_id|none]` — List shared Windows projects or switch the active project
- `/model [connection_id] [model_id]` — List authorized host connections or switch connection/model
- `/policy [plan_first|ask_before_edits_and_commands|auto_within_project_scope]` — Change Work autonomy policy
- `/threads` / `/thread <id>` / `/new [title]` — List, switch, or create isolated remote threads
- `/history [thread_id]` — Print full conversation turns, Work activities, approvals, and artifacts
- `/status` — Show live TLS cipher, capability ceiling, and approval policy
- `/cancel [id]` — Cancel an active remote Chat or Work stream (pressing `Ctrl+C` during a stream also cancels it cleanly)
- `/quit` — Exit the REPL

### 6.2 Single-Shot Chat & Agentic Work Commands

```bash
# Stream a Chat prompt (creates a remote thread automatically if --thread is omitted)
kittex-remote chat "Summarize the architecture milestones" --connection local-demo

# Stream an agentic Work prompt with interactive [A]llow once / [T]ask / [D]eny prompts
kittex-remote work "Inspect README.md and propose a summary note" --project <project-id>

# Scripted / CI automation: auto-approve single-step prompts and save created artifacts
kittex-remote work "Generate a status report PDF" \
  --project <project-id> \
  --auto-approve-once \
  --download-artifacts ./downloads

# List, inspect, or clear remote session history
kittex-remote threads
kittex-remote history <thread-id>
kittex-remote threads --delete <thread-id>
kittex-remote threads --clear

# Resolve pending approvals or cancel runs explicitly
kittex-remote approve <approval-id> --decision allow_once
kittex-remote cancel <task-or-thread-id>
```

### 6.3 Embedded Kittex-Themed HTTPS Web Console

Kittex also serves a self-contained, CSP-hardened HTTPS Web Console (`Light`, `Warm`, and `Dark` palettes with zero external CDN dependencies) directly from `GET /` to `44.64.0.24`:

```bash
kittex-remote portal --print-only
```

1. Open `https://<windows-host-ip>:47831/` in a browser running on `44.64.0.24`.
2. Inspect the browser's certificate viewer and confirm the **SHA-256 Certificate Fingerprint** matches the pinned `sha256:...` value shown in `kittex-remote portal` / `Pairing & Access`.
3. Paste your `ktx_rc_...` bearer token into the sign-in bar (stored strictly in `sessionStorage`, never in URL query strings) to stream Chat & Work sessions, switch `Light · Warm · Dark` themes, review diffs, click inline `Allow once` / `Allow for task` / `Deny` approval buttons, and download generated artifacts.

---

## 7. Network Routing & NAT Notes (`44.64.0.24` Source IP)

Both the Windows Defender Firewall rule and `KittexRemoteControlServer`'s pre-TLS socket check verify that the incoming TCP connection's **remote peer IP address** as seen by Windows is literally `44.64.0.24` (or `::ffff:44.64.0.24`).

1. **Verify source IP on Ubuntu (`44.64.0.24`):**
   ```bash
   ip -4 addr show
   ip route get <windows-host-ip>
   ```
   Confirm `src 44.64.0.24` appears in the route output. If the Ubuntu VM has multiple interfaces, ensure the route to `<windows-host-ip>` does not masquerade (SNAT) `44.64.0.24` behind a hypervisor NAT gateway IP (such as `192.168.x.1` or `172.x.x.1`).
2. **Bridged / Routed VM Switch or Point-to-Point Tunnel:**
   - On Hyper-V, VMware, KVM, or Proxmox, use a **Bridged / External** or **Routed (no-SNAT)** virtual network, or bind `44.64.0.24/32` over a direct point-to-point WireGuard/tunnel interface between the Ubuntu VM and Windows so packets arrive on Windows with source IP `44.64.0.24`.
3. **Verify on Windows if connections drop:**
   - Open `Kittex -> Remote sessions… -> Pairing & Access` and check **Security Audit Log**. If NAT rewrote your Ubuntu VM's source address, you will see `peer_ip_rejected` recording the translated IP that Windows saw before dropping the socket.

---

## 8. Host Policy Controls, Credential Rotation & Troubleshooting

### Capability Ceiling & Approval Policy

In `Kittex -> Remote sessions… -> Pairing & Access` (or via `Kittex.exe --cli remote policy`), the Windows operator controls what `44.64.0.24` is permitted to invoke:

| Capability Ceiling | Wire Value | Permitted Remote Capabilities |
| --- | --- | --- |
| **Chat only** | `chat_only` | Streaming Chat and built-in document/artifact creation only (`POST /work`, MCP/plugins, and M8 browser/desktop/host tools are disabled; `/work` returns `403 capability_ceiling_exceeded`). |
| **Workspace Work** *(default)* | `workspace_work` | Streaming Chat + agentic Work scoped to shared project roots, `artifact_*` tools, and enabled project MCP/plugin connectors (all M8 browser, UIA, Computer Use, `host_file`, and `run_powershell` tools are blocked). |
| **Full Host Control** | `full_host_control` | Chat + Work + M8 browser, Windows UIA/Computer Use, `host_file`, and `run_powershell` tools—still unconditionally bounded by `HostSafetyBoundaryGuard` (blocking OS system hives, Credential Manager/DPAPI stores, `<profileDir>`, and `<profileDir>\remote-control\`). |

| Approval Policy | Wire Value | Behavior |
| --- | --- | --- |
| **Remote or Host can approve** *(default)* | `remote_or_host` | Pending Work approvals can be resolved either from `44.64.0.24` (`kittex-remote` / Web Console) or locally in Windows `Remote sessions…`. |
| **Require Host approval** | `require_host_approval` | Remote `allow_*` resolutions return `403 host_approval_required` (remote `deny` remains allowed to abort a step); approvals must be granted locally in the Windows `Remote sessions…` window. |

### Rotating Bearer Tokens & TLS Certificates

- **Rotate Bearer Token:** Click **`Rotate token`** in `Pairing & Access` (or run `"C:\Program Files\Kittex\Kittex.exe" --cli remote rotate-token`). Previous `ktx_rc_...` tokens are invalidated immediately (`401`); re-run `kittex-remote pair` on `44.64.0.24`.
- **Rotate TLS Certificate:** Click **`Rotate certificate`** in `Pairing & Access` (or run `"C:\Program Files\Kittex\Kittex.exe" --cli remote rotate-cert`). Kittex generates a fresh ECDSA P-256 certificate and switches live; `kittex-remote` will reject the unpinned cert with exit code `3` until you re-pair with the new `sha256:...` fingerprint.

### Troubleshooting Reference

- **Exit code `3` (`CertificatePinMismatchError`):** The server certificate's SHA-256 DER fingerprint differed from `~/.config/kittex-remote/config.json`. Zero HTTP or token bytes were sent. Confirm whether you rotated the certificate on Windows; if so, copy the updated pairing command from `Pairing & Access` and re-run `kittex-remote pair`.
- **Connection reset / EOF during TLS handshake:** Your TCP source IP as seen by Windows is not `44.64.0.24`, or TCP `47831` is blocked by an intermediate firewall. Check `ip route get <windows-ip>` on Ubuntu and the **Security Audit Log** in `Pairing & Access` on Windows.
- **`HTTP 401` / `HTTP 429 (rate_limited)`:** The bearer token was rotated or mistyped; after repeated invalid attempts, wait for the `Retry-After` cooldown and re-pair using `Copy Ubuntu pairing command`.
- **`HTTP 403 (project_not_shared)`:** Enable **Automatically share host projects with 44.64.0.24** or check the specific project box in `Pairing & Access`.
- **`Port 47831 in use (secondary instance)`:** Another `Kittex.exe` process on Windows is already listening on TCP `47831` and serving remote requests.
