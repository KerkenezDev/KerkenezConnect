using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Raw bidirectional byte-copy bridge between an external/mTLS stream and a loopback rclone-kc.exe socket.
    /// Zero extra stream muxing: uses ArrayPool buffers and cancels both directions immediately on disconnect or kick.
    /// </summary>
    public static class RcloneTunnelBridge
    {
        private const int BufferSize = 64 * 1024;

        public static async Task BridgeStreamsAsync(
            Stream remoteStream,
            Stream loopbackStream,
            Action<long>? onBytesToRemote,
            Action<long>? onBytesFromRemote,
            CancellationToken ct)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = linkedCts.Token;

            var t1 = PumpAsync(loopbackStream, remoteStream, onBytesToRemote, linkedCts, token);
            var t2 = PumpAsync(remoteStream, loopbackStream, onBytesFromRemote, linkedCts, token);

            try
            {
                await Task.WhenAll(t1, t2).ConfigureAwait(false);
            }
            catch { }
        }

        private static async Task PumpAsync(
            Stream source,
            Stream destination,
            Action<long>? onBytesCopied,
            CancellationTokenSource linkedCts,
            CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    await destination.FlushAsync(ct).ConfigureAwait(false);
                    onBytesCopied?.Invoke(read);
                }
            }
            catch { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                try { linkedCts.Cancel(); } catch { }
            }
        }
    }

    /// <summary>
    /// Owned by KerkenezConnect.exe for Open LAN Web Serve so rclone-kc.exe stays 100% loopback-only.
    /// Accepts LAN HTTP connections on &lt;listenAddress&gt;:&lt;port&gt;, bridges to 127.0.0.1:&lt;targetLoopbackPort&gt;,
    /// meters live throughput/clients, and immediately severs all active sockets on Dispose().
    /// </summary>
    public sealed class RcloneLanTcpBridge : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly int _targetLoopbackPort;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _clientGate = new(32, 32);
        private readonly object _rateLock = new();

        private long _bytesSent;
        private int _activeClients;
        private long _lastSampleBytes;
        private long _lastSampleTicks = Stopwatch.GetTimestamp();
        private long _currentBytesPerSec;
        private bool _disposed;

        public int BoundPort { get; }
        public long BytesSent => Interlocked.Read(ref _bytesSent);
        public int ActiveClientCount => Volatile.Read(ref _activeClients);

        public long CurrentBytesPerSec
        {
            get
            {
                lock (_rateLock)
                {
                    long now = Stopwatch.GetTimestamp();
                    double elapsed = (now - _lastSampleTicks) / (double)Stopwatch.Frequency;
                    if (elapsed >= 0.4)
                    {
                        long cur = Interlocked.Read(ref _bytesSent);
                        _currentBytesPerSec = (long)((cur - _lastSampleBytes) / elapsed);
                        _lastSampleBytes = cur;
                        _lastSampleTicks = now;
                    }
                    return ActiveClientCount > 0 || elapsed < 2.0 ? _currentBytesPerSec : 0;
                }
            }
        }

        public event Action? MetricsChanged;

        public RcloneLanTcpBridge(IPAddress listenAddress, int preferredPort, int targetLoopbackPort)
        {
            if (targetLoopbackPort is <= 0 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(targetLoopbackPort));

            _targetLoopbackPort = targetLoopbackPort;

            TcpListener listener;
            try
            {
                listener = new TcpListener(listenAddress, preferredPort);
                listener.Start();
            }
            catch (SocketException) when (preferredPort != 0)
            {
                // Fallback to ephemeral port if preferred port (e.g. 1771) is already occupied
                listener = new TcpListener(listenAddress, 0);
                listener.Start();
            }

            _listener = listener;
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var remoteClient = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(remoteClient, ct));
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task HandleClientAsync(TcpClient remoteClient, CancellationToken ct)
        {
            if (!_clientGate.Wait(0))
            {
                try { remoteClient.Dispose(); } catch { }
                return;
            }

            Interlocked.Increment(ref _activeClients);
            MetricsChanged?.Invoke();

            TcpClient? localClient = null;
            try
            {
                remoteClient.NoDelay = true;
                localClient = new TcpClient { NoDelay = true };
                await localClient.ConnectAsync(IPAddress.Loopback, _targetLoopbackPort, ct).ConfigureAwait(false);

                await RcloneTunnelBridge.BridgeStreamsAsync(
                    remoteClient.GetStream(),
                    localClient.GetStream(),
                    onBytesToRemote: n => Interlocked.Add(ref _bytesSent, n),
                    onBytesFromRemote: null,
                    ct).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                try { localClient?.Dispose(); } catch { }
                try { remoteClient.Dispose(); } catch { }
                Interlocked.Decrement(ref _activeClients);
                try { _clientGate.Release(); } catch (ObjectDisposedException) { }
                MetricsChanged?.Invoke();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
            _clientGate.Dispose();
        }
    }
}
