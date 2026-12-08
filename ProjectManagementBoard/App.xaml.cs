using System.Threading;
using System.Windows;

namespace ProjectManagementBoard
{
    /// <summary>
    /// Interaction logic for App.xaml. Only one board runs per Windows session: a second launch hands over to the
    /// running window (brought to the front) and exits.
    /// </summary>
    public partial class App : Application
    {
        private const string Name = @"Local\ProjectManagementBoard.SingleInstance";
        private Mutex? _mutex;
        private EventWaitHandle? _activate;

        protected override void OnStartup(StartupEventArgs e)
        {
            _mutex = new Mutex(true, Name, out bool first);
            _activate = new EventWaitHandle(false, EventResetMode.AutoReset, Name + ".Activate");

            if (!first)
            {
                try { _activate.Set(); } catch { }   // wake the running board
                _mutex.Dispose();
                _mutex = null;
                Shutdown();
                return;
            }

            var waiter = new Thread(() =>
            {
                while (_activate.WaitOne())
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (MainWindow == null) return;
                        if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
                        MainWindow.Show();
                        MainWindow.Activate();
                        MainWindow.Topmost = true;      // reliably raise over other windows, then release
                        MainWindow.Topmost = false;
                        MainWindow.Focus();
                    });
            }) { IsBackground = true, Name = "SingleInstanceWatcher" };
            waiter.Start();

            base.OnStartup(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
            _mutex?.Dispose();
            base.OnExit(e);
        }
    }
}
