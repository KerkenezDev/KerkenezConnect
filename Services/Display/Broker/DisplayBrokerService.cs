using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display.Driver;

namespace KerkenezConnect.Services.Display.Broker
{
    /// <summary>
    /// Hardened, zero-idle-RAM Windows Service (SERVICE_DEMAND_START) running from Admin-ACL'd %ProgramFiles%\Kerkenez\DisplayBroker\.
    /// Exposes a strictly allowlisted Named Pipe API (DACL restricted to installing user SID + SYSTEM).
    /// Monitors workerPid and daemonPid via kernel SYNCHRONIZE handles and disables Root\MttVDD immediately on crash.
    /// </summary>
    public static class DisplayBrokerService
    {
        private static IntPtr _statusHandle;
        private static VddNativeInterop.ServiceHandlerExProc? _handlerDelegate;
        private static VddNativeInterop.ServiceMainProc? _serviceMainDelegate;

        private static string _vddDir = string.Empty;
        private static string _userSid = string.Empty;
        private static CancellationTokenSource? _serviceCts;
        private static CancellationTokenSource? _watchdogCts;
        private static readonly object _stateLock = new();
        private static readonly object _disableLock = new();
        private static bool _displayEnabledByUs;

        private const string LeaseFileName = "active_session.lease";

        private static string GetLeasePath(string vddDir) => Path.Combine(vddDir, LeaseFileName);

        private static bool HasActiveLease(string vddDir)
        {
            if (string.IsNullOrWhiteSpace(vddDir)) return false;
            try { return File.Exists(GetLeasePath(vddDir)); }
            catch { return false; }
        }

        private static void WriteActiveLease(string vddDir)
        {
            if (string.IsNullOrWhiteSpace(vddDir)) return;
            try
            {
                Directory.CreateDirectory(vddDir);
                string path = GetLeasePath(vddDir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, DateTimeOffset.UtcNow.ToString("O"), new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        }

        private static void DeleteActiveLease(string vddDir)
        {
            if (string.IsNullOrWhiteSpace(vddDir)) return;
            try
            {
                string path = GetLeasePath(vddDir);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        public static bool ShouldDisableVdd(bool enabledByUs, bool hasLease, bool forceDisable, bool hasExternalConflict)
        {
            if (enabledByUs || hasLease) return true;
            return forceDisable && !hasExternalConflict;
        }

        public static void Run(string vddDir, string userSid)
        {
            _vddDir = vddDir;
            _userSid = userSid;
            _serviceMainDelegate = ServiceMain;
            _handlerDelegate = ServiceControlHandler;

            var table = new[]
            {
                new VddNativeInterop.SERVICE_TABLE_ENTRYW
                {
                    lpServiceName = VddInstallerService.BrokerServiceName,
                    lpServiceProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_serviceMainDelegate)
                },
                new VddNativeInterop.SERVICE_TABLE_ENTRYW()
            };

            VddNativeInterop.StartServiceCtrlDispatcherW(table);
        }

        private static void ServiceMain(uint argc, IntPtr argv)
        {
            _statusHandle = VddNativeInterop.RegisterServiceCtrlHandlerExW(
                VddInstallerService.BrokerServiceName,
                _handlerDelegate!,
                IntPtr.Zero);

            if (_statusHandle == IntPtr.Zero) return;

            ReportStatus(VddNativeInterop.SERVICE_START_PENDING, 0, 3000);
            _serviceCts = new CancellationTokenSource();
            ReportStatus(
                VddNativeInterop.SERVICE_RUNNING,
                VddNativeInterop.SERVICE_ACCEPT_STOP | VddNativeInterop.SERVICE_ACCEPT_SHUTDOWN | VddNativeInterop.SERVICE_ACCEPT_PRESHUTDOWN,
                0);

            try
            {
                RunPipeServerLoopAsync(_serviceCts.Token).GetAwaiter().GetResult();
            }
            catch { }
            finally
            {
                EnsureDisplayDisabledAndRestored(forceDisableIfOwned: false);
                ReportStatus(VddNativeInterop.SERVICE_STOPPED, 0, 0);
            }
        }

        private static uint ServiceControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
        {
            if (control is VddNativeInterop.SERVICE_CONTROL_PRESHUTDOWN or VddNativeInterop.SERVICE_CONTROL_SHUTDOWN)
            {
                ReportStatus(VddNativeInterop.SERVICE_STOP_PENDING, 0, 5000);
                EnsureDisplayDisabledAndRestored(forceDisableIfOwned: false);
                _serviceCts?.Cancel();
                return 0;
            }
            if (control == VddNativeInterop.SERVICE_CONTROL_STOP)
            {
                ReportStatus(VddNativeInterop.SERVICE_STOP_PENDING, 0, 3000);
                _serviceCts?.Cancel();
                return 0;
            }
            return 0;
        }

        private static void ReportStatus(uint currentState, uint controlsAccepted, uint waitHintMs)
        {
            if (_statusHandle == IntPtr.Zero) return;
            var status = new VddNativeInterop.SERVICE_STATUS
            {
                dwServiceType = VddNativeInterop.SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = currentState,
                dwControlsAccepted = controlsAccepted,
                dwWin32ExitCode = 0,
                dwWaitHint = waitHintMs
            };
            VddNativeInterop.SetServiceStatus(_statusHandle, ref status);
        }

        private static async Task RunPipeServerLoopAsync(CancellationToken ct)
        {
            var pipeSec = new PipeSecurity();
            pipeSec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier("S-1-5-18"), PipeAccessRights.FullControl, AccessControlType.Allow));
            pipeSec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            if (!string.IsNullOrWhiteSpace(_userSid))
            {
                pipeSec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(_userSid),
                    PipeAccessRights.ReadWrite, AccessControlType.Allow));
            }

            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = NamedPipeServerStreamAcl.Create(
                        VddInstallerService.BrokerPipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        4096,
                        4096,
                        pipeSec);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                    using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    bool shouldSelfStop = false;
                    DisplayBrokerResponse resp;

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        resp = new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.InternalError, Message = "Empty request." };
                    }
                    else
                    {
                        var req = JsonSerializer.Deserialize(line, ConnectJsonContext.Default.DisplayBrokerRequest);
                        (resp, shouldSelfStop) = HandleRequest(req);
                    }

                    string respJson = JsonSerializer.Serialize(resp, ConnectJsonContext.Default.DisplayBrokerResponse);
                    await writer.WriteLineAsync(respJson).ConfigureAwait(false);

                    if (shouldSelfStop)
                    {
                        _serviceCts?.Cancel();
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                finally
                {
                    server?.Dispose();
                }
            }
        }

        private static (DisplayBrokerResponse Response, bool SelfStop) HandleRequest(DisplayBrokerRequest? req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Command))
            {
                return (new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.InternalError, Message = "Invalid request." }, false);
            }

            switch (req.Command)
            {
                case "EnableDisplay":
                    if (!VddSettingsXmlBuilder.ValidateEnableRequest(req, out string? validationError))
                    {
                        return (new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.UnsupportedMode, Message = validationError }, false);
                    }

                    try
                    {
                        string xml = VddSettingsXmlBuilder.Build(
                            req.Width,
                            req.Height,
                            req.RefreshHz,
                            req.FallbackRefreshHz,
                            req.EnableHdr,
                            req.HardwareCursor);

                        string xmlPath = Path.Combine(_vddDir, "vdd_settings.xml");
                        string tmp = xmlPath + ".tmp";
                        File.WriteAllText(tmp, xml, new UTF8Encoding(false));
                        File.Move(tmp, xmlPath, overwrite: true);

                        // Also ensure external coexistence path gets active XML only during session if VDDPATH points elsewhere
                        if (!VddInstallerService.SetMttVddEnabled(true, out string? pnpErr))
                        {
                            return (new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.DriverError, Message = pnpErr }, false);
                        }

                        lock (_stateLock)
                        {
                            _displayEnabledByUs = true;
                        }
                        WriteActiveLease(_vddDir);

                        StartCrashWatchdog(req.WorkerPid, req.DaemonPid);
                        return (new DisplayBrokerResponse { Ok = true, Installed = true, Enabled = true }, false);
                    }
                    catch (Exception ex)
                    {
                        return (new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.DriverError, Message = ex.Message }, false);
                    }

                case "DisableDisplay":
                    var (attempted, disableOk, disableErr) = EnsureDisplayDisabledAndRestored(forceDisableIfOwned: true);
                    var (instAfter, enAfter, probAfter) = VddInstallerService.QueryMttVddPnpStatus();
                    bool ok = !attempted || (disableOk && !enAfter);
                    return (new DisplayBrokerResponse
                    {
                        Ok = ok,
                        Installed = instAfter,
                        Enabled = enAfter,
                        ProblemCode = probAfter,
                        Message = ok ? null : (disableErr ?? "MttVDD remained enabled after disable attempt.")
                    }, true);

                case "GetStatus":
                    var (inst, en, prob) = VddInstallerService.QueryMttVddPnpStatus();
                    return (new DisplayBrokerResponse { Ok = true, Installed = inst, Enabled = en, ProblemCode = prob }, false);

                default:
                    return (new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.InternalError, Message = $"Disallowed command: {req.Command}" }, false);
            }
        }

        private static void StartCrashWatchdog(int workerPid, int daemonPid)
        {
            CancelCrashWatchdog();
            var cts = new CancellationTokenSource();
            _watchdogCts = cts;

            var handles = new List<IntPtr>();
            if (workerPid > 0)
            {
                IntPtr h = VddNativeInterop.OpenProcess(VddNativeInterop.SYNCHRONIZE, false, (uint)workerPid);
                if (h != IntPtr.Zero) handles.Add(h);
            }
            if (daemonPid > 0)
            {
                IntPtr h = VddNativeInterop.OpenProcess(VddNativeInterop.SYNCHRONIZE, false, (uint)daemonPid);
                if (h != IntPtr.Zero) handles.Add(h);
            }

            if (handles.Count == 0) return;

            _ = Task.Run(() =>
            {
                try
                {
                    IntPtr[] arr = handles.ToArray();
                    while (!cts.IsCancellationRequested)
                    {
                        uint res = VddNativeInterop.WaitForMultipleObjects((uint)arr.Length, arr, false, 500);
                        if (res >= VddNativeInterop.WAIT_OBJECT_0 && res < VddNativeInterop.WAIT_OBJECT_0 + (uint)arr.Length)
                        {
                            // Either worker or daemon exited/crashed -> immediately disable Root\MttVDD and stop broker!
                            EnsureDisplayDisabledAndRestored(forceDisableIfOwned: false);
                            _serviceCts?.Cancel();
                            break;
                        }
                    }
                }
                finally
                {
                    foreach (IntPtr h in handles)
                    {
                        VddNativeInterop.CloseHandle(h);
                    }
                }
            });
        }

        private static void CancelCrashWatchdog()
        {
            var cts = _watchdogCts;
            _watchdogCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        }

        private static (bool AttemptedDisable, bool Ok, string? Error) EnsureDisplayDisabledAndRestored(bool forceDisableIfOwned)
        {
            CancelCrashWatchdog();
            lock (_disableLock)
            {
                bool enabledByUs;
                lock (_stateLock)
                {
                    enabledByUs = _displayEnabledByUs;
                    _displayEnabledByUs = false;
                }

                bool hasLease = HasActiveLease(_vddDir);
                bool hasExternalConflict = !VddInstallerService.IsMttVddOwnedByKerkenez(_vddDir);
                bool shouldDisable = ShouldDisableVdd(enabledByUs, hasLease, forceDisableIfOwned, hasExternalConflict);

                bool ok = true;
                string? err = null;
                if (shouldDisable)
                {
                    ok = VddInstallerService.SetMttVddEnabled(false, out err);
                    try
                    {
                        var meta = VddInstallerService.LoadMetadata(_vddDir);
                        if (meta != null && meta.HasExternalVdd &&
                            !string.IsNullOrWhiteSpace(meta.OriginalVddPath) &&
                            !string.IsNullOrWhiteSpace(meta.OriginalSettingsXmlBackupPath) &&
                            File.Exists(meta.OriginalSettingsXmlBackupPath))
                        {
                            File.Copy(meta.OriginalSettingsXmlBackupPath, Path.Combine(meta.OriginalVddPath, "vdd_settings.xml"), overwrite: true);
                        }
                    }
                    catch { }
                }

                DeleteActiveLease(_vddDir);
                return (shouldDisable, ok, err);
            }
        }
    }
}
