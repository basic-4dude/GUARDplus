using System.IO;
using System.Windows;
using GUARD_plus.Models;
using GUARD_plus.Services;

namespace GUARD_plus;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains("--smoke", StringComparer.OrdinalIgnoreCase))
        {
            RunSmokeCheck();
            Shutdown(0);
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }

    private static void RunSmokeCheck()
    {
        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string tempDir = Path.GetTempPath();

        var ai = new FileSafetyAI();
        var s1 = ai.Classify(Path.Combine(tempDir, "WinGet", "test", "download.zip"), 150_000_000, DateTime.UtcNow.AddDays(-5), false, false, false);
        var s2 = ai.Classify(Path.Combine(winDir, "Installer", "f9dcd.msp"), 620_000_000, DateTime.UtcNow.AddDays(-60), false, false, true);
        var s3 = ai.Classify(Path.Combine(winDir, "Installer", "active.msi"), 25_000_000, DateTime.UtcNow.AddDays(-60), false, true, false);
        var s4 = ai.Classify(Path.Combine(winDir, "System32", "DriverStore", "FileRepository", "nv_dispwi.inf_amd64", "nvlddmkm.sys"), 42_000_000, DateTime.UtcNow.AddDays(-30), false, false, false);
        var s5 = ai.Classify(Path.Combine(sysRoot, "NVIDIA", "DisplayDriver", "566.14", "Win11_64", "setup.exe"), 18_000_000, DateTime.UtcNow.AddDays(-45), false, false, false);
        var s6 = ai.Classify(Path.Combine(winDir, "Prefetch", "CHROME.EXE-1234.pf"), 250_000, DateTime.UtcNow.AddDays(-10), false, false, false);

        var prevCtx = SynchronizationContext.Current;
        string guiInit;
        try
        {
            var w = new MainWindow();
            w.Close();
            if (Current != null) Current.MainWindow = null;
            guiInit = "OK";
        }
        catch (Exception ex)
        {
            guiInit = $"FAIL: {ex.InnerException?.Message ?? ex.Message}";
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }

        SynchronizationContext.SetSynchronizationContext(null);

        string trainReport;
        if (!ai.IsCustomModel && ai.CustomSampleCount == 0)
        {
            ai.AddFeedbackPath(Path.Combine(tempDir, "guard_custom_sample.tmp"), SafetyCategory.SafeToDelete);
            var res = ai.TrainModel();
            trainReport = $"Epochs={res.Epochs} Samples={res.TotalSamples} Custom={res.CustomSamples} Acc={res.ValidationAccuracy:P2} Time={res.ElapsedMs}ms";
            ai.ResetToBuiltIn();
        }
        else
        {
            var res = ai.TrainModel();
            trainReport = $"Retrained Existing Custom Model: Acc={res.ValidationAccuracy:P2} Custom={res.CustomSamples} Time={res.ElapsedMs}ms";
        }

        using var hw = new HardwareMonitorService();
        var specs = hw.GetStaticSpecs();
        var detail = hw.GetDetailedSpecs();
        var fan = new FanControlService();
        var snap = hw.Capture(fan);
        var (taskExists, taskEnabled) = fan.GetAutoAcTaskState();

        var cleaner = new UpdateCleanerService(ai);
        var found = cleaner.ScanSystemAsync(null, null, CancellationToken.None).GetAwaiter().GetResult();

        var appsSvc = new AppsManagerService();
        var apps = appsSvc.LoadAllAsync(CancellationToken.None).GetAwaiter().GetResult();
        appsSvc.PopulateSizesAsync(apps.Take(12).ToList(), null, CancellationToken.None).GetAwaiter().GetResult();

        string report =
            $"GUARD+ v1.1 Smoke Check @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n" +
            $"Elevated: {snap.IsElevated} | GUI Init: {guiInit} | {ai.ModelSummaryBadge}\r\n" +
            $"AI Self-Train Test: {trainReport}\r\n" +
            $"AI Sample Temp/WinGet:    {s1.safety} ({s1.confidencePct}%) - {s1.reason}\r\n" +
            $"AI Sample Orphan MSP:     {s2.safety} ({s2.confidencePct}%) - {s2.reason}\r\n" +
            $"AI Sample Active MSI:     {s3.safety} ({s3.confidencePct}%) - {s3.reason}\r\n" +
            $"AI Sample DriverStore:    {s4.safety} ({s4.confidencePct}%) - {s4.reason}\r\n" +
            $"AI Sample NVIDIA Extract: {s5.safety} ({s5.confidencePct}%) - {s5.reason}\r\n" +
            $"AI Sample Prefetch:       {s6.safety} ({s6.confidencePct}%) - {s6.reason}\r\n" +
            $"Compact Specs: {specs.MachineModel} | {specs.CpuName} | {specs.GpuCompactSummary} | {specs.RamSpec}\r\n" +
            $"Detailed Specs: BIOS={detail.BiosVersion} ({detail.BiosDate}) Board={detail.Motherboard} GPUs={detail.GpuAdapters.Count} DIMMs={detail.RamSticks.Count} Disks={detail.StorageDrives.Count} Volumes={detail.Volumes.Count} NICs={detail.NetworkAdapters.Count}\r\n" +
            $"CPU: {snap.CpuUsagePct:0.0}% Temp={snap.CpuTempC?.ToString("0.0") ?? "n/a"} C Clk={snap.CpuClockMhz?.ToString("0") ?? "n/a"} MHz\r\n" +
            $"GPU ({specs.PrimaryGpuShort}): {snap.GpuTempC?.ToString("0.0") ?? "n/a"} C Load={snap.GpuUsagePct?.ToString("0") ?? "n/a"}% VRAM={snap.GpuVramUsedMb?.ToString("0") ?? "n/a"}/{snap.GpuVramTotalMb?.ToString("0") ?? "n/a"} MB ({snap.GpuStateNote})\r\n" +
            $"RAM: {snap.RamInUseGb:0.0}/{snap.RamTotalGb:0.0} GB ({snap.RamUsagePct:0}%) Committed={snap.RamCommittedGb:0.0}/{snap.RamCommitLimitGb:0.0} GB\r\n" +
            $"Battery: {snap.BatteryChargePct}% AC={snap.IsAcOnline} Temp={snap.BatteryTempNote} Cycles={snap.BatteryCycleCount?.ToString() ?? "n/a"}\r\n" +
            $"Disk {snap.SystemDriveLabel} Free={snap.DiskFreeGb:0.0}/{snap.DiskTotalGb:0.0} GB Temp={snap.DiskTempC?.ToString("0.0") ?? "n/a"} C\r\n" +
            $"Fans (AWCC={snap.AwccAvailable} AdminReq={snap.AwccNeedsAdmin} Ids=0x{snap.Fan1Id:X2}/0x{snap.Fan2Id:X2}): CPU={snap.Fan1Rpm?.ToString() ?? "n/a"} RPM GPU={snap.Fan2Rpm?.ToString() ?? "n/a"} RPM AutoTaskExists={taskExists} Enabled={taskEnabled}\r\n" +
            $"Cleaner Scan: {found.Count} files | Safe={found.Count(x => x.Safety == SafetyCategory.SafeToDelete)} Caution={found.Count(x => x.Safety == SafetyCategory.CautionReview)} Protected={found.Count(x => x.Safety == SafetyCategory.ProtectedKeep)}\r\n" +
            $"Apps Manager: Total={apps.Count} | Win32={apps.Count(x => x.Category == AppCategory.InstalledWin32)} Store={apps.Count(x => x.Category == AppCategory.StoreUwp)} System={apps.Count(x => x.Category == AppCategory.SystemApp)} Default={apps.Count(x => x.Category == AppCategory.DefaultApp)} | Sample Size={CleanupCandidate.FormatBytes(apps.Sum(x => x.SizeBytes))}\r\n";

        string outPath = Path.Combine(tempDir, "GuardPlus_smoke.txt");
        File.WriteAllText(outPath, report);
    }
}
