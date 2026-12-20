# Kerkenez Connect Second Display Protocol (`kdisp/1`)

`kdisp/1` is the canonical wire contract shared by **KerkenezConnect** (Windows host) and **KerkenezConnect-Display-Android** (Android client). It defines a mutually authenticated control channel, an independent downstream video + cursor stream, and an independent fixed-size upstream input channel.

## 1. Design Goals

- **Separate Display Trust:** Pairing for remote display and pointer injection is stored separately from KDE Connect pairing (`%AppData%\Kerkenez\connect\display_devices.dat`, DPAPI-encrypted).
- **Pre-Launch Capability Negotiation:** No virtual display driver (`MttVDD`) or GPU encoder is touched until the Android peer is connected, authenticated, and confirms `DisplaySessionReady`.
- **Decoupled Latency-Critical Channels:**
  - **Control:** Mutual-TLS 1.2/1.3 over TCP (default port `1760`).
  - **Video + Cursor (PC → Android):** Dedicated `TCP_NODELAY` socket carrying `KDV1` binary frames.
  - **Input (Android → PC):** Dedicated `TCP_NODELAY` socket (or UDP-compatible framing on LAN) carrying fixed **32-byte** `KDI1` binary packets.
- **Exact Capability Hygiene:** Refresh rates, resolutions, DPI scaling, and digitizer limits are negotiated from the live Android panel — zero device-specific hardcoding.
- **Zero-Reflection Serialization:** Control JSON frames use `System.Text.Json` source generation (`ConnectJsonContext`) on Windows and lightweight JSON parsing on Android.

## 2. Transport Topology

### USB (ADB Smart-Socket Transport, V1 Primary)
The Windows host connects to the local ADB server (`127.0.0.1:5037`) using `host:track-devices` (push-based, zero polling) and sets up three independent TCP forward tunnels to the Android companion app:
1. `forward tcp:<localControl> tcp:<deviceControlPort>` (default device port `1760`)
2. `forward tcp:<localVideo> tcp:<deviceVideoPort>` (ephemeral port chosen by Android or offered by host)
3. `forward tcp:<localInput> tcp:<deviceInputPort>` (ephemeral port chosen by Android or offered by host)

### LAN (Wi-Fi / Ethernet Transport)
- **UDP Presence / Readiness:** Default UDP port `1760`. JSON datagrams (`DisplayLanBeacon`) carry `protocol`, `role` (`"pc"` or `"android"`), `deviceId`, `deviceName`, `deviceModel`, `controlPort`, `certFingerprint`, and `ready`. Windows strictly filters physical IPv4 interfaces via `UdpDiscoveryService.GetLocalIPv4Interfaces(excludeVirtual: false)`.
- **TCP Control & Media:** Host listens on TCP `1760` (control) for Android-initiated launches and pairing requests, and also connects outbound to paired Android devices advertising readiness on LAN. During session setup, the host opens dedicated video and input TCP listeners (ephemeral ports or offered ports) and advertises them in `DisplaySessionOffer` — or uses the forwarded localhost ports over ADB.

## 3. Control Channel Framing (Mutual-TLS 1.2/1.3)

Every control message is framed as:
```
[4 bytes: big-endian uint32 payload length, max 1,048,576 bytes]
[N bytes: UTF-8 JSON DisplayControlEnvelope]
```

### `DisplayControlEnvelope`
```json
{
  "protocolVersion": "kdisp/1",
  "type": "DisplayHello",
  "sessionId": "optional-guid",
  "payload": { ... }
}
```

### Message Types

| `type` | Direction | Payload |
| :--- | :--- | :--- |
| `DisplayPairRequest` | Either | `{ deviceId, deviceName, deviceModel, certFingerprint, pin, transport }` |
| `DisplayPairResponse` | Either | `{ accepted, deviceId, deviceName, deviceModel, certFingerprint, errorCode, message }` |
| `DisplayHello` | Initiator → Peer | `{ protocolVersion, deviceId, deviceName, deviceModel, transport, role }` |
| `DisplayCapabilities` | Android → PC | `{ requestedWidth, requestedHeight, requestedRefreshHz, supportedRefreshRatesHz[], panelWidth, panelHeight, panelDensityDpi, recommendedScalePercent, orientation, supportedCodecs[], supportsLowLatencyDecode, maxBitrateKbps, videoListenPort, inputListenPort, digitizer }` |
| `DisplaySessionOffer` | PC → Android | `{ sessionToken, width, height, refreshHz, codec, bitrateKbps, videoPort, inputPort, cursorChannelEnabled, dpiScalePercent, orientation, mediaMode }` |
| `DisplaySessionReady` | Android → PC | `{ sessionToken, accepted, videoPort, inputPort, message }` |
| `HeartbeatPing` | Either | `{ seq, timestampUs }` (500 ms interval) |
| `HeartbeatPong` | Either | `{ seq, timestampUs }` (2.5 s LAN timeout) |
| `DisplayOrientationChanged` | PC → Android | `{ width, height, orientation, refreshHz }` (`orientation`: `"landscape"` or `"portrait"`, rotation degrees `0\|90\|180\|270`) |
| `DisplayRequestKeyFrame` | Android → PC | `{ reason }` |
| `DisplayStats` | Either | `{ fps, bitrateKbps, rttMs, droppedFrames, encoderName, decodedFrames }` |
| `DisplayStop` | Either | `{ reason }` |
| `DisplayError` | Either | `{ code, message }` |

### `digitizer` Object in `DisplayCapabilities`
```json
{
  "hasStylus": true,
  "maxPressure": 4096,
  "supportsTilt": true,
  "supportsHover": true,
  "supportsEraser": true,
  "maxTouchContacts": 10
}
```

### Standard Error Codes
| Code | Meaning |
| :--- | :--- |
| `PAIR_REJECTED` | User declined pairing or PIN mismatch |
| `CERT_MISMATCH` | Peer TLS certificate fingerprint does not match `display_devices.dat` |
| `UNPAIRED` | Device attempted to start a session without completing display pairing |
| `APP_NOT_READY` | Companion app is closed or refused the launch request |
| `TIMEOUT` | Pre-launch handshake or heartbeat timed out |
| `UNSUPPORTED_MODE` | Requested resolution, refresh rate, or codec is invalid/unsupported |
| `DRIVER_MISSING` | MttVDD virtual display driver is not installed |
| `DRIVER_ERROR` | Display broker failed to enable/configure `Root\MttVDD` |
| `ENCODER_ERROR` | DXGI capture or Media Foundation encoder failed |
| `TRANSPORT_LOST` | USB cable removed or Wi-Fi connection lost |
| `USER_STOPPED` | Session ended gracefully by user |
| `INTERNAL_ERROR` | Unexpected session error |

## 4. Separate Display Pairing Flow

### QR Code URI Format
```
kdisp1://pair?id=<pcDeviceId>&name=<urlEncodedName>&fp=<sha256Hex>&ip=<lanIp>&port=<controlPort>&pin=<6digitPin>
```
1. Windows generates a 6-digit PIN (valid for 5 minutes) and displays the QR URI + manual IP/Port/PIN.
2. Android connects via TLS to the PC (or over USB ADB `127.0.0.1:<localControlPort>`), trusting the certificate transiently for the pairing handshake (TOFU pinned against the QR `fp` if provided).
3. Android sends `DisplayPairRequest` with `pin`, its `deviceId`, `deviceName`, `deviceModel`, and `certFingerprint`.
4. Windows verifies the PIN (and user approval if initiated without QR/PIN match), persists the Android device into `%AppData%\Kerkenez\connect\display_devices.dat` (DPAPI `CurrentUser`), and replies `DisplayPairResponse { accepted: true, ... }`.
5. All subsequent non-pairing TLS connections strictly require mutual certificate fingerprint matching against `display_devices.dat`.

## 5. Pre-Launch Negotiation State Machine

1. Initiator opens mutual-TLS control channel.
2. Initiator sends `DisplayHello`.
3. Android replies `DisplayCapabilities` (or `DisplayError`).
4. Windows validates `width` (`320..7680`), `height` (`240..4320`), `refreshHz` (`24..240`), codec intersection (`hevc` preferred, `h264` fallback), and `DisplayDriverStatus.IsInstalled`.
5. Windows sends `DisplaySessionOffer` with `sessionToken`, final negotiated parameters, and media endpoints.
   - Over USB (`adb forward`), Android binds/accepts on `videoListenPort` and `inputListenPort` (returned in `DisplayCapabilities` / `DisplaySessionReady`), and Windows forwards two local ports to them and connects outbound.
   - Over LAN, `mediaMode = "pc_listen"` means Windows listens on ephemeral `videoPort`/`inputPort` and Android connects outbound (firewall-friendly for Android clients); `mediaMode = "android_listen"` means Android listens and Windows connects outbound.
6. Android allocates `MediaCodec` + input thread and replies `DisplaySessionReady`.
7. **Only after `DisplaySessionReady` is received** does Windows invoke `KerkenezDisplayBroker` (`EnableDisplay`) and spawn `--display-session`.
8. Any error in steps 1–6 returns `DisplayError` and aborts cleanly without touching `MttVDD`.

## 6. Downstream Video & Cursor Channel (`KDV1`)

Binary stream over `TCP_NODELAY`. Every frame begins with a **20-byte big-endian header**:

| Offset | Size | Field | Description |
| ---: | ---: | :--- | :--- |
| 0 | 4 | `magic` | `0x4B445631` (`"KDV1"`) |
| 4 | 1 | `type` | `1` = VideoFrame, `2` = CodecConfig, `3` = CursorShape, `4` = CursorPos |
| 5 | 1 | `flags` | bit0 (`0x01`) = Keyframe, bit1 (`0x02`) = HEVC (`0`=H.264), bit2 (`0x04`) = CursorVisible |
| 6 | 2 | `reserved` | `0` |
| 8 | 4 | `seq` | Monotonic sequence number per packet type |
| 12 | 8 | `timestampUs` | Monotonic microsecond timestamp (`int64`) |
| 20 | 4 | `payloadLen` | Payload length in bytes (max 16 MB) |

Total header size is **24 bytes** (20 + 4 for `payloadLen` — note: offsets `0..23` inclusive).

### `CursorPos` Payload (`12 bytes`, big-endian)
| Offset | Size | Field |
| ---: | ---: | :--- |
| 0 | 4 | `x` (`int32`, virtual-monitor-local pixel X) |
| 4 | 4 | `y` (`int32`, virtual-monitor-local pixel Y) |
| 8 | 1 | `visible` (`0` = hidden, `1` = visible) |
| 9 | 3 | `reserved` (`0`) |

### `CursorShape` Payload (`16-byte header + pixels`, big-endian)
| Offset | Size | Field |
| ---: | ---: | :--- |
| 0 | 2 | `width` (`uint16`) |
| 2 | 2 | `height` (`uint16`) |
| 4 | 2 | `hotX` (`uint16`) |
| 6 | 2 | `hotY` (`uint16`) |
| 8 | 1 | `shapeType` (`1` = Color BGRA/RGBA premul, `2` = Monochrome AND/XOR, `4` = MaskedColor) |
| 9 | 3 | `reserved` (`0`) |
| 12 | 4 | `pitch` (`uint32`, bytes per row) |
| 16 | N | Raw pixel bytes (length = `pitch * height`, or `pitch * height * 2` for monochrome) |

## 7. Upstream Input Channel (`KDI1`)

Dedicated `TCP_NODELAY` socket carrying fixed **32-byte big-endian** packets:

| Offset | Size | Field | Description |
| ---: | ---: | :--- | :--- |
| 0 | 4 | `magic` | `0x4B444931` (`"KDI1"`) |
| 4 | 1 | `type` | `1` = Pen, `2` = Touch, `3` = Key, `4` = Scroll |
| 5 | 1 | `flags` | Reserved / packet flags |
| 6 | 2 | `seq` | Monotonic sequence (`uint16`) |
| 8 | 8 | `timestampUs` | Event timestamp in microseconds (`int64`) |
| 16 | 16 | `body` | Type-specific fixed 16-byte body |

### Body Type 1: Pen (`16 bytes` at offset `16`)
| Offset | Size | Field | Range / Values |
| ---: | ---: | :--- | :--- |
| 16 | 1 | `action` | `1`=HoverEnter, `2`=HoverMove, `3`=HoverExit, `4`=Down, `5`=Move, `6`=Up, `7`=Cancel |
| 17 | 1 | `penFlags` | bit0=BarrelButton, bit1=SecondaryButton, bit2=EraserInverted |
| 18 | 2 | `normX` | `uint16` (`0..65535`) |
| 20 | 2 | `normY` | `uint16` (`0..65535`) |
| 22 | 2 | `pressure` | `uint16` (`0..1024`) |
| 24 | 2 | `tiltX` | `int16` (`-90..+90` degrees) |
| 26 | 2 | `tiltY` | `int16` (`-90..+90` degrees) |
| 28 | 2 | `rotation` | `uint16` (`0..359` degrees) |
| 30 | 2 | `reserved` | `0` |

### Body Type 2: Touch (`16 bytes` at offset `16`)
| Offset | Size | Field | Range / Values |
| ---: | ---: | :--- | :--- |
| 16 | 1 | `action` | `1`=Down, `2`=Move, `3`=Up, `4`=Cancel |
| 17 | 1 | `pointerId` | `uint8` (`0..255`) |
| 18 | 1 | `contactCount` | `uint8` (`1..10`) |
| 19 | 1 | `contactIndex` | `uint8` (`0..9`) |
| 20 | 2 | `normX` | `uint16` (`0..65535`) |
| 22 | 2 | `normY` | `uint16` (`0..65535`) |
| 24 | 2 | `contactWidth` | `uint16` (pixels or scaled) |
| 26 | 2 | `contactHeight` | `uint16` (pixels or scaled) |
| 28 | 2 | `pressure` | `uint16` (`0..1024`) |
| 30 | 2 | `reserved` | `0` |

### Body Type 3: Key (`16 bytes` at offset `16`)
| Offset | Size | Field | Range / Values |
| ---: | ---: | :--- | :--- |
| 16 | 1 | `action` | `1`=Down, `2`=Up, `3`=UnicodeChar |
| 17 | 1 | `modifiers` | bit0=Shift, bit1=Ctrl, bit2=Alt, bit3=Win |
| 18 | 2 | `vkCode` | Win32 virtual-key code (`uint16`) |
| 20 | 4 | `unicodeChar` | UTF-32 code point (`uint32`) |
| 24 | 8 | `reserved` | `0` |

### Body Type 4: Scroll (`16 bytes` at offset `16`)
| Offset | Size | Field | Range / Values |
| ---: | ---: | :--- | :--- |
| 16 | 2 | `deltaX` | `int16` (horizontal wheel units, ±120 per notch) |
| 18 | 2 | `deltaY` | `int16` (vertical wheel units, ±120 per notch) |
| 20 | 2 | `normX` | `uint16` (`0..65535`) |
| 22 | 2 | `normY` | `uint16` (`0..65535`) |
| 24 | 8 | `reserved` | `0` |

## 8. Lifecycle & Safety Guarantees

- Heartbeat interval: `500 ms`. Timeout: `2500 ms` on LAN (or immediate drop on USB serial removal / socket EOF).
- Graceful stop: either peer sends `DisplayStop { reason }`.
- Crash recovery: `KerkenezDisplayBroker` monitors both `--display-session` and `--daemon` PIDs via `OpenProcess(SYNCHRONIZE)` and disables `Root\MttVDD` immediately upon unexpected termination.
- No FFmpeg, no sidecar video/driver logs (`<logging>false</logging>`).

## 9. LAN UDP Video Framing (`KDU1` / `KDUH`)

When `videoTransport: "udp"` is negotiated on LAN (`pc_listen` mode), the Android peer sends a lightweight session hello (`KDUH`) to the host's ephemeral UDP video port:

```
[4 bytes: magic "KDUH" (0x4B445548)]
[2 bytes: version (1)]
[2 bytes: uint16 UTF-8 token length]
[N bytes: sessionToken]
```

Downstream packets are fragmented into `<= 1350`-byte `KDU1` datagrams (24-byte big-endian header):

```
[4 bytes: magic "KDU1" (0x4B445531)]
[1 byte:  VideoPacketType]
[1 byte:  VideoPacketFlags]
[2 bytes: uint16 fragIndex]
[2 bytes: uint16 fragCount]
[2 bytes: reserved (0)]
[4 bytes: uint32 frameSequence]
[8 bytes: int64  timestampUs]
[N bytes: fragment payload]
```

`CodecConfig` is sent twice initially and repeated before every keyframe; incomplete frames discarded by newer sequences trigger a throttled `DisplayRequestKeyFrame`. TCP (`KDV1`) remains the default for USB ADB and legacy peers.

## 10. V2 Roadmap Notes

- **Driverless USB (`AoaUsbDisplayTransport`):** Optional Android Open Accessory (`AOA` + `WinUSB`) transport module implementing `IDisplayTransport` to avoid requiring USB debugging (`adb`).
- **Optional Audio Streaming:** Modular virtual audio capture/forwarding (`Virtual-Audio-Driver`) decoupled from the core `kdisp/1` video and input channels.
