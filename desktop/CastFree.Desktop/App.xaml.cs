using System;
using System.Windows;
using CastFree.Services;
using CastFree.ViewModels;

namespace CastFree;

public partial class App : Application
{
    private MainViewModel? _vm;
    private TrayIconService? _tray;
    private MainWindow? _window;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.ToString(), "CastFree Error", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
            ExitApplication(fromWindowClose: false);
        };

        _vm = new MainViewModel(Dispatcher);
        _tray = new TrayIconService(_vm, ShowMainWindow, () => ExitApplication(fromWindowClose: false));
        _window = new MainWindow(_vm, _tray, () => _exiting, () => ExitApplication(fromWindowClose: true));
        MainWindow = _window;
        _window.Show();
    }

    private void ShowMainWindow()
    {
        if (_window == null) return;
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApplication(bool fromWindowClose)
    {
        if (_exiting) return;
        _exiting = true;
        _tray?.Dispose();
        _vm?.Dispose();
        if (!fromWindowClose) _window?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _vm?.Dispose();
        base.OnExit(e);
    }
}
