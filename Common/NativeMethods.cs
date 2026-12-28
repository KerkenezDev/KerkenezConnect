using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;

namespace KerkenezConnect.Common
{
    public static class NativeMethods
    {
        public const int WM_CLIPBOARDUPDATE = 0x031D;
        public const int WM_SETREDRAW = 0x000B;
        public const uint CF_UNICODETEXT = 13;
        public const uint GMEM_MOVEABLE = 0x0002;
        public const uint GMEM_ZEROINIT = 0x0040;

        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;

        public static readonly IntPtr HWND_MESSAGE = new(-3);
        public static readonly uint WM_SHOW_KERKENEZ_CONNECT = RegisterWindowMessage("KerkenezConnect_ShowUI_Message");
        public static readonly uint WM_SEND_TO_DEVICE = RegisterWindowMessage("KerkenezConnect_SendToDevice_Message");
        public static readonly IntPtr HWND_BROADCAST = (IntPtr)0xffff;

        private static readonly uint _cfExcludeFromMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        private static readonly uint _cfCanIncludeInHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern uint RegisterClipboardFormat(string lpszFormat);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint Flags);

        public const uint QUOTA_LIMITS_HARDWS_MIN_DISABLE = 0x00000002;
        public const uint QUOTA_LIMITS_HARDWS_MAX_DISABLE = 0x00000008;

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool K32EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint processAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        /// <summary>
        /// Zero-allocation working set flush that moves idle pages to standby without forcing a full blocking GC.
        /// </summary>
        public static void EmptyWorkingSetOnly()
        {
            try
            {
                IntPtr hProcess = OpenProcess(0x1F0FFF, false, Environment.ProcessId);
                if (hProcess != IntPtr.Zero)
                {
                    try
                    {
                        EmptyWorkingSet(hProcess);
                        SetProcessWorkingSetSize(hProcess, new IntPtr(-1), new IntPtr(-1));
                    }
                    finally
                    {
                        CloseHandle(hProcess);
                    }
                }
                else
                {
                    IntPtr hProc = GetCurrentProcess();
                    EmptyWorkingSet(hProc);
                    SetProcessWorkingSetSize(hProc, new IntPtr(-1), new IntPtr(-1));
                }
            }
            catch { }
        }

        /// <summary>
        /// Flushes unused pages from the process working set, keeping the private memory footprint minimal.
        /// </summary>
        public static void TrimWorkingSet(bool compactHeap = true)
        {
            try
            {
                if (compactHeap)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }

                EmptyWorkingSetOnly();
            }
            catch
            {
                // Best effort on memory trimming
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        public static bool TryGetHostBatteryStatus(out int percent, out bool isCharging)
        {
            percent = -1;
            isCharging = false;
            try
            {
                if (GetSystemPowerStatus(out var status))
                {
                    // BatteryFlag == 128 means no system battery; BatteryLifePercent == 255 means unknown
                    if (status.BatteryFlag != 128 && status.BatteryLifePercent <= 100)
                    {
                        percent = status.BatteryLifePercent;
                        isCharging = status.ACLineStatus == 1 || (status.BatteryFlag & 8) != 0;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AddClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern UIntPtr GlobalSize(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GlobalFree(IntPtr hMem);

        /// <summary>
        /// Zero-thread-spawn, native Win32 clipboard Unicode text reader.
        /// Avoids System.Windows.Forms.Clipboard, OLE initialization, and STA thread creation.
        /// </summary>
        public static string? TryGetClipboardText(bool sharePasswords = true, int maxSizeMB = 50)
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                return null;

            long maxBytes = Math.Max(1, (long)maxSizeMB) * 1024L * 1024L;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        if (!sharePasswords)
                        {
                            // Respect password manager privacy markers (KDE Connect sendPassword parity)
                            if (_cfExcludeFromMonitor != 0 && IsClipboardFormatAvailable(_cfExcludeFromMonitor))
                            {
                                return null;
                            }
                            if (_cfCanIncludeInHistory != 0 && IsClipboardFormatAvailable(_cfCanIncludeInHistory))
                            {
                                IntPtr hHist = GetClipboardData(_cfCanIncludeInHistory);
                                if (hHist != IntPtr.Zero)
                                {
                                    IntPtr pHist = GlobalLock(hHist);
                                    if (pHist != IntPtr.Zero)
                                    {
                                        try
                                        {
                                            int val = Marshal.ReadInt32(pHist);
                                            if (val == 0) return null;
                                        }
                                        finally
                                        {
                                            GlobalUnlock(hHist);
                                        }
                                    }
                                }
                            }
                        }

                        IntPtr hGlobal = GetClipboardData(CF_UNICODETEXT);
                        if (hGlobal == IntPtr.Zero) return null;

                        ulong byteSize = GlobalSize(hGlobal).ToUInt64();
                        if (byteSize > (ulong)maxBytes) return null;

                        IntPtr lpwcstr = GlobalLock(hGlobal);
                        if (lpwcstr == IntPtr.Zero) return null;

                        try
                        {
                            return Marshal.PtrToStringUni(lpwcstr);
                        }
                        finally
                        {
                            GlobalUnlock(hGlobal);
                        }
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(15);
            }

            return null;
        }

        /// <summary>
        /// Zero-thread-spawn, native Win32 clipboard Unicode text writer.
        /// Avoids System.Windows.Forms.Clipboard, OLE initialization, and STA thread creation.
        /// </summary>
        public static bool TrySetClipboardText(string text)
        {
            if (text == null) return false;

            UIntPtr bytes = (UIntPtr)((text.Length + 1) * 2);

            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    IntPtr hGlobal = IntPtr.Zero;
                    try
                    {
                        EmptyClipboard();
                        hGlobal = GlobalAlloc(GMEM_MOVEABLE, bytes);
                        if (hGlobal == IntPtr.Zero) return false;

                        IntPtr target = GlobalLock(hGlobal);
                        if (target == IntPtr.Zero)
                        {
                            GlobalFree(hGlobal);
                            hGlobal = IntPtr.Zero;
                            return false;
                        }

                        try
                        {
                            for (int i = 0; i < text.Length; i++)
                            {
                                Marshal.WriteInt16(target, i * 2, (short)text[i]);
                            }
                            Marshal.WriteInt16(target, text.Length * 2, 0); // Null terminator
                        }
                        finally
                        {
                            GlobalUnlock(hGlobal);
                        }

                        if (SetClipboardData(CF_UNICODETEXT, hGlobal) != IntPtr.Zero)
                        {
                            // System now owns hGlobal; must not call GlobalFree
                            hGlobal = IntPtr.Zero;
                            return true;
                        }
                    }
                    finally
                    {
                        if (hGlobal != IntPtr.Zero)
                        {
                            GlobalFree(hGlobal);
                        }
                        CloseClipboard();
                    }
                }
                Thread.Sleep(15);
            }

            return false;
        }

        public const uint ASFW_ANY = unchecked((uint)-1);
        public const uint MSGFLT_ALLOW = 1;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AllowSetForegroundWindow(uint dwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr ProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        public static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

        public const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
        public const uint KEYEVENTF_KEYUP = 0x0002;

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        public static void SimulateMediaPlayPause()
        {
            try
            {
                keybd_event(VK_MEDIA_PLAY_PAUSE, 0, 0, UIntPtr.Zero);
                keybd_event(VK_MEDIA_PLAY_PAUSE, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            catch { }
        }

        public static bool ForceForegroundWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;

            try
            {
                IntPtr fgWnd = GetForegroundWindow();
                uint fgThread = GetWindowThreadProcessId(fgWnd, IntPtr.Zero);
                uint curThread = GetCurrentThreadId();

                if (fgThread != curThread && fgThread != 0)
                {
                    AttachThreadInput(curThread, fgThread, true);
                    BringWindowToTop(hWnd);
                    SetForegroundWindow(hWnd);
                    AttachThreadInput(curThread, fgThread, false);
                }
                else
                {
                    BringWindowToTop(hWnd);
                    SetForegroundWindow(hWnd);
                }
                return true;
            }
            catch
            {
                BringWindowToTop(hWnd);
                return SetForegroundWindow(hWnd);
            }
        }

        public static bool FocusMainWindow(Process process)
        {
            if (process.MainWindowHandle == IntPtr.Zero) return false;
            ShowWindow(process.MainWindowHandle, SW_RESTORE);
            return ForceForegroundWindow(process.MainWindowHandle);
        }

        // Native ShellLink COM Interop (Eliminates WScript.Shell & C# DLR 'dynamic' overhead)
        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink
        {
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
            void Resolve(IntPtr hwnd, int fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        public static bool CreateShellShortcut(string shortcutPath, string targetPath, string workingDir, string description, string iconLocation)
        {
            object? linkObj = null;
            try
            {
                linkObj = new ShellLink();
                var link = (IShellLinkW)linkObj;
                link.SetPath(targetPath);
                link.SetWorkingDirectory(workingDir);
                link.SetDescription(description);

                string iconPath = iconLocation;
                int iconIndex = 0;
                int commaIdx = iconLocation.LastIndexOf(',');
                if (commaIdx > 0)
                {
                    iconPath = iconLocation.Substring(0, commaIdx).Trim();
                    int.TryParse(iconLocation.Substring(commaIdx + 1).Trim(), out iconIndex);
                }
                link.SetIconLocation(iconPath, iconIndex);

                var file = (IPersistFile)linkObj;
                file.Save(shortcutPath, false);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (linkObj != null && Marshal.IsComObject(linkObj))
                {
                    try { Marshal.FinalReleaseComObject(linkObj); } catch { }
                }
            }
        }

        public static string? GetShellShortcutTarget(string shortcutPath)
        {
            object? linkObj = null;
            try
            {
                linkObj = new ShellLink();
                var file = (IPersistFile)linkObj;
                file.Load(shortcutPath, 0);
                var link = (IShellLinkW)linkObj;
                var sb = new StringBuilder(260);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                return sb.ToString();
            }
            catch
            {
                return null;
            }
            finally
            {
                if (linkObj != null && Marshal.IsComObject(linkObj))
                {
                    try { Marshal.FinalReleaseComObject(linkObj); } catch { }
                }
            }
        }

        // ==================== Pure Win32 Window, Message Loop, Tray, Menu & GDI APIs ====================
        public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        public const int WM_NULL = 0x0000;
        public const int WM_DESTROY = 0x0002;
        public const int WM_PAINT = 0x000F;
        public const int WM_CLOSE = 0x0010;
        public const int WM_QUIT = 0x0012;
        public const int WM_TIMER = 0x0113;
        public const int WM_COMMAND = 0x0111;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_LBUTTONUP = 0x0202;
        public const int WM_LBUTTONDBLCLK = 0x0203;
        public const int WM_RBUTTONUP = 0x0205;
        public const int WM_CONTEXTMENU = 0x007B;
        public const int WM_USER = 0x0400;
        public const int WM_TRAYICON = WM_USER + 100;
        public const int WM_INVOKE_ACTION = WM_USER + 101;

        public const int NIN_BALLOONUSERCLICK = WM_USER + 5;

        public const uint WS_POPUP = 0x80000000;
        public const uint WS_VISIBLE = 0x10000000;
        public const uint WS_EX_TOPMOST = 0x00000008;
        public const uint WS_EX_TOOLWINDOW = 0x00000080;
        public const uint WS_EX_LAYERED = 0x00080000;
        public const uint WS_EX_NOACTIVATE = 0x08000000;

        public const int SW_SHOWNOACTIVATE = 4;
        public const int SW_HIDE = 0;
        public const uint LWA_ALPHA = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern uint GetDoubleClickTime();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        public static readonly IntPtr HWND_TOPMOST = new(-1);
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;

        // Native Tray Icon (Shell_NotifyIconW)
        public const uint NIM_ADD = 0x00000000;
        public const uint NIM_MODIFY = 0x00000001;
        public const uint NIM_DELETE = 0x00000002;

        public const uint NIF_MESSAGE = 0x00000001;
        public const uint NIF_ICON = 0x00000002;
        public const uint NIF_TIP = 0x00000004;
        public const uint NIF_INFO = 0x00000010;

        public const uint NIIF_NONE = 0x00000000;
        public const uint NIIF_INFO = 0x00000001;
        public const uint NIIF_WARNING = 0x00000002;
        public const uint NIIF_ERROR = 0x00000003;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        // Native Icons & Cursors
        public const uint IMAGE_ICON = 1;
        public const uint LR_LOADFROMFILE = 0x00000010;
        public const uint LR_DEFAULTSIZE = 0x00000040;
        public const int IDI_APPLICATION = 32512;
        public const int IDC_ARROW = 32512;
        public const int IDC_HAND = 32649;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int LookupIconIdFromDirectoryEx(byte[] presbits, [MarshalAs(UnmanagedType.Bool)] bool fIcon, int cxDesired, int cyDesired, uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr CreateIconFromResourceEx(IntPtr presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint Flags);

        public const uint DI_NORMAL = 0x0003;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DrawIconEx(
            IntPtr hdc,
            int xLeft,
            int yTop,
            IntPtr hIcon,
            int cxWidth,
            int cyHeight,
            uint istepIfAniCur,
            IntPtr hbrFlickerFreeDraw,
            uint diFlags);

        public static IntPtr LoadTrayIconHandle() => LoadAppIconHandle(16);

        private static byte[]? TryReadAppIconBytes()
        {
            try
            {
                using var stream = typeof(NativeMethods).Assembly.GetManifestResourceStream("KerkenezConnect.app.ico");
                if (stream != null)
                {
                    byte[] bytes = new byte[stream.Length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = stream.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read == bytes.Length && bytes.Length >= 22)
                    {
                        return bytes;
                    }
                }
            }
            catch { }

            try
            {
                string icoFile = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
                if (System.IO.File.Exists(icoFile))
                {
                    byte[] bytes = System.IO.File.ReadAllBytes(icoFile);
                    if (bytes.Length >= 22)
                    {
                        return bytes;
                    }
                }
            }
            catch { }

            return null;
        }

        public static IntPtr LoadAppIconHandle(int size)
        {
            int targetSize = Math.Max(16, size);
            try
            {
                byte[]? bytes = TryReadAppIconBytes();
                if (bytes != null && BitConverter.ToUInt16(bytes, 0) == 0 && BitConverter.ToUInt16(bytes, 2) == 1)
                {
                    int count = BitConverter.ToUInt16(bytes, 4);
                    int bestOff = -1;
                    int bestSize = 0;
                    int bestDim = -1;
                    int bestBpp = -1;

                    for (int i = 0; i < count; i++)
                    {
                        int entryOff = 6 + i * 16;
                        if (entryOff + 16 > bytes.Length) break;

                        int w = bytes[entryOff] == 0 ? 256 : bytes[entryOff];
                        int h = bytes[entryOff + 1] == 0 ? 256 : bytes[entryOff + 1];
                        int dim = Math.Max(w, h);
                        int bpp = BitConverter.ToUInt16(bytes, entryOff + 6);
                        int imgSize = (int)BitConverter.ToUInt32(bytes, entryOff + 8);
                        int imgOff = (int)BitConverter.ToUInt32(bytes, entryOff + 12);
                        if (imgOff < 0 || imgSize <= 0 || imgOff + imgSize > bytes.Length) continue;

                        bool better = false;
                        if (bestOff < 0)
                        {
                            better = true;
                        }
                        else if (dim == targetSize && bestDim != targetSize)
                        {
                            better = true;
                        }
                        else if (dim == targetSize && bestDim == targetSize && bpp > bestBpp)
                        {
                            better = true;
                        }
                        else if (bestDim != targetSize)
                        {
                            bool curGe = dim >= targetSize;
                            bool bestGe = bestDim >= targetSize;
                            if (curGe && !bestGe) better = true;
                            else if (curGe && bestGe && (dim < bestDim || (dim == bestDim && bpp > bestBpp))) better = true;
                            else if (!curGe && !bestGe && (dim > bestDim || (dim == bestDim && bpp > bestBpp))) better = true;
                        }

                        if (better)
                        {
                            bestOff = imgOff;
                            bestSize = imgSize;
                            bestDim = dim;
                            bestBpp = bpp;
                        }
                    }

                    if (bestOff >= 0)
                    {
                        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                        try
                        {
                            IntPtr hIcon = CreateIconFromResourceEx(
                                IntPtr.Add(pin.AddrOfPinnedObject(), bestOff),
                                (uint)bestSize,
                                true,
                                0x00030000,
                                targetSize,
                                targetSize,
                                0);
                            if (hIcon != IntPtr.Zero) return hIcon;
                        }
                        finally
                        {
                            pin.Free();
                        }
                    }
                }

                string icoFile = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
                if (System.IO.File.Exists(icoFile))
                {
                    IntPtr hIcon = LoadImageW(IntPtr.Zero, icoFile, IMAGE_ICON, targetSize, targetSize, LR_LOADFROMFILE);
                    if (hIcon != IntPtr.Zero) return hIcon;
                }
            }
            catch { }

            return LoadIconW(IntPtr.Zero, new IntPtr(IDI_APPLICATION));
        }

        /// <summary>
        /// Reads the highest-resolution uncompressed 32-bit BGRA entry from embedded app.ico (256x256)
        /// and performs exact fractional 2D area-averaging into a top-down premultiplied BGRA array.
        /// Zero GDI handles and zero System.Drawing dependency.
        /// </summary>
        public static bool TryLoadResampledAppIconPremulBgra(int targetSize, out int[] premulBgra)
        {
            premulBgra = Array.Empty<int>();
            if (targetSize <= 0) return false;

            try
            {
                byte[]? bytes = TryReadAppIconBytes();
                if (bytes == null || BitConverter.ToUInt16(bytes, 0) != 0 || BitConverter.ToUInt16(bytes, 2) != 1)
                {
                    return false;
                }

                int count = BitConverter.ToUInt16(bytes, 4);
                int bestImgOff = -1;
                int bestW = 0;
                int bestH = 0;
                bool bestTopDown = false;
                int bestArea = -1;

                for (int i = 0; i < count; i++)
                {
                    int entryOff = 6 + i * 16;
                    if (entryOff + 16 > bytes.Length) break;

                    int imgSize = (int)BitConverter.ToUInt32(bytes, entryOff + 8);
                    int imgOff = (int)BitConverter.ToUInt32(bytes, entryOff + 12);
                    if (imgOff < 0 || imgSize < 40 || imgOff + imgSize > bytes.Length) continue;

                    // Skip PNG-compressed ICO entries
                    if (bytes[imgOff] == 0x89 && bytes[imgOff + 1] == 0x50 && bytes[imgOff + 2] == 0x4E && bytes[imgOff + 3] == 0x47)
                    {
                        continue;
                    }

                    uint biSize = BitConverter.ToUInt32(bytes, imgOff);
                    int biW = BitConverter.ToInt32(bytes, imgOff + 4);
                    int biH = BitConverter.ToInt32(bytes, imgOff + 8);
                    ushort biBpp = BitConverter.ToUInt16(bytes, imgOff + 14);
                    uint biComp = BitConverter.ToUInt32(bytes, imgOff + 16);

                    int srcH = Math.Abs(biH) / 2;
                    if (biSize < 40 || biW <= 0 || srcH <= 0 || biBpp != 32 || biComp != 0) continue;

                    long pxOffset = (long)imgOff + biSize;
                    long pxBytes = (long)biW * srcH * 4;
                    if (pxOffset + pxBytes > bytes.Length) continue;

                    int area = biW * srcH;
                    if (area > bestArea)
                    {
                        bestArea = area;
                        bestImgOff = (int)pxOffset;
                        bestW = biW;
                        bestH = srcH;
                        bestTopDown = biH < 0;
                    }
                }

                if (bestImgOff < 0 || bestW <= 0 || bestH <= 0)
                {
                    return false;
                }

                var result = new int[targetSize * targetSize];
                double scaleX = bestW / (double)targetSize;
                double scaleY = bestH / (double)targetSize;

                for (int dy = 0; dy < targetSize; dy++)
                {
                    double fy0 = dy * scaleY;
                    double fy1 = (dy + 1) * scaleY;
                    int syStart = Math.Clamp((int)Math.Floor(fy0), 0, bestH - 1);
                    int syEnd = Math.Clamp((int)Math.Ceiling(fy1), syStart + 1, bestH);
                    int dstRow = dy * targetSize;

                    for (int dx = 0; dx < targetSize; dx++)
                    {
                        double fx0 = dx * scaleX;
                        double fx1 = (dx + 1) * scaleX;
                        int sxStart = Math.Clamp((int)Math.Floor(fx0), 0, bestW - 1);
                        int sxEnd = Math.Clamp((int)Math.Ceiling(fx1), sxStart + 1, bestW);

                        double sumA = 0, sumPr = 0, sumPg = 0, sumPb = 0, totalW = 0;
                        for (int sy = syStart; sy < syEnd; sy++)
                        {
                            double wy = Math.Min(fy1, sy + 1.0) - Math.Max(fy0, sy);
                            if (wy <= 0) continue;
                            int srcRow = bestTopDown ? sy : (bestH - 1 - sy);
                            int rowByteOff = bestImgOff + srcRow * bestW * 4;

                            for (int sx = sxStart; sx < sxEnd; sx++)
                            {
                                double wx = Math.Min(fx1, sx + 1.0) - Math.Max(fx0, sx);
                                if (wx <= 0) continue;
                                double w = wx * wy;
                                int pOff = rowByteOff + sx * 4;
                                byte sb = bytes[pOff];
                                byte sg = bytes[pOff + 1];
                                byte sr = bytes[pOff + 2];
                                byte sa = bytes[pOff + 3];
                                double aNorm = sa / 255.0;

                                sumA += sa * w;
                                sumPr += sr * aNorm * w;
                                sumPg += sg * aNorm * w;
                                sumPb += sb * aNorm * w;
                                totalW += w;
                            }
                        }

                        if (totalW <= 0) continue;
                        byte oa = (byte)Math.Clamp((int)Math.Round(sumA / totalW), 0, 255);
                        byte or = (byte)Math.Clamp((int)Math.Round(sumPr / totalW), 0, oa);
                        byte og = (byte)Math.Clamp((int)Math.Round(sumPg / totalW), 0, oa);
                        byte ob = (byte)Math.Clamp((int)Math.Round(sumPb / totalW), 0, oa);
                        result[dstRow + dx] = (oa << 24) | (or << 16) | (og << 8) | ob;
                    }
                }

                premulBgra = result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Native Popup Menus
        public const uint MF_ENABLED = 0x00000000;
        public const uint MF_STRING = 0x00000000;
        public const uint MF_GRAYED = 0x00000001;
        public const uint MF_DISABLED = 0x00000002;
        public const uint MF_CHECKED = 0x00000008;
        public const uint MF_POPUP = 0x00000010;
        public const uint MF_SEPARATOR = 0x00000800;

        public const uint TPM_RIGHTBUTTON = 0x0002;
        public const uint TPM_NONOTIFY = 0x0080;
        public const uint TPM_RETURNCMD = 0x0100;
        public const uint TPM_BOTTOMALIGN = 0x0020;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyMenu(IntPtr hMenu);

        // Native MessageBoxW (Zero System.Windows.Forms overhead)
        public const uint MB_OK = 0x00000000;
        public const uint MB_YESNO = 0x00000004;
        public const uint MB_ICONERROR = 0x00000010;
        public const uint MB_ICONQUESTION = 0x00000020;
        public const uint MB_ICONWARNING = 0x00000030;
        public const uint MB_ICONINFORMATION = 0x00000040;
        public const uint MB_DEFBUTTON2 = 0x00000100;
        public const int IDYES = 6;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

        // Native GDI for Lightweight Toast Window
        [StructLayout(LayoutKind.Sequential)]
        public struct PAINTSTRUCT
        {
            public IntPtr hdc;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fErase;
            public RECT rcPaint;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fRestore;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        public const int TRANSPARENT = 1;
        public const uint DT_LEFT = 0x00000000;
        public const uint DT_CENTER = 0x00000001;
        public const uint DT_VCENTER = 0x00000004;
        public const uint DT_WORDBREAK = 0x00000010;
        public const uint DT_SINGLELINE = 0x00000020;
        public const uint DT_NOPREFIX = 0x00000800;
        public const uint DT_END_ELLIPSIS = 0x00008000;
        public const uint SPI_GETWORKAREA = 0x0030;
        public const int FW_NORMAL = 400;
        public const int FW_BOLD = 700;
        public const uint CLEARTYPE_QUALITY = 5;

        [DllImport("user32.dll")]
        public static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        public static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

        [DllImport("user32.dll")]
        public static extern int FrameRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateSolidBrush(uint crColor);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateFontW(
            int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
            uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
            uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily,
            string pszFaceName);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll")]
        public static extern int SetBkMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        public static extern uint SetTextColor(IntPtr hdc, uint color);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out RECT pvParam, uint fWinIni);

        public static uint RGB(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

        // Layered Window, DIBSection, Monitor/DPI & Theme Detection for Pure Win32 Tray Flyout
        public const int WM_ACTIVATE = 0x0006;
        public const int WA_INACTIVE = 0;
        public const int WM_SETCURSOR = 0x0020;
        public const int WM_KEYDOWN = 0x0100;
        public const int WM_MOUSEMOVE = 0x0200;
        public const int WM_MOUSEWHEEL = 0x020A;
        public const int WM_MOUSELEAVE = 0x02A3;
        public const int VK_ESCAPE = 0x1B;
        public const int HTCLIENT = 1;

        public const int FW_SEMIBOLD = 600;
        public const uint ANTIALIASED_QUALITY = 4;
        public const uint DT_RIGHT = 0x00000002;

        public const byte AC_SRC_OVER = 0x00;
        public const byte AC_SRC_ALPHA = 0x01;
        public const uint ULW_ALPHA = 0x00000002;
        public const uint BI_RGB = 0;
        public const uint DIB_RGB_COLORS = 0;
        public const uint SRCCOPY = 0x00CC0020;
        public const uint MONITOR_DEFAULTTONEAREST = 2;
        public const uint TME_LEAVE = 0x00000002;
        public const int LOGPIXELSX = 88;
        public const uint RRF_RT_REG_DWORD = 0x00000010;
        public static readonly UIntPtr HKEY_CURRENT_USER = new(0x80000001u);

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT
        {
            public uint cbSize;
            public uint dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateLayeredWindow(
            IntPtr hWnd,
            IntPtr hdcDst,
            ref POINT pptDst,
            ref SIZE psize,
            IntPtr hdcSrc,
            ref POINT pptSrc,
            uint crKey,
            ref BLENDFUNCTION pblend,
            uint dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr SetCursor(IntPtr hCursor);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateDIBSection(
            IntPtr hdc,
            ref BITMAPINFO pbmi,
            uint usage,
            out IntPtr ppvBits,
            IntPtr hSection,
            uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BitBlt(
            IntPtr hdc,
            int x,
            int y,
            int cx,
            int cy,
            IntPtr hdcSrc,
            int x1,
            int y1,
            uint rop);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GdiFlush();

        [DllImport("gdi32.dll")]
        public static extern int GetDeviceCaps(IntPtr hdc, int index);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        public static extern int RegGetValueW(
            UIntPtr hkey,
            string lpSubKey,
            string lpValue,
            uint dwFlags,
            out uint pdwType,
            out uint pvData,
            ref uint pcbData);

        public static bool IsSystemLightTheme()
        {
            const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            try
            {
                uint size = 4;
                if (RegGetValueW(HKEY_CURRENT_USER, keyPath, "SystemUsesLightTheme", RRF_RT_REG_DWORD, out _, out uint sysVal, ref size) == 0)
                {
                    return sysVal != 0;
                }

                size = 4;
                if (RegGetValueW(HKEY_CURRENT_USER, keyPath, "AppsUseLightTheme", RRF_RT_REG_DWORD, out _, out uint appVal, ref size) == 0)
                {
                    return appVal != 0;
                }
            }
            catch { }

            return false;
        }

        // Per-Monitor V2 DPI Awareness & Monitor Effective DPI (pure Win32 daemon sharpness)
        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);
        public const int MDT_EFFECTIVE_DPI = 0;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetProcessDPIAware();

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        public static void EnablePerMonitorDpiAwareness()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                {
                    return;
                }
            }
            catch { }

            try
            {
                SetProcessDPIAware();
            }
            catch { }
        }

        // Low-level mouse hook & focus helpers for reliable tray flyout outside-click dismissal
        public const int WH_MOUSE_LL = 14;
        public const int WM_RBUTTONDOWN = 0x0204;
        public const int WM_MBUTTONDOWN = 0x0207;
        public const int WM_NCLBUTTONDOWN = 0x00A1;
        public const int WM_NCRBUTTONDOWN = 0x00A4;

        public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr SetFocus(IntPtr hWnd);

        // Native DWM Acrylic, Rounded Corners, StretchBlt & InvalidateRect for Kerkenez Suite Tray Flyout
        public const int WM_ERASEBKGND = 0x0014;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public const uint SWP_NOOWNERZORDER = 0x0200;
        public const int HALFTONE = 4;

        public const uint DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const uint DWMWA_BORDER_COLOR = 34;
        public const uint DWMWA_SYSTEMBACKDROP_TYPE = 38;
        public const int DWMWCP_ROUND = 2;
        public const int DWMSBT_TRANSIENTWINDOW = 3;
        public const uint WCA_ACCENT_POLICY = 19;
        public const uint ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

        [StructLayout(LayoutKind.Sequential)]
        public struct MARGINS
        {
            public int cxLeftWidth;
            public int cxRightWidth;
            public int cyTopHeight;
            public int cyBottomHeight;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ACCENT_POLICY
        {
            public uint AccentState;
            public uint AccentFlags;
            public uint GradientColor;
            public uint AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWCOMPOSITIONATTRIBDATA
        {
            public uint Attrib;
            public IntPtr Data;
            public UIntPtr SizeOfData;
        }

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, uint dwAttribute, ref int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, uint dwAttribute, ref uint pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

        [DllImport("user32.dll")]
        public static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

        [DllImport("gdi32.dll")]
        public static extern int SetStretchBltMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool StretchBlt(
            IntPtr hdcDest,
            int xDest,
            int yDest,
            int wDest,
            int hDest,
            IntPtr hdcSrc,
            int xSrc,
            int ySrc,
            int wSrc,
            int hSrc,
            uint rop);

        public static bool IsTransparencyEnabled()
        {
            const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            try
            {
                uint size = 4;
                if (RegGetValueW(HKEY_CURRENT_USER, keyPath, "EnableTransparency", RRF_RT_REG_DWORD, out _, out uint val, ref size) == 0)
                {
                    return val != 0;
                }
            }
            catch { }

            return true;
        }

        public static bool ApplyFrostedFrame(
            IntPtr hwnd,
            bool isLight,
            bool enableTransparency,
            uint gradientAbgr,
            uint borderColorRef)
        {
            try
            {
                int dark = isLight ? 0 : 1;
                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(uint));

                if (!enableTransparency)
                {
                    return false;
                }

                var margins = new MARGINS
                {
                    cxLeftWidth = -1,
                    cxRightWidth = -1,
                    cyTopHeight = -1,
                    cyBottomHeight = -1
                };
                int hrExt = DwmExtendFrameIntoClientArea(hwnd, ref margins);

                var policy = new ACCENT_POLICY
                {
                    AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
                    AccentFlags = 0,
                    GradientColor = gradientAbgr,
                    AnimationId = 0
                };
                int policySize = Marshal.SizeOf<ACCENT_POLICY>();
                IntPtr policyPtr = Marshal.AllocHGlobal(policySize);
                try
                {
                    Marshal.StructureToPtr(policy, policyPtr, false);
                    var data = new WINDOWCOMPOSITIONATTRIBDATA
                    {
                        Attrib = WCA_ACCENT_POLICY,
                        Data = policyPtr,
                        SizeOfData = (UIntPtr)policySize
                    };
                    if (SetWindowCompositionAttribute(hwnd, ref data) != 0)
                    {
                        return true;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(policyPtr);
                }

                int backdrop = DWMSBT_TRANSIENTWINDOW;
                int hrBd = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
                return hrExt >= 0 && hrBd >= 0;
            }
            catch
            {
                return false;
            }
        }

        // ==================== Detached Process Spawn (Zero Handle Inheritance) ====================
        private const uint CREATE_NO_WINDOW = 0x08000000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOW
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        /// <summary>
        /// Spawns a background process with bInheritHandles=false so it never inherits a caller's
        /// redirected stdout/stderr pipe write handle (preventing ReadToEnd hangs on parent exit).
        /// Falls back to UseShellExecute=true + Hidden window if CreateProcessW fails.
        /// </summary>
        public static bool TryStartProcessDetachedHandles(string exePath, string arguments, string workingDir)
        {
            try
            {
                var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
                var cmdLine = new StringBuilder(string.IsNullOrWhiteSpace(arguments)
                    ? $"\"{exePath}\""
                    : $"\"{exePath}\" {arguments}");

                if (CreateProcessW(
                        exePath,
                        cmdLine,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        bInheritHandles: false,
                        CREATE_NO_WINDOW,
                        IntPtr.Zero,
                        string.IsNullOrWhiteSpace(workingDir) ? null : workingDir,
                        ref si,
                        out var pi))
                {
                    if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                    if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                    return true;
                }
            }
            catch { }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    WorkingDirectory = workingDir,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var proc = Process.Start(psi);
                return proc != null;
            }
            catch
            {
                return false;
            }
        }

        // ==================== Win32 Job Object APIs (No Orphan Child Processes) ====================
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000u;

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(
            IntPtr hJob,
            int JobObjectInfoClass,
            IntPtr lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        /// <summary>
        /// Creates an anonymous Win32 Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        /// so attached child processes terminate automatically when the handle is closed or the daemon exits.
        /// </summary>
        public static IntPtr CreateKillOnCloseJobObject()
        {
            IntPtr hJob = CreateJobObjectW(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };

            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
                if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ptr, (uint)size))
                {
                    CloseHandle(hJob);
                    return IntPtr.Zero;
                }
                return hJob;
            }
            catch
            {
                CloseHandle(hJob);
                return IntPtr.Zero;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
    }
}

