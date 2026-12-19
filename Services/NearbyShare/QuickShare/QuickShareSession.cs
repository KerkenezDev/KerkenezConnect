using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services.NearbyShare.LocalSend;

namespace KerkenezConnect.Services.NearbyShare.QuickShare
{
    /// <summary>
    /// Handles a single bidirectional Quick Share TCP connection (both Responder/Receive and Initiator/Send).
    /// Uses 4-byte big-endian length-prefixed framing, UKEY2 + D2DConnectionContextV1 encryption,
    /// graceful handling of unsolicited KEEP_ALIVE and BANDWIDTH_UPGRADE_NEGOTIATION frames,
    /// and strict path traversal hardening via LocalSendPathHelper.
    /// </summary>
    internal sealed class QuickShareSession
    {
        private const int MaxFrameBytes = 8 * 1024 * 1024;
        private const int FileChunkSize = 64 * 1024;
        private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromMinutes(2);

        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            byte[] lenBuf = new byte[4];
            await stream.ReadExactlyAsync(lenBuf, ct).ConfigureAwait(false);
            uint len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
            if (len == 0 || len > MaxFrameBytes)
            {
                throw new InvalidDataException($"Invalid Quick Share frame length: {len}.");
            }

            byte[] payload = new byte[len];
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
            return payload;
        }

        public async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
        {
            byte[] lenBuf = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)payload.Length);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(lenBuf, ct).ConfigureAwait(false);
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public Task SendEncryptedOfflineFrameAsync(Stream stream, D2DConnectionContext d2d, QuickShareFrames.NcOfflineFrame frame, CancellationToken ct)
        {
            byte[] raw = QuickShareFrames.EncodeOfflineFrame(frame);
            byte[] encrypted = d2d.EncodeMessage(raw);
            return WriteFrameAsync(stream, encrypted, ct);
        }

        public async Task<QuickShareFrames.NcOfflineFrame> ReadEncryptedOfflineFrameAsync(Stream stream, D2DConnectionContext d2d, CancellationToken ct)
        {
            while (true)
            {
                byte[] encrypted = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
                byte[] raw = d2d.DecodeMessage(encrypted);
                var frame = QuickShareFrames.DecodeOfflineFrame(raw);

                if (frame.FrameType == QuickShareFrames.NcFrameKeepAlive)
                {
                    if (frame.KeepAlive != null && !frame.KeepAlive.Ack)
                    {
                        await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                        {
                            FrameType = QuickShareFrames.NcFrameKeepAlive,
                            KeepAlive = new QuickShareFrames.NcKeepAlive { Ack = true, SeqNum = frame.KeepAlive.SeqNum }
                        }, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                if (frame.FrameType == QuickShareFrames.NcFrameBandwidthUpgrade)
                {
                    // Gracefully ignore unsolicited Wi-Fi Direct / hotspot upgrade frames (LAN-only engine).
                    continue;
                }

                return frame;
            }
        }

        private static long NextPositiveInt64()
        {
            Span<byte> buf = stackalloc byte[8];
            RandomNumberGenerator.Fill(buf);
            long v = BinaryPrimitives.ReadInt64LittleEndian(buf) & long.MaxValue;
            return v == 0 ? 1 : v;
        }

        public async Task SendSharingFrameAsync(Stream stream, D2DConnectionContext d2d, QuickShareFrames.SharingFrame sharingFrame, CancellationToken ct)
        {
            byte[] bytes = QuickShareFrames.EncodeSharingFrame(sharingFrame);
            long payloadId = NextPositiveInt64();

            // Standard Nearby Connections 2-chunk BYTES framing: DATA + empty LAST_CHUNK
            await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
            {
                FrameType = QuickShareFrames.NcFramePayloadTransfer,
                PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                {
                    PacketType = QuickShareFrames.PayloadPacketData,
                    Header = new QuickShareFrames.NcPayloadHeader
                    {
                        Id = payloadId,
                        Type = QuickShareFrames.PayloadTypeBytes,
                        TotalSize = bytes.Length
                    },
                    Chunk = new QuickShareFrames.NcPayloadChunk
                    {
                        Flags = 0,
                        Offset = 0,
                        Body = bytes
                    }
                }
            }, ct).ConfigureAwait(false);

            await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
            {
                FrameType = QuickShareFrames.NcFramePayloadTransfer,
                PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                {
                    PacketType = QuickShareFrames.PayloadPacketData,
                    Header = new QuickShareFrames.NcPayloadHeader
                    {
                        Id = payloadId,
                        Type = QuickShareFrames.PayloadTypeBytes,
                        TotalSize = bytes.Length
                    },
                    Chunk = new QuickShareFrames.NcPayloadChunk
                    {
                        Flags = QuickShareFrames.PayloadChunkLastFlag,
                        Offset = bytes.Length,
                        Body = Array.Empty<byte>()
                    }
                }
            }, ct).ConfigureAwait(false);
        }

        public async Task<QuickShareFrames.SharingFrame?> ReadSharingFrameAsync(Stream stream, D2DConnectionContext d2d, CancellationToken ct)
        {
            var assembled = new MemoryStream();
            long? activePayloadId = null;

            while (true)
            {
                var frame = await ReadEncryptedOfflineFrameAsync(stream, d2d, ct).ConfigureAwait(false);
                if (frame.FrameType == QuickShareFrames.NcFrameDisconnection)
                {
                    return null;
                }

                if (frame.FrameType != QuickShareFrames.NcFramePayloadTransfer || frame.PayloadTransfer == null)
                {
                    continue;
                }

                var pt = frame.PayloadTransfer;
                if (pt.PacketType == QuickShareFrames.PayloadPacketControl)
                {
                    if (pt.ControlEvent == QuickShareFrames.PayloadControlCanceled) return null;
                    continue;
                }

                if (pt.Header?.Type != QuickShareFrames.PayloadTypeBytes || pt.Chunk == null)
                {
                    continue;
                }

                if (!activePayloadId.HasValue)
                {
                    activePayloadId = pt.Header.Id;
                }

                if (pt.Chunk.Body.Length > 0)
                {
                    assembled.Write(pt.Chunk.Body);
                }

                if ((pt.Chunk.Flags & QuickShareFrames.PayloadChunkLastFlag) != 0)
                {
                    return QuickShareFrames.DecodeSharingFrame(assembled.ToArray());
                }
            }
        }

        // ==================== Incoming (Responder) ====================
        public async Task RunIncomingAsync(
            TcpClient client,
            string remoteIp,
            string incomingDir,
            Func<string, TaskCompletionSource<bool>, CancellationTokenSource, NearbyTransferDto, bool> registerIncoming,
            Action<string> unregisterTransfer,
            Action<NearbyTransferDto> onIncomingRequested,
            Action<NearbyTransferDto> onTransferUpdated,
            CancellationToken serverCt)
        {
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            string transferId = $"qs-rx-{Guid.NewGuid():N}";
            var partFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            NearbyTransferDto? dto = null;

            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();

                // 1. Plaintext ConnectionRequest
                byte[] reqBytes = await ReadFrameAsync(stream, sessionCts.Token).ConfigureAwait(false);
                var reqFrame = QuickShareFrames.DecodeOfflineFrame(reqBytes);
                if (reqFrame.FrameType != QuickShareFrames.NcFrameConnectionRequest || reqFrame.ConnectionRequest == null)
                {
                    return;
                }

                string peerId = string.IsNullOrWhiteSpace(reqFrame.ConnectionRequest.EndpointId) ? remoteIp : reqFrame.ConnectionRequest.EndpointId;
                string peerName = remoteIp;
                if (reqFrame.ConnectionRequest.EndpointInfo.Length > 0)
                {
                    var info = MdnsQuickShareDiscovery.DecodeEndpointInfo(reqFrame.ConnectionRequest.EndpointInfo);
                    if (!string.IsNullOrWhiteSpace(info?.DeviceName)) peerName = info.DeviceName;
                }
                else if (!string.IsNullOrWhiteSpace(reqFrame.ConnectionRequest.EndpointName))
                {
                    peerName = reqFrame.ConnectionRequest.EndpointName;
                }

                // 2. UKEY2 3-step handshake (Responder)
                using var ukey = Ukey2Session.CreateResponder();
                byte[] clientInit = await ReadFrameAsync(stream, sessionCts.Token).ConfigureAwait(false);
                ukey.ProcessClientInit(clientInit);
                byte[] serverInit = ukey.CreateServerInit();
                await WriteFrameAsync(stream, serverInit, sessionCts.Token).ConfigureAwait(false);
                byte[] clientFinished = await ReadFrameAsync(stream, sessionCts.Token).ConfigureAwait(false);
                ukey.ProcessClientFinished(clientFinished);
                string pin = ukey.FourDigitPin ?? "0000";
                var d2d = ukey.ToConnectionContext();

                // 3. Plaintext ConnectionResponse exchange
                byte[] peerConnRespBytes = await ReadFrameAsync(stream, sessionCts.Token).ConfigureAwait(false);
                _ = QuickShareFrames.DecodeOfflineFrame(peerConnRespBytes);
                await WriteFrameAsync(stream, QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
                {
                    FrameType = QuickShareFrames.NcFrameConnectionResponse,
                    ConnectionResponse = new QuickShareFrames.NcConnectionResponse
                    {
                        Status = 0,
                        Response = QuickShareFrames.NcResponseAccept,
                        OsType = QuickShareFrames.OsTypeWindows
                    }
                }), sessionCts.Token).ConfigureAwait(false);

                // 4. PairedKeyEncryption & PairedKeyResult (Everyone mode -> UNABLE)
                await SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                {
                    FrameType = QuickShareFrames.SharingFramePairedKeyEncryption,
                    PairedKeySignedData = RandomNumberGenerator.GetBytes(72),
                    PairedKeySecretIdHash = RandomNumberGenerator.GetBytes(6)
                }, sessionCts.Token).ConfigureAwait(false);

                _ = await ReadSharingFrameAsync(stream, d2d, sessionCts.Token).ConfigureAwait(false);

                await SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                {
                    FrameType = QuickShareFrames.SharingFramePairedKeyResult,
                    PairedKeyResultStatus = QuickShareFrames.PairedKeyResultUnable,
                    PairedKeyResultOsType = QuickShareFrames.OsTypeWindows
                }, sessionCts.Token).ConfigureAwait(false);

                _ = await ReadSharingFrameAsync(stream, d2d, sessionCts.Token).ConfigureAwait(false);

                // 5. Read IntroductionFrame
                var intro = await ReadSharingFrameAsync(stream, d2d, sessionCts.Token).ConfigureAwait(false);
                if (intro == null || intro.FrameType != QuickShareFrames.SharingFrameIntroduction)
                {
                    return;
                }

                bool isTextOnly = intro.Files.Count == 0 && intro.Texts.Count > 0;
                var fileTargets = new Dictionary<long, string>();
                var fileNames = new List<string>();
                long totalBytes = 0;

                if (isTextOnly)
                {
                    foreach (var t in intro.Texts)
                    {
                        fileNames.Add(string.IsNullOrWhiteSpace(t.TextTitle) ? "Shared text" : t.TextTitle);
                        totalBytes += Math.Max(0, t.Size);
                    }
                }
                else
                {
                    foreach (var f in intro.Files)
                    {
                        if (!LocalSendPathHelper.TryResolveSafeTargetPath(incomingDir, f.Name, out string safePath, out string? reason))
                        {
                            EventBus.Publish(new LogMessageEvent("WARN", "QUICKSHARE", $"Rejected unsafe incoming Quick Share filename '{f.Name}': {reason}"));
                            await SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                            {
                                FrameType = QuickShareFrames.SharingFrameResponse,
                                ConnectionResponseStatus = QuickShareFrames.SharingResponseReject
                            }, sessionCts.Token).ConfigureAwait(false);
                            return;
                        }
                        fileTargets[f.PayloadId] = safePath;
                        fileNames.Add(f.Name);
                        totalBytes += Math.Max(0, f.Size);
                    }
                }

                dto = new NearbyTransferDto
                {
                    TransferId = transferId,
                    ProtocolId = "quickshare",
                    PeerId = peerId,
                    PeerName = peerName,
                    Direction = NearbyTransferDirection.Receive,
                    Status = NearbyTransferStatus.PendingApproval,
                    FileNames = fileNames,
                    TextPreview = isTextOnly ? intro.Texts[0].TextTitle : null,
                    TotalBytes = totalBytes,
                    VerificationPin = pin,
                    SavedFolderPath = isTextOnly ? null : incomingDir,
                    UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

                var approvalTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!registerIncoming(transferId, approvalTcs, sessionCts, dto))
                {
                    return;
                }

                onIncomingRequested(dto.Clone());

                bool accepted;
                using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token))
                {
                    waitCts.CancelAfter(ApprovalTimeout);
                    using var reg = waitCts.Token.Register(() => approvalTcs.TrySetResult(false));
                    accepted = await approvalTcs.Task.ConfigureAwait(false);
                }

                if (!accepted || sessionCts.IsCancellationRequested)
                {
                    await TrySendResponseAndDisconnectAsync(stream, d2d, QuickShareFrames.SharingResponseReject).ConfigureAwait(false);
                    dto.Status = sessionCts.IsCancellationRequested ? NearbyTransferStatus.Cancelled : NearbyTransferStatus.Declined;
                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    onTransferUpdated(dto.Clone());
                    return;
                }

                // 6. Send ACCEPT
                await SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                {
                    FrameType = QuickShareFrames.SharingFrameResponse,
                    ConnectionResponseStatus = QuickShareFrames.SharingResponseAccept
                }, sessionCts.Token).ConfigureAwait(false);

                dto.Status = NearbyTransferStatus.Transferring;
                dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                onTransferUpdated(dto.Clone());

                // 7. Receive payloads
                if (isTextOnly)
                {
                    var expectedIds = intro.Texts.Select(t => t.PayloadId).ToHashSet();
                    var textBuffers = new Dictionary<long, MemoryStream>();
                    var receivedTexts = new List<string>();

                    while (receivedTexts.Count < expectedIds.Count)
                    {
                        var frame = await ReadEncryptedOfflineFrameAsync(stream, d2d, sessionCts.Token).ConfigureAwait(false);
                        if (frame.FrameType == QuickShareFrames.NcFrameDisconnection) break;
                        if (frame.PayloadTransfer?.Header == null || frame.PayloadTransfer.Chunk == null) continue;
                        var pt = frame.PayloadTransfer;
                        if (!expectedIds.Contains(pt.Header.Id)) continue;

                        if (!textBuffers.TryGetValue(pt.Header.Id, out var ms))
                        {
                            ms = new MemoryStream();
                            textBuffers[pt.Header.Id] = ms;
                        }
                        if (pt.Chunk.Body.Length > 0) ms.Write(pt.Chunk.Body);
                        if ((pt.Chunk.Flags & QuickShareFrames.PayloadChunkLastFlag) != 0)
                        {
                            receivedTexts.Add(Encoding.UTF8.GetString(ms.ToArray()));
                        }
                    }

                    dto.TextPreview = string.Join(Environment.NewLine, receivedTexts);
                    dto.TransferredBytes = dto.TotalBytes;
                    dto.Status = NearbyTransferStatus.Completed;
                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    onTransferUpdated(dto.Clone());
                }
                else
                {
                    var openStreams = new Dictionary<long, (FileStream Fs, string PartPath, string TargetPath)>();
                    int completedFiles = 0;
                    long totalReceived = 0;
                    var sw = Stopwatch.StartNew();
                    long lastReportMs = 0;

                    try
                    {
                        while (completedFiles < fileTargets.Count)
                        {
                            var frame = await ReadEncryptedOfflineFrameAsync(stream, d2d, sessionCts.Token).ConfigureAwait(false);
                            if (frame.FrameType == QuickShareFrames.NcFrameDisconnection) break;
                            if (frame.PayloadTransfer?.Header == null || frame.PayloadTransfer.Chunk == null) continue;

                            var pt = frame.PayloadTransfer;
                            if (pt.PacketType == QuickShareFrames.PayloadPacketControl &&
                                pt.ControlEvent == QuickShareFrames.PayloadControlCanceled)
                            {
                                dto.Status = NearbyTransferStatus.Cancelled;
                                dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                onTransferUpdated(dto.Clone());
                                return;
                            }

                            long pid = pt.Header.Id;
                            if (!fileTargets.TryGetValue(pid, out string? targetPath)) continue;

                            if (!openStreams.TryGetValue(pid, out var fileState))
                            {
                                string? parent = Path.GetDirectoryName(targetPath);
                                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                                string partPath = targetPath + $".{Guid.NewGuid():N}.part";
                                partFiles.Add(partPath);
                                var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, FileChunkSize, useAsync: true);
                                fileState = (fs, partPath, targetPath);
                                openStreams[pid] = fileState;
                            }

                            if (pt.Chunk.Body.Length > 0)
                            {
                                await fileState.Fs.WriteAsync(pt.Chunk.Body, sessionCts.Token).ConfigureAwait(false);
                                totalReceived += pt.Chunk.Body.Length;

                                long elapsed = sw.ElapsedMilliseconds;
                                if (elapsed - lastReportMs >= 250)
                                {
                                    lastReportMs = elapsed;
                                    dto.TransferredBytes = totalReceived;
                                    dto.SpeedBytesPerSec = elapsed > 0 ? totalReceived / (elapsed / 1000.0) : 0;
                                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                    onTransferUpdated(dto.Clone());
                                }
                            }

                            if ((pt.Chunk.Flags & QuickShareFrames.PayloadChunkLastFlag) != 0)
                            {
                                await fileState.Fs.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                                await fileState.Fs.DisposeAsync().ConfigureAwait(false);
                                openStreams.Remove(pid);

                                string finalPath = LocalSendPathHelper.GetUniqueCollisionFreePath(fileState.TargetPath);
                                File.Move(fileState.PartPath, finalPath, overwrite: false);
                                partFiles.Remove(fileState.PartPath);
                                completedFiles++;
                            }
                        }
                    }
                    finally
                    {
                        foreach (var kv in openStreams.Values)
                        {
                            try { await kv.Fs.DisposeAsync().ConfigureAwait(false); } catch { }
                        }
                    }

                    dto.TransferredBytes = totalReceived;
                    dto.SpeedBytesPerSec = sw.Elapsed.TotalSeconds > 0 ? totalReceived / sw.Elapsed.TotalSeconds : 0;
                    dto.Status = completedFiles >= fileTargets.Count ? NearbyTransferStatus.Completed : NearbyTransferStatus.Failed;
                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    onTransferUpdated(dto.Clone());
                }

                await TrySendDisconnectAsync(stream, d2d).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (dto != null)
                {
                    dto.Status = NearbyTransferStatus.Cancelled;
                    dto.ErrorMessage = "Transfer cancelled.";
                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    onTransferUpdated(dto.Clone());
                }
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "QUICKSHARE", $"Incoming session error from {remoteIp}: {ex.Message}"));
                if (dto != null)
                {
                    dto.Status = NearbyTransferStatus.Failed;
                    dto.ErrorMessage = ex.Message;
                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    onTransferUpdated(dto.Clone());
                }
            }
            finally
            {
                foreach (string part in partFiles)
                {
                    try { if (File.Exists(part)) File.Delete(part); } catch { }
                }
                unregisterTransfer(transferId);
            }
        }

        // ==================== Outgoing (Initiator) ====================
        public async Task RunOutgoingAsync(
            string transferId,
            NearbyPeerDto peer,
            string localEndpointId,
            string localDeviceName,
            byte[] localEndpointInfo,
            List<(string FullPath, string Name, long Size, string MimeType)>? files,
            string? textPayload,
            CancellationToken ct,
            Action<NearbyTransferDto> onTransferUpdated)
        {
            bool isText = textPayload != null;
            long totalBytes = isText ? Encoding.UTF8.GetByteCount(textPayload!) : (files?.Sum(f => f.Size) ?? 0);
            var dto = new NearbyTransferDto
            {
                TransferId = transferId,
                ProtocolId = "quickshare",
                PeerId = peer.PeerId,
                PeerName = peer.DisplayName,
                Direction = NearbyTransferDirection.Send,
                Status = NearbyTransferStatus.Transferring,
                FileNames = isText
                    ? new List<string> { "Shared text" }
                    : (files?.Select(f => f.Name).ToList() ?? new List<string>()),
                TextPreview = textPayload,
                TotalBytes = totalBytes,
                UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            onTransferUpdated(dto.Clone());

            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(peer.IpAddress, peer.Port, ct).ConfigureAwait(false);
                await using var stream = tcp.GetStream();

                // 1. Plaintext ConnectionRequest
                await WriteFrameAsync(stream, QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
                {
                    FrameType = QuickShareFrames.NcFrameConnectionRequest,
                    ConnectionRequest = new QuickShareFrames.NcConnectionRequest
                    {
                        EndpointId = localEndpointId,
                        EndpointName = localDeviceName,
                        Nonce = RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue),
                        Mediums = new List<int> { QuickShareFrames.NcMediumWifiLan },
                        EndpointInfo = localEndpointInfo
                    }
                }), ct).ConfigureAwait(false);

                // 2. UKEY2 3-step handshake (Initiator)
                using var ukey = Ukey2Session.CreateInitiator();
                await WriteFrameAsync(stream, ukey.CreateClientInit(), ct).ConfigureAwait(false);
                byte[] serverInit = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
                ukey.ProcessServerInit(serverInit);
                await WriteFrameAsync(stream, ukey.GetClientFinished(), ct).ConfigureAwait(false);
                string pin = ukey.FourDigitPin ?? "0000";
                var d2d = ukey.ToConnectionContext();

                dto.VerificationPin = pin;
                dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                onTransferUpdated(dto.Clone());

                // 3. Plaintext ConnectionResponse exchange
                await WriteFrameAsync(stream, QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
                {
                    FrameType = QuickShareFrames.NcFrameConnectionResponse,
                    ConnectionResponse = new QuickShareFrames.NcConnectionResponse
                    {
                        Status = 0,
                        Response = QuickShareFrames.NcResponseAccept,
                        OsType = QuickShareFrames.OsTypeWindows
                    }
                }), ct).ConfigureAwait(false);
                _ = await ReadFrameAsync(stream, ct).ConfigureAwait(false);

                // 4. PairedKeyEncryption & PairedKeyResult
                await SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                {
                    FrameType = QuickShareFrames.SharingFramePairedKeyEncryption,
                    PairedKeySignedData = RandomNumberGenerator.GetBytes(72),
                    PairedKeySecretIdHash = RandomNumberGenerator.GetBytes(6)
                }, ct).ConfigureAwait(false);
                _ = await ReadSharingFrameAsync(stream, d2d, ct).ConfigureAwait(false);

                await SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                {
                    FrameType = QuickShareFrames.SharingFramePairedKeyResult,
                    PairedKeyResultStatus = QuickShareFrames.PairedKeyResultUnable,
                    PairedKeyResultOsType = QuickShareFrames.OsTypeWindows
                }, ct).ConfigureAwait(false);
                _ = await ReadSharingFrameAsync(stream, d2d, ct).ConfigureAwait(false);

                // 5. Send IntroductionFrame
                var intro = new QuickShareFrames.SharingFrame { FrameType = QuickShareFrames.SharingFrameIntroduction };
                var payloadIdsByFile = new List<(string FullPath, long PayloadId, long Size)>();
                long textPayloadId = 0;

                if (isText)
                {
                    textPayloadId = NextPositiveInt64();
                    bool isUrl = Uri.TryCreate(textPayload!.Trim(), UriKind.Absolute, out var uri) &&
                                 (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
                    intro.Texts.Add(new QuickShareFrames.SharingTextMeta
                    {
                        TextTitle = textPayload.Length > 64 ? textPayload.Substring(0, 64) : textPayload,
                        Type = isUrl ? QuickShareFrames.SharingTextUrl : QuickShareFrames.SharingTextPlain,
                        PayloadId = textPayloadId,
                        Size = totalBytes,
                        Id = NextPositiveInt64()
                    });
                }
                else if (files != null)
                {
                    foreach (var f in files)
                    {
                        long pid = NextPositiveInt64();
                        intro.Files.Add(new QuickShareFrames.SharingFileMeta
                        {
                            Name = f.Name,
                            Type = GuessSharingFileType(f.MimeType),
                            PayloadId = pid,
                            Size = f.Size,
                            MimeType = f.MimeType,
                            Id = NextPositiveInt64()
                        });
                        payloadIdsByFile.Add((f.FullPath, pid, f.Size));
                    }
                }

                await SendSharingFrameAsync(stream, d2d, intro, ct).ConfigureAwait(false);

                // 6. Wait for receiver ACCEPT/REJECT
                var response = await ReadSharingFrameAsync(stream, d2d, ct).ConfigureAwait(false);
                if (response == null || response.ConnectionResponseStatus != QuickShareFrames.SharingResponseAccept)
                {
                    dto.Status = NearbyTransferStatus.Declined;
                    dto.ErrorMessage = "Recipient declined the transfer.";
                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    onTransferUpdated(dto.Clone());
                    await TrySendDisconnectAsync(stream, d2d).ConfigureAwait(false);
                    return;
                }

                // 7. Stream payload(s)
                if (isText)
                {
                    byte[] textBytes = Encoding.UTF8.GetBytes(textPayload!);
                    await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                    {
                        FrameType = QuickShareFrames.NcFramePayloadTransfer,
                        PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                        {
                            PacketType = QuickShareFrames.PayloadPacketData,
                            Header = new QuickShareFrames.NcPayloadHeader { Id = textPayloadId, Type = QuickShareFrames.PayloadTypeBytes, TotalSize = textBytes.Length },
                            Chunk = new QuickShareFrames.NcPayloadChunk { Flags = 0, Offset = 0, Body = textBytes }
                        }
                    }, ct).ConfigureAwait(false);
                    await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                    {
                        FrameType = QuickShareFrames.NcFramePayloadTransfer,
                        PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                        {
                            PacketType = QuickShareFrames.PayloadPacketData,
                            Header = new QuickShareFrames.NcPayloadHeader { Id = textPayloadId, Type = QuickShareFrames.PayloadTypeBytes, TotalSize = textBytes.Length },
                            Chunk = new QuickShareFrames.NcPayloadChunk { Flags = QuickShareFrames.PayloadChunkLastFlag, Offset = textBytes.Length, Body = Array.Empty<byte>() }
                        }
                    }, ct).ConfigureAwait(false);
                }
                else
                {
                    long sentTotal = 0;
                    var sw = Stopwatch.StartNew();
                    long lastReportMs = 0;
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(FileChunkSize);

                    try
                    {
                        foreach (var (fullPath, pid, size) in payloadIdsByFile)
                        {
                            long fileOffset = 0;
                            await using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileChunkSize, useAsync: true);
                            while (true)
                            {
                                int read = await fs.ReadAsync(buffer.AsMemory(0, FileChunkSize), ct).ConfigureAwait(false);
                                if (read == 0) break;

                                byte[] slice = buffer.AsSpan(0, read).ToArray();
                                await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                                {
                                    FrameType = QuickShareFrames.NcFramePayloadTransfer,
                                    PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                                    {
                                        PacketType = QuickShareFrames.PayloadPacketData,
                                        Header = new QuickShareFrames.NcPayloadHeader { Id = pid, Type = QuickShareFrames.PayloadTypeFile, TotalSize = size, FileName = Path.GetFileName(fullPath) },
                                        Chunk = new QuickShareFrames.NcPayloadChunk { Flags = 0, Offset = fileOffset, Body = slice }
                                    }
                                }, ct).ConfigureAwait(false);

                                fileOffset += read;
                                sentTotal += read;

                                long elapsed = sw.ElapsedMilliseconds;
                                if (elapsed - lastReportMs >= 200)
                                {
                                    lastReportMs = elapsed;
                                    dto.TransferredBytes = sentTotal;
                                    dto.SpeedBytesPerSec = elapsed > 0 ? sentTotal / (elapsed / 1000.0) : 0;
                                    dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                    onTransferUpdated(dto.Clone());
                                }
                            }

                            // End-of-file chunk
                            await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                            {
                                FrameType = QuickShareFrames.NcFramePayloadTransfer,
                                PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                                {
                                    PacketType = QuickShareFrames.PayloadPacketData,
                                    Header = new QuickShareFrames.NcPayloadHeader { Id = pid, Type = QuickShareFrames.PayloadTypeFile, TotalSize = size, FileName = Path.GetFileName(fullPath) },
                                    Chunk = new QuickShareFrames.NcPayloadChunk { Flags = QuickShareFrames.PayloadChunkLastFlag, Offset = fileOffset, Body = Array.Empty<byte>() }
                                }
                            }, ct).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                dto.TransferredBytes = totalBytes;
                dto.Status = NearbyTransferStatus.Completed;
                dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                onTransferUpdated(dto.Clone());

                await TrySendDisconnectAsync(stream, d2d).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                dto.Status = NearbyTransferStatus.Cancelled;
                dto.ErrorMessage = "Transfer cancelled.";
                dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                onTransferUpdated(dto.Clone());
            }
            catch (Exception ex)
            {
                dto.Status = NearbyTransferStatus.Failed;
                dto.ErrorMessage = ex.Message;
                dto.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                onTransferUpdated(dto.Clone());
            }
        }

        private async Task TrySendResponseAndDisconnectAsync(Stream stream, D2DConnectionContext d2d, int responseStatus)
        {
            try
            {
                await SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                {
                    FrameType = QuickShareFrames.SharingFrameResponse,
                    ConnectionResponseStatus = responseStatus
                }, CancellationToken.None).ConfigureAwait(false);
                await TrySendDisconnectAsync(stream, d2d).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task TrySendDisconnectAsync(Stream stream, D2DConnectionContext d2d)
        {
            try
            {
                await SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                {
                    FrameType = QuickShareFrames.NcFrameDisconnection
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private static int GuessSharingFileType(string mimeType)
        {
            if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return QuickShareFrames.SharingFileImage;
            if (mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return QuickShareFrames.SharingFileVideo;
            if (mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return QuickShareFrames.SharingFileAudio;
            if (mimeType.Contains("pdf", StringComparison.OrdinalIgnoreCase) || mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) return QuickShareFrames.SharingFileDocument;
            return QuickShareFrames.SharingFileUnknown;
        }
    }
}
