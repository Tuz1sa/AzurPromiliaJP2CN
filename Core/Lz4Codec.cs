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
