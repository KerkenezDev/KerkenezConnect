using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.NearbyShare
{
    public interface INearbyShareProvider
    {
        string ProtocolId { get; }
        string DisplayName { get; }
        bool SupportsFolders { get; }
        bool SupportsText { get; }
        bool SupportsVisibilityTimer { get; }

        bool IsRunning { get; }
        NearbyVisibilityMode VisibilityMode { get; }
        DateTimeOffset? VisibilityExpiresAtUtc { get; }
        int ActivePort { get; }
        string? LastError { get; }

        Task StartAsync(NearbyVisibilityMode mode, CancellationToken ct = default);
        Task StopAsync();
        Task TriggerDiscoveryScanAsync(CancellationToken ct = default);

        IReadOnlyList<NearbyPeerDto> GetPeers();
        Task<string> SendFilesAsync(string peerId, IReadOnlyList<string> paths, CancellationToken ct = default);
        Task<string> SendTextAsync(string peerId, string text, CancellationToken ct = default);
        Task RespondToIncomingAsync(string transferId, bool accept, string? pin = null);
        Task CancelTransferAsync(string transferId);

        event Action<string>? PeersChanged;
        event Action<NearbyTransferDto>? TransferUpdated;
        event Action<NearbyTransferDto>? IncomingTransferRequested;
        event Action<string>? StateChanged;
    }
}
