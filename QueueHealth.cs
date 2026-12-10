using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace OneDriveMonitor
{
    internal enum HealthLight { Green, Yellow, Red }

    internal sealed class QueueHealth
    {
        internal HealthLight Light;
        internal string State, ClientDetail, Guidance;
        internal ulong Queued, ClientQueue, PreviousQueue;
        internal int WindowsQueue, GitPending;
        internal decimal GitPendingBytes, WindowsQueueBytes;
        internal DateTime? PreviousQueueAt;
        internal bool Busy;
        internal bool WatchForRestart;
        internal DateTime? LastChange;
    }

    internal sealed class QueueTracker
    {
        internal static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan FreshReport = TimeSpan.FromMinutes(2);
        internal static readonly TimeSpan ObservationGrace = TimeSpan.FromSeconds(45);
        private DateTime? lastChange;
        private DateTime? idleSince;
        private DateTime? lastQueueObservation;
        private string lastClientDetail;
        private ulong lastObservedCount;
        private Dictionary<string, FilePhase> previousFileStates = new Dictionary<string, FilePhase>(StringComparer.OrdinalIgnoreCase);
        private ulong lastQueue, lastReportedCount;
        private DateTime? lastQueueAt;
        private readonly Dictionary<string, decimal> counters = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        private static readonly Regex ChangeCount = new Regex(@"\b(?:Processing|Syncing)\s+([\d.,]+)\s+(?:changes?|files?)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal void Reset()
        {
            lastChange = null;
            idleSince = null;
            lastQueueObservation = null;
            lastClientDetail = null;
            lastObservedCount = 0;
            previousFileStates.Clear();
            counters.Clear();
        }

        internal QueueHealth Evaluate(SyncSnapshot snapshot)
        {
            var health = new QueueHealth { ClientDetail = string.Join(" · ", snapshot.Client
                .Select(item => item.ProgressText).Where(text => !string.IsNullOrWhiteSpace(text)).Distinct()) };
            var files = snapshot.Files.Where(file => file.InQueue).ToArray();
            health.WindowsQueue = files.Length;
            health.WindowsQueueBytes = files.Sum(file => (decimal)file.FileSize);
            foreach (var file in snapshot.Files.Where(item => !item.LastSeen && item.GitMetadataPending))
            {
                health.GitPending++;
                health.GitPendingBytes += file.FileSize;
            }
            var fresh = snapshot.Reports.Where(report => snapshot.CheckedAt - report.ReportedAt <= FreshReport).ToArray();
            bool recentClient = !snapshot.ClientLastSeen.HasValue ||
                snapshot.CheckedAt - snapshot.ClientLastSeen.Value <= TimeSpan.FromSeconds(7);
            ulong changes = recentClient ? Sum(snapshot.Client.GroupBy(item => item.Account, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Select(item => ReadCount(item.ProgressText)).Max())) : 0;
            health.ClientQueue = changes;
            health.Queued = Math.Max((ulong)files.Length, Math.Max(changes, Sum(fresh.Select(item => item.Queued))));
            var states = snapshot.Client.Select(item => item.State).ToArray();
            bool hasClientState = states.Any(state => state != ProviderState.Unavailable);
            health.Busy = snapshot.Running && (states.Contains(ProviderState.Syncing) ||
                snapshot.Providers.Contains(ProviderState.Syncing) || files.Any(file => file.Phase == FilePhase.Syncing));

            if (snapshot.ReadError != null)
                return Set(health, HealthLight.Yellow, "Status unavailable", snapshot.ReadError);
            if (!snapshot.Running)
            {
                // The client's queue can disappear from the Shell when its process exits.
                health.PreviousQueue = health.Queued == 0 ? lastQueue : 0;
                health.PreviousQueueAt = lastQueueAt;
                Reset();
                return Set(health, HealthLight.Red, "OneDrive stopped", health.Queued > 0 || health.PreviousQueue > 0
                    ? "Work was still queued. Start OneDrive to resume the queue." : "Start OneDrive to resume monitoring.");
            }
            ulong reportedCount = Math.Max(changes, Sum(fresh.Select(item => item.Queued)));
            bool countChanged = reportedCount > 0 && reportedCount != lastReportedCount;
            if (reportedCount > 0) lastReportedCount = reportedCount;
            if (health.Queued > 0)
            {
                lastQueue = health.Queued;
                lastQueueAt = snapshot.CheckedAt;
            }
            else if (lastQueueAt.HasValue && snapshot.CheckedAt - lastQueueAt.Value < TimeSpan.FromMinutes(4))
            {
                health.PreviousQueue = lastQueue;
                health.PreviousQueueAt = lastQueueAt;
            }

            if (states.Contains(ProviderState.Error) || snapshot.Providers.Contains(ProviderState.Error) ||
                files.Any(file => file.Phase == FilePhase.Attention) || fresh.Any(report => report.Stalled))
                return Set(health, HealthLight.Red, "Sync needs attention",
                    SyncIssueGuidance.ForStatus(health.ClientDetail) ??
                    (files.Any(file => file.LockBlocked) ?
                        "Windows is blocking reads on a queued file. Open its row in Explorer, then save and close the app using it." :
                        "Open the OneDrive cloud icon to see the reported error. Review the guidance on flagged files."));
            if (states.Contains(ProviderState.Offline) || snapshot.Providers.Contains(ProviderState.Offline))
                return Set(health, health.Queued > 0 ? HealthLight.Red : HealthLight.Yellow, "OneDrive offline",
                    "Check for a network connection, then verify sign-in from the OneDrive cloud icon.");
            if (states.Contains(ProviderState.Paused) || files.Any(file => file.Phase == FilePhase.Paused))
                return Set(health, health.Queued > 0 ? HealthLight.Red : HealthLight.Yellow, "Sync paused",
                    "Resume from the OneDrive cloud icon. Check Battery Saver or a metered network if syncing pauses again.");
            if (!hasClientState && snapshot.Providers.Length > 0 &&
                snapshot.Providers.All(state => state == ProviderState.Disconnected))
                return Set(health, health.Queued > 0 ? HealthLight.Red : HealthLight.Yellow, "OneDrive disconnected",
                    "Check the OneDrive cloud icon for a sign-in prompt.");

            if (health.Busy || health.Queued > 0)
            {
                idleSince = null;
                var guidance = SyncIssueGuidance.ForStatus(health.ClientDetail);
                if (health.Queued == 0 && IsLookingForChanges(health.ClientDetail))
                    return Set(health, HealthLight.Yellow, "Checking for changes",
                        guidance ?? "OneDrive is scanning for changes. It has not reported an active batch or published transfer totals.");
                if (health.Queued == 0 || guidance != null)
                    return Set(health, HealthLight.Yellow, health.Busy ? "Sync in progress" : "Sync queued",
                        guidance ?? "Waiting for OneDrive to publish the queue or transfer totals.");

                bool advanced = false;
                foreach (var file in files.Where(file => file.Bytes != null))
                    advanced |= RecordMovement("file|" + file.Path, file.Bytes.Completed);
                foreach (var report in fresh)
                    advanced |= RecordMovement("report|" + report.Account, report.Transferred);
                if (recentClient)
                    foreach (var reading in snapshot.Client.Where(reading => reading.State == ProviderState.Syncing))
                    {
                        var amount = JobProgress.ReadDescription(reading.ProgressText);
                        if (amount != null) advanced |= RecordMovement("client|" + reading.Account, amount.Transferred.Value);
                        else
                        {
                            int? percent = JobProgress.ReadPercent(reading.ProgressText);
                            if (percent.HasValue) advanced |= RecordMovement("percent|" + reading.Account, percent.Value);
                        }
                    }
                TrackQueue(snapshot.CheckedAt, health, files, recentClient, countChanged || advanced);
                if (snapshot.CheckedAt - lastChange.Value >= StallAfter)
                    return Set(health, HealthLight.Red, "Queue may be stalled",
                        "The reported queue and transfer progress have been unchanged for at least 10 minutes. Check OneDrive’s activity panel or restart OneDrive.");
                return Set(health, HealthLight.Yellow, health.Busy ? "Sync in progress" : "Sync queued", null);
            }

            if (recentClient && states.Length > 0 && states.All(state => state == ProviderState.Idle))
            {
                if (lastChange.HasValue)
                {
                    idleSince = idleSince ?? snapshot.CheckedAt;
                    if (snapshot.CheckedAt - idleSince.Value < TimeSpan.FromSeconds(10))
                        return Set(health, HealthLight.Yellow, "Checking for a settled queue",
                            "OneDrive reports idle. The monitor will confirm the reading before clearing the last queue count.");
                }
                Reset();
                lastQueue = 0;
                lastQueueAt = null;
                lastReportedCount = 0;
                health.PreviousQueue = 0;
                return Set(health, HealthLight.Green, "OneDrive backed up and synced", null);
            }
            idleSince = null;
            var issue = SyncIssueGuidance.ForStatus(health.ClientDetail);
            if (issue != null) return Set(health, HealthLight.Yellow, "OneDrive needs attention", issue);
            return Set(health, HealthLight.Yellow, "Waiting for client status",
                "OneDrive is running. Its detailed status is temporarily unavailable.");
        }

        internal static bool IsLookingForChanges(string status)
        {
            if (string.IsNullOrEmpty(status)) return false;
            return status.IndexOf("looking for changes", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("checking for changes", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void TrackQueue(DateTime now, QueueHealth health, FileTransfer[] files, bool recentClient, bool advanced)
        {
            var current = files.ToDictionary(file => file.Path, file => file.Phase, StringComparer.OrdinalIgnoreCase);
            bool membershipChanged = current.Count != previousFileStates.Count || current.Any(file =>
            {
                FilePhase previous;
                return !previousFileStates.TryGetValue(file.Key, out previous) || previous != file.Value;
            });
            bool phaseChanged = recentClient && !string.Equals(lastClientDetail, health.ClientDetail, StringComparison.Ordinal);
            if (!lastQueueObservation.HasValue || now < lastQueueObservation.Value ||
                now - lastQueueObservation.Value > ObservationGrace || advanced || membershipChanged ||
                phaseChanged || health.Queued != lastObservedCount)
                lastChange = now;

            previousFileStates = current;
            if (recentClient) lastClientDetail = health.ClientDetail;
            lastObservedCount = health.Queued;
            lastQueueObservation = now;
            health.LastChange = lastChange;
            health.WatchForRestart = true;
        }

        private bool RecordMovement(string key, decimal value)
        {
            decimal prior;
            bool moved = counters.TryGetValue(key, out prior) && value > prior;
            counters[key] = value;
            return moved;
        }

        private static ulong ReadCount(string status)
        {
            var match = ChangeCount.Match(status ?? "");
            ulong count;
            return match.Success && ulong.TryParse(match.Groups[1].Value, NumberStyles.AllowThousands,
                CultureInfo.CurrentCulture, out count) ? count : 0;
        }

        private QueueHealth Set(QueueHealth health, HealthLight light, string state, string guidance)
        {
            if (!health.WatchForRestart) lastQueueObservation = null;
            health.Light = light;
            health.State = state;
            health.Guidance = guidance;
            return health;
        }

        private static ulong Sum(System.Collections.Generic.IEnumerable<ulong> numbers)
        {
            ulong total = 0;
            foreach (ulong number in numbers)
                total = ulong.MaxValue - total < number ? ulong.MaxValue : total + number;
            return total;
        }
    }

    internal sealed class JobProgress
    {
        private static readonly Regex ClientAmounts = new Regex(
            @"(?<done>[\d.,]+)\s*(?<doneUnit>TB|GB|MB|KB|B)\s+(?:of|/)\s*(?<total>[\d.,]+)\s*(?<totalUnit>TB|GB|MB|KB|B)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ClientPercentage = new Regex(
            @"\b(?:Uploading|Downloading|Syncing|Processing)\b[^·%\r\n]*?\b(?<value>[0-9]{1,3})\s*%",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal decimal? Total, Transferred;
        internal string Scope;
        internal bool Rounded;
        internal bool Historical;
        internal int? ReportedPercent;
        internal DateTime? ReadingAt;
        internal decimal? Remaining { get { return Total - Transferred; } }
        internal int? Percent
        {
            get { return Total > 0 && Transferred.HasValue ? (int?)(100 * Transferred.Value / Total.Value) : ReportedPercent; }
        }

        internal static JobProgress From(SyncSnapshot snapshot)
        {
            if (snapshot.Health != null && snapshot.Health.Light == HealthLight.Green)
                return new JobProgress { Scope = "OneDrive is up to date. No active transfer." };

            bool recentClient = !snapshot.ClientLastSeen.HasValue ||
                snapshot.CheckedAt - snapshot.ClientLastSeen.Value <= TimeSpan.FromSeconds(7);
            var activeAccounts = snapshot.Client.Where(item => snapshot.Running && recentClient && item.State == ProviderState.Syncing)
                .GroupBy(item => item.Account, StringComparer.OrdinalIgnoreCase).ToArray();
            bool checkingChanges = activeAccounts.Length > 0 && activeAccounts.All(group =>
                group.Any(item => QueueTracker.IsLookingForChanges(item.ProgressText)));
            var clientValues = activeAccounts.Select(group => group.Select(item => ReadDescription(item.ProgressText))
                .FirstOrDefault(progress => progress != null)).Where(progress => progress != null).ToArray();
            if (clientValues.Length > 0)
                return new JobProgress { Total = clientValues.Sum(item => item.Total), Transferred = clientValues.Sum(item => item.Transferred),
                    Rounded = true, ReadingAt = snapshot.ClientLastSeen,
                    Scope = clientValues.Length == activeAccounts.Length ? "Reported by OneDrive" :
                        string.Format("Reported by OneDrive for {0} of {1} active accounts", clientValues.Length, activeAccounts.Length) };

            if (activeAccounts.Length == 1)
            {
                int? percent = activeAccounts[0].Select(item => ReadPercent(item.ProgressText)).FirstOrDefault(value => value.HasValue);
                if (percent.HasValue)
                    return new JobProgress { ReportedPercent = percent, ReadingAt = snapshot.ClientLastSeen,
                        Scope = "Percentage from OneDrive. Byte totals are unavailable." };
            }

            var usableReports = snapshot.Reports.Where(report => report.HasByteCounters && report.Queued > 0 &&
                (report.UploadCounter > 0 || report.DownloadCounter > 0)).ToArray();
            var fresh = usableReports.Where(report => snapshot.CheckedAt - report.ReportedAt <= QueueTracker.FreshReport)
                .ToArray();
            if (snapshot.Running && !checkingChanges && fresh.Length > 0) return FromReports(fresh, false);

            var visible = snapshot.Files.Where(file => file.InQueue).ToArray();
            var measured = visible.Where(file => file.Bytes != null).ToArray();
            if (snapshot.Running && measured.Length > 0)
                return new JobProgress { Total = measured.Sum(file => (decimal)file.Bytes.Total),
                    Transferred = measured.Sum(file => (decimal)file.Bytes.Completed),
                    ReadingAt = measured.Min(file => file.ReportedAt),
                    Scope = string.Format("Measured transfers for {0} of {1} listed files", measured.Length, visible.Length) };
            if (checkingChanges)
                return new JobProgress { Scope = "OneDrive is checking for changes. Transfer details will appear when reported." };
            if (usableReports.Length > 0 && snapshot.Health != null &&
                (snapshot.Health.Busy || !snapshot.Running || snapshot.Health.Queued > 0))
                return FromReports(usableReports, true);
            if (!snapshot.Running && snapshot.ReadError == null)
                return new JobProgress { Scope = "Start OneDrive to see current transfer progress." };
            return new JobProgress { Scope = visible.Length > 0
                ? "Windows reports file activity. Job percentage and byte totals are unavailable."
                : "Waiting for a OneDrive percentage or byte totals." };
        }

        private static JobProgress FromReports(ClientReport[] reports, bool historical)
        {
            decimal moved = reports.Sum(report => report.Transferred);
            decimal remaining = reports.Sum(report => report.Remaining);
            string time = reports.Min(report => report.ReportedAt).ToLocalTime().ToString("t");
            string accounts = reports.Length == 1 ? reports[0].Account : reports.Length + " accounts";
            return new JobProgress
            {
                Total = moved + remaining, Transferred = moved, Historical = historical,
                ReadingAt = reports.Min(report => report.ReportedAt),
                Scope = string.Format("{0} · {1} · {2}", historical ? "Historical queue snapshot" : "OneDrive queue snapshot",
                    time, accounts)
            };
        }

        internal static JobProgress ReadDescription(string status)
        {
            var match = ClientAmounts.Match(status ?? "");
            decimal completed, total;
            if (!match.Success || !TryBytes(match.Groups["done"].Value, match.Groups["doneUnit"].Value, out completed) ||
                !TryBytes(match.Groups["total"].Value, match.Groups["totalUnit"].Value, out total) ||
                total <= 0 || completed > total) return null;
            return new JobProgress { Total = total, Transferred = completed, Rounded = true };
        }

        internal static int? ReadPercent(string status)
        {
            var match = ClientPercentage.Match(status ?? "");
            int percent;
            return match.Success && int.TryParse(match.Groups["value"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out percent) && percent <= 100 ? (int?)percent : null;
        }

        private static bool TryBytes(string amount, string unit, out decimal bytes)
        {
            const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands;
            if (!decimal.TryParse(amount, style, CultureInfo.CurrentCulture, out bytes) &&
                !decimal.TryParse(amount, style, CultureInfo.InvariantCulture, out bytes)) return false;
            if (bytes < 0 || bytes > 10000000000m) return false;
            int power = Array.IndexOf(new[] { "B", "KB", "MB", "GB", "TB" }, unit.ToUpperInvariant());
            for (int i = 0; i < power; i++) bytes *= 1000m;
            return true;
        }

        internal static string Megabytes(decimal? bytes, bool approximate = false)
        {
            if (!bytes.HasValue) return "—";
            if (bytes.Value > 0 && bytes.Value < 10000) return "<0.01 MB";
            return (approximate ? "≈ " : "") + (bytes.Value / 1000000m).ToString("N2") + " MB";
        }
    }

    internal static class SyncIssueGuidance
    {
        internal static bool IsOrdinarilyExcluded(string path)
        {
            string name = System.IO.Path.GetFileName(path);
            return name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("~$", StringComparison.Ordinal) ||
                name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".lock", StringComparison.OrdinalIgnoreCase);
        }

        internal static string ForFileLock(string path)
        {
            const string reason = "Windows reports a sharing violation. ";
            switch (System.IO.Path.GetExtension(path).ToLowerInvariant())
            {
                case ".ost":
                case ".pst":
                    return reason + "Save your work and close Outlook or the app using this copy, then let OneDrive retry.";
                case ".psd":
                case ".psb":
                    return reason + "Save your work and close the document in Photoshop or the app using it, then let OneDrive retry.";
                case ".sqlite":
                case ".db":
                case ".accdb":
                case ".mdb":
                case ".qbw":
                    return reason + "Save your work and close the app using this database, then let OneDrive retry.";
                case ".vhd":
                case ".vhdx":
                case ".vmdk":
                case ".vdi":
                    return reason + "If a virtual machine is using this disk, shut down the VM normally before retrying.";
                default:
                    return reason + "Save your work and close the app using this file, then let OneDrive retry.";
            }
        }

        internal static string ExplainFile(FileTransfer file, bool feedDelayed, QueueHealth health, DateTime now)
        {
            if (feedDelayed || file.LastSeen || now - file.ReportedAt > QueueTracker.ObservationGrace)
                return "This is the last observed state. Check the OneDrive activity panel or refresh for a current reading.";
            if (file.CloudInSync)
                return "Windows confirms this file is in sync with OneDrive. Sync Report can show its earlier recorded states.";
            if (file.LockBlocked) return ForFileLock(file.Path);
            if (file.GitMetadataPending)
                return "Windows flagged this Git metadata file as pending. It appears in Details separately from the active sync queue. " +
                    "Check the OneDrive activity panel for a file-level update.";
            if (file.Status == "Outlook file excluded")
                return "Windows reports that this Outlook data file is excluded. Review the account's sync exclusions and check which copy Outlook uses.";
            if (file.Status == "Sync restriction" || file.Status == "File normally excluded") return file.Advisory;
            if (file.Phase == FilePhase.Attention)
                return "Windows reports a sync problem on this file. Open the OneDrive cloud icon to see the reported error and recovery options.";
            if (file.Phase == FilePhase.Paused)
                return "Windows reports that transfer is paused. Check the OneDrive cloud icon and resume syncing when ready.";
            if (file.InQueue && health != null && health.WatchForRestart && health.Light == HealthLight.Red)
                return "This file is still queued while OneDrive appears stalled. Check the activity panel for a file-specific error.";
            if (file.Phase == FilePhase.Syncing)
                return "Windows reports work in progress on this file. Wait for OneDrive to confirm that it is in sync.";
            string extension = System.IO.Path.GetExtension(file.Path).ToLowerInvariant();
            if (file.Phase == FilePhase.Risk && FileTransfer.IsMailData(file.Path))
            {
                string kind = extension == ".ost" ? "This is an Outlook offline mailbox cache (.ost)." : "This is an Outlook data file (.pst).";
                return kind + " Its backup status is unverified. Check which copy Outlook uses. If OneDrive reports it in use, save your work and close Outlook before checking again.";
            }
            if (extension == ".psd" || extension == ".psb")
                return "Windows lists this Photoshop file as pending. If OneDrive reports it in use, save and close the document and let OneDrive retry.";
            return "Windows lists this file as waiting to sync. Check the OneDrive activity panel if it stays pending.";
        }

        internal static string ForFile(string path, WindowsSync.FileMetadata data)
        {
            if (data.ReparseTag == 0xa0000003 || data.ReparseTag == 0xa000000c)
                return "OneDrive does not support syncing through junctions or symbolic links. Review the original file location.";
            if (data.Length > 250UL * 1024 * 1024 * 1024)
                return "This file exceeds OneDrive's 250 GB per-file sync limit.";
            if (path.Length > 520)
                return "This local path exceeds OneDrive's documented Windows sync path limit. Check the folder depth and file name.";
            string name = System.IO.Path.GetFileName(path);
            if (IsOrdinarilyExcluded(path))
                return "Microsoft lists this temporary or system name as excluded from sync. Save the real document under its normal name.";
            if (name.IndexOf("_vti_", StringComparison.OrdinalIgnoreCase) >= 0 || name != name.Trim(' '))
                return "This file name contains a pattern OneDrive restricts. Review the naming rules under Sync help.";
            return null;
        }

        internal static string ForStatus(string status)
        {
            string text = (status ?? "").ToLowerInvariant();
            if (text.Contains("file is corrupt") || text.Contains("file is damaged") || text.Contains("file appears to be corrupt"))
                return "Check whether the affected file opens correctly. Use OneDrive Version history if you need an earlier copy.";
            if (text.Contains("high service activity") || text.Contains("temporary sync delay"))
                return "OneDrive reports a service delay and says it will retry. Watch whether other files continue to move.";
            if (text.Contains("file is in use") || text.Contains("file is locked") || text.Contains("sharing violation"))
                return "OneDrive reports a file in use. Save and close the app using that file, then let OneDrive retry.";
            if (text.Contains("disk full") || text.Contains("disk is full") || text.Contains("not enough disk space") ||
                text.Contains("free up space on your device"))
                return "Check free space on the drive containing your OneDrive folder in Windows Storage settings.";
            if (text.Contains("storage is full") || text.Contains("out of storage") || text.Contains("quota"))
                return "Check the affected account's storage quota in OneDrive online.";
            if (text.Contains("path is too long") || text.Contains("invalid file name"))
                return "Check the name and folder path of the reported file. Microsoft lists the applicable restrictions under Sync help.";
            if (text.Contains("file too large") || text.Contains("file is too large"))
                return "Check the reported file's size against OneDrive's 250 GB per-file sync limit.";
            if (text.Contains("conflict") || text.Contains("duplicate file"))
                return "Review the versions named in the OneDrive activity panel before resolving the conflict.";
            if (text.Contains("sign in") || text.Contains("sign-in"))
                return "Open the OneDrive cloud icon to check the account and any sign-in prompt.";
            return null;
        }
    }
}
