using System;
using System.Collections.Generic;
using System.Linq;

namespace OneDriveMonitor
{
    internal sealed class TransferRates
    {
        internal decimal? Upload, Download;
        internal DateTime At;
        internal bool Estimated, Historical;
        internal string Scope;
    }

    internal sealed class TransferTelemetry
    {
        private Dictionary<string, FileTransfer> previous = new Dictionary<string, FileTransfer>(StringComparer.OrdinalIgnoreCase);
        private TransferRates observedRate;
        private JobProgress lastProgress;
        private DateTime lastProgressAt;

        internal void Evaluate(SyncSnapshot snapshot)
        {
            var fileReadings = snapshot.Files.Where(file => file.InQueue && file.Bytes != null)
                .ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
            TrackRates(fileReadings.Values, snapshot.CheckedAt);
            previous = fileReadings;

            // Compare amounts on the same file or use OneDrive's own rate counters.
            // A missing reading is a gap in evidence, so do not show it as a zero rate.
            var reports = snapshot.Reports.Where(report => report.UploadRate.HasValue || report.DownloadRate.HasValue).ToArray();
            var rateReport = reports.OrderByDescending(report => report.ReportedAt).FirstOrDefault();
            bool fresh = rateReport != null && snapshot.CheckedAt - rateReport.ReportedAt <= TimeSpan.FromSeconds(20);
            if (fresh)
                snapshot.Rates = ForReport(rateReport, false, reports.Length);
            else if (observedRate != null && snapshot.CheckedAt - observedRate.At <= TimeSpan.FromSeconds(8))
                snapshot.Rates = observedRate;
            else if (rateReport != null)
                snapshot.Rates = ForReport(rateReport, true, reports.Length);

            var progress = JobProgress.From(snapshot);
            if (snapshot.Health != null && snapshot.Health.Light == HealthLight.Green)
                lastProgress = null;
            else if (progress.Percent.HasValue && !progress.Historical)
            {
                lastProgress = progress;
                lastProgressAt = progress.ReadingAt ?? snapshot.CheckedAt;
            }
            else if (lastProgress != null && snapshot.CheckedAt - lastProgressAt <= TimeSpan.FromMinutes(4) &&
                (!progress.ReadingAt.HasValue || lastProgressAt > progress.ReadingAt.Value))
            {
                progress = new JobProgress
                {
                    Total = lastProgress.Total, Transferred = lastProgress.Transferred, Historical = true,
                    ReportedPercent = lastProgress.ReportedPercent,
                    Rounded = lastProgress.Rounded, ReadingAt = lastProgressAt,
                    Scope = "Last measured progress at " + lastProgressAt.ToLocalTime().ToString("t") +
                        " · " + lastProgress.Scope
                };
            }
            snapshot.Progress = progress;
        }

        private void TrackRates(IEnumerable<FileTransfer> files, DateTime now)
        {
            decimal? upload = null, download = null;
            foreach (var file in files.Where(item => item.Phase == FilePhase.Syncing))
            {
                FileTransfer prior;
                if (!previous.TryGetValue(file.Path, out prior) || prior.Status != file.Status ||
                    prior.Bytes.Total != file.Bytes.Total || prior.Bytes.Completed >= file.Bytes.Completed) continue;
                double seconds = (file.ReportedAt - prior.ReportedAt).TotalSeconds;
                if (seconds < 0.5 || seconds > 12) continue;
                decimal rate = (file.Bytes.Completed - prior.Bytes.Completed) / (decimal)seconds;
                if (file.Status == "Uploading") upload = upload.GetValueOrDefault() + rate;
                if (file.Status == "Downloading") download = download.GetValueOrDefault() + rate;
            }
            if (upload.HasValue || download.HasValue)
                observedRate = new TransferRates
                {
                    Upload = upload, Download = download, Estimated = true, At = now,
                    Scope = "Estimated from observed file transfers"
                };
        }

        private static TransferRates ForReport(ClientReport report, bool historical, int accountCount)
        {
            string scope = historical ? "OneDrive report at " + report.ReportedAt.ToLocalTime().ToString("t") :
                "Reported by OneDrive";
            if (accountCount > 1) scope += " · " + report.Account;
            return new TransferRates { Upload = report.UploadRate, Download = report.DownloadRate,
                At = report.ReportedAt, Historical = historical, Scope = scope };
        }
    }
}
