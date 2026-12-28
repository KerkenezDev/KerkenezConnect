using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// On-demand downloader, verifier, updater, and uninstaller for the slim KerkenezConnect-Rclone engine.
    /// Pins known-good v0.1.0 SHA-256 digests directly in C# for default installation and enforces a strict
    /// HTTPS redirect host allowlist on every request.
    /// </summary>
    public sealed class RcloneEngineInstaller
    {
        public const string PinnedVersion = "v0.1.0";
        public const string PinnedUpstreamVersion = "v1.76.1";
        public const string PinnedManifestUrl = "https://github.com/KerkenezDev/KerkenezConnect-Rclone/releases/download/v0.1.0/rclone-manifest.json";
        public const string PinnedZipUrl = "https://github.com/KerkenezDev/KerkenezConnect-Rclone/releases/download/v0.1.0/rclone-kc-win-x64.zip";
        public const string PinnedZipSha256 = "a99116c93a19a16556ac905e140a65cdd4b14fffee611640814e47af767cb936";
        public const string PinnedExeSha256 = "795d7ec8b23d7695d518596258445ed890b26577e9f21ccd28954c11739e88cd";

        private const int MaxRedirects = 5;
        private const long MaxDownloadBytes = 100L * 1024 * 1024;
        private const long MaxExeBytes = 100L * 1024 * 1024;
        private readonly string _engineDir;
        private readonly string _exePath;
        private readonly string _metaPath;
        private readonly HttpMessageHandler? _handlerOverride;

        public string EngineDirectory => _engineDir;
        public string EngineExePath => _exePath;
        public string EngineMetaPath => _metaPath;

        public RcloneEngineInstaller(string? engineDirOverride = null, HttpMessageHandler? handlerOverride = null)
        {
            _engineDir = engineDirOverride ?? RclonePaths.EngineDirectory;
            _exePath = Path.Combine(_engineDir, "rclone-kc.exe");
            _metaPath = Path.Combine(_engineDir, "rclone-installed.json");
            _handlerOverride = handlerOverride;
        }

        public bool IsInstalled() => File.Exists(_exePath);

        public RcloneInstalledMetadata? GetInstalledMetadata()
        {
            try
            {
                if (!File.Exists(_metaPath)) return null;
                string json = File.ReadAllText(_metaPath);
                return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.RcloneInstalledMetadata);
            }
            catch
            {
                return null;
            }
        }

        public static bool IsAllowedDownloadUri(Uri? uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

            string host = uri.Host;
            if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
            {
                return uri.AbsolutePath.StartsWith("/KerkenezDev/KerkenezConnect-Rclone/", StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public Task<RcloneInstalledMetadata> InstallPinnedAsync(
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var pinned = new RcloneEngineManifest
            {
                Version = PinnedVersion,
                UpstreamVersion = PinnedUpstreamVersion,
                ZipUrl = PinnedZipUrl,
                ZipSha256 = PinnedZipSha256,
                ExeSha256 = PinnedExeSha256
            };
            return InstallFromManifestAsync(pinned, progress, ct);
        }

        public async Task<RcloneEngineManifest> CheckForUpdatesAsync(CancellationToken ct = default)
        {
            using var client = CreateHttpClient();
            using var resp = await GetWithAllowlistedRedirectsAsync(client, new Uri(PinnedManifestUrl), HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var manifest = await JsonSerializer.DeserializeAsync(stream, ConnectJsonContext.Default.RcloneEngineManifest, ct)
                .ConfigureAwait(false);

            if (manifest == null ||
                string.IsNullOrWhiteSpace(manifest.Version) ||
                string.IsNullOrWhiteSpace(manifest.ZipUrl) ||
                string.IsNullOrWhiteSpace(manifest.ZipSha256) ||
                string.IsNullOrWhiteSpace(manifest.ExeSha256))
            {
                throw new InvalidDataException("Downloaded rclone-manifest.json is incomplete or invalid.");
            }

            if (!Uri.TryCreate(manifest.ZipUrl, UriKind.Absolute, out var zipUri) || !IsAllowedDownloadUri(zipUri))
            {
                throw new InvalidDataException($"Manifest zipUrl is not on an allowlisted HTTPS origin: {manifest.ZipUrl}");
            }

            return manifest;
        }

        public async Task<RcloneInstalledMetadata> InstallFromManifestAsync(
            RcloneEngineManifest manifest,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            if (!Uri.TryCreate(manifest.ZipUrl, UriKind.Absolute, out var zipUri) || !IsAllowedDownloadUri(zipUri))
            {
                throw new InvalidDataException($"Download URL rejected by HTTPS allowlist: {manifest.ZipUrl}");
            }

            string expectedZipHash = NormalizeSha256(manifest.ZipSha256);
            string expectedExeHash = NormalizeSha256(manifest.ExeSha256);
            if (expectedZipHash.Length != 64 || expectedExeHash.Length != 64)
            {
                throw new InvalidDataException("Manifest SHA-256 digests must be 64-character hex strings.");
            }

            Directory.CreateDirectory(_engineDir);
            string stagingDir = Path.Combine(_engineDir, ".staging-" + Guid.NewGuid().ToString("N"));
            string tempZip = stagingDir + ".zip";

            try
            {
                Directory.CreateDirectory(stagingDir);
                progress?.Invoke(5, "Downloading rclone-kc engine...");

                using (var client = CreateHttpClient())
                using (var resp = await GetWithAllowlistedRedirectsAsync(client, zipUri, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long? totalBytes = resp.Content.Headers.ContentLength;
                    if (totalBytes.HasValue && totalBytes.Value > MaxDownloadBytes)
                    {
                        throw new InvalidDataException($"Download size ({totalBytes.Value} bytes) exceeds safety limit ({MaxDownloadBytes} bytes).");
                    }

                    await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var dst = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buffer = new byte[81920];
                        long readTotal = 0;
                        int lastPct = 5;
                        while (true)
                        {
                            int n = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
                            if (n <= 0) break;
                            readTotal += n;
                            if (readTotal > MaxDownloadBytes)
                            {
                                throw new InvalidDataException($"Downloaded archive exceeded safety limit ({MaxDownloadBytes} bytes).");
                            }
                            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                            if (totalBytes.HasValue && totalBytes.Value > 0)
                            {
                                int pct = Math.Clamp(5 + (int)(readTotal * 70 / totalBytes.Value), 5, 75);
                                if (pct != lastPct)
                                {
                                    lastPct = pct;
                                    progress?.Invoke(pct, "Downloading rclone-kc engine...");
                                }
                            }
                        }
                    }
                }

                progress?.Invoke(78, "Verifying archive SHA-256...");
                string actualZipHash = ComputeFileSha256(tempZip);
                if (!string.Equals(actualZipHash, expectedZipHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Archive SHA-256 mismatch. Expected {expectedZipHash}, got {actualZipHash}.");
                }

                progress?.Invoke(85, "Extracting rclone-kc.exe...");
                string stagedExe = Path.Combine(stagingDir, "rclone-kc.exe");
                using (var archive = ZipFile.OpenRead(tempZip))
                {
                    bool foundExe = false;
                    foreach (var entry in archive.Entries)
                    {
                        string fileName = Path.GetFileName(entry.FullName);
                        if (string.Equals(fileName, "rclone-kc.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            if (entry.Length > MaxExeBytes)
                            {
                                throw new InvalidDataException($"Extracted executable size ({entry.Length} bytes) exceeds safety limit ({MaxExeBytes} bytes).");
                            }
                            entry.ExtractToFile(stagedExe, overwrite: true);
                            foundExe = true;
                        }
                        else if (string.Equals(fileName, "LICENSE", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(fileName, "NOTICE", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.ExtractToFile(Path.Combine(stagingDir, fileName), overwrite: true);
                        }
                    }

                    if (!foundExe)
                    {
                        throw new InvalidDataException("Downloaded archive did not contain rclone-kc.exe.");
                    }
                }

                progress?.Invoke(92, "Verifying executable SHA-256...");
                string actualExeHash = ComputeFileSha256(stagedExe);
                if (!string.Equals(actualExeHash, expectedExeHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Executable SHA-256 mismatch. Expected {expectedExeHash}, got {actualExeHash}.");
                }

                long exeSize = new FileInfo(stagedExe).Length;
                progress?.Invoke(96, "Finalizing installation...");

                File.Move(stagedExe, _exePath, overwrite: true);

                foreach (string docName in new[] { "LICENSE", "NOTICE" })
                {
                    string stagedDoc = Path.Combine(stagingDir, docName);
                    if (File.Exists(stagedDoc))
                    {
                        File.Move(stagedDoc, Path.Combine(_engineDir, docName), overwrite: true);
                    }
                }

                var meta = new RcloneInstalledMetadata
                {
                    Version = manifest.Version,
                    UpstreamVersion = manifest.UpstreamVersion,
                    ZipSha256 = actualZipHash,
                    ExeSha256 = actualExeHash,
                    ExeSizeBytes = exeSize,
                    InstalledAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

                string metaJson = JsonSerializer.Serialize(meta, ConnectJsonContext.Default.RcloneInstalledMetadata);
                string tmpMeta = _metaPath + ".tmp";
                File.WriteAllText(tmpMeta, metaJson);
                File.Move(tmpMeta, _metaPath, overwrite: true);

                progress?.Invoke(100, "Installed");
                return meta;
            }
            finally
            {
                TryDeleteFile(tempZip);
                TryDeleteDirectory(stagingDir);
            }
        }

        public Task UninstallAsync(Action? stopRunningEngineCallback = null, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                stopRunningEngineCallback?.Invoke();
                if (Directory.Exists(_engineDir))
                {
                    Directory.Delete(_engineDir, recursive: true);
                }
            }, ct);
        }

        public static string ComputeFileSha256(string path)
        {
            using var stream = File.OpenRead(path);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexStringLower(hash);
        }

        private static string NormalizeSha256(string? hash)
        {
            return (hash ?? string.Empty).Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).Trim().ToLowerInvariant();
        }

        private HttpClient CreateHttpClient()
        {
            HttpMessageHandler handler = _handlerOverride ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            var client = new HttpClient(handler, disposeHandler: _handlerOverride == null)
            {
                Timeout = TimeSpan.FromMinutes(3)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("KerkenezConnect-RcloneInstaller/1.0");
            return client;
        }

        private static async Task<HttpResponseMessage> GetWithAllowlistedRedirectsAsync(
            HttpClient client,
            Uri initialUri,
            HttpCompletionOption completionOption,
            CancellationToken ct)
        {
            Uri current = initialUri;
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!IsAllowedDownloadUri(current))
                {
                    throw new InvalidDataException($"URL rejected by HTTPS allowlist: {current}");
                }

                var req = new HttpRequestMessage(HttpMethod.Get, current);
                var resp = await client.SendAsync(req, completionOption, ct).ConfigureAwait(false);

                if (resp.StatusCode is HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect)
                {
                    Uri? location = resp.Headers.Location;
                    resp.Dispose();
                    if (location == null)
                    {
                        throw new InvalidDataException("Redirect response missing Location header.");
                    }

                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (!IsAllowedDownloadUri(current))
                    {
                        throw new InvalidDataException($"Redirect target rejected by HTTPS allowlist: {current}");
                    }
                    continue;
                }

                return resp;
            }

            throw new InvalidDataException($"Too many redirects while downloading {initialUri}.");
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
