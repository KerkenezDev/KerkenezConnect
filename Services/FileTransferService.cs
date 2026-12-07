using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Network;

namespace KerkenezConnect.Services
{
    public class FileTransferService
    {
        private readonly CertificateService _certificateService;
        private readonly ConfigService _configService;

        public FileTransferService(CertificateService certificateService, ConfigService configService)
        {
            _certificateService = certificateService;
            _configService = configService;
        }

        /// <summary>
        /// Sends a file to the specified device using the KDE Connect kdeconnect.share.request payload protocol.
        /// </summary>
        public async Task<bool> SendFileToDeviceAsync(
            string filePath,
            DeviceSession session,
            Action<string, string, ToastIcon>? notifyCallback = null)
        {
            if (!File.Exists(filePath))
            {
                notifyCallback?.Invoke("File Not Found", $"File \"{filePath}\" does not exist.", ToastIcon.Warning);
                return false;
            }

            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "send_file",
                    DeviceId = session.DeviceId,
                    Text = filePath
                });
                notifyCallback?.Invoke("Sending File", $"Sending \"{Path.GetFileName(filePath)}\" to {session.DeviceName}...", ToastIcon.Info);
                return true;
            }

            var fi = new FileInfo(filePath);
            string fileName = fi.Name;
            long fileSize = fi.Length;

            notifyCallback?.Invoke("Sending File", $"Sending \"{fileName}\" to {session.DeviceName}...", ToastIcon.Info);
            EventBus.Publish(new LogMessageEvent("INFO", "SHARE", $"[→] Sending \"{fileName}\" ({fileSize} bytes) to {session.DeviceName}..."));

            TcpListener? listener = null;
            try
            {
                // 1. Allocate an ephemeral TCP port in standard KDE Connect range (1717-1764)
                int localPort = 0;
                for (int p = 1717; p <= 1764; p++)
                {
                    try
                    {
                        var candidate = new TcpListener(IPAddress.Any, p);
                        candidate.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        candidate.Start();
                        listener = candidate;
                        localPort = p;
                        break;
                    }
                    catch { }
                }

                if (listener == null)
                {
                    listener = new TcpListener(IPAddress.Any, 0);
                    listener.Start();
                    localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                }

                EventBus.Publish(new LogMessageEvent("DEBUG", "SHARE", $"[→] Payload server listening on port {localPort} for {session.DeviceName}"));

                var body = new ShareRequestBody
                {
                    Filename = fileName,
                    Open = false,
                    LastModified = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds()
                };

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

                // 2. Send the kdeconnect.share.request packet with payloadTransferInfo
                if (session.Channel == null) return false;
                await session.Channel.SendPacketAsync(
                    "kdeconnect.share.request",
                    body,
                    cts.Token,
                    payloadSize: fileSize,
                    payloadPort: localPort);

                EventBus.Publish(new LogMessageEvent("DEBUG", "SHARE", $"[→] Sent kdeconnect.share.request to {session.DeviceName}, awaiting payload connection..."));

                // 3. Accept incoming TCP connection from the target device
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                client.SendTimeout = 60000;
                client.ReceiveTimeout = 60000;

                EventBus.Publish(new LogMessageEvent("DEBUG", "SHARE", $"[→] Accepted payload TCP connection from {client.Client.RemoteEndPoint}"));

                using var netStream = client.GetStream();
                using var sslStream = new SslStream(netStream, false);
                await sslStream.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificateService.Certificate,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true
                    });

                EventBus.Publish(new LogMessageEvent("DEBUG", "SHARE", $"[→] TLS handshake authenticated, streaming file bytes..."));

                // 4. Stream file content over the TLS socket using pooled 64KB buffer
                using var fileStream = File.OpenRead(filePath);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                long totalSent = 0;
                try
                {
                    int bytesRead;
                    while ((bytesRead = await fileStream.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                    {
                        await sslStream.WriteAsync(buffer, 0, bytesRead, cts.Token);
                        totalSent += bytesRead;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await sslStream.FlushAsync(cts.Token);

                notifyCallback?.Invoke("File Sent", $"Successfully sent \"{fileName}\" to {session.DeviceName}.", ToastIcon.Info);
                EventBus.Publish(new LogMessageEvent("INFO", "SHARE", $"[✓] Completed transfer of \"{fileName}\" ({totalSent}/{fileSize} bytes) to {session.DeviceName}"));
                return true;
            }
            catch (Exception ex)
            {
                notifyCallback?.Invoke("Transfer Failed", $"Failed to send \"{fileName}\" to {session.DeviceName}:\r\n{ex.Message}", ToastIcon.Error);
                EventBus.Publish(new LogMessageEvent("ERROR", "SHARE", $"[✗] Failed to transfer \"{fileName}\" to {session.DeviceName}: {ex.Message}"));
                return false;
            }
            finally
            {
                try { listener?.Stop(); } catch { }
            }
        }

        /// <summary>
        /// Handles incoming kdeconnect.share.request packets (files, links, or text sent from the remote device).
        /// </summary>
        public async Task HandleIncomingShareRequestAsync(
            DeviceSession session,
            JsonElement body,
            long? payloadSize,
            int? payloadPort)
        {
            // 1. Check if the share request is a URL
            if (body.TryGetProperty("url", out var urlProp) && !string.IsNullOrWhiteSpace(urlProp.GetString()))
            {
                string url = urlProp.GetString()!;
                EventBus.Publish(new LogMessageEvent("INFO", "SHARE", $"[*] Received URL from {session.DeviceName}: {url}"));
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    NotificationService.ShowToast("Link Received", $"Opened URL from {session.DeviceName}:\r\n{url}", "Kerkenez Connect");
                }
                catch (Exception ex)
                {
                    EventBus.Publish(new LogMessageEvent("WARN", "SHARE", $"[!] Could not open URL: {ex.Message}"));
                }
                return;
            }

            // 2. Check if the share request is plain text
            if (body.TryGetProperty("text", out var textProp) && !string.IsNullOrWhiteSpace(textProp.GetString()) && !payloadPort.HasValue)
            {
                string text = textProp.GetString()!;
                EventBus.Publish(new LogMessageEvent("INFO", "SHARE", $"[*] Received shared text from {session.DeviceName}"));
                try
                {
                    NativeMethods.TrySetClipboardText(text);
                    NotificationService.ShowToast("Text Received", $"Copied text from {session.DeviceName} to clipboard.", "Kerkenez Connect");
                }
                catch { }
                return;
            }

            // 3. File payload transfer
            string fileName = "received_file";
            if (body.TryGetProperty("filename", out var fnProp) && !string.IsNullOrWhiteSpace(fnProp.GetString()))
            {
                fileName = Path.GetFileName(fnProp.GetString()!);
            }

            if (!payloadPort.HasValue || payloadPort.Value <= 0)
            {
                EventBus.Publish(new LogMessageEvent("WARN", "SHARE", $"[!] Incoming share request for \"{fileName}\" from {session.DeviceName} did not specify a payloadTransferInfo port."));
                return;
            }

            string destinationDir = _configService.Settings.IncomingFilesPath;
            if (string.IsNullOrWhiteSpace(destinationDir))
            {
                destinationDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            }

            try
            {
                if (!Directory.Exists(destinationDir))
                {
                    Directory.CreateDirectory(destinationDir);
                }
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("ERROR", "SHARE", $"[✗] Failed to create download directory \"{destinationDir}\": {ex.Message}"));
                destinationDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                Directory.CreateDirectory(destinationDir);
            }

            // Prevent overwriting existing files (add (1), (2), etc.)
            string targetFilePath = Path.Combine(destinationDir, fileName);
            if (File.Exists(targetFilePath))
            {
                string nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
                string ext = Path.GetExtension(fileName);
                int counter = 1;
                do
                {
                    targetFilePath = Path.Combine(destinationDir, $"{nameWithoutExt} ({counter}){ext}");
                    counter++;
                } while (File.Exists(targetFilePath));
            }

            string savedName = Path.GetFileName(targetFilePath);
            EventBus.Publish(new LogMessageEvent("INFO", "SHARE", $"[←] Incoming file \"{savedName}\" ({payloadSize?.ToString() ?? "unknown"} bytes) from {session.DeviceName} at {session.RemoteEndPoint.Address}:{payloadPort.Value}..."));
            NotificationService.ShowToast("Receiving File", $"Receiving \"{savedName}\" from {session.DeviceName}...", "Kerkenez Connect");

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                using var tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(session.RemoteEndPoint.Address, payloadPort.Value, cts.Token);
                tcpClient.SendTimeout = 60000;
                tcpClient.ReceiveTimeout = 60000;

                using var netStream = tcpClient.GetStream();
                using var sslStream = new SslStream(netStream, false);

                await sslStream.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = session.DeviceId,
                        ClientCertificates = new X509CertificateCollection { _certificateService.Certificate },
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true,
                        LocalCertificateSelectionCallback = (sender, targetHost, localCerts, remoteCert, acceptableIssuers) => _certificateService.Certificate
                    },
                    cts.Token);

                long totalReceived = 0;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    using var fileStream = new FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                    int bytesRead;
                    while ((bytesRead = await sslStream.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                    {
                        await fileStream.WriteAsync(buffer, 0, bytesRead, cts.Token);
                        totalReceived += bytesRead;
                        if (payloadSize.HasValue && payloadSize.Value > 0 && totalReceived >= payloadSize.Value)
                        {
                            break;
                        }
                    }
                    await fileStream.FlushAsync(cts.Token);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                if (body.TryGetProperty("lastModified", out var lmProp) && lmProp.TryGetInt64(out var lmVal) && lmVal > 0)
                {
                    try
                    {
                        File.SetLastWriteTimeUtc(targetFilePath, DateTimeOffset.FromUnixTimeMilliseconds(lmVal).UtcDateTime);
                    }
                    catch { }
                }

                NotificationService.ShowToast("File Received", $"Successfully saved \"{savedName}\" to Downloads.", "Kerkenez Connect", ToastIcon.Info);
                EventBus.Publish(new LogMessageEvent("INFO", "SHARE", $"[✓] Successfully downloaded \"{savedName}\" ({totalReceived} bytes) from {session.DeviceName} into \"{targetFilePath}\""));
            }
            catch (Exception ex)
            {
                NotificationService.ShowToast("Download Failed", $"Failed to receive \"{savedName}\" from {session.DeviceName}:\r\n{ex.Message}", "Kerkenez Connect", ToastIcon.Error);
                EventBus.Publish(new LogMessageEvent("ERROR", "SHARE", $"[✗] Failed to download \"{savedName}\" from {session.DeviceName}: {ex.Message}"));

                // Clean up incomplete file
                try
                {
                    if (File.Exists(targetFilePath)) File.Delete(targetFilePath);
                }
                catch { }
            }
        }
    }
}

