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
    private readonly LowLevelHotkeyHook _keyboardHook;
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

        bool metricsRegistered = NativeMethods.RegisterHotKey(
            _hotkeyWindow.Handle,
            MetricsHotkeyId,
            ModControl | ModShift | ModNoRepeat,
            (uint)Keys.M);

        // Hook de teclado de bajo nivel: muchos juegos registran el teclado con RIDEV_NOHOTKEYS,
        // que desactiva RegisterHotKey mientras están en primer plano. El hook corre antes y
        // no le afecta. RegisterHotKey queda como respaldo (no hay doble disparo: el hook se
        // traga la tecla, así que Windows nunca genera el WM_HOTKEY).
        _keyboardHook = new LowLevelHotkeyHook(_hotkeyWindow.Handle, new Dictionary<Keys, int>
        {
            [Keys.S] = HotkeyId,
            [Keys.M] = MetricsHotkeyId
        });

        if (!registered && !_keyboardHook.IsInstalled)
        {
            _trayIcon.Text = "CapturaRápida (Atajo ocupado - usar clic)";
        }

        if (!metricsRegistered && !_keyboardHook.IsInstalled)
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
            _keyboardHook.Dispose();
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

/// <summary>
/// Detecta Ctrl + Shift + tecla con WH_KEYBOARD_LL y le manda WM_HOTKEY a la ventana de atajos.
/// El callback solo postea un mensaje (debe ser rapidísimo: si tarda, Windows quita el hook).
/// Se traga la tecla para que el juego no la reciba.
/// </summary>
internal sealed class LowLevelHotkeyHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
    private const int WmHotkey = 0x0312;
    private const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkLWin = 0x5B, VkRWin = 0x5C;

    private readonly IntPtr _target;
    private readonly Dictionary<Keys, int> _keys;
    private readonly HookProc _proc; // referencia viva para que el GC no lo junte
    private readonly HashSet<int> _swallowed = new();
    private IntPtr _hook;

    public LowLevelHotkeyHook(IntPtr target, Dictionary<Keys, int> keys)
    {
        _target = target;
        _keys = keys;
        _proc = Callback;
        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
    }

    public bool IsInstalled => _hook != IntPtr.Zero;

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            int vk = Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode

            if (msg is WmKeyDown or WmSysKeyDown && _keys.TryGetValue((Keys)vk, out int id) &&
                IsDown(VkControl) && IsDown(VkShift) &&
                !IsDown(VkMenu) && !IsDown(VkLWin) && !IsDown(VkRWin))
            {
                // Autorepeat (tecla mantenida): tragarla sin volver a disparar.
                if (_swallowed.Add(vk))
                {
                    PostMessage(_target, WmHotkey, (IntPtr)id, IntPtr.Zero);
                }
                return (IntPtr)1;
            }

            if (msg is WmKeyUp or WmSysKeyUp && _swallowed.Remove(vk))
            {
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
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
