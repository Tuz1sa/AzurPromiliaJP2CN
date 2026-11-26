using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace AzurPromiliaJP2TC.Core;

/// <summary>
/// 高速 Slicing-by-8 CRC32 計算與 GF(2) 32x32 矩陣 CRC32 等長配平工具。
/// </summary>
public static class Crc32Util
{
    private const uint Poly = 0xEDB88320u;
    private static readonly uint[][] Tables = BuildTables();
    private static readonly GF2Mat StepMatrix = BuildStepMatrix();
    private static readonly uint[] BaseCols = BuildBaseCols();

    private static uint[][] BuildTables()
    {
        var t = new uint[8][];
        for (int s = 0; s < 8; s++) t[s] = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
                c = (c >> 1) ^ ((c & 1) != 0 ? Poly : 0u);
            t[0][i] = c;
        }
        for (int s = 1; s < 8; s++)
        {
            for (int i = 0; i < 256; i++)
            {
                uint prev = t[s - 1][i];
                t[s][i] = (prev >> 8) ^ t[0][prev & 0xFFu];
            }
        }
        return t;
    }

    private static uint AdvanceByte(uint state, byte b) =>
        (state >> 8) ^ Tables[0][(state ^ b) & 0xFFu];

    private static GF2Mat BuildStepMatrix()
    {
        var cols = new uint[32];
        for (int i = 0; i < 32; i++) cols[i] = AdvanceByte(1u << i, 0);
        return new GF2Mat(cols);
    }

    private static uint[] BuildBaseCols()
    {
        var t1 = StepMatrix;
        var t2 = t1.Mul(t1);
        var t3 = t2.Mul(t1);
        GF2Mat[] pows = { t3, t2, t1, GF2Mat.Identity };
        var cols = new uint[32];
        for (int i = 0; i < 32; i++)
            cols[i] = pows[i / 8].Apply(Tables[0][1 << (i % 8)]);
        return cols;
    }

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        int p = 0, len = data.Length;
        var t = Tables;
        var t0 = t[0];
        while (p + 8 <= len)
        {
            uint lo = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p, 4));
            uint hi = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p + 4, 4));
            crc ^= lo;
            crc = t[7][crc & 0xFFu] ^
                  t[6][(crc >> 8) & 0xFFu] ^
                  t[5][(crc >> 16) & 0xFFu] ^
                  t[4][(crc >> 24) & 0xFFu] ^
                  t[3][hi & 0xFFu] ^
                  t[2][(hi >> 8) & 0xFFu] ^
                  t[1][(hi >> 16) & 0xFFu] ^
                  t[0][(hi >> 24) & 0xFFu];
            p += 8;
        }
        while (p < len)
        {
            crc = t0[(crc ^ data[p]) & 0xFFu] ^ (crc >> 8);
            p++;
        }
        return crc;
    }

    public static uint Compute(ReadOnlySpan<byte> data) =>
        Update(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    /// <summary>零初始狀態、無末尾 XOR 的線性 CRC32，滿足 ComputeRaw(A^B) == ComputeRaw(A)^ComputeRaw(B)。</summary>
    public static uint ComputeRaw(ReadOnlySpan<byte> data) =>
        Update(0u, data);

    public static uint ComputeDelta(ReadOnlySpan<byte> diffBytes, long tailLen)
    {
        uint raw = ComputeRaw(diffBytes);
        return tailLen <= 0 ? raw : StepMatrix.Power(tailLen).Apply(raw);
    }

    public static uint ComputeFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.SequentialScan);
        return ComputeStreamRange(fs, 0, fs.Length);
    }

    public static uint ComputeRange(string path, long offset, long length)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.SequentialScan);
        return ComputeStreamRange(fs, offset, length);
    }

    private static uint ComputeStreamRange(FileStream fs, long offset, long length)
    {
        if (offset < 0 || length < 0 || offset > fs.Length || length > fs.Length - offset)
            throw new InvalidDataException("CRC32 範圍超出檔案長度。");
        fs.Position = offset;
        byte[] buf = new byte[1048576];
        uint c = 0xFFFFFFFFu;
        while (length > 0)
        {
            int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, length));
            if (n == 0) throw new EndOfStreamException();
            c = Update(c, buf.AsSpan(0, n));
            length -= n;
        }
        return c ^ 0xFFFFFFFFu;
    }

    private static uint ApplyCols(uint[] cols, uint v)
    {
        uint r = 0;
        while (v != 0)
        {
            int bit = BitOperations.TrailingZeroCount(v);
            r ^= cols[bit];
            v &= v - 1;
        }
        return r;
    }

    public static uint? SolveLinear32(uint[] matCols, uint rhs)
    {
        ulong[] rows = new ulong[32];
        for (int r = 0; r < 32; r++)
        {
            ulong mask = 0;
            for (int c = 0; c < 32; c++)
                if (((matCols[c] >> r) & 1u) != 0) mask |= 1UL << c;
            if (((rhs >> r) & 1u) != 0) mask |= 1UL << 32;
            rows[r] = mask;
        }

        int[] where = new int[32];
        Array.Fill(where, -1);
        int row = 0;
        for (int col = 0; col < 32; col++)
        {
            ulong bit = 1UL << col;
            int piv = -1;
            for (int r = row; r < 32; r++)
                if ((rows[r] & bit) != 0) { piv = r; break; }
            if (piv < 0) continue;
            (rows[row], rows[piv]) = (rows[piv], rows[row]);
            ulong pivRow = rows[row];
            for (int r = 0; r < 32; r++)
                if (r != row && (rows[r] & bit) != 0) rows[r] ^= pivRow;
            where[col] = row;
            row++;
        }

        uint x = 0;
        for (int col = 0; col < 32; col++)
        {
            int w = where[col];
            if (w >= 0 && ((rows[w] >> 32) & 1UL) != 0) x |= 1u << col;
        }

        return ApplyCols(matCols, x) == rhs ? x : null;
    }

    /// <summary>
    /// 在不改變長度下，修改 data[pos..pos+4] 使整段 CRC32 等於 targetCrc。
    /// </summary>
    public static bool PatchCrc32(byte[] data, uint targetCrc, int pos)
    {
        if (pos < 0 || pos > data.Length - 4)
            throw new ArgumentOutOfRangeException(nameof(pos));

        long tailLen = data.Length - pos - 4L;
        var tTail = StepMatrix.Power(tailLen);
        var cols = new uint[32];
        for (int i = 0; i < 32; i++) cols[i] = tTail.Apply(BaseCols[i]);

        uint curCrc = Compute(data);
        uint saved = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        uint rhs = targetCrc ^ curCrc;
        uint? delta = SolveLinear32(cols, rhs);
        if (delta is null) return false;

        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), saved ^ delta.Value);
        return Compute(data) == targetCrc;
    }

    /// <summary>
    /// 透過線性基求解 cols 中子集 XOR 之和等於 rhs（最多支援 128 個候選欄位）。
    /// </summary>
    public static (UInt128 Mask, int Rank) SolveColumns(uint[] cols, uint rhs)
    {
        if (cols.Length > 128)
            throw new ArgumentException("候選欄位數量不可超過 128。", nameof(cols));

        uint[] basisVal = new uint[32];
        UInt128[] basisMask = new UInt128[32];
        int rank = 0;

        for (int i = 0; i < cols.Length; i++)
        {
            uint val = cols[i];
            UInt128 mask = UInt128.One << i;
            while (val != 0)
            {
                int bit = 31 - BitOperations.LeadingZeroCount(val);
                if (basisVal[bit] == 0)
                {
                    basisVal[bit] = val;
                    basisMask[bit] = mask;
                    rank++;
                    break;
                }
                val ^= basisVal[bit];
                mask ^= basisMask[bit];
            }
        }

        UInt128 result = UInt128.Zero;
        while (rhs != 0)
        {
            int bit = 31 - BitOperations.LeadingZeroCount(rhs);
            if (basisVal[bit] == 0)
                throw new InvalidOperationException("CRC32 置換線性基未滿秩，無法完成配平。");
            rhs ^= basisVal[bit];
            result ^= basisMask[bit];
        }
        return (result, rank);
    }

    private sealed class GF2Mat
    {
        public static readonly GF2Mat Identity = CreateIdentity();
        private readonly uint[] _cols;

        public GF2Mat(uint[] cols) => _cols = cols;

        private static GF2Mat CreateIdentity()
        {
            var c = new uint[32];
            for (int i = 0; i < 32; i++) c[i] = 1u << i;
            return new GF2Mat(c);
        }

        public uint Apply(uint v)
        {
            uint r = 0;
            while (v != 0)
            {
                int bit = BitOperations.TrailingZeroCount(v);
                r ^= _cols[bit];
                v &= v - 1;
            }
            return r;
        }

        public GF2Mat Mul(GF2Mat other)
        {
            var c = new uint[32];
            for (int i = 0; i < 32; i++) c[i] = Apply(other._cols[i]);
            return new GF2Mat(c);
        }

        public GF2Mat Power(long n)
        {
            var r = Identity;
            var b = this;
            while (n > 0)
            {
                if ((n & 1L) != 0) r = r.Mul(b);
                n >>= 1;
                if (n > 0) b = b.Mul(b);
            }
            return r;
        }
    }
}
