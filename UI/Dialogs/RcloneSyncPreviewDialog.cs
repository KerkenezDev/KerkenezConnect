using System;
using System.Drawing;
using System.Windows.Forms;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Dialogs
{
    /// <summary>
    /// Mandatory dry-run confirmation dialog before any Rclone Mirror Sync (sync/sync) executes.
    /// Shows exact add/update/delete counts, enforces external non-overlapping Safe Trash for Pull,
    /// and disables Safe Trash with an explicit warning for Push Mirror Sync.
    /// </summary>
    public sealed class RcloneSyncPreviewDialog : Form
    {
        private readonly RcloneSyncPreviewDto _preview;
        private readonly Action<DaemonIpcCommand> _sendCommand;
        private CheckBox _chkSafeTrash = null!;
        private Label _lblCounts = null!;
        private Label _lblSafeTrashWarning = null!;
        private ListView _listItems = null!;

        public bool UseSafeTrash => _chkSafeTrash.Enabled && _chkSafeTrash.Checked;

        // Internal test accessors
        internal bool IsSafeTrashChecked => _chkSafeTrash.Checked;
        internal bool IsSafeTrashEnabled => _chkSafeTrash.Enabled;
        internal string SafeTrashWarningText => _lblSafeTrashWarning.Text;
        internal string SummaryCountsText => _lblCounts.Text;
        internal int PreviewItemCount => _listItems.Items.Count;

        public RcloneSyncPreviewDialog(
            RcloneSyncPreviewDto preview,
            string direction,
            string shareName,
            string localPath,
            Action<DaemonIpcCommand>? sendCommand = null)
        {
            _preview = preview ?? new RcloneSyncPreviewDto();
            _sendCommand = sendCommand ?? DaemonIpcService.SendCommand;

            bool isPush = string.Equals(direction, "Push", StringComparison.OrdinalIgnoreCase);

            this.Text = isPush ? "Confirm Push Mirror Sync" : "Confirm Pull Mirror Sync";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.StartPosition = FormStartPosition.CenterParent;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.ClientSize = new Size(560, 440);

            var lblTitle = new Label
            {
                Text = isPush ? $"Mirror Push → {shareName}" : $"Mirror Pull ← {shareName}",
                Font = new Font("Segoe UI", 12.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                Location = new Point(20, 16)
            };

            var lblPath = new Label
            {
                Text = $"Local folder: {localPath}",
                ForeColor = Color.FromArgb(95, 102, 112),
                Location = new Point(20, 44),
                Size = new Size(520, 20),
                AutoEllipsis = true
            };

            _lblCounts = new Label
            {
                Text = $"+ {_preview.AddCount} Add    ~ {_preview.UpdateCount} Update    - {_preview.DeleteCount} Delete",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 44, 52),
                Location = new Point(20, 72),
                Size = new Size(520, 24)
            };

            _listItems = new ListView
            {
                Location = new Point(20, 100),
                Size = new Size(520, 192),
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White
            };
            _listItems.Columns.Add("Action", 78);
            _listItems.Columns.Add("Relative Path", 418);

            foreach (var item in _preview.Items)
            {
                var lvi = new ListViewItem(item.Action switch
                {
                    "add" => "+ Add",
                    "update" => "~ Update",
                    "delete" => "- Delete",
                    _ => item.Action
                });
                lvi.SubItems.Add(item.Path);
                lvi.ForeColor = item.Action switch
                {
                    "delete" => Color.FromArgb(185, 28, 28),
                    "update" => Color.FromArgb(180, 83, 9),
                    _ => Color.FromArgb(21, 128, 61)
                };
                _listItems.Items.Add(lvi);
            }

            bool trashSupported = _preview.SafeTrashSupported && !isPush;
            string trashDest = !string.IsNullOrWhiteSpace(_preview.PlannedBackupDir)
                ? _preview.PlannedBackupDir!
                : @"%AppData%\Kerkenez\connect\rclone\backups\";

            _chkSafeTrash = new CheckBox
            {
                Text = trashSupported
                    ? "Safe Trash: move overwritten/deleted files to external backup folder"
                    : "Safe Trash unavailable for Push Mirror Sync",
                Checked = trashSupported,
                Enabled = trashSupported,
                AutoSize = true,
                Location = new Point(20, 304)
            };

            _lblSafeTrashWarning = new Label
            {
                Location = new Point(40, 328),
                Size = new Size(500, 36),
                Font = new Font("Segoe UI", 8.25F),
                ForeColor = trashSupported ? Color.FromArgb(95, 102, 112) : Color.FromArgb(180, 83, 9),
                Text = trashSupported
                    ? $"Destination: {trashDest} (non-overlapping external folder)"
                    : (_preview.SafeTrashWarning ?? "Safe Trash is unavailable for Push Mirror Sync because rclone requires BackupDir on the destination remote."),
                Visible = true
            };

            var btnClearBackups = new Button
            {
                Text = "Clear Backups",
                Location = new Point(20, 382),
                Size = new Size(118, 36),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(60, 66, 76),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btnClearBackups.FlatAppearance.BorderColor = Color.FromArgb(208, 215, 222);
            btnClearBackups.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_clear_backups" });

            var btnCancel = new Button
            {
                Text = "Cancel",
                Location = new Point(322, 382),
                Size = new Size(100, 36),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(60, 66, 76),
                FlatStyle = FlatStyle.Flat,
                DialogResult = DialogResult.Cancel,
                Cursor = Cursors.Hand
            };
            btnCancel.FlatAppearance.BorderColor = Color.FromArgb(208, 215, 222);

            var btnConfirm = new Button
            {
                Text = "Confirm & Sync",
                Location = new Point(430, 382),
                Size = new Size(110, 36),
                BackColor = _preview.DeleteCount > 0 ? Color.FromArgb(185, 28, 28) : Color.FromArgb(0, 120, 215),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                DialogResult = DialogResult.OK,
                Cursor = Cursors.Hand
            };
            btnConfirm.FlatAppearance.BorderSize = 0;

            this.AcceptButton = btnConfirm;
            this.CancelButton = btnCancel;

            this.Controls.AddRange(new Control[]
            {
                lblTitle, lblPath, _lblCounts, _listItems,
                _chkSafeTrash, _lblSafeTrashWarning,
                btnClearBackups, btnCancel, btnConfirm
            });
        }
    }
}
