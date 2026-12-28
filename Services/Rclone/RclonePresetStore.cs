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
    /// Persists saved Rclone transfer/sync job presets to %AppData%\Kerkenez\connect\rclone\presets.json.
    /// </summary>
    public sealed class RclonePresetStore
    {
        private readonly object _lock = new();
        private readonly string _filePath;
        private List<RclonePresetDto> _presets = new();

        public event Action? PresetsChanged;
        public string FilePath => _filePath;

        public RclonePresetStore(string? filePathOverride = null)
        {
            _filePath = filePathOverride ?? RclonePaths.PresetsFilePath;
            Load();
        }

        public List<RclonePresetDto> GetPresets()
        {
            lock (_lock)
            {
                return _presets.Select(Clone).ToList();
            }
        }

        public bool TryGetPreset(string presetId, out RclonePresetDto? preset)
        {
            lock (_lock)
            {
                var found = _presets.FirstOrDefault(p => string.Equals(p.PresetId, presetId, StringComparison.Ordinal));
                preset = found != null ? Clone(found) : null;
                return preset != null;
            }
        }

        public RclonePresetDto AddOrUpdatePreset(RclonePresetDto preset)
        {
            string id = string.IsNullOrWhiteSpace(preset.PresetId) ? Guid.NewGuid().ToString("N") : preset.PresetId.Trim();
            var clean = new RclonePresetDto
            {
                PresetId = id,
                Name = string.IsNullOrWhiteSpace(preset.Name) ? "Transfer Preset" : preset.Name.Trim(),
                PeerDeviceId = preset.PeerDeviceId?.Trim() ?? string.Empty,
                ShareId = preset.ShareId?.Trim() ?? string.Empty,
                RemoteSubPath = preset.RemoteSubPath?.Trim() ?? string.Empty,
                Direction = string.Equals(preset.Direction, "Push", StringComparison.OrdinalIgnoreCase) ? "Push" : "Pull",
                Mode = string.Equals(preset.Mode, "Sync", StringComparison.OrdinalIgnoreCase) ? "Sync" : "Copy",
                LocalPath = preset.LocalPath?.Trim() ?? string.Empty,
                ExcludeRules = (preset.ExcludeRules ?? new List<string>())
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Select(r => r.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                VerifyChecksum = preset.VerifyChecksum,
                UseBackupDir = preset.UseBackupDir
            };

            lock (_lock)
            {
                int idx = _presets.FindIndex(p => string.Equals(p.PresetId, id, StringComparison.Ordinal));
                if (idx >= 0) _presets[idx] = clean;
                else _presets.Add(clean);
                SaveLocked();
            }

            PresetsChanged?.Invoke();
            return Clone(clean);
        }

        public bool RemovePreset(string presetId)
        {
            bool removed;
            lock (_lock)
            {
                removed = _presets.RemoveAll(p => string.Equals(p.PresetId, presetId, StringComparison.Ordinal)) > 0;
                if (removed) SaveLocked();
            }
            if (removed) PresetsChanged?.Invoke();
            return removed;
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
                        _presets = new();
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

                    _presets = string.IsNullOrWhiteSpace(json)
                        ? new()
                        : (JsonSerializer.Deserialize(json, ConnectJsonContext.Default.ListRclonePresetDto) ?? new());
                }
                catch
                {
                    _presets = new();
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

            string json = JsonSerializer.Serialize(_presets, ConnectJsonContext.Default.ListRclonePresetDto);
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }

        private static RclonePresetDto Clone(RclonePresetDto p) => new()
        {
            PresetId = p.PresetId,
            Name = p.Name,
            PeerDeviceId = p.PeerDeviceId,
            ShareId = p.ShareId,
            RemoteSubPath = p.RemoteSubPath,
            Direction = p.Direction,
            Mode = p.Mode,
            LocalPath = p.LocalPath,
            ExcludeRules = p.ExcludeRules != null ? new List<string>(p.ExcludeRules) : new(),
            VerifyChecksum = p.VerifyChecksum,
            UseBackupDir = p.UseBackupDir
        };
    }
}
