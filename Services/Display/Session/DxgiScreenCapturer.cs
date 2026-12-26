using System;
using System.Runtime.InteropServices;
using KerkenezConnect.Services.Display.Native;

namespace KerkenezConnect.Services.Display.Session
{
    public sealed class CapturedCursorShape
    {
        public required ushort Width { get; init; }
        public required ushort Height { get; init; }
        public required ushort HotX { get; init; }
        public required ushort HotY { get; init; }
        public required byte ShapeType { get; init; }
        public required uint Pitch { get; init; }
        public required byte[] Pixels { get; init; }
    }

    public readonly record struct CapturedFrameResult(
        bool HasImage,
        bool HasCursorPos,
        int CursorX,
        int CursorY,
        bool CursorVisible,
        CapturedCursorShape? CursorShape,
        bool AccessLost,
        long TimestampUs);

    /// <summary>
    /// Zero-copy DXGI Desktop Duplication capturer bound to the exact adapter owning the target GDI display (\\.\DISPLAYx).
    /// Handles hybrid iGPU/dGPU laptops, hardware cursor shape/position separation, and DXGI_ERROR_ACCESS_LOST recovery.
    /// </summary>
    public sealed unsafe class DxgiScreenCapturer : IDisposable
    {
        private string _targetGdiName;
        private IntPtr _adapter;
        private IntPtr _device;
        private IntPtr _context;
        private IntPtr _duplication;
        private IntPtr _ownedCopyTex;
        private byte[] _pointerShapeBuffer = new byte[64 * 1024];

        public string TargetGdiName => _targetGdiName;
        public Input.MonitorBounds DesktopBounds { get; private set; }
        public IntPtr D3D11Device => _device;
        public IntPtr D3D11Context => _context;
        public IntPtr OwnedFrameTexture => _ownedCopyTex;
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int RotationDegrees { get; private set; }
        public string AdapterDescription { get; private set; } = string.Empty;

        public DxgiScreenCapturer(string targetGdiName)
        {
            _targetGdiName = targetGdiName;
        }

        public void SetTargetGdiName(string gdiDeviceName)
        {
            if (!string.IsNullOrWhiteSpace(gdiDeviceName))
            {
                _targetGdiName = gdiDeviceName;
            }
        }

        public bool Initialize(out string? error)
        {
            error = null;
            ReleaseResources();

            int hr = DxgiD3D11Interop.CreateDXGIFactory1(in DxgiD3D11Interop.IID_IDXGIFactory1, out IntPtr factory);
            if (hr != 0 || factory == IntPtr.Zero)
            {
                error = $"CreateDXGIFactory1 failed: 0x{hr:X}";
                return false;
            }

            try
            {
                IntPtr matchedAdapter = IntPtr.Zero;
                IntPtr matchedOutput = IntPtr.Zero;
                DxgiD3D11Interop.DXGI_OUTPUT_DESC matchedDesc = default;

                for (uint ai = 0; ; ai++)
                {
                    if (DxgiD3D11Interop.FactoryEnumAdapters1(factory, ai, out IntPtr adapter) != 0) break;
                    bool keepAdapter = false;
                    for (uint oi = 0; ; oi++)
                    {
                        if (DxgiD3D11Interop.AdapterEnumOutputs(adapter, oi, out IntPtr output) != 0) break;
                        if (DxgiD3D11Interop.OutputGetDesc(output, out var oDesc) == 0 &&
                            oDesc.AttachedToDesktop != 0 &&
                            string.Equals(oDesc.GetDeviceName(), _targetGdiName, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedAdapter = adapter;
                            matchedOutput = output;
                            matchedDesc = oDesc;
                            keepAdapter = true;
                            break;
                        }
                        DxgiD3D11Interop.Release(ref output);
                    }
                    if (keepAdapter) break;
                    DxgiD3D11Interop.Release(ref adapter);
                }

                if (matchedAdapter == IntPtr.Zero || matchedOutput == IntPtr.Zero)
                {
                    error = $"DXGI output not found for {_targetGdiName}.";
                    return false;
                }

                try
                {
                    _adapter = matchedAdapter;
                    if (DxgiD3D11Interop.AdapterGetDesc1(_adapter, out var aDesc) == 0)
                    {
                        AdapterDescription = aDesc.GetDescription();
                    }

                    uint[] featureLevels = { 0xB100, 0xB000, 0xA100 }; // 11.1, 11.0, 10.1
                    uint flags = DxgiD3D11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT | DxgiD3D11Interop.D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
                    fixed (uint* pFl = featureLevels)
                    {
                        hr = DxgiD3D11Interop.D3D11CreateDevice(
                            _adapter,
                            DxgiD3D11Interop.D3D_DRIVER_TYPE_UNKNOWN,
                            IntPtr.Zero,
                            flags,
                            pFl,
                            (uint)featureLevels.Length,
                            DxgiD3D11Interop.D3D11_SDK_VERSION,
                            out _device,
                            out _,
                            out _context);
                    }

                    if (hr != 0)
                    {
                        // Retry without VIDEO_SUPPORT flag if driver rejects it
                        fixed (uint* pFl = featureLevels)
                        {
                            hr = DxgiD3D11Interop.D3D11CreateDevice(
                                _adapter,
                                DxgiD3D11Interop.D3D_DRIVER_TYPE_UNKNOWN,
                                IntPtr.Zero,
                                DxgiD3D11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                pFl,
                                (uint)featureLevels.Length,
                                DxgiD3D11Interop.D3D11_SDK_VERSION,
                                out _device,
                                out _,
                                out _context);
                        }
                    }

                    if (hr != 0 || _device == IntPtr.Zero)
                    {
                        error = $"D3D11CreateDevice failed: 0x{hr:X}";
                        return false;
                    }

                    if (DxgiD3D11Interop.QueryInterface(_device, in DxgiD3D11Interop.IID_ID3D11Multithread, out IntPtr mt) == 0 && mt != IntPtr.Zero)
                    {
                        DxgiD3D11Interop.MultithreadSetProtected(mt, true);
                        DxgiD3D11Interop.Release(ref mt);
                    }

                    hr = DxgiD3D11Interop.QueryInterface(matchedOutput, in DxgiD3D11Interop.IID_IDXGIOutput1, out IntPtr output1);
                    if (hr != 0 || output1 == IntPtr.Zero)
                    {
                        error = $"QueryInterface(IDXGIOutput1) failed: 0x{hr:X}";
                        return false;
                    }

                    try
                    {
                        hr = DxgiD3D11Interop.Output1DuplicateOutput(output1, _device, out _duplication);
                        if (hr != 0 || _duplication == IntPtr.Zero)
                        {
                            error = $"IDXGIOutput1::DuplicateOutput failed: 0x{hr:X}";
                            return false;
                        }
                    }
                    finally
                    {
                        DxgiD3D11Interop.Release(ref output1);
                    }

                    Width = matchedDesc.DesktopCoordinates.Right - matchedDesc.DesktopCoordinates.Left;
                    Height = matchedDesc.DesktopCoordinates.Bottom - matchedDesc.DesktopCoordinates.Top;
                    DesktopBounds = new Input.MonitorBounds(
                        matchedDesc.DesktopCoordinates.Left,
                        matchedDesc.DesktopCoordinates.Top,
                        Width,
                        Height);
                    RotationDegrees = matchedDesc.Rotation switch
                    {
                        2 => 90,
                        3 => 180,
                        4 => 270,
                        _ => 0
                    };

                    if (!EnsureOwnedCopyTexture(Width, Height, out error))
                    {
                        return false;
                    }

                    return true;
                }
                finally
                {
                    DxgiD3D11Interop.Release(ref matchedOutput);
                }
            }
            finally
            {
                DxgiD3D11Interop.Release(ref factory);
            }
        }

        public static bool IsRecoverableAccessLostHr(int hr) =>
            hr is DxgiD3D11Interop.DXGI_ERROR_ACCESS_LOST
                or DxgiD3D11Interop.DXGI_ERROR_SESSION_DISCONNECTED
                or DxgiD3D11Interop.E_ACCESSDENIED
                or DxgiD3D11Interop.DXGI_ERROR_DEVICE_REMOVED
                or DxgiD3D11Interop.DXGI_ERROR_DEVICE_RESET;

        public bool RecreateDuplicationOnly(out string? error)
        {
            error = null;
            if (_adapter == IntPtr.Zero || _device == IntPtr.Zero || _ownedCopyTex == IntPtr.Zero)
            {
                error = "Capturer device not initialized.";
                return false;
            }

            DxgiD3D11Interop.Release(ref _duplication);

            IntPtr matchedOutput = IntPtr.Zero;
            DxgiD3D11Interop.DXGI_OUTPUT_DESC matchedDesc = default;

            for (uint oi = 0; ; oi++)
            {
                if (DxgiD3D11Interop.AdapterEnumOutputs(_adapter, oi, out IntPtr output) != 0) break;
                if (DxgiD3D11Interop.OutputGetDesc(output, out var oDesc) == 0 &&
                    oDesc.AttachedToDesktop != 0 &&
                    string.Equals(oDesc.GetDeviceName(), _targetGdiName, StringComparison.OrdinalIgnoreCase))
                {
                    matchedOutput = output;
                    matchedDesc = oDesc;
                    break;
                }
                DxgiD3D11Interop.Release(ref output);
            }

            if (matchedOutput == IntPtr.Zero)
            {
                error = $"DXGI output not found for {_targetGdiName}.";
                return false;
            }

            try
            {
                int newW = matchedDesc.DesktopCoordinates.Right - matchedDesc.DesktopCoordinates.Left;
                int newH = matchedDesc.DesktopCoordinates.Bottom - matchedDesc.DesktopCoordinates.Top;
                int newRot = matchedDesc.Rotation switch
                {
                    2 => 90,
                    3 => 180,
                    4 => 270,
                    _ => 0
                };

                if (newW != Width || newH != Height || newRot != RotationDegrees)
                {
                    error = "Display dimensions or rotation changed; full reinitialize required.";
                    return false;
                }

                int hr = DxgiD3D11Interop.QueryInterface(matchedOutput, in DxgiD3D11Interop.IID_IDXGIOutput1, out IntPtr output1);
                if (hr != 0 || output1 == IntPtr.Zero)
                {
                    error = $"QueryInterface(IDXGIOutput1) failed: 0x{hr:X}";
                    return false;
                }

                try
                {
                    hr = DxgiD3D11Interop.Output1DuplicateOutput(output1, _device, out _duplication);
                    if (hr != 0 || _duplication == IntPtr.Zero)
                    {
                        error = $"IDXGIOutput1::DuplicateOutput failed: 0x{hr:X}";
                        return false;
                    }
                }
                finally
                {
                    DxgiD3D11Interop.Release(ref output1);
                }

                DesktopBounds = new Input.MonitorBounds(
                    matchedDesc.DesktopCoordinates.Left,
                    matchedDesc.DesktopCoordinates.Top,
                    newW,
                    newH);
                return true;
            }
            finally
            {
                DxgiD3D11Interop.Release(ref matchedOutput);
            }
        }

        private bool EnsureOwnedCopyTexture(int width, int height, out string? error)
        {
            error = null;
            DxgiD3D11Interop.Release(ref _ownedCopyTex);

            var desc = new DxgiD3D11Interop.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DxgiD3D11Interop.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DxgiD3D11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = DxgiD3D11Interop.D3D11_USAGE_DEFAULT,
                BindFlags = DxgiD3D11Interop.D3D11_BIND_RENDER_TARGET | DxgiD3D11Interop.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = 0,
                MiscFlags = 0
            };

            int hr = DxgiD3D11Interop.DeviceCreateTexture2D(_device, in desc, out _ownedCopyTex);
            if (hr != 0 || _ownedCopyTex == IntPtr.Zero)
            {
                error = $"CreateTexture2D(BGRA copy) failed: 0x{hr:X}";
                return false;
            }
            return true;
        }

        public CapturedFrameResult AcquireNextFrame(uint timeoutMs)
        {
            if (_duplication == IntPtr.Zero)
            {
                return new CapturedFrameResult(false, false, 0, 0, false, null, AccessLost: true, 0);
            }

            int hr = DxgiD3D11Interop.DupAcquireNextFrame(_duplication, timeoutMs, out var frameInfo, out IntPtr resource);
            if (hr == DxgiD3D11Interop.DXGI_ERROR_WAIT_TIMEOUT)
            {
                return default;
            }
            if (IsRecoverableAccessLostHr(hr))
            {
                return new CapturedFrameResult(false, false, 0, 0, false, null, AccessLost: true, 0);
            }
            if (hr != 0)
            {
                return default;
            }

            bool hasImage = false;
            bool hasCursorPos = frameInfo.LastMouseUpdateTime != 0;
            int cursorX = frameInfo.PointerPosition.Position.X;
            int cursorY = frameInfo.PointerPosition.Position.Y;
            bool cursorVisible = frameInfo.PointerPosition.Visible != 0;
            CapturedCursorShape? cursorShape = null;
            long tsUs = System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000L / System.Diagnostics.Stopwatch.Frequency;

            try
            {
                if (frameInfo.PointerShapeBufferSize > 0)
                {
                    if (_pointerShapeBuffer.Length < frameInfo.PointerShapeBufferSize)
                    {
                        _pointerShapeBuffer = new byte[frameInfo.PointerShapeBufferSize];
                    }
                    fixed (byte* pBuf = _pointerShapeBuffer)
                    {
                        int sHr = DxgiD3D11Interop.DupGetFramePointerShape(_duplication, (uint)_pointerShapeBuffer.Length, pBuf, out uint reqSize, out var shapeInfo);
                        if (sHr == 0 && reqSize > 0)
                        {
                            byte[] pixels = new byte[reqSize];
                            Buffer.BlockCopy(_pointerShapeBuffer, 0, pixels, 0, (int)reqSize);
                            cursorShape = new CapturedCursorShape
                            {
                                Width = (ushort)shapeInfo.Width,
                                Height = (ushort)shapeInfo.Height,
                                HotX = (ushort)Math.Max(0, shapeInfo.HotSpot.X),
                                HotY = (ushort)Math.Max(0, shapeInfo.HotSpot.Y),
                                ShapeType = (byte)shapeInfo.Type,
                                Pitch = shapeInfo.Pitch,
                                Pixels = pixels
                            };
                        }
                    }
                }

                if (frameInfo.AccumulatedFrames > 0 && resource != IntPtr.Zero)
                {
                    if (DxgiD3D11Interop.QueryInterface(resource, in DxgiD3D11Interop.IID_ID3D11Texture2D, out IntPtr frameTex) == 0 && frameTex != IntPtr.Zero)
                    {
                        try
                        {
                            DxgiD3D11Interop.Texture2DGetDesc(frameTex, out var desc);
                            if (desc.Width == (uint)Width && desc.Height == (uint)Height)
                            {
                                DxgiD3D11Interop.ContextCopyResource(_context, _ownedCopyTex, frameTex);
                                hasImage = true;
                            }
                        }
                        finally
                        {
                            DxgiD3D11Interop.Release(ref frameTex);
                        }
                    }
                }
            }
            finally
            {
                if (resource != IntPtr.Zero)
                {
                    DxgiD3D11Interop.Release(ref resource);
                }
                DxgiD3D11Interop.DupReleaseFrame(_duplication);
            }

            return new CapturedFrameResult(hasImage, hasCursorPos, cursorX, cursorY, cursorVisible, cursorShape, AccessLost: false, tsUs);
        }

        private void ReleaseResources()
        {
            DxgiD3D11Interop.Release(ref _ownedCopyTex);
            DxgiD3D11Interop.Release(ref _duplication);
            DxgiD3D11Interop.Release(ref _context);
            DxgiD3D11Interop.Release(ref _device);
            DxgiD3D11Interop.Release(ref _adapter);
        }

        public void Dispose()
        {
            ReleaseResources();
        }
    }
}
