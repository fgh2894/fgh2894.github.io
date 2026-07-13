using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace PCRefresh.Client;

public partial class App : System.Windows.Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        try
        {
            Log("Client starting.");
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            window.WindowState = WindowState.Normal;
            window.ShowInTaskbar = true;
            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();

            Dispatcher.BeginInvoke(new Action(() =>
            {
                window.WindowState = WindowState.Normal;
                window.Activate();
                window.Topmost = true;
                window.Topmost = false;
                Log($"Main window shown. IsVisible={window.IsVisible}; IsActive={window.IsActive}; Left={window.Left}; Top={window.Top}; Width={window.Width}; Height={window.Height}; WindowState={window.WindowState}");
            }), DispatcherPriority.ApplicationIdle);
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            System.Windows.MessageBox.Show(
                $"PCRefresh.Client failed to start.\n\n{ex.Message}\n\nLog: {GetLogPath()}",
                "PC Refresh Client",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void Application_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log(e.Exception.ToString());
        System.Windows.MessageBox.Show(
            $"Unexpected client error.\n\n{e.Exception.Message}\n\nLog: {GetLogPath()}",
            "PC Refresh Client",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    internal static void Log(string message)
    {
        try
        {
            var logPath = GetLogPath();
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Startup logging must never block the app from opening.
        }
    }

    private static string GetLogPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRefresh",
            "Logs",
            "client.log");
    }
}
