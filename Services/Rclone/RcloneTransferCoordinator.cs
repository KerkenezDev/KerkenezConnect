using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Client-side coordinator for remote browsing, Smart Copy, Dry-Run Safe Mirror Sync,
    /// Hash Verify, live bandwidth throttling, cancellation, and host progress heartbeats.
    /// </summary>
    public sealed class RcloneTransferCoordinator : IDisposable
    {
        private sealed class ActiveJob : IDisposable
        {
            public RcloneTransferStateDto State { get; }
            public RcloneClientSession Session { get; }
            public long RcJobId { get; set; }
            public CancellationTokenSource Cts { get; } = new();

            public ActiveJob(RcloneTransferStateDto state, RcloneClientSession session)
            {
                State = state;
                Session = session;
            }

            public void Dispose()
            {
                try { Cts.Cancel(); } catch { }
                Session.Dispose();
                Cts.Dispose();
            }
        }

        private readonly Func<CancellationToken, Task<RcloneRcClient>> _rcClientProvider;
        private readonly Action _onJobIncrement;
        private readonly Action _onJobDecrement;
        private readonly string? _backupsRootOverride;
        private readonly object _lock = new();
        private readonly Dictionary<string, ActiveJob> _activeJobs = new(StringComparer.Ordinal);
        private readonly List<RcloneTransferStateDto> _recentJobs = new();
        private bool _disposed;

        public event Action? StateChanged;

        public bool HasActiveTransfers
        {
            get { lock (_lock) return _activeJobs.Count > 0; }
        }

        public RcloneTransferCoordinator(
            Func<CancellationToken, Task<RcloneRcClient>> rcClientProvider,
            Action onJobIncrement,
            Action onJobDecrement,
            string? backupsRootOverride = null)
        {
            _rcClientProvider = rcClientProvider;
            _onJobIncrement = onJobIncrement;
            _onJobDecrement = onJobDecrement;
            _backupsRootOverride = backupsRootOverride;
        }

        /// <summary>
        /// Resolves a non-overlapping external Safe Trash path for Pull Sync.
        /// Prefers a same-volume sibling (&lt;destParent&gt;\.kc-backups\&lt;jobId&gt;\&lt;timestamp&gt;) for instant NTFS renames
        /// without C: bloat; falls back to %AppData%\Kerkenez\connect\rclone\backups\ if parent is a drive root or unwritable.
        /// </summary>
        public static (string BackupDir, bool UsedSameVolumeSibling) ResolvePullBackupDir(
            string localDestPath,
            string jobId,
            string? appDataBackupsRootOverride = null,
            Func<string, bool>? probeWritableOverride = null)
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            string safeJob = string.IsNullOrWhiteSpace(jobId) ? "job" : jobId;
            string fallbackRoot = appDataBackupsRootOverride ?? RclonePaths.BackupsDirectory;
            string fallback = Path.Combine(fallbackRoot, safeJob, stamp);

            if (string.IsNullOrWhiteSpace(localDestPath) || !Path.IsPathFullyQualified(localDestPath))
            {
                return (fallback, false);
            }

            try
            {
                string fullDest = Path.GetFullPath(localDestPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string? parent = Path.GetDirectoryName(fullDest);
                if (string.IsNullOrWhiteSpace(parent))
                {
                    return (fallback, false);
                }

                string? root = Path.GetPathRoot(parent);
                if (!string.IsNullOrEmpty(root) &&
                    string.Equals(parent.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                {
                    return (fallback, false);
                }

                bool writable = probeWritableOverride != null ? probeWritableOverride(parent) : ProbeDirectoryWritable(parent);
                if (!writable)
                {
                    return (fallback, false);
                }

                return (Path.Combine(parent, ".kc-backups", safeJob, stamp), true);
            }
            catch
            {
                return (fallback, false);
            }
        }

        public async Task<(bool Ok, List<RcloneRemoteEntryDto> Entries, string? ErrorCode, string? ErrorMessage)> BrowseRemoteShareAsync(
            RcloneTrustedPeer peer,
            string shareId,
            string? remotePath,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            CancellationToken ct = default)
        {
            RcloneRcClient rc;
            try
            {
                rc = await _rcClientProvider(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, new(), RcloneErrorCodes.EngineUnavailable, ex.Message);
            }

            var opened = await RcloneClientSession.OpenAsync(
                peer.LastKnownIp, peer.ControlPort, shareId, localCert, trustStore, rc, remoteSubPath: null, ct).ConfigureAwait(false);
            if (!opened.Ok || opened.Session == null)
            {
                return (false, new(), opened.ErrorCode, opened.ErrorMessage);
            }

            using var session = opened.Session;
            try
            {
                string cleanRemote = (remotePath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
                byte[] body = JsonSerializer.SerializeToUtf8Bytes(
                    new RcloneRcListRequest
                    {
                        Fs = session.EphemeralSftpFsString,
                        Remote = cleanRemote,
                        Opt = new RcloneRcListOpt { Recurse = false, NoMimeType = true }
                    },
                    ConnectJsonContext.Default.RcloneRcListRequest);

                var resp = await rc.ListOperationsAsync(body, ct).ConfigureAwait(false);
                var entries = resp.List.Select(e => new RcloneRemoteEntryDto
                {
                    Name = e.Name,
                    Path = e.Path,
                    Size = e.Size,
                    ModTime = e.ModTime,
                    IsDir = e.IsDir
                }).ToList();
                return (true, entries, null, null);
            }
            catch (Exception ex)
            {
                return (false, new(), RcloneErrorCodes.InternalError, ex.Message);
            }
        }

        public async Task<(bool Ok, RcloneSyncPreviewDto? Preview, string? ErrorCode, string? ErrorMessage)> PreviewSyncAsync(
            RcloneTrustedPeer peer,
            string shareId,
            string? remoteSubPath,
            string localPath,
            string direction,
            List<string>? excludeRules,
            bool verifyChecksum,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            CancellationToken ct = default)
        {
            bool isPush = string.Equals(direction, "Push", StringComparison.OrdinalIgnoreCase);
            RcloneRcClient rc;
            try
            {
                rc = await _rcClientProvider(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, null, RcloneErrorCodes.EngineUnavailable, ex.Message);
            }

            var opened = await RcloneClientSession.OpenAsync(
                peer.LastKnownIp, peer.ControlPort, shareId, localCert, trustStore, rc, remoteSubPath, ct).ConfigureAwait(false);
            if (!opened.Ok || opened.Session == null)
            {
                return (false, null, opened.ErrorCode, opened.ErrorMessage);
            }

            using var session = opened.Session;
            try
            {
                string localFs = RclonePathGuard.BuildLocalFsString(localPath);
                var req = new RcloneRcTransferRequest
                {
                    SrcFs = isPush ? localFs : session.EphemeralSftpFsString,
                    DstFs = isPush ? session.EphemeralSftpFsString : localFs,
                    Combined = true,
                    MissingOnSrc = true,
                    MissingOnDst = true,
                    Differ = true,
                    Config = new RcloneRcConfig
                    {
                        DryRun = true,
                        CheckSum = verifyChecksum ? true : null
                    },
                    Filter = BuildFilter(excludeRules)
                };

                byte[] body = JsonSerializer.SerializeToUtf8Bytes(req, ConnectJsonContext.Default.RcloneRcTransferRequest);
                string rawJson = await rc.StartSyncAsync(body, ct).ConfigureAwait(false);
                var preview = ParseSyncPreview(rawJson, isPush, localPath);
                return (true, preview, null, null);
            }
            catch (Exception ex)
            {
                return (false, null, RcloneErrorCodes.InternalError, ex.Message);
            }
        }

        public async Task<(bool Ok, RcloneVerifyResultDto? Result, string? ErrorCode, string? ErrorMessage)> VerifyFolderAsync(
            RcloneTrustedPeer peer,
            string shareId,
            string? remoteSubPath,
            string localPath,
            List<string>? excludeRules,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            CancellationToken ct = default)
        {
            RcloneRcClient rc;
            try
            {
                rc = await _rcClientProvider(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, null, RcloneErrorCodes.EngineUnavailable, ex.Message);
            }

            var opened = await RcloneClientSession.OpenAsync(
                peer.LastKnownIp, peer.ControlPort, shareId, localCert, trustStore, rc, remoteSubPath, ct).ConfigureAwait(false);
            if (!opened.Ok || opened.Session == null)
            {
                return (false, null, opened.ErrorCode, opened.ErrorMessage);
            }

            using var session = opened.Session;
            try
            {
                string localFs = RclonePathGuard.BuildLocalFsString(localPath);
                var req = new RcloneRcTransferRequest
                {
                    SrcFs = session.EphemeralSftpFsString,
                    DstFs = localFs,
                    Combined = true,
                    MissingOnSrc = true,
                    MissingOnDst = true,
                    Differ = true,
                    Match = true,
                    Filter = BuildFilter(excludeRules)
                };

                byte[] body = JsonSerializer.SerializeToUtf8Bytes(req, ConnectJsonContext.Default.RcloneRcTransferRequest);
                string rawJson = await rc.CheckOperationsAsync(body, ct).ConfigureAwait(false);
                return (true, ParseVerifyResult(rawJson), null, null);
            }
            catch (Exception ex)
            {
                return (false, null, RcloneErrorCodes.InternalError, ex.Message);
            }
        }

        public Task<(bool Ok, string? JobId, string? ErrorCode, string? ErrorMessage)> StartCopyJobAsync(
            RcloneTrustedPeer peer,
            string shareId,
            string? remoteSubPath,
            string localPath,
            string direction,
            List<string>? excludeRules,
            bool verifyChecksum,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            CancellationToken ct = default)
        {
            return StartTransferCoreAsync(
                peer, shareId, remoteSubPath, localPath, direction, mode: "Copy",
                excludeRules, verifyChecksum, useBackupDir: false, localCert, trustStore, ct);
        }

        public Task<(bool Ok, string? JobId, string? ErrorCode, string? ErrorMessage)> StartSyncJobAsync(
            RcloneTrustedPeer peer,
            string shareId,
            string? remoteSubPath,
            string localPath,
            string direction,
            List<string>? excludeRules,
            bool verifyChecksum,
            bool useBackupDir,
            bool confirmedPreview,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            CancellationToken ct = default)
        {
            if (!confirmedPreview)
            {
                return Task.FromResult<(bool, string?, string?, string?)>((
                    false,
                    null,
                    "preview_required",
                    "Mirror sync requires dry-run preview confirmation before execution."));
            }

            return StartTransferCoreAsync(
                peer, shareId, remoteSubPath, localPath, direction, mode: "Sync",
                excludeRules, verifyChecksum, useBackupDir, localCert, trustStore, ct);
        }

        public async Task<bool> SetBandwidthLimitAsync(int mbPerSec, CancellationToken ct = default)
        {
            try
            {
                var rc = await _rcClientProvider(ct).ConfigureAwait(false);
                string rate = mbPerSec > 0 ? $"{mbPerSec}M" : "off";
                await rc.SetBandwidthLimitAsync(rate, ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> CancelJobAsync(string jobId, CancellationToken ct = default)
        {
            ActiveJob? job;
            lock (_lock)
            {
                if (!_activeJobs.TryGetValue(jobId, out job)) return false;
            }

            job.State.Status = "Cancelled";
            try
            {
                if (job.RcJobId > 0)
                {
                    var rc = await _rcClientProvider(ct).ConfigureAwait(false);
                    await rc.StopJobAsync(job.RcJobId, ct).ConfigureAwait(false);
                }
            }
            catch { }

            try { job.Cts.Cancel(); } catch { }
            job.Session.Dispose();
            StateChanged?.Invoke();
            return true;
        }

        public List<RcloneTransferStateDto> GetTransfers()
        {
            lock (_lock)
            {
                var list = _activeJobs.Values.Select(j => CloneTransfer(j.State)).ToList();
                list.AddRange(_recentJobs.Select(CloneTransfer));
                return list;
            }
        }

        private async Task<(bool Ok, string? JobId, string? ErrorCode, string? ErrorMessage)> StartTransferCoreAsync(
            RcloneTrustedPeer peer,
            string shareId,
            string? remoteSubPath,
            string localPath,
            string direction,
            string mode,
            List<string>? excludeRules,
            bool verifyChecksum,
            bool useBackupDir,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool isPush = string.Equals(direction, "Push", StringComparison.OrdinalIgnoreCase);
            bool isSync = string.Equals(mode, "Sync", StringComparison.OrdinalIgnoreCase);

            RcloneRcClient rc;
            try
            {
                rc = await _rcClientProvider(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, null, RcloneErrorCodes.EngineUnavailable, ex.Message);
            }

            var opened = await RcloneClientSession.OpenAsync(
                peer.LastKnownIp, peer.ControlPort, shareId, localCert, trustStore, rc, remoteSubPath, ct).ConfigureAwait(false);
            if (!opened.Ok || opened.Session == null)
            {
                return (false, null, opened.ErrorCode, opened.ErrorMessage);
            }

            var session = opened.Session;
            string jobId = Guid.NewGuid().ToString("N");
            string localFs = RclonePathGuard.BuildLocalFsString(localPath);

            // Safe Trash strictly on Pull Sync only — NEVER pass local BackupDir on Push Sync!
            string? backupDir = null;
            if (isSync && useBackupDir && !isPush)
            {
                backupDir = ResolvePullBackupDir(localPath, jobId, _backupsRootOverride).BackupDir;
            }

            var req = new RcloneRcTransferRequest
            {
                SrcFs = isPush ? localFs : session.EphemeralSftpFsString,
                DstFs = isPush ? session.EphemeralSftpFsString : localFs,
                Async = true,
                Group = $"kc-{jobId}",
                Config = new RcloneRcConfig
                {
                    BackupDir = backupDir,
                    CheckSum = verifyChecksum ? true : null
                },
                Filter = BuildFilter(excludeRules)
            };

            long rcJobId;
            try
            {
                byte[] body = JsonSerializer.SerializeToUtf8Bytes(req, ConnectJsonContext.Default.RcloneRcTransferRequest);
                string rawResp = isSync
                    ? await rc.StartSyncAsync(body, ct).ConfigureAwait(false)
                    : await rc.StartCopyAsync(body, ct).ConfigureAwait(false);
                var asyncResp = JsonSerializer.Deserialize(rawResp, ConnectJsonContext.Default.RcloneRcAsyncJobResponse);
                rcJobId = asyncResp?.Jobid ?? 0;
            }
            catch (Exception ex)
            {
                session.Dispose();
                return (false, null, RcloneErrorCodes.InternalError, ex.Message);
            }

            var state = new RcloneTransferStateDto
            {
                JobId = jobId,
                PeerDeviceId = peer.DeviceId,
                PeerName = peer.DeviceName,
                ShareId = shareId,
                Direction = isPush ? "Push" : "Pull",
                Mode = isSync ? "Sync" : "Copy",
                Status = "Running"
            };

            var activeJob = new ActiveJob(state, session) { RcJobId = rcJobId };
            lock (_lock) _activeJobs[jobId] = activeJob;
            _onJobIncrement();
            StateChanged?.Invoke();

            _ = Task.Run(() => PollJobAsync(activeJob, rc, isPush));
            return (true, jobId, null, null);
        }

        private async Task PollJobAsync(ActiveJob job, RcloneRcClient rc, bool isPush)
        {
            long lastHeartbeatTicks = 0;
            try
            {
                while (!job.Cts.IsCancellationRequested)
                {
                    try
                    {
                        var stats = await rc.GetStatsAsync(ct: job.Cts.Token).ConfigureAwait(false);
                        job.State.BytesTransferred = stats.Bytes;
                        job.State.TotalBytes = stats.TotalBytes;
                        job.State.BytesPerSec = (long)Math.Max(0, stats.Speed);
                        job.State.EtaSeconds = stats.Eta.HasValue ? (int)Math.Max(0, stats.Eta.Value) : null;
                        job.State.Percent = stats.TotalBytes > 0
                            ? Math.Clamp(stats.Bytes * 100.0 / stats.TotalBytes, 0.0, 100.0)
                            : 0.0;
                        job.State.CurrentFile = stats.Transferring?.FirstOrDefault()?.Name;

                        long nowTicks = Environment.TickCount64;
                        if (!isPush && nowTicks - lastHeartbeatTicks >= 1000)
                        {
                            lastHeartbeatTicks = nowTicks;
                            await job.Session.SendProgressHeartbeatAsync(new RcloneProgressHeartbeatPayload
                            {
                                SessionId = job.Session.SessionId,
                                ShareId = job.State.ShareId,
                                CurrentFile = job.State.CurrentFile,
                                Percent = job.State.Percent,
                                BytesTransferred = job.State.BytesTransferred,
                                TotalBytes = job.State.TotalBytes,
                                BytesPerSec = job.State.BytesPerSec
                            }, job.Cts.Token).ConfigureAwait(false);
                        }

                        var status = await rc.GetJobStatusAsync(job.RcJobId, job.Cts.Token).ConfigureAwait(false);
                        if (status.Finished)
                        {
                            if (job.State.Status != "Cancelled")
                            {
                                job.State.Status = status.Success ? "Completed" : "Failed";
                                job.State.ErrorMessage = status.Error;
                                if (status.Success) job.State.Percent = 100.0;
                            }
                            break;
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch { }

                    StateChanged?.Invoke();
                    await Task.Delay(500, job.Cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (!isPush && job.State.Status == "Completed")
                {
                    try
                    {
                        await job.Session.SendProgressHeartbeatAsync(new RcloneProgressHeartbeatPayload
                        {
                            SessionId = job.Session.SessionId,
                            ShareId = job.State.ShareId,
                            CurrentFile = job.State.CurrentFile,
                            Percent = 100.0,
                            BytesTransferred = job.State.BytesTransferred,
                            TotalBytes = job.State.TotalBytes,
                            BytesPerSec = 0
                        }).ConfigureAwait(false);
                    }
                    catch { }
                }

                lock (_lock)
                {
                    _activeJobs.Remove(job.State.JobId);
                    _recentJobs.Insert(0, CloneTransfer(job.State));
                    if (_recentJobs.Count > 20) _recentJobs.RemoveRange(20, _recentJobs.Count - 20);
                }

                job.Dispose();
                _onJobDecrement();
                StateChanged?.Invoke();
            }
        }

        private RcloneSyncPreviewDto ParseSyncPreview(string rawJson, bool isPush, string localPath)
        {
            var dto = new RcloneSyncPreviewDto
            {
                SafeTrashSupported = !isPush,
                SafeTrashWarning = isPush
                    ? "Safe Trash is unavailable for Push Mirror Sync because rclone requires BackupDir on the destination remote."
                    : null,
                PlannedBackupDir = isPush ? null : ResolvePullBackupDir(localPath, "preview", _backupsRootOverride).BackupDir
            };

            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;

                AddPreviewEntries(root, "missingOnDst", "add", dto);
                AddPreviewEntries(root, "differ", "update", dto);
                AddPreviewEntries(root, "missingOnSrc", "delete", dto);
            }
            catch { }

            return dto;
        }

        private static void AddPreviewEntries(JsonElement root, string propName, string action, RcloneSyncPreviewDto dto)
        {
            if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var el in arr.EnumerateArray())
            {
                string path = el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.ToString();
                if (string.IsNullOrEmpty(path)) continue;
                dto.Items.Add(new RcloneSyncPreviewItemDto { Path = path, Action = action });
                switch (action)
                {
                    case "add": dto.AddCount++; break;
                    case "update": dto.UpdateCount++; break;
                    case "delete": dto.DeleteCount++; break;
                }
            }
        }

        private static RcloneVerifyResultDto ParseVerifyResult(string rawJson)
        {
            var dto = new RcloneVerifyResultDto();
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                dto.MatchedCount = ReadStringArray(root, "match", null);
                dto.DifferCount = ReadStringArray(root, "differ", dto.DifferingFiles);
                dto.MissingOnSrcCount = ReadStringArray(root, "missingOnSrc", dto.MissingOnSrcFiles);
                dto.MissingOnDstCount = ReadStringArray(root, "missingOnDst", dto.MissingOnDstFiles);
            }
            catch { }
            return dto;
        }

        private static int ReadStringArray(JsonElement root, string propName, List<string>? target)
        {
            if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return 0;
            int count = 0;
            foreach (var el in arr.EnumerateArray())
            {
                count++;
                if (target != null && el.ValueKind == JsonValueKind.String)
                {
                    string? s = el.GetString();
                    if (!string.IsNullOrEmpty(s)) target.Add(s);
                }
            }
            return count;
        }

        private static RcloneRcFilter? BuildFilter(List<string>? excludeRules)
        {
            if (excludeRules == null || excludeRules.Count == 0) return null;
            var clean = excludeRules.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToList();
            return clean.Count > 0 ? new RcloneRcFilter { ExcludeRule = clean } : null;
        }

        private static bool ProbeDirectoryWritable(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return false;
                string probe = Path.Combine(dir, ".kc-write-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static RcloneTransferStateDto CloneTransfer(RcloneTransferStateDto s) => new()
        {
            JobId = s.JobId,
            PeerDeviceId = s.PeerDeviceId,
            PeerName = s.PeerName,
            ShareId = s.ShareId,
            Direction = s.Direction,
            Mode = s.Mode,
            Status = s.Status,
            Percent = s.Percent,
            BytesTransferred = s.BytesTransferred,
            TotalBytes = s.TotalBytes,
            BytesPerSec = s.BytesPerSec,
            EtaSeconds = s.EtaSeconds,
            CurrentFile = s.CurrentFile,
            ErrorMessage = s.ErrorMessage
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            List<ActiveJob> jobs;
            lock (_lock)
            {
                jobs = _activeJobs.Values.ToList();
                _activeJobs.Clear();
            }
            foreach (var j in jobs)
            {
                j.Dispose();
                _onJobDecrement();
            }
        }
    }
}
