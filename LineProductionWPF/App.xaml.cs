using System.Windows;
using Sungwoo.Connection;

namespace LineProductionWPF
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;   // closing the connection window must not end the app

            // First start on this PC (or unreadable settings): ask for the database connection.
            if (DbConnectionStore.Load() == null && new DbConnectionWindow("LineProductionWPF").ShowDialog() != true)
            {
                Shutdown();
                return;
            }
            AppSettings.ImportOldIni();

            var main = new DashboardProduksiELRWindow();
            MainWindow = main;
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            main.Show();
        }
    }

}
