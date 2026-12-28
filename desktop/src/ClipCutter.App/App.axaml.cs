using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClipCutter.Core.Services;
using ClipCutter.ViewModels;
using ClipCutter.Views;

namespace ClipCutter;

public partial class App : Application
{
    private bool _showingErrorDialog;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += OnUiUnhandledException;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainWindowViewModel();
            var win = new MainWindow
            {
                DataContext = vm
            };
            desktop.MainWindow = win;
            desktop.Exit += (_, _) =>
            {
                Dispatcher.UIThread.UnhandledException -= OnUiUnhandledException;
                vm.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnUiUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLogger.Error("UIThread", "Unhandled UI exception.", e.Exception);
        e.Handled = true;
        ShowErrorDialog("Непредвиденная ошибка интерфейса", e.Exception.Message, e.Exception);
    }

    public void ShowErrorDialog(string title, string summary, Exception? ex = null)
    {
        if (_showingErrorDialog) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_showingErrorDialog) return;
            _showingErrorDialog = true;

            try
            {
                var dialog = new ErrorDialogWindow(title, summary, ex);
                dialog.Closed += (_, _) => _showingErrorDialog = false;

                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } owner })
                {
                    _ = dialog.ShowDialog(owner);
                }
                else
                {
                    dialog.Show();
                }
            }
            catch (Exception dialogEx)
            {
                _showingErrorDialog = false;
                AppLogger.Error("ErrorDialog", "Failed to display ErrorDialogWindow.", dialogEx);
            }
        });
    }
}
