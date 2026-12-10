using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace OneDriveMonitor
{
    [Flags]
    internal enum TransferState : uint
    {
        None = 0, Upload = 1, Download = 2, Transferring = 4, Paused = 8,
        Error = 16, Metadata = 32, Warning = 128, Excluded = 256, Incomplete = 512
    }

    internal enum ProviderState { Unavailable, Disconnected, Idle, Syncing, Offline, Error, Paused }

    internal sealed class TransferBytes
    {
        internal readonly ulong Completed;
        internal readonly ulong Total;

        internal TransferBytes(ulong completed, ulong total)
        {
            Completed = completed;
            Total = total;
        }
    }

    internal static class WindowsSync
    {
        internal const uint Directory = 0x10;
        internal const uint Reparse = 0x400;
        internal const uint Pinned = 0x80000;
        private const uint RecallOnOpen = 0x40000;
        private const uint RecallOnData = 0x400000;
        private const uint VolatileProperties = 0x1000;
        private const uint FastProperties = 0x8;
        internal const int ShellChangeMessage = 0x8000 + 42;
        private static readonly Guid PropertyStoreId = new Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
        private static readonly PropertyKey SyncStatus = new PropertyKey("fceff153-e839-4cf3-a9e7-ea22832094b8", 103);
        private static readonly PropertyKey Progress = new PropertyKey("e77e90df-6271-4f5b-834f-2dd1f245dda4", 4);

        internal static string[] DiscoverRoots()
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
                ReadMounts(accounts, "UserFolder", roots);
            using (var mounts = Registry.CurrentUser.OpenSubKey(@"Software\SyncEngines\Providers\OneDrive"))
                ReadMounts(mounts, "MountPoint", roots);

            string sid;
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
            using (var registered = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager"))
            {
                if (registered != null)
                {
                    foreach (var id in registered.GetSubKeyNames().Where(
                        name => name.StartsWith("OneDrive!", StringComparison.OrdinalIgnoreCase)))
                    {
                        using (var key = registered.OpenSubKey(id + @"\UserSyncRoots"))
                            if (key != null) AddRoot(roots, key.GetValue(sid) as string);
                    }
                }
            }

            foreach (string variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                var path = Environment.GetEnvironmentVariable(variable);
                string provider;
                // Environment variables may outlive an unlinked account.
                if (!string.IsNullOrEmpty(path) && !roots.Contains(path) &&
                    GetProviderState(path, out provider) != ProviderState.Unavailable &&
                    provider.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0)
                    AddRoot(roots, path);
            }
            return roots.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static void ReadMounts(RegistryKey parent, string valueName, HashSet<string> roots)
        {
            if (parent == null) return;
            foreach (var name in parent.GetSubKeyNames())
                using (var key = parent.OpenSubKey(name))
                    if (key != null) AddRoot(roots, key.GetValue(valueName) as string);
        }

        private static void AddRoot(HashSet<string> roots, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return;
            if (System.IO.Directory.Exists(path))
            {
                string fullPath = Path.GetFullPath(path);
                string driveRoot = Path.GetPathRoot(fullPath);
                roots.Add(fullPath.Length == driveRoot.Length ? driveRoot : fullPath.TrimEnd('\\'));
            }
        }

        internal static bool IsClientRunning()
        {
            return ClientProcessIds().Length != 0;
        }

        internal static int[] ClientProcessIds()
        {
            int session;
            using (var current = Process.GetCurrentProcess()) session = current.SessionId;
            var clients = Process.GetProcessesByName("OneDrive");
            try
            {
                return clients.Where(client => client.SessionId == session).Select(client => client.Id).ToArray();
            }
            catch (InvalidOperationException) { return new int[0]; }
            finally
            {
                foreach (var client in clients) client.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SyncRootHeader
        {
            public long FileId;
            public uint HydrationPolicy, PopulationPolicy, InSyncPolicy, HardLinkPolicy, Status;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string ProviderName;
        }

        internal static ProviderState GetProviderState(string root)
        {
            string provider;
            return GetProviderState(root, out provider);
        }

        private static ProviderState GetProviderState(string root, out string provider)
        {
            provider = "";
            const uint capacity = 8192;
            var buffer = Marshal.AllocHGlobal((int)capacity);
            try
            {
                uint returned;
                if (CfGetSyncRootInfoByPath(root, 1, buffer, capacity, out returned) < 0 ||
                    returned < Marshal.SizeOf(typeof(SyncRootHeader)))
                    return ProviderState.Unavailable;
                var info = (SyncRootHeader)Marshal.PtrToStructure(buffer, typeof(SyncRootHeader));
                provider = info.ProviderName;
                if (info.Status == 0xc0000002) return ProviderState.Error;
                if (info.Status == 0 || info.Status == 0xc0000001) return ProviderState.Disconnected;
                if ((info.Status & 0x40) != 0) return ProviderState.Offline;
                if ((info.Status & 0x3e) != 0) return ProviderState.Syncing;
                return (info.Status & 1) != 0 ? ProviderState.Idle : ProviderState.Unavailable;
            }
            catch (DllNotFoundException) { return ProviderState.Unavailable; }
            catch (EntryPointNotFoundException) { return ProviderState.Unavailable; }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        [DllImport("cldapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int CfGetSyncRootInfoByPath(string path, int infoClass, IntPtr buffer,
            uint bufferLength, out uint returnedLength);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        private static extern uint CfGetPlaceholderStateFromAttributeTag(uint attributes, uint tag);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct FileMetadata
        {
            internal uint Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            internal uint SizeHigh, SizeLow, ReparseTag, Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            internal string ShortName;

            internal ulong Length { get { return ((ulong)SizeHigh << 32) | SizeLow; } }

            internal bool CanProbe
            {
                get
                {
                    const uint unavailable = 0x1000 | RecallOnData | RecallOnOpen;
                    if ((Attributes & unavailable) != 0) return false;
                    return (Attributes & Reparse) == 0 || (CloudState & 0x11) == 1;
                }
            }

            internal uint CloudState
            {
                get
                {
                    if ((Attributes & Reparse) == 0) return 0;
                    uint state = CfGetPlaceholderStateFromAttributeTag(Attributes, ReparseTag);
                    return state == uint.MaxValue ? 0 : state;
                }
            }

            internal bool CanWalk
            {
                get
                {
                    if ((Attributes & (RecallOnData | RecallOnOpen)) != 0) return false;
                    return (Attributes & Reparse) == 0 || (CloudState & 0x13) == 1;
                }
            }

            internal long RecentFileTime
            {
                get
                {
                    long created = ((long)Created.dwHighDateTime << 32) | (uint)Created.dwLowDateTime;
                    long written = ((long)Written.dwHighDateTime << 32) | (uint)Written.dwLowDateTime;
                    return Math.Max(created, written);
                }
            }
        }

        internal static IEnumerable<FileMetadata> ReadDirectory(string directory)
        {
            FileMetadata data;
            using (var handle = FindFirstFileW(LongPath(Path.Combine(directory, "*")), out data))
            {
                if (handle.IsInvalid) yield break;
                do
                {
                    if (data.Name != "." && data.Name != "..") yield return data;
                } while (FindNextFileW(handle, out data));
            }
        }

        internal static bool ReadMetadata(string path, out FileMetadata data)
        {
            bool missing;
            return ReadMetadata(path, out data, out missing);
        }

        internal static bool ReadMetadata(string path, out FileMetadata data, out bool missing)
        {
            using (var handle = FindFirstFileW(LongPath(path), out data))
            {
                bool found = !handle.IsInvalid;
                int error = found ? 0 : Marshal.GetLastWin32Error();
                missing = error == 2 || error == 3;
                return found;
            }
        }

        internal static bool HasSharingViolation(string path)
        {
            const uint genericRead = 0x80000000;
            const uint shareAll = 7;
            const uint openExisting = 3;
            const uint openReparsePoint = 0x00200000;
            using (var handle = CreateFileW(LongPath(path), genericRead, shareAll, IntPtr.Zero,
                openExisting, openReparsePoint, IntPtr.Zero))
                return handle.IsInvalid && Marshal.GetLastWin32Error() == 32;
        }

        private static string LongPath(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }

        private sealed class FindHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private FindHandle() : base(true) { }
            protected override bool ReleaseHandle() { return FindClose(handle); }
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern FindHandle FindFirstFileW(string path, out FileMetadata data);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextFileW(FindHandle handle, out FileMetadata data);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr handle);

        internal static TransferState ReadTransfer(string path, out TransferBytes bytes)
        {
            bytes = null;
            TransferState? state = null;
            IPropertyStore store;
            Guid id = PropertyStoreId;
            if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, VolatileProperties, ref id, out store) >= 0)
            {
                try
                {
                    state = ReadTransferState(store);
                    bytes = ReadProgress(store);
                }
                finally { Marshal.ReleaseComObject(store); }
            }

            if ((state == null || state == TransferState.None) &&
                SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, FastProperties, ref id, out store) >= 0)
            {
                try
                {
                    state = ReadTransferState(store) ?? state;
                    if (bytes == null && (state.GetValueOrDefault() & TransferState.Transferring) != 0)
                        bytes = ReadProgress(store);
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            return state ?? TransferState.None;
        }

        private static TransferState? ReadTransferState(IPropertyStore store)
        {
            var key = SyncStatus;
            PropVariant result;
            int hr = store.GetValue(ref key, out result);
            try
            {
                return hr >= 0 && result.Type == 19 ? (TransferState?)result.Integer : null;
            }
            finally { PropVariantClear(ref result); }
        }

        private static TransferBytes ReadProgress(IPropertyStore store)
        {
            var key = Progress;
            PropVariant result;
            int hr = store.GetValue(ref key, out result);
            try
            {
                if (hr < 0 || result.Type != 0x1015 || result.Vector.Count != 2 ||
                    result.Vector.Values == IntPtr.Zero) return null;
                ulong completed = unchecked((ulong)Marshal.ReadInt64(result.Vector.Values));
                ulong total = unchecked((ulong)Marshal.ReadInt64(result.Vector.Values, 8));
                return total > 0 && completed <= total ? new TransferBytes(completed, total) : null;
            }
            finally { PropVariantClear(ref result); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            internal Guid Format;
            internal uint Id;

            internal PropertyKey(string format, uint id)
            {
                Format = new Guid(format);
                Id = id;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VariantVector
        {
            internal uint Count;
            internal IntPtr Values;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct PropVariant
        {
            [FieldOffset(0)] internal ushort Type;
            [FieldOffset(8)] internal uint Integer;
            [FieldOffset(8)] internal VariantVector Vector;
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindContext, uint flags,
            ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(ref PropVariant value);

        [StructLayout(LayoutKind.Sequential)]
        private struct ShellChangeEntry
        {
            internal IntPtr Pidl;
            [MarshalAs(UnmanagedType.Bool)] internal bool Recursive;
        }

        internal static uint ListenForShellChanges(IntPtr window, string root)
        {
            IntPtr pidl;
            if (SHParseDisplayName(root, IntPtr.Zero, out pidl, 0, IntPtr.Zero) < 0) return 0;
            try
            {
                var entry = new ShellChangeEntry { Pidl = pidl, Recursive = true };
                const int shellNewDelivery = 0x8002;
                const int attributesOrUpdateItem = 0x2800;
                return SHChangeNotifyRegister(window, shellNewDelivery, attributesOrUpdateItem,
                    ShellChangeMessage, 1, ref entry);
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }

        internal static string ReadShellChange(IntPtr wParam, IntPtr lParam)
        {
            IntPtr list;
            int change;
            var handle = SHChangeNotification_Lock(wParam, unchecked((uint)lParam.ToInt64()), out list, out change);
            if (handle == IntPtr.Zero) return null;
            try
            {
                if (list == IntPtr.Zero) return null;
                IntPtr pidl = Marshal.ReadIntPtr(list);
                IntPtr name;
                if (pidl == IntPtr.Zero || SHGetNameFromIDList(pidl, 0x80058000, out name) < 0) return null;
                try { return Marshal.PtrToStringUni(name); }
                finally { Marshal.FreeCoTaskMem(name); }
            }
            finally { SHChangeNotification_Unlock(handle); }
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern uint SHChangeNotifyRegister(IntPtr window, int sources, int events, int message,
            int count, ref ShellChangeEntry entry);

        [DllImport("shell32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SHChangeNotifyDeregister(uint registration);

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern IntPtr SHChangeNotification_Lock(IntPtr changeHandle, uint processId,
            out IntPtr list, out int change);

        [DllImport("shell32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SHChangeNotification_Unlock(IntPtr handle);

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetNameFromIDList(IntPtr pidl, uint kind, out IntPtr name);

        internal static bool SelectInExplorer(string path)
        {
            IntPtr item;
            if (SHParseDisplayName(path, IntPtr.Zero, out item, 0, IntPtr.Zero) >= 0 && item != IntPtr.Zero)
            {
                try
                {
                    if (SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) == 0) return true;
                }
                finally { Marshal.FreeCoTaskMem(item); }
            }

            string folder = Path.GetDirectoryName(path);
            if (!System.IO.Directory.Exists(folder)) throw new FileNotFoundException("The containing folder is unavailable.", path);
            using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, Verb = "open" })) { }
            return false;
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHOpenFolderAndSelectItems(IntPtr folderOrItem, uint count, IntPtr items, uint flags);

        [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl,
            uint inFlags, IntPtr outFlags);

    }
}
