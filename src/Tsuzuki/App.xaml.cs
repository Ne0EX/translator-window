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
        // Errors nobody caught. One on the windows' thread ends the translation that runs, and only without one the program.
        DispatcherUnhandledException += (_, fault) =>
        {
            EventLog.WriteFault("dispatcher", fault.Exception, EventLog.Level.Fatal);
            fault.Handled = (MainWindow as LocalWindow)?.Fail(fault.Exception) == true;
        };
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
