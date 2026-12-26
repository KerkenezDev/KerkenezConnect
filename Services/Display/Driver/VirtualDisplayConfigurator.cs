using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace KerkenezConnect.Services.Display.Driver
{
    public readonly record struct VirtualDisplayInfo(string GdiDeviceName, int Left, int Top, int Width, int Height, int RefreshHz, int RotationDegrees);

    public readonly record struct DisplayTargetIdentity(uint AdapterLowPart, int AdapterHighPart, uint TargetId, string MonitorDevicePath);

    public readonly record struct ResolvedDisplayTopology(
        string GdiDeviceName,
        int Left,
        int Top,
        int Width,
        int Height,
        int RefreshHz,
        int RotationDegrees,
        int VirtualLeft,
        int VirtualTop,
        int VirtualWidth,
        int VirtualHeight,
        bool IsCloned,
        DisplayTargetIdentity? Target);

    /// <summary>
    /// Identifies the active MttVDD virtual monitor, enforces exact negotiated resolution/Hz,
    /// applies recommended logical DPI scaling, and manages Extend/Mirror topology.
    /// </summary>
    public static class VirtualDisplayConfigurator
    {
        public static readonly int[] DpiScaleTable = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };

        public static async Task<string?> WaitForVirtualDisplayAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                string? found = FindMttVddGdiDeviceName();
                if (!string.IsNullOrEmpty(found))
                {
                    return found;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
            return FindMttVddGdiDeviceName();
        }

        public static string? FindMttVddGdiDeviceName()
        {
            // First try EnumDisplayDevicesW matching "Virtual Display Driver" / "MttVDD"
            for (uint i = 0; i < 32; i++)
            {
                var dd = new VddNativeInterop.DISPLAY_DEVICEW { cb = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAY_DEVICEW>() };
                if (!VddNativeInterop.EnumDisplayDevicesW(null, i, ref dd, 0)) break;

                if ((dd.StateFlags & VddNativeInterop.DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;

                bool matches =
                    (dd.DeviceString?.Contains("Virtual Display Driver", StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (dd.DeviceString?.Contains("MttVDD", StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (dd.DeviceID?.Contains("MttVDD", StringComparison.OrdinalIgnoreCase) ?? false);

                if (matches)
                {
                    return dd.DeviceName;
                }

                // Also inspect attached monitor ID
                var mon = new VddNativeInterop.DISPLAY_DEVICEW { cb = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAY_DEVICEW>() };
                if (VddNativeInterop.EnumDisplayDevicesW(dd.DeviceName, 0, ref mon, 0))
                {
                    if ((mon.DeviceID?.Contains("MTT1337", StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (mon.DeviceString?.Contains("MttVDD", StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        return dd.DeviceName;
                    }
                }
            }

            // Fallback: QueryDisplayConfig target friendly name
            try
            {
                if (VddNativeInterop.GetDisplayConfigBufferSizes(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) == 0 && pathCount > 0)
                {
                    var paths = new VddNativeInterop.DISPLAYCONFIG_PATH_INFO[pathCount];
                    var modes = new VddNativeInterop.DISPLAYCONFIG_MODE_INFO[modeCount];
                    if (VddNativeInterop.QueryDisplayConfig(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) == 0)
                    {
                        for (int i = 0; i < pathCount; i++)
                        {
                            var targetName = new VddNativeInterop.DISPLAYCONFIG_TARGET_DEVICE_NAME
                            {
                                header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                                {
                                    type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                                    size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                                    adapterId = paths[i].targetInfo.adapterId,
                                    id = paths[i].targetInfo.id
                                }
                            };
                            if (VddNativeInterop.DisplayConfigGetDeviceInfo(ref targetName) == 0 &&
                                ((targetName.monitorFriendlyDeviceName?.Contains("VDD", StringComparison.OrdinalIgnoreCase) ?? false) ||
                                 (targetName.monitorDevicePath?.Contains("MTT", StringComparison.OrdinalIgnoreCase) ?? false)))
                            {
                                var srcName = new VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME
                                {
                                    header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                                    {
                                        type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                                        size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                                        adapterId = paths[i].sourceInfo.adapterId,
                                        id = paths[i].sourceInfo.id
                                    }
                                };
                                if (VddNativeInterop.DisplayConfigGetDeviceInfo(ref srcName) == 0 && !string.IsNullOrEmpty(srcName.viewGdiDeviceName))
                                {
                                    return srcName.viewGdiDeviceName;
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        public static (int Left, int Top, int Width, int Height) GetVirtualScreenBounds()
        {
            int left = VddNativeInterop.GetSystemMetrics(VddNativeInterop.SM_XVIRTUALSCREEN);
            int top = VddNativeInterop.GetSystemMetrics(VddNativeInterop.SM_YVIRTUALSCREEN);
            int width = VddNativeInterop.GetSystemMetrics(VddNativeInterop.SM_CXVIRTUALSCREEN);
            int height = VddNativeInterop.GetSystemMetrics(VddNativeInterop.SM_CYVIRTUALSCREEN);
            return (left, top, width, height);
        }

        public static DisplayTargetIdentity? PinTargetIdentityForGdiDevice(string gdiDeviceName)
        {
            if (string.IsNullOrWhiteSpace(gdiDeviceName)) return null;
            try
            {
                if (VddNativeInterop.GetDisplayConfigBufferSizes(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
                {
                    return null;
                }

                var paths = new VddNativeInterop.DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new VddNativeInterop.DISPLAYCONFIG_MODE_INFO[modeCount];
                if (VddNativeInterop.QueryDisplayConfig(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                {
                    return null;
                }

                DisplayTargetIdentity? firstMatch = null;
                for (int i = 0; i < pathCount; i++)
                {
                    string? srcGdi = GetSourceGdiName(paths[i].sourceInfo);
                    if (!string.Equals(srcGdi, gdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;

                    var targetName = GetTargetDeviceName(paths[i].targetInfo);
                    string path = targetName?.monitorDevicePath ?? string.Empty;
                    string friendly = targetName?.monitorFriendlyDeviceName ?? string.Empty;
                    var id = new DisplayTargetIdentity(
                        paths[i].targetInfo.adapterId.LowPart,
                        paths[i].targetInfo.adapterId.HighPart,
                        paths[i].targetInfo.id,
                        path);

                    if (IsVddTarget(friendly, path))
                    {
                        return id;
                    }
                    firstMatch ??= id;
                }

                return firstMatch;
            }
            catch
            {
                return null;
            }
        }

        public static ResolvedDisplayTopology? ResolveLiveTopology(DisplayTargetIdentity? pinnedTarget, string? fallbackGdiDeviceName)
        {
            var (vl, vt, vw, vh) = GetVirtualScreenBounds();

            try
            {
                if (VddNativeInterop.GetDisplayConfigBufferSizes(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) == 0 && pathCount > 0)
                {
                    var paths = new VddNativeInterop.DISPLAYCONFIG_PATH_INFO[pathCount];
                    var modes = new VddNativeInterop.DISPLAYCONFIG_MODE_INFO[modeCount];
                    if (VddNativeInterop.QueryDisplayConfig(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) == 0)
                    {
                        int matchedIdx = -1;
                        DisplayTargetIdentity? matchedTarget = null;

                        // 1. Exact pinned target identity (Adapter LUID + TargetId, or MonitorDevicePath)
                        if (pinnedTarget.HasValue)
                        {
                            var pt = pinnedTarget.Value;
                            for (int i = 0; i < pathCount; i++)
                            {
                                var ti = paths[i].targetInfo;
                                bool idMatch = ti.adapterId.LowPart == pt.AdapterLowPart &&
                                               ti.adapterId.HighPart == pt.AdapterHighPart &&
                                               ti.id == pt.TargetId;
                                if (idMatch)
                                {
                                    var tn = GetTargetDeviceName(ti);
                                    matchedIdx = i;
                                    matchedTarget = new DisplayTargetIdentity(ti.adapterId.LowPart, ti.adapterId.HighPart, ti.id, tn?.monitorDevicePath ?? pt.MonitorDevicePath);
                                    break;
                                }
                            }

                            if (matchedIdx < 0 && !string.IsNullOrWhiteSpace(pt.MonitorDevicePath))
                            {
                                for (int i = 0; i < pathCount; i++)
                                {
                                    var ti = paths[i].targetInfo;
                                    var tn = GetTargetDeviceName(ti);
                                    if (tn.HasValue && string.Equals(tn.Value.monitorDevicePath, pt.MonitorDevicePath, StringComparison.OrdinalIgnoreCase))
                                    {
                                        matchedIdx = i;
                                        matchedTarget = new DisplayTargetIdentity(ti.adapterId.LowPart, ti.adapterId.HighPart, ti.id, tn.Value.monitorDevicePath ?? string.Empty);
                                        break;
                                    }
                                }
                            }
                        }

                        // 2. Fallback match by GDI device name (preferring VDD/MTT target if cloned)
                        if (matchedIdx < 0 && !string.IsNullOrWhiteSpace(fallbackGdiDeviceName))
                        {
                            int firstGdiIdx = -1;
                            DisplayTargetIdentity? firstGdiTarget = null;
                            for (int i = 0; i < pathCount; i++)
                            {
                                string? srcGdi = GetSourceGdiName(paths[i].sourceInfo);
                                if (!string.Equals(srcGdi, fallbackGdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;

                                var ti = paths[i].targetInfo;
                                var tn = GetTargetDeviceName(ti);
                                string path = tn?.monitorDevicePath ?? string.Empty;
                                string friendly = tn?.monitorFriendlyDeviceName ?? string.Empty;
                                var id = new DisplayTargetIdentity(ti.adapterId.LowPart, ti.adapterId.HighPart, ti.id, path);

                                if (IsVddTarget(friendly, path))
                                {
                                    matchedIdx = i;
                                    matchedTarget = id;
                                    break;
                                }
                                if (firstGdiIdx < 0)
                                {
                                    firstGdiIdx = i;
                                    firstGdiTarget = id;
                                }
                            }
                            if (matchedIdx < 0 && firstGdiIdx >= 0)
                            {
                                matchedIdx = firstGdiIdx;
                                matchedTarget = firstGdiTarget;
                            }
                        }

                        // 3. Final fallback: find any active VDD/MTT target (handles GDI renumbering on Win+P switch)
                        if (matchedIdx < 0)
                        {
                            for (int i = 0; i < pathCount; i++)
                            {
                                var ti = paths[i].targetInfo;
                                var tn = GetTargetDeviceName(ti);
                                if (tn.HasValue && IsVddTarget(tn.Value.monitorFriendlyDeviceName, tn.Value.monitorDevicePath))
                                {
                                    matchedIdx = i;
                                    matchedTarget = new DisplayTargetIdentity(ti.adapterId.LowPart, ti.adapterId.HighPart, ti.id, tn.Value.monitorDevicePath ?? string.Empty);
                                    break;
                                }
                            }
                        }

                        if (matchedIdx >= 0)
                        {
                            var mp = paths[matchedIdx];
                            string? gdiName = GetSourceGdiName(mp.sourceInfo) ?? fallbackGdiDeviceName;
                            if (!string.IsNullOrWhiteSpace(gdiName))
                            {
                                int sharedSourceCount = 0;
                                for (int i = 0; i < pathCount; i++)
                                {
                                    if (paths[i].sourceInfo.adapterId.LowPart == mp.sourceInfo.adapterId.LowPart &&
                                        paths[i].sourceInfo.adapterId.HighPart == mp.sourceInfo.adapterId.HighPart &&
                                        paths[i].sourceInfo.id == mp.sourceInfo.id)
                                    {
                                        sharedSourceCount++;
                                    }
                                }
                                bool isCloned = sharedSourceCount > 1;

                                var devInfo = QueryDisplayInfo(gdiName);
                                int left = devInfo?.Left ?? 0;
                                int top = devInfo?.Top ?? 0;
                                int width = devInfo?.Width ?? 0;
                                int height = devInfo?.Height ?? 0;
                                int refreshHz = devInfo?.RefreshHz ?? 0;
                                int rotationDeg = devInfo?.RotationDegrees ?? 0;

                                uint srcModeIdx = mp.sourceInfo.modeInfoIdx;
                                if (srcModeIdx < modeCount &&
                                    modes[srcModeIdx].infoType == VddNativeInterop.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE &&
                                    modes[srcModeIdx].unionData is { Length: >= 20 } ud)
                                {
                                    int smW = (int)BitConverter.ToUInt32(ud, 0);
                                    int smH = (int)BitConverter.ToUInt32(ud, 4);
                                    int smX = BitConverter.ToInt32(ud, 12);
                                    int smY = BitConverter.ToInt32(ud, 16);
                                    if (smW > 0 && smH > 0)
                                    {
                                        left = smX;
                                        top = smY;
                                        width = smW;
                                        height = smH;
                                    }
                                }

                                if (width > 0 && height > 0)
                                {
                                    return new ResolvedDisplayTopology(
                                        gdiName, left, top, width, height, refreshHz, rotationDeg,
                                        vl, vt, vw, vh, isCloned, matchedTarget);
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(fallbackGdiDeviceName))
            {
                var info = QueryDisplayInfo(fallbackGdiDeviceName);
                if (info.HasValue)
                {
                    var d = info.Value;
                    return new ResolvedDisplayTopology(
                        d.GdiDeviceName, d.Left, d.Top, d.Width, d.Height, d.RefreshHz, d.RotationDegrees,
                        vl, vt, vw, vh, IsCloned: false, pinnedTarget);
                }
            }

            return null;
        }

        private static bool IsVddTarget(string? friendlyName, string? devicePath) =>
            (friendlyName?.Contains("VDD", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (devicePath?.Contains("MTT", StringComparison.OrdinalIgnoreCase) ?? false);

        private static string? GetSourceGdiName(VddNativeInterop.DISPLAYCONFIG_PATH_SOURCE_INFO srcInfo)
        {
            var srcName = new VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME
            {
                header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                    size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                    adapterId = srcInfo.adapterId,
                    id = srcInfo.id
                }
            };
            return VddNativeInterop.DisplayConfigGetDeviceInfo(ref srcName) == 0 && !string.IsNullOrEmpty(srcName.viewGdiDeviceName)
                ? srcName.viewGdiDeviceName
                : null;
        }

        private static VddNativeInterop.DISPLAYCONFIG_TARGET_DEVICE_NAME? GetTargetDeviceName(VddNativeInterop.DISPLAYCONFIG_PATH_TARGET_INFO targetInfo)
        {
            var targetName = new VddNativeInterop.DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = targetInfo.adapterId,
                    id = targetInfo.id
                }
            };
            return VddNativeInterop.DisplayConfigGetDeviceInfo(ref targetName) == 0 ? targetName : null;
        }

        public static bool ApplyExactDisplayMode(string gdiDeviceName, int width, int height, int refreshHz)
        {
            var dm = new VddNativeInterop.DEVMODEW
            {
                dmSize = (ushort)Marshal.SizeOf<VddNativeInterop.DEVMODEW>()
            };

            if (!VddNativeInterop.EnumDisplaySettingsW(gdiDeviceName, VddNativeInterop.ENUM_CURRENT_SETTINGS, ref dm))
            {
                return false;
            }

            if (dm.dmPelsWidth == (uint)width && dm.dmPelsHeight == (uint)height && dm.dmDisplayFrequency == (uint)refreshHz)
            {
                return true;
            }

            dm.dmPelsWidth = (uint)width;
            dm.dmPelsHeight = (uint)height;
            dm.dmDisplayFrequency = (uint)refreshHz;
            dm.dmFields = VddNativeInterop.DM_PELSWIDTH | VddNativeInterop.DM_PELSHEIGHT | VddNativeInterop.DM_DISPLAYFREQUENCY;

            int res = VddNativeInterop.ChangeDisplaySettingsExW(gdiDeviceName, ref dm, IntPtr.Zero, VddNativeInterop.CDS_UPDATEREGISTRY, IntPtr.Zero);
            return res == VddNativeInterop.DISP_CHANGE_SUCCESSFUL;
        }

        public static VirtualDisplayInfo? QueryDisplayInfo(string gdiDeviceName)
        {
            var dm = new VddNativeInterop.DEVMODEW
            {
                dmSize = (ushort)Marshal.SizeOf<VddNativeInterop.DEVMODEW>()
            };
            if (!VddNativeInterop.EnumDisplaySettingsW(gdiDeviceName, VddNativeInterop.ENUM_CURRENT_SETTINGS, ref dm))
            {
                return null;
            }

            int rot = dm.dmDisplayOrientation switch
            {
                1 => 90,
                2 => 180,
                3 => 270,
                _ => 0
            };

            return new VirtualDisplayInfo(gdiDeviceName, dm.dmPositionX, dm.dmPositionY, (int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency, rot);
        }

        public static List<int> EnumerateSupportedRefreshRates(string gdiDeviceName, int width, int height)
        {
            var rates = new HashSet<int>();
            var dm = new VddNativeInterop.DEVMODEW { dmSize = (ushort)Marshal.SizeOf<VddNativeInterop.DEVMODEW>() };
            for (int i = 0; VddNativeInterop.EnumDisplaySettingsW(gdiDeviceName, i, ref dm); i++)
            {
                if (dm.dmPelsWidth == (uint)width && dm.dmPelsHeight == (uint)height && dm.dmDisplayFrequency > 0)
                {
                    rates.Add((int)dm.dmDisplayFrequency);
                }
            }
            var list = new List<int>(rates);
            list.Sort((a, b) => b.CompareTo(a));
            return list;
        }

        public static int ComputeRelativeDpiStep(int targetScalePercent, int minScaleRel, int curScaleRel, int maxScaleRel)
        {
            int targetIdx = FindNearestDpiIndex(targetScalePercent);
            // Recommended scale index is estimated from curScaleRel and current assumption; keep safely clamped.
            int recommendedIdx = Math.Clamp(targetIdx - curScaleRel, 0, DpiScaleTable.Length - 1);
            int rel = targetIdx - recommendedIdx;
            return Math.Clamp(rel, minScaleRel, maxScaleRel);
        }

        public static int FindNearestDpiIndex(int scalePercent)
        {
            int bestIdx = 0;
            int bestDiff = int.MaxValue;
            for (int i = 0; i < DpiScaleTable.Length; i++)
            {
                int diff = Math.Abs(DpiScaleTable[i] - scalePercent);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        public static int ResolveDpiScalePercentFromRelative(int minScaleRel, int curScaleRel)
        {
            int recommendedIdx = Math.Clamp(-minScaleRel, 0, DpiScaleTable.Length - 1);
            int curIdx = Math.Clamp(recommendedIdx + curScaleRel, 0, DpiScaleTable.Length - 1);
            return DpiScaleTable[curIdx];
        }

        public static int? SelectInitialDpiScale(
            int? savedWindowsScale,
            int androidRecommendedScale,
            bool androidExplicit,
            int? currentWindowsScale)
        {
            if (androidExplicit && androidRecommendedScale >= 100)
            {
                return androidRecommendedScale;
            }
            if (savedWindowsScale is >= 100)
            {
                return savedWindowsScale.Value;
            }
            if (currentWindowsScale is > 100)
            {
                return null;
            }
            if (androidRecommendedScale >= 100)
            {
                return androidRecommendedScale;
            }
            return null;
        }

        public static int? TryGetDpiScalePercent(string gdiDeviceName)
        {
            if (string.IsNullOrWhiteSpace(gdiDeviceName)) return null;
            try
            {
                if (VddNativeInterop.GetDisplayConfigBufferSizes(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
                {
                    return null;
                }
                var paths = new VddNativeInterop.DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new VddNativeInterop.DISPLAYCONFIG_MODE_INFO[modeCount];
                if (VddNativeInterop.QueryDisplayConfig(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                {
                    return null;
                }

                for (int i = 0; i < pathCount; i++)
                {
                    var srcName = new VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME
                    {
                        header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                            size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                            adapterId = paths[i].sourceInfo.adapterId,
                            id = paths[i].sourceInfo.id
                        }
                    };
                    if (VddNativeInterop.DisplayConfigGetDeviceInfo(ref srcName) != 0) continue;
                    if (!string.Equals(srcName.viewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;

                    var getDpi = new VddNativeInterop.DISPLAYCONFIG_SOURCE_DPI_SCALE_GET
                    {
                        header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_DPI_SCALE,
                            size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_SOURCE_DPI_SCALE_GET>(),
                            adapterId = paths[i].sourceInfo.adapterId,
                            id = paths[i].sourceInfo.id
                        }
                    };
                    if (VddNativeInterop.DisplayConfigGetDeviceInfo(ref getDpi) != 0) return null;

                    return ResolveDpiScalePercentFromRelative(getDpi.minScaleRel, getDpi.curScaleRel);
                }
            }
            catch { }
            return null;
        }

        public static bool ApplyDpiScale(string gdiDeviceName, int targetScalePercent)
        {
            try
            {
                if (VddNativeInterop.GetDisplayConfigBufferSizes(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
                {
                    return false;
                }
                var paths = new VddNativeInterop.DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new VddNativeInterop.DISPLAYCONFIG_MODE_INFO[modeCount];
                if (VddNativeInterop.QueryDisplayConfig(VddNativeInterop.QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                {
                    return false;
                }

                for (int i = 0; i < pathCount; i++)
                {
                    var srcName = new VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME
                    {
                        header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                            size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                            adapterId = paths[i].sourceInfo.adapterId,
                            id = paths[i].sourceInfo.id
                        }
                    };
                    if (VddNativeInterop.DisplayConfigGetDeviceInfo(ref srcName) != 0) continue;
                    if (!string.Equals(srcName.viewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;

                    var getDpi = new VddNativeInterop.DISPLAYCONFIG_SOURCE_DPI_SCALE_GET
                    {
                        header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_GET_DPI_SCALE,
                            size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_SOURCE_DPI_SCALE_GET>(),
                            adapterId = paths[i].sourceInfo.adapterId,
                            id = paths[i].sourceInfo.id
                        }
                    };
                    if (VddNativeInterop.DisplayConfigGetDeviceInfo(ref getDpi) != 0) return false;

                    int targetIdx = FindNearestDpiIndex(targetScalePercent);
                    // Estimate recommended index as: -minScaleRel (since minScaleRel is negative offset from recommended to 100%)
                    int recommendedIdx = Math.Clamp(-getDpi.minScaleRel, 0, DpiScaleTable.Length - 1);
                    int rel = Math.Clamp(targetIdx - recommendedIdx, getDpi.minScaleRel, getDpi.maxScaleRel);

                    var setDpi = new VddNativeInterop.DISPLAYCONFIG_SOURCE_DPI_SCALE_SET
                    {
                        header = new VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = VddNativeInterop.DISPLAYCONFIG_DEVICE_INFO_SET_DPI_SCALE,
                            size = (uint)Marshal.SizeOf<VddNativeInterop.DISPLAYCONFIG_SOURCE_DPI_SCALE_SET>(),
                            adapterId = paths[i].sourceInfo.adapterId,
                            id = paths[i].sourceInfo.id
                        },
                        scaleRel = rel
                    };
                    return VddNativeInterop.DisplayConfigSetDeviceInfo(ref setDpi) == 0;
                }
            }
            catch { }
            return false;
        }

        public static bool SetTopology(string topology)
        {
            uint flag = string.Equals(topology, "mirror", StringComparison.OrdinalIgnoreCase)
                ? VddNativeInterop.SDC_TOPOLOGY_CLONE
                : VddNativeInterop.SDC_TOPOLOGY_EXTEND;
            return VddNativeInterop.SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, VddNativeInterop.SDC_APPLY | flag) == 0;
        }
    }
}
