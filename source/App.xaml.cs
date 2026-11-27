using System;
using System.Windows;

namespace ClipShift
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            try
            {
                MainWindow = new MainWindow();
                MainWindow.Show();
            }
            catch (Exception error)
            {
                MessageBox.Show(error.GetBaseException().Message, "ClipShift", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }
    }
}
