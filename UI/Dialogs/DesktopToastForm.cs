using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace KerkenezConnect.UI.Dialogs
{
    /// <summary>
    /// Sleek, floating, non-activating desktop toast banner.
    /// Completely silent (zero sound/chime), supports persistent retention and stacking.
    /// </summary>
    public class DesktopToastForm : Form
    {
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        private static readonly List<DesktopToastForm> ActiveToasts = new();
        private static readonly object StackLock = new();

        public static System.Threading.SynchronizationContext? UiSyncContext { get; set; }

        private readonly System.Windows.Forms.Timer? _dismissTimer;
        private readonly System.Windows.Forms.Timer? _fadeTimer;
        private double _opacity = 0.98;
        private readonly bool _isPersistent;
        private readonly Action? _onClickAction;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        public DesktopToastForm(
            string title,
            string message,
            string? appName = null,
            string? deviceName = null,
            bool isPersistent = false,
            Action? onClickAction = null)
        {
            _isPersistent = isPersistent;
            _onClickAction = onClickAction;

            this.FormBorderStyle = FormBorderStyle.None;
            this.ShowInTaskbar = false;
            this.StartPosition = FormStartPosition.Manual;
            this.BackColor = Color.FromArgb(24, 28, 36);
            this.ForeColor = Color.White;
            this.Font = new Font("Segoe UI", 9F);
            this.Width = 360;
            this.Height = 88;
            this.DoubleBuffered = true;
            this.Opacity = 0.98;

            // Header line: App / Device
            string sourceInfo = !string.IsNullOrWhiteSpace(appName)
                ? (!string.IsNullOrWhiteSpace(deviceName) ? $"{appName} • {deviceName}" : appName)
                : (!string.IsNullOrWhiteSpace(deviceName) ? deviceName : "Notification");

            var lblSource = new Label
            {
                Text = sourceInfo.ToUpperInvariant(),
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(14, 10),
                AutoSize = true
            };
            lblSource.Click += OnToastClicked;

            // Persistent tag
            if (_isPersistent)
            {
                var lblPin = new Label
                {
                    Text = "📌 PERSISTENT",
                    Font = new Font("Segoe UI", 7F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(245, 158, 11),
                    Location = new Point(lblSource.Right + 8, 10),
                    AutoSize = true
                };
                lblPin.Click += OnToastClicked;
                this.Controls.Add(lblPin);
            }

            // Close button
            var btnClose = new Label
            {
                Text = "✕",
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(148, 163, 184),
                Size = new Size(22, 22),
                Location = new Point(this.Width - 28, 6),
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand
            };
            btnClose.MouseEnter += (s, e) => btnClose.ForeColor = Color.White;
            btnClose.MouseLeave += (s, e) => btnClose.ForeColor = Color.FromArgb(148, 163, 184);
            btnClose.Click += (s, e) => Dismiss();

            // Title
            var lblTitle = new Label
            {
                Text = title,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(241, 245, 249),
                Location = new Point(14, 28),
                Size = new Size(this.Width - 44, 20),
                AutoEllipsis = true
            };
            lblTitle.Click += OnToastClicked;

            // Message text
            var lblMessage = new Label
            {
                Text = message.Replace("\r\n", " ").Replace("\n", " "),
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(203, 213, 225),
                Location = new Point(14, 48),
                Size = new Size(this.Width - 28, 32),
                AutoEllipsis = true
            };
            lblMessage.Click += OnToastClicked;

            this.Controls.Add(lblSource);
            this.Controls.Add(btnClose);
            this.Controls.Add(lblTitle);
            this.Controls.Add(lblMessage);

            this.Click += OnToastClicked;

            // Auto-dismiss timer if not persistent
            if (!_isPersistent)
            {
                _dismissTimer = new System.Windows.Forms.Timer { Interval = 5000 };
                _dismissTimer.Tick += (s, e) =>
                {
                    _dismissTimer.Stop();
                    StartFadeOut();
                };
            }

            _fadeTimer = new System.Windows.Forms.Timer { Interval = 25 };
            _fadeTimer.Tick += (s, e) =>
            {
                _opacity -= 0.08;
                if (_opacity <= 0)
                {
                    _fadeTimer.Stop();
                    Dismiss();
                }
                else
                {
                    this.Opacity = _opacity;
                }
            };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            // Rounded border with modern glassmorphic outline
            using var pen = new Pen(Color.FromArgb(51, 65, 85), 1);
            e.Graphics.DrawRectangle(pen, 0, 0, this.Width - 1, this.Height - 1);

            // Left accent color line
            Color accent = _isPersistent ? Color.FromArgb(245, 158, 11) : Color.FromArgb(59, 130, 246);
            using var brush = new SolidBrush(accent);
            e.Graphics.FillRectangle(brush, 0, 0, 4, this.Height);
        }

        private void OnToastClicked(object? sender, EventArgs e)
        {
            _onClickAction?.Invoke();
            Dismiss();
        }

        private void StartFadeOut()
        {
            _fadeTimer?.Start();
        }

        public void Dismiss()
        {
            _dismissTimer?.Stop();
            _dismissTimer?.Dispose();
            _fadeTimer?.Stop();
            _fadeTimer?.Dispose();

            lock (StackLock)
            {
                ActiveToasts.Remove(this);
                RepositionActiveToasts();
            }

            this.Close();
            this.Dispose();
        }

        public static void ShowToast(
            string title,
            string message,
            string? appName = null,
            string? deviceName = null,
            bool isPersistent = false,
            Action? onClickAction = null)
        {
            if (Application.OpenForms.Count > 0)
            {
                var openForm = Application.OpenForms[0];
                if (openForm != null && openForm.InvokeRequired)
                {
                    try
                    {
                        openForm.BeginInvoke(new Action(() => ShowToastCore(title, message, appName, deviceName, isPersistent, onClickAction)));
                    }
                    catch { }
                    return;
                }
            }
            else if (UiSyncContext != null && System.Threading.SynchronizationContext.Current != UiSyncContext)
            {
                try
                {
                    UiSyncContext.Post(_ => ShowToastCore(title, message, appName, deviceName, isPersistent, onClickAction), null);
                }
                catch { }
                return;
            }

            ShowToastCore(title, message, appName, deviceName, isPersistent, onClickAction);
        }

        private static void ShowToastCore(
            string title,
            string message,
            string? appName,
            string? deviceName,
            bool isPersistent,
            Action? onClickAction)
        {
            var toast = new DesktopToastForm(title, message, appName, deviceName, isPersistent, onClickAction);

            lock (StackLock)
            {
                // Max 4 visible toasts stacked to avoid filling the screen
                if (ActiveToasts.Count >= 4)
                {
                    var oldest = ActiveToasts[0];
                    ActiveToasts.RemoveAt(0);
                    oldest.Dismiss();
                }

                ActiveToasts.Add(toast);
                toast.PositionInStack(ActiveToasts.Count - 1);
            }

            toast.Show();
            toast._dismissTimer?.Start();
        }

        private void PositionInStack(int index)
        {
            var workingArea = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(this);
            int x = workingArea.Right - this.Width - 16;
            int y = workingArea.Bottom - ((index + 1) * (this.Height + 10)) - 8;
            this.Location = new Point(x, y);
        }

        private static void RepositionActiveToasts()
        {
            for (int i = 0; i < ActiveToasts.Count; i++)
            {
                ActiveToasts[i].PositionInStack(i);
            }
        }
    }
}
