using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    public sealed class ActiveKcShareInfo
    {
        public string ShareId { get; init; } = string.Empty;
        public string ShareName { get; init; } = string.Empty;
        public string ServeId { get; init; } = string.Empty;
        public int LoopbackPort { get; init; }
        public string Username { get; init; } = string.Empty;
        public string Password { get; init; } = string.Empty;
        public string AccessMode { get; init; } = "ReadOnly";
        public System.Threading.Timer? AutoStopTimer { get; set; }
    }

    internal sealed class ActiveWebServeInfo : IDisposable
    {
        public string ShareId { get; init; } = string.Empty;
        public string ShareName { get; init; } = string.Empty;
        public string ServeId { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        public bool RequiresPin { get; init; }
        public bool DisableZip { get; init; }
        public long ExpiresAtUnixMs { get; init; }
        public RcloneLanTcpBridge Bridge { get; init; } = null!;
        public System.Threading.Timer? ExpiryTimer { get; set; }

        public void Dispose()
        {
            ExpiryTimer?.Dispose();
            ExpiryTimer = null;
            Bridge.Dispose();
        }
    }

    /// <summary>
    /// Host-side coordinator for:
    /// 1) Strict KC-to-KC loopback serve/sftp instances (bridged solely over paired krcl/1 mTLS tunnels).
    /// 2) Opt-in Open LAN Web Serve (loopback serve/http behind KerkenezConnect.exe's RcloneLanTcpBridge).
    /// </summary>
    public sealed class RcloneServingHost : IDisposable
    {
        private readonly Func<CancellationToken, Task<RcloneRcClient>> _rcClientProvider;
        private readonly RcloneSessionRegistry _sessionRegistry;
        private readonly Action _onServeIncrement;
        private readonly Action _onServeDecrement;
        private readonly Func<WindowsNetworkCategory> _networkCategoryProvider;

        private readonly object _lock = new();
        private readonly Dictionary<string, ActiveKcShareInfo> _activeKcShares = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ActiveWebServeInfo> _activeWebServes = new(StringComparer.Ordinal);
        private bool _disposed;

        public event Action? StateChanged;

        public int ActiveKcShareCount
        {
            get { lock (_lock) return _activeKcShares.Count; }
        }

        public int ActiveWebServeCount
        {
            get { lock (_lock) return _activeWebServes.Count; }
        }

        public bool HasActiveServes
        {
            get { lock (_lock) return _activeKcShares.Count > 0 || _activeWebServes.Count > 0; }
        }

        public RcloneServingHost(
            Func<CancellationToken, Task<RcloneRcClient>> rcClientProvider,
            RcloneSessionRegistry sessionRegistry,
            Action onServeIncrement,
            Action onServeDecrement,
            Func<WindowsNetworkCategory>? networkCategoryProvider = null)
        {
            _rcClientProvider = rcClientProvider;
            _sessionRegistry = sessionRegistry;
            _onServeIncrement = onServeIncrement;
            _onServeDecrement = onServeDecrement;
            _networkCategoryProvider = networkCategoryProvider ?? WindowsNetworkProfileGuard.GetActiveNetworkCategory;
        }

        // ==================== Strict KC-to-KC Serving (serve/sftp on 127.0.0.1:0) ====================

        public async Task<(bool Ok, ActiveKcShareInfo? Info, string? ErrorCode, string? ErrorMessage)> StartKcShareAsync(
            RcloneShareConfigDto share,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!RclonePathGuard.ValidateSharePath(share.LocalPath, out string normalizedPath, out string? pathError))
            {
                return (false, null, RcloneErrorCodes.AccessDenied, pathError);
            }

            lock (_lock)
            {
                if (_activeKcShares.TryGetValue(share.ShareId, out var existing))
                {
                    return (true, existing, null, null);
                }
            }

            string user = "kc-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            string pass = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            bool isReadOnly = !string.Equals(share.AccessMode, "ReadWrite", StringComparison.OrdinalIgnoreCase);

            var req = new RcloneRcServeSftpRequest
            {
                Type = "sftp",
                Addr = "127.0.0.1:0",
                Fs = RclonePathGuard.BuildLocalFsString(normalizedPath),
                User = user,
                Pass = pass,
                VfsOpt = new RcloneRcVfsOpt { ReadOnly = isReadOnly }
            };

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(req, ConnectJsonContext.Default.RcloneRcServeSftpRequest);
            RcloneRcClient rc;
            RcloneRcServeStartResponse resp;
            try
            {
                rc = await _rcClientProvider(ct).ConfigureAwait(false);
                resp = await rc.StartServeAsync(payload, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, null, RcloneErrorCodes.EngineUnavailable, ex.Message);
            }

            if (!TryParseLoopbackPort(resp.Addr, out int loopbackPort))
            {
                await TryStopServeSafeAsync(resp.Id).ConfigureAwait(false);
                return (false, null, RcloneErrorCodes.InternalError, $"Unexpected serve/sftp address: {resp.Addr}");
            }

            var info = new ActiveKcShareInfo
            {
                ShareId = share.ShareId,
                ShareName = share.Name,
                ServeId = resp.Id,
                LoopbackPort = loopbackPort,
                Username = user,
                Password = pass,
                AccessMode = isReadOnly ? "ReadOnly" : "ReadWrite"
            };

            if (share.AutoStopMinutes is > 0)
            {
                info.AutoStopTimer = new System.Threading.Timer(
                    _ => _ = StopKcShareAsync(share.ShareId, CancellationToken.None),
                    null,
                    TimeSpan.FromMinutes(share.AutoStopMinutes.Value),
                    Timeout.InfiniteTimeSpan);
            }

            lock (_lock)
            {
                _activeKcShares[share.ShareId] = info;
            }

            _onServeIncrement();
            StateChanged?.Invoke();
            return (true, info, null, null);
        }

        public async Task<bool> StopKcShareAsync(string shareId, CancellationToken ct = default)
        {
            ActiveKcShareInfo? removed;
            lock (_lock)
            {
                if (!_activeKcShares.TryGetValue(shareId, out removed))
                {
                    return false;
                }
                _activeKcShares.Remove(shareId);
            }

            removed.AutoStopTimer?.Dispose();
            removed.AutoStopTimer = null;

            _sessionRegistry.CancelShareSessions(shareId);
            await TryStopServeSafeAsync(removed.ServeId, ct).ConfigureAwait(false);
            _onServeDecrement();
            StateChanged?.Invoke();
            return true;
        }

        public bool TryGetActiveKcShare(string shareId, out ActiveKcShareInfo? info)
        {
            lock (_lock)
            {
                return _activeKcShares.TryGetValue(shareId, out info);
            }
        }

        public List<string> GetActiveKcShareIds()
        {
            lock (_lock)
            {
                return _activeKcShares.Keys.ToList();
            }
        }

        // ==================== Open LAN Web Serve (Always Read-Only, Loopback HTTP + KC LAN Bridge) ====================

        public async Task<(bool Ok, RcloneWebServeStatusDto? Status, string? ErrorCode, string? ErrorMessage)> StartWebServeAsync(
            RcloneShareConfigDto share,
            IPAddress listenAddress,
            int preferredPort = RcloneProtocolConstants.DefaultWebServePort,
            TimeSpan? expiry = null,
            string? optionalPin = null,
            bool disableZip = false,
            bool allowOnPublicNetwork = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var category = _networkCategoryProvider();
            if (category == WindowsNetworkCategory.Public && !allowOnPublicNetwork)
            {
                return (false, null, "public_network_blocked",
                    "Current network profile is Public (e.g., café/airport Wi-Fi). Confirm explicitly before enabling Open LAN Web Serve.");
            }

            if (!RclonePathGuard.ValidateSharePath(share.LocalPath, out string normalizedPath, out string? pathError))
            {
                return (false, null, RcloneErrorCodes.AccessDenied, pathError);
            }

            lock (_lock)
            {
                if (_activeWebServes.TryGetValue(share.ShareId, out var existing))
                {
                    return (true, ToWebStatusDto(existing), null, null);
                }
            }

            string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)); // 128-bit URL-safe hex token
            string baseUrl = $"/s/{token}";
            bool requiresPin = !string.IsNullOrWhiteSpace(optionalPin);

            var req = new RcloneRcServeHttpRequest
            {
                Type = "http",
                Addr = "127.0.0.1:0", // Strictly loopback-only! KerkenezConnect.exe bridges LAN traffic.
                Fs = RclonePathGuard.BuildLocalFsString(normalizedPath),
                Baseurl = baseUrl,
                User = requiresPin ? "share" : null,
                Pass = requiresPin ? optionalPin!.Trim() : null,
                DisableZip = disableZip ? true : null,
                VfsOpt = new RcloneRcVfsOpt { ReadOnly = true }
            };

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(req, ConnectJsonContext.Default.RcloneRcServeHttpRequest);
            RcloneRcClient rc;
            RcloneRcServeStartResponse resp;
            try
            {
                rc = await _rcClientProvider(ct).ConfigureAwait(false);
                resp = await rc.StartServeAsync(payload, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, null, RcloneErrorCodes.EngineUnavailable, ex.Message);
            }

            if (!TryParseLoopbackPort(resp.Addr, out int loopbackHttpPort))
            {
                await TryStopServeSafeAsync(resp.Id).ConfigureAwait(false);
                return (false, null, RcloneErrorCodes.InternalError, $"Unexpected serve/http address: {resp.Addr}");
            }

            RcloneLanTcpBridge bridge;
            try
            {
                bridge = new RcloneLanTcpBridge(listenAddress, preferredPort, loopbackHttpPort);
            }
            catch (Exception ex)
            {
                await TryStopServeSafeAsync(resp.Id).ConfigureAwait(false);
                return (false, null, RcloneErrorCodes.InternalError, $"Failed to open LAN web bridge: {ex.Message}");
            }

            TimeSpan effectiveExpiry = expiry is { TotalMilliseconds: > 0 } ? expiry.Value : TimeSpan.FromMinutes(30);
            long expiresAtUnixMs = DateTimeOffset.UtcNow.Add(effectiveExpiry).ToUnixTimeMilliseconds();
            string displayHost = listenAddress.Equals(IPAddress.Any)
                ? (ResolvePreferredLanIpv4() ?? "127.0.0.1")
                : listenAddress.ToString();

            var info = new ActiveWebServeInfo
            {
                ShareId = share.ShareId,
                ShareName = share.Name,
                ServeId = resp.Id,
                Url = $"http://{displayHost}:{bridge.BoundPort}{baseUrl}",
                RequiresPin = requiresPin,
                DisableZip = disableZip,
                ExpiresAtUnixMs = expiresAtUnixMs,
                Bridge = bridge
            };

            info.ExpiryTimer = new System.Threading.Timer(
                _ => _ = StopWebServeAsync(share.ShareId, CancellationToken.None),
                null,
                effectiveExpiry,
                Timeout.InfiniteTimeSpan);

            lock (_lock)
            {
                _activeWebServes[share.ShareId] = info;
            }

            _onServeIncrement();
            StateChanged?.Invoke();
            return (true, ToWebStatusDto(info), null, null);
        }

        public async Task<bool> StopWebServeAsync(string shareId, CancellationToken ct = default)
        {
            ActiveWebServeInfo? removed;
            lock (_lock)
            {
                if (!_activeWebServes.TryGetValue(shareId, out removed))
                {
                    return false;
                }
                _activeWebServes.Remove(shareId);
            }

            removed.Dispose(); // Cancels bridge CTS immediately, severing active browser downloads
            await TryStopServeSafeAsync(removed.ServeId, ct).ConfigureAwait(false);
            _onServeDecrement();
            StateChanged?.Invoke();
            return true;
        }

        public async Task<int> StopWebServesIfPublicNetworkAsync(CancellationToken ct = default)
        {
            if (_networkCategoryProvider() != WindowsNetworkCategory.Public) return 0;

            List<string> ids;
            lock (_lock) ids = _activeWebServes.Keys.ToList();
            foreach (string id in ids)
            {
                await StopWebServeAsync(id, ct).ConfigureAwait(false);
            }
            return ids.Count;
        }

        public List<RcloneWebServeStatusDto> GetWebServeStatuses()
        {
            lock (_lock)
            {
                return _activeWebServes.Values.Select(ToWebStatusDto).ToList();
            }
        }

        public async Task StopAllAsync(CancellationToken ct = default)
        {
            List<string> kcIds;
            List<string> webIds;
            lock (_lock)
            {
                kcIds = _activeKcShares.Keys.ToList();
                webIds = _activeWebServes.Keys.ToList();
            }

            foreach (string id in webIds)
            {
                await StopWebServeAsync(id, ct).ConfigureAwait(false);
            }
            foreach (string id in kcIds)
            {
                await StopKcShareAsync(id, ct).ConfigureAwait(false);
            }
        }

        internal static bool TryParseLoopbackPort(string? addr, out int port)
        {
            port = 0;
            if (string.IsNullOrWhiteSpace(addr)) return false;

            string trimmed = addr.Trim();
            int colon = trimmed.LastIndexOf(':');
            if (colon < 0 || colon == trimmed.Length - 1) return false;

            string host = trimmed.Substring(0, colon).Trim('[', ']');
            if (!string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return int.TryParse(trimmed.Substring(colon + 1), out port) && port is > 0 and <= 65535;
        }

        private static string? ResolvePreferredLanIpv4()
        {
            try
            {
                string? fallback = null;
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                    var props = ni.GetIPProperties();
                    bool hasIpv4Gateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.Any.Equals(g.Address));

                    foreach (var ua in props.UnicastAddresses)
                    {
                        var addr = ua.Address;
                        if (addr.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(addr)) continue;
                        byte[] b = addr.GetAddressBytes();
                        bool isApipa = b[0] == 169 && b[1] == 254;
                        if (isApipa) continue;

                        bool isPrivate = b[0] == 10 ||
                                         (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                                         (b[0] == 192 && b[1] == 168);
                        if (hasIpv4Gateway && isPrivate) return addr.ToString();
                        if (fallback == null && (isPrivate || hasIpv4Gateway)) fallback = addr.ToString();
                    }
                }
                return fallback;
            }
            catch
            {
                return null;
            }
        }

        private async Task TryStopServeSafeAsync(string serveId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serveId)) return;
            try
            {
                var rc = await _rcClientProvider(ct).ConfigureAwait(false);
                byte[] body = JsonSerializer.SerializeToUtf8Bytes(
                    new RcloneRcServeStopRequest { Id = serveId },
                    ConnectJsonContext.Default.RcloneRcServeStopRequest);
                await rc.StopServeAsync(body, ct).ConfigureAwait(false);
            }
            catch { }
        }

        private static RcloneWebServeStatusDto ToWebStatusDto(ActiveWebServeInfo info) => new()
        {
            ShareId = info.ShareId,
            ShareName = info.ShareName,
            IsActive = true,
            Url = info.Url,
            Port = info.Bridge.BoundPort,
            RequiresPin = info.RequiresPin,
            DisableZip = info.DisableZip,
            ExpiresAtUnixMs = info.ExpiresAtUnixMs,
            BytesSent = info.Bridge.BytesSent,
            ActiveClientCount = info.Bridge.ActiveClientCount,
            CurrentBytesPerSec = info.Bridge.CurrentBytesPerSec
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            List<ActiveKcShareInfo> kc;
            List<ActiveWebServeInfo> web;
            lock (_lock)
            {
                kc = _activeKcShares.Values.ToList();
                web = _activeWebServes.Values.ToList();
                _activeKcShares.Clear();
                _activeWebServes.Clear();
            }

            foreach (var w in web)
            {
                w.Dispose();
                _onServeDecrement();
            }
            foreach (var k in kc)
            {
                k.AutoStopTimer?.Dispose();
                _sessionRegistry.CancelShareSessions(k.ShareId);
                _onServeDecrement();
            }
        }
    }
}
