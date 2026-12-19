using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace KerkenezConnect.Services.NearbyShare.LocalSend
{
    /// <summary>
    /// Strict Windows path hardening helper for incoming LocalSend v2 file and folder paths.
    /// Rejects traversal, rooted paths, drive letters, NTFS alternate data streams, reserved
    /// device names, trailing dots/spaces, and invalid characters before any disk I/O occurs.
    /// </summary>
    internal static class LocalSendPathHelper
    {
        private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static readonly char[] InvalidSegmentChars = Path.GetInvalidFileNameChars();

        public static bool TryResolveSafeTargetPath(
            string rootDirectory,
            string incomingFileName,
            out string resolvedFullPath,
            out string? rejectionReason)
        {
            resolvedFullPath = string.Empty;
            rejectionReason = null;

            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                rejectionReason = "Incoming directory is empty.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(incomingFileName))
            {
                rejectionReason = "Incoming fileName is empty.";
                return false;
            }

            if (incomingFileName.IndexOf('\0') >= 0)
            {
                rejectionReason = "Null character in fileName.";
                return false;
            }

            // Reject drive letters and NTFS alternate data streams anywhere in the name.
            if (incomingFileName.IndexOf(':') >= 0)
            {
                rejectionReason = "Colon (drive letter or NTFS ADS) is not allowed.";
                return false;
            }

            // Reject rooted paths, UNC paths, and leading slashes before splitting.
            if (Path.IsPathRooted(incomingFileName) ||
                incomingFileName.StartsWith('/') ||
                incomingFileName.StartsWith('\\'))
            {
                rejectionReason = "Rooted or UNC paths are not allowed.";
                return false;
            }

            string normalized = incomingFileName.Replace('/', '\\');
            string[] segments = normalized.Split('\\');
            if (segments.Length == 0)
            {
                rejectionReason = "No path segments found.";
                return false;
            }

            var cleanSegments = new List<string>(segments.Length);
            foreach (string segment in segments)
            {
                if (string.IsNullOrEmpty(segment))
                {
                    rejectionReason = "Empty path segment is not allowed.";
                    return false;
                }

                if (segment == "." || segment == "..")
                {
                    rejectionReason = "Path traversal segment is not allowed.";
                    return false;
                }

                if (segment.EndsWith('.') || segment.EndsWith(' '))
                {
                    rejectionReason = "Trailing dot or space in path segment is not allowed.";
                    return false;
                }

                if (segment.IndexOfAny(InvalidSegmentChars) >= 0)
                {
                    rejectionReason = $"Invalid character in segment '{segment}'.";
                    return false;
                }

                string stem = segment;
                int dotIdx = segment.IndexOf('.');
                if (dotIdx >= 0)
                {
                    stem = segment.Substring(0, dotIdx);
                }

                if (ReservedDeviceNames.Contains(stem))
                {
                    rejectionReason = $"Reserved Windows device name '{segment}' is not allowed.";
                    return false;
                }

                cleanSegments.Add(segment);
            }

            try
            {
                string rootFull = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootWithSep = rootFull + Path.DirectorySeparatorChar;
                string combined = Path.Combine(new[] { rootFull }.Concat(cleanSegments).ToArray());
                string targetFull = Path.GetFullPath(combined);

                if (!targetFull.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    rejectionReason = "Resolved path escapes incoming root directory.";
                    return false;
                }

                resolvedFullPath = targetFull;
                return true;
            }
            catch (Exception ex)
            {
                rejectionReason = $"Invalid path: {ex.Message}";
                return false;
            }
        }

        public static string GetUniqueCollisionFreePath(string targetPath)
        {
            if (!File.Exists(targetPath))
            {
                return targetPath;
            }

            string dir = Path.GetDirectoryName(targetPath) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(targetPath);
            string ext = Path.GetExtension(targetPath);

            for (int i = 1; i < 10_000; i++)
            {
                string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
                if (!File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
        }

        public static string GuessMimeType(string filePath)
        {
            return Path.GetExtension(filePath).ToLowerInvariant() switch
            {
                ".txt" or ".log" or ".md" or ".csv" => "text/plain",
                ".json" => "application/json",
                ".pdf" => "application/pdf",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".mp4" => "video/mp4",
                ".mov" => "video/quicktime",
                ".mp3" => "audio/mpeg",
                ".wav" => "audio/wav",
                ".zip" => "application/zip",
                ".html" or ".htm" => "text/html",
                _ => "application/octet-stream"
            };
        }
    }
}
