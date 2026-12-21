using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Earmark;

public partial class App : Application
{
    const string MutexName = "Earmark.SingleInstance.v1";
    const string ActivateEventName = "Earmark.Activate.v1";

    Mutex? _mutex;
    bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (AppMode.Dev) JitMap.Start(); // names Earmark's own code in freeze reports (UiWatchdog)
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        // One instance only: a second launch (taskbar click, Start menu) just brings the first window forward.
        bool restarting = e.Args.Contains("--restart");
        _mutex = new Mutex(false, MutexName);
        try { _ownsMutex = _mutex.WaitOne(restarting ? TimeSpan.FromSeconds(10) : TimeSpan.Zero); }
        catch (AbandonedMutexException) { _ownsMutex = true; }

        if (!_ownsMutex)
        {
            try { EventWaitHandle.OpenExisting(ActivateEventName).Set(); } catch { /* first instance is closing */ }
            Shutdown();
            return;
        }

        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        new Thread(() =>
        {
            while (activate.WaitOne())
                Dispatcher.InvokeAsync(window.BringToFront);
        })
        { IsBackground = true, Name = "Earmark.Activate" }.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        base.OnExit(e);
    }

    void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.AppendAllText(Path.Combine(AppPaths.Root, "error.log"), $"[{DateTime.Now:u}] {e.Exception}\n\n");
        }
        catch { }
        MessageBox.Show(e.Exception.Message, "Earmark hit an error", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
