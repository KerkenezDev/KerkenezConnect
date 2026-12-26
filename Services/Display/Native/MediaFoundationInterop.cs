using System;
using System.Runtime.InteropServices;

namespace KerkenezConnect.Services.Display.Native
{
    internal static unsafe class MediaFoundationInterop
    {
        public const uint MF_VERSION = 0x00020070;
        public const uint MFSTARTUP_LITE = 1;

        public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
        public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
        public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);

        public const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
        public const uint MFT_ENUM_FLAG_ASYNCMFT = 0x00000002;
        public const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
        public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;

        public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
        public const int MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001;
        public const int MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
        public const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
        public const int MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002;
        public const int MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;

        public const int METransformNeedInput = 601;
        public const int METransformHaveOutput = 602;
        public const int METransformDrainComplete = 603;

        public const uint MF_EVENT_FLAG_NO_WAIT = 0x00000001;

        public const uint MFT_OUTPUT_DATA_BUFFER_INCOMPLETE = 0x01000000;
        public const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;

        public const uint eAVEncCommonRateControlMode_CBR = 0;
        public const uint eAVEncCommonRateControlMode_UnconstrainedVBR = 2;
        public const uint eAVEncCommonRateControlMode_LowDelayVBR = 4;

        public static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
        public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
        public static readonly Guid MFVideoFormat_NV12 = new("3231564e-0000-0010-8000-00aa00389b71");
        public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
        public static readonly Guid MFVideoFormat_HEVC = new("43564548-0000-0010-8000-00aa00389b71");

        public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");

        public static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid MF_TRANSFORM_ASYNC = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
        public static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
        public static readonly Guid MFT_FRIENDLY_NAME_Attribute = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
        public static readonly Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

        public static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
        public static readonly Guid IID_IMFMediaEventGenerator = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
        public static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
        public static readonly Guid CLSID_CMSH264EncoderMFT = new("6ca50344-051a-4ded-9779-a43305165e35");

        public static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
        public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
        public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
        public static readonly Guid CODECAPI_AVEncCommonMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
        public static readonly Guid CODECAPI_AVEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442d2f17");
        public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
        public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");

        [StructLayout(LayoutKind.Sequential)]
        public struct MFT_REGISTER_TYPE_INFO
        {
            public Guid guidMajorType;
            public Guid guidSubtype;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MFT_OUTPUT_STREAM_INFO
        {
            public uint dwFlags;
            public uint cbSize;
            public uint cbAlignment;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MFT_OUTPUT_DATA_BUFFER
        {
            public uint dwStreamID;
            public IntPtr pSample;
            public uint dwStatus;
            public IntPtr pEvents;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        public struct VARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public int lVal;
            [FieldOffset(8)] public uint ulVal;
            [FieldOffset(8)] public short boolVal;
        }

        public const ushort VT_BOOL = 11;
        public const ushort VT_UI4 = 19;

        [DllImport("mfplat.dll")]
        public static extern int MFStartup(uint version, uint dwFlags);

        [DllImport("mfplat.dll")]
        public static extern int MFShutdown();

        [DllImport("mfplat.dll")]
        public static extern int MFTEnumEx(
            Guid guidCategory,
            uint flags,
            MFT_REGISTER_TYPE_INFO* pInputType,
            MFT_REGISTER_TYPE_INFO* pOutputType,
            out IntPtr* pppMFTActivate,
            out uint pnumMFTActivate);

        [DllImport("mfplat.dll")]
        public static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);

        [DllImport("mfplat.dll")]
        public static extern int MFCreateMediaType(out IntPtr ppMFType);

        [DllImport("mfplat.dll")]
        public static extern int MFCreateSample(out IntPtr ppIMFSample);

        [DllImport("mfplat.dll")]
        public static extern int MFCreateDXGISurfaceBuffer(in Guid riid, IntPtr punkSurface, uint uSubresourceIndex, int fBottomUpWhenLinear, out IntPtr ppBuffer);

        [DllImport("mfplat.dll")]
        public static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IntPtr ppBuffer);

        [DllImport("ole32.dll")]
        public static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, in Guid riid, out IntPtr ppv);

        [DllImport("ole32.dll")]
        public static extern void CoTaskMemFree(IntPtr pv);

        // ==================== Vtable Helpers ====================

        public static int AttrGetUINT32(IntPtr attr, in Guid key, out uint val)
        {
            void** vtbl = *(void***)attr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)vtbl[7];
            fixed (Guid* k = &key) fixed (uint* v = &val) return fn(attr, k, v);
        }

        public static int AttrSetUINT32(IntPtr attr, in Guid key, uint val)
        {
            void** vtbl = *(void***)attr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)vtbl[21];
            fixed (Guid* k = &key) return fn(attr, k, val);
        }

        public static int AttrSetUINT64(IntPtr attr, in Guid key, ulong val)
        {
            void** vtbl = *(void***)attr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)vtbl[22];
            fixed (Guid* k = &key) return fn(attr, k, val);
        }

        public static int AttrSetGUID(IntPtr attr, in Guid key, in Guid val)
        {
            void** vtbl = *(void***)attr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)vtbl[24];
            fixed (Guid* k = &key) fixed (Guid* v = &val) return fn(attr, k, v);
        }

        public static string? AttrGetAllocatedString(IntPtr attr, in Guid key)
        {
            void** vtbl = *(void***)attr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, uint*, int>)vtbl[13];
            IntPtr pStr = IntPtr.Zero;
            uint cch = 0;
            fixed (Guid* k = &key)
            {
                if (fn(attr, k, &pStr, &cch) == 0 && pStr != IntPtr.Zero)
                {
                    try { return Marshal.PtrToStringUni(pStr); }
                    finally { CoTaskMemFree(pStr); }
                }
            }
            return null;
        }

        public static int ActivateObject(IntPtr activate, in Guid riid, out IntPtr ppv)
        {
            void** vtbl = *(void***)activate;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[33];
            fixed (Guid* r = &riid) fixed (IntPtr* p = &ppv) return fn(activate, r, p);
        }

        public static int ActivateShutdownObject(IntPtr activate)
        {
            void** vtbl = *(void***)activate;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[34];
            return fn(activate);
        }

        public static int DxgiManagerResetDevice(IntPtr mgr, IntPtr d3dDevice, uint resetToken)
        {
            void** vtbl = *(void***)mgr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)vtbl[7];
            return fn(mgr, d3dDevice, resetToken);
        }

        public static int MftGetAttributes(IntPtr mft, out IntPtr attrs)
        {
            void** vtbl = *(void***)mft;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[8];
            fixed (IntPtr* p = &attrs) return fn(mft, p);
        }

        public static int MftGetOutputStreamInfo(IntPtr mft, uint streamId, out MFT_OUTPUT_STREAM_INFO info)
        {
            void** vtbl = *(void***)mft;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, MFT_OUTPUT_STREAM_INFO*, int>)vtbl[7];
            fixed (MFT_OUTPUT_STREAM_INFO* p = &info) return fn(mft, streamId, p);
        }

        public static int MftSetOutputType(IntPtr mft, uint streamId, IntPtr type, uint flags = 0)
        {
            void** vtbl = *(void***)mft;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)vtbl[16];
            return fn(mft, streamId, type, flags);
        }

        public static int MftSetInputType(IntPtr mft, uint streamId, IntPtr type, uint flags = 0)
        {
            void** vtbl = *(void***)mft;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)vtbl[15];
            return fn(mft, streamId, type, flags);
        }

        public static int MftProcessMessage(IntPtr mft, int message, nuint param)
        {
            void** vtbl = *(void***)mft;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, nuint, int>)vtbl[23];
            return fn(mft, message, param);
        }

        public static int MftProcessInput(IntPtr mft, uint streamId, IntPtr sample, uint flags = 0)
        {
            void** vtbl = *(void***)mft;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)vtbl[24];
            return fn(mft, streamId, sample, flags);
        }

        public static int MftProcessOutput(IntPtr mft, uint flags, uint outputBufferCount, ref MFT_OUTPUT_DATA_BUFFER outputBuffer, out uint status)
        {
            void** vtbl = *(void***)mft;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)vtbl[25];
            fixed (MFT_OUTPUT_DATA_BUFFER* pBuf = &outputBuffer)
            fixed (uint* pStatus = &status)
            {
                return fn(mft, flags, outputBufferCount, pBuf, pStatus);
            }
        }

        public static int EventGenGetEvent(IntPtr eventGen, uint flags, out IntPtr ev)
        {
            void** vtbl = *(void***)eventGen;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[3];
            fixed (IntPtr* p = &ev) return fn(eventGen, flags, p);
        }

        public static int EventGetType(IntPtr ev, out int mediaEventType)
        {
            void** vtbl = *(void***)ev;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[33];
            fixed (int* p = &mediaEventType) return fn(ev, p);
        }

        public static int SampleAddBuffer(IntPtr sample, IntPtr buffer)
        {
            void** vtbl = *(void***)sample;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtbl[42];
            return fn(sample, buffer);
        }

        public static int SampleSetTime(IntPtr sample, long hnsTime)
        {
            void** vtbl = *(void***)sample;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtbl[36];
            return fn(sample, hnsTime);
        }

        public static int SampleGetTime(IntPtr sample, out long hnsTime)
        {
            void** vtbl = *(void***)sample;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, long*, int>)vtbl[35];
            fixed (long* p = &hnsTime) return fn(sample, p);
        }

        public static int SampleSetDuration(IntPtr sample, long hnsDuration)
        {
            void** vtbl = *(void***)sample;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtbl[38];
            return fn(sample, hnsDuration);
        }

        public static int SampleConvertToContiguousBuffer(IntPtr sample, out IntPtr buffer)
        {
            void** vtbl = *(void***)sample;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[41];
            fixed (IntPtr* p = &buffer) return fn(sample, p);
        }

        public static int BufferLock(IntPtr buffer, out byte* ppData, out uint maxLen, out uint curLen)
        {
            void** vtbl = *(void***)buffer;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)vtbl[3];
            fixed (byte** p = &ppData) fixed (uint* m = &maxLen) fixed (uint* c = &curLen) return fn(buffer, p, m, c);
        }

        public static int BufferUnlock(IntPtr buffer)
        {
            void** vtbl = *(void***)buffer;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[4];
            return fn(buffer);
        }

        public static int BufferSetCurrentLength(IntPtr buffer, uint curLen)
        {
            void** vtbl = *(void***)buffer;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vtbl[6];
            return fn(buffer, curLen);
        }

        public static int CodecApiSetValue(IntPtr codecApi, in Guid api, in VARIANT val)
        {
            void** vtbl = *(void***)codecApi;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, VARIANT*, int>)vtbl[9];
            fixed (Guid* a = &api) fixed (VARIANT* v = &val) return fn(codecApi, a, v);
        }

        public static ulong PackSizeOrRatio(uint high, uint low) => ((ulong)high << 32) | low;
    }
}
