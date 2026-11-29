using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace WinParted.Models
{
    /// <summary>
    /// Partition table layout format detected on or written to a disk.
    /// </summary>
    public enum PartitionTableStyle
    {
        Unknown = 0,
        MBR = 1,
        GPT = 2,
        RAW = 3
    }

    /// <summary>
    /// Virtual disk container format detected when opening a disk image file.
    /// </summary>
    public enum VhdContainerFormat
    {
        RawImg = 0,
        FixedVhd = 1,
        DynamicVhd = 2,
        DifferencingVhd = 3,
        Vhdx = 4
    }

    /// <summary>
    /// Supported filesystems and partition container types across Windows, Linux, BSD/Unix, and macOS.
    /// </summary>
    public enum FileSystemType
    {
        Unallocated,
        NTFS,
        FAT32,
        FAT16,
        exFAT,
        ReFS,
        Ext2,
        Ext3,
        Ext4,
        Btrfs,
        XFS,
        F2FS,
        ZFS,
        SquashFS,
        ISO9660,
        UDF,
        LinuxSwap,
        LVM2,
        BitLocker,
        APFS,
        HFSPlus,
        HFS,
        EfiSystem,
        MicrosoftReserved,
        WindowsRecovery,
        Extended,
        RAW
    }

    /// <summary>
    /// Queued non-destructive and destructive operation types managed by <see cref="WinParted.Core.OperationQueueManager"/>.
    /// </summary>
    public enum OperationType
    {
        CreatePartition,
        DeletePartition,
        ResizeMovePartition,
        FormatPartition,
        ChangeLabel,
        ChangeFlags,
        CreatePartitionTable,
        CopyPartition,
        WipePartition,
        RestorePartitionTable,
        CheckPartition
    }

    /// <summary>
    /// Partition start/size alignment strategy (1 MiB SSD standard, legacy cylinder, or exact sector).
    /// </summary>
    public enum AlignmentMode
    {
        MiB = 0,
        Cylinder = 1,
        None = 2
    }

    /// <summary>
    /// Data overwrite pattern used during secure partition wiping.
    /// </summary>
    public enum WipePattern
    {
        ZeroFill = 0,
        OnesFill = 1,
        RandomDoD = 2
    }

    /// <summary>
    /// Standard UEFI / GPT partition type GUID definitions (including LDM, Storage Spaces, and RAID).
    /// </summary>
    public static class GptPartitionTypeGuids
    {
        public static readonly Guid Unused = Guid.Empty;
        public static readonly Guid EfiSystem = new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
        public static readonly Guid MicrosoftReserved = new Guid("e3c9e316-0b5c-4db8-817d-f92df00215ae");
        public static readonly Guid BasicData = new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
        public static readonly Guid WindowsRecovery = new Guid("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
        public static readonly Guid LdmMetadata = new Guid("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3");
        public static readonly Guid LdmData = new Guid("af9b60a0-1431-4f62-bc68-3311714a69ad");
        public static readonly Guid StorageSpaces = new Guid("e75caf8f-f680-4cee-afa3-b001e56efc2d");
        public static readonly Guid LinuxFilesystem = new Guid("0fc63daf-8483-4772-8e79-3d69d8477de4");
        public static readonly Guid LinuxSwap = new Guid("0657fd6d-a4ab-43c4-84e5-0933c84b4f4f");
        public static readonly Guid LinuxLvm = new Guid("e6d6d379-f507-44c2-a23c-238f2a3df928");
        public static readonly Guid LinuxRaid = new Guid("a19d880f-05fc-4d3b-a006-743f0f84911e");
        public static readonly Guid IntelRst = new Guid("d3bfe2de-3daf-11df-ba40-e3a556d89593");
        public static readonly Guid ZfsMember = new Guid("6a898cc3-1dd2-11b2-99a6-080020736631");
        public static readonly Guid BiosBoot = new Guid("21686148-6449-6e6f-744e-656564454649");
        public static readonly Guid AppleApfs = new Guid("7c3457ef-0000-11aa-aa11-00306543ecac");
        public static readonly Guid AppleHfs = new Guid("48465300-0000-11aa-aa11-00306543ecac");
        public static readonly Guid AppleBoot = new Guid("426f6f74-0000-11aa-aa11-00306543ecac");
        public static readonly Guid AppleUfs = new Guid("55465300-0000-11aa-aa11-00306543ecac");
        public static readonly Guid AppleCoreStorage = new Guid("53746f72-6167-11aa-aa11-00306543ecac");
        public static readonly Guid AppleRaid = new Guid("52414944-0000-11aa-aa11-00306543ecac");

        public static string Describe(Guid g)
        {
            if (g == Guid.Empty) return "Unused";
            if (g == EfiSystem) return "EFI System Partition";
            if (g == MicrosoftReserved) return "Microsoft Reserved (MSR)";
            if (g == BasicData) return "Basic Data (Windows/FAT/NTFS)";
            if (g == WindowsRecovery) return "Windows Recovery Environment";
            if (g == LdmMetadata) return "Microsoft LDM Metadata (Dynamic Disk)";
            if (g == LdmData) return "Microsoft LDM Data (Dynamic Disk)";
            if (g == StorageSpaces) return "Microsoft Storage Spaces Pool";
            if (g == LinuxFilesystem) return "Linux Filesystem Data";
            if (g == LinuxSwap) return "Linux Swap";
            if (g == LinuxLvm) return "Linux LVM";
            if (g == LinuxRaid) return "Linux Software RAID (mdadm)";
            if (g == IntelRst) return "Intel Rapid Storage / RAID";
            if (g == ZfsMember) return "OpenZFS / Solaris Pool";
            if (g == BiosBoot) return "BIOS Boot Partition";
            if (g == AppleApfs) return "Apple APFS";
            if (g == AppleHfs) return "Apple HFS+ / HFSX";
            if (g == AppleBoot) return "Apple Boot / Recovery HD";
            if (g == AppleUfs) return "Apple UFS";
            if (g == AppleCoreStorage) return "Apple CoreStorage";
            if (g == AppleRaid) return "Apple RAID";
            return g.ToString("B");
        }

        public static Guid ForFileSystem(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.EfiSystem:
                    return EfiSystem;
                case FileSystemType.MicrosoftReserved:
                    return MicrosoftReserved;
                case FileSystemType.WindowsRecovery:
                    return WindowsRecovery;
                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                case FileSystemType.Btrfs:
                case FileSystemType.XFS:
                case FileSystemType.F2FS:
                case FileSystemType.SquashFS:
                    return LinuxFilesystem;
                case FileSystemType.ZFS:
                    return ZfsMember;
                case FileSystemType.ISO9660:
                case FileSystemType.UDF:
                    return BasicData;
                case FileSystemType.LinuxSwap:
                    return LinuxSwap;
                case FileSystemType.LVM2:
                    return LinuxLvm;
                case FileSystemType.APFS:
                    return AppleApfs;
                case FileSystemType.HFSPlus:
                case FileSystemType.HFS:
                    return AppleHfs;
                default:
                    return BasicData;
            }
        }
    }

    /// <summary>
    /// Enforces the Zero-Facade Capability Matrix across both UI dialogs/menus and core engine validators.
    /// Operations that lack a 100% spec-compliant implementation are honestly disabled with a clear explanation.
    /// </summary>
    public static class FileSystemCapabilities
    {
        public static bool CanFormat(FileSystemType fs, bool isUnattachedVirtualImage, out string reason)
        {
            reason = string.Empty;
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                    if (isUnattachedVirtualImage)
                    {
                        reason = "NTFS formatting requires the native Windows NTFS driver (fmifs.dll / VDS). Attach this image as a loopback VHD (Admin) or choose exFAT, FAT32, FAT16, or Ext4.";
                        return false;
                    }
                    return true;

                case FileSystemType.ReFS:
                    if (isUnattachedVirtualImage)
                    {
                        reason = "ReFS formatting requires the native Windows ReFS driver on a mounted/attached volume.";
                        return false;
                    }
                    return true;

                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                case FileSystemType.FAT16:
                case FileSystemType.exFAT:
                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                case FileSystemType.LinuxSwap:
                case FileSystemType.MicrosoftReserved:
                case FileSystemType.RAW:
                    return true;

                case FileSystemType.Btrfs:
                case FileSystemType.XFS:
                case FileSystemType.APFS:
                case FileSystemType.HFSPlus:
                case FileSystemType.HFS:
                case FileSystemType.ZFS:
                case FileSystemType.F2FS:
                case FileSystemType.UDF:
                case FileSystemType.SquashFS:
                case FileSystemType.ISO9660:
                case FileSystemType.LVM2:
                case FileSystemType.BitLocker:
                    reason = string.Format(
                        "Formatting {0} is disabled because WinParted only writes 100% OS-driver-compliant filesystems (NTFS, exFAT, FAT16, FAT32, Ext2/3/4, Linux Swap, RAW).",
                        FileSystemColors.GetDisplayName(fs));
                    return false;

                default:
                    reason = "Formatting is not supported for " + FileSystemColors.GetDisplayName(fs) + ".";
                    return false;
            }
        }

        public static List<FileSystemType> GetFormattableFileSystems(bool isUnattachedVirtualImage, PartitionTableStyle tableStyle)
        {
            var candidates = new FileSystemType[]
            {
                FileSystemType.NTFS,
                FileSystemType.exFAT,
                FileSystemType.FAT32,
                FileSystemType.FAT16,
                FileSystemType.Ext4,
                FileSystemType.Ext3,
                FileSystemType.Ext2,
                FileSystemType.LinuxSwap,
                FileSystemType.EfiSystem,
                FileSystemType.MicrosoftReserved,
                FileSystemType.ReFS,
                FileSystemType.RAW
            };

            var allowed = new List<FileSystemType>();
            for (int i = 0; i < candidates.Length; i++)
            {
                FileSystemType fs = candidates[i];
                if (fs == FileSystemType.MicrosoftReserved && tableStyle != PartitionTableStyle.GPT)
                    continue;
                string dummy;
                if (CanFormat(fs, isUnattachedVirtualImage, out dummy))
                    allowed.Add(fs);
            }
            return allowed;
        }

        public static bool CanResize(FileSystemType fs, bool isUnattachedVirtualImage, bool isBitLockerUnlocked, out string reason)
        {
            reason = string.Empty;
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                case FileSystemType.ReFS:
                    if (isUnattachedVirtualImage)
                    {
                        reason = string.Format(
                            "Shrinking/extending {0} requires Windows Virtual Disk Service (VDS). Attach the VHD image via Loopback Attach (Admin) to resize {0} safely, or move it without changing its size.",
                            FileSystemColors.GetDisplayName(fs));
                        return false;
                    }
                    return true;

                case FileSystemType.BitLocker:
                    if (isUnattachedVirtualImage || !isBitLockerUnlocked)
                    {
                        reason = "BitLocker encrypted volumes must be unlocked in Windows before online VDS shrink/extend can run.";
                        return false;
                    }
                    return true;

                case FileSystemType.exFAT:
                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                case FileSystemType.FAT16:
                case FileSystemType.LinuxSwap:
                case FileSystemType.RAW:
                    return true;

                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                    reason = "In-place Ext2/3/4 shrink/grow is disabled on Windows (requires native Linux e2fsck + resize2fs). Sector Move and Clone are supported.";
                    return false;

                default:
                    reason = string.Format(
                        "In-place shrink/grow is not supported for {0}. Sector Move, Clone, Delete, and Wipe remain available.",
                        FileSystemColors.GetDisplayName(fs));
                    return false;
            }
        }

        public static bool CanMoveOrClone(FileSystemType fs, bool isBitLockerEncrypted, out string reason)
        {
            reason = string.Empty;
            if (fs == FileSystemType.BitLocker || isBitLockerEncrypted)
            {
                reason = "Offline sector Move/Clone of BitLocker-encrypted partitions is blocked to prevent FVE metadata/boot mismatch. Decrypt or suspend BitLocker first, or use online VDS Shrink/Extend.";
                return false;
            }
            if (fs == FileSystemType.Unallocated || fs == FileSystemType.Extended)
            {
                reason = "Cannot move or clone an unallocated or extended container slice directly.";
                return false;
            }
            return true;
        }

        public static bool CanRelabelInPlace(FileSystemType fs, bool isUnattachedVirtualImage, out string reason)
        {
            reason = string.Empty;
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                case FileSystemType.ReFS:
                    if (isUnattachedVirtualImage)
                    {
                        reason = "Relabeling NTFS/ReFS volume labels requires a mounted Windows volume (SetVolumeLabel). GPT partition name can still be edited.";
                        return false;
                    }
                    return true;

                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                case FileSystemType.FAT16:
                case FileSystemType.exFAT:
                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                case FileSystemType.LinuxSwap:
                    return true;

                default:
                    reason = string.Format("In-place superblock relabeling is disabled for {0} to preserve native metadata checksums.", FileSystemColors.GetDisplayName(fs));
                    return false;
            }
        }

        public static bool CanBrowseReadOnly(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                case FileSystemType.Btrfs:
                case FileSystemType.XFS:
                case FileSystemType.APFS:
                case FileSystemType.HFSPlus:
                case FileSystemType.HFS:
                case FileSystemType.ISO9660:
                    return true;
                default:
                    return false;
            }
        }

        public static bool CanCheck(FileSystemType fs, bool isUnattachedVirtualImage, out bool supportsRepair, out string description)
        {
            supportsRepair = false;
            description = string.Empty;
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                case FileSystemType.ReFS:
                    if (isUnattachedVirtualImage)
                    {
                        description = "NTFS/ReFS boot sector & backup boot structural check (attach VHD in Windows for full chkdsk).";
                        return true;
                    }
                    supportsRepair = true;
                    description = "Native Windows chkdsk / fmifs.dll verification (Read-Only scan or /F repair).";
                    return true;

                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                case FileSystemType.FAT16:
                case FileSystemType.exFAT:
                    supportsRepair = !isUnattachedVirtualImage;
                    description = isUnattachedVirtualImage
                        ? "Full userspace BPB, FAT, cluster-chain, and checksum integrity audit."
                        : "Native Windows chkdsk + spec-level BPB/FAT/checksum verification.";
                    return true;

                case FileSystemType.Ext2:
                case FileSystemType.Ext3:
                case FileSystemType.Ext4:
                case FileSystemType.Btrfs:
                case FileSystemType.XFS:
                case FileSystemType.APFS:
                case FileSystemType.HFSPlus:
                case FileSystemType.HFS:
                case FileSystemType.ISO9660:
                case FileSystemType.LinuxSwap:
                case FileSystemType.ZFS:
                case FileSystemType.F2FS:
                case FileSystemType.UDF:
                case FileSystemType.SquashFS:
                case FileSystemType.LVM2:
                    description = "Read-only superblock magic, geometry, and metadata checksum verification.";
                    return true;

                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Immutable hardware/image identity snapshot used to bind queued operations and WAL journals
    /// to a specific disk even if removable USB drive numbers shift.
    /// </summary>
    public sealed class DiskFingerprint
    {
        public DiskFingerprint()
        {
            SerialNumber = string.Empty;
            Model = string.Empty;
            BackingFilePath = string.Empty;
        }

        public PartitionTableStyle PartitionStyle { get; set; }
        public Guid GptDiskGuid { get; set; }
        public uint MbrSignature { get; set; }
        public long TotalSizeBytes { get; set; }
        public int LogicalSectorSize { get; set; }
        public string SerialNumber { get; set; }
        public string Model { get; set; }
        public bool IsVirtualImage { get; set; }
        public string BackingFilePath { get; set; }

        public static DiskFingerprint FromDisk(DiskInfo disk)
        {
            if (disk == null) return new DiskFingerprint();
            return new DiskFingerprint
            {
                PartitionStyle = disk.PartitionStyle,
                GptDiskGuid = disk.GptDiskGuid,
                MbrSignature = disk.MbrSignature,
                TotalSizeBytes = disk.TotalSizeBytes,
                LogicalSectorSize = disk.LogicalSectorSize > 0 ? disk.LogicalSectorSize : 512,
                SerialNumber = disk.SerialNumber ?? string.Empty,
                Model = disk.Model ?? string.Empty,
                IsVirtualImage = disk.IsVirtualImage,
                BackingFilePath = disk.BackingFilePath ?? string.Empty
            };
        }

        public bool MatchesHardwareIdentity(DiskInfo candidate, out string mismatchReason)
        {
            mismatchReason = string.Empty;
            if (candidate == null)
            {
                mismatchReason = "Candidate disk is null.";
                return false;
            }
            if (IsVirtualImage != candidate.IsVirtualImage)
            {
                mismatchReason = "Virtual vs physical disk mismatch.";
                return false;
            }
            if (IsVirtualImage)
            {
                if (!string.Equals(BackingFilePath, candidate.BackingFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    mismatchReason = "Virtual disk backing file path changed.";
                    return false;
                }
            }
            if (TotalSizeBytes != candidate.TotalSizeBytes)
            {
                mismatchReason = string.Format("Disk capacity changed ({0} -> {1}).", TotalSizeBytes, candidate.TotalSizeBytes);
                return false;
            }
            int candSec = candidate.LogicalSectorSize > 0 ? candidate.LogicalSectorSize : 512;
            if (LogicalSectorSize > 0 && LogicalSectorSize != candSec)
            {
                mismatchReason = string.Format("Logical sector size changed ({0} -> {1}).", LogicalSectorSize, candSec);
                return false;
            }
            if (PartitionStyle == PartitionTableStyle.GPT && candidate.PartitionStyle == PartitionTableStyle.GPT &&
                GptDiskGuid != Guid.Empty && candidate.GptDiskGuid != Guid.Empty && GptDiskGuid != candidate.GptDiskGuid)
            {
                mismatchReason = string.Format("GPT Disk GUID changed ({0} -> {1}).", GptDiskGuid, candidate.GptDiskGuid);
                return false;
            }
            if (PartitionStyle == PartitionTableStyle.MBR && candidate.PartitionStyle == PartitionTableStyle.MBR &&
                MbrSignature != 0 && candidate.MbrSignature != 0 && MbrSignature != candidate.MbrSignature)
            {
                mismatchReason = string.Format("MBR Signature changed (0x{0:X8} -> 0x{1:X8}).", MbrSignature, candidate.MbrSignature);
                return false;
            }
            if (!IsVirtualImage && !string.IsNullOrEmpty(SerialNumber) && !string.IsNullOrEmpty(candidate.SerialNumber) &&
                !string.Equals(SerialNumber, candidate.SerialNumber, StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = string.Format("Hardware serial number changed ('{0}' -> '{1}').", SerialNumber, candidate.SerialNumber);
                return false;
            }
            return true;
        }

        public string ComputeStableToken()
        {
            string raw = string.Format("{0}|{1}|{2:X8}|{3}|{4}|{5}|{6}",
                IsVirtualImage ? BackingFilePath.ToLowerInvariant() : "PHYS",
                GptDiskGuid,
                MbrSignature,
                TotalSizeBytes,
                LogicalSectorSize,
                SerialNumber ?? string.Empty,
                Model ?? string.Empty);
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                    sb.AppendFormat("{0:X2}", hash[i]);
                return sb.ToString();
            }
        }

        public DiskFingerprint Clone()
        {
            return (DiskFingerprint)MemberwiseClone();
        }
    }

    /// <summary>
    /// Provides Material Design 3-inspired border, fill, used-capacity colors, and display labels per filesystem.
    /// </summary>
    public static class FileSystemColors
    {
        public static Color GetBorderColor(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.Unallocated: return Color.FromArgb(148, 163, 184);
                case FileSystemType.NTFS: return Color.FromArgb(22, 163, 74);
                case FileSystemType.FAT32: return Color.FromArgb(22, 101, 52);
                case FileSystemType.FAT16: return Color.FromArgb(34, 197, 94);
                case FileSystemType.exFAT: return Color.FromArgb(16, 185, 129);
                case FileSystemType.ReFS: return Color.FromArgb(13, 148, 136);
                case FileSystemType.Ext2: return Color.FromArgb(59, 130, 246);
                case FileSystemType.Ext3: return Color.FromArgb(37, 99, 235);
                case FileSystemType.Ext4: return Color.FromArgb(29, 78, 216);
                case FileSystemType.Btrfs: return Color.FromArgb(234, 88, 12);
                case FileSystemType.XFS: return Color.FromArgb(202, 138, 4);
                case FileSystemType.F2FS: return Color.FromArgb(236, 72, 153);
                case FileSystemType.ZFS: return Color.FromArgb(6, 182, 212);
                case FileSystemType.SquashFS: return Color.FromArgb(101, 163, 13);
                case FileSystemType.ISO9660: return Color.FromArgb(148, 82, 255);
                case FileSystemType.UDF: return Color.FromArgb(192, 132, 252);
                case FileSystemType.LinuxSwap: return Color.FromArgb(190, 18, 60);
                case FileSystemType.LVM2: return Color.FromArgb(124, 58, 237);
                case FileSystemType.BitLocker: return Color.FromArgb(217, 119, 6);
                case FileSystemType.APFS: return Color.FromArgb(14, 165, 233);
                case FileSystemType.HFSPlus: return Color.FromArgb(99, 102, 241);
                case FileSystemType.HFS: return Color.FromArgb(139, 92, 246);
                case FileSystemType.EfiSystem: return Color.FromArgb(168, 85, 247);
                case FileSystemType.MicrosoftReserved: return Color.FromArgb(100, 116, 139);
                case FileSystemType.WindowsRecovery: return Color.FromArgb(220, 38, 38);
                case FileSystemType.Extended: return Color.FromArgb(8, 145, 178);
                default: return Color.FromArgb(71, 85, 105);
            }
        }

        public static Color GetFillColor(FileSystemType fs)
        {
            Color border = GetBorderColor(fs);
            if (WinParted.UI.ThemeManager.IsDarkMode)
            {
                if (fs == FileSystemType.Unallocated)
                    return Color.FromArgb(36, 41, 52);
                const int dr = 32, dg = 37, db = 47;
                return Color.FromArgb(
                    dr + (border.R - dr) * 35 / 100,
                    dg + (border.G - dg) * 35 / 100,
                    db + (border.B - db) * 35 / 100);
            }

            if (fs == FileSystemType.Unallocated)
                return Color.FromArgb(241, 245, 249);
            return Color.FromArgb(
                Math.Min(255, border.R + (255 - border.R) * 3 / 4),
                Math.Min(255, border.G + (255 - border.G) * 3 / 4),
                Math.Min(255, border.B + (255 - border.B) * 3 / 4));
        }

        public static Color GetUsedColor(FileSystemType fs)
        {
            Color border = GetBorderColor(fs);
            if (WinParted.UI.ThemeManager.IsDarkMode)
            {
                const int dr = 32, dg = 37, db = 47;
                return Color.FromArgb(
                    dr + (border.R - dr) * 62 / 100,
                    dg + (border.G - dg) * 62 / 100,
                    db + (border.B - db) * 62 / 100);
            }

            return Color.FromArgb(
                Math.Min(255, border.R + (255 - border.R) * 2 / 5),
                Math.Min(255, border.G + (255 - border.G) * 2 / 5),
                Math.Min(255, border.B + (255 - border.B) * 2 / 5));
        }

        public static string GetDisplayName(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.Unallocated: return "unallocated";
                case FileSystemType.NTFS: return "ntfs";
                case FileSystemType.FAT32: return "fat32";
                case FileSystemType.FAT16: return "fat16";
                case FileSystemType.exFAT: return "exfat";
                case FileSystemType.ReFS: return "refs";
                case FileSystemType.Ext2: return "ext2";
                case FileSystemType.Ext3: return "ext3";
                case FileSystemType.Ext4: return "ext4";
                case FileSystemType.Btrfs: return "btrfs";
                case FileSystemType.XFS: return "xfs";
                case FileSystemType.F2FS: return "f2fs";
                case FileSystemType.ZFS: return "zfs";
                case FileSystemType.SquashFS: return "squashfs";
                case FileSystemType.ISO9660: return "iso9660";
                case FileSystemType.UDF: return "udf";
                case FileSystemType.LinuxSwap: return "linux-swap";
                case FileSystemType.LVM2: return "lvm2 pv";
                case FileSystemType.BitLocker: return "bitlocker";
                case FileSystemType.APFS: return "apfs";
                case FileSystemType.HFSPlus: return "hfs+";
                case FileSystemType.HFS: return "hfs";
                case FileSystemType.EfiSystem: return "fat32 (ESP)";
                case FileSystemType.MicrosoftReserved: return "msftres";
                case FileSystemType.WindowsRecovery: return "ntfs (WinRE)";
                case FileSystemType.Extended: return "extended";
                default: return "unknown / raw";
            }
        }
    }

    /// <summary>
    /// Represents a single partition slice (or synthetic unallocated gap) on a physical or virtual disk.
    /// </summary>
    public class PartitionEntry
    {
        public PartitionEntry()
        {
            PartitionInstanceId = Guid.Empty;
            LogicalSectorSize = 512;
            PhysicalSectorSize = 4096;
            FileSystem = FileSystemType.RAW;
            DriveLetter = string.Empty;
            VolumeGuidPath = string.Empty;
            Label = string.Empty;
            PartitionName = string.Empty;
            GptTypeGuid = Guid.Empty;
            GptPartitionGuid = Guid.Empty;
            UUID = string.Empty;
            FlagsSummary = string.Empty;
            OsProtectionReason = string.Empty;
        }

        public Guid PartitionInstanceId { get; set; }
        public int Index { get; set; }
        public int PartitionNumber { get; set; }
        public long StartingOffset { get; set; }
        public long PartitionLength { get; set; }
        public int LogicalSectorSize { get; set; }
        public int PhysicalSectorSize { get; set; }

        public FileSystemType FileSystem { get; set; }
        public string DriveLetter { get; set; }
        public string VolumeGuidPath { get; set; }
        public string Label { get; set; }
        public string PartitionName { get; set; }

        public Guid GptTypeGuid { get; set; }
        public Guid GptPartitionGuid { get; set; }
        public ulong GptAttributes { get; set; }

        public byte MbrPartitionType { get; set; }
        public bool MbrBootable { get; set; }
        public bool IsLogical { get; set; }
        public bool IsExtendedContainer { get; set; }
        public long EbrHeaderOffset { get; set; }

        public long? UsedBytes { get; set; }
        public long? FreeBytes { get; set; }
        public long? VdsMinPartitionSizeBytes { get; set; }
        public string UUID { get; set; }
        public string FlagsSummary { get; set; }
        public bool IsSystemOrBoot { get; set; }
        public string OsProtectionReason { get; set; }
        public bool IsBitLockerEncrypted { get; set; }
        public bool IsBitLockerUnlocked { get; set; }
        public int VssSnapshotCount { get; set; }
        public bool IsSwapHibernated { get; set; }
        public bool IsMounted { get; set; }
        public int DiskNumber { get; set; }

        public long EndOffset { get { return StartingOffset + PartitionLength; } }
        public long StartLba { get { return LogicalSectorSize > 0 ? StartingOffset / LogicalSectorSize : 0; } }
        public long EndLba { get { return LogicalSectorSize > 0 ? Math.Max(StartLba, (StartingOffset + PartitionLength) / LogicalSectorSize - 1) : 0; } }
        public long SectorCount { get { return LogicalSectorSize > 0 ? PartitionLength / LogicalSectorSize : 0; } }

        public bool IsUnallocated { get { return FileSystem == FileSystemType.Unallocated; } }
        public bool IsAligned4K { get { return PhysicalSectorSize <= 0 || (StartingOffset % PhysicalSectorSize == 0); } }
        public bool IsAligned1MiB { get { return StartingOffset % 1048576L == 0; } }

        public Guid EnsureInstanceId(uint mbrSignature)
        {
            if (PartitionInstanceId != Guid.Empty)
                return PartitionInstanceId;
            if (GptPartitionGuid != Guid.Empty)
            {
                PartitionInstanceId = GptPartitionGuid;
                return PartitionInstanceId;
            }
            byte[] seed = new byte[16];
            BitConverter.GetBytes(mbrSignature).CopyTo(seed, 0);
            BitConverter.GetBytes(StartingOffset).CopyTo(seed, 4);
            BitConverter.GetBytes((int)(PartitionLength & 0x7FFFFFFFL)).CopyTo(seed, 12);
            seed[7] = (byte)((seed[7] & 0x0F) | 0x40);
            seed[8] = (byte)((seed[8] & 0x3F) | 0x80);
            PartitionInstanceId = new Guid(seed);
            return PartitionInstanceId;
        }

        public string LinuxStyleDeviceName
        {
            get
            {
                char diskChar = (char)('a' + Math.Max(0, Math.Min(25, DiskNumber)));
                if (IsUnallocated)
                    return "unallocated";
                return string.Format("/dev/sd{0}{1} (Disk {2}, Part {3}{4})",
                    diskChar, PartitionNumber, DiskNumber, PartitionNumber, IsLogical ? " Logical" : "");
            }
        }

        public string ShortDeviceName
        {
            get
            {
                if (IsUnallocated) return "unallocated";
                string kind = IsLogical ? " [L]" : "";
                if (!string.IsNullOrEmpty(DriveLetter))
                    return string.Format("Part #{0}{1} ({2})", PartitionNumber, kind, DriveLetter);
                return string.Format("Part #{0}{1}", PartitionNumber, kind);
            }
        }

        public double UsedFraction
        {
            get
            {
                if (IsUnallocated || PartitionLength <= 0 || !UsedBytes.HasValue) return 0.0;
                double frac = (double)UsedBytes.Value / PartitionLength;
                if (frac < 0.0) return 0.0;
                if (frac > 1.0) return 1.0;
                return frac;
            }
        }

        public PartitionEntry Clone()
        {
            return (PartitionEntry)MemberwiseClone();
        }
    }

    /// <summary>
    /// Represents an entire physical drive (<c>\\.\PhysicalDriveN</c>) or virtual disk image (<c>.img</c>/<c>.vhd</c>),
    /// along with its geometry, partition table header metadata, volume-manager flags, and parsed partitions.
    /// </summary>
    public class DiskInfo
    {
        public DiskInfo()
        {
            DevicePath = string.Empty;
            BackingFilePath = string.Empty;
            Model = "Unknown Disk";
            Vendor = string.Empty;
            SerialNumber = string.Empty;
            FirmwareRevision = string.Empty;
            BusTypeName = "Unknown";
            PartitionStyle = PartitionTableStyle.Unknown;
            VhdFormat = VhdContainerFormat.RawImg;
            LogicalSectorSize = 512;
            PhysicalSectorSize = 4096;
            GptDiskGuid = Guid.Empty;
            GptPrimaryEntriesLba = 2;
            GptEntryCount = 128;
            GptEntrySize = 128;
            MaxPartitions = 128;
            GptCrcValid = true;
            VolumeManagerLockReason = string.Empty;
            Partitions = new List<PartitionEntry>();
        }

        public int DiskNumber { get; set; }
        public string DevicePath { get; set; }
        public bool IsVirtualImage { get; set; }
        public string BackingFilePath { get; set; }
        public VhdContainerFormat VhdFormat { get; set; }
        public long RawFileLengthBytes { get; set; }
        public byte[] FixedVhdFooterBytes { get; set; }
        public bool IsLoopbackAttachedVhd { get; set; }

        public string Model { get; set; }
        public string Vendor { get; set; }
        public string SerialNumber { get; set; }
        public string FirmwareRevision { get; set; }
        public string BusTypeName { get; set; }

        public PartitionTableStyle PartitionStyle { get; set; }
        public long TotalSizeBytes { get; set; }
        public int LogicalSectorSize { get; set; }
        public int PhysicalSectorSize { get; set; }

        public uint MbrSignature { get; set; }
        public bool HasExtendedContainer { get; set; }
        public long ExtendedContainerOffset { get; set; }
        public long ExtendedContainerLength { get; set; }
        public byte ExtendedContainerType { get; set; }

        public Guid GptDiskGuid { get; set; }
        public long GptFirstUsableLba { get; set; }
        public long GptLastUsableLba { get; set; }
        public long GptPrimaryEntriesLba { get; set; }
        public int GptEntryCount { get; set; }
        public int GptEntrySize { get; set; }

        public int MaxPartitions { get; set; }
        public bool IsReadOnly { get; set; }
        public bool IsSystemDisk { get; set; }
        public bool GptCrcValid { get; set; }
        public bool CanRawRead { get; set; }

        public bool IsDynamicDisk { get; set; }
        public bool IsStorageSpacesDisk { get; set; }
        public bool IsRaidDisk { get; set; }
        public string VolumeManagerLockReason { get; set; }
        public bool IsVolumeManagerLocked
        {
            get { return IsDynamicDisk || IsStorageSpacesDisk || IsRaidDisk || !string.IsNullOrEmpty(VolumeManagerLockReason); }
        }

        public List<PartitionEntry> Partitions { get; set; }

        public DiskFingerprint GetFingerprint()
        {
            return DiskFingerprint.FromDisk(this);
        }

        public string DisplayName
        {
            get
            {
                string kind = IsVirtualImage ? "[Virtual Disk]" : string.Format("Disk {0}", DiskNumber);
                return string.Format("{0} — {1} ({2})", kind, Model, ByteFormatter.FormatBytes(TotalSizeBytes));
            }
        }

        public override string ToString()
        {
            return DisplayName;
        }

        /// <summary>
        /// Computes the dynamic GPT entry array footprint in logical sectors (`ceil(numEntries * entrySize / sectorSize)`).
        /// On 512B drives with 128x128B entries this is 32 sectors; on 4Kn (4096B) drives this is 4 sectors.
        /// </summary>
        public int GetGptEntryArraySectors()
        {
            int sec = LogicalSectorSize > 0 ? LogicalSectorSize : 512;
            int count = GptEntryCount > 0 ? GptEntryCount : 128;
            int size = GptEntrySize > 0 ? GptEntrySize : 128;
            long bytes = (long)count * size;
            return (int)((bytes + sec - 1) / sec);
        }

        public long UsableFirstOffset
        {
            get
            {
                int sec = LogicalSectorSize > 0 ? LogicalSectorSize : 512;
                if (PartitionStyle == PartitionTableStyle.GPT)
                {
                    if (GptFirstUsableLba > 0)
                        return GptFirstUsableLba * sec;
                    long minGptSectors = 2L + GetGptEntryArraySectors();
                    return minGptSectors * sec;
                }
                if (PartitionStyle == PartitionTableStyle.MBR)
                    return sec;
                return sec;
            }
        }

        public long UsableLastOffset
        {
            get
            {
                int sec = LogicalSectorSize > 0 ? LogicalSectorSize : 512;
                if (PartitionStyle == PartitionTableStyle.GPT)
                {
                    if (GptLastUsableLba > 0 && (GptLastUsableLba + 1L) * sec <= TotalSizeBytes)
                        return (GptLastUsableLba + 1L) * sec;
                    long totalSectors = TotalSizeBytes / sec;
                    long backupSectors = 1L + GetGptEntryArraySectors();
                    return Math.Max(0, (totalSectors - backupSectors) * sec);
                }
                if (PartitionStyle == PartitionTableStyle.MBR)
                {
                    long maxMbrBytes = (long)uint.MaxValue * sec;
                    return Math.Min(TotalSizeBytes, maxMbrBytes);
                }
                return TotalSizeBytes;
            }
        }

        /// <summary>
        /// Computes the complete contiguous visual disk map by interleaving allocated primary/logical partitions
        /// with synthetic <see cref="FileSystemType.Unallocated"/> gap entries between dynamic usable boundaries.
        /// Accounts for the mandatory 1 MiB EBR gap preceding logical partitions on MBR disks.
        /// </summary>
        public List<PartitionEntry> GetFullLayoutWithUnallocated()
        {
            var result = new List<PartitionEntry>();
            int sec = LogicalSectorSize > 0 ? LogicalSectorSize : 512;
            long startBoundary = PartitionStyle == PartitionTableStyle.GPT
                ? UsableFirstOffset
                : (PartitionStyle == PartitionTableStyle.MBR ? (long)sec : 0L);

            long endBoundary = PartitionStyle == PartitionTableStyle.GPT
                ? Math.Max(startBoundary, UsableLastOffset)
                : UsableLastOffset;

            var sorted = Partitions
                .Where(p => !p.IsUnallocated && !p.IsExtendedContainer && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .ToList();

            long cursor = startBoundary;
            int idx = 0;

            foreach (var p in sorted)
            {
                // Logical partitions reserve an EBR metadata region immediately preceding StartingOffset
                long effectiveOccupiedStart = p.StartingOffset;
                if (PartitionStyle == PartitionTableStyle.MBR && p.IsLogical && p.EbrHeaderOffset > 0 && p.EbrHeaderOffset < p.StartingOffset)
                {
                    effectiveOccupiedStart = Math.Max(cursor, p.EbrHeaderOffset);
                }

                if (effectiveOccupiedStart > cursor)
                {
                    long gap = effectiveOccupiedStart - cursor;
                    if (gap >= 1048576L)
                    {
                        result.Add(new PartitionEntry
                        {
                            Index = idx++,
                            PartitionNumber = 0,
                            DiskNumber = DiskNumber,
                            StartingOffset = cursor,
                            PartitionLength = gap,
                            LogicalSectorSize = LogicalSectorSize,
                            PhysicalSectorSize = PhysicalSectorSize,
                            FileSystem = FileSystemType.Unallocated,
                            Label = "Unallocated"
                        });
                    }
                }

                var copy = p.Clone();
                copy.Index = idx++;
                copy.DiskNumber = DiskNumber;
                copy.LogicalSectorSize = LogicalSectorSize;
                copy.PhysicalSectorSize = PhysicalSectorSize;
                copy.EnsureInstanceId(MbrSignature);
                result.Add(copy);

                if (p.EndOffset > cursor)
                    cursor = p.EndOffset;
            }

            if (endBoundary > cursor)
            {
                long trailingGap = endBoundary - cursor;
                if (trailingGap >= 1048576L || result.Count == 0)
                {
                    result.Add(new PartitionEntry
                    {
                        Index = idx++,
                        PartitionNumber = 0,
                        DiskNumber = DiskNumber,
                        StartingOffset = cursor,
                        PartitionLength = Math.Max(0, trailingGap),
                        LogicalSectorSize = LogicalSectorSize,
                        PhysicalSectorSize = PhysicalSectorSize,
                        FileSystem = FileSystemType.Unallocated,
                        Label = "Unallocated"
                    });
                }
            }

            return result;
        }

        public DiskInfo Clone()
        {
            var copy = (DiskInfo)MemberwiseClone();
            if (FixedVhdFooterBytes != null)
                copy.FixedVhdFooterBytes = (byte[])FixedVhdFooterBytes.Clone();
            copy.Partitions = Partitions.Select(p => p.Clone()).ToList();
            return copy;
        }
    }

    /// <summary>
    /// Immutable-intent action payload stored in the pending queue until the user clicks Apply.
    /// Bound to <see cref="DiskFingerprint"/> and <see cref="TargetPartitionInstanceId"/> for zero-fuzzy targeting.
    /// </summary>
    public class PendingOperation
    {
        public PendingOperation()
        {
            Id = Guid.NewGuid();
            TargetPartitionInstanceId = Guid.Empty;
            SourcePartitionInstanceId = Guid.Empty;
            TargetDiskPath = string.Empty;
            Summary = string.Empty;
            DetailDescription = string.Empty;
            DiskPartScript = string.Empty;
            RiskLevel = "Medium";
            NewLabel = string.Empty;
            NewPartitionName = string.Empty;
            NewGptTypeGuid = Guid.Empty;
            SourceDiskPath = string.Empty;
            BackupFilePath = string.Empty;
            RandomizeCloneUuid = true;
        }

        public Guid Id { get; set; }
        public OperationType Type { get; set; }
        public int TargetDiskNumber { get; set; }
        public string TargetDiskPath { get; set; }
        public DiskFingerprint TargetFingerprint { get; set; }
        public Guid TargetPartitionInstanceId { get; set; }

        public string Summary { get; set; }
        public string DetailDescription { get; set; }
        public string DiskPartScript { get; set; }
        public string RiskLevel { get; set; }

        public int TargetPartitionNumber { get; set; }
        public long StartOffset { get; set; }
        public long Length { get; set; }
        public long OriginalStartOffset { get; set; }
        public long OriginalLength { get; set; }

        public PartitionTableStyle NewTableStyle { get; set; }
        public FileSystemType NewFileSystem { get; set; }
        public string NewLabel { get; set; }
        public string NewPartitionName { get; set; }
        public Guid NewGptTypeGuid { get; set; }
        public ulong NewGptAttributes { get; set; }
        public byte NewMbrType { get; set; }
        public bool NewMbrBoot { get; set; }
        public bool CreateAsLogical { get; set; }
        public WipePattern WipePattern { get; set; }
        public bool CheckRepairErrors { get; set; }
        public bool RandomizeCloneUuid { get; set; }
        public bool CoalescedSkipDataMove { get; set; }

        public string SourceDiskPath { get; set; }
        public int SourceDiskNumber { get; set; }
        public DiskFingerprint SourceFingerprint { get; set; }
        public Guid SourcePartitionInstanceId { get; set; }
        public long SourceStartOffset { get; set; }
        public long SourceLength { get; set; }
        public string BackupFilePath { get; set; }

        public Func<bool> ExecuteCallback { get; set; }
    }

    /// <summary>
    /// Byte formatting and boundary alignment helpers (KiB/MiB/GiB and floor/ceil alignment).
    /// </summary>
    public static class ByteFormatter
    {
        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "0 B";
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB" };
            double val = bytes;
            int u = 0;
            while (val >= 1024.0 && u < units.Length - 1)
            {
                val /= 1024.0;
                u++;
            }
            if (u == 0) return string.Format("{0} B", bytes);
            return string.Format("{0:0.##} {1}", val, units[u]);
        }

        public static string FormatMiB(long bytes)
        {
            return string.Format("{0:N2} MiB", bytes / 1048576.0);
        }

        public static long AlignDown(long value, long alignment)
        {
            if (alignment <= 1) return value;
            return (value / alignment) * alignment;
        }

        public static long AlignUp(long value, long alignment)
        {
            if (alignment <= 1) return value;
            long rem = value % alignment;
            return rem == 0 ? value : value + (alignment - rem);
        }
    }
}
