using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KerkenezConnect.Services.Display.Transport
{
    public readonly record struct AdbTrackedDevice(string Serial, string State);

    /// <summary>
    /// Pure C# ADB smart-socket client speaking directly to 127.0.0.1:5037.
    /// Supports push-based host:track-devices (zero polling), shell commands, and TCP forwards.
    /// </summary>
    public sealed class AdbClientProtocol
    {
        public const int AdbServerPort = 5037;
        public const int DisplayUsbReverseControlPort = 1769;
        public const string CompanionPackage = "dev.kerkenez.connect.display";
        public const string CompanionActivity = "dev.kerkenez.connect.display/.MainActivity";

        public static string DefaultToolsDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "Kerkenez",
            "connect",
            "VirtualDisplayDriver",
            "tools");

        public static string? LocateAdbExecutable()
        {
            string localTool = Path.Combine(DefaultToolsDir, "adb.exe");
            if (File.Exists(localTool)) return localTool;

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string candidate = Path.Combine(segment.Trim(), "adb.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
            }
            return null;
        }

        public static bool IsAdbAvailable() => LocateAdbExecutable() != null;

        public static async Task<bool> EnsureServerRunningAsync(CancellationToken ct = default)
        {
            if (await IsServerReachableAsync(ct).ConfigureAwait(false))
            {
                return true;
            }

            string? adbExe = LocateAdbExecutable();
            if (adbExe == null) return false;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = adbExe,
                    Arguments = "start-server",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return false;
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                return await IsServerReachableAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        public static async Task<bool> IsServerReachableAsync(CancellationToken ct = default)
        {
            try
            {
                using var tcp = new TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(600);
                await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, timeoutCts.Token).ConfigureAwait(false);
                var stream = tcp.GetStream();
                await SendCommandAsync(stream, "host:version", timeoutCts.Token).ConfigureAwait(false);
                return await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Opens a persistent host:track-devices push stream and invokes onUpdate whenever ADB devices change.
        /// </summary>
        public static async Task TrackDevicesAsync(Action<IReadOnlyList<AdbTrackedDevice>> onUpdate, CancellationToken ct)
        {
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, ct).ConfigureAwait(false);
            using var stream = tcp.GetStream();

            await SendCommandAsync(stream, "host:track-devices", ct).ConfigureAwait(false);
            if (!await ReadOkayAsync(stream, ct).ConfigureAwait(false))
            {
                throw new IOException("ADB server rejected host:track-devices.");
            }

            byte[] lenBuf = new byte[4];
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false)) break;
                string hexLen = Encoding.ASCII.GetString(lenBuf);
                int bodyLen = Convert.ToInt32(hexLen, 16);
                string body = string.Empty;
                if (bodyLen > 0)
                {
                    byte[] bodyBuf = new byte[bodyLen];
                    if (!await ReadExactAsync(stream, bodyBuf, ct).ConfigureAwait(false)) break;
                    body = Encoding.UTF8.GetString(bodyBuf);
                }

                onUpdate(ParseDeviceList(body));
            }
        }

        public static List<AdbTrackedDevice> ParseDeviceList(string payload)
        {
            var list = new List<AdbTrackedDevice>();
            if (string.IsNullOrWhiteSpace(payload)) return list;

            foreach (string rawLine in payload.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                string serial = line.Substring(0, tab).Trim();
                string state = line.Substring(tab + 1).Trim();
                list.Add(new AdbTrackedDevice(serial, state));
            }
            return list;
        }

        public static async Task<string> ShellAsync(string serial, string command, int timeoutMs = 4000, CancellationToken ct = default)
        {
            using var tcp = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, timeoutCts.Token).ConfigureAwait(false);
            using var stream = tcp.GetStream();

            await SendCommandAsync(stream, $"host:transport:{serial}", timeoutCts.Token).ConfigureAwait(false);
            if (!await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false))
            {
                throw new IOException($"ADB transport failed for {serial}.");
            }

            await SendCommandAsync(stream, $"shell:{command}", timeoutCts.Token).ConfigureAwait(false);
            if (!await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false))
            {
                throw new IOException($"ADB shell command failed: {command}");
            }

            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            while (true)
            {
                int n = await stream.ReadAsync(buf, timeoutCts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
            }
            return Encoding.UTF8.GetString(ms.ToArray()).Trim();
        }

        public static async Task<int> ForwardTcpAsync(string serial, int localPort, int remotePort, CancellationToken ct = default)
        {
            if (localPort == 0)
            {
                // Pick a free ephemeral localhost port
                using var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                localPort = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
            }

            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, ct).ConfigureAwait(false);
            using var stream = tcp.GetStream();

            string cmd = $"host-serial:{serial}:forward:tcp:{localPort};tcp:{remotePort}";
            await SendCommandAsync(stream, cmd, ct).ConfigureAwait(false);
            if (!await ReadOkayAsync(stream, ct).ConfigureAwait(false))
            {
                // Fallback: try non-response error string consumed inside ReadOkayAsync
                throw new IOException($"ADB forward tcp:{localPort} -> tcp:{remotePort} failed on {serial}.");
            }
            return localPort;
        }

        public static async Task KillForwardAsync(string serial, int localPort, CancellationToken ct = default)
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(1500);
                await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, timeoutCts.Token).ConfigureAwait(false);
                using var stream = tcp.GetStream();
                await SendCommandAsync(stream, $"host-serial:{serial}:killforward:tcp:{localPort}", timeoutCts.Token).ConfigureAwait(false);
                _ = await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        public static async Task<bool> ReverseTcpAsync(string serial, int remoteAndroidPort, int localPcPort, CancellationToken ct = default)
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(2500);
                await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, timeoutCts.Token).ConfigureAwait(false);
                using var stream = tcp.GetStream();

                await SendCommandAsync(stream, $"host:transport:{serial}", timeoutCts.Token).ConfigureAwait(false);
                if (!await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false)) return false;

                await SendCommandAsync(stream, $"reverse:forward:tcp:{remoteAndroidPort};tcp:{localPcPort}", timeoutCts.Token).ConfigureAwait(false);
                if (!await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false)) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task KillReverseAsync(string serial, int remoteAndroidPort, CancellationToken ct = default)
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(1500);
                await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, timeoutCts.Token).ConfigureAwait(false);
                using var stream = tcp.GetStream();

                await SendCommandAsync(stream, $"host:transport:{serial}", timeoutCts.Token).ConfigureAwait(false);
                if (!await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false)) return;

                await SendCommandAsync(stream, $"reverse:killforward:tcp:{remoteAndroidPort}", timeoutCts.Token).ConfigureAwait(false);
                _ = await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        public static async Task<bool> IsCompanionAppInstalledAsync(string serial, CancellationToken ct = default)
        {
            try
            {
                string output = await ShellAsync(serial, $"pm path {CompanionPackage}", 3000, ct).ConfigureAwait(false);
                return output.StartsWith("package:", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static async Task<List<AdbTrackedDevice>> ListDevicesAsync(CancellationToken ct = default)
        {
            using var tcp = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2000);
            await tcp.ConnectAsync(IPAddress.Loopback, AdbServerPort, timeoutCts.Token).ConfigureAwait(false);
            using var stream = tcp.GetStream();

            await SendCommandAsync(stream, "host:devices", timeoutCts.Token).ConfigureAwait(false);
            if (!await ReadOkayAsync(stream, timeoutCts.Token).ConfigureAwait(false))
            {
                return new List<AdbTrackedDevice>();
            }

            byte[] lenBuf = new byte[4];
            if (!await ReadExactAsync(stream, lenBuf, timeoutCts.Token).ConfigureAwait(false))
            {
                return new List<AdbTrackedDevice>();
            }
            int bodyLen = Convert.ToInt32(Encoding.ASCII.GetString(lenBuf), 16);
            if (bodyLen <= 0)
            {
                return new List<AdbTrackedDevice>();
            }
            byte[] bodyBuf = new byte[bodyLen];
            if (!await ReadExactAsync(stream, bodyBuf, timeoutCts.Token).ConfigureAwait(false))
            {
                return new List<AdbTrackedDevice>();
            }
            return ParseDeviceList(Encoding.UTF8.GetString(bodyBuf));
        }

        public static async Task<string> GetDeviceModelAsync(string serial, CancellationToken ct = default)
        {
            try
            {
                string model = await ShellAsync(serial, "getprop ro.product.model", 2500, ct).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(model) ? serial : model;
            }
            catch
            {
                return serial;
            }
        }

        public static async Task<string> GetFriendlyDeviceNameAsync(string serial, string fallbackModel, CancellationToken ct = default)
        {
            try
            {
                string devName = await ShellAsync(serial, "settings get global device_name", 2000, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(devName) && !string.Equals(devName, "null", StringComparison.OrdinalIgnoreCase))
                {
                    return devName.Trim();
                }
            }
            catch { }

            try
            {
                string marketName = await ShellAsync(serial, "getprop ro.product.marketname", 2000, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(marketName) && !string.Equals(marketName, "null", StringComparison.OrdinalIgnoreCase))
                {
                    return marketName.Trim();
                }
            }
            catch { }

            return fallbackModel;
        }

        public static async Task<bool> LaunchCompanionAppAsync(string serial, bool autoConnect, CancellationToken ct = default)
        {
            try
            {
                string extra = autoConnect ? " --ez auto_connect true" : "";
                string output = await ShellAsync(serial, $"am start -n {CompanionActivity}{extra}", 4000, ct).ConfigureAwait(false);
                return !output.Contains("Error", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static async Task<(bool Success, string Output)> InstallApkAsync(string serial, string apkPath, CancellationToken ct = default)
        {
            string? adbExe = LocateAdbExecutable();
            if (adbExe == null) return (false, "ADB executable not found.");
            if (!File.Exists(apkPath)) return (false, $"APK file not found: {apkPath}");

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = adbExe,
                    Arguments = $"-s \"{serial}\" install -r \"{apkPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return (false, "Failed to start adb install.");
                string stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
                string stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                string combined = (stdout + "\n" + stderr).Trim();
                bool ok = proc.ExitCode == 0 && combined.Contains("Success", StringComparison.OrdinalIgnoreCase);
                return (ok, combined);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private static async Task SendCommandAsync(NetworkStream stream, string command, CancellationToken ct)
        {
            byte[] payload = Encoding.UTF8.GetBytes(command);
            byte[] full = Encoding.ASCII.GetBytes($"{payload.Length:X4}{command}");
            await stream.WriteAsync(full, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task<bool> ReadOkayAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] status = new byte[4];
            if (!await ReadExactAsync(stream, status, ct).ConfigureAwait(false)) return false;
            string s = Encoding.ASCII.GetString(status);
            if (s == "OKAY") return true;
            if (s == "FAIL")
            {
                byte[] lenBuf = new byte[4];
                if (await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
                {
                    int msgLen = Convert.ToInt32(Encoding.ASCII.GetString(lenBuf), 16);
                    if (msgLen > 0 && msgLen <= 65536)
                    {
                        byte[] msg = new byte[msgLen];
                        _ = await ReadExactAsync(stream, msg, ct).ConfigureAwait(false);
                    }
                }
            }
            return false;
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.Slice(offset), ct).ConfigureAwait(false);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }
    }
}
