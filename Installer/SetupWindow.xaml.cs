using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace OptiCoreSetup;

public partial class SetupWindow : Window
{
    private readonly string _installDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OptiCore"
    );
    private CancellationTokenSource? _cts;
    private string _selectedTheme = "crimson";
    private bool _hasDotNet8;
    private bool _isAlreadyInstalled;

    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    public SetupWindow()
    {
        InitializeComponent();
        TxtInstallPath.Text = _installDir;
        Loaded += SetupWindow_Loaded;
    }

    private void SetupWindow_Loaded(object sender, RoutedEventArgs e)
    {
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = Ease });

        _hasDotNet8 = CheckDotNet8DesktopRuntime();
        _isAlreadyInstalled = File.Exists(Path.Combine(_installDir, "OptiCore.exe"));

        if (_isAlreadyInstalled)
        {
            BtnInstall.Content = "Обновить";
            HeroSubtitle.Text = "Обновление установленной версии";
        }

        if (_hasDotNet8)
        {
            TxtRuntimeStatus.Text = _isAlreadyInstalled
                ? "✓ OptiCore уже установлен. Нажмите «Обновить» для обновления."
                : "✓ .NET 8 Desktop Runtime найден. Готово к установке.";
            TxtRuntimeStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
        }
        else
        {
            TxtRuntimeStatus.Text = "⚠ Не найден .NET 8 Desktop Runtime — установщик автоматически скачает и установит его.";
            TxtRuntimeStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
        }
    }

    private static bool CheckDotNet8DesktopRuntime()
    {
        try
        {
            string[] dirs =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.WindowsDesktop.App"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet", "shared", "Microsoft.WindowsDesktop.App"),
            };
            foreach (var dir in dirs)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    if (Path.GetFileName(sub).StartsWith("8.", StringComparison.Ordinal))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private async void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = Ease });
        await Task.Delay(160);
        Close();
    }

    private void BtnCancelInstall_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        PanelStep2.Visibility = Visibility.Collapsed;
        PanelStep1.Visibility = Visibility.Visible;
    }

    private void SetProgress(double target, string status)
    {
        TxtInstallStatus.Text = status;
        TxtPercent.Text = $"{(int)target}%";
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(260)) { EasingFunction = Ease };
        InstallProgress.BeginAnimation(ProgressBar.ValueProperty, anim);
    }

    private async void BtnInstall_Click(object sender, RoutedEventArgs e)
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        PanelStep1.Visibility = Visibility.Collapsed;
        PanelStep2.Visibility = Visibility.Visible;
        PanelStep2.Opacity = 0;
        PanelStep2.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = Ease });

        try
        {
            SetProgress(12, "Проверка библиотек (.NET 8 Desktop Runtime)...");
            await Task.Delay(350, ct);

            if (!_hasDotNet8)
            {
                var ask = MessageBox.Show(
                    "Для работы OptiCore требуется .NET 8 Desktop Runtime. Скачать и установить его сейчас автоматически?",
                    "Требуется библиотека",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information
                );
                if (ask != MessageBoxResult.Yes)
                {
                    BtnCancelInstall_Click(this, new RoutedEventArgs());
                    return;
                }

                SetProgress(25, "Скачивание .NET 8 Desktop Runtime...");
                string runtimeExe = Path.Combine(Path.GetTempPath(), "windowsdesktop-runtime-8-win-x64.exe");
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                using (var wc = new WebClient())
                {
                    await wc.DownloadFileTaskAsync("https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe", runtimeExe);
                    ct.ThrowIfCancellationRequested();
                }

                SetProgress(48, "Установка .NET 8 Desktop Runtime...");
                var p = Process.Start(new ProcessStartInfo(runtimeExe, "/install /quiet /norestart")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                });
                if (p != null)
                {
                    await Task.Run(() => p.WaitForExit(), ct);
                }
                try { File.Delete(runtimeExe); } catch { }
            }

            SetProgress(70, _isAlreadyInstalled ? "Обновление OptiCore.exe..." : "Распаковка OptiCore.exe...");
            foreach (var proc in Process.GetProcessesByName("OptiCore"))
            {
                try { proc.Kill(); proc.WaitForExit(2000); } catch { }
            }
            Directory.CreateDirectory(_installDir);
            string targetExe = Path.Combine(_installDir, "OptiCore.exe");
            ExtractPayloadExe(targetExe);
            await Task.Delay(400, ct);

            SetProgress(92, "Подготовка конфигурации...");
            await Task.Delay(350, ct);

            SetProgress(100, _isAlreadyInstalled ? "Обновление завершено!" : "Установка завершена!");
            await Task.Delay(350, ct);

            if (_isAlreadyInstalled)
            {
                if (File.Exists(targetExe))
                    Process.Start(new ProcessStartInfo(targetExe) { UseShellExecute = true });

                BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = Ease });
                await Task.Delay(180);
                Close();
                return;
            }

            await TransitionStep2ToStep3Async();
        }
        catch (OperationCanceledException)
        {
            TxtInstallStatus.Text = "Установка отменена.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Ошибка установки: {ex.Message}", "OptiCore Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            BtnCancelInstall_Click(this, new RoutedEventArgs());
        }
    }

    private void ExtractPayloadExe(string targetPath)
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resName = null;
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (name.EndsWith("OptiCore.exe", StringComparison.OrdinalIgnoreCase))
            {
                resName = name;
                break;
            }
        }
        if (resName == null)
            throw new InvalidOperationException("Встроенный пакет OptiCore.exe не найден.");

        using var src = asm.GetManifestResourceStream(resName)!;
        using var dst = File.Create(targetPath);
        src.CopyTo(dst);
    }

    private async Task TransitionStep2ToStep3Async()
    {
        // Fade out Step 2 & HeroSubtitle
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = Ease };
        PanelStep2.BeginAnimation(OpacityProperty, fadeOut);
        HeroSubtitle.BeginAnimation(OpacityProperty, fadeOut);
        await Task.Delay(200);
        PanelStep2.Visibility = Visibility.Collapsed;
        HeroSubtitle.Visibility = Visibility.Collapsed;

        // Shrink Icon to top-left and move Title to the RIGHT of Icon
        var dur = TimeSpan.FromMilliseconds(420);
        IconScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.42, dur) { EasingFunction = Ease });
        IconScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.42, dur) { EasingFunction = Ease });
        IconTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, -172, dur) { EasingFunction = Ease });
        IconTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -96, dur) { EasingFunction = Ease });

        TitleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.68, dur) { EasingFunction = Ease });
        TitleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.68, dur) { EasingFunction = Ease });
        TitleTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, -98, dur) { EasingFunction = Ease });
        TitleTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -172, dur) { EasingFunction = Ease });

        await Task.Delay(180);

        // Reveal Step 3 (Settings + Launch) sliding up smoothly
        PanelStep3.Visibility = Visibility.Visible;
        PanelStep3.Opacity = 0;
        Step3Translate.Y = 26;
        PanelStep3.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = Ease });
        Step3Translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = Ease });
    }

    private void ThemePill_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        _selectedTheme = rb.Tag?.ToString() ?? "crimson";

        var (mainHex, hoverHex, dimHex, textHex) = _selectedTheme switch
        {
            "orange" => ("#EA580C", "#F97316", "#29EA580C", "#FFFFFF"),
            "emerald" => ("#10B981", "#34D399", "#2910B981", "#FFFFFF"),
            "monochrome" => ("#CBD5E1", "#F1F5F9", "#26CBD5E1", "#0D0B0C"),
            _ => ("#DC2626", "#EF4444", "#29DC2626", "#FFFFFF"),
        };

        var res = Application.Current.Resources;
        res["AccentColor"] = (Color)ColorConverter.ConvertFromString(mainHex);
        res["AccentHoverColor"] = (Color)ColorConverter.ConvertFromString(hoverHex);
        res["AccentDimColor"] = (Color)ColorConverter.ConvertFromString(dimHex);
        res["AccentBrush"] = new SolidColorBrush((Color)res["AccentColor"]);
        res["AccentHoverBrush"] = new SolidColorBrush((Color)res["AccentHoverColor"]);
        res["AccentDimBrush"] = new SolidColorBrush((Color)res["AccentDimColor"]);
        res["AccentTextBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(textHex));
    }

    private static void CreateDesktopShortcut(string targetExe)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string lnkPath = Path.Combine(desktop, "OptiCore.lnk");
            string script = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{lnkPath}');$s.TargetPath='{targetExe}';$s.WorkingDirectory='{Path.GetDirectoryName(targetExe)}';$s.Save()";
            Process.Start(new ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })?.WaitForExit(3000);
        }
        catch { }
    }

    private async void BtnLaunch_Click(object sender, RoutedEventArgs e)
    {
        bool anim = ChkAnimations.IsChecked == true;
        bool backup = ChkAutoBackup.IsChecked == true;
        bool trim = ChkTrimRam.IsChecked == true;

        string json =
            "{\n" +
            $"  \"AccentTheme\": \"{_selectedTheme}\",\n" +
            $"  \"AnimationsEnabled\": {(anim ? "true" : "false")},\n" +
            $"  \"AutoBackupRegistry\": {(backup ? "true" : "false")},\n" +
            $"  \"TrimRamOnStartup\": {(trim ? "true" : "false")},\n" +
            "  \"TelemetryIntervalSec\": 3\n" +
            "}";
        File.WriteAllText(Path.Combine(_installDir, "settings.json"), json);

        string exePath = Path.Combine(_installDir, "OptiCore.exe");
        if (ChkShortcut.IsChecked == true)
            CreateDesktopShortcut(exePath);

        if (File.Exists(exePath))
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });

        BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = Ease });
        await Task.Delay(180);
        Close();
    }
}
