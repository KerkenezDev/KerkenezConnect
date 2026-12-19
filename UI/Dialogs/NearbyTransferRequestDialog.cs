using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Dialogs
{
    /// <summary>
    /// Modal dialog handling both:
    ///   1) Incoming Nearby Share transfer approvals (with optional 4-digit Quick Share PIN display)
    ///   2) Outbound LocalSend v2 remote PIN entry (on HTTP 401 Unauthorized)
    /// Sends responses synchronously over IPC so standalone modal processes deliver before exiting.
    /// </summary>
    public sealed class NearbyTransferRequestDialog : Form
    {
        private readonly NearbyTransferDto _transfer;
        private readonly bool _isPinEntryMode;
        private bool _isAnswered;

        private TextBox? _txtPin;
        private Button _btnAccept = null!;
        private Button _btnDecline = null!;

        public NearbyTransferRequestDialog(NearbyTransferDto transfer)
        {
            _transfer = transfer ?? throw new ArgumentNullException(nameof(transfer));
            _isPinEntryMode = transfer.Direction == NearbyTransferDirection.Send && transfer.RequiresPinInput;

            this.AutoScaleMode = AutoScaleMode.Dpi;
            this.Text = _isPinEntryMode ? "Kerkenez Connect - PIN Required" : "Kerkenez Connect - Incoming Transfer";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.TopMost = true;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);

            LoadAppIcon();
            InitializeUi();
        }

        private void InitializeUi()
        {
            string protocolLabel = GetProtocolDisplayName(_transfer.ProtocolId);
            bool hasVerificationPin = !_isPinEntryMode && !string.IsNullOrWhiteSpace(_transfer.VerificationPin);
            bool hasTextPreview = !_isPinEntryMode && !string.IsNullOrWhiteSpace(_transfer.TextPreview) && _transfer.FileNames.Count <= 1;

            int dialogHeight = _isPinEntryMode ? 285 : (hasVerificationPin ? 445 : 345);
            this.ClientSize = new Size(460, dialogHeight);

            var mainPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(24, 18, 24, 18),
                BackColor = Color.FromArgb(248, 249, 250)
            };

            var lblBadge = new Label
            {
                Text = _isPinEntryMode ? "🔐  PIN REQUIRED" : "📡  INCOMING NEARBY TRANSFER",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 102, 204),
                Location = new Point(24, 16),
                AutoSize = true
            };
            mainPanel.Controls.Add(lblBadge);

            string peerName = string.IsNullOrWhiteSpace(_transfer.PeerName) ? "Nearby Device" : _transfer.PeerName;
            var lblPeer = new Label
            {
                Text = peerName,
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                Location = new Point(24, 38),
                Size = new Size(412, 28),
                AutoEllipsis = true
            };
            mainPanel.Controls.Add(lblPeer);

            var lblSubtitle = new Label
            {
                Text = _isPinEntryMode
                    ? $"Protocol: {protocolLabel}  •  Recipient requires a PIN to accept files"
                    : $"Protocol: {protocolLabel}  •  {(hasTextPreview ? "Shared text / link" : BuildSummaryHeader())}",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point(24, 67),
                Size = new Size(412, 20),
                AutoEllipsis = true
            };
            mainPanel.Controls.Add(lblSubtitle);

            int nextY = 98;

            if (_isPinEntryMode)
            {
                var pnlPinInput = CreateCard(24, nextY, 412, 105);
                var lblPrompt = new Label
                {
                    Text = "Enter the PIN shown on the recipient device:",
                    Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(50, 54, 62),
                    Location = new Point(16, 16),
                    AutoSize = true
                };
                _txtPin = new TextBox
                {
                    Location = new Point(16, 44),
                    Width = 380,
                    Font = new Font("Consolas", 13F, FontStyle.Bold),
                    UseSystemPasswordChar = false
                };
                pnlPinInput.Controls.Add(lblPrompt);
                pnlPinInput.Controls.Add(_txtPin);

                if (!string.IsNullOrWhiteSpace(_transfer.ErrorMessage))
                {
                    var lblErr = new Label
                    {
                        Text = _transfer.ErrorMessage,
                        Font = new Font("Segoe UI", 8.25F),
                        ForeColor = Color.FromArgb(185, 28, 28),
                        Location = new Point(16, 78),
                        Size = new Size(380, 18),
                        AutoEllipsis = true
                    };
                    pnlPinInput.Controls.Add(lblErr);
                }

                mainPanel.Controls.Add(pnlPinInput);
                nextY += 120;
            }
            else
            {
                var pnlSummary = CreateCard(24, nextY, 412, 140);
                var lblCardTitle = new Label
                {
                    Text = hasTextPreview ? "TEXT / LINK PREVIEW" : "FILES TO RECEIVE",
                    Font = new Font("Segoe UI", 8F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(148, 163, 184),
                    Location = new Point(14, 10),
                    AutoSize = true
                };
                pnlSummary.Controls.Add(lblCardTitle);

                string contentText;
                if (hasTextPreview)
                {
                    contentText = _transfer.TextPreview ?? string.Empty;
                }
                else
                {
                    var shown = _transfer.FileNames.Take(8).ToList();
                    int extra = _transfer.FileNames.Count - shown.Count;
                    if (extra > 0)
                    {
                        shown.Add($"+{extra} more item{(extra == 1 ? "" : "s")}");
                    }
                    contentText = string.Join(Environment.NewLine, shown);
                }

                var txtPreview = new TextBox
                {
                    Location = new Point(14, 30),
                    Size = new Size(384, 96),
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    BorderStyle = BorderStyle.FixedSingle,
                    BackColor = Color.FromArgb(248, 249, 250),
                    ForeColor = Color.FromArgb(30, 41, 59),
                    Font = new Font("Segoe UI", 9F),
                    Text = contentText
                };
                pnlSummary.Controls.Add(txtPreview);
                mainPanel.Controls.Add(pnlSummary);
                nextY += 154;

                if (hasVerificationPin)
                {
                    var pnlVerify = CreateCard(24, nextY, 412, 98);
                    var lblVerifyTitle = new Label
                    {
                        Text = "VERIFICATION PIN",
                        Font = new Font("Segoe UI", 8F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(148, 163, 184),
                        Location = new Point(0, 10),
                        Size = new Size(412, 16),
                        TextAlign = ContentAlignment.MiddleCenter
                    };
                    var lblVerifyPin = new Label
                    {
                        Text = _transfer.VerificationPin,
                        Font = new Font("Consolas", 20F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(15, 23, 42),
                        Location = new Point(0, 28),
                        Size = new Size(412, 38),
                        TextAlign = ContentAlignment.MiddleCenter
                    };
                    var lblVerifyHelp = new Label
                    {
                        Text = "Verify this 4-digit PIN matches the sender's device before accepting.",
                        Font = new Font("Segoe UI", 8F),
                        ForeColor = Color.FromArgb(100, 116, 139),
                        Location = new Point(12, 69),
                        Size = new Size(388, 18),
                        TextAlign = ContentAlignment.MiddleCenter
                    };
                    pnlVerify.Controls.Add(lblVerifyTitle);
                    pnlVerify.Controls.Add(lblVerifyPin);
                    pnlVerify.Controls.Add(lblVerifyHelp);
                    mainPanel.Controls.Add(pnlVerify);
                    nextY += 112;
                }
            }

            _btnDecline = new Button
            {
                Text = _isPinEntryMode ? "Cancel" : "✕  Decline",
                Location = new Point(182, nextY + 12),
                Size = new Size(106, 36),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(220, 38, 38),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnDecline.FlatAppearance.BorderColor = Color.FromArgb(239, 68, 68);
            _btnDecline.Click += (s, e) => SubmitResponse(accept: false, pin: null);

            _btnAccept = new Button
            {
                Text = _isPinEntryMode ? "Submit PIN" : "✓  Accept",
                Location = new Point(298, nextY + 12),
                Size = new Size(138, 36),
                BackColor = Color.FromArgb(0, 102, 204),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnAccept.FlatAppearance.BorderSize = 0;
            _btnAccept.Click += (s, e) =>
            {
                if (_isPinEntryMode)
                {
                    string pin = _txtPin?.Text.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(pin))
                    {
                        MessageBox.Show(this, "Please enter a PIN.", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        _txtPin?.Focus();
                        return;
                    }
                    SubmitResponse(accept: true, pin: pin);
                }
                else
                {
                    SubmitResponse(accept: true, pin: null);
                }
            };

            mainPanel.Controls.Add(_btnDecline);
            mainPanel.Controls.Add(_btnAccept);
            this.Controls.Add(mainPanel);

            this.AcceptButton = _btnAccept;
            this.CancelButton = _btnDecline;

            this.FormClosing += (s, e) =>
            {
                if (!_isAnswered)
                {
                    _isAnswered = true;
                    DaemonIpcService.SendCommandSync(new DaemonIpcCommand
                    {
                        Command = "nearby_respond_transfer",
                        ExtraId = _transfer.TransferId,
                        Accepted = false
                    }, 1000);
                }
            };

            if (_isPinEntryMode && _txtPin != null)
            {
                this.Shown += (s, e) => _txtPin.Focus();
            }
        }

        private void SubmitResponse(bool accept, string? pin)
        {
            if (_isAnswered) return;
            _isAnswered = true;
            _btnAccept.Enabled = false;
            _btnDecline.Enabled = false;

            DaemonIpcService.SendCommandSync(new DaemonIpcCommand
            {
                Command = "nearby_respond_transfer",
                ExtraId = _transfer.TransferId,
                Accepted = accept,
                Pin = pin
            }, 1000);

            this.DialogResult = accept ? DialogResult.OK : DialogResult.Cancel;
            this.Close();
        }

        private string BuildSummaryHeader()
        {
            int count = _transfer.FileNames.Count;
            string itemWord = count == 1 ? "item" : "items";
            return _transfer.TotalBytes > 0
                ? $"{count} {itemWord} • {FormatSize(_transfer.TotalBytes)}"
                : $"{count} {itemWord}";
        }

        private static Panel CreateCard(int x, int y, int width, int height)
        {
            var pnl = new Panel
            {
                Location = new Point(x, y),
                Size = new Size(width, height),
                BackColor = Color.White
            };
            pnl.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawRectangle(pen, 0, 0, pnl.Width - 1, pnl.Height - 1);
            };
            return pnl;
        }

        private static string GetProtocolDisplayName(string protocolId)
        {
            return (protocolId ?? string.Empty).ToLowerInvariant() switch
            {
                "quickshare" => "Quick Share",
                "localsend" => "LocalSend",
                _ => string.IsNullOrWhiteSpace(protocolId) ? "Nearby Share" : protocolId
            };
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.1} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024.0):0.1} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:0.1} KB";
            return $"{Math.Max(0, bytes)} B";
        }

        private void LoadAppIcon()
        {
            try
            {
                using var stream = typeof(NearbyTransferRequestDialog).Assembly.GetManifestResourceStream("KerkenezConnect.app.ico");
                if (stream != null)
                {
                    this.Icon = new Icon(stream);
                    return;
                }
                if (File.Exists("app.ico"))
                {
                    this.Icon = new Icon("app.ico");
                    return;
                }
            }
            catch { }
            this.Icon = SystemIcons.Information;
        }
    }
}
