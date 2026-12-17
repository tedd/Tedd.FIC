using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Tedd.FIC;

/// <summary>Zero-dependency, division-free 4-way interleaved Order-0 rANS codec for per-strip compression.</summary>
internal static unsafe class Rans4
{
    private const int ScaleBits = 12;
    private const uint Scale = 1u << ScaleBits;
    private const uint RansL = 1u << 16;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryCompress(ReadOnlySpan<byte> src, Span<byte> dst, out int written)
    {
        written = 0;
        int n = src.Length;
        if (n < 64 || dst.Length < 48) return false;

        uint* freq = stackalloc uint[256];
        new Span<uint>(freq, 256).Clear();
        fixed (byte* sp = src)
        {
            int i = 0;
            for (; i + 4 <= n; i += 4)
            {
                freq[sp[i]]++;
                freq[sp[i + 1]]++;
                freq[sp[i + 2]]++;
                freq[sp[i + 3]]++;
            }
            for (; i < n; i++) freq[sp[i]]++;
        }

        ushort* nfreq = stackalloc ushort[256];
        ushort* cum = stackalloc ushort[256];
        ulong* rcp = stackalloc ulong[256];
        byte* rsh = stackalloc byte[256];
        uint* xMax = stackalloc uint[256];

        // Normalize frequencies to sum == Scale (4096)
        int sum = 0, maxIdx = 0;
        uint maxF = 0;
        int nz = 0;
        for (int i = 0; i < 256; i++)
        {
            uint fr = freq[i];
            if (fr == 0) { nfreq[i] = 0; continue; }
            nz++;
            if (fr > maxF) { maxF = fr; maxIdx = i; }
            int f = (int)((ulong)fr * Scale / (uint)n);
            if (f == 0) f = 1;
            nfreq[i] = (ushort)f;
            sum += f;
        }
        if (nz == 0) return false;
        int diff = (int)Scale - sum;
        if (diff > 0) nfreq[maxIdx] = (ushort)(nfreq[maxIdx] + diff);
        else
        {
            int rem = -diff;
            while (rem > 0)
            {
                bool prog = false;
                for (int i = 0; i < 256 && rem > 0; i++)
                    if (nfreq[i] > 1) { nfreq[i]--; rem--; prog = true; }
                if (!prog) return false;
            }
        }

        // Precompute division-free reciprocals: q = (state * rcp) >> rsh
        ushort c = 0;
        for (int i = 0; i < 256; i++)
        {
            ushort f = nfreq[i];
            cum[i] = c;
            c += f;
            if (f == 0) continue;
            xMax[i] = ((RansL >> ScaleBits) << 16) * f;
            if (f == 1)
            {
                rcp[i] = 1UL << 32;
                rsh[i] = 32;
            }
            else
            {
                int k = 32 - BitOperations.LeadingZeroCount((uint)(f - 1));
                rcp[i] = ((1UL << (32 + k)) + (uint)f - 1) / (uint)f;
                rsh[i] = (byte)(32 + k);
            }
        }

        int hdrBytes = 32 + ((nz * 12 + 7) >> 3);
        if (hdrBytes + 16 >= n || hdrBytes + 16 > dst.Length) return false;

        // Write 32-byte presence bitmap + 12-bit packed (freq - 1)
        dst.Slice(0, 32).Clear();
        int hdr = 32;
        uint packAcc = 0;
        int packBit = 0;
        for (int i = 0; i < 256; i++)
        {
            ushort f = nfreq[i];
            if (f == 0) continue;
            dst[i >> 3] |= (byte)(1 << (i & 7));
            packAcc |= (uint)(f - 1) << packBit;
            packBit += 12;
            while (packBit >= 8) { dst[hdr++] = (byte)packAcc; packAcc >>= 8; packBit -= 8; }
        }
        if (packBit > 0) dst[hdr++] = (byte)packAcc;

        // Encode backwards into a pooled temporary buffer
        int tmpLen = n + 64;
        byte[] tmp = ArrayPool<byte>.Shared.Rent(tmpLen);
        try
        {
            fixed (byte* sp = src, tp = tmp, dp = dst)
            {
                byte* outp = tp + tmpLen;
                uint s0 = RansL, s1 = RansL, s2 = RansL, s3 = RansL;
                int n4 = n & ~3;
                for (int i = n - 1; i >= n4; i--)
                {
                    byte b = sp[i];
                    if (s0 >= xMax[b]) { outp -= 2; *(ushort*)outp = (ushort)s0; s0 >>= 16; }
                    uint q = (uint)((s0 * rcp[b]) >> rsh[b]);
                    s0 = (q << ScaleBits) + (s0 - q * nfreq[b]) + cum[b];
                }
                for (int i = n4 - 4; i >= 0; i -= 4)
                {
                    if (outp < tp + 8) return false;
                    byte b3 = sp[i + 3], b2 = sp[i + 2], b1 = sp[i + 1], b0 = sp[i];
                    if (s3 >= xMax[b3]) { outp -= 2; *(ushort*)outp = (ushort)s3; s3 >>= 16; }
                    uint q3 = (uint)((s3 * rcp[b3]) >> rsh[b3]);
                    s3 = (q3 << ScaleBits) + (s3 - q3 * nfreq[b3]) + cum[b3];

                    if (s2 >= xMax[b2]) { outp -= 2; *(ushort*)outp = (ushort)s2; s2 >>= 16; }
                    uint q2 = (uint)((s2 * rcp[b2]) >> rsh[b2]);
                    s2 = (q2 << ScaleBits) + (s2 - q2 * nfreq[b2]) + cum[b2];

                    if (s1 >= xMax[b1]) { outp -= 2; *(ushort*)outp = (ushort)s1; s1 >>= 16; }
                    uint q1 = (uint)((s1 * rcp[b1]) >> rsh[b1]);
                    s1 = (q1 << ScaleBits) + (s1 - q1 * nfreq[b1]) + cum[b1];

                    if (s0 >= xMax[b0]) { outp -= 2; *(ushort*)outp = (ushort)s0; s0 >>= 16; }
                    uint q0 = (uint)((s0 * rcp[b0]) >> rsh[b0]);
                    s0 = (q0 << ScaleBits) + (s0 - q0 * nfreq[b0]) + cum[b0];
                }
                int bodyLen = (int)((tp + tmpLen) - outp);
                int total = hdr + 16 + bodyLen;
                if (total >= n || total > dst.Length) return false;
                *(uint*)(dp + hdr) = s0;
                *(uint*)(dp + hdr + 4) = s1;
                *(uint*)(dp + hdr + 8) = s2;
                *(uint*)(dp + hdr + 12) = s3;
                if (bodyLen > 0) Buffer.MemoryCopy(outp, dp + hdr + 16, bodyLen, bodyLen);
                written = total;
                return true;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(tmp); }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryDecompress(ReadOnlySpan<byte> src, Span<byte> dst, out int written)
    {
        written = 0;
        int n = dst.Length;
        int srcLen = src.Length;
        if (srcLen < 48) return false;
        uint* lut = stackalloc uint[(int)Scale];
        fixed (byte* sp0 = src, dp = dst)
        {
            int hdr = 32;
            uint packAcc = 0;
            int packBit = 0;
            uint c = 0;
            for (int i = 0; i < 256; i++)
            {
                if ((sp0[i >> 3] & (1 << (i & 7))) == 0) continue;
                while (packBit < 12)
                {
                    if (hdr >= srcLen) return false;
                    packAcc |= (uint)sp0[hdr++] << packBit;
                    packBit += 8;
                }
                uint f = (packAcc & 4095) + 1;
                packAcc >>= 12;
                packBit -= 12;
                if (c + f > Scale) return false;
                uint fBase = (f << 20) | (uint)i;
                for (uint j = 0; j < f; j++) lut[c + j] = fBase | (j << 8);
                c += f;
            }
            if (c != Scale || packAcc != 0 || hdr + 16 > srcLen) return false;

            uint s0 = *(uint*)(sp0 + hdr);
            uint s1 = *(uint*)(sp0 + hdr + 4);
            uint s2 = *(uint*)(sp0 + hdr + 8);
            uint s3 = *(uint*)(sp0 + hdr + 12);
            if (s0 < RansL || s1 < RansL || s2 < RansL || s3 < RansL) return false;

            byte* p = sp0 + hdr + 16;
            byte* pEnd = sp0 + srcLen;
            int n4 = n & ~3;
            for (int i = 0; i < n4; i += 4)
            {
                uint e0 = lut[s0 & 4095]; dp[i] = (byte)e0;
                uint e1 = lut[s1 & 4095]; dp[i + 1] = (byte)e1;
                uint e2 = lut[s2 & 4095]; dp[i + 2] = (byte)e2;
                uint e3 = lut[s3 & 4095]; dp[i + 3] = (byte)e3;
                s0 = (e0 >> 20) * (s0 >> ScaleBits) + ((e0 >> 8) & 4095);
                s1 = (e1 >> 20) * (s1 >> ScaleBits) + ((e1 >> 8) & 4095);
                s2 = (e2 >> 20) * (s2 >> ScaleBits) + ((e2 >> 8) & 4095);
                s3 = (e3 >> 20) * (s3 >> ScaleBits) + ((e3 >> 8) & 4095);
                if (s0 < RansL) { if (p + 2 > pEnd) return false; s0 = (s0 << 16) | *(ushort*)p; p += 2; }
                if (s1 < RansL) { if (p + 2 > pEnd) return false; s1 = (s1 << 16) | *(ushort*)p; p += 2; }
                if (s2 < RansL) { if (p + 2 > pEnd) return false; s2 = (s2 << 16) | *(ushort*)p; p += 2; }
                if (s3 < RansL) { if (p + 2 > pEnd) return false; s3 = (s3 << 16) | *(ushort*)p; p += 2; }
            }
            for (int i = n4; i < n; i++)
            {
                uint e0 = lut[s0 & 4095]; dp[i] = (byte)e0;
                s0 = (e0 >> 20) * (s0 >> ScaleBits) + ((e0 >> 8) & 4095);
                if (s0 < RansL) { if (p + 2 > pEnd) return false; s0 = (s0 << 16) | *(ushort*)p; p += 2; }
            }
            if (p != pEnd || s0 != RansL || s1 != RansL || s2 != RansL || s3 != RansL) return false;
            written = n;
            return true;
        }
    }
}
