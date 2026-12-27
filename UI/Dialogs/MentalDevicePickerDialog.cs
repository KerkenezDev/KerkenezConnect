using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;

namespace KerkenezConnect.UI.Dialogs
{
    public sealed class MentalDeviceChoice
    {
        public string DeviceId { get; init; } = string.Empty;
        public string DeviceName { get; init; } = string.Empty;
        public string DeviceType { get; init; } = "phone";
        public bool IsOnline { get; init; }
        public int ContactCount { get; init; }
    }

    public class MentalDevicePickerDialog : Form
    {
        private readonly List<MentalDeviceChoice> _devices;
        private ListBox _lstDevices = null!;
        private Button _btnSelect = null!;

        public string? SelectedDeviceId { get; private set; }

        public MentalDevicePickerDialog(IEnumerable<MentalDeviceChoice> devices)
        {
            _devices = (devices ?? Array.Empty<MentalDeviceChoice>()).ToList();
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;

            this.Text = "Select Device — Export for Kerkenez Mental";
            this.AutoScaleMode = AutoScaleMode.Dpi;
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.StartPosition = FormStartPosition.CenterParent;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.ShowInTaskbar = false;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.ClientSize = new Size((int)(420 * scale), (int)(304 * scale));

            var lblHeader = new Label
            {
                Text = "Choose which paired device's contacts to export:",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                Location = new Point((int)(18 * scale), (int)(16 * scale)),
                Size = new Size((int)(384 * scale), (int)(24 * scale))
            };

            _lstDevices = new ListBox
            {
                Location = new Point((int)(18 * scale), (int)(48 * scale)),
                Size = new Size((int)(384 * scale), (int)(182 * scale)),
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = (int)(52 * scale),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                IntegralHeight = false
            };
            _lstDevices.DrawItem += OnDrawDeviceItem;
            _lstDevices.DoubleClick += (s, e) => ConfirmSelection();
            _lstDevices.SelectedIndexChanged += (s, e) =>
            {
                if (_btnSelect != null)
                {
                    _btnSelect.Enabled = _lstDevices.SelectedIndex >= 0;
                }
            };

            foreach (var dev in _devices)
            {
                _lstDevices.Items.Add(dev);
            }

            var btnCancel = new Button
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Size = new Size((int)(96 * scale), (int)(34 * scale)),
                Location = new Point((int)(202 * scale), (int)(248 * scale)),
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btnCancel.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);

            _btnSelect = new Button
            {
                Text = "Continue",
                Size = new Size((int)(96 * scale), (int)(34 * scale)),
                Location = new Point((int)(306 * scale), (int)(248 * scale)),
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                Enabled = false,
                Cursor = Cursors.Hand
            };
            _btnSelect.FlatAppearance.BorderSize = 0;
            _btnSelect.Click += (s, e) => ConfirmSelection();

            if (_lstDevices.Items.Count > 0)
            {
                _lstDevices.SelectedIndex = 0;
            }
            _btnSelect.Enabled = _lstDevices.SelectedIndex >= 0;

            this.Controls.Add(lblHeader);
            this.Controls.Add(_lstDevices);
            this.Controls.Add(btnCancel);
            this.Controls.Add(_btnSelect);

            this.AcceptButton = _btnSelect;
            this.CancelButton = btnCancel;
        }

        private void ConfirmSelection()
        {
            if (_lstDevices.SelectedItem is MentalDeviceChoice choice)
            {
                SelectedDeviceId = choice.DeviceId;
                this.DialogResult = DialogResult.OK;
                this.Close();
            }
        }

        private void OnDrawDeviceItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _devices.Count) return;

            var dev = _devices[e.Index];
            var g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            bool isSelected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using (var bg = new SolidBrush(isSelected ? Color.FromArgb(235, 245, 255) : Color.White))
            {
                g.FillRectangle(bg, e.Bounds);
            }

            if (isSelected)
            {
                using var bar = new SolidBrush(Color.FromArgb(37, 99, 235));
                g.FillRectangle(bar, e.Bounds.X, e.Bounds.Y, 3, e.Bounds.Height);
            }

            using (var border = new Pen(Color.FromArgb(241, 245, 249)))
            {
                g.DrawLine(border, e.Bounds.X + 8, e.Bounds.Bottom - 1, e.Bounds.Right - 8, e.Bounds.Bottom - 1);
            }

            string icon = DeviceIconHelper.GetDeviceIcon(dev.DeviceType);
            string title = $"{icon}  {dev.DeviceName}";
            string status = dev.IsOnline ? "Online" : "Offline";
            string sub = $"{status} · {dev.ContactCount} cached contact{(dev.ContactCount == 1 ? "" : "s")}";

            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;
            using var titleFont = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            using var titleBrush = new SolidBrush(Color.FromArgb(15, 23, 42));
            using var subFont = new Font("Segoe UI", 8.25F);
            using var subBrush = new SolidBrush(Color.FromArgb(100, 116, 139));
            using var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };

            int padX = (int)(12 * scale);
            int titleH = (int)(22 * scale);
            int subH = (int)(18 * scale);
            g.DrawString(title, titleFont, titleBrush, new Rectangle(e.Bounds.X + padX, e.Bounds.Y + (int)(6 * scale), e.Bounds.Width - padX * 2, titleH), sf);
            g.DrawString(sub, subFont, subBrush, new Rectangle(e.Bounds.X + padX, e.Bounds.Y + (int)(28 * scale), e.Bounds.Width - padX * 2, subH), sf);
        }
    }
}
