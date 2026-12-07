using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;

namespace KerkenezConnect.Plugins
{
    public class PingPlugin : IPlugin
    {
        private static readonly string[] _supportedTypes = { "kdeconnect.ping" };

        public string PluginId => "kdeconnect.ping";
        public IEnumerable<string> SupportedPacketTypes => _supportedTypes;

        public Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId)
        {
            string message = rawBody.TryGetProperty("message", out var msgProp) ? msgProp.GetString() ?? "" : "";

            EventBus.Publish(new PingReceivedEvent(session.DeviceId, message));
            EventBus.Publish(new LogMessageEvent("INFO", "PING", $"Ping received from {session.DeviceName}: '{message}'"));

            NotificationService.ShowToast(
                $"Ping from {session.DeviceName}",
                string.IsNullOrWhiteSpace(message) ? "Ping received!" : message,
                "Kerkenez Connect",
                ToastIcon.Info);

            return Task.CompletedTask;
        }

        public Task SendPingAsync(DeviceSession session, string? message = null)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "send_ping",
                    DeviceId = session.DeviceId,
                    Text = message ?? "Ping from Kerkenez Connect"
                });
                return Task.CompletedTask;
            }

            return session.SendPacketAsync("kdeconnect.ping", new PingBody { Message = message ?? "Ping from Kerkenez Connect" });
        }

        public void Dispose()
        {
        }
    }
}

