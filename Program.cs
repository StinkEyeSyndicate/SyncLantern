using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("SyncLantern for OneDrive")]
[assembly: AssemblyProduct("SyncLantern for OneDrive")]
[assembly: AssemblyVersion("1.9.4.0")]

namespace OneDriveMonitor
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--read-client-status")
            {
                OneDriveClient.WriteStatus();
                return;
            }
            using (var instance = new Mutex(false, MonitorInstance.MutexName))
            {
                if (!MonitorInstance.OwnOrActivate(instance)) return;
                try
                {
                    var app = new Application();
                    using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("MonitorWindow.xaml"))
                    {
                        var window = (Window)XamlReader.Load(xaml);
                        using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("SyncLantern.ico"))
                            window.Icon = new IconBitmapDecoder(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
                                .Frames.OrderByDescending(frame => frame.PixelWidth).First();
                        using (var monitor = new MonitorWindow(window))
                        using (var trayMenu = new Forms.ContextMenuStrip())
                        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SyncLantern.ico"))
                        using (var trayImage = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize))
                        using (var tray = new Forms.NotifyIcon { Icon = trayImage, Text = "SyncLantern for OneDrive", ContextMenuStrip = trayMenu })
                        {
                            trayMenu.Items.Add("Open SyncLantern", null, (sender, eventArgs) => monitor.ShowDashboard());
                            trayMenu.Items.Add("Sync Report", null, (sender, eventArgs) => monitor.OpenReport());
                            trayMenu.Items.Add("Exit SyncLantern", null, (sender, eventArgs) => window.Close());
                            tray.DoubleClick += (sender, eventArgs) => monitor.ShowDashboard();
                            tray.Visible = true;
                            try { app.Run(window); }
                            finally { tray.Visible = false; }
                        }
                    }
                }
                finally { instance.ReleaseMutex(); }
            }
        }
    }
}
