using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace OneDriveMonitor
{
    internal static class MonitorInstance
    {
        // Shared with earlier builds to keep one monitor and one report writer per desktop session.
        internal const string MutexName = @"Local\OneDriveDesktopSyncMonitor";
        private const int Show = 5, Restore = 9;

        internal static bool OwnOrActivate(Mutex instance)
        {
            var startup = Stopwatch.StartNew();
            do
            {
                try
                {
                    if (instance.WaitOne(0)) return true;
                }
                catch (AbandonedMutexException) { return true; }

                if (ActivateExistingWindow()) return false;
                Thread.Sleep(50);
            }
            while (startup.ElapsedMilliseconds < 1500);

            System.Windows.MessageBox.Show("SyncLantern is already open, but its window is unavailable. " +
                "Try its taskbar button or close SyncLantern in Task Manager and reopen it. You can leave OneDrive running.",
                "SyncLantern", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return false;
        }

        private static bool ActivateExistingWindow()
        {
            IntPtr monitorWindow = IntPtr.Zero;
            var text = new StringBuilder(128);
            EnumWindows((window, _) =>
            {
                text.Clear();
                GetWindowText(window, text, text.Capacity);
                string title = text.ToString();
                if (title != "SyncLantern for OneDrive" && title != "OneDrive Sync Monitor") return true;

                // A duplicate-launch dialog from an old build can have the same title as the dashboard.
                text.Clear();
                GetClassName(window, text, text.Capacity);
                if (!text.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal)) return true;
                monitorWindow = window;
                return false;
            }, IntPtr.Zero);
            if (monitorWindow == IntPtr.Zero) return false;

            if (IsIconic(monitorWindow)) ShowWindowAsync(monitorWindow, Restore);
            else if (!IsWindowVisible(monitorWindow)) ShowWindowAsync(monitorWindow, Show);
            SetForegroundWindow(monitorWindow);
            return true;
        }

        private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder text, int capacity);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool ShowWindowAsync(IntPtr window, int command);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool SetForegroundWindow(IntPtr window);
    }
}
