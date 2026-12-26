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

namespace OptiCore;

public partial class MainWindow : Window
{
    private readonly List<TweakItem> _allTweaks;
    private readonly List<PresetSpec> _presets;
    private readonly List<CleanupTarget> _cleanupTargets;
    private List<BloatAppItem> _bloatApps = [];
    private readonly DispatcherTimer _metricsTimer;
    private AppSettings _settings;
    private UpdateInfo? _pendingUpdate;
    private bool _loadingSettingsUi;
    private string _activeCategory = "all";
    private bool _pendingReboot;
    private bool _suppressCheckReorder;
    private bool _staggerTweaksOnLoad = true;
    private string? _movedTweakId;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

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

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var hw = await Task.Run(TelemetryService.GetHardwareSummary);
        HwSubtitleText.Text = $"{hw.OsName} • {hw.CpuName} ({hw.CpuCores} ядер) • {hw.GpuName} • Питание: {hw.PowerPlan}";
        TxtCpuMeta.Text = $"{hw.CpuCores} логических потоков";
        UpdateAdminBadge(hw.IsAdmin);

        RefreshLiveMetrics();
        UpdateOptimizationGauges();
        _metricsTimer.Start();
        ApplyTweakFilter();
        LoadStartup();
        LoadHistory();
        SyncSettingsUi();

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
                _ = ShowWhatsNewAsync();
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

        ThemeCrimson.IsChecked = _settings.AccentTheme == "crimson";
        ThemeOrange.IsChecked = _settings.AccentTheme == "orange";
        ThemeEmerald.IsChecked = _settings.AccentTheme == "emerald";
        ThemeMonochrome.IsChecked = _settings.AccentTheme == "monochrome";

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
        SettingsService.ApplyAccentTheme(_settings.AccentTheme);
        SettingsService.Save(_settings);
        RefreshLiveMetrics();
        SetStatus("Цветовая тема обновлена.");
    }

    private void FirstThemePill_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        string key = rb.Tag?.ToString() ?? "crimson";
        _settings.AccentTheme = key;
        SettingsService.ApplyAccentTheme(key);
    }

    private void SettingsControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi || !IsLoaded) return;
        _settings.AnimationsEnabled = SetChkAnimations.IsChecked == true;
        _settings.AutoBackupRegistry = SetChkAutoBackup.IsChecked == true;
        _settings.TrimRamOnStartup = SetChkTrimOnStartup.IsChecked == true;
        ChkAutoBackup.IsChecked = _settings.AutoBackupRegistry;
        SettingsService.Save(_settings);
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
            "cleanup" => "Очистка диска и освобождение ОЗУ",
            "debloat" => "Удаление встроенных приложений",
            "startup" => "Менеджер автозагрузки",
            "history" => "Бэкап и журнал операций",
            "settings" => "Настройки приложения",
            _ => "Обзор системы и быстрые пресеты"
        };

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

    // --- Interactive Optimization Quiz ---
    private sealed record QuizQuestion(string Text, string Hint, string YesLabel, string NoLabel);

    private static readonly QuizQuestion[] QuizQuestions =
    [
        new("Ты играешь в игры на этом ПК?", "Включим игровой режим, приоритет видеокарты и процессора, а также уберём задержки сети и мыши.", "Да, играю", "Нет, только работа и браузер"),
        new("Пользуешься ли ты поиском файлов в меню «Пуск»?", "Если не пользуешься — отключим фоновую индексацию диска, чтобы она не грузила процессор и диск.", "Да, нужен", "Нет, почти не пользуюсь"),
        new("Нужны ли тебе виджеты новостей, погоды и панель Xbox?", "Эти сервисы постоянно сидят в памяти. Если они не нужны — отключим их.", "Оставь", "Убери лишнее"),
        new("Пользуешься ли ты спящим режимом (гибернацией)?", "Если всегда выключаешь ПК, отключение гибернации освободит несколько гигабайт на системном диске.", "Да, пользуюсь", "Нет, всегда выключаю ПК"),
        new("Отключить фоновую работу браузеров Edge и Chrome?", "Браузеры любят оставаться в памяти даже после закрытия. Отключение сэкономит до 500–800 МБ ОЗУ.", "Да, отключи фон", "Нет, оставь"),
        new("Очистить временные файлы, кэш обновлений и кэш Steam / Discord / Epic?", "Безопасно удалит накопившийся мусор и кэш шейдеров, освободив место на диске.", "Да, очистить мусор", "Не нужно"),
    ];

    private int _quizIndex;
    private readonly bool[] _quizAnswers = new bool[6];
    private List<TweakItem> _quizTweaks = [];
    private bool _quizRunCleanup;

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
            "power_high_perf",
            "fast_menus",
            "disable_bg_apps",
            "visual_fx_perf",
            "disable_transparency",
            "disable_tips",
            "disable_telemetry",
            "privacy_ads_search",
            "disable_wer",
            "ssd_lastaccess_off",
            "fast_shutdown",
            "trim_ram_now",
        };

        // Q0: Gaming?
        if (_quizAnswers[0])
        {
            ids.Add("enable_game_mode");
            ids.Add("enable_hags");
            ids.Add("mmcss_gaming");
            ids.Add("raw_mouse_input");
            ids.Add("net_throttling_off");
            ids.Add("nagle_off");
            ids.Add("timer_bcdedit");
            ids.Add("usb_net_power_off");
            ids.Add("disable_sticky_keys");
        }
        // Q1: Uses Windows Search? (No -> disable WSearch & SysMain)
        if (!_quizAnswers[1])
        {
            ids.Add("disable_wsearch");
            ids.Add("disable_sysmain");
        }
        // Q2: Keep Widgets/Xbox? (No -> disable)
        if (!_quizAnswers[2])
        {
            ids.Add("disable_gamedvr");
            ids.Add("disable_widgets_news");
        }
        // Q3: Uses Hibernation? (No -> disable)
        if (!_quizAnswers[3])
        {
            ids.Add("disable_hibernation");
        }
        // Q4: Disable Browser background? (Yes -> disable)
        if (_quizAnswers[4])
        {
            ids.Add("browser_bg_off");
        }
        // Q5: Cleanup?
        _quizRunCleanup = _quizAnswers[5];

        _quizTweaks = _allTweaks.Where(t => ids.Contains(t.Id)).ToList();
        var lines = _quizTweaks.Select(t => $"• {t.Title}").ToList();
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
        int totalSteps = _quizTweaks.Count + (_quizRunCleanup ? 1 : 0);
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
}
