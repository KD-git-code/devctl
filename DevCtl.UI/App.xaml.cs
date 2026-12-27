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
        var themeId = state.ThemeId;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i].Equals("--theme", StringComparison.OrdinalIgnoreCase))
                themeId = e.Args[i + 1];
        }

        MotionService.Enabled = state.AnimationsEnabled;
        ThemeManager.AnimationsEnabled = state.AnimationsEnabled;
        ThemeManager.Initialize(themeId);

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }
}
