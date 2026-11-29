using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using WinParted.Core.Compression;
using WinParted.Models;

namespace WinParted.Core
{
    internal enum CompressedSegmentCodec
    {
        None = 0,
        Zlib = 1,
        BtrfsLzo = 2,
        Zstd = 3
    }

    internal sealed class VirtualFsDataSegment
    {
        public long DiskOffset;               // -1L = sparse/unwritten zero hole
        public long DiskByteLength;           // Raw bytes on disk (or hole length when DiskOffset == -1L)
        public CompressedSegmentCodec Codec;  // None for raw / zero hole
        public long UncompressedTotalBytes;   // Btrfs ram_bytes for compressed extents
        public long SliceOffsetInUncompressed;// Btrfs extent offset within ram_bytes
        public long LogicalLength;            // Logical bytes contributed to file stream
        public int SectorPageSize;            // Btrfs sector size for LZO page framing
    }

    /// <summary>
    /// In-memory representation of a file or directory node inside a mounted read-only foreign filesystem,
    /// supporting inline payloads, sparse holes, multi-extent runs, and transparent per-extent decompression.
    /// </summary>
    public class VirtualFsNode
    {
        public VirtualFsNode()
        {
            Children = new List<VirtualFsNode>();
            PermissionsString = "r--r--r--";
            ModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        public string Name { get; set; }
        public string FullPath { get; set; }
        public bool IsDirectory { get; set; }
        public long SizeBytes { get; set; }
        public ulong InodeOrObjectId { get; set; }
        public string PermissionsString { get; set; }
        public DateTime ModifiedUtc { get; set; }
        public long ContentOffset { get; set; }
        public long ContentLength { get; set; }
        public byte[] InlineContent { get; set; }
        public List<KeyValuePair<long, long>> ContentExtents { get; set; }
        public List<VirtualFsNode> Children { get; set; }

        internal List<VirtualFsDataSegment> Segments { get; set; }
        internal Func<Func<bool>, byte[]> DeferredDecoder { get; set; }
    }

    /// <summary>
    /// State and parsed directory tree for a strictly read-only mounted foreign partition.
    /// </summary>
    public class MountedReadOnlyVolume
    {
        public string MountId { get; set; }
        public string MountPath { get; set; }
        public int DiskNumber { get; set; }
        public int PartitionNumber { get; set; }
        public long StartingOffset { get; set; }
        public long PartitionLength { get; set; }
        public FileSystemType FileSystem { get; set; }
        public string Label { get; set; }
        public string UUID { get; set; }
        public long BlockSize { get; set; }
        public long TotalBlocks { get; set; }
        public long FreeBlocks { get; set; }
        public string SuperblockSummary { get; set; }
        public bool IsReadOnly { get { return true; } }
        public VirtualFsNode RootNode { get; set; }
    }

    /// <summary>
    /// Strict read-only userspace filesystem parser, streaming exporter (4 MiB chunks), and search engine
    /// for Ext2/3/4, Btrfs, XFS, APFS, HFS+/HFSX, Classic HFS, and ISO9660 volumes.
    /// Never writes any bytes or synthetic overlays to disk.
    /// </summary>
    public static class ReadOnlyFileSystemMountEngine
    {
        private static readonly object SyncLock = new object();
        private static readonly Dictionary<string, MountedReadOnlyVolume> ActiveMounts = new Dictionary<string, MountedReadOnlyVolume>();
        private const long CopyStreamChunkBytes = 4L * 1048576L;

        /// <summary>
        /// Returns true if the given filesystem has a complete read-only directory/file parser.
        /// </summary>
        public static bool IsSupportedNonMicrosoftFs(FileSystemType fs)
        {
            return FileSystemCapabilities.CanBrowseReadOnly(fs);
        }

        private static string MakeMountKey(int diskNumber, long startingOffset)
        {
            return diskNumber + ":" + startingOffset;
        }

        public static MountedReadOnlyVolume GetMount(int diskNumber, long startingOffset)
        {
            lock (SyncLock)
            {
                MountedReadOnlyVolume vol;
                if (ActiveMounts.TryGetValue(MakeMountKey(diskNumber, startingOffset), out vol))
                    return vol;
                return null;
            }
        }

        public static bool Unmount(int diskNumber, long startingOffset)
        {
            lock (SyncLock)
            {
                return ActiveMounts.Remove(MakeMountKey(diskNumber, startingOffset));
            }
        }

        public static void UnmountRange(int diskNumber, long startingOffset, long length)
        {
            Unmount(diskNumber, startingOffset);
            if (length <= 0) return;

            string prefix = diskNumber + ":";
            long rangeEnd = startingOffset + length;
            lock (SyncLock)
            {
                var toRemove = new List<string>();
                foreach (var k in ActiveMounts.Keys)
                {
                    if (!k.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    long keyOff;
                    if (long.TryParse(k.Substring(prefix.Length), out keyOff))
                    {
                        if (keyOff >= startingOffset && keyOff < rangeEnd)
                            toRemove.Add(k);
                    }
                }
                for (int i = 0; i < toRemove.Count; i++)
                    ActiveMounts.Remove(toRemove[i]);
            }
        }

        public static int UnmountDisk(int diskNumber)
        {
            string prefix = diskNumber + ":";
            lock (SyncLock)
            {
                var keys = new List<string>();
                foreach (var k in ActiveMounts.Keys)
                {
                    if (k.StartsWith(prefix, StringComparison.Ordinal))
                        keys.Add(k);
                }
                for (int i = 0; i < keys.Count; i++)
                    ActiveMounts.Remove(keys[i]);
                return keys.Count;
            }
        }

        public static void UnmountAll()
        {
            lock (SyncLock)
            {
                ActiveMounts.Clear();
            }
        }

        /// <summary>
        /// Pure in-memory mount-cache eviction for a partition range (never writes to disk).
        /// </summary>
        public static void PurgePartitionOverlaysAndCache(DiskInfo disk, long startingOffset, long partitionLength, bool unusedFlag = false)
        {
            if (disk == null) return;
            UnmountRange(disk.DiskNumber, startingOffset, partitionLength);
        }

        /// <summary>
        /// Pure in-memory mount-cache eviction for a disk (never writes to disk).
        /// </summary>
        public static void PurgeDiskOverlaysAndCache(int diskNumber)
        {
            UnmountDisk(diskNumber);
        }

        private static bool IsSameFsFamily(FileSystemType a, FileSystemType b)
        {
            if (a == b) return true;
            bool aExt = (a == FileSystemType.Ext2 || a == FileSystemType.Ext3 || a == FileSystemType.Ext4);
            bool bExt = (b == FileSystemType.Ext2 || b == FileSystemType.Ext3 || b == FileSystemType.Ext4);
            if (aExt && bExt) return true;
            bool aHfs = (a == FileSystemType.HFS || a == FileSystemType.HFSPlus);
            bool bHfs = (b == FileSystemType.HFS || b == FileSystemType.HFSPlus);
            if (aHfs && bHfs) return true;
            return false;
        }

        public static bool HasValidSuperblockSignature(DiskInfo disk, PartitionEntry part)
        {
            if (disk == null || part == null || part.IsUnallocated || part.PartitionLength < 1024)
                return false;

            var probe = new PartitionEntry
            {
                PartitionNumber = part.PartitionNumber,
                StartingOffset = part.StartingOffset,
                PartitionLength = part.PartitionLength,
                LogicalSectorSize = disk.LogicalSectorSize,
                PhysicalSectorSize = disk.PhysicalSectorSize,
                FileSystem = FileSystemType.RAW
            };
            bool prevCanRaw = disk.CanRawRead;
            disk.CanRawRead = true;
            try
            {
                RawDiskEngine.InspectPartitionSuperblock(disk, probe);
            }
            finally
            {
                disk.CanRawRead = prevCanRaw;
            }

            if (probe.FileSystem == FileSystemType.RAW || probe.FileSystem == FileSystemType.Unallocated)
                return false;

            return IsSameFsFamily(probe.FileSystem, part.FileSystem);
        }

        /// <summary>
        /// Mounts a foreign partition strictly read-only by parsing its native on-disk directory structures.
        /// </summary>
        public static MountedReadOnlyVolume MountReadOnly(DiskInfo disk, PartitionEntry part, bool requireVirtualDisk = false)
        {
            if (disk == null) throw new ArgumentNullException("disk");
            if (part == null) throw new ArgumentNullException("part");
            if (part.IsUnallocated || part.IsExtendedContainer)
                throw new InvalidOperationException("Cannot mount unallocated or extended container space.");
            if (requireVirtualDisk && !disk.IsVirtualImage)
                throw new InvalidOperationException("Test safety restriction: Read-only mount tests are restricted to virtual disk images.");
            if (!IsSupportedNonMicrosoftFs(part.FileSystem))
            {
                throw new NotSupportedException(string.Format(
                    "Read-only explorer supports Ext2/3/4, Btrfs, XFS, APFS, HFS+, Classic HFS, and ISO9660. Selected partition uses {0}.",
                    FileSystemColors.GetDisplayName(part.FileSystem)));
            }
            if (!HasValidSuperblockSignature(disk, part))
            {
                Unmount(disk.DiskNumber, part.StartingOffset);
                throw new InvalidOperationException(
                    "No valid " + FileSystemColors.GetDisplayName(part.FileSystem) +
                    " superblock signature was found on disk (the volume may have been wiped, reformatted, or corrupted).");
            }

            string mountId = string.Format("ro_disk{0}_p{1}", disk.DiskNumber, part.PartitionNumber);
            string mountPath = string.Format("/mnt/ro/disk{0}p{1}", disk.DiskNumber, part.PartitionNumber);

            var vol = new MountedReadOnlyVolume
            {
                MountId = mountId,
                MountPath = mountPath,
                DiskNumber = disk.DiskNumber,
                PartitionNumber = part.PartitionNumber,
                StartingOffset = part.StartingOffset,
                PartitionLength = part.PartitionLength,
                FileSystem = part.FileSystem,
                Label = part.Label ?? string.Empty,
                UUID = part.UUID ?? string.Empty,
                BlockSize = 4096
            };

            switch (part.FileSystem)
            {
                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                    ParseExtVolume(disk, part, vol);
                    break;
                case FileSystemType.HFSPlus:
                    ParseHfsPlusVolume(disk, part, vol);
                    break;
                case FileSystemType.HFS:
                    ParseClassicHfsVolume(disk, part, vol);
                    break;
                case FileSystemType.APFS:
                    ParseApfsVolume(disk, part, vol);
                    break;
                case FileSystemType.Btrfs:
                    ParseBtrfsVolume(disk, part, vol);
                    break;
                case FileSystemType.XFS:
                    ParseXfsVolume(disk, part, vol);
                    break;
                case FileSystemType.ISO9660:
                    ParseIso9660Volume(disk, part, vol);
                    break;
                default:
                    throw new NotSupportedException("Unsupported filesystem for read-only explorer: " + part.FileSystem);
            }

            part.IsMounted = true;
            lock (SyncLock)
            {
                ActiveMounts[MakeMountKey(disk.DiskNumber, part.StartingOffset)] = vol;
            }
            return vol;
        }

        public static byte[] ReadFileBytes(DiskInfo disk, PartitionEntry part, VirtualFsNode fileNode, int maxBytes = 262144)
        {
            if (fileNode == null || fileNode.IsDirectory || maxBytes <= 0)
                return new byte[0];

            using (var ms = new MemoryStream())
            {
                CopyFileNodeToStream(disk, part, fileNode, ms, maxBytes, null, null);
                return ms.ToArray();
            }
        }

        public static long CopyFileNodeToStream(
            DiskInfo disk,
            PartitionEntry part,
            VirtualFsNode fileNode,
            Stream destination,
            long maxBytesToCopy = long.MaxValue,
            Action<long, long> onProgress = null,
            Func<bool> isCancelled = null)
        {
            if (fileNode == null || fileNode.IsDirectory || destination == null || maxBytesToCopy <= 0)
                return 0;

            if (isCancelled != null && isCancelled())
                throw new OperationCanceledException("File read cancelled.");

            if (fileNode.InlineContent != null)
            {
                int toWrite = (int)Math.Min((long)fileNode.InlineContent.Length, maxBytesToCopy);
                if (toWrite > 0)
                {
                    destination.Write(fileNode.InlineContent, 0, toWrite);
                    if (onProgress != null) onProgress(toWrite, toWrite);
                }
                return toWrite;
            }

            if (fileNode.DeferredDecoder != null)
            {
                byte[] decoded = fileNode.DeferredDecoder(isCancelled);
                if (decoded == null)
                    throw new InvalidDataException("Compressed file decoder returned null payload for '" + fileNode.FullPath + "'.");
                int toWrite = (int)Math.Min((long)decoded.Length, maxBytesToCopy);
                if (toWrite > 0)
                {
                    destination.Write(decoded, 0, toWrite);
                    if (onProgress != null) onProgress(toWrite, toWrite);
                }
                return toWrite;
            }

            if (fileNode.Segments != null && fileNode.Segments.Count > 0 && fileNode.ContentLength > 0)
            {
                long targetTotal = Math.Min(fileNode.ContentLength, maxBytesToCopy);
                long written = 0;

                for (int i = 0; i < fileNode.Segments.Count && written < targetTotal; i++)
                {
                    if (isCancelled != null && isCancelled())
                        throw new OperationCanceledException("File export was cancelled.");

                    VirtualFsDataSegment seg = fileNode.Segments[i];
                    long segWant = Math.Min(targetTotal - written, seg.LogicalLength);
                    if (segWant <= 0) continue;

                    if (seg.DiskOffset == -1L)
                    {
                        byte[] zeroBuf = new byte[(int)Math.Min(65536L, segWant)];
                        long remZero = segWant;
                        while (remZero > 0)
                        {
                            if (isCancelled != null && isCancelled())
                                throw new OperationCanceledException("File export was cancelled.");
                            int zc = (int)Math.Min((long)zeroBuf.Length, remZero);
                            destination.Write(zeroBuf, 0, zc);
                            written += zc;
                            remZero -= zc;
                            if (onProgress != null) onProgress(written, targetTotal);
                        }
                        continue;
                    }

                    if (seg.Codec != CompressedSegmentCodec.None)
                    {
                        if (seg.DiskOffset < part.StartingOffset || seg.DiskOffset + seg.DiskByteLength > part.EndOffset || seg.DiskByteLength <= 0)
                            throw new InvalidDataException("Compressed extent lies outside partition bounds for '" + fileNode.FullPath + "'.");
                        if (seg.DiskByteLength > 128L * 1048576L || seg.UncompressedTotalBytes > 256L * 1048576L)
                            throw new InvalidDataException("Compressed extent exceeds safety allocation cap.");

                        byte[] compBytes = RawDiskEngine.ReadBytes(disk, seg.DiskOffset, (int)seg.DiskByteLength);
                        if (compBytes == null || compBytes.Length != (int)seg.DiskByteLength)
                            throw new IOException("Short read on compressed extent for '" + fileNode.FullPath + "'.");

                        int expectedUnc = (int)Math.Max(seg.UncompressedTotalBytes, seg.SliceOffsetInUncompressed + seg.LogicalLength);
                        byte[] rawUnc;
                        switch (seg.Codec)
                        {
                            case CompressedSegmentCodec.Zlib:
                                rawUnc = ForeignFsDecompressors.DecompressZlib(compBytes, 0, compBytes.Length, expectedUnc);
                                break;
                            case CompressedSegmentCodec.BtrfsLzo:
                                rawUnc = ForeignFsDecompressors.DecompressBtrfsLzo(compBytes, 0, compBytes.Length, expectedUnc, seg.SectorPageSize > 0 ? seg.SectorPageSize : 4096);
                                break;
                            case CompressedSegmentCodec.Zstd:
                                rawUnc = ForeignFsDecompressors.DecompressZstd(compBytes, 0, compBytes.Length, expectedUnc);
                                break;
                            default:
                                throw new NotSupportedException("Unsupported compressed segment codec: " + seg.Codec);
                        }

                        if (seg.SliceOffsetInUncompressed < 0 || seg.SliceOffsetInUncompressed >= rawUnc.Length)
                            throw new InvalidDataException("Compressed extent slice offset exceeds decompressed payload length.");

                        int availSlice = (int)Math.Min(segWant, rawUnc.Length - seg.SliceOffsetInUncompressed);
                        if (availSlice <= 0)
                            throw new InvalidDataException("Decompressed extent slice yielded 0 bytes.");

                        destination.Write(rawUnc, (int)seg.SliceOffsetInUncompressed, availSlice);
                        written += availSlice;
                        if (onProgress != null) onProgress(written, targetTotal);
                        continue;
                    }

                    if (seg.DiskOffset < part.StartingOffset || seg.DiskOffset >= part.EndOffset)
                        throw new InvalidDataException("Extent offset out of partition bounds for '" + fileNode.FullPath + "'.");

                    long extAvail = Math.Min(seg.DiskByteLength, part.EndOffset - seg.DiskOffset);
                    long remRaw = Math.Min(segWant, extAvail);
                    long cursor = seg.DiskOffset;
                    while (remRaw > 0)
                    {
                        if (isCancelled != null && isCancelled())
                            throw new OperationCanceledException("File export was cancelled.");
                        int chunkLen = (int)Math.Min(CopyStreamChunkBytes, remRaw);
                        byte[] chunk = RawDiskEngine.ReadBytes(disk, cursor, chunkLen);
                        int actual = Math.Min(chunkLen, chunk.Length);
                        if (actual <= 0)
                            throw new IOException("Short disk read while reading '" + fileNode.FullPath + "'.");
                        destination.Write(chunk, 0, actual);
                        written += actual;
                        cursor += actual;
                        remRaw -= actual;
                        if (onProgress != null) onProgress(written, targetTotal);
                        if (actual < chunkLen) break;
                    }
                }
                return written;
            }

            if (fileNode.ContentExtents != null && fileNode.ContentExtents.Count > 0 && fileNode.ContentLength > 0)
            {
                long targetTotal = Math.Min(fileNode.ContentLength, maxBytesToCopy);
                long written = 0;

                for (int i = 0; i < fileNode.ContentExtents.Count && written < targetTotal; i++)
                {
                    if (isCancelled != null && isCancelled())
                        throw new OperationCanceledException("File export was cancelled.");

                    long extOff = fileNode.ContentExtents[i].Key;
                    long extLen = fileNode.ContentExtents[i].Value;
                    if (extOff == -1L && extLen > 0)
                    {
                        long zeroRem = Math.Min(targetTotal - written, extLen);
                        byte[] zeroBuf = new byte[(int)Math.Min(65536L, zeroRem)];
                        while (zeroRem > 0)
                        {
                            if (isCancelled != null && isCancelled())
                                throw new OperationCanceledException("File export was cancelled.");
                            int zChunk = (int)Math.Min((long)zeroBuf.Length, zeroRem);
                            destination.Write(zeroBuf, 0, zChunk);
                            written += zChunk;
                            zeroRem -= zChunk;
                            if (onProgress != null) onProgress(written, targetTotal);
                        }
                        continue;
                    }

                    if (extOff < part.StartingOffset || extOff >= part.EndOffset || extLen <= 0)
                        continue;

                    long extAvail = Math.Min(extLen, part.EndOffset - extOff);
                    long remInExt = Math.Min(targetTotal - written, extAvail);
                    long cursor = extOff;

                    while (remInExt > 0)
                    {
                        if (isCancelled != null && isCancelled())
                            throw new OperationCanceledException("File export was cancelled.");

                        int chunkLen = (int)Math.Min(CopyStreamChunkBytes, remInExt);
                        byte[] chunk = RawDiskEngine.ReadBytes(disk, cursor, chunkLen);
                        int actual = Math.Min(chunkLen, chunk.Length);
                        if (actual <= 0) return written;

                        destination.Write(chunk, 0, actual);
                        written += actual;
                        cursor += actual;
                        remInExt -= actual;

                        if (onProgress != null) onProgress(written, targetTotal);
                        if (actual < chunkLen) return written;
                    }
                }
                return written;
            }

            if (fileNode.ContentLength <= 0 || fileNode.ContentOffset < part.StartingOffset || fileNode.ContentOffset >= part.EndOffset)
                return 0;

            long partAvail = part.EndOffset - fileNode.ContentOffset;
            long contiguousTotal = Math.Min(Math.Min(fileNode.ContentLength, maxBytesToCopy), partAvail);
            long totalWritten = 0;
            long physCursor = fileNode.ContentOffset;

            while (totalWritten < contiguousTotal)
            {
                if (isCancelled != null && isCancelled())
                    throw new OperationCanceledException("File export was cancelled.");

                int chunkLen = (int)Math.Min(CopyStreamChunkBytes, contiguousTotal - totalWritten);
                byte[] chunk = RawDiskEngine.ReadBytes(disk, physCursor, chunkLen);
                int actual = Math.Min(chunkLen, chunk.Length);
                if (actual <= 0) break;

                destination.Write(chunk, 0, actual);
                totalWritten += actual;
                physCursor += actual;

                if (onProgress != null) onProgress(totalWritten, contiguousTotal);
                if (actual < chunkLen) break;
            }

            return totalWritten;
        }

        public static List<VirtualFsNode> SearchVolume(MountedReadOnlyVolume vol, string query)
        {
            var results = new List<VirtualFsNode>();
            if (vol == null || vol.RootNode == null || string.IsNullOrEmpty(query))
                return results;

            string needle = query.Trim();
            if (needle.Length == 0) return results;

            SearchRecursive(vol.RootNode, needle, results, 0);
            results.Sort(delegate(VirtualFsNode a, VirtualFsNode b)
            {
                if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
                return string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase);
            });
            return results;
        }

        private static void SearchRecursive(VirtualFsNode current, string needle, List<VirtualFsNode> results, int depth)
        {
            if (current == null || depth > 48) return;
            foreach (var child in current.Children)
            {
                if ((!string.IsNullOrEmpty(child.Name) && child.Name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(child.FullPath) && child.FullPath.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    results.Add(child);
                }
                if (child.IsDirectory)
                    SearchRecursive(child, needle, results, depth + 1);
            }
        }

        public static void ExportNodeToHost(
            DiskInfo disk, PartitionEntry part, VirtualFsNode node, string hostDestinationPath,
            out int filesCopied, out int foldersCreated, out long bytesCopied)
        {
            ExportNodeToHost(disk, part, node, hostDestinationPath, null, null, out filesCopied, out foldersCreated, out bytesCopied);
        }

        public static void ExportNodeToHost(
            DiskInfo disk,
            PartitionEntry part,
            VirtualFsNode node,
            string hostDestinationPath,
            Action<long, long, string> onProgress,
            Func<bool> isCancelled,
            out int filesCopied,
            out int foldersCreated,
            out long bytesCopied)
        {
            filesCopied = 0;
            foldersCreated = 0;
            bytesCopied = 0;

            if (disk == null) throw new ArgumentNullException("disk");
            if (part == null) throw new ArgumentNullException("part");
            if (node == null) throw new ArgumentNullException("node");
            if (string.IsNullOrEmpty(hostDestinationPath)) throw new ArgumentNullException("hostDestinationPath");

            long totalEstimatedBytes = ComputeEstimatedBytes(node, 0);

            if (!node.IsDirectory)
            {
                string safeName = SanitizeHostName(node.Name);
                string targetFile = Directory.Exists(hostDestinationPath)
                    ? Path.Combine(hostDestinationPath, safeName)
                    : hostDestinationPath;
                string parent = Path.GetDirectoryName(targetFile);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                    Directory.CreateDirectory(parent);

                long written = StreamNodeToHostFile(disk, part, node, targetFile, 0, totalEstimatedBytes, onProgress, isCancelled);
                filesCopied = 1;
                bytesCopied = written;
                return;
            }

            string rootFolderName = (node.FullPath == "/")
                ? SanitizeHostName(string.IsNullOrEmpty(part.Label) ? "VolumeRoot" : part.Label)
                : SanitizeHostName(node.Name);
            string destRoot = Path.Combine(hostDestinationPath, rootFolderName);
            ExportDirectoryRecursive(disk, part, node, destRoot, totalEstimatedBytes, onProgress, isCancelled, ref filesCopied, ref foldersCreated, ref bytesCopied, 0);
        }

        private static long ComputeEstimatedBytes(VirtualFsNode node, int depth)
        {
            if (node == null || depth > 48) return 0;
            if (!node.IsDirectory)
                return node.SizeBytes > 0 ? node.SizeBytes : Math.Max(0, node.ContentLength);

            long sum = 0;
            foreach (var child in node.Children)
                sum += ComputeEstimatedBytes(child, depth + 1);
            return sum;
        }

        private static long StreamNodeToHostFile(
            DiskInfo disk,
            PartitionEntry part,
            VirtualFsNode fileNode,
            string targetFile,
            long completedBeforeFile,
            long totalEstimatedBytes,
            Action<long, long, string> onProgress,
            Func<bool> isCancelled)
        {
            if (isCancelled != null && isCancelled())
                throw new OperationCanceledException("Export to host was cancelled.");

            if (onProgress != null)
                onProgress(completedBeforeFile, totalEstimatedBytes, fileNode.Name);

            bool completedCleanly = false;
            try
            {
                using (var fs = new FileStream(targetFile, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    long copied = CopyFileNodeToStream(disk, part, fileNode, fs, long.MaxValue, delegate(long doneInFile, long fileTotal)
                    {
                        if (onProgress != null)
                            onProgress(completedBeforeFile + doneInFile, Math.Max(totalEstimatedBytes, completedBeforeFile + fileTotal), fileNode.Name);
                    }, isCancelled);
                    fs.Flush();
                    completedCleanly = true;
                    return copied;
                }
            }
            finally
            {
                if (!completedCleanly && File.Exists(targetFile))
                {
                    try { File.Delete(targetFile); } catch { }
                }
            }
        }

        private static void ExportDirectoryRecursive(
            DiskInfo disk,
            PartitionEntry part,
            VirtualFsNode dirNode,
            string targetDir,
            long totalEstimatedBytes,
            Action<long, long, string> onProgress,
            Func<bool> isCancelled,
            ref int filesCopied,
            ref int foldersCreated,
            ref long bytesCopied,
            int depth)
        {
            if (dirNode == null || depth > 48) return;
            if (isCancelled != null && isCancelled())
                throw new OperationCanceledException("Export to host was cancelled.");

            Directory.CreateDirectory(targetDir);
            foldersCreated++;

            foreach (var child in dirNode.Children)
            {
                if (isCancelled != null && isCancelled())
                    throw new OperationCanceledException("Export to host was cancelled.");

                string safeChild = SanitizeHostName(child.Name);
                if (string.IsNullOrEmpty(safeChild) || safeChild == "." || safeChild == "..")
                    continue;

                if (child.IsDirectory)
                {
                    ExportDirectoryRecursive(disk, part, child, Path.Combine(targetDir, safeChild), totalEstimatedBytes, onProgress, isCancelled, ref filesCopied, ref foldersCreated, ref bytesCopied, depth + 1);
                }
                else
                {
                    long written = StreamNodeToHostFile(disk, part, child, Path.Combine(targetDir, safeChild), bytesCopied, totalEstimatedBytes, onProgress, isCancelled);
                    filesCopied++;
                    bytesCopied += written;
                }
            }
        }

        private static string SanitizeHostName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "unnamed";
            string cleaned = name.Trim().Replace("\r", string.Empty).Replace("\n", string.Empty);
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < invalid.Length; i++)
                cleaned = cleaned.Replace(invalid[i], '_');
            cleaned = cleaned.TrimEnd('.');
            return string.IsNullOrEmpty(cleaned) ? "unnamed" : cleaned;
        }

        // =========================================================================
        // 1. Ext2 / Ext3 / Ext4 Multi-Group, Sparse, Unwritten, Inline & Indirect Parser
        // =========================================================================

        private sealed class ExtSuperContext
        {
            public long BlockSize;
            public uint FirstDataBlock;
            public ulong TotalBlocks;
            public uint InodesPerGroup;
            public int InodeSize;
            public int DescSize;
            public bool Is64Bit;
            public long GdtStartOffset;
        }

        private static void ParseExtVolume(DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol)
        {
            byte[] sb = RawDiskEngine.ReadBytes(disk, part.StartingOffset + 1024, 1024);
            if (sb.Length < 1024 || BitConverter.ToUInt16(sb, 0x38) != 0xEF53)
                throw new InvalidOperationException("Valid ext2/3/4 superblock signature (0xEF53) not found.");

            uint sLogBlock = BitConverter.ToUInt32(sb, 0x18);
            long blockSize = 1024L << (int)Math.Min(6, sLogBlock);
            uint sFirstDataBlock = BitConverter.ToUInt32(sb, 0x14);
            ulong blocksLo = BitConverter.ToUInt32(sb, 0x04);
            ulong freeLo = BitConverter.ToUInt32(sb, 0x0C);
            uint inodesPerGroup = BitConverter.ToUInt32(sb, 0x28);
            uint revLevel = BitConverter.ToUInt32(sb, 0x4C);
            uint featIncompat = BitConverter.ToUInt32(sb, 0x60);
            bool is64Bit = (featIncompat & 0x80u) != 0;

            ulong blocksCount = is64Bit ? (((ulong)BitConverter.ToUInt32(sb, 0x150) << 32) | blocksLo) : blocksLo;
            ulong freeBlocks = is64Bit ? (((ulong)BitConverter.ToUInt32(sb, 0x158) << 32) | freeLo) : freeLo;
            int inodeSize = (revLevel >= 1) ? Math.Max(128, (int)BitConverter.ToUInt16(sb, 0x58)) : 128;
            ushort rawDescSize = BitConverter.ToUInt16(sb, 0xFE);
            int descSize = (is64Bit && rawDescSize >= 64) ? (int)rawDescSize : 32;

            if (inodesPerGroup == 0)
                throw new InvalidDataException("Ext superblock reports s_inodes_per_group == 0.");

            long gdtStartBlock = (blockSize == 1024L) ? 2L : 1L;
            if (sFirstDataBlock > 0 && blockSize == 1024L)
                gdtStartBlock = (long)sFirstDataBlock + 1L;

            var ctx = new ExtSuperContext
            {
                BlockSize = blockSize,
                FirstDataBlock = sFirstDataBlock,
                TotalBlocks = blocksCount,
                InodesPerGroup = inodesPerGroup,
                InodeSize = inodeSize,
                DescSize = descSize,
                Is64Bit = is64Bit,
                GdtStartOffset = part.StartingOffset + gdtStartBlock * blockSize
            };

            vol.BlockSize = blockSize;
            vol.TotalBlocks = (long)blocksCount;
            vol.FreeBlocks = (long)Math.Min(blocksCount, freeBlocks);
            vol.SuperblockSummary = string.Format(
                "{0} | BlockSize={1} B | Blocks={2:N0} (Free={3:N0}) | InodeSize={4} B | DescSize={5} B",
                FileSystemColors.GetDisplayName(part.FileSystem), blockSize, blocksCount, freeBlocks, inodeSize, descSize);

            var visited = new HashSet<uint>();
            var root = ReadExtDirectoryNode(disk, part, ctx, 2u, "/", "/", visited, 0);
            if (root == null)
                throw new InvalidDataException("Unable to read Ext root inode #2.");

            SortAndAssignPaths(root, "/");
            vol.RootNode = root;
        }

        private static byte[] ReadExtInodeBytes(DiskInfo disk, PartitionEntry part, ExtSuperContext ctx, uint inodeNum)
        {
            if (inodeNum == 0 || ctx.InodesPerGroup == 0)
                return new byte[0];

            uint group = (inodeNum - 1u) / ctx.InodesPerGroup;
            uint indexInGroup = (inodeNum - 1u) % ctx.InodesPerGroup;

            long gdOff = ctx.GdtStartOffset + (long)group * ctx.DescSize;
            if (gdOff < part.StartingOffset || gdOff + ctx.DescSize > part.EndOffset)
                return new byte[0];

            byte[] gd = RawDiskEngine.ReadBytes(disk, gdOff, ctx.DescSize);
            if (gd.Length < 32)
                return new byte[0];

            ulong inodeTableBlock = BitConverter.ToUInt32(gd, 8);
            if (ctx.Is64Bit && ctx.DescSize >= 64 && gd.Length >= 44)
                inodeTableBlock |= ((ulong)BitConverter.ToUInt32(gd, 40) << 32);

            if (inodeTableBlock == 0 || (ctx.TotalBlocks > 0 && inodeTableBlock >= ctx.TotalBlocks))
                return new byte[0];

            long inodeOff = part.StartingOffset + (long)(inodeTableBlock * (ulong)ctx.BlockSize) + (long)indexInGroup * ctx.InodeSize;
            if (inodeOff < part.StartingOffset || inodeOff + ctx.InodeSize > part.EndOffset)
                return new byte[0];

            return RawDiskEngine.ReadBytes(disk, inodeOff, ctx.InodeSize);
        }

        private static VirtualFsNode ReadExtDirectoryNode(
            DiskInfo disk, PartitionEntry part, ExtSuperContext ctx,
            uint inodeNum, string name, string fullPath, HashSet<uint> visited, int depth)
        {
            if (depth > 32 || !visited.Add(inodeNum))
                return null;

            byte[] inode = ReadExtInodeBytes(disk, part, ctx, inodeNum);
            if (inode.Length < 128) return null;

            ushort mode = BitConverter.ToUInt16(inode, 0x00);
            uint mtime = BitConverter.ToUInt32(inode, 0x10);
            bool isDir = (mode & 0xF000) == 0x4000;
            if (!isDir)
                return BuildExtFileNode(disk, part, ctx, inode, inodeNum, name, fullPath);

            long dirSize = BitConverter.ToUInt32(inode, 0x04);
            var node = new VirtualFsNode
            {
                Name = name,
                FullPath = fullPath,
                IsDirectory = true,
                SizeBytes = dirSize,
                InodeOrObjectId = inodeNum,
                PermissionsString = FormatUnixMode(mode),
                ModifiedUtc = FromUnixSeconds(mtime)
            };

            uint flags = BitConverter.ToUInt32(inode, 0x20);
            if ((flags & 0x10000000u) != 0) // EXT4_INLINE_DATA_FL directory
            {
                byte[] inlineDir = ExtractExt4InlineData(inode, dirSize);
                if (inlineDir != null && inlineDir.Length >= 8)
                {
                    ParseExt4InlineDirEntries(disk, part, ctx, node, fullPath, inlineDir, visited, depth);
                }
                return node;
            }

            var dirExtents = ResolveExtExtents(disk, part, ctx.BlockSize, inode, dirSize);
            long dirBytesRead = 0;
            const long MaxDirScanBytes = 8L * 1048576L;

            for (int ex = 0; ex < dirExtents.Count && dirBytesRead < MaxDirScanBytes; ex++)
            {
                long extOff = dirExtents[ex].Key;
                long extLen = dirExtents[ex].Value;
                if (extOff < part.StartingOffset || extLen <= 0) continue;

                long cursor = extOff;
                long endOff = Math.Min(part.EndOffset, extOff + extLen);

                while (cursor < endOff && dirBytesRead < MaxDirScanBytes)
                {
                    int blkLen = (int)Math.Min(ctx.BlockSize, endOff - cursor);
                    if (blkLen < 12) break;
                    byte[] dirBlock = RawDiskEngine.ReadBytes(disk, cursor, blkLen);
                    dirBytesRead += blkLen;
                    cursor += blkLen;

                    ParseExtDirBlockEntries(disk, part, ctx, node, fullPath, dirBlock, 0, dirBlock.Length, visited, depth);
                }
            }

            return node;
        }

        private static void ParseExt4InlineDirEntries(
            DiskInfo disk, PartitionEntry part, ExtSuperContext ctx,
            VirtualFsNode parentNode, string fullPath, byte[] inlineBuf, HashSet<uint> visited, int depth)
        {
            // In ext4 inline directories, bytes [0..3] are parent ino, followed by standard dir_entry_2 records at offset 4
            if (inlineBuf.Length > 4)
                ParseExtDirBlockEntries(disk, part, ctx, parentNode, fullPath, inlineBuf, 4, inlineBuf.Length, visited, depth);
        }

        private static void ParseExtDirBlockEntries(
            DiskInfo disk, PartitionEntry part, ExtSuperContext ctx,
            VirtualFsNode node, string fullPath, byte[] dirBlock, int startPos, int endPos,
            HashSet<uint> visited, int depth)
        {
            int pos = startPos;
            while (pos + 8 <= endPos)
            {
                uint childInode = BitConverter.ToUInt32(dirBlock, pos + 0);
                ushort recLen = BitConverter.ToUInt16(dirBlock, pos + 4);
                byte nameLen = dirBlock[pos + 6];
                byte fileType = dirBlock[pos + 7];
                if (recLen < 8 || pos + recLen > endPos) break;

                // Skip EXT4_FT_DIR_CSUM (0xDE) metadata_csum directory tail entry
                if (fileType == 0xDE)
                {
                    pos += recLen;
                    continue;
                }

                if (childInode != 0 && nameLen > 0 && pos + 8 + nameLen <= endPos)
                {
                    string childName = Encoding.UTF8.GetString(dirBlock, pos + 8, nameLen);
                    if (childName != "." && childName != "..")
                    {
                        string childPath = fullPath == "/" ? "/" + childName : fullPath + "/" + childName;
                        byte[] childInodeBytes = ReadExtInodeBytes(disk, part, ctx, childInode);
                        if (childInodeBytes.Length >= 128)
                        {
                            bool childIsDir = (BitConverter.ToUInt16(childInodeBytes, 0) & 0xF000) == 0x4000;
                            if (childIsDir)
                            {
                                var sub = ReadExtDirectoryNode(disk, part, ctx, childInode, childName, childPath, visited, depth + 1);
                                if (sub != null) node.Children.Add(sub);
                            }
                            else
                            {
                                var fileNode = BuildExtFileNode(disk, part, ctx, childInodeBytes, childInode, childName, childPath);
                                if (fileNode != null) node.Children.Add(fileNode);
                            }
                        }
                    }
                }
                pos += recLen;
            }
        }

        private static byte[] ExtractExt4InlineData(byte[] inode, long fullSize)
        {
            if (fullSize <= 0) return new byte[0];
            int inlineCap = (int)Math.Min(fullSize, 256L);
            using (var ms = new MemoryStream(inlineCap))
            {
                int firstChunk = (int)Math.Min(fullSize, 60L);
                if (inode.Length >= 0x28 + firstChunk)
                    ms.Write(inode, 0x28, firstChunk);

                if (fullSize > 60L && inode.Length > 132)
                {
                    ushort extraIsize = BitConverter.ToUInt16(inode, 128);
                    int xattrBase = 128 + extraIsize;
                    if (xattrBase + 4 <= inode.Length && BitConverter.ToUInt32(inode, xattrBase) == 0xEA020000u)
                    {
                        int entryAreaStart = xattrBase + 4;
                        int cur = entryAreaStart;
                        while (cur + 16 <= inode.Length)
                        {
                            byte eNameLen = inode[cur];
                            byte eNameIndex = inode[cur + 1];
                            ushort eValOff = BitConverter.ToUInt16(inode, cur + 2);
                            uint eValSize = BitConverter.ToUInt32(inode, cur + 8);
                            if (eNameLen == 0 && eNameIndex == 0 && eValOff == 0 && eValSize == 0)
                                break;
                            if (cur + 16 + eNameLen > inode.Length) break;

                            string eName = Encoding.ASCII.GetString(inode, cur + 16, eNameLen);
                            // EXT4_XATTR_INDEX_SYSTEM == 7, name == "data"
                            if (eNameIndex == 7 && eName == "data" && eValSize > 0)
                            {
                                int absValOff = entryAreaStart + eValOff;
                                int remNeed = (int)Math.Min(fullSize - ms.Length, (long)eValSize);
                                if (absValOff >= entryAreaStart && absValOff + remNeed <= inode.Length && remNeed > 0)
                                    ms.Write(inode, absValOff, remNeed);
                                break;
                            }
                            cur += (16 + eNameLen + 3) & ~3;
                        }
                    }
                }
                return ms.ToArray();
            }
        }

        private static VirtualFsNode BuildExtFileNode(
            DiskInfo disk, PartitionEntry part, ExtSuperContext ctx,
            byte[] inode, uint inodeNum, string name, string fullPath)
        {
            ushort mode = BitConverter.ToUInt16(inode, 0x00);
            uint sizeLo = BitConverter.ToUInt32(inode, 0x04);
            bool isRegFile = (mode & 0xF000) == 0x8000;
            bool isSymlink = (mode & 0xF000) == 0xA000;
            uint sizeHi = (inode.Length >= 0x70 && isRegFile) ? BitConverter.ToUInt32(inode, 0x6C) : 0u;
            long fullSize = ((long)sizeHi << 32) | sizeLo;
            uint mtime = BitConverter.ToUInt32(inode, 0x10);
            uint flags = BitConverter.ToUInt32(inode, 0x20);
            uint blocksLo = BitConverter.ToUInt32(inode, 0x1C);

            string perm = isSymlink ? ("l" + FormatUnixMode(mode).Substring(1)) : FormatUnixMode(mode);

            // 1. EXT4_INLINE_DATA_FL (0x10000000)
            if ((flags & 0x10000000u) != 0)
            {
                byte[] inl = ExtractExt4InlineData(inode, fullSize);
                return new VirtualFsNode
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = false,
                    SizeBytes = inl.Length,
                    InodeOrObjectId = inodeNum,
                    PermissionsString = perm,
                    ModifiedUtc = FromUnixSeconds(mtime),
                    InlineContent = inl
                };
            }

            // 2. Fast symlink stored directly inside i_block[0..14] (<= 60 bytes, no data blocks)
            if (isSymlink && fullSize > 0 && fullSize <= 60 && blocksLo == 0 && BitConverter.ToUInt16(inode, 0x28) != 0xF30A)
            {
                byte[] sym = new byte[(int)fullSize];
                Array.Copy(inode, 0x28, sym, 0, (int)fullSize);
                return new VirtualFsNode
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = false,
                    SizeBytes = fullSize,
                    InodeOrObjectId = inodeNum,
                    PermissionsString = perm,
                    ModifiedUtc = FromUnixSeconds(mtime),
                    InlineContent = sym
                };
            }

            var extents = ResolveExtExtents(disk, part, ctx.BlockSize, inode, fullSize);
            return new VirtualFsNode
            {
                Name = name,
                FullPath = fullPath,
                IsDirectory = false,
                SizeBytes = fullSize,
                InodeOrObjectId = inodeNum,
                PermissionsString = perm,
                ModifiedUtc = FromUnixSeconds(mtime),
                ContentOffset = (extents.Count > 0 && extents[0].Key >= 0) ? extents[0].Key : 0,
                ContentLength = fullSize,
                ContentExtents = extents.Count > 0 ? extents : null,
                InlineContent = fullSize == 0 ? new byte[0] : null
            };
        }

        private static List<KeyValuePair<long, long>> ResolveExtExtents(DiskInfo disk, PartitionEntry part, long blockSize, byte[] inode, long logicalFileSize)
        {
            var result = new List<KeyValuePair<long, long>>();
            if (inode == null || inode.Length < 100 || blockSize <= 0 || logicalFileSize <= 0) return result;

            uint flags = BitConverter.ToUInt32(inode, 0x20);
            ushort magic = BitConverter.ToUInt16(inode, 0x28);
            bool usesExtents = (flags & 0x80000u) != 0 || magic == 0xF30A;
            long totalLogicalBlocks = (logicalFileSize + blockSize - 1L) / blockSize;

            if (usesExtents && magic == 0xF30A)
            {
                long logicalBlockCursor = 0;
                ParseExt4ExtentNode(disk, part, blockSize, inode, 0x28, Math.Min(inode.Length, 0x64), result, ref logicalBlockCursor, 0);
                if (logicalBlockCursor < totalLogicalBlocks)
                {
                    result.Add(new KeyValuePair<long, long>(-1L, (totalLogicalBlocks - logicalBlockCursor) * blockSize));
                }
                return CoalesceExtents(result);
            }

            // Legacy block map: direct [0..11], single indirect [12], double indirect [13], triple indirect [14]
            long blocksRemaining = totalLogicalBlocks;
            for (int i = 0; i < 12 && blocksRemaining > 0 && 0x28 + (i + 1) * 4 <= inode.Length; i++)
            {
                uint blk = BitConverter.ToUInt32(inode, 0x28 + i * 4);
                AppendLegacyExtBlock(part, blockSize, blk, result);
                blocksRemaining--;
            }

            if (blocksRemaining > 0 && 0x28 + 13 * 4 <= inode.Length)
                ReadExtIndirectLevel(disk, part, blockSize, BitConverter.ToUInt32(inode, 0x28 + 12 * 4), 1, ref blocksRemaining, result);

            if (blocksRemaining > 0 && 0x28 + 14 * 4 <= inode.Length)
                ReadExtIndirectLevel(disk, part, blockSize, BitConverter.ToUInt32(inode, 0x28 + 13 * 4), 2, ref blocksRemaining, result);

            if (blocksRemaining > 0 && 0x28 + 15 * 4 <= inode.Length)
                ReadExtIndirectLevel(disk, part, blockSize, BitConverter.ToUInt32(inode, 0x28 + 14 * 4), 3, ref blocksRemaining, result);

            return CoalesceExtents(result);
        }

        private static void AppendLegacyExtBlock(PartitionEntry part, long blockSize, uint blk, List<KeyValuePair<long, long>> result)
        {
            if (blk == 0)
            {
                result.Add(new KeyValuePair<long, long>(-1L, blockSize));
                return;
            }
            long extOff = part.StartingOffset + (long)blk * blockSize;
            if (extOff >= part.StartingOffset && extOff < part.EndOffset)
                result.Add(new KeyValuePair<long, long>(extOff, Math.Min(blockSize, part.EndOffset - extOff)));
        }

        private static void ReadExtIndirectLevel(
            DiskInfo disk, PartitionEntry part, long blockSize, uint ptrBlock, int level,
            ref long blocksRemaining, List<KeyValuePair<long, long>> result)
        {
            if (blocksRemaining <= 0 || level < 1 || level > 3) return;
            long ptrsPerBlock = blockSize / 4L;

            if (ptrBlock == 0)
            {
                long spanBlocks = ptrsPerBlock;
                if (level == 2) spanBlocks = ptrsPerBlock * ptrsPerBlock;
                else if (level == 3) spanBlocks = ptrsPerBlock * ptrsPerBlock * ptrsPerBlock;

                long holeBlocks = Math.Min(blocksRemaining, spanBlocks);
                result.Add(new KeyValuePair<long, long>(-1L, holeBlocks * blockSize));
                blocksRemaining -= holeBlocks;
                return;
            }

            long indOff = part.StartingOffset + (long)ptrBlock * blockSize;
            if (indOff < part.StartingOffset || indOff + blockSize > part.EndOffset)
                return;

            byte[] buf = RawDiskEngine.ReadBytes(disk, indOff, (int)blockSize);
            for (int p = 0; p + 4 <= buf.Length && blocksRemaining > 0; p += 4)
            {
                uint childBlk = BitConverter.ToUInt32(buf, p);
                if (level == 1)
                {
                    AppendLegacyExtBlock(part, blockSize, childBlk, result);
                    blocksRemaining--;
                }
                else
                {
                    ReadExtIndirectLevel(disk, part, blockSize, childBlk, level - 1, ref blocksRemaining, result);
                }
            }
        }

        private static void ParseExt4ExtentNode(
            DiskInfo disk, PartitionEntry part, long blockSize,
            byte[] buf, int offset, int maxLen,
            List<KeyValuePair<long, long>> result, ref long logicalBlockCursor, int depth)
        {
            if (depth > 5 || offset + 12 > maxLen) return;
            if (BitConverter.ToUInt16(buf, offset) != 0xF30A) return;

            ushort entries = BitConverter.ToUInt16(buf, offset + 2);
            ushort ehDepth = BitConverter.ToUInt16(buf, offset + 6);
            int maxEntries = Math.Min((int)entries, (maxLen - offset - 12) / 12);

            for (int i = 0; i < maxEntries; i++)
            {
                int rec = offset + 12 + i * 12;
                if (ehDepth == 0)
                {
                    uint eeBlock = BitConverter.ToUInt32(buf, rec + 0);
                    ushort rawLen = BitConverter.ToUInt16(buf, rec + 4);
                    bool isUnwritten = rawLen > 32768;
                    uint extBlocks = isUnwritten ? (uint)(rawLen - 32768) : rawLen;
                    ushort startHi = BitConverter.ToUInt16(buf, rec + 6);
                    uint startLo = BitConverter.ToUInt32(buf, rec + 8);
                    long physBlock = ((long)startHi << 32) | startLo;
                    if (extBlocks == 0) continue;

                    if ((long)eeBlock > logicalBlockCursor)
                    {
                        long holeBlocks = (long)eeBlock - logicalBlockCursor;
                        result.Add(new KeyValuePair<long, long>(-1L, holeBlocks * blockSize));
                        logicalBlockCursor = eeBlock;
                    }

                    long extBytes = (long)extBlocks * blockSize;
                    if (isUnwritten || physBlock <= 0)
                    {
                        // Uninitialized fallocate extent: MUST return zeros, never stale unallocated disk data!
                        result.Add(new KeyValuePair<long, long>(-1L, extBytes));
                    }
                    else
                    {
                        long extOff = part.StartingOffset + physBlock * blockSize;
                        if (extOff >= part.StartingOffset && extOff < part.EndOffset)
                            result.Add(new KeyValuePair<long, long>(extOff, Math.Min(extBytes, part.EndOffset - extOff)));
                    }
                    logicalBlockCursor = (long)eeBlock + extBlocks;
                }
                else
                {
                    uint leafLo = BitConverter.ToUInt32(buf, rec + 4);
                    ushort leafHi = BitConverter.ToUInt16(buf, rec + 8);
                    long childBlock = ((long)leafHi << 32) | leafLo;
                    if (childBlock <= 0) continue;

                    long childOff = part.StartingOffset + childBlock * blockSize;
                    if (childOff < part.StartingOffset || childOff + 12 > part.EndOffset) continue;

                    byte[] childBuf = RawDiskEngine.ReadBytes(disk, childOff, (int)Math.Min(blockSize, part.EndOffset - childOff));
                    ParseExt4ExtentNode(disk, part, blockSize, childBuf, 0, childBuf.Length, result, ref logicalBlockCursor, depth + 1);
                }
            }
        }

        private static List<KeyValuePair<long, long>> CoalesceExtents(List<KeyValuePair<long, long>> raw)
        {
            if (raw == null || raw.Count <= 1) return raw;
            var merged = new List<KeyValuePair<long, long>>(raw.Count);
            KeyValuePair<long, long> cur = raw[0];
            for (int i = 1; i < raw.Count; i++)
            {
                if ((cur.Key == -1L && raw[i].Key == -1L) || (cur.Key >= 0 && cur.Key + cur.Value == raw[i].Key))
                    cur = new KeyValuePair<long, long>(cur.Key, cur.Value + raw[i].Value);
                else
                {
                    merged.Add(cur);
                    cur = raw[i];
                }
            }
            merged.Add(cur);
            return merged;
        }

        // =========================================================================
        // 2. Apple HFS+ / HFSX (with decmpfs Zlib/LZVN/LZFSE) & Classic HFS ("BD")
        // =========================================================================

        private struct HfsExtent
        {
            public uint StartBlock;
            public uint BlockCount;
        }

        private sealed class HfsCatalogItem
        {
            public uint CnId;
            public uint ParentId;
            public string Name;
            public bool IsDir;
            public ulong SizeBytes;
            public ushort Mode;
            public uint BsdFlags;
            public DateTime ModifiedUtc;
            public ulong RsrcLogicalSize;
            public List<HfsExtent> RsrcExtents;
            public List<KeyValuePair<long, long>> Extents = new List<KeyValuePair<long, long>>();
        }

        private struct HfsOverflowRecord
        {
            public uint StartBlock;
            public HfsExtent[] Extents;
        }

        private static void ParseHfsPlusVolume(DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol)
        {
            int headerReadLen = (int)Math.Min(131072L, part.PartitionLength);
            byte[] header = RawDiskEngine.ReadBytes(disk, part.StartingOffset, headerReadLen);
            if (header.Length < 1536)
                throw new InvalidOperationException("Partition too small or unreadable for HFS+ volume header.");

            long embedBase = 0;
            byte[] vh = null;

            if (MatchesAscii(header, 0x400, "H+") || MatchesAscii(header, 0x400, "HX"))
            {
                vh = new byte[Math.Min(512, header.Length - 0x400)];
                Array.Copy(header, 0x400, vh, 0, vh.Length);
            }
            else if (MatchesAscii(header, 0x400, "BD") &&
                     (MatchesAscii(header, 0x47C, "H+") || MatchesAscii(header, 0x47C, "HX")))
            {
                uint alBlkSize = ReadBE32(header, 0x414);
                ushort alBlSt = ReadBE16(header, 0x41C);
                ushort embedStart = ReadBE16(header, 0x47E);
                if (alBlkSize > 0)
                {
                    embedBase = (long)alBlSt * 512L + (long)embedStart * alBlkSize;
                    vh = RawDiskEngine.ReadBytes(disk, part.StartingOffset + embedBase + 0x400, 512);
                }
            }

            if (vh == null || vh.Length < 512 || (!MatchesAscii(vh, 0, "H+") && !MatchesAscii(vh, 0, "HX")))
                throw new InvalidDataException("Valid HFS+/HFSX Volume Header ('H+'/'HX') not found.");

            bool isHfsx = MatchesAscii(vh, 0, "HX");
            uint blockSize = ReadBE32(vh, 40);
            if (blockSize < 512) blockSize = 4096;
            uint totalBlocks = ReadBE32(vh, 44);
            uint freeBlocks = ReadBE32(vh, 48);

            vol.BlockSize = blockSize;
            vol.TotalBlocks = totalBlocks;
            vol.FreeBlocks = freeBlocks;

            ulong extLogicalSize = ReadBE64(vh, 192);
            var extExtents = ParseHfsExtents(vh, 208);

            ulong catLogicalSize = ReadBE64(vh, 272);
            var catExtents = ParseHfsExtents(vh, 288);

            ulong attrLogicalSize = ReadBE64(vh, 352);
            var attrExtents = ParseHfsExtents(vh, 368);

            if (!TryParseHfsPlusCatalogBTree(
                disk, part, vol, embedBase, blockSize,
                catLogicalSize, catExtents,
                extLogicalSize, extExtents,
                attrLogicalSize, attrExtents,
                isHfsx))
            {
                throw new InvalidDataException("HFS+ Catalog B-Tree could not be parsed.");
            }
        }

        private static HfsExtent[] ParseHfsExtents(byte[] buf, int offset)
        {
            var extents = new HfsExtent[8];
            for (int i = 0; i < 8; i++)
            {
                int pos = offset + i * 8;
                if (pos + 8 > buf.Length) break;
                extents[i] = new HfsExtent
                {
                    StartBlock = ReadBE32(buf, pos),
                    BlockCount = ReadBE32(buf, pos + 4)
                };
            }
            return extents;
        }

        private static byte[] ReadHfsForkBytes(
            DiskInfo disk, long partStart, long partEnd, long embedBase, uint blockSize,
            IList<HfsExtent> extents, long forkOffset, int length)
        {
            if (length <= 0 || forkOffset < 0 || extents == null) return new byte[0];

            byte[] output = new byte[length];
            int copied = 0;
            long logicalCursor = forkOffset;
            long extLogicalStart = 0;

            for (int i = 0; i < extents.Count && copied < length; i++)
            {
                if (extents[i].BlockCount == 0) break;
                long extByteLen = (long)extents[i].BlockCount * blockSize;
                long extLogicalEnd = extLogicalStart + extByteLen;

                if (logicalCursor >= extLogicalStart && logicalCursor < extLogicalEnd)
                {
                    long inExtOffset = logicalCursor - extLogicalStart;
                    long physOffset = partStart + embedBase + (long)extents[i].StartBlock * blockSize + inExtOffset;
                    long availInExt = extByteLen - inExtOffset;
                    long availInPart = partEnd - physOffset;
                    int toRead = (int)Math.Min(length - copied, Math.Min(availInExt, availInPart));
                    if (toRead <= 0) break;

                    byte[] chunk = RawDiskEngine.ReadBytes(disk, physOffset, toRead);
                    int actual = Math.Min(toRead, chunk.Length);
                    if (actual <= 0) break;

                    Array.Copy(chunk, 0, output, copied, actual);
                    copied += actual;
                    logicalCursor += actual;
                    if (actual < toRead) break;
                }

                extLogicalStart = extLogicalEnd;
            }

            if (copied == length) return output;
            byte[] trimmed = new byte[copied];
            Array.Copy(output, trimmed, copied);
            return trimmed;
        }

        private static void ParseHfsExtentsOverflowBTree(
            DiskInfo disk, PartitionEntry part, long embedBase,
            uint blockSize, ulong extLogicalSize, HfsExtent[] extExtents,
            out Dictionary<uint, List<HfsOverflowRecord>> dataOverflow,
            out Dictionary<uint, List<HfsOverflowRecord>> rsrcOverflow)
        {
            dataOverflow = new Dictionary<uint, List<HfsOverflowRecord>>();
            rsrcOverflow = new Dictionary<uint, List<HfsOverflowRecord>>();
            if (extLogicalSize < 512 || extExtents == null || extExtents.Length == 0 || extExtents[0].BlockCount == 0)
                return;

            byte[] node0 = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, embedBase, blockSize, extExtents, 0, 512);
            if (node0.Length < 44 || (sbyte)node0[8] != 1)
                return;

            uint leafRecords = ReadBE32(node0, 20);
            uint firstLeafNode = ReadBE32(node0, 24);
            ushort nodeSize = ReadBE16(node0, 32);
            if (leafRecords == 0 || firstLeafNode == 0 || nodeSize < 512 || (nodeSize & (nodeSize - 1)) != 0)
                return;

            var visited = new HashSet<uint>();
            uint curNode = firstLeafNode;
            int nodesWalked = 0;

            while (curNode != 0 && nodesWalked < 4096)
            {
                if (!visited.Add(curNode)) break;
                long nodeOffset = (long)curNode * nodeSize;
                if ((ulong)nodeOffset + nodeSize > extLogicalSize) break;

                byte[] nodeBuf = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, embedBase, blockSize, extExtents, nodeOffset, nodeSize);
                if (nodeBuf.Length < 14) break;

                uint fLink = ReadBE32(nodeBuf, 0);
                sbyte kind = (sbyte)nodeBuf[8];
                ushort numRecords = ReadBE16(nodeBuf, 10);
                nodesWalked++;

                if (kind == -1)
                {
                    int offTableStart = nodeSize - 2 * (numRecords + 1);
                    for (int r = 0; r < numRecords; r++)
                    {
                        int offPos = nodeSize - 2 * (r + 1);
                        if (offPos < 14 || offPos + 2 > nodeBuf.Length) break;

                        int recOff = ReadBE16(nodeBuf, offPos);
                        if (recOff < 14 || recOff + 12 > nodeBuf.Length || (offTableStart > 14 && recOff >= offTableStart + 2))
                            continue;

                        ushort keyLen = ReadBE16(nodeBuf, recOff);
                        if (keyLen < 10 || recOff + 2 + keyLen > nodeBuf.Length) continue;

                        byte forkType = nodeBuf[recOff + 2];
                        uint fileId = ReadBE32(nodeBuf, recOff + 4);
                        uint startBlock = ReadBE32(nodeBuf, recOff + 8);

                        int dataOff = recOff + 2 + keyLen;
                        if ((dataOff & 1) != 0) dataOff++;
                        if (dataOff + 64 > nodeBuf.Length) continue;

                        var targetMap = (forkType == 0xFF) ? rsrcOverflow : (forkType == 0 ? dataOverflow : null);
                        if (targetMap == null) continue;

                        List<HfsOverflowRecord> recList;
                        if (!targetMap.TryGetValue(fileId, out recList))
                        {
                            recList = new List<HfsOverflowRecord>();
                            targetMap[fileId] = recList;
                        }
                        recList.Add(new HfsOverflowRecord
                        {
                            StartBlock = startBlock,
                            Extents = ParseHfsExtents(nodeBuf, dataOff)
                        });
                    }
                }
                curNode = fLink;
            }
        }

        private static List<HfsExtent> CombineHfsDataExtents(
            HfsExtent[] inlineExtents, uint fileId, Dictionary<uint, List<HfsOverflowRecord>> overflowMap)
        {
            var combined = new List<HfsExtent>();
            ulong coveredBlocks = 0;

            if (inlineExtents != null)
            {
                for (int i = 0; i < inlineExtents.Length; i++)
                {
                    if (inlineExtents[i].BlockCount == 0) break;
                    combined.Add(inlineExtents[i]);
                    coveredBlocks += inlineExtents[i].BlockCount;
                }
            }

            List<HfsOverflowRecord> overflowRecs;
            if (overflowMap != null && overflowMap.TryGetValue(fileId, out overflowRecs) && overflowRecs.Count > 0)
            {
                overflowRecs.Sort(delegate(HfsOverflowRecord a, HfsOverflowRecord b) { return a.StartBlock.CompareTo(b.StartBlock); });
                for (int r = 0; r < overflowRecs.Count; r++)
                {
                    var rec = overflowRecs[r];
                    if ((ulong)rec.StartBlock < coveredBlocks) continue;
                    ulong cursor = rec.StartBlock;
                    for (int e = 0; e < rec.Extents.Length; e++)
                    {
                        if (rec.Extents[e].BlockCount == 0) break;
                        combined.Add(rec.Extents[e]);
                        cursor += rec.Extents[e].BlockCount;
                    }
                    coveredBlocks = cursor;
                }
            }
            return combined;
        }

        private static Dictionary<uint, byte[]> ParseHfsAttributesDecmpfs(
            DiskInfo disk, PartitionEntry part, long embedBase,
            uint blockSize, ulong attrLogicalSize, IList<HfsExtent> attrExtents)
        {
            var decmpfsByFileId = new Dictionary<uint, byte[]>();
            if (attrLogicalSize < 512 || attrExtents == null || attrExtents.Count == 0 || attrExtents[0].BlockCount == 0)
                return decmpfsByFileId;

            byte[] node0 = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, embedBase, blockSize, attrExtents, 0, 512);
            if (node0.Length < 44 || (sbyte)node0[8] != 1)
                return decmpfsByFileId;

            uint firstLeafNode = ReadBE32(node0, 24);
            ushort nodeSize = ReadBE16(node0, 32);
            if (firstLeafNode == 0 || nodeSize < 512 || (nodeSize & (nodeSize - 1)) != 0)
                return decmpfsByFileId;

            var visited = new HashSet<uint>();
            uint curNode = firstLeafNode;
            int walked = 0;

            while (curNode != 0 && walked < 4096)
            {
                if (!visited.Add(curNode)) break;
                long nodeOffset = (long)curNode * nodeSize;
                if ((ulong)nodeOffset + nodeSize > attrLogicalSize) break;

                byte[] nodeBuf = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, embedBase, blockSize, attrExtents, nodeOffset, nodeSize);
                if (nodeBuf.Length < 14) break;

                uint fLink = ReadBE32(nodeBuf, 0);
                sbyte kind = (sbyte)nodeBuf[8];
                ushort numRecords = ReadBE16(nodeBuf, 10);
                walked++;

                if (kind == -1)
                {
                    for (int r = 0; r < numRecords; r++)
                    {
                        int offPos = nodeSize - 2 * (r + 1);
                        if (offPos < 14 || offPos + 2 > nodeBuf.Length) break;
                        int recOff = ReadBE16(nodeBuf, offPos);
                        if (recOff < 14 || recOff + 14 > nodeBuf.Length) continue;

                        ushort keyLen = ReadBE16(nodeBuf, recOff);
                        if (keyLen < 12 || recOff + 2 + keyLen > nodeBuf.Length) continue;

                        uint fileId = ReadBE32(nodeBuf, recOff + 4);
                        ushort attrNameLen = ReadBE16(nodeBuf, recOff + 12);
                        if (recOff + 14 + attrNameLen * 2 > nodeBuf.Length) continue;
                        string attrName = Encoding.BigEndianUnicode.GetString(nodeBuf, recOff + 14, attrNameLen * 2);
                        if (attrName != "com.apple.decmpfs") continue;

                        int valOff = recOff + 2 + keyLen;
                        if ((valOff & 1) != 0) valOff++;
                        if (valOff + 16 > nodeBuf.Length) continue;

                        uint recType = ReadBE32(nodeBuf, valOff);
                        if (recType == 0x10u) // kHFSPlusAttrInlineData
                        {
                            uint attrDataLen = ReadBE32(nodeBuf, valOff + 12);
                            if (attrDataLen >= 16 && valOff + 16 + attrDataLen <= nodeBuf.Length)
                            {
                                byte[] raw = new byte[attrDataLen];
                                Array.Copy(nodeBuf, valOff + 16, raw, 0, (int)attrDataLen);
                                decmpfsByFileId[fileId] = raw;
                            }
                        }
                    }
                }
                curNode = fLink;
            }

            return decmpfsByFileId;
        }

        private static bool TryParseHfsPlusCatalogBTree(
            DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol, long embedBase,
            uint blockSize, ulong catLogicalSize, HfsExtent[] catInlineExtents,
            ulong extLogicalSize, HfsExtent[] extExtents,
            ulong attrLogicalSize, HfsExtent[] attrInlineExtents,
            bool isHfsx)
        {
            Dictionary<uint, List<HfsOverflowRecord>> dataOverflow;
            Dictionary<uint, List<HfsOverflowRecord>> rsrcOverflow;
            ParseHfsExtentsOverflowBTree(disk, part, embedBase, blockSize, extLogicalSize, extExtents, out dataOverflow, out rsrcOverflow);

            var catExtents = CombineHfsDataExtents(catInlineExtents, 4u, dataOverflow);
            var attrExtents = CombineHfsDataExtents(attrInlineExtents, 8u, dataOverflow);
            var decmpfsAttrs = ParseHfsAttributesDecmpfs(disk, part, embedBase, blockSize, attrLogicalSize, attrExtents);

            byte[] node0 = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, embedBase, blockSize, catExtents, 0, 512);
            if (node0.Length < 44 || (sbyte)node0[8] != 1) return false;

            uint firstLeafNode = ReadBE32(node0, 24);
            ushort nodeSize = ReadBE16(node0, 32);
            if (nodeSize < 512 || (nodeSize & (nodeSize - 1)) != 0 || firstLeafNode == 0)
                return false;

            var items = new List<HfsCatalogItem>();
            var visitedNodes = new HashSet<uint>();
            uint curNode = firstLeafNode;
            int nodesWalked = 0;
            string rootVolumeName = null;

            while (curNode != 0 && nodesWalked < 4096 && items.Count < 65536)
            {
                if (!visitedNodes.Add(curNode)) break;
                long nodeOffset = (long)curNode * nodeSize;
                if ((ulong)nodeOffset + nodeSize > catLogicalSize) break;

                byte[] nodeBuf = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, embedBase, blockSize, catExtents, nodeOffset, nodeSize);
                if (nodeBuf.Length < 14) break;

                uint fLink = ReadBE32(nodeBuf, 0);
                sbyte kind = (sbyte)nodeBuf[8];
                ushort numRecords = ReadBE16(nodeBuf, 10);
                nodesWalked++;

                if (kind == -1)
                {
                    int offTableStart = nodeSize - 2 * (numRecords + 1);
                    for (int r = 0; r < numRecords; r++)
                    {
                        int offPos = nodeSize - 2 * (r + 1);
                        if (offPos < 14 || offPos + 2 > nodeBuf.Length) break;

                        int recOff = ReadBE16(nodeBuf, offPos);
                        if (recOff < 14 || recOff + 10 > nodeBuf.Length || (offTableStart > 14 && recOff >= offTableStart + 2))
                            continue;

                        ushort keyLen = ReadBE16(nodeBuf, recOff);
                        if (keyLen < 6 || recOff + 2 + keyLen > nodeBuf.Length) continue;

                        uint parentId = ReadBE32(nodeBuf, recOff + 2);
                        ushort nameChars = ReadBE16(nodeBuf, recOff + 6);
                        if (6 + nameChars * 2 > keyLen || recOff + 8 + nameChars * 2 > nodeBuf.Length) continue;

                        string name = nameChars > 0
                            ? Encoding.BigEndianUnicode.GetString(nodeBuf, recOff + 8, nameChars * 2).Replace('\0', '_')
                            : string.Empty;

                        int dataOff = recOff + 2 + keyLen;
                        if ((dataOff & 1) != 0) dataOff++;
                        if (dataOff + 2 > nodeBuf.Length) continue;

                        short recType = ReadBES16(nodeBuf, dataOff);
                        if (recType == 1 && dataOff + 88 <= nodeBuf.Length)
                        {
                            uint folderId = ReadBE32(nodeBuf, dataOff + 8);
                            uint modDate = ReadBE32(nodeBuf, dataOff + 16);
                            ushort mode = ReadBE16(nodeBuf, dataOff + 42);
                            if (mode == 0) mode = 0x41ED;

                            if (parentId == 1 && folderId == 2)
                            {
                                if (!string.IsNullOrEmpty(name)) rootVolumeName = name;
                            }
                            else if (!string.IsNullOrEmpty(name))
                            {
                                items.Add(new HfsCatalogItem
                                {
                                    CnId = folderId,
                                    ParentId = parentId,
                                    Name = name,
                                    IsDir = true,
                                    Mode = (ushort)((mode & 0x0FFF) | 0x4000),
                                    ModifiedUtc = FromHfsPlusSeconds(modDate)
                                });
                            }
                        }
                        else if (recType == 2 && dataOff + 248 <= nodeBuf.Length)
                        {
                            if (string.IsNullOrEmpty(name)) continue;
                            uint fileId = ReadBE32(nodeBuf, dataOff + 8);
                            uint modDate = ReadBE32(nodeBuf, dataOff + 16);
                            uint bsdFlags = ReadBE32(nodeBuf, dataOff + 36); // ownerFlags(1) + adminFlags(1) / fileMode
                            ushort mode = ReadBE16(nodeBuf, dataOff + 42);
                            if (mode == 0) mode = 0x81A4;

                            ulong logicalSize = ReadBE64(nodeBuf, dataOff + 88);
                            var inlineExtents = ParseHfsExtents(nodeBuf, dataOff + 104);
                            var allExtents = CombineHfsDataExtents(inlineExtents, fileId, dataOverflow);

                            ulong rsrcLogicalSize = ReadBE64(nodeBuf, dataOff + 168);
                            var rsrcInline = ParseHfsExtents(nodeBuf, dataOff + 184);
                            var allRsrcExtents = CombineHfsDataExtents(rsrcInline, fileId, rsrcOverflow);

                            var item = new HfsCatalogItem
                            {
                                CnId = fileId,
                                ParentId = parentId,
                                Name = name,
                                IsDir = false,
                                SizeBytes = logicalSize,
                                BsdFlags = bsdFlags,
                                Mode = (ushort)((mode & 0x0FFF) | 0x8000),
                                ModifiedUtc = FromHfsPlusSeconds(modDate),
                                RsrcLogicalSize = rsrcLogicalSize,
                                RsrcExtents = allRsrcExtents
                            };

                            for (int e = 0; e < allExtents.Count; e++)
                            {
                                long extAbsOff = part.StartingOffset + embedBase + (long)allExtents[e].StartBlock * blockSize;
                                long extByteLen = (long)allExtents[e].BlockCount * blockSize;
                                if (extAbsOff >= part.StartingOffset && extAbsOff < part.EndOffset && extByteLen > 0)
                                    item.Extents.Add(new KeyValuePair<long, long>(extAbsOff, Math.Min(extByteLen, part.EndOffset - extAbsOff)));
                            }
                            item.Extents = CoalesceExtents(item.Extents);
                            items.Add(item);
                        }
                    }
                }
                curNode = fLink;
            }

            if (string.IsNullOrEmpty(rootVolumeName) && items.Count == 0)
                return false;

            if (!string.IsNullOrEmpty(rootVolumeName))
            {
                vol.Label = rootVolumeName;
                if (string.IsNullOrEmpty(part.Label))
                    part.Label = rootVolumeName;
            }

            var root = new VirtualFsNode
            {
                Name = "/",
                FullPath = "/",
                IsDirectory = true,
                InodeOrObjectId = 2,
                PermissionsString = "drwxr-xr-x"
            };

            var dirNodes = new Dictionary<uint, VirtualFsNode>();
            dirNodes[2u] = root;

            foreach (var it in items)
            {
                if (!it.IsDir) continue;
                dirNodes[it.CnId] = new VirtualFsNode
                {
                    Name = it.Name,
                    FullPath = it.Name,
                    IsDirectory = true,
                    InodeOrObjectId = it.CnId,
                    PermissionsString = FormatUnixMode(it.Mode),
                    ModifiedUtc = it.ModifiedUtc
                };
            }

            foreach (var it in items)
            {
                VirtualFsNode parentNode;
                if (!dirNodes.TryGetValue(it.ParentId, out parentNode))
                {
                    if (it.ParentId == 2) parentNode = root;
                    else continue;
                }

                if (it.IsDir)
                {
                    VirtualFsNode dirNode;
                    if (dirNodes.TryGetValue(it.CnId, out dirNode))
                        parentNode.Children.Add(dirNode);
                }
                else
                {
                    var fileNode = new VirtualFsNode
                    {
                        Name = it.Name,
                        FullPath = it.Name,
                        IsDirectory = false,
                        SizeBytes = (long)Math.Min((ulong)long.MaxValue, it.SizeBytes),
                        InodeOrObjectId = it.CnId,
                        PermissionsString = FormatUnixMode(it.Mode),
                        ModifiedUtc = it.ModifiedUtc,
                        ContentOffset = it.Extents.Count > 0 ? it.Extents[0].Key : 0,
                        ContentLength = (long)Math.Min((ulong)long.MaxValue, it.SizeBytes),
                        ContentExtents = it.Extents.Count > 0 ? it.Extents : null
                    };

                    byte[] decAttr;
                    if (decmpfsAttrs.TryGetValue(it.CnId, out decAttr) && decAttr != null && decAttr.Length >= 16 &&
                        BitConverter.ToUInt32(decAttr, 0) == 0x636D7066u)
                    {
                        uint compType = BitConverter.ToUInt32(decAttr, 4);
                        ulong uncSize = BitConverter.ToUInt64(decAttr, 8);
                        fileNode.SizeBytes = (long)Math.Min((ulong)long.MaxValue, uncSize);
                        fileNode.ContentLength = fileNode.SizeBytes;
                        HfsCatalogItem capturedItem = it;
                        byte[] capturedAttr = decAttr;
                        fileNode.DeferredDecoder = delegate(Func<bool> cancelCheck)
                        {
                            if (cancelCheck != null && cancelCheck())
                                throw new OperationCanceledException();
                            return ForeignFsDecompressors.DecompressAppleDecmpfsPayload(
                                compType,
                                uncSize,
                                capturedAttr,
                                16,
                                capturedAttr.Length - 16,
                                delegate()
                                {
                                    if (capturedItem.RsrcLogicalSize == 0 || capturedItem.RsrcExtents == null || capturedItem.RsrcExtents.Count == 0)
                                        return null;
                                    int rLen = (int)Math.Min(capturedItem.RsrcLogicalSize, 128UL * 1048576UL);
                                    return ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, embedBase, blockSize, capturedItem.RsrcExtents, 0, rLen);
                                },
                                isHfsPlusResourceFork: true);
                        };
                    }

                    parentNode.Children.Add(fileNode);
                }
            }

            SortAndAssignPaths(root, "/");
            vol.SuperblockSummary = string.Format(
                "Apple {0} ('{1}') | BlockSize={2} B | Catalog NodeSize={3} B | Entries={4:N0} | Read-Only",
                isHfsx ? "HFSX" : "HFS+",
                string.IsNullOrEmpty(vol.Label) ? "Untitled" : vol.Label,
                blockSize, nodeSize, items.Count);
            vol.RootNode = root;
            return true;
        }

        private static void ParseClassicHfsVolume(DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol)
        {
            byte[] header = RawDiskEngine.ReadBytes(disk, part.StartingOffset, (int)Math.Min(8192L, part.PartitionLength));
            if (header.Length < 0x4A6 || !MatchesAscii(header, 0x400, "BD"))
                throw new InvalidDataException("Classic Macintosh HFS Master Directory Block ('BD') not found.");

            ushort numAlBlks = ReadBE16(header, 0x412);
            uint alBlkSize = ReadBE32(header, 0x414);
            ushort alBlSt = ReadBE16(header, 0x41C);
            ushort freeBlks = ReadBE16(header, 0x422);
            int vnLen = Math.Min(27, (int)header[0x424]);
            string volName = vnLen > 0 ? Encoding.ASCII.GetString(header, 0x425, vnLen).TrimEnd('\0') : "Macintosh";

            uint catFileSize = ReadBE32(header, 0x496);
            var catExtents = new List<HfsExtent>();
            for (int e = 0; e < 3; e++)
            {
                ushort sb = ReadBE16(header, 0x49A + e * 4);
                ushort bc = ReadBE16(header, 0x49A + e * 4 + 2);
                if (bc > 0) catExtents.Add(new HfsExtent { StartBlock = sb, BlockCount = bc });
            }

            if (alBlkSize < 512 || catFileSize < 512 || catExtents.Count == 0)
                throw new InvalidDataException("Classic HFS allocation block size or Catalog B-Tree extent record invalid.");

            long allocBase = (long)alBlSt * 512L;
            vol.BlockSize = alBlkSize;
            vol.TotalBlocks = numAlBlks;
            vol.FreeBlocks = freeBlks;
            vol.Label = volName;

            byte[] node0 = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, allocBase, alBlkSize, catExtents, 0, 512);
            if (node0.Length < 44 || (sbyte)node0[8] != 1)
                throw new InvalidDataException("Classic HFS Catalog B-Tree header node invalid.");

            uint firstLeaf = ReadBE32(node0, 24);
            ushort nodeSize = ReadBE16(node0, 32);
            if (nodeSize == 0) nodeSize = 512;

            var items = new List<HfsCatalogItem>();
            var visited = new HashSet<uint>();
            uint curNode = firstLeaf;
            int walked = 0;

            while (curNode != 0 && walked < 4096)
            {
                if (!visited.Add(curNode)) break;
                long nOff = (long)curNode * nodeSize;
                if (nOff + nodeSize > catFileSize) break;
                byte[] nBuf = ReadHfsForkBytes(disk, part.StartingOffset, part.EndOffset, allocBase, alBlkSize, catExtents, nOff, nodeSize);
                if (nBuf.Length < 14) break;

                uint fLink = ReadBE32(nBuf, 0);
                sbyte kind = (sbyte)nBuf[8];
                ushort numRecs = ReadBE16(nBuf, 10);
                walked++;

                if (kind == -1)
                {
                    for (int r = 0; r < numRecs; r++)
                    {
                        int offPos = nodeSize - 2 * (r + 1);
                        if (offPos < 14 || offPos + 2 > nBuf.Length) break;
                        int recOff = ReadBE16(nBuf, offPos);
                        if (recOff < 14 || recOff + 8 > nBuf.Length) continue;

                        byte keyLen = nBuf[recOff];
                        if (keyLen < 6 || recOff + 1 + keyLen > nBuf.Length) continue;
                        uint parentId = ReadBE32(nBuf, recOff + 2);
                        byte cNameLen = nBuf[recOff + 6];
                        if (recOff + 7 + cNameLen > nBuf.Length) continue;
                        string cName = cNameLen > 0 ? Encoding.ASCII.GetString(nBuf, recOff + 7, cNameLen) : string.Empty;

                        int valOff = recOff + 1 + keyLen;
                        if ((valOff & 1) != 0) valOff++;
                        if (valOff + 2 > nBuf.Length) continue;

                        byte cdrType = nBuf[valOff];
                        if (cdrType == 1 && valOff + 70 <= nBuf.Length) // cdrDirRec
                        {
                            uint dirId = ReadBE32(nBuf, valOff + 6);
                            uint modDate = ReadBE32(nBuf, valOff + 14);
                            if (parentId == 1 && dirId == 2) continue;
                            if (!string.IsNullOrEmpty(cName))
                            {
                                items.Add(new HfsCatalogItem
                                {
                                    CnId = dirId,
                                    ParentId = parentId,
                                    Name = cName,
                                    IsDir = true,
                                    Mode = 0x41ED,
                                    ModifiedUtc = FromHfsPlusSeconds(modDate)
                                });
                            }
                        }
                        else if (cdrType == 2 && valOff + 102 <= nBuf.Length) // cdrFilRec
                        {
                            if (string.IsNullOrEmpty(cName)) continue;
                            uint filNum = ReadBE32(nBuf, valOff + 20);
                            uint dataLgLen = ReadBE32(nBuf, valOff + 26);
                            uint modDate = ReadBE32(nBuf, valOff + 48);
                            var item = new HfsCatalogItem
                            {
                                CnId = filNum,
                                ParentId = parentId,
                                Name = cName,
                                IsDir = false,
                                SizeBytes = dataLgLen,
                                Mode = 0x81A4,
                                ModifiedUtc = FromHfsPlusSeconds(modDate)
                            };
                            for (int e = 0; e < 3; e++)
                            {
                                ushort sb = ReadBE16(nBuf, valOff + 74 + e * 4);
                                ushort bc = ReadBE16(nBuf, valOff + 74 + e * 4 + 2);
                                if (bc > 0)
                                {
                                    long absOff = part.StartingOffset + allocBase + (long)sb * alBlkSize;
                                    long byteLen = (long)bc * alBlkSize;
                                    if (absOff >= part.StartingOffset && absOff < part.EndOffset)
                                        item.Extents.Add(new KeyValuePair<long, long>(absOff, Math.Min(byteLen, part.EndOffset - absOff)));
                                }
                            }
                            items.Add(item);
                        }
                    }
                }
                curNode = fLink;
            }

            var root = new VirtualFsNode { Name = "/", FullPath = "/", IsDirectory = true, InodeOrObjectId = 2, PermissionsString = "drwxr-xr-x" };
            var dirNodes = new Dictionary<uint, VirtualFsNode>();
            dirNodes[2u] = root;
            foreach (var it in items)
            {
                if (it.IsDir)
                {
                    dirNodes[it.CnId] = new VirtualFsNode
                    {
                        Name = it.Name,
                        IsDirectory = true,
                        InodeOrObjectId = it.CnId,
                        PermissionsString = "drwxr-xr-x",
                        ModifiedUtc = it.ModifiedUtc
                    };
                }
            }
            foreach (var it in items)
            {
                VirtualFsNode pNode;
                if (!dirNodes.TryGetValue(it.ParentId, out pNode)) continue;
                if (it.IsDir)
                {
                    VirtualFsNode dNode;
                    if (dirNodes.TryGetValue(it.CnId, out dNode)) pNode.Children.Add(dNode);
                }
                else
                {
                    pNode.Children.Add(new VirtualFsNode
                    {
                        Name = it.Name,
                        IsDirectory = false,
                        SizeBytes = (long)it.SizeBytes,
                        InodeOrObjectId = it.CnId,
                        PermissionsString = "-rw-r--r--",
                        ModifiedUtc = it.ModifiedUtc,
                        ContentOffset = it.Extents.Count > 0 ? it.Extents[0].Key : 0,
                        ContentLength = (long)it.SizeBytes,
                        ContentExtents = it.Extents.Count > 0 ? it.Extents : null,
                        InlineContent = it.SizeBytes == 0 ? new byte[0] : null
                    });
                }
            }
            SortAndAssignPaths(root, "/");
            vol.SuperblockSummary = string.Format("Macintosh Classic HFS ('{0}') | AlBlkSize={1} B | Entries={2} | Read-Only", volName, alBlkSize, items.Count);
            vol.RootNode = root;
        }

        // =========================================================================
        // 3. Btrfs CHUNK_TREE + Subvolumes + Zstd/LZO/Zlib Compressed Extents
        // =========================================================================

        private sealed class BtrfsChunkMap
        {
            public ulong LogicalStart;
            public ulong Length;
            public ulong PhysicalStart;
        }

        private sealed class BtrfsInodeMeta
        {
            public long Size;
            public uint Mode;
            public uint MtimeSec;
        }

        private sealed class BtrfsExtentRecord
        {
            public ulong FileLogicalOffset;
            public VirtualFsDataSegment Segment;
        }

        private sealed class BtrfsDirLinkEntry
        {
            public ulong ParentIno;
            public string Name;
            public ulong TargetId;
            public byte TargetKeyType; // 1 = INODE_ITEM, 132 = ROOT_ITEM (subvolume)
            public byte FileType;
        }

        private static void ParseBtrfsVolume(DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol)
        {
            if (part.PartitionLength < 0x15000L)
                throw new InvalidDataException("Partition is too small for Btrfs superblock at +64 KiB.");

            byte[] sb = RawDiskEngine.ReadBytes(disk, part.StartingOffset + 0x10000L, 4096);
            if (sb.Length < 0x350 || !MatchesAscii(sb, 0x40, "_BHRfS_M"))
                throw new InvalidDataException("Btrfs superblock magic ('_BHRfS_M') not found at +0x10040.");

            ulong rootLogical = BitConverter.ToUInt64(sb, 0x50);
            ulong chunkRootLogical = BitConverter.ToUInt64(sb, 0x58);
            uint sectorSize = BitConverter.ToUInt32(sb, 0x90);
            uint nodeSize = BitConverter.ToUInt32(sb, 0x94);
            uint sysChunkSize = BitConverter.ToUInt32(sb, 0xA0);
            if (sectorSize < 512 || sectorSize > 65536) sectorSize = 4096;
            if (nodeSize < 4096 || nodeSize > 65536) nodeSize = 16384;

            vol.BlockSize = sectorSize;
            long totalBytes = BitConverter.ToInt64(sb, 0x70);
            long bytesUsed = BitConverter.ToInt64(sb, 0x78);
            if (totalBytes > 0)
            {
                vol.TotalBlocks = totalBytes / sectorSize;
                vol.FreeBlocks = Math.Max(0, (totalBytes - bytesUsed) / sectorSize);
            }

            // Step 1: Parse sys_chunk_array at +0x32B (maps SYSTEM chunks containing CHUNK_TREE)
            var chunks = new List<BtrfsChunkMap>();
            int scEnd = Math.Min(sb.Length, 0x32B + (int)Math.Min(2048U, sysChunkSize));
            int p = 0x32B;
            while (p + 17 + 48 <= scEnd)
            {
                byte keyType = sb[p + 8];
                ulong chunkLog = BitConverter.ToUInt64(sb, p + 9);
                p += 17;
                if (keyType != 228 || p + 48 > scEnd) break;
                ulong chunkLen = BitConverter.ToUInt64(sb, p + 0);
                ushort numStripes = BitConverter.ToUInt16(sb, p + 44);
                int recBytes = 48 + numStripes * 32;
                if (numStripes >= 1 && p + 48 + 32 <= scEnd)
                {
                    ulong physOff = BitConverter.ToUInt64(sb, p + 48 + 8);
                    AddUniqueBtrfsChunk(chunks, chunkLog, chunkLen, physOff);
                }
                p += recBytes;
            }

            // Step 2: Walk CHUNK_TREE (sb + 0x58) so ALL data and metadata chunks are mapped!
            if (chunkRootLogical > 0)
            {
                var visitedChunkNodes = new HashSet<ulong>();
                CollectBtrfsChunkTreeItems(disk, part, chunks, chunkRootLogical, (int)nodeSize, visitedChunkNodes, 0);
            }

            if (chunks.Count == 0)
                throw new InvalidDataException("Btrfs volume contains zero valid chunk mappings.");

            // Step 3: Locate FS_TREE (objectid 5) or default subvolume in ROOT_TREE
            long startNodePhys = ResolveBtrfsLogical(chunks, rootLogical, part.PartitionLength);
            if (startNodePhys < 0 || startNodePhys + nodeSize > part.PartitionLength)
                throw new InvalidDataException("Unable to map Btrfs root tree logical address 0x" + rootLogical.ToString("X") + " via CHUNK_TREE.");

            byte[] rootTreeNode = RawDiskEngine.ReadBytes(disk, part.StartingOffset + startNodePhys, (int)nodeSize);
            if (rootTreeNode.Length < 101)
                throw new InvalidDataException("Short read on Btrfs root tree node.");

            ulong treeOwner = BitConverter.ToUInt64(rootTreeNode, 0x58);
            ulong fsRootLogical = rootLogical;
            if (treeOwner == 1UL)
            {
                ulong foundFs = FindBtrfsRootItemLogical(disk, part, chunks, rootTreeNode, (int)nodeSize, 5UL, 0);
                if (foundFs == 0)
                    foundFs = FindFirstBtrfsSubvolRootLogical(disk, part, chunks, rootTreeNode, (int)nodeSize, 0);
                if (foundFs == 0)
                    throw new InvalidDataException("Btrfs FS_TREE (root 5) not found in ROOT_TREE.");
                fsRootLogical = foundFs;
            }

            var visitedSubvols = new HashSet<ulong>();
            visitedSubvols.Add(5UL);
            VirtualFsNode root = BuildBtrfsSubvolumeTree(
                disk, part, chunks, treeOwner == 1UL ? rootTreeNode : null,
                fsRootLogical, (int)nodeSize, (int)sectorSize, visitedSubvols, 0);

            if (root == null)
                throw new InvalidDataException("Btrfs FS_TREE contained no readable root directory.");

            root.Name = "/";
            root.FullPath = "/";
            root.IsDirectory = true;
            SortAndAssignPaths(root, "/");
            vol.SuperblockSummary = string.Format(
                "Btrfs CoW ('{0}') | Sector={1} B | Node={2} B | Chunks={3} | Read-Only",
                string.IsNullOrEmpty(vol.Label) ? "btrfs" : vol.Label,
                sectorSize, nodeSize, chunks.Count);
            vol.RootNode = root;
        }

        private static void AddUniqueBtrfsChunk(List<BtrfsChunkMap> chunks, ulong logStart, ulong len, ulong physStart)
        {
            if (len == 0) return;
            for (int i = 0; i < chunks.Count; i++)
            {
                if (chunks[i].LogicalStart == logStart) return;
            }
            chunks.Add(new BtrfsChunkMap { LogicalStart = logStart, Length = len, PhysicalStart = physStart });
        }

        private static void CollectBtrfsChunkTreeItems(
            DiskInfo disk, PartitionEntry part, List<BtrfsChunkMap> chunks,
            ulong nodeLogical, int nodeSize, HashSet<ulong> visited, int depth)
        {
            if (depth > 8 || !visited.Add(nodeLogical)) return;
            long phys = ResolveBtrfsLogical(chunks, nodeLogical, part.PartitionLength);
            if (phys < 0 || phys + nodeSize > part.PartitionLength) return;

            byte[] node = RawDiskEngine.ReadBytes(disk, part.StartingOffset + phys, nodeSize);
            if (node.Length < 101) return;

            uint nritems = BitConverter.ToUInt32(node, 0x60);
            byte level = node[0x64];

            if (level > 0)
            {
                for (uint i = 0; i < nritems; i++)
                {
                    int kOff = 101 + (int)i * 33;
                    if (kOff + 33 > node.Length) break;
                    ulong childLog = BitConverter.ToUInt64(node, kOff + 17);
                    CollectBtrfsChunkTreeItems(disk, part, chunks, childLog, nodeSize, visited, depth + 1);
                }
                return;
            }

            for (uint i = 0; i < nritems; i++)
            {
                int hOff = 101 + (int)i * 25;
                if (hOff + 25 > node.Length) break;
                byte kType = node[hOff + 8];
                ulong chunkLog = BitConverter.ToUInt64(node, hOff + 9);
                uint dataRel = BitConverter.ToUInt32(node, hOff + 17);
                uint dataSize = BitConverter.ToUInt32(node, hOff + 21);
                int pOff = 101 + (int)dataRel;
                if (kType != 228 || dataSize < 80 || pOff < 101 || pOff + dataSize > node.Length)
                    continue;

                ulong chunkLen = BitConverter.ToUInt64(node, pOff + 0);
                ushort numStripes = BitConverter.ToUInt16(node, pOff + 44);
                if (numStripes >= 1 && pOff + 48 + 16 <= node.Length)
                {
                    ulong physOff = BitConverter.ToUInt64(node, pOff + 48 + 8);
                    AddUniqueBtrfsChunk(chunks, chunkLog, chunkLen, physOff);
                }
            }
        }

        private static long ResolveBtrfsLogical(List<BtrfsChunkMap> chunks, ulong logical, long partLength)
        {
            for (int i = 0; i < chunks.Count; i++)
            {
                var c = chunks[i];
                if (logical >= c.LogicalStart && logical < c.LogicalStart + c.Length)
                {
                    ulong phys = c.PhysicalStart + (logical - c.LogicalStart);
                    if (phys < (ulong)partLength) return (long)phys;
                }
            }
            // Strict: NEVER guess 1:1 logical == physical when no chunk matches!
            return -1;
        }

        private static ulong FindFirstBtrfsSubvolRootLogical(
            DiskInfo disk, PartitionEntry part, List<BtrfsChunkMap> chunks, byte[] node, int nodeSize, int depth)
        {
            if (depth > 6 || node == null || node.Length < 101) return 0;
            uint nritems = BitConverter.ToUInt32(node, 0x60);
            byte level = node[0x64];
            if (level == 0)
            {
                for (uint i = 0; i < nritems; i++)
                {
                    int hOff = 101 + (int)i * 25;
                    if (hOff + 25 > node.Length) break;
                    ulong obj = BitConverter.ToUInt64(node, hOff);
                    byte kType = node[hOff + 8];
                    uint dataRel = BitConverter.ToUInt32(node, hOff + 17);
                    uint dataSize = BitConverter.ToUInt32(node, hOff + 21);
                    int pOff = 101 + (int)dataRel;
                    if (obj >= 256UL && kType == 132 && dataSize >= 184 && pOff + 184 <= node.Length)
                        return BitConverter.ToUInt64(node, pOff + 176);
                }
                return 0;
            }
            for (uint i = 0; i < nritems; i++)
            {
                int kOff = 101 + (int)i * 33;
                if (kOff + 33 > node.Length) break;
                ulong ptrLogical = BitConverter.ToUInt64(node, kOff + 17);
                long ptrPhys = ResolveBtrfsLogical(chunks, ptrLogical, part.PartitionLength);
                if (ptrPhys >= 0 && ptrPhys + nodeSize <= part.PartitionLength)
                {
                    byte[] child = RawDiskEngine.ReadBytes(disk, part.StartingOffset + ptrPhys, nodeSize);
                    ulong found = FindFirstBtrfsSubvolRootLogical(disk, part, chunks, child, nodeSize, depth + 1);
                    if (found != 0) return found;
                }
            }
            return 0;
        }

        private static ulong FindBtrfsRootItemLogical(
            DiskInfo disk, PartitionEntry part, List<BtrfsChunkMap> chunks, byte[] node, int nodeSize, ulong targetRootObj, int depth)
        {
            if (depth > 6 || node == null || node.Length < 101) return 0;
            uint nritems = BitConverter.ToUInt32(node, 0x60);
            byte level = node[0x64];
            if (level == 0)
            {
                ulong bestBytenr = 0;
                for (uint i = 0; i < nritems; i++)
                {
                    int hOff = 101 + (int)i * 25;
                    if (hOff + 25 > node.Length) break;
                    ulong obj = BitConverter.ToUInt64(node, hOff);
                    byte kType = node[hOff + 8];
                    uint dataRel = BitConverter.ToUInt32(node, hOff + 17);
                    uint dataSize = BitConverter.ToUInt32(node, hOff + 21);
                    int pOff = 101 + (int)dataRel;
                    if (obj == targetRootObj && kType == 132 && dataSize >= 184 && pOff + 184 <= node.Length)
                        bestBytenr = BitConverter.ToUInt64(node, pOff + 176);
                }
                return bestBytenr;
            }

            int childIdx = -1;
            for (uint i = 0; i < nritems; i++)
            {
                int kOff = 101 + (int)i * 33;
                if (kOff + 33 > node.Length) break;
                ulong obj = BitConverter.ToUInt64(node, kOff);
                if (obj <= targetRootObj) childIdx = (int)i;
                else break;
            }
            if (childIdx < 0 && nritems > 0) childIdx = 0;
            if (childIdx >= 0)
            {
                ulong ptrLogical = BitConverter.ToUInt64(node, 101 + childIdx * 33 + 17);
                long ptrPhys = ResolveBtrfsLogical(chunks, ptrLogical, part.PartitionLength);
                if (ptrPhys >= 0 && ptrPhys + nodeSize <= part.PartitionLength)
                {
                    byte[] child = RawDiskEngine.ReadBytes(disk, part.StartingOffset + ptrPhys, nodeSize);
                    ulong res = FindBtrfsRootItemLogical(disk, part, chunks, child, nodeSize, targetRootObj, depth + 1);
                    if (res != 0) return res;
                }
                if (childIdx + 1 < (int)nritems)
                {
                    ulong altLogical = BitConverter.ToUInt64(node, 101 + (childIdx + 1) * 33 + 17);
                    long altPhys = ResolveBtrfsLogical(chunks, altLogical, part.PartitionLength);
                    if (altPhys >= 0 && altPhys + nodeSize <= part.PartitionLength)
                    {
                        byte[] altChild = RawDiskEngine.ReadBytes(disk, part.StartingOffset + altPhys, nodeSize);
                        return FindBtrfsRootItemLogical(disk, part, chunks, altChild, nodeSize, targetRootObj, depth + 1);
                    }
                }
            }
            return 0;
        }

        private static VirtualFsNode BuildBtrfsSubvolumeTree(
            DiskInfo disk, PartitionEntry part, List<BtrfsChunkMap> chunks,
            byte[] rootTreeNode, ulong subvolRootLogical, int nodeSize, int sectorSize,
            HashSet<ulong> visitedSubvols, int subvolDepth)
        {
            if (subvolDepth > 8 || subvolRootLogical == 0) return null;

            var inodes = new Dictionary<ulong, BtrfsInodeMeta>();
            var dirLinks = new List<BtrfsDirLinkEntry>();
            var inlineData = new Dictionary<ulong, byte[]>();
            var inlineDecompressors = new Dictionary<ulong, Func<Func<bool>, byte[]>>();
            var extentRecords = new Dictionary<ulong, List<BtrfsExtentRecord>>();
            int leavesRead = 0;

            CollectBtrfsTreeLeaves(
                disk, part, chunks, subvolRootLogical, nodeSize, sectorSize,
                inodes, dirLinks, inlineData, inlineDecompressors, extentRecords,
                ref leavesRead, 0);

            if (inodes.Count == 0 && dirLinks.Count == 0)
                return null;

            var nodesByObjId = new Dictionary<ulong, VirtualFsNode>();
            foreach (var kv in inodes)
            {
                uint mode = kv.Value.Mode;
                bool isDir = (mode & 0xF000U) == 0x4000U;
                bool isSym = (mode & 0xF000U) == 0xA000U;
                string perm = isSym ? ("l" + FormatUnixMode((ushort)(mode & 0xFFFFU)).Substring(1)) : FormatUnixMode((ushort)(mode & 0xFFFFU));

                var n = new VirtualFsNode
                {
                    InodeOrObjectId = kv.Key,
                    IsDirectory = isDir,
                    SizeBytes = isDir ? 0 : kv.Value.Size,
                    ContentLength = isDir ? 0 : kv.Value.Size,
                    PermissionsString = perm,
                    ModifiedUtc = FromUnixSeconds(kv.Value.MtimeSec)
                };

                if (!isDir)
                {
                    byte[] inl;
                    Func<Func<bool>, byte[]> inlDec;
                    List<BtrfsExtentRecord> recs;
                    if (inlineData.TryGetValue(kv.Key, out inl))
                    {
                        n.InlineContent = inl;
                        n.ContentLength = 0;
                    }
                    else if (inlineDecompressors.TryGetValue(kv.Key, out inlDec))
                    {
                        n.DeferredDecoder = inlDec;
                    }
                    else if (extentRecords.TryGetValue(kv.Key, out recs) && recs.Count > 0)
                    {
                        recs.Sort(delegate(BtrfsExtentRecord a, BtrfsExtentRecord b)
                        {
                            return a.FileLogicalOffset.CompareTo(b.FileLogicalOffset);
                        });

                        var segs = new List<VirtualFsDataSegment>();
                        long cursor = 0;
                        long targetSize = kv.Value.Size;
                        for (int r = 0; r < recs.Count && cursor < targetSize; r++)
                        {
                            long start = (long)recs[r].FileLogicalOffset;
                            if (start > cursor)
                            {
                                long hole = Math.Min(start - cursor, targetSize - cursor);
                                segs.Add(new VirtualFsDataSegment { DiskOffset = -1L, DiskByteLength = hole, LogicalLength = hole });
                                cursor += hole;
                            }
                            if (cursor >= targetSize) break;
                            VirtualFsDataSegment s = recs[r].Segment;
                            long clampLen = Math.Min(s.LogicalLength, targetSize - cursor);
                            if (clampLen > 0)
                            {
                                s.LogicalLength = clampLen;
                                segs.Add(s);
                                cursor += clampLen;
                            }
                        }
                        if (cursor < targetSize)
                        {
                            long tailHole = targetSize - cursor;
                            segs.Add(new VirtualFsDataSegment { DiskOffset = -1L, DiskByteLength = tailHole, LogicalLength = tailHole });
                        }
                        n.Segments = segs;
                        if (segs.Count > 0 && segs[0].DiskOffset >= 0)
                            n.ContentOffset = segs[0].DiskOffset;
                    }
                    else if (kv.Value.Size == 0)
                    {
                        n.InlineContent = new byte[0];
                    }
                    else
                    {
                        // Pure sparse file with zero EXTENT_DATA items
                        n.Segments = new List<VirtualFsDataSegment>
                        {
                            new VirtualFsDataSegment { DiskOffset = -1L, DiskByteLength = kv.Value.Size, LogicalLength = kv.Value.Size }
                        };
                    }
                }

                nodesByObjId[kv.Key] = n;
            }

            VirtualFsNode root;
            if (!nodesByObjId.TryGetValue(256UL, out root))
            {
                root = new VirtualFsNode
                {
                    Name = "/",
                    FullPath = "/",
                    IsDirectory = true,
                    InodeOrObjectId = 256UL,
                    PermissionsString = "drwxr-xr-x"
                };
                nodesByObjId[256UL] = root;
            }
            else
            {
                root.IsDirectory = true;
            }

            var attached = new HashSet<string>(StringComparer.Ordinal);
            for (int l = 0; l < dirLinks.Count; l++)
            {
                var link = dirLinks[l];
                if (string.IsNullOrEmpty(link.Name) || link.Name == "." || link.Name == "..") continue;
                string dedupKey = link.ParentIno + ":" + link.Name;
                if (!attached.Add(dedupKey)) continue;

                VirtualFsNode parentNode;
                if (!nodesByObjId.TryGetValue(link.ParentIno, out parentNode) || !parentNode.IsDirectory) continue;

                // Subvolume mount point (keyType == BTRFS_ROOT_ITEM_KEY == 132)
                if (link.TargetKeyType == 132 && rootTreeNode != null && link.TargetId >= 256UL)
                {
                    if (visitedSubvols.Add(link.TargetId))
                    {
                        ulong subRootLog = FindBtrfsRootItemLogical(disk, part, chunks, rootTreeNode, nodeSize, link.TargetId, 0);
                        VirtualFsNode subTree = BuildBtrfsSubvolumeTree(
                            disk, part, chunks, rootTreeNode, subRootLog, nodeSize, sectorSize, visitedSubvols, subvolDepth + 1);
                        if (subTree != null)
                        {
                            subTree.Name = link.Name;
                            subTree.IsDirectory = true;
                            parentNode.Children.Add(subTree);
                            continue;
                        }
                    }
                    parentNode.Children.Add(new VirtualFsNode
                    {
                        Name = link.Name,
                        IsDirectory = true,
                        InodeOrObjectId = link.TargetId,
                        PermissionsString = "drwxr-xr-x"
                    });
                    continue;
                }

                VirtualFsNode childNode;
                if (!nodesByObjId.TryGetValue(link.TargetId, out childNode)) continue;
                if (ReferenceEquals(childNode, root)) continue;

                childNode.Name = link.Name;
                parentNode.Children.Add(childNode);
            }

            return root;
        }

        private static void CollectBtrfsTreeLeaves(
            DiskInfo disk, PartitionEntry part, List<BtrfsChunkMap> chunks,
            ulong nodeLogical, int nodeSize, int sectorSize,
            Dictionary<ulong, BtrfsInodeMeta> inodes,
            List<BtrfsDirLinkEntry> dirLinks,
            Dictionary<ulong, byte[]> inlineData,
            Dictionary<ulong, Func<Func<bool>, byte[]>> inlineDecompressors,
            Dictionary<ulong, List<BtrfsExtentRecord>> extentRecords,
            ref int leavesRead, int depth)
        {
            if (depth > 8 || leavesRead >= 512) return;
            long phys = ResolveBtrfsLogical(chunks, nodeLogical, part.PartitionLength);
            if (phys < 0 || phys + nodeSize > part.PartitionLength) return;

            byte[] node = RawDiskEngine.ReadBytes(disk, part.StartingOffset + phys, nodeSize);
            if (node.Length < 101) return;
            uint nritems = BitConverter.ToUInt32(node, 0x60);
            byte level = node[0x64];

            if (level > 0)
            {
                for (uint i = 0; i < nritems && leavesRead < 512; i++)
                {
                    int kOff = 101 + (int)i * 33;
                    if (kOff + 33 > node.Length) break;
                    ulong childLogical = BitConverter.ToUInt64(node, kOff + 17);
                    CollectBtrfsTreeLeaves(
                        disk, part, chunks, childLogical, nodeSize, sectorSize,
                        inodes, dirLinks, inlineData, inlineDecompressors, extentRecords,
                        ref leavesRead, depth + 1);
                }
                return;
            }

            leavesRead++;
            for (uint i = 0; i < nritems; i++)
            {
                int hOff = 101 + (int)i * 25;
                if (hOff + 25 > node.Length) break;
                ulong objId = BitConverter.ToUInt64(node, hOff);
                byte kType = node[hOff + 8];
                ulong keyOffset = BitConverter.ToUInt64(node, hOff + 9);
                uint dataRel = BitConverter.ToUInt32(node, hOff + 17);
                uint dataSize = BitConverter.ToUInt32(node, hOff + 21);
                int pOff = 101 + (int)dataRel;
                if (pOff < 101 || pOff + dataSize > node.Length) continue;

                if (kType == 1 && dataSize >= 148)
                {
                    inodes[objId] = new BtrfsInodeMeta
                    {
                        Size = (long)BitConverter.ToUInt64(node, pOff + 16),
                        Mode = BitConverter.ToUInt32(node, pOff + 52),
                        MtimeSec = (uint)BitConverter.ToUInt64(node, pOff + 136)
                    };
                }
                else if ((kType == 84 || kType == 96) && dataSize >= 30)
                {
                    int cur = pOff;
                    int end = pOff + (int)dataSize;
                    while (cur + 30 <= end)
                    {
                        ulong childObj = BitConverter.ToUInt64(node, cur);
                        byte locKeyType = node[cur + 8];
                        ushort dLen = BitConverter.ToUInt16(node, cur + 25);
                        ushort nLen = BitConverter.ToUInt16(node, cur + 27);
                        byte ft = node[cur + 29];
                        cur += 30;
                        if (cur + nLen + dLen > end) break;
                        string name = Encoding.UTF8.GetString(node, cur, nLen);
                        cur += nLen + dLen;
                        if (childObj != 0 && !string.IsNullOrEmpty(name))
                        {
                            dirLinks.Add(new BtrfsDirLinkEntry
                            {
                                ParentIno = objId,
                                Name = name,
                                TargetId = childObj,
                                TargetKeyType = locKeyType,
                                FileType = ft
                            });
                        }
                    }
                }
                else if (kType == 108 && dataSize >= 21)
                {
                    ulong ramBytes = BitConverter.ToUInt64(node, pOff + 8);
                    byte compression = node[pOff + 16];
                    byte encryption = node[pOff + 17];
                    ushort otherEncoding = BitConverter.ToUInt16(node, pOff + 18);
                    byte extType = node[pOff + 20];

                    if (extType == 0) // BTRFS_FILE_EXTENT_INLINE
                    {
                        int inlLen = (int)dataSize - 21;
                        if (inlLen < 0) continue;
                        byte[] raw = new byte[inlLen];
                        Array.Copy(node, pOff + 21, raw, 0, inlLen);

                        if (encryption != 0 || otherEncoding != 0)
                        {
                            inlineDecompressors[objId] = delegate(Func<bool> c)
                            {
                                throw new NotSupportedException("Btrfs extent uses unsupported encryption or encoding.");
                            };
                        }
                        else if (compression == 0)
                        {
                            inlineData[objId] = raw;
                        }
                        else
                        {
                            int expected = (int)Math.Min(ramBytes, 64UL * 1048576UL);
                            byte compCopy = compression;
                            int pageSz = sectorSize;
                            inlineDecompressors[objId] = delegate(Func<bool> c)
                            {
                                if (compCopy == 1) return ForeignFsDecompressors.DecompressZlib(raw, 0, raw.Length, expected);
                                if (compCopy == 2) return ForeignFsDecompressors.DecompressBtrfsLzo(raw, 0, raw.Length, expected, pageSz);
                                if (compCopy == 3) return ForeignFsDecompressors.DecompressZstd(raw, 0, raw.Length, expected);
                                throw new NotSupportedException("Unsupported Btrfs compression type " + compCopy + ".");
                            };
                        }
                    }
                    else if ((extType == 1 || extType == 2) && dataSize >= 53)
                    {
                        ulong diskBytenr = BitConverter.ToUInt64(node, pOff + 21);
                        ulong diskNumBytes = BitConverter.ToUInt64(node, pOff + 29);
                        ulong extOffInUnc = BitConverter.ToUInt64(node, pOff + 37);
                        ulong numBytes = BitConverter.ToUInt64(node, pOff + 45);
                        if (numBytes == 0) continue;

                        List<BtrfsExtentRecord> list;
                        if (!extentRecords.TryGetValue(objId, out list))
                        {
                            list = new List<BtrfsExtentRecord>();
                            extentRecords[objId] = list;
                        }

                        if (extType == 2 || diskBytenr == 0) // PREALLOC or sparse hole
                        {
                            list.Add(new BtrfsExtentRecord
                            {
                                FileLogicalOffset = keyOffset,
                                Segment = new VirtualFsDataSegment
                                {
                                    DiskOffset = -1L,
                                    DiskByteLength = (long)numBytes,
                                    LogicalLength = (long)numBytes
                                }
                            });
                            continue;
                        }

                        if (compression == 0)
                        {
                            long extPhys = ResolveBtrfsLogical(chunks, diskBytenr + extOffInUnc, part.PartitionLength);
                            if (extPhys < 0)
                                throw new InvalidDataException("Unmapped Btrfs extent logical address 0x" + (diskBytenr + extOffInUnc).ToString("X") + ".");

                            list.Add(new BtrfsExtentRecord
                            {
                                FileLogicalOffset = keyOffset,
                                Segment = new VirtualFsDataSegment
                                {
                                    DiskOffset = part.StartingOffset + extPhys,
                                    DiskByteLength = (long)numBytes,
                                    Codec = CompressedSegmentCodec.None,
                                    LogicalLength = (long)numBytes
                                }
                            });
                        }
                        else
                        {
                            long compPhys = ResolveBtrfsLogical(chunks, diskBytenr, part.PartitionLength);
                            if (compPhys < 0)
                                throw new InvalidDataException("Unmapped compressed Btrfs extent logical address 0x" + diskBytenr.ToString("X") + ".");

                            CompressedSegmentCodec codec;
                            if (compression == 1) codec = CompressedSegmentCodec.Zlib;
                            else if (compression == 2) codec = CompressedSegmentCodec.BtrfsLzo;
                            else if (compression == 3) codec = CompressedSegmentCodec.Zstd;
                            else throw new NotSupportedException("Unsupported Btrfs compression algorithm ID: " + compression);

                            list.Add(new BtrfsExtentRecord
                            {
                                FileLogicalOffset = keyOffset,
                                Segment = new VirtualFsDataSegment
                                {
                                    DiskOffset = part.StartingOffset + compPhys,
                                    DiskByteLength = (long)diskNumBytes,
                                    Codec = codec,
                                    UncompressedTotalBytes = (long)ramBytes,
                                    SliceOffsetInUncompressed = (long)extOffInUnc,
                                    LogicalLength = (long)numBytes,
                                    SectorPageSize = sectorSize
                                }
                            });
                        }
                    }
                }
            }
        }

        // =========================================================================
        // 4. XFS v4/v5 Parser with BMbt B+tree (format == 3) & XD2B Leaf-Tail Bounds
        // =========================================================================

        private sealed class XfsGeom
        {
            public uint BlockSize;
            public ushort InodeSize;
            public uint AgBlocks;
            public byte InopbLog;
            public byte AgBlkLog;
            public bool HasFtype;
        }

        private static void ParseXfsVolume(DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol)
        {
            if (part.PartitionLength < 4096)
                throw new InvalidDataException("Partition too small for XFS superblock.");

            byte[] sb = RawDiskEngine.ReadBytes(disk, part.StartingOffset, 4096);
            if (sb.Length < 152 || !MatchesAscii(sb, 0, "XFSB"))
                throw new InvalidDataException("XFS superblock magic ('XFSB') not found.");

            uint blockSize = ReadBE32(sb, 4);
            if (blockSize < 512 || blockSize > 65536 || (blockSize & (blockSize - 1)) != 0)
                throw new InvalidDataException("Invalid XFS block size: " + blockSize);

            ulong dblocks = ReadBE64(sb, 8);
            ulong fdblocks = ReadBE64(sb, 144);
            ulong rootIno = ReadBE64(sb, 56);
            uint agBlocks = ReadBE32(sb, 84);
            ushort versionNum = ReadBE16(sb, 100);
            ushort inodeSize = ReadBE16(sb, 104);
            if (inodeSize < 256 || inodeSize > 2048) inodeSize = 512;
            byte inopbLog = sb[123];
            byte agBlkLog = sb[124];
            uint featIncompat = sb.Length >= 220 ? ReadBE32(sb, 216) : 0U;
            bool hasFtype = ((versionNum & 0x000F) == 5 && (featIncompat & 0x01U) != 0) ||
                            ((versionNum & 0x000F) == 5) ||
                            ((versionNum & 0x0200) != 0 && (featIncompat & 0x01U) != 0);

            vol.BlockSize = blockSize;
            vol.TotalBlocks = (long)dblocks;
            vol.FreeBlocks = (long)Math.Min(dblocks, fdblocks);

            var geom = new XfsGeom
            {
                BlockSize = blockSize,
                InodeSize = inodeSize,
                AgBlocks = agBlocks,
                InopbLog = inopbLog,
                AgBlkLog = agBlkLog,
                HasFtype = hasFtype
            };

            var visited = new HashSet<ulong>();
            var root = BuildXfsNodeRecursive(disk, part, geom, rootIno, "/", visited, 0);
            if (root == null)
                throw new InvalidDataException("Unable to read XFS root inode " + rootIno + ".");

            root.Name = "/";
            root.FullPath = "/";
            root.IsDirectory = true;
            SortAndAssignPaths(root, "/");
            vol.SuperblockSummary = string.Format(
                "XFS v{0} ('{1}') | BlockSize={2} B | InodeSize={3} B | RootIno={4} | Read-Only",
                (versionNum & 0x000F) == 5 ? 5 : 4,
                string.IsNullOrEmpty(vol.Label) ? "xfs" : vol.Label,
                blockSize, inodeSize, rootIno);
            vol.RootNode = root;
        }

        private static long ConvertXfsFsbToPhysByteOffset(PartitionEntry part, XfsGeom g, ulong fsb)
        {
            ulong fsbMask = (1UL << g.AgBlkLog) - 1UL;
            ulong physBlock = (g.AgBlkLog > 0 && g.AgBlocks > 0)
                ? ((fsb >> g.AgBlkLog) * g.AgBlocks + (fsb & fsbMask))
                : fsb;
            return part.StartingOffset + (long)(physBlock * g.BlockSize);
        }

        private static long ConvertXfsInoToRelOffset(XfsGeom g, ulong ino)
        {
            if (g.AgBlkLog == 0 || g.InopbLog == 0 || g.AgBlocks == 0)
                return (long)ino * g.InodeSize;
            int totalLog = g.AgBlkLog + g.InopbLog;
            ulong ag = (totalLog < 63) ? (ino >> totalLog) : 0UL;
            ulong agbno = (ino >> g.InopbLog) & ((1UL << g.AgBlkLog) - 1UL);
            ulong idx = ino & ((1UL << g.InopbLog) - 1UL);
            ulong block = ag * g.AgBlocks + agbno;
            return (long)(block * g.BlockSize + idx * g.InodeSize);
        }

        private static void DecodeAndAppendXfsBmbtRecs(
            PartitionEntry part, XfsGeom g, byte[] buf, int recStartOff, int count,
            List<KeyValuePair<long, long>> runs, ref ulong logicalBlockCursor, bool includeSparseHoles)
        {
            for (int i = 0; i < count; i++)
            {
                int rOff = recStartOff + i * 16;
                if (rOff + 16 > buf.Length) break;

                ulong hi = ReadBE64(buf, rOff);
                ulong lo = ReadBE64(buf, rOff + 8);
                bool isUnwritten = (hi >> 63) != 0;
                ulong startFileBlk = (hi >> 9) & 0x3FFFFFFFFFFFFFUL;
                ulong startFsb = ((hi & 0x1FFUL) << 43) | (lo >> 21);
                ulong blockCount = lo & 0x1FFFFFUL;
                if (blockCount == 0) continue;

                if (includeSparseHoles && startFileBlk > logicalBlockCursor)
                {
                    long holeBytes = (long)((startFileBlk - logicalBlockCursor) * g.BlockSize);
                    runs.Add(new KeyValuePair<long, long>(-1L, holeBytes));
                    logicalBlockCursor = startFileBlk;
                }

                long extBytes = (long)(blockCount * g.BlockSize);
                if (isUnwritten)
                {
                    if (includeSparseHoles)
                        runs.Add(new KeyValuePair<long, long>(-1L, extBytes));
                }
                else
                {
                    long physOff = ConvertXfsFsbToPhysByteOffset(part, g, startFsb);
                    if (physOff >= part.StartingOffset && physOff < part.EndOffset)
                        runs.Add(new KeyValuePair<long, long>(physOff, Math.Min(extBytes, part.EndOffset - physOff)));
                }
                logicalBlockCursor = startFileBlk + blockCount;
            }
        }

        private static List<KeyValuePair<long, long>> ResolveXfsForkExtents(
            DiskInfo disk, PartitionEntry part, XfsGeom g, byte[] inodeBuf, int dataForkOff, int forkSizeBytes,
            byte format, uint nextents, long maxLogicalBytes, bool isFileData)
        {
            var runs = new List<KeyValuePair<long, long>>();
            ulong logicalBlockCursor = 0;

            if (format == 2) // XFS_DINODE_FMT_EXTENTS
            {
                int maxInline = Math.Min((int)nextents, (inodeBuf.Length - dataForkOff) / 16);
                DecodeAndAppendXfsBmbtRecs(part, g, inodeBuf, dataForkOff, maxInline, runs, ref logicalBlockCursor, isFileData);
            }
            else if (format == 3 && dataForkOff + 4 <= inodeBuf.Length) // XFS_DINODE_FMT_BTREE (BMbt B+tree)
            {
                ushort level = ReadBE16(inodeBuf, dataForkOff);
                ushort numrecs = ReadBE16(inodeBuf, dataForkOff + 2);
                int availFork = Math.Min(forkSizeBytes, inodeBuf.Length - dataForkOff);
                if (level == 0)
                {
                    int cnt = Math.Min((int)numrecs, (availFork - 4) / 16);
                    DecodeAndAppendXfsBmbtRecs(part, g, inodeBuf, dataForkOff + 4, cnt, runs, ref logicalBlockCursor, isFileData);
                }
                else
                {
                    int maxrecs = (availFork - 4) / 16;
                    int ptrArrayOff = dataForkOff + 4 + maxrecs * 8;
                    int cnt = Math.Min((int)numrecs, maxrecs);
                    var visitedBlocks = new HashSet<ulong>();
                    for (int p = 0; p < cnt && ptrArrayOff + (p + 1) * 8 <= inodeBuf.Length; p++)
                    {
                        ulong childFsb = ReadBE64(inodeBuf, ptrArrayOff + p * 8);
                        WalkXfsBmbtBlock(disk, part, g, childFsb, runs, ref logicalBlockCursor, isFileData, visitedBlocks, 0);
                    }
                }
            }

            if (isFileData && maxLogicalBytes > 0)
            {
                ulong totalFileBlocks = ((ulong)maxLogicalBytes + g.BlockSize - 1UL) / g.BlockSize;
                if (logicalBlockCursor < totalFileBlocks)
                    runs.Add(new KeyValuePair<long, long>(-1L, (long)((totalFileBlocks - logicalBlockCursor) * g.BlockSize)));
            }

            return CoalesceExtents(runs);
        }

        private static void WalkXfsBmbtBlock(
            DiskInfo disk, PartitionEntry part, XfsGeom g, ulong fsb,
            List<KeyValuePair<long, long>> runs, ref ulong logicalBlockCursor, bool includeSparseHoles,
            HashSet<ulong> visited, int depth)
        {
            if (depth > 8 || fsb == 0 || !visited.Add(fsb)) return;
            long physOff = ConvertXfsFsbToPhysByteOffset(part, g, fsb);
            if (physOff < part.StartingOffset || physOff + g.BlockSize > part.EndOffset) return;

            byte[] blk = RawDiskEngine.ReadBytes(disk, physOff, (int)g.BlockSize);
            if (blk.Length < 24) return;

            uint magic = ReadBE32(blk, 0);
            int hdrSize;
            if (magic == 0x424D4150u) hdrSize = 24;      // "BMAP" (v4)
            else if (magic == 0x424D4133u) hdrSize = 72; // "BMA3" (v5)
            else return;

            if (blk.Length < hdrSize) return;
            ushort level = ReadBE16(blk, 4);
            ushort numrecs = ReadBE16(blk, 6);

            if (level == 0)
            {
                int maxLeaf = Math.Min((int)numrecs, (blk.Length - hdrSize) / 16);
                DecodeAndAppendXfsBmbtRecs(part, g, blk, hdrSize, maxLeaf, runs, ref logicalBlockCursor, includeSparseHoles);
            }
            else
            {
                int maxInternal = (blk.Length - hdrSize) / 16;
                int ptrBase = hdrSize + maxInternal * 8;
                int cnt = Math.Min((int)numrecs, maxInternal);
                for (int i = 0; i < cnt && ptrBase + (i + 1) * 8 <= blk.Length; i++)
                {
                    ulong childFsb = ReadBE64(blk, ptrBase + i * 8);
                    WalkXfsBmbtBlock(disk, part, g, childFsb, runs, ref logicalBlockCursor, includeSparseHoles, visited, depth + 1);
                }
            }
        }

        private static VirtualFsNode BuildXfsNodeRecursive(
            DiskInfo disk, PartitionEntry part, XfsGeom g, ulong ino, string name, HashSet<ulong> visited, int depth)
        {
            if (depth > 28 || !visited.Add(ino)) return null;
            long relOff = ConvertXfsInoToRelOffset(g, ino);
            if (relOff < 0 || relOff + g.InodeSize > part.PartitionLength) return null;

            byte[] buf = RawDiskEngine.ReadBytes(disk, part.StartingOffset + relOff, g.InodeSize);
            if (buf.Length < 100 || ReadBE16(buf, 0) != 0x494E) return null; // "IN"

            ushort mode = ReadBE16(buf, 2);
            byte version = buf[4];
            byte format = buf[5];
            byte forkOffUnits = buf[18]; // di_forkoff in 8-byte units (0 = entire rest of inode is data fork)
            uint mtimeSec = ReadBE32(buf, 40);
            long size = (long)ReadBE64(buf, 56);
            uint nextents = ReadBE32(buf, 76);
            int dataForkOff = (version >= 3) ? 176 : 100;
            if (dataForkOff > buf.Length) return null;
            int forkSizeBytes = (forkOffUnits > 0) ? Math.Min(buf.Length - dataForkOff, forkOffUnits * 8) : (buf.Length - dataForkOff);

            bool isDir = (mode & 0xF000U) == 0x4000U;
            bool isSym = (mode & 0xF000U) == 0xA000U;
            var node = new VirtualFsNode
            {
                Name = name,
                IsDirectory = isDir,
                SizeBytes = isDir ? 0 : size,
                ContentLength = isDir ? 0 : size,
                InodeOrObjectId = ino,
                PermissionsString = isSym ? ("l" + FormatUnixMode(mode).Substring(1)) : FormatUnixMode(mode),
                ModifiedUtc = FromUnixSeconds(mtimeSec)
            };

            if (!isDir)
            {
                if (format == 1 && size >= 0)
                {
                    int len = (int)Math.Min(size, forkSizeBytes);
                    byte[] inlineBytes = new byte[Math.Max(0, len)];
                    if (len > 0) Array.Copy(buf, dataForkOff, inlineBytes, 0, len);
                    node.InlineContent = inlineBytes;
                    node.ContentLength = 0;
                }
                else if ((format == 2 || format == 3) && size > 0)
                {
                    var exts = ResolveXfsForkExtents(disk, part, g, buf, dataForkOff, forkSizeBytes, format, nextents, size, true);
                    if (exts.Count > 0)
                    {
                        node.ContentExtents = exts;
                        node.ContentOffset = exts[0].Key >= 0 ? exts[0].Key : 0;
                    }
                }
                else if (size == 0)
                {
                    node.InlineContent = new byte[0];
                }
                return node;
            }

            if (format == 1 && dataForkOff + 6 <= buf.Length)
            {
                byte count = buf[dataForkOff];
                byte i8Count = buf[dataForkOff + 1];
                bool use64 = i8Count > 0;
                int cur = dataForkOff + (use64 ? 10 : 6);
                for (int i = 0; i < count && cur < buf.Length; i++)
                {
                    int namelen = buf[cur++];
                    if (cur + 2 + namelen > buf.Length) break;
                    cur += 2;
                    string childName = Encoding.UTF8.GetString(buf, cur, namelen);
                    cur += namelen;
                    if (g.HasFtype)
                    {
                        if (cur >= buf.Length) break;
                        cur++;
                    }
                    int inoBytes = use64 ? 8 : 4;
                    if (cur + inoBytes > buf.Length) break;
                    ulong childIno = use64 ? ReadBE64(buf, cur) : (ulong)ReadBE32(buf, cur);
                    cur += inoBytes;
                    if (!string.IsNullOrEmpty(childName) && childName != "." && childName != "..")
                    {
                        var childNode = BuildXfsNodeRecursive(disk, part, g, childIno, childName, visited, depth + 1);
                        if (childNode != null) node.Children.Add(childNode);
                    }
                }
            }
            else if ((format == 2 || format == 3) && nextents > 0)
            {
                // In XFS multi-block directories, leaf/free blocks sit at logical offset >= 32 GiB (XFS_DIR2_LEAF_OFFSET).
                // ResolveXfsForkExtents with isFileData=false returns only actual allocated blocks; we filter out leaf/node blocks by magic!
                var dirRuns = ResolveXfsForkExtents(disk, part, g, buf, dataForkOff, forkSizeBytes, format, nextents, Math.Max(g.BlockSize, size), false);
                foreach (var run in dirRuns)
                {
                    if (run.Key < part.StartingOffset || run.Value <= 0) continue;
                    long runCursor = run.Key;
                    long runEnd = Math.Min(part.EndOffset, run.Key + Math.Min(run.Value, 4L * 1048576L));

                    while (runCursor + g.BlockSize <= runEnd)
                    {
                        byte[] blk = RawDiskEngine.ReadBytes(disk, runCursor, (int)g.BlockSize);
                        runCursor += g.BlockSize;
                        if (blk.Length < 16) break;

                        uint magic = ReadBE32(blk, 0);
                        bool isSingleBlockDir = (magic == 0x58443242u || magic == 0x58444233u); // XD2B / XDB3
                        bool isMultiDataBlock = (magic == 0x58443244u || magic == 0x58444433u); // XD2D / XDD3
                        if (!isSingleBlockDir && !isMultiDataBlock)
                            continue; // Skip leaf/free index blocks (XD2L/XDL3/XD2F/XDF3)

                        int hdrSize = (magic == 0x58444233u || magic == 0x58444433u) ? 64 : 16;
                        int dataEnd = blk.Length;
                        if (isSingleBlockDir && blk.Length >= hdrSize + 8)
                        {
                            // Single-block XFS directory ends with xfs_dir2_block_tail_t (8 bytes) preceded by leaf_count * 8 bytes!
                            uint leafCount = ReadBE32(blk, blk.Length - 8);
                            long tailBytes = 8L + (long)leafCount * 8L;
                            if (tailBytes > 0 && tailBytes <= blk.Length - hdrSize)
                                dataEnd = blk.Length - (int)tailBytes;
                        }

                        int pos = hdrSize;
                        while (pos + 8 <= dataEnd)
                        {
                            ushort tag = ReadBE16(blk, pos);
                            if (tag == 0xFFFF)
                            {
                                ushort freeLen = ReadBE16(blk, pos + 2);
                                if (freeLen < 4) break;
                                pos += ((freeLen + 7) / 8) * 8;
                                continue;
                            }
                            if (pos + 11 > dataEnd) break;
                            ulong childIno = ReadBE64(blk, pos);
                            byte nLen = blk[pos + 8];
                            if (nLen == 0 || pos + 9 + nLen > dataEnd) break;
                            string childName = Encoding.UTF8.GetString(blk, pos + 9, nLen);
                            int step = 9 + nLen + (g.HasFtype ? 1 : 0) + 2;
                            step = ((step + 7) / 8) * 8;
                            pos += Math.Max(8, step);

                            if (!string.IsNullOrEmpty(childName) && childName != "." && childName != "..")
                            {
                                var childNode = BuildXfsNodeRecursive(disk, part, g, childIno, childName, visited, depth + 1);
                                if (childNode != null) node.Children.Add(childNode);
                            }
                        }
                    }
                }
            }

            return node;
        }

        // =========================================================================
        // 5. ISO9660 / Joliet / Rock Ridge with Multi-Extent (>4 GiB) File Support
        // =========================================================================

        private static void ParseIso9660Volume(DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol)
        {
            if (part.PartitionLength < 0x8800L)
                throw new InvalidDataException("Partition too small for ISO9660 Primary Volume Descriptor.");

            byte[] pvd = RawDiskEngine.ReadBytes(disk, part.StartingOffset + 0x8000L, (int)Math.Min(16384L, part.PartitionLength - 0x8000L));
            if (pvd.Length < 2048 || pvd[0] != 1 || !MatchesAscii(pvd, 1, "CD001"))
                throw new InvalidDataException("ISO9660 Primary Volume Descriptor ('CD001') not found at +32 KiB.");

            ushort logicalBlockSize = BitConverter.ToUInt16(pvd, 0x80);
            if (logicalBlockSize < 512 || logicalBlockSize > 4096) logicalBlockSize = 2048;
            uint volSpaceBlocks = BitConverter.ToUInt32(pvd, 0x50);
            uint rootLba = BitConverter.ToUInt32(pvd, 0x9C + 2);
            uint rootLen = BitConverter.ToUInt32(pvd, 0x9C + 10);

            bool isJoliet = false;
            for (int off = 2048; off + 2048 <= pvd.Length; off += 2048)
            {
                if (pvd[off] == 255) break;
                if (pvd[off] == 2 && MatchesAscii(pvd, off + 1, "CD001") && pvd[off + 88] == (byte)'%')
                {
                    uint jLba = BitConverter.ToUInt32(pvd, off + 0x9C + 2);
                    uint jLen = BitConverter.ToUInt32(pvd, off + 0x9C + 10);
                    if (jLba >= 16 && jLen >= 34 && (long)jLba * logicalBlockSize < part.PartitionLength)
                    {
                        rootLba = jLba;
                        rootLen = jLen;
                        isJoliet = true;
                        break;
                    }
                }
            }

            vol.BlockSize = logicalBlockSize;
            vol.TotalBlocks = volSpaceBlocks;
            vol.FreeBlocks = 0;

            var root = new VirtualFsNode
            {
                Name = "/",
                FullPath = "/",
                IsDirectory = true,
                InodeOrObjectId = rootLba,
                PermissionsString = "dr-xr-xr-x"
            };

            var visited = new HashSet<uint>();
            ParseIsoDirectoryExtent(disk, part, root, rootLba, rootLen, logicalBlockSize, isJoliet, visited, 0);

            SortAndAssignPaths(root, "/");
            vol.SuperblockSummary = string.Format(
                "ISO9660 {0} ('{1}') | LogicalBlock={2} B | Sectors={3:N0} | Read-Only",
                isJoliet ? "Joliet" : "ECMA-119",
                string.IsNullOrEmpty(vol.Label) ? "CDROM" : vol.Label,
                logicalBlockSize, volSpaceBlocks);
            vol.RootNode = root;
        }

        private static void ParseIsoDirectoryExtent(
            DiskInfo disk, PartitionEntry part, VirtualFsNode parent,
            uint dirLba, uint dirLen, ushort blockSize, bool isJoliet,
            HashSet<uint> visited, int depth)
        {
            if (depth > 24 || dirLen == 0 || !visited.Add(dirLba)) return;
            long relOff = (long)dirLba * blockSize;
            int readLen = (int)Math.Min(2L * 1048576L, Math.Min((long)dirLen, part.PartitionLength - relOff));
            if (relOff < 0 || readLen < 34) return;

            byte[] dir = RawDiskEngine.ReadBytes(disk, part.StartingOffset + relOff, readLen);
            int pos = 0;

            // Multi-extent accumulator for ISO9660 Level 3 files > 4 GiB (flags bit 7 == 0x80)
            VirtualFsNode multiExtentNode = null;

            while (pos < dir.Length)
            {
                byte recLen = dir[pos];
                if (recLen == 0)
                {
                    int nextSec = ((pos / blockSize) + 1) * blockSize;
                    if (nextSec <= pos || nextSec >= dir.Length) break;
                    pos = nextSec;
                    continue;
                }
                if (pos + recLen > dir.Length || recLen < 34) break;

                uint extLba = BitConverter.ToUInt32(dir, pos + 2);
                uint dataLen = BitConverter.ToUInt32(dir, pos + 10);
                byte flags = dir[pos + 25];
                int nameLen = dir[pos + 32];
                if (33 + nameLen > recLen) { pos += recLen; continue; }

                if (nameLen == 1 && (dir[pos + 33] == 0 || dir[pos + 33] == 1))
                {
                    pos += recLen;
                    continue;
                }

                string name = isJoliet && nameLen >= 2
                    ? Encoding.BigEndianUnicode.GetString(dir, pos + 33, nameLen & ~1).TrimEnd('\0')
                    : Encoding.ASCII.GetString(dir, pos + 33, nameLen).TrimEnd('\0');

                int suStart = 33 + nameLen + ((nameLen & 1) == 0 ? 1 : 0);
                if (!isJoliet && suStart + 5 <= recLen)
                {
                    int su = pos + suStart;
                    int recEnd = pos + recLen;
                    var rrName = new StringBuilder();
                    while (su + 4 <= recEnd)
                    {
                        byte suLen = dir[su + 2];
                        if (suLen < 4 || su + suLen > recEnd) break;
                        if (dir[su] == (byte)'N' && dir[su + 1] == (byte)'M' && suLen > 5)
                            rrName.Append(Encoding.UTF8.GetString(dir, su + 5, suLen - 5));
                        su += suLen;
                    }
                    if (rrName.Length > 0) name = rrName.ToString();
                }

                int semiIdx = name.IndexOf(';');
                if (semiIdx > 0) name = name.Substring(0, semiIdx);

                bool isDir = (flags & 0x02) != 0;
                bool hasMoreExtents = !isDir && ((flags & 0x80) != 0);
                long absOff = part.StartingOffset + (long)extLba * blockSize;

                if (!isDir && (multiExtentNode != null || hasMoreExtents))
                {
                    if (multiExtentNode == null || !string.Equals(multiExtentNode.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        multiExtentNode = new VirtualFsNode
                        {
                            Name = name,
                            IsDirectory = false,
                            SizeBytes = 0,
                            InodeOrObjectId = extLba,
                            PermissionsString = "-r--r--r--",
                            ContentOffset = absOff,
                            ContentLength = 0,
                            ContentExtents = new List<KeyValuePair<long, long>>()
                        };
                        parent.Children.Add(multiExtentNode);
                    }

                    if (dataLen > 0 && absOff >= part.StartingOffset && absOff < part.EndOffset)
                    {
                        long clamp = Math.Min((long)dataLen, part.EndOffset - absOff);
                        multiExtentNode.ContentExtents.Add(new KeyValuePair<long, long>(absOff, clamp));
                        multiExtentNode.SizeBytes += clamp;
                        multiExtentNode.ContentLength = multiExtentNode.SizeBytes;
                    }

                    if (!hasMoreExtents)
                    {
                        multiExtentNode.ContentExtents = CoalesceExtents(multiExtentNode.ContentExtents);
                        multiExtentNode = null;
                    }
                    pos += recLen;
                    continue;
                }

                multiExtentNode = null;
                var child = new VirtualFsNode
                {
                    Name = name,
                    IsDirectory = isDir,
                    SizeBytes = isDir ? 0 : (long)dataLen,
                    InodeOrObjectId = extLba,
                    PermissionsString = isDir ? "dr-xr-xr-x" : "-r--r--r--",
                    ContentOffset = isDir ? 0 : absOff,
                    ContentLength = isDir ? 0 : (long)dataLen
                };
                parent.Children.Add(child);

                if (isDir)
                    ParseIsoDirectoryExtent(disk, part, child, extLba, dataLen, blockSize, isJoliet, visited, depth + 1);

                pos += recLen;
            }
        }

        // =========================================================================
        // 6. Apple APFS Container/Volume with Full decmpfs (Zlib / LZVN / LZFSE)
        // =========================================================================

        private sealed class ApfsInodeInfo
        {
            public ulong Ino;
            public ulong ParentId;
            public ulong PrivateId;
            public DateTime ModTime;
            public uint BsdFlags;
            public ushort Mode;
            public ulong UncompressedSize;
            public ulong DstreamSize;
            public bool HasDstream;
            public string Name;
        }

        private sealed class ApfsDirLink
        {
            public ulong ParentId;
            public string Name;
            public ulong ChildId;
            public byte DtType;
            public DateTime DateAdded;
        }

        private sealed class ApfsExtentEntry
        {
            public ulong LogicalAddr;
            public long LengthBytes;
            public ulong PhysBlock;
        }

        private sealed class ApfsDecmpfsInfo
        {
            public uint CompressionType;
            public ulong UncompressedSize;
            public byte[] InlinePayload; // Bytes after 16B decmpfs header
        }

        private sealed class ApfsXattrDstreamRef
        {
            public ulong XattrObjId;
            public ulong SizeBytes;
        }

        private sealed class ApfsParsedVolume
        {
            public string VolumeName;
            public string VolumeUuid;
            public ulong AllocBlocks;
            public bool IsEncrypted;
            public int ParsedInodeCount;
            public int ParsedDirLinkCount;
            public VirtualFsNode RootNode;
        }

        private sealed class ApfsOmapReader
        {
            private readonly DiskInfo _disk;
            private readonly PartitionEntry _part;
            private readonly int _blockSize;
            private readonly ulong _totalBlocks;
            private readonly ulong _rootTreePhys;
            private readonly Dictionary<ulong, ulong> _bestPaddr = new Dictionary<ulong, ulong>();
            private readonly Dictionary<ulong, ulong> _bestXid = new Dictionary<ulong, ulong>();
            private readonly HashSet<ulong> _visitedNodes = new HashSet<ulong>();

            public ApfsOmapReader(DiskInfo disk, PartitionEntry part, int blockSize, ulong totalBlocks, ulong omapPhysBlock)
            {
                _disk = disk;
                _part = part;
                _blockSize = blockSize;
                _totalBlocks = totalBlocks;
                _rootTreePhys = ResolveOmapTreeRoot(omapPhysBlock);
            }

            public bool HasRoot { get { return _rootTreePhys > 0 && _rootTreePhys < _totalBlocks; } }

            private ulong ResolveOmapTreeRoot(ulong omapPhysBlock)
            {
                if (omapPhysBlock == 0 || omapPhysBlock >= _totalBlocks) return 0;
                byte[] blk = ReadApfsBlock(_disk, _part, omapPhysBlock, _blockSize);
                if (blk == null || blk.Length < 0x38) return 0;
                uint objType = BitConverter.ToUInt32(blk, 0x18) & 0xFFFFU;
                if (objType == 0x000BU)
                {
                    ulong treeOid = BitConverter.ToUInt64(blk, 0x30);
                    return (treeOid > 0 && treeOid < _totalBlocks) ? treeOid : 0;
                }
                if (objType == 0x0002U || objType == 0x0003U)
                    return omapPhysBlock;
                return 0;
            }

            public ulong Lookup(ulong targetOid)
            {
                if (targetOid == 0) return 0;
                ulong cached;
                if (_bestPaddr.TryGetValue(targetOid, out cached))
                    return cached;
                if (!HasRoot) return 0;
                SearchNode(_rootTreePhys, targetOid, 0);
                return _bestPaddr.TryGetValue(targetOid, out cached) ? cached : 0;
            }

            private void SearchNode(ulong nodePhys, ulong targetOid, int depth)
            {
                if (depth > 10 || nodePhys == 0 || nodePhys >= _totalBlocks) return;
                byte[] node = ReadApfsBlock(_disk, _part, nodePhys, _blockSize);
                if (node == null || node.Length < 0x38) return;

                ushort btnFlags = BitConverter.ToUInt16(node, 0x20);
                ushort btnLevel = BitConverter.ToUInt16(node, 0x22);
                uint btnNkeys = BitConverter.ToUInt32(node, 0x24);
                ushort tocOff = BitConverter.ToUInt16(node, 0x28);
                ushort tocLen = BitConverter.ToUInt16(node, 0x2A);

                bool isRoot = (btnFlags & 0x0001) != 0;
                bool isFixed = (btnFlags & 0x0004) != 0;
                int hdrLen = ((btnFlags & 0x0010) != 0) ? 24 : 56;
                int tocStart = hdrLen + tocOff;
                int keyAreaStart = tocStart + tocLen;
                int valAreaEnd = isRoot ? (_blockSize - 40) : _blockSize;
                if (tocStart < 24 || keyAreaStart > valAreaEnd || valAreaEnd > node.Length) return;

                int tocEntryLen = isFixed ? 4 : 8;
                int count = (int)Math.Min((long)btnNkeys, (keyAreaStart - tocStart) / tocEntryLen);
                if (count <= 0) return;

                if (btnLevel == 0)
                {
                    if (!_visitedNodes.Add(nodePhys)) return;
                    for (int i = 0; i < count; i++)
                    {
                        int kPos, kLen, vPos, vLen;
                        if (!ReadApfsTocEntry(node, tocStart + i * tocEntryLen, isFixed, 16, 16, keyAreaStart, valAreaEnd, out kPos, out kLen, out vPos, out vLen))
                            continue;
                        if (kLen < 16 || vLen < 16) continue;
                        ulong okOid = BitConverter.ToUInt64(node, kPos);
                        ulong okXid = BitConverter.ToUInt64(node, kPos + 8);
                        uint ovFlags = BitConverter.ToUInt32(node, vPos);
                        ulong ovPaddr = BitConverter.ToUInt64(node, vPos + 8);

                        ulong prevXid;
                        bool hasPrev = _bestXid.TryGetValue(okOid, out prevXid);
                        if (!hasPrev || okXid >= prevXid)
                        {
                            _bestXid[okOid] = okXid;
                            if ((ovFlags & 1U) == 0 && ovPaddr > 0 && ovPaddr < _totalBlocks)
                                _bestPaddr[okOid] = ovPaddr;
                            else
                                _bestPaddr.Remove(okOid);
                        }
                    }
                    return;
                }

                int chosen = -1;
                ulong chosenKeyOid = 0;
                for (int i = 0; i < count; i++)
                {
                    int kPos, kLen, vPos, vLen;
                    if (!ReadApfsTocEntry(node, tocStart + i * tocEntryLen, isFixed, 16, 8, keyAreaStart, valAreaEnd, out kPos, out kLen, out vPos, out vLen))
                        continue;
                    if (kLen < 8 || vLen < 8) continue;
                    ulong kOid = BitConverter.ToUInt64(node, kPos);
                    if (kOid <= targetOid)
                    {
                        chosen = i;
                        chosenKeyOid = kOid;
                    }
                    else break;
                }
                if (chosen < 0) return;

                ulong childPhys = ReadChildBlockFromToc(node, tocStart + chosen * tocEntryLen, isFixed, keyAreaStart, valAreaEnd);
                if (childPhys > 0 && childPhys < _totalBlocks)
                    SearchNode(childPhys, targetOid, depth + 1);

                if (!_bestPaddr.ContainsKey(targetOid) && chosen > 0 && chosenKeyOid == targetOid)
                {
                    ulong altPhys = ReadChildBlockFromToc(node, tocStart + (chosen - 1) * tocEntryLen, isFixed, keyAreaStart, valAreaEnd);
                    if (altPhys > 0 && altPhys < _totalBlocks)
                        SearchNode(altPhys, targetOid, depth + 1);
                }
            }

            private static ulong ReadChildBlockFromToc(byte[] node, int tOff, bool isFixed, int keyAreaStart, int valAreaEnd)
            {
                int kPos, kLen, vPos, vLen;
                if (!ReadApfsTocEntry(node, tOff, isFixed, 16, 8, keyAreaStart, valAreaEnd, out kPos, out kLen, out vPos, out vLen))
                    return 0;
                if (vLen < 8 || vPos + 8 > valAreaEnd) return 0;
                return BitConverter.ToUInt64(node, vPos);
            }
        }

        private static byte[] ReadApfsBlock(DiskInfo disk, PartitionEntry part, ulong blockNum, int blockSize)
        {
            long relOff = (long)blockNum * blockSize;
            if (relOff < 0 || relOff + blockSize > part.PartitionLength)
                return null;
            byte[] buf = RawDiskEngine.ReadBytes(disk, part.StartingOffset + relOff, blockSize);
            return (buf != null && buf.Length == blockSize) ? buf : null;
        }

        private static void AccumulateApfsFletcher64(byte[] buf, int offset, int len, out ulong sum1, out ulong sum2)
        {
            sum1 = 0;
            sum2 = 0;
            if (buf == null || offset < 0 || len < 16 || offset + len > buf.Length) return;
            int end = offset + (len & ~3);
            for (int i = offset + 8; i < end; i += 4)
            {
                sum1 = (sum1 + BitConverter.ToUInt32(buf, i)) % 0xFFFFFFFFUL;
                sum2 = (sum2 + sum1) % 0xFFFFFFFFUL;
            }
        }

        internal static ulong ComputeApfsFletcher64(byte[] buf, int offset, int len)
        {
            if (buf == null || offset < 0 || len < 16 || offset + len > buf.Length) return 0;
            ulong sum1, sum2;
            AccumulateApfsFletcher64(buf, offset, len, out sum1, out sum2);
            ulong ck0 = 0xFFFFFFFFUL - ((sum1 + sum2) % 0xFFFFFFFFUL);
            ulong ck1 = 0xFFFFFFFFUL - ((sum1 + ck0) % 0xFFFFFFFFUL);
            return (ck1 << 32) | ck0;
        }

        internal static bool VerifyApfsFletcher64(byte[] buf, int len)
        {
            return VerifyApfsFletcher64(buf, 0, len);
        }

        internal static bool VerifyApfsFletcher64(byte[] buf, int offset, int len)
        {
            if (buf == null || offset < 0 || len < 16 || offset + len > buf.Length) return false;
            ulong stored = BitConverter.ToUInt64(buf, offset);
            ulong sum1, sum2;
            AccumulateApfsFletcher64(buf, offset, len, out sum1, out sum2);
            if (stored == 0 && (sum1 != 0 || sum2 != 0)) return false;
            ulong ck0 = stored & 0xFFFFFFFFUL;
            ulong ck1 = stored >> 32;
            return ((sum1 + ck0 + ck1) % 0xFFFFFFFFUL) == 0 &&
                   ((sum2 + sum1 + ck0) % 0xFFFFFFFFUL) == 0;
        }

        private static bool ReadApfsTocEntry(
            byte[] node, int tOff, bool isFixed, int fixedKeyLen, int fixedValLen,
            int keyAreaStart, int valAreaEnd,
            out int kPos, out int kLen, out int vPos, out int vLen)
        {
            kPos = kLen = vPos = vLen = 0;
            if (tOff < 0 || tOff + (isFixed ? 4 : 8) > keyAreaStart) return false;

            ushort kRel = BitConverter.ToUInt16(node, tOff);
            ushort vRel;
            if (isFixed)
            {
                vRel = BitConverter.ToUInt16(node, tOff + 2);
                kLen = fixedKeyLen;
                vLen = fixedValLen;
            }
            else
            {
                kLen = BitConverter.ToUInt16(node, tOff + 2);
                vRel = BitConverter.ToUInt16(node, tOff + 4);
                vLen = BitConverter.ToUInt16(node, tOff + 6);
            }

            if (kRel == 0xFFFF || vRel == 0xFFFF || vRel == 0) return false;
            kPos = keyAreaStart + kRel;
            vPos = valAreaEnd - vRel;
            if (kPos < keyAreaStart || kPos + kLen > valAreaEnd) return false;
            if (vPos < keyAreaStart || vPos + vLen > valAreaEnd) return false;
            return true;
        }

        private static DateTime FromUnixNanoseconds(ulong ns)
        {
            if (ns == 0)
                return new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks((long)(ns / 100UL));
            }
            catch
            {
                return new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            }
        }

        private static void ParseApfsVolume(DiskInfo disk, PartitionEntry part, MountedReadOnlyVolume vol)
        {
            if (part.PartitionLength < 4096L)
                throw new InvalidDataException("Partition too small for APFS container.");

            byte[] blk0 = RawDiskEngine.ReadBytes(disk, part.StartingOffset, 4096);
            if (blk0.Length < 0x100)
                throw new InvalidDataException("Short read on APFS block 0.");

            bool isContainer = MatchesAscii(blk0, 0x20, "NXSB");
            bool isDirectVol = MatchesAscii(blk0, 0x20, "APSB");
            if (!isContainer && !isDirectVol)
                throw new InvalidDataException("APFS container ('NXSB') or volume ('APSB') magic not found.");

            int blockSize = 4096;
            if (isContainer)
            {
                uint rawBs = BitConverter.ToUInt32(blk0, 0x24);
                if (rawBs >= 4096U && rawBs <= 65536U && (rawBs & (rawBs - 1U)) == 0U)
                    blockSize = (int)rawBs;
                if (blockSize > blk0.Length && part.PartitionLength >= blockSize)
                    blk0 = RawDiskEngine.ReadBytes(disk, part.StartingOffset, blockSize);
            }

            vol.BlockSize = blockSize;
            ulong totalBlocks = (ulong)(part.PartitionLength / blockSize);
            if (totalBlocks == 0)
                throw new InvalidDataException("APFS container reports 0 blocks.");

            if (isDirectVol)
            {
                byte[] directBlk = (blk0.Length >= blockSize) ? blk0 : ReadApfsBlock(disk, part, 0, blockSize);
                var parsedDirect = ParseSingleApfsVolume(disk, part, directBlk, blockSize, totalBlocks);
                if (parsedDirect == null || parsedDirect.RootNode == null)
                    throw new InvalidDataException("APFS direct volume could not be parsed.");
                FinalizeMountedApfsTree(vol, blockSize, totalBlocks, new List<ApfsParsedVolume> { parsedDirect });
                return;
            }

            var nxsbCandidates = CollectApfsNxsbCandidates(disk, part, blk0, blockSize, totalBlocks);
            List<ApfsParsedVolume> parsedVolumes = null;

            for (int c = 0; c < nxsbCandidates.Count; c++)
            {
                byte[] nxsb = nxsbCandidates[c];
                ulong nxBlockCount = BitConverter.ToUInt64(nxsb, 0x28);
                vol.TotalBlocks = (nxBlockCount > 0 && nxBlockCount < totalBlocks) ? (long)nxBlockCount : (long)totalBlocks;

                var candidateVols = ResolveApfsVolumesFromContainer(disk, part, nxsb, blockSize, totalBlocks);
                if (candidateVols.Count == 0) continue;

                bool anyTree = false;
                for (int v = 0; v < candidateVols.Count; v++)
                {
                    if (candidateVols[v].ParsedInodeCount > 0 || candidateVols[v].ParsedDirLinkCount > 0)
                    {
                        anyTree = true;
                        break;
                    }
                }
                if (anyTree || parsedVolumes == null)
                {
                    parsedVolumes = candidateVols;
                    if (anyTree) break;
                }
            }

            if (parsedVolumes == null || parsedVolumes.Count == 0)
                throw new InvalidDataException("APFS container holds no readable APFS volumes.");

            bool hasAnyContent = false;
            bool anyEncrypted = false;
            for (int v = 0; v < parsedVolumes.Count; v++)
            {
                if (parsedVolumes[v].RootNode != null && (parsedVolumes[v].ParsedInodeCount > 0 || parsedVolumes[v].ParsedDirLinkCount > 0))
                    hasAnyContent = true;
                if (parsedVolumes[v].IsEncrypted)
                    anyEncrypted = true;
            }

            if (!hasAnyContent)
            {
                if (anyEncrypted)
                    throw new NotSupportedException("APFS container is encrypted with FileVault / hardware encryption and cannot be mounted without decryption keys.");
                throw new InvalidDataException("APFS container volumes contained no readable filesystem B-tree entries.");
            }

            FinalizeMountedApfsTree(vol, blockSize, totalBlocks, parsedVolumes);
        }

        private static List<byte[]> CollectApfsNxsbCandidates(DiskInfo disk, PartitionEntry part, byte[] blk0, int blockSize, ulong totalBlocks)
        {
            var candidates = new List<byte[]>();
            var seenXid = new HashSet<ulong>();

            uint descBlocksRaw = BitConverter.ToUInt32(blk0, 0x68);
            ulong descBase = (ulong)BitConverter.ToInt64(blk0, 0x70);
            uint descCount = descBlocksRaw & 0x7FFFFFFFU;

            if ((descBlocksRaw & 0x80000000U) == 0 && descBase > 0 && descBase < totalBlocks && descCount > 0)
            {
                ulong scanBlocks = Math.Min((ulong)descCount, Math.Min(512UL, totalBlocks - descBase));
                const int batchBlocks = 64;
                for (ulong offset = 0; offset < scanBlocks; offset += batchBlocks)
                {
                    int n = (int)Math.Min(batchBlocks, scanBlocks - offset);
                    long diskOff = part.StartingOffset + (long)((descBase + offset) * (ulong)blockSize);
                    byte[] batch = RawDiskEngine.ReadBytes(disk, diskOff, n * blockSize);
                    for (int b = 0; b < n && (b + 1) * blockSize <= batch.Length; b++)
                    {
                        int off = b * blockSize;
                        if (!MatchesAscii(batch, off + 0x20, "NXSB")) continue;
                        if (!VerifyApfsFletcher64(batch, off, blockSize)) continue;
                        byte[] single = new byte[blockSize];
                        Array.Copy(batch, off, single, 0, blockSize);
                        ulong xid = BitConverter.ToUInt64(single, 0x10);
                        if (seenXid.Add(xid))
                            candidates.Add(single);
                    }
                }
            }

            ulong blk0Xid = BitConverter.ToUInt64(blk0, 0x10);
            if (seenXid.Add(blk0Xid))
                candidates.Add(blk0);

            candidates.Sort(delegate(byte[] a, byte[] b)
            {
                ulong xa = BitConverter.ToUInt64(a, 0x10);
                ulong xb = BitConverter.ToUInt64(b, 0x10);
                return xb.CompareTo(xa);
            });
            return candidates;
        }

        internal static bool TryReadApfsVolumeMetadata(
            DiskInfo disk, PartitionEntry part, byte[] header0,
            out string volLabel, out string volUuid, out long volUsedBytes)
        {
            volLabel = string.Empty;
            volUuid = string.Empty;
            volUsedBytes = -1;
            if (disk == null || part == null || header0 == null || header0.Length < 0x100) return false;

            try
            {
                bool isContainer = MatchesAscii(header0, 0x20, "NXSB");
                bool isDirectVol = MatchesAscii(header0, 0x20, "APSB");
                if (!isContainer && !isDirectVol) return false;

                int blockSize = 4096;
                if (isContainer)
                {
                    uint rawBs = BitConverter.ToUInt32(header0, 0x24);
                    if (rawBs >= 4096U && rawBs <= 65536U && (rawBs & (rawBs - 1U)) == 0U)
                        blockSize = (int)rawBs;
                }

                ulong totalBlocks = (ulong)(part.PartitionLength / blockSize);
                if (totalBlocks == 0) return false;

                List<byte[]> apsbBlocks;
                if (isDirectVol)
                {
                    byte[] direct = (header0.Length >= blockSize) ? header0 : ReadApfsBlock(disk, part, 0, blockSize);
                    apsbBlocks = (direct != null) ? new List<byte[]> { direct } : new List<byte[]>();
                }
                else
                {
                    byte[] blk0 = (header0.Length >= blockSize) ? header0 : RawDiskEngine.ReadBytes(disk, part.StartingOffset, (int)Math.Min((long)blockSize, part.PartitionLength));
                    if (blk0.Length < blockSize) return false;
                    var nxsbCandidates = CollectApfsNxsbCandidates(disk, part, blk0, blockSize, totalBlocks);
                    apsbBlocks = new List<byte[]>();
                    for (int c = 0; c < nxsbCandidates.Count; c++)
                    {
                        apsbBlocks = FindApfsVolumeSuperblocks(disk, part, nxsbCandidates[c], blockSize, totalBlocks);
                        if (apsbBlocks.Count > 0) break;
                    }
                }

                if (apsbBlocks.Count == 0) return false;

                ulong sumAlloc = 0;
                string preferredLabel = string.Empty;
                string preferredUuid = string.Empty;
                bool preferredIsSysVol = true;
                for (int i = 0; i < apsbBlocks.Count; i++)
                {
                    byte[] apsb = apsbBlocks[i];
                    if (apsb == null || apsb.Length < 0x3C0) continue;
                    sumAlloc += BitConverter.ToUInt64(apsb, 0x58);

                    int end = 0x2C0;
                    while (end < 0x3C0 && apsb[end] != 0) end++;
                    string name = (end > 0x2C0) ? Encoding.UTF8.GetString(apsb, 0x2C0, end - 0x2C0).Trim() : string.Empty;

                    byte[] uBytes = new byte[16];
                    Array.Copy(apsb, 0xF0, uBytes, 0, 16);
                    bool nonZeroUuid = false;
                    for (int k = 0; k < 16; k++) { if (uBytes[k] != 0) { nonZeroUuid = true; break; } }
                    string uuid = nonZeroUuid ? FormatRfcUuidFromBytes(uBytes) : string.Empty;

                    bool isSysVol =
                        string.Equals(name, "Preboot", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "Recovery", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "VM", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "Update", StringComparison.OrdinalIgnoreCase);

                    if (!string.IsNullOrEmpty(name) && (string.IsNullOrEmpty(preferredLabel) || (preferredIsSysVol && !isSysVol)))
                    {
                        preferredLabel = name;
                        preferredIsSysVol = isSysVol;
                        if (!string.IsNullOrEmpty(uuid)) preferredUuid = uuid;
                    }
                    if (string.IsNullOrEmpty(preferredUuid) && !string.IsNullOrEmpty(uuid))
                        preferredUuid = uuid;
                }

                volLabel = preferredLabel;
                volUuid = preferredUuid;
                if (sumAlloc > 0)
                {
                    long used = (long)(sumAlloc * (ulong)blockSize);
                    if (used > 0 && used <= part.PartitionLength)
                        volUsedBytes = used;
                }
                return !string.IsNullOrEmpty(volLabel) || !string.IsNullOrEmpty(volUuid) || volUsedBytes >= 0;
            }
            catch
            {
                return false;
            }
        }

        private static List<byte[]> FindApfsVolumeSuperblocks(
            DiskInfo disk, PartitionEntry part, byte[] nxsb, int blockSize, ulong totalBlocks)
        {
            var apsbBlocks = new List<byte[]>();
            var seenVolOid = new HashSet<ulong>();

            ulong nxOmapOid = BitConverter.ToUInt64(nxsb, 0xA0);
            var containerOmap = new ApfsOmapReader(disk, part, blockSize, totalBlocks, nxOmapOid);

            uint maxFs = BitConverter.ToUInt32(nxsb, 0xB4);
            if (maxFs == 0 || maxFs > 100U) maxFs = 100U;
            int maxSlot = Math.Min((int)maxFs, (nxsb.Length - 0xB8) / 8);

            for (int i = 0; i < maxSlot; i++)
            {
                ulong fsOid = BitConverter.ToUInt64(nxsb, 0xB8 + i * 8);
                if (fsOid == 0) continue;

                ulong fsPaddr = containerOmap.Lookup(fsOid);
                if (fsPaddr == 0 && fsOid < totalBlocks)
                    fsPaddr = fsOid;
                if (fsPaddr == 0 || fsPaddr >= totalBlocks) continue;

                byte[] apsb = ReadApfsBlock(disk, part, fsPaddr, blockSize);
                if (apsb != null && MatchesAscii(apsb, 0x20, "APSB") && seenVolOid.Add(fsOid))
                    apsbBlocks.Add(apsb);
            }

            if (apsbBlocks.Count == 0)
            {
                ulong dataBase = (ulong)BitConverter.ToInt64(nxsb, 0x78);
                uint dataBlocksRaw = BitConverter.ToUInt32(nxsb, 0x6C);
                var bestByOid = new Dictionary<ulong, byte[]>();
                var ranges = new List<KeyValuePair<ulong, ulong>>();
                if ((dataBlocksRaw & 0x80000000U) == 0 && dataBase > 0 && dataBase < totalBlocks)
                    ranges.Add(new KeyValuePair<ulong, ulong>(dataBase, Math.Min(256UL, totalBlocks - dataBase)));
                ranges.Add(new KeyValuePair<ulong, ulong>(1UL, Math.Min(128UL, totalBlocks - 1UL)));

                foreach (var rng in ranges)
                {
                    const int batchBlocks = 64;
                    for (ulong offset = 0; offset < rng.Value; offset += batchBlocks)
                    {
                        int n = (int)Math.Min(batchBlocks, rng.Value - offset);
                        long diskOff = part.StartingOffset + (long)((rng.Key + offset) * (ulong)blockSize);
                        byte[] batch = RawDiskEngine.ReadBytes(disk, diskOff, n * blockSize);
                        for (int b = 0; b < n && (b + 1) * blockSize <= batch.Length; b++)
                        {
                            int off = b * blockSize;
                            if (!MatchesAscii(batch, off + 0x20, "APSB")) continue;
                            if (!VerifyApfsFletcher64(batch, off, blockSize)) continue;
                            byte[] single = new byte[blockSize];
                            Array.Copy(batch, off, single, 0, blockSize);
                            ulong oOid = BitConverter.ToUInt64(single, 0x08);
                            ulong oXid = BitConverter.ToUInt64(single, 0x10);
                            byte[] existing;
                            if (!bestByOid.TryGetValue(oOid, out existing) || oXid >= BitConverter.ToUInt64(existing, 0x10))
                                bestByOid[oOid] = single;
                        }
                    }
                    if (bestByOid.Count > 0) break;
                }

                foreach (var kv in bestByOid)
                    apsbBlocks.Add(kv.Value);
            }

            return apsbBlocks;
        }

        private static List<ApfsParsedVolume> ResolveApfsVolumesFromContainer(
            DiskInfo disk, PartitionEntry part, byte[] nxsb, int blockSize, ulong totalBlocks)
        {
            var volumes = new List<ApfsParsedVolume>();
            var apsbBlocks = FindApfsVolumeSuperblocks(disk, part, nxsb, blockSize, totalBlocks);
            for (int i = 0; i < apsbBlocks.Count; i++)
            {
                var parsed = ParseSingleApfsVolume(disk, part, apsbBlocks[i], blockSize, totalBlocks);
                if (parsed != null)
                    volumes.Add(parsed);
            }
            return volumes;
        }

        private static ApfsParsedVolume ParseSingleApfsVolume(
            DiskInfo disk, PartitionEntry part, byte[] apsb, int blockSize, ulong totalBlocks)
        {
            if (apsb == null || apsb.Length < 0x3C0 || !MatchesAscii(apsb, 0x20, "APSB"))
                return null;

            int nameEnd = 0x2C0;
            while (nameEnd < 0x3C0 && nameEnd < apsb.Length && apsb[nameEnd] != 0)
                nameEnd++;
            string volName = (nameEnd > 0x2C0) ? Encoding.UTF8.GetString(apsb, 0x2C0, nameEnd - 0x2C0).Trim() : string.Empty;

            byte[] uuidBytes = new byte[16];
            Array.Copy(apsb, 0xF0, uuidBytes, 0, 16);
            string volUuid = FormatRfcUuidFromBytes(uuidBytes);

            ulong allocBlocks = BitConverter.ToUInt64(apsb, 0x58);
            ulong apfsOmapOid = BitConverter.ToUInt64(apsb, 0x80);
            ulong rootTreeOid = BitConverter.ToUInt64(apsb, 0x88);
            ulong fsFlags = BitConverter.ToUInt64(apsb, 0x108);
            bool isEncrypted = (fsFlags & 1UL) == 0;

            var parsed = new ApfsParsedVolume
            {
                VolumeName = volName,
                VolumeUuid = volUuid,
                AllocBlocks = allocBlocks,
                IsEncrypted = isEncrypted
            };

            var volOmap = new ApfsOmapReader(disk, part, blockSize, totalBlocks, apfsOmapOid);
            ulong rootTreePhys = volOmap.Lookup(rootTreeOid);
            if (rootTreePhys == 0 && rootTreeOid > 0 && rootTreeOid < totalBlocks)
                rootTreePhys = rootTreeOid;
            if (rootTreePhys == 0 || rootTreePhys >= totalBlocks)
                return parsed;

            var inodes = new Dictionary<ulong, ApfsInodeInfo>();
            var dirLinks = new List<ApfsDirLink>();
            var extentsByPrivId = new Dictionary<ulong, List<ApfsExtentEntry>>();
            var symlinksByIno = new Dictionary<ulong, string>();
            var decmpfsByIno = new Dictionary<ulong, ApfsDecmpfsInfo>();
            var rsrcInlineByIno = new Dictionary<ulong, byte[]>();
            var rsrcDstreamByIno = new Dictionary<ulong, ApfsXattrDstreamRef>();
            var visitedTreeNodes = new HashSet<ulong>();

            CollectApfsFsTreeNodes(
                disk, part, volOmap, rootTreePhys, blockSize, totalBlocks, false,
                inodes, dirLinks, extentsByPrivId, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno,
                visitedTreeNodes, 0);

            parsed.ParsedInodeCount = inodes.Count;
            parsed.ParsedDirLinkCount = dirLinks.Count;
            if (inodes.Count == 0 && dirLinks.Count == 0)
                return parsed;

            parsed.RootNode = AssembleApfsVolumeTree(
                disk, part, blockSize, inodes, dirLinks, extentsByPrivId, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno);
            return parsed;
        }

        private static string FormatRfcUuidFromBytes(byte[] b)
        {
            if (b == null || b.Length < 16) return string.Empty;
            return string.Format("{0:x2}{1:x2}{2:x2}{3:x2}-{4:x2}{5:x2}-{6:x2}{7:x2}-{8:x2}{9:x2}-{10:x2}{11:x2}{12:x2}{13:x2}{14:x2}{15:x2}",
                b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
        }

        private static void CollectApfsFsTreeNodes(
            DiskInfo disk, PartitionEntry part, ApfsOmapReader volOmap,
            ulong nodePhys, int blockSize, ulong totalBlocks, bool inheritedHashed,
            Dictionary<ulong, ApfsInodeInfo> inodes,
            List<ApfsDirLink> dirLinks,
            Dictionary<ulong, List<ApfsExtentEntry>> extentsByPrivId,
            Dictionary<ulong, string> symlinksByIno,
            Dictionary<ulong, ApfsDecmpfsInfo> decmpfsByIno,
            Dictionary<ulong, byte[]> rsrcInlineByIno,
            Dictionary<ulong, ApfsXattrDstreamRef> rsrcDstreamByIno,
            HashSet<ulong> visitedNodes, int depth)
        {
            if (depth > 12 || visitedNodes.Count >= 16384 || nodePhys == 0 || nodePhys >= totalBlocks) return;
            if (!visitedNodes.Add(nodePhys)) return;

            byte[] node = ReadApfsBlock(disk, part, nodePhys, blockSize);
            if (node == null || node.Length < 0x38) return;

            ushort btnFlags = BitConverter.ToUInt16(node, 0x20);
            ushort btnLevel = BitConverter.ToUInt16(node, 0x22);
            uint btnNkeys = BitConverter.ToUInt32(node, 0x24);
            ushort tocOff = BitConverter.ToUInt16(node, 0x28);
            ushort tocLen = BitConverter.ToUInt16(node, 0x2A);

            bool isRoot = (btnFlags & 0x0001) != 0;
            bool isFixed = (btnFlags & 0x0004) != 0;
            bool isHashed = inheritedHashed || ((btnFlags & 0x0008) != 0);
            int hdrLen = ((btnFlags & 0x0010) != 0) ? 24 : 56;
            int tocStart = hdrLen + tocOff;
            int keyAreaStart = tocStart + tocLen;
            int valAreaEnd = isRoot ? (blockSize - 40) : blockSize;
            if (tocStart < 24 || keyAreaStart > valAreaEnd || valAreaEnd > node.Length) return;

            int tocEntryLen = isFixed ? 4 : 8;
            int count = (int)Math.Min((long)btnNkeys, (keyAreaStart - tocStart) / tocEntryLen);
            if (count <= 0) return;

            if (btnLevel > 0)
            {
                for (int i = 0; i < count; i++)
                {
                    int kPos, kLen, vPos, vLen;
                    if (!ReadApfsTocEntry(node, tocStart + i * tocEntryLen, isFixed, 8, 8, keyAreaStart, valAreaEnd, out kPos, out kLen, out vPos, out vLen))
                        continue;
                    if (vLen < 8) continue;
                    ulong childOid = BitConverter.ToUInt64(node, vPos);
                    ulong childPhys = (volOmap != null) ? volOmap.Lookup(childOid) : 0;
                    if (childPhys == 0 && childOid > 0 && childOid < totalBlocks)
                    {
                        byte[] probe = ReadApfsBlock(disk, part, childOid, blockSize);
                        if (probe != null && VerifyApfsFletcher64(probe, blockSize))
                        {
                            uint ot = BitConverter.ToUInt32(probe, 0x18) & 0xFFFFU;
                            if (ot == 2U || ot == 3U) childPhys = childOid;
                        }
                    }
                    if (childPhys > 0 && childPhys < totalBlocks)
                    {
                        CollectApfsFsTreeNodes(
                            disk, part, volOmap, childPhys, blockSize, totalBlocks, isHashed,
                            inodes, dirLinks, extentsByPrivId, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno,
                            visitedNodes, depth + 1);
                    }
                }
                return;
            }

            for (int i = 0; i < count; i++)
            {
                int kPos, kLen, vPos, vLen;
                if (!ReadApfsTocEntry(node, tocStart + i * tocEntryLen, isFixed, 8, 8, keyAreaStart, valAreaEnd, out kPos, out kLen, out vPos, out vLen))
                    continue;
                if (kLen < 8) continue;

                ulong hdr = BitConverter.ToUInt64(node, kPos);
                ulong objId = hdr & 0x0FFFFFFFFFFFFFFFUL;
                int recType = (int)(hdr >> 60);

                if (recType == 3 && vLen >= 92)
                    ParseApfsInodeRecord(node, objId, vPos, vLen, inodes);
                else if (recType == 9 && kLen >= 11 && vLen >= 18)
                    ParseApfsDirRecord(node, objId, kPos, kLen, vPos, isHashed, dirLinks);
                else if (recType == 8 && kLen >= 16 && vLen >= 24)
                    ParseApfsFileExtentRecord(node, objId, kPos, vPos, extentsByPrivId);
                else if (recType == 4 && kLen >= 11 && vLen >= 4)
                    ParseApfsXattrRecord(node, objId, kPos, kLen, vPos, vLen, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno);
            }
        }

        private static void ParseApfsInodeRecord(byte[] node, ulong objId, int vPos, int vLen, Dictionary<ulong, ApfsInodeInfo> inodes)
        {
            ulong parentId = BitConverter.ToUInt64(node, vPos + 0x00);
            ulong privateId = BitConverter.ToUInt64(node, vPos + 0x08);
            ulong modNs = BitConverter.ToUInt64(node, vPos + 0x18);
            uint bsdFlags = BitConverter.ToUInt32(node, vPos + 0x44);
            ushort mode = BitConverter.ToUInt16(node, vPos + 0x50);
            ulong uncompSize = BitConverter.ToUInt64(node, vPos + 0x54);

            var info = new ApfsInodeInfo
            {
                Ino = objId,
                ParentId = parentId,
                PrivateId = privateId != 0 ? privateId : objId,
                ModTime = FromUnixNanoseconds(modNs),
                BsdFlags = bsdFlags,
                Mode = mode,
                UncompressedSize = uncompSize
            };

            if (vLen >= 96)
            {
                ushort numExts = BitConverter.ToUInt16(node, vPos + 92);
                int descBase = vPos + 96;
                int dataCursor = descBase + numExts * 4;
                if (numExts <= 64 && dataCursor <= vPos + vLen)
                {
                    for (int e = 0; e < numExts; e++)
                    {
                        byte xType = node[descBase + e * 4];
                        ushort xSize = BitConverter.ToUInt16(node, descBase + e * 4 + 2);
                        if (dataCursor + xSize > vPos + vLen) break;

                        if (xType == 4 && xSize > 0)
                            info.Name = Encoding.UTF8.GetString(node, dataCursor, xSize).TrimEnd('\0');
                        else if (xType == 8 && xSize >= 8)
                        {
                            info.DstreamSize = BitConverter.ToUInt64(node, dataCursor);
                            info.HasDstream = true;
                        }
                        dataCursor += (xSize + 7) & ~7;
                    }
                }
            }
            inodes[objId] = info;
        }

        private static void ParseApfsDirRecord(byte[] node, ulong parentId, int kPos, int kLen, int vPos, bool isHashed, List<ApfsDirLink> dirLinks)
        {
            int nameOff;
            int nameLen;

            int hashedLen = (int)(BitConverter.ToUInt32(node, kPos + 8) & 0x3FFU);
            int unhashedLen = BitConverter.ToUInt16(node, kPos + 8);
            if (kLen >= 12 && 12 + hashedLen == kLen) { nameOff = kPos + 12; nameLen = hashedLen; }
            else if (kLen >= 10 && 10 + unhashedLen == kLen) { nameOff = kPos + 10; nameLen = unhashedLen; }
            else if (isHashed && kLen >= 12) { nameOff = kPos + 12; nameLen = Math.Min(kLen - 12, Math.Max(0, hashedLen)); }
            else { nameOff = kPos + 10; nameLen = Math.Min(kLen - 10, Math.Max(0, unhashedLen)); }

            if (nameLen <= 0 || nameOff + nameLen > node.Length) return;
            string name = Encoding.UTF8.GetString(node, nameOff, nameLen).TrimEnd('\0');
            if (string.IsNullOrEmpty(name)) return;

            ulong fileId = BitConverter.ToUInt64(node, vPos + 0);
            ulong dateAdded = BitConverter.ToUInt64(node, vPos + 8);
            ushort drecFlags = BitConverter.ToUInt16(node, vPos + 16);
            byte dtType = (byte)(drecFlags & 0x0F);

            dirLinks.Add(new ApfsDirLink
            {
                ParentId = parentId,
                Name = name,
                ChildId = fileId,
                DtType = dtType,
                DateAdded = FromUnixNanoseconds(dateAdded)
            });
        }

        private static void ParseApfsFileExtentRecord(byte[] node, ulong privId, int kPos, int vPos, Dictionary<ulong, List<ApfsExtentEntry>> extentsByPrivId)
        {
            ulong logicalAddr = BitConverter.ToUInt64(node, kPos + 8);
            ulong lenAndFlags = BitConverter.ToUInt64(node, vPos + 0);
            long lenBytes = (long)(lenAndFlags & 0x00FFFFFFFFFFFFFFUL);
            ulong physBlock = BitConverter.ToUInt64(node, vPos + 8);
            if (lenBytes <= 0) return;

            List<ApfsExtentEntry> list;
            if (!extentsByPrivId.TryGetValue(privId, out list))
            {
                list = new List<ApfsExtentEntry>();
                extentsByPrivId[privId] = list;
            }
            list.Add(new ApfsExtentEntry { LogicalAddr = logicalAddr, LengthBytes = lenBytes, PhysBlock = physBlock });
        }

        private static void ParseApfsXattrRecord(
            byte[] node, ulong ino, int kPos, int kLen, int vPos, int vLen,
            Dictionary<ulong, string> symlinksByIno,
            Dictionary<ulong, ApfsDecmpfsInfo> decmpfsByIno,
            Dictionary<ulong, byte[]> rsrcInlineByIno,
            Dictionary<ulong, ApfsXattrDstreamRef> rsrcDstreamByIno)
        {
            ushort nameLen = BitConverter.ToUInt16(node, kPos + 8);
            if (10 + nameLen > kLen) return;
            string xName = Encoding.UTF8.GetString(node, kPos + 10, nameLen).TrimEnd('\0');
            ushort flags = BitConverter.ToUInt16(node, vPos + 0);
            ushort dataLen = BitConverter.ToUInt16(node, vPos + 2);

            bool isEmbedded = (flags & 0x0002) != 0;
            bool isDstream = (flags & 0x0001) != 0;

            if (isEmbedded && vPos + 4 + dataLen <= node.Length)
            {
                if (xName == "com.apple.fs.symlink" && dataLen > 0)
                {
                    symlinksByIno[ino] = Encoding.UTF8.GetString(node, vPos + 4, dataLen).TrimEnd('\0');
                }
                else if (xName == "com.apple.decmpfs" && dataLen >= 16)
                {
                    int dOff = vPos + 4;
                    if (BitConverter.ToUInt32(node, dOff) != 0x636D7066U) return; // 'fpmc'
                    uint compType = BitConverter.ToUInt32(node, dOff + 4);
                    ulong uncompSize = BitConverter.ToUInt64(node, dOff + 8);
                    int pLen = dataLen - 16;
                    byte[] inl = new byte[Math.Max(0, pLen)];
                    if (pLen > 0) Array.Copy(node, dOff + 16, inl, 0, pLen);
                    decmpfsByIno[ino] = new ApfsDecmpfsInfo
                    {
                        CompressionType = compType,
                        UncompressedSize = uncompSize,
                        InlinePayload = inl
                    };
                }
                else if (xName == "com.apple.ResourceFork" && dataLen > 0)
                {
                    byte[] rf = new byte[dataLen];
                    Array.Copy(node, vPos + 4, rf, 0, dataLen);
                    rsrcInlineByIno[ino] = rf;
                }
            }
            else if (isDstream && xName == "com.apple.ResourceFork" && vLen >= 52 && vPos + 20 <= node.Length)
            {
                // j_xattr_dstream_t: xattr_obj_id(8B) + j_dstream_t(size 8B, alloced 8B, ...)
                ulong xObjId = BitConverter.ToUInt64(node, vPos + 4);
                ulong xSize = BitConverter.ToUInt64(node, vPos + 12);
                if (xObjId > 0 && xSize > 0)
                    rsrcDstreamByIno[ino] = new ApfsXattrDstreamRef { XattrObjId = xObjId, SizeBytes = xSize };
            }
        }

        private static byte[] ReadApfsExtentsIntoMemory(DiskInfo disk, PartitionEntry part, int blockSize, List<ApfsExtentEntry> exts, long totalSize)
        {
            if (exts == null || exts.Count == 0 || totalSize <= 0) return new byte[0];
            int cap = (int)Math.Min(totalSize, 128L * 1048576L);
            var sorted = new List<ApfsExtentEntry>(exts);
            sorted.Sort(delegate(ApfsExtentEntry a, ApfsExtentEntry b) { return a.LogicalAddr.CompareTo(b.LogicalAddr); });

            byte[] buf = new byte[cap];
            for (int i = 0; i < sorted.Count; i++)
            {
                long logStart = (long)sorted[i].LogicalAddr;
                if (logStart >= cap) break;
                int toCopy = (int)Math.Min(sorted[i].LengthBytes, cap - logStart);
                if (toCopy <= 0 || sorted[i].PhysBlock == 0) continue;

                long physOff = part.StartingOffset + (long)(sorted[i].PhysBlock * (ulong)blockSize);
                if (physOff < part.StartingOffset || physOff + toCopy > part.EndOffset) continue;
                byte[] chunk = RawDiskEngine.ReadBytes(disk, physOff, toCopy);
                Array.Copy(chunk, 0, buf, (int)logStart, Math.Min(toCopy, chunk.Length));
            }
            return buf;
        }

        private static VirtualFsNode BuildApfsNodeFromInode(
            DiskInfo disk, PartitionEntry part, int blockSize, ulong ino, string name, byte dtType, DateTime fallbackDate,
            Dictionary<ulong, ApfsInodeInfo> inodes,
            Dictionary<ulong, List<ApfsExtentEntry>> extentsByPrivId,
            Dictionary<ulong, string> symlinksByIno,
            Dictionary<ulong, ApfsDecmpfsInfo> decmpfsByIno,
            Dictionary<ulong, byte[]> rsrcInlineByIno,
            Dictionary<ulong, ApfsXattrDstreamRef> rsrcDstreamByIno)
        {
            ApfsInodeInfo meta;
            inodes.TryGetValue(ino, out meta);

            bool isDir = (meta != null && meta.Mode != 0) ? ((meta.Mode & 0xF000U) == 0x4000U) : (dtType == 4);
            bool isSymlink = (meta != null && meta.Mode != 0) ? ((meta.Mode & 0xF000U) == 0xA000U) : (dtType == 10);
            ushort mode = (meta != null && meta.Mode != 0) ? meta.Mode : (isDir ? (ushort)0x41ED : (ushort)0x81A4);

            var node = new VirtualFsNode
            {
                Name = name,
                IsDirectory = isDir,
                InodeOrObjectId = ino,
                PermissionsString = isSymlink ? ("l" + FormatUnixMode(mode).Substring(1)) : FormatUnixMode(mode),
                ModifiedUtc = (meta != null && meta.ModTime.Year > 1971) ? meta.ModTime : fallbackDate
            };

            if (isDir)
                return node;

            string symTarget;
            if (isSymlink && symlinksByIno.TryGetValue(ino, out symTarget))
            {
                byte[] symBytes = Encoding.UTF8.GetBytes(symTarget);
                node.InlineContent = symBytes;
                node.SizeBytes = symBytes.Length;
                return node;
            }

            ApfsDecmpfsInfo decInfo;
            if (decmpfsByIno.TryGetValue(ino, out decInfo) && decInfo != null)
            {
                node.SizeBytes = (long)Math.Min((ulong)long.MaxValue, decInfo.UncompressedSize);
                node.ContentLength = node.SizeBytes;

                byte[] rsrcInl;
                rsrcInlineByIno.TryGetValue(ino, out rsrcInl);
                ApfsXattrDstreamRef rsrcDs;
                rsrcDstreamByIno.TryGetValue(ino, out rsrcDs);
                List<ApfsExtentEntry> rsrcExts = null;
                if (rsrcDs != null)
                    extentsByPrivId.TryGetValue(rsrcDs.XattrObjId, out rsrcExts);

                ApfsDecmpfsInfo capturedDec = decInfo;
                byte[] capturedInl = rsrcInl;
                ApfsXattrDstreamRef capturedDs = rsrcDs;
                List<ApfsExtentEntry> capturedExts = rsrcExts;

                node.DeferredDecoder = delegate(Func<bool> cancelCheck)
                {
                    if (cancelCheck != null && cancelCheck())
                        throw new OperationCanceledException();
                    return ForeignFsDecompressors.DecompressAppleDecmpfsPayload(
                        capturedDec.CompressionType,
                        capturedDec.UncompressedSize,
                        capturedDec.InlinePayload,
                        0,
                        capturedDec.InlinePayload != null ? capturedDec.InlinePayload.Length : 0,
                        delegate()
                        {
                            if (capturedInl != null) return capturedInl;
                            if (capturedDs != null && capturedExts != null)
                                return ReadApfsExtentsIntoMemory(disk, part, blockSize, capturedExts, (long)capturedDs.SizeBytes);
                            return null;
                        },
                        isHfsPlusResourceFork: false);
                };
                return node;
            }

            ulong privId = (meta != null && meta.PrivateId != 0) ? meta.PrivateId : ino;
            List<ApfsExtentEntry> exts;
            if (!extentsByPrivId.TryGetValue(privId, out exts))
                extentsByPrivId.TryGetValue(ino, out exts);

            long extSum = 0;
            if (exts != null)
            {
                for (int i = 0; i < exts.Count; i++)
                {
                    long end = (long)exts[i].LogicalAddr + exts[i].LengthBytes;
                    if (end > extSum) extSum = end;
                }
            }

            long fileSize = 0;
            if (meta != null && meta.HasDstream) fileSize = (long)meta.DstreamSize;
            else if (meta != null && meta.UncompressedSize > 0) fileSize = (long)meta.UncompressedSize;
            else fileSize = extSum;

            node.SizeBytes = fileSize;
            node.ContentLength = fileSize;

            if (exts != null && exts.Count > 0 && fileSize > 0)
            {
                var sorted = new List<ApfsExtentEntry>(exts);
                sorted.Sort(delegate(ApfsExtentEntry a, ApfsExtentEntry b) { return a.LogicalAddr.CompareTo(b.LogicalAddr); });

                var runs = new List<KeyValuePair<long, long>>();
                long logicalCursor = 0;
                for (int i = 0; i < sorted.Count && logicalCursor < fileSize; i++)
                {
                    long start = (long)sorted[i].LogicalAddr;
                    long len = sorted[i].LengthBytes;
                    if (start > logicalCursor)
                    {
                        long holeLen = Math.Min(start - logicalCursor, fileSize - logicalCursor);
                        if (holeLen > 0)
                        {
                            runs.Add(new KeyValuePair<long, long>(-1L, holeLen));
                            logicalCursor += holeLen;
                        }
                    }

                    long skip = (start < logicalCursor) ? (logicalCursor - start) : 0;
                    long avail = Math.Min(len - skip, fileSize - logicalCursor);
                    if (avail <= 0) continue;

                    if (sorted[i].PhysBlock == 0)
                    {
                        runs.Add(new KeyValuePair<long, long>(-1L, avail));
                    }
                    else
                    {
                        long physOff = part.StartingOffset + (long)(sorted[i].PhysBlock * (ulong)blockSize) + skip;
                        if (physOff >= part.StartingOffset && physOff < part.EndOffset)
                        {
                            long clamped = Math.Min(avail, part.EndOffset - physOff);
                            if (clamped > 0)
                                runs.Add(new KeyValuePair<long, long>(physOff, clamped));
                        }
                    }
                    logicalCursor += avail;
                }

                if (logicalCursor < fileSize)
                    runs.Add(new KeyValuePair<long, long>(-1L, fileSize - logicalCursor));

                if (runs.Count > 0)
                {
                    var coalesced = CoalesceExtents(runs);
                    node.ContentExtents = coalesced;
                    node.ContentOffset = coalesced[0].Key >= 0 ? coalesced[0].Key : 0;
                }
            }
            else if (fileSize == 0)
            {
                node.InlineContent = new byte[0];
            }

            return node;
        }

        private static VirtualFsNode AssembleApfsVolumeTree(
            DiskInfo disk, PartitionEntry part, int blockSize,
            Dictionary<ulong, ApfsInodeInfo> inodes,
            List<ApfsDirLink> dirLinks,
            Dictionary<ulong, List<ApfsExtentEntry>> extentsByPrivId,
            Dictionary<ulong, string> symlinksByIno,
            Dictionary<ulong, ApfsDecmpfsInfo> decmpfsByIno,
            Dictionary<ulong, byte[]> rsrcInlineByIno,
            Dictionary<ulong, ApfsXattrDstreamRef> rsrcDstreamByIno)
        {
            var dirNodes = new Dictionary<ulong, VirtualFsNode>();
            var root = BuildApfsNodeFromInode(
                disk, part, blockSize, 2UL, "/", 4, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                inodes, extentsByPrivId, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno);
            root.Name = "/";
            root.FullPath = "/";
            root.IsDirectory = true;
            dirNodes[2UL] = root;

            foreach (var kv in inodes)
            {
                if (kv.Key <= 4UL) continue;
                if ((kv.Value.Mode & 0xF000U) == 0x4000U)
                {
                    string dName = string.IsNullOrEmpty(kv.Value.Name) ? ("dir_" + kv.Key) : kv.Value.Name;
                    dirNodes[kv.Key] = BuildApfsNodeFromInode(
                        disk, part, blockSize, kv.Key, dName, 4, kv.Value.ModTime,
                        inodes, extentsByPrivId, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno);
                }
            }

            var attachedDirs = new HashSet<ulong>();
            attachedDirs.Add(2UL);
            var attachedNames = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < dirLinks.Count; i++)
            {
                var link = dirLinks[i];
                if (link.ParentId == 1UL || link.ParentId == 3UL || link.ChildId <= 4UL) continue;
                if (string.IsNullOrEmpty(link.Name) || link.Name == "." || link.Name == "..") continue;

                VirtualFsNode parentNode;
                if (!dirNodes.TryGetValue(link.ParentId, out parentNode)) continue;

                string dedup = link.ParentId + ":" + link.Name;
                if (!attachedNames.Add(dedup)) continue;

                VirtualFsNode childDir;
                if (dirNodes.TryGetValue(link.ChildId, out childDir))
                {
                    if (!attachedDirs.Add(link.ChildId)) continue;
                    childDir.Name = link.Name;
                    parentNode.Children.Add(childDir);
                }
                else
                {
                    var childNode = BuildApfsNodeFromInode(
                        disk, part, blockSize, link.ChildId, link.Name, link.DtType, link.DateAdded,
                        inodes, extentsByPrivId, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno);
                    if (childNode.IsDirectory)
                    {
                        dirNodes[link.ChildId] = childNode;
                        attachedDirs.Add(link.ChildId);
                    }
                    parentNode.Children.Add(childNode);
                }
            }

            foreach (var kv in inodes)
            {
                if (kv.Key <= 4UL || kv.Value.ParentId == 1UL || kv.Value.ParentId == 3UL) continue;
                if (string.IsNullOrEmpty(kv.Value.Name)) continue;

                VirtualFsNode parentNode;
                if (!dirNodes.TryGetValue(kv.Value.ParentId, out parentNode)) continue;

                string dedup = kv.Value.ParentId + ":" + kv.Value.Name;
                if (!attachedNames.Add(dedup)) continue;

                VirtualFsNode orphanDir;
                if (dirNodes.TryGetValue(kv.Key, out orphanDir))
                {
                    if (!attachedDirs.Add(kv.Key)) continue;
                    orphanDir.Name = kv.Value.Name;
                    parentNode.Children.Add(orphanDir);
                }
                else
                {
                    var orphanFile = BuildApfsNodeFromInode(
                        disk, part, blockSize, kv.Key, kv.Value.Name, 8, kv.Value.ModTime,
                        inodes, extentsByPrivId, symlinksByIno, decmpfsByIno, rsrcInlineByIno, rsrcDstreamByIno);
                    parentNode.Children.Add(orphanFile);
                }
            }

            return root;
        }

        private static VirtualFsNode CloneApfsNodeShallowTree(VirtualFsNode src)
        {
            var copy = new VirtualFsNode
            {
                Name = src.Name,
                FullPath = src.FullPath,
                IsDirectory = src.IsDirectory,
                SizeBytes = src.SizeBytes,
                InodeOrObjectId = src.InodeOrObjectId,
                PermissionsString = src.PermissionsString,
                ModifiedUtc = src.ModifiedUtc,
                ContentOffset = src.ContentOffset,
                ContentLength = src.ContentLength,
                InlineContent = src.InlineContent,
                ContentExtents = src.ContentExtents,
                Segments = src.Segments,
                DeferredDecoder = src.DeferredDecoder
            };
            for (int i = 0; i < src.Children.Count; i++)
                copy.Children.Add(CloneApfsNodeShallowTree(src.Children[i]));
            return copy;
        }

        private static void MergeApfsEmptyDirectories(VirtualFsNode targetDir, VirtualFsNode sourceDir)
        {
            if (targetDir == null || sourceDir == null || !targetDir.IsDirectory || !sourceDir.IsDirectory) return;
            var targetByName = new Dictionary<string, VirtualFsNode>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < targetDir.Children.Count; i++)
                targetByName[targetDir.Children[i].Name] = targetDir.Children[i];

            for (int i = 0; i < sourceDir.Children.Count; i++)
            {
                var srcChild = sourceDir.Children[i];
                if (srcChild.IsDirectory && (srcChild.Name == "Volumes" || srcChild.Name == ".TempItems")) continue;
                VirtualFsNode existing;
                if (!targetByName.TryGetValue(srcChild.Name, out existing))
                {
                    targetDir.Children.Add(CloneApfsNodeShallowTree(srcChild));
                }
                else if (existing.IsDirectory && srcChild.IsDirectory && existing.Children.Count == 0 && srcChild.Children.Count > 0)
                {
                    for (int k = 0; k < srcChild.Children.Count; k++)
                        existing.Children.Add(CloneApfsNodeShallowTree(srcChild.Children[k]));
                }
            }
        }

        private static void FinalizeMountedApfsTree(
            MountedReadOnlyVolume vol, int blockSize, ulong totalBlocks, List<ApfsParsedVolume> parsedVolumes)
        {
            int primaryIdx = 0;
            int bestScore = -1;
            ulong totalAllocBlocks = 0;
            var volNames = new List<string>();

            for (int i = 0; i < parsedVolumes.Count; i++)
            {
                var pv = parsedVolumes[i];
                totalAllocBlocks += pv.AllocBlocks;
                if (!string.IsNullOrEmpty(pv.VolumeName))
                    volNames.Add(pv.VolumeName);

                if (pv.RootNode == null) continue;
                int score = pv.ParsedInodeCount + pv.ParsedDirLinkCount;
                bool isSysMetaVol =
                    string.Equals(pv.VolumeName, "Preboot", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pv.VolumeName, "Recovery", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pv.VolumeName, "VM", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pv.VolumeName, "Update", StringComparison.OrdinalIgnoreCase);
                if (!isSysMetaVol) score += 100000;
                if (score > bestScore)
                {
                    bestScore = score;
                    primaryIdx = i;
                }
            }

            var primary = parsedVolumes[primaryIdx];
            if (string.IsNullOrEmpty(vol.Label) && !string.IsNullOrEmpty(primary.VolumeName))
                vol.Label = primary.VolumeName;
            if (string.IsNullOrEmpty(vol.UUID) && !string.IsNullOrEmpty(primary.VolumeUuid))
                vol.UUID = primary.VolumeUuid;
            if (vol.TotalBlocks <= 0)
                vol.TotalBlocks = (long)totalBlocks;
            if (totalAllocBlocks > 0 && (ulong)vol.TotalBlocks > totalAllocBlocks)
                vol.FreeBlocks = vol.TotalBlocks - (long)totalAllocBlocks;

            var root = primary.RootNode;
            if (parsedVolumes.Count > 1)
            {
                var volumesDir = new VirtualFsNode
                {
                    Name = "Volumes",
                    IsDirectory = true,
                    PermissionsString = "drwxr-xr-x",
                    InodeOrObjectId = 0xFFFFFF00UL
                };
                var usedVolDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < parsedVolumes.Count; i++)
                {
                    var pv = parsedVolumes[i];
                    if (pv.RootNode == null) continue;
                    if (i != primaryIdx)
                        MergeApfsEmptyDirectories(root, pv.RootNode);

                    string baseName = string.IsNullOrEmpty(pv.VolumeName) ? ("APFS_Volume_" + (i + 1)) : pv.VolumeName;
                    string cleanName = baseName.Replace('/', '_').Replace('\\', '_');
                    string uniqueName = cleanName;
                    int suffix = 2;
                    while (!usedVolDirNames.Add(uniqueName))
                        uniqueName = cleanName + "_" + (suffix++);

                    var volMountNode = CloneApfsNodeShallowTree(pv.RootNode);
                    volMountNode.Name = uniqueName;
                    volMountNode.IsDirectory = true;
                    volumesDir.Children.Add(volMountNode);
                }

                if (volumesDir.Children.Count > 0)
                {
                    bool hasVolumesEntry = false;
                    for (int i = 0; i < root.Children.Count; i++)
                    {
                        if (string.Equals(root.Children[i].Name, "Volumes", StringComparison.OrdinalIgnoreCase))
                        {
                            hasVolumesEntry = true;
                            if (root.Children[i].IsDirectory)
                            {
                                for (int k = 0; k < volumesDir.Children.Count; k++)
                                    root.Children[i].Children.Add(volumesDir.Children[k]);
                            }
                            break;
                        }
                    }
                    if (!hasVolumesEntry)
                        root.Children.Add(volumesDir);
                }
            }

            SortAndAssignPaths(root, "/");
            vol.SuperblockSummary = string.Format(
                "Apple APFS ('{0}') | BlockSize={1} B | Volumes={2} | Inodes={3} | Read-Only",
                string.IsNullOrEmpty(vol.Label) ? (volNames.Count > 0 ? volNames[0] : "APFS") : vol.Label,
                blockSize,
                parsedVolumes.Count,
                primary.ParsedInodeCount);
            vol.RootNode = root;
        }

        // =========================================================================
        // Common Formatting & Endianness Helpers
        // =========================================================================

        private static void SortAndAssignPaths(VirtualFsNode dir, string parentPath, int depth = 0)
        {
            if (depth > 48) return;
            dir.Children.Sort(delegate(VirtualFsNode a, VirtualFsNode b)
            {
                if (a.IsDirectory != b.IsDirectory)
                    return a.IsDirectory ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            foreach (var child in dir.Children)
            {
                child.FullPath = (parentPath == "/") ? ("/" + child.Name) : (parentPath + "/" + child.Name);
                if (child.IsDirectory)
                    SortAndAssignPaths(child, child.FullPath, depth + 1);
            }
        }

        private static bool MatchesAscii(byte[] data, int offset, string text)
        {
            if (offset < 0 || offset + text.Length > data.Length) return false;
            for (int i = 0; i < text.Length; i++)
            {
                if (data[offset + i] != (byte)text[i]) return false;
            }
            return true;
        }

        private static string FormatUnixMode(ushort mode)
        {
            char kind = ((mode & 0xF000) == 0x4000) ? 'd' : '-';
            char[] perms = new char[10];
            perms[0] = kind;
            int[] bits = new int[] { 0x100, 0x080, 0x040, 0x020, 0x010, 0x008, 0x004, 0x002, 0x001 };
            char[] sym = new char[] { 'r', 'w', 'x', 'r', 'w', 'x', 'r', 'w', 'x' };
            for (int i = 0; i < 9; i++)
                perms[i + 1] = ((mode & bits[i]) != 0) ? sym[i] : '-';
            return new string(perms);
        }

        private static DateTime FromUnixSeconds(uint seconds)
        {
            if (seconds == 0)
                return new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
        }

        private static DateTime FromHfsPlusSeconds(uint hfsSeconds)
        {
            if (hfsSeconds == 0)
                return new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(hfsSeconds);
        }

        private static ushort ReadBE16(byte[] data, int offset)
        {
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static short ReadBES16(byte[] data, int offset)
        {
            return unchecked((short)((data[offset] << 8) | data[offset + 1]));
        }

        private static uint ReadBE32(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
        }

        private static ulong ReadBE64(byte[] data, int offset)
        {
            return ((ulong)ReadBE32(data, offset) << 32) | ReadBE32(data, offset + 4);
        }
    }
}
