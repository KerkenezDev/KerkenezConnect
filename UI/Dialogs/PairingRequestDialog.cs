using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using KerkenezConnect.Network;

namespace KerkenezConnect.UI.Dialogs
{
    public class PairingRequestDialog : Form
    {
        private readonly DeviceSession _session;
        private readonly System.Windows.Forms.Timer _countdownTimer;
        private int _secondsRemaining = 30;
        private bool _isAnswered = false;

        private Label _lblCountdown = null!;
        private Button _btnAccept = null!;
        private Button _btnReject = null!;

        public PairingRequestDialog(DeviceSession session, string deviceName, string deviceType, string verificationKey)
        {
            _session = session;
            _countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };

            this.Text = "Kerkenez Connect - Pairing Request";
            this.Size = new Size(460, 350);
            this.MinimumSize = new Size(460, 350);
            this.MaximumSize = new Size(460, 350);
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.TopMost = true;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);

            LoadAppIcon();

            var mainPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(24, 20, 24, 20),
                BackColor = Color.FromArgb(248, 249, 250)
            };

            // Badge header
            var lblBadge = new Label
            {
                Text = "🔒  INCOMING PAIRING REQUEST",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 102, 204),
                Location = new Point(24, 18),
                AutoSize = true
            };
            mainPanel.Controls.Add(lblBadge);

            // Device Name
            string typeIcon = string.Equals(deviceType, "tablet", StringComparison.OrdinalIgnoreCase) ? "📱" :
                              string.Equals(deviceType, "laptop", StringComparison.OrdinalIgnoreCase) ? "💻" : "📱";
            var lblDevice = new Label
            {
                Text = $"{typeIcon}  {deviceName}",
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                Location = new Point(24, 40),
                AutoSize = true
            };
            mainPanel.Controls.Add(lblDevice);

            var lblSubtitle = new Label
            {
                Text = $"Device Type: {deviceType}  •  mTLS Encrypted Channel",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point(24, 68),
                AutoSize = true
            };
            mainPanel.Controls.Add(lblSubtitle);

            // Verification Key Panel Card
            var pnlKey = new Panel
            {
                Location = new Point(24, 98),
                Size = new Size(396, 110),
                BackColor = Color.White
            };
            pnlKey.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawRectangle(pen, 0, 0, pnlKey.Width - 1, pnlKey.Height - 1);
            };

            var lblKeyTitle = new Label
            {
                Text = "VERIFICATION KEY",
                Font = new Font("Segoe UI", 8F, FontStyle.Bold),
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(0, 12),
                Size = new Size(396, 16),
                TextAlign = ContentAlignment.MiddleCenter
            };

            var lblKey = new Label
            {
                Text = verificationKey,
                Font = new Font("Consolas", 20F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                Location = new Point(0, 32),
                Size = new Size(396, 38),
                TextAlign = ContentAlignment.MiddleCenter
            };

            var lblKeyHelp = new Label
            {
                Text = "Make sure this key matches the one displayed on your device.",
                Font = new Font("Segoe UI", 8F),
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point(0, 75),
                Size = new Size(396, 20),
                TextAlign = ContentAlignment.MiddleCenter
            };

            pnlKey.Controls.Add(lblKeyTitle);
            pnlKey.Controls.Add(lblKey);
            pnlKey.Controls.Add(lblKeyHelp);
            mainPanel.Controls.Add(pnlKey);

            // Countdown timer label
            _lblCountdown = new Label
            {
                Text = $"⏱️ Auto-rejects in {_secondsRemaining}s",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(217, 119, 6),
                Location = new Point(24, 222),
                AutoSize = true
            };
            mainPanel.Controls.Add(_lblCountdown);

            // Action Buttons
            _btnAccept = new Button
            {
                Text = "✓  Accept Pairing",
                Location = new Point(270, 256),
                Size = new Size(150, 36),
                BackColor = Color.FromArgb(0, 102, 204),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            if (_btnAccept.FlatAppearance != null)
            {
                _btnAccept.FlatAppearance.BorderSize = 0;
            }
            _btnAccept.Click += async (s, e) =>
            {
                if (_isAnswered) return;
                _isAnswered = true;
                _countdownTimer.Stop();
                _btnAccept.Enabled = false;
                _btnReject.Enabled = false;
                await _session.AcceptPairingAsync();
                this.DialogResult = DialogResult.OK;
                this.Close();
            };

            _btnReject = new Button
            {
                Text = "✕  Reject",
                Location = new Point(160, 256),
                Size = new Size(100, 36),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(220, 38, 38),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            if (_btnReject.FlatAppearance != null)
            {
                _btnReject.FlatAppearance.BorderColor = Color.FromArgb(239, 68, 68);
            }
            _btnReject.Click += async (s, e) =>
            {
                if (_isAnswered) return;
                _isAnswered = true;
                _countdownTimer.Stop();
                _btnAccept.Enabled = false;
                _btnReject.Enabled = false;
                await _session.RejectPairingAsync();
                this.DialogResult = DialogResult.Cancel;
                this.Close();
            };

            mainPanel.Controls.Add(_btnAccept);
            mainPanel.Controls.Add(_btnReject);
            this.Controls.Add(mainPanel);

            // Setup timer
            _countdownTimer.Tick += (s, e) =>
            {
                _secondsRemaining--;
                if (_secondsRemaining > 0)
                {
                    _lblCountdown.Text = $"⏱️ Auto-rejects in {_secondsRemaining}s";
                }
                else
                {
                    _countdownTimer.Stop();
                    if (!_isAnswered)
                    {
                        _isAnswered = true;
                        _ = _session.RejectPairingAsync();
                        this.DialogResult = DialogResult.Cancel;
                        this.Close();
                    }
                }
            };
            _countdownTimer.Start();

            this.FormClosing += (s, e) =>
            {
                _countdownTimer.Stop();
                if (!_isAnswered)
                {
                    _isAnswered = true;
                    _ = _session.RejectPairingAsync();
                }
            };
        }

        private void LoadAppIcon()
        {
            try
            {
                using var stream = typeof(PairingRequestDialog).Assembly.GetManifestResourceStream("KerkenezConnect.KerkenezDev.ico");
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
            this.Icon = SystemIcons.Shield;
        }
    }
}
