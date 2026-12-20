using System;
using System.IO;
using System.Threading;
using KerkenezConnect.Services.Display.Protocol;
using KerkenezConnect.Services.Display.Session;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class DisplayVideoEncoderTests
    {
        private readonly Xunit.Abstractions.ITestOutputHelper _output;

        public DisplayVideoEncoderTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;
        [Fact]
        public void AnnexBNalParser_ExtractsH264AndHevcConfigAndKeyframes()
        {
            // H.264: SPS(7), PPS(8), IDR(5)
            byte[] h264 =
            {
                0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1F,
                0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x3C, 0x80,
                0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x00
            };
            byte[] h264Cfg = AnnexBNalParser.ExtractCodecConfig(h264, isHevc: false);
            Assert.Equal(16, h264Cfg.Length);
            Assert.True(AnnexBNalParser.ContainsKeyframe(h264, isHevc: false));

            byte[] h264P = { 0x00, 0x00, 0x01, 0x41, 0x9A, 0x01 };
            Assert.False(AnnexBNalParser.ContainsKeyframe(h264P, isHevc: false));

            // HEVC: VPS(32 -> 0x40), SPS(33 -> 0x42), PPS(34 -> 0x44), IDR_W_RADL(19 -> 0x26)
            byte[] hevc =
            {
                0x00, 0x00, 0x00, 0x01, 0x40, 0x01, 0x0C,
                0x00, 0x00, 0x00, 0x01, 0x42, 0x01, 0x01,
                0x00, 0x00, 0x00, 0x01, 0x44, 0x01, 0xC1,
                0x00, 0x00, 0x00, 0x01, 0x26, 0x01, 0xAF
            };
            byte[] hevcCfg = AnnexBNalParser.ExtractCodecConfig(hevc, isHevc: true);
            Assert.Equal(21, hevcCfg.Length);
            Assert.True(AnnexBNalParser.ContainsKeyframe(hevc, isHevc: true));
        }

        [Fact]
        public void VideoStreamSender_DropOldestTriggersKeyFrameRecoveryWithoutBlockingCursor()
        {
            using var gate = new ManualResetEventSlim(false);
            using var ms = new BlockingTestStream(gate);
            using var sender = new VideoStreamSender(ms, maxVideoQueueDepth: 2);

            int recoveryCount = 0;
            sender.KeyFrameRecoveryNeeded += () => Interlocked.Increment(ref recoveryCount);

            // Fill writer with P-frames while blocked
            for (int i = 0; i < 6; i++)
            {
                sender.EnqueueVideo(VideoPacketType.VideoFrame, VideoPacketFlags.None, i * 8333L, new byte[] { 1, 2, 3, 4 });
            }
            sender.EnqueueCursorPos(500, 300, true, 99999L);

            gate.Set();
            long deadline = Environment.TickCount64 + 3000;
            while (ms.TotalWritten == 0 && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(10);
            }

            Assert.True(sender.DroppedFrames >= 1);
            Assert.True(recoveryCount >= 1);
            Assert.True(ms.TotalWritten > 0);
        }

        [Fact]
        public void MfHardwareEncoder_InitializesOnRealGpuAndEncodesFrame()
        {
            using var encoder = new MfHardwareEncoder();
            bool ok = encoder.InitializeStandaloneForTest(640, 480, 60, 8000, preferHevc: true, out string? err);
            Assert.True(ok, $"Encoder init failed: {err}");
            Assert.False(string.IsNullOrWhiteSpace(encoder.EncoderName));

            // Feed synthetic GPU NV12 frames to verify sync/async pump returns bitstream
            int totalUnits = 0;
            int totalBytes = 0;
            bool sawKeyframe = false;
            for (int i = 0; i < 20; i++)
            {
                var units = encoder.EncodeCurrentFrame(i * 16666L, convertFromBgra: false);
                foreach (var u in units)
                {
                    totalUnits++;
                    totalBytes += u.Data.Length;
                    sawKeyframe |= u.IsKeyframe;
                }
                if (totalUnits > 0) break;
                Thread.Sleep(15);
            }

            _output.WriteLine($"Encoder={encoder.EncoderName} | IsHardware={encoder.IsHardware} | IsHevc={encoder.IsHevc} | Units={totalUnits} | Bytes={totalBytes} | Keyframe={sawKeyframe} | CfgBytes={encoder.CodecConfig?.Length ?? 0}");
            Assert.True(totalUnits > 0, $"Encoder '{encoder.EncoderName}' produced 0 encoded units.");
            Assert.True(totalBytes > 0);
        }

        private sealed class BlockingTestStream : Stream
        {
            private readonly ManualResetEventSlim _gate;
            private long _written;
            public long TotalWritten => Interlocked.Read(ref _written);

            public BlockingTestStream(ManualResetEventSlim gate) => _gate = gate;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override long Seek(long offset, SeekOrigin origin) => 0;
            public override void SetLength(long value) { }
            public override void Write(byte[] buffer, int offset, int count)
            {
                _gate.Wait(2000);
                Interlocked.Add(ref _written, count);
            }
        }
    }
}
