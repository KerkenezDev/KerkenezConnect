using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.UI.Dialogs;

namespace KerkenezConnect.UI
{
    /// <summary>
    /// Hosts the on-demand WinForms UI in a separate subprocess (--ui).
    /// Isolated via NoInlining so the background daemon process (--daemon) never loads
    /// System.Windows.Forms or System.Drawing assemblies into memory.
    /// Terminates completely when the UI window closes, returning 100% of UI memory to the OS.
    /// </summary>
    public static class UiSubprocessHost
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Run(string[] args)
        {
            DaemonIpcService.IsUiSubprocess = true;

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

            SidebarTab? initialTab = null;
            string? deviceSettingsId = null;
            string? pairingDeviceId = null;
            string? displayPairDeviceId = null;
            bool nearbySend = false;
            string? nearbyTransferId = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--tab", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    initialTab = ParseSidebarTab(args[i + 1]);
                    i++;
                }
                else if (string.Equals(args[i], "--device-settings", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    deviceSettingsId = args[i + 1].Trim('"');
                    i++;
                }
                else if (string.Equals(args[i], "--pairing", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    pairingDeviceId = args[i + 1].Trim('"');
                    i++;
                }
                else if (string.Equals(args[i], "--display-pair", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    displayPairDeviceId = args[i + 1].Trim('"');
                    i++;
                }
                else if (string.Equals(args[i], "--nearby-send", StringComparison.OrdinalIgnoreCase))
                {
                    nearbySend = true;
                }
                else if (string.Equals(args[i], "--nearby-transfer", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    nearbyTransferId = args[i + 1].Trim('"');
                    i++;
                }
            }

            ConsumeUiRequestFile(ref initialTab, ref deviceSettingsId, ref pairingDeviceId, ref nearbySend, ref nearbyTransferId);

            using var daemon = new ConnectDaemonService(isUiSubprocess: true);
            DaemonIpcService.SendCommandSync(new DaemonIpcCommand { Command = "sync_state" }, 350);
            daemon.Start();

            // Standalone modal dialog mode: Device Settings from tray menu
            if (!string.IsNullOrWhiteSpace(deviceSettingsId) && !initialTab.HasValue && !nearbySend)
            {
                if (daemon.PairingManager.TryGetDevice(deviceSettingsId, out var dev) && dev != null)
                {
                    using var dlg = new DeviceSettingsDialog(dev, daemon);
                    dlg.ShowDialog();
                }
                return;
            }

            // Standalone modal dialog mode: Incoming Pairing Request when MainForm is not open
            if (!string.IsNullOrWhiteSpace(pairingDeviceId) && !initialTab.HasValue && !nearbySend)
            {
                var session = daemon.ConnectionManager.ActiveSessions
                    .FirstOrDefault(s => string.Equals(s.DeviceId, pairingDeviceId, StringComparison.OrdinalIgnoreCase));
                if (session != null)
                {
                    using var dlg = new PairingRequestDialog(
                        session,
                        session.DeviceName,
                        session.DeviceType,
                        session.PendingVerificationKey ?? "------");
                    dlg.ShowDialog();
                }
                return;
            }

            // Standalone modal dialog mode: Display Pairing Request when MainForm is not open
            if (!string.IsNullOrWhiteSpace(displayPairDeviceId) && !initialTab.HasValue && !nearbySend)
            {
                var pending = daemon.DisplayDaemonManager.GetPendingPairRequest();
                using var dlg = new DisplayPairDialog(daemon, pending);
                dlg.ShowDialog();
                return;
            }

            // Standalone incoming/PIN Nearby Share modal dialog when MainForm is not open
            if (!string.IsNullOrWhiteSpace(nearbyTransferId) && !initialTab.HasValue && !nearbySend)
            {
                if (!daemon.NearbyShareManager.TryGetTransfer(nearbyTransferId, out var transfer) || transfer == null)
                {
                    DaemonIpcService.SendCommandSync(new DaemonIpcCommand { Command = "sync_state" }, 350);
                    Thread.Sleep(150);
                    daemon.SyncFromRuntimeState();
                    daemon.NearbyShareManager.TryGetTransfer(nearbyTransferId, out transfer);
                }

                if (transfer != null && transfer.Status == NearbyTransferStatus.PendingApproval)
                {
                    using var dlg = new NearbyTransferRequestDialog(transfer);
                    dlg.ShowDialog();
                }
                return;
            }

            using var mainForm = new MainForm(daemon);

            if (nearbySend)
            {
                var staged = DaemonIpcService.ConsumeStagedNearbySendPaths();
                mainForm.Shown += (s, e) => mainForm.OpenNearbySend(staged);
            }
            else if (initialTab.HasValue)
            {
                mainForm.Shown += (s, e) => mainForm.ShowTab(initialTab.Value);
            }

            mainForm.Shown += (s, e) =>
            {
                // Request fresh snapshot once stateWaitHandle and window handle are ready
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "sync_state" });
                System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(600);
                    NativeMethods.TrimWorkingSet(compactHeap: true);
                    await System.Threading.Tasks.Task.Delay(200);
                    NativeMethods.EmptyWorkingSetOnly();
                });
            };

            // Listen for state updates from the background daemon
            using var stateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DaemonIpcService.StateEventName);
            var stateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                stateEvent,
                (state, timedOut) =>
                {
                    try
                    {
                        if (!mainForm.IsDisposed && mainForm.IsHandleCreated)
                        {
                            mainForm.BeginInvoke(new Action(() =>
                            {
                                daemon.SyncFromRuntimeState();
                                CheckPendingPairingRequests(mainForm, daemon);
                                CheckPendingNearbyRequests(mainForm, daemon);
                            }));
                        }
                    }
                    catch { }
                },
                null,
                -1,
                false);

            // Listen for ShowUI / navigation requests while UI subprocess is already open
            using var showUiEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KerkenezConnect_ShowUI_Event_" + Environment.UserName);
            var showUiWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                showUiEvent,
                (state, timedOut) =>
                {
                    try
                    {
                        if (!mainForm.IsDisposed && mainForm.IsHandleCreated)
                        {
                            mainForm.BeginInvoke(new Action(() =>
                            {
                                daemon.SyncFromRuntimeState();

                                var mentalReq = MentalExportRelayService.ConsumeMentalExportRequestFile();
                                if (mentalReq != null)
                                {
                                    _ = HandleIncomingMentalExportRequestAsync(mainForm, mentalReq);
                                    return;
                                }

                                SidebarTab? reqTab = null;
                                string? reqDevSettings = null;
                                string? reqPairing = null;
                                bool reqNearbySend = false;
                                string? reqNearbyTransfer = null;
                                ConsumeUiRequestFile(ref reqTab, ref reqDevSettings, ref reqPairing, ref reqNearbySend, ref reqNearbyTransfer);

                                if (mainForm.WindowState == FormWindowState.Minimized)
                                {
                                    mainForm.WindowState = FormWindowState.Normal;
                                    NativeMethods.ShowWindow(mainForm.Handle, NativeMethods.SW_RESTORE);
                                }

                                if (reqNearbySend)
                                {
                                    var staged = DaemonIpcService.ConsumeStagedNearbySendPaths();
                                    mainForm.OpenNearbySend(staged);
                                }
                                else if (reqTab.HasValue)
                                {
                                    mainForm.ShowTab(reqTab.Value);
                                }
                                else if (!string.IsNullOrWhiteSpace(reqNearbyTransfer))
                                {
                                    mainForm.ShowTab(SidebarTab.QuickShare);
                                }

                                mainForm.BringToFront();
                                mainForm.Activate();
                                NativeMethods.ForceForegroundWindow(mainForm.Handle);

                                if (!string.IsNullOrWhiteSpace(reqDevSettings) &&
                                    daemon.PairingManager.TryGetDevice(reqDevSettings, out var dev) && dev != null)
                                {
                                    using var dlg = new DeviceSettingsDialog(dev, daemon);
                                    dlg.ShowDialog(mainForm);
                                    mainForm.RefreshDevicesIfLoaded();
                                }
                                else if (!string.IsNullOrWhiteSpace(reqPairing))
                                {
                                    CheckPendingPairingRequests(mainForm, daemon, reqPairing);
                                }
                                else if (!string.IsNullOrWhiteSpace(reqNearbyTransfer))
                                {
                                    CheckPendingNearbyRequests(mainForm, daemon, reqNearbyTransfer);
                                }
                            }));
                        }
                    }
                    catch { }
                },
                null,
                -1,
                false);

            try
            {
                Application.Run(mainForm);
            }
            finally
            {
                try { stateWaitHandle.Unregister(null); } catch { }
                try { showUiWaitHandle.Unregister(null); } catch { }

                // Reload config to check if user unchecked "Always keep on"
                daemon.ConfigService.LoadConfig();
                if (!daemon.ConfigService.Settings.AlwaysKeepOn)
                {
                    DaemonIpcService.SendCommandSync(new DaemonIpcCommand { Command = "exit_daemon" }, 500);
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int RunMentalExport(MentalExportCliOptions options, bool spawnedDaemonByUs)
        {
            DaemonIpcService.IsUiSubprocess = true;

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

            using var daemon = new ConnectDaemonService(isUiSubprocess: true);
            DaemonIpcService.SendCommandSync(new DaemonIpcCommand { Command = "sync_state" }, 350);
            daemon.Start();

            using var mainForm = new MainForm(daemon)
            {
                SuppressFirstRunShortcutsPrompt = true
            };

            int exitCode = MentalExportRelayService.ExitCancelled;

            mainForm.Shown += (s, e) =>
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "sync_state" });
                mainForm.BringToFront();
                mainForm.Activate();
                NativeMethods.ForceForegroundWindow(mainForm.Handle);

                mainForm.StartMentalExportSession(options.DeviceId, result =>
                {
                    if (result.Approved && result.Payload != null)
                    {
                        try
                        {
                            MentalExportRelayService.WritePayload(options, result.Payload);
                            exitCode = MentalExportRelayService.ExitApproved;
                        }
                        catch (Exception ex)
                        {
                            MentalExportRelayService.WriteStderr($"Failed to write Mental export payload: {ex.Message}");
                            exitCode = MentalExportRelayService.ExitRuntimeError;
                        }
                    }
                    else
                    {
                        exitCode = MentalExportRelayService.ExitCancelled;
                    }

                    if (!mainForm.IsDisposed)
                    {
                        mainForm.Close();
                    }
                }, restorePreviousTabOnFinish: false);
            };

            using var stateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DaemonIpcService.StateEventName);
            var stateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                stateEvent,
                (state, timedOut) =>
                {
                    try
                    {
                        if (!mainForm.IsDisposed && mainForm.IsHandleCreated)
                        {
                            mainForm.BeginInvoke(new Action(() => daemon.SyncFromRuntimeState()));
                        }
                    }
                    catch { }
                },
                null,
                -1,
                false);

            try
            {
                Application.Run(mainForm);
            }
            finally
            {
                try { stateWaitHandle.Unregister(null); } catch { }

                // Daemon lifecycle guard: never kill a pre-existing daemon; stop only a daemon we freshly spawned if !AlwaysKeepOn
                if (spawnedDaemonByUs)
                {
                    daemon.ConfigService.LoadConfig();
                    if (!daemon.ConfigService.Settings.AlwaysKeepOn)
                    {
                        DaemonIpcService.SendCommandSync(new DaemonIpcCommand { Command = "exit_daemon" }, 500);
                    }
                }
            }

            return exitCode;
        }

        private static async System.Threading.Tasks.Task HandleIncomingMentalExportRequestAsync(MainForm mainForm, MentalExportRequest request)
        {
            var responder = await MentalExportPipeResponder.TryConnectAsync(request.PipeName, timeoutMs: 2000).ConfigureAwait(false);
            if (responder == null) return;

            if (mainForm.IsDisposed || !mainForm.IsHandleCreated)
            {
                responder.Dispose();
                return;
            }

            mainForm.BeginInvoke(new Action(async () =>
            {
                bool handedOffToSession = false;
                try
                {
                    if (mainForm.IsDisposed)
                    {
                        return;
                    }

                    // Busy guard: prevent overlapping Mental export sessions or stacking over active modal dialogs
                    if (mainForm.IsMentalExportActive || mainForm.HasActiveModalDialog())
                    {
                        await responder.SendAsync(new MentalExportRelayMessage { Kind = "busy" });
                        FocusMainForm(mainForm);
                        return;
                    }

                    FocusMainForm(mainForm);
                    bool acked = await responder.SendAsync(new MentalExportRelayMessage { Kind = "ack" });
                    if (!acked || mainForm.IsDisposed)
                    {
                        return;
                    }

                    handedOffToSession = true;
                    mainForm.StartMentalExportSession(request.DeviceId, async result =>
                    {
                        try
                        {
                            if (result.Approved && result.Payload != null)
                            {
                                await responder.SendAsync(new MentalExportRelayMessage
                                {
                                    Kind = "approved",
                                    Payload = result.Payload
                                });
                            }
                            else
                            {
                                await responder.SendAsync(new MentalExportRelayMessage { Kind = "cancelled" });
                            }
                        }
                        finally
                        {
                            responder.Dispose();
                        }
                    }, restorePreviousTabOnFinish: true);
                }
                catch (Exception ex)
                {
                    try
                    {
                        await responder.SendAsync(new MentalExportRelayMessage
                        {
                            Kind = "error",
                            Error = ex.Message
                        });
                    }
                    catch { }
                    handedOffToSession = false;
                }
                finally
                {
                    if (!handedOffToSession)
                    {
                        responder.Dispose();
                    }
                }
            }));
        }

        private static void FocusMainForm(MainForm mainForm)
        {
            if (mainForm.IsDisposed) return;
            if (mainForm.WindowState == FormWindowState.Minimized)
            {
                mainForm.WindowState = FormWindowState.Normal;
                NativeMethods.ShowWindow(mainForm.Handle, NativeMethods.SW_RESTORE);
            }
            mainForm.BringToFront();
            mainForm.Activate();
            NativeMethods.ForceForegroundWindow(mainForm.Handle);
        }

        private static string? _shownPairingSessionId;
        private static readonly System.Collections.Generic.HashSet<string> _shownNearbyTransferKeys = new(StringComparer.OrdinalIgnoreCase);

        private static void CheckPendingNearbyRequests(MainForm mainForm, ConnectDaemonService daemon, string? specificTransferId = null)
        {
            var pending = daemon.NearbyShareManager.GetTransfers()
                .FirstOrDefault(t => t.Status == NearbyTransferStatus.PendingApproval &&
                                     (specificTransferId == null || string.Equals(t.TransferId, specificTransferId, StringComparison.OrdinalIgnoreCase)));

            if (pending == null)
            {
                return;
            }

            string key = $"{pending.TransferId}:{pending.RequiresPinInput}:{pending.UpdatedAtUnixMs}";
            if (specificTransferId == null && !_shownNearbyTransferKeys.Add(key))
            {
                return;
            }
            _shownNearbyTransferKeys.Add(key);

            if (_shownNearbyTransferKeys.Count > 100)
            {
                _shownNearbyTransferKeys.Clear();
                _shownNearbyTransferKeys.Add(key);
            }

            using var dlg = new NearbyTransferRequestDialog(pending);
            dlg.ShowDialog(mainForm);
        }

        private static void CheckPendingPairingRequests(MainForm mainForm, ConnectDaemonService daemon, string? specificDeviceId = null)
        {
            var pendingSession = daemon.ConnectionManager.ActiveSessions
                .FirstOrDefault(s => s.HasPendingIncomingPairRequest &&
                                     (specificDeviceId == null || string.Equals(s.DeviceId, specificDeviceId, StringComparison.OrdinalIgnoreCase)));

            if (pendingSession == null)
            {
                _shownPairingSessionId = null;
                return;
            }

            if (string.Equals(_shownPairingSessionId, pendingSession.DeviceId, StringComparison.OrdinalIgnoreCase) && specificDeviceId == null)
            {
                return;
            }

            _shownPairingSessionId = pendingSession.DeviceId;
            using var dlg = new PairingRequestDialog(
                pendingSession,
                pendingSession.DeviceName,
                pendingSession.DeviceType,
                pendingSession.PendingVerificationKey ?? "------");
            dlg.ShowDialog(mainForm);
            mainForm.RefreshDevicesIfLoaded();
        }

        internal static SidebarTab? ParseSidebarTab(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();

            if (string.Equals(raw, "second-display", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "seconddisplay", StringComparison.OrdinalIgnoreCase))
            {
                return SidebarTab.SecondDisplay;
            }

            if (string.Equals(raw, "rclone", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "lan-share", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "lanshare", StringComparison.OrdinalIgnoreCase))
            {
                return SidebarTab.Rclone;
            }

            if (Enum.TryParse<SidebarTab>(raw, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            {
                return parsed;
            }

            if (int.TryParse(raw, out int idx) && Enum.IsDefined(typeof(SidebarTab), idx))
            {
                return (SidebarTab)idx;
            }

            return null;
        }

        internal static void ConsumeUiRequestFile(
            ref SidebarTab? tab,
            ref string? deviceSettingsId,
            ref string? pairingDeviceId,
            ref bool nearbySend,
            ref string? nearbyTransferId,
            string? filePathOverride = null)
        {
            try
            {
                string path = filePathOverride ?? DaemonIpcService.UiRequestFilePath;
                if (!File.Exists(path)) return;
                string content = File.ReadAllText(path).Trim();
                try { File.Delete(path); } catch { }

                if (string.Equals(content, "nearby-send", StringComparison.OrdinalIgnoreCase))
                {
                    nearbySend = true;
                }
                else if (content.StartsWith("nearby-transfer:", StringComparison.OrdinalIgnoreCase))
                {
                    nearbyTransferId = content.Substring("nearby-transfer:".Length).Trim();
                }
                else if (content.StartsWith("tab:", StringComparison.OrdinalIgnoreCase))
                {
                    tab = ParseSidebarTab(content.Substring(4));
                }
                else if (content.StartsWith("device-settings:", StringComparison.OrdinalIgnoreCase))
                {
                    deviceSettingsId = content.Substring("device-settings:".Length).Trim();
                }
                else if (content.StartsWith("pairing:", StringComparison.OrdinalIgnoreCase))
                {
                    pairingDeviceId = content.Substring("pairing:".Length).Trim();
                }
            }
            catch { }
        }
    }
}
