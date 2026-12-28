using System;
using System.Drawing;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Dialogs
{
    public sealed class RclonePairDialog : Form
    {
        private readonly ConnectDaemonService _daemon;
        private readonly RclonePendingPairRequestDto? _pending;
        private readonly Action<DaemonIpcCommand> _sendCommand;
        private readonly string? _prefillIp;
        private readonly int _prefillPort;
        private Label? _lblHostPin;
        private TextBox? _txtIp;
        private NumericUpDown? _numPort;
        private TextBox? _txtPin;
        private bool _disposed;

        public RclonePairDialog(
            ConnectDaemonService daemon,
            RclonePendingPairRequestDto? pending = null,
            string? prefillIp = null,
            int prefillPort = RcloneProtocolConstants.DefaultControlPort,
            Action<DaemonIpcCommand>? sendCommand = null)
        {
            _daemon = daemon;
            _pending = pending;
            _prefillIp = prefillIp;
            _prefillPort = prefillPort > 0 ? prefillPort : RcloneProtocolConstants.DefaultControlPort;
            _sendCommand = sendCommand ?? DaemonIpcService.SendCommand;

            this.Text = _pending != null ? "LAN Share Pairing Request" : "Pair Windows PC (krcl/1)";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.StartPosition = FormStartPosition.CenterParent;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.ClientSize = new Size(440, _pending != null ? 275 : 365);

            BuildContent();

            if (_pending == null)
            {
                _sendCommand(new DaemonIpcCommand { Command = "rclone_pair_start" });
            }

            EventBus.Subscribe<RcloneStateUpdatedEvent>(OnRcloneStateUpdated);
        }

        private void BuildContent()
        {
            this.Controls.Clear();
            var root = new Panel { Dock = DockStyle.Fill, Padding = new Padding(22) };
            this.Controls.Add(root);

            if (_pending != null)
            {
                var lblTitle = new Label
                {
                    Text = "LAN Share Pairing Request",
                    Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(25, 28, 34),
                    AutoSize = true,
                    Location = new Point(22, 18)
                };
                var lblDesc = new Label
                {
                    Text = $"{_pending.DeviceName} wants to pair over krcl/1 mTLS. Verify the 6-digit PIN and certificate fingerprint before accepting.",
                    ForeColor = Color.FromArgb(70, 76, 86),
                    Location = new Point(22, 50),
                    Size = new Size(396, 40)
                };
                var lblPin = new Label
                {
                    Text = _pending.VerificationCode,
                    Font = new Font("Consolas", 22F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(0, 102, 204),
                    AutoSize = true,
                    Location = new Point(22, 98)
                };
                var lblFp = new Label
                {
                    Text = $"SHA-256: {_pending.CertFingerprintSha256}",
                    Font = new Font("Consolas", 7.5F),
                    ForeColor = Color.FromArgb(100, 108, 120),
                    Location = new Point(22, 145),
                    Size = new Size(396, 36)
                };

                var btnAccept = CreatePrimaryButton("Accept & Pair", new Point(22, 212), 190);
                btnAccept.Click += (s, e) =>
                {
                    _sendCommand(new DaemonIpcCommand { Command = "rclone_pair_respond", Accepted = true });
                    this.DialogResult = DialogResult.OK;
                    this.Close();
                };

                var btnDecline = CreateSecondaryButton("Decline", new Point(226, 212), 190);
                btnDecline.Click += (s, e) =>
                {
                    _sendCommand(new DaemonIpcCommand { Command = "rclone_pair_respond", Accepted = false });
                    this.DialogResult = DialogResult.Cancel;
                    this.Close();
                };

                root.Controls.AddRange(new Control[] { lblTitle, lblDesc, lblPin, lblFp, btnAccept, btnDecline });
                return;
            }

            var title = new Label
            {
                Text = "Pair Windows PC",
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                Location = new Point(22, 16)
            };
            var sub = new Label
            {
                Text = "Share this PC's 6-digit PIN with another PC, or enter the other PC's IP and PIN below to pair.",
                ForeColor = Color.FromArgb(85, 92, 102),
                Location = new Point(22, 46),
                Size = new Size(396, 34)
            };

            var pinBox = new Panel
            {
                Location = new Point(22, 86),
                Size = new Size(396, 72),
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            var lblHostPinTitle = new Label
            {
                Text = "THIS PC'S PAIRING PIN (2 MIN LEASE)",
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(110, 118, 128),
                AutoSize = true,
                Location = new Point(12, 8)
            };
            _lblHostPin = new Label
            {
                Text = _daemon.RcloneDaemonManager.GetRuntimeSummary()?.ActivePairingPin ?? "------",
                Font = new Font("Consolas", 20F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 102, 204),
                AutoSize = true,
                Location = new Point(12, 28)
            };
            var btnRefreshPin = CreateSecondaryButton("New PIN", new Point(292, 22), 88);
            btnRefreshPin.Height = 32;
            btnRefreshPin.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_pair_start" });
            pinBox.Controls.AddRange(new Control[] { lblHostPinTitle, _lblHostPin, btnRefreshPin });

            var lblOr = new Label
            {
                Text = "OR CONNECT TO A PEER PC",
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(110, 118, 128),
                AutoSize = true,
                Location = new Point(22, 174)
            };

            var lblIp = new Label { Text = "Peer IP Address", AutoSize = true, Location = new Point(22, 198) };
            _txtIp = new TextBox { Text = _prefillIp ?? "", Location = new Point(22, 218), Width = 282 };

            var lblPort = new Label { Text = "Port", AutoSize = true, Location = new Point(316, 198) };
            _numPort = new NumericUpDown
            {
                Minimum = 1,
                Maximum = 65535,
                Value = _prefillPort,
                Location = new Point(316, 218),
                Width = 102
            };

            var lblEnterPin = new Label { Text = "6-Digit PIN from Peer PC", AutoSize = true, Location = new Point(22, 250) };
            _txtPin = new TextBox { MaxLength = 6, Location = new Point(22, 270), Width = 180, Font = new Font("Consolas", 11F) };

            var btnConnect = CreatePrimaryButton("Connect & Pair", new Point(22, 310), 190);
            btnConnect.Click += (s, e) =>
            {
                string ip = _txtIp.Text.Trim();
                string pin = _txtPin.Text.Trim();
                if (string.IsNullOrEmpty(ip) || pin.Length != 6)
                {
                    MessageBox.Show(this, "Enter a valid IP address and 6-digit PIN.", "Pairing", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                _sendCommand(new DaemonIpcCommand
                {
                    Command = "rclone_pair_connect",
                    TargetIp = ip,
                    TargetPort = (int)_numPort.Value,
                    Pin = pin
                });
                this.DialogResult = DialogResult.OK;
                this.Close();
            };

            var btnClose = CreateSecondaryButton("Close", new Point(226, 310), 190);
            btnClose.Click += (s, e) => this.Close();

            root.Controls.AddRange(new Control[]
            {
                title, sub, pinBox, lblOr, lblIp, _txtIp, lblPort, _numPort, lblEnterPin, _txtPin, btnConnect, btnClose
            });
        }

        private void OnRcloneStateUpdated(RcloneStateUpdatedEvent _)
        {
            if (_disposed || this.IsDisposed || _lblHostPin == null) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(() => OnRcloneStateUpdated(_))); } catch { }
                return;
            }

            string? pin = _daemon.RcloneDaemonManager.GetRuntimeSummary()?.ActivePairingPin;
            if (!string.IsNullOrWhiteSpace(pin))
            {
                _lblHostPin.Text = pin;
            }
        }

        private static Button CreatePrimaryButton(string text, Point loc, int width)
        {
            var btn = new Button
            {
                Text = text,
                Location = loc,
                Size = new Size(width, 36),
                BackColor = Color.FromArgb(0, 120, 215),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 0;
            return btn;
        }

        private static Button CreateSecondaryButton(string text, Point loc, int width)
        {
            var btn = new Button
            {
                Text = text,
                Location = loc,
                Size = new Size(width, 36),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(50, 56, 66),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(208, 215, 222);
            return btn;
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    EventBus.Unsubscribe<RcloneStateUpdatedEvent>(OnRcloneStateUpdated);
                }
            }
            base.Dispose(disposing);
        }
    }
}
