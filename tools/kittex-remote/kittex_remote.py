#!/usr/bin/env python3
"""Kittex Remote Control companion CLI and interactive REPL for Ubuntu VM (44.64.0.24).

Zero external dependencies (Python 3.10+ standard library only).
Enforces strict pre-header X.509 DER SHA-256 certificate pinning inside
PinnedHTTPSConnection.connect() before any HTTP request line or Bearer token
is ever transmitted over the socket.
"""

from __future__ import annotations

import argparse
import datetime
import hashlib
import hmac
import http.client
import json
import os
import pathlib
import shutil
import socket
import ssl
import subprocess
import sys
import typing
import urllib.parse
import webbrowser

try:
    import readline  # type: ignore[import-not-found]
except ImportError:
    readline = None  # type: ignore[assignment]


DEFAULT_PORT = 47831
DEFAULT_AUTHORIZED_PEER = "44.64.0.24"
DEFAULT_CONNECTION_ID = "local-demo"
DEFAULT_WORK_POLICY = "ask_before_edits_and_commands"
EXIT_OK = 0
EXIT_ERROR = 1
EXIT_CONFIG_OR_USAGE = 2
EXIT_PIN_MISMATCH = 3


class KittexRemoteError(Exception):
    """Base exception for Kittex Remote CLI errors."""


class ConfigurationError(KittexRemoteError):
    """Raised when local pairing configuration or CLI input is invalid."""


class CertificatePinMismatchError(KittexRemoteError):
    """Raised during TLS handshake verification before any HTTP bytes are sent."""


class RemoteApiError(KittexRemoteError):
    """Raised when the Kittex Remote Control server returns an HTTP error envelope."""

    def __init__(
        self,
        status_code: int,
        error_code: str,
        message: str,
        payload: dict[str, typing.Any] | None = None,
        headers: dict[str, str] | None = None,
    ) -> None:
        super().__init__(f"HTTP {status_code} ({error_code}): {message}")
        self.status_code = status_code
        self.error_code = error_code
        self.api_message = message
        self.payload = payload or {}
        self.headers = headers or {}


def compute_der_fingerprint(der_bytes: bytes) -> str:
    return "sha256:" + hashlib.sha256(der_bytes).hexdigest().lower()


def normalize_fingerprint(raw: str) -> str:
    cleaned = (raw or "").strip()
    if cleaned.lower().startswith("sha256:"):
        hex_part = cleaned[7:].strip()
    else:
        hex_part = cleaned
    hex_part = hex_part.replace(":", "").lower()
    if len(hex_part) != 64 or any(ch not in "0123456789abcdef" for ch in hex_part):
        raise ConfigurationError(
            f"Invalid SHA-256 certificate fingerprint '{raw}'. "
            "Expected 'sha256:<64-hex-chars>'."
        )
    return "sha256:" + hex_part


def normalize_policy(raw: str | None) -> str:
    if not raw:
        return DEFAULT_WORK_POLICY
    token = raw.strip().lower()
    aliases = {
        "plan": "plan_first",
        "plan_first": "plan_first",
        "ask": "ask_before_edits_and_commands",
        "ask_before_edits_and_commands": "ask_before_edits_and_commands",
        "auto": "auto_within_project_scope",
        "auto_within_project_scope": "auto_within_project_scope",
    }
    return aliases.get(token, token)


def format_host_for_url(host: str) -> str:
    stripped = host.strip()
    if ":" in stripped and not stripped.startswith("["):
        return f"[{stripped}]"
    return stripped


def resolve_config_path(explicit_path: str | None = None) -> pathlib.Path:
    if explicit_path and explicit_path.strip():
        return pathlib.Path(explicit_path).expanduser().resolve()
    env_override = os.environ.get("KITTEX_REMOTE_CONFIG", "").strip()
    if env_override:
        return pathlib.Path(env_override).expanduser().resolve()
    return (pathlib.Path.home() / ".config" / "kittex-remote" / "config.json").resolve()


def save_config(
    config_path: pathlib.Path,
    host: str,
    port: int,
    fingerprint: str,
    token: str,
) -> None:
    normalized_fp = normalize_fingerprint(fingerprint)
    clean_host = host.strip()
    if not clean_host:
        raise ConfigurationError("Host address must not be empty.")
    if port < 1 or port > 65535:
        raise ConfigurationError(f"Invalid TCP port {port}; expected 1..65535.")
    clean_token = token.strip()
    if not clean_token:
        raise ConfigurationError("Bearer token must not be empty.")

    parent = config_path.parent
    parent.mkdir(parents=True, exist_ok=True)
    if os.name == "posix":
        try:
            os.chmod(parent, 0o700)
        except OSError:
            pass

    payload = {
        "host": clean_host,
        "port": int(port),
        "fingerprint": normalized_fp,
        "token": clean_token,
        "pairedAtUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    }
    encoded = (json.dumps(payload, indent=2) + "\n").encode("utf-8")

    tmp_path = parent / f".{config_path.name}.tmp.{os.getpid()}"
    try:
        if os.name == "posix":
            fd = os.open(str(tmp_path), os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
            try:
                os.write(fd, encoded)
            finally:
                os.close(fd)
            os.chmod(tmp_path, 0o600)
        else:
            tmp_path.write_bytes(encoded)
        os.replace(tmp_path, config_path)
        if os.name == "posix":
            os.chmod(config_path, 0o600)
    finally:
        if tmp_path.exists():
            try:
                tmp_path.unlink()
            except OSError:
                pass


def load_config(config_path: pathlib.Path) -> dict[str, typing.Any]:
    if not config_path.is_file():
        raise ConfigurationError(
            f"Pairing config not found at '{config_path}'. "
            "Run 'kittex-remote pair --host <ip> --port 47831 --fingerprint sha256:... --token ktx_rc_...' first."
        )
    try:
        raw = json.loads(config_path.read_text(encoding="utf-8"))
    except Exception as exc:
        raise ConfigurationError(f"Failed to parse config '{config_path}': {exc}") from exc

    if not isinstance(raw, dict):
        raise ConfigurationError(f"Config '{config_path}' must contain a JSON object.")

    host = str(raw.get("host", "")).strip()
    port = int(raw.get("port", DEFAULT_PORT))
    fingerprint = normalize_fingerprint(str(raw.get("fingerprint", "")))
    token = str(raw.get("token", "")).strip()
    if not host or not token:
        raise ConfigurationError(
            f"Config '{config_path}' is incomplete (missing 'host' or 'token'). Re-run 'kittex-remote pair'."
        )
    return {
        "host": host,
        "port": port,
        "fingerprint": fingerprint,
        "token": token,
    }


class PinnedHTTPSConnection(http.client.HTTPSConnection):
    """HTTPS connection enforcing DER SHA-256 certificate pinning in connect().

    Pin verification executes immediately after the TLS handshake inside connect(),
    strictly before HTTPConnection.send() writes any HTTP request line, headers,
    or Authorization: Bearer token bytes to the socket.
    """

    def __init__(
        self,
        host: str,
        port: int,
        expected_fingerprint: str,
        timeout: float = 30.0,
        source_address: tuple[str, int] | None = None,
    ) -> None:
        self._expected_fingerprint = normalize_fingerprint(expected_fingerprint)
        ssl_ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        ssl_ctx.check_hostname = False
        ssl_ctx.verify_mode = ssl.CERT_NONE
        ssl_ctx.minimum_version = ssl.TLSVersion.TLSv1_2
        super().__init__(
            host=host,
            port=port,
            timeout=timeout,
            source_address=source_address,
            context=ssl_ctx,
        )
        self._tls_context = ssl_ctx
        self.negotiated_tls_version: str | None = None
        self.negotiated_cipher: tuple[str, str, int] | None = None
        self.peer_fingerprint: str | None = None

    def connect(self) -> None:
        if getattr(self, "_tunnel_host", None):
            raise CertificatePinMismatchError(
                "HTTP CONNECT proxy tunneling is refused for certificate-pinned Kittex connections."
            )

        raw_sock = socket.create_connection(
            (self.host, self.port),
            self.timeout,
            self.source_address,
        )
        try:
            raw_sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            pass

        tls_sock: ssl.SSLSocket | None = None
        try:
            tls_sock = self._tls_context.wrap_socket(raw_sock, server_hostname=self.host)
            der = tls_sock.getpeercert(binary_form=True)
            if not der:
                raise CertificatePinMismatchError(
                    f"Peer {self.host}:{self.port} did not present an X.509 certificate during TLS handshake."
                )
            actual_fp = compute_der_fingerprint(der)
            if not hmac.compare_digest(
                actual_fp.encode("ascii"),
                self._expected_fingerprint.encode("ascii"),
            ):
                raise CertificatePinMismatchError(
                    f"Certificate pin mismatch for {self.host}:{self.port}: "
                    f"expected {self._expected_fingerprint}, got {actual_fp}. "
                    "Aborted before sending HTTP request or bearer token."
                )
            self.peer_fingerprint = actual_fp
            self.negotiated_tls_version = tls_sock.version()
            self.negotiated_cipher = tls_sock.cipher()
        except BaseException:
            if tls_sock is not None:
                try:
                    tls_sock.close()
                except Exception:
                    pass
            try:
                raw_sock.close()
            except Exception:
                pass
            self.sock = None
            raise

        self.sock = tls_sock


class KittexRemoteClient:
    """Client for Kittex Remote Control REST + SSE endpoints over pinned TLS."""

    def __init__(
        self,
        host: str,
        port: int,
        fingerprint: str,
        token: str,
        connect_timeout: float = 15.0,
        stream_timeout: float = 300.0,
    ) -> None:
        self.host = host.strip()
        self.port = int(port)
        self.fingerprint = normalize_fingerprint(fingerprint)
        self.token = token.strip()
        self.connect_timeout = connect_timeout
        self.stream_timeout = stream_timeout
        self.last_tls_version: str | None = None
        self.last_tls_cipher: str | None = None

    def _new_connection(self, timeout: float | None = None) -> PinnedHTTPSConnection:
        return PinnedHTTPSConnection(
            host=self.host,
            port=self.port,
            expected_fingerprint=self.fingerprint,
            timeout=timeout if timeout is not None else self.connect_timeout,
        )

    def _record_tls_info(self, conn: PinnedHTTPSConnection) -> None:
        if conn.negotiated_tls_version:
            self.last_tls_version = conn.negotiated_tls_version
        if conn.negotiated_cipher:
            self.last_tls_cipher = conn.negotiated_cipher[0]

    def _auth_headers(self, extra: dict[str, str] | None = None) -> dict[str, str]:
        headers = {
            "Authorization": f"Bearer {self.token}",
            "Accept": "application/json",
            "Connection": "close",
            "User-Agent": "kittex-remote/1.0",
        }
        if extra:
            headers.update(extra)
        return headers

    @staticmethod
    def _raise_api_error(resp: http.client.HTTPResponse, raw_body: bytes) -> typing.NoReturn:
        hdrs = {k.lower(): v for k, v in resp.getheaders()}
        text = raw_body.decode("utf-8", errors="replace").strip()
        payload: dict[str, typing.Any] | None = None
        code = f"http_{resp.status}"
        msg = text or resp.reason or f"HTTP {resp.status}"
        if text:
            try:
                parsed = json.loads(text)
                if isinstance(parsed, dict):
                    payload = parsed
                    err_obj = parsed.get("error")
                    if isinstance(err_obj, dict):
                        code = str(err_obj.get("code") or parsed.get("errorCode") or code)
                        msg = str(err_obj.get("message") or msg)
                    elif parsed.get("errorCode"):
                        code = str(parsed["errorCode"])
                        msg = str(parsed.get("message") or msg)
            except ValueError:
                pass
        if resp.status == 429 and "retry-after" in hdrs:
            msg = f"{msg} (Retry-After: {hdrs['retry-after']}s)"
        raise RemoteApiError(resp.status, code, msg, payload=payload, headers=hdrs)

    def request_json(
        self,
        method: str,
        path: str,
        body: dict[str, typing.Any] | None = None,
    ) -> dict[str, typing.Any]:
        encoded_body: bytes | None = None
        extra_headers: dict[str, str] = {}
        if body is not None:
            encoded_body = json.dumps(body).encode("utf-8")
            extra_headers["Content-Type"] = "application/json; charset=utf-8"
            extra_headers["Content-Length"] = str(len(encoded_body))
        elif method.upper() in ("POST", "PUT", "PATCH"):
            encoded_body = b"{}"
            extra_headers["Content-Type"] = "application/json; charset=utf-8"
            extra_headers["Content-Length"] = "2"

        conn = self._new_connection()
        try:
            conn.request(method.upper(), path, body=encoded_body, headers=self._auth_headers(extra_headers))
            self._record_tls_info(conn)
            resp = conn.getresponse()
            raw = resp.read()
            if resp.status >= 400:
                self._raise_api_error(resp, raw)
            if not raw:
                return {"ok": True}
            parsed = json.loads(raw.decode("utf-8"))
            if not isinstance(parsed, dict):
                return {"ok": True, "data": parsed}
            return parsed
        finally:
            conn.close()

    def download_artifact(self, artifact_id: str) -> tuple[bytes, dict[str, str]]:
        safe_id = urllib.parse.quote(artifact_id, safe="")
        conn = self._new_connection(timeout=self.stream_timeout)
        try:
            conn.request(
                "GET",
                f"/api/v1/remote/artifacts/{safe_id}/download",
                headers=self._auth_headers({"Accept": "*/*"}),
            )
            self._record_tls_info(conn)
            resp = conn.getresponse()
            raw = resp.read()
            if resp.status >= 400:
                self._raise_api_error(resp, raw)
            headers = {k.lower(): v for k, v in resp.getheaders()}
            return raw, headers
        finally:
            conn.close()

    def stream_sse(
        self,
        path: str,
        body: dict[str, typing.Any],
    ) -> typing.Iterator[tuple[str, dict[str, typing.Any]]]:
        encoded_body = json.dumps(body).encode("utf-8")
        headers = self._auth_headers(
            {
                "Content-Type": "application/json; charset=utf-8",
                "Content-Length": str(len(encoded_body)),
                "Accept": "text/event-stream, application/json",
            }
        )
        conn = self._new_connection(timeout=self.connect_timeout)
        try:
            conn.request("POST", path, body=encoded_body, headers=headers)
            self._record_tls_info(conn)
            if conn.sock is not None:
                conn.sock.settimeout(self.stream_timeout)
            resp = conn.getresponse()
            if resp.status >= 400:
                raw_err = resp.read()
                self._raise_api_error(resp, raw_err)

            content_type = (resp.getheader("Content-Type") or "").lower()
            if "text/event-stream" not in content_type:
                raw_json = resp.read()
                parsed = json.loads(raw_json.decode("utf-8")) if raw_json else {"ok": True}
                yield ("completed", parsed if isinstance(parsed, dict) else {"data": parsed})
                return

            current_event: str | None = None
            data_lines: list[str] = []

            while True:
                raw_line = resp.readline()
                if not raw_line:
                    if data_lines:
                        yield self._parse_sse_frame(current_event, data_lines)
                    break

                line = raw_line.decode("utf-8", errors="replace").rstrip("\r\n")
                if line == "":
                    if data_lines:
                        ev_name, payload = self._parse_sse_frame(current_event, data_lines)
                        current_event = None
                        data_lines = []
                        yield (ev_name, payload)
                        if ev_name == "done":
                            break
                    else:
                        current_event = None
                    continue

                if line.startswith(":"):
                    continue
                if line.startswith("event:"):
                    current_event = line[6:].lstrip(" ")
                elif line.startswith("data:"):
                    val = line[5:]
                    if val.startswith(" "):
                        val = val[1:]
                    data_lines.append(val)
        finally:
            conn.close()

    @staticmethod
    def _parse_sse_frame(
        event_name: str | None,
        data_lines: list[str],
    ) -> tuple[str, dict[str, typing.Any]]:
        name = event_name or "message"
        joined = "\n".join(data_lines)
        try:
            parsed = json.loads(joined)
            if isinstance(parsed, dict):
                return (name, parsed)
            return (name, {"value": parsed})
        except ValueError:
            return (name, {"raw": joined})

    def get_status(self) -> dict[str, typing.Any]:
        return self.request_json("GET", "/api/v1/remote/status")

    def list_connections(self) -> list[dict[str, typing.Any]]:
        res = self.request_json("GET", "/api/v1/remote/connections")
        items = res.get("connections", [])
        return items if isinstance(items, list) else []

    def list_projects(self) -> list[dict[str, typing.Any]]:
        res = self.request_json("GET", "/api/v1/remote/projects")
        items = res.get("projects", [])
        return items if isinstance(items, list) else []

    def list_threads(self) -> list[dict[str, typing.Any]]:
        res = self.request_json("GET", "/api/v1/remote/threads")
        items = res.get("threads", [])
        return items if isinstance(items, list) else []

    def create_thread(
        self,
        title: str | None = None,
        project_id: str | None = None,
        mode: str = "chat",
    ) -> dict[str, typing.Any]:
        body: dict[str, typing.Any] = {"mode": mode}
        if title:
            body["title"] = title
        if project_id:
            body["projectId"] = project_id
        res = self.request_json("POST", "/api/v1/remote/threads", body)
        thread = res.get("thread")
        return thread if isinstance(thread, dict) else res

    def delete_thread(self, thread_id: str) -> dict[str, typing.Any]:
        safe_id = urllib.parse.quote(thread_id, safe="")
        return self.request_json("DELETE", f"/api/v1/remote/threads/{safe_id}")

    def clear_threads(self) -> dict[str, typing.Any]:
        return self.request_json("POST", "/api/v1/remote/threads/clear", {})

    def get_thread_messages(self, thread_id: str) -> dict[str, typing.Any]:
        safe_id = urllib.parse.quote(thread_id, safe="")
        return self.request_json("GET", f"/api/v1/remote/threads/{safe_id}/messages")

    def list_approvals(self) -> list[dict[str, typing.Any]]:
        res = self.request_json("GET", "/api/v1/remote/approvals")
        items = res.get("approvals", [])
        return items if isinstance(items, list) else []

    def resolve_approval(
        self,
        approval_id: str,
        decision: str,
        project_id: str | None = None,
    ) -> dict[str, typing.Any]:
        safe_id = urllib.parse.quote(approval_id, safe="")
        body: dict[str, typing.Any] = {"decision": decision}
        if project_id:
            body["projectId"] = project_id
        return self.request_json("POST", f"/api/v1/remote/approvals/{safe_id}/resolve", body)

    def cancel_run(self, task_or_thread_id: str) -> dict[str, typing.Any]:
        safe_id = urllib.parse.quote(task_or_thread_id, safe="")
        return self.request_json("POST", f"/api/v1/remote/tasks/{safe_id}/cancel", {})


def make_client_from_args(args: argparse.Namespace) -> tuple[KittexRemoteClient, pathlib.Path, dict[str, typing.Any]]:
    cfg_arg = getattr(args, "sub_config", None) or getattr(args, "root_config", None)
    cfg_path = resolve_config_path(cfg_arg)
    cfg = load_config(cfg_path)
    client = KittexRemoteClient(
        host=cfg["host"],
        port=cfg["port"],
        fingerprint=cfg["fingerprint"],
        token=cfg["token"],
    )
    return client, cfg_path, cfg


def prompt_interactive_approval(payload: dict[str, typing.Any]) -> str:
    kind = str(payload.get("kind") or "tool")
    command = payload.get("command")
    cwd = payload.get("workingDirectory") or payload.get("grantRoot")
    reason = payload.get("reason")
    approval_id = payload.get("approvalId") or payload.get("id") or ""
    is_destructive = "destructive" in kind.lower()

    sys.stderr.write("\n--- Approval Required ---\n")
    sys.stderr.write(f"  ID:     {approval_id}\n")
    sys.stderr.write(f"  Kind:   {kind}\n")
    if command:
        sys.stderr.write(f"  Action: {command}\n")
    if cwd:
        sys.stderr.write(f"  Scope:  {cwd}\n")
    if reason:
        sys.stderr.write(f"  Reason: {reason}\n")

    prompt_label = (
        "Decision — [C]onfirm destructive / [D]eny: "
        if is_destructive
        else "Decision — [A]llow once / [T]ask / [D]eny: "
    )
    while True:
        sys.stderr.write(prompt_label)
        sys.stderr.flush()
        try:
            choice = input().strip().lower()
        except EOFError:
            return "deny"
        if is_destructive and choice in ("c", "confirm", "confirm_destructive", "a", "allow", "allow_once", "y", "yes"):
            return "confirm_destructive"
        if choice in ("a", "allow", "allow_once", "once", "y", "yes"):
            return "allow_once"
        if choice in ("t", "task", "allow_task"):
            return "allow_task"
        if choice in ("p", "project", "allow_project"):
            return "allow_project"
        if choice in ("c", "confirm", "confirm_destructive"):
            return "confirm_destructive"
        if choice in ("d", "deny", "n", "no"):
            return "deny"
        sys.stderr.write("Please enter A (allow once), T (allow for task), or D (deny).\n")


def maybe_save_downloaded_artifacts(
    client: KittexRemoteClient,
    artifacts: list[dict[str, typing.Any]],
    output_dir: str | None,
    quiet: bool = False,
) -> list[str]:
    if not output_dir or not artifacts:
        return []
    dest_root = pathlib.Path(output_dir).expanduser().resolve()
    dest_root.mkdir(parents=True, exist_ok=True)
    saved_paths: list[str] = []
    for art in artifacts:
        art_id = str(art.get("artifactId") or art.get("id") or "").strip()
        if not art_id:
            continue
        raw_name = str(art.get("fileName") or f"{art_id}.bin")
        safe_name = pathlib.Path(raw_name).name or f"{art_id}.bin"
        content, headers = client.download_artifact(art_id)
        expected_sha = headers.get("x-kittex-sha256", "").strip().lower()
        if expected_sha:
            actual_sha = hashlib.sha256(content).hexdigest().lower()
            if actual_sha != expected_sha:
                raise KittexRemoteError(
                    f"Downloaded artifact '{art_id}' SHA-256 mismatch (expected {expected_sha}, got {actual_sha})."
                )
        out_file = dest_root / safe_name
        out_file.write_bytes(content)
        saved_paths.append(str(out_file))
        if not quiet:
            sys.stderr.write(f"[artifact saved] {out_file} ({len(content)} bytes)\n")
    return saved_paths


def execute_chat_stream(
    client: KittexRemoteClient,
    thread_id: str,
    prompt: str,
    connection_id: str,
    model: str | None = None,
    thinking_effort: str | None = None,
    project_id: str | None = None,
    target_artifact_id: str | None = None,
    json_output: bool = False,
    download_dir: str | None = None,
) -> tuple[int, dict[str, typing.Any]]:
    safe_tid = urllib.parse.quote(thread_id, safe="")
    req_body: dict[str, typing.Any] = {
        "prompt": prompt,
        "connectionId": connection_id or DEFAULT_CONNECTION_ID,
        "model": model,
        "thinkingEffort": thinking_effort,
        "projectId": project_id,
        "targetArtifactId": target_artifact_id,
    }

    events: list[dict[str, typing.Any]] = []
    completed_payload: dict[str, typing.Any] | None = None
    error_payload: dict[str, typing.Any] | None = None
    printed_delta = False
    created_artifacts: list[dict[str, typing.Any]] = []

    for ev_name, data in client.stream_sse(f"/api/v1/remote/threads/{safe_tid}/chat", req_body):
        events.append({"event": ev_name, "data": data})
        if ev_name == "text_delta":
            delta = str(data.get("delta") or "")
            if delta and not json_output:
                sys.stdout.write(delta)
                sys.stdout.flush()
                printed_delta = True
        elif ev_name == "tool_call":
            if not json_output:
                tool_name = data.get("name") or "tool"
                sys.stderr.write(f"\n[tool] {tool_name}\n")
                sys.stderr.flush()
        elif ev_name == "artifact_created":
            created_artifacts.append(data)
            if not json_output:
                title = data.get("title") or data.get("fileName") or data.get("artifactId")
                art_id = data.get("artifactId") or ""
                sys.stderr.write(f"\n[artifact] {title} (id={art_id})\n")
                sys.stderr.flush()
        elif ev_name == "completed":
            completed_payload = data
            if not json_output:
                full_text = str(data.get("assistantText") or "")
                if not printed_delta and full_text:
                    sys.stdout.write(full_text)
                    printed_delta = True
                if printed_delta and not full_text.endswith("\n"):
                    sys.stdout.write("\n")
                elif printed_delta:
                    sys.stdout.write("\n")
                sys.stdout.flush()
        elif ev_name == "error":
            error_payload = data
            if not json_output:
                code = data.get("code") or "stream_error"
                msg = data.get("message") or "Remote chat stream failed."
                sys.stderr.write(f"\nError ({code}): {msg}\n")
                sys.stderr.flush()

    all_artifacts = list(created_artifacts)
    if completed_payload and isinstance(completed_payload.get("artifacts"), list):
        seen_ids = {str(a.get("artifactId") or a.get("id") or "") for a in all_artifacts}
        for item in completed_payload["artifacts"]:
            if isinstance(item, dict):
                aid = str(item.get("artifactId") or item.get("id") or "")
                if aid and aid not in seen_ids:
                    all_artifacts.append(item)
                    seen_ids.add(aid)

    saved_files = maybe_save_downloaded_artifacts(
        client, all_artifacts, download_dir, quiet=json_output
    )

    result_envelope: dict[str, typing.Any] = {
        "ok": error_payload is None,
        "threadId": thread_id,
        "completed": completed_payload,
        "artifacts": all_artifacts,
    }
    if saved_files:
        result_envelope["downloadedArtifacts"] = saved_files
    if error_payload is not None:
        result_envelope["error"] = error_payload

    if json_output:
        print(json.dumps(result_envelope, indent=2))

    return (EXIT_OK if error_payload is None else EXIT_ERROR, result_envelope)


def execute_work_stream(
    client: KittexRemoteClient,
    thread_id: str,
    prompt: str,
    project_id: str | None,
    connection_id: str,
    model: str | None = None,
    thinking_effort: str | None = None,
    task_id: str | None = None,
    policy: str = DEFAULT_WORK_POLICY,
    approve_plan: bool = False,
    resume: bool = False,
    auto_approve_once: bool = False,
    non_interactive: bool = False,
    wait_host_approval: bool = False,
    json_output: bool = False,
    download_dir: str | None = None,
    active_run_tracker: dict[str, str | None] | None = None,
) -> tuple[int, dict[str, typing.Any]]:
    safe_tid = urllib.parse.quote(thread_id, safe="")
    can_prompt_tty = (not non_interactive) and (not json_output) and sys.stdin.isatty()
    wait_for_live = bool(auto_approve_once or can_prompt_tty or wait_host_approval)

    req_body: dict[str, typing.Any] = {
        "prompt": prompt,
        "projectId": project_id,
        "taskId": task_id,
        "connectionId": connection_id or DEFAULT_CONNECTION_ID,
        "model": model,
        "thinkingEffort": thinking_effort,
        "policy": normalize_policy(policy),
        "approvePlan": bool(approve_plan),
        "resume": bool(resume),
        "waitForLiveApproval": wait_for_live,
    }

    if active_run_tracker is not None:
        active_run_tracker["threadId"] = thread_id
        active_run_tracker["taskId"] = task_id

    events: list[dict[str, typing.Any]] = []
    completed_payload: dict[str, typing.Any] | None = None
    error_payload: dict[str, typing.Any] | None = None
    printed_delta = False
    auto_resolutions: list[dict[str, typing.Any]] = []

    for ev_name, data in client.stream_sse(f"/api/v1/remote/threads/{safe_tid}/work", req_body):
        events.append({"event": ev_name, "data": data})
        if active_run_tracker is not None and data.get("taskId"):
            active_run_tracker["taskId"] = str(data["taskId"])

        if ev_name == "task_started":
            if not json_output:
                proj_label = data.get("projectId") or project_id or "rootless"
                sys.stderr.write(f"[work started] thread={thread_id} project={proj_label}\n")
                sys.stderr.flush()
        elif ev_name == "thinking_delta":
            pass
        elif ev_name == "text_delta":
            delta = str(data.get("delta") or "")
            if delta and not json_output:
                sys.stdout.write(delta)
                sys.stdout.flush()
                printed_delta = True
        elif ev_name == "activity":
            if not json_output:
                kind = data.get("kind") or "step"
                status = data.get("status") or ""
                title = data.get("title") or data.get("summary") or ""
                target = data.get("targetPath") or ""
                added = int(data.get("linesAdded") or 0)
                removed = int(data.get("linesRemoved") or 0)
                diff_suffix = f" (+{added} -{removed})" if (added or removed) else ""
                target_suffix = f" [{target}]" if target else ""
                sys.stderr.write(f"[{kind}:{status}] {title}{target_suffix}{diff_suffix}\n")
                sys.stderr.flush()
        elif ev_name == "command_delta":
            if not json_output:
                chunk = str(data.get("delta") or "")
                if chunk:
                    sys.stderr.write(chunk)
                    sys.stderr.flush()
        elif ev_name == "approval_required":
            approval_id = str(data.get("approvalId") or data.get("id") or "").strip()
            approval_proj = str(data.get("projectId") or project_id or "").strip() or None
            requires_host = bool(data.get("requiresHostApproval"))
            kind_str = str(data.get("kind") or "")

            if requires_host:
                if not json_output:
                    sys.stderr.write(
                        f"\n[host approval required] approvalId={approval_id} ({kind_str}) — "
                        "approve locally in Kittex 'Remote sessions' on Windows (or press Ctrl+C to cancel).\n"
                    )
                    sys.stderr.flush()
            elif auto_approve_once and approval_id:
                decision = (
                    "confirm_destructive"
                    if "destructive" in kind_str.lower()
                    else "allow_once"
                )
                if not json_output:
                    sys.stderr.write(
                        f"\n[auto-approve] Resolving approval {approval_id} -> {decision}\n"
                    )
                    sys.stderr.flush()
                res = client.resolve_approval(approval_id, decision, project_id=approval_proj)
                auto_resolutions.append(res)
            elif can_prompt_tty and approval_id:
                decision = prompt_interactive_approval(data)
                res = client.resolve_approval(approval_id, decision, project_id=approval_proj)
                auto_resolutions.append(res)
            else:
                if not json_output:
                    sys.stderr.write(
                        f"\n[approval pending] approvalId={approval_id} ({kind_str}). "
                        f"Resolve via: kittex-remote approve {approval_id} --decision allow_once\n"
                    )
                    sys.stderr.flush()
        elif ev_name == "approval_resolved":
            if not json_output:
                aid = data.get("approvalId") or ""
                dec = data.get("decision") or ""
                by = data.get("resolvedBy") or "peer"
                sys.stderr.write(f"[approval resolved] {aid} -> {dec} (by {by})\n")
                sys.stderr.flush()
        elif ev_name == "completed":
            completed_payload = data
            if not json_output:
                full_text = str(data.get("assistantText") or "")
                if not printed_delta and full_text:
                    sys.stdout.write(full_text)
                    printed_delta = True
                if printed_delta:
                    sys.stdout.write("\n")
                task_status = data.get("taskStatus") or "completed"
                changes = data.get("changesSummary") or {}
                touched = changes.get("touchedFilesCount", 0) if isinstance(changes, dict) else 0
                added = changes.get("totalLinesAdded", 0) if isinstance(changes, dict) else 0
                removed = changes.get("totalLinesRemoved", 0) if isinstance(changes, dict) else 0
                sys.stderr.write(
                    f"[work {task_status}] taskId={data.get('taskId') or ''} "
                    f"files={touched} (+{added} -{removed})\n"
                )
                sys.stderr.flush()
                sys.stdout.flush()
        elif ev_name == "error":
            error_payload = data
            if not json_output:
                code = data.get("code") or "work_error"
                msg = data.get("message") or "Remote Work stream failed."
                sys.stderr.write(f"\nError ({code}): {msg}\n")
                sys.stderr.flush()

    artifacts: list[dict[str, typing.Any]] = []
    if completed_payload and isinstance(completed_payload.get("artifacts"), list):
        artifacts = [a for a in completed_payload["artifacts"] if isinstance(a, dict)]

    saved_files = maybe_save_downloaded_artifacts(
        client, artifacts, download_dir, quiet=json_output
    )

    task_status_val = (
        str(completed_payload.get("taskStatus") or "completed")
        if completed_payload
        else ("failed" if error_payload else "unknown")
    )
    ok = error_payload is None and task_status_val not in ("failed", "error")

    result_envelope: dict[str, typing.Any] = {
        "ok": ok,
        "threadId": thread_id,
        "projectId": project_id,
        "taskStatus": task_status_val,
        "completed": completed_payload,
        "resolvedApprovals": auto_resolutions,
    }
    if saved_files:
        result_envelope["downloadedArtifacts"] = saved_files
    if error_payload is not None:
        result_envelope["error"] = error_payload

    if json_output:
        print(json.dumps(result_envelope, indent=2))

    return (EXIT_OK if ok else EXIT_ERROR, result_envelope)


def cmd_pair(args: argparse.Namespace) -> int:
    cfg_arg = getattr(args, "sub_config", None) or getattr(args, "root_config", None)
    cfg_path = resolve_config_path(cfg_arg)
    normalized_fp = normalize_fingerprint(args.fingerprint)
    save_config(
        config_path=cfg_path,
        host=args.host,
        port=args.port,
        fingerprint=normalized_fp,
        token=args.token,
    )

    verified_server: dict[str, typing.Any] | None = None
    tls_version: str | None = None
    tls_cipher: str | None = None
    if args.verify:
        client = KittexRemoteClient(
            host=args.host,
            port=args.port,
            fingerprint=normalized_fp,
            token=args.token,
        )
        status_resp = client.get_status()
        verified_server = status_resp.get("server") if isinstance(status_resp, dict) else status_resp
        tls_version = client.last_tls_version
        tls_cipher = client.last_tls_cipher

    if args.json:
        print(
            json.dumps(
                {
                    "ok": True,
                    "configPath": str(cfg_path),
                    "host": args.host.strip(),
                    "port": int(args.port),
                    "fingerprint": normalized_fp,
                    "verified": bool(args.verify),
                    "tls": {"version": tls_version, "cipher": tls_cipher} if args.verify else None,
                    "server": verified_server,
                },
                indent=2,
            )
        )
    else:
        print(f"Saved Kittex Remote pairing config to {cfg_path}")
        print(f"  Endpoint:    https://{format_host_for_url(args.host)}:{args.port}")
        print(f"  Fingerprint: {normalized_fp}")
        if args.verify and isinstance(verified_server, dict):
            print(
                f"  Verified:    {verified_server.get('state', 'listening')} · "
                f"{tls_version or verified_server.get('tlsProtocol', 'TLS')} "
                f"({tls_cipher or 'pinned ECDSA'})"
            )
            print(
                f"  Policy:      ceiling={verified_server.get('capabilityCeiling')} · "
                f"approvals={verified_server.get('approvalPolicy')}"
            )
    return EXIT_OK


def cmd_status(args: argparse.Namespace) -> int:
    client, cfg_path, cfg = make_client_from_args(args)
    status_resp = client.get_status()
    connections = client.list_connections()
    projects = client.list_projects()
    server_info = status_resp.get("server", {}) if isinstance(status_resp, dict) else {}

    if args.json:
        print(
            json.dumps(
                {
                    "ok": True,
                    "configPath": str(cfg_path),
                    "endpoint": f"https://{format_host_for_url(cfg['host'])}:{cfg['port']}",
                    "tls": {
                        "version": client.last_tls_version or server_info.get("tlsProtocol"),
                        "cipher": client.last_tls_cipher,
                        "pinnedFingerprint": cfg["fingerprint"],
                    },
                    "server": server_info,
                    "connections": connections,
                    "projects": projects,
                },
                indent=2,
            )
        )
        return EXIT_OK

    print(f"Kittex Remote Control — https://{format_host_for_url(cfg['host'])}:{cfg['port']}")
    print(f"  State:              {server_info.get('state', 'unknown')}")
    print(
        f"  TLS Transport:      {client.last_tls_version or server_info.get('tlsProtocol', 'TLS')} "
        f"({client.last_tls_cipher or 'cipher negotiated'})"
    )
    print(f"  Pinned Fingerprint: {server_info.get('certificateFingerprint', cfg['fingerprint'])}")
    print(f"  Authorized Peer IP: {server_info.get('authorizedPeerIp', DEFAULT_AUTHORIZED_PEER)}")
    print(f"  Capability Ceiling: {server_info.get('capabilityCeiling', 'unknown')}")
    print(f"  Approval Policy:    {server_info.get('approvalPolicy', 'unknown')}")
    print(f"  Active SSE Streams: {server_info.get('activeSseConnections', 0)}")

    print(f"\nConnections ({len(connections)}):")
    for conn in connections:
        ready = "ready" if conn.get("isReady", True) else "not ready"
        print(
            f"  - {conn.get('id')}: {conn.get('displayName')} "
            f"[{conn.get('provider')} · {conn.get('model')} · {ready}]"
        )

    print(f"\nShared Projects ({len(projects)}):")
    if not projects:
        print("  (none shared)")
    for proj in projects:
        root_label = proj.get("rootName") or ("folder" if proj.get("hasRootPath") else "rootless")
        print(f"  - {proj.get('id')}: {proj.get('name')} ({root_label})")
    return EXIT_OK


def cmd_chat(args: argparse.Namespace) -> int:
    client, _, _ = make_client_from_args(args)
    prompt_text = " ".join(args.prompt).strip()
    if not prompt_text:
        raise ConfigurationError("Chat prompt must not be empty.")

    thread_id = args.thread
    if not thread_id:
        created = client.create_thread(
            title=args.title or prompt_text[:60],
            project_id=args.project,
            mode="chat",
        )
        thread_id = str(created.get("id") or "")
        if not thread_id:
            raise KittexRemoteError("Server did not return a valid thread ID.")

    exit_code, _ = execute_chat_stream(
        client=client,
        thread_id=thread_id,
        prompt=prompt_text,
        connection_id=args.connection or DEFAULT_CONNECTION_ID,
        model=args.model,
        thinking_effort=args.thinking,
        project_id=args.project,
        target_artifact_id=args.target_artifact,
        json_output=args.json,
        download_dir=args.download_artifacts,
    )
    return exit_code


def cmd_work(args: argparse.Namespace) -> int:
    client, _, _ = make_client_from_args(args)
    prompt_text = " ".join(args.prompt).strip()
    if not prompt_text:
        raise ConfigurationError("Work prompt must not be empty.")
    if not args.project:
        raise ConfigurationError("--project <id> is required for 'kittex-remote work'.")

    thread_id = args.thread
    if not thread_id:
        created = client.create_thread(
            title=args.title or prompt_text[:60],
            project_id=args.project,
            mode="work",
        )
        thread_id = str(created.get("id") or "")
        if not thread_id:
            raise KittexRemoteError("Server did not return a valid thread ID.")

    exit_code, _ = execute_work_stream(
        client=client,
        thread_id=thread_id,
        prompt=prompt_text,
        project_id=args.project,
        connection_id=args.connection or DEFAULT_CONNECTION_ID,
        model=args.model,
        thinking_effort=args.thinking,
        task_id=args.task,
        policy=args.policy,
        approve_plan=args.approve_plan,
        resume=args.resume,
        auto_approve_once=args.auto_approve_once,
        non_interactive=args.non_interactive,
        wait_host_approval=args.wait_host_approval,
        json_output=args.json,
        download_dir=args.download_artifacts,
    )
    return exit_code


def cmd_threads(args: argparse.Namespace) -> int:
    client, _, _ = make_client_from_args(args)
    if args.clear:
        res = client.clear_threads()
        if args.json:
            print(json.dumps(res, indent=2))
        else:
            print("Cleared all isolated remote session threads.")
        return EXIT_OK

    if args.delete:
        res = client.delete_thread(args.delete)
        if args.json:
            print(json.dumps(res, indent=2))
        else:
            print(f"Deleted remote thread '{args.delete}'.")
        return EXIT_OK

    threads = client.list_threads()
    if args.json:
        print(json.dumps({"ok": True, "threads": threads}, indent=2))
        return EXIT_OK

    if not threads:
        print("No remote threads.")
        return EXIT_OK

    print(f"Remote Threads ({len(threads)}):")
    for thr in threads:
        tid = thr.get("id", "")
        mode = thr.get("mode", "chat")
        status = thr.get("liveStatus", "idle")
        title = thr.get("title") or "(untitled)"
        proj = thr.get("projectName") or thr.get("projectId") or ""
        pending = int(thr.get("pendingApprovalCount") or 0)
        proj_tag = f" · project={proj}" if proj else ""
        pend_tag = f" · approvals={pending}" if pending else ""
        print(f"  - {tid} [{mode} · {status}{proj_tag}{pend_tag}] {title}")
    return EXIT_OK


def print_thread_history_human(detail: dict[str, typing.Any]) -> None:
    thr = detail.get("thread") or {}
    turns = detail.get("turns") or []
    task = detail.get("task")
    activities = detail.get("activities") or []
    pending = detail.get("pendingApprovals") or []
    artifacts = detail.get("artifacts") or []

    print(
        f"Thread {thr.get('id', '')} — {thr.get('title', '(untitled)')} "
        f"[{thr.get('mode', 'chat')} · {thr.get('liveStatus', 'idle')}]"
    )
    if thr.get("projectName") or thr.get("projectId"):
        print(f"Project: {thr.get('projectName') or thr.get('projectId')}")

    if turns:
        print(f"\nTurns ({len(turns)}):")
        for turn in turns:
            if not isinstance(turn, dict):
                continue
            role = str(turn.get("role") or "unknown").upper()
            model = turn.get("model") or turn.get("connectionId") or ""
            attr = f" ({model})" if model else ""
            text = str(turn.get("text") if turn.get("text") is not None else (turn.get("content") or ""))
            print(f"\n[{role}{attr}]")
            print(text)

    if isinstance(task, dict) and task.get("id"):
        print(f"\nWork Task: {task.get('id')} (status={task.get('status')})")

    if activities:
        print(f"\nActivities ({len(activities)}):")
        for act in activities:
            if not isinstance(act, dict):
                continue
            print(
                f"  - [{act.get('kind', 'step')}:{act.get('status', '')}] "
                f"{act.get('title') or act.get('summary') or ''}"
            )

    if pending:
        print(f"\nPending Approvals ({len(pending)}):")
        for app in pending:
            if not isinstance(app, dict):
                continue
            aid = app.get("id") or app.get("approvalId") or ""
            print(f"  - {aid}: {app.get('kind', '')} — {app.get('command') or app.get('reason') or ''}")

    if artifacts:
        print(f"\nArtifacts ({len(artifacts)}):")
        for art in artifacts:
            if not isinstance(art, dict):
                continue
            aid = art.get("artifactId") or art.get("id") or ""
            print(f"  - {aid}: {art.get('title') or art.get('fileName') or ''}")


def cmd_history(args: argparse.Namespace) -> int:
    client, _, _ = make_client_from_args(args)
    detail = client.get_thread_messages(args.thread_id)
    if args.json:
        print(json.dumps(detail, indent=2))
    else:
        print_thread_history_human(detail)
    return EXIT_OK


def cmd_approve(args: argparse.Namespace) -> int:
    client, _, _ = make_client_from_args(args)
    res = client.resolve_approval(args.approval_id, args.decision, project_id=args.project)
    if args.json:
        print(json.dumps(res, indent=2))
    else:
        print(
            f"Resolved approval '{args.approval_id}' with decision '{res.get('decision', args.decision)}'."
        )
    return EXIT_OK


def cmd_cancel(args: argparse.Namespace) -> int:
    client, _, _ = make_client_from_args(args)
    res = client.cancel_run(args.target_id)
    if args.json:
        print(json.dumps(res, indent=2))
    else:
        print(f"Cancelled remote run '{args.target_id}'.")
    return EXIT_OK


def cmd_portal(args: argparse.Namespace) -> int:
    _, _, cfg = make_client_from_args(args)
    url = f"https://{format_host_for_url(cfg['host'])}:{cfg['port']}/"
    fp = cfg["fingerprint"]

    if args.json:
        print(
            json.dumps(
                {
                    "ok": True,
                    "url": url,
                    "pinnedFingerprint": fp,
                    "openedBrowser": not args.print_only,
                },
                indent=2,
            )
        )
    else:
        print(f"Kittex HTTPS Remote Web Console: {url}")
        print(f"Expected TLS SHA-256 Certificate Fingerprint: {fp}")
        print(
            "Verify that the browser certificate SHA-256 fingerprint matches the pinned value above, "
            "then sign in with your paired ktx_rc_... bearer token."
        )

    if not args.print_only:
        opened = False
        if sys.platform.startswith("linux") and (
            os.environ.get("DISPLAY") or os.environ.get("WAYLAND_DISPLAY")
        ):
            xdg = shutil.which("xdg-open")
            if xdg:
                try:
                    subprocess.Popen(
                        [xdg, url],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                    )
                    opened = True
                except OSError:
                    opened = False
        if not opened:
            try:
                webbrowser.open(url)
            except Exception:
                pass
    return EXIT_OK


REPL_COMMANDS = [
    "/mode",
    "/project",
    "/model",
    "/policy",
    "/threads",
    "/thread",
    "/new",
    "/history",
    "/status",
    "/cancel",
    "/help",
    "/quit",
    "/exit",
]


def print_repl_help() -> None:
    print(
        "REPL Commands:\n"
        "  /mode [chat|work]            Show or switch session mode\n"
        "  /project [project_id|none]   List shared projects or select active project\n"
        "  /model [conn_id] [model_id]  List connections or switch connection/model\n"
        "  /policy [plan|ask|auto]      Show or switch Work autonomy policy\n"
        "  /threads                     List isolated remote threads\n"
        "  /thread <thread_id>          Switch to an existing remote thread\n"
        "  /new [title]                 Start a fresh remote thread\n"
        "  /history [thread_id]         Show full turn & Work activity history\n"
        "  /status                      Show live TLS server & policy status\n"
        "  /cancel [id]                 Cancel active run or specified task/thread\n"
        "  /quit                        Exit REPL"
    )


def cmd_repl(args: argparse.Namespace) -> int:
    client, _, cfg = make_client_from_args(args)
    status_resp = client.get_status()
    server_info = status_resp.get("server", {}) if isinstance(status_resp, dict) else {}

    active_mode = (args.mode or "chat").strip().lower()
    if active_mode not in ("chat", "work"):
        raise ConfigurationError(f"Unsupported mode '{active_mode}'; expected 'chat' or 'work'.")
    active_project: str | None = args.project
    active_connection: str = args.connection or DEFAULT_CONNECTION_ID
    active_model: str | None = args.model
    active_policy: str = normalize_policy(args.policy)
    active_thread_id: str | None = args.thread

    if readline is not None:
        def _completer(text: str, state: int) -> str | None:
            if text.startswith("/"):
                matches = [c for c in REPL_COMMANDS if c.startswith(text)]
                return matches[state] if state < len(matches) else None
            return None

        try:
            readline.parse_and_bind("tab: complete")
            readline.set_completer(_completer)
        except Exception:
            pass

    print(
        f"Connected to Kittex Remote Control at https://{format_host_for_url(cfg['host'])}:{cfg['port']} "
        f"({client.last_tls_version or server_info.get('tlsProtocol', 'TLS')} · "
        f"ceiling={server_info.get('capabilityCeiling', 'workspace_work')})"
    )
    print("Type a message to stream, or '/help' for commands, '/quit' to exit.")

    while True:
        proj_tag = f":{active_project}" if active_project else ""
        model_tag = f"{active_connection}/{active_model}" if active_model else active_connection
        prompt_str = f"\nkittex[{active_mode}{proj_tag} · {model_tag}]> "
        try:
            line = input(prompt_str)
        except (EOFError, KeyboardInterrupt):
            print()
            break

        stripped = line.strip()
        if not stripped:
            continue

        if stripped.startswith("/"):
            parts = stripped.split()
            cmd = parts[0].lower()
            rest = parts[1:]

            try:
                if cmd in ("/quit", "/exit"):
                    break
                if cmd == "/help":
                    print_repl_help()
                elif cmd == "/mode":
                    if not rest:
                        print(f"Current mode: {active_mode}")
                    elif rest[0].lower() in ("chat", "work"):
                        active_mode = rest[0].lower()
                        print(f"Switched mode to '{active_mode}'.")
                    else:
                        print("Usage: /mode chat|work")
                elif cmd == "/project":
                    if not rest:
                        projects = client.list_projects()
                        print(f"Active project: {active_project or '(none)'}")
                        for p in projects:
                            print(f"  - {p.get('id')}: {p.get('name')}")
                    elif rest[0].lower() in ("none", "clear", "-"):
                        active_project = None
                        print("Cleared active project.")
                    else:
                        active_project = rest[0]
                        print(f"Active project set to '{active_project}'.")
                elif cmd == "/model":
                    if not rest:
                        conns = client.list_connections()
                        print(f"Active connection: {active_connection} (model={active_model or 'default'})")
                        for c in conns:
                            print(
                                f"  - {c.get('id')}: {c.get('displayName')} "
                                f"[{c.get('provider')} · {c.get('model')}]"
                            )
                    else:
                        active_connection = rest[0]
                        active_model = rest[1] if len(rest) > 1 else None
                        print(
                            f"Active connection='{active_connection}', model='{active_model or 'default'}'."
                        )
                elif cmd == "/policy":
                    if not rest:
                        print(f"Active Work policy: {active_policy}")
                    else:
                        active_policy = normalize_policy(rest[0])
                        print(f"Active Work policy set to '{active_policy}'.")
                elif cmd == "/threads":
                    threads = client.list_threads()
                    if not threads:
                        print("No remote threads.")
                    for t in threads:
                        marker = "*" if t.get("id") == active_thread_id else "-"
                        print(
                            f"  {marker} {t.get('id')} [{t.get('mode')} · {t.get('liveStatus')}] "
                            f"{t.get('title') or '(untitled)'}"
                        )
                elif cmd in ("/thread", "/use"):
                    if not rest:
                        print(f"Active thread: {active_thread_id or '(none)'}")
                    else:
                        active_thread_id = rest[0]
                        print(f"Switched to thread '{active_thread_id}'.")
                elif cmd == "/new":
                    title = " ".join(rest).strip() or None
                    created = client.create_thread(
                        title=title,
                        project_id=active_project,
                        mode=active_mode,
                    )
                    active_thread_id = str(created.get("id") or "")
                    print(f"Started new {active_mode} thread '{active_thread_id}'.")
                elif cmd == "/history":
                    tid = rest[0] if rest else active_thread_id
                    if not tid:
                        print("No active thread. Pass /history <thread_id> or send a message first.")
                    else:
                        detail = client.get_thread_messages(tid)
                        print_thread_history_human(detail)
                elif cmd == "/status":
                    st_ns = argparse.Namespace(
                        root_config=getattr(args, "root_config", None),
                        sub_config=getattr(args, "sub_config", None),
                        json=False,
                    )
                    cmd_status(st_ns)
                elif cmd == "/cancel":
                    target = rest[0] if rest else active_thread_id
                    if not target:
                        print("Nothing to cancel (specify /cancel <task_or_thread_id>).")
                    else:
                        client.cancel_run(target)
                        print(f"Cancelled '{target}'.")
                else:
                    print(f"Unknown command '{cmd}'. Type '/help' for available commands.")
            except KittexRemoteError as err:
                sys.stderr.write(f"Error: {err}\n")
            continue

        if active_mode == "work" and not active_project:
            print("Work mode requires a shared project. Select one via '/project <id>'.")
            continue

        try:
            if not active_thread_id:
                created = client.create_thread(
                    title=stripped[:60],
                    project_id=active_project,
                    mode=active_mode,
                )
                active_thread_id = str(created.get("id") or "")

            tracker: dict[str, str | None] = {"threadId": active_thread_id, "taskId": None}
            try:
                if active_mode == "chat":
                    execute_chat_stream(
                        client=client,
                        thread_id=active_thread_id,
                        prompt=stripped,
                        connection_id=active_connection,
                        model=active_model,
                        project_id=active_project,
                        json_output=False,
                    )
                else:
                    execute_work_stream(
                        client=client,
                        thread_id=active_thread_id,
                        prompt=stripped,
                        project_id=active_project,
                        connection_id=active_connection,
                        model=active_model,
                        policy=active_policy,
                        json_output=False,
                        active_run_tracker=tracker,
                    )
            except KeyboardInterrupt:
                cancel_id = tracker.get("taskId") or active_thread_id
                sys.stderr.write("\n[interrupted] Cancelling remote run...\n")
                if cancel_id:
                    try:
                        client.cancel_run(cancel_id)
                    except Exception:
                        pass
        except CertificatePinMismatchError:
            raise
        except KittexRemoteError as err:
            sys.stderr.write(f"Error: {err}\n")

    return EXIT_OK


def build_parser() -> argparse.ArgumentParser:
    common = argparse.ArgumentParser(add_help=False)
    common.add_argument(
        "--config",
        dest="sub_config",
        default=None,
        help="Path to config.json (default: ~/.config/kittex-remote/config.json or $KITTEX_REMOTE_CONFIG).",
    )

    parser = argparse.ArgumentParser(
        prog="kittex-remote",
        description=(
            "Zero-dependency TLS 1.3 certificate-pinned remote client for Kittex on Windows "
            f"(authorized Ubuntu VM peer: {DEFAULT_AUTHORIZED_PEER})."
        ),
    )
    parser.add_argument(
        "--config",
        dest="root_config",
        default=None,
        help="Path to config.json (default: ~/.config/kittex-remote/config.json or $KITTEX_REMOTE_CONFIG).",
    )

    subparsers = parser.add_subparsers(dest="subcommand", required=True, metavar="<subcommand>")

    # 1. pair
    p_pair = subparsers.add_parser(
        "pair",
        parents=[common],
        help="Save pinned TLS fingerprint + bearer token and verify connection.",
    )
    p_pair.add_argument("--host", required=True, help="Windows host IP or hostname.")
    p_pair.add_argument("--port", type=int, default=DEFAULT_PORT, help=f"TCP port (default: {DEFAULT_PORT}).")
    p_pair.add_argument(
        "--fingerprint",
        required=True,
        help="Pinned server X.509 DER SHA-256 fingerprint ('sha256:<64-hex>').",
    )
    p_pair.add_argument("--token", required=True, help="256-bit Kittex Remote bearer token ('ktx_rc_...').")
    verify_grp = p_pair.add_mutually_exclusive_group()
    verify_grp.add_argument(
        "--verify",
        dest="verify",
        action="store_true",
        help="Verify /api/v1/remote/status over pinned TLS immediately (default).",
    )
    verify_grp.add_argument(
        "--no-verify",
        dest="verify",
        action="store_false",
        help="Save config without contacting the server immediately.",
    )
    p_pair.set_defaults(verify=True, func=cmd_pair)
    p_pair.add_argument("--json", action="store_true", help="Emit JSON output.")

    # 2. status
    p_status = subparsers.add_parser(
        "status",
        parents=[common],
        help="Inspect live TLS server status, policy, connections, and shared projects.",
    )
    p_status.add_argument("--json", action="store_true", help="Emit JSON output.")
    p_status.set_defaults(func=cmd_status)

    # 3. chat
    p_chat = subparsers.add_parser(
        "chat",
        parents=[common],
        help="Stream a remote Chat prompt over SSE.",
    )
    p_chat.add_argument("prompt", nargs="+", help="Prompt text to send.")
    p_chat.add_argument("--thread", default=None, help="Existing remote thread ID (creates one if omitted).")
    p_chat.add_argument("--title", default=None, help="Optional title when creating a new remote thread.")
    p_chat.add_argument("--connection", default=None, help=f"Connection ID (default: {DEFAULT_CONNECTION_ID}).")
    p_chat.add_argument("--model", default=None, help="Optional model override.")
    p_chat.add_argument("--thinking", default=None, help="Optional thinking effort override.")
    p_chat.add_argument("--project", default=None, help="Optional shared project ID.")
    p_chat.add_argument("--target-artifact", default=None, help="Optional target artifact ID for revision.")
    p_chat.add_argument("--download-artifacts", default=None, help="Optional directory to download created artifacts.")
    p_chat.add_argument("--json", action="store_true", help="Emit structured JSON summary after stream completes.")
    p_chat.set_defaults(func=cmd_chat)

    # 4. work
    p_work = subparsers.add_parser(
        "work",
        parents=[common],
        help="Stream an agentic Work run over SSE with live approval handling.",
    )
    p_work.add_argument("prompt", nargs="+", help="Work prompt text to execute.")
    p_work.add_argument("--project", required=True, help="Shared project ID to run Work against.")
    p_work.add_argument("--thread", default=None, help="Existing remote thread ID (creates one if omitted).")
    p_work.add_argument("--title", default=None, help="Optional title when creating a new remote thread.")
    p_work.add_argument("--task", default=None, help="Optional existing Work task ID.")
    p_work.add_argument("--connection", default=None, help=f"Connection ID (default: {DEFAULT_CONNECTION_ID}).")
    p_work.add_argument("--model", default=None, help="Optional model override.")
    p_work.add_argument("--thinking", default=None, help="Optional thinking effort override.")
    p_work.add_argument(
        "--policy",
        default=DEFAULT_WORK_POLICY,
        help=f"Autonomy policy: plan_first | ask_before_edits_and_commands | auto_within_project_scope (default: {DEFAULT_WORK_POLICY}).",
    )
    p_work.add_argument("--approve-plan", action="store_true", help="Approve pending plan on resume.")
    p_work.add_argument("--resume", action="store_true", help="Resume an interrupted or paused Work task.")
    p_work.add_argument(
        "--auto-approve-once",
        action="store_true",
        help="Automatically submit 'allow_once' when approval_required arrives on the SSE stream.",
    )
    p_work.add_argument(
        "--non-interactive",
        action="store_true",
        help="Never prompt on stdin; leave approvals pending unless --auto-approve-once is set.",
    )
    p_work.add_argument(
        "--wait-host-approval",
        action="store_true",
        help="Keep SSE stream open waiting for local Windows host operator approval even when non-interactive.",
    )
    p_work.add_argument("--download-artifacts", default=None, help="Optional directory to download created artifacts.")
    p_work.add_argument("--json", action="store_true", help="Emit structured JSON summary after stream completes.")
    p_work.set_defaults(func=cmd_work)

    # 5. repl
    p_repl = subparsers.add_parser(
        "repl",
        parents=[common],
        help="Launch interactive streaming Chat/Work TUI REPL.",
    )
    p_repl.add_argument("--project", default=None, help="Initial shared project ID.")
    p_repl.add_argument("--connection", default=None, help=f"Initial connection ID (default: {DEFAULT_CONNECTION_ID}).")
    p_repl.add_argument("--model", default=None, help="Initial model override.")
    p_repl.add_argument("--mode", choices=["chat", "work"], default="chat", help="Initial mode (default: chat).")
    p_repl.add_argument("--policy", default=DEFAULT_WORK_POLICY, help="Initial Work autonomy policy.")
    p_repl.add_argument("--thread", default=None, help="Resume an existing remote thread ID.")
    p_repl.set_defaults(func=cmd_repl)

    # 6. threads
    p_threads = subparsers.add_parser(
        "threads",
        parents=[common],
        help="List, delete, or clear isolated remote threads.",
    )
    thr_grp = p_threads.add_mutually_exclusive_group()
    thr_grp.add_argument("--clear", action="store_true", help="Delete all remote threads and tasks.")
    thr_grp.add_argument("--delete", metavar="<thread_id>", default=None, help="Delete a specific remote thread.")
    p_threads.add_argument("--json", action="store_true", help="Emit JSON output.")
    p_threads.set_defaults(func=cmd_threads)

    # 7. history
    p_history = subparsers.add_parser(
        "history",
        parents=[common],
        help="Display full turn, Work activity, approval, and artifact history of a remote thread.",
    )
    p_history.add_argument("thread_id", help="Remote thread ID.")
    p_history.add_argument("--json", action="store_true", help="Emit JSON output.")
    p_history.set_defaults(func=cmd_history)

    # 8. approve
    p_approve = subparsers.add_parser(
        "approve",
        parents=[common],
        help="Resolve a pending remote Work approval.",
    )
    p_approve.add_argument("approval_id", help="Pending approval ID.")
    p_approve.add_argument(
        "--decision",
        required=True,
        choices=["allow_once", "allow_task", "allow_project", "confirm_destructive", "deny"],
        help="Approval decision.",
    )
    p_approve.add_argument("--project", default=None, help="Optional shared project ID.")
    p_approve.add_argument("--json", action="store_true", help="Emit JSON output.")
    p_approve.set_defaults(func=cmd_approve)

    # 9. cancel
    p_cancel = subparsers.add_parser(
        "cancel",
        parents=[common],
        help="Cancel an active remote Chat or Work run.",
    )
    p_cancel.add_argument("target_id", help="Remote task ID or thread ID to cancel.")
    p_cancel.add_argument("--json", action="store_true", help="Emit JSON output.")
    p_cancel.set_defaults(func=cmd_cancel)

    # 10. portal
    p_portal = subparsers.add_parser(
        "portal",
        parents=[common],
        help="Print (and optionally open) the embedded Kittex HTTPS Web Console URL.",
    )
    p_portal.add_argument(
        "--print-only",
        action="store_true",
        help="Print the URL and pinned fingerprint instructions without launching a browser.",
    )
    p_portal.add_argument("--json", action="store_true", help="Emit JSON output.")
    p_portal.set_defaults(func=cmd_portal)

    return parser


def _reconfigure_utf8_stdio() -> None:
    for stream in (sys.stdout, sys.stderr):
        reconf = getattr(stream, "reconfigure", None)
        if callable(reconf):
            try:
                reconf(encoding="utf-8", errors="replace")
            except Exception:
                pass


def main(argv: list[str] | None = None) -> int:
    _reconfigure_utf8_stdio()
    parser = build_parser()
    args = parser.parse_args(argv)
    want_json = bool(getattr(args, "json", False))

    try:
        return int(args.func(args))
    except CertificatePinMismatchError as pin_err:
        sys.stderr.write(f"CertificatePinMismatchError: {pin_err}\n")
        if want_json:
            print(
                json.dumps(
                    {
                        "ok": False,
                        "errorCode": "certificate_pin_mismatch",
                        "error": {"code": "certificate_pin_mismatch", "message": str(pin_err)},
                    }
                )
            )
        return EXIT_PIN_MISMATCH
    except ConfigurationError as cfg_err:
        sys.stderr.write(f"ConfigurationError: {cfg_err}\n")
        if want_json:
            print(
                json.dumps(
                    {
                        "ok": False,
                        "errorCode": "configuration_error",
                        "error": {"code": "configuration_error", "message": str(cfg_err)},
                    }
                )
            )
        return EXIT_CONFIG_OR_USAGE
    except RemoteApiError as api_err:
        sys.stderr.write(f"{api_err}\n")
        if want_json:
            print(
                json.dumps(
                    api_err.payload
                    if api_err.payload
                    else {
                        "ok": False,
                        "statusCode": api_err.status_code,
                        "errorCode": api_err.error_code,
                        "error": {"code": api_err.error_code, "message": api_err.api_message},
                    }
                )
            )
        return EXIT_ERROR
    except (OSError, ssl.SSLError, http.client.HTTPException) as net_err:
        sys.stderr.write(f"ConnectionError: {net_err}\n")
        if want_json:
            print(
                json.dumps(
                    {
                        "ok": False,
                        "errorCode": "connection_error",
                        "error": {"code": "connection_error", "message": str(net_err)},
                    }
                )
            )
        return EXIT_ERROR
    except KittexRemoteError as rem_err:
        sys.stderr.write(f"Error: {rem_err}\n")
        if want_json:
            print(
                json.dumps(
                    {
                        "ok": False,
                        "errorCode": "remote_error",
                        "error": {"code": "remote_error", "message": str(rem_err)},
                    }
                )
            )
        return EXIT_ERROR


if __name__ == "__main__":
    sys.exit(main())
