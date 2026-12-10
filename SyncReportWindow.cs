using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.VisualBasic.FileIO;

namespace OneDriveMonitor
{
    internal sealed class SyncReportRow
    {
        public string ObservedAt { get; set; }
        public string Outcome { get; set; }
        public string Path { get; set; }
        public string Reason { get; set; }
        public string Action { get; set; }
        public string FileName { get { return Path.Length == 0 ? "OneDrive" : System.IO.Path.GetFileName(Path); } }
        public string Category
        {
            get
            {
                if (Outcome == "In sync") return "In sync";
                if (Outcome == "Pending" || Outcome == "In progress" || Outcome == "Paused") return "Waiting or active";
                if (Outcome == "Needs attention" || Outcome == "Queue may be stalled" || Outcome == "OneDrive status") return "Needs attention";
                return "Unverified or excluded";
            }
        }

        internal static IEnumerable<SyncReportRow> Read(string path)
        {
            if (!File.Exists(path)) yield break;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var csv = new TextFieldParser(stream))
            {
                csv.SetDelimiters(",");
                csv.HasFieldsEnclosedInQuotes = true;
                csv.TrimWhiteSpace = false;
                while (!csv.EndOfData)
                {
                    string[] fields;
                    try { fields = csv.ReadFields(); }
                    catch (MalformedLineException) { continue; }
                    if (fields == null || fields.Length != 5 || fields[0] == "Observed at") continue;
                    yield return new SyncReportRow
                    {
                        ObservedAt = fields[0], Path = fields[1], Outcome = fields[2], Reason = fields[3], Action = fields[4]
                    };
                }
            }
        }

        internal static IEnumerable<SyncReportRow> Current(SyncSnapshot snapshot)
        {
            if (snapshot == null) yield break;
            bool stalled = snapshot.Health != null && snapshot.Health.WatchForRestart && snapshot.Health.Light == HealthLight.Red;
            foreach (var file in snapshot.Files)
            {
                if (file.GitMetadataPending || (file.Phase == FilePhase.Risk && !file.CloudInSync && !file.LockBlocked &&
                    !string.Equals(file.Status, "Outlook file excluded", StringComparison.Ordinal))) continue;
                string outcome, action = file.Advisory;
                if (file.LastSeen) outcome = "Outcome unverified";
                else if (file.CloudInSync) outcome = "In sync";
                else if (file.LockBlocked || file.Phase == FilePhase.Attention) outcome = "Needs attention";
                else if (file.Phase == FilePhase.Paused) outcome = "Paused";
                else if (file.Phase == FilePhase.Risk) outcome = "Excluded";
                else if (stalled) outcome = "Queue may be stalled";
                else outcome = file.Phase == FilePhase.Syncing ? "In progress" : "Pending";
                if (outcome == "Queue may be stalled") action = snapshot.Health.Guidance;
                yield return new SyncReportRow
                {
                    ObservedAt = Stamp(file.ReportedAt), Path = file.Path, Outcome = outcome,
                    Reason = file.LastSeen ? "Last seen: " + file.Status : file.CloudInSync ? "Windows confirms this file is in sync." : file.Status,
                    Action = action ?? ""
                };
            }
        }

        internal static string Stamp(DateTime at)
        {
            return at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        }

        internal static IEnumerable<SyncReportRow> Latest(IEnumerable<SyncReportRow> rows)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return rows.Where(row => row.Path.Length == 0 || seen.Add(row.Path));
        }
    }

    internal sealed class SyncReportWindow : Window
    {
        private readonly Func<SyncSnapshot> current;
        private readonly string folder;
        private readonly ComboBox dates = new ComboBox { MinWidth = 110 };
        private readonly ComboBox filter = new ComboBox { MinWidth = 138 };
        private readonly CheckBox history = new CheckBox { Content = "All events", VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock summary = new TextBlock { Margin = new Thickness(0, 10, 0, 8), TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock feedback = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        private readonly DataGrid grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            SelectionMode = DataGridSelectionMode.Single, HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, RowBackground = Brushes.White,
            AlternatingRowBackground = MonitorWindow.ColorBrush(0xf5, 0xf8, 0xfd)
        };
        private SyncReportRow[] logged = new SyncReportRow[0], active = new SyncReportRow[0];
        private bool loading;

        internal SyncReportWindow(Window owner, Func<SyncSnapshot> current, string folder)
        {
            this.current = current;
            this.folder = folder;
            Owner = owner;
            Icon = owner.Icon;
            Title = "Sync Report · SyncLantern for OneDrive";
            Width = 1100;
            Height = 560;
            MinWidth = 690;
            MinHeight = 340;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = MonitorWindow.ColorBrush(0xec, 0xf2, 0xf9);
            FontFamily = owner.FontFamily;

            var layout = new DockPanel { Margin = new Thickness(16) };
            var header = new StackPanel();
            DockPanel.SetDock(header, Dock.Top);
            var toolbar = new WrapPanel();
            header.Children.Add(toolbar);
            filter.ItemsSource = new[] { "All outcomes", "In sync", "Waiting or active", "Needs attention", "Unverified or excluded" };
            filter.SelectedIndex = 0;
            System.Windows.Automation.AutomationProperties.SetName(dates, "Report date");
            System.Windows.Automation.AutomationProperties.SetName(filter, "Filter outcomes");
            toolbar.Children.Add(dates);
            filter.Margin = new Thickness(8, 0, 8, 0);
            toolbar.Children.Add(filter);
            toolbar.Children.Add(history);
            toolbar.Children.Add(Button(owner, "Refresh", async () => await LoadReport()));
            var locate = Button(owner, "Show in Explorer", LocateFile);
            locate.IsEnabled = false;
            toolbar.Children.Add(locate);
            toolbar.Children.Add(Button(owner, "Open CSV folder", OpenFolder));
            header.Children.Add(summary);
            layout.Children.Add(header);

            var notes = new StackPanel();
            DockPanel.SetDock(notes, Dock.Bottom);
            notes.Children.Add(feedback);
            notes.Children.Add(new TextBlock
            {
                Text = "In sync means Windows confirmed the sync state. File contents are not checked for corruption.",
                TextWrapping = TextWrapping.Wrap, Foreground = MonitorWindow.Neutral, Margin = new Thickness(0, 8, 0, 0)
            });
            layout.Children.Add(notes);
            AddColumn("Outcome", "Outcome", new DataGridLength(145));
            AddColumn("File", "FileName", new DataGridLength(1, DataGridLengthUnitType.Star));
            AddColumn("Reason", "Reason", new DataGridLength(1.2, DataGridLengthUnitType.Star));
            AddColumn("Suggested action", "Action", new DataGridLength(1.3, DataGridLengthUnitType.Star));
            AddColumn("Observed at", "ObservedAt", new DataGridLength(175));
            var fileDetail = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = MonitorWindow.Neutral, Margin = new Thickness(0, 7, 0, 0) };
            DockPanel.SetDock(fileDetail, Dock.Bottom);
            layout.Children.Add(fileDetail);
            layout.Children.Add(grid);
            Content = new Border { Background = Background, Child = layout };

            grid.SelectionChanged += (sender, args) =>
            {
                var row = grid.SelectedItem as SyncReportRow;
                locate.IsEnabled = row != null && row.Path.Length > 0;
                fileDetail.Text = locate.IsEnabled ? row.Path : "";
            };
            dates.SelectionChanged += async (sender, args) => await LoadReport();
            filter.SelectionChanged += (sender, args) => RefreshGrid();
            history.Checked += (sender, args) => RefreshGrid();
            history.Unchecked += (sender, args) => RefreshGrid();
            Loaded += async (sender, args) => await LoadReport();
        }

        private async Task LoadReport()
        {
            if (loading) return;
            loading = true;
            dates.IsEnabled = false;
            var snapshot = current();
            string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string selected = dates.SelectedItem as string ?? today;
            try
            {
                var available = await Task.Run(() => Directory.Exists(folder) ?
                    Directory.GetFiles(folder, "Sync report ????-??-??.csv") : new string[0]);
                var recorded = available.ToDictionary(file => System.IO.Path.GetFileNameWithoutExtension(file).Substring("Sync report ".Length));
                dates.ItemsSource = recorded.Keys.Concat(new[] { today }).Distinct().OrderByDescending(date => date).ToArray();
                if (!dates.Items.Contains(selected)) selected = today;
                dates.SelectedItem = selected;
                string path;
                logged = recorded.TryGetValue(selected, out path)
                    ? await Task.Run(() => SyncReportRow.Read(path).Reverse().ToArray()) : new SyncReportRow[0];
                feedback.Text = snapshot == null ? "" : snapshot.ReportError ?? "";
            }
            catch (IOException) { logged = new SyncReportRow[0]; feedback.Text = "The saved report could not be read. Close the CSV if it is open and refresh."; }
            catch (UnauthorizedAccessException) { logged = new SyncReportRow[0]; feedback.Text = "Windows denied access to the saved reports."; }
            finally
            {
                active = selected == today && snapshot != null && snapshot.ReadError == null
                    ? SyncReportRow.Current(snapshot).ToArray() : new SyncReportRow[0];
                dates.IsEnabled = true;
                loading = false;
                RefreshGrid();
            }
        }

        private void RefreshGrid()
        {
            bool allEvents = history.IsChecked == true;
            var rows = (allEvents ? logged : SyncReportRow.Latest(active.Concat(logged))).ToArray();
            string category = filter.SelectedItem as string;
            grid.ItemsSource = rows.Where(row => filter.SelectedIndex <= 0 || row.Category == category).ToArray();
            var counts = rows.ToLookup(row => row.Category);
            summary.Text = rows.Length == 0 ? "No recorded sync events for this date." : string.Format(
                "{0} in sync   ·   {1} waiting or active   ·   {2} need attention   ·   {3} unverified or excluded",
                counts["In sync"].Count(), counts["Waiting or active"].Count(), counts["Needs attention"].Count(), counts["Unverified or excluded"].Count());
        }

        private void LocateFile()
        {
            var row = grid.SelectedItem as SyncReportRow;
            if (row == null || row.Path.Length == 0) return;
            try
            {
                feedback.Text = WindowsSync.SelectInExplorer(row.Path) ? "File selected in Explorer." :
                    "Opened the folder in Explorer. The file couldn't be selected.";
            }
            catch (Win32Exception) { feedback.Text = "Explorer could not select this file."; }
            catch (IOException) { feedback.Text = "The file's folder is no longer available at its recorded path."; }
        }

        private void OpenFolder()
        {
            if (!Directory.Exists(folder)) { feedback.Text = "No CSV reports have been written yet."; return; }
            try { using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { } }
            catch (Win32Exception) { feedback.Text = "Explorer could not open the CSV report folder."; }
        }

        private void AddColumn(string title, string property, DataGridLength width)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            if (property == "Outcome")
            {
                style.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
                var colors = new[] { MonitorWindow.Confirmed, MonitorWindow.Active, MonitorWindow.Error, MonitorWindow.Warning };
                for (int index = 0; index < colors.Length; index++)
                {
                    var trigger = new DataTrigger { Binding = new Binding("Category"), Value = filter.Items[index + 1] };
                    trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, colors[index]));
                    style.Triggers.Add(trigger);
                }
            }
            grid.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding(property), Width = width, ElementStyle = style });
        }

        private static Button Button(Window owner, string label, Action action)
        {
            var button = new Button { Content = label, Margin = new Thickness(8, 0, 0, 0), Style = (Style)owner.FindResource("ControlButton") };
            button.Click += (sender, args) => action();
            return button;
        }
    }
}
