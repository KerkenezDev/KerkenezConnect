# Kerkenez Connect LAN Share (Rclone) Protocol — `krcl/1`

## 1. Overview & Goals

`krcl/1` is the peer-to-peer Windows-to-Windows LAN Share protocol used by `KerkenezConnect` to discover paired hosts, negotiate mutual-TLS (mTLS) pairings, enumerate explicitly shared folders, tunnel loopback `rclone-kc.exe` SFTP traffic securely, and exchange lightweight transfer progress heartbeats.

### Design Invariants
- **Zero idle cost & strict laziness:** When `rclone-kc.exe` is not installed and no share/transfer is active, `krcl/1` binds zero ports and spawns zero helper processes.
- **100% loopback-only engine:** `rclone-kc.exe` binds exclusively to `127.0.0.1` across Remote Control (RC), `serve/sftp`, and Open LAN Web `serve/http`. Only `KerkenezConnect.exe` opens LAN sockets.
- **No metadata leakage:** Unpaired LAN broadcasts contain only minimal public presence metadata — never folder names, local paths, or share lists.
- **Isolated trust store:** `krcl/1` persists trusted peers in `%AppData%\Kerkenez\connect\rclone_peers.dat` (DPAPI `CurrentUser`), completely separate from KDE Connect (`devices.dat`) and Second Display (`display_devices.dat`).

---

## 2. Default Ports & Listener Lifecycle

| Port | Protocol | Purpose |
| :--- | :--- | :--- |
| `1770` | UDP | Lightweight LAN presence beacon (public metadata only) |
| `1770` | TCP | mTLS 1.2/1.3 control frames & dedicated raw data tunnel bridges |
| `1771` | TCP | Opt-in Open LAN Web Serve LAN bridge owned by `KerkenezConnect.exe` (Phase 2) |

### Listener Activation Rules
UDP/TCP `1770` remains **dormant** by default and activates strictly when at least one of the following holds:
1. The **Rclone** UI tab is currently open (`rclone_ui_tab_open`).
2. A temporary **Scan / Pair lease** is active (~120 seconds after explicit Scan or Pair).
3. At least one KC-to-KC share, Open LAN Web Serve, or transfer session is active.
4. The user explicitly enabled `RcloneAutoDiscoverWhenInstalled = true` AND `rclone-kc.exe` is installed.

When none of the conditions hold, listeners stop and release ports cleanly.

---

## 3. UDP Presence Beacon (`UDP 1770`)

Broadcast datagrams are UTF-8 JSON (source-generated, camelCase) with a strict public-only schema:

```json
{
  "protocol": "krcl/1",
  "deviceId": "<guid-n>",
  "deviceName": "DESKTOP-HOME",
  "os": "windows",
  "tcpPort": 1770,
  "certFingerprintShort": "A1B2C3D4",
  "hasActiveShares": true
}
```

- **Forbidden fields:** Folder names, local paths, share IDs, share ACLs, and credentials MUST NEVER appear in UDP beacons.
- **Manual peer entry:** Users on VLANs, WireGuard, or Tailscale subnets may add static `ip:port` peers directly over TCP `1770`.

---

## 4. Mutual TLS & Framing (`TCP 1770`)

Both control connections and data tunnel connections share TCP `1770` over **mutual TLS 1.2/1.3** using `CertificateService` RSA-2048 device certificates (`TargetHost = "krcl"`).

- **Normal mode:** Server and client reject any peer certificate whose normalized SHA-256 fingerprint is not present in `rclone_peers.dat`.
- **Pairing mode:** Only while an explicit 6-digit pairing PIN / request window is active may an unpaired peer complete the TLS handshake to exchange `RclonePairRequest` / `RclonePairResponse`.
- **Frame format:** Every control message is framed with a **4-byte unsigned big-endian length prefix** followed by UTF-8 JSON (`MaxControlFrameBytes = 1,048,576` bytes / 1 MB).

```json
{
  "protocolVersion": "krcl/1",
  "type": "hello",
  "sessionId": "<optional-session-id>",
  "payload": {}
}
```

---

## 5. Connection Model: Control vs. Raw Data Tunnel

### A. Control Connections
Control connections remain framed length-prefixed JSON for their entire lifetime:

| `type` | Direction | Description |
| :--- | :--- | :--- |
| `hello` | Both | Advertise `deviceId`, `deviceName`, `os`, `protocolVersion`, `hasActiveShares`, and `supportsEngine` |
| `pair_request` | Client → Host | Propose pairing with `deviceId`, `deviceName`, `certFingerprint`, and 6-digit `pin` |
| `pair_response` | Host → Client | Accept/reject pairing (`accepted`, `pinMatched`, `deviceId`, `deviceName`, `certFingerprint`, `reason`) |
| `list_shares_request` | Client → Host | Request shares permitted for the authenticated peer |
| `list_shares_response` | Host → Client | Return `RcloneShareSummaryDto[]` (`shareId`, `name`, `accessMode`, `isActive`) |
| `progress_heartbeat` | Client → Host | Periodic (~1s) pull/push telemetry (`sessionId`, `shareId`, `currentFile`, `percent`, `bytesTransferred`, `totalBytes`, `bytesPerSec`) |
| `error` | Both | Structured error frame (`code`, `message`) |

### B. Dedicated Data Tunnel Connections
When opening SFTP traffic (including concurrent sockets created by `backend/sftp` for `transfers > 1` or `multi_thread_streams > 1`):
1. Client opens a **new** mTLS connection to `peerIp:1770`.
2. Client sends framed `open_tunnel_request` containing `{ "shareId": "...", "sessionId": "<shared-session-id>" }`.
3. Host validates:
   - Peer certificate fingerprint is currently trusted in `rclone_peers.dat`.
   - Target share exists and is active.
   - Peer is permitted by share `AllowedPeerIds` (empty = all paired KC peers).
   - **`SessionId` Ownership Binding:** If `sessionId` is new, bind `sessionId -> (peerDeviceId, shareId)`. If `sessionId` already exists, both `peerDeviceId` and `shareId` MUST match the binding exactly (otherwise return `error` with `session_owner_mismatch`).
4. Host replies with framed `open_tunnel_response` containing ephemeral in-memory SFTP credentials (`username`, `password`, `accessMode`, `accepted: true`).
5. Immediately after `open_tunnel_response` is flushed, **both sides detach from JSON framing** and upgrade the mTLS `SslStream` to a raw bidirectional byte-copy bridge connected to `127.0.0.1:<ephemeralSftpPort>`.
6. Cancelling a `SessionId`'s `CancellationTokenSource` instantly closes every pooled tunnel socket belonging to that logical peer session.

---

## 6. Engine Isolation Contract (`KerkenezConnect-Rclone v0.1.0`)

- **Install path:** `%LocalAppData%\Programs\Kerkenez\connect\rclone\rclone-kc.exe`
- **Data path:** `%AppData%\Kerkenez\connect\rclone\` (`rclone.conf`, `cache/`, `backups/`, `shares.json`, `presets.json`)
- **Trust store:** `%AppData%\Kerkenez\connect\rclone_peers.dat` (DPAPI `CurrentUser`)
- **Pinned `v0.1.0` verification:**
  - `rclone-kc-win-x64.zip`: `a99116c93a19a16556ac905e140a65cdd4b14fffee611640814e47af767cb936`
  - `rclone-kc.exe`: `795d7ec8b23d7695d518596258445ed890b26577e9f21ccd28954c11739e88cd`
- **HTTPS redirect allowlist:** Installer permits redirects only to `github.com/KerkenezDev/KerkenezConnect-Rclone`, `objects.githubusercontent.com`, and `release-assets.githubusercontent.com`.
- **RC boot command:**
  ```
  rclone-kc.exe rcd --rc-addr=127.0.0.1:0 --rc-user=<rand> --rc-pass=<rand> --config=<empty-isolated-conf> --cache-dir=<isolated-cache> --use-json-log
  ```
  Ephemeral port is discovered by parsing stderr JSON log lines whose `msg` starts with `Serving remote control on http://127.0.0.1:`.
- **Forbidden flags (never passed):** `--rc`, `--rc-no-auth`, `--rc-serve`, `--rc-files`, `--rc-web-gui`, `-L`, `--copy-links`, `--links`, `--password-command`, `--metadata-mapper`.
- **Endpoints:** Use built-in `POST /core/obscure` (for ephemeral in-memory `:sftp` strings) and `POST /kc/info` (for version/update checks). Note that unauthenticated RC responses return plain-text `401` and disallowed endpoints return `404`.
- **Process lifetime:** Attached to a Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) owned by `--daemon`. Watchdog issues `POST /core/quit` once active serves == 0 and active jobs == 0 after a short idle grace period (~15s).

---

## 7. Error Codes

| Code | Meaning |
| :--- | :--- |
| `unpaired` | Client certificate is not trusted in `rclone_peers.dat` |
| `invalid_pin` | Pairing PIN is missing, expired, or does not match |
| `pair_rejected` | User declined or pairing request timed out |
| `share_not_found` | Requested `shareId` does not exist or is not currently active |
| `access_denied` | Paired peer is not permitted by share `AllowedPeerIds` |
| `session_owner_mismatch` | Supplied `sessionId` is already bound to a different `(peerDeviceId, shareId)` |
| `engine_unavailable` | `rclone-kc.exe` is not installed or failed to start |
| `invalid_frame` | Malformed, empty, oversized, or unexpected control frame |
| `internal_error` | Unexpected host-side failure |

---

## 8. Open LAN Web Serve, Safe Trash & Bidirectional RPC

- **Open LAN Web Serve (`serve/http`):** Explicit opt-in, forced `vfsOpt.ReadOnly = true`. `rclone-kc.exe` binds strictly to `127.0.0.1:0` with `baseurl="/s/<128-bit-token>/"` (and optional HTTP Basic Auth + `disable_zip: true`). `KerkenezConnect.exe` accepts LAN traffic on `<selectedLanIp>:1771` (fallback ephemeral) and raw-TCP-bridges it to loopback so `rclone-kc.exe` never binds a LAN interface, HTTP bytes/clients are metered live, and stop/expiry severs active downloads immediately.
- **Safe Trash (`_config.BackupDir`):** Pull Mirror Sync (`:sftp` → `:local`) prefers a non-overlapping same-volume sibling `<destParent>\.kc-backups\<jobId>\<yyyyMMdd-HHmmss>\` for instant NTFS renames without `C:` bloat, falling back to `%AppData%\Kerkenez\connect\rclone\backups\<jobId>\<yyyyMMdd-HHmmss>\` when `<destParent>` is a drive root or unwritable. Push Mirror Sync disables Safe Trash because rclone requires `BackupDir` on the destination remote.
- **Bidirectional Daemon ↔ UI RPC Pipe (`KerkenezConnect_RcloneRpc_<user>`):** Dedicated `PipeDirection.InOut` Named Pipe using 4-byte length-prefixed UTF-8 JSON for `rclone_list_peer_shares`, `rclone_browse`, `rclone_sync_preview`, and `rclone_verify` so large directory/preview payloads never bloat `runtime_state.json`.
