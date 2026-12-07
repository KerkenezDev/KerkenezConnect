using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Pairing;
using KerkenezConnect.Services;

namespace KerkenezConnect.Plugins
{
    public class BatteryPlugin : IPlugin
    {
        private static readonly string[] _supportedTypes = { "kdeconnect.battery", "kdeconnect.battery.request" };

        public string PluginId => "kdeconnect.battery";
        public IEnumerable<string> SupportedPacketTypes => _supportedTypes;

        private readonly ConfigService _configService;
        private readonly PairingManager _pairingManager;
        private readonly TcpConnectionManager _connectionManager;

        public BatteryPlugin(
            ConfigService configService,
            PairingManager pairingManager,
            TcpConnectionManager connectionManager)
        {
            _configService = configService;
            _pairingManager = pairingManager;
            _connectionManager = connectionManager;
        }

        public async Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId)
        {
            if (packetType == "kdeconnect.battery")
            {
                int currentCharge = rawBody.TryGetProperty("currentCharge", out var chargeProp) ? chargeProp.GetInt32() : -1;
                bool isCharging = rawBody.TryGetProperty("isCharging", out var chargingProp) && chargingProp.GetBoolean();
                int thresholdEvent = rawBody.TryGetProperty("thresholdEvent", out var threshProp) ? threshProp.GetInt32() : 0;

                if (currentCharge >= 0)
                {
                    _pairingManager.UpdateBattery(session.DeviceId, currentCharge, isCharging);
                    EventBus.Publish(new BatteryStatusChangedEvent(session.DeviceId, currentCharge, isCharging, thresholdEvent));

                    // Check low battery alert threshold
                    bool devBatteryAlerts = !_pairingManager.TryGetDevice(session.DeviceId, out var dev) || dev == null || dev.EnableBatteryAlerts;
                    bool isQuiet = _configService.Settings.QuietNotifications || (dev?.QuietNotifications ?? false);

                    if (_configService.Settings.EnableBatteryMonitoring &&
                        _configService.Settings.EnableBatteryAlert &&
                        devBatteryAlerts &&
                        !isCharging &&
                        currentCharge <= _configService.Settings.LowBatteryAlertThreshold &&
                        thresholdEvent == 1)
                    {
                        NotificationService.ShowBatteryAlert(session.DeviceName, currentCharge, isQuiet);
                    }
                }
            }
            else if (packetType == "kdeconnect.battery.request")
            {
                // Send host battery status if running on battery/laptop
                await SendHostBatteryStatusAsync(session);
            }
        }

        public Task RequestBatteryStatusAsync(DeviceSession session)
        {
            return session.SendPacketAsync("kdeconnect.battery.request", new BatteryBody { Request = true });
        }

        public async Task SendHostBatteryStatusAsync(DeviceSession session)
        {
            try
            {
                if (NativeMethods.TryGetHostBatteryStatus(out int percent, out bool isCharging))
                {
                    await session.SendPacketAsync("kdeconnect.battery", new BatteryBody
                    {
                        CurrentCharge = percent,
                        IsCharging = isCharging,
                        ThresholdEvent = (percent <= 15 && !isCharging) ? 1 : 0
                    });
                }
            }
            catch { }
        }

        public void Dispose()
        {
        }
    }
}

