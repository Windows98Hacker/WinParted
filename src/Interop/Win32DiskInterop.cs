using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using WinParted.Core;
using WinParted.Models;

namespace WinParted.Interop
{
    /// <summary>
    /// Low-level Win32 P/Invoke layer for enumerating physical drives, querying kernel/BCD OS protection,
    /// locking/dismounting Windows volumes with Restart Manager diagnostics, staging anti-automount flags,
    /// committing changed-only drive layouts, and attaching VHD/VHDX loopback disks via virtdisk.dll.
    /// </summary>
    public static class Win32DiskInterop
    {
        // CreateFile access, sharing, and unbuffered/write-through flags
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint FILE_SHARE_DELETE = 0x00000004;
        public const uint CREATE_NEW = 1;
        public const uint CREATE_ALWAYS = 2;
        public const uint OPEN_EXISTING = 3;
        public const uint OPEN_ALWAYS = 4;
        public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
        public const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        public const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;

        // Win32 Disk/Volume/Storage IOCTL and FSCTL control codes
        public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
        public const uint IOCTL_DISK_GET_DRIVE_LAYOUT_EX = 0x00070050;
        public const uint IOCTL_DISK_SET_DRIVE_LAYOUT_EX = 0x0007C054;
        public const uint IOCTL_DISK_GET_PARTITION_INFO_EX = 0x00070048;
        public const uint IOCTL_DISK_SET_DISK_ATTRIBUTES = 0x0007C0F4;
        public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
        public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        public const uint IOCTL_VOLUME_ONLINE = 0x0056C008;
        public const uint IOCTL_VOLUME_OFFLINE = 0x0056C00C;
        public const uint IOCTL_VOLSNAP_QUERY_NAMES_OF_SNAPSHOTS = 0x0053C008;
        public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        public const uint FSCTL_LOCK_VOLUME = 0x00090018;
        public const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
        public const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
        public const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;

        public const ulong GPT_BASIC_DATA_ATTRIBUTE_READ_ONLY = 1UL << 60;
        public const ulong GPT_BASIC_DATA_ATTRIBUTE_SHADOW_COPY = 1UL << 61;
        public const ulong GPT_BASIC_DATA_ATTRIBUTE_HIDDEN = 1UL << 62;
        public const ulong GPT_BASIC_DATA_ATTRIBUTE_NO_DRIVE_LETTER = 1UL << 63;

        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(
            SafeFileHandle hFile,
            byte[] lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(
            SafeFileHandle hFile,
            byte[] lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(
            SafeFileHandle hFile,
            long liDistanceToMove,
            out long lpNewFilePointer,
            uint dwMoveMethod);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetEndOfFile(SafeFileHandle hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FlushFileBuffers(SafeFileHandle hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process(IntPtr hProcess, out bool wow64Process);

        public static bool IsWindowsVistaOrNewer
        {
            get
            {
                return Environment.OSVersion.Platform == PlatformID.Win32NT &&
                       Environment.OSVersion.Version.Major >= 6;
            }
        }

        public static bool IsWindows7OrNewer
        {
            get
            {
                if (Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
                Version v = Environment.OSVersion.Version;
                return v.Major > 6 || (v.Major == 6 && v.Minor >= 1);
            }
        }

        public static bool Is64BitOperatingSystem
        {
            get
            {
                if (IntPtr.Size == 8) return true;
                try
                {
                    bool isWow64;
                    if (IsWow64Process(Process.GetCurrentProcess().Handle, out isWow64))
                        return isWow64;
                }
                catch
                {
                }
                return false;
            }
        }

        /// <summary>
        /// .NET 3.5 / Windows XP-compatible equivalent of <c>FileStream.Flush(true)</c>:
        /// flushes managed buffers and issues a Win32 <c>FlushFileBuffers</c> barrier to disk.
        /// </summary>
        public static void FlushFileStreamToDisk(FileStream fs)
        {
            if (fs == null) return;
            fs.Flush();
            SafeFileHandle h = fs.SafeFileHandle;
            if (h != null && !h.IsInvalid && !h.IsClosed)
                FlushFileBuffers(h);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindFirstVolume(StringBuilder lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool FindNextVolume(IntPtr hFindVolume, StringBuilder lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetVolumePathNamesForVolumeName(
            string lpszVolumeName,
            char[] lpszVolumePathNames,
            uint cchBufferLength,
            out uint lpcchReturnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetVolumeNameForVolumeMountPoint(
            string lpszVolumeMountPoint,
            StringBuilder lpszVolumeName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetVolumeInformation(
            string lpRootPathName,
            StringBuilder lpVolumeNameBuffer,
            int nVolumeNameSize,
            out uint lpVolumeSerialNumber,
            out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            StringBuilder lpFileSystemNameBuffer,
            int nFileSystemNameSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetDiskFreeSpaceEx(
            string lpDirectoryName,
            out ulong lpFreeBytesAvailable,
            out ulong lpTotalNumberOfBytes,
            out ulong lpTotalNumberOfFreeBytes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetVolumeMountPoint(string lpszVolumeMountPoint, string lpszVolumeName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool DeleteVolumeMountPoint(string lpszVolumeMountPoint);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetVolumeLabel(string lpRootPathName, string lpVolumeName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetDriveType(string lpRootPathName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetLogicalDrives();

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(
            int SystemInformationClass,
            IntPtr SystemInformation,
            uint SystemInformationLength,
            out uint ReturnLength);

        // Restart Manager (rstrtmgr.dll) P/Invoke for reporting exact locking PIDs/processes
        private const int CCH_RM_MAX_APP_NAME = 255;
        private const int CCH_RM_MAX_SVC_NAME = 63;
        private const int ERROR_MORE_DATA = 234;

        [StructLayout(LayoutKind.Sequential)]
        private struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
            public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
            public string strServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(
            uint dwSessionHandle,
            uint nFiles,
            string[] rgsFilenames,
            uint nApplications,
            IntPtr rgApplications,
            uint nServices,
            string[] rgsServiceNames);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmGetList(
            uint dwSessionHandle,
            out uint pnProcInfoNeeded,
            ref uint pnProcInfo,
            [In, Out] RM_PROCESS_INFO[] rgAffectedApps,
            ref uint lpdwRebootReasons);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint dwSessionHandle);

        // FMIFS FormatEx P/Invoke
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate bool FmifsCallback(uint command, uint subAction, IntPtr actionInfo);

        [StructLayout(LayoutKind.Sequential)]
        private struct FmifsTextOutput
        {
            public uint Lines;
            public IntPtr Output;
        }

        [DllImport("fmifs.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.StdCall)]
        private static extern void FormatEx(
            [MarshalAs(UnmanagedType.LPWStr)] string driveRoot,
            uint mediaFlag,
            [MarshalAs(UnmanagedType.LPWStr)] string format,
            [MarshalAs(UnmanagedType.LPWStr)] string label,
            [MarshalAs(UnmanagedType.Bool)] bool quickFormat,
            uint clusterSize,
            FmifsCallback callback);

        // VirtDisk (virtdisk.dll) P/Invoke for VHD / VHDX OS loopback attach & detach
        private static readonly Guid VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT = new Guid("EC984AEC-A0F9-47e9-901F-71415A66345B");
        private const uint VIRTUAL_STORAGE_TYPE_DEVICE_UNKNOWN = 0;
        private const uint VIRTUAL_STORAGE_TYPE_DEVICE_VHD = 2;
        private const uint VIRTUAL_STORAGE_TYPE_DEVICE_VHDX = 3;

        private const uint VIRTUAL_DISK_ACCESS_ATTACH_RO = 0x00010000;
        private const uint VIRTUAL_DISK_ACCESS_ATTACH_RW = 0x00020000;
        private const uint VIRTUAL_DISK_ACCESS_DETACH = 0x00040000;
        private const uint VIRTUAL_DISK_ACCESS_GET_INFO = 0x00080000;
        private const uint VIRTUAL_DISK_ACCESS_ALL = 0x003f0000;

        private const uint ATTACH_VIRTUAL_DISK_FLAG_NONE = 0x00000000;
        private const uint ATTACH_VIRTUAL_DISK_FLAG_READ_ONLY = 0x00000001;
        private const uint ATTACH_VIRTUAL_DISK_FLAG_NO_DRIVE_LETTER = 0x00000002;
        private const uint ATTACH_VIRTUAL_DISK_FLAG_PERMANENT_LIFETIME = 0x00000004;

        [StructLayout(LayoutKind.Sequential)]
        private struct VIRTUAL_STORAGE_TYPE
        {
            public uint DeviceId;
            public Guid VendorId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OPEN_VIRTUAL_DISK_PARAMETERS_V1
        {
            public int Version;
            public uint RWDepth;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ATTACH_VIRTUAL_DISK_PARAMETERS_V1
        {
            public int Version;
            public uint Reserved;
        }

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        private static extern uint OpenVirtualDisk(
            ref VIRTUAL_STORAGE_TYPE VirtualStorageType,
            string Path,
            uint VirtualDiskAccessMask,
            uint Flags,
            ref OPEN_VIRTUAL_DISK_PARAMETERS_V1 Parameters,
            out SafeFileHandle Handle);

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        private static extern uint AttachVirtualDisk(
            SafeFileHandle VirtualDiskHandle,
            IntPtr SecurityDescriptor,
            uint Flags,
            uint ProviderSpecificFlags,
            ref ATTACH_VIRTUAL_DISK_PARAMETERS_V1 Parameters,
            IntPtr Overlapped);

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        private static extern uint DetachVirtualDisk(
            SafeFileHandle VirtualDiskHandle,
            uint Flags,
            uint ProviderSpecificFlags);

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetVirtualDiskPhysicalPath(
            SafeFileHandle VirtualDiskHandle,
            ref uint DiskPathSizeInBytes,
            StringBuilder DiskPath);

        public static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public static string GetArchitectureBadge()
        {
            string proc = IntPtr.Size == 8 ? "64-bit x64" : "32-bit x86";
            string os = Is64BitOperatingSystem ? "Win64" : "Win32";
            string priv = IsAdministrator() ? "Admin" : "Standard User";
            return string.Format("{0} ({1}) | {2}", proc, os, priv);
        }

        public static bool RelaunchAsAdministrator(string extraArgs = "")
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = extraArgs,
                    UseShellExecute = true,
                    Verb = "runas"
                };
                Process.Start(psi);
                return true;
            }
            catch (Win32Exception)
            {
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static List<string> QueryLockingProcessesForVolume(string driveOrMountPath)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(driveOrMountPath) || !IsWindowsVistaOrNewer)
                return results;

            string resource = driveOrMountPath.Trim();
            if (resource.Length == 2 && resource[1] == ':')
                resource = resource + "\\";

            try
            {
                QueryLockingProcessesRestartManager(resource, results);
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
            catch
            {
            }

            return results;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void QueryLockingProcessesRestartManager(string resource, List<string> results)
        {
            uint sessionHandle;
            StringBuilder sessionKey = new StringBuilder(64);
            if (RmStartSession(out sessionHandle, 0, sessionKey) != 0)
                return;

            try
            {
                string[] resources = new string[] { resource };
                if (RmRegisterResources(sessionHandle, 1u, resources, 0u, IntPtr.Zero, 0u, null) != 0)
                    return;

                uint procInfoNeeded = 0;
                uint procInfoCount = 0;
                uint rebootReasons = 0;
                int rc = RmGetList(sessionHandle, out procInfoNeeded, ref procInfoCount, null, ref rebootReasons);
                if (rc == ERROR_MORE_DATA && procInfoNeeded > 0)
                {
                    procInfoCount = procInfoNeeded + 8;
                    RM_PROCESS_INFO[] infos = new RM_PROCESS_INFO[procInfoCount];
                    rc = RmGetList(sessionHandle, out procInfoNeeded, ref procInfoCount, infos, ref rebootReasons);
                    if (rc == 0)
                    {
                        for (int i = 0; i < procInfoCount; i++)
                        {
                            string name = !string.IsNullOrEmpty(infos[i].strAppName)
                                ? infos[i].strAppName.Trim()
                                : (!string.IsNullOrEmpty(infos[i].strServiceShortName) ? infos[i].strServiceShortName.Trim() : "Process");
                            string item = string.Format("{0} (PID {1})", name, infos[i].Process.dwProcessId);
                            if (!results.Contains(item))
                                results.Add(item);
                        }
                    }
                }
            }
            finally
            {
                RmEndSession(sessionHandle);
            }
        }

        public static bool TryGetDiskExtentForPath(string fileOrDirPath, out int diskNumber, out long partitionStartOffset)
        {
            diskNumber = -1;
            partitionStartOffset = -1;
            if (string.IsNullOrEmpty(fileOrDirPath))
                return false;

            try
            {
                string full = Path.GetFullPath(fileOrDirPath);
                string root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root))
                    return false;

                StringBuilder volNameSb = new StringBuilder(260);
                string openTarget = null;
                if (GetVolumeNameForVolumeMountPoint(root.TrimEnd('\\') + "\\", volNameSb, (uint)volNameSb.Capacity))
                    openTarget = volNameSb.ToString().TrimEnd('\\');
                else if (root.Length >= 2 && root[1] == ':')
                    openTarget = @"\\.\" + root.Substring(0, 2);

                if (string.IsNullOrEmpty(openTarget))
                    return false;

                using (SafeFileHandle hVol = CreateFile(openTarget, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (hVol.IsInvalid)
                        return false;

                    byte[] extBuf = new byte[256];
                    uint ret;
                    if (!DeviceIoControl(hVol, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, extBuf, (uint)extBuf.Length, out ret, IntPtr.Zero) || ret < 32)
                        return false;

                    if (BitConverter.ToInt32(extBuf, 0) <= 0)
                        return false;

                    diskNumber = BitConverter.ToInt32(extBuf, 8);
                    partitionStartOffset = BitConverter.ToInt64(extBuf, 16);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private class VolumeMapping
        {
            public int DiskNumber;
            public long StartOffset;
            public long ExtentLength;
            public int ExtentCount = 1;
            public string VolumeGuidPath = string.Empty;
            public string DriveLetter = string.Empty;
            public string Label = string.Empty;
            public string FileSystemName = string.Empty;
            public long? TotalBytes;
            public long? FreeBytes;
            public uint VolumeSerial;
            public int VssSnapshotCount;
        }

        private sealed class ProtectedExtentRecord
        {
            public int DiskNumber;
            public long StartOffset;
            public string Reason;
        }

        /// <summary>
        /// Enumerates attached physical drives (`\\.\PhysicalDrive0..31` and Windows volume extents), queries hardware
        /// geometry/alignment/partition layouts via IOCTLs, inspects raw superblocks and EBR chains when readable,
        /// queries NT kernel pagefiles / BCD / CrashDump / VSS shadow copies / BitLocker / LDM / Storage Spaces,
        /// and stamps deterministic <see cref="PartitionEntry.PartitionInstanceId"/> tokens.
        /// </summary>
        public static List<DiskInfo> EnumeratePhysicalDisks()
        {
            var disksByNumber = new Dictionary<int, DiskInfo>();
            var volumeMappings = DiscoverVolumeMappings();
            var osProtectedExtents = QueryKernelAndBootProtectedExtents(volumeMappings);

            for (int i = 0; i < 32; i++)
            {
                string path = string.Format(@"\\.\PhysicalDrive{0}", i);
                using (SafeFileHandle h = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (!h.IsInvalid)
                    {
                        var disk = QueryDiskFromHandle(h, i, path, canRawRead: true);
                        if (disk != null)
                            disksByNumber[i] = disk;
                        continue;
                    }
                }

                using (SafeFileHandle hMeta = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (!hMeta.IsInvalid)
                    {
                        var disk = QueryDiskFromHandle(hMeta, i, path, canRawRead: false);
                        if (disk != null)
                            disksByNumber[i] = disk;
                    }
                }
            }

            foreach (var vm in volumeMappings)
            {
                if (!disksByNumber.ContainsKey(vm.DiskNumber))
                {
                    string volTarget = !string.IsNullOrEmpty(vm.DriveLetter)
                        ? string.Format(@"\\.\{0}", vm.DriveLetter.TrimEnd('\\'))
                        : vm.VolumeGuidPath.TrimEnd('\\');

                    using (SafeFileHandle hVol = CreateFile(volTarget, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                    {
                        if (!hVol.IsInvalid)
                        {
                            var disk = QueryDiskFromHandle(hVol, vm.DiskNumber, string.Format(@"\\.\PhysicalDrive{0}", vm.DiskNumber), canRawRead: false);
                            if (disk != null)
                                disksByNumber[vm.DiskNumber] = disk;
                        }
                    }
                }
            }

            // Refine MBR EBR chains & raw GPT geometry + inspect raw superblocks when readable
            foreach (var disk in disksByNumber.Values)
            {
                DetectDiskVolumeManagers(disk, volumeMappings);

                if (disk.CanRawRead)
                {
                    try
                    {
                        if (disk.PartitionStyle == PartitionTableStyle.GPT)
                            RawDiskEngine.PopulatePhysicalGptHeaderBounds(disk);
                        else if (disk.PartitionStyle == PartitionTableStyle.MBR)
                            MbrEbrCodec.EnrichPhysicalMbrLayout(disk);
                    }
                    catch
                    {
                    }

                    foreach (var part in disk.Partitions)
                    {
                        if (part.IsExtendedContainer)
                            continue;
                        RawDiskEngine.InspectPartitionSuperblock(disk, part);
                    }
                }
            }

            string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            string envSysDrive = Environment.GetEnvironmentVariable("SystemDrive");
            string normalizedEnvSysDrive = !string.IsNullOrEmpty(envSysDrive) ? (envSysDrive.TrimEnd('\\') + "\\") : string.Empty;

            foreach (var disk in disksByNumber.Values)
            {
                foreach (var part in disk.Partitions)
                {
                    part.EnsureInstanceId(disk.MbrSignature);
                    if (part.IsExtendedContainer)
                        continue;

                    var match = volumeMappings.FirstOrDefault(v =>
                        v.DiskNumber == disk.DiskNumber &&
                        v.StartOffset == part.StartingOffset);

                    if (match != null)
                    {
                        part.VolumeGuidPath = match.VolumeGuidPath;
                        part.VssSnapshotCount = match.VssSnapshotCount;

                        if (!string.IsNullOrEmpty(match.DriveLetter))
                        {
                            part.DriveLetter = match.DriveLetter;
                            string normLetter = match.DriveLetter.TrimEnd('\\') + "\\";
                            if (string.Equals(normLetter, systemDrive, StringComparison.OrdinalIgnoreCase) ||
                                (!string.IsNullOrEmpty(normalizedEnvSysDrive) && string.Equals(normLetter, normalizedEnvSysDrive, StringComparison.OrdinalIgnoreCase)))
                            {
                                part.IsSystemOrBoot = true;
                                disk.IsSystemDisk = true;
                                AppendProtectionReason(part, "Active Windows OS System Volume (" + match.DriveLetter + ")");
                            }

                            try
                            {
                                if (File.Exists(Path.Combine(normLetter, "hiberfil.sys")))
                                {
                                    part.IsSystemOrBoot = true;
                                    disk.IsSystemDisk = true;
                                    AppendProtectionReason(part, "Windows Hibernation File (hiberfil.sys)");
                                }
                            }
                            catch { }
                        }

                        if (part.FileSystem == FileSystemType.BitLocker)
                            part.IsBitLockerEncrypted = true;

                        bool allowWinFsOverride = !disk.CanRawRead || IsWindowsNativeFileSystem(part.FileSystem);
                        if (allowWinFsOverride)
                        {
                            if (!string.IsNullOrEmpty(match.Label))
                                part.Label = match.Label;
                            if (!string.IsNullOrEmpty(match.FileSystemName))
                            {
                                FileSystemType winFs = ParseWindowsFsName(match.FileSystemName, part.FileSystem);
                                if (part.IsBitLockerEncrypted && winFs != FileSystemType.BitLocker && winFs != FileSystemType.RAW)
                                {
                                    // Unlocked BitLocker volume: Windows exposes decrypted NTFS/FAT32 through fvevol.sys
                                    part.IsBitLockerUnlocked = true;
                                    part.FileSystem = FileSystemType.BitLocker;
                                }
                                else
                                {
                                    part.FileSystem = winFs;
                                }
                            }
                            if (match.TotalBytes.HasValue && match.FreeBytes.HasValue)
                            {
                                part.FreeBytes = match.FreeBytes.Value;
                                part.UsedBytes = Math.Max(0, match.TotalBytes.Value - match.FreeBytes.Value);
                            }
                            if (match.VolumeSerial != 0 && string.IsNullOrEmpty(part.UUID))
                            {
                                part.UUID = string.Format("{0:X4}-{1:X4}", (match.VolumeSerial >> 16) & 0xFFFF, match.VolumeSerial & 0xFFFF);
                            }
                        }
                        part.IsMounted = !string.IsNullOrEmpty(match.DriveLetter) || !string.IsNullOrEmpty(match.VolumeGuidPath);
                    }

                    // Apply kernel pagefile / BCD / CrashDump ground-truth protections (works across split-disk setups!)
                    for (int p = 0; p < osProtectedExtents.Count; p++)
                    {
                        ProtectedExtentRecord rec = osProtectedExtents[p];
                        if (rec.DiskNumber == disk.DiskNumber && rec.StartOffset == part.StartingOffset)
                        {
                            part.IsSystemOrBoot = true;
                            disk.IsSystemDisk = true;
                            AppendProtectionReason(part, rec.Reason);
                        }
                    }
                }
            }

            foreach (var disk in disksByNumber.Values)
            {
                if (!disk.IsSystemDisk)
                    continue;

                foreach (var part in disk.Partitions)
                {
                    if (part.GptTypeGuid == GptPartitionTypeGuids.EfiSystem ||
                        part.GptTypeGuid == GptPartitionTypeGuids.MicrosoftReserved ||
                        part.GptTypeGuid == GptPartitionTypeGuids.WindowsRecovery ||
                        part.MbrBootable)
                    {
                        part.IsSystemOrBoot = true;
                        if (string.IsNullOrEmpty(part.OsProtectionReason))
                            part.OsProtectionReason = "Boot / Recovery / MSR partition on active OS disk";
                    }
                }
            }

            return disksByNumber.Values.OrderBy(d => d.DiskNumber).ToList();
        }

        public static void PopulateVdsShrinkBounds(DiskInfo disk, PartitionEntry part)
        {
            if (disk == null || part == null || disk.IsVirtualImage || !IsAdministrator())
                return;
            if (part.FileSystem != FileSystemType.NTFS &&
                part.FileSystem != FileSystemType.WindowsRecovery &&
                part.FileSystem != FileSystemType.ReFS &&
                !(part.IsBitLockerEncrypted && part.IsBitLockerUnlocked))
                return;

            long maxReclaimable;
            string reason;
            if (VdsDiskInterop.TryQueryMaxReclaimableBytes(disk.DiskNumber, part.StartingOffset, out maxReclaimable, out reason))
            {
                long minSize = Math.Max(4L * 1048576L, part.PartitionLength - maxReclaimable);
                part.VdsMinPartitionSizeBytes = minSize;
            }
        }

        private static void AppendProtectionReason(PartitionEntry part, string reason)
        {
            if (part == null || string.IsNullOrEmpty(reason))
                return;
            if (string.IsNullOrEmpty(part.OsProtectionReason))
                part.OsProtectionReason = reason;
            else if (part.OsProtectionReason.IndexOf(reason, StringComparison.OrdinalIgnoreCase) < 0)
                part.OsProtectionReason = part.OsProtectionReason + "; " + reason;
        }

        private static void DetectDiskVolumeManagers(DiskInfo disk, List<VolumeMapping> mappings)
        {
            if (disk == null)
                return;

            if (!string.IsNullOrEmpty(disk.Model) &&
                disk.Model.IndexOf("Storage Space", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                disk.IsStorageSpacesDisk = true;
            }

            for (int i = 0; i < disk.Partitions.Count; i++)
            {
                PartitionEntry p = disk.Partitions[i];
                if (disk.PartitionStyle == PartitionTableStyle.MBR)
                {
                    if (p.MbrPartitionType == 0x42)
                        disk.IsDynamicDisk = true;
                    else if (p.MbrPartitionType == 0xFD)
                        disk.IsRaidDisk = true;
                }
                else if (disk.PartitionStyle == PartitionTableStyle.GPT)
                {
                    if (p.GptTypeGuid == GptPartitionTypeGuids.LdmMetadata ||
                        p.GptTypeGuid == GptPartitionTypeGuids.LdmData)
                    {
                        disk.IsDynamicDisk = true;
                    }
                    else if (p.GptTypeGuid == GptPartitionTypeGuids.StorageSpaces)
                    {
                        disk.IsStorageSpacesDisk = true;
                    }
                    else if (p.GptTypeGuid == GptPartitionTypeGuids.LinuxRaid ||
                             p.GptTypeGuid == GptPartitionTypeGuids.IntelRst ||
                             p.GptTypeGuid == GptPartitionTypeGuids.AppleRaid)
                    {
                        disk.IsRaidDisk = true;
                    }
                }
            }

            // Spanned/striped Windows volumes have ExtentCount > 1 -> Dynamic Disk (LDM)
            if (mappings != null)
            {
                for (int i = 0; i < mappings.Count; i++)
                {
                    if (mappings[i].DiskNumber == disk.DiskNumber && mappings[i].ExtentCount > 1)
                        disk.IsDynamicDisk = true;
                }
            }
        }

        private static List<ProtectedExtentRecord> QueryKernelAndBootProtectedExtents(List<VolumeMapping> mappings)
        {
            var list = new List<ProtectedExtentRecord>();

            // 1. SystemDirectory backing extent
            try
            {
                int sysDisk;
                long sysOff;
                if (TryGetDiskExtentForPath(Environment.SystemDirectory, out sysDisk, out sysOff))
                    AddProtectedExtent(list, sysDisk, sysOff, "Active Windows SystemRoot");
            }
            catch { }

            // 2. Active Kernel Pagefiles via NtQuerySystemInformation(SystemPagefileInformation = 18)
            try
            {
                uint bufLen = 16384;
                IntPtr buf = Marshal.AllocHGlobal((int)bufLen);
                try
                {
                    uint retLen;
                    int status = NtQuerySystemInformation(18, buf, bufLen, out retLen);
                    if (status == unchecked((int)0xC0000004) && retLen > bufLen && retLen <= 1048576u)
                    {
                        Marshal.FreeHGlobal(buf);
                        bufLen = retLen + 4096u;
                        buf = Marshal.AllocHGlobal((int)bufLen);
                        status = NtQuerySystemInformation(18, buf, bufLen, out retLen);
                    }

                    if (status == 0 && retLen >= 24u)
                    {
                        int offset = 0;
                        while (offset >= 0 && offset + 24 <= (int)bufLen)
                        {
                            IntPtr entry = new IntPtr(buf.ToInt64() + offset);
                            int nextRel = Marshal.ReadInt32(entry, 0);
                            ushort strBytes = unchecked((ushort)Marshal.ReadInt16(entry, 16));
                            IntPtr strPtr = IntPtr.Size == 8
                                ? Marshal.ReadIntPtr(entry, 24)
                                : Marshal.ReadIntPtr(entry, 20);

                            if (strBytes > 0 && strPtr != IntPtr.Zero)
                            {
                                string ntPath = Marshal.PtrToStringUni(strPtr, strBytes / 2) ?? string.Empty;
                                int dNum;
                                long pOff;
                                if (TryResolveNtOrDosPathToDiskExtent(ntPath, mappings, out dNum, out pOff))
                                    AddProtectedExtent(list, dNum, pOff, "Active Kernel Pagefile (" + ExtractFileNameSafe(ntPath) + ")");
                            }

                            if (nextRel <= 0)
                                break;
                            offset += nextRel;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch { }

            // 3. Registry CrashControl (DumpFile / DedicatedDumpFile)
            try
            {
                using (RegistryKey cc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CrashControl", false))
                {
                    if (cc != null)
                    {
                        string[] valNames = new string[] { "DumpFile", "DedicatedDumpFile" };
                        for (int i = 0; i < valNames.Length; i++)
                        {
                            string raw = cc.GetValue(valNames[i]) as string;
                            if (!string.IsNullOrEmpty(raw))
                            {
                                string expanded = Environment.ExpandEnvironmentVariables(raw);
                                int dNum;
                                long pOff;
                                if (TryResolveNtOrDosPathToDiskExtent(expanded, mappings, out dNum, out pOff))
                                    AddProtectedExtent(list, dNum, pOff, "Active Kernel Crash Dump (" + valNames[i] + ")");
                            }
                        }
                    }
                }
            }
            catch { }

            // 4. Registry hivelist (\REGISTRY\MACHINE\BCD00000000 -> \Device\HarddiskVolumeX\...\BCD)
            // Crucial for split-disk dual-drive machines where EFI System Partition / BootMgr lives on Disk 0 while C:\ is on Disk 1!
            try
            {
                using (RegistryKey hl = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\hivelist", false))
                {
                    if (hl != null)
                    {
                        string[] names = hl.GetValueNames();
                        for (int i = 0; i < names.Length; i++)
                        {
                            if (names[i].IndexOf("BCD", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                string bcdNtPath = hl.GetValue(names[i]) as string;
                                int dNum;
                                long pOff;
                                if (!string.IsNullOrEmpty(bcdNtPath) &&
                                    TryResolveNtOrDosPathToDiskExtent(bcdNtPath, mappings, out dNum, out pOff))
                                {
                                    AddProtectedExtent(list, dNum, pOff, "Active System Boot Configuration Data (BCD / ESP)");
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            return list;
        }

        private static void AddProtectedExtent(List<ProtectedExtentRecord> list, int diskNumber, long startOffset, string reason)
        {
            if (diskNumber < 0 || startOffset < 0)
                return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].DiskNumber == diskNumber && list[i].StartOffset == startOffset)
                {
                    if (list[i].Reason.IndexOf(reason, StringComparison.OrdinalIgnoreCase) < 0)
                        list[i].Reason = list[i].Reason + "; " + reason;
                    return;
                }
            }
            list.Add(new ProtectedExtentRecord
            {
                DiskNumber = diskNumber,
                StartOffset = startOffset,
                Reason = reason
            });
        }

        private static bool TryResolveNtOrDosPathToDiskExtent(
            string path,
            List<VolumeMapping> mappings,
            out int diskNumber,
            out long startOffset)
        {
            diskNumber = -1;
            startOffset = -1;
            if (string.IsNullOrEmpty(path))
                return false;

            string trimmed = path.Trim();
            if (trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
                trimmed = trimmed.Substring(4);
            else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) && trimmed.Length > 6 && trimmed[5] == ':')
                trimmed = trimmed.Substring(4);

            if (trimmed.Length >= 2 && trimmed[1] == ':')
            {
                string drivePrefix = trimmed.Substring(0, 2);
                if (mappings != null)
                {
                    for (int i = 0; i < mappings.Count; i++)
                    {
                        if (string.Equals(mappings[i].DriveLetter, drivePrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            diskNumber = mappings[i].DiskNumber;
                            startOffset = mappings[i].StartOffset;
                            return true;
                        }
                    }
                }
                return TryGetDiskExtentForPath(drivePrefix + "\\", out diskNumber, out startOffset);
            }

            // NT device path: \Device\HarddiskVolumeX\...
            if (trimmed.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            {
                int thirdSlash = trimmed.IndexOf('\\', 8);
                string devVol = thirdSlash > 0 ? trimmed.Substring(0, thirdSlash) : trimmed;
                string globalRootPath = @"\\.\GLOBALROOT" + devVol;
                using (SafeFileHandle hVol = CreateFile(globalRootPath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (!hVol.IsInvalid)
                    {
                        byte[] extBuf = new byte[256];
                        uint ret;
                        if (DeviceIoControl(hVol, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, extBuf, (uint)extBuf.Length, out ret, IntPtr.Zero) && ret >= 32)
                        {
                            if (BitConverter.ToInt32(extBuf, 0) > 0)
                            {
                                diskNumber = BitConverter.ToInt32(extBuf, 8);
                                startOffset = BitConverter.ToInt64(extBuf, 16);
                                return true;
                            }
                        }
                    }
                }
            }

            return false;
        }

        private static string ExtractFileNameSafe(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "file";
            int slash = path.LastIndexOf('\\');
            return slash >= 0 && slash + 1 < path.Length ? path.Substring(slash + 1) : path;
        }

        private static List<VolumeMapping> DiscoverVolumeMappings()
        {
            var list = new List<VolumeMapping>();
            var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            StringBuilder volBuf = new StringBuilder(1024);
            IntPtr hFind = FindFirstVolume(volBuf, (uint)volBuf.Capacity);
            if (hFind != INVALID_HANDLE_VALUE && hFind != IntPtr.Zero)
            {
                try
                {
                    do
                    {
                        string volGuid = volBuf.ToString();
                        if (seenGuids.Add(volGuid))
                        {
                            var vm = ProbeVolume(volGuid);
                            if (vm != null) list.Add(vm);
                        }
                    } while (FindNextVolume(hFind, volBuf, (uint)volBuf.Capacity));
                }
                finally
                {
                    FindVolumeClose(hFind);
                }
            }

            try
            {
                foreach (var di in DriveInfo.GetDrives())
                {
                    string root = di.Name;
                    string letterOnly = root.TrimEnd('\\');
                    if (list.Any(x => string.Equals(x.DriveLetter, letterOnly, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var vm = ProbeVolume(root);
                    if (vm != null)
                    {
                        vm.DriveLetter = letterOnly;
                        list.Add(vm);
                    }
                }
            }
            catch { }

            return list;
        }

        private static VolumeMapping ProbeVolume(string volumeRootWithSlash)
        {
            string openPath = volumeRootWithSlash.TrimEnd('\\');
            if (!openPath.StartsWith(@"\\", StringComparison.Ordinal))
                openPath = @"\\.\" + openPath;

            using (SafeFileHandle hVol = CreateFile(openPath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (hVol.IsInvalid)
                    return null;

                byte[] extBuf = new byte[512];
                uint ret;
                if (!DeviceIoControl(hVol, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, extBuf, (uint)extBuf.Length, out ret, IntPtr.Zero))
                    return null;

                if (ret < 32)
                    return null;

                int numExtents = BitConverter.ToInt32(extBuf, 0);
                if (numExtents <= 0)
                    return null;

                var vm = new VolumeMapping
                {
                    VolumeGuidPath = volumeRootWithSlash.StartsWith(@"\\?\", StringComparison.Ordinal) ? volumeRootWithSlash : string.Empty,
                    DiskNumber = BitConverter.ToInt32(extBuf, 8),
                    StartOffset = BitConverter.ToInt64(extBuf, 16),
                    ExtentLength = BitConverter.ToInt64(extBuf, 24),
                    ExtentCount = numExtents,
                    VssSnapshotCount = QueryVolsnapSnapshotCount(hVol)
                };

                if (volumeRootWithSlash.StartsWith(@"\\?\", StringComparison.Ordinal))
                {
                    char[] paths = new char[1024];
                    uint len;
                    if (GetVolumePathNamesForVolumeName(volumeRootWithSlash, paths, (uint)paths.Length, out len) && len > 0)
                    {
                        string multi = new string(paths, 0, (int)len);
                        foreach (string p in multi.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (p.Length >= 2 && p[1] == ':')
                            {
                                vm.DriveLetter = p.Substring(0, 2);
                                break;
                            }
                        }
                    }
                }
                else if (volumeRootWithSlash.Length >= 2 && volumeRootWithSlash[1] == ':')
                {
                    vm.DriveLetter = volumeRootWithSlash.Substring(0, 2);
                }

                string queryRoot = !string.IsNullOrEmpty(vm.DriveLetter)
                    ? vm.DriveLetter + "\\"
                    : (volumeRootWithSlash.EndsWith("\\") ? volumeRootWithSlash : volumeRootWithSlash + "\\");

                StringBuilder labelSb = new StringBuilder(260);
                StringBuilder fsSb = new StringBuilder(64);
                uint serial, maxComp, flags;
                if (GetVolumeInformation(queryRoot, labelSb, labelSb.Capacity, out serial, out maxComp, out flags, fsSb, fsSb.Capacity))
                {
                    vm.Label = labelSb.ToString();
                    vm.FileSystemName = fsSb.ToString();
                    vm.VolumeSerial = serial;
                }

                ulong avail, total, free;
                if (GetDiskFreeSpaceEx(queryRoot, out avail, out total, out free))
                {
                    vm.TotalBytes = (long)total;
                    vm.FreeBytes = (long)free;
                }

                return vm;
            }
        }

        private static int QueryVolsnapSnapshotCount(SafeFileHandle hVol)
        {
            try
            {
                // VOLSNAP_NAMES: ULONG MultiSzLength + WCHAR Names[...]
                byte[] buf = new byte[8192];
                uint ret;
                if (!DeviceIoControl(hVol, IOCTL_VOLSNAP_QUERY_NAMES_OF_SNAPSHOTS, null, 0, buf, (uint)buf.Length, out ret, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_MORE_DATA && ret >= 4)
                    {
                        int needed = BitConverter.ToInt32(buf, 0) + 16;
                        if (needed > 0 && needed <= 524288)
                        {
                            buf = new byte[needed];
                            if (!DeviceIoControl(hVol, IOCTL_VOLSNAP_QUERY_NAMES_OF_SNAPSHOTS, null, 0, buf, (uint)buf.Length, out ret, IntPtr.Zero))
                                return 0;
                        }
                    }
                    else
                    {
                        return 0;
                    }
                }

                if (ret < 6)
                    return 0;

                int byteLen = BitConverter.ToInt32(buf, 0);
                if (byteLen <= 2 || 4 + byteLen > buf.Length)
                    return 0;

                string multiSz = Encoding.Unicode.GetString(buf, 4, byteLen);
                string[] parts = multiSz.Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                return parts.Length;
            }
            catch
            {
                return 0;
            }
        }

        private static DiskInfo QueryDiskFromHandle(SafeFileHandle handle, int diskNumber, string devicePath, bool canRawRead)
        {
            byte[] geomBuf = new byte[256];
            uint ret;
            if (!DeviceIoControl(handle, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 0, geomBuf, (uint)geomBuf.Length, out ret, IntPtr.Zero))
                return null;

            if (ret < 32)
                return null;

            int bytesPerSector = BitConverter.ToInt32(geomBuf, 20);
            long diskSize = BitConverter.ToInt64(geomBuf, 24);
            if (bytesPerSector <= 0) bytesPerSector = 512;

            var disk = new DiskInfo
            {
                DiskNumber = diskNumber,
                DevicePath = devicePath,
                IsVirtualImage = false,
                TotalSizeBytes = diskSize,
                LogicalSectorSize = bytesPerSector,
                PhysicalSectorSize = bytesPerSector,
                CanRawRead = canRawRead
            };

            byte[] propQuery = new byte[12];
            byte[] propOut = new byte[1024];
            if (DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, propQuery, 12, propOut, (uint)propOut.Length, out ret, IntPtr.Zero) && ret >= 36)
            {
                int vendorOff = BitConverter.ToInt32(propOut, 12);
                int prodOff = BitConverter.ToInt32(propOut, 16);
                int revOff = BitConverter.ToInt32(propOut, 20);
                int serOff = BitConverter.ToInt32(propOut, 24);
                byte busType = propOut[28];

                disk.Vendor = ReadAsciiZ(propOut, vendorOff);
                string product = ReadAsciiZ(propOut, prodOff);
                disk.Model = string.IsNullOrEmpty(disk.Vendor)
                    ? (string.IsNullOrEmpty(product) ? "Physical Drive " + diskNumber : product)
                    : (disk.Vendor + " " + product).Trim();
                disk.FirmwareRevision = ReadAsciiZ(propOut, revOff);
                disk.SerialNumber = ReadAsciiZ(propOut, serOff);
                disk.BusTypeName = MapBusType(busType);
            }

            BitConverter.GetBytes(6).CopyTo(propQuery, 0);
            if (DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, propQuery, 12, propOut, (uint)propOut.Length, out ret, IntPtr.Zero) && ret >= 24)
            {
                int logSec = BitConverter.ToInt32(propOut, 16);
                int physSec = BitConverter.ToInt32(propOut, 20);
                if (logSec >= 512) disk.LogicalSectorSize = logSec;
                if (physSec >= disk.LogicalSectorSize) disk.PhysicalSectorSize = physSec;
            }

            byte[] layoutBuf = new byte[65536];
            if (DeviceIoControl(handle, IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 0, layoutBuf, (uint)layoutBuf.Length, out ret, IntPtr.Zero) && ret >= 48)
            {
                int style = BitConverter.ToInt32(layoutBuf, 0);
                int partCount = BitConverter.ToInt32(layoutBuf, 4);

                if (style == 0)
                {
                    disk.PartitionStyle = PartitionTableStyle.MBR;
                    disk.MbrSignature = BitConverter.ToUInt32(layoutBuf, 8);
                    disk.MaxPartitions = 128; // Primary + Logical EBR partitions
                }
                else if (style == 1)
                {
                    disk.PartitionStyle = PartitionTableStyle.GPT;
                    byte[] gBytes = new byte[16];
                    Array.Copy(layoutBuf, 8, gBytes, 0, 16);
                    disk.GptDiskGuid = new Guid(gBytes);
                    long startingUsable = BitConverter.ToInt64(layoutBuf, 24);
                    long usableLength = BitConverter.ToInt64(layoutBuf, 32);
                    disk.MaxPartitions = BitConverter.ToInt32(layoutBuf, 40);
                    if (disk.MaxPartitions <= 0) disk.MaxPartitions = 128;
                    disk.GptEntryCount = disk.MaxPartitions;
                    disk.GptEntrySize = 128;
                    if (startingUsable > 0 && disk.LogicalSectorSize > 0)
                    {
                        disk.GptFirstUsableLba = startingUsable / disk.LogicalSectorSize;
                        if (usableLength > 0)
                            disk.GptLastUsableLba = (startingUsable + usableLength - disk.LogicalSectorSize) / disk.LogicalSectorSize;
                    }
                }
                else
                {
                    disk.PartitionStyle = PartitionTableStyle.RAW;
                }

                for (int i = 0; i < partCount; i++)
                {
                    int off = 48 + i * 144;
                    if (off + 144 > ret) break;

                    int pStyle = BitConverter.ToInt32(layoutBuf, off);
                    long startOffset = BitConverter.ToInt64(layoutBuf, off + 8);
                    long partLen = BitConverter.ToInt64(layoutBuf, off + 16);
                    int pNum = BitConverter.ToInt32(layoutBuf, off + 24);

                    if (partLen <= 0)
                        continue;

                    if (pStyle == 0)
                    {
                        byte mbrType = layoutBuf[off + 32];
                        bool boot = layoutBuf[off + 33] != 0;
                        bool recognized = layoutBuf[off + 34] != 0;
                        if (mbrType == 0)
                            continue;

                        bool isExtContainer = (mbrType == 0x05 || mbrType == 0x0F || mbrType == 0x85);
                        if (isExtContainer && i >= 4)
                        {
                            // Inner EBR Slot 1 link entry reported by Windows IOCTL -> skip (outer 0x0F is at i < 4)
                            continue;
                        }
                        if (!isExtContainer && pNum <= 0 && !recognized)
                            continue;

                        var entry = new PartitionEntry
                        {
                            DiskNumber = diskNumber,
                            PartitionNumber = isExtContainer ? 0 : pNum,
                            StartingOffset = startOffset,
                            PartitionLength = partLen,
                            LogicalSectorSize = disk.LogicalSectorSize,
                            PhysicalSectorSize = disk.PhysicalSectorSize,
                            MbrPartitionType = mbrType,
                            MbrBootable = boot,
                            IsExtendedContainer = isExtContainer,
                            IsLogical = !isExtContainer && (i >= 4 || pNum > 4),
                            FileSystem = isExtContainer ? FileSystemType.Extended : GuessFsFromMbrType(mbrType),
                            FlagsSummary = isExtContainer ? "extended" : (boot ? "boot" : (i >= 4 ? "logical" : ""))
                        };
                        entry.EnsureInstanceId(disk.MbrSignature);
                        disk.Partitions.Add(entry);
                    }
                    else if (pStyle == 1)
                    {
                        if (pNum <= 0)
                            continue;
                        byte[] typeBytes = new byte[16];
                        byte[] idBytes = new byte[16];
                        Array.Copy(layoutBuf, off + 32, typeBytes, 0, 16);
                        Array.Copy(layoutBuf, off + 48, idBytes, 0, 16);
                        ulong attrs = BitConverter.ToUInt64(layoutBuf, off + 64);
                        string name = Encoding.Unicode.GetString(layoutBuf, off + 72, 72).TrimEnd('\0');

                        Guid typeGuid = new Guid(typeBytes);
                        Guid partGuid = new Guid(idBytes);
                        var entry = new PartitionEntry
                        {
                            DiskNumber = diskNumber,
                            PartitionNumber = pNum,
                            StartingOffset = startOffset,
                            PartitionLength = partLen,
                            LogicalSectorSize = disk.LogicalSectorSize,
                            PhysicalSectorSize = disk.PhysicalSectorSize,
                            GptTypeGuid = typeGuid,
                            GptPartitionGuid = partGuid,
                            PartitionInstanceId = partGuid,
                            GptAttributes = attrs,
                            PartitionName = name,
                            FileSystem = GuessFsFromGptType(typeGuid),
                            FlagsSummary = FormatGptFlags(typeGuid, attrs)
                        };
                        entry.EnsureInstanceId(0);
                        disk.Partitions.Add(entry);
                    }
                }
            }

            return disk;
        }

        private static int ExtractDiskNumber(string devicePath)
        {
            if (string.IsNullOrEmpty(devicePath)) return -1;
            int idx = devicePath.IndexOf("PhysicalDrive", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return -1;
            string tail = devicePath.Substring(idx + "PhysicalDrive".Length);
            int num;
            return int.TryParse(tail, out num) ? num : -1;
        }

        private static bool TryReadHandleAtOffset(
            SafeFileHandle handle,
            long byteOffset,
            int length,
            int sectorSize,
            out byte[] data,
            out int win32Error)
        {
            data = null;
            win32Error = 0;
            if (handle == null || handle.IsInvalid || byteOffset < 0)
            {
                win32Error = 87;
                return false;
            }

            uint ret;
            DeviceIoControl(handle, FSCTL_ALLOW_EXTENDED_DASD_IO, null, 0, null, 0, out ret, IntPtr.Zero);

            int align = Math.Max(512, sectorSize);
            long alignedStart = (byteOffset / align) * align;
            int headSkip = (int)(byteOffset - alignedStart);
            int alignedLen = (int)(((long)headSkip + length + align - 1) / align) * align;

            long newPos;
            if (!SetFilePointerEx(handle, alignedStart, out newPos, 0))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            byte[] buf = new byte[alignedLen];
            uint read;
            if (!ReadFile(handle, buf, (uint)alignedLen, out read, IntPtr.Zero))
            {
                win32Error = Marshal.GetLastWin32Error();
                if (win32Error == 0) win32Error = 30;
                return false;
            }

            int available = Math.Max(0, (int)read - headSkip);
            int outLen = Math.Min(length, available);
            byte[] result = new byte[outLen];
            if (outLen > 0)
                Array.Copy(buf, headSkip, result, 0, outLen);
            data = result;
            return true;
        }

        public static byte[] ReadRawDiskSectors(string devicePath, long byteOffset, int length)
        {
            return ReadRawDiskSectors(devicePath, ExtractDiskNumber(devicePath), byteOffset, length, 4096);
        }

        public static byte[] ReadRawDiskSectors(string devicePath, int diskNumber, long byteOffset, int length)
        {
            return ReadRawDiskSectors(devicePath, diskNumber, byteOffset, length, 4096);
        }

        public static byte[] ReadRawDiskSectors(string devicePath, int diskNumber, long byteOffset, int length, int sectorSize)
        {
            if (length <= 0)
                return new byte[0];

            int align = Math.Max(512, sectorSize);
            int lastErr = 0;
            using (SafeFileHandle h = CreateFile(devicePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (!h.IsInvalid)
                {
                    byte[] data;
                    int err;
                    if (TryReadHandleAtOffset(h, byteOffset, length, align, out data, out err))
                        return data;
                    lastErr = err;
                }
                else
                {
                    lastErr = Marshal.GetLastWin32Error();
                }
            }

            if (diskNumber >= 0)
            {
                var mappings = DiscoverVolumeMappings();
                var coveringVol = mappings.FirstOrDefault(v =>
                    v.DiskNumber == diskNumber &&
                    byteOffset >= v.StartOffset &&
                    byteOffset + length <= v.StartOffset + v.ExtentLength);
                if (coveringVol != null)
                {
                    string volTarget = !string.IsNullOrEmpty(coveringVol.VolumeGuidPath)
                        ? coveringVol.VolumeGuidPath.TrimEnd('\\')
                        : (!string.IsNullOrEmpty(coveringVol.DriveLetter) ? @"\\.\" + coveringVol.DriveLetter.TrimEnd('\\') : string.Empty);

                    if (!string.IsNullOrEmpty(volTarget))
                    {
                        using (SafeFileHandle hVol = CreateFile(volTarget, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                        {
                            if (!hVol.IsInvalid)
                            {
                                byte[] data;
                                int err;
                                if (TryReadHandleAtOffset(hVol, byteOffset - coveringVol.StartOffset, length, align, out data, out err))
                                    return data;
                                lastErr = err;
                            }
                        }
                    }
                }

                int partNum;
                long partStart;
                if (TryFindPartitionAtOffset(diskNumber, byteOffset, out partNum, out partStart))
                {
                    string partPath = @"\\.\GLOBALROOT\Device\Harddisk" + diskNumber + @"\Partition" + partNum;
                    using (SafeFileHandle hPart = CreateFile(partPath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                    {
                        if (!hPart.IsInvalid)
                        {
                            byte[] data;
                            int err;
                            if (TryReadHandleAtOffset(hPart, byteOffset - partStart, length, align, out data, out err))
                                return data;
                            lastErr = err;
                        }
                        else
                        {
                            int partErr = Marshal.GetLastWin32Error();
                            if (partErr != 0) lastErr = partErr;
                        }
                    }
                }
            }

            throw new Win32Exception(lastErr, "Cannot read " + devicePath + " at offset 0x" + byteOffset.ToString("X") + " (Win32 error " + lastErr + ").");
        }

        private static SafeFileHandle OpenWriteHandle(string path, out bool usedUnbuffered)
        {
            uint flags = FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH;
            SafeFileHandle h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero);
            if (!h.IsInvalid)
            {
                usedUnbuffered = true;
                return h;
            }
            h.Dispose();
            usedUnbuffered = false;
            return CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_WRITE_THROUGH, IntPtr.Zero);
        }

        private static void UnlockAndDispose(ref SafeFileHandle handle, ref bool locked)
        {
            if (handle == null) return;
            try
            {
                if (!handle.IsInvalid && locked)
                {
                    uint uRet;
                    DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, null, 0, null, 0, out uRet, IntPtr.Zero);
                }
            }
            finally
            {
                locked = false;
                handle.Dispose();
                handle = null;
            }
        }

        public static void ClearDiskReadOnlyAttribute(SafeFileHandle hDisk)
        {
            if (hDisk == null || hDisk.IsInvalid) return;
            byte[] attrBuf = new byte[40];
            BitConverter.GetBytes((uint)40).CopyTo(attrBuf, 0);
            BitConverter.GetBytes((ulong)2).CopyTo(attrBuf, 16);
            uint ret;
            DeviceIoControl(hDisk, IOCTL_DISK_SET_DISK_ATTRIBUTES, attrBuf, (uint)attrBuf.Length, null, 0, out ret, IntPtr.Zero);
        }

        public static void ClearDiskAndPartitionWriteProtection(string devicePath, int diskNumber, long byteOffset)
        {
            try
            {
                string diskPath = !string.IsNullOrEmpty(devicePath) ? devicePath : (@"\\.\PhysicalDrive" + diskNumber);
                using (SafeFileHandle hDisk = CreateFile(diskPath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (hDisk.IsInvalid)
                        return;

                    ClearDiskReadOnlyAttribute(hDisk);

                    byte[] layoutBuf = new byte[65536];
                    uint ret;
                    if (!DeviceIoControl(hDisk, IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 0, layoutBuf, (uint)layoutBuf.Length, out ret, IntPtr.Zero) || ret < 48)
                        return;

                    int style = BitConverter.ToInt32(layoutBuf, 0);
                    int partCount = BitConverter.ToInt32(layoutBuf, 4);
                    if (style != 1 || partCount <= 0)
                        return;

                    bool anyCleared = false;
                    for (int i = 0; i < partCount; i++)
                    {
                        int off = 48 + i * 144;
                        if (off + 144 > ret) break;

                        layoutBuf[off + 28] = 0; // Ensure untouched entries have RewritePartition = FALSE
                        int pStyle = BitConverter.ToInt32(layoutBuf, off);
                        long startOffset = BitConverter.ToInt64(layoutBuf, off + 8);
                        long partLen = BitConverter.ToInt64(layoutBuf, off + 16);
                        if (pStyle != 1 || partLen <= 0)
                            continue;

                        bool covers = (byteOffset < 0) || (byteOffset >= startOffset && byteOffset < startOffset + partLen);
                        ulong attrs = BitConverter.ToUInt64(layoutBuf, off + 64);
                        if (covers && (attrs & GPT_BASIC_DATA_ATTRIBUTE_READ_ONLY) != 0)
                        {
                            ulong cleared = attrs & ~GPT_BASIC_DATA_ATTRIBUTE_READ_ONLY;
                            BitConverter.GetBytes(cleared).CopyTo(layoutBuf, off + 64);
                            layoutBuf[off + 28] = 1; // RewritePartition = TRUE strictly on modified entry
                            anyCleared = true;
                        }
                    }

                    if (anyCleared)
                    {
                        uint layoutLen = Math.Min(ret, (uint)(48 + partCount * 144));
                        if (DeviceIoControl(hDisk, IOCTL_DISK_SET_DRIVE_LAYOUT_EX, layoutBuf, layoutLen, null, 0, out ret, IntPtr.Zero))
                            DeviceIoControl(hDisk, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out ret, IntPtr.Zero);
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Destructively wipes leading 128 KiB and trailing GPT backup sectors on a non-OS physical disk
        /// during an explicit CreatePartitionTable operation. Holds volume locks for the entire wipe.
        /// </summary>
        public static void WipeDiskBootAndHybridHeaders(int diskNumber, string devicePath, long totalSizeBytes, int sectorSize)
        {
            if (!IsAdministrator())
                throw new UnauthorizedAccessException("Administrator privileges are required to wipe physical disk boot sectors.");

            int sec = Math.Max(512, sectorSize);
            string physPath = !string.IsNullOrEmpty(devicePath) ? devicePath : (@"\\.\PhysicalDrive" + diskNumber);

            using (var session = new PhysicalRawSession(
                diskNumber,
                physPath,
                sec,
                0L,
                totalSizeBytes,
                0L,
                totalSizeBytes,
                allowDestructiveForceDismount: true,
                removeDriveLettersOnLocked: true))
            {
                byte[] leadZeros = new byte[131072];
                session.WriteAt(0L, leadZeros);

                long tailLen = Math.Max(65536L, 34L * sec);
                tailLen = ((tailLen + sec - 1) / sec) * sec;
                if (totalSizeBytes > leadZeros.Length + tailLen)
                {
                    long tailOff = ((totalSizeBytes - tailLen) / sec) * sec;
                    session.WriteAt(tailOff, new byte[(int)tailLen]);
                }
                session.Flush();
            }
        }

        private static bool TryFindPartitionAtOffset(int diskNumber, long byteOffset, out int partitionNumber, out long partitionStartOffset)
        {
            partitionNumber = 0;
            partitionStartOffset = 0;
            string diskPath = @"\\.\PhysicalDrive" + diskNumber;
            SafeFileHandle hDisk = CreateFile(diskPath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (hDisk.IsInvalid)
            {
                hDisk.Dispose();
                hDisk = CreateFile(diskPath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            }
            using (hDisk)
            {
                if (hDisk.IsInvalid)
                    return false;

                byte[] layoutBuf = new byte[65536];
                uint ret;
                if (!DeviceIoControl(hDisk, IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 0, layoutBuf, (uint)layoutBuf.Length, out ret, IntPtr.Zero) || ret < 48)
                    return false;

                int partCount = BitConverter.ToInt32(layoutBuf, 4);
                for (int i = 0; i < partCount; i++)
                {
                    int off = 48 + i * 144;
                    if (off + 144 > ret) break;

                    int pStyle = BitConverter.ToInt32(layoutBuf, off);
                    if (pStyle == 0)
                    {
                        byte mType = layoutBuf[off + 32];
                        if (mType == 0 || mType == 0x05 || mType == 0x0F || mType == 0x85)
                            continue;
                    }

                    long startOffset = BitConverter.ToInt64(layoutBuf, off + 8);
                    long partLen = BitConverter.ToInt64(layoutBuf, off + 16);
                    int pNum = BitConverter.ToInt32(layoutBuf, off + 24);
                    if (partLen <= 0 || pNum <= 0)
                        continue;

                    if (byteOffset >= startOffset && byteOffset < startOffset + partLen)
                    {
                        partitionNumber = pNum;
                        partitionStartOffset = startOffset;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryWriteRawAlignedExact(SafeFileHandle handle, long alignedOffset, byte[] alignedBuf, int sectorSize, out int win32Error)
        {
            win32Error = 0;
            long newPos;
            if (!SetFilePointerEx(handle, alignedOffset, out newPos, 0))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            uint written;
            if (WriteFile(handle, alignedBuf, (uint)alignedBuf.Length, out written, IntPtr.Zero) && written == alignedBuf.Length)
                return true;

            win32Error = Marshal.GetLastWin32Error();
            if (win32Error == 0) win32Error = 29; // ERROR_WRITE_FAULT

            int chunkSize = Math.Max(4096, Math.Max(512, sectorSize));
            if ((win32Error == 1 || win32Error == 87) && alignedBuf.Length > chunkSize)
            {
                byte[] chunk = new byte[chunkSize];
                bool chunkOk = true;
                for (int pos = 0; pos < alignedBuf.Length; pos += chunkSize)
                {
                    int len = Math.Min(chunkSize, alignedBuf.Length - pos);
                    if (len != chunk.Length) chunk = new byte[len];
                    Array.Copy(alignedBuf, pos, chunk, 0, len);
                    if (!SetFilePointerEx(handle, alignedOffset + pos, out newPos, 0))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        chunkOk = false;
                        break;
                    }
                    if (!WriteFile(handle, chunk, (uint)len, out written, IntPtr.Zero) || written != len)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        if (win32Error == 0) win32Error = 29;
                        chunkOk = false;
                        break;
                    }
                }
                if (chunkOk)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Writes data at <paramref name="offset"/> aligned strictly to <paramref name="sectorSize"/>
        /// (<c>disk.LogicalSectorSize</c>). When an unaligned sub-sector Read-Modify-Write envelope is
        /// required, **aborts immediately** if the read fails or returns fewer bytes than the full sector
        /// envelope—never zero-filling unread adjacent sectors.
        /// </summary>
        private static bool TryWriteHandleAtOffset(SafeFileHandle handle, long offset, byte[] buffer, int sectorSize, out int win32Error)
        {
            win32Error = 0;
            if (handle == null || handle.IsInvalid || offset < 0 || buffer == null)
            {
                win32Error = 87;
                return false;
            }
            if (buffer.Length == 0)
                return true;

            uint ret;
            DeviceIoControl(handle, FSCTL_ALLOW_EXTENDED_DASD_IO, null, 0, null, 0, out ret, IntPtr.Zero);

            int align = Math.Max(512, sectorSize);
            long alignedStart = (offset / align) * align;
            int headSkip = (int)(offset - alignedStart);
            long alignedEnd = ((offset + buffer.Length + align - 1) / align) * align;
            int alignedLen = (int)(alignedEnd - alignedStart);

            if (headSkip == 0 && alignedLen == buffer.Length)
                return TryWriteRawAlignedExact(handle, offset, buffer, align, out win32Error);

            byte[] alignedBuf = new byte[alignedLen];
            long newPos;
            if (!SetFilePointerEx(handle, alignedStart, out newPos, 0))
            {
                win32Error = Marshal.GetLastWin32Error();
                if (win32Error == 0) win32Error = 29;
                return false;
            }

            uint bytesRead;
            if (!ReadFile(handle, alignedBuf, (uint)alignedLen, out bytesRead, IntPtr.Zero) || bytesRead != (uint)alignedLen)
            {
                win32Error = Marshal.GetLastWin32Error();
                if (win32Error == 0) win32Error = 30; // ERROR_READ_FAULT
                return false;
            }

            Array.Copy(buffer, 0, alignedBuf, headSkip, buffer.Length);
            return TryWriteRawAlignedExact(handle, alignedStart, alignedBuf, align, out win32Error);
        }

        public static void NotifyDiskPropertiesUpdated(string devicePath)
        {
            try
            {
                using (SafeFileHandle h = CreateFile(devicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (!h.IsInvalid)
                    {
                        uint ret;
                        DeviceIoControl(h, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out ret, IntPtr.Zero);
                    }
                }
            }
            catch
            {
            }
        }

        public static string TryAssignFreeDriveLetter(string volumeGuidPath)
        {
            if (string.IsNullOrEmpty(volumeGuidPath))
                return string.Empty;

            string volGuid = volumeGuidPath.TrimEnd('\\') + "\\";
            uint mask = GetLogicalDrives();
            for (char c = 'D'; c <= 'Z'; c++)
            {
                if ((mask & (1u << (c - 'A'))) != 0)
                    continue;
                string root = c + ":\\";
                try
                {
                    if (SetVolumeMountPoint(root, volGuid))
                        return c + ":";
                }
                catch
                {
                }
            }
            return string.Empty;
        }

        /// <summary>
        /// Polls Windows volume extents for a partition on <paramref name="diskNumber"/> at the **exact**
        /// <paramref name="expectedStartOffset"/> (zero fuzzy offset tolerance).
        /// </summary>
        public static bool WaitForPartitionVolume(
            int diskNumber,
            long expectedStartOffset,
            int timeoutMs,
            out string driveLetter,
            out string volumeGuidPath,
            bool assignDriveLetterIfMissing = true)
        {
            driveLetter = string.Empty;
            volumeGuidPath = string.Empty;

            NotifyDiskPropertiesUpdated(@"\\.\PhysicalDrive" + diskNumber);
            int deadline = Environment.TickCount + Math.Max(250, timeoutMs);

            while (true)
            {
                var mappings = DiscoverVolumeMappings();
                var match = mappings.FirstOrDefault(v =>
                    v.DiskNumber == diskNumber &&
                    v.StartOffset == expectedStartOffset);

                if (match != null)
                {
                    driveLetter = match.DriveLetter ?? string.Empty;
                    volumeGuidPath = match.VolumeGuidPath ?? string.Empty;
                    if (assignDriveLetterIfMissing && string.IsNullOrEmpty(driveLetter) && !string.IsNullOrEmpty(volumeGuidPath))
                    {
                        string assigned = TryAssignFreeDriveLetter(volumeGuidPath);
                        if (!string.IsNullOrEmpty(assigned))
                            driveLetter = assigned;
                    }
                    if (!string.IsNullOrEmpty(driveLetter) || !string.IsNullOrEmpty(volumeGuidPath))
                        return true;
                }

                if (Environment.TickCount - deadline >= 0)
                    break;
                System.Threading.Thread.Sleep(250);
            }

            return false;
        }

        /// <summary>
        /// Commits a desired <see cref="DiskInfo"/> partition table to a physical disk via
        /// <c>IOCTL_DISK_SET_DRIVE_LAYOUT_EX</c>, setting <c>RewritePartition = 1</c> **strictly** on
        /// added, modified, or deleted entries so <c>partmgr.sys</c> never disturbs untouched mounted volumes.
        /// For MBR disks containing logical partitions, synchronizes the on-disk EBR chain and 4*N layout.
        /// </summary>
        public static void CommitDriveLayoutChangedOnly(DiskInfo desiredDisk, PhysicalRawSession activeSession = null)
        {
            if (desiredDisk == null)
                throw new ArgumentNullException("desiredDisk");
            if (desiredDisk.IsVirtualImage)
                throw new InvalidOperationException("CommitDriveLayoutChangedOnly is only for physical disks.");
            if (!IsAdministrator())
                throw new UnauthorizedAccessException("Administrator privileges are required to commit physical partition layouts.");

            string diskPath = !string.IsNullOrEmpty(desiredDisk.DevicePath)
                ? desiredDisk.DevicePath
                : (@"\\.\PhysicalDrive" + desiredDisk.DiskNumber);

            SafeFileHandle ownedHandle = null;
            SafeFileHandle hDisk = activeSession != null ? activeSession.DiskHandle : null;
            try
            {
                if (hDisk == null || hDisk.IsInvalid)
                {
                    bool unbuf;
                    ownedHandle = OpenWriteHandle(diskPath, out unbuf);
                    if (ownedHandle.IsInvalid)
                    {
                        int openErr = Marshal.GetLastWin32Error();
                        ownedHandle.Dispose();
                        throw new Win32Exception(openErr, "Cannot open " + diskPath + " for IOCTL_DISK_SET_DRIVE_LAYOUT_EX.");
                    }
                    hDisk = ownedHandle;
                }

                ClearDiskReadOnlyAttribute(hDisk);

                // Read existing OS layout so untouched entries keep RewritePartition == 0
                byte[] curBuf = new byte[65536];
                uint curRet;
                bool hadCurrent = DeviceIoControl(hDisk, IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 0, curBuf, (uint)curBuf.Length, out curRet, IntPtr.Zero) && curRet >= 48;

                if (desiredDisk.PartitionStyle == PartitionTableStyle.GPT)
                {
                    byte[] setBuf = BuildGptDriveLayoutExBuffer(desiredDisk, hadCurrent ? curBuf : null, hadCurrent ? (int)curRet : 0);
                    uint outRet;
                    if (!DeviceIoControl(hDisk, IOCTL_DISK_SET_DRIVE_LAYOUT_EX, setBuf, (uint)setBuf.Length, null, 0, out outRet, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        throw new Win32Exception(err, "IOCTL_DISK_SET_DRIVE_LAYOUT_EX (GPT) failed on " + diskPath + " (Win32 error " + err + ").");
                    }
                    FlushFileBuffers(hDisk);
                    DeviceIoControl(hDisk, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out outRet, IntPtr.Zero);
                }
                else if (desiredDisk.PartitionStyle == PartitionTableStyle.MBR)
                {
                    // Enforce 32-bit MBR LBA ceiling before touching hardware
                    MbrEbrCodec.ValidateMbrBounds(desiredDisk);

                    bool hasLogicals = desiredDisk.Partitions.Any(p => p.IsLogical);
                    byte[] setBuf = MbrEbrCodec.BuildWin32DriveLayoutExBuffer(desiredDisk, hadCurrent ? curBuf : null, hadCurrent ? (int)curRet : 0);
                    uint outRet;
                    if (!DeviceIoControl(hDisk, IOCTL_DISK_SET_DRIVE_LAYOUT_EX, setBuf, (uint)setBuf.Length, null, 0, out outRet, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (hasLogicals)
                        {
                            // Write exact spec-compliant MBR + EBR chain directly and notify partmgr.sys
                            MbrEbrCodec.WriteMbrAndEbrChainToPhysical(desiredDisk, activeSession);
                            DeviceIoControl(hDisk, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out outRet, IntPtr.Zero);
                            return;
                        }
                        throw new Win32Exception(err, "IOCTL_DISK_SET_DRIVE_LAYOUT_EX (MBR) failed on " + diskPath + " (Win32 error " + err + ").");
                    }

                    FlushFileBuffers(hDisk);
                    DeviceIoControl(hDisk, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out outRet, IntPtr.Zero);
                }
            }
            finally
            {
                if (ownedHandle != null)
                    ownedHandle.Dispose();
            }
        }

        private static byte[] BuildGptDriveLayoutExBuffer(DiskInfo desired, byte[] curBuf, int curLen)
        {
            int curStyle = (curBuf != null && curLen >= 48) ? BitConverter.ToInt32(curBuf, 0) : -1;
            var curByGuid = new Dictionary<Guid, int>();
            if (curStyle == 1)
            {
                int curCount = BitConverter.ToInt32(curBuf, 4);
                for (int i = 0; i < curCount; i++)
                {
                    int off = 48 + i * 144;
                    if (off + 144 > curLen) break;
                    long pLen = BitConverter.ToInt64(curBuf, off + 16);
                    if (pLen <= 0) continue;
                    byte[] idB = new byte[16];
                    Array.Copy(curBuf, off + 48, idB, 0, 16);
                    Guid g = new Guid(idB);
                    if (g != Guid.Empty && !curByGuid.ContainsKey(g))
                        curByGuid[g] = off;
                }
            }

            var ordered = desired.Partitions
                .Where(p => !p.IsExtendedContainer && p.PartitionLength > 0)
                .OrderBy(p => p.StartingOffset)
                .ToList();

            int sec = Math.Max(512, desired.LogicalSectorSize);
            int maxParts = desired.MaxPartitions > 0 ? desired.MaxPartitions : 128;
            long firstUsableBytes = desired.UsableFirstOffset;
            long lastUsableBytes = desired.UsableLastOffset;
            long usableLen = Math.Max(0L, lastUsableBytes - firstUsableBytes + sec);

            Guid diskGuid = desired.GptDiskGuid != Guid.Empty ? desired.GptDiskGuid : Guid.NewGuid();
            desired.GptDiskGuid = diskGuid;

            byte[] buf = new byte[48 + ordered.Count * 144];
            BitConverter.GetBytes(1).CopyTo(buf, 0); // PARTITION_STYLE_GPT = 1
            BitConverter.GetBytes(ordered.Count).CopyTo(buf, 4);
            diskGuid.ToByteArray().CopyTo(buf, 8);
            BitConverter.GetBytes(firstUsableBytes).CopyTo(buf, 24);
            BitConverter.GetBytes(usableLen).CopyTo(buf, 32);
            BitConverter.GetBytes(maxParts).CopyTo(buf, 40);

            bool styleChanged = (curStyle != 1);

            for (int i = 0; i < ordered.Count; i++)
            {
                PartitionEntry p = ordered[i];
                if (p.GptTypeGuid == Guid.Empty)
                    p.GptTypeGuid = GptPartitionTypeGuids.BasicData;
                if (p.GptPartitionGuid == Guid.Empty)
                    p.GptPartitionGuid = p.PartitionInstanceId != Guid.Empty ? p.PartitionInstanceId : Guid.NewGuid();

                int off = 48 + i * 144;
                BitConverter.GetBytes(1).CopyTo(buf, off); // PartitionStyle = GPT
                BitConverter.GetBytes(p.StartingOffset).CopyTo(buf, off + 8);
                BitConverter.GetBytes(p.PartitionLength).CopyTo(buf, off + 16);
                BitConverter.GetBytes(i + 1).CopyTo(buf, off + 24);

                bool changed = styleChanged;
                int prevOff;
                if (!changed && curByGuid.TryGetValue(p.GptPartitionGuid, out prevOff))
                {
                    long prevStart = BitConverter.ToInt64(curBuf, prevOff + 8);
                    long prevLen = BitConverter.ToInt64(curBuf, prevOff + 16);
                    byte[] prevTypeB = new byte[16];
                    Array.Copy(curBuf, prevOff + 32, prevTypeB, 0, 16);
                    Guid prevType = new Guid(prevTypeB);
                    ulong prevAttrs = BitConverter.ToUInt64(curBuf, prevOff + 64);
                    string prevName = Encoding.Unicode.GetString(curBuf, prevOff + 72, 72).TrimEnd('\0');

                    if (prevStart != p.StartingOffset ||
                        prevLen != p.PartitionLength ||
                        prevType != p.GptTypeGuid ||
                        prevAttrs != p.GptAttributes ||
                        !string.Equals(prevName, p.PartitionName ?? string.Empty, StringComparison.Ordinal))
                    {
                        changed = true;
                    }
                }
                else
                {
                    changed = true;
                }

                buf[off + 28] = changed ? (byte)1 : (byte)0; // RewritePartition = 1 ONLY if added/modified
                p.GptTypeGuid.ToByteArray().CopyTo(buf, off + 32);
                p.GptPartitionGuid.ToByteArray().CopyTo(buf, off + 48);
                BitConverter.GetBytes(p.GptAttributes).CopyTo(buf, off + 64);

                string pName = p.PartitionName ?? string.Empty;
                if (pName.Length > 36) pName = pName.Substring(0, 36);
                byte[] nameBytes = Encoding.Unicode.GetBytes(pName);
                Array.Copy(nameBytes, 0, buf, off + 72, Math.Min(72, nameBytes.Length));
            }

            return buf;
        }

        public static bool TryFormatVolumeWithFmifs(
            string volumeRoot,
            string fileSystemName,
            string label,
            Action<int> onPercent,
            Action<string> onOutput,
            out string failureReason)
        {
            failureReason = string.Empty;
            if (string.IsNullOrEmpty(volumeRoot) || string.IsNullOrEmpty(fileSystemName))
            {
                failureReason = "Missing target volume path or filesystem name.";
                return false;
            }

            string root = volumeRoot.TrimEnd('\\') + "\\";
            uint dt = GetDriveType(root);
            uint primaryMedia = (dt == 2u) ? 0x0Bu : 0x0Cu;
            uint altMedia = (primaryMedia == 0x0Bu) ? 0x0Cu : 0x0Bu;

            string attemptErr;
            if (InvokeFmifsFormatEx(root, primaryMedia, fileSystemName, label, onPercent, onOutput, out attemptErr))
                return true;

            if (attemptErr.IndexOf("Unsupported filesystem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                attemptErr.IndexOf("Insufficient rights", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                failureReason = attemptErr;
                return false;
            }

            string altErr;
            if (InvokeFmifsFormatEx(root, altMedia, fileSystemName, label, onPercent, onOutput, out altErr))
                return true;

            failureReason = !string.IsNullOrEmpty(altErr) ? altErr : attemptErr;
            return false;
        }

        private static bool InvokeFmifsFormatEx(
            string root,
            uint mediaFlag,
            string fileSystemName,
            string label,
            Action<int> onPercent,
            Action<string> onOutput,
            out string failureReason)
        {
            failureReason = string.Empty;
            bool doneSeen = false;
            bool ok = false;
            string cbFailure = string.Empty;

            FmifsCallback cb = delegate(uint command, uint subAction, IntPtr actionInfo)
            {
                try
                {
                    if (command == 0u && actionInfo != IntPtr.Zero)
                    {
                        int pct = Marshal.ReadInt32(actionInfo);
                        if (onPercent != null) onPercent(pct);
                    }
                    else if (command == 6u)
                    {
                        cbFailure = "Insufficient rights (Administrator required).";
                    }
                    else if (command == 7u)
                    {
                        cbFailure = "Unsupported filesystem on this OS (" + fileSystemName + ").";
                    }
                    else if (command == 11u && actionInfo != IntPtr.Zero)
                    {
                        doneSeen = true;
                        ok = Marshal.ReadByte(actionInfo) != 0;
                    }
                    else if (command == 14u && actionInfo != IntPtr.Zero)
                    {
                        FmifsTextOutput txt = (FmifsTextOutput)Marshal.PtrToStructure(actionInfo, typeof(FmifsTextOutput));
                        if (txt.Output != IntPtr.Zero)
                        {
                            string line = Marshal.PtrToStringAnsi(txt.Output);
                            if (!string.IsNullOrEmpty(line))
                            {
                                string trimmed = line.Trim();
                                if (trimmed.Length > 0 && onOutput != null)
                                    onOutput(trimmed);
                            }
                        }
                    }
                    else if (command == 16u)
                    {
                        cbFailure = "Volume too small or too large for default cluster size.";
                    }
                }
                catch
                {
                }
                return true;
            };

            try
            {
                FormatEx(root, mediaFlag, fileSystemName, label ?? string.Empty, true, 0u, cb);
                GC.KeepAlive(cb);
                if (doneSeen && ok)
                    return true;
                failureReason = !string.IsNullOrEmpty(cbFailure)
                    ? cbFailure
                    : string.Format("fmifs.dll FormatEx declined ({0}, media=0x{1:X2}).", fileSystemName, mediaFlag);
                return false;
            }
            catch (Exception ex)
            {
                failureReason = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Runs native Windows <c>chkdsk.exe</c> against a mounted volume (<c>E:</c> or <c>\\?\Volume{GUID}</c>)
        /// in read-only verify mode by default, or <c>/F /X</c> repair mode when <paramref name="repairErrors"/> is true.
        /// </summary>
        public static bool RunNativeChkdskOnVolume(
            string driveLetterOrVolumeGuid,
            bool repairErrors,
            Func<bool> isCancelled,
            Action<string> onOutput,
            out string summaryReport)
        {
            summaryReport = string.Empty;
            if (string.IsNullOrEmpty(driveLetterOrVolumeGuid))
            {
                summaryReport = "No mounted Windows volume path available for chkdsk.";
                return false;
            }

            string target = driveLetterOrVolumeGuid.Trim().TrimEnd('\\');
            string args = repairErrors ? (target + " /F /X") : target;

            string chkdskExe = Path.Combine(Environment.SystemDirectory, "chkdsk.exe");
            if (!File.Exists(chkdskExe))
                chkdskExe = "chkdsk.exe";

            var sb = new StringBuilder();
            var psi = new ProcessStartInfo
            {
                FileName = chkdskExe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (Process proc = new Process())
            {
                proc.StartInfo = psi;
                proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        string line = e.Data.Trim();
                        if (line.Length > 0)
                        {
                            lock (sb) { sb.AppendLine(line); }
                            if (onOutput != null) onOutput(line);
                        }
                    }
                };
                proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        string line = e.Data.Trim();
                        if (line.Length > 0)
                        {
                            lock (sb) { sb.AppendLine(line); }
                            if (onOutput != null) onOutput(line);
                        }
                    }
                };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                while (!proc.WaitForExit(200))
                {
                    if (!repairErrors && isCancelled != null && isCancelled())
                    {
                        try { proc.Kill(); } catch { }
                        throw new OperationCanceledException("Check operation cancelled by user.");
                    }
                }
                proc.WaitForExit();

                lock (sb)
                {
                    summaryReport = sb.ToString().Trim();
                }

                // chkdsk exit codes: 0 = no errors; 1 = errors found and fixed (when /F used); 2 = cleanup; 3 = errors found / could not fix
                if (proc.ExitCode == 0 || (repairErrors && proc.ExitCode == 1))
                    return true;

                return false;
            }
        }

        /// <summary>
        /// Writes sector-aligned buffers to a physical disk under an exclusive <see cref="PhysicalRawSession"/>.
        /// Note: only passes <c>allowDestructiveForceDismount: false</c> by default so open files on
        /// non-destructive paths never suffer silent forced dismount.
        /// </summary>
        public static void WriteRawDiskSectors(string devicePath, int diskNumber, long byteOffset, byte[] data, int sectorSize)
        {
            WriteRawDiskSectors(devicePath, diskNumber, byteOffset, data, sectorSize, false);
        }

        public static void WriteRawDiskSectors(
            string devicePath,
            int diskNumber,
            long byteOffset,
            byte[] data,
            int sectorSize,
            bool allowDestructiveForceDismount)
        {
            if (data == null || data.Length == 0)
                return;

            using (var session = new PhysicalRawSession(
                diskNumber,
                devicePath,
                sectorSize,
                byteOffset,
                data.Length,
                byteOffset,
                data.Length,
                allowDestructiveForceDismount: allowDestructiveForceDismount,
                removeDriveLettersOnLocked: false))
            {
                session.WriteAt(byteOffset, data);
                session.Flush();
            }
        }

        // =========================================================================
        // VirtDisk VHD / VHDX OS Loopback Attach & Detach
        // =========================================================================

        public static bool AttachVirtualDiskLoopback(
            string imagePath,
            bool readOnly,
            bool suppressDriveLetters,
            out string physicalDrivePath,
            out int diskNumber,
            out string errorMessage)
        {
            physicalDrivePath = string.Empty;
            diskNumber = -1;
            errorMessage = string.Empty;

            if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
            {
                errorMessage = "Virtual disk file not found.";
                return false;
            }
            if (!IsWindows7OrNewer)
            {
                errorMessage = "VHD/VHDX OS loopback attach requires Windows 7 or newer (virtdisk.dll). You can still open and edit .img and Fixed .vhd files directly.";
                return false;
            }
            if (!IsAdministrator())
            {
                errorMessage = "Administrator privileges are required to attach VHD/VHDX loopback disks via virtdisk.dll.";
                return false;
            }

            try
            {
                return AttachVirtualDiskLoopbackNative(imagePath, readOnly, suppressDriveLetters, out physicalDrivePath, out diskNumber, out errorMessage);
            }
            catch (DllNotFoundException)
            {
                errorMessage = "virtdisk.dll is not available on this Windows version (requires Windows 7 or newer).";
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                errorMessage = "Required virtdisk.dll entry points are not available on this Windows version.";
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AttachVirtualDiskLoopbackNative(
            string imagePath,
            bool readOnly,
            bool suppressDriveLetters,
            out string physicalDrivePath,
            out int diskNumber,
            out string errorMessage)
        {
            physicalDrivePath = string.Empty;
            diskNumber = -1;
            errorMessage = string.Empty;

            string ext = (Path.GetExtension(imagePath) ?? string.Empty).ToLowerInvariant();
            VIRTUAL_STORAGE_TYPE vst = new VIRTUAL_STORAGE_TYPE
            {
                DeviceId = ext == ".vhdx" ? VIRTUAL_STORAGE_TYPE_DEVICE_VHDX
                    : (ext == ".vhd" ? VIRTUAL_STORAGE_TYPE_DEVICE_VHD : VIRTUAL_STORAGE_TYPE_DEVICE_UNKNOWN),
                VendorId = VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT
            };

            OPEN_VIRTUAL_DISK_PARAMETERS_V1 openParams = new OPEN_VIRTUAL_DISK_PARAMETERS_V1
            {
                Version = 1,
                RWDepth = 1
            };

            uint access = (readOnly ? VIRTUAL_DISK_ACCESS_ATTACH_RO : VIRTUAL_DISK_ACCESS_ATTACH_RW) | VIRTUAL_DISK_ACCESS_GET_INFO;
            SafeFileHandle hVhd;
            uint rc = OpenVirtualDisk(ref vst, Path.GetFullPath(imagePath), access, 0u, ref openParams, out hVhd);
            if (rc != 0 || hVhd == null || hVhd.IsInvalid)
            {
                if (hVhd != null) hVhd.Dispose();
                errorMessage = string.Format("OpenVirtualDisk failed (Win32 error {0}).", rc);
                return false;
            }

            using (hVhd)
            {
                ATTACH_VIRTUAL_DISK_PARAMETERS_V1 attachParams = new ATTACH_VIRTUAL_DISK_PARAMETERS_V1
                {
                    Version = 1,
                    Reserved = 0
                };
                uint flags = ATTACH_VIRTUAL_DISK_FLAG_PERMANENT_LIFETIME;
                if (readOnly) flags |= ATTACH_VIRTUAL_DISK_FLAG_READ_ONLY;
                if (suppressDriveLetters) flags |= ATTACH_VIRTUAL_DISK_FLAG_NO_DRIVE_LETTER;

                rc = AttachVirtualDisk(hVhd, IntPtr.Zero, flags, 0u, ref attachParams, IntPtr.Zero);
                // ERROR_SHARING_VIOLATION (32) or VHD already attached -> still query physical path if attached
                if (rc != 0 && rc != 32u)
                {
                    errorMessage = string.Format("AttachVirtualDisk failed (Win32 error {0}).", rc);
                    return false;
                }

                uint pathBytes = 520u;
                StringBuilder sbPath = new StringBuilder(260);
                rc = GetVirtualDiskPhysicalPath(hVhd, ref pathBytes, sbPath);
                if (rc != 0)
                {
                    errorMessage = string.Format("GetVirtualDiskPhysicalPath failed (Win32 error {0}).", rc);
                    return false;
                }

                physicalDrivePath = sbPath.ToString().Trim();
                diskNumber = ExtractDiskNumber(physicalDrivePath);
                return diskNumber >= 0;
            }
        }

        public static bool DetachVirtualDiskLoopback(string imagePath, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
            {
                errorMessage = "Virtual disk file not found.";
                return false;
            }
            if (!IsWindows7OrNewer)
            {
                errorMessage = "VHD/VHDX OS loopback detach requires Windows 7 or newer (virtdisk.dll).";
                return false;
            }
            if (!IsAdministrator())
            {
                errorMessage = "Administrator privileges are required to detach VHD/VHDX loopback disks.";
                return false;
            }

            try
            {
                return DetachVirtualDiskLoopbackNative(imagePath, out errorMessage);
            }
            catch (DllNotFoundException)
            {
                errorMessage = "virtdisk.dll is not available on this Windows version (requires Windows 7 or newer).";
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                errorMessage = "Required virtdisk.dll entry points are not available on this Windows version.";
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool DetachVirtualDiskLoopbackNative(string imagePath, out string errorMessage)
        {
            errorMessage = string.Empty;

            string ext = (Path.GetExtension(imagePath) ?? string.Empty).ToLowerInvariant();
            VIRTUAL_STORAGE_TYPE vst = new VIRTUAL_STORAGE_TYPE
            {
                DeviceId = ext == ".vhdx" ? VIRTUAL_STORAGE_TYPE_DEVICE_VHDX
                    : (ext == ".vhd" ? VIRTUAL_STORAGE_TYPE_DEVICE_VHD : VIRTUAL_STORAGE_TYPE_DEVICE_UNKNOWN),
                VendorId = VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT
            };

            OPEN_VIRTUAL_DISK_PARAMETERS_V1 openParams = new OPEN_VIRTUAL_DISK_PARAMETERS_V1
            {
                Version = 1,
                RWDepth = 1
            };

            SafeFileHandle hVhd;
            uint rc = OpenVirtualDisk(ref vst, Path.GetFullPath(imagePath), VIRTUAL_DISK_ACCESS_DETACH, 0u, ref openParams, out hVhd);
            if (rc != 0 || hVhd == null || hVhd.IsInvalid)
            {
                if (hVhd != null) hVhd.Dispose();
                errorMessage = string.Format("OpenVirtualDisk(DETACH) failed (Win32 error {0}).", rc);
                return false;
            }

            using (hVhd)
            {
                rc = DetachVirtualDisk(hVhd, 0u, 0u);
                if (rc != 0 && rc != 1168u) // ERROR_NOT_FOUND = already detached
                {
                    errorMessage = string.Format("DetachVirtualDisk failed (Win32 error {0}).", rc);
                    return false;
                }
                return true;
            }
        }

        private static bool IsWindowsNativeFileSystem(FileSystemType fs)
        {
            switch (fs)
            {
                case FileSystemType.NTFS:
                case FileSystemType.WindowsRecovery:
                case FileSystemType.FAT32:
                case FileSystemType.EfiSystem:
                case FileSystemType.FAT16:
                case FileSystemType.exFAT:
                case FileSystemType.ReFS:
                case FileSystemType.BitLocker:
                case FileSystemType.RAW:
                    return true;
                default:
                    return false;
            }
        }

        public static FileSystemType ParseWindowsFsName(string fsName, FileSystemType fallback)
        {
            if (string.IsNullOrEmpty(fsName)) return fallback;
            string upper = fsName.Trim().ToUpperInvariant();
            if (upper == "NTFS") return fallback == FileSystemType.WindowsRecovery ? FileSystemType.WindowsRecovery : FileSystemType.NTFS;
            if (upper == "FAT32") return fallback == FileSystemType.EfiSystem ? FileSystemType.EfiSystem : FileSystemType.FAT32;
            if (upper == "FAT") return FileSystemType.FAT16;
            if (upper == "EXFAT") return FileSystemType.exFAT;
            if (upper == "REFS") return FileSystemType.ReFS;
            if (upper == "APFS") return FileSystemType.APFS;
            if (upper == "HFS+" || upper == "HFSPLUS" || upper == "HFSX") return FileSystemType.HFSPlus;
            if (upper == "HFS") return FileSystemType.HFS;
            return fallback;
        }

        public static FileSystemType GuessFsFromMbrType(byte mbrType)
        {
            switch (mbrType)
            {
                case 0x07:
                case 0x17: return FileSystemType.NTFS;
                case 0x0B:
                case 0x0C:
                case 0x1B:
                case 0x1C: return FileSystemType.FAT32;
                case 0x04:
                case 0x06:
                case 0x0E:
                case 0x14:
                case 0x16:
                case 0x1E: return FileSystemType.FAT16;
                case 0x05:
                case 0x0F:
                case 0x85: return FileSystemType.Extended;
                case 0x82: return FileSystemType.LinuxSwap;
                case 0x83: return FileSystemType.Ext4;
                case 0x8E: return FileSystemType.LVM2;
                case 0xBF: return FileSystemType.ZFS;
                case 0xCD: return FileSystemType.ISO9660;
                case 0xA8: return FileSystemType.HFS;
                case 0xAB:
                case 0xAF: return FileSystemType.HFSPlus;
                case 0xEF: return FileSystemType.EfiSystem;
                case 0x27: return FileSystemType.WindowsRecovery;
                default: return FileSystemType.RAW;
            }
        }

        public static FileSystemType GuessFsFromGptType(Guid typeGuid)
        {
            if (typeGuid == GptPartitionTypeGuids.EfiSystem) return FileSystemType.EfiSystem;
            if (typeGuid == GptPartitionTypeGuids.MicrosoftReserved) return FileSystemType.MicrosoftReserved;
            if (typeGuid == GptPartitionTypeGuids.WindowsRecovery) return FileSystemType.WindowsRecovery;
            if (typeGuid == GptPartitionTypeGuids.LinuxSwap) return FileSystemType.LinuxSwap;
            if (typeGuid == GptPartitionTypeGuids.LinuxLvm) return FileSystemType.LVM2;
            if (typeGuid == GptPartitionTypeGuids.ZfsMember) return FileSystemType.ZFS;
            if (typeGuid == GptPartitionTypeGuids.LinuxFilesystem) return FileSystemType.Ext4;
            if (typeGuid == GptPartitionTypeGuids.AppleApfs) return FileSystemType.APFS;
            if (typeGuid == GptPartitionTypeGuids.AppleHfs ||
                typeGuid == GptPartitionTypeGuids.AppleBoot ||
                typeGuid == GptPartitionTypeGuids.AppleCoreStorage ||
                typeGuid == GptPartitionTypeGuids.AppleRaid) return FileSystemType.HFSPlus;
            if (typeGuid == GptPartitionTypeGuids.AppleUfs) return FileSystemType.HFS;
            return FileSystemType.RAW;
        }

        public static string FormatGptFlags(Guid typeGuid, ulong attrs)
        {
            var flags = new List<string>();
            if (typeGuid == GptPartitionTypeGuids.EfiSystem)
            {
                flags.Add("boot");
                flags.Add("esp");
            }
            if (typeGuid == GptPartitionTypeGuids.MicrosoftReserved)
                flags.Add("msftres");
            if (typeGuid == GptPartitionTypeGuids.WindowsRecovery)
                flags.Add("diag");
            if (typeGuid == GptPartitionTypeGuids.BasicData)
                flags.Add("msftdata");
            if (typeGuid == GptPartitionTypeGuids.AppleApfs)
                flags.Add("apfs");
            if (typeGuid == GptPartitionTypeGuids.AppleHfs || typeGuid == GptPartitionTypeGuids.AppleCoreStorage)
                flags.Add("apple_hfs");
            if (typeGuid == GptPartitionTypeGuids.AppleBoot)
                flags.Add("apple_boot");
            if ((attrs & 0x1UL) != 0) flags.Add("required");
            if ((attrs & 0x4UL) != 0) flags.Add("legacy_boot");
            if ((attrs & GPT_BASIC_DATA_ATTRIBUTE_READ_ONLY) != 0) flags.Add("readonly");
            if ((attrs & GPT_BASIC_DATA_ATTRIBUTE_HIDDEN) != 0) flags.Add("hidden");
            if ((attrs & GPT_BASIC_DATA_ATTRIBUTE_NO_DRIVE_LETTER) != 0) flags.Add("no_automount");
            return string.Join(", ", flags.ToArray());
        }

        private static string ReadAsciiZ(byte[] buf, int offset)
        {
            if (offset <= 0 || offset >= buf.Length) return string.Empty;
            int end = offset;
            while (end < buf.Length && buf[end] != 0) end++;
            return Encoding.ASCII.GetString(buf, offset, end - offset).Trim();
        }

        private static string MapBusType(byte bus)
        {
            switch (bus)
            {
                case 1: return "SCSI";
                case 2: return "ATAPI";
                case 3: return "ATA";
                case 7: return "USB";
                case 8: return "RAID";
                case 10: return "SAS";
                case 11: return "SATA";
                case 12: return "SD";
                case 13: return "MMC";
                case 14: return "Virtual";
                case 15: return "File-Backed Virtual";
                case 17: return "NVMe";
                default: return string.Format("BusType({0})", bus);
            }
        }

        /// <summary>
        /// RAII Exclusive Storage Session: acquires and holds <c>FSCTL_LOCK_VOLUME</c> + <c>FSCTL_DISMOUNT_VOLUME</c>
        /// open for the **entire** duration of a physical partition/disk operation.
        /// Queries Windows Restart Manager (<c>rstrtmgr.dll</c>) to report exact locking PIDs on lock failure,
        /// and **never** force-dismounts without <c>FSCTL_LOCK_VOLUME</c> unless <c>allowDestructiveForceDismount</c>
        /// is explicitly enabled for confirmed destructive operations (<c>Delete</c>, <c>Wipe</c>, <c>Format</c>, <c>CreatePartitionTable</c>).
        /// </summary>
        public sealed class PhysicalRawSession : IDisposable
        {
            private readonly int _diskNumber;
            private readonly string _devicePath;
            private readonly int _sectorSize;
            private readonly bool _allowDestructiveForceDismount;
            private readonly List<VolumeMapping> _lockedMappings = new List<VolumeMapping>();
            private readonly List<SafeFileHandle> _heldHandles = new List<SafeFileHandle>();
            private readonly List<bool> _heldLocked = new List<bool>();
            private readonly List<string> _heldTargets = new List<string>();
            private bool _volumesOfflined;
            private bool _restoreOnlineOnDispose = true;
            private SafeFileHandle _hDisk;

            public string OriginalDriveLetter { get; private set; }
            public string OriginalVolumeGuidPath { get; private set; }
            public SafeFileHandle DiskHandle { get { return _hDisk; } }
            public int LogicalSectorSize { get { return _sectorSize; } }

            public PhysicalRawSession(
                int diskNumber,
                string devicePath,
                int sectorSize,
                long oldStart,
                long oldLen,
                long newStart,
                long newLen,
                bool allowDestructiveForceDismount = false,
                bool removeDriveLettersOnLocked = false)
            {
                _diskNumber = diskNumber;
                _devicePath = !string.IsNullOrEmpty(devicePath) ? devicePath : (@"\\.\PhysicalDrive" + diskNumber);
                _sectorSize = Math.Max(512, sectorSize);
                _allowDestructiveForceDismount = allowDestructiveForceDismount;
                OriginalDriveLetter = string.Empty;
                OriginalVolumeGuidPath = string.Empty;

                if (!IsAdministrator())
                    throw new UnauthorizedAccessException("Administrator privileges are required for exclusive physical disk access.");

                ClearDiskAndPartitionWriteProtection(_devicePath, diskNumber, oldStart);

                long minStart = Math.Min(oldStart, newStart);
                long maxEnd = Math.Max(oldStart + Math.Max(0L, oldLen), newStart + Math.Max(0L, newLen));
                var allVols = DiscoverVolumeMappings();

                try
                {
                    for (int i = 0; i < allVols.Count; i++)
                    {
                        VolumeMapping vm = allVols[i];
                        if (vm.DiskNumber != diskNumber) continue;

                        if (vm.StartOffset == oldStart)
                        {
                            if (string.IsNullOrEmpty(OriginalDriveLetter) && !string.IsNullOrEmpty(vm.DriveLetter))
                                OriginalDriveLetter = vm.DriveLetter;
                            if (string.IsNullOrEmpty(OriginalVolumeGuidPath) && !string.IsNullOrEmpty(vm.VolumeGuidPath))
                                OriginalVolumeGuidPath = vm.VolumeGuidPath;
                        }

                        bool overlaps = vm.StartOffset < maxEnd && (vm.StartOffset + vm.ExtentLength) > minStart;
                        if (!overlaps && vm.StartOffset != 0L) continue;

                        string target = !string.IsNullOrEmpty(vm.VolumeGuidPath)
                            ? vm.VolumeGuidPath.TrimEnd('\\')
                            : (!string.IsNullOrEmpty(vm.DriveLetter) ? @"\\.\" + vm.DriveLetter.TrimEnd('\\') : string.Empty);
                        if (string.IsNullOrEmpty(target) || _heldTargets.Contains(target))
                            continue;

                        if (removeDriveLettersOnLocked && !string.IsNullOrEmpty(vm.DriveLetter))
                        {
                            DeleteVolumeMountPoint(vm.DriveLetter.TrimEnd('\\') + "\\");
                        }

                        bool unbuf;
                        SafeFileHandle hVol = OpenWriteHandle(target, out unbuf);
                        if (hVol.IsInvalid)
                        {
                            int openErr = Marshal.GetLastWin32Error();
                            hVol.Dispose();
                            string holders = FormatLockHolders(vm);
                            throw new InvalidOperationException(string.Format(
                                "Cannot open volume {0} exclusively (Win32 error {1}).{2} Close any programs using this drive and retry.",
                                !string.IsNullOrEmpty(vm.DriveLetter) ? vm.DriveLetter : target, openErr, holders));
                        }

                        uint ret;
                        DeviceIoControl(hVol, FSCTL_ALLOW_EXTENDED_DASD_IO, null, 0, null, 0, out ret, IntPtr.Zero);

                        bool locked = false;
                        for (int attempt = 0; attempt < 6; attempt++)
                        {
                            if (DeviceIoControl(hVol, FSCTL_LOCK_VOLUME, null, 0, null, 0, out ret, IntPtr.Zero))
                            {
                                locked = true;
                                break;
                            }
                            System.Threading.Thread.Sleep(120);
                        }

                        if (!locked)
                        {
                            int lockErr = Marshal.GetLastWin32Error();
                            if (!_allowDestructiveForceDismount)
                            {
                                hVol.Dispose();
                                string holders = FormatLockHolders(vm);
                                throw new InvalidOperationException(string.Format(
                                    "Cannot acquire exclusive FSCTL_LOCK_VOLUME on {0} (Win32 error {1}).{2} Non-destructive operations refuse forced dismount to prevent data loss.",
                                    !string.IsNullOrEmpty(vm.DriveLetter) ? vm.DriveLetter : target, lockErr, holders));
                            }

                            // Confirmed destructive operation ONLY (e.g. CDFS / RAW isohybrid wipe/delete/format)
                            DeviceIoControl(hVol, FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out ret, IntPtr.Zero);
                            if (DeviceIoControl(hVol, IOCTL_VOLUME_OFFLINE, null, 0, null, 0, out ret, IntPtr.Zero))
                                _volumesOfflined = true;

                            _lockedMappings.Add(vm);
                            _heldHandles.Add(hVol);
                            _heldLocked.Add(false);
                            _heldTargets.Add(target);
                            continue;
                        }

                        DeviceIoControl(hVol, FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out ret, IntPtr.Zero);
                        _lockedMappings.Add(vm);
                        _heldHandles.Add(hVol);
                        _heldLocked.Add(true);
                        _heldTargets.Add(target);
                    }

                    bool diskUnbuf;
                    _hDisk = OpenWriteHandle(_devicePath, out diskUnbuf);
                    if (_hDisk.IsInvalid)
                    {
                        int dErr = Marshal.GetLastWin32Error();
                        _hDisk.Dispose();
                        _hDisk = null;
                        throw new Win32Exception(dErr, "Cannot open physical drive " + _devicePath + " for raw access.");
                    }

                    ClearDiskReadOnlyAttribute(_hDisk);
                    uint dasdRet;
                    DeviceIoControl(_hDisk, FSCTL_ALLOW_EXTENDED_DASD_IO, null, 0, null, 0, out dasdRet, IntPtr.Zero);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            private static string FormatLockHolders(VolumeMapping vm)
            {
                if (vm == null || string.IsNullOrEmpty(vm.DriveLetter))
                    return string.Empty;
                List<string> procs = QueryLockingProcessesForVolume(vm.DriveLetter);
                if (procs.Count == 0)
                    return string.Empty;
                return " Locking processes: [" + string.Join(", ", procs.ToArray()) + "].";
            }

            public void LeaveVolumesOfflineOnDispose()
            {
                _restoreOnlineOnDispose = false;
            }

            /// <summary>
            /// Pre-zeroes the leading and trailing 64 KiB of an unallocated target region via the disk handle
            /// *before* creating an MBR/GPT partition entry so Windows Automount never mounts stale superblocks.
            /// </summary>
            public void PreZeroUnallocatedEdges(long regionStart, long regionLength)
            {
                if (regionLength <= 0)
                    return;

                int wipeBlock = 65536;
                long headLen = Math.Min(regionLength, wipeBlock);
                headLen = (headLen / _sectorSize) * _sectorSize;
                if (headLen > 0)
                    WriteAt(regionStart, new byte[(int)headLen]);

                if (regionLength > wipeBlock * 2)
                {
                    long tailStart = regionStart + regionLength - wipeBlock;
                    tailStart = (tailStart / _sectorSize) * _sectorSize;
                    long tailLen = (regionStart + regionLength) - tailStart;
                    tailLen = (tailLen / _sectorSize) * _sectorSize;
                    if (tailLen > 0 && tailStart > regionStart + headLen)
                        WriteAt(tailStart, new byte[(int)tailLen]);
                }
                Flush();
            }

            public byte[] ReadAt(long diskOffset, int length)
            {
                if (length <= 0) return new byte[0];
                byte[] result = new byte[length];
                const int maxChunk = 4194304; // 4 MiB chunks
                int offset = 0;
                while (offset < length)
                {
                    int n = Math.Min(maxChunk, length - offset);
                    byte[] chunk;
                    int err;
                    if (!TryReadHandleAtOffset(_hDisk, diskOffset + offset, n, _sectorSize, out chunk, out err) || chunk == null || chunk.Length < n)
                        throw new Win32Exception(err, "PhysicalRawSession ReadAt failed at offset 0x" + (diskOffset + offset).ToString("X"));
                    Array.Copy(chunk, 0, result, offset, n);
                    offset += n;
                }
                return result;
            }

            public void WriteAt(long diskOffset, byte[] data)
            {
                if (data == null || data.Length == 0) return;
                const int maxChunk = 4194304; // 4 MiB chunks
                int pos = 0;
                while (pos < data.Length)
                {
                    int n = Math.Min(maxChunk, data.Length - pos);
                    byte[] chunk = data;
                    if (n != data.Length)
                    {
                        chunk = new byte[n];
                        Array.Copy(data, pos, chunk, 0, n);
                    }
                    WriteChunk(diskOffset + pos, chunk);
                    pos += n;
                }
            }

            private void WriteChunk(long diskOffset, byte[] data)
            {
                int err;
                if (TryWriteHandleAtOffset(_hDisk, diskOffset, data, _sectorSize, out err))
                    return;

                for (int i = 0; i < _lockedMappings.Count; i++)
                {
                    VolumeMapping vm = _lockedMappings[i];
                    if ((_heldLocked[i] || _allowDestructiveForceDismount) &&
                        diskOffset >= vm.StartOffset &&
                        diskOffset + data.Length <= vm.StartOffset + vm.ExtentLength)
                    {
                        int vErr;
                        if (TryWriteHandleAtOffset(_heldHandles[i], diskOffset - vm.StartOffset, data, _sectorSize, out vErr))
                            return;
                    }
                }

                // Offline ALREADY-LOCKED (or confirmed destructive) volumes to satisfy fvevol/volmgr write filters
                if (!_volumesOfflined && _heldHandles.Count > 0)
                {
                    for (int i = 0; i < _heldHandles.Count; i++)
                    {
                        if (_heldHandles[i] != null && !_heldHandles[i].IsInvalid && (_heldLocked[i] || _allowDestructiveForceDismount))
                        {
                            uint oRet;
                            DeviceIoControl(_heldHandles[i], IOCTL_VOLUME_OFFLINE, null, 0, null, 0, out oRet, IntPtr.Zero);
                        }
                    }
                    _volumesOfflined = true;
                    if (TryWriteHandleAtOffset(_hDisk, diskOffset, data, _sectorSize, out err))
                        return;
                }

                throw new Win32Exception(err, "PhysicalRawSession WriteAt failed at offset 0x" + diskOffset.ToString("X"));
            }

            public void Flush()
            {
                if (_hDisk != null && !_hDisk.IsInvalid)
                    FlushFileBuffers(_hDisk);
            }

            public void Dispose()
            {
                try
                {
                    if (_hDisk != null && !_hDisk.IsInvalid)
                        FlushFileBuffers(_hDisk);
                }
                catch { }

                if (_hDisk != null)
                {
                    try { _hDisk.Dispose(); } catch { }
                    _hDisk = null;
                }

                for (int i = 0; i < _heldHandles.Count; i++)
                {
                    SafeFileHandle h = _heldHandles[i];
                    if (h == null || h.IsInvalid) continue;
                    try
                    {
                        if (_volumesOfflined && _restoreOnlineOnDispose)
                        {
                            uint retOn;
                            DeviceIoControl(h, IOCTL_VOLUME_ONLINE, null, 0, null, 0, out retOn, IntPtr.Zero);
                        }
                        if (i < _heldLocked.Count && _heldLocked[i])
                        {
                            uint uRet;
                            DeviceIoControl(h, FSCTL_UNLOCK_VOLUME, null, 0, null, 0, out uRet, IntPtr.Zero);
                        }
                    }
                    catch { }
                    try { h.Dispose(); } catch { }
                }
                _heldHandles.Clear();
                _heldLocked.Clear();
                _heldTargets.Clear();
                _lockedMappings.Clear();

                NotifyDiskPropertiesUpdated(_devicePath);
            }
        }
    }
}
