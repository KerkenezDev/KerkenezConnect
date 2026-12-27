using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services
{
    /// <summary>
    /// Lightweight IPC & Shared State Coordinator between the headless background daemon
    /// and the on-demand UI subprocess via %APPDATA%\Kerkenez\connect\runtime_state.json
    /// and a local Named Pipe.
    /// </summary>
    public static class DaemonIpcService
    {
        public static bool IsUiSubprocess { get; set; }

        public static string PipeName => "KerkenezConnect_IPC_" + Environment.UserName;
        public static string StateEventName => @"Local\KerkenezConnect_StateUpdated_Event_" + Environment.UserName;
        public static string RuntimeStateFilePath => Path.Combine(ConfigService.AppDataFolder, "runtime_state.json");
        public static string UiRequestFilePath => Path.Combine(ConfigService.AppDataFolder, "ui_request.txt");
        public static string MentalExportRequestFilePath => Path.Combine(ConfigService.AppDataFolder, "mental_export_request.txt");
        public static string StagedNearbySendFilePath => Path.Combine(ConfigService.AppDataFolder, "staged_nearby_send.txt");

        private static CancellationTokenSource? _serverCts;
        private static EventWaitHandle? _stateUpdatedEvent;
        private static readonly object _writeLock = new();
        private static int _writePending;
        private static int _forceWritePending;
        private static int _pendingDelayMs = 200;

        public static void WriteStagedNearbySendPaths(IEnumerable<string> paths, string? filePathOverride = null)
        {
            try
            {
                string target = filePathOverride ?? StagedNearbySendFilePath;
                string? dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var clean = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
                string tmp = target + ".tmp";
                File.WriteAllLines(tmp, clean, Encoding.UTF8);
                File.Move(tmp, target, overwrite: true);
            }
            catch { }
        }

        public static List<string> ConsumeStagedNearbySendPaths(string? filePathOverride = null)
        {
            var result = new List<string>();
            try
            {
                string target = filePathOverride ?? StagedNearbySendFilePath;
                if (!File.Exists(target)) return result;

                string[] lines = File.ReadAllLines(target, Encoding.UTF8);
                try { File.Delete(target); } catch { }

                foreach (var line in lines)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        result.Add(line.Trim());
                    }
                }
            }
            catch { }
            return result;
        }

        public static void SendCommand(DaemonIpcCommand cmd)
        {
            _ = Task.Run(() => SendCommandCore(cmd));
        }

        public static bool SendCommandSync(DaemonIpcCommand cmd, int timeoutMs = 500)
        {
            return SendCommandCore(cmd, timeoutMs);
        }

        internal static bool SendCommandCore(DaemonIpcCommand cmd, int timeoutMs = 800, string? pipeNameOverride = null)
        {
            try
            {
                string targetPipe = string.IsNullOrWhiteSpace(pipeNameOverride) ? PipeName : pipeNameOverride;
                using var client = new NamedPipeClientStream(".", targetPipe, PipeDirection.Out, PipeOptions.Asynchronous);
                client.Connect(timeoutMs);
                string json = JsonSerializer.Serialize(cmd, ConnectJsonContext.Default.DaemonIpcCommand) + "\n";
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void StartDaemonServer(ConnectDaemonService daemon, Action onExitRequested)
        {
            StartDaemonServerInternal(daemon, onExitRequested, pipeNameOverride: null);
        }

        internal static void StartDaemonServerInternal(ConnectDaemonService daemon, Action onExitRequested, string? pipeNameOverride)
        {
            _serverCts = new CancellationTokenSource();
            if (string.IsNullOrWhiteSpace(pipeNameOverride))
            {
                try
                {
                    _stateUpdatedEvent = new EventWaitHandle(false, EventResetMode.AutoReset, StateEventName);
                }
                catch { }
            }

            // Subscribe to daemon state changes to keep runtime_state.json in sync
            EventBus.Subscribe<DeviceDiscoveredEvent>(_ => ScheduleWriteRuntimeState(daemon));
            EventBus.Subscribe<DeviceConnectedEvent>(_ => ScheduleWriteRuntimeState(daemon, forceEvenIfUiClosed: true));
            EventBus.Subscribe<DeviceDisconnectedEvent>(_ => ScheduleWriteRuntimeState(daemon, forceEvenIfUiClosed: true));
            EventBus.Subscribe<DevicePairingChangedEvent>(_ => ScheduleWriteRuntimeState(daemon));
            EventBus.Subscribe<DevicePairingRequestedEvent>(_ => ScheduleWriteRuntimeState(daemon));
            EventBus.Subscribe<BatteryStatusChangedEvent>(_ => ScheduleWriteRuntimeState(daemon));
            EventBus.Subscribe<NotificationReceivedEvent>(_ => ScheduleWriteRuntimeState(daemon));
            EventBus.Subscribe<SmsMessagesReceivedEvent>(_ => ScheduleWriteRuntimeState(daemon));
            EventBus.Subscribe<SmsSentResultEvent>(_ => ScheduleWriteRuntimeState(daemon));
            EventBus.Subscribe<ContactsUpdatedEvent>(_ => ScheduleWriteRuntimeState(daemon, forceEvenIfUiClosed: true, delayMs: 120));
            daemon.PairingManager.DeviceUpdated += _ => ScheduleWriteRuntimeState(daemon);
            daemon.ConfigService.SettingsChanged += () => ScheduleWriteRuntimeState(daemon);
            daemon.NearbyShareManager.StateChanged += _ => ScheduleWriteRuntimeState(daemon, forceEvenIfUiClosed: true);
            daemon.NearbyShareManager.PeersChanged += _ => ScheduleWriteRuntimeState(daemon);
            daemon.NearbyShareManager.TransferUpdated += t =>
            {
                bool terminal = t.Status is NearbyTransferStatus.Completed or NearbyTransferStatus.Declined or NearbyTransferStatus.Cancelled or NearbyTransferStatus.Failed or NearbyTransferStatus.PendingApproval;
                ScheduleWriteRuntimeState(daemon, forceEvenIfUiClosed: terminal, delayMs: terminal ? 100 : 500);
            };
            daemon.DisplayDaemonManager.StateChanged += () => ScheduleWriteRuntimeState(daemon, forceEvenIfUiClosed: true, delayMs: 120);

            if (string.IsNullOrWhiteSpace(pipeNameOverride) && IsUiProcessOpen())
            {
                WriteRuntimeStateNow(daemon);
            }

            string effectivePipe = string.IsNullOrWhiteSpace(pipeNameOverride) ? PipeName : pipeNameOverride;
            _ = Task.Run(() => PipeServerLoopAsync(daemon, onExitRequested, effectivePipe, _serverCts.Token));
        }

        public static void StopDaemonServer()
        {
            try
            {
                _serverCts?.Cancel();
                _stateUpdatedEvent?.Dispose();
                _stateUpdatedEvent = null;
            }
            catch { }
        }

        public static bool IsUiProcessOpen()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(@"Local\KerkenezConnect_ShowUI_Event_" + Environment.UserName, out var ev))
                {
                    ev.Dispose();
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static void ScheduleWriteRuntimeState(ConnectDaemonService daemon, bool forceEvenIfUiClosed = false, int delayMs = 200)
        {
            if (IsUiSubprocess) return;
            if (forceEvenIfUiClosed)
            {
                Interlocked.Exchange(ref _forceWritePending, 1);
            }
            else if (!IsUiProcessOpen())
            {
                return;
            }

            if (delayMs > Volatile.Read(ref _pendingDelayMs))
            {
                Volatile.Write(ref _pendingDelayMs, delayMs);
            }

            if (Interlocked.Exchange(ref _writePending, 1) == 1) return;

            _ = Task.Run(async () =>
            {
                int waitMs = Math.Clamp(Interlocked.Exchange(ref _pendingDelayMs, 200), 50, 2000);
                await Task.Delay(waitMs);
                Interlocked.Exchange(ref _writePending, 0);
                bool force = Interlocked.Exchange(ref _forceWritePending, 0) == 1;
                if (force || IsUiProcessOpen())
                {
                    WriteRuntimeStateNow(daemon);
                }
            });
        }

        public static void WriteRuntimeStateNow(ConnectDaemonService daemon)
        {
            if (IsUiSubprocess) return;

            try
            {
                var state = new DaemonRuntimeState
                {
                    UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    DaemonPid = Environment.ProcessId
                };

                foreach (var s in daemon.ConnectionManager.ActiveSessions)
                {
                    var addr = s.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                        ? s.RemoteEndPoint.Address.MapToIPv4()
                        : s.RemoteEndPoint.Address;

                    state.ActiveSessions.Add(new ConnectedSessionInfo
                    {
                        DeviceId = s.DeviceId,
                        DeviceName = s.DeviceName,
                        DeviceType = s.DeviceType,
                        CertificateFingerprint = s.CertificateFingerprint,
                        RemoteIp = addr.ToString(),
                        RemotePort = s.RemoteEndPoint.Port,
                        RemoteTcpPort = s.RemoteTcpPort,
                        IsPaired = s.IsPaired,
                        HasPendingIncomingPairRequest = s.HasPendingIncomingPairRequest,
                        PendingVerificationKey = s.PendingVerificationKey
                    });
                }

                state.ActiveNotifications.AddRange(daemon.NotificationPlugin.GetActiveNotifications());
                state.SmsConversations.AddRange(daemon.SmsPlugin.GetConversations());
                var contactsStatuses = daemon.ContactsPlugin.GetAllStatuses();
                if (contactsStatuses.Count > 0)
                {
                    state.ContactsStatuses = contactsStatuses;
                }

                foreach (var log in daemon.GetRecentLogs())
                {
                    state.RecentLogs.Add(new LogEntryDto
                    {
                        Level = log.Level,
                        Source = log.Source,
                        Message = log.Message,
                        Timestamp = DateTime.Now
                    });
                }

                var nearbyProviders = daemon.NearbyShareManager.GetProviderStatuses();
                if (nearbyProviders.Count > 0)
                {
                    state.NearbyProviders = nearbyProviders;
                }

                var nearbyPeers = daemon.NearbyShareManager.GetAllPeers();
                if (nearbyPeers.Count > 0)
                {
                    state.NearbyPeers = nearbyPeers;
                }

                var nearbyTransfers = daemon.NearbyShareManager.GetTransfers();
                if (nearbyTransfers.Count > 0)
                {
                    state.NearbyTransfers = nearbyTransfers;
                }

                state.DisplayDriverStatus = daemon.DisplayDaemonManager.GetDriverStatus();
                var displayDevices = daemon.DisplayDaemonManager.GetDevices();
                if (displayDevices.Count > 0)
                {
                    state.DisplayDevices = displayDevices;
                }
                state.DisplaySession = daemon.DisplayDaemonManager.GetSessionState();
                state.PendingDisplayPairRequest = daemon.DisplayDaemonManager.GetPendingPairRequest();

                string json = JsonSerializer.Serialize(state, ConnectJsonContext.Default.DaemonRuntimeState);

                lock (_writeLock)
                {
                    string dir = ConfigService.AppDataFolder;
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string tmpPath = RuntimeStateFilePath + ".tmp";
                    File.WriteAllText(tmpPath, json);
                    File.Move(tmpPath, RuntimeStateFilePath, overwrite: true);
                }

                try { _stateUpdatedEvent?.Set(); } catch { }
                if (!daemon.NearbyShareManager.HasActiveTransfers && !daemon.DisplayDaemonManager.HasActiveSession)
                {
                    NativeMethods.EmptyWorkingSetOnly();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DaemonIpcService] WriteRuntimeStateNow error: {ex.Message}");
            }
        }

        public static DaemonRuntimeState? ReadRuntimeState()
        {
            try
            {
                if (!File.Exists(RuntimeStateFilePath)) return null;
                for (int i = 0; i < 3; i++)
                {
                    try
                    {
                        string json = File.ReadAllText(RuntimeStateFilePath);
                        if (!string.IsNullOrWhiteSpace(json))
                        {
                            return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.DaemonRuntimeState);
                        }
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(15);
                    }
                }
            }
            catch { }
            return null;
        }

        private static async Task PipeServerLoopAsync(ConnectDaemonService daemon, Action onExitRequested, string pipeName, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct);

                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string? line = await reader.ReadLineAsync(ct);
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        var cmd = JsonSerializer.Deserialize(line, ConnectJsonContext.Default.DaemonIpcCommand);
                        if (cmd != null)
                        {
                            _ = Task.Run(() => ExecuteCommandOnDaemonAsync(daemon, cmd, onExitRequested));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DaemonIpcService] PipeServerLoop error: {ex.Message}");
                    await Task.Delay(100, ct);
                }
            }
        }

        private static async Task ExecuteCommandOnDaemonAsync(ConnectDaemonService daemon, DaemonIpcCommand cmd, Action onExitRequested)
        {
            try
            {
                var session = !string.IsNullOrWhiteSpace(cmd.DeviceId)
                    ? daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => string.Equals(s.DeviceId, cmd.DeviceId, StringComparison.OrdinalIgnoreCase))
                    : null;

                switch (cmd.Command)
                {
                    case "sync_state":
                        daemon.ConfigService.ReloadFromDisk();
                        daemon.PairingManager.ReloadFromDisk();
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "reload_config":
                        daemon.ConfigService.ReloadFromDisk();
                        daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        if (daemon.ConfigService.Settings.EnableSecondDisplayWatchers)
                        {
                            _ = daemon.DisplayDaemonManager.EnsureWatchersRunningAsync();
                        }
                        else if (!daemon.DisplayDaemonManager.HasActiveSession)
                        {
                            _ = daemon.DisplayDaemonManager.StopWatchersAsync();
                        }
                        if (IsUiProcessOpen())
                        {
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "reload_devices":
                        daemon.PairingManager.ReloadFromDisk();
                        daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        if (IsUiProcessOpen())
                        {
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "broadcast":
                        daemon.ProbeActiveAndOfflineDevicesNow();
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "connect_ip":
                        if (!string.IsNullOrWhiteSpace(cmd.TargetIp) && IPAddress.TryParse(cmd.TargetIp, out var ip))
                        {
                            daemon.ConfigService.ReloadFromDisk();
                            daemon.ProbeCustomDeviceEndpoint(ip, cmd.TargetPort > 0 ? cmd.TargetPort : 1716);
                        }
                        break;

                    case "pair_request":
                        if (session != null)
                        {
                            await session.RequestPairingAsync();
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "pair_accept":
                        if (session != null)
                        {
                            await session.AcceptPairingAsync();
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "pair_reject":
                        if (session != null)
                        {
                            await session.RejectPairingAsync();
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "unpair":
                        if (session != null)
                        {
                            await session.UnpairAsync();
                        }
                        else if (!string.IsNullOrWhiteSpace(cmd.DeviceId))
                        {
                            daemon.PairingManager.Unpair(cmd.DeviceId);
                        }
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "send_ping":
                        if (session != null)
                        {
                            await daemon.PingPlugin.SendPingAsync(session, cmd.Text ?? "Ping from Kerkenez Connect");
                        }
                        break;

                    case "sync_clipboard":
                        await daemon.ClipboardPlugin.BroadcastLocalClipboardAsync();
                        break;

                    case "request_notifs":
                        if (session != null)
                        {
                            await daemon.NotificationPlugin.RequestNotificationsAsync(session);
                        }
                        else
                        {
                            foreach (var s in daemon.ConnectionManager.ActiveSessions)
                            {
                                await daemon.NotificationPlugin.RequestNotificationsAsync(s);
                            }
                        }
                        break;

                    case "dismiss_notif":
                        if (session != null && !string.IsNullOrEmpty(cmd.ExtraId))
                        {
                            await daemon.NotificationPlugin.DismissNotificationAsync(session, cmd.ExtraId);
                        }
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "reply_notif":
                        if (session != null && !string.IsNullOrEmpty(cmd.ExtraId) && !string.IsNullOrEmpty(cmd.Text))
                        {
                            await daemon.NotificationPlugin.ReplyNotificationAsync(session, cmd.ExtraId, cmd.Text);
                        }
                        break;

                    case "clear_notifs":
                        daemon.NotificationPlugin.ClearAll();
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "request_sms_conversations":
                        if (session != null)
                        {
                            await daemon.SmsPlugin.RequestConversationsAsync(session);
                        }
                        else
                        {
                            foreach (var s in daemon.ConnectionManager.ActiveSessions)
                            {
                                await daemon.SmsPlugin.RequestConversationsAsync(s);
                            }
                        }
                        break;

                    case "request_sms_thread":
                        if (session != null && cmd.ThreadId != 0)
                        {
                            await daemon.SmsPlugin.RequestConversationHistoryAsync(session, cmd.ThreadId);
                        }
                        break;

                    case "send_sms":
                        if (session != null && !string.IsNullOrEmpty(cmd.ExtraId) && !string.IsNullOrEmpty(cmd.Text))
                        {
                            await daemon.SmsPlugin.SendSmsAsync(session, cmd.ExtraId, cmd.Text);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "request_contacts":
                        if (session != null)
                        {
                            _ = daemon.ContactsPlugin.SyncContactsAsync(session, forceFullSync: cmd.Flag == true);
                        }
                        else
                        {
                            foreach (var s in daemon.ConnectionManager.ActiveSessions.Where(s => s.IsPaired))
                            {
                                _ = daemon.ContactsPlugin.SyncContactsAsync(s, forceFullSync: cmd.Flag == true);
                            }
                        }
                        break;

                    case "clear_contacts":
                        if (!string.IsNullOrWhiteSpace(cmd.DeviceId))
                        {
                            daemon.ContactsPlugin.ClearDeviceContacts(cmd.DeviceId);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "send_file":
                        if (session != null && !string.IsNullOrEmpty(cmd.Text))
                        {
                            await daemon.FileTransferService.SendFileToDeviceAsync(
                                cmd.Text,
                                session,
                                (title, msg, icon) => NotificationService.ShowToast(title, msg, "Kerkenez Connect", icon));
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "show_toast":
                        if (!string.IsNullOrEmpty(cmd.ExtraId) && !string.IsNullOrEmpty(cmd.Text))
                        {
                            NotificationService.ShowToast(cmd.ExtraId, cmd.Text, "Kerkenez Connect");
                        }
                        break;

                    case "nearby_set_provider":
                        if (!string.IsNullOrWhiteSpace(cmd.ProtocolId))
                        {
                            var mode = Enum.TryParse<NearbyVisibilityMode>(cmd.Mode, ignoreCase: true, out var parsedMode)
                                ? parsedMode
                                : NearbyVisibilityMode.Off;
                            await daemon.NearbyShareManager.SetProviderModeAsync(cmd.ProtocolId, mode);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "nearby_scan":
                        await daemon.NearbyShareManager.TriggerScanAsync(cmd.ProtocolId);
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "nearby_send_files":
                        if (!string.IsNullOrWhiteSpace(cmd.ProtocolId) &&
                            !string.IsNullOrWhiteSpace(cmd.ExtraId) &&
                            cmd.FilePaths != null &&
                            cmd.FilePaths.Count > 0)
                        {
                            await daemon.NearbyShareManager.SendFilesAsync(cmd.ProtocolId, cmd.ExtraId, cmd.FilePaths);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "nearby_send_text":
                        if (!string.IsNullOrWhiteSpace(cmd.ProtocolId) &&
                            !string.IsNullOrWhiteSpace(cmd.ExtraId) &&
                            !string.IsNullOrEmpty(cmd.Text))
                        {
                            await daemon.NearbyShareManager.SendTextAsync(cmd.ProtocolId, cmd.ExtraId, cmd.Text);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "nearby_respond_transfer":
                        if (!string.IsNullOrWhiteSpace(cmd.ExtraId))
                        {
                            await daemon.NearbyShareManager.RespondToTransferAsync(cmd.ExtraId, cmd.Accepted ?? false, cmd.Pin);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "nearby_cancel_transfer":
                        if (!string.IsNullOrWhiteSpace(cmd.ExtraId))
                        {
                            await daemon.NearbyShareManager.CancelTransferAsync(cmd.ExtraId);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "display_connect":
                        if (!string.IsNullOrWhiteSpace(cmd.DeviceId))
                        {
                            await daemon.DisplayDaemonManager.ConnectAsync(cmd.DeviceId, cmd.Transport);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "display_disconnect":
                        await daemon.DisplayDaemonManager.DisconnectAsync(cmd.Text ?? DisplayErrorCodes.UserStopped);
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "display_pair_request":
                        if (!string.IsNullOrWhiteSpace(cmd.DeviceId))
                        {
                            var (ok, msg) = await daemon.DisplayDaemonManager.PairUsbDeviceAsync(cmd.DeviceId, cmd.Pin);
                            if (!ok)
                            {
                                EventBus.Publish(new LogMessageEvent("WARN", "DISPLAY", $"USB display pairing failed: {msg}"));
                            }
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "display_generate_qr":
                        daemon.DisplayDaemonManager.GenerateQrPairingSession();
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "display_pair_respond":
                        daemon.DisplayDaemonManager.RespondToPendingPairRequest(cmd.Accepted ?? false);
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "display_forget_device":
                        if (!string.IsNullOrWhiteSpace(cmd.DeviceId))
                        {
                            daemon.DisplayDaemonManager.TrustStore.RemoveDevice(cmd.DeviceId);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "display_set_device_options":
                        if (!string.IsNullOrWhiteSpace(cmd.DeviceId))
                        {
                            daemon.DisplayDaemonManager.TrustStore.UpdateDeviceOptions(cmd.DeviceId, cmd.Transport, cmd.Flag);
                            if (cmd.Flag == true)
                            {
                                await daemon.DisplayDaemonManager.StartWatchersIfEnabledAsync();
                            }
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "display_refresh_status":
                        await daemon.DisplayDaemonManager.TriggerDetectionScanAsync();
                        if (daemon.ConfigService.Settings.EnableSecondDisplayWatchers)
                        {
                            await daemon.DisplayDaemonManager.EnsureWatchersRunningAsync();
                        }
                        WriteRuntimeStateNow(daemon);
                        break;

                    case "display_set_topology":
                        if (!string.IsNullOrWhiteSpace(cmd.Mode))
                        {
                            daemon.DisplayDaemonManager.SetTopology(cmd.Mode);
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "display_install_apk":
                        if (!string.IsNullOrWhiteSpace(cmd.ExtraId) && !string.IsNullOrWhiteSpace(cmd.Text))
                        {
                            var (ok, output) = await Display.Transport.AdbClientProtocol.InstallApkAsync(cmd.ExtraId, cmd.Text);
                            EventBus.Publish(new LogMessageEvent(ok ? "INFO" : "ERROR", "DISPLAY", $"APK install: {output}"));
                            daemon.DisplayDaemonManager.NotifyUsbDeviceChanged();
                            WriteRuntimeStateNow(daemon);
                        }
                        break;

                    case "exit_daemon":
                        onExitRequested();
                        break;
                }

                if (!daemon.NearbyShareManager.HasActiveTransfers && !daemon.DisplayDaemonManager.HasActiveSession)
                {
                    NativeMethods.EmptyWorkingSetOnly();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DaemonIpcService] ExecuteCommand error: {ex.Message}");
            }
        }
    }
}
