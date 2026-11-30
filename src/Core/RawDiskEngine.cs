using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WinParted.Interop;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// IEEE 802.3 CRC32 implementation used for UEFI GPT header/entry-array checksums and backup files.
    /// </summary>
    public static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            uint[] t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                t[i] = c;
            }
            return t;
        }

        public static uint Compute(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < length; i++)
                crc = Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }
    }

    /// <summary>
    /// Hardened raw-sector I/O, dynamic 512n/4Kn UEFI GPT + MBR/EBR partition table codec,
    /// VHD/VHDX container guard, spec-compliant filesystem formatters (with CRC32C <c>metadata_csum</c>
    /// for Ext4), and read-only / <c>chkdsk</c> structural verifiers.
    /// Strictly spec-compliant on-disk structures with zero synthetic metadata overlays or unchecksummed superblock pokes.
    /// </summary>
    public static class RawDiskEngine
    {
        private const ulong GPT_SIGNATURE = 0x5452415020494645UL; // "EFI PART"

        private const uint EXT4_FEATURE_COMPAT_HAS_JOURNAL = 0x0004u;
        private const uint EXT4_FEATURE_INCOMPAT_FILETYPE = 0x0002u;
        private const uint EXT4_FEATURE_INCOMPAT_EXTENTS = 0x0040u;
        private const uint EXT4_FEATURE_INCOMPAT_64BIT = 0x0080u;
        private const uint EXT4_FEATURE_INCOMPAT_CSUM_SEED = 0x2000u;
        private const uint EXT4_FEATURE_RO_COMPAT_SPARSE_SUPER = 0x0001u;
        private const uint EXT4_FEATURE_RO_COMPAT_LARGE_FILE = 0x0002u;
        private const uint EXT4_FEATURE_RO_COMPAT_GDT_CSUM = 0x0010u;
        private const uint EXT4_FEATURE_RO_COMPAT_EXTRA_ISIZE = 0x0040u;
        private const uint EXT4_FEATURE_RO_COMPAT_METADATA_CSUM = 0x0400u;

        public static FileStream OpenVirtualImageReadWriteStream(DiskInfo disk)
        {
            if (disk == null || !disk.IsVirtualImage || string.IsNullOrEmpty(disk.BackingFilePath))
                throw new InvalidOperationException("Disk is not a file-backed virtual image.");
            if (disk.VhdFormat == VhdContainerFormat.DynamicVhd ||
                disk.VhdFormat == VhdContainerFormat.DifferencingVhd ||
                disk.VhdFormat == VhdContainerFormat.Vhdx)
            {
                throw new NotSupportedException(
                    "Direct raw file writes on Dynamic/Differencing VHD or VHDX containers are blocked to prevent BAT corruption. Attach via 'Device -> Attach Virtual Disk (VHD/VHDX)...' instead.");
            }
            return new FileStream(disk.BackingFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        }

        public static byte[] ReadBytes(DiskInfo disk, long offset, int length)
        {
            if (disk == null || length <= 0 || offset < 0)
                return new byte[0];

            if (disk.IsVirtualImage && !string.IsNullOrEmpty(disk.BackingFilePath))
            {
                if (disk.VhdFormat == VhdContainerFormat.DynamicVhd ||
                    disk.VhdFormat == VhdContainerFormat.DifferencingVhd ||
                    disk.VhdFormat == VhdContainerFormat.Vhdx)
                {
                    throw new NotSupportedException("Raw sector reads on unattached Dynamic VHD / VHDX are disabled.");
                }

                using (var fs = new FileStream(disk.BackingFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long maxLimit = Math.Min(fs.Length, disk.TotalSizeBytes > 0 ? disk.TotalSizeBytes : fs.Length);
                    if (offset >= maxLimit) return new byte[0];
                    int toRead = (int)Math.Min(length, maxLimit - offset);
                    byte[] buf = new byte[toRead];
                    fs.Seek(offset, SeekOrigin.Begin);
                    int total = 0;
                    while (total < toRead)
                    {
                        int n = fs.Read(buf, total, toRead - total);
                        if (n <= 0) break;
                        total += n;
                    }
                    if (total < toRead)
                    {
                        byte[] trimmed = new byte[total];
                        Array.Copy(buf, 0, trimmed, 0, total);
                        return trimmed;
                    }
                    return buf;
                }
            }

            return Win32DiskInterop.ReadRawDiskSectors(disk.DevicePath, disk.DiskNumber, offset, length, disk.LogicalSectorSize);
        }

        public static void WriteBytes(DiskInfo disk, long offset, byte[] data)
        {
            if (disk == null || data == null || data.Length == 0)
                return;
            if (offset < 0 || (disk.TotalSizeBytes > 0 && offset + data.Length > disk.TotalSizeBytes))
            {
                throw new ArgumentOutOfRangeException("offset", string.Format(
                    "Write [0x{0:X}..0x{1:X}) exceeds disk payload boundary (0x{2:X}).",
                    offset, offset + data.Length, disk.TotalSizeBytes));
            }

            if (disk.IsVirtualImage && !string.IsNullOrEmpty(disk.BackingFilePath))
            {
                using (var fs = OpenVirtualImageReadWriteStream(disk))
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.Write(data, 0, data.Length);
                    Win32DiskInterop.FlushFileStreamToDisk(fs);
                }
                if (disk.VhdFormat == VhdContainerFormat.FixedVhd)
                    VhdContainerHelper.EnsureFixedVhdFooterPreserved(disk);
                return;
            }

            Win32DiskInterop.WriteRawDiskSectors(disk.DevicePath, disk.DiskNumber, offset, data, disk.LogicalSectorSize);
        }

        /// <summary>
        /// Opens a virtual disk image (<c>.img</c>, <c>.bin</c>, or Fixed <c>.vhd</c>).
        /// Rejects Dynamic/Differencing VHD and VHDX from raw file sector access so BAT structures can never be corrupted,
        /// and excludes the 512-byte Fixed VHD <c>"conectix"</c> footer from <see cref="DiskInfo.TotalSizeBytes"/>.
        /// </summary>
        public static DiskInfo LoadVirtualDisk(string filePath, int diskNumber, int logicalSectorSizeOverride = 0)
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists)
                throw new FileNotFoundException("Virtual disk image not found.", filePath);

            long payloadBytes;
            byte[] footerBuf;
            string vhdDesc;
            VhdContainerFormat vhdFmt;
            VhdContainerHelper.InspectDiskImageFile(
                filePath, out vhdFmt, out payloadBytes, out footerBuf, out vhdDesc);

            if (vhdFmt == VhdContainerFormat.DynamicVhd ||
                vhdFmt == VhdContainerFormat.DifferencingVhd ||
                vhdFmt == VhdContainerFormat.Vhdx)
            {
                throw new NotSupportedException(
                    vhdDesc + " Raw sector access on sparse/block-mapped virtual disks would corrupt container allocation tables. " +
                    "Use 'Device -> Attach Virtual Disk (VHD/VHDX)...' (elevated) to mount it through Windows virtdisk.sys.");
            }

            Guid vhdUniqueId = Guid.Empty;
            if (footerBuf != null && footerBuf.Length >= 84)
            {
                byte[] g = new byte[16];
                Array.Copy(footerBuf, 68, g, 0, 16);
                vhdUniqueId = new Guid(g);
            }

            int secSize = logicalSectorSizeOverride > 0 ? logicalSectorSizeOverride : DetectVirtualImageSectorSize(filePath, payloadBytes);

            var disk = new DiskInfo
            {
                DiskNumber = diskNumber,
                DevicePath = filePath,
                BackingFilePath = filePath,
                IsVirtualImage = true,
                VhdFormat = vhdFmt,
                RawFileLengthBytes = fi.Length,
                FixedVhdFooterBytes = footerBuf,
                Model = Path.GetFileName(filePath),
                Vendor = "WinParted",
                BusTypeName = vhdFmt == VhdContainerFormat.FixedVhd ? "Fixed VHD Image (.vhd)" : "Virtual Image (.img)",
                FirmwareRevision = "2.0",
                SerialNumber = vhdUniqueId != Guid.Empty
                    ? vhdUniqueId.ToString("N").Substring(0, 16).ToUpperInvariant()
                    : ("VIMG-" + Math.Abs(filePath.ToUpperInvariant().GetHashCode()).ToString("X8")),
                TotalSizeBytes = payloadBytes,
                LogicalSectorSize = secSize,
                PhysicalSectorSize = Math.Max(4096, secSize),
                CanRawRead = true,
                IsSystemDisk = false
            };

            ParseDiskPartitionTable(disk);
            foreach (var p in disk.Partitions)
            {
                p.EnsureInstanceId(disk.MbrSignature);
                if (!p.IsExtendedContainer)
                    InspectPartitionSuperblock(disk, p);
            }

            return disk;
        }

        private static int DetectVirtualImageSectorSize(string filePath, long payloadBytes)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int toRead = (int)Math.Min(8192L, Math.Min(fs.Length, payloadBytes));
                    if (toRead < 512) return 512;
                    byte[] head = new byte[toRead];
                    int r = fs.Read(head, 0, toRead);
                    if (r >= 512 + 92 && BitConverter.ToUInt64(head, 512) == GPT_SIGNATURE)
                        return 512;
                    if (r >= 4096 + 92 && BitConverter.ToUInt64(head, 4096) == GPT_SIGNATURE)
                        return 4096;
                }
            }
            catch { }
            return 512;
        }

        public static DiskInfo CreateBlankVirtualDisk(string filePath, long sizeBytes, PartitionTableStyle style, int logicalSectorSize = 512)
        {
            int sec = (logicalSectorSize == 4096 || logicalSectorSize == 2048 || logicalSectorSize == 1024) ? logicalSectorSize : 512;
            long alignedSize = Math.Max(4L * 1048576L, ByteFormatter.AlignUp(sizeBytes, sec));
            bool isFixedVhd = string.Equals(Path.GetExtension(filePath), ".vhd", StringComparison.OrdinalIgnoreCase);

            byte[] createdFooter = null;
            if (isFixedVhd)
            {
                createdFooter = VhdContainerHelper.CreateBlankFixedVhdFile(filePath, alignedSize, Guid.NewGuid());
            }
            else
            {
                if (File.Exists(filePath)) File.Delete(filePath);
                using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    fs.SetLength(alignedSize);
                }
            }

            var disk = new DiskInfo
            {
                DiskNumber = 99,
                DevicePath = filePath,
                BackingFilePath = filePath,
                IsVirtualImage = true,
                VhdFormat = isFixedVhd ? VhdContainerFormat.FixedVhd : VhdContainerFormat.RawImg,
                RawFileLengthBytes = isFixedVhd ? (alignedSize + VhdContainerHelper.VHD_FOOTER_SIZE) : alignedSize,
                FixedVhdFooterBytes = createdFooter,
                Model = Path.GetFileName(filePath),
                Vendor = "WinParted",
                BusTypeName = isFixedVhd ? "Fixed VHD Image (.vhd)" : "Virtual Image (.img)",
                TotalSizeBytes = alignedSize,
                LogicalSectorSize = sec,
                PhysicalSectorSize = Math.Max(4096, sec),
                PartitionStyle = style,
                GptDiskGuid = Guid.NewGuid(),
                MbrSignature = (uint)(Guid.NewGuid().GetHashCode() | 0x01000001),
                CanRawRead = true,
                MaxPartitions = style == PartitionTableStyle.GPT ? 128 : 128
            };

            if (style == PartitionTableStyle.GPT || style == PartitionTableStyle.MBR)
                WritePartitionTable(disk);

            return LoadVirtualDisk(filePath, disk.DiskNumber, sec);
        }

        /// <summary>
        /// Generates a 128 MiB GPT virtual disk with 100% genuine, spec-compliant filesystems:
        /// #1 EFI System (FAT32), #2 Data (exFAT), #3 Linux Root (Ext4 with CRC32C <c>metadata_csum</c>),
        /// and #4 Linux Swap (<c>SWAPSPACE2</c>) + trailing unallocated space.
        /// </summary>
        public static DiskInfo CreateDemoVirtualDisk(string filePath, int diskNumber = 90)
        {
            ReadOnlyFileSystemMountEngine.PurgeDiskOverlaysAndCache(diskNumber);
            if (File.Exists(filePath)) File.Delete(filePath);
            long totalSize = 128L * 1048576L;
            using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                fs.SetLength(totalSize);
            }

            var disk = new DiskInfo
            {
                DiskNumber = diskNumber,
                DevicePath = filePath,
                BackingFilePath = filePath,
                IsVirtualImage = true,
                Model = "WinParted Sandbox Multi-OS Disk (128 MiB)",
                Vendor = "WinParted",
                BusTypeName = "Virtual Image (.img)",
                TotalSizeBytes = totalSize,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 4096,
                PartitionStyle = PartitionTableStyle.GPT,
                GptDiskGuid = new Guid("a1b2c3d4-1122-4455-8899-aabbccddeeff"),
                MbrSignature = 0x57505444,
                CanRawRead = true,
                MaxPartitions = 128
            };

            long miB = 1048576L;
            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = diskNumber,
                PartitionNumber = 1,
                StartingOffset = 1 * miB,
                PartitionLength = 36 * miB,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 4096,
                FileSystem = FileSystemType.EfiSystem,
                PartitionName = "EFI system partition",
                Label = "ESP",
                GptTypeGuid = GptPartitionTypeGuids.EfiSystem,
                GptPartitionGuid = Guid.NewGuid(),
                FlagsSummary = "boot, esp"
            });

            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = diskNumber,
                PartitionNumber = 2,
                StartingOffset = 37 * miB,
                PartitionLength = 24 * miB,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 4096,
                FileSystem = FileSystemType.exFAT,
                PartitionName = "Basic data partition",
                Label = "SharedData",
                GptTypeGuid = GptPartitionTypeGuids.BasicData,
                GptPartitionGuid = Guid.NewGuid(),
                FlagsSummary = "msftdata"
            });

            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = diskNumber,
                PartitionNumber = 3,
                StartingOffset = 61 * miB,
                PartitionLength = 24 * miB,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 4096,
                FileSystem = FileSystemType.Ext4,
                PartitionName = "Linux filesystem",
                Label = "linux-root",
                GptTypeGuid = GptPartitionTypeGuids.LinuxFilesystem,
                GptPartitionGuid = Guid.NewGuid()
            });

            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = diskNumber,
                PartitionNumber = 4,
                StartingOffset = 85 * miB,
                PartitionLength = 8 * miB,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 4096,
                FileSystem = FileSystemType.LinuxSwap,
                PartitionName = "Linux swap",
                Label = "swap",
                GptTypeGuid = GptPartitionTypeGuids.LinuxSwap,
                GptPartitionGuid = Guid.NewGuid()
            });

            foreach (var p in disk.Partitions)
                p.EnsureInstanceId(disk.MbrSignature);

            WritePartitionTable(disk);

            foreach (var p in disk.Partitions)
                WriteFileSystemHeader(disk, p);

            return LoadVirtualDisk(filePath, diskNumber, 512);
        }

        public static void PopulatePhysicalGptHeaderBounds(DiskInfo disk)
        {
            if (disk == null || disk.IsVirtualImage || !disk.CanRawRead || disk.PartitionStyle != PartitionTableStyle.GPT)
                return;

            int sec = Math.Max(512, disk.LogicalSectorSize);
            byte[] lba1 = Win32DiskInterop.ReadRawDiskSectors(disk.DevicePath, disk.DiskNumber, sec, sec, sec);
            if (lba1 == null || lba1.Length < 92 || BitConverter.ToUInt64(lba1, 0) != GPT_SIGNATURE)
                return;

            uint headerSize = BitConverter.ToUInt32(lba1, 12);
            if (headerSize < 92 || headerSize > (uint)sec)
                headerSize = 92;

            uint savedCrc = BitConverter.ToUInt32(lba1, 16);
            byte[] copy = new byte[headerSize];
            Array.Copy(lba1, 0, copy, 0, (int)headerSize);
            Array.Clear(copy, 16, 4);
            uint calcCrc = Crc32.Compute(copy, 0, (int)headerSize);

            disk.GptFirstUsableLba = (long)BitConverter.ToUInt64(lba1, 40);
            disk.GptLastUsableLba = (long)BitConverter.ToUInt64(lba1, 48);
            disk.GptPrimaryEntriesLba = (long)BitConverter.ToUInt64(lba1, 72);
            int numEnt = BitConverter.ToInt32(lba1, 80);
            int entSz = BitConverter.ToInt32(lba1, 84);
            if (numEnt > 0) disk.GptEntryCount = numEnt;
            if (entSz >= 128 && (entSz & (entSz - 1)) == 0) disk.GptEntrySize = entSz;
            disk.GptCrcValid = (savedCrc == calcCrc);
        }

        /// <summary>
        /// Parses GPT (supporting dynamic 512 B through 4096 B logical sectors and arbitrary <c>PartitionEntryLBA</c>)
        /// or MBR + EBR linked-list chains (via <see cref="MbrEbrCodec"/>).
        /// </summary>
        public static void ParseDiskPartitionTable(DiskInfo disk)
        {
            if (disk == null) return;
            disk.Partitions.Clear();
            int sec = Math.Max(512, disk.LogicalSectorSize);

            byte[] head = ReadBytes(disk, 0, 2 * sec);
            if (head.Length < 512)
            {
                disk.PartitionStyle = PartitionTableStyle.Unknown;
                return;
            }

            bool hasMbrSig = head[510] == 0x55 && head[511] == 0xAA;
            disk.MbrSignature = BitConverter.ToUInt32(head, 440);

            bool isProtectiveMbr = false;
            if (hasMbrSig)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (head[446 + i * 16 + 4] == 0xEE)
                    {
                        isProtectiveMbr = true;
                        break;
                    }
                }
            }

            // Check GPT Header at LBA 1 (offset = 1 * LogicalSectorSize)
            if (head.Length >= sec + 92 && BitConverter.ToUInt64(head, sec) == GPT_SIGNATURE)
            {
                disk.PartitionStyle = PartitionTableStyle.GPT;
                uint headerSize = BitConverter.ToUInt32(head, sec + 12);
                if (headerSize < 92 || headerSize > (uint)sec) headerSize = 92;
                uint savedHeaderCrc = BitConverter.ToUInt32(head, sec + 16);

                byte[] headerCopy = new byte[headerSize];
                Array.Copy(head, sec, headerCopy, 0, (int)headerSize);
                Array.Clear(headerCopy, 16, 4);
                uint calcHeaderCrc = Crc32.Compute(headerCopy, 0, (int)headerSize);

                disk.GptFirstUsableLba = (long)BitConverter.ToUInt64(head, sec + 40);
                disk.GptLastUsableLba = (long)BitConverter.ToUInt64(head, sec + 48);

                byte[] gBytes = new byte[16];
                Array.Copy(head, sec + 56, gBytes, 0, 16);
                disk.GptDiskGuid = new Guid(gBytes);

                ulong entriesStartLba = BitConverter.ToUInt64(head, sec + 72);
                int numEntries = BitConverter.ToInt32(head, sec + 80);
                int entrySize = BitConverter.ToInt32(head, sec + 84);
                uint savedArrayCrc = BitConverter.ToUInt32(head, sec + 88);

                if (numEntries <= 0 || numEntries > 4096) numEntries = 128;
                if (entrySize < 128 || entrySize > 4096 || (entrySize & (entrySize - 1)) != 0) entrySize = 128;

                disk.GptPrimaryEntriesLba = (long)entriesStartLba;
                disk.GptEntryCount = numEntries;
                disk.GptEntrySize = entrySize;
                disk.MaxPartitions = numEntries;

                int arrayByteLen = numEntries * entrySize;
                byte[] entriesBuf = ReadBytes(disk, (long)entriesStartLba * sec, arrayByteLen);
                uint calcArrayCrc = entriesBuf.Length == arrayByteLen
                    ? Crc32.Compute(entriesBuf, 0, arrayByteLen)
                    : 0u;

                bool backupValid = VerifyBackupGptMatchesPrimary(disk, sec, numEntries, entrySize, calcArrayCrc);
                disk.GptCrcValid = (savedHeaderCrc == calcHeaderCrc) && (savedArrayCrc == calcArrayCrc) && backupValid;

                int partNum = 1;
                for (int i = 0; i < numEntries && (i + 1) * entrySize <= entriesBuf.Length; i++)
                {
                    int off = i * entrySize;
                    byte[] typeBytes = new byte[16];
                    Array.Copy(entriesBuf, off, typeBytes, 0, 16);
                    Guid typeGuid = new Guid(typeBytes);
                    if (typeGuid == Guid.Empty) continue;

                    byte[] partBytes = new byte[16];
                    Array.Copy(entriesBuf, off + 16, partBytes, 0, 16);
                    Guid partGuid = new Guid(partBytes);

                    ulong firstLba = BitConverter.ToUInt64(entriesBuf, off + 32);
                    ulong lastLba = BitConverter.ToUInt64(entriesBuf, off + 40);
                    ulong attrs = BitConverter.ToUInt64(entriesBuf, off + 48);
                    string name = Encoding.Unicode.GetString(entriesBuf, off + 56, Math.Min(72, entrySize - 56)).TrimEnd('\0');

                    if (lastLba < firstLba) continue;

                    var entry = new PartitionEntry
                    {
                        DiskNumber = disk.DiskNumber,
                        PartitionNumber = partNum++,
                        StartingOffset = (long)(firstLba * (ulong)sec),
                        PartitionLength = (long)((lastLba - firstLba + 1UL) * (ulong)sec),
                        LogicalSectorSize = sec,
                        PhysicalSectorSize = disk.PhysicalSectorSize,
                        GptTypeGuid = typeGuid,
                        GptPartitionGuid = partGuid,
                        PartitionInstanceId = partGuid,
                        GptAttributes = attrs,
                        PartitionName = name,
                        FileSystem = Win32DiskInterop.GuessFsFromGptType(typeGuid),
                        FlagsSummary = Win32DiskInterop.FormatGptFlags(typeGuid, attrs),
                        UUID = partGuid.ToString("D")
                    };
                    entry.EnsureInstanceId(0);
                    disk.Partitions.Add(entry);
                }

                DetectVirtualVolumeManagers(disk);
                return;
            }

            if (hasMbrSig && !isProtectiveMbr)
            {
                MbrEbrCodec.ParseMbrAndEbrChain(disk, delegate(long off, int len) { return ReadBytes(disk, off, len); });
                DetectVirtualVolumeManagers(disk);
                return;
            }

            disk.PartitionStyle = PartitionTableStyle.RAW;
        }

        private static bool VerifyBackupGptMatchesPrimary(DiskInfo disk, int sec, int numEntries, int entrySize, uint primaryArrayCrc)
        {
            try
            {
                long totalSectors = disk.TotalSizeBytes / sec;
                long backupHdrLba = totalSectors - 1L;
                if (backupHdrLba <= 2L) return false;

                byte[] bHdr = ReadBytes(disk, backupHdrLba * sec, sec);
                if (bHdr.Length < 92 || BitConverter.ToUInt64(bHdr, 0) != GPT_SIGNATURE)
                    return false;

                uint headerSize = BitConverter.ToUInt32(bHdr, 12);
                if (headerSize < 92 || headerSize > (uint)sec) headerSize = 92;
                uint savedHdrCrc = BitConverter.ToUInt32(bHdr, 16);
                byte[] bCopy = new byte[headerSize];
                Array.Copy(bHdr, 0, bCopy, 0, (int)headerSize);
                Array.Clear(bCopy, 16, 4);
                if (Crc32.Compute(bCopy, 0, (int)headerSize) != savedHdrCrc)
                    return false;

                ulong backupEntriesLba = BitConverter.ToUInt64(bHdr, 72);
                uint bSavedArrCrc = BitConverter.ToUInt32(bHdr, 88);
                if (bSavedArrCrc != primaryArrayCrc)
                    return false;

                byte[] bArr = ReadBytes(disk, (long)backupEntriesLba * sec, numEntries * entrySize);
                return bArr.Length == numEntries * entrySize && Crc32.Compute(bArr, 0, bArr.Length) == primaryArrayCrc;
            }
            catch
            {
                return false;
            }
        }

        private static void DetectVirtualVolumeManagers(DiskInfo disk)
        {
            for (int i = 0; i < disk.Partitions.Count; i++)
            {
                PartitionEntry p = disk.Partitions[i];
                if (disk.PartitionStyle == PartitionTableStyle.MBR)
                {
                    if (p.MbrPartitionType == 0x42) disk.IsDynamicDisk = true;
                    else if (p.MbrPartitionType == 0xFD) disk.IsRaidDisk = true;
                }
                else if (disk.PartitionStyle == PartitionTableStyle.GPT)
                {
                    if (p.GptTypeGuid == GptPartitionTypeGuids.LdmMetadata || p.GptTypeGuid == GptPartitionTypeGuids.LdmData)
                        disk.IsDynamicDisk = true;
                    else if (p.GptTypeGuid == GptPartitionTypeGuids.StorageSpaces)
                        disk.IsStorageSpacesDisk = true;
                    else if (p.GptTypeGuid == GptPartitionTypeGuids.LinuxRaid || p.GptTypeGuid == GptPartitionTypeGuids.IntelRst || p.GptTypeGuid == GptPartitionTypeGuids.AppleRaid)
                        disk.IsRaidDisk = true;
                }
            }
        }

        /// <summary>
        /// Pre-flight layout safety validator parameterized dynamically by <c>disk.LogicalSectorSize</c>
        /// and <c>disk.GetGptEntryArraySectors()</c> (supporting 512n, 512e, and 4Kn drives, plus MBR+EBR chains).
        /// </summary>
        public static bool ValidatePartitionTable(DiskInfo disk, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (disk == null)
            {
                errorMessage = "Disk is null.";
                return false;
            }
            int sec = Math.Max(512, disk.LogicalSectorSize);
            if (disk.TotalSizeBytes < 65536)
            {
                errorMessage = "Disk size is too small for a valid partition table.";
                return false;
            }

            if (disk.PartitionStyle == PartitionTableStyle.MBR)
            {
                try
                {
                    MbrEbrCodec.NormalizeMbrTopology(disk);
                    foreach (var p in disk.Partitions)
                    {
                        if (p.PartitionLength <= 0) continue;
                        if (p.EndOffset > disk.TotalSizeBytes)
                        {
                            errorMessage = string.Format("Partition #{0} extends past end of disk ({1} > {2}).",
                                p.PartitionNumber, p.EndOffset, disk.TotalSizeBytes);
                            return false;
                        }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    return false;
                }
            }

            if (disk.PartitionStyle == PartitionTableStyle.GPT)
            {
                int maxEntries = disk.GptEntryCount > 0 ? disk.GptEntryCount : 128;
                int entrySectors = disk.GetGptEntryArraySectors();
                long primEntriesLba = disk.GptPrimaryEntriesLba >= 2L ? disk.GptPrimaryEntriesLba : 2L;
                long minFirstUsable = (primEntriesLba + entrySectors) * sec;
                long totalSectors = disk.TotalSizeBytes / sec;
                long maxLastUsableEnd = (totalSectors - 1L - entrySectors) * sec;

                var active = disk.Partitions
                    .Where(p => !p.IsUnallocated && !p.IsExtendedContainer && p.PartitionLength > 0)
                    .OrderBy(p => p.StartingOffset)
                    .ToList();

                if (active.Count > maxEntries)
                {
                    errorMessage = string.Format("GPT partition table supports at most {0} entries (attempted {1}).", maxEntries, active.Count);
                    return false;
                }

                var seenGuids = new HashSet<Guid>();
                for (int i = 0; i < active.Count; i++)
                {
                    var p = active[i];
                    if ((p.StartingOffset % sec) != 0 || (p.PartitionLength % sec) != 0)
                    {
                        errorMessage = string.Format("Partition #{0} is not aligned to LogicalSectorSize ({1} B).", p.PartitionNumber, sec);
                        return false;
                    }
                    if (p.StartingOffset < minFirstUsable)
                    {
                        errorMessage = string.Format(
                            "Partition #{0} starts at 0x{1:X}, encroaching on Primary GPT header/entries (minimum usable 0x{2:X}).",
                            p.PartitionNumber, p.StartingOffset, minFirstUsable);
                        return false;
                    }
                    if (p.EndOffset > maxLastUsableEnd)
                    {
                        errorMessage = string.Format(
                            "Partition #{0} ends at 0x{1:X}, encroaching on Backup GPT header/entries (maximum usable end 0x{2:X}).",
                            p.PartitionNumber, p.EndOffset, maxLastUsableEnd);
                        return false;
                    }
                    if (i > 0 && active[i - 1].EndOffset > p.StartingOffset)
                    {
                        errorMessage = string.Format("Partition #{0} (ends 0x{1:X}) overlaps with Partition #{2} (starts 0x{3:X}).",
                            active[i - 1].PartitionNumber, active[i - 1].EndOffset, p.PartitionNumber, p.StartingOffset);
                        return false;
                    }
                    if (p.GptPartitionGuid != Guid.Empty && !seenGuids.Add(p.GptPartitionGuid))
                    {
                        errorMessage = string.Format("Duplicate GPT Partition GUID {0} detected.", p.GptPartitionGuid);
                        return false;
                    }
                }
                return true;
            }

            return true;
        }

        public static bool VerifyDiskPartitionTableIntegrity(DiskInfo disk, out string report)
        {
            var sb = new StringBuilder();
            int sec = Math.Max(512, disk.LogicalSectorSize);
            long totalSectors = disk.TotalSizeBytes / sec;

            byte[] mbr = ReadBytes(disk, 0, sec);
            if (mbr.Length < 512 || mbr[510] != 0x55 || mbr[511] != 0xAA)
            {
                report = "Missing 0x55AA boot signature in LBA 0.";
                return false;
            }

            if (disk.PartitionStyle == PartitionTableStyle.MBR)
            {
                string valErr;
                bool ok = ValidatePartitionTable(disk, out valErr);
                if (!ok)
                {
                    report = valErr;
                    return false;
                }

                // Also re-parse on-disk EBR chain to verify every EBR sector has 0x55AA and exact relative LBA links
                var verifyClone = new DiskInfo
                {
                    DiskNumber = disk.DiskNumber,
                    TotalSizeBytes = disk.TotalSizeBytes,
                    LogicalSectorSize = sec,
                    PhysicalSectorSize = disk.PhysicalSectorSize
                };
                MbrEbrCodec.ParseMbrAndEbrChain(verifyClone, delegate(long off, int len) { return ReadBytes(disk, off, len); });
                int expectedActive = disk.Partitions.Count(p => !p.IsExtendedContainer && p.PartitionLength > 0);
                int parsedActive = verifyClone.Partitions.Count(p => !p.IsExtendedContainer && p.PartitionLength > 0);
                if (expectedActive != parsedActive)
                {
                    report = string.Format("MBR/EBR chain count mismatch (expected {0} partitions, parsed {1}).", expectedActive, parsedActive);
                    return false;
                }

                report = string.Format("MBR + EBR chain verified ({0} partition(s), sector={1} B).", parsedActive, sec);
                return true;
            }

            if (disk.PartitionStyle != PartitionTableStyle.GPT)
            {
                report = "Disk is RAW/unpartitioned.";
                return true;
            }

            bool hasProt = false;
            for (int i = 0; i < 4; i++)
            {
                if (mbr[446 + i * 16 + 4] == 0xEE) { hasProt = true; break; }
            }
            if (!hasProt)
            {
                report = "Protective MBR (0xEE) missing at LBA 0.";
                return false;
            }

            byte[] pHdr = ReadBytes(disk, sec, sec);
            if (pHdr.Length < 92 || BitConverter.ToUInt64(pHdr, 0) != GPT_SIGNATURE)
            {
                report = "Primary GPT header signature missing at LBA 1.";
                return false;
            }
            uint hdrSize = BitConverter.ToUInt32(pHdr, 12);
            if (hdrSize < 92 || hdrSize > (uint)sec) hdrSize = 92;
            uint pSavedHdrCrc = BitConverter.ToUInt32(pHdr, 16);
            byte[] pHdrCopy = new byte[hdrSize];
            Array.Copy(pHdr, 0, pHdrCopy, 0, (int)hdrSize);
            Array.Clear(pHdrCopy, 16, 4);
            uint pCalcHdrCrc = Crc32.Compute(pHdrCopy, 0, (int)hdrSize);
            if (pSavedHdrCrc != pCalcHdrCrc)
            {
                report = string.Format("Primary GPT header CRC32 mismatch (saved 0x{0:X8} != computed 0x{1:X8}).", pSavedHdrCrc, pCalcHdrCrc);
                return false;
            }

            ulong primEntLba = BitConverter.ToUInt64(pHdr, 72);
            int numEntries = BitConverter.ToInt32(pHdr, 80);
            int entrySize = BitConverter.ToInt32(pHdr, 84);
            uint pSavedArrCrc = BitConverter.ToUInt32(pHdr, 88);
            int arrayBytes = numEntries * entrySize;
            int arraySectors = (arrayBytes + sec - 1) / sec;

            byte[] pArr = ReadBytes(disk, (long)primEntLba * sec, arrayBytes);
            uint pCalcArrCrc = pArr.Length == arrayBytes ? Crc32.Compute(pArr, 0, pArr.Length) : 0u;
            if (pArr.Length != arrayBytes || pSavedArrCrc != pCalcArrCrc)
            {
                report = string.Format("Primary GPT entry array CRC32 mismatch (saved 0x{0:X8} != computed 0x{1:X8}).", pSavedArrCrc, pCalcArrCrc);
                return false;
            }

            long backupHdrLba = totalSectors - 1L;
            byte[] bHdr = ReadBytes(disk, backupHdrLba * sec, sec);
            if (bHdr.Length < 92 || BitConverter.ToUInt64(bHdr, 0) != GPT_SIGNATURE)
            {
                report = "Backup GPT header signature missing at Last LBA.";
                return false;
            }
            uint bSavedHdrCrc = BitConverter.ToUInt32(bHdr, 16);
            byte[] bHdrCopy = new byte[hdrSize];
            Array.Copy(bHdr, 0, bHdrCopy, 0, (int)hdrSize);
            Array.Clear(bHdrCopy, 16, 4);
            uint bCalcHdrCrc = Crc32.Compute(bHdrCopy, 0, (int)hdrSize);
            if (bSavedHdrCrc != bCalcHdrCrc)
            {
                report = "Backup GPT header CRC32 mismatch.";
                return false;
            }

            ulong backupEntLba = BitConverter.ToUInt64(bHdr, 72);
            if ((long)backupEntLba != backupHdrLba - arraySectors)
            {
                report = string.Format("Backup GPT PartitionEntryLBA ({0}) does not equal LastLBA - {1}.", backupEntLba, arraySectors);
                return false;
            }

            byte[] bArr = ReadBytes(disk, (long)backupEntLba * sec, arrayBytes);
            uint bCalcArrCrc = bArr.Length == arrayBytes ? Crc32.Compute(bArr, 0, bArr.Length) : 0u;
            uint bSavedArrCrc = BitConverter.ToUInt32(bHdr, 88);
            if (bArr.Length != arrayBytes || bSavedArrCrc != bCalcArrCrc || bCalcArrCrc != pCalcArrCrc)
            {
                report = "Backup GPT entry array CRC32 mismatch or out of sync with Primary array.";
                return false;
            }

            string layoutErr;
            if (!ValidatePartitionTable(disk, out layoutErr))
            {
                report = layoutErr;
                return false;
            }

            sb.AppendFormat("GPT Primary & Backup headers and {0}-entry ({1} sector) arrays verified (CRC32=0x{2:X8}).",
                numEntries, arraySectors, pCalcArrCrc);
            report = sb.ToString();
            return true;
        }

        public static void RecoverGptFromBackup(DiskInfo disk)
        {
            if (!disk.IsVirtualImage)
                throw new InvalidOperationException("RecoverGptFromBackup raw write is restricted to Virtual Disk images.");

            int sec = Math.Max(512, disk.LogicalSectorSize);
            long totalSectors = disk.TotalSizeBytes / sec;
            long backupHdrLba = totalSectors - 1L;

            byte[] bHdr = ReadBytes(disk, backupHdrLba * sec, sec);
            if (bHdr.Length < 92 || BitConverter.ToUInt64(bHdr, 0) != GPT_SIGNATURE)
                throw new InvalidDataException("Backup GPT header is missing or invalid.");

            uint hdrSize = BitConverter.ToUInt32(bHdr, 12);
            if (hdrSize < 92 || hdrSize > (uint)sec) hdrSize = 92;
            uint savedCrc = BitConverter.ToUInt32(bHdr, 16);
            byte[] bCopy = new byte[hdrSize];
            Array.Copy(bHdr, 0, bCopy, 0, (int)hdrSize);
            Array.Clear(bCopy, 16, 4);
            if (Crc32.Compute(bCopy, 0, (int)hdrSize) != savedCrc)
                throw new InvalidDataException("Backup GPT header CRC32 is also corrupted.");

            int numEntries = BitConverter.ToInt32(bHdr, 80);
            int entrySize = BitConverter.ToInt32(bHdr, 84);
            uint arrCrc = BitConverter.ToUInt32(bHdr, 88);
            ulong backupArrLba = BitConverter.ToUInt64(bHdr, 72);
            int arrayBytes = numEntries * entrySize;

            byte[] bArr = ReadBytes(disk, (long)backupArrLba * sec, arrayBytes);
            if (bArr.Length != arrayBytes || Crc32.Compute(bArr, 0, bArr.Length) != arrCrc)
                throw new InvalidDataException("Backup GPT partition entry array CRC32 is corrupted.");

            long firstUsable = BitConverter.ToInt64(bHdr, 40);
            long lastUsable = BitConverter.ToInt64(bHdr, 48);
            byte[] gBytes = new byte[16];
            Array.Copy(bHdr, 56, gBytes, 0, 16);
            Guid diskGuid = new Guid(gBytes);

            byte[] restoredPrimaryHdr = BuildGptHeader(sec, 1L, backupHdrLba, firstUsable, lastUsable, diskGuid, 2L, numEntries, entrySize, arrCrc);
            WriteBytes(disk, 2L * sec, bArr);
            WriteBytes(disk, sec, restoredPrimaryHdr);

            ParseDiskPartitionTable(disk);
            foreach (var p in disk.Partitions)
            {
                if (!p.IsExtendedContainer)
                    InspectPartitionSuperblock(disk, p);
            }
        }

        /// <summary>
        /// Writes a complete MBR+EBR or GPT partition table with strict two-phase cache barriers:
        /// For GPT: (1) Backup Entry Array -> Backup Header -> Flush, then (2) Primary Entry Array -> Primary Header -> PMBR -> Flush.
        /// For MBR: (1) EBR chain tail-to-head -> Flush, then (2) LBA 0 MBR -> Flush.
        /// </summary>
        public static void WritePartitionTable(DiskInfo disk, Action<long, byte[]> customWriter = null, Action customFlush = null)
        {
            string valErr;
            if (!ValidatePartitionTable(disk, out valErr))
                throw new InvalidOperationException("Partition table safety check failed: " + valErr);

            int sec = Math.Max(512, disk.LogicalSectorSize);
            long totalSectors = disk.TotalSizeBytes / sec;

            if (disk.IsVirtualImage && customWriter == null && !string.IsNullOrEmpty(disk.BackingFilePath))
            {
                using (FileStream fs = OpenVirtualImageReadWriteStream(disk))
                {
                    WritePartitionTableCore(
                        disk,
                        sec,
                        totalSectors,
                        delegate(long off, int len)
                        {
                            if (off + len > fs.Length) return new byte[0];
                            byte[] r = new byte[len];
                            fs.Seek(off, SeekOrigin.Begin);
                            fs.Read(r, 0, len);
                            return r;
                        },
                        delegate(long off, byte[] data)
                        {
                            fs.Seek(off, SeekOrigin.Begin);
                            fs.Write(data, 0, data.Length);
                        },
                        delegate() { Win32DiskInterop.FlushFileStreamToDisk(fs); });
                }

                if (disk.VhdFormat == VhdContainerFormat.FixedVhd)
                    VhdContainerHelper.EnsureFixedVhdFooterPreserved(disk);
                return;
            }

            Action<long, byte[]> writeFn = customWriter ?? delegate(long off, byte[] data) { WriteBytes(disk, off, data); };
            Action flushFn = customFlush ?? delegate()
            {
                if (!disk.IsVirtualImage && !string.IsNullOrEmpty(disk.DevicePath))
                    Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
            };

            WritePartitionTableCore(
                disk,
                sec,
                totalSectors,
                delegate(long off, int len) { return ReadBytes(disk, off, len); },
                writeFn,
                flushFn);
        }

        private static void WritePartitionTableCore(
            DiskInfo disk,
            int sec,
            long totalSectors,
            Func<long, int, byte[]> readFn,
            Action<long, byte[]> writeFn,
            Action flushFn)
        {
            if (disk.PartitionStyle == PartitionTableStyle.MBR)
            {
                MbrEbrCodec.WriteMbrAndEbrChain(disk, readFn, writeFn, flushFn);
                // Clear stale Primary GPT signature at LBA 1 if converting from GPT to MBR
                bool lba1Used = disk.Partitions.Any(p => p.StartingOffset <= sec && p.EndOffset > sec);
                if (!lba1Used && totalSectors > 2)
                {
                    writeFn(sec, new byte[sec]);
                    if (flushFn != null) flushFn();
                }
                return;
            }

            if (disk.PartitionStyle == PartitionTableStyle.RAW)
                return;

            // GPT Two-Phase Barrier Commit (dynamic 512 B .. 4096 B LogicalSectorSize)
            if (disk.GptDiskGuid == Guid.Empty)
                disk.GptDiskGuid = Guid.NewGuid();

            int numEntries = disk.GptEntryCount > 0 ? disk.GptEntryCount : 128;
            int entrySize = disk.GptEntrySize >= 128 ? disk.GptEntrySize : 128;
            int arrayByteLen = ((numEntries * entrySize + sec - 1) / sec) * sec;
            int entryArraySectors = arrayByteLen / sec;

            long primaryEntriesLba = disk.GptPrimaryEntriesLba >= 2L ? disk.GptPrimaryEntriesLba : 2L;
            long minFirstUsableLba = primaryEntriesLba + entryArraySectors;
            long oneMiBLba = Math.Max(minFirstUsableLba, 1048576L / sec);

            var parts = disk.Partitions
                .Where(p => !p.IsUnallocated && !p.IsExtendedContainer && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .Take(numEntries)
                .ToList();

            long firstUsableLba = disk.GptFirstUsableLba >= minFirstUsableLba
                ? disk.GptFirstUsableLba
                : minFirstUsableLba;
            if (parts.Count > 0)
            {
                long lowestPartStartLba = parts[0].StartingOffset / sec;
                if (lowestPartStartLba < firstUsableLba && lowestPartStartLba >= minFirstUsableLba)
                    firstUsableLba = lowestPartStartLba;
            }

            long backupHeaderLba = totalSectors - 1L;
            long backupEntriesLba = backupHeaderLba - entryArraySectors;
            long lastUsableLba = Math.Max(firstUsableLba, backupEntriesLba - 1L);

            disk.GptEntryCount = numEntries;
            disk.GptEntrySize = entrySize;
            disk.GptPrimaryEntriesLba = primaryEntriesLba;
            disk.GptFirstUsableLba = firstUsableLba;
            disk.GptLastUsableLba = lastUsableLba;

            byte[] entries = new byte[arrayByteLen];
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p.GptTypeGuid == Guid.Empty)
                    p.GptTypeGuid = GptPartitionTypeGuids.ForFileSystem(p.FileSystem);
                if (p.GptPartitionGuid == Guid.Empty)
                    p.GptPartitionGuid = p.PartitionInstanceId != Guid.Empty ? p.PartitionInstanceId : Guid.NewGuid();
                p.PartitionInstanceId = p.GptPartitionGuid;
                p.PartitionNumber = i + 1;

                int eOff = i * entrySize;
                p.GptTypeGuid.ToByteArray().CopyTo(entries, eOff);
                p.GptPartitionGuid.ToByteArray().CopyTo(entries, eOff + 16);
                ulong firstLba = (ulong)(p.StartingOffset / sec);
                ulong lastLba = (ulong)((p.StartingOffset + p.PartitionLength) / sec - 1L);
                BitConverter.GetBytes(firstLba).CopyTo(entries, eOff + 32);
                BitConverter.GetBytes(lastLba).CopyTo(entries, eOff + 40);
                BitConverter.GetBytes(p.GptAttributes).CopyTo(entries, eOff + 48);

                string pName = p.PartitionName ?? string.Empty;
                if (pName.Length > 36) pName = pName.Substring(0, 36);
                byte[] nameBytes = Encoding.Unicode.GetBytes(pName);
                Array.Copy(nameBytes, 0, entries, eOff + 56, Math.Min(nameBytes.Length, 72));
            }

            uint entriesCrc = Crc32.Compute(entries, 0, numEntries * entrySize);

            byte[] pmbr = new byte[sec];
            BitConverter.GetBytes(disk.MbrSignature != 0 ? disk.MbrSignature : 0u).CopyTo(pmbr, 440);
            int pOff = 446;
            pmbr[pOff + 1] = 0x00; pmbr[pOff + 2] = 0x02; pmbr[pOff + 3] = 0x00;
            pmbr[pOff + 4] = 0xEE;
            pmbr[pOff + 5] = 0xFF; pmbr[pOff + 6] = 0xFF; pmbr[pOff + 7] = 0xFF;
            BitConverter.GetBytes(1u).CopyTo(pmbr, pOff + 8);
            uint pmbrSectors = (uint)Math.Min((long)uint.MaxValue, totalSectors - 1L);
            BitConverter.GetBytes(pmbrSectors).CopyTo(pmbr, pOff + 12);
            pmbr[510] = 0x55;
            pmbr[511] = 0xAA;

            byte[] primaryHdr = BuildGptHeader(sec, 1L, backupHeaderLba, firstUsableLba, lastUsableLba, disk.GptDiskGuid, primaryEntriesLba, numEntries, entrySize, entriesCrc);
            byte[] backupHdr = BuildGptHeader(sec, backupHeaderLba, 1L, firstUsableLba, lastUsableLba, disk.GptDiskGuid, backupEntriesLba, numEntries, entrySize, entriesCrc);

            // Phase 1 Barrier: Backup Entries -> Backup Header -> Flush!
            if (backupEntriesLba > minFirstUsableLba)
            {
                writeFn(backupEntriesLba * sec, entries);
                writeFn(backupHeaderLba * sec, backupHdr);
                if (flushFn != null) flushFn();
            }

            // Phase 2 Barrier: Primary Entries -> Primary Header -> Protective MBR -> Flush!
            writeFn(primaryEntriesLba * sec, entries);
            writeFn(sec, primaryHdr);
            writeFn(0L, pmbr);
            if (flushFn != null) flushFn();

            disk.GptCrcValid = true;
        }

        private static byte[] BuildGptHeader(
            int sectorSize,
            long currentLba,
            long backupLba,
            long firstUsable,
            long lastUsable,
            Guid diskGuid,
            long entriesStartLba,
            int numEntries,
            int entrySize,
            uint entriesCrc)
        {
            byte[] hdr = new byte[sectorSize];
            BitConverter.GetBytes(GPT_SIGNATURE).CopyTo(hdr, 0);
            BitConverter.GetBytes(0x00010000u).CopyTo(hdr, 8);
            BitConverter.GetBytes(92u).CopyTo(hdr, 12);
            BitConverter.GetBytes(0u).CopyTo(hdr, 16);
            BitConverter.GetBytes(0u).CopyTo(hdr, 20);
            BitConverter.GetBytes(currentLba).CopyTo(hdr, 24);
            BitConverter.GetBytes(backupLba).CopyTo(hdr, 32);
            BitConverter.GetBytes(firstUsable).CopyTo(hdr, 40);
            BitConverter.GetBytes(lastUsable).CopyTo(hdr, 48);
            diskGuid.ToByteArray().CopyTo(hdr, 56);
            BitConverter.GetBytes(entriesStartLba).CopyTo(hdr, 72);
            BitConverter.GetBytes(numEntries).CopyTo(hdr, 80);
            BitConverter.GetBytes(entrySize).CopyTo(hdr, 84);
            BitConverter.GetBytes(entriesCrc).CopyTo(hdr, 88);

            uint hdrCrc = Crc32.Compute(hdr, 0, 92);
            BitConverter.GetBytes(hdrCrc).CopyTo(hdr, 16);
            return hdr;
        }

        // =========================================================================
        // Genuine On-Disk Superblock Inspector (Strictly Native Signatures Only)
        // =========================================================================

        public static void InspectPartitionSuperblock(DiskInfo disk, PartitionEntry part)
        {
            if (part == null || part.IsUnallocated || part.IsExtendedContainer || part.PartitionLength < 4096)
                return;
            if (!disk.IsVirtualImage && !disk.CanRawRead)
                return;

            FileSystemType priorGuessedFs = part.FileSystem;
            int probeSize = (int)Math.Min(131072L, part.PartitionLength);
            byte[] data;
            try
            {
                data = ReadBytes(disk, part.StartingOffset, probeSize);
            }
            catch
            {
                part.FileSystem = priorGuessedFs;
                return;
            }
            if (data.Length < 512)
            {
                part.FileSystem = priorGuessedFs;
                return;
            }

            // 1. BitLocker ("-FVE-FS-" at +3)
            if (MatchesAscii(data, 3, "-FVE-FS-"))
            {
                part.FileSystem = FileSystemType.BitLocker;
                part.IsBitLockerEncrypted = true;
                return;
            }

            // 2. NTFS ("NTFS    " at +3 with valid BPB geometry)
            if (MatchesAscii(data, 3, "NTFS    ") &&
                BitConverter.ToUInt16(data, 0x0B) >= 512 &&
                data[0x0D] > 0 &&
                data[0x40] != 0 &&
                data[0x44] != 0)
            {
                part.FileSystem = part.GptTypeGuid == GptPartitionTypeGuids.WindowsRecovery
                    ? FileSystemType.WindowsRecovery
                    : FileSystemType.NTFS;
                ulong serial = BitConverter.ToUInt64(data, 0x48);
                part.UUID = serial.ToString("X16");
                NtfsFormatter.TryReadNtfsVolumeLabel(disk, part, data);
                return;
            }

            // 3. exFAT ("EXFAT   " at +3)
            if (MatchesAscii(data, 3, "EXFAT   "))
            {
                part.FileSystem = FileSystemType.exFAT;
                uint serial = BitConverter.ToUInt32(data, 0x64);
                part.UUID = string.Format("{0:X4}-{1:X4}", (serial >> 16) & 0xFFFF, serial & 0xFFFF);
                TryReadExFatStatsAndLabel(disk, part, data);
                return;
            }

            // 4. ReFS ("ReFS" at +3)
            if (MatchesAscii(data, 3, "ReFS"))
            {
                part.FileSystem = FileSystemType.ReFS;
                if (data.Length >= 0x80)
                {
                    ulong refsSerial = BitConverter.ToUInt64(data, 0x38);
                    if (refsSerial != 0)
                        part.UUID = refsSerial.ToString("X16");
                }
                return;
            }

            // 5. FAT32 ("FAT32   " at +0x52)
            if (data.Length >= 96 && MatchesAscii(data, 0x52, "FAT32   "))
            {
                part.FileSystem = part.GptTypeGuid == GptPartitionTypeGuids.EfiSystem
                    ? FileSystemType.EfiSystem
                    : FileSystemType.FAT32;
                uint volId = BitConverter.ToUInt32(data, 0x43);
                part.UUID = string.Format("{0:X4}-{1:X4}", (volId >> 16) & 0xFFFF, volId & 0xFFFF);
                string lbl = Encoding.ASCII.GetString(data, 0x47, 11).Trim();
                if (!string.IsNullOrEmpty(lbl) && lbl != "NO NAME")
                    part.Label = lbl;
                TryReadFatFreeSpace(disk, part, data, true);
                return;
            }

            // 6. FAT16 / FAT12 ("FAT16   ", "FAT     ", or "FAT12   " at +0x36)
            if (data.Length >= 64 &&
                (MatchesAscii(data, 0x36, "FAT16   ") ||
                 MatchesAscii(data, 0x36, "FAT     ") ||
                 MatchesAscii(data, 0x36, "FAT12   ")))
            {
                part.FileSystem = FileSystemType.FAT16;
                uint fat16Id = BitConverter.ToUInt32(data, 0x27);
                if (fat16Id != 0)
                    part.UUID = string.Format("{0:X4}-{1:X4}", (fat16Id >> 16) & 0xFFFF, fat16Id & 0xFFFF);
                string lbl = Encoding.ASCII.GetString(data, 0x2B, 11).Trim();
                if (!string.IsNullOrEmpty(lbl) && lbl != "NO NAME")
                    part.Label = lbl;
                TryReadFatFreeSpace(disk, part, data, false);
                return;
            }

            // 7. SquashFS ("hsqs" magic 0x73717368 at +0)
            if (data.Length >= 0xC0 && BitConverter.ToUInt32(data, 0) == 0x73717368u)
            {
                part.FileSystem = FileSystemType.SquashFS;
                long bytesUsed = (long)BitConverter.ToUInt64(data, 40);
                if (bytesUsed <= 0 || bytesUsed > part.PartitionLength)
                    bytesUsed = Math.Min(part.PartitionLength, 4096L);
                part.UsedBytes = bytesUsed;
                part.FreeBytes = Math.Max(0, part.PartitionLength - bytesUsed);
                return;
            }

            // 8. F2FS (magic 0xF2F52010 at +0x400)
            if (data.Length >= 0x500 && BitConverter.ToUInt32(data, 0x400) == 0xF2F52010u)
            {
                part.FileSystem = FileSystemType.F2FS;
                byte[] f2Uuid = new byte[16];
                Array.Copy(data, 0x46C, f2Uuid, 0, 16);
                if (f2Uuid.Any(b => b != 0))
                    part.UUID = FormatRfcUuid(f2Uuid);
                string f2Lbl = Encoding.Unicode.GetString(data, 0x47C, 64).TrimEnd('\0', ' ');
                if (!string.IsNullOrEmpty(f2Lbl))
                    part.Label = f2Lbl;
                return;
            }

            // 9. Ext2 / Ext3 / Ext4 (superblock at +1024, magic 0xEF53 at +0x438)
            if (data.Length >= 2048 && BitConverter.ToUInt16(data, 0x438) == 0xEF53)
            {
                uint logBlockSize = BitConverter.ToUInt32(data, 0x418);
                long blockSize = 1024L << (int)Math.Min(6, logBlockSize);
                ulong blocksLo = BitConverter.ToUInt32(data, 0x404);
                ulong freeLo = BitConverter.ToUInt32(data, 0x40C);
                uint featCompat = BitConverter.ToUInt32(data, 0x45C);
                uint featIncompat = BitConverter.ToUInt32(data, 0x460);

                bool is64 = (featIncompat & EXT4_FEATURE_INCOMPAT_64BIT) != 0;
                ulong blocksCount = is64 ? (((ulong)BitConverter.ToUInt32(data, 0x550) << 32) | blocksLo) : blocksLo;
                ulong freeBlocks = is64 ? (((ulong)BitConverter.ToUInt32(data, 0x558) << 32) | freeLo) : freeLo;

                bool hasJournal = (featCompat & EXT4_FEATURE_COMPAT_HAS_JOURNAL) != 0;
                bool hasExt4 = (featIncompat & EXT4_FEATURE_INCOMPAT_EXTENTS) != 0 ||
                               (featIncompat & 0x0200u) != 0 ||
                               (BitConverter.ToUInt32(data, 0x464) & EXT4_FEATURE_RO_COMPAT_METADATA_CSUM) != 0;
                part.FileSystem = hasExt4 ? FileSystemType.Ext4 : (hasJournal ? FileSystemType.Ext3 : FileSystemType.Ext2);

                byte[] uuidBytes = new byte[16];
                Array.Copy(data, 0x468, uuidBytes, 0, 16);
                part.UUID = FormatRfcUuid(uuidBytes);

                string lbl = Encoding.UTF8.GetString(data, 0x478, 16).TrimEnd('\0', ' ');
                if (!string.IsNullOrEmpty(lbl))
                    part.Label = lbl;

                if (blocksCount > 0 && freeBlocks <= blocksCount)
                {
                    long totalFs = (long)Math.Min((ulong)part.PartitionLength, blocksCount * (ulong)blockSize);
                    long freeFs = (long)Math.Min((ulong)part.PartitionLength, freeBlocks * (ulong)blockSize);
                    part.FreeBytes = freeFs;
                    part.UsedBytes = Math.Max(0L, totalFs - freeFs);
                }
                return;
            }

            // 10. Linux Swap ("SWAPSPACE2" OR active hibernation signature S1SUSPEND/S2SUSPEND/ULSUSPEND/LINHIB0001)
            bool swapHibernated;
            int swapSigOff;
            if (TryDetectLinuxSwapSignature(data, out swapHibernated, out swapSigOff))
            {
                part.FileSystem = FileSystemType.LinuxSwap;
                part.IsSwapHibernated = swapHibernated;
                if (data.Length >= 0x430)
                {
                    byte[] uuidBytes = new byte[16];
                    Array.Copy(data, 0x40C, uuidBytes, 0, 16);
                    if (uuidBytes.Any(b => b != 0))
                        part.UUID = FormatRfcUuid(uuidBytes);
                    string lbl = Encoding.UTF8.GetString(data, 0x41C, 16).TrimEnd('\0', ' ');
                    if (!string.IsNullOrEmpty(lbl))
                        part.Label = lbl;
                }
                if (swapHibernated)
                {
                    part.FlagsSummary = string.IsNullOrEmpty(part.FlagsSummary) ? "hibernated" : (part.FlagsSummary + ", hibernated");
                }
                part.UsedBytes = swapHibernated ? part.PartitionLength : 0L;
                part.FreeBytes = swapHibernated ? 0L : part.PartitionLength;
                return;
            }

            // 11. Btrfs ("_BHRfS_M" at +0x10040)
            if (data.Length >= 0x10100 && MatchesAscii(data, 0x10040, "_BHRfS_M"))
            {
                part.FileSystem = FileSystemType.Btrfs;
                byte[] uuidBytes = new byte[16];
                Array.Copy(data, 0x10020, uuidBytes, 0, 16);
                part.UUID = FormatRfcUuid(uuidBytes);
                if (data.Length >= 0x1016B)
                {
                    string lbl = Encoding.UTF8.GetString(data, 0x1012B, 64).TrimEnd('\0', ' ');
                    if (!string.IsNullOrEmpty(lbl)) part.Label = lbl;
                }
                long btrfsTotal = BitConverter.ToInt64(data, 0x10070);
                long btrfsUsed = BitConverter.ToInt64(data, 0x10078);
                if (btrfsTotal > 0 && btrfsUsed >= 0 && btrfsUsed <= btrfsTotal)
                {
                    part.UsedBytes = Math.Min(part.PartitionLength, btrfsUsed);
                    part.FreeBytes = Math.Max(0, part.PartitionLength - part.UsedBytes.Value);
                }
                return;
            }

            // 12. XFS ("XFSB" at +0)
            if (MatchesAscii(data, 0, "XFSB"))
            {
                part.FileSystem = FileSystemType.XFS;
                if (data.Length >= 152)
                {
                    uint blockSize = ReadUInt32BE(data, 4);
                    if (blockSize < 512 || blockSize > 65536) blockSize = 4096;
                    ulong dblocks = ReadUInt64BE(data, 8);
                    ulong fdblocks = ReadUInt64BE(data, 144);
                    byte[] uuidBytes = new byte[16];
                    Array.Copy(data, 32, uuidBytes, 0, 16);
                    part.UUID = FormatRfcUuid(uuidBytes);
                    string lbl = Encoding.UTF8.GetString(data, 108, 12).TrimEnd('\0', ' ');
                    if (!string.IsNullOrEmpty(lbl)) part.Label = lbl;
                    if (dblocks > 0 && fdblocks <= dblocks)
                    {
                        long totalXfs = (long)(dblocks * blockSize);
                        long freeXfs = (long)(fdblocks * blockSize);
                        part.FreeBytes = Math.Min(part.PartitionLength, freeXfs);
                        part.UsedBytes = Math.Max(0, Math.Min(part.PartitionLength, totalXfs - freeXfs));
                    }
                }
                return;
            }

            // 13. ZFS / OpenZFS (Uberblock magic 0x00BAB10C at +0x20000 or +0x11000)
            if (data.Length >= 0x11040 &&
                (BitConverter.ToUInt64(data, 0x11000) == 0x00BAB10CUL || ReadUInt64BE(data, 0x11000) == 0x00BAB10CUL))
            {
                part.FileSystem = FileSystemType.ZFS;
                return;
            }

            // 14. UDF & ISO9660
            if (data.Length >= 0x9010 && MatchesAscii(data, 0x8001, "BEA01") &&
                (MatchesAscii(data, 0x8801, "NSR02") || MatchesAscii(data, 0x8801, "NSR03") ||
                 MatchesAscii(data, 0x9001, "NSR02") || MatchesAscii(data, 0x9001, "NSR03")))
            {
                part.FileSystem = FileSystemType.UDF;
                return;
            }

            if (data.Length >= 0x8800 && MatchesAscii(data, 0x8001, "CD001"))
            {
                part.FileSystem = FileSystemType.ISO9660;
                string isoLbl = Encoding.ASCII.GetString(data, 0x8028, 32).TrimEnd('\0', ' ');
                if (!string.IsNullOrEmpty(isoLbl))
                    part.Label = isoLbl;
                ushort isoBlk = BitConverter.ToUInt16(data, 0x8080);
                if (isoBlk == 0) isoBlk = 2048;
                uint isoBlocks = BitConverter.ToUInt32(data, 0x8050);
                if (isoBlocks > 0)
                {
                    long isoUsed = Math.Min(part.PartitionLength, (long)isoBlocks * isoBlk);
                    part.UsedBytes = isoUsed;
                    part.FreeBytes = part.PartitionLength - isoUsed;
                }
                return;
            }

            // 15. LVM2 ("LABELONE" at +512)
            if (data.Length >= 1024 && MatchesAscii(data, 512, "LABELONE"))
            {
                part.FileSystem = FileSystemType.LVM2;
                if (MatchesAscii(data, 536, "LVM2 001"))
                {
                    string pvUuid = Encoding.ASCII.GetString(data, 544, 32).TrimEnd('\0', ' ');
                    if (!string.IsNullOrEmpty(pvUuid))
                        part.UUID = pvUuid;
                }
                return;
            }

            // 16. Apple APFS ("NXSB" or "APSB" at +32)
            if (MatchesAscii(data, 32, "NXSB") || MatchesAscii(data, 32, "APSB"))
            {
                part.FileSystem = FileSystemType.APFS;
                if (data.Length >= 88)
                {
                    byte[] uuidBytes = new byte[16];
                    Array.Copy(data, 0x48, uuidBytes, 0, 16);
                    if (uuidBytes.Any(b => b != 0))
                        part.UUID = FormatRfcUuid(uuidBytes);
                }

                string volLbl;
                string volUuid;
                long volUsed;
                if (ReadOnlyFileSystemMountEngine.TryReadApfsVolumeMetadata(disk, part, data, out volLbl, out volUuid, out volUsed))
                {
                    if (!string.IsNullOrEmpty(volLbl)) part.Label = volLbl;
                    if (string.IsNullOrEmpty(part.UUID) && !string.IsNullOrEmpty(volUuid)) part.UUID = volUuid;
                    if (volUsed >= 0 && volUsed <= part.PartitionLength)
                    {
                        part.UsedBytes = volUsed;
                        part.FreeBytes = part.PartitionLength - volUsed;
                    }
                }
                return;
            }

            // 17. Apple HFS+ / HFSX
            if (data.Length >= 1536 &&
                (MatchesAscii(data, 0x400, "H+") || MatchesAscii(data, 0x400, "HX") ||
                 (MatchesAscii(data, 0x400, "BD") && (MatchesAscii(data, 0x47C, "H+") || MatchesAscii(data, 0x47C, "HX")))))
            {
                part.FileSystem = FileSystemType.HFSPlus;
                if (MatchesAscii(data, 0x400, "H+") || MatchesAscii(data, 0x400, "HX"))
                {
                    uint blockSize = ReadUInt32BE(data, 0x428);
                    if (blockSize == 0) blockSize = 4096;
                    uint totalBlocks = ReadUInt32BE(data, 0x42C);
                    uint freeBlocks = ReadUInt32BE(data, 0x430);
                    ulong hfsId = BitConverter.ToUInt64(data, 0x468);
                    if (hfsId != 0)
                        part.UUID = hfsId.ToString("X16");
                    string btreeLbl = TryReadHfsPlusVolumeLabel(disk, part, data);
                    if (!string.IsNullOrEmpty(btreeLbl))
                        part.Label = btreeLbl;
                    if (totalBlocks > 0 && freeBlocks <= totalBlocks)
                    {
                        part.FreeBytes = Math.Min(part.PartitionLength, (long)freeBlocks * blockSize);
                        part.UsedBytes = Math.Max(0, Math.Min(part.PartitionLength, (long)(totalBlocks - freeBlocks) * blockSize));
                    }
                }
                return;
            }

            // 18. Classic Macintosh HFS ("BD" at +0x400)
            if (data.Length >= 1200 && MatchesAscii(data, 0x400, "BD"))
            {
                part.FileSystem = FileSystemType.HFS;
                ushort totalAlBlks = ReadUInt16BE(data, 0x412);
                uint alBlkSize = ReadUInt32BE(data, 0x414);
                if (alBlkSize == 0) alBlkSize = 4096;
                ushort freeAlBlks = ReadUInt16BE(data, 0x422);
                int vnLen = Math.Min(27, (int)data[0x424]);
                if (vnLen > 0)
                    part.Label = Encoding.UTF8.GetString(data, 0x425, vnLen).TrimEnd('\0');
                ulong macId = BitConverter.ToUInt64(data, 0x474);
                if (macId != 0)
                    part.UUID = macId.ToString("X16");
                if (totalAlBlks > 0 && freeAlBlks <= totalAlBlks)
                {
                    part.FreeBytes = Math.Min(part.PartitionLength, (long)freeAlBlks * alBlkSize);
                    part.UsedBytes = Math.Max(0, Math.Min(part.PartitionLength, (long)(totalAlBlks - freeAlBlks) * alBlkSize));
                }
                return;
            }

            if (part.FileSystem != FileSystemType.MicrosoftReserved)
            {
                part.FileSystem = FileSystemType.RAW;
                part.Label = string.Empty;
                part.UsedBytes = 0;
                part.FreeBytes = part.PartitionLength;
            }
        }

        public static bool TryDetectLinuxSwapSignature(byte[] data, out bool isHibernated, out int signatureOffset)
        {
            isHibernated = false;
            signatureOffset = -1;
            if (data == null) return false;

            int[] pageSizes = new int[] { 4096, 16384, 65536 };
            string[] hibSigs = new string[] { "S1SUSPEND", "S2SUSPEND", "ULSUSPEND", "LINHIB0001" };

            for (int p = 0; p < pageSizes.Length; p++)
            {
                int pageEnd = pageSizes[p];
                if (data.Length < pageEnd) continue;

                for (int h = 0; h < hibSigs.Length; h++)
                {
                    int off = pageEnd - 10;
                    if (MatchesAscii(data, off, hibSigs[h]) || MatchesAscii(data, pageEnd - hibSigs[h].Length, hibSigs[h]))
                    {
                        isHibernated = true;
                        signatureOffset = off;
                        return true;
                    }
                }

                if (MatchesAscii(data, pageEnd - 10, "SWAPSPACE2") || MatchesAscii(data, pageEnd - 10, "SWAP-SPACE"))
                {
                    signatureOffset = pageEnd - 10;
                    return true;
                }
            }
            return false;
        }

        private static void TryReadExFatStatsAndLabel(DiskInfo disk, PartitionEntry part, byte[] data)
        {
            try
            {
                if (data.Length < 0x72 || data[0x6C] < 9 || data[0x6C] > 12)
                    return;

                long exSecSize = 1L << data[0x6C];
                uint fatOff = BitConverter.ToUInt32(data, 0x50);
                uint heapOff = BitConverter.ToUInt32(data, 0x58);
                uint clusCount = BitConverter.ToUInt32(data, 0x5C);
                uint rootClus = BitConverter.ToUInt32(data, 0x60);
                int spcShift = data[0x6D];
                if (spcShift > 25 - data[0x6C] || fatOff < 24 || heapOff <= fatOff || rootClus < 2 || rootClus >= clusCount + 2u)
                    return;

                long clusBytes = exSecSize << spcShift;
                long rootByteOff = ((long)heapOff + (long)(rootClus - 2u) * (1L << spcShift)) * exSecSize;
                if (rootByteOff + 512L > part.PartitionLength)
                    return;

                byte[] rootData = ReadBytes(disk, part.StartingOffset + rootByteOff, (int)Math.Min(Math.Min(131072L, clusBytes), part.PartitionLength - rootByteOff));
                uint bmpFirst = 0u;
                ulong bmpLen = 0UL;

                for (int eOff = 0; eOff + 32 <= rootData.Length; eOff += 32)
                {
                    byte eType = rootData[eOff];
                    if (eType == 0x00) break;
                    if (eType == 0x83)
                    {
                        int chLen = Math.Min(11, (int)rootData[eOff + 1]);
                        if (chLen > 0)
                        {
                            string volLbl = Encoding.Unicode.GetString(rootData, eOff + 2, chLen * 2).TrimEnd('\0', ' ');
                            if (!string.IsNullOrEmpty(volLbl)) part.Label = volLbl;
                        }
                    }
                    else if (eType == 0x81 && (rootData[eOff + 1] & 1) == 0)
                    {
                        bmpFirst = BitConverter.ToUInt32(rootData, eOff + 20);
                        bmpLen = BitConverter.ToUInt64(rootData, eOff + 24);
                    }
                }

                // Compute real UsedBytes/FreeBytes directly from the on-disk Allocation Bitmap when small enough (<= 1 MiB)
                if (bmpFirst >= 2u && bmpLen > 0UL && bmpLen <= 1048576UL)
                {
                    long bmpOff = ((long)heapOff + (long)(bmpFirst - 2u) * (1L << spcShift)) * exSecSize;
                    if (bmpOff + (long)bmpLen <= part.PartitionLength)
                    {
                        byte[] bmp = ReadBytes(disk, part.StartingOffset + bmpOff, (int)bmpLen);
                        long allocClusters = 0;
                        int fullBytes = (int)(clusCount >> 3);
                        for (int i = 0; i < fullBytes && i < bmp.Length; i++)
                        {
                            byte b = bmp[i];
                            while (b != 0) { allocClusters += (b & 1); b >>= 1; }
                        }
                        int remBits = (int)(clusCount & 7u);
                        if (remBits > 0 && fullBytes < bmp.Length)
                        {
                            byte b = (byte)(bmp[fullBytes] & ((1 << remBits) - 1));
                            while (b != 0) { allocClusters += (b & 1); b >>= 1; }
                        }
                        part.UsedBytes = Math.Min(part.PartitionLength, allocClusters * clusBytes);
                        part.FreeBytes = Math.Max(0L, part.PartitionLength - part.UsedBytes.Value);
                    }
                }
            }
            catch { }
        }

        private static void TryReadFatFreeSpace(DiskInfo disk, PartitionEntry part, byte[] bootData, bool isFat32)
        {
            try
            {
                int bps = BitConverter.ToUInt16(bootData, 0x0B);
                byte spc = bootData[0x0D];
                if (bps < 512 || spc == 0) return;
                long clusSize = (long)bps * spc;

                if (isFat32)
                {
                    ushort fsiSec = BitConverter.ToUInt16(bootData, 0x30);
                    if (fsiSec > 0 && (long)(fsiSec + 1) * bps <= bootData.Length)
                    {
                        int fOff = fsiSec * bps;
                        if (BitConverter.ToUInt32(bootData, fOff) == 0x41615252u &&
                            BitConverter.ToUInt32(bootData, fOff + 484) == 0x61417272u)
                        {
                            uint freeCount = BitConverter.ToUInt32(bootData, fOff + 488);
                            if (freeCount != 0xFFFFFFFFu)
                            {
                                part.FreeBytes = Math.Min(part.PartitionLength, (long)freeCount * clusSize);
                                part.UsedBytes = Math.Max(0L, part.PartitionLength - part.FreeBytes.Value);
                                return;
                            }
                        }
                    }
                }
                else
                {
                    ushort rsvd = BitConverter.ToUInt16(bootData, 0x0E);
                    byte numFats = bootData[0x10];
                    ushort rootEnt = BitConverter.ToUInt16(bootData, 0x11);
                    ushort tot16 = BitConverter.ToUInt16(bootData, 0x13);
                    ushort fatSz16 = BitConverter.ToUInt16(bootData, 0x16);
                    uint tot32 = BitConverter.ToUInt32(bootData, 0x20);
                    uint totSec = tot16 != 0 ? (uint)tot16 : tot32;
                    uint rootSec = (uint)(((int)rootEnt * 32 + bps - 1) / bps);
                    uint firstData = (uint)rsvd + (uint)numFats * fatSz16 + rootSec;
                    if (totSec > firstData && fatSz16 > 0)
                    {
                        uint clusCount = (totSec - firstData) / spc;
                        int fatBytes = fatSz16 * bps;
                        if (fatBytes <= 262144)
                        {
                            byte[] fat1 = ReadBytes(disk, part.StartingOffset + (long)rsvd * bps, fatBytes);
                            long freeClus = 0;
                            for (uint c = 2u; c <= clusCount + 1u && (c * 2 + 2) <= fat1.Length; c++)
                            {
                                if (BitConverter.ToUInt16(fat1, (int)(c * 2)) == 0)
                                    freeClus++;
                            }
                            part.FreeBytes = Math.Min(part.PartitionLength, freeClus * clusSize);
                            part.UsedBytes = Math.Max(0L, part.PartitionLength - part.FreeBytes.Value);
                        }
                    }
                }
            }
            catch { }
        }

        // =========================================================================
        // Spec-Compliant Userspace Formatters (Parameterized by LogicalSectorSize)
        // =========================================================================

        public static void WriteFileSystemHeader(DiskInfo disk, PartitionEntry part)
        {
            if (disk == null || part == null || part.IsUnallocated || part.IsExtendedContainer)
                return;

            string reason;
            if (!FileSystemCapabilities.CanFormat(part.FileSystem, disk.IsVirtualImage, out reason))
                throw new NotSupportedException(reason);

            ReadOnlyFileSystemMountEngine.PurgePartitionOverlaysAndCache(disk, part.StartingOffset, part.PartitionLength, true);

            int sec = Math.Max(512, disk.LogicalSectorSize);
            if (part.PartitionLength < 65536L)
                throw new InvalidOperationException("Partition is too small to format (< 64 KiB).");

            switch (part.FileSystem)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                    NtfsFormatter.FormatNtfsVolume(disk, part);
                    return;

                case FileSystemType.exFAT:
                    WriteExFatStructures(disk, part);
                    return;

                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                    WriteSpecFat32FileSystem(disk, part, sec);
                    return;

                case FileSystemType.FAT16:
                    WriteSpecFat16FileSystem(disk, part, sec);
                    return;

                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                    WriteRealExtFileSystem(disk, part);
                    return;

                case FileSystemType.LinuxSwap:
                    WriteSpecLinuxSwap(disk, part, sec);
                    return;

                case FileSystemType.MicrosoftReserved:
                case FileSystemType.RAW:
                    int clearLen = (int)Math.Min(131072L, part.PartitionLength);
                    clearLen = (clearLen / sec) * sec;
                    WriteBytes(disk, part.StartingOffset, new byte[clearLen]);
                    part.UUID = string.Empty;
                    part.Label = string.Empty;
                    part.UsedBytes = 0;
                    part.FreeBytes = part.PartitionLength;
                    return;

                default:
                    throw new NotSupportedException(
                        "Userspace raw formatting is not available for " + FileSystemColors.GetDisplayName(part.FileSystem) +
                        " (requires native OS volume formatting via fmifs.dll on an attached disk).");
            }
        }

        private static void WriteSpecFat32FileSystem(DiskInfo disk, PartitionEntry part, int sec)
        {
            ulong totalSectors64 = (ulong)(part.PartitionLength / sec);
            if (totalSectors64 > 0xFFFFFFFFUL)
                throw new InvalidOperationException("Partition exceeds 32-bit FAT32 sector ceiling (2 TiB on 512B / 16 TiB on 4Kn).");

            uint totalSectors = (uint)totalSectors64;
            const ushort rsvdSec = 32;
            const byte numFats = 2;

            // Choose sectors per cluster (max 64 KiB cluster size or 128 sectors)
            int clusTargetBytes;
            if (part.PartitionLength <= 260L * 1048576L) clusTargetBytes = Math.Max(sec, 512);
            else if (part.PartitionLength <= 8L * 1073741824L) clusTargetBytes = Math.Max(sec, 4096);
            else if (part.PartitionLength <= 16L * 1073741824L) clusTargetBytes = Math.Max(sec, 8192);
            else if (part.PartitionLength <= 32L * 1073741824L) clusTargetBytes = Math.Max(sec, 16384);
            else clusTargetBytes = Math.Max(sec, 32768);

            int secPerClus = Math.Max(1, Math.Min(128, clusTargetBytes / sec));
            uint fatSz32 = 0;
            uint countOfClusters = 0;

            while (true)
            {
                ulong entriesPerFatSec = (ulong)sec / 4UL;
                ulong tmpVal1 = totalSectors > rsvdSec ? (ulong)(totalSectors - rsvdSec) : 1UL;
                ulong tmpVal2 = entriesPerFatSec * (ulong)secPerClus + numFats;
                fatSz32 = (uint)Math.Max(1UL, (tmpVal1 * 1UL + (tmpVal2 / 1UL) - 1UL) / (entriesPerFatSec * (ulong)secPerClus + numFats));
                // Refine exact FAT size iteratively
                for (int it = 0; it < 3; it++)
                {
                    long dataSec = (long)totalSectors - (rsvdSec + (long)numFats * fatSz32);
                    if (dataSec <= 0) break;
                    ulong clus = (ulong)(dataSec / secPerClus);
                    fatSz32 = (uint)(((clus + 2UL) * 4UL + (ulong)sec - 1UL) / (ulong)sec);
                }

                long finalDataSec = (long)totalSectors - (rsvdSec + (long)numFats * fatSz32);
                countOfClusters = finalDataSec > 0 ? (uint)(finalDataSec / secPerClus) : 0u;
                if (countOfClusters >= 65525u || secPerClus <= 1)
                    break;
                secPerClus >>= 1;
            }

            if (countOfClusters < 65525u)
            {
                throw new InvalidOperationException(string.Format(
                    "Partition ({0}) is too small for spec-compliant FAT32 ({1} clusters < 65,525 at {2}-byte sectors; minimum ~33 MiB on 512B or ~260 MiB on 4Kn). Use FAT16 or exFAT instead.",
                    ByteFormatter.FormatBytes(part.PartitionLength), countOfClusters, sec));
            }

            byte[] rsvdBuf = new byte[rsvdSec * sec];
            rsvdBuf[0] = 0xEB; rsvdBuf[1] = 0x58; rsvdBuf[2] = 0x90;
            Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(rsvdBuf, 3);
            BitConverter.GetBytes((ushort)sec).CopyTo(rsvdBuf, 0x0B);
            rsvdBuf[0x0D] = (byte)secPerClus;
            BitConverter.GetBytes(rsvdSec).CopyTo(rsvdBuf, 0x0E);
            rsvdBuf[0x10] = numFats;
            rsvdBuf[0x15] = 0xF8;
            BitConverter.GetBytes((ushort)63).CopyTo(rsvdBuf, 0x18);
            BitConverter.GetBytes((ushort)255).CopyTo(rsvdBuf, 0x1A);
            BitConverter.GetBytes((uint)Math.Min((ulong)uint.MaxValue, (ulong)(part.StartingOffset / sec))).CopyTo(rsvdBuf, 0x1C);
            BitConverter.GetBytes(totalSectors).CopyTo(rsvdBuf, 0x20);
            BitConverter.GetBytes(fatSz32).CopyTo(rsvdBuf, 0x24);
            BitConverter.GetBytes(2u).CopyTo(rsvdBuf, 0x2C); // BPB_RootClus
            BitConverter.GetBytes((ushort)1).CopyTo(rsvdBuf, 0x30); // BPB_FSInfo
            BitConverter.GetBytes((ushort)6).CopyTo(rsvdBuf, 0x32); // BPB_BkBootSec
            rsvdBuf[0x40] = 0x80;
            rsvdBuf[0x42] = 0x29;
            uint fatId = GenerateRandomVolumeId32();
            BitConverter.GetBytes(fatId).CopyTo(rsvdBuf, 0x43);
            string fatLbl = SanitizeFatLabel(part.Label, false);
            Encoding.ASCII.GetBytes(fatLbl).CopyTo(rsvdBuf, 0x47);
            Encoding.ASCII.GetBytes("FAT32   ").CopyTo(rsvdBuf, 0x52);
            rsvdBuf[510] = 0x55;
            rsvdBuf[511] = 0xAA;

            // FSInfo at Sector 1
            uint freeClusters = countOfClusters - 1u;
            int fsiOff = 1 * sec;
            BitConverter.GetBytes(0x41615252u).CopyTo(rsvdBuf, fsiOff + 0);
            BitConverter.GetBytes(0x61417272u).CopyTo(rsvdBuf, fsiOff + 484);
            BitConverter.GetBytes(freeClusters).CopyTo(rsvdBuf, fsiOff + 488);
            BitConverter.GetBytes(3u).CopyTo(rsvdBuf, fsiOff + 492);
            BitConverter.GetBytes(0xAA550000u).CopyTo(rsvdBuf, fsiOff + 508);

            // Backup Boot (Sector 6) + Backup FSInfo (Sector 7)
            Array.Copy(rsvdBuf, 0, rsvdBuf, 6 * sec, 2 * sec);
            WriteBytes(disk, part.StartingOffset, rsvdBuf);

            // FAT1 & FAT2
            long fatBytes = (long)fatSz32 * sec;
            long fat1Off = part.StartingOffset + (long)rsvdSec * sec;
            long fat2Off = fat1Off + fatBytes;
            WriteZeroedRegion(disk, fat1Off, fatBytes);
            WriteZeroedRegion(disk, fat2Off, fatBytes);

            byte[] fatHead = new byte[sec];
            BitConverter.GetBytes(0x0FFFFFF8u).CopyTo(fatHead, 0);
            BitConverter.GetBytes(0x0FFFFFFFu).CopyTo(fatHead, 4);
            BitConverter.GetBytes(0x0FFFFFFFu).CopyTo(fatHead, 8);
            WriteBytes(disk, fat1Off, fatHead);
            WriteBytes(disk, fat2Off, fatHead);

            // Root Cluster 2
            long rootOff = fat2Off + fatBytes;
            int clusBytes = secPerClus * sec;
            byte[] rootClus = new byte[clusBytes];
            string rootLbl = SanitizeFatLabel(part.Label, true);
            if (!string.IsNullOrEmpty(rootLbl))
            {
                Encoding.ASCII.GetBytes(rootLbl).CopyTo(rootClus, 0);
                rootClus[11] = 0x08;
            }
            WriteBytes(disk, rootOff, rootClus);

            part.UUID = string.Format("{0:X4}-{1:X4}", (fatId >> 16) & 0xFFFF, fatId & 0xFFFF);
            part.FreeBytes = (long)freeClusters * clusBytes;
            part.UsedBytes = Math.Max(0L, part.PartitionLength - part.FreeBytes.Value);
        }

        private static void WriteSpecFat16FileSystem(DiskInfo disk, PartitionEntry part, int sec)
        {
            ulong totalSectors64 = (ulong)(part.PartitionLength / sec);
            if (totalSectors64 > 0xFFFFFFFFUL)
                throw new InvalidOperationException("Partition exceeds FAT16 sector bounds.");

            uint totalSectors = (uint)totalSectors64;
            const ushort rsvdSec = 1;
            const byte numFats = 2;
            const ushort rootEntCnt = 512;
            uint rootDirSectors = (uint)((rootEntCnt * 32 + sec - 1) / sec);

            int[] candidates = new int[] { 1, 2, 4, 8, 16, 32, 64, 128 };
            int chosenSpc = 0;
            ushort chosenFatSz = 0;
            uint chosenClusters = 0;

            for (int i = 0; i < candidates.Length; i++)
            {
                int cand = candidates[i];
                if (cand * sec > 65536) break;
                long approxData = (long)totalSectors - (rsvdSec + rootDirSectors);
                if (approxData <= 0) continue;
                uint estFat = (uint)Math.Max(1L, (((approxData / cand) + 2L) * 2L + sec - 1L) / sec);
                if (estFat > 65535u) continue;
                long exactData = (long)totalSectors - (rsvdSec + numFats * estFat + rootDirSectors);
                if (exactData <= 0) continue;
                uint clus = (uint)(exactData / cand);
                if (clus >= 4085u && clus <= 65524u)
                {
                    chosenSpc = cand;
                    chosenFatSz = (ushort)estFat;
                    chosenClusters = clus;
                    break;
                }
            }

            if (chosenSpc == 0)
            {
                throw new InvalidOperationException(string.Format(
                    "Partition size ({0}) cannot produce a spec-compliant FAT16 cluster count in [4,085 .. 65,524] at {1}-byte sectors. Choose FAT32 or exFAT.",
                    ByteFormatter.FormatBytes(part.PartitionLength), sec));
            }

            byte[] bs = new byte[sec];
            bs[0] = 0xEB; bs[1] = 0x3C; bs[2] = 0x90;
            Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(bs, 3);
            BitConverter.GetBytes((ushort)sec).CopyTo(bs, 0x0B);
            bs[0x0D] = (byte)chosenSpc;
            BitConverter.GetBytes(rsvdSec).CopyTo(bs, 0x0E);
            bs[0x10] = numFats;
            BitConverter.GetBytes(rootEntCnt).CopyTo(bs, 0x11);
            bs[0x15] = 0xF8;
            BitConverter.GetBytes(chosenFatSz).CopyTo(bs, 0x16);
            BitConverter.GetBytes((ushort)63).CopyTo(bs, 0x18);
            BitConverter.GetBytes((ushort)255).CopyTo(bs, 0x1A);
            BitConverter.GetBytes((uint)Math.Min((ulong)uint.MaxValue, (ulong)(part.StartingOffset / sec))).CopyTo(bs, 0x1C);
            if (totalSectors <= 65535u)
                BitConverter.GetBytes((ushort)totalSectors).CopyTo(bs, 0x13);
            else
                BitConverter.GetBytes(totalSectors).CopyTo(bs, 0x20);
            bs[0x24] = 0x80;
            bs[0x26] = 0x29;
            uint fat16Id = GenerateRandomVolumeId32();
            BitConverter.GetBytes(fat16Id).CopyTo(bs, 0x27);
            string fat16Lbl = SanitizeFatLabel(part.Label, false);
            Encoding.ASCII.GetBytes(fat16Lbl).CopyTo(bs, 0x2B);
            Encoding.ASCII.GetBytes("FAT16   ").CopyTo(bs, 0x36);
            bs[510] = 0x55;
            bs[511] = 0xAA;
            WriteBytes(disk, part.StartingOffset, bs);

            long fatBytes = (long)chosenFatSz * sec;
            long fat1Off = part.StartingOffset + (long)rsvdSec * sec;
            long fat2Off = fat1Off + fatBytes;
            WriteZeroedRegion(disk, fat1Off, fatBytes);
            WriteZeroedRegion(disk, fat2Off, fatBytes);

            byte[] fatHead = new byte[sec];
            fatHead[0] = 0xF8; fatHead[1] = 0xFF;
            fatHead[2] = 0xFF; fatHead[3] = 0xFF;
            WriteBytes(disk, fat1Off, fatHead);
            WriteBytes(disk, fat2Off, fatHead);

            long rootOff = fat2Off + fatBytes;
            int rootBytes = (int)(rootDirSectors * sec);
            byte[] rootDir = new byte[rootBytes];
            string rootLbl = SanitizeFatLabel(part.Label, true);
            if (!string.IsNullOrEmpty(rootLbl))
            {
                Encoding.ASCII.GetBytes(rootLbl).CopyTo(rootDir, 0);
                rootDir[11] = 0x08;
            }
            WriteBytes(disk, rootOff, rootDir);

            part.UUID = string.Format("{0:X4}-{1:X4}", (fat16Id >> 16) & 0xFFFF, fat16Id & 0xFFFF);
            part.FreeBytes = (long)chosenClusters * chosenSpc * sec;
            part.UsedBytes = Math.Max(0L, part.PartitionLength - part.FreeBytes.Value);
        }

        private static void WriteSpecLinuxSwap(DiskInfo disk, PartitionEntry part, int sec)
        {
            int clearLen = (int)Math.Min(65536L, part.PartitionLength);
            clearLen = Math.Max(4096, (clearLen / sec) * sec);
            byte[] buf = new byte[clearLen];

            uint lastPage = (uint)Math.Max(1L, Math.Min((long)uint.MaxValue, part.PartitionLength / 4096L - 1L));
            BitConverter.GetBytes(1u).CopyTo(buf, 0x400); // version = 1
            BitConverter.GetBytes(lastPage).CopyTo(buf, 0x404);
            Guid swapGuid = Guid.NewGuid();
            byte[] uuidBytes = swapGuid.ToByteArray();
            uuidBytes.CopyTo(buf, 0x40C);

            string swapLbl = part.Label ?? "swap";
            if (swapLbl.Length > 16) swapLbl = swapLbl.Substring(0, 16);
            Encoding.UTF8.GetBytes(swapLbl).CopyTo(buf, 0x41C);
            Encoding.ASCII.GetBytes("SWAPSPACE2").CopyTo(buf, 4086);

            WriteBytes(disk, part.StartingOffset, buf);
            part.UUID = FormatRfcUuid(uuidBytes);
            part.IsSwapHibernated = false;
            part.UsedBytes = 0;
            part.FreeBytes = part.PartitionLength;
        }

        /// <summary>
        /// Safely updates a Linux Swap partition's <c>SWAPSPACE2</c> header to match a new partition length.
        /// Hard-blocks if an active Linux hibernation image (<c>S1SUSPEND</c>/<c>S2SUSPEND</c>/<c>ULSUSPEND</c>/<c>LINHIB0001</c>) is present.
        /// </summary>
        public static void ResizeLinuxSwapInPlace(DiskInfo disk, PartitionEntry part)
        {
            if (disk == null || part == null || part.PartitionLength < 8192L)
                throw new InvalidOperationException("Swap partition is too small.");

            int readLen = (int)Math.Min(65536L, part.PartitionLength);
            byte[] head = ReadBytes(disk, part.StartingOffset, readLen);

            bool hibernated;
            int sigOff;
            if (TryDetectLinuxSwapSignature(head, out hibernated, out sigOff) && hibernated)
            {
                throw new InvalidOperationException(
                    "Linux Swap partition contains an active hibernation image (S1SUSPEND/S2SUSPEND/ULSUSPEND/LINHIB0001). Resizing is hard-blocked to prevent destroying a hibernated Linux session.");
            }

            int sec = Math.Max(512, disk.LogicalSectorSize);
            int writeLen = Math.Max(4096, ((4096 + sec - 1) / sec) * sec);
            byte[] swapHdr = new byte[writeLen];
            Array.Copy(head, 0, swapHdr, 0, Math.Min(head.Length, writeLen));

            uint lastPage = (uint)Math.Max(1L, Math.Min((long)uint.MaxValue, part.PartitionLength / 4096L - 1L));
            BitConverter.GetBytes(1u).CopyTo(swapHdr, 0x400);
            BitConverter.GetBytes(lastPage).CopyTo(swapHdr, 0x404);
            Encoding.ASCII.GetBytes("SWAPSPACE2").CopyTo(swapHdr, 4086);

            WriteBytes(disk, part.StartingOffset, swapHdr);
            part.UsedBytes = 0;
            part.FreeBytes = part.PartitionLength;
        }

        private static int ComputeLog2SectorSize(int sec)
        {
            if (sec == 4096) return 12;
            if (sec == 2048) return 11;
            if (sec == 1024) return 10;
            return 9;
        }

        public static uint ComputeExFatChecksum(byte[] data, int length, bool isBootSectorRegion)
        {
            uint checksum = 0;
            int count = Math.Min(length, data != null ? data.Length : 0);
            for (int index = 0; index < count; index++)
            {
                if (isBootSectorRegion && (index == 106 || index == 107 || index == 112))
                    continue;
                checksum = ((checksum & 1u) != 0 ? 0x80000000u : 0u) + (checksum >> 1) + data[index];
            }
            return checksum;
        }

        private static byte[] BuildExFatUpCaseTable(out uint checksum)
        {
            var outBytes = new List<byte>(8192);
            int cp = 0;
            while (cp <= 0xFFFF)
            {
                ushort upper = (ushort)char.ToUpperInvariant((char)cp);
                if (upper == (ushort)cp)
                {
                    int runLen = 1;
                    while (cp + runLen <= 0xFFFF &&
                           (ushort)char.ToUpperInvariant((char)(cp + runLen)) == (ushort)(cp + runLen))
                    {
                        runLen++;
                    }
                    if (runLen >= 3)
                    {
                        outBytes.Add(0xFF);
                        outBytes.Add(0xFF);
                        outBytes.Add((byte)(runLen & 0xFF));
                        outBytes.Add((byte)((runLen >> 8) & 0xFF));
                        cp += runLen;
                        continue;
                    }
                }
                outBytes.Add((byte)(upper & 0xFF));
                outBytes.Add((byte)((upper >> 8) & 0xFF));
                cp++;
            }

            byte[] result = outBytes.ToArray();
            checksum = ComputeExFatChecksum(result, result.Length, false);
            return result;
        }

        /// <summary>
        /// Writes a 100% Microsoft-spec-compliant exFAT filesystem parameterized dynamically by
        /// <c>disk.LogicalSectorSize</c> (<c>512</c>, <c>1024</c>, <c>2048</c>, or <c>4096</c> B)
        /// with zero synthetic hints.
        /// </summary>
        private static void WriteExFatStructures(DiskInfo disk, PartitionEntry part)
        {
            int sec = Math.Max(512, disk.LogicalSectorSize);
            int bpsShift = ComputeLog2SectorSize(sec);
            sec = 1 << bpsShift;

            long totalSectors = part.PartitionLength / sec;
            if (totalSectors < 48L)
                throw new InvalidOperationException("Partition is too small for exFAT (< 48 sectors).");

            int targetClusShiftBytes;
            if (part.PartitionLength <= 256L * 1048576L) targetClusShiftBytes = Math.Max(12, bpsShift);       // 4 KiB
            else if (part.PartitionLength <= 32L * 1073741824L) targetClusShiftBytes = Math.Max(15, bpsShift); // 32 KiB
            else targetClusShiftBytes = Math.Max(17, bpsShift);                                                // 128 KiB

            int secPerClusShift = Math.Max(0, targetClusShiftBytes - bpsShift);
            while (secPerClusShift > 0 && totalSectors < 32L + 10L * (1L << secPerClusShift))
                secPerClusShift--;

            uint secPerClus = 1u << secPerClusShift;
            uint clusBytes = secPerClus * (uint)sec;
            uint fatOffset = 24u;

            long availAfterBoot = Math.Max(16L, totalSectors - 28L);
            uint estClusters = (uint)Math.Max(8L, availAfterBoot / secPerClus);
            uint fatLength = (uint)Math.Max(1L, ((long)(estClusters + 2u) * 4L + sec - 1L) / sec);

            long rawHeapStart = fatOffset + fatLength;
            long alignedHeap = ((rawHeapStart + secPerClus - 1L) / secPerClus) * secPerClus;
            if (alignedHeap + (long)secPerClus * 12L > totalSectors)
                alignedHeap = rawHeapStart;

            uint clusterHeapOffset = (uint)alignedHeap;
            uint clusterCount = (uint)Math.Max(8L, Math.Min((long)uint.MaxValue - 10L, (totalSectors - clusterHeapOffset) / secPerClus));
            uint maxFatEntries = (uint)Math.Min((long)uint.MaxValue, ((long)fatLength * sec) / 4L);
            if (maxFatEntries > 2u && clusterCount + 2u > maxFatEntries)
                clusterCount = maxFatEntries - 2u;

            uint upcaseChecksum;
            byte[] upcaseBytes = BuildExFatUpCaseTable(out upcaseChecksum);

            ulong bitmapLenBytes = (clusterCount + 7UL) / 8UL;
            uint bitmapClusters = (uint)Math.Max(1UL, (bitmapLenBytes + clusBytes - 1UL) / clusBytes);
            uint upcaseFirst = 2u + bitmapClusters;
            uint upcaseClusters = (uint)Math.Max(1UL, ((ulong)upcaseBytes.Length + clusBytes - 1UL) / clusBytes);
            uint rootFirst = upcaseFirst + upcaseClusters;
            uint totalUsedClusters = bitmapClusters + upcaseClusters + 1u;

            byte[] mainBoot = new byte[12 * sec];
            mainBoot[0] = 0xEB; mainBoot[1] = 0x76; mainBoot[2] = 0x90;
            Encoding.ASCII.GetBytes("EXFAT   ").CopyTo(mainBoot, 3);
            BitConverter.GetBytes((ulong)Math.Max(0L, part.StartingOffset / sec)).CopyTo(mainBoot, 0x40);
            BitConverter.GetBytes((ulong)totalSectors).CopyTo(mainBoot, 0x48);
            BitConverter.GetBytes(fatOffset).CopyTo(mainBoot, 0x50);
            BitConverter.GetBytes(fatLength).CopyTo(mainBoot, 0x54);
            BitConverter.GetBytes(clusterHeapOffset).CopyTo(mainBoot, 0x58);
            BitConverter.GetBytes(clusterCount).CopyTo(mainBoot, 0x5C);
            BitConverter.GetBytes(rootFirst).CopyTo(mainBoot, 0x60);
            uint exId = GenerateRandomVolumeId32();
            BitConverter.GetBytes(exId).CopyTo(mainBoot, 0x64);
            BitConverter.GetBytes((ushort)0x0100).CopyTo(mainBoot, 0x68);
            BitConverter.GetBytes((ushort)0).CopyTo(mainBoot, 0x6A);
            mainBoot[0x6C] = (byte)bpsShift;
            mainBoot[0x6D] = (byte)secPerClusShift;
            mainBoot[0x6E] = 1;
            mainBoot[0x6F] = 0x80;
            byte pctInUse = (byte)Math.Min(100UL, ((ulong)totalUsedClusters * 100UL) / clusterCount);
            mainBoot[0x70] = pctInUse;
            mainBoot[510] = 0x55;
            mainBoot[511] = 0xAA;

            for (int ext = 1; ext <= 8; ext++)
            {
                int extEnd = (ext + 1) * sec;
                mainBoot[extEnd - 2] = 0x55;
                mainBoot[extEnd - 1] = 0xAA;
            }

            uint bootChecksum = ComputeExFatChecksum(mainBoot, 11 * sec, true);
            byte[] chkBytes = BitConverter.GetBytes(bootChecksum);
            int chkSlots = sec / 4;
            for (int i = 0; i < chkSlots; i++)
                Array.Copy(chkBytes, 0, mainBoot, 11 * sec + i * 4, 4);

            WriteBytes(disk, part.StartingOffset, mainBoot);
            WriteBytes(disk, part.StartingOffset + 12L * sec, mainBoot);

            long fatStartByte = part.StartingOffset + (long)fatOffset * sec;
            long fatTotalBytes = (long)fatLength * sec;
            WriteZeroedRegion(disk, fatStartByte, fatTotalBytes);

            int fatHeadLen = (int)Math.Min(fatTotalBytes, (((long)(rootFirst + 2u) * 4L + sec - 1L) / sec) * sec);
            byte[] fatHead = new byte[Math.Max(sec, fatHeadLen)];
            BitConverter.GetBytes(0xFFFFFFF8u).CopyTo(fatHead, 0);
            BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(fatHead, 4);
            for (uint c = 2u; c < 2u + bitmapClusters; c++)
            {
                uint next = (c + 1u < 2u + bitmapClusters) ? (c + 1u) : 0xFFFFFFFFu;
                BitConverter.GetBytes(next).CopyTo(fatHead, (int)(c * 4u));
            }
            for (uint c = upcaseFirst; c < upcaseFirst + upcaseClusters; c++)
            {
                uint next = (c + 1u < upcaseFirst + upcaseClusters) ? (c + 1u) : 0xFFFFFFFFu;
                BitConverter.GetBytes(next).CopyTo(fatHead, (int)(c * 4u));
            }
            BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(fatHead, (int)(rootFirst * 4u));
            WriteBytes(disk, fatStartByte, fatHead);

            long heapStartByte = part.StartingOffset + (long)clusterHeapOffset * sec;
            int bitmapWriteLen = (int)(bitmapClusters * clusBytes);
            byte[] bitmapBuf = new byte[bitmapWriteLen];
            for (uint b = 0; b < totalUsedClusters && (b >> 3) < (uint)bitmapWriteLen; b++)
                bitmapBuf[b >> 3] |= (byte)(1 << (int)(b & 7));
            WriteBytes(disk, heapStartByte, bitmapBuf);

            long upcaseStartByte = heapStartByte + (long)(upcaseFirst - 2u) * clusBytes;
            int upcaseWriteLen = (int)(upcaseClusters * clusBytes);
            byte[] upcaseBuf = new byte[Math.Max(upcaseBytes.Length, upcaseWriteLen)];
            Array.Copy(upcaseBytes, 0, upcaseBuf, 0, upcaseBytes.Length);
            WriteBytes(disk, upcaseStartByte, upcaseBuf);

            long rootStartByte = heapStartByte + (long)(rootFirst - 2u) * clusBytes;
            byte[] rootBuf = new byte[clusBytes];
            int slot = 0;
            string cleanVolLbl = (part.Label ?? string.Empty).Trim();
            if (cleanVolLbl.Length > 11) cleanVolLbl = cleanVolLbl.Substring(0, 11);
            if (!string.IsNullOrEmpty(cleanVolLbl))
            {
                rootBuf[slot] = 0x83;
                rootBuf[slot + 1] = (byte)cleanVolLbl.Length;
                Encoding.Unicode.GetBytes(cleanVolLbl).CopyTo(rootBuf, slot + 2);
                slot += 32;
            }

            rootBuf[slot] = 0x81;
            rootBuf[slot + 1] = 0x00;
            BitConverter.GetBytes(2u).CopyTo(rootBuf, slot + 20);
            BitConverter.GetBytes(bitmapLenBytes).CopyTo(rootBuf, slot + 24);
            slot += 32;

            rootBuf[slot] = 0x82;
            BitConverter.GetBytes(upcaseChecksum).CopyTo(rootBuf, slot + 4);
            BitConverter.GetBytes(upcaseFirst).CopyTo(rootBuf, slot + 20);
            BitConverter.GetBytes((ulong)upcaseBytes.Length).CopyTo(rootBuf, slot + 24);

            WriteBytes(disk, rootStartByte, rootBuf);

            part.UUID = string.Format("{0:X4}-{1:X4}", (exId >> 16) & 0xFFFF, exId & 0xFFFF);
            part.UsedBytes = (long)totalUsedClusters * clusBytes;
            part.FreeBytes = Math.Max(0L, part.PartitionLength - part.UsedBytes.Value);
        }

        // =========================================================================
        // Multi-Group Ext2 / Ext3 / Ext4 Formatter with Full Linux metadata_csum CRC32C
        // =========================================================================

        public static void WriteRealExtFileSystem(DiskInfo disk, PartitionEntry part)
        {
            const uint blockSize = 4096u;
            const uint blocksPerGroup = 32768u;
            uint totalBlocks = (uint)Math.Min((long)uint.MaxValue, part.PartitionLength / blockSize);
            if (totalBlocks < 64u)
                throw new InvalidOperationException("Partition is too small for an Ext2/3/4 filesystem (< 256 KiB).");

            int numGroups = (int)((totalBlocks + blocksPerGroup - 1u) / blocksPerGroup);
            uint inodesPerGroup;
            if (numGroups == 1)
            {
                uint rawIpg = Math.Max(128u, (totalBlocks / 4u) & ~15u);
                uint maxSafeIpg = Math.Max(16u, (totalBlocks / 8u) * 16u);
                inodesPerGroup = Math.Min(rawIpg, maxSafeIpg);
            }
            else if (part.PartitionLength <= 16L * 1073741824L)
            {
                inodesPerGroup = 2048u;
            }
            else
            {
                inodesPerGroup = 1024u;
            }
            if (inodesPerGroup < 16u) inodesPerGroup = 16u;

            uint inodeTableBlocks = (inodesPerGroup * 256u) / blockSize;
            uint gdtBlocks = (uint)((numGroups * 32 + (int)blockSize - 1) / (int)blockSize);

            uint lastGroupBlocks = totalBlocks - (uint)(numGroups - 1) * blocksPerGroup;
            bool lastHasSuper = IsExtSparseSuperGroup(numGroups - 1);
            uint lastOverhead = (lastHasSuper ? (1u + gdtBlocks) : 0u) + 2u + inodeTableBlocks;
            if (numGroups > 1 && lastGroupBlocks <= lastOverhead + 8u)
            {
                totalBlocks = (uint)(numGroups - 1) * blocksPerGroup;
                numGroups--;
                gdtBlocks = (uint)((numGroups * 32 + (int)blockSize - 1) / (int)blockSize);
            }

            uint totalInodes = (uint)numGroups * inodesPerGroup;
            uint group0Blocks = Math.Min(blocksPerGroup, totalBlocks);
            uint g0FirstDataAbs = 1u + gdtBlocks + 2u + inodeTableBlocks;
            uint rootDirBlk = g0FirstDataAbs;
            uint lostFoundDirBlk = g0FirstDataAbs + 1u;
            uint afterDirsBlk = g0FirstDataAbs + 2u;

            bool wantJournal = (part.FileSystem == FileSystemType.Ext3 || part.FileSystem == FileSystemType.Ext4);
            bool isExt4 = (part.FileSystem == FileSystemType.Ext4);
            bool useMetadataCsum = isExt4;

            Guid extUuid = Guid.NewGuid();
            byte[] fsUuidBytes = FormatUuidBigEndianFirst3Fields(extUuid);
            uint csumSeed = Crc32C.UpdateRaw(0xFFFFFFFFu, fsUuidBytes, 0, 16);

            uint availGroup0 = group0Blocks > afterDirsBlk ? group0Blocks - afterDirsBlk : 0u;
            uint journalBlocks = 0u;
            if (wantJournal)
            {
                if (availGroup0 >= 1030u) journalBlocks = 1024u;
                else if (availGroup0 >= 264u) journalBlocks = 256u;
                else if (availGroup0 >= 24u) journalBlocks = Math.Min(128u, availGroup0 / 2u);
            }

            bool needExt3Indirect = (!isExt4 && journalBlocks > 12u);
            uint journalIndirectBlk = needExt3Indirect ? afterDirsBlk : 0u;
            uint journalStartBlk = needExt3Indirect ? (afterDirsBlk + 1u) : afterDirsBlk;
            uint g0UsedBlocks = afterDirsBlk + journalBlocks + (needExt3Indirect ? 1u : 0u);

            byte[] gdt = new byte[gdtBlocks * blockSize];
            uint totalFreeBlocks = 0u;
            uint totalFreeInodes = 0u;

            for (int g = 0; g < numGroups; g++)
            {
                bool hasSuper = IsExtSparseSuperGroup(g);
                uint groupStart = (uint)g * blocksPerGroup;
                uint groupBlocks = Math.Min(blocksPerGroup, totalBlocks - groupStart);
                uint prefix = hasSuper ? (1u + gdtBlocks) : 0u;

                uint blockBitmapBlk = groupStart + prefix;
                uint inodeBitmapBlk = blockBitmapBlk + 1u;
                uint inodeTableBlk = inodeBitmapBlk + 1u;
                uint metaUsedRel = prefix + 2u + inodeTableBlocks;
                uint groupUsedRel = (g == 0) ? g0UsedBlocks : metaUsedRel;

                ushort freeBlksG = (ushort)(groupBlocks > groupUsedRel ? Math.Min(65535u, groupBlocks - groupUsedRel) : 0u);
                ushort freeInodesG = (ushort)((g == 0) ? (inodesPerGroup - 11u) : inodesPerGroup);
                ushort usedDirsG = (ushort)(g == 0 ? 2 : 0);

                totalFreeBlocks += freeBlksG;
                totalFreeInodes += freeInodesG;

                byte[] blkBmp = new byte[blockSize];
                SetBitmapBits(blkBmp, 0u, Math.Min(blocksPerGroup, groupUsedRel));
                if (groupBlocks < blocksPerGroup)
                    SetBitmapBits(blkBmp, groupBlocks, blocksPerGroup);
                WriteBytes(disk, part.StartingOffset + (long)blockBitmapBlk * blockSize, blkBmp);

                byte[] inoBmp = new byte[blockSize];
                if (g == 0)
                    SetBitmapBits(inoBmp, 0u, Math.Min(inodesPerGroup, 11u));
                if (inodesPerGroup < blocksPerGroup)
                    SetBitmapBits(inoBmp, inodesPerGroup, blocksPerGroup);
                WriteBytes(disk, part.StartingOffset + (long)inodeBitmapBlk * blockSize, inoBmp);

                WriteZeroedRegion(disk, part.StartingOffset + (long)inodeTableBlk * blockSize, (long)inodeTableBlocks * blockSize);

                int dOff = g * 32;
                BitConverter.GetBytes(blockBitmapBlk).CopyTo(gdt, dOff + 0x00);
                BitConverter.GetBytes(inodeBitmapBlk).CopyTo(gdt, dOff + 0x04);
                BitConverter.GetBytes(inodeTableBlk).CopyTo(gdt, dOff + 0x08);
                BitConverter.GetBytes(freeBlksG).CopyTo(gdt, dOff + 0x0C);
                BitConverter.GetBytes(freeInodesG).CopyTo(gdt, dOff + 0x0E);
                BitConverter.GetBytes(usedDirsG).CopyTo(gdt, dOff + 0x10);

                if (useMetadataCsum)
                {
                    uint blkBmpCrc = Crc32C.UpdateRaw(csumSeed, blkBmp, 0, (int)(blocksPerGroup / 8u));
                    uint inoBmpCrc = Crc32C.UpdateRaw(csumSeed, inoBmp, 0, (int)(inodesPerGroup / 8u));
                    BitConverter.GetBytes((ushort)(blkBmpCrc & 0xFFFFu)).CopyTo(gdt, dOff + 0x18);
                    BitConverter.GetBytes((ushort)(inoBmpCrc & 0xFFFFu)).CopyTo(gdt, dOff + 0x1A);

                    ushort gdCrc = ComputeExt4GroupDescCsum(csumSeed, (uint)g, gdt, dOff, 32);
                    BitConverter.GetBytes(gdCrc).CopyTo(gdt, dOff + 0x1E);
                }
            }

            // Populate Group 0 Inode Table (Inode 2 = /, Inode 11 = /lost+found, Inode 8 = .journal)
            Guid journalUuid = Guid.NewGuid();
            byte[] journalUuidBytes = FormatUuidBigEndianFirst3Fields(journalUuid);
            uint g0InodeTableBlk = 1u + gdtBlocks + 2u;
            byte[] g0InodeTable = new byte[inodeTableBlocks * blockSize];

            WriteRealExtInode(g0InodeTable, 2, 0x41ED, blockSize, 3, 8u, rootDirBlk, 1, isExt4, null, 0u, useMetadataCsum, csumSeed);
            WriteRealExtInode(g0InodeTable, 11, 0x41C0, blockSize, 2, 8u, lostFoundDirBlk, 1, isExt4, null, 0u, useMetadataCsum, csumSeed);

            if (journalBlocks > 0u)
            {
                ulong jSize = (ulong)journalBlocks * blockSize;
                uint jIBlocks512 = (journalBlocks + (needExt3Indirect ? 1u : 0u)) * 8u;
                if (isExt4)
                {
                    WriteRealExtInode(g0InodeTable, 8, 0x8180, jSize, 1, jIBlocks512, journalStartBlk, (ushort)journalBlocks, true, null, 0u, useMetadataCsum, csumSeed);
                }
                else
                {
                    int directCnt = (int)Math.Min(12u, journalBlocks);
                    uint[] jDirect = new uint[directCnt];
                    for (int k = 0; k < directCnt; k++)
                        jDirect[k] = journalStartBlk + (uint)k;
                    WriteRealExtInode(g0InodeTable, 8, 0x8180, jSize, 1, jIBlocks512, 0u, 0, false, jDirect, journalIndirectBlk, false, 0u);

                    if (needExt3Indirect)
                    {
                        byte[] indBlk = new byte[blockSize];
                        int rem = (int)(journalBlocks - 12u);
                        int maxInd = (int)(blockSize / 4u);
                        for (int k = 0; k < rem && k < maxInd; k++)
                            BitConverter.GetBytes(journalStartBlk + 12u + (uint)k).CopyTo(indBlk, k * 4);
                        WriteBytes(disk, part.StartingOffset + (long)journalIndirectBlk * blockSize, indBlk);
                    }
                }

                byte[] jbdSb = new byte[blockSize];
                WriteUInt32BE(jbdSb, 0x00, 0xC03B3998u);
                WriteUInt32BE(jbdSb, 0x04, 4u);
                WriteUInt32BE(jbdSb, 0x08, 0u);
                WriteUInt32BE(jbdSb, 0x0C, blockSize);
                WriteUInt32BE(jbdSb, 0x10, journalBlocks);
                WriteUInt32BE(jbdSb, 0x14, 1u);
                WriteUInt32BE(jbdSb, 0x18, 1u);
                WriteUInt32BE(jbdSb, 0x1C, 0u);
                Array.Copy(journalUuidBytes, 0, jbdSb, 0x30, 16);
                WriteUInt32BE(jbdSb, 0x40, 1u);
                WriteBytes(disk, part.StartingOffset + (long)journalStartBlk * blockSize, jbdSb);
                if (journalBlocks > 1u)
                    WriteZeroedRegion(disk, part.StartingOffset + (long)(journalStartBlk + 1u) * blockSize, (long)(journalBlocks - 1u) * blockSize);
            }

            WriteBytes(disk, part.StartingOffset + (long)g0InodeTableBlk * blockSize, g0InodeTable);

            byte[] rootDir = new byte[blockSize];
            WriteExtDirBlockWithTail(rootDir, 2u, 0u, new[]
            {
                new ExtDirSpec(2u, 2, "."),
                new ExtDirSpec(2u, 2, ".."),
                new ExtDirSpec(11u, 2, "lost+found")
            }, useMetadataCsum, csumSeed);
            WriteBytes(disk, part.StartingOffset + (long)rootDirBlk * blockSize, rootDir);

            byte[] lfDir = new byte[blockSize];
            WriteExtDirBlockWithTail(lfDir, 11u, 0u, new[]
            {
                new ExtDirSpec(11u, 2, "."),
                new ExtDirSpec(2u, 2, "..")
            }, useMetadataCsum, csumSeed);
            WriteBytes(disk, part.StartingOffset + (long)lostFoundDirBlk * blockSize, lfDir);

            byte[] sb = new byte[1024];
            uint nowTs = (uint)Math.Max(1700000000L, (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
            BitConverter.GetBytes(totalInodes).CopyTo(sb, 0x00);
            BitConverter.GetBytes(totalBlocks).CopyTo(sb, 0x04);
            BitConverter.GetBytes(totalBlocks / 20u).CopyTo(sb, 0x08);
            BitConverter.GetBytes(totalFreeBlocks).CopyTo(sb, 0x0C);
            BitConverter.GetBytes(totalFreeInodes).CopyTo(sb, 0x10);
            BitConverter.GetBytes(0u).CopyTo(sb, 0x14);
            BitConverter.GetBytes(2u).CopyTo(sb, 0x18);
            BitConverter.GetBytes(2u).CopyTo(sb, 0x1C);
            BitConverter.GetBytes(blocksPerGroup).CopyTo(sb, 0x20);
            BitConverter.GetBytes(blocksPerGroup).CopyTo(sb, 0x24);
            BitConverter.GetBytes(inodesPerGroup).CopyTo(sb, 0x28);
            BitConverter.GetBytes(nowTs).CopyTo(sb, 0x30);
            BitConverter.GetBytes((ushort)0xFFFF).CopyTo(sb, 0x36);
            BitConverter.GetBytes((ushort)0xEF53).CopyTo(sb, 0x38);
            BitConverter.GetBytes((ushort)1).CopyTo(sb, 0x3A);
            BitConverter.GetBytes((ushort)1).CopyTo(sb, 0x3C);
            BitConverter.GetBytes(1u).CopyTo(sb, 0x4C);
            BitConverter.GetBytes(11u).CopyTo(sb, 0x54);
            BitConverter.GetBytes((ushort)256).CopyTo(sb, 0x58);

            uint compat = (wantJournal && journalBlocks > 0u) ? EXT4_FEATURE_COMPAT_HAS_JOURNAL : 0u;
            uint incompat = EXT4_FEATURE_INCOMPAT_FILETYPE |
                            (isExt4 ? (EXT4_FEATURE_INCOMPAT_EXTENTS | EXT4_FEATURE_INCOMPAT_CSUM_SEED) : 0u);
            uint roCompat = EXT4_FEATURE_RO_COMPAT_SPARSE_SUPER |
                            EXT4_FEATURE_RO_COMPAT_LARGE_FILE |
                            (isExt4 ? (EXT4_FEATURE_RO_COMPAT_EXTRA_ISIZE | EXT4_FEATURE_RO_COMPAT_METADATA_CSUM) : 0u);
            BitConverter.GetBytes(compat).CopyTo(sb, 0x5C);
            BitConverter.GetBytes(incompat).CopyTo(sb, 0x60);
            BitConverter.GetBytes(roCompat).CopyTo(sb, 0x64);

            Array.Copy(fsUuidBytes, 0, sb, 0x68, 16);
            string extLbl = part.Label ?? string.Empty;
            if (extLbl.Length > 16) extLbl = extLbl.Substring(0, 16);
            Encoding.UTF8.GetBytes(extLbl).CopyTo(sb, 0x78);

            if (journalBlocks > 0u)
            {
                Array.Copy(journalUuidBytes, 0, sb, 0xD0, 16);
                BitConverter.GetBytes(8u).CopyTo(sb, 0xE0);
            }
            BitConverter.GetBytes((ushort)32).CopyTo(sb, 0xFE);
            BitConverter.GetBytes(nowTs).CopyTo(sb, 0x108);
            if (isExt4)
            {
                BitConverter.GetBytes((ushort)32).CopyTo(sb, 0x15C); // s_min_extra_isize
                BitConverter.GetBytes((ushort)32).CopyTo(sb, 0x15E); // s_want_extra_isize
            }
            if (useMetadataCsum)
            {
                sb[0x175] = 1; // EXT4_CRC32C_CHKSUM
                BitConverter.GetBytes(csumSeed).CopyTo(sb, 0x270); // s_checksum_seed
                uint sbCrc = Crc32C.UpdateRaw(0xFFFFFFFFu, sb, 0, 0x3FC);
                BitConverter.GetBytes(sbCrc).CopyTo(sb, 0x3FC);
            }

            byte[] block0 = new byte[blockSize];
            Array.Copy(sb, 0, block0, 1024, 1024);
            WriteBytes(disk, part.StartingOffset, block0);
            WriteBytes(disk, part.StartingOffset + blockSize, gdt);

            byte[] backupBlock = new byte[blockSize];
            byte[] sbCopy = new byte[1024];
            for (int g = 1; g < numGroups; g++)
            {
                if (!IsExtSparseSuperGroup(g)) continue;
                long gStartByte = (long)g * blocksPerGroup * blockSize;
                Array.Copy(sb, 0, sbCopy, 0, 1024);
                BitConverter.GetBytes((ushort)g).CopyTo(sbCopy, 0x5A); // s_block_group_nr
                if (useMetadataCsum)
                {
                    uint bkSbCrc = Crc32C.UpdateRaw(0xFFFFFFFFu, sbCopy, 0, 0x3FC);
                    BitConverter.GetBytes(bkSbCrc).CopyTo(sbCopy, 0x3FC);
                }
                Array.Clear(backupBlock, 0, backupBlock.Length);
                Array.Copy(sbCopy, 0, backupBlock, 0, 1024);
                WriteBytes(disk, part.StartingOffset + gStartByte, backupBlock);
                WriteBytes(disk, part.StartingOffset + gStartByte + blockSize, gdt);
            }

            part.UUID = FormatRfcUuid(fsUuidBytes);
            part.FreeBytes = Math.Min(part.PartitionLength, (long)totalFreeBlocks * blockSize);
            part.UsedBytes = Math.Max(0L, part.PartitionLength - part.FreeBytes.Value);
        }

        public static ushort ComputeExt4GroupDescCsum(uint csumSeed, uint groupNumber, byte[] gdBuf, int gdOffset, int descSize)
        {
            uint crc = Crc32C.UpdateRawUInt32LE(csumSeed, groupNumber);
            crc = Crc32C.UpdateRaw(crc, gdBuf, gdOffset, 0x1E);
            if (descSize > 32)
            {
                byte[] zero2 = new byte[2];
                crc = Crc32C.UpdateRaw(crc, zero2, 0, 2);
                crc = Crc32C.UpdateRaw(crc, gdBuf, gdOffset + 32, descSize - 32);
            }
            return (ushort)(crc & 0xFFFFu);
        }

        public static uint ComputeExt4InodeCsum(uint csumSeed, uint inodeNumber, byte[] inodeBuf, int inodeOffset, int inodeSize)
        {
            byte[] copy = new byte[inodeSize];
            Array.Copy(inodeBuf, inodeOffset, copy, 0, inodeSize);
            if (inodeSize >= 128)
            {
                copy[0x7C] = 0; copy[0x7D] = 0;
            }
            if (inodeSize >= 132)
            {
                copy[0x82] = 0; copy[0x83] = 0;
            }

            uint gen = BitConverter.ToUInt32(copy, 0x64);
            uint crc = Crc32C.UpdateRawUInt32LE(csumSeed, inodeNumber);
            crc = Crc32C.UpdateRawUInt32LE(crc, gen);
            crc = Crc32C.UpdateRaw(crc, copy, 0, inodeSize);
            return crc;
        }

        private static void WriteRealExtInode(
            byte[] inodeTableBuf,
            int inodeNum,
            ushort mode,
            ulong sizeBytes,
            ushort linksCount,
            uint iBlocks512,
            uint blockNum,
            ushort extentLen,
            bool useExtents,
            uint[] directBlocks,
            uint indirectBlock,
            bool writeCsum,
            uint csumSeed)
        {
            int off = (inodeNum - 1) * 256;
            if (off < 0 || off + 256 > inodeTableBuf.Length) return;

            BitConverter.GetBytes(mode).CopyTo(inodeTableBuf, off + 0x00);
            BitConverter.GetBytes((ushort)0).CopyTo(inodeTableBuf, off + 0x02);
            BitConverter.GetBytes((uint)(sizeBytes & 0xFFFFFFFFUL)).CopyTo(inodeTableBuf, off + 0x04);
            uint ts = (uint)Math.Max(1700000000L, (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
            BitConverter.GetBytes(ts).CopyTo(inodeTableBuf, off + 0x08);
            BitConverter.GetBytes(ts).CopyTo(inodeTableBuf, off + 0x0C);
            BitConverter.GetBytes(ts).CopyTo(inodeTableBuf, off + 0x10);
            BitConverter.GetBytes((ushort)0).CopyTo(inodeTableBuf, off + 0x18);
            BitConverter.GetBytes(linksCount).CopyTo(inodeTableBuf, off + 0x1A);
            BitConverter.GetBytes(iBlocks512).CopyTo(inodeTableBuf, off + 0x1C);
            BitConverter.GetBytes((uint)(sizeBytes >> 32)).CopyTo(inodeTableBuf, off + 0x6C);
            BitConverter.GetBytes((ushort)32).CopyTo(inodeTableBuf, off + 0x80); // i_extra_isize

            if (useExtents)
            {
                BitConverter.GetBytes(0x80000u).CopyTo(inodeTableBuf, off + 0x20);
                BitConverter.GetBytes((ushort)0xF30A).CopyTo(inodeTableBuf, off + 0x28);
                BitConverter.GetBytes((ushort)1).CopyTo(inodeTableBuf, off + 0x2A);
                BitConverter.GetBytes((ushort)4).CopyTo(inodeTableBuf, off + 0x2C);
                BitConverter.GetBytes((ushort)0).CopyTo(inodeTableBuf, off + 0x2E);
                BitConverter.GetBytes(0u).CopyTo(inodeTableBuf, off + 0x34);
                BitConverter.GetBytes(extentLen).CopyTo(inodeTableBuf, off + 0x38);
                BitConverter.GetBytes((ushort)0).CopyTo(inodeTableBuf, off + 0x3A);
                BitConverter.GetBytes(blockNum).CopyTo(inodeTableBuf, off + 0x3C);
            }
            else if (directBlocks != null)
            {
                int cnt = Math.Min(12, directBlocks.Length);
                for (int k = 0; k < cnt; k++)
                    BitConverter.GetBytes(directBlocks[k]).CopyTo(inodeTableBuf, off + 0x28 + k * 4);
                if (indirectBlock != 0)
                    BitConverter.GetBytes(indirectBlock).CopyTo(inodeTableBuf, off + 0x28 + 12 * 4);
            }
            else
            {
                BitConverter.GetBytes(blockNum).CopyTo(inodeTableBuf, off + 0x28);
            }

            if (writeCsum)
            {
                uint crc = ComputeExt4InodeCsum(csumSeed, (uint)inodeNum, inodeTableBuf, off, 256);
                BitConverter.GetBytes((ushort)(crc & 0xFFFFu)).CopyTo(inodeTableBuf, off + 0x7C);
                BitConverter.GetBytes((ushort)(crc >> 16)).CopyTo(inodeTableBuf, off + 0x82);
            }
        }

        private sealed class ExtDirSpec
        {
            public uint Inode;
            public byte FileType;
            public string Name;
            public ExtDirSpec(uint inode, byte fileType, string name)
            {
                Inode = inode;
                FileType = fileType;
                Name = name;
            }
        }

        private static void WriteExtDirBlockWithTail(
            byte[] blockBuf,
            uint dirInodeNum,
            uint dirGen,
            ExtDirSpec[] entries,
            bool useMetadataCsum,
            uint csumSeed)
        {
            int limit = useMetadataCsum ? (blockBuf.Length - 12) : blockBuf.Length;
            int pos = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(entries[i].Name);
                int minRecLen = ((8 + nameBytes.Length + 3) / 4) * 4;
                if (pos + minRecLen > limit) break;

                ushort recLen = (i == entries.Length - 1) ? (ushort)(limit - pos) : (ushort)minRecLen;
                BitConverter.GetBytes(entries[i].Inode).CopyTo(blockBuf, pos + 0);
                BitConverter.GetBytes(recLen).CopyTo(blockBuf, pos + 4);
                blockBuf[pos + 6] = (byte)nameBytes.Length;
                blockBuf[pos + 7] = entries[i].FileType;
                Array.Copy(nameBytes, 0, blockBuf, pos + 8, nameBytes.Length);
                pos += recLen;
            }

            if (useMetadataCsum)
            {
                int tailOff = blockBuf.Length - 12;
                BitConverter.GetBytes(0u).CopyTo(blockBuf, tailOff + 0);
                BitConverter.GetBytes((ushort)12).CopyTo(blockBuf, tailOff + 4);
                blockBuf[tailOff + 6] = 0;
                blockBuf[tailOff + 7] = 0xDE; // EXT4_FT_DIR_CSUM

                uint crc = Crc32C.UpdateRawUInt32LE(csumSeed, dirInodeNum);
                crc = Crc32C.UpdateRawUInt32LE(crc, dirGen);
                crc = Crc32C.UpdateRaw(crc, blockBuf, 0, tailOff);
                BitConverter.GetBytes(crc).CopyTo(blockBuf, tailOff + 8);
            }
        }

        // =========================================================================
        // Safe In-Place Relabeling (ONLY on Spec-Supported Filesystems)
        // =========================================================================

        public static void UpdateFileSystemLabelInPlace(DiskInfo disk, PartitionEntry part)
        {
            if (disk == null || part == null || part.IsUnallocated || part.IsExtendedContainer)
                return;
            string relabelReason;
            if (!FileSystemCapabilities.CanRelabelInPlace(part.FileSystem, disk.IsVirtualImage && !disk.IsLoopbackAttachedVhd, out relabelReason))
                throw new NotSupportedException(relabelReason);

            int sec = Math.Max(512, disk.LogicalSectorSize);
            int headerLen = (int)Math.Min(65536L, part.PartitionLength);
            byte[] buf = ReadBytes(disk, part.StartingOffset, headerLen);
            if (buf.Length < sec) return;

            if (MatchesAscii(buf, 3, "EXFAT   ") && buf[0x6C] >= 9 && buf[0x6C] <= 12)
            {
                int exSec = 1 << buf[0x6C];
                int spcShift = buf[0x6D];
                uint heapOff = BitConverter.ToUInt32(buf, 0x58);
                uint rootClus = BitConverter.ToUInt32(buf, 0x60);
                long clusBytes = (long)exSec << spcShift;
                long rootByteOff = ((long)heapOff + (long)(rootClus - 2u) * (1L << spcShift)) * exSec;
                if (rootByteOff + exSec <= part.PartitionLength)
                {
                    int readClus = (int)Math.Min(65536L, clusBytes);
                    byte[] rootBuf = ReadBytes(disk, part.StartingOffset + rootByteOff, readClus);
                    string cleanLbl = (part.Label ?? string.Empty).Trim();
                    if (cleanLbl.Length > 11) cleanLbl = cleanLbl.Substring(0, 11);

                    bool updated = false;
                    for (int off = 0; off + 32 <= rootBuf.Length; off += 32)
                    {
                        byte t = rootBuf[off];
                        if (t == 0x83 || t == 0x03)
                        {
                            Array.Clear(rootBuf, off, 32);
                            if (cleanLbl.Length > 0)
                            {
                                rootBuf[off] = 0x83;
                                rootBuf[off + 1] = (byte)cleanLbl.Length;
                                Encoding.Unicode.GetBytes(cleanLbl).CopyTo(rootBuf, off + 2);
                            }
                            else
                            {
                                rootBuf[off] = 0x03;
                            }
                            updated = true;
                            break;
                        }
                        if (t == 0x00)
                        {
                            if (cleanLbl.Length > 0)
                            {
                                rootBuf[off] = 0x83;
                                rootBuf[off + 1] = (byte)cleanLbl.Length;
                                Encoding.Unicode.GetBytes(cleanLbl).CopyTo(rootBuf, off + 2);
                                updated = true;
                            }
                            break;
                        }
                    }
                    if (updated)
                        WriteBytes(disk, part.StartingOffset + rootByteOff, rootBuf);
                }
                return;
            }

            if (buf.Length >= 96 && MatchesAscii(buf, 0x52, "FAT32   "))
            {
                int bps = BitConverter.ToUInt16(buf, 0x0B);
                if (bps < 512) bps = sec;
                byte[] bs = new byte[bps];
                Array.Copy(buf, 0, bs, 0, bps);
                string fatLbl = SanitizeFatLabel(part.Label, false);
                Encoding.ASCII.GetBytes(fatLbl).CopyTo(bs, 0x47);
                WriteBytes(disk, part.StartingOffset, bs);

                ushort bkBoot = BitConverter.ToUInt16(bs, 0x32);
                ushort rsvd = BitConverter.ToUInt16(bs, 0x0E);
                if (bkBoot > 0 && bkBoot < rsvd)
                    WriteBytes(disk, part.StartingOffset + (long)bkBoot * bps, bs);
                return;
            }

            if (buf.Length >= 64 && MatchesAscii(buf, 0x36, "FAT16   "))
            {
                int bps = BitConverter.ToUInt16(buf, 0x0B);
                if (bps < 512) bps = sec;
                byte[] bs = new byte[bps];
                Array.Copy(buf, 0, bs, 0, bps);
                string fat16Lbl = SanitizeFatLabel(part.Label, false);
                Encoding.ASCII.GetBytes(fat16Lbl).CopyTo(bs, 0x2B);
                WriteBytes(disk, part.StartingOffset, bs);
                return;
            }

            if (buf.Length >= 2048 && BitConverter.ToUInt16(buf, 0x438) == 0xEF53)
            {
                uint logBlk = BitConverter.ToUInt32(buf, 0x418);
                uint blockSize = 1024u << (int)Math.Min(6u, logBlk);
                uint blocksPerGroup = BitConverter.ToUInt32(buf, 0x420);
                uint totalBlocks = BitConverter.ToUInt32(buf, 0x404);
                uint roCompat = BitConverter.ToUInt32(buf, 0x464);
                bool hasMetaCsum = (roCompat & EXT4_FEATURE_RO_COMPAT_METADATA_CSUM) != 0;

                byte[] sb = new byte[1024];
                Array.Copy(buf, 1024, sb, 0, 1024);
                Array.Clear(sb, 0x78, 16);
                string extLbl = part.Label ?? string.Empty;
                if (extLbl.Length > 16) extLbl = extLbl.Substring(0, 16);
                Encoding.UTF8.GetBytes(extLbl).CopyTo(sb, 0x78);

                if (hasMetaCsum)
                {
                    uint sbCrc = Crc32C.UpdateRaw(0xFFFFFFFFu, sb, 0, 0x3FC);
                    BitConverter.GetBytes(sbCrc).CopyTo(sb, 0x3FC);
                }

                byte[] block0 = ReadBytes(disk, part.StartingOffset, (int)Math.Max(2048u, blockSize));
                Array.Copy(sb, 0, block0, 1024, 1024);
                WriteBytes(disk, part.StartingOffset, block0);

                // Sync sparse backup superblocks so e2fsck stays 100% happy!
                if (blocksPerGroup > 0 && blockSize >= 4096u)
                {
                    int numGroups = (int)((totalBlocks + blocksPerGroup - 1u) / blocksPerGroup);
                    for (int g = 1; g < numGroups; g++)
                    {
                        if (!IsExtSparseSuperGroup(g)) continue;
                        long gOff = part.StartingOffset + (long)g * blocksPerGroup * blockSize;
                        if (gOff + blockSize > part.EndOffset) break;

                        byte[] bkBlk = ReadBytes(disk, gOff, (int)blockSize);
                        if (bkBlk.Length == blockSize && BitConverter.ToUInt16(bkBlk, 0x38) == 0xEF53)
                        {
                            Array.Clear(bkBlk, 0x78, 16);
                            Encoding.UTF8.GetBytes(extLbl).CopyTo(bkBlk, 0x78);
                            if (hasMetaCsum)
                            {
                                uint bkCrc = Crc32C.UpdateRaw(0xFFFFFFFFu, bkBlk, 0, 0x3FC);
                                BitConverter.GetBytes(bkCrc).CopyTo(bkBlk, 0x3FC);
                            }
                            WriteBytes(disk, gOff, bkBlk);
                        }
                    }
                }
                return;
            }

            if (buf.Length >= 4096 && MatchesAscii(buf, 4086, "SWAPSPACE2"))
            {
                bool hib;
                int sOff;
                if (TryDetectLinuxSwapSignature(buf, out hib, out sOff) && hib)
                    throw new InvalidOperationException("Cannot relabel a hibernated Linux Swap partition.");

                int writeLen = Math.Max(4096, ((4096 + sec - 1) / sec) * sec);
                byte[] swapHdr = new byte[writeLen];
                Array.Copy(buf, 0, swapHdr, 0, Math.Min(buf.Length, writeLen));
                Array.Clear(swapHdr, 0x41C, 16);
                string swapLbl = part.Label ?? "swap";
                if (swapLbl.Length > 16) swapLbl = swapLbl.Substring(0, 16);
                Encoding.UTF8.GetBytes(swapLbl).CopyTo(swapHdr, 0x41C);
                WriteBytes(disk, part.StartingOffset, swapHdr);
            }
        }

        // =========================================================================
        // Post-Move Boot Sector Offset Sync & Post-Clone Serial/UUID Randomization
        // =========================================================================

        public static void SyncBootSectorHiddenOffsetAfterMove(
            DiskInfo disk,
            PartitionEntry part,
            Win32DiskInterop.PhysicalRawSession activeSession)
        {
            if (disk == null || part == null || part.PartitionLength < 4096L)
                return;

            int sec = Math.Max(512, disk.LogicalSectorSize);
            Func<long, int, byte[]> readFn = activeSession != null
                ? (Func<long, int, byte[]>)(delegate(long off, int len) { return activeSession.ReadAt(off, len); })
                : (Func<long, int, byte[]>)(delegate(long off, int len) { return ReadBytes(disk, off, len); });

            Action<long, byte[]> writeFn = activeSession != null
                ? (Action<long, byte[]>)(delegate(long off, byte[] d) { activeSession.WriteAt(off, d); })
                : (Action<long, byte[]>)(delegate(long off, byte[] d) { WriteBytes(disk, off, d); });

            byte[] head = readFn(part.StartingOffset, sec * 12);
            if (head == null || head.Length < sec)
                return;

            uint newHidd = (uint)Math.Min((ulong)uint.MaxValue, (ulong)(part.StartingOffset / sec));

            // 1. NTFS: update BPB_HiddSec (+0x1C) in Primary Boot Sector + Backup Boot Sector (PartitionLength - sec)
            if (MatchesAscii(head, 3, "NTFS    "))
            {
                byte[] bs = new byte[sec];
                Array.Copy(head, 0, bs, 0, sec);
                BitConverter.GetBytes(newHidd).CopyTo(bs, 0x1C);
                writeFn(part.StartingOffset, bs);

                long backupOff = part.StartingOffset + part.PartitionLength - sec;
                byte[] bk = readFn(backupOff, sec);
                if (bk != null && bk.Length == sec && MatchesAscii(bk, 3, "NTFS    "))
                {
                    BitConverter.GetBytes(newHidd).CopyTo(bk, 0x1C);
                    writeFn(backupOff, bk);
                }
                return;
            }

            // 2. FAT32: update BPB_HiddSec (+0x1C) in Primary + Backup Boot Sector
            if (head.Length >= 96 && MatchesAscii(head, 0x52, "FAT32   "))
            {
                int bps = BitConverter.ToUInt16(head, 0x0B);
                if (bps < 512 || bps > head.Length) bps = sec;
                byte[] bs = new byte[bps];
                Array.Copy(head, 0, bs, 0, bps);
                BitConverter.GetBytes((uint)Math.Min((ulong)uint.MaxValue, (ulong)(part.StartingOffset / bps))).CopyTo(bs, 0x1C);
                writeFn(part.StartingOffset, bs);

                ushort bkBoot = BitConverter.ToUInt16(bs, 0x32);
                ushort rsvd = BitConverter.ToUInt16(bs, 0x0E);
                if (bkBoot > 0 && bkBoot < rsvd)
                    writeFn(part.StartingOffset + (long)bkBoot * bps, bs);
                return;
            }

            // 3. FAT16: update BPB_HiddSec (+0x1C)
            if (head.Length >= 64 && MatchesAscii(head, 0x36, "FAT16   "))
            {
                int bps = BitConverter.ToUInt16(head, 0x0B);
                if (bps < 512 || bps > head.Length) bps = sec;
                byte[] bs = new byte[bps];
                Array.Copy(head, 0, bs, 0, bps);
                BitConverter.GetBytes((uint)Math.Min((ulong)uint.MaxValue, (ulong)(part.StartingOffset / bps))).CopyTo(bs, 0x1C);
                writeFn(part.StartingOffset, bs);
                return;
            }

            // 4. exFAT: update PartitionOffset (+0x40), recompute sector 11 checksum, write Main + Backup Boot Regions
            if (MatchesAscii(head, 3, "EXFAT   ") && head.Length >= 0x70 && head[0x6C] >= 9 && head[0x6C] <= 12)
            {
                int exSec = 1 << head[0x6C];
                if (part.PartitionLength >= 24L * exSec)
                {
                    byte[] mainBoot = readFn(part.StartingOffset, 12 * exSec);
                    if (mainBoot != null && mainBoot.Length == 12 * exSec)
                    {
                        ulong partOffSectors = (ulong)(part.StartingOffset / exSec);
                        BitConverter.GetBytes(partOffSectors).CopyTo(mainBoot, 0x40);
                        uint chk = ComputeExFatChecksum(mainBoot, 11 * exSec, true);
                        byte[] chkB = BitConverter.GetBytes(chk);
                        int slots = exSec / 4;
                        for (int i = 0; i < slots; i++)
                            Array.Copy(chkB, 0, mainBoot, 11 * exSec + i * 4, 4);

                        writeFn(part.StartingOffset, mainBoot);
                        writeFn(part.StartingOffset + 12L * exSec, mainBoot);
                    }
                }
            }
        }

        public static void RandomizeClonedVolumeIdentity(
            DiskInfo destDisk,
            PartitionEntry destPart,
            Win32DiskInterop.PhysicalRawSession activeSession)
        {
            if (destDisk == null || destPart == null || destPart.PartitionLength < 4096L)
                return;

            SyncBootSectorHiddenOffsetAfterMove(destDisk, destPart, activeSession);

            int sec = Math.Max(512, destDisk.LogicalSectorSize);
            Func<long, int, byte[]> readFn = activeSession != null
                ? (Func<long, int, byte[]>)(delegate(long off, int len) { return activeSession.ReadAt(off, len); })
                : (Func<long, int, byte[]>)(delegate(long off, int len) { return ReadBytes(destDisk, off, len); });

            Action<long, byte[]> writeFn = activeSession != null
                ? (Action<long, byte[]>)(delegate(long off, byte[] d) { activeSession.WriteAt(off, d); })
                : (Action<long, byte[]>)(delegate(long off, byte[] d) { WriteBytes(destDisk, off, d); });

            byte[] head = readFn(destPart.StartingOffset, Math.Max(4096, sec * 12));
            if (head == null || head.Length < sec)
                return;

            // NTFS 64-bit VolumeSerialNumber at +0x48
            if (MatchesAscii(head, 3, "NTFS    "))
            {
                ulong newSerial = ((ulong)GenerateRandomVolumeId32() << 32) | GenerateRandomVolumeId32();
                byte[] bs = new byte[sec];
                Array.Copy(head, 0, bs, 0, sec);
                BitConverter.GetBytes(newSerial).CopyTo(bs, 0x48);
                writeFn(destPart.StartingOffset, bs);

                long backupOff = destPart.StartingOffset + destPart.PartitionLength - sec;
                byte[] bk = readFn(backupOff, sec);
                if (bk != null && bk.Length == sec && MatchesAscii(bk, 3, "NTFS    "))
                {
                    BitConverter.GetBytes(newSerial).CopyTo(bk, 0x48);
                    writeFn(backupOff, bk);
                }
                destPart.UUID = newSerial.ToString("X16");
                return;
            }

            // FAT32 32-bit BS_VolID at +0x43
            if (head.Length >= 96 && MatchesAscii(head, 0x52, "FAT32   "))
            {
                int bps = BitConverter.ToUInt16(head, 0x0B);
                if (bps < 512 || bps > head.Length) bps = sec;
                uint newId = GenerateRandomVolumeId32();
                byte[] bs = new byte[bps];
                Array.Copy(head, 0, bs, 0, bps);
                BitConverter.GetBytes(newId).CopyTo(bs, 0x43);
                writeFn(destPart.StartingOffset, bs);

                ushort bkBoot = BitConverter.ToUInt16(bs, 0x32);
                ushort rsvd = BitConverter.ToUInt16(bs, 0x0E);
                if (bkBoot > 0 && bkBoot < rsvd)
                    writeFn(destPart.StartingOffset + (long)bkBoot * bps, bs);
                destPart.UUID = string.Format("{0:X4}-{1:X4}", (newId >> 16) & 0xFFFF, newId & 0xFFFF);
                return;
            }

            // FAT16 32-bit BS_VolID at +0x27
            if (head.Length >= 64 && MatchesAscii(head, 0x36, "FAT16   "))
            {
                int bps = BitConverter.ToUInt16(head, 0x0B);
                if (bps < 512 || bps > head.Length) bps = sec;
                uint newId = GenerateRandomVolumeId32();
                byte[] bs = new byte[bps];
                Array.Copy(head, 0, bs, 0, bps);
                BitConverter.GetBytes(newId).CopyTo(bs, 0x27);
                writeFn(destPart.StartingOffset, bs);
                destPart.UUID = string.Format("{0:X4}-{1:X4}", (newId >> 16) & 0xFFFF, newId & 0xFFFF);
                return;
            }

            // exFAT 32-bit VolumeSerialNumber at +0x64
            if (MatchesAscii(head, 3, "EXFAT   ") && head.Length >= 0x70 && head[0x6C] >= 9 && head[0x6C] <= 12)
            {
                int exSec = 1 << head[0x6C];
                byte[] mainBoot = readFn(destPart.StartingOffset, 12 * exSec);
                if (mainBoot != null && mainBoot.Length == 12 * exSec)
                {
                    uint newId = GenerateRandomVolumeId32();
                    BitConverter.GetBytes(newId).CopyTo(mainBoot, 0x64);
                    uint chk = ComputeExFatChecksum(mainBoot, 11 * exSec, true);
                    byte[] chkB = BitConverter.GetBytes(chk);
                    int slots = exSec / 4;
                    for (int i = 0; i < slots; i++)
                        Array.Copy(chkB, 0, mainBoot, 11 * exSec + i * 4, 4);

                    writeFn(destPart.StartingOffset, mainBoot);
                    writeFn(destPart.StartingOffset + 12L * exSec, mainBoot);
                    destPart.UUID = string.Format("{0:X4}-{1:X4}", (newId >> 16) & 0xFFFF, newId & 0xFFFF);
                }
                return;
            }

            // Ext2/3/4: safe UUID randomization when !metadata_csum OR when INCOMPAT_CSUM_SEED is set!
            if (head.Length >= 2048 && BitConverter.ToUInt16(head, 0x438) == 0xEF53)
            {
                uint incompat = BitConverter.ToUInt32(head, 0x460);
                uint roCompat = BitConverter.ToUInt32(head, 0x464);
                bool hasMetaCsum = (roCompat & EXT4_FEATURE_RO_COMPAT_METADATA_CSUM) != 0;
                bool hasCsumSeed = (incompat & EXT4_FEATURE_INCOMPAT_CSUM_SEED) != 0;

                if (!hasMetaCsum || hasCsumSeed)
                {
                    byte[] newUuid = FormatUuidBigEndianFirst3Fields(Guid.NewGuid());
                    uint logBlk = BitConverter.ToUInt32(head, 0x418);
                    uint blockSize = 1024u << (int)Math.Min(6u, logBlk);
                    uint blocksPerGroup = BitConverter.ToUInt32(head, 0x420);
                    uint totalBlocks = BitConverter.ToUInt32(head, 0x404);

                    byte[] block0 = readFn(destPart.StartingOffset, (int)Math.Max(2048u, blockSize));
                    Array.Copy(newUuid, 0, block0, 1024 + 0x68, 16);
                    if (hasMetaCsum)
                    {
                        uint sbCrc = Crc32C.UpdateRaw(0xFFFFFFFFu, block0, 1024, 0x3FC);
                        BitConverter.GetBytes(sbCrc).CopyTo(block0, 1024 + 0x3FC);
                    }
                    writeFn(destPart.StartingOffset, block0);

                    if (blocksPerGroup > 0 && blockSize >= 4096u)
                    {
                        int numGroups = (int)((totalBlocks + blocksPerGroup - 1u) / blocksPerGroup);
                        for (int g = 1; g < numGroups; g++)
                        {
                            if (!IsExtSparseSuperGroup(g)) continue;
                            long gOff = destPart.StartingOffset + (long)g * blocksPerGroup * blockSize;
                            if (gOff + blockSize > destPart.EndOffset) break;

                            byte[] bkBlk = readFn(gOff, (int)blockSize);
                            if (bkBlk != null && bkBlk.Length == blockSize && BitConverter.ToUInt16(bkBlk, 0x38) == 0xEF53)
                            {
                                Array.Copy(newUuid, 0, bkBlk, 0x68, 16);
                                if (hasMetaCsum)
                                {
                                    uint bkCrc = Crc32C.UpdateRaw(0xFFFFFFFFu, bkBlk, 0, 0x3FC);
                                    BitConverter.GetBytes(bkCrc).CopyTo(bkBlk, 0x3FC);
                                }
                                writeFn(gOff, bkBlk);
                            }
                        }
                    }

                    destPart.UUID = FormatRfcUuid(newUuid);
                }
            }
        }

        // =========================================================================
        // First-Class Partition -> Check Verifiers (OS Chkdsk + Foreign Spec Verifiers)
        // =========================================================================

        private sealed class DiskInfoRawIoAdapter : IRawDiskIo
        {
            private readonly DiskInfo _disk;
            public DiskInfoRawIoAdapter(DiskInfo disk) { _disk = disk; }
            public byte[] ReadAt(long diskOffset, int length) { return ReadBytes(_disk, diskOffset, length); }
            public void WriteAt(long diskOffset, byte[] data) { throw new InvalidOperationException("Read-only Check adapter cannot write."); }
            public void Flush() { }
        }

        public static bool CheckPartitionIntegrity(
            DiskInfo disk,
            PartitionEntry part,
            bool repairErrors,
            Func<bool> isCancelled,
            Action<string> onLog,
            out string report)
        {
            report = string.Empty;
            if (disk == null || part == null || part.IsUnallocated || part.IsExtendedContainer)
            {
                report = "No valid data partition selected for verification.";
                return false;
            }

            // 1. Mounted Windows-native filesystem on an attached physical/loopback disk -> chkdsk.exe
            bool isWinNative = part.FileSystem == FileSystemType.NTFS ||
                               part.FileSystem == FileSystemType.WindowsRecovery ||
                               part.FileSystem == FileSystemType.FAT32 ||
                               part.FileSystem == FileSystemType.EfiSystem ||
                               part.FileSystem == FileSystemType.FAT16 ||
                               part.FileSystem == FileSystemType.exFAT ||
                               part.FileSystem == FileSystemType.ReFS ||
                               (part.IsBitLockerEncrypted && part.IsBitLockerUnlocked);

            if (!disk.IsVirtualImage && isWinNative)
            {
                string volTarget = !string.IsNullOrEmpty(part.DriveLetter)
                    ? part.DriveLetter
                    : (!string.IsNullOrEmpty(part.VolumeGuidPath) ? part.VolumeGuidPath : string.Empty);

                if (!string.IsNullOrEmpty(volTarget) && Win32DiskInterop.IsAdministrator())
                {
                    if (onLog != null)
                        onLog("Invoking native Windows chkdsk on " + volTarget + (repairErrors ? " (/F /X)..." : " (read-only verify)..."));
                    return Win32DiskInterop.RunNativeChkdskOnVolume(volTarget, repairErrors, isCancelled, onLog, out report);
                }
            }

            if (repairErrors)
            {
                report = "Offline repair (/F) is only supported on mounted Windows volumes via chkdsk; running strict read-only spec check instead.";
                if (onLog != null) onLog(report);
            }

            // 2. Userspace read-only structural & checksum verifiers
            try
            {
                IRawDiskIo roIo = new DiskInfoRawIoAdapter(disk);

                switch (part.FileSystem)
                {
                    case FileSystemType.exFAT:
                        ExFatResizer.VerifyExFatVolumeIntegrity(roIo, part.StartingOffset, part.PartitionLength);
                        report = "exFAT volume verified: Main == Backup Boot Regions, Boot Checksum, Up-Case Checksum, EntrySetChecksums, and Allocation Bitmap 100% consistent.";
                        return true;

                    case FileSystemType.FAT32:
                    case FileSystemType.EfiSystem:
                    case FileSystemType.FAT16:
                        FatResizer.VerifyFatVolumeIntegrity(roIo, part.StartingOffset, part.PartitionLength, out report);
                        return true;

                    case FileSystemType.Ext2:
                    case FileSystemType.Ext3:
                    case FileSystemType.Ext4:
                        VerifyExtVolumeIntegrity(disk, part, isCancelled, out report);
                        return true;

                    case FileSystemType.Btrfs:
                        VerifyBtrfsSuperAndRoots(disk, part, out report);
                        return true;

                    case FileSystemType.APFS:
                        VerifyApfsContainerAndVolume(disk, part, out report);
                        return true;

                    case FileSystemType.HFSPlus:
                    case FileSystemType.HFS:
                        VerifyHfsVolume(disk, part, out report);
                        return true;

                    case FileSystemType.XFS:
                        VerifyXfsVolume(disk, part, out report);
                        return true;

                    case FileSystemType.ISO9660:
                        VerifyIso9660Volume(disk, part, out report);
                        return true;

                    case FileSystemType.LinuxSwap:
                        byte[] swapHead = ReadBytes(disk, part.StartingOffset, (int)Math.Min(65536L, part.PartitionLength));
                        bool hib;
                        int sigOff;
                        if (!TryDetectLinuxSwapSignature(swapHead, out hib, out sigOff))
                        {
                            report = "Missing SWAPSPACE2 signature.";
                            return false;
                        }
                        report = hib
                            ? "WARNING: Linux Swap partition contains an ACTIVE HIBERNATION IMAGE (resize/relabel blocked)."
                            : "Linux Swap (SWAPSPACE2) header verified clean.";
                        return true;

                    case FileSystemType.NTFS:
                    case FileSystemType.WindowsRecovery:
                        NtfsFormatter.VerifyNtfsVolumeIntegrity(disk, part, out report);
                        return true;

                    default:
                        InspectPartitionSuperblock(disk, part);
                        if (part.FileSystem == FileSystemType.RAW)
                        {
                            report = "Partition is unformatted (RAW) — no recognized filesystem superblock.";
                            return false;
                        }
                        report = FileSystemColors.GetDisplayName(part.FileSystem) + " superblock signature verified.";
                        return true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report = "Integrity check FAILED: " + ex.Message;
                return false;
            }
        }

        public static void VerifyExtVolumeIntegrity(DiskInfo disk, PartitionEntry part, Func<bool> isCancelled, out string report)
        {
            byte[] head = ReadBytes(disk, part.StartingOffset, 4096);
            if (head.Length < 2048 || BitConverter.ToUInt16(head, 0x438) != 0xEF53)
                throw new InvalidDataException("Missing Ext2/3/4 superblock magic 0xEF53 at +0x438.");

            byte[] sb = new byte[1024];
            Array.Copy(head, 1024, sb, 0, 1024);

            uint inodesCount = BitConverter.ToUInt32(sb, 0x00);
            ulong blocksLo = BitConverter.ToUInt32(sb, 0x04);
            uint logBlock = BitConverter.ToUInt32(sb, 0x18);
            if (logBlock > 6u)
                throw new InvalidDataException("Invalid Ext s_log_block_size: " + logBlock);
            uint blockSize = 1024u << (int)logBlock;

            uint blocksPerGroup = BitConverter.ToUInt32(sb, 0x20);
            uint inodesPerGroup = BitConverter.ToUInt32(sb, 0x28);
            ushort state = BitConverter.ToUInt16(sb, 0x3A);
            uint incompat = BitConverter.ToUInt32(sb, 0x60);
            uint roCompat = BitConverter.ToUInt32(sb, 0x64);

            bool is64 = (incompat & EXT4_FEATURE_INCOMPAT_64BIT) != 0;
            ulong totalBlocks = is64 ? (((ulong)BitConverter.ToUInt32(sb, 0x150) << 32) | blocksLo) : blocksLo;
            if ((long)(totalBlocks * blockSize) > part.PartitionLength)
                throw new InvalidDataException("Ext total block count exceeds partition byte length.");
            if ((state & 0x0002) != 0)
                throw new InvalidDataException("Ext superblock s_state has EXT4_ERROR_FS flag set.");

            bool hasMetaCsum = (roCompat & EXT4_FEATURE_RO_COMPAT_METADATA_CSUM) != 0;
            bool hasCsumSeed = (incompat & EXT4_FEATURE_INCOMPAT_CSUM_SEED) != 0;
            byte[] uuid = new byte[16];
            Array.Copy(sb, 0x68, uuid, 0, 16);
            uint csumSeed = hasCsumSeed
                ? BitConverter.ToUInt32(sb, 0x270)
                : Crc32C.UpdateRaw(0xFFFFFFFFu, uuid, 0, 16);

            if (hasMetaCsum)
            {
                if ((roCompat & EXT4_FEATURE_RO_COMPAT_GDT_CSUM) != 0)
                    throw new InvalidDataException("Invalid Ext4 feature combination: both METADATA_CSUM and GDT_CSUM are set.");
                uint storedSbCrc = BitConverter.ToUInt32(sb, 0x3FC);
                uint calcSbCrc = Crc32C.UpdateRaw(0xFFFFFFFFu, sb, 0, 0x3FC);
                if (storedSbCrc != calcSbCrc)
                {
                    throw new InvalidDataException(string.Format(
                        "Ext4 Superblock metadata_csum CRC32C mismatch (stored 0x{0:X8}, computed 0x{1:X8}).",
                        storedSbCrc, calcSbCrc));
                }
            }

            int descSize = is64 ? (int)BitConverter.ToUInt16(sb, 0xFE) : 32;
            if (descSize < 32) descSize = 32;
            if (blocksPerGroup == 0 || inodesPerGroup == 0)
                throw new InvalidDataException("Ext blocks_per_group or inodes_per_group is zero.");

            int numGroups = (int)((totalBlocks + blocksPerGroup - 1UL) / blocksPerGroup);
            long gdtOffset = part.StartingOffset + (blockSize == 1024u ? 2048L : (long)blockSize);
            int gdtBytes = ((numGroups * descSize + (int)blockSize - 1) / (int)blockSize) * (int)blockSize;
            byte[] gdt = ReadBytes(disk, gdtOffset, gdtBytes);
            if (gdt.Length < numGroups * descSize)
                throw new InvalidDataException("Truncated Ext Group Descriptor Table.");

            for (int g = 0; g < numGroups; g++)
            {
                if (isCancelled != null && isCancelled())
                    throw new OperationCanceledException();

                int dOff = g * descSize;
                ulong blkBmp = BitConverter.ToUInt32(gdt, dOff + 0x00);
                ulong inoBmp = BitConverter.ToUInt32(gdt, dOff + 0x04);
                ulong inoTbl = BitConverter.ToUInt32(gdt, dOff + 0x08);
                if (is64 && descSize >= 64)
                {
                    blkBmp |= (ulong)BitConverter.ToUInt32(gdt, dOff + 0x20) << 32;
                    inoBmp |= (ulong)BitConverter.ToUInt32(gdt, dOff + 0x24) << 32;
                    inoTbl |= (ulong)BitConverter.ToUInt32(gdt, dOff + 0x28) << 32;
                }

                if (blkBmp >= totalBlocks || inoBmp >= totalBlocks || inoTbl >= totalBlocks)
                    throw new InvalidDataException(string.Format("Ext group {0} metadata block pointers exceed totalBlocks.", g));

                if (hasMetaCsum)
                {
                    ushort storedGdCrc = BitConverter.ToUInt16(gdt, dOff + 0x1E);
                    ushort calcGdCrc = ComputeExt4GroupDescCsum(csumSeed, (uint)g, gdt, dOff, descSize);
                    if (storedGdCrc != calcGdCrc)
                    {
                        throw new InvalidDataException(string.Format(
                            "Ext4 Group {0} descriptor CRC32C mismatch (stored 0x{1:X4}, computed 0x{2:X4}).",
                            g, storedGdCrc, calcGdCrc));
                    }

                    // Verify Group 0 and sparse groups' block & inode bitmap CRC32Cs
                    if (g == 0 || g == numGroups - 1 || IsExtSparseSuperGroup(g))
                    {
                        byte[] bBmp = ReadBytes(disk, part.StartingOffset + (long)(blkBmp * blockSize), (int)blockSize);
                        uint bCrc = Crc32C.UpdateRaw(csumSeed, bBmp, 0, (int)Math.Min((uint)bBmp.Length, blocksPerGroup / 8u));
                        ushort storedBBmpLo = BitConverter.ToUInt16(gdt, dOff + 0x18);
                        if (storedBBmpLo != (ushort)(bCrc & 0xFFFFu))
                            throw new InvalidDataException(string.Format("Ext4 Group {0} block bitmap CRC32C mismatch.", g));

                        byte[] iBmp = ReadBytes(disk, part.StartingOffset + (long)(inoBmp * blockSize), (int)blockSize);
                        uint iCrc = Crc32C.UpdateRaw(csumSeed, iBmp, 0, (int)Math.Min((uint)iBmp.Length, inodesPerGroup / 8u));
                        ushort storedIBmpLo = BitConverter.ToUInt16(gdt, dOff + 0x1A);
                        if (storedIBmpLo != (ushort)(iCrc & 0xFFFFu))
                            throw new InvalidDataException(string.Format("Ext4 Group {0} inode bitmap CRC32C mismatch.", g));
                    }
                }
            }

            // Verify Root Inode (#2) CRC32C when metadata_csum is active
            ushort inodeSize = BitConverter.ToUInt16(sb, 0x58);
            if (inodeSize < 128) inodeSize = 128;
            ulong g0InoTbl = BitConverter.ToUInt32(gdt, 0x08);
            if (is64 && descSize >= 64) g0InoTbl |= (ulong)BitConverter.ToUInt32(gdt, 0x28) << 32;
            byte[] rootInode = ReadBytes(disk, part.StartingOffset + (long)(g0InoTbl * blockSize) + inodeSize, inodeSize);
            if (rootInode.Length < inodeSize || (BitConverter.ToUInt16(rootInode, 0) & 0xF000) != 0x4000)
                throw new InvalidDataException("Ext Root Inode (#2) is missing S_IFDIR mode.");

            if (hasMetaCsum && inodeSize >= 132)
            {
                ushort extraIsize = BitConverter.ToUInt16(rootInode, 0x80);
                uint storedInoCrc = BitConverter.ToUInt16(rootInode, 0x7C);
                if (extraIsize >= 4)
                    storedInoCrc |= (uint)BitConverter.ToUInt16(rootInode, 0x82) << 16;

                uint calcInoCrc = ComputeExt4InodeCsum(csumSeed, 2u, rootInode, 0, inodeSize);
                if (extraIsize < 4)
                    calcInoCrc &= 0xFFFFu;
                if (storedInoCrc != calcInoCrc)
                {
                    throw new InvalidDataException(string.Format(
                        "Ext4 Root Inode (#2) CRC32C mismatch (stored 0x{0:X8}, computed 0x{1:X8}).",
                        storedInoCrc, calcInoCrc));
                }
            }

            report = string.Format(
                "{0} verified: {1} group(s), {2} blocks ({3} B), {4} inodes{5}.",
                FileSystemColors.GetDisplayName(part.FileSystem),
                numGroups,
                totalBlocks,
                blockSize,
                inodesCount,
                hasMetaCsum ? ", metadata_csum CRC32C valid" : "");
        }

        private static void VerifyBtrfsSuperAndRoots(DiskInfo disk, PartitionEntry part, out string report)
        {
            if (part.PartitionLength < 0x11000L)
                throw new InvalidDataException("Partition too small for Btrfs superblock at +0x10000.");

            byte[] sb = ReadBytes(disk, part.StartingOffset + 0x10000L, 4096);
            if (sb.Length < 4096 || !MatchesAscii(sb, 0x40, "_BHRfS_M"))
                throw new InvalidDataException("Missing Btrfs _BHRfS_M superblock magic at +0x10040.");

            ushort csumType = BitConverter.ToUInt16(sb, 0xC4);
            if (csumType == 0) // BTRFS_CSUM_TYPE_CRC32 (CRC32C)
            {
                uint stored = BitConverter.ToUInt32(sb, 0);
                uint calc = Crc32C.Compute(sb, 0x20, 4096 - 0x20);
                if (stored != calc)
                {
                    throw new InvalidDataException(string.Format(
                        "Btrfs superblock CRC32C mismatch (stored 0x{0:X8}, computed 0x{1:X8}).", stored, calc));
                }
            }

            uint nodeSize = BitConverter.ToUInt32(sb, 0x94);
            uint sysChunkBytes = BitConverter.ToUInt32(sb, 0xA0);
            if (nodeSize < 4096 || nodeSize > 65536 || sysChunkBytes > 2048)
                throw new InvalidDataException("Invalid Btrfs nodesize or sys_chunk_array_size.");

            report = string.Format("Btrfs superblock verified (nodesize={0} B, csum_type={1}, sys_chunk_array={2} B).",
                nodeSize, csumType, sysChunkBytes);
        }

        private static void VerifyApfsContainerAndVolume(DiskInfo disk, PartitionEntry part, out string report)
        {
            byte[] nxsb = ReadBytes(disk, part.StartingOffset, 4096);
            if (nxsb.Length < 4096 || (!MatchesAscii(nxsb, 32, "NXSB") && !MatchesAscii(nxsb, 32, "APSB")))
                throw new InvalidDataException("Missing APFS NXSB/APSB magic at +0x20.");

            uint blockSize = BitConverter.ToUInt32(nxsb, 36);
            if (blockSize < 4096 || blockSize > 65536) blockSize = 4096;
            if (blockSize != 4096)
                nxsb = ReadBytes(disk, part.StartingOffset, (int)blockSize);

            if (!ReadOnlyFileSystemMountEngine.VerifyApfsFletcher64(nxsb, 0, (int)blockSize))
                throw new InvalidDataException("APFS Container superblock Fletcher-64 checksum failed.");

            string lbl, uuid;
            long used;
            ReadOnlyFileSystemMountEngine.TryReadApfsVolumeMetadata(disk, part, nxsb, out lbl, out uuid, out used);
            report = string.Format("APFS Container & Fletcher-64 object checksums verified (blockSize={0} B{1}).",
                blockSize, !string.IsNullOrEmpty(lbl) ? (", volume='" + lbl + "'") : "");
        }

        private static void VerifyHfsVolume(DiskInfo disk, PartitionEntry part, out string report)
        {
            byte[] data = ReadBytes(disk, part.StartingOffset, 4096);
            if (data.Length < 1536)
                throw new InvalidDataException("Partition too small for HFS/HFS+ header.");

            if (MatchesAscii(data, 0x400, "H+") || MatchesAscii(data, 0x400, "HX"))
            {
                uint blkSize = ReadUInt32BE(data, 0x428);
                uint totBlks = ReadUInt32BE(data, 0x42C);
                if (blkSize < 512 || (long)totBlks * blkSize > part.PartitionLength)
                    throw new InvalidDataException("HFS+ Volume Header allocation block count exceeds partition bounds.");
                report = string.Format("HFS+ Volume Header verified ({0} blocks x {1} B).", totBlks, blkSize);
                return;
            }

            if (MatchesAscii(data, 0x400, "BD"))
            {
                ushort totAl = ReadUInt16BE(data, 0x412);
                uint alSz = ReadUInt32BE(data, 0x414);
                if (alSz < 512 || (long)totAl * alSz > part.PartitionLength)
                    throw new InvalidDataException("Classic HFS MDB allocation geometry exceeds partition bounds.");
                report = string.Format("Classic Macintosh HFS MDB verified ({0} allocation blocks x {1} B).", totAl, alSz);
                return;
            }

            throw new InvalidDataException("Missing HFS+/HFS Volume Header signature.");
        }

        private static void VerifyXfsVolume(DiskInfo disk, PartitionEntry part, out string report)
        {
            byte[] sb = ReadBytes(disk, part.StartingOffset, 4096);
            if (sb.Length < 512 || !MatchesAscii(sb, 0, "XFSB"))
                throw new InvalidDataException("Missing XFSB superblock magic.");

            uint blockSize = ReadUInt32BE(sb, 4);
            ulong dblocks = ReadUInt64BE(sb, 8);
            ulong rootIno = ReadUInt64BE(sb, 56);
            ushort inoSize = ReadUInt16BE(sb, 104);
            if (blockSize < 512 || blockSize > 65536 || inoSize < 256 || (long)(dblocks * blockSize) > part.PartitionLength)
                throw new InvalidDataException("Invalid XFS superblock geometry.");

            report = string.Format("XFS superblock verified ({0} blocks x {1} B, rootino={2}).", dblocks, blockSize, rootIno);
        }

        private static void VerifyIso9660Volume(DiskInfo disk, PartitionEntry part, out string report)
        {
            if (part.PartitionLength < 0x8800L)
                throw new InvalidDataException("Partition too small for ISO9660 Primary Volume Descriptor at +0x8000.");

            byte[] pvd = ReadBytes(disk, part.StartingOffset + 0x8000L, 2048);
            if (pvd.Length < 2048 || pvd[0] != 1 || !MatchesAscii(pvd, 1, "CD001"))
                throw new InvalidDataException("Missing ECMA-119 ISO9660 Primary Volume Descriptor at LBA 16.");

            ushort blkSz = BitConverter.ToUInt16(pvd, 0x80);
            uint volSpace = BitConverter.ToUInt32(pvd, 0x50);
            if (blkSz == 0 || (long)volSpace * blkSz > part.PartitionLength)
                throw new InvalidDataException("ISO9660 VolumeSpaceSize exceeds partition length.");

            report = string.Format("ISO9660 Primary Volume Descriptor verified ({0} blocks x {1} B).", volSpace, blkSz);
        }

        // =========================================================================
        // Raw Copy / Wipe / Partition Table Backup Helpers
        // =========================================================================

        public static void CopyPartitionBytes(
            DiskInfo sourceDisk,
            long sourceOffset,
            DiskInfo destDisk,
            long destOffset,
            long length,
            Func<bool> isCancelled = null,
            Action<long, long> progressCallback = null,
            Win32DiskInterop.PhysicalRawSession destPhysicalSession = null)
        {
            if (sourceDisk == null || destDisk == null || length <= 0)
                return;

            const int chunkSize = 4194304; // 4 MiB streaming buffer
            long copied = 0;
            if (progressCallback != null) progressCallback(0L, length);

            if (destDisk.IsVirtualImage)
            {
                using (var destFs = OpenVirtualImageReadWriteStream(destDisk))
                {
                    while (copied < length)
                    {
                        if (isCancelled != null && isCancelled())
                            throw new OperationCanceledException("Partition copy cancelled by user.");

                        int toCopy = (int)Math.Min(chunkSize, length - copied);
                        byte[] chunk = ReadBytes(sourceDisk, sourceOffset + copied, toCopy);
                        if (chunk.Length == 0) break;

                        destFs.Seek(destOffset + copied, SeekOrigin.Begin);
                        destFs.Write(chunk, 0, chunk.Length);
                        copied += chunk.Length;
                        if (progressCallback != null) progressCallback(copied, length);
                    }
                    Win32DiskInterop.FlushFileStreamToDisk(destFs);
                }
                if (destDisk.VhdFormat == VhdContainerFormat.FixedVhd)
                    VhdContainerHelper.EnsureFixedVhdFooterPreserved(destDisk);
            }
            else
            {
                if (destPhysicalSession == null)
                    throw new InvalidOperationException("Physical destination copy requires an active locked PhysicalRawSession.");

                while (copied < length)
                {
                    if (isCancelled != null && isCancelled())
                        throw new OperationCanceledException("Partition copy cancelled by user.");

                    int toCopy = (int)Math.Min(chunkSize, length - copied);
                    byte[] chunk = ReadBytes(sourceDisk, sourceOffset + copied, toCopy);
                    if (chunk.Length == 0) break;

                    destPhysicalSession.WriteAt(destOffset + copied, chunk);
                    copied += chunk.Length;
                    if (progressCallback != null) progressCallback(copied, length);
                }
                destPhysicalSession.Flush();
            }

            if (progressCallback != null) progressCallback(length, length);
        }

        public static void MovePartitionBytes(
            DiskInfo disk,
            PartitionEntry part,
            long oldOffset,
            long newOffset,
            long copyLength,
            long finalPartitionLength,
            Action<long, long> progressCallback = null,
            Win32DiskInterop.PhysicalRawSession activeSession = null)
        {
            if (oldOffset == newOffset || copyLength <= 0)
            {
                if (progressCallback != null) progressCallback(copyLength, copyLength);
                return;
            }

            Guid instId = part != null ? part.PartitionInstanceId : Guid.NewGuid();
            using (WalMoveJournal wal = WalMoveJournal.CreatePreallocated(disk, instId, oldOffset, newOffset, copyLength, finalPartitionLength))
            {
                if (disk.IsVirtualImage)
                {
                    using (var fs = OpenVirtualImageReadWriteStream(disk))
                    {
                        wal.ExecuteMove(
                            delegate(long off, int len)
                            {
                                byte[] b = new byte[len];
                                fs.Seek(off, SeekOrigin.Begin);
                                int r = 0;
                                while (r < len)
                                {
                                    int n = fs.Read(b, r, len - r);
                                    if (n <= 0) break;
                                    r += n;
                                }
                                if (r != len) throw new EndOfStreamException("Short read during virtual WAL move.");
                                return b;
                            },
                            delegate(long off, byte[] data)
                            {
                                fs.Seek(off, SeekOrigin.Begin);
                                fs.Write(data, 0, data.Length);
                            },
                            delegate() { Win32DiskInterop.FlushFileStreamToDisk(fs); },
                            delegate(int pct)
                            {
                                if (progressCallback != null)
                                    progressCallback((copyLength * pct) / 100L, copyLength);
                            });

                        if (newOffset > oldOffset)
                        {
                            long clearBytes = Math.Min(65536L, newOffset - oldOffset);
                            int sec = Math.Max(512, disk.LogicalSectorSize);
                            clearBytes = (clearBytes / sec) * sec;
                            if (clearBytes > 0)
                            {
                                fs.Seek(oldOffset, SeekOrigin.Begin);
                                fs.Write(new byte[(int)clearBytes], 0, (int)clearBytes);
                                Win32DiskInterop.FlushFileStreamToDisk(fs);
                            }
                        }
                    }
                    if (disk.VhdFormat == VhdContainerFormat.FixedVhd)
                        VhdContainerHelper.EnsureFixedVhdFooterPreserved(disk);
                }
                else
                {
                    if (activeSession == null)
                        throw new InvalidOperationException("Physical sector move requires an active locked PhysicalRawSession.");

                    wal.ExecuteMove(
                        delegate(long off, int len) { return activeSession.ReadAt(off, len); },
                        delegate(long off, byte[] data) { activeSession.WriteAt(off, data); },
                        delegate() { activeSession.Flush(); },
                        delegate(int pct)
                        {
                            if (progressCallback != null)
                                progressCallback((copyLength * pct) / 100L, copyLength);
                        });

                    if (newOffset > oldOffset)
                    {
                        long clearBytes = Math.Min(65536L, newOffset - oldOffset);
                        int sec = Math.Max(512, disk.LogicalSectorSize);
                        clearBytes = (clearBytes / sec) * sec;
                        if (clearBytes > 0)
                        {
                            activeSession.WriteAt(oldOffset, new byte[(int)clearBytes]);
                            activeSession.Flush();
                        }
                    }
                }

                wal.CompleteAndDelete();
            }

            if (progressCallback != null) progressCallback(copyLength, copyLength);
        }

        public static void WipeRange(
            DiskInfo disk,
            long startOffset,
            long length,
            WipePattern pattern,
            Action<long, long> progressCallback = null,
            Func<bool> isCancelled = null,
            Win32DiskInterop.PhysicalRawSession activeSession = null)
        {
            if (disk == null || length <= 0) return;
            ReadOnlyFileSystemMountEngine.PurgePartitionOverlaysAndCache(disk, startOffset, length, false);
            if (progressCallback != null) progressCallback(0L, length);

            const int chunkSize = 1048576;
            byte[] buf = new byte[chunkSize];
            if (pattern == WipePattern.OnesFill)
            {
                for (int i = 0; i < buf.Length; i++) buf[i] = 0xFF;
            }

            if (disk.IsVirtualImage && !string.IsNullOrEmpty(disk.BackingFilePath))
            {
                using (var fs = OpenVirtualImageReadWriteStream(disk))
                {
                    long written = 0;
                    while (written < length)
                    {
                        if (isCancelled != null && isCancelled())
                            throw new OperationCanceledException("Wipe cancelled by user.");

                        int n = (int)Math.Min(chunkSize, length - written);
                        if (pattern == WipePattern.RandomDoD)
                            FillCryptoRandom(buf, n);

                        fs.Seek(startOffset + written, SeekOrigin.Begin);
                        fs.Write(buf, 0, n);
                        written += n;
                        if (progressCallback != null) progressCallback(written, length);
                    }
                    Win32DiskInterop.FlushFileStreamToDisk(fs);
                }
                if (disk.VhdFormat == VhdContainerFormat.FixedVhd)
                    VhdContainerHelper.EnsureFixedVhdFooterPreserved(disk);
                if (progressCallback != null) progressCallback(length, length);
                return;
            }

            bool ownedSession = false;
            if (activeSession == null)
            {
                activeSession = new Win32DiskInterop.PhysicalRawSession(
                    disk.DiskNumber,
                    disk.DevicePath,
                    disk.LogicalSectorSize,
                    startOffset,
                    length,
                    startOffset,
                    length,
                    allowDestructiveForceDismount: true,
                    removeDriveLettersOnLocked: true);
                ownedSession = true;
            }

            try
            {
                long rawWritten = 0;
                while (rawWritten < length)
                {
                    if (isCancelled != null && isCancelled())
                        throw new OperationCanceledException("Wipe cancelled by user.");

                    int n = (int)Math.Min(chunkSize, length - rawWritten);
                    if (pattern == WipePattern.RandomDoD)
                        FillCryptoRandom(buf, n);

                    byte[] slice = buf;
                    if (n != buf.Length)
                    {
                        slice = new byte[n];
                        Array.Copy(buf, slice, n);
                    }
                    activeSession.WriteAt(startOffset + rawWritten, slice);
                    rawWritten += n;
                    if (progressCallback != null) progressCallback(rawWritten, length);
                }
                activeSession.Flush();
            }
            finally
            {
                if (ownedSession)
                    activeSession.Dispose();
            }

            if (progressCallback != null) progressCallback(length, length);
        }

        public static void BackupPartitionTable(DiskInfo disk, string backupPath)
        {
            int sec = Math.Max(512, disk.LogicalSectorSize);
            int entrySectors = disk.GetGptEntryArraySectors();
            int headerBytes = (2 + entrySectors) * sec;
            byte[] primary = ReadBytes(disk, 0, headerBytes);

            byte[] backupArea = new byte[0];
            if (disk.PartitionStyle == PartitionTableStyle.GPT && disk.TotalSizeBytes > (long)(2 + entrySectors * 2) * sec)
            {
                try
                {
                    int bkLen = (1 + entrySectors) * sec;
                    backupArea = ReadBytes(disk, disk.TotalSizeBytes - bkLen, bkLen);
                }
                catch { }
            }

            using (var bw = new BinaryWriter(File.Open(backupPath, FileMode.Create)))
            {
                bw.Write(Encoding.ASCII.GetBytes("WPTBAK02"));
                bw.Write(disk.TotalSizeBytes);
                bw.Write(sec);
                bw.Write((int)disk.PartitionStyle);
                bw.Write(primary.Length);
                bw.Write(primary);
                bw.Write(backupArea.Length);
                bw.Write(backupArea);
            }
        }

        public static void RestorePartitionTable(DiskInfo disk, string backupPath)
        {
            using (var br = new BinaryReader(File.Open(backupPath, FileMode.Open, FileAccess.Read)))
            {
                string magic = Encoding.ASCII.GetString(br.ReadBytes(8));
                if (magic != "WPTBAK01" && magic != "WPTBAK02")
                    throw new InvalidDataException("Invalid WinParted partition table backup file.");

                long savedSize = br.ReadInt64();
                int savedSec = br.ReadInt32();
                int style = br.ReadInt32();
                int pLen = br.ReadInt32();
                byte[] primary = br.ReadBytes(pLen);
                int bLen = br.ReadInt32();
                byte[] backupArea = br.ReadBytes(bLen);

                if (savedSec != disk.LogicalSectorSize)
                    throw new InvalidOperationException(string.Format(
                        "Backup sector size ({0} B) does not match target disk LogicalSectorSize ({1} B).",
                        savedSec, disk.LogicalSectorSize));
                if (savedSize != disk.TotalSizeBytes)
                    throw new InvalidOperationException("Backup disk byte capacity does not match target disk.");

                if (backupArea.Length > 0 && disk.TotalSizeBytes >= backupArea.Length)
                    WriteBytes(disk, disk.TotalSizeBytes - backupArea.Length, backupArea);
                WriteBytes(disk, 0, primary);
            }
        }

        public static byte GetDefaultMbrType(FileSystemType fs)
        {
            return MbrEbrCodec.MapFileSystemToMbrType(fs);
        }

        public static string DescribePartitionType(PartitionTableStyle style, FileSystemType fs, bool asLogical = false)
        {
            if (style == PartitionTableStyle.GPT)
            {
                Guid guid = GptPartitionTypeGuids.ForFileSystem(fs);
                string kind;
                if (guid == GptPartitionTypeGuids.EfiSystem) kind = "EFI System Partition";
                else if (guid == GptPartitionTypeGuids.MicrosoftReserved) kind = "Microsoft Reserved";
                else if (guid == GptPartitionTypeGuids.WindowsRecovery) kind = "Windows Recovery";
                else if (guid == GptPartitionTypeGuids.LinuxFilesystem) kind = "Linux Filesystem";
                else if (guid == GptPartitionTypeGuids.LinuxSwap) kind = "Linux Swap";
                else if (guid == GptPartitionTypeGuids.LinuxLvm) kind = "Linux LVM";
                else if (guid == GptPartitionTypeGuids.ZfsMember) kind = "OpenZFS / Solaris";
                else if (guid == GptPartitionTypeGuids.AppleApfs) kind = "Apple APFS";
                else if (guid == GptPartitionTypeGuids.AppleHfs) kind = "Apple HFS / HFS+";
                else kind = "Microsoft Basic Data";
                return string.Format("{0} ({1})", kind, guid.ToString("D").ToUpperInvariant());
            }

            if (style == PartitionTableStyle.MBR)
            {
                byte mbrId = GetDefaultMbrType(fs);
                string mbrName;
                switch (mbrId)
                {
                    case 0x0C: mbrName = fs == FileSystemType.EfiSystem ? "EFI System (FAT32)" : "FAT32 LBA"; break;
                    case 0x0E: mbrName = "FAT16 LBA"; break;
                    case 0x27: mbrName = "Windows Recovery"; break;
                    case 0x82: mbrName = "Linux Swap"; break;
                    case 0x83: mbrName = "Linux Native"; break;
                    case 0x8E: mbrName = "Linux LVM"; break;
                    case 0xAF: mbrName = "Apple HFS+ / APFS"; break;
                    case 0xBF: mbrName = "OpenZFS / Solaris"; break;
                    case 0xCD: mbrName = "ISO9660 / UDF"; break;
                    default: mbrName = "NTFS / exFAT / Data"; break;
                }
                return string.Format("{0} — 0x{1:X2} ({2})", asLogical ? "Logical (EBR)" : "Primary", mbrId, mbrName);
            }

            return "Uninitialized disk (RAW) — create an MBR or GPT table first";
        }

        public static string GetFormatSupportNote(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                    return "Native Windows fmifs.dll FormatEx on physical/loopback drives + spec-compliant NTFS 3.1 ($MFT, $MFTMirr, $LogFile, $Secure, $UpCase) on virtual images.";
                case FileSystemType.ReFS:
                    return "Formatted via native Windows fmifs.dll FormatEx (physical disks & attached loopback VHDs).";
                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                case FileSystemType.FAT16:
                case FileSystemType.exFAT:
                    return "Native Windows fmifs.dll FormatEx (<=32 GiB FAT32) + 100% Microsoft-spec formatter (up to 2 TiB FAT32, 512..4096 B sectors).";
                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                    return "Writes multi-group Linux-mountable structures with full CRC32C metadata_csum on Ext4.";
                case FileSystemType.LinuxSwap:
                    return "Writes clean Linux SWAPSPACE2 v1 header.";
                case FileSystemType.RAW:
                    return "Zeroes superblock headers and leaves the partition unformatted (RAW).";
                default:
                    return "Formatting disabled — requires native host OS tooling.";
            }
        }

        public static string GetResizeSupportNote(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                case FileSystemType.ReFS:
                    return "Online shrink/extend via Windows Virtual Disk Service (VDS COM) + WAL-journaled offline move.";
                case FileSystemType.exFAT:
                    return "Offline spec-compliant ExFatResizer (evacuates clusters, updates Bitmap, FAT, EntrySetChecksums, and Boot Checksums) + WAL move.";
                case FileSystemType.FAT16:
                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                    return "Offline spec-compliant FatResizer (cluster evacuation, FAT1/FAT2 sync, '..' updates, FSInfo, LBA 6 Backup Boot) + WAL move.";
                case FileSystemType.LinuxSwap:
                    return "Safe SWAPSPACE2 header update (hard-blocked if an active Linux hibernation image is present).";
                default:
                    return "In-place filesystem shrink/grow is disabled to guarantee zero metadata corruption; WAL Move is supported where safe.";
            }
        }

        // =========================================================================
        // Private Helpers
        // =========================================================================

        private static string TryReadHfsPlusVolumeLabel(DiskInfo disk, PartitionEntry part, byte[] vhData)
        {
            try
            {
                if (vhData == null || vhData.Length < 0x560) return string.Empty;
                uint blockSize = ReadUInt32BE(vhData, 0x428);
                if (blockSize < 512) blockSize = 4096;

                uint catStart0 = ReadUInt32BE(vhData, 0x520);
                uint catCount0 = ReadUInt32BE(vhData, 0x524);
                if (catStart0 == 0 || catCount0 == 0) return string.Empty;

                long node0Off = part.StartingOffset + (long)catStart0 * blockSize;
                if (node0Off < part.StartingOffset || node0Off + 512 > part.EndOffset) return string.Empty;

                byte[] node0 = ReadBytes(disk, node0Off, 512);
                if (node0.Length < 44 || (sbyte)node0[8] != 1) return string.Empty;

                uint firstLeaf = ReadUInt32BE(node0, 24);
                ushort nodeSize = ReadUInt16BE(node0, 32);
                if (firstLeaf == 0 || nodeSize < 512 || (nodeSize & (nodeSize - 1)) != 0)
                    return string.Empty;

                long logicalTarget = (long)firstLeaf * nodeSize;
                long extLogicalStart = 0;
                long leafPhysOff = -1;
                for (int i = 0; i < 8; i++)
                {
                    uint st = ReadUInt32BE(vhData, 0x520 + i * 8);
                    uint cnt = ReadUInt32BE(vhData, 0x520 + i * 8 + 4);
                    if (cnt == 0) break;
                    long extBytes = (long)cnt * blockSize;
                    if (logicalTarget >= extLogicalStart && logicalTarget + nodeSize <= extLogicalStart + extBytes)
                    {
                        leafPhysOff = part.StartingOffset + (long)st * blockSize + (logicalTarget - extLogicalStart);
                        break;
                    }
                    extLogicalStart += extBytes;
                }

                if (leafPhysOff < part.StartingOffset || leafPhysOff + nodeSize > part.EndOffset)
                    return string.Empty;

                byte[] leaf = ReadBytes(disk, leafPhysOff, nodeSize);
                if (leaf.Length < nodeSize || (sbyte)leaf[8] != -1) return string.Empty;

                ushort recCount = ReadUInt16BE(leaf, 10);
                if (recCount == 0) return string.Empty;

                int recOff = ReadUInt16BE(leaf, nodeSize - 2);
                if (recOff < 14 || recOff + 10 > nodeSize) return string.Empty;

                ushort keyLen = ReadUInt16BE(leaf, recOff);
                uint parentId = ReadUInt32BE(leaf, recOff + 2);
                ushort nameChars = ReadUInt16BE(leaf, recOff + 6);
                if (parentId != 1 || keyLen < 6 || 6 + nameChars * 2 > keyLen || recOff + 8 + nameChars * 2 > nodeSize)
                    return string.Empty;

                int dataOff = recOff + 2 + keyLen;
                if ((dataOff & 1) != 0) dataOff++;
                if (dataOff + 12 > nodeSize) return string.Empty;

                ushort recType = ReadUInt16BE(leaf, dataOff);
                uint folderId = ReadUInt32BE(leaf, dataOff + 8);
                if (recType == 1 && folderId == 2 && nameChars > 0)
                    return Encoding.BigEndianUnicode.GetString(leaf, recOff + 8, nameChars * 2).TrimEnd('\0');
            }
            catch { }
            return string.Empty;
        }

        private static string SanitizeFatLabel(string label, bool forRootEntry)
        {
            const string invalid = "\"*+,/:;<=>?[\\]|";
            string raw = (label ?? string.Empty).ToUpperInvariant().Trim();
            var sb = new StringBuilder(11);
            for (int i = 0; i < raw.Length && sb.Length < 11; i++)
            {
                char ch = raw[i];
                if (ch < 0x20 || ch > 0x7E || invalid.IndexOf(ch) >= 0)
                    continue;
                sb.Append(ch);
            }
            string clean = sb.ToString().Trim();
            if (clean.Length == 0)
                return forRootEntry ? string.Empty : "NO NAME    ";
            return clean.PadRight(11).Substring(0, 11);
        }

        private static bool IsExtPowerOf(int value, int p)
        {
            if (value < 1) return false;
            int v = value;
            while (v % p == 0) v /= p;
            return v == 1;
        }

        public static bool IsExtSparseSuperGroup(int g)
        {
            return g == 0 || g == 1 || IsExtPowerOf(g, 3) || IsExtPowerOf(g, 5) || IsExtPowerOf(g, 7);
        }

        private static void SetBitmapBits(byte[] bmp, uint fromBit, uint toBitExclusive)
        {
            for (uint b = fromBit; b < toBitExclusive; b++)
                bmp[b >> 3] |= (byte)(1 << (int)(b & 7));
        }

        private static void WriteZeroedRegion(DiskInfo disk, long offset, long length)
        {
            if (length <= 0) return;
            const int chunkSize = 1048576;
            byte[] zeros = new byte[chunkSize];
            long done = 0;
            while (done < length)
            {
                int n = (int)Math.Min(chunkSize, length - done);
                byte[] slice = n == chunkSize ? zeros : new byte[n];
                WriteBytes(disk, offset + done, slice);
                done += n;
            }
        }

        private static uint GenerateRandomVolumeId32()
        {
            byte[] b = new byte[4];
            var rng = new RNGCryptoServiceProvider();
            rng.GetBytes(b);
            uint val = BitConverter.ToUInt32(b, 0);
            return val != 0u ? val : 0x57503230u;
        }

        private static void FillCryptoRandom(byte[] buffer, int count)
        {
            if (buffer == null || count <= 0) return;
            var rng = new RNGCryptoServiceProvider();
            if (count == buffer.Length)
            {
                rng.GetBytes(buffer);
            }
            else
            {
                byte[] tmp = new byte[count];
                rng.GetBytes(tmp);
                Buffer.BlockCopy(tmp, 0, buffer, 0, count);
            }
        }

        private static byte[] FormatUuidBigEndianFirst3Fields(Guid g)
        {
            byte[] le = g.ToByteArray();
            return new byte[]
            {
                le[3], le[2], le[1], le[0],
                le[5], le[4],
                le[7], le[6],
                le[8], le[9], le[10], le[11], le[12], le[13], le[14], le[15]
            };
        }

        private static ulong ReadUInt64BE(byte[] data, int offset)
        {
            return ((ulong)ReadUInt32BE(data, offset) << 32) | ReadUInt32BE(data, offset + 4);
        }

        private static ushort ReadUInt16BE(byte[] data, int offset)
        {
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static uint ReadUInt32BE(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
        }

        private static void WriteUInt16BE(byte[] data, int offset, ushort val)
        {
            data[offset] = (byte)(val >> 8);
            data[offset + 1] = (byte)(val & 0xFF);
        }

        private static void WriteUInt32BE(byte[] data, int offset, uint val)
        {
            data[offset] = (byte)(val >> 24);
            data[offset + 1] = (byte)((val >> 16) & 0xFF);
            data[offset + 2] = (byte)((val >> 8) & 0xFF);
            data[offset + 3] = (byte)(val & 0xFF);
        }

        private static bool MatchesAscii(byte[] data, int offset, string text)
        {
            if (data == null || offset < 0 || offset + text.Length > data.Length) return false;
            for (int i = 0; i < text.Length; i++)
            {
                if (data[offset + i] != (byte)text[i]) return false;
            }
            return true;
        }

        private static string FormatRfcUuid(byte[] b)
        {
            if (b == null || b.Length < 16) return string.Empty;
            return string.Format("{0:x2}{1:x2}{2:x2}{3:x2}-{4:x2}{5:x2}-{6:x2}{7:x2}-{8:x2}{9:x2}-{10:x2}{11:x2}{12:x2}{13:x2}{14:x2}{15:x2}",
                b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
        }
    }
}
