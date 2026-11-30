using System.IO;
using System.Text;
using System.Text.Json;
using AzurPromiliaJP2TC.Core;

namespace AzurPromiliaJP2TC.Services;

/// <summary>
/// 功能 ②：在具備本機語言包的前提下，對日服遊戲資料夾進行備份、等長原 CRC32 繁體中文化、還原與完整性檢查。
/// </summary>
public sealed class JpPatchService
{
    public const string BackupManifestFileName = "backup_manifest.json";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly LanguagePackService _packService;
    private readonly string _backupDir;
    private readonly string _workDir;

    public JpPatchService(LanguagePackService packService, string? backupDir = null, string? workDir = null)
    {
        _packService = packService;
        _workDir = workDir ?? GamePathHelper.WorkDir;
        _backupDir = backupDir ?? GamePathHelper.BackupDir;
    }

    public string BackupDirectory => _backupDir;

    public BackupManifest? TryLoadBackupManifest()
    {
        string path = Path.Combine(_backupDir, BackupManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(path, Encoding.UTF8));
        }
        catch
        {
            return null;
        }
    }

    public JpInstallInspection InspectJpInstallation(string? jpSelectedFolder)
    {
        if (string.IsNullOrWhiteSpace(jpSelectedFolder))
        {
            return new JpInstallInspection
            {
                State = JpPatchState.NotSelected,
                Summary = "尚未選擇日服遊戲資料夾"
            };
        }

        var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder);
        if (resolved == null)
        {
            return new JpInstallInspection
            {
                State = JpPatchState.InvalidFolder,
                Summary = "所選路徑不是有效的日服遊戲資料夾（找不到 AzurPromiliaJP_Data 或必要資源）"
            };
        }

        var (rootDir, dataDir) = resolved.Value;
        var (resVer, builtinVer) = GamePathHelper.DetectGameVersions(dataDir);
        var backup = TryLoadBackupManifest();
        var localPack = _packService.TryLoadMetadata(out _);

        if (backup == null || backup.Files.Count == 0)
        {
            return new JpInstallInspection
            {
                State = JpPatchState.Original,
                JpRootDir = rootDir,
                JpDataDir = dataDir,
                ResourceVersion = resVer,
                BuiltinVersion = builtinVer,
                HasBackup = false,
                Summary = $"日文原版（資源版本 {resVer}，內建 {builtinVer}）｜尚無備份紀錄"
            };
        }

        int matchPatched = 0, matchOriginal = 0, unknown = 0;
        foreach (var rec in backup.Files)
        {
            string livePath = GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath);
            if (!File.Exists(livePath)) { unknown++; continue; }
            string sha = GamePathHelper.ComputeFileSha256(livePath);
            if (!string.IsNullOrEmpty(rec.PatchedSha256) && sha.Equals(rec.PatchedSha256, StringComparison.OrdinalIgnoreCase))
                matchPatched++;
            else if (sha.Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                matchOriginal++;
            else
                unknown++;
        }

        JpPatchState state;
        string summary;
        if (matchPatched == backup.Files.Count)
        {
            bool diffPack = localPack != null && !string.Equals(localPack.ResourceVersion, backup.AppliedPackVersion, StringComparison.OrdinalIgnoreCase);
            state = diffPack ? JpPatchState.PatchedDifferentPack : JpPatchState.Patched;
            summary = diffPack
                ? $"已套用繁體中文補丁（使用語言包版本 {backup.AppliedPackVersion}，本機已有新版 {localPack!.ResourceVersion}）"
                : $"已套用繁體中文補丁（語言包版本 {backup.AppliedPackVersion}，共保護 {backup.Files.Count} 個原版備份檔）";
        }
        else if (matchOriginal == backup.Files.Count)
        {
            state = JpPatchState.Original;
            summary = $"日文原版（資源版本 {resVer}）｜工作資料夾留有先前的原版備份";
        }
        else if (!string.Equals(resVer, backup.JpResourceVersion, StringComparison.OrdinalIgnoreCase))
        {
            state = JpPatchState.GameUpdatedSinceBackup;
            summary = $"日服遊戲似乎已更新（目前版本 {resVer}，備份版本 {backup.JpResourceVersion}），請確認後再套用補丁";
        }
        else
        {
            state = JpPatchState.IncompleteOrMixed;
            summary = $"檔案狀態混合（已套用 {matchPatched} / 原版 {matchOriginal} / 其他 {unknown}），建議先執行還原";
        }

        return new JpInstallInspection
        {
            State = state,
            JpRootDir = rootDir,
            JpDataDir = dataDir,
            ResourceVersion = resVer,
            BuiltinVersion = builtinVer,
            HasBackup = true,
            BackupJpVersion = backup.JpResourceVersion,
            AppliedPackVersion = backup.AppliedPackVersion,
            BackupTime = backup.CreatedAt,
            Summary = summary
        };
    }

    public async Task ApplyPatchAsync(
        string jpSelectedFolder,
        bool checkRunningProcess = true,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        await Task.Run(() => ApplyPatchCore(jpSelectedFolder, checkRunningProcess, progress, ct), ct);
    }

    private void ApplyPatchCore(
        string jpSelectedFolder,
        bool checkRunningProcess,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        void Report(double pct, string stage, string? log = null) =>
            progress?.Report(new OperationProgress(pct, stage, log));

        if (checkRunningProcess)
            GamePathHelper.AssertJpGameNotRunning();

        // 1. Validate local language pack
        var packMeta = _packService.TryLoadMetadata(out string? packErr)
            ?? throw new InvalidOperationException(packErr ?? "本機尚未提取或放置港台服語言包，請先提取語言包後再進行繁中化。");

        Report(3, "正在校驗本機語言包完整性…", $"本機語言包版本：{packMeta.ResourceVersion}");
        _packService.VerifyLocalPackFiles(packMeta);

        // 2. Resolve JP game directory
        var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder)
            ?? throw new DirectoryNotFoundException("找不到有效的日服遊戲資料夾（需包含 AzurPromiliaJP_Data）。");
        string jpDataDir = resolved.DataDir;
        var (jpResVer, jpBuiltinVer) = GamePathHelper.DetectGameVersions(jpDataDir);

        // 3. Handle existing backup state safely
        var existingBackup = TryLoadBackupManifest();
        if (existingBackup != null && existingBackup.Files.Count > 0)
        {
            bool sameVersion = string.Equals(existingBackup.JpResourceVersion, jpResVer, StringComparison.OrdinalIgnoreCase);
            bool allPatched = existingBackup.Files.All(f =>
            {
                string lp = GamePathHelper.GetSafeChildPath(jpDataDir, f.RelativePath);
                return File.Exists(lp) &&
                       !string.IsNullOrEmpty(f.PatchedSha256) &&
                       GamePathHelper.ComputeFileSha256(lp).Equals(f.PatchedSha256, StringComparison.OrdinalIgnoreCase);
            });

            if (sameVersion && allPatched)
            {
                Report(6, "偵測到先前已套用補丁，正在先從備份還原原版基準…",
                    $"先還原日服原版檔案（備份版本 {existingBackup.JpResourceVersion}）再以新版語言包（{packMeta.ResourceVersion}）重新套用。");
                RestoreCore(jpSelectedFolder, checkRunningProcess: false, progress: null, ct: ct);
            }
            else if (!sameVersion)
            {
                // Game updated to a new version: first restore any untouched files that STILL hold our patched bytes
                // back to their true original backup before replacing the backup folder, so original backups are never lost.
                string oldBackupFilesRoot = Path.Combine(_backupDir, "files");
                int restoredUntouched = 0;
                foreach (var rec in existingBackup.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    string lp = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
                    string bakPath = GamePathHelper.GetSafeChildPath(oldBackupFilesRoot, rec.RelativePath);
                    if (!File.Exists(lp) || !File.Exists(bakPath) || string.IsNullOrEmpty(rec.PatchedSha256))
                        continue;
                    if (GamePathHelper.ComputeFileSha256(lp).Equals(rec.PatchedSha256, StringComparison.OrdinalIgnoreCase) &&
                        GamePathHelper.ComputeFileSha256(bakPath).Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        AtomicReplaceFile(bakPath, lp, rec.OriginalSha256);
                        restoredUntouched++;
                    }
                }
                Report(6, "偵測到日服已更新版本，準備建立新版本的原版備份…",
                    restoredUntouched > 0
                        ? $"日服版本已由 {existingBackup.JpResourceVersion} 更新至 {jpResVer}，已先將 {restoredUntouched} 個未更動檔案從舊備份還原為真正原版，接著重新備份目前原版檔案。"
                        : $"日服版本已由 {existingBackup.JpResourceVersion} 更新至 {jpResVer}，將清除舊版備份並重新備份目前原版檔案。");
                SafeDeleteDirectory(_backupDir);
            }
            else
            {
                // Same version, check if currently original; if mixed, refuse unless restored
                bool allOriginal = existingBackup.Files.All(f =>
                {
                    string lp = GamePathHelper.GetSafeChildPath(jpDataDir, f.RelativePath);
                    return File.Exists(lp) &&
                           GamePathHelper.ComputeFileSha256(lp).Equals(f.OriginalSha256, StringComparison.OrdinalIgnoreCase);
                });
                if (!allOriginal)
                    throw new InvalidOperationException("偵測到工作資料夾已有備份，且部分日服檔案狀態異常。請先點選「還原為日文原版」恢復乾淨原版後再重新套用。");
                SafeDeleteDirectory(_backupDir);
            }
        }

        ct.ThrowIfCancellationRequested();
        Report(10, "正在解析日服 YooAsset 資源清單…", $"日服資料目錄：{jpDataDir}（資源版本：{jpResVer}，內建：{jpBuiltinVer}）");

        // 4. Parse JP manifests dynamically
        string rawBaseMfPath = YooManifest.FindLatestUpdateManifestPath(jpDataDir, "raw_base_package")
            ?? throw new FileNotFoundException("找不到日服 raw_base_package 清單檔。");
        string rawStreamMfPath = YooManifest.FindLatestUpdateManifestPath(jpDataDir, "raw_streaming_package")
            ?? throw new FileNotFoundException("找不到日服 raw_streaming_package 清單檔。");
        string defaultUpdateMfPath = YooManifest.FindLatestUpdateManifestPath(jpDataDir, "default_package")
            ?? throw new FileNotFoundException("找不到日服 default_package 更新清單檔。");
        string? defaultBuiltinMfPath = YooManifest.FindBuiltinManifestPath(jpDataDir, "default_package");
        string staticMfPath = YooManifest.FindBuiltinManifestPath(jpDataDir, "static_package")
            ?? throw new FileNotFoundException("找不到日服 static_package 內建清單檔。");

        var rawBaseMf = YooManifest.ParseFile(rawBaseMfPath);
        var rawStreamMf = YooManifest.ParseFile(rawStreamMfPath);
        var defaultUpdateMf = YooManifest.ParseFile(defaultUpdateMfPath);
        var defaultBuiltinMf = defaultBuiltinMfPath != null ? YooManifest.ParseFile(defaultBuiltinMfPath) : null;
        var staticMf = YooManifest.ParseFile(staticMfPath);

        // Locate JP vstring.bytes & table_data.bytes
        var jpVstringAsset = rawBaseMf.Assets.FirstOrDefault(a => a.PathKey == 1)
            ?? throw new InvalidDataException("日服 raw_base_package 清單中找不到 vstring.bytes。");
        var jpVstringPack = rawBaseMf.Packs[rawBaseMf.Bundles[jpVstringAsset.BundleIndex].PackId];
        string jpVstringPath = YooManifest.ResolvePackFilePath(jpDataDir, "raw_base_package", jpVstringPack.Name)
            ?? throw new FileNotFoundException($"找不到日服字串池封包：{jpVstringPack.Name}");

        // Verify original vstring pack matches manifest before touching anything!
        var preErr = rawBaseMf.VerifyPackFile(jpVstringPath);
        if (preErr.Count > 0)
            throw new InvalidDataException("日服原版 vstring 封包校驗失敗：" + string.Join("; ", preErr));

        byte[] jpPoolOrigEnc = File.ReadAllBytes(jpVstringPath);
        byte[] jpPoolPlain = MmapCodec.Decode(jpPoolOrigEnc);
        var jpPool = new VStringPool(jpPoolPlain);

        var jpTableInfo = rawStreamMf.FindAssetByPath(jpPool, "Assets/ResourcesAssets/Config/NewTableMMap/table_data.bytes")
            ?? throw new InvalidDataException("日服 raw_streaming_package 清單中找不到 table_data.bytes。");
        string jpTablePath = YooManifest.ResolvePackFilePath(jpDataDir, "raw_streaming_package", jpTableInfo.Pack.Name)
            ?? throw new FileNotFoundException($"找不到日服語言表封包：{jpTableInfo.Pack.Name}");

        preErr = rawStreamMf.VerifyPackFile(jpTablePath);
        if (preErr.Count > 0)
            throw new InvalidDataException("日服原版語言表封包校驗失敗：" + string.Join("; ", preErr));

        // Locate JP default_package font/sdf/staticText assets dynamically!
        const string JpFontA00 = "Assets/ResourcesLang/jp/UI/Font/a00.otf";
        const string JpFontA00NoH = "Assets/ResourcesLang/jp/UI/Font/a00_jp_input_noheight.otf";
        const string JpFontB00 = "Assets/ResourcesLang/jp/UI/Font/b00.otf";
        const string JpFontB00NoH = "Assets/ResourcesLang/jp/UI/Font/b00_jp_input_noheight.otf";
        const string JpFontC00 = "Assets/ResourcesLang/jp/UI/Font/c00.otf";
        const string JpSdfA00 = "Assets/ResourcesLang/jp/UI/FontAsset/sdf_a00.asset";
        const string JpSdfB00 = "Assets/ResourcesLang/jp/UI/FontAsset/sdf_b00.asset";
        const string JpSdfC00 = "Assets/ResourcesLang/jp/UI/FontAsset/sdf_c00.asset";
        const string JpStaticText = "Assets/ResourcesLang/jp/UI/StaticText/ast_staticTextKeyConfig.asset";

        string[] targetDefaultPaths =
        {
            JpFontA00, JpFontA00NoH, JpFontB00, JpFontB00NoH, JpFontC00,
            JpSdfA00, JpSdfB00, JpSdfC00, JpStaticText
        };

        Report(18, "正在定位日服字型與介面文字封包…");
        var updateFound = defaultUpdateMf.FindAssetsByPaths(jpPool, targetDefaultPaths);
        var builtinFound = defaultBuiltinMf != null
            ? defaultBuiltinMf.FindAssetsByPaths(jpPool, targetDefaultPaths)
            : new Dictionary<string, (YooBundleEntry Bundle, YooPackEntry Pack)>(StringComparer.OrdinalIgnoreCase);

        // Group segment patch plans by physical relative path in jpDataDir
        var packPatchPlans = new Dictionary<string, List<(string AssetPath, YooBundleEntry Bundle, YooPackEntry Pack, YooManifest Manifest)>>(StringComparer.OrdinalIgnoreCase);

        void RegisterDefaultTarget(string assetPath, YooBundleEntry bundle, YooPackEntry pack, YooManifest manifest, bool preferUpdate)
        {
            string? full = YooManifest.ResolvePackFilePath(jpDataDir, "default_package", pack.Name, preferUpdate);
            if (full == null) return;
            string rel = Path.GetRelativePath(jpDataDir, full).Replace('\\', '/');
            if (!packPatchPlans.TryGetValue(rel, out var list))
            {
                list = new List<(string, YooBundleEntry, YooPackEntry, YooManifest)>();
                packPatchPlans[rel] = list;
            }
            if (!list.Any(x => x.Bundle.Offset == bundle.Offset && x.Bundle.Size == bundle.Size))
                list.Add((assetPath, bundle, pack, manifest));
        }

        foreach (var (ap, info) in updateFound)
            RegisterDefaultTarget(ap, info.Bundle, info.Pack, defaultUpdateMf, preferUpdate: true);
        if (defaultBuiltinMf != null)
        {
            foreach (var (ap, info) in builtinFound)
                RegisterDefaultTarget(ap, info.Bundle, info.Pack, defaultBuiltinMf, preferUpdate: false);
        }

        // Static package pack
        var jpStaticPack = staticMf.Packs.OrderByDescending(p => p.Size).First();
        string jpStaticPath = YooManifest.ResolvePackFilePath(jpDataDir, "static_package", jpStaticPack.Name, preferUpdate: false)
            ?? throw new FileNotFoundException($"找不到日服 static_package 封包：{jpStaticPack.Name}");

        // Collect all relative paths to be backed up & modified
        string relVstring = Path.GetRelativePath(jpDataDir, jpVstringPath).Replace('\\', '/');
        string relTable = Path.GetRelativePath(jpDataDir, jpTablePath).Replace('\\', '/');
        string relResAssets = "resources.assets";
        string relStatic = Path.GetRelativePath(jpDataDir, jpStaticPath).Replace('\\', '/');

        var allTargetRels = new List<string> { relVstring, relTable, relResAssets, relStatic };
        allTargetRels.AddRange(packPatchPlans.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        allTargetRels = allTargetRels.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Check disk space (backup + staging)
        long totalTargetBytes = allTargetRels.Sum(r => new FileInfo(GamePathHelper.GetSafeChildPath(jpDataDir, r)).Length);
        GamePathHelper.AssertFreeDiskSpace(_workDir, totalTargetBytes * 2);
        GamePathHelper.AssertFreeDiskSpace(jpDataDir, allTargetRels.Max(r => new FileInfo(GamePathHelper.GetSafeChildPath(jpDataDir, r)).Length));

        // 5. Step A: Backup all original JP files to <WorkDir>\Backup\ FIRST!
        Report(24, $"正在備份 {allTargetRels.Count} 個日服原版檔案至工作資料夾…",
            $"開始備份 {allTargetRels.Count} 個日服檔案（總計 {totalTargetBytes / 1024.0 / 1024.0:F1} MB）…");

        string backupFilesRoot = Path.Combine(_backupDir, "files");
        Directory.CreateDirectory(backupFilesRoot);
        var backupManifest = new BackupManifest
        {
            FormatVersion = 1,
            JpDataDir = jpDataDir,
            JpResourceVersion = jpResVer,
            JpBuiltinVersion = jpBuiltinVer,
            AppliedPackVersion = packMeta.ResourceVersion,
            CreatedAt = DateTimeOffset.Now,
            CommitCompleted = false
        };

        foreach (string rel in allTargetRels)
        {
            ct.ThrowIfCancellationRequested();
            string srcFull = GamePathHelper.GetSafeChildPath(jpDataDir, rel);
            string dstFull = GamePathHelper.GetSafeChildPath(backupFilesRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            File.Copy(srcFull, dstFull, overwrite: true);

            string srcSha = GamePathHelper.ComputeFileSha256(srcFull);
            string dstSha = GamePathHelper.ComputeFileSha256(dstFull);
            if (!srcSha.Equals(dstSha, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"備份檔案雜湊驗證失敗：{rel}");

            backupManifest.Files.Add(new BackupFileRecord
            {
                RelativePath = rel,
                OriginalSize = new FileInfo(srcFull).Length,
                OriginalSha256 = srcSha,
                OriginalCrc32 = rel.EndsWith(".r", StringComparison.OrdinalIgnoreCase) ? Crc32Util.ComputeFile(srcFull) : null
            });
        }
        SaveBackupManifest(backupManifest);
        Report(34, "原版備份完成，正在載入本機語言包…", $"已安全備份全部 {backupManifest.Files.Count} 個原版檔案至 {_backupDir}。");

        // 6. Step B: Build all patched files in staging directory
        string stageDir = Path.Combine(_workDir, ".patch-stage-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stageDir);

        try
        {
            // Load local TC language pack assets
            var tcTablesData = PortableTablePackIO.ReadCompressed(Path.Combine(_packService.PackDirectory, LanguagePackService.TablesFileName));
            var tcStaticPairs = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(Path.Combine(_packService.PackDirectory, LanguagePackService.StaticTextFileName), Encoding.UTF8))
                ?? new Dictionary<string, string>();
            string tcBuiltInCsv = File.ReadAllText(Path.Combine(_packService.PackDirectory, LanguagePackService.BuiltInCsvFileName), Encoding.UTF8);
            string tcUpdatableCsv = File.ReadAllText(Path.Combine(_packService.PackDirectory, LanguagePackService.UpdatableBuiltInCsvFileName), Encoding.UTF8);
            byte[] tcFontA00 = File.ReadAllBytes(Path.Combine(_packService.PackDirectory, "fonts", "a00.otf"));
            byte[] tcFontB00 = File.ReadAllBytes(Path.Combine(_packService.PackDirectory, "fonts", "b00.otf"));
            byte[] tcFontC00 = File.ReadAllBytes(Path.Combine(_packService.PackDirectory, "fonts", "c00.ttf"));

            var stagedOutputs = new Dictionary<string, (string StagePath, string Sha256)>(StringComparer.OrdinalIgnoreCase);

            void SaveStaged(string rel, byte[] bytes)
            {
                string sp = GamePathHelper.GetSafeChildPath(stageDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(sp)!);
                File.WriteAllBytes(sp, bytes);
                stagedOutputs[rel] = (sp, GamePathHelper.ComputeBytesSha256(bytes));
            }

            // (1) Patch VStringPool + Table Data
            Report(40, "正在比對並重建日服字串池（vstring.bytes）…");
            ct.ThrowIfCancellationRequested();

            byte[] jpTableOrigEnc = File.ReadAllBytes(jpTablePath);
            byte[] jpTablePlain = MmapCodec.Decode(jpTableOrigEnc);
            var jpTableIdx = LanguageTableCodec.ReadIndex(jpTablePlain);
            if (!jpTableIdx.LangTables.TryGetValue("jp", out var jpLangTables))
                throw new InvalidDataException("日服語言表中找不到 jp 語系區段。");

            var additions = new List<(string Text, ulong Hash)>();
            var addedLookup = new Dictionary<(ulong Hash, string Text), uint>();
            var tableReplacements = new Dictionary<string, Dictionary<long, uint>>(StringComparer.Ordinal);
            int totalMatched = 0;

            foreach (var (tName, physOff) in jpLangTables)
            {
                if (!tcTablesData.Tables.TryGetValue(tName, out var tcRowList)) continue;
                var tcRowMap = new Dictionary<long, int>(tcRowList.Count);
                foreach (var (rid, sidx) in tcRowList) tcRowMap[rid] = sidx;

                var jpRows = LanguageTableCodec.ReadRows(jpTablePlain, physOff);
                var replMap = new Dictionary<long, uint>(jpRows.Count);
                foreach (var jr in jpRows)
                {
                    if (!tcRowMap.TryGetValue(jr.Id, out int sidx)) continue;
                    totalMatched++;
                    if (sidx < 0)
                    {
                        replMap[jr.Id] = 0;
                        continue;
                    }
                    var (tcHash, tcText) = tcTablesData.Strings[sidx];
                    // Reuse existing JP string if exact match
                    int? existingKey = jpPool.Lookup(tcHash, tcText);
                    if (existingKey.HasValue)
                    {
                        replMap[jr.Id] = (uint)existingKey.Value;
                        continue;
                    }
                    var token = (tcHash, tcText);
                    if (!addedLookup.TryGetValue(token, out uint newKey))
                    {
                        newKey = (uint)(jpPool.Count + additions.Count);
                        additions.Add((tcText, tcHash));
                        addedLookup[token] = newKey;
                    }
                    replMap[jr.Id] = newKey;
                }
                tableReplacements[tName] = replMap;
            }

            var poolResult = VStringPoolRebuilder.RebuildFixedSize(jpPoolOrigEnc, jpPool, additions);
            SaveStaged(relVstring, poolResult.EncryptedBytes);
            var errs = rawBaseMf.VerifyPackFile(stagedOutputs[relVstring].StagePath);
            if (errs.Count > 0)
                throw new InvalidOperationException("重建後 vstring 封包校驗失敗：" + string.Join("; ", errs));

            Report(54, "正在補丁日服語言表（table_data.bytes）並進行 CRC32 配平…",
                $"字串池重建完成：保留原鍵 {poolResult.SourceKeyCount:N0}、新增繁體字串 {poolResult.AddedStringCount:N0}、質數桶 {poolResult.NewCapacity:N0}、CRC32={poolResult.OriginalCrc32:x8} 100% 符合！");
            ct.ThrowIfCancellationRequested();

            var tableResult = LanguageTableCodec.PatchTableWithCrc(jpTableOrigEnc, jpTablePlain, tableReplacements, "jp");
            SaveStaged(relTable, tableResult.EncryptedBytes);
            errs = rawStreamMf.VerifyPackFile(stagedOutputs[relTable].StagePath);
            if (errs.Count > 0)
                throw new InvalidOperationException("補丁後語言表封包校驗失敗：" + string.Join("; ", errs));

            Report(64, "正在補丁內建啟動文案（resources.assets）…",
                $"語言表補丁完成：比對命中 {totalMatched:N0} / {tableResult.TotalRows:N0} 筆、實質替換 {tableResult.ReplacedRows:N0} 筆、配平置換 {tableResult.EntryPairSwaps} 對、CRC32={tableResult.OriginalCrc32:x8} 100% 符合！");
            ct.ThrowIfCancellationRequested();

            // (2) Patch resources.assets (builtInLangString)
            string jpResAssetsPath = Path.Combine(jpDataDir, "resources.assets");
            byte[] jpResRaw = File.ReadAllBytes(jpResAssetsPath);
            var jpResDoc = SerializedFileDoc.Parse(jpResRaw);
            var jpBuiltIn = jpResDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "builtInLangString")
                ?? throw new InvalidDataException("日服 resources.assets 找不到 builtInLangString。");
            string jpBuiltInCsv = SerializedFileDoc.ReadTextAssetScript(jpBuiltIn.Data);
            var (patchedBuiltInCsv, biTotal, biReplaced) = SerializedFileDoc.PatchBuiltInLangCsv(jpBuiltInCsv, tcBuiltInCsv);
            jpBuiltIn.Data = SerializedFileDoc.BuildTextAsset(jpBuiltIn.Name, patchedBuiltInCsv);
            byte[] newResAssets = jpResDoc.Save(padToExactSize: jpResRaw.Length);
            SaveStaged(relResAssets, newResAssets);
            Report(70, "正在補丁靜態套件（static_package：字型與啟動文案）…",
                $"resources.assets 補丁完成：替換 {biReplaced} / {biTotal} 筆啟動文案，檔案維持原長 {newResAssets.Length:N0} bytes。");
            ct.ThrowIfCancellationRequested();

            // (3) Patch static_package (updatableBuiltInLangString + a00/b00/c00 fonts)
            byte[] jpStaticOrig = File.ReadAllBytes(jpStaticPath);
            var jpStaticBundle = UnityBundleCodec.Unpack(jpStaticOrig);
            var jpStaticDoc = SerializedFileDoc.Parse(jpStaticBundle.Nodes[0].Data);

            var jpUpdObj = jpStaticDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "updatableBuiltInLangString");
            if (jpUpdObj != null)
            {
                string origUpd = SerializedFileDoc.ReadTextAssetScript(jpUpdObj.Data);
                var (patchedUpd, _, _) = SerializedFileDoc.PatchBuiltInLangCsv(origUpd, tcUpdatableCsv);
                jpUpdObj.Data = SerializedFileDoc.BuildTextAsset(jpUpdObj.Name, patchedUpd);
            }
            foreach (var fObj in jpStaticDoc.Objects.Where(o => o.ClassId == 128))
            {
                if (fObj.Name == "a00") fObj.Data = SerializedFileDoc.ReplaceFontData(fObj.Data, tcFontA00);
                else if (fObj.Name == "b00") fObj.Data = SerializedFileDoc.ReplaceFontData(fObj.Data, tcFontB00);
                else if (fObj.Name == "c00") fObj.Data = SerializedFileDoc.ReplaceFontData(fObj.Data, tcFontC00);
            }

            jpStaticBundle.Nodes[0] = jpStaticBundle.Nodes[0] with { Data = jpStaticDoc.Save() };
            byte[] newStaticPack = UnityBundleCodec.RepackFixedSlot(jpStaticBundle, jpStaticOrig);
            SaveStaged(relStatic, newStaticPack);
            errs = staticMf.VerifyPackFile(stagedOutputs[relStatic].StagePath);
            if (errs.Count > 0)
                throw new InvalidOperationException("補丁後 static_package 校驗失敗：" + string.Join("; ", errs));
            Report(80, "正在補丁日服字型、SDF 與靜態文字封包…",
                $"static_package 重打包完成（{Path.GetFileName(jpStaticPath)}，原大小與 CRC32 100% 符合）。");
            ct.ThrowIfCancellationRequested();

            // (4) Patch default_package packs (Fonts, TMP SDFs, StaticText)
            int packIdx = 0;
            foreach (var (relPack, segTasks) in packPatchPlans.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                packIdx++;
                string origPackPath = GamePathHelper.GetSafeChildPath(jpDataDir, relPack);
                byte[] packBytes = File.ReadAllBytes(origPackPath);
                byte[] outPack = (byte[])packBytes.Clone();

                foreach (var (assetPath, bundleInfo, _, _) in segTasks)
                {
                    ReadOnlySpan<byte> origSeg = packBytes.AsSpan((int)bundleInfo.Offset, (int)bundleInfo.Size);
                    var uBundle = UnityBundleCodec.Unpack(origSeg);
                    var cabDoc = SerializedFileDoc.Parse(uBundle.Nodes[0].Data);

                    if (assetPath.Equals(JpFontA00, StringComparison.OrdinalIgnoreCase) ||
                        assetPath.Equals(JpFontA00NoH, StringComparison.OrdinalIgnoreCase))
                    {
                        var f = cabDoc.Objects.First(o => o.ClassId == 128);
                        f.Data = SerializedFileDoc.ReplaceFontData(f.Data, tcFontA00);
                    }
                    else if (assetPath.Equals(JpFontB00, StringComparison.OrdinalIgnoreCase) ||
                             assetPath.Equals(JpFontB00NoH, StringComparison.OrdinalIgnoreCase))
                    {
                        var f = cabDoc.Objects.First(o => o.ClassId == 128);
                        f.Data = SerializedFileDoc.ReplaceFontData(f.Data, tcFontB00);
                    }
                    else if (assetPath.Equals(JpFontC00, StringComparison.OrdinalIgnoreCase))
                    {
                        var f = cabDoc.Objects.First(o => o.ClassId == 128);
                        f.Data = SerializedFileDoc.ReplaceFontData(f.Data, tcFontC00);
                    }
                    else if (assetPath.Equals(JpSdfA00, StringComparison.OrdinalIgnoreCase) ||
                             assetPath.Equals(JpSdfB00, StringComparison.OrdinalIgnoreCase) ||
                             assetPath.Equals(JpSdfC00, StringComparison.OrdinalIgnoreCase))
                    {
                        var sdf = cabDoc.Objects.First(o => o.ClassId == 114);
                        sdf.Data = SerializedFileDoc.ClearTmpCharacterTable(sdf.Data);
                    }
                    else if (assetPath.Equals(JpStaticText, StringComparison.OrdinalIgnoreCase))
                    {
                        var st = cabDoc.Objects.First(o => o.ClassId == 114);
                        var (patchedSt, _, _) = SerializedFileDoc.PatchStaticTextPairs(st.Data, tcStaticPairs);
                        st.Data = patchedSt;
                    }

                    uBundle.Nodes[0] = uBundle.Nodes[0] with { Data = cabDoc.Save() };
                    byte[] newSeg = UnityBundleCodec.RepackFixedSlot(uBundle, origSeg);
                    Buffer.BlockCopy(newSeg, 0, outPack, (int)bundleInfo.Offset, newSeg.Length);
                }

                SaveStaged(relPack, outPack);
                // Verify against every referencing manifest!
                foreach (var mf in segTasks.Select(t => t.Manifest).Distinct())
                {
                    errs = mf.VerifyPackFile(stagedOutputs[relPack].StagePath);
                    if (errs.Count > 0)
                        throw new InvalidOperationException($"封包 {relPack} 校驗失敗：{string.Join("; ", errs)}");
                }

                double pct = 80 + 12.0 * packIdx / Math.Max(1, packPatchPlans.Count);
                Report(pct, $"已完成封包補丁 ({packIdx}/{packPatchPlans.Count})…",
                    $"封包完成：{relPack}（修改 {segTasks.Count} 個分段，整包與全部分段 CRC32 100% 符合）。");
            }

            // 7. Step C: Atomic commit into JP game folder with rollback on any error
            Report(94, "正在安全寫入日服遊戲資料夾…");
            var committed = new List<BackupFileRecord>();
            try
            {
                foreach (var rec in backupManifest.Files)
                {
                    var (stagePath, patchedSha) = stagedOutputs[rec.RelativePath];
                    string targetPath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
                    AtomicReplaceFile(stagePath, targetPath, patchedSha);
                    rec.PatchedSha256 = patchedSha;
                    committed.Add(rec);
                }
                backupManifest.CommitCompleted = true;
                SaveBackupManifest(backupManifest);
            }
            catch
            {
                // Automatic rollback of any already-committed files!
                foreach (var rec in committed)
                {
                    try
                    {
                        string bakPath = GamePathHelper.GetSafeChildPath(backupFilesRoot, rec.RelativePath);
                        string targetPath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
                        AtomicReplaceFile(bakPath, targetPath, rec.OriginalSha256);
                    }
                    catch { }
                }
                throw;
            }

            Report(100, "日服繁體中文化套用完成！",
                $"全部 {backupManifest.Files.Count} 個日服檔案已完成等長原 CRC32 繁體中文化，未更動任何清單檔。現在可以啟動日服遊玩！");
        }
        finally
        {
            SafeDeleteDirectory(stageDir);
        }
    }

    public async Task RestoreAsync(
        string jpSelectedFolder,
        bool checkRunningProcess = true,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        await Task.Run(() => RestoreCore(jpSelectedFolder, checkRunningProcess, progress, ct), ct);
    }

    private void RestoreCore(
        string jpSelectedFolder,
        bool checkRunningProcess,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        void Report(double pct, string stage, string? log = null) =>
            progress?.Report(new OperationProgress(pct, stage, log));

        if (checkRunningProcess)
            GamePathHelper.AssertJpGameNotRunning();

        var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder)
            ?? throw new DirectoryNotFoundException("找不到有效的日服遊戲資料夾。");
        string jpDataDir = resolved.DataDir;

        var backup = TryLoadBackupManifest()
            ?? throw new FileNotFoundException("工作資料夾中找不到日服原版備份紀錄（Backup/backup_manifest.json），無法執行還原。");

        string backupFilesRoot = Path.Combine(_backupDir, "files");
        Report(10, "正在校驗備份檔案完整性…", $"找到備份紀錄：日服版本 {backup.JpResourceVersion}，共 {backup.Files.Count} 個檔案。");

        // Verify ALL backup files before overwriting anything
        foreach (var rec in backup.Files)
        {
            ct.ThrowIfCancellationRequested();
            string bakPath = GamePathHelper.GetSafeChildPath(backupFilesRoot, rec.RelativePath);
            if (!File.Exists(bakPath))
                throw new FileNotFoundException($"備份檔案遺失，已中止還原：{rec.RelativePath}");
            string sha = GamePathHelper.ComputeFileSha256(bakPath);
            if (!sha.Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"備份檔案雜湊校驗失敗（已損毀），已中止還原：{rec.RelativePath}");
        }

        Report(35, "備份檔全數校驗通過，正在還原日服檔案…");
        for (int i = 0; i < backup.Files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rec = backup.Files[i];
            string bakPath = GamePathHelper.GetSafeChildPath(backupFilesRoot, rec.RelativePath);
            string targetPath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
            AtomicReplaceFile(bakPath, targetPath, rec.OriginalSha256);

            double pct = 35 + 55.0 * (i + 1) / backup.Files.Count;
            Report(pct, $"正在還原 ({i + 1}/{backup.Files.Count})…", $"已還原：{rec.RelativePath}");
        }

        // Verify all restored files match OriginalSha256
        Report(95, "正在最終驗證還原結果…");
        foreach (var rec in backup.Files)
        {
            string targetPath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
            string sha = GamePathHelper.ComputeFileSha256(targetPath);
            if (!sha.Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"還原後驗證失敗：{rec.RelativePath}");
        }

        // Clean up backup folder after 100% verified restore
        SafeDeleteDirectory(_backupDir);

        Report(100, "已完整還原為日文原版！",
            $"全部 {backup.Files.Count} 個檔案皆已還原並通過 SHA-256 驗證，並已清除暫存備份資料夾。");
    }

    public async Task<List<string>> VerifyJpIntegrityAsync(
        string jpSelectedFolder,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            void Report(double pct, string stage, string? log = null) =>
                progress?.Report(new OperationProgress(pct, stage, log));

            var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder)
                ?? throw new DirectoryNotFoundException("找不到有效的日服遊戲資料夾。");
            string jpDataDir = resolved.DataDir;

            var backup = TryLoadBackupManifest();
            var errors = new List<string>();
            if (backup == null || backup.Files.Count == 0)
            {
                Report(100, "目前尚未建立備份紀錄，無需檢查補丁檔案。", "目前尚未套用補丁（無備份紀錄）。");
                return errors;
            }

            // Load manifests for CRC32 verification
            var manifests = new List<YooManifest>();
            void TryAddMf(string? p) { if (p != null) manifests.Add(YooManifest.ParseFile(p)); }
            TryAddMf(YooManifest.FindLatestUpdateManifestPath(jpDataDir, "raw_base_package"));
            TryAddMf(YooManifest.FindLatestUpdateManifestPath(jpDataDir, "raw_streaming_package"));
            TryAddMf(YooManifest.FindLatestUpdateManifestPath(jpDataDir, "default_package"));
            TryAddMf(YooManifest.FindBuiltinManifestPath(jpDataDir, "default_package"));
            TryAddMf(YooManifest.FindBuiltinManifestPath(jpDataDir, "static_package"));

            for (int i = 0; i < backup.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var rec = backup.Files[i];
                string livePath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
                if (!File.Exists(livePath))
                {
                    errors.Add($"遺失檔案：{rec.RelativePath}");
                    continue;
                }
                var fi = new FileInfo(livePath);
                if (fi.Length != rec.OriginalSize)
                    errors.Add($"檔案大小不符：{rec.RelativePath}（{fi.Length} != {rec.OriginalSize}）");

                if (rec.RelativePath.EndsWith(".r", StringComparison.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(livePath);
                    foreach (var mf in manifests)
                    {
                        if (mf.FindPackIndex(name) >= 0)
                        {
                            var mErrs = mf.VerifyPackFile(livePath);
                            foreach (var e in mErrs) errors.Add($"{rec.RelativePath}：{e}");
                        }
                    }
                }

                double pct = 100.0 * (i + 1) / backup.Files.Count;
                Report(pct, $"正在校驗 ({i + 1}/{backup.Files.Count})…", $"已檢查：{rec.RelativePath}");
            }

            if (errors.Count == 0)
                Report(100, "完整性檢查通過！", $"全部 {backup.Files.Count} 個檔案之大小、整包與分段 CRC32 均 100% 符合原版清單。");
            else
                Report(100, $"檢查發現 {errors.Count} 項異常。", string.Join(Environment.NewLine, errors));

            return errors;
        }, ct);
    }

    private void SaveBackupManifest(BackupManifest manifest)
    {
        Directory.CreateDirectory(_backupDir);
        string path = Path.Combine(_backupDir, BackupManifestFileName);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void AtomicReplaceFile(string sourcePath, string targetPath, string expectedSha256)
    {
        string tempPath = targetPath + ".jp2tc-tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: false);
            string actualSha = GamePathHelper.ComputeFileSha256(tempPath);
            if (!actualSha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"暫存檔寫入驗證失敗：{targetPath}");

            if (File.Exists(targetPath))
                File.Replace(tempPath, targetPath, destinationBackupFileName: null);
            else
                File.Move(tempPath, targetPath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static void SafeDeleteDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
