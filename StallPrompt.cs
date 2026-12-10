using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace OneDriveMonitor
{
    internal sealed class StallPromptTimer
    {
        internal static readonly TimeSpan SuggestAfter = QueueTracker.StallAfter;
        internal static readonly TimeSpan SnoozeFor = TimeSpan.FromMinutes(15);

        private DateTime? observingSince, lastConfirmedAt, lastProgressAt, snoozedUntil;
        private bool suggested;

        internal TimeSpan Waited { get; private set; }
        internal ulong QueueCount { get; private set; }

        internal bool ShouldShow(QueueHealth health, DateTime now)
        {
            if (!health.WatchForRestart)
            {
                Reset();
                return false;
            }

            bool gap = !lastConfirmedAt.HasValue || now < lastConfirmedAt.Value ||
                now - lastConfirmedAt.Value > QueueTracker.ObservationGrace;
            bool queueChanged = QueueCount > 0 && health.Queued > 0 && QueueCount != health.Queued;
            if (gap || queueChanged || lastProgressAt != health.LastChange) Reset();
            lastProgressAt = health.LastChange;
            if (health.Queued == 0) return suggested;

            observingSince = observingSince ?? now;
            lastConfirmedAt = now;
            QueueCount = health.Queued;
            Waited = now - observingSince.Value;
            suggested = Waited >= SuggestAfter && (!snoozedUntil.HasValue || now >= snoozedUntil.Value);
            return suggested;
        }

        internal void Snooze(DateTime now)
        {
            snoozedUntil = now + SnoozeFor;
            suggested = false;
        }

        internal void Reset()
        {
            observingSince = null;
            lastConfirmedAt = null;
            lastProgressAt = null;
            snoozedUntil = null;
            suggested = false;
            QueueCount = 0;
            Waited = TimeSpan.Zero;
        }
    }

    internal sealed class StallPrompt : Window
    {
        internal static readonly TimeSpan DisplayFor = TimeSpan.FromSeconds(30);
        private readonly TextBlock detail;

        internal StallPrompt(Style buttons, Action restart, Action snooze)
        {
            Title = "OneDrive sync check";
            Width = 410;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.ToolWindow;
            WindowStartupLocation = WindowStartupLocation.Manual;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Background = Brushes.White;
            Foreground = MonitorWindow.ColorBrush(0x20, 0x21, 0x28);
            FontFamily = new FontFamily("Segoe UI");
            Left = SystemParameters.WorkArea.Right - Width - 18;
            Top = Math.Max(SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom - 230);
            var expiry = new DispatcherTimer { Interval = DisplayFor };
            expiry.Tick += (sender, args) => Close();
            Closed += (sender, args) => expiry.Stop();
            Loaded += (sender, args) =>
            {
                var area = SystemParameters.WorkArea;
                Top = Math.Max(area.Top, area.Bottom - ActualHeight - 16);
                expiry.Start();
            };

            var panel = new StackPanel { Margin = new Thickness(18, 15, 18, 14) };
            panel.Children.Add(new TextBlock
            {
                Text = "OneDrive may be stuck", FontSize = 19, FontWeight = FontWeights.SemiBold
            });
            detail = new TextBlock
            {
                FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 6)
            };
            panel.Children.Add(detail);
            panel.Children.Add(new TextBlock
            {
                Text = "A restart briefly interrupts syncing. If OneDrive is still working, you can wait and check again.",
                FontSize = 12, Foreground = MonitorWindow.Neutral, TextWrapping = TextWrapping.Wrap
            });

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };
            var wait = new Button { Content = "Remind me in 15 min", Style = buttons, Margin = new Thickness(0, 0, 6, 0) };
            wait.Click += (sender, args) => snooze();
            var retry = new Button
            {
                Content = "Restart OneDrive", Style = buttons, FontWeight = FontWeights.SemiBold,
                Background = MonitorWindow.ColorBrush(0xe8, 0xf2, 0xff)
            };
            retry.Click += (sender, args) => restart();
            actions.Children.Add(wait);
            actions.Children.Add(retry);
            panel.Children.Add(actions);
            Content = panel;
        }

        internal void SetReading(ulong queued, TimeSpan waited)
        {
            int minutes = (int)waited.TotalMinutes;
            detail.Text = string.Format("{0:N0} {1} last reported active or queued. The monitor has seen no change in " +
                "the queue, sync phase, or reported transfer progress for {2} minutes.", queued, queued == 1 ? "item" : "items", minutes);
        }
    }
}
