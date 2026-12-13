using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using CastFree.ViewModels;
using LinkState = CastFree.ViewModels.LinkState;

namespace CastFree.Services;

/// <summary>
/// Manages the Windows system tray icon, status badge, and quick-action menu.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly MainViewModel _vm;
    private readonly Action _showWindow;
    private readonly Action _exitApp;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _connectItem;
    private readonly Dictionary<LinkState, Icon> _icons = new();
    private bool _disposed;

    public TrayIconService(MainViewModel vm, Action showWindow, Action exitApp)
    {
        _vm = vm;
        _showWindow = showWindow;
        _exitApp = exitApp;

        foreach (LinkState s in Enum.GetValues<LinkState>())
            _icons[s] = BuildIcon(s);

        _statusItem = new ToolStripMenuItem("CastFree — Idle") { Enabled = false };
        _connectItem = new ToolStripMenuItem("Connect", null, (_, _) => _vm.ToggleConnect());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_connectItem);
        menu.Items.Add(new ToolStripMenuItem("Show CastFree", null, (_, _) => _showWindow()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => _exitApp()));

        _notifyIcon = new NotifyIcon
        {
            ContextMenuStrip = menu,
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => _showWindow();
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) _showWindow();
        };

        _vm.StateChanged += Refresh;
        Refresh();
    }

    public void Refresh()
    {
        if (_disposed) return;
        _notifyIcon.Icon = _icons[_vm.State];

        string tip = $"CastFree — {_vm.StatusText}";
        if (tip.Length > 63) tip = tip[..62] + "…";
        _notifyIcon.Text = tip;

        _statusItem.Text = _vm.StatusText;
        _connectItem.Text = _vm.IsActive ? "Disconnect" : "Connect";
    }

    public void ShowMinimizedBalloon()
    {
        if (_disposed) return;
        _notifyIcon.ShowBalloonTip(
            2000,
            "CastFree",
            "Still running in the system tray. Click the icon to reopen.",
            ToolTipIcon.None);
    }

    private static Icon BuildIcon(LinkState state)
    {
        Color fill = state switch
        {
            LinkState.Streaming => Color.FromArgb(0x16, 0xA3, 0x4A),
            LinkState.Connected => Color.FromArgb(0x25, 0x63, 0xEB),
            LinkState.Connecting or LinkState.Reconnecting => Color.FromArgb(0xD9, 0x77, 0x06),
            LinkState.Error => Color.FromArgb(0xDC, 0x26, 0x26),
            _ => Color.FromArgb(0x64, 0x74, 0x8B),
        };

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using (var bg = new SolidBrush(fill))
                g.FillEllipse(bg, 2, 2, 28, 28);

            // Simple 3-bar audio wave glyph inside the status dot.
            using var barPen = new Pen(Color.White, 3.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawLine(barPen, 10, 13, 10, 19);
            g.DrawLine(barPen, 16, 9, 16, 23);
            g.DrawLine(barPen, 22, 13, 22, 19);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vm.StateChanged -= Refresh;
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        foreach (var icon in _icons.Values) icon.Dispose();
        _icons.Clear();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
