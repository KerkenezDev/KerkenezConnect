using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using KerkenezConnect.Services.Display.Driver;
using KerkenezConnect.Services.Display.Input;
using KerkenezConnect.Services.Display.Protocol;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class DisplayInputTests
    {
        [Fact]
        public void Win32PointerStructSizes_Match64BitAbiExactly()
        {
            if (IntPtr.Size == 8)
            {
                Assert.Equal(96, Marshal.SizeOf<WindowsPointerInjector.POINTER_INFO>());
                Assert.Equal(120, Marshal.SizeOf<WindowsPointerInjector.POINTER_PEN_INFO>());
                Assert.Equal(144, Marshal.SizeOf<WindowsPointerInjector.POINTER_TOUCH_INFO>());
                Assert.Equal(152, Marshal.SizeOf<WindowsPointerInjector.POINTER_TYPE_INFO>());
            }
        }

        [Fact]
        public void CoordinateMapper_HandlesPositiveNegativeRotatedAndMixedDpiBounds()
        {
            // Standard positive primary-right monitor (2560x1600 at X=1920)
            var mapper = new VirtualMonitorCoordinateMapper(new MonitorBounds(1920, 0, 2560, 1600));
            Assert.Equal((1920, 0), mapper.MapNormalized(0, 0));
            Assert.Equal((4479, 1599), mapper.MapNormalized(65535, 65535));
            Assert.Equal((3200, 800), mapper.MapNormalized(32768, 32768));

            // Negative X and Y (virtual monitor placed LEFT and slightly ABOVE 150%-scaled primary)
            mapper.SetBounds(new MonitorBounds(-2560, -400, 2560, 1600));
            Assert.Equal((-2560, -400), mapper.MapNormalized(0, 0));
            Assert.Equal((-1, 1199), mapper.MapNormalized(65535, 65535));
            Assert.Equal((-1280, 400), mapper.MapNormalized(32768, 32768));

            // Rotated portrait bounds
            mapper.SetBounds(new MonitorBounds(1920, 0, 1600, 2560));
            Assert.Equal((1920, 0), mapper.MapNormalized(0, 0));
            Assert.Equal((3519, 2559), mapper.MapNormalized(65535, 65535));
        }

        [Fact]
        public void TouchContactTracker_EnforcesLegalTransitionsAndPalmRejection()
        {
            var tracker = new TouchContactTracker(palmGraceMs: 150);

            // Normal lifecycle: Down -> Move -> Up
            var d = tracker.ProcessTouch(5, TouchInputAction.Down, 100, 200, 1000);
            Assert.Equal(LegalTouchTransition.Down, d.Transition);
            Assert.Equal(1, tracker.ActiveCount);

            // Duplicate Down becomes legal Update
            var dup = tracker.ProcessTouch(5, TouchInputAction.Down, 110, 210, 1010);
            Assert.Equal(LegalTouchTransition.Update, dup.Transition);
            Assert.Equal(d.SlotId, dup.SlotId);

            // Move without prior Down (dropped packet recovery) synthesizes legal Down
            var synth = tracker.ProcessTouch(9, TouchInputAction.Move, 300, 400, 1020);
            Assert.Equal(LegalTouchTransition.Down, synth.Transition);
            Assert.NotEqual(d.SlotId, synth.SlotId);
            Assert.Equal(2, tracker.ActiveCount);

            // Pen enters hover range -> cancels all active touches immediately
            var canceled = tracker.NotifyPenState(inRange: true, nowMs: 1030);
            Assert.Equal(2, canceled.Count);
            Assert.All(canceled, c => Assert.Equal(LegalTouchTransition.Cancel, c.Transition));
            Assert.Equal(0, tracker.ActiveCount);

            // Touch during pen hover is ignored
            var suppressed = tracker.ProcessTouch(2, TouchInputAction.Down, 50, 50, 1050);
            Assert.Equal(LegalTouchTransition.Ignore, suppressed.Transition);

            // Pen exits -> still suppressed during 150 ms grace period
            tracker.NotifyPenState(inRange: false, nowMs: 1100);
            Assert.Equal(LegalTouchTransition.Ignore, tracker.ProcessTouch(2, TouchInputAction.Down, 50, 50, 1200).Transition);

            // After grace period -> touch works again
            Assert.Equal(LegalTouchTransition.Down, tracker.ProcessTouch(2, TouchInputAction.Down, 50, 50, 1300).Transition);

            // ReleaseAllAsCanceled cleans up stuck contacts
            var release = tracker.ReleaseAllAsCanceled();
            Assert.Single(release);
            Assert.Equal(0, tracker.ActiveCount);
        }

        [Fact]
        public void CoordinateMapper_MapsSyntheticPointerRelativeToVirtualScreenOrigin()
        {
            // 1. Single monitor at (0,0)
            var single = new VirtualMonitorCoordinateMapper(
                new MonitorBounds(0, 0, 2560, 1600),
                new MonitorBounds(0, 0, 2560, 1600));
            Assert.Equal((0, 0), single.MapNormalizedToSyntheticPointer(0, 0));
            Assert.Equal((2559, 1599), single.MapNormalizedToSyntheticPointer(65535, 65535));

            // 2. 3-display layout: left monitor (-2560,0), primary (0,0), tablet (2560,0)
            //    Synthetic X must be shifted by -VirtualLeft (+2560) -> 5120..7679!
            var three = new VirtualMonitorCoordinateMapper(
                new MonitorBounds(2560, 0, 2560, 1600),
                new MonitorBounds(-2560, 0, 7680, 1600));
            Assert.Equal((2560, 0), three.MapNormalized(0, 0));
            Assert.Equal((5120, 0), three.MapNormalizedToSyntheticPointer(0, 0));
            Assert.Equal((7679, 1599), three.MapNormalizedToSyntheticPointer(65535, 65535));
            Assert.Equal((6400, 800), three.MapNormalizedToSyntheticPointer(32768, 32768));

            // 3. 5-display L-shaped layout: far-left (-5120,0), above (0,-1440), total VS (-5120,-1440 10240x3040)
            var five = new VirtualMonitorCoordinateMapper(
                new MonitorBounds(-5120, -1440, 2560, 1440),
                new MonitorBounds(-5120, -1440, 10240, 3040));
            Assert.Equal((-5120, -1440), five.MapNormalized(0, 0));
            Assert.Equal((0, 0), five.MapNormalizedToSyntheticPointer(0, 0));
            Assert.Equal((2559, 1439), five.MapNormalizedToSyntheticPointer(65535, 65535));

            // 4. Duplicated/Cloned onto primary (0,0) while another monitor sits at (-2560,0)
            var cloned = new VirtualMonitorCoordinateMapper(
                new MonitorBounds(0, 0, 2560, 1600),
                new MonitorBounds(-2560, 0, 5120, 1600));
            Assert.Equal((0, 0), cloned.MapNormalized(0, 0));
            Assert.Equal((2560, 0), cloned.MapNormalizedToSyntheticPointer(0, 0));
            Assert.Equal((5119, 1599), cloned.MapNormalizedToSyntheticPointer(65535, 65535));

            // 5. Live mid-session UpdateTopology switching: Extend right -> Extend far-left -> Cloned primary
            five.UpdateTopology(new ResolvedDisplayTopology(
                @"\\.\DISPLAY5", 2560, 0, 2560, 1600, 120, 0,
                -2560, 0, 7680, 1600, IsCloned: false,
                new DisplayTargetIdentity(1, 0, 42, "MTT1337")));
            Assert.Equal(@"\\.\DISPLAY5", five.GdiDeviceName);
            Assert.Equal((5120, 0), five.MapNormalizedToSyntheticPointer(0, 0));

            five.UpdateTopology(new ResolvedDisplayTopology(
                @"\\.\DISPLAY5", -5120, 0, 2560, 1600, 120, 0,
                -5120, 0, 7680, 1600, IsCloned: false,
                new DisplayTargetIdentity(1, 0, 42, "MTT1337")));
            Assert.Equal((0, 0), five.MapNormalizedToSyntheticPointer(0, 0));
            Assert.Equal((2559, 1599), five.MapNormalizedToSyntheticPointer(65535, 65535));

            five.UpdateTopology(new ResolvedDisplayTopology(
                @"\\.\DISPLAY1", 0, 0, 2560, 1600, 120, 0,
                -2560, 0, 5120, 1600, IsCloned: true,
                new DisplayTargetIdentity(1, 0, 42, "MTT1337")));
            Assert.Equal(@"\\.\DISPLAY1", five.GdiDeviceName);
            Assert.Equal((2560, 0), five.MapNormalizedToSyntheticPointer(0, 0));
        }

        [Fact]
        public void VirtualDisplayConfigurator_ResolveLiveTopology_MatchesVirtualScreenBounds()
        {
            var (vl, vt, vw, vh) = VirtualDisplayConfigurator.GetVirtualScreenBounds();
            Assert.True(vw > 0 && vh > 0);

            var resolved = VirtualDisplayConfigurator.ResolveLiveTopology(null, @"\\.\DISPLAY1");
            Assert.NotNull(resolved);
            Assert.True(resolved!.Value.Width > 0 && resolved.Value.Height > 0);
            Assert.Equal(vl, resolved.Value.VirtualLeft);
            Assert.Equal(vt, resolved.Value.VirtualTop);
            Assert.Equal(vw, resolved.Value.VirtualWidth);
            Assert.Equal(vh, resolved.Value.VirtualHeight);
        }

        [Fact]
        public void WindowsPointerInjector_FlushIdlePenHover_NoOpsWhenInactiveAndReleasesAfterTimeout()
        {
            var mapper = new VirtualMonitorCoordinateMapper(new MonitorBounds(0, 0, 2560, 1600));
            using var injector = new WindowsPointerInjector(mapper);

            // Inactive pen -> never emits
            Assert.False(injector.FlushIdlePenHover(1000, idleTimeoutMs: 150));

            // Simulate pen down + up (stays in range until idle hover timeout elapses)
            var down = new ParsedInputPacket(new PenInputPacket(1, 100, PenInputAction.Down, PenInputFlags.None, 32768, 32768, 512, 0, 0, 0));
            var up = new ParsedInputPacket(new PenInputPacket(2, 200, PenInputAction.Up, PenInputFlags.None, 32768, 32768, 512, 0, 0, 0));
            injector.HandlePacket(in down);
            injector.HandlePacket(in up);

            // Wait past idle timeout and confirm FlushIdlePenHover emits exit exactly once
            Thread.Sleep(180);
            Assert.True(injector.FlushIdlePenHover(Environment.TickCount64, idleTimeoutMs: 150));
            Assert.False(injector.FlushIdlePenHover(Environment.TickCount64, idleTimeoutMs: 150));
        }

        [Fact]
        public void WindowsPointerInjector_PrimaryAndButtonChangeFlags_MatchWin32Constants()
        {
            Assert.Equal(0x00002000u, WindowsPointerInjector.POINTER_FLAG_PRIMARY);
            Assert.Equal(0, WindowsPointerInjector.POINTER_CHANGE_NONE);
            Assert.Equal(1, WindowsPointerInjector.POINTER_CHANGE_FIRSTBUTTON_DOWN);
            Assert.Equal(2, WindowsPointerInjector.POINTER_CHANGE_FIRSTBUTTON_UP);
        }

        [Fact]
        public async System.Threading.Tasks.Task DisplayInputReceiver_LoopbackTurnaroundUnder5ms()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            try
            {
                var serverAccept = listener.AcceptTcpClientAsync();
                using var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(IPAddress.Loopback, port);
                using var server = await serverAccept;
                server.NoDelay = true;

                using var done = new ManualResetEventSlim(false);
                int count = 0;
                using var receiver = new DisplayInputReceiver(server.GetStream(), pkt =>
                {
                    if (Interlocked.Increment(ref count) == 100) done.Set();
                });
                receiver.Start();

                var stream = client.GetStream();
                byte[] buf = new byte[DisplayProtocolCodec.InputPacketSize];
                var sw = Stopwatch.StartNew();
                for (ushort i = 0; i < 100; i++)
                {
                    var pen = new PenInputPacket(i, sw.ElapsedTicks, PenInputAction.Move, PenInputFlags.None, (ushort)(i * 600), 32000, 512, 10, -5, 0);
                    DisplayProtocolCodec.WritePenInputPacket(buf, in pen);
                    stream.Write(buf, 0, buf.Length);
                }
                stream.Flush();

                Assert.True(done.Wait(2000));
                sw.Stop();
                Assert.True(sw.Elapsed.TotalMilliseconds / 100.0 < 5.0);
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
