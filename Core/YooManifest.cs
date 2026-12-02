using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AzurPromiliaJP2TC.Core;

public sealed record YooAssetEntry(int BundleIndex, int PathKey, int DependStart, int DependCount, int Tags, int Index);

public sealed record YooBundleEntry(
    long Size, uint Crc, int NameIndex, int DependCount,
    int RefOffset, int RefCount, int AssetCount, int PackId,
    long Offset, uint Tags, int Index, byte Encrypted);

public sealed record YooPackEntry(ulong Name0, ulong Name1, ulong Hash0, ulong Hash1, long Size, uint Uid, uint Crc, string Name);

public sealed record YooSegment(int BundleIndex, long Offset, long Size, uint Crc);

/// <summary>
/// YooAsset 2.3.1 客製清單 (.bytes) 解析與校驗工具。
/// </summary>
public sealed class YooManifest
{
    private const uint Magic = 0x594F4Fu; // "OOY\0"
    private const string Base38Alpha = " 0123456789abcdefghijklmnopqrstuvwxyz.";

    public string Format { get; init; } = "";
    public string Pipeline { get; init; } = "";
    public string PackageName { get; init; } = "";
    public string Version { get; init; } = "";
    public string Note { get; init; } = "";
    public string SourceFilePath { get; init; } = "";

    public List<YooAssetEntry> Assets { get; init; } = new();
    public List<YooBundleEntry> Bundles { get; init; } = new();
    public List<YooPackEntry> Packs { get; init; } = new();

    private Dictionary<string, int>? _packByName;

    public static string DecodeBase38(ulong n)
    {
        if (n == 0) return "";
        Span<char> buf = stackalloc char[16];
        int pos = buf.Length;
        while (n > 0)
        {
            buf[--pos] = Base38Alpha[(int)(n % 38)];
            n /= 38;
        }
        return new string(buf[pos..]);
    }

    public static YooManifest ParseFile(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        var m = Parse(raw);
        return new YooManifest
        {
            Format = m.Format,
            Pipeline = m.Pipeline,
            PackageName = m.PackageName,
            Version = m.Version,
            Note = m.Note,
            SourceFilePath = path,
            Assets = m.Assets,
            Bundles = m.Bundles,
            Packs = m.Packs
        };
    }

    public static YooManifest Parse(byte[] raw)
    {
        int p = 0;
        uint ReadU32() { uint v = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p, 4)); p += 4; return v; }
        int ReadI32() { int v = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4; return v; }
        long ReadI64() { long v = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(p, 8)); p += 8; return v; }
        ulong ReadU64() { ulong v = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(p, 8)); p += 8; return v; }
        string ReadStr()
        {
            ushort n = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p, 2));
            p += 2;
            string s = Encoding.UTF8.GetString(raw, p, n);
            p += n;
            return s;
        }

        if (ReadU32() != Magic)
            throw new InvalidDataException("檔案不是有效的 YooAsset 清單格式。");

        string fmt = ReadStr();
        p += 3; // flags
        p += 8; // name_style + bundle_type
        string pipeline = ReadStr();
        string pkg = ReadStr();
        string ver = ReadStr();
        string note = ReadStr();

        int assetCount = ReadI32();
        var assets = new List<YooAssetEntry>(assetCount);
        for (int i = 0; i < assetCount; i++)
        {
            assets.Add(new YooAssetEntry(
                ReadI32(), ReadI32(), ReadI32(), ReadI32(), ReadI32(), ReadI32()));
        }

        int depCount = ReadI32();
        p += depCount * 4;

        int bundleCount = ReadI32();
        var bundles = new List<YooBundleEntry>(bundleCount);
        for (int i = 0; i < bundleCount; i++)
        {
            long size = ReadI64();
            uint crc = ReadU32();
            int nameIdx = ReadI32();
            int depCnt = ReadI32();
            int refOff = ReadI32();
            int refCnt = ReadI32();
            int assetCnt = ReadI32();
            int packId = ReadI32();
            long offset = ReadI64();
            uint tags = ReadU32();
            int idx = ReadI32();
            byte enc = raw[p];
            p += 4;
            bundles.Add(new YooBundleEntry(size, crc, nameIdx, depCnt, refOff, refCnt, assetCnt, packId, offset, tags, idx, enc));
        }

        int refPoolCount = ReadI32();
        p += refPoolCount * 4;

        int hashCount = ReadI32();
        p += hashCount * 16;

        int packCount = ReadI32();
        var packs = new List<YooPackEntry>(packCount);
        for (int i = 0; i < packCount; i++)
        {
            ulong n0 = ReadU64(), n1 = ReadU64(), h0 = ReadU64(), h1 = ReadU64();
            long sz = ReadI64();
            uint uid = ReadU32(), crc = ReadU32();
            string name = DecodeBase38(n0) + DecodeBase38(n1);
            packs.Add(new YooPackEntry(n0, n1, h0, h1, sz, uid, crc, name));
        }

        if (p != raw.Length)
            throw new InvalidDataException($"YooAsset 清單結尾存在未解析位元組：{p} != {raw.Length}");

        return new YooManifest
        {
            Format = fmt,
            Pipeline = pipeline,
            PackageName = pkg,
            Version = ver,
            Note = note,
            Assets = assets,
            Bundles = bundles,
            Packs = packs
        };
    }

    public int FindPackIndex(string packFileName)
    {
        _packByName ??= BuildPackIndex();
        if (_packByName.TryGetValue(packFileName, out int idx)) return idx;
        string stem = Path.GetFileNameWithoutExtension(packFileName);
        if (_packByName.TryGetValue(stem, out idx)) return idx;
        return -1;
    }

    private Dictionary<string, int> BuildPackIndex()
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Packs.Count; i++)
        {
            d[Packs[i].Name] = i;
            d[Path.GetFileNameWithoutExtension(Packs[i].Name)] = i;
        }
        return d;
    }

    public List<YooSegment> GetSegments(int packIndex)
    {
        var list = new List<YooSegment>();
        for (int i = 0; i < Bundles.Count; i++)
        {
            var b = Bundles[i];
            if (b.PackId == packIndex)
                list.Add(new YooSegment(i, b.Offset, b.Size, b.Crc));
        }
        list.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return list;
    }

    /// <summary>透過 VStringPool 依資產路徑精準查找對應的 Bundle 與 Pack 資訊。</summary>
    public (YooBundleEntry Bundle, YooPackEntry Pack)? FindAssetByPath(VStringPool pool, string exactAssetPath)
    {
        for (int i = 0; i < Assets.Count; i++)
        {
            string? path = pool.GetString(Assets[i].PathKey);
            if (string.Equals(path, exactAssetPath, StringComparison.OrdinalIgnoreCase))
            {
                var b = Bundles[Assets[i].BundleIndex];
                return (b, Packs[b.PackId]);
            }
        }
        return null;
    }

    /// <summary>一次掃描清單中所有符合指定資產路徑集合的項目，避免重複掃描 43 萬筆資產。</summary>
    public Dictionary<string, (YooBundleEntry Bundle, YooPackEntry Pack)> FindAssetsByPaths(VStringPool pool, IEnumerable<string> assetPaths)
    {
        var wanted = new HashSet<string>(assetPaths, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, (YooBundleEntry, YooPackEntry)>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return result;

        for (int i = 0; i < Assets.Count; i++)
        {
            string? path = pool.GetString(Assets[i].PathKey);
            if (path != null && wanted.Contains(path) && !result.ContainsKey(path))
            {
                var b = Bundles[Assets[i].BundleIndex];
                result[path] = (b, Packs[b.PackId]);
                if (result.Count == wanted.Count) break;
            }
        }
        return result;
    }

    /// <summary>回傳某個 .r 檔案相對該清單的全部驗證錯誤（空串列代表 100% 通過）。</summary>
    public List<string> VerifyPackFile(string packFilePath)
    {
        var errs = new List<string>();
        string name = Path.GetFileName(packFilePath);
        int pi = FindPackIndex(name);
        if (pi < 0)
        {
            errs.Add($"清單中找不到封包：{name}");
            return errs;
        }
        if (!File.Exists(packFilePath))
        {
            errs.Add($"檔案遺失：{packFilePath}");
            return errs;
        }

        var pk = Packs[pi];
        var fi = new FileInfo(packFilePath);
        if (fi.Length != pk.Size)
        {
            errs.Add($"封包大小不符：{fi.Length} != {pk.Size}");
            return errs;
        }
        uint fullCrc = Crc32Util.ComputeFile(packFilePath);
        if (fullCrc != pk.Crc)
            errs.Add($"整包 CRC32 不符：{fullCrc:x8} != {pk.Crc:x8}");

        foreach (var seg in GetSegments(pi))
        {
            uint segCrc = Crc32Util.ComputeRange(packFilePath, seg.Offset, seg.Size);
            if (segCrc != seg.Crc)
                errs.Add($"分段 bundle#{seg.BundleIndex} CRC32 不符：{segCrc:x8} != {seg.Crc:x8}");
        }
        return errs;
    }

    public static string? FindLatestUpdateManifestPath(string dataDir, string packageName)
    {
        string dir = Path.Combine(dataDir, ".res", packageName, "ManifestFiles");
        return FindHighestVersionManifestInDir(dir, packageName);
    }

    public static string? FindBuiltinManifestPath(string dataDir, string packageName)
    {
        string dir = Path.Combine(dataDir, "StreamingAssets", ".res", packageName);
        return FindHighestVersionManifestInDir(dir, packageName);
    }

    private static string? FindHighestVersionManifestInDir(string dir, string packageName)
    {
        if (!Directory.Exists(dir)) return null;
        var rx = new Regex($"^(?:0release|00)_{Regex.Escape(packageName)}_(\\d+)\\.bytes$", RegexOptions.IgnoreCase);
        long bestVer = -1;
        string? bestPath = null;
        foreach (string file in Directory.EnumerateFiles(dir, $"*_{packageName}_*.bytes"))
        {
            var m = rx.Match(Path.GetFileName(file));
            if (m.Success && long.TryParse(m.Groups[1].Value, out long v) && v > bestVer)
            {
                bestVer = v;
                bestPath = file;
            }
        }
        return bestPath;
    }

    /// <summary>在更新區 (.res/pkg/BundleFiles) 或內建區 (StreamingAssets/.res/pkg) 解析 .r 實體路徑。</summary>
    public static string? ResolvePackFilePath(string dataDir, string packageName, string packFileName, bool preferUpdate = true)
    {
        string updatePath = Path.Combine(dataDir, ".res", packageName, "BundleFiles", packFileName);
        string builtinPath = Path.Combine(dataDir, "StreamingAssets", ".res", packageName, packFileName);
        if (preferUpdate)
        {
            if (File.Exists(updatePath)) return updatePath;
            if (File.Exists(builtinPath)) return builtinPath;
        }
        else
        {
            if (File.Exists(builtinPath)) return builtinPath;
            if (File.Exists(updatePath)) return updatePath;
        }
        return null;
    }
}
