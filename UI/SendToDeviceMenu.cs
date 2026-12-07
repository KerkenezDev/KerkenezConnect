using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Network;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI
{
    public static class SendToDeviceMenu
    {
        public static void Show(
            string filePath,
            ConnectDaemonService daemon,
            TrayIconManager? trayIconManager,
            Control? owner,
            Action? openUiAction = null)
        {
            Show(new[] { filePath }, daemon, trayIconManager, owner, openUiAction);
        }

        /// <summary>
        /// Displays a sleek device selection popup menu directly at the cursor position without opening the main UI.
        /// </summary>
        public static void Show(
            IReadOnlyList<string> filePaths,
            ConnectDaemonService daemon,
            TrayIconManager? trayIconManager,
            Control? owner,
            Action? openUiAction = null)
        {
            if (filePaths == null || filePaths.Count == 0) return;

            var validFiles = new List<string>();
            bool hasFolders = false;

            foreach (var path in filePaths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (Directory.Exists(path))
                {
                    hasFolders = true;
                }
                else if (File.Exists(path))
                {
                    validFiles.Add(Path.GetFullPath(path));
                }
            }

            if (hasFolders && validFiles.Count == 0)
            {
                trayIconManager?.ShowNotification(
                    "Send to Device",
                    "Folder sharing is not supported by KDE Connect. Please select individual files or compress into a zip archive.",
                    ToolTipIcon.Warning);
                return;
            }

            if (validFiles.Count == 0)
            {
                trayIconManager?.ShowNotification(
                    "Send to Device",
                    "No valid files selected to share.",
                    ToolTipIcon.Warning);
                return;
            }

            string headerTitle;
            if (validFiles.Count == 1)
            {
                var fi = new FileInfo(validFiles[0]);
                headerTitle = $"📄  {fi.Name} ({FormatFileSize(fi.Length)})";
            }
            else
            {
                long totalBytes = validFiles.Sum(f => new FileInfo(f).Length);
                headerTitle = $"📁  {validFiles.Count} files ({FormatFileSize(totalBytes)})";
            }

            var menu = new ContextMenuStrip
            {
                Font = new Font("Segoe UI", 9.5F, FontStyle.Regular),
                ShowImageMargin = false,
                RenderMode = ToolStripRenderMode.System
            };

            // Header item (file summary)
            var headerItem = new ToolStripMenuItem(headerTitle)
            {
                Enabled = false,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold)
            };
            menu.Items.Add(headerItem);
            menu.Items.Add(new ToolStripSeparator());

            var activeSessions = daemon.ConnectionManager.ActiveSessions.ToList();
            if (activeSessions.Count == 0)
            {
                var noDevicesItem = new ToolStripMenuItem("⚠️  No connected devices available")
                {
                    Enabled = false
                };
                menu.Items.Add(noDevicesItem);

                if (openUiAction != null)
                {
                    var openAppItem = new ToolStripMenuItem("⚙️  Open Kerkenez Connect...")
                    {
                        Font = new Font("Segoe UI", 9.5F, FontStyle.Regular)
                    };
                    openAppItem.Click += (s, e) =>
                    {
                        menu.Close();
                        openUiAction();
                    };
                    menu.Items.Add(openAppItem);
                }
            }
            else
            {
                var promptItem = new ToolStripMenuItem("Send to which device?")
                {
                    Enabled = false,
                    ForeColor = Color.FromArgb(110, 110, 110)
                };
                menu.Items.Add(promptItem);

                foreach (var session in activeSessions)
                {
                    string name = !string.IsNullOrWhiteSpace(session.DeviceName) ? session.DeviceName : session.DeviceId;
                    string batteryInfo = "";
                    daemon.PairingManager.TryGetDevice(session.DeviceId, out var dev);
                    if (dev != null && dev.LastBatteryPercent >= 0)
                    {
                        string chg = dev.IsCharging ? " ⚡" : "";
                        batteryInfo = $" ({dev.LastBatteryPercent}%{chg})";
                    }

                    string devIcon = DeviceIconHelper.GetDeviceIcon(dev?.DeviceType ?? session.DeviceType);
                    var devItem = new ToolStripMenuItem($"{devIcon}  {name}{batteryInfo}");
                    var targetSession = session;
                    devItem.Click += async (s, e) =>
                    {
                        int total = validFiles.Count;
                        for (int i = 0; i < total; i++)
                        {
                            string curFile = validFiles[i];
                            string prefix = total > 1 ? $"({i + 1}/{total}) " : "";
                            await daemon.FileTransferService.SendFileToDeviceAsync(curFile, targetSession, (title, text, icon) =>
                            {
                                trayIconManager?.ShowNotification(title, $"{prefix}{text}", icon);
                            });
                        }
                    };
                    menu.Items.Add(devItem);
                }
            }

            menu.Items.Add(new ToolStripSeparator());
            var cancelItem = new ToolStripMenuItem("✕  Cancel");
            cancelItem.Click += (s, e) => menu.Close();
            menu.Items.Add(cancelItem);

            // Defer Dispose so it doesn't fire during SetVisibleCore's call stack (which causes ObjectDisposedException)
            menu.Closed += (s, e) =>
            {
                if (owner != null && owner.IsHandleCreated)
                {
                    owner.BeginInvoke(new Action(() => { try { menu.Dispose(); } catch { } }));
                }
                else
                {
                    // Fallback: post to the message loop so Dispose runs after the click handler completes
                    Task.Delay(50).ContinueWith(_ => { try { menu.Dispose(); } catch { } }, TaskScheduler.FromCurrentSynchronizationContext());
                }
            };

            if (owner != null && owner.IsHandleCreated)
            {
                NativeMethods.SetForegroundWindow(owner.Handle);
            }
            else
            {
                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            }

            menu.Show(Cursor.Position);
            NativeMethods.SetForegroundWindow(menu.Handle);
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes >= 1024 * 1024 * 1024)
            {
                return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.1} GB";
            }
            if (bytes >= 1024 * 1024)
            {
                return $"{bytes / (1024.0 * 1024.0):0.1} MB";
            }
            return $"{Math.Max(1, bytes / 1024)} KB";
        }
    }
}
