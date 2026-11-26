using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AzurPromiliaJP2TC.Core;

public sealed record LanguageTableRow(long Id, uint VStringKey, int ValueOffsetInPlain);

public sealed record TableIndex(
    Dictionary<string, uint> BaseTables,
    Dictionary<string, Dictionary<string, uint>> LangTables,
    int IndexEndOffset);

public sealed record TablePatchResult(
    byte[] EncryptedBytes,
    int TotalRows,
    int ReplacedRows,
    int EntryPairSwaps,
    int PermutationRank,
    uint OriginalCrc32);

/// <summary>
/// 解析與補丁 LRGB1001 語言表檔案（table_data.bytes），並以字典鍵值對無害置換完成 CRC32 配平。
/// </summary>
public static class LanguageTableCodec
{
    private static ReadOnlySpan<byte> TableMagic => "LRGB1001"u8;

    public static TableIndex ReadIndex(byte[] plain)
    {
        int i = 0;
        uint ReadU32() { uint v = BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(i, 4)); i += 4; return v; }
        string ReadStr()
        {
            int n = (int)ReadU32();
            string s = Encoding.UTF8.GetString(plain, i, n);
            i += n;
            return s;
        }

        uint baseCount = ReadU32();
        var baseTables = new Dictionary<string, uint>((int)baseCount, StringComparer.Ordinal);
        for (uint k = 0; k < baseCount; k++)
            baseTables[ReadStr()] = ReadU32();

        uint langCount = ReadU32();
        var langTables = new Dictionary<string, Dictionary<string, uint>>((int)langCount, StringComparer.Ordinal);
        for (uint z = 0; z < langCount; z++)
        {
            string lang = ReadStr();
            uint tblCount = ReadU32();
            var d = new Dictionary<string, uint>((int)tblCount, StringComparer.Ordinal);
            for (uint k = 0; k < tblCount; k++)
                d[ReadStr()] = ReadU32();
            langTables[lang] = d;
        }

        return new TableIndex(baseTables, langTables, i);
    }

    public static List<LanguageTableRow> ReadRows(byte[] plain, uint physicalOffset)
    {
        int off = (int)(physicalOffset - MmapCodec.HeaderSize);
        int payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(off, 4));
        int start = off + 4;
        ReadOnlySpan<byte> t = plain.AsSpan(start, payloadLen);

        if (!t[..8].SequenceEqual(TableMagic))
            throw new InvalidDataException($"語言表魔數不符（offset={physicalOffset}）。");

        uint col = BinaryPrimitives.ReadUInt32BigEndian(t.Slice(8, 4));
        uint row = BinaryPrimitives.ReadUInt32BigEndian(t.Slice(12, 4));
        if (col != 2)
            throw new InvalidDataException($"語言表欄位數異常：{col}");

        int sumLens = 0;
        for (int k = 0; k < 4; k++)
            sumLens += (int)BinaryPrimitives.ReadUInt32BigEndian(t.Slice(16 + k * 4, 4));

        int pos = 36 + sumLens;
        uint stride = BinaryPrimitives.ReadUInt32LittleEndian(t.Slice(pos, 4));
        uint idBytes = BinaryPrimitives.ReadUInt32LittleEndian(t.Slice(pos + 4, 4));
        if (stride != 12 && row != 3)
            throw new InvalidDataException($"語言表列寬異常：stride={stride}, row={row}");

        pos += 8 + (int)idBytes;
        int dataRowCount = (int)row - 3;
        var rows = new List<LanguageTableRow>(Math.Max(0, dataRowCount));
        for (int r = 0; r < dataRowCount; r++)
        {
            long id = BinaryPrimitives.ReadInt64LittleEndian(t.Slice(pos, 8));
            uint val = BinaryPrimitives.ReadUInt32LittleEndian(t.Slice(pos + 8, 4));
            rows.Add(new LanguageTableRow(id, val, start + pos + 8));
            pos += 12;
        }
        if (pos != payloadLen)
            throw new InvalidDataException($"語言表解析結尾不符：{pos} != {payloadLen}");
        return rows;
    }

    /// <summary>
    /// 將指定語系（如 jp）中符合 (tableName, rowId) 的 VString key 原地替換，並透過索引條目對置換配平 CRC32。
    /// </summary>
    public static TablePatchResult PatchTableWithCrc(
        byte[] originalEncrypted,
        byte[] sourcePlain,
        Dictionary<string, Dictionary<long, uint>> keyReplacements,
        string targetLang = "jp")
    {
        uint origCrc = Crc32Util.Compute(originalEncrypted);
        byte[] plain = (byte[])sourcePlain.Clone();
        var origIndex = ReadIndex(sourcePlain);

        if (!origIndex.LangTables.TryGetValue(targetLang, out var langDict))
            throw new InvalidDataException($"日服語言表中找不到語系區段：{targetLang}");

        int totalRows = 0;
        int replacedRows = 0;
        foreach (var (tableName, physOff) in langDict)
        {
            var rows = ReadRows(plain, physOff);
            totalRows += rows.Count;
            if (!keyReplacements.TryGetValue(tableName, out var rowMap)) continue;
            foreach (var r in rows)
            {
                if (rowMap.TryGetValue(r.Id, out uint newKey))
                {
                    if (newKey != r.VStringKey)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(r.ValueOffsetInPlain, 4), newKey);
                        replacedRows++;
                    }
                }
            }
        }

        // Parse base table dictionary entries in index header for disjoint adjacent pair swaps
        uint baseEntryCount = BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(0, 4));
        int pos = 4;
        var entries = new List<(int Start, int End)>((int)baseEntryCount);
        for (uint e = 0; e < baseEntryCount; e++)
        {
            int start = pos;
            int strLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(pos, 4));
            pos += 4 + strLen + 4;
            entries.Add((start, pos));
        }

        int swapLimit = Math.Min(192, entries.Count - 1);
        var swaps = new List<(int A, int B, byte[] Swapped)>(swapLimit / 2);
        for (int i = 0; i < swapLimit; i += 2)
        {
            int a = entries[i].Start;
            int m = entries[i].End;
            int b = entries[i + 1].End;
            byte[] repl = new byte[b - a];
            Buffer.BlockCopy(plain, m, repl, 0, b - m);
            Buffer.BlockCopy(plain, a, repl, b - m, m - a);
            swaps.Add((a, b, repl));
        }

        byte[] candidate = MmapCodec.Encode(plain, originalEncrypted.AsSpan(0, MmapCodec.HeaderSize));
        uint baseCrc = Crc32Util.Compute(candidate);
        uint[] cols = new uint[swaps.Count];
        for (int i = 0; i < swaps.Count; i++)
        {
            var (a, b, repl) = swaps[i];
            byte[] diff = new byte[b - a];
            for (int k = 0; k < diff.Length; k++) diff[k] = (byte)(plain[a + k] ^ repl[k]);
            // Note: XOR with keystream cancels out in (plain_A ^ ks) ^ (plain_B ^ ks) == plain_A ^ plain_B!
            cols[i] = Crc32Util.ComputeDelta(diff, candidate.Length - (MmapCodec.HeaderSize + b));
        }

        var (mask, rank) = Crc32Util.SolveColumns(cols, origCrc ^ baseCrc);
        int swappedCount = 0;
        for (int i = 0; i < swaps.Count; i++)
        {
            if (((mask >> i) & UInt128.One) != UInt128.Zero)
            {
                var (a, _, repl) = swaps[i];
                Buffer.BlockCopy(repl, 0, plain, a, repl.Length);
                swappedCount++;
            }
        }

        // Verify dictionary mapping preserved 100%
        var afterIndex = ReadIndex(plain);
        if (afterIndex.BaseTables.Count != origIndex.BaseTables.Count)
            throw new InvalidOperationException("語言表索引驗證失敗：基礎表數量改變。");
        foreach (var (k, v) in origIndex.BaseTables)
            if (!afterIndex.BaseTables.TryGetValue(k, out uint v2) || v2 != v)
                throw new InvalidOperationException($"語言表索引驗證失敗：基礎表 {k} 偏移異常。");

        candidate = MmapCodec.Encode(plain, originalEncrypted.AsSpan(0, MmapCodec.HeaderSize));
        if (candidate.Length != originalEncrypted.Length || Crc32Util.Compute(candidate) != origCrc)
            throw new InvalidOperationException("語言表 CRC32 最終校驗失敗。");

        return new TablePatchResult(candidate, totalRows, replacedRows, swappedCount, rank, origCrc);
    }
}
