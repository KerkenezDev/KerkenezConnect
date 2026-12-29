using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display.Transport;
using Microsoft.Win32;

namespace KerkenezConnect.Services.Display.Driver
{
    /// <summary>
    /// One-time elevated installer/uninstaller for VirtualDrivers/Virtual-Display-Driver (MttVDD 26.12.3+),
    /// Google ADB platform-tools (optional), and the hardened KerkenezDisplayBroker service.
    /// Zero PowerShell, zero nefconw.exe, zero files in C:\VirtualDisplayDriver\.
    /// </summary>
    public static class VddInstallerService
    {
        public const string PinnedDriverVersion = "26.12.3";
        public const string X64DownloadUrl = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/26.12.3/VirtualDisplayDriver-x64.Driver.Only.zip";
        public const string X64Sha256 = "9238068c6288e05445381e7bfb111d71e1a554d44f5f9293d5156d181c83c066";
        public const string Arm64DownloadUrl = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/26.12.3/VirtualDisplayDriver-ARM64.Driver.Only.zip";
        public const string Arm64Sha256 = "7cab01391c58219fd37d04d01114a1f9b55241c321b3b0b074ffbaa3868c2274";
        public const string PlatformToolsUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";

        public const string BrokerServiceName = "KerkenezDisplayBroker";
        public const string BrokerPipeName = "KerkenezDisplayBroker";
        public static readonly Version MinimumBrokerVersion = new(1, 3, 2);
        public const string VddHardwareId = @"Root\MttVDD";
        public const string VddRegKeyPath = @"SOFTWARE\MikeTheTech\VirtualDisplayDriver";
        public const string VddRegValueName = "VDDPATH";

        public static string DefaultBrokerInstallDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Kerkenez",
            "DisplayBroker");

        public static string GetMetadataPath(string installDir) => Path.Combine(installDir, "install_meta.json");

        public static Version? GetInstalledBrokerVersion(string? brokerDirOverride = null)
        {
            try
            {
                string exePath = Path.Combine(brokerDirOverride ?? DefaultBrokerInstallDir, "KerkenezConnect.exe");
                if (!File.Exists(exePath)) return null;

                var info = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(info.FileVersion) && Version.TryParse(info.FileVersion.Trim(), out var fileVer))
                {
                    return fileVer;
                }

                if (!string.IsNullOrWhiteSpace(info.ProductVersion))
                {
                    string pv = info.ProductVersion.Trim();
                    int plusIdx = pv.IndexOf('+');
                    if (plusIdx >= 0) pv = pv.Substring(0, plusIdx);
                    pv = pv.TrimStart('v', 'V');
                    if (Version.TryParse(pv, out var prodVer))
                    {
                        return prodVer;
                    }
                }
            }
            catch { }

            return null;
        }

        public static bool IsBrokerVersionOutdated(Version? installedVersion, Version? minimumRequired = null)
        {
            var req = minimumRequired ?? MinimumBrokerVersion;
            if (installedVersion == null) return true;

            var normInstalled = new Version(installedVersion.Major, installedVersion.Minor, Math.Max(0, installedVersion.Build));
            var normReq = new Version(req.Major, req.Minor, Math.Max(0, req.Build));
            return normInstalled < normReq;
        }

        public static DisplayDriverStatusDto ProbeStatus(string? installDirOverride = null, string? brokerDirOverride = null)
        {
            string installDir = installDirOverride ?? DisplayDaemonManager.GetDefaultVddInstallPath();
            var status = new DisplayDriverStatusDto
            {
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                InstallPath = installDir,
                IsAdbAvailable = AdbClientProtocol.IsAdbAvailable()
            };

            try
            {
                var (pnpInstalled, pnpEnabled, problemCode) = QueryMttVddPnpStatus();
                bool brokerInstalled = IsBrokerServiceInstalled();
                var meta = LoadMetadata(installDir);

                status.IsInstalled = pnpInstalled && brokerInstalled;
                status.IsBrokerInstalled = brokerInstalled;
                if (brokerInstalled)
                {
                    var brokerVer = GetInstalledBrokerVersion(brokerDirOverride);
                    status.BrokerVersion = brokerVer != null
                        ? $"{brokerVer.Major}.{brokerVer.Minor}.{Math.Max(0, brokerVer.Build)}"
                        : string.Empty;
                    status.IsBrokerOutdated = IsBrokerVersionOutdated(brokerVer);
                }
                status.IsAdapterEnabled = pnpEnabled;
                status.DriverVersion = meta?.DriverVersion ?? (pnpInstalled ? PinnedDriverVersion : string.Empty);
                status.HasExternalVddConflict = meta?.HasExternalVdd ?? false;

                if (!status.HasExternalVddConflict && pnpInstalled && meta == null)
                {
                    status.HasExternalVddConflict = true;
                }

                if (pnpInstalled && problemCode != 0 && pnpEnabled)
                {
                    status.LastError = $"MttVDD PnP problem code: {problemCode}";
                }
            }
            catch (Exception ex)
            {
                status.LastError = ex.Message;
            }

            return status;
        }

        public static (bool Installed, bool Enabled, int ProblemCode) QueryMttVddPnpStatus()
        {
            try
            {
                string? instanceId = FindMttVddInstanceId();
                if (instanceId == null) return (false, false, 0);

                uint cr = VddNativeInterop.CM_Locate_DevNodeW(out uint devInst, instanceId, VddNativeInterop.CM_LOCATE_DEVNODE_PHANTOM);
                if (cr != VddNativeInterop.CR_SUCCESS) return (false, false, 0);

                cr = VddNativeInterop.CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0);
                if (cr != VddNativeInterop.CR_SUCCESS) return (true, false, 0);

                bool enabled = (status & VddNativeInterop.DN_STARTED) != 0;
                return (true, enabled, (int)problem);
            }
            catch
            {
                return (false, false, 0);
            }
        }

        public static string? FindMttVddInstanceId()
        {
            Guid cls = VddNativeInterop.GUID_DEVCLASS_DISPLAY;
            IntPtr set = VddNativeInterop.SetupDiGetClassDevsW(ref cls, null, IntPtr.Zero, 0);
            if (set == new IntPtr(-1) || set == IntPtr.Zero) return null;

            try
            {
                var idBuf = new char[512];
                var hwBuf = new byte[2048];
                for (uint i = 0; ; i++)
                {
                    var data = new VddNativeInterop.SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<VddNativeInterop.SP_DEVINFO_DATA>() };
                    if (!VddNativeInterop.SetupDiEnumDeviceInfo(set, i, ref data)) break;

                    bool hwMatches = false;
                    if (VddNativeInterop.SetupDiGetDeviceRegistryPropertyW(
                        set, ref data, VddNativeInterop.SPDRP_HARDWAREID,
                        out _, hwBuf, (uint)hwBuf.Length, out uint reqSize) && reqSize > 0)
                    {
                        string hwMultiSz = Encoding.Unicode.GetString(hwBuf, 0, (int)Math.Min(reqSize, (uint)hwBuf.Length));
                        if (hwMultiSz.Contains("MttVDD", StringComparison.OrdinalIgnoreCase))
                        {
                            hwMatches = true;
                        }
                    }

                    if (VddNativeInterop.SetupDiGetDeviceInstanceIdW(set, ref data, idBuf, (uint)idBuf.Length, out _))
                    {
                        int nul = Array.IndexOf(idBuf, '\0');
                        string id = new string(idBuf, 0, nul >= 0 ? nul : idBuf.Length);
                        if (hwMatches || id.StartsWith(@"ROOT\MTTVDD", StringComparison.OrdinalIgnoreCase))
                        {
                            return id;
                        }
                    }
                }
            }
            finally
            {
                VddNativeInterop.SetupDiDestroyDeviceInfoList(set);
            }
            return null;
        }

        public static bool SetMttVddEnabled(bool enable, out string? error)
        {
            error = null;
            string? instanceId = FindMttVddInstanceId();
            if (instanceId == null)
            {
                error = "Root\\MttVDD device node not found.";
                return false;
            }

            uint cr = VddNativeInterop.CM_Locate_DevNodeW(out uint devInst, instanceId, VddNativeInterop.CM_LOCATE_DEVNODE_PHANTOM);
            if (cr != VddNativeInterop.CR_SUCCESS)
            {
                error = $"CM_Locate_DevNodeW failed: 0x{cr:X}";
                return false;
            }

            if (enable)
            {
                cr = VddNativeInterop.CM_Enable_DevNode(devInst, 0);
            }
            else
            {
                cr = VddNativeInterop.CM_Disable_DevNode(devInst, VddNativeInterop.CM_DISABLE_POLITE | VddNativeInterop.CM_DISABLE_UI_NOT_OK);
                if (cr != VddNativeInterop.CR_SUCCESS)
                {
                    cr = VddNativeInterop.CM_Disable_DevNode(devInst, VddNativeInterop.CM_DISABLE_ABSOLUTE | VddNativeInterop.CM_DISABLE_UI_NOT_OK);
                }
                if (cr != VddNativeInterop.CR_SUCCESS)
                {
                    cr = VddNativeInterop.CM_Disable_DevNode(devInst, VddNativeInterop.CM_DISABLE_HARDWARE | VddNativeInterop.CM_DISABLE_UI_NOT_OK);
                }
            }

            if (cr != VddNativeInterop.CR_SUCCESS)
            {
                error = $"{(enable ? "CM_Enable_DevNode" : "CM_Disable_DevNode")} failed: 0x{cr:X}";
                return false;
            }

            return true;
        }

        public static bool IsMttVddOwnedByKerkenez(string installDir)
        {
            var meta = LoadMetadata(installDir);
            return !(meta?.HasExternalVdd ?? false);
        }

        public static bool IsBrokerServiceInstalled()
        {
            IntPtr scm = VddNativeInterop.OpenSCManagerW(null, null, VddNativeInterop.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = VddNativeInterop.OpenServiceW(scm, BrokerServiceName, VddNativeInterop.SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return false;
                VddNativeInterop.CloseServiceHandle(svc);
                return true;
            }
            finally
            {
                VddNativeInterop.CloseServiceHandle(scm);
            }
        }

        public static async Task<int> RunElevatedInstallAsync(string installDir, string userSid, string? progressFile, CancellationToken ct = default)
        {
            void Report(string msg)
            {
                if (string.IsNullOrWhiteSpace(progressFile)) return;
                try { File.WriteAllText(progressFile, msg, Encoding.UTF8); } catch { }
            }

            string tempDir = Path.Combine(Path.GetTempPath(), $"kc_vdd_install_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                Report("Preparing install directory...");
                Directory.CreateDirectory(installDir);
                string toolsDir = Path.Combine(installDir, "tools");
                Directory.CreateDirectory(toolsDir);

                bool isArm64 = RuntimeInformation.OSArchitecture == Architecture.Arm64;
                string url = isArm64 ? Arm64DownloadUrl : X64DownloadUrl;
                string expectedHash = isArm64 ? Arm64Sha256 : X64Sha256;

                Report($"Downloading Virtual Display Driver ({PinnedDriverVersion}, {RuntimeInformation.OSArchitecture})...");
                string zipPath = Path.Combine(tempDir, "mttvdd.zip");
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("KerkenezConnect/1.0");
                    byte[] data = await http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(zipPath, data, ct).ConfigureAwait(false);
                }

                Report("Verifying SHA-256 checksum...");
                string actualHash = ComputeSha256Hex(zipPath);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256 mismatch! Expected {expectedHash}, got {actualHash}.");
                }

                Report("Extracting driver files...");
                string extractDir = Path.Combine(tempDir, "driver");
                ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

                foreach (string file in Directory.GetFiles(extractDir, "*", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileName(file);
                    // Preserve any existing backup xml; write fresh sanitized xml below
                    if (string.Equals(name, "vdd_settings.xml", StringComparison.OrdinalIgnoreCase)) continue;
                    File.Copy(file, Path.Combine(installDir, name), overwrite: true);
                }

                // Grant LOCAL SERVICE (S-1-5-19) and SYSTEM (S-1-5-18) Read+Execute so WUDFHost.exe can read VDDPATH
                Report("Configuring driver directory permissions...");
                ApplyWudfReadPermissions(installDir, userSid);

                // Detect external VDD coexistence before writing VDDPATH
                var meta = LoadMetadata(installDir) ?? new DisplayInstallMetadata();
                meta.DriverVersion = PinnedDriverVersion;
                meta.Architecture = RuntimeInformation.OSArchitecture.ToString();
                meta.InstallPath = installDir;
                meta.InstallingUserSid = userSid;
                meta.InstalledAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                string? existingVddPath = ReadVddPathRegistry();
                bool existingPnp = FindMttVddInstanceId() != null;
                if (existingPnp && !string.IsNullOrWhiteSpace(existingVddPath) &&
                    !string.Equals(Path.GetFullPath(existingVddPath), Path.GetFullPath(installDir), StringComparison.OrdinalIgnoreCase) &&
                    !meta.HasExternalVdd)
                {
                    meta.HasExternalVdd = true;
                    meta.OriginalVddPath = existingVddPath;
                    string origXml = Path.Combine(existingVddPath, "vdd_settings.xml");
                    if (File.Exists(origXml))
                    {
                        string backup = Path.Combine(installDir, "external_vdd_settings.backup.xml");
                        File.Copy(origXml, backup, overwrite: true);
                        meta.OriginalSettingsXmlBackupPath = backup;
                    }
                }

                // Write baseline sanitized vdd_settings.xml with logging disabled
                string xmlPath = Path.Combine(installDir, "vdd_settings.xml");
                if (!File.Exists(xmlPath))
                {
                    File.WriteAllText(xmlPath, VddSettingsXmlBuilder.Build(1920, 1080, 60, null), new UTF8Encoding(false));
                }

                // Point VDDPATH registry key to %LocalAppData%\Programs\Kerkenez\connect\VirtualDisplayDriver (never C:\VirtualDisplayDriver!)
                WriteVddPathRegistry(installDir);

                // Stage SignPath certificate from MttVDD.cat into LocalMachine\TrustedPublisher
                string catPath = Path.Combine(installDir, "MttVDD.cat");
                if (File.Exists(catPath))
                {
                    Report("Trusting SignPath driver certificate...");
                    ImportCatalogCertificatesToTrustedPublisher(catPath);
                }

                // Stage driver via pnputil
                Report("Installing Virtual Display Driver...");
                string infPath = Path.Combine(installDir, "MttVDD.inf");
                string pnpOut = RunCommand("pnputil.exe", $"/add-driver \"{infPath}\" /install");
                meta.OemInfName = ParseOemInfName(pnpOut) ?? meta.OemInfName;

                // Create Root\MttVDD devnode if not already present
                if (FindMttVddInstanceId() == null)
                {
                    CreateAndBindRootMttVddDevice(infPath);
                }

                // Immediately disable Root\MttVDD so no phantom screen appears after installation!
                SetMttVddEnabled(false, out _);

                // Stage ADB platform tools (reuse local PATH copy if available, else download from Google)
                Report("Configuring ADB Platform Tools...");
                await StageAdbToolsAsync(toolsDir, tempDir, ct).ConfigureAwait(false);
                ApplyWudfReadPermissions(toolsDir, userSid);

                // Install hardened zero-LPE KerkenezDisplayBroker service into %ProgramFiles%\Kerkenez\DisplayBroker\
                Report("Installing Display Broker service...");
                InstallBrokerService(installDir, userSid);

                SaveMetadata(installDir, meta);

                // Verify
                Report("Verifying installation...");
                var verified = ProbeStatus(installDir);
                if (!verified.IsInstalled)
                {
                    throw new InvalidOperationException(verified.LastError ?? "Installation verification failed.");
                }

                Report("DONE");
                return 0;
            }
            catch (Exception ex)
            {
                Report("ERROR:" + ex.Message);
                return 1;
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        public static int RunElevatedBrokerUpdate(string installDir, string userSid, string? progressFile)
        {
            void Report(string msg)
            {
                if (string.IsNullOrWhiteSpace(progressFile)) return;
                try { File.WriteAllText(progressFile, msg, Encoding.UTF8); } catch { }
            }

            try
            {
                Report("Updating Display Broker service...");
                InstallBrokerService(installDir, userSid);

                if (IsMttVddOwnedByKerkenez(installDir))
                {
                    SetMttVddEnabled(false, out _);
                }

                var verified = ProbeStatus(installDir);
                if (!verified.IsBrokerInstalled || verified.IsBrokerOutdated)
                {
                    throw new InvalidOperationException(
                        verified.LastError ?? $"Display Broker verification failed (Installed={verified.IsBrokerInstalled}, Version={verified.BrokerVersion}, Outdated={verified.IsBrokerOutdated}).");
                }

                Report("DONE");
                return 0;
            }
            catch (Exception ex)
            {
                Report("ERROR:" + ex.Message);
                return 1;
            }
        }

        public static int RunElevatedUninstall(string installDir, string? progressFile)
        {
            void Report(string msg)
            {
                if (string.IsNullOrWhiteSpace(progressFile)) return;
                try { File.WriteAllText(progressFile, msg, Encoding.UTF8); } catch { }
            }

            try
            {
                var meta = LoadMetadata(installDir);

                Report("Stopping and removing Display Broker service...");
                UninstallBrokerService();

                if (meta != null && meta.HasExternalVdd)
                {
                    Report("Restoring external Virtual Display Driver configuration...");
                    if (!string.IsNullOrWhiteSpace(meta.OriginalVddPath))
                    {
                        WriteVddPathRegistry(meta.OriginalVddPath);
                        if (!string.IsNullOrWhiteSpace(meta.OriginalSettingsXmlBackupPath) && File.Exists(meta.OriginalSettingsXmlBackupPath))
                        {
                            File.Copy(meta.OriginalSettingsXmlBackupPath, Path.Combine(meta.OriginalVddPath, "vdd_settings.xml"), overwrite: true);
                        }
                    }
                }
                else
                {
                    Report("Removing Virtual Display Driver device node...");
                    SetMttVddEnabled(false, out _);
                    string? instId = FindMttVddInstanceId();
                    if (instId != null)
                    {
                        RunCommand("pnputil.exe", $"/remove-device \"{instId}\"");
                    }

                    if (!string.IsNullOrWhiteSpace(meta?.OemInfName))
                    {
                        RunCommand("pnputil.exe", $"/delete-driver {meta.OemInfName} /uninstall /force");
                    }
                    else
                    {
                        DeleteMttVddDriverStorePackages();
                    }

                    try
                    {
                        using var key = Registry.LocalMachine.OpenSubKey(VddRegKeyPath, writable: true);
                        key?.DeleteValue(VddRegValueName, throwOnMissingValue: false);
                    }
                    catch { }
                }

                Report("Removing local driver files...");
                if (Directory.Exists(installDir))
                {
                    try { Directory.Delete(installDir, recursive: true); } catch { }
                }

                Report("DONE");
                return 0;
            }
            catch (Exception ex)
            {
                Report("ERROR:" + ex.Message);
                return 1;
            }
        }

        private static async Task StageAdbToolsAsync(string toolsDir, string tempDir, CancellationToken ct)
        {
            string targetAdb = Path.Combine(toolsDir, "adb.exe");
            if (File.Exists(targetAdb)) return;

            string[] requiredFiles = { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll" };

            // Reuse existing PATH adb.exe if sibling DLLs are present
            string? existingAdb = AdbClientProtocol.LocateAdbExecutable();
            if (existingAdb != null)
            {
                string? srcDir = Path.GetDirectoryName(existingAdb);
                if (srcDir != null && requiredFiles.All(f => File.Exists(Path.Combine(srcDir, f))))
                {
                    foreach (string f in requiredFiles)
                    {
                        File.Copy(Path.Combine(srcDir, f), Path.Combine(toolsDir, f), overwrite: true);
                    }
                    return;
                }
            }

            try
            {
                string zipPath = Path.Combine(tempDir, "platform-tools.zip");
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
                {
                    byte[] data = await http.GetByteArrayAsync(PlatformToolsUrl, ct).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(zipPath, data, ct).ConfigureAwait(false);
                }

                using var archive = ZipFile.OpenRead(zipPath);
                foreach (string f in requiredFiles)
                {
                    var entry = archive.Entries.FirstOrDefault(e => string.Equals(e.Name, f, StringComparison.OrdinalIgnoreCase));
                    entry?.ExtractToFile(Path.Combine(toolsDir, f), overwrite: true);
                }
            }
            catch
            {
                // Non-fatal: LAN transport still works without ADB
            }
        }

        private static void ImportCatalogCertificatesToTrustedPublisher(string catPath)
        {
            try
            {
                var certs = new X509Certificate2Collection();
#pragma warning disable SYSLIB0057 // .NET 10 X509CertificateLoader does not cover PKCS#7 catalog (.cat) extraction
                certs.Import(catPath);
#pragma warning restore SYSLIB0057
                if (certs.Count == 0) return;

                using var store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadWrite);
                foreach (var cert in certs)
                {
                    // Skip root/CA certs; add publisher leaf certificate
                    bool isCa = cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority);
                    if (!isCa)
                    {
                        store.Add(cert);
                    }
                }
            }
            catch { }
        }

        private static void CreateAndBindRootMttVddDevice(string infPath)
        {
            Guid cls = VddNativeInterop.GUID_DEVCLASS_DISPLAY;
            IntPtr set = VddNativeInterop.SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
            if (set == new IntPtr(-1) || set == IntPtr.Zero)
            {
                throw new InvalidOperationException($"SetupDiCreateDeviceInfoList failed: {Marshal.GetLastWin32Error()}");
            }

            try
            {
                var data = new VddNativeInterop.SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<VddNativeInterop.SP_DEVINFO_DATA>() };
                if (!VddNativeInterop.SetupDiCreateDeviceInfoW(set, "Display", ref cls, null, IntPtr.Zero, VddNativeInterop.DICD_GENERATE_ID, ref data))
                {
                    throw new InvalidOperationException($"SetupDiCreateDeviceInfoW failed: {Marshal.GetLastWin32Error()}");
                }

                // MULTI_SZ hardware ID: "Root\MttVDD\0\0"
                byte[] hwId = Encoding.Unicode.GetBytes(VddHardwareId + "\0\0");
                if (!VddNativeInterop.SetupDiSetDeviceRegistryPropertyW(set, ref data, VddNativeInterop.SPDRP_HARDWAREID, hwId, (uint)hwId.Length))
                {
                    throw new InvalidOperationException($"SetupDiSetDeviceRegistryPropertyW failed: {Marshal.GetLastWin32Error()}");
                }

                if (!VddNativeInterop.SetupDiCallClassInstaller(VddNativeInterop.DIF_REGISTERDEVICE, set, ref data))
                {
                    throw new InvalidOperationException($"SetupDiCallClassInstaller(DIF_REGISTERDEVICE) failed: {Marshal.GetLastWin32Error()}");
                }
            }
            finally
            {
                VddNativeInterop.SetupDiDestroyDeviceInfoList(set);
            }

            if (!VddNativeInterop.UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, VddHardwareId, infPath, VddNativeInterop.INSTALLFLAG_FORCE, out _))
            {
                throw new InvalidOperationException($"UpdateDriverForPlugAndPlayDevicesW failed: {Marshal.GetLastWin32Error()}");
            }
        }

        private static void InstallBrokerService(string vddDir, string userSid)
        {
            string brokerDir = DefaultBrokerInstallDir;
            StopAndDeleteBrokerServiceOnly();

            Directory.CreateDirectory(brokerDir);
            string currentExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");
            string currentDir = Path.GetDirectoryName(currentExe)!;
            string destExe = Path.Combine(brokerDir, "KerkenezConnect.exe");

            // Copy executable with brief retry so SCM handle release never causes a transient sharing violation
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Copy(currentExe, destExe, overwrite: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4)
                {
                    Thread.Sleep(200);
                }
            }

            // Copy runtime siblings (for non-single-file dev builds), or remove stale ones when upgrading to single-file exe
            foreach (string ext in new[] { "KerkenezConnect.dll", "KerkenezConnect.deps.json", "KerkenezConnect.runtimeconfig.json" })
            {
                string src = Path.Combine(currentDir, ext);
                string dest = Path.Combine(brokerDir, ext);
                if (File.Exists(src))
                {
                    File.Copy(src, dest, overwrite: true);
                }
                else if (File.Exists(dest))
                {
                    try { File.Delete(dest); } catch { }
                }
            }

            // Lock down %ProgramFiles%\Kerkenez\DisplayBroker\ (SYSTEM + Admins full; Users read/exec)
            ApplyBrokerDirectoryAcl(brokerDir);

            string binPath = $"\"{destExe}\" --display-broker --vdd-dir \"{vddDir}\" --user-sid \"{userSid}\"";

            IntPtr scm = VddNativeInterop.OpenSCManagerW(null, null, VddNativeInterop.SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero)
            {
                throw new InvalidOperationException($"OpenSCManagerW failed: {Marshal.GetLastWin32Error()}");
            }

            try
            {
                IntPtr svc = VddNativeInterop.CreateServiceW(
                    scm,
                    BrokerServiceName,
                    "Kerkenez Connect Display Broker",
                    VddNativeInterop.SERVICE_ALL_ACCESS,
                    VddNativeInterop.SERVICE_WIN32_OWN_PROCESS,
                    VddNativeInterop.SERVICE_DEMAND_START,
                    VddNativeInterop.SERVICE_ERROR_NORMAL,
                    binPath,
                    null,
                    IntPtr.Zero,
                    null,
                    null, // LocalSystem
                    null);

                if (svc == IntPtr.Zero)
                {
                    throw new InvalidOperationException($"CreateServiceW failed: {Marshal.GetLastWin32Error()}");
                }

                try
                {
                    // Restrict DACL: SYSTEM + Admins full control, installing user SID gets SERVICE_START (RP) + SERVICE_QUERY_STATUS (LC)
                    string sddl = $"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;RPLC;;;{userSid})";
                    if (VddNativeInterop.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, VddNativeInterop.SDDL_REVISION_1, out IntPtr sd, out _))
                    {
                        try
                        {
                            VddNativeInterop.SetServiceObjectSecurity(svc, VddNativeInterop.DACL_SECURITY_INFORMATION, sd);
                        }
                        finally
                        {
                            VddNativeInterop.LocalFree(sd);
                        }
                    }
                }
                finally
                {
                    VddNativeInterop.CloseServiceHandle(svc);
                }
            }
            finally
            {
                VddNativeInterop.CloseServiceHandle(scm);
            }
        }

        private static void UninstallBrokerService()
        {
            StopAndDeleteBrokerServiceOnly();
            try
            {
                if (Directory.Exists(DefaultBrokerInstallDir))
                {
                    Directory.Delete(DefaultBrokerInstallDir, recursive: true);
                }
            }
            catch { }
        }

        private static void StopAndDeleteBrokerServiceOnly()
        {
            IntPtr scm = VddNativeInterop.OpenSCManagerW(null, null, VddNativeInterop.SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return;
            try
            {
                IntPtr svc = VddNativeInterop.OpenServiceW(scm, BrokerServiceName, VddNativeInterop.SERVICE_ALL_ACCESS);
                if (svc == IntPtr.Zero) return;
                try
                {
                    var st = new VddNativeInterop.SERVICE_STATUS();
                    VddNativeInterop.ControlService(svc, VddNativeInterop.SERVICE_CONTROL_STOP, ref st);
                    for (int i = 0; i < 20; i++)
                    {
                        if (VddNativeInterop.QueryServiceStatus(svc, out st) && st.dwCurrentState == VddNativeInterop.SERVICE_STOPPED)
                            break;
                        Thread.Sleep(150);
                    }
                    VddNativeInterop.DeleteService(svc);
                }
                finally
                {
                    VddNativeInterop.CloseServiceHandle(svc);
                }
            }
            finally
            {
                VddNativeInterop.CloseServiceHandle(scm);
            }
        }

        private static void ApplyWudfReadPermissions(string dir, string userSid)
        {
            var di = new DirectoryInfo(dir);
            var sec = di.GetAccessControl();
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-19"), FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-18"), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            if (!string.IsNullOrWhiteSpace(userSid))
            {
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(userSid), FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }
            di.SetAccessControl(sec);
        }

        private static void ApplyBrokerDirectoryAcl(string dir)
        {
            var di = new DirectoryInfo(dir);
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-18"), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(sec);
        }

        private static string? ReadVddPathRegistry()
        {
            using var key = Registry.LocalMachine.OpenSubKey(VddRegKeyPath, writable: false);
            return key?.GetValue(VddRegValueName) as string;
        }

        private static void WriteVddPathRegistry(string path)
        {
            using var key = Registry.LocalMachine.CreateSubKey(VddRegKeyPath, writable: true);
            key?.SetValue(VddRegValueName, path, RegistryValueKind.String);
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using var fs = File.OpenRead(filePath);
            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string RunCommand(string fileName, string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return string.Empty;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(30_000);
            return stdout + "\n" + stderr;
        }

        private static string? ParseOemInfName(string pnputilOutput)
        {
            foreach (string line in pnputilOutput.Split('\n'))
            {
                int idx = line.IndexOf("oem", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    int end = line.IndexOf(".inf", idx, StringComparison.OrdinalIgnoreCase);
                    if (end > idx)
                    {
                        return line.Substring(idx, end - idx + 4).Trim();
                    }
                }
            }
            return null;
        }

        private static void DeleteMttVddDriverStorePackages()
        {
            string output = RunCommand("pnputil.exe", "/enum-drivers");
            string? currentOem = null;
            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Contains("oem", StringComparison.OrdinalIgnoreCase) && line.Contains(".inf", StringComparison.OrdinalIgnoreCase))
                {
                    currentOem = ParseOemInfName(line);
                }
                else if (currentOem != null && line.Contains("mttvdd.inf", StringComparison.OrdinalIgnoreCase))
                {
                    RunCommand("pnputil.exe", $"/delete-driver {currentOem} /uninstall /force");
                    currentOem = null;
                }
            }
        }

        public static DisplayInstallMetadata? LoadMetadata(string installDir)
        {
            try
            {
                string path = GetMetadataPath(installDir);
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.DisplayInstallMetadata);
            }
            catch { return null; }
        }

        public static void SaveMetadata(string installDir, DisplayInstallMetadata meta)
        {
            Directory.CreateDirectory(installDir);
            string json = JsonSerializer.Serialize(meta, ConnectJsonContext.Default.DisplayInstallMetadata);
            string path = GetMetadataPath(installDir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
    }
}
