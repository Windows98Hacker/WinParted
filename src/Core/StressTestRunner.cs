using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WinParted.Core.Compression;
using WinParted.Interop;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// GParted-class automated stress, spec-compliance, crash-recovery, and elevated OS integration test runner.
    /// Zero synthetic metadata facades; every test exercises
    /// real on-disk partition tables, genuine filesystem structures, cryptographic SHA-256 payload verification,
    /// and simulated power-loss WAL crash recovery strictly inside isolated <c>%TEMP%</c> virtual images.
    /// </summary>
    public static class StressTestRunner
    {
        private const long KiB = 1024L;
        private const long MiB = 1048576L;

        public static bool RunAll(Action<string> log = null)
        {
            Action<string> emit = log ?? delegate(string s) { };
            string workRoot = Path.Combine(Path.GetTempPath(), "WinPartedStress_" + Guid.NewGuid().ToString("N"));
            string walDir = Path.Combine(workRoot, "WalJournals");
            Directory.CreateDirectory(workRoot);
            Directory.CreateDirectory(walDir);

            string prevWalOverride = WalMoveJournal.JournalDirectoryOverride;
            WalMoveJournal.JournalDirectoryOverride = walDir;

            int passed = 0;
            int total = 9;

            try
            {
                emit("=== WinParted Hardened Engine Spec & Crash-Recovery Test Suite ===");

                RunSuite(emit, 1, total, "512n & 4Kn (4096 B) GPT Geometry, Two-Phase Barrier & Backup Recovery",
                    delegate { Suite1_Gpt512nAnd4KnBarrierAndRecovery(workRoot, emit); });
                passed++;

                RunSuite(emit, 2, total, "MBR + Extended (0x0F) + EBR Linked-List Chain & >2 TiB LBA Ceiling Guard",
                    delegate { Suite2_MbrEbrLinkedListAnd2TiBCeiling(workRoot, emit); });
                passed++;

                RunSuite(emit, 3, total, "Fixed VHD ('conectix') Footer Preservation & Dynamic VHD / VHDX Guard",
                    delegate { Suite3_FixedVhdFooterAndDynamicVhdxGuards(workRoot, emit); });
                passed++;

                RunSuite(emit, 4, total, "Spec-Compliant FatResizer (FAT16 & FAT32, Shrink, WAL Move, shiftK>0 Grow)",
                    delegate { Suite4_Fat16AndFat32Resizer(workRoot, emit); });
                passed++;

                RunSuite(emit, 5, total, "Hardened ExFatResizer (512n & 4Kn, Benign 0xA0/0xE0 Entries, Shrink/Move/Grow)",
                    delegate { Suite5_ExFatResizer512nAnd4Kn(workRoot, emit); });
                passed++;

                RunSuite(emit, 6, total, "Multi-Group Ext4 metadata_csum CRC32C, Sparse/Unwritten/Inline RO Explorer & Export Cancel",
                    delegate { Suite6_MultiGroupExt4AndRoExplorer(workRoot, emit); });
                passed++;

                RunSuite(emit, 7, total, "Foreign Decompressors (Zstd, LZFSE, LZVN, LZO1X, Zlib) & Btrfs/XFS/APFS/HFS/ISO9660 RO Mounts",
                    delegate { Suite7_ForeignDecompressorsAndRoParsers(workRoot, emit); });
                passed++;

                RunSuite(emit, 8, total, "Simulated Power-Loss WalMoveJournal Crash Injection (4 Stages x Left/Right) & Roll-Forward",
                    delegate { Suite8_WalMoveCrashInjectionAndRecovery(workRoot, walDir, emit); });
                passed++;

                RunSuite(emit, 9, total, "Queue Safety Guards (Swap Hibernation, Undo Dependency Cascade, Coalescing, Stale Disk Abort)",
                    delegate { Suite9_QueueSafetyInvariants(workRoot, emit); });
                passed++;

                emit(string.Format("=== ALL {0}/{1} HARDENED ENGINE SUITES PASSED ===", passed, total));
                return true;
            }
            catch (Exception ex)
            {
                emit(string.Format("[SUITE FAILURE after {0}/{1} suites]: {2}", passed, total, ex));
                return false;
            }
            finally
            {
                ReadOnlyFileSystemMountEngine.UnmountAll();
                WalMoveJournal.JournalDirectoryOverride = prevWalOverride;
                try { Directory.Delete(workRoot, true); } catch { }
            }
        }

        private static void RunSuite(Action<string> emit, int index, int total, string name, Action body)
        {
            emit(string.Format("[Suite {0}/{1}] Running: {2} ...", index, total, name));
            DateTime t0 = DateTime.UtcNow;
            body();
            double ms = (DateTime.UtcNow - t0).TotalMilliseconds;
            emit(string.Format("[Suite {0}/{1}] PASS ({2:F0} ms): {3}", index, total, ms, name));
        }

        // =========================================================================
        // Suite 1: 512n & 4Kn GPT Dynamic Geometry, Barrier Write & Backup Recovery
        // =========================================================================

        private static void Suite1_Gpt512nAnd4KnBarrierAndRecovery(string root, Action<string> emit)
        {
            string img512 = Path.Combine(root, "s1_gpt_512.img");
            string img4k = Path.Combine(root, "s1_gpt_4kn.img");

            var virtFsOpts = FileSystemCapabilities.GetFormattableFileSystems(true, PartitionTableStyle.GPT);
            var physFsOpts = FileSystemCapabilities.GetFormattableFileSystems(false, PartitionTableStyle.GPT);
            AssertTrue(virtFsOpts.Contains(FileSystemType.NTFS) && virtFsOpts[0] == FileSystemType.NTFS, "Virtual Format-to menu must include NTFS first");
            AssertTrue(physFsOpts.Contains(FileSystemType.NTFS) && physFsOpts[0] == FileSystemType.NTFS, "Physical Format-to menu must include NTFS first");
            AssertTrue(!virtFsOpts.Contains(FileSystemType.MicrosoftReserved) && !physFsOpts.Contains(FileSystemType.MicrosoftReserved), "Format-to menu must not list msftres");

            DiskInfo d512 = RawDiskEngine.CreateBlankVirtualDisk(img512, 32 * MiB, PartitionTableStyle.GPT, 512);
            d512.DiskNumber = 101;
            AssertEqual(32, d512.GetGptEntryArraySectors(), "512n GPT entry array sectors");
            AssertEqual(34L, d512.GptFirstUsableLba, "512n GPT FirstUsableLba");

            DiskInfo d4k = RawDiskEngine.CreateBlankVirtualDisk(img4k, 64 * MiB, PartitionTableStyle.GPT, 4096);
            d4k.DiskNumber = 102;
            AssertEqual(4, d4k.GetGptEntryArraySectors(), "4Kn GPT entry array sectors");
            AssertEqual(6L, d4k.GptFirstUsableLba, "4Kn GPT FirstUsableLba");
            AssertEqual(24576L, d4k.UsableFirstOffset, "4Kn UsableFirstOffset");

            var qm = new OperationQueueManager();
            qm.SetBaselineDisks(null, new[] { d512, d4k });

            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 101,
                StartOffset = 1 * MiB,
                Length = 20 * MiB,
                NewFileSystem = FileSystemType.NTFS,
                NewLabel = "WinData512",
                Summary = "Create 512n NTFS"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 102,
                StartOffset = 1 * MiB,
                Length = 16 * MiB,
                NewFileSystem = FileSystemType.exFAT,
                NewLabel = "EXFAT4KN",
                Summary = "Create 4Kn exFAT"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 102,
                StartOffset = 17 * MiB,
                Length = 24 * MiB,
                NewFileSystem = FileSystemType.Ext4,
                NewLabel = "ext4_4kn",
                Summary = "Create 4Kn Ext4"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 102,
                StartOffset = 41 * MiB,
                Length = 16 * MiB,
                NewFileSystem = FileSystemType.NTFS,
                NewLabel = "WinData4Kn",
                Summary = "Create 4Kn NTFS"
            });
            qm.ApplyAll();

            DiskInfo reloaded512 = RawDiskEngine.LoadVirtualDisk(img512, 101, 512);
            AssertEqual(FileSystemType.NTFS, reloaded512.Partitions[0].FileSystem, "512n NTFS detected");
            AssertEqual("WinData512", reloaded512.Partitions[0].Label, "512n NTFS MFT #3 $Volume label");
            string chkNtfs512;
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded512, reloaded512.Partitions[0], false, null, null, out chkNtfs512), "512n NTFS check: " + chkNtfs512);

            DiskInfo reloaded4k = RawDiskEngine.LoadVirtualDisk(img4k, 102, 4096);
            AssertEqual(4096, reloaded4k.LogicalSectorSize, "Reloaded 4Kn sector size");
            AssertEqual(3, reloaded4k.Partitions.Count, "Reloaded 4Kn partition count");

            string gptReport;
            AssertTrue(RawDiskEngine.VerifyDiskPartitionTableIntegrity(reloaded4k, out gptReport), "4Kn GPT integrity: " + gptReport);

            string chkExfat, chkExt4, chkNtfs4k;
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded4k, reloaded4k.Partitions[0], false, null, null, out chkExfat), "4Kn exFAT check: " + chkExfat);
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded4k, reloaded4k.Partitions[1], false, null, null, out chkExt4), "4Kn Ext4 check: " + chkExt4);
            AssertEqual("WinData4Kn", reloaded4k.Partitions[2].Label, "4Kn NTFS MFT #3 $Volume label");
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded4k, reloaded4k.Partitions[2], false, null, null, out chkNtfs4k), "4Kn NTFS check: " + chkNtfs4k);

            // Corrupt Primary GPT Header at LBA 1 (byte offset 4096 on 4Kn!)
            byte[] badHeader = new byte[4096];
            RawDiskEngine.WriteBytes(reloaded4k, 4096L, badHeader);
            AssertTrue(!RawDiskEngine.VerifyDiskPartitionTableIntegrity(reloaded4k, out gptReport), "Corrupted 4Kn Primary GPT must fail verification");

            // Recover from Backup GPT at Last LBA
            RawDiskEngine.RecoverGptFromBackup(reloaded4k);
            DiskInfo recovered4k = RawDiskEngine.LoadVirtualDisk(img4k, 102, 4096);
            AssertTrue(RawDiskEngine.VerifyDiskPartitionTableIntegrity(recovered4k, out gptReport), "Recovered 4Kn GPT integrity: " + gptReport);
            AssertEqual(3, recovered4k.Partitions.Count, "Recovered 4Kn partition count");
            AssertEqual("EXFAT4KN", recovered4k.Partitions[0].Label, "Recovered 4Kn exFAT label");
            AssertEqual("ext4_4kn", recovered4k.Partitions[1].Label, "Recovered 4Kn Ext4 label");
            AssertEqual("WinData4Kn", recovered4k.Partitions[2].Label, "Recovered 4Kn NTFS label");
        }

        // =========================================================================
        // Suite 2: Full MBR + Extended (0x0F) + EBR Chain & >2 TiB LBA Ceiling
        // =========================================================================

        private static void Suite2_MbrEbrLinkedListAnd2TiBCeiling(string root, Action<string> emit)
        {
            string mbrImg = Path.Combine(root, "s2_mbr_ebr.img");
            DiskInfo mbrDisk = RawDiskEngine.CreateBlankVirtualDisk(mbrImg, 96 * MiB, PartitionTableStyle.MBR, 512);
            mbrDisk.DiskNumber = 103;

            var qm = new OperationQueueManager();
            qm.SetBaselineDisks(null, new[] { mbrDisk });

            // 3 Primary Partitions (#1..#3)
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 103,
                StartOffset = 1 * MiB,
                Length = 8 * MiB,
                NewFileSystem = FileSystemType.FAT16,
                NewLabel = "PRIM1",
                Summary = "Create Primary #1"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 103,
                StartOffset = 9 * MiB,
                Length = 8 * MiB,
                NewFileSystem = FileSystemType.exFAT,
                NewLabel = "PRIM2",
                Summary = "Create Primary #2"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 103,
                StartOffset = 17 * MiB,
                Length = 8 * MiB,
                NewFileSystem = FileSystemType.LinuxSwap,
                NewLabel = "prim3swap",
                Summary = "Create Primary #3"
            });

            // 4 Logical Partitions (#5..#8) inside Extended 0x0F with 1 MiB EBR lead gaps:
            // Logical #5: EBR @ 25 MiB, Data @ [26..36 MiB)
            // Logical #6: EBR @ 36 MiB, Data @ [37..47 MiB)
            // Logical #7: EBR @ 49 MiB, Data @ [50..62 MiB) (leaves [47..49 MiB) unallocated gap!)
            // Logical #8: EBR @ 62 MiB, Data @ [63..75 MiB)
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 103,
                CreateAsLogical = true,
                StartOffset = 26 * MiB,
                Length = 10 * MiB,
                NewFileSystem = FileSystemType.exFAT,
                NewLabel = "LOG5_EXFAT",
                Summary = "Create Logical #5"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 103,
                CreateAsLogical = true,
                StartOffset = 37 * MiB,
                Length = 10 * MiB,
                NewFileSystem = FileSystemType.Ext4,
                NewLabel = "log6_ext4",
                Summary = "Create Logical #6"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 103,
                CreateAsLogical = true,
                StartOffset = 50 * MiB,
                Length = 12 * MiB,
                NewFileSystem = FileSystemType.exFAT,
                NewLabel = "LOG7_EXFAT",
                Summary = "Create Logical #7"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 103,
                CreateAsLogical = true,
                StartOffset = 63 * MiB,
                Length = 12 * MiB,
                NewFileSystem = FileSystemType.FAT16,
                NewLabel = "LOG8_FAT16",
                Summary = "Create Logical #8"
            });
            qm.ApplyAll();

            DiskInfo parsed = RawDiskEngine.LoadVirtualDisk(mbrImg, 103);
            AssertTrue(parsed.HasExtendedContainer, "MBR Extended 0x0F container must exist");
            string mbrReport;
            AssertTrue(RawDiskEngine.VerifyDiskPartitionTableIntegrity(parsed, out mbrReport), "MBR+EBR integrity: " + mbrReport);

            var dataParts = parsed.Partitions.Where(p => !p.IsExtendedContainer).OrderBy(p => p.StartingOffset).ToList();
            AssertEqual(7, dataParts.Count, "3 Primary + 4 Logical partitions");
            var logicals = dataParts.Where(p => p.IsLogical).ToList();
            AssertEqual(4, logicals.Count, "4 Logical partitions");

            // Verify EBR on-disk relative LBA math: Slot 0 relative to current EBR LBA; Slot 1 relative to outer Extended base LBA!
            long extBaseLba = parsed.ExtendedContainerOffset / 512L;
            for (int i = 0; i < logicals.Count; i++)
            {
                PartitionEntry lp = logicals[i];
                AssertEqual(lp.StartingOffset - 1 * MiB, lp.EbrHeaderOffset, "1 MiB EBR lead gap on logical #" + (5 + i));
                byte[] ebrSec = RawDiskEngine.ReadBytes(parsed, lp.EbrHeaderOffset, 512);
                AssertTrue(ebrSec[510] == 0x55 && ebrSec[511] == 0xAA, "EBR 0x55AA signature");

                uint slot0RelLba = BitConverter.ToUInt32(ebrSec, 446 + 8);
                uint slot0Sectors = BitConverter.ToUInt32(ebrSec, 446 + 12);
                AssertEqual((uint)((lp.StartingOffset - lp.EbrHeaderOffset) / 512L), slot0RelLba, "EBR Slot 0 relative start LBA");
                AssertEqual((uint)(lp.PartitionLength / 512L), slot0Sectors, "EBR Slot 0 sector count");

                uint slot1RelExt = BitConverter.ToUInt32(ebrSec, 462 + 8);
                if (i < logicals.Count - 1)
                {
                    long nextEbrLba = logicals[i + 1].EbrHeaderOffset / 512L;
                    AssertEqual((uint)(nextEbrLba - extBaseLba), slot1RelExt, "EBR Slot 1 relative to outer 0x0F base LBA");
                }
                else
                {
                    AssertEqual(0u, slot1RelExt, "Terminal EBR Slot 1 must be zeroed");
                }
            }

            // Populate a file in Logical #7, then delete middle Logical #6 and move Logical #7 left by 4 MiB ([50..62 MiB) -> [46..58 MiB))
            PartitionEntry log7 = logicals[2];
            byte[] log7Payload = MakeDeterministicBytes(48 * 1024, 0x77);
            string log7Sha = ComputeSha256Hex(log7Payload);
            using (var vio = new ExFatResizer.VirtualFileIo(mbrImg))
            {
                PopulateExFatTestFiles(vio, log7.StartingOffset, log7.PartitionLength,
                    new[] { new TestFileSpec("MOVEME.DAT", log7Payload, false, false) }, false, false);
                ExFatResizer.VerifyExFatVolumeIntegrity(vio, log7.StartingOffset, log7.PartitionLength);
            }

            qm.SetBaselineDisks(null, new[] { parsed });
            PartitionEntry log6 = logicals[1];
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.DeletePartition,
                TargetDiskNumber = 103,
                TargetPartitionInstanceId = log6.PartitionInstanceId,
                OriginalStartOffset = log6.StartingOffset,
                OriginalLength = log6.PartitionLength,
                Summary = "Delete middle Logical #6"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.ResizeMovePartition,
                TargetDiskNumber = 103,
                TargetPartitionInstanceId = log7.PartitionInstanceId,
                OriginalStartOffset = log7.StartingOffset,
                OriginalLength = log7.PartitionLength,
                StartOffset = 46 * MiB,
                Length = log7.PartitionLength,
                Summary = "Move Logical #7 left into freed EBR space"
            });
            qm.ApplyAll();

            DiskInfo afterChainEdit = RawDiskEngine.LoadVirtualDisk(mbrImg, 103);
            AssertTrue(RawDiskEngine.VerifyDiskPartitionTableIntegrity(afterChainEdit, out mbrReport), "Post-edit MBR+EBR integrity: " + mbrReport);
            var remLogicals = afterChainEdit.Partitions.Where(p => p.IsLogical && !p.IsExtendedContainer).OrderBy(p => p.StartingOffset).ToList();
            AssertEqual(3, remLogicals.Count, "3 Logical partitions after deleting middle EBR link");
            AssertEqual(46 * MiB, remLogicals[1].StartingOffset, "Moved Logical partition new start");

            using (var vio = new ExFatResizer.VirtualFileIo(mbrImg))
            {
                ExFatResizer.VerifyExFatVolumeIntegrity(vio, remLogicals[1].StartingOffset, remLogicals[1].PartitionLength);
                byte[] readBack = ReadExFatTestFile(vio, remLogicals[1].StartingOffset, remLogicals[1].PartitionLength, "MOVEME.DAT");
                AssertEqual(log7Sha, ComputeSha256Hex(readBack), "Moved Logical exFAT file SHA-256");
            }

            // Test >2 TiB (32-bit LBA ceiling 0xFFFFFFFF) rejection
            var hugeMbr = new DiskInfo
            {
                DiskNumber = 199,
                PartitionStyle = PartitionTableStyle.MBR,
                LogicalSectorSize = 512,
                TotalSizeBytes = 3L * 1099511627776L // 3 TiB
            };
            hugeMbr.Partitions.Add(new PartitionEntry
            {
                PartitionNumber = 1,
                StartingOffset = 2L * 1099511627776L - 16 * MiB,
                PartitionLength = 64 * MiB,
                FileSystem = FileSystemType.exFAT
            });
            AssertThrows<InvalidOperationException>(delegate { MbrEbrCodec.ValidateMbrBounds(hugeMbr); }, ">2 TiB MBR LBA ceiling guard");
        }

        // =========================================================================
        // Suite 3: Fixed VHD Footer Preservation & Dynamic VHD / VHDX Blocking
        // =========================================================================

        private static void Suite3_FixedVhdFooterAndDynamicVhdxGuards(string root, Action<string> emit)
        {
            string fixedVhd = Path.Combine(root, "s3_fixed.vhd");
            DiskInfo vhdDisk = RawDiskEngine.CreateBlankVirtualDisk(fixedVhd, 32 * MiB, PartitionTableStyle.GPT, 512);
            vhdDisk.DiskNumber = 104;

            AssertEqual(VhdContainerFormat.FixedVhd, vhdDisk.VhdFormat, "Detected FixedVhd format");
            AssertEqual(32 * MiB, vhdDisk.TotalSizeBytes, "FixedVhd usable payload excludes 512B footer");
            AssertEqual(32 * MiB + 512L, new FileInfo(fixedVhd).Length, "FixedVhd physical file length includes 512B footer");

            // Create partition reaching all the way to UsableLastOffset (just before Backup GPT, which sits just before VHD footer!)
            long startOff = 1 * MiB;
            long maxLen = ((vhdDisk.UsableLastOffset - startOff) / 512L) * 512L;

            var qm = new OperationQueueManager();
            qm.SetBaselineDisks(null, new[] { vhdDisk });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 104,
                StartOffset = startOff,
                Length = maxLen,
                NewFileSystem = FileSystemType.exFAT,
                NewLabel = "VHDFULL",
                Summary = "Fill Fixed VHD up to Backup GPT"
            });
            qm.ApplyAll();

            // Verify trailing 512-byte 'conectix' footer is untouched and valid, AND Backup GPT sits at payloadEnd - 512!
            byte[] tailFooter = new byte[512];
            using (var fs = new FileStream(fixedVhd, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                AssertEqual(32 * MiB + 512L, fs.Length, "Post-op Fixed VHD file length");
                fs.Seek(fs.Length - 512L, SeekOrigin.Begin);
                fs.Read(tailFooter, 0, 512);
            }
            AssertTrue(VhdContainerHelper.VerifyVhdFooterChecksum(tailFooter), "Fixed VHD footer ones'-complement checksum valid after GPT commit");

            DiskInfo reloadedVhd = RawDiskEngine.LoadVirtualDisk(fixedVhd, 104);
            string gptRep;
            AssertTrue(RawDiskEngine.VerifyDiskPartitionTableIntegrity(reloadedVhd, out gptRep), "Fixed VHD GPT integrity: " + gptRep);

            // Synthesize Dynamic VHD (DiskType == 3 at offset 0 & EOF-512) -> must block raw access!
            string dynVhd = Path.Combine(root, "s3_dynamic.vhd");
            byte[] dynHdr = VhdContainerHelper.BuildFixedVhdFooter(64 * MiB, Guid.NewGuid());
            WriteBE32(dynHdr, 16, 0u);
            WriteBE32(dynHdr, 20, 512u); // DataOffset = 512
            WriteBE32(dynHdr, 60, 3u);   // DiskType = 3 (Dynamic)
            WriteBE32(dynHdr, 64, 0u);
            WriteBE32(dynHdr, 64, VhdContainerHelper.ComputeVhdFooterChecksum(dynHdr));
            using (var fs = new FileStream(dynVhd, FileMode.Create, FileAccess.Write))
            {
                fs.Write(dynHdr, 0, 512);
                fs.Write(new byte[4096], 0, 4096);
                fs.Write(dynHdr, 0, 512);
            }
            AssertThrows<NotSupportedException>(delegate { RawDiskEngine.LoadVirtualDisk(dynVhd, 105); }, "Dynamic VHD raw linear access block");

            // Synthesize VHDX ("vhdxfile" signature at offset 0) -> must block raw access!
            string vhdxPath = Path.Combine(root, "s3_test.vhdx");
            byte[] vhdxHead = new byte[8192];
            Encoding.ASCII.GetBytes("vhdxfile").CopyTo(vhdxHead, 0);
            File.WriteAllBytes(vhdxPath, vhdxHead);
            AssertThrows<NotSupportedException>(delegate { RawDiskEngine.LoadVirtualDisk(vhdxPath, 106); }, "VHDX raw linear access block");
        }

        // =========================================================================
        // Suite 4: Spec-Compliant FatResizer (FAT16 & FAT32, Shrink/Move/shiftK>0 Grow)
        // =========================================================================

        private static void Suite4_Fat16AndFat32Resizer(string root, Action<string> emit)
        {
            // --- Part A: FAT16 (20 MiB -> Shrink 14 MiB -> Move +2 MiB -> Grow 48 MiB with shiftK > 0 & Fixed Root shift) ---
            string fat16Img = Path.Combine(root, "s4_fat16.img");
            DiskInfo d16 = RawDiskEngine.CreateBlankVirtualDisk(fat16Img, 64 * MiB, PartitionTableStyle.GPT, 512);
            d16.DiskNumber = 107;

            var qm = new OperationQueueManager();
            qm.SetBaselineDisks(null, new[] { d16 });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 107,
                StartOffset = 2 * MiB,
                Length = 20 * MiB,
                NewFileSystem = FileSystemType.FAT16,
                NewLabel = "FAT16TEST",
                Summary = "Create 20 MiB FAT16"
            });
            qm.ApplyAll();

            d16 = RawDiskEngine.LoadVirtualDisk(fat16Img, 107);
            PartitionEntry p16 = d16.Partitions[0];
            byte[] f16Front = MakeDeterministicBytes(19 * 1024 + 333, 0x16);
            byte[] f16Tail = MakeDeterministicBytes(27 * 1024 + 77, 0x61);
            byte[] f16Sub = MakeDeterministicBytes(11 * 1024 + 19, 0x33);

            using (var vio = new ExFatResizer.VirtualFileIo(fat16Img))
            {
                PopulateFatTestHierarchy(vio, p16.StartingOffset, p16.PartitionLength, false, f16Front, f16Tail, f16Sub);
                string rep16;
                FatResizer.VerifyFatVolumeIntegrity(vio, p16.StartingOffset, p16.PartitionLength, out rep16);
            }

            // Negative guard: growing 512B/cluster FAT16 to 48 MiB (~97,951 clusters > 65,524 max FAT16 clusters) must reject cleanly!
            using (var vio = new ExFatResizer.VirtualFileIo(fat16Img))
            {
                AssertThrows<InvalidOperationException>(delegate
                {
                    FatResizer.ResizeOrMoveFat(vio, p16.Clone(), p16.StartingOffset, p16.PartitionLength,
                        p16.StartingOffset, 48 * MiB, null, null, null);
                }, "FAT16 > 65,524 cluster ceiling guard");
            }

            // Queue: Shrink (20 -> 14 MiB, evacuating tail clusters), then Move (+2 MiB) + Grow (14 -> 30 MiB = ~61,165 clusters <= 65,524, forcing FAT growth shiftK = 256 > 0!)
            qm.SetBaselineDisks(null, new[] { d16 });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.ResizeMovePartition,
                TargetDiskNumber = 107,
                TargetPartitionInstanceId = p16.PartitionInstanceId,
                OriginalStartOffset = p16.StartingOffset,
                OriginalLength = p16.PartitionLength,
                StartOffset = 2 * MiB,
                Length = 14 * MiB,
                Summary = "Shrink FAT16 20->14 MiB"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.ResizeMovePartition,
                TargetDiskNumber = 107,
                TargetPartitionInstanceId = p16.PartitionInstanceId,
                OriginalStartOffset = 2 * MiB,
                OriginalLength = 14 * MiB,
                StartOffset = 4 * MiB,
                Length = 30 * MiB,
                Summary = "Move +2 MiB & Grow FAT16 14->30 MiB (shiftK > 0)"
            });
            qm.ApplyAll();

            d16 = RawDiskEngine.LoadVirtualDisk(fat16Img, 107);
            p16 = d16.Partitions[0];
            AssertEqual(4 * MiB, p16.StartingOffset, "FAT16 final start");
            AssertEqual(30 * MiB, p16.PartitionLength, "FAT16 final length");

            using (var vio = new ExFatResizer.VirtualFileIo(fat16Img))
            {
                string verify16;
                FatResizer.VerifyFatVolumeIntegrity(vio, p16.StartingOffset, p16.PartitionLength, out verify16);
                VerifyFatTestHierarchyDigests(vio, p16.StartingOffset, p16.PartitionLength, false,
                    ComputeSha256Hex(f16Front), ComputeSha256Hex(f16Tail), ComputeSha256Hex(f16Sub));
            }

            // --- Part B: FAT32 (40 MiB -> reject <65,525 cluster shrink -> Shrink 36 MiB -> Move +2 MiB -> Grow 76 MiB with shiftK > 0) ---
            string fat32Img = Path.Combine(root, "s4_fat32.img");
            DiskInfo d32 = RawDiskEngine.CreateBlankVirtualDisk(fat32Img, 96 * MiB, PartitionTableStyle.GPT, 512);
            d32.DiskNumber = 108;

            qm.SetBaselineDisks(null, new[] { d32 });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 108,
                StartOffset = 2 * MiB,
                Length = 40 * MiB,
                NewFileSystem = FileSystemType.FAT32,
                NewLabel = "FAT32TEST",
                Summary = "Create 40 MiB FAT32"
            });
            qm.ApplyAll();

            d32 = RawDiskEngine.LoadVirtualDisk(fat32Img, 108);
            PartitionEntry p32 = d32.Partitions[0];
            byte[] f32Front = MakeDeterministicBytes(22 * 1024 + 111, 0x32);
            byte[] f32Tail = MakeDeterministicBytes(31 * 1024 + 9, 0x84);
            byte[] f32Sub = MakeDeterministicBytes(15 * 1024 + 501, 0xC5);

            using (var vio = new ExFatResizer.VirtualFileIo(fat32Img))
            {
                PopulateFatTestHierarchy(vio, p32.StartingOffset, p32.PartitionLength, true, f32Front, f32Tail, f32Sub);
                string rep32;
                FatResizer.VerifyFatVolumeIntegrity(vio, p32.StartingOffset, p32.PartitionLength, out rep32);

                // Negative test: Shrinking FAT32 to 16 MiB (< 65,525 clusters at 512 B/cluster) MUST throw cleanly without mutating disk!
                AssertThrows<InvalidOperationException>(delegate
                {
                    FatResizer.ResizeOrMoveFat(vio, p32.Clone(), p32.StartingOffset, p32.PartitionLength,
                        p32.StartingOffset, 16 * MiB, null, null, null);
                }, "FAT32 < 65,525 cluster floor guard");

                FatResizer.VerifyFatVolumeIntegrity(vio, p32.StartingOffset, p32.PartitionLength, out rep32);
            }

            qm.SetBaselineDisks(null, new[] { d32 });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.ResizeMovePartition,
                TargetDiskNumber = 108,
                TargetPartitionInstanceId = p32.PartitionInstanceId,
                OriginalStartOffset = p32.StartingOffset,
                OriginalLength = p32.PartitionLength,
                StartOffset = 2 * MiB,
                Length = 36 * MiB,
                Summary = "Shrink FAT32 40->36 MiB (evacuate tail clusters)"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.ResizeMovePartition,
                TargetDiskNumber = 108,
                TargetPartitionInstanceId = p32.PartitionInstanceId,
                OriginalStartOffset = 2 * MiB,
                OriginalLength = 36 * MiB,
                StartOffset = 4 * MiB,
                Length = 76 * MiB,
                Summary = "Move +2 MiB & Grow FAT32 36->76 MiB (shiftK > 0)"
            });
            qm.ApplyAll();

            d32 = RawDiskEngine.LoadVirtualDisk(fat32Img, 108);
            p32 = d32.Partitions[0];
            AssertEqual(4 * MiB, p32.StartingOffset, "FAT32 final start");
            AssertEqual(76 * MiB, p32.PartitionLength, "FAT32 final length");

            using (var vio = new ExFatResizer.VirtualFileIo(fat32Img))
            {
                string verify32;
                FatResizer.VerifyFatVolumeIntegrity(vio, p32.StartingOffset, p32.PartitionLength, out verify32);
                VerifyFatTestHierarchyDigests(vio, p32.StartingOffset, p32.PartitionLength, true,
                    ComputeSha256Hex(f32Front), ComputeSha256Hex(f32Tail), ComputeSha256Hex(f32Sub));
            }
        }

        // =========================================================================
        // Suite 5: Hardened ExFatResizer (512n & 4Kn, Benign 0xA0/0xE0 Entries)
        // =========================================================================

        private static void Suite5_ExFatResizer512nAnd4Kn(string root, Action<string> emit)
        {
            int[] sectorSizes = new[] { 512, 4096 };
            for (int s = 0; s < sectorSizes.Length; s++)
            {
                int sec = sectorSizes[s];
                string exImg = Path.Combine(root, "s5_exfat_" + sec + ".img");
                DiskInfo disk = RawDiskEngine.CreateBlankVirtualDisk(exImg, 80 * MiB, PartitionTableStyle.GPT, sec);
                disk.DiskNumber = 110 + s;

                var qm = new OperationQueueManager();
                qm.SetBaselineDisks(null, new[] { disk });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.CreatePartition,
                    TargetDiskNumber = disk.DiskNumber,
                    StartOffset = 2 * MiB,
                    Length = 24 * MiB,
                    NewFileSystem = FileSystemType.exFAT,
                    NewLabel = "EXFAT_" + sec,
                    Summary = "Create exFAT (" + sec + " B)"
                });
                qm.ApplyAll();

                disk = RawDiskEngine.LoadVirtualDisk(exImg, disk.DiskNumber, sec);
                PartitionEntry part = disk.Partitions[0];

                byte[] contigData = MakeDeterministicBytes(68 * 1024 + 17, (byte)(0x41 + s));
                byte[] tailChainedData = MakeDeterministicBytes(52 * 1024 + 93, (byte)(0x92 + s));

                using (var vio = new ExFatResizer.VirtualFileIo(exImg))
                {
                    PopulateExFatTestFiles(
                        vio,
                        part.StartingOffset,
                        part.PartitionLength,
                        new[]
                        {
                            new TestFileSpec("CONTIG_FRONT.BIN", contigData, false, false),
                            new TestFileSpec("CHAINED_TAIL.BIN", tailChainedData, true, true)
                        },
                        injectBenignVendorEntries: true,
                        injectBadClusterOwnedBenign: false);

                    ExFatResizer.VerifyExFatVolumeIntegrity(vio, part.StartingOffset, part.PartitionLength);
                }

                // Shrink (24 -> 16 MiB, evacuating tail + preserving benign 0xA1 & 0xE1 entries), then Move (+2 MiB) + Grow (16 -> 60 MiB)
                qm.SetBaselineDisks(null, new[] { disk });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.ResizeMovePartition,
                    TargetDiskNumber = disk.DiskNumber,
                    TargetPartitionInstanceId = part.PartitionInstanceId,
                    OriginalStartOffset = part.StartingOffset,
                    OriginalLength = part.PartitionLength,
                    StartOffset = 2 * MiB,
                    Length = 16 * MiB,
                    Summary = "Shrink exFAT"
                });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.ResizeMovePartition,
                    TargetDiskNumber = disk.DiskNumber,
                    TargetPartitionInstanceId = part.PartitionInstanceId,
                    OriginalStartOffset = 2 * MiB,
                    OriginalLength = 16 * MiB,
                    StartOffset = 4 * MiB,
                    Length = 60 * MiB,
                    Summary = "Move +2 MiB & Grow exFAT"
                });
                qm.ApplyAll();

                disk = RawDiskEngine.LoadVirtualDisk(exImg, disk.DiskNumber, sec);
                part = disk.Partitions[0];
                using (var vio = new ExFatResizer.VirtualFileIo(exImg))
                {
                    ExFatResizer.VerifyExFatVolumeIntegrity(vio, part.StartingOffset, part.PartitionLength);
                    AssertEqual(ComputeSha256Hex(contigData),
                        ComputeSha256Hex(ReadExFatTestFile(vio, part.StartingOffset, part.PartitionLength, "CONTIG_FRONT.BIN")),
                        "exFAT contiguous file SHA-256 (" + sec + " B)");
                    AssertEqual(ComputeSha256Hex(tailChainedData),
                        ComputeSha256Hex(ReadExFatTestFile(vio, part.StartingOffset, part.PartitionLength, "CHAINED_TAIL.BIN")),
                        "exFAT evacuated chained file SHA-256 (" + sec + " B)");

                    // Negative guard: inject an unrecognized 0xA2 Benign Primary entry that OWNS a cluster allocation -> must reject pre-flight!
                    InjectExFatClusterOwningBenignPrimary(vio, part.StartingOffset);
                    AssertThrows<NotSupportedException>(delegate
                    {
                        ExFatResizer.ResizeOrMoveExFat(vio, part.Clone(), part.StartingOffset, part.PartitionLength,
                            part.StartingOffset, 56 * MiB, true, null, null);
                    }, "Unrecognized cluster-owning 0xA2 exFAT entry pre-flight abort");
                }
            }
        }

        // =========================================================================
        // Suite 6: Multi-Group Ext4 metadata_csum & Sparse/Unwritten/Inline RO Mount
        // =========================================================================

        private static void Suite6_MultiGroupExt4AndRoExplorer(string root, Action<string> emit)
        {
            // 160 MiB Ext4 @ 4 KiB blocks = 40,960 blocks (> 32,768 blocks_per_group -> 2 Block Groups!)
            string extImg = Path.Combine(root, "s6_ext4_multigroup.img");
            DiskInfo disk = RawDiskEngine.CreateBlankVirtualDisk(extImg, 176 * MiB, PartitionTableStyle.GPT, 512);
            disk.DiskNumber = 115;

            var qm = new OperationQueueManager();
            qm.SetBaselineDisks(null, new[] { disk });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 115,
                StartOffset = 2 * MiB,
                Length = 160 * MiB,
                NewFileSystem = FileSystemType.Ext4,
                NewLabel = "multigrp_ext4",
                Summary = "Create 160 MiB Multi-Group Ext4"
            });
            qm.ApplyAll();

            disk = RawDiskEngine.LoadVirtualDisk(extImg, 115);
            PartitionEntry part = disk.Partitions[0];

            string extRep;
            RawDiskEngine.VerifyExtVolumeIntegrity(disk, part, null, out extRep);
            AssertTrue(extRep.IndexOf("2 group(s)", StringComparison.OrdinalIgnoreCase) >= 0, "Expected 2 Ext4 block groups: " + extRep);
            AssertTrue(extRep.IndexOf("metadata_csum CRC32C valid", StringComparison.OrdinalIgnoreCase) >= 0, "Expected metadata_csum valid: " + extRep);

            // Inject 3 genuine Linux Ext4 test files with valid CRC32C inode & 0xDE dir-tail checksums:
            //   1) group1_large.bin: Inode in Group 1 (ino = inodesPerGroup + 3), data blocks in Group 1 (blk >= 32768)
            //   2) sparse_unwritten.bin: 16 KiB logical:
            //        [0..4KB)   initialized block ('A' pattern)
            //        [4..8KB)   sparse hole (skipped ee_block = 1)
            //        [8..12KB)  UNWRITTEN extent (ee_len = 0x8001) pointing at a block pre-filled with 0xCC on disk -> MUST read as 0x00!
            //        [12..16KB) initialized block ('Z' pattern)
            //   3) inline_note.txt: EXT4_INLINE_DATA_FL (0x10000000) stored inside i_block[0..14] (44 bytes)
            byte[] g1Payload = MakeDeterministicBytes(8192, 0xB7);
            byte[] spBlk0 = MakeDeterministicBytes(4096, 0x41);
            byte[] spBlk3 = MakeDeterministicBytes(4096, 0x5A);
            byte[] inlineBytes = Encoding.UTF8.GetBytes("Inline Ext4 i_block payload verified 100%!\n");

            InjectExt4AdvancedTestFiles(disk, part, g1Payload, spBlk0, spBlk3, inlineBytes);

            // Re-verify full Ext4 metadata_csum integrity after injecting Group 1 & special extent files!
            RawDiskEngine.VerifyExtVolumeIntegrity(disk, part, null, out extRep);

            MountedReadOnlyVolume vol = ReadOnlyFileSystemMountEngine.MountReadOnly(disk, part, true);
            AssertNotNull(vol, "Mounted Ext4 volume");

            VirtualFsNode nG1 = FindChildByName(vol.RootNode, "group1_large.bin");
            VirtualFsNode nSp = FindChildByName(vol.RootNode, "sparse_unwritten.bin");
            VirtualFsNode nInl = FindChildByName(vol.RootNode, "inline_note.txt");
            AssertNotNull(nG1, "Group 1 inode file");
            AssertNotNull(nSp, "Sparse + Unwritten extent file");
            AssertNotNull(nInl, "EXT4_INLINE_DATA_FL file");

            byte[] readG1 = ReadOnlyFileSystemMountEngine.ReadFileBytes(disk, part, nG1, 65536);
            AssertEqual(ComputeSha256Hex(g1Payload), ComputeSha256Hex(readG1), "Group 1 file SHA-256");

            byte[] readInl = ReadOnlyFileSystemMountEngine.ReadFileBytes(disk, part, nInl, 4096);
            AssertEqual(ComputeSha256Hex(inlineBytes), ComputeSha256Hex(readInl), "Inline Ext4 file SHA-256");

            byte[] readSp = ReadOnlyFileSystemMountEngine.ReadFileBytes(disk, part, nSp, 65536);
            AssertEqual(16384, readSp.Length, "Sparse+Unwritten logical length");
            byte[] expectedSp = new byte[16384];
            Buffer.BlockCopy(spBlk0, 0, expectedSp, 0, 4096);
            // [4096..8191] = 0x00 sparse hole; [8192..12287] = 0x00 unwritten extent (NOT 0xCC!)
            Buffer.BlockCopy(spBlk3, 0, expectedSp, 12288, 4096);
            AssertEqual(ComputeSha256Hex(expectedSp), ComputeSha256Hex(readSp), "Sparse hole & Unwritten extent zero-fill SHA-256");

            // Test normal streaming host export + mid-stream export cancellation cleanup!
            string exportOkPath = Path.Combine(root, "exported_g1.bin");
            int fCopied, dCreated;
            long bCopied;
            ReadOnlyFileSystemMountEngine.ExportNodeToHost(disk, part, nG1, exportOkPath, out fCopied, out dCreated, out bCopied);
            AssertEqual(ComputeSha256Hex(g1Payload), ComputeSha256Hex(File.ReadAllBytes(exportOkPath)), "Exported host file SHA-256");

            string exportCancelPath = Path.Combine(root, "cancelled_partial.bin");
            int progressCallbacks = 0;
            AssertThrows<OperationCanceledException>(delegate
            {
                ReadOnlyFileSystemMountEngine.ExportNodeToHost(
                    disk,
                    part,
                    nSp,
                    exportCancelPath,
                    delegate(long done, long tot, string p) { progressCallbacks++; },
                    delegate() { return progressCallbacks >= 1; },
                    out fCopied,
                    out dCreated,
                    out bCopied);
            }, "Mid-export cancellation");
            AssertTrue(!File.Exists(exportCancelPath), "Cancelled host export must delete partial destination file");

            ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, part.StartingOffset);
        }

        // =========================================================================
        // Suite 7: Foreign Decompressors & Btrfs/XFS/APFS/HFS/ISO9660 RO Mounts
        // =========================================================================

        private static void Suite7_ForeignDecompressorsAndRoParsers(string root, Action<string> emit)
        {
            // 1. xxHash64 & Adler-32 official test vectors
            AssertEqual(0xEF46DB3751D8E999UL, ForeignFsDecompressors.ComputeXxHash64(new byte[0], 0, 0, 0UL), "xxHash64('', 0)");
            byte[] xxhSample = Encoding.ASCII.GetBytes("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef!");
            ulong h1 = ForeignFsDecompressors.ComputeXxHash64(xxhSample, 0, xxhSample.Length, 0UL);
            AssertTrue(h1 != 0UL, "xxHash64 65B non-zero");

            // 2. Zlib + RFC 1951 Inflate + Adler-32 + trailing Btrfs sector padding
            byte[] plainZlib = MakeCompressibleBytes(9216, 0x21);
            byte[] zlibFramed = BuildZlibWithSectorPadding(plainZlib, 128);
            byte[] decZlib = ForeignFsDecompressors.DecompressZlib(zlibFramed, 0, zlibFramed.Length, plainZlib.Length);
            AssertEqual(ComputeSha256Hex(plainZlib), ComputeSha256Hex(decZlib), "DecompressZlib round-trip");

            byte[] corruptZlib = (byte[])zlibFramed.Clone();
            corruptZlib[corruptZlib.Length - 128 - 1] ^= 0x04; // Flip 1 bit in Adler-32 before trailing padding
            AssertThrows<InvalidDataException>(delegate
            {
                ForeignFsDecompressors.DecompressZlib(corruptZlib, 0, corruptZlib.Length, plainZlib.Length);
            }, "DecompressZlib Adler-32 corruption check");

            // 3. Apple LZVN (lrg_l, sml_d match, dPrev lrg_m, sml_l, EOS + undefined opcode guard)
            byte[] lzvnExpected;
            byte[] lzvnStream = BuildLzvnTestVector(out lzvnExpected);
            byte[] decLzvn = ForeignFsDecompressors.DecompressLzvn(lzvnStream, 0, lzvnStream.Length, lzvnExpected.Length);
            AssertEqual(ComputeSha256Hex(lzvnExpected), ComputeSha256Hex(decLzvn), "DecompressLzvn round-trip");
            AssertThrows<InvalidDataException>(delegate
            {
                ForeignFsDecompressors.DecompressLzvn(new byte[] { 0x70, 0x06 }, 0, 2, 4);
            }, "DecompressLzvn undefined opcode 0x70 rejection");

            // 4. Apple LZFSE (bvx-, bvxn, AND genuine bvx2 FSE Huffman+LMD compressed block + bvx$ check)
            byte[] lzfseRaw = MakeDeterministicBytes(300, 0x55);
            byte[] bvxRawStream = BuildLzfseUncompressedAndLzvnStream(lzfseRaw, lzvnStream, lzvnExpected.Length);
            byte[] expectedCombined = new byte[lzfseRaw.Length + lzvnExpected.Length];
            Buffer.BlockCopy(lzfseRaw, 0, expectedCombined, 0, lzfseRaw.Length);
            Buffer.BlockCopy(lzvnExpected, 0, expectedCombined, lzfseRaw.Length, lzvnExpected.Length);
            byte[] decLzfse1 = ForeignFsDecompressors.DecompressLzfse(bvxRawStream, 0, bvxRawStream.Length, expectedCombined.Length);
            AssertEqual(ComputeSha256Hex(expectedCombined), ComputeSha256Hex(decLzfse1), "DecompressLzfse bvx- + bvxn");

            byte[] bvx2Expected;
            byte[] bvx2Stream = BuildGenuineLzfseBvx2TestStream(out bvx2Expected);
            byte[] decBvx2 = ForeignFsDecompressors.DecompressLzfse(bvx2Stream, 0, bvx2Stream.Length, bvx2Expected.Length);
            AssertEqual(ComputeSha256Hex(bvx2Expected), ComputeSha256Hex(decBvx2), "DecompressLzfse genuine bvx2 FSE block");

            // Truncate bvx$ trailer -> must throw!
            AssertThrows<InvalidDataException>(delegate
            {
                ForeignFsDecompressors.DecompressLzfse(bvx2Stream, 0, bvx2Stream.Length - 4, bvx2Expected.Length);
            }, "DecompressLzfse missing bvx$ EOS check");

            // 5. LZO1X-1 & Multi-Page Btrfs LZO (2 x 4 KiB pages)
            byte[] page0Plain, page1Plain;
            byte[] btrfsLzoBlob = BuildBtrfsPagedLzoTestBlob(out page0Plain, out page1Plain);
            byte[] expectedLzo = new byte[8192];
            Buffer.BlockCopy(page0Plain, 0, expectedLzo, 0, 4096);
            Buffer.BlockCopy(page1Plain, 0, expectedLzo, 4096, 4096);
            byte[] decBtrfsLzo = ForeignFsDecompressors.DecompressBtrfsLzo(btrfsLzoBlob, 0, btrfsLzoBlob.Length, 8192, 4096);
            AssertEqual(ComputeSha256Hex(expectedLzo), ComputeSha256Hex(decBtrfsLzo), "DecompressBtrfsLzo 2-page 8 KiB");

            // 6. RFC 8878 Zstandard (Raw + RLE + Compressed block with Huffman literals + FSE sequences + xxHash64 checksum)
            byte[] zstdExpected;
            byte[] zstdFrame = BuildGenuineZstdMultiBlockFrame(out zstdExpected);
            byte[] decZstd = ForeignFsDecompressors.DecompressZstd(zstdFrame, 0, zstdFrame.Length, zstdExpected.Length);
            AssertEqual(ComputeSha256Hex(zstdExpected), ComputeSha256Hex(decZstd), "DecompressZstd Raw+RLE+Compressed+xxHash64");

            byte[] badZstd = (byte[])zstdFrame.Clone();
            badZstd[badZstd.Length - 1] ^= 0x80; // Corrupt xxHash64 content checksum
            AssertThrows<InvalidDataException>(delegate
            {
                ForeignFsDecompressors.DecompressZstd(badZstd, 0, badZstd.Length, zstdExpected.Length);
            }, "DecompressZstd xxHash64 content checksum mismatch");

            // 7. Synthesize & Mount Foreign Filesystems: Btrfs (CHUNK_TREE + Zstd), XFS (BMbt + XD2B tail), APFS (Fletcher64 + decmpfs), Classic HFS, ISO9660 (Multi-Extent)
            VerifyForeignReadOnlyParsersOnVirtualDisk(root);
        }

        // =========================================================================
        // Suite 8: Simulated Power-Loss WalMoveJournal Crash Injection & Recovery
        // =========================================================================

        private static void Suite8_WalMoveCrashInjectionAndRecovery(string root, string walDir, Action<string> emit)
        {
            WalCrashInjectionPoint[] points = new[]
            {
                WalCrashInjectionPoint.AfterPayloadStagedBeforeDestWrite,
                WalCrashInjectionPoint.MidDestWriteBeforeFlush,
                WalCrashInjectionPoint.AfterDestFlushBeforeCursorCommit,
                WalCrashInjectionPoint.AfterAllBatchesBeforeTableCommit
            };

            // Test BOTH directions:
            //   dir == 0: Rightward overlapping shift (+4 MiB on 20 MiB partition; BatchSize = 16 MiB -> shift < BatchSize, High-to-Low bounce!)
            //   dir == 1: Leftward overlapping shift (-4 MiB on 20 MiB partition; BatchSize = 16 MiB -> shift < BatchSize, Low-to-High bounce!)
            for (int dir = 0; dir < 2; dir++)
            {
                for (int pIdx = 0; pIdx < points.Length; pIdx++)
                {
                    WalCrashInjectionPoint crashPt = points[pIdx];
                    string imgPath = Path.Combine(root, string.Format("s8_wal_d{0}_p{1}.img", dir, (int)crashPt));
                    DiskInfo disk = RawDiskEngine.CreateBlankVirtualDisk(imgPath, 40 * MiB, PartitionTableStyle.GPT, 512);
                    disk.DiskNumber = 130 + dir * 10 + pIdx;

                    long initStart = (dir == 0) ? (4 * MiB) : (8 * MiB);
                    long destStart = (dir == 0) ? (8 * MiB) : (4 * MiB);
                    long partLen = 20 * MiB; // > 16 MiB BatchSize -> 2 batches (16 MiB + 4 MiB) with overlapping source/dest!

                    var qm = new OperationQueueManager();
                    qm.SetBaselineDisks(null, new[] { disk });
                    qm.Enqueue(new PendingOperation
                    {
                        Type = OperationType.CreatePartition,
                        TargetDiskNumber = disk.DiskNumber,
                        StartOffset = initStart,
                        Length = partLen,
                        NewFileSystem = FileSystemType.exFAT,
                        NewLabel = "WALCRASH",
                        Summary = "Create 20 MiB exFAT for WAL test"
                    });
                    qm.ApplyAll();

                    disk = RawDiskEngine.LoadVirtualDisk(imgPath, disk.DiskNumber);
                    PartitionEntry targetPart = disk.Partitions[0];
                    Guid instId = targetPart.EnsureInstanceId(disk.MbrSignature);

                    byte[] fileAlpha = MakeDeterministicBytes(512 * 1024 + 73, (byte)(0x10 + pIdx));
                    byte[] fileOmega = MakeDeterministicBytes(768 * 1024 + 29, (byte)(0xA0 + dir * 17 + pIdx));
                    string shaAlpha = ComputeSha256Hex(fileAlpha);
                    string shaOmega = ComputeSha256Hex(fileOmega);

                    using (var vio = new ExFatResizer.VirtualFileIo(imgPath))
                    {
                        PopulateExFatTestFiles(
                            vio,
                            initStart,
                            partLen,
                            new[]
                            {
                                new TestFileSpec("ALPHA_HEAD.DAT", fileAlpha, false, false),
                                new TestFileSpec("OMEGA_TAIL.DAT", fileOmega, true, true)
                            },
                            false,
                            false);
                        ExFatResizer.VerifyExFatVolumeIntegrity(vio, initStart, partLen);
                    }

                    // Execute WAL move with deterministic simulated power failure!
                    bool crashedAsExpected = false;
                    using (WalMoveJournal wal = WalMoveJournal.CreatePreallocated(disk, instId, initStart, destStart, partLen, partLen, walDir))
                    {
                        using (FileStream fs = RawDiskEngine.OpenVirtualImageReadWriteStream(disk))
                        {
                            try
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
                                        return b;
                                    },
                                    delegate(long off, byte[] data)
                                    {
                                        fs.Seek(off, SeekOrigin.Begin);
                                        fs.Write(data, 0, data.Length);
                                    },
                                    delegate() { Win32DiskInterop.FlushFileStreamToDisk(fs); },
                                    null,
                                    delegate(int batchIdx, WalCrashInjectionPoint pt)
                                    {
                                        if (pt != crashPt) return false;
                                        if (pt == WalCrashInjectionPoint.AfterAllBatchesBeforeTableCommit)
                                            return true;
                                        return batchIdx == 0; // Crash right inside overlapping Batch 0!
                                    });
                            }
                            catch (IOException ioEx)
                            {
                                if (ioEx.Message.IndexOf("SIMULATED_CRASH:", StringComparison.Ordinal) >= 0)
                                    crashedAsExpected = true;
                                else
                                    throw;
                            }
                        }
                    }
                    AssertTrue(crashedAsExpected, "Expected simulated power loss at " + crashPt);

                    // Partition table on disk MUST still point to initStart before recovery!
                    DiskInfo crashedDisk = RawDiskEngine.LoadVirtualDisk(imgPath, disk.DiskNumber);
                    AssertEqual(initStart, crashedDisk.Partitions[0].StartingOffset, "Uncommitted GPT must still reference initStart after crash");

                    List<WalIncompleteJournalInfo> incomplete = WalMoveJournal.ScanIncompleteJournals(walDir);
                    AssertEqual(1, incomplete.Count, "ScanIncompleteJournals must find 1 interrupted WAL");

                    // Roll forward & commit!
                    WalMoveJournal.RollForwardAndCommit(incomplete[0], crashedDisk);

                    AssertEqual(0, WalMoveJournal.ScanIncompleteJournals(walDir).Count, "Completed WAL must be deleted after recovery");

                    DiskInfo recoveredDisk = RawDiskEngine.LoadVirtualDisk(imgPath, disk.DiskNumber);
                    string gptRep;
                    AssertTrue(RawDiskEngine.VerifyDiskPartitionTableIntegrity(recoveredDisk, out gptRep), "Recovered GPT valid: " + gptRep);
                    AssertEqual(destStart, recoveredDisk.Partitions[0].StartingOffset, "Recovered partition moved to destStart");

                    using (var vio = new ExFatResizer.VirtualFileIo(imgPath))
                    {
                        ExFatResizer.VerifyExFatVolumeIntegrity(vio, destStart, partLen);
                        AssertEqual(shaAlpha, ComputeSha256Hex(ReadExFatTestFile(vio, destStart, partLen, "ALPHA_HEAD.DAT")),
                            "Recovered ALPHA_HEAD SHA-256 (" + crashPt + ")");
                        AssertEqual(shaOmega, ComputeSha256Hex(ReadExFatTestFile(vio, destStart, partLen, "OMEGA_TAIL.DAT")),
                            "Recovered OMEGA_TAIL SHA-256 (" + crashPt + ")");
                    }
                }
            }
        }

        // =========================================================================
        // Suite 9: Queue Safety Invariants (Swap Hibernation, Cascade Undo, Coalescing, Stale Disk)
        // =========================================================================

        private static void Suite9_QueueSafetyInvariants(string root, Action<string> emit)
        {
            string imgA = Path.Combine(root, "s9_diskA.img");
            string imgB = Path.Combine(root, "s9_diskB.img");
            DiskInfo diskA = RawDiskEngine.CreateBlankVirtualDisk(imgA, 64 * MiB, PartitionTableStyle.GPT, 512);
            DiskInfo diskB = RawDiskEngine.CreateBlankVirtualDisk(imgB, 64 * MiB, PartitionTableStyle.GPT, 512);
            diskA.DiskNumber = 150;
            diskB.DiskNumber = 151;

            var qm = new OperationQueueManager();
            qm.SetBaselineDisks(null, new[] { diskA, diskB });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 150,
                StartOffset = 2 * MiB,
                Length = 16 * MiB,
                NewFileSystem = FileSystemType.LinuxSwap,
                NewLabel = "swaptest",
                Summary = "Create Linux Swap"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 150,
                StartOffset = 20 * MiB,
                Length = 16 * MiB,
                NewFileSystem = FileSystemType.exFAT,
                NewLabel = "DATA_A",
                Summary = "Create exFAT Data"
            });
            qm.ApplyAll();

            // 1. Linux Swap Hibernation Guard ("S1SUSPEND" at +4086)
            diskA = RawDiskEngine.LoadVirtualDisk(imgA, 150);
            byte[] swapHdr = RawDiskEngine.ReadBytes(diskA, 2 * MiB, 4096);
            Encoding.ASCII.GetBytes("S1SUSPEND\0").CopyTo(swapHdr, 4086);
            RawDiskEngine.WriteBytes(diskA, 2 * MiB, swapHdr);

            diskA = RawDiskEngine.LoadVirtualDisk(imgA, 150);
            AssertTrue(diskA.Partitions[0].IsSwapHibernated, "Detected S1SUSPEND hibernation signature");

            qm.SetBaselineDisks(null, new[] { diskA, diskB });
            AssertThrows<InvalidOperationException>(delegate
            {
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.ResizeMovePartition,
                    TargetDiskNumber = 150,
                    TargetPartitionInstanceId = diskA.Partitions[0].PartitionInstanceId,
                    OriginalStartOffset = 2 * MiB,
                    OriginalLength = 16 * MiB,
                    StartOffset = 2 * MiB,
                    Length = 12 * MiB,
                    Summary = "Attempt shrink of hibernated Swap"
                });
            }, "Hibernated Linux Swap resize block");

            // 2. Undo Dependency Cascade (Create partition on Disk 150 -> Clone to Disk 151; undoing Disk 150 op cascades to Disk 151 clone!)
            qm.ClearAll();
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 150,
                StartOffset = 40 * MiB,
                Length = 12 * MiB,
                NewFileSystem = FileSystemType.FAT16,
                NewLabel = "SRC16",
                Summary = "Create SRC16 on Disk 150"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CopyPartition,
                SourceDiskNumber = 150,
                SourceStartOffset = 40 * MiB,
                SourceLength = 12 * MiB,
                TargetDiskNumber = 151,
                StartOffset = 2 * MiB,
                Length = 12 * MiB,
                NewFileSystem = FileSystemType.FAT16,
                NewLabel = "CLONE16",
                Summary = "Clone SRC16 to Disk 151"
            });

            PendingOperation targetUndo;
            List<PendingOperation> cascadeDeps;
            bool canSingleUndo = qm.CanUndoWithoutCascade(150, out targetUndo, out cascadeDeps);
            AssertTrue(!canSingleUndo, "Undoing source CreatePartition must detect dependent CopyPartition");
            AssertEqual(1, cascadeDeps.Count, "Dependent ops count");
            int removedCount = qm.UndoWithCascade(150);
            AssertEqual(2, removedCount, "UndoWithCascade removed both source op and dependent clone op");
            AssertEqual(0, qm.PendingCount, "Queue empty after cascade undo");

            // 3. Move + Format Coalescing (CoalescedSkipDataMove == true when followed by Format; false if Copy intervenes!)
            PartitionEntry dataPart = diskA.Partitions[1];
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.ResizeMovePartition,
                TargetDiskNumber = 150,
                TargetPartitionInstanceId = dataPart.PartitionInstanceId,
                OriginalStartOffset = dataPart.StartingOffset,
                OriginalLength = dataPart.PartitionLength,
                StartOffset = 24 * MiB,
                Length = 16 * MiB,
                Summary = "Move DATA_A +4 MiB"
            });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.FormatPartition,
                TargetDiskNumber = 150,
                TargetPartitionInstanceId = dataPart.PartitionInstanceId,
                OriginalStartOffset = 24 * MiB,
                OriginalLength = 16 * MiB,
                NewFileSystem = FileSystemType.Ext4,
                NewLabel = "coalesced_ext4",
                Summary = "Format moved partition as Ext4"
            });
            AssertTrue(qm.Queue[0].CoalescedSkipDataMove, "Move followed immediately by Format must set CoalescedSkipDataMove");
            qm.ApplyAll();

            diskA = RawDiskEngine.LoadVirtualDisk(imgA, 150);
            PartitionEntry coalescedPart = diskA.Partitions.First(p => p.StartingOffset == 24 * MiB);
            AssertEqual(FileSystemType.Ext4, coalescedPart.FileSystem, "Coalesced Move+Format filesystem");
            string chkCoalesced;
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(diskA, coalescedPart, false, null, null, out chkCoalesced), "Coalesced Ext4 valid: " + chkCoalesced);

            // 4. Stale Disk Fingerprint Abort (mutate GPT Disk GUID out-of-band after enqueueing!)
            qm.SetBaselineDisks(null, new[] { diskA, diskB });
            qm.Enqueue(new PendingOperation
            {
                Type = OperationType.CreatePartition,
                TargetDiskNumber = 151,
                StartOffset = 2 * MiB,
                Length = 16 * MiB,
                NewFileSystem = FileSystemType.exFAT,
                NewLabel = "STALETEST",
                Summary = "Create on Disk 151"
            });

            // Mutate Disk 151's GPT Disk GUID on disk out-of-band
            DiskInfo externalMutated = RawDiskEngine.LoadVirtualDisk(imgB, 151);
            externalMutated.GptDiskGuid = Guid.NewGuid();
            RawDiskEngine.WritePartitionTable(externalMutated);

            AssertThrows<InvalidOperationException>(delegate { qm.ApplyAll(); }, "Out-of-band GPT GUID mutation must trigger Stale Disk Fingerprint abort");
        }

        // =========================================================================
        // Elevated OS Integration Test Suite (--os-integration-test)
        // Exercises virtdisk.dll Loopback VHD + fmifs.dll NTFS/FAT32/exFAT + VdsDiskInterop + chkdsk.exe
        // =========================================================================

        public static bool RunElevatedOsIntegrationTests(Action<string> log = null)
        {
            Action<string> emit = log ?? delegate(string s) { };
            emit("=== WinParted Elevated OS Storage-Stack Integration Test ===");

            if (!Win32DiskInterop.IsAdministrator())
            {
                emit("[SKIPPED / REQUIRES ADMIN] Run from an elevated Administrator terminal: WinParted-x64.exe --os-integration-test");
                return false;
            }

            string workDir = Path.Combine(Path.GetTempPath(), "WinPartedOsInt_" + Guid.NewGuid().ToString("N"));
            string walDir = Path.Combine(workDir, "WalJournals");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(walDir);

            string vhdPath = Path.Combine(workDir, "loopback_os_test.vhd");
            string prevWal = WalMoveJournal.JournalDirectoryOverride;
            WalMoveJournal.JournalDirectoryOverride = walDir;
            bool attached = false;

            try
            {
                VhdContainerHelper.CreateBlankFixedVhdFile(vhdPath, 192 * MiB, Guid.NewGuid());
                string physPath;
                int vhdDiskNum;
                string attachErr;
                if (!Win32DiskInterop.AttachVirtualDiskLoopback(vhdPath, false, false, out physPath, out vhdDiskNum, out attachErr))
                    throw new InvalidOperationException("Failed to attach loopback VHD: " + attachErr);
                attached = true;

                emit(string.Format("Attached loopback Fixed VHD at {0} (Disk {1}).", physPath, vhdDiskNum));
                if (vhdDiskNum == 0)
                    throw new InvalidOperationException("Safety abort: Loopback VHD unexpectedly reported Disk 0!");

                System.Threading.Thread.Sleep(600);
                var disks = Win32DiskInterop.EnumeratePhysicalDisks();
                DiskInfo targetDisk = disks.FirstOrDefault(d => d.DiskNumber == vhdDiskNum);
                if (targetDisk == null)
                    throw new InvalidOperationException("Attached loopback VHD Disk " + vhdDiskNum + " not found in EnumeratePhysicalDisks.");

                var qm = new OperationQueueManager();
                qm.SetBaselineDisks(disks, null);

                // 1. Initialize GPT + Create NTFS (72 MiB), FAT32 (48 MiB), exFAT (28 MiB)
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.CreatePartitionTable,
                    TargetDiskNumber = vhdDiskNum,
                    NewTableStyle = PartitionTableStyle.GPT,
                    Summary = "Initialize Loopback VHD as GPT"
                });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.CreatePartition,
                    TargetDiskNumber = vhdDiskNum,
                    StartOffset = 2 * MiB,
                    Length = 72 * MiB,
                    NewFileSystem = FileSystemType.NTFS,
                    NewLabel = "WPNTFS",
                    Summary = "Create 72 MiB NTFS"
                });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.CreatePartition,
                    TargetDiskNumber = vhdDiskNum,
                    StartOffset = 76 * MiB,
                    Length = 48 * MiB,
                    NewFileSystem = FileSystemType.FAT32,
                    NewLabel = "WPFAT32",
                    Summary = "Create 48 MiB FAT32"
                });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.CreatePartition,
                    TargetDiskNumber = vhdDiskNum,
                    StartOffset = 126 * MiB,
                    Length = 28 * MiB,
                    NewFileSystem = FileSystemType.exFAT,
                    NewLabel = "WPEXFAT",
                    Summary = "Create 28 MiB exFAT"
                });
                qm.ApplyAll(delegate(int p, string msg) { emit("  [Queue] " + msg); });

                // 2. Populate files via live Windows kernel drivers on all 3 mounted volumes!
                disks = Win32DiskInterop.EnumeratePhysicalDisks();
                targetDisk = disks.First(d => d.DiskNumber == vhdDiskNum);
                AssertEqual(3, targetDisk.Partitions.Count, "3 partitions on loopback VHD");

                byte[] ntfsTestPayload = MakeDeterministicBytes(256 * 1024 + 19, 0x51);
                byte[] fat32TestPayload = MakeDeterministicBytes(128 * 1024 + 7, 0x62);
                byte[] exfatTestPayload = MakeDeterministicBytes(128 * 1024 + 31, 0x73);

                WriteLiveVolumeTestFile(targetDisk.Partitions[0], "ntfs_verify.bin", ntfsTestPayload);
                WriteLiveVolumeTestFile(targetDisk.Partitions[1], "fat32_verify.bin", fat32TestPayload);
                WriteLiveVolumeTestFile(targetDisk.Partitions[2], "exfat_verify.bin", exfatTestPayload);

                // 3. Test VDS Reclaimable Query, Online NTFS Shrink (72 -> 52 MiB), and Online NTFS Extend (52 -> 68 MiB)
                long maxReclaim;
                string vdsReason;
                bool queryOk = VdsDiskInterop.TryQueryMaxReclaimableBytes(vhdDiskNum, 2 * MiB, out maxReclaim, out vdsReason);
                emit(string.Format("  VDS QueryMaxReclaimableBytes: ok={0}, reclaimable={1} ({2})",
                    queryOk, ByteFormatter.FormatBytes(maxReclaim), vdsReason));
                AssertTrue(queryOk && maxReclaim >= 20 * MiB, "VDS reclaimable query on NTFS: " + vdsReason);

                qm.SetBaselineDisks(disks, null);
                PartitionEntry ntfsPart = targetDisk.Partitions[0];
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.ResizeMovePartition,
                    TargetDiskNumber = vhdDiskNum,
                    TargetPartitionInstanceId = ntfsPart.PartitionInstanceId,
                    OriginalStartOffset = ntfsPart.StartingOffset,
                    OriginalLength = ntfsPart.PartitionLength,
                    StartOffset = 2 * MiB,
                    Length = 52 * MiB,
                    Summary = "Online VDS Shrink NTFS 72->52 MiB"
                });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.ResizeMovePartition,
                    TargetDiskNumber = vhdDiskNum,
                    TargetPartitionInstanceId = ntfsPart.PartitionInstanceId,
                    OriginalStartOffset = 2 * MiB,
                    OriginalLength = 52 * MiB,
                    StartOffset = 2 * MiB,
                    Length = 68 * MiB,
                    Summary = "Online VDS Extend NTFS 52->68 MiB"
                });

                // Also shrink+grow FAT32 & exFAT and clone exFAT into trailing space!
                PartitionEntry fatPart = targetDisk.Partitions[1];
                PartitionEntry exPart = targetDisk.Partitions[2];
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.ResizeMovePartition,
                    TargetDiskNumber = vhdDiskNum,
                    TargetPartitionInstanceId = fatPart.PartitionInstanceId,
                    OriginalStartOffset = fatPart.StartingOffset,
                    OriginalLength = fatPart.PartitionLength,
                    StartOffset = 74 * MiB,
                    Length = 44 * MiB,
                    Summary = "Move & Shrink FAT32 on Loopback Disk"
                });
                qm.Enqueue(new PendingOperation
                {
                    Type = OperationType.CopyPartition,
                    SourceDiskNumber = vhdDiskNum,
                    SourceStartOffset = exPart.StartingOffset,
                    SourceLength = exPart.PartitionLength,
                    TargetDiskNumber = vhdDiskNum,
                    StartOffset = 156 * MiB,
                    Length = 28 * MiB,
                    NewFileSystem = FileSystemType.exFAT,
                    NewLabel = "EXCLONE",
                    RandomizeCloneUuid = true,
                    Summary = "Clone exFAT with UUID Randomization"
                });
                qm.ApplyAll(delegate(int p, string msg) { emit("  [Queue] " + msg); });

                // 4. Verify SHA-256 digests via Windows kernel drivers AND run native chkdsk.exe on ALL 4 volumes!
                disks = Win32DiskInterop.EnumeratePhysicalDisks();
                targetDisk = disks.First(d => d.DiskNumber == vhdDiskNum);
                AssertEqual(4, targetDisk.Partitions.Count, "4 partitions after clone");

                AssertEqual(ComputeSha256Hex(ntfsTestPayload), ComputeSha256Hex(ReadLiveVolumeTestFile(targetDisk.Partitions[0], "ntfs_verify.bin")), "NTFS SHA-256 after VDS Shrink+Extend");
                AssertEqual(ComputeSha256Hex(fat32TestPayload), ComputeSha256Hex(ReadLiveVolumeTestFile(targetDisk.Partitions[1], "fat32_verify.bin")), "FAT32 SHA-256 after Move+Shrink");
                AssertEqual(ComputeSha256Hex(exfatTestPayload), ComputeSha256Hex(ReadLiveVolumeTestFile(targetDisk.Partitions[2], "exfat_verify.bin")), "exFAT SHA-256");
                AssertEqual(ComputeSha256Hex(exfatTestPayload), ComputeSha256Hex(ReadLiveVolumeTestFile(targetDisk.Partitions[3], "exfat_verify.bin")), "Cloned exFAT SHA-256");
                AssertTrue(!string.Equals(targetDisk.Partitions[2].UUID, targetDisk.Partitions[3].UUID, StringComparison.OrdinalIgnoreCase),
                    "Cloned volume UUID must be randomized");

                for (int i = 0; i < targetDisk.Partitions.Count; i++)
                {
                    PartitionEntry vp = targetDisk.Partitions[i];
                    string chkOut;
                    bool chkOk = RawDiskEngine.CheckPartitionIntegrity(targetDisk, vp, false, null, null, out chkOut);
                    emit(string.Format("  chkdsk Partition #{0} ({1}): ok={2}", vp.PartitionNumber, vp.FileSystem, chkOk));
                    AssertTrue(chkOk, "Native Windows chkdsk failed on Partition #" + vp.PartitionNumber + ": " + chkOut);
                }

                emit("OS_INTEGRATION_TEST_PASSED");
                return true;
            }
            finally
            {
                WalMoveJournal.JournalDirectoryOverride = prevWal;
                if (attached)
                {
                    string detErr;
                    Win32DiskInterop.DetachVirtualDiskLoopback(vhdPath, out detErr);
                }
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        private static void WriteLiveVolumeTestFile(PartitionEntry part, string fileName, byte[] data)
        {
            string rootPath = GetLiveVolumeRootPath(part);
            string subDir = Path.Combine(rootPath, "WinPartedVerify");
            Directory.CreateDirectory(subDir);
            string full = Path.Combine(subDir, fileName);
            File.WriteAllBytes(full, data);
        }

        private static byte[] ReadLiveVolumeTestFile(PartitionEntry part, string fileName)
        {
            string rootPath = GetLiveVolumeRootPath(part);
            string full = Path.Combine(Path.Combine(rootPath, "WinPartedVerify"), fileName);
            return File.ReadAllBytes(full);
        }

        private static string GetLiveVolumeRootPath(PartitionEntry part)
        {
            if (!string.IsNullOrEmpty(part.DriveLetter))
                return part.DriveLetter.TrimEnd('\\') + "\\";
            if (!string.IsNullOrEmpty(part.VolumeGuidPath))
                return part.VolumeGuidPath.EndsWith("\\", StringComparison.Ordinal) ? part.VolumeGuidPath : (part.VolumeGuidPath + "\\");
            throw new InvalidOperationException("Partition #" + part.PartitionNumber + " has no mounted VolumeGuidPath or DriveLetter.");
        }

        // =========================================================================
        // Genuine On-Disk FAT16 / FAT32 Hierarchy Populator & Reader
        // =========================================================================

        private static void PopulateFatTestHierarchy(
            IRawDiskIo io,
            long partStart,
            long partLen,
            bool expectFat32,
            byte[] frontFileBytes,
            byte[] tailFileBytes,
            byte[] nestedSubFileBytes)
        {
            byte[] bs = io.ReadAt(partStart, 512);
            int bps = BitConverter.ToUInt16(bs, 0x0B);
            int spc = bs[0x0D];
            int clusBytes = bps * spc;
            ushort rsvd = BitConverter.ToUInt16(bs, 0x0E);
            byte numFats = bs[0x10];
            ushort rootEntCnt = BitConverter.ToUInt16(bs, 0x11);
            uint totSec = BitConverter.ToUInt16(bs, 0x13);
            if (totSec == 0) totSec = BitConverter.ToUInt32(bs, 0x20);
            uint fatSz = BitConverter.ToUInt16(bs, 0x16);
            if (fatSz == 0) fatSz = BitConverter.ToUInt32(bs, 0x24);

            uint rootDirSectors = (uint)((rootEntCnt * 32 + bps - 1) / bps);
            uint firstDataSec = (uint)rsvd + (uint)numFats * fatSz + rootDirSectors;
            uint clusterCount = (totSec - firstDataSec) / (uint)spc;
            bool isFat32 = clusterCount >= 65525u;
            AssertEqual(expectFat32, isFat32, "FAT16/FAT32 cluster count classification");

            int fatByteLen = (int)(fatSz * (uint)bps);
            byte[] fatBuf = io.ReadAt(partStart + (long)rsvd * bps, fatByteLen);

            Func<uint, long> clusToOff = delegate(uint c)
            {
                return partStart + (long)firstDataSec * bps + (long)(c - 2u) * clusBytes;
            };

            Action<uint, uint> setFat = delegate(uint c, uint val)
            {
                if (isFat32)
                {
                    uint hi = BitConverter.ToUInt32(fatBuf, (int)(c * 4u)) & 0xF0000000u;
                    BitConverter.GetBytes(hi | (val & 0x0FFFFFFFu)).CopyTo(fatBuf, (int)(c * 4u));
                }
                else
                {
                    BitConverter.GetBytes((ushort)(val & 0xFFFFu)).CopyTo(fatBuf, (int)(c * 2u));
                }
            };
            uint eoc = isFat32 ? 0x0FFFFFFFu : 0xFFFFu;

            // Allocate front clusters starting right after root (c=3 on FAT32, c=2 on FAT16)
            uint nextFront = isFat32 ? 3u : 2u;
            List<uint> frontChain = AllocateContiguousFatChain(setFat, eoc, ref nextFront, frontFileBytes.Length, clusBytes);
            WriteChainBytes(io, clusToOff, frontChain, clusBytes, frontFileBytes);

            uint docsDirClus = nextFront++;
            setFat(docsDirClus, eoc);
            uint subDirClus = nextFront++;
            setFat(subDirClus, eoc);

            List<uint> subFileChain = AllocateContiguousFatChain(setFat, eoc, ref nextFront, nestedSubFileBytes.Length, clusBytes);
            WriteChainBytes(io, clusToOff, subFileChain, clusBytes, nestedSubFileBytes);

            // Allocate tail file near the VERY END of the volume so Shrink MUST evacuate it!
            int tailClustersNeeded = (tailFileBytes.Length + clusBytes - 1) / clusBytes;
            uint maxCluster = clusterCount + 1u;
            uint tailStart = maxCluster - (uint)tailClustersNeeded - 4u;
            List<uint> tailChain = AllocateContiguousFatChain(setFat, eoc, ref tailStart, tailFileBytes.Length, clusBytes);
            WriteChainBytes(io, clusToOff, tailChain, clusBytes, tailFileBytes);

            // Write DOCS directory cluster ('.', '..' -> 0 for Root, and 'SUB' subdir)
            byte[] docsBuf = new byte[clusBytes];
            int dPos = 0;
            WriteFatShortEntry(docsBuf, ref dPos, ".          ", 0x10, docsDirClus, 0u, isFat32);
            WriteFatShortEntry(docsBuf, ref dPos, "..         ", 0x10, 0u, 0u, isFat32);
            WriteFatShortEntry(docsBuf, ref dPos, "SUB        ", 0x10, subDirClus, 0u, isFat32);
            io.WriteAt(clusToOff(docsDirClus), docsBuf);

            // Write SUB directory cluster ('.' -> subDirClus, '..' -> docsDirClus, and LFN + 'REPORT  BIN')
            byte[] subBuf = new byte[clusBytes];
            int sPos = 0;
            WriteFatShortEntry(subBuf, ref sPos, ".          ", 0x10, subDirClus, 0u, isFat32);
            WriteFatShortEntry(subBuf, ref sPos, "..         ", 0x10, docsDirClus, 0u, isFat32);
            WriteFatLfnPlusShortEntry(subBuf, ref sPos, " nested_report.bin", "REPORT  BIN", 0x20, subFileChain[0], (uint)nestedSubFileBytes.Length, isFat32);
            io.WriteAt(clusToOff(subDirClus), subBuf);

            // Write Root directory entries (preserve any volume label entry at slot 0!)
            long rootOff = isFat32 ? clusToOff(BitConverter.ToUInt32(bs, 0x2C)) : (partStart + (long)(rsvd + numFats * fatSz) * bps);
            int rootBytesLen = isFat32 ? clusBytes : (int)(rootDirSectors * (uint)bps);
            byte[] rootBuf = io.ReadAt(rootOff, rootBytesLen);
            int rPos = 0;
            while (rPos + 32 <= rootBuf.Length && rootBuf[rPos] != 0x00 && rootBuf[rPos] != 0xE5)
                rPos += 32;

            WriteFatLfnPlusShortEntry(rootBuf, ref rPos, "front_payload.bin", "FRONT   BIN", 0x20, frontChain[0], (uint)frontFileBytes.Length, isFat32);
            WriteFatLfnPlusShortEntry(rootBuf, ref rPos, "tail_evacuate.bin", "TAIL    BIN", 0x20, tailChain[0], (uint)tailFileBytes.Length, isFat32);
            WriteFatShortEntry(rootBuf, ref rPos, "DOCS       ", 0x10, docsDirClus, 0u, isFat32);
            io.WriteAt(rootOff, rootBuf);

            // Mirror FAT1 & FAT2 identically
            for (int f = 0; f < numFats; f++)
                io.WriteAt(partStart + ((long)rsvd + (long)f * fatSz) * bps, fatBuf);
            io.Flush();
        }

        private static void VerifyFatTestHierarchyDigests(
            IRawDiskIo io,
            long partStart,
            long partLen,
            bool expectFat32,
            string expectedFrontSha,
            string expectedTailSha,
            string expectedSubSha)
        {
            byte[] bs = io.ReadAt(partStart, 512);
            int bps = BitConverter.ToUInt16(bs, 0x0B);
            int spc = bs[0x0D];
            int clusBytes = bps * spc;
            ushort rsvd = BitConverter.ToUInt16(bs, 0x0E);
            byte numFats = bs[0x10];
            ushort rootEntCnt = BitConverter.ToUInt16(bs, 0x11);
            uint totSec = BitConverter.ToUInt16(bs, 0x13);
            if (totSec == 0) totSec = BitConverter.ToUInt32(bs, 0x20);
            uint fatSz = BitConverter.ToUInt16(bs, 0x16);
            if (fatSz == 0) fatSz = BitConverter.ToUInt32(bs, 0x24);

            uint rootDirSectors = (uint)((rootEntCnt * 32 + bps - 1) / bps);
            uint firstDataSec = (uint)rsvd + (uint)numFats * fatSz + rootDirSectors;
            uint clusterCount = (totSec - firstDataSec) / (uint)spc;
            bool isFat32 = clusterCount >= 65525u;
            AssertEqual(expectFat32, isFat32, "Post-resize FAT type");

            byte[] fatBuf = io.ReadAt(partStart + (long)rsvd * bps, (int)(fatSz * (uint)bps));
            long rootOff = isFat32 ? (partStart + (long)firstDataSec * bps + (long)(BitConverter.ToUInt32(bs, 0x2C) - 2u) * clusBytes)
                                   : (partStart + (long)(rsvd + numFats * fatSz) * bps);
            byte[] rootBuf = io.ReadAt(rootOff, isFat32 ? clusBytes : (int)(rootDirSectors * (uint)bps));

            uint frontClus, frontLen;
            AssertTrue(FindFatShortEntry(rootBuf, "FRONT   BIN", isFat32, out frontClus, out frontLen), "Find FRONT.BIN");
            AssertEqual(expectedFrontSha, ComputeSha256Hex(ReadFatChainData(io, fatBuf, isFat32, partStart, firstDataSec, bps, clusBytes, frontClus, (int)frontLen)), "FRONT.BIN SHA-256");

            uint tailClus, tailLen;
            AssertTrue(FindFatShortEntry(rootBuf, "TAIL    BIN", isFat32, out tailClus, out tailLen), "Find TAIL.BIN");
            AssertEqual(expectedTailSha, ComputeSha256Hex(ReadFatChainData(io, fatBuf, isFat32, partStart, firstDataSec, bps, clusBytes, tailClus, (int)tailLen)), "TAIL.BIN SHA-256");

            uint docsClus, dummyLen;
            AssertTrue(FindFatShortEntry(rootBuf, "DOCS       ", isFat32, out docsClus, out dummyLen), "Find DOCS dir");
            byte[] docsBuf = ReadFatChainData(io, fatBuf, isFat32, partStart, firstDataSec, bps, clusBytes, docsClus, clusBytes);

            uint subClus;
            AssertTrue(FindFatShortEntry(docsBuf, "SUB        ", isFat32, out subClus, out dummyLen), "Find SUB dir");
            byte[] subBuf = ReadFatChainData(io, fatBuf, isFat32, partStart, firstDataSec, bps, clusBytes, subClus, clusBytes);

            uint repClus, repLen;
            AssertTrue(FindFatShortEntry(subBuf, "REPORT  BIN", isFat32, out repClus, out repLen), "Find REPORT.BIN");
            AssertEqual(expectedSubSha, ComputeSha256Hex(ReadFatChainData(io, fatBuf, isFat32, partStart, firstDataSec, bps, clusBytes, repClus, (int)repLen)), "Nested REPORT.BIN SHA-256");
        }

        private static List<uint> AllocateContiguousFatChain(Action<uint, uint> setFat, uint eoc, ref uint cursor, int byteLen, int clusBytes)
        {
            int count = Math.Max(1, (byteLen + clusBytes - 1) / clusBytes);
            var list = new List<uint>(count);
            for (int i = 0; i < count; i++)
                list.Add(cursor++);
            for (int i = 0; i < count - 1; i++)
                setFat(list[i], list[i + 1]);
            setFat(list[count - 1], eoc);
            return list;
        }

        private static void WriteChainBytes(IRawDiskIo io, Func<uint, long> clusToOff, List<uint> chain, int clusBytes, byte[] data)
        {
            int pos = 0;
            for (int i = 0; i < chain.Count; i++)
            {
                byte[] blk = new byte[clusBytes];
                int take = Math.Min(clusBytes, data.Length - pos);
                if (take > 0)
                {
                    Buffer.BlockCopy(data, pos, blk, 0, take);
                    pos += take;
                }
                io.WriteAt(clusToOff(chain[i]), blk);
            }
        }

        private static byte[] ReadFatChainData(IRawDiskIo io, byte[] fatBuf, bool isFat32, long partStart, uint firstDataSec, int bps, int clusBytes, uint startClus, int length)
        {
            byte[] res = new byte[length];
            int pos = 0;
            uint cur = startClus;
            int guard = 0;
            while (cur >= 2u && pos < length && guard++ < 200000)
            {
                long off = partStart + (long)firstDataSec * bps + (long)(cur - 2u) * clusBytes;
                byte[] blk = io.ReadAt(off, clusBytes);
                int take = Math.Min(clusBytes, length - pos);
                Buffer.BlockCopy(blk, 0, res, pos, take);
                pos += take;

                if (isFat32)
                {
                    uint next = BitConverter.ToUInt32(fatBuf, (int)(cur * 4u)) & 0x0FFFFFFFu;
                    if (next >= 0x0FFFFFF8u) break;
                    cur = next;
                }
                else
                {
                    uint next = BitConverter.ToUInt16(fatBuf, (int)(cur * 2u));
                    if (next >= 0xFFF8u) break;
                    cur = next;
                }
            }
            return res;
        }

        private static void WriteFatShortEntry(byte[] dirBuf, ref int offset, string shortName11, byte attr, uint firstClus, uint fileSize, bool isFat32)
        {
            Array.Clear(dirBuf, offset, 32);
            Encoding.ASCII.GetBytes(shortName11.PadRight(11).Substring(0, 11)).CopyTo(dirBuf, offset);
            dirBuf[offset + 11] = attr;
            if (isFat32)
                BitConverter.GetBytes((ushort)(firstClus >> 16)).CopyTo(dirBuf, offset + 20);
            BitConverter.GetBytes((ushort)(firstClus & 0xFFFFu)).CopyTo(dirBuf, offset + 26);
            BitConverter.GetBytes(fileSize).CopyTo(dirBuf, offset + 28);
            offset += 32;
        }

        private static void WriteFatLfnPlusShortEntry(byte[] dirBuf, ref int offset, string longName, string shortName11, byte attr, uint firstClus, uint fileSize, bool isFat32)
        {
            byte[] shortAscii = Encoding.ASCII.GetBytes(shortName11.PadRight(11).Substring(0, 11));
            byte chk = 0;
            for (int i = 0; i < 11; i++)
                chk = (byte)(((chk & 1) != 0 ? 0x80 : 0) + (chk >> 1) + shortAscii[i]);

            string trimmed = longName.Trim();
            if (trimmed.Length > 13) trimmed = trimmed.Substring(0, 13);
            ushort[] u16 = new ushort[13];
            for (int i = 0; i < 13; i++)
            {
                if (i < trimmed.Length) u16[i] = trimmed[i];
                else if (i == trimmed.Length) u16[i] = 0x0000;
                else u16[i] = 0xFFFF;
            }

            Array.Clear(dirBuf, offset, 32);
            dirBuf[offset + 0] = 0x41; // Last LFN entry #1
            for (int i = 0; i < 5; i++) BitConverter.GetBytes(u16[i]).CopyTo(dirBuf, offset + 1 + i * 2);
            dirBuf[offset + 11] = 0x0F; // ATTR_LONG_NAME
            dirBuf[offset + 12] = 0;
            dirBuf[offset + 13] = chk;
            for (int i = 0; i < 6; i++) BitConverter.GetBytes(u16[5 + i]).CopyTo(dirBuf, offset + 14 + i * 2);
            BitConverter.GetBytes((ushort)0).CopyTo(dirBuf, offset + 26);
            for (int i = 0; i < 2; i++) BitConverter.GetBytes(u16[11 + i]).CopyTo(dirBuf, offset + 28 + i * 2);
            offset += 32;

            WriteFatShortEntry(dirBuf, ref offset, shortName11, attr, firstClus, fileSize, isFat32);
        }

        private static bool FindFatShortEntry(byte[] dirBuf, string shortName11, bool isFat32, out uint firstClus, out uint fileSize)
        {
            firstClus = 0;
            fileSize = 0;
            byte[] target = Encoding.ASCII.GetBytes(shortName11.PadRight(11).Substring(0, 11));
            for (int off = 0; off + 32 <= dirBuf.Length; off += 32)
            {
                if (dirBuf[off] == 0x00) break;
                if (dirBuf[off] == 0xE5 || dirBuf[off + 11] == 0x0F) continue;
                bool match = true;
                for (int i = 0; i < 11; i++)
                {
                    if (dirBuf[off + i] != target[i]) { match = false; break; }
                }
                if (match)
                {
                    uint lo = BitConverter.ToUInt16(dirBuf, off + 26);
                    uint hi = isFat32 ? (uint)BitConverter.ToUInt16(dirBuf, off + 20) : 0u;
                    firstClus = (hi << 16) | lo;
                    fileSize = BitConverter.ToUInt32(dirBuf, off + 28);
                    return true;
                }
            }
            return false;
        }

        // =========================================================================
        // Genuine On-Disk exFAT File Populator & Reader (including Benign 0xA1 / 0xE1)
        // =========================================================================

        private sealed class TestFileSpec
        {
            public string Name;
            public byte[] Data;
            public bool PlaceAtTail;
            public bool UseFatChain;

            public TestFileSpec(string name, byte[] data, bool placeAtTail, bool useFatChain)
            {
                Name = name;
                Data = data;
                PlaceAtTail = placeAtTail;
                UseFatChain = useFatChain;
            }
        }

        private static void PopulateExFatTestFiles(
            IRawDiskIo io,
            long partStart,
            long partLen,
            TestFileSpec[] files,
            bool injectBenignVendorEntries,
            bool injectBadClusterOwnedBenign)
        {
            byte[] bs = io.ReadAt(partStart, 512);
            int sec = 1 << bs[0x6C];
            int spc = 1 << bs[0x6D];
            int clusBytes = sec * spc;
            uint fatOffSec = BitConverter.ToUInt32(bs, 0x50);
            uint fatLenSec = BitConverter.ToUInt32(bs, 0x54);
            uint heapOffSec = BitConverter.ToUInt32(bs, 0x58);
            uint clusterCount = BitConverter.ToUInt32(bs, 0x5C);
            uint rootClus = BitConverter.ToUInt32(bs, 0x60);

            Func<uint, long> clusOff = delegate(uint c)
            {
                return partStart + ((long)heapOffSec + (long)(c - 2u) * spc) * sec;
            };

            byte[] rootBuf = io.ReadAt(clusOff(rootClus), clusBytes);
            uint bmpClus = 2u;
            ulong bmpLen = 0;
            int rCursor = 0;
            while (rCursor + 32 <= rootBuf.Length && rootBuf[rCursor] != 0x00)
            {
                if (rootBuf[rCursor] == 0x81)
                {
                    bmpClus = BitConverter.ToUInt32(rootBuf, rCursor + 20);
                    bmpLen = BitConverter.ToUInt64(rootBuf, rCursor + 24);
                }
                rCursor += 32;
            }

            int bmpReadLen = (int)Math.Max((ulong)clusBytes, ((bmpLen + (ulong)clusBytes - 1UL) / (ulong)clusBytes) * (ulong)clusBytes);
            byte[] bmp = io.ReadAt(clusOff(bmpClus), bmpReadLen);
            byte[] fat = io.ReadAt(partStart + (long)fatOffSec * sec, (int)(fatLenSec * (uint)sec));

            Func<uint, bool> isAlloc = delegate(uint c)
            {
                uint bit = c - 2u;
                return (bmp[bit >> 3] & (1 << (int)(bit & 7))) != 0;
            };
            Action<uint> markAlloc = delegate(uint c)
            {
                uint bit = c - 2u;
                bmp[bit >> 3] |= (byte)(1 << (int)(bit & 7));
            };

            if (injectBenignVendorEntries && rCursor + 32 <= rootBuf.Length)
            {
                // Standalone Benign Primary 0xA1 (SecondaryCount == 0, GeneralPrimaryFlags @ +4 == 0, CustomDefined @ +6..19)
                Array.Clear(rootBuf, rCursor, 32);
                rootBuf[rCursor + 0] = 0xA1;
                rootBuf[rCursor + 1] = 0; // SecondaryCount = 0
                Encoding.ASCII.GetBytes("VNDR_META").CopyTo(rootBuf, rCursor + 6);
                ushort csum = ComputeExFatEntrySetChecksum(rootBuf, rCursor, 1);
                BitConverter.GetBytes(csum).CopyTo(rootBuf, rCursor + 2);
                rCursor += 32;
            }

            uint frontSearch = rootClus + 1u;
            uint tailCursor = clusterCount + 1u;

            for (int f = 0; f < files.Length; f++)
            {
                TestFileSpec spec = files[f];
                int nClus = Math.Max(1, (spec.Data.Length + clusBytes - 1) / clusBytes);
                var chain = new List<uint>(nClus);

                if (!spec.PlaceAtTail)
                {
                    while (chain.Count < nClus && frontSearch <= clusterCount + 1u)
                    {
                        if (!isAlloc(frontSearch))
                        {
                            markAlloc(frontSearch);
                            chain.Add(frontSearch);
                        }
                        frontSearch++;
                    }
                }
                else
                {
                    uint startTail = tailCursor - (uint)nClus - 2u;
                    for (uint c = startTail; chain.Count < nClus && c <= clusterCount + 1u; c++)
                    {
                        if (!isAlloc(c))
                        {
                            markAlloc(c);
                            chain.Add(c);
                        }
                    }
                    tailCursor = startTail - 2u;
                }

                for (int i = 0; i < chain.Count; i++)
                {
                    byte[] cData = new byte[clusBytes];
                    int take = Math.Min(clusBytes, spec.Data.Length - i * clusBytes);
                    if (take > 0) Buffer.BlockCopy(spec.Data, i * clusBytes, cData, 0, take);
                    io.WriteAt(clusOff(chain[i]), cData);

                    if (spec.UseFatChain)
                    {
                        uint nextVal = (i == chain.Count - 1) ? 0xFFFFFFFFu : chain[i + 1];
                        BitConverter.GetBytes(nextVal).CopyTo(fat, (int)(chain[i] * 4u));
                    }
                    else
                    {
                        BitConverter.GetBytes(0u).CopyTo(fat, (int)(chain[i] * 4u));
                    }
                }

                int nameEntries = (spec.Name.Length + 14) / 15;
                int extraVendorSec = (injectBenignVendorEntries && f == 0) ? 1 : 0;
                int secCount = 1 + nameEntries + extraVendorSec;
                int setStart = rCursor;
                Array.Clear(rootBuf, setStart, (1 + secCount) * 32);

                // 0x85 File Directory Entry
                rootBuf[setStart + 0] = 0x85;
                rootBuf[setStart + 1] = (byte)secCount;
                BitConverter.GetBytes((ushort)0x0020).CopyTo(rootBuf, setStart + 4); // Archive

                // 0xC0 Stream Extension Entry
                int stOff = setStart + 32;
                rootBuf[stOff + 0] = 0xC0;
                rootBuf[stOff + 1] = spec.UseFatChain ? (byte)0x01 : (byte)0x03; // AllocationPossible | (NoFatChain=0x02)
                rootBuf[stOff + 3] = (byte)spec.Name.Length;
                BitConverter.GetBytes(ComputeExFatNameHash(spec.Name)).CopyTo(rootBuf, stOff + 4);
                BitConverter.GetBytes((ulong)spec.Data.Length).CopyTo(rootBuf, stOff + 8);  // ValidDataLength
                BitConverter.GetBytes(chain[0]).CopyTo(rootBuf, stOff + 20);
                BitConverter.GetBytes((ulong)spec.Data.Length).CopyTo(rootBuf, stOff + 24); // DataLength

                // 0xC1 File Name Entries
                for (int n = 0; n < nameEntries; n++)
                {
                    int fnOff = stOff + 32 + n * 32;
                    rootBuf[fnOff + 0] = 0xC1;
                    rootBuf[fnOff + 1] = 0;
                    int charsInSlot = Math.Min(15, spec.Name.Length - n * 15);
                    for (int ch = 0; ch < charsInSlot; ch++)
                        BitConverter.GetBytes((ushort)spec.Name[n * 15 + ch]).CopyTo(rootBuf, fnOff + 2 + ch * 2);
                }

                // Optional 0xE1 Vendor-Specific Benign Secondary Entry (no cluster allocation bit)
                if (extraVendorSec > 0)
                {
                    int vOff = stOff + 32 + nameEntries * 32;
                    rootBuf[vOff + 0] = 0xE1;
                    rootBuf[vOff + 1] = 0x00; // AllocationPossible == 0
                    Encoding.ASCII.GetBytes("VENDOR_EXT_TAG").CopyTo(rootBuf, vOff + 4);
                }

                ushort entryCsum = ComputeExFatEntrySetChecksum(rootBuf, setStart, 1 + secCount);
                BitConverter.GetBytes(entryCsum).CopyTo(rootBuf, setStart + 2);
                rCursor += (1 + secCount) * 32;
            }

            io.WriteAt(clusOff(bmpClus), bmp);
            io.WriteAt(partStart + (long)fatOffSec * sec, fat);
            io.WriteAt(clusOff(rootClus), rootBuf);
            io.Flush();
        }

        private static void InjectExFatClusterOwningBenignPrimary(IRawDiskIo io, long partStart)
        {
            byte[] bs = io.ReadAt(partStart, 512);
            int sec = 1 << bs[0x6C];
            int spc = 1 << bs[0x6D];
            int clusBytes = sec * spc;
            uint heapOffSec = BitConverter.ToUInt32(bs, 0x58);
            uint rootClus = BitConverter.ToUInt32(bs, 0x60);
            long rootByteOff = partStart + ((long)heapOffSec + (long)(rootClus - 2u) * spc) * sec;

            byte[] rootBuf = io.ReadAt(rootByteOff, clusBytes);
            int cur = 0;
            while (cur + 32 <= rootBuf.Length && rootBuf[cur] != 0x00)
                cur += 32;

            Array.Clear(rootBuf, cur, 32);
            rootBuf[cur + 0] = 0xA2; // Unrecognized Benign Primary
            rootBuf[cur + 1] = 0;    // SecondaryCount = 0
            rootBuf[cur + 4] = 0x01; // GeneralPrimaryFlags (+4): AllocationPossible = 1!
            BitConverter.GetBytes(50u).CopyTo(rootBuf, cur + 20);      // FirstCluster = 50
            BitConverter.GetBytes(4096UL).CopyTo(rootBuf, cur + 24);   // DataLength = 4096
            ushort chk = ComputeExFatEntrySetChecksum(rootBuf, cur, 1);
            BitConverter.GetBytes(chk).CopyTo(rootBuf, cur + 2);
            io.WriteAt(rootByteOff, rootBuf);
            io.Flush();
        }

        private static byte[] ReadExFatTestFile(IRawDiskIo io, long partStart, long partLen, string targetName)
        {
            byte[] bs = io.ReadAt(partStart, 512);
            int sec = 1 << bs[0x6C];
            int spc = 1 << bs[0x6D];
            int clusBytes = sec * spc;
            uint fatOffSec = BitConverter.ToUInt32(bs, 0x50);
            uint fatLenSec = BitConverter.ToUInt32(bs, 0x54);
            uint heapOffSec = BitConverter.ToUInt32(bs, 0x58);
            uint rootClus = BitConverter.ToUInt32(bs, 0x60);

            long rootOff = partStart + ((long)heapOffSec + (long)(rootClus - 2u) * spc) * sec;
            byte[] rootBuf = io.ReadAt(rootOff, clusBytes);
            byte[] fat = io.ReadAt(partStart + (long)fatOffSec * sec, (int)(fatLenSec * (uint)sec));

            for (int pos = 0; pos + 64 <= rootBuf.Length; pos += 32)
            {
                if (rootBuf[pos] == 0x00) break;
                if (rootBuf[pos] != 0x85) continue;
                int secCnt = rootBuf[pos + 1];
                if (pos + (1 + secCnt) * 32 > rootBuf.Length || rootBuf[pos + 32] != 0xC0) continue;

                byte flags = rootBuf[pos + 33];
                bool noFatChain = (flags & 0x02) != 0;
                uint firstClus = BitConverter.ToUInt32(rootBuf, pos + 32 + 20);
                int dataLen = (int)BitConverter.ToUInt64(rootBuf, pos + 32 + 24);

                var sb = new StringBuilder();
                for (int s = 2; s <= secCnt; s++)
                {
                    int fnOff = pos + s * 32;
                    if (rootBuf[fnOff] != 0xC1) continue;
                    for (int c = 0; c < 15; c++)
                    {
                        ushort ch = BitConverter.ToUInt16(rootBuf, fnOff + 2 + c * 2);
                        if (ch == 0) break;
                        sb.Append((char)ch);
                    }
                }
                if (!string.Equals(sb.ToString(), targetName, StringComparison.OrdinalIgnoreCase))
                    continue;

                byte[] result = new byte[dataLen];
                int written = 0;
                uint cur = firstClus;
                while (written < dataLen && cur >= 2u)
                {
                    long cOff = partStart + ((long)heapOffSec + (long)(cur - 2u) * spc) * sec;
                    byte[] cBuf = io.ReadAt(cOff, clusBytes);
                    int take = Math.Min(clusBytes, dataLen - written);
                    Buffer.BlockCopy(cBuf, 0, result, written, take);
                    written += take;
                    if (written >= dataLen) break;

                    if (noFatChain)
                        cur++;
                    else
                    {
                        uint next = BitConverter.ToUInt32(fat, (int)(cur * 4u));
                        if (next >= 0xFFFFFFF8u) break;
                        cur = next;
                    }
                }
                return result;
            }
            throw new FileNotFoundException("exFAT test file not found: " + targetName);
        }

        private static ushort ComputeExFatEntrySetChecksum(byte[] buf, int offset, int entryCount)
        {
            ushort sum = 0;
            int totalBytes = entryCount * 32;
            for (int i = 0; i < totalBytes; i++)
            {
                if (i == 2 || i == 3) continue;
                sum = (ushort)(((sum << 15) | (sum >> 1)) + buf[offset + i]);
            }
            return sum;
        }

        private static ushort ComputeExFatNameHash(string name)
        {
            string upper = name.ToUpperInvariant();
            ushort hash = 0;
            for (int i = 0; i < upper.Length; i++)
            {
                ushort ch = upper[i];
                byte b0 = (byte)(ch & 0xFF);
                byte b1 = (byte)(ch >> 8);
                hash = (ushort)(((hash << 15) | (hash >> 1)) + b0);
                hash = (ushort)(((hash << 15) | (hash >> 1)) + b1);
            }
            return hash;
        }

        // =========================================================================
        // Multi-Group Ext4 Advanced Inode Injector (Group 1, Sparse, Unwritten, Inline)
        // =========================================================================

        private static void InjectExt4AdvancedTestFiles(
            DiskInfo disk,
            PartitionEntry part,
            byte[] g1Payload,
            byte[] spBlk0,
            byte[] spBlk3,
            byte[] inlineBytes)
        {
            byte[] head = RawDiskEngine.ReadBytes(disk, part.StartingOffset, 4096);
            byte[] sb = new byte[1024];
            Array.Copy(head, 1024, sb, 0, 1024);

            uint blocksPerGroup = BitConverter.ToUInt32(sb, 0x20);
            uint inodesPerGroup = BitConverter.ToUInt32(sb, 0x28);
            uint csumSeed = BitConverter.ToUInt32(sb, 0x270);
            int blockSize = 4096;

            byte[] gdt = RawDiskEngine.ReadBytes(disk, part.StartingOffset + 4096, 4096);

            // Group 0 metadata locations
            uint g0BlkBmp = BitConverter.ToUInt32(gdt, 0x00);
            uint g0InoBmp = BitConverter.ToUInt32(gdt, 0x04);
            uint g0InoTbl = BitConverter.ToUInt32(gdt, 0x08);

            // Group 1 metadata locations
            uint g1BlkBmp = BitConverter.ToUInt32(gdt, 32 + 0x00);
            uint g1InoBmp = BitConverter.ToUInt32(gdt, 32 + 0x04);
            uint g1InoTbl = BitConverter.ToUInt32(gdt, 32 + 0x08);

            byte[] g0BBmp = RawDiskEngine.ReadBytes(disk, part.StartingOffset + (long)g0BlkBmp * blockSize, blockSize);
            byte[] g0IBmp = RawDiskEngine.ReadBytes(disk, part.StartingOffset + (long)g0InoBmp * blockSize, blockSize);
            byte[] g1BBmp = RawDiskEngine.ReadBytes(disk, part.StartingOffset + (long)g1BlkBmp * blockSize, blockSize);
            byte[] g1IBmp = RawDiskEngine.ReadBytes(disk, part.StartingOffset + (long)g1InoBmp * blockSize, blockSize);

            // 1. Allocate Group 1 Inode (ino = inodesPerGroup + 3, 0-based index 2 in Group 1) & 2 data blocks in Group 1
            uint g1InoNum = inodesPerGroup + 3u;
            g1IBmp[0] |= (1 << 2);
            uint g1RelBlk = FindAndClaimFreeExtBits(g1BBmp, 2);
            uint g1AbsBlk = blocksPerGroup + g1RelBlk;
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g1AbsBlk * blockSize, g1Payload);

            byte[] g1Inode = new byte[256];
            BitConverter.GetBytes((ushort)0x81A4).CopyTo(g1Inode, 0x00); // S_IFREG | 0644
            BitConverter.GetBytes((uint)g1Payload.Length).CopyTo(g1Inode, 0x04);
            BitConverter.GetBytes((ushort)1).CopyTo(g1Inode, 0x1A);      // i_links_count = 1
            BitConverter.GetBytes(16u).CopyTo(g1Inode, 0x1C);            // i_blocks_lo (512B sectors)
            BitConverter.GetBytes(0x80000u).CopyTo(g1Inode, 0x20);       // EXT4_EXTENTS_FL
            BitConverter.GetBytes((ushort)32).CopyTo(g1Inode, 0x80);     // i_extra_isize
            // Extent header + 1 extent (ee_block=0, ee_len=2, ee_start_lo=g1AbsBlk)
            BitConverter.GetBytes((ushort)0xF30A).CopyTo(g1Inode, 0x28);
            BitConverter.GetBytes((ushort)1).CopyTo(g1Inode, 0x2A);
            BitConverter.GetBytes((ushort)4).CopyTo(g1Inode, 0x2C);
            BitConverter.GetBytes(0u).CopyTo(g1Inode, 0x34);
            BitConverter.GetBytes((ushort)2).CopyTo(g1Inode, 0x38);
            BitConverter.GetBytes(g1AbsBlk).CopyTo(g1Inode, 0x3C);
            StampExt4InodeChecksum(csumSeed, g1InoNum, g1Inode);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g1InoTbl * blockSize + 2L * 256L, g1Inode);

            // 2. Allocate Group 0 Inode #12 for sparse_unwritten.bin (3 physical blocks: blk0='A', blkUnw=0xCC unwritten, blk3='Z')
            uint spInoNum = 12u;
            g0IBmp[1] |= (1 << 3); // bit 11 (0-based for inode 12)
            uint spStartBlk = FindAndClaimFreeExtBits(g0BBmp, 3);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)spStartBlk * blockSize, spBlk0);
            byte[] dirtyUnwritten = new byte[blockSize];
            for (int i = 0; i < blockSize; i++) dirtyUnwritten[i] = 0xCC; // Non-zero stale bytes on disk!
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)(spStartBlk + 1u) * blockSize, dirtyUnwritten);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)(spStartBlk + 2u) * blockSize, spBlk3);

            byte[] spInode = new byte[256];
            BitConverter.GetBytes((ushort)0x81A4).CopyTo(spInode, 0x00);
            BitConverter.GetBytes(16384u).CopyTo(spInode, 0x04);
            BitConverter.GetBytes((ushort)1).CopyTo(spInode, 0x1A);
            BitConverter.GetBytes(24u).CopyTo(spInode, 0x1C);
            BitConverter.GetBytes(0x80000u).CopyTo(spInode, 0x20); // EXT4_EXTENTS_FL
            BitConverter.GetBytes((ushort)32).CopyTo(spInode, 0x80);
            BitConverter.GetBytes((ushort)0xF30A).CopyTo(spInode, 0x28);
            BitConverter.GetBytes((ushort)3).CopyTo(spInode, 0x2A); // eh_entries = 3 (ee_block 1 is omitted -> sparse hole!)
            BitConverter.GetBytes((ushort)4).CopyTo(spInode, 0x2C);
            // Extent 0: ee_block=0, ee_len=1 (initialized), start=spStartBlk
            BitConverter.GetBytes(0u).CopyTo(spInode, 0x34);
            BitConverter.GetBytes((ushort)1).CopyTo(spInode, 0x38);
            BitConverter.GetBytes(spStartBlk).CopyTo(spInode, 0x3C);
            // Extent 1: ee_block=2 (skips block 1 = sparse hole!), ee_len=0x8001 (UNWRITTEN len=1!), start=spStartBlk+1
            BitConverter.GetBytes(2u).CopyTo(spInode, 0x40);
            BitConverter.GetBytes((ushort)0x8001).CopyTo(spInode, 0x44);
            BitConverter.GetBytes(spStartBlk + 1u).CopyTo(spInode, 0x48);
            // Extent 2: ee_block=3, ee_len=1 (initialized), start=spStartBlk+2
            BitConverter.GetBytes(3u).CopyTo(spInode, 0x4C);
            BitConverter.GetBytes((ushort)1).CopyTo(spInode, 0x50);
            BitConverter.GetBytes(spStartBlk + 2u).CopyTo(spInode, 0x54);
            StampExt4InodeChecksum(csumSeed, spInoNum, spInode);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g0InoTbl * blockSize + 11L * 256L, spInode);

            // 3. Allocate Group 0 Inode #13 for inline_note.txt (EXT4_INLINE_DATA_FL = 0x10000000)
            uint inlInoNum = 13u;
            g0IBmp[1] |= (1 << 4); // bit 12 (0-based for inode 13)
            byte[] inlInode = new byte[256];
            BitConverter.GetBytes((ushort)0x81A4).CopyTo(inlInode, 0x00);
            BitConverter.GetBytes((uint)inlineBytes.Length).CopyTo(inlInode, 0x04);
            BitConverter.GetBytes((ushort)1).CopyTo(inlInode, 0x1A);
            BitConverter.GetBytes(0x10000000u).CopyTo(inlInode, 0x20); // EXT4_INLINE_DATA_FL
            BitConverter.GetBytes((ushort)32).CopyTo(inlInode, 0x80);
            Buffer.BlockCopy(inlineBytes, 0, inlInode, 0x28, Math.Min(60, inlineBytes.Length));
            StampExt4InodeChecksum(csumSeed, inlInoNum, inlInode);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g0InoTbl * blockSize + 12L * 256L, inlInode);

            // 4. Add all 3 directory entries to Root Directory (Inode #2) and re-stamp 0xDE dir_csum tail!
            byte[] rootIno = RawDiskEngine.ReadBytes(disk, part.StartingOffset + (long)g0InoTbl * blockSize + 256L, 256);
            uint rootDirBlk = BitConverter.ToUInt32(rootIno, 0x3C);
            byte[] rootDir = new byte[blockSize];
            WriteTestExt4DirBlock(rootDir, 2u, csumSeed, new[]
            {
                new Ext4TestDirEntry(2u, 2, "."),
                new Ext4TestDirEntry(2u, 2, ".."),
                new Ext4TestDirEntry(11u, 2, "lost+found"),
                new Ext4TestDirEntry(g1InoNum, 1, "group1_large.bin"),
                new Ext4TestDirEntry(spInoNum, 1, "sparse_unwritten.bin"),
                new Ext4TestDirEntry(inlInoNum, 1, "inline_note.txt")
            });
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)rootDirBlk * blockSize, rootDir);

            // 5. Write updated Group 0 & Group 1 Bitmaps + recompute GDT bitmap & descriptor CRC32Cs (plus Group 1 backup GDT!)
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g0BlkBmp * blockSize, g0BBmp);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g0InoBmp * blockSize, g0IBmp);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g1BlkBmp * blockSize, g1BBmp);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)g1InoBmp * blockSize, g1IBmp);

            UpdateExt4GroupCsums(gdt, 0, csumSeed, g0BBmp, g0IBmp, blocksPerGroup, inodesPerGroup);
            UpdateExt4GroupCsums(gdt, 1, csumSeed, g1BBmp, g1IBmp, blocksPerGroup, inodesPerGroup);

            RawDiskEngine.WriteBytes(disk, part.StartingOffset + blockSize, gdt);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + (long)blocksPerGroup * blockSize + blockSize, gdt);
        }

        private static uint FindAndClaimFreeExtBits(byte[] bmp, int count)
        {
            int maxBits = bmp.Length * 8;
            for (int start = 0; start + count <= maxBits; start++)
            {
                bool free = true;
                for (int k = 0; k < count; k++)
                {
                    int b = start + k;
                    if ((bmp[b >> 3] & (1 << (b & 7))) != 0) { free = false; break; }
                }
                if (free)
                {
                    for (int k = 0; k < count; k++)
                    {
                        int b = start + k;
                        bmp[b >> 3] |= (byte)(1 << (b & 7));
                    }
                    return (uint)start;
                }
            }
            throw new InvalidOperationException("No contiguous free Ext4 blocks in bitmap.");
        }

        private static void StampExt4InodeChecksum(uint csumSeed, uint inoNum, byte[] inode256)
        {
            uint crc = RawDiskEngine.ComputeExt4InodeCsum(csumSeed, inoNum, inode256, 0, 256);
            BitConverter.GetBytes((ushort)(crc & 0xFFFFu)).CopyTo(inode256, 0x7C);
            BitConverter.GetBytes((ushort)(crc >> 16)).CopyTo(inode256, 0x82);
        }

        private static void UpdateExt4GroupCsums(byte[] gdt, int g, uint csumSeed, byte[] bBmp, byte[] iBmp, uint blocksPerGroup, uint inodesPerGroup)
        {
            int dOff = g * 32;
            uint bCrc = Crc32C.UpdateRaw(csumSeed, bBmp, 0, (int)(blocksPerGroup / 8u));
            uint iCrc = Crc32C.UpdateRaw(csumSeed, iBmp, 0, (int)(inodesPerGroup / 8u));
            BitConverter.GetBytes((ushort)(bCrc & 0xFFFFu)).CopyTo(gdt, dOff + 0x18);
            BitConverter.GetBytes((ushort)(iCrc & 0xFFFFu)).CopyTo(gdt, dOff + 0x1A);
            ushort gdCrc = RawDiskEngine.ComputeExt4GroupDescCsum(csumSeed, (uint)g, gdt, dOff, 32);
            BitConverter.GetBytes(gdCrc).CopyTo(gdt, dOff + 0x1E);
        }

        private delegate void PutBtrfsItemDelegate(int idx, ulong objId, byte kType, ulong kOff, byte[] payload);

        private struct Ext4TestDirEntry
        {
            public readonly uint Inode;
            public readonly byte FileType;
            public readonly string Name;

            public Ext4TestDirEntry(uint inode, byte fileType, string name)
            {
                Inode = inode;
                FileType = fileType;
                Name = name;
            }
        }

        private static void WriteTestExt4DirBlock(byte[] buf, uint dirIno, uint csumSeed, Ext4TestDirEntry[] entries)
        {
            int limit = buf.Length - 12;
            int pos = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                byte[] nb = Encoding.UTF8.GetBytes(entries[i].Name);
                int minRec = ((8 + nb.Length + 3) / 4) * 4;
                ushort recLen = (i == entries.Length - 1) ? (ushort)(limit - pos) : (ushort)minRec;
                BitConverter.GetBytes(entries[i].Inode).CopyTo(buf, pos + 0);
                BitConverter.GetBytes(recLen).CopyTo(buf, pos + 4);
                buf[pos + 6] = (byte)nb.Length;
                buf[pos + 7] = entries[i].FileType;
                Buffer.BlockCopy(nb, 0, buf, pos + 8, nb.Length);
                pos += recLen;
            }
            int tail = buf.Length - 12;
            BitConverter.GetBytes((ushort)12).CopyTo(buf, tail + 4);
            buf[tail + 7] = 0xDE;
            uint crc = Crc32C.UpdateRawUInt32LE(csumSeed, dirIno);
            crc = Crc32C.UpdateRawUInt32LE(crc, 0u);
            crc = Crc32C.UpdateRaw(crc, buf, 0, tail);
            BitConverter.GetBytes(crc).CopyTo(buf, tail + 8);
        }

        // =========================================================================
        // Foreign Decompressor Test Vector Builders (Zlib, LZVN, LZFSE bvx2, LZO1X, Zstd)
        // =========================================================================

        private static byte[] BuildZlibWithSectorPadding(byte[] plain, int trailingZeroPad)
        {
            byte[] deflateRaw;
            using (var ms = new MemoryStream())
            {
                using (var ds = new DeflateStream(ms, CompressionMode.Compress, true))
                {
                    ds.Write(plain, 0, plain.Length);
                }
                deflateRaw = ms.ToArray();
            }

            uint adler = ForeignFsDecompressors.ComputeAdler32(plain, 0, plain.Length);
            byte[] res = new byte[2 + deflateRaw.Length + 4 + trailingZeroPad];
            res[0] = 0x78;
            res[1] = 0x9C;
            Buffer.BlockCopy(deflateRaw, 0, res, 2, deflateRaw.Length);
            int aOff = 2 + deflateRaw.Length;
            res[aOff + 0] = (byte)(adler >> 24);
            res[aOff + 1] = (byte)((adler >> 16) & 0xFF);
            res[aOff + 2] = (byte)((adler >> 8) & 0xFF);
            res[aOff + 3] = (byte)(adler & 0xFF);
            return res;
        }

        private static byte[] BuildLzvnTestVector(out byte[] expected)
        {
            // Literal 20 bytes ("AppleLzvnCodecCheck!") via 0xE0 (20-16=4)
            // + sml_d match (L=0, M=10, D=20): opc = (0<<6) | ((10-3)<<3) | 0 = 0x38, byte1 = 20
            // + lrg_m dPrev match (M=20): opc = 0xF0, byte1 = 4 (20-16=4)
            // + sml_l literal 4 bytes ("_END"): opc = 0xE4
            // + EOS: 0x06
            byte[] lit20 = Encoding.ASCII.GetBytes("AppleLzvnCodecCheck!");
            byte[] tail4 = Encoding.ASCII.GetBytes("_END");

            using (var exp = new MemoryStream())
            {
                exp.Write(lit20, 0, 20);
                exp.Write(lit20, 0, 10);
                exp.Write(lit20, 10, 10);
                exp.Write(lit20, 0, 10);
                exp.Write(tail4, 0, 4);
                expected = exp.ToArray();
            }

            using (var stm = new MemoryStream())
            {
                stm.WriteByte(0xE0);
                stm.WriteByte(4);
                stm.Write(lit20, 0, 20);

                stm.WriteByte(0x38); // L=0, M=10, low3=0 (sml_d)
                stm.WriteByte(20);   // D=20 (sets dPrev=20)

                stm.WriteByte(0xF0); // lrg_m using dPrev=20, M=20
                stm.WriteByte(4);

                stm.WriteByte(0xE4); // sml_l 4 bytes
                stm.Write(tail4, 0, 4);

                stm.WriteByte(0x06); // EOS
                return stm.ToArray();
            }
        }

        private static byte[] BuildLzfseUncompressedAndLzvnStream(byte[] rawBlock, byte[] lzvnPayload, int lzvnRawBytes)
        {
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                // 'bvx-' uncompressed block
                bw.Write(0x2D787662u);
                bw.Write((uint)rawBlock.Length);
                bw.Write(rawBlock);

                // 'bvxn' LZVN block
                bw.Write(0x6E787662u);
                bw.Write((uint)lzvnRawBytes);
                bw.Write((uint)lzvnPayload.Length);
                bw.Write(lzvnPayload);

                // 'bvx$' EOS
                bw.Write(0x24787662u);
                return ms.ToArray();
            }
        }

        /// <summary>
        /// Constructs a genuine Apple <c>bvx2</c> FSE-compressed LZFSE stream from scratch (matching <c>lzfse_fse.c</c>):
        /// encodes 8 literals (<c>'A'</c>) + 1 match (<c>L=8, M=24, D=8</c>) = 32 bytes of <c>'A'</c>,
        /// using single-symbol FSE tables (0 bits per symbol transition!) and exact <c>packed_fields</c> header bit-packing.
        /// </summary>
        private static byte[] BuildGenuineLzfseBvx2TestStream(out byte[] expected)
        {
            expected = new byte[32];
            for (int i = 0; i < 32; i++) expected[i] = (byte)'A';

            // Frequencies summing to exact FSE table sizes:
            //   L table (20 syms, sum=64):   sym 8 -> freq 64
            //   M table (20 syms, sum=64):   sym 17 (base 24, extra 5 bits = 0) -> freq 64
            //   D table (64 syms, sum=256):  sym 6  (base 8,  extra 1 bit  = 0) -> freq 256
            //   Lit table (256 syms, sum=1024): sym 65 ('A') -> freq 1024
            ushort[] lFreq = new ushort[20]; lFreq[8] = 64;
            ushort[] mFreq = new ushort[20]; mFreq[17] = 64;
            ushort[] dFreq = new ushort[64]; dFreq[6] = 256;
            ushort[] litFreq = new ushort[256]; litFreq[65] = 1024;

            byte[] freqPayload = EncodeLzfseV2FreqTables(lFreq, mFreq, dFreq, litFreq);
            uint headerSize = (uint)(32 + freqPayload.Length);

            // Literal bitstream: 1 byte (0x00), literal_bits = -7 -> (literal_bits + 7) = 0, states 0,0,0,0 -> emits 8 'A's with 0 bits consumed!
            byte[] litPayload = new byte[1] { 0x00 };
            // LMD bitstream: 1 byte (0x00), lmd_bits = -1 -> (lmd_bits + 7) = 6 (6 valid bits in byte 0 = 0 L_extra + 5 M_extra + 1 D_extra = 6 bits == 0!)
            byte[] lmdPayload = new byte[1] { 0x00 };

            ulong nLiterals = 8UL;
            ulong nLitPayloadBytes = 1UL;
            ulong nMatches = 1UL;
            ulong litBitsEnc = 0UL; // (-7 + 7)

            ulong pf0 = nLiterals | (nLitPayloadBytes << 20) | (nMatches << 40) | (litBitsEnc << 60);
            ulong pf1 = (1UL << 40) | (6UL << 60); // states=0, n_lmd_payload_bytes=1, lmd_bits=(-1 + 7)=6
            ulong pf2 = (ulong)headerSize;         // l_state=0, m_state=0, d_state=0

            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(0x32787662u);      // 'bvx2'
                bw.Write(32u);              // n_raw_bytes = 32
                bw.Write(pf0);
                bw.Write(pf1);
                bw.Write(pf2);
                bw.Write(freqPayload);
                bw.Write(litPayload);
                bw.Write(lmdPayload);
                bw.Write(0x24787662u);      // 'bvx$'
                return ms.ToArray();
            }
        }

        private static byte[] EncodeLzfseV2FreqTables(ushort[] lF, ushort[] mF, ushort[] dF, ushort[] litF)
        {
            var all = new List<ushort>(360);
            all.AddRange(lF);
            all.AddRange(mF);
            all.AddRange(dF);
            all.AddRange(litF);

            var bits = new List<byte>();
            ulong acc = 0UL;
            int nb = 0;

            Action<uint, int> putBits = delegate(uint val, int count)
            {
                acc |= ((ulong)val << nb);
                nb += count;
                while (nb >= 8)
                {
                    bits.Add((byte)(acc & 0xFFUL));
                    acc >>= 8;
                    nb -= 8;
                }
            };

            for (int i = 0; i < all.Count; i++)
            {
                ushort v = all[i];
                if (v == 0) putBits(0u, 2);                       // low 2 bits 00 -> 0
                else if (v == 1) putBits(2u, 2);                  // low 2 bits 10 -> 1
                else if (v >= 24)
                {
                    // 14-bit code: low 4 bits = 1111 (0x0F), upper 10 bits = (v - 24)
                    uint code14 = 0x0Fu | ((uint)(v - 24) << 4);
                    putBits(code14, 14);
                }
                else
                {
                    // 8-bit code for 8..23: low 4 bits = 0111 (0x07), upper 4 bits = (v - 8)
                    uint code8 = 0x07u | ((uint)(v - 8) << 4);
                    putBits(code8, 8);
                }
            }
            if (nb > 0)
                bits.Add((byte)(acc & 0xFFUL));

            return bits.ToArray();
        }

        private static byte[] BuildBtrfsPagedLzoTestBlob(out byte[] page0, out byte[] page1)
        {
            page0 = new byte[4096];
            page1 = new byte[4096];
            for (int i = 0; i < 4096; i++)
            {
                page0[i] = (byte)('A' + (i % 4));
                page1[i] = (byte)('W' + (i % 4));
            }

            byte[] c0 = EncodeSimpleLzo1x4kRepeating4(page0);
            byte[] c1 = EncodeSimpleLzo1x4kRepeating4(page1);

            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                int totalEstimate = 4 + (4 + c0.Length) + (4 + c1.Length) + 16;
                bw.Write(0u); // placeholder for total_len

                // Page 0: [4B LE len][c0]
                bw.Write((uint)c0.Length);
                bw.Write(c0);

                // Check Btrfs 4 KiB page boundary rule: if remaining bytes in current 4 KiB sector < 4, pad to 4096!
                int remInPage = 4096 - ((int)ms.Position % 4096);
                if (remInPage < 4)
                {
                    bw.Write(new byte[remInPage]);
                }

                // Page 1: [4B LE len][c1]
                bw.Write((uint)c1.Length);
                bw.Write(c1);

                uint actualTotalLen = (uint)ms.Position;
                // Add trailing zero sector padding to 4096 boundary (just like Btrfs disk_num_bytes!)
                int padTail = (4096 - ((int)ms.Position % 4096)) % 4096;
                if (padTail > 0) bw.Write(new byte[padTail]);

                byte[] blob = ms.ToArray();
                BitConverter.GetBytes(actualTotalLen).CopyTo(blob, 0);
                return blob;
            }
        }

        private static byte[] EncodeSimpleLzo1x4kRepeating4(byte[] page4096)
        {
            // Encodes 4 initial literals (t = 17 + 4 = 21) + M4/M3 match of 4092 bytes at distance 4 + EOF (0x11, 0x00, 0x00)!
            // M3 match: mLen = 4092 -> mLen - 2 = 4090 = 31 + 15*255 + 234 -> [0x20 (32 | 0), 15 zero bytes, 234, le16((4-1)<<2 = 12)]
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(21); // 17 + 4 literals -> gotoFirstLiteralRun
                ms.Write(page4096, 0, 4);

                ms.WriteByte(0x20); // M3 with extended length (mLen & 31 == 0)
                int rem = 4092 - 2 - 31; // 4059
                while (rem >= 255)
                {
                    ms.WriteByte(0);
                    rem -= 255;
                }
                ms.WriteByte((byte)rem);

                int le16 = (4 - 1) << 2; // mDist = 4, trailingLit = 0
                ms.WriteByte((byte)(le16 & 0xFF));
                ms.WriteByte((byte)(le16 >> 8));

                // EOF marker: 0x11, 0x00, 0x00
                ms.WriteByte(0x11);
                ms.WriteByte(0x00);
                ms.WriteByte(0x00);
                return ms.ToArray();
            }
        }

        /// <summary>
        /// Constructs a genuine multi-block RFC 8878 Zstandard frame exercising:
        ///   Block 1: <c>Raw_Block</c> (16 bytes)
        ///   Block 2: <c>RLE_Block</c> (32 bytes of <c>'R'</c>)
        ///   Block 3: <c>Compressed_Block</c> (<c>Last_Block = 1</c>) with 1-stream Huffman-compressed literals
        ///            + FSE RLE sequence tables + backward sequence bitstream + 4-byte xxHash64 content checksum!
        /// </summary>
        private static byte[] BuildGenuineZstdMultiBlockFrame(out byte[] expected)
        {
            byte[] rawPart = Encoding.ASCII.GetBytes("ZstdRawHeader16!"); // 16B
            byte[] rlePart = new byte[32];
            for (int i = 0; i < 32; i++) rlePart[i] = (byte)'R';

            // Compressed_Block output: 4 Huffman-decoded literals ('A','B','A','B') + 1 sequence (LL=4, ML=12, Offset=2 -> repeats "AB" x 6 = 12B) = 16B!
            byte[] compOut = Encoding.ASCII.GetBytes("ABABABABABABABAB"); // 16B

            expected = new byte[rawPart.Length + rlePart.Length + compOut.Length];
            Buffer.BlockCopy(rawPart, 0, expected, 0, 16);
            Buffer.BlockCopy(rlePart, 0, expected, 16, 32);
            Buffer.BlockCopy(compOut, 0, expected, 48, 16);

            // Build Compressed_Block payload:
            // 1) Compressed_Literals_Block (Type = 2, Size_Format = 0 -> 1-stream, RegenSize = 4, CompSize = 4):
            //    Header byte0..2 (24 bits): [Type=2 (2b)] [SizeFmt=0 (2b)] [Regen=4 (10b)] [Comp=4 (10b)]
            //      = 2 | (0 << 2) | (4 << 4) | (4 << 14) = 0x010042 -> LE bytes: 0x42, 0x00, 0x01
            //    Huffman Tree Description (Comp payload = 3B tree + 1B stream = 4B):
            //      headerByte = 128 + (numSyms - 1): symbols 0..65 (66 symbols -> headerByte = 128 + 65 = 193? No, 66 syms = 33 bytes!).
            //      Wait: symbols 'A' (65) and 'B' (66) -> if symbols 0..64 have weight 0, 65 has weight 1 -> last sym 66 gets implied weight 1!
            //      Even cleaner: use literals 0x00 and 0x01 in the Compressed_Block! Then numSyms = 2 (sym 0 weight=1 -> implied sym 1 weight=1)!
            //      Let's use sym 0x00 and sym 0x01 for Compressed_Block so the direct-weight Huffman tree is just 2 bytes: [headerByte = 128 + 0 = 128, byte0 = (1 << 4) = 0x10]!
            compOut = new byte[16];
            for (int i = 0; i < 16; i++) compOut[i] = (byte)(i & 1); // 0,1,0,1,... (4 Huffman literals + 12 match bytes @ offset 2!)
            Buffer.BlockCopy(compOut, 0, expected, 48, 16);

            // Verify canonical Huffman code for weights [w(0)=1, w(1)=1 (implied)]:
            //   sumWeightPowers = 1 + 1 = 2 -> maxBits = 1!
            //   rankCount[1] = 2 -> code(sym 0) = 0 (1 bit), code(sym 1) = 1 (1 bit)!
            //   Backward bitstream for 4 literals [0, 1, 0, 1]:
            //     Read order from MSB below sentinel '1': sym0(0), sym1(1), sym0(0), sym1(1)
            //     Byte = sentinel(1 at bit 4) | (0 << 3) | (1 << 2) | (0 << 1) | (1 << 0) = 0b0001_0101 = 0x15!
            //   Compressed literals payload = [128, 0x10, 0x15] -> 3 bytes!
            //   Literals header (24-bit): 2 | (0 << 2) | (4 << 4) | (3 << 14) = 2 | 0x40 | 0xC000 = 0x00C042 -> [0x42, 0xC0, 0x00]
            //
            // 2) Sequences_Section:
            //   NumSequences = 1 (byte 0x01)
            //   Compression_Modes byte: LL_Mode=1 (RLE, bits 7..6), OF_Mode=1 (RLE, bits 5..4), ML_Mode=1 (RLE, bits 3..2), Reserved=0
            //     = (1 << 6) | (1 << 4) | (1 << 2) = 0x54!
            //   RLE Symbols:
            //     LL symbol = 4 (Literal_Length = 4, 0 extra bits)
            //     OF symbol = 2 (Offset_Code = 2 -> ReadBits(2) -> offsetValue = (1<<2) + extra; for actual offset = 2 without repeat:
            //       Wait: in Zstd RFC 8878, Offset_Value > 3 means real offset = Offset_Value - 3!
            //       So for real offset = 2: Offset_Value = 2 + 3 = 5 = (1 << 2) + 1 -> OF symbol = 2, 2 extra bits = 0b01 = 1!)
            //     ML symbol = 9 (ZstdMLBaseline[9] = 12, 0 extra bits -> Match_Length = 12!)
            //   Sequence Backward Bitstream (1 sequence, RLE tables have AccuracyLog = 0 -> 0 state init bits, 0 state update bits!):
            //     Only extra bits read: ofBits = ReadBits(2) = 1 (0b01), mlBits = 0, llBits = 0!
            //     Byte with sentinel '1' at bit 2 + 2-bit payload 0b01 = 0b0000_0101 = 0x05!
            byte[] compBlockPayload = new byte[]
            {
                0x42, 0xC0, 0x00,       // Compressed_Literals_Block header (1-stream Huffman, Regen=4, Comp=3)
                128, 0x10,              // Direct Huffman weights: 1 stored weight (w[0]=1) -> w[1]=1 implied
                0x15,                   // Backward Huffman bitstream -> [0, 1, 0, 1]
                0x01,                   // NumSequences = 1
                0x54,                   // LL=RLE, OF=RLE, ML=RLE
                4,                      // LL RLE symbol = 4 (LL=4)
                2,                      // OF RLE symbol = 2 (Offset_Value = 4 + 2b extra)
                9,                      // ML RLE symbol = 9 (ML=12)
                0x05                    // Backward sequence bitstream: sentinel(bit2) + ofExtra(01) -> Offset_Value=5 -> offset=2!
            };

            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(0xFD2FB528u); // ZSTD_FRAME_MAGIC
                // FHD: FCS_Flag=0 (bits7..6=0), Single_Segment=1 (bit5=1 -> 1B FCS), Content_Checksum=1 (bit2=1) -> 0x24
                bw.Write((byte)0x24);
                bw.Write((byte)expected.Length); // 1-byte FCS = 64

                // Block 1: Raw_Block (Last=0, Type=0, Size=16) -> bh = (16 << 3) | (0 << 1) | 0 = 128
                WriteUInt24LE(bw, (uint)(rawPart.Length << 3));
                bw.Write(rawPart);

                // Block 2: RLE_Block (Last=0, Type=1, Size=32) -> bh = (32 << 3) | (1 << 1) | 0 = 258
                WriteUInt24LE(bw, (uint)((rlePart.Length << 3) | 2));
                bw.Write((byte)'R');

                // Block 3: Compressed_Block (Last=1, Type=2, Size=compBlockPayload.Length)
                WriteUInt24LE(bw, (uint)((compBlockPayload.Length << 3) | 4 | 1));
                bw.Write(compBlockPayload);

                // 4-byte Content Checksum = low 32 bits of xxHash64(expected, seed=0)
                uint contentChk32 = (uint)(ForeignFsDecompressors.ComputeXxHash64(expected, 0, expected.Length, 0UL) & 0xFFFFFFFFUL);
                bw.Write(contentChk32);

                return ms.ToArray();
            }
        }

        private static void WriteUInt24LE(BinaryWriter bw, uint val)
        {
            bw.Write((byte)(val & 0xFF));
            bw.Write((byte)((val >> 8) & 0xFF));
            bw.Write((byte)((val >> 16) & 0xFF));
        }

        // =========================================================================
        // Foreign Read-Only Filesystem Synthesizers (Btrfs, XFS, APFS, Classic HFS, ISO9660)
        // =========================================================================

        private static void VerifyForeignReadOnlyParsersOnVirtualDisk(string root)
        {
            string imgPath = Path.Combine(root, "s7_foreign_fs.img");
            DiskInfo disk = RawDiskEngine.CreateBlankVirtualDisk(imgPath, 48 * MiB, PartitionTableStyle.GPT, 512);
            disk.DiskNumber = 120;

            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = 120,
                PartitionNumber = 1,
                StartingOffset = 2 * MiB,
                PartitionLength = 8 * MiB,
                FileSystem = FileSystemType.Btrfs,
                GptTypeGuid = GptPartitionTypeGuids.LinuxFilesystem,
                GptPartitionGuid = Guid.NewGuid(),
                PartitionName = "BtrfsTest"
            });
            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = 120,
                PartitionNumber = 2,
                StartingOffset = 10 * MiB,
                PartitionLength = 8 * MiB,
                FileSystem = FileSystemType.XFS,
                GptTypeGuid = GptPartitionTypeGuids.LinuxFilesystem,
                GptPartitionGuid = Guid.NewGuid(),
                PartitionName = "XfsTest"
            });
            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = 120,
                PartitionNumber = 3,
                StartingOffset = 18 * MiB,
                PartitionLength = 8 * MiB,
                FileSystem = FileSystemType.APFS,
                GptTypeGuid = GptPartitionTypeGuids.AppleApfs,
                GptPartitionGuid = Guid.NewGuid(),
                PartitionName = "ApfsTest"
            });
            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = 120,
                PartitionNumber = 4,
                StartingOffset = 26 * MiB,
                PartitionLength = 8 * MiB,
                FileSystem = FileSystemType.HFS,
                GptTypeGuid = GptPartitionTypeGuids.AppleHfs,
                GptPartitionGuid = Guid.NewGuid(),
                PartitionName = "ClassicHfsTest"
            });
            disk.Partitions.Add(new PartitionEntry
            {
                DiskNumber = 120,
                PartitionNumber = 5,
                StartingOffset = 34 * MiB,
                PartitionLength = 8 * MiB,
                Label = "ISO_MULTI",
                FileSystem = FileSystemType.ISO9660,
                GptTypeGuid = GptPartitionTypeGuids.BasicData,
                GptPartitionGuid = Guid.NewGuid(),
                PartitionName = "IsoTest"
            });
            RawDiskEngine.WritePartitionTable(disk);

            byte[] btrfsExpected = WriteMinimalBtrfsWithChunkTreeAndZstd(disk, disk.Partitions[0]);
            byte[] xfsExpected = WriteMinimalXfsWithBmbtAndXd2bTail(disk, disk.Partitions[1]);
            byte[] apfsExpected = WriteMinimalApfsWithFletcher64AndDecmpfs(disk, disk.Partitions[2]);
            byte[] hfsExpected = WriteMinimalClassicHfsVolume(disk, disk.Partitions[3]);
            byte[] isoExpected = WriteMinimalIso9660MultiExtentVolume(disk, disk.Partitions[4]);

            DiskInfo reloaded = RawDiskEngine.LoadVirtualDisk(imgPath, 120);
            AssertEqual(5, reloaded.Partitions.Count, "5 Foreign FS test partitions");

            // 1. Verify Btrfs (non-1:1 CHUNK_TREE + Zstd compressed extent)
            string rep;
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded, reloaded.Partitions[0], false, null, null, out rep), "Btrfs Check: " + rep);
            MountedReadOnlyVolume mBtrfs = ReadOnlyFileSystemMountEngine.MountReadOnly(reloaded, reloaded.Partitions[0], true);
            VirtualFsNode bf = FindChildByName(mBtrfs.RootNode, "zstd_cow.bin");
            AssertNotNull(bf, "Btrfs Zstd file node");
            AssertEqual(ComputeSha256Hex(btrfsExpected), ComputeSha256Hex(ReadOnlyFileSystemMountEngine.ReadFileBytes(reloaded, reloaded.Partitions[0], bf, 65536)), "Btrfs Zstd read SHA-256");

            // 2. Verify XFS (format == 3 BMbt B+tree + XD2B leaf_count tail)
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded, reloaded.Partitions[1], false, null, null, out rep), "XFS Check: " + rep);
            MountedReadOnlyVolume mXfs = ReadOnlyFileSystemMountEngine.MountReadOnly(reloaded, reloaded.Partitions[1], true);
            AssertEqual(1, mXfs.RootNode.Children.Count, "XFS XD2B must stop before leaf_count hash tail");
            VirtualFsNode xf = FindChildByName(mXfs.RootNode, "bmbt_tree.dat");
            AssertNotNull(xf, "XFS BMbt B+tree file node");
            AssertEqual(ComputeSha256Hex(xfsExpected), ComputeSha256Hex(ReadOnlyFileSystemMountEngine.ReadFileBytes(reloaded, reloaded.Partitions[1], xf, 65536)), "XFS BMbt read SHA-256");

            // 3. Verify APFS (Fletcher-64 NXSB + APSB + com.apple.decmpfs LZVN)
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded, reloaded.Partitions[2], false, null, null, out rep), "APFS Check: " + rep);
            MountedReadOnlyVolume mApfs = ReadOnlyFileSystemMountEngine.MountReadOnly(reloaded, reloaded.Partitions[2], true);
            VirtualFsNode af = FindChildByName(mApfs.RootNode, "decmpfs_lzvn.txt");
            AssertNotNull(af, "APFS decmpfs file node");
            AssertEqual(ComputeSha256Hex(apfsExpected), ComputeSha256Hex(ReadOnlyFileSystemMountEngine.ReadFileBytes(reloaded, reloaded.Partitions[2], af, 65536)), "APFS decmpfs LZVN SHA-256");

            // 4. Verify Classic HFS ('BD' MDB + Catalog B-tree)
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded, reloaded.Partitions[3], false, null, null, out rep), "Classic HFS Check: " + rep);
            MountedReadOnlyVolume mHfs = ReadOnlyFileSystemMountEngine.MountReadOnly(reloaded, reloaded.Partitions[3], true);
            VirtualFsNode hf = FindChildByName(mHfs.RootNode, "MacReadMe.txt");
            AssertNotNull(hf, "Classic HFS file node");
            AssertEqual(ComputeSha256Hex(hfsExpected), ComputeSha256Hex(ReadOnlyFileSystemMountEngine.ReadFileBytes(reloaded, reloaded.Partitions[3], hf, 65536)), "Classic HFS read SHA-256");

            // 5. Verify ISO9660 (Multi-Extent 0x80 continuation file)
            AssertTrue(RawDiskEngine.CheckPartitionIntegrity(reloaded, reloaded.Partitions[4], false, null, null, out rep), "ISO9660 Check: " + rep);
            MountedReadOnlyVolume mIso = ReadOnlyFileSystemMountEngine.MountReadOnly(reloaded, reloaded.Partitions[4], true);
            VirtualFsNode isof = FindChildByName(mIso.RootNode, "MULTIEXT.BIN");
            AssertNotNull(isof, "ISO9660 multi-extent file node");
            AssertEqual(ComputeSha256Hex(isoExpected), ComputeSha256Hex(ReadOnlyFileSystemMountEngine.ReadFileBytes(reloaded, reloaded.Partitions[4], isof, 65536)), "ISO9660 multi-extent SHA-256");

            ReadOnlyFileSystemMountEngine.UnmountAll();
        }

        private static byte[] WriteMinimalBtrfsWithChunkTreeAndZstd(DiskInfo disk, PartitionEntry part)
        {
            // Non-1:1 logical->physical mapping:
            //   SYSTEM chunk (in sys_chunk_array): Logical 0x00100000 (len 64 KiB) -> Physical +0x00020000 (128 KiB)
            //   META+DATA chunk (ONLY in CHUNK_TREE!): Logical 0x04000000 (len 2 MiB) -> Physical +0x00040000 (256 KiB)
            // If CHUNK_TREE were ignored or 1:1 guessed, Logical 0x04000000 (64 MiB) is > 8 MiB partition size and would FAIL!
            byte[] zstdPlain;
            byte[] zstdFrame = BuildGenuineZstdMultiBlockFrame(out zstdPlain);
            byte[] zstdPadded4k = new byte[4096];
            Buffer.BlockCopy(zstdFrame, 0, zstdPadded4k, 0, zstdFrame.Length);

            int nodeSize = 4096;

            // 1. CHUNK_TREE leaf at Logical 0x00100000 -> Physical +0x00020000
            byte[] chunkLeaf = new byte[nodeSize];
            BitConverter.GetBytes(0x00100000UL).CopyTo(chunkLeaf, 0x30); // bytenr
            BitConverter.GetBytes(3UL).CopyTo(chunkLeaf, 0x58);          // owner = BTRFS_CHUNK_TREE_OBJECTID (3)
            BitConverter.GetBytes(1u).CopyTo(chunkLeaf, 0x60);           // nritems = 1
            chunkLeaf[0x64] = 0;                                         // level = 0 (leaf)

            int cDataSize = 80;
            uint cDataRel = (uint)(nodeSize - 101 - cDataSize);
            // Item 0 header at +101: key(obj=256, type=228 CHUNK_ITEM, offset=0x04000000)
            BitConverter.GetBytes(256UL).CopyTo(chunkLeaf, 101 + 0);
            chunkLeaf[101 + 8] = 228;
            BitConverter.GetBytes(0x04000000UL).CopyTo(chunkLeaf, 101 + 9);
            BitConverter.GetBytes(cDataRel).CopyTo(chunkLeaf, 101 + 17);
            BitConverter.GetBytes((uint)cDataSize).CopyTo(chunkLeaf, 101 + 21);

            int cpOff = 101 + (int)cDataRel;
            BitConverter.GetBytes((ulong)(2 * MiB)).CopyTo(chunkLeaf, cpOff + 0);   // chunk length = 2 MiB
            BitConverter.GetBytes((ushort)1).CopyTo(chunkLeaf, cpOff + 44);         // num_stripes = 1
            BitConverter.GetBytes(0x00040000UL).CopyTo(chunkLeaf, cpOff + 48 + 8);  // stripe0 physical = +0x40000
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 0x00020000L, chunkLeaf);

            // 2. FS_TREE leaf directly as root (owner=5) at Logical 0x04000000 -> Physical +0x00040000
            //    Compressed Zstd data extent at Logical 0x04004000 -> Physical +0x00044000
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 0x00044000L, zstdPadded4k);

            byte[] fsLeaf = new byte[nodeSize];
            BitConverter.GetBytes(0x04000000UL).CopyTo(fsLeaf, 0x30);
            BitConverter.GetBytes(5UL).CopyTo(fsLeaf, 0x58); // owner = FS_TREE (5)
            BitConverter.GetBytes(4u).CopyTo(fsLeaf, 0x60);  // 4 items: dir ino 256, DIR_ITEM "zstd_cow.bin"->257, file ino 257, EXTENT_DATA 257
            fsLeaf[0x64] = 0;

            int tailCursor = nodeSize;
            PutBtrfsItemDelegate putBtrfsItem = delegate(int idx, ulong objId, byte kType, ulong kOff, byte[] payload)
            {
                tailCursor -= payload.Length;
                Buffer.BlockCopy(payload, 0, fsLeaf, tailCursor, payload.Length);
                int h = 101 + idx * 25;
                BitConverter.GetBytes(objId).CopyTo(fsLeaf, h + 0);
                fsLeaf[h + 8] = kType;
                BitConverter.GetBytes(kOff).CopyTo(fsLeaf, h + 9);
                BitConverter.GetBytes((uint)(tailCursor - 101)).CopyTo(fsLeaf, h + 17);
                BitConverter.GetBytes((uint)payload.Length).CopyTo(fsLeaf, h + 21);
            };

            byte[] rootInoItem = new byte[160];
            BitConverter.GetBytes(0x41EDu).CopyTo(rootInoItem, 52); // S_IFDIR
            putBtrfsItem(0, 256UL, 1, 0UL, rootInoItem);

            byte[] fName = Encoding.UTF8.GetBytes("zstd_cow.bin");
            byte[] dirItem = new byte[30 + fName.Length];
            BitConverter.GetBytes(257UL).CopyTo(dirItem, 0);
            dirItem[8] = 1; // BTRFS_INODE_ITEM_KEY
            BitConverter.GetBytes((ushort)fName.Length).CopyTo(dirItem, 27);
            dirItem[29] = 1; // FT_REG_FILE
            Buffer.BlockCopy(fName, 0, dirItem, 30, fName.Length);
            putBtrfsItem(1, 256UL, 84, 1UL, dirItem);

            byte[] fileInoItem = new byte[160];
            BitConverter.GetBytes((ulong)zstdPlain.Length).CopyTo(fileInoItem, 16);
            BitConverter.GetBytes(0x81A4u).CopyTo(fileInoItem, 52); // S_IFREG
            putBtrfsItem(2, 257UL, 1, 0UL, fileInoItem);

            byte[] extItem = new byte[53];
            BitConverter.GetBytes((ulong)zstdPlain.Length).CopyTo(extItem, 8); // ram_bytes
            extItem[16] = 3; // BTRFS_COMPRESS_ZSTD (3)
            extItem[20] = 1; // BTRFS_FILE_EXTENT_REG (1)
            BitConverter.GetBytes(0x04004000UL).CopyTo(extItem, 21); // disk_bytenr (in CHUNK_TREE!)
            BitConverter.GetBytes(4096UL).CopyTo(extItem, 29);       // disk_num_bytes (4 KiB sector padded!)
            BitConverter.GetBytes(0UL).CopyTo(extItem, 37);          // offset in uncompressed
            BitConverter.GetBytes((ulong)zstdPlain.Length).CopyTo(extItem, 45); // num_bytes
            putBtrfsItem(3, 257UL, 108, 0UL, extItem);

            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 0x00040000L, fsLeaf);

            // 3. Superblock at +0x10000 with sys_chunk_array mapping SYSTEM chunk [0x00100000 -> +0x00020000] and CRC32C!
            byte[] sb = new byte[4096];
            BitConverter.GetBytes(0x10000UL).CopyTo(sb, 0x30);
            Encoding.ASCII.GetBytes("_BHRfS_M").CopyTo(sb, 0x40);
            BitConverter.GetBytes(0x04000000UL).CopyTo(sb, 0x50); // root logical = 0x04000000 (requires CHUNK_TREE!)
            BitConverter.GetBytes(0x00100000UL).CopyTo(sb, 0x58); // chunk_root logical = 0x00100000 (in sys_chunk_array)
            BitConverter.GetBytes((ulong)part.PartitionLength).CopyTo(sb, 0x70);
            BitConverter.GetBytes(65536UL).CopyTo(sb, 0x78);
            BitConverter.GetBytes(4096u).CopyTo(sb, 0x90); // sectorsize
            BitConverter.GetBytes((uint)nodeSize).CopyTo(sb, 0x94); // nodesize
            BitConverter.GetBytes(97u).CopyTo(sb, 0xA0);   // sys_chunk_array_size = 17 + 80 = 97
            BitConverter.GetBytes((ushort)0).CopyTo(sb, 0xC4); // csum_type = 0 (CRC32C)
            Encoding.UTF8.GetBytes("btrfs_zstd").CopyTo(sb, 0x12B);

            int sc = 0x32B;
            BitConverter.GetBytes(256UL).CopyTo(sb, sc + 0);
            sb[sc + 8] = 228;
            BitConverter.GetBytes(0x00100000UL).CopyTo(sb, sc + 9);
            sc += 17;
            BitConverter.GetBytes(65536UL).CopyTo(sb, sc + 0);
            BitConverter.GetBytes((ushort)1).CopyTo(sb, sc + 44);
            BitConverter.GetBytes(0x00020000UL).CopyTo(sb, sc + 48 + 8);

            uint sbCrc = Crc32C.Compute(sb, 0x20, 4096 - 0x20);
            BitConverter.GetBytes(sbCrc).CopyTo(sb, 0x00);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 0x10000L, sb);

            return zstdPlain;
        }

        private static byte[] WriteMinimalXfsWithBmbtAndXd2bTail(DiskInfo disk, PartitionEntry part)
        {
            byte[] fileData = MakeDeterministicBytes(5000, 0x3C); // 2 blocks (8192 B allocated, 5000 B size)
            int blockSize = 4096;
            int inodeSize = 512;

            // Block 0: XFSB Superblock (v4, hasFtype=false, RootIno=16 -> byte offset 16*512 = 8192 = Block 2)
            byte[] sb = new byte[blockSize];
            Encoding.ASCII.GetBytes("XFSB").CopyTo(sb, 0);
            WriteBE32(sb, 4, (uint)blockSize);
            WriteBE64(sb, 8, (ulong)(part.PartitionLength / blockSize)); // dblocks
            WriteBE64(sb, 56, 16UL);                                      // rootino = 16
            WriteBE32(sb, 84, (uint)(part.PartitionLength / blockSize)); // agblocks
            WriteBE16(sb, 100, 0x0004);                                   // versionnum = v4
            WriteBE16(sb, 104, (ushort)inodeSize);
            sb[123] = 3; // inopblog = 3 (8 inodes per 4K block)
            sb[124] = 11; // agblklog = 11 (2048 blocks)
            Encoding.ASCII.GetBytes("xfs_bmbt").CopyTo(sb, 108);
            WriteBE64(sb, 144, 1500UL);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset, sb);

            // Inode 16 (Block 2 + 0): Root Directory with format=2 (extents) pointing to Block 4 (XD2B single-block dir with leaf_count=2 hash tail!)
            byte[] ino16 = new byte[inodeSize];
            WriteBE16(ino16, 0, 0x494E);   // "IN"
            WriteBE16(ino16, 2, 0x41ED);   // S_IFDIR
            ino16[4] = 2;                  // di_version = 2 (dataForkOff = 100)
            ino16[5] = 2;                  // di_format = 2 (EXTENTS)
            WriteBE64(ino16, 56, 4096UL);  // di_size = 4096
            WriteBE32(ino16, 76, 1u);      // di_nextents = 1
            PackXfsBmbtRec(ino16, 100, 0UL, 4UL, 1UL); // startoff=0, startblock=4, blockcount=1

            // Inode 17 (Block 2 + 512): Regular File with di_format == 3 (XFS_DINODE_FMT_BTREE, level=1 root -> BMAP leaf at Block 5 -> data at Blocks 6..7!)
            byte[] ino17 = new byte[inodeSize];
            WriteBE16(ino17, 0, 0x494E);
            WriteBE16(ino17, 2, 0x81A4);   // S_IFREG
            ino17[4] = 2;                  // di_version = 2 (dataForkOff = 100, availFork = 412)
            ino17[5] = 3;                  // di_format = 3 (BTREE!)
            WriteBE64(ino17, 56, (ulong)fileData.Length);
            WriteBE32(ino17, 76, 1u);
            WriteBE16(ino17, 100, 1);      // btree root level = 1
            WriteBE16(ino17, 102, 1);      // numrecs = 1
            int maxRecs = (inodeSize - 100 - 4) / 16; // 25
            int ptrArrayOff = 100 + 4 + maxRecs * 8;
            WriteBE64(ino17, ptrArrayOff, 5UL); // child BMAP leaf FSB = 5!

            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 2L * blockSize, ino16);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 2L * blockSize + inodeSize, ino17);

            // Block 4: XD2B single-block directory with '.' (16), '..' (16), 'bmbt_tree.dat' (17), free tag, AND fake non-zero leaf hash entries in tail!
            byte[] dirBlk = new byte[blockSize];
            WriteBE32(dirBlk, 0, 0x58443242u); // "XD2B"
            int dp = 16;
            dp = WriteXfsDirEntry(dirBlk, dp, 16UL, ".");
            dp = WriteXfsDirEntry(dirBlk, dp, 16UL, "..");
            dp = WriteXfsDirEntry(dirBlk, dp, 17UL, "bmbt_tree.dat");
            // Mark remaining data region up to tail (blockSize - 8 - 2*8 = 4072) as 0xFFFF free space
            int tailStart = blockSize - 8 - 2 * 8;
            WriteBE16(dirBlk, dp, 0xFFFF);
            WriteBE16(dirBlk, dp + 2, (ushort)(tailStart - dp));
            // Put non-0xFFFF hash values inside the 16-byte leaf array right before block_tail_t so a broken scanner without leaf_count bounds would misparse it!
            WriteBE32(dirBlk, tailStart + 0, 0x12345678u);
            WriteBE32(dirBlk, tailStart + 4, 0x00000010u);
            WriteBE32(dirBlk, tailStart + 8, 0x87654321u);
            WriteBE32(dirBlk, tailStart + 12, 0x00000020u);
            WriteBE32(dirBlk, blockSize - 8, 2u); // leaf_count = 2
            WriteBE32(dirBlk, blockSize - 4, 0u); // leaf_stale = 0
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 4L * blockSize, dirBlk);

            // Block 5: BMAP (v4, hdrSize=24) leaf block (level=0, numrecs=1) -> FSB 6, count 2
            byte[] bmapLeaf = new byte[blockSize];
            WriteBE32(bmapLeaf, 0, 0x424D4150u); // "BMAP"
            WriteBE16(bmapLeaf, 4, 0);           // level = 0
            WriteBE16(bmapLeaf, 6, 1);           // numrecs = 1
            PackXfsBmbtRec(bmapLeaf, 24, 0UL, 6UL, 2UL);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 5L * blockSize, bmapLeaf);

            // Blocks 6..7: File data
            byte[] paddedFile = new byte[2 * blockSize];
            Buffer.BlockCopy(fileData, 0, paddedFile, 0, fileData.Length);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 6L * blockSize, paddedFile);

            return fileData;
        }

        private static void PackXfsBmbtRec(byte[] buf, int off, ulong startOff, ulong startFsb, ulong blockCount)
        {
            // 128-bit big-endian XFS bmbt_irec: [bit127=0 norm][bits126..73: startOff (54b)][bits72..21: startFsb (52b)][bits20..0: blockCount (21b)]
            ulong hi = ((startOff & 0x3FFFFFFFFFFFFFUL) << 9) | ((startFsb >> 43) & 0x1FFUL);
            ulong lo = ((startFsb & 0x7FFFFFFFFFFUL) << 21) | (blockCount & 0x1FFFFFUL);
            WriteBE64(buf, off, hi);
            WriteBE64(buf, off + 8, lo);
        }

        private static int WriteXfsDirEntry(byte[] blk, int pos, ulong ino, string name)
        {
            byte[] nb = Encoding.UTF8.GetBytes(name);
            WriteBE64(blk, pos, ino);
            blk[pos + 8] = (byte)nb.Length;
            Buffer.BlockCopy(nb, 0, blk, pos + 9, nb.Length);
            int step = ((9 + nb.Length + 2 + 7) / 8) * 8;
            WriteBE16(blk, pos + step - 2, (ushort)pos);
            return pos + step;
        }

        private static byte[] WriteMinimalApfsWithFletcher64AndDecmpfs(DiskInfo disk, PartitionEntry part)
        {
            int bs = 4096;
            byte[] lzvnPlain;
            byte[] lzvnPayload = BuildLzvnTestVector(out lzvnPlain);

            // Inline com.apple.decmpfs payload (type 7 = inline LZVN; first byte != 0x06 so raw LZVN follows 16B header!)
            byte[] decmpfs = new byte[16 + lzvnPayload.Length];
            BitConverter.GetBytes(0x636D7066u).CopyTo(decmpfs, 0);          // 'fpmc'
            BitConverter.GetBytes(7u).CopyTo(decmpfs, 4);                   // Type 7 = inline LZVN
            BitConverter.GetBytes((ulong)lzvnPlain.Length).CopyTo(decmpfs, 8);
            Buffer.BlockCopy(lzvnPayload, 0, decmpfs, 16, lzvnPayload.Length);

            // Block 0: NXSB Container Superblock -> omap_oid = 1, fs_oid[0] = 100
            byte[] nxsb = new byte[bs];
            BitConverter.GetBytes(1UL).CopyTo(nxsb, 0x08);                  // o_oid = 1
            BitConverter.GetBytes(1UL).CopyTo(nxsb, 0x10);                  // o_xid = 1
            BitConverter.GetBytes(0x80000001u).CopyTo(nxsb, 0x18);          // OBJECT_TYPE_NX_SUPERBLOCK
            Encoding.ASCII.GetBytes("NXSB").CopyTo(nxsb, 0x20);
            BitConverter.GetBytes((uint)bs).CopyTo(nxsb, 0x24);
            BitConverter.GetBytes((ulong)(part.PartitionLength / bs)).CopyTo(nxsb, 0x28);
            Guid.NewGuid().ToByteArray().CopyTo(nxsb, 0x48);
            BitConverter.GetBytes(1UL).CopyTo(nxsb, 0xA0);                  // nx_omap_oid = phys block 1
            BitConverter.GetBytes(1u).CopyTo(nxsb, 0xB4);                   // nx_max_file_systems = 1
            BitConverter.GetBytes(100UL).CopyTo(nxsb, 0xB8);                // nx_fs_oid[0] = virtual oid 100
            StampApfsFletcher64(nxsb);

            // Block 1: Container OMAP (om_tree_oid = phys block 2)
            byte[] cOmap = new byte[bs];
            BitConverter.GetBytes(1UL).CopyTo(cOmap, 0x08);
            BitConverter.GetBytes(1UL).CopyTo(cOmap, 0x10);
            BitConverter.GetBytes(0x4000000Bu).CopyTo(cOmap, 0x18);
            BitConverter.GetBytes(2UL).CopyTo(cOmap, 0x30);                 // om_tree_oid = block 2
            StampApfsFletcher64(cOmap);

            // Block 2: Container OMAP B-tree (fixed KV: 16B key [oid=100, xid=1] -> 16B val [flags=0, size=4096, paddr=3])
            byte[] cOmapTree = BuildApfsFixedOmapRootBlock(bs, 100UL, 1UL, 3UL);

            // Block 3: APSB Volume Superblock (apfs_omap_oid = block 4, apfs_root_tree_oid = virtual oid 200, fs_flags = 1 unencrypted!)
            byte[] apsb = new byte[bs];
            BitConverter.GetBytes(100UL).CopyTo(apsb, 0x08);
            BitConverter.GetBytes(1UL).CopyTo(apsb, 0x10);
            BitConverter.GetBytes(0x4000000Du).CopyTo(apsb, 0x18);
            Encoding.ASCII.GetBytes("APSB").CopyTo(apsb, 0x20);
            BitConverter.GetBytes(4UL).CopyTo(apsb, 0x80);                  // apfs_omap_oid = block 4
            BitConverter.GetBytes(200UL).CopyTo(apsb, 0x88);                // apfs_root_tree_oid = virtual oid 200
            Guid.NewGuid().ToByteArray().CopyTo(apsb, 0xF0);
            BitConverter.GetBytes(1UL).CopyTo(apsb, 0x108);                 // APFS_FS_UNENCRYPTED = 1
            Encoding.UTF8.GetBytes("MacintoshAPFS").CopyTo(apsb, 0x2C0);
            StampApfsFletcher64(apsb);

            // Block 4: Volume OMAP (om_tree_oid = block 5)
            byte[] vOmap = new byte[bs];
            BitConverter.GetBytes(4UL).CopyTo(vOmap, 0x08);
            BitConverter.GetBytes(1UL).CopyTo(vOmap, 0x10);
            BitConverter.GetBytes(0x4000000Bu).CopyTo(vOmap, 0x18);
            BitConverter.GetBytes(5UL).CopyTo(vOmap, 0x30);
            StampApfsFletcher64(vOmap);

            // Block 5: Volume OMAP B-tree mapping virtual oid 200 -> physical block 6
            byte[] vOmapTree = BuildApfsFixedOmapRootBlock(bs, 200UL, 1UL, 6UL);

            // Block 6: Catalog FS Root B-Tree Leaf (variable KV: Root Inode #2, DREC "decmpfs_lzvn.txt" -> #16, File Inode #16 UF_COMPRESSED, XATTR com.apple.decmpfs!)
            byte[] fsRoot = BuildApfsCatalogLeafWithDecmpfs(bs, 16UL, "decmpfs_lzvn.txt", (ulong)lzvnPlain.Length, decmpfs);

            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 0L * bs, nxsb);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 1L * bs, cOmap);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 2L * bs, cOmapTree);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 3L * bs, apsb);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 4L * bs, vOmap);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 5L * bs, vOmapTree);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 6L * bs, fsRoot);

            return lzvnPlain;
        }

        private static byte[] BuildApfsFixedOmapRootBlock(int bs, ulong oid, ulong xid, ulong paddr)
        {
            byte[] node = new byte[bs];
            BitConverter.GetBytes(2UL).CopyTo(node, 0x08);
            BitConverter.GetBytes(1UL).CopyTo(node, 0x10);
            BitConverter.GetBytes(0x40000002u).CopyTo(node, 0x18); // BTREE
            BitConverter.GetBytes((ushort)0x0007).CopyTo(node, 0x20); // BTNODE_ROOT | BTNODE_LEAF | BTNODE_FIXED_KV_SIZE
            BitConverter.GetBytes((ushort)0).CopyTo(node, 0x22);      // level = 0
            BitConverter.GetBytes(1u).CopyTo(node, 0x24);             // nkeys = 1
            BitConverter.GetBytes((ushort)0).CopyTo(node, 0x28);      // toc_off = 0 (starts at 56)
            BitConverter.GetBytes((ushort)16).CopyTo(node, 0x2A);     // toc_len = 16 (keyAreaStart = 72)

            int valAreaEnd = bs - 40;
            // Fixed TOC entry (4B): kRel=0, vRel=16
            BitConverter.GetBytes((ushort)0).CopyTo(node, 56 + 0);
            BitConverter.GetBytes((ushort)16).CopyTo(node, 56 + 2);

            // Key at 72 + 0: [oid (8B), xid (8B)]
            BitConverter.GetBytes(oid).CopyTo(node, 72 + 0);
            BitConverter.GetBytes(xid).CopyTo(node, 72 + 8);

            // Value at valAreaEnd - 16: [flags(4B), size(4B), paddr(8B)]
            int vPos = valAreaEnd - 16;
            BitConverter.GetBytes((uint)bs).CopyTo(node, vPos + 4);
            BitConverter.GetBytes(paddr).CopyTo(node, vPos + 8);

            StampApfsFletcher64(node);
            return node;
        }

        private static byte[] BuildApfsCatalogLeafWithDecmpfs(int bs, ulong fileIno, string fileName, ulong uncompSize, byte[] decmpfsBytes)
        {
            byte[] node = new byte[bs];
            BitConverter.GetBytes(200UL).CopyTo(node, 0x08);
            BitConverter.GetBytes(1UL).CopyTo(node, 0x10);
            BitConverter.GetBytes(0x40000002u).CopyTo(node, 0x18);
            BitConverter.GetBytes((ushort)0x0003).CopyTo(node, 0x20); // BTNODE_ROOT | BTNODE_LEAF (variable KV)
            BitConverter.GetBytes((ushort)0).CopyTo(node, 0x22);
            BitConverter.GetBytes(4u).CopyTo(node, 0x24);             // 4 records
            BitConverter.GetBytes((ushort)0).CopyTo(node, 0x28);      // tocStart = 56
            BitConverter.GetBytes((ushort)64).CopyTo(node, 0x2A);     // tocLen = 64 -> keyAreaStart = 120

            int tocStart = 56;
            int keyAreaStart = 120;
            int valAreaEnd = bs - 40;
            int kCur = 0;
            int vCur = 0;

            Action<int, byte[], byte[]> addKv = delegate(int idx, byte[] k, byte[] v)
            {
                Buffer.BlockCopy(k, 0, node, keyAreaStart + kCur, k.Length);
                vCur += v.Length;
                Buffer.BlockCopy(v, 0, node, valAreaEnd - vCur, v.Length);

                int t = tocStart + idx * 8;
                BitConverter.GetBytes((ushort)kCur).CopyTo(node, t + 0);
                BitConverter.GetBytes((ushort)k.Length).CopyTo(node, t + 2);
                BitConverter.GetBytes((ushort)vCur).CopyTo(node, t + 4);
                BitConverter.GetBytes((ushort)v.Length).CopyTo(node, t + 6);
                kCur += k.Length;
            };

            // 1) Root Dir Inode #2 (recType = 3)
            byte[] kRoot = BitConverter.GetBytes((3UL << 60) | 2UL);
            byte[] vRoot = new byte[92];
            BitConverter.GetBytes(1UL).CopyTo(vRoot, 0x00); // parent_id = 1
            BitConverter.GetBytes(2UL).CopyTo(vRoot, 0x08); // private_id = 2
            BitConverter.GetBytes((ushort)0x41ED).CopyTo(vRoot, 0x50);
            addKv(0, kRoot, vRoot);

            // 2) DREC under #2 (recType = 9, unhashed: [hdr 8B][nameLen+1 2B][name\0])
            byte[] fnBytes = Encoding.UTF8.GetBytes(fileName + "\0");
            byte[] kDrec = new byte[10 + fnBytes.Length];
            BitConverter.GetBytes((9UL << 60) | 2UL).CopyTo(kDrec, 0);
            BitConverter.GetBytes((ushort)fnBytes.Length).CopyTo(kDrec, 8);
            Buffer.BlockCopy(fnBytes, 0, kDrec, 10, fnBytes.Length);
            byte[] vDrec = new byte[18];
            BitConverter.GetBytes(fileIno).CopyTo(vDrec, 0);
            BitConverter.GetBytes((ushort)8).CopyTo(vDrec, 16); // DT_REG = 8
            addKv(1, kDrec, vDrec);

            // 3) File Inode #16 (recType = 3, UF_COMPRESSED = 0x20, uncompressed_size = uncompSize)
            byte[] kFile = BitConverter.GetBytes((3UL << 60) | fileIno);
            byte[] vFile = new byte[92];
            BitConverter.GetBytes(2UL).CopyTo(vFile, 0x00); // parent_id = 2
            BitConverter.GetBytes(fileIno).CopyTo(vFile, 0x08);
            BitConverter.GetBytes(0x20u).CopyTo(vFile, 0x44); // UF_COMPRESSED
            BitConverter.GetBytes((ushort)0x81A4).CopyTo(vFile, 0x50);
            BitConverter.GetBytes(uncompSize).CopyTo(vFile, 0x54);
            addKv(2, kFile, vFile);

            // 4) XATTR com.apple.decmpfs (recType = 4, XATTR_DATA_EMBEDDED = 0x0002)
            byte[] xnBytes = Encoding.UTF8.GetBytes("com.apple.decmpfs\0");
            byte[] kXattr = new byte[10 + xnBytes.Length];
            BitConverter.GetBytes((4UL << 60) | fileIno).CopyTo(kXattr, 0);
            BitConverter.GetBytes((ushort)xnBytes.Length).CopyTo(kXattr, 8);
            Buffer.BlockCopy(xnBytes, 0, kXattr, 10, xnBytes.Length);
            byte[] vXattr = new byte[4 + decmpfsBytes.Length];
            BitConverter.GetBytes((ushort)0x0002).CopyTo(vXattr, 0); // EMBEDDED
            BitConverter.GetBytes((ushort)decmpfsBytes.Length).CopyTo(vXattr, 2);
            Buffer.BlockCopy(decmpfsBytes, 0, vXattr, 4, decmpfsBytes.Length);
            addKv(3, kXattr, vXattr);

            StampApfsFletcher64(node);
            return node;
        }

        private static void StampApfsFletcher64(byte[] block)
        {
            ulong sum1 = 0UL;
            ulong sum2 = 0UL;
            for (int off = 8; off < block.Length; off += 4)
            {
                sum1 += BitConverter.ToUInt32(block, off);
                sum2 += sum1;
            }
            sum1 %= 0xFFFFFFFFUL;
            sum2 %= 0xFFFFFFFFUL;
            ulong ck0 = 0xFFFFFFFFUL - ((sum1 + sum2) % 0xFFFFFFFFUL);
            ulong ck1 = 0xFFFFFFFFUL - ((sum1 + ck0) % 0xFFFFFFFFUL);
            BitConverter.GetBytes((ck1 << 32) | ck0).CopyTo(block, 0);
        }

        private static byte[] WriteMinimalClassicHfsVolume(DiskInfo disk, PartitionEntry part)
        {
            byte[] fileContent = Encoding.ASCII.GetBytes("Welcome to Classic Macintosh HFS (System 7 / Mac OS 8)!\r");
            int alBlkSize = 512;
            ushort alBlSt = 8; // Allocation block 0 starts at sector 8 (+4096)

            // MDB ('BD' at +0x400): Catalog B-tree occupies Allocation Blocks 0..1 (1024 B), file occupies Allocation Block 2!
            byte[] head = new byte[4096];
            Encoding.ASCII.GetBytes("BD").CopyTo(head, 0x400);
            WriteBE16(head, 0x412, 1024);            // drNmAlBlks
            WriteBE32(head, 0x414, (uint)alBlkSize); // drAlBlkSiz = 512
            WriteBE16(head, 0x41C, alBlSt);          // drAlBlSt = 8
            WriteBE16(head, 0x422, 1000);            // drFreeBks
            string vn = "ClassicMac";
            head[0x424] = (byte)vn.Length;
            Encoding.ASCII.GetBytes(vn).CopyTo(head, 0x425);
            WriteBE32(head, 0x496, 1024u);           // drCTFlSize = 1024 (2 x 512B nodes)
            WriteBE16(head, 0x49A, 0);               // Catalog extent[0].startBlock = 0
            WriteBE16(head, 0x49C, 2);               // Catalog extent[0].blockCount = 2
            RawDiskEngine.WriteBytes(disk, part.StartingOffset, head);

            // Catalog Node 0 (Header node, kind=1, firstLeaf=1, nodeSize=512) at +4096
            byte[] node0 = new byte[512];
            node0[8] = 1; // bHeaderNode
            WriteBE16(node0, 10, 1);
            WriteBE32(node0, 24, 1u);   // firstLeaf = 1
            WriteBE16(node0, 32, 512);  // nodeSize = 512
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 4096L, node0);

            // Catalog Node 1 (Leaf node, kind=-1, 1 file record under Root CNID 2) at +4096 + 512
            byte[] node1 = new byte[512];
            node1[8] = unchecked((byte)(sbyte)-1); // bLeafNode
            WriteBE16(node1, 10, 1);               // numRecs = 1
            int recOff = 14;
            byte[] cName = Encoding.ASCII.GetBytes("MacReadMe.txt");
            byte keyLen = (byte)(6 + cName.Length);
            node1[recOff + 0] = keyLen;
            WriteBE32(node1, recOff + 2, 2u);      // parentId = 2 (Root)
            node1[recOff + 6] = (byte)cName.Length;
            Buffer.BlockCopy(cName, 0, node1, recOff + 7, cName.Length);

            int valOff = recOff + 1 + keyLen;
            if ((valOff & 1) != 0) valOff++;
            node1[valOff + 0] = 2;                 // cdrFilRec = 2
            WriteBE32(node1, valOff + 20, 16u);    // filFlNum = 16
            WriteBE32(node1, valOff + 26, (uint)fileContent.Length); // dataLgLen
            WriteBE16(node1, valOff + 74, 2);      // data extent[0].startBlock = 2
            WriteBE16(node1, valOff + 76, 1);      // data extent[0].blockCount = 1
            WriteBE16(node1, 512 - 2, (ushort)recOff);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 4608L, node1);

            // Allocation Block 2 at +4096 + 1024 = +5120: file content
            byte[] blk2 = new byte[512];
            Buffer.BlockCopy(fileContent, 0, blk2, 0, fileContent.Length);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 5120L, blk2);

            return fileContent;
        }

        private static byte[] WriteMinimalIso9660MultiExtentVolume(DiskInfo disk, PartitionEntry part)
        {
            // Logical block size = 2048; PVD at LBA 16 (+0x8000), VDST at LBA 17, Root Dir at LBA 18,
            // Extent 1 of MULTIEXT.BIN at LBA 20 (2048 B, flags=0x80), Extent 2 at LBA 22 (1500 B, flags=0x00)!
            byte[] ext1 = MakeDeterministicBytes(2048, 0x31);
            byte[] ext2 = MakeDeterministicBytes(1500, 0x72);
            byte[] combined = new byte[ext1.Length + ext2.Length];
            Buffer.BlockCopy(ext1, 0, combined, 0, ext1.Length);
            Buffer.BlockCopy(ext2, 0, combined, ext1.Length, ext2.Length);

            int bs = 2048;
            byte[] pvd = new byte[bs];
            pvd[0] = 1; // Primary Volume Descriptor
            Encoding.ASCII.GetBytes("CD001").CopyTo(pvd, 1);
            pvd[6] = 1;
            Encoding.ASCII.GetBytes("ISO_MULTIEXT_TEST               ").CopyTo(pvd, 40);
            WriteBothEndian32(pvd, 0x50, 256u);
            WriteBothEndian16(pvd, 0x80, (ushort)bs);
            // Root directory record at +0x9C (LBA 18, len 2048)
            WriteIsoDirRecord(pvd, 0x9C, 18u, (uint)bs, 0x02, "\0");
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 16L * bs, pvd);

            byte[] vdst = new byte[bs];
            vdst[0] = 255;
            Encoding.ASCII.GetBytes("CD001").CopyTo(vdst, 1);
            vdst[6] = 1;
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 17L * bs, vdst);

            byte[] rootDir = new byte[bs];
            int rPos = 0;
            rPos += WriteIsoDirRecord(rootDir, rPos, 18u, (uint)bs, 0x02, "\0");
            rPos += WriteIsoDirRecord(rootDir, rPos, 18u, (uint)bs, 0x02, "\x01");
            // Multi-extent record 1 (flags = 0x80 continuation!) -> LBA 20 (discontiguous from LBA 22!)
            rPos += WriteIsoDirRecord(rootDir, rPos, 20u, (uint)ext1.Length, 0x80, "MULTIEXT.BIN;1");
            // Multi-extent record 2 (flags = 0x00 final extent!) -> LBA 22
            rPos += WriteIsoDirRecord(rootDir, rPos, 22u, (uint)ext2.Length, 0x00, "MULTIEXT.BIN;1");
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 18L * bs, rootDir);

            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 20L * bs, ext1);
            byte[] ext2Pad = new byte[bs];
            Buffer.BlockCopy(ext2, 0, ext2Pad, 0, ext2.Length);
            RawDiskEngine.WriteBytes(disk, part.StartingOffset + 22L * bs, ext2Pad);

            return combined;
        }

        private static int WriteIsoDirRecord(byte[] buf, int off, uint lba, uint dataLen, byte flags, string ident)
        {
            byte[] nb = Encoding.ASCII.GetBytes(ident);
            int recLen = 33 + nb.Length + ((nb.Length & 1) == 0 ? 1 : 0);
            buf[off + 0] = (byte)recLen;
            WriteBothEndian32(buf, off + 2, lba);
            WriteBothEndian32(buf, off + 10, dataLen);
            buf[off + 25] = flags;
            WriteBothEndian16(buf, off + 28, 1);
            buf[off + 32] = (byte)nb.Length;
            Buffer.BlockCopy(nb, 0, buf, off + 33, nb.Length);
            return recLen;
        }

        private static void WriteBothEndian16(byte[] b, int off, ushort v)
        {
            BitConverter.GetBytes(v).CopyTo(b, off);
            WriteBE16(b, off + 2, v);
        }

        private static void WriteBothEndian32(byte[] b, int off, uint v)
        {
            BitConverter.GetBytes(v).CopyTo(b, off);
            WriteBE32(b, off + 4, v);
        }

        // =========================================================================
        // General Assertions & Byte / Digest Helpers
        // =========================================================================

        private static VirtualFsNode FindChildByName(VirtualFsNode dir, string name)
        {
            if (dir == null || dir.Children == null) return null;
            for (int i = 0; i < dir.Children.Count; i++)
            {
                if (string.Equals(dir.Children[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return dir.Children[i];
            }
            return null;
        }

        private static byte[] MakeDeterministicBytes(int length, byte seed)
        {
            byte[] b = new byte[length];
            uint x = 0x9E3779B9u ^ ((uint)seed * 0x85EBCA6Bu);
            for (int i = 0; i < length; i++)
            {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                b[i] = (byte)((x + (uint)i) & 0xFF);
            }
            return b;
        }

        private static byte[] MakeCompressibleBytes(int length, byte seed)
        {
            byte[] b = new byte[length];
            byte[] phrase = Encoding.ASCII.GetBytes("WinParted_Hardened_Storage_Engine_2026_Spec_Check! ");
            for (int i = 0; i < length; i++)
                b[i] = (byte)(phrase[i % phrase.Length] ^ ((i / 256) == 3 ? seed : 0));
            return b;
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data ?? new byte[0]);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static void WriteBE16(byte[] b, int off, ushort v)
        {
            b[off + 0] = (byte)(v >> 8);
            b[off + 1] = (byte)(v & 0xFF);
        }

        private static void WriteBE32(byte[] b, int off, uint v)
        {
            b[off + 0] = (byte)(v >> 24);
            b[off + 1] = (byte)((v >> 16) & 0xFF);
            b[off + 2] = (byte)((v >> 8) & 0xFF);
            b[off + 3] = (byte)(v & 0xFF);
        }

        private static void WriteBE64(byte[] b, int off, ulong v)
        {
            WriteBE32(b, off, (uint)(v >> 32));
            WriteBE32(b, off + 4, (uint)(v & 0xFFFFFFFFUL));
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("Assertion failed: " + message);
        }

        private static void AssertNotNull(object obj, string message)
        {
            if (obj == null)
                throw new InvalidOperationException("Expected non-null object: " + message);
        }

        private static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new InvalidOperationException(string.Format(
                    "Assertion failed ({0}): expected [{1}], got [{2}].", message, expected, actual));
            }
        }

        private static void AssertThrows<TException>(Action action, string context) where TException : Exception
        {
            bool threwExpected = false;
            try
            {
                action();
            }
            catch (TException)
            {
                threwExpected = true;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(string.Format(
                    "Expected {0} during [{1}], but caught {2}: {3}",
                    typeof(TException).Name, context, ex.GetType().Name, ex.Message));
            }

            if (!threwExpected)
            {
                throw new InvalidOperationException(string.Format(
                    "Expected {0} to be thrown during [{1}], but operation succeeded without throwing.",
                    typeof(TException).Name, context));
            }
        }
    }
}
