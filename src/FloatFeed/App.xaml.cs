using System.Windows;

namespace FloatFeed
{
    public partial class App : Application
    {
        /// <summary>True when this start follows an in-app update.</summary>
        public static bool JustUpdated { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Before the main window loads settings: let an updating old copy exit, then tidy up after it.
            JustUpdated = Updater.FinishPendingUpdate(e.Args);
            DispatcherUnhandledException += (_, args) =>
            {
                MessageBox.Show(args.Exception.Message, "FloatFeed", MessageBoxButton.OK, MessageBoxImage.Warning);
                args.Handled = true;
            };
            base.OnStartup(e);
        }
    }
}
