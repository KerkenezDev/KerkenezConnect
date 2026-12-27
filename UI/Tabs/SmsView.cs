using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Tabs
{
    public class SmsView : UserControl
    {
        private readonly ConnectDaemonService _daemon;

        public class DeviceFilterItem
        {
            public string DeviceId { get; set; } = "";
            public string DisplayName { get; set; } = "All Devices";
            public override string ToString() => DisplayName;
        }

        private ComboBox _cmbDeviceFilter = null!;
        private TextBox _txtSearch = null!;
        private Button _btnNewSms = null!;
        private Button _btnRefresh = null!;

        private SplitContainer _splitContainer = null!;
        private ListBox _lstConversations = null!;
        private bool _isApplyingSplitter = false;
        private System.Windows.Forms.Timer? _splitterSaveTimer;

        // Right conversation pane
        private Panel _pnlChatContainer = null!;
        private Label _lblEmptyChat = null!;
        private Panel _pnlChatHeader = null!;
        private Label _lblChatRecipient = null!;
        private Label _lblChatSub = null!;
        private Panel _pnlMessageHistory = null!;
        private Panel _pnlComposer = null!;
        private TextBox _txtMessageInput = null!;
        private Button _btnSend = null!;

        private readonly List<SmsConversationItem> _allConversations = new();
        private readonly List<SmsConversationItem> _filteredConversations = new();
        private readonly HashSet<(string DeviceId, long ThreadId)> _requestedThreadHistories = new();
        private SmsConversationItem? _selectedConversation;
        private bool _isApplyingFilter = false;
        private (string DeviceId, long ThreadId) _renderedThreadKey = (string.Empty, -1);
        private int _renderedMessageCount = -1;
        private DateTime _renderedLastTimestamp = DateTime.MinValue;

        private static (string DeviceId, long ThreadId) MakeThreadKey(string? deviceId, long threadId) =>
            ((deviceId ?? string.Empty).Trim().ToUpperInvariant(), threadId);

        public SmsView(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            InitializeComponent();

            EventBus.Subscribe<SmsMessagesReceivedEvent>(OnMessagesReceived);
            EventBus.Subscribe<SmsSentResultEvent>(OnSmsSentResult);
            EventBus.Subscribe<ContactsUpdatedEvent>(OnContactsUpdated);
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Subscribe<DevicePairingChangedEvent>(OnDevicePairingChanged);

            LoadConversations();
        }

        private void OnContactsUpdated(ContactsUpdatedEvent e)
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(() => OnContactsUpdated(e))); } catch { }
                return;
            }
            LoadConversations();
            if (_selectedConversation != null)
            {
                UpdateChatHeader(_selectedConversation);
            }
        }

        private void OnDeviceConnected(DeviceConnectedEvent e) => RefreshFilterOnUiThread();
        private void OnDeviceDisconnected(DeviceDisconnectedEvent e) => RefreshFilterOnUiThread();
        private void OnDevicePairingChanged(DevicePairingChangedEvent e) => RefreshFilterOnUiThread();

        private void RefreshFilterOnUiThread()
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(RefreshFilterOnUiThread)); } catch { }
                return;
            }
            PopulateDeviceFilter();
            ApplyFilter();
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.DoubleBuffered = true;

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
            _cmbDeviceFilter.SelectedIndexChanged += (s, e) => ApplyFilter();

            _txtSearch = new TextBox
            {
                Font = new Font("Segoe UI", 9F),
                PlaceholderText = "🔍  Search messages or numbers..."
            };
            _txtSearch.TextChanged += (s, e) => ApplyFilter();

            _btnNewSms = new Button
            {
                Text = "✏️  New SMS",
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(0, 102, 204),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(105, 28),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Cursor = Cursors.Hand
            };
            _btnNewSms.FlatAppearance.BorderSize = 0;
            _btnNewSms.Click += OnNewSmsClick;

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
            _btnRefresh.Click += async (s, e) => await RefreshConversationsAsync();

            void LayoutTopBar()
            {
                int currentX = 16;
                int topY = 13;
                int comboH = 28;

                lblDevice.Location = new Point(currentX, 17);
                currentX += lblDevice.PreferredWidth + 6;

                _cmbDeviceFilter.Location = new Point(currentX, topY);
                _cmbDeviceFilter.Size = new Size(150, comboH);
                currentX += _cmbDeviceFilter.Width + 14;

                int rightBtnsWidth = 215;
                int rightStart = Math.Max(currentX + 80, topBar.Width - rightBtnsWidth - 16);
                _btnNewSms.Location = new Point(rightStart, 12);
                _btnRefresh.Location = new Point(rightStart + _btnNewSms.Width + 8, 12);

                int searchW = Math.Max(60, rightStart - currentX - 14);
                _txtSearch.Location = new Point(currentX, topY);
                _txtSearch.Size = new Size(searchW, comboH);
            }

            topBar.Resize += (s, e) => LayoutTopBar();
            LayoutTopBar();

            topBar.Controls.Add(lblDevice);
            topBar.Controls.Add(_cmbDeviceFilter);
            topBar.Controls.Add(_txtSearch);
            topBar.Controls.Add(_btnNewSms);
            topBar.Controls.Add(_btnRefresh);

            // ==================== Split Container ====================
            _splitContainer = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                FixedPanel = FixedPanel.Panel2,
                SplitterWidth = 5,
                BackColor = Color.FromArgb(241, 245, 249)
            };
            _splitContainer.SplitterMoved += OnSplitterMoved;

            // Left Pane: Conversations List
            _lstConversations = new ListBox
            {
                Dock = DockStyle.Fill,
                DrawMode = DrawMode.OwnerDrawVariable,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9F),
                IntegralHeight = false
            };
            _lstConversations.MeasureItem += OnMeasureConversationItem;
            _lstConversations.DrawItem += OnDrawConversationItem;
            _lstConversations.SelectedIndexChanged += (s, e) =>
            {
                if (_isApplyingFilter) return;
                if (_lstConversations.SelectedIndex >= 0 && _lstConversations.SelectedIndex < _filteredConversations.Count)
                {
                    SelectConversation(_filteredConversations[_lstConversations.SelectedIndex]);
                }
                else
                {
                    SelectConversation(null);
                }
            };
            _splitContainer.Panel1.Controls.Add(_lstConversations);

            // Right Pane: Chat History & Composer
            _pnlChatContainer = _splitContainer.Panel2;
            _pnlChatContainer.BackColor = Color.White;

            InitializeChatPane();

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
                if (this.Visible)
                {
                    ApplySavedRightPaneWidth();
                }
            };
        }

        private void InitializeChatPane()
        {
            _lblEmptyChat = new Label
            {
                Text = "Select a conversation to read and send SMS messages.",
                Font = new Font("Segoe UI", 10F),
                ForeColor = Color.FromArgb(148, 163, 184),
                TextAlign = ContentAlignment.MiddleCenter,
                Dock = DockStyle.Fill
            };
            _pnlChatContainer.Controls.Add(_lblEmptyChat);

            // Chat Header
            _pnlChatHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = 54,
                BackColor = Color.FromArgb(248, 250, 252),
                Padding = new Padding(16, 8, 16, 8),
                Visible = false
            };
            _pnlChatHeader.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, _pnlChatHeader.Height - 1, _pnlChatHeader.Width, _pnlChatHeader.Height - 1);
            };

            _lblChatRecipient = new Label
            {
                Text = "+1234567890",
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                Location = new Point(16, 8)
            };

            _lblChatSub = new Label
            {
                Text = "KDE Connect Android SMS Gateway",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                Location = new Point(17, 30)
            };

            _pnlChatHeader.Controls.Add(_lblChatRecipient);
            _pnlChatHeader.Controls.Add(_lblChatSub);

            // Composer at bottom
            _pnlComposer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 56,
                BackColor = Color.White,
                Padding = new Padding(16, 10, 16, 10),
                Visible = false
            };
            _pnlComposer.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, 0, _pnlComposer.Width, 0);
            };

            _txtMessageInput = new TextBox
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 10F),
                PlaceholderText = "Type an SMS message to send via phone..."
            };
            _txtMessageInput.KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    e.SuppressKeyPress = true;
                    await SendCurrentMessageAsync();
                }
            };

            _btnSend = new Button
            {
                Dock = DockStyle.Right,
                Text = "📤  Send",
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(0, 102, 204),
                FlatStyle = FlatStyle.Flat,
                Width = 90,
                Cursor = Cursors.Hand
            };
            _btnSend.FlatAppearance.BorderSize = 0;
            _btnSend.Click += async (s, e) => await SendCurrentMessageAsync();

            _pnlComposer.Controls.Add(_txtMessageInput);
            _pnlComposer.Controls.Add(_btnSend);

            // Message History (middle fill)
            _pnlMessageHistory = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = Color.FromArgb(248, 249, 250),
                Padding = new Padding(16),
                Visible = false
            };

            _pnlChatContainer.Controls.Add(_pnlMessageHistory);
            _pnlChatContainer.Controls.Add(_pnlComposer);
            _pnlChatContainer.Controls.Add(_pnlChatHeader);
        }

        private void LoadConversations()
        {
            _allConversations.Clear();
            foreach (var c in _daemon.SmsPlugin.GetConversations())
            {
                if (string.IsNullOrWhiteSpace(c.DeviceName) || string.Equals(c.DeviceName, "Android Device", StringComparison.OrdinalIgnoreCase))
                {
                    c.DeviceName = GetDeviceDisplayName(c.DeviceId, c.DeviceName);
                }
                _allConversations.Add(c);
            }
            PopulateDeviceFilter();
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

            // 3. Known conversations
            foreach (var c in _allConversations)
            {
                if (!string.IsNullOrEmpty(c.DeviceId) && addedIds.Add(c.DeviceId))
                {
                    string name = GetDeviceDisplayName(c.DeviceId, c.DeviceName);
                    _cmbDeviceFilter.Items.Add(new DeviceFilterItem { DeviceId = c.DeviceId, DisplayName = name });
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

        private void ApplyFilter()
        {
            _isApplyingFilter = true;
            try
            {
                var selectedDevice = _cmbDeviceFilter.SelectedItem as DeviceFilterItem;
                string search = _txtSearch.Text.Trim().ToLowerInvariant();
                _filteredConversations.Clear();

                foreach (var c in _allConversations)
                {
                    if (selectedDevice != null && !string.IsNullOrEmpty(selectedDevice.DeviceId) &&
                        !string.IsNullOrEmpty(c.DeviceId) &&
                        !string.Equals(c.DeviceId, selectedDevice.DeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(search))
                    {
                        bool matchAddress = c.Address.ToLowerInvariant().Contains(search);
                        bool matchName = c.ContactName.ToLowerInvariant().Contains(search);
                        bool matchLast = c.LastMessage.ToLowerInvariant().Contains(search);
                        if (!matchAddress && !matchName && !matchLast) continue;
                    }
                    _filteredConversations.Add(c);
                }

                _lstConversations.BeginUpdate();
                _lstConversations.Items.Clear();
                foreach (var item in _filteredConversations)
                {
                    _lstConversations.Items.Add(item);
                }
                _lstConversations.EndUpdate();

                if (_selectedConversation != null)
                {
                    var selectedKey = MakeThreadKey(_selectedConversation.DeviceId, _selectedConversation.ThreadId);
                    var matching = _filteredConversations.FirstOrDefault(c => MakeThreadKey(c.DeviceId, c.ThreadId) == selectedKey);
                    if (matching != null)
                    {
                        _selectedConversation = matching;
                        _lstConversations.SelectedItem = matching;
                        UpdateChatHeader(matching);
                    }
                    else
                    {
                        _selectedConversation = null;
                    }
                }
                else if (_filteredConversations.Count > 0)
                {
                    _lstConversations.SelectedIndex = 0;
                    _selectedConversation = _filteredConversations[0];
                }
            }
            finally
            {
                _isApplyingFilter = false;
            }
        }

        private void UpdateChatHeader(SmsConversationItem conv)
        {
            _lblChatRecipient.Text = string.IsNullOrEmpty(conv.ContactName) ? conv.Address : conv.ContactName;
            _lblChatSub.Text = $"Phone: {conv.Address} • Thread ID: {conv.ThreadId}";
        }

        private void SelectConversation(SmsConversationItem? conv)
        {
            _selectedConversation = conv;
            if (conv == null)
            {
                _lblEmptyChat.Visible = true;
                _pnlChatHeader.Visible = false;
                _pnlMessageHistory.Visible = false;
                _pnlComposer.Visible = false;
                _renderedThreadKey = (string.Empty, -1);
                return;
            }

            _lblEmptyChat.Visible = false;
            _pnlChatHeader.Visible = true;
            _pnlMessageHistory.Visible = true;
            _pnlComposer.Visible = true;

            UpdateChatHeader(conv);

            RenderMessagesForConversation(conv);

            // Request full conversation history ONLY ONCE per (DeviceId, ThreadId) to break recursive loops
            DeviceSession? session = null;
            if (!string.IsNullOrWhiteSpace(conv.DeviceId))
            {
                session = _daemon.ConnectionManager.ActiveSessions
                    .FirstOrDefault(s => s.IsPaired && string.Equals(s.DeviceId, conv.DeviceId, StringComparison.OrdinalIgnoreCase));
            }
            session ??= _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => s.IsPaired);

            var key = MakeThreadKey(conv.DeviceId, conv.ThreadId);
            if (session != null && _requestedThreadHistories.Add(key))
            {
                _ = _daemon.SmsPlugin.RequestConversationHistoryAsync(session, conv.ThreadId);
            }
        }

        private void RenderMessagesForConversation(SmsConversationItem conv)
        {
            // Always refresh header name even when message count is unchanged
            UpdateChatHeader(conv);

            var messages = _daemon.SmsPlugin.GetMessagesForThread(conv.DeviceId, conv.ThreadId);
            if (messages.Count == 0 && !string.IsNullOrEmpty(conv.LastMessage))
            {
                messages = new List<SmsMessageItem>
                {
                    new()
                    {
                        ThreadId = conv.ThreadId,
                        Address = conv.Address,
                        Body = conv.LastMessage,
                        Timestamp = conv.LastTimestamp,
                        Type = 1,
                        DeviceId = conv.DeviceId,
                        DeviceName = conv.DeviceName
                    }
                };
            }

            var threadKey = MakeThreadKey(conv.DeviceId, conv.ThreadId);
            var lastTs = messages.Count > 0 ? messages[messages.Count - 1].Timestamp : DateTime.MinValue;
            if (threadKey == _renderedThreadKey && messages.Count == _renderedMessageCount && lastTs == _renderedLastTimestamp)
            {
                // Content unchanged - skip recreation to prevent UI flickering
                return;
            }

            _renderedThreadKey = threadKey;
            _renderedMessageCount = messages.Count;
            _renderedLastTimestamp = lastTs;

            _pnlMessageHistory.SuspendLayout();
            while (_pnlMessageHistory.Controls.Count > 0)
            {
                var oldBubble = _pnlMessageHistory.Controls[0];
                _pnlMessageHistory.Controls.RemoveAt(0);
                oldBubble.Dispose();
            }

            int currentY = 16;
            int maxBubbleWidth = Math.Max(260, _pnlMessageHistory.Width - 100);

            foreach (var msg in messages)
            {
                var bubble = CreateMessageBubble(msg, maxBubbleWidth);
                if (msg.IsIncoming)
                {
                    bubble.Location = new Point(16, currentY);
                }
                else
                {
                    bubble.Location = new Point(Math.Max(30, _pnlMessageHistory.Width - bubble.Width - 36), currentY);
                }
                _pnlMessageHistory.Controls.Add(bubble);
                currentY += bubble.Height + 10;
            }

            _pnlMessageHistory.ResumeLayout();
            if (_pnlMessageHistory.Controls.Count > 0)
            {
                _pnlMessageHistory.ScrollControlIntoView(_pnlMessageHistory.Controls[_pnlMessageHistory.Controls.Count - 1]);
            }
        }

        private Panel CreateMessageBubble(SmsMessageItem msg, int maxWidth)
        {
            var pnl = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(msg.IsIncoming ? 0 : 60, 4, msg.IsIncoming ? 60 : 0, 4),
                BackColor = Color.Transparent
            };

            var flow = new FlowLayoutPanel
            {
                AutoSize = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                Padding = new Padding(12, 8, 12, 8),
                BackColor = msg.IsIncoming ? Color.White : Color.FromArgb(0, 102, 204),
                Anchor = msg.IsIncoming ? AnchorStyles.Left : AnchorStyles.Right
            };

            var lblText = new Label
            {
                Text = msg.Body,
                Font = new Font("Segoe UI", 9.5F),
                ForeColor = msg.IsIncoming ? Color.FromArgb(15, 23, 42) : Color.White,
                MaximumSize = new Size(380, 0),
                AutoSize = true
            };

            var lblTime = new Label
            {
                Text = msg.Timestamp.ToString("HH:mm"),
                Font = new Font("Segoe UI", 8F),
                ForeColor = msg.IsIncoming ? Color.FromArgb(148, 163, 184) : Color.FromArgb(191, 219, 254),
                AutoSize = true
            };

            flow.Controls.Add(lblText);
            flow.Controls.Add(lblTime);
            pnl.Controls.Add(flow);
            return pnl;
        }

        private async System.Threading.Tasks.Task SendCurrentMessageAsync()
        {
            if (_selectedConversation == null || string.IsNullOrWhiteSpace(_txtMessageInput.Text))
            {
                return;
            }

            DeviceSession? activeSession = null;
            if (!string.IsNullOrEmpty(_selectedConversation.DeviceId))
            {
                activeSession = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => string.Equals(s.DeviceId, _selectedConversation.DeviceId, StringComparison.OrdinalIgnoreCase));
            }
            if (activeSession == null)
            {
                var selectedDevice = _cmbDeviceFilter.SelectedItem as DeviceFilterItem;
                if (selectedDevice != null && !string.IsNullOrEmpty(selectedDevice.DeviceId))
                {
                    activeSession = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => string.Equals(s.DeviceId, selectedDevice.DeviceId, StringComparison.OrdinalIgnoreCase));
                }
            }
            if (activeSession == null)
            {
                activeSession = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => s.IsPaired)
                    ?? _daemon.ConnectionManager.ActiveSessions.FirstOrDefault();
            }

            if (activeSession == null)
            {
                MessageBox.Show("No connected Android phone available to send SMS.", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string text = _txtMessageInput.Text.Trim();
            _txtMessageInput.Clear();

            bool sent = await _daemon.SmsPlugin.SendSmsAsync(activeSession, _selectedConversation.Address, text);
            if (!sent)
            {
                MessageBox.Show("Failed to send SMS message via phone.", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async System.Threading.Tasks.Task RefreshConversationsAsync()
        {
            _requestedThreadHistories.Clear();
            _renderedThreadKey = (string.Empty, -1);
            _renderedMessageCount = -1;
            var sessions = _daemon.ConnectionManager.ActiveSessions.ToList();
            if (sessions.Count == 0)
            {
                MessageBox.Show("No devices connected.", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            foreach (var s in sessions)
            {
                await _daemon.SmsPlugin.RequestConversationsAsync(s);
            }
        }

        public void OpenNewSmsForContact(string deviceId, string phoneNumber, string? displayName = null)
        {
            if (string.IsNullOrWhiteSpace(phoneNumber)) return;

            string normTarget = PhoneNumberNormalizer.Normalize(phoneNumber);
            var existing = _allConversations.FirstOrDefault(c =>
            {
                if (!string.IsNullOrWhiteSpace(deviceId) && !string.Equals(c.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (string.Equals(c.Address, phoneNumber, StringComparison.OrdinalIgnoreCase))
                    return true;
                return !string.IsNullOrEmpty(normTarget) &&
                       string.Equals(PhoneNumberNormalizer.Normalize(c.Address), normTarget, StringComparison.Ordinal);
            });

            if (existing != null)
            {
                SelectDeviceInFilter(existing.DeviceId);
                ApplyFilter();
                _lstConversations.SelectedItem = existing;
                SelectConversation(existing);
                _txtMessageInput.Focus();
                return;
            }

            SelectDeviceInFilter(deviceId);
            ShowNewSmsDialog(deviceId, phoneNumber);
        }

        private void SelectDeviceInFilter(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            for (int i = 0; i < _cmbDeviceFilter.Items.Count; i++)
            {
                if (_cmbDeviceFilter.Items[i] is DeviceFilterItem item &&
                    string.Equals(item.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _cmbDeviceFilter.SelectedIndex = i;
                    return;
                }
            }
        }

        private void OnNewSmsClick(object? sender, EventArgs e)
        {
            var currentFilter = _cmbDeviceFilter.SelectedItem as DeviceFilterItem;
            ShowNewSmsDialog(currentFilter?.DeviceId, prefillNumber: null);
        }

        private void ShowNewSmsDialog(string? preferredDeviceId, string? prefillNumber)
        {
            using var dlg = new Form
            {
                Text = "New SMS Message",
                Size = new Size(380, 290),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Color.FromArgb(248, 249, 250),
                Font = new Font("Segoe UI", 9F)
            };

            var lblDev = new Label { Text = "Send From Device:", Location = new Point(20, 15), AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), ForeColor = Color.FromArgb(71, 85, 105) };
            var cmbDev = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = 22,
                Location = new Point(20, 36),
                Width = 320,
                Font = new Font("Segoe UI", 9F),
                BackColor = Color.White
            };
            cmbDev.DrawItem += OnDrawComboBoxItem;

            var sessions = _daemon.ConnectionManager.ActiveSessions.ToList();
            var paired = _daemon.PairingManager.PairedDevices.ToList();
            var devItems = new List<DeviceFilterItem>();

            foreach (var s in sessions)
            {
                string name = !string.IsNullOrWhiteSpace(s.DeviceName) ? s.DeviceName : s.DeviceId;
                devItems.Add(new DeviceFilterItem { DeviceId = s.DeviceId, DisplayName = name });
            }
            foreach (var p in paired)
            {
                if (!devItems.Any(d => string.Equals(d.DeviceId, p.DeviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    string name = !string.IsNullOrWhiteSpace(p.DeviceName) ? p.DeviceName : p.DeviceId;
                    devItems.Add(new DeviceFilterItem { DeviceId = p.DeviceId, DisplayName = name });
                }
            }

            if (devItems.Count == 0)
            {
                devItems.Add(new DeviceFilterItem { DeviceId = "", DisplayName = "No devices connected" });
            }

            foreach (var item in devItems)
            {
                cmbDev.Items.Add(item);
            }

            // Default to preferred/currently selected device filter if available
            string targetFilterId = preferredDeviceId ?? string.Empty;
            int defaultIndex = 0;
            if (!string.IsNullOrEmpty(targetFilterId))
            {
                for (int i = 0; i < cmbDev.Items.Count; i++)
                {
                    if (cmbDev.Items[i] is DeviceFilterItem di && string.Equals(di.DeviceId, targetFilterId, StringComparison.OrdinalIgnoreCase))
                    {
                        defaultIndex = i;
                        break;
                    }
                }
            }
            cmbDev.SelectedIndex = defaultIndex;

            var lblNum = new Label { Text = "Phone Number / Contact:", Location = new Point(20, 70), AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), ForeColor = Color.FromArgb(71, 85, 105) };
            var txtNum = new TextBox { Location = new Point(20, 92), Width = 320, PlaceholderText = "+1234567890", Text = prefillNumber ?? string.Empty };

            var lblMsg = new Label { Text = "Message:", Location = new Point(20, 124), AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), ForeColor = Color.FromArgb(71, 85, 105) };
            var txtMsg = new TextBox { Location = new Point(20, 146), Width = 320, Height = 50, Multiline = true, PlaceholderText = "Hello..." };

            var btnSend = new Button { Text = "Send SMS", DialogResult = DialogResult.OK, Location = new Point(230, 208), Width = 110, Height = 32, BackColor = Color.FromArgb(0, 102, 204), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
            btnSend.FlatAppearance.BorderSize = 0;

            dlg.Controls.Add(lblDev);
            dlg.Controls.Add(cmbDev);
            dlg.Controls.Add(lblNum);
            dlg.Controls.Add(txtNum);
            dlg.Controls.Add(lblMsg);
            dlg.Controls.Add(txtMsg);
            dlg.Controls.Add(btnSend);

            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                string num = txtNum.Text.Trim();
                string msg = txtMsg.Text.Trim();
                if (!string.IsNullOrEmpty(num) && !string.IsNullOrEmpty(msg))
                {
                    var chosenDev = cmbDev.SelectedItem as DeviceFilterItem;
                    DeviceSession? targetSession = null;
                    if (chosenDev != null && !string.IsNullOrEmpty(chosenDev.DeviceId))
                    {
                        targetSession = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => string.Equals(s.DeviceId, chosenDev.DeviceId, StringComparison.OrdinalIgnoreCase));
                    }
                    if (targetSession == null)
                    {
                        targetSession = _daemon.ConnectionManager.ActiveSessions.FirstOrDefault(s => s.IsPaired) ?? _daemon.ConnectionManager.ActiveSessions.FirstOrDefault();
                    }

                    if (targetSession != null)
                    {
                        _ = _daemon.SmsPlugin.SendSmsAsync(targetSession, num, msg);
                    }
                    else
                    {
                        MessageBox.Show("No active connected session found for selected device.", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }
        }

        private void OnMessagesReceived(SmsMessagesReceivedEvent e)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(() => OnMessagesReceived(e)));
                return;
            }

            LoadConversations();
            if (_selectedConversation != null)
            {
                RenderMessagesForConversation(_selectedConversation);
            }
        }

        private void OnSmsSentResult(SmsSentResultEvent e)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(() => OnSmsSentResult(e)));
                return;
            }

            LoadConversations();
            if (_selectedConversation != null)
            {
                RenderMessagesForConversation(_selectedConversation);
            }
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

        private void OnMeasureConversationItem(object? sender, MeasureItemEventArgs e)
        {
            e.ItemHeight = 64;
        }

        private void OnDrawConversationItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _filteredConversations.Count) return;

            var conv = _filteredConversations[e.Index];
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            bool isSelected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            var bounds = e.Bounds;

            Color bg = isSelected ? Color.FromArgb(235, 245, 255) : Color.White;
            using (var bgBrush = new SolidBrush(bg))
            {
                g.FillRectangle(bgBrush, bounds);
            }

            if (isSelected)
            {
                using var barBrush = new SolidBrush(Color.FromArgb(0, 102, 204));
                g.FillRectangle(barBrush, new Rectangle(bounds.X, bounds.Y, 3, bounds.Height));
            }

            // Bottom border
            using (var p = new Pen(Color.FromArgb(241, 245, 249)))
            {
                g.DrawLine(p, bounds.X + 12, bounds.Bottom - 1, bounds.Right - 12, bounds.Bottom - 1);
            }

            // Avatar circle with initials
            var avatarRect = new Rectangle(bounds.X + 12, bounds.Y + 12, 40, 40);
            using (var avBrush = new SolidBrush(Color.FromArgb(224, 242, 254)))
            {
                g.FillEllipse(avBrush, avatarRect);
            }

            string initial = string.IsNullOrWhiteSpace(conv.ContactName) ? "#" : conv.ContactName.Substring(0, 1).ToUpperInvariant();
            using (var avTextBrush = new SolidBrush(Color.FromArgb(3, 105, 161)))
            using (var avFont = new Font("Segoe UI", 11F, FontStyle.Bold))
            using (var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(initial, avFont, avTextBrush, avatarRect, sfCenter);
            }

            // Contact Name / Address
            int textX = bounds.X + 60;
            int timeW = 60;
            int textW = bounds.Width - textX - timeW - 14;

            var titleRect = new Rectangle(textX, bounds.Y + 12, textW, 20);
            using (var titleFont = new Font("Segoe UI", 9.5F, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(Color.FromArgb(15, 23, 42)))
            using (var sfNear = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            {
                g.DrawString(conv.ContactName, titleFont, titleBrush, titleRect, sfNear);
            }

            // Last message
            var previewRect = new Rectangle(textX, bounds.Y + 34, textW, 18);
            using (var previewFont = new Font("Segoe UI", 8.5F, FontStyle.Regular))
            using (var previewBrush = new SolidBrush(Color.FromArgb(100, 116, 139)))
            using (var sfNear = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            {
                g.DrawString(conv.LastMessage.Replace("\n", " "), previewFont, previewBrush, previewRect, sfNear);
            }

            // Time
            var timeRect = new Rectangle(bounds.Right - timeW - 8, bounds.Y + 12, timeW, 18);
            using (var timeFont = new Font("Segoe UI", 8F))
            using (var timeBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
            using (var sfFar = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
            {
                string timeStr = conv.LastTimestamp.Date == DateTime.Today
                    ? conv.LastTimestamp.ToString("HH:mm")
                    : conv.LastTimestamp.ToString("MM-dd");
                g.DrawString(timeStr, timeFont, timeBrush, timeRect, sfFar);
            }

            // Device label on conversation item
            string devName = GetDeviceDisplayName(conv.DeviceId, conv.DeviceName);
            if (!string.IsNullOrWhiteSpace(devName) && devName != "Device")
            {
                var devRect = new Rectangle(bounds.Right - timeW - 35, bounds.Y + 34, timeW + 27, 16);
                string? devType = _daemon.PairingManager.TryGetDevice(conv.DeviceId, out var d) ? d?.DeviceType : null;
                string devIcon = DeviceIconHelper.GetDeviceIcon(devType);
                using var devFont = new Font("Segoe UI", 7.5F, FontStyle.Regular);
                TextRenderer.DrawText(
                    g,
                    $"{devIcon} {devName}",
                    devFont,
                    devRect,
                    Color.FromArgb(148, 163, 184),
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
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
                EventBus.Unsubscribe<SmsMessagesReceivedEvent>(OnMessagesReceived);
                EventBus.Unsubscribe<SmsSentResultEvent>(OnSmsSentResult);
                EventBus.Unsubscribe<ContactsUpdatedEvent>(OnContactsUpdated);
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
