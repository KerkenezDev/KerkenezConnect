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

            int? initialTab = null;
            string? deviceSettingsId = null;
            string? pairingDeviceId = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--tab", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[i + 1], out int t)) initialTab = t;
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
            }

            ConsumeUiRequestFile(ref initialTab, ref deviceSettingsId, ref pairingDeviceId);

            using var daemon = new ConnectDaemonService(isUiSubprocess: true);
            DaemonIpcService.SendCommandSync(new DaemonIpcCommand { Command = "sync_state" }, 350);
            daemon.Start();

            // Standalone modal dialog mode: Device Settings from tray menu
            if (!string.IsNullOrWhiteSpace(deviceSettingsId) && !initialTab.HasValue)
            {
                if (daemon.PairingManager.TryGetDevice(deviceSettingsId, out var dev) && dev != null)
                {
                    using var dlg = new DeviceSettingsDialog(dev, daemon);
                    dlg.ShowDialog();
                }
                return;
            }

            // Standalone modal dialog mode: Incoming Pairing Request when MainForm is not open
            if (!string.IsNullOrWhiteSpace(pairingDeviceId) && !initialTab.HasValue)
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

            using var mainForm = new MainForm(daemon);

            if (initialTab.HasValue)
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

                                int? reqTab = null;
                                string? reqDevSettings = null;
                                string? reqPairing = null;
                                ConsumeUiRequestFile(ref reqTab, ref reqDevSettings, ref reqPairing);

                                if (mainForm.WindowState == FormWindowState.Minimized)
                                {
                                    mainForm.WindowState = FormWindowState.Normal;
                                    NativeMethods.ShowWindow(mainForm.Handle, NativeMethods.SW_RESTORE);
                                }

                                if (reqTab.HasValue)
                                {
                                    mainForm.ShowTab(reqTab.Value);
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

        private static string? _shownPairingSessionId;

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

        private static void ConsumeUiRequestFile(ref int? tab, ref string? deviceSettingsId, ref string? pairingDeviceId)
        {
            try
            {
                string path = DaemonIpcService.UiRequestFilePath;
                if (!File.Exists(path)) return;
                string content = File.ReadAllText(path).Trim();
                try { File.Delete(path); } catch { }

                if (content.StartsWith("tab:", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(content.Substring(4).Trim(), out int t)) tab = t;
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
