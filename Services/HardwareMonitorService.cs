using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using GUARD_plus.Models;

namespace GUARD_plus.Services;

public sealed class HardwareMonitorService : IDisposable
{
    private readonly Lock _initLock = new();
    private Computer? _computer;
    private readonly NvmlNative _nvml = new();
    private PerformanceCounter? _cpuTotalCounter;
    private PerformanceCounter? _diskTimeCounter;
    private bool _initialized;
    private bool _lhmOpened;
    private StaticSpecs? _cachedSpecs;
    private FullPcSpecs? _cachedDetailedSpecs;

    public HardwareMonitorService()
    {
        // Defer LHM/NVML/PerformanceCounter probing off the UI constructor so GUARD+ opens instantly.
    }

    private static string GetSystemDriveRoot() =>
        Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    private static string GetSystemDriveLabel() =>
        GetSystemDriveRoot().TrimEnd('\\');

    private void EnsureInitialized()
    {
        if (_initialized) return;
        lock (_initLock)
        {
            if (_initialized) return;
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMemoryEnabled = false,      // Read via GlobalMemoryStatusEx (<0.1ms; skips slow RAMSPD SMBus probe)
                IsStorageEnabled = true,
                IsBatteryEnabled = true,
                IsMotherboardEnabled = false, // Fans use AWCC WMI directly; skips slow LPC SuperIO probe
                IsControllerEnabled = false,
                IsNetworkEnabled = false
            };

            try
            {
                _computer.Open();
                _lhmOpened = true;
            }
            catch
            {
                _lhmOpened = false;
            }

            try
            {
                _cpuTotalCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total");
                _ = _cpuTotalCounter.NextValue();
            }
            catch
            {
                try
                {
                    _cpuTotalCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                    _ = _cpuTotalCounter.NextValue();
                }
                catch { _cpuTotalCounter = null; }
            }

            try
            {
                _diskTimeCounter = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total");
                _ = _diskTimeCounter.NextValue();
            }
            catch { _diskTimeCounter = null; }

            _initialized = true;
        }
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public StaticSpecs GetStaticSpecs()
    {
        if (_cachedSpecs != null) return _cachedSpecs;

        string model = "Dell G15 Series";
        string cpu = "Processor";
        string gpu = "GPU";
        string ram = "RAM";
        string disk = "NVMe SSD";
        string sysDrive = GetSystemDriveLabel();

        try
        {
            using var cs = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            foreach (ManagementObject o in cs.Get())
            {
                string raw = $"{o["Manufacturer"]} {o["Model"]}".Trim();
                if (!string.IsNullOrWhiteSpace(raw)) model = raw;
                break;
            }
        }
        catch { }

        try
        {
            using var proc = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (ManagementObject o in proc.Get())
            {
                cpu = (o["Name"]?.ToString() ?? cpu).Trim();
                break;
            }
        }
        catch { }

        string gpuCompact = "Detecting...";
        string primaryGpuShort = "GPU";
        try
        {
            var gpus = new List<string>();
            using var vc = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            foreach (ManagementObject o in vc.Get())
            {
                string? g = o["Name"]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(g)) gpus.Add(g);
            }
            if (gpus.Count > 0)
            {
                gpu = string.Join(" + ", gpus);
                var physicalRaw = gpus
                    .Where(x => !x.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                                !x.Contains("Basic Display", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var physical = physicalRaw.Select(ShortenGpuName).ToList();
                int virtCount = gpus.Count - physical.Count;
                gpuCompact = physical.Count > 0
                    ? string.Join(" + ", physical) + (virtCount > 0 ? $" (+{virtCount} virtual)" : "")
                    : ShortenGpuName(gpus[0]);

                string? discrete = physicalRaw.FirstOrDefault(x =>
                    x.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                    x.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                    x.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                    x.Contains("GTX", StringComparison.OrdinalIgnoreCase));
                string? chosen = discrete ?? physicalRaw.FirstOrDefault() ?? gpus.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(chosen))
                    primaryGpuShort = ShortenGpuName(chosen);
            }
        }
        catch { }

        try
        {
            ulong totalBytes = 0;
            uint speed = 0;
            int slots = 0;
            string ddrLabel = "";
            using var pm = new ManagementObjectSearcher("SELECT Capacity, ConfiguredClockSpeed, Speed, SMBIOSMemoryType, MemoryType FROM Win32_PhysicalMemory");
            foreach (ManagementObject o in pm.Get())
            {
                totalBytes += Convert.ToUInt64(o["Capacity"] ?? 0);
                uint sp = Convert.ToUInt32(o["ConfiguredClockSpeed"] ?? o["Speed"] ?? 0);
                if (sp > speed) speed = sp;
                if (string.IsNullOrEmpty(ddrLabel))
                    ddrLabel = DecodeDdrLabel(o["SMBIOSMemoryType"], o["MemoryType"], speed);
                slots++;
            }
            if (totalBytes > 0)
            {
                double gb = totalBytes / (1024.0 * 1024.0 * 1024.0);
                string memType = string.IsNullOrEmpty(ddrLabel) ? "" : $" {ddrLabel}";
                ram = speed > 0
                    ? $"{gb:0.#} GB{memType} @ {speed} MT/s ({slots} slots)"
                    : $"{gb:0.#} GB{memType} ({slots} slots)";
            }
        }
        catch { }

        try
        {
            using var dd = new ManagementObjectSearcher("SELECT Model, Size FROM Win32_DiskDrive WHERE Index = 0");
            foreach (ManagementObject o in dd.Get())
            {
                string m = (o["Model"]?.ToString() ?? "SSD").Trim();
                double gb = Convert.ToDouble(o["Size"] ?? 0) / 1_000_000_000.0;
                disk = gb > 0 ? $"{m} ({gb:0} GB)" : m;
                break;
            }
        }
        catch { }

        _cachedSpecs = new StaticSpecs
        {
            MachineModel = model,
            CpuName = cpu,
            GpuName = gpu,
            PrimaryGpuShort = primaryGpuShort,
            GpuCompactSummary = gpuCompact,
            RamSpec = ram,
            DiskName = disk,
            SystemDriveLabel = sysDrive
        };
        return _cachedSpecs;
    }

    private static string DecodeDdrLabel(object? smbiosObj, object? legacyObj, uint speedMt)
    {
        uint smbios = Convert.ToUInt32(smbiosObj ?? 0);
        uint legacy = Convert.ToUInt32(legacyObj ?? 0);
        uint code = smbios != 0 ? smbios : legacy;
        return code switch
        {
            24 => "DDR3",
            26 => "DDR4",
            34 => "DDR5",
            35 => "LPDDR5",
            30 => "LPDDR4",
            _ => speedMt >= 4400 ? "DDR5" : speedMt >= 2000 ? "DDR4" : ""
        };
    }

    private static string ShortenGpuName(string name) =>
        name.Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Laptop GPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD Radeon(TM) Graphics", "Radeon iGPU", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel(R) UHD Graphics", "Intel UHD", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel(R) Iris(R) Xe Graphics", "Iris Xe", StringComparison.OrdinalIgnoreCase)
            .Trim();

    public FullPcSpecs GetDetailedSpecs()
    {
        if (_cachedDetailedSpecs != null) return _cachedDetailedSpecs;
        var basic = GetStaticSpecs();

        string sku = "N/A", mb = "Unknown", biosVer = "N/A", biosDate = "N/A";
        string osCap = "Windows", osVer = Environment.OSVersion.Version.ToString(), osBuild = "", osArch = Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit";
        string uptime = "";

        try
        {
            using var cs = new ManagementObjectSearcher("SELECT SystemSKUNumber FROM Win32_ComputerSystem");
            foreach (ManagementObject o in cs.Get())
            {
                sku = (o["SystemSKUNumber"]?.ToString() ?? sku).Trim();
                break;
            }
        }
        catch { }

        try
        {
            using var bb = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            foreach (ManagementObject o in bb.Get())
            {
                mb = $"{o["Manufacturer"]?.ToString()?.Trim()} {o["Product"]?.ToString()?.Trim()}".Trim();
                break;
            }
        }
        catch { }

        try
        {
            using var bi = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS");
            foreach (ManagementObject o in bi.Get())
            {
                biosVer = (o["SMBIOSBIOSVersion"]?.ToString() ?? biosVer).Trim();
                string? rawDate = o["ReleaseDate"]?.ToString();
                if (!string.IsNullOrEmpty(rawDate) && rawDate.Length >= 8)
                {
                    var dt = ManagementDateTimeConverter.ToDateTime(rawDate);
                    biosDate = dt.ToString("yyyy-MM-dd");
                }
                break;
            }
        }
        catch { }

        try
        {
            using var os = new ManagementObjectSearcher("SELECT Caption, Version, BuildNumber, OSArchitecture, LastBootUpTime FROM Win32_OperatingSystem");
            foreach (ManagementObject o in os.Get())
            {
                osCap = (o["Caption"]?.ToString() ?? osCap).Trim();
                osVer = (o["Version"]?.ToString() ?? osVer).Trim();
                osBuild = (o["BuildNumber"]?.ToString() ?? osBuild).Trim();
                osArch = (o["OSArchitecture"]?.ToString() ?? osArch).Trim();
                string? bootRaw = o["LastBootUpTime"]?.ToString();
                if (!string.IsNullOrEmpty(bootRaw))
                {
                    var boot = ManagementDateTimeConverter.ToDateTime(bootRaw);
                    var ts = DateTime.Now - boot;
                    uptime = ts.Days > 0 ? $"{ts.Days}d {ts.Hours}h {ts.Minutes}m" : $"{ts.Hours}h {ts.Minutes}m";
                }
                break;
            }
        }
        catch { }

        int cores = Environment.ProcessorCount / 2, threads = Environment.ProcessorCount;
        uint maxClk = 0;
        string socket = "", cacheText = "";
        try
        {
            using var pr = new ManagementObjectSearcher("SELECT NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, SocketDesignation, L2CacheSize, L3CacheSize FROM Win32_Processor");
            foreach (ManagementObject o in pr.Get())
            {
                cores = Convert.ToInt32(o["NumberOfCores"] ?? cores);
                threads = Convert.ToInt32(o["NumberOfLogicalProcessors"] ?? threads);
                maxClk = Convert.ToUInt32(o["MaxClockSpeed"] ?? 0);
                socket = (o["SocketDesignation"]?.ToString() ?? "").Trim();
                uint l2 = Convert.ToUInt32(o["L2CacheSize"] ?? 0);
                uint l3 = Convert.ToUInt32(o["L3CacheSize"] ?? 0);
                cacheText = $"L2 {l2 / 1024.0:0.#} MB / L3 {l3 / 1024.0:0.#} MB";
                break;
            }
        }
        catch { }

        var qwordVramByDesc = ReadRegistryGpuMemory();
        var gpus = new List<GpuAdapterInfo>();
        try
        {
            using var vc = new ManagementObjectSearcher("SELECT Name, AdapterRAM, DriverVersion, DriverDate, Status FROM Win32_VideoController");
            foreach (ManagementObject o in vc.Get())
            {
                string name = (o["Name"]?.ToString() ?? "Display Adapter").Trim();
                long vramBytes = 0;
                if (qwordVramByDesc.TryGetValue(name, out long qw) && qw > 0)
                    vramBytes = qw;
                else
                    vramBytes = Convert.ToInt64(o["AdapterRAM"] ?? 0);

                if (vramBytes >= 4290000000L && vramBytes < 4294967296L)
                    vramBytes = 4L * 1024 * 1024 * 1024;

                string vramText = vramBytes > 0 ? CleanupCandidate.FormatBytes(vramBytes) : "Shared / Virtual";
                string drvVer = (o["DriverVersion"]?.ToString() ?? "—").Trim();
                string drvDate = "—";
                string? rawD = o["DriverDate"]?.ToString();
                if (!string.IsNullOrEmpty(rawD) && rawD.Length >= 8)
                {
                    try { drvDate = ManagementDateTimeConverter.ToDateTime(rawD).ToString("yyyy-MM-dd"); } catch { }
                }
                string status = (o["Status"]?.ToString() ?? "OK").Trim();
                gpus.Add(new GpuAdapterInfo(name, vramText, drvVer, drvDate, status));
            }
        }
        catch { }

        var sticks = new List<RamStickInfo>();
        try
        {
            using var pm = new ManagementObjectSearcher("SELECT DeviceLocator, BankLabel, Manufacturer, PartNumber, Capacity, ConfiguredClockSpeed, Speed, FormFactor, SMBIOSMemoryType, MemoryType FROM Win32_PhysicalMemory");
            int slotNum = 1;
            foreach (ManagementObject o in pm.Get())
            {
                string rawLoc = (o["DeviceLocator"]?.ToString() ?? o["BankLabel"]?.ToString() ?? "DIMM").Trim();
                string slot = $"Slot {slotNum} ({rawLoc})";

                string rawMf = (o["Manufacturer"]?.ToString() ?? "—").Trim();
                string mf = rawMf.ToUpperInvariant() switch
                {
                    var s when s.StartsWith("80AD") || s.Contains("HYNIX") => "SK hynix",
                    var s when s.StartsWith("80CE") || s.Contains("SAMSUNG") => "Samsung",
                    var s when s.StartsWith("802C") || s.Contains("MICRON") => "Micron",
                    var s when s.StartsWith("0198") || s.Contains("KINGSTON") => "Kingston",
                    var s when s.StartsWith("859B") || s.Contains("CRUCIAL") => "Crucial",
                    _ => rawMf
                };
                string part = (o["PartNumber"]?.ToString() ?? "—").Trim();
                long cap = Convert.ToInt64(o["Capacity"] ?? 0);
                uint spd = Convert.ToUInt32(o["ConfiguredClockSpeed"] ?? o["Speed"] ?? 0);
                uint ff = Convert.ToUInt32(o["FormFactor"] ?? 0);
                string ddr = DecodeDdrLabel(o["SMBIOSMemoryType"], o["MemoryType"], spd);
                string ffBase = ff == 12 ? "SODIMM" : ff == 8 ? "DIMM" : $"Form {ff}";
                string ffText = string.IsNullOrEmpty(ddr) ? ffBase : $"{ddr} {ffBase}";
                sticks.Add(new RamStickInfo(slot, mf, part, CleanupCandidate.FormatBytes(cap), spd > 0 ? $"{spd} MT/s" : "—", ffText));
                slotNum++;
            }
        }
        catch { }

        var drives = new List<StorageDriveInfo>();
        try
        {
            using var dd = new ManagementObjectSearcher("SELECT Model, InterfaceType, Size, Partitions, Status FROM Win32_DiskDrive");
            foreach (ManagementObject o in dd.Get())
            {
                string m = (o["Model"]?.ToString() ?? "Disk").Trim();
                string iface = (o["InterfaceType"]?.ToString() ?? "—").Trim();
                long sz = Convert.ToInt64(o["Size"] ?? 0);
                int parts = Convert.ToInt32(o["Partitions"] ?? 0);
                string st = (o["Status"]?.ToString() ?? "OK").Trim();
                drives.Add(new StorageDriveInfo(m, iface, sz > 0 ? $"{sz / 1_000_000_000.0:0.#} GB" : "—", parts, st));
            }
        }
        catch { }

        var volumes = new List<VolumeInfo>();
        try
        {
            foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            {
                double totalGb = d.TotalSize / 1_073_741_824.0;
                double freeGb = d.AvailableFreeSpace / 1_073_741_824.0;
                double usedPct = totalGb > 0 ? ((totalGb - freeGb) / totalGb) * 100.0 : 0;
                volumes.Add(new VolumeInfo(
                    d.Name.TrimEnd('\\'),
                    string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel,
                    d.DriveFormat,
                    $"{totalGb:0.#} GB",
                    $"{freeGb:0.#} GB free",
                    Math.Round(usedPct, 1)));
            }
        }
        catch { }

        var nics = new List<NetworkAdapterInfo>();
        try
        {
            using var na = new ManagementObjectSearcher("SELECT Name, NetConnectionStatus, Speed, MACAddress, PhysicalAdapter FROM Win32_NetworkAdapter WHERE PhysicalAdapter = True");
            foreach (ManagementObject o in na.Get())
            {
                string name = (o["Name"]?.ToString() ?? "Adapter").Trim();
                int st = Convert.ToInt32(o["NetConnectionStatus"] ?? -1);
                string stText = st == 2 ? "Connected" : st == 7 ? "Disconnected" : st == 0 ? "Disabled" : $"State {st}";
                ulong spd = Convert.ToUInt64(o["Speed"] ?? 0);
                string spdText = spd > 0 && spd < 1_000_000_000_000UL ? $"{spd / 1_000_000.0:0.#} Mbps" : "—";
                string mac = (o["MACAddress"]?.ToString() ?? "—").Trim();
                nics.Add(new NetworkAdapterInfo(name, stText, spdText, mac));
            }
        }
        catch { }

        string batName = "Internal Battery", batDesign = "N/A", batFull = "N/A";
        uint batDesignMwh = 0, batFullMwh = 0;
        try
        {
            using var bs = new ManagementObjectSearcher(@"root\WMI", "SELECT DeviceName, DesignedCapacity FROM BatteryStaticData");
            foreach (ManagementObject o in bs.Get())
            {
                batName = CleanBatteryDeviceName(o["DeviceName"]?.ToString(), batName);
                batDesignMwh = Convert.ToUInt32(o["DesignedCapacity"] ?? 0);
                if (batDesignMwh > 0) batDesign = $"{batDesignMwh / 1000.0:0.#} Wh ({batDesignMwh} mWh)";
                break;
            }
            using var bf = new ManagementObjectSearcher(@"root\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity");
            foreach (ManagementObject o in bf.Get())
            {
                batFullMwh = Convert.ToUInt32(o["FullChargedCapacity"] ?? 0);
                if (batFullMwh > 0) batFull = $"{batFullMwh / 1000.0:0.#} Wh ({batFullMwh} mWh)";
                break;
            }
        }
        catch { }
        double batHealthPctVal = (batDesignMwh > 0 && batFullMwh > 0)
            ? Math.Round(Math.Min(100.0, batFullMwh * 100.0 / batDesignMwh), 1)
            : 0;

        _cachedDetailedSpecs = new FullPcSpecs
        {
            MachineModel = basic.MachineModel,
            SystemSku = sku,
            Motherboard = mb,
            BiosVersion = biosVer,
            BiosDate = biosDate,
            OsCaption = osCap,
            OsVersion = osVer,
            OsBuild = osBuild,
            OsArchitecture = osArch,
            UptimeText = uptime,
            CpuName = basic.CpuName,
            CpuCores = cores,
            CpuThreads = threads,
            CpuMaxClockMhz = maxClk,
            CpuSocket = socket,
            CpuCacheText = cacheText,
            RamSummary = basic.RamSpec,
            RamSticks = sticks,
            GpuAdapters = gpus,
            StorageDrives = drives,
            Volumes = volumes,
            NetworkAdapters = nics,
            BatteryName = batName,
            BatteryDesignCapacity = batDesign,
            BatteryFullChargeCapacity = batFull,
            BatteryHealthPct = batHealthPctVal
        };
        return _cachedDetailedSpecs;
    }

    private static string CleanBatteryDeviceName(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        raw = raw.Trim();
        if (!raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return raw;

        var chars = new List<char>();
        foreach (var token in raw.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                byte.TryParse(token[2..], System.Globalization.NumberStyles.HexNumber, null, out byte b) &&
                b >= 32 && b < 127)
            {
                chars.Add((char)b);
            }
        }
        string decoded = new string(chars.ToArray()).Trim();
        return decoded.Length >= 2 ? $"Battery ({decoded})" : fallback;
    }

    private static Dictionary<string, long> ReadRegistryGpuMemory()
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root == null) return map;
            foreach (var sub in root.GetSubKeyNames())
            {
                if (!sub.StartsWith("0", StringComparison.Ordinal)) continue;
                using var sk = root.OpenSubKey(sub);
                string? desc = sk?.GetValue("DriverDesc") as string;
                object? qwObj = sk?.GetValue("HardwareInformation.qwMemorySize");
                if (!string.IsNullOrWhiteSpace(desc) && qwObj != null)
                {
                    long val = qwObj switch
                    {
                        long l => l,
                        int i => i,
                        byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                        _ => 0
                    };
                    if (val > 0) map[desc] = val;
                }
            }
        }
        catch { }
        return map;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    public HardwareSnapshot Capture(FanControlService? fanService)
    {
        EnsureInitialized();
        double? cpuTemp = null, cpuClock = null, cpuPower = null, lhmCpuLoad = null;
        double? lhmGpuTemp = null, lhmGpuLoad = null, lhmGpuClock = null, lhmGpuPower = null;
        double? lhmGpuMemUsed = null, lhmGpuMemTotal = null;
        double? lhmIgpuTemp = null, lhmIgpuLoad = null, lhmIgpuClock = null, lhmIgpuPower = null;
        double? diskTemp = null;
        double? lhmBatteryTemp = null, lhmBatteryFull = null, lhmBatteryDesign = null;

        if (_lhmOpened && _computer != null)
        {
            try
            {
                foreach (var hw in _computer.Hardware)
                {
                    UpdateHardwareRecursive(hw);

                    if (hw.HardwareType == HardwareType.Cpu)
                    {
                        var coreClocks = new List<double>();
                        foreach (var s in hw.Sensors)
                        {
                            if (!s.Value.HasValue) continue;
                            double val = s.Value.Value;
                            if (s.SensorType == SensorType.Temperature &&
                                val > 1.0 && val < 150.0 &&
                                (s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                                 s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                 cpuTemp == null))
                            {
                                cpuTemp = val;
                            }
                            else if (s.SensorType == SensorType.Load && s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                            {
                                lhmCpuLoad = val;
                            }
                            else if (s.SensorType == SensorType.Clock && val > 100.0 && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                            {
                                coreClocks.Add(val);
                            }
                            else if (s.SensorType == SensorType.Power && val > 0.1 && s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                            {
                                cpuPower = val;
                            }
                        }
                        if (coreClocks.Count > 0) cpuClock = coreClocks.Average();
                    }
                    else if (hw.HardwareType == HardwareType.GpuNvidia)
                    {
                        foreach (var s in hw.Sensors)
                        {
                            if (!s.Value.HasValue) continue;
                            double val = s.Value.Value;
                            if (s.SensorType == SensorType.Temperature && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                                lhmGpuTemp = val;
                            else if (s.SensorType == SensorType.Load && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                                lhmGpuLoad = val;
                            else if (s.SensorType == SensorType.Clock && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                                lhmGpuClock = val;
                            else if (s.SensorType == SensorType.Power)
                                lhmGpuPower = val;
                            else if (s.SensorType == SensorType.SmallData && s.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase))
                                lhmGpuMemUsed = val;
                            else if (s.SensorType == SensorType.SmallData && s.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase))
                                lhmGpuMemTotal = val;
                        }
                    }
                    else if (hw.HardwareType is HardwareType.GpuAmd or HardwareType.GpuIntel)
                    {
                        foreach (var s in hw.Sensors)
                        {
                            if (!s.Value.HasValue) continue;
                            double val = s.Value.Value;
                            if (s.SensorType == SensorType.Temperature && (lhmIgpuTemp == null || s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase)))
                                lhmIgpuTemp = val;
                            else if (s.SensorType == SensorType.Load && (lhmIgpuLoad == null || s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("D3D", StringComparison.OrdinalIgnoreCase)))
                                lhmIgpuLoad = val;
                            else if (s.SensorType == SensorType.Clock && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                                lhmIgpuClock = val;
                            else if (s.SensorType == SensorType.Power)
                                lhmIgpuPower = val;
                        }
                    }
                    else if (hw.HardwareType == HardwareType.Storage && diskTemp == null)
                    {
                        foreach (var s in hw.Sensors)
                        {
                            if (s.SensorType == SensorType.Temperature && s.Value.HasValue)
                            {
                                diskTemp = s.Value.Value;
                                break;
                            }
                        }
                    }
                    else if (hw.HardwareType == HardwareType.Battery)
                    {
                        foreach (var s in hw.Sensors)
                        {
                            if (!s.Value.HasValue) continue;
                            if (s.SensorType == SensorType.Temperature)
                                lhmBatteryTemp = s.Value.Value;
                            else if (s.SensorType == SensorType.Energy && s.Name.Contains("Fully-Charged", StringComparison.OrdinalIgnoreCase))
                                lhmBatteryFull = s.Value.Value;
                            else if (s.SensorType == SensorType.Energy && s.Name.Contains("Designed", StringComparison.OrdinalIgnoreCase))
                                lhmBatteryDesign = s.Value.Value;
                        }
                    }
                }
            }
            catch { }
        }

        double cpuUsage = 0;
        try
        {
            if (_cpuTotalCounter != null)
                cpuUsage = Math.Clamp(_cpuTotalCounter.NextValue(), 0, 100);
            else if (lhmCpuLoad.HasValue)
                cpuUsage = Math.Clamp(lhmCpuLoad.Value, 0, 100);
        }
        catch { cpuUsage = lhmCpuLoad ?? 0; }

        var nvml = _nvml.Read();
        double? gpuTemp = nvml.tempC ?? lhmGpuTemp;
        double? gpuLoad = nvml.usagePct ?? lhmGpuLoad;
        double? gpuUsed = nvml.vramUsedMb ?? lhmGpuMemUsed;
        double? gpuTotal = nvml.vramTotalMb ?? lhmGpuMemTotal;
        double? gpuClock = nvml.clockMhz ?? lhmGpuClock;
        double? gpuPower = nvml.powerW ?? lhmGpuPower;
        string gpuNote;
        if (gpuTemp.HasValue)
            gpuNote = lhmGpuTemp.HasValue && nvml.tempC == null ? "Active (LHM)" : nvml.note;
        else if (lhmIgpuTemp.HasValue || lhmIgpuLoad.HasValue)
        {
            gpuTemp = lhmIgpuTemp;
            gpuLoad ??= lhmIgpuLoad;
            gpuClock ??= lhmIgpuClock;
            gpuPower ??= lhmIgpuPower;
            gpuNote = nvml.note == "GPU asleep (D3cold)" ? "dGPU Asleep · iGPU Active" : "iGPU Active";
        }
        else
        {
            gpuNote = nvml.note;
        }

        double totalRamGb = 0, availRamGb = 0, inUseRamGb = 0, ramPct = 0;
        double committedGb = 0, commitLimitGb = 0, pagedPoolMb = 0, nonPagedPoolMb = 0;
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref ms))
        {
            totalRamGb = ms.ullTotalPhys / (double)(1L << 30);
            availRamGb = ms.ullAvailPhys / (double)(1L << 30);
            inUseRamGb = totalRamGb - availRamGb;
            ramPct = ms.dwMemoryLoad;
        }
        if (GetPerformanceInfo(out var pi, (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>()))
        {
            double pageBytes = pi.PageSize;
            committedGb = (pi.CommitTotal * pageBytes) / (1L << 30);
            commitLimitGb = (pi.CommitLimit * pageBytes) / (1L << 30);
            pagedPoolMb = (pi.KernelPaged * pageBytes) / (1L << 20);
            nonPagedPoolMb = (pi.KernelNonpaged * pageBytes) / (1L << 20);
        }

        string sysDriveRoot = GetSystemDriveRoot();
        string sysDriveLabel = GetSystemDriveLabel();
        double diskFreeGb = 0, diskTotalGb = 0, diskActivePct = 0;
        try
        {
            var di = new DriveInfo(sysDriveRoot);
            diskTotalGb = di.TotalSize / (double)(1L << 30);
            diskFreeGb = di.AvailableFreeSpace / (double)(1L << 30);
        }
        catch { }
        try
        {
            if (_diskTimeCounter != null)
                diskActivePct = Math.Clamp(_diskTimeCounter.NextValue(), 0, 100);
        }
        catch { }

        var bat = ReadBatteryWmi();
        double? batHealth = bat.healthPct ?? ((lhmBatteryFull > 0 && lhmBatteryDesign > 0) ? Math.Min(100.0, lhmBatteryFull.Value / lhmBatteryDesign.Value * 100.0) : null);
        double? batTemp = bat.tempC ?? lhmBatteryTemp;
        string batTempNote = batTemp.HasValue ? $"{batTemp.Value:0.0} °C" : "Not reported by EC";

        int? awccFan1 = null, awccFan2 = null;
        if (fanService != null)
        {
            (awccFan1, awccFan2) = fanService.ReadFanRpms();
            if (!cpuTemp.HasValue || !gpuTemp.HasValue)
            {
                var (awCpu, awGpu) = fanService.ReadFallbackTemps();
                cpuTemp ??= awCpu;
                gpuTemp ??= awGpu;
            }
        }

        return new HardwareSnapshot
        {
            CpuUsagePct = cpuUsage,
            CpuTempC = cpuTemp,
            CpuClockMhz = cpuClock,
            CpuPowerW = cpuPower,
            GpuTempC = gpuTemp,
            GpuUsagePct = gpuLoad,
            GpuVramUsedMb = gpuUsed,
            GpuVramTotalMb = gpuTotal,
            GpuClockMhz = gpuClock,
            GpuPowerW = gpuPower,
            GpuStateNote = gpuNote,
            RamInUseGb = inUseRamGb,
            RamAvailableGb = availRamGb,
            RamTotalGb = totalRamGb,
            RamUsagePct = ramPct,
            RamCommittedGb = committedGb,
            RamCommitLimitGb = commitLimitGb,
            PagedPoolMb = pagedPoolMb,
            NonPagedPoolMb = nonPagedPoolMb,
            SystemDriveLabel = sysDriveLabel,
            DiskFreeGb = diskFreeGb,
            DiskTotalGb = diskTotalGb,
            DiskTempC = diskTemp,
            DiskActivePct = diskActivePct,
            BatteryChargePct = bat.chargePct,
            IsAcOnline = bat.powerOnline,
            IsCharging = bat.charging,
            IsDischarging = bat.discharging,
            BatteryRateW = bat.rateW,
            BatteryVoltageV = bat.voltageV,
            BatteryHealthPct = batHealth,
            BatteryCycleCount = bat.cycleCount,
            BatteryTempC = batTemp,
            BatteryTempNote = batTempNote,
            AwccAvailable = fanService?.IsAwccAvailable ?? false,
            AwccNeedsAdmin = fanService?.AwccNeedsAdmin ?? false,
            Fan1Id = fanService?.CpuFanId ?? 0x32,
            Fan2Id = fanService?.GpuFanId ?? 0x33,
            Fan1Rpm = awccFan1,
            Fan1ScaleRpm = fanService?.Fan1ScaleRpm ?? 5600,
            Fan2Rpm = awccFan2,
            Fan2ScaleRpm = fanService?.Fan2ScaleRpm ?? 5300,
            ThermalModeLabel = fanService?.CurrentModeLabel ?? "Unknown",
            IsElevated = IsRunningAsAdministrator()
        };
    }

    private static void UpdateHardwareRecursive(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware)
            UpdateHardwareRecursive(sub);
    }

    private static (int chargePct, bool powerOnline, bool charging, bool discharging, double rateW, double voltageV, double? healthPct, int? cycleCount, double? tempC) ReadBatteryWmi()
    {
        int pct = 100;
        bool ac = true, chg = false, dis = false;
        double rateW = 0, voltV = 0;
        double? healthPct = null;
        int? cycles = null;
        double? tempC = null;

        try
        {
            using var wb = new ManagementObjectSearcher("SELECT EstimatedChargeRemaining FROM Win32_Battery");
            foreach (ManagementObject o in wb.Get())
            {
                pct = Convert.ToInt32(o["EstimatedChargeRemaining"] ?? 100);
                break;
            }
        }
        catch { }

        try
        {
            using var bs = new ManagementObjectSearcher(@"root\WMI", "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, Voltage, RemainingCapacity FROM BatteryStatus");
            foreach (ManagementObject o in bs.Get())
            {
                ac = Convert.ToBoolean(o["PowerOnline"] ?? true);
                chg = Convert.ToBoolean(o["Charging"] ?? false);
                dis = Convert.ToBoolean(o["Discharging"] ?? false);
                uint cr = Convert.ToUInt32(o["ChargeRate"] ?? 0);
                uint dr = Convert.ToUInt32(o["DischargeRate"] ?? 0);
                rateW = (chg ? cr : dr) / 1000.0;
                voltV = Convert.ToUInt32(o["Voltage"] ?? 0) / 1000.0;
                break;
            }
        }
        catch { }

        try
        {
            uint fullCap = 0, designCap = 0;
            using var fc = new ManagementObjectSearcher(@"root\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity");
            foreach (ManagementObject o in fc.Get()) { fullCap = Convert.ToUInt32(o["FullChargedCapacity"] ?? 0); break; }

            try
            {
                using var sd = new ManagementObjectSearcher(@"root\WMI", "SELECT DesignedCapacity FROM BatteryStaticData");
                foreach (ManagementObject o in sd.Get()) { designCap = Convert.ToUInt32(o["DesignedCapacity"] ?? 0); break; }
            }
            catch { }

            if (fullCap > 0 && designCap > 0)
                healthPct = Math.Min(100.0, (double)fullCap / designCap * 100.0);
        }
        catch { }

        try
        {
            using var cc = new ManagementObjectSearcher(@"root\WMI", "SELECT CycleCount FROM BatteryCycleCount");
            foreach (ManagementObject o in cc.Get()) { cycles = Convert.ToInt32(o["CycleCount"] ?? 0); break; }
        }
        catch { }

        try
        {
            using var bt = new ManagementObjectSearcher(@"root\WMI", "SELECT Temperature FROM BatteryTemperature");
            foreach (ManagementObject o in bt.Get())
            {
                uint raw = Convert.ToUInt32(o["Temperature"] ?? 0);
                if (raw > 2000) tempC = (raw - 2731.5) / 10.0;
                break;
            }
        }
        catch { }

        return (pct, ac, chg, dis, rateW, voltV, healthPct, cycles, tempC);
    }

    public void Dispose()
    {
        _nvml.Dispose();
        _cpuTotalCounter?.Dispose();
        _diskTimeCounter?.Dispose();
        if (_lhmOpened && _computer != null)
        {
            try { _computer.Close(); } catch { }
            _lhmOpened = false;
        }
    }
}
