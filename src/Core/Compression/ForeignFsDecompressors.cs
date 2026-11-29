using System;
using System.Collections.Generic;
using System.IO;

namespace WinParted.Core.Compression
{
    /// <summary>
    /// Clean-room, zero-dependency, C# 5.0 implementations of foreign filesystem decompression codecs
    /// and integrity hashes:
    ///   - RFC 1950 Zlib + RFC 1951 Inflate with mandatory Adler-32 verification
    ///   - xxHash64 (seed=0) + RFC 8878 Zstandard (Raw/RLE/Compressed blocks, Huffman 1/4-stream, FSE, repeat offsets)
    ///   - LZO1X-1 + Btrfs 4 KiB paged LZO framing
    ///   - Apple LZVN (256-opcode state machine)
    ///   - Apple LZFSE (bvx-, bvxn, bvx1, bvx2, bvx$)
    ///   - Apple com.apple.decmpfs dispatcher (types 3, 4, 7, 8, 11, 12)
    /// Every corrupt header, truncated stream, or checksum mismatch throws an exception — never silent 0-byte output.
    /// </summary>
    public static class ForeignFsDecompressors
    {
        private const int MaxAllowedAllocationBytes = 256 * 1048576; // 256 MiB safety ceiling per single block/file

        // =========================================================================
        // 1. Adler-32 & xxHash64 Checksums
        // =========================================================================

        public static uint ComputeAdler32(byte[] data, int offset, int length)
        {
            if (data == null) throw new ArgumentNullException("data");
            if (offset < 0 || length < 0 || offset + length > data.Length)
                throw new ArgumentOutOfRangeException("length");

            const uint ModAdler = 65521u;
            uint s1 = 1u;
            uint s2 = 0u;
            int pos = offset;
            int rem = length;

            while (rem > 0)
            {
                int chunk = rem > 5552 ? 5552 : rem;
                rem -= chunk;
                for (int i = 0; i < chunk; i++)
                {
                    s1 += data[pos++];
                    s2 += s1;
                }
                s1 %= ModAdler;
                s2 %= ModAdler;
            }
            return (s2 << 16) | s1;
        }

        public static ulong ComputeXxHash64(byte[] data, int offset, int length, ulong seed)
        {
            if (data == null) throw new ArgumentNullException("data");
            if (offset < 0 || length < 0 || offset + length > data.Length)
                throw new ArgumentOutOfRangeException("length");

            const ulong PRIME64_1 = 11400714785074694791UL;
            const ulong PRIME64_2 = 14029467366897019727UL;
            const ulong PRIME64_3 = 1609587929392839161UL;
            const ulong PRIME64_4 = 9650029242287828579UL;
            const ulong PRIME64_5 = 2870177450012600261UL;

            int p = offset;
            int bEnd = offset + length;
            ulong h64;

            if (length >= 32)
            {
                int limit = bEnd - 32;
                ulong v1 = unchecked(seed + PRIME64_1 + PRIME64_2);
                ulong v2 = unchecked(seed + PRIME64_2);
                ulong v3 = seed;
                ulong v4 = unchecked(seed - PRIME64_1);

                do
                {
                    v1 = Xxh64Round(v1, ReadUInt64LE(data, p)); p += 8;
                    v2 = Xxh64Round(v2, ReadUInt64LE(data, p)); p += 8;
                    v3 = Xxh64Round(v3, ReadUInt64LE(data, p)); p += 8;
                    v4 = Xxh64Round(v4, ReadUInt64LE(data, p)); p += 8;
                }
                while (p <= limit);

                h64 = RotateLeft64(v1, 1) + RotateLeft64(v2, 7) + RotateLeft64(v3, 12) + RotateLeft64(v4, 18);
                h64 = Xxh64MergeRound(h64, v1);
                h64 = Xxh64MergeRound(h64, v2);
                h64 = Xxh64MergeRound(h64, v3);
                h64 = Xxh64MergeRound(h64, v4);
            }
            else
            {
                h64 = unchecked(seed + PRIME64_5);
            }

            h64 = unchecked(h64 + (ulong)length);

            while (p + 8 <= bEnd)
            {
                ulong k1 = Xxh64Round(0UL, ReadUInt64LE(data, p));
                h64 ^= k1;
                h64 = unchecked(RotateLeft64(h64, 27) * PRIME64_1 + PRIME64_4);
                p += 8;
            }

            if (p + 4 <= bEnd)
            {
                h64 ^= unchecked((ulong)ReadUInt32LE(data, p) * PRIME64_1);
                h64 = unchecked(RotateLeft64(h64, 23) * PRIME64_2 + PRIME64_3);
                p += 4;
            }

            while (p < bEnd)
            {
                h64 ^= unchecked((ulong)data[p] * PRIME64_5);
                h64 = unchecked(RotateLeft64(h64, 11) * PRIME64_1);
                p++;
            }

            h64 ^= h64 >> 33;
            h64 = unchecked(h64 * PRIME64_2);
            h64 ^= h64 >> 29;
            h64 = unchecked(h64 * PRIME64_3);
            h64 ^= h64 >> 32;
            return h64;
        }

        private static ulong Xxh64Round(ulong acc, ulong input)
        {
            const ulong PRIME64_1 = 11400714785074694791UL;
            const ulong PRIME64_2 = 14029467366897019727UL;
            acc = unchecked(acc + input * PRIME64_2);
            acc = RotateLeft64(acc, 31);
            return unchecked(acc * PRIME64_1);
        }

        private static ulong Xxh64MergeRound(ulong acc, ulong val)
        {
            const ulong PRIME64_1 = 11400714785074694791UL;
            const ulong PRIME64_4 = 9650029242287828579UL;
            val = Xxh64Round(0UL, val);
            acc ^= val;
            return unchecked(acc * PRIME64_1 + PRIME64_4);
        }

        private static ulong RotateLeft64(ulong x, int r)
        {
            return (x << r) | (x >> (64 - r));
        }

        // =========================================================================
        // 2. RFC 1950 Zlib + Exact Bit-Tracking RFC 1951 Inflate + Adler-32 Check
        // =========================================================================

        public static byte[] DecompressZlib(byte[] src, int offset, int count, int expectedUncompressedSize)
        {
            if (src == null) throw new ArgumentNullException("src");
            if (offset < 0 || count < 6 || offset + count > src.Length)
                throw new InvalidDataException("Zlib stream truncated (< 6 bytes).");

            byte cmf = src[offset];
            byte flg = src[offset + 1];
            if ((cmf & 0x0F) != 8 || (cmf >> 4) > 7)
                throw new InvalidDataException(string.Format("Invalid Zlib CMF byte 0x{0:X2}.", cmf));
            if ((((cmf << 8) | flg) % 31) != 0)
                throw new InvalidDataException("Zlib header FCHECK mod-31 validation failed.");
            if ((flg & 0x20) != 0)
                throw new NotSupportedException("Zlib FDICT preset dictionary is not supported.");

            int deflateBytesConsumed;
            byte[] output = InflateRfc1951(src, offset + 2, count - 2, expectedUncompressedSize, out deflateBytesConsumed);

            int adlerPos = offset + 2 + deflateBytesConsumed;
            if (adlerPos + 4 > offset + count)
                throw new InvalidDataException("Zlib stream missing 4-byte Adler-32 trailer.");

            uint expectedAdler = ReadUInt32BE(src, adlerPos);
            uint actualAdler = ComputeAdler32(output, 0, output.Length);
            if (expectedAdler != actualAdler)
            {
                throw new InvalidDataException(string.Format(
                    "Zlib Adler-32 checksum mismatch (expected 0x{0:X8}, computed 0x{1:X8}).",
                    expectedAdler, actualAdler));
            }

            return output;
        }

        private static readonly int[] DeflateLenBase = new int[]
        {
            3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
            35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258
        };
        private static readonly int[] DeflateLenExtra = new int[]
        {
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
            3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0
        };
        private static readonly int[] DeflateDistBase = new int[]
        {
            1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
            257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577
        };
        private static readonly int[] DeflateDistExtra = new int[]
        {
            0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
            7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13
        };
        private static readonly int[] DeflateClOrder = new int[]
        {
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15
        };

        private sealed class DeflateBitReader
        {
            private readonly byte[] _buf;
            private readonly int _start;
            private readonly int _end;
            private int _pos;
            private uint _bitBuf;
            private int _bitCount;

            public DeflateBitReader(byte[] buf, int offset, int count)
            {
                _buf = buf;
                _start = offset;
                _end = offset + count;
                _pos = offset;
            }

            public int BytesConsumedAligned
            {
                get { return (_pos - _start) - (_bitCount / 8); }
            }

            public uint ReadBits(int n)
            {
                if (n == 0) return 0u;
                while (_bitCount < n)
                {
                    if (_pos >= _end)
                        throw new InvalidDataException("Unexpected end of Deflate bitstream.");
                    _bitBuf |= ((uint)_buf[_pos++] << _bitCount);
                    _bitCount += 8;
                }
                uint val = _bitBuf & ((1u << n) - 1u);
                _bitBuf >>= n;
                _bitCount -= n;
                return val;
            }

            public void AlignToByte()
            {
                int drop = _bitCount & 7;
                if (drop > 0)
                {
                    _bitBuf >>= drop;
                    _bitCount -= drop;
                }
            }

            public byte ReadAlignedByte()
            {
                if (_bitCount >= 8)
                {
                    byte b = (byte)(_bitBuf & 0xFFu);
                    _bitBuf >>= 8;
                    _bitCount -= 8;
                    return b;
                }
                if (_pos >= _end)
                    throw new InvalidDataException("Unexpected EOF in stored Deflate block.");
                return _buf[_pos++];
            }

            public int DecodeHuffman(int[] table, int maxBits)
            {
                while (_bitCount < maxBits && _pos < _end)
                {
                    _bitBuf |= ((uint)_buf[_pos++] << _bitCount);
                    _bitCount += 8;
                }
                uint idx = _bitBuf & ((1u << maxBits) - 1u);
                int entry = table[idx];
                if (entry == 0)
                    throw new InvalidDataException("Invalid Huffman code in Deflate stream.");
                int len = entry & 0xFF;
                if (len > _bitCount)
                    throw new InvalidDataException("Truncated Huffman symbol in Deflate stream.");
                _bitBuf >>= len;
                _bitCount -= len;
                return entry >> 8;
            }
        }

        private static int[] BuildDeflateHuffmanTable(int[] lengths, int numSymbols, out int maxBits)
        {
            maxBits = 1;
            int[] blCount = new int[16];
            for (int i = 0; i < numSymbols; i++)
            {
                int l = lengths[i];
                if (l > 0)
                {
                    if (l > 15) throw new InvalidDataException("Deflate code length > 15.");
                    blCount[l]++;
                    if (l > maxBits) maxBits = l;
                }
            }

            int[] nextCode = new int[16];
            int code = 0;
            for (int bits = 1; bits <= 15; bits++)
            {
                code = (code + blCount[bits - 1]) << 1;
                nextCode[bits] = code;
            }

            int tableSize = 1 << maxBits;
            int[] table = new int[tableSize];
            for (int sym = 0; sym < numSymbols; sym++)
            {
                int len = lengths[sym];
                if (len == 0) continue;
                int c = nextCode[len]++;
                // Reverse LSB-first code of width len
                int rev = 0;
                for (int b = 0; b < len; b++)
                    rev = (rev << 1) | ((c >> b) & 1);

                int entry = (sym << 8) | len;
                int step = 1 << len;
                for (int fill = rev; fill < tableSize; fill += step)
                    table[fill] = entry;
            }
            return table;
        }

        private static byte[] InflateRfc1951(byte[] src, int offset, int maxCount, int expectedSize, out int bytesConsumed)
        {
            var br = new DeflateBitReader(src, offset, maxCount);
            int initCap = expectedSize > 0 ? Math.Min(expectedSize, 16 * 1048576) : 65536;
            byte[] outBuf = new byte[Math.Max(256, initCap)];
            int outPos = 0;

            bool isFinal = false;
            while (!isFinal)
            {
                isFinal = br.ReadBits(1) != 0;
                uint btype = br.ReadBits(2);
                if (btype == 3)
                    throw new InvalidDataException("Reserved Deflate block type 3 encountered.");

                if (btype == 0)
                {
                    br.AlignToByte();
                    ushort len = (ushort)(br.ReadAlignedByte() | (br.ReadAlignedByte() << 8));
                    ushort nlen = (ushort)(br.ReadAlignedByte() | (br.ReadAlignedByte() << 8));
                    if ((len ^ 0xFFFF) != nlen)
                        throw new InvalidDataException("Stored Deflate block LEN/NLEN complement mismatch.");
                    EnsureCapacity(ref outBuf, outPos + len);
                    for (int i = 0; i < len; i++)
                        outBuf[outPos++] = br.ReadAlignedByte();
                    continue;
                }

                int[] litLenTable;
                int litMaxBits;
                int[] distTable;
                int distMaxBits;

                if (btype == 1)
                {
                    int[] fixedLit = new int[288];
                    for (int i = 0; i <= 143; i++) fixedLit[i] = 8;
                    for (int i = 144; i <= 255; i++) fixedLit[i] = 9;
                    for (int i = 256; i <= 279; i++) fixedLit[i] = 7;
                    for (int i = 280; i <= 287; i++) fixedLit[i] = 8;
                    litLenTable = BuildDeflateHuffmanTable(fixedLit, 288, out litMaxBits);

                    int[] fixedDist = new int[32];
                    for (int i = 0; i < 32; i++) fixedDist[i] = 5;
                    distTable = BuildDeflateHuffmanTable(fixedDist, 32, out distMaxBits);
                }
                else
                {
                    int hlit = (int)br.ReadBits(5) + 257;
                    int hdist = (int)br.ReadBits(5) + 1;
                    int hclen = (int)br.ReadBits(4) + 4;

                    int[] clLens = new int[19];
                    for (int i = 0; i < hclen; i++)
                        clLens[DeflateClOrder[i]] = (int)br.ReadBits(3);

                    int clMaxBits;
                    int[] clTable = BuildDeflateHuffmanTable(clLens, 19, out clMaxBits);

                    int totalCodes = hlit + hdist;
                    int[] allLens = new int[totalCodes];
                    int idx = 0;
                    while (idx < totalCodes)
                    {
                        int sym = br.DecodeHuffman(clTable, clMaxBits);
                        if (sym < 16)
                        {
                            allLens[idx++] = sym;
                        }
                        else if (sym == 16)
                        {
                            if (idx == 0) throw new InvalidDataException("Deflate repeat code 16 at index 0.");
                            int rep = (int)br.ReadBits(2) + 3;
                            int prev = allLens[idx - 1];
                            while (rep-- > 0 && idx < totalCodes) allLens[idx++] = prev;
                        }
                        else if (sym == 17)
                        {
                            int rep = (int)br.ReadBits(3) + 3;
                            while (rep-- > 0 && idx < totalCodes) allLens[idx++] = 0;
                        }
                        else if (sym == 18)
                        {
                            int rep = (int)br.ReadBits(7) + 11;
                            while (rep-- > 0 && idx < totalCodes) allLens[idx++] = 0;
                        }
                        else
                        {
                            throw new InvalidDataException("Invalid code-length symbol in Deflate header.");
                        }
                    }

                    int[] litLens = new int[hlit];
                    Array.Copy(allLens, 0, litLens, 0, hlit);
                    int[] distLens = new int[hdist];
                    Array.Copy(allLens, hlit, distLens, 0, hdist);

                    litLenTable = BuildDeflateHuffmanTable(litLens, hlit, out litMaxBits);
                    distTable = BuildDeflateHuffmanTable(distLens, hdist, out distMaxBits);
                }

                while (true)
                {
                    int sym = br.DecodeHuffman(litLenTable, litMaxBits);
                    if (sym < 256)
                    {
                        EnsureCapacity(ref outBuf, outPos + 1);
                        outBuf[outPos++] = (byte)sym;
                    }
                    else if (sym == 256)
                    {
                        break;
                    }
                    else
                    {
                        int lenIdx = sym - 257;
                        if (lenIdx < 0 || lenIdx >= DeflateLenBase.Length)
                            throw new InvalidDataException("Invalid Deflate length symbol " + sym + ".");
                        int matchLen = DeflateLenBase[lenIdx] + (int)br.ReadBits(DeflateLenExtra[lenIdx]);

                        int distSym = br.DecodeHuffman(distTable, distMaxBits);
                        if (distSym < 0 || distSym >= DeflateDistBase.Length)
                            throw new InvalidDataException("Invalid Deflate distance symbol " + distSym + ".");
                        int dist = DeflateDistBase[distSym] + (int)br.ReadBits(DeflateDistExtra[distSym]);
                        if (dist <= 0 || dist > outPos)
                            throw new InvalidDataException("Deflate match distance exceeds output history.");

                        EnsureCapacity(ref outBuf, outPos + matchLen);
                        CopyOverlapMatch(outBuf, ref outPos, dist, matchLen);
                    }
                }
            }

            br.AlignToByte();
            bytesConsumed = br.BytesConsumedAligned;
            return TrimExact(outBuf, outPos);
        }

        // =========================================================================
        // 3. LZO1X-1 & Btrfs Paged LZO Framing
        // =========================================================================

        public static byte[] DecompressBtrfsLzo(byte[] src, int offset, int count, int expectedUncompressedSize, int pageSize)
        {
            if (src == null) throw new ArgumentNullException("src");
            if (offset < 0 || count < 8 || offset + count > src.Length)
                throw new InvalidDataException("Btrfs LZO extent is too short (< 8 bytes).");
            if (pageSize <= 0) pageSize = 4096;

            uint totLen = ReadUInt32LE(src, offset);
            if (totLen < 8 || totLen > (uint)count)
                throw new InvalidDataException(string.Format("Invalid Btrfs LZO total length {0} (buffer count {1}).", totLen, count));

            int endRel = (int)totLen;
            int relPos = 4;
            byte[] outBuf = new byte[Math.Max(pageSize, expectedUncompressedSize > 0 ? Math.Min(expectedUncompressedSize, MaxAllowedAllocationBytes) : pageSize)];
            int outPos = 0;

            while (relPos < endRel)
            {
                // Btrfs aligns to next page boundary if fewer than 4 bytes remain in the current page
                int inPageOff = relPos % pageSize;
                if (pageSize - inPageOff < 4)
                {
                    relPos += (pageSize - inPageOff);
                    if (relPos >= endRel) break;
                }

                if (relPos + 4 > endRel)
                    throw new InvalidDataException("Truncated Btrfs LZO segment length header.");

                uint segLen = ReadUInt32LE(src, offset + relPos);
                relPos += 4;
                if (segLen == 0 || relPos + (int)segLen > endRel)
                    throw new InvalidDataException("Invalid Btrfs LZO segment length " + segLen + ".");

                byte[] pageDec = DecompressLzo1x(src, offset + relPos, (int)segLen, pageSize * 2);
                relPos += (int)segLen;

                EnsureCapacity(ref outBuf, outPos + pageDec.Length);
                Array.Copy(pageDec, 0, outBuf, outPos, pageDec.Length);
                outPos += pageDec.Length;

                if (expectedUncompressedSize > 0 && outPos >= expectedUncompressedSize)
                    break;
            }

            if (outPos == 0 && expectedUncompressedSize > 0)
                throw new InvalidDataException("Btrfs LZO decompression produced 0 bytes.");

            return TrimExact(outBuf, expectedUncompressedSize > 0 ? Math.Min(outPos, expectedUncompressedSize) : outPos);
        }

        public static byte[] DecompressLzo1x(byte[] src, int offset, int count, int maxOutputBytes)
        {
            if (src == null) throw new ArgumentNullException("src");
            if (offset < 0 || count <= 0 || offset + count > src.Length)
                throw new InvalidDataException("Empty or out-of-range LZO1X input.");

            int ip = offset;
            int ipEnd = offset + count;
            byte[] dst = new byte[Math.Min(Math.Max(256, maxOutputBytes > 0 ? maxOutputBytes : count * 4), MaxAllowedAllocationBytes)];
            int op = 0;

            int t = src[ip++];
            bool gotoFirstLiteralRun = false;
            bool gotoMatch = false;

            if (t > 17)
            {
                t -= 17;
                if (t < 4)
                {
                    // match_next: copy t literals then read next match byte
                    CopyLiterals(src, ref ip, ipEnd, ref dst, ref op, t);
                    if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X stream after initial short literal.");
                    t = src[ip++];
                    gotoMatch = true;
                }
                else
                {
                    CopyLiterals(src, ref ip, ipEnd, ref dst, ref op, t);
                    gotoFirstLiteralRun = true;
                }
            }

            while (true)
            {
                if (!gotoMatch)
                {
                    if (!gotoFirstLiteralRun)
                    {
                        if (t >= 16)
                            goto MatchLoop;

                        if (t == 0)
                        {
                            while (ip < ipEnd && src[ip] == 0)
                            {
                                t += 255;
                                ip++;
                            }
                            if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X literal run length.");
                            t += 15 + src[ip++];
                        }
                        CopyLiterals(src, ref ip, ipEnd, ref dst, ref op, t + 3);
                    }
                    gotoFirstLiteralRun = false;

                    if (ip >= ipEnd)
                        throw new InvalidDataException("Unexpected EOF before LZO1X first_literal_run match.");
                    t = src[ip++];
                    if (t < 16)
                    {
                        // M1 after literal run: distance = 1 + 0x0800 + (t >> 2) + (next << 2), length = 3
                        if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X M1 match.");
                        int mDist = 1 + 0x0800 + (t >> 2) + (src[ip++] << 2);
                        if (mDist > op) throw new InvalidDataException("LZO1X M1 lookbehind out of bounds.");
                        EnsureCapacity(ref dst, op + 3);
                        CopyOverlapMatch(dst, ref op, mDist, 3);
                        t &= 3;
                        if (t == 0)
                        {
                            if (ip >= ipEnd) throw new InvalidDataException("Missing LZO1X EOF marker after M1.");
                            t = src[ip++];
                            continue;
                        }
                        CopyLiterals(src, ref ip, ipEnd, ref dst, ref op, t);
                        if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X stream after match_next.");
                        t = src[ip++];
                    }
                }
                gotoMatch = false;

            MatchLoop:
                // Match decoding loop
                while (true)
                {
                    int mLen;
                    int mDist;
                    if (t >= 64)
                    {
                        // M2: len = 1 + ((t >> 5) - 1) + 2 = (t >> 5) + 1? Wait: LZO1X M2 copies ((t >> 5) - 1) + 2 = (t >> 5) + 1 bytes!
                        if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X M2 match.");
                        mDist = 1 + ((t >> 2) & 7) + (src[ip++] << 3);
                        mLen = (t >> 5) + 1;
                    }
                    else if (t >= 32)
                    {
                        // M3: distance in 14 bits, variable length
                        mLen = t & 31;
                        if (mLen == 0)
                        {
                            while (ip < ipEnd && src[ip] == 0)
                            {
                                mLen += 255;
                                ip++;
                            }
                            if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X M3 length.");
                            mLen += 31 + src[ip++];
                        }
                        mLen += 2;
                        if (ip + 2 > ipEnd) throw new InvalidDataException("Truncated LZO1X M3 offset.");
                        int le16 = src[ip] | (src[ip + 1] << 8);
                        ip += 2;
                        mDist = 1 + (le16 >> 2);
                        t = le16; // low 2 bits hold trailing literal count
                    }
                    else if (t >= 16)
                    {
                        // M4: distance in 16..48 KiB (or EOF marker when dist == 0x4000 and t == 17)
                        int hiOff = (t & 8) << 11;
                        mLen = t & 7;
                        if (mLen == 0)
                        {
                            while (ip < ipEnd && src[ip] == 0)
                            {
                                mLen += 255;
                                ip++;
                            }
                            if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X M4 length.");
                            mLen += 7 + src[ip++];
                        }
                        if (ip + 2 > ipEnd) throw new InvalidDataException("Truncated LZO1X M4 offset.");
                        int le16 = src[ip] | (src[ip + 1] << 8);
                        ip += 2;
                        int rawOff = hiOff + (le16 >> 2);
                        if (rawOff == 0)
                        {
                            // Standard LZO1X EOF marker (0x11, 0x00, 0x00)
                            return TrimExact(dst, op);
                        }
                        mDist = 0x4000 + rawOff;
                        mLen += 2;
                        t = le16;
                    }
                    else
                    {
                        // M1 inside match loop: len = 2, dist = 1 + (t >> 2) + (next << 2)
                        if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X inner M1 match.");
                        mDist = 1 + (t >> 2) + (src[ip++] << 2);
                        mLen = 2;
                    }

                    if (mDist <= 0 || mDist > op)
                        throw new InvalidDataException(string.Format("LZO1X match distance {0} exceeds output position {1}.", mDist, op));

                    EnsureCapacity(ref dst, op + mLen);
                    CopyOverlapMatch(dst, ref op, mDist, mLen);

                    int trailingLit = t & 3;
                    if (trailingLit == 0)
                    {
                        t = ip < ipEnd ? src[ip++] : -1;
                        if (t < 0) throw new InvalidDataException("Missing LZO1X EOF marker.");
                        break;
                    }

                    CopyLiterals(src, ref ip, ipEnd, ref dst, ref op, trailingLit);
                    if (ip >= ipEnd) throw new InvalidDataException("Truncated LZO1X stream after trailing literals.");
                    t = src[ip++];
                }
            }
        }

        private static void CopyLiterals(byte[] src, ref int ip, int ipEnd, ref byte[] dst, ref int op, int count)
        {
            if (count <= 0) return;
            if (ip + count > ipEnd)
                throw new InvalidDataException("LZO1X literal run exceeds compressed input bounds.");
            EnsureCapacity(ref dst, op + count);
            Buffer.BlockCopy(src, ip, dst, op, count);
            ip += count;
            op += count;
        }

        // =========================================================================
        // 4. Apple LZVN (256-Opcode State Machine)
        // =========================================================================

        public static byte[] DecompressLzvn(byte[] src, int offset, int count, int expectedUncompressedSize)
        {
            if (src == null) throw new ArgumentNullException("src");
            if (offset < 0 || count <= 0 || offset + count > src.Length)
                throw new InvalidDataException("Empty or out-of-range LZVN stream.");
            if (expectedUncompressedSize < 0 || expectedUncompressedSize > MaxAllowedAllocationBytes)
                throw new InvalidDataException("Invalid LZVN uncompressed target size.");

            int ip = offset;
            int ipEnd = offset + count;
            byte[] dst = new byte[Math.Max(256, expectedUncompressedSize > 0 ? expectedUncompressedSize : Math.Min(count * 4, MaxAllowedAllocationBytes))];
            int op = 0;
            int dPrev = 0;

            while (ip < ipEnd)
            {
                if (expectedUncompressedSize > 0 && op >= expectedUncompressedSize)
                    break;

                byte opc = src[ip++];

                // 0x06: End of Stream (EOS)
                if (opc == 0x06)
                    break;

                // 0x0E, 0x16: NOP
                if (opc == 0x0E || opc == 0x16)
                    continue;

                // Undefined opcodes
                if ((opc >= 0x70 && opc <= 0x7F) || (opc >= 0xD0 && opc <= 0xDF) ||
                    opc == 0x1E || opc == 0x26 || opc == 0x2E || opc == 0x36 || opc == 0x3E)
                {
                    throw new InvalidDataException(string.Format("Undefined LZVN opcode 0x{0:X2}.", opc));
                }

                // 0xE0: Large literal (L = next_byte + 16)
                if (opc == 0xE0)
                {
                    if (ip >= ipEnd) throw new InvalidDataException("Truncated LZVN lrg_l instruction.");
                    int litLen = src[ip++] + 16;
                    if (ip + litLen > ipEnd) throw new InvalidDataException("Truncated LZVN lrg_l literal payload.");
                    if (expectedUncompressedSize > 0)
                        litLen = Math.Min(litLen, expectedUncompressedSize - op);
                    EnsureCapacity(ref dst, op + litLen);
                    Buffer.BlockCopy(src, ip, dst, op, litLen);
                    ip += litLen;
                    op += litLen;
                    continue;
                }

                // 0xE1..0xEF: Small literal (L = opc & 0x0F)
                if (opc >= 0xE1 && opc <= 0xEF)
                {
                    int litLen = opc & 0x0F;
                    if (ip + litLen > ipEnd) throw new InvalidDataException("Truncated LZVN sml_l literal payload.");
                    if (expectedUncompressedSize > 0)
                        litLen = Math.Min(litLen, expectedUncompressedSize - op);
                    EnsureCapacity(ref dst, op + litLen);
                    Buffer.BlockCopy(src, ip, dst, op, litLen);
                    ip += litLen;
                    op += litLen;
                    continue;
                }

                // 0xF0: Large match using dPrev (M = next_byte + 16)
                if (opc == 0xF0)
                {
                    if (ip >= ipEnd) throw new InvalidDataException("Truncated LZVN lrg_m instruction.");
                    int mLen = src[ip++] + 16;
                    if (dPrev <= 0 || dPrev > op)
                        throw new InvalidDataException("Invalid LZVN dPrev distance on lrg_m.");
                    if (expectedUncompressedSize > 0)
                        mLen = Math.Min(mLen, expectedUncompressedSize - op);
                    EnsureCapacity(ref dst, op + mLen);
                    CopyOverlapMatch(dst, ref op, dPrev, mLen);
                    continue;
                }

                // 0xF1..0xFF: Small match using dPrev (M = opc & 0x0F)
                if (opc >= 0xF1)
                {
                    int mLen = opc & 0x0F;
                    if (dPrev <= 0 || dPrev > op)
                        throw new InvalidDataException("Invalid LZVN dPrev distance on sml_m.");
                    if (expectedUncompressedSize > 0)
                        mLen = Math.Min(mLen, expectedUncompressedSize - op);
                    EnsureCapacity(ref dst, op + mLen);
                    CopyOverlapMatch(dst, ref op, dPrev, mLen);
                    continue;
                }

                int L;
                int M;
                int D;

                if (opc >= 0xA0 && opc <= 0xBF)
                {
                    // med_d: 101 LL MMM, byte1: D_low6[7..2] M_low2[1..0], byte2: D_high8[7..0]
                    if (ip + 2 > ipEnd) throw new InvalidDataException("Truncated LZVN med_d instruction.");
                    byte b1 = src[ip++];
                    byte b2 = src[ip++];
                    L = (opc >> 3) & 3;
                    M = (((opc & 7) << 2) | (b1 & 3)) + 3;
                    D = (b1 >> 2) | (b2 << 6);
                    dPrev = D;
                }
                else
                {
                    // Remaining 0x00..0xDF: LL = (opc >> 6) & 3, MMM = ((opc >> 3) & 7) + 3, low3 = opc & 7
                    L = (opc >> 6) & 3;
                    M = ((opc >> 3) & 7) + 3;
                    int low3 = opc & 7;
                    if (low3 == 7)
                    {
                        // lrg_d: 2-byte LE distance
                        if (ip + 2 > ipEnd) throw new InvalidDataException("Truncated LZVN lrg_d instruction.");
                        D = src[ip] | (src[ip + 1] << 8);
                        ip += 2;
                        dPrev = D;
                    }
                    else if (low3 == 6)
                    {
                        // pre_d: reuse dPrev
                        D = dPrev;
                    }
                    else
                    {
                        // sml_d: D = (low3 << 8) | next_byte
                        if (ip >= ipEnd) throw new InvalidDataException("Truncated LZVN sml_d instruction.");
                        D = (low3 << 8) | src[ip++];
                        dPrev = D;
                    }
                }

                if (L > 0)
                {
                    if (ip + L > ipEnd) throw new InvalidDataException("Truncated LZVN literal bytes.");
                    int copyL = (expectedUncompressedSize > 0) ? Math.Min(L, expectedUncompressedSize - op) : L;
                    EnsureCapacity(ref dst, op + copyL);
                    Buffer.BlockCopy(src, ip, dst, op, copyL);
                    ip += L;
                    op += copyL;
                }

                if (expectedUncompressedSize > 0 && op >= expectedUncompressedSize)
                    break;

                if (M > 0)
                {
                    if (D <= 0 || D > op)
                        throw new InvalidDataException(string.Format("Invalid LZVN match distance {0} at output offset {1}.", D, op));
                    int copyM = (expectedUncompressedSize > 0) ? Math.Min(M, expectedUncompressedSize - op) : M;
                    EnsureCapacity(ref dst, op + copyM);
                    CopyOverlapMatch(dst, ref op, D, copyM);
                }
            }

            if (expectedUncompressedSize > 0 && op != expectedUncompressedSize)
            {
                throw new InvalidDataException(string.Format(
                    "LZVN output length mismatch (expected {0} bytes, decoded {1} bytes).",
                    expectedUncompressedSize, op));
            }

            return TrimExact(dst, op);
        }

        // =========================================================================
        // 5. Apple LZFSE (bvx-, bvxn, bvx1, bvx2, bvx$)
        // =========================================================================

        private const uint LZFSE_ENDOFSTREAM_BLOCK_MAGIC = 0x24787662u;    // 'bvx$'
        private const uint LZFSE_UNCOMPRESSED_BLOCK_MAGIC = 0x2D787662u;   // 'bvx-'
        private const uint LZFSE_COMPRESSEDV1_BLOCK_MAGIC = 0x31787662u;   // 'bvx1'
        private const uint LZFSE_COMPRESSEDV2_BLOCK_MAGIC = 0x32787662u;   // 'bvx2'
        private const uint LZFSE_COMPRESSEDLZVN_BLOCK_MAGIC = 0x6E787662u; // 'bvxn'

        private const int LZFSE_ENCODE_L_SYMBOLS = 20;
        private const int LZFSE_ENCODE_M_SYMBOLS = 20;
        private const int LZFSE_ENCODE_D_SYMBOLS = 64;
        private const int LZFSE_ENCODE_LITERAL_SYMBOLS = 256;

        private const int LZFSE_ENCODE_L_STATES = 64;
        private const int LZFSE_ENCODE_M_STATES = 64;
        private const int LZFSE_ENCODE_D_STATES = 256;
        private const int LZFSE_ENCODE_LITERAL_STATES = 1024;

        private static readonly byte[] LzfseLExtraBits = new byte[20]
        {
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 3, 5, 8
        };
        private static readonly int[] LzfseLBaseValue = new int[20]
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 20, 28, 60
        };
        private static readonly byte[] LzfseMExtraBits = new byte[20]
        {
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 5, 8, 11
        };
        private static readonly int[] LzfseMBaseValue = new int[20]
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 24, 56, 312
        };
        private static readonly byte[] LzfseDExtraBits = BuildLzfseDExtraBits();
        private static readonly int[] LzfseDBaseValue = BuildLzfseDBaseValue();

        private static readonly byte[] LzfseFreqNbitsTable = new byte[32]
        {
            2, 3, 2, 5, 2, 3, 2, 8, 2, 3, 2, 5, 2, 3, 2, 14,
            2, 3, 2, 5, 2, 3, 2, 8, 2, 3, 2, 5, 2, 3, 2, 14
        };
        private static readonly sbyte[] LzfseFreqValueTable = new sbyte[32]
        {
            0, 2, 1, 4, 0, 3, 1, -1, 0, 2, 1, 5, 0, 3, 1, -2,
            0, 2, 1, 6, 0, 3, 1, -1, 0, 2, 1, 7, 0, 3, 1, -2
        };

        private static byte[] BuildLzfseDExtraBits()
        {
            byte[] t = new byte[64];
            for (int i = 0; i < 64; i++)
                t[i] = (byte)(i < 4 ? 0 : ((i - 4) / 4) + 1);
            // Wait: verify Apple lzfse_internal.h d_extra_bits[64]!
            // In Apple lzfse_encode_tables.h:
            //   0..3:   0,0,0,0 (base 0,1,2,3)
            //   4..7:   1,1,1,1 (base 4,6,8,10)
            //   8..11:  2,2,2,2 (base 12,16,20,24)
            //   ...
            //   60..63: 15,15,15,15 (base 131076, 163844, 196612, 229380; max = 229380 + 32767 = 262147? Wait: let's check!)
            //Wait: 0..3 -> 0 (4*1=4 -> next=4), 4..7 -> 1 (4*2=8 -> next=12), 8..11 -> 2 (4*4=16 -> next=28), ..., k-th group of 4 (g = i/4):
            // g=0: 0 bits; g=1: 1 bit; g=2: 2 bits; ... g=15 (60..63): 15 bits! Notice ((i - 4)/4) + 1 == i / 4 for all i >= 4!
            // Let's check sum: 4 * (1 + 2 + 4 + ... + 32768) = 4 * (65536 - 1) = 4 * 65535 = 262,140 (0 .. 262,139 = LZFSE_ENCODE_MAX_D_VALUE)!!
            // EXACT MATCH (262,139)!!
            return t;
        }

        private static int[] BuildLzfseDBaseValue()
        {
            int[] b = new int[64];
            int acc = 0;
            for (int i = 0; i < 64; i++)
            {
                b[i] = acc;
                acc += (1 << LzfseDExtraBits[i]);
            }
            return b;
        }

        private struct LzfseFseLitEntry
        {
            public byte K;
            public byte Symbol;
            public short Delta;
        }

        private struct LzfseFseValEntry
        {
            public byte TotalBits;
            public byte ValueBits;
            public short Delta;
            public int VBase;
        }

        private sealed class LzfseBackwardBitStream
        {
            private readonly byte[] _buf;
            private readonly int _start;
            private int _ptr;
            private ulong _accum;
            private int _accumNbits;

            public LzfseBackwardBitStream(byte[] buf, int payloadOffset, int payloadBytes, int nbits)
            {
                if (nbits < -7 || nbits > 0)
                    throw new InvalidDataException("Invalid LZFSE FSE bit alignment offset: " + nbits);
                if (payloadBytes < 0 || payloadOffset < 0 || payloadOffset + payloadBytes > buf.Length)
                    throw new InvalidDataException("LZFSE FSE payload out of bounds.");

                _buf = buf;
                _start = payloadOffset;
                int end = payloadOffset + payloadBytes;

                if (payloadBytes >= 8)
                {
                    _ptr = end - 8;
                    ulong raw = ReadUInt64LE(buf, _ptr);
                    _accum = raw << (-nbits);
                    _accumNbits = 64 + nbits;
                }
                else
                {
                    _ptr = payloadOffset;
                    ulong raw = 0UL;
                    for (int i = 0; i < payloadBytes; i++)
                        raw |= ((ulong)buf[payloadOffset + i] << (i * 8));
                    int totalValid = payloadBytes * 8 + nbits;
                    if (totalValid < 0)
                        throw new InvalidDataException("Negative valid bit count in short LZFSE FSE stream.");
                    _accum = totalValid > 0 ? (raw << (64 - payloadBytes * 8 - nbits)) : 0UL;
                    _accumNbits = totalValid;
                }
            }

            public void Flush()
            {
                while (_accumNbits <= 56 && _ptr > _start)
                {
                    byte b = _buf[--_ptr];
                    _accum |= ((ulong)b << (56 - _accumNbits));
                    _accumNbits += 8;
                }
            }

            public uint Pull(int k)
            {
                if (k == 0) return 0u;
                if (k < 0 || k > _accumNbits)
                    throw new InvalidDataException("LZFSE FSE bitstream underflow.");
                _accumNbits -= k;
                uint res = (uint)(_accum >> (64 - k));
                _accum <<= k;
                return res;
            }
        }

        private sealed class LzfseHeaderParsed
        {
            public uint NRawBytes;
            public uint NLiterals;
            public uint NMatches;
            public uint NLiteralPayloadBytes;
            public uint NLmdPayloadBytes;
            public int LiteralBits;
            public ushort[] LiteralState = new ushort[4];
            public int LmdBits;
            public ushort LState;
            public ushort MState;
            public ushort DState;
            public ushort[] LFreq = new ushort[LZFSE_ENCODE_L_SYMBOLS];
            public ushort[] MFreq = new ushort[LZFSE_ENCODE_M_SYMBOLS];
            public ushort[] DFreq = new ushort[LZFSE_ENCODE_D_SYMBOLS];
            public ushort[] LiteralFreq = new ushort[LZFSE_ENCODE_LITERAL_SYMBOLS];
        }

        public static byte[] DecompressLzfse(byte[] src, int offset, int count, int expectedUncompressedSize)
        {
            if (src == null) throw new ArgumentNullException("src");
            if (offset < 0 || count < 4 || offset + count > src.Length)
                throw new InvalidDataException("LZFSE stream too short (< 4 bytes).");

            int pos = offset;
            int end = offset + count;
            byte[] outBuf = new byte[Math.Max(256, expectedUncompressedSize > 0 ? Math.Min(expectedUncompressedSize, MaxAllowedAllocationBytes) : Math.Min(count * 4, MaxAllowedAllocationBytes))];
            int outPos = 0;
            bool sawEndOfStream = false;

            while (pos + 4 <= end)
            {
                uint magic = ReadUInt32LE(src, pos);
                if (magic == LZFSE_ENDOFSTREAM_BLOCK_MAGIC)
                {
                    pos += 4;
                    sawEndOfStream = true;
                    break;
                }
                else if (magic == LZFSE_UNCOMPRESSED_BLOCK_MAGIC)
                {
                    if (pos + 8 > end)
                        throw new InvalidDataException("Truncated LZFSE bvx- header.");
                    uint nRaw = ReadUInt32LE(src, pos + 4);
                    pos += 8;
                    if (nRaw > MaxAllowedAllocationBytes || pos + (long)nRaw > end)
                        throw new InvalidDataException("Truncated LZFSE bvx- payload.");
                    EnsureCapacity(ref outBuf, outPos + (int)nRaw);
                    Buffer.BlockCopy(src, pos, outBuf, outPos, (int)nRaw);
                    pos += (int)nRaw;
                    outPos += (int)nRaw;
                }
                else if (magic == LZFSE_COMPRESSEDLZVN_BLOCK_MAGIC)
                {
                    if (pos + 12 > end)
                        throw new InvalidDataException("Truncated LZFSE bvxn header.");
                    uint nRaw = ReadUInt32LE(src, pos + 4);
                    uint nPayload = ReadUInt32LE(src, pos + 8);
                    pos += 12;
                    if (nRaw > MaxAllowedAllocationBytes || pos + (long)nPayload > end)
                        throw new InvalidDataException("Truncated LZFSE bvxn payload.");

                    byte[] lzvnOut = DecompressLzvn(src, pos, (int)nPayload, (int)nRaw);
                    pos += (int)nPayload;
                    EnsureCapacity(ref outBuf, outPos + lzvnOut.Length);
                    Buffer.BlockCopy(lzvnOut, 0, outBuf, outPos, lzvnOut.Length);
                    outPos += lzvnOut.Length;
                }
                else if (magic == LZFSE_COMPRESSEDV1_BLOCK_MAGIC || magic == LZFSE_COMPRESSEDV2_BLOCK_MAGIC)
                {
                    int hdrBytes;
                    LzfseHeaderParsed hdr = (magic == LZFSE_COMPRESSEDV1_BLOCK_MAGIC)
                        ? ParseLzfseV1Header(src, pos, end, out hdrBytes)
                        : ParseLzfseV2Header(src, pos, end, out hdrBytes);

                    long payloadTotal = (long)hdr.NLiteralPayloadBytes + hdr.NLmdPayloadBytes;
                    if (pos + hdrBytes + payloadTotal > end)
                        throw new InvalidDataException("Truncated LZFSE compressed block payload.");

                    EnsureCapacity(ref outBuf, outPos + (int)hdr.NRawBytes);
                    DecodeLzfseFseBlock(src, pos + hdrBytes, hdr, outBuf, ref outPos);
                    pos += hdrBytes + (int)payloadTotal;
                }
                else
                {
                    throw new InvalidDataException(string.Format("Unknown LZFSE block magic 0x{0:X8}.", magic));
                }
            }

            if (!sawEndOfStream)
                throw new InvalidDataException("LZFSE stream missing bvx$ end-of-stream marker.");

            if (expectedUncompressedSize > 0 && outPos != expectedUncompressedSize)
            {
                throw new InvalidDataException(string.Format(
                    "LZFSE uncompressed length mismatch (expected {0} bytes, decoded {1} bytes).",
                    expectedUncompressedSize, outPos));
            }

            return TrimExact(outBuf, outPos);
        }

        private static LzfseHeaderParsed ParseLzfseV1Header(byte[] src, int pos, int end, out int headerBytes)
        {
            // lzfse_compressed_block_header_v1 is fixed 772 bytes:
            // 11 * 4B fields (44B) + 4*2B literal_state (8B) + 3*2B l/m/d_state (6B) + 2B align?
            // Let's check exact C struct layout of lzfse_compressed_block_header_v1:
            //   +0:  uint32 magic
            //   +4:  uint32 n_raw_bytes
            //   +8:  uint32 n_payload_bytes
            //   +12: uint32 n_literals
            //   +16: uint32 n_matches
            //   +20: uint32 n_literal_payload_bytes
            //   +24: uint32 n_lmd_payload_bytes
            //   +28: int32  literal_bits
            //   +32: uint16 literal_state[4] (8 bytes -> +32..+39)
            //   +40: int32  lmd_bits         (4 bytes -> +40..+43)
            //   +44: uint16 l_state          (2 bytes)
            //   +46: uint16 m_state          (2 bytes)
            //   +48: uint16 d_state          (2 bytes)
            //   +50: uint16 l_freq[20]       (40 bytes -> +50..+89)
            //   +90: uint16 m_freq[20]       (40 bytes -> +90..+129)
            //   +130:uint16 d_freq[64]       (128 bytes-> +130..+257)
            //   +258:uint16 literal_freq[256](512 bytes-> +258..+769)
            //   Total = 770 bytes, padded to 4-byte struct alignment -> 772 bytes!
            headerBytes = 772;
            if (pos + headerBytes > end)
                throw new InvalidDataException("Truncated LZFSE bvx1 header (< 772 bytes).");

            var h = new LzfseHeaderParsed();
            h.NRawBytes = ReadUInt32LE(src, pos + 4);
            h.NLiterals = ReadUInt32LE(src, pos + 12);
            h.NMatches = ReadUInt32LE(src, pos + 16);
            h.NLiteralPayloadBytes = ReadUInt32LE(src, pos + 20);
            h.NLmdPayloadBytes = ReadUInt32LE(src, pos + 24);
            h.LiteralBits = BitConverter.ToInt32(src, pos + 28);
            for (int i = 0; i < 4; i++)
                h.LiteralState[i] = ReadUInt16LE(src, pos + 32 + i * 2);
            h.LmdBits = BitConverter.ToInt32(src, pos + 40);
            h.LState = ReadUInt16LE(src, pos + 44);
            h.MState = ReadUInt16LE(src, pos + 46);
            h.DState = ReadUInt16LE(src, pos + 48);

            int fOff = pos + 50;
            for (int i = 0; i < LZFSE_ENCODE_L_SYMBOLS; i++, fOff += 2) h.LFreq[i] = ReadUInt16LE(src, fOff);
            for (int i = 0; i < LZFSE_ENCODE_M_SYMBOLS; i++, fOff += 2) h.MFreq[i] = ReadUInt16LE(src, fOff);
            for (int i = 0; i < LZFSE_ENCODE_D_SYMBOLS; i++, fOff += 2) h.DFreq[i] = ReadUInt16LE(src, fOff);
            for (int i = 0; i < LZFSE_ENCODE_LITERAL_SYMBOLS; i++, fOff += 2) h.LiteralFreq[i] = ReadUInt16LE(src, fOff);

            if (h.NRawBytes > MaxAllowedAllocationBytes)
                throw new InvalidDataException("LZFSE bvx1 block exceeds safety cap.");
            return h;
        }

        private static LzfseHeaderParsed ParseLzfseV2Header(byte[] src, int pos, int end, out int headerBytes)
        {
            if (pos + 32 > end)
                throw new InvalidDataException("Truncated LZFSE bvx2 fixed header (< 32 bytes).");

            var h = new LzfseHeaderParsed();
            h.NRawBytes = ReadUInt32LE(src, pos + 4);
            ulong pf0 = ReadUInt64LE(src, pos + 8);
            ulong pf1 = ReadUInt64LE(src, pos + 16);
            ulong pf2 = ReadUInt64LE(src, pos + 24);

            h.NLiterals = (uint)(pf0 & 0xFFFFFUL);
            h.NLiteralPayloadBytes = (uint)((pf0 >> 20) & 0xFFFFFUL);
            h.NMatches = (uint)((pf0 >> 40) & 0xFFFFFUL);
            h.LiteralBits = (int)((pf0 >> 60) & 7UL) - 7;

            h.LiteralState[0] = (ushort)(pf1 & 0x3FFUL);
            h.LiteralState[1] = (ushort)((pf1 >> 10) & 0x3FFUL);
            h.LiteralState[2] = (ushort)((pf1 >> 20) & 0x3FFUL);
            h.LiteralState[3] = (ushort)((pf1 >> 30) & 0x3FFUL);
            h.NLmdPayloadBytes = (uint)((pf1 >> 40) & 0xFFFFFUL);
            h.LmdBits = (int)((pf1 >> 60) & 7UL) - 7;

            uint hdrSize = (uint)(pf2 & 0xFFFFFFFFUL);
            h.LState = (ushort)((pf2 >> 32) & 0x3FFUL);
            h.MState = (ushort)((pf2 >> 42) & 0x3FFUL);
            h.DState = (ushort)((pf2 >> 52) & 0x3FFUL);

            if (hdrSize < 32 || pos + (long)hdrSize > end || h.NRawBytes > MaxAllowedAllocationBytes)
                throw new InvalidDataException("Invalid LZFSE bvx2 header_size or n_raw_bytes.");

            headerBytes = (int)hdrSize;

            // Unpack 360 frequency entries from compressed bitstream at [pos + 32 .. pos + headerBytes]
            const int TotalFreqSymbols = LZFSE_ENCODE_L_SYMBOLS + LZFSE_ENCODE_M_SYMBOLS + LZFSE_ENCODE_D_SYMBOLS + LZFSE_ENCODE_LITERAL_SYMBOLS;
            ushort[] allFreq = new ushort[TotalFreqSymbols];
            int bitBytePos = pos + 32;
            int bitEndPos = pos + headerBytes;
            ulong accum = 0UL;
            int accumBits = 0;

            for (int i = 0; i < TotalFreqSymbols; i++)
            {
                while (accumBits < 16 && bitBytePos < bitEndPos)
                {
                    accum |= ((ulong)src[bitBytePos++] << accumBits);
                    accumBits += 8;
                }
                int idx5 = (int)(accum & 31UL);
                int nbits = LzfseFreqNbitsTable[idx5];
                if (nbits > accumBits)
                    throw new InvalidDataException("Truncated LZFSE bvx2 compressed frequency table.");

                int sv = LzfseFreqValueTable[idx5];
                ushort val;
                if (sv >= 0)
                {
                    val = (ushort)sv;
                }
                else if (sv == -1)
                {
                    // 8 bits total: 4-bit prefix + 4-bit offset -> 8 + [0..15]
                    val = (ushort)(8 + ((accum >> 4) & 0xFUL));
                }
                else
                {
                    // 14 bits total: 4-bit prefix + 10-bit offset -> 24 + [0..1023]
                    val = (ushort)(24 + ((accum >> 4) & 0x3FFUL));
                }

                accum >>= nbits;
                accumBits -= nbits;
                allFreq[i] = val;
            }

            int cur = 0;
            Array.Copy(allFreq, cur, h.LFreq, 0, LZFSE_ENCODE_L_SYMBOLS); cur += LZFSE_ENCODE_L_SYMBOLS;
            Array.Copy(allFreq, cur, h.MFreq, 0, LZFSE_ENCODE_M_SYMBOLS); cur += LZFSE_ENCODE_M_SYMBOLS;
            Array.Copy(allFreq, cur, h.DFreq, 0, LZFSE_ENCODE_D_SYMBOLS); cur += LZFSE_ENCODE_D_SYMBOLS;
            Array.Copy(allFreq, cur, h.LiteralFreq, 0, LZFSE_ENCODE_LITERAL_SYMBOLS);
            return h;
        }

        private static LzfseFseLitEntry[] BuildLzfseLitDecoder(int nstates, ushort[] freq)
        {
            var table = new LzfseFseLitEntry[nstates];
            int sum = 0;
            for (int i = 0; i < freq.Length; i++) sum += freq[i];
            if (sum == 0)
                return table; // Valid only when NLiterals == 0
            if (sum != nstates)
                throw new InvalidDataException(string.Format("LZFSE literal frequency sum {0} != {1}.", sum, nstates));

            int nClz = CountLeadingZeros32((uint)nstates);
            int idx = 0;
            for (int sym = 0; sym < freq.Length; sym++)
            {
                int f = freq[sym];
                if (f == 0) continue;
                int k = CountLeadingZeros32((uint)f) - nClz;
                int j0 = ((2 * nstates) >> k) - f;

                for (int j = 0; j < f; j++)
                {
                    var e = new LzfseFseLitEntry();
                    e.Symbol = (byte)sym;
                    if (j < j0)
                    {
                        e.K = (byte)k;
                        e.Delta = (short)(((f + j) << k) - nstates);
                    }
                    else
                    {
                        e.K = (byte)(k - 1);
                        e.Delta = (short)((j - j0) << (k - 1));
                    }
                    table[idx++] = e;
                }
            }
            return table;
        }

        private static LzfseFseValEntry[] BuildLzfseValDecoder(int nstates, ushort[] freq, byte[] vbits, int[] vbase)
        {
            var table = new LzfseFseValEntry[nstates];
            int sum = 0;
            for (int i = 0; i < freq.Length; i++) sum += freq[i];
            if (sum == 0)
                return table;
            if (sum != nstates)
                throw new InvalidDataException(string.Format("LZFSE LMD frequency sum {0} != {1}.", sum, nstates));

            int nClz = CountLeadingZeros32((uint)nstates);
            int idx = 0;
            for (int sym = 0; sym < freq.Length; sym++)
            {
                int f = freq[sym];
                if (f == 0) continue;
                int k = CountLeadingZeros32((uint)f) - nClz;
                int j0 = ((2 * nstates) >> k) - f;
                byte vb = vbits[sym];
                int baseVal = vbase[sym];

                for (int j = 0; j < f; j++)
                {
                    var e = new LzfseFseValEntry();
                    e.ValueBits = vb;
                    e.VBase = baseVal;
                    if (j < j0)
                    {
                        e.TotalBits = (byte)(k + vb);
                        e.Delta = (short)(((f + j) << k) - nstates);
                    }
                    else
                    {
                        e.TotalBits = (byte)((k - 1) + vb);
                        e.Delta = (short)((j - j0) << (k - 1));
                    }
                    table[idx++] = e;
                }
            }
            return table;
        }

        private static void DecodeLzfseFseBlock(byte[] src, int payloadStart, LzfseHeaderParsed h, byte[] dst, ref int outPos)
        {
            int blockStartOutPos = outPos;
            int targetOutEnd = blockStartOutPos + (int)h.NRawBytes;

            // 1. Decode 4-way interleaved literal stream
            byte[] literals = new byte[h.NLiterals];
            if (h.NLiterals > 0)
            {
                var litTable = BuildLzfseLitDecoder(LZFSE_ENCODE_LITERAL_STATES, h.LiteralFreq);
                var litIn = new LzfseBackwardBitStream(src, payloadStart, (int)h.NLiteralPayloadBytes, h.LiteralBits);
                int s0 = h.LiteralState[0];
                int s1 = h.LiteralState[1];
                int s2 = h.LiteralState[2];
                int s3 = h.LiteralState[3];
                if (s0 >= LZFSE_ENCODE_LITERAL_STATES || s1 >= LZFSE_ENCODE_LITERAL_STATES ||
                    s2 >= LZFSE_ENCODE_LITERAL_STATES || s3 >= LZFSE_ENCODE_LITERAL_STATES)
                {
                    throw new InvalidDataException("LZFSE initial literal FSE state out of range.");
                }

                uint i = 0;
                for (; i + 4 <= h.NLiterals; i += 4)
                {
                    litIn.Flush();
                    literals[i + 0] = DecodeLitStep(litTable, litIn, ref s0);
                    literals[i + 1] = DecodeLitStep(litTable, litIn, ref s1);
                    literals[i + 2] = DecodeLitStep(litTable, litIn, ref s2);
                    literals[i + 3] = DecodeLitStep(litTable, litIn, ref s3);
                }
                if (i < h.NLiterals)
                {
                    litIn.Flush();
                    if (i < h.NLiterals) literals[i++] = DecodeLitStep(litTable, litIn, ref s0);
                    if (i < h.NLiterals) literals[i++] = DecodeLitStep(litTable, litIn, ref s1);
                    if (i < h.NLiterals) literals[i++] = DecodeLitStep(litTable, litIn, ref s2);
                }
            }

            // 2. Decode LMD stream and execute LZ77 matches
            int litCursor = 0;
            if (h.NMatches > 0)
            {
                var lTable = BuildLzfseValDecoder(LZFSE_ENCODE_L_STATES, h.LFreq, LzfseLExtraBits, LzfseLBaseValue);
                var mTable = BuildLzfseValDecoder(LZFSE_ENCODE_M_STATES, h.MFreq, LzfseMExtraBits, LzfseMBaseValue);
                var dTable = BuildLzfseValDecoder(LZFSE_ENCODE_D_STATES, h.DFreq, LzfseDExtraBits, LzfseDBaseValue);

                int lmdStart = payloadStart + (int)h.NLiteralPayloadBytes;
                var lmdIn = new LzfseBackwardBitStream(src, lmdStart, (int)h.NLmdPayloadBytes, h.LmdBits);

                int lState = h.LState;
                int mState = h.MState;
                int dState = h.DState;
                if (lState >= LZFSE_ENCODE_L_STATES || mState >= LZFSE_ENCODE_M_STATES || dState >= LZFSE_ENCODE_D_STATES)
                    throw new InvalidDataException("LZFSE initial L/M/D state out of range.");

                int prevD = -1;
                for (uint m = 0; m < h.NMatches; m++)
                {
                    lmdIn.Flush();
                    int L = DecodeValStep(lTable, lmdIn, ref lState);
                    int M = DecodeValStep(mTable, lmdIn, ref mState);
                    int newD = DecodeValStep(dTable, lmdIn, ref dState);
                    int D = (newD == 0) ? prevD : newD;
                    prevD = D;

                    if (L < 0 || litCursor + L > literals.Length)
                        throw new InvalidDataException("LZFSE literal count exceeds decoded literal buffer.");
                    if (outPos + L + M > targetOutEnd)
                        throw new InvalidDataException("LZFSE block output overflows declared n_raw_bytes.");

                    if (L > 0)
                    {
                        Buffer.BlockCopy(literals, litCursor, dst, outPos, L);
                        litCursor += L;
                        outPos += L;
                    }

                    if (M > 0)
                    {
                        if (D <= 0 || D > outPos)
                            throw new InvalidDataException(string.Format("LZFSE match distance {0} exceeds output offset {1}.", D, outPos));
                        CopyOverlapMatch(dst, ref outPos, D, M);
                    }
                }
            }

            // Copy any trailing literals after final match
            int remLits = literals.Length - litCursor;
            if (remLits > 0)
            {
                if (outPos + remLits > targetOutEnd)
                    throw new InvalidDataException("LZFSE trailing literals overflow n_raw_bytes.");
                Buffer.BlockCopy(literals, litCursor, dst, outPos, remLits);
                outPos += remLits;
            }

            if (outPos != targetOutEnd)
                throw new InvalidDataException("LZFSE decoded byte count did not match n_raw_bytes.");
        }

        private static byte DecodeLitStep(LzfseFseLitEntry[] table, LzfseBackwardBitStream bs, ref int state)
        {
            LzfseFseLitEntry e = table[state];
            uint bits = bs.Pull(e.K);
            state = e.Delta + (int)bits;
            return e.Symbol;
        }

        private static int DecodeValStep(LzfseFseValEntry[] table, LzfseBackwardBitStream bs, ref int state)
        {
            LzfseFseValEntry e = table[state];
            uint bits = bs.Pull(e.TotalBits);
            state = e.Delta + (int)(bits >> e.ValueBits);
            uint valMask = e.ValueBits > 0 ? ((1u << e.ValueBits) - 1u) : 0u;
            return e.VBase + (int)(bits & valMask);
        }

        // =========================================================================
        // 6. Apple com.apple.decmpfs Dispatcher (Types 3, 4, 7, 8, 11, 12)
        // =========================================================================

        public static byte[] DecompressAppleDecmpfsPayload(
            uint compressionType,
            ulong uncompressedSize,
            byte[] inlinePayload,
            int inlineOffset,
            int inlineLength,
            Func<byte[]> readResourceFork,
            bool isHfsPlusResourceFork)
        {
            if (uncompressedSize == 0)
                return new byte[0];
            if (uncompressedSize > (ulong)MaxAllowedAllocationBytes)
                throw new NotSupportedException("Compressed decmpfs file exceeds 256 MiB in-memory safety ceiling.");

            int expected = (int)uncompressedSize;

            // Inline xattr types: 3 (Zlib), 7 (LZVN), 11 (LZFSE)
            if (compressionType == 3 || compressionType == 7 || compressionType == 11)
            {
                if (inlinePayload == null || inlineLength <= 0 || inlineOffset + inlineLength > inlinePayload.Length)
                    throw new InvalidDataException("Missing inline decmpfs payload for compression type " + compressionType + ".");

                // First byte 0xFF indicates raw uncompressed literal data when compression was not beneficial
                if (inlinePayload[inlineOffset] == 0xFF)
                {
                    if (inlineLength - 1 < expected)
                        throw new InvalidDataException("Truncated uncompressed 0xFF inline decmpfs payload.");
                    byte[] raw = new byte[expected];
                    Buffer.BlockCopy(inlinePayload, inlineOffset + 1, raw, 0, expected);
                    return raw;
                }

                if (compressionType == 3)
                    return DecompressZlib(inlinePayload, inlineOffset, inlineLength, expected);
                if (compressionType == 7)
                    return DecompressLzvn(inlinePayload, inlineOffset, inlineLength, expected);
                return DecompressLzfse(inlinePayload, inlineOffset, inlineLength, expected);
            }

            // Resource-fork chunked types: 4 (Zlib), 8 (LZVN), 12 (LZFSE)
            if (compressionType == 4 || compressionType == 8 || compressionType == 12)
            {
                if (readResourceFork == null)
                    throw new InvalidDataException("Resource fork reader unavailable for decmpfs type " + compressionType + ".");
                byte[] rsrc = readResourceFork();
                if (rsrc == null || rsrc.Length < 8)
                    throw new InvalidDataException("Missing or truncated Apple Resource Fork for decmpfs type " + compressionType + ".");

                const int ChunkSize = 65536;
                int numChunks = (expected + ChunkSize - 1) / ChunkSize;
                byte[] outBuf = new byte[expected];
                int outPos = 0;

                if (compressionType == 4)
                {
                    // Type 4 stores a standard Apple Resource Fork header: uint32 BE dataOffset at +0 (typically 0x100).
                    // At dataOffset + 4 sits uint32 LE numBlocks followed by { uint32 LE relOff, uint32 LE size }[numBlocks].
                    uint rsrcDataOff = ReadUInt32BE(rsrc, 0);
                    int tableBase = (rsrcDataOff >= 4 && rsrcDataOff + 8 <= rsrc.Length) ? (int)rsrcDataOff + 4 : 0;
                    uint numBlocks = ReadUInt32LE(rsrc, tableBase);
                    if (numBlocks != (uint)numChunks || tableBase + 4 + numBlocks * 8L > rsrc.Length)
                        throw new InvalidDataException("Invalid decmpfs type-4 Zlib resource block table.");

                    for (int c = 0; c < numChunks; c++)
                    {
                        uint relOff = ReadUInt32LE(rsrc, tableBase + 4 + c * 8);
                        uint cSize = ReadUInt32LE(rsrc, tableBase + 4 + c * 8 + 4);
                        int absOff = tableBase + (int)relOff;
                        int wantUnc = Math.Min(ChunkSize, expected - outPos);
                        if (cSize == 0 || absOff < 0 || absOff + (long)cSize > rsrc.Length)
                            throw new InvalidDataException("Out-of-bounds decmpfs type-4 Zlib chunk.");

                        byte[] chunkUnc;
                        if (rsrc[absOff] == 0xFF)
                        {
                            if ((int)cSize - 1 < wantUnc)
                                throw new InvalidDataException("Truncated raw 0xFF chunk in decmpfs type 4.");
                            chunkUnc = new byte[wantUnc];
                            Buffer.BlockCopy(rsrc, absOff + 1, chunkUnc, 0, wantUnc);
                        }
                        else
                        {
                            chunkUnc = DecompressZlib(rsrc, absOff, (int)cSize, wantUnc);
                        }
                        if (chunkUnc.Length != wantUnc)
                            throw new InvalidDataException("Decoded Zlib chunk length mismatch in decmpfs type 4.");
                        Buffer.BlockCopy(chunkUnc, 0, outBuf, outPos, wantUnc);
                        outPos += wantUnc;
                    }
                    return outBuf;
                }

                // Types 8 (LZVN) & 12 (LZFSE):
                // Either starts directly with uint32 LE offsetTable[numChunks + 1] (where offsetTable[0] == (numChunks + 1) * 4),
                // OR (on HFS+ resource forks) starts after Apple Resource Fork header at ReadUInt32BE(rsrc, 0) + 4!
                int chunkTableBase = 0;
                uint firstOffDirect = ReadUInt32LE(rsrc, 0);
                if (firstOffDirect != (uint)((numChunks + 1) * 4))
                {
                    uint beDataOff = ReadUInt32BE(rsrc, 0);
                    if (beDataOff >= 16 && beDataOff + 4 + (numChunks + 1) * 4L <= rsrc.Length &&
                        ReadUInt32LE(rsrc, (int)beDataOff + 4) == (uint)((numChunks + 1) * 4))
                    {
                        chunkTableBase = (int)beDataOff + 4;
                    }
                }

                if (chunkTableBase + (numChunks + 1) * 4L > rsrc.Length)
                    throw new InvalidDataException("Truncated decmpfs chunk offset table.");

                for (int c = 0; c < numChunks; c++)
                {
                    uint startRel = ReadUInt32LE(rsrc, chunkTableBase + c * 4);
                    uint endRel = ReadUInt32LE(rsrc, chunkTableBase + (c + 1) * 4);
                    if (endRel <= startRel || chunkTableBase + (long)endRel > rsrc.Length)
                        throw new InvalidDataException("Invalid chunk bounds in decmpfs type " + compressionType + ".");

                    int absOff = chunkTableBase + (int)startRel;
                    int cLen = (int)(endRel - startRel);
                    int wantUnc = Math.Min(ChunkSize, expected - outPos);

                    byte[] chunkUnc;
                    if (rsrc[absOff] == 0xFF && cLen == wantUnc + 1)
                    {
                        chunkUnc = new byte[wantUnc];
                        Buffer.BlockCopy(rsrc, absOff + 1, chunkUnc, 0, wantUnc);
                    }
                    else if (compressionType == 8)
                    {
                        chunkUnc = DecompressLzvn(rsrc, absOff, cLen, wantUnc);
                    }
                    else
                    {
                        chunkUnc = DecompressLzfse(rsrc, absOff, cLen, wantUnc);
                    }

                    if (chunkUnc.Length != wantUnc)
                        throw new InvalidDataException("Decoded chunk length mismatch in decmpfs type " + compressionType + ".");
                    Buffer.BlockCopy(chunkUnc, 0, outBuf, outPos, wantUnc);
                    outPos += wantUnc;
                }
                return outBuf;
            }

            throw new NotSupportedException("Unsupported Apple decmpfs compression type: " + compressionType + ".");
        }

        // =========================================================================
        // 7. RFC 8878 Zstandard (Zstd) Frame + Block + Huffman + FSE + xxHash64
        // =========================================================================

        private const uint ZSTD_FRAME_MAGIC = 0xFD2FB528u;
        private const uint ZSTD_SKIPPABLE_MASK = 0xFFFFFFF0u;
        private const uint ZSTD_SKIPPABLE_MAGIC = 0x184D2A50u;

        private static readonly short[] ZstdDefaultLLNorm = new short[36]
        {
            4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1,
            2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1,
            -1, -1, -1, -1
        };
        private static readonly int[] ZstdLLBaseline = new int[36]
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
            16, 18, 20, 22, 24, 28, 32, 40, 48, 64, 128, 256, 512, 1024, 2048, 4096,
            8192, 16384, 32768, 65536
        };
        private static readonly byte[] ZstdLLAddBits = new byte[36]
        {
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            1, 1, 1, 1, 2, 2, 3, 3, 4, 6, 7, 8, 9, 10, 11, 12,
            13, 14, 15, 16
        };

        private static readonly short[] ZstdDefaultMLNorm = new short[53]
        {
            1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1,
            -1, -1, -1, -1, -1
        };
        private static readonly int[] ZstdMLBaseline = new int[53]
        {
            3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18,
            19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34,
            35, 37, 39, 41, 43, 47, 51, 59, 67, 83, 99, 131, 259, 515, 1027, 2051,
            4099, 8195, 16387, 32771, 65539
        };
        private static readonly byte[] ZstdMLAddBits = new byte[53]
        {
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 7, 8, 9, 10, 11,
            12, 13, 14, 15, 16
        };

        private static readonly short[] ZstdDefaultOFNorm = new short[29]
        {
            1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1
        };

        private struct ZstdFseEntry
        {
            public byte Symbol;
            public byte NumBits;
            public ushort NewStateBase;
            public int ValueBaseline;
            public byte ValueAddBits;
        }

        private sealed class ZstdHuffmanTable
        {
            public int MaxBits;
            public byte[] Symbols;
            public byte[] NumBits;
        }

        private sealed class ZstdFrameState
        {
            public int Rep0 = 1;
            public int Rep1 = 4;
            public int Rep2 = 8;
            public ZstdHuffmanTable PrevHuf;
            public ZstdFseEntry[] PrevLL;
            public int PrevLLLog;
            public ZstdFseEntry[] PrevOF;
            public int PrevOFLog;
            public ZstdFseEntry[] PrevML;
            public int PrevMLLog;
        }

        private sealed class ZstdRevBitReader
        {
            private readonly byte[] _buf;
            private readonly int _start;
            private int _bytePos;
            private int _bitOffsetInByte; // Remaining valid bits in _buf[_bytePos] (1..8)

            public ZstdRevBitReader(byte[] buf, int offset, int length)
            {
                if (length <= 0 || offset < 0 || offset + length > buf.Length)
                    throw new InvalidDataException("Empty Zstd backward bitstream.");

                _buf = buf;
                _start = offset;
                _bytePos = offset + length - 1;
                byte last = buf[_bytePos];
                if (last == 0)
                    throw new InvalidDataException("Invalid Zstd backward bitstream padding marker (last byte == 0).");

                int highestOne = 7;
                while (highestOne > 0 && ((last >> highestOne) & 1) == 0)
                    highestOne--;

                // Consume sentinel '1' bit; remaining bits below it are [highestOne - 1 .. 0] -> highestOne bits
                _bitOffsetInByte = highestOne;
                if (_bitOffsetInByte == 0)
                {
                    _bytePos--;
                    _bitOffsetInByte = 8;
                }
            }

            public bool IsDepleted
            {
                get { return _bytePos < _start; }
            }

            public uint ReadBits(int count)
            {
                if (count == 0) return 0u;
                if (count < 0 || count > 31)
                    throw new InvalidDataException("Invalid Zstd bit read width: " + count);

                uint result = 0u;
                int needed = count;
                while (needed > 0)
                {
                    if (_bytePos < _start)
                        throw new InvalidDataException("Zstd backward bitstream underflow.");

                    int take = Math.Min(needed, _bitOffsetInByte);
                    int shift = _bitOffsetInByte - take;
                    uint chunk = (uint)((_buf[_bytePos] >> shift) & ((1 << take) - 1));
                    result = (result << take) | chunk;

                    _bitOffsetInByte -= take;
                    needed -= take;
                    if (_bitOffsetInByte == 0)
                    {
                        _bytePos--;
                        _bitOffsetInByte = 8;
                    }
                }
                return result;
            }

            public uint PeekBitsZeroPadded(int count)
            {
                if (count == 0) return 0u;
                int savedByte = _bytePos;
                int savedOff = _bitOffsetInByte;

                uint result = 0u;
                int needed = count;
                while (needed > 0 && _bytePos >= _start)
                {
                    int take = Math.Min(needed, _bitOffsetInByte);
                    int shift = _bitOffsetInByte - take;
                    uint chunk = (uint)((_buf[_bytePos] >> shift) & ((1 << take) - 1));
                    result = (result << take) | chunk;
                    _bitOffsetInByte -= take;
                    needed -= take;
                    if (_bitOffsetInByte == 0)
                    {
                        _bytePos--;
                        _bitOffsetInByte = 8;
                    }
                }
                if (needed > 0)
                    result <<= needed;

                _bytePos = savedByte;
                _bitOffsetInByte = savedOff;
                return result;
            }

            public void ConsumeBitsAllowZeroPad(int count)
            {
                int rem = count;
                while (rem > 0 && _bytePos >= _start)
                {
                    int take = Math.Min(rem, _bitOffsetInByte);
                    _bitOffsetInByte -= take;
                    rem -= take;
                    if (_bitOffsetInByte == 0)
                    {
                        _bytePos--;
                        _bitOffsetInByte = 8;
                    }
                }
            }
        }

        public static byte[] DecompressZstd(byte[] src, int offset, int count, int expectedUncompressedSize)
        {
            if (src == null) throw new ArgumentNullException("src");
            if (offset < 0 || count < 4 || offset + count > src.Length)
                throw new InvalidDataException("Zstd stream too short (< 4 bytes).");

            int pos = offset;
            int end = offset + count;
            byte[] outBuf = new byte[Math.Max(256, expectedUncompressedSize > 0 ? Math.Min(expectedUncompressedSize, MaxAllowedAllocationBytes) : Math.Min(count * 4, MaxAllowedAllocationBytes))];
            int outPos = 0;
            int framesDecoded = 0;

            while (pos < end)
            {
                // Allow trailing zero sector padding after at least one complete Zstd frame (e.g., Btrfs 4 KiB extent padding)
                if (framesDecoded > 0 && src[pos] == 0)
                {
                    bool allZero = true;
                    for (int z = pos; z < end; z++)
                    {
                        if (src[z] != 0) { allZero = false; break; }
                    }
                    if (allZero) break;
                }

                if (pos + 4 > end)
                    throw new InvalidDataException("Truncated Zstd frame magic.");

                uint magic = ReadUInt32LE(src, pos);
                pos += 4;

                if ((magic & ZSTD_SKIPPABLE_MASK) == ZSTD_SKIPPABLE_MAGIC)
                {
                    if (pos + 4 > end) throw new InvalidDataException("Truncated Zstd skippable frame size.");
                    uint skipLen = ReadUInt32LE(src, pos);
                    pos += 4;
                    if (pos + (long)skipLen > end) throw new InvalidDataException("Truncated Zstd skippable frame payload.");
                    pos += (int)skipLen;
                    framesDecoded++;
                    continue;
                }

                if (magic != ZSTD_FRAME_MAGIC)
                    throw new InvalidDataException(string.Format("Invalid Zstd frame magic 0x{0:X8}.", magic));

                if (pos >= end) throw new InvalidDataException("Truncated Zstd Frame_Header_Descriptor.");
                byte fhd = src[pos++];
                int fcsFlag = (fhd >> 6) & 3;
                bool singleSegment = ((fhd >> 5) & 1) != 0;
                int unusedBit = (fhd >> 3) & 1;
                bool hasContentChecksum = ((fhd >> 2) & 1) != 0;
                int dictIdFlag = fhd & 3;
                if (unusedBit != 0)
                    throw new InvalidDataException("Zstd Frame_Header_Descriptor reserved bit is non-zero.");

                ulong windowSize = 8UL * 1048576UL;
                if (!singleSegment)
                {
                    if (pos >= end) throw new InvalidDataException("Truncated Zstd Window_Descriptor.");
                    byte wd = src[pos++];
                    int exp = wd >> 3;
                    int mantissa = wd & 7;
                    ulong winBase = 1UL << (10 + exp);
                    windowSize = winBase + (winBase >> 3) * (ulong)mantissa;
                }

                int dictBytes = (dictIdFlag == 3) ? 4 : dictIdFlag;
                if (dictBytes > 0)
                {
                    if (pos + dictBytes > end) throw new InvalidDataException("Truncated Zstd Dictionary_ID.");
                    uint dictId = 0;
                    for (int d = 0; d < dictBytes; d++) dictId |= ((uint)src[pos++] << (d * 8));
                    if (dictId != 0)
                        throw new NotSupportedException("Zstd external dictionary ID 0x" + dictId.ToString("X") + " is not supported.");
                }

                long declaredFrameSize = -1;
                if (fcsFlag == 0)
                {
                    if (singleSegment)
                    {
                        if (pos >= end) throw new InvalidDataException("Truncated 1-byte Zstd Frame_Content_Size.");
                        declaredFrameSize = src[pos++];
                    }
                }
                else if (fcsFlag == 1)
                {
                    if (pos + 2 > end) throw new InvalidDataException("Truncated 2-byte Zstd Frame_Content_Size.");
                    declaredFrameSize = ReadUInt16LE(src, pos) + 256L;
                    pos += 2;
                }
                else if (fcsFlag == 2)
                {
                    if (pos + 4 > end) throw new InvalidDataException("Truncated 4-byte Zstd Frame_Content_Size.");
                    declaredFrameSize = ReadUInt32LE(src, pos);
                    pos += 4;
                }
                else
                {
                    if (pos + 8 > end) throw new InvalidDataException("Truncated 8-byte Zstd Frame_Content_Size.");
                    ulong fcs64 = ReadUInt64LE(src, pos);
                    pos += 8;
                    if (fcs64 > (ulong)MaxAllowedAllocationBytes)
                        throw new InvalidDataException("Zstd Frame_Content_Size exceeds safety cap.");
                    declaredFrameSize = (long)fcs64;
                }

                if (singleSegment && declaredFrameSize >= 0)
                    windowSize = (ulong)declaredFrameSize;

                int frameStartOutPos = outPos;
                var frameState = new ZstdFrameState();
                bool lastBlock = false;

                while (!lastBlock)
                {
                    if (pos + 3 > end)
                        throw new InvalidDataException("Truncated 3-byte Zstd block header.");
                    uint bh = (uint)(src[pos] | (src[pos + 1] << 8) | (src[pos + 2] << 16));
                    pos += 3;

                    lastBlock = (bh & 1u) != 0;
                    uint blockType = (bh >> 1) & 3u;
                    int blockSize = (int)(bh >> 3);

                    if (blockType == 3u)
                        throw new InvalidDataException("Reserved Zstd block type 3 encountered.");

                    if (blockType == 0u) // Raw_Block
                    {
                        if (pos + blockSize > end)
                            throw new InvalidDataException("Truncated Zstd Raw_Block.");
                        EnsureCapacity(ref outBuf, outPos + blockSize);
                        Buffer.BlockCopy(src, pos, outBuf, outPos, blockSize);
                        pos += blockSize;
                        outPos += blockSize;
                    }
                    else if (blockType == 1u) // RLE_Block
                    {
                        if (pos >= end)
                            throw new InvalidDataException("Truncated Zstd RLE_Block.");
                        byte val = src[pos++];
                        EnsureCapacity(ref outBuf, outPos + blockSize);
                        for (int r = 0; r < blockSize; r++)
                            outBuf[outPos++] = val;
                    }
                    else // Compressed_Block (blockType == 2)
                    {
                        if (pos + blockSize > end)
                            throw new InvalidDataException("Truncated Zstd Compressed_Block.");
                        DecodeZstdCompressedBlock(src, pos, blockSize, frameState, ref outBuf, ref outPos, frameStartOutPos, windowSize);
                        pos += blockSize;
                    }
                }

                int frameLen = outPos - frameStartOutPos;
                if (declaredFrameSize >= 0 && frameLen != declaredFrameSize)
                {
                    throw new InvalidDataException(string.Format(
                        "Zstd Frame_Content_Size mismatch (declared {0} bytes, decoded {1} bytes).",
                        declaredFrameSize, frameLen));
                }

                if (hasContentChecksum)
                {
                    if (pos + 4 > end)
                        throw new InvalidDataException("Truncated Zstd 4-byte xxHash64 content checksum.");
                    uint expectedCrc = ReadUInt32LE(src, pos);
                    pos += 4;
                    uint actualCrc = (uint)(ComputeXxHash64(outBuf, frameStartOutPos, frameLen, 0UL) & 0xFFFFFFFFUL);
                    if (expectedCrc != actualCrc)
                    {
                        throw new InvalidDataException(string.Format(
                            "Zstd xxHash64 content checksum mismatch (expected 0x{0:X8}, computed 0x{1:X8}).",
                            expectedCrc, actualCrc));
                    }
                }

                framesDecoded++;
            }

            if (framesDecoded == 0)
                throw new InvalidDataException("No valid Zstd frames decoded.");

            return TrimExact(outBuf, outPos);
        }

        private static void DecodeZstdCompressedBlock(
            byte[] src,
            int blockOffset,
            int blockSize,
            ZstdFrameState state,
            ref byte[] outBuf,
            ref int outPos,
            int frameStartOutPos,
            ulong windowSize)
        {
            if (blockSize < 2)
                throw new InvalidDataException("Zstd Compressed_Block < 2 bytes.");

            int p = blockOffset;
            int blockEnd = blockOffset + blockSize;

            // 1. Literals Section
            byte litHdr0 = src[p];
            int litBlockType = litHdr0 & 3;
            int sizeFormat = (litHdr0 >> 2) & 3;
            byte[] literals;

            if (litBlockType == 0 || litBlockType == 1) // Raw or RLE literals
            {
                int regenSize;
                if (sizeFormat == 0 || sizeFormat == 2)
                {
                    regenSize = litHdr0 >> 3;
                    p += 1;
                }
                else if (sizeFormat == 1)
                {
                    if (p + 2 > blockEnd) throw new InvalidDataException("Truncated Zstd literal header.");
                    regenSize = ((litHdr0 | (src[p + 1] << 8)) >> 4) & 0xFFF;
                    p += 2;
                }
                else
                {
                    if (p + 3 > blockEnd) throw new InvalidDataException("Truncated Zstd literal header.");
                    regenSize = (litHdr0 | (src[p + 1] << 8) | (src[p + 2] << 16)) >> 4;
                    p += 3;
                }

                literals = new byte[regenSize];
                if (litBlockType == 0)
                {
                    if (p + regenSize > blockEnd) throw new InvalidDataException("Truncated Zstd Raw_Literals_Block.");
                    Buffer.BlockCopy(src, p, literals, 0, regenSize);
                    p += regenSize;
                }
                else
                {
                    if (p + 1 > blockEnd) throw new InvalidDataException("Truncated Zstd RLE_Literals_Block.");
                    byte rleVal = src[p++];
                    for (int i = 0; i < regenSize; i++) literals[i] = rleVal;
                }
            }
            else // Compressed_Literals_Block (2) or Treeless_Literals_Block (3)
            {
                bool fourStreams = sizeFormat != 0;
                int regenSize;
                int compSize;

                if (sizeFormat == 0 || sizeFormat == 1)
                {
                    if (p + 3 > blockEnd) throw new InvalidDataException("Truncated 3B Zstd compressed literal header.");
                    uint v = (uint)(src[p] | (src[p + 1] << 8) | (src[p + 2] << 16));
                    regenSize = (int)((v >> 4) & 0x3FFu);
                    compSize = (int)((v >> 14) & 0x3FFu);
                    p += 3;
                }
                else if (sizeFormat == 2)
                {
                    if (p + 4 > blockEnd) throw new InvalidDataException("Truncated 4B Zstd compressed literal header.");
                    uint v = ReadUInt32LE(src, p);
                    regenSize = (int)((v >> 4) & 0x3FFFu);
                    compSize = (int)((v >> 18) & 0x3FFFu);
                    p += 4;
                }
                else
                {
                    if (p + 5 > blockEnd) throw new InvalidDataException("Truncated 5B Zstd compressed literal header.");
                    ulong v = (ulong)ReadUInt32LE(src, p) | ((ulong)src[p + 4] << 32);
                    regenSize = (int)((v >> 4) & 0x3FFFFUL);
                    compSize = (int)((v >> 22) & 0x3FFFFUL);
                    p += 5;
                }

                if (p + compSize > blockEnd)
                    throw new InvalidDataException("Truncated Zstd compressed literals payload.");

                int litStreamStart = p;
                int litStreamEnd = p + compSize;
                p = litStreamEnd;

                ZstdHuffmanTable huf;
                if (litBlockType == 2)
                {
                    int treeBytes;
                    huf = ReadZstdHuffmanTree(src, litStreamStart, litStreamEnd - litStreamStart, out treeBytes);
                    state.PrevHuf = huf;
                    litStreamStart += treeBytes;
                }
                else
                {
                    huf = state.PrevHuf;
                    if (huf == null)
                        throw new InvalidDataException("Zstd Treeless_Literals_Block encountered with no prior Huffman table.");
                }

                literals = new byte[regenSize];
                if (!fourStreams)
                {
                    DecodeZstdHuffmanStream(src, litStreamStart, litStreamEnd - litStreamStart, huf, literals, 0, regenSize);
                }
                else
                {
                    if (litStreamStart + 6 > litStreamEnd)
                        throw new InvalidDataException("Truncated Zstd 4-stream Huffman jump table.");
                    int s1Len = ReadUInt16LE(src, litStreamStart + 0);
                    int s2Len = ReadUInt16LE(src, litStreamStart + 2);
                    int s3Len = ReadUInt16LE(src, litStreamStart + 4);
                    int streamsBase = litStreamStart + 6;
                    int s4Len = (litStreamEnd - streamsBase) - (s1Len + s2Len + s3Len);
                    if (s4Len <= 0)
                        throw new InvalidDataException("Invalid Zstd 4-stream Huffman jump lengths.");

                    int segCap = (regenSize + 3) / 4;
                    int out1 = Math.Min(segCap, regenSize);
                    int out2 = Math.Min(segCap, Math.Max(0, regenSize - out1));
                    int out3 = Math.Min(segCap, Math.Max(0, regenSize - out1 - out2));
                    int out4 = regenSize - out1 - out2 - out3;

                    DecodeZstdHuffmanStream(src, streamsBase, s1Len, huf, literals, 0, out1);
                    DecodeZstdHuffmanStream(src, streamsBase + s1Len, s2Len, huf, literals, out1, out2);
                    DecodeZstdHuffmanStream(src, streamsBase + s1Len + s2Len, s3Len, huf, literals, out1 + out2, out3);
                    DecodeZstdHuffmanStream(src, streamsBase + s1Len + s2Len + s3Len, s4Len, huf, literals, out1 + out2 + out3, out4);
                }
            }

            // 2. Sequences Section
            if (p >= blockEnd)
                throw new InvalidDataException("Missing Zstd Sequences_Section_Header.");

            int numSeq;
            byte seqHdr0 = src[p++];
            if (seqHdr0 == 0)
            {
                numSeq = 0;
            }
            else if (seqHdr0 < 128)
            {
                numSeq = seqHdr0;
            }
            else if (seqHdr0 < 255)
            {
                if (p >= blockEnd) throw new InvalidDataException("Truncated 2B Zstd Number_of_Sequences.");
                numSeq = ((seqHdr0 - 128) << 8) + src[p++];
            }
            else
            {
                if (p + 2 > blockEnd) throw new InvalidDataException("Truncated 3B Zstd Number_of_Sequences.");
                numSeq = src[p] + (src[p + 1] << 8) + 0x7F00;
                p += 2;
            }

            if (numSeq == 0)
            {
                if (p != blockEnd)
                    throw new InvalidDataException("Extraneous bytes after 0-sequence Zstd block.");
                EnsureCapacity(ref outBuf, outPos + literals.Length);
                Buffer.BlockCopy(literals, 0, outBuf, outPos, literals.Length);
                outPos += literals.Length;
                return;
            }

            if (p >= blockEnd)
                throw new InvalidDataException("Truncated Zstd Symbol_Compression_Modes.");
            byte modes = src[p++];
            if ((modes & 3) != 0)
                throw new InvalidDataException("Zstd Symbol_Compression_Modes reserved bits non-zero.");

            int llMode = (modes >> 6) & 3;
            int ofMode = (modes >> 4) & 3;
            int mlMode = (modes >> 2) & 3;

            int llLog, ofLog, mlLog;
            ZstdFseEntry[] llTable = ResolveZstdSeqTable(src, ref p, blockEnd, llMode, 35, 9, ZstdDefaultLLNorm, 6, ZstdLLBaseline, ZstdLLAddBits, state.PrevLL, state.PrevLLLog, out llLog);
            state.PrevLL = llTable;
            state.PrevLLLog = llLog;

            ZstdFseEntry[] ofTable = ResolveZstdSeqTable(src, ref p, blockEnd, ofMode, 31, 8, ZstdDefaultOFNorm, 5, null, null, state.PrevOF, state.PrevOFLog, out ofLog);
            state.PrevOF = ofTable;
            state.PrevOFLog = ofLog;

            ZstdFseEntry[] mlTable = ResolveZstdSeqTable(src, ref p, blockEnd, mlMode, 52, 9, ZstdDefaultMLNorm, 6, ZstdMLBaseline, ZstdMLAddBits, state.PrevML, state.PrevMLLog, out mlLog);
            state.PrevML = mlTable;
            state.PrevMLLog = mlLog;

            if (p >= blockEnd)
                throw new InvalidDataException("Empty Zstd sequence bitstream.");

            var seqBr = new ZstdRevBitReader(src, p, blockEnd - p);
            int stateLL = (int)seqBr.ReadBits(llLog);
            int stateOF = (int)seqBr.ReadBits(ofLog);
            int stateML = (int)seqBr.ReadBits(mlLog);

            int litPos = 0;
            for (int s = 0; s < numSeq; s++)
            {
                ZstdFseEntry ofE = ofTable[stateOF];
                ZstdFseEntry mlE = mlTable[stateML];
                ZstdFseEntry llE = llTable[stateLL];

                // RFC 8878 §3.1.1.3.2: Read extra bits in order Offset -> Match_Length -> Literals_Length!
                int ofCode = ofE.Symbol;
                uint ofExtra = seqBr.ReadBits(ofCode);
                long rawOffsetVal = (1L << ofCode) + ofExtra;

                int matchLen = mlE.ValueBaseline + (int)seqBr.ReadBits(mlE.ValueAddBits);
                int litLen = llE.ValueBaseline + (int)seqBr.ReadBits(llE.ValueAddBits);

                // Resolve repeat offsets (RFC 8878 §3.1.1.5)
                int actualOffset;
                if (rawOffsetVal > 3)
                {
                    actualOffset = (int)(rawOffsetVal - 3);
                    state.Rep2 = state.Rep1;
                    state.Rep1 = state.Rep0;
                    state.Rep0 = actualOffset;
                }
                else
                {
                    int repCase = (int)rawOffsetVal + (litLen == 0 ? 1 : 0);
                    if (repCase == 1)
                    {
                        actualOffset = state.Rep0;
                    }
                    else if (repCase == 2)
                    {
                        actualOffset = state.Rep1;
                        state.Rep1 = state.Rep0;
                        state.Rep0 = actualOffset;
                    }
                    else if (repCase == 3)
                    {
                        actualOffset = state.Rep2;
                        state.Rep2 = state.Rep1;
                        state.Rep1 = state.Rep0;
                        state.Rep0 = actualOffset;
                    }
                    else
                    {
                        // repCase == 4 (rawOffsetVal == 3 && litLen == 0) -> Rep0 - 1
                        actualOffset = state.Rep0 - 1;
                        if (actualOffset <= 0)
                            throw new InvalidDataException("Zstd repeat offset Rep0 - 1 == 0 corruption.");
                        state.Rep2 = state.Rep1;
                        state.Rep1 = state.Rep0;
                        state.Rep0 = actualOffset;
                    }
                }

                // Update FSE states for all sequences except the last: LL -> ML -> OF!
                if (s + 1 < numSeq)
                {
                    stateLL = llE.NewStateBase + (int)seqBr.ReadBits(llE.NumBits);
                    stateML = mlE.NewStateBase + (int)seqBr.ReadBits(mlE.NumBits);
                    stateOF = ofE.NewStateBase + (int)seqBr.ReadBits(ofE.NumBits);
                }

                if (litPos + litLen > literals.Length)
                    throw new InvalidDataException("Zstd sequence litLen exceeds literal section.");

                EnsureCapacity(ref outBuf, outPos + litLen + matchLen);
                if (litLen > 0)
                {
                    Buffer.BlockCopy(literals, litPos, outBuf, outPos, litLen);
                    litPos += litLen;
                    outPos += litLen;
                }

                int frameAvail = outPos - frameStartOutPos;
                if (actualOffset <= 0 || actualOffset > frameAvail || (ulong)actualOffset > windowSize)
                {
                    throw new InvalidDataException(string.Format(
                        "Zstd match offset {0} exceeds frame history {1} (window {2}).",
                        actualOffset, frameAvail, windowSize));
                }

                CopyOverlapMatch(outBuf, ref outPos, actualOffset, matchLen);
            }

            // Copy remaining trailing literals
            int remLit = literals.Length - litPos;
            if (remLit > 0)
            {
                EnsureCapacity(ref outBuf, outPos + remLit);
                Buffer.BlockCopy(literals, litPos, outBuf, outPos, remLit);
                outPos += remLit;
            }
        }

        private static ZstdHuffmanTable ReadZstdHuffmanTree(byte[] src, int offset, int maxLen, out int bytesRead)
        {
            if (maxLen < 1)
                throw new InvalidDataException("Empty Zstd Huffman tree header.");

            byte hdr = src[offset];
            byte[] weights = new byte[256];
            int numSymbols;

            if (hdr >= 128)
            {
                // Direct 4-bit weights
                numSymbols = hdr - 127;
                int byteCount = (numSymbols + 1) / 2;
                if (1 + byteCount > maxLen)
                    throw new InvalidDataException("Truncated direct Zstd Huffman weights.");
                for (int i = 0; i < numSymbols; i++)
                {
                    byte b = src[offset + 1 + (i / 2)];
                    weights[i] = (byte)(((i & 1) == 0) ? (b >> 4) : (b & 0x0F));
                }
                bytesRead = 1 + byteCount;
            }
            else
            {
                // FSE-compressed Huffman weights of length hdr bytes
                int compBytes = hdr;
                if (compBytes == 0 || 1 + compBytes > maxLen)
                    throw new InvalidDataException("Invalid FSE-compressed Zstd Huffman header size.");

                int fsePos = offset + 1;
                int fseEnd = offset + 1 + compBytes;
                int accLog;
                short[] norm = ReadZstdFseDistribution(src, ref fsePos, fseEnd, 12, 6, out accLog);
                ZstdFseEntry[] wTable = BuildZstdFseTable(norm, accLog, null, null);

                var br = new ZstdRevBitReader(src, fsePos, fseEnd - fsePos);
                int state1 = (int)br.ReadBits(accLog);
                int state2 = (int)br.ReadBits(accLog);

                int wCount = 0;
                while (wCount < 255)
                {
                    ZstdFseEntry e1 = wTable[state1];
                    weights[wCount++] = e1.Symbol;
                    if (br.IsDepleted) break;
                    state1 = e1.NewStateBase + (int)br.PeekBitsZeroPadded(e1.NumBits);
                    br.ConsumeBitsAllowZeroPad(e1.NumBits);

                    if (wCount >= 255) break;
                    ZstdFseEntry e2 = wTable[state2];
                    weights[wCount++] = e2.Symbol;
                    if (br.IsDepleted) break;
                    state2 = e2.NewStateBase + (int)br.PeekBitsZeroPadded(e2.NumBits);
                    br.ConsumeBitsAllowZeroPad(e2.NumBits);
                }
                numSymbols = wCount;
                bytesRead = 1 + compBytes;
            }

            // Compute implicit last symbol weight so sum of 2^(w-1) is exact power of 2
            int weightSum = 0;
            for (int i = 0; i < numSymbols; i++)
            {
                if (weights[i] > 0)
                {
                    if (weights[i] > 11) throw new InvalidDataException("Zstd Huffman weight > 11.");
                    weightSum += (1 << (weights[i] - 1));
                }
            }
            if (weightSum == 0)
                throw new InvalidDataException("Invalid all-zero Zstd Huffman weight table.");

            int maxBits = HighBit32((uint)weightSum) + 1;
            if (maxBits > 11)
                throw new InvalidDataException("Zstd Huffman maxBits > 11.");
            int totalTarget = 1 << maxBits;
            int leftOver = totalTarget - weightSum;
            if (leftOver <= 0 || (leftOver & (leftOver - 1)) != 0)
                throw new InvalidDataException("Zstd Huffman weights do not sum to a valid Kraft power of two.");

            weights[numSymbols] = (byte)(HighBit32((uint)leftOver) + 1);
            numSymbols++;

            // Convert weights -> NumBits = (w > 0) ? (maxBits + 1 - w) : 0 and build canonical table
            int[] rankCount = new int[maxBits + 2];
            byte[] symNumBits = new byte[numSymbols];
            for (int s = 0; s < numSymbols; s++)
            {
                if (weights[s] > 0)
                {
                    int nb = maxBits + 1 - weights[s];
                    symNumBits[s] = (byte)nb;
                    rankCount[weights[s]]++;
                }
            }

            // RFC 8878 §4.2.1.3: symbols ordered by weight ascending (longer codes first starting at 0)!
            int[] rankStart = new int[maxBits + 2];
            int curSlot = 0;
            for (int w = 1; w <= maxBits; w++)
            {
                rankStart[w] = curSlot;
                curSlot += rankCount[w] * (1 << (w - 1));
            }

            byte[] tableSyms = new byte[totalTarget];
            byte[] tableBits = new byte[totalTarget];
            for (int s = 0; s < numSymbols; s++)
            {
                int w = weights[s];
                if (w == 0) continue;
                int span = 1 << (w - 1);
                int start = rankStart[w];
                rankStart[w] += span;
                byte nb = symNumBits[s];
                for (int k = 0; k < span; k++)
                {
                    tableSyms[start + k] = (byte)s;
                    tableBits[start + k] = nb;
                }
            }

            return new ZstdHuffmanTable
            {
                MaxBits = maxBits,
                Symbols = tableSyms,
                NumBits = tableBits
            };
        }

        private static void DecodeZstdHuffmanStream(
            byte[] src, int offset, int length,
            ZstdHuffmanTable huf,
            byte[] dst, int dstOffset, int expectedCount)
        {
            if (expectedCount == 0) return;
            var br = new ZstdRevBitReader(src, offset, length);
            for (int i = 0; i < expectedCount; i++)
            {
                uint peek = br.PeekBitsZeroPadded(huf.MaxBits);
                byte sym = huf.Symbols[peek];
                byte nb = huf.NumBits[peek];
                br.ConsumeBitsAllowZeroPad(nb);
                dst[dstOffset + i] = sym;
            }
        }

        private static ZstdFseEntry[] ResolveZstdSeqTable(
            byte[] src,
            ref int pos,
            int end,
            int mode,
            int maxSymbol,
            int maxLog,
            short[] defaultNorm,
            int defaultLog,
            int[] baselines,
            byte[] addBits,
            ZstdFseEntry[] prevTable,
            int prevLog,
            out int tableLog)
        {
            if (mode == 0) // Predefined_Mode
            {
                tableLog = defaultLog;
                return BuildZstdFseTable(defaultNorm, defaultLog, baselines, addBits);
            }
            if (mode == 1) // RLE_Mode
            {
                if (pos >= end) throw new InvalidDataException("Truncated Zstd RLE sequence symbol.");
                byte sym = src[pos++];
                if (sym > maxSymbol) throw new InvalidDataException("Zstd RLE sequence symbol exceeds maxSymbol.");
                tableLog = 0;
                var e = new ZstdFseEntry
                {
                    Symbol = sym,
                    NumBits = 0,
                    NewStateBase = 0,
                    ValueBaseline = baselines != null ? baselines[sym] : 0,
                    ValueAddBits = addBits != null ? addBits[sym] : sym
                };
                return new ZstdFseEntry[] { e };
            }
            if (mode == 2) // FSE_Compressed_Mode
            {
                short[] norm = ReadZstdFseDistribution(src, ref pos, end, maxSymbol, maxLog, out tableLog);
                return BuildZstdFseTable(norm, tableLog, baselines, addBits);
            }
            // Repeat_Mode (mode == 3)
            if (prevTable == null)
                throw new InvalidDataException("Zstd Repeat_Mode sequence table requested with no previous table.");
            tableLog = prevLog;
            return prevTable;
        }

        private static short[] ReadZstdFseDistribution(byte[] src, ref int pos, int end, int maxSymbol, int maxAccuracyLog, out int accuracyLog)
        {
            if (pos >= end)
                throw new InvalidDataException("Truncated Zstd FSE table distribution.");

            int startByte = pos;
            int bitOffset = 0;

            Func<int, uint> peekBits = delegate(int n)
            {
                int byteIdx = startByte + (bitOffset >> 3);
                int shift = bitOffset & 7;
                ulong raw = 0UL;
                for (int k = 0; k < 5 && byteIdx + k < end; k++)
                    raw |= ((ulong)src[byteIdx + k] << (k * 8));
                return (uint)((raw >> shift) & ((1UL << n) - 1UL));
            };

            accuracyLog = (int)peekBits(4) + 5;
            bitOffset += 4;
            if (accuracyLog > maxAccuracyLog)
                throw new InvalidDataException("Zstd FSE Accuracy_Log exceeds maximum allowed (" + accuracyLog + " > " + maxAccuracyLog + ").");

            int remaining = 1 << accuracyLog;
            short[] probs = new short[maxSymbol + 1];
            int sym = 0;

            while (remaining > 0 && sym <= maxSymbol)
            {
                // Number of bits needed to represent [0 .. remaining + 1]
                int maxVal = remaining + 1;
                int bitsNeeded = HighBit32((uint)maxVal) + 1;
                int lowThreshold = (1 << bitsNeeded) - 1 - maxVal;

                uint small = peekBits(bitsNeeded - 1);
                int val;
                if (small < (uint)lowThreshold)
                {
                    val = (int)small;
                    bitOffset += (bitsNeeded - 1);
                }
                else
                {
                    uint full = peekBits(bitsNeeded);
                    if (full >= (uint)(1 << (bitsNeeded - 1)))
                    {
                        int cand = (int)full - lowThreshold;
                        val = cand;
                    }
                    else
                    {
                        val = (int)full;
                    }
                    bitOffset += bitsNeeded;
                }

                short prob = (short)(val - 1);
                probs[sym++] = prob;
                if (prob != 0)
                {
                    int used = prob == -1 ? 1 : prob;
                    remaining -= used;
                    if (remaining < 0)
                        throw new InvalidDataException("Zstd FSE probability distribution sum overflowed table size.");
                }
                else
                {
                    // Repeat zero run (2 bits per repeat up to 3)
                    while (true)
                    {
                        uint rep = peekBits(2);
                        bitOffset += 2;
                        for (uint r = 0; r < rep && sym <= maxSymbol; r++)
                            probs[sym++] = 0;
                        if (rep < 3) break;
                    }
                }
            }

            if (remaining != 0)
                throw new InvalidDataException("Zstd FSE probability distribution did not sum to 2^Accuracy_Log.");

            int bytesUsed = (bitOffset + 7) >> 3;
            if (startByte + bytesUsed > end)
                throw new InvalidDataException("Zstd FSE header overran Compressed_Block bounds.");
            pos = startByte + bytesUsed;
            return probs;
        }

        private static ZstdFseEntry[] BuildZstdFseTable(short[] norm, int accuracyLog, int[] baselines, byte[] addBits)
        {
            int tableSize = 1 << accuracyLog;
            var table = new ZstdFseEntry[tableSize];
            byte[] cellSymbol = new byte[tableSize];
            ushort[] symbolNext = new ushort[norm.Length];

            int highPos = tableSize - 1;
            for (int s = 0; s < norm.Length; s++)
            {
                if (norm[s] == -1)
                {
                    cellSymbol[highPos--] = (byte)s;
                    symbolNext[s] = 1;
                }
            }

            int pos = 0;
            int step = (tableSize >> 1) + (tableSize >> 3) + 3;
            int mask = tableSize - 1;
            for (int s = 0; s < norm.Length; s++)
            {
                int p = norm[s];
                if (p <= 0) continue;
                symbolNext[s] = (ushort)p;
                for (int i = 0; i < p; i++)
                {
                    cellSymbol[pos] = (byte)s;
                    do
                    {
                        pos = (pos + step) & mask;
                    }
                    while (pos > highPos);
                }
            }
            if (pos != 0)
                throw new InvalidDataException("Zstd FSE state table spread failed alignment check.");

            for (int u = 0; u < tableSize; u++)
            {
                byte sym = cellSymbol[u];
                int nextState = symbolNext[sym]++;
                int nb = accuracyLog - HighBit32((uint)nextState);
                ushort newBase = (ushort)((nextState << nb) - tableSize);
                table[u] = new ZstdFseEntry
                {
                    Symbol = sym,
                    NumBits = (byte)nb,
                    NewStateBase = newBase,
                    ValueBaseline = (baselines != null && sym < baselines.Length) ? baselines[sym] : 0,
                    ValueAddBits = (addBits != null && sym < addBits.Length) ? addBits[sym] : sym
                };
            }
            return table;
        }

        // =========================================================================
        // Shared Low-Level Buffer & Bit Helpers
        // =========================================================================

        private static void EnsureCapacity(ref byte[] buf, int needed)
        {
            if (needed <= buf.Length) return;
            if (needed > MaxAllowedAllocationBytes)
                throw new InvalidDataException("Decompressed output exceeds 256 MiB safety limit.");
            long doubled = Math.Max((long)needed, (long)buf.Length * 2L);
            int nextSize = (int)Math.Min((long)MaxAllowedAllocationBytes, doubled);
            byte[] next = new byte[nextSize];
            Buffer.BlockCopy(buf, 0, next, 0, buf.Length);
            buf = next;
        }

        private static void CopyOverlapMatch(byte[] dst, ref int op, int distance, int length)
        {
            int srcIdx = op - distance;
            if (distance >= length)
            {
                Buffer.BlockCopy(dst, srcIdx, dst, op, length);
                op += length;
                return;
            }
            for (int i = 0; i < length; i++)
                dst[op++] = dst[srcIdx++];
        }

        private static byte[] TrimExact(byte[] buf, int len)
        {
            if (len == buf.Length) return buf;
            byte[] res = new byte[len];
            if (len > 0) Buffer.BlockCopy(buf, 0, res, 0, len);
            return res;
        }

        private static int HighBit32(uint v)
        {
            int r = 0;
            while ((v >>= 1) != 0) r++;
            return r;
        }

        private static int CountLeadingZeros32(uint v)
        {
            if (v == 0) return 32;
            return 31 - HighBit32(v);
        }

        private static ushort ReadUInt16LE(byte[] b, int o)
        {
            return (ushort)(b[o] | (b[o + 1] << 8));
        }

        private static uint ReadUInt32LE(byte[] b, int o)
        {
            return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        }

        private static ulong ReadUInt64LE(byte[] b, int o)
        {
            return (ulong)ReadUInt32LE(b, o) | ((ulong)ReadUInt32LE(b, o + 4) << 32);
        }

        private static uint ReadUInt32BE(byte[] b, int o)
        {
            return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        }
    }
}
