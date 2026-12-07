namespace KerkenezConnect.Common
{
    /// <summary>
    /// Pure helper for mapping device type identifiers to consistent icons and display labels.
    /// Zero WinForms or System.Drawing dependencies so the headless daemon remains lightweight.
    /// </summary>
    public static class DeviceIconHelper
    {
        public static string GetDeviceIcon(string? deviceType)
        {
            string normalized = deviceType?.Trim().ToLowerInvariant() ?? string.Empty;
            return normalized switch
            {
                "desktop" or "pc" or "computer" => "🖥️",
                "laptop" or "notebook" => "💻",
                "tv" => "📺",
                "tablet" => "📱",
                "phone" or "smartphone" or "mobile" => "📱",
                _ => "📱"
            };
        }

        public static string GetDeviceTypeDisplayName(string? deviceType)
        {
            string normalized = deviceType?.Trim().ToLowerInvariant() ?? string.Empty;
            return normalized switch
            {
                "desktop" or "pc" or "computer" => "Desktop",
                "laptop" or "notebook" => "Laptop",
                "tablet" => "Tablet",
                "tv" => "TV",
                "phone" or "smartphone" or "mobile" => "Phone",
                _ => "Device"
            };
        }
    }
}
