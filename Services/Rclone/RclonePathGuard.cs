using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Path safety validator for Rclone shared folders.
    /// Blocks drive roots, UNC paths, OS/system directories, Kerkenez credential directories,
    /// any ancestor of those protected folders, and symlinks/junctions whose resolved target enters a blocked location.
    /// </summary>
    public static class RclonePathGuard
    {
        public static bool ValidateSharePath(
            string? rawPath,
            out string normalizedPath,
            out string? errorMessage,
            bool requireExists = true)
        {
            normalizedPath = string.Empty;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                errorMessage = "Folder path cannot be empty.";
                return false;
            }

            string trimmed = rawPath.Trim();
            if (trimmed.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                trimmed.StartsWith(@"\\?\Volume", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Device and volume GUID paths are not supported for LAN sharing.";
                return false;
            }

            if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(@"\\", StringComparison.Ordinal) && !trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                errorMessage = "Network (UNC) paths are not supported for LAN sharing.";
                return false;
            }

            if (!Path.IsPathFullyQualified(trimmed))
            {
                errorMessage = "Share path must be an absolute local folder path.";
                return false;
            }

            string full;
            try
            {
                full = StripExtendedPrefix(Path.GetFullPath(trimmed));
            }
            catch (Exception ex)
            {
                errorMessage = $"Invalid path: {ex.Message}";
                return false;
            }

            full = TrimTrailingSeparatorExceptRoot(full);
            if (full.Length > 2 && full.IndexOf(':', 2) >= 0)
            {
                errorMessage = "Alternate data streams (':') are not supported in share paths.";
                return false;
            }

            if (IsDriveRoot(full))
            {
                errorMessage = $"Sharing an entire drive root ({full}) is blocked for safety.";
                return false;
            }

            if (requireExists && !Directory.Exists(full))
            {
                errorMessage = "Selected folder does not exist.";
                return false;
            }

            // Check raw normalized path first
            if (IsBlockedPath(full, out string? reason))
            {
                errorMessage = reason;
                return false;
            }

            // Resolve symlinks / junctions on the share root and parent segments
            string? resolved = TryResolveFinalDirectoryPath(full);
            if (!string.IsNullOrEmpty(resolved))
            {
                string cleanResolved = TrimTrailingSeparatorExceptRoot(StripExtendedPrefix(resolved));
                if (IsDriveRoot(cleanResolved))
                {
                    errorMessage = $"Folder resolves to a drive root ({cleanResolved}), which is blocked for safety.";
                    return false;
                }
                if (IsBlockedPath(cleanResolved, out string? resolvedReason))
                {
                    errorMessage = $"Folder resolves to a restricted location: {resolvedReason}";
                    return false;
                }
            }

            normalizedPath = full;
            return true;
        }

        public static string BuildLocalFsString(string validatedNormalizedPath)
        {
            string clean = TrimTrailingSeparatorExceptRoot(StripExtendedPrefix(Path.GetFullPath(validatedNormalizedPath)));
            return $":local,skip_links=true:{clean}";
        }

        private static bool IsBlockedPath(string normalizedPath, out string? reason)
        {
            reason = null;

            // Protected directories whose contents (or subdirectories) must never be shared
            var blockedSubtrees = new (string Path, string Label)[]
            {
                (GetSpecialOrEnv(Environment.SpecialFolder.Windows, "SystemRoot"), "Windows system directory"),
                (GetSpecialOrEnv(Environment.SpecialFolder.ProgramFiles, "ProgramFiles"), "Program Files"),
                (GetSpecialOrEnv(Environment.SpecialFolder.ProgramFilesX86, "ProgramFiles(x86)"), "Program Files (x86)"),
                (GetSpecialOrEnv(Environment.SpecialFolder.CommonApplicationData, "ProgramData"), "ProgramData"),
                (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData"), "User AppData directory"),
                (ConfigService.SuiteFolder, "Kerkenez AppData directory"),
                (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kerkenez"), "Kerkenez LocalAppData directory"),
                (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Kerkenez"), "Kerkenez engine directory")
            };

            foreach (var (blocked, label) in blockedSubtrees)
            {
                if (string.IsNullOrWhiteSpace(blocked)) continue;
                string cleanBlocked = TrimTrailingSeparatorExceptRoot(StripExtendedPrefix(Path.GetFullPath(blocked)));
                if (IsSameOrSubPath(normalizedPath, cleanBlocked))
                {
                    reason = $"Sharing {label} ({cleanBlocked}) is blocked for safety.";
                    return true;
                }
            }

            // Critical folders whose ancestors must NOT be shared (prevents exposing C:\Users\<user>, %AppData%, etc.)
            var protectedTargets = new[]
            {
                ConfigService.SuiteFolder,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Kerkenez"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kerkenez")
            };

            foreach (string target in protectedTargets)
            {
                if (string.IsNullOrWhiteSpace(target)) continue;
                string cleanTarget = TrimTrailingSeparatorExceptRoot(StripExtendedPrefix(Path.GetFullPath(target)));
                if (IsStrictAncestor(normalizedPath, cleanTarget))
                {
                    reason = $"Sharing '{normalizedPath}' is blocked because it contains protected Kerkenez data/credentials.";
                    return true;
                }
            }

            return false;
        }

        private static string GetSpecialOrEnv(Environment.SpecialFolder folder, string envVar)
        {
            string val = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(val)) return val;
            return Environment.GetEnvironmentVariable(envVar) ?? string.Empty;
        }

        private static string StripExtendedPrefix(string path)
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + path.Substring(8);
            }
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return path.Substring(4);
            }
            return path;
        }

        private static string TrimTrailingSeparatorExceptRoot(string path)
        {
            string? root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool IsDriveRoot(string path)
        {
            string? root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) &&
                   string.Equals(
                       path.TrimEnd(Path.DirectorySeparatorChar),
                       root.TrimEnd(Path.DirectorySeparatorChar),
                       StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSameOrSubPath(string candidate, string baseDir)
        {
            if (string.Equals(candidate, baseDir, StringComparison.OrdinalIgnoreCase)) return true;
            string prefix = baseDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsStrictAncestor(string candidate, string target)
        {
            if (string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase)) return false;
            string prefix = candidate.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static string? TryResolveFinalDirectoryPath(string fullPath)
        {
            try
            {
                // Walk from the root down so intermediate junctions/symlinks are resolved as well.
                string? root = Path.GetPathRoot(fullPath);
                if (string.IsNullOrEmpty(root)) return null;

                string relative = fullPath.Substring(root.Length);
                string current = root;
                foreach (string seg in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, seg);
                    var di = new DirectoryInfo(current);
                    if (di.Exists && di.LinkTarget != null)
                    {
                        var target = di.ResolveLinkTarget(returnFinalTarget: true);
                        if (target != null)
                        {
                            current = target.FullName;
                        }
                    }
                }
                return current;
            }
            catch
            {
                return null;
            }
        }
    }
}
