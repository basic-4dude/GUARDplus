using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using GUARD_plus.Models;
using GUARD_plus.Services;

namespace GUARD_plus;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    private static readonly Geometry MaximizeIconGeo = FreezeGeo("M1,1 H11 V11 H1 Z");
    private static readonly Geometry RestoreIconGeo = FreezeGeo("M2,4 H9 V11 H2 Z M4,4 V2 H11 V9 H9");

    private static Geometry FreezeGeo(string pathData) { var g = Geometry.Parse(pathData); g.Freeze(); return g; }

    private readonly HardwareMonitorService _hw = new();
    private readonly FanControlService _fans = new();
    private readonly FileSafetyAI _ai = new();
    private readonly UpdateCleanerService _cleaner;
    private readonly AppsManagerService _appsSvc = new();
    private readonly DispatcherTimer _pollTimer;

    private readonly ObservableCollection<CleanupCandidate> _visibleCandidates = new();
    private readonly ObservableCollection<AppEntry> _visibleApps = new();
    private List<CleanupCandidate> _allCandidates = new();
    private List<AppEntry> _allApps = new();

    private CancellationTokenSource? _cleanCts;
    private CancellationTokenSource? _appsCts;
    private FullPcSpecs? _detailedSpecs;
    private bool _uiReady;
    private bool _appsLoaded;
    private bool _isLoadingApps;
    private bool _suppressToggleEvents;
    private bool _isBusyRefreshing;
    private bool _fanSpinning;
    private double _currentFanSpinDurationSec;

    public MainWindow()
    {
        InitializeComponent();
        _cleaner = new UpdateCleanerService(_ai);
        CleanerGrid.ItemsSource = _visibleCandidates;
        AppsGrid.ItemsSource = _visibleApps;
        _uiReady = true;

        LoadWindowIcon();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _pollTimer.Tick += async (_, _) => await RefreshHardwareAsync();

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        StateChanged += MainWindow_StateChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDarkDwmFrame(this);
    }

    private static void ApplyDarkDwmFrame(Window window)
    {
        try
        {
            nint hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == 0) return;

            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int round = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

            // BGR colors matching #131417 caption and #262830 border
            int captionColor = 0x00171413;
            int borderColor = 0x00302826;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch { }
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaxRestoreWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void LoadWindowIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var s = asm.GetManifestResourceStream("guard_plus.ico")
                ?? asm.GetManifestResourceStream("GUARD_plus.Assets.guard_plus.ico");
            if (s != null)
                Icon = BitmapFrame.Create(s);
        }
        catch { }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateAiModelBadges();
        AdjustResponsiveColumns();
        StartHeartbeatAnimation(true);

        var staticTask = Task.Run(() =>
        {
            var specs = _hw.GetStaticSpecs();
            var taskState = _fans.GetAutoAcTaskState();
            bool awccOk = _fans.IsAwccAvailable;
            bool awccNeedsAdmin = _fans.AwccNeedsAdmin;
            uint fan1 = _fans.CpuFanId;
            uint fan2 = _fans.GpuFanId;
            Dispatcher.BeginInvoke(() =>
            {
                SpecsHeadline.Text = specs.MachineModel;
                SpecsSubline.Text = $"{specs.CpuName}  •  {specs.GpuCompactSummary}  •  {specs.RamSpec}  •  {specs.DiskName}";
                GpuHeaderText.Text = string.IsNullOrWhiteSpace(specs.PrimaryGpuShort) || specs.PrimaryGpuShort == "GPU"
                    ? "GRAPHICS"
                    : $"GRAPHICS ({specs.PrimaryGpuShort})";
                DiskHeaderText.Text = $"SYSTEM SSD ({specs.SystemDriveLabel})";
                FanSubtitleText.Text = $"Direct Dell AWCC thermal EC control for {specs.MachineModel}";
                Fan1TitleText.Text = $"CPU FAN · 0x{fan1:X2}";
                Fan2TitleText.Text = $"GPU FAN · 0x{fan2:X2}";
                SyncAwccUi(awccOk, awccNeedsAdmin);
                SyncAcTaskUi(taskState.exists, taskState.enabled, awccOk && !awccNeedsAdmin);
            });
        });

        await Task.WhenAll(staticTask, RefreshHardwareAsync());
        _pollTimer.Start();
    }

    private void SyncAwccUi(bool awccOk, bool awccNeedsAdmin)
    {
        bool canControl = awccOk && !awccNeedsAdmin;
        AwccWarningBanner.Visibility = canControl ? Visibility.Collapsed : Visibility.Visible;
        if (!awccOk)
            AwccWarningText.Text = "Dell AWCC WMI interface not detected. Fan controls require a supported Dell G15 laptop with AWCC / OC Controls installed; Hardware Specs, AI Cleaner, and Apps remain active.";
        else if (awccNeedsAdmin)
            AwccWarningText.Text = "Dell AWCC interface detected — relaunch GUARD+ as Administrator to unlock thermal mode switching and live fan control.";

        FanBoostToggle.IsEnabled = canControl;
        BtnApplyManualFan.IsEnabled = canControl;
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowRootBorder.Padding = new Thickness(7);
            WindowRootBorder.BorderThickness = new Thickness(0);
            MaxRestoreIcon.Data = RestoreIconGeo;
            BtnMaxRestore.ToolTip = "Restore";
        }
        else
        {
            WindowRootBorder.Padding = new Thickness(0);
            WindowRootBorder.BorderThickness = new Thickness(1);
            MaxRestoreIcon.Data = MaximizeIconGeo;
            BtnMaxRestore.ToolTip = "Maximize";
        }

        if (WindowState == WindowState.Minimized)
        {
            _pollTimer.Stop();
            StartHeartbeatAnimation(false);
            UpdateFanSpinAnimation(0, 0);
            return;
        }

        if (IsLoaded)
        {
            if (!_pollTimer.IsEnabled) _pollTimer.Start();
            StartHeartbeatAnimation(true);
            Dispatcher.BeginInvoke(() =>
            {
                AdjustResponsiveColumns();
                InvalidateVisual();
                UpdateLayout();
                CpuSparkline.InvalidateVisual();
                GpuSparkline.InvalidateVisual();
                RamSparkline.InvalidateVisual();
                _ = RefreshHardwareAsync();
            }, DispatcherPriority.Render);
        }
    }

    private void StartHeartbeatAnimation(bool active)
    {
        var dots = new[] { PulseDot1, PulseDot2, PulseDot3, PulseDot4 };
        foreach (var d in dots)
            if (d == null) return;

        for (int i = 0; i < dots.Length; i++)
        {
            var dot = dots[i];
            if (!active)
            {
                dot.BeginAnimation(OpacityProperty, null);
                dot.Opacity = 0.6;
                continue;
            }

            var anim = new DoubleAnimation(0.22, 1.0, TimeSpan.FromMilliseconds(650))
            {
                BeginTime = TimeSpan.FromMilliseconds(i * 160),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            dot.BeginAnimation(OpacityProperty, anim);
        }
    }

    private void UpdateFanSpinAnimation(int cpuRpm, int gpuRpm)
    {
        int peak = Math.Max(cpuRpm, gpuRpm);
        bool shouldSpin = WindowState != WindowState.Minimized && peak > 50;
        double targetSec = peak > 4500 ? 0.45 : (peak > 2800 ? 0.75 : (peak > 1400 ? 1.15 : 1.7));

        if (!shouldSpin)
        {
            if (_fanSpinning)
            {
                _fanSpinning = false;
                _currentFanSpinDurationSec = 0;
                QuickFanSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                Fan1Spin.BeginAnimation(RotateTransform.AngleProperty, null);
                Fan2Spin.BeginAnimation(RotateTransform.AngleProperty, null);
            }
            return;
        }

        if (_fanSpinning && Math.Abs(_currentFanSpinDurationSec - targetSec) < 0.15)
            return;

        _fanSpinning = true;
        _currentFanSpinDurationSec = targetSec;

        AnimateFanRotator(QuickFanSpin, targetSec, peak > 50);
        AnimateFanRotator(Fan1Spin, cpuRpm > 4500 ? 0.45 : (cpuRpm > 2500 ? 0.8 : 1.35), cpuRpm > 50);
        AnimateFanRotator(Fan2Spin, gpuRpm > 4500 ? 0.45 : (gpuRpm > 2500 ? 0.8 : 1.35), gpuRpm > 50);
    }

    private static void AnimateFanRotator(RotateTransform rt, double durationSec, bool active)
    {
        if (!active)
        {
            rt.BeginAnimation(RotateTransform.AngleProperty, null);
            return;
        }
        rt.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(durationSec)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    private static void PlayTabEntrance(UIElement tab)
    {
        tab.Opacity = 0.15;
        var fade = new DoubleAnimation(0.15, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        tab.BeginAnimation(OpacityProperty, fade);

        if (tab.RenderTransform is TranslateTransform tt)
        {
            var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            tt.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    private void MainContentHost_SizeChanged(object sender, SizeChangedEventArgs e) => AdjustResponsiveColumns();

    private void AdjustResponsiveColumns()
    {
        double w = MainContentHost?.ActualWidth ?? ActualWidth - 230;
        int cols = w < 700 ? 1 : 2;
        if (HardwareCardsGrid != null && HardwareCardsGrid.Columns != cols)
            HardwareCardsGrid.Columns = cols;
        if (SpecsCardsGrid != null && SpecsCardsGrid.Columns != cols)
            SpecsCardsGrid.Columns = cols;
        if (FanGaugesGrid != null && FanGaugesGrid.Columns != cols)
            FanGaugesGrid.Columns = cols;
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _pollTimer.Stop();
        StartHeartbeatAnimation(false);
        UpdateFanSpinAnimation(0, 0);
        _cleanCts?.Cancel();
        _appsCts?.Cancel();
        _hw.Dispose();
    }

    private void NavRail_MouseEnter(object sender, MouseEventArgs e) => AnimateNavRail(196, "BorderHover", 190);
    private void NavRail_MouseLeave(object sender, MouseEventArgs e) => AnimateNavRail(56, "BorderSubtle", 160);

    private void AnimateNavRail(double width, string borderKey, int durationMs)
    {
        if (NavRailBorder == null) return;
        NavRailBorder.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        NavRailBorder.BorderBrush = (Brush)FindResource(borderKey);
    }

    private async void Nav_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || TabHardware == null || TabSpecs == null || TabFans == null || TabCleaner == null || TabApps == null) return;

        UIElement? incoming = null;
        TabHardware.Visibility = NavHardware.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabSpecs.Visibility = NavSpecs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabFans.Visibility = NavFans.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabCleaner.Visibility = NavCleaner.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabApps.Visibility = NavApps.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavHardware.IsChecked == true) incoming = TabHardware;
        else if (NavSpecs.IsChecked == true) incoming = TabSpecs;
        else if (NavFans.IsChecked == true) incoming = TabFans;
        else if (NavCleaner.IsChecked == true) incoming = TabCleaner;
        else if (NavApps.IsChecked == true) incoming = TabApps;

        if (incoming != null)
            PlayTabEntrance(incoming);

        if (NavSpecs.IsChecked == true && _detailedSpecs == null)
            await LoadDetailedSpecsAsync();

        if (NavApps.IsChecked == true && !_appsLoaded && !_isLoadingApps)
            await LoadAppsInventoryAsync();
    }

    private void SpecsBanner_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => NavSpecs.IsChecked = true;
    private void OpenSpecsTab_Click(object sender, RoutedEventArgs e) => NavSpecs.IsChecked = true;
    private void OpenFanTab_Click(object sender, RoutedEventArgs e) => NavFans.IsChecked = true;

    private void UpdateAiModelBadges()
    {
        AiModelBadge.Text = _ai.ModelSummaryBadge;
        SidebarAiBadge.Text = _ai.IsCustomModel ? $"AI Custom ({_ai.CustomSampleCount} taught)" : "FileSafetyAI";
    }

    private async Task RefreshHardwareAsync()
    {
        if (_isBusyRefreshing) return;
        _isBusyRefreshing = true;

        try
        {
            var snap = await Task.Run(() => _hw.Capture(_fans));
            LastUpdatedText.Text = snap.Timestamp.ToString("HH:mm:ss");

            ElevationBadge.Text = snap.IsElevated ? "Admin Active" : "Standard Mode";
            var badgeBrush = (Brush)FindResource(snap.IsElevated ? "AccentGreen" : "AccentAmber");
            ElevationBadge.Foreground = badgeBrush;
            PulseDot1.Fill = PulseDot2.Fill = PulseDot3.Fill = PulseDot4.Fill = badgeBrush;
            ModeStatusBadge.Text = snap.ThermalModeLabel;

            CpuUtilText.Text = $"{snap.CpuUsagePct:0}%";
            CpuTempText.Text = snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:0.0} °C" : "N/A";
            CpuClockText.Text = snap.CpuClockMhz.HasValue ? $"{snap.CpuClockMhz.Value / 1000.0:0.00} GHz" : "-- GHz";
            CpuPowerText.Text = snap.CpuPowerW.HasValue ? $"{snap.CpuPowerW.Value:0.0} W pkg" : "";
            CpuSparkline.PushSample(snap.CpuUsagePct);

            GpuUtilText.Text = snap.GpuUsagePct.HasValue ? $"{snap.GpuUsagePct.Value:0}%" : "--%";
            GpuTempText.Text = snap.GpuTempC.HasValue ? $"{snap.GpuTempC.Value:0.0} °C" : "Idle / Asleep";
            GpuVramText.Text = snap.GpuVramUsedMb.HasValue && snap.GpuVramTotalMb.HasValue
                ? $"{snap.GpuVramUsedMb.Value:0} / {snap.GpuVramTotalMb.Value:0} MB"
                : snap.GpuStateNote;
            GpuPowerText.Text = snap.GpuPowerW.HasValue
                ? $"{snap.GpuPowerW.Value:0.0} W  •  {snap.GpuClockMhz?.ToString("0") ?? "--"} MHz"
                : snap.GpuStateNote;
            GpuSparkline.PushSample(snap.GpuUsagePct ?? 0);

            RamPctText.Text = $"{snap.RamUsagePct:0}%";
            RamUsedText.Text = snap.RamTotalGb > 0 ? $"{snap.RamInUseGb:0.0} / {snap.RamTotalGb:0.0} GB" : "-- GB";
            RamCommitText.Text = $"Committed: {snap.RamCommittedGb:0.0} / {snap.RamCommitLimitGb:0.0} GB";
            RamPoolsText.Text = $"Available: {snap.RamAvailableGb:0.0} GB  •  Paged: {snap.PagedPoolMb:0} MB  •  Non-paged: {snap.NonPagedPoolMb:0} MB";
            RamSparkline.PushSample(snap.RamUsagePct);

            BatPctBadge.Text = $"{snap.BatteryChargePct}%";
            BatLevelBar.Value = Math.Clamp(snap.BatteryChargePct, 0, 100);
            BatStateText.Text = snap.IsAcOnline
                ? (snap.IsCharging ? "AC Charging" : "AC Plugged In")
                : (snap.IsDischarging ? "On Battery" : "Battery");
            BatRateText.Text = snap.BatteryRateW > 0.1
                ? $"{(snap.IsDischarging ? "-" : "+")}{snap.BatteryRateW:0.0} W @ {snap.BatteryVoltageV:0.00}V"
                : $"{snap.BatteryVoltageV:0.00}V Idle";
            BatTempText.Text = snap.BatteryTempC.HasValue ? $"{snap.BatteryTempC.Value:0.0} °C" : snap.BatteryTempNote;
            string cycleStr = snap.BatteryCycleCount.HasValue ? $" ({snap.BatteryCycleCount.Value} cycles)" : "";
            BatHealthText.Text = snap.BatteryHealthPct.HasValue ? $"Health: {snap.BatteryHealthPct.Value:0.0}%{cycleStr}" : $"Health: N/A{cycleStr}";

            DiskHeaderText.Text = $"SYSTEM SSD ({snap.SystemDriveLabel})";
            DiskTempText.Text = snap.DiskTempC.HasValue
                ? $"{snap.DiskTempC.Value:0.0} °C  •  {snap.DiskFreeGb:0} GB free"
                : $"{snap.DiskFreeGb:0}/{snap.DiskTotalGb:0} GB free";
            DiskLevelBar.Value = snap.DiskTotalGb > 0
                ? Math.Clamp((snap.DiskTotalGb - snap.DiskFreeGb) * 100.0 / snap.DiskTotalGb, 0, 100)
                : 0;
            DiskActivityText.Text = $"Active Time: {snap.DiskActivePct:0}%";

            int f1Val = snap.Fan1Rpm ?? 0;
            int f2Val = snap.Fan2Rpm ?? 0;
            string f1 = snap.Fan1Rpm.HasValue ? $"{snap.Fan1Rpm.Value} RPM" : (snap.AwccAvailable ? "0 RPM (Stopped)" : "N/A");
            string f2 = snap.Fan2Rpm.HasValue ? $"{snap.Fan2Rpm.Value} RPM" : (snap.AwccAvailable ? "0 RPM (Stopped)" : "N/A");
            QuickFan1Text.Text = $"CPU Fan: {f1}";
            QuickFan2Text.Text = $"GPU Fan: {f2}";
            Fan1BigText.Text = f1;
            Fan2BigText.Text = f2;
            Fan1ScaleText.Text = $"Scale {snap.Fan1ScaleRpm} RPM";
            Fan2ScaleText.Text = $"Scale {snap.Fan2ScaleRpm} RPM";
            if (Math.Abs(Fan1Bar.Maximum - snap.Fan1ScaleRpm) > 1) Fan1Bar.Maximum = snap.Fan1ScaleRpm;
            if (Math.Abs(Fan2Bar.Maximum - snap.Fan2ScaleRpm) > 1) Fan2Bar.Maximum = snap.Fan2ScaleRpm;

            var barEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            Fan1Bar.BeginAnimation(ProgressBar.ValueProperty, new DoubleAnimation(Math.Clamp(f1Val, 0, snap.Fan1ScaleRpm), TimeSpan.FromMilliseconds(350)) { EasingFunction = barEase });
            Fan2Bar.BeginAnimation(ProgressBar.ValueProperty, new DoubleAnimation(Math.Clamp(f2Val, 0, snap.Fan2ScaleRpm), TimeSpan.FromMilliseconds(350)) { EasingFunction = barEase });
            UpdateFanSpinAnimation(f1Val, f2Val);

            _suppressToggleEvents = true;
            if (_fans.CurrentMode == FanProfileMode.GModeMax) FanBoostToggle.IsChecked = true;
            else if (_fans.CurrentMode == FanProfileMode.BalancedAuto) FanBoostToggle.IsChecked = false;
            _suppressToggleEvents = false;
        }
        finally
        {
            _isBusyRefreshing = false;
        }
    }

    // ---------- PC SPECS TAB ----------
    private async Task LoadDetailedSpecsAsync(bool forceRefresh = false)
    {
        if (forceRefresh)
            SpecModelVal.Text = SpecCpuNameVal.Text = "Refreshing...";

        var s = await Task.Run(() => _hw.GetDetailedSpecs());
        _detailedSpecs = s;

        SpecModelVal.Text = $"{s.MachineModel} ({s.SystemSku})";
        SpecBoardVal.Text = s.Motherboard;
        SpecBiosVal.Text = $"{s.BiosVersion} ({s.BiosDate})";
        SpecUptimeVal.Text = s.UptimeText;
        SpecOsVal.Text = $"{s.OsCaption} ({s.OsArchitecture})  •  v{s.OsVersion} (Build {s.OsBuild})";

        SpecCpuNameVal.Text = s.CpuName;
        SpecCpuTopoVal.Text = $"{s.CpuCores} Cores / {s.CpuThreads} Threads";
        SpecCpuClkVal.Text = $"{s.CpuMaxClockMhz / 1000.0:0.00} GHz ({s.CpuMaxClockMhz} MHz)";
        SpecCpuSocketVal.Text = string.IsNullOrWhiteSpace(s.CpuSocket) ? "—" : s.CpuSocket;
        SpecCpuCacheVal.Text = s.CpuCacheText;

        GpuListControl.ItemsSource = s.GpuAdapters;
        SpecRamSummaryVal.Text = s.RamSummary;
        RamListControl.ItemsSource = s.RamSticks;
        DrivesListControl.ItemsSource = s.StorageDrives;
        VolumesListControl.ItemsSource = s.Volumes;

        SpecBatNameVal.Text = s.BatteryName;
        SpecBatHealthBadge.Text = s.BatteryHealthPct > 0 ? $"{s.BatteryHealthPct:0.0}% Health" : "Health N/A";
        SpecBatCapVal.Text = $"Design: {s.BatteryDesignCapacity}  •  Full: {s.BatteryFullChargeCapacity}";
        SpecBatHealthBar.Value = Math.Clamp(s.BatteryHealthPct, 0, 100);
        NicsListControl.ItemsSource = s.NetworkAdapters;
    }

    private async void RefreshSpecs_Click(object sender, RoutedEventArgs e) =>
        await LoadDetailedSpecsAsync(forceRefresh: true);

    private void CopySpecs_Click(object sender, RoutedEventArgs e)
    {
        if (_detailedSpecs == null) return;
        var s = _detailedSpecs;
        var sb = new StringBuilder();
        sb.AppendLine("=== GUARD+ DELL G15 PC SPECS ===");
        sb.AppendLine($"Model: {s.MachineModel} ({s.SystemSku})");
        sb.AppendLine($"Motherboard: {s.Motherboard} | BIOS: {s.BiosVersion} ({s.BiosDate})");
        sb.AppendLine($"OS: {s.OsCaption} ({s.OsArchitecture}) Build {s.OsBuild} | Uptime: {s.UptimeText}");
        sb.AppendLine($"CPU: {s.CpuName} ({s.CpuCores}C/{s.CpuThreads}T @ {s.CpuMaxClockMhz} MHz, {s.CpuCacheText})");
        sb.AppendLine($"RAM: {s.RamSummary}");
        foreach (var r in s.RamSticks)
            sb.AppendLine($"  - {r.SlotLabel}: {r.DetailPill} ({r.HardwareTitle})");
        sb.AppendLine("GPUs:");
        foreach (var g in s.GpuAdapters)
            sb.AppendLine($"  - {g.Name} ({g.VramText}) | {g.MetaLine}");
        sb.AppendLine("Storage:");
        foreach (var d in s.StorageDrives)
            sb.AppendLine($"  - {d.Model} ({d.SizeText}, {d.MetaLine})");
        foreach (var v in s.Volumes)
            sb.AppendLine($"  - {v.HeaderLine}: {v.SpaceDetail}");
        sb.AppendLine($"Battery: {s.BatteryName} | Design: {s.BatteryDesignCapacity} | Full: {s.BatteryFullChargeCapacity}");
        sb.AppendLine("Network:");
        foreach (var n in s.NetworkAdapters)
            sb.AppendLine($"  - {n.Name} [{n.Status}] {n.MetaLine}");

        Clipboard.SetText(sb.ToString());
        SpecsSubtitleText.Text = "Copied complete structured PC Specs report to clipboard.";
    }

    // ---------- FAN & THERMAL CONTROLS ----------
    private async void FanBoostToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressToggleEvents) return;
        bool boostOn = FanBoostToggle.IsChecked == true;
        FanActionMessage.Text = boostOn ? "Applying 100% Max Fan Boost (G-Mode 0xAB01)..." : "Restoring Balanced Auto fan curve...";

        var (ok, msg) = await Task.Run(() => boostOn ? _fans.SetGModeMax() : _fans.SetBalancedAuto());
        FanActionMessage.Text = msg;
        if (!ok)
        {
            _suppressToggleEvents = true;
            FanBoostToggle.IsChecked = !boostOn;
            _suppressToggleEvents = false;
        }
        await RefreshHardwareAsync();
    }

    private void FanSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        if (CpuFanPctLabel != null && CpuFanSlider != null)
            CpuFanPctLabel.Text = $"{(int)CpuFanSlider.Value}%";
        if (GpuFanPctLabel != null && GpuFanSlider != null)
            GpuFanPctLabel.Text = $"{(int)GpuFanSlider.Value}%";
    }

    private async void ApplyManualFan_Click(object sender, RoutedEventArgs e)
    {
        int cpuPct = (int)CpuFanSlider.Value;
        int gpuPct = (int)GpuFanSlider.Value;
        FanActionMessage.Text = $"Applying manual speeds (CPU {cpuPct}%, GPU {gpuPct}%)...";

        var (ok, msg) = await Task.Run(() => _fans.SetCustomFanSpeed(cpuPct, gpuPct));
        FanActionMessage.Text = msg;
        if (ok)
        {
            _suppressToggleEvents = true;
            FanBoostToggle.IsChecked = false;
            _suppressToggleEvents = false;
        }
        await RefreshHardwareAsync();
    }

    private async void AcAutoTaskToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressToggleEvents) return;
        bool enable = AcAutoTaskToggle.IsChecked == true;
        var (ok, msg) = await Task.Run(() => _fans.SetAutoAcTaskEnabled(enable));
        FanActionMessage.Text = msg;
        var (exists, stateEnabled) = await Task.Run(() => _fans.GetAutoAcTaskState());
        bool awccReady = await Task.Run(() => _fans.IsAwccAvailable && !_fans.AwccNeedsAdmin);
        SyncAcTaskUi(exists, stateEnabled, awccReady);
        if (!ok) FanActionMessage.Text = msg;
    }

    private void SyncAcTaskUi(bool exists, bool enabled, bool awccAvailable)
    {
        _suppressToggleEvents = true;
        AcAutoTaskToggle.IsEnabled = awccAvailable;
        if (!awccAvailable)
        {
            AcAutoTaskToggle.IsChecked = false;
            AcTaskStatusText.Text = "Disabled: AWCC WMI interface not detected on this device.";
        }
        else if (!exists)
        {
            AcAutoTaskToggle.IsChecked = false;
            AcTaskStatusText.Text = "Toggle ON to automatically create & enable full fans on AC power.";
        }
        else
        {
            AcAutoTaskToggle.IsChecked = enabled;
            AcTaskStatusText.Text = enabled
                ? "Active: plugging AC turns fans 100% ON automatically; unplugging restores quiet Auto."
                : "Paused: automatic AC-power fan switching is currently disabled.";
        }
        _suppressToggleEvents = false;
    }

    // ---------- AI CLEANER + IN-APP MODEL TRAINING ----------
    private async void ScanSystem_Click(object sender, RoutedEventArgs e) => await RunScanAsync(null);

    private async void ScanFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select folder for GUARD+ AI scan" };
        if (dlg.ShowDialog() == true)
            await RunScanAsync(dlg.FolderName);
    }

    private async Task RunScanAsync(string? customFolder)
    {
        _cleanCts?.Cancel();
        _cleanCts = new CancellationTokenSource();
        SetCleanerBusy(true);

        var prog = new Progress<string>(msg => CleanerStatusText.Text = msg);
        try
        {
            _allCandidates = await _cleaner.ScanSystemAsync(customFolder, prog, _cleanCts.Token);
            ApplyCleanerFilter();
            UpdateSelectionSummary();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { CleanerStatusText.Text = $"Scan error: {ex.Message}"; }
        finally { SetCleanerBusy(false); }
    }

    private void ApplyCleanerFilter()
    {
        if (!_uiReady || FilterAll == null || FilterSafe == null || FilterTaught == null) return;

        int safeC = _allCandidates.Count(c => c.Safety == SafetyCategory.SafeToDelete);
        int cautC = _allCandidates.Count(c => c.Safety == SafetyCategory.CautionReview);
        int protC = _allCandidates.Count(c => c.Safety == SafetyCategory.ProtectedKeep);
        int taughtC = _allCandidates.Count(c => c.IsTaught);

        FilterAll.Content = $"All ({_allCandidates.Count})";
        FilterSafe.Content = $"Safe ({safeC})";
        FilterCaution.Content = $"Caution ({cautC})";
        FilterProtected.Content = $"Protected ({protC})";
        FilterTaught.Content = $"Taught ({taughtC})";

        IEnumerable<CleanupCandidate> filtered = _allCandidates;
        if (FilterSafe.IsChecked == true) filtered = filtered.Where(c => c.Safety == SafetyCategory.SafeToDelete);
        else if (FilterCaution.IsChecked == true) filtered = filtered.Where(c => c.Safety == SafetyCategory.CautionReview);
        else if (FilterProtected.IsChecked == true) filtered = filtered.Where(c => c.Safety == SafetyCategory.ProtectedKeep);
        else if (FilterTaught.IsChecked == true) filtered = filtered.Where(c => c.IsTaught);

        _visibleCandidates.Clear();
        foreach (var item in filtered)
            _visibleCandidates.Add(item);

        long totalSafeBytes = _allCandidates.Where(c => c.Safety == SafetyCategory.SafeToDelete).Sum(c => c.SizeBytes);
        CleanerStatusText.Text = $"AI scanned {_allCandidates.Count} items — Safe to reclaim: {CleanupCandidate.FormatBytes(totalSafeBytes)} ({safeC} safe, {cautC} caution, {protC} protected • {_ai.CustomSampleCount} taught rules).";
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyCleanerFilter();

    private void SelectSafe_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in _allCandidates)
            c.IsSelected = c.Safety == SafetyCategory.SafeToDelete && c.CanSelect;
        UpdateSelectionSummary();
    }

    private void SelectCaution_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in _allCandidates.Where(c => c.Safety == SafetyCategory.CautionReview && c.CanSelect))
            c.IsSelected = true;
        UpdateSelectionSummary();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in _allCandidates)
            c.IsSelected = false;
        UpdateSelectionSummary();
    }

    private void RowCheck_Changed(object sender, RoutedEventArgs e) => UpdateSelectionSummary();

    private void UpdateSelectionSummary()
    {
        var sel = _allCandidates.Where(c => c.IsSelected).ToList();
        long bytes = sel.Sum(c => c.SizeBytes);
        SelectionSummaryText.Text = $"{sel.Count} selected ({CleanupCandidate.FormatBytes(bytes)})";
        BtnDeleteSelected.IsEnabled = sel.Count > 0;
    }

    private void TeachRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not CleanupCandidate item) return;

        var target = (btn.Tag as string) switch
        {
            "Safe" => SafetyCategory.SafeToDelete,
            "Caution" => SafetyCategory.CautionReview,
            _ => SafetyCategory.ProtectedKeep
        };

        if (target != SafetyCategory.ProtectedKeep && (_ai.IsHardProtectedPath(item.FullPath) || item.IsMsiReferenced || item.IsLocked))
        {
            ShowGuardrailWarning(item.FullPath);
            return;
        }

        _ai.AddFeedbackSample(item, target);
        item.Safety = target;
        item.AiConfidencePct = 99.0;
        item.IsTaught = true;
        item.AiReason = $"Feedback saved ({target}) — click 'Train AI Model' to generalize weights";
        item.IsSelected = target == SafetyCategory.SafeToDelete && item.CanSelect;

        UpdateAiModelBadges();
        ApplyCleanerFilter();
        UpdateSelectionSummary();
        CleanerStatusText.Text = $"Saved feedback for '{item.FileName}' -> {target}. Total custom taught samples: {_ai.CustomSampleCount}. Click 'Train AI Model' to update model weights.";
    }

    private async void TrainAiModel_Click(object sender, RoutedEventArgs e)
    {
        SetCleanerBusy(true);
        CleanerStatusText.Text = "Training FileSafetyAI (multinomial logistic regression on curriculum + custom feedback)...";

        try
        {
            var result = await Task.Run(() => _ai.TrainModel());
            UpdateAiModelBadges();
            ReclassifyAllCandidates();

            ApplyCleanerFilter();
            UpdateSelectionSummary();
            CleanerStatusText.Text =
                $"AI Model retrained in {result.ElapsedMs} ms ({result.Epochs} epochs, {result.TotalSamples} samples incl. {result.CustomSamples} custom) — Validation Accuracy: {result.ValidationAccuracy:P1}.";
        }
        catch (Exception ex)
        {
            CleanerStatusText.Text = $"Training failed: {ex.Message}";
        }
        finally
        {
            SetCleanerBusy(false);
        }
    }

    private void TeachCustomFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Select any file to teach GUARD+ AI" };
        if (dlg.ShowDialog() != true) return;

        string path = dlg.FileName;
        var choice = ShowTeachChoiceDialog(path);
        if (!choice.HasValue) return;

        if (choice.Value != SafetyCategory.ProtectedKeep && _ai.IsHardProtectedPath(path))
        {
            ShowGuardrailWarning(path);
            return;
        }

        _ai.AddFeedbackPath(path, choice.Value);
        UpdateAiModelBadges();
        CleanerStatusText.Text = $"Added '{Path.GetFileName(path)}' as {choice.Value} ({_ai.CustomSampleCount} custom samples). Click 'Train AI Model' to retrain weights.";
    }

    private SafetyCategory? ShowTeachChoiceDialog(string filePath)
    {
        SafetyCategory? chosen = null;
        var win = new Window
        {
            Title = "Teach GUARD+ AI",
            Width = 450,
            Height = 205,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (Brush)FindResource("BgCard"),
            Foreground = (Brush)FindResource("TextPrimary")
        };
        win.SourceInitialized += (_, _) => ApplyDarkDwmFrame(win);

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = "How should GUARD+ classify this file & similar paths?",
            FontWeight = FontWeights.Bold,
            FontSize = 13.5,
            Margin = new Thickness(0, 0, 0, 6)
        });
        root.Children.Add(new TextBlock
        {
            Text = filePath,
            Foreground = (Brush)FindResource("TextMuted"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        var btns = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        void AddChoice(string label, SafetyCategory cat, string bg, string border)
        {
            var b = new Button
            {
                Content = label,
                Style = (Style)FindResource("ActionButton"),
                Background = (Brush)new BrushConverter().ConvertFromString(bg)!,
                BorderBrush = (Brush)new BrushConverter().ConvertFromString(border)!,
                Margin = new Thickness(0, 0, 8, 0)
            };
            b.Click += (_, _) => { chosen = cat; win.Close(); };
            btns.Children.Add(b);
        }

        AddChoice("Safe to Delete", SafetyCategory.SafeToDelete, "#143326", "#22C55E");
        AddChoice("Caution Review", SafetyCategory.CautionReview, "#362814", "#F59E0B");
        AddChoice("Protect & Keep", SafetyCategory.ProtectedKeep, "#3A181D", "#EF4444");

        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("ActionButton") };
        cancel.Click += (_, _) => win.Close();
        btns.Children.Add(cancel);

        root.Children.Add(btns);
        win.Content = root;
        win.ShowDialog();
        return chosen;
    }

    private void ResetAi_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Reset FileSafetyAI back to built-in factory weights and clear custom taught feedback?",
            "Reset AI Model", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _ai.ResetToBuiltIn();
        UpdateAiModelBadges();
        ReclassifyAllCandidates();
        ApplyCleanerFilter();
        UpdateSelectionSummary();
        CleanerStatusText.Text = "Restored built-in FileSafetyAI model weights.";
    }

    private void ReclassifyAllCandidates()
    {
        foreach (var item in _allCandidates)
        {
            var (safety, conf, reason, isTaught) = _ai.ClassifyDetailed(
                item.FullPath,
                item.SizeBytes,
                item.LastWriteTimeUtc == default ? DateTime.UtcNow.AddDays(-7) : item.LastWriteTimeUtc,
                item.IsLocked,
                item.IsMsiReferenced,
                item.IsMsiOrphaned);
            item.Safety = safety;
            item.AiConfidencePct = conf;
            item.AiReason = reason;
            item.IsTaught = isTaught;
        }
    }

    private static void ShowGuardrailWarning(string path) =>
        MessageBox.Show(
            $"Hard OS Guardrail blocked changing:\n{path}\n\nDriverStore, System32, WinSxS, Package Cache, locked files, and active Windows Installer packages remain Protected.",
            "GUARD+ Safety Guardrail",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = _allCandidates.Where(c => c.IsSelected && c.CanSelect).ToList();
        if (sel.Count == 0) return;

        long bytes = sel.Sum(c => c.SizeBytes);
        int cautionCount = sel.Count(c => c.Safety == SafetyCategory.CautionReview);
        string extra = cautionCount > 0 ? $"\n\nIncludes {cautionCount} Caution items." : "";

        if (MessageBox.Show($"Delete {sel.Count} files ({CleanupCandidate.FormatBytes(bytes)})?{extra}",
            "Confirm Cleanup", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SetCleanerBusy(true);
        _cleanCts = new CancellationTokenSource();
        var prog = new Progress<string>(msg => CleanerStatusText.Text = msg);

        try
        {
            var (deleted, skipped, freed) = await _cleaner.DeleteSelectedAsync(sel, RecycleBinCheck.IsChecked == true, prog, _cleanCts.Token);
            UpdateSelectionSummary();
            CleanerStatusText.Text = $"Cleanup complete: {deleted} removed ({CleanupCandidate.FormatBytes(freed)} freed), {skipped} in use/skipped.";
        }
        catch (Exception ex) { CleanerStatusText.Text = $"Delete error: {ex.Message}"; }
        finally { SetCleanerBusy(false); }
    }

    private async void RunDism_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Run 'dism.exe /Online /Cleanup-Image /StartComponentCleanup' to compress old Windows WinSxS updates safely?",
            "DISM Component Store Cleanup", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes)
            return;

        SetCleanerBusy(true);
        CleanerStatusText.Text = "Running DISM WinSxS component cleanup (this can take 1–3 minutes)...";
        try
        {
            _cleanCts = new CancellationTokenSource();
            var (code, output) = await _cleaner.RunDismComponentCleanupAsync(_cleanCts.Token);
            CleanerStatusText.Text = code == 0 ? "DISM WinSxS cleanup completed cleanly." : $"DISM exited with code {code}.";
            MessageBox.Show(output, "DISM Output", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { CleanerStatusText.Text = $"DISM error: {ex.Message}"; }
        finally { SetCleanerBusy(false); }
    }

    private void SetCleanerBusy(bool busy)
    {
        BtnScanSystem.IsEnabled = !busy;
        BtnScanCustom.IsEnabled = !busy;
        BtnDism.IsEnabled = !busy;
        BtnTrainAi.IsEnabled = !busy;
        BtnTeachFile.IsEnabled = !busy;
        BtnResetAi.IsEnabled = !busy;
        BtnDeleteSelected.IsEnabled = !busy && _allCandidates.Any(c => c.IsSelected);
    }

    // ---------- APPS, SYSTEM APPS & DEFAULT APPS TAB ----------
    private async void RefreshApps_Click(object sender, RoutedEventArgs e) =>
        await LoadAppsInventoryAsync(forceReload: true);

    private async Task LoadAppsInventoryAsync(bool forceReload = false)
    {
        if (_isLoadingApps) return;
        if (_appsLoaded && !forceReload) return;

        _isLoadingApps = true;
        BtnRefreshApps.IsEnabled = false;
        _appsCts?.Cancel();
        _appsCts = new CancellationTokenSource();
        var ct = _appsCts.Token;

        AppsSummaryText.Text = "Scanning Installed Win32 programs, Store/UWP packages, SystemApps & Default Handlers...";
        try
        {
            _allApps = await _appsSvc.LoadAllAsync(ct);
            _appsLoaded = true;
            ApplyAppsFilter();

            var prog = new Progress<string>(_ => UpdateAppsSummaryLine());
            await _appsSvc.PopulateSizesAsync(_allApps, prog, ct);
            UpdateAppsSummaryLine();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppsSummaryText.Text = $"Apps scan error: {ex.Message}";
        }
        finally
        {
            _isLoadingApps = false;
            BtnRefreshApps.IsEnabled = true;
        }
    }

    private void AppFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        ApplyAppsFilter();
    }

    private void AppSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady) return;
        AppSearchPlaceholder.Visibility = string.IsNullOrEmpty(AppSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyAppsFilter();
    }

    private void ApplyAppsFilter()
    {
        if (!_uiReady || AppFilterAll == null || AppFilterDefault == null || AppsSummaryText == null) return;

        int win32C = _allApps.Count(a => a.Category == AppCategory.InstalledWin32);
        int storeC = _allApps.Count(a => a.Category == AppCategory.StoreUwp);
        int sysC = _allApps.Count(a => a.Category == AppCategory.SystemApp);
        int defC = _allApps.Count(a => a.Category == AppCategory.DefaultApp);

        AppFilterAll.Content = $"All ({_allApps.Count})";
        AppFilterInstalled.Content = $"Installed Apps ({win32C})";
        AppFilterStore.Content = $"Store / UWP ({storeC})";
        AppFilterSystem.Content = $"System Apps ({sysC})";
        AppFilterDefault.Content = $"Default Apps ({defC})";

        IEnumerable<AppEntry> q = _allApps;
        if (AppFilterInstalled.IsChecked == true) q = q.Where(a => a.Category == AppCategory.InstalledWin32);
        else if (AppFilterStore.IsChecked == true) q = q.Where(a => a.Category == AppCategory.StoreUwp);
        else if (AppFilterSystem.IsChecked == true) q = q.Where(a => a.Category == AppCategory.SystemApp);
        else if (AppFilterDefault.IsChecked == true) q = q.Where(a => a.Category == AppCategory.DefaultApp);

        string search = AppSearchBox?.Text?.Trim() ?? "";
        if (!string.IsNullOrEmpty(search))
        {
            q = q.Where(a =>
                a.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                a.Publisher.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                a.InstallPath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                a.AssociationOrRole.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        _visibleApps.Clear();
        foreach (var item in q)
            _visibleApps.Add(item);

        UpdateAppsSummaryLine();
    }

    private void UpdateAppsSummaryLine()
    {
        long visibleBytes = _visibleApps.Sum(a => a.SizeBytes);
        long grandTotal = _allApps.Sum(a => a.SizeBytes);
        int pending = _allApps.Count(a => a.SizePending);
        string pendingText = pending > 0 ? $" • Calculating remaining folder sizes ({pending} left)..." : "";
        AppsSummaryText.Text = $"Showing {_visibleApps.Count} entries ({CleanupCandidate.FormatBytes(visibleBytes)}) • All Inventory Total: {CleanupCandidate.FormatBytes(grandTotal)}{pendingText}";
    }

    private void AppOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is AppEntry app)
            AppsManagerService.OpenFolder(!string.IsNullOrWhiteSpace(app.FolderToOpen) ? app.FolderToOpen : app.InstallPath);
    }

    private void AppUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not AppEntry app || !app.CanUninstall) return;

        if (MessageBox.Show($"Launch official uninstaller for '{app.Name}'?",
            "Uninstall Application", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (!AppsManagerService.LaunchUninstall(app.UninstallCommand, out string err))
            MessageBox.Show($"Could not start uninstaller: {err}", "Uninstall Error", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
