using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Persists host-side Rclone share definitions to %AppData%\Kerkenez\connect\rclone\shares.json.
    /// Enforces RclonePathGuard validation and ReadOnly defaults on every write.
    /// </summary>
    public sealed class RcloneShareStore
    {
        private readonly object _lock = new();
        private readonly string _filePath;
        private List<RcloneShareConfigDto> _shares = new();

        public event Action? SharesChanged;
        public string FilePath => _filePath;

        public RcloneShareStore(string? filePathOverride = null)
        {
            _filePath = filePathOverride ?? RclonePaths.SharesFilePath;
            Load();
        }

        public List<RcloneShareConfigDto> GetShares()
        {
            lock (_lock)
            {
                return _shares.Select(Clone).ToList();
            }
        }

        public bool TryGetShare(string shareId, out RcloneShareConfigDto? share)
        {
            lock (_lock)
            {
                var found = _shares.FirstOrDefault(s => string.Equals(s.ShareId, shareId, StringComparison.Ordinal));
                share = found != null ? Clone(found) : null;
                return share != null;
            }
        }

        public bool AddOrUpdateShare(RcloneShareConfigDto share, out string? errorMessage, bool requirePathExists = true)
        {
            errorMessage = null;
            if (share == null)
            {
                errorMessage = "Share configuration is required.";
                return false;
            }

            if (!RclonePathGuard.ValidateSharePath(share.LocalPath, out string normalizedPath, out errorMessage, requirePathExists))
            {
                return false;
            }

            string shareId = string.IsNullOrWhiteSpace(share.ShareId) ? Guid.NewGuid().ToString("N") : share.ShareId.Trim();
            string name = string.IsNullOrWhiteSpace(share.Name)
                ? (Path.GetFileName(normalizedPath) is { Length: > 0 } leaf ? leaf : "Shared Folder")
                : share.Name.Trim();
            string accessMode = string.Equals(share.AccessMode, "ReadWrite", StringComparison.OrdinalIgnoreCase)
                ? "ReadWrite"
                : "ReadOnly";

            var clean = new RcloneShareConfigDto
            {
                ShareId = shareId,
                Name = name,
                LocalPath = normalizedPath,
                AccessMode = accessMode,
                AllowedPeerIds = (share.AllowedPeerIds ?? new List<string>())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                AutoStopMinutes = share.AutoStopMinutes is > 0 ? share.AutoStopMinutes : null,
                BandwidthLimitMBs = share.BandwidthLimitMBs is > 0 ? share.BandwidthLimitMBs : null
            };

            lock (_lock)
            {
                int idx = _shares.FindIndex(s => string.Equals(s.ShareId, shareId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    _shares[idx] = clean;
                }
                else
                {
                    _shares.Add(clean);
                }
                SaveLocked();
            }

            SharesChanged?.Invoke();
            return true;
        }

        public bool RemoveShare(string shareId)
        {
            bool removed;
            lock (_lock)
            {
                removed = _shares.RemoveAll(s => string.Equals(s.ShareId, shareId, StringComparison.Ordinal)) > 0;
                if (removed) SaveLocked();
            }
            if (removed) SharesChanged?.Invoke();
            return removed;
        }

        public static bool IsPeerAllowed(RcloneShareConfigDto share, string peerDeviceId)
        {
            if (string.IsNullOrWhiteSpace(peerDeviceId)) return false;
            if (share.AllowedPeerIds == null || share.AllowedPeerIds.Count == 0)
            {
                return true; // Empty allowlist = all paired KC peers
            }
            return share.AllowedPeerIds.Any(id => string.Equals(id, peerDeviceId, StringComparison.OrdinalIgnoreCase));
        }

        public void Reload()
        {
            Load();
        }

        private void Load()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_filePath))
                    {
                        _shares = new();
                        return;
                    }

                    string? json = null;
                    for (int i = 0; i < 3; i++)
                    {
                        try
                        {
                            json = File.ReadAllText(_filePath);
                            break;
                        }
                        catch (IOException) when (i < 2)
                        {
                            Thread.Sleep(15);
                        }
                    }

                    _shares = string.IsNullOrWhiteSpace(json)
                        ? new()
                        : (JsonSerializer.Deserialize(json, ConnectJsonContext.Default.ListRcloneShareConfigDto) ?? new());
                }
                catch
                {
                    _shares = new();
                }
            }
        }

        private void SaveLocked()
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(_shares, ConnectJsonContext.Default.ListRcloneShareConfigDto);
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }

        private static RcloneShareConfigDto Clone(RcloneShareConfigDto s) => new()
        {
            ShareId = s.ShareId,
            Name = s.Name,
            LocalPath = s.LocalPath,
            AccessMode = s.AccessMode,
            AllowedPeerIds = s.AllowedPeerIds != null ? new List<string>(s.AllowedPeerIds) : new(),
            AutoStopMinutes = s.AutoStopMinutes,
            BandwidthLimitMBs = s.BandwidthLimitMBs,
            IsActive = s.IsActive,
            ActivePeerCount = s.ActivePeerCount
        };
    }
}
