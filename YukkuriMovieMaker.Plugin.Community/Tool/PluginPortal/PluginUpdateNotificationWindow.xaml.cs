using System.Windows;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.Community.Tool.PluginPortal.Model;

namespace YukkuriMovieMaker.Plugin.Community.Tool.PluginPortal
{
    public partial class PluginUpdateNotificationWindow : Window
    {
        private readonly Window mainWindow;

        internal PluginUpdateNotificationWindow(IReadOnlyList<PluginUpdateNotice> notices, Window mainWindow)
        {
            InitializeComponent();
            this.mainWindow = mainWindow;
            Owner = mainWindow;
            updatesList.ItemsSource = notices;
            Loaded += (_, _) => Owner = null;
            mainWindow.Closed += MainWindow_Closed;
            Closed += (_, _) => mainWindow.Closed -= MainWindow_Closed;
        }

        private void MainWindow_Closed(object? sender, EventArgs e) => Close();

        private void OpenPluginPortal_Click(object sender, RoutedEventArgs e)
        {
            Close();
            Settings.CommandRegistry.Execute(Settings.Commands.OpenToolWindow, new OpenToolWindowCommandArgs(typeof(PluginPortalViewModel)), mainWindow);
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
