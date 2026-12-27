using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services
{
    public sealed class MentalExportCliOptions
    {
        public bool UseStdout { get; init; }
        public string? OutputPath { get; init; }
        public string? DeviceId { get; init; }

        public static bool TryParse(
            string[] args,
            bool isStdoutRedirected,
            out MentalExportCliOptions? options,
            out string? error)
        {
            options = null;
            error = null;

            bool useStdout = false;
            string? outPath = null;
            string? deviceId = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--export-for-mental", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (string.Equals(arg, "--stdout", StringComparison.OrdinalIgnoreCase))
                {
                    useStdout = true;
                }
                else if (string.Equals(arg, "--out", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        error = "Missing value for --out.";
                        return false;
                    }
                    outPath = args[++i].Trim('"');
                }
                else if (string.Equals(arg, "--device", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        error = "Missing value for --device.";
                        return false;
                    }
                    deviceId = args[++i].Trim('"');
                }
            }

            if (useStdout && !string.IsNullOrWhiteSpace(outPath))
            {
                error = "Specify either --stdout or --out, not both.";
                return false;
            }

            if (!useStdout && string.IsNullOrWhiteSpace(outPath))
            {
                error = "Specify --stdout (recommended) or --out <temp-file-path>.";
                return false;
            }

            if (useStdout)
            {
                if (!isStdoutRedirected)
                {
                    error = "--stdout requires redirected standard output.";
                    return false;
                }

                options = new MentalExportCliOptions
                {
                    UseStdout = true,
                    DeviceId = deviceId
                };
                return true;
            }

            if (!TryValidateTempOutputPath(outPath!, out string canonicalOut, out string pathError))
            {
                error = pathError;
                return false;
            }

            options = new MentalExportCliOptions
            {
                UseStdout = false,
                OutputPath = canonicalOut,
                DeviceId = deviceId
            };
            return true;
        }

        public static bool TryValidateTempOutputPath(string rawPath, out string canonicalPath, out string error)
        {
            canonicalPath = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                error = "Output path cannot be empty.";
                return false;
            }

            try
            {
                string fullOut = Path.GetFullPath(rawPath);
                string tempRoot = Path.GetFullPath(Path.GetTempPath());
                if (!tempRoot.EndsWith(Path.DirectorySeparatorChar))
                {
                    tempRoot += Path.DirectorySeparatorChar;
                }

                if (!fullOut.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
                {
                    error = "--out path must reside strictly inside the OS temp directory.";
                    return false;
                }

                if (Directory.Exists(fullOut) || fullOut.EndsWith(Path.DirectorySeparatorChar))
                {
                    error = "--out path must be a file path inside the OS temp directory.";
                    return false;
                }

                canonicalPath = fullOut;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Invalid --out path: {ex.Message}";
                return false;
            }
        }
    }

    public sealed class MentalExportRequest
    {
        public string PipeName { get; init; } = string.Empty;
        public string? DeviceId { get; init; }
    }

    public sealed class MentalExportPipeResponder : IDisposable
    {
        private readonly NamedPipeClientStream _client;
        private readonly StreamWriter _writer;
        private bool _disposed;

        private MentalExportPipeResponder(NamedPipeClientStream client)
        {
            _client = client;
            _writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
        }

        public static async Task<MentalExportPipeResponder?> TryConnectAsync(string pipeName, int timeoutMs = 2000)
        {
            try
            {
                var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                await client.ConnectAsync(timeoutMs).ConfigureAwait(false);
                return new MentalExportPipeResponder(client);
            }
            catch
            {
                return null;
            }
        }

        public async Task<bool> SendAsync(MentalExportRelayMessage message)
        {
            if (_disposed) return false;
            try
            {
                string json = JsonSerializer.Serialize(message, ConnectJsonContext.Default.MentalExportRelayMessage);
                await _writer.WriteLineAsync(json).ConfigureAwait(false);
                await _writer.FlushAsync().ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _writer.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
        }
    }

    public static class MentalExportRelayService
    {
        public const int ExitApproved = 0;
        public const int ExitCancelled = 1;
        public const int ExitInvalidArgs = 2;
        public const int ExitRuntimeError = 3;
        public const int ExitBusy = 4;

        public static string GeneratePipeName()
        {
            Span<byte> nonce = stackalloc byte[16];
            RandomNumberGenerator.Fill(nonce);
            return "KerkenezConnect_MentalExport_" + Convert.ToHexString(nonce).ToLowerInvariant();
        }

        public static NamedPipeServerStream CreateUserRestrictedPipeServer(string pipeName)
        {
            var pipeSecurity = new PipeSecurity();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    currentUser,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }

            return NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.In,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 4096,
                outBufferSize: 4096,
                pipeSecurity);
        }

        public static void WriteMentalExportRequestFile(string pipeName, string? deviceId, string? filePathOverride = null)
        {
            string target = filePathOverride ?? DaemonIpcService.MentalExportRequestFilePath;
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string content = string.IsNullOrWhiteSpace(deviceId)
                ? pipeName
                : $"{pipeName}|{deviceId}";
            string tmp = target + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            File.Move(tmp, target, overwrite: true);
        }

        public static MentalExportRequest? ConsumeMentalExportRequestFile(string? filePathOverride = null)
        {
            try
            {
                string target = filePathOverride ?? DaemonIpcService.MentalExportRequestFilePath;
                if (!File.Exists(target)) return null;

                string raw = File.ReadAllText(target, Encoding.UTF8).Trim();
                try { File.Delete(target); } catch { }

                if (string.IsNullOrWhiteSpace(raw)) return null;

                int sep = raw.IndexOf('|');
                if (sep < 0)
                {
                    return new MentalExportRequest { PipeName = raw };
                }

                string pipeName = raw.Substring(0, sep).Trim();
                string devId = raw.Substring(sep + 1).Trim();
                if (string.IsNullOrEmpty(pipeName)) return null;

                return new MentalExportRequest
                {
                    PipeName = pipeName,
                    DeviceId = string.IsNullOrEmpty(devId) ? null : devId
                };
            }
            catch
            {
                return null;
            }
        }

        public static void WritePayload(MentalExportCliOptions options, MentalExportPayload payload, Stream? stdoutOverride = null)
        {
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, ConnectJsonContext.Default.MentalExportPayload);

            if (options.UseStdout)
            {
                // WinExe: write raw UTF-8 directly to OpenStandardOutput(); never touch Console.OutputEncoding.
                Stream target = stdoutOverride ?? Console.OpenStandardOutput();
                target.Write(utf8, 0, utf8.Length);
                target.WriteByte((byte)'\n');
                target.Flush();
                return;
            }

            string outPath = options.OutputPath!;
            string? dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmp = outPath + ".tmp";
            File.WriteAllBytes(tmp, utf8);
            File.Move(tmp, outPath, overwrite: true);
        }

        public static void WriteStderr(string message)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(message + "\n");
                using var err = Console.OpenStandardError();
                err.Write(bytes, 0, bytes.Length);
                err.Flush();
            }
            catch { }
        }

        public static async Task<int> RunExistingUiRelayAsync(
            MentalExportCliOptions options,
            TimeSpan? ackTimeoutOverride = null,
            Action<string>? signalUiOverride = null,
            string? requestFileOverride = null,
            Stream? stdoutOverride = null,
            CancellationToken ct = default)
        {
            string pipeName = GeneratePipeName();
            TimeSpan ackTimeout = ackTimeoutOverride ?? TimeSpan.FromSeconds(4);

            try
            {
                using var server = CreateUserRestrictedPipeServer(pipeName);
                WriteMentalExportRequestFile(pipeName, options.DeviceId, requestFileOverride);

                if (signalUiOverride != null)
                {
                    signalUiOverride(pipeName);
                }
                else
                {
                    SignalExistingUiShowEvent();
                }

                // Phase 1: short connect + ack/busy handshake so close-races never hang indefinitely
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshakeCts.CancelAfter(ackTimeout);

                try
                {
                    await server.WaitForConnectionAsync(handshakeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    CleanupRequestFileIfOwned(pipeName, requestFileOverride);
                    WriteStderr("Timed out waiting for existing Kerkenez Connect window to accept export request.");
                    return ExitRuntimeError;
                }

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                string? firstLine;
                try
                {
                    firstLine = await reader.ReadLineAsync(handshakeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    WriteStderr("Timed out waiting for handshake acknowledgment from Kerkenez Connect.");
                    return ExitRuntimeError;
                }

                if (string.IsNullOrWhiteSpace(firstLine))
                {
                    return ExitCancelled;
                }

                var firstMsg = JsonSerializer.Deserialize(firstLine, ConnectJsonContext.Default.MentalExportRelayMessage);
                if (firstMsg == null)
                {
                    WriteStderr("Invalid handshake message received from Kerkenez Connect.");
                    return ExitRuntimeError;
                }

                if (string.Equals(firstMsg.Kind, "busy", StringComparison.OrdinalIgnoreCase))
                {
                    WriteStderr("Kerkenez Connect is busy with another export or modal dialog.");
                    return ExitBusy;
                }

                if (!string.Equals(firstMsg.Kind, "ack", StringComparison.OrdinalIgnoreCase))
                {
                    return HandleTerminalMessage(firstMsg, options, stdoutOverride);
                }

                // Phase 2: wait indefinitely for Approve / Cancel / Error / EOF while the user browses contacts
                string? resultLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(resultLine))
                {
                    // Existing MainForm closed/crashed mid-export
                    return ExitCancelled;
                }

                var resultMsg = JsonSerializer.Deserialize(resultLine, ConnectJsonContext.Default.MentalExportRelayMessage);
                if (resultMsg == null)
                {
                    WriteStderr("Invalid result message received from Kerkenez Connect.");
                    return ExitRuntimeError;
                }

                return HandleTerminalMessage(resultMsg, options, stdoutOverride);
            }
            catch (OperationCanceledException)
            {
                return ExitCancelled;
            }
            catch (Exception ex)
            {
                WriteStderr($"Mental export relay error: {ex.Message}");
                return ExitRuntimeError;
            }
        }

        private static int HandleTerminalMessage(MentalExportRelayMessage msg, MentalExportCliOptions options, Stream? stdoutOverride)
        {
            if (string.Equals(msg.Kind, "approved", StringComparison.OrdinalIgnoreCase) && msg.Payload != null)
            {
                WritePayload(options, msg.Payload, stdoutOverride);
                return ExitApproved;
            }

            if (string.Equals(msg.Kind, "busy", StringComparison.OrdinalIgnoreCase))
            {
                WriteStderr("Kerkenez Connect is busy with another export or modal dialog.");
                return ExitBusy;
            }

            if (string.Equals(msg.Kind, "error", StringComparison.OrdinalIgnoreCase))
            {
                WriteStderr(msg.Error ?? "Kerkenez Connect reported an export error.");
                return ExitRuntimeError;
            }

            return ExitCancelled;
        }

        private static void CleanupRequestFileIfOwned(string pipeName, string? filePathOverride)
        {
            try
            {
                string target = filePathOverride ?? DaemonIpcService.MentalExportRequestFilePath;
                if (!File.Exists(target)) return;
                string raw = File.ReadAllText(target, Encoding.UTF8).Trim();
                if (raw.StartsWith(pipeName, StringComparison.Ordinal))
                {
                    File.Delete(target);
                }
            }
            catch { }
        }

        private static void SignalExistingUiShowEvent()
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
            }
            catch { }
        }
    }
}
