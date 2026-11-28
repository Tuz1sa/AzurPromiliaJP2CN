# 《藍色星原：旅謠》日服繁體中文化工具（AzurPromiliaJP2TC）

為《藍色星原：旅謠》**日服（JP）PC 玩家**打造的繁體中文化桌面工具（`.NET 8` + `WPF`），可將日服遊戲內的文本、啟動文案、靜態介面文字與繁體字型一鍵替換為**TC 官方繁體中文**。

> [!WARNING]
> **免責聲明**：本工具僅修改本機遊戲資源檔，採用等長與原 CRC32 配平方案，不會修改遊戲清單檔與執行檔，但**修改客戶端可能違反服務條款，封號風險請自行承擔**，亦不保證對所有後續大型改版永久相容。如遇異常或遊戲大型更新前，請務必使用本工具內建的「還原為日文原版」功能恢復原檔。

---

## 主要特色

- **繁體中文遊戲體驗**：套用港台服官方繁體中文（`cht`）語言表、啟動內建文案、靜態介面文字與完整繁體字型，不更動啟動器。
- **獨立工作資料夾設計，免下載雙端即可分享**：可從 TC 服主程式提取僅約 **20 MB** 的可攜式語言包（`LanguagePack/`），其他玩家直接下載含語言包的發行版即可一鍵套用，無須下載數十 GB 的港台服完整主程式。
- **不改清單、等長、原 CRC32 配平**：所有被修改的 `.r` 資源封包均維持**與日服原版完全一致的檔案大小、整包 CRC32 與全部分段 CRC32**，不更動任何 YooAsset 清單（`.bytes` / `.hash`）。
- **安全備份與一鍵還原**：套用前自動先將所有即將異動的日服原版檔案備份至工作資料夾的 `Backup/` 並紀錄 SHA-256；寫入階段採用原子替換，若中途失敗自動回滾。
- **動態定位，適應後續更新**：動態解析雙端最新 YooAsset 清單定位檔案。

<details>
<summary>📷 點此展開查看工具介面截圖</summary>

<br/>

![工具介面截圖](docs/screenshot.png)

</details>

---

## 系統與執行環境需求

- **作業系統**：Windows 10 / Windows 11（64 位元）
- **執行環境**：[.NET 8 Desktop Runtime（Windows 桌面執行階段 x64）](https://dotnet.microsoft.com/zh-tw/download/dotnet/8.0)
  - 若電腦尚未安裝，請於 Microsoft 官方頁面下載 **「.NET 桌面執行階段 8.0.x (x64)」** 安裝後即可直接開啟工具。

---

## 下載方式

請前往本專案的 [Github Release](https://github.com/idiotbaka/AzurPromiliaJP2TC/releases) 頁面下載最新 **Latest** 發行壓縮檔。每次發行會提供兩種版本，請依自身需求擇一下載：

| 壓縮檔名稱                                      | 內容說明                                                                                  | 適合對象                                                                 |
| ----------------------------------------------- | ----------------------------------------------------------------------------------------- | ------------------------------------------------------------------------ |
| **`AzurPromiliaJP2TC-v1.1-Full-TCXXXXXXX.zip`** | 內含工具主程式 ＋ **已提取好的 TC 服繁體語言包**（檔名末段數字 `XXXXXXX` 為資源版本號） | **多數日服玩家（推薦）**，解壓縮即可直接一鍵繁中化，無須下載港台服主程式 |
| **`AzurPromiliaJP2TC-v1.1-ToolOnly.zip`**       | 僅含工具主程式（**不含** `LanguagePack`）                                                 | 本機已安裝港台服主程式、想自行提取最新版語言包的玩家                     |

> [!NOTE]
> 本專案原始碼倉庫不包含任何遊戲本體資源或語言包檔案；若只想直接使用，請從 **Releases** 下載打包好的壓縮檔。

---

## 使用教學

### 情境 A：直接套用繁體中文補丁（已下載 `Full` 含語言包版本）

1. 將下載的 `AzurPromiliaJP2TC-v1.1-Full-TCxxxxxxx.zip` **完整解壓縮**到任意獨立資料夾（請勿直接在壓縮軟體內點開執行，並保持 `LanguagePack` 資料夾與 `.exe` 在同一層）。
2. **完全關閉日服遊戲主程式與啟動器**（包含右下角系統匣中的背景程式）。
3. 雙擊開啟 **`AzurPromiliaJP2TC.exe`**。
4. 確認上方「① TC 服語言包管理」已顯示綠色徽章 **`已就緒｜版本 xxxxxxx`**。
5. 在下方「② 日服繁體中文化與還原」確認**日服遊戲資料夾**路徑（工具會嘗試自動偵測，若未偵測到可點選「瀏覽…」選取 `AZUPRO_JP` 或 `AzurPromiliaJP_Data`，或直接將資料夾拖放進輸入框）。
6. 點選 **「套用繁體中文補丁」**，等待進度條跑完並顯示完成提示後，即可正常啟動遊玩。

### 情境 B：還原為日文原版 / 檢查檔案完整性

- **還原為日文原版**：完全關閉日服遊戲與啟動器 → 開啟工具 → 點選 **「還原為日文原版」**。工具會先驗證 `Backup/` 內原版備份的 SHA-256，全部安全還原後即恢復乾淨原版。
- **檢查檔案完整性**：套用補丁後隨時可點選 **「檢查檔案完整性」**，即時核對全部檔案大小、整包 CRC32 與分段 CRC32 是否與日服原版清單 100% 相符。

> [!TIP]
> **遊戲更新前**，建議先點選「還原為日文原版」，待日服官方啟動器更新完成後，再重新套用新版語言包。

### 情境 C：日後遊戲更新時，如何自行提取更新語言包？

當遊戲推出新版本、新增劇情或活動文本時，你可以選擇**等待本專案 Releases 發布新版 `Full` 語言包**，或者**自行從已更新的港台服主程式重新提取**：

1. 先將本機的 TC 服遊戲更新至最新版本。
2. 開啟 **`AzurPromiliaJP2TC.exe`**。
3. 在「① TC 服語言包管理」選擇港台服遊戲資料夾（`AzurPromilia_TC_game` 或 `AzurPromilia_Data`）。
4. 點選 **「提取 TC 服語言包」**（若本機已有舊版語言包，按鈕會顯示 **「重新提取並覆寫語言包」**，確認後即會以原子替換覆寫更新 `LanguagePack/`，並於畫面更新顯示最新資源版本號）。
5. 回到下方「② 日服繁體中文化與還原」，點選 **「套用繁體中文補丁」** 即可（若日服先前已套用舊版補丁，工具會自動先從原版備份恢復基準再套用新版）。
6. 若想分享給其他日服朋友：確認工作資料夾中有 `LanguagePack/`，並**排除**你個人的 `Backup/`、`logs/` 與 `config.json` 後，將其餘檔案壓縮分享即可。

---

## 專案結構

```text
AzurPromiliaJP2TC/
├─ AzurPromiliaJP2TC.csproj      # .NET 8 WPF 專案檔
├─ App.xaml / App.xaml.cs        # 應用程式樣式與主題資源
├─ MainWindow.xaml / .xaml.cs    # 台灣繁體中文圖形操作介面
├─ Resources/
│  └─ mmap_keys.bin              # MMap 密鑰流基礎表
├─ Core/
│  ├─ Crc32Util.cs               # Slicing-by-8 CRC32 與 GF(2) 矩陣/線性基配平
│  ├─ YooManifest.cs             # YooAsset 2.3.1 二進位清單解析與校驗
│  ├─ MmapCodec.cs               # MMap 加密資源加解密器
│  ├─ VStringPoolCodec.cs        # 字串池解析、質數桶求解與等長重建
│  ├─ LanguageTableCodec.cs      # LRGB1001 語言表解析、替換與條目對 CRC 配平
│  ├─ Lz4Codec.cs                # 純 C# LZ4 區塊解壓縮與 HC 雜湊鏈壓縮
│  ├─ UnityBundleCodec.cs        # UnityFS + UnityCN 封包解包與固定槽位重打包
│  └─ SerializedFileCodec.cs     # Unity SerializedFile v22 與 Font/TMP/CSV/StaticText 編輯器
└─ Services/
   ├─ Models.cs                  # 設定檔、語言包與備份清單資料結構（含 GZip 壓縮表格式）
   ├─ GamePathHelper.cs          # 遊戲路徑自動偵測、版本辨識與程序佔用檢查
   ├─ LanguagePackService.cs     # 港台服語言包提取與完整性驗證服務
   └─ JpPatchService.cs          # 日服備份、補丁套用、回滾、還原與校驗服務
```

---

## 從原始碼建置

需要安裝 **.NET 8 SDK**：

```powershell
# 建置 Release 版本
dotnet build -c Release

# 發佈至獨立工作資料夾
dotnet publish -c Release -o .\publish
```

---

## 致謝

- 感謝開源專案 [Azur-Promilia-Chinese-Translation-Script](https://github.com/xiayuan0817/Azur-Promilia-Chinese-Translation-Script) 提供的資源結構研究、等長替換與 GF(2) CRC32 配平思路參考。
- 遊戲相關資產與文本版權歸原開發商與發行商所有，本專案僅提供開源工具程式碼。
