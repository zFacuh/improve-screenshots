using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CapturaRapida;

internal sealed class TrayAppContext : ApplicationContext
{
    private const int HotkeyId = 0x517A;
    private const int MetricsHotkeyId = 0x517B;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunValueName = "CapturaRapida";

    private readonly NotifyIcon _trayIcon;
    private readonly Icon _appIcon;
    private readonly HotkeyMessageWindow _hotkeyWindow;
    private readonly ToolStripMenuItem _startupMenuItem;
    private readonly ToolStripMenuItem _metricsMenuItem;
    private OverlayForm? _activeOverlay;
    private MetricsOverlayForm? _metricsOverlay;
    private bool _disposed;

    public TrayAppContext()
    {
        _appIcon = CreateAppIcon();

        // Si la app se cerró de golpe con las métricas prendidas, puede haber quedado la sesión ETW.
        PresentMonReader.StopEtwSession();

        _startupMenuItem = new ToolStripMenuItem("Iniciar con Windows")
        {
            Checked = IsAutoStartEnabled(),
            CheckOnClick = true
        };
        _startupMenuItem.Click += (_, _) => SetAutoStart(_startupMenuItem.Checked);

        _metricsMenuItem = new ToolStripMenuItem("Mostrar métricas (Ctrl + Shift + M)");
        _metricsMenuItem.Click += (_, _) => ToggleMetrics();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Nueva captura (Ctrl + Shift + S)", null, (_, _) => TriggerCapture());
        menu.Items.Add(_metricsMenuItem);
        menu.Items.Add("Abrir carpeta de capturas", null, (_, _) => OpenCapturesFolder());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_startupMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Salir", null, (_, _) => ExitApplication());

        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "CapturaRápida (Ctrl + Shift + S)",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => TriggerCapture();

        _hotkeyWindow = new HotkeyMessageWindow(new Dictionary<int, Action>
        {
            [HotkeyId] = TriggerCapture,
            [MetricsHotkeyId] = ToggleMetrics
        });
        bool registered = NativeMethods.RegisterHotKey(
            _hotkeyWindow.Handle,
            HotkeyId,
            ModControl | ModShift | ModNoRepeat,
            (uint)Keys.S);

        if (!registered)
        {
            _trayIcon.Text = "CapturaRápida (Atajo ocupado - usar clic)";
        }

        bool metricsRegistered = NativeMethods.RegisterHotKey(
            _hotkeyWindow.Handle,
            MetricsHotkeyId,
            ModControl | ModShift | ModNoRepeat,
            (uint)Keys.M);

        if (!metricsRegistered)
        {
            _metricsMenuItem.Text = "Mostrar métricas (atajo ocupado)";
        }
    }

    private void ToggleMetrics()
    {
        if (_metricsOverlay != null && !_metricsOverlay.IsDisposed)
        {
            _metricsOverlay.Close();
            return;
        }

        _metricsOverlay = new MetricsOverlayForm();
        _metricsOverlay.FormClosed += (_, _) =>
        {
            _metricsOverlay = null;
            _metricsMenuItem.Checked = false;
        };
        _metricsOverlay.Show();
        _metricsMenuItem.Checked = true;
    }

    private void TriggerCapture()
    {
        if (_activeOverlay != null && !_activeOverlay.IsDisposed)
        {
            _activeOverlay.Activate();
            return;
        }

        Rectangle virtualScreen = SystemInformation.VirtualScreen;
        var screenshot = new Bitmap(virtualScreen.Width, virtualScreen.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(screenshot))
        {
            g.CopyFromScreen(virtualScreen.Left, virtualScreen.Top, 0, 0, virtualScreen.Size, CopyPixelOperation.SourceCopy);
        }

        _activeOverlay = new OverlayForm(screenshot, virtualScreen);
        _activeOverlay.FormClosed += (_, _) =>
        {
            _activeOverlay = null;
        };
        _activeOverlay.Show();
        _activeOverlay.Activate();
    }

    private static string GetCapturesDirectory()
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        string captures = Path.Combine(pictures, "Capturas");
        Directory.CreateDirectory(captures);
        return captures;
    }

    private static void OpenCapturesFolder()
    {
        string dir = GetCapturesDirectory();
        Process.Start(new ProcessStartInfo
        {
            FileName = dir,
            UseShellExecute = true
        });
    }

    private static bool IsAutoStartEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
        return key?.GetValue(AppRunValueName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    private static void SetAutoStart(bool enable)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
        if (key == null)
        {
            return;
        }

        if (enable)
        {
            string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
            key.SetValue(AppRunValueName, $"\"{exePath}\"");
        }
        else
        {
            key.DeleteValue(AppRunValueName, throwOnMissingValue: false);
        }
    }

    private void ExitApplication()
    {
        Dispose();
        Application.Exit();
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (disposing)
        {
            NativeMethods.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
            NativeMethods.UnregisterHotKey(_hotkeyWindow.Handle, MetricsHotkeyId);
            _metricsOverlay?.Close();
            _hotkeyWindow.DestroyHandle();
            _activeOverlay?.Close();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _appIcon.Dispose();
        }

        base.Dispose(disposing);
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(24, 24, 32));
        using var borderPen = new Pen(Color.FromArgb(56, 189, 248), 2.5f);
        g.FillRoundedRectangle(bgBrush, new Rectangle(2, 2, 28, 28), 6);
        g.DrawRoundedRectangle(borderPen, new Rectangle(2, 2, 28, 28), 6);

        using var cropPen = new Pen(Color.White, 2.2f);
        g.DrawRectangle(cropPen, 8, 8, 16, 16);
        using var accentBrush = new SolidBrush(Color.FromArgb(56, 189, 248));
        g.FillRectangle(accentBrush, 6, 6, 5, 5);
        g.FillRectangle(accentBrush, 21, 21, 5, 5);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }
}

internal sealed class HotkeyMessageWindow : NativeWindow
{
    private const int WmHotkey = 0x0312;
    private readonly Dictionary<int, Action> _handlers;

    public HotkeyMessageWindow(Dictionary<int, Action> handlers)
    {
        _handlers = handlers;
        CreateHandle(new CreateParams());
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && _handlers.TryGetValue(m.WParam.ToInt32(), out Action? handler))
        {
            handler();
        }
        base.WndProc(ref m);
    }
}

internal static class NativeMethods
{
    public static readonly IntPtr HwndTopmost = new(-1);
    public const uint SwpShowWindow = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);
}
