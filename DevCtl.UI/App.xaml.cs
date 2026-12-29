using System.IO;
using System.Windows;
using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Meridian;
using DevCtl.Infrastructure.Persistence;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DevCtl.UI;

public partial class App : Application
{
    public static ServiceProvider Services { get; private set; } = null!;
    private SingleInstanceGuard? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
            WriteCrashLog(args.Exception);

        // Single-instance guardrail: focus existing window & forward deep-link args instead of spawning duplicate instances
        _singleInstance = new SingleInstanceGuard();
        if (!_singleInstance.TryAcquirePrimary())
        {
            SingleInstanceGuard.SignalRunningInstance(e.Args);
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        var sc = new ServiceCollection();
        sc.AddSingleton<DevCtlStateStore>();
        sc.AddSingleton<DevCtlDb>();
        sc.AddSingleton(sp =>
        {
            var db = sp.GetRequiredService<DevCtlDb>();
            return DevCtlConfig.CreateDefault(db.GetConfiguredDevRoot(), db.GetConfiguredVaultsRoot());
        });
        sc.AddSingleton<DevCtlCacheService>();
        sc.AddSingleton<BuildCacheService>();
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

        _singleInstance.StartListening(forwardedArgs =>
            Dispatcher.Invoke(() => main.HandleSecondInstanceActivation(forwardedArgs)));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Services?.GetService<OperationExecutor>()?.CancelAllRunning(); } catch { }
        try { _singleInstance?.Dispose(); } catch { }
        Services?.Dispose();
        base.OnExit(e);
    }

    private static void WriteCrashLog(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var dir = DevCtlConfig.ResolveDataDirectory();
            Directory.CreateDirectory(dir);
            var safe = SecretRedactor.Redact($"[{DateTimeOffset.Now:O}]\n{ex}\n");
            File.WriteAllText(Path.Combine(dir, "last-crash.log"), safe);
        }
        catch { }
    }
}
