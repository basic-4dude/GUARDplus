using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace GUARD_plus.Models;

public enum SafetyCategory
{
    SafeToDelete,
    CautionReview,
    ProtectedKeep
}

public sealed class CleanupCandidate : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _status = "Pending";
    private SafetyCategory _safety;
    private double _aiConfidencePct;
    private string _aiReason = "";
    private bool _isTaught;

    public required string FullPath { get; init; }
    public required string FileName { get; init; }
    public required string CategoryGroup { get; init; }
    public long SizeBytes { get; init; }
    public DateTime LastWriteTime { get; init; }
    public DateTime LastWriteTimeUtc { get; init; }
    public bool IsLocked { get; init; }
    public bool IsMsiReferenced { get; init; }
    public bool IsMsiOrphaned { get; init; }

    public SafetyCategory Safety
    {
        get => _safety;
        set
        {
            if (_safety != value)
            {
                _safety = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanSelect));
                OnPropertyChanged(nameof(SafetyBadge));
                OnPropertyChanged(nameof(SafetyColorHex));
                if (!CanSelect && _isSelected)
                {
                    _isSelected = false;
                    OnPropertyChanged(nameof(IsSelected));
                }
            }
        }
    }

    public double AiConfidencePct
    {
        get => _aiConfidencePct;
        set
        {
            if (Math.Abs(_aiConfidencePct - value) > 0.05)
            {
                _aiConfidencePct = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ConfidenceFormatted));
            }
        }
    }

    public required string AiReason
    {
        get => _aiReason;
        set
        {
            if (_aiReason != value)
            {
                _aiReason = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsTaught
    {
        get => _isTaught;
        set
        {
            if (_isTaught != value)
            {
                _isTaught = value;
                OnPropertyChanged();
            }
        }
    }

    public bool CanSelect => Safety != SafetyCategory.ProtectedKeep && !IsLocked;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!CanSelect && value) return;
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public string Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                OnPropertyChanged();
            }
        }
    }

    public string SizeFormatted => FormatBytes(SizeBytes);
    public string ConfidenceFormatted => $"{AiConfidencePct:0.0}%";
    public string SafetyBadge => Safety switch
    {
        SafetyCategory.SafeToDelete => "SAFE",
        SafetyCategory.CautionReview => "CAUTION",
        _ => "PROTECTED"
    };

    public string SafetyColorHex => Safety switch
    {
        SafetyCategory.SafeToDelete => "#22C55E",
        SafetyCategory.CautionReview => "#F59E0B",
        _ => "#EF4444"
    };

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.00} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.0} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):0.0} KB";
        return $"{bytes} B";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
