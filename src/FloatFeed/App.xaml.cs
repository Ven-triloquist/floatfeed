using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace FloatFeed
{
    public partial class App : Application
    {
        // One FloatFeed per Windows user session. Starting it again brings the running widget forward.
        private const string InstanceMutexName = @"Local\FloatFeed.SingleInstance";
        private const string ShowEventName = @"Local\FloatFeed.ShowWidget";

        private static Mutex? _instanceMutex;          // held for the life of the process
        private static EventWaitHandle? _showEvent;

        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
        private const int ASFW_ANY = -1;

        /// <summary>True when this start follows an in-app update.</summary>
        public static bool JustUpdated { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Before the main window loads settings: let an updating old copy exit, then tidy up after it.
            JustUpdated = Updater.FinishPendingUpdate(e.Args);

            if (!BecomeOnlyInstance())
            {
                // Another FloatFeed is running: ask it to show itself, and let it take the foreground.
                try
                {
                    AllowSetForegroundWindow(ASFW_ANY);
                    using var show = EventWaitHandle.OpenExisting(ShowEventName);
                    show.Set();
                }
                catch (Exception) { /* it's still starting up or shutting down */ }
                Shutdown();
                return;
            }
            ListenForShowRequests();

            DispatcherUnhandledException += (_, args) =>
            {
                MessageBox.Show(args.Exception.Message, "FloatFeed", MessageBoxButton.OK, MessageBoxImage.Warning);
                args.Handled = true;
            };
            base.OnStartup(e);

            var main = new MainWindow();
            MainWindow = main;
            main.Show();
        }

        private static bool BecomeOnlyInstance()
        {
            _instanceMutex = new Mutex(true, InstanceMutexName, out bool createdNew);
            if (createdNew) return true;
            if (!JustUpdated) return false;

            // Started by an update: the old version may still be closing down. Wait for it to let go.
            try
            {
                return _instanceMutex.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (AbandonedMutexException)
            {
                return true;   // the old process exited without releasing it; it's ours now
            }
        }

        private void ListenForShowRequests()
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var listener = new Thread(() =>
            {
                while (true)
                {
                    _showEvent.WaitOne();
                    Dispatcher.BeginInvoke(new Action(() => (MainWindow as FloatFeed.MainWindow)?.BringToFront()));
                }
            })
            { IsBackground = true, Name = "FloatFeed show requests" };
            listener.Start();
        }
    }
}
