using System.Runtime.InteropServices;

namespace GUARD_plus.Services;

/// <summary>
/// Direct P/Invoke wrapper for NVIDIA Management Library (nvml.dll) in System32
/// so GPU metrics update with zero external process spawns.
/// </summary>
public sealed class NvmlNative : IDisposable
{
    private const int NVML_SUCCESS = 0;
    private const int NVML_TEMPERATURE_GPU = 0;
    private const int NVML_CLOCK_GRAPHICS = 0;

    private bool _initialized;
    private nint _device;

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

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(nint device, int sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(nint device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(nint device, out NvmlMemory memory);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetClockInfo(nint device, int clockType, out uint clockMhz);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(nint device, out uint powerMw);

    public bool TryEnsureInitialized()
    {
        if (_initialized && _device != 0) return true;
        try
        {
            if (nvmlInit_v2() == NVML_SUCCESS && nvmlDeviceGetHandleByIndex_v2(0, out _device) == NVML_SUCCESS)
            {
                _initialized = true;
                return true;
            }
        }
        catch
        {
            // nvml.dll missing or GPU asleep
        }
        return false;
    }

    public (double? tempC, double? usagePct, double? vramUsedMb, double? vramTotalMb, double? clockMhz, double? powerW, string note) Read()
    {
        if (!TryEnsureInitialized())
            return (null, null, null, null, null, null, "NVML unavailable");

        try
        {
            double? temp = nvmlDeviceGetTemperature(_device, NVML_TEMPERATURE_GPU, out uint t) == NVML_SUCCESS ? t : null;
            double? util = nvmlDeviceGetUtilizationRates(_device, out var u) == NVML_SUCCESS ? u.gpu : null;
            double? usedMb = null;
            double? totalMb = null;
            if (nvmlDeviceGetMemoryInfo(_device, out var mem) == NVML_SUCCESS)
            {
                usedMb = mem.used / (1024.0 * 1024.0);
                totalMb = mem.total / (1024.0 * 1024.0);
            }
            double? clk = nvmlDeviceGetClockInfo(_device, NVML_CLOCK_GRAPHICS, out uint c) == NVML_SUCCESS ? c : null;
            double? pwr = nvmlDeviceGetPowerUsage(_device, out uint mw) == NVML_SUCCESS ? mw / 1000.0 : null;
            string note = (temp == null && util == null) ? "GPU asleep (D3cold)" : "Active (NVML)";
            return (temp, util, usedMb, totalMb, clk, pwr, note);
        }
        catch
        {
            return (null, null, null, null, null, null, "NVML read error");
        }
    }

    public void Dispose()
    {
        if (_initialized)
        {
            try { nvmlShutdown(); } catch { }
            _initialized = false;
            _device = 0;
        }
    }
}
