using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Tabs
{
    public sealed class MentalExportSessionResult
    {
        public bool Approved { get; init; }
        public MentalExportPayload? Payload { get; init; }

        public static MentalExportSessionResult Cancelled() => new() { Approved = false };
        public static MentalExportSessionResult FromPayload(MentalExportPayload payload) => new() { Approved = true, Payload = payload };
    }

    public class ContactsView : UserControl
    {
        private readonly ConnectDaemonService _daemon;
        private readonly Action<string, string, string?>? _sendSmsCallback;

        public sealed class DeviceComboItem
        {
            public string DeviceId { get; set; } = string.Empty;
            public string DeviceName { get; set; } = string.Empty;
            public bool IsOnline { get; set; }
            public int ContactCount { get; set; }

            public override string ToString()
            {
                string state = IsOnline ? "Online" : "Offline";
                return ContactCount > 0
                    ? $"{DeviceName} ({state} · {ContactCount})"
                    : $"{DeviceName} ({state})";
            }
        }

        private Panel _pnlMentalBanner = null!;
        private CheckBox _chkShowSelectedOnly = null!;
        private LinkLabel _lnkClearSelection = null!;

        private Panel _pnlMentalFooter = null!;
        private Label _lblMentalCount = null!;
        private Label _lblMentalPrivacy = null!;
        private Button _btnMentalCancel = null!;
        private Button _btnMentalApprove = null!;

        private ComboBox _cmbDevice = null!;
        private TextBox _txtSearch = null!;
        private Button _btnExport = null!;
        private Button _btnRefresh = null!;
        private ContextMenuStrip _exportMenu = null!;

        private SplitContainer _splitContainer = null!;
        private Label _lblListStatus = null!;
        private ListBox _lstContacts = null!;
        private Panel _pnlDetail = null!;
        private Label _lblEmptyDetail = null!;
        private FlowLayoutPanel _pnlDetailScroll = null!;

        private readonly List<ContactEntry> _deviceContacts = new();
        private readonly List<ContactEntry> _visibleContacts = new();
        private readonly HashSet<string> _selectedMentalUids = new(StringComparer.Ordinal);
        private ContactEntry? _selectedContact;
        private string _activeDeviceId = string.Empty;
        private string _activeDeviceName = string.Empty;
        private bool _isPopulatingDevices;
        private bool _isApplyingSplitter;
        private System.Windows.Forms.Timer? _splitterSaveTimer;

        private bool _mentalModeActive;
        private Action<MentalExportSessionResult>? _mentalCompletedCallback;
        private readonly HashSet<string> _autoRequestedEmptyDevices = new(StringComparer.OrdinalIgnoreCase);

        internal bool IsMentalExportActive => _mentalModeActive;
        internal bool IsMentalExportBannerVisible => _pnlMentalBanner.Visible;
        internal bool IsMentalExportFooterVisible => _pnlMentalFooter.Visible;
        internal string SelectedDeviceId => _activeDeviceId;
        internal IReadOnlyList<ContactEntry> VisibleContacts => _visibleContacts;
        internal IReadOnlyCollection<string> SelectedMentalUids => _selectedMentalUids;

        public ContactsView(ConnectDaemonService daemon, Action<string, string, string?>? sendSmsCallback = null)
        {
            _daemon = daemon;
            _sendSmsCallback = sendSmsCallback;
            InitializeComponent();

            EventBus.Subscribe<ContactsUpdatedEvent>(OnContactsUpdated);
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceEvent);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceEvent);
            EventBus.Subscribe<DevicePairingChangedEvent>(OnDevicePairingChanged);

            RefreshDeviceDropdown(preserveSelection: false);
            LoadContactsForActiveDevice();
        }

        private void OnDeviceEvent(DeviceConnectedEvent e) => RefreshDevicesOnUiThread();
        private void OnDeviceEvent(DeviceDisconnectedEvent e) => RefreshDevicesOnUiThread();
        private void OnDevicePairingChanged(DevicePairingChangedEvent e) => RefreshDevicesOnUiThread();

        private void OnContactsUpdated(ContactsUpdatedEvent e)
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(() => OnContactsUpdated(e))); } catch { }
                return;
            }

            RefreshDeviceDropdown(preserveSelection: true);
            if (string.IsNullOrEmpty(e.DeviceId) || string.Equals(e.DeviceId, _activeDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                LoadContactsForActiveDevice();
            }
        }

        private void RefreshDevicesOnUiThread()
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(RefreshDevicesOnUiThread)); } catch { }
                return;
            }

            string prevId = _activeDeviceId;
            RefreshDeviceDropdown(preserveSelection: true);
            if (!string.Equals(prevId, _activeDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                LoadContactsForActiveDevice();
            }
            else
            {
                UpdateStatusStripText();
            }
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.DoubleBuffered = true;

            // ==================== Mental Export Accent Banner (strictly hidden in normal mode) ====================
            _pnlMentalBanner = new Panel
            {
                Dock = DockStyle.Top,
                Height = 46,
                BackColor = Color.FromArgb(239, 246, 255),
                Padding = new Padding(16, 6, 16, 6),
                Visible = false
            };
            _pnlMentalBanner.Paint += (s, e) =>
            {
                using var border = new Pen(Color.FromArgb(147, 197, 253));
                e.Graphics.DrawLine(border, 0, _pnlMentalBanner.Height - 1, _pnlMentalBanner.Width, _pnlMentalBanner.Height - 1);
                using var accent = new SolidBrush(Color.FromArgb(37, 99, 235));
                e.Graphics.FillRectangle(accent, 0, 0, 4, _pnlMentalBanner.Height);
            };

            var lblBanner = new Label
            {
                Text = "Export for Kerkenez Mental — Select people to share. Only display names and contact IDs are sent; phone numbers, emails, and photos are stripped.",
                Font = new Font("Segoe UI", 8.75F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 58, 138),
                AutoSize = false,
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };

            var pnlBannerRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                Padding = new Padding(8, 6, 0, 0),
                BackColor = Color.Transparent
            };

            _chkShowSelectedOnly = new CheckBox
            {
                Text = "Show selected only",
                AutoSize = true,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(30, 64, 175),
                Margin = new Padding(0, 2, 12, 0),
                Cursor = Cursors.Hand
            };
            _chkShowSelectedOnly.CheckedChanged += (s, e) => ApplyFilter();

            _lnkClearSelection = new LinkLabel
            {
                Text = "Clear selection",
                AutoSize = true,
                Font = new Font("Segoe UI", 8.5F),
                LinkColor = Color.FromArgb(29, 78, 216),
                Margin = new Padding(0, 3, 0, 0),
                Cursor = Cursors.Hand
            };
            _lnkClearSelection.LinkClicked += (s, e) =>
            {
                _selectedMentalUids.Clear();
                UpdateMentalFooter();
                ApplyFilter();
            };

            pnlBannerRight.Controls.Add(_chkShowSelectedOnly);
            pnlBannerRight.Controls.Add(_lnkClearSelection);
            _pnlMentalBanner.Controls.Add(lblBanner);
            _pnlMentalBanner.Controls.Add(pnlBannerRight);

            // ==================== Top Toolbar ====================
            var topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 54,
                BackColor = Color.White,
                Padding = new Padding(16, 10, 16, 10)
            };
            topBar.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
            };

            var lblDevice = new Label
            {
                Text = "Device:",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(71, 85, 105)
            };

            _cmbDevice = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = 24,
                Height = 28,
                Width = 195,
                DropDownWidth = 260,
                Font = new Font("Segoe UI", 9F),
                BackColor = Color.White
            };
            _cmbDevice.DrawItem += OnDrawComboBoxItem;
            _cmbDevice.SelectedIndexChanged += OnDeviceComboChanged;

            _txtSearch = new TextBox
            {
                Font = new Font("Segoe UI", 9F),
                PlaceholderText = "Search name, phone, email, or organization..."
            };
            _txtSearch.TextChanged += (s, e) => ApplyFilter();

            _exportMenu = new ContextMenuStrip();
            _exportMenu.Items.Add("Export as vCard 3.0 (.vcf)...", null, (s, e) => ExportContactsVcf(_visibleContacts, isSingle: false));
            _exportMenu.Items.Add("Export as CSV (.csv)...", null, (s, e) => ExportContactsCsv(_visibleContacts));

            _btnExport = new Button
            {
                Text = "Export ▾",
                Font = new Font("Segoe UI", 9F),
                Size = new Size(88, 28),
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnExport.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnExport.Click += (s, e) => _exportMenu.Show(_btnExport, new Point(0, _btnExport.Height));

            _btnRefresh = new Button
            {
                Text = "Refresh",
                Font = new Font("Segoe UI", 9F),
                Size = new Size(82, 28),
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnRefresh.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnRefresh.Click += async (s, e) => await RefreshContactsAsync();

            void LayoutTopBar()
            {
                int currentX = 16;
                int topY = 13;
                int comboH = 28;

                lblDevice.Location = new Point(currentX, 17);
                currentX += lblDevice.PreferredWidth + 6;

                _cmbDevice.Location = new Point(currentX, topY);
                _cmbDevice.Size = new Size(195, comboH);
                currentX += _cmbDevice.Width + 12;

                int rightBtnsWidth = _btnExport.Width + 8 + _btnRefresh.Width;
                int rightStart = Math.Max(currentX + 80, topBar.Width - rightBtnsWidth - 16);
                _btnExport.Location = new Point(rightStart, 12);
                _btnRefresh.Location = new Point(rightStart + _btnExport.Width + 8, 12);

                int searchW = Math.Max(60, rightStart - currentX - 12);
                _txtSearch.Location = new Point(currentX, topY);
                _txtSearch.Size = new Size(searchW, comboH);
            }

            topBar.Resize += (s, e) => LayoutTopBar();
            LayoutTopBar();

            topBar.Controls.Add(lblDevice);
            topBar.Controls.Add(_cmbDevice);
            topBar.Controls.Add(_txtSearch);
            topBar.Controls.Add(_btnExport);
            topBar.Controls.Add(_btnRefresh);

            // ==================== Mental Export Footer Bar (strictly hidden in normal mode) ====================
            _pnlMentalFooter = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 56,
                BackColor = Color.White,
                Padding = new Padding(16, 10, 16, 10),
                Visible = false
            };
            _pnlMentalFooter.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(203, 213, 225));
                e.Graphics.DrawLine(p, 0, 0, _pnlMentalFooter.Width, 0);
            };

            var pnlFooterLeft = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                Padding = new Padding(0, 1, 0, 0),
                BackColor = Color.Transparent
            };

            _lblMentalCount = new Label
            {
                Text = "0 selected",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                Margin = new Padding(0)
            };

            _lblMentalPrivacy = new Label
            {
                Text = "0 phone numbers · Display names only",
                Font = new Font("Segoe UI", 8F),
                ForeColor = Color.FromArgb(71, 85, 105),
                AutoSize = true,
                Margin = new Padding(0, 1, 0, 0)
            };

            pnlFooterLeft.Controls.Add(_lblMentalCount);
            pnlFooterLeft.Controls.Add(_lblMentalPrivacy);

            var pnlFooterRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                AutoSize = true,
                Padding = new Padding(0, 2, 0, 0),
                BackColor = Color.Transparent
            };

            _btnMentalApprove = new Button
            {
                Text = "Approve & Send to Kerkenez Mental (0)",
                AutoSize = true,
                MinimumSize = new Size(210, 32),
                Padding = new Padding(12, 4, 12, 4),
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                Enabled = false,
                Cursor = Cursors.Hand,
                Margin = new Padding(8, 0, 0, 0)
            };
            _btnMentalApprove.FlatAppearance.BorderSize = 0;
            _btnMentalApprove.Click += (s, e) => ApproveMentalExport();

            _btnMentalCancel = new Button
            {
                Text = "Cancel",
                Size = new Size(88, 32),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(51, 65, 85),
                Font = new Font("Segoe UI", 9F),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Margin = new Padding(0)
            };
            _btnMentalCancel.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnMentalCancel.Click += (s, e) => CancelMentalExport();

            pnlFooterRight.Controls.Add(_btnMentalApprove);
            pnlFooterRight.Controls.Add(_btnMentalCancel);

            _pnlMentalFooter.Controls.Add(pnlFooterLeft);
            _pnlMentalFooter.Controls.Add(pnlFooterRight);

            // ==================== Main Split Container ====================
            _splitContainer = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                FixedPanel = FixedPanel.Panel2,
                SplitterWidth = 5,
                BackColor = Color.FromArgb(241, 245, 249)
            };
            _splitContainer.SplitterMoved += OnSplitterMoved;

            // Left Pane: Status strip + owner-drawn contacts list
            _lblListStatus = new Label
            {
                Dock = DockStyle.Top,
                Height = 26,
                BackColor = Color.FromArgb(248, 250, 252),
                ForeColor = Color.FromArgb(100, 116, 139),
                Font = new Font("Segoe UI", 8F),
                Padding = new Padding(12, 0, 10, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "No paired devices."
            };
            _lblListStatus.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, _lblListStatus.Height - 1, _lblListStatus.Width, _lblListStatus.Height - 1);
            };

            _lstContacts = new ListBox
            {
                Dock = DockStyle.Fill,
                DrawMode = DrawMode.OwnerDrawVariable,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9F),
                IntegralHeight = false
            };
            _lstContacts.MeasureItem += (s, e) => e.ItemHeight = 58;
            _lstContacts.DrawItem += OnDrawContactItem;
            _lstContacts.MouseDown += OnContactsListMouseDown;
            _lstContacts.SelectedIndexChanged += (s, e) =>
            {
                if (_lstContacts.SelectedIndex >= 0 && _lstContacts.SelectedIndex < _visibleContacts.Count)
                {
                    ShowContactDetail(_visibleContacts[_lstContacts.SelectedIndex]);
                }
                else
                {
                    ShowContactDetail(null);
                }
            };

            _splitContainer.Panel1.Controls.Add(_lstContacts);
            _splitContainer.Panel1.Controls.Add(_lblListStatus);

            // Right Pane: Contact detail
            _pnlDetail = _splitContainer.Panel2;
            _pnlDetail.BackColor = Color.White;

            _lblEmptyDetail = new Label
            {
                Text = "Select a contact to view details.",
                Font = new Font("Segoe UI", 10F),
                ForeColor = Color.FromArgb(148, 163, 184),
                TextAlign = ContentAlignment.MiddleCenter,
                Dock = DockStyle.Fill
            };

            _pnlDetailScroll = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                Padding = new Padding(24, 20, 24, 20),
                BackColor = Color.White,
                Visible = false
            };

            _pnlDetail.Controls.Add(_pnlDetailScroll);
            _pnlDetail.Controls.Add(_lblEmptyDetail);

            // Add controls in docking order
            this.Controls.Add(_splitContainer);
            this.Controls.Add(topBar);
            this.Controls.Add(_pnlMentalBanner);
            this.Controls.Add(_pnlMentalFooter);

            this.VisibleChanged += (s, e) =>
            {
                if (this.Visible)
                {
                    this.BeginInvoke(new Action(ApplySavedRightPaneWidth));
                }
                else
                {
                    CommitSplitterWidth();
                }
            };

            this.Resize += (s, e) =>
            {
                if (this.Visible)
                {
                    ApplySavedRightPaneWidth();
                }
            };
        }

        // ==================== Mental Export Mode ====================

        public void BeginMentalExportSession(string? deviceId, Action<MentalExportSessionResult> onCompleted)
        {
            _mentalModeActive = true;
            _mentalCompletedCallback = onCompleted;
            _selectedMentalUids.Clear();
            _chkShowSelectedOnly.Checked = false;
            _pnlMentalBanner.Visible = true;
            _pnlMentalFooter.Visible = true;
            _btnExport.Visible = false;

            RefreshDeviceDropdown(preserveSelection: false);
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                SelectDeviceById(deviceId);
            }

            LoadContactsForActiveDevice();
            TryAutoSyncEmptyActiveDevice();
            UpdateMentalFooter();
            _lstContacts.Invalidate();
        }

        public void EndMentalExportSession()
        {
            _mentalModeActive = false;
            _mentalCompletedCallback = null;
            _selectedMentalUids.Clear();
            _chkShowSelectedOnly.Checked = false;
            _pnlMentalBanner.Visible = false;
            _pnlMentalFooter.Visible = false;
            _btnExport.Visible = true;
            ApplyFilter();
            _lstContacts.Invalidate();
        }

        internal bool SelectDeviceById(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            for (int i = 0; i < _cmbDevice.Items.Count; i++)
            {
                if (_cmbDevice.Items[i] is DeviceComboItem item &&
                    string.Equals(item.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _cmbDevice.SelectedIndex = i;
                    _activeDeviceId = item.DeviceId;
                    _activeDeviceName = item.DeviceName;
                    return true;
                }
            }
            return false;
        }

        internal void ToggleContactSelection(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid)) return;
            if (!_selectedMentalUids.Add(uid))
            {
                _selectedMentalUids.Remove(uid);
            }
            UpdateMentalFooter();
            if (_chkShowSelectedOnly.Checked)
            {
                ApplyFilter();
            }
            else
            {
                _lstContacts.Invalidate();
            }
        }

        internal void SetSearchText(string text)
        {
            _txtSearch.Text = text ?? string.Empty;
        }

        internal MentalExportPayload BuildApprovedPayload()
        {
            var selected = _deviceContacts
                .Where(c => _selectedMentalUids.Contains(c.Uid))
                .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Uid, StringComparer.Ordinal)
                .Select(c => new MentalExportContactItem
                {
                    Uid = c.Uid,
                    DisplayName = c.DisplayName
                })
                .ToList();

            return new MentalExportPayload
            {
                Schema = MentalExportPayload.SchemaId,
                ExportedAtUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                SourceDeviceId = _activeDeviceId,
                SourceDeviceName = _activeDeviceName,
                Contacts = selected
            };
        }

        internal void ApproveMentalExport()
        {
            if (!_mentalModeActive || _selectedMentalUids.Count == 0 || string.IsNullOrWhiteSpace(_activeDeviceId))
                return;

            var payload = BuildApprovedPayload();
            var cb = _mentalCompletedCallback;
            EndMentalExportSession();
            cb?.Invoke(MentalExportSessionResult.FromPayload(payload));
        }

        internal void CancelMentalExport()
        {
            if (!_mentalModeActive) return;
            var cb = _mentalCompletedCallback;
            EndMentalExportSession();
            cb?.Invoke(MentalExportSessionResult.Cancelled());
        }

        private void UpdateMentalFooter()
        {
            int count = _selectedMentalUids.Count;
            string devLabel = string.IsNullOrWhiteSpace(_activeDeviceName) ? "No device" : _activeDeviceName;
            _lblMentalCount.Text = string.IsNullOrWhiteSpace(_activeDeviceId)
                ? "No paired devices yet — pair a phone in Devices or Cancel"
                : $"{count} selected from {devLabel}";
            _lblMentalPrivacy.Text = "0 phone numbers · Display names only";
            _btnMentalApprove.Text = $"Approve & Send to Kerkenez Mental ({count})";
            _btnMentalApprove.Enabled = count > 0 && !string.IsNullOrWhiteSpace(_activeDeviceId);
        }

        private void TryAutoSyncEmptyActiveDevice()
        {
            if (string.IsNullOrWhiteSpace(_activeDeviceId) || _deviceContacts.Count > 0)
                return;
            if (!_autoRequestedEmptyDevices.Add(_activeDeviceId))
                return;

            var session = _daemon.ConnectionManager.ActiveSessions
                .FirstOrDefault(s => s.IsPaired && string.Equals(s.DeviceId, _activeDeviceId, StringComparison.OrdinalIgnoreCase));
            if (session != null)
            {
                _ = _daemon.ContactsPlugin.SyncContactsAsync(session, forceFullSync: false);
            }
        }

        // ==================== Data Loading & Filtering ====================

        public void RefreshView()
        {
            RefreshDeviceDropdown(preserveSelection: true);
            LoadContactsForActiveDevice();
        }

        private void RefreshDeviceDropdown(bool preserveSelection)
        {
            string prevId = preserveSelection ? _activeDeviceId : string.Empty;
            var paired = _daemon.PairingManager.PairedDevices
                .OrderBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var onlineIds = new HashSet<string>(
                _daemon.ConnectionManager.ActiveSessions.Select(s => s.DeviceId),
                StringComparer.OrdinalIgnoreCase);

            _isPopulatingDevices = true;
            try
            {
                _cmbDevice.BeginUpdate();
                _cmbDevice.Items.Clear();

                int selectIdx = -1;
                for (int i = 0; i < paired.Count; i++)
                {
                    var dev = paired[i];
                    var status = _daemon.ContactsPlugin.GetStatus(dev.DeviceId);
                    var item = new DeviceComboItem
                    {
                        DeviceId = dev.DeviceId,
                        DeviceName = string.IsNullOrWhiteSpace(dev.DeviceName) ? dev.DeviceId : dev.DeviceName,
                        IsOnline = onlineIds.Contains(dev.DeviceId),
                        ContactCount = status?.ContactCount ?? 0
                    };
                    _cmbDevice.Items.Add(item);

                    if (!string.IsNullOrEmpty(prevId) && string.Equals(dev.DeviceId, prevId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectIdx = i;
                    }
                }

                if (_cmbDevice.Items.Count > 0)
                {
                    if (selectIdx < 0) selectIdx = 0;
                    _cmbDevice.SelectedIndex = selectIdx;
                    if (_cmbDevice.Items[selectIdx] is DeviceComboItem selected)
                    {
                        _activeDeviceId = selected.DeviceId;
                        _activeDeviceName = selected.DeviceName;
                    }
                }
                else
                {
                    _activeDeviceId = string.Empty;
                    _activeDeviceName = string.Empty;
                }

                _cmbDevice.EndUpdate();
            }
            finally
            {
                _isPopulatingDevices = false;
            }
        }

        private void OnDeviceComboChanged(object? sender, EventArgs e)
        {
            if (_isPopulatingDevices) return;
            if (_cmbDevice.SelectedItem is not DeviceComboItem item) return;

            bool changed = !string.Equals(_activeDeviceId, item.DeviceId, StringComparison.OrdinalIgnoreCase);
            _activeDeviceId = item.DeviceId;
            _activeDeviceName = item.DeviceName;

            if (changed && _mentalModeActive)
            {
                // Keep Mental's payload strictly tied to one unambiguous sourceDeviceId
                _selectedMentalUids.Clear();
                UpdateMentalFooter();
            }

            if (changed)
            {
                LoadContactsForActiveDevice();
                if (_mentalModeActive)
                {
                    TryAutoSyncEmptyActiveDevice();
                }
            }
        }

        private void LoadContactsForActiveDevice()
        {
            _deviceContacts.Clear();

            if (!string.IsNullOrWhiteSpace(_activeDeviceId))
            {
                var cache = _daemon.ContactsStoreService.LoadContacts(_activeDeviceId);
                if (cache?.Contacts != null)
                {
                    _deviceContacts.AddRange(cache.Contacts
                        .Where(c => c != null)
                        .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(c => c.Uid, StringComparer.Ordinal));
                }
            }

            ApplyFilter();
            UpdateStatusStripText();
            if (_mentalModeActive)
            {
                UpdateMentalFooter();
            }
        }

        private void ApplyFilter()
        {
            string query = (_txtSearch.Text ?? string.Empty).Trim();
            string queryLower = query.ToLowerInvariant();
            string queryDigits = PhoneNumberNormalizer.Normalize(query);
            bool onlySelected = _mentalModeActive && _chkShowSelectedOnly.Checked;

            string? prevSelectedUid = _selectedContact?.Uid;
            _visibleContacts.Clear();

            foreach (var c in _deviceContacts)
            {
                if (onlySelected && !_selectedMentalUids.Contains(c.Uid))
                    continue;

                if (!string.IsNullOrEmpty(query))
                {
                    bool matched =
                        c.DisplayName.ToLowerInvariant().Contains(queryLower) ||
                        (!string.IsNullOrEmpty(c.Organization) && c.Organization.ToLowerInvariant().Contains(queryLower)) ||
                        (c.Emails != null && c.Emails.Any(em => em.Address.ToLowerInvariant().Contains(queryLower))) ||
                        (c.Phones != null && c.Phones.Any(p =>
                            p.RawNumber.ToLowerInvariant().Contains(queryLower) ||
                            (!string.IsNullOrEmpty(queryDigits) && p.NormalizedDigits.Contains(queryDigits, StringComparison.Ordinal))));

                    if (!matched) continue;
                }

                _visibleContacts.Add(c);
            }

            _lstContacts.BeginUpdate();
            _lstContacts.Items.Clear();
            foreach (var c in _visibleContacts)
            {
                _lstContacts.Items.Add(c);
            }
            _lstContacts.EndUpdate();

            if (!string.IsNullOrEmpty(prevSelectedUid))
            {
                int idx = _visibleContacts.FindIndex(c => string.Equals(c.Uid, prevSelectedUid, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    _lstContacts.SelectedIndex = idx;
                    return;
                }
            }

            if (_visibleContacts.Count > 0)
            {
                _lstContacts.SelectedIndex = 0;
            }
            else
            {
                ShowContactDetail(null);
            }
        }

        private void UpdateStatusStripText()
        {
            if (string.IsNullOrWhiteSpace(_activeDeviceId))
            {
                _lblListStatus.Text = _mentalModeActive
                    ? "No paired devices yet — pair a phone in Devices or Cancel."
                    : "No paired devices. Pair a phone in Devices to sync contacts.";
                return;
            }

            var status = _daemon.ContactsPlugin.GetStatus(_activeDeviceId);
            if (status?.IsSyncing == true)
            {
                _lblListStatus.Text = $"Syncing contacts from {_activeDeviceName}...";
                return;
            }

            if (!string.IsNullOrWhiteSpace(status?.LastError))
            {
                _lblListStatus.Text = status.LastError;
                return;
            }

            if (_deviceContacts.Count == 0)
            {
                _lblListStatus.Text = "No cached contacts. Open KDE Connect on Android, select this PC, and approve the Contacts plugin permission prompt.";
                return;
            }

            string synced = status != null && status.LastSyncedUnixMs > 0
                ? $"Synced {DateTimeOffset.FromUnixTimeMilliseconds(status.LastSyncedUnixMs).LocalDateTime:HH:mm}"
                : "Cached";
            _lblListStatus.Text = $"{_visibleContacts.Count} of {_deviceContacts.Count} contacts · {synced}";
        }

        private async System.Threading.Tasks.Task RefreshContactsAsync()
        {
            if (string.IsNullOrWhiteSpace(_activeDeviceId)) return;

            var session = _daemon.ConnectionManager.ActiveSessions
                .FirstOrDefault(s => s.IsPaired && string.Equals(s.DeviceId, _activeDeviceId, StringComparison.OrdinalIgnoreCase));

            if (session == null)
            {
                MessageBox.Show(this, $"{_activeDeviceName} is currently offline.", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            await _daemon.ContactsPlugin.SyncContactsAsync(session, forceFullSync: false);
        }

        // ==================== Detail Pane ====================

        private void ShowContactDetail(ContactEntry? contact)
        {
            _selectedContact = contact;

            if (contact == null)
            {
                _lblEmptyDetail.Visible = true;
                _pnlDetailScroll.Visible = false;
                return;
            }

            _lblEmptyDetail.Visible = false;
            _pnlDetailScroll.Visible = true;

            _pnlDetailScroll.SuspendLayout();
            while (_pnlDetailScroll.Controls.Count > 0)
            {
                var ctrl = _pnlDetailScroll.Controls[0];
                _pnlDetailScroll.Controls.RemoveAt(0);
                ctrl.Dispose();
            }

            int contentW = Math.Max(260, _pnlDetail.Width - 64);

            var lblName = new Label
            {
                Text = contact.DisplayName,
                Font = new Font("Segoe UI", 16F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                MaximumSize = new Size(contentW, 0),
                Margin = new Padding(0, 0, 0, 4)
            };
            _pnlDetailScroll.Controls.Add(lblName);

            if (!string.IsNullOrWhiteSpace(contact.Organization))
            {
                _pnlDetailScroll.Controls.Add(new Label
                {
                    Text = contact.Organization,
                    Font = new Font("Segoe UI", 9.5F),
                    ForeColor = Color.FromArgb(100, 116, 139),
                    AutoSize = true,
                    MaximumSize = new Size(contentW, 0),
                    Margin = new Padding(0, 0, 0, 14)
                });
            }
            else
            {
                lblName.Margin = new Padding(0, 0, 0, 14);
            }

            if (contact.Phones != null && contact.Phones.Count > 0)
            {
                _pnlDetailScroll.Controls.Add(CreateDetailSectionLabel("Phone Numbers"));
                foreach (var phone in contact.Phones)
                {
                    var row = new Panel
                    {
                        Width = contentW,
                        Height = 46,
                        BackColor = Color.FromArgb(248, 250, 252),
                        Margin = new Padding(0, 0, 0, 6)
                    };
                    row.Paint += (s, e) =>
                    {
                        using var p = new Pen(Color.FromArgb(226, 232, 240));
                        e.Graphics.DrawRectangle(p, 0, 0, row.Width - 1, row.Height - 1);
                    };

                    var lblNum = new Label
                    {
                        Text = phone.RawNumber,
                        Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(15, 23, 42),
                        Location = new Point(12, 6),
                        AutoSize = true
                    };
                    var lblType = new Label
                    {
                        Text = phone.TypeLabel,
                        Font = new Font("Segoe UI", 8F),
                        ForeColor = Color.FromArgb(100, 116, 139),
                        Location = new Point(12, 25),
                        AutoSize = true
                    };

                    var btnCopy = CreateSmallActionButton("Copy", row.Width - 68, 9, 56);
                    string rawCopy = phone.RawNumber;
                    btnCopy.Click += (s, e) => NativeMethods.TrySetClipboardText(rawCopy);

                    row.Controls.Add(lblNum);
                    row.Controls.Add(lblType);
                    row.Controls.Add(btnCopy);

                    if (!_mentalModeActive && _sendSmsCallback != null)
                    {
                        var btnSms = CreateSmallActionButton("Send SMS", row.Width - 154, 9, 80);
                        string devId = _activeDeviceId;
                        string name = contact.DisplayName;
                        btnSms.Click += (s, e) => _sendSmsCallback(devId, rawCopy, name);
                        row.Controls.Add(btnSms);
                    }

                    _pnlDetailScroll.Controls.Add(row);
                }
            }

            if (contact.Emails != null && contact.Emails.Count > 0)
            {
                _pnlDetailScroll.Controls.Add(CreateDetailSectionLabel("Email Addresses"));
                foreach (var email in contact.Emails)
                {
                    var row = new Panel
                    {
                        Width = contentW,
                        Height = 46,
                        BackColor = Color.FromArgb(248, 250, 252),
                        Margin = new Padding(0, 0, 0, 6)
                    };
                    row.Paint += (s, e) =>
                    {
                        using var p = new Pen(Color.FromArgb(226, 232, 240));
                        e.Graphics.DrawRectangle(p, 0, 0, row.Width - 1, row.Height - 1);
                    };

                    var lblEmail = new Label
                    {
                        Text = email.Address,
                        Font = new Font("Segoe UI", 9.25F),
                        ForeColor = Color.FromArgb(15, 23, 42),
                        Location = new Point(12, 6),
                        AutoSize = true
                    };
                    var lblType = new Label
                    {
                        Text = email.TypeLabel,
                        Font = new Font("Segoe UI", 8F),
                        ForeColor = Color.FromArgb(100, 116, 139),
                        Location = new Point(12, 25),
                        AutoSize = true
                    };

                    var btnCopy = CreateSmallActionButton("Copy", row.Width - 68, 9, 56);
                    string addrCopy = email.Address;
                    btnCopy.Click += (s, e) => NativeMethods.TrySetClipboardText(addrCopy);

                    row.Controls.Add(lblEmail);
                    row.Controls.Add(lblType);
                    row.Controls.Add(btnCopy);
                    _pnlDetailScroll.Controls.Add(row);
                }
            }

            if (!_mentalModeActive)
            {
                var btnExportSingle = new Button
                {
                    Text = "Export Contact (.vcf)...",
                    AutoSize = true,
                    Height = 32,
                    Padding = new Padding(10, 4, 10, 4),
                    BackColor = Color.White,
                    FlatStyle = FlatStyle.Flat,
                    Cursor = Cursors.Hand,
                    Margin = new Padding(0, 14, 0, 0)
                };
                btnExportSingle.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
                var captured = contact;
                btnExportSingle.Click += (s, e) => ExportContactsVcf(new[] { captured }, isSingle: true);
                _pnlDetailScroll.Controls.Add(btnExportSingle);
            }

            _pnlDetailScroll.ResumeLayout();
        }

        private static Label CreateDetailSectionLabel(string text)
        {
            return new Label
            {
                Text = text,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(71, 85, 105),
                AutoSize = true,
                Margin = new Padding(0, 10, 0, 6)
            };
        }

        private static Button CreateSmallActionButton(string text, int x, int y, int width)
        {
            var btn = new Button
            {
                Text = text,
                Location = new Point(Math.Max(120, x), y),
                Size = new Size(width, 28),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(30, 41, 59),
                Font = new Font("Segoe UI", 8.25F),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            return btn;
        }

        // ==================== Exports ====================

        private void ExportContactsVcf(IReadOnlyList<ContactEntry> contacts, bool isSingle)
        {
            if (contacts == null || contacts.Count == 0) return;

            string defaultName = isSingle
                ? SanitizeFileName(contacts[0].DisplayName) + ".vcf"
                : $"{SanitizeFileName(_activeDeviceName)}-contacts.vcf";

            using var dlg = new SaveFileDialog
            {
                Title = "Export Contacts (vCard 3.0)",
                Filter = "vCard Files (*.vcf)|*.vcf",
                FileName = defaultName
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                File.WriteAllText(dlg.FileName, VCardCodec.ExportToVcf3(contacts), new UTF8Encoding(false));
            }
        }

        private void ExportContactsCsv(IReadOnlyList<ContactEntry> contacts)
        {
            if (contacts == null || contacts.Count == 0) return;

            using var dlg = new SaveFileDialog
            {
                Title = "Export Contacts (CSV)",
                Filter = "CSV Files (*.csv)|*.csv",
                FileName = $"{SanitizeFileName(_activeDeviceName)}-contacts.csv"
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                File.WriteAllBytes(dlg.FileName, VCardCodec.ExportToCsvBytes(contacts));
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "contacts";
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name.Trim())
            {
                sb.Append(invalid.Contains(c) ? '_' : c);
            }
            return sb.ToString();
        }

        // ==================== Owner-Drawn List & Combo ====================

        private void OnContactsListMouseDown(object? sender, MouseEventArgs e)
        {
            if (!_mentalModeActive || e.Button != MouseButtons.Left) return;

            int idx = _lstContacts.IndexFromPoint(e.Location);
            if (idx < 0 || idx >= _visibleContacts.Count) return;

            // Clicking the left checkbox hit zone toggles selection without blocking row inspection
            if (e.X <= 36)
            {
                ToggleContactSelection(_visibleContacts[idx].Uid);
            }
        }

        private void OnDrawComboBoxItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || sender is not ComboBox cmb) return;
            e.DrawBackground();

            bool isSelected = (e.State & DrawItemState.Selected) != 0;
            Color textColor = isSelected ? SystemColors.HighlightText : Color.FromArgb(30, 41, 59);
            string text = cmb.Items[e.Index]?.ToString() ?? string.Empty;

            using var br = new SolidBrush(textColor);
            using var sf = new StringFormat
            {
                LineAlignment = StringAlignment.Center,
                Alignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            e.Graphics.DrawString(text, cmb.Font, br, new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 10, e.Bounds.Height), sf);
            e.DrawFocusRectangle();
        }

        private void OnDrawContactItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _visibleContacts.Count) return;

            var contact = _visibleContacts[e.Index];
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            bool isRowSelected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            var bounds = e.Bounds;

            using (var bg = new SolidBrush(isRowSelected ? Color.FromArgb(235, 245, 255) : Color.White))
            {
                g.FillRectangle(bg, bounds);
            }

            if (isRowSelected)
            {
                using var bar = new SolidBrush(Color.FromArgb(0, 102, 204));
                g.FillRectangle(bar, new Rectangle(bounds.X, bounds.Y, 3, bounds.Height));
            }

            using (var line = new Pen(Color.FromArgb(241, 245, 249)))
            {
                g.DrawLine(line, bounds.X + 12, bounds.Bottom - 1, bounds.Right - 12, bounds.Bottom - 1);
            }

            int xOffset = bounds.X + 12;

            if (_mentalModeActive)
            {
                bool isChecked = _selectedMentalUids.Contains(contact.Uid);
                var chkRect = new Rectangle(xOffset, bounds.Y + (bounds.Height - 16) / 2, 16, 16);
                ControlPaint.DrawCheckBox(g, chkRect, isChecked ? ButtonState.Checked : ButtonState.Normal);
                xOffset += 26;
            }

            var avatarRect = new Rectangle(xOffset, bounds.Y + 11, 36, 36);
            using (var avBrush = new SolidBrush(Color.FromArgb(224, 242, 254)))
            {
                g.FillEllipse(avBrush, avatarRect);
            }

            string initial = GetInitials(contact.DisplayName);
            using (var avText = new SolidBrush(Color.FromArgb(3, 105, 161)))
            using (var avFont = new Font("Segoe UI", 9.5F, FontStyle.Bold))
            using (var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(initial, avFont, avText, avatarRect, sfCenter);
            }

            int textX = xOffset + 46;
            int textW = Math.Max(40, bounds.Right - textX - 12);

            using (var titleFont = new Font("Segoe UI", 9.5F, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(Color.FromArgb(15, 23, 42)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(contact.DisplayName, titleFont, titleBrush, new Rectangle(textX, bounds.Y + 9, textW, 20), sf);
            }

            string subText = contact.Phones?.FirstOrDefault()?.RawNumber
                             ?? contact.Emails?.FirstOrDefault()?.Address
                             ?? contact.Organization
                             ?? string.Empty;

            using (var subFont = new Font("Segoe UI", 8.5F))
            using (var subBrush = new SolidBrush(Color.FromArgb(100, 116, 139)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(subText, subFont, subBrush, new Rectangle(textX, bounds.Y + 30, textW, 18), sf);
            }
        }

        private static string GetInitials(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName)) return "#";
            var parts = displayName.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return (char.ToUpperInvariant(parts[0][0]).ToString() + char.ToUpperInvariant(parts[parts.Length - 1][0]).ToString());
            }
            return char.ToUpperInvariant(parts[0][0]).ToString();
        }

        // ==================== Splitter Persistence ====================

        public void ApplySavedRightPaneWidth()
        {
            if (_splitContainer == null || _splitContainer.Width <= 100) return;

            int rightWidth = _daemon.ConfigService.Settings.SharedRightPaneWidth;
            if (rightWidth < 200 || rightWidth > 2000) rightWidth = 520;

            int available = _splitContainer.Width - _splitContainer.SplitterWidth;
            if (available <= 100) return;

            int minLeft = Math.Min(220, available / 3);
            int minRight = Math.Min(260, available / 3);
            int targetLeft = Math.Clamp(available - rightWidth, minLeft, available - minRight);

            if (targetLeft > 0 && targetLeft < available && _splitContainer.SplitterDistance != targetLeft)
            {
                try
                {
                    _isApplyingSplitter = true;
                    _splitContainer.SplitterDistance = targetLeft;
                }
                catch { }
                finally
                {
                    _isApplyingSplitter = false;
                }
            }
        }

        private void OnSplitterMoved(object? sender, SplitterEventArgs e)
        {
            if (_isApplyingSplitter || _splitContainer.Width <= 100) return;

            _splitterSaveTimer?.Stop();
            _splitterSaveTimer?.Dispose();
            _splitterSaveTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _splitterSaveTimer.Tick += (s, args) =>
            {
                _splitterSaveTimer?.Stop();
                _splitterSaveTimer?.Dispose();
                _splitterSaveTimer = null;
                CommitSplitterWidth();
            };
            _splitterSaveTimer.Start();
        }

        private void CommitSplitterWidth()
        {
            if (_splitContainer == null || _splitContainer.Width <= 100) return;
            int currentRightWidth = _splitContainer.Width - _splitContainer.SplitterDistance - _splitContainer.SplitterWidth;
            if (currentRightWidth < 150) return;

            if (_daemon.ConfigService.Settings.SharedRightPaneWidth != currentRightWidth)
            {
                _daemon.ConfigService.Settings.SharedRightPaneWidth = currentRightWidth;
                _daemon.ConfigService.SaveConfig();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EventBus.Unsubscribe<ContactsUpdatedEvent>(OnContactsUpdated);
                EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceEvent);
                EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceEvent);
                EventBus.Unsubscribe<DevicePairingChangedEvent>(OnDevicePairingChanged);

                _exportMenu?.Dispose();
                if (_splitterSaveTimer != null)
                {
                    _splitterSaveTimer.Stop();
                    _splitterSaveTimer.Dispose();
                    _splitterSaveTimer = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}
