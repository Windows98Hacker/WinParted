using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// Offline Microsoft FATgen103-compliant resizer, WAL-integrated mover, and structural verifier
    /// for FAT16 (<c>4,085 .. 65,524</c> clusters) and FAT32 (<c>&gt;= 65,525</c> clusters, up to 2 TiB / 4G sectors)
    /// across 512 B through 4096 B logical sector sizes.
    /// </summary>
    public static class FatResizer
    {
        private const uint FAT16_EOC_MIN = 0xFFF8u;
        private const uint FAT16_EOC = 0xFFFFu;
        private const uint FAT16_BAD = 0xFFF7u;

        private const uint FAT32_MASK = 0x0FFFFFFFu;
        private const uint FAT32_HIGH_PRESERVE = 0xF0000000u;
        private const uint FAT32_EOC_MIN = 0x0FFFFFF8u;
        private const uint FAT32_EOC = 0x0FFFFFFFu;
        private const uint FAT32_BAD = 0x0FFFFFF7u;

        private const int FAT_MIN_FAT16_CLUSTERS = 4085;
        private const int FAT_MIN_FAT32_CLUSTERS = 65525;

        private sealed class FatBootGeometry
        {
            public long PartStartOffset;
            public byte[] BootSector;
            public bool IsFat32;
            public int BytesPerSector;
            public uint SectorsPerCluster;
            public int ClusterSize;
            public ushort ReservedSectors;
            public byte NumFats;
            public ushort RootEntCnt;
            public uint RootDirSectors;
            public ulong TotalSectors;
            public uint FatSizeSectors;
            public uint FirstDataSector;
            public uint ClusterCount;
            public uint RootFirstCluster; // FAT32 only (>= 2)
            public ushort FsInfoSector;   // FAT32 only
            public ushort BackupBootSector; // FAT32 only
            public uint HiddenSectors;
            public ushort ExtFlags;       // FAT32 +0x28

            public long FatStartByte(int fatIndex)
            {
                return PartStartOffset + ((long)ReservedSectors + (long)fatIndex * FatSizeSectors) * BytesPerSector;
            }

            public long FixedRootDirStartByte
            {
                get { return PartStartOffset + ((long)ReservedSectors + (long)NumFats * FatSizeSectors) * BytesPerSector; }
            }

            public long DataStartByte
            {
                get { return PartStartOffset + (long)FirstDataSector * BytesPerSector; }
            }

            public long ClusterToDiskByte(uint cluster)
            {
                return DataStartByte + (long)(cluster - 2u) * ClusterSize;
            }
        }

        private sealed class FatEntryObject
        {
            public int ParentDirIndex;    // 0 = Root, >0 = Subdir
            public int EntryByteOffset;   // Offset of 32-byte short entry in parent dir buffer
            public bool IsDirectory;
            public uint FirstCluster;
            public uint FileSize;
            public List<uint> Clusters;
        }

        private sealed class FatDirNode
        {
            public int Index;
            public int ParentDirIndex;    // -1 for Root
            public FatEntryObject Obj;    // null for FAT16 fixed Root; non-null for FAT32 Root & all subdirs
            public int DotEntryOffset = -1;
            public int DotDotEntryOffset = -1;
            public List<int> ChildObjectIndices = new List<int>();
            public List<int> ChildSubdirIndices = new List<int>();
        }

        private sealed class FatTableMemory
        {
            public readonly bool IsFat32;
            public readonly uint[] RawEntries; // Full raw 16-bit (in uint) or 32-bit (including high 4 bits on FAT32)

            public FatTableMemory(bool isFat32, uint[] rawEntries)
            {
                IsFat32 = isFat32;
                RawEntries = rawEntries;
            }

            public uint GetClusterValue(uint cluster)
            {
                if (cluster >= (uint)RawEntries.Length)
                    return 0u;
                return IsFat32 ? (RawEntries[cluster] & FAT32_MASK) : (RawEntries[cluster] & 0xFFFFu);
            }

            public void SetClusterValue(uint cluster, uint nextVal)
            {
                if (IsFat32)
                {
                    uint hi = RawEntries[cluster] & FAT32_HIGH_PRESERVE;
                    RawEntries[cluster] = hi | (nextVal & FAT32_MASK);
                }
                else
                {
                    RawEntries[cluster] = nextVal & 0xFFFFu;
                }
            }

            public bool IsEoc(uint val)
            {
                return IsFat32 ? (val >= FAT32_EOC_MIN) : (val >= FAT16_EOC_MIN);
            }

            public bool IsBad(uint val)
            {
                return IsFat32 ? (val == FAT32_BAD) : (val == FAT16_BAD);
            }

            public uint EocMarker
            {
                get { return IsFat32 ? FAT32_EOC : FAT16_EOC; }
            }
        }

        private sealed class FatVolumeState
        {
            public FatBootGeometry Boot;
            public FatTableMemory Fat;
            public byte[] OwnedBitmap; // bit (c - 2)
            public List<FatDirNode> AllDirs = new List<FatDirNode>();
            public List<FatEntryObject> AllObjects = new List<FatEntryObject>();
        }

        private static bool GetBit(byte[] bmp, uint cluster)
        {
            if (cluster < 2u) return false;
            uint idx = cluster - 2u;
            uint bIdx = idx >> 3;
            if (bIdx >= (uint)bmp.Length) return false;
            return (bmp[bIdx] & (1 << (int)(idx & 7))) != 0;
        }

        private static void SetBit(byte[] bmp, uint cluster, bool val)
        {
            if (cluster < 2u) return;
            uint idx = cluster - 2u;
            uint bIdx = idx >> 3;
            if (bIdx >= (uint)bmp.Length) return;
            byte mask = (byte)(1 << (int)(idx & 7));
            if (val) bmp[bIdx] |= mask;
            else bmp[bIdx] &= (byte)~mask;
        }

        private static FatBootGeometry ReadAndValidateFatBoot(IRawDiskIo io, long partStart, long partLenBytes, bool checkDirtyFlags)
        {
            if (partLenBytes < 16384L)
                throw new InvalidDataException("Partition is too small to contain a valid FAT16/FAT32 volume.");

            byte[] head = io.ReadAt(partStart, 4096);
            if (head.Length < 512)
                throw new InvalidDataException("Unable to read FAT boot sector.");

            ushort bps = BitConverter.ToUInt16(head, 0x0B);
            if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096)
                throw new InvalidDataException("Invalid FAT BPB_BytsPerSec: " + bps);

            byte[] boot = new byte[bps];
            Array.Copy(head, 0, boot, 0, bps);
            if (boot[510] != 0x55 || boot[511] != 0xAA)
                throw new InvalidDataException("FAT boot sector is missing 0x55AA signature.");

            byte spc = boot[0x0D];
            if (spc == 0 || (spc & (spc - 1)) != 0 || (int)bps * spc > 65536 * 2)
                throw new InvalidDataException("Invalid FAT BPB_SecPerClus: " + spc);

            ushort rsvd = BitConverter.ToUInt16(boot, 0x0E);
            byte numFats = boot[0x10];
            ushort rootEntCnt = BitConverter.ToUInt16(boot, 0x11);
            ushort totSec16 = BitConverter.ToUInt16(boot, 0x13);
            ushort fatSz16 = BitConverter.ToUInt16(boot, 0x16);
            uint hiddSec = BitConverter.ToUInt32(boot, 0x1C);
            uint totSec32 = BitConverter.ToUInt32(boot, 0x20);

            if (rsvd == 0 || numFats == 0 || numFats > 2)
                throw new InvalidDataException("Unsupported FAT BPB_RsvdSecCnt or BPB_NumFATs.");

            uint totSec = totSec16 != 0 ? (uint)totSec16 : totSec32;
            uint fatSz = fatSz16 != 0 ? (uint)fatSz16 : BitConverter.ToUInt32(boot, 0x24);
            if (totSec == 0 || fatSz == 0)
                throw new InvalidDataException("FAT TotalSectors or FatSize is zero.");

            if ((long)totSec * bps > partLenBytes)
                throw new InvalidDataException("FAT TotalSectors exceeds partition length.");

            uint rootDirSectors = (uint)(((int)rootEntCnt * 32 + (bps - 1)) / bps);
            ulong firstData64 = (ulong)rsvd + (ulong)numFats * fatSz + rootDirSectors;
            if (firstData64 >= totSec)
                throw new InvalidDataException("FAT FirstDataSector exceeds TotalSectors.");

            uint dataSec = (uint)(totSec - firstData64);
            uint countOfClusters = dataSec / spc;

            if (countOfClusters < FAT_MIN_FAT16_CLUSTERS)
                throw new NotSupportedException(string.Format(
                    "FAT12 volume detected ({0} clusters < 4,085). Offline resize supports FAT16 and FAT32 only.", countOfClusters));

            bool isFat32 = countOfClusters >= FAT_MIN_FAT32_CLUSTERS;
            if (isFat32 && (fatSz16 != 0 || rootEntCnt != 0))
                throw new InvalidDataException("Malformed FAT32 BPB: FATSz16 or RootEntCnt is non-zero.");
            if (!isFat32 && (fatSz16 == 0 || rootEntCnt == 0))
                throw new InvalidDataException("Malformed FAT16 BPB: FATSz16 or RootEntCnt is zero.");

            ulong maxEntriesInFat = ((ulong)fatSz * (ulong)bps) / (isFat32 ? 4UL : 2UL);
            if (maxEntriesInFat < (ulong)countOfClusters + 2UL)
                throw new InvalidDataException("FAT table sector count is too small for CountofClusters + 2.");

            if (checkDirtyFlags)
            {
                byte winDirty = isFat32 ? boot[0x41] : boot[0x25];
                if ((winDirty & 0x01) != 0)
                    throw new InvalidOperationException("FAT volume dirty bit is set in boot sector. Run 'chkdsk <drive>: /f' before resizing.");
            }

            var geom = new FatBootGeometry
            {
                PartStartOffset = partStart,
                BootSector = boot,
                IsFat32 = isFat32,
                BytesPerSector = bps,
                SectorsPerCluster = spc,
                ClusterSize = bps * spc,
                ReservedSectors = rsvd,
                NumFats = numFats,
                RootEntCnt = rootEntCnt,
                RootDirSectors = rootDirSectors,
                TotalSectors = totSec,
                FatSizeSectors = fatSz,
                FirstDataSector = (uint)firstData64,
                ClusterCount = countOfClusters,
                HiddenSectors = hiddSec
            };

            if (isFat32)
            {
                geom.ExtFlags = BitConverter.ToUInt16(boot, 0x28);
                if ((geom.ExtFlags & 0x0080) != 0)
                    throw new NotSupportedException("FAT32 volume has mirroring disabled (ActiveFAT mode); run 'chkdsk /f' first.");
                geom.RootFirstCluster = BitConverter.ToUInt32(boot, 0x2C);
                geom.FsInfoSector = BitConverter.ToUInt16(boot, 0x30);
                geom.BackupBootSector = BitConverter.ToUInt16(boot, 0x32);
                if (geom.RootFirstCluster < 2u || geom.RootFirstCluster > countOfClusters + 1u)
                    throw new InvalidDataException("FAT32 BPB_RootClus is out of valid cluster bounds.");
            }

            return geom;
        }

        private static FatTableMemory LoadAndVerifyFatTables(IRawDiskIo io, FatBootGeometry boot, bool checkCleanShutdown, bool verifyMirror)
        {
            long fatBytes = (long)boot.FatSizeSectors * boot.BytesPerSector;
            if (fatBytes > 256L * 1048576L)
                throw new NotSupportedException("FAT table exceeds 256 MiB in-memory safety ceiling.");

            byte[] fat1Raw = io.ReadAt(boot.FatStartByte(0), (int)fatBytes);
            if (verifyMirror && boot.NumFats >= 2)
            {
                byte[] fat2Raw = io.ReadAt(boot.FatStartByte(1), (int)fatBytes);
                int activeBytes = (int)Math.Min(fatBytes, ((long)boot.ClusterCount + 2L) * (boot.IsFat32 ? 4L : 2L));
                for (int i = 0; i < activeBytes; i++)
                {
                    if (fat1Raw[i] != fat2Raw[i])
                    {
                        throw new InvalidDataException(string.Format(
                            "FAT1 and FAT2 mismatch at byte offset 0x{0:X}. Run 'chkdsk /f' to synchronize FAT mirrors.", i));
                    }
                }
            }

            int entryCount = (int)(fatBytes / (boot.IsFat32 ? 4 : 2));
            uint[] entries = new uint[entryCount];
            if (boot.IsFat32)
            {
                for (int i = 0; i < entryCount; i++)
                    entries[i] = BitConverter.ToUInt32(fat1Raw, i * 4);

                if (checkCleanShutdown && entryCount > 1)
                {
                    uint e1 = entries[1];
                    // Note: Windows sets bit 0x08000000 = 1 when clean, bit 0x04000000 = 1 when no disk I/O errors
                    if ((e1 & 0x0FFFFFFFu) != 0u && ((e1 & 0x08000000u) == 0u || (e1 & 0x04000000u) == 0u))
                        throw new InvalidOperationException("FAT32 FAT[1] clean-shutdown or I/O-health bit indicates a dirty volume. Run 'chkdsk /f' first.");
                }
            }
            else
            {
                for (int i = 0; i < entryCount; i++)
                    entries[i] = BitConverter.ToUInt16(fat1Raw, i * 2);

                if (checkCleanShutdown && entryCount > 1)
                {
                    uint e1 = entries[1];
                    if (e1 != 0u && ((e1 & 0x8000u) == 0u || (e1 & 0x4000u) == 0u))
                        throw new InvalidOperationException("FAT16 FAT[1] clean-shutdown or I/O-health bit indicates a dirty volume. Run 'chkdsk /f' first.");
                }
            }

            return new FatTableMemory(boot.IsFat32, entries);
        }

        private static void WriteFatTables(IRawDiskIo io, FatBootGeometry boot, uint[] rawEntries)
        {
            long fatBytes = (long)boot.FatSizeSectors * boot.BytesPerSector;
            byte[] buf = new byte[(int)fatBytes];
            if (boot.IsFat32)
            {
                int max = Math.Min(rawEntries.Length, buf.Length / 4);
                for (int i = 0; i < max; i++)
                    BitConverter.GetBytes(rawEntries[i]).CopyTo(buf, i * 4);
            }
            else
            {
                int max = Math.Min(rawEntries.Length, buf.Length / 2);
                for (int i = 0; i < max; i++)
                    BitConverter.GetBytes((ushort)(rawEntries[i] & 0xFFFFu)).CopyTo(buf, i * 2);
            }

            for (int f = 0; f < boot.NumFats; f++)
                io.WriteAt(boot.FatStartByte(f), buf);
        }

        private static List<uint> ReadChain(FatTableMemory fat, uint firstCluster, uint maxClusterCount, string label)
        {
            if (firstCluster < 2u || firstCluster > maxClusterCount + 1u)
                throw new InvalidDataException(string.Format(
                    "FAT {0} FirstCluster {1} is out of valid bounds [2..{2}].", label, firstCluster, maxClusterCount + 1u));

            var chain = new List<uint>();
            var visited = new HashSet<uint>();
            uint cur = firstCluster;
            while (true)
            {
                if (!visited.Add(cur))
                    throw new InvalidDataException("FAT cluster cycle detected in " + label + " at cluster " + cur + ".");
                chain.Add(cur);

                uint next = fat.GetClusterValue(cur);
                if (fat.IsEoc(next))
                    break;
                if (fat.IsBad(next))
                    throw new InvalidDataException("FAT chain in " + label + " references BAD cluster at " + cur + ".");
                if (next < 2u || next > maxClusterCount + 1u)
                    throw new InvalidDataException(string.Format("FAT broken cluster link {0} -> 0x{1:X} in {2}.", cur, next, label));
                cur = next;
            }
            return chain;
        }

        private static byte[] ReadDirBytes(IRawDiskIo io, FatBootGeometry boot, FatDirNode dir)
        {
            if (dir.Index == 0 && !boot.IsFat32)
                return io.ReadAt(boot.FixedRootDirStartByte, (int)(boot.RootDirSectors * boot.BytesPerSector));

            List<uint> clusters = dir.Obj.Clusters;
            byte[] buf = new byte[clusters.Count * boot.ClusterSize];
            int pos = 0;
            int i = 0;
            while (i < clusters.Count)
            {
                int run = 1;
                while (i + run < clusters.Count &&
                       clusters[i + run] == clusters[i] + (uint)run &&
                       (long)(run + 1) * boot.ClusterSize <= 2097152L)
                {
                    run++;
                }
                byte[] chunk = io.ReadAt(boot.ClusterToDiskByte(clusters[i]), run * boot.ClusterSize);
                Array.Copy(chunk, 0, buf, pos, chunk.Length);
                pos += chunk.Length;
                i += run;
            }
            return buf;
        }

        private static void WriteDirBytes(IRawDiskIo io, FatBootGeometry boot, FatDirNode dir, byte[] buf)
        {
            if (dir.Index == 0 && !boot.IsFat32)
            {
                io.WriteAt(boot.FixedRootDirStartByte, buf);
                return;
            }

            List<uint> clusters = dir.Obj.Clusters;
            int pos = 0;
            int i = 0;
            while (i < clusters.Count && pos < buf.Length)
            {
                int run = 1;
                while (i + run < clusters.Count &&
                       clusters[i + run] == clusters[i] + (uint)run &&
                       (long)(run + 1) * boot.ClusterSize <= 2097152L)
                {
                    run++;
                }
                int len = run * boot.ClusterSize;
                byte[] chunk = new byte[len];
                Array.Copy(buf, pos, chunk, 0, Math.Min(len, buf.Length - pos));
                io.WriteAt(boot.ClusterToDiskByte(clusters[i]), chunk);
                pos += len;
                i += run;
            }
        }

        private static uint ReadDirEntryCluster(byte[] dirBuf, int off, bool isFat32)
        {
            uint lo = BitConverter.ToUInt16(dirBuf, off + 26);
            uint hi = isFat32 ? BitConverter.ToUInt16(dirBuf, off + 20) : 0u;
            return ((hi << 16) | lo) & (isFat32 ? FAT32_MASK : 0xFFFFu);
        }

        private static void WriteDirEntryCluster(byte[] dirBuf, int off, uint cluster, bool isFat32)
        {
            BitConverter.GetBytes((ushort)(cluster & 0xFFFFu)).CopyTo(dirBuf, off + 26);
            if (isFat32)
                BitConverter.GetBytes((ushort)((cluster >> 16) & 0x0FFFu)).CopyTo(dirBuf, off + 20);
        }

        private static FatVolumeState RunPreFlightScan(IRawDiskIo io, long partStart, long partLenBytes, bool checkDirtyFlags, bool verifyMirror)
        {
            FatBootGeometry boot = ReadAndValidateFatBoot(io, partStart, partLenBytes, checkDirtyFlags);
            FatTableMemory fat = LoadAndVerifyFatTables(io, boot, checkDirtyFlags, verifyMirror);

            var st = new FatVolumeState
            {
                Boot = boot,
                Fat = fat,
                OwnedBitmap = new byte[(boot.ClusterCount + 7u) / 8u]
            };

            var rootNode = new FatDirNode
            {
                Index = 0,
                ParentDirIndex = -1
            };

            if (boot.IsFat32)
            {
                List<uint> rootChain = ReadChain(fat, boot.RootFirstCluster, boot.ClusterCount, "RootDirectory");
                for (int i = 0; i < rootChain.Count; i++)
                    SetBit(st.OwnedBitmap, rootChain[i], true);

                var rootObj = new FatEntryObject
                {
                    ParentDirIndex = -1,
                    EntryByteOffset = -1,
                    IsDirectory = true,
                    FirstCluster = boot.RootFirstCluster,
                    Clusters = rootChain
                };
                rootNode.Obj = rootObj;
                st.AllObjects.Add(rootObj);
            }

            st.AllDirs.Add(rootNode);

            var bfs = new Queue<int>();
            bfs.Enqueue(0);

            while (bfs.Count > 0)
            {
                int dIdx = bfs.Dequeue();
                FatDirNode dir = st.AllDirs[dIdx];
                byte[] dirBuf = ReadDirBytes(io, boot, dir);

                for (int off = 0; off + 32 <= dirBuf.Length; off += 32)
                {
                    byte firstByte = dirBuf[off];
                    if (firstByte == 0x00)
                        break; // End of directory entries
                    if (firstByte == 0xE5)
                        continue; // Deleted entry

                    byte attr = dirBuf[off + 11];
                    if (attr == 0x0F || (attr & 0x08) != 0)
                        continue; // Long File Name (LFN) or Volume ID label

                    bool isSubdir = (attr & 0x10) != 0;
                    if (isSubdir && firstByte == (byte)'.')
                    {
                        bool isDot = dirBuf[off + 1] == (byte)' ' && dirBuf[off + 2] == (byte)' ';
                        bool isDotDot = dirBuf[off + 1] == (byte)'.' && dirBuf[off + 2] == (byte)' ';
                        if (isDot)
                        {
                            dir.DotEntryOffset = off;
                            continue;
                        }
                        if (isDotDot)
                        {
                            dir.DotDotEntryOffset = off;
                            continue;
                        }
                    }

                    uint firstClus = ReadDirEntryCluster(dirBuf, off, boot.IsFat32);
                    uint fileSize = BitConverter.ToUInt32(dirBuf, off + 28);

                    if (firstClus == 0u)
                    {
                        if (isSubdir || fileSize != 0u)
                            throw new InvalidDataException("FAT entry has FirstCluster=0 with non-zero size or directory flag.");
                        continue;
                    }

                    List<uint> chain = ReadChain(fat, firstClus, boot.ClusterCount, isSubdir ? "Directory" : "File");
                    for (int ci = 0; ci < chain.Count; ci++)
                    {
                        uint c = chain[ci];
                        if (GetBit(st.OwnedBitmap, c))
                            throw new InvalidDataException("FAT cross-linked cluster " + c + " detected. Run 'chkdsk /f' first.");
                        SetBit(st.OwnedBitmap, c, true);
                    }

                    int objIdx = st.AllObjects.Count;
                    var entryObj = new FatEntryObject
                    {
                        ParentDirIndex = dIdx,
                        EntryByteOffset = off,
                        IsDirectory = isSubdir,
                        FirstCluster = firstClus,
                        FileSize = fileSize,
                        Clusters = chain
                    };
                    st.AllObjects.Add(entryObj);
                    dir.ChildObjectIndices.Add(objIdx);

                    if (isSubdir)
                    {
                        int subIdx = st.AllDirs.Count;
                        var subNode = new FatDirNode
                        {
                            Index = subIdx,
                            ParentDirIndex = dIdx,
                            Obj = entryObj
                        };
                        st.AllDirs.Add(subNode);
                        dir.ChildSubdirIndices.Add(subIdx);
                        bfs.Enqueue(subIdx);
                    }
                }
            }

            // Verify zero orphan allocated clusters in FAT[2 .. ClusterCount + 1]
            for (uint c = 2u; c <= boot.ClusterCount + 1u; c++)
            {
                uint val = fat.GetClusterValue(c);
                if (fat.IsBad(val))
                    continue;
                bool allocatedInFat = val != 0u;
                bool ownedByTree = GetBit(st.OwnedBitmap, c);
                if (allocatedInFat != ownedByTree)
                {
                    throw new InvalidDataException(string.Format(
                        "FAT orphan/unallocated cluster mismatch at cluster {0} (FAT=0x{1:X}, Reachable={2}). Run 'chkdsk /f' first.",
                        c, val, ownedByTree));
                }
            }

            return st;
        }

        private static void ValidateClusterCountForFatType(bool isFat32, ulong newClusterCount)
        {
            if (isFat32)
            {
                if (newClusterCount < FAT_MIN_FAT32_CLUSTERS)
                {
                    throw new InvalidOperationException(string.Format(
                        "Target size would reduce FAT32 cluster count to {0} (< 65,525), crossing into FAT16 territory and rendering the volume unmountable.",
                        newClusterCount));
                }
                if (newClusterCount > 0x0FFFFFF5UL)
                    throw new InvalidOperationException("Target size exceeds maximum FAT32 cluster count (0x0FFFFFF5).");
            }
            else
            {
                if (newClusterCount < FAT_MIN_FAT16_CLUSTERS || newClusterCount >= FAT_MIN_FAT32_CLUSTERS)
                {
                    throw new InvalidOperationException(string.Format(
                        "Target size produces {0} clusters, outside valid FAT16 bounds [4,085 .. 65,524]. Format as FAT32 for larger partitions.",
                        newClusterCount));
                }
            }
        }

        private static void UpdateBootFsInfoAndBackup(
            IRawDiskIo io,
            FatBootGeometry boot,
            ulong newPartStartBytes,
            uint newTotalSectors,
            ushort newReservedSectors,
            uint newFatSizeSectors,
            uint newRootFirstCluster,
            uint freeClusterCount,
            uint nextFreeHint)
        {
            byte[] bs = (byte[])boot.BootSector.Clone();
            uint hidd = (uint)Math.Min((ulong)uint.MaxValue, newPartStartBytes / (ulong)boot.BytesPerSector);
            BitConverter.GetBytes(hidd).CopyTo(bs, 0x1C);
            BitConverter.GetBytes(newReservedSectors).CopyTo(bs, 0x0E);

            if (boot.IsFat32)
            {
                BitConverter.GetBytes((ushort)0).CopyTo(bs, 0x13);
                BitConverter.GetBytes(newTotalSectors).CopyTo(bs, 0x20);
                BitConverter.GetBytes(newFatSizeSectors).CopyTo(bs, 0x24);
                BitConverter.GetBytes(newRootFirstCluster).CopyTo(bs, 0x2C);
            }
            else
            {
                BitConverter.GetBytes((ushort)newFatSizeSectors).CopyTo(bs, 0x16);
                if (newTotalSectors <= 65535u)
                {
                    BitConverter.GetBytes((ushort)newTotalSectors).CopyTo(bs, 0x13);
                    BitConverter.GetBytes(0u).CopyTo(bs, 0x20);
                }
                else
                {
                    BitConverter.GetBytes((ushort)0).CopyTo(bs, 0x13);
                    BitConverter.GetBytes(newTotalSectors).CopyTo(bs, 0x20);
                }
            }

            long dstBase = (long)newPartStartBytes;
            io.WriteAt(dstBase, bs);

            if (boot.IsFat32)
            {
                byte[] fsi = null;
                if (boot.FsInfoSector > 0 && boot.FsInfoSector < newReservedSectors)
                {
                    fsi = io.ReadAt(dstBase + (long)boot.FsInfoSector * boot.BytesPerSector, boot.BytesPerSector);
                    if (fsi.Length == boot.BytesPerSector &&
                        BitConverter.ToUInt32(fsi, 0) == 0x41615252u &&
                        BitConverter.ToUInt32(fsi, 484) == 0x61417272u)
                    {
                        BitConverter.GetBytes(freeClusterCount).CopyTo(fsi, 488);
                        BitConverter.GetBytes(nextFreeHint).CopyTo(fsi, 492);
                        io.WriteAt(dstBase + (long)boot.FsInfoSector * boot.BytesPerSector, fsi);
                    }
                }

                if (boot.BackupBootSector > 0 && boot.BackupBootSector < newReservedSectors)
                {
                    io.WriteAt(dstBase + (long)boot.BackupBootSector * boot.BytesPerSector, bs);
                    if (fsi != null && boot.FsInfoSector == 1 && boot.BackupBootSector + 1 < newReservedSectors)
                        io.WriteAt(dstBase + (long)(boot.BackupBootSector + 1) * boot.BytesPerSector, fsi);
                }
            }
        }

        private static void ShrinkFatInPlace(
            IRawDiskIo io,
            long partStart,
            long oldLenBytes,
            long newLenBytes,
            Action<int, string> progressCallback)
        {
            FatVolumeState st = RunPreFlightScan(io, partStart, oldLenBytes, true, true);
            FatBootGeometry boot = st.Boot;

            ulong newTotSec64 = (ulong)(newLenBytes / boot.BytesPerSector);
            if (newTotSec64 > 0xFFFFFFFFUL)
                throw new InvalidOperationException("Target size exceeds 32-bit FAT sector limit.");
            if (newTotSec64 <= boot.FirstDataSector)
                throw new InvalidOperationException("Target size is smaller than the FAT metadata area.");

            uint newTotSec = (uint)newTotSec64;
            uint newClusterCount = (newTotSec - boot.FirstDataSector) / boot.SectorsPerCluster;
            ValidateClusterCountForFatType(boot.IsFat32, newClusterCount);

            uint maxNewCluster = newClusterCount + 1u;

            if (newClusterCount < boot.ClusterCount)
            {
                // Count clusters above maxNewCluster needing evacuation
                int needed = 0;
                for (int i = 0; i < st.AllObjects.Count; i++)
                {
                    List<uint> cl = st.AllObjects[i].Clusters;
                    for (int k = 0; k < cl.Count; k++)
                        if (cl[k] > maxNewCluster) needed++;
                }

                var freePool = new List<uint>(needed);
                for (uint c = 2u; c <= maxNewCluster && freePool.Count < needed; c++)
                {
                    if (!GetBit(st.OwnedBitmap, c) && !st.Fat.IsBad(st.Fat.GetClusterValue(c)))
                        freePool.Add(c);
                }

                if (freePool.Count < needed)
                {
                    throw new InvalidOperationException(string.Format(
                        "Insufficient free FAT clusters below shrink boundary (needed {0}, available {1}).",
                        needed, freePool.Count));
                }

                int cursor = 0;
                var movedDirs = new HashSet<int>();
                var dirtyParents = new HashSet<int>();

                for (int oi = 0; oi < st.AllObjects.Count; oi++)
                {
                    FatEntryObject obj = st.AllObjects[oi];
                    bool touched = false;
                    uint oldFirst = obj.FirstCluster;

                    for (int ci = 0; ci < obj.Clusters.Count; ci++)
                    {
                        uint oldC = obj.Clusters[ci];
                        if (oldC <= maxNewCluster) continue;

                        uint newC = freePool[cursor++];
                        byte[] data = io.ReadAt(boot.ClusterToDiskByte(oldC), boot.ClusterSize);
                        io.WriteAt(boot.ClusterToDiskByte(newC), data);

                        SetBit(st.OwnedBitmap, oldC, false);
                        SetBit(st.OwnedBitmap, newC, true);
                        st.Fat.SetClusterValue(oldC, 0u);
                        obj.Clusters[ci] = newC;
                        touched = true;
                    }

                    if (touched)
                    {
                        for (int ci = 0; ci < obj.Clusters.Count; ci++)
                        {
                            uint next = (ci + 1 < obj.Clusters.Count) ? obj.Clusters[ci + 1] : st.Fat.EocMarker;
                            st.Fat.SetClusterValue(obj.Clusters[ci], next);
                        }
                        obj.FirstCluster = obj.Clusters[0];

                        if (obj.FirstCluster != oldFirst)
                        {
                            if (obj.ParentDirIndex >= 0)
                                dirtyParents.Add(obj.ParentDirIndex);
                            if (obj.IsDirectory)
                            {
                                for (int di = 0; di < st.AllDirs.Count; di++)
                                {
                                    if (ReferenceEquals(st.AllDirs[di].Obj, obj))
                                        movedDirs.Add(di);
                                }
                            }
                        }
                    }
                }

                // Clear any remaining FAT entries past maxNewCluster
                for (uint c = maxNewCluster + 1u; c <= boot.ClusterCount + 1u; c++)
                {
                    if (st.Fat.GetClusterValue(c) != 0u)
                        st.Fat.SetClusterValue(c, 0u);
                }

                // Rewrite modified parent directories + '.' / '..' entries of moved directories & their children
                var dirsToRewrite = new HashSet<int>(dirtyParents);
                foreach (int md in movedDirs)
                {
                    dirsToRewrite.Add(md);
                    FatDirNode mNode = st.AllDirs[md];
                    for (int si = 0; si < mNode.ChildSubdirIndices.Count; si++)
                        dirsToRewrite.Add(mNode.ChildSubdirIndices[si]);
                }

                foreach (int dIdx in dirsToRewrite)
                {
                    FatDirNode dir = st.AllDirs[dIdx];
                    byte[] dirBuf = ReadDirBytes(io, boot, dir);

                    if (dir.Index > 0 && dir.DotEntryOffset >= 0)
                        WriteDirEntryCluster(dirBuf, dir.DotEntryOffset, dir.Obj.FirstCluster, boot.IsFat32);

                    if (dir.Index > 0 && dir.DotDotEntryOffset >= 0)
                    {
                        uint parentClus = dir.ParentDirIndex == 0
                            ? 0u // Per Microsoft FATgen103, '..' pointing to Root ALWAYS has cluster 0 (even on FAT32!)
                            : st.AllDirs[dir.ParentDirIndex].Obj.FirstCluster;
                        WriteDirEntryCluster(dirBuf, dir.DotDotEntryOffset, parentClus, boot.IsFat32);
                    }

                    for (int ci = 0; ci < dir.ChildObjectIndices.Count; ci++)
                    {
                        FatEntryObject child = st.AllObjects[dir.ChildObjectIndices[ci]];
                        if (child.EntryByteOffset >= 0)
                            WriteDirEntryCluster(dirBuf, child.EntryByteOffset, child.FirstCluster, boot.IsFat32);
                    }

                    WriteDirBytes(io, boot, dir, dirBuf);
                }

                WriteFatTables(io, boot, st.Fat.RawEntries);
            }

            uint freeCount = CountFreeClusters(st.OwnedBitmap, st.Fat, newClusterCount);
            uint newRootClus = boot.IsFat32 ? st.AllDirs[0].Obj.FirstCluster : 0u;
            UpdateBootFsInfoAndBackup(io, boot, (ulong)partStart, newTotSec, boot.ReservedSectors, boot.FatSizeSectors, newRootClus, freeCount, 2u);
            if (progressCallback != null)
                progressCallback(45, "Shrunk FAT volume cleanly.");
        }

        private static void GrowFatInPlace(
            IRawDiskIo io,
            long partStart,
            long oldLenBytes,
            long newLenBytes,
            Action<int, string> progressCallback)
        {
            FatVolumeState st = RunPreFlightScan(io, partStart, oldLenBytes, true, true);
            FatBootGeometry boot = st.Boot;

            ulong newTotSec64 = (ulong)(newLenBytes / boot.BytesPerSector);
            if (newTotSec64 > 0xFFFFFFFFUL)
                throw new InvalidOperationException("Target size exceeds 32-bit FAT sector limit (2 TiB on 512B sectors).");

            uint newTotSec = (uint)newTotSec64;
            int entryBytes = boot.IsFat32 ? 4 : 2;

            // Solve expanded FAT geometry: keep FirstDataSector shift as an exact multiple K of SectorsPerCluster!
            ushort newRsvd = boot.ReservedSectors;
            uint newFatSz = boot.FatSizeSectors;
            uint shiftK = 0u;
            uint newFirstDataSec = boot.FirstDataSector;
            uint newClusterCount = (newTotSec - newFirstDataSec) / boot.SectorsPerCluster;

            for (int iter = 0; iter < 4; iter++)
            {
                ulong reqFatBytes = ((ulong)newClusterCount + 2UL) * (ulong)entryBytes;
                uint reqFatSec = (uint)((reqFatBytes + (ulong)boot.BytesPerSector - 1UL) / (ulong)boot.BytesPerSector);
                if (!boot.IsFat32 && reqFatSec > 65535u)
                    throw new InvalidOperationException("Expanded FAT16 table exceeds 65,535 sectors.");

                newFatSz = Math.Max(boot.FatSizeSectors, reqFatSec);
                uint deltaFatTotal = (newFatSz - boot.FatSizeSectors) * boot.NumFats;
                if (deltaFatTotal == 0u)
                {
                    shiftK = 0u;
                    newRsvd = boot.ReservedSectors;
                    newFirstDataSec = boot.FirstDataSector;
                    newClusterCount = (newTotSec - newFirstDataSec) / boot.SectorsPerCluster;
                    break;
                }

                shiftK = (deltaFatTotal + boot.SectorsPerCluster - 1u) / boot.SectorsPerCluster;
                uint totalAddedMetaSectors = shiftK * boot.SectorsPerCluster;
                uint rsvdPad = totalAddedMetaSectors - deltaFatTotal;
                if ((ulong)boot.ReservedSectors + rsvdPad > 65535UL)
                    throw new InvalidOperationException("Expanded FAT reserved sector count exceeds 65,535.");

                newRsvd = (ushort)(boot.ReservedSectors + rsvdPad);
                newFirstDataSec = boot.FirstDataSector + totalAddedMetaSectors;
                if (newTotSec <= newFirstDataSec)
                    throw new InvalidOperationException("Target size cannot accommodate expanded FAT tables.");

                newClusterCount = (newTotSec - newFirstDataSec) / boot.SectorsPerCluster;
            }

            ValidateClusterCountForFatType(boot.IsFat32, newClusterCount);

            if (shiftK == 0u)
            {
                // Zero-shift expansion: existing FAT tables already cover newClusterCount + 2!
                uint maxAddr = (uint)(((long)newFatSz * boot.BytesPerSector) / entryBytes);
                if (boot.ClusterCount + 2u < maxAddr)
                {
                    // Ensure newly exposed FAT entries [oldClusterCount + 2 .. newClusterCount + 1] are zeroed
                    bool anyDirty = false;
                    uint upper = Math.Min(maxAddr - 1u, newClusterCount + 1u);
                    for (uint c = boot.ClusterCount + 2u; c <= upper; c++)
                    {
                        if (st.Fat.GetClusterValue(c) != 0u)
                        {
                            st.Fat.SetClusterValue(c, 0u);
                            anyDirty = true;
                        }
                    }
                    if (anyDirty)
                        WriteFatTables(io, boot, st.Fat.RawEntries);
                }

                uint addedClusters = newClusterCount - boot.ClusterCount;
                uint oldFree = CountFreeClusters(st.OwnedBitmap, st.Fat, boot.ClusterCount);
                uint newRoot = boot.IsFat32 ? st.AllDirs[0].Obj.FirstCluster : 0u;
                UpdateBootFsInfoAndBackup(io, boot, (ulong)partStart, newTotSec, newRsvd, newFatSz, newRoot, oldFree + addedClusters, 2u);
                if (progressCallback != null)
                    progressCallback(88, "Expanded FAT volume cleanly.");
                return;
            }

            // Grow with cluster-heap front shift K > 0:
            // Every old cluster c_old >= 2 + K stays at the EXACT SAME disk byte offset and becomes c_new = c_old - K!
            uint evacMaxOld = 2u + shiftK - 1u;
            int needEvac = 0;
            for (int oi = 0; oi < st.AllObjects.Count; oi++)
            {
                List<uint> cl = st.AllObjects[oi].Clusters;
                for (int ci = 0; ci < cl.Count; ci++)
                {
                    if (cl[ci] <= evacMaxOld)
                        needEvac++;
                }
            }

            uint oldCoordMax = newClusterCount + shiftK + 1u;
            var freeOldPool = new List<uint>(needEvac);
            // Prefer newly appended tail clusters [boot.ClusterCount + 2 .. oldCoordMax] first!
            for (uint c = Math.Max(2u + shiftK, boot.ClusterCount + 2u); c <= oldCoordMax && freeOldPool.Count < needEvac; c++)
                freeOldPool.Add(c);
            for (uint c = 2u + shiftK; c <= Math.Min(boot.ClusterCount + 1u, oldCoordMax) && freeOldPool.Count < needEvac; c++)
            {
                if (!GetBit(st.OwnedBitmap, c) && !st.Fat.IsBad(st.Fat.GetClusterValue(c)))
                    freeOldPool.Add(c);
            }

            if (freeOldPool.Count < needEvac)
                throw new InvalidOperationException("Not enough free clusters to relocate front clusters for expanded FAT table.");

            // Read FAT16 fixed Root Directory into memory BEFORE expanded FAT1/FAT2 overwrite oldFixedRootDir!
            byte[] fat16RootBuf = (!boot.IsFat32) ? ReadDirBytes(io, boot, st.AllDirs[0]) : null;

            // Step 1: Copy front cluster payloads [2 .. 2 + K - 1] to their destinations at old coordinates
            int poolIdx = 0;
            for (int oi = 0; oi < st.AllObjects.Count; oi++)
            {
                FatEntryObject obj = st.AllObjects[oi];
                for (int ci = 0; ci < obj.Clusters.Count; ci++)
                {
                    uint oldC = obj.Clusters[ci];
                    if (oldC > evacMaxOld)
                        continue;

                    uint dstOld = freeOldPool[poolIdx++];
                    byte[] payload = io.ReadAt(boot.ClusterToDiskByte(oldC), boot.ClusterSize);
                    io.WriteAt(boot.ClusterToDiskByte(dstOld), payload);
                    obj.Clusters[ci] = dstOld;
                }
            }

            // Step 2: Shift all object cluster lists by -K into new cluster coordinates and build new FAT array!
            int newFatEntryCap = (int)(((long)newFatSz * boot.BytesPerSector) / entryBytes);
            uint[] newRawFat = new uint[newFatEntryCap];
            newRawFat[0] = st.Fat.RawEntries[0];
            newRawFat[1] = st.Fat.RawEntries[1];

            // Preserve any BAD cluster markers >= 2 + K
            for (uint cOld = 2u + shiftK; cOld <= boot.ClusterCount + 1u; cOld++)
            {
                if (st.Fat.IsBad(st.Fat.GetClusterValue(cOld)))
                {
                    uint cNew = cOld - shiftK;
                    if (cNew < (uint)newRawFat.Length)
                        newRawFat[cNew] = boot.IsFat32 ? FAT32_BAD : FAT16_BAD;
                }
            }

            uint allocatedClustersNew = 0u;
            for (int oi = 0; oi < st.AllObjects.Count; oi++)
            {
                FatEntryObject obj = st.AllObjects[oi];
                for (int ci = 0; ci < obj.Clusters.Count; ci++)
                    obj.Clusters[ci] -= shiftK;

                obj.FirstCluster = obj.Clusters[0];
                for (int ci = 0; ci < obj.Clusters.Count; ci++)
                {
                    uint cur = obj.Clusters[ci];
                    uint nxt = (ci + 1 < obj.Clusters.Count) ? obj.Clusters[ci + 1] : st.Fat.EocMarker;
                    newRawFat[cur] = nxt;
                    allocatedClustersNew++;
                }
            }

            // Construct grown geometry view
            var grownBoot = new FatBootGeometry
            {
                PartStartOffset = partStart,
                BootSector = boot.BootSector,
                IsFat32 = boot.IsFat32,
                BytesPerSector = boot.BytesPerSector,
                SectorsPerCluster = boot.SectorsPerCluster,
                ClusterSize = boot.ClusterSize,
                ReservedSectors = newRsvd,
                NumFats = boot.NumFats,
                RootEntCnt = boot.RootEntCnt,
                RootDirSectors = boot.RootDirSectors,
                TotalSectors = newTotSec,
                FatSizeSectors = newFatSz,
                FirstDataSector = newFirstDataSec,
                ClusterCount = newClusterCount,
                RootFirstCluster = boot.IsFat32 ? st.AllDirs[0].Obj.FirstCluster : 0u,
                FsInfoSector = boot.FsInfoSector,
                BackupBootSector = boot.BackupBootSector,
                HiddenSectors = boot.HiddenSectors,
                ExtFlags = boot.ExtFlags
            };

            // Zero any newly added reserved padding sectors [oldRsvd .. newRsvd)
            if (newRsvd > boot.ReservedSectors)
            {
                int padBytes = (newRsvd - boot.ReservedSectors) * boot.BytesPerSector;
                io.WriteAt(partStart + (long)boot.ReservedSectors * boot.BytesPerSector, new byte[padBytes]);
            }

            // Step 3: Write new FAT1 and FAT2
            WriteFatTables(io, grownBoot, newRawFat);

            // Step 4: Rewrite Root + ALL subdirectories with shifted FirstCluster, '.' and '..' pointers!
            for (int dIdx = 0; dIdx < st.AllDirs.Count; dIdx++)
            {
                FatDirNode dir = st.AllDirs[dIdx];
                byte[] dirBuf = (dIdx == 0 && !grownBoot.IsFat32)
                    ? fat16RootBuf
                    : ReadDirBytes(io, grownBoot, dir);

                if (dIdx > 0 && dir.DotEntryOffset >= 0)
                    WriteDirEntryCluster(dirBuf, dir.DotEntryOffset, dir.Obj.FirstCluster, grownBoot.IsFat32);

                if (dIdx > 0 && dir.DotDotEntryOffset >= 0)
                {
                    uint parentClus = dir.ParentDirIndex == 0 ? 0u : st.AllDirs[dir.ParentDirIndex].Obj.FirstCluster;
                    WriteDirEntryCluster(dirBuf, dir.DotDotEntryOffset, parentClus, grownBoot.IsFat32);
                }

                for (int ci = 0; ci < dir.ChildObjectIndices.Count; ci++)
                {
                    FatEntryObject child = st.AllObjects[dir.ChildObjectIndices[ci]];
                    if (child.EntryByteOffset >= 0)
                        WriteDirEntryCluster(dirBuf, child.EntryByteOffset, child.FirstCluster, grownBoot.IsFat32);
                }

                WriteDirBytes(io, grownBoot, dir, dirBuf);
            }

            // Step 5: Write updated Boot Sector, FSInfo, and Backup Boot Sector
            uint freeCountNew = newClusterCount >= allocatedClustersNew ? (newClusterCount - allocatedClustersNew) : 0u;
            UpdateBootFsInfoAndBackup(io, grownBoot, (ulong)partStart, newTotSec, newRsvd, newFatSz, grownBoot.RootFirstCluster, freeCountNew, 2u);

            if (progressCallback != null)
                progressCallback(88, "Expanded FAT volume and remapped cluster table cleanly.");
        }

        private static uint CountFreeClusters(byte[] ownedBmp, FatTableMemory fat, uint clusterCount)
        {
            uint free = 0u;
            for (uint c = 2u; c <= clusterCount + 1u; c++)
            {
                if (!GetBit(ownedBmp, c) && !fat.IsBad(fat.GetClusterValue(c)))
                    free++;
            }
            return free;
        }

        /// <summary>
        /// Executes an offline, non-destructive FAT16 or FAT32 resize and/or WAL-protected move.
        /// </summary>
        public static void ResizeOrMoveFat(
            IRawDiskIo io,
            PartitionEntry part,
            long oldStartOffset,
            long oldLengthBytes,
            long newStartOffset,
            long newLengthBytes,
            WalMoveJournal walJournal,
            Action commitPartitionTable,
            Action<int, string> progressCallback)
        {
            if (io == null) throw new ArgumentNullException("io");
            if (part == null) throw new ArgumentNullException("part");

            if (progressCallback != null)
                progressCallback(5, "Pre-flight validating FAT tables & directory hierarchy...");

            // Phase A: Read-Only Pre-Flight Scan (zero writes until volume is verified 100% consistent)
            FatVolumeState preState = RunPreFlightScan(io, oldStartOffset, oldLengthBytes, true, true);

            // Also pre-validate that target size stays within FAT16 vs FAT32 cluster-count spec limits!
            ulong estTotSec = (ulong)(newLengthBytes / preState.Boot.BytesPerSector);
            if (estTotSec <= preState.Boot.FirstDataSector || estTotSec > 0xFFFFFFFFUL)
                throw new InvalidOperationException("Target size is outside valid FAT sector bounds.");
            ulong approxClusters = (estTotSec - preState.Boot.FirstDataSector) / preState.Boot.SectorsPerCluster;
            ValidateClusterCountForFatType(preState.Boot.IsFat32, approxClusters);

            long currentStart = oldStartOffset;
            long currentLength = oldLengthBytes;

            // Phase B.1: Shrink at oldStartOffset BEFORE moving
            if (newLengthBytes < oldLengthBytes)
            {
                ShrinkFatInPlace(io, currentStart, currentLength, newLengthBytes, progressCallback);
                currentLength = newLengthBytes;
                io.Flush();
            }

            // Phase B.2: WAL-Protected Sector Move (if StartOffset changed) + BPB_HiddSec & Backup Boot sync
            if (newStartOffset != oldStartOffset)
            {
                long moveBytes = Math.Min(currentLength, newLengthBytes);
                if (walJournal != null)
                {
                    walJournal.ExecuteMove(
                        delegate(long off, int len) { return io.ReadAt(off, len); },
                        delegate(long off, byte[] data) { io.WriteAt(off, data); },
                        delegate() { io.Flush(); },
                        delegate(int pct)
                        {
                            if (progressCallback != null)
                                progressCallback(45 + (pct * 30) / 100, string.Format("Journaled FAT sector move ({0}%)...", pct));
                        });
                }
                else
                {
                    MoveRawFallback(io, currentStart, newStartOffset, moveBytes);
                }

                // Clear vacated leading sectors when moving right so stale boot sectors never linger
                if (newStartOffset > currentStart)
                {
                    long clearBytes = Math.Min(65536L, newStartOffset - currentStart);
                    clearBytes = (clearBytes / preState.Boot.BytesPerSector) * preState.Boot.BytesPerSector;
                    if (clearBytes > 0)
                        io.WriteAt(currentStart, new byte[(int)clearBytes]);
                }

                currentStart = newStartOffset;
                SyncFatHiddenSectorsOnly(io, currentStart, moveBytes);
                io.Flush();
            }

            // Phase B.3: Grow at newStartOffset
            if (newLengthBytes > oldLengthBytes)
            {
                GrowFatInPlace(io, currentStart, currentLength, newLengthBytes, progressCallback);
                currentLength = newLengthBytes;
                io.Flush();
            }

            // Phase C: Atomic Partition Table Commit -> Complete & Delete WAL
            if (commitPartitionTable != null)
            {
                if (progressCallback != null)
                    progressCallback(92, "Committing partition table...");
                commitPartitionTable();
            }
            io.Flush();

            if (walJournal != null)
                walJournal.CompleteAndDelete();

            // Refresh free/used byte counts from finalized FAT volume
            FatVolumeState finalSt = RunPreFlightScan(io, newStartOffset, newLengthBytes, false, true);
            uint freeClus = CountFreeClusters(finalSt.OwnedBitmap, finalSt.Fat, finalSt.Boot.ClusterCount);
            long freeBytes = (long)freeClus * finalSt.Boot.ClusterSize;
            part.FreeBytes = Math.Min(newLengthBytes, freeBytes);
            part.UsedBytes = Math.Max(0L, newLengthBytes - part.FreeBytes.Value);

            if (progressCallback != null)
                progressCallback(98, "FAT resize/move verified and committed.");
        }

        public static void SyncFatHiddenSectorsOnly(IRawDiskIo io, long newPartStart, long partLenBytes)
        {
            FatBootGeometry boot = ReadAndValidateFatBoot(io, newPartStart, partLenBytes, false);
            uint newHidd = (uint)Math.Min((ulong)uint.MaxValue, (ulong)newPartStart / (ulong)boot.BytesPerSector);
            BitConverter.GetBytes(newHidd).CopyTo(boot.BootSector, 0x1C);
            io.WriteAt(newPartStart, boot.BootSector);

            if (boot.IsFat32 && boot.BackupBootSector > 0 && boot.BackupBootSector < boot.ReservedSectors)
                io.WriteAt(newPartStart + (long)boot.BackupBootSector * boot.BytesPerSector, boot.BootSector);
        }

        private static void MoveRawFallback(IRawDiskIo io, long oldStart, long newStart, long length)
        {
            const int chunk = 1048576;
            if (newStart < oldStart)
            {
                long pos = 0;
                while (pos < length)
                {
                    int n = (int)Math.Min(chunk, length - pos);
                    io.WriteAt(newStart + pos, io.ReadAt(oldStart + pos, n));
                    pos += n;
                }
            }
            else if (newStart > oldStart)
            {
                long rem = length;
                while (rem > 0)
                {
                    int n = (int)Math.Min(chunk, rem);
                    long pos = rem - n;
                    io.WriteAt(newStart + pos, io.ReadAt(oldStart + pos, n));
                    rem -= n;
                }
            }
        }

        /// <summary>
        /// Strict Microsoft FATgen103 structural verifier: validates BPB geometry, FAT1 == FAT2 mirror equality,
        /// Backup Boot Sector equality (on FAT32), full directory tree reachability, '.' and '..' link accuracy,
        /// and zero cross-linked or orphan clusters.
        /// </summary>
        public static void VerifyFatVolumeIntegrity(IRawDiskIo io, long partStart, long partLenBytes, out string summary)
        {
            FatVolumeState st = RunPreFlightScan(io, partStart, partLenBytes, false, true);
            FatBootGeometry boot = st.Boot;

            if (boot.IsFat32 && boot.BackupBootSector > 0 && boot.BackupBootSector < boot.ReservedSectors)
            {
                byte[] bk = io.ReadAt(partStart + (long)boot.BackupBootSector * boot.BytesPerSector, boot.BytesPerSector);
                for (int i = 0; i < boot.BytesPerSector; i++)
                {
                    // Ignore Windows dirty flag byte +0x41 when comparing boot & backup boot
                    if (i == 0x41) continue;
                    if (boot.BootSector[i] != bk[i])
                    {
                        throw new InvalidDataException(string.Format(
                            "FAT32 Backup Boot Sector at LBA {0} differs from Primary Boot Sector at +0x{1:X2}.",
                            boot.BackupBootSector, i));
                    }
                }
            }

            // Verify '.' and '..' directory entries across all subdirectories
            for (int dIdx = 1; dIdx < st.AllDirs.Count; dIdx++)
            {
                FatDirNode dir = st.AllDirs[dIdx];
                byte[] dirBuf = ReadDirBytes(io, boot, dir);
                if (dir.DotEntryOffset >= 0)
                {
                    uint dotClus = ReadDirEntryCluster(dirBuf, dir.DotEntryOffset, boot.IsFat32);
                    if (dotClus != dir.Obj.FirstCluster)
                        throw new InvalidDataException(string.Format(
                            "FAT directory '.' entry mismatch (expected cluster {0}, got {1}).", dir.Obj.FirstCluster, dotClus));
                }
                if (dir.DotDotEntryOffset >= 0)
                {
                    uint expectedParent = dir.ParentDirIndex == 0 ? 0u : st.AllDirs[dir.ParentDirIndex].Obj.FirstCluster;
                    uint dotDotClus = ReadDirEntryCluster(dirBuf, dir.DotDotEntryOffset, boot.IsFat32);
                    if (dotDotClus != expectedParent)
                        throw new InvalidDataException(string.Format(
                            "FAT directory '..' entry mismatch (expected cluster {0}, got {1}).", expectedParent, dotDotClus));
                }
            }

            uint freeClusters = CountFreeClusters(st.OwnedBitmap, st.Fat, boot.ClusterCount);
            summary = string.Format(
                "{0} verified: {1} clusters ({2} B/cluster), FAT1==FAT2 synced, {3} dirs, {4} objects, {5} free clusters.",
                boot.IsFat32 ? "FAT32" : "FAT16",
                boot.ClusterCount,
                boot.ClusterSize,
                st.AllDirs.Count,
                st.AllObjects.Count,
                freeClusters);
        }
    }
}
