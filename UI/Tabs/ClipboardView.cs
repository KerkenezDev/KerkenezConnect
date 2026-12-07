using System;
using System.Drawing;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Tabs
{
    public class ClipboardView : UserControl
    {
        private readonly ConnectDaemonService _daemon;
        private ListBox _lstHistory = null!;
        private Button _btnSendNow = null!;
        private Label _lblStatus = null!;

        public ClipboardView(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            InitializeComponent();
            EventBus.Subscribe<ClipboardReceivedEvent>(OnClipboardReceived);
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.Padding = new Padding(20);

            var lblTitle = new Label
            {
                Text = "Clipboard Synchronization",
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(50, 54, 62),
                AutoSize = true,
                Location = new Point(20, 15)
            };

            _lblStatus = new Label
            {
                Text = _daemon.ConfigService.Settings.EnableClipboardSync
                    ? "Status: Synchronizing bidirectional clipboard changes in real time (Echo loop suppression active)."
                    : "Status: Clipboard synchronization is currently disabled in Settings.",
                ForeColor = _daemon.ConfigService.Settings.EnableClipboardSync ? Color.FromArgb(0, 130, 50) : Color.FromArgb(160, 60, 60),
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                AutoSize = true,
                Location = new Point(20, 48)
            };

            _btnSendNow = new Button
            {
                Text = "📋  Send Current Windows Clipboard to Phone",
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Size = new Size(310, 36),
                Location = new Point(20, 80),
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnSendNow.FlatAppearance.BorderColor = Color.FromArgb(218, 222, 228);
            _btnSendNow.Click += async (s, e) =>
            {
                await _daemon.ClipboardPlugin.BroadcastLocalClipboardAsync();
                AddHistoryEntry("Sent to phone: (Current Windows Clipboard)");
            };

            var lblHistoryTitle = new Label
            {
                Text = "Recent Synchronizations:",
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(70, 75, 85),
                Location = new Point(20, 130),
                AutoSize = true
            };

            _lstHistory = new ListBox
            {
                Location = new Point(20, 155),
                Size = new Size(this.Width - 40, this.Height - 175),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9F),
                BackColor = Color.White
            };

            this.Controls.Add(lblTitle);
            this.Controls.Add(_lblStatus);
            this.Controls.Add(_btnSendNow);
            this.Controls.Add(lblHistoryTitle);
            this.Controls.Add(_lstHistory);
        }

        private void OnClipboardReceived(ClipboardReceivedEvent e)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(() => OnClipboardReceived(e)));
                return;
            }

            string snippet = e.Content.Length > 80 ? e.Content.Substring(0, 77) + "..." : e.Content;
            snippet = snippet.Replace("\r", " ").Replace("\n", " ");
            AddHistoryEntry($"Received from phone: \"{snippet}\"");
        }

        private void AddHistoryEntry(string text)
        {
            string time = DateTime.Now.ToString("HH:mm:ss");
            _lstHistory.Items.Insert(0, $"[{time}] {text}");
            if (_lstHistory.Items.Count > 100)
            {
                _lstHistory.Items.RemoveAt(_lstHistory.Items.Count - 1);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EventBus.Unsubscribe<ClipboardReceivedEvent>(OnClipboardReceived);
            }
            base.Dispose(disposing);
        }
    }
}
