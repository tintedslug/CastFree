using System;
using System.ComponentModel;
using System.Windows;
using CastFree.Services;
using CastFree.ViewModels;

namespace CastFree;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly TrayIconService _tray;
    private readonly Func<bool> _isExiting;
    private readonly Action _exitApp;
    private bool _balloonShown;

    public MainWindow(MainViewModel vm, TrayIconService tray, Func<bool> isExiting, Action exitApp)
    {
        InitializeComponent();
        _vm = vm;
        _tray = tray;
        _isExiting = isExiting;
        _exitApp = exitApp;
        DataContext = vm;
    }

    private void OnConnectClick(object sender, RoutedEventArgs e) => _vm.ToggleConnect();

    private async void OnDetectClick(object sender, RoutedEventArgs e) => await _vm.DetectAsync();

    private void OnRefreshDevicesClick(object sender, RoutedEventArgs e) => _vm.RefreshDevices();

    private void OnHideToTrayClick(object sender, RoutedEventArgs e)
    {
        Hide();
        if (!_balloonShown)
        {
            _balloonShown = true;
            _tray.ShowMinimizedBalloon();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExiting() && _vm.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_balloonShown)
            {
                _balloonShown = true;
                _tray.ShowMinimizedBalloon();
            }
            return;
        }
        base.OnClosing(e);
        if (!_isExiting()) _exitApp();
    }
}
