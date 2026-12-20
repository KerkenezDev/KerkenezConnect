using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Display.Transport
{
    public sealed class DisplaySessionEndpoints : IAsyncDisposable
    {
        public required string TransportId { get; init; }
        public required string ControlHost { get; init; }
        public required int ControlPort { get; init; }
        public string VideoHost { get; set; } = "127.0.0.1";
        public int VideoPort { get; set; }
        public string InputHost { get; set; } = "127.0.0.1";
        public int InputPort { get; set; }
        public bool ListenForMedia { get; set; }
        public Func<ValueTask>? CleanupAsync { get; set; }

        public async ValueTask DisposeAsync()
        {
            if (CleanupAsync != null)
            {
                try { await CleanupAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    public sealed class IncomingDisplayConnectionEventArgs : EventArgs
    {
        public required string TransportId { get; init; }
        public required System.Net.Sockets.TcpClient Client { get; init; }
        public required string RemoteIp { get; init; }
    }

    /// <summary>
    /// Modular transport abstraction for Second Display (kdisp/1).
    /// V1 implements AdbUsbDisplayTransport and LanDisplayTransport;
    /// future AoaUsbDisplayTransport (AOA + WinUSB) plugs in without modifying protocol/VDD/video/input.
    /// </summary>
    public interface IDisplayTransport : IDisposable
    {
        string TransportId { get; }
        bool IsRunning { get; }

        event Action? DeviceReadinessChanged;
        event Action<IncomingDisplayConnectionEventArgs>? IncomingConnectionReceived;

        Task StartAsync(CancellationToken ct = default);
        Task StopAsync();
        IReadOnlyList<DisplayDeviceDto> GetReadyDevices();
        Task<DisplaySessionEndpoints> OpenSessionChannelsAsync(DisplayDeviceDto device, CancellationToken ct = default);
    }
}
