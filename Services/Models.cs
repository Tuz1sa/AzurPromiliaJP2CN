using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;

namespace AzurPromiliaJP2TC.Services;

public sealed class AppConfig
{
    public string? LastTcGamePath { get; set; }
    public string? LastJpGamePath { get; set; }
}

public sealed class LanguagePackMetadata
{
    public int FormatVersion { get; set; } = 1;
    public string SourceRegion { get; set; } = "TC";
    public string ResourceVersion { get; set; } = "";
    public string BuiltinVersion { get; set; } = "";
    public DateTimeOffset ExtractedAt { get; set; }
    public int LanguageTableCount { get; set; }
    public int TotalRowCount { get; set; }
    public int UniqueStringCount { get; set; }
    public int StaticTextCount { get; set; }
    public bool HasBuiltInLangCsv { get; set; }
    public bool HasUpdatableBuiltInLangCsv { get; set; }
    public bool HasFonts { get; set; }
    public Dictionary<string, string> FileSha256 { get; set; } = new();
}

public sealed class BackupFileRecord
{
    public string RelativePath { get; set; } = "";
    public long OriginalSize { get; set; }
    public string OriginalSha256 { get; set; } = "";
    public uint? OriginalCrc32 { get; set; }
    public string PatchedSha256 { get; set; } = "";
}

public sealed class BackupManifest
{
    public int FormatVersion { get; set; } = 1;
    public string JpDataDir { get; set; } = "";
    public string JpResourceVersion { get; set; } = "";
    public string JpBuiltinVersion { get; set; } = "";
    public string AppliedPackVersion { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool CommitCompleted { get; set; }
    public List<BackupFileRecord> Files { get; set; } = new();
}

public enum JpPatchState
{
    NotSelected,
    InvalidFolder,
    Original,
    Patched,
    PatchedDifferentPack,
    GameUpdatedSinceBackup,
    IncompleteOrMixed
}

public sealed class JpInstallInspection
{
    public JpPatchState State { get; set; }
    public string JpRootDir { get; set; } = "";
    public string JpDataDir { get; set; } = "";
    public string ResourceVersion { get; set; } = "";
    public string BuiltinVersion { get; set; } = "";
    public bool HasBackup { get; set; }
    public string BackupJpVersion { get; set; } = "";
    public string AppliedPackVersion { get; set; } = "";
    public DateTimeOffset? BackupTime { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class NoFogBackupManifest
{
    public int FormatVersion { get; set; } = 1;
    public string JpDataDir { get; set; } = "";
    public string JpResourceVersion { get; set; } = "";
    public string JpBuiltinVersion { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool CommitCompleted { get; set; }
    public int PatchedSegmentCount { get; set; }
    public int PatchedObjectCount { get; set; }
    public List<BackupFileRecord> Files { get; set; } = new();
}

public enum JpNoFogState
{
    NotSelected,
    InvalidFolder,
    Original,
    Applied,
    AppliedWithoutBackup,
    GameUpdatedSinceBackup,
    IncompleteOrMixed
}

public sealed class JpNoFogInspection
{
    public JpNoFogState State { get; set; }
    public string JpRootDir { get; set; } = "";
    public string JpDataDir { get; set; } = "";
    public string ResourceVersion { get; set; } = "";
    public string BuiltinVersion { get; set; } = "";
    public bool HasBackup { get; set; }
    public string BackupJpVersion { get; set; } = "";
    public DateTimeOffset? BackupTime { get; set; }
    public int PatchedFileCount { get; set; }
    public int PatchedSegmentCount { get; set; }
    public int PatchedObjectCount { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class NoFogApplyResult
{
    public bool AlreadyFullyApplied { get; init; }
    public int NewlyPatchedFileCount { get; init; }
    public int NewlyPatchedSegmentCount { get; init; }
    public int NewlyPatchedObjectCount { get; init; }
    public int AlreadyAppliedFileCount { get; init; }
    public int AlreadyAppliedSegmentCount { get; init; }
    public int AlreadyAppliedObjectCount { get; init; }
    public int PreservedBackupFileCount { get; init; }
    public int TotalBackupFileCount { get; init; }
}

public sealed record OperationProgress(double Percent, string Stage, string? LogLine = null);

public sealed class ExtractedTableData
{
    public List<(ulong Hash, string Text)> Strings { get; init; } = new();
    public Dictionary<string, List<(long RowId, int StringIndex)>> Tables { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 精簡二進位 GZip 編解碼器：將港台服 357 張語言表與官方雜湊值壓縮保存為單一 ~2MB 檔案。
/// </summary>
public static class PortableTablePackIO
{
    private const uint Magic = 0x5054434Au; // "JCTP"
    private const int Version = 1;

    public static void WriteCompressed(string filePath, ExtractedTableData data)
    {
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        using var gz = new GZipStream(fs, CompressionLevel.Optimal);
        using var bw = new BinaryWriter(gz, Encoding.UTF8);

        bw.Write(Magic);
        bw.Write(Version);
        bw.Write(data.Strings.Count);
        foreach (var (h, text) in data.Strings)
        {
            bw.Write(h);
            bw.Write(text);
        }

        bw.Write(data.Tables.Count);
        foreach (var (tableName, rows) in data.Tables)
        {
            bw.Write(tableName);
            bw.Write(rows.Count);
            foreach (var (rowId, strIdx) in rows)
            {
                bw.Write(rowId);
                bw.Write(strIdx);
            }
        }
    }

    public static ExtractedTableData ReadCompressed(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var br = new BinaryReader(gz, Encoding.UTF8);

        if (br.ReadUInt32() != Magic)
            throw new InvalidDataException("語言包表格檔案格式不符。");
        int ver = br.ReadInt32();
        if (ver != Version)
            throw new InvalidDataException($"不支援的語言包表格版本：{ver}");

        int strCount = br.ReadInt32();
        var strings = new List<(ulong, string)>(strCount);
        for (int i = 0; i < strCount; i++)
        {
            ulong h = br.ReadUInt64();
            string s = br.ReadString();
            strings.Add((h, s));
        }

        int tblCount = br.ReadInt32();
        var tables = new Dictionary<string, List<(long, int)>>(tblCount, StringComparer.Ordinal);
        for (int t = 0; t < tblCount; t++)
        {
            string name = br.ReadString();
            int rc = br.ReadInt32();
            var rows = new List<(long, int)>(rc);
            for (int r = 0; r < rc; r++)
                rows.Add((br.ReadInt64(), br.ReadInt32()));
            tables[name] = rows;
        }

        return new ExtractedTableData { Strings = strings, Tables = tables };
    }
}
