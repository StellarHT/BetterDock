using System.IO;
using System.Windows;
using System.Windows.Threading;
using Dock2.Interop;
using Dock2.Services;
using Dock2.UI;

namespace Dock2;

public partial class App : Application
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterDock", "error.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        // 统一应用标识，便于任务管理器/任务栏按“BetterDock”归组并显示图标
        NativeMethods.SetCurrentProcessExplicitAppUserModelID("BetterDock.Desktop");

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        TaskbarService.RestoreGlobal();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log(e.Exception);
        TaskbarService.RestoreGlobal();
        MessageBox.Show($"程序发生未处理异常：\n{e.Exception.Message}\n\n详情见：{LogPath}",
            "BetterDock", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Log(e.ExceptionObject as Exception);
        TaskbarService.RestoreGlobal();
    }

    private static void Log(Exception? exception)
    {
        if (exception is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception}\n\n");
        }
        catch
        {
            // ignore
        }
    }
}
