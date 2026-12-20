using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Dialogs
{
    public sealed class DisplayPairDialog : Form
    {
        private readonly ConnectDaemonService _daemon;
        private DisplayPendingPairRequestDto? _pending;
        private Label? _lblPin;
        private Label? _lblEndpoint;
        private TextBox? _txtUri;
        private bool _disposed;

        public DisplayPairDialog(ConnectDaemonService daemon, DisplayPendingPairRequestDto? pending)
        {
            _daemon = daemon;
            _pending = pending;

            this.Text = pending != null && !pending.IsOutgoing ? "Display Pairing Request" : "Pair Wi-Fi Display";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.StartPosition = FormStartPosition.CenterParent;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.ClientSize = new Size(420, 260);

            BuildContent();

            if (_pending == null)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_generate_qr" });
            }

            EventBus.Subscribe<DisplayStateUpdatedEvent>(OnDisplayStateUpdated);
        }

        private void BuildContent()
        {
            this.Controls.Clear();

            var root = new Panel { Dock = DockStyle.Fill, Padding = new Padding(22) };
            this.Controls.Add(root);

            if (_pending != null && !_pending.IsOutgoing)
            {
                var lblTitle = new Label
                {
                    Text = "Display Pairing Request",
                    Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(25, 28, 34),
                    AutoSize = true,
                    Location = new Point(22, 20)
                };
                var lblDesc = new Label
                {
                    Text = $"{_pending.DeviceName} ({_pending.DeviceModel}) wants to pair as a Second Display via {_pending.Transport.ToUpperInvariant()}.",
                    Font = new Font("Segoe UI", 9.5F),
                    ForeColor = Color.FromArgb(70, 76, 86),
                    Location = new Point(22, 54),
                    Size = new Size(376, 44)
                };
                var lblPinHeader = new Label
                {
                    Text = "Verification PIN",
                    Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(100, 108, 120),
                    AutoSize = true,
                    Location = new Point(22, 108)
                };
                var lblPin = new Label
                {
                    Text = _pending.VerificationPin,
                    Font = new Font("Consolas", 22F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(0, 102, 204),
                    AutoSize = true,
                    Location = new Point(22, 128)
                };

                var btnAccept = CreatePrimaryButton("Accept & Pair", new Point(22, 198), 180);
                btnAccept.Click += (s, e) =>
                {
                    DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_pair_respond", Accepted = true });
                    this.DialogResult = DialogResult.OK;
                    this.Close();
                };

                var btnReject = CreateSecondaryButton("Decline", new Point(216, 198), 180);
                btnReject.Click += (s, e) =>
                {
                    DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_pair_respond", Accepted = false });
                    this.DialogResult = DialogResult.Cancel;
                    this.Close();
                };

                root.Controls.AddRange(new Control[] { lblTitle, lblDesc, lblPinHeader, lblPin, btnAccept, btnReject });
                return;
            }

            var title = new Label
            {
                Text = "Pair Display over Wi-Fi",
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                Location = new Point(22, 18)
            };
            var sub = new Label
            {
                Text = "Open Kerkenez Display on your Android device and enter this PC's address and 6-digit PIN.",
                ForeColor = Color.FromArgb(85, 92, 102),
                Location = new Point(22, 48),
                Size = new Size(376, 36)
            };

            var lblOutPinHeader = new Label
            {
                Text = "Verification PIN",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(100, 108, 120),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(22, 92),
                Size = new Size(376, 18)
            };

            _lblPin = new Label
            {
                Text = _pending?.VerificationPin ?? "Generating...",
                Font = new Font("Consolas", 22F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 102, 204),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(22, 110),
                Size = new Size(376, 38)
            };

            _lblEndpoint = new Label
            {
                Text = _pending != null ? $"{_pending.LocalIp}:{_pending.ControlPort}" : "Waiting for daemon...",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(55, 62, 74),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(22, 152),
                Size = new Size(376, 22)
            };

            _txtUri = new TextBox
            {
                Location = new Point(22, 182),
                Size = new Size(300, 24),
                ReadOnly = true,
                Text = _pending?.QrPayload ?? ""
            };

            var btnCopy = CreateSecondaryButton("Copy", new Point(328, 180), 70);
            btnCopy.Height = 27;
            btnCopy.Click += (s, e) =>
            {
                string toCopy = _lblEndpoint != null && _lblEndpoint.Text.Contains(':')
                    ? _lblEndpoint.Text
                    : _txtUri.Text;
                if (!string.IsNullOrEmpty(toCopy))
                {
                    try { Clipboard.SetText(toCopy); } catch { }
                }
            };

            var btnClose = CreateSecondaryButton("Close", new Point(288, 214), 110);
            btnClose.Click += (s, e) => this.Close();

            root.Controls.AddRange(new Control[] { title, sub, lblOutPinHeader, _lblPin, _lblEndpoint, _txtUri, btnCopy, btnClose });
            UpdatePairingDisplay();
        }

        private void OnDisplayStateUpdated(DisplayStateUpdatedEvent _)
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            try
            {
                this.BeginInvoke(new Action(() =>
                {
                    if (_disposed) return;
                    var latest = _daemon.DisplayDaemonManager.GetPendingPairRequest();
                    if (latest != null && latest.IsOutgoing)
                    {
                        _pending = latest;
                        UpdatePairingDisplay();
                    }
                    else if (_pending != null && latest == null)
                    {
                        // Pairing completed (PIN consumed)
                        this.Close();
                    }
                }));
            }
            catch { }
        }

        private void UpdatePairingDisplay()
        {
            if (_pending == null || _lblPin == null || _lblEndpoint == null || _txtUri == null) return;
            _lblPin.Text = _pending.VerificationPin;
            _lblEndpoint.Text = $"{_pending.LocalIp}:{_pending.ControlPort}";
            _txtUri.Text = _pending.QrPayload ?? "";
        }

        private static Button CreatePrimaryButton(string text, Point loc, int width) => new()
        {
            Text = text,
            Location = loc,
            Size = new Size(width, 36),
            BackColor = Color.FromArgb(0, 120, 215),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };

        private static Button CreateSecondaryButton(string text, Point loc, int width) => new()
        {
            Text = text,
            Location = loc,
            Size = new Size(width, 34),
            BackColor = Color.White,
            ForeColor = Color.FromArgb(40, 44, 52),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9F),
            Cursor = Cursors.Hand
        };

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    EventBus.Unsubscribe<DisplayStateUpdatedEvent>(OnDisplayStateUpdated);
                }
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// Minimal dependency-free pure-C# QR Code encoder (Byte mode, ECC Level L, Versions 1..10).
        /// </summary>
        internal static class QrCodeRenderer
        {
            // Total data codewords & EC codewords per block for Versions 1..10, ECC-L
            private static readonly (int DataBytes, int EcPerBlock, int Blocks)[] VersionSpec =
            {
                (0, 0, 0),
                (19, 7, 1),    // V1 (21x21)
                (34, 10, 1),   // V2 (25x25)
                (55, 15, 1),   // V3 (29x29)
                (80, 20, 1),   // V4 (33x33)
                (108, 26, 1),  // V5 (37x37)
                (136, 18, 2),  // V6 (41x41)
                (156, 20, 2),  // V7 (45x45)
                (194, 24, 2),  // V8 (49x49)
                (232, 30, 2),  // V9 (53x53)
                (274, 18, 4)   // V10 (57x57)
            };

            private static readonly int[][] AlignCoords =
            {
                Array.Empty<int>(),
                Array.Empty<int>(),
                new[] { 6, 18 },
                new[] { 6, 22 },
                new[] { 6, 26 },
                new[] { 6, 30 },
                new[] { 6, 34 },
                new[] { 6, 22, 38 },
                new[] { 6, 24, 42 },
                new[] { 6, 26, 46 },
                new[] { 6, 28, 50 }
            };

            public static Bitmap RenderBitmap(string text, int pixelsPerModule = 4, int quietZone = 3)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(text);
                int version = 0;
                for (int v = 1; v <= 10; v++)
                {
                    int headerBits = v <= 9 ? 12 : 20;
                    int capacity = (VersionSpec[v].DataBytes * 8 - headerBits) / 8;
                    if (utf8.Length <= capacity)
                    {
                        version = v;
                        break;
                    }
                }

                if (version == 0)
                {
                    // Fallback: return simple placeholder bitmap with readable notice
                    var fallback = new Bitmap(220, 220);
                    using var fg = Graphics.FromImage(fallback);
                    fg.Clear(Color.White);
                    using var br = new SolidBrush(Color.FromArgb(60, 60, 60));
                    using var font = new Font("Segoe UI", 9F);
                    fg.DrawString("Use PIN / Copy URI\nto pair manually.", font, br, new RectangleF(16, 86, 188, 60),
                        new StringFormat { Alignment = StringAlignment.Center });
                    return fallback;
                }

                bool[,] matrix = BuildMatrix(utf8, version);
                int size = matrix.GetLength(0);
                int imgSize = (size + quietZone * 2) * pixelsPerModule;
                var bmp = new Bitmap(imgSize, imgSize);
                using var g = Graphics.FromImage(bmp);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.Clear(Color.White);
                using var black = new SolidBrush(Color.Black);
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        if (matrix[y, x])
                        {
                            g.FillRectangle(black, (x + quietZone) * pixelsPerModule, (y + quietZone) * pixelsPerModule, pixelsPerModule, pixelsPerModule);
                        }
                    }
                }
                return bmp;
            }

            private static bool[,] BuildMatrix(byte[] payload, int version)
            {
                var spec = VersionSpec[version];
                var bits = new List<bool>(spec.DataBytes * 8);
                void AppendBits(int val, int len)
                {
                    for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0);
                }

                // Byte mode indicator (0100) + length
                AppendBits(0b0100, 4);
                AppendBits(payload.Length, version <= 9 ? 8 : 16);
                foreach (byte b in payload) AppendBits(b, 8);

                int totalDataBits = spec.DataBytes * 8;
                int term = Math.Min(4, totalDataBits - bits.Count);
                AppendBits(0, term);
                while (bits.Count % 8 != 0) bits.Add(false);

                byte[] dataBytes = new byte[spec.DataBytes];
                int byteIdx = 0;
                for (int i = 0; i < bits.Count; i += 8)
                {
                    byte b = 0;
                    for (int j = 0; j < 8; j++) b = (byte)((b << 1) | (bits[i + j] ? 1 : 0));
                    dataBytes[byteIdx++] = b;
                }
                byte[] pad = { 0xEC, 0x11 };
                for (int p = 0; byteIdx < spec.DataBytes; p++) dataBytes[byteIdx++] = pad[p & 1];

                // Split into RS blocks & interleave
                int blockSize = spec.DataBytes / spec.Blocks;
                int extraBlocks = spec.DataBytes % spec.Blocks;
                var dataBlocks = new byte[spec.Blocks][];
                var ecBlocks = new byte[spec.Blocks][];
                byte[] rsGen = ComputeRsGenerator(spec.EcPerBlock);

                int offset = 0;
                int maxDataLen = 0;
                for (int b = 0; b < spec.Blocks; b++)
                {
                    int len = blockSize + (b >= spec.Blocks - extraBlocks ? 1 : 0);
                    maxDataLen = Math.Max(maxDataLen, len);
                    dataBlocks[b] = new byte[len];
                    Buffer.BlockCopy(dataBytes, offset, dataBlocks[b], 0, len);
                    offset += len;
                    ecBlocks[b] = ComputeRsRemainder(dataBlocks[b], rsGen);
                }

                var finalCodewords = new List<byte>(spec.DataBytes + spec.EcPerBlock * spec.Blocks);
                for (int i = 0; i < maxDataLen; i++)
                {
                    for (int b = 0; b < spec.Blocks; b++)
                    {
                        if (i < dataBlocks[b].Length) finalCodewords.Add(dataBlocks[b][i]);
                    }
                }
                for (int i = 0; i < spec.EcPerBlock; i++)
                {
                    for (int b = 0; b < spec.Blocks; b++) finalCodewords.Add(ecBlocks[b][i]);
                }

                int dim = 17 + version * 4;
                var modules = new bool[dim, dim];
                var isFunc = new bool[dim, dim];

                void SetFunc(int x, int y, bool dark)
                {
                    modules[y, x] = dark;
                    isFunc[y, x] = true;
                }

                void DrawFinder(int ox, int oy)
                {
                    for (int dy = -1; dy <= 7; dy++)
                    {
                        for (int dx = -1; dx <= 7; dx++)
                        {
                            int x = ox + dx, y = oy + dy;
                            if (x < 0 || y < 0 || x >= dim || y >= dim) continue;
                            bool dark = dx >= 0 && dx <= 6 && dy >= 0 && dy <= 6 &&
                                        (Math.Max(Math.Abs(dx - 3), Math.Abs(dy - 3)) is 0 or 1 or 3);
                            SetFunc(x, y, dark);
                        }
                    }
                }

                DrawFinder(0, 0);
                DrawFinder(dim - 7, 0);
                DrawFinder(0, dim - 7);

                // Timing patterns
                for (int i = 8; i < dim - 8; i++)
                {
                    SetFunc(i, 6, i % 2 == 0);
                    SetFunc(6, i, i % 2 == 0);
                }

                // Alignment patterns
                int[] aligns = AlignCoords[version];
                foreach (int cy in aligns)
                {
                    foreach (int cx in aligns)
                    {
                        if (isFunc[cy, cx]) continue;
                        for (int dy = -2; dy <= 2; dy++)
                        {
                            for (int dx = -2; dx <= 2; dx++)
                            {
                                bool dark = Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1;
                                SetFunc(cx + dx, cy + dy, dark);
                            }
                        }
                    }
                }

                // Reserve format info & dark module
                for (int i = 0; i <= 8; i++)
                {
                    if (!isFunc[8, i]) SetFunc(i, 8, false);
                    if (!isFunc[i, 8]) SetFunc(8, i, false);
                }
                for (int i = 0; i < 8; i++) SetFunc(dim - 1 - i, 8, false);
                for (int i = 0; i < 7; i++) SetFunc(8, dim - 1 - i, false);
                SetFunc(8, dim - 8, true);

                // Reserve version info for V7+
                if (version >= 7)
                {
                    int vInfo = version;
                    int rem = vInfo;
                    for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
                    int bits18 = (vInfo << 12) | rem;
                    for (int i = 0; i < 18; i++)
                    {
                        bool dark = ((bits18 >> i) & 1) != 0;
                        int a = dim - 11 + (i % 3);
                        int b = i / 3;
                        SetFunc(a, b, dark);
                        SetFunc(b, a, dark);
                    }
                }

                // Place data bits (zigzag) + mask 0 ((x+y)%2 == 0)
                int bitPos = 0;
                int totalBits = finalCodewords.Count * 8;
                bool upward = true;
                for (int right = dim - 1; right >= 1; right -= 2)
                {
                    if (right == 6) right = 5;
                    for (int vert = 0; vert < dim; vert++)
                    {
                        int y = upward ? dim - 1 - vert : vert;
                        for (int j = 0; j < 2; j++)
                        {
                            int x = right - j;
                            if (isFunc[y, x]) continue;
                            bool dark = false;
                            if (bitPos < totalBits)
                            {
                                dark = ((finalCodewords[bitPos >> 3] >> (7 - (bitPos & 7))) & 1) != 0;
                                bitPos++;
                            }
                            if ((x + y) % 2 == 0) dark = !dark;
                            modules[y, x] = dark;
                        }
                    }
                    upward = !upward;
                }

                // Write format bits for ECC-L (01) + Mask 0 (000) -> 0x77C4
                const int fmt = 0x77C4;
                for (int i = 0; i <= 5; i++) modules[8, i] = ((fmt >> i) & 1) != 0;
                modules[8, 7] = ((fmt >> 6) & 1) != 0;
                modules[8, 8] = ((fmt >> 7) & 1) != 0;
                modules[7, 8] = ((fmt >> 8) & 1) != 0;
                for (int i = 9; i < 15; i++) modules[14 - i, 8] = ((fmt >> i) & 1) != 0;

                for (int i = 0; i < 8; i++) modules[dim - 1 - i, 8] = ((fmt >> i) & 1) != 0;
                for (int i = 8; i < 15; i++) modules[8, dim - 15 + i] = ((fmt >> i) & 1) != 0;

                return modules;
            }

            private static byte GfMul(byte x, byte y)
            {
                int z = 0;
                for (int i = 7; i >= 0; i--)
                {
                    z = (z << 1) ^ ((z >> 7) * 0x11D);
                    z ^= ((y >> i) & 1) * x;
                }
                return (byte)z;
            }

            private static byte[] ComputeRsGenerator(int degree)
            {
                byte[] res = new byte[degree];
                res[degree - 1] = 1;
                byte root = 1;
                for (int i = 0; i < degree; i++)
                {
                    for (int j = 0; j < degree; j++)
                    {
                        res[j] = GfMul(res[j], root);
                        if (j + 1 < degree) res[j] ^= res[j + 1];
                    }
                    root = GfMul(root, 0x02);
                }
                return res;
            }

            private static byte[] ComputeRsRemainder(byte[] data, byte[] gen)
            {
                byte[] rem = new byte[gen.Length];
                foreach (byte b in data)
                {
                    byte factor = (byte)(b ^ rem[0]);
                    Array.Copy(rem, 1, rem, 0, rem.Length - 1);
                    rem[^1] = 0;
                    for (int i = 0; i < gen.Length; i++)
                    {
                        rem[i] ^= GfMul(gen[i], factor);
                    }
                }
                return rem;
            }
        }
    }
}
