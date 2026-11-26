using System.IO;
using System.Text;
using System.Text.Json;
using AzurPromiliaJP2TC.Core;

namespace AzurPromiliaJP2TC.Services;

/// <summary>
/// 功能 ①：從港台服遊戲資料夾動態提取語言包（文字表、啟動內建文案、靜態文字與繁體字型），
/// 儲存於獨立工作資料夾的 LanguagePack 目錄中，供本機或打包分享後一鍵套用。
/// </summary>
public sealed class LanguagePackService
{
    public const string MetaFileName = "pack_meta.json";
    public const string TablesFileName = "cht_tables.bin.gz";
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
                errorReason = "語言包描述檔內容為空。";
                return null;
            }
            if (!File.Exists(Path.Combine(_packDir, TablesFileName)))
            {
                errorReason = "語言包缺少核心文字資料檔（cht_tables.bin.gz）。";
                return null;
            }
            return meta;
        }
        catch (Exception ex)
        {
            errorReason = $"讀取本機語言包失敗：{ex.Message}";
            return null;
        }
    }

    public void VerifyLocalPackFiles(LanguagePackMetadata meta)
    {
        foreach (var (rel, expectedSha) in meta.FileSha256)
        {
            string full = GamePathHelper.GetSafeChildPath(_packDir, rel);
            if (!File.Exists(full))
                throw new FileNotFoundException($"本機語言包檔案遺失：{rel}");
            string actual = GamePathHelper.ComputeFileSha256(full);
            if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"本機語言包檔案校驗失敗（可能已損毀）：{rel}");
        }
    }

    public async Task<LanguagePackMetadata> ExtractFromTcAsync(
        string tcSelectedFolder,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => ExtractFromTcCore(tcSelectedFolder, progress, ct), ct);
    }

    private LanguagePackMetadata ExtractFromTcCore(
        string tcSelectedFolder,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        void Report(double pct, string stage, string? log = null) =>
            progress?.Report(new OperationProgress(pct, stage, log));

        var resolved = GamePathHelper.ResolveTcDataDir(tcSelectedFolder)
            ?? throw new DirectoryNotFoundException("找不到有效的港台服遊戲資料夾（需包含 AzurPromilia_Data、.res 與 resources.assets）。");

        string tcDataDir = resolved.DataDir;
        Report(3, "正在讀取港台服資源清單…", $"已定位港台服資料目錄：{tcDataDir}");

        // 1. Parse manifests dynamically
        string rawBaseMfPath = YooManifest.FindLatestUpdateManifestPath(tcDataDir, "raw_base_package")
            ?? throw new FileNotFoundException("找不到港台服 raw_base_package 清單檔。");
        string rawStreamMfPath = YooManifest.FindLatestUpdateManifestPath(tcDataDir, "raw_streaming_package")
            ?? throw new FileNotFoundException("找不到港台服 raw_streaming_package 清單檔。");
        string defaultMfPath = YooManifest.FindLatestUpdateManifestPath(tcDataDir, "default_package")
            ?? throw new FileNotFoundException("找不到港台服 default_package 清單檔。");
        string staticMfPath = YooManifest.FindBuiltinManifestPath(tcDataDir, "static_package")
            ?? throw new FileNotFoundException("找不到港台服 static_package 內建清單檔。");

        var rawBaseMf = YooManifest.ParseFile(rawBaseMfPath);
        var rawStreamMf = YooManifest.ParseFile(rawStreamMfPath);
        var staticMf = YooManifest.ParseFile(staticMfPath);

        string resVersion = rawBaseMf.Version;
        string builtinVersion = staticMf.Version;
        Report(8, $"已偵測港台服版本 {resVersion}，正在解碼字串池…",
            $"港台服資源版本：{resVersion}（內建版本：{builtinVersion}）");
        ct.ThrowIfCancellationRequested();

        // 2. Locate vstring.bytes (asset with pathKey == 1 in raw_base_package)
        var vstringAsset = rawBaseMf.Assets.FirstOrDefault(a => a.PathKey == 1)
            ?? throw new InvalidDataException("raw_base_package 清單中找不到 vstring.bytes 資產項目。");
        var vstringBundle = rawBaseMf.Bundles[vstringAsset.BundleIndex];
        var vstringPack = rawBaseMf.Packs[vstringBundle.PackId];
        string vstringPath = YooManifest.ResolvePackFilePath(tcDataDir, "raw_base_package", vstringPack.Name)
            ?? throw new FileNotFoundException($"找不到港台服字串池封包：{vstringPack.Name}");

        byte[] tcPoolPlain = MmapCodec.DecodeFile(vstringPath);
        var tcPool = new VStringPool(tcPoolPlain);
        string? checkPath = tcPool.GetString(1);
        if (checkPath == null || !checkPath.EndsWith("vstring.bytes", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"港台服字串池驗證失敗（key=1 為 {checkPath}）。");

        Report(18, "正在解碼港台服語言文字表…",
            $"已載入港台服字串池（{vstringPack.Name}，共 {tcPool.Count:N0} 筆字串）。");
        ct.ThrowIfCancellationRequested();

        // 3. Locate table_data.bytes in raw_streaming_package
        var tableInfo = rawStreamMf.FindAssetByPath(tcPool, "Assets/ResourcesAssets/Config/NewTableMMap/table_data.bytes")
            ?? throw new InvalidDataException("raw_streaming_package 清單中找不到 table_data.bytes。");
        string tablePath = YooManifest.ResolvePackFilePath(tcDataDir, "raw_streaming_package", tableInfo.Pack.Name)
            ?? throw new FileNotFoundException($"找不到港台服語言表封包：{tableInfo.Pack.Name}");

        byte[] tcTablePlain = MmapCodec.DecodeFile(tablePath);
        var tcTableIdx = LanguageTableCodec.ReadIndex(tcTablePlain);
        if (!tcTableIdx.LangTables.TryGetValue("cht", out var chtTables))
            throw new InvalidDataException("港台服語言表中找不到繁體中文（cht）語系區段。");

        Report(28, "正在整理繁體中文語言表與官方雜湊…",
            $"已解析港台服語言表（{tableInfo.Pack.Name}，共 {chtTables.Count} 張 cht 資料表）。");
        ct.ThrowIfCancellationRequested();

        var keyToHash = tcPool.BuildKeyToHashMap();
        var extracted = new ExtractedTableData();
        var dedupMap = new Dictionary<(ulong Hash, string Text), int>();
        int totalRows = 0;

        foreach (var (tName, physOff) in chtTables)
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
                    throw new InvalidDataException($"字串鍵 {r.VStringKey} 缺少對應雜湊值。");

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

        Report(45, "正在提取內建啟動文案（builtInLangString）…",
            $"已完成繁體文字去重整理：共 {totalRows:N0} 筆資料列、{extracted.Strings.Count:N0} 筆唯一字串。");
        ct.ThrowIfCancellationRequested();

        // 4. Extract builtInLangString from TC resources.assets
        string tcResAssetsPath = Path.Combine(tcDataDir, "resources.assets");
        var tcResDoc = SerializedFileDoc.Parse(File.ReadAllBytes(tcResAssetsPath));
        var builtInObj = tcResDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "builtInLangString")
            ?? throw new InvalidDataException("港台服 resources.assets 中找不到 builtInLangString。");
        string builtInCsv = SerializedFileDoc.ReadTextAssetScript(builtInObj.Data);

        // 5. Extract updatableBuiltInLangString from TC static_package
        Report(54, "正在提取靜態套件文案（updatableBuiltInLangString）…");
        var staticPack = staticMf.Packs.OrderByDescending(p => p.Size).First();
        string staticPackPath = YooManifest.ResolvePackFilePath(tcDataDir, "static_package", staticPack.Name, preferUpdate: false)
            ?? throw new FileNotFoundException($"找不到港台服 static_package 封包：{staticPack.Name}");
        var staticBundle = UnityBundleCodec.Unpack(File.ReadAllBytes(staticPackPath));
        var staticCabDoc = SerializedFileDoc.Parse(staticBundle.Nodes[0].Data);
        var updatableObj = staticCabDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "updatableBuiltInLangString");
        string updatableCsv = updatableObj != null
            ? SerializedFileDoc.ReadTextAssetScript(updatableObj.Data)
            : builtInCsv;

        Report(64, "正在解析港台服 default_package 清單以定位字型與靜態介面文字…");
        ct.ThrowIfCancellationRequested();

        // 6. Locate TC StaticText + Fonts (a00, b00, c00) from default_package
        const string PathStaticText = "Assets/ResourcesLang/cht/UI/StaticText/ast_staticTextKeyConfig.asset";
        const string PathFontA00 = "Assets/ResourcesLang/cht/UI/Font/a00.otf";
        const string PathFontB00 = "Assets/ResourcesLang/cht/UI/Font/b00.otf";
        const string PathFontC00Ttf = "Assets/ResourcesLang/cht/UI/Font/c00.ttf";
        const string PathFontC00Otf = "Assets/ResourcesLang/cht/UI/Font/c00.otf";

        var defaultMf = YooManifest.ParseFile(defaultMfPath);
        var found = defaultMf.FindAssetsByPaths(tcPool, new[]
        {
            PathStaticText, PathFontA00, PathFontB00, PathFontC00Ttf, PathFontC00Otf
        });

        byte[] ReadBundleSegment(YooBundleEntry bundle, YooPackEntry pack)
        {
            string packPath = YooManifest.ResolvePackFilePath(tcDataDir, "default_package", pack.Name)
                ?? throw new FileNotFoundException($"找不到港台服封包：{pack.Name}");
            using var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Position = bundle.Offset;
            byte[] seg = new byte[bundle.Size];
            fs.ReadExactly(seg);
            return seg;
        }

        // StaticText
        if (!found.TryGetValue(PathStaticText, out var stEntry))
            throw new InvalidDataException("港台服清單中找不到 ast_staticTextKeyConfig.asset。");
        var stBundle = UnityBundleCodec.Unpack(ReadBundleSegment(stEntry.Bundle, stEntry.Pack));
        var stDoc = SerializedFileDoc.Parse(stBundle.Nodes[0].Data);
        var stObj = stDoc.Objects.First(o => o.ClassId == 114);
        var staticTextPairs = SerializedFileDoc.ReadStaticTextPairs(stObj.Data);

        Report(74, "正在提取港台服繁體字型（a00 / b00 / c00）…",
            $"已提取靜態介面文字：{staticTextPairs.Count:N0} 筆。");
        ct.ThrowIfCancellationRequested();

        // Fonts
        byte[] ExtractTcFont(string pathKey, string label)
        {
            if (!found.TryGetValue(pathKey, out var entry))
                throw new InvalidDataException($"港台服清單中找不到字型：{pathKey}");
            var b = UnityBundleCodec.Unpack(ReadBundleSegment(entry.Bundle, entry.Pack));
            var d = SerializedFileDoc.Parse(b.Nodes[0].Data);
            var fObj = d.Objects.First(o => o.ClassId == 128);
            byte[] fontBytes = SerializedFileDoc.ExtractFontData(fObj.Data);
            Report(80, $"已提取繁體字型 {label}…", $"已提取港台服字型 {label}（{fontBytes.Length / 1024.0 / 1024.0:F2} MB）。");
            return fontBytes;
        }

        byte[] fontA00 = ExtractTcFont(PathFontA00, "a00");
        byte[] fontB00 = ExtractTcFont(PathFontB00, "b00");
        string c00Key = found.ContainsKey(PathFontC00Ttf) ? PathFontC00Ttf : PathFontC00Otf;
        byte[] fontC00 = ExtractTcFont(c00Key, "c00");

        ct.ThrowIfCancellationRequested();
        Report(88, "正在壓縮並寫入本機語言包…");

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
                SourceRegion = "TC",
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

            Report(100, "港台服語言包提取完成！",
                $"語言包已儲存至：{_packDir}（版本 {resVersion}，共 {totalRows:N0} 筆文本與 3 套繁體字型）。");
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
