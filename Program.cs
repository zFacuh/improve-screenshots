using System.Threading;
using System.Windows.Forms;

namespace CapturaRapida;

internal static class Program
{
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    private static void Main()
    {
        _singleInstanceMutex = new Mutex(true, @"Local\CapturaRapida_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "CapturaRápida ya se está ejecutando en la bandeja del sistema (junto al reloj).\nUsa Ctrl + Shift + S para tomar una captura.",
                "CapturaRápida",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var context = new TrayAppContext();
        Application.Run(context);

        _singleInstanceMutex.ReleaseMutex();
        _singleInstanceMutex.Dispose();
    }
}
