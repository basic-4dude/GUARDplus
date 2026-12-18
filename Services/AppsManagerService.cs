using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using GUARD_plus.Models;

namespace GUARD_plus.Services;

/// <summary>
/// Fast zero-spawn inventory of Installed Win32 desktop apps, Store/UWP packages,
/// Windows SystemApps, and Default App handlers with paths and async folder sizes.
/// </summary>
public sealed class AppsManagerService
{
    private sealed class AppxRegItem
    {
        public required string Name { get; init; }
        public required string DisplayName { get; init; }
        public required string PackageFamilyName { get; init; }
        public required string Version { get; init; }
        public required string InstallLocation { get; init; }
        public bool IsSystem { get; init; }
    }

    private readonly Dictionary<string, long> _sizeCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] FrameworkPrefixes =
    [
        "Microsoft.VCLibs.",
        "Microsoft.NET.Native.",
        "Microsoft.UI.Xaml.",
        "Microsoft.WindowsAppRuntime.",
        "Microsoft.Services.Store.Engagement",
        "Microsoft.Advertising.",
        "Microsoft.DirectX."
    ];

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, nint ppvReserved);

    public async Task<List<AppEntry>> LoadAllAsync(CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var entries = new List<AppEntry>();

            var win32 = LoadWin32InstalledApps();
            entries.AddRange(win32);

            var (appxList, byFamily) = LoadAppxPackagesFromRegistry();
            entries.AddRange(appxList);

            var defaults = LoadDefaultApps(byFamily);
            entries.AddRange(defaults);

            return entries
                .OrderBy(e => e.Category)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct).ConfigureAwait(false);
    }

    public async Task PopulateSizesAsync(
        IEnumerable<AppEntry> entries,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var needCalc = entries
            .Where(e => e.SizePending && !string.IsNullOrWhiteSpace(e.FolderToOpen))
            .ToList();

        int total = needCalc.Count;
        int done = 0;

        await Parallel.ForEachAsync(
            needCalc,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            (entry, token) =>
            {
                token.ThrowIfCancellationRequested();
                long bytes = CalculatePathSize(entry.FolderToOpen, token);
                if (bytes > 0)
                    entry.SizeBytes = bytes;
                entry.SizePending = false;
                int cur = Interlocked.Increment(ref done);
                if (cur % 12 == 0 || cur == total)
                    progress?.Report($"Calculating app sizes ({cur}/{total})...");
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
    }

    private List<AppEntry> LoadWin32InstalledApps()
    {
        var map = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);

        var roots = new (RegistryKey hive, string subKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        };

        foreach (var (hive, subKey) in roots)
        {
            try
            {
                using var root = hive.OpenSubKey(subKey);
                if (root == null) continue;
                foreach (var keyName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var sk = root.OpenSubKey(keyName);
                        if (sk == null) continue;

                        if (Convert.ToInt32(sk.GetValue("SystemComponent") ?? 0) == 1) continue;
                        if (sk.GetValue("ParentKeyName") != null) continue;

                        string? name = (sk.GetValue("DisplayName") as string)?.Trim();
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        string pub = (sk.GetValue("Publisher") as string)?.Trim() ?? "—";
                        string ver = (sk.GetValue("DisplayVersion") as string)?.Trim() ?? "—";
                        string installLoc = CleanPathValue(sk.GetValue("InstallLocation") as string);
                        string iconPath = ExtractExePath(sk.GetValue("DisplayIcon") as string);
                        string uninstallStr = (sk.GetValue("UninstallString") as string)?.Trim() ?? "";
                        string uninstallExe = ExtractExePath(uninstallStr);

                        long estBytes = 0;
                        object? estObj = sk.GetValue("EstimatedSize");
                        if (estObj != null)
                        {
                            try { estBytes = Convert.ToInt64(estObj) * 1024L; } catch { }
                        }

                        string resolvedFolder = ResolveDedicatedFolder(installLoc, iconPath, uninstallExe);
                        string displayPath = !string.IsNullOrWhiteSpace(resolvedFolder)
                            ? resolvedFolder
                            : (!string.IsNullOrWhiteSpace(iconPath) ? iconPath : (!string.IsNullOrWhiteSpace(uninstallExe) ? uninstallExe : "Registry / MSI only"));

                        bool canCalcFolder = IsSafeDedicatedAppFolder(resolvedFolder);
                        string dedupKey = $"{name}|{resolvedFolder}".ToLowerInvariant();
                        if (map.TryGetValue(dedupKey, out var existing) && existing.SizeBytes >= estBytes && !string.IsNullOrWhiteSpace(existing.FolderToOpen))
                            continue;

                        map[dedupKey] = new AppEntry
                        {
                            Name = name,
                            Category = AppCategory.InstalledWin32,
                            Publisher = pub,
                            Version = ver,
                            AssociationOrRole = "Desktop Program",
                            InstallPath = displayPath,
                            FolderToOpen = !string.IsNullOrWhiteSpace(resolvedFolder)
                                ? resolvedFolder
                                : SafeParentDir(iconPath, uninstallExe),
                            UninstallCommand = uninstallStr,
                            SizeBytes = estBytes,
                            SizePending = estBytes == 0 && canCalcFolder
                        };
                    }
                    catch { }
                }
            }
            catch { }
        }

        return map.Values.ToList();
    }

    private (List<AppEntry> entries, Dictionary<string, AppxRegItem> byFamily) LoadAppxPackagesFromRegistry()
    {
        var entries = new List<AppEntry>();
        var byFamily = new Dictionary<string, AppxRegItem>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var pkgRoot = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (pkgRoot == null) return (entries, byFamily);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var fullName in pkgRoot.GetSubKeyNames())
            {
                try
                {
                    if (FrameworkPrefixes.Any(p => fullName.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    using var sk = pkgRoot.OpenSubKey(fullName);
                    if (sk == null) continue;

                    string loc = (sk.GetValue("PackageRootFolder") as string)?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(loc)) continue;

                    string[] parts = fullName.Split('_');
                    string rawName = parts.Length >= 1 ? parts[0] : fullName;
                    string version = parts.Length >= 2 ? parts[1] : "—";
                    string pubId = parts.Length >= 5 ? parts[^1] : "";
                    string family = !string.IsNullOrEmpty(pubId) ? $"{rawName}_{pubId}" : rawName;

                    bool isSystem =
                        loc.Contains(@"\Windows\SystemApps", StringComparison.OrdinalIgnoreCase) ||
                        loc.Contains(@"\Windows\ImmersiveControlPanel", StringComparison.OrdinalIgnoreCase) ||
                        loc.Contains(@"\Windows\PrintDialog", StringComparison.OrdinalIgnoreCase) ||
                        loc.Contains(@"\Windows\MiracastView", StringComparison.OrdinalIgnoreCase);

                    string rawDisp = (sk.GetValue("DisplayName") as string)?.Trim() ?? "";
                    string disp = ResolveIndirectOrBeautify(rawDisp, rawName);

                    string publisher = loc.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase)
                        ? "Microsoft Windows"
                        : GuessVendorFromPackageName(rawName);

                    var item = new AppxRegItem
                    {
                        Name = rawName,
                        DisplayName = disp,
                        PackageFamilyName = family,
                        Version = version,
                        InstallLocation = loc,
                        IsSystem = isSystem
                    };
                    if (!byFamily.ContainsKey(family))
                        byFamily[family] = item;

                    if (!seen.Add($"{family}|{loc}")) continue;

                    bool existsDir = Directory.Exists(loc);
                    entries.Add(new AppEntry
                    {
                        Name = disp,
                        Category = isSystem ? AppCategory.SystemApp : AppCategory.StoreUwp,
                        Publisher = publisher,
                        Version = version,
                        AssociationOrRole = isSystem ? "Windows System Component" : "Microsoft Store / UWP App",
                        InstallPath = loc,
                        FolderToOpen = existsDir ? loc : "",
                        SizePending = existsDir
                    });
                }
                catch { }
            }
        }
        catch { }

        return (entries, byFamily);
    }

    private List<AppEntry> LoadDefaultApps(Dictionary<string, AppxRegItem> byFamily)
    {
        var results = new List<AppEntry>();

        var urlChecks = new (string scheme, string role)[]
        {
            ("https", "Default Web Browser (HTTPS)"),
            ("http", "Default Web Link Handler (HTTP)"),
            ("mailto", "Default Email Client (mailto:)"),
        };

        foreach (var (scheme, role) in urlChecks)
        {
            string? progId = ReadUserChoice($@"SOFTWARE\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\UserChoice");
            if (!string.IsNullOrWhiteSpace(progId))
                results.Add(ResolveProgIdEntry(progId, role, byFamily));
        }

        var extChecks = new (string ext, string role)[]
        {
            (".pdf", "Default PDF Reader (.pdf)"),
            (".html", "Default HTML Viewer (.html)"),
            (".jpg", "Default Image Viewer (.jpg)"),
            (".png", "Default Image Viewer (.png)"),
            (".mp4", "Default Video Player (.mp4)"),
            (".mp3", "Default Audio Player (.mp3)"),
            (".txt", "Default Text Editor (.txt)"),
            (".zip", "Default Archive Handler (.zip)"),
            (".json", "Default JSON Editor (.json)"),
            (".py", "Default Python Handler (.py)"),
        };

        foreach (var (ext, role) in extChecks)
        {
            string? progId = ReadUserChoice($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{ext}\UserChoice");
            if (!string.IsNullOrWhiteSpace(progId))
                results.Add(ResolveProgIdEntry(progId, role, byFamily));
        }

        return results;
    }

    private AppEntry ResolveProgIdEntry(
        string progId,
        string role,
        Dictionary<string, AppxRegItem> byFamily)
    {
        string appName = progId;
        string targetPath = progId;
        string folder = "";
        string publisher = "Windows / Default Handler";

        try
        {
            using var cmdKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            string? rawCmd = cmdKey?.GetValue(null) as string;
            string exePath = ExtractExePath(rawCmd);

            using var appKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\Application");
            string? appDisplay = appKey?.GetValue("ApplicationName") as string;
            string? aumid = appKey?.GetValue("AppUserModelID") as string;

            if (!string.IsNullOrWhiteSpace(appDisplay))
                appName = ResolveIndirectOrBeautify(appDisplay, progId);
            else if (progId.Contains("MSEdge", StringComparison.OrdinalIgnoreCase))
                appName = "Microsoft Edge";
            else if (progId.Equals("CompressedFolder", StringComparison.OrdinalIgnoreCase))
                appName = "Windows File Explorer (ZIP)";
            else if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                appName = FileVersionInfo.GetVersionInfo(exePath).ProductName is { Length: > 0 } pn
                    ? pn.Trim()
                    : Path.GetFileNameWithoutExtension(exePath);

            if (!string.IsNullOrWhiteSpace(aumid))
            {
                string family = aumid.Split('!')[0];
                if (byFamily.TryGetValue(family, out var appx))
                {
                    appName = appx.DisplayName;
                    publisher = GuessVendorFromPackageName(appx.Name);
                    if (!string.IsNullOrWhiteSpace(appx.InstallLocation))
                    {
                        targetPath = appx.InstallLocation;
                        if (Directory.Exists(appx.InstallLocation))
                            folder = appx.InstallLocation;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(folder) && !string.IsNullOrWhiteSpace(exePath))
            {
                targetPath = exePath;
                string parent = Path.GetDirectoryName(exePath) ?? "";
                if (Directory.Exists(parent))
                    folder = parent;
            }
        }
        catch { }

        bool calcWholeFolder = IsSafeDedicatedAppFolder(folder);
        long directFileSize = 0;
        if (!calcWholeFolder && File.Exists(targetPath))
        {
            try { directFileSize = new FileInfo(targetPath).Length; } catch { }
        }

        return new AppEntry
        {
            Name = appName,
            Category = AppCategory.DefaultApp,
            Publisher = publisher,
            Version = progId,
            AssociationOrRole = role,
            InstallPath = targetPath,
            FolderToOpen = folder,
            SizeBytes = directFileSize,
            SizePending = calcWholeFolder
        };
    }

    private long CalculatePathSize(string folder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        if (_sizeCache.TryGetValue(folder, out long cached)) return cached;

        long total = 0;
        int filesVisited = 0;
        var stack = new Stack<string>();
        stack.Push(folder);

        while (stack.Count > 0 && filesVisited < 15000)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            try
            {
                var di = new DirectoryInfo(dir);
                foreach (var fi in di.EnumerateFiles())
                {
                    total += fi.Length;
                    filesVisited++;
                    if (filesVisited >= 15000) break;
                }
                foreach (var sub in di.EnumerateDirectories())
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                        stack.Push(sub.FullName);
                }
            }
            catch { }
        }

        _sizeCache[folder] = total;
        return total;
    }

    private static string ResolveIndirectOrBeautify(string rawDisplay, string fallbackName)
    {
        if (string.IsNullOrWhiteSpace(rawDisplay))
            return BeautifyPackageName(fallbackName);

        if (rawDisplay.StartsWith("@{", StringComparison.Ordinal))
        {
            var sb = new StringBuilder(256);
            if (SHLoadIndirectString(rawDisplay, sb, sb.Capacity, 0) == 0 && sb.Length > 0)
                return sb.ToString().Trim();
            return BeautifyPackageName(fallbackName);
        }

        if (rawDisplay.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            return BeautifyPackageName(fallbackName);

        return rawDisplay;
    }

    private static string GuessVendorFromPackageName(string rawName)
    {
        if (rawName.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) ||
            rawName.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase) ||
            rawName.Length == 36)
            return "Microsoft Corporation";
        int dot = rawName.IndexOf('.');
        return dot > 1 ? rawName[..dot] : "Publisher";
    }

    public static void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    public static bool LaunchUninstall(string uninstallCmd, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(uninstallCmd))
        {
            error = "No uninstall command registered.";
            return false;
        }
        try
        {
            var (exe, args) = SplitCommandLine(uninstallCmd);
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string? ReadUserChoice(string subKey)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(subKey);
            return (k?.GetValue("ProgId") as string)?.Trim();
        }
        catch { return null; }
    }

    private static string CleanPathValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
    }

    private static string ExtractExePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
        if (expanded.StartsWith('"'))
        {
            int endQ = expanded.IndexOf('"', 1);
            if (endQ > 1) expanded = expanded[1..endQ];
        }
        else
        {
            int exeIdx = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0) expanded = expanded[..(exeIdx + 4)];
            else
            {
                int comma = expanded.IndexOf(',');
                if (comma > 0) expanded = expanded[..comma];
            }
        }
        return expanded.Trim();
    }

    private static string ResolveDedicatedFolder(string installLoc, string iconPath, string uninstallExe)
    {
        if (IsSafeDedicatedAppFolder(installLoc) && Directory.Exists(installLoc))
            return installLoc;

        foreach (var file in new[] { iconPath, uninstallExe })
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            string? dir = Path.GetDirectoryName(file);
            if (dir != null && IsSafeDedicatedAppFolder(dir) && Directory.Exists(dir))
                return dir;
        }
        return "";
    }

    private static string SafeParentDir(string iconPath, string uninstallExe)
    {
        foreach (var file in new[] { iconPath, uninstallExe })
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            string? dir = Path.GetDirectoryName(file);
            if (dir != null && Directory.Exists(dir)) return dir;
        }
        return "";
    }

    private static bool IsSafeDedicatedAppFolder(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        string n = dir.TrimEnd('\\').ToLowerInvariant();
        if (n.Length <= 3) return false;
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\').ToLowerInvariant();
        string sys = Environment.GetFolderPath(Environment.SpecialFolder.System).TrimEnd('\\').ToLowerInvariant();
        string sys86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86).TrimEnd('\\').ToLowerInvariant();
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\').ToLowerInvariant();
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\').ToLowerInvariant();
        string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\').ToLowerInvariant();
        string userRoot = (Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "").TrimEnd('\\').ToLowerInvariant();

        string[] blockedRoots =
        [
            win, sys, sys86, pf, pf86, pd, userRoot,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs").ToLowerInvariant(),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData).ToLowerInvariant()
        ];
        if (blockedRoots.Contains(n)) return false;
        return true;
    }

    private static (string exe, string args) SplitCommandLine(string cmd)
    {
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"'))
        {
            int endQ = cmd.IndexOf('"', 1);
            if (endQ > 1)
                return (cmd[1..endQ], cmd[(endQ + 1)..].Trim());
        }
        int exeIdx = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
            return (cmd[..(exeIdx + 4)], cmd[(exeIdx + 4)..].Trim());
        return ("cmd.exe", $"/c {cmd}");
    }

    private static string BeautifyPackageName(string name)
    {
        int dot = name.LastIndexOf('.');
        string tail = dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
        return tail;
    }
}
