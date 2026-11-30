using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AzurPromiliaJP2TC.Core;
using Microsoft.Win32;

namespace AzurPromiliaJP2TC.Services;

/// <summary>
/// 遊戲路徑自動辨識、版本偵測、程序佔用檢查與雜湊工具。
/// </summary>
public static class GamePathHelper
{
    public static string AppVersion
    {
        get
        {
            var attr = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (!string.IsNullOrWhiteSpace(attr?.InformationalVersion))
            {
                string raw = attr.InformationalVersion.Split('+')[0];
                return raw.StartsWith('v') ? raw : "v" + raw;
            }
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"v{v.Major}.{v.Minor}" : "v1.2";
        }
    }

    public static string WorkDir => AppContext.BaseDirectory.TrimEnd('\\', '/');
    public static string LanguagePackDir => Path.Combine(WorkDir, "LanguagePack");
    public static string BackupDir => Path.Combine(WorkDir, "Backup");
    public static string NoFogBackupDir => Path.Combine(WorkDir, "Backup_NoFog");
    public static string ConfigPath => Path.Combine(WorkDir, "config.json");
    public static string LogsDir => Path.Combine(WorkDir, "logs");

    /// <summary>
    /// 支援使用者選取港台服根目錄（AzurPromilia_TC_game）或直接選取資料夾（AzurPromilia_Data）。
    /// </summary>
    public static (string RootDir, string DataDir)? ResolveTcDataDir(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !Directory.Exists(inputPath))
            return null;

        string full = Path.GetFullPath(inputPath).TrimEnd('\\', '/');
        if (IsValidDataDir(full) && !Path.GetFileName(full).Equals("AzurPromiliaJP_Data", StringComparison.OrdinalIgnoreCase))
        {
            string parent = Directory.GetParent(full)?.FullName ?? full;
            return (parent, full);
        }

        string direct = Path.Combine(full, "AzurPromilia_Data");
        if (IsValidDataDir(direct))
            return (full, direct);

        // Also support selecting launcher parent folder containing AzurPromilia_TC_game
        string nested = Path.Combine(full, "AzurPromilia_TC_game", "AzurPromilia_Data");
        if (IsValidDataDir(nested))
            return (Path.Combine(full, "AzurPromilia_TC_game"), nested);

        return null;
    }

    /// <summary>
    /// 支援使用者選取日服根目錄（AZUPRO_JP）或直接選取資料夾（AzurPromiliaJP_Data）。
    /// </summary>
    public static (string RootDir, string DataDir)? ResolveJpDataDir(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !Directory.Exists(inputPath))
            return null;

        string full = Path.GetFullPath(inputPath).TrimEnd('\\', '/');
        if (IsValidDataDir(full) &&
            (Path.GetFileName(full).Equals("AzurPromiliaJP_Data", StringComparison.OrdinalIgnoreCase) ||
             File.Exists(Path.Combine(Directory.GetParent(full)?.FullName ?? "", "AzurPromiliaJP.exe"))))
        {
            string parent = Directory.GetParent(full)?.FullName ?? full;
            return (parent, full);
        }

        string direct = Path.Combine(full, "AzurPromiliaJP_Data");
        if (IsValidDataDir(direct))
            return (full, direct);

        string nested = Path.Combine(full, "AZUPRO_JP", "AzurPromiliaJP_Data");
        if (IsValidDataDir(nested))
            return (Path.Combine(full, "AZUPRO_JP"), nested);

        return null;
    }

    private static bool IsValidDataDir(string dir) =>
        Directory.Exists(dir) &&
        File.Exists(Path.Combine(dir, "resources.assets")) &&
        Directory.Exists(Path.Combine(dir, ".res")) &&
        Directory.Exists(Path.Combine(dir, "StreamingAssets", ".res"));

    public static (string ResourceVersion, string BuiltinVersion) DetectGameVersions(string dataDir)
    {
        string resVer = "";
        string[] pkgs = { "raw_base_package", "raw_streaming_package", "default_package" };
        long bestRes = -1;
        foreach (string pkg in pkgs)
        {
            string? mf = YooManifest.FindLatestUpdateManifestPath(dataDir, pkg);
            if (mf == null) continue;
            var m = Regex.Match(Path.GetFileNameWithoutExtension(mf), @"_(\d+)$");
            if (m.Success && long.TryParse(m.Groups[1].Value, out long v) && v > bestRes)
            {
                bestRes = v;
                resVer = m.Groups[1].Value;
            }
        }

        string builtinVer = "";
        long bestBuiltin = -1;
        foreach (string pkg in new[] { "default_package", "static_package" })
        {
            string? mf = YooManifest.FindBuiltinManifestPath(dataDir, pkg);
            if (mf == null) continue;
            var m = Regex.Match(Path.GetFileNameWithoutExtension(mf), @"_(\d+)$");
            if (m.Success && long.TryParse(m.Groups[1].Value, out long v) && v > bestBuiltin)
            {
                bestBuiltin = v;
                builtinVer = m.Groups[1].Value;
            }
        }

        return (resVer, builtinVer);
    }

    public static string? AutoDetectInstallFolder(bool isJp)
    {
        var roots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRoot(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                string full = Path.GetFullPath(p.Trim().Trim('"')).TrimEnd('\\', '/');
                if (full.StartsWith(@"\\")) return;
                if (Directory.Exists(full) && seenRoots.Add(full))
                    roots.Add(full);
            }
            catch { }
        }

        // 1. Check sibling / parent folders of working directory
        string? parent = Directory.GetParent(WorkDir)?.FullName;
        string? grandParent = parent != null ? Directory.GetParent(parent)?.FullName : null;
        AddRoot(parent);
        AddRoot(grandParent);

        // 2. Check Windows Registry uninstall entries (read-only)
        var regMatch = new Regex(@"Azur.?Promilia|AZUPRO|蓝色星原|藍色星原|アズールプロミリア", RegexOptions.IgnoreCase);
        var hives = new (RegistryKey Root, string SubKey)[]
        {
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, subKeyPath) in hives)
        {
            try
            {
                using var key = hive.OpenSubKey(subKeyPath);
                if (key == null) continue;
                foreach (string subName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var item = key.OpenSubKey(subName);
                        if (item == null) continue;
                        string? dispName = item.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(dispName) || !regMatch.IsMatch(dispName)) continue;

                        if (item.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                        {
                            AddRoot(loc);
                            AddRoot(Directory.GetParent(loc.TrimEnd('\\', '/'))?.FullName);
                        }
                        if (item.GetValue("DisplayIcon") is string icon && !string.IsNullOrWhiteSpace(icon))
                        {
                            string exePath = icon.Split(',')[0].Trim().Trim('"');
                            string? exeDir = Path.GetDirectoryName(exePath);
                            AddRoot(exeDir);
                            AddRoot(exeDir != null ? Directory.GetParent(exeDir)?.FullName : null);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 3. Check all ready fixed drives and standard Program Files folders
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                    AddRoot(drive.RootDirectory.FullName);
            }
            catch { }
        }
        AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

        string[] relatives = isJp
            ? new[]
            {
                "",
                "AZUPRO_JP",
                @"YostarGames\AZUPRO_JP",
                @"Games\YostarGames\AZUPRO_JP",
                @"Game\YostarGames\AZUPRO_JP",
                @"Games\AZUPRO_JP",
                @"Game\AZUPRO_JP"
            }
            : new[]
            {
                "",
                "AzurPromilia_TC_game",
                @"AzurPromilia_TC\AzurPromilia_TC_game",
                @"YostarGames\AzurPromilia_TC_game",
                @"Games\AzurPromilia_TC\AzurPromilia_TC_game",
                @"Game\AzurPromilia_TC\AzurPromilia_TC_game",
                @"Games\AzurPromilia_TC_game",
                @"Game\AzurPromilia_TC_game"
            };

        var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string r in roots)
        {
            foreach (string rel in relatives)
            {
                string cand = string.IsNullOrEmpty(rel) ? r : Path.Combine(r, rel);
                if (!seenCandidates.Add(cand)) continue;
                var resolved = isJp ? ResolveJpDataDir(cand) : ResolveTcDataDir(cand);
                if (resolved != null) return resolved.Value.RootDir;
            }
        }
        return null;
    }

    public static void AssertJpGameNotRunning()
    {
        foreach (string procName in new[] { "AzurPromiliaJP", "AzurPromiliaJP_Gamelauncher" })
        {
            var procs = Process.GetProcessesByName(procName);
            try
            {
                if (procs.Length > 0)
                    throw new InvalidOperationException($"偵測到日服遊戲或啟動器正在執行（{procName}.exe），請先完全關閉遊戲與系統匣背景程式後再操作。");
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
    }

    public static void AssertFreeDiskSpace(string targetDir, long requiredBytes)
    {
        if (requiredBytes <= 0) return;
        string full = Path.GetFullPath(targetDir);
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return;

        var drive = new DriveInfo(root);
        long needed = requiredBytes + 64L * 1024 * 1024;
        if (drive.AvailableFreeSpace < needed)
        {
            long needMb = (long)Math.Ceiling(needed / (1024.0 * 1024.0));
            long availMb = drive.AvailableFreeSpace / (1024 * 1024);
            throw new IOException($"磁碟空間不足（{drive.Name}）：需要約 {needMb:N0} MB，目前僅剩 {availMb:N0} MB。");
        }
    }

    public static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    public static string ComputeBytesSha256(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string GetSafeChildPath(string rootDir, string relativePath)
    {
        string baseFull = Path.GetFullPath(rootDir).TrimEnd('\\', '/');
        string combined = Path.GetFullPath(Path.Combine(baseFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"非法相對路徑：{relativePath}");
        return combined;
    }
}
