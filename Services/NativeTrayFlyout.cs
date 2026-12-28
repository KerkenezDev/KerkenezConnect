using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using KerkenezConnect.Common;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services
{
    /// <summary>
    /// Pure-Win32, zero-WinForms, zero-System.Drawing frosted-glass system tray flyout aligned with
    /// the Kerkenez Suite architecture (KerkenezVault / KerkenezPeripheral / KerkenezMusic):
    /// - Fresh non-layered WS_POPUP with real live Windows DWM Acrylic + native rounded corners & shadow
    /// - True cursor-anchored positioning (opens directly above/below tray click cursor)
    /// - Fast 16x16 StretchBlt backdrop luminance sampler boosting tint opacity on opposite backgrounds
    /// - 2x supersampled Segoe UI Variable Text rendering + dual-matte alpha-correct app.ico compositing
    /// - Native WM_ACTIVATE dismissal + scoped WH_MOUSE_LL hook so outside clicks always dismiss
    /// - Full DestroyWindow + buffer release on close so steady-state daemon RAM stays minimal
    /// </summary>
    public sealed class NativeTrayFlyout : IDisposable
    {
        private const int TIMER_TICK = 10;
        private const int TextSupersample = 2;

        private const int LogicalCardWidth = 304;
        private const int LogicalHeaderHeight = 46;
        private const int LogicalDeviceRowHeight = 48;
        private const int LogicalDeviceDrawerHeight = 76;
        private const int LogicalDeviceGap = 6;
        private const int LogicalDeviceListMinHeight = 196;
        private const int LogicalDeviceListMaxHeight = 264;
        private const int LogicalNearbySectionHeight = 68;
        private const int LogicalFooterHeight = 44;
        private const int LogicalPadX = 11;

        public enum DisplayFooterButtonState
        {
            GrayedOut = 0,
            Ready = 1,
            Active = 2
        }

        internal enum HitAction
        {
            None,
            OpenApp,
            ToggleDevice,
            DevicePing,
            DeviceSms,
            DeviceNotifsView,
            DeviceToggleNotifs,
            DeviceToggleQuiet,
            DeviceSettings,
            CycleProvider,
            OpenQuickShare,
            OpenSecondDisplay,
            DisplayFooterAction,
            ToggleRcloneCard,
            RcloneStopAll,
            RcloneKickPeer,
            RcloneCopyWebUrl,
            OpenRclone,
            OpenSettings,
            ToggleGlobalNotifs,
            ExitDaemon
        }

        internal sealed class RcloneFlyoutCardModel
        {
            public string Title { get; init; } = string.Empty;
            public string Subtitle { get; init; } = string.Empty;
            public string RightMetric { get; init; } = string.Empty;
            public List<string> DetailLines { get; init; } = new();
            public bool HasActiveServes { get; init; }
            public string? FirstActiveTransferJobId { get; init; }
            public string? FirstActivePeerSessionId { get; init; }
            public string? FirstWebServeUrl { get; init; }
        }

        private readonly struct HitBox
        {
            public readonly int X;
            public readonly int Y;
            public readonly int W;
            public readonly int H;
            public readonly HitAction Action;
            public readonly string Id;
            public readonly string Key;
            public readonly bool Enabled;

            public HitBox(int x, int y, int w, int h, HitAction action, string id = "", string key = "", bool enabled = true)
            {
                X = x;
                Y = y;
                W = w;
                H = h;
                Action = action;
                Id = id;
                Key = key;
                Enabled = enabled;
            }

            public bool Contains(int px, int py) => px >= X && px < X + W && py >= Y && py < Y + H;
        }

        private readonly struct Palette
        {
            public readonly bool IsDark;
            public readonly uint AcrylicGradientAbgr;
            public readonly uint DwmBorderColorRef;
            public readonly int BgBase;
            public readonly int CardBg;
            public readonly int CardHoverBg;
            public readonly int CardExpandedBg;
            public readonly int CardBorder;
            public readonly int Divider;
            public readonly int PillBg;
            public readonly int PillHoverBg;
            public readonly int PillBorder;
            public readonly int Accent;
            public readonly int AccentSoft;
            public readonly int AccentText;
            public readonly int AccentBorder;
            public readonly int Success;
            public readonly int SuccessSoft;
            public readonly int DangerHoverBg;
            public readonly int DangerText;
            public readonly int TextPrimary;
            public readonly int TextSecondary;
            public readonly int TextMuted;
            public readonly int ScrollTrack;
            public readonly int ScrollThumb;

            public Palette(bool isDark, double backdropLuminance, bool enableTransparency)
            {
                IsDark = isDark;
                byte alpha = ComputeAdaptiveTintAlpha(isDark, backdropLuminance);
                double lum = Math.Clamp(backdropLuminance, 0.0, 1.0);

                if (isDark)
                {
                    double opp = enableTransparency ? Math.Clamp((lum - 0.45) / 0.50, 0.0, 1.0) : 0.0;
                    // ABGR packed for DWM ACCENT_POLICY GradientColor (#101218)
                    AcrylicGradientAbgr = ((uint)alpha << 24) | 0x0018_1210u;
                    DwmBorderColorRef = NativeMethods.RGB(52, 56, 66);
                    BgBase = PackArgb(255, 22, 24, 30);
                    CardBg = PackArgb((byte)Math.Round(34 + opp * 34), 255, 255, 255);
                    CardHoverBg = PackArgb((byte)Math.Round(52 + opp * 34), 255, 255, 255);
                    CardExpandedBg = PackArgb((byte)Math.Round(46 + opp * 36), 255, 255, 255);
                    CardBorder = PackArgb((byte)Math.Round(36 + opp * 24), 255, 255, 255);
                    Divider = PackArgb((byte)Math.Round(32 + opp * 22), 255, 255, 255);
                    PillBg = PackArgb((byte)Math.Round(32 + opp * 28), 255, 255, 255);
                    PillHoverBg = PackArgb((byte)Math.Round(60 + opp * 30), 255, 255, 255);
                    PillBorder = PackArgb((byte)Math.Round(38 + opp * 24), 255, 255, 255);
                    Accent = PackArgb(255, 59, 130, 246);
                    AccentSoft = PackArgb((byte)Math.Round(70 + opp * 45), 59, 130, 246);
                    AccentText = PackArgb(255, 191, 219, 254);
                    AccentBorder = PackArgb(125, 96, 165, 250);
                    Success = PackArgb(255, 52, 211, 153);
                    SuccessSoft = PackArgb((byte)Math.Round(56 + opp * 40), 34, 197, 94);
                    DangerHoverBg = PackArgb(210, 220, 38, 38);
                    DangerText = PackArgb(255, 252, 165, 165);
                    TextPrimary = PackArgb(255, 245, 247, 250);
                    TextSecondary = PackArgb(255, 210, 218, 230);
                    TextMuted = PackArgb(255, (byte)Math.Round(154 + opp * 26), (byte)Math.Round(166 + opp * 24), (byte)Math.Round(186 + opp * 20));
                    ScrollTrack = PackArgb(24, 255, 255, 255);
                    ScrollThumb = PackArgb(100, 255, 255, 255);
                }
                else
                {
                    double opp = enableTransparency ? Math.Clamp((0.55 - lum) / 0.50, 0.0, 1.0) : 0.0;
                    // ABGR packed for DWM ACCENT_POLICY GradientColor (#F8F9FC)
                    AcrylicGradientAbgr = ((uint)alpha << 24) | 0x00FC_F9F8u;
                    DwmBorderColorRef = NativeMethods.RGB(208, 212, 220);
                    BgBase = PackArgb(255, 245, 247, 250);
                    CardBg = PackArgb((byte)Math.Round(140 + opp * 72), 255, 255, 255);
                    CardHoverBg = PackArgb((byte)Math.Round(190 + opp * 45), 255, 255, 255);
                    CardExpandedBg = PackArgb((byte)Math.Round(176 + opp * 52), 255, 255, 255);
                    CardBorder = PackArgb((byte)Math.Round(34 + opp * 20), 15, 23, 42);
                    Divider = PackArgb((byte)Math.Round(28 + opp * 20), 15, 23, 42);
                    PillBg = PackArgb((byte)Math.Round(132 + opp * 72), 255, 255, 255);
                    PillHoverBg = PackArgb((byte)Math.Round(205 + opp * 35), 255, 255, 255);
                    PillBorder = PackArgb((byte)Math.Round(38 + opp * 20), 15, 23, 42);
                    Accent = PackArgb(255, 37, 99, 235);
                    AccentSoft = PackArgb((byte)Math.Round(46 + opp * 36), 37, 99, 235);
                    AccentText = PackArgb(255, 29, 78, 216);
                    AccentBorder = PackArgb(100, 37, 99, 235);
                    Success = PackArgb(255, 22, 163, 74);
                    SuccessSoft = PackArgb((byte)Math.Round(40 + opp * 34), 22, 163, 74);
                    DangerHoverBg = PackArgb(220, 220, 38, 38);
                    DangerText = PackArgb(255, 185, 28, 28);
                    TextPrimary = PackArgb(255, 15, 23, 42);
                    TextSecondary = PackArgb(255, 51, 65, 85);
                    TextMuted = PackArgb(255, (byte)Math.Round(100 - opp * 24), (byte)Math.Round(114 - opp * 24), (byte)Math.Round(135 - opp * 22));
                    ScrollTrack = PackArgb(22, 15, 23, 42);
                    ScrollThumb = PackArgb(84, 15, 23, 42);
                }
            }
        }

        private readonly ConnectDaemonService _daemon;
        private readonly IntPtr _ownerHwnd;
        private readonly Action<SidebarTab?, string?> _openUiAction;
        private readonly Action _exitDaemonAction;
        private readonly Action<Action> _postToDaemonThread;
        private readonly NativeMethods.WndProcDelegate _wndProcDelegate;
        private readonly NativeMethods.LowLevelMouseProc _mouseHookDelegate;
        private readonly string _className;
        private readonly string _uiFontFace;
        private readonly List<HitBox> _hitBoxes = new();

        private IntPtr _hwnd;
        private IntPtr _mouseHook;
        private IntPtr _cursorArrow;
        private IntPtr _cursorHand;
        private bool _classRegistered;
        private bool _isOpen;
        private bool _closing;
        private bool _disposed;
        private bool _acrylicActive;
        private bool _trackingMouseLeave;
        private double _backdropLuminance = 0.25;
        private bool _enableTransparency = true;

        private NativeMethods.RECT _visibleCardRect;
        private long _openedAtTick;
        private long _closedAtTick;

        // UI State
        private int _anchorX;
        private int _anchorY;
        private int _pinnedBottomY;
        private NativeMethods.RECT _workArea;
        private double _scale = 1.0;
        private int _cardW;
        private string? _expandedDeviceId;
        private bool _rcloneCardExpanded;
        private long _lastRcloneRepaintTick;
        private int _scrollOffset;
        private int _maxScroll;
        private int _deviceViewportHeight;
        private string? _hoveredKey;
        private string? _pingedDeviceId;
        private long _pingedUntilTick;
        private volatile bool _displayScanning;

        // Render DIB & 2x supersampled GDI text scratch buffer (allocated only while open)
        private IntPtr _canvasDc;
        private IntPtr _canvasBmp;
        private IntPtr _canvasOldBmp;
        private IntPtr _canvasBits;
        private int _canvasW;
        private int _canvasH;
        private int[]? _canvasPixels;

        private IntPtr _textDc;
        private IntPtr _textBmp;
        private IntPtr _textOldBmp;
        private IntPtr _textBits;
        private int _textW;
        private int _textH;
        private int[]? _textPixels;

        private IntPtr _fontTitle;
        private IntPtr _fontBold;
        private IntPtr _fontSemi;
        private IntPtr _fontSmall;
        private IntPtr _fontSmallBold;
        private double _fontsScale;
        private int[]? _appIconPremulBgra;
        private int _appIconSize;

        public bool IsOpen => _isOpen;

        public NativeTrayFlyout(
            ConnectDaemonService daemon,
            IntPtr ownerHwnd,
            Action<SidebarTab?, string?> openUiAction,
            Action exitDaemonAction,
            Action<Action> postToDaemonThread)
        {
            _daemon = daemon;
            _ownerHwnd = ownerHwnd;
            _openUiAction = openUiAction;
            _exitDaemonAction = exitDaemonAction;
            _postToDaemonThread = postToDaemonThread;
            _wndProcDelegate = FlyoutWndProc;
            _mouseHookDelegate = MouseHookCallback;
            _className = "KerkenezConnect_TrayFlyout_" + Environment.ProcessId;
            _uiFontFace = ResolveUiFontName();
            _cursorArrow = NativeMethods.LoadCursorW(IntPtr.Zero, (IntPtr)NativeMethods.IDC_ARROW);
            _cursorHand = NativeMethods.LoadCursorW(IntPtr.Zero, (IntPtr)NativeMethods.IDC_HAND);
        }

        private static string ResolveUiFontName()
        {
            try
            {
                string fontsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
                if (File.Exists(Path.Combine(fontsDir, "SegUIVar.ttf")))
                {
                    return "Segoe UI Variable Text";
                }
            }
            catch { }
            return "Segoe UI";
        }

        // ==================== Internal Testable Helpers ====================
        internal static bool ResolveIsDarkTheme(string? setting, bool systemUsesLightTheme)
        {
            if (string.Equals(setting, "Dark", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(setting, "Light", StringComparison.OrdinalIgnoreCase)) return false;
            return !systemUsesLightTheme;
        }

        internal static double ComputeRelativeLuminance(byte r, byte g, byte b)
        {
            return (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        }

        internal static double ComputeRegionLuminance(int[] bgraPixels, int stride, int x, int y, int w, int h)
        {
            if (bgraPixels == null || bgraPixels.Length == 0 || stride <= 0 || w <= 0 || h <= 0)
            {
                return 0.5;
            }

            int totalRows = bgraPixels.Length / stride;
            int x0 = Math.Clamp(x, 0, stride - 1);
            int y0 = Math.Clamp(y, 0, Math.Max(0, totalRows - 1));
            int x1 = Math.Clamp(x + w, x0 + 1, stride);
            int y1 = Math.Clamp(y + h, y0 + 1, Math.Max(y0 + 1, totalRows));

            int stepX = Math.Max(1, (x1 - x0) / 16);
            int stepY = Math.Max(1, (y1 - y0) / 16);

            double sum = 0;
            int count = 0;
            for (int py = y0; py < y1; py += stepY)
            {
                int row = py * stride;
                for (int px = x0; px < x1; px += stepX)
                {
                    int c = bgraPixels[row + px];
                    byte r = (byte)((c >> 16) & 0xFF);
                    byte g = (byte)((c >> 8) & 0xFF);
                    byte b = (byte)(c & 0xFF);
                    sum += ComputeRelativeLuminance(r, g, b);
                    count++;
                }
            }

            return count > 0 ? sum / count : 0.5;
        }

        internal static byte ComputeAdaptiveTintAlpha(bool isDarkTheme, double backgroundLuminance)
        {
            double lum = Math.Clamp(backgroundLuminance, 0.0, 1.0);
            if (isDarkTheme)
            {
                // Matches KerkenezVault: 0x80 (128) on dark bg -> 0xE0 (224) on bright white bg
                double opp = Math.Clamp((lum - 0.45) / 0.50, 0.0, 1.0);
                return (byte)Math.Round(128.0 + opp * (224.0 - 128.0));
            }
            else
            {
                // Matches KerkenezVault: 0xB0 (176) on light bg -> 0xEE (238) on dark/black bg
                double opp = Math.Clamp((0.55 - lum) / 0.50, 0.0, 1.0);
                return (byte)Math.Round(176.0 + opp * (238.0 - 176.0));
            }
        }

        internal static int ComputeDeviceViewportHeight(int contentHeight, int minHeight, int maxHeight)
        {
            return Math.Clamp(contentHeight, minHeight, maxHeight);
        }

        internal static bool ShouldDismissOnOutsideMouseDown(int msg, int screenX, int screenY, NativeMethods.RECT cardRect)
        {
            bool isMouseDown = msg is NativeMethods.WM_LBUTTONDOWN
                or NativeMethods.WM_RBUTTONDOWN
                or NativeMethods.WM_MBUTTONDOWN
                or NativeMethods.WM_NCLBUTTONDOWN
                or NativeMethods.WM_NCRBUTTONDOWN;
            if (!isMouseDown) return false;

            bool inside = screenX >= cardRect.Left && screenX < cardRect.Right &&
                          screenY >= cardRect.Top && screenY < cardRect.Bottom;
            return !inside;
        }

        internal static bool ShouldSuppressReopen(long closedAtTick, long nowTick, long debounceMs = 250)
        {
            if (closedAtTick <= 0) return false;
            long elapsed = nowTick - closedAtTick;
            return elapsed >= 0 && elapsed < debounceMs;
        }

        internal static NearbyVisibilityMode NextVisibilityMode(bool isRunning, NearbyVisibilityMode current)
        {
            if (!isRunning || current == NearbyVisibilityMode.Off)
                return NearbyVisibilityMode.Everyone10Min;
            if (current == NearbyVisibilityMode.Everyone10Min)
                return NearbyVisibilityMode.AlwaysEveryone;
            return NearbyVisibilityMode.Off;
        }

        internal static DisplayFooterButtonState ResolveDisplayFooterState(
            bool driverInstalled,
            DisplaySessionPhase sessionPhase,
            bool hasReadyPairedDevice)
        {
            if (sessionPhase is DisplaySessionPhase.Active or DisplaySessionPhase.StartingDriver or DisplaySessionPhase.Handshaking)
            {
                return DisplayFooterButtonState.Active;
            }
            if (driverInstalled && hasReadyPairedDevice)
            {
                return DisplayFooterButtonState.Ready;
            }
            return DisplayFooterButtonState.GrayedOut;
        }

        internal static NativeMethods.RECT CalculateFlyoutBounds(
            int cursorX,
            int cursorY,
            int width,
            int height,
            NativeMethods.RECT workArea,
            int margin,
            int? pinnedBottomY = null)
        {
            int waW = Math.Max(1, workArea.Right - workArea.Left);
            int waH = Math.Max(1, workArea.Bottom - workArea.Top);
            int w = Math.Min(width, Math.Max(1, waW - margin * 2));
            int h = Math.Min(height, Math.Max(1, waH - margin * 2));

            int minX = workArea.Left + margin;
            int maxX = Math.Max(minX, workArea.Right - margin - w);
            int x = Math.Clamp(cursorX - w / 2, minX, maxX);

            int minY = workArea.Top + margin;
            int maxY = Math.Max(minY, workArea.Bottom - margin - h);

            int y;
            if (pinnedBottomY.HasValue)
            {
                y = Math.Clamp(pinnedBottomY.Value - h, minY, maxY);
            }
            else if (cursorY - margin - h >= minY)
            {
                // Anchor directly above the cursor (matches KerkenezVault / KerkenezMusic / KerkenezPeripheral)
                y = Math.Clamp(cursorY - margin - h, minY, maxY);
            }
            else if (cursorY + margin + h <= workArea.Bottom - margin)
            {
                // Anchor directly below the cursor when near top edge
                y = Math.Clamp(cursorY + margin, minY, maxY);
            }
            else
            {
                y = maxY;
            }

            return new NativeMethods.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }

        // ==================== Lifecycle ====================
        public void ToggleAtCursor()
        {
            if (_disposed) return;
            NativeMethods.GetCursorPos(out var pt);
            ToggleAt(pt.X, pt.Y);
        }

        public void ToggleAt(int anchorX, int anchorY)
        {
            if (_disposed) return;
            if (_isOpen)
            {
                Close();
                return;
            }
            if (ShouldSuppressReopen(_closedAtTick, Environment.TickCount64))
            {
                return;
            }
            ShowAt(anchorX, anchorY);
        }

        public void ShowAt(int anchorX, int anchorY)
        {
            if (_disposed) return;
            if (_isOpen)
            {
                Close();
            }

            EnsureClassRegistered();

            _anchorX = anchorX;
            _anchorY = anchorY;
            _hoveredKey = null;
            _scrollOffset = 0;
            _trackingMouseLeave = false;
            _closing = false;

            // Detect monitor work area & DPI scale from the click anchor point
            var pt = new NativeMethods.POINT { X = anchorX, Y = anchorY };
            IntPtr hMon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (hMon != IntPtr.Zero && NativeMethods.GetMonitorInfoW(hMon, ref mi))
            {
                _workArea = mi.rcWork;
            }
            else if (!NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETWORKAREA, 0, out _workArea, 0))
            {
                _workArea = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
            }

            _scale = DetectDpiScale(hMon);
            _cardW = Px(LogicalCardWidth);

            var pairedDevices = _daemon.PairingManager.PairedDevices.ToList();
            var rcloneModel = BuildRcloneCardModel(_daemon.RcloneDaemonManager.GetRuntimeSummary(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            int initialH = ComputeCardHeight(pairedDevices, rcloneModel, out _, out _);
            var bounds = CalculateFlyoutBounds(anchorX, anchorY, _cardW, initialH, _workArea, Px(8));
            _pinnedBottomY = bounds.Bottom;
            _visibleCardRect = bounds;

            // Sample desktop luminance behind the target rect BEFORE showing the flyout
            _enableTransparency = NativeMethods.IsTransparencyEnabled();
            _backdropLuminance = SampleBackdropLuminance(bounds);

            var settings = _daemon.ConfigService.Settings;
            bool isDark = ResolveIsDarkTheme(settings.TrayFlyoutTheme, NativeMethods.IsSystemLightTheme());
            var pal = new Palette(isDark, _backdropLuminance, _enableTransparency);

            // Create a fresh standard non-layered WS_POPUP (exact KerkenezVault / KerkenezPeripheral pattern)
            IntPtr hInstance = NativeMethods.GetModuleHandleW(null);
            _hwnd = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW,
                _className,
                "KerkenezConnect",
                NativeMethods.WS_POPUP,
                bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                _ownerHwnd,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            _acrylicActive = NativeMethods.ApplyFrostedFrame(
                _hwnd,
                !isDark,
                _enableTransparency,
                pal.AcrylicGradientAbgr,
                pal.DwmBorderColorRef);

            EnsureFonts();
            _isOpen = true;
            SubscribeEvents();
            RenderAndInvalidate(allowResize: false, initialBounds: bounds);

            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOOWNERZORDER);
            NativeMethods.SetForegroundWindow(_hwnd);
            NativeMethods.InvalidateRect(_hwnd, IntPtr.Zero, false);

            _openedAtTick = Environment.TickCount64;
            InstallMouseHook();
            NativeMethods.SetTimer(_hwnd, (UIntPtr)TIMER_TICK, 1000, IntPtr.Zero);
        }

        public void Close()
        {
            if (_closing) return;
            UninstallMouseHook();

            if (!_isOpen && _hwnd == IntPtr.Zero)
            {
                return;
            }

            _closing = true;
            _isOpen = false;
            _closedAtTick = Environment.TickCount64;
            _trackingMouseLeave = false;
            _hoveredKey = null;
            _hitBoxes.Clear();

            UnsubscribeEvents();

            IntPtr hwnd = _hwnd;
            _hwnd = IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
            {
                try { NativeMethods.KillTimer(hwnd, (UIntPtr)TIMER_TICK); } catch { }
                try { NativeMethods.DestroyWindow(hwnd); } catch { }
            }

            ReleaseRenderBuffers();
            _closing = false;
            _daemon.TryEmptyWorkingSetIfIdle();
        }

        private void EnsureClassRegistered()
        {
            if (_classRegistered) return;
            IntPtr hInstance = NativeMethods.GetModuleHandleW(null);
            var wc = new NativeMethods.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = hInstance,
                hCursor = _cursorArrow,
                lpszClassName = _className
            };
            NativeMethods.RegisterClassExW(ref wc);
            _classRegistered = true;
        }

        private void InstallMouseHook()
        {
            if (_mouseHook != IntPtr.Zero) return;
            try
            {
                IntPtr hMod = NativeMethods.GetModuleHandleW(null);
                _mouseHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseHookDelegate, hMod, 0);
            }
            catch { }
        }

        private void UninstallMouseHook()
        {
            if (_mouseHook == IntPtr.Zero) return;
            try { NativeMethods.UnhookWindowsHookEx(_mouseHook); } catch { }
            _mouseHook = IntPtr.Zero;
        }

        private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _isOpen && !_closing && (Environment.TickCount64 - _openedAtTick) >= 80 && lParam != IntPtr.Zero)
            {
                try
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    if (ShouldDismissOnOutsideMouseDown((int)wParam.ToInt64(), info.pt.X, info.pt.Y, _visibleCardRect))
                    {
                        _closedAtTick = Environment.TickCount64;
                        _postToDaemonThread(Close);
                    }
                }
                catch { }
            }
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private double DetectDpiScale(IntPtr hMonitor)
        {
            try
            {
                if (hMonitor != IntPtr.Zero)
                {
                    if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 &&
                        dpiX >= 72 && dpiX <= 384)
                    {
                        return dpiX / 96.0;
                    }
                }

                if (_hwnd != IntPtr.Zero)
                {
                    uint dpi = NativeMethods.GetDpiForWindow(_hwnd);
                    if (dpi >= 72 && dpi <= 384) return dpi / 96.0;
                }

                IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
                if (screenDc != IntPtr.Zero)
                {
                    try
                    {
                        int dpi = NativeMethods.GetDeviceCaps(screenDc, NativeMethods.LOGPIXELSX);
                        if (dpi >= 72 && dpi <= 384) return dpi / 96.0;
                    }
                    finally
                    {
                        NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
                    }
                }
            }
            catch { }
            return 1.0;
        }

        private int Px(double logical) => Math.Max(1, (int)Math.Round(logical * _scale));
        private double BorderStroke => Math.Max(1.0, Math.Round(_scale * 0.9));
        private double IconStroke => Math.Max(1.3, 1.45 * _scale);

        private void EnsureFonts()
        {
            if (_fontTitle != IntPtr.Zero && Math.Abs(_fontsScale - _scale) < 0.01) return;
            DisposeFonts();
            _fontsScale = _scale;
            int S2(double dip) => -Math.Max(14, (int)Math.Round(dip * _scale * TextSupersample));

            _fontTitle = NativeMethods.CreateFontW(S2(13.0), 0, 0, 0, NativeMethods.FW_SEMIBOLD, 0, 0, 0, 1, 0, 0, NativeMethods.ANTIALIASED_QUALITY, 0, _uiFontFace);
            _fontBold = NativeMethods.CreateFontW(S2(11.5), 0, 0, 0, NativeMethods.FW_BOLD, 0, 0, 0, 1, 0, 0, NativeMethods.ANTIALIASED_QUALITY, 0, _uiFontFace);
            _fontSemi = NativeMethods.CreateFontW(S2(11.5), 0, 0, 0, NativeMethods.FW_SEMIBOLD, 0, 0, 0, 1, 0, 0, NativeMethods.ANTIALIASED_QUALITY, 0, _uiFontFace);
            _fontSmall = NativeMethods.CreateFontW(S2(10.5), 0, 0, 0, NativeMethods.FW_NORMAL, 0, 0, 0, 1, 0, 0, NativeMethods.ANTIALIASED_QUALITY, 0, _uiFontFace);
            _fontSmallBold = NativeMethods.CreateFontW(S2(10.5), 0, 0, 0, NativeMethods.FW_SEMIBOLD, 0, 0, 0, 1, 0, 0, NativeMethods.ANTIALIASED_QUALITY, 0, _uiFontFace);
        }

        private void DisposeFonts()
        {
            DeleteFont(ref _fontTitle);
            DeleteFont(ref _fontBold);
            DeleteFont(ref _fontSemi);
            DeleteFont(ref _fontSmall);
            DeleteFont(ref _fontSmallBold);
            _fontsScale = 0;
        }

        private static void DeleteFont(ref IntPtr hFont)
        {
            if (hFont != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(hFont);
                hFont = IntPtr.Zero;
            }
        }

        private void ReleaseRenderBuffers()
        {
            _canvasPixels = null;
            _textPixels = null;
            _appIconPremulBgra = null;
            _appIconSize = 0;

            if (_canvasDc != IntPtr.Zero)
            {
                if (_canvasOldBmp != IntPtr.Zero) NativeMethods.SelectObject(_canvasDc, _canvasOldBmp);
                if (_canvasBmp != IntPtr.Zero) NativeMethods.DeleteObject(_canvasBmp);
                NativeMethods.DeleteDC(_canvasDc);
                _canvasDc = IntPtr.Zero;
                _canvasBmp = IntPtr.Zero;
                _canvasOldBmp = IntPtr.Zero;
                _canvasBits = IntPtr.Zero;
                _canvasW = 0;
                _canvasH = 0;
            }

            if (_textDc != IntPtr.Zero)
            {
                if (_textOldBmp != IntPtr.Zero) NativeMethods.SelectObject(_textDc, _textOldBmp);
                if (_textBmp != IntPtr.Zero) NativeMethods.DeleteObject(_textBmp);
                NativeMethods.DeleteDC(_textDc);
                _textDc = IntPtr.Zero;
                _textBmp = IntPtr.Zero;
                _textOldBmp = IntPtr.Zero;
                _textBits = IntPtr.Zero;
                _textW = 0;
                _textH = 0;
            }

            DisposeFonts();
        }

        // ==================== Backdrop Luminance Sampler (16x16 StretchBlt) ====================
        private static double SampleBackdropLuminance(NativeMethods.RECT rect)
        {
            const int sampleSize = 16;
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w <= 0 || h <= 0) return 0.25;

            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return 0.25;

            IntPtr memDc = IntPtr.Zero;
            IntPtr bmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            try
            {
                memDc = NativeMethods.CreateCompatibleDC(screenDc);
                var bi = CreateTopDownBmi(sampleSize, sampleSize);
                bmp = NativeMethods.CreateDIBSection(memDc, ref bi, NativeMethods.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
                if (bmp == IntPtr.Zero || bits == IntPtr.Zero) return 0.25;

                oldBmp = NativeMethods.SelectObject(memDc, bmp);
                NativeMethods.SetStretchBltMode(memDc, NativeMethods.HALFTONE);
                bool ok = NativeMethods.StretchBlt(memDc, 0, 0, sampleSize, sampleSize, screenDc, rect.Left, rect.Top, w, h, NativeMethods.SRCCOPY);
                if (!ok) return 0.25;

                NativeMethods.GdiFlush();
                int[] buf = new int[sampleSize * sampleSize];
                Marshal.Copy(bits, buf, 0, buf.Length);
                return ComputeRegionLuminance(buf, sampleSize, 0, 0, sampleSize, sampleSize);
            }
            catch
            {
                return 0.25;
            }
            finally
            {
                if (memDc != IntPtr.Zero)
                {
                    if (oldBmp != IntPtr.Zero) NativeMethods.SelectObject(memDc, oldBmp);
                    if (bmp != IntPtr.Zero) NativeMethods.DeleteObject(bmp);
                    NativeMethods.DeleteDC(memDc);
                }
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // ==================== Event Subscriptions ====================
        private void SubscribeEvents()
        {
            _daemon.NearbyShareManager.StateChanged += OnNearbyStateChanged;
            _daemon.DisplayDaemonManager.StateChanged += OnDisplayStateChanged;
            _daemon.RcloneDaemonManager.StateChanged += OnRcloneStateChanged;
            _daemon.PairingManager.DeviceUpdated += OnDeviceUpdated;
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Subscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
        }

        private void UnsubscribeEvents()
        {
            _daemon.NearbyShareManager.StateChanged -= OnNearbyStateChanged;
            _daemon.DisplayDaemonManager.StateChanged -= OnDisplayStateChanged;
            _daemon.RcloneDaemonManager.StateChanged -= OnRcloneStateChanged;
            _daemon.PairingManager.DeviceUpdated -= OnDeviceUpdated;
            EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Unsubscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
        }

        private void OnNearbyStateChanged(string _) => RequestRepaint();
        private void OnDisplayStateChanged() => RequestRepaint();
        private void OnRcloneStateChanged()
        {
            if (!_isOpen || _disposed || _closing) return;
            long now = Environment.TickCount64;
            if (now - _lastRcloneRepaintTick < 450) return;
            _lastRcloneRepaintTick = now;
            RequestRepaint();
        }
        private void OnDeviceUpdated(TrustedDevice _) => RequestRepaint();
        private void OnDeviceConnected(DeviceConnectedEvent _) => RequestRepaint();
        private void OnDeviceDisconnected(DeviceDisconnectedEvent _) => RequestRepaint();
        private void OnBatteryChanged(BatteryStatusChangedEvent _) => RequestRepaint();

        private void RequestRepaint()
        {
            if (!_isOpen || _disposed || _closing) return;
            _postToDaemonThread(() =>
            {
                if (_isOpen && !_disposed && !_closing)
                {
                    RenderAndInvalidate(allowResize: true);
                }
            });
        }

        // ==================== Layout & Rendering ====================
        private (DisplayFooterButtonState State, DisplayDeviceDto? ReadyDevice, DisplaySessionStateDto Session) GetDisplayFooterInfo()
        {
            var session = _daemon.DisplayDaemonManager.GetSessionState();
            var driver = _daemon.DisplayDaemonManager.GetDriverStatus();
            var ready = driver.IsInstalled
                ? Services.Display.DisplayDaemonManager.SelectPreferredReadyDevice(_daemon.DisplayDaemonManager.GetDevices())
                : null;
            var state = ResolveDisplayFooterState(driver.IsInstalled, session.State, ready != null);
            return (state, ready, session);
        }

        private void TriggerFlyoutDisplayScanAsync()
        {
            if (_displayScanning) return;
            _displayScanning = true;
            RequestRepaint();
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await _daemon.DisplayDaemonManager.TriggerDetectionScanAsync().ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    _displayScanning = false;
                    RequestRepaint();
                }
            });
        }

        internal static bool ShouldShowRcloneCard(RcloneRuntimeSummaryDto? summary)
        {
            if (summary == null || !summary.Engine.IsInstalled) return false;
            bool hasKcServe = summary.Shares.Any(s => s.IsActive);
            bool hasWebServe = summary.WebServes.Any(w => w.IsActive);
            bool hasRunningTransfer = summary.Transfers.Any(t => string.Equals(t.Status, "Running", StringComparison.OrdinalIgnoreCase));
            return hasKcServe || hasWebServe || hasRunningTransfer;
        }

        internal static RcloneFlyoutCardModel? BuildRcloneCardModel(RcloneRuntimeSummaryDto? summary, long nowUnixMs)
        {
            if (!ShouldShowRcloneCard(summary) || summary == null) return null;

            var activeKc = summary.Shares.Where(s => s.IsActive).ToList();
            var activeWeb = summary.WebServes.Where(w => w.IsActive).ToList();
            var runningTransfers = summary.Transfers
                .Where(t => string.Equals(t.Status, "Running", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var activePeers = summary.ActivePeerSessions;

            bool hasServes = activeKc.Count > 0 || activeWeb.Count > 0;
            bool hasPull = runningTransfers.Any(t => string.Equals(t.Direction, "Pull", StringComparison.OrdinalIgnoreCase));
            bool hasPush = runningTransfers.Any(t => string.Equals(t.Direction, "Push", StringComparison.OrdinalIgnoreCase));

            string title = (hasServes, hasPull, hasPush) switch
            {
                (true, true, _) => "LAN Share • Serving + Pulling",
                (true, _, true) => "LAN Share • Serving + Pushing",
                (true, false, false) => "LAN Share • Serving",
                (false, true, _) => "LAN Share • Pulling",
                _ => "LAN Share • Pushing"
            };

            string subtitle;
            if (activePeers.Count > 0)
            {
                var first = activePeers[0];
                subtitle = $"{first.ShareName} • {activePeers.Count} peer{(activePeers.Count > 1 ? "s" : "")} pulling";
            }
            else if (activeWeb.Count > 0)
            {
                long remainMs = Math.Max(0, activeWeb[0].ExpiresAtUnixMs - nowUnixMs);
                int mins = (int)Math.Ceiling(remainMs / 60000.0);
                subtitle = $"Web Share • {mins}m left";
            }
            else if (runningTransfers.Count > 0)
            {
                var t = runningTransfers[0];
                subtitle = $"{(t.Direction == "Pull" ? "From" : "To")} {t.PeerName} • {t.Percent:0}%";
            }
            else
            {
                subtitle = activeKc.Count == 1 ? $"{activeKc[0].Name} • Waiting for peer" : $"{activeKc.Count} shares active";
            }

            long totalBps = activePeers.Sum(p => p.CurrentBytesPerSec)
                + activeWeb.Sum(w => w.CurrentBytesPerSec)
                + runningTransfers.Sum(t => t.BytesPerSec);
            string rightMetric = totalBps > 0
                ? FormatThroughput(totalBps)
                : (runningTransfers.Count > 0 ? $"{runningTransfers[0].Percent:0}%" : "Live");

            var details = new List<string>(3);
            foreach (var p in activePeers)
            {
                if (details.Count >= 3) break;
                string pct = p.ReportedPercent.HasValue ? $"{p.ReportedPercent.Value:0}% • " : "";
                details.Add($"{p.PeerName} → {p.ShareName} • {pct}{FormatThroughput(p.CurrentBytesPerSec)}");
            }
            foreach (var t in runningTransfers)
            {
                if (details.Count >= 3) break;
                string name = string.IsNullOrWhiteSpace(t.CurrentFile) ? $"{t.Direction} {t.Mode}" : t.CurrentFile;
                details.Add($"{name} • {t.Percent:0}% • {FormatThroughput(t.BytesPerSec)}");
            }
            foreach (var w in activeWeb)
            {
                if (details.Count >= 3) break;
                long remainMs = Math.Max(0, w.ExpiresAtUnixMs - nowUnixMs);
                int mins = (int)Math.Ceiling(remainMs / 60000.0);
                string speedPart = w.CurrentBytesPerSec > 0 ? $" • {FormatThroughput(w.CurrentBytesPerSec)}" : "";
                details.Add($"Web: {w.ShareName} • {mins}m left • {w.ActiveClientCount} client{(w.ActiveClientCount == 1 ? "" : "s")}{speedPart}");
            }
            if (details.Count == 0 && activeKc.Count > 0)
            {
                details.Add($"Serving {activeKc[0].Name} ({activeKc[0].AccessMode})");
            }

            return new RcloneFlyoutCardModel
            {
                Title = title,
                Subtitle = subtitle,
                RightMetric = rightMetric,
                DetailLines = details,
                HasActiveServes = hasServes,
                FirstActiveTransferJobId = runningTransfers.FirstOrDefault()?.JobId,
                FirstActivePeerSessionId = activePeers.FirstOrDefault()?.SessionId,
                FirstWebServeUrl = activeWeb.FirstOrDefault()?.Url
            };
        }

        internal static int ComputeRcloneDrawerHeight(int detailLineCount)
        {
            int capped = Math.Clamp(detailLineCount, 1, 3);
            return 10 + capped * 16 + 38;
        }

        internal static List<(string Label, HitAction Action, string Id)> BuildRcloneActionPills(RcloneFlyoutCardModel model)
        {
            var pills = new List<(string, HitAction, string)>(4);
            if (model.HasActiveServes && model.FirstActiveTransferJobId != null)
            {
                pills.Add(("Stop All", HitAction.RcloneStopAll, ""));
            }
            else if (model.HasActiveServes)
            {
                pills.Add(("Stop Serve", HitAction.RcloneStopAll, ""));
            }
            else if (model.FirstActiveTransferJobId != null)
            {
                pills.Add(("Cancel", HitAction.RcloneStopAll, model.FirstActiveTransferJobId));
            }

            if (!string.IsNullOrEmpty(model.FirstActivePeerSessionId))
            {
                pills.Add(("Kick Peer", HitAction.RcloneKickPeer, model.FirstActivePeerSessionId));
            }
            if (!string.IsNullOrEmpty(model.FirstWebServeUrl))
            {
                pills.Add(("Copy URL", HitAction.RcloneCopyWebUrl, model.FirstWebServeUrl));
            }
            pills.Add(("Open Rclone", HitAction.OpenRclone, ""));
            return pills;
        }

        private static string FormatThroughput(long bytesPerSec)
        {
            if (bytesPerSec >= 1024L * 1024L) return $"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s";
            if (bytesPerSec >= 1024L) return $"{bytesPerSec / 1024.0:0} KB/s";
            if (bytesPerSec > 0) return $"{bytesPerSec} B/s";
            return "Idle";
        }

        private int ComputeCardHeight(List<TrustedDevice> pairedDevices, RcloneFlyoutCardModel? rcloneModel, out int devContentH, out int devViewportH)
        {
            int headerH = Px(LogicalHeaderHeight);
            int devRowH = Px(LogicalDeviceRowHeight);
            int devDrawerH = Px(LogicalDeviceDrawerHeight);
            int devGap = Px(LogicalDeviceGap);
            int minDevViewportH = Px(LogicalDeviceListMinHeight);
            int maxDevViewportH = Px(LogicalDeviceListMaxHeight);
            int nearbySectionH = Px(LogicalNearbySectionHeight);
            int footerH = Px(LogicalFooterHeight);

            devContentH = 0;
            if (rcloneModel != null)
            {
                devContentH += devRowH + (_rcloneCardExpanded ? Px(ComputeRcloneDrawerHeight(rcloneModel.DetailLines.Count)) : 0);
                devContentH += devGap;
            }

            if (pairedDevices.Count == 0)
            {
                devContentH += Px(52);
            }
            else
            {
                for (int i = 0; i < pairedDevices.Count; i++)
                {
                    bool exp = string.Equals(pairedDevices[i].DeviceId, _expandedDeviceId, StringComparison.OrdinalIgnoreCase);
                    devContentH += devRowH + (exp ? devDrawerH : 0);
                    if (i + 1 < pairedDevices.Count) devContentH += devGap;
                }
            }

            devViewportH = ComputeDeviceViewportHeight(devContentH, minDevViewportH, maxDevViewportH);
            int padTop = Px(10);
            int padMid = Px(10);
            return headerH + Px(1) + padTop + devViewportH + padMid + nearbySectionH + Px(8) + Px(1) + footerH;
        }

        private void RenderAndInvalidate(bool allowResize = true, NativeMethods.RECT? initialBounds = null)
        {
            if (!_isOpen || _hwnd == IntPtr.Zero || _closing) return;

            var settings = _daemon.ConfigService.Settings;
            bool isDark = ResolveIsDarkTheme(settings.TrayFlyoutTheme, NativeMethods.IsSystemLightTheme());

            var pairedDevices = _daemon.PairingManager.PairedDevices.ToList();
            var activeSessions = _daemon.ConnectionManager.ActiveSessions.ToList();
            if (_expandedDeviceId != null && !pairedDevices.Any(d => string.Equals(d.DeviceId, _expandedDeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                _expandedDeviceId = null;
            }

            if (_pingedDeviceId != null && Environment.TickCount64 >= _pingedUntilTick)
            {
                _pingedDeviceId = null;
            }

            int padX = Px(LogicalPadX);
            int headerH = Px(LogicalHeaderHeight);
            int devRowH = Px(LogicalDeviceRowHeight);
            int devDrawerH = Px(LogicalDeviceDrawerHeight);
            int devGap = Px(LogicalDeviceGap);
            int nearbySectionH = Px(LogicalNearbySectionHeight);
            int footerH = Px(LogicalFooterHeight);
            int padTop = Px(10);
            int padMid = Px(10);

            var rcloneModel = BuildRcloneCardModel(_daemon.RcloneDaemonManager.GetRuntimeSummary(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (rcloneModel == null) _rcloneCardExpanded = false;

            int desiredH = ComputeCardHeight(pairedDevices, rcloneModel, out int devContentH, out int devViewportH);
            NativeMethods.RECT bounds;
            if (initialBounds.HasValue)
            {
                bounds = initialBounds.Value;
            }
            else
            {
                bounds = CalculateFlyoutBounds(_anchorX, _anchorY, _cardW, desiredH, _workArea, Px(8), _pinnedBottomY);
            }

            int cardW = bounds.Right - bounds.Left;
            int cardH = bounds.Bottom - bounds.Top;
            bool sizeChanged = (cardW != _canvasW || cardH != _canvasH);
            _visibleCardRect = bounds;

            _maxScroll = Math.Max(0, devContentH - devViewportH);
            _scrollOffset = Math.Clamp(_scrollOffset, 0, _maxScroll);

            var pal = new Palette(isDark, _backdropLuminance, _enableTransparency);
            EnsureCanvasBuffer(cardW, cardH);
            var pixels = _canvasPixels!;

            // Transparent zero buffer lets real live DWM Acrylic shine through; opaque BgBase if transparency is off
            int clearColor = _acrylicActive ? 0x00000000 : pal.BgBase;
            Array.Fill(pixels, clearColor);

            _hitBoxes.Clear();
            int curY = 0;
            int innerW = cardW - padX * 2;

            // ==================== Header ====================
            {
                int connectedCount = activeSessions.Count(s => s.IsPaired);
                string subtitle = connectedCount > 0
                    ? $"{connectedCount} connected"
                    : (pairedDevices.Count > 0 ? $"{pairedDevices.Count} paired • Offline" : "Listening");

                int openBtnW = Px(48);
                int pillH = Px(25);
                int btnY = curY + (headerH - pillH) / 2;
                int openX = cardW - padX - openBtnW;

                int titleAreaW = openX - padX - Px(6);
                _hitBoxes.Add(new HitBox(padX, curY + Px(4), titleAreaW, headerH - Px(8), HitAction.OpenApp, key: "hdr_open"));

                int iconSize = Px(24);
                int iconY = curY + (headerH - iconSize) / 2;
                EnsureAppIcon(iconSize);
                DrawAppIcon(pixels, cardW, cardH, padX, iconY, iconSize);

                int textX = padX + iconSize + Px(8);
                int textW = Math.Max(40, titleAreaW - iconSize - Px(8));
                DrawText(pixels, cardW, cardH, "Kerkenez Connect", _fontTitle, pal.TextPrimary,
                    textX, curY + Px(6), textW, Px(19), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS);
                DrawText(pixels, cardW, cardH, subtitle, _fontSmall, connectedCount > 0 ? pal.Success : pal.TextMuted,
                    textX, curY + Px(24), textW, Px(16), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS);

                DrawPillButton(pixels, cardW, cardH, openX, btnY, openBtnW, pillH, "Open", "btn_open", HitAction.OpenApp, pal, isActive: true, font: _fontSmallBold);

                curY += headerH;
                FillRect(pixels, cardW, cardH, padX, curY, innerW, Px(1), pal.Divider);
                curY += Px(1) + padTop;
            }

            // ==================== Scrollable Paired Devices List ====================
            _deviceViewportHeight = devViewportH;
            {
                bool showScroll = _maxScroll > 0;
                int scrollBarW = showScroll ? Px(6) : 0;
                int itemW = innerW - (showScroll ? scrollBarW + Px(4) : 0);
                int clipX = padX;
                int clipY = curY;
                int clipW = innerW;
                int clipH = devViewportH;
                int rcloneOffsetY = 0;

                if (rcloneModel != null)
                {
                    int rRowTop = curY - _scrollOffset;
                    int rDrawerH = _rcloneCardExpanded ? Px(ComputeRcloneDrawerHeight(rcloneModel.DetailLines.Count)) : 0;
                    int rFullH = devRowH + rDrawerH;
                    string rKey = "rclone:active";
                    bool rHovered = string.Equals(_hoveredKey, rKey, StringComparison.Ordinal);
                    int rBg = _rcloneCardExpanded ? pal.CardExpandedBg : (rHovered ? pal.CardHoverBg : pal.CardBg);

                    if (rRowTop + rFullH >= clipY && rRowTop <= clipY + clipH)
                    {
                        FillRoundedRect(pixels, cardW, cardH, clipX, rRowTop, itemW, rFullH, Px(8), rBg, clipX, clipY, clipW, clipH);
                        StrokeRoundedRect(pixels, cardW, cardH, clipX, rRowTop, itemW, rFullH, Px(8), BorderStroke, pal.AccentBorder, clipX, clipY, clipW, clipH);
                        AddClippedHitBox(clipX, rRowTop, itemW, devRowH, clipX, clipY, clipW, clipH, HitAction.ToggleRcloneCard, "", rKey);

                        DrawFilledCircle(pixels, cardW, cardH, clipX + Px(12), rRowTop + devRowH / 2, Px(3.5), pal.Success, clipX, clipY, clipW, clipH);
                        int rChevX = clipX + itemW - Px(14);
                        DrawChevron(pixels, cardW, cardH, rChevX, rRowTop + devRowH / 2, _rcloneCardExpanded, pal.TextMuted, clipX, clipY, clipW, clipH);

                        int rTextLeft = clipX + Px(24);
                        int rRightEdge = rChevX - Px(10);
                        int rMetricW = Px(62);
                        int rNameW = Math.Max(40, rRightEdge - rTextLeft - rMetricW);

                        DrawText(pixels, cardW, cardH, rcloneModel.Title, _fontSemi, pal.TextPrimary,
                            rTextLeft, rRowTop + Px(8), rNameW, Px(18), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS,
                            clipX, clipY, clipW, clipH);
                        DrawText(pixels, cardW, cardH, rcloneModel.Subtitle, _fontSmall, pal.Success,
                            rTextLeft, rRowTop + Px(25), rNameW, Px(15), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS,
                            clipX, clipY, clipW, clipH);
                        DrawText(pixels, cardW, cardH, rcloneModel.RightMetric, _fontSmallBold, pal.AccentText,
                            rRightEdge - rMetricW, rRowTop + (devRowH - Px(16)) / 2, rMetricW, Px(16), NativeMethods.DT_RIGHT,
                            clipX, clipY, clipW, clipH);

                        if (_rcloneCardExpanded)
                        {
                            int dY = rRowTop + devRowH;
                            FillRect(pixels, cardW, cardH, clipX + Px(10), dY, itemW - Px(20), Px(1), pal.Divider, clipX, clipY, clipW, clipH);
                            int lineY = dY + Px(6);
                            foreach (var line in rcloneModel.DetailLines)
                            {
                                DrawText(pixels, cardW, cardH, line, _fontSmall, pal.TextSecondary,
                                    clipX + Px(10), lineY, itemW - Px(20), Px(15), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS,
                                    clipX, clipY, clipW, clipH);
                                lineY += Px(16);
                            }

                            var pills = BuildRcloneActionPills(rcloneModel);
                            int pPad = Px(8);
                            int pGap = Px(4);
                            int pw = Math.Max(40, (itemW - pPad * 2 - pGap * (pills.Count - 1)) / Math.Max(1, pills.Count));
                            int ph = Px(24);
                            int py = dY + rDrawerH - ph - Px(7);
                            for (int pi = 0; pi < pills.Count; pi++)
                            {
                                var pill = pills[pi];
                                DrawDeviceDrawerButton(pixels, cardW, cardH, clipX + pPad + pi * (pw + pGap), py, pw, ph,
                                    pill.Label, $"rcl:{pill.Action}", pill.Action, pill.Id, clipX, clipY, clipW, clipH, pal,
                                    isActive: pill.Action == HitAction.OpenRclone, enabled: true);
                            }
                        }
                    }

                    rcloneOffsetY = rFullH + devGap;
                }

                if (pairedDevices.Count == 0)
                {
                    int emptyY = curY + rcloneOffsetY - (rcloneModel != null ? _scrollOffset : 0);
                    FillRoundedRect(pixels, cardW, cardH, clipX, emptyY, itemW, Px(52), Px(8), pal.CardBg, clipX, clipY, clipW, clipH);
                    StrokeRoundedRect(pixels, cardW, cardH, clipX, emptyY, itemW, Px(52), Px(8), BorderStroke, pal.CardBorder, clipX, clipY, clipW, clipH);
                    DrawText(pixels, cardW, cardH, "No paired devices yet", _fontSemi, pal.TextSecondary,
                        clipX + Px(12), emptyY + Px(9), itemW - Px(24), Px(18), NativeMethods.DT_LEFT, clipX, clipY, clipW, clipH);
                    DrawText(pixels, cardW, cardH, "Click Open to discover and pair your phone", _fontSmall, pal.TextMuted,
                        clipX + Px(12), emptyY + Px(27), itemW - Px(24), Px(16), NativeMethods.DT_LEFT, clipX, clipY, clipW, clipH);
                }
                else
                {
                    int rowTop = curY - _scrollOffset + rcloneOffsetY;
                    for (int i = 0; i < pairedDevices.Count; i++)
                    {
                        var dev = pairedDevices[i];
                        var session = activeSessions.FirstOrDefault(s => string.Equals(s.DeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase));
                        bool isConnected = session != null;
                        bool isExpanded = string.Equals(dev.DeviceId, _expandedDeviceId, StringComparison.OrdinalIgnoreCase);
                        int fullH = devRowH + (isExpanded ? devDrawerH : 0);

                        if (rowTop + fullH >= clipY && rowTop <= clipY + clipH)
                        {
                            string hdrKey = $"dev:{dev.DeviceId}";
                            bool isHovered = string.Equals(_hoveredKey, hdrKey, StringComparison.Ordinal);
                            int bgColor = isExpanded ? pal.CardExpandedBg : (isHovered ? pal.CardHoverBg : pal.CardBg);

                            FillRoundedRect(pixels, cardW, cardH, clipX, rowTop, itemW, fullH, Px(8), bgColor, clipX, clipY, clipW, clipH);
                            StrokeRoundedRect(pixels, cardW, cardH, clipX, rowTop, itemW, fullH, Px(8), BorderStroke, pal.CardBorder, clipX, clipY, clipW, clipH);

                            AddClippedHitBox(clipX, rowTop, itemW, devRowH, clipX, clipY, clipW, clipH, HitAction.ToggleDevice, dev.DeviceId, hdrKey);

                            int dotX = clipX + Px(12);
                            int dotY = rowTop + devRowH / 2;
                            DrawFilledCircle(pixels, cardW, cardH, dotX, dotY, Px(3.5), isConnected ? pal.Success : pal.TextMuted, clipX, clipY, clipW, clipH);

                            DrawDeviceGlyph(pixels, cardW, cardH, clipX + Px(28), rowTop + devRowH / 2, dev.DeviceType, pal.TextSecondary, clipX, clipY, clipW, clipH);

                            int chevX = clipX + itemW - Px(14);
                            DrawChevron(pixels, cardW, cardH, chevX, rowTop + devRowH / 2, isExpanded, pal.TextMuted, clipX, clipY, clipW, clipH);

                            string statusText;
                            if (isConnected)
                            {
                                if (dev.LastBatteryPercent >= 0)
                                    statusText = dev.IsCharging ? $"{dev.LastBatteryPercent}% ⚡" : $"{dev.LastBatteryPercent}%";
                                else
                                    statusText = "Connected";
                            }
                            else
                            {
                                statusText = "Offline";
                            }

                            int textLeft = clipX + Px(40);
                            int rightEdge = chevX - Px(10);
                            int statusW = Px(62);
                            int nameW = Math.Max(40, rightEdge - textLeft - statusW);

                            DrawText(pixels, cardW, cardH, dev.DeviceName, _fontSemi, pal.TextPrimary,
                                textLeft, rowTop + Px(8), nameW, Px(18), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS,
                                clipX, clipY, clipW, clipH);

                            string subLine = isConnected ? "Connected" : "Tap for options";
                            DrawText(pixels, cardW, cardH, subLine, _fontSmall, isConnected ? pal.Success : pal.TextMuted,
                                textLeft, rowTop + Px(25), nameW, Px(15), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS,
                                clipX, clipY, clipW, clipH);

                            DrawText(pixels, cardW, cardH, statusText, _fontSmallBold, isConnected ? pal.TextSecondary : pal.TextMuted,
                                rightEdge - statusW, rowTop + (devRowH - Px(16)) / 2, statusW, Px(16), NativeMethods.DT_RIGHT,
                                clipX, clipY, clipW, clipH);

                            if (isExpanded)
                            {
                                int drawerY = rowTop + devRowH;
                                FillRect(pixels, cardW, cardH, clipX + Px(10), drawerY, itemW - Px(20), Px(1), pal.Divider, clipX, clipY, clipW, clipH);

                                int btnPad = Px(8);
                                int btnGap = Px(5);
                                int cols = 3;
                                int bw = (itemW - btnPad * 2 - btnGap * (cols - 1)) / cols;
                                int bh = Px(26);
                                int r1Y = drawerY + Px(8);
                                int r2Y = r1Y + bh + Px(6);

                                bool justPinged = string.Equals(_pingedDeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase);
                                string pingLabel = justPinged ? "Pinged!" : "Send Ping";
                                DrawDeviceDrawerButton(pixels, cardW, cardH, clipX + btnPad, r1Y, bw, bh, pingLabel, $"dp:{dev.DeviceId}", HitAction.DevicePing, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: justPinged, enabled: isConnected);
                                DrawDeviceDrawerButton(pixels, cardW, cardH, clipX + btnPad + (bw + btnGap), r1Y, bw, bh, "Messages", $"ds:{dev.DeviceId}", HitAction.DeviceSms, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: false, enabled: true);
                                DrawDeviceDrawerButton(pixels, cardW, cardH, clipX + btnPad + (bw + btnGap) * 2, r1Y, bw, bh, "Alerts", $"dn:{dev.DeviceId}", HitAction.DeviceNotifsView, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: false, enabled: true);

                                string notifLbl = dev.EnableNotifications ? "Notifs: On" : "Notifs: Off";
                                string quietLbl = dev.QuietNotifications ? "Quiet: On" : "Quiet: Off";
                                DrawDeviceDrawerButton(pixels, cardW, cardH, clipX + btnPad, r2Y, bw, bh, notifLbl, $"dtn:{dev.DeviceId}", HitAction.DeviceToggleNotifs, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: dev.EnableNotifications, enabled: true);
                                DrawDeviceDrawerButton(pixels, cardW, cardH, clipX + btnPad + (bw + btnGap), r2Y, bw, bh, quietLbl, $"dtq:{dev.DeviceId}", HitAction.DeviceToggleQuiet, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: dev.QuietNotifications, enabled: true);
                                DrawDeviceDrawerButton(pixels, cardW, cardH, clipX + btnPad + (bw + btnGap) * 2, r2Y, bw, bh, "Settings", $"dset:{dev.DeviceId}", HitAction.DeviceSettings, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: false, enabled: true);
                            }
                        }

                        rowTop += fullH + devGap;
                    }

                    if (showScroll && devContentH > 0)
                    {
                        int trackX = clipX + innerW - scrollBarW + Px(1);
                        int trackW = Math.Max(3, Px(3));
                        FillRoundedRect(pixels, cardW, cardH, trackX, clipY, trackW, clipH, trackW / 2.0, pal.ScrollTrack);
                        int thumbH = Math.Max(Px(22), (int)Math.Round(clipH * (clipH / (double)devContentH)));
                        int thumbY = clipY + (int)Math.Round((clipH - thumbH) * (_scrollOffset / (double)_maxScroll));
                        FillRoundedRect(pixels, cardW, cardH, trackX, thumbY, trackW, thumbH, trackW / 2.0, pal.ScrollThumb);
                    }
                }

                curY += devViewportH + padMid;
            }

            // ==================== Nearby Share 3-Mode Tiles ====================
            {
                var providers = _daemon.NearbyShareManager.GetProviderStatuses();
                var qs = providers.FirstOrDefault(p => string.Equals(p.ProtocolId, "quickshare", StringComparison.OrdinalIgnoreCase));
                var ls = providers.FirstOrDefault(p => string.Equals(p.ProtocolId, "localsend", StringComparison.OrdinalIgnoreCase));

                int tileGap = Px(8);
                int tileW = (innerW - tileGap) / 2;
                int tileH = Px(58);
                int tileY = curY + Px(4);

                DrawProviderTile(pixels, cardW, cardH, padX, tileY, tileW, tileH, "quickshare", "Quick Share", qs, pal);
                DrawProviderTile(pixels, cardW, cardH, padX + tileW + tileGap, tileY, tileW, tileH, "localsend", "LocalSend", ls, pal);

                curY += nearbySectionH;
            }

            // ==================== Footer ====================
            {
                curY += Px(8);
                FillRect(pixels, cardW, cardH, padX, curY, innerW, Px(1), pal.Divider);
                curY += Px(1);

                int pillH = Px(28);
                int btnY = curY + (footerH - pillH) / 2;
                int gap = Px(5);

                int settingsW = Px(58);
                DrawPillButton(pixels, cardW, cardH, padX, btnY, settingsW, pillH, "Settings", "btn_settings", HitAction.OpenSettings, pal, isActive: false, font: _fontSmallBold);

                int closeW = Px(28);
                int closeX = cardW - padX - closeW;
                bool closeHover = string.Equals(_hoveredKey, "btn_exit", StringComparison.Ordinal);
                FillRoundedRect(pixels, cardW, cardH, closeX, btnY, closeW, pillH, Px(7), closeHover ? pal.DangerHoverBg : pal.PillBg);
                StrokeRoundedRect(pixels, cardW, cardH, closeX, btnY, closeW, pillH, Px(7), BorderStroke, closeHover ? pal.DangerHoverBg : pal.PillBorder);
                DrawCloseIcon(pixels, cardW, cardH, closeX + closeW / 2, btnY + pillH / 2, Px(4), closeHover ? PackArgb(255, 255, 255, 255) : pal.DangerText);
                _hitBoxes.Add(new HitBox(closeX, btnY, closeW, pillH, HitAction.ExitDaemon, key: "btn_exit"));

                bool notifsOn = settings.EnableNotificationMirroring && settings.SendDesktopNotifications && settings.EnableTrayNotifications;
                int notifW = Px(94);
                int notifX = closeX - gap - notifW;
                bool notifHover = string.Equals(_hoveredKey, "btn_notifs", StringComparison.Ordinal);
                int notifBg = notifsOn
                    ? (notifHover ? pal.Accent : pal.AccentSoft)
                    : (notifHover ? pal.PillHoverBg : pal.PillBg);
                int notifBorder = notifsOn ? pal.AccentBorder : pal.PillBorder;
                int notifFg = notifsOn
                    ? (notifHover ? PackArgb(255, 255, 255, 255) : pal.AccentText)
                    : pal.TextSecondary;

                FillRoundedRect(pixels, cardW, cardH, notifX, btnY, notifW, pillH, Px(7), notifBg);
                StrokeRoundedRect(pixels, cardW, cardH, notifX, btnY, notifW, pillH, Px(7), BorderStroke, notifBorder);
                DrawBellIcon(pixels, cardW, cardH, notifX + Px(14), btnY + pillH / 2, !notifsOn, notifFg);
                DrawText(pixels, cardW, cardH, notifsOn ? "Notifs: On" : "Notifs: Off", _fontSmallBold, notifFg,
                    notifX + Px(24), btnY + (pillH - Px(16)) / 2, notifW - Px(28), Px(16), NativeMethods.DT_CENTER);
                _hitBoxes.Add(new HitBox(notifX, btnY, notifW, pillH, HitAction.ToggleGlobalNotifs, key: "btn_notifs"));

                // Second Display status/action pill (grayed out by default; blue when ready/active)
                var (dispState, dispReady, _) = GetDisplayFooterInfo();
                int dispX = padX + settingsW + gap;
                int dispW = Math.Max(Px(58), notifX - gap - dispX);
                bool dispHover = string.Equals(_hoveredKey, "btn_display", StringComparison.Ordinal);
                bool dispBlue = dispState is DisplayFooterButtonState.Ready or DisplayFooterButtonState.Active;
                int dispBg = dispBlue
                    ? (dispHover ? pal.Accent : (dispState == DisplayFooterButtonState.Active ? pal.Accent : pal.AccentSoft))
                    : (dispHover ? pal.PillHoverBg : pal.PillBg);
                int dispBorder = dispBlue ? pal.AccentBorder : pal.PillBorder;
                int dispFg = dispBlue
                    ? ((dispHover || dispState == DisplayFooterButtonState.Active) ? PackArgb(255, 255, 255, 255) : pal.AccentText)
                    : pal.TextMuted;

                string dispLabel = _displayScanning && dispState == DisplayFooterButtonState.GrayedOut
                    ? "Scanning"
                    : "Display";

                FillRoundedRect(pixels, cardW, cardH, dispX, btnY, dispW, pillH, Px(7), dispBg);
                StrokeRoundedRect(pixels, cardW, cardH, dispX, btnY, dispW, pillH, Px(7), BorderStroke, dispBorder);
                DrawMonitorIcon(pixels, cardW, cardH, dispX + Px(14), btnY + pillH / 2, dispFg);
                DrawText(pixels, cardW, cardH, dispLabel, _fontSmallBold, dispFg,
                    dispX + Px(22), btnY + (pillH - Px(16)) / 2, dispW - Px(26), Px(16), NativeMethods.DT_CENTER | NativeMethods.DT_END_ELLIPSIS);
                _hitBoxes.Add(new HitBox(dispX, btnY, dispW, pillH, HitAction.DisplayFooterAction,
                    id: dispReady?.DeviceId ?? "", key: "btn_display"));
            }

            Marshal.Copy(pixels, 0, _canvasBits, pixels.Length);
            NativeMethods.GdiFlush();

            if (allowResize && sizeChanged)
            {
                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeMethods.HWND_TOPMOST,
                    bounds.Left, bounds.Top, cardW, cardH,
                    NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_NOACTIVATE);
            }

            NativeMethods.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private void DrawProviderTile(
            int[] pixels, int bufW, int bufH,
            int x, int y, int w, int h,
            string protocolId, string displayName,
            NearbyProviderStatusDto? status, Palette pal)
        {
            bool isRunning = status?.IsRunning ?? false;
            var mode = status?.VisibilityMode ?? NearbyVisibilityMode.Off;
            bool is10Min = isRunning && mode == NearbyVisibilityMode.Everyone10Min;
            bool isAlways = isRunning && mode == NearbyVisibilityMode.AlwaysEveryone;

            string tileKey = $"prov:{protocolId}";
            string openKey = $"prov_open:{protocolId}";
            bool hoverTile = string.Equals(_hoveredKey, tileKey, StringComparison.Ordinal);
            bool hoverOpen = string.Equals(_hoveredKey, openKey, StringComparison.Ordinal);

            int bg = isAlways
                ? (hoverTile ? pal.Accent : pal.AccentSoft)
                : is10Min
                    ? (hoverTile ? PackArgb(95, 34, 197, 94) : pal.SuccessSoft)
                    : (hoverTile ? pal.CardHoverBg : pal.CardBg);

            int border = isAlways ? pal.AccentBorder : is10Min ? PackArgb(115, 34, 197, 94) : pal.CardBorder;
            int titleFg = isAlways && hoverTile ? PackArgb(255, 255, 255, 255) : pal.TextPrimary;
            int subFg = isAlways
                ? (hoverTile ? PackArgb(255, 239, 246, 255) : pal.AccentText)
                : is10Min
                    ? (pal.IsDark ? PackArgb(255, 134, 239, 172) : PackArgb(255, 21, 128, 61))
                    : pal.TextMuted;

            FillRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(9), bg);
            StrokeRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(9), BorderStroke, border);

            string modeLabel;
            int activeDots;
            if (!isRunning || mode == NearbyVisibilityMode.Off)
            {
                modeLabel = "Off";
                activeDots = 1;
            }
            else if (is10Min)
            {
                string rem = FormatRemainingCountdown(status?.ExpiresAtUnixMs);
                modeLabel = string.IsNullOrEmpty(rem) ? "Open (10m)" : $"Open ({rem})";
                activeDots = 2;
            }
            else
            {
                modeLabel = "Always On";
                activeDots = 3;
            }

            DrawText(pixels, bufW, bufH, displayName, _fontBold, titleFg,
                x + Px(10), y + Px(8), w - Px(34), Px(18), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS);
            DrawText(pixels, bufW, bufH, modeLabel, _fontSmall, subFg,
                x + Px(10), y + Px(26), w - Px(20), Px(15), NativeMethods.DT_LEFT | NativeMethods.DT_END_ELLIPSIS);

            int dotY = y + h - Px(9);
            double dotR = Math.Max(2.0, 2.2 * _scale);
            int dotStep = Px(8);
            int dotStartX = x + Px(12);
            int dotOnColor = isAlways ? (hoverTile ? PackArgb(255, 255, 255, 255) : pal.Accent) : is10Min ? pal.Success : pal.TextMuted;
            int dotOffColor = isAlways && hoverTile ? PackArgb(100, 255, 255, 255) : pal.CardBorder;
            for (int d = 0; d < 3; d++)
            {
                DrawFilledCircle(pixels, bufW, bufH, dotStartX + d * dotStep, dotY, dotR, d < activeDots ? dotOnColor : dotOffColor);
            }

            int arrowSize = Px(20);
            int arrowX = x + w - arrowSize - Px(4);
            int arrowY = y + Px(4);
            if (hoverOpen)
            {
                FillRoundedRect(pixels, bufW, bufH, arrowX, arrowY, arrowSize, arrowSize, Px(5), pal.PillHoverBg);
            }
            DrawOpenArrowIcon(pixels, bufW, bufH, arrowX + arrowSize / 2, arrowY + arrowSize / 2, Px(3.5), hoverOpen ? pal.TextPrimary : subFg);

            _hitBoxes.Add(new HitBox(arrowX, arrowY, arrowSize, arrowSize, HitAction.OpenQuickShare, key: openKey));
            _hitBoxes.Add(new HitBox(x, y, w, h, HitAction.CycleProvider, id: protocolId, key: tileKey));
        }

        private void DrawPillButton(
            int[] pixels, int bufW, int bufH,
            int x, int y, int w, int h,
            string text, string key, HitAction action,
            Palette pal, bool isActive, IntPtr font)
        {
            bool hover = string.Equals(_hoveredKey, key, StringComparison.Ordinal);
            int bg = isActive ? (hover ? pal.Accent : pal.AccentSoft) : (hover ? pal.PillHoverBg : pal.PillBg);
            int border = isActive ? pal.AccentBorder : pal.PillBorder;
            int fg = isActive ? (hover ? PackArgb(255, 255, 255, 255) : pal.AccentText) : pal.TextPrimary;

            FillRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(6), bg);
            StrokeRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(6), BorderStroke, border);
            DrawText(pixels, bufW, bufH, text, font, fg,
                x + Px(4), y + (h - Px(16)) / 2, w - Px(8), Px(16), NativeMethods.DT_CENTER | NativeMethods.DT_END_ELLIPSIS);
            _hitBoxes.Add(new HitBox(x, y, w, h, action, key: key));
        }

        private void DrawDeviceDrawerButton(
            int[] pixels, int bufW, int bufH,
            int x, int y, int w, int h,
            string text, string key, HitAction action, string deviceId,
            int clipX, int clipY, int clipW, int clipH,
            Palette pal, bool isActive, bool enabled)
        {
            bool hover = enabled && string.Equals(_hoveredKey, key, StringComparison.Ordinal);
            int bg = !enabled
                ? PackArgb(pal.IsDark ? (byte)20 : (byte)85, 255, 255, 255)
                : isActive ? (hover ? pal.Accent : pal.AccentSoft) : (hover ? pal.PillHoverBg : pal.PillBg);
            int border = isActive && enabled ? pal.AccentBorder : pal.PillBorder;
            int fg = !enabled ? pal.TextMuted : (isActive ? (hover ? PackArgb(255, 255, 255, 255) : pal.AccentText) : pal.TextPrimary);

            FillRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(6), bg, clipX, clipY, clipW, clipH);
            StrokeRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(6), BorderStroke, border, clipX, clipY, clipW, clipH);
            DrawText(pixels, bufW, bufH, text, _fontSmallBold, fg,
                x + Px(2), y + (h - Px(15)) / 2, w - Px(4), Px(15), NativeMethods.DT_CENTER | NativeMethods.DT_END_ELLIPSIS,
                clipX, clipY, clipW, clipH);

            if (enabled)
            {
                AddClippedHitBox(x, y, w, h, clipX, clipY, clipW, clipH, action, deviceId, key);
            }
        }

        private void AddClippedHitBox(int x, int y, int w, int h, int clipX, int clipY, int clipW, int clipH, HitAction action, string id, string key)
        {
            int x0 = Math.Max(x, clipX);
            int y0 = Math.Max(y, clipY);
            int x1 = Math.Min(x + w, clipX + clipW);
            int y1 = Math.Min(y + h, clipY + clipH);
            if (x1 > x0 && y1 > y0)
            {
                _hitBoxes.Add(new HitBox(x0, y0, x1 - x0, y1 - y0, action, id, key));
            }
        }

        // ==================== Win32 WndProc & Input ====================
        private IntPtr FlyoutWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == NativeMethods.WM_ERASEBKGND)
            {
                return (IntPtr)1;
            }

            if (msg == NativeMethods.WM_PAINT)
            {
                IntPtr hdc = NativeMethods.BeginPaint(hWnd, out var ps);
                if (hdc != IntPtr.Zero && _canvasDc != IntPtr.Zero && _canvasW > 0 && _canvasH > 0)
                {
                    NativeMethods.BitBlt(hdc, 0, 0, _canvasW, _canvasH, _canvasDc, 0, 0, NativeMethods.SRCCOPY);
                }
                NativeMethods.EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_ACTIVATE)
            {
                int state = (int)(wParam.ToInt64() & 0xFFFF);
                if (state == NativeMethods.WA_INACTIVE && !_closing && _isOpen && lParam != hWnd)
                {
                    Close();
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_CLOSE)
            {
                Close();
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_KEYDOWN)
            {
                if ((int)wParam.ToInt64() == NativeMethods.VK_ESCAPE)
                {
                    Close();
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_TIMER)
            {
                if (wParam.ToInt64() == TIMER_TICK && _isOpen && !_closing)
                {
                    bool hasActiveTimer = _daemon.NearbyShareManager.GetProviderStatuses()
                        .Any(p => p.IsRunning && p.ExpiresAtUnixMs.HasValue);
                    bool hasActiveRclone = ShouldShowRcloneCard(_daemon.RcloneDaemonManager.GetRuntimeSummary());
                    bool pingExpired = _pingedDeviceId != null && Environment.TickCount64 >= _pingedUntilTick;
                    if (hasActiveTimer || hasActiveRclone || pingExpired)
                    {
                        RenderAndInvalidate(allowResize: false);
                    }
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                if (!_trackingMouseLeave)
                {
                    var tme = new NativeMethods.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                        dwFlags = NativeMethods.TME_LEAVE,
                        hwndTrack = hWnd
                    };
                    if (NativeMethods.TrackMouseEvent(ref tme))
                    {
                        _trackingMouseLeave = true;
                    }
                }

                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                var hit = HitTest(mx, my);
                string? newHover = hit?.Key;
                if (!string.Equals(newHover, _hoveredKey, StringComparison.Ordinal))
                {
                    _hoveredKey = newHover;
                    RenderAndInvalidate(allowResize: false);
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_MOUSELEAVE)
            {
                _trackingMouseLeave = false;
                if (_hoveredKey != null)
                {
                    _hoveredKey = null;
                    RenderAndInvalidate(allowResize: false);
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_SETCURSOR)
            {
                if ((lParam.ToInt64() & 0xFFFF) == NativeMethods.HTCLIENT)
                {
                    NativeMethods.SetCursor(_hoveredKey != null ? _cursorHand : _cursorArrow);
                    return (IntPtr)1;
                }
            }

            if (msg == NativeMethods.WM_MOUSEWHEEL)
            {
                if (_maxScroll > 0)
                {
                    short delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                    int scrollStep = Px(36);
                    int next = Math.Clamp(_scrollOffset - Math.Sign(delta) * scrollStep, 0, _maxScroll);
                    if (next != _scrollOffset)
                    {
                        _scrollOffset = next;
                        RenderAndInvalidate(allowResize: false);
                    }
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_LBUTTONUP)
            {
                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                var hit = HitTest(mx, my);
                if (hit.HasValue)
                {
                    ExecuteHitAction(hit.Value, isRightClick: false);
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_RBUTTONUP)
            {
                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                var hit = HitTest(mx, my);
                if (hit.HasValue && hit.Value.Action is HitAction.CycleProvider or HitAction.OpenQuickShare or HitAction.DisplayFooterAction)
                {
                    ExecuteHitAction(hit.Value, isRightClick: true);
                }
                return IntPtr.Zero;
            }

            return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private HitBox? HitTest(int x, int y)
        {
            for (int i = 0; i < _hitBoxes.Count; i++)
            {
                var hb = _hitBoxes[i];
                if (hb.Enabled && hb.Contains(x, y)) return hb;
            }
            return null;
        }

        private void ExecuteHitAction(HitBox hit, bool isRightClick)
        {
            if (isRightClick && hit.Action == HitAction.CycleProvider)
            {
                Close();
                _openUiAction(SidebarTab.QuickShare, null);
                return;
            }
            if (isRightClick && hit.Action == HitAction.DisplayFooterAction)
            {
                Close();
                _openUiAction(SidebarTab.SecondDisplay, null);
                return;
            }

            switch (hit.Action)
            {
                case HitAction.OpenApp:
                    Close();
                    _openUiAction(null, null);
                    break;

                case HitAction.ToggleDevice:
                    if (string.Equals(_expandedDeviceId, hit.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        _expandedDeviceId = null;
                    }
                    else
                    {
                        _expandedDeviceId = hit.Id;
                        EnsureDeviceVisibleAfterExpand(hit.Id);
                    }
                    RenderAndInvalidate(allowResize: true);
                    break;

                case HitAction.DevicePing:
                {
                    var session = _daemon.ConnectionManager.ActiveSessions
                        .FirstOrDefault(s => string.Equals(s.DeviceId, hit.Id, StringComparison.OrdinalIgnoreCase));
                    if (session != null)
                    {
                        string devName = session.DeviceName;
                        _pingedDeviceId = hit.Id;
                        _pingedUntilTick = Environment.TickCount64 + 1800;
                        RenderAndInvalidate(allowResize: false);
                        _ = _daemon.PingPlugin.SendPingAsync(session, "Ping from Kerkenez Connect");
                        NotificationService.ShowToast("Ping Sent", $"Sent ping to {devName}.", "Kerkenez Connect");
                    }
                    break;
                }

                case HitAction.DeviceSms:
                {
                    var session = _daemon.ConnectionManager.ActiveSessions
                        .FirstOrDefault(s => string.Equals(s.DeviceId, hit.Id, StringComparison.OrdinalIgnoreCase));
                    if (session != null) _ = _daemon.SmsPlugin.RequestConversationsAsync(session);
                    Close();
                    _openUiAction(SidebarTab.Sms, null);
                    break;
                }

                case HitAction.DeviceNotifsView:
                {
                    var session = _daemon.ConnectionManager.ActiveSessions
                        .FirstOrDefault(s => string.Equals(s.DeviceId, hit.Id, StringComparison.OrdinalIgnoreCase));
                    if (session != null) _ = _daemon.NotificationPlugin.RequestNotificationsAsync(session);
                    Close();
                    _openUiAction(SidebarTab.Notifications, null);
                    break;
                }

                case HitAction.DeviceToggleNotifs:
                    _daemon.PairingManager.UpdateDeviceSettings(hit.Id, d => d.EnableNotifications = !d.EnableNotifications);
                    _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                    RenderAndInvalidate(allowResize: false);
                    break;

                case HitAction.DeviceToggleQuiet:
                    _daemon.PairingManager.UpdateDeviceSettings(hit.Id, d => d.QuietNotifications = !d.QuietNotifications);
                    _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                    RenderAndInvalidate(allowResize: false);
                    break;

                case HitAction.DeviceSettings:
                    Close();
                    _openUiAction(null, hit.Id);
                    break;

                case HitAction.CycleProvider:
                {
                    var status = _daemon.NearbyShareManager.GetProviderStatuses()
                        .FirstOrDefault(p => string.Equals(p.ProtocolId, hit.Id, StringComparison.OrdinalIgnoreCase));
                    var nextMode = NextVisibilityMode(status?.IsRunning ?? false, status?.VisibilityMode ?? NearbyVisibilityMode.Off);
                    _ = _daemon.NearbyShareManager.SetProviderModeAsync(hit.Id, nextMode);
                    break;
                }

                case HitAction.OpenQuickShare:
                    Close();
                    _openUiAction(SidebarTab.QuickShare, null);
                    break;

                case HitAction.OpenSecondDisplay:
                    Close();
                    _openUiAction(SidebarTab.SecondDisplay, null);
                    break;

                case HitAction.ToggleRcloneCard:
                    _rcloneCardExpanded = !_rcloneCardExpanded;
                    RenderAndInvalidate(allowResize: true);
                    break;

                case HitAction.RcloneStopAll:
                    _ = _daemon.RcloneDaemonManager.StopAllServesAsync();
                    var summaryToStop = _daemon.RcloneDaemonManager.GetRuntimeSummary();
                    if (summaryToStop != null)
                    {
                        foreach (var tr in summaryToStop.Transfers.Where(t => string.Equals(t.Status, "Running", StringComparison.OrdinalIgnoreCase)))
                        {
                            _ = _daemon.RcloneDaemonManager.CancelTransferJobAsync(tr.JobId);
                        }
                    }
                    RenderAndInvalidate(allowResize: true);
                    break;

                case HitAction.RcloneKickPeer:
                    if (!string.IsNullOrEmpty(hit.Id))
                    {
                        _daemon.RcloneDaemonManager.KickPeerSession(hit.Id);
                        RenderAndInvalidate(allowResize: true);
                    }
                    break;

                case HitAction.RcloneCopyWebUrl:
                    if (!string.IsNullOrEmpty(hit.Id))
                    {
                        NativeMethods.TrySetClipboardText(hit.Id);
                        NotificationService.ShowToast("URL Copied", "Open LAN Web Share URL copied to clipboard.", "Kerkenez Connect");
                    }
                    break;

                case HitAction.OpenRclone:
                    Close();
                    _openUiAction(SidebarTab.Rclone, null);
                    break;

                case HitAction.DisplayFooterAction:
                {
                    var (dispState, dispReady, _) = GetDisplayFooterInfo();
                    if (dispState == DisplayFooterButtonState.Active)
                    {
                        _ = _daemon.DisplayDaemonManager.DisconnectAsync();
                    }
                    else if (dispState == DisplayFooterButtonState.Ready && dispReady != null)
                    {
                        _ = _daemon.DisplayDaemonManager.ConnectPreferredFromTrayAsync();
                    }
                    else
                    {
                        TriggerFlyoutDisplayScanAsync();
                    }
                    RenderAndInvalidate(allowResize: false);
                    break;
                }

                case HitAction.OpenSettings:
                    Close();
                    _openUiAction(SidebarTab.Settings, null);
                    break;

                case HitAction.ToggleGlobalNotifs:
                {
                    var s = _daemon.ConfigService.Settings;
                    bool currentlyOn = s.EnableNotificationMirroring && s.SendDesktopNotifications && s.EnableTrayNotifications;
                    if (currentlyOn)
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
                    RenderAndInvalidate(allowResize: false);
                    break;
                }

                case HitAction.ExitDaemon:
                    Close();
                    _exitDaemonAction();
                    break;
            }
        }

        private void EnsureDeviceVisibleAfterExpand(string deviceId)
        {
            var devices = _daemon.PairingManager.PairedDevices.ToList();
            int rowH = Px(LogicalDeviceRowHeight);
            int drawerH = Px(LogicalDeviceDrawerHeight);
            int gap = Px(LogicalDeviceGap);
            int y = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                bool isTarget = string.Equals(devices[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
                int h = rowH + (isTarget ? drawerH : 0);
                if (isTarget)
                {
                    if (y < _scrollOffset) _scrollOffset = y;
                    else if (y + h > _scrollOffset + _deviceViewportHeight && _deviceViewportHeight > 0)
                    {
                        _scrollOffset = y + h - _deviceViewportHeight;
                    }
                    return;
                }
                y += h + gap;
            }
        }

        // ==================== Pixel & 2x Supersampled Text Primitives ====================
        private static int PackArgb(byte a, byte r, byte g, byte b) => (a << 24) | (r << 16) | (g << 8) | b;

        private static NativeMethods.BITMAPINFO CreateTopDownBmi(int w, int h)
        {
            return new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB
                }
            };
        }

        private void EnsureCanvasBuffer(int w, int h)
        {
            if (_canvasDc != IntPtr.Zero && _canvasW == w && _canvasH == h) return;

            if (_canvasDc != IntPtr.Zero)
            {
                if (_canvasOldBmp != IntPtr.Zero) NativeMethods.SelectObject(_canvasDc, _canvasOldBmp);
                if (_canvasBmp != IntPtr.Zero) NativeMethods.DeleteObject(_canvasBmp);
                NativeMethods.DeleteDC(_canvasDc);
            }

            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            _canvasDc = NativeMethods.CreateCompatibleDC(screenDc);
            var bi = CreateTopDownBmi(w, h);
            _canvasBmp = NativeMethods.CreateDIBSection(_canvasDc, ref bi, NativeMethods.DIB_RGB_COLORS, out _canvasBits, IntPtr.Zero, 0);
            _canvasOldBmp = NativeMethods.SelectObject(_canvasDc, _canvasBmp);
            if (screenDc != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);

            _canvasW = w;
            _canvasH = h;
            _canvasPixels = new int[w * h];
        }

        private void EnsureTextScratch(int w, int h)
        {
            if (_textDc != IntPtr.Zero && _textW >= w && _textH >= h) return;

            int nw = Math.Max(w, Math.Max(640, _textW));
            int nh = Math.Max(h, Math.Max(128, _textH));

            if (_textDc != IntPtr.Zero)
            {
                if (_textOldBmp != IntPtr.Zero) NativeMethods.SelectObject(_textDc, _textOldBmp);
                if (_textBmp != IntPtr.Zero) NativeMethods.DeleteObject(_textBmp);
                NativeMethods.DeleteDC(_textDc);
            }

            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            _textDc = NativeMethods.CreateCompatibleDC(screenDc);
            var bi = CreateTopDownBmi(nw, nh);
            _textBmp = NativeMethods.CreateDIBSection(_textDc, ref bi, NativeMethods.DIB_RGB_COLORS, out _textBits, IntPtr.Zero, 0);
            _textOldBmp = NativeMethods.SelectObject(_textDc, _textBmp);
            if (screenDc != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);

            _textW = nw;
            _textH = nh;
            _textPixels = new int[nw * nh];
        }

        private void DrawText(
            int[] dst, int dstW, int dstH,
            string text, IntPtr font, int argbColor,
            int x, int y, int w, int h, uint alignFlags,
            int clipX = 0, int clipY = 0, int clipW = -1, int clipH = -1)
        {
            if (string.IsNullOrEmpty(text) || w <= 0 || h <= 0 || font == IntPtr.Zero) return;
            if (clipW < 0) { clipX = 0; clipY = 0; clipW = dstW; clipH = dstH; }

            int sw = w * TextSupersample;
            int sh = h * TextSupersample;
            EnsureTextScratch(sw, sh);

            for (int sy = 0; sy < sh; sy++)
            {
                Array.Clear(_textPixels!, sy * _textW, sw);
            }
            Marshal.Copy(_textPixels!, 0, _textBits, sh * _textW);

            var rc = new NativeMethods.RECT { Left = 0, Top = 0, Right = sw, Bottom = sh };
            IntPtr oldFont = NativeMethods.SelectObject(_textDc, font);
            NativeMethods.SetBkMode(_textDc, NativeMethods.TRANSPARENT);
            NativeMethods.SetTextColor(_textDc, 0x00FFFFFF);
            uint flags = alignFlags | NativeMethods.DT_SINGLELINE | NativeMethods.DT_VCENTER | NativeMethods.DT_NOPREFIX;
            NativeMethods.DrawTextW(_textDc, text, -1, ref rc, flags);
            NativeMethods.SelectObject(_textDc, oldFont);
            NativeMethods.GdiFlush();

            Marshal.Copy(_textBits, _textPixels!, 0, sh * _textW);

            byte ca = (byte)((argbColor >> 24) & 0xFF);
            byte cr = (byte)((argbColor >> 16) & 0xFF);
            byte cg = (byte)((argbColor >> 8) & 0xFF);
            byte cb = (byte)(argbColor & 0xFF);

            int cx0 = Math.Max(0, clipX);
            int cy0 = Math.Max(0, clipY);
            int cx1 = Math.Min(dstW, clipX + clipW);
            int cy1 = Math.Min(dstH, clipY + clipH);

            int x0 = Math.Max(cx0, x);
            int y0 = Math.Max(cy0, y);
            int x1 = Math.Min(cx1, x + w);
            int y1 = Math.Min(cy1, y + h);

            // 2x2 box-downsample for crisp anti-aliased glyphs over live transparent Acrylic
            for (int py = y0; py < y1; py++)
            {
                int sy = py - y;
                int sRow0 = (sy * 2) * _textW;
                int sRow1 = (sy * 2 + 1) * _textW;
                int dRow = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    int sx = (px - x) * 2;
                    int g00 = (_textPixels![sRow0 + sx] >> 8) & 0xFF;
                    int g01 = (_textPixels![sRow0 + sx + 1] >> 8) & 0xFF;
                    int g10 = (_textPixels![sRow1 + sx] >> 8) & 0xFF;
                    int g11 = (_textPixels![sRow1 + sx + 1] >> 8) & 0xFF;
                    int sum = g00 + g01 + g10 + g11;
                    if (sum <= 0) continue;

                    byte sa = (byte)((sum * ca) / (4 * 255));
                    BlendPixelOver(dst, dRow + px, sa, cr, cg, cb);
                }
            }
        }

        private static void FillRect(int[] dst, int dstW, int dstH, int x, int y, int w, int h, int argb, int clipX = 0, int clipY = 0, int clipW = -1, int clipH = -1)
        {
            if (clipW < 0) { clipX = 0; clipY = 0; clipW = dstW; clipH = dstH; }
            int x0 = Math.Max(Math.Max(0, clipX), x);
            int y0 = Math.Max(Math.Max(0, clipY), y);
            int x1 = Math.Min(Math.Min(dstW, clipX + clipW), x + w);
            int y1 = Math.Min(Math.Min(dstH, clipY + clipH), y + h);
            byte a = (byte)((argb >> 24) & 0xFF);
            byte r = (byte)((argb >> 16) & 0xFF);
            byte g = (byte)((argb >> 8) & 0xFF);
            byte b = (byte)(argb & 0xFF);
            for (int py = y0; py < y1; py++)
            {
                int row = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    BlendPixelOver(dst, row + px, a, r, g, b);
                }
            }
        }

        private static void FillRoundedRect(int[] dst, int dstW, int dstH, int x, int y, int w, int h, double radius, int argb, int clipX = 0, int clipY = 0, int clipW = -1, int clipH = -1)
        {
            if (clipW < 0) { clipX = 0; clipY = 0; clipW = dstW; clipH = dstH; }
            int x0 = Math.Max(Math.Max(0, clipX), x - 1);
            int y0 = Math.Max(Math.Max(0, clipY), y - 1);
            int x1 = Math.Min(Math.Min(dstW, clipX + clipW), x + w + 1);
            int y1 = Math.Min(Math.Min(dstH, clipY + clipH), y + h + 1);
            byte ca = (byte)((argb >> 24) & 0xFF);
            byte r = (byte)((argb >> 16) & 0xFF);
            byte g = (byte)((argb >> 8) & 0xFF);
            byte b = (byte)(argb & 0xFF);

            for (int py = y0; py < y1; py++)
            {
                int row = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    double d = SignedDistRoundedRect(px + 0.5, py + 0.5, x, y, w, h, radius);
                    double cov = Math.Clamp(0.5 - d, 0.0, 1.0);
                    if (cov <= 0) continue;
                    BlendPixelOver(dst, row + px, (byte)Math.Round(ca * cov), r, g, b);
                }
            }
        }

        private static void StrokeRoundedRect(int[] dst, int dstW, int dstH, int x, int y, int w, int h, double radius, double thickness, int argb, int clipX = 0, int clipY = 0, int clipW = -1, int clipH = -1)
        {
            if (clipW < 0) { clipX = 0; clipY = 0; clipW = dstW; clipH = dstH; }
            int x0 = Math.Max(Math.Max(0, clipX), x - 1);
            int y0 = Math.Max(Math.Max(0, clipY), y - 1);
            int x1 = Math.Min(Math.Min(dstW, clipX + clipW), x + w + 1);
            int y1 = Math.Min(Math.Min(dstH, clipY + clipH), y + h + 1);
            byte ca = (byte)((argb >> 24) & 0xFF);
            byte r = (byte)((argb >> 16) & 0xFF);
            byte g = (byte)((argb >> 8) & 0xFF);
            byte b = (byte)(argb & 0xFF);
            double halfT = thickness * 0.5;

            for (int py = y0; py < y1; py++)
            {
                int row = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    double d = SignedDistRoundedRect(px + 0.5, py + 0.5, x, y, w, h, radius);
                    double band = Math.Abs(d + halfT) - halfT;
                    double cov = Math.Clamp(0.5 - band, 0.0, 1.0);
                    if (cov <= 0) continue;
                    BlendPixelOver(dst, row + px, (byte)Math.Round(ca * cov), r, g, b);
                }
            }
        }

        private static void DrawFilledCircle(int[] dst, int dstW, int dstH, double cx, double cy, double r, int argb, int clipX = 0, int clipY = 0, int clipW = -1, int clipH = -1)
        {
            if (clipW < 0) { clipX = 0; clipY = 0; clipW = dstW; clipH = dstH; }
            int x0 = Math.Max(Math.Max(0, clipX), (int)Math.Floor(cx - r - 1));
            int y0 = Math.Max(Math.Max(0, clipY), (int)Math.Floor(cy - r - 1));
            int x1 = Math.Min(Math.Min(dstW, clipX + clipW), (int)Math.Ceiling(cx + r + 1));
            int y1 = Math.Min(Math.Min(dstH, clipY + clipH), (int)Math.Ceiling(cy + r + 1));
            byte ca = (byte)((argb >> 24) & 0xFF);
            byte cr = (byte)((argb >> 16) & 0xFF);
            byte cg = (byte)((argb >> 8) & 0xFF);
            byte cb = (byte)(argb & 0xFF);

            for (int py = y0; py < y1; py++)
            {
                int row = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    double dx = px + 0.5 - cx;
                    double dy = py + 0.5 - cy;
                    double d = Math.Sqrt(dx * dx + dy * dy) - r;
                    double cov = Math.Clamp(0.5 - d, 0.0, 1.0);
                    if (cov <= 0) continue;
                    BlendPixelOver(dst, row + px, (byte)Math.Round(ca * cov), cr, cg, cb);
                }
            }
        }

        private static void DrawLine(int[] dst, int dstW, int dstH, double x0, double y0, double x1, double y1, double thickness, int argb, int clipX = 0, int clipY = 0, int clipW = -1, int clipH = -1)
        {
            if (clipW < 0) { clipX = 0; clipY = 0; clipW = dstW; clipH = dstH; }
            double pad = thickness + 1.5;
            int bx0 = Math.Max(Math.Max(0, clipX), (int)Math.Floor(Math.Min(x0, x1) - pad));
            int by0 = Math.Max(Math.Max(0, clipY), (int)Math.Floor(Math.Min(y0, y1) - pad));
            int bx1 = Math.Min(Math.Min(dstW, clipX + clipW), (int)Math.Ceiling(Math.Max(x0, x1) + pad));
            int by1 = Math.Min(Math.Min(dstH, clipY + clipH), (int)Math.Ceiling(Math.Max(y0, y1) + pad));

            double vx = x1 - x0;
            double vy = y1 - y0;
            double len2 = vx * vx + vy * vy;
            double halfT = thickness * 0.5;
            byte ca = (byte)((argb >> 24) & 0xFF);
            byte cr = (byte)((argb >> 16) & 0xFF);
            byte cg = (byte)((argb >> 8) & 0xFF);
            byte cb = (byte)(argb & 0xFF);

            for (int py = by0; py < by1; py++)
            {
                int row = py * dstW;
                for (int px = bx0; px < bx1; px++)
                {
                    double wx = px + 0.5 - x0;
                    double wy = py + 0.5 - y0;
                    double t = len2 > 0 ? Math.Clamp((wx * vx + wy * vy) / len2, 0.0, 1.0) : 0.0;
                    double dx = wx - vx * t;
                    double dy = wy - vy * t;
                    double d = Math.Sqrt(dx * dx + dy * dy) - halfT;
                    double cov = Math.Clamp(0.5 - d, 0.0, 1.0);
                    if (cov <= 0) continue;
                    BlendPixelOver(dst, row + px, (byte)Math.Round(ca * cov), cr, cg, cb);
                }
            }
        }

        private static double SignedDistRoundedRect(double px, double py, double rx, double ry, double rw, double rh, double r)
        {
            double hw = rw * 0.5;
            double hh = rh * 0.5;
            double rad = Math.Min(r, Math.Min(hw, hh));
            double dx = Math.Abs(px - (rx + hw)) - (hw - rad);
            double dy = Math.Abs(py - (ry + hh)) - (hh - rad);
            double ox = Math.Max(dx, 0.0);
            double oy = Math.Max(dy, 0.0);
            return Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(dx, dy), 0.0) - rad;
        }

        private static void BlendPixelOver(int[] dst, int index, byte sa, byte sr, byte sg, byte sb)
        {
            if (sa == 0) return;
            int dc = dst[index];
            double da = ((dc >> 24) & 0xFF) / 255.0;
            double dr = (dc >> 16) & 0xFF;
            double dg = (dc >> 8) & 0xFF;
            double db = dc & 0xFF;

            double sA = sa / 255.0;
            double invS = 1.0 - sA;

            byte oa = (byte)Math.Clamp((int)Math.Round((sA + da * invS) * 255.0), 0, 255);
            byte or = (byte)Math.Clamp((int)Math.Round(sr * sA + dr * invS), 0, 255);
            byte og = (byte)Math.Clamp((int)Math.Round(sg * sA + dg * invS), 0, 255);
            byte ob = (byte)Math.Clamp((int)Math.Round(sb * sA + db * invS), 0, 255);
            dst[index] = (oa << 24) | (or << 16) | (og << 8) | ob;
        }

        private static void BlendPremulPixelOver(int[] dst, int index, byte sa, byte pr, byte pg, byte pb)
        {
            if (sa == 0) return;
            int dc = dst[index];
            double da = ((dc >> 24) & 0xFF) / 255.0;
            double dr = (dc >> 16) & 0xFF;
            double dg = (dc >> 8) & 0xFF;
            double db = dc & 0xFF;

            double sA = sa / 255.0;
            double invS = 1.0 - sA;

            byte oa = (byte)Math.Clamp((int)Math.Round((sA + da * invS) * 255.0), 0, 255);
            byte or = (byte)Math.Clamp((int)Math.Round(pr + dr * invS), 0, 255);
            byte og = (byte)Math.Clamp((int)Math.Round(pg + dg * invS), 0, 255);
            byte ob = (byte)Math.Clamp((int)Math.Round(pb + db * invS), 0, 255);
            dst[index] = (oa << 24) | (or << 16) | (og << 8) | ob;
        }

        // ==================== Vector Icons & High-Res Area-Downsampled app.ico ====================
        private void EnsureAppIcon(int size)
        {
            if (_appIconPremulBgra != null && _appIconSize == size) return;
            _appIconSize = size;
            if (!NativeMethods.TryLoadResampledAppIconPremulBgra(size, out var pixels))
            {
                _appIconPremulBgra = null;
                return;
            }
            _appIconPremulBgra = pixels;
        }

        private void DrawAppIcon(int[] dst, int dstW, int dstH, int x, int y, int size)
        {
            var icon = _appIconPremulBgra;
            if (icon == null || size <= 0 || icon.Length < size * size) return;

            int x0 = Math.Max(0, x);
            int y0 = Math.Max(0, y);
            int x1 = Math.Min(dstW, x + size);
            int y1 = Math.Min(dstH, y + size);
            if (x1 <= x0 || y1 <= y0) return;

            for (int py = y0; py < y1; py++)
            {
                int srcRow = (py - y) * size;
                int dstRow = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    int c = icon[srcRow + (px - x)];
                    byte a = (byte)((c >> 24) & 0xFF);
                    if (a == 0) continue;
                    byte pr = (byte)((c >> 16) & 0xFF);
                    byte pg = (byte)((c >> 8) & 0xFF);
                    byte pb = (byte)(c & 0xFF);
                    BlendPremulPixelOver(dst, dstRow + px, a, pr, pg, pb);
                }
            }
        }

        private void DrawChevron(int[] dst, int w, int h, int cx, int cy, bool up, int argb, int clipX, int clipY, int clipW, int clipH)
        {
            double s = Px(4);
            double dy = up ? -s * 0.45 : s * 0.45;
            double stroke = IconStroke;
            DrawLine(dst, w, h, cx - s, cy - dy, cx, cy + dy, stroke, argb, clipX, clipY, clipW, clipH);
            DrawLine(dst, w, h, cx, cy + dy, cx + s, cy - dy, stroke, argb, clipX, clipY, clipW, clipH);
        }

        private void DrawCloseIcon(int[] dst, int w, int h, int cx, int cy, int r, int argb)
        {
            double stroke = Math.Max(1.4, 1.55 * _scale);
            DrawLine(dst, w, h, cx - r, cy - r, cx + r, cy + r, stroke, argb);
            DrawLine(dst, w, h, cx + r, cy - r, cx - r, cy + r, stroke, argb);
        }

        private void DrawOpenArrowIcon(int[] dst, int w, int h, int cx, int cy, int r, int argb)
        {
            double stroke = Math.Max(1.25, 1.35 * _scale);
            DrawLine(dst, w, h, cx - r, cy + r, cx + r, cy - r, stroke, argb);
            DrawLine(dst, w, h, cx, cy - r, cx + r, cy - r, stroke, argb);
            DrawLine(dst, w, h, cx + r, cy - r, cx + r, cy, stroke, argb);
        }

        private void DrawMonitorIcon(int[] dst, int w, int h, int cx, int cy, int argb)
        {
            double stroke = Math.Max(1.25, 1.35 * _scale);
            int rw = Px(11);
            int rh = Px(8);
            StrokeRoundedRect(dst, w, h, cx - rw / 2, cy - rh / 2 - Px(1), rw, rh, 1.5 * _scale, stroke, argb);
            DrawLine(dst, w, h, cx, cy + rh / 2 - Px(1), cx, cy + rh / 2 + Px(2), stroke, argb);
            DrawLine(dst, w, h, cx - Px(3), cy + rh / 2 + Px(2), cx + Px(3), cy + rh / 2 + Px(2), stroke, argb);
        }

        private void DrawBellIcon(int[] dst, int w, int h, int cx, int cy, bool muted, int argb)
        {
            int r = Math.Max(3, Px(4));
            double stroke = Math.Max(1.25, 1.35 * _scale);
            DrawLine(dst, w, h, cx - r, cy + r * 0.6, cx + r, cy + r * 0.6, stroke, argb);
            DrawLine(dst, w, h, cx - r * 0.75, cy + r * 0.6, cx - r * 0.55, cy - r * 0.6, stroke, argb);
            DrawLine(dst, w, h, cx + r * 0.75, cy + r * 0.6, cx + r * 0.55, cy - r * 0.6, stroke, argb);
            DrawLine(dst, w, h, cx - r * 0.55, cy - r * 0.6, cx + r * 0.55, cy - r * 0.6, stroke, argb);
            DrawFilledCircle(dst, w, h, cx, cy + r * 0.95, Math.Max(1.2, 1.3 * _scale), argb);
            if (muted)
            {
                DrawLine(dst, w, h, cx - r * 1.1, cy - r * 1.0, cx + r * 1.1, cy + r * 1.0, Math.Max(1.35, 1.45 * _scale), argb);
            }
        }

        private void DrawDeviceGlyph(int[] dst, int w, int h, int cx, int cy, string? deviceType, int argb, int clipX, int clipY, int clipW, int clipH)
        {
            string t = (deviceType ?? "phone").ToLowerInvariant();
            double stroke = Math.Max(1.2, 1.3 * _scale);
            if (t == "tablet")
            {
                int rw = Px(11); int rh = Px(14);
                StrokeRoundedRect(dst, w, h, cx - rw / 2, cy - rh / 2, rw, rh, 2.0 * _scale, stroke, argb, clipX, clipY, clipW, clipH);
            }
            else if (t is "laptop" or "desktop")
            {
                int rw = Px(13); int rh = Px(9);
                StrokeRoundedRect(dst, w, h, cx - rw / 2, cy - rh / 2 - Px(1), rw, rh, 1.5 * _scale, stroke, argb, clipX, clipY, clipW, clipH);
                DrawLine(dst, w, h, cx - rw / 2 - Px(2), cy + rh / 2 + Px(1), cx + rw / 2 + Px(2), cy + rh / 2 + Px(1), stroke, argb, clipX, clipY, clipW, clipH);
            }
            else
            {
                int rw = Px(9); int rh = Px(15);
                StrokeRoundedRect(dst, w, h, cx - rw / 2, cy - rh / 2, rw, rh, 2.0 * _scale, stroke, argb, clipX, clipY, clipW, clipH);
                DrawFilledCircle(dst, w, h, cx, cy + rh / 2 - Px(2.5), Math.Max(1.0, 1.0 * _scale), argb, clipX, clipY, clipW, clipH);
            }
        }

        private static string FormatRemainingCountdown(long? expiresAtUnixMs)
        {
            if (!expiresAtUnixMs.HasValue) return string.Empty;
            var rem = DateTimeOffset.FromUnixTimeMilliseconds(expiresAtUnixMs.Value) - DateTimeOffset.UtcNow;
            if (rem <= TimeSpan.Zero) return "0:00";
            return $"{(int)rem.TotalMinutes}:{rem.Seconds:00}";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Close();
        }
    }
}
