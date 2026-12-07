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
        private static readonly string _logFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Kerkenez",
            "connect",
            "startup.log");

        private static void Log(string msg)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_logFile);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.AppendAllText(_logFile, $"[{DateTime.Now:HH:mm:ss.fff}] [PID {Environment.ProcessId}] {msg}\r\n");
            }
            catch { }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Log($"[CRASH] UnhandledException: {e.ExceptionObject}");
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

            // 2. Handle --send or file paths passed via File Explorer / SendTo
            var filesToShare = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if ((string.Equals(args[i], "--tab", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--device-settings", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "--pairing", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
                {
                    i++;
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
                Log("Starting headless background daemon...");
                daemon = new ConnectDaemonService(isUiSubprocess: false);
                daemon.Start();

                try
                {
                    WindowsIntegrationService.RegisterOrUpdate(daemon.ConfigService.Settings.StartWithWindows);
                }
                catch { }

                host = new NativeDaemonHost(daemon);
                host.Run(filesToShare);
                Log("Headless daemon exited cleanly.");
            }
            catch (Exception ex)
            {
                Log($"[DAEMON FATAL] {ex}");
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

            // 2. Ensure single UI subprocess instance
            string uiMutexName = @"Local\KerkenezConnect_UI_Mutex_" + Environment.UserName;
            bool isUiOwned = TryAcquireMutex(uiMutexName, out _uiMutex);
            if (!isUiOwned)
            {
                FocusExistingUiSubprocess();
                return;
            }

            try
            {
                Log("Starting UI subprocess...");
                UI.UiSubprocessHost.Run(args);
                Log("UI subprocess exited cleanly.");
            }
            catch (Exception ex)
            {
                Log($"[UI FATAL] {ex}");
            }
            finally
            {
                ReleaseMutex(ref _uiMutex);
            }
        }

        private static void EnsureDaemonProcessRunning()
        {
            string daemonMutexName = @"Local\KerkenezConnect_SingleInstance_Mutex_" + Environment.UserName;
            bool daemonRunning = false;

            try
            {
                if (Mutex.TryOpenExisting(daemonMutexName, out var existingMutex))
                {
                    using (existingMutex)
                    {
                        try
                        {
                            // Test if the mutex is actively held by another process
                            if (existingMutex.WaitOne(0))
                            {
                                existingMutex.ReleaseMutex();
                                daemonRunning = false;
                            }
                            else
                            {
                                daemonRunning = true;
                            }
                        }
                        catch (AbandonedMutexException)
                        {
                            existingMutex.ReleaseMutex();
                            daemonRunning = false;
                        }
                    }
                }
            }
            catch { }

            if (daemonRunning) return;

            try
            {
                string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");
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
                Log($"Failed to spawn daemon process: {ex.Message}");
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
    }
}
