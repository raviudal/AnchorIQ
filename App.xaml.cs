using System;
using System.Net;
using System.Windows;

namespace EquityAvwapApp
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Register global exception handlers
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            DispatcherUnhandledException += App_DispatcherUnhandledException;

            // Explicitly enable TLS 1.2 and TLS 1.3 for HTTP connections
            ServicePointManager.Expect100Continue = true;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;

            base.OnStartup(e);
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            LogCrash(e.Exception);
            e.Handled = true;
            Shutdown();
        }

        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            if (ex != null)
            {
                LogCrash(ex);
            }
        }

        private void LogCrash(Exception ex)
        {
            try
            {
                string crashPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash_log.txt");
                string errorMsg = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] CRITICAL STARTUP ERROR:\n{1}\n\n", DateTime.Now, ex.ToString());
                System.IO.File.AppendAllText(crashPath, errorMsg);

                MessageBox.Show(
                    "The application encountered a critical error and could not start:\n\n" + ex.Message + "\n\nDetails have been logged to crash_log.txt.",
                    "Critical Startup Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // Fallback
            }
        }
    }
}
