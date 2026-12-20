using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Display.Driver
{
    /// <summary>
    /// Generates sanitized vdd_settings.xml matching upstream VirtualDrivers/Virtual-Display-Driver (MttVDD 26.12.3+).
    /// Enforces exact mode hygiene (KT-58): empty &lt;global /&gt;, negotiated mode at index 0, and zero file logging (KT-62).
    /// </summary>
    public static class VddSettingsXmlBuilder
    {
        public const int MinWidth = 320;
        public const int MaxWidth = 7680;
        public const int MinHeight = 240;
        public const int MaxHeight = 4320;
        public const int MinRefreshHz = 24;
        public const int MaxRefreshHz = 240;

        public static bool ValidateEnableRequest(DisplayBrokerRequest req, out string? error)
        {
            error = null;
            if (req.Width < MinWidth || req.Width > MaxWidth)
            {
                error = $"Width {req.Width} is outside allowed range ({MinWidth}..{MaxWidth}).";
                return false;
            }
            if (req.Height < MinHeight || req.Height > MaxHeight)
            {
                error = $"Height {req.Height} is outside allowed range ({MinHeight}..{MaxHeight}).";
                return false;
            }
            if (req.RefreshHz < MinRefreshHz || req.RefreshHz > MaxRefreshHz)
            {
                error = $"Refresh rate {req.RefreshHz} Hz is outside allowed range ({MinRefreshHz}..{MaxRefreshHz}).";
                return false;
            }
            return true;
        }

        public static string Build(
            int width,
            int height,
            int refreshHz,
            IEnumerable<int>? fallbackRefreshRates = null,
            bool enableHdr = false,
            bool hardwareCursor = false)
        {
            if (width < MinWidth || width > MaxWidth) throw new ArgumentOutOfRangeException(nameof(width));
            if (height < MinHeight || height > MaxHeight) throw new ArgumentOutOfRangeException(nameof(height));
            if (refreshHz < MinRefreshHz || refreshHz > MaxRefreshHz) throw new ArgumentOutOfRangeException(nameof(refreshHz));

            int evenWidth = width & ~1;
            int evenHeight = height & ~1;

            var rates = new List<int> { refreshHz };
            if (fallbackRefreshRates != null)
            {
                foreach (int r in fallbackRefreshRates.Distinct().OrderByDescending(x => x))
                {
                    if (r >= MinRefreshHz && r <= MaxRefreshHz && r != refreshHz)
                    {
                        rates.Add(r);
                    }
                }
            }

            string hdrStr = enableHdr ? "true" : "false";
            string hwCurStr = hardwareCursor ? "true" : "false";

            var sb = new StringBuilder(1536);
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.AppendLine("<vdd_settings>");
            sb.AppendLine("  <monitors>");
            sb.AppendLine("    <count>1</count>");
            sb.AppendLine("  </monitors>");
            sb.AppendLine("  <gpu>");
            sb.AppendLine("    <friendlyname>default</friendlyname>");
            sb.AppendLine("  </gpu>");
            // Empty <global /> prevents MttVDD from emitting bogus 165/240 Hz Cartesian-product modes (KT-58).
            sb.AppendLine("  <global />");
            sb.AppendLine("  <resolutions>");
            foreach (int r in rates)
            {
                sb.AppendLine("    <resolution>");
                sb.Append("      <width>").Append(evenWidth).AppendLine("</width>");
                sb.Append("      <height>").Append(evenHeight).AppendLine("</height>");
                sb.Append("      <refresh_rate>").Append(r).AppendLine("</refresh_rate>");
                sb.AppendLine("    </resolution>");
            }
            sb.AppendLine("  </resolutions>");
            sb.AppendLine("  <logging>");
            sb.AppendLine("    <SendLogsThroughPipe>false</SendLogsThroughPipe>");
            sb.AppendLine("    <logging>false</logging>");
            sb.AppendLine("    <debuglogging>false</debuglogging>");
            sb.AppendLine("  </logging>");
            sb.AppendLine("  <colour>");
            sb.Append("    <SDR10bit>").Append(hdrStr).AppendLine("</SDR10bit>");
            sb.Append("    <HDRPlus>").Append(hdrStr).AppendLine("</HDRPlus>");
            sb.AppendLine("    <ColourFormat>RGB</ColourFormat>");
            sb.AppendLine("  </colour>");
            sb.AppendLine("  <cursor>");
            sb.Append("    <HardwareCursor>").Append(hwCurStr).AppendLine("</HardwareCursor>");
            sb.AppendLine("    <CursorMaxX>128</CursorMaxX>");
            sb.AppendLine("    <CursorMaxY>128</CursorMaxY>");
            sb.AppendLine("    <AlphaCursorSupport>true</AlphaCursorSupport>");
            sb.AppendLine("    <XorCursorSupportLevel>2</XorCursorSupportLevel>");
            sb.AppendLine("  </cursor>");
            sb.AppendLine("  <edid>");
            sb.AppendLine("    <CustomEdid>false</CustomEdid>");
            sb.AppendLine("    <CustomDisplayId>false</CustomDisplayId>");
            sb.AppendLine("    <PreventSpoof>false</PreventSpoof>");
            sb.AppendLine("    <EdidCeaOverride>false</EdidCeaOverride>");
            sb.AppendLine("  </edid>");
            sb.AppendLine("  <iddcx>");
            sb.AppendLine("    <D3D12SwapChain>true</D3D12SwapChain>");
            sb.AppendLine("    <VirtualI2c>false</VirtualI2c>");
            sb.AppendLine("    <StaticDesktopReencodeFrameCount>0</StaticDesktopReencodeFrameCount>");
            sb.AppendLine("  </iddcx>");
            sb.AppendLine("  <edid_integration>");
            sb.AppendLine("    <enabled>false</enabled>");
            sb.AppendLine("  </edid_integration>");
            sb.AppendLine("  <auto_resolutions>");
            sb.AppendLine("    <enabled>false</enabled>");
            sb.AppendLine("  </auto_resolutions>");
            sb.AppendLine("  <color_advanced>");
            sb.AppendLine("    <bit_depth_management>");
            sb.AppendLine("      <auto_select_from_color_space>false</auto_select_from_color_space>");
            sb.AppendLine("      <force_bit_depth>8</force_bit_depth>");
            sb.AppendLine("      <fp16_surface_support>true</fp16_surface_support>");
            sb.AppendLine("    </bit_depth_management>");
            sb.AppendLine("    <color_format_extended>");
            sb.AppendLine("      <sdr_white_level>80.0</sdr_white_level>");
            sb.AppendLine("    </color_format_extended>");
            sb.AppendLine("  </color_advanced>");
            sb.AppendLine("</vdd_settings>");
            return sb.ToString();
        }
    }
}
