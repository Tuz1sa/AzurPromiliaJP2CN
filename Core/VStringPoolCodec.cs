using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;

namespace AzurPromiliaJP2TC.Core;

/// <summary>
/// 解碼後的 vstring.bytes（VStringPool + HashIndex）讀取與等長 CRC 配平重建器。
/// </summary>
public sealed class VStringPool
{
    public const uint BaseOffset = MmapCodec.HeaderSize; // 4120

    public byte[] Data { get; }
    public uint HashSize { get; }
    public uint StringTotal { get; }
    public uint StringRegionStart { get; }
    public uint OffsetStart { get; }
    public uint StringStart { get; }
    public int Count { get; }

    // HashIndex fields
    public uint HashTotal { get; }
    public uint HashOffsetStart { get; }
    public uint HashPayloadStart { get; }
    public uint Capacity { get; }
    public uint HashCount { get; }

    public VStringPool(byte[] decodedData)
    {
        Data = decodedData;
        HashTotal = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0, 4));
        uint hStart = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(4, 4));
        HashOffsetStart = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(8, 4));
        HashPayloadStart = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(12, 4));
        Capacity = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(16, 4));
        HashCount = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(20, 4));

        HashSize = HashTotal;
        if (hStart != BaseOffset)
            throw new InvalidDataException($"VStringPool 基準偏移不符：{hStart} != {BaseOffset}");

        int sOff = (int)HashSize;
        StringTotal = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sOff, 4));
        StringRegionStart = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sOff + 4, 4));
        OffsetStart = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sOff + 8, 4));
        StringStart = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sOff + 12, 4));
        Count = (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sOff + 16, 4));

        if (HashSize + StringTotal != (uint)Data.Length)
            throw new InvalidDataException($"VStringPool 長度驗證失敗：{HashSize} + {StringTotal} != {Data.Length}");
    }

    public string? GetString(int key)
    {
        if (key < 0 || key >= Count) return null;
        int offIdx = (int)(OffsetStart - BaseOffset) + key * 4;
        uint strOff = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offIdx, 4)) - BaseOffset;
        int byteLen = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan((int)strOff, 4));
        if (byteLen < 0) return null;
        return Encoding.UTF8.GetString(Data, (int)strOff + 4, byteLen);
    }

    public List<(ulong Hash, int Key)> GetBucket(uint bucketIndex)
    {
        int offPos = (int)(HashOffsetStart - BaseOffset) + (int)bucketIndex * 4;
        uint p = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offPos, 4));
        if (p == 0) return new List<(ulong, int)>(0);
        int pos = (int)(p - BaseOffset);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
        var list = new List<(ulong, int)>((int)n);
        pos += 4;
        for (uint i = 0; i < n; i++)
        {
            ulong h = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(pos, 8));
            int k = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(pos + 8, 4));
            list.Add((h, k));
            pos += 12;
        }
        return list;
    }

    public int? Lookup(ulong hash, string? expectedText = null)
    {
        uint bi = (uint)(hash % Capacity);
        int offPos = (int)(HashOffsetStart - BaseOffset) + (int)bi * 4;
        uint p = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offPos, 4));
        if (p == 0) return null;
        int pos = (int)(p - BaseOffset);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
        pos += 4;
        for (uint i = 0; i < n; i++)
        {
            ulong h = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(pos, 8));
            int k = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(pos + 8, 4));
            if (h == hash && (expectedText is null || GetString(k) == expectedText))
                return k;
            pos += 12;
        }
        return null;
    }

    public Dictionary<int, ulong> BuildKeyToHashMap()
    {
        var map = new Dictionary<int, ulong>(Count);
        for (uint bi = 0; bi < Capacity; bi++)
        {
            int offPos = (int)(HashOffsetStart - BaseOffset) + (int)bi * 4;
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offPos, 4));
            if (p == 0) continue;
            int pos = (int)(p - BaseOffset);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
            pos += 4;
            for (uint i = 0; i < n; i++)
            {
                ulong h = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(pos, 8));
                int k = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(pos + 8, 4));
                map[k] = h;
                pos += 12;
            }
        }
        return map;
    }

    public List<(ulong Hash, int Key)> EnumerateAllHashEntries()
    {
        var items = new List<(ulong, int)>(Count);
        for (uint bi = 0; bi < Capacity; bi++)
        {
            int offPos = (int)(HashOffsetStart - BaseOffset) + (int)bi * 4;
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offPos, 4));
            if (p == 0) continue;
            int pos = (int)(p - BaseOffset);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
            pos += 4;
            for (uint i = 0; i < n; i++)
            {
                ulong h = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(pos, 8));
                int k = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(pos + 8, 4));
                items.Add((h, k));
                pos += 12;
            }
        }
        return items;
    }
}

public sealed record PoolRebuildResult(
    byte[] EncryptedBytes,
    int SourceKeyCount,
    int TargetKeyCount,
    int AddedStringCount,
    uint NewCapacity,
    int HashPaddingBytes,
    uint OriginalCrc32);

/// <summary>
/// 將新增的繁體中文字串追加至日服 VStringPool，並自動縮減雜湊表質數桶容量以維持原始檔長與原始 CRC32。
/// </summary>
public static class VStringPoolRebuilder
{
    public static bool IsPrime(long n)
    {
        if (n < 2) return false;
        int[] small = { 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37 };
        foreach (int p in small)
        {
            if (n == p) return true;
            if (n % p == 0) return false;
        }
        long d = n - 1;
        int s = 0;
        while ((d & 1) == 0) { d >>= 1; s++; }
        foreach (int a in small)
        {
            if (a >= n) break;
            BigInteger x = BigInteger.ModPow(a, d, n);
            if (x == 1 || x == n - 1) continue;
            bool witness = true;
            for (int r = 0; r < s - 1; r++)
            {
                x = (x * x) % n;
                if (x == n - 1) { witness = false; break; }
            }
            if (witness) return false;
        }
        return true;
    }

    public static uint ChooseMaxPrimeCapacity(ulong[] uniqueHashes, long hashTotal, int minPadding = 4, long minCap = 65521)
    {
        long entryCount = uniqueHashes.Length;
        long limit = hashTotal - minPadding;
        long fixedBytes = 24 + 12 * entryCount;
        long minOccupied = uniqueHashes.Length > 0 ? 1 : 0;
        if (limit < fixedBytes + 4 * minCap + 4 * minOccupied)
            throw new InvalidOperationException($"VStringPool 剩餘雜湊空間不足，無法在原檔長內容納新增字串（hashTotal={hashTotal}, fixed={fixedBytes}）。");

        long hi = (limit - fixedBytes) / 4 - minOccupied;
        if (hi < minCap)
            throw new InvalidOperationException("VStringPool 找不到可容納的質數桶容量。");

        // Analytical upper-bound jump: for N unique hashes in C buckets,
        // occupied buckets concentrate tightly near C * (1 - exp(-N / C)).
        // Start slightly above the analytical root so we test only a handful of primes instead of tens of thousands!
        long budgetWords = (limit - fixedBytes) / 4;
        double nDouble = uniqueHashes.Length;
        long loEst = minCap, hiEst = hi;
        while (loEst < hiEst)
        {
            long mid = (loEst + hiEst + 1) / 2;
            double estOccupied = mid * (1.0 - Math.Exp(-nDouble / mid));
            if (mid + estOccupied <= budgetWords) loEst = mid;
            else hiEst = mid - 1;
        }
        // Add generous safety margin (+8192) above analytical root so we never miss the true maximum prime
        long startCand = Math.Min(hi, loEst + 8192);

        // Reuse a compact bitset instead of allocating huge HashSets
        ulong[] bits = new ulong[(startCand + 64) / 64];

        bool Fits(long cap)
        {
            long allowedOccupied = budgetWords - cap;
            if (allowedOccupied <= 0) return uniqueHashes.Length == 0;
            if (allowedOccupied >= uniqueHashes.Length) return true;

            int words = (int)((cap + 63) / 64);
            Array.Clear(bits, 0, words);
            long occupiedCount = 0;
            ulong uCap = (ulong)cap;
            for (int i = 0; i < uniqueHashes.Length; i++)
            {
                uint bi = (uint)(uniqueHashes[i] % uCap);
                int w = (int)(bi >> 6);
                ulong mask = 1UL << (int)(bi & 63);
                if ((bits[w] & mask) == 0)
                {
                    bits[w] |= mask;
                    if (++occupiedCount > allowedOccupied) return false;
                }
            }
            return true;
        }

        long cand = (startCand & 1) != 0 ? startCand : startCand - 1;
        while (cand >= minCap)
        {
            if (IsPrime(cand) && Fits(cand)) return (uint)cand;
            cand -= 2;
        }
        throw new InvalidOperationException("無法找到符合原檔長限制的 VStringPool 雜湊容量。");
    }

    public static PoolRebuildResult RebuildFixedSize(
        byte[] originalEncrypted,
        VStringPool sourcePool,
        IReadOnlyList<(string Text, ulong Hash)> additions)
    {
        uint origCrc = Crc32Util.Compute(originalEncrypted);
        int origCount = sourcePool.Count;
        int newCount = origCount + additions.Count;

        // 1. Collect all hash entries (original + added)
        var allEntries = sourcePool.EnumerateAllHashEntries();
        for (int i = 0; i < additions.Count; i++)
            allEntries.Add((additions[i].Hash, origCount + i));

        // 2. Encode added UTF-8 string payloads
        using var extraStrMs = new MemoryStream(additions.Count * 48);
        var addedRelOffsets = new uint[additions.Count];
        int oldStrPayloadStart = (int)(sourcePool.StringStart - VStringPool.BaseOffset);
        int oldStrPayloadLen = sourcePool.Data.Length - oldStrPayloadStart;

        Span<byte> lenBuf = stackalloc byte[4];
        for (int i = 0; i < additions.Count; i++)
        {
            addedRelOffsets[i] = (uint)(oldStrPayloadLen + extraStrMs.Position);
            byte[] utf8 = Encoding.UTF8.GetBytes(additions[i].Text);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf8.Length);
            extraStrMs.Write(lenBuf);
            extraStrMs.Write(utf8);
        }
        byte[] extraPayload = extraStrMs.ToArray();

        long stringTotal = 20L + 4L * newCount + oldStrPayloadLen + extraPayload.Length;
        long desiredPlainLen = originalEncrypted.Length - MmapCodec.HeaderSize;
        long hashTotal = desiredPlainLen - stringTotal;
        if (hashTotal <= 0)
            throw new InvalidOperationException($"新增繁體中文字串過大，超出原 vstring.bytes 檔案大小（需要額外 {-hashTotal:N0} bytes）。");

        // 3. Choose max prime capacity (note: unique hashes needed for occupied bucket count; allEntries count for entry bytes!)
        // Exact entry_count is allEntries.Count, while unique hashes bound occupied buckets.
        var uniqueHashSet = new HashSet<ulong>(allEntries.Count);
        foreach (var (h, _) in allEntries) uniqueHashSet.Add(h);
        // Adjust hashTotal budget if duplicate hashes exist (rare, usually 0)
        long dupEntryBytes = 12L * (allEntries.Count - uniqueHashSet.Count);
        uint cap = ChooseMaxPrimeCapacity(uniqueHashSet.ToArray(), hashTotal - dupEntryBytes, minPadding: 4);

        // 4. Build hash buckets
        var buckets = new Dictionary<uint, List<(ulong Hash, int Key)>>();
        foreach (var entry in allEntries)
        {
            uint bi = (uint)(entry.Hash % cap);
            if (!buckets.TryGetValue(bi, out var list))
            {
                list = new List<(ulong, int)>(4);
                buckets[bi] = list;
            }
            list.Add(entry);
        }

        uint hashStart = VStringPool.BaseOffset + 24u + 4u * cap;
        uint[] bucketOffsets = new uint[cap];
        using var hashPayloadMs = new MemoryStream(allEntries.Count * 12 + buckets.Count * 4);
        Span<byte> entryBuf = stackalloc byte[12];
        foreach (var bi in buckets.Keys.OrderBy(x => x))
        {
            var list = buckets[bi];
            bucketOffsets[bi] = hashStart + (uint)hashPayloadMs.Position;
            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)list.Count);
            hashPayloadMs.Write(lenBuf);
            foreach (var (h, k) in list)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(entryBuf[..8], h);
                BinaryPrimitives.WriteInt32LittleEndian(entryBuf[8..], k);
                hashPayloadMs.Write(entryBuf);
            }
        }
        byte[] hashPayload = hashPayloadMs.ToArray();

        long usedHashBytes = 24L + 4L * cap + hashPayload.Length;
        long padding = hashTotal - usedHashBytes;
        if (padding < 4)
            throw new InvalidOperationException($"VStringPool 雜湊表填充空間不足（padding={padding}）。");

        // 5. Assemble full plain buffer
        byte[] plain = new byte[desiredPlainLen];
        int p = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), (uint)hashTotal); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), VStringPool.BaseOffset); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), VStringPool.BaseOffset + 24u); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), hashStart); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), cap); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), (uint)newCount); p += 4;

        for (int i = 0; i < cap; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), bucketOffsets[i]);
            p += 4;
        }
        Buffer.BlockCopy(hashPayload, 0, plain, p, hashPayload.Length);
        p += hashPayload.Length;
        // Leave padding zeros [p .. hashTotal)
        p = (int)hashTotal;

        uint newStringStart = VStringPool.BaseOffset + (uint)hashTotal + 20u + 4u * (uint)newCount;
        long offsetDelta = (long)newStringStart - sourcePool.StringStart;

        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), (uint)stringTotal); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), VStringPool.BaseOffset + (uint)hashTotal); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), VStringPool.BaseOffset + (uint)hashTotal + 20u); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), newStringStart); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), (uint)newCount); p += 4;

        int oldOffBase = (int)(sourcePool.OffsetStart - VStringPool.BaseOffset);
        for (int i = 0; i < origCount; i++)
        {
            uint oldOff = BinaryPrimitives.ReadUInt32LittleEndian(sourcePool.Data.AsSpan(oldOffBase + i * 4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), (uint)(oldOff + offsetDelta));
            p += 4;
        }
        for (int i = 0; i < additions.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(p), newStringStart + addedRelOffsets[i]);
            p += 4;
        }
        Buffer.BlockCopy(sourcePool.Data, oldStrPayloadStart, plain, p, oldStrPayloadLen);
        p += oldStrPayloadLen;
        Buffer.BlockCopy(extraPayload, 0, plain, p, extraPayload.Length);
        p += extraPayload.Length;

        if (p != desiredPlainLen)
            throw new InvalidOperationException($"重建 VStringPool 內部長度錯誤：{p} != {desiredPlainLen}");

        // 6. Encrypt & GF(2) CRC32-patch inside unreferenced hash padding
        byte[] candidate = MmapCodec.Encode(plain, originalEncrypted.AsSpan(0, MmapCodec.HeaderSize));
        int fixupOffset = MmapCodec.HeaderSize + (int)usedHashBytes;
        if (!Crc32Util.PatchCrc32(candidate, origCrc, fixupOffset))
            throw new InvalidOperationException("VStringPool CRC32 配平失敗。");

        // 7. Quick roundtrip sanity check on decoded pool
        byte[] checkPlain = MmapCodec.Decode(candidate);
        var checkPool = new VStringPool(checkPlain);
        if (checkPool.Count != newCount || checkPool.Capacity != cap)
            throw new InvalidOperationException("VStringPool 回讀驗證失敗。");
        if (additions.Count > 0)
        {
            int lastIdx = newCount - 1;
            if (checkPool.GetString(lastIdx) != additions[^1].Text ||
                checkPool.Lookup(additions[^1].Hash, additions[^1].Text) != lastIdx)
                throw new InvalidOperationException("VStringPool 新增字串回讀驗證失敗。");
        }

        return new PoolRebuildResult(candidate, origCount, newCount, additions.Count, cap, (int)padding, origCrc);
    }
}
