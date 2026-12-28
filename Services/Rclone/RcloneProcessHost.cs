using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Disposable wrapper around a Win32 Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE.
    /// Guarantees child processes are terminated automatically if this host is disposed or --daemon crashes.
    /// </summary>
    internal sealed class Win32JobObject : IDisposable
    {
        private IntPtr _handle;

        public bool IsValid => _handle != IntPtr.Zero;

        public Win32JobObject()
        {
            _handle = NativeMethods.CreateKillOnCloseJobObject();
        }

        public bool Assign(Process process)
        {
            if (_handle == IntPtr.Zero || process.HasExited) return false;
            return NativeMethods.AssignProcessToJobObject(_handle, process.Handle);
        }

        public void Dispose()
        {
            IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (h != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(h);
            }
        }
    }

    /// <summary>
    /// Lazy single-instance host for rclone-kc.exe rcd.
    /// Binds RC strictly to 127.0.0.1:0 with per-launch random Basic Auth, parses the ephemeral port
    /// from --use-json-log stderr output, attaches to a Win32 Job Object, and auto-quits when idle.
    /// </summary>
    public sealed class RcloneProcessHost : IDisposable
    {
        private const string ServingRcPrefix = "Serving remote control on http://127.0.0.1:";

        private readonly string _exePath;
        private readonly string _configPath;
        private readonly string _cacheDir;
        private readonly TimeSpan _idleGrace;
        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

        private Process? _process;
        private Win32JobObject? _job;
        private RcloneRcClient? _rcClient;
        private CancellationTokenSource? _idleWatchdogCts;
        private int _activeServes;
        private int _activeJobs;
        private bool _disposed;

        public bool IsRunning
        {
            get
            {
                var p = _process;
                return p != null && !p.HasExited && _rcClient != null;
            }
        }

        public int ActiveServeCount => Volatile.Read(ref _activeServes);
        public int ActiveJobCount => Volatile.Read(ref _activeJobs);
        public int EphemeralRcPort { get; private set; }

        public event Action? StateChanged;

        public RcloneProcessHost(
            string? exePathOverride = null,
            string? configPathOverride = null,
            string? cacheDirOverride = null,
            TimeSpan? idleGrace = null)
        {
            _exePath = exePathOverride ?? RclonePaths.EngineExePath;
            _configPath = configPathOverride ?? RclonePaths.ConfigFilePath;
            _cacheDir = cacheDirOverride ?? RclonePaths.CacheDirectory;
            _idleGrace = idleGrace ?? TimeSpan.FromSeconds(15);
        }

        public async Task<RcloneRcClient> EnsureStartedAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_rcClient != null && _process != null && !_process.HasExited)
            {
                CancelIdleWatchdog();
                return _rcClient;
            }

            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_rcClient != null && _process != null && !_process.HasExited)
                {
                    CancelIdleWatchdog();
                    return _rcClient;
                }

                if (!File.Exists(_exePath))
                {
                    throw new FileNotFoundException("rclone-kc.exe engine is not installed.", _exePath);
                }

                EnsureIsolatedConfigAndCache();

                string user = "kc-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
                string pass = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

                // Strict engine contract: never pass --rc, --rc-no-auth, --rc-serve, --rc-files, --rc-web-gui,
                // -L/--copy-links/--links, --password-command, or --metadata-mapper.
                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = Path.GetDirectoryName(_exePath) ?? RclonePaths.EngineDirectory
                };
                psi.ArgumentList.Add("rcd");
                psi.ArgumentList.Add("--rc-addr=127.0.0.1:0");
                psi.ArgumentList.Add($"--rc-user={user}");
                psi.ArgumentList.Add($"--rc-pass={pass}");
                psi.ArgumentList.Add($"--config={_configPath}");
                psi.ArgumentList.Add($"--cache-dir={_cacheDir}");
                psi.ArgumentList.Add("--use-json-log");

                var portTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                var job = new Win32JobObject();

                proc.ErrorDataReceived += (_, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    if (TryParseRcPortFromJsonLogLine(e.Data, out int port))
                    {
                        portTcs.TrySetResult(port);
                    }
                };
                proc.OutputDataReceived += (_, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    if (TryParseRcPortFromJsonLogLine(e.Data, out int port))
                    {
                        portTcs.TrySetResult(port);
                    }
                };
                proc.Exited += (_, _) =>
                {
                    portTcs.TrySetException(new InvalidOperationException("rclone-kc.exe exited before advertising its RC port."));
                    StateChanged?.Invoke();
                };

                if (!proc.Start())
                {
                    job.Dispose();
                    proc.Dispose();
                    throw new InvalidOperationException("Failed to start rclone-kc.exe process.");
                }

                if (job.IsValid)
                {
                    job.Assign(proc);
                }

                proc.BeginErrorReadLine();
                proc.BeginOutputReadLine();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                using var reg = timeoutCts.Token.Register(() =>
                    portTcs.TrySetException(new TimeoutException("Timed out waiting for rclone-kc.exe RC loopback port.")));

                int discoveredPort;
                try
                {
                    discoveredPort = await portTcs.Task.ConfigureAwait(false);
                }
                catch
                {
                    TryTerminate(proc, job);
                    throw;
                }

                _process = proc;
                _job = job;
                EphemeralRcPort = discoveredPort;
                _rcClient = new RcloneRcClient(discoveredPort, user, pass);
                CancelIdleWatchdog();
                StateChanged?.Invoke();
                return _rcClient;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public void IncrementActiveServes()
        {
            Interlocked.Increment(ref _activeServes);
            CancelIdleWatchdog();
        }

        public void DecrementActiveServes()
        {
            int val = Interlocked.Decrement(ref _activeServes);
            if (val < 0) Interlocked.Exchange(ref _activeServes, 0);
            ScheduleIdleShutdownIfEmpty();
        }

        public void IncrementActiveJobs()
        {
            Interlocked.Increment(ref _activeJobs);
            CancelIdleWatchdog();
        }

        public void DecrementActiveJobs()
        {
            int val = Interlocked.Decrement(ref _activeJobs);
            if (val < 0) Interlocked.Exchange(ref _activeJobs, 0);
            ScheduleIdleShutdownIfEmpty();
        }

        public async Task StopAsync(CancellationToken ct = default)
        {
            CancelIdleWatchdog();
            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await StopCoreAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public void StopSynchronously()
        {
            CancelIdleWatchdog();
            if (!_lifecycleLock.Wait(TimeSpan.FromSeconds(3)))
            {
                TryTerminate(_process, _job);
                _process = null;
                _job = null;
                _rcClient?.Dispose();
                _rcClient = null;
                EphemeralRcPort = 0;
                return;
            }

            try
            {
                var client = _rcClient;
                var proc = _process;
                var job = _job;
                _rcClient = null;
                _process = null;
                _job = null;
                EphemeralRcPort = 0;

                if (client != null && proc != null && !proc.HasExited)
                {
                    try
                    {
                        client.QuitAsync().Wait(TimeSpan.FromSeconds(2));
                        proc.WaitForExit(2000);
                    }
                    catch { }
                }

                client?.Dispose();
                TryTerminate(proc, job);
                StateChanged?.Invoke();
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        /// <summary>
        /// Parses an rclone --use-json-log line for the ephemeral loopback RC port advertised on startup.
        /// Example msg: "Serving remote control on http://127.0.0.1:54321/"
        /// </summary>
        internal static bool TryParseRcPortFromJsonLogLine(string line, out int port)
        {
            port = 0;
            if (string.IsNullOrWhiteSpace(line) || line[0] != '{') return false;

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("msg", out var msgProp) || msgProp.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                string? msg = msgProp.GetString();
                if (string.IsNullOrEmpty(msg) || !msg.StartsWith(ServingRcPrefix, StringComparison.Ordinal))
                {
                    return false;
                }

                string rest = msg.Substring(ServingRcPrefix.Length);
                int slashIdx = rest.IndexOf('/');
                string portText = slashIdx >= 0 ? rest.Substring(0, slashIdx) : rest;
                if (int.TryParse(portText.Trim(), out int parsed) && parsed is > 0 and <= 65535)
                {
                    port = parsed;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void EnsureIsolatedConfigAndCache()
        {
            string? cfgDir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(cfgDir) && !Directory.Exists(cfgDir))
            {
                Directory.CreateDirectory(cfgDir);
            }
            if (!File.Exists(_configPath))
            {
                File.WriteAllText(_configPath, string.Empty);
            }
            if (!Directory.Exists(_cacheDir))
            {
                Directory.CreateDirectory(_cacheDir);
            }
        }

        private void ScheduleIdleShutdownIfEmpty()
        {
            if (_disposed || !IsRunning) return;
            if (ActiveServeCount > 0 || ActiveJobCount > 0) return;

            CancelIdleWatchdog();
            var cts = new CancellationTokenSource();
            _idleWatchdogCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_idleGrace, cts.Token).ConfigureAwait(false);
                    if (ActiveServeCount == 0 && ActiveJobCount == 0)
                    {
                        await StopAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
            });
        }

        private void CancelIdleWatchdog()
        {
            var old = Interlocked.Exchange(ref _idleWatchdogCts, null);
            if (old != null)
            {
                try { old.Cancel(); } catch { }
                old.Dispose();
            }
        }

        private async Task StopCoreAsync(CancellationToken ct)
        {
            var client = _rcClient;
            var proc = _process;
            var job = _job;

            _rcClient = null;
            _process = null;
            _job = null;
            EphemeralRcPort = 0;

            if (client != null && proc != null && !proc.HasExited)
            {
                try
                {
                    using var quitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    quitCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await client.QuitAsync(quitCts.Token).ConfigureAwait(false);
                    proc.WaitForExit(2000);
                }
                catch { }
            }

            client?.Dispose();
            TryTerminate(proc, job);
            StateChanged?.Invoke();
        }

        private static void TryTerminate(Process? proc, Win32JobObject? job)
        {
            try
            {
                if (proc != null && !proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                }
            }
            catch { }
            finally
            {
                job?.Dispose();
                proc?.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopSynchronously();
            _lifecycleLock.Dispose();
        }
    }
}
