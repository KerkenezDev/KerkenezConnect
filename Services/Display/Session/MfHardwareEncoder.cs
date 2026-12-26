using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using KerkenezConnect.Services.Display.Native;

namespace KerkenezConnect.Services.Display.Session
{
    public readonly record struct EncodedAccessUnit(byte[] Data, bool IsKeyframe, bool IsHevc, long TimestampUs);

    /// <summary>
    /// Zero-copy GPU BGRA -> NV12 color converter (ID3D11VideoProcessor) + Windows Media Foundation
    /// hardware encoder (supports both async NVENC/AMF/QSV/Adreno MFTs and sync MFTs) with automatic
    /// fallback to inbox software H.264 MFT. Zero FFmpeg, zero external NuGets.
    /// </summary>
    public sealed unsafe class MfHardwareEncoder : IDisposable
    {
        private IntPtr _d3dDevice;
        private IntPtr _d3dContext;
        private bool _ownsD3DDevice;

        // GPU video processor for BGRA -> NV12 (4-slot ring buffer prevents overwriting surfaces in flight in async NVENC)
        private const int Nv12RingSize = 4;
        private IntPtr _videoDevice;
        private IntPtr _videoContext;
        private IntPtr _vpEnum;
        private IntPtr _vp;
        private IntPtr _vpInputView;
        private readonly IntPtr[] _vpOutputViews = new IntPtr[Nv12RingSize];
        private readonly IntPtr[] _nv12Textures = new IntPtr[Nv12RingSize];
        private int _nv12WriteIndex;
        private int _nv12LastWrittenIndex;
        private IntPtr _nv12StagingTexture;

        // Media Foundation encoder
        private bool _mfStarted;
        private IntPtr _dxgiDeviceManager;
        private uint _resetToken;
        private IntPtr _activate;
        private IntPtr _mft;
        private IntPtr _eventGen;
        private IntPtr _codecApi;
        private bool _isAsync;
        private bool _mftProvidesOutputSamples;
        private uint _outputBufferMinSize;
        private bool _useHardwareD3DInput;

        private int _width;
        private int _height;
        private int _fps;
        private int _bitrateKbps;
        private bool _isHevc;
        private int _pendingForceKeyFrame;
        private int _frameIndex;
        private int _pendingInputTokens;
        private int _framesInFlight;
        private byte[]? _cachedCodecConfig;

        public string EncoderName { get; private set; } = "Uninitialized";
        public bool IsHardware { get; private set; }
        public bool IsHevc => _isHevc;
        public int FramesInFlight => _framesInFlight;
        public bool HasPendingKeyFrame => Volatile.Read(ref _pendingForceKeyFrame) != 0;
        public byte[]? CodecConfig => _cachedCodecConfig;

        public int TargetBitrateKbps => _bitrateKbps;

        public void RequestKeyFrame() => Volatile.Write(ref _pendingForceKeyFrame, 1);

        public bool SetTargetBitrateKbps(int newBitrateKbps)
        {
            int clamped = Math.Clamp(newBitrateKbps, 4000, 100000);
            if (clamped == _bitrateKbps) return false;
            _bitrateKbps = clamped;
            if (_codecApi != IntPtr.Zero)
            {
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncCommonMeanBitRate, (uint)(_bitrateKbps * 1000));
                uint maxBps = (uint)Math.Clamp((long)_bitrateKbps * 1500L, 4_000_000L, 100_000_000L);
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncCommonMaxBitRate, maxBps);
            }
            return true;
        }

        public bool Initialize(
            IntPtr d3dDevice,
            IntPtr d3dContext,
            IntPtr bgraInputTexture,
            int width,
            int height,
            int fps,
            int bitrateKbps,
            bool preferHevc,
            out string? error)
        {
            error = null;
            Dispose();

            _d3dDevice = d3dDevice;
            _d3dContext = d3dContext;
            _width = width & ~1;
            _height = height & ~1;
            _fps = Math.Clamp(fps, 24, 240);
            _bitrateKbps = Math.Clamp(bitrateKbps, 2000, 100000);
            _pendingInputTokens = 0;
            _framesInFlight = 0;
            _frameIndex = 0;

            int hr = MediaFoundationInterop.MFStartup(MediaFoundationInterop.MF_VERSION, MediaFoundationInterop.MFSTARTUP_LITE);
            if (hr != 0)
            {
                error = $"MFStartup failed: 0x{hr:X}";
                return false;
            }
            _mfStarted = true;

            // Create GPU NV12 target + video processor for zero-copy BGRA -> NV12 conversion
            if (bgraInputTexture != IntPtr.Zero)
            {
                if (!InitVideoProcessor(bgraInputTexture, out error))
                {
                    return false;
                }
            }
            else
            {
                // Direct NV12 test mode (no BGRA texture supplied)
                if (!CreateNv12Textures(out error)) return false;
            }

            hr = MediaFoundationInterop.MFCreateDXGIDeviceManager(out _resetToken, out _dxgiDeviceManager);
            if (hr != 0)
            {
                error = $"MFCreateDXGIDeviceManager failed: 0x{hr:X}";
                return false;
            }
            hr = MediaFoundationInterop.DxgiManagerResetDevice(_dxgiDeviceManager, _d3dDevice, _resetToken);
            if (hr != 0)
            {
                error = $"IMFDXGIDeviceManager::ResetDevice failed: 0x{hr:X}";
                return false;
            }

            // Try preferred hardware codec first, then H.264 hardware, then software H.264 fallback
            var candidates = preferHevc
                ? new[] { true, false }
                : new[] { false };

            foreach (bool tryHevc in candidates)
            {
                if (TryInitHardwareMft(tryHevc))
                {
                    return true;
                }
            }

            if (TryInitSoftwareH264Fallback(out error))
            {
                return true;
            }

            error ??= "No compatible hardware or software video encoder MFT found.";
            return false;
        }

        /// <summary>
        /// Helper for automated unit testing of the real GPU Media Foundation hardware encoder without needing a display.
        /// </summary>
        public bool InitializeStandaloneForTest(int width, int height, int fps, int bitrateKbps, bool preferHevc, out string? error)
        {
            error = null;
            uint[] fl = { 0xB100, 0xB000 };
            uint flags = DxgiD3D11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT | DxgiD3D11Interop.D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
            fixed (uint* pFl = fl)
            {
                int hr = DxgiD3D11Interop.D3D11CreateDevice(
                    IntPtr.Zero,
                    DxgiD3D11Interop.D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    flags,
                    pFl,
                    (uint)fl.Length,
                    DxgiD3D11Interop.D3D11_SDK_VERSION,
                    out IntPtr dev,
                    out _,
                    out IntPtr ctx);
                if (hr != 0 || dev == IntPtr.Zero)
                {
                    error = $"Standalone D3D11CreateDevice failed: 0x{hr:X}";
                    return false;
                }

                if (DxgiD3D11Interop.QueryInterface(dev, in DxgiD3D11Interop.IID_ID3D11Multithread, out IntPtr mt) == 0 && mt != IntPtr.Zero)
                {
                    DxgiD3D11Interop.MultithreadSetProtected(mt, true);
                    DxgiD3D11Interop.Release(ref mt);
                }

                bool ok = Initialize(dev, ctx, IntPtr.Zero, width, height, fps, bitrateKbps, preferHevc, out error);
                _ownsD3DDevice = true;
                return ok;
            }
        }

        private bool CreateNv12Textures(out string? error)
        {
            error = null;
            _nv12WriteIndex = 0;
            _nv12LastWrittenIndex = 0;
            var desc = new DxgiD3D11Interop.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DxgiD3D11Interop.DXGI_FORMAT_NV12,
                SampleDesc = new DxgiD3D11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = DxgiD3D11Interop.D3D11_USAGE_DEFAULT,
                BindFlags = DxgiD3D11Interop.D3D11_BIND_RENDER_TARGET | DxgiD3D11Interop.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = 0,
                MiscFlags = 0
            };
            for (int i = 0; i < Nv12RingSize; i++)
            {
                int hr = DxgiD3D11Interop.DeviceCreateTexture2D(_d3dDevice, in desc, out _nv12Textures[i]);
                if (hr != 0 || _nv12Textures[i] == IntPtr.Zero)
                {
                    error = $"CreateTexture2D(NV12[{i}]) failed: 0x{hr:X}";
                    return false;
                }
            }
            return true;
        }

        private bool InitVideoProcessor(IntPtr bgraInputTexture, out string? error)
        {
            if (!CreateNv12Textures(out error)) return false;

            int hr = DxgiD3D11Interop.QueryInterface(_d3dDevice, in DxgiD3D11Interop.IID_ID3D11VideoDevice, out _videoDevice);
            if (hr != 0 || _videoDevice == IntPtr.Zero)
            {
                error = $"QueryInterface(ID3D11VideoDevice) failed: 0x{hr:X}";
                return false;
            }

            hr = DxgiD3D11Interop.QueryInterface(_d3dContext, in DxgiD3D11Interop.IID_ID3D11VideoContext, out _videoContext);
            if (hr != 0 || _videoContext == IntPtr.Zero)
            {
                error = $"QueryInterface(ID3D11VideoContext) failed: 0x{hr:X}";
                return false;
            }

            DxgiD3D11Interop.Texture2DGetDesc(bgraInputTexture, out var bgraDesc);
            uint inputWidth = bgraDesc.Width > 0 ? bgraDesc.Width : (uint)_width;
            uint inputHeight = bgraDesc.Height > 0 ? bgraDesc.Height : (uint)_height;

            var contentDesc = new DxgiD3D11Interop.D3D11_VIDEO_PROCESSOR_CONTENT_DESC
            {
                InputFrameFormat = 0,
                InputFrameRate = new DxgiD3D11Interop.D3D11_RATIONAL { Numerator = (uint)_fps, Denominator = 1 },
                InputWidth = inputWidth,
                InputHeight = inputHeight,
                OutputFrameRate = new DxgiD3D11Interop.D3D11_RATIONAL { Numerator = (uint)_fps, Denominator = 1 },
                OutputWidth = (uint)_width,
                OutputHeight = (uint)_height,
                Usage = 2 // Optimal speed for real-time streaming
            };

            hr = DxgiD3D11Interop.VideoDeviceCreateEnumerator(_videoDevice, in contentDesc, out _vpEnum);
            if (hr != 0 || _vpEnum == IntPtr.Zero)
            {
                error = $"CreateVideoProcessorEnumerator failed: 0x{hr:X}";
                return false;
            }

            hr = DxgiD3D11Interop.VideoDeviceCreateProcessor(_videoDevice, _vpEnum, 0, out _vp);
            if (hr != 0 || _vp == IntPtr.Zero)
            {
                error = $"CreateVideoProcessor failed: 0x{hr:X}";
                return false;
            }

            var inViewDesc = new DxgiD3D11Interop.D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { ViewDimension = 1 };
            hr = DxgiD3D11Interop.VideoDeviceCreateInputView(_videoDevice, bgraInputTexture, _vpEnum, in inViewDesc, out _vpInputView);
            if (hr != 0)
            {
                error = $"CreateVideoProcessorInputView failed: 0x{hr:X}";
                return false;
            }

            var outViewDesc = new DxgiD3D11Interop.D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = 1 };
            for (int i = 0; i < Nv12RingSize; i++)
            {
                hr = DxgiD3D11Interop.VideoDeviceCreateOutputView(_videoDevice, _nv12Textures[i], _vpEnum, in outViewDesc, out _vpOutputViews[i]);
                if (hr != 0)
                {
                    error = $"CreateVideoProcessorOutputView[{i}] failed: 0x{hr:X}";
                    return false;
                }
            }

            return true;
        }

        private bool TryInitHardwareMft(bool hevc)
        {
            Guid subtype = hevc ? MediaFoundationInterop.MFVideoFormat_HEVC : MediaFoundationInterop.MFVideoFormat_H264;
            var outTypeInfo = new MediaFoundationInterop.MFT_REGISTER_TYPE_INFO
            {
                guidMajorType = MediaFoundationInterop.MFMediaType_Video,
                guidSubtype = subtype
            };

            uint flags = MediaFoundationInterop.MFT_ENUM_FLAG_HARDWARE | MediaFoundationInterop.MFT_ENUM_FLAG_SORTANDFILTER;
            int hr = MediaFoundationInterop.MFTEnumEx(
                MediaFoundationInterop.MFT_CATEGORY_VIDEO_ENCODER,
                flags,
                null,
                &outTypeInfo,
                out IntPtr* ppActivates,
                out uint count);

            if (hr != 0 || count == 0 || ppActivates == null) return false;

            try
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr act = ppActivates[i];
                    if (act == IntPtr.Zero) continue;

                    string friendlyName = MediaFoundationInterop.AttrGetAllocatedString(act, in MediaFoundationInterop.MFT_FRIENDLY_NAME_Attribute)
                        ?? (hevc ? "Hardware HEVC" : "Hardware H.264");

                    if (TryActivateAndConfigureMft(act, hevc, useD3DManager: true, friendlyName, isHardware: true))
                    {
                        _activate = act;
                        ppActivates[i] = IntPtr.Zero;
                        return true;
                    }
                }
            }
            finally
            {
                for (uint i = 0; i < count; i++)
                {
                    if (ppActivates[i] != IntPtr.Zero)
                    {
                        IntPtr p = ppActivates[i];
                        DxgiD3D11Interop.Release(ref p);
                    }
                }
                MediaFoundationInterop.CoTaskMemFree((IntPtr)ppActivates);
            }

            return false;
        }

        private bool TryInitSoftwareH264Fallback(out string? error)
        {
            error = null;
            int hr = MediaFoundationInterop.CoCreateInstance(
                in MediaFoundationInterop.CLSID_CMSH264EncoderMFT,
                IntPtr.Zero,
                1, // CLSCTX_INPROC_SERVER
                in MediaFoundationInterop.IID_IMFTransform,
                out IntPtr mft);

            if (hr != 0 || mft == IntPtr.Zero)
            {
                error = $"Failed to create software H.264 MFT: 0x{hr:X}";
                return false;
            }

            // Staging texture for CPU readback into software encoder
            var desc = new DxgiD3D11Interop.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DxgiD3D11Interop.DXGI_FORMAT_NV12,
                SampleDesc = new DxgiD3D11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = DxgiD3D11Interop.D3D11_USAGE_STAGING,
                BindFlags = 0,
                CPUAccessFlags = DxgiD3D11Interop.D3D11_CPU_ACCESS_READ,
                MiscFlags = 0
            };
            DxgiD3D11Interop.DeviceCreateTexture2D(_d3dDevice, in desc, out _nv12StagingTexture);

            _mft = mft;
            _isHevc = false;
            _isAsync = false;
            _useHardwareD3DInput = false;
            IsHardware = false;
            EncoderName = "Software H.264";

            if (!ConfigureMediaTypesAndLatency())
            {
                error = "Failed to configure software H.264 media types.";
                ReleaseMftOnly();
                return false;
            }
            return true;
        }

        private bool TryActivateAndConfigureMft(IntPtr activate, bool hevc, bool useD3DManager, string friendlyName, bool isHardware)
        {
            if (MediaFoundationInterop.ActivateObject(activate, in MediaFoundationInterop.IID_IMFTransform, out IntPtr mft) != 0 || mft == IntPtr.Zero)
            {
                return false;
            }

            _mft = mft;
            _isHevc = hevc;
            _isAsync = false;
            _useHardwareD3DInput = useD3DManager;

            try
            {
                if (MediaFoundationInterop.MftGetAttributes(_mft, out IntPtr attrs) == 0 && attrs != IntPtr.Zero)
                {
                    try
                    {
                        if (MediaFoundationInterop.AttrGetUINT32(attrs, in MediaFoundationInterop.MF_TRANSFORM_ASYNC, out uint asyncVal) == 0 && asyncVal != 0)
                        {
                            _isAsync = true;
                            MediaFoundationInterop.AttrSetUINT32(attrs, in MediaFoundationInterop.MF_TRANSFORM_ASYNC_UNLOCK, 1);
                        }
                        MediaFoundationInterop.AttrSetUINT32(attrs, in MediaFoundationInterop.MF_LOW_LATENCY, 1);
                    }
                    finally
                    {
                        DxgiD3D11Interop.Release(ref attrs);
                    }
                }

                if (_isAsync)
                {
                    if (DxgiD3D11Interop.QueryInterface(_mft, in MediaFoundationInterop.IID_IMFMediaEventGenerator, out _eventGen) != 0)
                    {
                        throw new InvalidOperationException("Async MFT missing IMFMediaEventGenerator.");
                    }
                }

                if (useD3DManager && _dxgiDeviceManager != IntPtr.Zero)
                {
                    int d3dHr = MediaFoundationInterop.MftProcessMessage(_mft, MediaFoundationInterop.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)(nint)_dxgiDeviceManager);
                    if (d3dHr != 0)
                    {
                        throw new InvalidOperationException($"SET_D3D_MANAGER failed: 0x{d3dHr:X}");
                    }
                }

                if (!ConfigureMediaTypesAndLatency())
                {
                    throw new InvalidOperationException("ConfigureMediaTypesAndLatency failed.");
                }

                IsHardware = isHardware;
                EncoderName = $"{friendlyName} ({(hevc ? "HEVC" : "H.264")}{(_isAsync ? ", Async" : "")})";
                return true;
            }
            catch
            {
                ReleaseMftOnly();
                MediaFoundationInterop.ActivateShutdownObject(activate);
                return false;
            }
        }

        private bool ConfigureMediaTypesAndLatency()
        {
            if (DxgiD3D11Interop.QueryInterface(_mft, in MediaFoundationInterop.IID_ICodecAPI, out _codecApi) == 0 && _codecApi != IntPtr.Zero)
            {
                uint maxBps = (uint)Math.Clamp((long)_bitrateKbps * 1500L, 4_000_000L, 100_000_000L);
                SetCodecApiBool(in MediaFoundationInterop.CODECAPI_AVLowLatencyMode, true);
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncMPVDefaultBPictureCount, 0);
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncCommonRateControlMode, MediaFoundationInterop.eAVEncCommonRateControlMode_LowDelayVBR);
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncCommonMeanBitRate, (uint)(_bitrateKbps * 1000));
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncCommonMaxBitRate, maxBps);
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncCommonQualityVsSpeed, 33);
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncMPVGOPSize, (uint)Math.Clamp(_fps * 2, 60, 240));
            }

            Guid outSubtype = _isHevc ? MediaFoundationInterop.MFVideoFormat_HEVC : MediaFoundationInterop.MFVideoFormat_H264;
            if (MediaFoundationInterop.MFCreateMediaType(out IntPtr outType) != 0) return false;
            try
            {
                MediaFoundationInterop.AttrSetGUID(outType, in MediaFoundationInterop.MF_MT_MAJOR_TYPE, in MediaFoundationInterop.MFMediaType_Video);
                MediaFoundationInterop.AttrSetGUID(outType, in MediaFoundationInterop.MF_MT_SUBTYPE, in outSubtype);
                MediaFoundationInterop.AttrSetUINT32(outType, in MediaFoundationInterop.MF_MT_AVG_BITRATE, (uint)(_bitrateKbps * 1000));
                MediaFoundationInterop.AttrSetUINT32(outType, in MediaFoundationInterop.MF_MT_INTERLACE_MODE, 2); // Progressive
                MediaFoundationInterop.AttrSetUINT64(outType, in MediaFoundationInterop.MF_MT_FRAME_SIZE, MediaFoundationInterop.PackSizeOrRatio((uint)_width, (uint)_height));
                MediaFoundationInterop.AttrSetUINT64(outType, in MediaFoundationInterop.MF_MT_FRAME_RATE, MediaFoundationInterop.PackSizeOrRatio((uint)_fps, 1));
                MediaFoundationInterop.AttrSetUINT64(outType, in MediaFoundationInterop.MF_MT_PIXEL_ASPECT_RATIO, MediaFoundationInterop.PackSizeOrRatio(1, 1));

                if (MediaFoundationInterop.MftSetOutputType(_mft, 0, outType) != 0) return false;
            }
            finally
            {
                DxgiD3D11Interop.Release(ref outType);
            }

            if (MediaFoundationInterop.MFCreateMediaType(out IntPtr inType) != 0) return false;
            try
            {
                MediaFoundationInterop.AttrSetGUID(inType, in MediaFoundationInterop.MF_MT_MAJOR_TYPE, in MediaFoundationInterop.MFMediaType_Video);
                MediaFoundationInterop.AttrSetGUID(inType, in MediaFoundationInterop.MF_MT_SUBTYPE, in MediaFoundationInterop.MFVideoFormat_NV12);
                MediaFoundationInterop.AttrSetUINT32(inType, in MediaFoundationInterop.MF_MT_INTERLACE_MODE, 2);
                MediaFoundationInterop.AttrSetUINT64(inType, in MediaFoundationInterop.MF_MT_FRAME_SIZE, MediaFoundationInterop.PackSizeOrRatio((uint)_width, (uint)_height));
                MediaFoundationInterop.AttrSetUINT64(inType, in MediaFoundationInterop.MF_MT_FRAME_RATE, MediaFoundationInterop.PackSizeOrRatio((uint)_fps, 1));
                MediaFoundationInterop.AttrSetUINT64(inType, in MediaFoundationInterop.MF_MT_PIXEL_ASPECT_RATIO, MediaFoundationInterop.PackSizeOrRatio(1, 1));

                if (MediaFoundationInterop.MftSetInputType(_mft, 0, inType) != 0) return false;
            }
            finally
            {
                DxgiD3D11Interop.Release(ref inType);
            }

            if (MediaFoundationInterop.MftGetOutputStreamInfo(_mft, 0, out var outInfo) == 0)
            {
                _mftProvidesOutputSamples = (outInfo.dwFlags & MediaFoundationInterop.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
                _outputBufferMinSize = outInfo.cbSize > 0 ? outInfo.cbSize : (uint)(_width * _height);
            }

            MediaFoundationInterop.MftProcessMessage(_mft, MediaFoundationInterop.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            MediaFoundationInterop.MftProcessMessage(_mft, MediaFoundationInterop.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
            return true;
        }

        public List<EncodedAccessUnit> EncodeCurrentFrame(long timestampUs, bool convertFromBgra = true)
        {
            var outputs = new List<EncodedAccessUnit>(1);
            if (_mft == IntPtr.Zero || _nv12Textures[0] == IntPtr.Zero) return outputs;

            int slot;
            if (convertFromBgra && _videoContext != IntPtr.Zero && _vp != IntPtr.Zero)
            {
                slot = _nv12WriteIndex;
                _nv12WriteIndex = (_nv12WriteIndex + 1) % Nv12RingSize;
                var stream = new DxgiD3D11Interop.D3D11_VIDEO_PROCESSOR_STREAM
                {
                    Enable = 1,
                    pInputSurface = _vpInputView
                };
                DxgiD3D11Interop.VideoContextBlt(_videoContext, _vp, _vpOutputViews[slot], 0, 1, in stream);
                _nv12LastWrittenIndex = slot;
            }
            else
            {
                slot = _nv12LastWrittenIndex;
                if (convertFromBgra)
                {
                    _nv12WriteIndex = (_nv12WriteIndex + 1) % Nv12RingSize;
                    slot = _nv12WriteIndex;
                    _nv12LastWrittenIndex = slot;
                }
            }

            if (Interlocked.Exchange(ref _pendingForceKeyFrame, 0) != 0 || _frameIndex == 0)
            {
                SetCodecApiUInt32(in MediaFoundationInterop.CODECAPI_AVEncVideoForceKeyFrame, 1);
            }

            IntPtr nv12Surface = _nv12Textures[slot];
            if (nv12Surface == IntPtr.Zero) return outputs;

            IntPtr sample = CreateInputSample(timestampUs, nv12Surface);
            if (sample == IntPtr.Zero) return outputs;

            try
            {
                if (_isAsync)
                {
                    PumpAsyncEncode(sample, outputs);
                }
                else
                {
                    PumpSyncEncode(sample, outputs);
                }
            }
            finally
            {
                DxgiD3D11Interop.Release(ref sample);
                _frameIndex++;
            }

            return outputs;
        }

        private IntPtr CreateInputSample(long timestampUs, IntPtr nv12Surface)
        {
            if (MediaFoundationInterop.MFCreateSample(out IntPtr sample) != 0 || sample == IntPtr.Zero)
                return IntPtr.Zero;

            IntPtr buffer = IntPtr.Zero;
            if (_useHardwareD3DInput)
            {
                if (MediaFoundationInterop.MFCreateDXGISurfaceBuffer(in DxgiD3D11Interop.IID_ID3D11Texture2D, nv12Surface, 0, 0, out buffer) != 0)
                {
                    DxgiD3D11Interop.Release(ref sample);
                    return IntPtr.Zero;
                }
            }
            else
            {
                uint nv12Bytes = (uint)(_width * _height * 3 / 2);
                if (MediaFoundationInterop.MFCreateMemoryBuffer(nv12Bytes, out buffer) != 0)
                {
                    DxgiD3D11Interop.Release(ref sample);
                    return IntPtr.Zero;
                }
                CopyNv12GpuToMemoryBuffer(buffer, nv12Surface);
            }

            MediaFoundationInterop.SampleAddBuffer(sample, buffer);
            DxgiD3D11Interop.Release(ref buffer);

            MediaFoundationInterop.SampleSetTime(sample, timestampUs * 10L); // 100ns units
            MediaFoundationInterop.SampleSetDuration(sample, 10_000_000L / _fps);
            return sample;
        }

        private void CopyNv12GpuToMemoryBuffer(IntPtr buffer, IntPtr nv12Surface)
        {
            if (_nv12StagingTexture == IntPtr.Zero) return;
            DxgiD3D11Interop.ContextCopyResource(_d3dContext, _nv12StagingTexture, nv12Surface);
            if (DxgiD3D11Interop.ContextMap(_d3dContext, _nv12StagingTexture, 0, DxgiD3D11Interop.D3D11_MAP_READ, 0, out var mapped) != 0)
                return;

            try
            {
                if (MediaFoundationInterop.BufferLock(buffer, out byte* pDst, out uint maxLen, out _) == 0)
                {
                    try
                    {
                        uint copied = 0;
                        // Y plane
                        for (int y = 0; y < _height; y++)
                        {
                            byte* srcRow = (byte*)mapped.pData + (y * mapped.RowPitch);
                            Buffer.MemoryCopy(srcRow, pDst + copied, maxLen - copied, _width);
                            copied += (uint)_width;
                        }
                        // UV plane (height / 2)
                        byte* uvBase = (byte*)mapped.pData + (_height * mapped.RowPitch);
                        for (int y = 0; y < _height / 2; y++)
                        {
                            byte* srcRow = uvBase + (y * mapped.RowPitch);
                            Buffer.MemoryCopy(srcRow, pDst + copied, maxLen - copied, _width);
                            copied += (uint)_width;
                        }
                        MediaFoundationInterop.BufferSetCurrentLength(buffer, copied);
                    }
                    finally
                    {
                        MediaFoundationInterop.BufferUnlock(buffer);
                    }
                }
            }
            finally
            {
                DxgiD3D11Interop.ContextUnmap(_d3dContext, _nv12StagingTexture, 0);
            }
        }

        public List<EncodedAccessUnit> DrainPendingOutputs()
        {
            var outputs = new List<EncodedAccessUnit>(1);
            if (_mft == IntPtr.Zero || !_isAsync || _eventGen == IntPtr.Zero) return outputs;
            DrainPendingOutputsInternal(outputs);
            return outputs;
        }

        private void PumpAsyncEncode(IntPtr inputSample, List<EncodedAccessUnit> outputs)
        {
            if (_eventGen == IntPtr.Zero) return;
            bool inputSubmitted = false;

            if (_pendingInputTokens > 0)
            {
                if (MediaFoundationInterop.MftProcessInput(_mft, 0, inputSample) == 0)
                {
                    _pendingInputTokens--;
                    _framesInFlight++;
                    inputSubmitted = true;
                }
            }

            for (int iter = 0; !inputSubmitted && iter < 64; iter++)
            {
                int hr = MediaFoundationInterop.EventGenGetEvent(_eventGen, 0, out IntPtr ev);
                if (hr != 0 || ev == IntPtr.Zero) break;

                int evType = 0;
                MediaFoundationInterop.EventGetType(ev, out evType);
                DxgiD3D11Interop.Release(ref ev);

                if (evType == MediaFoundationInterop.METransformNeedInput)
                {
                    if (MediaFoundationInterop.MftProcessInput(_mft, 0, inputSample) == 0)
                    {
                        _framesInFlight++;
                        inputSubmitted = true;
                    }
                    else
                    {
                        _pendingInputTokens++;
                        break;
                    }
                }
                else if (evType == MediaFoundationInterop.METransformHaveOutput)
                {
                    DrainOneOutputSample(outputs);
                }
            }

            if (inputSubmitted)
            {
                DrainPendingOutputsInternal(outputs);
            }
        }

        private void DrainPendingOutputsInternal(List<EncodedAccessUnit> outputs)
        {
            for (int iter = 0; iter < 16; iter++)
            {
                int hr = MediaFoundationInterop.EventGenGetEvent(_eventGen, MediaFoundationInterop.MF_EVENT_FLAG_NO_WAIT, out IntPtr ev);
                if (hr != 0 || ev == IntPtr.Zero) break;

                int evType = 0;
                MediaFoundationInterop.EventGetType(ev, out evType);
                DxgiD3D11Interop.Release(ref ev);

                if (evType == MediaFoundationInterop.METransformHaveOutput)
                {
                    DrainOneOutputSample(outputs);
                }
                else if (evType == MediaFoundationInterop.METransformNeedInput)
                {
                    _pendingInputTokens++;
                }
            }
        }

        private void PumpSyncEncode(IntPtr inputSample, List<EncodedAccessUnit> outputs)
        {
            int hr = MediaFoundationInterop.MftProcessInput(_mft, 0, inputSample);
            if (hr != 0 && hr != MediaFoundationInterop.MF_E_TRANSFORM_NEED_MORE_INPUT) return;

            for (int i = 0; i < 8; i++)
            {
                if (!DrainOneOutputSample(outputs)) break;
            }
        }

        private bool DrainOneOutputSample(List<EncodedAccessUnit> outputs)
        {
            var outBuf = new MediaFoundationInterop.MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0 };
            bool createdSample = false;

            if (!_mftProvidesOutputSamples)
            {
                if (MediaFoundationInterop.MFCreateSample(out IntPtr outSample) != 0) return false;
                if (MediaFoundationInterop.MFCreateMemoryBuffer(_outputBufferMinSize, out IntPtr memBuf) != 0)
                {
                    DxgiD3D11Interop.Release(ref outSample);
                    return false;
                }
                MediaFoundationInterop.SampleAddBuffer(outSample, memBuf);
                DxgiD3D11Interop.Release(ref memBuf);
                outBuf.pSample = outSample;
                createdSample = true;
            }

            try
            {
                int hr = MediaFoundationInterop.MftProcessOutput(_mft, 0, 1, ref outBuf, out _);
                if (hr == MediaFoundationInterop.MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
                if (hr == 0 && outBuf.pSample != IntPtr.Zero)
                {
                    long tsHns = 0;
                    MediaFoundationInterop.SampleGetTime(outBuf.pSample, out tsHns);

                    if (MediaFoundationInterop.SampleConvertToContiguousBuffer(outBuf.pSample, out IntPtr contBuf) == 0 && contBuf != IntPtr.Zero)
                    {
                        try
                        {
                            if (MediaFoundationInterop.BufferLock(contBuf, out byte* pData, out _, out uint curLen) == 0 && curLen > 0)
                            {
                                try
                                {
                                    byte[] raw = new byte[curLen];
                                    Marshal.Copy((IntPtr)pData, raw, 0, (int)curLen);

                                    byte[] cfg = AnnexBNalParser.ExtractCodecConfig(raw, _isHevc);
                                    if (cfg.Length > 0) _cachedCodecConfig = cfg;
                                    bool isKey = AnnexBNalParser.ContainsKeyframe(raw, _isHevc);

                                    outputs.Add(new EncodedAccessUnit(raw, isKey, _isHevc, tsHns / 10L));
                                    _framesInFlight = Math.Max(0, _framesInFlight - 1);
                                    return true;
                                }
                                finally
                                {
                                    MediaFoundationInterop.BufferUnlock(contBuf);
                                }
                            }
                        }
                        finally
                        {
                            DxgiD3D11Interop.Release(ref contBuf);
                        }
                    }
                }
                return false;
            }
            finally
            {
                if (outBuf.pEvents != IntPtr.Zero) DxgiD3D11Interop.Release(ref outBuf.pEvents);
                if ((createdSample || _mftProvidesOutputSamples) && outBuf.pSample != IntPtr.Zero)
                {
                    DxgiD3D11Interop.Release(ref outBuf.pSample);
                }
            }
        }

        private void SetCodecApiBool(in Guid key, bool value)
        {
            if (_codecApi == IntPtr.Zero) return;
            var v = new MediaFoundationInterop.VARIANT { vt = MediaFoundationInterop.VT_BOOL, boolVal = (short)(value ? -1 : 0) };
            MediaFoundationInterop.CodecApiSetValue(_codecApi, in key, in v);
        }

        private void SetCodecApiUInt32(in Guid key, uint value)
        {
            if (_codecApi == IntPtr.Zero) return;
            var v = new MediaFoundationInterop.VARIANT { vt = MediaFoundationInterop.VT_UI4, ulVal = value };
            MediaFoundationInterop.CodecApiSetValue(_codecApi, in key, in v);
        }

        private void ReleaseMftOnly()
        {
            DxgiD3D11Interop.Release(ref _codecApi);
            DxgiD3D11Interop.Release(ref _eventGen);
            DxgiD3D11Interop.Release(ref _mft);
        }

        public void Dispose()
        {
            if (_mft != IntPtr.Zero)
            {
                MediaFoundationInterop.MftProcessMessage(_mft, MediaFoundationInterop.MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            }
            ReleaseMftOnly();
            if (_activate != IntPtr.Zero)
            {
                MediaFoundationInterop.ActivateShutdownObject(_activate);
                DxgiD3D11Interop.Release(ref _activate);
            }
            DxgiD3D11Interop.Release(ref _dxgiDeviceManager);
            for (int i = 0; i < Nv12RingSize; i++)
            {
                DxgiD3D11Interop.Release(ref _vpOutputViews[i]);
            }
            DxgiD3D11Interop.Release(ref _vpInputView);
            DxgiD3D11Interop.Release(ref _vp);
            DxgiD3D11Interop.Release(ref _vpEnum);
            DxgiD3D11Interop.Release(ref _videoContext);
            DxgiD3D11Interop.Release(ref _videoDevice);
            DxgiD3D11Interop.Release(ref _nv12StagingTexture);
            for (int i = 0; i < Nv12RingSize; i++)
            {
                DxgiD3D11Interop.Release(ref _nv12Textures[i]);
            }
            _nv12WriteIndex = 0;
            _nv12LastWrittenIndex = 0;

            if (_ownsD3DDevice)
            {
                DxgiD3D11Interop.Release(ref _d3dContext);
                DxgiD3D11Interop.Release(ref _d3dDevice);
            }

            if (_mfStarted)
            {
                _mfStarted = false;
                MediaFoundationInterop.MFShutdown();
            }

            _pendingInputTokens = 0;
            _framesInFlight = 0;
            _frameIndex = 0;
        }
    }
}
