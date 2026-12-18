using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace GUARD_plus.Models;

public enum AppCategory
{
    InstalledWin32,
    StoreUwp,
    SystemApp,
    DefaultApp
}

public sealed class AppEntry : INotifyPropertyChanged
{
    private long _sizeBytes;
    private bool _sizePending;

    public required string Name { get; init; }
    public required AppCategory Category { get; init; }
    public required string Publisher { get; init; }
    public required string Version { get; init; }
    public required string AssociationOrRole { get; init; }
    public required string InstallPath { get; init; }
    public required string FolderToOpen { get; init; }
    public string UninstallCommand { get; init; } = "";

    public long SizeBytes
    {
        get => _sizeBytes;
        set
        {
            if (_sizeBytes != value)
            {
                _sizeBytes = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SizeFormatted));
            }
        }
    }

    public bool SizePending
    {
        get => _sizePending;
        set
        {
            if (_sizePending != value)
            {
                _sizePending = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SizeFormatted));
            }
        }
    }

    public string CategoryBadge => Category switch
    {
        AppCategory.InstalledWin32 => "INSTALLED",
        AppCategory.StoreUwp => "STORE APP",
        AppCategory.SystemApp => "SYSTEM APP",
        AppCategory.DefaultApp => "DEFAULT",
        _ => "APP"
    };

    public string CategoryColorHex => Category switch
    {
        AppCategory.InstalledWin32 => "#38BDF8",
        AppCategory.StoreUwp => "#818CF8",
        AppCategory.SystemApp => "#F59E0B",
        AppCategory.DefaultApp => "#22C55E",
        _ => "#94A3B8"
    };

    public bool CanUninstall => Category == AppCategory.InstalledWin32 && !string.IsNullOrWhiteSpace(UninstallCommand);
    public bool CanOpenFolder => !string.IsNullOrWhiteSpace(FolderToOpen);

    public string SizeFormatted => SizePending
        ? "Calculating..."
        : SizeBytes > 0
            ? CleanupCandidate.FormatBytes(SizeBytes)
            : "—";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
