using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ShapePath = System.Windows.Shapes.Path;

namespace OneDriveMonitor
{
    internal sealed class MonitorWindow : IDisposable
    {
        internal static readonly Brush Active = ColorBrush(0x14, 0x60, 0xac);
        internal static readonly Brush Neutral = ColorBrush(0x59, 0x5f, 0x6e);
        internal static readonly Brush Warning = ColorBrush(0x81, 0x53, 0x0c);
        internal static readonly Brush Error = ColorBrush(0xa5, 0x25, 0x32);
        internal static readonly Brush Confirmed = ColorBrush(0x16, 0x59, 0x36);
        internal static readonly Brush Upload = ColorBrush(0x00, 0x85, 0x75), Download = ColorBrush(0x74, 0x51, 0xc5);
        internal static readonly Brush Seen = ColorBrush(0x70, 0x5f, 0x9a), QueuedColor = ColorBrush(0xd4, 0x7c, 0x15);
        private static readonly Brush RedOn = ColorBrush(0xd1, 0x38, 0x48), RedOff = ColorBrush(0xe3, 0xb5, 0xb5);
        private static readonly Brush YellowOn = ColorBrush(0xd9, 0x9a, 0x16), YellowOff = ColorBrush(0xe9, 0xd5, 0xa8);
        private static readonly Brush GreenOn = ColorBrush(0x28, 0xa5, 0x58), GreenOff = ColorBrush(0xae, 0xd3, 0xb6);
        private static readonly Brush ConfirmedSurface = ColorBrush(0xe0, 0xf6, 0xe9), ConfirmedStroke = ColorBrush(0xaf, 0xdb, 0xc1);
        private static readonly Brush StatusSurface = ColorBrush(0xf8, 0xf9, 0xfc), StatusStroke = ColorBrush(0xe4, 0xe8, 0xef);
        private readonly Window window;
        private readonly ObservableCollection<FileRow> rows = new ObservableCollection<FileRow>();
        private readonly FileIconCache icons;
        private readonly StallPromptTimer stallTimer = new StallPromptTimer();
        private StallPrompt stallPrompt;
        private SyncReportWindow reportWindow;
        private readonly SyncMonitor monitor;
        private readonly ShapePath jobArc, statusWheel;
        private readonly FrameworkElement jobStart;
        private readonly FrameworkElement jobByteMetrics;
        private readonly RotateTransform wheelRotation;
        private readonly TextBlock monitorState, monitorTime, monitorAlert, jobPhase, jobTiming;
        private TimeSpan wheelPeriod;
        private readonly ProgressBar uploadBar, downloadBar;
        private readonly TextBlock uploadRate, downloadRate, rateScope, feedStatus;
        private readonly TextBlock queueEvidence, rateTitle, jobQueue, reportStatus;
        private readonly WrapPanel queueLegend;
        private readonly GridLength[] previousLegendWidths = new GridLength[5];
        private readonly ColumnDefinition[] queueSlices;
        private readonly Border queueChart;
        private readonly ToggleButton advisoryToggle;
        private readonly DispatcherTimer watchdog;
        private SyncSnapshot latestSnapshot;
        private readonly Stopwatch sampleAge = Stopwatch.StartNew();
        private readonly TextBlock overallState, overallDetail, overallPercent, fileCount, folderCount, emptyTitle, emptyDetail;
        private readonly Border statusHeader, outlookStatus;
        private readonly TextBlock outlookSummary;
        private readonly FrameworkElement statusLights, syncConfirmedMark;
        private readonly System.Windows.Shapes.Ellipse redLight, yellowLight, greenLight;
        private readonly FrameworkElement empty;
        private readonly Button foldersButton, restartButton;
        private readonly TextBlock totalBytes, transferredBytes, remainingBytes, metricScope, guidance, diagnostics, feedback;
        private bool restarting;
        private string[] roots = new string[0];
        private HwndSource source;
        private uint[] notifications = new uint[0];

        internal MonitorWindow(Window window) : this(window, true) { }

        internal MonitorWindow(Window window, bool watch)
        {
            this.window = window;
            icons = new FileIconCache(window.Dispatcher);
            icons.Resolved += key =>
            {
                foreach (var row in rows.Where(item => item.IconKey == key)) row.NotifyIcon();
            };
            jobArc = Control<ShapePath>("JobArc");
            jobStart = Control<FrameworkElement>("JobStart");
            jobByteMetrics = Control<FrameworkElement>("JobByteMetrics");
            jobQueue = Control<TextBlock>("JobQueue");
            jobPhase = Control<TextBlock>("JobPhase");
            jobTiming = Control<TextBlock>("JobTiming");
            reportStatus = Control<TextBlock>("ReportStatus");
            Control<ShapePath>("JobTrack").Data = Arc(1);
            statusWheel = Control<ShapePath>("StatusWheel");
            wheelRotation = (RotateTransform)statusWheel.RenderTransform;
            monitorState = Control<TextBlock>("MonitorState");
            monitorTime = Control<TextBlock>("MonitorTime");
            monitorAlert = Control<TextBlock>("MonitorAlert");
            uploadBar = Control<ProgressBar>("UploadRateBar");
            downloadBar = Control<ProgressBar>("DownloadRateBar");
            uploadRate = Control<TextBlock>("UploadSpeed");
            downloadRate = Control<TextBlock>("DownloadSpeed");
            rateScope = Control<TextBlock>("RateScope");
            rateTitle = Control<TextBlock>("RateTitle");
            queueEvidence = Control<TextBlock>("QueueEvidence");
            feedStatus = Control<TextBlock>("FeedStatus");
            queueLegend = Control<WrapPanel>("QueueLegend");
            queueChart = Control<Border>("QueueChart");
            advisoryToggle = Control<ToggleButton>("AdvisoryToggle");
            advisoryToggle.Checked += (sender, args) => ApplyFileView(latestSnapshot);
            advisoryToggle.Unchecked += (sender, args) => ApplyFileView(latestSnapshot);
            queueSlices = new[] { "ActiveSlice", "QueuedSlice", "AlertSlice", "SeenSlice", "AdvisorySlice" }
                .Select(Control<ColumnDefinition>).ToArray();
            ShowQueueChart(new FileTransfer[0]);
            overallState = Control<TextBlock>("OverallState");
            overallDetail = Control<TextBlock>("OverallDetail");
            statusHeader = Control<Border>("StatusHeader");
            statusLights = Control<FrameworkElement>("StatusLights");
            syncConfirmedMark = Control<FrameworkElement>("SyncConfirmedMark");
            outlookStatus = Control<Border>("OutlookStatus");
            outlookSummary = Control<TextBlock>("OutlookSummary");
            overallPercent = Control<TextBlock>("OverallPercent");
            fileCount = Control<TextBlock>("FileCount");
            folderCount = Control<TextBlock>("FolderCount");
            emptyTitle = Control<TextBlock>("EmptyTitle");
            emptyDetail = Control<TextBlock>("EmptyDetail");
            redLight = Control<System.Windows.Shapes.Ellipse>("RedLight");
            yellowLight = Control<System.Windows.Shapes.Ellipse>("YellowLight");
            greenLight = Control<System.Windows.Shapes.Ellipse>("GreenLight");
            empty = Control<FrameworkElement>("Empty");
            foldersButton = Control<Button>("FoldersButton");
            restartButton = Control<Button>("RestartButton");
            totalBytes = Control<TextBlock>("TotalBytes");
            transferredBytes = Control<TextBlock>("TransferredBytes");
            remainingBytes = Control<TextBlock>("RemainingBytes");
            metricScope = Control<TextBlock>("MetricScope");
            guidance = Control<TextBlock>("Guidance");
            diagnostics = Control<TextBlock>("DiagnosticsSummary");
            feedback = Control<TextBlock>("RecoveryFeedback");
            Control<ListBox>("Files").ItemsSource = rows;

            var pin = Control<ToggleButton>("PinButton");
            pin.Checked += (sender, args) => { window.Topmost = true; pin.Content = "Unpin window"; };
            pin.Unchecked += (sender, args) => { window.Topmost = false; pin.Content = "Pin window"; };
            Control<Button>("RefreshButton").Click += (sender, args) => { if (monitor != null) monitor.Refresh(); };
            Control<Button>("MinimizeButton").Click += (sender, args) => SystemCommands.MinimizeWindow(window);
            Control<Button>("MaximizeButton").Click += (sender, args) =>
            {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            };
            Control<Button>("CloseButton").Click += (sender, args) => SystemCommands.CloseWindow(window);
            restartButton.Click += async (sender, args) => await RestartClient();
            foldersButton.Click += OpenFolders;
            Control<Button>("HelpButton").Click += OpenHelp;
            Control<Button>("ReportButton").Click += (sender, args) => OpenReport();
            Control<ListBox>("Files").AddHandler(Button.ClickEvent, new RoutedEventHandler(HandleFileAction), true);
            window.SourceInitialized += (sender, args) =>
            {
                source = (HwndSource)PresentationSource.FromVisual(window);
                source.AddHook(ReceiveShellChange);
            };
            window.Closed += (sender, args) =>
            {
                StopShellNotifications();
                CloseStallPrompt();
            };

            if (watch)
            {
                monitor = new SyncMonitor(snapshot =>
                {
                    if (!window.Dispatcher.HasShutdownStarted)
                        window.Dispatcher.BeginInvoke(new Action(() => Apply(snapshot)));
                });
                watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                watchdog.Tick += (sender, args) => CheckFeedAge(sampleAge.Elapsed);
                watchdog.Start();
            }
        }

        public void Dispose()
        {
            if (monitor != null) monitor.Dispose();
            if (watchdog != null) watchdog.Stop();
            icons.Dispose();
        }

        private T Control<T>(string name) where T : class
        {
            return window.FindName(name) as T;
        }

        internal void Apply(SyncSnapshot snapshot)
        {
            latestSnapshot = snapshot;
            sampleAge.Restart();
            bool clientDelayed = snapshot.ClientLastSeen.HasValue &&
                snapshot.CheckedAt - snapshot.ClientLastSeen.Value > TimeSpan.FromSeconds(7);
            SetText(feedStatus, clientDelayed
                ? "OneDrive’s status feed is delayed. Showing its reading from " +
                    snapshot.ClientLastSeen.Value.ToLocalTime().ToString("t") + "." : null);
            if (!roots.SequenceEqual(snapshot.Roots, StringComparer.OrdinalIgnoreCase))
            {
                roots = snapshot.Roots;
                StopShellNotifications();
                if (source != null && monitor != null)
                    notifications = roots.Select(root => WindowsSync.ListenForShellChanges(source.Handle, root))
                        .Where(registration => registration != 0).ToArray();
            }
            foldersButton.IsEnabled = roots.Length != 0;
            var health = snapshot.Health ?? new QueueTracker().Evaluate(snapshot);
            var light = restarting ? HealthLight.Yellow : health.Light;
            OverallStatus(restarting ? "Restarting OneDrive…" : health.State, light);
            ShowMonitorActivity(clientDelayed && light == HealthLight.Green ? HealthLight.Yellow : light,
                light == HealthLight.Red ? "Monitor checking · warning" :
                snapshot.ReadError != null ? "Monitor checking · retrying" : clientDelayed ? "Checking Windows" : "Monitor checking", true);
            monitorTime.Text = "Last checked " + snapshot.CheckedAt.ToLocalTime().ToString("T");
            if (!restarting) restartButton.Content = snapshot.Running ? "Restart OneDrive" : "Start OneDrive";
            SetText(overallDetail, light == HealthLight.Green || string.IsNullOrWhiteSpace(health.ClientDetail)
                ? null : "OneDrive says " + health.ClientDetail);
            ShowOutlookStatus(snapshot, restarting);
            ShowQueueEvidence(health);
            SetText(guidance, health.Guidance);

            ShowJobProgress(snapshot.Progress ?? JobProgress.From(snapshot), snapshot.Files, health, snapshot.CheckedAt);
            SetText(reportStatus, snapshot.ReportError);
            ShowRates(snapshot.Rates);
            ApplyFileView(snapshot);
            ShowDiagnostics(snapshot, health);
            UpdateStallPrompt(health, snapshot.CheckedAt);
            folderCount.Text = string.Format("{0} {1}", roots.Length, roots.Length == 1 ? "sync folder" : "sync folders");
        }

        private void ShowJobProgress(JobProgress progress, FileTransfer[] files, QueueHealth health, DateTime checkedAt)
        {
            overallPercent.Text = progress.Percent.HasValue ? (progress.Rounded ? "≈ " : "") + progress.Percent + "%" : "—";
            System.Windows.Automation.AutomationProperties.SetName(overallPercent, progress.Percent.HasValue
                ? "Job completion " + overallPercent.Text : "Job completion unavailable");
            overallPercent.Foreground = progress.Historical ? Neutral : Active;
            double fraction = progress.Total > 0 && progress.Transferred.HasValue
                ? (double)(progress.Transferred.Value / progress.Total.Value) : progress.Percent.GetValueOrDefault() / 100d;
            jobArc.Data = Arc(fraction);
            jobStart.Visibility = progress.Percent.HasValue && fraction == 0 ? Visibility.Visible : Visibility.Collapsed;
            jobArc.Opacity = jobStart.Opacity = progress.Historical ? 0.55 : 1;
            totalBytes.Text = JobProgress.Megabytes(progress.Total, progress.Rounded);
            transferredBytes.Text = JobProgress.Megabytes(progress.Transferred, progress.Rounded);
            remainingBytes.Text = JobProgress.Megabytes(progress.Remaining, progress.Rounded);
            jobByteMetrics.Visibility = progress.Total.HasValue ? Visibility.Visible : Visibility.Collapsed;
            metricScope.Text = progress.Scope;
            jobPhase.Text = health.Light == HealthLight.Green ? "No active job" : health.State;
            jobPhase.Foreground = health.Light == HealthLight.Red ? Error : health.Light == HealthLight.Green ? Confirmed : Active;
            SetText(jobTiming, health.LastChange.HasValue
                ? "Last queue or transfer change at " + health.LastChange.Value.ToLocalTime().ToString("T") +
                    (health.WatchForRestart && health.Light == HealthLight.Red
                    ? string.Format(" · unchanged for {0:N0} min", Math.Floor((checkedAt - health.LastChange.Value).TotalMinutes)) : "")
                : null);

            var counts = files.Where(file => file.InQueue).ToLookup(file => file.Phase);
            var status = new[] { FilePhase.Syncing, FilePhase.Pending, FilePhase.Paused, FilePhase.Attention };
            var labels = new[] { "active", "pending", "paused", "need attention" };
            var summary = status.Select((phase, index) => new { Count = counts[phase].Count(), Label = labels[index] })
                .Where(item => item.Count > 0).Select(item => string.Format("{0:N0} {1}", item.Count, item.Label)).ToList();
            if (health.Queued > (ulong)health.WindowsQueue)
                summary.Add(health.WindowsQueue == 0 ? string.Format("{0:N0} queued or active. File details unavailable.", health.Queued) :
                    string.Format("{0:N0} queued or active across OneDrive", health.Queued));
            SetText(jobQueue, string.Join(" · ", summary));
        }

        private void ShowQueueEvidence(QueueHealth health)
        {
            var lines = new System.Collections.Generic.List<string>();
            if (health.WindowsQueue > 0)
                lines.Add(string.Format("Windows file status shows {0:N0} {1} pending, active, or needing attention ({2} in file sizes).",
                    health.WindowsQueue, health.WindowsQueue == 1 ? "file" : "files", JobProgress.Megabytes(health.WindowsQueueBytes)));
            if (health.GitPending > 0)
                lines.Add(string.Format("Windows marks {0:N0} Git metadata {1} in .git as pending ({2}). See Details for their paths.",
                    health.GitPending, health.GitPending == 1 ? "file" : "files", JobProgress.Megabytes(health.GitPendingBytes)));
            if (health.Busy && health.Queued == 0)
                lines.Add("OneDrive has not reported a current queue count or identified an active file.");
            if (health.Queued == 0 && health.PreviousQueue > 0 && health.PreviousQueueAt.HasValue)
                lines.Add(string.Format("Last queue reading at {0:t} showed {1:N0}.",
                    health.PreviousQueueAt.Value.ToLocalTime(), health.PreviousQueue));
            SetText(queueEvidence, string.Join(Environment.NewLine, lines));
        }

        private void UpdateStallPrompt(QueueHealth health, DateTime checkedAt)
        {
            if (restarting || !stallTimer.ShouldShow(health, checkedAt))
            {
                CloseStallPrompt();
                return;
            }
            if (stallPrompt == null)
            {
                var prompt = new StallPrompt((Style)window.FindResource("ControlButton"),
                    async () =>
                    {
                        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
                        window.Activate();
                        await RestartClient();
                    },
                    () =>
                    {
                        stallTimer.Snooze(DateTime.UtcNow);
                        CloseStallPrompt();
                    });
                prompt.Closed += (sender, args) =>
                {
                    if (stallPrompt != prompt) return;
                    stallPrompt = null;
                    stallTimer.Snooze(DateTime.UtcNow);
                };
                stallPrompt = prompt;
                prompt.Icon = window.Icon;
                prompt.SetReading(stallTimer.QueueCount, stallTimer.Waited);
                prompt.Show();
            }
            else stallPrompt.SetReading(stallTimer.QueueCount, stallTimer.Waited);
        }

        private void CloseStallPrompt()
        {
            var prompt = stallPrompt;
            stallPrompt = null;
            if (prompt != null) prompt.Close();
        }

        private static bool QuietAdvisory(FileTransfer file)
        {
            return file.GitMetadataPending || (file.Phase == FilePhase.Risk && !file.LockBlocked);
        }

        private void ApplyFileView(SyncSnapshot snapshot)
        {
            if (snapshot == null) return;
            int checks = snapshot.Files.Count(QuietAdvisory);
            int git = snapshot.Files.Count(file => file.GitMetadataPending);
            bool showAll = advisoryToggle.IsChecked == true;
            advisoryToggle.Visibility = checks > 0 ? Visibility.Visible : Visibility.Collapsed;
            advisoryToggle.Content = git > 0 ? (showAll ? "Hide details" : "Details") + " (" + checks + ")" :
                (showAll ? "Hide " : "Show ") + checks + (checks == 1 ? " advisory" : " advisories");
            advisoryToggle.ToolTip = git > 0 ? "Includes " + git + " Git metadata paths and " + (checks - git) + " file advisories."
                : "Show file advisories that have no current sync error.";
            FileTransfer[] files = showAll ? snapshot.Files : snapshot.Files.Where(file => !QuietAdvisory(file)).ToArray();
            SyncRows(files);
            ShowQueueChart(files);
            fileCount.Text = rows.Count + (rows.Count == 1 ? " file shown" : " files shown");
            empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (rows.Count == 0) ShowEmpty(snapshot, snapshot.Health ?? new QueueTracker().Evaluate(snapshot));
        }

        private static Geometry Arc(double fraction)
        {
            fraction = Math.Max(0, Math.Min(1, fraction));
            if (fraction == 0) return Geometry.Empty;
            const double start = 135 * Math.PI / 180;
            double sweep = fraction * 270 * Math.PI / 180;
            var path = new StreamGeometry();
            using (var context = path.Open())
            {
                context.BeginFigure(DialPoint(start), false, false);
                context.ArcTo(DialPoint(start + sweep), new Size(29, 29), 0,
                    sweep > Math.PI, SweepDirection.Clockwise, true, false);
            }
            path.Freeze();
            return path;
        }

        private static Point DialPoint(double angle)
        {
            return new Point(35 + 29 * Math.Cos(angle), 35 + 29 * Math.Sin(angle));
        }

        private void ShowRates(TransferRates rates)
        {
            decimal? up = rates == null ? null : rates.Upload;
            decimal? down = rates == null ? null : rates.Download;
            rateTitle.Text = rates != null && rates.Historical ? "Last reported transfer speed" : "Transfer speed";
            uploadRate.Text = SpeedText(up, rates != null && rates.Estimated);
            downloadRate.Text = SpeedText(down, rates != null && rates.Estimated);
            var limit = (double)Math.Max(1000000m, Math.Ceiling(Math.Max(up.GetValueOrDefault(),
                down.GetValueOrDefault()) / 1000000m) * 1000000m);
            uploadBar.Maximum = downloadBar.Maximum = limit;
            uploadBar.Value = (double)up.GetValueOrDefault();
            downloadBar.Value = (double)down.GetValueOrDefault();
            uploadBar.Opacity = downloadBar.Opacity = rates != null && rates.Historical ? 0.75 : 1;
            var scope = rates == null ? "Live rates are unavailable" : rates.Scope;
            rateScope.Text = scope;
            rateScope.ToolTip = rates == null ? null : scope + " · shared scale 0–" + (limit / 1000000d).ToString("N0") + " MB/s";
        }

        private static string SpeedText(decimal? value, bool approximate)
        {
            return value.HasValue ? JobProgress.Megabytes(value, approximate) + "/s" : "—";
        }

        private void ShowQueueChart(FileTransfer[] files)
        {
            var values = new[] { files.Count(file => !file.LastSeen && file.Phase == FilePhase.Syncing),
                files.Count(file => !file.LastSeen && !file.GitMetadataPending &&
                    (file.Phase == FilePhase.Pending || file.Phase == FilePhase.Paused)),
                files.Count(file => !file.LastSeen && file.Phase == FilePhase.Attention),
                files.Count(file => file.LastSeen), files.Count(file => !file.LastSeen && (file.Phase == FilePhase.Risk || file.GitMetadataPending)) };
            var labels = new[] { "active", "queued or paused", "with errors", "last seen",
                files.Any(file => file.GitMetadataPending) ? "local details" : "advisories" };
            var colors = new[] { Upload, QueuedColor, Error, Seen, Neutral };
            bool changed = false;
            for (int index = 0; index < values.Length; index++)
            {
                var width = values[index] == 0 ? new GridLength(0) : new GridLength(values[index], GridUnitType.Star);
                changed |= previousLegendWidths[index] != width;
                previousLegendWidths[index] = width;
                queueSlices[index].Width = width;
            }
            queueChart.Visibility = files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!changed) return;
            queueLegend.Children.Clear();
            for (int index = 0; index < values.Length; index++)
            {
                if (values[index] == 0) continue;
                string label = index == 4 && values[index] == 1 && labels[index] == "advisories" ? "advisory" : labels[index];
                var item = new TextBlock { Text = values[index] + " " + label,
                    Foreground = colors[index], FontSize = 11, FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 12, 0) };
                queueLegend.Children.Add(item);
            }
        }

        private void OverallStatus(string state, HealthLight light)
        {
            if (overallState.Text != state) overallState.Text = state;
            bool confirmed = light == HealthLight.Green;
            statusHeader.Background = confirmed ? ConfirmedSurface : StatusSurface;
            statusHeader.BorderBrush = confirmed ? ConfirmedStroke : StatusStroke;
            overallState.Foreground = confirmed ? Confirmed : window.Foreground;
            syncConfirmedMark.Visibility = confirmed ? Visibility.Visible : Visibility.Collapsed;
            statusLights.Visibility = confirmed ? Visibility.Collapsed : Visibility.Visible;
            redLight.Fill = light == HealthLight.Red ? RedOn : RedOff;
            yellowLight.Fill = light == HealthLight.Yellow ? YellowOn : YellowOff;
            greenLight.Fill = light == HealthLight.Green ? GreenOn : GreenOff;
        }

        private void ShowOutlookStatus(SyncSnapshot snapshot, bool delayed)
        {
            var files = snapshot == null ? new FileTransfer[0] :
                snapshot.Files.Where(file => FileTransfer.IsMailData(file.Path)).ToArray();
            outlookStatus.Visibility = files.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (files.Length == 0) return;

            var parts = new System.Collections.Generic.List<string> { "Outlook data files" };
            bool allConfirmed = false;
            if (delayed || snapshot.ReadError != null || !snapshot.Running)
                parts.Add("waiting for a fresh check");
            else
            {
                var fresh = files.Where(file => !file.LastSeen &&
                    snapshot.CheckedAt - file.ReportedAt <= TimeSpan.FromSeconds(15)).ToArray();
                int confirmed = fresh.Count(file => file.CloudInSync);
                int issues = fresh.Count(file => file.LockBlocked || file.Phase == FilePhase.Attention);
                int pending = fresh.Count(file => file.InQueue && !file.LockBlocked && file.Phase != FilePhase.Attention);
                int unverified = files.Length - confirmed - issues - pending;
                if (confirmed > 0) parts.Add(string.Format("{0:N0} backed up and synced", confirmed));
                if (issues > 0) parts.Add(string.Format("{0:N0} {1} attention", issues, issues == 1 ? "needs" : "need"));
                if (pending > 0) parts.Add(string.Format("{0:N0} queued or active", pending));
                if (unverified > 0) parts.Add(string.Format("{0:N0} unverified", unverified));
                allConfirmed = confirmed == files.Length;
            }
            string text = string.Join(" · ", parts);
            if (outlookSummary.Text != text) outlookSummary.Text = text;
            outlookStatus.Background = allConfirmed ? ConfirmedSurface : StatusSurface;
            outlookSummary.Foreground = allConfirmed ? Confirmed : Neutral;
        }

        private void ShowMonitorActivity(HealthLight light, string state, bool receivingChecks)
        {
            if (monitorState.Text != state) monitorState.Text = state;
            statusWheel.Stroke = light == HealthLight.Green ? GreenOn : light == HealthLight.Yellow ? YellowOn : RedOn;
            monitorAlert.Visibility = light == HealthLight.Red ? Visibility.Visible : Visibility.Collapsed;
            var period = receivingChecks && light != HealthLight.Red && SystemParameters.ClientAreaAnimation
                ? TimeSpan.FromSeconds(light == HealthLight.Green ? 1.8 : 3.5)
                : TimeSpan.Zero;
            if (period == wheelPeriod) return;
            wheelPeriod = period;
            if (period == TimeSpan.Zero)
            {
                wheelRotation.BeginAnimation(RotateTransform.AngleProperty, null);
                return;
            }
            double angle = wheelRotation.Angle % 360;
            var animation = new DoubleAnimation(angle, angle + 360, new Duration(period))
            { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(animation, 24);
            wheelRotation.BeginAnimation(RotateTransform.AngleProperty, animation);
        }

        private void CheckFeedAge(TimeSpan age)
        {
            if (age <= TimeSpan.FromSeconds(15)) return;
            OverallStatus("Sync status delayed", HealthLight.Yellow);
            ShowMonitorActivity(HealthLight.Red, "Monitor delayed", false);
            ShowOutlookStatus(latestSnapshot, true);
            SetText(feedStatus, "Windows status feed is delayed. The last reading is still visible. If it stays delayed, reopen the monitor.");
            CloseStallPrompt();
        }

        private async Task RestartClient()
        {
            if (restarting) return;
            stallTimer.Reset();
            CloseStallPrompt();
            restarting = true;
            restartButton.IsEnabled = false;
            OverallStatus("Restarting OneDrive…", HealthLight.Yellow);
            ShowOutlookStatus(latestSnapshot, true);
            SetText(feedback, "Closing and reopening the OneDrive desktop client…");
            try { SetText(feedback, await Task.Run(() => OneDriveClient.Restart())); }
            catch (Win32Exception) { SetText(feedback, "Windows could not restart OneDrive. Open OneDrive from the Start menu."); }
            catch (InvalidOperationException) { SetText(feedback, "OneDrive changed state during restart. Check the OneDrive cloud icon."); }
            finally
            {
                restarting = false;
                restartButton.IsEnabled = true;
                if (monitor != null) monitor.Refresh();
            }
        }

        private void ShowDiagnostics(SyncSnapshot snapshot, QueueHealth health)
        {
            var lines = snapshot.Reports.Select(report =>
            {
                var headline = string.Format("{0} report at {1:t} · {2:N0} upload{3} · {4:N0} download{5} queued",
                    report.Account == "Personal" ? "Personal" : "Work",
                    report.ReportedAt.ToLocalTime(), report.Uploads, report.Uploads == 1 ? "" : "s",
                    report.Downloads, report.Downloads == 1 ? "" : "s");
                if (!report.HasByteCounters || report.Queued == 0) return headline;
                decimal moved = report.Transferred;
                decimal remaining = report.Remaining;
                decimal total = moved + remaining;
                if (total == 0) return headline;
                return string.Format("{0}\nAt that time · {1} total · {2} moved · {3} left · {4}%",
                    headline, JobProgress.Megabytes(total), JobProgress.Megabytes(moved),
                    JobProgress.Megabytes(remaining), (int)(100 * moved / total));
            }).ToList();
            if (health.LastChange.HasValue)
                lines.Insert(0, "Latest change in queue, phase, or reported progress at " + health.LastChange.Value.ToLocalTime().ToString("t"));
            SetText(diagnostics, string.Join(Environment.NewLine, lines));
            diagnostics.ToolTip = snapshot.Reports.Length == 0 ? null : string.Join(Environment.NewLine, snapshot.Reports
                .Select(report => string.Format("{0}, recorded {1:g}\nUploaded {2} · Downloaded {3}\nRemaining upload {4} · Remaining download {5}",
                    report.Account, report.ReportedAt.ToLocalTime(), JobProgress.Megabytes(report.Uploaded),
                    JobProgress.Megabytes(report.Downloaded), JobProgress.Megabytes(report.UploadCounter),
                    JobProgress.Megabytes(report.DownloadCounter))));
        }

        private IntPtr ReceiveShellChange(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message != WindowsSync.ShellChangeMessage || monitor == null) return IntPtr.Zero;
            string path = WindowsSync.ReadShellChange(wParam, lParam);
            if (path != null) monitor.QueueChange(path);
            handled = true;
            return IntPtr.Zero;
        }

        private void StopShellNotifications()
        {
            foreach (uint registration in notifications) WindowsSync.SHChangeNotifyDeregister(registration);
            notifications = new uint[0];
        }

        private static void SetText(TextBlock element, string value)
        {
            element.Text = value ?? "";
            element.Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowEmpty(SyncSnapshot snapshot, QueueHealth health)
        {
            if (snapshot.ReadError != null)
            {
                emptyTitle.Text = "File activity unavailable";
                emptyDetail.Text = "The monitor will try again in a moment.";
            }
            else if (!snapshot.Running)
            {
                emptyTitle.Text = "Waiting for OneDrive";
                emptyDetail.Text = "Start the OneDrive desktop app to see file activity here.";
            }
            else if (snapshot.Roots.Length == 0)
            {
                emptyTitle.Text = "Waiting for a sync folder";
                emptyDetail.Text = "Sign in to the OneDrive desktop app and finish setting up a folder.";
            }
            else if (health.Busy || health.Queued > 0)
            {
                emptyTitle.Text = "OneDrive hasn't named the queued files";
                emptyDetail.Text = "The status above comes from OneDrive. Files appear here as Windows publishes their details.";
            }
            else
            {
                emptyTitle.Text = snapshot.Scanning ? "Looking for sync activity" : "No files in the activity list";
                emptyDetail.Text = "Files appear here when Windows reports a transfer, a pending change, or a sync issue.";
            }
        }

        private void SyncRows(FileTransfer[] files)
        {
            var paths = new System.Collections.Generic.HashSet<string>(
                files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase);
            for (int index = rows.Count - 1; index >= 0; index--)
                if (!paths.Contains(rows[index].FullPath)) rows.RemoveAt(index);
            var current = rows.ToDictionary(row => row.FullPath, StringComparer.OrdinalIgnoreCase);
            // Keep existing rows in place while their progress changes.
            foreach (var file in files)
            {
                FileRow row;
                if (current.TryGetValue(file.Path, out row)) row.Apply(file);
                else rows.Add(new FileRow(file, icons));
            }
        }

        private void HandleFileAction(object sender, RoutedEventArgs args)
        {
            var button = args.OriginalSource as Button;
            var row = button == null ? null : button.DataContext as FileRow;
            if (row == null) return;
            if (button.Name == "FileHelpButton")
            {
                var snapshot = latestSnapshot;
                bool delayed = snapshot == null || snapshot.ReadError != null || sampleAge.Elapsed > TimeSpan.FromSeconds(15);
                var health = snapshot == null ? null : snapshot.Health;
                MessageBox.Show(window, row.Explain(delayed, health), "File sync details", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (button.Name != "FileExplorerButton") return;
            try
            {
                SetText(feedback, WindowsSync.SelectInExplorer(row.FullPath) ? "File selected in Explorer." :
                    "Opened the folder in Explorer. The file couldn't be selected.");
            }
            catch (IOException) { SetText(feedback, "The file's folder is no longer available at its recorded path."); }
            catch (Win32Exception) { SetText(feedback, "Windows couldn't open File Explorer for this file."); }
        }

        private void OpenFolders(object sender, RoutedEventArgs args)
        {
            if (roots.Length == 1)
            {
                OpenFolder(roots[0]);
                return;
            }
            var menu = new ContextMenu { PlacementTarget = foldersButton, Placement = PlacementMode.Top };
            foreach (var root in roots)
            {
                var item = new MenuItem { Header = new TextBlock { Text = root }, Tag = root };
                item.Click += (source, click) => OpenFolder((string)((MenuItem)source).Tag);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private void OpenHelp(object sender, RoutedEventArgs args)
        {
            var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Top };
            var topics = new[]
            {
                new[] { "Stuck processing changes or files in use",
                    "https://support.microsoft.com/en-us/onedrive/troubleshoot-onedrive-sync-issues-stuck-on-processing-changes" },
                new[] { "Outlook data files",
                    "https://support.microsoft.com/en-us/onedrive/how-to-remove-an-outlook-pst-data-file-from-onedrive" },
                new[] { "File names, sizes, paths, and exclusions",
                    "https://support.microsoft.com/en-us/onedrive/restrictions-and-limitations-in-onedrive-and-sharepoint" },
                new[] { "Storage, account, and connection errors",
                    "https://support.microsoft.com/en-us/onedrive/what-do-the-onedrive-error-codes-mean" }
            };
            foreach (string[] topic in topics)
            {
                var item = new MenuItem { Header = topic[0], Tag = topic[1] };
                item.Click += (source, click) =>
                {
                    try { using (Process.Start(new ProcessStartInfo((string)((MenuItem)source).Tag) { UseShellExecute = true })) { } }
                    catch (Win32Exception) { SetText(feedback, "Windows could not open the Microsoft support article."); }
                };
                menu.Items.Add(item);
            }
            var version = typeof(MonitorWindow).Assembly.GetName().Version;
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "SyncLantern version " + version, IsEnabled = false });
            menu.IsOpen = true;
        }

        private void OpenFolder(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Win32Exception)
            {
                MessageBox.Show(window, "Explorer couldn't open the sync folder.", window.Title,
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        internal void ShowDashboard()
        {
            if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
            window.Activate();
        }

        internal void OpenReport()
        {
            ShowDashboard();
            if (reportWindow != null) { reportWindow.Activate(); return; }
            reportWindow = new SyncReportWindow(window, () => sampleAge.Elapsed <= TimeSpan.FromSeconds(15) ? latestSnapshot : null, SyncHistory.Folder);
            reportWindow.Closed += (sender, args) => reportWindow = null;
            reportWindow.Show();
        }

        internal static Brush ColorBrush(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }
    }

    internal sealed class FileRow : INotifyPropertyChanged
    {
        private FileTransfer file;
        private readonly FileIconCache icons;
        private readonly string extension;
        private readonly int palette;
        private static readonly Brush[] TileColors = {
            MonitorWindow.ColorBrush(0xe1, 0xed, 0xff), MonitorWindow.ColorBrush(0xd9, 0xf1, 0xe9),
            MonitorWindow.ColorBrush(0xff, 0xe7, 0xe1), MonitorWindow.ColorBrush(0xe9, 0xe2, 0xfd),
            MonitorWindow.ColorBrush(0xff, 0xeb, 0xce), MonitorWindow.ColorBrush(0xdf, 0xf0, 0xf4)
        };
        private static readonly Brush[] TileInks = {
            MonitorWindow.ColorBrush(0x18, 0x53, 0xad), MonitorWindow.ColorBrush(0x17, 0x6a, 0x4e),
            MonitorWindow.ColorBrush(0xa3, 0x32, 0x35), MonitorWindow.ColorBrush(0x59, 0x39, 0x9b),
            MonitorWindow.ColorBrush(0x85, 0x4a, 0x12), MonitorWindow.ColorBrush(0x1b, 0x5e, 0x76)
        };
        public string FullPath { get { return file.Path; } }
        public string FileName { get { return Path.GetFileName(FullPath); } }
        public string ParentPath { get { return Path.GetDirectoryName(FullPath); } }
        public string ExplorerLabel { get { return "Show " + FileName + " in Explorer"; } }
        public string HelpLabel { get { return "Explain sync status for " + FileName; } }
        public string FileTypeLabel { get { return extension.Length == 0 ? "File" : extension.ToUpperInvariant() + " file"; } }
        public string ExtensionBadge { get {
            string value = extension.Length == 0 ? "FILE" : extension.Substring(1);
            return value.Substring(0, Math.Min(value.Length, 5)).ToUpperInvariant();
        } }
        internal string IconKey { get { return FileIconCache.KeyFor(extension); } }
        public ImageSource Icon { get { return icons == null ? null : icons.Get(IconKey); } }
        public Visibility ShowTypeBadge { get { return Icon == null ? Visibility.Visible : Visibility.Collapsed; } }
        public Brush IconTile { get { return TileColors[palette]; } }
        public Brush IconInk { get { return TileInks[palette]; } }
        public string Status { get {
            if (file.CloudInSync) return "Backed up and synced";
            string status = file.GitMetadataPending ? "Git metadata · pending upload" : file.Status;
            return file.LastSeen ? "Last seen " + file.ReportedAt.ToLocalTime().ToString("t") + " · " + status : status;
        } }
        public string SizeText { get { return JobProgress.Megabytes(file.FileSize); } }
        public string Advisory { get { return file.Advisory; } }
        public Visibility AdvisoryVisibility { get { return string.IsNullOrEmpty(Advisory) ? Visibility.Collapsed : Visibility.Visible; } }
        private TransferBytes DisplayBytes { get { return file.Bytes ?? file.PreviousBytes; } }
        public int Percent { get { return DisplayBytes == null ? 0 : (int)(100m * DisplayBytes.Completed / DisplayBytes.Total); } }
        public bool InProgress { get { return !file.LastSeen && DisplayBytes == null && file.Phase == FilePhase.Syncing; } }
        public Visibility ProgressVisibility { get { return file.Phase == FilePhase.Risk ? Visibility.Collapsed : Visibility.Visible; } }
        public Brush ProgressColor { get {
            if (file.LastSeen || (file.Bytes == null && DisplayBytes != null)) return MonitorWindow.Seen;
            if (file.Phase == FilePhase.Attention) return MonitorWindow.Error;
            if (file.Status == "Downloading") return MonitorWindow.Download;
            return file.Phase == FilePhase.Syncing ? MonitorWindow.Upload : MonitorWindow.QueuedColor;
        } }
        public Brush StatusColor { get { return file.CloudInSync ? MonitorWindow.Confirmed : file.LastSeen ? MonitorWindow.Seen :
            file.Phase == FilePhase.Syncing ? MonitorWindow.Active :
            file.Phase == FilePhase.Attention ? MonitorWindow.Error :
            file.Phase == FilePhase.Paused || file.Phase == FilePhase.Risk ? MonitorWindow.Warning : MonitorWindow.Neutral; } }
        public string ProgressText { get {
            if (file.CloudInSync) return "Confirmed by Windows at " + file.ReportedAt.ToLocalTime().ToString("t");
            var bytes = DisplayBytes;
            if (bytes == null) return file.LastSeen ? "Waiting for a fresh reading" : "Progress unavailable";
            string value = string.Format("{0}% · {1} moved · {2} left", Percent, JobProgress.Megabytes(bytes.Completed),
                JobProgress.Megabytes(bytes.Total - bytes.Completed));
            return file.Bytes == null ? "Last measured " + file.PreviousBytesAt.ToLocalTime().ToString("t") + " · " + value : value;
        } }
        public string ProgressHint { get { return Status + " · " + ProgressText; } }

        internal string Explain(bool feedDelayed, QueueHealth health)
        {
            var observed = file.ReportedAt.ToLocalTime().ToString("g");
            return FileName + "\n\n" + Status + " · " + observed + "\n\n" +
                SyncIssueGuidance.ExplainFile(file, feedDelayed, health, DateTime.UtcNow);
        }

        public event PropertyChangedEventHandler PropertyChanged;

        internal FileRow(FileTransfer file, FileIconCache icons = null)
        {
            this.file = file;
            this.icons = icons;
            extension = (Path.GetExtension(file.Path) ?? "").ToLowerInvariant();
            switch (extension)
            {
                case ".doc": case ".docx": case ".rtf": case ".pst": case ".ost": case ".msg": palette = 0; break;
                case ".xls": case ".xlsx": case ".xlsm": case ".csv": palette = 1; break;
                case ".pdf": case ".ppt": case ".pptx": palette = 2; break;
                case ".md": case ".mp4": case ".mov": case ".png": case ".jpg": palette = 3; break;
                case ".zip": case ".7z": case ".json": case ".xml": palette = 4; break;
                default: palette = 5; break;
            }
        }

        internal void NotifyIcon()
        {
            if (PropertyChanged == null) return;
            PropertyChanged(this, new PropertyChangedEventArgs("Icon"));
            PropertyChanged(this, new PropertyChangedEventArgs("ShowTypeBadge"));
        }

        internal void Apply(FileTransfer updated)
        {
            var old = file;
            file = updated;
            if (old.Status == updated.Status && old.Phase == updated.Phase && old.FileSize == updated.FileSize &&
                old.Advisory == updated.Advisory && old.LastSeen == updated.LastSeen && old.CloudInSync == updated.CloudInSync &&
                (!(old.LastSeen || old.CloudInSync) || old.ReportedAt == updated.ReportedAt) &&
                SameBytes(old.Bytes, updated.Bytes) && (updated.Bytes != null ||
                    (SameBytes(old.PreviousBytes, updated.PreviousBytes) && old.PreviousBytesAt == updated.PreviousBytesAt))) return;
            if (PropertyChanged != null)
                PropertyChanged(this, new PropertyChangedEventArgs(string.Empty));
        }

        private static bool SameBytes(TransferBytes left, TransferBytes right)
        {
            return left == null ? right == null : right != null && left.Completed == right.Completed && left.Total == right.Total;
        }
    }
}
