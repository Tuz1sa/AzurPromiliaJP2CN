using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace AzurPromiliaJP2TC.Core;

/// <summary>
/// 純 C# 實作的標準 LZ4 區塊壓縮（Hash-Chain 高壓縮模式）與解壓縮器。
/// </summary>
public static class Lz4Codec
{
    private const int MinMatch = 4;
    private const int MFLimit = 12;
    private const int LastLiterals = 5;
    private const int MaxDistance = 65535;
    private const int HashLog = 15;
    private const int HashSize = 1 << HashLog;
    private const int MaxChainLen = 32;

    public static byte[] DecompressBlock(ReadOnlySpan<byte> src, int uncompressedSize)
    {
        if (uncompressedSize == 0) return Array.Empty<byte>();
        byte[] dst = new byte[uncompressedSize];
        int sp = 0, dp = 0, srcLen = src.Length;

        while (sp < srcLen)
        {
            byte token = src[sp++];
            int litLen = token >> 4;
            if (litLen == 15)
            {
                byte b;
                do
                {
                    if (sp >= srcLen) throw new InvalidDataException("LZ4 串流截斷（litLen）。");
                    b = src[sp++];
                    litLen += b;
                } while (b == 255);
            }

            if (sp + litLen > srcLen || dp + litLen > uncompressedSize)
                throw new InvalidDataException($"LZ4 字面量越界：sp={sp}, litLen={litLen}, dp={dp}");
            src.Slice(sp, litLen).CopyTo(dst.AsSpan(dp));
            sp += litLen;
            dp += litLen;

            if (sp >= srcLen) break;

            if (sp + 2 > srcLen) throw new InvalidDataException("LZ4 串流截斷（offset）。");
            int offset = src[sp] | (src[sp + 1] << 8);
            sp += 2;
            if (offset == 0 || offset > dp)
                throw new InvalidDataException($"LZ4 無效偏移：{offset}（dp={dp}）");

            int matchLen = (token & 15) + MinMatch;
            if ((token & 15) == 15)
            {
                byte b;
                do
                {
                    if (sp >= srcLen) throw new InvalidDataException("LZ4 串流截斷（matchLen）。");
                    b = src[sp++];
                    matchLen += b;
                } while (b == 255);
            }

            if (dp + matchLen > uncompressedSize)
                throw new InvalidDataException($"LZ4 匹配長度越界：dp={dp}, matchLen={matchLen}, max={uncompressedSize}");

            int mPos = dp - offset;
            if (offset >= matchLen)
            {
                Buffer.BlockCopy(dst, mPos, dst, dp, matchLen);
                dp += matchLen;
            }
            else
            {
                for (int i = 0; i < matchLen; i++)
                    dst[dp++] = dst[mPos++];
            }
        }

        if (dp != uncompressedSize)
            throw new InvalidDataException($"LZ4 解壓長度不符：{dp} != {uncompressedSize}");
        return dst;
    }

    /// <summary>
    /// LZ4 區塊高壓縮模式（Hash-Chain + Lazy Matching），適合 128KB UnityFS 區塊與 blocksInfo。
    /// </summary>
    public static byte[] CompressBlockHC(ReadOnlySpan<byte> src)
    {
        int srcLen = src.Length;
        if (srcLen == 0) return Array.Empty<byte>();

        // Worst-case LZ4 output size
        int maxOut = srcLen + (srcLen / 255) + 16;
        byte[] dst = new byte[maxOut];
        int op = 0;

        if (srcLen < MFLimit)
        {
            op = WriteLastLiterals(src, 0, srcLen, dst, op);
            return dst[..op];
        }

        int[] head = new int[HashSize];
        Array.Fill(head, -1);
        int[] chain = new int[srcLen];
        Array.Fill(chain, -1);

        int ip = 0;
        int anchor = 0;
        int mflimit = srcLen - MFLimit;
        int matchLimit = srcLen - LastLiterals;

        static int Hash4(ReadOnlySpan<byte> s, int pos)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(pos, 4));
            return (int)((v * 2654435761u) >> (32 - HashLog));
        }

        static void InsertHash(ReadOnlySpan<byte> s, int[] headArr, int[] chainArr, int pos)
        {
            int h = Hash4(s, pos);
            chainArr[pos] = headArr[h];
            headArr[h] = pos;
        }

        static (int BestLen, int BestPos) FindBestMatch(ReadOnlySpan<byte> s, int[] headArr, int[] chainArr, int matchLim, int pos)
        {
            int h = Hash4(s, pos);
            int cur = headArr[h];
            int bestLen = MinMatch - 1;
            int bestPos = -1;
            int minPos = Math.Max(0, pos - MaxDistance);
            uint target4 = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(pos, 4));
            int steps = 0;

            while (cur >= minPos && steps < MaxChainLen)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(cur, 4)) == target4)
                {
                    int len = MinMatch;
                    int maxLen = matchLim - pos;
                    while (len + 8 <= maxLen &&
                           BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(cur + len, 8)) ==
                           BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(pos + len, 8)))
                    {
                        len += 8;
                    }
                    while (len < maxLen && s[cur + len] == s[pos + len]) len++;

                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestPos = cur;
                        if (len >= 128 || pos + len >= matchLim) break;
                    }
                }
                cur = chainArr[cur];
                steps++;
            }
            return (bestLen, bestPos);
        }

        while (ip <= mflimit)
        {
            var (bestLen, bestPos) = FindBestMatch(src, head, chain, matchLimit, ip);
            InsertHash(src, head, chain, ip);

            if (bestPos < 0)
            {
                ip++;
                continue;
            }

            // Lazy evaluation: check if ip+1 yields a longer match
            if (ip + 1 <= mflimit && bestLen < 64)
            {
                var (nextLen, nextPos) = FindBestMatch(src, head, chain, matchLimit, ip + 1);
                if (nextPos >= 0 && nextLen > bestLen + 1)
                {
                    ip++;
                    InsertHash(src, head, chain, ip);
                    bestLen = nextLen;
                    bestPos = nextPos;
                }
            }

            // Emit sequence: literals [anchor..ip) + match (bestPos, bestLen)
            int litLen = ip - anchor;
            int matchCode = bestLen - MinMatch;
            int tokenPos = op++;
            byte token = (byte)((Math.Min(litLen, 15) << 4) | Math.Min(matchCode, 15));
            dst[tokenPos] = token;

            if (litLen >= 15)
            {
                int rem = litLen - 15;
                while (rem >= 255) { dst[op++] = 255; rem -= 255; }
                dst[op++] = (byte)rem;
            }

            src.Slice(anchor, litLen).CopyTo(dst.AsSpan(op));
            op += litLen;

            int offset = ip - bestPos;
            dst[op++] = (byte)(offset & 0xFF);
            dst[op++] = (byte)(offset >> 8);

            if (matchCode >= 15)
            {
                int rem = matchCode - 15;
                while (rem >= 255) { dst[op++] = 255; rem -= 255; }
                dst[op++] = (byte)rem;
            }

            // Insert skipped positions into hash chain (cap insertions for long zero runs)
            int endIp = ip + bestLen;
            int insertEnd = Math.Min(endIp, mflimit + 1);
            if (bestLen <= 64)
            {
                for (int p = ip + 1; p < insertEnd; p++) InsertHash(src, head, chain, p);
            }
            else
            {
                // Insert start and tail of very long runs for speed
                for (int p = ip + 1; p < Math.Min(ip + 8, insertEnd); p++) InsertHash(src, head, chain, p);
                for (int p = Math.Max(ip + 8, insertEnd - 8); p < insertEnd; p++) InsertHash(src, head, chain, p);
            }

            ip = endIp;
            anchor = ip;
        }

        op = WriteLastLiterals(src, anchor, srcLen - anchor, dst, op);
        return dst[..op];
    }

    /// <summary>
    /// LZ4 精確反向動態規劃最優壓縮模式（Backward-DP Optimal Parser）。
    /// 專為小型高壓縮比 UnityFS 封包（如攝影機 Prefab）設計，可確保修改後完美回裝原始槽位。
    /// </summary>
    public static byte[] CompressBlockOptimal(ReadOnlySpan<byte> src)
    {
        int n = src.Length;
        if (n == 0) return Array.Empty<byte>();
        if (n < MFLimit)
        {
            byte[] small = new byte[n + 2];
            int sop = WriteLastLiterals(src, 0, n, small, 0);
            return small[..sop];
        }

        const int OptHashBits = 16;
        const int OptHashSize = 1 << OptHashBits;
        const int OptMaxChain4 = 1024;
        const int OptMaxChain8 = 2048;
        const int OptMaxChain16 = 2048;

        int[] head4 = new int[OptHashSize];
        int[] head8 = new int[OptHashSize];
        int[] head16 = new int[OptHashSize];
        Array.Fill(head4, -1);
        Array.Fill(head8, -1);
        Array.Fill(head16, -1);
        int[] prev4 = new int[n];
        int[] prev8 = new int[n];
        int[] prev16 = new int[n];
        Array.Fill(prev4, -1);
        Array.Fill(prev8, -1);
        Array.Fill(prev16, -1);

        static int Hash4Opt(ReadOnlySpan<byte> s, int pos) =>
            (int)((BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(pos, 4)) * 2654435761u) >> (32 - OptHashBits));

        static int Hash8Opt(ReadOnlySpan<byte> s, int pos) =>
            (int)(((BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(pos, 8)) * 11400714819323198485UL) >> (64 - OptHashBits)));

        static int Hash16Opt(ReadOnlySpan<byte> s, int pos)
        {
            ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(pos, 8));
            ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(pos + 8, 8));
            return (int)((((lo * 11400714819323198485UL) ^ (hi * 14029467366897019727UL)) >> (64 - OptHashBits)));
        }

        static int MeasureMatch(ReadOnlySpan<byte> s, int a, int b, int maxL)
        {
            int l = 0;
            while (l + 8 <= maxL &&
                   BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(a + l, 8)) ==
                   BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(b + l, 8)))
            {
                l += 8;
            }
            while (l < maxL && s[a + l] == s[b + l]) l++;
            return l;
        }

        int matchLimit = n - LastLiterals;
        int mflimit = n - MFLimit;

        int[] bestLen = new int[n];
        int[] bestOff = new int[n];

        for (int i = 0; i <= mflimit; i++)
        {
            int minPos = Math.Max(0, i - MaxDistance);
            int maxL = matchLimit - i;
            int bLen = 0, bPos = -1;

            int h4 = Hash4Opt(src, i);
            int cur4 = head4[h4];
            prev4[i] = cur4;
            head4[h4] = i;

            int cur8 = -1;
            if (i + 8 <= matchLimit)
            {
                int h8 = Hash8Opt(src, i);
                cur8 = head8[h8];
                prev8[i] = cur8;
                head8[h8] = i;
            }

            int cur16 = -1;
            if (i + 16 <= matchLimit)
            {
                int h16 = Hash16Opt(src, i);
                cur16 = head16[h16];
                prev16[i] = cur16;
                head16[h16] = i;
            }

            // 1. Check 16-byte hash chain first (immediately catches long matches across 0x00000000 / 0x3F800000)
            if (cur16 >= minPos)
            {
                ulong tLo = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(i, 8));
                ulong tHi = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(i + 8, 8));
                int steps = 0;
                int cur = cur16;
                while (cur >= minPos && steps < OptMaxChain16 && bLen < maxL)
                {
                    if (BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(cur, 8)) == tLo &&
                        BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(cur + 8, 8)) == tHi)
                    {
                        int l = 16 + MeasureMatch(src, cur + 16, i + 16, maxL - 16);
                        if (l > bLen) { bLen = l; bPos = cur; }
                    }
                    cur = prev16[cur];
                    steps++;
                }
            }

            // 2. Check 8-byte hash chain
            if (cur8 >= minPos && bLen < maxL)
            {
                ulong t8 = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(i, 8));
                int steps = 0;
                int cur = cur8;
                while (cur >= minPos && steps < OptMaxChain8 && bLen < maxL)
                {
                    if (BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(cur, 8)) == t8)
                    {
                        int l = 8 + MeasureMatch(src, cur + 8, i + 8, maxL - 8);
                        if (l > bLen) { bLen = l; bPos = cur; }
                    }
                    cur = prev8[cur];
                    steps++;
                }
            }

            // 3. Check 4-byte hash chain (for short 4..7 byte matches and nearby matches)
            if (cur4 >= minPos && bLen < maxL)
            {
                uint t4 = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(i, 4));
                int steps = 0;
                int cur = cur4;
                while (cur >= minPos && steps < OptMaxChain4 && bLen < maxL)
                {
                    if (BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(cur, 4)) == t4)
                    {
                        int l = MinMatch + MeasureMatch(src, cur + MinMatch, i + MinMatch, maxL - MinMatch);
                        if (l > bLen) { bLen = l; bPos = cur; }
                    }
                    cur = prev4[cur];
                    steps++;
                }
            }

            if (bLen >= MinMatch)
            {
                bestLen[i] = bLen;
                bestOff[i] = i - bPos;
            }
        }

        static int ExtraBytes(int v) => v < 15 ? 0 : 1 + (v - 15) / 255;

        const int Inf = int.MaxValue / 4;
        int[] costSeq = new int[n + 1];
        int[] costMatch = new int[n + 1];
        int[] pickML = new int[n + 1];
        int[] pickLit = new int[n + 1];
        Array.Fill(costMatch, Inf);
        costSeq[n] = 0;

        int globalBestM = -1;
        int globalBestVal = Inf;

        for (int i = n - 1; i >= 0; i--)
        {
            int bl = bestLen[i];
            if (bl >= MinMatch)
            {
                int bmCost = Inf;
                int bmLen = 0;
                int denseLimit = Math.Min(bl, 274);
                for (int ml = MinMatch; ml <= denseLimit; ml++)
                {
                    int c = 2 + ExtraBytes(ml - MinMatch) + costSeq[i + ml];
                    if (c < bmCost)
                    {
                        bmCost = c;
                        bmLen = ml;
                    }
                }
                if (bl > denseLimit)
                {
                    int tailStart = Math.Max(denseLimit + 1, bl - 16);
                    for (int ml = tailStart; ml <= bl; ml++)
                    {
                        int c = 2 + ExtraBytes(ml - MinMatch) + costSeq[i + ml];
                        if (c < bmCost)
                        {
                            bmCost = c;
                            bmLen = ml;
                        }
                    }
                }
                costMatch[i] = bmCost;
                pickML[i] = bmLen;
                int val = bmCost + i;
                if (val < globalBestVal)
                {
                    globalBestVal = val;
                    globalBestM = i;
                }
            }

            int rem = n - i;
            int bestC = 1 + ExtraBytes(rem) + rem;
            int bestL = rem;

            int mMax = Math.Min(mflimit, i + 270);
            for (int m = i; m <= mMax; m++)
            {
                int cm = costMatch[m];
                if (cm >= Inf / 2) continue;
                int lit = m - i;
                int c = 1 + ExtraBytes(lit) + lit + cm;
                if (c < bestC)
                {
                    bestC = c;
                    bestL = lit;
                }
            }

            if (globalBestM > mMax)
            {
                int lit = globalBestM - i;
                int c = 1 + ExtraBytes(lit) + lit + costMatch[globalBestM];
                if (c < bestC)
                {
                    bestC = c;
                    bestL = lit;
                }
            }

            costSeq[i] = bestC;
            pickLit[i] = bestL;
        }

        byte[] dst = new byte[costSeq[0] + 16];
        int pos = 0, op = 0;
        while (pos < n)
        {
            int lit = pickLit[pos];
            bool isLast = (pos + lit == n);
            int ml = isLast ? 0 : pickML[pos + lit];
            int mc = ml > 0 ? ml - MinMatch : 0;

            dst[op++] = (byte)((Math.Min(lit, 15) << 4) | Math.Min(mc, 15));
            if (lit >= 15)
            {
                int r = lit - 15;
                while (r >= 255) { dst[op++] = 255; r -= 255; }
                dst[op++] = (byte)r;
            }

            src.Slice(pos, lit).CopyTo(dst.AsSpan(op));
            op += lit;
            pos += lit;

            if (!isLast)
            {
                int off = bestOff[pos];
                dst[op++] = (byte)(off & 0xFF);
                dst[op++] = (byte)(off >> 8);
                if (mc >= 15)
                {
                    int r = mc - 15;
                    while (r >= 255) { dst[op++] = 255; r -= 255; }
                    dst[op++] = (byte)r;
                }
                pos += ml;
            }
        }

        return dst[..op];
    }

    private static int WriteLastLiterals(ReadOnlySpan<byte> src, int anchor, int litLen, byte[] dst, int op)
    {
        dst[op++] = (byte)(Math.Min(litLen, 15) << 4);
        if (litLen >= 15)
        {
            int rem = litLen - 15;
            while (rem >= 255) { dst[op++] = 255; rem -= 255; }
            dst[op++] = (byte)rem;
        }
        src.Slice(anchor, litLen).CopyTo(dst.AsSpan(op));
        return op + litLen;
    }
}
