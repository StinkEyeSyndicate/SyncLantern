using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace OneDriveMonitor
{
    internal sealed class SyncHistory
    {
        internal static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncLantern", "Reports");
        private const int BufferLimit = 4096;
        private const string Header = "Observed at,File,Outcome,Reason,Recommended action";
        private readonly string folder;
        private readonly Queue<ReportEntry> pending = new Queue<ReportEntry>();
        private DateTime retryAt;
        private bool droppedEntries;
        private bool lastStalled;
        private string lastHealthIssue;

        internal SyncHistory(string folder) { this.folder = folder; }

        internal string Error { get; private set; }

        internal static bool IsConfirmedInSync(uint cloud, TransferState state, FileTransfer current)
        {
            // Cloud Files requires both the placeholder and in-sync flags. A transfer or issue takes precedence.
            const TransferState active = TransferState.Upload | TransferState.Download | TransferState.Transferring |
                TransferState.Metadata | TransferState.Error | TransferState.Warning | TransferState.Paused |
                TransferState.Excluded | TransferState.Incomplete;
            return (cloud & 9) == 9 && (state & active) == 0 &&
                (current == null || (!current.InQueue && !current.LockBlocked));
        }

        internal void Observe(string path, FileTransfer previous, FileTransfer current, TransferState state,
            bool confirmed, bool removed, DateTime now)
        {
            bool hadWork = previous != null && !previous.GitMetadataPending &&
                (previous.Phase != FilePhase.Risk || previous.LockBlocked);
            if (confirmed && (hadWork || (current != null && current.CloudInSync && (previous == null || !previous.CloudInSync))))
            {
                Add(now, path, "In sync", "Windows Cloud Files reports this file in sync with OneDrive.", null);
                return;
            }
            if (removed && hadWork)
            {
                Add(now, path, "No longer at path", "Windows no longer finds a file at this path.",
                    "Check whether the file was moved, renamed, or deleted.");
                return;
            }
            if (current != null && (current.InQueue || current.LockBlocked || (state & TransferState.Excluded) != 0))
            {
                if (previous != null && !previous.LastSeen && previous.Phase == current.Phase &&
                    previous.Status == current.Status && previous.Advisory == current.Advisory) return;
                string outcome, action;
                if ((state & TransferState.Excluded) != 0)
                {
                    outcome = "Excluded";
                    action = "Check OneDrive's exclusions if you expected this file to sync.";
                }
                else if (current.Phase == FilePhase.Attention || current.LockBlocked)
                {
                    outcome = "Needs attention";
                    action = current.Advisory ?? "Check the OneDrive activity panel for this file.";
                }
                else if (current.Phase == FilePhase.Paused)
                {
                    outcome = "Paused";
                    action = "Resume OneDrive from its cloud icon when ready.";
                }
                else
                {
                    outcome = current.Phase == FilePhase.Syncing ? "In progress" : "Pending";
                    action = null;
                }
                Add(now, path, outcome, current.Status, action);
                return;
            }
            if ((state & TransferState.Excluded) != 0 && hadWork && !previous.LastSeen)
                Add(now, path, "Excluded", "Windows reports the file excluded from sync.",
                    "Check OneDrive's exclusions if you expected this file to sync.");
            else if (hadWork && !previous.LastSeen)
                Add(now, path, "Outcome unverified", "The last sync signal cleared without file-level confirmation.",
                    "Check the file in OneDrive online if you need to verify it is there.");
        }

        internal void ObserveHealth(QueueHealth health, DateTime now, IEnumerable<FileTransfer> files = null)
        {
            bool issue = health.Light == HealthLight.Red || health.State == "Status unavailable" ||
                health.State == "Sync paused" || health.State == "OneDrive offline" || health.State == "OneDrive disconnected" ||
                SyncIssueGuidance.ForStatus(health.ClientDetail) != null;
            string key = issue ? health.State + "\n" + health.Guidance : null;
            bool stalled = health.WatchForRestart && health.Light == HealthLight.Red;
            if (issue && key != lastHealthIssue)
            {
                Add(now, null, "OneDrive status", health.State, health.Guidance);
            }
            if (stalled != lastStalled && files != null)
                foreach (var file in files)
                {
                    if (!file.InQueue || file.Phase == FilePhase.Attention) continue;
                    if (stalled)
                        Add(now, file.Path, "Queue may be stalled", file.Status + " when the queue stopped changing.", health.Guidance);
                    else
                        Observe(file.Path, null, file, 0, false, false, now);
                }
            lastStalled = stalled;
            lastHealthIssue = key;
        }

        private void Add(DateTime at, string path, string outcome, string reason, string action)
        {
            if (pending.Count >= BufferLimit)
            {
                droppedEntries = true;
                return;
            }
            var local = at.ToLocalTime();
            pending.Enqueue(new ReportEntry {
                Date = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Line = string.Join(",", Csv(local.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)),
                    Csv(path), Csv(outcome), Csv(reason), Csv(action))
            });
        }

        internal void Flush(DateTime now)
        {
            if (pending.Count == 0 || now < retryAt) return;
            try
            {
                Directory.CreateDirectory(folder);
                while (pending.Count > 0)
                {
                    string date = pending.Peek().Date;
                    var lines = new StringBuilder();
                    int count = 0;
                    foreach (var entry in pending)
                    {
                        if (entry.Date != date) break;
                        lines.AppendLine(entry.Line);
                        count++;
                    }
                    using (var file = new FileStream(Path.Combine(folder, "Sync report " + date + ".csv"),
                        FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1))
                    {
                        long originalLength = file.Seek(0, SeekOrigin.End);
                        if (originalLength == 0) lines.Insert(0, "\uFEFF" + Header + Environment.NewLine);
                        byte[] bytes = Encoding.UTF8.GetBytes(lines.ToString());
                        try
                        {
                            file.Write(bytes, 0, bytes.Length);
                            file.Flush();
                        }
                        catch (IOException)
                        {
                            file.SetLength(originalLength);
                            throw;
                        }
                    }
                    for (int i = 0; i < count; i++) pending.Dequeue();
                }
                Error = droppedEntries ? "The report missed some events while the log was unavailable." : null;
            }
            catch (IOException) { Retry(now); }
            catch (UnauthorizedAccessException) { Retry(now); }
            catch (System.Security.SecurityException) { Retry(now); }
        }

        private void Retry(DateTime now)
        {
            retryAt = now.AddSeconds(10);
            Error = droppedEntries ? "The report is unavailable and some events could not be saved." :
                "Couldn't write the sync report. Close it if it's open or check access to the report folder. Retrying automatically.";
        }

        private static string Csv(string value)
        {
            return "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";
        }

        private struct ReportEntry { internal string Date, Line; }
    }
}
