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

        Title = $"《藍色星原：旅謠》日服繁體中文化工具 {GamePathHelper.AppVersion}";
        TxtAppVersion.Text = GamePathHelper.AppVersion;
        TxtWorkDir.Text = $"工作資料夾：{GamePathHelper.WorkDir}";
        LoadSavedConfigAndAutoDetect();
        RefreshLocalPackStatus();
        RefreshJpStatusAsync();
        AppendLog($"工具 {GamePathHelper.AppVersion} 已啟動，請確認語言包與日服遊戲資料夾狀態。");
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
            if (string.IsNullOrWhiteSpace(tcPath) || GamePathHelper.ResolveTcDataDir(tcPath) == null)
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
                $"已就緒｜版本 {_localPack.ResourceVersion}", "Success");
            TxtLocalPackDetail.Text =
                $"目前本機語言包版本：資源版本 {_localPack.ResourceVersion}（內建 {_localPack.BuiltinVersion}）\n" +
                $"內含 {_localPack.LanguageTableCount} 張語言表（共 {_localPack.TotalRowCount:N0} 筆文字、{_localPack.StaticTextCount:N0} 筆靜態介面文字）與 3 套繁體字型｜提取時間：{_localPack.ExtractedAt:yyyy/MM/dd HH:mm}";
            BtnExtractTc.Content = "重新提取並覆寫語言包";
        }
        else
        {
            SetBadge(BadgeLocalPack, TxtLocalPackBadge,
                err != null ? "本機語言包異常" : "尚未提取本機語言包",
                err != null ? "Danger" : "Warning");
            TxtLocalPackDetail.Text = err ??
                "工作資料夾中尚未找到本機語言包。請於下方選擇港台服遊戲資料夾進行提取，或直接將已提取好的 LanguagePack 資料夾放入本工具工作目錄中。";
            BtnExtractTc.Content = "提取港台服語言包";
        }
        UpdateButtonStates();
    }

    private async void RefreshJpStatusAsync()
    {
        string path = TxtJpPath.Text.Trim();
        SetBadge(BadgeJpStatus, TxtJpStatusBadge, "偵測中…", "Info");
        SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "偵測中…", "Info");

        var (status, noFogStatus) = await Task.Run(() =>
            (_patchService.InspectJpInstallation(path), _noFogService.InspectJpNoFog(path)));
        _jpStatus = status;
        _noFogStatus = noFogStatus;

        switch (status.State)
        {
            case JpPatchState.NotSelected:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, "尚未選擇日服資料夾", "Info");
                TxtJpDetail.Text = "請選擇日服遊戲資料夾（AZUPRO_JP 或 AzurPromiliaJP_Data）。套用繁中補丁前會自動將日服原版檔案備份至工作資料夾的 Backup 目錄中。";
                break;
            case JpPatchState.InvalidFolder:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, "資料夾路徑無效", "Danger");
                TxtJpDetail.Text = status.Summary;
                break;
            case JpPatchState.Original:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, $"日文原版｜版本 {status.ResourceVersion}", "Info");
                TxtJpDetail.Text = status.Summary;
                break;
            case JpPatchState.Patched:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, $"已套用繁體中文｜語言包 {status.AppliedPackVersion}", "Success");
                TxtJpDetail.Text = status.Summary;
                break;
            case JpPatchState.PatchedDifferentPack:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, $"可更新補丁｜已套用 {status.AppliedPackVersion}", "Warning");
                TxtJpDetail.Text = status.Summary + "。點選「套用繁體中文補丁」將自動先從備份還原原版後，再重新套用新版語言包。";
                break;
            case JpPatchState.GameUpdatedSinceBackup:
            case JpPatchState.IncompleteOrMixed:
                SetBadge(BadgeJpStatus, TxtJpStatusBadge, "狀態需要注意", "Warning");
                TxtJpDetail.Text = status.Summary;
                break;
        }

        switch (noFogStatus.State)
        {
            case JpNoFogState.NotSelected:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "尚未選擇日服資料夾", "Info");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.InvalidFolder:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "資料夾路徑無效", "Danger");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.Original:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "去除虛化：未啟用", "Info");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.Applied:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, $"去除虛化：已套用（{noFogStatus.PatchedFileCount} 檔）", "Success");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.AppliedWithoutBackup:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "去除虛化：已生效（無本機備份）", "Success");
                TxtNoFogDetail.Text = noFogStatus.Summary;
                break;
            case JpNoFogState.GameUpdatedSinceBackup:
            case JpNoFogState.IncompleteOrMixed:
                SetBadge(BadgeNoFogStatus, TxtNoFogStatusBadge, "去除虛化：狀態需注意", "Warning");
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
            MessageBox.Show(this, $"無法開啟工作資料夾：{ex.Message}", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnBrowseTc_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇港台服遊戲資料夾（AzurPromilia_TC_game 或 AzurPromilia_Data）",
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
            Title = "選擇日服遊戲資料夾（AZUPRO_JP 或 AzurPromiliaJP_Data）",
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
        AppendLog("已重新偵測本機語言包與日服檔案狀態。");
    }

    private async void BtnExtractTc_Click(object sender, RoutedEventArgs e)
    {
        string tcPath = TxtTcPath.Text.Trim();
        if (GamePathHelper.ResolveTcDataDir(tcPath) == null)
        {
            MessageBox.Show(this,
                "請先選擇有效的港台服遊戲資料夾（例如 AzurPromilia_TC_game 或 AzurPromilia_Data）。",
                "找不到港台服資料夾", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_localPack != null)
        {
            var confirm = MessageBox.Show(this,
                $"本機工作資料夾中已存在語言包（資源版本 {_localPack.ResourceVersion}）。\n確定要從港台服重新提取並覆寫目前的本機語言包嗎？",
                "確認覆寫本機語言包", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        SaveConfig();
        SetBusy(true, "正在準備提取港台服語言包…");
        AppendLog($"=== 開始提取港台服語言包：{tcPath} ===");

        try
        {
            var meta = await _packService.ExtractFromTcAsync(tcPath, CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = $"提取完成（版本 {meta.ResourceVersion}）";
            RefreshLocalPackStatus();
            RefreshJpStatusAsync();
            SaveOperationLogToFile("extract_tc");
            MessageBox.Show(this,
                $"港台服語言包提取成功！\n\n資源版本：{meta.ResourceVersion}（內建 {meta.BuiltinVersion}）\n語言表文字：{meta.TotalRowCount:N0} 筆\n靜態介面文字：{meta.StaticTextCount:N0} 筆\n繁體字型：a00 / b00 / c00（共 3 套）\n\n現在您可以套用繁體中文補丁至日服，或將整個工作資料夾打包分享給其他玩家。",
                "提取成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[錯誤] 提取失敗：{ex.Message}");
            SaveOperationLogToFile("extract_tc_error");
            MessageBox.Show(this, $"提取港台服語言包時發生錯誤：\n\n{ex.Message}", "提取失敗", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show(this, "尚未找到本機語言包，請先提取港台服語言包。", "無法執行", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string jpPath = TxtJpPath.Text.Trim();
        if (GamePathHelper.ResolveJpDataDir(jpPath) == null)
        {
            MessageBox.Show(this, "請先選擇有效的日服遊戲資料夾（AZUPRO_JP 或 AzurPromiliaJP_Data）。", "找不到日服資料夾", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string msg = $"即將把本機繁體語言包（版本 {_localPack.ResourceVersion}）套用至日服遊戲：\n{jpPath}\n\n" +
                     "• 套用前會自動備份所有即將變動的日服原版檔案至本工具工作資料夾。\n" +
                     "• 採用等長與原 CRC32 配平技術，不會修改任何遊戲清單檔。\n" +
                     "• 請確認日服遊戲與啟動器皆已完全關閉。\n\n確定要開始套用嗎？";

        if (MessageBox.Show(this, msg, "確認套用繁體中文補丁", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SaveConfig();
        SetBusy(true, "正在執行日服繁體中文化…");
        AppendLog($"=== 開始套用繁體中文補丁至日服：{jpPath} ===");

        try
        {
            await _patchService.ApplyPatchAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = "日服繁體中文化套用完成！";
            RefreshJpStatusAsync();
            SaveOperationLogToFile("apply_jp");
            MessageBox.Show(this,
                "日服繁體中文化已全部套用並通過完整性與 CRC32 校驗！\n原版檔案已安全備份於工作資料夾的 Backup 目錄中。\n\n提醒：日後遊戲大型更新前，建議先使用本工具「還原為日文原版」。",
                "套用成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[錯誤] 套用補丁失敗：{ex.Message}");
            SaveOperationLogToFile("apply_jp_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"套用繁體中文補丁時發生錯誤：\n\n{ex.Message}", "套用失敗", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show(this, "請先選擇有效的日服遊戲資料夾。", "找不到日服資料夾", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(this,
                $"確定要將以下日服遊戲資料夾還原為日文原版嗎？\n{jpPath}\n\n還原前會先校驗備份檔案的 SHA-256 完整性，還原完成後將清除備份目錄。",
                "確認還原為日文原版", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SetBusy(true, "正在還原日服原版檔案…");
        AppendLog($"=== 開始還原日服原版檔案：{jpPath} ===");

        try
        {
            await _patchService.RestoreAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = "已還原為日文原版！";
            RefreshJpStatusAsync();
            SaveOperationLogToFile("restore_jp");
            MessageBox.Show(this, "日服遊戲檔案已完整還原為日文原版並通過雜湊驗證！", "還原成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[錯誤] 還原失敗：{ex.Message}");
            SaveOperationLogToFile("restore_jp_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"還原日服檔案時發生錯誤：\n\n{ex.Message}", "還原失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, "待命中");
        }
    }

    private async void BtnVerifyJp_Click(object sender, RoutedEventArgs e)
    {
        string jpPath = TxtJpPath.Text.Trim();
        SetBusy(true, "正在檢查檔案與 CRC32 完整性…");
        AppendLog($"=== 開始檢查日服檔案完整性：{jpPath} ===");

        try
        {
            var errors = await _patchService.VerifyJpIntegrityAsync(jpPath, CreateProgressReporter());
            if (errors.Count == 0)
            {
                MessageBox.Show(this, "所有已套用補丁的日服檔案皆通過檔案大小、整包 CRC32 與全部分段 CRC32 校驗！",
                    "完整性檢查通過", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(this, $"檢查發現 {errors.Count} 項異常：\n\n" + string.Join("\n", errors.Take(10)),
                    "完整性檢查異常", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[錯誤] 檢查失敗：{ex.Message}");
            MessageBox.Show(this, $"執行完整性檢查時發生錯誤：\n\n{ex.Message}", "檢查失敗", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show(this, "請先選擇有效的日服遊戲資料夾（AZUPRO_JP 或 AzurPromiliaJP_Data）。", "找不到日服資料夾", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string msg = $"即將對以下日服遊戲資料夾套用「去除角色虛化（反虛化）」：\n{jpPath}\n\n" +
                     "• 動態定位並移除一般鏡頭、戰鬥鏡頭與技能演出鏡頭的近距離虛化效果。\n" +
                     "• 套用前會自動備份所有修改到的原版檔案至工作資料夾的 Backup_NoFog 目錄。\n" +
                     "• 採用等長原 CRC32 配平技術，與繁體中文化補丁互不衝突。\n" +
                     "• 請確認日服遊戲與啟動器皆已完全關閉。\n\n確定要開始套用嗎？";

        if (MessageBox.Show(this, msg, "確認套用去除虛化", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SaveConfig();
        SetBusy(true, "正在執行日服去除角色虛化…");
        AppendLog($"=== 開始套用日服去除角色虛化：{jpPath} ===");

        try
        {
            var result = await _noFogService.ApplyNoFogAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            RefreshJpStatusAsync();
            SaveOperationLogToFile("apply_nofog");

            if (result.AlreadyFullyApplied)
            {
                TxtStage.Text = "全部鏡頭封包均已處於去除虛化狀態！";
                string backupNote = result.TotalBackupFileCount > 0
                    ? $"已保留 {result.TotalBackupFileCount} 個未更動封包的原版備份於 Backup_NoFog。"
                    : "目前無本機 Backup_NoFog 備份；若日後需恢復原版虛化，請透過日服啟動器執行「修復遊戲檔案」。";
                MessageBox.Show(this,
                    $"掃描完成！目前日服遊戲中全部 {result.AlreadyAppliedFileCount} 個鏡頭封包（{result.AlreadyAppliedSegmentCount} 個分段 / {result.AlreadyAppliedObjectCount} 個攝影機元件）均已處於去除虛化狀態，且 100% 通過 CRC32 校驗，無須重複修改！\n\n" +
                    "（因工具採用原 CRC32 配平技術，遊戲增量更新會直接沿用未變動的鏡頭分段，去虛化效果仍持續生效。）\n\n" +
                    backupNote,
                    "已是去除虛化狀態", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                TxtStage.Text = "去除角色虛化套用完成！";
                string alreadyLine = result.AlreadyAppliedSegmentCount > 0
                    ? $"\n已維持去虛化：{result.AlreadyAppliedFileCount} 個封包（{result.AlreadyAppliedSegmentCount} 個分段）"
                    : "";
                MessageBox.Show(this,
                    $"日服「去除角色虛化」已全部套用並通過完整性與 CRC32 校驗！\n\n" +
                    $"本次修改封包：{result.NewlyPatchedFileCount} 個（{result.NewlyPatchedSegmentCount} 個分段 / {result.NewlyPatchedObjectCount} 個攝影機元件）" +
                    alreadyLine +
                    $"\n原版備份保護：{result.TotalBackupFileCount} 個檔案（Backup_NoFog）\n\n" +
                    "提醒：日後遊戲大型更新前，建議先執行「還原虛化」。",
                    "套用成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[錯誤] 套用去除虛化失敗：{ex.Message}");
            SaveOperationLogToFile("apply_nofog_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"套用去除虛化時發生錯誤：\n\n{ex.Message}", "套用失敗", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show(this, "請先選擇有效的日服遊戲資料夾。", "找不到日服資料夾", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(this,
                $"確定要還原以下日服遊戲資料夾的原版虛化效果嗎？\n{jpPath}\n\n還原前會先校驗 Backup_NoFog 備份檔的 SHA-256 完整性，還原完成後將清除 Backup_NoFog 目錄（不會影響繁體中文化補丁）。",
                "確認還原虛化", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SetBusy(true, "正在還原日服原版虛化效果…");
        AppendLog($"=== 開始還原日服原版虛化效果：{jpPath} ===");

        try
        {
            await _noFogService.RestoreNoFogAsync(jpPath, checkRunningProcess: true, progress: CreateProgressReporter());
            ProgressBarMain.Value = 100;
            TxtStage.Text = "已還原為日服原版虛化效果！";
            RefreshJpStatusAsync();
            SaveOperationLogToFile("restore_nofog");
            MessageBox.Show(this, "日服鏡頭檔案已完整還原為原版並通過雜湊驗證！", "還原成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[錯誤] 還原虛化失敗：{ex.Message}");
            SaveOperationLogToFile("restore_nofog_error");
            RefreshJpStatusAsync();
            MessageBox.Show(this, $"還原虛化時發生錯誤：\n\n{ex.Message}", "還原失敗", MessageBoxButton.OK, MessageBoxImage.Error);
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
