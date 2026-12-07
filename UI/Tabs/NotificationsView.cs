using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Tabs
{
    public class NotificationsView : UserControl
    {
        private readonly ConnectDaemonService _daemon;

        public class DeviceFilterItem
        {
            public string DeviceId { get; set; } = "";
            public string DisplayName { get; set; } = "All Devices";
            public override string ToString() => DisplayName;
        }

        private ComboBox _cmbDeviceFilter = null!;
        private ComboBox _cmbAppFilter = null!;
        private TextBox _txtSearch = null!;
        private Button _btnRefresh = null!;
        private Button _btnClearAll = null!;

        private SplitContainer _splitContainer = null!;
        private bool _isApplyingSplitter = false;
        private System.Windows.Forms.Timer? _splitterSaveTimer;

        private Panel _leftMasterPanel = null!;
        private Panel _rightDetailPanel = null!;
        private ListBox _lstItems = null!;

        // Detail pane controls
        private Panel _pnlDetailContent = null!;
        private Label _lblEmptyDetail = null!;
        private Label _lblDetailAppBadge = null!;
        private Label _lblDetailDevice = null!;
        private Label _lblDetailTime = null!;
        private Label _lblDetailTitle = null!;
        private TextBox _txtDetailBody = null!;
        private Button _btnDismissOnPhone = null!;
        private Button _btnCopyText = null!;
        private Button _btnDeleteFromPc = null!;
        private Panel _pnlReplyContainer = null!;
        private TextBox _txtReplyMessage = null!;
        private Button _btnSendReply = null!;

        private readonly List<NotificationItem> _allNotifications = new();
        private readonly List<NotificationItem> _filteredNotifications = new();
        private NotificationItem? _selectedItem;

        public NotificationsView(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            InitializeComponent();

            EventBus.Subscribe<NotificationReceivedEvent>(OnNotificationReceived);
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Subscribe<DevicePairingChangedEvent>(OnDevicePairingChanged);

            LoadInitialNotifications();
        }

        private void OnDeviceConnected(DeviceConnectedEvent e) => RefreshFiltersOnUiThread();
        private void OnDeviceDisconnected(DeviceDisconnectedEvent e) => RefreshFiltersOnUiThread();
        private void OnDevicePairingChanged(DevicePairingChangedEvent e) => RefreshFiltersOnUiThread();

        private void RefreshFiltersOnUiThread()
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(RefreshFiltersOnUiThread)); } catch { }
                return;
            }
            PopulateDeviceFilter();
            PopulateAppFilter();
            ApplyFilter();
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.DoubleBuffered = true;

            // ==================== 1. Top Filter & Action Bar ====================
            var topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 54,
                BackColor = Color.White,
                Padding = new Padding(16, 10, 16, 10)
            };

            // Subtle bottom border for top bar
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

            _cmbDeviceFilter = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = 24,
                Height = 28,
                Width = 150,
                DropDownWidth = 220,
                Font = new Font("Segoe UI", 9F),
                BackColor = Color.White
            };
            _cmbDeviceFilter.DrawItem += OnDrawComboBoxItem;
            _cmbDeviceFilter.SelectedIndexChanged += (s, e) =>
            {
                PopulateAppFilter();
                ApplyFilter();
            };

            var lblApp = new Label
            {
                Text = "App:",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(71, 85, 105)
            };

            _cmbAppFilter = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = 24,
                Height = 28,
                Width = 150,
                DropDownWidth = 240,
                Font = new Font("Segoe UI", 9F),
                BackColor = Color.White
            };
            _cmbAppFilter.DrawItem += OnDrawComboBoxItem;
            _cmbAppFilter.SelectedIndexChanged += (s, e) => ApplyFilter();

            _txtSearch = new TextBox
            {
                Font = new Font("Segoe UI", 9F),
                PlaceholderText = "🔍  Search notifications..."
            };
            _txtSearch.TextChanged += (s, e) => ApplyFilter();

            _btnRefresh = new Button
            {
                Text = "🔄  Refresh",
                Font = new Font("Segoe UI", 9F),
                Size = new Size(95, 28),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnRefresh.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnRefresh.Click += async (s, e) => await RefreshFromPhoneAsync();

            _btnClearAll = new Button
            {
                Text = "🗑  Clear All",
                Font = new Font("Segoe UI", 9F),
                Size = new Size(95, 28),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnClearAll.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnClearAll.Click += (s, e) =>
            {
                _daemon.NotificationPlugin.ClearAll();
                _allNotifications.Clear();
                ApplyFilter();
                ShowDetail(null);
            };

            void LayoutTopBar()
            {
                int currentX = 16;
                int topY = 13;
                int comboH = 28;

                lblDevice.Location = new Point(currentX, 17);
                currentX += lblDevice.PreferredWidth + 6;

                _cmbDeviceFilter.Location = new Point(currentX, topY);
                _cmbDeviceFilter.Size = new Size(150, comboH);
                currentX += _cmbDeviceFilter.Width + 12;

                lblApp.Location = new Point(currentX, 17);
                currentX += lblApp.PreferredWidth + 6;

                _cmbAppFilter.Location = new Point(currentX, topY);
                _cmbAppFilter.Size = new Size(150, comboH);
                currentX += _cmbAppFilter.Width + 12;

                int rightBtnsWidth = 205;
                int rightStart = Math.Max(currentX + 80, topBar.Width - rightBtnsWidth - 16);
                _btnRefresh.Location = new Point(rightStart, topY);
                _btnClearAll.Location = new Point(rightStart + _btnRefresh.Width + 8, topY);

                int searchW = Math.Max(60, rightStart - currentX - 12);
                _txtSearch.Location = new Point(currentX, topY);
                _txtSearch.Size = new Size(searchW, comboH);
            }

            topBar.Resize += (s, e) => LayoutTopBar();
            LayoutTopBar();

            topBar.Controls.Add(lblDevice);
            topBar.Controls.Add(_cmbDeviceFilter);
            topBar.Controls.Add(lblApp);
            topBar.Controls.Add(_cmbAppFilter);
            topBar.Controls.Add(_txtSearch);
            topBar.Controls.Add(_btnRefresh);
            topBar.Controls.Add(_btnClearAll);

            // ==================== 2. Main Master-Detail Split Container ====================
            _splitContainer = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                FixedPanel = FixedPanel.Panel2,
                SplitterWidth = 5,
                BackColor = Color.FromArgb(241, 245, 249)
            };
            _splitContainer.SplitterMoved += OnSplitterMoved;

            // Master List Panel
            _leftMasterPanel = _splitContainer.Panel1;
            _leftMasterPanel.BackColor = Color.White;
            _leftMasterPanel.Padding = new Padding(0);

            _lstItems = new ListBox
            {
                Dock = DockStyle.Fill,
                DrawMode = DrawMode.OwnerDrawVariable,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9F),
                IntegralHeight = false
            };
            _lstItems.MeasureItem += OnMeasureNotificationItem;
            _lstItems.DrawItem += OnDrawNotificationItem;
            _lstItems.SelectedIndexChanged += (s, e) =>
            {
                if (_lstItems.SelectedIndex >= 0 && _lstItems.SelectedIndex < _filteredNotifications.Count)
                {
                    ShowDetail(_filteredNotifications[_lstItems.SelectedIndex]);
                }
                else
                {
                    ShowDetail(null);
                }
            };
            _leftMasterPanel.Controls.Add(_lstItems);

            // Detail Panel
            _rightDetailPanel = _splitContainer.Panel2;
            _rightDetailPanel.BackColor = Color.FromArgb(248, 249, 250);
            _rightDetailPanel.Padding = new Padding(16);

            InitializeDetailPane();

            this.Controls.Add(_splitContainer);
            this.Controls.Add(topBar);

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
                _btnRefresh.Location = new Point(Math.Max(440, topBar.Width - 215), 12);
                _btnClearAll.Location = new Point(Math.Max(545, topBar.Width - 110), 12);
                if (this.Visible)
                {
                    ApplySavedRightPaneWidth();
                }
            };
        }

        private void InitializeDetailPane()
        {
            _lblEmptyDetail = new Label
            {
                Text = "Select a notification to view full details and actions.",
                Font = new Font("Segoe UI", 10F, FontStyle.Regular),
                ForeColor = Color.FromArgb(148, 163, 184),
                TextAlign = ContentAlignment.MiddleCenter,
                Dock = DockStyle.Fill
            };
            _rightDetailPanel.Controls.Add(_lblEmptyDetail);

            _pnlDetailContent = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.White,
                Visible = false,
                Padding = new Padding(18)
            };

            // Card border for detail view
            _pnlDetailContent.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawRectangle(p, 0, 0, _pnlDetailContent.Width - 1, _pnlDetailContent.Height - 1);
            };

            // Badge + Device + Time row
            var topMetaFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 32,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false
            };

            _lblDetailAppBadge = new Label
            {
                Text = "WhatsApp",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(21, 128, 61),
                BackColor = Color.FromArgb(220, 252, 231),
                Padding = new Padding(6, 2, 6, 2),
                AutoSize = true,
                Margin = new Padding(0, 0, 8, 0)
            };

            _lblDetailDevice = new Label
            {
                Text = "Galaxy A55 5G",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                Margin = new Padding(0, 4, 8, 0)
            };

            _lblDetailTime = new Label
            {
                Text = "14:51",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(148, 163, 184),
                AutoSize = true,
                Margin = new Padding(0, 4, 0, 0)
            };

            topMetaFlow.Controls.Add(_lblDetailAppBadge);
            topMetaFlow.Controls.Add(_lblDetailDevice);
            topMetaFlow.Controls.Add(_lblDetailTime);

            // Title
            _lblDetailTitle = new Label
            {
                Dock = DockStyle.Top,
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = false,
                Height = 32,
                TextAlign = ContentAlignment.MiddleLeft
            };

            // Action Buttons Row
            var actionFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 40,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 6, 0, 6)
            };

            _btnDismissOnPhone = new Button
            {
                Text = "📱 Dismiss on Phone",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(185, 28, 28),
                BackColor = Color.FromArgb(254, 242, 242),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(140, 30),
                Cursor = Cursors.Hand,
                Margin = new Padding(0, 0, 8, 0)
            };
            _btnDismissOnPhone.FlatAppearance.BorderColor = Color.FromArgb(254, 202, 202);
            _btnDismissOnPhone.Click += async (s, e) =>
            {
                if (_selectedItem != null)
                {
                    var session = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(sess => string.Equals(sess.DeviceId, _selectedItem.DeviceId, StringComparison.OrdinalIgnoreCase));
                    if (session != null)
                    {
                        await _daemon.NotificationPlugin.DismissNotificationAsync(session, _selectedItem.Id);
                    }
                    _allNotifications.Remove(_selectedItem);
                    ApplyFilter();
                    ShowDetail(null);
                }
            };

            _btnCopyText = new Button
            {
                Text = "📋 Copy Text",
                Font = new Font("Segoe UI", 8.5F),
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(95, 30),
                Cursor = Cursors.Hand,
                Margin = new Padding(0, 0, 8, 0)
            };
            _btnCopyText.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnCopyText.Click += (s, e) =>
            {
                if (_selectedItem != null && !string.IsNullOrEmpty(_selectedItem.Text))
                {
                    Clipboard.SetText($"{_selectedItem.Title}\n{_selectedItem.Text}");
                }
            };

            _btnDeleteFromPc = new Button
            {
                Text = "🗑 Delete",
                Font = new Font("Segoe UI", 8.5F),
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(75, 30),
                Cursor = Cursors.Hand
            };
            _btnDeleteFromPc.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _btnDeleteFromPc.Click += (s, e) =>
            {
                if (_selectedItem != null)
                {
                    _allNotifications.Remove(_selectedItem);
                    ApplyFilter();
                    ShowDetail(null);
                }
            };

            actionFlow.Controls.Add(_btnDismissOnPhone);
            actionFlow.Controls.Add(_btnCopyText);
            actionFlow.Controls.Add(_btnDeleteFromPc);

            // Message Body
            _txtDetailBody = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                BackColor = Color.FromArgb(248, 250, 252),
                Font = new Font("Segoe UI", 9.5F),
                ForeColor = Color.FromArgb(30, 41, 59),
                BorderStyle = BorderStyle.FixedSingle,
                ScrollBars = ScrollBars.Vertical
            };

            // Quick Reply Container
            _pnlReplyContainer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 44,
                Visible = false,
                Padding = new Padding(0, 8, 0, 0)
            };

            _txtReplyMessage = new TextBox
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9.5F),
                PlaceholderText = "Type a quick reply to this notification..."
            };
            _txtReplyMessage.KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    e.SuppressKeyPress = true;
                    await SendQuickReplyAsync();
                }
            };

            _btnSendReply = new Button
            {
                Dock = DockStyle.Right,
                Text = "Reply",
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(0, 102, 204),
                FlatStyle = FlatStyle.Flat,
                Width = 80,
                Cursor = Cursors.Hand
            };
            _btnSendReply.FlatAppearance.BorderSize = 0;
            _btnSendReply.Click += async (s, e) => await SendQuickReplyAsync();

            _pnlReplyContainer.Controls.Add(_txtReplyMessage);
            _pnlReplyContainer.Controls.Add(_btnSendReply);

            _pnlDetailContent.Controls.Add(_txtDetailBody);
            _pnlDetailContent.Controls.Add(_pnlReplyContainer);
            _pnlDetailContent.Controls.Add(actionFlow);
            _pnlDetailContent.Controls.Add(_lblDetailTitle);
            _pnlDetailContent.Controls.Add(topMetaFlow);

            _rightDetailPanel.Controls.Add(_pnlDetailContent);
        }

        private async System.Threading.Tasks.Task SendQuickReplyAsync()
        {
            if (_selectedItem == null || string.IsNullOrWhiteSpace(_selectedItem.RequestReplyId) || string.IsNullOrWhiteSpace(_txtReplyMessage.Text))
            {
                return;
            }

            var session = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => string.Equals(s.DeviceId, _selectedItem.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (session != null)
            {
                await _daemon.NotificationPlugin.ReplyNotificationAsync(session, _selectedItem.RequestReplyId, _txtReplyMessage.Text.Trim());
                _txtReplyMessage.Clear();
                MessageBox.Show("Reply sent!", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void ShowDetail(NotificationItem? item)
        {
            _selectedItem = item;
            if (item == null)
            {
                _lblEmptyDetail.Visible = true;
                _pnlDetailContent.Visible = false;
                return;
            }

            _lblEmptyDetail.Visible = false;
            _pnlDetailContent.Visible = true;

            var (badgeBg, badgeFg) = GetAppBadgeColors(item.AppName);
            _lblDetailAppBadge.Text = item.AppName;
            _lblDetailAppBadge.BackColor = badgeBg;
            _lblDetailAppBadge.ForeColor = badgeFg;

            _lblDetailDevice.Text = GetDeviceDisplayName(item.DeviceId, item.DeviceName);
            _lblDetailTime.Text = item.Timestamp.ToString("HH:mm:ss");
            _lblDetailTitle.Text = item.Title;
            _txtDetailBody.Text = item.Text;

            _pnlReplyContainer.Visible = !string.IsNullOrEmpty(item.RequestReplyId);
        }

        private void LoadInitialNotifications()
        {
            _allNotifications.Clear();
            foreach (var n in _daemon.NotificationPlugin.GetActiveNotifications())
            {
                if (string.IsNullOrWhiteSpace(n.DeviceName) || string.Equals(n.DeviceName, "Android Device", StringComparison.OrdinalIgnoreCase))
                {
                    n.DeviceName = GetDeviceDisplayName(n.DeviceId, n.DeviceName);
                }
                _allNotifications.Add(n);
            }
            PopulateDeviceFilter();
            PopulateAppFilter();
            ApplyFilter();
        }

        private void PopulateDeviceFilter()
        {
            var currentSelection = _cmbDeviceFilter.SelectedItem as DeviceFilterItem;
            string currentId = currentSelection?.DeviceId ?? "";

            _cmbDeviceFilter.BeginUpdate();
            _cmbDeviceFilter.Items.Clear();

            _cmbDeviceFilter.Items.Add(new DeviceFilterItem { DeviceId = "", DisplayName = "All Devices" });

            var addedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Paired devices
            foreach (var dev in _daemon.PairingManager.PairedDevices)
            {
                if (!string.IsNullOrEmpty(dev.DeviceId) && addedIds.Add(dev.DeviceId))
                {
                    string name = !string.IsNullOrWhiteSpace(dev.DeviceName) ? dev.DeviceName : dev.DeviceId;
                    _cmbDeviceFilter.Items.Add(new DeviceFilterItem { DeviceId = dev.DeviceId, DisplayName = name });
                }
            }

            // 2. Active sessions
            foreach (var s in _daemon.ConnectionManager.ActiveSessions)
            {
                if (!string.IsNullOrEmpty(s.DeviceId) && addedIds.Add(s.DeviceId))
                {
                    string name = !string.IsNullOrWhiteSpace(s.DeviceName) ? s.DeviceName : s.DeviceId;
                    _cmbDeviceFilter.Items.Add(new DeviceFilterItem { DeviceId = s.DeviceId, DisplayName = name });
                }
            }

            // 3. Known notifications
            foreach (var notif in _allNotifications)
            {
                if (!string.IsNullOrEmpty(notif.DeviceId) && addedIds.Add(notif.DeviceId))
                {
                    string name = GetDeviceDisplayName(notif.DeviceId, notif.DeviceName);
                    _cmbDeviceFilter.Items.Add(new DeviceFilterItem { DeviceId = notif.DeviceId, DisplayName = name });
                }
            }

            int selectIdx = 0;
            if (!string.IsNullOrEmpty(currentId))
            {
                for (int i = 0; i < _cmbDeviceFilter.Items.Count; i++)
                {
                    if (_cmbDeviceFilter.Items[i] is DeviceFilterItem item && string.Equals(item.DeviceId, currentId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectIdx = i;
                        break;
                    }
                }
            }

            _cmbDeviceFilter.SelectedIndex = selectIdx;
            _cmbDeviceFilter.EndUpdate();
        }

        private void PopulateAppFilter()
        {
            string currentSelection = _cmbAppFilter.SelectedItem?.ToString() ?? "All Apps";
            var selectedDevice = _cmbDeviceFilter.SelectedItem as DeviceFilterItem;

            var matchingNotifications = _allNotifications.AsEnumerable();
            if (selectedDevice != null && !string.IsNullOrEmpty(selectedDevice.DeviceId))
            {
                matchingNotifications = matchingNotifications.Where(n => string.Equals(n.DeviceId, selectedDevice.DeviceId, StringComparison.OrdinalIgnoreCase));
            }

            var apps = matchingNotifications
                .Select(n => n.AppName)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Distinct()
                .OrderBy(a => a)
                .ToList();

            _cmbAppFilter.BeginUpdate();
            _cmbAppFilter.Items.Clear();
            _cmbAppFilter.Items.Add("All Apps");
            foreach (var app in apps)
            {
                _cmbAppFilter.Items.Add(app);
            }

            if (_cmbAppFilter.Items.Contains(currentSelection))
            {
                _cmbAppFilter.SelectedItem = currentSelection;
            }
            else
            {
                _cmbAppFilter.SelectedIndex = 0;
            }
            _cmbAppFilter.EndUpdate();
        }

        private void ApplyFilter()
        {
            var selectedDevice = _cmbDeviceFilter.SelectedItem as DeviceFilterItem;
            string selectedApp = _cmbAppFilter.SelectedItem?.ToString() ?? "All Apps";
            string search = _txtSearch.Text.Trim().ToLowerInvariant();

            _filteredNotifications.Clear();

            foreach (var notif in _allNotifications)
            {
                if (selectedDevice != null && !string.IsNullOrEmpty(selectedDevice.DeviceId) &&
                    !string.Equals(notif.DeviceId, selectedDevice.DeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (selectedApp != "All Apps" && !string.Equals(notif.AppName, selectedApp, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(search))
                {
                    bool matchTitle = notif.Title.ToLowerInvariant().Contains(search);
                    bool matchText = notif.Text.ToLowerInvariant().Contains(search);
                    bool matchApp = notif.AppName.ToLowerInvariant().Contains(search);
                    if (!matchTitle && !matchText && !matchApp) continue;
                }

                _filteredNotifications.Add(notif);
            }

            _lstItems.BeginUpdate();
            _lstItems.Items.Clear();
            foreach (var item in _filteredNotifications)
            {
                _lstItems.Items.Add(item);
            }
            _lstItems.EndUpdate();

            if (_selectedItem != null && _filteredNotifications.Contains(_selectedItem))
            {
                _lstItems.SelectedItem = _selectedItem;
            }
            else if (_filteredNotifications.Count > 0)
            {
                _lstItems.SelectedIndex = 0;
            }
            else
            {
                ShowDetail(null);
            }
        }

        public async System.Threading.Tasks.Task RefreshFromPhoneAsync()
        {
            var sessions = _daemon.ConnectionManager.ActiveSessions.ToList();
            if (sessions.Count == 0)
            {
                MessageBox.Show("No devices currently connected.", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            foreach (var session in sessions)
            {
                await _daemon.NotificationPlugin.RequestNotificationsAsync(session);
            }
        }

        private void OnNotificationReceived(NotificationReceivedEvent e)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(() => OnNotificationReceived(e)));
                return;
            }

            if (e.IsCancel)
            {
                _allNotifications.RemoveAll(n => n.Id == e.NotificationId);
                ApplyFilter();
                return;
            }

            string devName = !string.IsNullOrWhiteSpace(e.DeviceName) ? e.DeviceName : GetDeviceDisplayName(e.DeviceId);
            var existing = _allNotifications.FirstOrDefault(n => n.Id == e.NotificationId);
            if (existing != null)
            {
                existing.Title = e.Title;
                existing.Text = e.Text;
                existing.Timestamp = e.Timestamp ?? DateTime.Now;
                existing.RequestReplyId = e.RequestReplyId;
                if (!string.IsNullOrEmpty(devName) && (string.IsNullOrEmpty(existing.DeviceName) || string.Equals(existing.DeviceName, "Android Device", StringComparison.OrdinalIgnoreCase)))
                {
                    existing.DeviceName = devName;
                }
            }
            else
            {
                var item = new NotificationItem
                {
                    Id = e.NotificationId,
                    DeviceId = e.DeviceId,
                    DeviceName = devName,
                    AppName = e.AppName,
                    Title = e.Title,
                    Text = e.Text,
                    Timestamp = e.Timestamp ?? DateTime.Now,
                    RequestReplyId = e.RequestReplyId
                };
                _allNotifications.Insert(0, item);
            }

            PopulateDeviceFilter();
            PopulateAppFilter();
            ApplyFilter();
        }

        public string GetDeviceDisplayName(string deviceId, string? deviceName = null)
        {
            if (!string.IsNullOrWhiteSpace(deviceName) && !string.Equals(deviceName, "Android Device", StringComparison.OrdinalIgnoreCase))
            {
                return deviceName;
            }
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                if (_daemon.PairingManager.TryGetDevice(deviceId, out var dev) && !string.IsNullOrWhiteSpace(dev?.DeviceName))
                {
                    return dev.DeviceName;
                }
                var session = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(session?.DeviceName) && !string.Equals(session.DeviceName, "Android Device", StringComparison.OrdinalIgnoreCase))
                {
                    return session.DeviceName;
                }
            }
            var firstPaired = _daemon.PairingManager.PairedDevices.FirstOrDefault();
            if (firstPaired != null && !string.IsNullOrWhiteSpace(firstPaired.DeviceName))
            {
                return firstPaired.DeviceName;
            }
            var firstSession = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault();
            if (firstSession != null && !string.IsNullOrWhiteSpace(firstSession.DeviceName))
            {
                return firstSession.DeviceName;
            }
            return "Device";
        }

        private void OnDrawComboBoxItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || sender is not ComboBox cmb) return;

            e.DrawBackground();

            bool isSelected = (e.State & DrawItemState.Selected) != 0;
            Color textColor = isSelected ? SystemColors.HighlightText : Color.FromArgb(30, 41, 59);

            string text = cmb.Items[e.Index]?.ToString() ?? "";

            var textRect = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 10, e.Bounds.Height);

            using var br = new SolidBrush(textColor);
            using var sf = new StringFormat
            {
                LineAlignment = StringAlignment.Center,
                Alignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            e.Graphics.DrawString(text, cmb.Font, br, textRect, sf);

            e.DrawFocusRectangle();
        }

        private void OnMeasureNotificationItem(object? sender, MeasureItemEventArgs e)
        {
            e.ItemHeight = 58; // Ticket row height
        }

        private void OnDrawNotificationItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _filteredNotifications.Count) return;

            var notif = _filteredNotifications[e.Index];
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            bool isSelected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            var bounds = e.Bounds;

            // Background
            Color bg = isSelected ? Color.FromArgb(235, 245, 255) : Color.White;
            using (var bgBrush = new SolidBrush(bg))
            {
                g.FillRectangle(bgBrush, bounds);
            }

            // Left blue active bar if selected
            if (isSelected)
            {
                using var barBrush = new SolidBrush(Color.FromArgb(0, 102, 204));
                g.FillRectangle(barBrush, new Rectangle(bounds.X, bounds.Y, 3, bounds.Height));
            }

            // Bottom subtle separator line
            using (var pen = new Pen(Color.FromArgb(241, 245, 249)))
            {
                g.DrawLine(pen, bounds.X + 12, bounds.Bottom - 1, bounds.Right - 12, bounds.Bottom - 1);
            }

            // 1. App badge pill
            var (badgeBg, badgeFg) = GetAppBadgeColors(notif.AppName);
            string appText = notif.AppName.Length > 10 ? notif.AppName.Substring(0, 9) + "…" : notif.AppName;
            using var badgeFont = new Font("Segoe UI", 8F, FontStyle.Bold);
            var badgeSize = g.MeasureString(appText, badgeFont);
            int badgeW = (int)badgeSize.Width + 12;
            int badgeH = 18;
            var badgeRect = new Rectangle(bounds.X + 12, bounds.Y + 10, badgeW, badgeH);

            using (var bBrush = new SolidBrush(badgeBg))
            {
                g.FillRectangle(bBrush, badgeRect);
            }
            using (var tBrush = new SolidBrush(badgeFg))
            using (var sfBadge = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(appText, badgeFont, tBrush, badgeRect, sfBadge);
            }

            // 2. Title & preview
            int textX = bounds.X + 12 + badgeW + 10;
            int timeW = 65;
            int textW = bounds.Width - textX - timeW - 14;

            var titleRect = new Rectangle(textX, bounds.Y + 8, textW, 20);
            using (var titleFont = new Font("Segoe UI", 9.25F, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(Color.FromArgb(15, 23, 42)))
            using (var sfNear = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            {
                g.DrawString(notif.Title, titleFont, titleBrush, titleRect, sfNear);
            }

            var textRect = new Rectangle(textX, bounds.Y + 28, textW, 20);
            using (var textFont = new Font("Segoe UI", 8.5F, FontStyle.Regular))
            using (var bodyBrush = new SolidBrush(Color.FromArgb(100, 116, 139)))
            using (var sfNear = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            {
                g.DrawString(notif.Text.Replace("\n", " "), textFont, bodyBrush, textRect, sfNear);
            }

            // 3. Time
            var timeRect = new Rectangle(bounds.Right - timeW - 12, bounds.Y + 8, timeW, 18);
            using (var timeFont = new Font("Segoe UI", 8F, FontStyle.Regular))
            using (var timeBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
            using (var sfFar = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
            {
                string timeStr = notif.Timestamp.Date == DateTime.Today
                    ? notif.Timestamp.ToString("HH:mm")
                    : notif.Timestamp.ToString("MM-dd HH:mm");
                g.DrawString(timeStr, timeFont, timeBrush, timeRect, sfFar);
            }

            // 4. Device tag on list item
            string devLabel = GetDeviceDisplayName(notif.DeviceId, notif.DeviceName);
            if (!string.IsNullOrWhiteSpace(devLabel) && devLabel != "Device")
            {
                var devRect = new Rectangle(bounds.Right - timeW - 40, bounds.Y + 28, timeW + 36, 16);
                string? devType = _daemon.PairingManager.TryGetDevice(notif.DeviceId, out var d) ? d?.DeviceType : null;
                string devIcon = DeviceIconHelper.GetDeviceIcon(devType);
                using var devFont = new Font("Segoe UI", 7.5F, FontStyle.Regular);
                TextRenderer.DrawText(
                    g,
                    $"{devIcon} {devLabel}",
                    devFont,
                    devRect,
                    Color.FromArgb(148, 163, 184),
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private static (Color bg, Color fg) GetAppBadgeColors(string appName)
        {
            string lower = appName.ToLowerInvariant();
            if (lower.Contains("whatsapp")) return (Color.FromArgb(220, 252, 231), Color.FromArgb(21, 128, 61));
            if (lower.Contains("mail") || lower.Contains("gmail") || lower.Contains("outlook")) return (Color.FromArgb(254, 226, 226), Color.FromArgb(185, 28, 28));
            if (lower.Contains("message") || lower.Contains("sms")) return (Color.FromArgb(219, 234, 254), Color.FromArgb(29, 78, 216));
            if (lower.Contains("slack")) return (Color.FromArgb(243, 232, 255), Color.FromArgb(126, 34, 206));
            if (lower.Contains("telegram")) return (Color.FromArgb(224, 242, 254), Color.FromArgb(3, 105, 161));
            if (lower.Contains("phone") || lower.Contains("call")) return (Color.FromArgb(254, 249, 195), Color.FromArgb(161, 98, 7));
            return (Color.FromArgb(241, 245, 249), Color.FromArgb(71, 85, 105));
        }

        public void ApplySavedRightPaneWidth()
        {
            if (_splitContainer == null || _splitContainer.Width <= 100) return;

            int rightWidth = _daemon.ConfigService.Settings.SharedRightPaneWidth;
            if (rightWidth < 200 || rightWidth > 2000) rightWidth = 520;

            int available = _splitContainer.Width - _splitContainer.SplitterWidth;
            if (available <= 100) return;

            int minLeft = Math.Min(220, available / 3);
            int minRight = Math.Min(260, available / 3);

            int targetLeft = available - rightWidth;
            targetLeft = Math.Clamp(targetLeft, minLeft, available - minRight);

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
            if (_isApplyingSplitter) return;
            if (_splitContainer.Width <= 100) return;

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
                EventBus.Publish(new LogMessageEvent("INFO", "CONFIG", $"[✓] Saved right pane width: {currentRightWidth}px"));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EventBus.Unsubscribe<NotificationReceivedEvent>(OnNotificationReceived);
                EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
                EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
                EventBus.Unsubscribe<DevicePairingChangedEvent>(OnDevicePairingChanged);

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
