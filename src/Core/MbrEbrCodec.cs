using System;
using System.Collections.Generic;
using System.Linq;
using WinParted.Interop;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// Spec-compliant MBR + Extended Boot Record (EBR) linked-list codec.
    /// Enforces the 32-bit LBA ceiling (<c>&lt;= 0xFFFFFFFF</c>), manages the outer <c>0x0F</c>
    /// Extended Container, enforces a 1 MiB pre-logical EBR gap, encodes EBR Slot 0 relative to
    /// the current EBR LBA and EBR Slot 1 relative to the outer Extended base LBA, and marshals
    /// Windows <c>4 * N</c> <c>DRIVE_LAYOUT_INFORMATION_EX</c> structures.
    /// </summary>
    public static class MbrEbrCodec
    {
        public const ulong MaxMbrLba = 0xFFFFFFFFUL;
        public const long DefaultEbrLeadGapBytes = 1048576L; // 1 MiB alignment gap for EBR header

        public static bool IsExtendedType(byte mbrType)
        {
            return mbrType == 0x05 || mbrType == 0x0F || mbrType == 0x85;
        }

        /// <summary>
        /// Enforces the 32-bit MBR LBA ceiling (<c>StartLba + SectorCount - 1 &lt;= 0xFFFFFFFF</c>)
        /// across all primary, extended, and logical partitions on <paramref name="disk"/>.
        /// </summary>
        public static void ValidateMbrBounds(DiskInfo disk)
        {
            if (disk == null || disk.PartitionStyle != PartitionTableStyle.MBR)
                return;

            int sec = Math.Max(512, disk.LogicalSectorSize);
            var primaries = disk.Partitions.Where(p => !p.IsLogical && !p.IsExtendedContainer && p.PartitionLength > 0).ToList();
            var logicals = disk.Partitions.Where(p => p.IsLogical && !p.IsExtendedContainer && p.PartitionLength > 0).ToList();
            bool needExtended = logicals.Count > 0 || disk.Partitions.Any(p => p.IsExtendedContainer);

            int topLevelCount = primaries.Count + (needExtended ? 1 : 0);
            if (topLevelCount > 4)
            {
                throw new InvalidOperationException(string.Format(
                    "MBR primary slot limit exceeded ({0} primary + {1} extended > 4). Create logical partitions inside an extended partition or convert to GPT.",
                    primaries.Count, needExtended ? 1 : 0));
            }

            foreach (var p in disk.Partitions)
            {
                if (p.PartitionLength <= 0)
                    continue;
                if (p.StartingOffset < sec)
                    throw new InvalidOperationException("MBR partition cannot start at LBA 0.");
                if ((p.StartingOffset % sec) != 0 || (p.PartitionLength % sec) != 0)
                    throw new InvalidOperationException("MBR partition offset and length must be exact multiples of LogicalSectorSize (" + sec + " B).");

                ulong startLba = (ulong)(p.StartingOffset / sec);
                ulong countLba = (ulong)(p.PartitionLength / sec);
                if (countLba == 0 || startLba > MaxMbrLba || countLba > MaxMbrLba || (startLba + countLba - 1UL) > MaxMbrLba)
                {
                    long maxBytes = (long)MaxMbrLba * sec;
                    throw new InvalidOperationException(string.Format(
                        "Partition exceeds the 32-bit MBR LBA limit ({0}). Convert disk to GPT for >2 TiB (512B) / >16 TiB (4Kn) addressing.",
                        ByteFormatter.FormatBytes(maxBytes)));
                }
            }
        }

        /// <summary>
        /// Normalizes logical partition numbering (<c>#5..#N</c>), computes non-overlapping EBR header offsets
        /// (preserving untouched EBR sectors or placing new ones 1 MiB prior to the logical start), and
        /// automatically sizes/creates the outer <c>0x0F</c> Extended Container. Also validates zero overlaps.
        /// </summary>
        public static void NormalizeMbrTopology(DiskInfo disk)
        {
            if (disk == null || disk.PartitionStyle != PartitionTableStyle.MBR)
                return;

            int sec = Math.Max(512, disk.LogicalSectorSize);

            var primaries = disk.Partitions
                .Where(p => !p.IsLogical && !p.IsExtendedContainer && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .ToList();

            var logicals = disk.Partitions
                .Where(p => p.IsLogical && !p.IsExtendedContainer && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .ToList();

            PartitionEntry extContainer = disk.Partitions.FirstOrDefault(p => p.IsExtendedContainer);

            if (logicals.Count == 0)
            {
                // Keep explicit extended container only if valid; renumber primaries 1..K
                for (int i = 0; i < primaries.Count; i++)
                {
                    primaries[i].PartitionNumber = i + 1;
                    primaries[i].EnsureInstanceId(disk.MbrSignature);
                }
                if (extContainer != null)
                {
                    extContainer.PartitionNumber = 0;
                    extContainer.MbrPartitionType = 0x0F;
                    extContainer.FileSystem = FileSystemType.Extended;
                    extContainer.FlagsSummary = "extended";
                    disk.HasExtendedContainer = true;
                    disk.ExtendedContainerOffset = extContainer.StartingOffset;
                    disk.ExtendedContainerLength = extContainer.PartitionLength;
                    disk.ExtendedContainerType = extContainer.MbrPartitionType;
                }
                else
                {
                    disk.HasExtendedContainer = false;
                    disk.ExtendedContainerOffset = 0;
                    disk.ExtendedContainerLength = 0;
                    disk.ExtendedContainerType = 0;
                }
                ValidateMbrBounds(disk);
                ValidateNoPrimaryOverlaps(primaries, extContainer);
                return;
            }

            if (primaries.Count > 3)
                throw new InvalidOperationException("MBR disks with logical partitions can have at most 3 primary partitions plus 1 extended container.");

            // Assign EBR header offsets for each logical partition in ascending LBA order
            long minAllowedStart = Math.Max((long)sec, DefaultEbrLeadGapBytes);
            if (primaries.Count > 0)
            {
                var beforeFirstLogical = primaries.Where(pr => pr.EndOffset <= logicals[0].StartingOffset).ToList();
                if (beforeFirstLogical.Count > 0)
                    minAllowedStart = Math.Max((long)sec, beforeFirstLogical.Max(pr => pr.EndOffset));
                else
                    minAllowedStart = (long)sec;
            }
            else if (logicals[0].StartingOffset < DefaultEbrLeadGapBytes * 2)
            {
                minAllowedStart = (long)sec;
            }

            long prevLogicalEnd = minAllowedStart;
            for (int i = 0; i < logicals.Count; i++)
            {
                PartitionEntry log = logicals[i];
                if (log.StartingOffset <= prevLogicalEnd)
                {
                    throw new InvalidOperationException(string.Format(
                        "Logical partition #{0} at 0x{1:X} overlaps preceding partition ending at 0x{2:X} (or lacks space for EBR sector).",
                        5 + i, log.StartingOffset, prevLogicalEnd));
                }

                // Check no primary partition lies between prevLogicalEnd and log.EndOffset
                if (i > 0)
                {
                    for (int p = 0; p < primaries.Count; p++)
                    {
                        if (primaries[p].StartingOffset < log.EndOffset && primaries[p].EndOffset > logicals[0].StartingOffset)
                        {
                            throw new InvalidOperationException(
                                "Primary partition cannot be interleaved between two logical partitions inside an MBR Extended container.");
                        }
                    }
                }

                long ebrOff = log.EbrHeaderOffset;
                bool existingValid = ebrOff >= prevLogicalEnd &&
                                     ebrOff <= log.StartingOffset - sec &&
                                     (ebrOff % sec) == 0;
                if (!existingValid)
                {
                    if (log.StartingOffset - DefaultEbrLeadGapBytes >= prevLogicalEnd)
                        ebrOff = log.StartingOffset - DefaultEbrLeadGapBytes;
                    else
                        ebrOff = log.StartingOffset - sec;

                    ebrOff = (ebrOff / sec) * sec;
                }

                if (ebrOff < prevLogicalEnd || ebrOff > log.StartingOffset - sec)
                {
                    throw new InvalidOperationException(string.Format(
                        "Insufficient pre-logical gap before logical partition at 0x{0:X} to store EBR sector.",
                        log.StartingOffset));
                }

                log.EbrHeaderOffset = ebrOff;
                log.PartitionNumber = 5 + i;
                log.IsLogical = true;
                log.IsExtendedContainer = false;
                if (log.MbrPartitionType == 0 || IsExtendedType(log.MbrPartitionType))
                    log.MbrPartitionType = MapFileSystemToMbrType(log.FileSystem);
                if (string.IsNullOrEmpty(log.FlagsSummary))
                    log.FlagsSummary = "logical";
                log.EnsureInstanceId(disk.MbrSignature);

                prevLogicalEnd = log.EndOffset;
            }

            long firstEbrOff = logicals[0].EbrHeaderOffset;
            long lastLogEnd = logicals[logicals.Count - 1].EndOffset;

            if (extContainer == null)
            {
                extContainer = new PartitionEntry
                {
                    DiskNumber = disk.DiskNumber,
                    PartitionNumber = 0,
                    IsExtendedContainer = true,
                    IsLogical = false,
                    MbrPartitionType = 0x0F,
                    FileSystem = FileSystemType.Extended,
                    FlagsSummary = "extended",
                    LogicalSectorSize = sec,
                    PhysicalSectorSize = disk.PhysicalSectorSize,
                    StartingOffset = firstEbrOff,
                    PartitionLength = lastLogEnd - firstEbrOff
                };
                extContainer.EnsureInstanceId(disk.MbrSignature);
                disk.Partitions.Add(extContainer);
            }
            else
            {
                // Auto-adjust extended container so it cleanly spans [min(extStart, firstEbr) .. max(extEnd, lastLogEnd)]
                // unless an adjacent primary partition bounds it, in which case tighten to [firstEbrOff .. lastLogEnd].
                long desiredStart = Math.Min(extContainer.StartingOffset > 0 ? extContainer.StartingOffset : firstEbrOff, firstEbrOff);
                long desiredEnd = Math.Max(extContainer.EndOffset > 0 ? extContainer.EndOffset : lastLogEnd, lastLogEnd);

                for (int p = 0; p < primaries.Count; p++)
                {
                    if (primaries[p].EndOffset <= firstEbrOff && primaries[p].EndOffset > desiredStart)
                        desiredStart = firstEbrOff;
                    if (primaries[p].StartingOffset >= lastLogEnd && primaries[p].StartingOffset < desiredEnd)
                        desiredEnd = lastLogEnd;
                }

                // Tighten extended container strictly to [firstEbrOff .. lastLogEnd] when shrinking/moving so free space outside logicals is usable for primaries too
                desiredStart = firstEbrOff;
                desiredEnd = lastLogEnd;

                extContainer.StartingOffset = desiredStart;
                extContainer.PartitionLength = desiredEnd - desiredStart;
                extContainer.PartitionNumber = 0;
                extContainer.IsExtendedContainer = true;
                extContainer.IsLogical = false;
                if (!IsExtendedType(extContainer.MbrPartitionType))
                    extContainer.MbrPartitionType = 0x0F;
                extContainer.FileSystem = FileSystemType.Extended;
                extContainer.FlagsSummary = "extended";
                extContainer.EnsureInstanceId(disk.MbrSignature);
            }

            disk.HasExtendedContainer = true;
            disk.ExtendedContainerOffset = extContainer.StartingOffset;
            disk.ExtendedContainerLength = extContainer.PartitionLength;
            disk.ExtendedContainerType = extContainer.MbrPartitionType;

            for (int i = 0; i < primaries.Count; i++)
            {
                primaries[i].PartitionNumber = i + 1;
                primaries[i].EnsureInstanceId(disk.MbrSignature);
            }

            // Keep disk.Partitions canonically ordered: primaries/extended then logicals by offset
            disk.Partitions = disk.Partitions
                .OrderBy(p => p.StartingOffset)
                .ThenBy(p => p.IsExtendedContainer ? 0 : 1)
                .ToList();

            ValidateMbrBounds(disk);
            ValidateNoPrimaryOverlaps(primaries, extContainer);
        }

        /// <summary>
        /// Adjusts requested <c>(startOffset, lengthBytes)</c> inside an unallocated region when creating a
        /// logical MBR partition so the mandatory 1 MiB EBR header gap sits immediately before <c>startOffset</c>.
        /// </summary>
        public static void PlanLogicalPartitionPlacement(
            DiskInfo disk,
            long requestedStart,
            long requestedLength,
            out long ebrHeaderOffset,
            out long actualLogicalStart,
            out long actualLogicalLength)
        {
            int sec = disk != null ? Math.Max(512, disk.LogicalSectorSize) : 512;
            long gap = DefaultEbrLeadGapBytes;

            // Check if [requestedStart - gap, requestedStart) is free of any primary or logical partition payload
            bool gapBeforeIsFree = (requestedStart - gap) >= sec;
            if (gapBeforeIsFree && disk != null)
            {
                for (int i = 0; i < disk.Partitions.Count; i++)
                {
                    PartitionEntry p = disk.Partitions[i];
                    if (p.IsExtendedContainer || p.PartitionLength <= 0)
                        continue;
                    if (p.StartingOffset < requestedStart && p.EndOffset > (requestedStart - gap))
                    {
                        gapBeforeIsFree = false;
                        break;
                    }
                }
            }

            if (gapBeforeIsFree)
            {
                ebrHeaderOffset = requestedStart - gap;
                actualLogicalStart = requestedStart;
                actualLogicalLength = requestedLength;
                return;
            }

            // Carve the 1 MiB EBR header out of the front of the requested unallocated span
            if (requestedLength <= gap + sec)
                throw new InvalidOperationException("Logical partition size must exceed 1 MiB to reserve the EBR header gap.");

            ebrHeaderOffset = requestedStart;
            actualLogicalStart = requestedStart + gap;
            actualLogicalLength = requestedLength - gap;
        }

        private static void ValidateNoPrimaryOverlaps(List<PartitionEntry> primaries, PartitionEntry extContainer)
        {
            var top = new List<PartitionEntry>(primaries);
            if (extContainer != null && extContainer.PartitionLength > 0)
                top.Add(extContainer);

            top.Sort(delegate(PartitionEntry a, PartitionEntry b)
            {
                return a.StartingOffset.CompareTo(b.StartingOffset);
            });

            for (int i = 1; i < top.Count; i++)
            {
                if (top[i].StartingOffset < top[i - 1].EndOffset)
                {
                    throw new InvalidOperationException(string.Format(
                        "MBR top-level partition overlap between [0x{0:X}..0x{1:X}) and [0x{2:X}..0x{3:X}).",
                        top[i - 1].StartingOffset, top[i - 1].EndOffset,
                        top[i].StartingOffset, top[i].EndOffset));
                }
            }
        }

        /// <summary>
        /// Parses LBA 0 MBR + any Extended (`0x05`/`0x0F`/`0x85`) EBR linked list on a virtual or readable disk.
        /// </summary>
        public static void ParseMbrAndEbrChain(DiskInfo disk, Func<long, int, byte[]> readSectors)
        {
            if (disk == null || readSectors == null)
                return;

            int sec = Math.Max(512, disk.LogicalSectorSize);
            byte[] mbr = readSectors(0L, sec);
            if (mbr == null || mbr.Length < 512 || mbr[510] != 0x55 || mbr[511] != 0xAA)
            {
                disk.PartitionStyle = PartitionTableStyle.RAW;
                return;
            }

            disk.PartitionStyle = PartitionTableStyle.MBR;
            disk.MbrSignature = BitConverter.ToUInt32(mbr, 0x1B8);
            disk.MaxPartitions = 128;
            disk.HasExtendedContainer = false;
            disk.ExtendedContainerOffset = 0;
            disk.ExtendedContainerLength = 0;
            disk.ExtendedContainerType = 0;
            disk.Partitions.Clear();

            PartitionEntry extEntry = null;
            int primaryNum = 0;

            for (int i = 0; i < 4; i++)
            {
                int off = 0x1BE + i * 16;
                byte status = mbr[off];
                byte pType = mbr[off + 4];
                uint startLba = BitConverter.ToUInt32(mbr, off + 8);
                uint countLba = BitConverter.ToUInt32(mbr, off + 12);

                if (pType == 0 || startLba == 0 || countLba == 0)
                    continue;

                long startBytes = (long)startLba * sec;
                long lenBytes = (long)countLba * sec;
                if (startBytes < 0 || lenBytes <= 0 || startBytes + lenBytes > disk.TotalSizeBytes)
                    continue;

                bool isExt = IsExtendedType(pType);
                if (!isExt)
                    primaryNum++;

                var p = new PartitionEntry
                {
                    DiskNumber = disk.DiskNumber,
                    PartitionNumber = isExt ? 0 : primaryNum,
                    StartingOffset = startBytes,
                    PartitionLength = lenBytes,
                    LogicalSectorSize = sec,
                    PhysicalSectorSize = disk.PhysicalSectorSize,
                    MbrPartitionType = pType,
                    MbrBootable = (status == 0x80),
                    IsExtendedContainer = isExt,
                    IsLogical = false,
                    FileSystem = isExt ? FileSystemType.Extended : Win32DiskInterop.GuessFsFromMbrType(pType),
                    FlagsSummary = isExt ? "extended" : (status == 0x80 ? "boot" : string.Empty)
                };
                p.EnsureInstanceId(disk.MbrSignature);
                disk.Partitions.Add(p);

                if (isExt && extEntry == null)
                {
                    extEntry = p;
                    disk.HasExtendedContainer = true;
                    disk.ExtendedContainerOffset = p.StartingOffset;
                    disk.ExtendedContainerLength = p.PartitionLength;
                    disk.ExtendedContainerType = p.MbrPartitionType;
                }
            }

            if (extEntry == null)
                return;

            // Walk the EBR linked list starting at extBaseLba
            ulong extBaseLba = (ulong)(extEntry.StartingOffset / sec);
            ulong extEndLba = (ulong)(extEntry.EndOffset / sec);
            ulong currentEbrLba = extBaseLba;
            var visited = new HashSet<ulong>();
            int logicalIndex = 0;

            while (currentEbrLba >= extBaseLba && currentEbrLba < extEndLba && visited.Count < 128)
            {
                if (!visited.Add(currentEbrLba))
                    break; // Corrupted cycle guard

                long ebrByteOff = (long)currentEbrLba * sec;
                if (ebrByteOff < 0 || ebrByteOff + sec > disk.TotalSizeBytes)
                    break;

                byte[] ebr = readSectors(ebrByteOff, sec);
                if (ebr == null || ebr.Length < 512 || ebr[510] != 0x55 || ebr[511] != 0xAA)
                    break;

                // Slot 0 (0x1BE): logical partition relative to currentEbrLba
                byte logStatus = ebr[0x1BE];
                byte logType = ebr[0x1BE + 4];
                uint logRelStart = BitConverter.ToUInt32(ebr, 0x1BE + 8);
                uint logCount = BitConverter.ToUInt32(ebr, 0x1BE + 12);

                if (logType != 0 && !IsExtendedType(logType) && logRelStart > 0 && logCount > 0)
                {
                    ulong absStartLba = currentEbrLba + logRelStart;
                    ulong absEndLba = absStartLba + logCount;
                    if (absEndLba <= extEndLba && (long)absEndLba * sec <= disk.TotalSizeBytes)
                    {
                        logicalIndex++;
                        var logPart = new PartitionEntry
                        {
                            DiskNumber = disk.DiskNumber,
                            PartitionNumber = 4 + logicalIndex,
                            StartingOffset = (long)absStartLba * sec,
                            PartitionLength = (long)logCount * sec,
                            EbrHeaderOffset = ebrByteOff,
                            LogicalSectorSize = sec,
                            PhysicalSectorSize = disk.PhysicalSectorSize,
                            MbrPartitionType = logType,
                            MbrBootable = (logStatus == 0x80),
                            IsLogical = true,
                            IsExtendedContainer = false,
                            FileSystem = Win32DiskInterop.GuessFsFromMbrType(logType),
                            FlagsSummary = logStatus == 0x80 ? "boot, logical" : "logical"
                        };
                        logPart.EnsureInstanceId(disk.MbrSignature);
                        disk.Partitions.Add(logPart);
                    }
                }

                // Slot 1 (0x1CE): next EBR link relative to extBaseLba
                byte linkType = ebr[0x1CE + 4];
                uint linkRelStart = BitConverter.ToUInt32(ebr, 0x1CE + 8);
                uint linkCount = BitConverter.ToUInt32(ebr, 0x1CE + 12);
                if (linkType == 0 || linkCount == 0)
                    break;

                currentEbrLba = extBaseLba + linkRelStart;
            }
        }

        /// <summary>
        /// Enriches a physical MBR disk queried via <c>IOCTL_DISK_GET_DRIVE_LAYOUT_EX</c> with exact
        /// <c>EbrHeaderOffset</c> values read from the on-disk EBR chain.
        /// </summary>
        public static void EnrichPhysicalMbrLayout(DiskInfo disk)
        {
            if (disk == null || disk.IsVirtualImage || !disk.CanRawRead || disk.PartitionStyle != PartitionTableStyle.MBR)
                return;

            var ext = disk.Partitions.FirstOrDefault(p => p.IsExtendedContainer);
            if (ext == null)
                return;

            int sec = Math.Max(512, disk.LogicalSectorSize);
            ulong extBaseLba = (ulong)(ext.StartingOffset / sec);
            ulong extEndLba = (ulong)(ext.EndOffset / sec);
            ulong curLba = extBaseLba;
            var visited = new HashSet<ulong>();

            while (curLba >= extBaseLba && curLba < extEndLba && visited.Count < 128)
            {
                if (!visited.Add(curLba))
                    break;

                long ebrOff = (long)curLba * sec;
                byte[] ebr = Win32DiskInterop.ReadRawDiskSectors(disk.DevicePath, disk.DiskNumber, ebrOff, sec, sec);
                if (ebr == null || ebr.Length < 512 || ebr[510] != 0x55 || ebr[511] != 0xAA)
                    break;

                byte logType = ebr[0x1BE + 4];
                uint logRel = BitConverter.ToUInt32(ebr, 0x1BE + 8);
                uint logCnt = BitConverter.ToUInt32(ebr, 0x1BE + 12);
                if (logType != 0 && logRel > 0 && logCnt > 0)
                {
                    long absStart = (long)(curLba + logRel) * sec;
                    var match = disk.Partitions.FirstOrDefault(p => p.IsLogical && p.StartingOffset == absStart);
                    if (match != null)
                        match.EbrHeaderOffset = ebrOff;
                }

                byte linkType = ebr[0x1CE + 4];
                uint linkRel = BitConverter.ToUInt32(ebr, 0x1CE + 8);
                uint linkCnt = BitConverter.ToUInt32(ebr, 0x1CE + 12);
                if (linkType == 0 || linkCnt == 0)
                    break;

                curLba = extBaseLba + linkRel;
            }
        }

        /// <summary>
        /// Writes LBA 0 MBR (preserving bootstrap code `[0..439]`) and all EBR linked-list sectors
        /// via the provided read/write/flush callbacks. Writes EBR sectors + Flush BEFORE updating LBA 0 MBR!
        /// </summary>
        public static void WriteMbrAndEbrChain(
            DiskInfo disk,
            Func<long, int, byte[]> readSectors,
            Action<long, byte[]> writeSectors,
            Action flushDisk)
        {
            if (disk == null)
                throw new ArgumentNullException("disk");

            NormalizeMbrTopology(disk);

            int sec = Math.Max(512, disk.LogicalSectorSize);
            if (disk.MbrSignature == 0)
                disk.MbrSignature = (uint)(Guid.NewGuid().GetHashCode() | 0x01000001);

            var logicals = disk.Partitions
                .Where(p => p.IsLogical && !p.IsExtendedContainer && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .ToList();

            PartitionEntry extEntry = disk.Partitions.FirstOrDefault(p => p.IsExtendedContainer && p.PartitionLength > 0);

            // Step 1: Write all EBR sectors in reverse order (tail -> head) and flush before updating LBA 0!
            if (logicals.Count > 0 && extEntry != null)
            {
                ulong extBaseLba = (ulong)(extEntry.StartingOffset / sec);
                for (int i = logicals.Count - 1; i >= 0; i--)
                {
                    PartitionEntry log = logicals[i];
                    ulong ebrLba = (ulong)(log.EbrHeaderOffset / sec);
                    ulong logStartLba = (ulong)(log.StartingOffset / sec);
                    uint relStart = (uint)(logStartLba - ebrLba);
                    uint countLba = (uint)(log.PartitionLength / sec);

                    byte[] ebr = new byte[sec];
                    byte mType = log.MbrPartitionType != 0 ? log.MbrPartitionType : MapFileSystemToMbrType(log.FileSystem);
                    log.MbrPartitionType = mType;

                    // Slot 0 (0x1BE): logical partition relative to ebrLba
                    WriteMbrPartitionSlot(
                        ebr,
                        0x1BE,
                        log.MbrBootable,
                        mType,
                        (uint)Math.Min(MaxMbrLba, logStartLba),
                        relStart,
                        countLba);

                    // Slot 1 (0x1CE): next EBR link relative to extBaseLba
                    if (i + 1 < logicals.Count)
                    {
                        PartitionEntry nextLog = logicals[i + 1];
                        ulong nextEbrLba = (ulong)(nextLog.EbrHeaderOffset / sec);
                        ulong nextEndLba = (ulong)(nextLog.EndOffset / sec);
                        uint nextRel = (uint)(nextEbrLba - extBaseLba);
                        uint nextSpan = (uint)(nextEndLba - nextEbrLba);

                        WriteMbrPartitionSlot(
                            ebr,
                            0x1CE,
                            false,
                            0x05,
                            (uint)Math.Min(MaxMbrLba, nextEbrLba),
                            nextRel,
                            nextSpan);
                    }

                    ebr[510] = 0x55;
                    ebr[511] = 0xAA;
                    writeSectors(log.EbrHeaderOffset, ebr);
                }

                if (flushDisk != null)
                    flushDisk();
            }

            // Step 2: Build and write LBA 0 MBR preserving bootstrap code [0..439]
            byte[] mbr = new byte[sec];
            if (readSectors != null)
            {
                try
                {
                    byte[] existing = readSectors(0L, sec);
                    if (existing != null && existing.Length >= 440)
                        Array.Copy(existing, 0, mbr, 0, 440);
                }
                catch { }
            }

            BitConverter.GetBytes(disk.MbrSignature).CopyTo(mbr, 0x1B8);
            mbr[0x1BC] = 0;
            mbr[0x1BD] = 0;

            var topSlots = disk.Partitions
                .Where(p => !p.IsLogical && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .Take(4)
                .ToList();

            for (int i = 0; i < topSlots.Count; i++)
            {
                PartitionEntry p = topSlots[i];
                byte pType = p.IsExtendedContainer
                    ? (IsExtendedType(p.MbrPartitionType) ? p.MbrPartitionType : (byte)0x0F)
                    : (p.MbrPartitionType != 0 ? p.MbrPartitionType : MapFileSystemToMbrType(p.FileSystem));
                p.MbrPartitionType = pType;

                uint startLba = (uint)(p.StartingOffset / sec);
                uint countLba = (uint)(p.PartitionLength / sec);
                WriteMbrPartitionSlot(mbr, 0x1BE + i * 16, !p.IsExtendedContainer && p.MbrBootable, pType, startLba, startLba, countLba);
            }

            mbr[510] = 0x55;
            mbr[511] = 0xAA;
            writeSectors(0L, mbr);
            if (flushDisk != null)
                flushDisk();
        }

        public static void WriteMbrAndEbrChainToPhysical(DiskInfo disk, Win32DiskInterop.PhysicalRawSession session)
        {
            int sec = Math.Max(512, disk.LogicalSectorSize);
            if (session != null)
            {
                WriteMbrAndEbrChain(
                    disk,
                    delegate(long off, int len) { return session.ReadAt(off, len); },
                    delegate(long off, byte[] data) { session.WriteAt(off, data); },
                    delegate() { session.Flush(); });
            }
            else
            {
                WriteMbrAndEbrChain(
                    disk,
                    delegate(long off, int len) { return Win32DiskInterop.ReadRawDiskSectors(disk.DevicePath, disk.DiskNumber, off, len, sec); },
                    delegate(long off, byte[] data) { Win32DiskInterop.WriteRawDiskSectors(disk.DevicePath, disk.DiskNumber, off, data, sec); },
                    null);
            }
        }

        /// <summary>
        /// Builds the 4-slot-strided <c>DRIVE_LAYOUT_INFORMATION_EX</c> buffer for physical MBR disks,
        /// setting <c>RewritePartition = 1</c> strictly on changed slots.
        /// </summary>
        public static byte[] BuildWin32DriveLayoutExBuffer(DiskInfo desired, byte[] curBuf, int curLen)
        {
            NormalizeMbrTopology(desired);
            if (desired.MbrSignature == 0)
                desired.MbrSignature = (uint)(Guid.NewGuid().GetHashCode() | 0x01000001);

            int curStyle = (curBuf != null && curLen >= 48) ? BitConverter.ToInt32(curBuf, 0) : -1;
            int curCount = (curStyle == 0 && curBuf != null && curLen >= 48) ? BitConverter.ToInt32(curBuf, 4) : 0;
            uint curSig = (curStyle == 0 && curBuf != null && curLen >= 48) ? BitConverter.ToUInt32(curBuf, 8) : 0u;
            bool styleOrSigChanged = (curStyle != 0 || curSig != desired.MbrSignature);

            var topSlots = desired.Partitions
                .Where(p => !p.IsLogical && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .Take(4)
                .ToList();

            var logicals = desired.Partitions
                .Where(p => p.IsLogical && !p.IsExtendedContainer && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .ToList();

            int totalEntries = 4 * (1 + logicals.Count);
            byte[] buf = new byte[48 + totalEntries * 144];
            BitConverter.GetBytes(0).CopyTo(buf, 0); // PARTITION_STYLE_MBR = 0
            BitConverter.GetBytes(totalEntries).CopyTo(buf, 4);
            BitConverter.GetBytes(desired.MbrSignature).CopyTo(buf, 8);

            // Slots 0..3: Primary + Extended Container
            int nextPNum = 1;
            for (int i = 0; i < 4; i++)
            {
                int off = 48 + i * 144;
                if (i < topSlots.Count)
                {
                    PartitionEntry p = topSlots[i];
                    byte mType = p.IsExtendedContainer
                        ? (IsExtendedType(p.MbrPartitionType) ? p.MbrPartitionType : (byte)0x0F)
                        : (p.MbrPartitionType != 0 ? p.MbrPartitionType : MapFileSystemToMbrType(p.FileSystem));
                    p.MbrPartitionType = mType;
                    int pNum = p.IsExtendedContainer ? 0 : nextPNum++;

                    bool changed = styleOrSigChanged || IsMbrSlotChanged(curBuf, curLen, curCount, i, p.StartingOffset, p.PartitionLength, mType, p.MbrBootable);
                    WriteDriveLayoutMbrEntry(buf, off, p.StartingOffset, p.PartitionLength, pNum, changed, mType, !p.IsExtendedContainer && p.MbrBootable, !p.IsExtendedContainer);
                }
                else
                {
                    bool changed = styleOrSigChanged || IsMbrSlotChanged(curBuf, curLen, curCount, i, 0L, 0L, 0, false);
                    WriteDriveLayoutMbrEntry(buf, off, 0L, 0L, 0, changed, 0, false, false);
                }
            }

            // Slots 4*(k+1) + 0..3: EBR logical entries
            for (int k = 0; k < logicals.Count; k++)
            {
                PartitionEntry log = logicals[k];
                byte logType = log.MbrPartitionType != 0 ? log.MbrPartitionType : MapFileSystemToMbrType(log.FileSystem);
                log.MbrPartitionType = logType;

                int baseIdx = 4 * (k + 1);
                int off0 = 48 + baseIdx * 144;
                bool changed0 = styleOrSigChanged || IsMbrSlotChanged(curBuf, curLen, curCount, baseIdx, log.StartingOffset, log.PartitionLength, logType, log.MbrBootable);
                WriteDriveLayoutMbrEntry(buf, off0, log.StartingOffset, log.PartitionLength, 5 + k, changed0, logType, log.MbrBootable, true);

                int off1 = 48 + (baseIdx + 1) * 144;
                if (k + 1 < logicals.Count)
                {
                    PartitionEntry nextLog = logicals[k + 1];
                    long linkStart = nextLog.EbrHeaderOffset;
                    long linkLen = nextLog.EndOffset - nextLog.EbrHeaderOffset;
                    bool changed1 = styleOrSigChanged || IsMbrSlotChanged(curBuf, curLen, curCount, baseIdx + 1, linkStart, linkLen, 0x05, false);
                    WriteDriveLayoutMbrEntry(buf, off1, linkStart, linkLen, 0, changed1, 0x05, false, false);
                }
                else
                {
                    bool changed1 = styleOrSigChanged || IsMbrSlotChanged(curBuf, curLen, curCount, baseIdx + 1, 0L, 0L, 0, false);
                    WriteDriveLayoutMbrEntry(buf, off1, 0L, 0L, 0, changed1, 0, false, false);
                }
            }

            return buf;
        }

        private static bool IsMbrSlotChanged(
            byte[] curBuf,
            int curLen,
            int curCount,
            int slotIndex,
            long desiredStart,
            long desiredLen,
            byte desiredType,
            bool desiredBoot)
        {
            if (curBuf == null || slotIndex >= curCount)
                return desiredType != 0;

            int off = 48 + slotIndex * 144;
            if (off + 144 > curLen)
                return desiredType != 0;

            long prevStart = BitConverter.ToInt64(curBuf, off + 8);
            long prevLen = BitConverter.ToInt64(curBuf, off + 16);
            byte prevType = curBuf[off + 32];
            bool prevBoot = curBuf[off + 33] != 0;

            if (desiredType == 0 && prevType == 0)
                return false;

            return prevStart != desiredStart ||
                   prevLen != desiredLen ||
                   prevType != desiredType ||
                   prevBoot != desiredBoot;
        }

        private static void WriteDriveLayoutMbrEntry(
            byte[] buf,
            int off,
            long startOffset,
            long partLen,
            int partNumber,
            bool rewrite,
            byte mbrType,
            bool bootIndicator,
            bool recognized)
        {
            BitConverter.GetBytes(0).CopyTo(buf, off); // PARTITION_STYLE_MBR
            BitConverter.GetBytes(startOffset).CopyTo(buf, off + 8);
            BitConverter.GetBytes(partLen).CopyTo(buf, off + 16);
            BitConverter.GetBytes(partNumber).CopyTo(buf, off + 24);
            buf[off + 28] = rewrite ? (byte)1 : (byte)0;
            buf[off + 32] = mbrType;
            buf[off + 33] = bootIndicator ? (byte)1 : (byte)0;
            buf[off + 34] = recognized ? (byte)1 : (byte)0;
        }

        private static void WriteMbrPartitionSlot(
            byte[] sector,
            int off,
            bool bootable,
            byte partType,
            uint absStartForChs,
            uint encodedRelStartLba,
            uint sectorCount)
        {
            sector[off + 0] = bootable ? (byte)0x80 : (byte)0x00;
            WriteChsTuple(sector, off + 1, absStartForChs);
            sector[off + 4] = partType;
            ulong endLba = (ulong)absStartForChs + (sectorCount > 0 ? (sectorCount - 1UL) : 0UL);
            WriteChsTuple(sector, off + 5, (uint)Math.Min(MaxMbrLba, endLba));
            BitConverter.GetBytes(encodedRelStartLba).CopyTo(sector, off + 8);
            BitConverter.GetBytes(sectorCount).CopyTo(sector, off + 12);
        }

        private static void WriteChsTuple(byte[] buf, int offset, uint lba)
        {
            const uint heads = 255;
            const uint sectors = 63;
            const uint maxChsLba = 1024u * heads * sectors - 1u;

            if (lba >= maxChsLba)
            {
                buf[offset + 0] = 0xFE;
                buf[offset + 1] = 0xFF;
                buf[offset + 2] = 0xFF;
                return;
            }

            uint cyl = lba / (heads * sectors);
            uint rem = lba % (heads * sectors);
            uint head = rem / sectors;
            uint sec = (rem % sectors) + 1u;

            buf[offset + 0] = (byte)(head & 0xFF);
            buf[offset + 1] = (byte)((sec & 0x3F) | ((cyl >> 2) & 0xC0));
            buf[offset + 2] = (byte)(cyl & 0xFF);
        }

        public static byte MapFileSystemToMbrType(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.exFAT:
                case FileSystemType.ReFS:
                case FileSystemType.UDF:
                case FileSystemType.BitLocker: return 0x07;
                case FileSystemType.FAT32: return 0x0C;
                case FileSystemType.FAT16: return 0x0E;
                case FileSystemType.EfiSystem: return 0xEF;
                case FileSystemType.WindowsRecovery: return 0x27;
                case FileSystemType.LinuxSwap: return 0x82;
                case FileSystemType.LVM2: return 0x8E;
                case FileSystemType.ZFS: return 0xBF;
                case FileSystemType.HFS: return 0xA8;
                case FileSystemType.HFSPlus:
                case FileSystemType.APFS: return 0xAF;
                case FileSystemType.Extended: return 0x0F;
                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                case FileSystemType.Btrfs:
                case FileSystemType.XFS:
                case FileSystemType.F2FS:
                case FileSystemType.SquashFS: return 0x83;
                default: return 0x83;
            }
        }
    }
}
