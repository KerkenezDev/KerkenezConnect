using System;
using System.Runtime.InteropServices;

namespace KerkenezConnect.Services.Display.Native
{
    internal static unsafe class DxgiD3D11Interop
    {
        public static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
        public static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
        public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        public static readonly Guid IID_ID3D11Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
        public static readonly Guid IID_ID3D11VideoDevice = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
        public static readonly Guid IID_ID3D11VideoContext = new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");

        public const int S_OK = 0;
        public const int E_ACCESSDENIED = unchecked((int)0x80070005);
        public const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
        public const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        public const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
        public const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
        public const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        public const int DXGI_ERROR_SESSION_DISCONNECTED = unchecked((int)0x887A0028);
        public const int DXGI_ERROR_MORE_DATA = unchecked((int)0x887A0003);

        public const int D3D_DRIVER_TYPE_UNKNOWN = 0;
        public const int D3D_DRIVER_TYPE_HARDWARE = 1;
        public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        public const uint D3D11_CREATE_DEVICE_VIDEO_SUPPORT = 0x800;
        public const uint D3D11_SDK_VERSION = 7;

        public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
        public const uint DXGI_FORMAT_NV12 = 103;
        public const uint D3D11_USAGE_DEFAULT = 0;
        public const uint D3D11_USAGE_STAGING = 3;
        public const uint D3D11_BIND_RENDER_TARGET = 0x20;
        public const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
        public const uint D3D11_CPU_ACCESS_READ = 0x20000;
        public const uint D3D11_MAP_READ = 1;

        public const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME = 1;
        public const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR = 2;
        public const uint DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR = 4;

        [DllImport("dxgi.dll")]
        public static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

        [DllImport("d3d11.dll")]
        public static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            uint* pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out IntPtr ppDevice,
            out uint pFeatureLevel,
            out IntPtr ppImmediateContext);

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DXGI_ADAPTER_DESC1
        {
            public fixed char Description[128];
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public nuint DedicatedVideoMemory;
            public nuint DedicatedSystemMemory;
            public nuint SharedSystemMemory;
            public LUID AdapterLuid;
            public uint Flags;

            public string GetDescription()
            {
                fixed (char* p = Description)
                {
                    return new string(p);
                }
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DXGI_OUTPUT_DESC
        {
            public fixed char DeviceName[32];
            public RECT DesktopCoordinates;
            public int AttachedToDesktop;
            public uint Rotation;
            public IntPtr Monitor;

            public string GetDeviceName()
            {
                fixed (char* p = DeviceName)
                {
                    return new string(p);
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DXGI_OUTDUPL_POINTER_POSITION
        {
            public POINT Position;
            public int Visible;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DXGI_OUTDUPL_FRAME_INFO
        {
            public long LastPresentTime;
            public long LastMouseUpdateTime;
            public uint AccumulatedFrames;
            public int RectsCoalesced;
            public int ProtectedContentMaskedOut;
            public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
            public uint TotalMetadataBufferSize;
            public uint PointerShapeBufferSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DXGI_OUTDUPL_POINTER_SHAPE_INFO
        {
            public uint Type;
            public uint Width;
            public uint Height;
            public uint Pitch;
            public POINT HotSpot;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DXGI_SAMPLE_DESC
        {
            public uint Count;
            public uint Quality;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public DXGI_SAMPLE_DESC SampleDesc;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_RATIONAL
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            public uint InputFrameFormat; // 0 = progressive
            public D3D11_RATIONAL InputFrameRate;
            public uint InputWidth;
            public uint InputHeight;
            public D3D11_RATIONAL OutputFrameRate;
            public uint OutputWidth;
            public uint OutputHeight;
            public uint Usage; // 0 = playback, 1 = optimal quality, 2 = optimal speed
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
        {
            public uint FourCC;
            public uint ViewDimension; // 1 = TEXTURE2D
            public uint MipSlice;
            public uint ArraySlice;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
        {
            public uint ViewDimension; // 1 = TEXTURE2D
            public uint MipSlice;
            public uint FirstArraySlice;
            public uint ArraySize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_VIDEO_PROCESSOR_STREAM
        {
            public int Enable;
            public uint OutputIndex;
            public uint InputFrameOrField;
            public uint PastFrames;
            public uint FutureFrames;
            public IntPtr* ppPastSurfaces;
            public IntPtr pInputSurface;
            public IntPtr* ppFutureSurfaces;
            public IntPtr* ppPastSurfacesRight;
            public IntPtr pInputSurfaceRight;
            public IntPtr* ppFutureSurfacesRight;
        }

        // ==================== IUnknown & Vtable Helpers ====================

        public static int QueryInterface(IntPtr obj, in Guid iid, out IntPtr ppv)
        {
            void** vtbl = *(void***)obj;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[0];
            fixed (Guid* pIid = &iid)
            fixed (IntPtr* pOut = &ppv)
            {
                return fn(obj, pIid, pOut);
            }
        }

        public static uint Release(ref IntPtr obj)
        {
            if (obj == IntPtr.Zero) return 0;
            IntPtr p = obj;
            obj = IntPtr.Zero;
            void** vtbl = *(void***)p;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2];
            return fn(p);
        }

        public static int FactoryEnumAdapters1(IntPtr factory1, uint index, out IntPtr adapter1)
        {
            void** vtbl = *(void***)factory1;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[12];
            fixed (IntPtr* pOut = &adapter1) return fn(factory1, index, pOut);
        }

        public static int AdapterGetDesc1(IntPtr adapter1, out DXGI_ADAPTER_DESC1 desc)
        {
            void** vtbl = *(void***)adapter1;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, DXGI_ADAPTER_DESC1*, int>)vtbl[10];
            fixed (DXGI_ADAPTER_DESC1* p = &desc) return fn(adapter1, p);
        }

        public static int AdapterEnumOutputs(IntPtr adapter, uint index, out IntPtr output)
        {
            void** vtbl = *(void***)adapter;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[7];
            fixed (IntPtr* pOut = &output) return fn(adapter, index, pOut);
        }

        public static int OutputGetDesc(IntPtr output, out DXGI_OUTPUT_DESC desc)
        {
            void** vtbl = *(void***)output;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>)vtbl[7];
            fixed (DXGI_OUTPUT_DESC* p = &desc) return fn(output, p);
        }

        public static int Output1DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr duplication)
        {
            void** vtbl = *(void***)output1;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtbl[22];
            fixed (IntPtr* pOut = &duplication) return fn(output1, device, pOut);
        }

        public static int DupAcquireNextFrame(IntPtr dup, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource)
        {
            void** vtbl = *(void***)dup;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>)vtbl[8];
            fixed (DXGI_OUTDUPL_FRAME_INFO* pInfo = &info)
            fixed (IntPtr* pRes = &resource)
            {
                return fn(dup, timeoutMs, pInfo, pRes);
            }
        }

        public static int DupGetFramePointerShape(IntPtr dup, uint bufSize, byte* pBuf, out uint bufSizeReq, out DXGI_OUTDUPL_POINTER_SHAPE_INFO shapeInfo)
        {
            void** vtbl = *(void***)dup;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, uint*, DXGI_OUTDUPL_POINTER_SHAPE_INFO*, int>)vtbl[11];
            fixed (uint* pReq = &bufSizeReq)
            fixed (DXGI_OUTDUPL_POINTER_SHAPE_INFO* pInfo = &shapeInfo)
            {
                return fn(dup, bufSize, pBuf, pReq, pInfo);
            }
        }

        public static int DupReleaseFrame(IntPtr dup)
        {
            void** vtbl = *(void***)dup;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[14];
            return fn(dup);
        }

        public static int DeviceCreateTexture2D(IntPtr device, in D3D11_TEXTURE2D_DESC desc, out IntPtr tex)
        {
            void** vtbl = *(void***)device;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)vtbl[5];
            fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
            fixed (IntPtr* pTex = &tex)
            {
                return fn(device, pDesc, IntPtr.Zero, pTex);
            }
        }

        public static void Texture2DGetDesc(IntPtr tex, out D3D11_TEXTURE2D_DESC desc)
        {
            void** vtbl = *(void***)tex;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>)vtbl[10];
            fixed (D3D11_TEXTURE2D_DESC* p = &desc) fn(tex, p);
        }

        public static void ContextCopyResource(IntPtr ctx, IntPtr dst, IntPtr src)
        {
            void** vtbl = *(void***)ctx;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)vtbl[47];
            fn(ctx, dst, src);
        }

        public static int ContextMap(IntPtr ctx, IntPtr res, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped)
        {
            void** vtbl = *(void***)ctx;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)vtbl[14];
            fixed (D3D11_MAPPED_SUBRESOURCE* p = &mapped) return fn(ctx, res, subresource, mapType, mapFlags, p);
        }

        public static void ContextUnmap(IntPtr ctx, IntPtr res, uint subresource)
        {
            void** vtbl = *(void***)ctx;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)vtbl[15];
            fn(ctx, res, subresource);
        }

        public static int MultithreadSetProtected(IntPtr mt, bool enable)
        {
            void** vtbl = *(void***)mt;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[5];
            return fn(mt, enable ? 1 : 0);
        }

        public static int VideoDeviceCreateEnumerator(IntPtr vidDev, in D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc, out IntPtr enumerator)
        {
            void** vtbl = *(void***)vidDev;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_VIDEO_PROCESSOR_CONTENT_DESC*, IntPtr*, int>)vtbl[10];
            fixed (D3D11_VIDEO_PROCESSOR_CONTENT_DESC* pDesc = &desc)
            fixed (IntPtr* pOut = &enumerator)
            {
                return fn(vidDev, pDesc, pOut);
            }
        }

        public static int VideoDeviceCreateProcessor(IntPtr vidDev, IntPtr enumerator, uint rateConvIdx, out IntPtr processor)
        {
            void** vtbl = *(void***)vidDev;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr*, int>)vtbl[4];
            fixed (IntPtr* pOut = &processor) return fn(vidDev, enumerator, rateConvIdx, pOut);
        }

        public static int VideoDeviceCreateInputView(IntPtr vidDev, IntPtr resource, IntPtr enumerator, in D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc, out IntPtr view)
        {
            void** vtbl = *(void***)vidDev;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC*, IntPtr*, int>)vtbl[8];
            fixed (D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC* pDesc = &desc)
            fixed (IntPtr* pOut = &view)
            {
                return fn(vidDev, resource, enumerator, pDesc, pOut);
            }
        }

        public static int VideoDeviceCreateOutputView(IntPtr vidDev, IntPtr resource, IntPtr enumerator, in D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc, out IntPtr view)
        {
            void** vtbl = *(void***)vidDev;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC*, IntPtr*, int>)vtbl[9];
            fixed (D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC* pDesc = &desc)
            fixed (IntPtr* pOut = &view)
            {
                return fn(vidDev, resource, enumerator, pDesc, pOut);
            }
        }

        public static int VideoContextBlt(IntPtr vidCtx, IntPtr processor, IntPtr outputView, uint outputFrame, uint streamCount, in D3D11_VIDEO_PROCESSOR_STREAM stream)
        {
            void** vtbl = *(void***)vidCtx;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, uint, D3D11_VIDEO_PROCESSOR_STREAM*, int>)vtbl[53];
            fixed (D3D11_VIDEO_PROCESSOR_STREAM* pStream = &stream)
            {
                return fn(vidCtx, processor, outputView, outputFrame, streamCount, pStream);
            }
        }
    }
}
