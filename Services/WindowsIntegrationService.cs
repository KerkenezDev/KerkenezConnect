using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using KerkenezConnect.Common;
using Microsoft.Win32;

namespace KerkenezConnect.Services
{
    public static class WindowsIntegrationService
    {
        private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\KerkenezConnect";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "KerkenezConnect";
        private const string FileContextMenuKeyPath = @"Software\Classes\*\shell\KerkenezConnect";
        private const string DirContextMenuKeyPath = @"Software\Classes\Directory\shell\KerkenezConnect";
        private const string DisplayName = "Kerkenez Connect";
        private const string Publisher = "Kerkenez Dev";
        private const string UrlInfoAbout = "https://github.com/KerkenezDev/KerkenezConnect";

        /// <summary>
        /// Gets the active application version dynamically from assembly metadata (e.g. "1.0.0").
        /// </summary>
        public static string CurrentVersion
        {
            get
            {
                try
                {
                    var infoVer = typeof(WindowsIntegrationService).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                        .InformationalVersion;

                    if (!string.IsNullOrWhiteSpace(infoVer))
                    {
                        int plusIdx = infoVer.IndexOf('+');
                        string clean = plusIdx > 0 ? infoVer.Substring(0, plusIdx) : infoVer;
                        clean = clean.Trim();
                        if (!string.IsNullOrEmpty(clean)) return clean;
                    }
                }
                catch { }

                try
                {
                    var ver = typeof(WindowsIntegrationService).Assembly.GetName().Version;
                    if (ver != null)
                    {
                        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
                    }
                }
                catch { }

                return "1.1.1";
            }
        }

        /// <summary>
        /// Determines whether a given path refers to the dotnet runtime host (dotnet.exe) instead of the actual application.
        /// </summary>
        public static bool IsDotNetHost(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            string fileName = Path.GetFileName(path);
            return fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Resolves the actual application executable (KerkenezConnect.exe), strictly preventing shortcuts or registry
        /// keys from ever pointing to dotnet.exe under any execution mode (dotnet run, debugger, or direct launch).
        /// </summary>
        public static string GetActualExecutablePath()
        {
            try
            {
                // 1. Direct Environment.ProcessPath if valid and not the dotnet host
                string? procPath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(procPath) && !IsDotNetHost(procPath) && File.Exists(procPath))
                {
                    return Path.GetFullPath(procPath);
                }

                // 3. Current base directory (where the DLL/EXE reside)
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    string candidate = Path.Combine(baseDir, "KerkenezConnect.exe");
                    if (File.Exists(candidate))
                    {
                        return Path.GetFullPath(candidate);
                    }
                }

                // 4. Application base directory candidate
                string baseCandidate = Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");
                if (File.Exists(baseCandidate))
                {
                    return Path.GetFullPath(baseCandidate);
                }

                // 5. Search adjacent publish folder or parent project folders
                string appDir = AppContext.BaseDirectory;
                if (!string.IsNullOrWhiteSpace(appDir))
                {
                    string publishCandidate = Path.Combine(appDir, "publish", "KerkenezConnect.exe");
                    if (File.Exists(publishCandidate)) return Path.GetFullPath(publishCandidate);

                    DirectoryInfo? parent = Directory.GetParent(appDir);
                    for (int i = 0; i < 4 && parent != null; i++)
                    {
                        string pub = Path.Combine(parent.FullName, "publish", "KerkenezConnect.exe");
                        if (File.Exists(pub)) return Path.GetFullPath(pub);

                        string direct = Path.Combine(parent.FullName, "KerkenezConnect.exe");
                        if (File.Exists(direct)) return Path.GetFullPath(direct);

                        parent = parent.Parent;
                    }
                }

                // Fallback: strictly KerkenezConnect.exe in base directory, NEVER dotnet.exe
                return Path.Combine(baseDir ?? AppContext.BaseDirectory, "KerkenezConnect.exe");
            }
            catch
            {
                return Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");
            }
        }

        /// <summary>
        /// Resolves the actual icon location for shortcuts and registry entries.
        /// Prioritizes app.ico in the application directory or the embedded icon at index 0 of KerkenezConnect.exe.
        /// Strictly NEVER points to dotnet.exe.
        /// </summary>
        public static string GetActualIconLocation(string? exePath = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(exePath) || IsDotNetHost(exePath))
                {
                    exePath = GetActualExecutablePath();
                }

                string dir = Path.GetDirectoryName(exePath) ?? "";
                string icoCandidate = Path.Combine(dir, "app.ico");
                if (File.Exists(icoCandidate))
                {
                    return icoCandidate;
                }

                // Search parent dirs if running in debug/build tree
                DirectoryInfo? parent = Directory.GetParent(dir);
                for (int i = 0; i < 4 && parent != null; i++)
                {
                    string pIco = Path.Combine(parent.FullName, "app.ico");
                    if (File.Exists(pIco)) return pIco;
                    parent = parent.Parent;
                }

                return $"{exePath},0";
            }
            catch
            {
                return !string.IsNullOrWhiteSpace(exePath) ? $"{exePath},0" : "KerkenezConnect.exe,0";
            }
        }

        public static string SendToShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.SendTo),
            "Kerkenez Connect.lnk");

        /// <summary>
        /// Registers or updates all Windows integrations under HKCU (Uninstall entry, Explorer menu, SendTo shortcut, and Run entry if configured).
        /// All operations strictly use HKCU (HKEY_CURRENT_USER), requiring no administrative privileges.
        /// </summary>
        public static void RegisterOrUpdate(bool startWithWindowsConfigured = false)
        {
            try
            {
                string exePath = GetActualExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

                if (startWithWindowsConfigured)
                {
                    SetStartWithWindows(true, exePath);
                }

                // Fast path: check if executable location is unchanged and SendTo shortcut already exists.
                // Avoids instantiating COM ShellLink (windows.storage.dll / urlmon.dll) on every daemon boot.
                string installDir = Path.GetDirectoryName(exePath) ?? "";
                bool locationUnchanged = false;
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, false);
                    if (key != null)
                    {
                        string? recordedDir = key.GetValue("InstallLocation") as string;
                        string? recordedVer = key.GetValue("DisplayVersion") as string;
                        if (string.Equals(recordedDir, installDir, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(recordedVer?.TrimStart('v', 'V'), CurrentVersion.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
                        {
                            locationUnchanged = true;
                        }
                    }
                }
                catch { }

                if (locationUnchanged && File.Exists(SendToShortcutPath))
                {
                    return;
                }

                UpdateSendToShortcut(exePath);

                // Heal any moved shortcuts or existing registry keys (includes UpdateUninstallEntry and RemoveExplorerContextMenu)
                HealIntegrations(exePath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsIntegrationService] RegisterOrUpdate error: {ex.Message}");
            }
        }

        /// <summary>
        /// Heals existing shortcuts and registry keys if the application was moved to a new location.
        /// Strictly updates existing entries only and never creates non-existent entries:
        /// - If Start Menu shortcut exists and Desktop does not, only Start Menu is healed and Desktop is left alone.
        /// - If SendTo shortcut exists, it is healed.
        /// - If HKCU Run key exists, it is updated to point to the new location.
        /// - If HKCU Explorer context menus exist, their commands are updated to the new location.
        /// - Always ensures HKCU Uninstall entry reflects the current executable location.
        /// </summary>
        public static void HealIntegrations(string? exePath = null)
        {
            try
            {
                exePath = !string.IsNullOrWhiteSpace(exePath) && !IsDotNetHost(exePath) ? exePath : GetActualExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

                // 1. Heal existing Desktop and Start Menu shortcuts without creating missing ones
                ShortcutService.HealShortcutsIfMoved();

                // 2. Heal SendTo shortcut if it already exists
                if (File.Exists(SendToShortcutPath))
                {
                    UpdateSendToShortcut(exePath);
                }

                // 3. Always ensure Windows Settings uninstall registration reflects the current location
                UpdateUninstallEntry(exePath);

                // 4. Heal HKCU Run startup entry ONLY if it was previously enabled
                try
                {
                    using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
                    if (runKey != null)
                    {
                        var currentVal = runKey.GetValue(RunValueName) as string;
                        if (!string.IsNullOrWhiteSpace(currentVal))
                        {
                            string expected = $"\"{exePath}\" --daemon";
                            if (!string.Equals(currentVal, expected, StringComparison.OrdinalIgnoreCase))
                            {
                                runKey.SetValue(RunValueName, expected);
                            }
                        }
                    }
                }
                catch { }

                // 5. Ensure Explorer context menus are removed (kept behind Send to)
                RemoveExplorerContextMenu();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsIntegrationService] HealIntegrations error: {ex.Message}");
            }
        }

        /// <summary>
        /// Registers or refreshes the application in Windows Settings ("Installed apps" / "Add or Remove Programs") under HKCU.
        /// </summary>
        public static void UpdateUninstallEntry(string exePath)
        {
            try
            {
                if (IsDotNetHost(exePath)) exePath = GetActualExecutablePath();
                string installDir = Path.GetDirectoryName(exePath) ?? "";
                string uninstallCmd = $"\"{exePath}\" --uninstall";
                string quietUninstallCmd = $"\"{exePath}\" --uninstall --quiet";
                string displayIcon = GetActualIconLocation(exePath);
                string activeVersion = CurrentVersion;

                using var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath, true);
                if (key != null)
                {
                    var currentUninstall = key.GetValue("UninstallString") as string;
                    var currentQuiet = key.GetValue("QuietUninstallString") as string;
                    var currentLocation = key.GetValue("InstallLocation") as string;
                    var currentIcon = key.GetValue("DisplayIcon") as string;
                    var currentRegVersion = key.GetValue("DisplayVersion") as string;

                    if (!string.Equals(currentUninstall, uninstallCmd, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(currentQuiet, quietUninstallCmd, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(currentLocation, installDir, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(currentIcon, displayIcon, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(currentRegVersion?.TrimStart('v', 'V'), activeVersion.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
                    {
                        key.SetValue("DisplayName", DisplayName);
                        key.SetValue("DisplayVersion", activeVersion);
                        key.SetValue("Publisher", Publisher);
                        key.SetValue("DisplayIcon", displayIcon);
                        key.SetValue("InstallLocation", installDir);
                        key.SetValue("UninstallString", uninstallCmd);
                        key.SetValue("QuietUninstallString", quietUninstallCmd);
                        key.SetValue("URLInfoAbout", UrlInfoAbout);
                        key.SetValue("HelpLink", UrlInfoAbout);
                        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);

                        if (Version.TryParse(activeVersion.TrimStart('v', 'V'), out var parsedVer))
                        {
                            key.SetValue("MajorVersion", parsedVer.Major, RegistryValueKind.DWord);
                            key.SetValue("MinorVersion", parsedVer.Minor, RegistryValueKind.DWord);
                            key.SetValue("Version", (parsedVer.Major << 24) | (parsedVer.Minor << 16) | Math.Max(0, parsedVer.Build), RegistryValueKind.DWord);
                        }

                        if (key.GetValue("InstallDate") == null)
                        {
                            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                        }

                        try
                        {
                            var fi = new FileInfo(exePath);
                            long sizeKb = fi.Length / 1024;
                            key.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsIntegrationService] UpdateUninstallEntry error: {ex.Message}");
            }
        }

        /// <summary>
        /// Removes the File Explorer context menu ("Share with Kerkenez Connect") from HKCU if present,
        /// keeping integration strictly inside the "Send to" submenu.
        /// </summary>
        public static void RemoveExplorerContextMenu()
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(FileContextMenuKeyPath, false);
            }
            catch { }

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(DirContextMenuKeyPath, false);
            }
            catch { }
        }

        /// <summary>
        /// Creates or updates the "Kerkenez Connect.lnk" shortcut in Windows SendTo folder.
        /// Uses native IShellLinkW COM interop (zero WScript.Shell / DLR dynamic overhead).
        /// </summary>
        public static void UpdateSendToShortcut(string exePath)
        {
            try
            {
                if (IsDotNetHost(exePath)) exePath = GetActualExecutablePath();
                string sendToFolder = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
                if (!Directory.Exists(sendToFolder)) return;

                string shortcutPath = Path.Combine(sendToFolder, "Kerkenez Connect.lnk");
                if (File.Exists(shortcutPath))
                {
                    string? currentTarget = NativeMethods.GetShellShortcutTarget(shortcutPath);
                    if (string.Equals(currentTarget, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return; // Already up-to-date; skip rewriting shortcut on startup
                    }
                }

                string workingDir = Path.GetDirectoryName(exePath) ?? "";
                const string description = "Send file or folder to paired device via Kerkenez Connect";
                string iconLocation = GetActualIconLocation(exePath);

                NativeMethods.CreateShellShortcut(shortcutPath, exePath, workingDir, description, iconLocation);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsIntegrationService] UpdateSendToShortcut error: {ex.Message}");
            }
        }

        /// <summary>
        /// Checks whether Start with Windows is registered in HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
        /// </summary>
        public static bool IsStartWithWindowsEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
                var val = key?.GetValue(RunValueName) as string;
                return !string.IsNullOrWhiteSpace(val);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Configures or removes the HKCU Run startup entry with the --daemon flag so it boots silently in the background tray.
        /// </summary>
        public static void SetStartWithWindows(bool enable, string? exePath = null)
        {
            try
            {
                exePath = !string.IsNullOrWhiteSpace(exePath) && !IsDotNetHost(exePath) ? exePath : GetActualExecutablePath();
                using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
                if (runKey == null) return;

                if (enable)
                {
                    string expectedVal = $"\"{exePath}\" --daemon";
                    runKey.SetValue(RunValueName, expectedVal);
                }
                else
                {
                    runKey.DeleteValue(RunValueName, false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsIntegrationService] SetStartWithWindows error: {ex.Message}");
            }
        }

        /// <summary>
        /// Performs a clean uninstallation of Kerkenez Connect:
        /// - Terminates any running instance
        /// - Removes SendTo shortcut
        /// - Removes File Explorer context menus (HKCU)
        /// - Removes Start with Windows entry (HKCU)
        /// - Removes Windows Settings uninstaller registration (HKCU)
        /// - Deletes %APPDATA%\Kerkenez\connect (and ONLY this folder, preserving other suite apps)
        /// </summary>
        /// <summary>
        /// Stops any running rclone-kc.exe located inside the isolated engine directory and deletes it.
        /// Cleans up empty parent connect/Kerkenez folders under %LocalAppData%\Programs without touching other apps.
        /// </summary>
        internal static void RemoveRcloneEngineDirectory(string? engineDirOverride = null)
        {
            string engineDir = string.IsNullOrWhiteSpace(engineDirOverride)
                ? Rclone.RclonePaths.EngineDirectory
                : Path.GetFullPath(engineDirOverride);

            try
            {
                string fullEngineDir = Path.GetFullPath(engineDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (var proc in Process.GetProcessesByName("rclone-kc"))
                {
                    try
                    {
                        string? modPath = proc.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(modPath) &&
                            Path.GetFullPath(modPath).StartsWith(fullEngineDir, StringComparison.OrdinalIgnoreCase))
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(2000);
                        }
                    }
                    catch { }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch { }

            try
            {
                if (Directory.Exists(engineDir))
                {
                    Directory.Delete(engineDir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsIntegrationService] RemoveRcloneEngineDirectory error: {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(engineDirOverride))
            {
                try
                {
                    var connectDir = Directory.GetParent(engineDir);
                    if (connectDir != null && connectDir.Exists && !Directory.EnumerateFileSystemEntries(connectDir.FullName).Any())
                    {
                        Directory.Delete(connectDir.FullName, recursive: false);
                        var suiteDir = connectDir.Parent;
                        if (suiteDir != null && suiteDir.Exists && !Directory.EnumerateFileSystemEntries(suiteDir.FullName).Any())
                        {
                            Directory.Delete(suiteDir.FullName, recursive: false);
                        }
                    }
                }
                catch { }
            }
        }

        public static bool PerformUninstall(bool isQuiet)
        {
            if (!isQuiet)
            {
                int dialogResult = NativeMethods.MessageBoxW(
                    IntPtr.Zero,
                    "Are you sure you want to uninstall Kerkenez Connect?\r\n\r\n" +
                    "This will remove:\r\n" +
                    "• Windows Settings \"Installed apps\" registration\r\n" +
                    "• Start with Windows auto-run\r\n" +
                    "• File Explorer \"Send to\" and \"Share with Kerkenez Connect\" options\r\n" +
                    "• Pairing keys, certificates, and configuration from %APPDATA%\\Kerkenez\\connect\r\n\r\n" +
                    "Other Kerkenez suite applications will not be affected.",
                    "Uninstall Kerkenez Connect",
                    NativeMethods.MB_YESNO | NativeMethods.MB_ICONWARNING | NativeMethods.MB_DEFBUTTON2);

                if (dialogResult != NativeMethods.IDYES)
                {
                    return false;
                }
            }

            try
            {
                // 1. Terminate other running instances of KerkenezConnect so files are unlocked
                int currentPid = Process.GetCurrentProcess().Id;
                string exePath = GetActualExecutablePath();
                string procName = Path.GetFileNameWithoutExtension(exePath);
                if (IsDotNetHost(procName)) procName = "KerkenezConnect";
                foreach (var proc in Process.GetProcessesByName(procName).Where(p => p.Id != currentPid))
                {
                    try
                    {
                        proc.Kill();
                        proc.WaitForExit(2000);
                    }
                    catch { }
                }

                // 2. Remove Windows Settings Uninstall Registration
                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WindowsIntegrationService] DeleteSubKeyTree Uninstall error: {ex.Message}");
                }

                // 3. Remove Start with Windows Run value
                try
                {
                    using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
                    runKey?.DeleteValue(RunValueName, false);
                    runKey?.DeleteValue("KerkenezConnectDaemon", false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WindowsIntegrationService] DeleteValue Run error: {ex.Message}");
                }

                // 4. Remove Explorer Context Menu entries (HKCU only)
                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(FileContextMenuKeyPath, false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WindowsIntegrationService] DeleteSubKeyTree File context menu error: {ex.Message}");
                }

                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(DirContextMenuKeyPath, false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WindowsIntegrationService] DeleteSubKeyTree Dir context menu error: {ex.Message}");
                }

                // 5. Remove SendTo shortcut
                try
                {
                    string sendToPath = SendToShortcutPath;
                    if (File.Exists(sendToPath))
                    {
                        File.Delete(sendToPath);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WindowsIntegrationService] Delete SendTo shortcut error: {ex.Message}");
                }

                // 5b. Remove Desktop and Start Menu shortcuts
                ShortcutService.DeleteShortcuts();

                // 5c. Stop and remove isolated Rclone engine directory (%LocalAppData%\Programs\Kerkenez\connect\rclone)
                RemoveRcloneEngineDirectory();

                // 6. Delete %APPDATA%\Kerkenez\connect (and ONLY connect!)
                string appDataFolder = ConfigService.AppDataFolder;
                if (Directory.Exists(appDataFolder))
                {
                    try
                    {
                        Directory.Delete(appDataFolder, true);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[WindowsIntegrationService] Delete AppDataFolder error: {ex.Message}");
                    }
                }

                // 7. If the parent %APPDATA%\Kerkenez folder is now completely empty, clean up the empty directory.
                // If it contains other apps (e.g. mail, ticket, razer), DO NOT touch it!
                try
                {
                    string suiteFolder = ConfigService.SuiteFolder;
                    if (Directory.Exists(suiteFolder))
                    {
                        if (!Directory.EnumerateFileSystemEntries(suiteFolder).Any())
                        {
                            Directory.Delete(suiteFolder, false);
                        }
                    }
                }
                catch { }

                if (!isQuiet)
                {
                    NativeMethods.MessageBoxW(
                        IntPtr.Zero,
                        "Kerkenez Connect has been cleanly uninstalled from this computer.\r\n\r\n" +
                        "All registry entries, shortcuts, and application data have been removed.",
                        "Uninstall Complete",
                        NativeMethods.MB_OK | NativeMethods.MB_ICONINFORMATION);
                }

                return true;
            }
            catch (Exception ex)
            {
                if (!isQuiet)
                {
                    NativeMethods.MessageBoxW(
                        IntPtr.Zero,
                        $"An error occurred while uninstalling Kerkenez Connect:\r\n{ex.Message}",
                        "Uninstall Error",
                        NativeMethods.MB_OK | NativeMethods.MB_ICONERROR);
                }
                return false;
            }
        }
    }
}
