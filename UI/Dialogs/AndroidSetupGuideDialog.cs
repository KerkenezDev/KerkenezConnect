using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace KerkenezConnect.UI.Dialogs
{
    public sealed class AndroidSetupGuideDialog : Form
    {
        public const string LatestReleaseUrl = "https://github.com/KerkenezDev/KerkenezConnect-Display-Android/releases/latest";

        internal string ReleaseUrl => LatestReleaseUrl;

        public AndroidSetupGuideDialog()
        {
            float scale = this.DeviceDpi > 0 ? this.DeviceDpi / 96f : 1f;

            this.Text = "Set Up Kerkenez Display for Android";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.StartPosition = FormStartPosition.CenterParent;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.ClientSize = new Size((int)(560 * scale), (int)(540 * scale));

            BuildContent(scale);
        }

        private void BuildContent(float scale)
        {
            var footer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = (int)(58 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(20 * scale), (int)(12 * scale), (int)(20 * scale), (int)(12 * scale))
            };
            footer.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawLine(p, 0, 0, footer.Width, 0);
            };

            var btnClose = new Button
            {
                Text = "Close",
                UseMnemonic = false,
                Width = (int)(92 * scale),
                Height = (int)(32 * scale),
                Anchor = AnchorStyles.Right | AnchorStyles.Top,
                Location = new Point(footer.Width - (int)(112 * scale), (int)(13 * scale)),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand,
                DialogResult = DialogResult.Cancel
            };
            btnClose.Click += (s, e) => this.Close();

            var btnOpenReleases = new Button
            {
                Text = "Open GitHub Releases",
                UseMnemonic = false,
                Width = (int)(168 * scale),
                Height = (int)(32 * scale),
                Anchor = AnchorStyles.Right | AnchorStyles.Top,
                Location = new Point(footer.Width - (int)(290 * scale), (int)(13 * scale)),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(0, 102, 204),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnOpenReleases.FlatAppearance.BorderSize = 0;
            btnOpenReleases.Click += (s, e) => OpenReleaseUrl();

            footer.Resize += (s, e) =>
            {
                btnClose.Location = new Point(footer.Width - (int)(112 * scale), (int)(13 * scale));
                btnOpenReleases.Location = new Point(footer.Width - (int)(290 * scale), (int)(13 * scale));
            };
            footer.Controls.Add(btnOpenReleases);
            footer.Controls.Add(btnClose);

            var body = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = Color.FromArgb(248, 249, 250),
                Padding = new Padding((int)(20 * scale), (int)(18 * scale), (int)(20 * scale), (int)(14 * scale))
            };

            int cardW = (int)(502 * scale);

            var lblTitle = new Label
            {
                Text = "Set Up Kerkenez Display for Android",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(4 * scale))
            };
            var lblSubtitle = new Label
            {
                Text = "Follow these steps to install the companion app on your Android tablet or phone.",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 9F),
                ForeColor = Color.FromArgb(90, 98, 110),
                AutoSize = true,
                MaximumSize = new Size(cardW, 0),
                Margin = new Padding(0, 0, 0, (int)(14 * scale))
            };
            body.Controls.Add(lblTitle);
            body.Controls.Add(lblSubtitle);

            // Highlighted download card
            var dlCard = CreateRoundedCard(cardW, Color.FromArgb(239, 246, 255), Color.FromArgb(147, 197, 253), scale);
            dlCard.Margin = new Padding(0, 0, 0, (int)(12 * scale));

            var lblDlHeader = new Label
            {
                Text = "Latest Android App (APK)",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 58, 138),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(4 * scale))
            };

            var linkRow = new Panel
            {
                Width = cardW - (int)(28 * scale),
                Height = (int)(30 * scale),
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };

            var lnkRelease = new LinkLabel
            {
                Text = LatestReleaseUrl,
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.5F),
                LinkColor = Color.FromArgb(0, 102, 204),
                ActiveLinkColor = Color.FromArgb(0, 76, 153),
                VisitedLinkColor = Color.FromArgb(0, 102, 204),
                AutoEllipsis = true,
                Size = new Size(linkRow.Width - (int)(88 * scale), (int)(24 * scale)),
                Location = new Point(0, (int)(5 * scale)),
                Cursor = Cursors.Hand
            };
            lnkRelease.LinkClicked += (s, e) => OpenReleaseUrl();

            var btnCopy = new Button
            {
                Text = "Copy Link",
                UseMnemonic = false,
                Size = new Size((int)(80 * scale), (int)(26 * scale)),
                Location = new Point(linkRow.Width - (int)(80 * scale), (int)(1 * scale)),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 8.25F),
                Cursor = Cursors.Hand
            };
            btnCopy.Click += (s, e) =>
            {
                try
                {
                    Clipboard.SetText(LatestReleaseUrl);
                    btnCopy.Text = "Copied!";
                    var timer = new System.Windows.Forms.Timer { Interval = 1800 };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        timer.Dispose();
                        if (!btnCopy.IsDisposed) btnCopy.Text = "Copy Link";
                    };
                    timer.Start();
                }
                catch { }
            };

            linkRow.Controls.Add(lnkRelease);
            linkRow.Controls.Add(btnCopy);
            dlCard.Controls.Add(lblDlHeader);
            dlCard.Controls.Add(linkRow);
            body.Controls.Add(dlCard);

            body.Controls.Add(CreateStepCard(
                "1. Download the APK",
                "Click the GitHub Releases link above on your PC or directly on your Android device, then download the latest KerkenezDisplay-*.apk file (Android 8.0+).",
                cardW,
                scale));

            body.Controls.Add(CreateStepCard(
                "2. Enable USB Debugging (ADB) — for USB mode or PC install",
                "On Android, go to Settings → About tablet/phone → Software information and tap Build number 7 times. Then open Settings → Developer options, enable USB debugging, connect via USB cable, and tap Allow on the trust prompt.",
                cardW,
                scale));

            body.Controls.Add(CreateStepCard(
                "3. Install the App (Sideload or USB ADB)",
                "• Sideload on Android: Open the downloaded .apk file on your device and allow Install unknown apps when prompted.\r\n• Install from Windows via ADB: With USB debugging enabled, click Install APK on your device card in Second Display and select the downloaded .apk (or run: adb install KerkenezDisplay-*.apk).",
                cardW,
                scale));

            body.Controls.Add(CreateStepCard(
                "4. Pair & Connect",
                "Open Kerkenez Display on your Android device. Pair once using Pair USB (on the device card) or Pair Wi-Fi (top bar), then click Connect USB, Connect Wi-Fi, or Launch Display on Android.",
                cardW,
                scale));

            this.Controls.Add(body);
            this.Controls.Add(footer);
            this.CancelButton = btnClose;
        }

        private static FlowLayoutPanel CreateRoundedCard(int width, Color fill, Color border, float scale)
        {
            var panel = new FlowLayoutPanel
            {
                Width = width,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(width, 0),
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.Transparent,
                Padding = new Padding((int)(14 * scale), (int)(10 * scale), (int)(14 * scale), (int)(10 * scale)),
                Margin = new Padding(0, 0, 0, (int)(9 * scale))
            };
            panel.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new Rectangle(0, 0, panel.Width - 1, panel.Height - 1);
                using var path = CreateRoundRect(rect, (int)(8 * scale));
                using var brush = new SolidBrush(fill);
                using var pen = new Pen(border, 1);
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            };
            return panel;
        }

        private static FlowLayoutPanel CreateStepCard(string heading, string text, int width, float scale)
        {
            var card = CreateRoundedCard(width, Color.White, Color.FromArgb(226, 232, 240), scale);
            var lblHead = new Label
            {
                Text = heading,
                UseMnemonic = false,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                MaximumSize = new Size(width - (int)(28 * scale), 0),
                Margin = new Padding(0, 0, 0, (int)(3 * scale))
            };
            var lblText = new Label
            {
                Text = text,
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.75F),
                ForeColor = Color.FromArgb(71, 85, 105),
                AutoSize = true,
                MaximumSize = new Size(width - (int)(28 * scale), 0),
                Margin = Padding.Empty
            };
            card.Controls.Add(lblHead);
            card.Controls.Add(lblText);
            return card;
        }

        private static GraphicsPath CreateRoundRect(Rectangle rect, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void OpenReleaseUrl()
        {
            try
            {
                Process.Start(new ProcessStartInfo(LatestReleaseUrl) { UseShellExecute = true });
            }
            catch { }
        }
    }
}
