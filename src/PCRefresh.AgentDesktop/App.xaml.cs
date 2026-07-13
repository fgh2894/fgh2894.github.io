namespace PCRefresh.AgentDesktop;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private const string MutexName = "Global\\PCRefresh.AgentDesktop.SingleInstance";
    private const string ShowEventName = "Global\\PCRefresh.AgentDesktop.ShowWindow";

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        if (!createdNew)
        {
            _showWindowEvent.Set();
            Shutdown();
            return;
        }

        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        ThreadPool.RegisterWaitForSingleObject(
            _showWindowEvent,
            (_, _) => Dispatcher.Invoke(() =>
            {
                if (MainWindow is MainWindow mainWindow)
                {
                    mainWindow.ActivateExistingWindow();
                }
            }),
            state: null,
            millisecondsTimeOutInterval: -1,
            executeOnlyOnce: false);
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _showWindowEvent?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
