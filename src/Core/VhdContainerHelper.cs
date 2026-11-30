using System;
using System.IO;
using System.Text;
using WinParted.Models;

namespace WinParted.Core
{
    /// <summary>
    /// Microsoft VHD / VHDX container format detector and Fixed VHD footer ("conectix") manager.
    /// Prevents Backup GPT headers from overwriting Fixed VHD footers and blocks raw sector I/O
    /// on sparse/block-mapped Dynamic VHD, Differencing VHD, and VHDX containers.
    /// </summary>
    public static class VhdContainerHelper
    {
        public const int VHD_FOOTER_SIZE = 512;
        private const string VHD_COOKIE = "conectix";
        private const string VHDX_SIGNATURE = "vhdxfile";
        private static readonly DateTime VhdEpochUtc = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Inspects a disk image file to classify it as Raw (.img), Fixed VHD, Dynamic/Differencing VHD, or VHDX,
        /// returning the usable raw sector payload length (excluding the trailing 512-byte Fixed VHD footer).
        /// </summary>
        public static void InspectDiskImageFile(
            string filePath,
            out VhdContainerFormat format,
            out long usablePayloadBytes,
            out byte[] fixedFooter512,
            out string diagnostic)
        {
            format = VhdContainerFormat.RawImg;
            usablePayloadBytes = 0;
            fixedFooter512 = null;
            diagnostic = string.Empty;

            var fi = new FileInfo(filePath);
            if (!fi.Exists)
                throw new FileNotFoundException("Virtual disk image file not found.", filePath);

            long fileLen = fi.Length;
            usablePayloadBytes = fileLen;
            if (fileLen < 512)
                return;

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                byte[] head = new byte[512];
                int headRead = ReadExact(fs, 0, head, 512);
                if (headRead >= 8 && MatchesAscii(head, 0, VHDX_SIGNATURE))
                {
                    format = VhdContainerFormat.Vhdx;
                    diagnostic = "VHDX log-structured virtual disk detected ('vhdxfile' header). Direct raw file sector access is blocked because VHDX uses non-linear BAT block mapping; attach via Windows Loopback VHD (virtdisk.dll) as Administrator.";
                    return;
                }

                if (headRead == 512 && MatchesAscii(head, 0, VHD_COOKIE))
                {
                    uint headDiskType = ReadBE32(head, 60);
                    if (headDiskType == 3u)
                    {
                        format = VhdContainerFormat.DynamicVhd;
                        diagnostic = "Dynamic VHD detected ('conectix' header at offset 0, DiskType=3). Direct raw file sector access is blocked because Dynamic VHDs use Block Allocation Tables (BAT); attach via Windows Loopback VHD (virtdisk.dll) as Administrator.";
                        return;
                    }
                    if (headDiskType == 4u)
                    {
                        format = VhdContainerFormat.DifferencingVhd;
                        diagnostic = "Differencing VHD detected ('conectix' header at offset 0, DiskType=4). Direct raw file sector access is blocked; attach via Windows Loopback VHD (virtdisk.dll) as Administrator.";
                        return;
                    }
                }

                // Check trailing 512 bytes (or 511-byte legacy Virtual PC footer) for Fixed VHD footer
                if (fileLen >= 4096 + VHD_FOOTER_SIZE)
                {
                    byte[] tail = new byte[VHD_FOOTER_SIZE];
                    int tailRead = ReadExact(fs, fileLen - VHD_FOOTER_SIZE, tail, VHD_FOOTER_SIZE);
                    if (tailRead == VHD_FOOTER_SIZE && MatchesAscii(tail, 0, VHD_COOKIE))
                    {
                        uint diskType = ReadBE32(tail, 60);
                        ulong dataOffset = ReadBE64(tail, 16);
                        if (diskType == 2u && dataOffset == 0xFFFFFFFFFFFFFFFFUL)
                        {
                            bool chkOk = VerifyVhdFooterChecksum(tail);
                            format = VhdContainerFormat.FixedVhd;
                            usablePayloadBytes = fileLen - VHD_FOOTER_SIZE;
                            fixedFooter512 = tail;
                            diagnostic = chkOk
                                ? "Fixed VHD detected (512-byte 'conectix' footer excluded from usable LBA range; checksum valid)."
                                : "Fixed VHD detected (512-byte 'conectix' footer excluded from usable LBA range; warning: footer checksum mismatch).";
                            return;
                        }
                        if (diskType == 3u || diskType == 4u)
                        {
                            format = diskType == 3u ? VhdContainerFormat.DynamicVhd : VhdContainerFormat.DifferencingVhd;
                            diagnostic = "Non-fixed VHD footer detected (DiskType=" + diskType + "). Attach via Windows Loopback VHD (virtdisk.dll) as Administrator.";
                            return;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Verifies the big-endian ones'-complement checksum of a 512-byte Microsoft VHD footer.
        /// </summary>
        public static bool VerifyVhdFooterChecksum(byte[] footer512)
        {
            if (footer512 == null || footer512.Length < VHD_FOOTER_SIZE || !MatchesAscii(footer512, 0, VHD_COOKIE))
                return false;

            uint stored = ReadBE32(footer512, 64);
            uint computed = ComputeVhdFooterChecksum(footer512);
            return stored == computed;
        }

        /// <summary>
        /// Computes the Microsoft VHD specification ones'-complement checksum over bytes 0..511 (skipping 64..67).
        /// </summary>
        public static uint ComputeVhdFooterChecksum(byte[] footer512)
        {
            uint sum = 0;
            for (int i = 0; i < VHD_FOOTER_SIZE; i++)
            {
                if (i >= 64 && i < 68) continue;
                sum += footer512[i];
            }
            return ~sum;
        }

        /// <summary>
        /// Builds a spec-compliant 512-byte Microsoft Fixed VHD footer (`DiskType = 2`, `DataOffset = 0xFFFFFFFFFFFFFFFF`).
        /// </summary>
        public static byte[] BuildFixedVhdFooter(long payloadSizeBytes, Guid uniqueId)
        {
            if (payloadSizeBytes < 512 || (payloadSizeBytes % 512) != 0)
                throw new ArgumentException("Fixed VHD payload size must be a positive multiple of 512 bytes.");

            byte[] footer = new byte[VHD_FOOTER_SIZE];
            Encoding.ASCII.GetBytes(VHD_COOKIE).CopyTo(footer, 0);
            WriteBE32(footer, 8, 0x00000002u);                  // Features: Reserved (must be 0x2)
            WriteBE32(footer, 12, 0x00010000u);                 // FileFormatVersion: 1.0
            WriteBE64(footer, 16, 0xFFFFFFFFFFFFFFFFUL);        // DataOffset: Fixed disk

            uint secs = 0;
            DateTime now = DateTime.UtcNow;
            if (now > VhdEpochUtc)
                secs = (uint)Math.Min((double)uint.MaxValue, (now - VhdEpochUtc).TotalSeconds);
            WriteBE32(footer, 24, secs);

            Encoding.ASCII.GetBytes("winp").CopyTo(footer, 28); // CreatorApplication
            WriteBE32(footer, 32, 0x00020000u);                 // CreatorVersion 2.0
            Encoding.ASCII.GetBytes("Wi2k").CopyTo(footer, 36); // CreatorHostOS (Windows)

            WriteBE64(footer, 40, (ulong)payloadSizeBytes);     // OriginalSize
            WriteBE64(footer, 48, (ulong)payloadSizeBytes);     // CurrentSize

            ushort cylinders;
            byte heads;
            byte sectorsPerTrack;
            ComputeVhdChsGeometry(payloadSizeBytes, out cylinders, out heads, out sectorsPerTrack);
            WriteBE16(footer, 56, cylinders);
            footer[58] = heads;
            footer[59] = sectorsPerTrack;

            WriteBE32(footer, 60, 2u);                          // DiskType = 2 (Fixed hard disk)

            Guid id = uniqueId == Guid.Empty ? Guid.NewGuid() : uniqueId;
            id.ToByteArray().CopyTo(footer, 68);
            footer[84] = 0;                                     // SavedState = 0

            uint chk = ComputeVhdFooterChecksum(footer);
            WriteBE32(footer, 64, chk);
            return footer;
        }

        /// <summary>
        /// Re-stamps `CurrentSize`, CHS geometry, and checksum on an existing Fixed VHD footer buffer
        /// and ensures it remains written at `payloadSizeBytes` (EOF - 512).
        /// </summary>
        public static void EnsureFixedVhdFooterPreserved(FileStream fs, long payloadSizeBytes, byte[] existingFooter)
        {
            if (fs == null || payloadSizeBytes <= 0) return;
            byte[] footer = (existingFooter != null && existingFooter.Length == VHD_FOOTER_SIZE && MatchesAscii(existingFooter, 0, VHD_COOKIE))
                ? (byte[])existingFooter.Clone()
                : BuildFixedVhdFooter(payloadSizeBytes, Guid.NewGuid());

            WriteBE64(footer, 48, (ulong)payloadSizeBytes);
            ushort cyl;
            byte heads;
            byte spt;
            ComputeVhdChsGeometry(payloadSizeBytes, out cyl, out heads, out spt);
            WriteBE16(footer, 56, cyl);
            footer[58] = heads;
            footer[59] = spt;
            WriteBE32(footer, 64, 0u);
            WriteBE32(footer, 64, ComputeVhdFooterChecksum(footer));

            if (fs.Length != payloadSizeBytes + VHD_FOOTER_SIZE)
                fs.SetLength(payloadSizeBytes + VHD_FOOTER_SIZE);
            fs.Seek(payloadSizeBytes, SeekOrigin.Begin);
            fs.Write(footer, 0, VHD_FOOTER_SIZE);
        }

        /// <summary>
        /// Convenience overload that re-stamps and preserves the trailing 512-byte Fixed VHD footer on a file-backed <see cref="DiskInfo"/>.
        /// </summary>
        public static void EnsureFixedVhdFooterPreserved(DiskInfo disk)
        {
            if (disk == null || !disk.IsVirtualImage || disk.VhdFormat != VhdContainerFormat.FixedVhd || string.IsNullOrEmpty(disk.BackingFilePath))
                return;

            using (var fs = new FileStream(disk.BackingFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                EnsureFixedVhdFooterPreserved(fs, disk.TotalSizeBytes, disk.FixedVhdFooterBytes);
                WinParted.Interop.Win32DiskInterop.FlushFileStreamToDisk(fs);
            }
        }

        /// <summary>
        /// Creates a new Fixed `.vhd` file with `payloadSizeBytes` of zeroed disk space followed by a valid 512B VHD footer.
        /// </summary>
        public static byte[] CreateBlankFixedVhdFile(string filePath, long payloadSizeBytes, Guid uniqueId = default(Guid))
        {
            long alignedPayload = ByteFormatter.AlignUp(Math.Max(4L * 1048576L, payloadSizeBytes), 512L);
            byte[] footer = BuildFixedVhdFooter(alignedPayload, uniqueId);
            if (File.Exists(filePath))
                File.Delete(filePath);

            using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                fs.SetLength(alignedPayload + VHD_FOOTER_SIZE);
                fs.Seek(alignedPayload, SeekOrigin.Begin);
                fs.Write(footer, 0, VHD_FOOTER_SIZE);
                WinParted.Interop.Win32DiskInterop.FlushFileStreamToDisk(fs);
            }
            return footer;
        }

        /// <summary>
        /// Official Microsoft VHD Specification Appendix "CHS Calculation" algorithm.
        /// </summary>
        private static void ComputeVhdChsGeometry(long totalBytes, out ushort cylinders, out byte heads, out byte sectorsPerTrack)
        {
            heads = 16;
            long totalSectors = totalBytes / 512L;
            if (totalSectors > 65535L * 16L * 255L)
                totalSectors = 65535L * 16L * 255L;

            long cylinderTimesHeads;
            if (totalSectors >= 65535L * 16L * 63L)
            {
                sectorsPerTrack = 255;
                heads = 16;
                cylinderTimesHeads = totalSectors / sectorsPerTrack;
            }
            else
            {
                sectorsPerTrack = 17;
                cylinderTimesHeads = totalSectors / sectorsPerTrack;
                long calcHeads = (cylinderTimesHeads + 1023L) / 1024L;
                if (calcHeads < 4L) calcHeads = 4L;
                if (cylinderTimesHeads >= (calcHeads * 1024L) || calcHeads > 16L)
                {
                    sectorsPerTrack = 31;
                    heads = 16;
                    cylinderTimesHeads = totalSectors / sectorsPerTrack;
                }
                if (cylinderTimesHeads >= ((long)headsSafe(calcHeads) * 1024L))
                {
                    sectorsPerTrack = 63;
                    heads = 16;
                    cylinderTimesHeads = totalSectors / sectorsPerTrack;
                }
                else if (sectorsPerTrack == 17)
                {
                    heads = (byte)calcHeads;
                }
            }

            long cyl = cylinderTimesHeads / Math.Max(1, (int)heads);
            if (cyl < 1L) cyl = 1L;
            if (cyl > 65535L) cyl = 65535L;
            cylinders = (ushort)cyl;
        }

        private static int headsSafe(long h)
        {
            if (h < 4L) return 4;
            if (h > 16L) return 16;
            return (int)h;
        }

        private static int ReadExact(FileStream fs, long offset, byte[] buf, int count)
        {
            if (offset < 0 || offset >= fs.Length) return 0;
            fs.Seek(offset, SeekOrigin.Begin);
            int total = 0;
            int max = (int)Math.Min((long)count, fs.Length - offset);
            while (total < max)
            {
                int n = fs.Read(buf, total, max - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static bool MatchesAscii(byte[] buf, int off, string ascii)
        {
            if (buf == null || off < 0 || off + ascii.Length > buf.Length) return false;
            for (int i = 0; i < ascii.Length; i++)
            {
                if (buf[off + i] != (byte)ascii[i]) return false;
            }
            return true;
        }

        private static ushort ReadBE16(byte[] b, int o)
        {
            return (ushort)((b[o] << 8) | b[o + 1]);
        }

        private static uint ReadBE32(byte[] b, int o)
        {
            return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        }

        private static ulong ReadBE64(byte[] b, int o)
        {
            return ((ulong)ReadBE32(b, o) << 32) | ReadBE32(b, o + 4);
        }

        private static void WriteBE16(byte[] b, int o, ushort v)
        {
            b[o] = (byte)(v >> 8);
            b[o + 1] = (byte)(v & 0xFF);
        }

        private static void WriteBE32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24);
            b[o + 1] = (byte)((v >> 16) & 0xFF);
            b[o + 2] = (byte)((v >> 8) & 0xFF);
            b[o + 3] = (byte)(v & 0xFF);
        }

        private static void WriteBE64(byte[] b, int o, ulong v)
        {
            WriteBE32(b, o, (uint)(v >> 32));
            WriteBE32(b, o + 4, (uint)(v & 0xFFFFFFFFUL));
        }
    }
}
