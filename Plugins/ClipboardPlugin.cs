using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;

namespace KerkenezConnect.Plugins
{
    public class ClipboardPlugin : IPlugin
    {
        private static readonly string[] _supportedTypes = { "kdeconnect.clipboard", "kdeconnect.clipboard.connect" };

        public string PluginId => "kdeconnect.clipboard";
        public IEnumerable<string> SupportedPacketTypes => _supportedTypes;

        private readonly ConfigService _configService;
        private readonly TcpConnectionManager _connectionManager;
        private readonly Pairing.PairingManager? _pairingManager;

        private string _lastSyncedHash = string.Empty;
        private volatile bool _suppressNextClipboardEvent = false;
        private readonly object _syncLock = new();

        public ClipboardPlugin(ConfigService configService, TcpConnectionManager connectionManager, Pairing.PairingManager? pairingManager = null)
        {
            _configService = configService;
            _connectionManager = connectionManager;
            _pairingManager = pairingManager;
        }

        public Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId)
        {
            if (!_configService.Settings.EnableClipboardSync) return Task.CompletedTask;

            if (_pairingManager != null && _pairingManager.TryGetDevice(session.DeviceId, out var dev) && dev != null && !dev.EnableClipboardSync)
            {
                return Task.CompletedTask; // Clipboard sync disabled for this device
            }

            string content = rawBody.TryGetProperty("content", out var contentProp) ? contentProp.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(content)) return Task.CompletedTask;

            string hash = ComputeHash(content);

            lock (_syncLock)
            {
                if (string.Equals(_lastSyncedHash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.CompletedTask; // Echo or duplicate content
                }

                _lastSyncedHash = hash;
                _suppressNextClipboardEvent = true;
            }

            EventBus.Publish(new ClipboardReceivedEvent(session.DeviceId, content));
            EventBus.Publish(new LogMessageEvent("INFO", "CLIPBOARD", $"Received clipboard ({content.Length} chars) from {session.DeviceName}"));

            // Set Windows clipboard directly via native Win32 API (zero thread allocation)
            NativeMethods.TrySetClipboardText(content);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Called by the Win32 message window when WM_CLIPBOARDUPDATE (0x031D) is received.
        /// </summary>
        public void OnWindowsClipboardChanged()
        {
            if (!_configService.Settings.EnableClipboardSync) return;

            lock (_syncLock)
            {
                if (_suppressNextClipboardEvent)
                {
                    _suppressNextClipboardEvent = false;
                    return;
                }
            }

            // Read clipboard directly via Win32 native API without spawning an STA thread
            var s = _configService.Settings;
            string? currentText = NativeMethods.TryGetClipboardText(s.SharePasswords, s.MaxClipboardFileSizeMB);
            if (string.IsNullOrEmpty(currentText)) return;

            string hash = ComputeHash(currentText);

            lock (_syncLock)
            {
                if (string.Equals(_lastSyncedHash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    return; // Content hasn't changed
                }
                _lastSyncedHash = hash;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    EventBus.Publish(new LogMessageEvent("INFO", "CLIPBOARD", $"Local clipboard changed ({currentText.Length} chars). Syncing to phone..."));
                    await SendClipboardToEnabledPairedDevicesAsync(currentText);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ClipboardPlugin] Error in OnWindowsClipboardChanged: {ex.Message}");
                }
            });
        }

        public async Task BroadcastLocalClipboardAsync()
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "sync_clipboard" });
                return;
            }

            var s = _configService.Settings;
            string? currentText = NativeMethods.TryGetClipboardText(s.SharePasswords, s.MaxClipboardFileSizeMB);
            if (!string.IsNullOrEmpty(currentText))
            {
                lock (_syncLock)
                {
                    _lastSyncedHash = ComputeHash(currentText);
                }

                await SendClipboardToEnabledPairedDevicesAsync(currentText);
            }
        }

        private async Task SendClipboardToEnabledPairedDevicesAsync(string content)
        {
            var body = new ClipboardBody { Content = content };
            foreach (var session in _connectionManager.ActiveSessions)
            {
                if (!session.IsPaired) continue;
                if (_pairingManager != null && _pairingManager.TryGetDevice(session.DeviceId, out var dev) && dev != null && !dev.EnableClipboardSync)
                {
                    continue;
                }

                try
                {
                    await session.SendPacketAsync("kdeconnect.clipboard", body);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ClipboardPlugin] Error sending clipboard to {session.DeviceName}: {ex.Message}");
                }
            }
        }

        private static string ComputeHash(string text)
        {
            ReadOnlySpan<byte> charBytes = MemoryMarshal.AsBytes(text.AsSpan());
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(charBytes, hash);
            return Convert.ToHexString(hash);
        }

        public void Dispose()
        {
        }
    }
}

