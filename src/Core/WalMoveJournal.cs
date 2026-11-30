using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WinParted.Interop;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// Castagnoli CRC-32C (<c>0x82F63B78</c> reflected polynomial) used by <see cref="WalMoveJournal"/>
    /// and Linux Ext4 <c>metadata_csum</c> / Btrfs CRC32C verifiers.
    /// </summary>
    public static class Crc32C
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            uint[] tbl = new uint[256];
            const uint poly = 0x82F63B78u;
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = ((c & 1u) != 0) ? (poly ^ (c >> 1)) : (c >> 1);
                tbl[i] = c;
            }
            return tbl;
        }

        /// <summary>
        /// Standard reflected CRC-32C (initial <c>0xFFFFFFFF</c>, final XOR <c>0xFFFFFFFF</c>).
        /// </summary>
        public static uint Compute(byte[] data, int offset, int length)
        {
            return UpdateRaw(0xFFFFFFFFu, data, offset, length) ^ 0xFFFFFFFFu;
        }

        /// <summary>
        /// Raw un-inverted CRC-32C step matching Linux <c>ext2fs_crc32c_le(crc, buf, len)</c>
        /// (pass <c>0xFFFFFFFFu</c> as initial seed; Linux ext4 <c>metadata_csum</c> does NOT final-invert).
        /// </summary>
        public static uint UpdateRaw(uint crc, byte[] data, int offset, int length)
        {
            if (data == null || length <= 0)
                return crc;

            int end = offset + length;
            for (int i = offset; i < end; i++)
                crc = Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        public static uint UpdateRawUInt32LE(uint crc, uint value)
        {
            byte[] b = BitConverter.GetBytes(value);
            return UpdateRaw(crc, b, 0, 4);
        }
    }

    public enum WalCrashInjectionPoint
    {
        None = 0,
        AfterPayloadStagedBeforeDestWrite = 1,
        MidDestWriteBeforeFlush = 2,
        AfterDestFlushBeforeCursorCommit = 3,
        AfterAllBatchesBeforeTableCommit = 4
    }

    public sealed class WalIncompleteJournalInfo
    {
        public string JournalFilePath { get; set; }
        public string FingerprintToken { get; set; }
        public PartitionTableStyle PartitionStyle { get; set; }
        public Guid GptDiskGuid { get; set; }
        public uint MbrSignature { get; set; }
        public long DiskTotalSizeBytes { get; set; }
        public int LogicalSectorSize { get; set; }
        public Guid PartitionInstanceId { get; set; }
        public long SourceOffset { get; set; }
        public long DestinationOffset { get; set; }
        public long TotalLength { get; set; }
        public long FinalPartitionLength { get; set; }
        public int BatchSize { get; set; }
        public int TotalBatches { get; set; }
        public int CommittedBatches { get; set; }
        public uint State { get; set; }
        public string TargetDiskDeviceOrImagePath { get; set; }
        public bool IsVirtualImage { get; set; }
    }

    /// <summary>
    /// Preallocated 32 MiB <c>FILE_FLAG_WRITE_THROUGH</c> ring Write-Ahead Log (WAL) for power-loss-atomic
    /// partition sector moves.
    /// Layout:
    ///   [0x0000 .. 0x0FFF] Header Slot A (4 KiB, CRC32C protected, monotonic Sequence)
    ///   [0x1000 .. 0x1FFF] Header Slot B (4 KiB, ping-pong double-buffered header)
    ///   [0x10000 .. 0x100FFFF] 16 MiB Bounce-Buffer Payload Slot (CRC32C protected)
    /// Total fixed size: 33,554,432 bytes (32 MiB).
    /// </summary>
    public sealed class WalMoveJournal : IDisposable
    {
        public const int JournalTotalBytes = 32 * 1048576;   // 32 MiB fixed preallocated size
        public const int DefaultBatchBytes = 16 * 1048576;   // 16 MiB move batch
        private const int HeaderSlotBytes = 4096;
        private const long HeaderSlotAOffset = 0L;
        private const long HeaderSlotBOffset = 4096L;
        private const long PayloadSlotOffset = 65536L;

        private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("WPWALMV1");

        public const uint StateActiveMoving = 1;
        public const uint StatePayloadStaged = 2;
        public const uint StateDataCompletePendingTable = 3;
        public const uint StateCompleted = 4;

        /// <summary>
        /// Optional test override directory so unit/stress tests never touch <c>%ProgramData%</c>.
        /// </summary>
        public static string JournalDirectoryOverride { get; set; }

        private SafeFileHandle _hWal;
        private readonly string _walPath;
        private ulong _sequence;
        private HeaderRecord _hdr;

        private struct HeaderRecord
        {
            public ulong Sequence;
            public uint State;
            public int LogicalSectorSize;
            public int PartitionStyleInt;
            public uint MbrSignature;
            public Guid GptDiskGuid;
            public long DiskTotalSizeBytes;
            public Guid PartitionInstanceId;
            public long SourceOffset;
            public long DestinationOffset;
            public long TotalLength;
            public long FinalPartitionLength;
            public int BatchSize;
            public int Direction; // 0 = LowToHigh (dest < src), 1 = HighToLow (dest > src)
            public int TotalBatches;
            public int CommittedBatches;
            public int StagedBatchIndex;
            public int StagedByteLength;
            public uint StagedPayloadCrc32C;
            public bool IsVirtualImage;
            public string TargetPath;
            public string FingerprintToken;
        }

        private WalMoveJournal(SafeFileHandle hWal, string walPath, HeaderRecord hdr)
        {
            _hWal = hWal;
            _walPath = walPath;
            _hdr = hdr;
            _sequence = hdr.Sequence;
        }

        public string JournalFilePath { get { return _walPath; } }

        public static string GetDefaultJournalDirectory(bool isVirtualImage)
        {
            if (!string.IsNullOrEmpty(JournalDirectoryOverride))
                return JournalDirectoryOverride;

            if (!isVirtualImage && Win32DiskInterop.IsAdministrator())
            {
                string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (!string.IsNullOrEmpty(progData))
                    return Path.Combine(progData, @"WinParted\Journals");
            }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localApp))
                return Path.Combine(localApp, @"WinParted\Journals");

            return Path.Combine(Path.GetTempPath(), "WinPartedJournals");
        }

        /// <summary>
        /// Preallocates and write-through-flushes a 32 MiB WAL file *before* acquiring any volume locks.
        /// Verifies the journal directory has >= 64 MiB free space and does NOT reside on the partition
        /// range being locked/moved.
        /// </summary>
        public static WalMoveJournal CreatePreallocated(
            DiskInfo disk,
            Guid partitionInstanceId,
            long sourceOffset,
            long destinationOffset,
            long copyLength,
            long finalPartitionLength,
            string customJournalDirectory = null)
        {
            if (disk == null)
                throw new ArgumentNullException("disk");
            if (copyLength <= 0)
                throw new ArgumentOutOfRangeException("copyLength");

            int sec = Math.Max(512, disk.LogicalSectorSize);
            if ((sourceOffset % sec) != 0 || (destinationOffset % sec) != 0 || (copyLength % sec) != 0)
                throw new InvalidOperationException("WAL sector move requires sector-aligned source, destination, and length.");

            string journalDir = !string.IsNullOrEmpty(customJournalDirectory)
                ? customJournalDirectory
                : GetDefaultJournalDirectory(disk.IsVirtualImage);
            Directory.CreateDirectory(journalDir);

            // Guard 1: Journal directory must NEVER sit on the physical partition range we are locking/moving!
            if (!disk.IsVirtualImage)
            {
                int jDisk;
                long jPartStart;
                if (Win32DiskInterop.TryGetDiskExtentForPath(journalDir, out jDisk, out jPartStart))
                {
                    long lockMin = Math.Min(sourceOffset, destinationOffset);
                    long lockMax = Math.Max(sourceOffset + copyLength, destinationOffset + Math.Max(copyLength, finalPartitionLength));
                    if (jDisk == disk.DiskNumber && jPartStart >= lockMin && jPartStart < lockMax)
                    {
                        throw new InvalidOperationException(
                            "Cannot store the WAL move journal on the same volume being locked and moved. Choose an external journal volume or boot recovery media.");
                    }
                }
            }

            // Guard 2: Require >= 64 MiB free space before preallocating the 32 MiB journal
            ulong freeAvail, totalBytes, totalFree;
            if (Win32DiskInterop.GetDiskFreeSpaceEx(journalDir, out freeAvail, out totalBytes, out totalFree))
            {
                if (freeAvail < 64UL * 1048576UL)
                {
                    throw new InvalidOperationException(string.Format(
                        "Insufficient free space in WAL journal directory '{0}' ({1} free; at least 64 MiB required).",
                        journalDir, ByteFormatter.FormatBytes((long)freeAvail)));
                }
            }

            DiskFingerprint fp = DiskFingerprint.FromDisk(disk);
            string fpToken = fp.ComputeStableToken();
            string fileName = string.Format("move_{0}_{1:N}.wal", fpToken, Guid.NewGuid());
            string fullPath = Path.Combine(journalDir, fileName);

            int batchSize = (DefaultBatchBytes / sec) * sec;
            int totalBatches = (int)((copyLength + batchSize - 1L) / batchSize);

            var hdr = new HeaderRecord
            {
                Sequence = 1UL,
                State = StateActiveMoving,
                LogicalSectorSize = sec,
                PartitionStyleInt = (int)disk.PartitionStyle,
                MbrSignature = disk.MbrSignature,
                GptDiskGuid = disk.GptDiskGuid,
                DiskTotalSizeBytes = disk.TotalSizeBytes,
                PartitionInstanceId = partitionInstanceId,
                SourceOffset = sourceOffset,
                DestinationOffset = destinationOffset,
                TotalLength = copyLength,
                FinalPartitionLength = finalPartitionLength > 0 ? finalPartitionLength : copyLength,
                BatchSize = batchSize,
                Direction = destinationOffset > sourceOffset ? 1 : 0,
                TotalBatches = totalBatches,
                CommittedBatches = 0,
                StagedBatchIndex = -1,
                StagedByteLength = 0,
                StagedPayloadCrc32C = 0u,
                IsVirtualImage = disk.IsVirtualImage,
                TargetPath = disk.DevicePath ?? string.Empty,
                FingerprintToken = fpToken
            };

            SafeFileHandle hWal = Win32DiskInterop.CreateFile(
                fullPath,
                Win32DiskInterop.GENERIC_READ | Win32DiskInterop.GENERIC_WRITE,
                Win32DiskInterop.FILE_SHARE_READ,
                IntPtr.Zero,
                Win32DiskInterop.CREATE_ALWAYS,
                Win32DiskInterop.FILE_ATTRIBUTE_NORMAL | Win32DiskInterop.FILE_FLAG_WRITE_THROUGH,
                IntPtr.Zero);

            if (hWal.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                hWal.Dispose();
                throw new Win32Exception(err, "Cannot create WAL journal file: " + fullPath);
            }

            var journal = new WalMoveJournal(hWal, fullPath, hdr);
            try
            {
                // Materialize all 32 MiB physical extents up front so zero filesystem allocation occurs while target volume is locked
                byte[] zeroChunk = new byte[1048576];
                for (long off = 0; off < JournalTotalBytes; off += zeroChunk.Length)
                    journal.WriteWalExact(off, zeroChunk, zeroChunk.Length);

                journal.WriteHeaderCheckpoint();
                return journal;
            }
            catch
            {
                journal.Dispose();
                try { File.Delete(fullPath); } catch { }
                throw;
            }
        }

        /// <summary>
        /// Executes (or resumes) the WAL-protected sector move.
        /// When <c>|dest - src| &lt; BatchSize</c>, every batch is bounce-buffered into the 16 MiB WAL payload slot
        /// with CRC32C and flushed before writing to the destination.
        /// When <c>|dest - src| &gt;= BatchSize</c>, source and destination of each batch are disjoint, so batches
        /// copy directly and checkpoint the committed cursor after each disk flush.
        /// </summary>
        public void ExecuteMove(
            Func<long, int, byte[]> readDisk,
            Action<long, byte[]> writeDisk,
            Action flushDisk,
            Action<int> onPercent = null,
            Func<int, WalCrashInjectionPoint, bool> crashInjector = null)
        {
            if (readDisk == null) throw new ArgumentNullException("readDisk");
            if (writeDisk == null) throw new ArgumentNullException("writeDisk");

            if (_hdr.SourceOffset == _hdr.DestinationOffset)
            {
                _hdr.CommittedBatches = _hdr.TotalBatches;
                _hdr.State = StateDataCompletePendingTable;
                WriteHeaderCheckpoint();
                return;
            }

            long shift = Math.Abs(_hdr.DestinationOffset - _hdr.SourceOffset);
            bool bounceRequired = shift < _hdr.BatchSize;

            // Step 1: If resuming from a crash where a bounce-buffered batch was already staged in the WAL,
            // replay that exact staged payload from the WAL to the destination BEFORE reading disk sectors
            // (because source sectors for that overlapping batch may already have been partially overwritten!).
            if (_hdr.State == StatePayloadStaged &&
                _hdr.StagedBatchIndex == _hdr.CommittedBatches &&
                _hdr.StagedByteLength > 0 &&
                _hdr.StagedByteLength <= _hdr.BatchSize)
            {
                byte[] stagedPayload = ReadWalExact(PayloadSlotOffset, _hdr.StagedByteLength);
                uint actualCrc = Crc32C.Compute(stagedPayload, 0, stagedPayload.Length);
                if (actualCrc != _hdr.StagedPayloadCrc32C)
                {
                    throw new InvalidDataException(string.Format(
                        "WAL staged payload CRC32C mismatch on batch {0} (expected 0x{1:X8}, got 0x{2:X8}). Aborting to preserve disk state.",
                        _hdr.StagedBatchIndex, _hdr.StagedPayloadCrc32C, actualCrc));
                }

                long replaySrcOff, replayDstOff;
                int replayLen;
                GetBatchGeometry(_hdr.StagedBatchIndex, out replaySrcOff, out replayDstOff, out replayLen);
                if (replayLen != stagedPayload.Length)
                    throw new InvalidDataException("WAL staged payload length does not match batch geometry.");

                writeDisk(replayDstOff, stagedPayload);
                if (flushDisk != null)
                    flushDisk();

                _hdr.CommittedBatches++;
                _hdr.State = StateActiveMoving;
                _hdr.StagedBatchIndex = -1;
                _hdr.StagedByteLength = 0;
                _hdr.StagedPayloadCrc32C = 0u;
                WriteHeaderCheckpoint();
            }

            // Step 2: Execute remaining batches from CommittedBatches .. TotalBatches - 1
            for (int b = _hdr.CommittedBatches; b < _hdr.TotalBatches; b++)
            {
                long batchSrc, batchDst;
                int batchLen;
                GetBatchGeometry(b, out batchSrc, out batchDst, out batchLen);

                byte[] payload = readDisk(batchSrc, batchLen);
                if (payload == null || payload.Length != batchLen)
                    throw new IOException(string.Format("Short read during WAL sector move at offset 0x{0:X}.", batchSrc));

                if (bounceRequired)
                {
                    WriteWalExact(PayloadSlotOffset, payload, batchLen);
                    Win32DiskInterop.FlushFileBuffers(_hWal);

                    _hdr.State = StatePayloadStaged;
                    _hdr.StagedBatchIndex = b;
                    _hdr.StagedByteLength = batchLen;
                    _hdr.StagedPayloadCrc32C = Crc32C.Compute(payload, 0, batchLen);
                    WriteHeaderCheckpoint();

                    if (crashInjector != null && crashInjector(b, WalCrashInjectionPoint.AfterPayloadStagedBeforeDestWrite))
                        throw new IOException("SIMULATED_CRASH:AfterPayloadStagedBeforeDestWrite");
                }

                if (crashInjector != null && crashInjector(b, WalCrashInjectionPoint.MidDestWriteBeforeFlush))
                {
                    // Simulate torn write of only the first half of the destination batch before power loss!
                    int halfLen = ((batchLen / 2) / _hdr.LogicalSectorSize) * _hdr.LogicalSectorSize;
                    if (halfLen > 0)
                    {
                        byte[] torn = new byte[halfLen];
                        Array.Copy(payload, 0, torn, 0, halfLen);
                        writeDisk(batchDst, torn);
                    }
                    throw new IOException("SIMULATED_CRASH:MidDestWriteBeforeFlush");
                }

                writeDisk(batchDst, payload);
                if (flushDisk != null)
                    flushDisk();

                if (crashInjector != null && crashInjector(b, WalCrashInjectionPoint.AfterDestFlushBeforeCursorCommit))
                    throw new IOException("SIMULATED_CRASH:AfterDestFlushBeforeCursorCommit");

                _hdr.CommittedBatches = b + 1;
                _hdr.State = StateActiveMoving;
                _hdr.StagedBatchIndex = -1;
                _hdr.StagedByteLength = 0;
                _hdr.StagedPayloadCrc32C = 0u;
                WriteHeaderCheckpoint();

                if (onPercent != null)
                {
                    int pct = (int)(((long)(b + 1) * 100L) / Math.Max(1, _hdr.TotalBatches));
                    onPercent(pct);
                }
            }

            _hdr.State = StateDataCompletePendingTable;
            WriteHeaderCheckpoint();

            if (crashInjector != null && crashInjector(_hdr.TotalBatches, WalCrashInjectionPoint.AfterAllBatchesBeforeTableCommit))
                throw new IOException("SIMULATED_CRASH:AfterAllBatchesBeforeTableCommit");
        }

        /// <summary>
        /// Called ONLY AFTER Phase C Atomic Partition Table Commit succeeds.
        /// Marks the WAL completed, closes the handle, and deletes the journal file.
        /// </summary>
        public void CompleteAndDelete()
        {
            if (_hWal != null && !_hWal.IsInvalid)
            {
                _hdr.State = StateCompleted;
                WriteHeaderCheckpoint();
                _hWal.Dispose();
                _hWal = null;
            }

            if (!string.IsNullOrEmpty(_walPath) && File.Exists(_walPath))
            {
                try { File.Delete(_walPath); } catch { }
            }
        }

        private void GetBatchGeometry(int batchIndex, out long srcOffset, out long dstOffset, out int length)
        {
            if (_hdr.Direction == 0)
            {
                // Moving LEFT (dest < src): copy Low -> High
                long rel = (long)batchIndex * _hdr.BatchSize;
                long rem = _hdr.TotalLength - rel;
                length = (int)Math.Min(_hdr.BatchSize, rem);
                srcOffset = _hdr.SourceOffset + rel;
                dstOffset = _hdr.DestinationOffset + rel;
            }
            else
            {
                // Moving RIGHT (dest > src): copy High -> Low
                long alreadyCovered = (long)batchIndex * _hdr.BatchSize;
                long endRel = _hdr.TotalLength - alreadyCovered;
                length = (int)Math.Min(_hdr.BatchSize, endRel);
                long startRel = endRel - length;
                srcOffset = _hdr.SourceOffset + startRel;
                dstOffset = _hdr.DestinationOffset + startRel;
            }
        }

        public static List<WalIncompleteJournalInfo> ScanIncompleteJournals(string customDirectory = null)
        {
            var results = new List<WalIncompleteJournalInfo>();
            var dirs = new List<string>();
            if (!string.IsNullOrEmpty(customDirectory))
            {
                dirs.Add(customDirectory);
            }
            else if (!string.IsNullOrEmpty(JournalDirectoryOverride))
            {
                dirs.Add(JournalDirectoryOverride);
            }
            else
            {
                string prog = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (!string.IsNullOrEmpty(prog))
                    dirs.Add(Path.Combine(prog, @"WinParted\Journals"));
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(local))
                {
                    string ld = Path.Combine(local, @"WinParted\Journals");
                    if (!dirs.Contains(ld))
                        dirs.Add(ld);
                }
            }

            for (int d = 0; d < dirs.Count; d++)
            {
                if (!Directory.Exists(dirs[d]))
                    continue;

                string[] files;
                try { files = Directory.GetFiles(dirs[d], "move_*.wal"); }
                catch { continue; }

                for (int f = 0; f < files.Length; f++)
                {
                    HeaderRecord hdr;
                    if (TryReadLatestValidHeaderFromFile(files[f], out hdr) &&
                        hdr.State != StateCompleted)
                    {
                        results.Add(new WalIncompleteJournalInfo
                        {
                            JournalFilePath = files[f],
                            FingerprintToken = hdr.FingerprintToken,
                            PartitionStyle = (PartitionTableStyle)hdr.PartitionStyleInt,
                            GptDiskGuid = hdr.GptDiskGuid,
                            MbrSignature = hdr.MbrSignature,
                            DiskTotalSizeBytes = hdr.DiskTotalSizeBytes,
                            LogicalSectorSize = hdr.LogicalSectorSize,
                            PartitionInstanceId = hdr.PartitionInstanceId,
                            SourceOffset = hdr.SourceOffset,
                            DestinationOffset = hdr.DestinationOffset,
                            TotalLength = hdr.TotalLength,
                            FinalPartitionLength = hdr.FinalPartitionLength,
                            BatchSize = hdr.BatchSize,
                            TotalBatches = hdr.TotalBatches,
                            CommittedBatches = hdr.CommittedBatches,
                            State = hdr.State,
                            TargetDiskDeviceOrImagePath = hdr.TargetPath,
                            IsVirtualImage = hdr.IsVirtualImage
                        });
                    }
                }
            }

            return results;
        }

        public static WalMoveJournal OpenExistingForResume(string walFilePath)
        {
            if (string.IsNullOrEmpty(walFilePath) || !File.Exists(walFilePath))
                throw new FileNotFoundException("WAL journal file not found.", walFilePath);

            HeaderRecord hdr;
            if (!TryReadLatestValidHeaderFromFile(walFilePath, out hdr))
                throw new InvalidDataException("WAL journal file has no valid CRC32C header slot: " + walFilePath);

            SafeFileHandle hWal = Win32DiskInterop.CreateFile(
                walFilePath,
                Win32DiskInterop.GENERIC_READ | Win32DiskInterop.GENERIC_WRITE,
                Win32DiskInterop.FILE_SHARE_READ,
                IntPtr.Zero,
                Win32DiskInterop.OPEN_EXISTING,
                Win32DiskInterop.FILE_ATTRIBUTE_NORMAL | Win32DiskInterop.FILE_FLAG_WRITE_THROUGH,
                IntPtr.Zero);

            if (hWal.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                hWal.Dispose();
                throw new Win32Exception(err, "Cannot open WAL journal for recovery: " + walFilePath);
            }

            return new WalMoveJournal(hWal, walFilePath, hdr);
        }

        /// <summary>
        /// Rolls forward an interrupted WAL journal on <paramref name="targetDisk"/> to full completion,
        /// updates filesystem boot-sector offset metadata (exFAT/FAT/NTFS) if needed, commits the updated
        /// partition table, and deletes the completed WAL.
        /// </summary>
        public static void RollForwardAndCommit(
            WalIncompleteJournalInfo info,
            DiskInfo targetDisk,
            Action<int> onPercent = null,
            Action<string> onLog = null)
        {
            if (info == null) throw new ArgumentNullException("info");
            if (targetDisk == null) throw new ArgumentNullException("targetDisk");

            DiskFingerprint liveFp = DiskFingerprint.FromDisk(targetDisk);
            if ((int)liveFp.PartitionStyle != (int)info.PartitionStyle ||
                liveFp.TotalSizeBytes != info.DiskTotalSizeBytes ||
                liveFp.LogicalSectorSize != info.LogicalSectorSize ||
                (info.PartitionStyle == PartitionTableStyle.GPT && liveFp.GptDiskGuid != info.GptDiskGuid) ||
                (info.PartitionStyle == PartitionTableStyle.MBR && liveFp.MbrSignature != info.MbrSignature))
            {
                throw new InvalidOperationException("Target disk hardware identity does not match the WAL journal fingerprint.");
            }

            PartitionEntry targetPart = null;
            for (int i = 0; i < targetDisk.Partitions.Count; i++)
            {
                PartitionEntry p = targetDisk.Partitions[i];
                p.EnsureInstanceId(targetDisk.MbrSignature);
                if (p.PartitionInstanceId == info.PartitionInstanceId ||
                    p.StartingOffset == info.SourceOffset ||
                    p.StartingOffset == info.DestinationOffset)
                {
                    targetPart = p;
                    break;
                }
            }

            if (targetPart == null)
                throw new InvalidOperationException("Could not locate target partition for WAL recovery on disk.");

            if (onLog != null)
            {
                onLog(string.Format(
                    "Resuming WAL journal ({0}/{1} batches committed) -> moving 0x{2:X} to 0x{3:X}...",
                    info.CommittedBatches, info.TotalBatches, info.SourceOffset, info.DestinationOffset));
            }

            using (WalMoveJournal wal = OpenExistingForResume(info.JournalFilePath))
            {
                if (targetDisk.IsVirtualImage)
                {
                    using (FileStream fs = RawDiskEngine.OpenVirtualImageReadWriteStream(targetDisk))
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
                                if (r != len) throw new EndOfStreamException("Unexpected EOF during virtual WAL recovery.");
                                return b;
                            },
                            delegate(long off, byte[] data)
                            {
                                fs.Seek(off, SeekOrigin.Begin);
                                fs.Write(data, 0, data.Length);
                            },
                            delegate() { WinParted.Interop.Win32DiskInterop.FlushFileStreamToDisk(fs); },
                            onPercent);
                    }

                    targetPart.StartingOffset = info.DestinationOffset;
                    if (info.FinalPartitionLength > 0)
                        targetPart.PartitionLength = info.FinalPartitionLength;
                    if (targetPart.IsLogical)
                        targetPart.EbrHeaderOffset = 0; // NormalizeMbrTopology will compute clean 1 MiB EBR header

                    RawDiskEngine.SyncBootSectorHiddenOffsetAfterMove(targetDisk, targetPart, null);
                    RawDiskEngine.WritePartitionTable(targetDisk);
                    if (targetDisk.VhdFormat == VhdContainerFormat.FixedVhd)
                    {
                        using (FileStream vhdFs = new FileStream(targetDisk.BackingFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                        {
                            VhdContainerHelper.EnsureFixedVhdFooterPreserved(vhdFs, targetDisk.TotalSizeBytes, targetDisk.FixedVhdFooterBytes);
                        }
                    }
                }
                else
                {
                    long maxSpan = Math.Max(info.TotalLength, info.FinalPartitionLength);
                    using (var session = new Win32DiskInterop.PhysicalRawSession(
                        targetDisk.DiskNumber,
                        targetDisk.DevicePath,
                        targetDisk.LogicalSectorSize,
                        info.SourceOffset,
                        maxSpan,
                        info.DestinationOffset,
                        maxSpan,
                        allowDestructiveForceDismount: false,
                        removeDriveLettersOnLocked: false))
                    {
                        wal.ExecuteMove(
                            delegate(long off, int len) { return session.ReadAt(off, len); },
                            delegate(long off, byte[] data) { session.WriteAt(off, data); },
                            delegate() { session.Flush(); },
                            onPercent);

                        targetPart.StartingOffset = info.DestinationOffset;
                        if (info.FinalPartitionLength > 0)
                            targetPart.PartitionLength = info.FinalPartitionLength;
                        if (targetPart.IsLogical)
                            targetPart.EbrHeaderOffset = 0;

                        RawDiskEngine.SyncBootSectorHiddenOffsetAfterMove(targetDisk, targetPart, session);
                        Win32DiskInterop.CommitDriveLayoutChangedOnly(targetDisk, session);
                    }
                }

                wal.CompleteAndDelete();
            }

            if (onLog != null)
                onLog("WAL roll-forward recovery and atomic partition table commit completed cleanly.");
        }

        private void WriteHeaderCheckpoint()
        {
            _sequence++;
            _hdr.Sequence = _sequence;

            byte[] block = SerializeHeader(_hdr);
            long slotOffset = ((_sequence & 1UL) == 1UL) ? HeaderSlotAOffset : HeaderSlotBOffset;
            WriteWalExact(slotOffset, block, block.Length);
            Win32DiskInterop.FlushFileBuffers(_hWal);
        }

        private static byte[] SerializeHeader(HeaderRecord h)
        {
            byte[] buf = new byte[HeaderSlotBytes];
            Array.Copy(MagicBytes, 0, buf, 0, 8);
            BitConverter.GetBytes((uint)1).CopyTo(buf, 8); // Version = 1
            BitConverter.GetBytes(h.State).CopyTo(buf, 12);
            BitConverter.GetBytes(h.Sequence).CopyTo(buf, 16);
            BitConverter.GetBytes(h.LogicalSectorSize).CopyTo(buf, 24);
            BitConverter.GetBytes(h.PartitionStyleInt).CopyTo(buf, 28);
            BitConverter.GetBytes(h.MbrSignature).CopyTo(buf, 32);
            BitConverter.GetBytes(h.IsVirtualImage ? 1 : 0).CopyTo(buf, 36);
            h.GptDiskGuid.ToByteArray().CopyTo(buf, 40);
            BitConverter.GetBytes(h.DiskTotalSizeBytes).CopyTo(buf, 56);
            h.PartitionInstanceId.ToByteArray().CopyTo(buf, 64);
            BitConverter.GetBytes(h.SourceOffset).CopyTo(buf, 80);
            BitConverter.GetBytes(h.DestinationOffset).CopyTo(buf, 88);
            BitConverter.GetBytes(h.TotalLength).CopyTo(buf, 96);
            BitConverter.GetBytes(h.FinalPartitionLength).CopyTo(buf, 104);
            BitConverter.GetBytes(h.BatchSize).CopyTo(buf, 112);
            BitConverter.GetBytes(h.Direction).CopyTo(buf, 116);
            BitConverter.GetBytes(h.TotalBatches).CopyTo(buf, 120);
            BitConverter.GetBytes(h.CommittedBatches).CopyTo(buf, 124);
            BitConverter.GetBytes(h.StagedBatchIndex).CopyTo(buf, 128);
            BitConverter.GetBytes(h.StagedByteLength).CopyTo(buf, 132);
            BitConverter.GetBytes(h.StagedPayloadCrc32C).CopyTo(buf, 136);

            byte[] fpBytes = Encoding.UTF8.GetBytes(h.FingerprintToken ?? string.Empty);
            int fpLen = Math.Min(64, fpBytes.Length);
            BitConverter.GetBytes(fpLen).CopyTo(buf, 144);
            Array.Copy(fpBytes, 0, buf, 148, fpLen);

            byte[] pathBytes = Encoding.UTF8.GetBytes(h.TargetPath ?? string.Empty);
            int pathLen = Math.Min(1024, pathBytes.Length);
            BitConverter.GetBytes(pathLen).CopyTo(buf, 216);
            Array.Copy(pathBytes, 0, buf, 220, pathLen);

            uint hdrCrc = Crc32C.Compute(buf, 0, HeaderSlotBytes - 4);
            BitConverter.GetBytes(hdrCrc).CopyTo(buf, HeaderSlotBytes - 4);
            return buf;
        }

        private static bool TryDeserializeHeader(byte[] buf, out HeaderRecord h)
        {
            h = new HeaderRecord();
            if (buf == null || buf.Length < HeaderSlotBytes)
                return false;

            for (int i = 0; i < 8; i++)
            {
                if (buf[i] != MagicBytes[i])
                    return false;
            }

            uint expectedCrc = BitConverter.ToUInt32(buf, HeaderSlotBytes - 4);
            uint actualCrc = Crc32C.Compute(buf, 0, HeaderSlotBytes - 4);
            if (expectedCrc != actualCrc)
                return false;

            uint ver = BitConverter.ToUInt32(buf, 8);
            if (ver != 1u)
                return false;

            h.State = BitConverter.ToUInt32(buf, 12);
            h.Sequence = BitConverter.ToUInt64(buf, 16);
            h.LogicalSectorSize = BitConverter.ToInt32(buf, 24);
            h.PartitionStyleInt = BitConverter.ToInt32(buf, 28);
            h.MbrSignature = BitConverter.ToUInt32(buf, 32);
            h.IsVirtualImage = BitConverter.ToInt32(buf, 36) != 0;

            byte[] gptB = new byte[16];
            Array.Copy(buf, 40, gptB, 0, 16);
            h.GptDiskGuid = new Guid(gptB);
            h.DiskTotalSizeBytes = BitConverter.ToInt64(buf, 56);

            byte[] partB = new byte[16];
            Array.Copy(buf, 64, partB, 0, 16);
            h.PartitionInstanceId = new Guid(partB);

            h.SourceOffset = BitConverter.ToInt64(buf, 80);
            h.DestinationOffset = BitConverter.ToInt64(buf, 88);
            h.TotalLength = BitConverter.ToInt64(buf, 96);
            h.FinalPartitionLength = BitConverter.ToInt64(buf, 104);
            h.BatchSize = BitConverter.ToInt32(buf, 112);
            h.Direction = BitConverter.ToInt32(buf, 116);
            h.TotalBatches = BitConverter.ToInt32(buf, 120);
            h.CommittedBatches = BitConverter.ToInt32(buf, 124);
            h.StagedBatchIndex = BitConverter.ToInt32(buf, 128);
            h.StagedByteLength = BitConverter.ToInt32(buf, 132);
            h.StagedPayloadCrc32C = BitConverter.ToUInt32(buf, 136);

            int fpLen = BitConverter.ToInt32(buf, 144);
            h.FingerprintToken = (fpLen > 0 && fpLen <= 64) ? Encoding.UTF8.GetString(buf, 148, fpLen) : string.Empty;

            int pathLen = BitConverter.ToInt32(buf, 216);
            h.TargetPath = (pathLen > 0 && pathLen <= 1024) ? Encoding.UTF8.GetString(buf, 220, pathLen) : string.Empty;

            return h.Sequence > 0 && h.BatchSize > 0 && h.TotalLength > 0;
        }

        private static bool TryReadLatestValidHeaderFromFile(string path, out HeaderRecord best)
        {
            best = new HeaderRecord();
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < HeaderSlotBytes * 2)
                        return false;

                    byte[] slotA = new byte[HeaderSlotBytes];
                    byte[] slotB = new byte[HeaderSlotBytes];
                    if (fs.Read(slotA, 0, HeaderSlotBytes) != HeaderSlotBytes)
                        return false;
                    if (fs.Read(slotB, 0, HeaderSlotBytes) != HeaderSlotBytes)
                        return false;

                    HeaderRecord hdrA, hdrB;
                    bool okA = TryDeserializeHeader(slotA, out hdrA);
                    bool okB = TryDeserializeHeader(slotB, out hdrB);

                    if (okA && okB)
                    {
                        best = hdrB.Sequence >= hdrA.Sequence ? hdrB : hdrA;
                        return true;
                    }
                    if (okA)
                    {
                        best = hdrA;
                        return true;
                    }
                    if (okB)
                    {
                        best = hdrB;
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private void WriteWalExact(long offset, byte[] data, int length)
        {
            long newPos;
            if (!Win32DiskInterop.SetFilePointerEx(_hWal, offset, out newPos, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetFilePointerEx failed on WAL journal.");

            byte[] buf = data;
            if (length != data.Length)
            {
                buf = new byte[length];
                Array.Copy(data, 0, buf, 0, length);
            }

            uint written;
            if (!Win32DiskInterop.WriteFile(_hWal, buf, (uint)length, out written, IntPtr.Zero) || written != (uint)length)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WriteFile failed on WAL journal.");
        }

        private byte[] ReadWalExact(long offset, int length)
        {
            long newPos;
            if (!Win32DiskInterop.SetFilePointerEx(_hWal, offset, out newPos, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetFilePointerEx failed reading WAL journal.");

            byte[] buf = new byte[length];
            uint read;
            if (!Win32DiskInterop.ReadFile(_hWal, buf, (uint)length, out read, IntPtr.Zero) || read != (uint)length)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ReadFile failed reading WAL journal.");

            return buf;
        }

        public void Dispose()
        {
            if (_hWal != null)
            {
                try
                {
                    if (!_hWal.IsInvalid)
                        Win32DiskInterop.FlushFileBuffers(_hWal);
                }
                catch { }
                try { _hWal.Dispose(); } catch { }
                _hWal = null;
            }
        }
    }
}
