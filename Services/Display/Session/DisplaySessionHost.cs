using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display.Driver;
using KerkenezConnect.Services.Display.Protocol;

namespace KerkenezConnect.Services.Display.Session
{
    /// <summary>
    /// Isolated --display-session worker host.
    /// Owns all DXGI capture, D3D11 Video Processor, Media Foundation encoding, video streaming,
    /// and (via Phase 4) decoupled Windows Ink pointer injection. Never loaded inside --daemon.
    /// </summary>
    public static class DisplaySessionHost
    {
        public static Action<Stream, string, CancellationTokenSource, Action<string, string>>? StartInputReceiverHook { get; set; }

        public static int Run(string pipeName)
        {
            using var cts = new CancellationTokenSource();
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

            try
            {
                pipe.Connect(5000);
            }
            catch
            {
                return 2;
            }

            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var writeLock = new object();

            void SendMsg(DisplaySessionWorkerMessage msg)
            {
                try
                {
                    lock (writeLock)
                    {
                        if (!pipe.IsConnected) return;
                        writer.WriteLine(JsonSerializer.Serialize(msg, ConnectJsonContext.Default.DisplaySessionWorkerMessage));
                    }
                }
                catch { }
            }

            string? cfgLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(cfgLine)) return 3;

            var config = JsonSerializer.Deserialize(cfgLine, ConnectJsonContext.Default.DisplaySessionLaunchConfig);
            if (config == null) return 3;

            // Monitor parent --daemon PID so we exit cleanly immediately if daemon dies
            _ = Task.Run(() => MonitorParentProcess(config.DaemonPid, cts));

            // Listen for daemon commands ("stop", "keyframe", "rtt")
            Action? onKeyFrameRequested = null;
            long latestRttMsBits = 0;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cts.IsCancellationRequested && pipe.IsConnected)
                    {
                        string? line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                        if (line == null) break;
                        var msg = JsonSerializer.Deserialize(line, ConnectJsonContext.Default.DisplaySessionWorkerMessage);
                        if (msg == null) continue;
                        if (msg.Type == "stop")
                        {
                            cts.Cancel();
                            break;
                        }
                        if (msg.Type == "keyframe")
                        {
                            onKeyFrameRequested?.Invoke();
                        }
                        if (msg.Type == "rtt")
                        {
                            Interlocked.Exchange(ref latestRttMsBits, BitConverter.DoubleToInt64Bits(msg.RttMs));
                        }
                    }
                }
                catch { }
                finally
                {
                    cts.Cancel();
                }
            });

            TcpClient? videoClient = null;
            UdpClient? videoUdp = null;
            TcpClient? inputClient = null;
            TcpListener? videoListener = null;
            TcpListener? inputListener = null;
            IVideoStreamSender? videoSender = null;

            try
            {
                bool useUdpVideo = config.ListenForMedia && string.Equals(config.VideoTransport, "udp", StringComparison.OrdinalIgnoreCase);

                if (config.ListenForMedia)
                {
                    inputListener = new TcpListener(IPAddress.Any, config.InputPort);
                    inputListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    inputListener.Start();

                    if (useUdpVideo)
                    {
                        videoUdp = new UdpClient(new IPEndPoint(IPAddress.Any, config.VideoPort));
                        using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                        acceptCts.CancelAfter(12_000);
                        inputClient = inputListener.AcceptTcpClientAsync(acceptCts.Token).AsTask().GetAwaiter().GetResult();
                    }
                    else
                    {
                        videoListener = new TcpListener(IPAddress.Any, config.VideoPort);
                        videoListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        videoListener.Start();

                        var vTask = videoListener.AcceptTcpClientAsync(cts.Token).AsTask();
                        var iTask = inputListener.AcceptTcpClientAsync(cts.Token).AsTask();
                        using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                        acceptCts.CancelAfter(12_000);
                        Task.WhenAll(vTask, iTask).Wait(acceptCts.Token);
                        videoClient = vTask.Result;
                        inputClient = iTask.Result;
                    }
                }
                else
                {
                    videoClient = new TcpClient { NoDelay = true };
                    videoClient.ConnectAsync(config.VideoHost, config.VideoPort, cts.Token).AsTask().Wait(5000);
                    inputClient = new TcpClient { NoDelay = true };
                    inputClient.ConnectAsync(config.InputHost, config.InputPort, cts.Token).AsTask().Wait(5000);
                }

                if (videoClient != null) videoClient.NoDelay = true;
                inputClient.NoDelay = true;

                // Pin exact CCD display target so Extend / Duplicate / monitor drag / 5+ displays stay locked
                var pinnedTarget = VirtualDisplayConfigurator.PinTargetIdentityForGdiDevice(config.GdiDeviceName);
                var mapper = Input.VirtualMonitorCoordinateMapper.ForTarget(pinnedTarget, config.GdiDeviceName);
                if (!string.IsNullOrWhiteSpace(mapper.GdiDeviceName))
                {
                    config.GdiDeviceName = mapper.GdiDeviceName;
                }

                // Start completely decoupled high-priority input receiver thread (Phase 4)
                using var injector = new Input.WindowsPointerInjector(mapper, (level, text) =>
                    SendMsg(new DisplaySessionWorkerMessage { Type = "log", Level = level, Message = text }));
                using var inputReceiver = new Input.DisplayInputReceiver(
                    inputClient.GetStream(),
                    pkt => injector.HandlePacket(in pkt),
                    () => injector.ReleaseAllActiveContacts());
                inputReceiver.Start();

                StartInputReceiverHook?.Invoke(inputClient.GetStream(), config.GdiDeviceName, cts, (level, text) =>
                    SendMsg(new DisplaySessionWorkerMessage { Type = "log", Level = level, Message = text }));

                videoSender = useUdpVideo && videoUdp != null
                    ? new UdpVideoStreamSender(videoUdp, config.SessionToken, maxVideoQueueDepth: 2)
                    : new VideoStreamSender(videoClient!.GetStream(), maxVideoQueueDepth: 4);
                var abr = new AdaptiveBitrateController(
                    config.BitrateKbps,
                    minBitrateKbps: 4000,
                    enabled: string.Equals(config.Transport, "lan", StringComparison.OrdinalIgnoreCase));
                long lastDroppedFrames = 0;
                using var capturer = new DxgiScreenCapturer(config.GdiDeviceName);
                using var encoder = new MfHardwareEncoder();

                if (!capturer.Initialize(out string? capErr))
                {
                    SendMsg(new DisplaySessionWorkerMessage { Type = "error", Code = DisplayErrorCodes.EncoderError, Message = capErr ?? "DXGI init failed." });
                    return 4;
                }

                // Cross-check capturer bounds & live virtual screen geometry so capture and input start locked together
                var initialTopo = VirtualDisplayConfigurator.ResolveLiveTopology(pinnedTarget, capturer.TargetGdiName);
                if (initialTopo.HasValue)
                {
                    if (initialTopo.Value.Target.HasValue) pinnedTarget = initialTopo.Value.Target;
                    mapper.UpdateTopology(initialTopo.Value);
                }
                else
                {
                    var (vl, vt, vw, vh) = VirtualDisplayConfigurator.GetVirtualScreenBounds();
                    mapper.SetBounds(capturer.DesktopBounds);
                    mapper.SetVirtualScreenBounds(new Input.MonitorBounds(vl, vt, vw, vh));
                }

                var initBounds = mapper.Bounds;
                var initVs = mapper.VirtualScreenBounds;
                SendMsg(new DisplaySessionWorkerMessage
                {
                    Type = "log",
                    Level = "INFO",
                    Message = $"Input bound to {capturer.TargetGdiName} Rect=({initBounds.Left},{initBounds.Top} {initBounds.Width}x{initBounds.Height}) VirtualScreen=({initVs.Left},{initVs.Top} {initVs.Width}x{initVs.Height}) Cloned={initialTopo?.IsCloned ?? false}"
                });

                bool preferHevc = string.Equals(config.Codec, "hevc", StringComparison.OrdinalIgnoreCase);
                if (!encoder.Initialize(
                    capturer.D3D11Device,
                    capturer.D3D11Context,
                    capturer.OwnedFrameTexture,
                    capturer.Width,
                    capturer.Height,
                    config.RefreshHz,
                    config.BitrateKbps,
                    preferHevc,
                    out string? encErr))
                {
                    SendMsg(new DisplaySessionWorkerMessage { Type = "error", Code = DisplayErrorCodes.EncoderError, Message = encErr ?? "Encoder init failed." });
                    return 5;
                }

                videoSender.KeyFrameRecoveryNeeded += encoder.RequestKeyFrame;
                onKeyFrameRequested = encoder.RequestKeyFrame;

                IntPtr encoderBoundDevice = capturer.D3D11Device;
                IntPtr encoderBoundTexture = capturer.OwnedFrameTexture;

                SendMsg(new DisplaySessionWorkerMessage
                {
                    Type = "log",
                    Level = "INFO",
                    Message = $"Capture started: {capturer.Width}x{capturer.Height}@{config.RefreshHz}Hz ({config.Transport.ToUpperInvariant()}/{(useUdpVideo ? "UDP" : "TCP")}) on {capturer.AdapterDescription} via {encoder.EncoderName}"
                });

                uint acquireTimeoutMs = (uint)Math.Clamp(1000 / Math.Max(config.RefreshHz, 24), 4, 33);
                long sessionStartTick = Stopwatch.GetTimestamp();
                long statsTimer = sessionStartTick;
                long lastTopologyCheckTick = sessionStartTick;
                long lastImageTick = 0;
                int idleNudgeCount = 0;
                int encodedFramesInWindow = 0;
                int lastObservedDpi = config.InitialDpiScalePercent;
                bool sentInitialConfig = false;
                bool hasCapturedAnyFrame = false;
                int motionFramesSinceSettle = 0;
                long droppedAtLastSettle = 0;
                bool pendingStaticSettle = false;

                void EmitUnits(List<EncodedAccessUnit> units)
                {
                    foreach (var au in units)
                    {
                        if (!sentInitialConfig && encoder.CodecConfig is { Length: > 0 } cfgBytes)
                        {
                            VideoPacketFlags cfgFlags = au.IsHevc ? VideoPacketFlags.Hevc : VideoPacketFlags.None;
                            videoSender.EnqueueVideo(VideoPacketType.CodecConfig, cfgFlags, au.TimestampUs, cfgBytes);
                            sentInitialConfig = true;
                        }

                        VideoPacketFlags flags = (au.IsKeyframe ? VideoPacketFlags.Keyframe : VideoPacketFlags.None) |
                                                 (au.IsHevc ? VideoPacketFlags.Hevc : VideoPacketFlags.None);
                        videoSender.EnqueueVideo(VideoPacketType.VideoFrame, flags, au.TimestampUs, au.Data);
                        encodedFramesInWindow++;
                    }
                }

                bool RebindCaptureAndEncoder(ResolvedDisplayTopology? topo, bool allowFastRecreate)
                {
                    bool gdiChanged = topo.HasValue && !string.Equals(topo.Value.GdiDeviceName, capturer.TargetGdiName, StringComparison.OrdinalIgnoreCase);
                    bool dimsChanged = topo.HasValue && (topo.Value.Width != capturer.Width || topo.Value.Height != capturer.Height);
                    bool rotChanged = topo.HasValue && topo.Value.RotationDegrees != capturer.RotationDegrees;

                    // Fast path for UAC Secure Desktop / access lost with unchanged display geometry:
                    // keep D3D11Device, OwnedFrameTexture, and MfHardwareEncoder alive.
                    if (allowFastRecreate && !gdiChanged && !dimsChanged && !rotChanged && capturer.RecreateDuplicationOnly(out _))
                    {
                        var fastRefreshed = VirtualDisplayConfigurator.ResolveLiveTopology(pinnedTarget, capturer.TargetGdiName);
                        if (fastRefreshed.HasValue)
                        {
                            if (fastRefreshed.Value.Target.HasValue) pinnedTarget = fastRefreshed.Value.Target;
                            mapper.UpdateTopology(fastRefreshed.Value);
                        }
                        else
                        {
                            var (vl, vt, vw, vh) = VirtualDisplayConfigurator.GetVirtualScreenBounds();
                            mapper.SetBounds(capturer.DesktopBounds);
                            mapper.SetVirtualScreenBounds(new Input.MonitorBounds(vl, vt, vw, vh));
                        }
                        encoder.RequestKeyFrame();
                        lastImageTick = 0;
                        idleNudgeCount = 0;
                        SendMsg(new DisplaySessionWorkerMessage
                        {
                            Type = "log",
                            Level = "INFO",
                            Message = "DXGI duplication recovered (fast path)."
                        });
                        return true;
                    }

                    if (topo.HasValue)
                    {
                        config.GdiDeviceName = topo.Value.GdiDeviceName;
                        capturer.SetTargetGdiName(topo.Value.GdiDeviceName);
                    }

                    if (!capturer.Initialize(out _))
                    {
                        return false;
                    }

                    var refreshed = VirtualDisplayConfigurator.ResolveLiveTopology(pinnedTarget, capturer.TargetGdiName);
                    if (refreshed.HasValue)
                    {
                        if (refreshed.Value.Target.HasValue) pinnedTarget = refreshed.Value.Target;
                        mapper.UpdateTopology(refreshed.Value);
                    }
                    else
                    {
                        var (vl, vt, vw, vh) = VirtualDisplayConfigurator.GetVirtualScreenBounds();
                        mapper.SetBounds(capturer.DesktopBounds);
                        mapper.SetVirtualScreenBounds(new Input.MonitorBounds(vl, vt, vw, vh));
                    }

                    bool deviceOrTextureChanged = capturer.D3D11Device != encoderBoundDevice || capturer.OwnedFrameTexture != encoderBoundTexture;
                    bool sizeChanged = capturer.Width != config.Width || capturer.Height != config.Height;

                    if (sizeChanged || deviceOrTextureChanged)
                    {
                        var info = topo.HasValue ? null : VirtualDisplayConfigurator.QueryDisplayInfo(config.GdiDeviceName);
                        int newHz = (topo.HasValue && topo.Value.RefreshHz > 0) ? topo.Value.RefreshHz : (info?.RefreshHz ?? config.RefreshHz);
                        int newRot = topo.HasValue ? topo.Value.RotationDegrees : (info?.RotationDegrees ?? capturer.RotationDegrees);

                        encoder.Initialize(
                            capturer.D3D11Device,
                            capturer.D3D11Context,
                            capturer.OwnedFrameTexture,
                            capturer.Width,
                            capturer.Height,
                            newHz,
                            abr.CurrentBitrateKbps,
                            preferHevc,
                            out _);

                        encoderBoundDevice = capturer.D3D11Device;
                        encoderBoundTexture = capturer.OwnedFrameTexture;
                        sentInitialConfig = false;
                        lastImageTick = 0;
                        idleNudgeCount = 0;
                        hasCapturedAnyFrame = false;
                        motionFramesSinceSettle = 0;
                        pendingStaticSettle = false;
                        encoder.RequestKeyFrame();

                        if (sizeChanged)
                        {
                            config.Width = capturer.Width;
                            config.Height = capturer.Height;
                            string ori = capturer.Width >= capturer.Height ? "landscape" : "portrait";
                            SendMsg(new DisplaySessionWorkerMessage
                            {
                                Type = "orientation",
                                Width = capturer.Width,
                                Height = capturer.Height,
                                RefreshHz = newHz,
                                Orientation = ori,
                                RotationDegrees = newRot
                            });
                        }

                        SendMsg(new DisplaySessionWorkerMessage
                        {
                            Type = "log",
                            Level = "INFO",
                            Message = "Capture and encoder rebound after DXGI reset."
                        });
                    }
                    else
                    {
                        encoder.RequestKeyFrame();
                    }

                    return true;
                }

                while (!cts.IsCancellationRequested)
                {
                    injector.FlushIdlePenHover(Environment.TickCount64);

                    // Live 250 ms CCD topology tracker (handles dragging, 3-5+ displays, Extend <-> Duplicate, rotation, DPI changes)
                    long tickNow = Stopwatch.GetTimestamp();
                    if ((tickNow - lastTopologyCheckTick) * 1000.0 / Stopwatch.Frequency >= 250.0)
                    {
                        lastTopologyCheckTick = tickNow;

                        // Wait 1000 ms after start so initial ApplyDpiScale settles before observing user DPI changes
                        if ((tickNow - sessionStartTick) * 1000.0 / Stopwatch.Frequency >= 1000.0)
                        {
                            int? liveDpi = VirtualDisplayConfigurator.TryGetDpiScalePercent(capturer.TargetGdiName);
                            if (liveDpi.HasValue && liveDpi.Value != lastObservedDpi)
                            {
                                lastObservedDpi = liveDpi.Value;
                                SendMsg(new DisplaySessionWorkerMessage
                                {
                                    Type = "dpi_changed",
                                    Width = capturer.Width,
                                    Height = capturer.Height,
                                    DpiScalePercent = liveDpi.Value
                                });
                            }
                        }

                        var liveTopo = VirtualDisplayConfigurator.ResolveLiveTopology(pinnedTarget, config.GdiDeviceName);
                        if (liveTopo.HasValue)
                        {
                            var t = liveTopo.Value;
                            var curB = mapper.Bounds;
                            var curVs = mapper.VirtualScreenBounds;
                            bool boundsChanged = t.Left != curB.Left || t.Top != curB.Top || t.Width != curB.Width || t.Height != curB.Height;
                            bool vsChanged = t.VirtualLeft != curVs.Left || t.VirtualTop != curVs.Top || t.VirtualWidth != curVs.Width || t.VirtualHeight != curVs.Height;
                            bool gdiChanged = !string.Equals(t.GdiDeviceName, capturer.TargetGdiName, StringComparison.OrdinalIgnoreCase);
                            bool modeChanged = gdiChanged || t.Width != capturer.Width || t.Height != capturer.Height || t.RotationDegrees != capturer.RotationDegrees;

                            if (boundsChanged || vsChanged || gdiChanged)
                            {
                                if (t.Target.HasValue) pinnedTarget = t.Target;
                                mapper.UpdateTopology(t);
                                SendMsg(new DisplaySessionWorkerMessage
                                {
                                    Type = "log",
                                    Level = "INFO",
                                    Message = $"Topology updated: {t.GdiDeviceName} Rect=({t.Left},{t.Top} {t.Width}x{t.Height}) VirtualScreen=({t.VirtualLeft},{t.VirtualTop} {t.VirtualWidth}x{t.VirtualHeight}) Cloned={t.IsCloned}"
                                });

                                if (modeChanged)
                                {
                                    RebindCaptureAndEncoder(t, allowFastRecreate: false);
                                    continue;
                                }
                            }
                        }
                    }

                    var frame = capturer.AcquireNextFrame(acquireTimeoutMs);

                    if (frame.AccessLost)
                    {
                        Thread.Sleep(150);
                        var resolved = VirtualDisplayConfigurator.ResolveLiveTopology(pinnedTarget, config.GdiDeviceName);
                        if (resolved.HasValue && resolved.Value.Target.HasValue)
                        {
                            pinnedTarget = resolved.Value.Target;
                        }
                        if (!RebindCaptureAndEncoder(resolved, allowFastRecreate: true))
                        {
                            // UAC Secure Desktop may still be active; back off calmly
                            Thread.Sleep(150);
                        }
                        continue;
                    }

                    if (config.CursorChannelEnabled)
                    {
                        if (frame.CursorShape != null)
                        {
                            videoSender.EnqueueCursorShape(frame.CursorShape, frame.TimestampUs);
                        }
                        if (frame.HasCursorPos)
                        {
                            videoSender.EnqueueCursorPos(frame.CursorX, frame.CursorY, frame.CursorVisible, frame.TimestampUs);
                        }
                    }

                    if (frame.HasImage)
                    {
                        hasCapturedAnyFrame = true;
                        motionFramesSinceSettle++;
                        pendingStaticSettle = true;
                        idleNudgeCount = 0;
                        lastImageTick = Stopwatch.GetTimestamp();
                        EmitUnits(encoder.EncodeCurrentFrame(frame.TimestampUs, convertFromBgra: true));
                    }
                    else
                    {
                        EmitUnits(encoder.DrainPendingOutputs());

                        long nowTick = Stopwatch.GetTimestamp();
                        double idleMs = lastImageTick > 0 ? (nowTick - lastImageTick) * 1000.0 / Stopwatch.Frequency : 0.0;
                        long nowUs = nowTick * 1_000_000L / Stopwatch.Frequency;

                        if (hasCapturedAnyFrame && encoder.HasPendingKeyFrame && idleMs >= 16.0)
                        {
                            // Guarantee any keyframe requested near the end of motion is encoded immediately
                            EmitUnits(encoder.EncodeCurrentFrame(nowUs, convertFromBgra: false));
                            EmitUnits(encoder.DrainPendingOutputs());
                            lastImageTick = Stopwatch.GetTimestamp();
                            pendingStaticSettle = false;
                            motionFramesSinceSettle = 0;
                            droppedAtLastSettle = videoSender.DroppedFrames;
                        }
                        else if (encoder.FramesInFlight > 0 && lastImageTick > 0 && idleNudgeCount < 2 && idleMs >= 12.0)
                        {
                            EmitUnits(encoder.EncodeCurrentFrame(nowUs, convertFromBgra: false));
                            idleNudgeCount++;
                            lastImageTick = Stopwatch.GetTimestamp();
                        }
                        else if (hasCapturedAnyFrame && pendingStaticSettle && motionFramesSinceSettle >= 3 && idleMs >= 180.0)
                        {
                            // Static-settle refinement frame so resting content snaps to crisp quality after motion
                            if (videoSender.DroppedFrames > droppedAtLastSettle)
                            {
                                encoder.RequestKeyFrame();
                            }
                            EmitUnits(encoder.EncodeCurrentFrame(nowUs, convertFromBgra: false));
                            EmitUnits(encoder.DrainPendingOutputs());
                            pendingStaticSettle = false;
                            motionFramesSinceSettle = 0;
                            droppedAtLastSettle = videoSender.DroppedFrames;
                        }
                    }

                    long now = Stopwatch.GetTimestamp();
                    double elapsedSec = (now - statsTimer) / (double)Stopwatch.Frequency;
                    if (elapsedSec >= 1.0)
                    {
                        double fps = encodedFramesInWindow / elapsedSec;
                        long bytes = videoSender.BytesSent;
                        int kbps = (int)((bytes * 8.0) / 1000.0 / elapsedSec);
                        long totalDropped = videoSender.DroppedFrames;
                        long droppedDelta = Math.Max(0, totalDropped - lastDroppedFrames);
                        lastDroppedFrames = totalDropped;
                        double rttMs = BitConverter.Int64BitsToDouble(Interlocked.Read(ref latestRttMsBits));

                        int newTargetKbps = abr.Evaluate(rttMs, droppedDelta, Environment.TickCount64, out bool abrChanged);
                        if (abrChanged)
                        {
                            encoder.SetTargetBitrateKbps(newTargetKbps);
                            SendMsg(new DisplaySessionWorkerMessage
                            {
                                Type = "log",
                                Level = "INFO",
                                Message = $"ABR adjusted encoder target to {newTargetKbps / 1000.0:0.0} Mbps (RTT={rttMs:0.0}ms, droppedDelta={droppedDelta})"
                            });
                        }

                        SendMsg(new DisplaySessionWorkerMessage
                        {
                            Type = "stats",
                            Fps = Math.Round(fps, 1),
                            BitrateKbps = kbps,
                            DroppedFrames = totalDropped,
                            EncoderName = encoder.EncoderName
                        });

                        encodedFramesInWindow = 0;
                        statsTimer = now;
                    }
                }

                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception ex)
            {
                SendMsg(new DisplaySessionWorkerMessage { Type = "error", Code = DisplayErrorCodes.EncoderError, Message = ex.Message });
                return 6;
            }
            finally
            {
                try { videoSender?.Dispose(); } catch { }
                try { videoUdp?.Dispose(); } catch { }
                try { videoClient?.Dispose(); } catch { }
                try { inputClient?.Dispose(); } catch { }
                try { videoListener?.Stop(); } catch { }
                try { inputListener?.Stop(); } catch { }
                try { writer.Dispose(); } catch { }
            }
        }

        private static void MonitorParentProcess(int daemonPid, CancellationTokenSource cts)
        {
            if (daemonPid <= 0) return;
            try
            {
                using var parent = Process.GetProcessById(daemonPid);
                parent.WaitForExit();
                cts.Cancel();
            }
            catch
            {
                cts.Cancel();
            }
        }
    }
}
