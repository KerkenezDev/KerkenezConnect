using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using KerkenezConnect.Services.Display.Protocol;

namespace KerkenezConnect.Services.Display.Input
{
    /// <summary>
    /// Native Windows Ink synthetic pointer injector (PT_PEN + PT_TOUCH) using CreateSyntheticPointerDevice
    /// and InjectSyntheticPointerInput (Windows 10 1809+). Zero external drivers or Wintab required.
    /// </summary>
    public sealed class WindowsPointerInjector : IDisposable
    {
        public const uint PT_TOUCH = 2;
        public const uint PT_PEN = 3;
        public const uint POINTER_FEEDBACK_DEFAULT = 1;

        public const uint POINTER_FLAG_NONE = 0x00000000;
        public const uint POINTER_FLAG_INRANGE = 0x00000002;
        public const uint POINTER_FLAG_INCONTACT = 0x00000004;
        public const uint POINTER_FLAG_FIRSTBUTTON = 0x00000010;
        public const uint POINTER_FLAG_SECONDBUTTON = 0x00000020;
        public const uint POINTER_FLAG_PRIMARY = 0x00002000;
        public const uint POINTER_FLAG_DOWN = 0x00010000;
        public const uint POINTER_FLAG_UPDATE = 0x00020000;
        public const uint POINTER_FLAG_UP = 0x00040000;
        public const uint POINTER_FLAG_CANCELED = 0x00008000;

        public const int POINTER_CHANGE_NONE = 0;
        public const int POINTER_CHANGE_FIRSTBUTTON_DOWN = 1;
        public const int POINTER_CHANGE_FIRSTBUTTON_UP = 2;

        public const uint PEN_FLAG_BARREL = 0x00000001;
        public const uint PEN_FLAG_INVERTED = 0x00000002;
        public const uint PEN_FLAG_ERASER = 0x00000004;

        public const uint PEN_MASK_PRESSURE = 0x00000001;
        public const uint PEN_MASK_ROTATION = 0x00000002;
        public const uint PEN_MASK_TILT_X = 0x00000004;
        public const uint PEN_MASK_TILT_Y = 0x00000008;

        public const uint TOUCH_MASK_CONTACTAREA = 0x00000001;
        public const uint TOUCH_MASK_PRESSURE = 0x00000004;

        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_HWHEEL = 0x01000;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINTER_INFO
        {
            public uint pointerType;
            public uint pointerId;
            public uint frameId;
            public uint pointerFlags;
            public IntPtr sourceDevice;
            public IntPtr hwndTarget;
            public POINT ptPixelLocation;
            public POINT ptHimetricLocation;
            public POINT ptPixelLocationRaw;
            public POINT ptHimetricLocationRaw;
            public uint dwTime;
            public uint historyCount;
            public int InputData;
            public uint dwKeyStates;
            public ulong PerformanceCount;
            public int ButtonChangeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINTER_PEN_INFO
        {
            public POINTER_INFO pointerInfo;
            public uint penFlags;
            public uint penMask;
            public uint pressure;
            public uint rotation;
            public int tiltX;
            public int tiltY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINTER_TOUCH_INFO
        {
            public POINTER_INFO pointerInfo;
            public uint touchFlags;
            public uint touchMask;
            public RECT rcContact;
            public RECT rcContactRaw;
            public uint orientation;
            public uint pressure;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct POINTER_TYPE_INFO
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public POINTER_TOUCH_INFO touchInfo;
            [FieldOffset(8)] public POINTER_PEN_INFO penInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public int mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUT_UNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUT_UNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint mode);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool InjectSyntheticPointerInput(IntPtr device, [In] POINTER_TYPE_INFO[] pointerInfo, uint count);

        [DllImport("user32.dll")]
        private static extern void DestroySyntheticPointerDevice(IntPtr device);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        private readonly VirtualMonitorCoordinateMapper _mapper;
        private readonly TouchContactTracker _touchTracker = new();
        private readonly Action<string, string>? _logCallback;
        private readonly POINTER_TYPE_INFO[] _singleBuf = new POINTER_TYPE_INFO[1];
        private readonly object _injectLock = new();

        private IntPtr _penDevice;
        private IntPtr _touchDevice;
        private bool _penActive;
        private bool _penInContact;
        private int _lastPenDesktopX;
        private int _lastPenDesktopY;
        private long _lastPenActivityMs;
        private bool _loggedUipiHint;
        private bool _disposed;

        public WindowsPointerInjector(VirtualMonitorCoordinateMapper mapper, Action<string, string>? logCallback = null)
        {
            _mapper = mapper;
            _logCallback = logCallback;
            _penDevice = CreateSyntheticPointerDevice(PT_PEN, 1, POINTER_FEEDBACK_DEFAULT);
            _touchDevice = CreateSyntheticPointerDevice(PT_TOUCH, TouchContactTracker.MaxContacts, POINTER_FEEDBACK_DEFAULT);
        }

        public void HandlePacket(in ParsedInputPacket packet)
        {
            if (_disposed) return;
            long nowMs = Environment.TickCount64;

            switch (packet.Type)
            {
                case InputPacketType.Pen:
                    InjectPen(in packet.Pen, nowMs);
                    break;
                case InputPacketType.Touch:
                    InjectTouch(in packet.Touch, nowMs);
                    break;
                case InputPacketType.Key:
                    InjectKey(in packet.Key);
                    break;
                case InputPacketType.Scroll:
                    InjectScroll(in packet.Scroll);
                    break;
            }
        }

        private void InjectPen(in PenInputPacket p, long nowMs)
        {
            lock (_injectLock)
            {
                if (_disposed || _penDevice == IntPtr.Zero) return;

                var (desktopX, desktopY) = _mapper.MapNormalized(p.NormX, p.NormY);
                _lastPenDesktopX = desktopX;
                _lastPenDesktopY = desktopY;
                _lastPenActivityMs = nowMs;

                bool enteringRange = p.Action is PenInputAction.HoverEnter or PenInputAction.HoverMove or PenInputAction.Down or PenInputAction.Move;
                var canceledTouches = _touchTracker.NotifyPenState(enteringRange, nowMs);
                if (canceledTouches.Count > 0)
                {
                    InjectTouchActions(canceledTouches);
                }

                uint pFlags = POINTER_FLAG_PRIMARY;
                int buttonChange = POINTER_CHANGE_NONE;
                switch (p.Action)
                {
                    case PenInputAction.HoverEnter:
                    case PenInputAction.HoverMove:
                        pFlags |= POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE;
                        _penActive = true;
                        _penInContact = false;
                        break;
                    case PenInputAction.HoverExit:
                        if (_penInContact)
                        {
                            pFlags |= POINTER_FLAG_UP;
                            buttonChange = POINTER_CHANGE_FIRSTBUTTON_UP;
                        }
                        else
                        {
                            pFlags |= POINTER_FLAG_UPDATE;
                        }
                        _penActive = false;
                        _penInContact = false;
                        break;
                    case PenInputAction.Down:
                        pFlags |= POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_FIRSTBUTTON | POINTER_FLAG_DOWN;
                        buttonChange = POINTER_CHANGE_FIRSTBUTTON_DOWN;
                        _penActive = true;
                        _penInContact = true;
                        break;
                    case PenInputAction.Move:
                        pFlags |= _penInContact
                            ? (POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_FIRSTBUTTON | POINTER_FLAG_UPDATE)
                            : (POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE);
                        break;
                    case PenInputAction.Up:
                        pFlags |= POINTER_FLAG_INRANGE | POINTER_FLAG_UP;
                        buttonChange = POINTER_CHANGE_FIRSTBUTTON_UP;
                        _penActive = true;
                        _penInContact = false;
                        break;
                    case PenInputAction.Cancel:
                        pFlags |= POINTER_FLAG_CANCELED | POINTER_FLAG_UP;
                        buttonChange = _penInContact ? POINTER_CHANGE_FIRSTBUTTON_UP : POINTER_CHANGE_NONE;
                        _penActive = false;
                        _penInContact = false;
                        break;
                    default:
                        return;
                }

                uint penFlags = 0;
                if (p.Flags.HasFlag(PenInputFlags.BarrelButton)) penFlags |= PEN_FLAG_BARREL;
                if (p.Flags.HasFlag(PenInputFlags.SecondaryButton)) pFlags |= POINTER_FLAG_SECONDBUTTON;
                if (p.Flags.HasFlag(PenInputFlags.EraserInverted)) penFlags |= PEN_FLAG_INVERTED | PEN_FLAG_ERASER;

                uint pressure = _penInContact ? Math.Clamp((uint)p.Pressure, 0u, 1024u) : 0u;
                var (sx, sy) = _mapper.DesktopToSyntheticPointer(desktopX, desktopY);
                var pt = new POINT { X = sx, Y = sy };
                _singleBuf[0] = new POINTER_TYPE_INFO
                {
                    type = PT_PEN,
                    penInfo = new POINTER_PEN_INFO
                    {
                        pointerInfo = new POINTER_INFO
                        {
                            pointerType = PT_PEN,
                            pointerId = 0,
                            pointerFlags = pFlags,
                            ptPixelLocation = pt,
                            ptPixelLocationRaw = pt,
                            ButtonChangeType = buttonChange
                        },
                        penFlags = penFlags,
                        penMask = PEN_MASK_PRESSURE | PEN_MASK_TILT_X | PEN_MASK_TILT_Y | PEN_MASK_ROTATION,
                        pressure = pressure,
                        tiltX = Math.Clamp((int)p.TiltX, -90, 90),
                        tiltY = Math.Clamp((int)p.TiltY, -90, 90),
                        rotation = Math.Clamp((uint)p.Rotation, 0u, 359u)
                    }
                };

                SafeInject(_penDevice, _singleBuf, 1);
            }
        }

        public bool FlushIdlePenHover(long nowMs, long idleTimeoutMs = 150)
        {
            lock (_injectLock)
            {
                if (_disposed || !_penActive || _penInContact || _penDevice == IntPtr.Zero) return false;
                if ((nowMs - _lastPenActivityMs) < idleTimeoutMs) return false;

                var (sx, sy) = _mapper.DesktopToSyntheticPointer(_lastPenDesktopX, _lastPenDesktopY);
                var pt = new POINT { X = sx, Y = sy };
                _singleBuf[0] = new POINTER_TYPE_INFO
                {
                    type = PT_PEN,
                    penInfo = new POINTER_PEN_INFO
                    {
                        pointerInfo = new POINTER_INFO
                        {
                            pointerType = PT_PEN,
                            pointerId = 0,
                            pointerFlags = POINTER_FLAG_PRIMARY | POINTER_FLAG_UPDATE,
                            ptPixelLocation = pt,
                            ptPixelLocationRaw = pt,
                            ButtonChangeType = POINTER_CHANGE_NONE
                        },
                        penMask = PEN_MASK_PRESSURE,
                        pressure = 0
                    }
                };

                SafeInject(_penDevice, _singleBuf, 1);
                _penActive = false;
                _touchTracker.NotifyPenState(inRange: false, nowMs);
                return true;
            }
        }

        private void InjectTouch(in TouchInputPacket t, long nowMs)
        {
            lock (_injectLock)
            {
                if (_disposed || _touchDevice == IntPtr.Zero) return;

                var (x, y) = _mapper.MapNormalized(t.NormX, t.NormY);
                var tracked = _touchTracker.ProcessTouch(t.PointerId, t.Action, x, y, nowMs);
                if (tracked.Transition == LegalTouchTransition.Ignore) return;

                uint pFlags = tracked.Transition switch
                {
                    LegalTouchTransition.Down => POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN,
                    LegalTouchTransition.Update => POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE,
                    LegalTouchTransition.Up => POINTER_FLAG_UP,
                    LegalTouchTransition.Cancel => POINTER_FLAG_CANCELED | POINTER_FLAG_UP,
                    _ => POINTER_FLAG_NONE
                };
                if (tracked.SlotId == 0)
                {
                    pFlags |= POINTER_FLAG_PRIMARY;
                }
                int buttonChange = tracked.Transition switch
                {
                    LegalTouchTransition.Down => POINTER_CHANGE_FIRSTBUTTON_DOWN,
                    LegalTouchTransition.Up => POINTER_CHANGE_FIRSTBUTTON_UP,
                    _ => POINTER_CHANGE_NONE
                };
                uint pressure = tracked.Transition is LegalTouchTransition.Up or LegalTouchTransition.Cancel
                    ? 0u
                    : Math.Clamp((uint)t.Pressure, 0u, 1024u);

                int hw = Math.Max(2, t.ContactWidth / 2);
                int hh = Math.Max(2, t.ContactHeight / 2);
                var (sx, sy) = _mapper.DesktopToSyntheticPointer(x, y);
                var pt = new POINT { X = sx, Y = sy };
                var rc = new RECT { Left = sx - hw, Top = sy - hh, Right = sx + hw, Bottom = sy + hh };

                _singleBuf[0] = new POINTER_TYPE_INFO
                {
                    type = PT_TOUCH,
                    touchInfo = new POINTER_TOUCH_INFO
                    {
                        pointerInfo = new POINTER_INFO
                        {
                            pointerType = PT_TOUCH,
                            pointerId = tracked.SlotId,
                            pointerFlags = pFlags,
                            ptPixelLocation = pt,
                            ptPixelLocationRaw = pt,
                            ButtonChangeType = buttonChange
                        },
                        touchMask = TOUCH_MASK_CONTACTAREA | TOUCH_MASK_PRESSURE,
                        rcContact = rc,
                        rcContactRaw = rc,
                        pressure = pressure
                    }
                };

                SafeInject(_touchDevice, _singleBuf, 1);
            }
        }

        private void InjectTouchActions(List<TrackedTouchAction> actions)
        {
            if (_touchDevice == IntPtr.Zero || actions.Count == 0) return;
            var batch = new POINTER_TYPE_INFO[actions.Count];
            for (int i = 0; i < actions.Count; i++)
            {
                var a = actions[i];
                var (sx, sy) = _mapper.DesktopToSyntheticPointer(a.LastX, a.LastY);
                var pt = new POINT { X = sx, Y = sy };
                batch[i] = new POINTER_TYPE_INFO
                {
                    type = PT_TOUCH,
                    touchInfo = new POINTER_TOUCH_INFO
                    {
                        pointerInfo = new POINTER_INFO
                        {
                            pointerType = PT_TOUCH,
                            pointerId = a.SlotId,
                            pointerFlags = POINTER_FLAG_CANCELED | POINTER_FLAG_UP,
                            ptPixelLocation = pt,
                            ptPixelLocationRaw = pt
                        }
                    }
                };
            }
            SafeInject(_touchDevice, batch, (uint)batch.Length);
        }

        private void InjectKey(in KeyInputPacket k)
        {
            if (k.Action == KeyInputAction.UnicodeChar)
            {
                ushort ch = (ushort)k.UnicodeChar;
                var inputs = new[]
                {
                    new INPUT { type = INPUT_KEYBOARD, u = new INPUT_UNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } } },
                    new INPUT { type = INPUT_KEYBOARD, u = new INPUT_UNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } }
                };
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
                return;
            }

            uint flags = k.Action == KeyInputAction.Up ? KEYEVENTF_KEYUP : 0;
            var single = new[]
            {
                new INPUT { type = INPUT_KEYBOARD, u = new INPUT_UNION { ki = new KEYBDINPUT { wVk = k.VkCode, dwFlags = flags } } }
            };
            SendInput(1, single, Marshal.SizeOf<INPUT>());
        }

        private void InjectScroll(in ScrollInputPacket s)
        {
            var (x, y) = _mapper.MapNormalized(s.NormX, s.NormY);
            SetCursorPos(x, y);

            if (s.DeltaY != 0)
            {
                var wheel = new[] { new INPUT { type = INPUT_MOUSE, u = new INPUT_UNION { mi = new MOUSEINPUT { mouseData = s.DeltaY, dwFlags = MOUSEEVENTF_WHEEL } } } };
                SendInput(1, wheel, Marshal.SizeOf<INPUT>());
            }
            if (s.DeltaX != 0)
            {
                var hwheel = new[] { new INPUT { type = INPUT_MOUSE, u = new INPUT_UNION { mi = new MOUSEINPUT { mouseData = s.DeltaX, dwFlags = MOUSEEVENTF_HWHEEL } } } };
                SendInput(1, hwheel, Marshal.SizeOf<INPUT>());
            }
        }

        private void SafeInject(IntPtr device, POINTER_TYPE_INFO[] buffer, uint count)
        {
            if (!InjectSyntheticPointerInput(device, buffer, count))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 5 && !_loggedUipiHint) // ERROR_ACCESS_DENIED (UIPI elevated window)
                {
                    _loggedUipiHint = true;
                    _logCallback?.Invoke("WARN", "Pointer injection blocked by UIPI on an elevated window.");
                }
            }
        }

        public void ReleaseAllActiveContacts()
        {
            lock (_injectLock)
            {
                try
                {
                    if (_penActive && _penDevice != IntPtr.Zero)
                    {
                        var (sx, sy) = _mapper.DesktopToSyntheticPointer(_lastPenDesktopX, _lastPenDesktopY);
                var pt = new POINT { X = sx, Y = sy };
                        _singleBuf[0] = new POINTER_TYPE_INFO
                        {
                            type = PT_PEN,
                            penInfo = new POINTER_PEN_INFO
                            {
                                pointerInfo = new POINTER_INFO
                                {
                                    pointerType = PT_PEN,
                                    pointerId = 0,
                                    pointerFlags = POINTER_FLAG_PRIMARY | (_penInContact ? (POINTER_FLAG_CANCELED | POINTER_FLAG_UP) : POINTER_FLAG_UPDATE),
                                    ptPixelLocation = pt,
                                    ptPixelLocationRaw = pt,
                                    ButtonChangeType = _penInContact ? POINTER_CHANGE_FIRSTBUTTON_UP : POINTER_CHANGE_NONE
                                },
                                penMask = PEN_MASK_PRESSURE,
                                pressure = 0
                            }
                        };
                        InjectSyntheticPointerInput(_penDevice, _singleBuf, 1);
                        _penActive = false;
                        _penInContact = false;
                        _touchTracker.NotifyPenState(inRange: false, Environment.TickCount64);
                    }

                    var canceled = _touchTracker.ReleaseAllAsCanceled();
                    if (canceled.Count > 0)
                    {
                        InjectTouchActions(canceled);
                    }
                }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseAllActiveContacts();

            if (_penDevice != IntPtr.Zero)
            {
                DestroySyntheticPointerDevice(_penDevice);
                _penDevice = IntPtr.Zero;
            }
            if (_touchDevice != IntPtr.Zero)
            {
                DestroySyntheticPointerDevice(_touchDevice);
                _touchDevice = IntPtr.Zero;
            }
        }
    }
}
