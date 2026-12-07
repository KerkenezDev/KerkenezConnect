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

        private static CancellationTokenSource? _serverCts;
        private static EventWaitHandle? _stateUpdatedEvent;
        private static readonly object _writeLock = new();
        private static int _writePending;
        private static int _forceWritePending;

        public static void SendCommand(DaemonIpcCommand cmd)
        {
            _ = Task.Run(() => SendCommandCore(cmd));
        }

        public static bool SendCommandSync(DaemonIpcCommand cmd, int timeoutMs = 500)
        {
            return SendCommandCore(cmd, timeoutMs);
        }

        private static bool SendCommandCore(DaemonIpcCommand cmd, int timeoutMs = 800)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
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
            _serverCts = new CancellationTokenSource();
            try
            {
                _stateUpdatedEvent = new EventWaitHandle(false, EventResetMode.AutoReset, StateEventName);
            }
            catch { }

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
            daemon.PairingManager.DeviceUpdated += _ => ScheduleWriteRuntimeState(daemon);
            daemon.ConfigService.SettingsChanged += () => ScheduleWriteRuntimeState(daemon);

            if (IsUiProcessOpen())
            {
                WriteRuntimeStateNow(daemon);
            }

            _ = Task.Run(() => PipeServerLoopAsync(daemon, onExitRequested, _serverCts.Token));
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

        public static void ScheduleWriteRuntimeState(ConnectDaemonService daemon, bool forceEvenIfUiClosed = false)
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

            if (Interlocked.Exchange(ref _writePending, 1) == 1) return;

            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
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
                NativeMethods.EmptyWorkingSetOnly();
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

        private static async Task PipeServerLoopAsync(ConnectDaemonService daemon, Action onExitRequested, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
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

                    case "exit_daemon":
                        onExitRequested();
                        break;
                }

                NativeMethods.EmptyWorkingSetOnly();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DaemonIpcService] ExecuteCommand error: {ex.Message}");
            }
        }
    }
}
