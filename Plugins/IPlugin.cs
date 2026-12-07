using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezConnect.Network;

namespace KerkenezConnect.Plugins
{
    public interface IPlugin : IDisposable
    {
        string PluginId { get; }
        IEnumerable<string> SupportedPacketTypes { get; }
        Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId);
    }
}
