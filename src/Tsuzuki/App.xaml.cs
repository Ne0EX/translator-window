using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Tsuzuki.Local;

namespace Tsuzuki;
public partial class App : Application
{
    private static Mutex? instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        instanceMutex = new Mutex(true, @"Local\Ne0EX.Tsuzuki.Local", out var firstInstance);
        if (!firstInstance)
        {
            Shutdown();
            return;
        }
        EventLog.Open(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TsuzukiLocal", "logs"));
        // Record only: what happens to the program after such an error is unchanged.
        DispatcherUnhandledException += (_, fault) => EventLog.WriteFault("dispatcher", fault.Exception, EventLog.Level.Fatal);
        AppDomain.CurrentDomain.UnhandledException += (_, fault) =>
        {
            EventLog.WriteFault("process", fault.ExceptionObject as Exception ?? new InvalidOperationException("Unknown fault."), EventLog.Level.Fatal);
            EventLog.Close();
        };
        TaskScheduler.UnobservedTaskException += (_, fault) => EventLog.WriteFault("unobserved-task", fault.Exception);
        base.OnStartup(e);
        MainWindow = new LocalWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        EventLog.Close();
        instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
