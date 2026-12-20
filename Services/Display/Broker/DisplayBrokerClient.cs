using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display.Driver;

namespace KerkenezConnect.Services.Display.Broker
{
    /// <summary>
    /// Non-elevated client that starts KerkenezDisplayBroker on demand (zero UAC via user-SID DACL)
    /// and invokes strictly allowlisted display commands over \\.\pipe\KerkenezDisplayBroker.
    /// </summary>
    public static class DisplayBrokerClient
    {
        public static async Task<DisplayBrokerResponse> SendAsync(DisplayBrokerRequest request, int timeoutMs = 6000, CancellationToken ct = default)
        {
            if (!EnsureBrokerStarted(out string? startErr))
            {
                return new DisplayBrokerResponse
                {
                    Ok = false,
                    ErrorCode = DisplayErrorCodes.DriverError,
                    Message = startErr ?? "Failed to start KerkenezDisplayBroker service."
                };
            }

            using var pipe = new NamedPipeClientStream(".", VddInstallerService.BrokerPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            await pipe.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);

            string json = JsonSerializer.Serialize(request, ConnectJsonContext.Default.DisplayBrokerRequest);
            await writer.WriteLineAsync(json).ConfigureAwait(false);

            string? respLine = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(respLine))
            {
                return new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.DriverError, Message = "Broker returned empty response." };
            }

            return JsonSerializer.Deserialize(respLine, ConnectJsonContext.Default.DisplayBrokerResponse)
                ?? new DisplayBrokerResponse { Ok = false, ErrorCode = DisplayErrorCodes.DriverError, Message = "Invalid broker response." };
        }

        public static bool EnsureBrokerStarted(out string? error)
        {
            error = null;
            IntPtr scm = VddNativeInterop.OpenSCManagerW(null, null, VddNativeInterop.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                error = $"OpenSCManagerW failed: {Marshal.GetLastWin32Error()}";
                return false;
            }

            try
            {
                IntPtr svc = VddNativeInterop.OpenServiceW(scm, VddInstallerService.BrokerServiceName,
                    VddNativeInterop.SERVICE_START | VddNativeInterop.SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero)
                {
                    error = "KerkenezDisplayBroker service is not installed.";
                    return false;
                }

                try
                {
                    if (VddNativeInterop.QueryServiceStatus(svc, out var st) && st.dwCurrentState == VddNativeInterop.SERVICE_RUNNING)
                    {
                        return true;
                    }

                    if (!VddNativeInterop.StartServiceW(svc, 0, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != VddNativeInterop.ERROR_SERVICE_ALREADY_RUNNING)
                        {
                            error = $"StartServiceW failed: {err}";
                            return false;
                        }
                    }

                    for (int i = 0; i < 40; i++)
                    {
                        if (VddNativeInterop.QueryServiceStatus(svc, out st) && st.dwCurrentState == VddNativeInterop.SERVICE_RUNNING)
                        {
                            return true;
                        }
                        Thread.Sleep(100);
                    }

                    error = "Timed out waiting for KerkenezDisplayBroker to start.";
                    return false;
                }
                finally
                {
                    VddNativeInterop.CloseServiceHandle(svc);
                }
            }
            finally
            {
                VddNativeInterop.CloseServiceHandle(scm);
            }
        }
    }
}
