using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using KerkenezConnect.Common;
using KerkenezConnect.Services;

namespace KerkenezConnect
{
    public static class Program
    {
        private static Mutex? _daemonMutex;
        private static Mutex? _uiMutex;
        private static readonly string _crashLogFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Kerkenez",
            "connect",
            "crash.log");

        private static void LogCrash(string msg)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_crashLogFile);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.AppendAllText(_crashLogFile, $"[{DateTime.Now:HH:mm:ss.fff}] [PID {Environment.ProcessId}] {msg}\r\n");
            }
            catch { }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                LogCrash($"[CRASH] UnhandledException: {e.ExceptionObject}");
            };

            // 1. Handle --uninstall CLI switch
            bool isUninstall = args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(a, "-uninstall", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase));
            bool isQuiet = args.Any(a => string.Equals(a, "--quiet", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(a, "/quiet", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(a, "/silent", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(a, "-s", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(a, "-q", StringComparison.OrdinalIgnoreCase));

            if (isUninstall)
            {
                WindowsIntegrationService.PerformUninstall(isQuiet);
                return;
            }

            // 1b. Handle Second Display isolated entrypoints (NoInlining keeps D3D/MF/WinForms out of --daemon)
            if (args.Any(a => string.Equals(a, "--display-broker", StringComparison.OrdinalIgnoreCase)))
            {
                RunDisplayBrokerEntryPoint(args);
                return;
            }
            if (args.Any(a => string.Equals(a, "--display-install", StringComparison.OrdinalIgnoreCase)))
            {
                Environment.ExitCode = RunDisplayInstallEntryPoint(args);
                return;
            }
            if (args.Any(a => string.Equals(a, "--display-update-broker", StringComparison.OrdinalIgnoreCase)))
            {
                Environment.ExitCode = RunDisplayUpdateBrokerEntryPoint(args);
                return;
            }
            if (args.Any(a => string.Equals(a, "--display-uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                Environment.ExitCode = RunDisplayUninstallEntryPoint(args);
                return;
            }
            if (args.Any(a => string.Equals(a, "--display-session", StringComparison.OrdinalIgnoreCase)))
            {
                Environment.ExitCode = RunDisplaySessionEntryPoint(args);
                return;
            }

            // 1c. Handle approval-gated --export-for-mental bridge
            if (args.Any(a => string.Equals(a, "--export-for-mental", StringComparison.OrdinalIgnoreCase)))
            {
                Environment.ExitCode = RunMentalExportEntryPoint(args);
                return;
            }

            // 2. Handle --send or file paths passed via File Explorer / SendTo
            var filesToShare = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if ((string.Equals(args[i], "--tab", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--device-settings", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--pairing", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--display-pair", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--nearby-transfer", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--out", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--device", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
                {
                    i++;
                    continue;
                }

                if (string.Equals(args[i], "--nearby-send", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(args[i], "--export-for-mental", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(args[i], "--stdout", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(args[i], "--send", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    string candidate = args[i + 1];
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        filesToShare.Add(Path.GetFullPath(candidate));
                    }
                    i++;
                }
                else if (!args[i].StartsWith("-") && !args[i].StartsWith("/") && (File.Exists(args[i]) || Directory.Exists(args[i])))
                {
                    filesToShare.Add(Path.GetFullPath(args[i]));
                }
            }

            if (filesToShare.Count > 0)
            {
                try
                {
                    string connectDir = ConfigService.AppDataFolder;
                    if (!Directory.Exists(connectDir)) Directory.CreateDirectory(connectDir);
                    File.WriteAllLines(Path.Combine(connectDir, "pending_share.txt"), filesToShare);
                }
                catch { }
            }

            bool isDaemonArg = args.Any(a => string.Equals(a, "--daemon", StringComparison.OrdinalIgnoreCase));
            bool isUiArg = args.Any(a => string.Equals(a, "--ui", StringComparison.OrdinalIgnoreCase));

            // When invoked from Send To, route directly to daemon without opening the main window
            if (filesToShare.Count > 0 && !isUiArg)
            {
                isDaemonArg = true;
            }

            if (isDaemonArg)
            {
                RunDaemonEntryPoint(filesToShare);
            }
            else
            {
                RunUiEntryPoint(args);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunDaemonEntryPoint(List<string> filesToShare)
        {
            NativeMethods.EnablePerMonitorDpiAwareness();

            ThreadPool.SetMinThreads(1, 1);
            ThreadPool.SetMaxThreads(4, 4);

            string mutexName = @"Local\KerkenezConnect_SingleInstance_Mutex_" + Environment.UserName;
            bool isOwned = TryAcquireMutex(mutexName, out _daemonMutex);

            if (!isOwned)
            {
                if (filesToShare.Count > 0)
                {
                    SignalExistingDaemonSendTo();
                }
                return;
            }

            ConnectDaemonService? daemon = null;
            NativeDaemonHost? host = null;
            try
            {
                daemon = new ConnectDaemonService(isUiSubprocess: false);
                daemon.Start();

                try
                {
                    WindowsIntegrationService.RegisterOrUpdate(daemon.ConfigService.Settings.StartWithWindows);
                }
                catch { }

                host = new NativeDaemonHost(daemon);
                host.Run(filesToShare);
            }
            catch (Exception ex)
            {
                LogCrash($"[DAEMON FATAL] {ex}");
            }
            finally
            {
                try { host?.Dispose(); } catch { }
                try { daemon?.Dispose(); } catch { }
                ReleaseMutex(ref _daemonMutex);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunUiEntryPoint(string[] args)
        {
            // 1. Ensure the headless background daemon process is running
            EnsureDaemonProcessRunning();

            // 2. Decouple standalone modal dialogs (--device-settings, --pairing, --nearby-transfer)
            // from the MainForm mutex so opening MainForm or triggering Explorer Send-To while
            // a standalone modal is open is never silently dropped.
            bool hasMainViewArg = args.Any(a =>
                string.Equals(a, "--tab", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--nearby-send", StringComparison.OrdinalIgnoreCase));
            bool isStandaloneModal = !hasMainViewArg && args.Any(a =>
                string.Equals(a, "--device-settings", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--pairing", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--display-pair", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--nearby-transfer", StringComparison.OrdinalIgnoreCase));

            if (isStandaloneModal)
            {
                // If MainForm is already open, route the modal request through ShowUI_Event
                if (TrySignalExistingMainForm())
                {
                    return;
                }

                string modalMutexName = @"Local\KerkenezConnect_Modal_Mutex_" + Environment.UserName;
                if (!TryAcquireMutex(modalMutexName, out _uiMutex))
                {
                    return;
                }
            }
            else
            {
                string uiMutexName = @"Local\KerkenezConnect_UI_Mutex_" + Environment.UserName;
                bool isUiOwned = TryAcquireMutex(uiMutexName, out _uiMutex);
                if (!isUiOwned)
                {
                    FocusExistingUiSubprocess();
                    return;
                }
            }

            try
            {
                UI.UiSubprocessHost.Run(args);
            }
            catch (Exception ex)
            {
                LogCrash($"[UI FATAL] {ex}");
            }
            finally
            {
                ReleaseMutex(ref _uiMutex);
            }
        }

        private static bool TrySignalExistingMainForm()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(@"Local\KerkenezConnect_ShowUI_Event_" + Environment.UserName, out var ev))
                {
                    using (ev)
                    {
                        NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                        ev.Set();
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunMentalExportEntryPoint(string[] args)
        {
            if (!MentalExportCliOptions.TryParse(args, Console.IsOutputRedirected, out var options, out string? error) || options == null)
            {
                MentalExportRelayService.WriteStderr(error ?? "Invalid --export-for-mental arguments.");
                return MentalExportRelayService.ExitInvalidArgs;
            }

            bool daemonAlreadyRunning = IsDaemonProcessRunning();
            if (!daemonAlreadyRunning)
            {
                EnsureDaemonProcessRunning(detachHandles: true);
            }

            string uiMutexName = @"Local\KerkenezConnect_UI_Mutex_" + Environment.UserName;
            bool isUiOwned = TryAcquireMutex(uiMutexName, out _uiMutex);
            if (!isUiOwned)
            {
                // Case B: MainForm is already open — relay over one-time user-ACL Named Pipe
                return MentalExportRelayService.RunExistingUiRelayAsync(options).GetAwaiter().GetResult();
            }

            try
            {
                // Case A: MainForm is not open — launch directly on Contacts in Mental Export Mode
                return UI.UiSubprocessHost.RunMentalExport(options, spawnedDaemonByUs: !daemonAlreadyRunning);
            }
            catch (Exception ex)
            {
                LogCrash($"[MENTAL EXPORT FATAL] {ex}");
                MentalExportRelayService.WriteStderr($"Kerkenez Connect export failed: {ex.Message}");
                return MentalExportRelayService.ExitRuntimeError;
            }
            finally
            {
                ReleaseMutex(ref _uiMutex);
            }
        }

        private static bool IsDaemonProcessRunning()
        {
            string daemonMutexName = @"Local\KerkenezConnect_SingleInstance_Mutex_" + Environment.UserName;
            try
            {
                if (Mutex.TryOpenExisting(daemonMutexName, out var existingMutex))
                {
                    using (existingMutex)
                    {
                        try
                        {
                            if (existingMutex.WaitOne(0))
                            {
                                existingMutex.ReleaseMutex();
                                return false;
                            }
                            return true;
                        }
                        catch (AbandonedMutexException)
                        {
                            existingMutex.ReleaseMutex();
                            return false;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static void EnsureDaemonProcessRunning(bool detachHandles = false)
        {
            if (IsDaemonProcessRunning()) return;

            try
            {
                string exePath = WindowsIntegrationService.GetActualExecutablePath();
                if (detachHandles || Console.IsOutputRedirected)
                {
                    if (NativeMethods.TryStartProcessDetachedHandles(exePath, "--daemon", AppContext.BaseDirectory))
                    {
                        Thread.Sleep(250);
                    }
                    return;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "--daemon",
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                using var proc = Process.Start(psi);
                Thread.Sleep(250);
            }
            catch (Exception ex)
            {
                LogCrash($"Failed to spawn daemon process: {ex.Message}");
            }
        }

        private static void SignalExistingDaemonSendTo()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(@"Local\KerkenezConnect_SendTo_Event_" + Environment.UserName, out var ev))
                {
                    using (ev)
                    {
                        ev.Set();
                    }
                }
            }
            catch { }

            try
            {
                NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, NativeMethods.WM_SEND_TO_DEVICE, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        private static void FocusExistingUiSubprocess()
        {
            try
            {
                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);

                if (EventWaitHandle.TryOpenExisting(@"Local\KerkenezConnect_ShowUI_Event_" + Environment.UserName, out var ev))
                {
                    using (ev)
                    {
                        ev.Set();
                    }
                }

                int currentPid = Environment.ProcessId;
                string processName = Process.GetCurrentProcess().ProcessName;
                foreach (var p in Process.GetProcessesByName(processName))
                {
                    using (p)
                    {
                        if (p.Id != currentPid && p.MainWindowHandle != IntPtr.Zero)
                        {
                            NativeMethods.AllowSetForegroundWindow((uint)p.Id);
                            NativeMethods.FocusMainWindow(p);
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        private static bool TryAcquireMutex(string mutexName, out Mutex? mutex)
        {
            mutex = null;
            try
            {
                mutex = new Mutex(true, mutexName, out bool createdNew);
                if (createdNew) return true;

                try
                {
                    return mutex.WaitOne(TimeSpan.Zero, true);
                }
                catch (AbandonedMutexException)
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }

        private static void ReleaseMutex(ref Mutex? mutex)
        {
            if (mutex == null) return;
            try { mutex.ReleaseMutex(); } catch { }
            try { mutex.Dispose(); } catch { }
            mutex = null;
        }

        private static string? GetArgValue(string[] args, string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1].Trim('"');
                }
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunDisplayBrokerEntryPoint(string[] args)
        {
            string vddDir = GetArgValue(args, "--vdd-dir") ?? Services.Display.DisplayDaemonManager.GetDefaultVddInstallPath();
            string userSid = GetArgValue(args, "--user-sid") ?? string.Empty;
            Services.Display.Broker.DisplayBrokerService.Run(vddDir, userSid);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunDisplayInstallEntryPoint(string[] args)
        {
            string installDir = GetArgValue(args, "--install-dir") ?? Services.Display.DisplayDaemonManager.GetDefaultVddInstallPath();
            string userSid = GetArgValue(args, "--user-sid") ?? (System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? string.Empty);
            string? progressFile = GetArgValue(args, "--progress-file");
            return Services.Display.Driver.VddInstallerService.RunElevatedInstallAsync(installDir, userSid, progressFile).GetAwaiter().GetResult();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunDisplayUpdateBrokerEntryPoint(string[] args)
        {
            string installDir = GetArgValue(args, "--install-dir") ?? Services.Display.DisplayDaemonManager.GetDefaultVddInstallPath();
            string userSid = GetArgValue(args, "--user-sid") ?? (System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? string.Empty);
            string? progressFile = GetArgValue(args, "--progress-file");
            return Services.Display.Driver.VddInstallerService.RunElevatedBrokerUpdate(installDir, userSid, progressFile);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunDisplayUninstallEntryPoint(string[] args)
        {
            string installDir = GetArgValue(args, "--install-dir") ?? Services.Display.DisplayDaemonManager.GetDefaultVddInstallPath();
            string? progressFile = GetArgValue(args, "--progress-file");
            return Services.Display.Driver.VddInstallerService.RunElevatedUninstall(installDir, progressFile);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunDisplaySessionEntryPoint(string[] args)
        {
            NativeMethods.EnablePerMonitorDpiAwareness();
            string? pipeName = GetArgValue(args, "--pipe");
            if (string.IsNullOrWhiteSpace(pipeName)) return 2;
            return Services.Display.Session.DisplaySessionHost.Run(pipeName);
        }
    }
}
