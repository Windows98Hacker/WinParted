using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WinParted.Interop;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// Snapshot of progress, throughput, cancellation availability, and status log details emitted during queued operation execution.
    /// </summary>
    public sealed class OperationProgressReport
    {
        public int OperationIndex { get; set; }
        public int TotalOperations { get; set; }
        public string OperationSummary { get; set; }
        public string CurrentStage { get; set; }
        public int OperationPercent { get; set; }
        public int OverallPercent { get; set; }
        public long BytesProcessed { get; set; }
        public long BytesTotal { get; set; }
        public double ThroughputMiBPerSec { get; set; }
        public bool IsIndeterminateStage { get; set; }
        public bool CanCancelMidOperation { get; set; }
        public string LogLine { get; set; }
        public bool IsOperationComplete { get; set; }
        public bool IsOperationFailed { get; set; }
        public bool IsOperationCancelled { get; set; }
    }

    /// <summary>
    /// Coordinates fingerprint-bound queued partition operations, full-replay dependency validation,
    /// Move+Format coalescing, Two-Tier Cancellation, and crash-safe 3-phase execution across virtual
    /// images (<c>.img</c> / Fixed <c>.vhd</c>) and physical drives (VDS + WAL + <c>PhysicalRawSession</c>).
    /// </summary>
    public class OperationQueueManager
    {
        private readonly List<DiskInfo> _baselineDisks = new List<DiskInfo>();
        private readonly List<PendingOperation> _queue = new List<PendingOperation>();

        private volatile bool _stopAfterCurrentOp;
        private volatile bool _cancelCurrentMidOp;
        private volatile bool _canCancelCurrentMidOp;

        public System.Collections.ObjectModel.ReadOnlyCollection<DiskInfo> BaselineDisks { get { return _baselineDisks.AsReadOnly(); } }
        public System.Collections.ObjectModel.ReadOnlyCollection<PendingOperation> Queue { get { return _queue.AsReadOnly(); } }
        public int PendingCount { get { return _queue.Count; } }

        public bool StopAfterCurrentRequested { get { return _stopAfterCurrentOp; } }
        public bool MidOpCancelRequested { get { return _cancelCurrentMidOp; } }
        public bool CanCancelCurrentMidOp { get { return _canCancelCurrentMidOp; } }

        public void RequestStopAfterCurrentOp()
        {
            _stopAfterCurrentOp = true;
        }

        public void RequestMidOpCancel()
        {
            _stopAfterCurrentOp = true;
            if (_canCancelCurrentMidOp)
                _cancelCurrentMidOp = true;
        }

        public void ResetCancellationFlags()
        {
            _stopAfterCurrentOp = false;
            _cancelCurrentMidOp = false;
            _canCancelCurrentMidOp = false;
        }

        public void SetBaselineDisks(IEnumerable<DiskInfo> physicalDisks, IEnumerable<DiskInfo> virtualDisks)
        {
            _baselineDisks.Clear();
            if (physicalDisks != null)
            {
                foreach (var d in physicalDisks)
                {
                    EnsureDiskPartitionIds(d);
                    _baselineDisks.Add(d);
                }
            }
            if (virtualDisks != null)
            {
                foreach (var d in virtualDisks)
                {
                    EnsureDiskPartitionIds(d);
                    _baselineDisks.Add(d);
                }
            }
        }

        private static void EnsureDiskPartitionIds(DiskInfo disk)
        {
            if (disk == null || disk.Partitions == null) return;
            for (int i = 0; i < disk.Partitions.Count; i++)
            {
                if (!disk.Partitions[i].IsUnallocated && !disk.Partitions[i].IsExtendedContainer)
                    disk.Partitions[i].EnsureInstanceId(disk.MbrSignature);
            }
        }

        public void ReplaceOrAddVirtualDisk(DiskInfo vdisk)
        {
            if (vdisk == null) return;
            EnsureDiskPartitionIds(vdisk);
            int idx = _baselineDisks.FindIndex(d => d.IsVirtualImage && string.Equals(d.BackingFilePath, vdisk.BackingFilePath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                _baselineDisks[idx] = vdisk;
            else
                _baselineDisks.Add(vdisk);
        }

        public DiskInfo GetBaselineDisk(int diskNumber)
        {
            return _baselineDisks.FirstOrDefault(d => d.DiskNumber == diskNumber);
        }

        public List<DiskInfo> GetAllPreviewDisks()
        {
            var result = new List<DiskInfo>();
            foreach (var d in _baselineDisks)
                result.Add(GetPreviewDisk(d.DiskNumber));
            return result;
        }

        public DiskInfo GetPreviewDisk(int diskNumber)
        {
            var baseline = GetBaselineDisk(diskNumber);
            if (baseline == null) return null;

            var preview = baseline.Clone();
            EnsureDiskPartitionIds(preview);
            foreach (var op in _queue.Where(o => o.TargetDiskNumber == diskNumber))
                ApplyOperationToModel(preview, op);

            RenumberPartitions(preview);
            return preview;
        }

        /// <summary>
        /// Exact zero-fuzzy partition resolver: matches strictly by <see cref="PendingOperation.TargetPartitionInstanceId"/>
        /// or exact <c>StartingOffset</c> (and <c>PartitionLength</c> when specified).
        /// </summary>
        private static PartitionEntry FindTargetPartitionExact(DiskInfo disk, PendingOperation op)
        {
            if (disk == null || disk.Partitions == null || op == null)
                return null;

            if (op.TargetPartitionInstanceId != Guid.Empty)
            {
                for (int i = 0; i < disk.Partitions.Count; i++)
                {
                    var p = disk.Partitions[i];
                    if (p.IsUnallocated || p.IsExtendedContainer) continue;
                    p.EnsureInstanceId(disk.MbrSignature);
                    if (p.PartitionInstanceId == op.TargetPartitionInstanceId)
                        return p;
                }
            }

            for (int i = 0; i < disk.Partitions.Count; i++)
            {
                var p = disk.Partitions[i];
                if (p.IsUnallocated || p.IsExtendedContainer) continue;
                if (p.StartingOffset == op.OriginalStartOffset &&
                    (op.OriginalLength <= 0 || p.PartitionLength == op.OriginalLength))
                {
                    return p;
                }
            }

            return null;
        }

        /// <summary>
        /// Validates capability rules, OS boot/pagefile/crashdump protection, BitLocker &amp; Swap hibernation state,
        /// volume manager locks (LDM / Storage Spaces / RAID), and full layout invariants before appending to the queue.
        /// Also coalesces redundant data moves when a moved/resized partition is immediately formatted.
        /// </summary>
        public void Enqueue(PendingOperation op)
        {
            if (op == null) throw new ArgumentNullException("op");
            var baseline = GetBaselineDisk(op.TargetDiskNumber);
            if (baseline == null)
                throw new InvalidOperationException("Target disk #" + op.TargetDiskNumber + " is not available.");

            if (string.IsNullOrEmpty(op.TargetDiskPath))
                op.TargetDiskPath = baseline.DevicePath;
            if (op.TargetFingerprint == null)
                op.TargetFingerprint = baseline.GetFingerprint();

            if (baseline.IsVolumeManagerLocked && op.Type != OperationType.CheckPartition)
            {
                throw new InvalidOperationException(
                    "Volume Manager Guardrail: Cannot modify partitions on this disk because it is managed by a multi-extent volume manager (" +
                    baseline.VolumeManagerLockReason + ").");
            }

            if (baseline.IsVirtualImage &&
                (baseline.VhdFormat == VhdContainerFormat.DynamicVhd ||
                 baseline.VhdFormat == VhdContainerFormat.DifferencingVhd ||
                 baseline.VhdFormat == VhdContainerFormat.Vhdx) &&
                !baseline.IsLoopbackAttachedVhd)
            {
                throw new InvalidOperationException(
                    "Dynamic/Differencing VHD and VHDX containers use non-linear block allocation tables. Attach the image via Device -> Attach Virtual Disk (Admin) first.");
            }

            var simulated = GetPreviewDisk(op.TargetDiskNumber);
            PartitionEntry targetPart = null;
            if (op.Type != OperationType.CreatePartition &&
                op.Type != OperationType.CreatePartitionTable &&
                op.Type != OperationType.RestorePartitionTable &&
                op.Type != OperationType.CopyPartition)
            {
                targetPart = FindTargetPartitionExact(simulated, op);
                if (targetPart == null)
                {
                    throw new InvalidOperationException(string.Format(
                        "Target partition at exact offset 0x{0:X} was not found in the current simulated layout.",
                        op.OriginalStartOffset));
                }
                op.TargetPartitionInstanceId = targetPart.EnsureInstanceId(simulated.MbrSignature);
                op.OriginalStartOffset = targetPart.StartingOffset;
                op.OriginalLength = targetPart.PartitionLength;
                op.TargetPartitionNumber = targetPart.PartitionNumber;
            }

            ValidateOperationCapabilitiesAndGuards(baseline, simulated, targetPart, op);

            ApplyOperationToModel(simulated, op);
            RenumberPartitions(simulated);

            if (op.Type != OperationType.RestorePartitionTable && op.Type != OperationType.CheckPartition)
            {
                string err;
                if (!RawDiskEngine.ValidatePartitionTable(simulated, out err))
                    throw new InvalidOperationException("Unsafe partition operation rejected: " + err);
            }

            if (string.IsNullOrEmpty(op.DiskPartScript))
                op.DiskPartScript = BuildDiskPartScript(op, simulated.PartitionStyle);

            // Coalesce: if formatting a partition that was moved/resized earlier in the queue (and not read by an intervening CopyPartition),
            // mark the prior ResizeMovePartition to skip pointless sector data copying!
            if (op.Type == OperationType.FormatPartition && op.TargetPartitionInstanceId != Guid.Empty)
            {
                TryCoalescePriorMoveWithFormat(op);
            }

            _queue.Add(op);
        }

        private void ValidateOperationCapabilitiesAndGuards(
            DiskInfo baseline,
            DiskInfo simulated,
            PartitionEntry targetPart,
            PendingOperation op)
        {
            bool isUnattachedImg = baseline.IsVirtualImage && !baseline.IsLoopbackAttachedVhd;

            // 1. OS Ground-Truth Protection (System, Boot/ESP, Pagefile, CrashDump, Hibernation)
            if (!baseline.IsVirtualImage && baseline.IsSystemDisk)
            {
                if (op.Type == OperationType.CreatePartitionTable || op.Type == OperationType.RestorePartitionTable)
                {
                    throw new InvalidOperationException(
                        "Safety Guardrail: Cannot erase or replace the partition table on a disk hosting active Windows OS/boot/pagefile volumes.");
                }
            }

            if (!baseline.IsVirtualImage && targetPart != null && targetPart.IsSystemOrBoot)
            {
                string reasonDetail = !string.IsNullOrEmpty(targetPart.OsProtectionReason)
                    ? (" (" + targetPart.OsProtectionReason + ")")
                    : string.Empty;

                if (op.Type == OperationType.DeletePartition ||
                    op.Type == OperationType.FormatPartition ||
                    op.Type == OperationType.WipePartition)
                {
                    throw new InvalidOperationException(
                        "Safety Guardrail: Cannot delete, format, or wipe an active Windows OS/boot/pagefile/dump partition" + reasonDetail + ".");
                }

                if (op.Type == OperationType.ResizeMovePartition)
                {
                    if (op.StartOffset != targetPart.StartingOffset)
                    {
                        throw new InvalidOperationException(
                            "Safety Guardrail: Cannot move the starting LBA of an active Windows OS/boot/pagefile partition" + reasonDetail + " while Windows is running.");
                    }

                    bool isOnlineVdsCapable =
                        targetPart.FileSystem == FileSystemType.NTFS ||
                        targetPart.FileSystem == FileSystemType.ReFS ||
                        (targetPart.IsBitLockerEncrypted && targetPart.IsBitLockerUnlocked);
                    if (!isOnlineVdsCapable)
                    {
                        throw new InvalidOperationException(
                            "Safety Guardrail: Online resize of active OS-protected partition" + reasonDetail + " is only supported via VDS on NTFS/ReFS volumes.");
                    }
                }
            }

            // 2. Per-operation capability matrix & filesystem invariants
            string capReason;
            switch (op.Type)
            {
                case OperationType.CreatePartition:
                    if (!FileSystemCapabilities.CanFormat(op.NewFileSystem, isUnattachedImg, out capReason))
                        throw new NotSupportedException(capReason);
                    ValidateFormatSizeBounds(op.NewFileSystem, op.Length, simulated.LogicalSectorSize);
                    break;

                case OperationType.FormatPartition:
                    if (!FileSystemCapabilities.CanFormat(op.NewFileSystem, isUnattachedImg, out capReason))
                        throw new NotSupportedException(capReason);
                    ValidateFormatSizeBounds(op.NewFileSystem, targetPart.PartitionLength, simulated.LogicalSectorSize);
                    break;

                case OperationType.ResizeMovePartition:
                    bool sizeChanged = op.Length != targetPart.PartitionLength;
                    bool offsetChanged = op.StartOffset != targetPart.StartingOffset;

                    if (offsetChanged)
                    {
                        if (!FileSystemCapabilities.CanMoveOrClone(targetPart.FileSystem, targetPart.IsBitLockerEncrypted, out capReason))
                            throw new NotSupportedException(capReason);
                    }

                    if (sizeChanged)
                    {
                        if (targetPart.FileSystem == FileSystemType.LinuxSwap && targetPart.IsSwapHibernated)
                        {
                            throw new InvalidOperationException(
                                "Linux Swap partition contains an active hibernation image (S1SUSPEND/S2SUSPEND). Resume the hibernated Linux OS before resizing.");
                        }

                        if (!FileSystemCapabilities.CanResize(targetPart.FileSystem, isUnattachedImg, targetPart.IsBitLockerUnlocked, out capReason))
                            throw new NotSupportedException(capReason);

                        if (targetPart.VdsMinPartitionSizeBytes.HasValue && op.Length < targetPart.VdsMinPartitionSizeBytes.Value)
                        {
                            throw new InvalidOperationException(string.Format(
                                "Target size ({0}) is smaller than Windows VDS minimum shrink boundary ({1}) due to unmovable MFT/system/snapshot clusters.",
                                ByteFormatter.FormatBytes(op.Length),
                                ByteFormatter.FormatBytes(targetPart.VdsMinPartitionSizeBytes.Value)));
                        }

                        ValidateFormatSizeBounds(targetPart.FileSystem, op.Length, simulated.LogicalSectorSize);
                    }
                    break;

                case OperationType.CopyPartition:
                    DiskInfo srcDisk = null;
                    if (!string.IsNullOrEmpty(op.SourceDiskPath))
                        srcDisk = _baselineDisks.FirstOrDefault(d => string.Equals(d.DevicePath, op.SourceDiskPath, StringComparison.OrdinalIgnoreCase));
                    if (srcDisk == null)
                        srcDisk = GetBaselineDisk(op.SourceDiskNumber) ?? baseline;

                    var srcPreview = GetPreviewDisk(srcDisk.DiskNumber) ?? srcDisk;
                    var srcPart = srcPreview.Partitions.FirstOrDefault(p => !p.IsUnallocated && p.StartingOffset == op.SourceStartOffset);
                    bool srcBitLocker = (srcPart != null && srcPart.IsBitLockerEncrypted) || op.NewFileSystem == FileSystemType.BitLocker;
                    if (!FileSystemCapabilities.CanMoveOrClone(op.NewFileSystem, srcBitLocker, out capReason))
                        throw new NotSupportedException(capReason);

                    if (op.Length < op.SourceLength)
                        throw new InvalidOperationException("Destination partition for Clone cannot be smaller than the source partition.");
                    if (op.Length > op.SourceLength)
                    {
                        if (!FileSystemCapabilities.CanResize(op.NewFileSystem, isUnattachedImg, false, out capReason))
                            throw new NotSupportedException("Cannot auto-expand cloned filesystem: " + capReason);
                    }
                    if (op.SourceFingerprint == null)
                        op.SourceFingerprint = srcDisk.GetFingerprint();
                    break;

                case OperationType.ChangeLabel:
                    if (targetPart.FileSystem == FileSystemType.LinuxSwap && targetPart.IsSwapHibernated)
                        throw new InvalidOperationException("Cannot relabel a Linux Swap partition containing an active hibernation image.");
                    if (!string.IsNullOrEmpty(op.NewLabel) && op.NewLabel != targetPart.Label)
                    {
                        if (!FileSystemCapabilities.CanRelabelInPlace(targetPart.FileSystem, isUnattachedImg, out capReason))
                            throw new NotSupportedException(capReason);
                    }
                    break;

                case OperationType.CheckPartition:
                    bool dummyRepair;
                    string dummyDesc;
                    if (!FileSystemCapabilities.CanCheck(targetPart.FileSystem, isUnattachedImg, out dummyRepair, out dummyDesc))
                        throw new NotSupportedException("Integrity check is not available for " + FileSystemColors.GetDisplayName(targetPart.FileSystem) + ".");
                    break;
            }
        }

        private static void ValidateFormatSizeBounds(FileSystemType fs, long lengthBytes, int sectorSize)
        {
            int sec = Math.Max(512, sectorSize);
            if (fs == FileSystemType.FAT32 || fs == FileSystemType.EfiSystem)
            {
                long minBytes = Math.Max(33L * 1048576L, 66000L * sec);
                long maxBytes = (long)uint.MaxValue * sec;
                if (lengthBytes < minBytes)
                {
                    throw new InvalidOperationException(string.Format(
                        "FAT32 requires at least 65,525 clusters (~{0} at {1}B sectors). Choose FAT16 for tiny partitions or increase partition size.",
                        ByteFormatter.FormatBytes(minBytes), sec));
                }
                if (lengthBytes > maxBytes)
                {
                    throw new InvalidOperationException(string.Format(
                        "FAT32 volume size ({0}) exceeds the 32-bit sector limit ({1}). Choose exFAT or NTFS.",
                        ByteFormatter.FormatBytes(lengthBytes), ByteFormatter.FormatBytes(maxBytes)));
                }
            }
            else if (fs == FileSystemType.FAT16)
            {
                if (lengthBytes < 4L * 1048576L || lengthBytes > 4096L * 1048576L)
                    throw new InvalidOperationException("FAT16 partition size must be between 4 MiB and 4 GiB.");
            }
            else if (fs == FileSystemType.Ext2 || fs == FileSystemType.Ext3 || fs == FileSystemType.Ext4)
            {
                if (lengthBytes < 4L * 1048576L)
                    throw new InvalidOperationException("Ext2/3/4 partition size must be at least 4 MiB.");
            }
            else if (fs == FileSystemType.NTFS || fs == FileSystemType.WindowsRecovery)
            {
                if (lengthBytes < 4L * 1048576L)
                    throw new InvalidOperationException("NTFS partition size must be at least 4 MiB.");
            }
        }

        private void TryCoalescePriorMoveWithFormat(PendingOperation formatOp)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                var prev = _queue[i];
                if (prev.TargetDiskNumber != formatOp.TargetDiskNumber)
                {
                    // Check if a CopyPartition on another disk reads from this partition!
                    if (prev.Type == OperationType.CopyPartition &&
                        prev.SourceDiskNumber == formatOp.TargetDiskNumber &&
                        prev.SourceStartOffset == formatOp.OriginalStartOffset)
                    {
                        return;
                    }
                    continue;
                }

                if (prev.Type == OperationType.CopyPartition &&
                    prev.SourceDiskNumber == formatOp.TargetDiskNumber &&
                    prev.SourceStartOffset == formatOp.OriginalStartOffset)
                {
                    return;
                }

                if (prev.Type == OperationType.ResizeMovePartition &&
                    prev.TargetPartitionInstanceId == formatOp.TargetPartitionInstanceId)
                {
                    prev.CoalescedSkipDataMove = true;
                }
            }
        }

        private void RecomputeCoalescedMoveFlags()
        {
            for (int i = 0; i < _queue.Count; i++)
                _queue[i].CoalescedSkipDataMove = false;

            for (int i = 0; i < _queue.Count; i++)
            {
                var op = _queue[i];
                if (op.Type != OperationType.FormatPartition || op.TargetPartitionInstanceId == Guid.Empty)
                    continue;

                for (int j = i - 1; j >= 0; j--)
                {
                    var prev = _queue[j];
                    if (prev.Type == OperationType.CopyPartition &&
                        prev.SourceDiskNumber == op.TargetDiskNumber &&
                        (prev.SourcePartitionInstanceId == op.TargetPartitionInstanceId || prev.SourceStartOffset == op.OriginalStartOffset))
                    {
                        break;
                    }
                    if (prev.TargetDiskNumber == op.TargetDiskNumber &&
                        prev.Type == OperationType.ResizeMovePartition &&
                        prev.TargetPartitionInstanceId == op.TargetPartitionInstanceId)
                    {
                        prev.CoalescedSkipDataMove = true;
                    }
                }
            }
        }

        /// <summary>
        /// Checks whether removing the last operation (globally or for <paramref name="diskNumber"/>) leaves all
        /// remaining queued operations 100% valid when replayed from the baseline disk state.
        /// If later operations depend on the undone operation (e.g., Move B into space freed by Shrink A),
        /// returns <c>false</c> and populates <paramref name="dependentOps"/>.
        /// </summary>
        public bool CanUndoWithoutCascade(int? diskNumber, out PendingOperation targetOp, out List<PendingOperation> dependentOps)
        {
            targetOp = null;
            dependentOps = new List<PendingOperation>();

            int removeIdx = -1;
            if (diskNumber.HasValue)
            {
                for (int i = _queue.Count - 1; i >= 0; i--)
                {
                    if (_queue[i].TargetDiskNumber == diskNumber.Value)
                    {
                        removeIdx = i;
                        break;
                    }
                }
            }
            else if (_queue.Count > 0)
            {
                removeIdx = _queue.Count - 1;
            }

            if (removeIdx < 0)
                return false;

            targetOp = _queue[removeIdx];
            var candidateQueue = new List<PendingOperation>();
            for (int i = 0; i < _queue.Count; i++)
            {
                if (i != removeIdx)
                    candidateQueue.Add(_queue[i]);
            }

            // Replay candidateQueue from baseline across all affected disks
            var simDisks = new Dictionary<int, DiskInfo>();
            for (int d = 0; d < _baselineDisks.Count; d++)
            {
                var clone = _baselineDisks[d].Clone();
                EnsureDiskPartitionIds(clone);
                simDisks[clone.DiskNumber] = clone;
            }

            bool allValid = true;
            for (int i = 0; i < candidateQueue.Count; i++)
            {
                PendingOperation op = candidateQueue[i];
                if (i < removeIdx)
                {
                    DiskInfo preDisk;
                    if (simDisks.TryGetValue(op.TargetDiskNumber, out preDisk))
                    {
                        ApplyOperationToModel(preDisk, op);
                        RenumberPartitions(preDisk);
                    }
                    continue;
                }

                DiskInfo simDisk;
                if (!simDisks.TryGetValue(op.TargetDiskNumber, out simDisk))
                {
                    allValid = false;
                    dependentOps.Add(op);
                    continue;
                }

                try
                {
                    var testClone = simDisk.Clone();
                    if (op.Type == OperationType.CopyPartition)
                    {
                        DiskInfo srcSim;
                        if (simDisks.TryGetValue(op.SourceDiskNumber, out srcSim))
                        {
                            bool srcExists = srcSim.Partitions.Any(p =>
                                !p.IsUnallocated &&
                                p.StartingOffset == op.SourceStartOffset &&
                                p.PartitionLength == op.SourceLength);
                            if (!srcExists)
                                throw new InvalidOperationException("Cloned source partition no longer exists at expected offset.");
                        }
                    }

                    ApplyOperationToModel(testClone, op);
                    RenumberPartitions(testClone);
                    if (op.Type != OperationType.RestorePartitionTable && op.Type != OperationType.CheckPartition)
                    {
                        string err;
                        if (!RawDiskEngine.ValidatePartitionTable(testClone, out err))
                            throw new InvalidOperationException(err);
                    }

                    // Operation replayed cleanly; commit to simDisk so subsequent ops test against it
                    ApplyOperationToModel(simDisk, op);
                    RenumberPartitions(simDisk);
                }
                catch
                {
                    allValid = false;
                    dependentOps.Add(op);
                }
            }

            return allValid;
        }

        public bool UndoLast()
        {
            if (_queue.Count == 0) return false;
            PendingOperation target;
            List<PendingOperation> dependents;
            if (!CanUndoWithoutCascade(null, out target, out dependents))
            {
                throw new InvalidOperationException(string.Format(
                    "Cannot undo '{0}' alone because {1} subsequent queued operation(s) depend on it.",
                    target != null ? target.Summary : "operation", dependents.Count));
            }
            _queue.Remove(target);
            RecomputeCoalescedMoveFlags();
            return true;
        }

        public bool UndoLastForDisk(int diskNumber)
        {
            PendingOperation target;
            List<PendingOperation> dependents;
            if (!CanUndoWithoutCascade(diskNumber, out target, out dependents))
            {
                if (target == null) return false;
                throw new InvalidOperationException(string.Format(
                    "Cannot undo '{0}' alone because {1} subsequent queued operation(s) depend on it.",
                    target.Summary, dependents.Count));
            }
            if (target == null) return false;
            _queue.Remove(target);
            RecomputeCoalescedMoveFlags();
            return true;
        }

        public int UndoWithCascade(int? diskNumber)
        {
            PendingOperation target;
            List<PendingOperation> dependents;
            CanUndoWithoutCascade(diskNumber, out target, out dependents);
            if (target == null) return 0;

            int removed = 0;
            if (_queue.Remove(target)) removed++;
            for (int i = 0; i < dependents.Count; i++)
            {
                if (_queue.Remove(dependents[i]))
                    removed++;
            }
            RecomputeCoalescedMoveFlags();
            return removed;
        }

        public void ClearForDisk(int diskNumber)
        {
            _queue.RemoveAll(o => o.TargetDiskNumber == diskNumber);
            RecomputeCoalescedMoveFlags();
        }

        public void ClearAll()
        {
            _queue.Clear();
        }

        public string ExportFullDiskPartScript()
        {
            var sb = new StringBuilder();
            sb.AppendLine("REM WinParted Generated DiskPart Script");
            foreach (var op in _queue)
            {
                sb.AppendLine("REM Operation: " + op.Summary);
                sb.AppendLine(op.DiskPartScript);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        /// <summary>
        /// Pure in-memory simulation of a single <see cref="PendingOperation"/> on a cloned <see cref="DiskInfo"/>.
        /// </summary>
        public static void ApplyOperationToModel(DiskInfo disk, PendingOperation op)
        {
            EnsureDiskPartitionIds(disk);

            switch (op.Type)
            {
                case OperationType.CheckPartition:
                    // Non-mutating verification check
                    var chkTarget = FindTargetPartitionExact(disk, op);
                    if (chkTarget == null)
                        throw new InvalidOperationException("Target partition not found for Check.");
                    break;

                case OperationType.CreatePartitionTable:
                    ReadOnlyFileSystemMountEngine.UnmountDisk(disk.DiskNumber);
                    disk.PartitionStyle = op.NewTableStyle;
                    disk.Partitions.Clear();
                    disk.HasExtendedContainer = false;
                    disk.ExtendedContainerOffset = 0;
                    disk.ExtendedContainerLength = 0;
                    if (op.NewTableStyle == PartitionTableStyle.GPT)
                    {
                        disk.GptDiskGuid = Guid.NewGuid();
                        disk.GptEntryCount = 128;
                        disk.GptEntrySize = 128;
                        disk.MaxPartitions = 128;
                        int sec = Math.Max(512, disk.LogicalSectorSize);
                        int entrySectors = disk.GetGptEntryArraySectors();
                        disk.GptPrimaryEntriesLba = 2;
                        disk.GptFirstUsableLba = 2 + entrySectors;
                        disk.GptLastUsableLba = (disk.TotalSizeBytes / sec) - 1 - entrySectors - 1;
                    }
                    else if (op.NewTableStyle == PartitionTableStyle.MBR)
                    {
                        disk.MbrSignature = (uint)(Guid.NewGuid().GetHashCode() & 0x7FFFFFFF);
                        if (disk.MbrSignature == 0) disk.MbrSignature = 0x1A2B3C4Du;
                        disk.MaxPartitions = 4;
                    }
                    break;

                case OperationType.CreatePartition:
                    Guid newInstId = op.TargetPartitionInstanceId != Guid.Empty ? op.TargetPartitionInstanceId : Guid.NewGuid();
                    op.TargetPartitionInstanceId = newInstId;
                    var created = new PartitionEntry
                    {
                        PartitionInstanceId = newInstId,
                        DiskNumber = disk.DiskNumber,
                        PartitionNumber = disk.Partitions.Count + 1,
                        StartingOffset = op.StartOffset,
                        PartitionLength = op.Length,
                        LogicalSectorSize = disk.LogicalSectorSize,
                        PhysicalSectorSize = disk.PhysicalSectorSize,
                        FileSystem = op.NewFileSystem,
                        Label = op.NewLabel ?? string.Empty,
                        PartitionName = string.IsNullOrEmpty(op.NewPartitionName) ? (op.NewLabel ?? "Data") : op.NewPartitionName,
                        GptTypeGuid = op.NewGptTypeGuid != Guid.Empty ? op.NewGptTypeGuid : GptPartitionTypeGuids.ForFileSystem(op.NewFileSystem),
                        GptPartitionGuid = disk.PartitionStyle == PartitionTableStyle.GPT ? newInstId : Guid.Empty,
                        GptAttributes = op.NewGptAttributes,
                        MbrPartitionType = op.NewMbrType != 0 ? op.NewMbrType : RawDiskEngine.GetDefaultMbrType(op.NewFileSystem),
                        MbrBootable = !op.CreateAsLogical && op.NewMbrBoot,
                        IsLogical = disk.PartitionStyle == PartitionTableStyle.MBR && op.CreateAsLogical,
                        UsedBytes = 0,
                        FreeBytes = op.Length
                    };
                    if (disk.PartitionStyle == PartitionTableStyle.GPT)
                        created.FlagsSummary = Win32DiskInterop.FormatGptFlags(created.GptTypeGuid, created.GptAttributes);
                    else
                        created.FlagsSummary = created.IsLogical ? "logical" : (created.MbrBootable ? "boot" : string.Empty);

                    if (created.MbrBootable && disk.PartitionStyle == PartitionTableStyle.MBR)
                    {
                        foreach (var other in disk.Partitions)
                            other.MbrBootable = false;
                    }
                    disk.Partitions.Add(created);
                    if (disk.PartitionStyle == PartitionTableStyle.MBR)
                        MbrEbrCodec.NormalizeMbrTopology(disk);
                    break;

                case OperationType.DeletePartition:
                    ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, op.OriginalStartOffset);
                    var doomed = FindTargetPartitionExact(disk, op);
                    if (doomed == null)
                        throw new InvalidOperationException("Target partition at 0x" + op.OriginalStartOffset.ToString("X") + " was not found for Delete.");
                    disk.Partitions.Remove(doomed);
                    if (disk.PartitionStyle == PartitionTableStyle.MBR)
                    {
                        if (!disk.Partitions.Any(p => p.IsLogical && !p.IsExtendedContainer))
                            disk.Partitions.RemoveAll(p => p.IsExtendedContainer);
                        MbrEbrCodec.NormalizeMbrTopology(disk);
                    }
                    break;

                case OperationType.ResizeMovePartition:
                    ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, op.OriginalStartOffset);
                    ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, op.StartOffset);
                    var targetResize = FindTargetPartitionExact(disk, op);
                    if (targetResize == null)
                        throw new InvalidOperationException("Target partition at 0x" + op.OriginalStartOffset.ToString("X") + " was not found for Resize/Move.");
                    if (targetResize.UsedBytes.HasValue && op.Length < targetResize.UsedBytes.Value)
                    {
                        throw new InvalidOperationException(string.Format(
                            "Cannot shrink partition ({0}) below its used data ({1}).",
                            ByteFormatter.FormatBytes(op.Length), ByteFormatter.FormatBytes(targetResize.UsedBytes.Value)));
                    }

                    bool startMoved = targetResize.StartingOffset != op.StartOffset;
                    targetResize.StartingOffset = op.StartOffset;
                    targetResize.PartitionLength = op.Length;
                    if (startMoved && targetResize.IsLogical)
                        targetResize.EbrHeaderOffset = 0; // Recomputed cleanly by NormalizeMbrTopology
                    if (targetResize.UsedBytes.HasValue)
                        targetResize.FreeBytes = Math.Max(0, op.Length - targetResize.UsedBytes.Value);

                    if (disk.PartitionStyle == PartitionTableStyle.MBR)
                        MbrEbrCodec.NormalizeMbrTopology(disk);
                    break;

                case OperationType.FormatPartition:
                    ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, op.OriginalStartOffset);
                    var targetFmt = FindTargetPartitionExact(disk, op);
                    if (targetFmt == null)
                        throw new InvalidOperationException("Target partition at 0x" + op.OriginalStartOffset.ToString("X") + " was not found for Format.");

                    targetFmt.FileSystem = op.NewFileSystem;
                    targetFmt.Label = op.NewLabel ?? string.Empty;
                    targetFmt.IsSwapHibernated = false;
                    targetFmt.IsBitLockerEncrypted = false;
                    targetFmt.IsBitLockerUnlocked = false;
                    if (disk.PartitionStyle == PartitionTableStyle.GPT)
                    {
                        targetFmt.GptTypeGuid = op.NewGptTypeGuid != Guid.Empty ? op.NewGptTypeGuid : GptPartitionTypeGuids.ForFileSystem(op.NewFileSystem);
                        targetFmt.FlagsSummary = Win32DiskInterop.FormatGptFlags(targetFmt.GptTypeGuid, targetFmt.GptAttributes);
                    }
                    else
                    {
                        targetFmt.MbrPartitionType = op.NewMbrType != 0 ? op.NewMbrType : RawDiskEngine.GetDefaultMbrType(op.NewFileSystem);
                    }
                    targetFmt.UsedBytes = 0;
                    targetFmt.FreeBytes = targetFmt.PartitionLength;
                    break;

                case OperationType.ChangeLabel:
                    var targetLbl = FindTargetPartitionExact(disk, op);
                    if (targetLbl == null)
                        throw new InvalidOperationException("Target partition was not found for ChangeLabel.");
                    targetLbl.Label = op.NewLabel ?? string.Empty;
                    if (!string.IsNullOrEmpty(op.NewPartitionName))
                        targetLbl.PartitionName = op.NewPartitionName;
                    break;

                case OperationType.ChangeFlags:
                    var targetFlag = FindTargetPartitionExact(disk, op);
                    if (targetFlag == null)
                        throw new InvalidOperationException("Target partition was not found for ChangeFlags.");
                    if (disk.PartitionStyle == PartitionTableStyle.GPT)
                    {
                        targetFlag.GptTypeGuid = op.NewGptTypeGuid;
                        targetFlag.GptAttributes = op.NewGptAttributes;
                        targetFlag.FlagsSummary = Win32DiskInterop.FormatGptFlags(op.NewGptTypeGuid, op.NewGptAttributes);
                    }
                    else
                    {
                        if (op.NewMbrBoot && !targetFlag.IsLogical)
                        {
                            foreach (var other in disk.Partitions)
                            {
                                other.MbrBootable = false;
                                if (!other.IsLogical && !other.IsExtendedContainer)
                                    other.FlagsSummary = string.Empty;
                            }
                        }
                        targetFlag.MbrPartitionType = op.NewMbrType;
                        targetFlag.MbrBootable = !targetFlag.IsLogical && op.NewMbrBoot;
                        targetFlag.FlagsSummary = targetFlag.IsLogical ? "logical" : (targetFlag.MbrBootable ? "boot" : "");
                    }
                    break;

                case OperationType.CopyPartition:
                    Guid cloneInstId = op.TargetPartitionInstanceId != Guid.Empty ? op.TargetPartitionInstanceId : Guid.NewGuid();
                    op.TargetPartitionInstanceId = cloneInstId;
                    var cloned = new PartitionEntry
                    {
                        PartitionInstanceId = cloneInstId,
                        DiskNumber = disk.DiskNumber,
                        PartitionNumber = disk.Partitions.Count + 1,
                        StartingOffset = op.StartOffset,
                        PartitionLength = op.Length,
                        LogicalSectorSize = disk.LogicalSectorSize,
                        PhysicalSectorSize = disk.PhysicalSectorSize,
                        FileSystem = op.NewFileSystem,
                        Label = op.NewLabel ?? "Clone",
                        PartitionName = string.IsNullOrEmpty(op.NewPartitionName) ? "Cloned Partition" : op.NewPartitionName,
                        GptTypeGuid = op.NewGptTypeGuid != Guid.Empty ? op.NewGptTypeGuid : GptPartitionTypeGuids.ForFileSystem(op.NewFileSystem),
                        GptPartitionGuid = disk.PartitionStyle == PartitionTableStyle.GPT ? cloneInstId : Guid.Empty,
                        MbrPartitionType = op.NewMbrType != 0 ? op.NewMbrType : RawDiskEngine.GetDefaultMbrType(op.NewFileSystem),
                        IsLogical = disk.PartitionStyle == PartitionTableStyle.MBR && op.CreateAsLogical,
                        UsedBytes = 0,
                        FreeBytes = op.Length
                    };
                    disk.Partitions.Add(cloned);
                    if (disk.PartitionStyle == PartitionTableStyle.MBR)
                        MbrEbrCodec.NormalizeMbrTopology(disk);
                    break;

                case OperationType.WipePartition:
                    ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, op.OriginalStartOffset);
                    var targetWipe = FindTargetPartitionExact(disk, op);
                    if (targetWipe == null)
                        throw new InvalidOperationException("Target partition was not found for Wipe.");
                    targetWipe.FileSystem = FileSystemType.RAW;
                    targetWipe.Label = string.Empty;
                    targetWipe.UUID = string.Empty;
                    targetWipe.IsMounted = false;
                    targetWipe.IsSwapHibernated = false;
                    targetWipe.IsBitLockerEncrypted = false;
                    targetWipe.UsedBytes = 0;
                    targetWipe.FreeBytes = targetWipe.PartitionLength;
                    break;
            }
        }

        private static void RenumberPartitions(DiskInfo disk)
        {
            if (disk == null || disk.Partitions == null) return;
            if (disk.PartitionStyle == PartitionTableStyle.MBR && disk.Partitions.Any(p => p.IsLogical || p.IsExtendedContainer))
            {
                MbrEbrCodec.NormalizeMbrTopology(disk);
                disk.Partitions = disk.Partitions.OrderBy(p => p.StartingOffset).ToList();
                return;
            }

            var sorted = disk.Partitions
                .Where(p => !p.IsExtendedContainer)
                .OrderBy(p => p.StartingOffset)
                .ToList();
            for (int i = 0; i < sorted.Count; i++)
                sorted[i].PartitionNumber = i + 1;
            disk.Partitions = sorted;
        }

        private static void ZeroVacatedPartitionHeader(DiskInfo disk, long startOffset, long length, Action<long, byte[]> writer = null)
        {
            if (disk == null || length <= 0) return;
            int sec = Math.Max(512, disk.LogicalSectorSize);
            long minSafeStart = disk.UsableFirstOffset;
            long maxSafeEnd = disk.UsableLastOffset;
            long headStart = Math.Max(startOffset, minSafeStart);
            long headEnd = Math.Min(Math.Min(startOffset + length, headStart + 65536L), maxSafeEnd);

            if (disk.Partitions != null)
            {
                for (int i = 0; i < disk.Partitions.Count; i++)
                {
                    var p = disk.Partitions[i];
                    if (p == null || p.IsUnallocated || p.IsExtendedContainer || p.PartitionLength <= 0) continue;
                    if (headStart >= p.StartingOffset && headStart < p.EndOffset)
                        return;
                    if (p.StartingOffset > headStart && p.StartingOffset < headEnd)
                        headEnd = p.StartingOffset;
                }
            }

            long clearLen = ((headEnd - headStart) / sec) * sec;
            if (clearLen > 0)
            {
                byte[] zeros = new byte[(int)clearLen];
                if (writer != null) writer(headStart, zeros);
                else RawDiskEngine.WriteBytes(disk, headStart, zeros);
            }
        }

        /// <summary>
        /// Executes queued operations sequentially with hardware fingerprint verification,
        /// Two-Tier Cancellation, WAL crash-safe sector moves, and post-commit verification.
        /// </summary>
        public List<string> ApplyAll(Action<int, string> progressCallback = null, Action<OperationProgressReport> detailedProgress = null)
        {
            var log = new List<string>();
            if (_queue.Count == 0)
                return log;

            ResetCancellationFlags();
            RecomputeCoalescedMoveFlags();

            int total = _queue.Count;
            var executed = new List<PendingOperation>();

            try
            {
                for (int i = 0; i < total; i++)
                {
                    if (_stopAfterCurrentOp && i > 0)
                    {
                        string stopMsg = string.Format("[STOPPED] Queue halted cleanly before operation {0} of {1} per user request.", i + 1, total);
                        log.Add(stopMsg);
                        ReportProgress(progressCallback, detailedProgress, i, total, _queue[i].Summary, 0,
                            "Stopped cleanly after previous operation.",
                            logLine: stopMsg,
                            isCancelled: true);
                        break;
                    }

                    var op = _queue[i];
                    _canCancelCurrentMidOp = false;
                    _cancelCurrentMidOp = false;

                    ReportProgress(progressCallback, detailedProgress, i, total, op.Summary, 0,
                        "Preparing: " + op.Summary,
                        logLine: string.Format("[{0}/{1}] Starting: {2}", i + 1, total, op.Summary));

                    try
                    {
                        var disk = ResolveAndVerifyLiveTargetDisk(op);

                        if (disk.IsVirtualImage)
                        {
                            ExecuteVirtualDiskOperation(disk, op, i, total, progressCallback, detailedProgress);
                            var reloaded = RawDiskEngine.LoadVirtualDisk(disk.BackingFilePath, disk.DiskNumber, disk.LogicalSectorSize);
                            ReplaceOrAddVirtualDisk(reloaded);
                            if (op.Type == OperationType.CreatePartitionTable || op.Type == OperationType.RestorePartitionTable)
                                UpdateSubsequentFingerprintsForDisk(i + 1, reloaded);

                            string okLine = "[OK] Virtual Disk: " + op.Summary;
                            log.Add(okLine);
                            ReportProgress(progressCallback, detailedProgress, i, total, op.Summary, 100,
                                "Completed: " + op.Summary,
                                logLine: okLine,
                                isComplete: true);
                        }
                        else
                        {
                            ExecutePhysicalDiskOperation(disk, op, i, total, progressCallback, detailedProgress);
                            ReportProgress(progressCallback, detailedProgress, i, total, op.Summary, 96,
                                "Refreshing physical disk layout...",
                                indeterminate: true);
                            var freshPhysical = Win32DiskInterop.EnumeratePhysicalDisks();
                            var virtuals = _baselineDisks.Where(d => d.IsVirtualImage).ToList();
                            SetBaselineDisks(freshPhysical, virtuals);
                            if (op.Type == OperationType.CreatePartitionTable || op.Type == OperationType.RestorePartitionTable)
                            {
                                var updatedPhys = GetBaselineDisk(op.TargetDiskNumber);
                                if (updatedPhys != null)
                                    UpdateSubsequentFingerprintsForDisk(i + 1, updatedPhys);
                            }

                            string okLine = "[OK] Physical Disk: " + op.Summary;
                            log.Add(okLine);
                            ReportProgress(progressCallback, detailedProgress, i, total, op.Summary, 100,
                                "Completed: " + op.Summary,
                                logLine: okLine,
                                isComplete: true);
                        }

                        executed.Add(op);
                    }
                    catch (OperationCanceledException cex)
                    {
                        string cancelLine = "[CANCELLED] " + op.Summary + ": " + cex.Message;
                        log.Add(cancelLine);
                        ReportProgress(progressCallback, detailedProgress, i, total, op.Summary, 0,
                            "Cancelled: " + cex.Message,
                            logLine: cancelLine,
                            isCancelled: true);
                        break;
                    }
                    catch (Exception ex)
                    {
                        ReportProgress(progressCallback, detailedProgress, i, total, op.Summary, 100,
                            "Failed: " + ex.Message,
                            logLine: "[ERR] " + op.Summary + ": " + ex.Message,
                            isFailed: true);
                        throw;
                    }
                    finally
                    {
                        _canCancelCurrentMidOp = false;
                    }
                }
            }
            finally
            {
                for (int i = 0; i < executed.Count; i++)
                    _queue.Remove(executed[i]);
                RecomputeCoalescedMoveFlags();
                _canCancelCurrentMidOp = false;
            }

            if (progressCallback != null)
                progressCallback(100, _queue.Count == 0 ? "All operations completed and verified." : "Stopped cleanly.");
            return log;
        }

        private void UpdateSubsequentFingerprintsForDisk(int fromQueueIndex, DiskInfo updatedDisk)
        {
            if (updatedDisk == null) return;
            DiskFingerprint newFp = updatedDisk.GetFingerprint();
            for (int k = fromQueueIndex; k < _queue.Count; k++)
            {
                if (_queue[k].TargetDiskNumber == updatedDisk.DiskNumber)
                    _queue[k].TargetFingerprint = newFp;
            }
        }

        private DiskInfo ResolveAndVerifyLiveTargetDisk(PendingOperation op)
        {
            var baseline = GetBaselineDisk(op.TargetDiskNumber);

            // 1. Virtual image: re-parse live on-disk image file header & partition table to detect any out-of-band mutation!
            if (baseline != null && baseline.IsVirtualImage)
            {
                DiskInfo liveVirtual = RawDiskEngine.LoadVirtualDisk(baseline.BackingFilePath, baseline.DiskNumber, baseline.LogicalSectorSize);
                if (op.TargetFingerprint != null)
                {
                    string vMismatch;
                    if (!op.TargetFingerprint.MatchesHardwareIdentity(liveVirtual, out vMismatch))
                    {
                        throw new InvalidOperationException(
                            "Stale Disk State Abort: Virtual disk #" + op.TargetDiskNumber +
                            " no longer matches queued DiskFingerprint (" + vMismatch + "). Refresh disks before applying.");
                    }
                }
                ReplaceOrAddVirtualDisk(liveVirtual);
                return liveVirtual;
            }

            // 2. Physical drive: query live OS hardware & partition layout right before execution!
            List<DiskInfo> livePhysical = Win32DiskInterop.EnumeratePhysicalDisks();
            DiskInfo liveDisk = livePhysical.FirstOrDefault(d => d.DiskNumber == op.TargetDiskNumber);
            if (op.TargetFingerprint != null)
            {
                string mismatch = "Target disk is no longer present";
                if (liveDisk != null && op.TargetFingerprint.MatchesHardwareIdentity(liveDisk, out mismatch))
                {
                    var virtualsKeep = _baselineDisks.Where(d => d.IsVirtualImage).ToList();
                    SetBaselineDisks(livePhysical, virtualsKeep);
                    return GetBaselineDisk(liveDisk.DiskNumber);
                }

                // Removable USB drive numbers may have shifted — scan all live physical disks for an exact hardware fingerprint match!
                for (int i = 0; i < livePhysical.Count; i++)
                {
                    string altMismatch;
                    if (op.TargetFingerprint.MatchesHardwareIdentity(livePhysical[i], out altMismatch))
                    {
                        int newDiskNum = livePhysical[i].DiskNumber;
                        string newDevPath = livePhysical[i].DevicePath;
                        op.TargetDiskNumber = newDiskNum;
                        op.TargetDiskPath = newDevPath;
                        var virtualsKeep = _baselineDisks.Where(d => d.IsVirtualImage).ToList();
                        SetBaselineDisks(livePhysical, virtualsKeep);
                        return GetBaselineDisk(newDiskNum);
                    }
                }

                throw new InvalidOperationException(
                    "Stale Disk State Abort: Target disk #" + op.TargetDiskNumber +
                    " no longer matches queued DiskFingerprint (" + mismatch + "). Refresh disks before applying.");
            }

            if (liveDisk == null)
                throw new InvalidOperationException("Target disk #" + op.TargetDiskNumber + " not found.");

            var virtuals = _baselineDisks.Where(d => d.IsVirtualImage).ToList();
            SetBaselineDisks(livePhysical, virtuals);
            return GetBaselineDisk(liveDisk.DiskNumber);
        }

        private void ReportProgress(
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress,
            int opIndex,
            int totalOps,
            string opSummary,
            int opPct,
            string stage,
            long bytesProcessed = 0,
            long bytesTotal = 0,
            double speedMiB = 0.0,
            bool indeterminate = false,
            string logLine = null,
            bool isComplete = false,
            bool isFailed = false,
            bool isCancelled = false)
        {
            int clampedOp = Math.Max(0, Math.Min(100, opPct));
            int overall = totalOps > 0
                ? (int)Math.Round(((opIndex * 100.0) + clampedOp) / totalOps)
                : 100;
            overall = Math.Max(0, Math.Min(100, overall));

            if (progressCallback != null)
                progressCallback(overall, stage ?? opSummary);

            if (detailedProgress != null)
            {
                detailedProgress(new OperationProgressReport
                {
                    OperationIndex = opIndex,
                    TotalOperations = totalOps,
                    OperationSummary = opSummary,
                    CurrentStage = stage,
                    OperationPercent = clampedOp,
                    OverallPercent = overall,
                    BytesProcessed = bytesProcessed,
                    BytesTotal = bytesTotal,
                    ThroughputMiBPerSec = speedMiB,
                    IsIndeterminateStage = indeterminate,
                    CanCancelMidOperation = _canCancelCurrentMidOp,
                    LogLine = logLine,
                    IsOperationComplete = isComplete,
                    IsOperationFailed = isFailed,
                    IsOperationCancelled = isCancelled
                });
            }
        }

        private Action<long, long> CreateByteProgressCallback(
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress,
            int opIndex,
            int totalOps,
            string opSummary,
            int startPct,
            int endPct,
            string verb,
            bool checkMidOpCancel = false)
        {
            var sw = Stopwatch.StartNew();
            long lastEmitMs = -100;
            return delegate(long done, long total)
            {
                if (checkMidOpCancel && _cancelCurrentMidOp)
                    throw new OperationCanceledException(verb + " cancelled by user.");

                long elapsedMs = sw.ElapsedMilliseconds;
                bool isBoundary = done <= 0 || (total > 0 && done >= total);
                if (!isBoundary && elapsedMs - lastEmitMs < 35)
                    return;
                lastEmitMs = elapsedMs;

                double ratio = (total > 0) ? Math.Max(0.0, Math.Min(1.0, (double)done / total)) : 1.0;
                int opPct = startPct + (int)Math.Round((endPct - startPct) * ratio);
                double secs = sw.Elapsed.TotalSeconds;
                double speedMiB = (done > 0 && secs > 0.01) ? (done / 1048576.0) / secs : 0.0;
                string stageText = total > 0
                    ? string.Format("{0}: {1} / {2} ({3:F1}%) — {4:F1} MiB/s",
                        verb,
                        ByteFormatter.FormatBytes(done),
                        ByteFormatter.FormatBytes(total),
                        ratio * 100.0,
                        speedMiB)
                    : verb;

                ReportProgress(
                    progressCallback,
                    detailedProgress,
                    opIndex,
                    totalOps,
                    opSummary,
                    opPct,
                    stageText,
                    bytesProcessed: done,
                    bytesTotal: total,
                    speedMiB: speedMiB);
            };
        }

        // =========================================================================
        // Virtual Disk (.img / Fixed .vhd) 3-Phase Execution (No Fake Header Rollback!)
        // =========================================================================

        private void ExecuteVirtualDiskOperation(
            DiskInfo disk,
            PendingOperation op,
            int opIndex,
            int totalOps,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            switch (op.Type)
            {
                case OperationType.CheckPartition:
                {
                    var chkPart = FindTargetPartitionExact(disk, op);
                    if (chkPart == null)
                        throw new InvalidOperationException("Target partition not found for integrity check.");

                    _canCancelCurrentMidOp = true;
                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 25,
                        "Verifying filesystem structures & checksums...",
                        indeterminate: true);

                    string report;
                    bool ok = RawDiskEngine.CheckPartitionIntegrity(
                        disk,
                        chkPart,
                        false,
                        delegate() { return _cancelCurrentMidOp; },
                        delegate(string line)
                        {
                            ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 60,
                                line, indeterminate: true, logLine: "  [check] " + line);
                        },
                        out report);
                    _canCancelCurrentMidOp = false;

                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 95,
                        report, logLine: "  [check] " + report);
                    if (!ok)
                        throw new InvalidDataException(report);
                    break;
                }

                case OperationType.CreatePartitionTable:
                    ReadOnlyFileSystemMountEngine.UnmountDisk(disk.DiskNumber);
                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 55,
                        string.Format("Writing new {0} partition table...", op.NewTableStyle));
                    ApplyOperationToModel(disk, op);
                    RawDiskEngine.WritePartitionTable(disk);
                    break;

                case OperationType.CreatePartition:
                {
                    ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, op.StartOffset, op.Length);
                    ZeroVacatedPartitionHeader(disk, op.StartOffset, Math.Min(op.Length, 65536L));
                    ApplyOperationToModel(disk, op);
                    RenumberPartitions(disk);
                    var created = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.StartOffset);

                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 45,
                        string.Format("Formatting spec-compliant {0} structures...", op.NewFileSystem),
                        logLine: string.Format("  Formatting {0} at offset 0x{1:X}...", op.NewFileSystem, created.StartingOffset));
                    RawDiskEngine.WriteFileSystemHeader(disk, created);

                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 85,
                        "Committing two-phase partition table...");
                    RawDiskEngine.WritePartitionTable(disk);
                    break;
                }

                case OperationType.DeletePartition:
                    ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, op.OriginalStartOffset, op.OriginalLength);
                    ApplyOperationToModel(disk, op);
                    RenumberPartitions(disk);
                    RawDiskEngine.WritePartitionTable(disk);
                    ZeroVacatedPartitionHeader(disk, op.OriginalStartOffset, op.OriginalLength);
                    break;

                case OperationType.ResizeMovePartition:
                    ExecuteVirtualResizeMove(disk, op, opIndex, totalOps, progressCallback, detailedProgress);
                    break;

                case OperationType.FormatPartition:
                {
                    ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, op.OriginalStartOffset, op.OriginalLength);
                    ZeroVacatedPartitionHeader(disk, op.OriginalStartOffset, Math.Min(op.OriginalLength, 65536L));
                    ApplyOperationToModel(disk, op);
                    var fmtPart = FindTargetPartitionExact(disk, op) ?? disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.OriginalStartOffset);

                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 55,
                        string.Format("Writing spec-compliant {0} filesystem...", op.NewFileSystem));
                    RawDiskEngine.WriteFileSystemHeader(disk, fmtPart);
                    RawDiskEngine.WritePartitionTable(disk);
                    break;
                }

                case OperationType.ChangeLabel:
                {
                    ApplyOperationToModel(disk, op);
                    var lblPart = FindTargetPartitionExact(disk, op) ?? disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.OriginalStartOffset);
                    RawDiskEngine.WritePartitionTable(disk);
                    if (!string.IsNullOrEmpty(op.NewLabel) || lblPart.Label == string.Empty)
                    {
                        string dummy;
                        if (FileSystemCapabilities.CanRelabelInPlace(lblPart.FileSystem, true, out dummy))
                            RawDiskEngine.UpdateFileSystemLabelInPlace(disk, lblPart);
                    }
                    break;
                }

                case OperationType.ChangeFlags:
                    ApplyOperationToModel(disk, op);
                    RawDiskEngine.WritePartitionTable(disk);
                    break;

                case OperationType.CopyPartition:
                {
                    DiskInfo srcDisk = null;
                    if (!string.IsNullOrEmpty(op.SourceDiskPath))
                        srcDisk = _baselineDisks.FirstOrDefault(d => string.Equals(d.DevicePath, op.SourceDiskPath, StringComparison.OrdinalIgnoreCase));
                    if (srcDisk == null)
                        srcDisk = GetBaselineDisk(op.SourceDiskNumber) ?? disk;

                    ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, op.StartOffset, op.Length);
                    _canCancelCurrentMidOp = true;
                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 15,
                        "Cloning partition sectors...");

                    try
                    {
                        RawDiskEngine.CopyPartitionBytes(
                            srcDisk,
                            op.SourceStartOffset,
                            disk,
                            op.StartOffset,
                            op.SourceLength,
                            delegate() { return _cancelCurrentMidOp; },
                            CreateByteProgressCallback(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 15, 75, "Cloning partition sectors", true));
                    }
                    catch (OperationCanceledException)
                    {
                        ZeroVacatedPartitionHeader(disk, op.StartOffset, Math.Min(op.Length, 65536L));
                        throw;
                    }
                    finally
                    {
                        _canCancelCurrentMidOp = false;
                    }

                    ApplyOperationToModel(disk, op);
                    RenumberPartitions(disk);
                    var clonedPart = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.StartOffset);

                    RawDiskEngine.SyncBootSectorHiddenOffsetAfterMove(disk, clonedPart, null);
                    if (op.RandomizeCloneUuid)
                        RawDiskEngine.RandomizeClonedVolumeIdentity(disk, clonedPart, null);

                    RawDiskEngine.WritePartitionTable(disk);

                    if (op.Length > op.SourceLength)
                        ExpandClonedVirtualPartitionInPlace(disk, clonedPart, op.SourceLength, op.Length, opIndex, totalOps, op.Summary, progressCallback, detailedProgress);
                    break;
                }

                case OperationType.WipePartition:
                {
                    ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, op.OriginalStartOffset, op.OriginalLength);
                    _canCancelCurrentMidOp = true;
                    try
                    {
                        RawDiskEngine.WipeRange(
                            disk,
                            op.OriginalStartOffset,
                            op.OriginalLength,
                            op.WipePattern,
                            CreateByteProgressCallback(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 15, 85, "Wiping sectors (" + op.WipePattern + ")", true),
                            delegate() { return _cancelCurrentMidOp; });
                    }
                    finally
                    {
                        _canCancelCurrentMidOp = false;
                    }
                    ApplyOperationToModel(disk, op);
                    RawDiskEngine.WritePartitionTable(disk);
                    break;
                }

                case OperationType.RestorePartitionTable:
                    ReadOnlyFileSystemMountEngine.UnmountDisk(disk.DiskNumber);
                    RawDiskEngine.RestorePartitionTable(disk, op.BackupFilePath);
                    break;
            }
        }

        private void ExecuteVirtualResizeMove(
            DiskInfo disk,
            PendingOperation op,
            int opIndex,
            int totalOps,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            var vTarget = FindTargetPartitionExact(disk, op);
            if (vTarget == null)
                throw new InvalidOperationException("Target partition at 0x" + op.OriginalStartOffset.ToString("X") + " not found.");

            long oldStart = vTarget.StartingOffset;
            long oldLen = vTarget.PartitionLength;
            long newStart = op.StartOffset;
            long newLen = op.Length;

            ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, oldStart);
            ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, newStart);

            // Coalesced fast path: partition is immediately formatted later in the queue!
            if (op.CoalescedSkipDataMove)
            {
                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 50,
                    "Coalesced with subsequent Format — updating partition geometry without copying doomed sectors...",
                    logLine: "  [Coalesced] Skipping sector copy because partition is formatted later in queue.");
                ApplyOperationToModel(disk, op);
                RenumberPartitions(disk);
                RawDiskEngine.WritePartitionTable(disk);
                return;
            }

            FileSystemType fs = vTarget.FileSystem;
            Guid instId = vTarget.EnsureInstanceId(disk.MbrSignature);

            if (fs == FileSystemType.exFAT)
            {
                WalMoveJournal wal = null;
                try
                {
                    if (newStart != oldStart)
                    {
                        long moveLen = Math.Min(oldLen, newLen);
                        wal = WalMoveJournal.CreatePreallocated(disk, instId, oldStart, newStart, moveLen, newLen);
                    }
                    using (var vIo = new ExFatResizer.VirtualFileIo(disk.BackingFilePath))
                    {
                        ExFatResizer.ResizeOrMoveExFat(
                            vIo,
                            vTarget,
                            oldStart,
                            oldLen,
                            newStart,
                            newLen,
                            true,
                            delegate()
                            {
                                ApplyOperationToModel(disk, op);
                                RenumberPartitions(disk);
                                RawDiskEngine.WritePartitionTable(disk, vIo.WriteAt, vIo.Flush);
                                if (wal != null) wal.CompleteAndDelete();
                            },
                            delegate(int pct, string msg)
                            {
                                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, pct, msg);
                            },
                            wal);
                    }
                    if (disk.VhdFormat == VhdContainerFormat.FixedVhd)
                    {
                        using (var vhdFs = new FileStream(disk.BackingFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                            VhdContainerHelper.EnsureFixedVhdFooterPreserved(vhdFs, disk.TotalSizeBytes, disk.FixedVhdFooterBytes);
                    }
                }
                finally
                {
                    if (wal != null) wal.Dispose();
                }
                return;
            }

            if (fs == FileSystemType.FAT32 || fs == FileSystemType.EfiSystem || fs == FileSystemType.FAT16)
            {
                WalMoveJournal wal = null;
                try
                {
                    if (newStart != oldStart)
                    {
                        long moveLen = Math.Min(oldLen, newLen);
                        wal = WalMoveJournal.CreatePreallocated(disk, instId, oldStart, newStart, moveLen, newLen);
                    }
                    using (var vIo = new ExFatResizer.VirtualFileIo(disk.BackingFilePath))
                    {
                        FatResizer.ResizeOrMoveFat(
                            vIo,
                            vTarget,
                            oldStart,
                            oldLen,
                            newStart,
                            newLen,
                            wal,
                            delegate()
                            {
                                ApplyOperationToModel(disk, op);
                                RenumberPartitions(disk);
                                RawDiskEngine.WritePartitionTable(disk, vIo.WriteAt, vIo.Flush);
                                if (wal != null) wal.CompleteAndDelete();
                            },
                            delegate(int pct, string msg)
                            {
                                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, pct, msg);
                            });
                    }
                    if (disk.VhdFormat == VhdContainerFormat.FixedVhd)
                    {
                        using (var vhdFs = new FileStream(disk.BackingFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                            VhdContainerHelper.EnsureFixedVhdFooterPreserved(vhdFs, disk.TotalSizeBytes, disk.FixedVhdFooterBytes);
                    }
                }
                finally
                {
                    if (wal != null) wal.Dispose();
                }
                return;
            }

            // Linux Swap or RAW or pure Sector Move (where newLen == oldLen on Ext4/Btrfs/XFS/APFS/NTFS)
            if (fs == FileSystemType.LinuxSwap && newLen != oldLen)
            {
                byte[] swapProbe = RawDiskEngine.ReadBytes(disk, oldStart, (int)Math.Min(65536L, oldLen));
                bool hib;
                int sigOff;
                if (RawDiskEngine.TryDetectLinuxSwapSignature(swapProbe, out hib, out sigOff) && hib)
                    throw new InvalidOperationException("Cannot resize a hibernated Linux Swap partition.");
            }

            if (newStart != oldStart)
            {
                long moveBytes = Math.Min(oldLen, newLen);
                using (var wal = WalMoveJournal.CreatePreallocated(disk, instId, oldStart, newStart, moveBytes, newLen))
                {
                    using (var fsStream = RawDiskEngine.OpenVirtualImageReadWriteStream(disk))
                    {
                        wal.ExecuteMove(
                            delegate(long off, int len)
                            {
                                byte[] b = new byte[len];
                                fsStream.Seek(off, SeekOrigin.Begin);
                                int r = 0;
                                while (r < len)
                                {
                                    int n = fsStream.Read(b, r, len - r);
                                    if (n <= 0) break;
                                    r += n;
                                }
                                if (r != len) throw new EndOfStreamException("Unexpected EOF during virtual WAL move.");
                                return b;
                            },
                            delegate(long off, byte[] data)
                            {
                                fsStream.Seek(off, SeekOrigin.Begin);
                                fsStream.Write(data, 0, data.Length);
                            },
                            delegate() { Win32DiskInterop.FlushFileStreamToDisk(fsStream); },
                            delegate(int pct)
                            {
                                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary,
                                    10 + (int)(pct * 0.72), string.Format("WAL sector move: {0}%...", pct));
                            });
                    }

                    ApplyOperationToModel(disk, op);
                    RenumberPartitions(disk);
                    var movedPart = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == newStart);

                    if (fs == FileSystemType.LinuxSwap && newLen != oldLen)
                        RawDiskEngine.ResizeLinuxSwapInPlace(disk, movedPart);
                    else
                        RawDiskEngine.SyncBootSectorHiddenOffsetAfterMove(disk, movedPart, null);

                    RawDiskEngine.WritePartitionTable(disk);
                    wal.CompleteAndDelete();
                }
            }
            else
            {
                ApplyOperationToModel(disk, op);
                RenumberPartitions(disk);
                var resizedPart = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == newStart);
                if (fs == FileSystemType.LinuxSwap && newLen != oldLen)
                    RawDiskEngine.ResizeLinuxSwapInPlace(disk, resizedPart);
                RawDiskEngine.WritePartitionTable(disk);
            }
        }

        private void ExpandClonedVirtualPartitionInPlace(
            DiskInfo disk,
            PartitionEntry clonedPart,
            long sourceLength,
            long finalLength,
            int opIndex,
            int totalOps,
            string summary,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            if (finalLength <= sourceLength) return;

            if (clonedPart.FileSystem == FileSystemType.exFAT)
            {
                using (var vIo = new ExFatResizer.VirtualFileIo(disk.BackingFilePath))
                {
                    ExFatResizer.ResizeOrMoveExFat(
                        vIo, clonedPart, clonedPart.StartingOffset, sourceLength, clonedPart.StartingOffset, finalLength,
                        true, delegate() { },
                        delegate(int pct, string msg) { ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, summary, 80 + pct / 5, msg); });
                }
            }
            else if (clonedPart.FileSystem == FileSystemType.FAT32 ||
                     clonedPart.FileSystem == FileSystemType.EfiSystem ||
                     clonedPart.FileSystem == FileSystemType.FAT16)
            {
                using (var vIo = new ExFatResizer.VirtualFileIo(disk.BackingFilePath))
                {
                    FatResizer.ResizeOrMoveFat(
                        vIo, clonedPart, clonedPart.StartingOffset, sourceLength, clonedPart.StartingOffset, finalLength,
                        null,
                        delegate() { },
                        delegate(int pct, string msg) { ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, summary, 80 + pct / 5, msg); });
                }
            }
            else if (clonedPart.FileSystem == FileSystemType.LinuxSwap)
            {
                RawDiskEngine.ResizeLinuxSwapInPlace(disk, clonedPart);
            }
        }

        // =========================================================================
        // Physical Disk Execution (PhysicalRawSession + VDS + WAL + Anti-Automount)
        // =========================================================================

        private void ExecutePhysicalDiskOperation(
            DiskInfo disk,
            PendingOperation op,
            int opIndex,
            int totalOps,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            if (!Win32DiskInterop.IsAdministrator())
            {
                throw new UnauthorizedAccessException(
                    "Administrator privileges are required to operate on physical drives. Relaunch WinParted as Administrator.");
            }

            if (disk.IsVolumeManagerLocked && op.Type != OperationType.CheckPartition)
            {
                throw new InvalidOperationException("Blocked on multi-extent volume manager disk: " + disk.VolumeManagerLockReason);
            }

            PartitionEntry targetPart = null;
            if (op.Type != OperationType.CreatePartition &&
                op.Type != OperationType.CreatePartitionTable &&
                op.Type != OperationType.RestorePartitionTable &&
                op.Type != OperationType.CopyPartition)
            {
                targetPart = FindTargetPartitionExact(disk, op);
                if (targetPart == null)
                {
                    throw new InvalidOperationException(string.Format(
                        "Target partition at exact offset 0x{0:X} was not found on physical Disk {1}.",
                        op.OriginalStartOffset, disk.DiskNumber));
                }
                op.TargetPartitionNumber = targetPart.PartitionNumber;
            }

            switch (op.Type)
            {
                case OperationType.CheckPartition:
                {
                    _canCancelCurrentMidOp = true;
                    string report;
                    bool ok = RawDiskEngine.CheckPartitionIntegrity(
                        disk,
                        targetPart,
                        op.CheckRepairErrors,
                        delegate() { return _cancelCurrentMidOp; },
                        delegate(string line)
                        {
                            ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 55,
                                line, indeterminate: true, logLine: "  [chkdsk] " + line);
                        },
                        out report);
                    _canCancelCurrentMidOp = false;

                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 95,
                        report, logLine: "  [check] " + report);
                    if (!ok)
                        throw new InvalidDataException(report);
                    return;
                }

                case OperationType.ChangeLabel:
                {
                    bool hasGptNameChange = disk.PartitionStyle == PartitionTableStyle.GPT &&
                                            !string.Equals(targetPart.PartitionName ?? string.Empty, op.NewPartitionName ?? string.Empty, StringComparison.Ordinal);

                    if (!string.IsNullOrEmpty(MapWindowsFormatName(targetPart.FileSystem)) && !string.IsNullOrEmpty(targetPart.DriveLetter))
                    {
                        if (!Win32DiskInterop.SetVolumeLabel(targetPart.DriveLetter.TrimEnd('\\') + "\\", op.NewLabel ?? string.Empty))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetVolumeLabel failed.");
                        if (hasGptNameChange)
                        {
                            ApplyOperationToModel(disk, op);
                            Win32DiskInterop.CommitDriveLayoutChangedOnly(disk);
                        }
                    }
                    else
                    {
                        using (var session = new Win32DiskInterop.PhysicalRawSession(
                            disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                            targetPart.StartingOffset, targetPart.PartitionLength,
                            targetPart.StartingOffset, targetPart.PartitionLength,
                            allowDestructiveForceDismount: false))
                        {
                            ApplyOperationToModel(disk, op);
                            var updated = FindTargetPartitionExact(disk, op) ?? targetPart;
                            if (hasGptNameChange)
                                Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                            string dummy;
                            if (FileSystemCapabilities.CanRelabelInPlace(updated.FileSystem, false, out dummy))
                            {
                                byte[] pre = session.ReadAt(updated.StartingOffset, (int)Math.Min(131072L, updated.PartitionLength));
                                RawDiskEngine.UpdateFileSystemLabelInPlace(disk, updated);
                            }
                            session.Flush();
                        }
                    }
                    return;
                }

                case OperationType.ChangeFlags:
                    ApplyOperationToModel(disk, op);
                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk);
                    return;

                case OperationType.WipePartition:
                {
                    ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, targetPart.StartingOffset, targetPart.PartitionLength);
                    using (var session = new Win32DiskInterop.PhysicalRawSession(
                        disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                        targetPart.StartingOffset, targetPart.PartitionLength,
                        targetPart.StartingOffset, targetPart.PartitionLength,
                        allowDestructiveForceDismount: true,
                        removeDriveLettersOnLocked: true))
                    {
                        _canCancelCurrentMidOp = true;
                        try
                        {
                            WipePhysicalSessionRange(
                                session,
                                targetPart.StartingOffset,
                                targetPart.PartitionLength,
                                op.WipePattern,
                                CreateByteProgressCallback(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 15, 88, "Wiping physical sectors (" + op.WipePattern + ")", true));
                        }
                        finally
                        {
                            _canCancelCurrentMidOp = false;
                        }
                        session.Flush();
                    }
                    Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                    return;
                }

                case OperationType.DeletePartition:
                {
                    ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, targetPart.StartingOffset, targetPart.PartitionLength);
                    using (var session = new Win32DiskInterop.PhysicalRawSession(
                        disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                        targetPart.StartingOffset, targetPart.PartitionLength,
                        targetPart.StartingOffset, targetPart.PartitionLength,
                        allowDestructiveForceDismount: true,
                        removeDriveLettersOnLocked: true))
                    {
                        session.PreZeroUnallocatedEdges(targetPart.StartingOffset, targetPart.PartitionLength);
                        ApplyOperationToModel(disk, op);
                        RenumberPartitions(disk);
                        Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                        session.LeaveVolumesOfflineOnDispose();
                    }
                    Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                    return;
                }

                case OperationType.CreatePartitionTable:
                {
                    if (disk.IsSystemDisk)
                        throw new InvalidOperationException("Cannot erase partition table on the active Windows OS disk.");

                    ReadOnlyFileSystemMountEngine.UnmountDisk(disk.DiskNumber);
                    Win32DiskInterop.WipeDiskBootAndHybridHeaders(disk.DiskNumber, disk.DevicePath, disk.TotalSizeBytes, disk.LogicalSectorSize);
                    ApplyOperationToModel(disk, op);
                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk);
                    Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                    return;
                }

                case OperationType.RestorePartitionTable:
                {
                    if (disk.IsSystemDisk)
                        throw new InvalidOperationException("Cannot overwrite partition table on the active Windows OS disk.");

                    ReadOnlyFileSystemMountEngine.UnmountDisk(disk.DiskNumber);
                    Win32DiskInterop.WipeDiskBootAndHybridHeaders(disk.DiskNumber, disk.DevicePath, disk.TotalSizeBytes, disk.LogicalSectorSize);
                    RawDiskEngine.RestorePartitionTable(disk, op.BackupFilePath);
                    Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                    return;
                }

                case OperationType.CreatePartition:
                    ExecutePhysicalCreatePartition(disk, op, opIndex, totalOps, progressCallback, detailedProgress);
                    return;

                case OperationType.FormatPartition:
                    ExecutePhysicalFormatPartition(disk, targetPart, op, opIndex, totalOps, progressCallback, detailedProgress);
                    return;

                case OperationType.ResizeMovePartition:
                    ExecutePhysicalResizeMove(disk, targetPart, op, opIndex, totalOps, progressCallback, detailedProgress);
                    return;

                case OperationType.CopyPartition:
                    ExecutePhysicalCopyPartition(disk, op, opIndex, totalOps, progressCallback, detailedProgress);
                    return;
            }
        }

        private void ExecutePhysicalCreatePartition(
            DiskInfo disk,
            PendingOperation op,
            int opIndex,
            int totalOps,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, op.StartOffset, op.Length);
            bool isWinNativeFs = !string.IsNullOrEmpty(MapWindowsFormatName(op.NewFileSystem));

            // Anti-automount Phase 1: pre-zero leading/trailing 64 KiB of target unallocated region via disk handle
            // and stage the partition table entry with NO_DRIVE_LETTER (GPT bit 63) or hidden MBR type (0x17/0x1C) for non-Windows/staged creates!
            ulong finalGptAttrs = op.NewGptAttributes;
            byte finalMbrType = op.NewMbrType != 0 ? op.NewMbrType : RawDiskEngine.GetDefaultMbrType(op.NewFileSystem);

            using (var session = new Win32DiskInterop.PhysicalRawSession(
                disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                op.StartOffset, op.Length, op.StartOffset, op.Length,
                allowDestructiveForceDismount: true))
            {
                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 18,
                    "Pre-zeroing unallocated partition edges to suppress stale signature automount...");
                session.PreZeroUnallocatedEdges(op.StartOffset, op.Length);

                ApplyOperationToModel(disk, op);
                RenumberPartitions(disk);
                var created = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.StartOffset);

                if (!isWinNativeFs)
                {
                    if (disk.PartitionStyle == PartitionTableStyle.GPT &&
                        op.NewFileSystem != FileSystemType.EfiSystem &&
                        op.NewFileSystem != FileSystemType.MicrosoftReserved)
                    {
                        created.GptAttributes |= Win32DiskInterop.GPT_BASIC_DATA_ATTRIBUTE_NO_DRIVE_LETTER;
                    }

                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 45,
                        string.Format("Formatting spec-compliant {0} structures...", op.NewFileSystem));
                    WriteFileSystemViaPhysicalSession(disk, created, session);
                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                    session.Flush();
                    return;
                }

                // Windows-native filesystem (NTFS / ReFS / FAT32 / FAT16 / exFAT):
                // Commit partition entry so Windows Volume Manager exposes \\?\Volume{GUID}\ for fmifs.dll FormatEx!
                Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                session.Flush();
            }

            Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);

            bool formatted = FormatPhysicalWindowsVolume(
                disk, op.StartOffset, op.NewFileSystem, op.NewLabel, op.Length,
                opIndex, totalOps, op.Summary, progressCallback, detailedProgress);

            if (!formatted)
            {
                // Userspace spec-compliant fallback for FAT32 (>32 GiB!) / FAT16 / exFAT
                using (var session = new Win32DiskInterop.PhysicalRawSession(
                    disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                    op.StartOffset, op.Length, op.StartOffset, op.Length,
                    allowDestructiveForceDismount: true))
                {
                    var created = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.StartOffset);
                    WriteFileSystemViaPhysicalSession(disk, created, session);
                    session.Flush();
                }
                Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                string dl, vg;
                Win32DiskInterop.WaitForPartitionVolume(disk.DiskNumber, op.StartOffset, 4000, out dl, out vg, assignDriveLetterIfMissing: op.NewFileSystem != FileSystemType.EfiSystem);
            }

            if (disk.PartitionStyle == PartitionTableStyle.GPT && finalGptAttrs != 0)
            {
                var created = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.StartOffset);
                created.GptAttributes = finalGptAttrs;
                Win32DiskInterop.CommitDriveLayoutChangedOnly(disk);
            }
            else if (disk.PartitionStyle == PartitionTableStyle.MBR && finalMbrType != 0)
            {
                var created = disk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.StartOffset);
                created.MbrPartitionType = finalMbrType;
                Win32DiskInterop.CommitDriveLayoutChangedOnly(disk);
            }
        }

        private void ExecutePhysicalFormatPartition(
            DiskInfo disk,
            PartitionEntry targetPart,
            PendingOperation op,
            int opIndex,
            int totalOps,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            ReadOnlyFileSystemMountEngine.UnmountRange(disk.DiskNumber, targetPart.StartingOffset, targetPart.PartitionLength);
            bool isWinNativeFs = !string.IsNullOrEmpty(MapWindowsFormatName(op.NewFileSystem));
            string savedLetter = targetPart.DriveLetter ?? string.Empty;

            if (!isWinNativeFs)
            {
                using (var session = new Win32DiskInterop.PhysicalRawSession(
                    disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                    targetPart.StartingOffset, targetPart.PartitionLength,
                    targetPart.StartingOffset, targetPart.PartitionLength,
                    allowDestructiveForceDismount: true,
                    removeDriveLettersOnLocked: true))
                {
                    session.PreZeroUnallocatedEdges(targetPart.StartingOffset, targetPart.PartitionLength);
                    ApplyOperationToModel(disk, op);
                    var fmtPart = FindTargetPartitionExact(disk, op) ?? targetPart;
                    WriteFileSystemViaPhysicalSession(disk, fmtPart, session);
                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                    session.Flush();
                }
                Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                return;
            }

            ApplyOperationToModel(disk, op);
            Win32DiskInterop.CommitDriveLayoutChangedOnly(disk);
            Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);

            bool formatted = FormatPhysicalWindowsVolume(
                disk, targetPart.StartingOffset, op.NewFileSystem, op.NewLabel, targetPart.PartitionLength,
                opIndex, totalOps, op.Summary, progressCallback, detailedProgress);

            if (!formatted)
            {
                using (var session = new Win32DiskInterop.PhysicalRawSession(
                    disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                    targetPart.StartingOffset, targetPart.PartitionLength,
                    targetPart.StartingOffset, targetPart.PartitionLength,
                    allowDestructiveForceDismount: true))
                {
                    var fmtPart = FindTargetPartitionExact(disk, op) ?? targetPart;
                    WriteFileSystemViaPhysicalSession(disk, fmtPart, session);
                    session.Flush();
                }
                Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                string curLetter, volGuid;
                if (Win32DiskInterop.WaitForPartitionVolume(disk.DiskNumber, targetPart.StartingOffset, 4000, out curLetter, out volGuid, false) &&
                    !string.IsNullOrEmpty(savedLetter) && string.IsNullOrEmpty(curLetter) && !string.IsNullOrEmpty(volGuid))
                {
                    Win32DiskInterop.SetVolumeMountPoint(savedLetter.TrimEnd('\\') + "\\", volGuid);
                }
            }
        }

        private void ExecutePhysicalResizeMove(
            DiskInfo disk,
            PartitionEntry targetPart,
            PendingOperation op,
            int opIndex,
            int totalOps,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            long oldStart = targetPart.StartingOffset;
            long oldLen = targetPart.PartitionLength;
            long newStart = op.StartOffset;
            long newLen = op.Length;
            FileSystemType fs = targetPart.FileSystem;
            Guid instId = targetPart.EnsureInstanceId(disk.MbrSignature);

            ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, oldStart);
            ReadOnlyFileSystemMountEngine.Unmount(disk.DiskNumber, newStart);

            if (op.CoalescedSkipDataMove)
            {
                using (var session = new Win32DiskInterop.PhysicalRawSession(
                    disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                    oldStart, oldLen, newStart, newLen,
                    allowDestructiveForceDismount: true))
                {
                    ApplyOperationToModel(disk, op);
                    RenumberPartitions(disk);
                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                }
                return;
            }

            bool isVdsManaged =
                fs == FileSystemType.NTFS ||
                fs == FileSystemType.WindowsRecovery ||
                fs == FileSystemType.ReFS ||
                (targetPart.IsBitLockerEncrypted && targetPart.IsBitLockerUnlocked);

            // Case 1: Online VDS Shrink/Extend without StartOffset change (safe even on live OS C: volume!)
            if (isVdsManaged && newStart == oldStart)
            {
                if (newLen < oldLen)
                {
                    long bytesToRemove = oldLen - newLen;
                    long actualReclaimed;
                    string vdsErr;
                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 25,
                        string.Format("Shrinking {0} online via Windows VDS ({1})...", fs, ByteFormatter.FormatBytes(bytesToRemove)));
                    if (!VdsDiskInterop.ShrinkVolumeOnline(
                        disk.DiskNumber,
                        oldStart,
                        bytesToRemove,
                        delegate(int pct) { ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 25 + (int)(pct * 0.65), string.Format("VDS Shrink: {0}%...", pct)); },
                        out actualReclaimed,
                        out vdsErr))
                    {
                        throw new InvalidOperationException("Windows VDS online shrink failed: " + vdsErr);
                    }
                }
                else if (newLen > oldLen)
                {
                    long bytesToAdd = newLen - oldLen;
                    string vdsErr;
                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 35,
                        string.Format("Extending {0} online via Windows VDS (+{1})...", fs, ByteFormatter.FormatBytes(bytesToAdd)));
                    if (!VdsDiskInterop.ExtendVolumeOnline(
                        disk.DiskNumber,
                        oldStart,
                        bytesToAdd,
                        delegate(int pct) { ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 35 + (int)(pct * 0.55), string.Format("VDS Extend: {0}%...", pct)); },
                        out vdsErr))
                    {
                        throw new InvalidOperationException("Windows VDS online extend failed: " + vdsErr);
                    }
                }
                Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                return;
            }

            // Case 2: Offline exFAT or FAT16/FAT32/ESP Resize and/or WAL Move
            if (fs == FileSystemType.exFAT || fs == FileSystemType.FAT32 || fs == FileSystemType.EfiSystem || fs == FileSystemType.FAT16)
            {
                WalMoveJournal wal = null;
                string savedLetter = targetPart.DriveLetter ?? string.Empty;
                try
                {
                    if (newStart != oldStart)
                    {
                        long moveLen = Math.Min(oldLen, newLen);
                        wal = WalMoveJournal.CreatePreallocated(disk, instId, oldStart, newStart, moveLen, newLen);
                    }

                    using (var session = new Win32DiskInterop.PhysicalRawSession(
                        disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                        oldStart, oldLen, newStart, newLen,
                        allowDestructiveForceDismount: false))
                    {
                        if (string.IsNullOrEmpty(savedLetter) && !string.IsNullOrEmpty(session.OriginalDriveLetter))
                            savedLetter = session.OriginalDriveLetter;

                        var physIo = new ExFatResizer.PhysicalSessionIo(session);
                        if (fs == FileSystemType.exFAT)
                        {
                            ExFatResizer.ResizeOrMoveExFat(
                                physIo, targetPart, oldStart, oldLen, newStart, newLen, false,
                                delegate()
                                {
                                    ApplyOperationToModel(disk, op);
                                    RenumberPartitions(disk);
                                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                                    if (wal != null) wal.CompleteAndDelete();
                                },
                                delegate(int pct, string msg) { ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, pct, msg); },
                                wal);
                        }
                        else
                        {
                            FatResizer.ResizeOrMoveFat(
                                physIo, targetPart, oldStart, oldLen, newStart, newLen,
                                wal,
                                delegate()
                                {
                                    ApplyOperationToModel(disk, op);
                                    RenumberPartitions(disk);
                                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                                    if (wal != null) wal.CompleteAndDelete();
                                },
                                delegate(int pct, string msg) { ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, pct, msg); });
                        }
                    }
                }
                finally
                {
                    if (wal != null) wal.Dispose();
                }

                RestorePhysicalDriveLetterAfterOfflineOp(disk.DiskNumber, disk.DevicePath, newStart, savedLetter);
                return;
            }

            // Case 3: Combined NTFS/ReFS Move (+ optional VDS Shrink/Extend) OR Offline Foreign/RAW/Swap Move
            long currentLen = oldLen;
            if (isVdsManaged && newLen < oldLen)
            {
                long preReclaimed;
                string shrinkErr;
                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 10,
                    "Pre-shrinking NTFS/ReFS volume via VDS before WAL move...");
                if (!VdsDiskInterop.ShrinkVolumeOnline(disk.DiskNumber, oldStart, oldLen - newLen, null, out preReclaimed, out shrinkErr))
                    throw new InvalidOperationException("Pre-move VDS shrink failed: " + shrinkErr);
                currentLen = newLen;
            }

            string origLetter = targetPart.DriveLetter ?? string.Empty;
            if (newStart != oldStart)
            {
                long moveBytes = Math.Min(currentLen, newLen);
                using (var wal = WalMoveJournal.CreatePreallocated(disk, instId, oldStart, newStart, moveBytes, newLen))
                {
                    using (var session = new Win32DiskInterop.PhysicalRawSession(
                        disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                        oldStart, currentLen, newStart, newLen,
                        allowDestructiveForceDismount: false))
                    {
                        if (string.IsNullOrEmpty(origLetter) && !string.IsNullOrEmpty(session.OriginalDriveLetter))
                            origLetter = session.OriginalDriveLetter;

                        wal.ExecuteMove(
                            session.ReadAt,
                            session.WriteAt,
                            session.Flush,
                            delegate(int pct)
                            {
                                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary,
                                    20 + (int)(pct * 0.65), string.Format("WAL physical sector move: {0}%...", pct));
                            });

                        long tableCommitLen = (isVdsManaged && newLen > currentLen) ? currentLen : newLen;
                        targetPart.StartingOffset = newStart;
                        targetPart.PartitionLength = tableCommitLen;
                        if (targetPart.IsLogical) targetPart.EbrHeaderOffset = 0;
                        RenumberPartitions(disk);

                        if (fs == FileSystemType.LinuxSwap && tableCommitLen != oldLen)
                            ResizeLinuxSwapViaSession(session, targetPart);
                        else
                            RawDiskEngine.SyncBootSectorHiddenOffsetAfterMove(disk, targetPart, session);

                        Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                        wal.CompleteAndDelete();
                    }
                }
            }
            else if (fs == FileSystemType.LinuxSwap && newLen != oldLen)
            {
                using (var session = new Win32DiskInterop.PhysicalRawSession(
                    disk.DiskNumber, disk.DevicePath, disk.LogicalSectorSize,
                    oldStart, oldLen, newStart, newLen,
                    allowDestructiveForceDismount: false))
                {
                    ApplyOperationToModel(disk, op);
                    RenumberPartitions(disk);
                    var swp = FindTargetPartitionExact(disk, op) ?? targetPart;
                    ResizeLinuxSwapViaSession(session, swp);
                    Win32DiskInterop.CommitDriveLayoutChangedOnly(disk, session);
                }
            }

            RestorePhysicalDriveLetterAfterOfflineOp(disk.DiskNumber, disk.DevicePath, newStart, origLetter);

            if (isVdsManaged && newLen > currentLen)
            {
                string extErr;
                ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 90,
                    "Extending moved NTFS/ReFS volume via Windows VDS...");
                if (!VdsDiskInterop.ExtendVolumeOnline(disk.DiskNumber, newStart, newLen - currentLen, null, out extErr))
                    throw new InvalidOperationException("Post-move VDS extend failed: " + extErr);
            }
        }

        private void ExecutePhysicalCopyPartition(
            DiskInfo dstDisk,
            PendingOperation op,
            int opIndex,
            int totalOps,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            DiskInfo srcDisk = null;
            if (!string.IsNullOrEmpty(op.SourceDiskPath))
                srcDisk = _baselineDisks.FirstOrDefault(d => string.Equals(d.DevicePath, op.SourceDiskPath, StringComparison.OrdinalIgnoreCase));
            if (srcDisk == null)
                srcDisk = GetBaselineDisk(op.SourceDiskNumber) ?? dstDisk;

            ReadOnlyFileSystemMountEngine.UnmountRange(dstDisk.DiskNumber, op.StartOffset, op.Length);

            Win32DiskInterop.PhysicalRawSession srcSession = null;
            Win32DiskInterop.PhysicalRawSession dstSession = null;

            try
            {
                if (!srcDisk.IsVirtualImage && srcDisk.DiskNumber != dstDisk.DiskNumber)
                {
                    srcSession = new Win32DiskInterop.PhysicalRawSession(
                        srcDisk.DiskNumber, srcDisk.DevicePath, srcDisk.LogicalSectorSize,
                        op.SourceStartOffset, op.SourceLength, op.SourceStartOffset, op.SourceLength,
                        allowDestructiveForceDismount: false);
                }

                long lockMin = (srcDisk.DiskNumber == dstDisk.DiskNumber) ? Math.Min(op.SourceStartOffset, op.StartOffset) : op.StartOffset;
                long lockLen = (srcDisk.DiskNumber == dstDisk.DiskNumber)
                    ? (Math.Max(op.SourceStartOffset + op.SourceLength, op.StartOffset + op.Length) - lockMin)
                    : op.Length;

                dstSession = new Win32DiskInterop.PhysicalRawSession(
                    dstDisk.DiskNumber, dstDisk.DevicePath, dstDisk.LogicalSectorSize,
                    lockMin, lockLen, op.StartOffset, op.Length,
                    allowDestructiveForceDismount: false);

                dstSession.PreZeroUnallocatedEdges(op.StartOffset, op.Length);

                _canCancelCurrentMidOp = true;
                var byteProg = CreateByteProgressCallback(progressCallback, detailedProgress, opIndex, totalOps, op.Summary, 15, 78, "Cloning partition sectors", true);
                const int chunkBytes = 4 * 1048576;
                long copied = 0;

                try
                {
                    while (copied < op.SourceLength)
                    {
                        if (_cancelCurrentMidOp)
                            throw new OperationCanceledException("Partition clone cancelled by user.");

                        int step = (int)Math.Min((long)chunkBytes, op.SourceLength - copied);
                        byte[] buf = srcDisk.IsVirtualImage
                            ? RawDiskEngine.ReadBytes(srcDisk, op.SourceStartOffset + copied, step)
                            : ((srcSession != null) ? srcSession.ReadAt(op.SourceStartOffset + copied, step) : dstSession.ReadAt(op.SourceStartOffset + copied, step));

                        dstSession.WriteAt(op.StartOffset + copied, buf);
                        copied += step;
                        byteProg(copied, op.SourceLength);
                    }
                    dstSession.Flush();
                }
                catch (OperationCanceledException)
                {
                    dstSession.PreZeroUnallocatedEdges(op.StartOffset, op.Length);
                    throw;
                }
                finally
                {
                    _canCancelCurrentMidOp = false;
                }

                bool isVdsFs = op.NewFileSystem == FileSystemType.NTFS || op.NewFileSystem == FileSystemType.ReFS;
                long initialCommitLen = (isVdsFs && op.Length > op.SourceLength) ? op.SourceLength : op.Length;

                ApplyOperationToModel(dstDisk, op);
                RenumberPartitions(dstDisk);
                var clonedPart = dstDisk.Partitions.First(p => !p.IsExtendedContainer && p.StartingOffset == op.StartOffset);
                clonedPart.PartitionLength = initialCommitLen;

                RawDiskEngine.SyncBootSectorHiddenOffsetAfterMove(dstDisk, clonedPart, dstSession);
                if (op.RandomizeCloneUuid)
                    RawDiskEngine.RandomizeClonedVolumeIdentity(dstDisk, clonedPart, dstSession);

                if (op.Length > op.SourceLength && !isVdsFs)
                {
                    var physIo = new ExFatResizer.PhysicalSessionIo(dstSession);
                    if (op.NewFileSystem == FileSystemType.exFAT)
                    {
                        ExFatResizer.ResizeOrMoveExFat(physIo, clonedPart, op.StartOffset, op.SourceLength, op.StartOffset, op.Length, false, delegate() { }, null);
                    }
                    else if (op.NewFileSystem == FileSystemType.FAT32 || op.NewFileSystem == FileSystemType.EfiSystem || op.NewFileSystem == FileSystemType.FAT16)
                    {
                        FatResizer.ResizeOrMoveFat(physIo, clonedPart, op.StartOffset, op.SourceLength, op.StartOffset, op.Length, null, delegate() { }, null);
                    }
                    else if (op.NewFileSystem == FileSystemType.LinuxSwap)
                    {
                        ResizeLinuxSwapViaSession(dstSession, clonedPart);
                    }
                }

                Win32DiskInterop.CommitDriveLayoutChangedOnly(dstDisk, dstSession);
                dstSession.Flush();
            }
            finally
            {
                if (dstSession != null) dstSession.Dispose();
                if (srcSession != null) srcSession.Dispose();
            }

            Win32DiskInterop.NotifyDiskPropertiesUpdated(dstDisk.DevicePath);

            if ((op.NewFileSystem == FileSystemType.NTFS || op.NewFileSystem == FileSystemType.ReFS) && op.Length > op.SourceLength)
            {
                string curLetter, volGuid;
                Win32DiskInterop.WaitForPartitionVolume(dstDisk.DiskNumber, op.StartOffset, 5000, out curLetter, out volGuid, false);
                string extErr;
                if (!VdsDiskInterop.ExtendVolumeOnline(dstDisk.DiskNumber, op.StartOffset, op.Length - op.SourceLength, null, out extErr))
                    throw new InvalidOperationException("Cloned NTFS/ReFS partition created, but VDS online extend failed: " + extErr);
            }
        }

        private static void WriteFileSystemViaPhysicalSession(DiskInfo disk, PartitionEntry part, Win32DiskInterop.PhysicalRawSession session)
        {
            // WriteFileSystemHeader routes through RawDiskEngine.WriteBytes -> WriteRawDiskSectors; ensure session flushes cleanly before & after
            session.Flush();
            bool prevRaw = disk.CanRawRead;
            disk.CanRawRead = true;
            try
            {
                RawDiskEngine.WriteFileSystemHeader(disk, part);
            }
            finally
            {
                disk.CanRawRead = prevRaw;
            }
        }

        private static void ResizeLinuxSwapViaSession(Win32DiskInterop.PhysicalRawSession session, PartitionEntry part)
        {
            if (part.PartitionLength < 8192L) return;
            byte[] hdr = session.ReadAt(part.StartingOffset, 4096);
            uint totalPages = (uint)Math.Min((ulong)uint.MaxValue, (ulong)(part.PartitionLength / 4096L));
            if (totalPages > 1)
            {
                BitConverter.GetBytes(totalPages - 1u).CopyTo(hdr, 0x404);
                session.WriteAt(part.StartingOffset, hdr);
                session.Flush();
            }
        }

        private static void WipePhysicalSessionRange(
            Win32DiskInterop.PhysicalRawSession session,
            long startOffset,
            long length,
            WipePattern pattern,
            Action<long, long> onProgress)
        {
            const int chunkSize = 4 * 1048576;
            byte[] buf = new byte[(int)Math.Min((long)chunkSize, length)];
            Random rng = pattern == WipePattern.RandomDoD ? new Random() : null;
            if (pattern == WipePattern.OnesFill)
            {
                for (int i = 0; i < buf.Length; i++) buf[i] = 0xFF;
            }

            long written = 0;
            while (written < length)
            {
                int step = (int)Math.Min((long)buf.Length, length - written);
                if (rng != null)
                    rng.NextBytes(buf);

                if (step == buf.Length)
                    session.WriteAt(startOffset + written, buf);
                else
                {
                    byte[] tail = new byte[step];
                    Array.Copy(buf, 0, tail, 0, step);
                    session.WriteAt(startOffset + written, tail);
                }
                written += step;
                if (onProgress != null)
                    onProgress(written, length);
            }
        }

        private static void RestorePhysicalDriveLetterAfterOfflineOp(int diskNumber, string devicePath, long exactStartOffset, string savedLetter)
        {
            Win32DiskInterop.NotifyDiskPropertiesUpdated(devicePath);
            string curLetter;
            string volGuid;
            if (Win32DiskInterop.WaitForPartitionVolume(diskNumber, exactStartOffset, 5000, out curLetter, out volGuid, assignDriveLetterIfMissing: false))
            {
                if (!string.IsNullOrEmpty(savedLetter) && string.IsNullOrEmpty(curLetter) && !string.IsNullOrEmpty(volGuid))
                {
                    Win32DiskInterop.SetVolumeMountPoint(savedLetter.TrimEnd('\\') + "\\", volGuid);
                }
            }
        }

        private static string MapWindowsFormatName(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                    return "NTFS";
                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                    return "FAT32";
                case FileSystemType.FAT16:
                    return "FAT";
                case FileSystemType.exFAT:
                    return "EXFAT";
                case FileSystemType.ReFS:
                    return "REFS";
                default:
                    return string.Empty;
            }
        }

        private static string MapDiskPartFs(FileSystemType fs, long partitionLengthBytes = 0)
        {
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                    return "ntfs";
                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                    if (partitionLengthBytes > 32L * 1024L * 1048576L)
                        return string.Empty; // Windows fmifs/format artificially caps FAT32 at 32 GiB; use userspace formatter > 32 GiB
                    return "fat32";
                case FileSystemType.FAT16:
                    if (partitionLengthBytes > 4096L * 1048576L)
                        return string.Empty;
                    return "fat";
                case FileSystemType.exFAT:
                    return "exfat";
                case FileSystemType.ReFS:
                    return "refs";
                default:
                    return string.Empty;
            }
        }

        private bool FormatPhysicalWindowsVolume(
            DiskInfo disk,
            long expectedStart,
            FileSystemType fs,
            string label,
            long targetLenBytes,
            int opIndex,
            int totalOps,
            string summary,
            Action<int, string> progressCallback,
            Action<OperationProgressReport> detailedProgress)
        {
            string fsName = MapWindowsFormatName(fs);
            if (string.IsNullOrEmpty(fsName))
                return false;

            if (string.IsNullOrEmpty(MapDiskPartFs(fs, targetLenBytes)))
                return false;

            ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, summary, 55,
                "Waiting for exact Windows volume object...",
                indeterminate: true);

            bool assignLetter = fs != FileSystemType.EfiSystem && fs != FileSystemType.WindowsRecovery;
            string driveLetter, volGuid;
            bool hasVol = Win32DiskInterop.WaitForPartitionVolume(disk.DiskNumber, expectedStart, 5000, out driveLetter, out volGuid, assignLetter);

            string fmifsErr = string.Empty;
            bool formatted = false;
            if (hasVol)
            {
                string[] candidates = (!string.IsNullOrEmpty(driveLetter) && !string.IsNullOrEmpty(volGuid))
                    ? new string[] { driveLetter, volGuid }
                    : (!string.IsNullOrEmpty(driveLetter) ? new string[] { driveLetter } : new string[] { volGuid });

                for (int ci = 0; ci < candidates.Length; ci++)
                {
                    string target = candidates[ci];
                    if (string.IsNullOrEmpty(target)) continue;

                    ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, summary, 62,
                        string.Format("Formatting {0} via Windows fmifs.dll ({1})...", fsName, target.TrimEnd('\\')),
                        logLine: string.Format("  [fmifs.dll] FormatEx({0}, {1})...", target.TrimEnd('\\'), fsName));

                    string err;
                    if (Win32DiskInterop.TryFormatVolumeWithFmifs(
                        target,
                        fsName,
                        label,
                        delegate(int pct)
                        {
                            ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, summary,
                                62 + (int)Math.Round(pct * 0.28),
                                string.Format("Formatting {0}: {1}%...", fsName, pct));
                        },
                        delegate(string line)
                        {
                            ReportProgress(progressCallback, detailedProgress, opIndex, totalOps, summary, 76,
                                "FormatEx: " + line, logLine: "  [fmifs] " + line);
                        },
                        out err))
                    {
                        formatted = true;
                        break;
                    }
                    if (!string.IsNullOrEmpty(err))
                        fmifsErr = err;
                }
            }

            if (formatted)
            {
                Win32DiskInterop.NotifyDiskPropertiesUpdated(disk.DevicePath);
                return true;
            }

            if (fs == FileSystemType.NTFS || fs == FileSystemType.WindowsRecovery || fs == FileSystemType.ReFS)
            {
                string detail = !hasVol
                    ? "Windows did not expose a volume object at exact offset 0x" + expectedStart.ToString("X")
                    : (!string.IsNullOrEmpty(fmifsErr) ? fmifsErr : "fmifs.dll FormatEx failed");
                throw new InvalidOperationException(string.Format("Native Windows formatting failed for {0}: {1}", fs, detail));
            }

            return false;
        }

        public static string BuildDiskPartScript(PendingOperation op, PartitionTableStyle tableStyle = PartitionTableStyle.GPT)
        {
            var sb = new StringBuilder();
            sb.AppendLine("select disk " + op.TargetDiskNumber);
            long targetLenBytes = op.Length > 0 ? op.Length : op.OriginalLength;
            long sizeMb = Math.Max(1, op.Length / 1048576L);
            long offsetKb = op.StartOffset / 1024L;

            Guid resolvedGptGuid = op.NewGptTypeGuid != Guid.Empty
                ? op.NewGptTypeGuid
                : GptPartitionTypeGuids.ForFileSystem(op.NewFileSystem);
            byte resolvedMbrId = op.NewMbrType != 0
                ? op.NewMbrType
                : RawDiskEngine.GetDefaultMbrType(op.NewFileSystem);

            switch (op.Type)
            {
                case OperationType.CreatePartitionTable:
                    sb.AppendLine("clean");
                    sb.AppendLine(op.NewTableStyle == PartitionTableStyle.GPT ? "convert gpt" : "convert mbr");
                    break;

                case OperationType.CreatePartition:
                    if (tableStyle == PartitionTableStyle.GPT && op.NewFileSystem == FileSystemType.EfiSystem)
                        sb.AppendLine(string.Format("create partition efi size={0} offset={1}", sizeMb, offsetKb));
                    else if (tableStyle == PartitionTableStyle.GPT && op.NewFileSystem == FileSystemType.MicrosoftReserved)
                        sb.AppendLine(string.Format("create partition msr size={0} offset={1}", sizeMb, offsetKb));
                    else if (tableStyle == PartitionTableStyle.MBR && op.CreateAsLogical)
                        sb.AppendLine(string.Format("create partition logical size={0} offset={1}", sizeMb, offsetKb));
                    else
                        sb.AppendLine(string.Format("create partition primary size={0} offset={1}", sizeMb, offsetKb));

                    string fsArg = MapDiskPartFs(op.NewFileSystem, targetLenBytes);
                    if (!string.IsNullOrEmpty(fsArg))
                    {
                        string lbl = string.IsNullOrEmpty(op.NewLabel) ? "" : " label=\"" + op.NewLabel + "\"";
                        sb.AppendLine(string.Format("format fs={0} quick{1}", fsArg, lbl));
                        if (op.NewFileSystem != FileSystemType.EfiSystem && (op.NewGptAttributes & Win32DiskInterop.GPT_BASIC_DATA_ATTRIBUTE_NO_DRIVE_LETTER) == 0)
                            sb.AppendLine("assign noerr");
                    }
                    else if (op.NewFileSystem != FileSystemType.MicrosoftReserved)
                    {
                        if (tableStyle == PartitionTableStyle.GPT && resolvedGptGuid != Guid.Empty)
                            sb.AppendLine("set id=" + resolvedGptGuid.ToString("D") + " override");
                        else if (tableStyle == PartitionTableStyle.MBR && resolvedMbrId != 0)
                            sb.AppendLine(string.Format("set id={0:X2} override", resolvedMbrId));
                    }
                    if (tableStyle == PartitionTableStyle.GPT && op.NewGptAttributes != 0)
                        sb.AppendLine(string.Format("gpt attributes=0x{0:X16}", op.NewGptAttributes));
                    if (tableStyle == PartitionTableStyle.MBR && op.NewMbrBoot && !op.CreateAsLogical)
                        sb.AppendLine("active");
                    break;

                case OperationType.DeletePartition:
                    sb.AppendLine("select partition " + op.TargetPartitionNumber);
                    sb.AppendLine("delete partition override");
                    break;

                case OperationType.FormatPartition:
                    sb.AppendLine("select partition " + op.TargetPartitionNumber);
                    if (tableStyle == PartitionTableStyle.GPT && resolvedGptGuid != Guid.Empty)
                        sb.AppendLine("set id=" + resolvedGptGuid.ToString("D") + " override");
                    else if (tableStyle == PartitionTableStyle.MBR && resolvedMbrId != 0)
                        sb.AppendLine(string.Format("set id={0:X2} override", resolvedMbrId));

                    string fmtFs = MapDiskPartFs(op.NewFileSystem, targetLenBytes);
                    if (!string.IsNullOrEmpty(fmtFs))
                    {
                        string lbl = string.IsNullOrEmpty(op.NewLabel) ? "" : " label=\"" + op.NewLabel + "\"";
                        sb.AppendLine(string.Format("format fs={0} quick{1}", fmtFs, lbl));
                        sb.AppendLine("assign noerr");
                    }
                    break;

                case OperationType.ResizeMovePartition:
                    sb.AppendLine("select partition " + op.TargetPartitionNumber);
                    if (op.StartOffset != op.OriginalStartOffset)
                        sb.AppendLine("REM Note: Sector LBA move is executed via WinParted WAL Move Journal (not supported natively by DiskPart)");
                    if (op.Length > op.OriginalLength)
                    {
                        long extendMb = Math.Max(1, (op.Length - op.OriginalLength) / 1048576L);
                        sb.AppendLine("extend size=" + extendMb);
                    }
                    else if (op.Length < op.OriginalLength)
                    {
                        long shrinkMb = Math.Max(1, (op.OriginalLength - op.Length) / 1048576L);
                        sb.AppendLine("shrink desired=" + shrinkMb + " minimum=" + shrinkMb);
                    }
                    break;

                case OperationType.ChangeFlags:
                    sb.AppendLine("select partition " + op.TargetPartitionNumber);
                    if (tableStyle == PartitionTableStyle.GPT)
                    {
                        if (op.NewGptTypeGuid != Guid.Empty)
                            sb.AppendLine("set id=" + op.NewGptTypeGuid.ToString("D") + " override");
                        sb.AppendLine(string.Format("gpt attributes=0x{0:X16}", op.NewGptAttributes));
                    }
                    else
                    {
                        if (op.NewMbrType != 0)
                            sb.AppendLine(string.Format("set id={0:X2} override", op.NewMbrType));
                        sb.AppendLine(op.NewMbrBoot ? "active" : "inactive");
                    }
                    break;

                case OperationType.CheckPartition:
                    sb.AppendLine("REM Integrity verification / chkdsk on partition " + op.TargetPartitionNumber);
                    break;

                default:
                    sb.AppendLine("detail disk");
                    break;
            }
            return sb.ToString().TrimEnd();
        }
    }
}
