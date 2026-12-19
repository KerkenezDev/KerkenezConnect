using System;
using System.Diagnostics;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services
{
    public enum ToastIcon
    {
        None = 0,
        Info = 1,
        Warning = 2,
        Error = 3
    }

    /// <summary>
    /// Pure decoupled notification broker between the headless daemon and any attached UI/Tray host.
    /// Has zero direct dependency on WinForms controls or UI dialogs.
    /// </summary>
    public static class NotificationService
    {
        public static event Action<string, string, ToastIcon>? BalloonRequested;
        public static event Action<string, string, string?, string?, bool, Action?>? DesktopToastRequested;
        public static Action<SidebarTab?>? OpenUiAction { get; set; }
        private static Action? _lastBalloonClickAction;

        public static void InvokeBalloonClicked()
        {
            var cb = _lastBalloonClickAction;
            _lastBalloonClickAction = null;
            cb?.Invoke();
        }

        public static void ShowToast(
            string title,
            string message,
            string? appName = null,
            ToastIcon icon = ToastIcon.Info,
            bool isQuiet = false,
            bool isPersistent = false,
            string? deviceId = null,
            string? deviceName = null)
        {
            try
            {
                if (DaemonIpcService.IsUiSubprocess)
                {
                    DaemonIpcService.SendCommand(new Models.DaemonIpcCommand
                    {
                        Command = "show_toast",
                        ExtraId = title,
                        Text = message
                    });
                    return;
                }

                if (isQuiet || isPersistent)
                {
                    DesktopToastRequested?.Invoke(
                        title,
                        message,
                        appName,
                        deviceName,
                        isPersistent,
                        () => OpenUiAction?.Invoke(SidebarTab.Notifications));
                    return;
                }

                _lastBalloonClickAction = () => OpenUiAction?.Invoke(SidebarTab.Notifications);
                string header = string.IsNullOrWhiteSpace(appName) ? title : $"[{appName}] {title}";
                BalloonRequested?.Invoke(header, message, icon);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NotificationService] Error showing toast: {ex.Message}");
            }
        }

        public static void ShowBatteryAlert(string deviceName, int percent, bool isQuiet = false)
        {
            ShowToast(
                $"Low Battery Alert ({percent}%)",
                $"{deviceName}'s battery has dropped to {percent}%. Please connect to a charger.",
                "Kerkenez Connect",
                ToastIcon.Warning,
                isQuiet: isQuiet,
                deviceName: deviceName);
        }

        public static void ShowPairingPrompt(string deviceName, string verificationKey)
        {
            ShowToast(
                "Incoming Pairing Request",
                $"{deviceName} wants to pair.\r\nVerification Key: {verificationKey}",
                "Kerkenez Connect",
                ToastIcon.Info,
                isQuiet: false,
                isPersistent: true,
                deviceName: deviceName);
        }
    }
}

