using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.Display;
using KerkenezConnect.Services.Display.Driver;
using KerkenezConnect.UI.Dialogs;

namespace KerkenezConnect.UI.Tabs
{
    public sealed class SecondDisplayView : UserControl
    {
        private readonly ConnectDaemonService _daemon;
        private readonly ToolTip _toolTip = new() { InitialDelay = 250, AutoPopDelay = 8000, ReshowDelay = 100, ShowAlways = true };
        private readonly Dictionary<string, List<Button>> _connectButtons = new(StringComparer.OrdinalIgnoreCase);

        private Button _btnForAndroid = null!;
        private Button _btnDriverMenu = null!;
        private Button _btnPair = null!;
        private Button _btnRefresh = null!;
        private ContextMenuStrip _driverMenu = null!;
        private FlowLayoutPanel _bodyFlow = null!;

        private Panel _pnlWarningBanner = null!;
        private Label _lblWarningText = null!;
        private Panel _pnlActiveSession = null!;
        private Label _lblActiveTitle = null!;
        private Label _lblActiveDetails = null!;
        private Label _lblActiveTelemetry = null!;
        private Button _btnTopologyToggle = null!;
        private Label _lblDevicesHeader = null!;
        private FlowLayoutPanel _devicesFlow = null!;

        // Driver-missing overlay
        private Panel _pnlInstallOverlay = null!;
        private Label _lblInstallProgress = null!;
        private Label _lblInstallError = null!;
        private Button _btnInstallDriver = null!;
        private bool _installing;
        private bool _disposed;

        // Test helpers
        internal Button ForAndroidButton => _btnForAndroid;
        internal Button DriverMenuButton => _btnDriverMenu;
        internal bool IsInstallOverlayVisible => _pnlInstallOverlay.Visible;
        internal bool IsActiveSessionCardVisible => _pnlActiveSession.Visible;
        internal string WarningBannerText => _pnlWarningBanner.Visible ? _lblWarningText.Text : string.Empty;
        internal bool IsConnectButtonEnabled(string deviceId) =>
            _connectButtons.TryGetValue(deviceId, out var btns) && btns.Any(b => b.Enabled);

        public SecondDisplayView(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            InitializeComponent();
            EventBus.Subscribe<DisplayStateUpdatedEvent>(OnDisplayStateUpdated);
            RefreshView();
        }

        private float DpiScale => (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;

        private void InitializeComponent()
        {
            float scale = DpiScale;

            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);

            // Top bar matching DevicesView.cs
            var topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(68 * scale),
                Padding = new Padding((int)(16 * scale), (int)(10 * scale), (int)(16 * scale), (int)(10 * scale)),
                BackColor = Color.White
            };
            topBar.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
            };

            var lblTitle = new Label
            {
                Text = "Second Display",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 11.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 30, 30),
                AutoSize = true,
                Location = new Point((int)(16 * scale), (int)(10 * scale))
            };

            var lblSubtitle = new Label
            {
                Text = "Use an Android tablet as a second monitor over USB or Wi-Fi",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 105, 115),
                AutoSize = true,
                Location = new Point((int)(16 * scale), (int)(38 * scale))
            };

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.White,
                Margin = Padding.Empty
            };

            _btnForAndroid = new Button
            {
                Text = "📱  For Android",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(10 * scale), (int)(5 * scale), (int)(10 * scale), (int)(5 * scale)),
                Margin = new Padding(0, (int)(13 * scale), (int)(8 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnForAndroid.Click += (s, e) =>
            {
                using var dlg = new AndroidSetupGuideDialog();
                dlg.ShowDialog(this.FindForm());
            };
            _toolTip.SetToolTip(_btnForAndroid, "Step-by-step guide to download and install the Kerkenez Display Android app");

            _driverMenu = new ContextMenuStrip();

            _btnDriverMenu = new Button
            {
                Text = "Driver: Checking... ▾",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(116 * scale), (int)(30 * scale)),
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0, (int)(13 * scale), (int)(8 * scale), 0),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(241, 245, 249),
                ForeColor = Color.FromArgb(51, 65, 85),
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnDriverMenu.FlatAppearance.BorderSize = 1;
            _btnDriverMenu.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnDriverMenu.Click += (s, e) => ShowDriverMenu();
            _toolTip.SetToolTip(_btnDriverMenu, "Inspect virtual display driver status, ADB, broker, or repair/uninstall");

            _btnPair = new Button
            {
                Text = "📡  Pair Wi-Fi",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0, (int)(13 * scale), (int)(8 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnPair.Click += (s, e) =>
            {
                using var dlg = new DisplayPairDialog(_daemon, null);
                dlg.ShowDialog(this.FindForm());
            };
            _toolTip.SetToolTip(_btnPair, "Show this PC's IP, port, and PIN to pair a device over Wi-Fi");

            _btnRefresh = new Button
            {
                Text = "🔄  Refresh",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0, (int)(13 * scale), 0, 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnRefresh.Click += (s, e) =>
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_refresh_status" });
            };
            _toolTip.SetToolTip(_btnRefresh, "Re-scan connected USB devices and refresh display driver status");

            rightActions.Controls.Add(_btnForAndroid);
            rightActions.Controls.Add(_btnDriverMenu);
            rightActions.Controls.Add(_btnPair);
            rightActions.Controls.Add(_btnRefresh);

            topBar.Controls.Add(lblTitle);
            topBar.Controls.Add(lblSubtitle);
            topBar.Controls.Add(rightActions);

            // Scrollable responsive body matching DevicesView.cs
            _bodyFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = Color.FromArgb(248, 249, 250),
                Padding = new Padding((int)(20 * scale), (int)(15 * scale), (int)(20 * scale), (int)(20 * scale))
            };

            // Inline warning banner
            _pnlWarningBanner = new Panel
            {
                Height = (int)(46 * scale),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.FromArgb(255, 247, 237),
                Padding = new Padding((int)(14 * scale), (int)(10 * scale), (int)(14 * scale), (int)(10 * scale)),
                Margin = new Padding(0, 0, 0, (int)(12 * scale)),
                Visible = false
            };
            _pnlWarningBanner.Paint += (s, e) =>
            {
                using var border = new Pen(Color.FromArgb(253, 186, 116), 1);
                e.Graphics.DrawRectangle(border, 0, 0, _pnlWarningBanner.Width - 1, _pnlWarningBanner.Height - 1);
                using var stripe = new SolidBrush(Color.FromArgb(234, 88, 12));
                e.Graphics.FillRectangle(stripe, 0, 0, (int)(4 * DpiScale), _pnlWarningBanner.Height);
            };
            _lblWarningText = new Label
            {
                AutoSize = true,
                ForeColor = Color.FromArgb(154, 52, 18),
                Font = new Font("Segoe UI", 9F),
                UseMnemonic = false
            };
            _pnlWarningBanner.Controls.Add(_lblWarningText);
            _bodyFlow.Controls.Add(_pnlWarningBanner);

            // Active Session Card
            _pnlActiveSession = new Panel
            {
                Height = (int)(120 * scale),
                BackColor = Color.FromArgb(239, 246, 255),
                Margin = new Padding(0, 0, 0, (int)(14 * scale)),
                Padding = new Padding((int)(16 * scale), (int)(12 * scale), (int)(14 * scale), (int)(12 * scale)),
                Visible = false
            };
            _pnlActiveSession.Paint += (s, e) =>
            {
                using var border = new Pen(Color.FromArgb(191, 219, 254), 1);
                e.Graphics.DrawRectangle(border, 0, 0, _pnlActiveSession.Width - 1, _pnlActiveSession.Height - 1);
                using var stripe = new SolidBrush(Color.FromArgb(37, 99, 235));
                e.Graphics.FillRectangle(stripe, 0, 0, (int)(4 * DpiScale), _pnlActiveSession.Height);
            };

            var activeLeft = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };

            _lblActiveTitle = new Label
            {
                Text = "Connected",
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 58, 138),
                AutoSize = true,
                UseMnemonic = false,
                Margin = new Padding(0, 0, 0, (int)(2 * scale))
            };
            _lblActiveDetails = new Label
            {
                Text = "",
                ForeColor = Color.FromArgb(30, 64, 175),
                Font = new Font("Segoe UI", 9F),
                AutoSize = true,
                UseMnemonic = false,
                Margin = new Padding(0, 0, 0, (int)(3 * scale))
            };
            _lblActiveTelemetry = new Label
            {
                Text = "",
                ForeColor = Color.FromArgb(51, 65, 85),
                Font = new Font("Consolas", 8.75F),
                AutoSize = true,
                UseMnemonic = false,
                Margin = new Padding(0, 0, 0, (int)(8 * scale))
            };

            var activeBtnRow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };

            _btnTopologyToggle = CreateOutlinedButton("Switch to Mirror", Color.White, Color.FromArgb(191, 219, 254), Color.FromArgb(30, 64, 175), Color.FromArgb(219, 234, 254), scale);
            _btnTopologyToggle.Margin = new Padding(0, 0, (int)(8 * scale), 0);
            _btnTopologyToggle.Click += (s, e) =>
            {
                var st = _daemon.DisplayDaemonManager.GetSessionState();
                string next = string.Equals(st.Topology, "mirror", StringComparison.OrdinalIgnoreCase) ? "extend" : "mirror";
                _daemon.DisplayDaemonManager.SetTopology(next);
            };

            var btnDisplaySettings = CreateOutlinedButton("Display Settings", Color.White, Color.FromArgb(203, 213, 225), Color.FromArgb(51, 65, 85), Color.FromArgb(241, 245, 249), scale);
            btnDisplaySettings.Click += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true }); } catch { }
            };

            activeBtnRow.Controls.Add(_btnTopologyToggle);
            activeBtnRow.Controls.Add(btnDisplaySettings);

            activeLeft.Controls.Add(_lblActiveTitle);
            activeLeft.Controls.Add(_lblActiveDetails);
            activeLeft.Controls.Add(_lblActiveTelemetry);
            activeLeft.Controls.Add(activeBtnRow);

            var activeRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = Color.Transparent,
                Padding = new Padding(0, (int)(30 * scale), 0, 0),
                Margin = Padding.Empty
            };

            var btnDisconnect = new Button
            {
                Text = "Disconnect",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(108 * scale), (int)(34 * scale)),
                Padding = new Padding((int)(14 * scale), (int)(5 * scale), (int)(14 * scale), (int)(5 * scale)),
                BackColor = Color.FromArgb(220, 38, 38),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnDisconnect.FlatAppearance.BorderSize = 0;
            btnDisconnect.FlatAppearance.MouseOverBackColor = Color.FromArgb(185, 28, 28);
            btnDisconnect.Click += (s, e) => _ = _daemon.DisplayDaemonManager.DisconnectAsync();
            activeRight.Controls.Add(btnDisconnect);

            _pnlActiveSession.Controls.Add(activeLeft);
            _pnlActiveSession.Controls.Add(activeRight);
            _bodyFlow.Controls.Add(_pnlActiveSession);

            // Devices section header
            _lblDevicesHeader = new Label
            {
                Text = "Display Devices",
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 44, 52),
                AutoSize = true,
                UseMnemonic = false,
                Margin = new Padding(0, (int)(2 * scale), 0, (int)(8 * scale))
            };
            _bodyFlow.Controls.Add(_lblDevicesHeader);

            _devicesFlow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };
            _bodyFlow.Controls.Add(_devicesFlow);

            BuildInstallOverlay();

            this.Controls.Add(_pnlInstallOverlay);
            this.Controls.Add(_bodyFlow);
            this.Controls.Add(topBar);
            _pnlInstallOverlay.BringToFront();

            this.Resize += (s, e) => UpdateCardsWidth();
            _bodyFlow.ClientSizeChanged += (s, e) => UpdateCardsWidth();
        }

        private int ComputeContentWidth()
        {
            float scale = DpiScale;
            return Math.Max((int)(420 * scale), _bodyFlow.ClientSize.Width - (int)(44 * scale));
        }

        private void UpdateCardsWidth()
        {
            int targetWidth = ComputeContentWidth();
            _pnlWarningBanner.MaximumSize = new Size(targetWidth, 0);
            _pnlWarningBanner.MinimumSize = new Size(targetWidth, 0);
            _lblWarningText.MaximumSize = new Size(Math.Max(200, targetWidth - (int)(32 * DpiScale)), 0);
            _pnlActiveSession.Width = targetWidth;
            _devicesFlow.Width = targetWidth;
            foreach (Control c in _devicesFlow.Controls)
            {
                c.Width = targetWidth;
            }
        }

        private void ShowDriverMenu()
        {
            var driver = _daemon.DisplayDaemonManager.GetDriverStatus();
            string ver = string.IsNullOrWhiteSpace(driver.DriverVersion) ? VddInstallerService.PinnedDriverVersion : driver.DriverVersion;
            string arch = string.IsNullOrWhiteSpace(driver.Architecture) ? RuntimeInformation.OSArchitecture.ToString() : driver.Architecture;

            _driverMenu.Items.Clear();

            var hdrDriver = new ToolStripMenuItem(driver.IsInstalled
                ? (driver.HasExternalVddConflict ? $"Virtual Display Driver: {ver} ({arch}, external)" : $"Virtual Display Driver: {ver} ({arch})")
                : "Virtual Display Driver: Not installed") { Enabled = false };
            var hdrAdb = new ToolStripMenuItem($"USB Tunnel (ADB): {(driver.IsAdbAvailable ? "Available" : "Missing")}") { Enabled = false };
            var hdrBroker = new ToolStripMenuItem(driver.IsBrokerOutdated
                ? $"Display Broker: Outdated{(string.IsNullOrWhiteSpace(driver.BrokerVersion) ? "" : $" (v{driver.BrokerVersion})")}"
                : (driver.IsBrokerInstalled
                    ? $"Display Broker: Ready{(string.IsNullOrWhiteSpace(driver.BrokerVersion) ? " (on-demand)" : $" (v{driver.BrokerVersion}, on-demand)")}"
                    : "Display Broker: Not installed")) { Enabled = false };

            _driverMenu.Items.Add(hdrDriver);
            _driverMenu.Items.Add(hdrAdb);
            _driverMenu.Items.Add(hdrBroker);
            _driverMenu.Items.Add(new ToolStripSeparator());

            if (driver.IsInstalled && driver.IsBrokerOutdated)
            {
                var itemUpdateBroker = new ToolStripMenuItem("Update Display Broker (Admin)...");
                itemUpdateBroker.Click += async (s, e) => await RunBrokerUpdateAsync();
                _driverMenu.Items.Add(itemUpdateBroker);
            }

            var itemInstall = new ToolStripMenuItem(driver.IsInstalled ? "Repair / Reinstall Driver (Admin)..." : "Install Display Drivers (Admin)...");
            itemInstall.Click += async (s, e) => await RunDriverInstallAsync();
            _driverMenu.Items.Add(itemInstall);

            var itemOpenFolder = new ToolStripMenuItem("Open Driver Folder");
            itemOpenFolder.Click += (s, e) =>
            {
                string path = !string.IsNullOrWhiteSpace(driver.InstallPath) ? driver.InstallPath : DisplayDaemonManager.GetDefaultVddInstallPath();
                try
                {
                    if (Directory.Exists(path))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                    }
                }
                catch { }
            };
            _driverMenu.Items.Add(itemOpenFolder);

            if (driver.IsInstalled)
            {
                var itemUninstall = new ToolStripMenuItem("Uninstall Display Driver (Admin)...");
                itemUninstall.ForeColor = Color.FromArgb(185, 28, 28);
                itemUninstall.Click += async (s, e) => await RunDriverUninstallAsync();
                _driverMenu.Items.Add(itemUninstall);
            }

            _driverMenu.Show(_btnDriverMenu, new Point(0, _btnDriverMenu.Height));
        }

        private void BuildInstallOverlay()
        {
            float scale = DpiScale;
            _pnlInstallOverlay = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(245, 247, 250),
                Visible = false
            };

            var card = new Panel
            {
                Size = new Size((int)(540 * scale), (int)(320 * scale)),
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding((int)(24 * scale))
            };

            void CenterCard()
            {
                card.Location = new Point(
                    Math.Max(16, (_pnlInstallOverlay.ClientSize.Width - card.Width) / 2),
                    Math.Max(16, (_pnlInstallOverlay.ClientSize.Height - card.Height) / 2));
            }
            _pnlInstallOverlay.Resize += (s, e) => CenterCard();
            CenterCard();

            var title = new Label
            {
                Text = "Display Driver Installation Required",
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                Location = new Point((int)(24 * scale), (int)(20 * scale))
            };

            var arch = RuntimeInformation.OSArchitecture.ToString();
            var installPath = DisplayDaemonManager.GetDefaultVddInstallPath();
            var details = new Label
            {
                Text =
                    "Second Display installs the following lightweight components once:\r\n\r\n" +
                    $"• Virtual Display Driver (MttVDD {VddInstallerService.PinnedDriverVersion}, SignPath-signed, {arch})\r\n" +
                    "• Google ADB Platform Tools (adb.exe) for low-latency USB tunneling\r\n" +
                    "• On-demand Display Control Broker (0 MB RAM when idle — zero future UAC prompts)\r\n\r\n" +
                    $"Install directory:\r\n{installPath}",
                ForeColor = Color.FromArgb(65, 72, 84),
                Location = new Point((int)(24 * scale), (int)(56 * scale)),
                Size = new Size((int)(492 * scale), (int)(142 * scale))
            };

            _lblInstallProgress = new Label
            {
                Text = "",
                ForeColor = Color.FromArgb(0, 102, 204),
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Location = new Point((int)(24 * scale), (int)(206 * scale)),
                Size = new Size((int)(492 * scale), (int)(22 * scale))
            };

            _lblInstallError = new Label
            {
                Text = "",
                ForeColor = Color.FromArgb(185, 28, 28),
                Location = new Point((int)(24 * scale), (int)(230 * scale)),
                Size = new Size((int)(492 * scale), (int)(30 * scale))
            };

            _btnInstallDriver = new Button
            {
                Text = "🛡  Install Display Drivers (Admin)",
                Location = new Point((int)(24 * scale), (int)(264 * scale)),
                Size = new Size((int)(256 * scale), (int)(38 * scale)),
                BackColor = Color.FromArgb(0, 120, 215),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.25F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnInstallDriver.FlatAppearance.BorderSize = 0;
            _btnInstallDriver.Click += async (s, e) => await RunDriverInstallAsync();

            card.Controls.AddRange(new Control[] { title, details, _lblInstallProgress, _lblInstallError, _btnInstallDriver });
            _pnlInstallOverlay.Controls.Add(card);
        }

        private async Task RunDriverInstallAsync()
        {
            if (_installing) return;
            _installing = true;
            _btnInstallDriver.Enabled = false;
            _lblInstallError.Text = "";
            _lblInstallProgress.Text = "Requesting administrator approval...";

            string progressFile = Path.Combine(Path.GetTempPath(), $"kc_vdd_prog_{Guid.NewGuid():N}.txt");
            string installDir = DisplayDaemonManager.GetDefaultVddInstallPath();
            string userSid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--display-install --install-dir \"{installDir}\" --user-sid \"{userSid}\" --progress-file \"{progressFile}\"",
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    _lblInstallError.Text = "Failed to start installer process.";
                    return;
                }

                while (!proc.HasExited)
                {
                    try
                    {
                        if (File.Exists(progressFile))
                        {
                            string txt = File.ReadAllText(progressFile).Trim();
                            if (!string.IsNullOrEmpty(txt) && !txt.StartsWith("ERROR:", StringComparison.Ordinal))
                            {
                                _lblInstallProgress.Text = txt;
                            }
                        }
                    }
                    catch { }
                    await Task.Delay(250);
                }

                string finalText = File.Exists(progressFile) ? File.ReadAllText(progressFile).Trim() : "";
                if (proc.ExitCode == 0)
                {
                    _lblInstallProgress.Text = "Installed and verified!";
                    DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_refresh_status" });
                }
                else
                {
                    _lblInstallProgress.Text = "";
                    _lblInstallError.Text = finalText.StartsWith("ERROR:", StringComparison.Ordinal)
                        ? finalText.Substring(6).Trim()
                        : $"Installation exited with code {proc.ExitCode}.";
                }
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                _lblInstallProgress.Text = "";
                _lblInstallError.Text = "Administrator approval was declined. Click Retry to install.";
            }
            catch (Exception ex)
            {
                _lblInstallProgress.Text = "";
                _lblInstallError.Text = ex.Message;
            }
            finally
            {
                try { if (File.Exists(progressFile)) File.Delete(progressFile); } catch { }
                _installing = false;
                _btnInstallDriver.Enabled = true;
            }
        }

        private async Task RunBrokerUpdateAsync()
        {
            if (_installing) return;
            _installing = true;

            string progressFile = Path.Combine(Path.GetTempPath(), $"kc_vdd_broker_{Guid.NewGuid():N}.txt");
            string installDir = DisplayDaemonManager.GetDefaultVddInstallPath();
            string userSid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");

            try
            {
                if (_daemon.DisplayDaemonManager.HasActiveSession)
                {
                    await _daemon.DisplayDaemonManager.DisconnectAsync();
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--display-update-broker --install-dir \"{installDir}\" --user-sid \"{userSid}\" --progress-file \"{progressFile}\"",
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    MessageBox.Show(this.FindForm(), "Failed to start broker update process.", "Display Broker Update", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                await Task.Run(() => proc.WaitForExit());

                string finalText = File.Exists(progressFile) ? File.ReadAllText(progressFile).Trim() : "";
                if (proc.ExitCode == 0)
                {
                    DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_refresh_status" });
                }
                else
                {
                    string err = finalText.StartsWith("ERROR:", StringComparison.Ordinal)
                        ? finalText.Substring(6).Trim()
                        : $"Broker update exited with code {proc.ExitCode}.";
                    MessageBox.Show(this.FindForm(), err, "Display Broker Update Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // User declined UAC
            }
            catch (Exception ex)
            {
                MessageBox.Show(this.FindForm(), ex.Message, "Display Broker Update Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                try { if (File.Exists(progressFile)) File.Delete(progressFile); } catch { }
                _installing = false;
            }
        }

        private async Task RunDriverUninstallAsync()
        {
            if (_installing) return;
            if (MessageBox.Show(
                this.FindForm(),
                "Uninstall the Virtual Display Driver and Display Control Broker?",
                "Second Display",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }

            _installing = true;
            string progressFile = Path.Combine(Path.GetTempPath(), $"kc_vdd_uninst_{Guid.NewGuid():N}.txt");
            string installDir = DisplayDaemonManager.GetDefaultVddInstallPath();
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--display-uninstall --install-dir \"{installDir}\" --progress-file \"{progressFile}\"",
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    await Task.Run(() => proc.WaitForExit());
                    DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_refresh_status" });
                }
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // User declined UAC
            }
            catch (Exception ex)
            {
                MessageBox.Show(this.FindForm(), ex.Message, "Uninstall Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                try { if (File.Exists(progressFile)) File.Delete(progressFile); } catch { }
                _installing = false;
            }
        }

        private void OnDisplayStateUpdated(DisplayStateUpdatedEvent _)
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            try
            {
                this.BeginInvoke(new Action(RefreshView));
            }
            catch { }
        }

        public void RefreshView()
        {
            if (_disposed) return;

            var driver = _daemon.DisplayDaemonManager.GetDriverStatus();
            var session = _daemon.DisplayDaemonManager.GetSessionState();
            var devices = _daemon.DisplayDaemonManager.GetDevices();
            int cardW = ComputeContentWidth();

            // 1. Driver overlay & compact top-bar menu button
            _pnlInstallOverlay.Visible = !driver.IsInstalled;
            if (driver.IsInstalled)
            {
                if (driver.IsBrokerOutdated)
                {
                    _btnDriverMenu.Text = "Driver: Update Needed ▾";
                    _btnDriverMenu.BackColor = Color.FromArgb(254, 243, 199);
                    _btnDriverMenu.ForeColor = Color.FromArgb(146, 64, 14);
                    _btnDriverMenu.FlatAppearance.BorderColor = Color.FromArgb(252, 211, 77);
                }
                else
                {
                    _btnDriverMenu.Text = driver.HasExternalVddConflict ? "Driver: External ▾" : "Driver: Ready ▾";
                    _btnDriverMenu.BackColor = driver.HasExternalVddConflict ? Color.FromArgb(254, 243, 199) : Color.FromArgb(240, 253, 244);
                    _btnDriverMenu.ForeColor = driver.HasExternalVddConflict ? Color.FromArgb(146, 64, 14) : Color.FromArgb(22, 101, 52);
                    _btnDriverMenu.FlatAppearance.BorderColor = driver.HasExternalVddConflict ? Color.FromArgb(252, 211, 77) : Color.FromArgb(187, 247, 208);
                }
            }
            else
            {
                _btnDriverMenu.Text = "Driver: Missing ▾";
                _btnDriverMenu.BackColor = Color.FromArgb(254, 242, 242);
                _btnDriverMenu.ForeColor = Color.FromArgb(153, 27, 27);
                _btnDriverMenu.FlatAppearance.BorderColor = Color.FromArgb(254, 202, 202);
            }

            // 2. Warning banner (session error, outdated broker, or Wi-Fi listener/firewall bind warning)
            if (!string.IsNullOrWhiteSpace(session.WarningMessage) && session.State == DisplaySessionPhase.Error)
            {
                _lblWarningText.Text = string.IsNullOrWhiteSpace(session.ErrorCode)
                    ? session.WarningMessage
                    : $"[{session.ErrorCode}] {session.WarningMessage}";
                _lblWarningText.MaximumSize = new Size(Math.Max(200, cardW - (int)(32 * DpiScale)), 0);
                _pnlWarningBanner.MinimumSize = new Size(cardW, 0);
                _pnlWarningBanner.Visible = true;
            }
            else if (driver.IsInstalled && driver.IsBrokerOutdated)
            {
                _lblWarningText.Text =
                    $"Display Broker service is outdated{(string.IsNullOrWhiteSpace(driver.BrokerVersion) ? "" : $" (v{driver.BrokerVersion})")}. Open Driver menu → Update Display Broker (Admin) to prevent orphaned virtual displays on startup.";
                _lblWarningText.MaximumSize = new Size(Math.Max(200, cardW - (int)(32 * DpiScale)), 0);
                _pnlWarningBanner.MinimumSize = new Size(cardW, 0);
                _pnlWarningBanner.Visible = true;
            }
            else if (driver.IsInstalled && !string.IsNullOrWhiteSpace(driver.LanBindError))
            {
                _lblWarningText.Text = $"Wi-Fi listener issue (check Windows Firewall or port 1760): {driver.LanBindError}";
                _lblWarningText.MaximumSize = new Size(Math.Max(200, cardW - (int)(32 * DpiScale)), 0);
                _pnlWarningBanner.MinimumSize = new Size(cardW, 0);
                _pnlWarningBanner.Visible = true;
            }
            else
            {
                _pnlWarningBanner.Visible = false;
            }

            // 3. Active session card
            bool isActive = session.State is DisplaySessionPhase.Active or DisplaySessionPhase.StartingDriver;
            _pnlActiveSession.Visible = isActive;
            if (isActive)
            {
                _pnlActiveSession.Width = cardW;
                string tr = string.Equals(session.Transport, "lan", StringComparison.OrdinalIgnoreCase)
                    ? $"Wi-Fi ({(session.VideoTransport ?? "tcp").ToUpperInvariant()})"
                    : "USB";
                _lblActiveTitle.Text = $"{session.DeviceName ?? "Android Display"}  •  {tr}";
                _lblActiveDetails.Text = $"{session.Width} × {session.Height} @ {session.RefreshHz} Hz  |  {(session.Codec ?? "").ToUpperInvariant()}  |  {session.EncoderName ?? "Initializing encoder..."}";
                _lblActiveTelemetry.Text = $"FPS: {session.Fps:0.0}   Bitrate: {session.BitrateKbps / 1000.0:0.0} Mbps   RTT: {session.RttMs:0.0} ms   Dropped: {session.DroppedFrames}";
                _btnTopologyToggle.Text = string.Equals(session.Topology, "mirror", StringComparison.OrdinalIgnoreCase)
                    ? "Switch to Extend"
                    : "Switch to Mirror";
            }

            // 4. Device cards
            _connectButtons.Clear();
            _devicesFlow.SuspendLayout();
            try
            {
                _devicesFlow.Width = cardW;
                while (_devicesFlow.Controls.Count > 0)
                {
                    var old = _devicesFlow.Controls[0];
                    _devicesFlow.Controls.RemoveAt(0);
                    old.Dispose();
                }

                if (devices.Count == 0)
                {
                    var empty = CreateEmptyCard(cardW);
                    _devicesFlow.Controls.Add(empty);
                }
                else
                {
                    foreach (var d in devices)
                    {
                        _devicesFlow.Controls.Add(CreateDeviceCard(d, session, cardW));
                    }
                }
            }
            finally
            {
                _devicesFlow.ResumeLayout(true);
            }
        }

        private Panel CreateEmptyCard(int cardW)
        {
            float scale = DpiScale;
            var empty = new Panel
            {
                Width = cardW,
                Height = (int)(74 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(16 * scale), (int)(14 * scale), (int)(16 * scale), (int)(14 * scale)),
                Margin = new Padding(0, 0, 0, (int)(10 * scale))
            };
            empty.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawRectangle(pen, 0, 0, empty.Width - 1, empty.Height - 1);
                using var stripe = new SolidBrush(Color.FromArgb(203, 213, 225));
                e.Graphics.FillRectangle(stripe, 0, 0, (int)(4 * DpiScale), empty.Height);
            };
            empty.Controls.Add(new Label
            {
                Text = "No display devices paired or detected yet.\r\nPlug in an Android device via USB or click '📡  Pair Wi-Fi' above to pair over the local network.",
                ForeColor = Color.FromArgb(100, 108, 120),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            });
            return empty;
        }

        private Panel CreateDeviceCard(DisplayDeviceDto dev, DisplaySessionStateDto session, int cardW)
        {
            float scale = DpiScale;
            int cardHeight = (int)((dev.IsPaired ? 86 : 74) * scale);

            var card = new Panel
            {
                Width = cardW,
                Height = cardHeight,
                Margin = new Padding(0, 0, 0, (int)(10 * scale)),
                Padding = new Padding((int)(16 * scale), (int)(12 * scale), (int)(14 * scale), (int)(10 * scale)),
                BackColor = Color.White
            };

            Color accentColor;
            string badgeText;
            Color badgeBg;
            Color badgeFg;
            Color badgeBorder;

            if (dev.IsUsbReady && dev.IsLanReady)
            {
                accentColor = Color.FromArgb(16, 185, 129);
                badgeText = "USB & Wi-Fi";
                badgeBg = Color.FromArgb(240, 253, 244);
                badgeFg = Color.FromArgb(21, 128, 61);
                badgeBorder = Color.FromArgb(187, 247, 208);
            }
            else if (dev.IsUsbReady)
            {
                accentColor = Color.FromArgb(16, 185, 129);
                badgeText = "USB Ready";
                badgeBg = Color.FromArgb(240, 253, 244);
                badgeFg = Color.FromArgb(21, 128, 61);
                badgeBorder = Color.FromArgb(187, 247, 208);
            }
            else if (dev.IsLanReady)
            {
                accentColor = Color.FromArgb(59, 130, 246);
                badgeText = "Wi-Fi Ready";
                badgeBg = Color.FromArgb(239, 246, 255);
                badgeFg = Color.FromArgb(29, 78, 216);
                badgeBorder = Color.FromArgb(191, 219, 254);
            }
            else if (dev.IsUsbConnected && !dev.IsCompanionAppInstalled)
            {
                accentColor = Color.FromArgb(245, 158, 11);
                badgeText = "App Missing";
                badgeBg = Color.FromArgb(255, 247, 237);
                badgeFg = Color.FromArgb(154, 52, 18);
                badgeBorder = Color.FromArgb(253, 186, 116);
            }
            else
            {
                accentColor = Color.FromArgb(203, 213, 225);
                badgeText = "Offline";
                badgeBg = Color.FromArgb(248, 250, 252);
                badgeFg = Color.FromArgb(100, 116, 139);
                badgeBorder = Color.FromArgb(226, 232, 240);
            }

            card.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                using var brush = new SolidBrush(accentColor);
                e.Graphics.FillRectangle(brush, 0, 0, (int)(4 * DpiScale), card.Height);
            };
            card.MouseEnter += (s, e) => card.BackColor = Color.FromArgb(252, 253, 255);
            card.MouseLeave += (s, e) => card.BackColor = Color.White;

            // Right actions FlowLayoutPanel (docked right, vertically centered)
            int btnH = (int)(32 * scale);
            int rightTopPad = Math.Max(0, (cardHeight - btnH - (int)(22 * scale)) / 2);
            var pnlActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = new Padding((int)(12 * scale), rightTopPad, 0, 0)
            };

            bool isThisConnecting = session.State == DisplaySessionPhase.Handshaking &&
                                    string.Equals(session.DeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase);

            var btnList = new List<Button>();
            _connectButtons[dev.DeviceId] = btnList;

            if (dev.IsPaired)
            {
                var btnUsb = CreateConnectButton(
                    isThisConnecting ? "Connecting..." : "Connect USB",
                    dev.IsUsbReady && !isThisConnecting,
                    scale,
                    (s, e) => _ = _daemon.DisplayDaemonManager.ConnectAsync(dev.DeviceId, "usb"));
                btnUsb.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                _toolTip.SetToolTip(btnUsb, dev.IsUsbReady ? "Start second display session over USB (lowest latency)" : "Plug in USB cable with ADB authorized to connect via USB");
                btnList.Add(btnUsb);
                pnlActions.Controls.Add(btnUsb);

                var btnWifi = CreateConnectButton(
                    "Connect Wi-Fi",
                    dev.IsLanReady && !isThisConnecting,
                    scale,
                    (s, e) => _ = _daemon.DisplayDaemonManager.ConnectAsync(dev.DeviceId, "lan"));
                btnWifi.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                _toolTip.SetToolTip(btnWifi, dev.IsLanReady ? "Start second display session over Wi-Fi" : "Open Kerkenez Display on the tablet on the same Wi-Fi network");
                btnList.Add(btnWifi);
                pnlActions.Controls.Add(btnWifi);

                var btnForget = CreateOutlinedButton(
                    "Forget",
                    Color.White,
                    Color.FromArgb(254, 202, 202),
                    Color.FromArgb(185, 28, 28),
                    Color.FromArgb(254, 242, 242),
                    scale);
                btnForget.MinimumSize = new Size((int)(70 * scale), btnH);
                btnForget.Click += (s, e) =>
                {
                    if (MessageBox.Show(this.FindForm(), $"Forget display device \"{dev.DeviceName}\"?", "Second Display",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    {
                        DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_forget_device", DeviceId = dev.DeviceId });
                    }
                };
                pnlActions.Controls.Add(btnForget);
            }
            else
            {
                if (dev.IsUsbConnected && !dev.IsCompanionAppInstalled && !string.IsNullOrWhiteSpace(dev.AdbSerial))
                {
                    var btnInstallApk = CreateOutlinedButton(
                        "Install App",
                        Color.FromArgb(254, 243, 199),
                        Color.FromArgb(252, 211, 77),
                        Color.FromArgb(146, 64, 14),
                        Color.FromArgb(253, 230, 138),
                        scale);
                    btnInstallApk.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                    btnInstallApk.Click += (s, e) =>
                    {
                        using var ofd = new OpenFileDialog
                        {
                            Title = "Select KerkenezConnect-Display-Android APK",
                            Filter = "Android APK (*.apk)|*.apk"
                        };
                        if (ofd.ShowDialog(this.FindForm()) == DialogResult.OK)
                        {
                            DaemonIpcService.SendCommand(new DaemonIpcCommand
                            {
                                Command = "display_install_apk",
                                ExtraId = dev.AdbSerial,
                                Text = ofd.FileName
                            });
                        }
                    };
                    pnlActions.Controls.Add(btnInstallApk);
                }

                var btnPairUsb = CreateConnectButton(
                    "Pair USB",
                    dev.IsUsbReady,
                    scale,
                    (s, e) => DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_pair_request", DeviceId = dev.DeviceId }));
                btnList.Add(btnPairUsb);
                pnlActions.Controls.Add(btnPairUsb);
            }

            // Left info stack
            var pnlInfo = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };

            var rowTitle = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, (int)(6 * scale))
            };

            string displayName = !string.IsNullOrWhiteSpace(dev.DeviceName) ? dev.DeviceName : dev.DeviceModel;
            var lblName = new Label
            {
                Text = displayName,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                UseMnemonic = false,
                Margin = new Padding(0, 0, (int)(8 * scale), 0)
            };

            var badge = CreateBadge(badgeText, badgeBg, badgeFg, badgeBorder, scale);
            badge.Margin = new Padding(0, (int)(2 * scale), 0, 0);

            rowTitle.Controls.Add(lblName);
            rowTitle.Controls.Add(badge);
            pnlInfo.Controls.Add(rowTitle);

            if (dev.IsPaired)
            {
                var chkAuto = new CheckBox
                {
                    Text = "Auto-launch on USB",
                    Checked = dev.AutoLaunchOnUsb,
                    AutoSize = true,
                    ForeColor = Color.FromArgb(71, 85, 105),
                    Font = new Font("Segoe UI", 8.75F),
                    Margin = new Padding((int)(1 * scale), (int)(2 * scale), 0, 0)
                };
                chkAuto.CheckedChanged += (s, e) =>
                {
                    DaemonIpcService.SendCommand(new DaemonIpcCommand
                    {
                        Command = "display_set_device_options",
                        DeviceId = dev.DeviceId,
                        Flag = chkAuto.Checked
                    });
                };
                pnlInfo.Controls.Add(chkAuto);
            }
            else if (!string.IsNullOrWhiteSpace(dev.DeviceModel) && !string.Equals(dev.DeviceModel, displayName, StringComparison.OrdinalIgnoreCase))
            {
                pnlInfo.Controls.Add(new Label
                {
                    Text = dev.DeviceModel,
                    ForeColor = Color.FromArgb(100, 116, 139),
                    Font = new Font("Segoe UI", 8.5F),
                    AutoSize = true,
                    UseMnemonic = false,
                    Margin = Padding.Empty
                });
            }

            card.Controls.Add(pnlInfo);
            card.Controls.Add(pnlActions);
            return card;
        }

        private static Button CreateConnectButton(string text, bool enabled, float scale, EventHandler onClick)
        {
            var btn = new Button
            {
                Text = text,
                UseMnemonic = false,
                Enabled = enabled,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(102 * scale), (int)(32 * scale)),
                Padding = new Padding((int)(11 * scale), (int)(4 * scale), (int)(11 * scale), (int)(4 * scale)),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.75F, FontStyle.Bold),
                BackColor = enabled ? Color.FromArgb(0, 120, 215) : Color.FromArgb(241, 245, 249),
                ForeColor = enabled ? Color.White : Color.FromArgb(148, 163, 184),
                Cursor = enabled ? Cursors.Hand : Cursors.Default
            };
            btn.FlatAppearance.BorderSize = enabled ? 0 : 1;
            btn.FlatAppearance.BorderColor = Color.FromArgb(226, 232, 240);
            btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(0, 102, 184);
            btn.Click += onClick;
            return btn;
        }

        private static Button CreateOutlinedButton(string text, Color bg, Color border, Color fg, Color hoverBg, float scale)
        {
            var btn = new Button
            {
                Text = text,
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(88 * scale), (int)(32 * scale)),
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.75F),
                BackColor = bg,
                ForeColor = fg,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = border;
            btn.FlatAppearance.MouseOverBackColor = hoverBg;
            return btn;
        }

        private static Label CreateBadge(string text, Color backColor, Color foreColor, Color borderColor, float scale)
        {
            var badge = new Label
            {
                Text = text,
                Font = new Font("Segoe UI", 8F, FontStyle.Regular),
                AutoSize = true,
                UseMnemonic = false,
                BackColor = backColor,
                ForeColor = foreColor,
                Padding = new Padding((int)(6 * scale), (int)(2 * scale), (int)(6 * scale), (int)(2 * scale))
            };
            badge.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new Rectangle(0, 0, badge.Width - 1, badge.Height - 1);
                using var pen = new Pen(borderColor, 1);
                int d = 6;
                using var path = new GraphicsPath();
                path.AddArc(rect.X, rect.Y, d, d, 180, 90);
                path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                e.Graphics.DrawPath(pen, path);
            };
            return badge;
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    EventBus.Unsubscribe<DisplayStateUpdatedEvent>(OnDisplayStateUpdated);
                    _driverMenu?.Dispose();
                    _toolTip?.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
