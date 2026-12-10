using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace OneDriveMonitor
{
    internal sealed class FileIconCache : IDisposable
    {
        private readonly Dispatcher dispatcher;
        private readonly Dictionary<string, ImageSource> icons = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        private readonly BlockingCollection<string> pending = new BlockingCollection<string>();
        private readonly Thread worker;
        private volatile bool closed;
        internal event Action<string> Resolved;

        internal FileIconCache(Dispatcher dispatcher)
        {
            this.dispatcher = dispatcher;
            worker = new Thread(Run) { IsBackground = true, Name = "File association icon reader" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        internal ImageSource Get(string iconKey)
        {
            if (closed || iconKey.Length == 0 || iconKey.Length > 16) return null;
            ImageSource image;
            if (icons.TryGetValue(iconKey, out image)) return image;
            if (icons.Count >= 192) return null;
            icons.Add(iconKey, null);
            pending.Add(iconKey);
            return null;
        }

        internal static string KeyFor(string extension)
        {
            return extension == ".ost" ? ".pst" : extension;
        }

        public void Dispose()
        {
            closed = true;
            pending.CompleteAdding();
        }

        private void Run()
        {
            // SHGetFileInfo requires COM to be initialized. Keep Shell extensions out of both
            // the UI thread and the worker that polls OneDrive.
            int initialized = CoInitializeEx(IntPtr.Zero, 2);
            try
            {
                int genericIcon = AssociationIndex("file");
                foreach (string key in pending.GetConsumingEnumerable())
                {
                    if (closed) break;
                    var image = Read(key, genericIcon);
                    if (image == null || dispatcher.HasShutdownStarted) continue;
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (closed) return;
                        icons[key] = image;
                        if (Resolved != null) Resolved(key);
                    }), DispatcherPriority.Background);
                }
            }
            finally
            {
                if (initialized >= 0) CoUninitialize();
            }
        }

        private static ImageSource Read(string extension, int genericIcon)
        {
            try
            {
                if (extension == ".pst")
                {
                    var outlook = ReadOutlookIcon();
                    if (outlook != null) return outlook;
                }
                string example = "file" + extension;
                int index = AssociationIndex(example);
                return index < 0 || index == genericIcon ? null : ReadIcon(example, true);
            }
            catch (COMException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        private static ImageSource ReadOutlookIcon()
        {
            var views = Environment.Is64BitOperatingSystem
                ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Registry32 };
            foreach (var view in views)
                foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                {
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                    using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE"))
                    {
                        var executable = key == null ? null : key.GetValue("") as string;
                        if (string.IsNullOrWhiteSpace(executable)) continue;
                        executable = executable.Trim('"');
                        if (Path.IsPathRooted(executable) && File.Exists(executable))
                        {
                            var icon = ReadIcon(executable, false);
                            if (icon != null) return icon;
                        }
                    }
                }
            return null;
        }

        private static int AssociationIndex(string example)
        {
            ShellFileInfo info;
            return SHGetFileInfoW(example, 0x80, out info, InfoSize, 0x4000 | 0x10) == IntPtr.Zero ? -1 : info.IconIndex;
        }

        private static ImageSource ReadIcon(string path, bool attributesOnly)
        {
            const uint returnIcon = 0x100, useAttributes = 0x10;
            ShellFileInfo info;
            var result = SHGetFileInfoW(path, attributesOnly ? 0x80U : 0, out info, InfoSize,
                returnIcon | (attributesOnly ? useAttributes : 0));
            if (result == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;
            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
            finally { DestroyIcon(info.Icon); }
        }

        private static readonly uint InfoSize = (uint)Marshal.SizeOf(typeof(ShellFileInfo));

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileInfo
        {
            internal IntPtr Icon;
            internal int IconIndex;
            internal uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] internal string TypeName;
        }

        [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfoW(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoInitializeEx(IntPtr reserved, uint mode);
        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern void CoUninitialize();
    }
}
