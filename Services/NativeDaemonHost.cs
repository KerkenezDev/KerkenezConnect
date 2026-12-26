using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;

namespace KerkenezConnect.Services
{
    /// <summary>
    /// 100% WinForms-free and System.Drawing-free Win32 message loop & tray host for the background daemon.
    /// Keeps the daemon process completely isolated from UI assemblies so memory stays in single-digit MBs.
    /// </summary>
    public sealed class NativeDaemonHost : IDisposable
    {
        private const uint WM_TRAYICON = NativeMethods.WM_USER + 100;
        private const uint WM_INVOKE_ACTION = NativeMethods.WM_USER + 101;

        private const int TIMER_SINGLE_CLICK = 1;
        private const int TIMER_WORKING_SET_TRIM = 2;

        private readonly ConnectDaemonService _daemon;
        private readonly ConcurrentQueue<Action> _uiQueue = new();
        private readonly Dictionary<uint, Action> _menuCommands = new();
        private readonly uint _wmTaskbarCreated;
        private readonly NativeMethods.WndProcDelegate _wndProcDelegate;
        private readonly NativeMethods.WndProcDelegate _toastWndProcDelegate;

        private IntPtr _hwnd;
        private IntPtr _hIcon;
        private bool _trayAdded;
        private bool _isListeningClipboard;
        private string _currentTooltip = "Kerkenez Connect";

        private EventWaitHandle? _sendToEvent;
        private RegisteredWaitHandle? _sendToWaitHandle;
        private NativeTrayFlyout? _trayFlyout;
        private int _pendingTrayClickX;
        private int _pendingTrayClickY;
        private bool _disposed;

        // Native Toast Banner state
        private static readonly List<NativeToastWindow> _activeToasts = new();
        private IntPtr _toastFontHeader;
        private IntPtr _toastFontTitle;
        private IntPtr _toastFontBody;
        private IntPtr _toastBrushBg;
        private IntPtr _toastBrushBorder;
        private IntPtr _toastBrushAccentBlue;
        private IntPtr _toastBrushAccentGold;

        public NativeDaemonHost(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            _wndProcDelegate = WndProc;
            _toastWndProcDelegate = ToastWndProc;
            _wmTaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        }

        public void Run(List<string>? initialFilesToShare = null)
        {
            IntPtr hInstance = NativeMethods.GetModuleHandleW(null);
            string className = "KerkenezConnect_DaemonHost_" + Environment.ProcessId;
            string toastClassName = "KerkenezConnect_ToastBanner_" + Environment.ProcessId;

            var wc = new NativeMethods.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = hInstance,
                lpszClassName = className
            };
            NativeMethods.RegisterClassExW(ref wc);

            var toastWc = new NativeMethods.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_toastWndProcDelegate),
                hInstance = hInstance,
                hCursor = NativeMethods.LoadCursorW(IntPtr.Zero, (IntPtr)NativeMethods.IDC_HAND),
                lpszClassName = toastClassName
            };
            NativeMethods.RegisterClassExW(ref toastWc);

            _hwnd = NativeMethods.CreateWindowExW(
                0,
                className,
                "KerkenezConnect_DaemonWindow",
                0,
                0, 0, 0, 0,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            try
            {
                NativeMethods.ChangeWindowMessageFilterEx(_hwnd, NativeMethods.WM_SHOW_KERKENEZ_CONNECT, NativeMethods.MSGFLT_ALLOW, IntPtr.Zero);
                NativeMethods.ChangeWindowMessageFilterEx(_hwnd, NativeMethods.WM_SEND_TO_DEVICE, NativeMethods.MSGFLT_ALLOW, IntPtr.Zero);
            }
            catch { }

            _isListeningClipboard = NativeMethods.AddClipboardFormatListener(_hwnd);

            _hIcon = NativeMethods.LoadTrayIconHandle();
            _trayFlyout = new NativeTrayFlyout(
                _daemon,
                _hwnd,
                (tab, deviceSettingsId) => LaunchUiSubprocess(tab: tab, deviceSettingsId: deviceSettingsId),
                ExitDaemon,
                PostToDaemonThread);
            AddOrUpdateTrayIcon(add: true);
            UpdateTooltip();

            // Subscribe to daemon & notification events
            NotificationService.OpenUiAction = tab => LaunchUiSubprocess(tab: tab);
            NotificationService.BalloonRequested += OnBalloonRequested;
            NotificationService.DesktopToastRequested += OnDesktopToastRequested;
            EventBus.Subscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Subscribe<DevicePairingRequestedEvent>(OnDevicePairingRequested);
            _daemon.NearbyShareManager.IncomingTransferRequested += OnIncomingNearbyTransferRequested;

            // Start Named Pipe & runtime_state.json IPC coordinator
            DaemonIpcService.StartDaemonServer(_daemon, () => PostToDaemonThread(ExitDaemon));

            // Cross-process event wait handle for Send To
            _sendToEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KerkenezConnect_SendTo_Event_" + Environment.UserName);
            _sendToWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _sendToEvent,
                (state, timedOut) => PostToDaemonThread(HandlePendingShare),
                null,
                -1,
                false);

            // Periodic low-overhead working set trim timer (every 10 seconds)
            NativeMethods.SetTimer(_hwnd, (UIntPtr)TIMER_WORKING_SET_TRIM, 10_000, IntPtr.Zero);

            // Post-startup and post-connection-burst memory trims
            _ = Task.Run(async () =>
            {
                await Task.Delay(2500);
                NativeMethods.TrimWorkingSet(compactHeap: true);
                await Task.Delay(250);
                NativeMethods.EmptyWorkingSetOnly();
                await Task.Delay(3500);
                NativeMethods.TrimWorkingSet(compactHeap: true);
                await Task.Delay(250);
                NativeMethods.EmptyWorkingSetOnly();
            });

            if (initialFilesToShare != null && initialFilesToShare.Count > 0)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(1200);
                    PostToDaemonThread(() => ShowSendToPopupMenu(initialFilesToShare));
                });
            }

            // Aggressive initial trim after startup completes
            NativeMethods.TrimWorkingSet(compactHeap: true);
            NativeMethods.EmptyWorkingSetOnly();

            // Pure Win32 Message Loop
            while (NativeMethods.GetMessageW(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
            }
        }

        public void PostToDaemonThread(Action action)
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;
            _uiQueue.Enqueue(action);
            NativeMethods.PostMessage(_hwnd, WM_INVOKE_ACTION, IntPtr.Zero, IntPtr.Zero);
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_INVOKE_ACTION)
            {
                while (_uiQueue.TryDequeue(out var action))
                {
                    try { action(); } catch { }
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
            {
                _daemon.NotifyWindowsClipboardChanged();
                return IntPtr.Zero;
            }

            if (msg == WM_TRAYICON)
            {
                uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
                if (mouseMsg == NativeMethods.WM_LBUTTONDBLCLK)
                {
                    NativeMethods.KillTimer(_hwnd, (UIntPtr)TIMER_SINGLE_CLICK);
                    _trayFlyout?.Close();
                    LaunchUiSubprocess();
                }
                else if (mouseMsg == NativeMethods.WM_LBUTTONUP)
                {
                    NativeMethods.GetCursorPos(out var pt);
                    _pendingTrayClickX = pt.X;
                    _pendingTrayClickY = pt.Y;
                    uint dblClickMs = NativeMethods.GetDoubleClickTime();
                    if (dblClickMs < 150) dblClickMs = 150;
                    if (dblClickMs > 300) dblClickMs = 300;
                    NativeMethods.SetTimer(_hwnd, (UIntPtr)TIMER_SINGLE_CLICK, dblClickMs, IntPtr.Zero);
                }
                else if (mouseMsg == NativeMethods.WM_RBUTTONUP || mouseMsg == NativeMethods.WM_CONTEXTMENU)
                {
                    NativeMethods.KillTimer(_hwnd, (UIntPtr)TIMER_SINGLE_CLICK);
                    NativeMethods.GetCursorPos(out var pt);
                    ToggleTrayFlyout(pt.X, pt.Y);
                }
                else if (mouseMsg == NativeMethods.NIN_BALLOONUSERCLICK)
                {
                    NotificationService.InvokeBalloonClicked();
                }
                return IntPtr.Zero;
            }

            if (msg == 0x0219) // WM_DEVICECHANGE
            {
                _daemon.DisplayDaemonManager.NotifyUsbDeviceChanged();
                return IntPtr.Zero;
            }

            if (msg == 0x0011) // WM_QUERYENDSESSION
            {
                return (IntPtr)1;
            }

            if (msg == 0x0016) // WM_ENDSESSION
            {
                if (wParam != IntPtr.Zero)
                {
                    DisconnectDisplayOnShutdown();
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_TIMER)
            {
                long timerId = wParam.ToInt64();
                if (timerId == TIMER_SINGLE_CLICK)
                {
                    NativeMethods.KillTimer(_hwnd, (UIntPtr)TIMER_SINGLE_CLICK);
                    ToggleTrayFlyout(_pendingTrayClickX, _pendingTrayClickY);
                }
                else if (timerId == TIMER_WORKING_SET_TRIM)
                {
                    if (!_daemon.NearbyShareManager.HasActiveTransfers && !_daemon.DisplayDaemonManager.HasActiveSession)
                    {
                        NativeMethods.EmptyWorkingSetOnly();
                    }
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_SHOW_KERKENEZ_CONNECT)
            {
                LaunchUiSubprocess();
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_SEND_TO_DEVICE)
            {
                HandlePendingShare();
                return IntPtr.Zero;
            }

            if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated)
            {
                _trayAdded = false;
                AddOrUpdateTrayIcon(add: true);
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_DESTROY)
            {
                RemoveTrayIcon();
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
            }

            return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void AddOrUpdateTrayIcon(bool add)
        {
            if (_hwnd == IntPtr.Zero) return;

            var nid = new NativeMethods.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _hIcon,
                szTip = _currentTooltip,
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };

            if (add || !_trayAdded)
            {
                _trayAdded = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref nid);
            }
            else
            {
                NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref nid);
            }
        }

        private void RemoveTrayIcon()
        {
            if (!_trayAdded || _hwnd == IntPtr.Zero) return;
            var nid = new NativeMethods.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1
            };
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref nid);
            _trayAdded = false;
        }

        public void ShowBalloonNotification(string title, string text, ToastIcon icon = ToastIcon.Info)
        {
            if (_hwnd == IntPtr.Zero) return;
            if (!_trayAdded)
            {
                AddOrUpdateTrayIcon(add: true);
            }

            uint infoFlag = icon switch
            {
                ToastIcon.Warning => NativeMethods.NIIF_WARNING,
                ToastIcon.Error => NativeMethods.NIIF_ERROR,
                ToastIcon.None => NativeMethods.NIIF_NONE,
                _ => NativeMethods.NIIF_INFO
            };

            string safeTitle = string.IsNullOrWhiteSpace(title) ? "Kerkenez Connect" : title;
            string safeText = string.IsNullOrWhiteSpace(text) ? safeTitle : text;

            if (safeTitle.Length > 63) safeTitle = safeTitle.Substring(0, 60) + "...";
            if (safeText.Length > 255) safeText = safeText.Substring(0, 252) + "...";

            var nid = new NativeMethods.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NativeMethods.NIF_INFO,
                szTip = _currentTooltip,
                szInfoTitle = safeTitle,
                szInfo = safeText,
                uTimeoutOrVersion = 3000,
                dwInfoFlags = infoFlag
            };

            bool ok = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref nid);
            if (!ok)
            {
                _trayAdded = false;
                AddOrUpdateTrayIcon(add: true);
                NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref nid);
            }
        }

        private void OnBalloonRequested(string title, string text, ToastIcon icon)
        {
            var s = _daemon.ConfigService.Settings;
            if (s.EnableNotificationMirroring && s.SendDesktopNotifications && s.EnableTrayNotifications)
            {
                PostToDaemonThread(() => ShowBalloonNotification(title, text, icon));
            }
        }

        private void OnBatteryChanged(BatteryStatusChangedEvent e) => PostToDaemonThread(UpdateTooltip);
        private void OnDeviceConnected(DeviceConnectedEvent e) => PostToDaemonThread(UpdateTooltip);
        private void OnDeviceDisconnected(DeviceDisconnectedEvent e) => PostToDaemonThread(UpdateTooltip);

        private void OnDevicePairingRequested(DevicePairingRequestedEvent e)
        {
            PostToDaemonThread(() => LaunchUiSubprocess(pairingDeviceId: e.DeviceId));
        }

        private void OnIncomingNearbyTransferRequested(NearbyTransferDto transfer)
        {
            string summary = transfer.FileNames.Count > 0
                ? string.Join(", ", transfer.FileNames.Take(2)) + (transfer.FileNames.Count > 2 ? $" (+{transfer.FileNames.Count - 2})" : "")
                : (transfer.TextPreview ?? "Text message");
            string pinLine = !string.IsNullOrWhiteSpace(transfer.VerificationPin)
                ? $"\r\nPIN: {transfer.VerificationPin}"
                : "";
            NotificationService.ShowToast(
                $"Incoming {transfer.ProtocolId} Transfer",
                $"{transfer.PeerName} wants to send: {summary}{pinLine}",
                "Kerkenez Connect",
                ToastIcon.Info,
                isQuiet: false,
                isPersistent: true,
                deviceName: transfer.PeerName);
            PostToDaemonThread(() => LaunchUiSubprocess(nearbyTransferId: transfer.TransferId));
        }

        private void UpdateTooltip()
        {
            try
            {
                var activeSessions = _daemon.ConnectionManager.ActiveSessions.ToList();
                string tt;
                if (activeSessions.Count > 0)
                {
                    var names = activeSessions.Select(s =>
                    {
                        string name = !string.IsNullOrWhiteSpace(s.DeviceName) ? s.DeviceName : s.DeviceId;
                        if (_daemon.PairingManager.TryGetDevice(s.DeviceId, out var dev) && dev != null && dev.LastBatteryPercent >= 0)
                        {
                            return $"{name} ({dev.LastBatteryPercent}%)";
                        }
                        return name;
                    });
                    tt = $"Kerkenez Connect: {string.Join(", ", names)}";
                }
                else
                {
                    int pairedCount = _daemon.PairingManager.PairedDevices.Count;
                    tt = pairedCount > 0 ? $"Kerkenez Connect: {pairedCount} paired" : "Kerkenez Connect: Listening";
                }

                if (tt.Length > 63) tt = tt.Substring(0, 60) + "...";
                _currentTooltip = tt;
                AddOrUpdateTrayIcon(add: false);
            }
            catch { }
        }

        private void ToggleTrayFlyout(int x, int y)
        {
            if (_trayFlyout != null)
            {
                _trayFlyout.ToggleAt(x, y);
                return;
            }
            ShowTrayContextMenu();
        }

        private void ShowTrayContextMenu()
        {
            _menuCommands.Clear();
            uint nextCmdId = 1000;

            IntPtr hMenu = NativeMethods.CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return;

            var subMenus = new List<IntPtr>();

            try
            {
                uint AddItem(IntPtr menu, string text, Action onClick, bool enabled = true)
                {
                    uint id = nextCmdId++;
                    uint flags = NativeMethods.MF_STRING | (enabled ? NativeMethods.MF_ENABLED : (NativeMethods.MF_GRAYED | NativeMethods.MF_DISABLED));
                    NativeMethods.AppendMenuW(menu, flags, (UIntPtr)id, text);
                    if (enabled)
                    {
                        _menuCommands[id] = onClick;
                    }
                    return id;
                }

                // 1. Open App (Default bold item)
                uint openId = AddItem(hMenu, "📱  Open App", () => LaunchUiSubprocess());
                NativeMethods.SetMenuDefaultItem(hMenu, openId, 0);

                NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

                // 2. Paired Devices Expandable Submenus
                var pairedDevices = _daemon.PairingManager.PairedDevices;
                if (pairedDevices.Count > 0)
                {
                    foreach (var dev in pairedDevices)
                    {
                        var activeSession = _daemon.ConnectionManager.ActiveSessions
                            .FirstOrDefault(sess => string.Equals(sess.DeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase));

                        bool isConnected = activeSession != null;
                        string statusSuffix;
                        if (isConnected)
                        {
                            if (dev.LastBatteryPercent >= 0)
                            {
                                string chg = dev.IsCharging ? " ⚡" : "";
                                statusSuffix = $" ({dev.LastBatteryPercent}%{chg})";
                            }
                            else
                            {
                                statusSuffix = " (Connected)";
                            }
                        }
                        else
                        {
                            statusSuffix = " (Offline)";
                        }

                        IntPtr hSub = NativeMethods.CreatePopupMenu();
                        subMenus.Add(hSub);

                        var capturedDev = dev;
                        var capturedSession = activeSession;

                        AddItem(hSub, "💬  SMS / Messages...", () =>
                        {
                            if (isConnected && capturedSession != null)
                            {
                                _ = _daemon.SmsPlugin.RequestConversationsAsync(capturedSession);
                            }
                            LaunchUiSubprocess(tab: SidebarTab.Sms);
                        });

                        AddItem(hSub, "🔔  See Notifications...", () =>
                        {
                            if (isConnected && capturedSession != null)
                            {
                                _ = _daemon.NotificationPlugin.RequestNotificationsAsync(capturedSession);
                            }
                            LaunchUiSubprocess(tab: SidebarTab.Notifications);
                        });

                        AddItem(hSub, "🔔  Send Ping", async () =>
                        {
                            if (capturedSession != null)
                            {
                                await _daemon.PingPlugin.SendPingAsync(capturedSession, "Ping from Kerkenez Connect");
                                NotificationService.ShowToast("Ping Sent", $"Sent ping to {capturedDev.DeviceName}.", "Kerkenez Connect");
                            }
                        }, enabled: isConnected);

                        AddItem(hSub, "📋  Sync Clipboard", async () =>
                        {
                            await _daemon.ClipboardPlugin.BroadcastLocalClipboardAsync();
                        }, enabled: isConnected);

                        NativeMethods.AppendMenuW(hSub, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

                        AddItem(hSub, "⚙️  Device Settings...", () =>
                        {
                            LaunchUiSubprocess(deviceSettingsId: capturedDev.DeviceId);
                        });

                        AddItem(hSub, capturedDev.EnableNotifications ? "🔔  Get Notifications: On" : "🔕  Get Notifications: Off", () =>
                        {
                            _daemon.PairingManager.UpdateDeviceSettings(capturedDev.DeviceId, d => d.EnableNotifications = !d.EnableNotifications);
                            _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        });

                        AddItem(hSub, capturedDev.ShowDesktopNotifications ? "🪟  Desktop Popups: On" : "🚫  Desktop Popups: Off", () =>
                        {
                            _daemon.PairingManager.UpdateDeviceSettings(capturedDev.DeviceId, d => d.ShowDesktopNotifications = !d.ShowDesktopNotifications);
                            _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        });

                        AddItem(hSub, capturedDev.QuietNotifications ? "🤫  Quiet Mode: On" : "🔊  Quiet Mode: Off", () =>
                        {
                            _daemon.PairingManager.UpdateDeviceSettings(capturedDev.DeviceId, d => d.QuietNotifications = !d.QuietNotifications);
                            _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        });

                        NativeMethods.AppendMenuW(hSub, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

                        AddItem(hSub, "❌  Unpair Device", () =>
                        {
                            int res = NativeMethods.MessageBoxW(
                                _hwnd,
                                $"Unpair {capturedDev.DeviceName}?",
                                "Kerkenez Connect",
                                NativeMethods.MB_YESNO | NativeMethods.MB_ICONQUESTION);
                            if (res == NativeMethods.IDYES)
                            {
                                if (capturedSession != null)
                                {
                                    _ = capturedSession.UnpairAsync();
                                }
                                else
                                {
                                    _daemon.PairingManager.SetPairingStatus(capturedDev.DeviceId, false);
                                }
                            }
                        });

                        string devIcon = DeviceIconHelper.GetDeviceIcon(dev.DeviceType);
                        NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_POPUP, (UIntPtr)(ulong)hSub.ToInt64(), $"{devIcon}  {dev.DeviceName}{statusSuffix}");
                    }
                }
                else
                {
                    AddItem(hMenu, "📱  No devices paired", () => { }, enabled: false);
                }

                NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

                // 3. Quick Global Actions & Nearby Share Toggles
                AddItem(hMenu, "📡  Open Quick Share...", () => LaunchUiSubprocess(tab: SidebarTab.QuickShare));
                AddItem(hMenu, "🖥️  Open Second Display...", () => LaunchUiSubprocess(tab: SidebarTab.SecondDisplay));

                foreach (var provider in _daemon.NearbyShareManager.GetProviderStatuses())
                {
                    string capturedProtocol = provider.ProtocolId;
                    if (provider.SupportsVisibilityTimer)
                    {
                        string label;
                        NearbyVisibilityMode nextMode;
                        if (!provider.IsRunning || provider.VisibilityMode == NearbyVisibilityMode.Off)
                        {
                            label = $"📡  {provider.DisplayName}: Off";
                            nextMode = NearbyVisibilityMode.Everyone10Min;
                        }
                        else if (provider.VisibilityMode == NearbyVisibilityMode.Everyone10Min)
                        {
                            int remMin = 10;
                            if (provider.ExpiresAtUnixMs.HasValue)
                            {
                                var rem = DateTimeOffset.FromUnixTimeMilliseconds(provider.ExpiresAtUnixMs.Value) - DateTimeOffset.UtcNow;
                                remMin = Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes));
                            }
                            label = $"📡  {provider.DisplayName}: On ({remMin}m)";
                            nextMode = NearbyVisibilityMode.AlwaysEveryone;
                        }
                        else
                        {
                            label = $"📡  {provider.DisplayName}: Always On";
                            nextMode = NearbyVisibilityMode.Off;
                        }

                        AddItem(hMenu, label, () =>
                        {
                            _ = _daemon.NearbyShareManager.SetProviderModeAsync(capturedProtocol, nextMode);
                        });
                    }
                    else
                    {
                        bool isRunning = provider.IsRunning;
                        string label = isRunning
                            ? $"📡  {provider.DisplayName}: On"
                            : $"📡  {provider.DisplayName}: Off";
                        NearbyVisibilityMode nextMode = isRunning
                            ? NearbyVisibilityMode.Off
                            : NearbyVisibilityMode.AlwaysEveryone;

                        AddItem(hMenu, label, () =>
                        {
                            _ = _daemon.NearbyShareManager.SetProviderModeAsync(capturedProtocol, nextMode);
                        });
                    }
                }

                NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

                AddItem(hMenu, "📋  Sync Clipboard Now", async () =>
                {
                    await _daemon.ClipboardPlugin.BroadcastLocalClipboardAsync();
                });

                var s = _daemon.ConfigService.Settings;
                bool notifsEnabled = s.EnableNotificationMirroring && s.SendDesktopNotifications && s.EnableTrayNotifications;
                string notifToggleText = notifsEnabled
                    ? "🔔  Notifications: Enabled"
                    : "🔕  Notifications: Disabled";

                AddItem(hMenu, notifToggleText, () =>
                {
                    if (notifsEnabled)
                    {
                        s.SendDesktopNotifications = false;
                        s.EnableTrayNotifications = false;
                    }
                    else
                    {
                        s.EnableNotificationMirroring = true;
                        s.SendDesktopNotifications = true;
                        s.EnableTrayNotifications = true;
                    }
                    _daemon.ConfigService.SaveConfig();
                    _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                });

                AddItem(hMenu, "⚙️  Settings...", () => LaunchUiSubprocess(tab: SidebarTab.Settings));

                NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

                // 4. Exit
                AddItem(hMenu, "❌  Exit Kerkenez Connect", ExitDaemon);

                NativeMethods.GetCursorPos(out var pt);
                NativeMethods.SetForegroundWindow(_hwnd);

                uint selected = (uint)NativeMethods.TrackPopupMenuEx(
                    hMenu,
                    NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY,
                    pt.X,
                    pt.Y,
                    _hwnd,
                    IntPtr.Zero);

                NativeMethods.PostMessage(_hwnd, (uint)NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);

                if (selected != 0 && _menuCommands.TryGetValue(selected, out var action))
                {
                    action();
                }
            }
            finally
            {
                foreach (var sub in subMenus)
                {
                    NativeMethods.DestroyMenu(sub);
                }
                NativeMethods.DestroyMenu(hMenu);
                _menuCommands.Clear();
                NativeMethods.EmptyWorkingSetOnly();
            }
        }

        public void HandlePendingShare()
        {
            try
            {
                string pendingFile = Path.Combine(ConfigService.AppDataFolder, "pending_share.txt");
                if (File.Exists(pendingFile))
                {
                    string[] lines = File.ReadAllLines(pendingFile);
                    try { File.Delete(pendingFile); } catch { }

                    var files = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
                    if (files.Count > 0)
                    {
                        ShowSendToPopupMenu(files);
                    }
                }
            }
            catch { }
        }

        private void ShowSendToPopupMenu(IReadOnlyList<string> filePaths)
        {
            if (filePaths == null || filePaths.Count == 0) return;

            var validFiles = new List<string>();
            var validFolders = new List<string>();
            var allValidPaths = new List<string>();

            foreach (var path in filePaths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (Directory.Exists(path))
                {
                    string full = Path.GetFullPath(path);
                    validFolders.Add(full);
                    allValidPaths.Add(full);
                }
                else if (File.Exists(path))
                {
                    string full = Path.GetFullPath(path);
                    validFiles.Add(full);
                    allValidPaths.Add(full);
                }
            }

            bool hasFolders = validFolders.Count > 0;

            if (allValidPaths.Count == 0)
            {
                ShowBalloonNotification("Send to Device", "No valid files or folders selected to share.", ToastIcon.Warning);
                return;
            }

            string headerTitle;
            if (allValidPaths.Count == 1 && validFiles.Count == 1)
            {
                var fi = new FileInfo(validFiles[0]);
                headerTitle = $"📄  {fi.Name} ({FormatFileSize(fi.Length)})";
            }
            else if (allValidPaths.Count == 1 && validFolders.Count == 1)
            {
                headerTitle = $"📂  {Path.GetFileName(validFolders[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))} (folder)";
            }
            else if (validFolders.Count == 0)
            {
                long totalBytes = validFiles.Sum(f => new FileInfo(f).Length);
                headerTitle = $"📁  {validFiles.Count} files ({FormatFileSize(totalBytes)})";
            }
            else
            {
                headerTitle = $"📁  {allValidPaths.Count} items ({validFiles.Count} files, {validFolders.Count} folders)";
            }

            _menuCommands.Clear();
            uint nextCmdId = 2000;

            IntPtr hMenu = NativeMethods.CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return;

            try
            {
                uint AddItem(string text, Action onClick, bool enabled = true)
                {
                    uint id = nextCmdId++;
                    uint flags = NativeMethods.MF_STRING | (enabled ? NativeMethods.MF_ENABLED : (NativeMethods.MF_GRAYED | NativeMethods.MF_DISABLED));
                    NativeMethods.AppendMenuW(hMenu, flags, (UIntPtr)id, text);
                    if (enabled)
                    {
                        _menuCommands[id] = onClick;
                    }
                    return id;
                }

                AddItem(headerTitle, () => { }, enabled: false);
                NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

                var activeSessions = _daemon.ConnectionManager.ActiveSessions.ToList();
                if (activeSessions.Count == 0)
                {
                    AddItem("⚠️  No KDE Connect devices connected", () => { }, enabled: false);
                }
                else
                {
                    AddItem("Send to which device?", () => { }, enabled: false);
                    foreach (var session in activeSessions)
                    {
                        string name = !string.IsNullOrWhiteSpace(session.DeviceName) ? session.DeviceName : session.DeviceId;
                        string batteryInfo = "";
                        _daemon.PairingManager.TryGetDevice(session.DeviceId, out var dev);
                        if (dev != null && dev.LastBatteryPercent >= 0)
                        {
                            string chg = dev.IsCharging ? " ⚡" : "";
                            batteryInfo = $" ({dev.LastBatteryPercent}%{chg})";
                        }

                        string devType = dev?.DeviceType ?? session.DeviceType;
                        string devIcon = DeviceIconHelper.GetDeviceIcon(devType);
                        var targetSession = session;
                        AddItem($"{devIcon}  {name}{batteryInfo}", () =>
                        {
                            if (hasFolders)
                            {
                                ShowBalloonNotification(
                                    "Send to Device",
                                    "Folder sharing is not supported by KDE Connect. Use \"Send to nearby devices...\" or select individual files.",
                                    ToastIcon.Warning);
                                return;
                            }

                            _ = Task.Run(async () =>
                            {
                                int total = validFiles.Count;
                                for (int i = 0; i < total; i++)
                                {
                                    string curFile = validFiles[i];
                                    string prefix = total > 1 ? $"({i + 1}/{total}) " : "";
                                    await _daemon.FileTransferService.SendFileToDeviceAsync(curFile, targetSession, (title, text, icon) =>
                                    {
                                        PostToDaemonThread(() => ShowBalloonNotification(title, $"{prefix}{text}", icon));
                                    });
                                }
                            });
                        });
                    }
                }

                NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
                AddItem("📡  Send to nearby devices...", () =>
                {
                    DaemonIpcService.WriteStagedNearbySendPaths(allValidPaths);
                    LaunchUiSubprocess(nearbySend: true);
                });

                NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
                AddItem("✕  Cancel", () => { });

                NativeMethods.GetCursorPos(out var pt);
                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                NativeMethods.SetForegroundWindow(_hwnd);

                uint selected = (uint)NativeMethods.TrackPopupMenuEx(
                    hMenu,
                    NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY,
                    pt.X,
                    pt.Y,
                    _hwnd,
                    IntPtr.Zero);

                NativeMethods.PostMessage(_hwnd, (uint)NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);

                if (selected != 0 && _menuCommands.TryGetValue(selected, out var action))
                {
                    action();
                }
            }
            finally
            {
                NativeMethods.DestroyMenu(hMenu);
                _menuCommands.Clear();
            }
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes >= 1024 * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.1} GB";
            if (bytes >= 1024 * 1024)
                return $"{bytes / (1024.0 * 1024.0):0.1} MB";
            return $"{Math.Max(1, bytes / 1024)} KB";
        }

        public void LaunchUiSubprocess(
            SidebarTab? tab = null,
            string? deviceSettingsId = null,
            string? pairingDeviceId = null,
            bool nearbySend = false,
            string? nearbyTransferId = null)
        {
            try
            {
                // Flush latest state to runtime_state.json before waking or spawning UI subprocess
                DaemonIpcService.WriteRuntimeStateNow(_daemon);

                // Write UI navigation request if specific view/dialog was requested
                try
                {
                    string reqContent = "";
                    if (!string.IsNullOrWhiteSpace(deviceSettingsId))
                        reqContent = "device-settings:" + deviceSettingsId;
                    else if (!string.IsNullOrWhiteSpace(pairingDeviceId))
                        reqContent = "pairing:" + pairingDeviceId;
                    else if (!string.IsNullOrWhiteSpace(nearbyTransferId))
                        reqContent = "nearby-transfer:" + nearbyTransferId;
                    else if (nearbySend)
                        reqContent = "nearby-send";
                    else if (tab.HasValue)
                        reqContent = "tab:" + tab.Value;

                    if (!string.IsNullOrEmpty(reqContent))
                    {
                        File.WriteAllText(DaemonIpcService.UiRequestFilePath, reqContent);
                    }
                }
                catch { }

                // Check if UI subprocess is already running
                if (EventWaitHandle.TryOpenExisting(@"Local\KerkenezConnect_ShowUI_Event_" + Environment.UserName, out var uiEv))
                {
                    using (uiEv)
                    {
                        NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                        uiEv.Set();
                        return;
                    }
                }

                // Spawn new UI subprocess
                string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");
                var argsList = new List<string> { "--ui" };
                if (tab.HasValue)
                {
                    argsList.Add("--tab");
                    argsList.Add(tab.Value.ToString());
                }
                if (nearbySend)
                {
                    argsList.Add("--nearby-send");
                }
                if (!string.IsNullOrWhiteSpace(deviceSettingsId))
                {
                    argsList.Add("--device-settings");
                    argsList.Add($"\"{deviceSettingsId}\"");
                }
                if (!string.IsNullOrWhiteSpace(pairingDeviceId))
                {
                    argsList.Add("--pairing");
                    argsList.Add($"\"{pairingDeviceId}\"");
                }
                if (!string.IsNullOrWhiteSpace(nearbyTransferId))
                {
                    argsList.Add("--nearby-transfer");
                    argsList.Add($"\"{nearbyTransferId}\"");
                }

                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Join(" ", argsList),
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                var proc = Process.Start(psi);
                if (proc != null)
                {
                    NativeMethods.AllowSetForegroundWindow((uint)proc.Id);
                    proc.Dispose();
                }
            }
            catch { }
        }

        #region Pure Win32 Desktop Toast Banner (Zero WinForms / Zero GDI+)

        private sealed class NativeToastWindow
        {
            public IntPtr Hwnd;
            public string HeaderText = "";
            public string Title = "";
            public string Message = "";
            public bool IsPersistent;
            public Action? OnClick;
        }

        private void EnsureToastGdiResources()
        {
            if (_toastBrushBg == IntPtr.Zero)
            {
                _toastBrushBg = NativeMethods.CreateSolidBrush(NativeMethods.RGB(24, 28, 36));
                _toastBrushBorder = NativeMethods.CreateSolidBrush(NativeMethods.RGB(51, 65, 85));
                _toastBrushAccentBlue = NativeMethods.CreateSolidBrush(NativeMethods.RGB(59, 130, 246));
                _toastBrushAccentGold = NativeMethods.CreateSolidBrush(NativeMethods.RGB(245, 158, 11));
                _toastFontHeader = NativeMethods.CreateFontW(-11, 0, 0, 0, NativeMethods.FW_BOLD, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
                _toastFontTitle = NativeMethods.CreateFontW(-14, 0, 0, 0, NativeMethods.FW_BOLD, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
                _toastFontBody = NativeMethods.CreateFontW(-12, 0, 0, 0, NativeMethods.FW_NORMAL, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
            }
        }

        private void OnDesktopToastRequested(
            string title,
            string message,
            string? appName,
            string? deviceName,
            bool isPersistent,
            Action? onClickAction)
        {
            PostToDaemonThread(() => ShowNativeToast(title, message, appName, deviceName, isPersistent, onClickAction));
        }

        private void ShowNativeToast(
            string title,
            string message,
            string? appName,
            string? deviceName,
            bool isPersistent,
            Action? onClickAction)
        {
            EnsureToastGdiResources();

            if (_activeToasts.Count >= 4)
            {
                DismissNativeToast(_activeToasts[0]);
            }

            string sourceInfo = !string.IsNullOrWhiteSpace(appName)
                ? (!string.IsNullOrWhiteSpace(deviceName) ? $"{appName} • {deviceName}" : appName)
                : (!string.IsNullOrWhiteSpace(deviceName) ? deviceName : "Notification");
            if (isPersistent)
            {
                sourceInfo += "   📌 PERSISTENT";
            }

            const int width = 360;
            const int height = 88;
            int index = _activeToasts.Count;
            GetToastPosition(index, width, height, out int x, out int y);

            string toastClassName = "KerkenezConnect_ToastBanner_" + Environment.ProcessId;
            IntPtr hwndToast = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_LAYERED,
                toastClassName,
                "",
                NativeMethods.WS_POPUP,
                x, y, width, height,
                IntPtr.Zero,
                IntPtr.Zero,
                NativeMethods.GetModuleHandleW(null),
                IntPtr.Zero);

            if (hwndToast == IntPtr.Zero) return;

            NativeMethods.SetLayeredWindowAttributes(hwndToast, 0, 248, NativeMethods.LWA_ALPHA);

            var toast = new NativeToastWindow
            {
                Hwnd = hwndToast,
                HeaderText = sourceInfo.ToUpperInvariant(),
                Title = title,
                Message = (message ?? "").Replace("\r\n", " ").Replace("\n", " "),
                IsPersistent = isPersistent,
                OnClick = onClickAction
            };

            _activeToasts.Add(toast);
            NativeMethods.ShowWindow(hwndToast, NativeMethods.SW_SHOWNOACTIVATE);

            if (!isPersistent)
            {
                NativeMethods.SetTimer(hwndToast, (UIntPtr)1, 5000, IntPtr.Zero);
            }
        }

        private static void GetToastPosition(int index, int width, int height, out int x, out int y)
        {
            if (!NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETWORKAREA, 0, out var workArea, 0))
            {
                workArea = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
            }
            x = workArea.Right - width - 16;
            y = workArea.Bottom - ((index + 1) * (height + 10)) - 8;
        }

        private static void DismissNativeToast(NativeToastWindow toast)
        {
            if (toast.Hwnd != IntPtr.Zero)
            {
                NativeMethods.KillTimer(toast.Hwnd, (UIntPtr)1);
                NativeMethods.DestroyWindow(toast.Hwnd);
                toast.Hwnd = IntPtr.Zero;
            }
            _activeToasts.Remove(toast);

            for (int i = 0; i < _activeToasts.Count; i++)
            {
                GetToastPosition(i, 360, 88, out int x, out int y);
                NativeMethods.SetWindowPos(_activeToasts[i].Hwnd, IntPtr.Zero, x, y, 360, 88, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);
            }
        }

        private IntPtr ToastWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == NativeMethods.WM_PAINT)
            {
                var toast = _activeToasts.FirstOrDefault(t => t.Hwnd == hWnd);
                IntPtr hdc = NativeMethods.BeginPaint(hWnd, out var ps);
                if (hdc != IntPtr.Zero && toast != null)
                {
                    var fullRect = new NativeMethods.RECT { Left = 0, Top = 0, Right = 360, Bottom = 88 };
                    NativeMethods.FillRect(hdc, ref fullRect, _toastBrushBg);
                    NativeMethods.FrameRect(hdc, ref fullRect, _toastBrushBorder);

                    var accentRect = new NativeMethods.RECT { Left = 0, Top = 0, Right = 4, Bottom = 88 };
                    NativeMethods.FillRect(hdc, ref accentRect, toast.IsPersistent ? _toastBrushAccentGold : _toastBrushAccentBlue);

                    NativeMethods.SetBkMode(hdc, NativeMethods.TRANSPARENT);

                    // Header
                    IntPtr oldFont = NativeMethods.SelectObject(hdc, _toastFontHeader);
                    NativeMethods.SetTextColor(hdc, NativeMethods.RGB(148, 163, 184));
                    var headerRect = new NativeMethods.RECT { Left = 14, Top = 10, Right = 325, Bottom = 26 };
                    NativeMethods.DrawTextW(hdc, toast.HeaderText, -1, ref headerRect, NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);

                    // Close X
                    var closeRect = new NativeMethods.RECT { Left = 330, Top = 8, Right = 354, Bottom = 26 };
                    NativeMethods.DrawTextW(hdc, "✕", -1, ref closeRect, NativeMethods.DT_SINGLELINE | NativeMethods.DT_NOPREFIX);

                    // Title
                    NativeMethods.SelectObject(hdc, _toastFontTitle);
                    NativeMethods.SetTextColor(hdc, NativeMethods.RGB(241, 245, 249));
                    var titleRect = new NativeMethods.RECT { Left = 14, Top = 28, Right = 344, Bottom = 48 };
                    NativeMethods.DrawTextW(hdc, toast.Title, -1, ref titleRect, NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);

                    // Message
                    NativeMethods.SelectObject(hdc, _toastFontBody);
                    NativeMethods.SetTextColor(hdc, NativeMethods.RGB(203, 213, 225));
                    var msgRect = new NativeMethods.RECT { Left = 14, Top = 49, Right = 344, Bottom = 82 };
                    NativeMethods.DrawTextW(hdc, toast.Message, -1, ref msgRect, NativeMethods.DT_WORDBREAK | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);

                    NativeMethods.SelectObject(hdc, oldFont);
                }
                NativeMethods.EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_LBUTTONUP)
            {
                var toast = _activeToasts.FirstOrDefault(t => t.Hwnd == hWnd);
                if (toast != null)
                {
                    int clickX = (short)(lParam.ToInt64() & 0xFFFF);
                    int clickY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    bool clickedClose = clickX >= 325 && clickY <= 30;
                    var cb = toast.OnClick;
                    DismissNativeToast(toast);
                    if (!clickedClose)
                    {
                        cb?.Invoke();
                    }
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_TIMER)
            {
                var toast = _activeToasts.FirstOrDefault(t => t.Hwnd == hWnd);
                if (toast != null)
                {
                    DismissNativeToast(toast);
                }
                return IntPtr.Zero;
            }

            return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        #endregion

        private void DisconnectDisplayOnShutdown()
        {
            try
            {
                if (_daemon.DisplayDaemonManager.HasActiveSession)
                {
                    _daemon.DisplayDaemonManager.DisconnectAsync(DisplayErrorCodes.UserStopped).Wait(2500);
                }
            }
            catch { }
        }

        public void ExitDaemon()
        {
            if (_disposed) return;
            DisconnectDisplayOnShutdown();
            try { _trayFlyout?.Close(); } catch { }
            RemoveTrayIcon();
            if (_hwnd != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            NativeMethods.PostQuitMessage(0);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            NotificationService.BalloonRequested -= OnBalloonRequested;
            NotificationService.DesktopToastRequested -= OnDesktopToastRequested;
            EventBus.Unsubscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
            EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Unsubscribe<DevicePairingRequestedEvent>(OnDevicePairingRequested);
            _daemon.NearbyShareManager.IncomingTransferRequested -= OnIncomingNearbyTransferRequested;

            DaemonIpcService.StopDaemonServer();

            try { _sendToWaitHandle?.Unregister(null); } catch { }
            try { _sendToEvent?.Dispose(); } catch { }

            try { _trayFlyout?.Dispose(); } catch { }
            _trayFlyout = null;

            RemoveTrayIcon();

            if (_isListeningClipboard && _hwnd != IntPtr.Zero)
            {
                try { NativeMethods.RemoveClipboardFormatListener(_hwnd); } catch { }
                _isListeningClipboard = false;
            }

            foreach (var t in _activeToasts.ToArray())
            {
                DismissNativeToast(t);
            }

            if (_toastFontHeader != IntPtr.Zero) NativeMethods.DeleteObject(_toastFontHeader);
            if (_toastFontTitle != IntPtr.Zero) NativeMethods.DeleteObject(_toastFontTitle);
            if (_toastFontBody != IntPtr.Zero) NativeMethods.DeleteObject(_toastFontBody);
            if (_toastBrushBg != IntPtr.Zero) NativeMethods.DeleteObject(_toastBrushBg);
            if (_toastBrushBorder != IntPtr.Zero) NativeMethods.DeleteObject(_toastBrushBorder);
            if (_toastBrushAccentBlue != IntPtr.Zero) NativeMethods.DeleteObject(_toastBrushAccentBlue);
            if (_toastBrushAccentGold != IntPtr.Zero) NativeMethods.DeleteObject(_toastBrushAccentGold);

            if (_hwnd != IntPtr.Zero)
            {
                try { NativeMethods.DestroyWindow(_hwnd); } catch { }
                _hwnd = IntPtr.Zero;
            }

            if (_hIcon != IntPtr.Zero)
            {
                try { NativeMethods.DestroyIcon(_hIcon); } catch { }
                _hIcon = IntPtr.Zero;
            }
        }
    }
}
