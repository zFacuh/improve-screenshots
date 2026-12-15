using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace CapturaRapida;

internal sealed record MetricsSnapshot(
    double? CpuUsage,
    double? CpuTemp,
    double? GpuUsage,
    double? GpuTemp,
    double? VramUsedGb,
    double? VramTotalGb,
    double? RamUsedGb,
    double? RamTotalGb);

/// <summary>
/// Lee las métricas del sistema sin instalar nada:
/// CPU → contador de Windows (igual que el Administrador de tareas),
/// RAM → GlobalMemoryStatusEx, GPU → NVML (driver de NVIDIA),
/// temperatura de CPU → memoria compartida de MSI Afterburner.
/// </summary>
internal sealed class MetricsSampler : IDisposable
{
    private readonly CpuCounter _cpu = new();
    private readonly Nvml _nvml = new();
    private readonly AfterburnerReader _afterburner = new();

    public MetricsSnapshot Sample()
    {
        (double? ramUsed, double? ramTotal) = ReadRam();
        Nvml.Reading? gpu = _nvml.Read();

        return new MetricsSnapshot(
            _cpu.Read(),
            _afterburner.Read("CPU temperature"),
            gpu?.Usage,
            gpu?.Temp,
            gpu?.VramUsedGb,
            gpu?.VramTotalGb,
            ramUsed,
            ramTotal);
    }

    public void Dispose()
    {
        _cpu.Dispose();
        _nvml.Dispose();
        _afterburner.Dispose();
    }

    private static (double?, double?) ReadRam()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return (null, null);
        }
        const double gb = 1024.0 * 1024 * 1024;
        return ((status.ullTotalPhys - status.ullAvailPhys) / gb, status.ullTotalPhys / gb);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    // ---------------------------------------------------------------- CPU (PDH)

    private sealed class CpuCounter : IDisposable
    {
        private const uint PdhFmtDouble = 0x00000200;
        private const uint PdhFmtNoCap100 = 0x00008000;
        private IntPtr _query;
        private IntPtr _counter;

        public CpuCounter()
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
            {
                _query = IntPtr.Zero;
                return;
            }
            // "% Processor Utility" es lo que muestra el Administrador de tareas.
            if (PdhAddEnglishCounter(_query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out _counter) != 0 &&
                PdhAddEnglishCounter(_query, @"\Processor(_Total)\% Processor Time", IntPtr.Zero, out _counter) != 0)
            {
                _counter = IntPtr.Zero;
                PdhCloseQuery(_query);
                _query = IntPtr.Zero;
                return;
            }
            PdhCollectQueryData(_query);
        }

        public double? Read()
        {
            if (_query == IntPtr.Zero || _counter == IntPtr.Zero)
            {
                return null;
            }
            if (PdhCollectQueryData(_query) != 0 ||
                PdhGetFormattedCounterValue(_counter, PdhFmtDouble | PdhFmtNoCap100, out _, out PDH_FMT_COUNTERVALUE value) != 0)
            {
                return null;
            }
            return Math.Clamp(value.doubleValue, 0, 100);
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero)
            {
                PdhCloseQuery(_query);
                _query = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double doubleValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr hQuery);

        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PDH_FMT_COUNTERVALUE pValue);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr hQuery);
    }

    // ---------------------------------------------------------------- GPU (NVML)

    private sealed class Nvml : IDisposable
    {
        public sealed record Reading(double? Usage, double? Temp, double? VramUsedGb, double? VramTotalGb);

        private bool _initialized;
        private bool _failed;
        private IntPtr _device;

        public Reading? Read()
        {
            if (!EnsureInit())
            {
                return null;
            }

            double? usage = nvmlDeviceGetUtilizationRates(_device, out NvmlUtilization util) == 0 ? util.gpu : null;
            double? temp = nvmlDeviceGetTemperature(_device, 0, out uint t) == 0 ? t : null;
            double? used = null, total = null;
            if (nvmlDeviceGetMemoryInfo(_device, out NvmlMemory mem) == 0)
            {
                const double gb = 1024.0 * 1024 * 1024;
                used = mem.used / gb;
                total = mem.total / gb;
            }
            return new Reading(usage, temp, used, total);
        }

        private bool EnsureInit()
        {
            if (_initialized)
            {
                return true;
            }
            if (_failed)
            {
                return false;
            }
            try
            {
                if (nvmlInit_v2() == 0)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(0, out _device) == 0)
                    {
                        _initialized = true;
                        return true;
                    }
                    nvmlShutdown();
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                // No hay GPU NVIDIA o driver.
            }
            _failed = true;
            return false;
        }

        public void Dispose()
        {
            if (_initialized)
            {
                nvmlShutdown();
                _initialized = false;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlUtilization
        {
            public uint gpu;
            public uint memory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlMemory
        {
            public ulong total;
            public ulong free;
            public ulong used;
        }

        [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] private static extern int nvmlShutdown();
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
    }

    // ---------------------------------------------------------------- MSI Afterburner

    private sealed class AfterburnerReader : IDisposable
    {
        private const uint SignatureMahm = 0x4D41484D; // 'MAHM'
        private const int MaxPath = 260;
        private const int DataOffset = MaxPath * 5;

        private readonly byte[] _nameBuffer = new byte[MaxPath];
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _view;
        private long _lastAttemptTicks;
        private long _openedTicks;

        public double? Read(string sourceName)
        {
            // Reabrir cada 10 s: si Afterburner se cerró de golpe, el mapeo viejo
            // seguiría devolviendo la última temperatura para siempre.
            if (_view != null && System.Diagnostics.Stopwatch.GetElapsedTime(_openedTicks) > TimeSpan.FromSeconds(10))
            {
                Close();
                _lastAttemptTicks = 0;
            }

            if (!EnsureOpen())
            {
                return null;
            }

            try
            {
                if (_view!.ReadUInt32(0) != SignatureMahm)
                {
                    Close(); // Afterburner se está cerrando o se reinició.
                    return null;
                }

                uint headerSize = _view.ReadUInt32(8);
                uint count = _view.ReadUInt32(12);
                uint entrySize = _view.ReadUInt32(16);
                if (headerSize < 20 || entrySize < DataOffset + 4 || count > 1024)
                {
                    return null; // Afterburner reinicializando: datos inválidos.
                }
                byte[] buffer = _nameBuffer;

                for (uint i = 0; i < count; i++)
                {
                    long offset = headerSize + (long)i * entrySize;
                    if (offset + DataOffset + 4 > _view.Capacity)
                    {
                        break;
                    }
                    _view.ReadArray(offset, buffer, 0, MaxPath);
                    int len = Array.IndexOf(buffer, (byte)0);
                    string name = Encoding.ASCII.GetString(buffer, 0, len < 0 ? MaxPath : len);
                    if (name.Equals(sourceName, StringComparison.OrdinalIgnoreCase))
                    {
                        float value = _view.ReadSingle(offset + DataOffset);
                        return value is float.MaxValue or < -100 or > 1000 ? null : value;
                    }
                }
            }
            catch
            {
                Close();
            }
            return null;
        }

        private bool EnsureOpen()
        {
            if (_view != null)
            {
                return true;
            }
            // Si Afterburner no está abierto, reintentar cada 5 s.
            if (System.Diagnostics.Stopwatch.GetElapsedTime(_lastAttemptTicks) < TimeSpan.FromSeconds(5) && _lastAttemptTicks != 0)
            {
                return false;
            }
            _lastAttemptTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read);
                _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                _openedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                return true;
            }
            catch
            {
                Close();
                return false;
            }
        }

        private void Close()
        {
            _view?.Dispose();
            _mmf?.Dispose();
            _view = null;
            _mmf = null;
        }

        public void Dispose() => Close();
    }
}
