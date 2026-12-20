using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using KerkenezConnect.Common;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services
{
    /// <summary>
    /// Pure-Win32, zero-WinForms, zero-System.Drawing frosted-glass system tray flyout.
    /// Captures and blurs the desktop behind the flyout, samples background luminance to boost
    /// tint opacity on opposite-color backgrounds, renders crisp SDF rounded shapes and
    /// grayscale-AA Segoe UI text into a 32-bit premultiplied BGRA DIBSection via UpdateLayeredWindow,
    /// and releases all GDI/buffer memory when closed so steady-state daemon RAM stays minimal.
    /// </summary>
    public sealed class NativeTrayFlyout : IDisposable
    {
        private const int TIMER_TICK = 10;
        private const int LogicalCardWidth = 304;
        private const int LogicalMaxCardHeight = 520;
        private const int LogicalShadowPad = 10;
        private const int LogicalOuterMargin = 10;

        private const int LogicalHeaderHeight = 46;
        private const int LogicalDeviceRowHeight = 48;
        private const int LogicalDeviceDrawerHeight = 76;
        private const int LogicalDeviceGap = 6;
        private const int LogicalDeviceListMinHeight = 196;
        private const int LogicalDeviceListMaxHeight = 264;
        private const int LogicalNearbySectionHeight = 68;
        private const int LogicalFooterHeight = 44;
        private const int LogicalPadX = 11;

        private enum HitAction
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
            OpenSettings,
            ToggleGlobalNotifs,
            ExitDaemon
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
            public readonly byte TintR, TintG, TintB, TintA;
            public readonly int RimColor;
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

            public Palette(bool isDark, byte tintAlpha)
            {
                IsDark = isDark;
                TintA = tintAlpha;
                if (isDark)
                {
                    TintR = 24; TintG = 27; TintB = 34;
                    RimColor = PackArgb(95, 255, 255, 255);
                    CardBg = PackArgb(42, 255, 255, 255);
                    CardHoverBg = PackArgb(62, 255, 255, 255);
                    CardExpandedBg = PackArgb(52, 255, 255, 255);
                    CardBorder = PackArgb(38, 255, 255, 255);
                    Divider = PackArgb(38, 255, 255, 255);
                    PillBg = PackArgb(38, 255, 255, 255);
                    PillHoverBg = PackArgb(68, 255, 255, 255);
                    PillBorder = PackArgb(42, 255, 255, 255);
                    Accent = PackArgb(255, 59, 130, 246);
                    AccentSoft = PackArgb(72, 59, 130, 246);
                    AccentText = PackArgb(255, 191, 219, 254);
                    AccentBorder = PackArgb(115, 96, 165, 250);
                    Success = PackArgb(255, 34, 197, 94);
                    SuccessSoft = PackArgb(60, 34, 197, 94);
                    DangerHoverBg = PackArgb(190, 220, 38, 38);
                    DangerText = PackArgb(255, 252, 165, 165);
                    TextPrimary = PackArgb(255, 245, 247, 250);
                    TextSecondary = PackArgb(255, 203, 213, 225);
                    TextMuted = PackArgb(255, 148, 163, 184);
                    ScrollTrack = PackArgb(24, 255, 255, 255);
                    ScrollThumb = PackArgb(95, 255, 255, 255);
                }
                else
                {
                    TintR = 244; TintG = 246; TintB = 250;
                    RimColor = PackArgb(120, 15, 23, 42);
                    CardBg = PackArgb(158, 255, 255, 255);
                    CardHoverBg = PackArgb(205, 255, 255, 255);
                    CardExpandedBg = PackArgb(192, 255, 255, 255);
                    CardBorder = PackArgb(38, 15, 23, 42);
                    Divider = PackArgb(34, 15, 23, 42);
                    PillBg = PackArgb(148, 255, 255, 255);
                    PillHoverBg = PackArgb(220, 255, 255, 255);
                    PillBorder = PackArgb(42, 15, 23, 42);
                    Accent = PackArgb(255, 37, 99, 235);
                    AccentSoft = PackArgb(48, 37, 99, 235);
                    AccentText = PackArgb(255, 29, 78, 216);
                    AccentBorder = PackArgb(95, 37, 99, 235);
                    Success = PackArgb(255, 22, 163, 74);
                    SuccessSoft = PackArgb(44, 22, 163, 74);
                    DangerHoverBg = PackArgb(215, 220, 38, 38);
                    DangerText = PackArgb(255, 185, 28, 28);
                    TextPrimary = PackArgb(255, 15, 23, 42);
                    TextSecondary = PackArgb(255, 51, 65, 85);
                    TextMuted = PackArgb(255, 100, 116, 139);
                    ScrollTrack = PackArgb(22, 15, 23, 42);
                    ScrollThumb = PackArgb(80, 15, 23, 42);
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
        private readonly List<HitBox> _hitBoxes = new();

        private IntPtr _hwnd;
        private IntPtr _mouseHook;
        private IntPtr _cursorArrow;
        private IntPtr _cursorHand;
        private bool _classRegistered;
        private bool _isOpen;
        private bool _isShowing;
        private bool _disposed;
        private bool _trackingMouseLeave;
        private NativeMethods.RECT _visibleCardRect;
        private long _openedAtTick;
        private long _closedAtTick;

        // UI State
        private int _anchorX;
        private int _anchorY;
        private NativeMethods.RECT _workArea;
        private double _scale = 1.0;
        private int _shadowPad;
        private int _cardW;
        private int _totalW;
        private string? _expandedDeviceId;
        private int _scrollOffset;
        private int _maxScroll;
        private int _deviceViewportHeight;
        private string? _hoveredKey;
        private string? _pingedDeviceId;
        private long _pingedUntilTick;

        // Backdrop capture strip (allocated only while open)
        private int _stripX;
        private int _stripY;
        private int _stripW;
        private int _stripH;
        private int[]? _rawStripBgra;
        private int[]? _blurredStripBgra;

        // Render DIB & GDI text scratch buffer (allocated only while open)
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
        private IntPtr _fontRegular;
        private IntPtr _fontSmall;
        private IntPtr _fontSmallBold;
        private double _fontsScale;
        private IntPtr _hAppIcon;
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
            _cursorArrow = NativeMethods.LoadCursorW(IntPtr.Zero, (IntPtr)NativeMethods.IDC_ARROW);
            _cursorHand = NativeMethods.LoadCursorW(IntPtr.Zero, (IntPtr)NativeMethods.IDC_HAND);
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
                double opp = Math.Clamp((lum - 0.18) / 0.67, 0.0, 1.0);
                return (byte)Math.Round(162.0 + (232.0 - 162.0) * opp);
            }
            else
            {
                double opp = Math.Clamp((0.82 - lum) / 0.67, 0.0, 1.0);
                return (byte)Math.Round(174.0 + (235.0 - 174.0) * opp);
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

        internal static NativeMethods.RECT CalculateFlyoutBounds(
            int cursorX,
            int cursorY,
            int width,
            int height,
            NativeMethods.RECT workArea,
            int margin)
        {
            int waW = Math.Max(1, workArea.Right - workArea.Left);
            int waH = Math.Max(1, workArea.Bottom - workArea.Top);
            int x = cursorX - width / 2;
            int minX = workArea.Left + margin;
            int maxX = Math.Max(minX, workArea.Right - width - margin);
            if (width + margin * 2 >= waW)
            {
                x = workArea.Left;
            }
            else
            {
                x = Math.Clamp(x, minX, maxX);
            }

            int midY = workArea.Top + waH / 2;
            int y;
            if (cursorY >= midY)
            {
                // Anchor near bottom above taskbar
                y = workArea.Bottom - height - margin;
            }
            else
            {
                // Anchor near top below taskbar
                y = workArea.Top + margin;
            }

            int minY = workArea.Top + margin;
            int maxY = Math.Max(minY, workArea.Bottom - height - margin);
            if (height + margin * 2 >= waH)
            {
                y = workArea.Top;
            }
            else
            {
                y = Math.Clamp(y, minY, maxY);
            }

            return new NativeMethods.RECT { Left = x, Top = y, Right = x + width, Bottom = y + height };
        }

        // ==================== Lifecycle ====================
        public void ToggleAtCursor()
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
            NativeMethods.GetCursorPos(out var pt);
            ShowAt(pt.X, pt.Y);
        }

        public void ShowAt(int anchorX, int anchorY)
        {
            if (_disposed) return;
            EnsureWindowCreated();
            if (_hwnd == IntPtr.Zero) return;

            _anchorX = anchorX;
            _anchorY = anchorY;
            _hoveredKey = null;
            _scrollOffset = 0;
            _trackingMouseLeave = false;

            // Detect monitor work area & DPI scale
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
            _shadowPad = Px(LogicalShadowPad);
            _cardW = Px(LogicalCardWidth);
            _totalW = _cardW + _shadowPad * 2;

            EnsureFonts();
            CaptureBackdropStrip();

            _isOpen = true;
            _isShowing = true;
            try
            {
                SubscribeEvents();
                RenderAndPresent();
                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                if (_ownerHwnd != IntPtr.Zero) NativeMethods.SetForegroundWindow(_ownerHwnd);
                NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOW);
                NativeMethods.ForceForegroundWindow(_hwnd);
                NativeMethods.SetFocus(_hwnd);
                _openedAtTick = Environment.TickCount64;
                InstallMouseHook();
                NativeMethods.SetTimer(_hwnd, (UIntPtr)TIMER_TICK, 1000, IntPtr.Zero);
            }
            finally
            {
                _isShowing = false;
            }
        }

        public void Close()
        {
            UninstallMouseHook();
            if (!_isOpen) return;
            _isOpen = false;
            _closedAtTick = Environment.TickCount64;
            _trackingMouseLeave = false;
            _hoveredKey = null;
            _hitBoxes.Clear();

            UnsubscribeEvents();

            if (_hwnd != IntPtr.Zero)
            {
                NativeMethods.KillTimer(_hwnd, (UIntPtr)TIMER_TICK);
                NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
            }

            ReleaseRenderBuffers();
            NativeMethods.EmptyWorkingSetOnly();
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
            if (nCode >= 0 && _isOpen && (Environment.TickCount64 - _openedAtTick) >= 80 && lParam != IntPtr.Zero)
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

        private void EnsureWindowCreated()
        {
            if (_hwnd != IntPtr.Zero) return;

            IntPtr hInstance = NativeMethods.GetModuleHandleW(null);
            if (!_classRegistered)
            {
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

            _hwnd = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_LAYERED,
                _className,
                "KerkenezConnect_TrayFlyout",
                NativeMethods.WS_POPUP,
                0, 0, 1, 1,
                _ownerHwnd,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);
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
            _fontTitle = NativeMethods.CreateFontW(-Px(13), 0, 0, 0, NativeMethods.FW_BOLD, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
            _fontBold = NativeMethods.CreateFontW(-Px(11.5), 0, 0, 0, NativeMethods.FW_BOLD, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
            _fontSemi = NativeMethods.CreateFontW(-Px(11.5), 0, 0, 0, NativeMethods.FW_SEMIBOLD, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
            _fontRegular = NativeMethods.CreateFontW(-Px(11.5), 0, 0, 0, NativeMethods.FW_NORMAL, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
            _fontSmall = NativeMethods.CreateFontW(-Px(10.5), 0, 0, 0, NativeMethods.FW_NORMAL, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
            _fontSmallBold = NativeMethods.CreateFontW(-Px(10.5), 0, 0, 0, NativeMethods.FW_BOLD, 0, 0, 0, 1, 0, 0, NativeMethods.CLEARTYPE_QUALITY, 0, "Segoe UI");
        }

        private void DisposeFonts()
        {
            DeleteFont(ref _fontTitle);
            DeleteFont(ref _fontBold);
            DeleteFont(ref _fontSemi);
            DeleteFont(ref _fontRegular);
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
            _rawStripBgra = null;
            _blurredStripBgra = null;
            _canvasPixels = null;
            _textPixels = null;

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
            if (_hAppIcon != IntPtr.Zero)
            {
                try { NativeMethods.DestroyIcon(_hAppIcon); } catch { }
                _hAppIcon = IntPtr.Zero;
                _appIconSize = 0;
            }
        }

        // ==================== Event Subscriptions ====================
        private void SubscribeEvents()
        {
            _daemon.NearbyShareManager.StateChanged += OnNearbyStateChanged;
            _daemon.PairingManager.DeviceUpdated += OnDeviceUpdated;
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Subscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
        }

        private void UnsubscribeEvents()
        {
            _daemon.NearbyShareManager.StateChanged -= OnNearbyStateChanged;
            _daemon.PairingManager.DeviceUpdated -= OnDeviceUpdated;
            EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Unsubscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
        }

        private void OnNearbyStateChanged(string _) => RequestRepaint();
        private void OnDeviceUpdated(TrustedDevice _) => RequestRepaint();
        private void OnDeviceConnected(DeviceConnectedEvent _) => RequestRepaint();
        private void OnDeviceDisconnected(DeviceDisconnectedEvent _) => RequestRepaint();
        private void OnBatteryChanged(BatteryStatusChangedEvent _) => RequestRepaint();

        private void RequestRepaint()
        {
            if (!_isOpen || _disposed) return;
            _postToDaemonThread(() =>
            {
                if (_isOpen && !_disposed)
                {
                    RenderAndPresent();
                }
            });
        }

        // ==================== Backdrop Capture & Fast Blur ====================
        private void CaptureBackdropStrip()
        {
            int margin = Px(LogicalOuterMargin);
            int maxCardH = Math.Min(Px(LogicalMaxCardHeight), Math.Max(200, _workArea.Bottom - _workArea.Top - margin * 2 - _shadowPad * 2));
            int maxTotalH = maxCardH + _shadowPad * 2;
            var maxBounds = CalculateFlyoutBounds(_anchorX, _anchorY, _totalW, maxTotalH, _workArea, Math.Max(0, margin - _shadowPad));

            _stripX = maxBounds.Left;
            _stripY = maxBounds.Top;
            _stripW = _totalW;
            _stripH = maxTotalH;

            _rawStripBgra = new int[_stripW * _stripH];
            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc != IntPtr.Zero)
            {
                IntPtr memDc = IntPtr.Zero;
                IntPtr bmp = IntPtr.Zero;
                IntPtr oldBmp = IntPtr.Zero;
                try
                {
                    memDc = NativeMethods.CreateCompatibleDC(screenDc);
                    var bi = CreateTopDownBmi(_stripW, _stripH);
                    bmp = NativeMethods.CreateDIBSection(memDc, ref bi, NativeMethods.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
                    if (bmp != IntPtr.Zero && bits != IntPtr.Zero)
                    {
                        oldBmp = NativeMethods.SelectObject(memDc, bmp);
                        NativeMethods.BitBlt(memDc, 0, 0, _stripW, _stripH, screenDc, _stripX, _stripY, NativeMethods.SRCCOPY);
                        NativeMethods.GdiFlush();
                        Marshal.Copy(bits, _rawStripBgra, 0, _rawStripBgra.Length);
                    }
                }
                catch { }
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

            _blurredStripBgra = BuildBlurredBackdrop(_rawStripBgra, _stripW, _stripH, Math.Max(5, (int)Math.Round(9 * _scale)));
        }

        private static int[] BuildBlurredBackdrop(int[] src, int w, int h, int radius)
        {
            if (w < 4 || h < 4) return (int[])src.Clone();

            // 1. Downsample 2x into float-free byte-range RGB arrays for fast cache-friendly blur
            int dw = Math.Max(2, w / 2);
            int dh = Math.Max(2, h / 2);
            int dLen = dw * dh;
            byte[] rA = new byte[dLen];
            byte[] gA = new byte[dLen];
            byte[] bA = new byte[dLen];
            byte[] rB = new byte[dLen];
            byte[] gB = new byte[dLen];
            byte[] bB = new byte[dLen];

            for (int y = 0; y < dh; y++)
            {
                int sy = Math.Min(h - 1, y * 2);
                int sy1 = Math.Min(h - 1, sy + 1);
                int dstRow = y * dw;
                for (int x = 0; x < dw; x++)
                {
                    int sx = Math.Min(w - 1, x * 2);
                    int sx1 = Math.Min(w - 1, sx + 1);
                    int c00 = src[sy * w + sx];
                    int c10 = src[sy * w + sx1];
                    int c01 = src[sy1 * w + sx];
                    int c11 = src[sy1 * w + sx1];

                    rA[dstRow + x] = (byte)((((c00 >> 16) & 0xFF) + ((c10 >> 16) & 0xFF) + ((c01 >> 16) & 0xFF) + ((c11 >> 16) & 0xFF)) >> 2);
                    gA[dstRow + x] = (byte)((((c00 >> 8) & 0xFF) + ((c10 >> 8) & 0xFF) + ((c01 >> 8) & 0xFF) + ((c11 >> 8) & 0xFF)) >> 2);
                    bA[dstRow + x] = (byte)(((c00 & 0xFF) + (c10 & 0xFF) + (c01 & 0xFF) + (c11 & 0xFF)) >> 2);
                }
            }

            // 2. 3-pass separable sliding-window box blur approximates Gaussian nicely
            int rDown = Math.Max(2, radius / 2);
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlurH(rA, gA, bA, rB, gB, bB, dw, dh, rDown);
                BoxBlurV(rB, gB, bB, rA, gA, bA, dw, dh, rDown);
            }

            // 3. Bilinear upsample + subtle frosted micro-grain (±2 luma)
            int[] dst = new int[w * h];
            for (int y = 0; y < h; y++)
            {
                double fy = (y + 0.5) * 0.5 - 0.5;
                int y0 = Math.Clamp((int)Math.Floor(fy), 0, dh - 1);
                int y1 = Math.Min(dh - 1, y0 + 1);
                double wy = Math.Clamp(fy - y0, 0.0, 1.0);
                double iwy = 1.0 - wy;
                int row0 = y0 * dw;
                int row1 = y1 * dw;
                int dstRow = y * w;

                for (int x = 0; x < w; x++)
                {
                    double fx = (x + 0.5) * 0.5 - 0.5;
                    int x0 = Math.Clamp((int)Math.Floor(fx), 0, dw - 1);
                    int x1 = Math.Min(dw - 1, x0 + 1);
                    double wx = Math.Clamp(fx - x0, 0.0, 1.0);
                    double iwx = 1.0 - wx;

                    double w00 = iwx * iwy;
                    double w10 = wx * iwy;
                    double w01 = iwx * wy;
                    double w11 = wx * wy;

                    int i00 = row0 + x0;
                    int i10 = row0 + x1;
                    int i01 = row1 + x0;
                    int i11 = row1 + x1;

                    // Deterministic hash noise in [-2, +2] for subtle Acrylic grain
                    int n = (int)(((uint)(x * 374761393 + y * 668265263) ^ 0x5BD1E995u) >> 29) - 3;
                    n = Math.Clamp(n, -2, 2);

                    int rr = Math.Clamp((int)(rA[i00] * w00 + rA[i10] * w10 + rA[i01] * w01 + rA[i11] * w11) + n, 0, 255);
                    int gg = Math.Clamp((int)(gA[i00] * w00 + gA[i10] * w10 + gA[i01] * w01 + gA[i11] * w11) + n, 0, 255);
                    int bb = Math.Clamp((int)(bA[i00] * w00 + bA[i10] * w10 + bA[i01] * w01 + bA[i11] * w11) + n, 0, 255);
                    dst[dstRow + x] = (0xFF << 24) | (rr << 16) | (gg << 8) | bb;
                }
            }

            return dst;
        }

        private static void BoxBlurH(byte[] rIn, byte[] gIn, byte[] bIn, byte[] rOut, byte[] gOut, byte[] bOut, int w, int h, int radius)
        {
            int window = radius * 2 + 1;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                int rSum = 0, gSum = 0, bSum = 0;
                for (int i = -radius; i <= radius; i++)
                {
                    int idx = row + Math.Clamp(i, 0, w - 1);
                    rSum += rIn[idx];
                    gSum += gIn[idx];
                    bSum += bIn[idx];
                }
                for (int x = 0; x < w; x++)
                {
                    rOut[row + x] = (byte)(rSum / window);
                    gOut[row + x] = (byte)(gSum / window);
                    bOut[row + x] = (byte)(bSum / window);

                    int remIdx = row + Math.Clamp(x - radius, 0, w - 1);
                    int addIdx = row + Math.Clamp(x + radius + 1, 0, w - 1);
                    rSum += rIn[addIdx] - rIn[remIdx];
                    gSum += gIn[addIdx] - gIn[remIdx];
                    bSum += bIn[addIdx] - bIn[remIdx];
                }
            }
        }

        private static void BoxBlurV(byte[] rIn, byte[] gIn, byte[] bIn, byte[] rOut, byte[] gOut, byte[] bOut, int w, int h, int radius)
        {
            int window = radius * 2 + 1;
            for (int x = 0; x < w; x++)
            {
                int rSum = 0, gSum = 0, bSum = 0;
                for (int i = -radius; i <= radius; i++)
                {
                    int idx = Math.Clamp(i, 0, h - 1) * w + x;
                    rSum += rIn[idx];
                    gSum += gIn[idx];
                    bSum += bIn[idx];
                }
                for (int y = 0; y < h; y++)
                {
                    int outIdx = y * w + x;
                    rOut[outIdx] = (byte)(rSum / window);
                    gOut[outIdx] = (byte)(gSum / window);
                    bOut[outIdx] = (byte)(bSum / window);

                    int remIdx = Math.Clamp(y - radius, 0, h - 1) * w + x;
                    int addIdx = Math.Clamp(y + radius + 1, 0, h - 1) * w + x;
                    rSum += rIn[addIdx] - rIn[remIdx];
                    gSum += gIn[addIdx] - gIn[remIdx];
                    bSum += bIn[addIdx] - bIn[remIdx];
                }
            }
        }

        // ==================== Layout & Rendering ====================
        private void RenderAndPresent()
        {
            if (!_isOpen || _hwnd == IntPtr.Zero || _blurredStripBgra == null || _rawStripBgra == null) return;

            var settings = _daemon.ConfigService.Settings;
            bool sysLight = NativeMethods.IsSystemLightTheme();
            bool isDark = ResolveIsDarkTheme(settings.TrayFlyoutTheme, sysLight);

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
            int minDevViewportH = Px(LogicalDeviceListMinHeight);
            int maxDevViewportH = Px(LogicalDeviceListMaxHeight);
            int nearbySectionH = Px(LogicalNearbySectionHeight);
            int footerH = Px(LogicalFooterHeight);

            // Compute scrollable device list content height
            int devContentH = 0;
            if (pairedDevices.Count == 0)
            {
                devContentH = Px(52);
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

            int devViewportH = ComputeDeviceViewportHeight(devContentH, minDevViewportH, maxDevViewportH);
            _maxScroll = Math.Max(0, devContentH - devViewportH);
            _scrollOffset = Math.Clamp(_scrollOffset, 0, _maxScroll);

            int padTop = Px(10);
            int padMid = Px(10);
            int desiredCardH = headerH + Px(1) + padTop + devViewportH + padMid + nearbySectionH + Px(8) + Px(1) + footerH;
            int maxCardH = Math.Max(200, _stripH - _shadowPad * 2);
            int cardH = Math.Clamp(desiredCardH, 160, maxCardH);
            int totalH = cardH + _shadowPad * 2;

            int margin = Px(LogicalOuterMargin);
            var bounds = CalculateFlyoutBounds(_anchorX, _anchorY, _totalW, totalH, _workArea, Math.Max(0, margin - _shadowPad));
            _visibleCardRect = new NativeMethods.RECT
            {
                Left = bounds.Left + _shadowPad,
                Top = bounds.Top + _shadowPad,
                Right = bounds.Left + _shadowPad + _cardW,
                Bottom = bounds.Top + _shadowPad + cardH
            };

            EnsureCanvasBuffer(_totalW, totalH);
            var pixels = _canvasPixels!;
            Array.Clear(pixels, 0, pixels.Length);

            int sliceOffsetY = Math.Clamp(bounds.Top - _stripY, 0, Math.Max(0, _stripH - totalH));
            double bgLum = ComputeRegionLuminance(_rawStripBgra, _stripW, _shadowPad, sliceOffsetY + _shadowPad, _cardW, cardH);
            byte tintAlpha = ComputeAdaptiveTintAlpha(isDark, bgLum);
            var pal = new Palette(isDark, tintAlpha);

            int cardX = _shadowPad;
            int cardY = _shadowPad;
            int cardRadius = Px(12);

            // 1. Soft outer drop shadow
            DrawSoftShadow(pixels, _totalW, totalH, cardX, cardY, _cardW, cardH, cardRadius, isDark ? 88 : 54);

            // 2. Frosted glass card backdrop + adaptive tint overlay
            DrawFrostedCard(pixels, _totalW, totalH, _blurredStripBgra, _stripW, sliceOffsetY, cardX, cardY, _cardW, cardH, cardRadius, pal);

            // 3. Top hairline highlight + outer rim border
            StrokeRoundedRect(pixels, _totalW, totalH, cardX, cardY, _cardW, cardH, cardRadius, BorderStroke, pal.RimColor);

            _hitBoxes.Clear();
            int curY = cardY;
            int innerW = _cardW - padX * 2;

            // ==================== Header ====================
            {
                int connectedCount = activeSessions.Count(s => s.IsPaired);
                string subtitle = connectedCount > 0
                    ? $"{connectedCount} connected"
                    : (pairedDevices.Count > 0 ? $"{pairedDevices.Count} paired • Offline" : "Listening");

                int openBtnW = Px(48);
                int pillH = Px(25);
                int btnY = curY + (headerH - pillH) / 2;
                int openX = cardX + _cardW - padX - openBtnW;

                // Title clickable area (opens app)
                int titleAreaW = openX - (cardX + padX) - Px(6);
                _hitBoxes.Add(new HitBox(cardX + padX, curY + Px(4), titleAreaW, headerH - Px(8), HitAction.OpenApp, key: "hdr_open"));

                // App icon from embedded app.ico
                int iconSize = Px(24);
                int iconY = curY + (headerH - iconSize) / 2;
                EnsureAppIcon(iconSize);
                DrawAppIcon(pixels, _totalW, totalH, cardX + padX, iconY, iconSize);

                int textX = cardX + padX + iconSize + Px(8);
                int textW = Math.Max(40, titleAreaW - iconSize - Px(8));
                DrawText(pixels, _totalW, totalH, "Kerkenez Connect", _fontTitle, pal.TextPrimary,
                    textX, curY + Px(6), textW, Px(19), NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);
                DrawText(pixels, _totalW, totalH, subtitle, _fontSmall, connectedCount > 0 ? pal.Success : pal.TextMuted,
                    textX, curY + Px(24), textW, Px(16), NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);

                // Open App button
                DrawPillButton(pixels, _totalW, totalH, openX, btnY, openBtnW, pillH, "Open", "btn_open", HitAction.OpenApp, pal, isActive: true, font: _fontSmallBold);

                curY += headerH;
                FillRect(pixels, _totalW, totalH, cardX + padX, curY, innerW, Px(1), pal.Divider);
                curY += Px(1) + padTop;
            }

            // ==================== Scrollable Paired Devices List ====================
            _deviceViewportHeight = devViewportH;
            {
                bool showScroll = _maxScroll > 0;
                int scrollBarW = showScroll ? Px(6) : 0;
                int itemW = innerW - (showScroll ? scrollBarW + Px(4) : 0);
                int clipX = cardX + padX;
                int clipY = curY;
                int clipW = innerW;
                int clipH = devViewportH;

                if (pairedDevices.Count == 0)
                {
                    FillRoundedRect(pixels, _totalW, totalH, clipX, curY, itemW, Px(52), Px(8), pal.CardBg, clipX, clipY, clipW, clipH);
                    StrokeRoundedRect(pixels, _totalW, totalH, clipX, curY, itemW, Px(52), Px(8), BorderStroke, pal.CardBorder);
                    DrawText(pixels, _totalW, totalH, "No paired devices yet", _fontSemi, pal.TextSecondary,
                        clipX + Px(12), curY + Px(10), itemW - Px(24), Px(18), NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_NOPREFIX);
                    DrawText(pixels, _totalW, totalH, "Click Open to discover and pair your phone", _fontSmall, pal.TextMuted,
                        clipX + Px(12), curY + Px(28), itemW - Px(24), Px(16), NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_NOPREFIX);
                }
                else
                {
                    int rowTop = curY - _scrollOffset;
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

                            FillRoundedRect(pixels, _totalW, totalH, clipX, rowTop, itemW, fullH, Px(8), bgColor, clipX, clipY, clipW, clipH);
                            StrokeRoundedRect(pixels, _totalW, totalH, clipX, rowTop, itemW, fullH, Px(8), BorderStroke, pal.CardBorder, clipX, clipY, clipW, clipH);

                            // Header hit box clipped to viewport
                            AddClippedHitBox(clipX, rowTop, itemW, devRowH, clipX, clipY, clipW, clipH, HitAction.ToggleDevice, dev.DeviceId, hdrKey);

                            // Status dot
                            int dotX = clipX + Px(12);
                            int dotY = rowTop + devRowH / 2;
                            DrawFilledCircle(pixels, _totalW, totalH, dotX, dotY, Px(3.5), isConnected ? pal.Success : pal.TextMuted, clipX, clipY, clipW, clipH);

                            // Device vector icon
                            DrawDeviceGlyph(pixels, _totalW, totalH, clipX + Px(28), rowTop + devRowH / 2, dev.DeviceType, pal.TextSecondary, clipX, clipY, clipW, clipH);

                            // Chevron
                            int chevX = clipX + itemW - Px(14);
                            DrawChevron(pixels, _totalW, totalH, chevX, rowTop + devRowH / 2, isExpanded, pal.TextMuted, clipX, clipY, clipW, clipH);

                            // Name & status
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

                            DrawText(pixels, _totalW, totalH, dev.DeviceName, _fontSemi, pal.TextPrimary,
                                textLeft, rowTop + Px(9), nameW, Px(18),
                                NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX,
                                clipX, clipY, clipW, clipH);

                            string subLine = isConnected ? "Connected" : "Tap for options";
                            DrawText(pixels, _totalW, totalH, subLine, _fontSmall, isConnected ? pal.Success : pal.TextMuted,
                                textLeft, rowTop + Px(26), nameW, Px(15),
                                NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX,
                                clipX, clipY, clipW, clipH);

                            DrawText(pixels, _totalW, totalH, statusText, _fontSmallBold, isConnected ? pal.TextSecondary : pal.TextMuted,
                                rightEdge - statusW, rowTop + (devRowH - Px(16)) / 2, statusW, Px(16),
                                NativeMethods.DT_RIGHT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_NOPREFIX,
                                clipX, clipY, clipW, clipH);

                            // Expanded per-device control drawer (no clipboard button)
                            if (isExpanded)
                            {
                                int drawerY = rowTop + devRowH;
                                FillRect(pixels, _totalW, totalH, clipX + Px(10), drawerY, itemW - Px(20), Px(1), pal.Divider, clipX, clipY, clipW, clipH);

                                int btnPad = Px(8);
                                int btnGap = Px(5);
                                int cols = 3;
                                int bw = (itemW - btnPad * 2 - btnGap * (cols - 1)) / cols;
                                int bh = Px(26);
                                int r1Y = drawerY + Px(8);
                                int r2Y = r1Y + bh + Px(6);

                                bool justPinged = string.Equals(_pingedDeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase);
                                string pingLabel = justPinged ? "Pinged!" : "Send Ping";
                                DrawDeviceDrawerButton(pixels, _totalW, totalH, clipX + btnPad, r1Y, bw, bh, pingLabel, $"dp:{dev.DeviceId}", HitAction.DevicePing, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: justPinged, enabled: isConnected);
                                DrawDeviceDrawerButton(pixels, _totalW, totalH, clipX + btnPad + (bw + btnGap), r1Y, bw, bh, "Messages", $"ds:{dev.DeviceId}", HitAction.DeviceSms, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: false, enabled: true);
                                DrawDeviceDrawerButton(pixels, _totalW, totalH, clipX + btnPad + (bw + btnGap) * 2, r1Y, bw, bh, "Alerts", $"dn:{dev.DeviceId}", HitAction.DeviceNotifsView, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: false, enabled: true);

                                string notifLbl = dev.EnableNotifications ? "Notifs: On" : "Notifs: Off";
                                string quietLbl = dev.QuietNotifications ? "Quiet: On" : "Quiet: Off";
                                DrawDeviceDrawerButton(pixels, _totalW, totalH, clipX + btnPad, r2Y, bw, bh, notifLbl, $"dtn:{dev.DeviceId}", HitAction.DeviceToggleNotifs, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: dev.EnableNotifications, enabled: true);
                                DrawDeviceDrawerButton(pixels, _totalW, totalH, clipX + btnPad + (bw + btnGap), r2Y, bw, bh, quietLbl, $"dtq:{dev.DeviceId}", HitAction.DeviceToggleQuiet, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: dev.QuietNotifications, enabled: true);
                                DrawDeviceDrawerButton(pixels, _totalW, totalH, clipX + btnPad + (bw + btnGap) * 2, r2Y, bw, bh, "Settings", $"dset:{dev.DeviceId}", HitAction.DeviceSettings, dev.DeviceId, clipX, clipY, clipW, clipH, pal, isActive: false, enabled: true);
                            }
                        }

                        rowTop += fullH + devGap;
                    }

                    // Thin rounded scrollbar thumb when overflowing
                    if (showScroll && devContentH > 0)
                    {
                        int trackX = clipX + innerW - scrollBarW + Px(1);
                        int trackW = Math.Max(3, Px(3));
                        FillRoundedRect(pixels, _totalW, totalH, trackX, clipY, trackW, clipH, trackW / 2.0, pal.ScrollTrack);
                        int thumbH = Math.Max(Px(22), (int)Math.Round(clipH * (clipH / (double)devContentH)));
                        int thumbY = clipY + (int)Math.Round((clipH - thumbH) * (_scrollOffset / (double)_maxScroll));
                        FillRoundedRect(pixels, _totalW, totalH, trackX, thumbY, trackW, thumbH, trackW / 2.0, pal.ScrollThumb);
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

                DrawProviderTile(pixels, _totalW, totalH, cardX + padX, tileY, tileW, tileH, "quickshare", "Quick Share", qs, pal);
                DrawProviderTile(pixels, _totalW, totalH, cardX + padX + tileW + tileGap, tileY, tileW, tileH, "localsend", "LocalSend", ls, pal);

                curY += nearbySectionH;
            }

            // ==================== Footer ====================
            {
                curY += Px(8);
                FillRect(pixels, _totalW, totalH, cardX + padX, curY, innerW, Px(1), pal.Divider);
                curY += Px(1);

                int pillH = Px(28);
                int btnY = curY + (footerH - pillH) / 2;

                // Left: Settings button
                int settingsW = Px(66);
                DrawPillButton(pixels, _totalW, totalH, cardX + padX, btnY, settingsW, pillH, "Settings", "btn_settings", HitAction.OpenSettings, pal, isActive: false, font: _fontSmallBold);

                // Bottom-right: Exit X button
                int closeW = Px(28);
                int closeX = cardX + _cardW - padX - closeW;
                bool closeHover = string.Equals(_hoveredKey, "btn_exit", StringComparison.Ordinal);
                FillRoundedRect(pixels, _totalW, totalH, closeX, btnY, closeW, pillH, Px(7), closeHover ? pal.DangerHoverBg : pal.PillBg);
                StrokeRoundedRect(pixels, _totalW, totalH, closeX, btnY, closeW, pillH, Px(7), BorderStroke, closeHover ? pal.DangerHoverBg : pal.PillBorder);
                DrawCloseIcon(pixels, _totalW, totalH, closeX + closeW / 2, btnY + pillH / 2, Px(4), closeHover ? PackArgb(255, 255, 255, 255) : pal.DangerText);
                _hitBoxes.Add(new HitBox(closeX, btnY, closeW, pillH, HitAction.ExitDaemon, key: "btn_exit"));

                // Immediately left of X: Notifications toggle button
                bool notifsOn = settings.EnableNotificationMirroring && settings.SendDesktopNotifications && settings.EnableTrayNotifications;
                int notifW = Px(106);
                int notifX = closeX - Px(6) - notifW;
                bool notifHover = string.Equals(_hoveredKey, "btn_notifs", StringComparison.Ordinal);
                int notifBg = notifsOn
                    ? (notifHover ? pal.Accent : pal.AccentSoft)
                    : (notifHover ? pal.PillHoverBg : pal.PillBg);
                int notifBorder = notifsOn ? pal.AccentBorder : pal.PillBorder;
                int notifFg = notifsOn
                    ? (notifHover ? PackArgb(255, 255, 255, 255) : pal.AccentText)
                    : pal.TextSecondary;

                FillRoundedRect(pixels, _totalW, totalH, notifX, btnY, notifW, pillH, Px(7), notifBg);
                StrokeRoundedRect(pixels, _totalW, totalH, notifX, btnY, notifW, pillH, Px(7), BorderStroke, notifBorder);
                DrawBellIcon(pixels, _totalW, totalH, notifX + Px(14), btnY + pillH / 2, !notifsOn, notifFg);
                DrawText(pixels, _totalW, totalH, notifsOn ? "Notifs: On" : "Notifs: Off", _fontSmallBold, notifFg,
                    notifX + Px(24), btnY + (pillH - Px(16)) / 2, notifW - Px(30), Px(16),
                    NativeMethods.DT_CENTER | NativeMethods.DT_SINGLELINE | NativeMethods.DT_NOPREFIX);
                _hitBoxes.Add(new HitBox(notifX, btnY, notifW, pillH, HitAction.ToggleGlobalNotifs, key: "btn_notifs"));
            }

            // Copy premultiplied BGRA pixel buffer to DIB and push via UpdateLayeredWindow
            Marshal.Copy(pixels, 0, _canvasBits, pixels.Length);
            NativeMethods.GdiFlush();

            var dstPt = new NativeMethods.POINT { X = bounds.Left, Y = bounds.Top };
            var size = new NativeMethods.SIZE { cx = _totalW, cy = totalH };
            var srcPt = new NativeMethods.POINT { X = 0, Y = 0 };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA
            };

            NativeMethods.UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref dstPt, ref size, _canvasDc, ref srcPt, 0, ref blend, NativeMethods.ULW_ALPHA);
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

            int border = isAlways ? pal.AccentBorder : is10Min ? PackArgb(110, 34, 197, 94) : pal.CardBorder;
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

            // Title & mode subtitle
            DrawText(pixels, bufW, bufH, displayName, _fontBold, titleFg,
                x + Px(10), y + Px(8), w - Px(34), Px(18), NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);
            DrawText(pixels, bufW, bufH, modeLabel, _fontSmall, subFg,
                x + Px(10), y + Px(27), w - Px(20), Px(15), NativeMethods.DT_LEFT | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);

            // 3-dot mode indicator (•◦◦ / ••◦ / •••)
            int dotY = y + h - Px(9);
            int dotR = Math.Max(2, Px(2.3));
            int dotStep = Px(8);
            int dotStartX = x + Px(12);
            int dotOnColor = isAlways ? (hoverTile ? PackArgb(255, 255, 255, 255) : pal.Accent) : is10Min ? pal.Success : pal.TextMuted;
            int dotOffColor = isAlways && hoverTile ? PackArgb(100, 255, 255, 255) : pal.CardBorder;
            for (int d = 0; d < 3; d++)
            {
                DrawFilledCircle(pixels, bufW, bufH, dotStartX + d * dotStep, dotY, dotR, d < activeDots ? dotOnColor : dotOffColor);
            }

            // Tiny top-right ↗ arrow button to open Quick Share tab
            int arrowSize = Px(20);
            int arrowX = x + w - arrowSize - Px(4);
            int arrowY = y + Px(4);
            if (hoverOpen)
            {
                FillRoundedRect(pixels, bufW, bufH, arrowX, arrowY, arrowSize, arrowSize, Px(5), pal.PillHoverBg);
            }
            DrawOpenArrowIcon(pixels, bufW, bufH, arrowX + arrowSize / 2, arrowY + arrowSize / 2, Px(3.5), hoverOpen ? pal.TextPrimary : subFg);

            // Register arrow hitbox before full tile so arrow wins hit-testing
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
                x + Px(4), y + (h - Px(16)) / 2, w - Px(8), Px(16),
                NativeMethods.DT_CENTER | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX);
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
                ? PackArgb(pal.IsDark ? (byte)20 : (byte)85, pal.IsDark ? (byte)255 : (byte)255, pal.IsDark ? (byte)255 : (byte)255, pal.IsDark ? (byte)255 : (byte)255)
                : isActive ? (hover ? pal.Accent : pal.AccentSoft) : (hover ? pal.PillHoverBg : pal.PillBg);
            int border = isActive && enabled ? pal.AccentBorder : pal.PillBorder;
            int fg = !enabled ? pal.TextMuted : (isActive ? (hover ? PackArgb(255, 255, 255, 255) : pal.AccentText) : pal.TextPrimary);

            FillRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(6), bg, clipX, clipY, clipW, clipH);
            StrokeRoundedRect(pixels, bufW, bufH, x, y, w, h, Px(6), BorderStroke, border, clipX, clipY, clipW, clipH);
            DrawText(pixels, bufW, bufH, text, _fontSmallBold, fg,
                x + Px(2), y + (h - Px(15)) / 2, w - Px(4), Px(15),
                NativeMethods.DT_CENTER | NativeMethods.DT_SINGLELINE | NativeMethods.DT_END_ELLIPSIS | NativeMethods.DT_NOPREFIX,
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
            if (msg == NativeMethods.WM_ACTIVATE)
            {
                int state = (int)(wParam.ToInt64() & 0xFFFF);
                if (state == NativeMethods.WA_INACTIVE && !_isShowing && _isOpen && lParam != _hwnd)
                {
                    Close();
                }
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
                if (wParam.ToInt64() == TIMER_TICK && _isOpen)
                {
                    bool hasActiveTimer = _daemon.NearbyShareManager.GetProviderStatuses()
                        .Any(p => p.IsRunning && p.ExpiresAtUnixMs.HasValue);
                    bool pingExpired = _pingedDeviceId != null && Environment.TickCount64 >= _pingedUntilTick;
                    if (hasActiveTimer || pingExpired)
                    {
                        RenderAndPresent();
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
                    NativeMethods.TrackMouseEvent(ref tme);
                    _trackingMouseLeave = true;
                }

                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                var hit = HitTest(mx, my);
                string? newHover = hit?.Key;
                if (!string.Equals(newHover, _hoveredKey, StringComparison.Ordinal))
                {
                    _hoveredKey = newHover;
                    RenderAndPresent();
                }
                return IntPtr.Zero;
            }

            if (msg == NativeMethods.WM_MOUSELEAVE)
            {
                _trackingMouseLeave = false;
                if (_hoveredKey != null)
                {
                    _hoveredKey = null;
                    RenderAndPresent();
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
                        RenderAndPresent();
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
                if (hit.HasValue && hit.Value.Action is HitAction.CycleProvider or HitAction.OpenQuickShare)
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
                    RenderAndPresent();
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
                        RenderAndPresent();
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
                    RenderAndPresent();
                    break;

                case HitAction.DeviceToggleQuiet:
                    _daemon.PairingManager.UpdateDeviceSettings(hit.Id, d => d.QuietNotifications = !d.QuietNotifications);
                    _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                    RenderAndPresent();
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
                    RenderAndPresent();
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

        // ==================== Pixel & Vector Primitives ====================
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

            int nw = Math.Max(w, _textW);
            int nh = Math.Max(h, _textH);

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
            int x, int y, int w, int h, uint format,
            int clipX = 0, int clipY = 0, int clipW = -1, int clipH = -1)
        {
            if (string.IsNullOrEmpty(text) || w <= 0 || h <= 0 || font == IntPtr.Zero) return;
            if (clipW < 0) { clipX = 0; clipY = 0; clipW = dstW; clipH = dstH; }

            int cx0 = Math.Max(0, clipX);
            int cy0 = Math.Max(0, clipY);
            int cx1 = Math.Min(dstW, clipX + clipW);
            int cy1 = Math.Min(dstH, clipY + clipH);

            int x0 = Math.Max(cx0, x);
            int y0 = Math.Max(cy0, y);
            int x1 = Math.Min(cx1, x + w);
            int y1 = Math.Min(cy1, y + h);
            if (x1 <= x0 || y1 <= y0) return;

            EnsureTextScratch(w, h);

            // Copy already-composited card background into scratch buffer so ClearType renders
            // razor-sharp native subpixel glyphs against the exact frosted surface behind the text.
            for (int py = y0; py < y1; py++)
            {
                int srcOff = py * dstW + x0;
                int dstOff = (py - y) * _textW + (x0 - x);
                Array.Copy(dst, srcOff, _textPixels!, dstOff, x1 - x0);
            }
            Marshal.Copy(_textPixels!, 0, _textBits, h * _textW);

            byte cr = (byte)((argbColor >> 16) & 0xFF);
            byte cg = (byte)((argbColor >> 8) & 0xFF);
            byte cb = (byte)(argbColor & 0xFF);

            var rect = new NativeMethods.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            IntPtr oldFont = NativeMethods.SelectObject(_textDc, font);
            NativeMethods.SetBkMode(_textDc, NativeMethods.TRANSPARENT);
            NativeMethods.SetTextColor(_textDc, NativeMethods.RGB(cr, cg, cb));
            NativeMethods.DrawTextW(_textDc, text, -1, ref rect, format);
            NativeMethods.SelectObject(_textDc, oldFont);
            NativeMethods.GdiFlush();

            Marshal.Copy(_textBits, _textPixels!, 0, h * _textW);

            // Copy ClearType pixels back while preserving each destination pixel's original alpha
            for (int py = y0; py < y1; py++)
            {
                int srcRow = (py - y) * _textW;
                int dstRow = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    int orig = dst[dstRow + px];
                    int dstA = (orig >> 24) & 0xFF;
                    if (dstA == 0) continue;
                    int rgb = _textPixels![srcRow + (px - x)] & 0x00FFFFFF;
                    if (dstA == 255)
                    {
                        dst[dstRow + px] = unchecked((int)0xFF000000) | rgb;
                    }
                    else
                    {
                        int rr = (((rgb >> 16) & 0xFF) * dstA) / 255;
                        int gg = (((rgb >> 8) & 0xFF) * dstA) / 255;
                        int bb = ((rgb & 0xFF) * dstA) / 255;
                        dst[dstRow + px] = (dstA << 24) | (rr << 16) | (gg << 8) | bb;
                    }
                }
            }
        }

        private static void DrawSoftShadow(int[] dst, int dstW, int dstH, int cx, int cy, int cw, int ch, int radius, int maxAlpha)
        {
            int pad = cx;
            for (int y = 0; y < dstH; y++)
            {
                int row = y * dstW;
                for (int x = 0; x < dstW; x++)
                {
                    double d = SignedDistRoundedRect(x + 0.5, y + 0.5, cx, cy + 2, cw, ch, radius);
                    if (d <= 0 || d >= pad) continue;
                    double t = 1.0 - d / pad;
                    int a = (int)Math.Round(t * t * maxAlpha);
                    if (a <= 0) continue;
                    dst[row + x] = a << 24;
                }
            }
        }

        private static void DrawFrostedCard(
            int[] dst, int dstW, int dstH,
            int[] blurredStrip, int stripW, int sliceOffsetY,
            int cx, int cy, int cw, int ch, int radius, Palette pal)
        {
            double ta = pal.TintA / 255.0;
            double ita = 1.0 - ta;
            double tr = pal.TintR * ta;
            double tg = pal.TintG * ta;
            double tb = pal.TintB * ta;

            for (int y = cy - 1; y <= cy + ch; y++)
            {
                if (y < 0 || y >= dstH) continue;
                int row = y * dstW;
                int sRow = Math.Clamp(y + sliceOffsetY, 0, blurredStrip.Length / stripW - 1) * stripW;
                for (int x = cx - 1; x <= cx + cw; x++)
                {
                    if (x < 0 || x >= dstW) continue;
                    double d = SignedDistRoundedRect(x + 0.5, y + 0.5, cx, cy, cw, ch, radius);
                    double cov = Math.Clamp(0.5 - d, 0.0, 1.0);
                    if (cov <= 0) continue;

                    int bc = blurredStrip[sRow + Math.Clamp(x, 0, stripW - 1)];
                    byte br = (byte)((bc >> 16) & 0xFF);
                    byte bg = (byte)((bc >> 8) & 0xFF);
                    byte bb = (byte)(bc & 0xFF);

                    byte fr = (byte)Math.Clamp((int)Math.Round(br * ita + tr), 0, 255);
                    byte fg = (byte)Math.Clamp((int)Math.Round(bg * ita + tg), 0, 255);
                    byte fb = (byte)Math.Clamp((int)Math.Round(bb * ita + tb), 0, 255);
                    byte fa = (byte)Math.Clamp((int)Math.Round(cov * 255.0), 0, 255);

                    BlendPixelOver(dst, row + x, fa, fr, fg, fb);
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

        // ==================== Vector Icons & App Icon ====================
        private void EnsureAppIcon(int size)
        {
            if (_hAppIcon != IntPtr.Zero && _appIconSize == size) return;
            if (_hAppIcon != IntPtr.Zero)
            {
                try { NativeMethods.DestroyIcon(_hAppIcon); } catch { }
                _hAppIcon = IntPtr.Zero;
            }
            _appIconSize = size;
            _hAppIcon = NativeMethods.LoadAppIconHandle(size);
        }

        private void DrawAppIcon(int[] dst, int dstW, int dstH, int x, int y, int size)
        {
            if (_hAppIcon == IntPtr.Zero || size <= 0) return;

            int x0 = Math.Max(0, x);
            int y0 = Math.Max(0, y);
            int x1 = Math.Min(dstW, x + size);
            int y1 = Math.Min(dstH, y + size);
            if (x1 <= x0 || y1 <= y0) return;

            EnsureTextScratch(size, size);

            for (int py = y0; py < y1; py++)
            {
                int srcOff = py * dstW + x0;
                int dstOff = (py - y) * _textW + (x0 - x);
                Array.Copy(dst, srcOff, _textPixels!, dstOff, x1 - x0);
            }
            Marshal.Copy(_textPixels!, 0, _textBits, size * _textW);

            NativeMethods.DrawIconEx(_textDc, 0, 0, _hAppIcon, size, size, 0, IntPtr.Zero, NativeMethods.DI_NORMAL);
            NativeMethods.GdiFlush();

            Marshal.Copy(_textBits, _textPixels!, 0, size * _textW);

            for (int py = y0; py < y1; py++)
            {
                int srcRow = (py - y) * _textW;
                int dstRow = py * dstW;
                for (int px = x0; px < x1; px++)
                {
                    int orig = dst[dstRow + px];
                    int dstA = (orig >> 24) & 0xFF;
                    if (dstA == 0) continue;
                    int rgb = _textPixels![srcRow + (px - x)] & 0x00FFFFFF;
                    if (dstA == 255)
                    {
                        dst[dstRow + px] = unchecked((int)0xFF000000) | rgb;
                    }
                    else
                    {
                        int rr = (((rgb >> 16) & 0xFF) * dstA) / 255;
                        int gg = (((rgb >> 8) & 0xFF) * dstA) / 255;
                        int bb = ((rgb & 0xFF) * dstA) / 255;
                        dst[dstRow + px] = (dstA << 24) | (rr << 16) | (gg << 8) | bb;
                    }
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
            if (_hwnd != IntPtr.Zero)
            {
                try { NativeMethods.DestroyWindow(_hwnd); } catch { }
                _hwnd = IntPtr.Zero;
            }
        }
    }
}
