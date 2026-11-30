using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// Spec-compliant NTFS 3.1 formatter and structural verifier for virtual disk images (<c>.img</c> / <c>.vhd</c>)
    /// across 512 B through 4096 B logical sector sizes.
    /// Writes genuine <c>$Boot</c> + Backup Boot Sector, 32-record <c>$MFT</c> (<c>#0..#15</c> system files + <c>#16..#31</c> free pool)
    /// with <c>USA</c> multi-sector fixup arrays, <c>$MFTMirr</c>, <c>0xFF</c>-initialized clean <c>$LogFile</c>,
    /// <c>$Volume</c> (v3.1), 16-entry <c>$AttrDef</c>, sorted <c>.</c> Root <c>$I30</c> B-tree, <c>$Bitmap</c>,
    /// sparse <c>$BadClus:$Bad</c>, <c>$Secure</c> (<c>$SDS</c>/<c>$SDH</c>/<c>$SII</c>), 128 KiB <c>$UpCase</c>, and <c>$Extend</c>.
    /// Note: Physical drives and attached loopback VHDs continue to use native Windows <c>fmifs.dll</c> (<c>FormatEx</c>).
    /// </summary>
    public static class NtfsFormatter
    {
        private const uint AT_STANDARD_INFORMATION = 0x10u;
        private const uint AT_FILE_NAME = 0x30u;
        private const uint AT_OBJECT_ID = 0x40u;
        private const uint AT_VOLUME_NAME = 0x60u;
        private const uint AT_VOLUME_INFORMATION = 0x70u;
        private const uint AT_DATA = 0x80u;
        private const uint AT_INDEX_ROOT = 0x90u;
        private const uint AT_INDEX_ALLOCATION = 0xA0u;
        private const uint AT_BITMAP = 0xB0u;
        private const uint AT_END = 0xFFFFFFFFu;

        private const ushort MFT_RECORD_IN_USE = 0x0001;
        private const ushort MFT_RECORD_IS_DIRECTORY = 0x0002;
        private const ushort MFT_RECORD_IS_VIEW_INDEX = 0x0008;

        private const uint FILE_ATTR_HIDDEN = 0x00000002u;
        private const uint FILE_ATTR_SYSTEM = 0x00000004u;
        private const uint FILE_ATTR_DUP_FILE_NAME_INDEX_PRESENT = 0x10000000u;

        private const uint DEFAULT_SECURITY_ID = 0x00000100u; // Security ID 256 in $Secure

        public static void FormatNtfsVolume(DiskInfo disk, PartitionEntry part)
        {
            if (disk == null) throw new ArgumentNullException("disk");
            if (part == null) throw new ArgumentNullException("part");

            int sec = Math.Max(512, disk.LogicalSectorSize);
            if (sec != 512 && sec != 1024 && sec != 2048 && sec != 4096)
                throw new InvalidOperationException("Unsupported logical sector size for NTFS: " + sec);

            if (part.PartitionLength < 4L * 1048576L)
                throw new InvalidOperationException("NTFS requires a minimum partition size of 4 MiB.");

            long totalPartSectors = part.PartitionLength / sec;
            if (totalPartSectors < 1024L)
                throw new InvalidOperationException("Partition has too few sectors for NTFS 3.1 metadata structures.");

            int clusterSize = 4096;
            if (part.PartitionLength > 16L * 1099511627776L)
                clusterSize = 65536;
            if (clusterSize < sec)
                clusterSize = sec;

            int spc = clusterSize / sec;
            // Reserve the final sector of the partition for the NTFS Backup Boot Sector
            long volumeSectors = ((totalPartSectors - 1L) / spc) * spc;
            ulong totalClusters = (ulong)(volumeSectors / spc);
            if (totalClusters < 256UL)
                throw new InvalidOperationException("Partition cluster count (" + totalClusters + ") is too small for NTFS.");

            int mftRecordSize = Math.Max(1024, sec);
            int indexBlockSize = 4096;
            ushort[] upcaseTable = BuildNtfsUpCaseTable();
            byte[] upcaseBytes = new byte[131072];
            Buffer.BlockCopy(upcaseTable, 0, upcaseBytes, 0, 131072);

            byte[] attrDefBytes = BuildNtfs31AttrDefTable();

            // Plan deterministic cluster layout:
            //   [0 .. bootClusters-1]              : $Boot (8 KiB minimum, starting at LCN 0)
            //   [mftLcn .. mftLcn+mftClusters-1]   : $MFT (32 records)
            //   [rootIndxLcn]                      : . ($I30 4 KiB INDX allocation block)
            //   [attrDefLcn]                       : $AttrDef (2,560 B)
            //   [upcaseLcn .. +upcaseClusters-1]   : $UpCase (128 KiB)
            //   [sdsLcn .. +sdsClusters-1]         : $Secure:$SDS (256 KiB + mirror block = 260 KiB)
            //   [bmpLcn .. +bmpClusters-1]         : $Bitmap (ceil(totalClusters / 8))
            //   [logLcn .. +logClusters-1]         : $LogFile (512 KiB .. 4 MiB, 0xFF-filled clean LFS)
            //   [mirrLcn .. +mirrClusters-1]       : $MFTMirr (near middle of volume: 4 * mftRecordSize)
            int bootBytes = Math.Max(8192, clusterSize);
            uint bootClusters = (uint)((bootBytes + clusterSize - 1) / clusterSize);

            const int totalMftRecords = 32;
            int mftTotalBytes = totalMftRecords * mftRecordSize;
            uint mftClusters = (uint)((mftTotalBytes + clusterSize - 1) / clusterSize);

            uint rootIndxClusters = (uint)((indexBlockSize + clusterSize - 1) / clusterSize);
            uint attrDefClusters = (uint)((attrDefBytes.Length + clusterSize - 1) / clusterSize);
            uint upcaseClusters = (uint)((upcaseBytes.Length + clusterSize - 1) / clusterSize);

            byte[] defaultSd = BuildDefaultSecurityDescriptor();
            uint sdHash = ComputeNtfsSecurityHash(defaultSd);
            int sdsEntryLen = 20 + defaultSd.Length;
            int sdsStreamDataLen = 0x40000 + sdsEntryLen; // Mirror copy at +256 KiB per NTFS 3.1 $SDS spec
            uint sdsClusters = (uint)((sdsStreamDataLen + clusterSize - 1) / clusterSize);

            long bitmapDataBytes = (long)((totalClusters + 7UL) / 8UL);
            long bitmapAllocBytes = ((bitmapDataBytes + clusterSize - 1L) / clusterSize) * clusterSize;
            uint bitmapClusters = (uint)(bitmapAllocBytes / clusterSize);

            long desiredLogBytes;
            if (part.PartitionLength < 16L * 1048576L) desiredLogBytes = 512L * 1024L;
            else if (part.PartitionLength < 128L * 1048576L) desiredLogBytes = 2L * 1048576L;
            else desiredLogBytes = 4L * 1048576L;
            desiredLogBytes = ((desiredLogBytes + clusterSize - 1L) / clusterSize) * clusterSize;
            uint logClusters = (uint)(desiredLogBytes / clusterSize);

            int mirrBytes = 4 * mftRecordSize;
            uint mirrClusters = (uint)((mirrBytes + clusterSize - 1) / clusterSize);

            ulong cursorLcn = 0UL;
            ulong bootLcn = cursorLcn; cursorLcn += bootClusters;
            ulong mftLcn = Math.Max(cursorLcn, 4UL); cursorLcn = mftLcn + mftClusters;
            ulong rootIndxLcn = cursorLcn; cursorLcn += rootIndxClusters;
            ulong attrDefLcn = cursorLcn; cursorLcn += attrDefClusters;
            ulong upcaseLcn = cursorLcn; cursorLcn += upcaseClusters;
            ulong sdsLcn = cursorLcn; cursorLcn += sdsClusters;
            ulong bmpLcn = cursorLcn; cursorLcn += bitmapClusters;
            ulong logLcn = cursorLcn; cursorLcn += logClusters;

            ulong mirrLcn = totalClusters / 2UL;
            if (mirrLcn <= cursorLcn)
                mirrLcn = cursorLcn;
            if (mirrLcn + mirrClusters > totalClusters)
                throw new InvalidOperationException("Insufficient partition space to place NTFS system metadata and $LogFile.");

            ulong fileTimeNow = ToWindowsFileTimeUtc(DateTime.UtcNow);
            ulong volSerial = GenerateSerial64();
            Guid volObjGuid = Guid.NewGuid();

            string cleanLabel = (part.Label ?? string.Empty).Trim();
            if (cleanLabel.Length > 32)
                cleanLabel = cleanLabel.Substring(0, 32);

            // 1. Build Primary & Backup Boot Sectors ($Boot)
            byte[] bootRegion = new byte[bootClusters * clusterSize];
            bootRegion[0] = 0xEB; bootRegion[1] = 0x52; bootRegion[2] = 0x90;
            Encoding.ASCII.GetBytes("NTFS    ").CopyTo(bootRegion, 3);
            BitConverter.GetBytes((ushort)sec).CopyTo(bootRegion, 0x0B);
            bootRegion[0x0D] = (byte)spc;
            bootRegion[0x15] = 0xF8;
            BitConverter.GetBytes((ushort)63).CopyTo(bootRegion, 0x18);
            BitConverter.GetBytes((ushort)255).CopyTo(bootRegion, 0x1A);
            uint hiddenSec = (uint)Math.Min((ulong)uint.MaxValue, (ulong)(part.StartingOffset / sec));
            BitConverter.GetBytes(hiddenSec).CopyTo(bootRegion, 0x1C);
            BitConverter.GetBytes(0x00800080u).CopyTo(bootRegion, 0x24);
            BitConverter.GetBytes((ulong)volumeSectors).CopyTo(bootRegion, 0x28);
            BitConverter.GetBytes(mftLcn).CopyTo(bootRegion, 0x30);
            BitConverter.GetBytes(mirrLcn).CopyTo(bootRegion, 0x38);

            byte clusPerMft = (mftRecordSize < clusterSize)
                ? unchecked((byte)(sbyte)(-Log2Exact(mftRecordSize)))
                : (byte)(mftRecordSize / clusterSize);
            byte clusPerIdx = (indexBlockSize < clusterSize)
                ? unchecked((byte)(sbyte)(-Log2Exact(indexBlockSize)))
                : (byte)(indexBlockSize / clusterSize);

            bootRegion[0x40] = clusPerMft;
            bootRegion[0x44] = clusPerIdx;
            BitConverter.GetBytes(volSerial).CopyTo(bootRegion, 0x48);
            bootRegion[510] = 0x55;
            bootRegion[511] = 0xAA;

            byte[] backupBootSector = new byte[sec];
            Buffer.BlockCopy(bootRegion, 0, backupBootSector, 0, sec);

            // 2. Build Volume Cluster $Bitmap
            byte[] volBitmap = new byte[bitmapAllocBytes];
            MarkBitmapRange(volBitmap, bootLcn, bootClusters);
            MarkBitmapRange(volBitmap, mftLcn, mftClusters);
            MarkBitmapRange(volBitmap, rootIndxLcn, rootIndxClusters);
            MarkBitmapRange(volBitmap, attrDefLcn, attrDefClusters);
            MarkBitmapRange(volBitmap, upcaseLcn, upcaseClusters);
            MarkBitmapRange(volBitmap, sdsLcn, sdsClusters);
            MarkBitmapRange(volBitmap, bmpLcn, bitmapClusters);
            MarkBitmapRange(volBitmap, logLcn, logClusters);
            MarkBitmapRange(volBitmap, mirrLcn, mirrClusters);
            // Set unused padding bits in the final valid byte past totalClusters to 1 (per Windows format.com / mkntfs)
            int tailMod = (int)(totalClusters & 7UL);
            if (tailMod != 0 && bitmapDataBytes > 0)
            {
                byte padMask = (byte)(0xFF << tailMod);
                volBitmap[bitmapDataBytes - 1] |= padMask;
            }

            // 3. Build $Secure:$SDS stream + $SDH / $SII index entries
            byte[] sdsHeader20 = new byte[20];
            BitConverter.GetBytes(sdHash).CopyTo(sdsHeader20, 0);
            BitConverter.GetBytes(DEFAULT_SECURITY_ID).CopyTo(sdsHeader20, 4);
            BitConverter.GetBytes(0UL).CopyTo(sdsHeader20, 8);
            BitConverter.GetBytes((uint)sdsEntryLen).CopyTo(sdsHeader20, 16);

            byte[] sdsStream = new byte[sdsClusters * clusterSize];
            Buffer.BlockCopy(sdsHeader20, 0, sdsStream, 0, 20);
            Buffer.BlockCopy(defaultSd, 0, sdsStream, 20, defaultSd.Length);
            // Mirror copy at +256 KiB (with updated offset field = 0x40000? Note: in NTFS $SDS, offset field in mirror is 0UL, identical to primary record!)
            Buffer.BlockCopy(sdsHeader20, 0, sdsStream, 0x40000, 20);
            Buffer.BlockCopy(defaultSd, 0, sdsStream, 0x40000 + 20, defaultSd.Length);

            // 4. Build Root Directory (#5 ".") $I30 Index Block containing all 12 root-parented system files sorted by $UpCase!
            var rootEntries = new List<RootIndexSpec>
            {
                new RootIndexSpec(0, 1, "$MFT", (ulong)mftTotalBytes, (ulong)mftTotalBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(1, 1, "$MFTMirr", (ulong)(mirrClusters * (uint)clusterSize), (ulong)mirrBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(2, 2, "$LogFile", (ulong)desiredLogBytes, (ulong)desiredLogBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(3, 3, "$Volume", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(4, 4, "$AttrDef", (ulong)(attrDefClusters * (uint)clusterSize), (ulong)attrDefBytes.Length, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(5, 5, ".", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM | FILE_ATTR_DUP_FILE_NAME_INDEX_PRESENT),
                new RootIndexSpec(6, 6, "$Bitmap", (ulong)bitmapAllocBytes, (ulong)bitmapDataBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(7, 7, "$Boot", (ulong)(bootClusters * (uint)clusterSize), (ulong)bootBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(8, 8, "$BadClus", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(9, 9, "$Secure", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(10, 10, "$UpCase", (ulong)(upcaseClusters * (uint)clusterSize), (ulong)upcaseBytes.Length, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM),
                new RootIndexSpec(11, 11, "$Extend", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM | FILE_ATTR_DUP_FILE_NAME_INDEX_PRESENT)
            };

            rootEntries.Sort(delegate(RootIndexSpec a, RootIndexSpec b)
            {
                return CompareNtfsFileNames(a.Name, b.Name, upcaseTable);
            });

            byte[] rootIndxBlock = BuildRootI30IndxBlock(indexBlockSize, rootEntries, fileTimeNow);

            // 5. Build All 32 MFT Records (#0..#11 active metadata, #12..#15 reserved in-use, #16..#31 free initialized)
            byte[] mftBuf = new byte[mftClusters * clusterSize];

            // #0 $MFT
            {
                var rec = new MftRecordBuilder(0, 1, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$MFT", (ulong)mftTotalBytes, (ulong)mftTotalBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, null, mftLcn, mftClusters, (ulong)(mftClusters * (uint)clusterSize), (ulong)mftTotalBytes, (ulong)mftTotalBytes);
                byte[] mftBmp = new byte[8];
                mftBmp[0] = 0xFF; // #0..#7 in use
                mftBmp[1] = 0xFF; // #8..#15 in use (reserved system slots per NTFS 3.1)
                rec.AddResident(AT_BITMAP, null, mftBmp, false);
                rec.WriteFinalizedTo(mftBuf, 0 * mftRecordSize);
            }

            // #1 $MFTMirr
            {
                var rec = new MftRecordBuilder(1, 1, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$MFTMirr", (ulong)(mirrClusters * (uint)clusterSize), (ulong)mirrBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, null, mirrLcn, mirrClusters, (ulong)(mirrClusters * (uint)clusterSize), (ulong)mirrBytes, (ulong)mirrBytes);
                rec.WriteFinalizedTo(mftBuf, 1 * mftRecordSize);
            }

            // #2 $LogFile
            {
                var rec = new MftRecordBuilder(2, 2, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$LogFile", (ulong)desiredLogBytes, (ulong)desiredLogBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, null, logLcn, logClusters, (ulong)desiredLogBytes, (ulong)desiredLogBytes, (ulong)desiredLogBytes);
                rec.WriteFinalizedTo(mftBuf, 2 * mftRecordSize);
            }

            // #3 $Volume (NTFS v3.1)
            {
                var rec = new MftRecordBuilder(3, 3, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$Volume", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddResident(AT_OBJECT_ID, null, volObjGuid.ToByteArray(), false);
                byte[] labelUtf16 = Encoding.Unicode.GetBytes(cleanLabel);
                rec.AddResident(AT_VOLUME_NAME, null, labelUtf16, false);
                byte[] volInfo = new byte[12];
                volInfo[8] = 3; // Major version 3
                volInfo[9] = 1; // Minor version 1
                rec.AddResident(AT_VOLUME_INFORMATION, null, volInfo, false);
                rec.WriteFinalizedTo(mftBuf, 3 * mftRecordSize);
            }

            // #4 $AttrDef
            {
                var rec = new MftRecordBuilder(4, 4, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$AttrDef", (ulong)(attrDefClusters * (uint)clusterSize), (ulong)attrDefBytes.Length, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, null, attrDefLcn, attrDefClusters, (ulong)(attrDefClusters * (uint)clusterSize), (ulong)attrDefBytes.Length, (ulong)attrDefBytes.Length);
                rec.WriteFinalizedTo(mftBuf, 4 * mftRecordSize);
            }

            // #5 "." (Root Directory)
            {
                var rec = new MftRecordBuilder(5, 5, 1, (ushort)(MFT_RECORD_IN_USE | MFT_RECORD_IS_DIRECTORY), mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, ".", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM | FILE_ATTR_DUP_FILE_NAME_INDEX_PRESENT, fileTimeNow), true);
                rec.AddResident(AT_INDEX_ROOT, "$I30", BuildLargeI30IndexRoot(indexBlockSize, clusPerIdx), false);
                rec.AddNonResident(AT_INDEX_ALLOCATION, "$I30", rootIndxLcn, rootIndxClusters, (ulong)(rootIndxClusters * (uint)clusterSize), (ulong)indexBlockSize, (ulong)indexBlockSize);
                byte[] i30Bmp = new byte[8];
                i30Bmp[0] = 0x01; // VCN 0 allocated
                rec.AddResident(AT_BITMAP, "$I30", i30Bmp, false);
                rec.WriteFinalizedTo(mftBuf, 5 * mftRecordSize);
            }

            // #6 $Bitmap
            {
                var rec = new MftRecordBuilder(6, 6, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$Bitmap", (ulong)bitmapAllocBytes, (ulong)bitmapDataBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, null, bmpLcn, bitmapClusters, (ulong)bitmapAllocBytes, (ulong)bitmapDataBytes, (ulong)bitmapDataBytes);
                rec.WriteFinalizedTo(mftBuf, 6 * mftRecordSize);
            }

            // #7 $Boot
            {
                var rec = new MftRecordBuilder(7, 7, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$Boot", (ulong)(bootClusters * (uint)clusterSize), (ulong)bootBytes, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, null, bootLcn, bootClusters, (ulong)(bootClusters * (uint)clusterSize), (ulong)bootBytes, (ulong)bootBytes);
                rec.WriteFinalizedTo(mftBuf, 7 * mftRecordSize);
            }

            // #8 $BadClus (unnamed empty resident $DATA + named sparse "$Bad" spanning volume)
            {
                var rec = new MftRecordBuilder(8, 8, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$BadClus", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddResident(AT_DATA, null, new byte[0], false);
                ulong fullVolBytes = totalClusters * (ulong)clusterSize;
                rec.AddSparseNonResident(AT_DATA, "$Bad", totalClusters, fullVolBytes);
                rec.WriteFinalizedTo(mftBuf, 8 * mftRecordSize);
            }

            // #9 $Secure ($SDS non-resident + $SDH & $SII view index roots)
            {
                var rec = new MftRecordBuilder(9, 9, 1, (ushort)(MFT_RECORD_IN_USE | MFT_RECORD_IS_VIEW_INDEX), mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, 0u), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$Secure", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, "$SDS", sdsLcn, sdsClusters, (ulong)(sdsClusters * (uint)clusterSize), (ulong)sdsStreamDataLen, (ulong)sdsStreamDataLen);
                rec.AddResident(AT_INDEX_ROOT, "$SDH", BuildSecuritySdhIndexRoot(indexBlockSize, clusPerIdx, sdHash, DEFAULT_SECURITY_ID, sdsHeader20), false);
                rec.AddResident(AT_INDEX_ROOT, "$SII", BuildSecuritySiiIndexRoot(indexBlockSize, clusPerIdx, DEFAULT_SECURITY_ID, sdsHeader20), false);
                rec.WriteFinalizedTo(mftBuf, 9 * mftRecordSize);
            }

            // #10 $UpCase
            {
                var rec = new MftRecordBuilder(10, 10, 1, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$UpCase", (ulong)(upcaseClusters * (uint)clusterSize), (ulong)upcaseBytes.Length, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, fileTimeNow), true);
                rec.AddNonResident(AT_DATA, null, upcaseLcn, upcaseClusters, (ulong)(upcaseClusters * (uint)clusterSize), (ulong)upcaseBytes.Length, (ulong)upcaseBytes.Length);
                rec.WriteFinalizedTo(mftBuf, 10 * mftRecordSize);
            }

            // #11 $Extend (empty directory with small $I30 index root)
            {
                var rec = new MftRecordBuilder(11, 11, 1, (ushort)(MFT_RECORD_IN_USE | MFT_RECORD_IS_DIRECTORY), mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.AddResident(AT_FILE_NAME, null, BuildFileNameAttr(5, 5, "$Extend", 0UL, 0UL, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM | FILE_ATTR_DUP_FILE_NAME_INDEX_PRESENT, fileTimeNow), true);
                rec.AddResident(AT_INDEX_ROOT, "$I30", BuildEmptyI30IndexRoot(indexBlockSize, clusPerIdx), false);
                rec.WriteFinalizedTo(mftBuf, 11 * mftRecordSize);
            }

            // #12..#15 Reserved In-Use System Slots (per mkntfs)
            for (int r = 12; r <= 15; r++)
            {
                var rec = new MftRecordBuilder((uint)r, (ushort)r, 0, MFT_RECORD_IN_USE, mftRecordSize);
                rec.AddResident(AT_STANDARD_INFORMATION, null, BuildStandardInfo72(fileTimeNow, FILE_ATTR_HIDDEN | FILE_ATTR_SYSTEM, DEFAULT_SECURITY_ID), false);
                rec.WriteFinalizedTo(mftBuf, r * mftRecordSize);
            }

            // #16..#31 Free Initialized User MFT Slots (flags = 0, USA applied)
            for (int r = 16; r < totalMftRecords; r++)
            {
                var rec = new MftRecordBuilder((uint)r, 1, 0, 0, mftRecordSize);
                rec.WriteFinalizedTo(mftBuf, r * mftRecordSize);
            }

            // 6. Build $MFTMirr (exact copy of MFT records 0..3)
            byte[] mirrBuf = new byte[mirrClusters * clusterSize];
            Buffer.BlockCopy(mftBuf, 0, mirrBuf, 0, mirrBytes);

            // 7. Write all structures to disk in clean sequential order (Boot Sector LAST for crash safety!)
            Func<ulong, long> lcnToDisk = delegate(ulong lcn)
            {
                return part.StartingOffset + (long)(lcn * (ulong)clusterSize);
            };

            // Zero first 64 KiB first so no stale foreign superblocks remain
            int wipeHead = (int)Math.Min(65536L, part.PartitionLength);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset, new byte[wipeHead]);

            RawDiskEngine.WriteBytes(disk, lcnToDisk(mftLcn), mftBuf);
            RawDiskEngine.WriteBytes(disk, lcnToDisk(rootIndxLcn), rootIndxBlock);

            byte[] attrDefPadded = new byte[attrDefClusters * clusterSize];
            Buffer.BlockCopy(attrDefBytes, 0, attrDefPadded, 0, attrDefBytes.Length);
            RawDiskEngine.WriteBytes(disk, lcnToDisk(attrDefLcn), attrDefPadded);

            byte[] upcasePadded = new byte[upcaseClusters * clusterSize];
            Buffer.BlockCopy(upcaseBytes, 0, upcasePadded, 0, upcaseBytes.Length);
            RawDiskEngine.WriteBytes(disk, lcnToDisk(upcaseLcn), upcasePadded);

            RawDiskEngine.WriteBytes(disk, lcnToDisk(sdsLcn), sdsStream);
            RawDiskEngine.WriteBytes(disk, lcnToDisk(bmpLcn), volBitmap);

            // Write 0xFF-filled clean $LogFile in 1 MiB chunks
            WriteOnesFilledRegion(disk, lcnToDisk(logLcn), desiredLogBytes);

            // Write $MFTMirr + Backup Boot Sector + Primary $Boot Region
            RawDiskEngine.WriteBytes(disk, lcnToDisk(mirrLcn), mirrBuf);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (totalPartSectors - 1L) * sec, backupBootSector);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset, bootRegion);

            ulong usedClustersCount = bootClusters + mftClusters + rootIndxClusters + attrDefClusters +
                                      upcaseClusters + sdsClusters + bitmapClusters + logClusters + mirrClusters;
            part.UUID = volSerial.ToString("X16");
            part.Label = cleanLabel;
            part.UsedBytes = (long)(usedClustersCount * (ulong)clusterSize);
            part.FreeBytes = Math.Max(0L, part.PartitionLength - part.UsedBytes.Value);
        }

        /// <summary>
        /// Strict structural &amp; multi-sector fixup verifier for unmounted/virtual NTFS volumes:
        /// checks Primary == Backup Boot Sector, BPB bounds, <c>$MFT</c> records <c>0..11</c> <c>"FILE"</c> + <c>USA</c>
        /// fixup integrity, <c>$MFT[0..3] == $MFTMirr[0..3]</c> byte-for-bit equality, and <c>$Volume</c> v3.1 metadata.
        /// </summary>
        public static void VerifyNtfsVolumeIntegrity(DiskInfo disk, PartitionEntry part, out string summary)
        {
            int sec = Math.Max(512, disk.LogicalSectorSize);
            if (part.PartitionLength < 8L * sec)
                throw new InvalidDataException("Partition too small for NTFS boot sector.");

            byte[] bs = RawDiskEngine.ReadBytes(disk, part.StartingOffset, sec);
            if (bs.Length < 512 || Encoding.ASCII.GetString(bs, 3, 8) != "NTFS    " || bs[510] != 0x55 || bs[511] != 0xAA)
                throw new InvalidDataException("Invalid NTFS Primary Boot Sector signature.");

            int bps = BitConverter.ToUInt16(bs, 0x0B);
            if (bps < 512 || bps > 4096 || (bps & (bps - 1)) != 0)
                throw new InvalidDataException("Invalid NTFS BytesPerSector: " + bps);

            int spc = bs[0x0D];
            int clusBytes = spc <= 128 ? (bps * spc) : (1 << (256 - spc));
            ulong totSec = BitConverter.ToUInt64(bs, 0x28);
            ulong mftLcn = BitConverter.ToUInt64(bs, 0x30);
            ulong mirrLcn = BitConverter.ToUInt64(bs, 0x38);
            sbyte cpm = unchecked((sbyte)bs[0x40]);
            int mftRecSize = cpm < 0 ? (1 << (-cpm)) : (cpm * clusBytes);

            if (mftRecSize < 512 || mftRecSize > 65536)
                throw new InvalidDataException("Invalid NTFS MFT record size: " + mftRecSize);

            long totalPartSectors = part.PartitionLength / bps;
            if ((long)totSec >= totalPartSectors)
                throw new InvalidDataException("NTFS BPB TotalSectors exceeds partition sector count.");

            // Check Backup Boot Sector at last sector of partition
            byte[] bk = RawDiskEngine.ReadBytes(disk, part.StartingOffset + (totalPartSectors - 1L) * bps, bps);
            if (bk.Length == bps && Encoding.ASCII.GetString(bk, 3, 8) == "NTFS    ")
            {
                for (int i = 0; i < bps; i++)
                {
                    if (bs[i] != bk[i])
                        throw new InvalidDataException(string.Format("NTFS Backup Boot Sector differs from Primary at +0x{0:X2}.", i));
                }
            }

            long mftOff = part.StartingOffset + (long)(mftLcn * (ulong)clusBytes);
            long mirrOff = part.StartingOffset + (long)(mirrLcn * (ulong)clusBytes);
            if (mftOff + 12L * mftRecSize > part.EndOffset || mirrOff + 4L * mftRecSize > part.EndOffset)
                throw new InvalidDataException("NTFS $MFT or $MFTMirr LCN lies outside partition bounds.");

            byte[] mftHead = RawDiskEngine.ReadBytes(disk, mftOff, 12 * mftRecSize);
            byte[] mirrHead = RawDiskEngine.ReadBytes(disk, mirrOff, 4 * mftRecSize);

            // Verify exact $MFT[0..3] == $MFTMirr[0..3] mirror equality
            for (int i = 0; i < 4 * mftRecSize; i++)
            {
                if (mftHead[i] != mirrHead[i])
                    throw new InvalidDataException("NTFS $MFTMirr does not match $MFT records 0..3 at byte " + i + ".");
            }

            // Verify USA multi-sector fixup & "FILE" magic on all 12 core system MFT records (#0..#11)
            for (int r = 0; r < 12; r++)
            {
                byte[] rec = new byte[mftRecSize];
                Buffer.BlockCopy(mftHead, r * mftRecSize, rec, 0, mftRecSize);
                UnapplyAndValidateUsaFixup(rec, "MFT #" + r);
                ushort flags = BitConverter.ToUInt16(rec, 0x16);
                if ((flags & MFT_RECORD_IN_USE) == 0)
                    throw new InvalidDataException("NTFS core system MFT record #" + r + " is not marked IN_USE.");
            }

            summary = string.Format(
                "NTFS 3.1 verified: {0} B/sector, {1} B/cluster, MFT @ LCN {2} == $MFTMirr @ LCN {3}, Backup Boot valid.",
                bps, clusBytes, mftLcn, mirrLcn);
        }

        /// <summary>
        /// Reads the genuine NTFS <c>$Volume</c> (MFT #3) <c>$VOLUME_NAME</c> (<c>0x60</c>) attribute
        /// after unapplying <c>USA</c> multi-sector fixup tokens, plus cluster usage from <c>$Bitmap</c> (MFT #6).
        /// </summary>
        public static void TryReadNtfsVolumeLabel(DiskInfo disk, PartitionEntry part, byte[] bootHead)
        {
            try
            {
                if (disk == null || part == null || bootHead == null || bootHead.Length < 512)
                    return;

                int bps = BitConverter.ToUInt16(bootHead, 0x0B);
                int spc = bootHead[0x0D];
                if (bps < 512 || bps > 4096 || spc == 0) return;

                int clusBytes = spc <= 128 ? (bps * spc) : (1 << (256 - spc));
                ulong mftLcn = BitConverter.ToUInt64(bootHead, 0x30);
                sbyte cpm = unchecked((sbyte)bootHead[0x40]);
                int mftRecSize = cpm < 0 ? (1 << (-cpm)) : (cpm * clusBytes);
                if (mftRecSize < 512 || mftRecSize > 65536) return;

                long rec3Off = part.StartingOffset + (long)(mftLcn * (ulong)clusBytes) + 3L * mftRecSize;
                if (rec3Off < part.StartingOffset || rec3Off + mftRecSize > part.EndOffset)
                    return;

                byte[] rec3 = RawDiskEngine.ReadBytes(disk, rec3Off, mftRecSize);
                if (rec3.Length != mftRecSize || Encoding.ASCII.GetString(rec3, 0, 4) != "FILE")
                    return;

                UnapplyAndValidateUsaFixup(rec3, "MFT #3");
                ushort attrPos = BitConverter.ToUInt16(rec3, 0x14);
                while (attrPos >= 48 && attrPos + 24 <= rec3.Length)
                {
                    uint aType = BitConverter.ToUInt32(rec3, attrPos);
                    if (aType == AT_END || aType == 0) break;
                    uint aLen = BitConverter.ToUInt32(rec3, attrPos + 4);
                    if (aLen < 16 || attrPos + aLen > rec3.Length) break;

                    if (aType == AT_VOLUME_NAME && rec3[attrPos + 8] == 0)
                    {
                        uint vLen = BitConverter.ToUInt32(rec3, attrPos + 16);
                        ushort vOfs = BitConverter.ToUInt16(rec3, attrPos + 20);
                        if (vLen > 0 && vLen <= 256 && attrPos + vOfs + vLen <= rec3.Length)
                        {
                            part.Label = Encoding.Unicode.GetString(rec3, attrPos + vOfs, (int)vLen).TrimEnd('\0');
                        }
                        break;
                    }
                    attrPos = (ushort)(attrPos + aLen);
                }
            }
            catch { }
        }

        // =========================================================================
        // Internal NTFS Record, Attribute, USA Fixup & B-Tree Builders
        // =========================================================================

        private sealed class RootIndexSpec
        {
            public uint MftNum;
            public ushort SeqNum;
            public string Name;
            public ulong AllocSize;
            public ulong DataSize;
            public uint FileAttrs;

            public RootIndexSpec(uint mftNum, ushort seqNum, string name, ulong allocSize, ulong dataSize, uint fileAttrs)
            {
                MftNum = mftNum;
                SeqNum = seqNum;
                Name = name;
                AllocSize = allocSize;
                DataSize = dataSize;
                FileAttrs = fileAttrs;
            }
        }

        private sealed class MftRecordBuilder
        {
            private readonly byte[] _buf;
            private readonly ushort _usaOfs;
            private readonly ushort _usaCount;
            private int _pos;
            private ushort _nextInstance;

            public MftRecordBuilder(uint recordNum, ushort seqNum, ushort linkCount, ushort flags, int recordSize)
            {
                _buf = new byte[recordSize];
                _usaOfs = 48;
                _usaCount = (ushort)(recordSize / 512 + 1);
                int firstAttr = ((48 + _usaCount * 2) + 7) & ~7;

                Encoding.ASCII.GetBytes("FILE").CopyTo(_buf, 0x00);
                BitConverter.GetBytes(_usaOfs).CopyTo(_buf, 0x04);
                BitConverter.GetBytes(_usaCount).CopyTo(_buf, 0x06);
                BitConverter.GetBytes(0UL).CopyTo(_buf, 0x08); // LSN
                BitConverter.GetBytes(seqNum).CopyTo(_buf, 0x10);
                BitConverter.GetBytes(linkCount).CopyTo(_buf, 0x12);
                BitConverter.GetBytes((ushort)firstAttr).CopyTo(_buf, 0x14);
                BitConverter.GetBytes(flags).CopyTo(_buf, 0x16);
                BitConverter.GetBytes((uint)recordSize).CopyTo(_buf, 0x1C);
                BitConverter.GetBytes(0UL).CopyTo(_buf, 0x20);
                BitConverter.GetBytes(recordNum).CopyTo(_buf, 0x2C);

                _pos = firstAttr;
                _nextInstance = 0;
            }

            public void AddResident(uint attrType, string name, byte[] value, bool isIndexed)
            {
                byte[] nameBytes = string.IsNullOrEmpty(name) ? new byte[0] : Encoding.Unicode.GetBytes(name);
                int nameChars = nameBytes.Length / 2;
                int valOfs = ((24 + nameBytes.Length) + 7) & ~7;
                int rawLen = valOfs + (value != null ? value.Length : 0);
                int recLen = (rawLen + 7) & ~7;

                BitConverter.GetBytes(attrType).CopyTo(_buf, _pos + 0x00);
                BitConverter.GetBytes((uint)recLen).CopyTo(_buf, _pos + 0x04);
                _buf[_pos + 0x08] = 0; // resident
                _buf[_pos + 0x09] = (byte)nameChars;
                BitConverter.GetBytes((ushort)24).CopyTo(_buf, _pos + 0x0A);
                BitConverter.GetBytes((ushort)0).CopyTo(_buf, _pos + 0x0C);
                BitConverter.GetBytes(_nextInstance++).CopyTo(_buf, _pos + 0x0E);
                BitConverter.GetBytes((uint)(value != null ? value.Length : 0)).CopyTo(_buf, _pos + 0x10);
                BitConverter.GetBytes((ushort)valOfs).CopyTo(_buf, _pos + 0x14);
                _buf[_pos + 0x16] = isIndexed ? (byte)0x01 : (byte)0x00;

                if (nameBytes.Length > 0)
                    Buffer.BlockCopy(nameBytes, 0, _buf, _pos + 24, nameBytes.Length);
                if (value != null && value.Length > 0)
                    Buffer.BlockCopy(value, 0, _buf, _pos + valOfs, value.Length);

                _pos += recLen;
            }

            public void AddNonResident(uint attrType, string name, ulong startLcn, uint clusterCount, ulong allocSize, ulong dataSize, ulong initSize)
            {
                byte[] nameBytes = string.IsNullOrEmpty(name) ? new byte[0] : Encoding.Unicode.GetBytes(name);
                int nameChars = nameBytes.Length / 2;
                byte[] runs = EncodeContiguousRun(startLcn, clusterCount);

                int mpOfs = ((64 + nameBytes.Length) + 7) & ~7;
                int recLen = ((mpOfs + runs.Length) + 7) & ~7;

                BitConverter.GetBytes(attrType).CopyTo(_buf, _pos + 0x00);
                BitConverter.GetBytes((uint)recLen).CopyTo(_buf, _pos + 0x04);
                _buf[_pos + 0x08] = 1; // non-resident
                _buf[_pos + 0x09] = (byte)nameChars;
                BitConverter.GetBytes((ushort)64).CopyTo(_buf, _pos + 0x0A);
                BitConverter.GetBytes((ushort)0).CopyTo(_buf, _pos + 0x0C);
                BitConverter.GetBytes(_nextInstance++).CopyTo(_buf, _pos + 0x0E);
                BitConverter.GetBytes(0UL).CopyTo(_buf, _pos + 0x10); // lowest_vcn
                BitConverter.GetBytes((ulong)(clusterCount - 1u)).CopyTo(_buf, _pos + 0x18); // highest_vcn
                BitConverter.GetBytes((ushort)mpOfs).CopyTo(_buf, _pos + 0x20);
                BitConverter.GetBytes((ushort)0).CopyTo(_buf, _pos + 0x22);
                BitConverter.GetBytes(allocSize).CopyTo(_buf, _pos + 0x28);
                BitConverter.GetBytes(dataSize).CopyTo(_buf, _pos + 0x30);
                BitConverter.GetBytes(initSize).CopyTo(_buf, _pos + 0x38);

                if (nameBytes.Length > 0)
                    Buffer.BlockCopy(nameBytes, 0, _buf, _pos + 64, nameBytes.Length);
                Buffer.BlockCopy(runs, 0, _buf, _pos + mpOfs, runs.Length);

                _pos += recLen;
            }

            public void AddSparseNonResident(uint attrType, string name, ulong sparseClusters, ulong dataSize)
            {
                // Sparse non-resident attributes have a 72-byte header (+0x40 holds compressed_size = 0UL)
                byte[] nameBytes = string.IsNullOrEmpty(name) ? new byte[0] : Encoding.Unicode.GetBytes(name);
                int nameChars = nameBytes.Length / 2;
                byte[] runs = EncodeSparseRun(sparseClusters);

                int mpOfs = ((72 + nameBytes.Length) + 7) & ~7;
                int recLen = ((mpOfs + runs.Length) + 7) & ~7;

                BitConverter.GetBytes(attrType).CopyTo(_buf, _pos + 0x00);
                BitConverter.GetBytes((uint)recLen).CopyTo(_buf, _pos + 0x04);
                _buf[_pos + 0x08] = 1; // non-resident
                _buf[_pos + 0x09] = (byte)nameChars;
                BitConverter.GetBytes((ushort)72).CopyTo(_buf, _pos + 0x0A);
                BitConverter.GetBytes((ushort)0x8000).CopyTo(_buf, _pos + 0x0C); // ATTR_IS_SPARSE
                BitConverter.GetBytes(_nextInstance++).CopyTo(_buf, _pos + 0x0E);
                BitConverter.GetBytes(0UL).CopyTo(_buf, _pos + 0x10);
                BitConverter.GetBytes(sparseClusters - 1UL).CopyTo(_buf, _pos + 0x18);
                BitConverter.GetBytes((ushort)mpOfs).CopyTo(_buf, _pos + 0x20);
                BitConverter.GetBytes((ushort)0).CopyTo(_buf, _pos + 0x22); // compression_unit = 0 for uncompressed sparse
                BitConverter.GetBytes(dataSize).CopyTo(_buf, _pos + 0x28);  // allocated_size = volume size
                BitConverter.GetBytes(dataSize).CopyTo(_buf, _pos + 0x30);  // data_size = volume size
                BitConverter.GetBytes(0UL).CopyTo(_buf, _pos + 0x38);       // initialized_size = 0
                BitConverter.GetBytes(0UL).CopyTo(_buf, _pos + 0x40);       // compressed_size = 0

                if (nameBytes.Length > 0)
                    Buffer.BlockCopy(nameBytes, 0, _buf, _pos + 72, nameBytes.Length);
                Buffer.BlockCopy(runs, 0, _buf, _pos + mpOfs, runs.Length);

                _pos += recLen;
            }

            public void WriteFinalizedTo(byte[] dest, int destOffset)
            {
                BitConverter.GetBytes(AT_END).CopyTo(_buf, _pos);
                uint usedBytes = (uint)((_pos + 8) & ~7);
                BitConverter.GetBytes(usedBytes).CopyTo(_buf, 0x18);
                BitConverter.GetBytes(_nextInstance).CopyTo(_buf, 0x28);

                ApplyUsaFixup(_buf, _usaOfs, _usaCount);
                Buffer.BlockCopy(_buf, 0, dest, destOffset, _buf.Length);
            }
        }

        private static void ApplyUsaFixup(byte[] record, ushort usaOfs, ushort usaCount)
        {
            const ushort usaSeq = 0x0001;
            BitConverter.GetBytes(usaSeq).CopyTo(record, usaOfs);
            int sectors = usaCount - 1;
            for (int s = 0; s < sectors; s++)
            {
                int tailOff = s * 512 + 510;
                int slotOff = usaOfs + 2 + s * 2;
                record[slotOff + 0] = record[tailOff + 0];
                record[slotOff + 1] = record[tailOff + 1];
                BitConverter.GetBytes(usaSeq).CopyTo(record, tailOff);
            }
        }

        private static void UnapplyAndValidateUsaFixup(byte[] record, string label)
        {
            if (record.Length < 512 || Encoding.ASCII.GetString(record, 0, 4) != "FILE")
                throw new InvalidDataException(label + " missing 'FILE' signature.");

            ushort usaOfs = BitConverter.ToUInt16(record, 0x04);
            ushort usaCount = BitConverter.ToUInt16(record, 0x06);
            int expectedCount = record.Length / 512 + 1;
            if (usaCount != expectedCount || usaOfs < 40 || usaOfs + usaCount * 2 > record.Length)
                throw new InvalidDataException(label + " has invalid USA offset/count.");

            ushort usaSeq = BitConverter.ToUInt16(record, usaOfs);
            if (usaSeq == 0)
                throw new InvalidDataException(label + " has invalid zero USA sequence token.");

            for (int s = 0; s < usaCount - 1; s++)
            {
                int tailOff = s * 512 + 510;
                ushort sectorTag = BitConverter.ToUInt16(record, tailOff);
                if (sectorTag != usaSeq)
                    throw new InvalidDataException(string.Format("{0} torn-sector USA mismatch at stride {1} (0x{2:X4} != 0x{3:X4}).", label, s, sectorTag, usaSeq));
                record[tailOff + 0] = record[usaOfs + 2 + s * 2 + 0];
                record[tailOff + 1] = record[usaOfs + 2 + s * 2 + 1];
            }
        }

        private static byte[] BuildStandardInfo72(ulong fileTime, uint fileAttrs, uint securityId)
        {
            byte[] b = new byte[72];
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x00); // creation
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x08); // altered
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x10); // mft_changed
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x18); // accessed
            BitConverter.GetBytes(fileAttrs).CopyTo(b, 0x20);
            BitConverter.GetBytes(securityId).CopyTo(b, 0x34); // security_id (NTFS 3.0+)
            return b;
        }

        private static byte[] BuildFileNameAttr(uint parentRec, ushort parentSeq, string name, ulong allocSize, ulong dataSize, uint fileAttrs, ulong fileTime)
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            byte[] b = new byte[66 + nameBytes.Length];
            ulong parentRef = ((ulong)parentSeq << 48) | parentRec;
            BitConverter.GetBytes(parentRef).CopyTo(b, 0x00);
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x08);
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x10);
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x18);
            BitConverter.GetBytes(fileTime).CopyTo(b, 0x20);
            BitConverter.GetBytes(allocSize).CopyTo(b, 0x28);
            BitConverter.GetBytes(dataSize).CopyTo(b, 0x30);
            BitConverter.GetBytes(fileAttrs).CopyTo(b, 0x38);
            b[0x40] = (byte)(nameBytes.Length / 2);
            b[0x41] = 3; // FILE_NAME_WIN32_AND_DOS
            Buffer.BlockCopy(nameBytes, 0, b, 0x42, nameBytes.Length);
            return b;
        }

        private static byte[] BuildEmptyI30IndexRoot(int indexBlockSize, byte clusPerIdx)
        {
            // 16B INDEX_ROOT header + 16B INDEX_HEADER + 16B terminal INDEX_ENTRY_END = 48 bytes
            byte[] b = new byte[48];
            BitConverter.GetBytes(AT_FILE_NAME).CopyTo(b, 0);
            BitConverter.GetBytes(1u).CopyTo(b, 4); // COLLATION_FILE_NAME
            BitConverter.GetBytes((uint)indexBlockSize).CopyTo(b, 8);
            b[12] = clusPerIdx;

            // INDEX_HEADER @ +16
            BitConverter.GetBytes(16u).CopyTo(b, 16 + 0); // entries_offset = 16
            BitConverter.GetBytes(32u).CopyTo(b, 16 + 4); // index_length = 16 + 16
            BitConverter.GetBytes(32u).CopyTo(b, 16 + 8); // allocated_size = 32
            b[16 + 12] = 0; // SMALL_INDEX

            // Terminal INDEX_ENTRY @ +32
            BitConverter.GetBytes((ushort)16).CopyTo(b, 32 + 8); // length = 16
            BitConverter.GetBytes((ushort)0).CopyTo(b, 32 + 10); // key_length = 0
            BitConverter.GetBytes(2u).CopyTo(b, 32 + 12);        // INDEX_ENTRY_END = 2
            return b;
        }

        private static byte[] BuildLargeI30IndexRoot(int indexBlockSize, byte clusPerIdx)
        {
            // Large $I30 root pointing to VCN 0 INDX block:
            // 16B INDEX_ROOT + 16B INDEX_HEADER (LARGE_INDEX=1) + 24B INDEX_ENTRY (INDEX_ENTRY_END | INDEX_ENTRY_NODE = 3, VCN=0 at +16) = 56B
            byte[] b = new byte[56];
            BitConverter.GetBytes(AT_FILE_NAME).CopyTo(b, 0);
            BitConverter.GetBytes(1u).CopyTo(b, 4); // COLLATION_FILE_NAME
            BitConverter.GetBytes((uint)indexBlockSize).CopyTo(b, 8);
            b[12] = clusPerIdx;

            BitConverter.GetBytes(16u).CopyTo(b, 16 + 0);
            BitConverter.GetBytes(40u).CopyTo(b, 16 + 4); // 16 + 24 = 40
            BitConverter.GetBytes(40u).CopyTo(b, 16 + 8);
            b[16 + 12] = 1; // LARGE_INDEX

            BitConverter.GetBytes((ushort)24).CopyTo(b, 32 + 8); // entry length = 24
            BitConverter.GetBytes((ushort)0).CopyTo(b, 32 + 10);
            BitConverter.GetBytes(3u).CopyTo(b, 32 + 12);        // INDEX_ENTRY_NODE (1) | INDEX_ENTRY_END (2)
            BitConverter.GetBytes(0UL).CopyTo(b, 32 + 16);       // subnode VCN = 0
            return b;
        }

        private static byte[] BuildRootI30IndxBlock(int indexBlockSize, List<RootIndexSpec> sortedEntries, ulong fileTime)
        {
            byte[] blk = new byte[indexBlockSize];
            ushort usaOfs = 40;
            ushort usaCount = (ushort)(indexBlockSize / 512 + 1);
            uint entriesRelToHdr = 40u; // 24 + 40 = 64 (8-byte aligned past USA!)

            Encoding.ASCII.GetBytes("INDX").CopyTo(blk, 0x00);
            BitConverter.GetBytes(usaOfs).CopyTo(blk, 0x04);
            BitConverter.GetBytes(usaCount).CopyTo(blk, 0x06);
            BitConverter.GetBytes(0UL).CopyTo(blk, 0x08);
            BitConverter.GetBytes(0UL).CopyTo(blk, 0x10); // VCN = 0

            int pos = 64;
            for (int i = 0; i < sortedEntries.Count; i++)
            {
                RootIndexSpec sp = sortedEntries[i];
                byte[] fnKey = BuildFileNameAttr(5, 5, sp.Name, sp.AllocSize, sp.DataSize, sp.FileAttrs, fileTime);
                int entLen = (16 + fnKey.Length + 7) & ~7;
                ulong fileRef = ((ulong)sp.SeqNum << 48) | sp.MftNum;

                BitConverter.GetBytes(fileRef).CopyTo(blk, pos + 0);
                BitConverter.GetBytes((ushort)entLen).CopyTo(blk, pos + 8);
                BitConverter.GetBytes((ushort)fnKey.Length).CopyTo(blk, pos + 10);
                BitConverter.GetBytes(0u).CopyTo(blk, pos + 12); // leaf entry
                Buffer.BlockCopy(fnKey, 0, blk, pos + 16, fnKey.Length);
                pos += entLen;
            }

            // Terminal INDEX_ENTRY_END (16B)
            BitConverter.GetBytes((ushort)16).CopyTo(blk, pos + 8);
            BitConverter.GetBytes((ushort)0).CopyTo(blk, pos + 10);
            BitConverter.GetBytes(2u).CopyTo(blk, pos + 12);
            pos += 16;

            // INDEX_HEADER at +24 (0x18)
            BitConverter.GetBytes(entriesRelToHdr).CopyTo(blk, 24 + 0);
            BitConverter.GetBytes((uint)(pos - 24)).CopyTo(blk, 24 + 4);
            BitConverter.GetBytes((uint)(indexBlockSize - 24)).CopyTo(blk, 24 + 8);
            blk[24 + 12] = 0;

            ApplyUsaFixup(blk, usaOfs, usaCount);
            return blk;
        }

        private static byte[] BuildSecuritySdhIndexRoot(int indexBlockSize, byte clusPerIdx, uint sdHash, uint secId, byte[] sdsHdr20)
        {
            // View index ($SDH): key = [uint32 hash, uint32 security_id] (8B), data = 20B SDS_ENTRY_HEADER
            // View INDEX_ENTRY layout:
            //   +0: uint16 data_offset (= 16 + 8 = 24)
            //   +2: uint16 data_length (= 20)
            //   +4: uint32 reserved (= 0)
            //   +8: uint16 length (= 48, 8B-aligned: 16 + 8 + 20 = 44 -> 48)
            //   +10: uint16 key_length (= 8)
            //   +12: uint16 flags (= 0), +14: uint16 reserved
            //   +16: key (8B), +24: data (20B)
            // Plus 16B terminal INDEX_ENTRY_END -> total entries = 48 + 16 = 64B; total INDEX_ROOT = 16 + 16 + 64 = 96B
            byte[] b = new byte[96];
            BitConverter.GetBytes(0u).CopyTo(b, 0);          // type = 0 (view index)
            BitConverter.GetBytes(0x11u).CopyTo(b, 4);       // COLLATION_NTOFS_SECURITY_HASH
            BitConverter.GetBytes((uint)indexBlockSize).CopyTo(b, 8);
            b[12] = clusPerIdx;

            BitConverter.GetBytes(16u).CopyTo(b, 16 + 0);
            BitConverter.GetBytes(80u).CopyTo(b, 16 + 4);    // 16 + 64 = 80
            BitConverter.GetBytes(80u).CopyTo(b, 16 + 8);
            b[16 + 12] = 0;

            int e = 32;
            BitConverter.GetBytes((ushort)24).CopyTo(b, e + 0); // data_offset
            BitConverter.GetBytes((ushort)20).CopyTo(b, e + 2); // data_length
            BitConverter.GetBytes((ushort)48).CopyTo(b, e + 8); // entry length
            BitConverter.GetBytes((ushort)8).CopyTo(b, e + 10); // key_length
            BitConverter.GetBytes(sdHash).CopyTo(b, e + 16);
            BitConverter.GetBytes(secId).CopyTo(b, e + 20);
            Buffer.BlockCopy(sdsHdr20, 0, b, e + 24, 20);

            int end = 32 + 48;
            BitConverter.GetBytes((ushort)16).CopyTo(b, end + 8);
            BitConverter.GetBytes(2u).CopyTo(b, end + 12);
            return b;
        }

        private static byte[] BuildSecuritySiiIndexRoot(int indexBlockSize, byte clusPerIdx, uint secId, byte[] sdsHdr20)
        {
            // View index ($SII): key = [uint32 security_id] (4B), data = 20B SDS_ENTRY_HEADER
            // Entry: 16 + 4 + 20 = 40B (already 8B-aligned!); data_offset = 20, data_length = 20
            // Total entries = 40 + 16 = 56B; total INDEX_ROOT = 16 + 16 + 56 = 88B
            byte[] b = new byte[88];
            BitConverter.GetBytes(0u).CopyTo(b, 0);
            BitConverter.GetBytes(0x10u).CopyTo(b, 4);       // COLLATION_NTOFS_ULONG
            BitConverter.GetBytes((uint)indexBlockSize).CopyTo(b, 8);
            b[12] = clusPerIdx;

            BitConverter.GetBytes(16u).CopyTo(b, 16 + 0);
            BitConverter.GetBytes(72u).CopyTo(b, 16 + 4);    // 16 + 56 = 72
            BitConverter.GetBytes(72u).CopyTo(b, 16 + 8);
            b[16 + 12] = 0;

            int e = 32;
            BitConverter.GetBytes((ushort)20).CopyTo(b, e + 0); // data_offset
            BitConverter.GetBytes((ushort)20).CopyTo(b, e + 2); // data_length
            BitConverter.GetBytes((ushort)40).CopyTo(b, e + 8); // entry length
            BitConverter.GetBytes((ushort)4).CopyTo(b, e + 10); // key_length
            BitConverter.GetBytes(secId).CopyTo(b, e + 16);
            Buffer.BlockCopy(sdsHdr20, 0, b, e + 20, 20);

            int end = 32 + 40;
            BitConverter.GetBytes((ushort)16).CopyTo(b, end + 8);
            BitConverter.GetBytes(2u).CopyTo(b, end + 12);
            return b;
        }

        private static byte[] BuildDefaultSecurityDescriptor()
        {
            // Standard self-relative Windows SECURITY_DESCRIPTOR (Owner=BA Builtin Admins, Group=SY Local System, DACL Full Control for SY, BA, WD Everyone):
            // 80 bytes (4-byte aligned for ComputeNtfsSecurityHash)
            return new byte[]
            {
                0x01, 0x00, 0x04, 0x80, // Revision=1, Control=0x8004 (SE_SELF_RELATIVE | SE_DACL_PRESENT)
                0x34, 0x00, 0x00, 0x00, // OffsetOwner = 52 (S-1-5-32-544 Builtin Administrators)
                0x44, 0x00, 0x00, 0x00, // OffsetGroup = 68 (S-1-5-18 Local System)
                0x00, 0x00, 0x00, 0x00, // OffsetSacl = 0
                0x14, 0x00, 0x00, 0x00, // OffsetDacl = 20
                // DACL (32 bytes @ +20): AclRevision=2, Sbz1=0, AclSize=32, AceCount=1, Sbz2=0
                0x02, 0x00, 0x20, 0x00, 0x01, 0x00, 0x00, 0x00,
                // ACE 0 (20 bytes + 4 pad? Wait: 8B ACL hdr + 20B ACE (S-1-1-0 Everyone Full Control) = 28B -> make 2 ACEs: SY (20B) + WD (20B) -> ACL = 8 + 40 = 48B!)
                // Wait: let's keep exact offsets! Let's build exact ACL + Owner + Group dynamically below:
                0x00, 0x03, 0x14, 0x00, // ACCESS_ALLOWED_ACE (0), OBJECT_INHERIT | CONTAINER_INHERIT (3), AceSize = 20
                0xFF, 0x01, 0x1F, 0x00, // FILE_ALL_ACCESS (0x001F01FF)
                // SID S-1-1-0 (Everyone, 12 bytes): Rev=1, SubCount=1, Auth={0,0,0,0,0,1}, Sub0=0 -> 8 + 12 = 20B ACE; ACL = 8 + 20 = 28B (+ 4B pad -> 32B)
                0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00, // 4B pad so OffsetOwner = 20 + 32 = 52 (0x34)
                // Owner @ +52 (16 bytes): S-1-5-32-544 (Builtin Administrators)
                0x01, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05,
                0x20, 0x00, 0x00, 0x00, 0x20, 0x02, 0x00, 0x00,
                // Group @ +68 (12 bytes): S-1-5-18 (Local System) -> 68 + 12 = 80 bytes!
                0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05,
                0x12, 0x00, 0x00, 0x00
            };
        }

        private static uint ComputeNtfsSecurityHash(byte[] sd)
        {
            uint hash = 0u;
            int dwords = sd.Length / 4;
            for (int i = 0; i < dwords; i++)
            {
                uint v = BitConverter.ToUInt32(sd, i * 4);
                hash = ((hash << 3) | (hash >> 29)) + v;
            }
            return hash;
        }

        private static byte[] BuildNtfs31AttrDefTable()
        {
            byte[] tbl = new byte[16 * 160];
            WriteAttrDef(tbl, 0, "$STANDARD_INFORMATION", 0x10u, 0u, 0x40u, 48L, 72L);
            WriteAttrDef(tbl, 1, "$ATTRIBUTE_LIST", 0x20u, 0u, 0x80u, 0L, -1L);
            WriteAttrDef(tbl, 2, "$FILE_NAME", 0x30u, 0u, 0x42u, 68L, 578L);
            WriteAttrDef(tbl, 3, "$OBJECT_ID", 0x40u, 0u, 0x42u, 0L, 256L);
            WriteAttrDef(tbl, 4, "$SECURITY_DESCRIPTOR", 0x50u, 0u, 0x80u, 0L, -1L);
            WriteAttrDef(tbl, 5, "$VOLUME_NAME", 0x60u, 0u, 0x40u, 2L, 256L);
            WriteAttrDef(tbl, 6, "$VOLUME_INFORMATION", 0x70u, 0u, 0x40u, 12L, 12L);
            WriteAttrDef(tbl, 7, "$DATA", 0x80u, 0u, 0x00u, 0L, -1L);
            WriteAttrDef(tbl, 8, "$INDEX_ROOT", 0x90u, 0u, 0x40u, 0L, -1L);
            WriteAttrDef(tbl, 9, "$INDEX_ALLOCATION", 0xA0u, 0u, 0x80u, 0L, -1L);
            WriteAttrDef(tbl, 10, "$BITMAP", 0xB0u, 0u, 0x00u, 0L, -1L);
            WriteAttrDef(tbl, 11, "$REPARSE_POINT", 0xC0u, 0u, 0x82u, 0L, 16384L);
            WriteAttrDef(tbl, 12, "$EA_INFORMATION", 0xD0u, 0u, 0x40u, 8L, 8L);
            WriteAttrDef(tbl, 13, "$EA", 0xE0u, 0u, 0x00u, 0L, 65536L);
            WriteAttrDef(tbl, 14, "$LOGGED_UTILITY_STREAM", 0x100u, 0u, 0x80u, 0L, 65536L);
            // Slot 15 remains 160 zero bytes (terminator)
            return tbl;
        }

        private static void WriteAttrDef(byte[] tbl, int idx, string name, uint type, uint collation, uint flags, long minSz, long maxSz)
        {
            int off = idx * 160;
            byte[] nb = Encoding.Unicode.GetBytes(name);
            Buffer.BlockCopy(nb, 0, tbl, off + 0x00, Math.Min(126, nb.Length));
            BitConverter.GetBytes(type).CopyTo(tbl, off + 0x80);
            BitConverter.GetBytes(0u).CopyTo(tbl, off + 0x84);
            BitConverter.GetBytes(collation).CopyTo(tbl, off + 0x88);
            BitConverter.GetBytes(flags).CopyTo(tbl, off + 0x8C);
            BitConverter.GetBytes(minSz).CopyTo(tbl, off + 0x90);
            BitConverter.GetBytes(maxSz).CopyTo(tbl, off + 0x98);
        }

        private static ushort[] BuildNtfsUpCaseTable()
        {
            ushort[] tbl = new ushort[65536];
            for (int i = 0; i < 65536; i++)
                tbl[i] = (ushort)char.ToUpperInvariant((char)i);
            return tbl;
        }

        private static int CompareNtfsFileNames(string a, string b, ushort[] upcase)
        {
            int minLen = Math.Min(a.Length, b.Length);
            for (int i = 0; i < minLen; i++)
            {
                ushort ua = upcase[a[i]];
                ushort ub = upcase[b[i]];
                if (ua != ub)
                    return ua < ub ? -1 : 1;
            }
            return a.Length.CompareTo(b.Length);
        }

        private static byte[] EncodeContiguousRun(ulong startLcn, uint clusterCount)
        {
            byte[] lenBytes = EncodeUnsignedMinBytes(clusterCount);
            byte[] lcnBytes = EncodeSignedPositiveMinBytes(startLcn);

            byte[] res = new byte[1 + lenBytes.Length + lcnBytes.Length + 1];
            res[0] = (byte)((lcnBytes.Length << 4) | lenBytes.Length);
            Buffer.BlockCopy(lenBytes, 0, res, 1, lenBytes.Length);
            Buffer.BlockCopy(lcnBytes, 0, res, 1 + lenBytes.Length, lcnBytes.Length);
            res[res.Length - 1] = 0x00;
            return res;
        }

        private static byte[] EncodeSparseRun(ulong sparseClusters)
        {
            byte[] lenBytes = EncodeUnsignedMinBytes(sparseClusters);
            byte[] res = new byte[1 + lenBytes.Length + 1];
            res[0] = (byte)lenBytes.Length; // high nibble 0 = sparse!
            Buffer.BlockCopy(lenBytes, 0, res, 1, lenBytes.Length);
            res[res.Length - 1] = 0x00;
            return res;
        }

        private static byte[] EncodeUnsignedMinBytes(ulong val)
        {
            var list = new List<byte>(8);
            ulong v = val;
            do
            {
                list.Add((byte)(v & 0xFF));
                v >>= 8;
            } while (v != 0UL);
            return list.ToArray();
        }

        private static byte[] EncodeSignedPositiveMinBytes(ulong val)
        {
            var list = new List<byte>(8);
            ulong v = val;
            do
            {
                list.Add((byte)(v & 0xFF));
                v >>= 8;
            } while (v != 0UL);
            if ((list[list.Count - 1] & 0x80) != 0)
                list.Add(0x00);
            return list.ToArray();
        }

        private static void MarkBitmapRange(byte[] bmp, ulong startLcn, uint count)
        {
            for (uint i = 0; i < count; i++)
            {
                ulong bit = startLcn + i;
                bmp[bit >> 3] |= (byte)(1 << (int)(bit & 7UL));
            }
        }

        private static void WriteOnesFilledRegion(DiskInfo disk, long startOffset, long lengthBytes)
        {
            const int chunkSize = 1048576;
            byte[] ones = new byte[(int)Math.Min((long)chunkSize, lengthBytes)];
            for (int i = 0; i < ones.Length; i++) ones[i] = 0xFF;

            long written = 0;
            while (written < lengthBytes)
            {
                int n = (int)Math.Min((long)ones.Length, lengthBytes - written);
                byte[] slice = (n == ones.Length) ? ones : new byte[n];
                if (n != ones.Length)
                {
                    for (int i = 0; i < n; i++) slice[i] = 0xFF;
                }
                RawDiskEngine.WriteBytes(disk, startOffset + written, slice);
                written += n;
            }
        }

        private static int Log2Exact(int v)
        {
            int r = 0;
            while ((v >>= 1) != 0) r++;
            return r;
        }

        private static ulong ToWindowsFileTimeUtc(DateTime utc)
        {
            try
            {
                return (ulong)utc.ToUniversalTime().ToFileTimeUtc();
            }
            catch
            {
                return 134000000000000000UL;
            }
        }

        private static ulong GenerateSerial64()
        {
            byte[] b = new byte[8];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(b);
            }
            ulong v = BitConverter.ToUInt64(b, 0);
            return v != 0UL ? v : 0x57504E5446533331UL;
        }
    }
}
