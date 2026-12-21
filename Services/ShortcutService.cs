using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using KerkenezConnect.Common;

namespace KerkenezConnect.Services
{
    public static class ShortcutService
    {
        private const string ShortcutFileName = "Kerkenez Connect.lnk";
        private const string StartMenuSubfolderName = "Kerkenez";
        private const string ShortcutDescription = "Kerkenez Connect - Native KDE Connect Daemon for Windows";

        public static string StartMenuFolderPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            StartMenuSubfolderName);

        public static string StartMenuShortcutPath => Path.Combine(
            StartMenuFolderPath,
            ShortcutFileName);

        public static string LegacyStartMenuShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            ShortcutFileName);

        public static string DesktopShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            ShortcutFileName);

        public static string AltDesktopShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            ShortcutFileName);

        public static bool ShortcutsExist =>
            File.Exists(StartMenuShortcutPath) ||
            File.Exists(LegacyStartMenuShortcutPath) ||
            File.Exists(DesktopShortcutPath) ||
            File.Exists(AltDesktopShortcutPath);

        /// <summary>
        /// Creates or overwrites Desktop and/or Start Menu shortcuts pointing to the current executable.
        /// Uses native IShellLinkW COM interop (zero WScript.Shell / DLR dynamic overhead).
        /// </summary>
        public static bool CreateShortcuts(bool createDesktop = true, bool createStartMenu = true)
        {
            try
            {
                string exePath = WindowsIntegrationService.GetActualExecutablePath();
                if (!File.Exists(exePath)) return false;

                string iconLocation = WindowsIntegrationService.GetActualIconLocation(exePath);
                return CreateShortcutsAt(
                    exePath,
                    iconLocation,
                    StartMenuShortcutPath,
                    LegacyStartMenuShortcutPath,
                    DesktopShortcutPath,
                    createDesktop,
                    createStartMenu);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ShortcutService] Error creating shortcuts: {ex.Message}");
                return false;
            }
        }

        internal static bool CreateShortcutsAt(
            string exePath,
            string iconLocation,
            string startMenuShortcutPath,
            string? legacyStartMenuShortcutPath,
            string desktopShortcutPath,
            bool createDesktop = true,
            bool createStartMenu = true)
        {
            string workingDir = Path.GetDirectoryName(exePath) ?? "";
            bool allOk = true;

            if (createStartMenu)
            {
                string dir = Path.GetDirectoryName(startMenuShortcutPath) ?? "";
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                bool created = NativeMethods.CreateShellShortcut(startMenuShortcutPath, exePath, workingDir, ShortcutDescription, iconLocation);
                allOk &= created;

                if (created &&
                    !string.IsNullOrWhiteSpace(legacyStartMenuShortcutPath) &&
                    !string.Equals(legacyStartMenuShortcutPath, startMenuShortcutPath, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(legacyStartMenuShortcutPath))
                {
                    try
                    {
                        File.Delete(legacyStartMenuShortcutPath);
                    }
                    catch { }
                }
            }

            if (createDesktop)
            {
                string dir = Path.GetDirectoryName(desktopShortcutPath) ?? "";
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                bool created = NativeMethods.CreateShellShortcut(desktopShortcutPath, exePath, workingDir, ShortcutDescription, iconLocation);
                allOk &= created;
            }

            return allOk;
        }

        /// <summary>
        /// Heals existing shortcuts if the application was moved, updating TargetPath, WorkingDirectory, and Icon.
        /// Strictly heals only shortcuts that already exist without creating missing ones.
        /// </summary>
        public static void HealShortcutsIfMoved()
        {
            try
            {
                string exePath = WindowsIntegrationService.GetActualExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath) || WindowsIntegrationService.IsDotNetHost(exePath)) return;

                string iconLocation = WindowsIntegrationService.GetActualIconLocation(exePath);
                HealShortcutsAt(
                    exePath,
                    iconLocation,
                    StartMenuShortcutPath,
                    LegacyStartMenuShortcutPath,
                    DesktopShortcutPath,
                    AltDesktopShortcutPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ShortcutService] Error healing shortcuts: {ex.Message}");
            }
        }

        internal static void HealShortcutsAt(
            string exePath,
            string iconLocation,
            string startMenuShortcutPath,
            string? legacyStartMenuShortcutPath,
            string desktopShortcutPath,
            string altDesktopShortcutPath)
        {
            bool hasStartMenu = File.Exists(startMenuShortcutPath);
            bool hasLegacyStartMenu =
                !string.IsNullOrWhiteSpace(legacyStartMenuShortcutPath) &&
                !string.Equals(legacyStartMenuShortcutPath, startMenuShortcutPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(legacyStartMenuShortcutPath);
            bool hasDesktop = File.Exists(desktopShortcutPath);
            bool hasAltDesktop = !hasDesktop && File.Exists(altDesktopShortcutPath);

            if (hasStartMenu || hasLegacyStartMenu || hasDesktop || hasAltDesktop)
            {
                string workingDir = Path.GetDirectoryName(exePath) ?? "";

                if (hasStartMenu)
                {
                    HealSingleShortcut(startMenuShortcutPath, exePath, workingDir, ShortcutDescription, iconLocation);
                }

                if (hasLegacyStartMenu)
                {
                    HealSingleShortcut(legacyStartMenuShortcutPath!, exePath, workingDir, ShortcutDescription, iconLocation);
                }

                if (hasDesktop)
                {
                    HealSingleShortcut(desktopShortcutPath, exePath, workingDir, ShortcutDescription, iconLocation);
                }
                else if (hasAltDesktop)
                {
                    HealSingleShortcut(altDesktopShortcutPath, exePath, workingDir, ShortcutDescription, iconLocation);
                }
            }
        }

        private static void HealSingleShortcut(string shortcutPath, string exePath, string workingDir, string description, string iconLocation)
        {
            try
            {
                string? currentTarget = NativeMethods.GetShellShortcutTarget(shortcutPath);
                if (!string.Equals(currentTarget, exePath, StringComparison.OrdinalIgnoreCase))
                {
                    NativeMethods.CreateShellShortcut(shortcutPath, exePath, workingDir, description, iconLocation);
                }
            }
            catch { }
        }

        /// <summary>
        /// Removes any Desktop and Start Menu shortcuts during uninstallation.
        /// </summary>
        public static void DeleteShortcuts()
        {
            DeleteShortcutsAt(
                StartMenuFolderPath,
                StartMenuShortcutPath,
                LegacyStartMenuShortcutPath,
                DesktopShortcutPath,
                AltDesktopShortcutPath);
        }

        internal static void DeleteShortcutsAt(string? startMenuFolderPath, params string?[] candidatePaths)
        {
            foreach (var path in candidatePaths)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ShortcutService] Error deleting shortcut at '{path}': {ex.Message}");
                }
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(startMenuFolderPath) &&
                    Directory.Exists(startMenuFolderPath) &&
                    !Directory.EnumerateFileSystemEntries(startMenuFolderPath).Any())
                {
                    Directory.Delete(startMenuFolderPath, recursive: false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ShortcutService] Error deleting Start Menu folder at '{startMenuFolderPath}': {ex.Message}");
            }
        }
    }
}

