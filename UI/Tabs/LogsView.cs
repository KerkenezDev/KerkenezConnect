using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Tabs
{
    public class LogsView : UserControl
    {
        private RichTextBox _rtbLog = null!;
        private Label _lblTitle = null!;
        private Button _btnCopy = null!;
        private Button _btnClear = null!;
        private readonly StringBuilder _logBuffer = new();

        public LogsView(ConnectDaemonService? daemon = null)
        {
            InitializeComponent();

            if (daemon != null)
            {
                foreach (var log in daemon.GetRecentLogs())
                {
                    AppendLogEntry(log, scrollToBottom: false);
                }
                _rtbLog.SelectionStart = _rtbLog.TextLength;
                _rtbLog.ScrollToCaret();
            }

            EventBus.Subscribe<LogMessageEvent>(OnLogMessage);
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.BackColor = Color.FromArgb(248, 249, 250);

            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;

            // Top Toolbar matching KerkenezMail
            var topPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(58 * scale),
                Padding = new Padding((int)(16 * scale), (int)(12 * scale), (int)(16 * scale), (int)(12 * scale)),
                BackColor = Color.White
            };

            topPanel.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawLine(p, 0, topPanel.Height - 1, topPanel.Width, topPanel.Height - 1);
            };

            _lblTitle = new Label
            {
                Text = "Live Protocol Logs",
                Dock = DockStyle.Left,
                AutoSize = true,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 30, 30),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(0, (int)(4 * scale), 0, 0)
            };

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0)
            };

            _btnCopy = new Button
            {
                Text = "📋  Copy Logs",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0, 0, (int)(8 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnCopy.Click += OnCopyClick;

            _btnClear = new Button
            {
                Text = "🧹  Clear",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnClear.Click += (s, e) =>
            {
                _logBuffer.Clear();
                _rtbLog.Clear();
            };

            rightActions.Controls.Add(_btnCopy);
            rightActions.Controls.Add(_btnClear);

            topPanel.Controls.Add(_lblTitle);
            topPanel.Controls.Add(rightActions);

            // RichTextBox Log Console matching KerkenezMail
            _rtbLog = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = Color.FromArgb(30, 30, 30),
                ForeColor = Color.FromArgb(220, 220, 220),
                Font = new Font("Consolas", 9.5F, FontStyle.Regular),
                BorderStyle = BorderStyle.None,
                Margin = new Padding((int)(12 * scale)),
                ScrollBars = RichTextBoxScrollBars.Vertical
            };

            var container = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding((int)(14 * scale))
            };
            container.Controls.Add(_rtbLog);

            this.Controls.Add(container);
            this.Controls.Add(topPanel);
        }

        private void OnLogMessage(LogMessageEvent e)
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(() => OnLogMessage(e))); } catch { }
                return;
            }

            AppendLogEntry(e, scrollToBottom: true);
        }

        private void AppendLogEntry(LogMessageEvent e, bool scrollToBottom)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            string line = $"[{timestamp}] [{e.Source}] {e.Message}";
            _logBuffer.AppendLine(line);

            Color color = Color.FromArgb(220, 220, 220);
            if (e.Message.Contains("[✓]") || (e.Level == "INFO" && e.Message.Contains("Established")))
                color = Color.FromArgb(100, 220, 100); // Green
            else if (e.Message.Contains("[!]") || e.Level == "ERROR")
                color = Color.FromArgb(255, 120, 120); // Red
            else if (e.Message.Contains("[*]") || e.Level == "DEBUG")
                color = Color.FromArgb(100, 180, 255); // Blue
            else if (e.Level == "WARN")
                color = Color.FromArgb(240, 210, 100); // Amber

            _rtbLog.SelectionStart = _rtbLog.TextLength;
            _rtbLog.SelectionLength = 0;
            _rtbLog.SelectionColor = color;
            _rtbLog.AppendText(line + "\r\n");
            if (scrollToBottom)
            {
                _rtbLog.ScrollToCaret();
            }

            // Cap buffer size
            if (_rtbLog.TextLength > 120000)
            {
                _rtbLog.Select(0, 30000);
                _rtbLog.SelectedText = "";
            }
        }

        private void OnCopyClick(object? sender, EventArgs e)
        {
            if (_rtbLog.TextLength > 0)
            {
                Clipboard.SetText(_rtbLog.Text);
                MessageBox.Show("Logs copied to clipboard!", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EventBus.Unsubscribe<LogMessageEvent>(OnLogMessage);
            }
            base.Dispose(disposing);
        }
    }
}
