using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Network;
using KerkenezConnect.Pairing;
using KerkenezConnect.Plugins;
using KerkenezConnect.Services.Display;
using KerkenezConnect.Services.Display.Broker;
using KerkenezConnect.Services.Display.Driver;
using KerkenezConnect.Services.NearbyShare;
using KerkenezConnect.Services.NearbyShare.LocalSend;
using KerkenezConnect.Services.NearbyShare.QuickShare;
using KerkenezConnect.Services.Rclone;

namespace KerkenezConnect.Services
{
    public class ConnectDaemonService : IDisposable
    {
        public ConfigService ConfigService { get; }
        public CertificateService CertificateService { get; }
        public PairingManager PairingManager { get; }
        public TcpConnectionManager ConnectionManager { get; }
        public UdpDiscoveryService DiscoveryService { get; }

        public BatteryPlugin BatteryPlugin { get; }
        public ClipboardPlugin ClipboardPlugin { get; }
        public PingPlugin PingPlugin { get; }
        public NotificationPlugin NotificationPlugin { get; }
        public ContactsStoreService ContactsStoreService { get; }
        public ContactsPlugin ContactsPlugin { get; }
        public SmsPlugin SmsPlugin { get; }
        public TelephonyPlugin TelephonyPlugin { get; }
        public FileTransferService FileTransferService { get; }
        public NearbyShareManager NearbyShareManager { get; }
        public DisplayDaemonManager DisplayDaemonManager { get; }
        public RcloneDaemonManager RcloneDaemonManager { get; }
        public bool IsUiSubprocess { get; }

        /// <summary>
        /// Centralized working-set trim gate shared across all daemon trim call sites.
        /// Skips trimming while Nearby Share, Second Display, or Rclone has active transfers/serves.
        /// </summary>
        public bool ShouldSkipWorkingSetTrim =>
            NearbyShareManager.HasActiveTransfers ||
            DisplayDaemonManager.HasActiveSession ||
            RcloneDaemonManager.HasActiveWorkload;

        public void TryEmptyWorkingSetIfIdle()
        {
            if (!ShouldSkipWorkingSetTrim)
            {
                NativeMethods.EmptyWorkingSetOnly();
            }
        }

        private readonly Dictionary<string, IPlugin> _packetTypeToPlugin = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _logFilePath;
        private readonly object _logLock = new();
        private readonly Queue<LogMessageEvent> _recentLogs = new(MaxLogHistory);
        private const int MaxLogHistory = 200;
        private int _logWriteCounter;
        private CancellationTokenSource? _reconnectCts;
        private Task? _reconnectLoopTask;
        private bool _disposed;

        public ConnectDaemonService(ConfigService? configService = null, bool isUiSubprocess = false)
        {
            IsUiSubprocess = isUiSubprocess;
            ConfigService = configService ?? new ConfigService();
            _logFilePath = System.IO.Path.Combine(ConfigService.AppDataFolder, "connect.log");

            CertificateService = new CertificateService(ConfigService.CertificateFolder);
            PairingManager = new PairingManager(ConfigService, CertificateService);
            ConnectionManager = new TcpConnectionManager(ConfigService, CertificateService, PairingManager);
            DiscoveryService = new UdpDiscoveryService(ConfigService, PairingManager);
            FileTransferService = new FileTransferService(CertificateService, ConfigService);
            NearbyShareManager = new NearbyShareManager(ConfigService, isUiSubprocess);
            DisplayDaemonManager = new DisplayDaemonManager(ConfigService, CertificateService, isUiSubprocess);
            RcloneDaemonManager = new RcloneDaemonManager(ConfigService, CertificateService, isUiSubprocess);
            if (!isUiSubprocess)
            {
                WireDisplayDriverHooks();
                NearbyShareManager.RegisterProvider(new QuickShareProvider(ConfigService, ResolveKnownDeviceNameByIp));
                NearbyShareManager.RegisterProvider(new LocalSendProvider(ConfigService, CertificateService));
            }

            // Plugins
            BatteryPlugin = new BatteryPlugin(ConfigService, PairingManager, ConnectionManager);
            ClipboardPlugin = new ClipboardPlugin(ConfigService, ConnectionManager, PairingManager);
            PingPlugin = new PingPlugin();
            NotificationPlugin = new NotificationPlugin(ConfigService, PairingManager);
            ContactsStoreService = new ContactsStoreService();
            ContactsPlugin = new ContactsPlugin(ContactsStoreService);
            SmsPlugin = new SmsPlugin(ConfigService, ContactsPlugin.ResolveDisplayName);
            TelephonyPlugin = new TelephonyPlugin(ConfigService, PairingManager, ContactsPlugin.ResolveDisplayName);
            ContactsPlugin.OnContactsSynced = deviceId => SmsPlugin.RefreshContactNames(deviceId);

            RegisterPlugin(BatteryPlugin);
            RegisterPlugin(ClipboardPlugin);
            RegisterPlugin(PingPlugin);
            RegisterPlugin(NotificationPlugin);
            RegisterPlugin(ContactsPlugin);
            RegisterPlugin(SmsPlugin);
            RegisterPlugin(TelephonyPlugin);

            if (!IsUiSubprocess)
            {
                DiscoveryService.HasActiveSessionForIp = ConnectionManager.HasActiveSessionForIp;
                DiscoveryService.HasActiveSessionForEndpoint = ConnectionManager.HasActiveSessionForEndpoint;
                DiscoveryService.AreAllKnownDevicesConnected = CheckAllKnownDevicesConnected;

                // Persistent file logging & bounded in-memory log history
                EventBus.Subscribe<LogMessageEvent>(OnLogMessageToFile);

                // Wire discovery to connection manager
                DiscoveryService.RemoteIdentityDiscovered += (identity, endpoint) =>
                {
                    if (PairingManager.IsSelf(identity.DeviceId, identity.DeviceName)) return;
                    PairingManager.RegisterOrUpdateDiscoveredDevice(
                        identity.DeviceId,
                        identity.DeviceName,
                        identity.DeviceType,
                        "",
                        endpoint.Address.ToString(),
                        identity.TcpPort);
                    ConnectionManager.HandleDiscoveredDevice(identity, endpoint);
                };

                // Wire sessions to plugins
                ConnectionManager.SessionStarted += OnSessionStarted;

                // Wire pairing changes to sync notifications and SMS
                EventBus.Subscribe<DevicePairingChangedEvent>(OnDevicePairingChanged);
            }
        }

        public void SyncFromRuntimeState()
        {
            if (!IsUiSubprocess || _disposed) return;

            try
            {
                ConfigService.ReloadFromDisk();
                PairingManager.ReloadFromDisk();
                var state = DaemonIpcService.ReadRuntimeState();
                if (state == null) return;

                ConnectionManager.SyncProxySessions(state.ActiveSessions);
                NotificationPlugin.ImportNotifications(state.ActiveNotifications);
                SmsPlugin.ImportConversations(state.SmsConversations);
                var changedContacts = ContactsPlugin.ImportStatuses(state.ContactsStatuses);
                NearbyShareManager.ImportSnapshot(state.NearbyProviders, state.NearbyPeers, state.NearbyTransfers);
                DisplayDaemonManager.ImportSnapshot(state.DisplayDriverStatus, state.DisplayDevices, state.DisplaySession, state.PendingDisplayPairRequest);
                RcloneDaemonManager.ImportSnapshot(state.RcloneSummary);

                lock (_logLock)
                {
                    _recentLogs.Clear();
                    if (state.RecentLogs != null)
                    {
                        foreach (var l in state.RecentLogs)
                        {
                            if (l != null)
                            {
                                _recentLogs.Enqueue(new LogMessageEvent(l.Level, l.Source, l.Message));
                            }
                        }
                    }
                }

                // Publish refresh events so open UI tabs update immediately
                EventBus.Publish(new DeviceConnectedEvent("", "", "", false));
                EventBus.Publish(new NotificationReceivedEvent("", "", "", "", "", false));
                EventBus.Publish(new SmsMessagesReceivedEvent("", new List<Models.SmsMessageItem>()));
                foreach (var cs in changedContacts)
                {
                    EventBus.Publish(new ContactsUpdatedEvent(cs.DeviceId, cs.ContactCount, cs.IsSyncing, cs.LastSyncedUnixMs, cs.LastError));
                }
                EventBus.Publish(new RcloneStateUpdatedEvent());
                EventBus.Publish(new NearbyShareUpdatedEvent());
                EventBus.Publish(new DisplayStateUpdatedEvent());
            }
            catch { }
        }

        public List<LogMessageEvent> GetRecentLogs()
        {
            lock (_logLock)
            {
                return new List<LogMessageEvent>(_recentLogs);
            }
        }

        public void ProbeCustomDeviceEndpoint(IPAddress targetIp, int targetPort = 1716)
        {
            if (_disposed) return;
            if (IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new Models.DaemonIpcCommand
                {
                    Command = "connect_ip",
                    TargetIp = targetIp.ToString(),
                    TargetPort = targetPort > 0 ? targetPort : 1716
                });
                return;
            }
            int udpPort = ConfigService.Settings.UdpPort > 0 ? ConfigService.Settings.UdpPort : 1716;
            int tcpPort = targetPort > 0 ? targetPort : (ConfigService.Settings.TcpPort > 0 ? ConfigService.Settings.TcpPort : 1716);

            _ = Task.Run(async () =>
            {
                DiscoveryService.SendIdentityToIp(targetIp, targetPort > 0 ? targetPort : udpPort);
                if (targetPort != udpPort)
                {
                    DiscoveryService.SendIdentityToIp(targetIp, udpPort);
                }
                await Task.Delay(400);
                if (!ConnectionManager.HasActiveSessionForEndpoint(targetIp, tcpPort))
                {
                    await ConnectionManager.ConnectToDeviceByIpAsync(targetIp, tcpPort);
                }
            });
        }

        private bool CheckAllKnownDevicesConnected()
        {
            var activeSessions = ConnectionManager.ActiveSessions;
            if (activeSessions.Count == 0) return false;

            var paired = PairingManager.PairedDevices;
            foreach (var p in paired)
            {
                bool connected = false;
                foreach (var s in activeSessions)
                {
                    if (string.Equals(s.DeviceId, p.DeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        connected = true;
                        break;
                    }
                }
                if (!connected) return false;
            }

            var customList = ConfigService.Settings.CustomDevices;
            if (customList != null && customList.Count > 0)
            {
                int defaultPort = ConfigService.Settings.TcpPort > 0 ? ConfigService.Settings.TcpPort : 1716;
                foreach (var entry in customList)
                {
                    if (ConfigService.TryParseCustomEndpoint(entry, defaultPort, out var ip, out int port) &&
                        !UdpDiscoveryService.IsLocalEndpoint(ip) &&
                        !ConnectionManager.HasActiveSessionForEndpoint(ip, port))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private List<(IPAddress Ip, int Port)> GetOfflineTargetEndpoints()
        {
            var targets = new List<(IPAddress Ip, int Port)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int defaultTcpPort = ConfigService.Settings.TcpPort > 0 ? ConfigService.Settings.TcpPort : 1716;

            var customList = ConfigService.Settings.CustomDevices;
            if (customList != null)
            {
                foreach (var entry in customList.ToArray())
                {
                    if (ConfigService.TryParseCustomEndpoint(entry, defaultTcpPort, out var ip, out int port) &&
                        !UdpDiscoveryService.IsLocalEndpoint(ip) &&
                        !ConnectionManager.HasActiveSessionForEndpoint(ip, port))
                    {
                        string key = $"{ip}:{port}";
                        if (seen.Add(key))
                        {
                            targets.Add((ip, port));
                        }
                    }
                }
            }

            var activeDeviceIds = new HashSet<string>(
                ConnectionManager.ActiveSessions.Select(s => s.DeviceId),
                StringComparer.OrdinalIgnoreCase);

            foreach (var p in PairingManager.PairedDevices)
            {
                if (activeDeviceIds.Contains(p.DeviceId)) continue;
                if (string.IsNullOrWhiteSpace(p.LastKnownIp)) continue;
                if (!IPAddress.TryParse(p.LastKnownIp, out var knownIp) || UdpDiscoveryService.IsLocalEndpoint(knownIp)) continue;

                int knownPort = p.LastKnownTcpPort > 0 ? p.LastKnownTcpPort : defaultTcpPort;
                if (!ConnectionManager.HasActiveSessionForEndpoint(knownIp, knownPort))
                {
                    string key = $"{knownIp}:{knownPort}";
                    if (seen.Add(key))
                    {
                        targets.Add((knownIp, knownPort));
                    }
                }
            }

            return targets;
        }

        private async Task OfflineReconnectLoopAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(3000, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            int tick = 0;
            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    tick++;
                    var offlineTargets = GetOfflineTargetEndpoints();
                    if (offlineTargets.Count > 0)
                    {
                        int udpPort = ConfigService.Settings.UdpPort > 0 ? ConfigService.Settings.UdpPort : 1716;
                        foreach (var (ip, port) in offlineTargets)
                        {
                            if (ct.IsCancellationRequested) break;
                            DiscoveryService.SendDirectIdentitySilently(ip, port);
                            if (port != udpPort)
                            {
                                DiscoveryService.SendDirectIdentitySilently(ip, udpPort);
                            }
                        }

                        // Every 2nd tick (~8s), fallback to direct TCP dial if inbound connection didn't arrive
                        if (tick % 2 == 0)
                        {
                            await Task.Delay(500, ct);
                            foreach (var (ip, port) in offlineTargets)
                            {
                                if (ct.IsCancellationRequested) break;
                                if (!ConnectionManager.HasActiveSessionForEndpoint(ip, port))
                                {
                                    _ = ConnectionManager.ConnectToDeviceByIpAsync(ip, port);
                                }
                            }
                        }
                    }

                    await Task.Delay(4000, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[DAEMON] OfflineReconnectLoop error: {ex.Message}");
                }
            }
        }

        public void ProbeActiveAndOfflineDevicesNow()
        {
            if (_disposed || IsUiSubprocess) return;

            DiscoveryService.BroadcastIdentity();

            // Silent TCP write health check on active paired sessions to flush any half-open dead sockets immediately
            foreach (var session in ConnectionManager.ActiveSessions.ToArray())
            {
                if (session.IsPaired)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await BatteryPlugin.RequestBatteryStatusAsync(session);
                        }
                        catch { }
                    });
                }
            }

            var offlineTargets = GetOfflineTargetEndpoints();
            if (offlineTargets.Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    int udpPort = ConfigService.Settings.UdpPort > 0 ? ConfigService.Settings.UdpPort : 1716;
                    foreach (var (ip, port) in offlineTargets)
                    {
                        DiscoveryService.SendDirectIdentitySilently(ip, port);
                        if (port != udpPort)
                        {
                            DiscoveryService.SendDirectIdentitySilently(ip, udpPort);
                        }
                    }
                    await Task.Delay(400);
                    foreach (var (ip, port) in offlineTargets)
                    {
                        if (!ConnectionManager.HasActiveSessionForEndpoint(ip, port))
                        {
                            await ConnectionManager.ConnectToDeviceByIpAsync(ip, port);
                        }
                    }
                });
            }
        }

        private void WireDisplayDriverHooks()
        {
            DisplayDaemonManager.ProbeDriverStatusFunc = () => VddInstallerService.ProbeStatus();
            DisplayDaemonManager.SetTopologyFunc = VirtualDisplayConfigurator.SetTopology;

            DisplayDaemonManager.EnableDriverAsync = async (session, workerPid, ct) =>
            {
                var resp = await DisplayBrokerClient.SendAsync(new Models.DisplayBrokerRequest
                {
                    Command = "EnableDisplay",
                    Width = session.Width,
                    Height = session.Height,
                    RefreshHz = session.RefreshHz,
                    FallbackRefreshHz = session.FallbackRefreshHz,
                    EnableHdr = false,
                    HardwareCursor = false,
                    WorkerPid = workerPid,
                    DaemonPid = Environment.ProcessId
                }, timeoutMs: 8000, ct: ct).ConfigureAwait(false);

                if (!resp.Ok)
                {
                    return (false, null, resp.Message ?? "Failed to enable MttVDD.");
                }

                string? gdiName = await VirtualDisplayConfigurator.WaitForVirtualDisplayAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(gdiName))
                {
                    await DisplayBrokerClient.SendAsync(new Models.DisplayBrokerRequest { Command = "DisableDisplay" }, 3000, CancellationToken.None).ConfigureAwait(false);
                    return (false, null, "Virtual display adapter enabled, but Windows did not attach a display within 5 seconds.");
                }

                VirtualDisplayConfigurator.ApplyExactDisplayMode(gdiName, session.Width, session.Height, session.RefreshHz);

                int? savedScale = DisplayDaemonManager.TrustStore.GetSavedDpiScale(session.DeviceId, session.Width, session.Height);
                int? currentWinScale = VirtualDisplayConfigurator.TryGetDpiScalePercent(gdiName);
                int? scaleToApply = VirtualDisplayConfigurator.SelectInitialDpiScale(
                    savedScale,
                    session.DpiScalePercent,
                    session.DpiScaleExplicit,
                    currentWinScale);

                if (scaleToApply.HasValue)
                {
                    VirtualDisplayConfigurator.ApplyDpiScale(gdiName, scaleToApply.Value);
                }

                int? effectiveScale = VirtualDisplayConfigurator.TryGetDpiScalePercent(gdiName) ?? scaleToApply ?? currentWinScale;
                if (!savedScale.HasValue && effectiveScale is >= 100)
                {
                    DisplayDaemonManager.TrustStore.UpdateSavedDpiScale(session.DeviceId, session.Width, session.Height, effectiveScale.Value);
                }

                return (true, gdiName, null);
            };

            DisplayDaemonManager.DisableDriverAsync = async ct =>
            {
                try
                {
                    await DisplayBrokerClient.SendAsync(new Models.DisplayBrokerRequest { Command = "DisableDisplay" }, 4000, ct).ConfigureAwait(false);
                }
                catch { }
            };
        }

        private async Task CleanupOrphanVirtualDisplayIfNeededAsync()
        {
            try
            {
                var status = VddInstallerService.ProbeStatus();
                bool hasOrphanAdapter = status.IsAdapterEnabled || !string.IsNullOrWhiteSpace(VirtualDisplayConfigurator.FindMttVddGdiDeviceName());
                if (status.IsInstalled && !status.HasExternalVddConflict && !DisplayDaemonManager.HasActiveSession && hasOrphanAdapter)
                {
                    EventBus.Publish(new LogMessageEvent("INFO", "DISPLAY", "Detected orphaned virtual display at startup; disabling MttVDD..."));
                    var resp = await DisplayBrokerClient.SendAsync(new Models.DisplayBrokerRequest { Command = "DisableDisplay" }, 5000).ConfigureAwait(false);
                    var refreshed = DisplayDaemonManager.RefreshDriverStatus();
                    if (!resp.Ok || refreshed.IsAdapterEnabled)
                    {
                        EventBus.Publish(new LogMessageEvent("WARN", "DISPLAY",
                            $"Orphaned virtual display disable returned Ok={resp.Ok}, Enabled={refreshed.IsAdapterEnabled}, Error={resp.Message}, BrokerVersion={refreshed.BrokerVersion}, Outdated={refreshed.IsBrokerOutdated}"));
                        if (refreshed.IsBrokerOutdated)
                        {
                            EventBus.Publish(new LogMessageEvent("WARN", "DISPLAY",
                                "Installed KerkenezDisplayBroker service is outdated. Open Second Display -> Driver menu -> Update Display Broker (Admin) to update it."));
                        }
                    }
                    else
                    {
                        EventBus.Publish(new LogMessageEvent("INFO", "DISPLAY", "Orphaned virtual display disabled cleanly."));
                    }
                }
            }
            catch { }
        }

        private void RegisterPlugin(IPlugin plugin)
        {
            foreach (var packetType in plugin.SupportedPacketTypes)
            {
                _packetTypeToPlugin[packetType] = plugin;
            }
        }

        public void Start()
        {
            if (IsUiSubprocess)
            {
                CertificateService.InitializeOrLoad(ConfigService.Settings.DeviceId);
                SyncFromRuntimeState();
                return;
            }

            EventBus.Publish(new LogMessageEvent("INFO", "DAEMON", "Starting KerkenezConnect daemon..."));

            // 1. Initialize or generate 2048-bit RSA certificate
            CertificateService.InitializeOrLoad(ConfigService.Settings.DeviceId);
            EventBus.Publish(new LogMessageEvent("INFO", "CERT", $"Device Certificate SHA-256: {CertificateService.CertificateSha256Fingerprint}"));

            // 2. Start TCP Listener
            ConnectionManager.Start();

            // 3. Start UDP Discovery
            DiscoveryService.Start();

            // 4. Start targeted offline reconnect loop
            _reconnectCts = new CancellationTokenSource();
            _reconnectLoopTask = Task.Run(() => OfflineReconnectLoopAsync(_reconnectCts.Token));

            // 5. Start any configured Nearby Share providers (all Off by default — zero overhead)
            if (ConfigService.Settings.LocalSendStartEnabled || ConfigService.Settings.QuickShareStartEnabled)
            {
                _ = NearbyShareManager.StartConfiguredProvidersAsync();
            }

            // 5a. Warm compact contacts phone-lookup indexes from DPAPI cache (drops full entries immediately)
            ContactsPlugin.WarmupIndexesFromDisk(PairingManager.PairedDevices.Select(d => d.DeviceId));

            // 5b. Defensive orphan check & Second Display watchers (auto-starts only when driver installed & paired device or watchers enabled)
            _ = Task.Run(CleanupOrphanVirtualDisplayIfNeededAsync);
            _ = DisplayDaemonManager.StartWatchersIfEnabledAsync();

            // 5c. LAN Share (Rclone) — strictly dormant unless installed & Auto-Discover enabled
            _ = RcloneDaemonManager.StartIfAutoDiscoverEnabledAsync();

            // 6. Memory cleanup
            if (!ShouldSkipWorkingSetTrim)
            {
                NativeMethods.TrimWorkingSet(compactHeap: true);
            }
            TryEmptyWorkingSetIfIdle();

            EventBus.Publish(new LogMessageEvent("INFO", "DAEMON", "KerkenezConnect daemon is running and ready."));
        }

        private void OnSessionStarted(DeviceSession session)
        {
            session.PacketReceived += OnSessionPacketReceived;

            // If paired, immediately request battery status, notifications, and SMS conversations
            if (session.IsPaired)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(400);
                    await BatteryPlugin.RequestBatteryStatusAsync(session);
                    await NotificationPlugin.RequestNotificationsAsync(session);
                    await SmsPlugin.RequestConversationsAsync(session);
                    await Task.Delay(1100);
                    bool contactsEnabled = !PairingManager.TryGetDevice(session.DeviceId, out var dev) || (dev?.EnableContactsSync ?? true);
                    if (contactsEnabled)
                    {
                        await ContactsPlugin.SyncContactsAsync(session);
                    }
                    await Task.Delay(1400);
                    if (!ShouldSkipWorkingSetTrim) NativeMethods.TrimWorkingSet(compactHeap: true);
                    await Task.Delay(250);
                    TryEmptyWorkingSetIfIdle();
                });
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    if (!ShouldSkipWorkingSetTrim) NativeMethods.TrimWorkingSet(compactHeap: true);
                    await Task.Delay(250);
                    TryEmptyWorkingSetIfIdle();
                });
            }
        }

        private void OnDevicePairingChanged(DevicePairingChangedEvent e)
        {
            if (e.IsPaired)
            {
                var session = ConnectionManager.ActiveSessions.FirstOrDefault(s => string.Equals(s.DeviceId, e.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (session != null)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(300);
                        await BatteryPlugin.RequestBatteryStatusAsync(session);
                        await NotificationPlugin.RequestNotificationsAsync(session);
                        await SmsPlugin.RequestConversationsAsync(session);
                        await Task.Delay(1200);
                        bool contactsEnabled = !PairingManager.TryGetDevice(session.DeviceId, out var dev) || (dev?.EnableContactsSync ?? true);
                        if (contactsEnabled)
                        {
                            await ContactsPlugin.SyncContactsAsync(session);
                        }
                    });
                }
            }
            else if (!string.IsNullOrWhiteSpace(e.DeviceId))
            {
                ContactsPlugin.ClearDeviceContacts(e.DeviceId);
            }
        }

        private void OnSessionPacketReceived(DeviceSession session, string packetType, JsonElement body, long packetId, long? payloadSize, int? payloadPort)
        {
            if (string.Equals(packetType, "kdeconnect.share.request", StringComparison.OrdinalIgnoreCase))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await FileTransferService.HandleIncomingShareRequestAsync(session, body, payloadSize, payloadPort);
                    }
                    catch (Exception ex)
                    {
                        EventBus.Publish(new LogMessageEvent("ERROR", "SHARE", $"[✗] Error handling incoming share from {session.DeviceName}: {ex.Message}"));
                    }
                });
                return;
            }

            if (_packetTypeToPlugin.TryGetValue(packetType, out var plugin))
            {
                try
                {
                    _ = plugin.HandlePacketAsync(session, packetType, body, packetId);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Daemon] Plugin {plugin.PluginId} error: {ex.Message}");
                }
            }
        }

        public void NotifyWindowsClipboardChanged()
        {
            ClipboardPlugin.OnWindowsClipboardChanged();
        }

        private void OnLogMessageToFile(LogMessageEvent e)
        {
            try
            {
                lock (_logLock)
                {
                    if (_recentLogs.Count >= MaxLogHistory)
                    {
                        _recentLogs.Dequeue();
                    }
                    _recentLogs.Enqueue(e);

                    // Skip disk I/O for high-frequency DEBUG packet traces
                    if (string.Equals(e.Level, "DEBUG", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    // Check log rotation only once every 100 writes to avoid FileInfo allocations on every log
                    if (++_logWriteCounter >= 100)
                    {
                        _logWriteCounter = 0;
                        var fileInfo = new System.IO.FileInfo(_logFilePath);
                        if (fileInfo.Exists && fileInfo.Length > 2 * 1024 * 1024)
                        {
                            string oldLog = _logFilePath + ".old";
                            try
                            {
                                if (System.IO.File.Exists(oldLog)) System.IO.File.Delete(oldLog);
                                System.IO.File.Move(_logFilePath, oldLog);
                            }
                            catch { }
                        }
                    }

                    string logEntry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{e.Level}] [{e.Source}] {e.Message}\r\n";
                    System.IO.File.AppendAllText(_logFilePath, logEntry);
                }
            }
            catch { }
        }

        private string? ResolveKnownDeviceNameByIp(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return null;

            try
            {
                var pairedMatch = PairingManager.GetAllDevices()
                    .Where(d => !string.IsNullOrWhiteSpace(d.DeviceName) &&
                                string.Equals(d.LastKnownIp, ip, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(d => d.IsPaired)
                    .ThenByDescending(d => d.LastSeen)
                    .FirstOrDefault();
                if (pairedMatch != null) return pairedMatch.DeviceName;
            }
            catch
            {
            }

            try
            {
                if (NearbyShareManager.TryGetProvider("localsend", out var localSend) && localSend != null)
                {
                    var lsPeer = localSend.GetPeers()
                        .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.DisplayName) &&
                                             string.Equals(p.IpAddress, ip, StringComparison.OrdinalIgnoreCase));
                    if (lsPeer != null) return lsPeer.DisplayName;
                }
            }
            catch
            {
            }

            return null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (!IsUiSubprocess)
            {
                EventBus.Unsubscribe<LogMessageEvent>(OnLogMessageToFile);
                EventBus.Unsubscribe<DevicePairingChangedEvent>(OnDevicePairingChanged);
            }

            try { _reconnectCts?.Cancel(); } catch { }
            try { _reconnectCts?.Dispose(); } catch { }

            if (!IsUiSubprocess && DisplayDaemonManager.HasActiveSession)
            {
                try
                {
                    DisplayDaemonManager.DisconnectAsync(Models.DisplayErrorCodes.UserStopped).Wait(2500);
                }
                catch { }
            }

            DiscoveryService.Dispose();
            ConnectionManager.Dispose();
            NearbyShareManager.Dispose();
            DisplayDaemonManager.Dispose();
            RcloneDaemonManager.Dispose();
            BatteryPlugin.Dispose();
            ClipboardPlugin.Dispose();
            PingPlugin.Dispose();
            NotificationPlugin.Dispose();
            ContactsPlugin.Dispose();
            SmsPlugin.Dispose();
            TelephonyPlugin.Dispose();
        }
    }
}
