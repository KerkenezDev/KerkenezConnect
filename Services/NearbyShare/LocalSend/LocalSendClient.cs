using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.NearbyShare.LocalSend
{
    /// <summary>
    /// Outbound LocalSend v2.1 HTTPS client with strict SHA-256 certificate fingerprint pinning,
    /// recursive folder transfer support, plain text sends, 401 PIN retry flow, streaming progress,
    /// and clean cancellation.
    /// </summary>
    internal sealed class LocalSendClient : IDisposable
    {
        private sealed class OutboundTransferState
        {
            public required string TransferId { get; init; }
            public required NearbyPeerDto Peer { get; init; }
            public required NearbyTransferDto Dto { get; init; }
            public required CancellationTokenSource Cts { get; init; }
            public string? RemoteSessionId;
            public TaskCompletionSource<(bool Submit, string? Pin)>? PinTcs;
        }

        private sealed class ProgressStreamContent : HttpContent
        {
            private readonly string _filePath;
            private readonly long _length;
            private readonly Action<long> _onDelta;
            private readonly CancellationToken _ct;

            public ProgressStreamContent(string filePath, long length, string mimeType, Action<long> onDelta, CancellationToken ct)
            {
                _filePath = filePath;
                _length = length;
                _onDelta = onDelta;
                _ct = ct;
                Headers.TryAddWithoutValidation("Content-Type", mimeType);
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    await using var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                    while (true)
                    {
                        int read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), _ct).ConfigureAwait(false);
                        if (read == 0) break;
                        await stream.WriteAsync(buffer.AsMemory(0, read), _ct).ConfigureAwait(false);
                        _onDelta(read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = _length;
                return true;
            }
        }

        private readonly Func<LocalSendInfoDto> _getLocalInfo;
        private readonly Action<NearbyTransferDto> _onTransferUpdated;
        private readonly ConcurrentDictionary<string, OutboundTransferState> _transfers = new(StringComparer.Ordinal);
        private bool _disposed;

        public LocalSendClient(Func<LocalSendInfoDto> getLocalInfo, Action<NearbyTransferDto> onTransferUpdated)
        {
            _getLocalInfo = getLocalInfo;
            _onTransferUpdated = onTransferUpdated;
        }

        public bool OwnsTransfer(string transferId) => _transfers.ContainsKey(transferId);

        public bool TrySubmitPinResponse(string transferId, bool accept, string? pin)
        {
            if (!_transfers.TryGetValue(transferId, out var state))
            {
                return false;
            }

            var tcs = state.PinTcs;
            if (tcs == null) return false;

            tcs.TrySetResult((accept, pin));
            return true;
        }

        public bool TryCancelTransfer(string transferId)
        {
            if (!_transfers.TryGetValue(transferId, out var state))
            {
                return false;
            }

            try { state.Cts.Cancel(); } catch { }
            state.PinTcs?.TrySetResult((false, null));
            return true;
        }

        public async Task<bool> RegisterAsync(NearbyPeerDto peer, LocalSendInfoDto localInfo, CancellationToken ct)
        {
            try
            {
                using var http = CreatePinnedClient(peer.Fingerprint, TimeSpan.FromSeconds(5));
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(localInfo, ConnectJsonContext.Default.LocalSendInfoDto);
                using var content = new ByteArrayContent(json);
                content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                string url = $"https://{peer.IpAddress}:{peer.Port}/api/localsend/v2/register";
                using var resp = await http.PostAsync(url, content, ct).ConfigureAwait(false);
                return resp.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public Task<string> StartSendFilesAsync(NearbyPeerDto peer, IReadOnlyList<string> paths, CancellationToken ct)
        {
            var expanded = ExpandPaths(paths);
            if (expanded.Count == 0)
            {
                throw new FileNotFoundException("No valid files were found in the selected paths.");
            }

            string transferId = $"ls-tx-{Guid.NewGuid():N}";
            long totalBytes = expanded.Sum(e => e.Size);

            var dto = new NearbyTransferDto
            {
                TransferId = transferId,
                ProtocolId = "localsend",
                PeerId = peer.PeerId,
                PeerName = peer.DisplayName,
                Direction = NearbyTransferDirection.Send,
                Status = NearbyTransferStatus.Transferring,
                FileNames = expanded.Select(e => e.RelativeName).ToList(),
                TotalBytes = totalBytes,
                UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            var state = new OutboundTransferState
            {
                TransferId = transferId,
                Peer = peer,
                Dto = dto,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(ct)
            };

            _transfers[transferId] = state;
            _onTransferUpdated(dto.Clone());

            _ = Task.Run(() => RunSendFilesAsync(state, expanded), CancellationToken.None);
            return Task.FromResult(transferId);
        }

        public Task<string> StartSendTextAsync(NearbyPeerDto peer, string text, CancellationToken ct)
        {
            string transferId = $"ls-tx-{Guid.NewGuid():N}";
            byte[] textBytes = Encoding.UTF8.GetBytes(text);

            var dto = new NearbyTransferDto
            {
                TransferId = transferId,
                ProtocolId = "localsend",
                PeerId = peer.PeerId,
                PeerName = peer.DisplayName,
                Direction = NearbyTransferDirection.Send,
                Status = NearbyTransferStatus.Transferring,
                FileNames = new List<string> { "message.txt" },
                TextPreview = text,
                TotalBytes = textBytes.Length,
                UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            var state = new OutboundTransferState
            {
                TransferId = transferId,
                Peer = peer,
                Dto = dto,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(ct)
            };

            _transfers[transferId] = state;
            _onTransferUpdated(dto.Clone());

            _ = Task.Run(() => RunSendTextAsync(state, text, textBytes.Length), CancellationToken.None);
            return Task.FromResult(transferId);
        }

        private async Task RunSendFilesAsync(
            OutboundTransferState state,
            List<(string FullPath, string RelativeName, long Size, string MimeType)> items)
        {
            var filesMap = new Dictionary<string, LocalSendFileDto>(StringComparer.Ordinal);
            var pathsByFileId = new Dictionary<string, (string FullPath, long Size, string MimeType)>(StringComparer.Ordinal);

            for (int i = 0; i < items.Count; i++)
            {
                string fileId = $"f{i}";
                var item = items[i];
                filesMap[fileId] = new LocalSendFileDto
                {
                    Id = fileId,
                    FileName = item.RelativeName,
                    Size = item.Size,
                    FileType = item.MimeType
                };
                pathsByFileId[fileId] = (item.FullPath, item.Size, item.MimeType);
            }

            try
            {
                using var http = CreatePinnedClient(state.Peer.Fingerprint, TimeSpan.FromMinutes(30));
                var prepResp = await PrepareWithPinRetryAsync(state, http, filesMap).ConfigureAwait(false);
                if (prepResp == null)
                {
                    return;
                }

                state.RemoteSessionId = prepResp.SessionId;
                state.Dto.Status = NearbyTransferStatus.Transferring;
                state.Dto.RequiresPinInput = false;
                state.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _onTransferUpdated(state.Dto.Clone());

                long sentTotal = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;

                foreach (var kvp in prepResp.Files)
                {
                    state.Cts.Token.ThrowIfCancellationRequested();
                    if (!pathsByFileId.TryGetValue(kvp.Key, out var fileEntry)) continue;

                    string url = $"https://{state.Peer.IpAddress}:{state.Peer.Port}/api/localsend/v2/upload?sessionId={Uri.EscapeDataString(prepResp.SessionId)}&fileId={Uri.EscapeDataString(kvp.Key)}&token={Uri.EscapeDataString(kvp.Value)}";
                    using var content = new ProgressStreamContent(fileEntry.FullPath, fileEntry.Size, fileEntry.MimeType, delta =>
                    {
                        long nowTotal = Interlocked.Add(ref sentTotal, delta);
                        long elapsed = sw.ElapsedMilliseconds;
                        if (elapsed - lastReportMs >= 200)
                        {
                            lastReportMs = elapsed;
                            state.Dto.TransferredBytes = nowTotal;
                            state.Dto.SpeedBytesPerSec = elapsed > 0 ? nowTotal / (elapsed / 1000.0) : 0;
                            state.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            _onTransferUpdated(state.Dto.Clone());
                        }
                    }, state.Cts.Token);

                    using var resp = await http.PostAsync(url, content, state.Cts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        FinishTransfer(state, NearbyTransferStatus.Failed, $"Upload failed with HTTP {(int)resp.StatusCode}.");
                        return;
                    }
                }

                state.Dto.TransferredBytes = state.Dto.TotalBytes;
                state.Dto.SpeedBytesPerSec = sw.Elapsed.TotalSeconds > 0 ? state.Dto.TotalBytes / sw.Elapsed.TotalSeconds : 0;
                FinishTransfer(state, NearbyTransferStatus.Completed, null);
            }
            catch (OperationCanceledException)
            {
                await TryNotifyRemoteCancelAsync(state).ConfigureAwait(false);
                FinishTransfer(state, NearbyTransferStatus.Cancelled, "Transfer cancelled.");
            }
            catch (Exception ex)
            {
                FinishTransfer(state, NearbyTransferStatus.Failed, ex.Message);
            }
        }

        private async Task RunSendTextAsync(OutboundTransferState state, string text, long byteLen)
        {
            var filesMap = new Dictionary<string, LocalSendFileDto>(StringComparer.Ordinal)
            {
                ["text0"] = new LocalSendFileDto
                {
                    Id = "text0",
                    FileName = "message.txt",
                    Size = byteLen,
                    FileType = "text/plain",
                    Preview = text
                }
            };

            try
            {
                using var http = CreatePinnedClient(state.Peer.Fingerprint, TimeSpan.FromMinutes(2));
                var prep = await PrepareWithPinRetryAsync(state, http, filesMap, allowNoContentSuccess: true).ConfigureAwait(false);
                if (prep != null || state.Dto.Status == NearbyTransferStatus.Completed)
                {
                    state.Dto.TransferredBytes = byteLen;
                    if (state.Dto.Status != NearbyTransferStatus.Completed)
                    {
                        FinishTransfer(state, NearbyTransferStatus.Completed, null);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                FinishTransfer(state, NearbyTransferStatus.Cancelled, "Transfer cancelled.");
            }
            catch (Exception ex)
            {
                FinishTransfer(state, NearbyTransferStatus.Failed, ex.Message);
            }
        }

        private async Task<LocalSendPrepareUploadResponse?> PrepareWithPinRetryAsync(
            OutboundTransferState state,
            HttpClient http,
            Dictionary<string, LocalSendFileDto> filesMap,
            bool allowNoContentSuccess = false)
        {
            string? pin = null;
            var reqBody = new LocalSendPrepareUploadRequest
            {
                Info = _getLocalInfo(),
                Files = filesMap
            };
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(reqBody, ConnectJsonContext.Default.LocalSendPrepareUploadRequest);

            while (true)
            {
                state.Cts.Token.ThrowIfCancellationRequested();

                string url = $"https://{state.Peer.IpAddress}:{state.Peer.Port}/api/localsend/v2/prepare-upload";
                if (pin != null)
                {
                    url += $"?pin={Uri.EscapeDataString(pin)}";
                }

                using var content = new ByteArrayContent(payload);
                content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                using var resp = await http.PostAsync(url, content, state.Cts.Token).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    var pinTcs = new TaskCompletionSource<(bool Submit, string? Pin)>(TaskCreationOptions.RunContinuationsAsynchronously);
                    state.PinTcs = pinTcs;
                    state.Dto.Status = NearbyTransferStatus.PendingApproval;
                    state.Dto.RequiresPinInput = true;
                    state.Dto.ErrorMessage = pin == null ? "PIN required by recipient." : "Incorrect PIN. Try again.";
                    state.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _onTransferUpdated(state.Dto.Clone());

                    using var reg = state.Cts.Token.Register(() => pinTcs.TrySetResult((false, null)));
                    var (submit, newPin) = await pinTcs.Task.ConfigureAwait(false);
                    state.PinTcs = null;

                    if (!submit || string.IsNullOrEmpty(newPin))
                    {
                        FinishTransfer(state, NearbyTransferStatus.Cancelled, "PIN entry cancelled.");
                        return null;
                    }

                    pin = newPin;
                    state.Dto.RequiresPinInput = false;
                    state.Dto.ErrorMessage = null;
                    state.Dto.Status = NearbyTransferStatus.Transferring;
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    FinishTransfer(state, NearbyTransferStatus.Declined, "Recipient declined the transfer.");
                    return null;
                }

                if (resp.StatusCode == HttpStatusCode.NoContent && allowNoContentSuccess)
                {
                    state.Dto.TransferredBytes = state.Dto.TotalBytes;
                    FinishTransfer(state, NearbyTransferStatus.Completed, null);
                    return null;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    FinishTransfer(state, NearbyTransferStatus.Failed, $"Prepare upload failed with HTTP {(int)resp.StatusCode}.");
                    return null;
                }

                byte[] respBytes = await resp.Content.ReadAsByteArrayAsync(state.Cts.Token).ConfigureAwait(false);
                if (respBytes.Length == 0 && allowNoContentSuccess)
                {
                    state.Dto.TransferredBytes = state.Dto.TotalBytes;
                    FinishTransfer(state, NearbyTransferStatus.Completed, null);
                    return null;
                }

                return JsonSerializer.Deserialize(respBytes, ConnectJsonContext.Default.LocalSendPrepareUploadResponse)
                       ?? new LocalSendPrepareUploadResponse();
            }
        }

        private async Task TryNotifyRemoteCancelAsync(OutboundTransferState state)
        {
            if (string.IsNullOrWhiteSpace(state.RemoteSessionId)) return;
            try
            {
                using var http = CreatePinnedClient(state.Peer.Fingerprint, TimeSpan.FromSeconds(3));
                string url = $"https://{state.Peer.IpAddress}:{state.Peer.Port}/api/localsend/v2/cancel?sessionId={Uri.EscapeDataString(state.RemoteSessionId)}";
                using var resp = await http.PostAsync(url, new ByteArrayContent(Array.Empty<byte>()), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private void FinishTransfer(OutboundTransferState state, NearbyTransferStatus status, string? error)
        {
            _transfers.TryRemove(state.TransferId, out _);
            state.Dto.Status = status;
            state.Dto.RequiresPinInput = false;
            state.Dto.ErrorMessage = error;
            state.Dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _onTransferUpdated(state.Dto.Clone());
            try { state.Cts.Dispose(); } catch { }
        }

        private static List<(string FullPath, string RelativeName, long Size, string MimeType)> ExpandPaths(IReadOnlyList<string> paths)
        {
            var results = new List<(string, string, long, string)>();
            foreach (string rawPath in paths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;

                if (File.Exists(rawPath))
                {
                    var fi = new FileInfo(rawPath);
                    results.Add((fi.FullName, fi.Name, fi.Length, LocalSendPathHelper.GuessMimeType(fi.FullName)));
                }
                else if (Directory.Exists(rawPath))
                {
                    string dirFull = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string rootFolderName = Path.GetFileName(dirFull);
                    foreach (string file in Directory.EnumerateFiles(dirFull, "*", SearchOption.AllDirectories))
                    {
                        var fi = new FileInfo(file);
                        string relInside = Path.GetRelativePath(dirFull, fi.FullName).Replace('\\', '/');
                        string relName = string.IsNullOrEmpty(rootFolderName) ? relInside : $"{rootFolderName}/{relInside}";
                        results.Add((fi.FullName, relName, fi.Length, LocalSendPathHelper.GuessMimeType(fi.FullName)));
                    }
                }
            }
            return results;
        }

        private static HttpClient CreatePinnedClient(string? expectedFingerprint, TimeSpan timeout)
        {
            string normalizedExpected = FingerprintHelper.NormalizeFingerprint(expectedFingerprint ?? string.Empty);
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                SslOptions = new SslClientAuthenticationOptions
                {
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    {
                        if (cert == null || string.IsNullOrEmpty(normalizedExpected))
                        {
                            return false;
                        }
                        string actual = FingerprintHelper.ComputeSha256Fingerprint(cert);
                        return FingerprintHelper.FingerprintsMatch(normalizedExpected, actual);
                    }
                }
            };

            return new HttpClient(handler, disposeHandler: true)
            {
                Timeout = timeout
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var state in _transfers.Values.ToArray())
            {
                TryCancelTransfer(state.TransferId);
            }
        }
    }
}
