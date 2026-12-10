using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace OneDriveMonitor
{
    internal sealed class ClientStatus
    {
        internal ProviderState State;
        internal string Label;
        internal string Description;
        internal string Account;

        internal string ProgressText
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Label) || Label == "OneDrive" || Label == Description)
                    return Description ?? "";
                return string.IsNullOrWhiteSpace(Description) ? Label : Label + " · " + Description;
            }
        }
    }

    internal static class OneDriveClient
    {
        private static readonly Guid FactoryId = new Guid("12e46b74-4e5a-58d1-a62f-0376e8ee7dd8");
        private static readonly Guid UiCommandId = new Guid("0c3e0760-d846-568f-9484-105cc57b502b");

        private sealed class Registration
        {
            internal string RootId;
            internal Guid Factory;
        }

        internal static ClientStatus[] ReadStatus()
        {
            return ReadRegistrations().Select(ReadStatus).Where(status => status != null).ToArray();
        }

        // Keep the OneDrive COM server call out of the monitor process so a provider fault or hang
        // cannot take down the monitor or its recovery controls.
        internal static ClientStatus[] SampleStatus()
        {
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--read-client-status")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            try
            {
                using (var process = Process.Start(start))
                using (var buffer = new MemoryStream())
                {
                    var read = process.StandardOutput.BaseStream.CopyToAsync(buffer);
                    if (!process.WaitForExit(3000))
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) { }
                        return new ClientStatus[0];
                    }
                    if (process.ExitCode != 0 || !read.Wait(400)) return new ClientStatus[0];
                    buffer.Position = 0;
                    var results = new List<ClientStatus>();
                    using (var reader = new BinaryReader(buffer))
                    {
                        while (reader.BaseStream.Position < reader.BaseStream.Length)
                        {
                            int state = reader.ReadInt32();
                            results.Add(new ClientStatus
                            {
                                State = (ProviderState)state,
                                Account = reader.ReadString(), Label = reader.ReadString(), Description = reader.ReadString()
                            });
                        }
                    }
                    return results.ToArray();
                }
            }
            catch (AggregateException) { return new ClientStatus[0]; }
            catch (System.ComponentModel.Win32Exception) { return new ClientStatus[0]; }
            catch (IOException) { return new ClientStatus[0]; }
        }

        internal static void WriteStatus()
        {
            SetErrorMode(0x0001 | 0x0002);
            if (!WindowsSync.IsClientRunning()) return;
            using (var writer = new BinaryWriter(Console.OpenStandardOutput()))
            {
                foreach (var status in ReadStatus().Take(12))
                {
                    writer.Write((int)status.State);
                    writer.Write(status.Account ?? "");
                    writer.Write(LimitText(status.Label));
                    writer.Write(LimitText(status.Description));
                }
            }
        }

        private static string LimitText(string text)
        {
            return text == null ? "" : text.Substring(0, Math.Min(120, text.Length));
        }

        private static IEnumerable<Registration> ReadRegistrations()
        {
            string sid;
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
            using (var manager = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager"))
            {
                if (manager == null) yield break;
                foreach (var id in manager.GetSubKeyNames().Where(name =>
                    name.StartsWith("OneDrive!" + sid + "!", StringComparison.OrdinalIgnoreCase)))
                {
                    using (var entry = manager.OpenSubKey(id))
                    {
                        Guid factory;
                        if (entry != null && Guid.TryParse(entry.GetValue("StorageProviderStatusUISourceFactory") as string, out factory))
                            yield return new Registration { RootId = id, Factory = factory };
                    }
                }
            }
        }

        private static ClientStatus ReadStatus(Registration registration)
        {
            IntPtr factory = IntPtr.Zero, name = IntPtr.Zero, source = IntPtr.Zero, ui = IntPtr.Zero;
            IntPtr command = IntPtr.Zero, commandInterface = IntPtr.Zero;
            var factoryId = FactoryId;
            var commandId = UiCommandId;
            Guid clsid = registration.Factory;
            try
            {
                const uint serverContext = 0x405; // Installed in-process or local server. Disable code download.
                if (CoCreateInstance(ref clsid, IntPtr.Zero, serverContext, ref factoryId, out factory) < 0 ||
                    factory == IntPtr.Zero) return null;
                if (WindowsCreateString(registration.RootId, registration.RootId.Length, out name) < 0 ||
                    Method<WithArgument>(factory, 6)(factory, name, out source) < 0 || source == IntPtr.Zero ||
                    Method<GetPointer>(source, 6)(source, out ui) < 0 || ui == IntPtr.Zero) return null;

                int state;
                if (Method<GetInt>(ui, 6)(ui, out state) < 0) return null;
                var result = new ClientStatus
                {
                    State = MapState(state),
                    Label = ReadString(ui, 8),
                    Account = registration.RootId.Split('!')[2].Split('|')[0]
                };
                if (Method<GetPointer>(ui, 12)(ui, out command) >= 0 && command != IntPtr.Zero &&
                    Marshal.QueryInterface(command, ref commandId, out commandInterface) >= 0 &&
                    commandInterface != IntPtr.Zero)
                {
                    string commandLabel = ReadString(commandInterface, 6);
                    if (!string.IsNullOrWhiteSpace(commandLabel)) result.Label = commandLabel;
                    result.Description = ReadString(commandInterface, 7);
                }
                return result;
            }
            finally
            {
                if (commandInterface != IntPtr.Zero) Marshal.Release(commandInterface);
                if (command != IntPtr.Zero) Marshal.Release(command);
                if (ui != IntPtr.Zero) Marshal.Release(ui);
                if (source != IntPtr.Zero) Marshal.Release(source);
                if (name != IntPtr.Zero) WindowsDeleteString(name);
                if (factory != IntPtr.Zero) Marshal.Release(factory);
            }
        }

        internal static string Restart()
        {
            var paths = new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) };
            string executable = paths.Where(path => !string.IsNullOrEmpty(path))
                .Select(path => Path.Combine(path, @"Microsoft OneDrive\OneDrive.exe"))
                .Concat(paths.Take(1).Select(path => Path.Combine(path, @"Microsoft\OneDrive\OneDrive.exe")))
                .FirstOrDefault(File.Exists);
            if (executable == null) return "OneDrive.exe was not found. Open OneDrive from the Start menu.";

            var existing = WindowsSync.ClientProcessIds();
            if (existing.Length != 0)
            {
                using (Process.Start(new ProcessStartInfo(executable, "/shutdown")
                    { UseShellExecute = false, CreateNoWindow = true })) { }
                if (!WaitForClient(ids => !ids.Intersect(existing).Any(), 18000))
                    return "OneDrive did not shut down. Open the OneDrive cloud icon and choose Quit OneDrive.";
            }
            if (!WindowsSync.IsClientRunning())
                using (Process.Start(new ProcessStartInfo(executable, "/background")
                    { UseShellExecute = false, CreateNoWindow = true })) { }
            return WaitForClient(ids => ids.Length != 0, 15000)
                ? "OneDrive is open. Checking whether the queue resumes."
                : "OneDrive did not reopen. Start it from the Start menu and check for a sign-in prompt.";
        }

        private static bool WaitForClient(Func<int[], bool> condition, int timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeout)
            {
                if (condition(WindowsSync.ClientProcessIds())) return true;
                Thread.Sleep(300);
            }
            return false;
        }

        private static ProviderState MapState(int value)
        {
            switch (value)
            {
                case 0: return ProviderState.Idle;
                case 1: return ProviderState.Syncing;
                case 2: return ProviderState.Paused;
                case 3: return ProviderState.Error;
                case 4: return ProviderState.Offline;
                default: return ProviderState.Unavailable;
            }
        }

        private static string ReadString(IntPtr instance, int slot)
        {
            IntPtr value;
            if (Method<GetPointer>(instance, slot)(instance, out value) < 0 || value == IntPtr.Zero) return null;
            try
            {
                int length;
                var text = WindowsGetStringRawBuffer(value, out length);
                return text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text, length);
            }
            finally { WindowsDeleteString(value); }
        }

        private static T Method<T>(IntPtr instance, int slot) where T : class
        {
            var vtable = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, slot * IntPtr.Size), typeof(T)) as T;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int WithArgument(IntPtr instance, IntPtr argument, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int GetPointer(IntPtr instance, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int GetInt(IntPtr instance, out int result);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr result);
        [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int WindowsCreateString(string source, int length, out IntPtr result);
        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int WindowsDeleteString(IntPtr value);
        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern IntPtr WindowsGetStringRawBuffer(IntPtr value, out int length);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint SetErrorMode(uint mode);
    }

    internal sealed class ClientReport
    {
        internal string Account;
        internal DateTime ReportedAt;
        internal ulong Uploads, Downloads, Changes, Uploaded, Downloaded, UploadCounter, DownloadCounter;
        internal bool Stalled, HasByteCounters;
        internal ulong? UploadRate, DownloadRate;
        internal decimal Transferred { get { return (decimal)Uploaded + Downloaded; } }
        internal decimal Remaining { get { return (decimal)UploadCounter + DownloadCounter; } }

        internal ulong Queued
        {
            get { return Math.Max(Changes, ulong.MaxValue - Uploads < Downloads ? ulong.MaxValue : Uploads + Downloads); }
        }

        internal static ClientReport[] Read(IEnumerable<ClientStatus> statuses, DateTime now)
        {
            var accountNames = new HashSet<string>(statuses.Select(status => status.Account), StringComparer.OrdinalIgnoreCase);
            using (var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
            {
                if (accounts != null)
                    foreach (string name in accounts.GetSubKeyNames())
                        using (var account = accounts.OpenSubKey(name))
                            if (account != null && account.GetValue("UserFolder") is string) accountNames.Add(name);
            }
            return accountNames.Where(name => Regex.IsMatch(name ?? "", @"\A(?:Personal|Business[0-9]+)\z", RegexOptions.IgnoreCase))
                .Select(name => ReadAccount(name, now)).Where(report => report != null).ToArray();
        }

        private static ClientReport ReadAccount(string account, DateTime now)
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var path = Path.Combine(folder, @"Microsoft\OneDrive\logs", account, "SyncDiagnostics.log");
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > 256 * 1024) return null;
                    using (var reader = new StreamReader(stream)) return Parse(account, reader, now);
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal static ClientReport Parse(string account, TextReader reader, DateTime now)
        {
            var data = new Dictionary<string, string>(StringComparer.Ordinal);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                int delimiter = line.IndexOf('=');
                int colon = line.IndexOf(':');
                if (colon >= 0 && (delimiter < 0 || colon < delimiter)) delimiter = colon;
                if (delimiter <= 0) continue;
                data[line.Substring(0, delimiter).Trim()] = line.Substring(delimiter + 1).Trim();
            }
            string timestamp;
            DateTime reported;
            if (!data.TryGetValue("UtcNow", out timestamp) || !DateTime.TryParse(timestamp, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out reported) ||
                reported > now.AddMinutes(1) || now - reported > TimeSpan.FromDays(1)) return null;

            return new ClientReport
            {
                Account = account, ReportedAt = reported,
                Uploads = Number(data, "FilesToUpload"), Downloads = Number(data, "FilesToDownload"),
                Changes = Math.Max(Number(data, "ChangesToProcess"), Number(data, "ChangesToSend")),
                Uploaded = Number(data, "BytesUploaded"), Downloaded = Number(data, "BytesDownloaded"),
                UploadCounter = Number(data, "BytesToUpload"), DownloadCounter = Number(data, "BytesToDownload"),
                HasByteCounters = new[] { "BytesUploaded", "BytesDownloaded", "BytesToUpload", "BytesToDownload" }
                    .All(name => HasNumber(data, name)),
                UploadRate = MaybeNumber(data, "UploadSpeedBytesPerSec"),
                DownloadRate = MaybeNumber(data, "DownloadSpeedBytesPerSec"),
                Stalled = Number(data, "syncStallDetected") == 1
            };
        }

        private static ulong Number(Dictionary<string, string> data, string name)
        {
            return MaybeNumber(data, name).GetValueOrDefault();
        }

        private static ulong? MaybeNumber(Dictionary<string, string> data, string name)
        {
            string value;
            ulong number;
            return data.TryGetValue(name, out value) &&
                ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) ? (ulong?)number : null;
        }

        private static bool HasNumber(Dictionary<string, string> data, string name)
        {
            return MaybeNumber(data, name).HasValue;
        }
    }
}
