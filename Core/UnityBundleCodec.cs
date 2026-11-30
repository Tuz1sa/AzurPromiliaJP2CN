using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AzurPromiliaJP2TC.Core;

public sealed record UnityBundleNode(string Name, uint Flags, byte[] Data);

public sealed record UnityOriginalBlock(long UncompressedOffset, int UncompressedSize, ushort Flags, byte[] CompressedData, byte[] UncompressedData);

public sealed class UnityBundleData
{
    public byte[] HeaderPrefix { get; init; } = Array.Empty<byte>();
    public int HeaderSizeFieldPos { get; init; }
    public byte[] EncHeader { get; init; } = Array.Empty<byte>();
    public byte[] UncompressedDataHash { get; init; } = new byte[16];
    public uint OriginalFlags { get; init; }
    public List<UnityBundleNode> Nodes { get; init; } = new();
    public List<UnityOriginalBlock> OriginalBlocks { get; init; } = new();
}

/// <summary>
/// UnityFS + UnityCN (flags &amp; 0x400) 資產封包解包、重打包與固定槽位 CRC32 配平器。
/// </summary>
public static class UnityBundleCodec
{
    // Verified Azur Promilia UnityCN encryption header SHA-256 (identical across JP and TC)
    private const string ExpectedEncHeaderHex =
        "0000000048EDBEAAA55CA0CBD6960C180BB50D39712E4D2A51364D2B4723607D605E3C3400" +
        "6AEA96AC429D18518FB23D4FF7AC3E4F712E4D2A51364D2B4723607D605E3C3400";

    // Verified Azur Promilia UnityCN nibble substitution table (index is identity 0..15)
    private static readonly int[] Sub = { 12, 15, 2, 11, 0, 12, 9, 6, 0, 14, 15, 15, 0, 9, 9, 12 };

    private static ReadOnlySpan<byte> UnityFsMagic => "UnityFS\0"u8;

    private static int GetShift(int idx) =>
        (Sub[idx & 3] + Sub[4 + ((idx >> 2) & 3)] + Sub[8 + ((idx >> 4) & 3)] + Sub[12 + ((idx >> 6) & 3)]) & 15;

    public static byte[] DecryptUnityCnLz4Block(ReadOnlySpan<byte> encrypted, int blockIndex, int uncompressedSize)
    {
        byte[] plain = encrypted.ToArray();
        int offset = 0;
        int bi = blockIndex;

        byte DecByte(int pos, ref int idx)
        {
            int b = GetShift(idx);
            byte c = plain[pos];
            byte v = (byte)((((c >> 4) - b) & 15) << 4 | (((c & 15) - b) & 15));
            plain[pos] = v;
            idx++;
            return v;
        }

        while (offset < plain.Length)
        {
            int idx = bi;
            byte token = DecByte(offset, ref idx);
            int pos = offset + 1;
            int high = token >> 4;
            int low = token & 15;
            if (high == 15)
            {
                byte v;
                do { v = DecByte(pos++, ref idx); high += v; } while (v == 255);
            }
            pos += high;
            if (pos < plain.Length)
            {
                DecByte(pos++, ref idx);
                DecByte(pos++, ref idx);
                if (low == 15)
                {
                    byte v;
                    do { v = DecByte(pos++, ref idx); } while (v == 255);
                }
            }
            offset = pos;
            bi++;
        }

        return Lz4Codec.DecompressBlock(plain, uncompressedSize);
    }

    public static byte[] EncryptUnityCnLz4Block(ReadOnlySpan<byte> plainLz4, int blockIndex)
    {
        byte[] outBuf = plainLz4.ToArray();
        int offset = 0;
        int bi = blockIndex;

        byte EncByte(int pos, ref int idx)
        {
            int b = GetShift(idx);
            byte v = outBuf[pos];
            outBuf[pos] = (byte)((((v >> 4) + b) & 15) << 4 | (((v & 15) + b) & 15));
            idx++;
            return v;
        }

        while (offset < plainLz4.Length)
        {
            int idx = bi;
            byte token = EncByte(offset, ref idx);
            int pos = offset + 1;
            int high = token >> 4;
            int low = token & 15;
            if (high == 15)
            {
                byte v;
                do { v = EncByte(pos++, ref idx); high += v; } while (v == 255);
            }
            pos += high;
            if (pos < plainLz4.Length)
            {
                EncByte(pos++, ref idx);
                EncByte(pos++, ref idx);
                if (low == 15)
                {
                    byte v;
                    do { v = EncByte(pos++, ref idx); } while (v == 255);
                }
            }
            offset = pos;
            bi++;
        }

        return outBuf;
    }

    public static UnityBundleData Unpack(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 48 || !raw[..8].SequenceEqual(UnityFsMagic))
            throw new InvalidDataException("檔案區段不是有效的 UnityFS 封包。");

        int p = 8;
        p += 4; // format version
        while (raw[p++] != 0) { } // unityVersion
        while (raw[p++] != 0) { } // unityRevision
        int headerSizePos = p;
        long fileSize = BinaryPrimitives.ReadInt64BigEndian(raw.Slice(p, 8)); p += 8;
        uint compInfoSize = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(p, 4)); p += 4;
        uint uncompInfoSize = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(p, 4)); p += 4;
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(p, 4)); p += 4;
        int headEnd = p;

        byte[] encHeader = Array.Empty<byte>();
        if ((flags & 0x400) != 0)
        {
            encHeader = raw.Slice(p, 70).ToArray();
            if (!string.Equals(Convert.ToHexString(encHeader), ExpectedEncHeaderHex, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("UnityCN 封包加密檔頭與預期不符。");
            p += 70;
        }

        p = (p + 15) & ~15; // align 16
        int infoStart = (flags & 0x80) != 0 ? (int)(fileSize - compInfoSize) : p;
        ReadOnlySpan<byte> compInfo = raw.Slice(infoStart, (int)compInfoSize);
        byte[] info = (flags & 0x3F) switch
        {
            0 => compInfo.ToArray(),
            2 or 3 => Lz4Codec.DecompressBlock(compInfo, (int)uncompInfoSize),
            _ => throw new NotSupportedException($"不支援的 UnityFS blocksInfo 壓縮類型：{flags & 0x3F}")
        };

        byte[] dataHash = info[..16];
        int blockCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(16, 4));
        int dataPos = (flags & 0x80) != 0 ? p : p + (int)compInfoSize;
        if ((flags & 0x200) != 0) dataPos = (dataPos + 15) & ~15;

        long totalUncomp = 0;
        for (int i = 0; i < blockCount; i++)
            totalUncomp += BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(20 + i * 10, 4));

        byte[] allData = new byte[totalUncomp];
        var origBlocks = new List<UnityOriginalBlock>(blockCount);
        int outPos = 0;
        int curPos = dataPos;
        for (int i = 0; i < blockCount; i++)
        {
            int u = (int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(20 + i * 10, 4));
            int c = (int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(24 + i * 10, 4));
            ushort bf = BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(28 + i * 10, 2));
            ReadOnlySpan<byte> slice = raw.Slice(curPos, c);
            byte[] dec;
            if ((bf & 0x3F) == 0)
            {
                dec = slice.ToArray();
            }
            else if ((bf & 0x100) != 0)
            {
                dec = DecryptUnityCnLz4Block(slice, i, u);
            }
            else if ((bf & 0x3F) is 2 or 3)
            {
                dec = Lz4Codec.DecompressBlock(slice, u);
            }
            else
            {
                throw new NotSupportedException($"不支援的 UnityFS 區塊壓縮旗標：0x{bf:X4}");
            }
            origBlocks.Add(new UnityOriginalBlock(outPos, u, bf, slice.ToArray(), dec));
            Buffer.BlockCopy(dec, 0, allData, outPos, u);
            outPos += u;
            curPos += c;
        }

        // Parse directoryInfo nodes
        int dp = 20 + blockCount * 10;
        int nodeCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(dp, 4)); dp += 4;
        var nodes = new List<UnityBundleNode>(nodeCount);
        for (int i = 0; i < nodeCount; i++)
        {
            long off = BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(dp, 8)); dp += 8;
            long sz = BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(dp, 8)); dp += 8;
            uint nFlags = BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(dp, 4)); dp += 4;
            int ns = dp;
            while (info[dp] != 0) dp++;
            string name = Encoding.UTF8.GetString(info, ns, dp - ns);
            dp++;
            nodes.Add(new UnityBundleNode(name, nFlags, allData.AsSpan((int)off, (int)sz).ToArray()));
        }

        return new UnityBundleData
        {
            HeaderPrefix = raw[..headEnd].ToArray(),
            HeaderSizeFieldPos = headerSizePos,
            EncHeader = encHeader,
            UncompressedDataHash = dataHash,
            OriginalFlags = flags,
            Nodes = nodes,
            OriginalBlocks = origBlocks
        };
    }

    /// <summary>
    /// 將修改後的 UnityBundleData 重打包回固定大小 slot，採用 UnityCN LZ4HC 加密並在檔頭對齊縫隙中完成 GF(2) CRC32 配平。
    /// 若啟用 useOptimalLz4，或標準壓縮超出原槽位容量時，會自動改用精確最優 LZ4 壓縮以取得最高壓縮率。
    /// </summary>
    public static byte[] RepackFixedSlot(
        UnityBundleData bundle,
        ReadOnlySpan<byte> originalSegment,
        int blockSize = 131072,
        bool useOptimalLz4 = false)
    {
        int slotSize = originalSegment.Length;
        uint targetCrc = Crc32Util.Compute(originalSegment);

        // Concatenate all nodes in order
        long totalLen = 0;
        foreach (var n in bundle.Nodes) totalLen += n.Data.Length;
        byte[] plainAll = new byte[totalLen];
        long cursor = 0;
        var nodeRanges = new List<(long Off, long Sz, uint Flags, string Name)>(bundle.Nodes.Count);
        foreach (var n in bundle.Nodes)
        {
            Buffer.BlockCopy(n.Data, 0, plainAll, (int)cursor, n.Data.Length);
            nodeRanges.Add((cursor, n.Data.Length, n.Flags, n.Name));
            cursor += n.Data.Length;
        }

        byte[] BuildAndPack(bool optimal)
        {
            int blockCount = (int)((totalLen + blockSize - 1) / blockSize);
            var compBlocks = new byte[blockCount][];
            var blockEntries = new (uint Uncomp, uint Comp, ushort Flags)[blockCount];
            bool useUnityCn = bundle.EncHeader.Length == 70;

            void CompressOneBlock(int i)
            {
                int start = i * blockSize;
                int uLen = (int)Math.Min(blockSize, totalLen - start);
                ReadOnlySpan<byte> chunk = plainAll.AsSpan(start, uLen);

                // Fast-path: reuse original encrypted/compressed block verbatim if block index, offset, size & plaintext are unchanged!
                if (i < bundle.OriginalBlocks.Count)
                {
                    var origBlk = bundle.OriginalBlocks[i];
                    if (origBlk.UncompressedOffset == start &&
                        origBlk.UncompressedSize == uLen &&
                        origBlk.UncompressedData.AsSpan().SequenceEqual(chunk))
                    {
                        compBlocks[i] = origBlk.CompressedData;
                        blockEntries[i] = ((uint)uLen, (uint)origBlk.CompressedData.Length, origBlk.Flags);
                        return;
                    }
                }

                byte[] c = optimal ? Lz4Codec.CompressBlockOptimal(chunk) : Lz4Codec.CompressBlockHC(chunk);
                if (c.Length >= uLen)
                {
                    compBlocks[i] = chunk.ToArray();
                    blockEntries[i] = ((uint)uLen, (uint)uLen, 0);
                }
                else if (useUnityCn)
                {
                    compBlocks[i] = EncryptUnityCnLz4Block(c, i);
                    blockEntries[i] = ((uint)uLen, (uint)compBlocks[i].Length, 0x0103);
                }
                else
                {
                    compBlocks[i] = c;
                    blockEntries[i] = ((uint)uLen, (uint)c.Length, 0x0003);
                }
            }

            if (blockCount > 1)
                Parallel.For(0, blockCount, CompressOneBlock);
            else if (blockCount == 1)
                CompressOneBlock(0);

            // Build blocksInfo
            using var infoMs = new MemoryStream(20 + blockCount * 10 + 256);
            infoMs.Write(bundle.UncompressedDataHash);
            Span<byte> tmp = stackalloc byte[10];
            BinaryPrimitives.WriteInt32BigEndian(tmp, blockCount);
            infoMs.Write(tmp[..4]);
            for (int i = 0; i < blockCount; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(tmp[0..4], blockEntries[i].Uncomp);
                BinaryPrimitives.WriteUInt32BigEndian(tmp[4..8], blockEntries[i].Comp);
                BinaryPrimitives.WriteUInt16BigEndian(tmp[8..10], blockEntries[i].Flags);
                infoMs.Write(tmp);
            }
            BinaryPrimitives.WriteInt32BigEndian(tmp, nodeRanges.Count);
            infoMs.Write(tmp[..4]);
            Span<byte> nodeBuf = stackalloc byte[20];
            foreach (var nr in nodeRanges)
            {
                BinaryPrimitives.WriteInt64BigEndian(nodeBuf[0..8], nr.Off);
                BinaryPrimitives.WriteInt64BigEndian(nodeBuf[8..16], nr.Sz);
                BinaryPrimitives.WriteUInt32BigEndian(nodeBuf[16..20], nr.Flags);
                infoMs.Write(nodeBuf);
                infoMs.Write(Encoding.UTF8.GetBytes(nr.Name));
                infoMs.WriteByte(0);
            }

            byte[] infoPlain = infoMs.ToArray();
            byte[] infoComp = optimal ? Lz4Codec.CompressBlockOptimal(infoPlain) : Lz4Codec.CompressBlockHC(infoPlain);

            // Assemble final UnityFS bundle
            byte[] head = (byte[])bundle.HeaderPrefix.Clone();
            uint newFlags = useUnityCn ? 0x0643u : 0x0243u;
            BinaryPrimitives.WriteInt64BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos, 8), slotSize);
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos + 8, 4), (uint)infoComp.Length);
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos + 12, 4), (uint)infoPlain.Length);
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos + 16, 4), newFlags);

            int afterEnc = head.Length + bundle.EncHeader.Length;
            int pad1 = (-afterEnc) & 15;
            int infoStart = afterEnc + pad1;
            int afterInfo = infoStart + infoComp.Length;
            int pad2 = (-afterInfo) & 15;
            int dataStart = afterInfo + pad2;

            long compressedBodyLen = 0;
            for (int i = 0; i < blockCount; i++) compressedBodyLen += compBlocks[i].Length;
            long actualLen = dataStart + compressedBodyLen;

            if (actualLen > slotSize)
            {
                if (!optimal) return Array.Empty<byte>(); // signal retry with optimal LZ4
                throw new InvalidOperationException($"UnityFS 封包重打包後超出原槽位容量：{actualLen:N0} > {slotSize:N0}（超出 {actualLen - slotSize:N0} bytes）。");
            }

            // Determine safe 4-byte CRC fixup location:
            // Prefer alignment padding after encHeader (14 bytes for standard 44+70=114 header -> 128),
            // or trailing zero padding after last block if >= 4 bytes!
            int fixupPos;
            if (pad1 >= 4)
                fixupPos = afterEnc;
            else if (slotSize - actualLen >= 4)
                fixupPos = (int)actualLen;
            else
                throw new InvalidOperationException("UnityFS 封包缺少至少 4 bytes 的對齊或尾端空間供 CRC32 配平。");

            byte[] output = new byte[slotSize];
            Buffer.BlockCopy(head, 0, output, 0, head.Length);
            if (bundle.EncHeader.Length > 0)
                Buffer.BlockCopy(bundle.EncHeader, 0, output, head.Length, bundle.EncHeader.Length);
            Buffer.BlockCopy(infoComp, 0, output, infoStart, infoComp.Length);

            int wp = dataStart;
            for (int i = 0; i < blockCount; i++)
            {
                Buffer.BlockCopy(compBlocks[i], 0, output, wp, compBlocks[i].Length);
                wp += compBlocks[i].Length;
            }

            if (!Crc32Util.PatchCrc32(output, targetCrc, fixupPos))
                throw new InvalidOperationException("UnityFS 封包 CRC32 配平失敗。");

            return output;
        }

        byte[] result = BuildAndPack(useOptimalLz4);
        if (result.Length == 0)
            result = BuildAndPack(optimal: true);

        // Full roundtrip verification
        var verify = Unpack(result);
        if (verify.Nodes.Count != bundle.Nodes.Count)
            throw new InvalidOperationException("UnityFS 回讀驗證失敗：節點數不符。");
        for (int i = 0; i < verify.Nodes.Count; i++)
        {
            if (!verify.Nodes[i].Data.AsSpan().SequenceEqual(bundle.Nodes[i].Data))
                throw new InvalidOperationException($"UnityFS 回讀驗證失敗：節點 {bundle.Nodes[i].Name} 內容不一致。");
        }

        return result;
    }
}
