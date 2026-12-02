using System.IO;
using System.Text;
using System.Text.Json;
using AzurPromiliaJP2TC.Core;

namespace AzurPromiliaJP2TC.Services;

/// <summary>
/// 功能 ①：从国服游戏文件夹动态提取语言包（文字表、启动内置文案、静态文字与简体字体），
/// 储存於独立工作文件夹的 LanguagePack 目录中，供本机或打包分享後一键应用。
/// </summary>
public sealed class LanguagePackService
{
    public const string MetaFileName = "pack_meta.json";
    public const string TablesFileName = "chs_tables.bin.gz";
    public const string StaticTextFileName = "static_text.json";
    public const string BuiltInCsvFileName = "builtin_lang.csv";
    public const string UpdatableBuiltInCsvFileName = "updatable_builtin_lang.csv";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly string _packDir;

    public LanguagePackService(string? packDir = null)
    {
        _packDir = packDir ?? GamePathHelper.LanguagePackDir;
    }

    public string PackDirectory => _packDir;

    public LanguagePackMetadata? TryLoadMetadata(out string? errorReason)
    {
        errorReason = null;
        string metaPath = Path.Combine(_packDir, MetaFileName);
        if (!File.Exists(metaPath)) return null;

        try
        {
            var meta = JsonSerializer.Deserialize<LanguagePackMetadata>(File.ReadAllText(metaPath, Encoding.UTF8));
            if (meta == null)
            {
                errorReason = "语言包描述档内容为空。";
                return null;
            }
            if (!File.Exists(Path.Combine(_packDir, TablesFileName)))
            {
                errorReason = "语言包缺少核心文字资料档（chs_tables.bin.gz）。";
                return null;
            }
            return meta;
        }
        catch (Exception ex)
        {
            errorReason = $"读取本机语言包失败：{ex.Message}";
            return null;
        }
    }

    public void VerifyLocalPackFiles(LanguagePackMetadata meta)
    {
        foreach (var (rel, expectedSha) in meta.FileSha256)
        {
            string full = GamePathHelper.GetSafeChildPath(_packDir, rel);
            if (!File.Exists(full))
                throw new FileNotFoundException($"本机语言包文件遗失：{rel}");
            string actual = GamePathHelper.ComputeFileSha256(full);
            if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"本机语言包文件校验失败（可能已损毁）：{rel}");
        }
    }

    public async Task<LanguagePackMetadata> ExtractFromCnAsync(
        string tcSelectedFolder,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => ExtractFromCnCore(tcSelectedFolder, progress, ct), ct);
    }

    private LanguagePackMetadata ExtractFromCnCore(
        string tcSelectedFolder,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        void Report(double pct, string stage, string? log = null) =>
            progress?.Report(new OperationProgress(pct, stage, log));

        var resolved = GamePathHelper.ResolveCnDataDir(tcSelectedFolder)
            ?? throw new DirectoryNotFoundException("找不到有效的国服游戏文件夹（需包含 AzurPromilia_Data、.res 与 resources.assets）。");

        string tcDataDir = resolved.DataDir;
        Report(3, "正在读取国服资源清单…", $"已定位国服资料目录：{tcDataDir}");

        // 1. Parse manifests dynamically
        string rawBaseMfPath = YooManifest.FindLatestUpdateManifestPath(tcDataDir, "raw_base_package")
            ?? throw new FileNotFoundException("找不到国服 raw_base_package 清单档。");
        string rawStreamMfPath = YooManifest.FindLatestUpdateManifestPath(tcDataDir, "raw_streaming_package")
            ?? throw new FileNotFoundException("找不到国服 raw_streaming_package 清单档。");
        string defaultMfPath = YooManifest.FindLatestUpdateManifestPath(tcDataDir, "default_package")
            ?? throw new FileNotFoundException("找不到国服 default_package 清单档。");
        string staticMfPath = YooManifest.FindBuiltinManifestPath(tcDataDir, "static_package")
            ?? throw new FileNotFoundException("找不到国服 static_package 内置清单档。");

        var rawBaseMf = YooManifest.ParseFile(rawBaseMfPath);
        var rawStreamMf = YooManifest.ParseFile(rawStreamMfPath);
        var staticMf = YooManifest.ParseFile(staticMfPath);

        string resVersion = rawBaseMf.Version;
        string builtinVersion = staticMf.Version;
        Report(8, $"已检测国服版本 {resVersion}，正在解码字符串池…",
            $"国服资源版本：{resVersion}（内置版本：{builtinVersion}）");
        ct.ThrowIfCancellationRequested();

        // 2. Locate vstring.bytes (asset with pathKey == 1 in raw_base_package)
        var vstringAsset = rawBaseMf.Assets.FirstOrDefault(a => a.PathKey == 1)
            ?? throw new InvalidDataException("raw_base_package 清单中找不到 vstring.bytes 资产项目。");
        var vstringBundle = rawBaseMf.Bundles[vstringAsset.BundleIndex];
        var vstringPack = rawBaseMf.Packs[vstringBundle.PackId];
        string vstringPath = YooManifest.ResolvePackFilePath(tcDataDir, "raw_base_package", vstringPack.Name)
            ?? throw new FileNotFoundException($"找不到国服字符串池封包：{vstringPack.Name}");

        byte[] tcPoolPlain = MmapCodec.DecodeFile(vstringPath);
        var tcPool = new VStringPool(tcPoolPlain);
        string? checkPath = tcPool.GetString(1);
        if (checkPath == null || !checkPath.EndsWith("vstring.bytes", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"国服字符串池验证失败（key=1 为 {checkPath}）。");

        Report(18, "正在解码国服语言文字表…",
            $"已载入国服字符串池（{vstringPack.Name}，共 {tcPool.Count:N0} 笔字符串）。");
        ct.ThrowIfCancellationRequested();

        // 3. Locate table_data.bytes in raw_streaming_package
        var tableInfo = rawStreamMf.FindAssetByPath(tcPool, "Assets/ResourcesAssets/Config/NewTableMMap/table_data.bytes")
            ?? throw new InvalidDataException("raw_streaming_package 清单中找不到 table_data.bytes。");
        string tablePath = YooManifest.ResolvePackFilePath(tcDataDir, "raw_streaming_package", tableInfo.Pack.Name)
            ?? throw new FileNotFoundException($"找不到国服语言表封包：{tableInfo.Pack.Name}");

        byte[] tcTablePlain = MmapCodec.DecodeFile(tablePath);
        var tcTableIdx = LanguageTableCodec.ReadIndex(tcTablePlain);
        if (!tcTableIdx.LangTables.TryGetValue("chs", out var chsTables))
            throw new InvalidDataException("国服语言表中找不到简体中文（chs）语系区段。");

        Report(28, "正在整理简体中文语言表与官方哈希…",
            $"已解析国服语言表（{tableInfo.Pack.Name}，共 {chsTables.Count} 张 chs 资料表）。");
        ct.ThrowIfCancellationRequested();

        var keyToHash = tcPool.BuildKeyToHashMap();
        var extracted = new ExtractedTableData();
        var dedupMap = new Dictionary<(ulong Hash, string Text), int>();
        int totalRows = 0;

        foreach (var (tName, physOff) in chsTables)
        {
            var rows = LanguageTableCodec.ReadRows(tcTablePlain, physOff);
            var outRows = new List<(long, int)>(rows.Count);
            foreach (var r in rows)
            {
                string? text = tcPool.GetString((int)r.VStringKey);
                if (text == null)
                {
                    outRows.Add((r.Id, -1));
                    continue;
                }
                if (!keyToHash.TryGetValue((int)r.VStringKey, out ulong hash))
                    throw new InvalidDataException($"字符串键 {r.VStringKey} 缺少对应哈希值。");

                var token = (hash, text);
                if (!dedupMap.TryGetValue(token, out int strIdx))
                {
                    strIdx = extracted.Strings.Count;
                    extracted.Strings.Add(token);
                    dedupMap[token] = strIdx;
                }
                outRows.Add((r.Id, strIdx));
            }
            extracted.Tables[tName] = outRows;
            totalRows += outRows.Count;
        }

        Report(45, "正在提取内置启动文案（builtInLangString）…",
            $"已完成简体文字去重整理：共 {totalRows:N0} 笔资料列、{extracted.Strings.Count:N0} 笔唯一字符串。");
        ct.ThrowIfCancellationRequested();

        // 4. Extract builtInLangString from TC resources.assets
        string tcResAssetsPath = Path.Combine(tcDataDir, "resources.assets");
        var tcResDoc = SerializedFileDoc.Parse(File.ReadAllBytes(tcResAssetsPath));
        var builtInObj = tcResDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "builtInLangString")
            ?? throw new InvalidDataException("国服 resources.assets 中找不到 builtInLangString。");
        string builtInCsv = SerializedFileDoc.ReadTextAssetScript(builtInObj.Data);

        // 5. Extract updatableBuiltInLangString from TC static_package
        Report(54, "正在提取静态套件文案（updatableBuiltInLangString）…");
        var staticPack = staticMf.Packs.OrderByDescending(p => p.Size).First();
        string staticPackPath = YooManifest.ResolvePackFilePath(tcDataDir, "static_package", staticPack.Name, preferUpdate: false)
            ?? throw new FileNotFoundException($"找不到国服 static_package 封包：{staticPack.Name}");
        var staticBundle = UnityBundleCodec.Unpack(File.ReadAllBytes(staticPackPath));
        var staticCabDoc = SerializedFileDoc.Parse(staticBundle.Nodes[0].Data);
        var updatableObj = staticCabDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "updatableBuiltInLangString");
        string updatableCsv = updatableObj != null
            ? SerializedFileDoc.ReadTextAssetScript(updatableObj.Data)
            : builtInCsv;

        Report(64, "正在解析国服 default_package 清单以定位字体与静态界面文字…");
        ct.ThrowIfCancellationRequested();

        // 6. Locate TC StaticText + Fonts (a00, b00, c00) from default_package
        const string PathStaticText = "Assets/ResourcesLang/chs/UI/StaticText/ast_staticTextKeyConfig.asset";
        const string PathFontA00 = "Assets/ResourcesLang/chs/UI/Font/a00.otf";
        const string PathFontB00 = "Assets/ResourcesLang/chs/UI/Font/b00.otf";
        const string PathFontC00Ttf = "Assets/ResourcesLang/chs/UI/Font/c00.ttf";
        const string PathFontC00Otf = "Assets/ResourcesLang/chs/UI/Font/c00.otf";

        var defaultMf = YooManifest.ParseFile(defaultMfPath);
        var found = defaultMf.FindAssetsByPaths(tcPool, new[]
        {
            PathStaticText, PathFontA00, PathFontB00, PathFontC00Ttf, PathFontC00Otf
        });

        byte[] ReadBundleSegment(YooBundleEntry bundle, YooPackEntry pack)
        {
            string packPath = YooManifest.ResolvePackFilePath(tcDataDir, "default_package", pack.Name)
                ?? throw new FileNotFoundException($"找不到国服封包：{pack.Name}");
            using var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Position = bundle.Offset;
            byte[] seg = new byte[bundle.Size];
            fs.ReadExactly(seg);
            return seg;
        }

        // StaticText
        if (!found.TryGetValue(PathStaticText, out var stEntry))
            throw new InvalidDataException("国服清单中找不到 ast_staticTextKeyConfig.asset。");
        var stBundle = UnityBundleCodec.Unpack(ReadBundleSegment(stEntry.Bundle, stEntry.Pack));
        var stDoc = SerializedFileDoc.Parse(stBundle.Nodes[0].Data);
        var stObj = stDoc.Objects.First(o => o.ClassId == 114);
        var staticTextPairs = SerializedFileDoc.ReadStaticTextPairs(stObj.Data);

        Report(74, "正在提取国服简体字体（a00 / b00 / c00）…",
            $"已提取静态界面文字：{staticTextPairs.Count:N0} 笔。");
        ct.ThrowIfCancellationRequested();

        // Fonts
        byte[] ExtractCnFont(string pathKey, string label)
        {
            if (!found.TryGetValue(pathKey, out var entry))
                throw new InvalidDataException($"国服清单中找不到字体：{pathKey}");
            var b = UnityBundleCodec.Unpack(ReadBundleSegment(entry.Bundle, entry.Pack));
            var d = SerializedFileDoc.Parse(b.Nodes[0].Data);
            var fObj = d.Objects.First(o => o.ClassId == 128);
            byte[] fontBytes = SerializedFileDoc.ExtractFontData(fObj.Data);
            Report(80, $"已提取简体字体 {label}…", $"已提取国服字体 {label}（{fontBytes.Length / 1024.0 / 1024.0:F2} MB）。");
            return fontBytes;
        }

        byte[] fontA00 = ExtractCnFont(PathFontA00, "a00");
        byte[] fontB00 = ExtractCnFont(PathFontB00, "b00");
        string c00Key = found.ContainsKey(PathFontC00Ttf) ? PathFontC00Ttf : PathFontC00Otf;
        byte[] fontC00 = ExtractCnFont(c00Key, "c00");

        ct.ThrowIfCancellationRequested();
        Report(88, "正在压缩并写入本机语言包…");

        // 7. Write into staging directory then swap atomically
        string stagingDir = _packDir + ".staging-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(stagingDir);
        string fontsStageDir = Path.Combine(stagingDir, "fonts");
        Directory.CreateDirectory(fontsStageDir);

        try
        {
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string tablesOut = Path.Combine(stagingDir, TablesFileName);
            PortableTablePackIO.WriteCompressed(tablesOut, extracted);
            hashes[TablesFileName] = GamePathHelper.ComputeFileSha256(tablesOut);

            string stOut = Path.Combine(stagingDir, StaticTextFileName);
            File.WriteAllText(stOut, JsonSerializer.Serialize(staticTextPairs, JsonOpts), new UTF8Encoding(false));
            hashes[StaticTextFileName] = GamePathHelper.ComputeFileSha256(stOut);

            string builtInOut = Path.Combine(stagingDir, BuiltInCsvFileName);
            File.WriteAllText(builtInOut, builtInCsv, new UTF8Encoding(false));
            hashes[BuiltInCsvFileName] = GamePathHelper.ComputeFileSha256(builtInOut);

            string updatableOut = Path.Combine(stagingDir, UpdatableBuiltInCsvFileName);
            File.WriteAllText(updatableOut, updatableCsv, new UTF8Encoding(false));
            hashes[UpdatableBuiltInCsvFileName] = GamePathHelper.ComputeFileSha256(updatableOut);

            void SaveFont(string relName, byte[] bytes)
            {
                string p = Path.Combine(stagingDir, relName.Replace('/', Path.DirectorySeparatorChar));
                File.WriteAllBytes(p, bytes);
                hashes[relName] = GamePathHelper.ComputeBytesSha256(bytes);
            }
            SaveFont("fonts/a00.otf", fontA00);
            SaveFont("fonts/b00.otf", fontB00);
            SaveFont("fonts/c00.ttf", fontC00);

            var meta = new LanguagePackMetadata
            {
                FormatVersion = 1,
                SourceRegion = "CN",
                ResourceVersion = resVersion,
                BuiltinVersion = builtinVersion,
                ExtractedAt = DateTimeOffset.Now,
                LanguageTableCount = extracted.Tables.Count,
                TotalRowCount = totalRows,
                UniqueStringCount = extracted.Strings.Count,
                StaticTextCount = staticTextPairs.Count,
                HasBuiltInLangCsv = true,
                HasUpdatableBuiltInLangCsv = true,
                HasFonts = true,
                FileSha256 = hashes
            };

            string metaOut = Path.Combine(stagingDir, MetaFileName);
            File.WriteAllText(metaOut, JsonSerializer.Serialize(meta, JsonOpts), new UTF8Encoding(false));

            // Atomic swap into _packDir
            string oldDir = _packDir + ".old-" + Guid.NewGuid().ToString("N")[..8];
            if (Directory.Exists(_packDir))
                Directory.Move(_packDir, oldDir);

            try
            {
                Directory.Move(stagingDir, _packDir);
            }
            catch
            {
                if (Directory.Exists(oldDir) && !Directory.Exists(_packDir))
                    Directory.Move(oldDir, _packDir);
                throw;
            }

            if (Directory.Exists(oldDir))
            {
                try { Directory.Delete(oldDir, recursive: true); } catch { }
            }

            Report(100, "国服语言包提取完成！",
                $"语言包已储存至：{_packDir}（版本 {resVersion}，共 {totalRows:N0} 笔文本与 3 套简体字体）。");
            return meta;
        }
        catch
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
            }
            throw;
        }
    }
}
