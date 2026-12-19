using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.NearbyShare.LocalSend
{
    /// <summary>
    /// Minimal embedded HTTPS/1.1 server for LocalSend v2.1 using pure TcpListener + SslStream.
    /// Zero Kestrel / ASP.NET bloat; supports Content-Length and Transfer-Encoding: chunked streaming
    /// directly to .part files with SHA-256 verification and strict path traversal hardening.
    /// </summary>
    internal sealed class LocalSendServer : IDisposable
    {
        private const int MaxHeaderBytes = 32 * 1024;
        private const int MaxJsonBodyBytes = 4 * 1024 * 1024;
        private const int MaxConcurrentConnections = 8;
        private const int MaxConcurrentSessions = 2;
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromMinutes(2);

        private sealed class IncomingSession
        {
            public required string SessionId { get; init; }
            public required string TransferId { get; init; }
            public required string RootDirectory { get; init; }
            public required NearbyTransferDto Dto { get; init; }
            public required Dictionary<string, LocalSendFileDto> Files { get; init; }
            public required Dictionary<string, string> ResolvedPaths { get; init; }
            public required Dictionary<string, string> Tokens { get; init; }
            public required HashSet<string> CompletedFileIds { get; init; }
            public required HashSet<string> ActivePartFiles { get; init; }
            public required CancellationTokenSource Cts { get; init; }
            public long CompletedBytes;
            public TaskCompletionSource<bool>? ApprovalTcs { get; init; }
            public readonly object Sync = new();
        }

        private readonly Func<X509Certificate2> _getCertificate;
        private readonly Func<LocalSendInfoDto> _getLocalInfo;
        private readonly Func<string> _getIncomingDirectory;
        private readonly Func<(bool RequirePin, string Pin)> _getPinConfig;
        private readonly Action<LocalSendInfoDto, string, int> _onPeerRegistered;
        private readonly Action<NearbyTransferDto> _onIncomingRequested;
        private readonly Action<NearbyTransferDto> _onTransferUpdated;
        private readonly SemaphoreSlim _connectionGate = new(MaxConcurrentConnections, MaxConcurrentConnections);
        private readonly ConcurrentDictionary<string, IncomingSession> _sessionsById = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, IncomingSession> _sessionsByTransferId = new(StringComparer.Ordinal);

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private Task? _acceptTask;
        private bool _disposed;

        public int ActivePort { get; private set; }
        public bool IsRunning => _listener != null;

        public LocalSendServer(
            Func<X509Certificate2> getCertificate,
            Func<LocalSendInfoDto> getLocalInfo,
            Func<string> getIncomingDirectory,
            Func<(bool RequirePin, string Pin)> getPinConfig,
            Action<LocalSendInfoDto, string, int> onPeerRegistered,
            Action<NearbyTransferDto> onIncomingRequested,
            Action<NearbyTransferDto> onTransferUpdated)
        {
            _getCertificate = getCertificate;
            _getLocalInfo = getLocalInfo;
            _getIncomingDirectory = getIncomingDirectory;
            _getPinConfig = getPinConfig;
            _onPeerRegistered = onPeerRegistered;
            _onIncomingRequested = onIncomingRequested;
            _onTransferUpdated = onTransferUpdated;
        }

        public void Start(IPAddress bindAddress, int port)
        {
            Stop();

            try
            {
                var listener = new TcpListener(bindAddress, port);
                listener.Start();
                _listener = listener;
                ActivePort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _cts = new CancellationTokenSource();
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                throw new InvalidOperationException(
                    $"Port {port} is in use by another app (e.g. LocalSend). Close it or change the LocalSend port in Settings.",
                    ex);
            }
        }

        public bool OwnsTransfer(string transferId) => _sessionsByTransferId.ContainsKey(transferId);

        public bool TryRespondToIncoming(string transferId, bool accept)
        {
            if (!_sessionsByTransferId.TryGetValue(transferId, out var session))
            {
                return false;
            }

            session.ApprovalTcs?.TrySetResult(accept);
            return true;
        }

        public bool TryCancelTransfer(string transferId)
        {
            if (!_sessionsByTransferId.TryGetValue(transferId, out var session))
            {
                return false;
            }

            AbortSession(session, NearbyTransferStatus.Cancelled, "Transfer cancelled.");
            return true;
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    if (!await _connectionGate.WaitAsync(0, ct).ConfigureAwait(false))
                    {
                        client.Dispose();
                        continue;
                    }

                    var captured = client;
                    client = null;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await HandleClientAsync(captured, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            captured.Dispose();
                            _connectionGate.Release();
                        }
                    }, CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    client?.Dispose();
                    break;
                }
                catch (ObjectDisposedException)
                {
                    client?.Dispose();
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    client?.Dispose();
                    break;
                }
                catch (Exception ex)
                {
                    client?.Dispose();
                    EventBus.Publish(new LogMessageEvent("DEBUG", "LOCALSEND", $"Accept loop error: {ex.Message}"));
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
        {
            client.NoDelay = true;
            string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address is IPAddress ip
                ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString()
                : "127.0.0.1";

            using var netStream = client.GetStream();
            using var sslStream = new SslStream(netStream, leaveInnerStreamOpen: false);

            try
            {
                using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                tlsCts.CancelAfter(HeaderTimeout);

                await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _getCertificate(),
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, tlsCts.Token).ConfigureAwait(false);

                var (method, target, headers, leftover) = await ReadHttpHeadersAsync(sslStream, tlsCts.Token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(target))
                {
                    return;
                }

                string path = target;
                string query = string.Empty;
                int qIdx = target.IndexOf('?');
                if (qIdx >= 0)
                {
                    path = target.Substring(0, qIdx);
                    query = target.Substring(qIdx + 1);
                }
                var queryParams = ParseQueryString(query);

                if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                    path.Equals("/api/localsend/v2/info", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonResponseAsync(sslStream, 200, "OK",
                        JsonSerializer.SerializeToUtf8Bytes(_getLocalInfo(), ConnectJsonContext.Default.LocalSendInfoDto),
                        serverCt).ConfigureAwait(false);
                    return;
                }

                if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                    path.Equals("/api/localsend/v2/register", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] body = await ReadBoundedBodyAsync(sslStream, headers, leftover, MaxJsonBodyBytes, tlsCts.Token).ConfigureAwait(false);
                    var peerInfo = JsonSerializer.Deserialize(body, ConnectJsonContext.Default.LocalSendAnnouncementDto);
                    if (peerInfo != null)
                    {
                        _onPeerRegistered(peerInfo, remoteIp, peerInfo.Port > 0 ? peerInfo.Port : 53317);
                    }

                    await WriteJsonResponseAsync(sslStream, 200, "OK",
                        JsonSerializer.SerializeToUtf8Bytes(_getLocalInfo(), ConnectJsonContext.Default.LocalSendInfoDto),
                        serverCt).ConfigureAwait(false);
                    return;
                }

                if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                    path.Equals("/api/localsend/v2/prepare-upload", StringComparison.OrdinalIgnoreCase))
                {
                    await HandlePrepareUploadAsync(sslStream, headers, leftover, queryParams, remoteIp, serverCt).ConfigureAwait(false);
                    return;
                }

                if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                    path.Equals("/api/localsend/v2/upload", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleUploadAsync(sslStream, headers, leftover, queryParams, serverCt).ConfigureAwait(false);
                    return;
                }

                if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                    path.Equals("/api/localsend/v2/cancel", StringComparison.OrdinalIgnoreCase))
                {
                    if (queryParams.TryGetValue("sessionId", out var sessionId) &&
                        _sessionsById.TryGetValue(sessionId, out var session))
                    {
                        AbortSession(session, NearbyTransferStatus.Cancelled, "Cancelled by sender.");
                    }
                    await WriteEmptyResponseAsync(sslStream, 200, "OK", serverCt).ConfigureAwait(false);
                    return;
                }

                await WriteEmptyResponseAsync(sslStream, 404, "Not Found", serverCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (AuthenticationException)
            {
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "LOCALSEND", $"HTTPS request error from {remoteIp}: {ex.Message}"));
            }
        }

        private async Task HandlePrepareUploadAsync(
            SslStream stream,
            Dictionary<string, string> headers,
            ReadOnlyMemory<byte> leftover,
            Dictionary<string, string> queryParams,
            string remoteIp,
            CancellationToken serverCt)
        {
            var (requirePin, configuredPin) = _getPinConfig();
            if (requirePin && !string.IsNullOrEmpty(configuredPin))
            {
                queryParams.TryGetValue("pin", out string? suppliedPin);
                if (!ConstantTimeEquals(configuredPin, suppliedPin ?? string.Empty))
                {
                    await WriteEmptyResponseAsync(stream, 401, "Unauthorized", serverCt).ConfigureAwait(false);
                    return;
                }
            }

            if (_sessionsById.Count >= MaxConcurrentSessions)
            {
                await WriteEmptyResponseAsync(stream, 409, "Conflict", serverCt).ConfigureAwait(false);
                return;
            }

            byte[] body;
            try
            {
                using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                bodyCts.CancelAfter(HeaderTimeout);
                body = await ReadBoundedBodyAsync(stream, headers, leftover, MaxJsonBodyBytes, bodyCts.Token).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                await WriteEmptyResponseAsync(stream, 413, "Payload Too Large", serverCt).ConfigureAwait(false);
                return;
            }

            LocalSendPrepareUploadRequest? req;
            try
            {
                req = JsonSerializer.Deserialize(body, ConnectJsonContext.Default.LocalSendPrepareUploadRequest);
            }
            catch
            {
                await WriteEmptyResponseAsync(stream, 400, "Bad Request", serverCt).ConfigureAwait(false);
                return;
            }

            if (req == null || req.Files == null || req.Files.Count == 0)
            {
                await WriteEmptyResponseAsync(stream, 400, "Bad Request", serverCt).ConfigureAwait(false);
                return;
            }

            string rootDir = _getIncomingDirectory();
            bool isTextOnly = req.Files.Count == 1 &&
                              req.Files.Values.All(f =>
                                  string.Equals(f.FileType, "text/plain", StringComparison.OrdinalIgnoreCase) &&
                                  !string.IsNullOrEmpty(f.Preview));

            var resolvedPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!isTextOnly)
            {
                foreach (var kvp in req.Files)
                {
                    string? reason = null;
                    if (kvp.Value == null ||
                        !LocalSendPathHelper.TryResolveSafeTargetPath(rootDir, kvp.Value.FileName, out var safePath, out reason))
                    {
                        EventBus.Publish(new LogMessageEvent("WARN", "LOCALSEND", $"Rejected unsafe incoming path '{kvp.Value?.FileName}': {reason ?? "Null file entry."}"));
                        await WriteEmptyResponseAsync(stream, 400, "Bad Request", serverCt).ConfigureAwait(false);
                        return;
                    }
                    resolvedPaths[kvp.Key] = safePath;
                }
            }

            string sessionId = RandomNumberGenerator.GetHexString(32, lowercase: true);
            string transferId = $"ls-rx-{Guid.NewGuid():N}";
            long totalBytes = req.Files.Values.Sum(f => Math.Max(0, f.Size));
            string? textPreview = isTextOnly ? req.Files.Values.First().Preview : null;

            var dto = new NearbyTransferDto
            {
                TransferId = transferId,
                ProtocolId = "localsend",
                PeerId = string.IsNullOrWhiteSpace(req.Info.Fingerprint) ? remoteIp : req.Info.Fingerprint,
                PeerName = string.IsNullOrWhiteSpace(req.Info.Alias) ? remoteIp : req.Info.Alias,
                Direction = NearbyTransferDirection.Receive,
                Status = NearbyTransferStatus.PendingApproval,
                FileNames = req.Files.Values.Select(f => f.FileName).ToList(),
                TextPreview = textPreview,
                TotalBytes = totalBytes,
                SavedFolderPath = isTextOnly ? null : rootDir,
                UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            var approvalTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!isTextOnly)
            {
                foreach (string fileId in req.Files.Keys)
                {
                    tokens[fileId] = RandomNumberGenerator.GetHexString(32, lowercase: true);
                }
            }

            var session = new IncomingSession
            {
                SessionId = sessionId,
                TransferId = transferId,
                RootDirectory = rootDir,
                Dto = dto,
                Files = req.Files,
                ResolvedPaths = resolvedPaths,
                Tokens = tokens,
                CompletedFileIds = new HashSet<string>(StringComparer.Ordinal),
                ActivePartFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Cts = CancellationTokenSource.CreateLinkedTokenSource(serverCt),
                ApprovalTcs = approvalTcs
            };

            _sessionsById[sessionId] = session;
            _sessionsByTransferId[transferId] = session;

            _onIncomingRequested(dto.Clone());

            bool accepted;
            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(session.Cts.Token);
                waitCts.CancelAfter(ApprovalTimeout);
                using var reg = waitCts.Token.Register(() => approvalTcs.TrySetResult(false));
                accepted = await approvalTcs.Task.ConfigureAwait(false);
            }
            catch
            {
                accepted = false;
            }

            if (!accepted || session.Cts.IsCancellationRequested)
            {
                var status = session.Dto.Status == NearbyTransferStatus.Cancelled
                    ? NearbyTransferStatus.Cancelled
                    : NearbyTransferStatus.Declined;
                CleanupAndRemoveSession(session, status, status == NearbyTransferStatus.Cancelled ? "Cancelled." : "Declined by user.");
                await WriteEmptyResponseAsync(stream, 403, "Forbidden", serverCt).ConfigureAwait(false);
                return;
            }

            if (isTextOnly)
            {
                session.Dto.Status = NearbyTransferStatus.Completed;
                session.Dto.TransferredBytes = totalBytes;
                session.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                CleanupAndRemoveSession(session, NearbyTransferStatus.Completed, null);
                await WriteEmptyResponseAsync(stream, 204, "No Content", serverCt).ConfigureAwait(false);
                return;
            }

            session.Dto.Status = NearbyTransferStatus.Transferring;
            session.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _onTransferUpdated(session.Dto.Clone());

            var response = new LocalSendPrepareUploadResponse
            {
                SessionId = sessionId,
                Files = tokens
            };
            await WriteJsonResponseAsync(stream, 200, "OK",
                JsonSerializer.SerializeToUtf8Bytes(response, ConnectJsonContext.Default.LocalSendPrepareUploadResponse),
                serverCt).ConfigureAwait(false);
        }

        private async Task HandleUploadAsync(
            SslStream stream,
            Dictionary<string, string> headers,
            ReadOnlyMemory<byte> leftover,
            Dictionary<string, string> queryParams,
            CancellationToken serverCt)
        {
            if (!queryParams.TryGetValue("sessionId", out var sessionId) ||
                !queryParams.TryGetValue("fileId", out var fileId) ||
                !queryParams.TryGetValue("token", out var token) ||
                !_sessionsById.TryGetValue(sessionId, out var session) ||
                !session.Tokens.TryGetValue(fileId, out var expectedToken) ||
                !ConstantTimeEquals(expectedToken, token) ||
                !session.Files.TryGetValue(fileId, out var fileMeta) ||
                !session.ResolvedPaths.TryGetValue(fileId, out var targetPath))
            {
                await WriteEmptyResponseAsync(stream, 403, "Forbidden", serverCt).ConfigureAwait(false);
                return;
            }

            if (session.Cts.IsCancellationRequested)
            {
                await WriteEmptyResponseAsync(stream, 403, "Forbidden", serverCt).ConfigureAwait(false);
                return;
            }

            string? parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            string partPath = targetPath + $".{Guid.NewGuid():N}.part";
            lock (session.Sync)
            {
                session.ActivePartFiles.Add(partPath);
            }

            bool movedToFinal = false;
            long fileBytesReceived = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;

            try
            {
                using var hash = !string.IsNullOrWhiteSpace(fileMeta.Sha256)
                    ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                    : null;

                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                {
                    await StreamRequestBodyToAsync(stream, headers, leftover, fs, hash, bytesWritten =>
                    {
                        fileBytesReceived = bytesWritten;
                        long elapsed = sw.ElapsedMilliseconds;
                        if (elapsed - lastReportMs >= 250)
                        {
                            lastReportMs = elapsed;
                            long totalNow = Interlocked.Read(ref session.CompletedBytes) + fileBytesReceived;
                            session.Dto.TransferredBytes = totalNow;
                            session.Dto.SpeedBytesPerSec = elapsed > 0 ? totalNow / (elapsed / 1000.0) : 0;
                            session.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            _onTransferUpdated(session.Dto.Clone());
                        }
                    }, session.Cts.Token).ConfigureAwait(false);
                    await fs.FlushAsync(session.Cts.Token).ConfigureAwait(false);
                }

                if (hash != null)
                {
                    string computedHex = Convert.ToHexStringLower(hash.GetHashAndReset());
                    string expectedHex = fileMeta.Sha256!.Trim().ToLowerInvariant();
                    if (!ConstantTimeEquals(expectedHex, computedHex))
                    {
                        TryDeleteFile(partPath);
                        await WriteEmptyResponseAsync(stream, 422, "Unprocessable Entity", serverCt).ConfigureAwait(false);
                        return;
                    }
                }

                string finalPath = LocalSendPathHelper.GetUniqueCollisionFreePath(targetPath);
                File.Move(partPath, finalPath, overwrite: false);
                movedToFinal = true;

                bool allDone;
                lock (session.Sync)
                {
                    session.ActivePartFiles.Remove(partPath);
                    session.CompletedFileIds.Add(fileId);
                    session.CompletedBytes += fileBytesReceived;
                    session.Dto.TransferredBytes = session.CompletedBytes;
                    session.Dto.SpeedBytesPerSec = sw.Elapsed.TotalSeconds > 0
                        ? session.CompletedBytes / sw.Elapsed.TotalSeconds
                        : 0;
                    session.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    allDone = session.CompletedFileIds.Count >= session.Files.Count;
                }

                if (allDone)
                {
                    CleanupAndRemoveSession(session, NearbyTransferStatus.Completed, null);
                }
                else
                {
                    _onTransferUpdated(session.Dto.Clone());
                }

                await WriteEmptyResponseAsync(stream, 200, "OK", serverCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!movedToFinal) TryDeleteFile(partPath);
                AbortSession(session, NearbyTransferStatus.Cancelled, "Transfer cancelled.");
            }
            catch (Exception ex)
            {
                if (!movedToFinal) TryDeleteFile(partPath);
                AbortSession(session, NearbyTransferStatus.Failed, ex.Message);
            }
            finally
            {
                if (!movedToFinal)
                {
                    TryDeleteFile(partPath);
                    lock (session.Sync)
                    {
                        session.ActivePartFiles.Remove(partPath);
                    }
                }
            }
        }

        private void AbortSession(IncomingSession session, NearbyTransferStatus status, string? error)
        {
            try { session.Cts.Cancel(); } catch { }
            session.ApprovalTcs?.TrySetResult(false);
            CleanupAndRemoveSession(session, status, error);
        }

        private void CleanupAndRemoveSession(IncomingSession session, NearbyTransferStatus status, string? error)
        {
            bool removed = _sessionsById.TryRemove(session.SessionId, out _);
            _sessionsByTransferId.TryRemove(session.TransferId, out _);

            List<string> leftovers;
            lock (session.Sync)
            {
                leftovers = session.ActivePartFiles.ToList();
                session.ActivePartFiles.Clear();
            }

            foreach (string part in leftovers)
            {
                TryDeleteFile(part);
            }

            if (removed)
            {
                session.Dto.Status = status;
                session.Dto.ErrorMessage = error;
                session.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _onTransferUpdated(session.Dto.Clone());
                try { session.Cts.Dispose(); } catch { }
            }
        }

        private static async Task<(string Method, string Target, Dictionary<string, string> Headers, ReadOnlyMemory<byte> Leftover)> ReadHttpHeadersAsync(
            Stream stream,
            CancellationToken ct)
        {
            byte[] buffer = new byte[4096];
            int filled = 0;

            using var ms = new MemoryStream();
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return (string.Empty, string.Empty, new Dictionary<string, string>(), ReadOnlyMemory<byte>.Empty);
                }

                ms.Write(buffer, 0, read);
                filled += read;
                if (filled > MaxHeaderBytes)
                {
                    throw new InvalidDataException("HTTP headers exceeded limit.");
                }

                byte[] snapshot = ms.GetBuffer();
                headerEnd = FindHeaderEnd(snapshot.AsSpan(0, (int)ms.Length));
            }

            byte[] allBytes = ms.GetBuffer();
            int totalLen = (int)ms.Length;
            string headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
            ReadOnlyMemory<byte> leftover = allBytes.AsMemory(headerEnd + 4, totalLen - (headerEnd + 4)).ToArray();

            string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0)
            {
                return (string.Empty, string.Empty, new Dictionary<string, string>(), ReadOnlyMemory<byte>.Empty);
            }

            string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length < 2)
            {
                return (string.Empty, string.Empty, new Dictionary<string, string>(), ReadOnlyMemory<byte>.Empty);
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string k = lines[i].Substring(0, colon).Trim();
                string v = lines[i].Substring(colon + 1).Trim();
                headers[k] = v;
            }

            return (requestLine[0], requestLine[1], headers, leftover);
        }

        private static int FindHeaderEnd(ReadOnlySpan<byte> span)
        {
            for (int i = 0; i <= span.Length - 4; i++)
            {
                if (span[i] == (byte)'\r' && span[i + 1] == (byte)'\n' &&
                    span[i + 2] == (byte)'\r' && span[i + 3] == (byte)'\n')
                {
                    return i;
                }
            }
            return -1;
        }

        private static async Task<byte[]> ReadBoundedBodyAsync(
            Stream stream,
            Dictionary<string, string> headers,
            ReadOnlyMemory<byte> leftover,
            int maxBytes,
            CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await StreamRequestBodyToAsync(stream, headers, leftover, ms, null, total =>
            {
                if (total > maxBytes)
                {
                    throw new InvalidDataException("Request body exceeds maximum allowed size.");
                }
            }, ct).ConfigureAwait(false);
            return ms.ToArray();
        }

        private static async Task StreamRequestBodyToAsync(
            Stream stream,
            Dictionary<string, string> headers,
            ReadOnlyMemory<byte> leftover,
            Stream destination,
            IncrementalHash? hash,
            Action<long>? onProgress,
            CancellationToken ct)
        {
            bool isChunked = headers.TryGetValue("Transfer-Encoding", out var te) &&
                             te.Contains("chunked", StringComparison.OrdinalIgnoreCase);

            if (isChunked)
            {
                var reader = new BufferedStreamReader(stream, leftover);
                long totalWritten = 0;
                byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (true)
                    {
                        string sizeLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        int semi = sizeLine.IndexOf(';');
                        if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                        sizeLine = sizeLine.Trim();
                        if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
                        {
                            throw new InvalidDataException("Invalid chunked transfer-encoding size.");
                        }

                        if (chunkSize == 0)
                        {
                            // Consume trailing CRLF (and optional empty trailers)
                            while (true)
                            {
                                string trailer = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                                if (string.IsNullOrEmpty(trailer)) break;
                            }
                            break;
                        }

                        int remaining = chunkSize;
                        while (remaining > 0)
                        {
                            int toRead = Math.Min(remaining, chunkBuf.Length);
                            int read = await reader.ReadAsync(chunkBuf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                            if (read == 0) throw new EndOfStreamException("Unexpected EOF inside chunked body.");

                            await destination.WriteAsync(chunkBuf.AsMemory(0, read), ct).ConfigureAwait(false);
                            hash?.AppendData(chunkBuf.AsSpan(0, read));
                            totalWritten += read;
                            remaining -= read;
                            onProgress?.Invoke(totalWritten);
                        }

                        // Consume chunk trailing CRLF
                        await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunkBuf);
                }
                return;
            }

            long contentLength = 0;
            if (headers.TryGetValue("Content-Length", out var clStr))
            {
                long.TryParse(clStr, out contentLength);
            }

            if (contentLength <= 0)
            {
                return;
            }

            long total = 0;
            if (!leftover.IsEmpty)
            {
                int take = (int)Math.Min(leftover.Length, contentLength);
                await destination.WriteAsync(leftover.Slice(0, take), ct).ConfigureAwait(false);
                hash?.AppendData(leftover.Span.Slice(0, take));
                total += take;
                onProgress?.Invoke(total);
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (total < contentLength)
                {
                    int toRead = (int)Math.Min(buffer.Length, contentLength - total);
                    int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("Client disconnected before sending Content-Length bytes.");

                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hash?.AppendData(buffer.AsSpan(0, read));
                    total += read;
                    onProgress?.Invoke(total);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private sealed class BufferedStreamReader
        {
            private readonly Stream _stream;
            private byte[] _buffer;
            private int _offset;
            private int _count;

            public BufferedStreamReader(Stream stream, ReadOnlyMemory<byte> initial)
            {
                _stream = stream;
                _buffer = new byte[Math.Max(4096, initial.Length)];
                if (!initial.IsEmpty)
                {
                    initial.CopyTo(_buffer);
                    _count = initial.Length;
                }
            }

            public async Task<string> ReadLineAsync(CancellationToken ct)
            {
                var sb = new StringBuilder();
                while (true)
                {
                    if (_offset >= _count)
                    {
                        _offset = 0;
                        _count = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct).ConfigureAwait(false);
                        if (_count == 0) return sb.ToString();
                    }

                    byte b = _buffer[_offset++];
                    if (b == (byte)'\n')
                    {
                        if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                        return sb.ToString();
                    }
                    sb.Append((char)b);
                }
            }

            public async Task<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                if (_offset < _count)
                {
                    int take = Math.Min(destination.Length, _count - _offset);
                    _buffer.AsMemory(_offset, take).CopyTo(destination);
                    _offset += take;
                    return take;
                }

                return await _stream.ReadAsync(destination, ct).ConfigureAwait(false);
            }
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return dict;

            foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq < 0)
                {
                    dict[Uri.UnescapeDataString(pair)] = string.Empty;
                }
                else
                {
                    string key = Uri.UnescapeDataString(pair.Substring(0, eq));
                    string val = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                    dict[key] = val;
                }
            }
            return dict;
        }

        private static async Task WriteJsonResponseAsync(Stream stream, int statusCode, string reason, byte[] jsonBytes, CancellationToken ct)
        {
            string head = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {jsonBytes.Length}\r\nConnection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
            await stream.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task WriteEmptyResponseAsync(Stream stream, int statusCode, string reason, CancellationToken ct)
        {
            string head = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static bool ConstantTimeEquals(string expected, string actual)
        {
            byte[] a = Encoding.UTF8.GetBytes(expected);
            byte[] b = Encoding.UTF8.GetBytes(actual);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }

        public void Stop()
        {
            var cts = _cts;
            _cts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            foreach (var session in _sessionsById.Values.ToArray())
            {
                AbortSession(session, NearbyTransferStatus.Cancelled, "Server stopped.");
            }

            var listener = _listener;
            _listener = null;
            ActivePort = 0;
            if (listener != null)
            {
                try { listener.Stop(); } catch { }
            }

            if (_acceptTask != null)
            {
                try { _acceptTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
                _acceptTask = null;
            }

            cts?.Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _connectionGate.Dispose();
        }
    }
}
