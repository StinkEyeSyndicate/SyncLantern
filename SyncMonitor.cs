using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace OneDriveMonitor
{
    internal enum FilePhase { Attention, Syncing, Pending, Paused, Risk }

    internal sealed class FileTransfer
    {
        internal string Path;
        internal FilePhase Phase;
        internal string Status;
        internal TransferBytes Bytes;
        internal ulong FileSize;
        internal string Advisory;
        internal long CheckOrder;
        internal DateTime ReportedAt;
        internal bool LastSeen;
        internal TransferBytes PreviousBytes;
        internal DateTime PreviousBytesAt;
        internal DateTime LockCheckedAt;
        internal bool LockBlocked;
        internal bool CloudInSync;
        internal bool GitMetadataPending
        {
            get
            {
                return Phase == FilePhase.Pending && Bytes == null &&
                    Path.IndexOf("\\.git\\", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
        internal bool InQueue { get { return !LastSeen && Phase != FilePhase.Risk && !GitMetadataPending; } }

        internal static bool IsMailData(string path)
        {
            string extension = System.IO.Path.GetExtension(path);
            return extension.Equals(".ost", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".pst", StringComparison.OrdinalIgnoreCase);
        }

        internal static FileTransfer FromSignals(string path, uint cloud, TransferState state, TransferBytes bytes,
            ulong fileSize = 0, bool readBlocked = false)
        {
            bool mailData = IsMailData(path);
            var row = new FileTransfer { Path = path, Bytes = bytes, FileSize = fileSize, LockBlocked = readBlocked };
            if (mailData)
                row.Advisory = System.IO.Path.GetExtension(path).Equals(".ost", StringComparison.OrdinalIgnoreCase)
                    ? "An Outlook offline cache is in this sync folder. Review its location in Outlook."
                    : "An Outlook data file is in this sync folder. Check whether Outlook is using this copy.";
            if ((state & TransferState.Excluded) != 0)
            {
                if (!mailData) return null;
                row.Phase = FilePhase.Risk;
                row.Status = "Outlook file excluded";
                row.Bytes = null;
                return row;
            }
            if (readBlocked)
            {
                row.Phase = (state & (TransferState.Upload | TransferState.Download | TransferState.Transferring |
                    TransferState.Error | TransferState.Warning)) != 0 ||
                    (cloud & 9) == 1 ? FilePhase.Attention : FilePhase.Risk;
                row.Status = "Read blocked by a file lock";
                row.Advisory = SyncIssueGuidance.ForFileLock(path);
                row.Bytes = null;
            }
            else if ((state & (TransferState.Error | TransferState.Warning)) != 0)
            {
                row.Phase = FilePhase.Attention;
                row.Status = (state & TransferState.Error) != 0 ? "Sync error" : "Sync warning";
                if (row.Advisory == null) row.Advisory = "Check the OneDrive cloud icon for the file's error details.";
            }
            else if ((state & TransferState.Paused) != 0)
            {
                row.Phase = FilePhase.Paused;
                row.Status = "Paused";
            }
            else if ((state & TransferState.Transferring) != 0 ||
                     (bytes != null && bytes.Completed < bytes.Total))
            {
                row.Phase = FilePhase.Syncing;
                row.Status = (state & TransferState.Upload) != 0 ? "Uploading" :
                    (state & TransferState.Download) != 0 ? "Downloading" : "Transferring";
            }
            else if ((state & TransferState.Metadata) != 0)
            {
                row.Phase = FilePhase.Syncing;
                row.Status = "Reading metadata";
            }
            else
            {
                if ((state & (TransferState.Upload | TransferState.Download)) == 0 && (cloud & 9) != 1)
                {
                    if (!mailData) return null;
                    row.Phase = FilePhase.Risk;
                    row.Status = "Outlook data file";
                }
                else
                {
                    row.Phase = FilePhase.Pending;
                    row.Status = (state & TransferState.Upload) != 0 ? "Pending upload" :
                        (state & TransferState.Download) != 0 ? "Pending download" : "Sync pending";
                }
                row.Bytes = null;
            }
            return row;
        }
    }

    internal sealed class SyncSnapshot
    {
        internal string[] Roots = new string[0];
        internal ProviderState[] Providers = new ProviderState[0];
        internal FileTransfer[] Files = new FileTransfer[0];
        internal ClientStatus[] Client = new ClientStatus[0];
        internal ClientReport[] Reports = new ClientReport[0];
        internal QueueHealth Health;
        internal JobProgress Progress;
        internal TransferRates Rates;
        internal bool Running;
        internal bool Scanning;
        internal DateTime? ClientLastSeen;
        internal string ReadError, ReportError;
        internal DateTime CheckedAt;

    }

    internal sealed class SyncMonitor : IDisposable
    {
        private readonly Thread worker;
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly Action<SyncSnapshot> publish;
        private readonly QueueTracker queue = new QueueTracker();
        private readonly TransferTelemetry telemetry = new TransferTelemetry();
        private readonly SyncHistory history = new SyncHistory(SyncHistory.Folder);
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private readonly ConcurrentDictionary<string, byte> changed =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileTransfer> tracked =
            new Dictionary<string, FileTransfer>(StringComparer.OrdinalIgnoreCase);
        private volatile bool stopping;
        private int refreshRequested = 1;
        private string[] roots = new string[0];
        private IEnumerator<string> scan;
        private DateTime lastDiscovery, nextScan;
        private DateTime lastClientPoll;
        private DateTime? lastClientReading, rootsMissingSince;
        private ClientStatus[] client = new ClientStatus[0];
        private ClientReport[] reports = new ClientReport[0];
        private int[] clientPids = new int[0];
        private long checkOrder;

        internal SyncMonitor(Action<SyncSnapshot> publish)
        {
            this.publish = publish;
            worker = new Thread(Run) { IsBackground = true, Name = "OneDrive status reader" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        internal void Refresh()
        {
            Interlocked.Exchange(ref refreshRequested, 1);
            wake.Set();
        }

        public void Dispose()
        {
            stopping = true;
            wake.Set();
        }

        private void Run()
        {
            try
            {
                while (!stopping)
                {
                    ReadSnapshot();
                    if (!stopping) wake.WaitOne(1300);
                }
            }
            finally
            {
                EndScan();
                StopWatchers();
                wake.Dispose();
            }
        }

        private void ReadSnapshot()
        {
            var now = DateTime.UtcNow;
            var snapshot = new SyncSnapshot { CheckedAt = now, Roots = roots, Running = clientPids.Length > 0 };
            try
            {
                bool refresh = Interlocked.Exchange(ref refreshRequested, 0) != 0;
                if (refresh || now - lastDiscovery >= TimeSpan.FromSeconds(10))
                {
                    var discovered = WindowsSync.DiscoverRoots();
                    lastDiscovery = now;
                    if (roots.Length > 0 && discovered.Length == 0)
                    {
                        rootsMissingSince = rootsMissingSince ?? now;
                        if (now - rootsMissingSince.Value < TimeSpan.FromSeconds(20)) discovered = roots;
                    }
                    else rootsMissingSince = null;
                    if (!discovered.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase))
                    {
                        roots = discovered;
                        foreach (string path in tracked.Keys.Where(path => !UnderSyncRoot(path)).ToArray())
                            tracked.Remove(path);
                        StopWatchers();
                        changed.Clear();
                    }
                    if (refresh || watchers.Count == 0)
                    {
                        EndScan();
                        nextScan = now;
                    }
                }

                snapshot.Roots = roots;
                snapshot.Providers = roots.Select(WindowsSync.GetProviderState).ToArray();
                var processes = WindowsSync.ClientProcessIds().OrderBy(id => id).ToArray();
                if (!processes.SequenceEqual(clientPids))
                {
                    queue.Reset();
                    clientPids = processes;
                    client = new ClientStatus[0];
                    lastClientReading = null;
                    refresh = true;
                }
                snapshot.Running = processes.Length > 0;
                if (refresh || now - lastClientPoll >= TimeSpan.FromSeconds(4))
                {
                    var readings = snapshot.Running ? OneDriveClient.SampleStatus() : new ClientStatus[0];
                    if (readings.Length > 0)
                    {
                        client = readings;
                        lastClientReading = now;
                    }
                    else if (!lastClientReading.HasValue || now - lastClientReading.Value > TimeSpan.FromSeconds(15))
                        client = new ClientStatus[0];
                    reports = ClientReport.Read(client, now);
                    lastClientPoll = now;
                }
                if (roots.Length > 0)
                {
                    if (watchers.Count == 0) StartWatchers();
                    UpdateTrackedFiles(now);
                    UpdateScan(now);
                }
                else
                {
                    StopWatchers();
                    EndScan();
                    tracked.Clear();
                    changed.Clear();
                    nextScan = now;
                }
                snapshot.Scanning = scan != null;
            }
            catch (IOException) { snapshot.ReadError = "Windows could not read sync status. Retrying automatically."; }
            catch (UnauthorizedAccessException) { snapshot.ReadError = "Windows denied access to sync status. Retrying automatically."; }
            catch (System.Security.SecurityException) { snapshot.ReadError = "Windows denied access to sync status. Retrying automatically."; }
            catch (System.Runtime.InteropServices.COMException)
            { snapshot.ReadError = "Windows could not read a file’s sync status. The last reported files are still visible."; }
            snapshot.Client = client;
            snapshot.Reports = reports;
            snapshot.ClientLastSeen = client.Length > 0 ? lastClientReading : null;
            snapshot.Files = tracked.Values.Where(row => !row.LastSeen)
                .OrderBy(row => row.Phase).ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
                .Concat(tracked.Values.Where(row => row.LastSeen).OrderByDescending(row => row.ReportedAt))
                .ToArray();
            snapshot.Health = queue.Evaluate(snapshot);
            telemetry.Evaluate(snapshot);
            if (roots.Length > 0) history.ObserveHealth(snapshot.Health, now, snapshot.Files);
            history.Flush(now);
            snapshot.ReportError = history.Error;
            if (!stopping) publish(snapshot);
        }

        private void StartWatchers()
        {
            foreach (var root in roots)
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes |
                        NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 32768
                };
                watcher.Changed += QueueChange;
                watcher.Created += QueueChange;
                watcher.Deleted += QueueChange;
                watcher.Renamed += (sender, args) =>
                {
                    changed.TryAdd(args.OldFullPath, 0);
                    QueueChange(sender, args);
                };
                watcher.Error += (sender, args) =>
                {
                    Interlocked.Exchange(ref refreshRequested, 1);
                };
                try
                {
                    watcher.EnableRaisingEvents = true;
                    watchers.Add(watcher);
                }
                catch (IOException) { watcher.Dispose(); }
                catch (UnauthorizedAccessException) { watcher.Dispose(); }
            }
        }

        private void QueueChange(object sender, FileSystemEventArgs args)
        {
            QueueChange(args.FullPath);
        }

        internal void QueueChange(string path)
        {
            changed.TryAdd(path, 0);
        }

        private void StopWatchers()
        {
            foreach (var watcher in watchers) watcher.Dispose();
            watchers.Clear();
        }

        private bool UnderSyncRoot(string path)
        {
            return roots.Any(root => path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        private void UpdateTrackedFiles(DateTime now)
        {
            // Rotate through known rows so a large queue cannot starve later rows.
            var budget = Stopwatch.StartNew();
            foreach (var item in tracked.Values.OrderBy(file => file.CheckOrder).ToArray())
            {
                if (stopping || budget.ElapsedMilliseconds > 230) break;
                UpdateFile(item.Path, now);
            }
            budget.Restart();
            foreach (var path in changed.Keys)
            {
                if (stopping || budget.ElapsedMilliseconds > 180) break;
                byte ignored;
                if (changed.TryRemove(path, out ignored) && UnderSyncRoot(path)) UpdateFile(path, now);
            }
        }

        private void UpdateFile(string path, DateTime now)
        {
            WindowsSync.FileMetadata data;
            bool missing;
            bool exists = WindowsSync.ReadMetadata(path, out data, out missing);
            FileTransfer previous;
            tracked.TryGetValue(path, out previous);
            bool isDirectory = exists && (data.Attributes & WindowsSync.Directory) != 0;
            var row = exists && !isDirectory ? InspectFile(path, data, previous, now) : null;
            if (!exists || isDirectory)
            {
                bool removed = missing || isDirectory;
                history.Observe(path, previous, null, 0, false, removed, now);
                row = Reconcile(null, previous, removed, now);
            }
            if (row == null) tracked.Remove(path);
            else
            {
                row.CheckOrder = ++checkOrder;
                tracked[path] = row;
            }
        }

        internal static FileTransfer Reconcile(FileTransfer current, FileTransfer previous, bool removed, DateTime now)
        {
            if (removed) return null;
            if (current == null)
            {
                if (previous == null || previous.Phase == FilePhase.Risk ||
                    now - previous.ReportedAt > TimeSpan.FromMinutes(4)) return null;
                return new FileTransfer
                {
                    Path = previous.Path, Phase = previous.Phase, Status = previous.Status, FileSize = previous.FileSize,
                    Advisory = previous.Advisory, LastSeen = true, ReportedAt = previous.ReportedAt,
                    PreviousBytes = previous.PreviousBytes, PreviousBytesAt = previous.PreviousBytesAt
                };
            }
            current.ReportedAt = now;
            if (current.Bytes != null)
            {
                current.PreviousBytes = current.Bytes;
                current.PreviousBytesAt = now;
            }
            else if (previous != null && previous.FileSize == current.FileSize &&
                now - previous.PreviousBytesAt <= TimeSpan.FromMinutes(4))
            {
                current.PreviousBytes = previous.PreviousBytes;
                current.PreviousBytesAt = previous.PreviousBytesAt;
            }
            return current;
        }

        private FileTransfer InspectFile(string path, WindowsSync.FileMetadata data, FileTransfer previous, DateTime now)
        {
            TransferBytes bytes;
            var state = WindowsSync.ReadTransfer(path, out bytes);
            uint cloud = data.CloudState;
            bool uploadOrIssue = (state & (TransferState.Upload | TransferState.Error | TransferState.Warning)) != 0;
            bool probe = (FileTransfer.IsMailData(path) || uploadOrIssue) &&
                data.CanProbe && (state & TransferState.Excluded) == 0;
            bool blocked = false;
            if (probe)
            {
                blocked = previous != null && previous.LockCheckedAt > now.AddSeconds(-12)
                    ? previous.LockBlocked : WindowsSync.HasSharingViolation(path);
            }
            var row = FileTransfer.FromSignals(path, cloud, state, bytes, data.Length, blocked);
            if (row != null && probe)
            {
                row.LockCheckedAt = previous != null && previous.LockCheckedAt > now.AddSeconds(-12) ? previous.LockCheckedAt : now;
                row.LockBlocked = blocked;
            }
            if (row != null && row.InQueue && !blocked)
            {
                string restriction = SyncIssueGuidance.ForFile(path, data);
                if (restriction != null)
                {
                    bool expected = row.Phase != FilePhase.Attention && SyncIssueGuidance.IsOrdinarilyExcluded(path);
                    row.Phase = expected ? FilePhase.Risk : FilePhase.Attention;
                    row.Status = expected ? "File normally excluded" : "Sync restriction";
                    row.Advisory = restriction;
                }
            }
            bool confirmed = SyncHistory.IsConfirmedInSync(cloud, state, row);
            if (row != null) row.CloudInSync = confirmed;
            history.Observe(path, previous, row, state, confirmed, false, now);
            return Reconcile(row, confirmed ? null : previous, false, now);
        }

        private void UpdateScan(DateTime now)
        {
            if (scan == null)
            {
                if (now < nextScan) return;
                scan = Walk(roots, now.AddHours(-2).ToFileTimeUtc()).GetEnumerator();
            }
            var budget = Stopwatch.StartNew();
            while (!stopping && budget.ElapsedMilliseconds < 220)
            {
                if (!scan.MoveNext())
                {
                    EndScan();
                    nextScan = now.AddSeconds(7);
                    break;
                }
            }
        }

        private IEnumerable<string> Walk(IEnumerable<string> folders, long recent)
        {
            var remaining = new Queue<string>(folders);
            var rootSet = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
            while (remaining.Count > 0)
            {
                string directory = remaining.Dequeue();
                foreach (var data in WindowsSync.ReadDirectory(directory))
                {
                    string path = Path.Combine(directory, data.Name);
                    if ((data.Attributes & WindowsSync.Directory) != 0)
                    {
                        if (data.CanWalk && !rootSet.Contains(path)) remaining.Enqueue(path);
                    }
                    else
                    {
                        uint cloud = data.CloudState;
                        bool pending = (cloud & 9) == 1;
                        bool mayBeDownloading = (cloud & 32) != 0 ||
                            ((cloud & 16) != 0 && (data.Attributes & WindowsSync.Pinned) != 0);
                        if ((FileTransfer.IsMailData(path) || pending || mayBeDownloading || data.RecentFileTime >= recent)
                            && !tracked.ContainsKey(path))
                        {
                            var now = DateTime.UtcNow;
                            var row = InspectFile(path, data, null, now);
                            if (row != null)
                            {
                                row.CheckOrder = ++checkOrder;
                                tracked[path] = row;
                            }
                        }
                    }
                    yield return path;
                }
                yield return directory;
            }
        }

        private void EndScan()
        {
            if (scan == null) return;
            scan.Dispose();
            scan = null;
        }
    }
}
