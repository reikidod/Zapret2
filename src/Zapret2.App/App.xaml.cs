using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Zapret2.App;

public partial class App : Application
{
    private static readonly string StartupLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Zapret2GUI", "startup-error.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

        base.OnStartup(e);

        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            WriteStartupError("Main window initialization failed", ex);
            MessageBox.Show(
                $"Zapret2 Control Center не удалось запустить.\n\nПодробности сохранены в:\n{StartupLogPath}\n\n{ex.GetBaseException().Message}",
                "Ошибка запуска Zapret2",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteStartupError("Unhandled WPF dispatcher exception", e.Exception);
        e.Handled = true;
        MessageBox.Show(
            $"Произошла ошибка приложения. Подробности сохранены в:\n{StartupLogPath}\n\n{e.Exception.GetBaseException().Message}",
            "Ошибка Zapret2",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Shutdown(-1);
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
            WriteStartupError("Unhandled application-domain exception", exception);
        else
            WriteStartupError("Unhandled application-domain exception",
                new Exception(Convert.ToString(e.ExceptionObject) ?? "Unknown fatal exception"));
    }

    private static void WriteStartupError(string context, Exception exception)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StartupLogPath)!);
            File.AppendAllText(StartupLogPath,
                $"[{DateTimeOffset.Now:O}] {context}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Startup diagnostics must never cause another startup failure.
        }
    }
}