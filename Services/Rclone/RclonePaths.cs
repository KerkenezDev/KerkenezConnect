using System;
using System.IO;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Isolated filesystem paths for Kerkenez Connect's Rclone engine and state.
    /// Never touches global PATH rclone or %AppData%\rclone\rclone.conf.
    /// </summary>
    public static class RclonePaths
    {
        public static readonly string EngineDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "Kerkenez",
            "connect",
            "rclone");

        public static readonly string EngineExePath = Path.Combine(EngineDirectory, "rclone-kc.exe");
        public static readonly string EngineMetaPath = Path.Combine(EngineDirectory, "rclone-installed.json");

        public static readonly string DataDirectory = Path.Combine(ConfigService.AppDataFolder, "rclone");
        public static readonly string ConfigFilePath = Path.Combine(DataDirectory, "rclone.conf");
        public static readonly string CacheDirectory = Path.Combine(DataDirectory, "cache");
        public static readonly string BackupsDirectory = Path.Combine(DataDirectory, "backups");
        public static readonly string SharesFilePath = Path.Combine(DataDirectory, "shares.json");
        public static readonly string PresetsFilePath = Path.Combine(DataDirectory, "presets.json");

        public static readonly string TrustStoreFilePath = Path.Combine(ConfigService.AppDataFolder, "rclone_peers.dat");
    }
}
