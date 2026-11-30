using System.IO;
using System.Text;
using System.Text.Json;
using AzurPromiliaJP2TC.Core;

namespace AzurPromiliaJP2TC.Services;

/// <summary>
/// 功能 ③（其他工具）：日服「去除角色虛化（反虛化）」動態掃描、獨立備份、等長原 CRC32 補丁與還原服務。
/// 完整涵蓋一般／戰鬥鏡頭（Program/Camera）與技能演出鏡頭（Timeline/Skill、Timeline/SkillTimeline）。
/// </summary>
public sealed class JpNoFogService
{
    public const string BackupManifestFileName = "backup_manifest.json";

    private static readonly string[] TargetAssetPrefixes =
    {
        "Assets/ResourcesAssets/Program/Camera/",
        "Assets/ResourcesAssets/Timeline/Skill/",
        "Assets/ResourcesAssets/Timeline/SkillTimeline/"
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly string _backupDir;
    private readonly string _workDir;
    private readonly string _localizationBackupDir;

    public JpNoFogService(string? backupDir = null, string? workDir = null, string? localizationBackupDir = null)
    {
        _workDir = workDir ?? GamePathHelper.WorkDir;
        _backupDir = backupDir ?? GamePathHelper.NoFogBackupDir;
        _localizationBackupDir = localizationBackupDir ?? GamePathHelper.BackupDir;
    }

    public string BackupDirectory => _backupDir;

    public NoFogBackupManifest? TryLoadBackupManifest()
    {
        string path = Path.Combine(_backupDir, BackupManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<NoFogBackupManifest>(File.ReadAllText(path, Encoding.UTF8));
        }
        catch
        {
            return null;
        }
    }

    public JpNoFogInspection InspectJpNoFog(string? jpSelectedFolder)
    {
        if (string.IsNullOrWhiteSpace(jpSelectedFolder))
        {
            return new JpNoFogInspection
            {
                State = JpNoFogState.NotSelected,
                Summary = "請先於上方選擇日服遊戲資料夾，再進行去除虛化或還原操作。"
            };
        }

        var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder);
        if (resolved == null)
        {
            return new JpNoFogInspection
            {
                State = JpNoFogState.InvalidFolder,
                Summary = "上方所選路徑不是有效的日服遊戲資料夾（找不到 AzurPromiliaJP_Data）。"
            };
        }

        var (rootDir, dataDir) = resolved.Value;
        var (resVer, builtinVer) = GamePathHelper.DetectGameVersions(dataDir);
        var backup = TryLoadBackupManifest();

        if (backup == null || backup.Files.Count == 0)
        {
            var (alreadyPatchedSegs, unpatchedSegs) = ProbeLiveCameraSample(dataDir);
            if (alreadyPatchedSegs > 0 && unpatchedSegs == 0)
            {
                return new JpNoFogInspection
                {
                    State = JpNoFogState.AppliedWithoutBackup,
                    JpRootDir = rootDir,
                    JpDataDir = dataDir,
                    ResourceVersion = resVer,
                    BuiltinVersion = builtinVer,
                    HasBackup = false,
                    Summary = $"偵測到日服目前鏡頭已處於去除虛化狀態（資源版本 {resVer}；遊戲更新沿用了原 CRC32 配平封包，目前無 Backup_NoFog 備份檔）。點選「套用去除虛化」可完整掃描確認並補齊任何新增鏡頭；若未來需恢復原版虛化，請透過日服啟動器執行修復遊戲檔案。"
                };
            }

            if (alreadyPatchedSegs > 0 && unpatchedSegs > 0)
            {
                return new JpNoFogInspection
                {
                    State = JpNoFogState.IncompleteOrMixed,
                    JpRootDir = rootDir,
                    JpDataDir = dataDir,
                    ResourceVersion = resVer,
                    BuiltinVersion = builtinVer,
                    HasBackup = false,
                    Summary = $"偵測到部分鏡頭已去虛化、部分仍為原版（可能因遊戲部分更新所致），建議點選「套用去除虛化」掃描並補齊所有鏡頭封包。"
                };
            }

            return new JpNoFogInspection
            {
                State = JpNoFogState.Original,
                JpRootDir = rootDir,
                JpDataDir = dataDir,
                ResourceVersion = resVer,
                BuiltinVersion = builtinVer,
                HasBackup = false,
                Summary = "移除攝影機靠近角色時的模型透明／虛化特效（涵蓋一般鏡頭、戰鬥與技能演出鏡頭）。套用前會先將修改檔案獨立備份至 Backup_NoFog 目錄，與繁中補丁互不衝突。"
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

        JpNoFogState state;
        string summary;
        if (matchPatched == backup.Files.Count)
        {
            state = JpNoFogState.Applied;
            summary = $"已套用去除虛化（共保護 {backup.Files.Count} 個原版備份封包、涵蓋 {backup.PatchedSegmentCount} 個鏡頭分段，備份保存於 Backup_NoFog 目錄）。";
        }
        else if (matchOriginal == backup.Files.Count)
        {
            state = JpNoFogState.Original;
            summary = $"目前為原版狀態（資源版本 {resVer}）｜工作資料夾留有先前的去除虛化原版備份。";
        }
        else if (!string.Equals(resVer, backup.JpResourceVersion, StringComparison.OrdinalIgnoreCase))
        {
            state = JpNoFogState.GameUpdatedSinceBackup;
            summary = matchPatched > 0
                ? $"日服遊戲已更新（目前版本 {resVer}，備份版本 {backup.JpResourceVersion}；仍有 {matchPatched} 個未更動封包維持去虛化狀態）。點選「套用去除虛化」將保留未更動封包的原版備份，並掃描補齊新版鏡頭封包。"
                : $"日服遊戲已更新（目前版本 {resVer}，備份版本 {backup.JpResourceVersion}）。重新點選「套用去除虛化」將自動建立新版原版備份並套用。";
        }
        else
        {
            state = JpNoFogState.IncompleteOrMixed;
            summary = $"去除虛化檔案狀態混合（已套用 {matchPatched} / 原版 {matchOriginal} / 其他 {unknown}），建議先點選「還原虛化」恢復原版。";
        }

        return new JpNoFogInspection
        {
            State = state,
            JpRootDir = rootDir,
            JpDataDir = dataDir,
            ResourceVersion = resVer,
            BuiltinVersion = builtinVer,
            HasBackup = true,
            BackupJpVersion = backup.JpResourceVersion,
            BackupTime = backup.CreatedAt,
            PatchedFileCount = backup.Files.Count,
            PatchedSegmentCount = backup.PatchedSegmentCount,
            PatchedObjectCount = backup.PatchedObjectCount,
            Summary = summary
        };
    }

    public async Task<NoFogApplyResult> ApplyNoFogAsync(
        string jpSelectedFolder,
        bool checkRunningProcess = true,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => ApplyNoFogCore(jpSelectedFolder, checkRunningProcess, progress, ct), ct);
    }

    private sealed class PackPlan
    {
        public string RelativePath { get; init; } = "";
        public string FullPath { get; init; } = "";
        public List<YooBundleEntry> Segments { get; } = new();
        public HashSet<(long Offset, long Size)> SeenSegments { get; } = new();
        public List<YooManifest> Manifests { get; } = new();
    }

    private NoFogApplyResult ApplyNoFogCore(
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
            ?? throw new DirectoryNotFoundException("找不到有效的日服遊戲資料夾（需包含 AzurPromiliaJP_Data）。");
        string jpDataDir = resolved.DataDir;
        var (jpResVer, jpBuiltinVer) = GamePathHelper.DetectGameVersions(jpDataDir);

        // 1. Safely inspect existing NoFog backup WITHOUT prematurely deleting valid original backups!
        var preservedBackups = new Dictionary<string, (BackupFileRecord Record, string SourceBackupFile)>(StringComparer.OrdinalIgnoreCase);
        bool hadStaleBackupToClean = false;

        var existingBackup = TryLoadBackupManifest();
        if (existingBackup != null && existingBackup.Files.Count > 0)
        {
            string oldBackupFilesRoot = Path.Combine(_backupDir, "files");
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
                Report(5, "偵測到先前已套用去除虛化，正在先從備份還原原版基準…",
                    $"先還原日服原版鏡頭檔案（備份版本 {existingBackup.JpResourceVersion}），再重新掃描並套用去除虛化。");
                RestoreNoFogCore(jpSelectedFolder, checkRunningProcess: false, progress: null, ct: ct);
            }
            else if (!sameVersion)
            {
                // Game updated: preserve genuine original backups for any untouched files that STILL hold our patched bytes!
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
                        preservedBackups[rec.RelativePath] = (rec, bakPath);
                    }
                }
                hadStaleBackupToClean = true;

                Report(5, "偵測到日服已更新版本，正在檢查未更動檔案與新版鏡頭封包…",
                    preservedBackups.Count > 0
                        ? $"日服版本已由 {existingBackup.JpResourceVersion} 更新至 {jpResVer}，將保留 {preservedBackups.Count} 個未更動封包的原版備份並檢查其餘封包。"
                        : $"日服版本已由 {existingBackup.JpResourceVersion} 更新至 {jpResVer}，將重新掃描並建立新版原版備份。");
            }
            else
            {
                bool allOriginal = existingBackup.Files.All(f =>
                {
                    string lp = GamePathHelper.GetSafeChildPath(jpDataDir, f.RelativePath);
                    return File.Exists(lp) &&
                           GamePathHelper.ComputeFileSha256(lp).Equals(f.OriginalSha256, StringComparison.OrdinalIgnoreCase);
                });
                if (!allOriginal)
                    throw new InvalidOperationException("偵測到工作資料夾已有去除虛化備份，且部分檔案狀態異常。請先點選「還原虛化」恢復原版後再重新套用。");
                hadStaleBackupToClean = true;
            }
        }

        ct.ThrowIfCancellationRequested();
        Report(10, "正在解析日服資源清單與攝影機資產索引…", $"日服資料目錄：{jpDataDir}（資源版本：{jpResVer}，內建：{jpBuiltinVer}）");

        // 2. Parse manifests & VStringPool dynamically
        string rawBaseMfPath = YooManifest.FindLatestUpdateManifestPath(jpDataDir, "raw_base_package")
            ?? throw new FileNotFoundException("找不到日服 raw_base_package 清單檔。");
        string defaultUpdateMfPath = YooManifest.FindLatestUpdateManifestPath(jpDataDir, "default_package")
            ?? throw new FileNotFoundException("找不到日服 default_package 更新清單檔。");
        string? defaultBuiltinMfPath = YooManifest.FindBuiltinManifestPath(jpDataDir, "default_package");

        var rawBaseMf = YooManifest.ParseFile(rawBaseMfPath);
        var defaultUpdateMf = YooManifest.ParseFile(defaultUpdateMfPath);
        var defaultBuiltinMf = defaultBuiltinMfPath != null ? YooManifest.ParseFile(defaultBuiltinMfPath) : null;

        var jpVstringAsset = rawBaseMf.Assets.FirstOrDefault(a => a.PathKey == 1)
            ?? throw new InvalidDataException("日服 raw_base_package 清單中找不到 vstring.bytes。");
        var jpVstringPack = rawBaseMf.Packs[rawBaseMf.Bundles[jpVstringAsset.BundleIndex].PackId];
        string jpVstringPath = YooManifest.ResolvePackFilePath(jpDataDir, "raw_base_package", jpVstringPack.Name)
            ?? throw new FileNotFoundException($"找不到日服字串池封包：{jpVstringPack.Name}");

        byte[] jpPoolPlain = MmapCodec.Decode(File.ReadAllBytes(jpVstringPath));
        var jpPool = new VStringPool(jpPoolPlain);

        // 3. Dynamically discover all Camera & SkillTimeline bundles across update & builtin manifests
        var packPlans = new Dictionary<string, PackPlan>(StringComparer.OrdinalIgnoreCase);

        void CollectFromManifest(YooManifest mf, bool preferUpdate)
        {
            for (int i = 0; i < mf.Assets.Count; i++)
            {
                string? assetPath = jpPool.GetString(mf.Assets[i].PathKey);
                if (assetPath == null || !IsTargetCameraAssetPath(assetPath)) continue;

                var bundle = mf.Bundles[mf.Assets[i].BundleIndex];
                var pack = mf.Packs[bundle.PackId];
                string? full = YooManifest.ResolvePackFilePath(jpDataDir, "default_package", pack.Name, preferUpdate);
                if (full == null) continue;

                string rel = Path.GetRelativePath(jpDataDir, full).Replace('\\', '/');
                if (!packPlans.TryGetValue(rel, out var plan))
                {
                    plan = new PackPlan { RelativePath = rel, FullPath = full };
                    packPlans[rel] = plan;
                }
                if (!plan.Manifests.Contains(mf))
                    plan.Manifests.Add(mf);
                if (plan.SeenSegments.Add((bundle.Offset, bundle.Size)))
                    plan.Segments.Add(bundle);
            }
        }

        CollectFromManifest(defaultUpdateMf, preferUpdate: true);
        if (defaultBuiltinMf != null)
            CollectFromManifest(defaultBuiltinMf, preferUpdate: false);

        if (packPlans.Count == 0)
            throw new InvalidOperationException("在日服清單中找不到任何攝影機或技能鏡頭封包。");

        var locBackupFiles = LoadLocalizationBackupRelativePaths();
        var orderedPlans = packPlans.Values.OrderBy(p => p.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();

        Report(20, $"找到 {orderedPlans.Count} 個候選鏡頭封包，正在校驗原檔與掃描虛化元件…",
            $"掃描到 {orderedPlans.Count} 個候選封包（共 {orderedPlans.Sum(p => p.Segments.Count)} 個鏡頭分段），開始進行動態解析與最優 LZ4 重打包…");

        // 4. Scan & patch candidate packs in staging first (nothing in jpDataDir is touched yet!)
        string stageDir = Path.Combine(_workDir, ".nofog-stage-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stageDir);

        try
        {
            var patchedPlans = new List<(PackPlan Plan, string StagePath, string PatchedSha256, int PatchedSegs, int PatchedObjs, int AlreadySegs, int AlreadyObjs)>();
            var alreadyAppliedPlans = new List<(PackPlan Plan, int AlreadySegs, int AlreadyObjs)>();

            int totalPatchedSegs = 0, totalPatchedObjs = 0;
            int totalAlreadySegs = 0, totalAlreadyObjs = 0;

            for (int pIdx = 0; pIdx < orderedPlans.Count; pIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var plan = orderedPlans[pIdx];

                // Verify live pack against referencing manifests before modifying
                foreach (var mf in plan.Manifests)
                {
                    var preErr = mf.VerifyPackFile(plan.FullPath);
                    if (preErr.Count > 0)
                        throw new InvalidDataException($"日服封包校驗失敗（{plan.RelativePath}）：{string.Join("; ", preErr)}");
                }

                byte[] origPackBytes = File.ReadAllBytes(plan.FullPath);
                var segResults = new (byte[]? NewSeg, int PatchedObjCount, int AlreadyObjCount)[plan.Segments.Count];

                Parallel.For(0, plan.Segments.Count, new ParallelOptions { CancellationToken = ct }, sIdx =>
                {
                    var seg = plan.Segments[sIdx];
                    ReadOnlySpan<byte> origSeg = origPackBytes.AsSpan((int)seg.Offset, (int)seg.Size);
                    var uBundle = UnityBundleCodec.Unpack(origSeg);

                    int segPatchedObjCount = 0;
                    int segAlreadyObjCount = 0;
                    for (int n = 0; n < uBundle.Nodes.Count; n++)
                    {
                        byte[]? patchedCab = SerializedFileDoc.PatchCameraNoFog(
                            uBundle.Nodes[n].Data, out int pCnt, out int aCnt);
                        segAlreadyObjCount += aCnt;
                        if (patchedCab != null && pCnt > 0)
                        {
                            uBundle.Nodes[n] = uBundle.Nodes[n] with { Data = patchedCab };
                            segPatchedObjCount += pCnt;
                        }
                    }

                    if (segPatchedObjCount > 0)
                    {
                        byte[] newSeg = UnityBundleCodec.RepackFixedSlot(uBundle, origSeg, useOptimalLz4: true);
                        segResults[sIdx] = (newSeg, segPatchedObjCount, segAlreadyObjCount);
                    }
                    else if (segAlreadyObjCount > 0)
                    {
                        segResults[sIdx] = (null, 0, segAlreadyObjCount);
                    }
                });

                int packPatchedSegs = 0, packPatchedObjs = 0;
                int packAlreadySegs = 0, packAlreadyObjs = 0;
                for (int sIdx = 0; sIdx < segResults.Length; sIdx++)
                {
                    if (segResults[sIdx].NewSeg != null)
                    {
                        packPatchedSegs++;
                        packPatchedObjs += segResults[sIdx].PatchedObjCount;
                    }
                    else if (segResults[sIdx].AlreadyObjCount > 0)
                    {
                        packAlreadySegs++;
                    }
                    packAlreadyObjs += segResults[sIdx].AlreadyObjCount;
                }

                totalAlreadySegs += packAlreadySegs;
                totalAlreadyObjs += packAlreadyObjs;

                if (packPatchedSegs == 0)
                {
                    if (packAlreadySegs > 0)
                    {
                        alreadyAppliedPlans.Add((plan, packAlreadySegs, packAlreadyObjs));
                        double pctSkip = 20 + 55.0 * (pIdx + 1) / orderedPlans.Count;
                        Report(pctSkip, $"已確認鏡頭封包狀態 ({pIdx + 1}/{orderedPlans.Count})…",
                            $"封包已是去除虛化狀態：{plan.RelativePath}（{packAlreadySegs} 個分段 / {packAlreadyObjs} 個攝影機元件已生效，整包 CRC32 100% 符合）。");
                    }
                    continue;
                }

                if (locBackupFiles.Contains(plan.RelativePath))
                    throw new InvalidOperationException($"偵測到封包與繁體中文化備份重疊：{plan.RelativePath}，為避免備份衝突已中止操作。");

                byte[] outPack = (byte[])origPackBytes.Clone();
                for (int sIdx = 0; sIdx < segResults.Length; sIdx++)
                {
                    byte[]? newSeg = segResults[sIdx].NewSeg;
                    if (newSeg != null)
                        Buffer.BlockCopy(newSeg, 0, outPack, (int)plan.Segments[sIdx].Offset, newSeg.Length);
                }

                string stagePath = GamePathHelper.GetSafeChildPath(stageDir, plan.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(stagePath)!);
                File.WriteAllBytes(stagePath, outPack);

                // Verify staged pack against EVERY referencing manifest (size, full CRC32, all segment CRC32s)
                foreach (var mf in plan.Manifests)
                {
                    var postErr = mf.VerifyPackFile(stagePath);
                    if (postErr.Count > 0)
                        throw new InvalidOperationException($"封包 {plan.RelativePath} 重打包校驗失敗：{string.Join("; ", postErr)}");
                }

                string patchedSha = GamePathHelper.ComputeBytesSha256(outPack);
                patchedPlans.Add((plan, stagePath, patchedSha, packPatchedSegs, packPatchedObjs, packAlreadySegs, packAlreadyObjs));
                totalPatchedSegs += packPatchedSegs;
                totalPatchedObjs += packPatchedObjs;

                double pct = 20 + 55.0 * (pIdx + 1) / orderedPlans.Count;
                Report(pct, $"已完成鏡頭封包處理 ({pIdx + 1}/{orderedPlans.Count})…",
                    $"封包完成：{plan.RelativePath}（修改 {packPatchedSegs} 個分段 / {packPatchedObjs} 個攝影機元件，整包與全部分段 CRC32 100% 符合）。");
            }

            if (totalPatchedObjs + totalAlreadyObjs == 0)
                throw new InvalidOperationException("掃描完成，但未在鏡頭封包中發現任何攝影機虛化元件，可能是遊戲改版變更了資料結構。");

            // Case 1: ALL camera components across ALL packs are ALREADY de-blurred!
            if (patchedPlans.Count == 0)
            {
                var keptRecords = new List<(BackupFileRecord Record, string SourceBackupFile)>();
                foreach (var item in alreadyAppliedPlans)
                {
                    if (preservedBackups.TryGetValue(item.Plan.RelativePath, out var pb))
                        keptRecords.Add(pb);
                }

                if (keptRecords.Count > 0)
                {
                    RebuildBackupDirectoryAtomically(
                        jpDataDir, jpResVer, jpBuiltinVer,
                        totalAlreadySegs, totalAlreadyObjs,
                        newOriginalFiles: Array.Empty<(string RelativePath, string LiveOriginalPath)>(),
                        preservedEntries: keptRecords,
                        commitCompleted: true,
                        ct: ct);
                }
                else if (hadStaleBackupToClean)
                {
                    SafeDeleteDirectory(_backupDir);
                }

                Report(100, "全部鏡頭封包皆已處於去除虛化狀態！",
                    $"確認完成：全部 {alreadyAppliedPlans.Count} 個鏡頭封包（{totalAlreadySegs} 個分段 / {totalAlreadyObjs} 個攝影機元件）均已處於去除虛化狀態且通過 CRC32 校驗，無須重複修改。");

                return new NoFogApplyResult
                {
                    AlreadyFullyApplied = true,
                    AlreadyAppliedFileCount = alreadyAppliedPlans.Count,
                    AlreadyAppliedSegmentCount = totalAlreadySegs,
                    AlreadyAppliedObjectCount = totalAlreadyObjs,
                    PreservedBackupFileCount = keptRecords.Count,
                    TotalBackupFileCount = keptRecords.Count
                };
            }

            // Case 2: At least one pack needs patching -> build fresh backup (preserving untouched original backups) & commit!
            var keptForAlready = new List<(BackupFileRecord Record, string SourceBackupFile)>();
            foreach (var item in alreadyAppliedPlans)
            {
                if (preservedBackups.TryGetValue(item.Plan.RelativePath, out var pb))
                    keptForAlready.Add(pb);
            }

            long totalTargetBytes = patchedPlans.Sum(x => new FileInfo(x.Plan.FullPath).Length)
                + keptForAlready.Sum(x => x.Record.OriginalSize);
            GamePathHelper.AssertFreeDiskSpace(_workDir, totalTargetBytes * 2);
            GamePathHelper.AssertFreeDiskSpace(jpDataDir, patchedPlans.Max(x => new FileInfo(x.Plan.FullPath).Length));

            Report(80, $"正在備份 {patchedPlans.Count} 個日服原版鏡頭檔案至 Backup_NoFog…",
                keptForAlready.Count > 0
                    ? $"開始備份 {patchedPlans.Count} 個新版原版封包，並保留 {keptForAlready.Count} 個未更動封包的原版備份至 {_backupDir}…"
                    : $"開始備份 {patchedPlans.Count} 個原版封包（總計 {totalTargetBytes / 1024.0 / 1024.0:F2} MB）至 {_backupDir}…");

            var backupManifest = RebuildBackupDirectoryAtomically(
                jpDataDir, jpResVer, jpBuiltinVer,
                totalPatchedSegs + totalAlreadySegs,
                totalPatchedObjs + totalAlreadyObjs,
                newOriginalFiles: patchedPlans.Select(x => (x.Plan.RelativePath, x.Plan.FullPath)).ToList(),
                preservedEntries: keptForAlready,
                commitCompleted: false,
                ct: ct);

            // 6. Atomic commit of newly patched packs into JP game folder with automatic rollback on any error
            Report(92, "正在安全寫入日服遊戲資料夾…");
            string backupFilesRoot = Path.Combine(_backupDir, "files");
            var stagedMap = patchedPlans.ToDictionary(
                x => x.Plan.RelativePath,
                x => (x.StagePath, x.PatchedSha256),
                StringComparer.OrdinalIgnoreCase);

            var committed = new List<BackupFileRecord>();
            try
            {
                foreach (var rec in backupManifest.Files)
                {
                    if (!stagedMap.TryGetValue(rec.RelativePath, out var staged))
                        continue; // preserved already-patched file: already in place on disk!

                    string targetPath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
                    AtomicReplaceFile(staged.StagePath, targetPath, staged.PatchedSha256);
                    rec.PatchedSha256 = staged.PatchedSha256;
                    committed.Add(rec);
                }
                backupManifest.CommitCompleted = true;
                SaveBackupManifest(backupManifest);
            }
            catch
            {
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

            Report(100, "去除角色虛化套用完成！",
                alreadyAppliedPlans.Count > 0
                    ? $"本次修改 {patchedPlans.Count} 個封包（{totalPatchedSegs} 個分段 / {totalPatchedObjs} 個攝影機元件），另有 {alreadyAppliedPlans.Count} 個封包（{totalAlreadySegs} 個分段）已維持去虛化狀態；共保護 {backupManifest.Files.Count} 個原版備份於 {_backupDir}。"
                    : $"全部 {patchedPlans.Count} 個鏡頭封包（{totalPatchedSegs} 個分段 / {totalPatchedObjs} 個攝影機元件）已完成等長原 CRC32 去除虛化，原版備份已保存於 {_backupDir}。");

            return new NoFogApplyResult
            {
                AlreadyFullyApplied = false,
                NewlyPatchedFileCount = patchedPlans.Count,
                NewlyPatchedSegmentCount = totalPatchedSegs,
                NewlyPatchedObjectCount = totalPatchedObjs,
                AlreadyAppliedFileCount = alreadyAppliedPlans.Count,
                AlreadyAppliedSegmentCount = totalAlreadySegs,
                AlreadyAppliedObjectCount = totalAlreadyObjs,
                PreservedBackupFileCount = keptForAlready.Count,
                TotalBackupFileCount = backupManifest.Files.Count
            };
        }
        finally
        {
            SafeDeleteDirectory(stageDir);
        }
    }

    private NoFogBackupManifest RebuildBackupDirectoryAtomically(
        string jpDataDir,
        string jpResVer,
        string jpBuiltinVer,
        int totalSegCount,
        int totalObjCount,
        IReadOnlyList<(string RelativePath, string LiveOriginalPath)> newOriginalFiles,
        IReadOnlyList<(BackupFileRecord Record, string SourceBackupFile)> preservedEntries,
        bool commitCompleted,
        CancellationToken ct)
    {
        string tempBackupDir = _backupDir + ".new-" + Guid.NewGuid().ToString("N")[..8];
        string tempFilesRoot = Path.Combine(tempBackupDir, "files");
        Directory.CreateDirectory(tempFilesRoot);

        try
        {
            var manifest = new NoFogBackupManifest
            {
                FormatVersion = 1,
                JpDataDir = jpDataDir,
                JpResourceVersion = jpResVer,
                JpBuiltinVersion = jpBuiltinVer,
                CreatedAt = DateTimeOffset.Now,
                CommitCompleted = commitCompleted,
                PatchedSegmentCount = totalSegCount,
                PatchedObjectCount = totalObjCount
            };

            foreach (var (rec, srcBak) in preservedEntries)
            {
                ct.ThrowIfCancellationRequested();
                string dstFull = GamePathHelper.GetSafeChildPath(tempFilesRoot, rec.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
                File.Copy(srcBak, dstFull, overwrite: true);
                string dstSha = GamePathHelper.ComputeFileSha256(dstFull);
                if (!dstSha.Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"保留原版備份雜湊驗證失敗：{rec.RelativePath}");

                manifest.Files.Add(new BackupFileRecord
                {
                    RelativePath = rec.RelativePath,
                    OriginalSize = rec.OriginalSize,
                    OriginalSha256 = rec.OriginalSha256,
                    OriginalCrc32 = rec.OriginalCrc32,
                    PatchedSha256 = rec.PatchedSha256
                });
            }

            foreach (var (rel, srcFull) in newOriginalFiles)
            {
                ct.ThrowIfCancellationRequested();
                string dstFull = GamePathHelper.GetSafeChildPath(tempFilesRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
                File.Copy(srcFull, dstFull, overwrite: true);

                string srcSha = GamePathHelper.ComputeFileSha256(srcFull);
                string dstSha = GamePathHelper.ComputeFileSha256(dstFull);
                if (!srcSha.Equals(dstSha, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"備份檔案雜湊驗證失敗：{rel}");

                manifest.Files.Add(new BackupFileRecord
                {
                    RelativePath = rel,
                    OriginalSize = new FileInfo(srcFull).Length,
                    OriginalSha256 = srcSha,
                    OriginalCrc32 = Crc32Util.ComputeFile(srcFull)
                });
            }

            manifest.Files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
            string manifestTmpPath = Path.Combine(tempBackupDir, BackupManifestFileName);
            File.WriteAllText(manifestTmpPath, JsonSerializer.Serialize(manifest, JsonOpts), new UTF8Encoding(false));

            // Atomic directory swap: _backupDir -> oldBackupDir, tempBackupDir -> _backupDir, delete oldBackupDir
            string oldBackupDir = _backupDir + ".old-" + Guid.NewGuid().ToString("N")[..8];
            bool movedOld = false;
            try
            {
                if (Directory.Exists(_backupDir))
                {
                    Directory.Move(_backupDir, oldBackupDir);
                    movedOld = true;
                }
                Directory.Move(tempBackupDir, _backupDir);
            }
            catch
            {
                if (movedOld && !Directory.Exists(_backupDir) && Directory.Exists(oldBackupDir))
                {
                    try { Directory.Move(oldBackupDir, _backupDir); } catch { }
                }
                throw;
            }

            if (movedOld)
                SafeDeleteDirectory(oldBackupDir);

            return manifest;
        }
        catch
        {
            SafeDeleteDirectory(tempBackupDir);
            throw;
        }
    }

    /// <summary>
    /// 在沒有 Backup_NoFog 備份紀錄時，快速抽樣檢查日服遊戲中鏡頭 Prefab 是否已處於去除虛化狀態。
    /// </summary>
    private static (int AlreadyPatchedSegs, int UnpatchedSegs) ProbeLiveCameraSample(string jpDataDir)
    {
        try
        {
            string? rawBaseMfPath = YooManifest.FindLatestUpdateManifestPath(jpDataDir, "raw_base_package");
            string? defaultUpdateMfPath = YooManifest.FindLatestUpdateManifestPath(jpDataDir, "default_package");
            if (rawBaseMfPath == null || defaultUpdateMfPath == null)
                return (0, 0);

            var rawBaseMf = YooManifest.ParseFile(rawBaseMfPath);
            var vsAsset = rawBaseMf.Assets.FirstOrDefault(a => a.PathKey == 1);
            if (vsAsset == null) return (0, 0);

            var vsPack = rawBaseMf.Packs[rawBaseMf.Bundles[vsAsset.BundleIndex].PackId];
            string? vsPath = YooManifest.ResolvePackFilePath(jpDataDir, "raw_base_package", vsPack.Name);
            if (vsPath == null) return (0, 0);

            var pool = new VStringPool(MmapCodec.Decode(File.ReadAllBytes(vsPath)));
            var defUpd = YooManifest.ParseFile(defaultUpdateMfPath);

            // Sample up to 6 unique camera segments across Program/Camera and Timeline/SkillTimeline
            var samples = new Dictionary<string, List<(long Offset, long Size)>>(StringComparer.OrdinalIgnoreCase);
            var seenSegs = new HashSet<(string Pack, long Offset, long Size)>();
            int totalCollected = 0;

            for (int i = 0; i < defUpd.Assets.Count && totalCollected < 8; i++)
            {
                string? ap = pool.GetString(defUpd.Assets[i].PathKey);
                if (ap == null || !IsTargetCameraAssetPath(ap)) continue;

                var b = defUpd.Bundles[defUpd.Assets[i].BundleIndex];
                var pk = defUpd.Packs[b.PackId];
                string? full = YooManifest.ResolvePackFilePath(jpDataDir, "default_package", pk.Name, preferUpdate: true);
                if (full == null) continue;

                if (!seenSegs.Add((full, b.Offset, b.Size))) continue;
                if (!samples.TryGetValue(full, out var list))
                {
                    list = new List<(long, long)>();
                    samples[full] = list;
                }
                if (list.Count >= 4) continue;
                list.Add((b.Offset, b.Size));
                totalCollected++;
            }

            int alreadySegs = 0, unpatchedSegs = 0;
            foreach (var (packPath, segs) in samples)
            {
                using var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                foreach (var (off, sz) in segs)
                {
                    byte[] segBuf = new byte[sz];
                    fs.Position = off;
                    fs.ReadExactly(segBuf);
                    var u = UnityBundleCodec.Unpack(segBuf);
                    foreach (var nd in u.Nodes)
                    {
                        if (nd.Data.AsSpan().IndexOf("void_distance"u8) < 0) continue;
                        _ = SerializedFileDoc.PatchCameraNoFog(nd.Data, out int pCnt, out int aCnt);
                        if (pCnt > 0) unpatchedSegs++;
                        else if (aCnt > 0) alreadySegs++;
                    }
                }
            }

            return (alreadySegs, unpatchedSegs);
        }
        catch
        {
            return (0, 0);
        }
    }

    public async Task RestoreNoFogAsync(
        string jpSelectedFolder,
        bool checkRunningProcess = true,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        await Task.Run(() => RestoreNoFogCore(jpSelectedFolder, checkRunningProcess, progress, ct), ct);
    }

    private void RestoreNoFogCore(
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
            ?? throw new FileNotFoundException("工作資料夾中找不到去除虛化的原版備份紀錄（Backup_NoFog/backup_manifest.json），無法執行還原。");

        string backupFilesRoot = Path.Combine(_backupDir, "files");
        Report(15, "正在校驗去除虛化備份檔案完整性…",
            $"找到備份紀錄：日服版本 {backup.JpResourceVersion}，共 {backup.Files.Count} 個鏡頭封包檔。");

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

        Report(40, "備份檔全數校驗通過，正在還原日服原版鏡頭檔案…");
        for (int i = 0; i < backup.Files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rec = backup.Files[i];
            string bakPath = GamePathHelper.GetSafeChildPath(backupFilesRoot, rec.RelativePath);
            string targetPath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
            AtomicReplaceFile(bakPath, targetPath, rec.OriginalSha256);

            double pct = 40 + 50.0 * (i + 1) / backup.Files.Count;
            Report(pct, $"正在還原 ({i + 1}/{backup.Files.Count})…", $"已還原：{rec.RelativePath}");
        }

        Report(95, "正在最終驗證還原結果…");
        foreach (var rec in backup.Files)
        {
            string targetPath = GamePathHelper.GetSafeChildPath(jpDataDir, rec.RelativePath);
            string sha = GamePathHelper.ComputeFileSha256(targetPath);
            if (!sha.Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"還原後驗證失敗：{rec.RelativePath}");
        }

        SafeDeleteDirectory(_backupDir);

        Report(100, "已完整還原為日服原版虛化效果！",
            $"全部 {backup.Files.Count} 個鏡頭封包皆已還原並通過 SHA-256 驗證，並已清除 Backup_NoFog 備份資料夾。");
    }

    private static bool IsTargetCameraAssetPath(string path)
    {
        for (int i = 0; i < TargetAssetPrefixes.Length; i++)
        {
            if (path.StartsWith(TargetAssetPrefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private HashSet<string> LoadLocalizationBackupRelativePaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string locPath = Path.Combine(_localizationBackupDir, JpPatchService.BackupManifestFileName);
        if (!File.Exists(locPath)) return set;
        try
        {
            var loc = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(locPath, Encoding.UTF8));
            if (loc?.Files != null)
            {
                foreach (var f in loc.Files) set.Add(f.RelativePath);
            }
        }
        catch { }
        return set;
    }

    private void SaveBackupManifest(NoFogBackupManifest manifest)
    {
        Directory.CreateDirectory(_backupDir);
        string path = Path.Combine(_backupDir, BackupManifestFileName);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void AtomicReplaceFile(string sourcePath, string targetPath, string expectedSha256)
    {
        string tempPath = targetPath + ".nofog-tmp-" + Guid.NewGuid().ToString("N")[..8];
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
