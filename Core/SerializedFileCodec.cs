using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AzurPromiliaJP2TC.Core;

public sealed class SerializedObjectEntry
{
    public int Index { get; init; }
    public int TableEntryOffset { get; init; }
    public long PathId { get; init; }
    public long ByteStart { get; init; }
    public uint ByteSize { get; init; }
    public int TypeIndex { get; init; }
    public int ClassId { get; init; }
    public string Name { get; init; } = "";
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Unity SerializedFile v22 解析與重建工具，以及 Font / TextAsset / TMP_FontAsset / StaticText 領域物件編輯器。
/// </summary>
public sealed class SerializedFileDoc
{
    public byte[] RawBytes { get; }
    public uint Version { get; }
    public uint MetadataSize { get; }
    public long OriginalFileSize { get; }
    public long DataOffset { get; }
    public List<SerializedObjectEntry> Objects { get; }

    private SerializedFileDoc(byte[] raw, uint ver, uint metaSz, long origFileSz, long dataOff, List<SerializedObjectEntry> objs)
    {
        RawBytes = raw;
        Version = ver;
        MetadataSize = metaSz;
        OriginalFileSize = origFileSz;
        DataOffset = dataOff;
        Objects = objs;
    }

    public static SerializedFileDoc Parse(byte[] raw)
    {
        uint ver = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(8, 4));
        if (ver < 22)
            throw new NotSupportedException($"不支援的 Unity SerializedFile 版本：{ver}");

        uint metaSz = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(20, 4));
        long fileSz = BinaryPrimitives.ReadInt64BigEndian(raw.AsSpan(24, 8));
        long dataOff = BinaryPrimitives.ReadInt64BigEndian(raw.AsSpan(32, 8));

        int p = 48;
        while (raw[p++] != 0) { } // unityVersion
        p += 4; // targetPlatform
        bool enableTypeTree = raw[p++] != 0;
        int typeCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
        var classIds = new int[typeCount];
        for (int i = 0; i < typeCount; i++)
        {
            int cls = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
            classIds[i] = cls;
            p += 3; // isStripped (1) + scriptTypeIndex (2)
            if (cls == 114) p += 16; // scriptID
            p += 16; // oldTypeHash
            if (enableTypeTree)
            {
                int nodeCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
                int strBufLen = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
                p += nodeCount * 32 + strBufLen;
                int depCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
                p += depCount * 4;
            }
        }

        int objCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
        var objs = new List<SerializedObjectEntry>(objCount);
        for (int i = 0; i < objCount; i++)
        {
            p = (p + 3) & ~3;
            int entryOff = p;
            long pathId = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(p, 8)); p += 8;
            long byteStart = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(p, 8)); p += 8;
            uint byteSize = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
            int typeId = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
            int cls = classIds[typeId];

            long abs = dataOff + byteStart;
            byte[] objData = raw.AsSpan((int)abs, (int)byteSize).ToArray();
            string name = TryReadObjectName(cls, objData);

            objs.Add(new SerializedObjectEntry
            {
                Index = i,
                TableEntryOffset = entryOff,
                PathId = pathId,
                ByteStart = byteStart,
                ByteSize = byteSize,
                TypeIndex = typeId,
                ClassId = cls,
                Name = name,
                Data = objData
            });
        }

        return new SerializedFileDoc(raw, ver, metaSz, fileSz, dataOff, objs);
    }

    private static string TryReadObjectName(int cls, byte[] data)
    {
        if ((cls == 49 || cls == 128) && data.Length >= 4)
        {
            int nl = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
            if (nl > 0 && nl < 256 && 4 + nl <= data.Length)
                return Encoding.UTF8.GetString(data, 4, nl);
        }
        else if (cls == 114 && data.Length >= 32)
        {
            int nl = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(28, 4));
            if (nl > 0 && nl < 256 && 32 + nl <= data.Length)
                return Encoding.UTF8.GetString(data, 32, nl);
        }
        return "";
    }

    /// <summary>
    /// 重建 SerializedFile v22：完整保留原始中繼資料結構，僅重算物件偏移與大小。
    /// 若指定 padToExactSize，則在檔尾補零並將 m_FileSize 設為該大小（用於 resources.assets）。
    /// </summary>
    public byte[] Save(long? padToExactSize = null)
    {
        // Preserve original object data order by ascending original ByteStart
        var ordered = Objects.OrderBy(o => o.ByteStart).ThenBy(o => o.Index).ToList();

        long curRelOffset = 0;
        var newOffsets = new long[Objects.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            var o = ordered[i];
            if (i > 0) curRelOffset = (curRelOffset + 7L) & ~7L; // 8-byte alignment between objects
            newOffsets[o.Index] = curRelOffset;
            curRelOffset += o.Data.Length;
        }

        long unpaddedTotal = DataOffset + curRelOffset;
        long finalTotal = padToExactSize ?? unpaddedTotal;
        if (finalTotal < unpaddedTotal)
            throw new InvalidOperationException($"重建 SerializedFile 超出目標檔長：{unpaddedTotal:N0} > {finalTotal:N0}");

        byte[] outBuf = new byte[finalTotal];
        // Copy exact original header + metadata up to DataOffset
        Buffer.BlockCopy(RawBytes, 0, outBuf, 0, (int)DataOffset);

        // Update m_FileSize in 48-byte big-endian header
        BinaryPrimitives.WriteInt64BigEndian(outBuf.AsSpan(24, 8), finalTotal);

        // Update object table entries & copy object payloads
        foreach (var o in ordered)
        {
            long relOff = newOffsets[o.Index];
            BinaryPrimitives.WriteInt64LittleEndian(outBuf.AsSpan(o.TableEntryOffset + 8, 8), relOff);
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(o.TableEntryOffset + 16, 4), (uint)o.Data.Length);
            Buffer.BlockCopy(o.Data, 0, outBuf, (int)(DataOffset + relOff), o.Data.Length);
        }

        // Roundtrip sanity verification
        var verify = Parse(outBuf);
        if (verify.Objects.Count != Objects.Count)
            throw new InvalidOperationException("SerializedFile 重建回讀驗證失敗：物件數不符。");
        for (int i = 0; i < Objects.Count; i++)
        {
            if (verify.Objects[i].PathId != Objects[i].PathId ||
                verify.Objects[i].Data.Length != Objects[i].Data.Length)
                throw new InvalidOperationException($"SerializedFile 回讀驗證失敗：物件 PathId={Objects[i].PathId}。");
        }

        return outBuf;
    }

    // ==================== Domain Asset Helpers ====================

    private static string ReadAlignedString(byte[] data, ref int p)
    {
        int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4));
        p += 4;
        string s = len > 0 ? Encoding.UTF8.GetString(data, p, len) : "";
        p += (len + 3) & ~3;
        return s;
    }

    private static void WriteAlignedString(MemoryStream ms, string s)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(s);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf8.Length);
        ms.Write(lenBuf);
        ms.Write(utf8);
        int pad = (-utf8.Length) & 3;
        for (int i = 0; i < pad; i++) ms.WriteByte(0);
    }

    public static string ReadTextAssetScript(byte[] objData)
    {
        int p = 0;
        _ = ReadAlignedString(objData, ref p); // m_Name
        return ReadAlignedString(objData, ref p); // m_Script
    }

    public static byte[] BuildTextAsset(string name, string newScript)
    {
        using var ms = new MemoryStream(name.Length + newScript.Length + 32);
        WriteAlignedString(ms, name);
        WriteAlignedString(ms, newScript);
        return ms.ToArray();
    }

    /// <summary>
    /// 從 Unity Font (classId=128) 提取原始 OTF/TTF m_FontData 位元組。
    /// </summary>
    public static byte[] ExtractFontData(byte[] fontObjData)
    {
        int p = 0;
        _ = ReadAlignedString(fontObjData, ref p); // m_Name
        p += 52; // m_LineSpacing..m_ConvertCase
        int rectCount = BinaryPrimitives.ReadInt32LittleEndian(fontObjData.AsSpan(p, 4));
        p += 4 + rectCount * 44;
        int kernCount = BinaryPrimitives.ReadInt32LittleEndian(fontObjData.AsSpan(p, 4));
        p += 4 + kernCount * 8;
        p += 4; // m_PixelScale
        int fdLen = BinaryPrimitives.ReadInt32LittleEndian(fontObjData.AsSpan(p, 4));
        p += 4;
        return fontObjData.AsSpan(p, fdLen).ToArray();
    }

    /// <summary>
    /// 僅替換 Unity Font (classId=128) 中的 m_FontData，完整保留所有日服字型中繼屬性。
    /// </summary>
    public static byte[] ReplaceFontData(byte[] jpFontObjData, byte[] newFontBytes)
    {
        int p = 0;
        _ = ReadAlignedString(jpFontObjData, ref p); // m_Name
        p += 52;
        int rectCount = BinaryPrimitives.ReadInt32LittleEndian(jpFontObjData.AsSpan(p, 4));
        p += 4 + rectCount * 44;
        int kernCount = BinaryPrimitives.ReadInt32LittleEndian(jpFontObjData.AsSpan(p, 4));
        p += 4 + kernCount * 8;
        p += 4; // m_PixelScale

        int fdLenPos = p;
        int oldFdLen = BinaryPrimitives.ReadInt32LittleEndian(jpFontObjData.AsSpan(p, 4));
        int afterOldFd = p + 4 + ((oldFdLen + 3) & ~3);

        using var ms = new MemoryStream(fdLenPos + 4 + newFontBytes.Length + (jpFontObjData.Length - afterOldFd) + 8);
        ms.Write(jpFontObjData, 0, fdLenPos);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, newFontBytes.Length);
        ms.Write(lenBuf);
        ms.Write(newFontBytes);
        int pad = (-newFontBytes.Length) & 3;
        for (int i = 0; i < pad; i++) ms.WriteByte(0);
        ms.Write(jpFontObjData, afterOldFd, jpFontObjData.Length - afterOldFd);
        return ms.ToArray();
    }

    /// <summary>
    /// 清空 TMP_FontAsset (sdf_a00 / sdf_b00 / sdf_c00) 中的預烘焙 m_CharacterTable，
    /// 強制 TextMeshPro 改以動態 SDF 方式由繁體字型即時渲染所有繁體字元。
    /// </summary>
    public static byte[] ClearTmpCharacterTable(byte[] sdfObjData)
    {
        int p = 28; // m_GameObject(12) + m_Enabled(4) + m_Script(12)
        _ = ReadAlignedString(sdfObjData, ref p); // m_Name
        p += 4;  // hashCode
        p += 12; // material
        p += 4;  // materialHashCode
        _ = ReadAlignedString(sdfObjData, ref p); // m_Version
        _ = ReadAlignedString(sdfObjData, ref p); // m_SourceFontFileGUID
        p += 12; // m_SourceFontFile
        p += 4;  // m_AtlasPopulationMode

        // m_FaceInfo: m_FaceIndex(4) + m_FamilyName(str) + m_StyleName(str) + 18 x 4B fields (72B)
        p += 4;
        _ = ReadAlignedString(sdfObjData, ref p); // m_FamilyName
        _ = ReadAlignedString(sdfObjData, ref p); // m_StyleName
        p += 18 * 4;

        // m_GlyphTable: int count + count x 52B (Glyph: index(4), metrics(20), rect(16), scale(4), atlasIndex(4), classDefType(4) = 52B)
        int glyphCount = BinaryPrimitives.ReadInt32LittleEndian(sdfObjData.AsSpan(p, 4));
        p += 4 + glyphCount * 52;

        // m_CharacterTable: int count + count x 16B (elementType(4), unicode(4), glyphIndex(4), scale(4))
        int charTablePos = p;
        int charCount = BinaryPrimitives.ReadInt32LittleEndian(sdfObjData.AsSpan(charTablePos, 4));
        if (charCount == 0) return sdfObjData;

        // Sanity-check first entry looks like TMP_Character (elementType==1, scale==1.0f=0x3F800000)
        int firstElemType = BinaryPrimitives.ReadInt32LittleEndian(sdfObjData.AsSpan(charTablePos + 4, 4));
        uint firstScale = BinaryPrimitives.ReadUInt32LittleEndian(sdfObjData.AsSpan(charTablePos + 16, 4));
        if (firstElemType != 1 || firstScale != 0x3F800000u)
            throw new InvalidDataException($"TMP_FontAsset m_CharacterTable 偏移校驗失敗（pos={charTablePos}, elem={firstElemType}, scale=0x{firstScale:X8}）。");

        int afterCharTable = charTablePos + 4 + charCount * 16;
        byte[] result = new byte[sdfObjData.Length - charCount * 16];
        Buffer.BlockCopy(sdfObjData, 0, result, 0, charTablePos);
        // count = 0 (already zeroed)
        Buffer.BlockCopy(sdfObjData, afterCharTable, result, charTablePos + 4, sdfObjData.Length - afterCharTable);
        return result;
    }

    /// <summary>
    /// 讀取 ast_staticTextKeyConfig MonoBehaviour 中的靜態文字鍵值對。
    /// </summary>
    public static Dictionary<string, string> ReadStaticTextPairs(byte[] objData)
    {
        int p = 28;
        _ = ReadAlignedString(objData, ref p); // m_Name
        _ = ReadAlignedString(objData, ref p); // version ("jp"/"cht"/"chs")
        int count = BinaryPrimitives.ReadInt32LittleEndian(objData.AsSpan(p, 4)); p += 4;
        var dict = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string k = ReadAlignedString(objData, ref p);
            string v = ReadAlignedString(objData, ref p);
            dict[k] = v;
        }
        return dict;
    }

    /// <summary>
    /// 將日服 ast_staticTextKeyConfig 中符合 key 的項目替換為港台服繁體文字。
    /// </summary>
    public static (byte[] NewData, int TotalCount, int ReplacedCount) PatchStaticTextPairs(
        byte[] jpObjData, Dictionary<string, string> tcPairs)
    {
        int p = 28;
        _ = ReadAlignedString(jpObjData, ref p); // m_Name
        _ = ReadAlignedString(jpObjData, ref p); // version
        int countPos = p;
        int count = BinaryPrimitives.ReadInt32LittleEndian(jpObjData.AsSpan(p, 4)); p += 4;

        using var ms = new MemoryStream(jpObjData.Length);
        ms.Write(jpObjData, 0, countPos + 4); // preserve header + m_Name + version + count

        int replaced = 0;
        for (int i = 0; i < count; i++)
        {
            string k = ReadAlignedString(jpObjData, ref p);
            string v = ReadAlignedString(jpObjData, ref p);
            if (tcPairs.TryGetValue(k, out string? tcVal) && tcVal != v)
            {
                v = tcVal;
                replaced++;
            }
            WriteAlignedString(ms, k);
            WriteAlignedString(ms, v);
        }

        if (p < jpObjData.Length)
            ms.Write(jpObjData, p, jpObjData.Length - p);

        return (ms.ToArray(), count, replaced);
    }

    /// <summary>
    /// 補丁 builtInLangString / updatableBuiltInLangString CSV：將 jp 欄位替換為港台服 cht 欄位（缺項時退回使用日服自身 cht 欄）。
    /// </summary>
    public static (string PatchedCsv, int TotalRows, int ReplacedRows) PatchBuiltInLangCsv(string jpCsv, string tcCsv)
    {
        bool hasBom = jpCsv.StartsWith('\uFEFF');
        string cleanJp = hasBom ? jpCsv[1..] : jpCsv;
        string cleanTc = tcCsv.StartsWith('\uFEFF') ? tcCsv[1..] : tcCsv;

        var tcRows = ParseCsv(cleanTc);
        var tcMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (tcRows.Count > 0)
        {
            int tcKeyCol = tcRows[0].FindIndex(h => h.Trim().Equals("key", StringComparison.OrdinalIgnoreCase));
            int tcChtCol = tcRows[0].FindIndex(h => h.Trim().Equals("cht", StringComparison.OrdinalIgnoreCase));
            if (tcKeyCol >= 0 && tcChtCol >= 0)
            {
                for (int i = 1; i < tcRows.Count; i++)
                {
                    var r = tcRows[i];
                    if (r.Count > Math.Max(tcKeyCol, tcChtCol) && !string.IsNullOrEmpty(r[tcKeyCol]))
                        tcMap[r[tcKeyCol]] = r[tcChtCol];
                }
            }
        }

        var jpRows = ParseCsv(cleanJp);
        if (jpRows.Count == 0) return (jpCsv, 0, 0);

        int keyCol = jpRows[0].FindIndex(h => h.Trim().Equals("key", StringComparison.OrdinalIgnoreCase));
        int chtCol = jpRows[0].FindIndex(h => h.Trim().Equals("cht", StringComparison.OrdinalIgnoreCase));
        int jpCol = jpRows[0].FindIndex(h => h.Trim().Equals("jp", StringComparison.OrdinalIgnoreCase));
        if (keyCol < 0 || jpCol < 0)
            throw new InvalidDataException("builtInLangString CSV 欄位結構不符，找不到 key 或 jp 欄。");

        int total = 0, replaced = 0;
        for (int i = 1; i < jpRows.Count; i++)
        {
            var r = jpRows[i];
            if (r.Count <= Math.Max(keyCol, jpCol)) continue;
            string k = r[keyCol];
            if (string.IsNullOrEmpty(k)) continue;
            total++;

            string? replacement = null;
            if (tcMap.TryGetValue(k, out string? tcVal) && !string.IsNullOrEmpty(tcVal))
                replacement = tcVal;
            else if (chtCol >= 0 && r.Count > chtCol && !string.IsNullOrEmpty(r[chtCol]))
                replacement = r[chtCol];

            if (replacement != null && replacement != r[jpCol])
            {
                r[jpCol] = replacement;
                replaced++;
            }
        }

        string lineEnding = cleanJp.Contains("\r\n") ? "\r\n" : "\n";
        var sb = new StringBuilder(jpCsv.Length);
        if (hasBom) sb.Append('\uFEFF');
        for (int i = 0; i < jpRows.Count; i++)
        {
            if (i > 0) sb.Append(lineEnding);
            var r = jpRows[i];
            for (int c = 0; c < r.Count; c++)
            {
                if (c > 0) sb.Append(',');
                sb.Append(EscapeCsvField(r[c]));
            }
        }
        if (cleanJp.EndsWith('\n')) sb.Append(lineEnding);
        return (sb.ToString(), total, replaced);
    }

    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i += 2; }
                    else { inQuotes = false; i++; }
                }
                else { field.Append(c); i++; }
            }
            else
            {
                if (c == '"' && field.Length == 0) { inQuotes = true; i++; }
                else if (c == ',') { row.Add(field.ToString()); field.Clear(); i++; }
                else if (c == '\r' || c == '\n')
                {
                    row.Add(field.ToString()); field.Clear();
                    if (!(row.Count == 1 && row[0].Length == 0)) rows.Add(row);
                    row = new List<string>();
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i += 2;
                    else i++;
                }
                else { field.Append(c); i++; }
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (!(row.Count == 1 && row[0].Length == 0)) rows.Add(row);
        }
        return rows;
    }

    private static string EscapeCsvField(string s)
    {
        if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }

    // ==================== Camera Anti-Blur (NoFog) TypeTree Patcher ====================

    private static readonly HashSet<string> NoFogZeroFloatFields = new(StringComparer.Ordinal)
    {
        "void_distance", "hide_distance", "void_npc_distance", "void_npc_radius", "voidNpcRadius"
    };

    private static readonly HashSet<string> NoFogZeroIntFields = new(StringComparer.Ordinal)
    {
        "void_coefficient"
    };

    private static readonly HashSet<string> NoFogMinus360FloatFields = new(StringComparer.Ordinal)
    {
        "void_start_angle", "void_npc_angle", "void_start_angle_mount"
    };

    private static readonly HashSet<string> NoFogMinus361FloatFields = new(StringComparer.Ordinal)
    {
        "void_max_angle", "void_max_angle_mount"
    };

    private readonly record struct TypeTreeNode(byte Level, byte TypeFlags, string Type, string Name, int ByteSize, uint MetaFlag);

    private static string ResolveUnityCommonString(uint offset) => offset switch
    {
        49 => "Array",
        55 => "Base",
        60 => "BitField",
        76 => "bool",
        81 => "char",
        138 => "double",
        161 => "float",
        222 => "int",
        263 => "MonoBehaviour",
        349 => "m_Enabled",
        366 => "m_FileID",
        374 => "m_GameObject",
        427 => "m_Name",
        490 => "m_Script",
        564 => "PPtr<GameObject>",
        616 => "PPtr<MonoScript>",
        772 => "SInt16",
        779 => "SInt32",
        786 => "SInt64",
        793 => "SInt8",
        814 => "m_PathID",
        840 => "string",
        897 => "UInt16",
        904 => "UInt32",
        911 => "UInt64",
        928 => "UInt8",
        934 => "UInt32",
        952 => "unsigned int",
        981 => "vector",
        _ => ""
    };

    /// <summary>
    /// 依據 SerializedFile 內建的 TypeTree 動態定位並修改攝影機虛化 MonoBehaviour 欄位。
    /// 若此檔案不含目標欄位或無須變更，回傳 null。
    /// </summary>
    public static byte[]? PatchCameraNoFog(byte[] cabBytes, out int patchedObjectCount) =>
        PatchCameraNoFog(cabBytes, out patchedObjectCount, out _);

    /// <summary>
    /// 依據 SerializedFile 內建的 TypeTree 動態定位並修改攝影機虛化 MonoBehaviour 欄位，
    /// 同時區分「本次修改的元件數」與「已處於去除虛化目標值的元件數」。
    /// </summary>
    public static byte[]? PatchCameraNoFog(byte[] cabBytes, out int patchedObjectCount, out int alreadyPatchedObjectCount)
    {
        patchedObjectCount = 0;
        alreadyPatchedObjectCount = 0;
        if (cabBytes.AsSpan().IndexOf("void_distance"u8) < 0)
            return null;

        var doc = Parse(cabBytes);

        // Parse MonoBehaviour TypeTrees containing void_distance
        int p = 48;
        while (p < cabBytes.Length && cabBytes[p++] != 0) { } // unityVersion
        p += 4; // targetPlatform
        if (p >= cabBytes.Length || cabBytes[p++] == 0)
            return null; // TypeTree disabled

        int typeCount = BinaryPrimitives.ReadInt32LittleEndian(cabBytes.AsSpan(p, 4));
        p += 4;
        var typeTrees = new List<TypeTreeNode>?[typeCount];

        for (int i = 0; i < typeCount; i++)
        {
            int cls = BinaryPrimitives.ReadInt32LittleEndian(cabBytes.AsSpan(p, 4));
            p += 4;
            p += 3; // isStripped + scriptTypeIndex
            if (cls == 114) p += 16; // scriptID
            p += 16; // oldTypeHash

            int nodeCount = BinaryPrimitives.ReadInt32LittleEndian(cabBytes.AsSpan(p, 4));
            p += 4;
            int strBufLen = BinaryPrimitives.ReadInt32LittleEndian(cabBytes.AsSpan(p, 4));
            p += 4;

            int nodesStart = p;
            int strStart = p + nodeCount * 32;
            p = strStart + strBufLen;

            int depCount = BinaryPrimitives.ReadInt32LittleEndian(cabBytes.AsSpan(p, 4));
            p += 4 + depCount * 4;

            if (cls == 114 && strBufLen > 0 &&
                cabBytes.AsSpan(strStart, strBufLen).IndexOf("void_distance"u8) >= 0)
            {
                var nodes = new List<TypeTreeNode>(nodeCount);
                for (int k = 0; k < nodeCount; k++)
                {
                    int no = nodesStart + k * 32;
                    byte lv = cabBytes[no + 2];
                    byte tf = cabBytes[no + 3];
                    uint tOff = BinaryPrimitives.ReadUInt32LittleEndian(cabBytes.AsSpan(no + 4, 4));
                    uint nOff = BinaryPrimitives.ReadUInt32LittleEndian(cabBytes.AsSpan(no + 8, 4));
                    int bSz = BinaryPrimitives.ReadInt32LittleEndian(cabBytes.AsSpan(no + 12, 4));
                    uint meta = BinaryPrimitives.ReadUInt32LittleEndian(cabBytes.AsSpan(no + 20, 4));

                    string ReadTreeString(uint off)
                    {
                        if ((off & 0x80000000u) != 0)
                            return ResolveUnityCommonString(off & 0x7FFFFFFFu);
                        int s = strStart + (int)off;
                        int e = s;
                        int limit = strStart + strBufLen;
                        while (e < limit && cabBytes[e] != 0) e++;
                        return Encoding.ASCII.GetString(cabBytes, s, e - s);
                    }

                    nodes.Add(new TypeTreeNode(lv, tf, ReadTreeString(tOff), ReadTreeString(nOff), bSz, meta));
                }
                typeTrees[i] = nodes;
            }
        }

        foreach (var obj in doc.Objects)
        {
            if (obj.ClassId != 114) continue;
            var nodes = typeTrees[obj.TypeIndex];
            if (nodes == null || nodes.Count <= 1) continue;

            byte[] data = (byte[])obj.Data.Clone();
            int op = 0;
            int ni = 1;
            bool hitTargetField = false;
            while (ni < nodes.Count && op < data.Length)
            {
                if (!WalkAndPatchTypeTreeNode(nodes, ref ni, data, ref op, ref hitTargetField))
                    break;
            }

            if (!data.AsSpan().SequenceEqual(obj.Data))
            {
                obj.Data = data;
                patchedObjectCount++;
            }
            else if (hitTargetField)
            {
                alreadyPatchedObjectCount++;
            }
        }

        return patchedObjectCount > 0 ? doc.Save() : null;
    }

    private static bool WalkAndPatchTypeTreeNode(List<TypeTreeNode> nodes, ref int ni, byte[] data, ref int op, ref bool hitTargetField)
    {
        var nd = nodes[ni];
        int subtreeEnd = ni + 1;
        while (subtreeEnd < nodes.Count && nodes[subtreeEnd].Level > nd.Level)
            subtreeEnd++;

        bool align = (nd.MetaFlag & 0x4000u) != 0;

        if (nd.Type is "float")
        {
            if (op + 4 > data.Length) return false;
            if (NoFogZeroFloatFields.Contains(nd.Name))
            {
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(op, 4), BitConverter.SingleToInt32Bits(0f));
                hitTargetField = true;
            }
            else if (NoFogMinus360FloatFields.Contains(nd.Name))
            {
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(op, 4), BitConverter.SingleToInt32Bits(-360f));
                hitTargetField = true;
            }
            else if (NoFogMinus361FloatFields.Contains(nd.Name))
            {
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(op, 4), BitConverter.SingleToInt32Bits(-361f));
                hitTargetField = true;
            }
            op += 4;
            ni = subtreeEnd;
            return true;
        }

        if (nd.Type is "int" or "SInt32" or "UInt32" or "unsigned int")
        {
            if (op + 4 > data.Length) return false;
            if (NoFogZeroIntFields.Contains(nd.Name))
            {
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(op, 4), 0);
                hitTargetField = true;
            }
            op += 4;
            ni = subtreeEnd;
            return true;
        }

        if (nd.Type is "UInt8" or "SInt8" or "bool" or "char")
        {
            if (op + 1 > data.Length) return false;
            op += 1;
            if (align) op = (op + 3) & ~3;
            ni = subtreeEnd;
            return true;
        }

        if (nd.Type is "SInt16" or "UInt16" or "short" or "unsigned short")
        {
            if (op + 2 > data.Length) return false;
            op += 2;
            if (align) op = (op + 3) & ~3;
            ni = subtreeEnd;
            return true;
        }

        if (nd.Type is "SInt64" or "UInt64" or "double")
        {
            if (op + 8 > data.Length) return false;
            op += 8;
            if (align) op = (op + 3) & ~3;
            ni = subtreeEnd;
            return true;
        }

        if (nd.Type == "string")
        {
            if (op + 4 > data.Length) return false;
            int sl = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(op, 4));
            if (sl < 0 || op + 4 + ((sl + 3) & ~3) > data.Length) return false;
            op += 4 + ((sl + 3) & ~3);
            ni = subtreeEnd;
            return true;
        }

        if (nd.ByteSize > 0)
        {
            if (op + nd.ByteSize > data.Length) return false;
            op += nd.ByteSize;
            if (align) op = (op + 3) & ~3;
            ni = subtreeEnd;
            return true;
        }

        if ((nd.Type == "Array" || (nd.TypeFlags & 1) != 0) && ni + 2 < subtreeEnd)
        {
            if (op + 4 > data.Length) return false;
            int count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(op, 4));
            op += 4;
            if (count < 0) return false;
            int elemStart = ni + 2;
            for (int c = 0; c < count; c++)
            {
                int ci = elemStart;
                if (!WalkAndPatchTypeTreeNode(nodes, ref ci, data, ref op, ref hitTargetField))
                    return false;
            }
            if (align) op = (op + 3) & ~3;
            ni = subtreeEnd;
            return true;
        }

        if (ni + 1 < subtreeEnd)
        {
            int child = ni + 1;
            while (child < subtreeEnd)
            {
                if (!WalkAndPatchTypeTreeNode(nodes, ref child, data, ref op, ref hitTargetField))
                    return false;
            }
            if (align) op = (op + 3) & ~3;
            ni = subtreeEnd;
            return true;
        }

        return false;
    }
}
