using System;
using System.Diagnostics;
using System.IO;
using KerkenezConnect.Common;

namespace KerkenezConnect.Services
{
    public static class ShortcutService
    {
        public static string StartMenuShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "Kerkenez Connect.lnk");

        public static string DesktopShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "Kerkenez Connect.lnk");

        public static string AltDesktopShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            "Kerkenez Connect.lnk");

        public static bool ShortcutsExist => File.Exists(StartMenuShortcutPath) || File.Exists(DesktopShortcutPath) || File.Exists(AltDesktopShortcutPath);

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
                string workingDir = Path.GetDirectoryName(exePath) ?? "";
                const string description = "Kerkenez Connect - Native KDE Connect Daemon for Windows";

                if (createStartMenu)
                {
                    string dir = Path.GetDirectoryName(StartMenuShortcutPath) ?? "";
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    NativeMethods.CreateShellShortcut(StartMenuShortcutPath, exePath, workingDir, description, iconLocation);
                }

                if (createDesktop)
                {
                    string dir = Path.GetDirectoryName(DesktopShortcutPath) ?? "";
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    NativeMethods.CreateShellShortcut(DesktopShortcutPath, exePath, workingDir, description, iconLocation);
                }

                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ShortcutService] Error creating shortcuts: {ex.Message}");
                return false;
            }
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

                bool hasStartMenu = File.Exists(StartMenuShortcutPath);
                bool hasDesktop = File.Exists(DesktopShortcutPath);
                bool hasAltDesktop = !hasDesktop && File.Exists(AltDesktopShortcutPath);

                if (hasStartMenu || hasDesktop || hasAltDesktop)
                {
                    string iconLocation = WindowsIntegrationService.GetActualIconLocation(exePath);
                    string workingDir = Path.GetDirectoryName(exePath) ?? "";
                    const string description = "Kerkenez Connect - Native KDE Connect Daemon for Windows";

                    if (hasStartMenu)
                    {
                        HealSingleShortcut(StartMenuShortcutPath, exePath, workingDir, description, iconLocation);
                    }

                    if (hasDesktop)
                    {
                        HealSingleShortcut(DesktopShortcutPath, exePath, workingDir, description, iconLocation);
                    }
                    else if (hasAltDesktop)
                    {
                        HealSingleShortcut(AltDesktopShortcutPath, exePath, workingDir, description, iconLocation);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ShortcutService] Error healing shortcuts: {ex.Message}");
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
            var candidatePaths = new[]
            {
                StartMenuShortcutPath,
                DesktopShortcutPath,
                AltDesktopShortcutPath
            };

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
        }
    }
}

