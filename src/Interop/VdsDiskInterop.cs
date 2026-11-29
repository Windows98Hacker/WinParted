using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinParted.Interop
{
    /// <summary>
    /// Native Virtual Disk Service (VDS) COM interop for safe online volume shrink, extend,
    /// and unmovable-cluster (MFT, $Bitmap, pagefile, volsnap) reclaimable-space queries.
    /// Executes all COM calls on a dedicated MTA worker thread for WinForms STA safety.
    /// </summary>
    public static class VdsDiskInterop
    {
        private static readonly Guid CLSID_VdsLoader = new Guid("9C38ED61-D565-4728-AEEE-C80952F0ECDE");

        private const uint VDS_QUERY_SOFTWARE_PROVIDERS = 0x1;
        private const int VDS_OT_VOLUME = 11;

        [ComImport]
        [Guid("e0393303-90d4-4a97-ab71-e9b671ee2729")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsServiceLoader
        {
            [PreserveSig]
            int LoadService(
                [MarshalAs(UnmanagedType.LPWStr)] string pwszMachineName,
                out IVdsService ppService);
        }

        [ComImport]
        [Guid("0818a8ef-9ba9-40d8-a6f9-e22833cc771e")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsService
        {
            [PreserveSig]
            int IsServiceReady();

            [PreserveSig]
            int WaitForServiceReady();

            [PreserveSig]
            int GetProperties(IntPtr pServiceProp);

            [PreserveSig]
            int QueryProviders(uint masks, out IEnumVdsObject ppEnum);

            [PreserveSig]
            int QueryMaskedDisks(out IEnumVdsObject ppEnum);

            [PreserveSig]
            int QueryUnallocatedDisks(out IEnumVdsObject ppEnum);

            [PreserveSig]
            int GetObject(
                Guid ObjectId,
                int type,
                [MarshalAs(UnmanagedType.IUnknown)] out object ppObjectUnk);

            [PreserveSig]
            int QueryDriveLetters(char wcFirstLetter, uint count, IntPtr pDriveLetterPropArray);

            [PreserveSig]
            int QueryFileSystemTypes(out IntPtr ppFileSystemTypeProps, out int plNumberOfFileSystems);

            [PreserveSig]
            int Reenumerate();

            [PreserveSig]
            int Refresh();
        }

        [ComImport]
        [Guid("118610b7-8d94-4030-b5b8-500889788e4e")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumVdsObject
        {
            [PreserveSig]
            int Next(
                uint celt,
                [MarshalAs(UnmanagedType.IUnknown)] out object ppObject,
                out uint pcFetched);

            [PreserveSig]
            int Skip(uint celt);

            [PreserveSig]
            int Reset();

            [PreserveSig]
            int Clone(out IEnumVdsObject ppEnum);
        }

        [ComImport]
        [Guid("9aa58360-ce33-4f92-b658-ed24b14425b8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsSwProvider
        {
            [PreserveSig]
            int QueryPacks(out IEnumVdsObject ppEnum);

            [PreserveSig]
            int CreatePack(out IVdsPack ppPack);
        }

        [ComImport]
        [Guid("3b69d7f5-9d94-4648-91ca-79939ba263bf")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsPack
        {
            [PreserveSig]
            int GetProperties(IntPtr pPackProp);

            [PreserveSig]
            int GetProvider([MarshalAs(UnmanagedType.IUnknown)] out object ppProvider);

            [PreserveSig]
            int QueryVolumes(out IEnumVdsObject ppEnum);

            [PreserveSig]
            int QueryDisks(out IEnumVdsObject ppEnum);
        }

        [ComImport]
        [Guid("07e5c822-f00c-47a1-8fce-b244da56fd06")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsDisk
        {
            [PreserveSig]
            int GetProperties(IntPtr pDiskProperties);

            [PreserveSig]
            int GetPack(out IVdsPack ppPack);

            [PreserveSig]
            int GetIdentificationData(IntPtr pLunInfo);

            [PreserveSig]
            int QueryExtents(out IntPtr ppExtentArray, out int plNumberOfExtents);
        }

        [ComImport]
        [Guid("88306bb2-e71f-478c-86a2-79da200a0f11")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsVolume
        {
            [PreserveSig]
            int GetProperties(IntPtr pVolumeProperties);

            [PreserveSig]
            int GetPack(out IVdsPack ppPack);

            [PreserveSig]
            int QueryPlexes(out IEnumVdsObject ppEnum);

            [PreserveSig]
            int Extend(IntPtr pInputDiskArray, int lNumberOfDisks, out IVdsAsync ppAsync);

            [PreserveSig]
            int Shrink(ulong ullNumberOfBytesToRemove, out IVdsAsync ppAsync);
        }

        [ComImport]
        [Guid("d68168c9-82a2-4f85-b6e9-74707c49a58f")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsVolumeShrink
        {
            [PreserveSig]
            int QueryMaxReclaimableBytes(out ulong pullMaxNumberOfReclaimableBytes);

            [PreserveSig]
            int Shrink(
                ulong ullDesiredNumberOfReclaimableBytes,
                ulong ullMinNumberOfReclaimableBytes,
                out IVdsAsync ppAsync);
        }

        [ComImport]
        [Guid("d5d23b6d-5a55-4492-9889-397a3c2d2dbc")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVdsAsync
        {
            [PreserveSig]
            int Cancel();

            [PreserveSig]
            int Wait(out int pHrResult, IntPtr pAsyncOut);

            [PreserveSig]
            int QueryStatus(out int pHrResult, out uint pulPercentCompleted);
        }

        private sealed class MatchedExtentInfo
        {
            public Guid DiskId;
            public Guid VolumeId;
            public Guid PlexId;
            public uint MemberIdx;
            public ulong Offset;
            public ulong Size;
        }

        public static bool TryQueryMaxReclaimableBytes(
            int diskNumber,
            long partitionStartOffset,
            out long maxReclaimableBytes,
            out string failureReason)
        {
            long resultBytes = 0;
            string reason = string.Empty;
            bool ok = false;

            RunOnMtaThread(delegate
            {
                if (!Win32DiskInterop.IsAdministrator())
                {
                    reason = "Administrator privileges are required to query VDS shrink limits.";
                    return;
                }

                IVdsService service = null;
                object volObj = null;
                try
                {
                    service = ConnectVdsService(false, out reason);
                    if (service == null)
                        return;

                    MatchedExtentInfo match = FindVolumeExtent(service, diskNumber, partitionStartOffset, out reason);
                    if (match == null)
                        return;

                    int hr = service.GetObject(match.VolumeId, VDS_OT_VOLUME, out volObj);
                    if (hr < 0 || volObj == null)
                    {
                        reason = string.Format("VDS GetObject(Volume) failed (HRESULT 0x{0:X8}).", (uint)hr);
                        return;
                    }

                    IVdsVolumeShrink shrink = volObj as IVdsVolumeShrink;
                    if (shrink == null)
                    {
                        reason = "Volume does not expose IVdsVolumeShrink.";
                        return;
                    }

                    ulong reclaimable;
                    hr = shrink.QueryMaxReclaimableBytes(out reclaimable);
                    if (hr < 0)
                    {
                        reason = string.Format("VDS QueryMaxReclaimableBytes failed (HRESULT 0x{0:X8}).", (uint)hr);
                        return;
                    }

                    resultBytes = (long)reclaimable;
                    ok = true;
                }
                catch (Exception ex)
                {
                    reason = "VDS exception: " + ex.Message;
                }
                finally
                {
                    ReleaseComObject(volObj);
                    ReleaseComObject(service);
                }
            });

            maxReclaimableBytes = resultBytes;
            failureReason = reason;
            return ok;
        }

        public static bool ShrinkVolumeOnline(
            int diskNumber,
            long partitionStartOffset,
            long bytesToShrink,
            Action<int> onProgress,
            out long actualReclaimedBytes,
            out string failureReason)
        {
            long reclaimed = 0;
            string reason = string.Empty;
            bool ok = false;

            if (bytesToShrink <= 0)
            {
                actualReclaimedBytes = 0;
                failureReason = string.Empty;
                return true;
            }

            RunOnMtaThread(delegate
            {
                if (!Win32DiskInterop.IsAdministrator())
                {
                    reason = "Administrator privileges are required for online VDS volume shrink.";
                    return;
                }

                IVdsService service = null;
                object volObj = null;
                IVdsAsync asyncOp = null;
                try
                {
                    service = ConnectVdsService(true, out reason);
                    if (service == null)
                        return;

                    MatchedExtentInfo match = FindVolumeExtent(service, diskNumber, partitionStartOffset, out reason);
                    if (match == null)
                        return;

                    int hr = service.GetObject(match.VolumeId, VDS_OT_VOLUME, out volObj);
                    if (hr < 0 || volObj == null)
                    {
                        reason = string.Format("VDS GetObject(Volume) failed (HRESULT 0x{0:X8}).", (uint)hr);
                        return;
                    }

                    IVdsVolumeShrink shrink = volObj as IVdsVolumeShrink;
                    if (shrink != null)
                    {
                        ulong maxRec;
                        int qHr = shrink.QueryMaxReclaimableBytes(out maxRec);
                        if (qHr >= 0 && (ulong)bytesToShrink > maxRec)
                        {
                            reason = string.Format(
                                "Requested shrink ({0} MiB) exceeds VDS maximum reclaimable space ({1} MiB) constrained by unmovable system metadata or shadow copies.",
                                bytesToShrink / 1048576L,
                                (long)(maxRec / 1048576UL));
                            return;
                        }

                        hr = shrink.Shrink((ulong)bytesToShrink, (ulong)bytesToShrink, out asyncOp);
                    }
                    else
                    {
                        IVdsVolume vol = volObj as IVdsVolume;
                        if (vol == null)
                        {
                            reason = "Target volume does not support IVdsVolumeShrink or IVdsVolume.";
                            return;
                        }
                        hr = vol.Shrink((ulong)bytesToShrink, out asyncOp);
                    }

                    if (hr < 0 || asyncOp == null)
                    {
                        reason = string.Format("VDS Shrink initiation failed (HRESULT 0x{0:X8}).", (uint)hr);
                        return;
                    }

                    ulong svReclaimed;
                    if (!WaitVdsAsync(asyncOp, onProgress, out svReclaimed, out reason))
                        return;

                    reclaimed = svReclaimed > 0 ? (long)svReclaimed : bytesToShrink;
                    service.Refresh();
                    ok = true;
                }
                catch (Exception ex)
                {
                    reason = "VDS Shrink exception: " + ex.Message;
                }
                finally
                {
                    ReleaseComObject(asyncOp);
                    ReleaseComObject(volObj);
                    ReleaseComObject(service);
                }
            });

            actualReclaimedBytes = reclaimed;
            failureReason = reason;
            return ok;
        }

        public static bool ExtendVolumeOnline(
            int diskNumber,
            long partitionStartOffset,
            long additionalBytes,
            Action<int> onProgress,
            out string failureReason)
        {
            string reason = string.Empty;
            bool ok = false;

            if (additionalBytes <= 0)
            {
                failureReason = string.Empty;
                return true;
            }

            RunOnMtaThread(delegate
            {
                if (!Win32DiskInterop.IsAdministrator())
                {
                    reason = "Administrator privileges are required for online VDS volume extend.";
                    return;
                }

                IVdsService service = null;
                object volObj = null;
                IVdsAsync asyncOp = null;
                IntPtr inputDiskPtr = IntPtr.Zero;
                try
                {
                    service = ConnectVdsService(true, out reason);
                    if (service == null)
                        return;

                    MatchedExtentInfo match = FindVolumeExtent(service, diskNumber, partitionStartOffset, out reason);
                    if (match == null)
                        return;

                    int hr = service.GetObject(match.VolumeId, VDS_OT_VOLUME, out volObj);
                    if (hr < 0 || volObj == null)
                    {
                        reason = string.Format("VDS GetObject(Volume) failed (HRESULT 0x{0:X8}).", (uint)hr);
                        return;
                    }

                    IVdsVolume vol = volObj as IVdsVolume;
                    if (vol == null)
                    {
                        reason = "Target object does not implement IVdsVolume.";
                        return;
                    }

                    // VDS_INPUT_DISK (48 bytes under MIDL 8-byte packing on both x86 and x64):
                    // [0..15] diskId (GUID), [16..23] ullSize (ULONGLONG), [24..39] plexId (GUID), [40..43] memberIdx (ULONG), [44..47] pad
                    inputDiskPtr = Marshal.AllocCoTaskMem(48);
                    for (int z = 0; z < 48; z++)
                        Marshal.WriteByte(inputDiskPtr, z, 0);

                    byte[] diskGuidBytes = match.DiskId.ToByteArray();
                    Marshal.Copy(diskGuidBytes, 0, inputDiskPtr, 16);
                    Marshal.WriteInt64(inputDiskPtr, 16, additionalBytes);
                    byte[] plexGuidBytes = match.PlexId.ToByteArray();
                    Marshal.Copy(plexGuidBytes, 0, new IntPtr(inputDiskPtr.ToInt64() + 24), 16);
                    Marshal.WriteInt32(inputDiskPtr, 40, unchecked((int)match.MemberIdx));

                    hr = vol.Extend(inputDiskPtr, 1, out asyncOp);
                    if (hr < 0 || asyncOp == null)
                    {
                        reason = string.Format("VDS Extend initiation failed (HRESULT 0x{0:X8}).", (uint)hr);
                        return;
                    }

                    ulong dummy;
                    if (!WaitVdsAsync(asyncOp, onProgress, out dummy, out reason))
                        return;

                    service.Refresh();
                    ok = true;
                }
                catch (Exception ex)
                {
                    reason = "VDS Extend exception: " + ex.Message;
                }
                finally
                {
                    if (inputDiskPtr != IntPtr.Zero)
                        Marshal.FreeCoTaskMem(inputDiskPtr);
                    ReleaseComObject(asyncOp);
                    ReleaseComObject(volObj);
                    ReleaseComObject(service);
                }
            });

            failureReason = reason;
            return ok;
        }

        private static IVdsService ConnectVdsService(bool refreshTopology, out string reason)
        {
            reason = string.Empty;
            object loaderObj = null;
            try
            {
                Type loaderType = Type.GetTypeFromCLSID(CLSID_VdsLoader, false);
                if (loaderType == null)
                {
                    reason = "Virtual Disk Service (CLSID_VdsLoader) is not registered on this OS.";
                    return null;
                }

                loaderObj = Activator.CreateInstance(loaderType);
                IVdsServiceLoader loader = loaderObj as IVdsServiceLoader;
                if (loader == null)
                {
                    reason = "Failed to query IVdsServiceLoader.";
                    return null;
                }

                IVdsService service;
                int hr = loader.LoadService(null, out service);
                if (hr < 0 || service == null)
                {
                    reason = string.Format("IVdsServiceLoader.LoadService failed (HRESULT 0x{0:X8}).", (uint)hr);
                    return null;
                }

                hr = service.WaitForServiceReady();
                if (hr < 0)
                {
                    ReleaseComObject(service);
                    reason = string.Format("VDS WaitForServiceReady failed (HRESULT 0x{0:X8}).", (uint)hr);
                    return null;
                }

                if (refreshTopology)
                {
                    service.Reenumerate();
                    service.Refresh();
                }

                return service;
            }
            finally
            {
                ReleaseComObject(loaderObj);
            }
        }

        private static MatchedExtentInfo FindVolumeExtent(
            IVdsService service,
            int targetDiskNumber,
            long targetStartOffset,
            out string reason)
        {
            reason = string.Empty;
            IEnumVdsObject enumProviders = null;
            try
            {
                int hr = service.QueryProviders(VDS_QUERY_SOFTWARE_PROVIDERS, out enumProviders);
                if (hr < 0 || enumProviders == null)
                {
                    reason = string.Format("VDS QueryProviders failed (HRESULT 0x{0:X8}).", (uint)hr);
                    return null;
                }

                while (true)
                {
                    object provObj;
                    uint fetched;
                    if (enumProviders.Next(1, out provObj, out fetched) != 0 || fetched == 0 || provObj == null)
                        break;

                    try
                    {
                        IVdsSwProvider swProv = provObj as IVdsSwProvider;
                        if (swProv == null)
                            continue;

                        IEnumVdsObject enumPacks;
                        if (swProv.QueryPacks(out enumPacks) < 0 || enumPacks == null)
                            continue;

                        try
                        {
                            while (true)
                            {
                                object packObj;
                                uint packFetched;
                                if (enumPacks.Next(1, out packObj, out packFetched) != 0 || packFetched == 0 || packObj == null)
                                    break;

                                try
                                {
                                    IVdsPack pack = packObj as IVdsPack;
                                    if (pack == null)
                                        continue;

                                    IEnumVdsObject enumDisks;
                                    if (pack.QueryDisks(out enumDisks) < 0 || enumDisks == null)
                                        continue;

                                    try
                                    {
                                        while (true)
                                        {
                                            object diskObj;
                                            uint diskFetched;
                                            if (enumDisks.Next(1, out diskObj, out diskFetched) != 0 || diskFetched == 0 || diskObj == null)
                                                break;

                                            try
                                            {
                                                IVdsDisk vdsDisk = diskObj as IVdsDisk;
                                                if (vdsDisk == null)
                                                    continue;

                                                Guid vdsDiskId;
                                                int parsedDiskNum;
                                                if (!TryReadVdsDiskIdentity(vdsDisk, out vdsDiskId, out parsedDiskNum))
                                                    continue;
                                                if (parsedDiskNum != targetDiskNumber)
                                                    continue;

                                                MatchedExtentInfo ext = FindExtentOnVdsDisk(vdsDisk, vdsDiskId, targetStartOffset);
                                                if (ext != null)
                                                    return ext;
                                            }
                                            finally
                                            {
                                                ReleaseComObject(diskObj);
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        ReleaseComObject(enumDisks);
                                    }
                                }
                                finally
                                {
                                    ReleaseComObject(packObj);
                                }
                            }
                        }
                        finally
                        {
                            ReleaseComObject(enumPacks);
                        }
                    }
                    finally
                    {
                        ReleaseComObject(provObj);
                    }
                }
            }
            finally
            {
                ReleaseComObject(enumProviders);
            }

            reason = string.Format(
                "VDS could not locate an active basic volume on Disk {0} at exact byte offset 0x{1:X}.",
                targetDiskNumber, targetStartOffset);
            return null;
        }

        private static bool TryReadVdsDiskIdentity(IVdsDisk vdsDisk, out Guid diskId, out int diskNumber)
        {
            diskId = Guid.Empty;
            diskNumber = -1;

            // VDS_DISK_PROP under MIDL 8-byte packing:
            // [0..15] Guid id
            // [88 + 0*Ptr] pwszDiskAddress
            // [88 + 1*Ptr] pwszName (e.g. \\?\PhysicalDrive0)
            // [88 + 2*Ptr] pwszFriendlyName
            // [88 + 3*Ptr] pwszAdaptorName
            // [88 + 4*Ptr] pwszDevicePath
            IntPtr propBuf = Marshal.AllocCoTaskMem(256);
            try
            {
                for (int i = 0; i < 256; i++)
                    Marshal.WriteByte(propBuf, i, 0);

                int hr = vdsDisk.GetProperties(propBuf);
                if (hr < 0)
                    return false;

                byte[] guidBytes = new byte[16];
                Marshal.Copy(propBuf, guidBytes, 0, 16);
                diskId = new Guid(guidBytes);

                string diskName = string.Empty;
                for (int k = 0; k < 5; k++)
                {
                    IntPtr strPtr = Marshal.ReadIntPtr(propBuf, 88 + k * IntPtr.Size);
                    if (strPtr != IntPtr.Zero)
                    {
                        if (k == 1)
                            diskName = Marshal.PtrToStringUni(strPtr) ?? string.Empty;
                        Marshal.FreeCoTaskMem(strPtr);
                    }
                }

                int idx = diskName.IndexOf("PhysicalDrive", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string tail = diskName.Substring(idx + "PhysicalDrive".Length).Trim();
                    int num;
                    if (int.TryParse(tail, out num))
                    {
                        diskNumber = num;
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                Marshal.FreeCoTaskMem(propBuf);
            }
        }

        private static MatchedExtentInfo FindExtentOnVdsDisk(IVdsDisk vdsDisk, Guid vdsDiskId, long targetStartOffset)
        {
            IntPtr extArray = IntPtr.Zero;
            int count = 0;
            int hr = vdsDisk.QueryExtents(out extArray, out count);
            if (hr < 0 || extArray == IntPtr.Zero || count <= 0)
            {
                if (extArray != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(extArray);
                return null;
            }

            try
            {
                // VDS_DISK_EXTENT is 80 bytes under MIDL 8-byte packing on both x86 and x64:
                // [0..15] diskId, [16..19] type, [24..31] ullOffset, [32..39] ullSize,
                // [40..55] volumeId, [56..71] plexId, [72..75] memberIdx, [76..79] pad
                const int stride = 80;
                byte[] volBytes = new byte[16];
                byte[] plexBytes = new byte[16];

                for (int i = 0; i < count; i++)
                {
                    IntPtr item = new IntPtr(extArray.ToInt64() + (long)i * stride);
                    long offset = Marshal.ReadInt64(item, 24);
                    long size = Marshal.ReadInt64(item, 32);
                    if (offset != targetStartOffset || size <= 0)
                        continue;

                    Marshal.Copy(new IntPtr(item.ToInt64() + 40), volBytes, 0, 16);
                    Guid volId = new Guid(volBytes);
                    if (volId == Guid.Empty)
                        continue;

                    Marshal.Copy(new IntPtr(item.ToInt64() + 56), plexBytes, 0, 16);
                    Guid plexId = new Guid(plexBytes);
                    uint memberIdx = unchecked((uint)Marshal.ReadInt32(item, 72));

                    return new MatchedExtentInfo
                    {
                        DiskId = vdsDiskId,
                        VolumeId = volId,
                        PlexId = plexId,
                        MemberIdx = memberIdx,
                        Offset = (ulong)offset,
                        Size = (ulong)size
                    };
                }

                return null;
            }
            finally
            {
                Marshal.FreeCoTaskMem(extArray);
            }
        }

        private static bool WaitVdsAsync(
            IVdsAsync asyncOp,
            Action<int> onProgress,
            out ulong reclaimedBytes,
            out string reason)
        {
            reclaimedBytes = 0;
            reason = string.Empty;

            while (true)
            {
                int hrStatus;
                uint pct;
                int qHr = asyncOp.QueryStatus(out hrStatus, out pct);
                if (qHr >= 0 && onProgress != null)
                {
                    int clamped = (int)Math.Min(99u, pct);
                    onProgress(clamped);
                }

                // VDS_S_ASYNC_PENDING == 0x00042700 (272128)
                if (qHr < 0 || hrStatus != 0x00042700)
                    break;

                Thread.Sleep(150);
            }

            IntPtr asyncOut = Marshal.AllocCoTaskMem(64);
            try
            {
                for (int i = 0; i < 64; i++)
                    Marshal.WriteByte(asyncOut, i, 0);

                int hrResult;
                int waitHr = asyncOp.Wait(out hrResult, asyncOut);
                if (waitHr < 0)
                {
                    reason = string.Format("IVdsAsync.Wait failed (HRESULT 0x{0:X8}).", (uint)waitHr);
                    return false;
                }
                if (hrResult < 0)
                {
                    reason = FormatVdsHResult(hrResult);
                    return false;
                }

                // VDS_ASYNC_OUTPUT: [0..3] type, [8..15] union arm (sv.ullReclaimedBytes when shrinking)
                long sv = Marshal.ReadInt64(asyncOut, 8);
                if (sv > 0)
                    reclaimedBytes = (ulong)sv;

                if (onProgress != null)
                    onProgress(100);
                return true;
            }
            finally
            {
                Marshal.FreeCoTaskMem(asyncOut);
            }
        }

        private static string FormatVdsHResult(int hr)
        {
            uint u = unchecked((uint)hr);
            if (u == 0x80042422u || u == 0x80042573u)
                return string.Format("VDS cannot shrink further due to unmovable NTFS metadata or active shadow copies (0x{0:X8}).", u);
            if (u == 0x8004240Eu || u == 0x80042413u)
                return string.Format("Volume is locked or in use by another process (VDS 0x{0:X8}).", u);
            return string.Format("VDS operation failed (HRESULT 0x{0:X8}).", u);
        }

        private static void RunOnMtaThread(ThreadStart action)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            {
                action();
                return;
            }

            Exception captured = null;
            Thread worker = new Thread(delegate()
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join();

            if (captured != null)
                throw new InvalidOperationException("MTA VDS worker failed: " + captured.Message, captured);
        }

        private static void ReleaseComObject(object comObj)
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                try
                {
                    Marshal.ReleaseComObject(comObj);
                }
                catch
                {
                }
            }
        }
    }
}
