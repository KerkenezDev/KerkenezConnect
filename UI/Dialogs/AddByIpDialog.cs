using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Dialogs
{
    public class AddByIpDialog : Form
    {
        private readonly ConnectDaemonService _daemon;

        private TextBox _txtIp = null!;
        private NumericUpDown _numPort = null!;
        private Label _lblError = null!;
        private ListBox? _lstSaved;
        private Button? _btnRemoveSaved;
        private Button _btnConnect = null!;
        private Button _btnCancel = null!;

        public string SelectedEndpoint { get; private set; } = string.Empty;

        public AddByIpDialog(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            this.AutoScaleMode = AutoScaleMode.Dpi;
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;

            this.Text = "Connect Device by IP";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.StartPosition = FormStartPosition.CenterParent;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.ShowInTaskbar = false;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);

            LoadAppIcon();

            int bodyPadX = (int)(20 * scale);
            int bodyPadY = (int)(16 * scale);
            int cardWidth = (int)(460 * scale);
            int cardPad = (int)(16 * scale);
            int cardInnerWidth = cardWidth - (cardPad * 2);

            // ==================== 1. Header Banner ====================
            var pnlHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(68 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(20 * scale), (int)(12 * scale), (int)(20 * scale), (int)(12 * scale))
            };
            pnlHeader.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawLine(p, 0, pnlHeader.Height - 1, pnlHeader.Width, pnlHeader.Height - 1);
            };

            var headerFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };

            var lblHeaderTitle = new Label
            {
                Text = "Connect Device by IP",
                Font = new Font("Segoe UI", 11.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(2 * scale))
            };

            var lblHeaderSub = new Label
            {
                Text = "Connect directly to a device using its local Wi-Fi IP address",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                Margin = Padding.Empty
            };

            headerFlow.Controls.Add(lblHeaderTitle);
            headerFlow.Controls.Add(lblHeaderSub);
            pnlHeader.Controls.Add(headerFlow);

            // ==================== 2. Footer Panel ====================
            var pnlFooter = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = (int)(60 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(20 * scale), (int)(13 * scale), (int)(20 * scale), (int)(13 * scale))
            };
            pnlFooter.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawLine(p, 0, 0, pnlFooter.Width, 0);
            };

            _btnConnect = new Button
            {
                Text = "Connect",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(104 * scale), (int)(34 * scale)),
                Padding = new Padding((int)(18 * scale), (int)(6 * scale), (int)(18 * scale), (int)(6 * scale)),
                Margin = new Padding((int)(8 * scale), 0, 0, 0),
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnConnect.FlatAppearance.BorderSize = 0;
            _btnConnect.FlatAppearance.MouseOverBackColor = Color.FromArgb(29, 78, 216);
            _btnConnect.Click += (s, e) => TrySubmit();

            _btnCancel = new Button
            {
                Text = "Cancel",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(88 * scale), (int)(34 * scale)),
                Padding = new Padding((int)(14 * scale), (int)(6 * scale), (int)(14 * scale), (int)(6 * scale)),
                Margin = Padding.Empty,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(51, 65, 85),
                FlatStyle = FlatStyle.Flat,
                DialogResult = DialogResult.Cancel,
                Cursor = Cursors.Hand
            };
            _btnCancel.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnCancel.FlatAppearance.BorderSize = 1;
            _btnCancel.FlatAppearance.MouseOverBackColor = Color.FromArgb(248, 250, 252);

            var pnlFooterRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            pnlFooterRight.Controls.Add(_btnConnect);
            pnlFooterRight.Controls.Add(_btnCancel);
            pnlFooter.Controls.Add(pnlFooterRight);

            // ==================== 3. Body Content ====================
            var pnlBody = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                Padding = new Padding(bodyPadX, bodyPadY, bodyPadX, bodyPadY)
            };

            var flow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };

            var savedIps = _daemon.ConfigService.Settings.CustomDevices ?? new List<string>();

            // ------------------ Card 1: IP Input ------------------
            var cardInput = CreateCard(cardWidth, cardPad, scale, bottomMargin: savedIps.Count > 0 ? (int)(12 * scale) : 0);

            var lblInputTitle = new Label
            {
                Text = "Local IP Address & Port",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(4 * scale))
            };

            var lblInputHelp = new Label
            {
                Text = "Find it in Settings -> Wi-Fi Details or About Phone (e.g. 192.168.1.50, port 1716). You can also paste IP:Port directly into the IP field.",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                MaximumSize = new Size(cardInnerWidth, 0),
                Margin = new Padding(0, 0, 0, (int)(10 * scale))
            };

            int defaultPort = _daemon.ConfigService.Settings.TcpPort > 0 ? _daemon.ConfigService.Settings.TcpPort : 1716;

            var tblEndpoint = new TableLayoutPanel
            {
                Width = cardInnerWidth,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 2,
                Margin = new Padding(0, 0, 0, (int)(4 * scale)),
                Padding = Padding.Empty
            };
            tblEndpoint.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            tblEndpoint.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, (int)(96 * scale)));

            var lblColIp = new Label
            {
                Text = "IP Address",
                Font = new Font("Segoe UI", 8.25F, FontStyle.Bold),
                ForeColor = Color.FromArgb(71, 85, 105),
                AutoSize = true,
                Margin = new Padding(0, 0, (int)(8 * scale), (int)(3 * scale))
            };
            var lblColPort = new Label
            {
                Text = "Port",
                Font = new Font("Segoe UI", 8.25F, FontStyle.Bold),
                ForeColor = Color.FromArgb(71, 85, 105),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(3 * scale))
            };

            _txtIp = new TextBox
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 10F, FontStyle.Regular),
                PlaceholderText = "e.g. 192.168.1.50",
                Margin = new Padding(0, 0, (int)(8 * scale), 0)
            };

            _numPort = new NumericUpDown
            {
                Dock = DockStyle.Fill,
                Minimum = 1,
                Maximum = 65535,
                Value = Math.Clamp(defaultPort, 1, 65535),
                Font = new Font("Segoe UI", 10F, FontStyle.Regular),
                Margin = Padding.Empty
            };

            if (savedIps.Count > 0)
            {
                string lastEntry = savedIps[savedIps.Count - 1];
                if (ConfigService.TryParseCustomEndpoint(lastEntry, defaultPort, out var lastIp, out int lastPort))
                {
                    _txtIp.Text = lastIp.ToString();
                    _numPort.Value = Math.Clamp(lastPort, 1, 65535);
                }
                else
                {
                    _txtIp.Text = lastEntry;
                }
                _txtIp.SelectAll();
            }

            tblEndpoint.Controls.Add(lblColIp, 0, 0);
            tblEndpoint.Controls.Add(lblColPort, 1, 0);
            tblEndpoint.Controls.Add(_txtIp, 0, 1);
            tblEndpoint.Controls.Add(_numPort, 1, 1);

            _lblError = new Label
            {
                Text = string.Empty,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                ForeColor = Color.FromArgb(220, 38, 38),
                AutoSize = true,
                MaximumSize = new Size(cardInnerWidth, 0),
                Visible = false,
                Margin = new Padding(0, (int)(4 * scale), 0, 0)
            };

            _txtIp.TextChanged += (s, e) =>
            {
                if (_lblError.Visible)
                {
                    _lblError.Visible = false;
                    _lblError.Text = string.Empty;
                }
            };

            cardInput.Controls.Add(lblInputTitle);
            cardInput.Controls.Add(lblInputHelp);
            cardInput.Controls.Add(tblEndpoint);
            cardInput.Controls.Add(_lblError);
            flow.Controls.Add(cardInput);

            // ------------------ Card 2: Remembered Custom IPs ------------------
            if (savedIps.Count > 0)
            {
                var cardSaved = CreateCard(cardWidth, cardPad, scale, bottomMargin: 0);

                var lblSavedTitle = new Label
                {
                    Text = "Remembered Custom IPs",
                    Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(15, 23, 42),
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, (int)(2 * scale))
                };

                var lblSavedSub = new Label
                {
                    Text = "Click to fill, double-click to connect",
                    Font = new Font("Segoe UI", 8.25F, FontStyle.Regular),
                    ForeColor = Color.FromArgb(100, 116, 139),
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, (int)(8 * scale))
                };

                _lstSaved = new ListBox
                {
                    Width = cardInnerWidth,
                    Height = (int)(104 * scale),
                    Font = new Font("Consolas", 9.5F, FontStyle.Regular),
                    IntegralHeight = false,
                    BorderStyle = BorderStyle.FixedSingle,
                    Margin = new Padding(0, 0, 0, (int)(10 * scale))
                };
                foreach (var ip in savedIps)
                {
                    _lstSaved.Items.Add(ip);
                }

                var rowActions = new FlowLayoutPanel
                {
                    Width = cardInnerWidth,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.RightToLeft,
                    WrapContents = false,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };

                _btnRemoveSaved = new Button
                {
                    Text = "Remove Selected",
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 8.75F, FontStyle.Regular),
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    MinimumSize = new Size((int)(124 * scale), (int)(32 * scale)),
                    Padding = new Padding((int)(12 * scale), (int)(4 * scale), (int)(12 * scale), (int)(4 * scale)),
                    Margin = Padding.Empty,
                    BackColor = Color.FromArgb(248, 250, 252),
                    ForeColor = Color.FromArgb(71, 85, 105),
                    FlatStyle = FlatStyle.Flat,
                    Enabled = false,
                    Cursor = Cursors.Hand
                };
                _btnRemoveSaved.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
                _btnRemoveSaved.FlatAppearance.BorderSize = 1;
                _btnRemoveSaved.FlatAppearance.MouseOverBackColor = Color.FromArgb(254, 242, 242);

                void RemoveSelectedSavedIp()
                {
                    if (_lstSaved?.SelectedItem is string sel)
                    {
                        _daemon.ConfigService.RemoveCustomDeviceIp(sel);
                        _lstSaved.Items.Remove(sel);
                        if (_btnRemoveSaved != null)
                        {
                            _btnRemoveSaved.Enabled = _lstSaved.SelectedIndex >= 0;
                        }
                    }
                }

                _btnRemoveSaved.Click += (s, e) => RemoveSelectedSavedIp();

                _lstSaved.SelectedIndexChanged += (s, e) =>
                {
                    if (_btnRemoveSaved != null)
                    {
                        _btnRemoveSaved.Enabled = _lstSaved.SelectedIndex >= 0;
                    }
                    if (_lstSaved.SelectedItem is string sel)
                    {
                        if (ConfigService.TryParseCustomEndpoint(sel, defaultPort, out var selIp, out int selPort))
                        {
                            _txtIp.Text = selIp.ToString();
                            _numPort.Value = Math.Clamp(selPort, 1, 65535);
                        }
                        else
                        {
                            _txtIp.Text = sel;
                        }
                    }
                };

                _lstSaved.DoubleClick += (s, e) =>
                {
                    if (_lstSaved.SelectedItem is string sel)
                    {
                        if (ConfigService.TryParseCustomEndpoint(sel, defaultPort, out var selIp, out int selPort))
                        {
                            _txtIp.Text = selIp.ToString();
                            _numPort.Value = Math.Clamp(selPort, 1, 65535);
                        }
                        else
                        {
                            _txtIp.Text = sel;
                        }
                        TrySubmit();
                    }
                };

                _lstSaved.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.Delete)
                    {
                        e.SuppressKeyPress = true;
                        RemoveSelectedSavedIp();
                    }
                };

                rowActions.Controls.Add(_btnRemoveSaved);

                cardSaved.Controls.Add(lblSavedTitle);
                cardSaved.Controls.Add(lblSavedSub);
                cardSaved.Controls.Add(_lstSaved);
                cardSaved.Controls.Add(rowActions);
                flow.Controls.Add(cardSaved);
            }

            pnlBody.Controls.Add(flow);

            this.Controls.Add(pnlBody);
            this.Controls.Add(pnlFooter);
            this.Controls.Add(pnlHeader);

            this.AcceptButton = _btnConnect;
            this.CancelButton = _btnCancel;

            // Compute clean dynamic client size so all text and buttons fit without clipping at any DPI
            int clientWidth = cardWidth + (bodyPadX * 2);
            Size bodyPref = flow.GetPreferredSize(new Size(cardWidth, 0));
            int desiredHeight = pnlHeader.Height + bodyPadY + bodyPref.Height + bodyPadY + pnlFooter.Height;

            var screen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen ?? Screen.AllScreens.FirstOrDefault();
            int maxClientH = screen != null ? Math.Max(300, screen.WorkingArea.Height - 80) : 760;
            this.ClientSize = new Size(clientWidth, Math.Min(desiredHeight, maxClientH));

            this.Shown += (s, e) =>
            {
                _txtIp.Focus();
                _txtIp.SelectAll();
            };
        }

        private void TrySubmit()
        {
            string rawIp = _txtIp.Text.Trim();
            int selectedPort = (int)_numPort.Value;
            string candidate = rawIp.Contains(':') ? rawIp : $"{rawIp}:{selectedPort}";

            if (!ConfigService.TryParseCustomEndpoint(candidate, selectedPort, out var parsedIp, out int parsedPort))
            {
                _lblError.Text = "Please enter a valid IPv4 address and port (e.g. 192.168.1.50 and port 1716).";
                _lblError.Visible = true;
                _txtIp.Focus();
                _txtIp.SelectAll();
                return;
            }

            SelectedEndpoint = $"{parsedIp}:{parsedPort}";
            this.DialogResult = DialogResult.OK;
            this.Close();
        }

        private static FlowLayoutPanel CreateCard(int width, int pad, float scale, int bottomMargin)
        {
            var card = new FlowLayoutPanel
            {
                Width = width,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.White,
                Padding = new Padding(pad),
                Margin = new Padding(0, 0, 0, bottomMargin)
            };

            card.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawRectangle(p, 0, 0, card.Width - 1, card.Height - 1);
            };

            return card;
        }

        private void LoadAppIcon()
        {
            try
            {
                using var stream = typeof(AddByIpDialog).Assembly.GetManifestResourceStream("KerkenezConnect.KerkenezDev.ico");
                if (stream != null)
                {
                    this.Icon = new Icon(stream);
                    return;
                }
                if (File.Exists("KerkenezDev.ico"))
                {
                    this.Icon = new Icon("KerkenezDev.ico");
                    return;
                }
            }
            catch { }
            this.Icon = SystemIcons.Application;
        }
    }
}
