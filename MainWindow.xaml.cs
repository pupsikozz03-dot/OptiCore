using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OptiCore.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace OptiCore;

public partial class MainWindow : Window
{
    private readonly List<TweakItem> _allTweaks;
    private readonly List<PresetSpec> _presets;
    private readonly List<CleanupTarget> _cleanupTargets;
    private List<BloatAppItem> _bloatApps = [];
    private readonly DispatcherTimer _metricsTimer;
    private readonly DispatcherTimer _bgTimer;
    private AppSettings _settings;
    private UpdateInfo? _pendingUpdate;
    private bool _loadingSettingsUi;
    private string _activeCategory = "all";
    private bool _pendingReboot;
    private bool _suppressCheckReorder;
    private bool _staggerTweaksOnLoad = true;
    private string? _movedTweakId;

    // v1.4.0 state: Tray, Hotkey, Auto-RAM, Game Booster, Benchmark, GPU
    private Forms.NotifyIcon? _trayIcon;
    private bool _forceExit;
    private DateTime _lastAutoTrimUtc = DateTime.MinValue;
    private int? _activeGamePid;
    private string? _prevPowerPlanGuid;
    private BenchmarkSnapshot? _benchBefore;
    private GpuVendorInfo? _gpuInfo;
    private const int HotkeyTrimId = 9001;

    // v1.4.1 state: Winter snow overlay
    private sealed class Snowflake
    {
        public required System.Windows.Shapes.Ellipse Dot { get; init; }
        public double X { get; set; }
        public double Y { get; set; }
        public double SpeedY { get; init; }
        public double SwayAmp { get; init; }
        public double SwayPhase { get; set; }
        public double SwaySpeed { get; init; }
        public double BaseOpacity { get; init; }
    }
    private readonly List<Snowflake> _snowflakes = [];
    private readonly Random _snowRng = new();
    private DispatcherTimer? _snowTimer;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private IntPtr InstanceWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0312 && wParam.ToInt32() == HotkeyTrimId) // WM_HOTKEY
        {
            handled = true;
            _ = TriggerHotkeyTrimAsync();
            return IntPtr.Zero;
        }
        return WindowProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0024) // WM_GETMINMAXINFO
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            IntPtr monitor = MonitorFromWindow(hwnd, 0x00000002); // MONITOR_DEFAULTTONEAREST
            if (monitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref mi))
                {
                    mmi.ptMaxPosition.X = Math.Abs(mi.rcWork.Left - mi.rcMonitor.Left);
                    mmi.ptMaxPosition.Y = Math.Abs(mi.rcWork.Top - mi.rcMonitor.Top);
                    mmi.ptMaxSize.X = Math.Abs(mi.rcWork.Right - mi.rcWork.Left);
                    mmi.ptMaxSize.Y = Math.Abs(mi.rcWork.Bottom - mi.rcWork.Top);
                    Marshal.StructureToPtr(mmi, lParam, true);
                }
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WindowProc);
        int useDark = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int)); // Older Win10 builds
        int cornerPref = 2; // DWMWCP_ROUND (Win11 rounded corners)
        DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
    }

    private void BtnWinMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnWinMax_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void BtnWinClose_Click(object sender, RoutedEventArgs e) => Close();

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsService.Load();
        SettingsService.ApplyAccentTheme(_settings.AccentTheme);

        _allTweaks = OptimizerService.CreateTweaks();
        _presets = OptimizerService.GetPresets();
        _cleanupTargets = OptimizerService.CreateCleanupTargets();

        PresetsList.ItemsSource = _presets;
        CleanupList.ItemsSource = _cleanupTargets;

        _metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.TelemetryIntervalSec, 2, 10)) };
        _metricsTimer.Tick += (_, _) => RefreshLiveMetrics();

        _bgTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _bgTimer.Tick += async (_, _) => await BackgroundMonitorTickAsync();

        Loaded += MainWindow_Loaded;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceExit && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _trayIcon?.ShowBalloonTip(2000, "OptiCore", "Приложение свёрнуто в трей и продолжает работу.", Forms.ToolTipIcon.Info);
            return;
        }

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero) UnregisterHotKey(hwnd, HotkeyTrimId);
            _trayIcon?.Dispose();
        }
        catch { }

        base.OnClosing(e);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource src)
        {
            src.RemoveHook(WindowProc);
            src.AddHook(InstanceWindowProc);
        }

        InitTrayIcon();
        ApplyHotkeyRegistration();

        _gpuInfo = await Task.Run(TelemetryService.DetectGpus);
        var hw = await Task.Run(TelemetryService.GetHardwareSummary);
        HwSubtitleText.Text = $"{hw.OsName} • {hw.CpuName} ({hw.CpuCores} ядер) • {hw.GpuName} • Питание: {hw.PowerPlan}";
        TxtCpuMeta.Text = $"{hw.CpuCores} логических потоков";
        UpdateAdminBadge(hw.IsAdmin);

        RefreshLiveMetrics();
        UpdateOptimizationGauges();
        _metricsTimer.Start();
        _bgTimer.Start();
        ApplyTweakFilter();
        LoadStartup();
        LoadHistory();
        SyncSettingsUi();
        RefreshGamingPanelUi();
        UpdateSnowState();
        UpdateBrandIcons();

        if (SettingsService.IsFirstRun)
        {
            FirstRunOverlay.Visibility = Visibility.Visible;
            AnimateElementIn(FirstRunOverlay, fromY: 0, durationMs: 220, fromOpacity: 0);
        }
        else
        {
            if (_settings.TrimRamOnStartup)
            {
                _ = Task.Run(OptimizerService.TrimWorkingSets).ContinueWith(t =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        RefreshLiveMetrics();
                        if (t.Result.ok) SetStatus($"Автоочистка при старте: {t.Result.msg}");
                    });
                });
            }

            if (!string.Equals(_settings.LastSeenVersion, UpdateService.CurrentVersion, StringComparison.OrdinalIgnoreCase))
            {
                // One-time switch to Winter Blue + Snow on updating to Winter Edition
                _settings.AccentTheme = "winter";
                _settings.WinterSnowEnabled = true;
                SettingsService.ApplyAccentTheme("winter");
                SettingsService.Save(_settings);
                SyncSettingsUi();
                UpdateSnowState();
                UpdateBrandIcons();
                _ = ShowWhatsNewAsync();
            }
        }

        _ = CheckForUpdatesAsync();
    }

    private async Task ShowWhatsNewAsync()
    {
        TxtWhatsNewTitle.Text = $"OptiCore обновлён до {UpdateService.CurrentVersion}";
        TxtWhatsNewBody.Text = await UpdateService.GetCurrentReleaseNotesAsync();
        WhatsNewOverlay.Visibility = Visibility.Visible;
        AnimateElementIn(WhatsNewOverlay, fromY: 0, durationMs: 240, fromOpacity: 0);
    }

    private void BtnCloseWhatsNew_Click(object sender, RoutedEventArgs e)
    {
        _settings.LastSeenVersion = UpdateService.CurrentVersion;
        SettingsService.Save(_settings);
        WhatsNewOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task CheckForUpdatesAsync()
    {
        var info = await UpdateService.CheckForUpdateAsync();
        if (info.UpdateAvailable)
        {
            _pendingUpdate = info;
            TxtUpdateTitle.Text = $"Доступна версия {info.LatestTag}";
            UpdateBox.Visibility = Visibility.Visible;
            AnimateElementIn(UpdateBox, fromY: 8, durationMs: 220);
        }
    }

    private async void BtnUpdateApp_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null) return;
        BtnUpdateApp.IsEnabled = false;
        BtnUpdateApp.Content = "Скачивание...";
        SetStatus($"Загрузка обновления {_pendingUpdate.LatestTag}...");
        try
        {
            bool shouldExit = await UpdateService.DownloadAndRunUpdateAsync(_pendingUpdate);
            if (shouldExit)
                Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            SetStatus($"Не удалось скачать обновление: {ex.Message}");
            BtnUpdateApp.IsEnabled = true;
            BtnUpdateApp.Content = "Обновить";
        }
    }

    private void SyncSettingsUi()
    {
        _loadingSettingsUi = true;
        ChkAutoBackup.IsChecked = _settings.AutoBackupRegistry;
        SetChkAnimations.IsChecked = _settings.AnimationsEnabled;
        SetChkAutoBackup.IsChecked = _settings.AutoBackupRegistry;
        SetChkTrimOnStartup.IsChecked = _settings.TrimRamOnStartup;
        SetChkMinimizeToTray.IsChecked = _settings.MinimizeToTrayOnClose;
        SetChkAutoTrimRam.IsChecked = _settings.AutoTrimRamEnabled;
        SetChkHotkeyTrim.IsChecked = _settings.HotkeyTrimEnabled;
        SetChkWinterSnow.IsChecked = _settings.WinterSnowEnabled;

        ChkAutoGameBoost.IsChecked = _settings.AutoGameBoostEnabled;
        ChkAutoGamePower.IsChecked = _settings.AutoGameSwitchPower;
        TxtMonitoredGamesList.Text = string.Join(", ", _settings.MonitoredGames);

        ThemeCrimson.IsChecked = _settings.AccentTheme == "crimson";
        ThemeOrange.IsChecked = _settings.AccentTheme == "orange";
        ThemeEmerald.IsChecked = _settings.AccentTheme == "emerald";
        ThemeMonochrome.IsChecked = _settings.AccentTheme == "monochrome";
        ThemeWinter.IsChecked = _settings.AccentTheme == "winter";

        Interval2.IsChecked = _settings.TelemetryIntervalSec == 2;
        Interval3.IsChecked = _settings.TelemetryIntervalSec == 3;
        Interval5.IsChecked = _settings.TelemetryIntervalSec == 5;
        Interval10.IsChecked = _settings.TelemetryIntervalSec == 10;
        _loadingSettingsUi = false;
    }

    private void ThemePill_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi || !IsLoaded || sender is not RadioButton rb) return;
        _settings.AccentTheme = rb.Tag?.ToString() ?? "crimson";
        if (_settings.AccentTheme == "winter" && !_settings.WinterSnowEnabled)
        {
            _settings.WinterSnowEnabled = true;
            _loadingSettingsUi = true;
            SetChkWinterSnow.IsChecked = true;
            _loadingSettingsUi = false;
        }
        SettingsService.ApplyAccentTheme(_settings.AccentTheme);
        SettingsService.Save(_settings);
        UpdateSnowState();
        UpdateBrandIcons();
        RefreshLiveMetrics();
        SetStatus("Цветовая тема обновлена.");
    }

    private void FirstThemePill_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        string key = rb.Tag?.ToString() ?? "crimson";
        _settings.AccentTheme = key;
        if (key == "winter")
            _settings.WinterSnowEnabled = true;
        SettingsService.ApplyAccentTheme(key);
        UpdateSnowState();
        UpdateBrandIcons();
    }

    private void UpdateBrandIcons()
    {
        string uri = _settings.AccentTheme == "winter"
            ? "pack://application:,,,/Assets/opticore_icon_winter.png"
            : "pack://application:,,,/Assets/opticore_icon.png";
        var img = new System.Windows.Media.Imaging.BitmapImage(new Uri(uri));
        SidebarBrandIcon.Source = img;
        FirstRunBrandIcon.Source = img;
        WhatsNewBrandIcon.Source = img;
    }

    private void SettingsControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi || !IsLoaded) return;
        _settings.AnimationsEnabled = SetChkAnimations.IsChecked == true;
        _settings.AutoBackupRegistry = SetChkAutoBackup.IsChecked == true;
        _settings.TrimRamOnStartup = SetChkTrimOnStartup.IsChecked == true;
        _settings.MinimizeToTrayOnClose = SetChkMinimizeToTray.IsChecked == true;
        _settings.AutoTrimRamEnabled = SetChkAutoTrimRam.IsChecked == true;
        _settings.HotkeyTrimEnabled = SetChkHotkeyTrim.IsChecked == true;
        _settings.WinterSnowEnabled = SetChkWinterSnow.IsChecked == true;
        ChkAutoBackup.IsChecked = _settings.AutoBackupRegistry;
        SettingsService.Save(_settings);
        ApplyHotkeyRegistration();
        UpdateSnowState();
        SetStatus("Настройки сохранены.");
    }

    private void IntervalPill_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi || !IsLoaded || sender is not RadioButton rb) return;
        if (int.TryParse(rb.Tag?.ToString(), out int sec))
        {
            _settings.TelemetryIntervalSec = sec;
            _metricsTimer.Interval = TimeSpan.FromSeconds(sec);
            SettingsService.Save(_settings);
            SetStatus($"Обновление датчиков: каждые {sec} сек.");
        }
    }

    private async void BtnFinishFirstRun_Click(object sender, RoutedEventArgs e)
    {
        _settings.AnimationsEnabled = FirstChkAnimations.IsChecked == true;
        _settings.AutoBackupRegistry = FirstChkBackup.IsChecked == true;
        _settings.TrimRamOnStartup = FirstChkTrimRam.IsChecked == true;
        _settings.LastSeenVersion = UpdateService.CurrentVersion;
        SettingsService.Save(_settings);
        SyncSettingsUi();
        FirstRunOverlay.Visibility = Visibility.Collapsed;
        SetStatus("Начальная настройка сохранена.");

        if (_settings.TrimRamOnStartup)
        {
            var (ok, msg) = await Task.Run(OptimizerService.TrimWorkingSets);
            RefreshLiveMetrics();
            if (ok) SetStatus(msg);
        }
    }

    private void UpdateAdminBadge(bool isAdmin)
    {
        if (isAdmin)
        {
            AdminBadgeText.Text = "Администратор (полный доступ)";
            AdminBadgeText.Foreground = (Brush)FindResource("SuccessBrush");
            AdminBadgeBorder.Background = (Brush)FindResource("SuccessDimBrush");
            BtnRelaunchAdmin.Visibility = Visibility.Collapsed;
        }
        else
        {
            AdminBadgeText.Text = "Обычный пользователь";
            AdminBadgeText.Foreground = (Brush)FindResource("WarnBrush");
            AdminBadgeBorder.Background = (Brush)FindResource("WarnDimBrush");
            BtnRelaunchAdmin.Visibility = Visibility.Visible;
        }
    }

    private void RefreshLiveMetrics()
    {
        var m = TelemetryService.GetLiveMetrics();
        TxtCpuVal.Text = $"{m.CpuPercent}%";
        SetBar(BarCpu, m.CpuPercent);

        TxtRamVal.Text = $"{m.RamPercent}%";
        SetBar(BarRam, m.RamPercent);
        TxtRamMeta.Text = $"{m.RamUsedGb:0.##} / {m.RamTotalGb:0.##} ГБ (свободно {m.RamFreeGb:0.##} ГБ)";

        DisksList.ItemsSource = m.Disks;
    }

    private static readonly IEasingFunction SmoothEase = new QuarticEase { EasingMode = EasingMode.EaseOut };

    private void AnimateElementIn(FrameworkElement el, double fromY = 14, int durationMs = 280, int delayMs = 0, double fromOpacity = 0)
    {
        if (el.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            el.RenderTransform = tt;
        }
        if (!_settings.AnimationsEnabled)
        {
            el.BeginAnimation(OpacityProperty, null);
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            el.Opacity = 1;
            tt.Y = 0;
            return;
        }
        el.Opacity = fromOpacity;
        tt.Y = fromY;

        var begin = TimeSpan.FromMilliseconds(delayMs);
        var dur = TimeSpan.FromMilliseconds(durationMs);
        var fade = new DoubleAnimation(fromOpacity, 1, dur) { BeginTime = begin, EasingFunction = SmoothEase };
        var slide = new DoubleAnimation(fromY, 0, dur) { BeginTime = begin, EasingFunction = SmoothEase };
        el.BeginAnimation(OpacityProperty, fade);
        tt.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void SetBar(ProgressBar bar, double pct)
    {
        double target = Math.Clamp(pct, 0, 100);
        if (_settings.AnimationsEnabled)
        {
            var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(360)) { EasingFunction = SmoothEase };
            bar.BeginAnimation(ProgressBar.ValueProperty, anim);
        }
        else
        {
            bar.BeginAnimation(ProgressBar.ValueProperty, null);
            bar.Value = target;
        }

        if (pct >= 85) bar.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
        else if (pct >= 70) bar.SetResourceReference(Control.ForegroundProperty, "WarnBrush");
        else bar.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
    }

    private void SetStatus(string text)
    {
        StatusMessageText.Text = text;
    }

    private void ShowRebootBannerIfNeeded(ExecutionBatchResult res)
    {
        if (!res.RebootRequired) return;
        _pendingReboot = true;
        string list = string.Join(", ", res.RebootReasons.Distinct().Take(4));
        RebootReasonText.Text = $"Изменения ({list}) полностью вступят в силу после перезагрузки Windows.";
        if (RebootBanner.Visibility != Visibility.Visible)
        {
            RebootBanner.Visibility = Visibility.Visible;
            AnimateElementIn(RebootBanner, fromY: -10, durationMs: 240);
        }
    }

    // --- Navigation ---
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        string tag = rb.Tag?.ToString() ?? "dashboard";

        var map = new Dictionary<string, FrameworkElement>
        {
            ["dashboard"] = PanelDashboard,
            ["tweaks"] = PanelTweaks,
            ["gaming"] = PanelGaming,
            ["services"] = PanelServices,
            ["cleanup"] = PanelCleanup,
            ["debloat"] = PanelDebloat,
            ["startup"] = PanelStartup,
            ["history"] = PanelHistory,
            ["settings"] = PanelSettings,
        };

        foreach (var (key, panel) in map)
        {
            if (key == tag)
            {
                if (panel.Visibility != Visibility.Visible)
                {
                    panel.Visibility = Visibility.Visible;
                    AnimateElementIn(panel, fromY: 16, durationMs: 280);
                    if (key == "tweaks") ApplyTweakFilter(animateStagger: true);
                }
            }
            else
            {
                panel.Visibility = Visibility.Collapsed;
            }
        }

        PageTitleText.Text = tag switch
        {
            "tweaks" => "Твики оптимизации Windows",
            "gaming" => "Игры, настройка GPU и тест отклика",
            "services" => "Менеджер фоновых служб Windows",
            "cleanup" => "Очистка диска и освобождение ОЗУ",
            "debloat" => "Удаление встроенных приложений",
            "startup" => "Менеджер автозагрузки",
            "history" => "Бэкап и журнал операций",
            "settings" => "Настройки приложения",
            _ => "Обзор системы и быстрые пресеты"
        };

        if (tag == "gaming") RefreshGamingPanelUi();
        if (tag == "services") _ = LoadServicesAsync();
        if (tag == "cleanup") _ = RescanCleanupAsync();
        if (tag == "debloat") _ = LoadBloatwareAsync();
        if (tag == "startup") LoadStartup();
        if (tag == "history") LoadHistory();
    }

    // --- Tweaks & Presets ---
    private void ApplyTweakFilter(bool animateStagger = true, string? movedId = null)
    {
        if (!IsLoaded) return;
        _staggerTweaksOnLoad = animateStagger;
        _movedTweakId = movedId;

        string q = TxtTweakSearch.Text.Trim();
        var filtered = _allTweaks
            .Where(t =>
                (_activeCategory == "all" || t.Category == _activeCategory) &&
                (string.IsNullOrEmpty(q) ||
                 t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 t.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
            )
            .OrderByDescending(t => t.IsSelected)
            .ToList();

        TweaksList.ItemsSource = filtered;
        UpdateSelectionBar();
    }

    private void StaggerCard(object sender, ItemsControl owner)
    {
        if (sender is not Border card) return;
        var parent = VisualTreeHelper.GetParent(card);
        int idx = parent != null ? owner.ItemContainerGenerator.IndexFromContainer(parent) : 0;
        if (idx < 0) idx = 0;
        int delay = Math.Min(idx, 10) * 14;
        AnimateElementIn(card, fromY: 10, durationMs: 170, delayMs: delay, fromOpacity: 0);
    }

    private void PresetCard_Loaded(object sender, RoutedEventArgs e) => StaggerCard(sender, PresetsList);
    private void CleanupCard_Loaded(object sender, RoutedEventArgs e) => StaggerCard(sender, CleanupList);
    private void DebloatCard_Loaded(object sender, RoutedEventArgs e) => StaggerCard(sender, DebloatList);
    private void StartupCard_Loaded(object sender, RoutedEventArgs e) => StaggerCard(sender, StartupList);
    private void HistoryCard_Loaded(object sender, RoutedEventArgs e) => StaggerCard(sender, HistoryList);

    private void UpdateOptimizationGauges()
    {
        int pct = OptimizerService.ComputeOptimizationPercent(_allTweaks);
        SidebarGauge.Value = pct;
        DashGauge.Value = pct;
        TxtSidebarGaugeSub.Text = pct >= 80 ? "Отлично" : (pct >= 45 ? "Средне" : "Базовая");
    }

    // --- UWP Debloater ---
    private async Task LoadBloatwareAsync()
    {
        BtnRefreshBloat.IsEnabled = false;
        SetStatus("Поиск встроенных приложений Windows...");
        _bloatApps = await Task.Run(OptimizerService.ScanBloatware);
        DebloatList.ItemsSource = _bloatApps;
        BtnRefreshBloat.IsEnabled = true;
        int count = _bloatApps.Count(x => x.IsInstalled);
        SetStatus($"Найдено встроенных приложений: {count}");
    }

    private async void BtnRefreshBloat_Click(object sender, RoutedEventArgs e) => await LoadBloatwareAsync();

    private void BtnSelectInstalledBloat_Click(object sender, RoutedEventArgs e)
    {
        foreach (var app in _bloatApps.Where(x => x.IsInstalled))
            app.IsSelected = true;
    }

    private async void BtnRemoveBloat_Click(object sender, RoutedEventArgs e)
    {
        var selected = _bloatApps.Where(x => x.IsSelected && x.IsInstalled).ToList();
        if (selected.Count == 0)
        {
            SetStatus("Выберите хотя бы одно установленное приложение.");
            return;
        }
        BtnRemoveBloat.IsEnabled = false;
        SetStatus($"Удаление {selected.Count} приложений...");
        var (removed, total) = await Task.Run(() => OptimizerService.RemoveBloatware(selected));
        await LoadBloatwareAsync();
        BtnRemoveBloat.IsEnabled = true;
        LoadHistory();
        SetStatus($"Удалено приложений: {removed} из {total}.");
    }

    // --- Interactive Optimization Quiz (12 granular questions) ---
    private sealed record QuizQuestion(string Text, string Hint, string YesLabel, string NoLabel);

    private static readonly QuizQuestion[] QuizQuestions =
    [
        new("Ты играешь в игры на этом ПК?", "Включим игровой режим, приоритет GPU/CPU и снизим сетевые задержки в играх.", "Да, играю", "Нет, только работа/браузер"),
        new("Включить авто-бустер при запуске игр?", "Когда запустишь игру (CS2, Dota, Valorant и др.), OptiCore сам повысит приоритет и почистит RAM.", "Да, включить", "Не нужно"),
        new("Подключён ли к этому ПК принтер или сканер?", "Если принтера нет — можно безопасно отключить фоновую службу печати (Spooler).", "Да, есть принтер", "Нет принтера"),
        new("Пользуешься ли ты поиском файлов в меню «Пуск»?", "Если не пользуешься — отключим фоновую индексацию диска (WSearch и SysMain), чтобы не грузила диск.", "Да, нужен", "Нет, не пользуюсь"),
        new("Пользуешься ли Xbox App, Game Bar (Win+G) или записью экрана?", "Эти сервисы постоянно висят в памяти. Отключаем только если они не нужны.", "Да, пользуюсь", "Нет, убери"),
        new("Нужны ли тебе виджеты погоды, новостей и советы Windows?", "Уберём виджеты с панели задач и встроенные подсказки/рекламу системы.", "Оставь", "Убери лишнее"),
        new("Готов отключить прозрачность окон и лишние анимации ради скорости?", "Сделает интерфейс Windows максимально отзывчивым на слабых ПК и ноутбуках.", "Да, главное скорость", "Нет, оставь красоту"),
        new("Отключить телеметрию Microsoft и сбор диагностических данных?", "Уменьшит фоновую нагрузку на сеть, диск и процессор без влияния на работу программ.", "Да, отключи", "Нет, оставь"),
        new("Отключить раздачу обновлений Windows и сетевой троттлинг?", "Windows перестанет раздавать обновления другим ПК и резать пропускную способность.", "Да, отключи", "Не трогай"),
        new("Включить план «Максимальная производительность» и разблокировку ядер CPU?", "Даёт максимум отдачи от процессора в играх. На ноутбуке от батареи лучше оставить баланс.", "Да, максимум мощности", "Нет, оставь как есть"),
        new("Пользуешься ли ты спящим режимом (гибернацией)?", "Если всегда выключаешь ПК, отключение гибернации освободит несколько гигабайт на системном диске.", "Да, пользуюсь", "Нет, всегда выключаю ПК"),
        new("Очистить временные файлы, кэш лаунчеров и шейдеры вашей видеокарты?", "Безопасно удалит накопившийся мусор и кэш Steam / Discord / Epic / шейдеров.", "Да, очистить мусор", "Не нужно"),
    ];

    private int _quizIndex;
    private readonly bool[] _quizAnswers = new bool[12];
    private List<TweakItem> _quizTweaks = [];
    private bool _quizRunCleanup;
    private bool _quizEnableAutoGame;
    private bool _quizEnableUltimatePower;
    private bool _quizDisableSpooler;

    private void BtnStartQuiz_Click(object sender, RoutedEventArgs e)
    {
        _quizIndex = 0;
        QuizPanelQuestion.Visibility = Visibility.Visible;
        QuizPanelReview.Visibility = Visibility.Collapsed;
        QuizPanelProgress.Visibility = Visibility.Collapsed;
        QuizPanelResult.Visibility = Visibility.Collapsed;
        ShowQuizQuestion();
        QuizOverlay.Visibility = Visibility.Visible;
        AnimateElementIn(QuizOverlay, fromY: 0, durationMs: 220, fromOpacity: 0);
    }

    private void ShowQuizQuestion()
    {
        var q = QuizQuestions[_quizIndex];
        TxtQuizStep.Text = $"Вопрос {_quizIndex + 1} из {QuizQuestions.Length}";
        TxtQuizQuestion.Text = q.Text;
        TxtQuizHint.Text = q.Hint;
        BtnQuizYes.Content = q.YesLabel;
        BtnQuizNo.Content = q.NoLabel;
        AnimateElementIn(QuizPanelQuestion, fromY: 12, durationMs: 200);
    }

    private void BtnQuizAnswer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        _quizAnswers[_quizIndex] = btn.Tag?.ToString() == "yes";
        _quizIndex++;
        if (_quizIndex < QuizQuestions.Length)
        {
            ShowQuizQuestion();
        }
        else
        {
            BuildQuizReview();
        }
    }

    private void BuildQuizReview()
    {
        var ids = new HashSet<string>
        {
            "fast_menus",
            "ssd_lastaccess_off",
            "fast_shutdown",
            "trim_ram_now",
        };

        if (_quizAnswers[0])
        {
            ids.Add("enable_game_mode");
            ids.Add("enable_hags");
            ids.Add("mmcss_gaming");
            ids.Add("raw_mouse_input");
            ids.Add("timer_bcdedit");
            ids.Add("usb_net_power_off");
            ids.Add("disable_sticky_keys");
        }
        _quizEnableAutoGame = _quizAnswers[1];
        _quizDisableSpooler = !_quizAnswers[2];
        if (!_quizAnswers[3])
        {
            ids.Add("disable_wsearch");
            ids.Add("disable_sysmain");
        }
        if (!_quizAnswers[4])
            ids.Add("disable_gamedvr");
        if (!_quizAnswers[5])
        {
            ids.Add("disable_widgets_news");
            ids.Add("disable_tips");
        }
        if (_quizAnswers[6])
        {
            ids.Add("visual_fx_perf");
            ids.Add("disable_transparency");
        }
        if (_quizAnswers[7])
        {
            ids.Add("disable_telemetry");
            ids.Add("privacy_ads_search");
            ids.Add("disable_wer");
            ids.Add("disable_bg_apps");
            ids.Add("browser_bg_off");
        }
        if (_quizAnswers[8])
        {
            ids.Add("net_throttling_off");
            ids.Add("nagle_off");
        }
        _quizEnableUltimatePower = _quizAnswers[9];
        if (_quizAnswers[9])
            ids.Add("power_high_perf");
        if (!_quizAnswers[10])
            ids.Add("disable_hibernation");
        _quizRunCleanup = _quizAnswers[11];

        _quizTweaks = _allTweaks.Where(t => ids.Contains(t.Id)).ToList();
        var lines = _quizTweaks.Select(t => $"• {t.Title}").ToList();
        if (_quizEnableUltimatePower)
            lines.Add("• Схема «Максимальная производительность» + разблокировка ядер CPU");
        if (_quizEnableAutoGame)
            lines.Add("• Включение авто-бустера при запуске игр (Auto Game Mode)");
        if (_quizDisableSpooler)
            lines.Add("• Отключение службы печати (Spooler) — принтер не используется");
        if (_quizRunCleanup)
            lines.Add("• Очистка временных файлов, кэша шейдеров и кэша Steam / Discord / Epic");

        TxtQuizSummary.Text = string.Join("\n", lines);
        QuizPanelQuestion.Visibility = Visibility.Collapsed;
        QuizPanelReview.Visibility = Visibility.Visible;
        AnimateElementIn(QuizPanelReview, fromY: 14, durationMs: 220);
    }

    private async void BtnQuizAccept_Click(object sender, RoutedEventArgs e)
    {
        QuizPanelReview.Visibility = Visibility.Collapsed;
        QuizPanelProgress.Visibility = Visibility.Visible;
        AnimateElementIn(QuizPanelProgress, fromY: 12, durationMs: 200);

        int beforePct = OptimizerService.ComputeOptimizationPercent(_allTweaks);
        int extraSteps = (_quizRunCleanup ? 1 : 0) + (_quizEnableUltimatePower ? 1 : 0) + (_quizEnableAutoGame ? 1 : 0) + (_quizDisableSpooler ? 1 : 0);
        int totalSteps = _quizTweaks.Count + extraSteps;
        int done = 0;
        bool needReboot = false;
        int okCount = 0;
        var logLines = new List<string>();
        TxtQuizLiveLog.Text = "";
        QuizProgressBar.Value = 0;

        await Task.Run(OptimizerService.CreateRegistryBackup);

        foreach (var tweak in _quizTweaks)
        {
            TxtQuizLiveAction.Text = $"Применяю: {tweak.Title}...";
            var (ok, msg) = await Task.Run(() => tweak.ApplyFn());
            tweak.RefreshStatus();
            if (ok)
            {
                okCount++;
                if (tweak.RequiresReboot) needReboot = true;
            }
            done++;
            QuizProgressBar.Value = totalSteps > 0 ? done * 100.0 / totalSteps : 100;
            logLines.Add($"{(ok ? "✓" : "✕")} {tweak.Title} — {msg}");
            TxtQuizLiveLog.Text = string.Join("\n", logLines);
            QuizLogScroll.ScrollToEnd();
        }

        if (_quizEnableUltimatePower)
        {
            TxtQuizLiveAction.Text = "Включение схемы «Максимальная производительность» и разблокировка ядер...";
            var (ok, msg) = await Task.Run(() => PowerAndGpuService.SetUltimatePerformanceAndUnpark(true));
            done++;
            QuizProgressBar.Value = totalSteps > 0 ? done * 100.0 / totalSteps : 100;
            logLines.Add($"{(ok ? "✓" : "✕")} Питание и CPU Unpark — {msg}");
            TxtQuizLiveLog.Text = string.Join("\n", logLines);
            QuizLogScroll.ScrollToEnd();
        }

        if (_quizDisableSpooler)
        {
            TxtQuizLiveAction.Text = "Отключение службы печати (Spooler)...";
            var services = await Task.Run(WindowsServicesManager.ListServices);
            var spooler = services.FirstOrDefault(s => s.ServiceName == "Spooler");
            if (spooler != null && !spooler.IsDisabled)
            {
                var (ok, msg) = await Task.Run(() => WindowsServicesManager.ToggleService(spooler));
                logLines.Add($"{(ok ? "✓" : "✕")} {msg}");
            }
            done++;
            QuizProgressBar.Value = totalSteps > 0 ? done * 100.0 / totalSteps : 100;
            TxtQuizLiveLog.Text = string.Join("\n", logLines);
            QuizLogScroll.ScrollToEnd();
        }

        if (_quizEnableAutoGame)
        {
            _settings.AutoGameBoostEnabled = true;
            SettingsService.Save(_settings);
            SyncSettingsUi();
            done++;
            QuizProgressBar.Value = totalSteps > 0 ? done * 100.0 / totalSteps : 100;
            logLines.Add("✓ Авто-бустер при запуске игр включён");
            TxtQuizLiveLog.Text = string.Join("\n", logLines);
            QuizLogScroll.ScrollToEnd();
        }

        if (_quizRunCleanup)
        {
            TxtQuizLiveAction.Text = "Очистка временных файлов и кэша лаунчеров...";
            double freed = await Task.Run(() => OptimizerService.RunCleanup(_cleanupTargets, emptyRecycleBin: true));
            done++;
            QuizProgressBar.Value = 100;
            logLines.Add($"✓ Очистка мусора — освобождено ~{freed:0.##} МБ");
            TxtQuizLiveLog.Text = string.Join("\n", logLines);
            QuizLogScroll.ScrollToEnd();
        }

        int afterPct = OptimizerService.ComputeOptimizationPercent(_allTweaks);
        int delta = Math.Max(0, afterPct - beforePct);
        UpdateOptimizationGauges();
        RefreshLiveMetrics();
        LoadHistory();

        QuizPanelProgress.Visibility = Visibility.Collapsed;
        QuizPanelResult.Visibility = Visibility.Visible;
        QuizResultGauge.Value = afterPct;
        TxtQuizResultDelta.Text = $"+{delta}% к оптимизации";
        TxtQuizResultDetails.Text = $"Выполнено шагов: {okCount} из {_quizTweaks.Count}" + (_quizRunCleanup ? " + очистка диска" : "");

        QuizRebootBox.Visibility = needReboot ? Visibility.Visible : Visibility.Collapsed;
        BtnQuizRebootNow.Visibility = needReboot ? Visibility.Visible : Visibility.Collapsed;
        AnimateElementIn(QuizPanelResult, fromY: 14, durationMs: 260);
    }

    private void BtnCloseQuiz_Click(object sender, RoutedEventArgs e)
    {
        QuizOverlay.Visibility = Visibility.Collapsed;
    }

    private async void BtnTurboBoost_Click(object sender, RoutedEventArgs e)
    {
        BtnTurboBoost.IsEnabled = false;
        SetStatus("Активация Турбо-режима...");
        var (ok, msg) = await Task.Run(OptimizerService.TurboBoost);
        BtnTurboBoost.IsEnabled = true;
        RefreshLiveMetrics();
        SetStatus(ok ? msg : $"Ошибка: {msg}");
    }

    private async void BtnSsdTrim_Click(object sender, RoutedEventArgs e)
    {
        BtnSsdTrim.IsEnabled = false;
        SetStatus("Выполнение SSD TRIM системного диска...");
        var (ok, msg) = await Task.Run(OptimizerService.RunSsdTrim);
        BtnSsdTrim.IsEnabled = true;
        SetStatus(ok ? msg : $"Ошибка: {msg}");
    }

    private void BtnRestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = OptimizerService.RestartExplorer();
        SetStatus(ok ? msg : $"Ошибка: {msg}");
    }

    private async void BtnFlushDnsQuick_Click(object sender, RoutedEventArgs e)
    {
        var dns = _allTweaks.FirstOrDefault(t => t.Id == "flush_dns");
        if (dns == null) return;
        var res = await Task.Run(() => OptimizerService.ExecuteTweaks([dns], revert: false, createBackup: false));
        SetStatus(res.Succeeded > 0 ? "DNS-кэш Windows очищен." : "Не удалось очистить DNS-кэш.");
    }

    private void BtnCopySysInfo_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(HwSubtitleText.Text);
        SetStatus("Конфигурация ПК скопирована в буфер обмена.");
    }

    private void BtnOpenBackups_Click(object sender, RoutedEventArgs e)
    {
        System.IO.Directory.CreateDirectory(OptimizerService.BackupDir);
        Process.Start(new ProcessStartInfo("explorer.exe", OptimizerService.BackupDir) { UseShellExecute = true });
    }

    private void TweakCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border card || card.DataContext is not TweakItem item) return;

        if (_movedTweakId != null)
        {
            if (item.Id == _movedTweakId)
            {
                AnimateElementIn(card, fromY: 24, durationMs: 280, delayMs: 0, fromOpacity: 0.35);
                _movedTweakId = null;
            }
            return;
        }

        if (!_staggerTweaksOnLoad) return;

        var parent = VisualTreeHelper.GetParent(card);
        int idx = parent != null ? TweaksList.ItemContainerGenerator.IndexFromContainer(parent) : 0;
        if (idx < 0) idx = 0;
        int delay = Math.Min(idx, 10) * 12;
        AnimateElementIn(card, fromY: 10, durationMs: 160, delayMs: delay, fromOpacity: 0);
    }

    private void UpdateSelectionBar()
    {
        int count = _allTweaks.Count(t => t.IsSelected);
        BtnApplySelected.Content = $"Применить выбранное ({count})";
        if (count > 0 && ActionButtonsGroup.Visibility != Visibility.Visible)
        {
            ActionButtonsGroup.Visibility = Visibility.Visible;
            AnimateElementIn(ActionButtonsGroup, fromY: 8, durationMs: 180);
        }
        else if (count == 0)
        {
            ActionButtonsGroup.Visibility = Visibility.Collapsed;
        }
    }

    private void CatFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb)
        {
            _activeCategory = rb.Tag?.ToString() ?? "all";
            ApplyTweakFilter();
        }
    }

    private void TxtTweakSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtTweakSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyTweakFilter();
    }

    private void TweakCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressCheckReorder) return;
        if (sender is CheckBox chk && chk.DataContext is TweakItem item)
        {
            ApplyTweakFilter(animateStagger: false, movedId: item.Id);
        }
        else
        {
            UpdateSelectionBar();
        }
    }

    private void BtnSelectSafe_Click(object sender, RoutedEventArgs e)
    {
        _suppressCheckReorder = true;
        foreach (var t in _allTweaks.Where(t => t.Risk == "safe"))
            t.IsSelected = true;
        _suppressCheckReorder = false;
        ApplyTweakFilter(animateStagger: true);
        SetStatus("Выбраны все безопасные твики.");
    }

    private void BtnClearSelected_Click(object sender, RoutedEventArgs e)
    {
        _suppressCheckReorder = true;
        foreach (var t in _allTweaks) t.IsSelected = false;
        _suppressCheckReorder = false;
        ApplyTweakFilter(animateStagger: true);
    }

    private async void BtnApplySelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _allTweaks.Where(t => t.IsSelected).ToList();
        if (selected.Count == 0) return;

        BtnApplySelected.IsEnabled = false;
        bool backup = ChkAutoBackup.IsChecked == true;
        SetStatus($"Применение {selected.Count} твиков...");

        var res = await Task.Run(() => OptimizerService.ExecuteTweaks(selected, revert: false, createBackup: backup));
        _suppressCheckReorder = true;
        foreach (var t in selected) t.IsSelected = false;
        _suppressCheckReorder = false;
        ApplyTweakFilter(animateStagger: false);
        BtnApplySelected.IsEnabled = true;

        SetStatus($"Готово: применено {res.Succeeded} из {res.Total}." + (res.Succeeded < res.Total ? " Часть твиков требует запуска от имени Администратора." : ""));
        UpdateOptimizationGauges();
        ShowRebootBannerIfNeeded(res);
        LoadHistory();
    }

    private async void BtnRevertTweak_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        var item = _allTweaks.FirstOrDefault(t => t.Id == id);
        if (item == null) return;

        btn.IsEnabled = false;
        SetStatus($"Откат: {item.Title}...");
        var res = await Task.Run(() => OptimizerService.ExecuteTweaks([item], revert: true, createBackup: false));
        btn.IsEnabled = true;

        SetStatus(res.Succeeded > 0 ? $"Откат выполнен: {item.Title}" : $"Не удалось откатить: {item.Title} (проверьте права Админа)");
        UpdateOptimizationGauges();
        ShowRebootBannerIfNeeded(res);
        LoadHistory();
    }

    private async void BtnPresetApply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string presetId) return;
        var preset = _presets.FirstOrDefault(p => p.Id == presetId);
        if (preset == null) return;

        btn.IsEnabled = false;
        var items = _allTweaks.Where(t => preset.TweakIds.Contains(t.Id)).ToList();
        SetStatus($"Применение профиля «{preset.Title}» ({items.Count} твиков)...");

        var res = await Task.Run(() => OptimizerService.ExecuteTweaks(items, revert: false, createBackup: true));
        btn.IsEnabled = true;

        SetStatus($"Профиль «{preset.Title}»: применено {res.Succeeded} из {res.Total}.");
        UpdateOptimizationGauges();
        ShowRebootBannerIfNeeded(res);
        RefreshLiveMetrics();
        LoadHistory();
    }

    private void BtnPresetPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string presetId) return;
        var preset = _presets.FirstOrDefault(p => p.Id == presetId);
        if (preset == null) return;

        _suppressCheckReorder = true;
        foreach (var t in _allTweaks)
            t.IsSelected = preset.TweakIds.Contains(t.Id);
        _suppressCheckReorder = false;

        NavTweaks.IsChecked = true;
        ApplyTweakFilter(animateStagger: true);
        SetStatus($"Загружен профиль «{preset.Title}» — проверьте галочки и нажмите «Применить выбранное».");
    }

    // --- RAM Trim & Cleanup ---
    private async void BtnTrimRam_Click(object sender, RoutedEventArgs e)
    {
        BtnTrimRam.IsEnabled = false;
        SetStatus("Освобождение оперативной памяти...");
        var (ok, msg) = await Task.Run(OptimizerService.TrimWorkingSets);
        BtnTrimRam.IsEnabled = true;
        RefreshLiveMetrics();
        SetStatus(ok ? msg : $"Ошибка: {msg}");
    }

    private async Task RescanCleanupAsync()
    {
        BtnRescanCleanup.IsEnabled = false;
        SetStatus("Сканирование временных папок...");
        await Task.Run(() => OptimizerService.ScanCleanupTargets(_cleanupTargets));
        BtnRescanCleanup.IsEnabled = true;
        double total = _cleanupTargets.Sum(t => t.SizeMb);
        SetStatus($"Сканирование завершено: найдено ~{total:0.##} МБ мусора.");
    }

    private async void BtnRescanCleanup_Click(object sender, RoutedEventArgs e) => await RescanCleanupAsync();

    private async void BtnRunCleanup_Click(object sender, RoutedEventArgs e)
    {
        var selected = _cleanupTargets.Where(t => t.IsSelected).ToList();
        bool emptyBin = ChkRecycleBin.IsChecked == true;
        if (selected.Count == 0 && !emptyBin)
        {
            SetStatus("Выберите хотя бы одну цель для очистки.");
            return;
        }

        BtnRunCleanup.IsEnabled = false;
        SetStatus("Очистка диска...");
        double freed = await Task.Run(() => OptimizerService.RunCleanup(selected, emptyBin));
        await RescanCleanupAsync();
        BtnRunCleanup.IsEnabled = true;
        RefreshLiveMetrics();
        LoadHistory();
        SetStatus($"Очистка завершена! Освобождено ~{freed:0.##} МБ.");
    }

    // --- Startup ---
    private void LoadStartup()
    {
        StartupList.ItemsSource = OptimizerService.ListStartupEntries();
    }

    private void BtnRefreshStartup_Click(object sender, RoutedEventArgs e)
    {
        LoadStartup();
        SetStatus("Список автозагрузки обновлён.");
    }

    private void BtnToggleStartup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not StartupEntry entry) return;
        var (ok, msg) = OptimizerService.ToggleStartupEntry(entry);
        SetStatus(ok ? msg : $"Ошибка: {msg} (возможны права Администратора)");
        LoadStartup();
    }

    // --- History, Backups & Admin ---
    private void LoadHistory()
    {
        var items = OptimizerService.GetHistory();
        HistoryList.ItemsSource = items;
        EmptyHistoryText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnRefreshHistory_Click(object sender, RoutedEventArgs e)
    {
        LoadHistory();
        SetStatus("Журнал обновлён.");
    }

    private async void BtnBackupReg_Click(object sender, RoutedEventArgs e)
    {
        BtnBackupReg.IsEnabled = false;
        var (ok, msg) = await Task.Run(OptimizerService.CreateRegistryBackup);
        BtnBackupReg.IsEnabled = true;
        SetStatus(msg);
        MessageBox.Show(msg, ok ? "Бэкап реестра" : "Ошибка", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void BtnRestorePoint_Click(object sender, RoutedEventArgs e)
    {
        BtnRestorePoint.IsEnabled = false;
        SetStatus("Создание точки восстановления Windows (может занять 10–20 сек)...");
        var (ok, msg) = await Task.Run(OptimizerService.CreateRestorePoint);
        BtnRestorePoint.IsEnabled = true;
        SetStatus(msg);
        MessageBox.Show(msg, ok ? "Точка восстановления" : "Ошибка", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnRelaunchAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return;
            Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            Application.Current.Shutdown();
        }
        catch
        {
            SetStatus("Запуск от имени администратора отменён пользователем.");
        }
    }

    // --- Reboot Controls ---
    private void BtnRebootNow_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Сохраните все открытые документы. Перезагрузить компьютер прямо сейчас?",
            "Перезагрузка ПК",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question
        );
        if (confirm == MessageBoxResult.Yes)
        {
            OptimizerService.RebootNow();
        }
    }

    private void BtnRebootLater_Click(object sender, RoutedEventArgs e)
    {
        RebootBanner.Visibility = Visibility.Collapsed;
        if (_pendingReboot)
            SetStatus("Перезагрузка отложена. Не забудьте перезагрузить ПК позже для полного эффекта.");
    }

    // --- v1.4.0: Tray, Hotkey, Auto-RAM & Auto Game Mode ---
    private void InitTrayIcon()
    {
        try
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть OptiCore", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
            menu.Items.Add("Освободить ОЗУ сейчас", null, async (_, _) =>
            {
                var (ok, msg) = await Task.Run(OptimizerService.TrimWorkingSets);
                Dispatcher.Invoke(() =>
                {
                    RefreshLiveMetrics();
                    if (ok)
                    {
                        SetStatus(msg);
                        _trayIcon?.ShowBalloonTip(2000, "OptiCore", msg, Forms.ToolTipIcon.Info);
                    }
                });
            });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(() =>
            {
                _forceExit = true;
                Close();
            }));

            Drawing.Icon? appIcon = null;
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                appIcon = Drawing.Icon.ExtractAssociatedIcon(exe);

            _trayIcon = new Forms.NotifyIcon
            {
                Icon = appIcon ?? Drawing.SystemIcons.Application,
                Text = "OptiCore — Native PC Optimizer",
                Visible = true,
                ContextMenuStrip = menu,
            };
            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        }
        catch { }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void BtnMinimizeToTrayNow_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _trayIcon?.ShowBalloonTip(2000, "OptiCore", "Работаю в трее. Сброс ОЗУ: Ctrl + Alt + M", Forms.ToolTipIcon.Info);
    }

    private void ApplyHotkeyRegistration()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        UnregisterHotKey(hwnd, HotkeyTrimId);
        if (_settings.HotkeyTrimEnabled)
            RegisterHotKey(hwnd, HotkeyTrimId, 0x0003, 0x4D); // Ctrl+Alt+M
    }

    private async Task TriggerHotkeyTrimAsync()
    {
        var (ok, msg) = await Task.Run(OptimizerService.TrimWorkingSets);
        RefreshLiveMetrics();
        if (ok)
        {
            SetStatus($"Хоткей Ctrl+Alt+M: {msg}");
            if (!IsVisible)
                _trayIcon?.ShowBalloonTip(2000, "OptiCore (ОЗУ)", msg, Forms.ToolTipIcon.Info);
        }
    }

    private async Task BackgroundMonitorTickAsync()
    {
        if (_settings.AutoTrimRamEnabled && (DateTime.UtcNow - _lastAutoTrimUtc).TotalSeconds >= 60)
        {
            var m = TelemetryService.GetLiveMetrics();
            if (m.RamPercent >= _settings.AutoTrimRamThresholdPct)
            {
                _lastAutoTrimUtc = DateTime.UtcNow;
                var (ok, msg) = await Task.Run(OptimizerService.TrimWorkingSets);
                if (ok)
                {
                    SetStatus($"Автосброс ОЗУ (>{_settings.AutoTrimRamThresholdPct}%): {msg}");
                    if (!IsVisible)
                        _trayIcon?.ShowBalloonTip(2000, "OptiCore — Автосброс ОЗУ", msg, Forms.ToolTipIcon.Info);
                }
            }
        }

        if (!_settings.AutoGameBoostEnabled)
        {
            if (_activeGamePid != null)
            {
                _activeGamePid = null;
                TxtAutoGameStatus.Text = "Авто-бустер выключен.";
            }
            return;
        }

        await Task.Run(() =>
        {
            var gameNames = new HashSet<string>(
                _settings.MonitoredGames.Select(g => System.IO.Path.GetFileNameWithoutExtension(g).ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);

            Process? foundGame = null;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (gameNames.Contains(p.ProcessName.ToLowerInvariant()))
                    {
                        foundGame = p;
                        break;
                    }
                }
                catch { }
            }

            if (foundGame != null)
            {
                if (_activeGamePid != foundGame.Id)
                {
                    _activeGamePid = foundGame.Id;
                    try { foundGame.PriorityClass = ProcessPriorityClass.High; } catch { }
                    OptimizerService.TrimWorkingSets();
                    if (_settings.AutoGameSwitchPower && !PowerAndGpuService.IsUltimatePerformanceActive())
                    {
                        _prevPowerPlanGuid = PowerAndGpuService.GetActiveSchemeGuid();
                        PowerAndGpuService.SetUltimatePerformanceAndUnpark(true);
                    }
                    string gameLabel = foundGame.ProcessName;
                    Dispatcher.Invoke(() =>
                    {
                        TxtAutoGameStatus.Text = $"Активен буст для игры: {gameLabel}.exe (High Priority + RAM)";
                        SetStatus($"Auto Game Mode: буст активирован для {gameLabel}.exe");
                    });
                }
            }
            else if (_activeGamePid != null)
            {
                _activeGamePid = null;
                if (_settings.AutoGameSwitchPower && !string.IsNullOrEmpty(_prevPowerPlanGuid))
                {
                    PowerAndGpuService.SetUltimatePerformanceAndUnpark(false);
                    _prevPowerPlanGuid = null;
                }
                Dispatcher.Invoke(() =>
                {
                    TxtAutoGameStatus.Text = "Ожидание запуска игры из списка...";
                    SetStatus("Auto Game Mode: игра закрыта, режим восстановлен.");
                });
            }
        });
    }

    // --- v1.4.0: Gaming, GPU, Power, Benchmark & WinSxS ---
    private void RefreshGamingPanelUi()
    {
        bool hasNv = _gpuInfo?.HasNvidia == true;
        CardNvidiaBoost.Visibility = hasNv ? Visibility.Visible : Visibility.Collapsed;
        if (hasNv)
        {
            bool nvApplied = PowerAndGpuService.IsNvidiaFpsBoostApplied();
            TxtNvidiaStatus.Text = nvApplied ? "Оптимизирован под макс. FPS" : "Стандартный профиль";
        }

        bool ult = PowerAndGpuService.IsUltimatePerformanceActive();
        TxtPowerStatus.Text = ult ? "Активна: Максимальная производительность" : $"Текущая: {TelemetryService.GetActivePowerPlan()}";
        TxtMonitoredGamesList.Text = string.Join(", ", _settings.MonitoredGames);
        RefreshSelectedGameProfileUi();
    }

    private string _selectedGameProfileId = "rust";
    private List<RustCommandOption>? _rustCommandOptions;

    private void GameProfilePill_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        _selectedGameProfileId = rb.Tag?.ToString() ?? "rust";
        RefreshSelectedGameProfileUi();
    }

    private void RefreshSelectedGameProfileUi()
    {
        string? detected = GameProfilesService.DetectGameDirectory(_selectedGameProfileId);
        TxtGameProfileDir.Text = detected ?? "";
        TxtGameLaunchOpts.Text = GameProfilesService.GetSteamLaunchOptions(_selectedGameProfileId);

        bool isRust = _selectedGameProfileId == "rust";
        PanelRustConstructor.Visibility = isRust ? Visibility.Visible : Visibility.Collapsed;
        BtnOpenGameCfg.Visibility = isRust ? Visibility.Visible : Visibility.Collapsed;
        if (isRust && _rustCommandOptions == null)
        {
            _rustCommandOptions = GameProfilesService.CreateRustCommandOptions();
            RustCommandsList.ItemsSource = _rustCommandOptions;
        }

        TxtGameProfileDetails.Text = _selectedGameProfileId switch
        {
            "rust" => "Настройте команды Rust ниже (все изменения записываются в cfg\\client.cfg с авто-бэкапом + High Perf GPU в Windows):",
            "cs2" => "CS2 (autoexec.cfg): добавит engine_low_latency_sleep_after_client_tick 1 для снижения задержки ввода, отключит лишние трассеры от 1-го лица и закрепит High Performance GPU в Windows.",
            "gta5" => "GTA V (commandline.txt): снизит нагрузку на CPU в городе (-pedDensity 0.5, -vehicleDensity 0.5) без мыла и ухудшения текстур, добавит высокий приоритет и High Performance GPU в Windows.",
            _ => "",
        };
    }

    private void BtnBrowseGameDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Выберите корневую папку с игрой",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            TxtGameProfileDir.Text = dlg.SelectedPath;
        }
    }

    private void BtnCopyLaunchOpts_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtGameLaunchOpts.Text)) return;
        Clipboard.SetText(TxtGameLaunchOpts.Text);
        SetStatus("Параметры запуска Steam скопированы в буфер обмена.");
    }

    private async void BtnApplyGameProfile_Click(object sender, RoutedEventArgs e)
    {
        string dir = TxtGameProfileDir.Text.Trim();
        string customRust = TxtRustCustomCommands.Text;
        BtnApplyGameProfile.IsEnabled = false;

        var (ok, msg) = _selectedGameProfileId == "rust"
            ? await Task.Run(() => GameProfilesService.ApplyRustProfile(dir, _rustCommandOptions ?? [], customRust))
            : await Task.Run(() => GameProfilesService.ApplyProfile(_selectedGameProfileId, dir));

        BtnApplyGameProfile.IsEnabled = true;
        SetStatus(msg);
        if (!ok) MessageBox.Show(msg, "Игровой профиль", MessageBoxButton.OK, MessageBoxImage.Warning);
        else MessageBox.Show($"{msg}\n\nПри желании вставьте параметры запуска в Steam (кнопка «Копировать запуск»).", "Профиль применён", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void BtnRevertGameProfile_Click(object sender, RoutedEventArgs e)
    {
        string dir = TxtGameProfileDir.Text.Trim();
        BtnRevertGameProfile.IsEnabled = false;
        var (ok, msg) = await Task.Run(() => GameProfilesService.RevertProfile(_selectedGameProfileId, dir));
        BtnRevertGameProfile.IsEnabled = true;
        SetStatus(msg);
        MessageBox.Show(msg, ok ? "Откат профиля" : "Ошибка", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnOpenGameCfg_Click(object sender, RoutedEventArgs e)
    {
        string dir = TxtGameProfileDir.Text.Trim();
        string cfg = System.IO.Path.Combine(dir, "cfg", "client.cfg");
        if (!System.IO.File.Exists(cfg))
        {
            MessageBox.Show("Файл client.cfg ещё не найден. Сначала укажите папку Rust и примените профиль.", "Rust Config", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo("notepad.exe", $"\"{cfg}\"") { UseShellExecute = true });
    }

    private async void BtnBenchBefore_Click(object sender, RoutedEventArgs e)
    {
        BtnBenchBefore.IsEnabled = false;
        BtnBenchAfter.IsEnabled = false;
        SetStatus("Выполняется замер отклика ПК (ДО)...");
        _benchBefore = await BenchmarkService.RunBenchmarkAsync();
        TxtBenchTimer.Text = $"{_benchBefore.TimerResolutionMs:0.##} мс";
        TxtBenchRam.Text = $"{_benchBefore.RamBandwidthMbSec:0} МБ/с";
        TxtBenchDisk.Text = $"{_benchBefore.DiskIoMs:0.#} мс";
        TxtBenchFreeRam.Text = $"{_benchBefore.FreeRamGb:0.##} ГБ";
        TxtBenchDeltaSummary.Text = $"Снимок ДО сохранён ({_benchBefore.Timestamp:HH:mm:ss}, процессов: {_benchBefore.ProcessCount}). Примените оптимизацию и нажмите «Замер ПОСЛЕ».";
        BtnBenchBefore.IsEnabled = true;
        BtnBenchAfter.IsEnabled = true;
        SetStatus("Замер ДО завершён.");
    }

    private async void BtnBenchAfter_Click(object sender, RoutedEventArgs e)
    {
        BtnBenchBefore.IsEnabled = false;
        BtnBenchAfter.IsEnabled = false;
        SetStatus("Выполняется замер отклика ПК (ПОСЛЕ)...");
        var after = await BenchmarkService.RunBenchmarkAsync();

        if (_benchBefore == null)
        {
            TxtBenchTimer.Text = $"{after.TimerResolutionMs:0.##} мс";
            TxtBenchRam.Text = $"{after.RamBandwidthMbSec:0} МБ/с";
            TxtBenchDisk.Text = $"{after.DiskIoMs:0.#} мс";
            TxtBenchFreeRam.Text = $"{after.FreeRamGb:0.##} ГБ";
            TxtBenchDeltaSummary.Text = $"Текущий замер: процессов {after.ProcessCount}. Для сравнения сначала нажмите «Замер ДО».";
        }
        else
        {
            TxtBenchTimer.Text = $"{_benchBefore.TimerResolutionMs:0.##} → {after.TimerResolutionMs:0.##} мс";
            TxtBenchRam.Text = $"{_benchBefore.RamBandwidthMbSec:0} → {after.RamBandwidthMbSec:0} МБ/с";
            TxtBenchDisk.Text = $"{_benchBefore.DiskIoMs:0.#} → {after.DiskIoMs:0.#} мс";
            TxtBenchFreeRam.Text = $"{_benchBefore.FreeRamGb:0.##} → {after.FreeRamGb:0.##} ГБ";

            double ramDiff = after.FreeRamGb - _benchBefore.FreeRamGb;
            int procDiff = _benchBefore.ProcessCount - after.ProcessCount;
            TxtBenchDeltaSummary.Text = $"Сравнение ДО → ПОСЛЕ: свободно ОЗУ {(ramDiff >= 0 ? "+" : "")}{ramDiff:0.##} ГБ • процессов {(procDiff >= 0 ? $"-{procDiff}" : $"+{-procDiff}")}.";
        }

        BtnBenchBefore.IsEnabled = true;
        BtnBenchAfter.IsEnabled = true;
        SetStatus("Замер ПОСЛЕ завершён.");
    }

    private void ShowRebootBanner(string reason)
    {
        _pendingReboot = true;
        RebootReasonText.Text = reason;
        if (RebootBanner.Visibility != Visibility.Visible)
        {
            RebootBanner.Visibility = Visibility.Visible;
            AnimateElementIn(RebootBanner, fromY: -10, durationMs: 240);
        }
    }

    private async void BtnNvidiaBoost_Click(object sender, RoutedEventArgs e)
    {
        BtnNvidiaBoost.IsEnabled = false;
        var (ok, msg) = await Task.Run(() => PowerAndGpuService.ApplyNvidiaFpsBoost(revert: false));
        BtnNvidiaBoost.IsEnabled = true;
        SetStatus(msg);
        RefreshGamingPanelUi();
        if (ok) ShowRebootBanner("Для полного вступления настроек драйвера NVIDIA в силу рекомендуется перезагрузка ПК.");
        else MessageBox.Show(msg, "NVIDIA", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void BtnNvidiaRevert_Click(object sender, RoutedEventArgs e)
    {
        BtnNvidiaRevert.IsEnabled = false;
        var (ok, msg) = await Task.Run(() => PowerAndGpuService.ApplyNvidiaFpsBoost(revert: true));
        BtnNvidiaRevert.IsEnabled = true;
        SetStatus(msg);
        RefreshGamingPanelUi();
        if (ok) ShowRebootBanner("Настройки NVIDIA сброшены. Перезагрузите ПК для полного применения.");
    }

    private async void BtnPowerUltimate_Click(object sender, RoutedEventArgs e)
    {
        BtnPowerUltimate.IsEnabled = false;
        var (_, msg) = await Task.Run(() => PowerAndGpuService.SetUltimatePerformanceAndUnpark(true));
        BtnPowerUltimate.IsEnabled = true;
        SetStatus(msg);
        RefreshGamingPanelUi();
    }

    private async void BtnPowerBalanced_Click(object sender, RoutedEventArgs e)
    {
        BtnPowerBalanced.IsEnabled = false;
        var (_, msg) = await Task.Run(() => PowerAndGpuService.SetUltimatePerformanceAndUnpark(false));
        BtnPowerBalanced.IsEnabled = true;
        SetStatus(msg);
        RefreshGamingPanelUi();
    }

    private void AutoGameControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi || !IsLoaded) return;
        _settings.AutoGameBoostEnabled = ChkAutoGameBoost.IsChecked == true;
        _settings.AutoGameSwitchPower = ChkAutoGamePower.IsChecked == true;
        SettingsService.Save(_settings);
        TxtAutoGameStatus.Text = _settings.AutoGameBoostEnabled
            ? "Ожидание запуска игры из списка..."
            : "Авто-бустер выключен.";
        SetStatus("Настройки авто-бустера игр сохранены.");
    }

    private void BtnAddGameExe_Click(object sender, RoutedEventArgs e)
    {
        string raw = (TxtGameExeInput.Text ?? "").Trim();
        if (string.IsNullOrEmpty(raw)) return;
        if (!raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) raw += ".exe";
        if (!_settings.MonitoredGames.Contains(raw, StringComparer.OrdinalIgnoreCase))
        {
            _settings.MonitoredGames.Add(raw);
            SettingsService.Save(_settings);
            TxtMonitoredGamesList.Text = string.Join(", ", _settings.MonitoredGames);
            SetStatus($"Игра {raw} добавлена в авто-бустер.");
        }
        TxtGameExeInput.Text = "";
    }

    private async void BtnWinSxSCleanup_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Запустить глубокую очистку хранилища компонентов Windows (DISM /StartComponentCleanup)? Это может занять 1–3 минуты.",
            "Очистка WinSxS",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        BtnWinSxSCleanup.IsEnabled = false;
        SetStatus("Выполняется глубокая очистка WinSxS (DISM)...");
        var (ok, msg) = await Task.Run(OptimizerService.RunWinSxSCleanup);
        BtnWinSxSCleanup.IsEnabled = true;
        SetStatus(msg);
        RefreshLiveMetrics();
        MessageBox.Show(msg, ok ? "Очистка WinSxS" : "Ошибка", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // --- v1.4.0: Simple Services Manager ---
    private async Task LoadServicesAsync()
    {
        SetStatus("Чтение статуса фоновых служб...");
        var list = await Task.Run(WindowsServicesManager.ListServices);
        ServicesList.ItemsSource = list;
        SetStatus($"Загружено служб: {list.Count}");
    }

    private void BtnRefreshServices_Click(object sender, RoutedEventArgs e) => _ = LoadServicesAsync();

    private async void BtnToggleService_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ServiceEntryInfo entry) return;
        btn.IsEnabled = false;
        var (ok, msg) = await Task.Run(() => WindowsServicesManager.ToggleService(entry));
        btn.IsEnabled = true;
        SetStatus(msg);
        if (!ok) MessageBox.Show(msg, "Службы Windows", MessageBoxButton.OK, MessageBoxImage.Warning);
        await LoadServicesAsync();
    }

    // --- v1.4.1: Lightweight Winter Snow Overlay ---
    private void UpdateSnowState()
    {
        if (!_settings.WinterSnowEnabled)
        {
            _snowTimer?.Stop();
            SnowCanvas.Visibility = Visibility.Collapsed;
            return;
        }

        SnowCanvas.Visibility = Visibility.Visible;

        if (_snowflakes.Count == 0)
        {
            double w = ActualWidth > 100 ? ActualWidth : 1240;
            double h = ActualHeight > 100 ? ActualHeight : 820;
            var snowBrush1 = new SolidColorBrush(Color.FromRgb(224, 242, 254));
            var snowBrush2 = new SolidColorBrush(Color.FromRgb(255, 255, 255));
            snowBrush1.Freeze();
            snowBrush2.Freeze();

            for (int i = 0; i < 52; i++)
            {
                double size = 2.5 + _snowRng.NextDouble() * 4.2;
                double op = 0.25 + _snowRng.NextDouble() * 0.60;
                var dot = new System.Windows.Shapes.Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = (i % 2 == 0) ? snowBrush1 : snowBrush2,
                    Opacity = op,
                };
                var sf = new Snowflake
                {
                    Dot = dot,
                    X = _snowRng.NextDouble() * w,
                    Y = _snowRng.NextDouble() * h,
                    SpeedY = 0.8 + _snowRng.NextDouble() * 1.9,
                    SwayAmp = 0.35 + _snowRng.NextDouble() * 0.75,
                    SwayPhase = _snowRng.NextDouble() * Math.PI * 2,
                    SwaySpeed = 0.03 + _snowRng.NextDouble() * 0.04,
                    BaseOpacity = op,
                };
                Canvas.SetLeft(dot, sf.X);
                Canvas.SetTop(dot, sf.Y);
                SnowCanvas.Children.Add(dot);
                _snowflakes.Add(sf);
            }
        }

        if (_snowTimer == null)
        {
            _snowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _snowTimer.Tick += SnowTimer_Tick;
        }
        if (!_snowTimer.IsEnabled)
            _snowTimer.Start();
    }

    private void SnowTimer_Tick(object? sender, EventArgs e)
    {
        double w = SnowCanvas.ActualWidth > 50 ? SnowCanvas.ActualWidth : ActualWidth;
        double h = SnowCanvas.ActualHeight > 50 ? SnowCanvas.ActualHeight : ActualHeight;
        if (w <= 0 || h <= 0) return;

        foreach (var sf in _snowflakes)
        {
            sf.Y += sf.SpeedY;
            sf.SwayPhase += sf.SwaySpeed;
            sf.X += Math.Sin(sf.SwayPhase) * sf.SwayAmp;

            if (sf.Y > h + 8)
            {
                sf.Y = -8;
                sf.X = _snowRng.NextDouble() * w;
            }
            if (sf.X < -8) sf.X = w + 6;
            else if (sf.X > w + 8) sf.X = -6;

            // Gentle melt/fade near bottom edge
            double bottomFade = sf.Y > h - 55 ? Math.Clamp((h - sf.Y) / 55.0, 0.0, 1.0) : 1.0;
            sf.Dot.Opacity = sf.BaseOpacity * bottomFade;
            Canvas.SetLeft(sf.Dot, sf.X);
            Canvas.SetTop(sf.Dot, sf.Y);
        }
    }
}
