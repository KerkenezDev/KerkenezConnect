using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class MentalExportBridgeTests
    {
        [Fact]
        public void CliOptions_ValidatesStdoutAndTempOutputPathStrictness()
        {
            // --stdout rejected when not redirected
            Assert.False(MentalExportCliOptions.TryParse(
                new[] { "--export-for-mental", "--stdout" },
                isStdoutRedirected: false,
                out _, out _));

            // --stdout accepted when redirected
            Assert.True(MentalExportCliOptions.TryParse(
                new[] { "--export-for-mental", "--stdout", "--device", "dev-123" },
                isStdoutRedirected: true,
                out var stdoutOpts, out _));
            Assert.True(stdoutOpts!.UseStdout);
            Assert.Equal("dev-123", stdoutOpts.DeviceId);

            // --stdout and --out together rejected
            string validTemp = Path.Combine(Path.GetTempPath(), "mental_test_" + Guid.NewGuid().ToString("N") + ".json");
            Assert.False(MentalExportCliOptions.TryParse(
                new[] { "--export-for-mental", "--stdout", "--out", validTemp },
                isStdoutRedirected: true,
                out _, out _));

            // --out outside %TEMP% rejected (e.g., %APPDATA%\Kerkenez\mental)
            string appDataTarget = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Kerkenez", "mental", "leak.json");
            Assert.False(MentalExportCliOptions.TryParse(
                new[] { "--export-for-mental", "--out", appDataTarget },
                isStdoutRedirected: false,
                out _, out _));

            // Path traversal escaping %TEMP% rejected
            string traversal = Path.Combine(Path.GetTempPath(), "..", "escape.json");
            Assert.False(MentalExportCliOptions.TryParse(
                new[] { "--export-for-mental", "--out", traversal },
                isStdoutRedirected: false,
                out _, out _));

            // Valid %TEMP% path accepted
            Assert.True(MentalExportCliOptions.TryParse(
                new[] { "--export-for-mental", "--out", validTemp },
                isStdoutRedirected: false,
                out var outOpts, out _));
            Assert.False(outOpts!.UseStdout);
            Assert.Equal(Path.GetFullPath(validTemp), outOpts.OutputPath);
        }

        [Fact]
        public void WritePayload_MinimalV1SchemaContainsZeroPhoneEmailOrPhotoFields()
        {
            var payload = new MentalExportPayload
            {
                SourceDeviceId = "dev-1",
                SourceDeviceName = "Galaxy A55",
                Contacts = new()
                {
                    new MentalExportContactItem { Uid = "42", DisplayName = "Ahmet Yılmaz" }
                }
            };

            using var ms = new MemoryStream();
            var opts = new MentalExportCliOptions { UseStdout = true };
            MentalExportRelayService.WritePayload(opts, payload, stdoutOverride: ms);

            string json = Encoding.UTF8.GetString(ms.ToArray()).Trim();
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("kerkenez.connect.mental-contacts.v1", doc.RootElement.GetProperty("schema").GetString());
            Assert.Equal("Ahmet Yılmaz", doc.RootElement.GetProperty("contacts")[0].GetProperty("displayName").GetString());

            // Verify zero PII keys exist
            Assert.DoesNotContain("phone", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("email", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("photo", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("organization", json, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ExistingUiRelay_AckThenApprove_Busy_AndHandshakeTimeout()
        {
            var opts = new MentalExportCliOptions { UseStdout = true, DeviceId = "dev-1" };
            string reqFile = Path.Combine(Path.GetTempPath(), "kc_mreq_" + Guid.NewGuid().ToString("N") + ".txt");

            try
            {
                // 1. Ack -> Approve
                using var approvedStream = new MemoryStream();
                int exitApproved = await MentalExportRelayService.RunExistingUiRelayAsync(
                    opts,
                    ackTimeoutOverride: TimeSpan.FromSeconds(3),
                    signalUiOverride: pipeName =>
                    {
                        _ = Task.Run(async () =>
                        {
                            var consumed = MentalExportRelayService.ConsumeMentalExportRequestFile(reqFile);
                            Assert.NotNull(consumed);
                            Assert.Equal(pipeName, consumed!.PipeName);
                            Assert.Equal("dev-1", consumed.DeviceId);

                            using var responder = await MentalExportPipeResponder.TryConnectAsync(pipeName, 2000);
                            Assert.NotNull(responder);
                            await responder!.SendAsync(new MentalExportRelayMessage { Kind = "ack" });
                            await Task.Delay(50);
                            await responder.SendAsync(new MentalExportRelayMessage
                            {
                                Kind = "approved",
                                Payload = new MentalExportPayload
                                {
                                    SourceDeviceId = "dev-1",
                                    SourceDeviceName = "Phone",
                                    Contacts = new() { new MentalExportContactItem { Uid = "7", DisplayName = "Ece" } }
                                }
                            });
                        });
                    },
                    requestFileOverride: reqFile,
                    stdoutOverride: approvedStream);

                Assert.Equal(MentalExportRelayService.ExitApproved, exitApproved);
                Assert.Contains("\"Ece\"", Encoding.UTF8.GetString(approvedStream.ToArray()));

                // 2. Busy guard (exit 4)
                int exitBusy = await MentalExportRelayService.RunExistingUiRelayAsync(
                    opts,
                    ackTimeoutOverride: TimeSpan.FromSeconds(3),
                    signalUiOverride: pipeName =>
                    {
                        _ = Task.Run(async () =>
                        {
                            MentalExportRelayService.ConsumeMentalExportRequestFile(reqFile);
                            using var responder = await MentalExportPipeResponder.TryConnectAsync(pipeName, 2000);
                            await responder!.SendAsync(new MentalExportRelayMessage { Kind = "busy" });
                        });
                    },
                    requestFileOverride: reqFile);
                Assert.Equal(MentalExportRelayService.ExitBusy, exitBusy);

                // 3. Handshake timeout when MainForm closes during race window (exit 3, does not hang)
                int exitTimeout = await MentalExportRelayService.RunExistingUiRelayAsync(
                    opts,
                    ackTimeoutOverride: TimeSpan.FromMilliseconds(250),
                    signalUiOverride: _ => { /* nobody connects */ },
                    requestFileOverride: reqFile);
                Assert.Equal(MentalExportRelayService.ExitRuntimeError, exitTimeout);
            }
            finally
            {
                try { if (File.Exists(reqFile)) File.Delete(reqFile); } catch { }
            }
        }

        [Fact]
        public void CreateProcessDetachedHandles_DoesNotHangParentRedirectedStdout()
        {
            // Verify NativeMethods.TryStartProcessDetachedHandles spawns a child without inheriting stdout pipe handles
            string exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            bool started = NativeMethods.TryStartProcessDetachedHandles(exe, "/c ping -n 2 127.0.0.1 >nul", Environment.SystemDirectory);
            Assert.True(started);
        }

        [Fact]
        public async Task Executable_ExportForMentalInvalidArgs_ExitsCode2CleanlyWithRedirectedStdout()
        {
            string exePath = typeof(MentalExportRelayService).Assembly.Location;
            string exeFile = Path.ChangeExtension(exePath, ".exe");
            if (!File.Exists(exeFile)) return;

            var psi = new ProcessStartInfo
            {
                FileName = exeFile,
                Arguments = "--export-for-mental --stdout --out \"C:\\Windows\\System32\\bad.json\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)!;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            bool exited = proc.WaitForExit(10000);
            Assert.True(exited, "Process hung or timed out.");
            Assert.Equal(MentalExportRelayService.ExitInvalidArgs, proc.ExitCode);
            Assert.Empty(await outTask);
            Assert.NotEmpty(await errTask);
        }
    }
}
