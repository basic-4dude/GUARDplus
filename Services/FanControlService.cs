using System.Diagnostics;
using System.IO;
using System.Management;

namespace GUARD_plus.Services;

public enum FanProfileMode
{
    BalancedAuto,
    CustomSpeed,
    GModeMax
}

/// <summary>
/// Generalised Dell G15 Series (Intel &amp; AMD) AWCCWmiMethodFunction thermal controller.
/// Probes AWCC availability, active fan sensor IDs, Balanced thermal profile codes (0x9701 / 0xA001),
/// G-Mode max boost (0xAB01), manual offsets, and dynamic ProgramData AC-power task automation.
/// </summary>
public sealed class FanControlService
{
    private const uint ModeCustom = 0x0001;
    private const uint ModeBalancedAmd = 0x9701;   // Common on AMD Dell G15 (e.g. 5515/5525)
    private const uint ModeBalancedIntel = 0xA001; // Common on Intel Dell G15 (e.g. 5510/5511/5520/5530)
    private const uint ModeGMode = 0xAB01;         // Standard Dell G-Mode 100% fan boost

    public const string AutoTaskName = "GuardPlusDellFanAuto";

    private static readonly string AutoScriptDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "GUARD_plus");

    private static readonly string AutoScriptPath = Path.Combine(AutoScriptDir, "AutoFanPowerMode.ps1");

    private readonly Lock _probeLock = new();
    private bool _probed;
    private bool _awccAvailable;
    private bool _awccNeedsAdmin;
    private uint _cpuFanId = 0x32;
    private uint _gpuFanId = 0x33;
    private int _fan1PeakRpm = 5600;
    private int _fan2PeakRpm = 5300;
    private uint _resolvedBalancedCode = ModeBalancedAmd;

    public string CurrentModeLabel { get; private set; } = "Balanced / Auto";
    public FanProfileMode CurrentMode { get; private set; } = FanProfileMode.BalancedAuto;

    public bool IsAwccAvailable
    {
        get
        {
            EnsureProbed();
            return _awccAvailable;
        }
    }

    public bool AwccNeedsAdmin
    {
        get
        {
            EnsureProbed();
            return _awccNeedsAdmin;
        }
    }

    public uint CpuFanId { get { EnsureProbed(); return _cpuFanId; } }
    public uint GpuFanId { get { EnsureProbed(); return _gpuFanId; } }
    public int Fan1ScaleRpm { get { EnsureProbed(); return _fan1PeakRpm; } }
    public int Fan2ScaleRpm { get { EnsureProbed(); return _fan2PeakRpm; } }

    private void EnsureProbed()
    {
        if (_probed) return;
        lock (_probeLock)
        {
            if (_probed) return;

            bool hasAwcc = false;
            bool needsAdmin = false;
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AWCCWmiMethodFunction");
                foreach (ManagementObject _ in searcher.Get())
                {
                    hasAwcc = true;
                    break;
                }
            }
            catch (ManagementException mex) when (mex.ErrorCode == ManagementStatus.AccessDenied)
            {
                hasAwcc = true;
                needsAdmin = true;
            }
            catch { }

            _awccAvailable = hasAwcc;
            _awccNeedsAdmin = needsAdmin;
            if (hasAwcc && !needsAdmin)
            {
                _cpuFanId = ProbeFanId([0x32u, 0x31u], excludeId: null) ?? 0x32u;
                _gpuFanId = ProbeFanId([0x33u, 0x34u], excludeId: _cpuFanId) ?? 0x33u;
            }
            else if (needsAdmin)
            {
                CurrentModeLabel = "Admin Required";
            }
            else
            {
                CurrentModeLabel = "AWCC Unavailable";
            }

            _probed = true;
        }
    }

    private static uint? ProbeFanId(uint[] candidates, uint? excludeId)
    {
        foreach (uint id in candidates)
        {
            if (excludeId.HasValue && id == excludeId.Value) continue;
            uint? res = InvokeAwcc("Thermal_Information", (id << 8) | 0x05);
            if (res.HasValue && res.Value < 20000)
                return id;
        }
        return null;
    }

    public (int? cpuRpm, int? gpuRpm) ReadFanRpms()
    {
        EnsureProbed();
        if (!_awccAvailable || _awccNeedsAdmin) return (null, null);

        uint? cpu = InvokeAwcc("Thermal_Information", (_cpuFanId << 8) | 0x05);
        uint? gpu = InvokeAwcc("Thermal_Information", (_gpuFanId << 8) | 0x05);
        int? c = cpu is > 0 and < 20000 ? (int)cpu.Value : (cpu == 0 ? 0 : null);
        int? g = gpu is > 0 and < 20000 ? (int)gpu.Value : (gpu == 0 ? 0 : null);

        if (c.HasValue && c.Value > _fan1PeakRpm) _fan1PeakRpm = c.Value;
        if (g.HasValue && g.Value > _fan2PeakRpm) _fan2PeakRpm = g.Value;
        return (c, g);
    }

    public (double? cpuTemp, double? gpuTemp) ReadFallbackTemps()
    {
        EnsureProbed();
        if (!_awccAvailable || _awccNeedsAdmin) return (null, null);

        uint? s1 = InvokeAwcc("Thermal_Information", 0x0104);
        uint? s6 = InvokeAwcc("Thermal_Information", 0x0604);
        double? c = s1 is > 5 and < 125 ? s1.Value : null;
        double? g = s6 is > 5 and < 125 ? s6.Value : null;
        return (c, g);
    }

    public (bool ok, string message) SetBalancedAuto()
    {
        EnsureProbed();
        if (!_awccAvailable)
            return (false, "Dell AWCC WMI not found. Install Dell AWCC / OC Controls on a supported Dell G15 laptop.");

        uint primary = _resolvedBalancedCode;
        uint secondary = primary == ModeBalancedAmd ? ModeBalancedIntel : ModeBalancedAmd;

        uint? res = InvokeAwcc("Thermal_Control", primary);
        uint usedCode = primary;

        if (res != 0)
        {
            uint? fallbackRes = InvokeAwcc("Thermal_Control", secondary);
            if (fallbackRes == 0)
            {
                res = fallbackRes;
                usedCode = secondary;
                _resolvedBalancedCode = secondary;
            }
            else if (!res.HasValue)
            {
                res = fallbackRes;
            }
        }

        if (res == 0)
        {
            CurrentMode = FanProfileMode.BalancedAuto;
            CurrentModeLabel = $"Balanced / Auto (0x{usedCode:X4})";
            return (true, $"Fans set to Balanced / BIOS Auto mode (0x{usedCode:X4}).");
        }
        return (false, $"AWCC Thermal_Control balanced failed (argr={FormatResult(res)}). Run as Administrator.");
    }

    public (bool ok, string message) SetGModeMax()
    {
        EnsureProbed();
        if (!_awccAvailable)
            return (false, "Dell AWCC WMI not found. Install Dell AWCC / OC Controls on a supported Dell G15 laptop.");

        uint? res = InvokeAwcc("Thermal_Control", ModeGMode);
        if (res == 0)
        {
            CurrentMode = FanProfileMode.GModeMax;
            CurrentModeLabel = "G-Mode Full Speed (0xAB01)";
            return (true, "Fans set to G-Mode 100% Full Speed.");
        }
        return (false, $"AWCC Thermal_Control(0xAB01) failed (argr={FormatResult(res)}). Run as Administrator.");
    }

    public (bool ok, string message) SetCustomFanSpeed(int cpuPct, int gpuPct)
    {
        EnsureProbed();
        if (!_awccAvailable)
            return (false, "Dell AWCC WMI not found. Fan targets require a Dell G15 laptop with AWCC.");

        cpuPct = Math.Clamp(cpuPct, 0, 100);
        gpuPct = Math.Clamp(gpuPct, 0, 100);

        if (cpuPct == 0 && gpuPct == 0)
        {
            var off = SetBalancedAuto();
            return (off.ok, off.ok ? "Fans set to 0% boost (Balanced Auto)." : off.message);
        }

        uint? modeRes = InvokeAwcc("Thermal_Control", ModeCustom);
        if (modeRes == null)
            return (false, "AWCC WMI unavailable (requires Administrator).");

        uint argCpu = ((uint)cpuPct << 16) | (_cpuFanId << 8) | 0x02;
        uint argGpu = ((uint)gpuPct << 16) | (_gpuFanId << 8) | 0x02;

        uint? rCpu = InvokeAwcc("Thermal_Control", argCpu);
        uint? rGpu = InvokeAwcc("Thermal_Control", argGpu);

        if (rCpu == 0 || rGpu == 0)
        {
            CurrentMode = FanProfileMode.CustomSpeed;
            CurrentModeLabel = $"Custom ({cpuPct}% / {gpuPct}%)";
            return (true, $"Applied custom fan speed: CPU {cpuPct}%, GPU {gpuPct}%.");
        }

        if (cpuPct >= 95 && gpuPct >= 95)
            return SetGModeMax();

        return (false, $"Custom offset rejected by EC (mode={FormatResult(modeRes)}, cpu={FormatResult(rCpu)}, gpu={FormatResult(rGpu)}). Use Balanced or G-Mode Max.");
    }

    public (bool exists, bool enabled) GetAutoAcTaskState()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{AutoTaskName}\" /FO LIST")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, false);
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            if (p.ExitCode != 0) return (false, false);
            bool disabled = output.Contains("Disabled", StringComparison.OrdinalIgnoreCase);
            return (true, !disabled);
        }
        catch { return (false, false); }
    }

    public (bool ok, string message) SetAutoAcTaskEnabled(bool enable)
    {
        EnsureProbed();
        if (!_awccAvailable && enable)
            return (false, "Dell AWCC WMI unavailable — cannot register AC fan rule on this device.");

        try
        {
            var (exists, _) = GetAutoAcTaskState();
            if (!exists && enable)
            {
                EnsureAutoScriptAndTask();
                return (true, "Created & enabled Auto Full-Fan on AC Power task.");
            }
            if (!exists)
                return (true, "Auto Full-Fan on AC task is not registered.");

            string flag = enable ? "/ENABLE" : "/DISABLE";
            var psi = new ProcessStartInfo("schtasks.exe", $"/Change /TN \"{AutoTaskName}\" {flag}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, "Failed to invoke schtasks.exe");
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit(4000);
            if (p.ExitCode == 0)
                return (true, enable ? "Auto Full-Fan on AC Power ENABLED." : "Auto Full-Fan on AC Power DISABLED.");
            return (false, $"schtasks failed: {err.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static void EnsureAutoScriptAndTask()
    {
        Directory.CreateDirectory(AutoScriptDir);
        string psBody =
            "Start-Sleep -Milliseconds 500\r\n" +
            "$b = Get-CimInstance -Namespace root\\WMI -ClassName BatteryStatus -ErrorAction SilentlyContinue | Select-Object -First 1\r\n" +
            "$awcc = Get-CimInstance -Namespace root\\WMI -ClassName AWCCWmiMethodFunction -ErrorAction SilentlyContinue | Select-Object -First 1\r\n" +
            "if ($awcc) {\r\n" +
            "    if ($b -and $b.PowerOnline) {\r\n" +
            "        $awcc | Invoke-CimMethod -MethodName Thermal_Control -Arguments @{ arg2 = [uint32]0xAB01 } | Out-Null\r\n" +
            "    } else {\r\n" +
            "        $r = $awcc | Invoke-CimMethod -MethodName Thermal_Control -Arguments @{ arg2 = [uint32]0x9701 }\r\n" +
            "        if ($r.argr -ne 0) {\r\n" +
            "            $awcc | Invoke-CimMethod -MethodName Thermal_Control -Arguments @{ arg2 = [uint32]0xA001 } | Out-Null\r\n" +
            "        }\r\n" +
            "    }\r\n" +
            "}\r\n";
        File.WriteAllText(AutoScriptPath, psBody);

        string xmlPath = Path.Combine(Path.GetTempPath(), "GuardPlus_DellFanTask.xml");
        string xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers>
    <BootTrigger><Enabled>true</Enabled><Delay>PT20S</Delay></BootTrigger>
    <LogonTrigger><Enabled>true</Enabled><Delay>PT20S</Delay></LogonTrigger>
    <EventTrigger>
      <Enabled>true</Enabled>
      <Subscription>&lt;QueryList&gt;&lt;Query Id="0" Path="System"&gt;&lt;Select Path="System"&gt;*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=105 or EventID=507)]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription>
    </EventTrigger>
    <EventTrigger>
      <Enabled>true</Enabled>
      <Subscription>&lt;QueryList&gt;&lt;Query Id="0" Path="System"&gt;&lt;Select Path="System"&gt;*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription>
    </EventTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>StopExisting</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT1M</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>powershell.exe</Command>
      <Arguments>-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "{AutoScriptPath}"</Arguments>
    </Exec>
  </Actions>
</Task>
""";
        File.WriteAllText(xmlPath, xml, System.Text.Encoding.Unicode);
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Create /TN \"{AutoTaskName}\" /XML \"{xmlPath}\" /F")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { }
        }
    }

    private static uint? InvokeAwcc(string methodName, uint arg2)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AWCCWmiMethodFunction");
            foreach (ManagementObject obj in searcher.Get())
            {
                using var inParams = obj.GetMethodParameters(methodName);
                inParams["arg2"] = arg2;
                using var outParams = obj.InvokeMethod(methodName, inParams, null);
                if (outParams?["argr"] != null)
                    return Convert.ToUInt32(outParams["argr"]);
            }
        }
        catch { }
        return null;
    }

    private static string FormatResult(uint? code) => code.HasValue ? $"0x{code.Value:X}" : "null";
}
