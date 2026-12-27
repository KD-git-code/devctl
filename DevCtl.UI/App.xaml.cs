using System.Windows;
using DevCtl.Infrastructure;
using DevCtl.UI.Motion;
using DevCtl.UI.Themes;

namespace DevCtl.UI;

public partial class App : Application
{
    public static DevCtlStateStore StateStore { get; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var state = StateStore.Load();
        MotionService.Enabled = state.AnimationsEnabled;
        ThemeManager.AnimationsEnabled = state.AnimationsEnabled;
        ThemeManager.Initialize(state.ThemeId);

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }
}
