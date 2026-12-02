using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AzurPromiliaJP2TC.Services;
using Microsoft.Win32;

namespace AzurPromiliaJP2TC;

public partial class MainWindow : Window
{
    private readonly LanguagePackService _packService = new();
    private readonly JpPatchService _patchService;
    private readonly JpNoFogService _noFogService = new();
    private LanguagePackMetadata? _localPack;
    private JpInstallInspection _jpStatus = new();
    private JpNoFogInspection _noFogStatus = new();
    private bool _isBusy;
    private bool _suppressPathRefresh;

    public MainWindow()
    {
        InitializeComponent();
        _patchService = new JpPatchService(_packService);

        Title = $"《蓝色星原：旅谣》日服简体中文化工具 {GamePathHelper.AppVersion}";
        TxtAppVersion.Text = GamePathHelper.AppVersion;
        TxtWorkDir.Text = $"工作文件夹：{GamePathHelper.WorkDir}";
        LoadSavedConfigAndAutoDetect();
        RefreshLocalPackStatus();
        RefreshJpStatusAsync();
        AppendLog($"工具 {GamePathHelper.AppVersion} 已启动，请确认语言包与日服游戏文件夹状态。");
    }

    private void LoadSavedConfigAndAutoDetect()
    {
        _suppressPathRefresh = true;
        try
        {
            AppConfig? cfg = null;
            if (File.Exists(GamePathHelper.ConfigPath))
            {
                try
                {
                    cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(GamePathHelper.ConfigPath, Encoding.UTF8));
                }
                catch { }
            }

            string? tcPath = cfg?.LastTcGamePath;
            if (string.IsNullOrWhiteSpace(tcPath) || GamePathHelper.ResolveCnDataDir(tcPath) == null)
                tcPath = GamePathHelper.AutoDetectInstallFolder(isJp: false);

            string? jpPath = cfg?.LastJpGamePath;
            if (string.IsNullOrWhiteSpace(jpPath) || GamePathHelper.ResolveJpDataDir(jpPath) == null)
                jpPath = GamePathHelper.AutoDetectInstallFolder(isJp: true);

            if (!string.IsNullOrWhiteSpace(tcPath)) TxtTcPath.Text = tcPath;
            if (!string.IsNullOrWhiteSpace(jpPath)) TxtJpPath.Text = jpPath;
        }
        finally
        {
            _suppressPathRefresh = false;
        }
    }

    private void SaveConfig()
    {
        try
        {
            var cfg = new AppConfig
            {
                LastTcGamePath = TxtTcPath.Text.Trim(),
                LastJpGamePath = TxtJpPath.Text.Trim()
            };
            File.WriteAllText(
                GamePathHelper.ConfigPath,
                JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch { }
    }

    private void RefreshLocalPackStatus()
    {
        _localPack = _packService.TryLoadMetadata(out string? err);
        if (_localPack != null)
        {
            SetBadge(BadgeLocalPack, TxtLocalPackBadge,
                $"已就绪｜版本 {_localPack.ResourceVersion}", "Success");
            TxtLocalPackDetail.Text =
                $"目前本机语言包版本：资源版本 {_localPack.ResourceVersion}（内置 {_localPack.BuiltinVersion}）\n" +
                $"内含 {_localPack.LanguageTableCount} 张语言表（共 {_localPack.TotalRowCount:N0} 笔文字、{_localPack.StaticTextCount:N0} 笔静态界面文字）与 3 套简体字体｜提取时间：{_localPack.ExtractedAt:yyyy/MM/dd HH:mm}";
            BtnExtractTc.Content = "重新提取并覆盖语言包";
        }
        else
        {
            SetBadge(BadgeLocalPack, TxtLocalPackBadge,
                err != null ? "本机语言包异常" : "尚未提取本机语言包",
                err != null ? "Danger" : "Warning");
            TxtLocalPackDetail.Text = err ??
                "工作文件夹中尚未找到本机语言包。请於下方选择国服游戏文件夹进行提取，或直接将已提取好的 LanguagePack 文件夹放入本工具工作目录中。";
            BtnExtractTc.Content = "提取国服语言包";
        }
        UpdateButtonStates();
    }

    private async void RefreshJpStatusAsync()
    {
        string path = TxtJpPath.Text.Trim();
        SetBadge(BadgeJpStatus, TxtJpStatusBadge, "检测中…", "Info");
        SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "检测中…", "Info");

        var (status, noFogStatus) = await Task.Run(() =>
            (_patchService.InspectJpInstallation(path), _noFogService.InspectJpNoFog(path)));
        _jpStatus = status;
        _noFogStatus = noFogStatus;

        switch (status.State)
        {
            case JpPatchState.NotSelected:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, "尚未选择日服文件夹", "Info");
                TxtJpDetail.Text = "请选择日服游戏文件夹（AZUPRO_JP 或 AzurPromiliaJP_Data）。应用简中补丁前会自动将日服原版文件备份至工作文件夹的 Backup 目录中。";
                break;
            case JpPatchState.InvalidFolder:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, "文件夹路径无效", "Danger");
                TxtJpDetail.Text = status.Summary;
                break;
            case JpPatchState.Original:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, $"本工具未应用｜版本 {status.ResourceVersion}", "Info");
                TxtJpDetail.Text = status.Summary;
                break;
            case JpPatchState.Patched:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, $"已应用简体中文｜语言包 {status.AppliedPackVersion}", "Success");
                TxtJpDetail.Text = status.Summary;
                break;
            case JpPatchState.PatchedDifferentPack:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, $"可更新补丁｜已应用 {status.AppliedPackVersion}", "Warning");
                TxtJpDetail.Text = status.Summary + "。点选「应用简体中文补丁」将自动先从备份还原原版後，再重新应用新版语言包。";
                break;
            case JpPatchState.GameUpdatedSinceBackup:
            case JpPatchState.IncompleteOrMixed:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, "状态需要注意", "Warning");
                TxtJpDetail.Text = status.Summary;
                break;
        }

        switch (noFogStatus.State)
        {
            case JpNoFogState.NotSelected:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "尚未选择日服文件夹", "Info");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.InvalidFolder:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "文件夹路径无效", "Danger");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.Original:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "去除虚化：未启用", "Info");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.Applied:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, $"去除虚化：已应用（{noFogStatus.PatchedFileCount} 档）", "Success");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.AppliedWithoutBackup:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "去除虚化：已生效（无本机备份）", "Success");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.GameUpdatedSinceBackup:
            case JpNoFogState.IncompleteOrMixed:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "去除虚化：状态需注意", "Warning");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
        }

        UpdateButtonStates();
    }

    private void SetBadge(Border border, TextBlock text, string label, string kind)
    {
        text.Text = label;
        string bgKey = kind + "BgBrush";
        string fgKey = kind + "FgBrush";
        border.Background = (Brush)FindResource(bgKey);
        text.Foreground = (Brush)FindResource(fgKey);
    }

    private void UpdateButtonStates()
    {
        bool idle = !_isBusy;
        TxtTcPath.IsEnabled = idle;
        BtnBrowseTc.IsEnabled = idle;
        BtnExtractTc.IsEnabled = idle;

        TxtJpPath.IsEnabled = idle;
        BtnBrowseJp.IsEnabled = idle;
        BtnRefreshJp.IsEnabled = idle;

        bool jpValid = _jpStatus.State is not (JpPatchState.NotSelected or JpPatchState.InvalidFolder);
        BtnApplyPatch.IsEnabled = idle && jpValid && _localPack != null;
        BtnRestoreJp.IsEnabled = idle && jpValid && _jpStatus.HasBackup;
        BtnVerifyJp.IsEnabled = idle && jpValid && _jpStatus.HasBackup;

        bool noFogValid = _noFogStatus.State is not (JpNoFogState.NotSelected or JpNoFogState.InvalidFolder);
        BtnApplyNoFog.IsEnabled = idle && noFogValid;
        BtnRestoreNoFog.IsEnabled = idle && noFogValid && _noFogStatus.HasBackup;
    }

    private void SetBusy(bool busy, string? stageText = null)
    {
        _isBusy = busy;
        if (stageText != null) TxtStage.Text = stageText;
        if (!busy) ProgressBarMain.Value = 0;
        UpdateButtonStates();
    }

    private IProgress<OperationProgress> CreateProgressReporter()
    {
        return new Progress<OperationProgress>(p =>
        {
            ProgressBarMain.Value = Math.Clamp(p.Percent, 0, 100);
            TxtStage.Text = $"{p.Stage} ({p.Percent:F0}%)";
            if (!string.IsNullOrWhiteSpace(p.LogLine))
                AppendLog(p.LogLine);
        });
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        TxtLog.AppendText(line + Environment.NewLine);
        TxtLog.ScrollToEnd();
    }

    private void SaveOperationLogToFile(string opName)
    {
        try
        {
            Directory.CreateDirectory(GamePathHelper.LogsDir);
            string logPath = Path.Combine(GamePathHelper.LogsDir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{opName}.log");
            File.WriteAllText(logPath, TxtLog.Text, new UTF8Encoding(false));
        }
        catch { }
    }

    // ==================== Event Handlers ====================

    private void BtnOpenWorkDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = GamePathHelper.WorkDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法开启工作文件夹：{ex.Message}", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnBrowseTc_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择国服游戏文件夹（AzurPromilia_Game 或 AzurPromilia_Data）",
            InitialDirectory = Directory.Exists(TxtTcPath.Text) ? TxtTcPath.Text : GamePathHelper.WorkDir
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtTcPath.Text = dlg.FolderName;
            SaveConfig();
        }
    }

    private void BtnBrowseJp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择日服游戏文件夹（AZUPRO_JP 或 AzurPromiliaJP_Data）",
            InitialDirectory = Directory.Exists(TxtJpPath.Text) ? TxtJpPath.Text : GamePathHelper.WorkDir
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtJpPath.Text = dlg.FolderName;
            SaveConfig();
        }
    }

    private void TxtJpPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressPathRefresh || _isBusy) return;
        RefreshJpStatusAsync();
    }

    private void BtnRefreshJp_Click(object sender, RoutedEventArgs e)
    {
        RefreshLocalPackStatus();
        RefreshJpStatusAsync();
        AppendLog("已重新检测本机语言包与日服文件状态。");
    }

    private async void BtnExtractTc_Click(object sender, RoutedEventArgs e)
    {
        string tcPath = TxtTcPath.Text.Trim();
        if (GamePathHelper.ResolveCnDataDir(tcPath) == null)
        {
            MessageBox.Show(this,
                "请先选择有效的国服游戏文件夹（例如 AzurPromilia_Game 或 AzurPromilia_Data）。",
                "找不到国服文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_localPack != null)
        {
            var confirm = MessageBox.Show(this,
                $"本机工作文件夹中已存在语言包（资源版本 {_localPack.ResourceVersion}）。\n确定要从国服重新提取并覆盖目前的本机语言包吗？",
                "确认覆盖本机语言包", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        SaveConfig();
        SetBusy(true, "正在准备提取国服语言包…");
        AppendLog($"=== 开始提取国服语言包：{tcPath} ===");

        try
        {
            var meta = await _packService.ExtractFromCnAsync(tcPath, CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = $"提取完成（版本 {meta.ResourceVersion}）";
            RefreshLocalPackStatus();
            RefreshJpStatusAsync();
            SaveOperationLogToFile("extract_tc");
            MessageBox.Show(this,
                $"国服语言包提取成功！\n\n资源版本：{meta.ResourceVersion}（内置 {meta.BuiltinVersion}）\n语言表文字：{meta.TotalRowCount:N0} 笔\n静态界面文字：{meta.StaticTextCount:N0} 笔\n简体字体：a00 / b00 / c00（共 3 套）\n\n现在您可以应用简体中文补丁至日服，或将整个工作文件夹打包分享给其他玩家。",
                "提取成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 提取失败：{ex.Message}");
            SaveOperationLogToFile("extract_tc_error");
            MessageBox.Show(this, $"提取国服语言包时发生错误：\n\n{ex.Message}", "提取失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, "待命中");
        }
    }

    private async void BtnApplyPatch_Click(object sender, RoutedEventArgs e)
    {
        if (_localPack == null)
        {
            MessageBox.Show(this, "尚未找到本机语言包，请先提取国服语言包。", "无法运行", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string jpPath = TxtJpPath.Text.Trim();
        if (GamePathHelper.ResolveJpDataDir(jpPath) == null)
        {
            MessageBox.Show(this, "请先选择有效的日服游戏文件夹（AZUPRO_JP 或 AzurPromiliaJP_Data）。", "找不到日服文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string msg = $"即将把本机简体语言包（版本 {_localPack.ResourceVersion}）应用至日服游戏：\n{jpPath}\n\n" +
                     "? 应用前会自动备份所有即将变动的日服原版文件至本工具工作文件夹。\n" +
                     "? 采用等长与原 CRC32 配平技术，不会修改任何游戏清单档。\n" +
                     "? 请确认日服游戏与启动器皆已完全关闭。\n\n确定要开始应用吗？";

        if (MessageBox.Show(this, msg, "确认应用简体中文补丁", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SaveConfig();
        SetBusy(true, "正在运行日服简体中文化…");
        AppendLog($"=== 开始应用简体中文补丁至日服：{jpPath} ===");

        try
        {
            await _patchService.ApplyPatchAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = "日服简体中文化应用完成！";
            RefreshJpStatusAsync();
            SaveOperationLogToFile("apply_jp");
            MessageBox.Show(this,
                "日服简体中文化已全部应用并通过完整性与 CRC32 校验！\n原版文件已安全备份於工作文件夹的 Backup 目录中。\n\n提醒：日後游戏大型更新前，建议先使用本工具「还原为日文原版」。",
                "应用成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 应用补丁失败：{ex.Message}");
            SaveOperationLogToFile("apply_jp_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"应用简体中文补丁时发生错误：\n\n{ex.Message}", "应用失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, "待命中");
        }
    }

    private async void BtnRestoreJp_Click(object sender, RoutedEventArgs e)
    {
        string jpPath = TxtJpPath.Text.Trim();
        if (GamePathHelper.ResolveJpDataDir(jpPath) == null)
        {
            MessageBox.Show(this, "请先选择有效的日服游戏文件夹。", "找不到日服文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(this,
                $"确定要将以下日服游戏文件夹还原为日文原版吗？\n{jpPath}\n\n还原前会先校验备份文件的 SHA-256 完整性，还原完成後将清除备份目录。",
                "确认还原为日文原版", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SetBusy(true, "正在还原日服原版文件…");
        AppendLog($"=== 开始还原日服原版文件：{jpPath} ===");

        try
        {
            await _patchService.RestoreAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = "已还原为日文原版！";
            RefreshJpStatusAsync();
            SaveOperationLogToFile("restore_jp");
            MessageBox.Show(this, "日服游戏文件已完整还原为日文原版并通过哈希验证！", "还原成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 还原失败：{ex.Message}");
            SaveOperationLogToFile("restore_jp_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"还原日服文件时发生错误：\n\n{ex.Message}", "还原失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, "待命中");
        }
    }

    private async void BtnVerifyJp_Click(object sender, RoutedEventArgs e)
    {
        string jpPath = TxtJpPath.Text.Trim();
        SetBusy(true, "正在检查文件与 CRC32 完整性…");
        AppendLog($"=== 开始检查日服文件完整性：{jpPath} ===");

        try
        {
            var errors = await _patchService.VerifyJpIntegrityAsync(jpPath, CreateProgressReporter());
            if (errors.Count == 0)
            {
                MessageBox.Show(this, "所有已应用补丁的日服文件皆通过文件大小、整包 CRC32 与全部分段 CRC32 校验！",
                    "完整性检查通过", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(this, $"检查发现 {errors.Count} 项异常：\n\n" + string.Join("\n", errors.Take(10)),
                    "完整性检查异常", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 检查失败：{ex.Message}");
            MessageBox.Show(this, $"运行完整性检查时发生错误：\n\n{ex.Message}", "检查失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, "待命中");
        }
    }

    private async void BtnApplyNoFog_Click(object sender, RoutedEventArgs e)
    {
        string jpPath = TxtJpPath.Text.Trim();
        if (GamePathHelper.ResolveJpDataDir(jpPath) == null)
        {
            MessageBox.Show(this, "请先选择有效的日服游戏文件夹（AZUPRO_JP 或 AzurPromiliaJP_Data）。", "找不到日服文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string msg = $"即将对以下日服游戏文件夹应用「去除角色虚化（反虚化）」：\n{jpPath}\n\n" +
                     "? 动态定位并移除一般镜头、战斗镜头与技能演出镜头的近距离虚化效果。\n" +
                     "? 应用前会自动备份所有修改到的原版文件至工作文件夹的 Backup_NoFog 目录。\n" +
                     "? 采用等长原 CRC32 配平技术，与简体中文化补丁互不冲突。\n" +
                     "? 请确认日服游戏与启动器皆已完全关闭。\n\n确定要开始应用吗？";

        if (MessageBox.Show(this, msg, "确认应用去除虚化", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SaveConfig();
        SetBusy(true, "正在运行日服去除角色虚化…");
        AppendLog($"=== 开始应用日服去除角色虚化：{jpPath} ===");

        try
        {
            var result = await _noFogService.ApplyNoFogAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            RefreshJpStatusAsync();
            SaveOperationLogToFile("apply_nofog");

            if (result.AlreadyFullyApplied)
            {
                TxtStage.Text = "全部镜头封包均已处於去除虚化状态！";
                string backupNote = result.TotalBackupFileCount > 0
                    ? $"已保留 {result.TotalBackupFileCount} 个未更动封包的原版备份於 Backup_NoFog。"
                    : "目前无本机 Backup_NoFog 备份；若日後需恢复原版虚化，请透过日服启动器运行「修复游戏文件」。";
                MessageBox.Show(this,
                    $"扫描完成！目前日服游戏中全部 {result.AlreadyAppliedFileCount} 个镜头封包（{result.AlreadyAppliedSegmentCount} 个分段 / {result.AlreadyAppliedObjectCount} 个摄影机元件）均已处於去除虚化状态，且 100% 通过 CRC32 校验，无须重复修改！\n\n" +
                    "（因工具采用原 CRC32 配平技术，游戏增量更新会直接沿用未变动的镜头分段，去虚化效果仍持续生效。）\n\n" +
                    backupNote,
                    "已是去除虚化状态", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                TxtStage.Text = "去除角色虚化应用完成！";
                string alreadyLine = result.AlreadyAppliedSegmentCount > 0
                    ? $"\n已维持去虚化：{result.AlreadyAppliedFileCount} 个封包（{result.AlreadyAppliedSegmentCount} 个分段）"
                    : "";
                MessageBox.Show(this,
                    $"日服「去除角色虚化」已全部应用并通过完整性与 CRC32 校验！\n\n" +
                    $"本次修改封包：{result.NewlyPatchedFileCount} 个（{result.NewlyPatchedSegmentCount} 个分段 / {result.NewlyPatchedObjectCount} 个摄影机元件）" +
                    alreadyLine +
                    $"\n原版备份保护：{result.TotalBackupFileCount} 个文件（Backup_NoFog）\n\n" +
                    "提醒：日後游戏大型更新前，建议先运行「还原虚化」。",
                    "应用成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 应用去除虚化失败：{ex.Message}");
            SaveOperationLogToFile("apply_nofog_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"应用去除虚化时发生错误：\n\n{ex.Message}", "应用失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, "待命中");
        }
    }

    private async void BtnRestoreNoFog_Click(object sender, RoutedEventArgs e)
    {
        string jpPath = TxtJpPath.Text.Trim();
        if (GamePathHelper.ResolveJpDataDir(jpPath) == null)
        {
            MessageBox.Show(this, "请先选择有效的日服游戏文件夹。", "找不到日服文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(this,
                $"确定要还原以下日服游戏文件夹的原版虚化效果吗？\n{jpPath}\n\n还原前会先校验 Backup_NoFog 备份档的 SHA-256 完整性，还原完成後将清除 Backup_NoFog 目录（不会影响简体中文化补丁）。",
                "确认还原虚化", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SetBusy(true, "正在还原日服原版虚化效果…");
        AppendLog($"=== 开始还原日服原版虚化效果：{jpPath} ===");

        try
        {
            await _noFogService.RestoreNoFogAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = "已还原为日服原版虚化效果！";
            RefreshJpStatusAsync();
            SaveOperationLogToFile("restore_nofog");
            MessageBox.Show(this, "日服镜头文件已完整还原为原版并通过哈希验证！", "还原成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 还原虚化失败：{ex.Message}");
            SaveOperationLogToFile("restore_nofog_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"还原虚化时发生错误：\n\n{ex.Message}", "还原失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, "待命中");
        }
    }

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TxtLog.Text))
            Clipboard.SetText(TxtLog.Text);
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        TxtLog.Clear();
    }

    private void PathTextBox_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void TcPathTextBox_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0 && Directory.Exists(files[0]))
        {
            TxtTcPath.Text = files[0];
            SaveConfig();
        }
    }

    private void JpPathTextBox_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0 && Directory.Exists(files[0]))
        {
            TxtJpPath.Text = files[0];
            SaveConfig();
        }
    }
}
