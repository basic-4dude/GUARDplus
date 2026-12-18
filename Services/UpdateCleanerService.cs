using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using GUARD_plus.Models;
using VBFileIO = Microsoft.VisualBasic.FileIO;

namespace GUARD_plus.Services;

public sealed class UpdateCleanerService
{
    private readonly FileSafetyAI _ai;

    private static readonly string SystemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string ProgramDataDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static readonly string WindowsInstallerDir = Path.Combine(WindowsDir, "Installer");

    public UpdateCleanerService(FileSafetyAI ai)
    {
        _ai = ai;
    }

    public async Task<List<CleanupCandidate>> ScanSystemAsync(
        string? customFolder,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var results = new List<CleanupCandidate>();
            var activeMsiSet = BuildActiveInstallerPackages(progress);

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var scanTargets = new List<(string path, string group, bool topDirsOnly)>
            {
                (Path.GetTempPath(), "User Temp & WinGet Updates", false),
                (Path.Combine(localApp, "CrashDumps"), "App Crash Dumps", false),
                (Path.Combine(localApp, "SquirrelTemp"), "App Updater Temp (Squirrel)", false),
                (Path.Combine(localApp, "D3DSCache"), "Direct3D Shader Cache", false),
                (Path.Combine(localApp, "NVIDIA", "DXCache"), "NVIDIA DX Shader Cache", false),
                (Path.Combine(localApp, "NVIDIA", "GLCache"), "NVIDIA GL Shader Cache", false),
                (Path.Combine(localApp, "pip", "Cache"), "Python pip Package Cache", false),
                (Path.Combine(ProgramDataDir, "NVIDIA Corporation", "Downloader"), "NVIDIA Driver Downloader", false),
                (Path.Combine(SystemRoot, "NVIDIA"), "Extracted NVIDIA Driver Setup", false),
                (Path.Combine(SystemRoot, "AMD"), "Extracted AMD Driver Setup", false),
                (Path.Combine(SystemRoot, "Intel"), "Extracted Intel Driver Setup", false),
                (Path.Combine(SystemRoot, "Dell", "Drivers"), "Extracted Dell Driver Setup", false),
                (Path.Combine(WindowsDir, "Temp"), "Windows Temp", false),
                (Path.Combine(WindowsDir, "SoftwareDistribution", "Download"), "Windows Update Downloads", false),
                (Path.Combine(WindowsDir, "SoftwareDistribution", "DeliveryOptimization"), "Delivery Optimization Cache", false),
                (Path.Combine(WindowsDir, "Prefetch"), "Windows Prefetch Cache", true),
                (Path.Combine(WindowsDir, "Logs", "CBS"), "Windows CBS Update Logs", false),
                (Path.Combine(WindowsDir, "Minidump"), "Kernel Crash Minidumps", false),
                (Path.Combine(SystemRoot, "Windows.old"), "Previous Windows Upgrade Backup", false),
                (Path.Combine(SystemRoot, "$Windows.~BT"), "Windows Upgrade Temp ($Windows.~BT)", false),
                (Path.Combine(WindowsInstallerDir, "$PatchCache$"), "Windows Installer $PatchCache$", false),
                (WindowsInstallerDir, "Windows Installer (.msp/.msi)", true),
                (Path.Combine(ProgramDataDir, "Package Cache"), "App Repair Package Cache", true),
            };

            if (!string.IsNullOrWhiteSpace(customFolder) && Directory.Exists(customFolder))
                scanTargets.Insert(0, (customFolder, "Custom Folder Scan", false));

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (dir, group, topOnly) in scanTargets)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir)) continue;

                progress?.Report($"Scanning {group}...");
                IEnumerable<FileInfo> files = EnumerateFilesSafe(dir, topOnly ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories);

                foreach (var fi in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!seenPaths.Add(fi.FullName)) continue;

                    bool inWinInst = dir.Equals(WindowsInstallerDir, StringComparison.OrdinalIgnoreCase);
                    if (inWinInst && !fi.Extension.Equals(".msp", StringComparison.OrdinalIgnoreCase) &&
                        !fi.Extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool isRef = inWinInst && activeMsiSet.Contains(fi.FullName);
                    bool isOrph = inWinInst && !isRef;
                    bool isRecent = (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalHours < 12;
                    bool locked = isRecent && IsFileLocked(fi.FullName);

                    var (safety, conf, reason, isTaught) = _ai.ClassifyDetailed(
                        fi.FullName,
                        fi.Length,
                        fi.LastWriteTimeUtc,
                        locked,
                        isRef,
                        isOrph);

                    if (!isTaught && fi.Length == 0 && (fi.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || fi.Name == ".ses"))
                    {
                        if ((DateTime.UtcNow - fi.LastWriteTimeUtc).TotalHours < 6)
                        {
                            safety = SafetyCategory.ProtectedKeep;
                            reason = "Recent zero-byte session marker";
                        }
                    }

                    results.Add(new CleanupCandidate
                    {
                        FullPath = fi.FullName,
                        FileName = fi.Name,
                        CategoryGroup = group,
                        SizeBytes = fi.Length,
                        LastWriteTime = fi.LastWriteTime,
                        LastWriteTimeUtc = fi.LastWriteTimeUtc,
                        IsLocked = locked,
                        IsMsiReferenced = isRef,
                        IsMsiOrphaned = isOrph,
                        Safety = safety,
                        AiConfidencePct = conf,
                        AiReason = reason,
                        IsTaught = isTaught,
                        IsSelected = safety == SafetyCategory.SafeToDelete && !locked
                    });
                }
            }

            return results
                .OrderBy(r => r.Safety)
                .ThenByDescending(r => r.SizeBytes)
                .ToList();
        }, ct).ConfigureAwait(false);
    }

    public async Task<(int deleted, int skipped, long freedBytes)> DeleteSelectedAsync(
        IEnumerable<CleanupCandidate> candidates,
        bool sendToRecycleBin,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            int deleted = 0, skipped = 0;
            long freed = 0;

            var list = candidates.Where(c => c.IsSelected && c.CanSelect).ToList();
            bool touchesWu = list.Any(c =>
                c.FullPath.Contains(@"\SoftwareDistribution\", StringComparison.OrdinalIgnoreCase) ||
                c.FullPath.Contains(@"\DeliveryOptimization\", StringComparison.OrdinalIgnoreCase));
            bool stoppedWu = false;

            if (touchesWu)
            {
                progress?.Report("Pausing Windows Update service briefly to unlock update caches...");
                stoppedWu = ControlService("wuauserv", start: false);
            }

            string winPrefix = WindowsDir.TrimEnd('\\') + @"\";
            try
            {
                foreach (var item in list)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"Removing {item.FileName}...");

                    try
                    {
                        if (!File.Exists(item.FullPath))
                        {
                            item.Status = "Already gone";
                            continue;
                        }

                        bool usedRecycle = false;
                        if (sendToRecycleBin && !item.FullPath.StartsWith(winPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                VBFileIO.FileSystem.DeleteFile(
                                    item.FullPath,
                                    VBFileIO.UIOption.OnlyErrorDialogs,
                                    VBFileIO.RecycleOption.SendToRecycleBin);
                                usedRecycle = true;
                            }
                            catch { usedRecycle = false; }
                        }

                        if (!usedRecycle)
                        {
                            File.SetAttributes(item.FullPath, FileAttributes.Normal);
                            File.Delete(item.FullPath);
                        }

                        deleted++;
                        freed += item.SizeBytes;
                        item.Status = usedRecycle ? "Recycled" : "Deleted";
                        item.IsSelected = false;
                    }
                    catch
                    {
                        skipped++;
                        item.Status = "In use / Skipped";
                    }
                }

                PruneEmptySubfolders(Path.GetTempPath());
                PruneEmptySubfolders(Path.Combine(WindowsDir, "SoftwareDistribution", "Download"));
                PruneEmptySubfolders(Path.Combine(WindowsDir, "SoftwareDistribution", "DeliveryOptimization"));
                PruneEmptySubfolders(Path.Combine(SystemRoot, "NVIDIA"));
                PruneEmptySubfolders(Path.Combine(SystemRoot, "AMD"));
                PruneEmptySubfolders(Path.Combine(SystemRoot, "Intel"));
            }
            finally
            {
                if (stoppedWu)
                {
                    progress?.Report("Resuming Windows Update service...");
                    ControlService("wuauserv", start: true);
                }
            }
            return (deleted, skipped, freed);
        }, ct).ConfigureAwait(false);
    }

    private static bool ControlService(string serviceName, bool start)
    {
        try
        {
            var psi = new ProcessStartInfo("net.exe", $"{(start ? "start" : "stop")} {serviceName}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    public async Task<(int exitCode, string output)> RunDismComponentCleanupAsync(CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var psi = new ProcessStartInfo("dism.exe", "/Online /Cleanup-Image /StartComponentCleanup")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "Could not launch dism.exe");
            using var reg = ct.Register(() => { try { p.Kill(); } catch { } });
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, (stdout + "\n" + stderr).Trim());
        }, ct).ConfigureAwait(false);
    }

    private static HashSet<string> BuildActiveInstallerPackages(IProgress<string>? progress)
    {
        progress?.Report("Verifying Windows Installer database...");
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var userData = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData");
            if (userData != null)
            {
                foreach (var sidName in userData.GetSubKeyNames())
                {
                    using var prodRoot = userData.OpenSubKey($@"{sidName}\Products");
                    if (prodRoot != null)
                    {
                        foreach (var prodCode in prodRoot.GetSubKeyNames())
                        {
                            using var props = prodRoot.OpenSubKey($@"{prodCode}\InstallProperties");
                            string? lp = props?.GetValue("LocalPackage") as string;
                            if (!string.IsNullOrEmpty(lp)) used.Add(lp);
                        }
                    }

                    using var patchRoot = userData.OpenSubKey($@"{sidName}\Patches");
                    if (patchRoot != null)
                    {
                        foreach (var patchCode in patchRoot.GetSubKeyNames())
                        {
                            using var props = patchRoot.OpenSubKey(patchCode);
                            string? lp = props?.GetValue("LocalPackage") as string;
                            if (!string.IsNullOrEmpty(lp)) used.Add(lp);
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            var msiType = Type.GetTypeFromProgID("WindowsInstaller.Installer");
            if (msiType != null)
            {
                dynamic? installer = Activator.CreateInstance(msiType);
                if (installer != null)
                {
                    try
                    {
                        dynamic products = installer.Products;
                        foreach (string prodCode in products)
                        {
                            try
                            {
                                string? pkg = installer.ProductInfo(prodCode, "LocalPackage") as string;
                                if (!string.IsNullOrEmpty(pkg)) used.Add(pkg);

                                dynamic patches = installer.PatchesEx(prodCode, "", 7, 1);
                                foreach (dynamic patch in patches)
                                {
                                    try
                                    {
                                        string? ppkg = patch.PatchProperty("LocalPackage") as string;
                                        if (!string.IsNullOrEmpty(ppkg)) used.Add(ppkg);
                                    }
                                    catch { }
                                }
                            }
                            catch { }
                        }
                    }
                    finally
                    {
                        if (Marshal.IsComObject(installer)) Marshal.ReleaseComObject(installer);
                    }
                }
            }
        }
        catch { }

        return used;
    }

    private static IEnumerable<FileInfo> EnumerateFilesSafe(string rootDir, SearchOption option)
    {
        var dirs = new Stack<string>();
        dirs.Push(rootDir);

        while (dirs.Count > 0)
        {
            string current = dirs.Pop();
            FileInfo[] files = [];
            try
            {
                files = new DirectoryInfo(current).GetFiles();
            }
            catch { }

            foreach (var f in files)
                yield return f;

            if (option == SearchOption.TopDirectoryOnly) continue;

            try
            {
                foreach (var sub in Directory.GetDirectories(current))
                    dirs.Push(sub);
            }
            catch { }
        }
    }

    private static bool IsFileLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void PruneEmptySubfolders(string root)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var dir in Directory.GetDirectories(root, "*", SearchOption.AllDirectories)
                .OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, false);
                }
                catch { }
            }
        }
        catch { }
    }
}
