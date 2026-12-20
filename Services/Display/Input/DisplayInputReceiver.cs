using System;
using System.IO;
using System.Threading;
using KerkenezConnect.Services.Display.Protocol;

namespace KerkenezConnect.Services.Display.Input
{
    /// <summary>
    /// High-priority, zero-allocation input receiver running on its own dedicated OS thread.
    /// Completely decoupled from DXGI capture, GPU encoding, and video socket writes.
    /// </summary>
    public sealed class DisplayInputReceiver : IDisposable
    {
        private readonly Stream _inputStream;
        private readonly Action<ParsedInputPacket> _onPacket;
        private readonly Action? _onDisconnected;
        private readonly Thread _thread;
        private volatile bool _stop;

        public long PacketsReceived { get; private set; }

        public DisplayInputReceiver(Stream inputStream, Action<ParsedInputPacket> onPacket, Action? onDisconnected = null)
        {
            _inputStream = inputStream;
            _onPacket = onPacket;
            _onDisconnected = onDisconnected;
            _thread = new Thread(ReadLoop)
            {
                Name = "KerkenezDisplayInputReceiver",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
        }

        public void Start() => _thread.Start();

        private void ReadLoop()
        {
            Span<byte> packetBuf = stackalloc byte[DisplayProtocolCodec.InputPacketSize];
            try
            {
                while (!_stop)
                {
                    if (!DisplayProtocolCodec.ReadExactSync(_inputStream, packetBuf))
                    {
                        break;
                    }

                    if (DisplayProtocolCodec.TryReadInputPacket(packetBuf, out var parsed))
                    {
                        PacketsReceived++;
                        _onPacket(parsed);
                    }
                }
            }
            catch { }
            finally
            {
                _onDisconnected?.Invoke();
            }
        }

        public void Dispose()
        {
            _stop = true;
            try { _inputStream.Dispose(); } catch { }
        }
    }
}
