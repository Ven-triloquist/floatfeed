using System.Windows;

namespace FloatFeed
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += (_, args) =>
            {
                MessageBox.Show(args.Exception.Message, "FloatFeed", MessageBoxButton.OK, MessageBoxImage.Warning);
                args.Handled = true;
            };
            base.OnStartup(e);
        }
    }
}
