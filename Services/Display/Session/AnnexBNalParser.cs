using System;
using System.Collections.Generic;

namespace KerkenezConnect.Services.Display.Session
{
    public readonly record struct NalUnitSpan(int Offset, int Length, byte NalType);

    /// <summary>
    /// Zero-dependency Annex-B NAL unit parser for H.264 (AVC) and H.265 (HEVC).
    /// Extracts VPS/SPS/PPS parameter sets for CodecConfig frames and detects IDR keyframes.
    /// </summary>
    public static class AnnexBNalParser
    {
        public static List<NalUnitSpan> ParseNalUnits(ReadOnlySpan<byte> data, bool isHevc)
        {
            var units = new List<NalUnitSpan>(8);
            int i = 0;
            int n = data.Length;

            while (i < n)
            {
                int start = FindStartCode(data, i, out int scLen);
                if (start < 0) break;

                int nalStart = start + scLen;
                if (nalStart >= n) break;

                int next = FindStartCode(data, nalStart, out _);
                int nalEnd = next >= 0 ? next : n;

                byte hdr = data[nalStart];
                byte nalType = isHevc
                    ? (byte)((hdr >> 1) & 0x3F)
                    : (byte)(hdr & 0x1F);

                units.Add(new NalUnitSpan(start, nalEnd - start, nalType));
                i = nalEnd;
            }

            return units;
        }

        public static byte[] ExtractCodecConfig(ReadOnlySpan<byte> data, bool isHevc)
        {
            var units = ParseNalUnits(data, isHevc);
            int total = 0;
            foreach (var u in units)
            {
                if (IsConfigNal(u.NalType, isHevc)) total += u.Length;
            }
            if (total == 0) return Array.Empty<byte>();

            byte[] result = new byte[total];
            int pos = 0;
            foreach (var u in units)
            {
                if (IsConfigNal(u.NalType, isHevc))
                {
                    data.Slice(u.Offset, u.Length).CopyTo(result.AsSpan(pos));
                    pos += u.Length;
                }
            }
            return result;
        }

        public static bool ContainsKeyframe(ReadOnlySpan<byte> data, bool isHevc)
        {
            foreach (var u in ParseNalUnits(data, isHevc))
            {
                if (isHevc)
                {
                    // HEVC IDR_W_RADL(19), IDR_N_LP(20), CRA_NUT(21)
                    if (u.NalType is 19 or 20 or 21) return true;
                }
                else
                {
                    // H.264 IDR slice (5)
                    if (u.NalType == 5) return true;
                }
            }
            return false;
        }

        private static bool IsConfigNal(byte nalType, bool isHevc)
        {
            return isHevc
                ? nalType is 32 or 33 or 34 // VPS, SPS, PPS
                : nalType is 7 or 8;        // SPS, PPS
        }

        private static int FindStartCode(ReadOnlySpan<byte> data, int from, out int startCodeLen)
        {
            int n = data.Length;
            for (int i = from; i <= n - 3; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    if (data[i + 2] == 1)
                    {
                        startCodeLen = 3;
                        return i;
                    }
                    if (i <= n - 4 && data[i + 2] == 0 && data[i + 3] == 1)
                    {
                        startCodeLen = 4;
                        return i;
                    }
                }
            }
            startCodeLen = 0;
            return -1;
        }
    }
}
