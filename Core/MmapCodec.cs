using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AzurPromiliaJP2TC.Core;

/// <summary>
/// 遊戲 MMap 加密資源檔（vstring.bytes / table_data.bytes）解碼與編碼器。
/// 檔頭固定 4120 bytes（version=1, encLen=4112），內容採用 1 MB 週期旋轉密鑰流 XOR。
/// </summary>
public static class MmapCodec
{
    public const int HeaderSize = 4120;
    public const int Period = 256 * 4096; // 1,048,576 bytes
    private const string ExpectedHeaderSha256 = "c2598488f421f1922db45f965eb5426fb7d444bc86e59811e8106b9cdd4a5731";

    private static readonly Lazy<byte[]> KeyStream = new(LoadKeyStream);

    private static byte[] LoadKeyStream()
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("mmap_keys.bin", StringComparison.OrdinalIgnoreCase));
        if (resName is null)
            throw new InvalidOperationException("找不到內嵌資源 mmap_keys.bin。");

        using var s = asm.GetManifestResourceStream(resName)!;
        byte[] keys = new byte[4096];
        s.ReadExactly(keys);

        byte[] stream = new byte[Period];
        for (int block = 0; block < 256; block++)
        {
            int rot = keys[block];
            Buffer.BlockCopy(keys, rot, stream, block * 4096, 4096 - rot);
            Buffer.BlockCopy(keys, 0, stream, block * 4096 + (4096 - rot), rot);
        }
        return stream;
    }

    public static void ValidateHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize)
            throw new InvalidDataException("MMap 檔案長度不足 4120 bytes。");
        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(header);
        uint encLen = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4));
        if (ver != 1 || encLen != 4112)
            throw new InvalidDataException($"不支援的 MMap 檔頭版本：{ver} / {encLen}");

        string sha = Convert.ToHexString(SHA256.HashData(header.Slice(0, HeaderSize))).ToLowerInvariant();
        if (!string.Equals(sha, ExpectedHeaderSha256, StringComparison.Ordinal))
            throw new InvalidDataException($"MMap 加密檔頭已變更（SHA256={sha}），本工具目前尚未支援此新密鑰檔頭。");
    }

    public static byte[] Decode(ReadOnlySpan<byte> encrypted)
    {
        ValidateHeader(encrypted);
        byte[] ks = KeyStream.Value;
        int plainLen = encrypted.Length - HeaderSize;
        byte[] plain = new byte[plainLen];

        int pos = HeaderSize;
        int outPos = 0;
        while (outPos < plainLen)
        {
            int ksOff = pos % Period;
            int chunk = Math.Min(plainLen - outPos, Period - ksOff);
            XorBlock(encrypted.Slice(HeaderSize + outPos, chunk), ks.AsSpan(ksOff, chunk), plain.AsSpan(outPos, chunk));
            pos += chunk;
            outPos += chunk;
        }
        return plain;
    }

    public static byte[] DecodeFile(string path) => Decode(File.ReadAllBytes(path));

    public static byte[] Encode(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> originalHeader4120)
    {
        ValidateHeader(originalHeader4120);
        byte[] ks = KeyStream.Value;
        byte[] output = new byte[HeaderSize + plain.Length];
        originalHeader4120.Slice(0, HeaderSize).CopyTo(output);

        int pos = HeaderSize;
        int inPos = 0;
        while (inPos < plain.Length)
        {
            int ksOff = pos % Period;
            int chunk = Math.Min(plain.Length - inPos, Period - ksOff);
            XorBlock(plain.Slice(inPos, chunk), ks.AsSpan(ksOff, chunk), output.AsSpan(HeaderSize + inPos, chunk));
            pos += chunk;
            inPos += chunk;
        }
        return output;
    }

    private static void XorBlock(ReadOnlySpan<byte> src, ReadOnlySpan<byte> mask, Span<byte> dst)
    {
        var s64 = MemoryMarshal.Cast<byte, ulong>(src);
        var m64 = MemoryMarshal.Cast<byte, ulong>(mask);
        var d64 = MemoryMarshal.Cast<byte, ulong>(dst);
        for (int i = 0; i < s64.Length; i++)
            d64[i] = s64[i] ^ m64[i];
        int remStart = s64.Length * 8;
        for (int i = remStart; i < src.Length; i++)
            dst[i] = (byte)(src[i] ^ mask[i]);
    }
}
