namespace GUARD_plus.Models;

public sealed class StaticSpecs
{
    public string MachineModel { get; init; } = "Dell G15 Series";
    public string CpuName { get; init; } = "Detecting...";
    public string GpuName { get; init; } = "Detecting...";
    public string PrimaryGpuShort { get; init; } = "GPU";
    public string GpuCompactSummary { get; init; } = "Detecting...";
    public string RamSpec { get; init; } = "Detecting...";
    public string DiskName { get; init; } = "Detecting...";
    public string SystemDriveLabel { get; init; } = "C:";
}

public sealed record GpuAdapterInfo(
    string Name,
    string VramText,
    string DriverVersion,
    string DriverDate,
    string Status)
{
    public string StatusColorHex => Status.Equals("OK", StringComparison.OrdinalIgnoreCase) ? "#22C55E" : "#F59E0B";
    public string MetaLine => $"Driver {DriverVersion}  •  {DriverDate}";
}

public sealed record RamStickInfo(
    string SlotLabel,
    string Manufacturer,
    string PartNumber,
    string CapacityText,
    string SpeedText,
    string FormFactor)
{
    public string HardwareTitle => $"{Manufacturer} {PartNumber}".Trim();
    public string DetailPill => $"{CapacityText} {FormFactor} • {SpeedText}";
}

public sealed record StorageDriveInfo(
    string Model,
    string InterfaceType,
    string SizeText,
    int Partitions,
    string Status)
{
    public string MetaLine => $"{InterfaceType}  •  {Partitions} partitions  •  {Status}";
}

public sealed record VolumeInfo(
    string DriveLetter,
    string Label,
    string FileSystem,
    string TotalText,
    string FreeText,
    double UsedPct)
{
    public string HeaderLine => $"{DriveLetter} ({Label})";
    public string SpaceDetail => $"{FreeText} / {TotalText} • {FileSystem} ({UsedPct:0.#}% used)";
    public string BarColorHex => UsedPct >= 85 ? "#EF4444" : UsedPct >= 70 ? "#F59E0B" : "#38BDF8";
}

public sealed record NetworkAdapterInfo(
    string Name,
    string Status,
    string SpeedText,
    string MacAddress)
{
    public string StatusColorHex => Status.Equals("Connected", StringComparison.OrdinalIgnoreCase) ? "#22C55E" : "#687385";
    public string MetaLine => $"Speed: {SpeedText}  •  MAC: {MacAddress}";
}

public sealed class FullPcSpecs
{
    public string MachineModel { get; init; } = "";
    public string SystemSku { get; init; } = "";
    public string Motherboard { get; init; } = "";
    public string BiosVersion { get; init; } = "";
    public string BiosDate { get; init; } = "";
    public string OsCaption { get; init; } = "";
    public string OsVersion { get; init; } = "";
    public string OsBuild { get; init; } = "";
    public string OsArchitecture { get; init; } = "";
    public string UptimeText { get; init; } = "";

    public string CpuName { get; init; } = "";
    public int CpuCores { get; init; }
    public int CpuThreads { get; init; }
    public uint CpuMaxClockMhz { get; init; }
    public string CpuSocket { get; init; } = "";
    public string CpuCacheText { get; init; } = "";

    public string RamSummary { get; init; } = "";
    public List<RamStickInfo> RamSticks { get; init; } = [];
    public List<GpuAdapterInfo> GpuAdapters { get; init; } = [];
    public List<StorageDriveInfo> StorageDrives { get; init; } = [];
    public List<VolumeInfo> Volumes { get; init; } = [];
    public List<NetworkAdapterInfo> NetworkAdapters { get; init; } = [];

    public string BatteryName { get; init; } = "";
    public string BatteryDesignCapacity { get; init; } = "";
    public string BatteryFullChargeCapacity { get; init; } = "";
    public double BatteryHealthPct { get; init; }
}

public sealed class HardwareSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    // CPU
    public double CpuUsagePct { get; init; }
    public double? CpuTempC { get; init; }
    public double? CpuClockMhz { get; init; }
    public double? CpuPowerW { get; init; }

    // GPU
    public double? GpuTempC { get; init; }
    public double? GpuUsagePct { get; init; }
    public double? GpuVramUsedMb { get; init; }
    public double? GpuVramTotalMb { get; init; }
    public double? GpuClockMhz { get; init; }
    public double? GpuPowerW { get; init; }
    public string GpuStateNote { get; init; } = "";

    // Memory
    public double RamInUseGb { get; init; }
    public double RamAvailableGb { get; init; }
    public double RamTotalGb { get; init; }
    public double RamUsagePct { get; init; }
    public double RamCommittedGb { get; init; }
    public double RamCommitLimitGb { get; init; }
    public double PagedPoolMb { get; init; }
    public double NonPagedPoolMb { get; init; }

    // System Storage
    public string SystemDriveLabel { get; init; } = "C:";
    public double DiskFreeGb { get; init; }
    public double DiskTotalGb { get; init; }
    public double? DiskTempC { get; init; }
    public double DiskActivePct { get; init; }

    // Battery
    public int BatteryChargePct { get; init; }
    public bool IsAcOnline { get; init; }
    public bool IsCharging { get; init; }
    public bool IsDischarging { get; init; }
    public double BatteryRateW { get; init; }
    public double BatteryVoltageV { get; init; }
    public double? BatteryHealthPct { get; init; }
    public int? BatteryCycleCount { get; init; }
    public double? BatteryTempC { get; init; }
    public string BatteryTempNote { get; init; } = "Not exposed by EC";

    // Fans (Dell G15 AWCC)
    public bool AwccAvailable { get; init; }
    public bool AwccNeedsAdmin { get; init; }
    public uint Fan1Id { get; init; } = 0x32;
    public uint Fan2Id { get; init; } = 0x33;
    public int? Fan1Rpm { get; init; }
    public int Fan1ScaleRpm { get; init; } = 5600;
    public int? Fan2Rpm { get; init; }
    public int Fan2ScaleRpm { get; init; } = 5300;
    public string ThermalModeLabel { get; init; } = "Balanced / Auto";
    public bool IsElevated { get; init; }
}
