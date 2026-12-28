using System.IO;
using System.Windows;
using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Persistence;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DevCtl.UI;

public partial class App : Application
{
    public static ServiceProvider Services { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
            WriteCrashLog(args.Exception);

        base.OnStartup(e);

        var sc = new ServiceCollection();
        sc.AddSingleton(_ => DevCtlConfig.CreateDefault());
        sc.AddSingleton<DevCtlStateStore>();
        sc.AddSingleton<DevCtlDb>();
        sc.AddSingleton<GswService>();
        sc.AddSingleton<ICommandRegistry, CommandRegistry>();
        sc.AddSingleton<OperationExecutor>();
        sc.AddSingleton<WorkstationState>();
        sc.AddSingleton<MainWindow>();
        Services = sc.BuildServiceProvider();

        var st = Services.GetRequiredService<DevCtlStateStore>().Load();
        MotionService.Enabled = st.AnimationsEnabled;
        if (int.TryParse(Services.GetRequiredService<DevCtlDb>().GetPreference("transition_duration_ms"), out var savedMs))
            MotionService.TransitionDurationMs = MotionService.ClampDuration(savedMs);

        var main = Services.GetRequiredService<MainWindow>();
        main.ApplyStartupArgs(e.Args);
        MainWindow = main;
        main.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Services?.GetService<OperationExecutor>()?.CancelAllRunning(); } catch { }
        Services?.Dispose();
        base.OnExit(e);
    }

    private static void WriteCrashLog(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DevCtl");
            Directory.CreateDirectory(dir);
            var safe = SecretRedactor.Redact($"[{DateTimeOffset.Now:O}]\n{ex}\n");
            File.WriteAllText(Path.Combine(dir, "last-crash.log"), safe);
        }
        catch { }
    }
}
