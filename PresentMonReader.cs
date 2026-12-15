using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CapturaRapida;

/// <summary>
/// Corre PresentMon (Intel) en segundo plano y calcula FPS y latencia de input
/// por proceso. Requiere admin o pertenecer al grupo "Performance Log Users".
/// </summary>
internal sealed class PresentMonReader : IDisposable
{
    private const string SessionName = "CapturaRapida";
    private const double FpsWindowSeconds = 1.0;
    private const double InputWindowSeconds = 10.0;
    private const int MaxInputSamples = 20;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(15);
    private const int MaxFailedStarts = 3;

    private sealed class ProcessFrames
    {
        public readonly Queue<(double Start, double FrameTimeMs)> Frames = new();
        public readonly Queue<(double Start, double LatencyMs)> Inputs = new();
        public long LastArrivalTicks;
    }

    private readonly object _lock = new();
    private readonly Dictionary<int, ProcessFrames> _byPid = new();
    private readonly string? _exePath;
    private Process? _process;
    private IntPtr _job;
    private Thread? _readerThread;
    private long _lastStartTicks;
    private long _lastPruneTicks;
    private int _failedStarts;
    private System.Text.StringBuilder? _stderr;

    public PresentMonReader()
    {
        _exePath = FindExecutable();
    }

    public bool IsAvailable => _exePath != null;
    public string? LastError { get; private set; }

    public bool IsRunning => _process is { HasExited: false };

    /// <summary>Reintenta si PresentMon se cayó; después de 3 fallos seguidos deja de intentar.</summary>
    public void RestartIfDue()
    {
        if (!IsRunning && _failedStarts < MaxFailedStarts && Stopwatch.GetElapsedTime(_lastStartTicks) > RetryAfter)
        {
            Start();
        }
    }

    public void Start()
    {
        if (_exePath == null || IsRunning)
        {
            return;
        }

        _lastStartTicks = Stopwatch.GetTimestamp();
        _process?.Dispose();
        _process = null;
        var psi = new ProcessStartInfo
        {
            FileName = _exePath,
            Arguments = $"--output_stdout --no_console_stats --v2_metrics --no_track_gpu " +
                        $"--exclude dwm.exe --exclude {Path.GetFileName(Environment.ProcessPath ?? "CapturaRapida.exe")} " +
                        $"--session_name {SessionName} --stop_existing_session",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        try
        {
            _process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _failedStarts++;
            return;
        }

        if (_process == null)
        {
            return;
        }

        AttachToKillOnCloseJob(_process);

        var stderr = new System.Text.StringBuilder();
        _process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (stderr)
                {
                    if (stderr.Length < 4096)
                    {
                        stderr.AppendLine(e.Data.Trim());
                    }
                }
            }
        };
        _process.BeginErrorReadLine();
        _stderr = stderr;

        Process proc = _process;
        _readerThread = new Thread(() => ReadLoop(proc)) { IsBackground = true, Name = "PresentMonReader" };
        _readerThread.Start();
    }

    public void Stop()
    {
        Process? proc = _process;
        _process = null;
        if (proc != null)
        {
            // Frenar la sesión ETW (< 1 ms) hace que PresentMon termine solo; si no, se mata
            // en segundo plano para no trabar el hilo de la UI.
            StopEtwSession();
            _ = Task.Run(() =>
            {
                try
                {
                    if (!proc.WaitForExit(500))
                    {
                        proc.Kill();
                    }
                }
                catch
                {
                    // ignorado
                }
                proc.Dispose();
            });
        }

        lock (_lock)
        {
            _byPid.Clear();
        }
    }

    /// <summary>FPS y latencia de input (ms) del proceso indicado, o null si no hay datos.</summary>
    public (double? Fps, double? InputLatencyMs) GetStats(int pid)
    {
        lock (_lock)
        {
            if (!_byPid.TryGetValue(pid, out ProcessFrames? pf))
            {
                return (null, null);
            }

            bool stale = Stopwatch.GetElapsedTime(pf.LastArrivalTicks) > StaleAfter;
            double? fps = null;
            if (!stale && pf.Frames.Count > 0)
            {
                double avg = pf.Frames.Average(f => f.FrameTimeMs);
                if (avg > 0)
                {
                    fps = 1000.0 / avg;
                }
            }

            double? input = !stale && pf.Inputs.Count > 0 ? pf.Inputs.Average(i => i.LatencyMs) : null;
            return (fps, input);
        }
    }

    private void ReadLoop(Process proc)
    {
        try
        {
            StreamReader stdout = proc.StandardOutput;
            string? header = stdout.ReadLine();
            if (header == null)
            {
                proc.WaitForExit(2000);
                System.Text.StringBuilder? err = _stderr;
                string text = "";
                if (err != null)
                {
                    lock (err)
                    {
                        text = err.ToString().Trim();
                    }
                }
                LastError = text.Length > 0 ? text : "PresentMon se cerró sin datos";
                _failedStarts++;
                return;
            }

            _failedStarts = 0;
            LastError = null;
            string[] cols = header.Split(',');
            int iPid = Array.IndexOf(cols, "ProcessID");
            int iStart = Array.IndexOf(cols, "CPUStartTime");
            int iFrame = Array.IndexOf(cols, "FrameTime");
            int iInput = Array.IndexOf(cols, "AllInputToPhotonLatency");
            if (iPid < 0 || iStart < 0 || iFrame < 0)
            {
                LastError = "Formato de CSV de PresentMon inesperado";
                return;
            }
            string? line;
            while ((line = stdout.ReadLine()) != null)
            {
                // Parseo sin Split: solo se leen las 4 columnas que importan.
                ReadOnlySpan<char> pidF = default, startF = default, frameF = default, inputF = default;
                ReadOnlySpan<char> rest = line.AsSpan();
                for (int col = 0; ; col++)
                {
                    int comma = rest.IndexOf(',');
                    ReadOnlySpan<char> field = comma < 0 ? rest : rest[..comma];
                    if (col == iPid) pidF = field;
                    else if (col == iStart) startF = field;
                    else if (col == iFrame) frameF = field;
                    else if (col == iInput) inputF = field;
                    if (comma < 0)
                    {
                        break;
                    }
                    rest = rest[(comma + 1)..];
                }

                if (!int.TryParse(pidF, out int pid) ||
                    !TryParse(startF, out double start) ||
                    !TryParse(frameF, out double frameMs) ||
                    frameMs <= 0)
                {
                    continue;
                }

                AddFrame(pid, start, frameMs, TryParse(inputF, out double inputMs) ? inputMs : null);
            }
        }
        catch
        {
            // El proceso se cerró o se mató; nada que hacer.
        }
    }

    private void AddFrame(int pid, double start, double frameMs, double? inputMs)
    {
        lock (_lock)
        {
            if (!_byPid.TryGetValue(pid, out ProcessFrames? pf))
            {
                pf = new ProcessFrames();
                _byPid[pid] = pf;
            }

            pf.LastArrivalTicks = Stopwatch.GetTimestamp();
            pf.Frames.Enqueue((start, frameMs));
            while (pf.Frames.Count > 0 && pf.Frames.Peek().Start < start - FpsWindowSeconds)
            {
                pf.Frames.Dequeue();
            }

            if (inputMs is double ms)
            {
                pf.Inputs.Enqueue((start, ms));
            }
            while (pf.Inputs.Count > 0 &&
                   (pf.Inputs.Count > MaxInputSamples || pf.Inputs.Peek().Start < start - InputWindowSeconds))
            {
                pf.Inputs.Dequeue();
            }

            // Limpieza cada 10 s de procesos que ya no presentan frames.
            if (Stopwatch.GetElapsedTime(_lastPruneTicks) > TimeSpan.FromSeconds(10))
            {
                _lastPruneTicks = Stopwatch.GetTimestamp();
                foreach (int dead in _byPid.Where(kv => Stopwatch.GetElapsedTime(kv.Value.LastArrivalTicks) > TimeSpan.FromSeconds(10))
                                           .Select(kv => kv.Key).ToList())
                {
                    _byPid.Remove(dead);
                }
            }
        }
    }

    private static bool TryParse(ReadOnlySpan<char> s, out double value) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>
    /// Frena la sesión ETW de PresentMon vía API (sin lanzar otro proceso). También se llama
    /// al iniciar la app por si quedó huérfana de un cierre forzado.
    /// </summary>
    public static void StopEtwSession()
    {
        const int PropsSize = 120;               // sizeof(EVENT_TRACE_PROPERTIES) en x64
        const int NameBytes = 1024 * 2;
        const uint EventTraceControlStop = 1;
        int total = PropsSize + NameBytes * 2;
        IntPtr buf = Marshal.AllocHGlobal(total);
        try
        {
            Marshal.Copy(new byte[total], 0, buf, total);
            Marshal.WriteInt32(buf, 0, total);                         // Wnode.BufferSize
            Marshal.WriteInt32(buf, 112, PropsSize + NameBytes);       // LogFileNameOffset
            Marshal.WriteInt32(buf, 116, PropsSize);                   // LoggerNameOffset
            ControlTraceW(0, SessionName, buf, EventTraceControlStop);
        }
        catch
        {
            // ignorado
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    private static string? FindExecutable()
    {
        string baseDir = AppContext.BaseDirectory;
        foreach (string dir in new[] { baseDir, Path.Combine(baseDir, "tools") })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }
            string? exe = Directory.GetFiles(dir, "PresentMon*.exe").OrderByDescending(p => p).FirstOrDefault();
            if (exe != null)
            {
                return exe;
            }
        }
        return null;
    }

    // --- Job object: si CapturaRápida muere, Windows mata PresentMon también. ---

    private void AttachToKillOnCloseJob(Process proc)
    {
        if (_job == IntPtr.Zero)
        {
            _job = CreateJobObject(IntPtr.Zero, null);
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ptr, (uint)size);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        try
        {
            AssignProcessToJobObject(_job, proc.Handle);
        }
        catch
        {
            // ignorado
        }
    }

    public void Dispose()
    {
        Stop();
        if (_job != IntPtr.Zero)
        {
            CloseHandle(_job);
            _job = IntPtr.Zero;
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
