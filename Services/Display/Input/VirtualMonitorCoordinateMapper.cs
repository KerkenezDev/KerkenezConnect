using System;
using System.Runtime.InteropServices;
using KerkenezConnect.Services.Display.Driver;

namespace KerkenezConnect.Services.Display.Input
{
    public readonly record struct MonitorBounds(int Left, int Top, int Width, int Height)
    {
        public int Right => Left + Width;
        public int Bottom => Top + Height;
    }

    /// <summary>
    /// Maps normalized [0..65535] tablet coordinates into Windows desktop coordinates and
    /// converts them into virtual-screen-relative coordinates for InjectSyntheticPointerInput.
    /// Correctly handles negative virtual desktop offsets (left/above primary), Extend/Duplicate
    /// topology changes, rotations, mixed DPI, and 5+ monitor layouts.
    /// </summary>
    public sealed class VirtualMonitorCoordinateMapper
    {
        private readonly object _lock = new();
        private MonitorBounds _bounds;
        private MonitorBounds _virtualScreenBounds;
        private string _gdiDeviceName = string.Empty;
        private DisplayTargetIdentity? _pinnedTarget;

        public MonitorBounds Bounds
        {
            get { lock (_lock) return _bounds; }
        }

        public MonitorBounds VirtualScreenBounds
        {
            get { lock (_lock) return _virtualScreenBounds; }
        }

        public string GdiDeviceName
        {
            get { lock (_lock) return _gdiDeviceName; }
        }

        public DisplayTargetIdentity? PinnedTarget
        {
            get { lock (_lock) return _pinnedTarget; }
        }

        public VirtualMonitorCoordinateMapper(MonitorBounds initialBounds)
        {
            _bounds = initialBounds;
            _virtualScreenBounds = default;
        }

        public VirtualMonitorCoordinateMapper(MonitorBounds initialBounds, MonitorBounds virtualScreenBounds)
        {
            _bounds = initialBounds;
            _virtualScreenBounds = virtualScreenBounds;
        }

        public static VirtualMonitorCoordinateMapper ForGdiDevice(string gdiDeviceName)
        {
            var pinned = VirtualDisplayConfigurator.PinTargetIdentityForGdiDevice(gdiDeviceName);
            return ForTarget(pinned, gdiDeviceName);
        }

        public static VirtualMonitorCoordinateMapper ForTarget(DisplayTargetIdentity? pinnedTarget, string gdiDeviceName)
        {
            var mapper = new VirtualMonitorCoordinateMapper(new MonitorBounds(0, 0, 1920, 1080))
            {
                _gdiDeviceName = gdiDeviceName ?? string.Empty,
                _pinnedTarget = pinnedTarget
            };
            mapper.RefreshFromWindows(mapper.GdiDeviceName);
            return mapper;
        }

        public bool RefreshFromWindows(string gdiDeviceName)
        {
            DisplayTargetIdentity? pinned;
            lock (_lock) pinned = _pinnedTarget;

            var resolved = VirtualDisplayConfigurator.ResolveLiveTopology(pinned, gdiDeviceName);
            if (resolved.HasValue)
            {
                UpdateTopology(resolved.Value);
                return true;
            }

            if (string.IsNullOrWhiteSpace(gdiDeviceName)) return false;
            var dm = new VddNativeInterop.DEVMODEW
            {
                dmSize = (ushort)Marshal.SizeOf<VddNativeInterop.DEVMODEW>()
            };
            if (!VddNativeInterop.EnumDisplaySettingsW(gdiDeviceName, VddNativeInterop.ENUM_CURRENT_SETTINGS, ref dm))
            {
                return false;
            }
            if (dm.dmPelsWidth == 0 || dm.dmPelsHeight == 0) return false;

            var (vl, vt, vw, vh) = VirtualDisplayConfigurator.GetVirtualScreenBounds();
            lock (_lock)
            {
                _bounds = new MonitorBounds(dm.dmPositionX, dm.dmPositionY, (int)dm.dmPelsWidth, (int)dm.dmPelsHeight);
                _virtualScreenBounds = new MonitorBounds(vl, vt, vw, vh);
                _gdiDeviceName = gdiDeviceName;
            }
            return true;
        }

        public void UpdateTopology(ResolvedDisplayTopology topology)
        {
            lock (_lock)
            {
                _bounds = new MonitorBounds(topology.Left, topology.Top, topology.Width, topology.Height);
                _virtualScreenBounds = new MonitorBounds(topology.VirtualLeft, topology.VirtualTop, topology.VirtualWidth, topology.VirtualHeight);
                _gdiDeviceName = topology.GdiDeviceName;
                if (topology.Target.HasValue)
                {
                    _pinnedTarget = topology.Target;
                }
            }
        }

        public void SetBounds(MonitorBounds bounds)
        {
            lock (_lock)
            {
                _bounds = bounds;
            }
        }

        public void SetVirtualScreenBounds(MonitorBounds virtualBounds)
        {
            lock (_lock)
            {
                _virtualScreenBounds = virtualBounds;
            }
        }

        /// <summary>
        /// Maps normalized [0..65535] coordinates to Windows desktop coordinates (e.g., for SetCursorPos).
        /// </summary>
        public (int X, int Y) MapNormalized(ushort normX, ushort normY)
        {
            MonitorBounds b;
            lock (_lock) b = _bounds;

            int maxOffsetX = Math.Max(0, b.Width - 1);
            int maxOffsetY = Math.Max(0, b.Height - 1);

            int x = b.Left + (int)Math.Round((normX / 65535.0) * maxOffsetX);
            int y = b.Top + (int)Math.Round((normY / 65535.0) * maxOffsetY);

            x = Math.Clamp(x, b.Left, b.Left + maxOffsetX);
            y = Math.Clamp(y, b.Top, b.Top + maxOffsetY);
            return (x, y);
        }

        /// <summary>
        /// Converts Windows desktop coordinates to virtual-screen-relative coordinates required by
        /// InjectSyntheticPointerInput (origin is (SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN), not primary (0,0)).
        /// </summary>
        public (int X, int Y) DesktopToSyntheticPointer(int desktopX, int desktopY)
        {
            MonitorBounds vs;
            lock (_lock) vs = _virtualScreenBounds;

            if (vs.Width > 0 && vs.Height > 0)
            {
                int sx = Math.Clamp(desktopX - vs.Left, 0, Math.Max(0, vs.Width - 1));
                int sy = Math.Clamp(desktopY - vs.Top, 0, Math.Max(0, vs.Height - 1));
                return (sx, sy);
            }

            return (desktopX, desktopY);
        }

        /// <summary>
        /// Maps normalized [0..65535] tablet coordinates directly to virtual-screen-relative coordinates
        /// ready for InjectSyntheticPointerInput.
        /// </summary>
        public (int X, int Y) MapNormalizedToSyntheticPointer(ushort normX, ushort normY)
        {
            var (dx, dy) = MapNormalized(normX, normY);
            return DesktopToSyntheticPointer(dx, dy);
        }
    }
}
