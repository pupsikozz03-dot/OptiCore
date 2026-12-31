using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace OptiCore.Services;

public sealed class TweakItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _isApplied;

    public string Id { get; init; } = "";
    public string Category { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string Risk { get; init; } = "safe"; // "safe" | "advanced"
    public bool RequiresAdmin { get; init; }
    public bool RequiresReboot { get; init; }
    public Func<(bool ok, string msg)> ApplyFn { get; init; } = () => (false, "");
    public Func<(bool ok, string msg)>? RevertFn { get; init; }
    public Func<bool>? CheckFn { get; init; }

    public bool Reversible => RevertFn != null;
    public string RiskLabel => Risk == "safe" ? "Безопасно" : "Продвинутый";

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(nameof(IsSelected)); }
    }

    public bool IsApplied
    {
        get => _isApplied;
        set { _isApplied = value; OnPropertyChanged(nameof(IsApplied)); }
    }

    public void RefreshStatus()
    {
        if (CheckFn == null) return;
        try { IsApplied = CheckFn(); }
        catch { IsApplied = false; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PresetSpec
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Badge { get; init; } = "";
    public string[] TweakIds { get; init; } = [];
    public string CountLabel => $"Твиков в профиле: {TweakIds.Length}";
}

public sealed class CleanupTarget : INotifyPropertyChanged
{
    private bool _isSelected = true;
    private double _sizeMb;

    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public string Pattern { get; init; } = "*";
    public bool RequiresAdmin { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(nameof(IsSelected)); }
    }

    public double SizeMb
    {
        get => _sizeMb;
        set { _sizeMb = value; OnPropertyChanged(nameof(SizeMb)); OnPropertyChanged(nameof(SizeLabel)); }
    }

    public string SizeLabel => $"{SizeMb:0.##} МБ";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class StartupEntry
{
    public string Scope { get; init; } = "";
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public bool Enabled { get; init; }
    public string StatusLabel => Enabled ? "Включено" : "Отключено";
    public string ToggleButtonLabel => Enabled ? "Отключить" : "Включить";
}

public sealed class HistoryEntry
{
    public string Timestamp { get; set; } = "";
    public string Action { get; set; } = "";
    public int Count { get; set; }
    public int Succeeded { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class BloatAppItem : INotifyPropertyChanged
{
    private bool _isSelected;
    public string PackageId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public bool IsInstalled { get; init; }
    public string StatusLabel => IsInstalled ? "Установлено" : "Не найдено";

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ExecutionBatchResult
{
    public int Succeeded { get; init; }
    public int Total { get; init; }
    public bool RebootRequired { get; init; }
    public List<string> RebootReasons { get; init; } = [];
}

public static class OptimizerService
{
    private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
    public static readonly string BackupDir = Path.Combine(BaseDir, "backups");
    private static readonly string HistoryPath = Path.Combine(BackupDir, "history.json");

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcesses(uint[] pProcessIds, uint cb, out uint pBytesReturned);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private static (int code, string stdout, string stderr) RunCmd(string file, string args, int timeoutMs = 30000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return (1, "", "Не удалось запустить процесс");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(timeoutMs);
            return (p.ExitCode, stdout.Trim(), stderr.Trim());
        }
        catch (Exception ex)
        {
            return (1, "", ex.Message);
        }
    }

    private static (int code, string stdout, string stderr) RunPs(string script, int timeoutMs = 45000)
    {
        string escaped = script.Replace("\"", "\\\"");
        return RunCmd("powershell", $"-NoProfile -ExecutionPolicy Bypass -Command \"{escaped}\"", timeoutMs);
    }

    private static object? GetReg(RegistryKey root, string subKey, string name)
    {
        try
        {
            using var key = root.OpenSubKey(subKey, false);
            return key?.GetValue(name);
        }
        catch { return null; }
    }

    private static (bool ok, string msg) SetReg(RegistryKey root, string subKey, string name, object value, RegistryValueKind kind = RegistryValueKind.DWord)
    {
        try
        {
            using var key = root.CreateSubKey(subKey, true);
            if (key == null) return (false, "Не удалось открыть ветку реестра");
            key.SetValue(name, value, kind);
            return (true, "OK");
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "Требуются права администратора");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static (bool ok, string msg) SetService(string serviceName, string startMode, bool? running = null)
    {
        var (code, outStr, errStr) = RunCmd("sc", $"config \"{serviceName}\" start= {startMode}");
        if (code != 0)
            return (false, string.IsNullOrWhiteSpace(errStr) ? (string.IsNullOrWhiteSpace(outStr) ? "Нужны права администратора" : outStr) : errStr);
        if (running == false) RunCmd("sc", $"stop \"{serviceName}\"");
        else if (running == true) RunCmd("sc", $"start \"{serviceName}\"");
        return (true, $"Служба {serviceName}: start={startMode}");
    }

    public static List<TweakItem> CreateTweaks()
    {
        var list = new List<TweakItem>
        {
            // --- SYSTEM & POWER ---
            new()
            {
                Id = "power_high_perf",
                Category = "system",
                Title = "Максимальная производительность питания",
                Description = "Включает схему Ultimate / High Performance, убирает троттлинг CPU в простое.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    RunCmd("powercfg", "-duplicatescheme e9a42b02-d5df-448d-aa00-03f14749eb61");
                    var (_, outStr, _) = RunCmd("powercfg", "/list");
                    string target = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
                    foreach (var line in outStr.Split('\n'))
                    {
                        if (line.Contains("e9a42b02-d5df-448d-aa00-03f14749eb61", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                            {
                                if (tok.Length == 36 && tok.Count(c => c == '-') == 4)
                                {
                                    target = tok;
                                    break;
                                }
                            }
                        }
                    }
                    var (c, o, e) = RunCmd("powercfg", $"/setactive {target}");
                    if (c != 0)
                    {
                        // Fallback for Modern Standby (S0ix) laptops on Win 10/11
                        RunCmd("powercfg", "/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMIN 100");
                        RunCmd("powercfg", "/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX 100");
                        var fb = RunCmd("powercfg", "/setactive SCHEME_CURRENT");
                        return (fb.code == 0, fb.code == 0 ? "Установлена максимальная частота CPU (100%)" : (e + o));
                    }
                    return (true, "Активирована схема максимальной производительности");
                },
                RevertFn = () =>
                {
                    var (c, o, e) = RunCmd("powercfg", "/setactive 381b4222-f694-41f0-9685-ff5bb260df2e");
                    return (c == 0, c == 0 ? "Возвращена сбалансированная схема питания" : (e + o));
                },
                CheckFn = () =>
                {
                    var (_, o, _) = RunCmd("powercfg", "/getactivescheme");
                    string low = o.ToLowerInvariant();
                    return low.Contains("8c5e7fda") || low.Contains("ultimate") || low.Contains("high performance") || low.Contains("максимальная") || low.Contains("высокая");
                }
            },
            new()
            {
                Id = "disable_hibernation",
                Category = "system",
                Title = "Отключить гибернацию (освободить место на диске)",
                Description = "Удаляет файл hiberfil.sys и отключает гибернацию, освобождая несколько гигабайт на системном диске.",
                Risk = "safe",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    var (c, o, e) = RunCmd("powercfg", "-h off");
                    return (c == 0, c == 0 ? "Гибернация отключена (hiberfil.sys удалён)" : "Требуются права администратора");
                },
                RevertFn = () =>
                {
                    var (c, _, _) = RunCmd("powercfg", "-h on");
                    return (c == 0, c == 0 ? "Гибернация включена" : "Требуются права администратора");
                },
                CheckFn = () => !File.Exists(Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "hiberfil.sys"))
            },
            new()
            {
                Id = "disable_sysmain",
                Category = "system",
                Title = "Отключить службу SysMain (Superfetch)",
                Description = "Снижает постоянную фоновую нагрузку на диск (особенно полезно для HDD и слабых ПК).",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () => SetService("SysMain", "disabled", false),
                RevertFn = () => SetService("SysMain", "auto", true),
            },
            new()
            {
                Id = "disable_wsearch",
                Category = "system",
                Title = "Отключить индексацию Windows Search",
                Description = "Останавливает фоновую индексацию файлов службой WSearch для снижения нагрузки на CPU и диск.",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () => SetService("WSearch", "disabled", false),
                RevertFn = () => SetService("WSearch", "auto", true),
            },
            new()
            {
                Id = "fast_menus",
                Category = "system",
                Title = "Ускорить отклик меню и закрытие программ",
                Description = "Снижает задержку открытия меню (MenuShowDelay=20мс) и ускоряет завершение зависших приложений.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay", "20", RegistryValueKind.String);
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop", "WaitToKillAppTimeout", "2000", RegistryValueKind.String);
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop", "HungAppTimeout", "1000", RegistryValueKind.String);
                    var r = SetReg(Registry.CurrentUser, @"Control Panel\Desktop", "AutoEndTasks", "1", RegistryValueKind.String);
                    return (r.ok, r.ok ? "Отклик меню ускорен" : r.msg);
                },
                RevertFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay", "400", RegistryValueKind.String);
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop", "AutoEndTasks", "0", RegistryValueKind.String);
                    return (true, "Таймауты интерфейса сброшены");
                },
                CheckFn = () => GetReg(Registry.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay")?.ToString() == "20"
            },
            new()
            {
                Id = "disable_bg_apps",
                Category = "system",
                Title = "Запретить фоновые UWP-приложения",
                Description = "Отключает фоновую активность встроенных приложений Microsoft Store, экономя ОЗУ и CPU.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    var r = SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1);
                    return (r.ok, r.ok ? "Фоновые UWP-приложения отключены" : r.msg);
                },
                RevertFn = () => SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 0),
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled"), 1)
            },

            // --- VISUALS ---
            new()
            {
                Id = "visual_fx_perf",
                Category = "visuals",
                Title = "Визуальные эффекты: наилучшее быстродействие",
                Description = "Отключает тяжёлые тени и анимации окон, сохраняя сглаживание шрифтов для чёткого текста.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    var r = SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 2);
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop", "FontSmoothing", "2", RegistryValueKind.String);
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0", RegistryValueKind.String);
                    return (r.ok, r.ok ? "Визуальные эффекты переведены в режим быстродействия" : r.msg);
                },
                RevertFn = () =>
                {
                    var r = SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 0);
                    SetReg(Registry.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "1", RegistryValueKind.String);
                    return (r.ok, "Визуальные эффекты возвращены к авто-режиму");
                },
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting"), 2)
            },
            new()
            {
                Id = "disable_transparency",
                Category = "visuals",
                Title = "Отключить прозрачность (Acrylic / Mica)",
                Description = "Убирает затратные эффекты размытия на панели задач и окнах — разгружает слабую GPU.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    var r = SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0);
                    return (r.ok, r.ok ? "Прозрачность окон отключена" : r.msg);
                },
                RevertFn = () => SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1),
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency"), 0)
            },
            new()
            {
                Id = "disable_tips",
                Category = "visuals",
                Title = "Отключить советы и рекламу в интерфейсе",
                Description = "Убирает всплывающие рекомендации Windows на экране блокировки, в Пуске и проводнике.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    string cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
                    foreach (var k in new[] { "SubscribedContent-338389Enabled", "SubscribedContent-338388Enabled", "SubscribedContent-353694Enabled", "SoftLandingEnabled", "SystemPaneSuggestionsEnabled" })
                        SetReg(Registry.CurrentUser, cdm, k, 0);
                    return (true, "Советы и рекомендации Windows отключены");
                },
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled"), 0)
            },

            // --- GAMING ---
            new()
            {
                Id = "enable_game_mode",
                Category = "gaming",
                Title = "Включить Game Mode Windows",
                Description = "Переводит Windows в игровой режим, ограничивая фоновые обновления во время игры.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1);
                    var r = SetReg(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
                    return (r.ok, r.ok ? "Игровой режим Windows включён" : r.msg);
                },
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled"), 1)
            },
            new()
            {
                Id = "enable_hags",
                Category = "gaming",
                Title = "Включить Hardware GPU Scheduling (HAGS)",
                Description = "Передаёт планирование памяти видеокарте, снижая задержку кадра на поддерживаемых GPU.",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    var r = SetReg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2);
                    return (r.ok, r.ok ? "HAGS включён (применится после перезагрузки)" : r.msg);
                },
                RevertFn = () => SetReg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 1),
                CheckFn = () => Equals(GetReg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode"), 2)
            },
            new()
            {
                Id = "disable_gamedvr",
                Category = "gaming",
                Title = "Отключить Xbox Game DVR и фоновую запись",
                Description = "Убирает скрытый оверлей записи экрана, вызывающий статтеры и просадки FPS.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0);
                    SetReg(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", 2);
                    var r = SetReg(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
                    return (r.ok, r.ok ? "Xbox Game DVR отключён" : r.msg);
                },
                RevertFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 1);
                    return SetReg(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 1);
                },
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled"), 0)
            },
            new()
            {
                Id = "mmcss_gaming",
                Category = "gaming",
                Title = "Повысить приоритет игр в планировщике (MMCSS)",
                Description = "Выделяет больше процессорного времени и приоритета GPU игровым процессам.",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    var r = SetReg(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 0);
                    if (!r.ok) return r;
                    string gp = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
                    SetReg(Registry.LocalMachine, gp, "GPU Priority", 8);
                    SetReg(Registry.LocalMachine, gp, "Priority", 6);
                    SetReg(Registry.LocalMachine, gp, "Scheduling Category", "High", RegistryValueKind.String);
                    return (true, "Приоритет CPU/GPU для игр повышен (MMCSS)");
                },
                RevertFn = () => SetReg(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 20),
                CheckFn = () => Equals(GetReg(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness"), 0)
            },
            new()
            {
                Id = "raw_mouse_input",
                Category = "gaming",
                Title = "Отключить акселерацию мыши (1:1 Raw)",
                Description = "Отключает повышенную точность указателя Windows для стабильного управления без ускорения.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", "0", RegistryValueKind.String);
                    SetReg(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1", "0", RegistryValueKind.String);
                    var r = SetReg(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2", "0", RegistryValueKind.String);
                    return (r.ok, r.ok ? "Акселерация мыши отключена" : r.msg);
                },
                RevertFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", "1", RegistryValueKind.String);
                    SetReg(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1", "6", RegistryValueKind.String);
                    return SetReg(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2", "10", RegistryValueKind.String);
                },
                CheckFn = () => GetReg(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed")?.ToString() == "0"
            },

            // --- NETWORK ---
            new()
            {
                Id = "net_throttling_off",
                Category = "network",
                Title = "Отключить Network Throttling Index",
                Description = "Снимает искусственное ограничение сетевого трафика Windows во время работы мультимедиа.",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () => SetReg(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF)),
                RevertFn = () => SetReg(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", 10),
                CheckFn = () => Equals(GetReg(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex"), unchecked((int)0xFFFFFFFF))
            },
            new()
            {
                Id = "nagle_off",
                Category = "network",
                Title = "Отключить алгоритм Нейгла (TcpAckFrequency / TCPNoDelay)",
                Description = "Отправляет сетевые пакеты без буферизации — уменьшает пинг в онлайн-играх.",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    const string baseKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
                    int count = 0;
                    try
                    {
                        using var root = Registry.LocalMachine.OpenSubKey(baseKey, false);
                        if (root == null) return (false, "Ветка интерфейсов не найдена");
                        foreach (var sub in root.GetSubKeyNames())
                        {
                            var r1 = SetReg(Registry.LocalMachine, $"{baseKey}\\{sub}", "TcpAckFrequency", 1);
                            var r2 = SetReg(Registry.LocalMachine, $"{baseKey}\\{sub}", "TCPNoDelay", 1);
                            if (r1.ok && r2.ok) count++;
                        }
                        return count > 0 ? (true, $"Алгоритм Нейгла отключён на {count} интерфейсах") : (false, "Требуются права администратора");
                    }
                    catch (UnauthorizedAccessException) { return (false, "Требуются права администратора"); }
                },
            },
            new()
            {
                Id = "flush_dns",
                Category = "network",
                Title = "Очистить DNS-кэш Windows",
                Description = "Сбрасывает устаревшие DNS-записи для быстрого и стабильного разрешения адресов.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    var (c, o, e) = RunCmd("ipconfig", "/flushdns");
                    return (c == 0, c == 0 ? "DNS-кэш успешно очищен" : (e + o));
                },
            },

            // --- PRIVACY ---
            new()
            {
                Id = "disable_telemetry",
                Category = "privacy",
                Title = "Отключить телеметрию и службу DiagTrack",
                Description = "Ограничивает сбор диагностических данных Microsoft и останавливает фоновую службу телеметрии.",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    var r = SetReg(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
                    if (!r.ok) return r;
                    SetService("DiagTrack", "disabled", false);
                    SetService("dmwappushservice", "disabled", false);
                    return (true, "Телеметрия Windows и служба DiagTrack отключены");
                },
                RevertFn = () =>
                {
                    var r = SetReg(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 1);
                    SetService("DiagTrack", "auto", true);
                    return (r.ok, "Телеметрия возвращена в базовый режим");
                },
                CheckFn = () => Equals(GetReg(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry"), 0)
            },
            new()
            {
                Id = "privacy_ads_search",
                Category = "privacy",
                Title = "Отключить рекламный ID и веб-поиск в Пуске",
                Description = "Убирает персонализированную рекламу, трекинг запуска и тормозящий Bing-поиск в меню Пуск.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackProgs", 0);
                    var r = SetReg(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1);
                    return (r.ok, r.ok ? "Рекламный ID и веб-поиск отключены" : r.msg);
                },
                RevertFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 1);
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackProgs", 1);
                    return SetReg(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 0);
                },
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions"), 1)
            },
            new()
            {
                Id = "disable_wer",
                Category = "privacy",
                Title = "Отключить службу отчётов об ошибках (WerSvc)",
                Description = "Предотвращает фоновый сбор и отправку дампов при сбоях программ.",
                Risk = "safe",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () => SetService("WerSvc", "disabled", false),
                RevertFn = () => SetService("WerSvc", "demand", false),
            },
            new()
            {
                Id = "disable_widgets_news",
                Category = "visuals",
                Title = "Отключить виджеты и ленту новостей (Win 10/11)",
                Description = "Убирает фоновый процесс виджетов (Win 11) и «Новости и интересы» (Win 10), экономя ОЗУ.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0);
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Feeds", "ShellFeedsTaskbarViewMode", 2);
                    var r = SetReg(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0);
                    return (true, r.ok ? "Виджеты и новости отключены (перезапустите Explorer)" : "Виджеты скрыты для текущего пользователя");
                },
                RevertFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 1);
                    SetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Feeds", "ShellFeedsTaskbarViewMode", 0);
                    return (true, "Виджеты и новости возвращены");
                },
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa"), 0)
            },
            new()
            {
                Id = "disable_sticky_keys",
                Category = "gaming",
                Title = "Отключить залипание клавиш (Sticky Keys)",
                Description = "Убирает всплывающее окно при 5-кратном нажатии Shift во время игр.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () => SetReg(Registry.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags", "506", RegistryValueKind.String),
                RevertFn = () => SetReg(Registry.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags", "510", RegistryValueKind.String),
                CheckFn = () => GetReg(Registry.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags")?.ToString() == "506"
            },
            new()
            {
                Id = "fast_shutdown",
                Category = "system",
                Title = "Ускорить выключение и перезагрузку ПК",
                Description = "Сокращает время ожидания фоновых служб при завершении работы до 2 секунд.",
                Risk = "safe",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () => SetReg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "WaitToKillServiceTimeout", "2000", RegistryValueKind.String),
                RevertFn = () => SetReg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "WaitToKillServiceTimeout", "5000", RegistryValueKind.String),
                CheckFn = () => GetReg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "WaitToKillServiceTimeout")?.ToString() == "2000"
            },

            new()
            {
                Id = "timer_bcdedit",
                Category = "gaming",
                Title = "Отключить динамический тик таймера (bcdedit)",
                Description = "Включает стабильный тик таймера (disabledynamictick yes) — снижает микрофризы и DPC-задержку.",
                Risk = "advanced",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    var (c, o, e) = RunCmd("bcdedit", "/set disabledynamictick yes");
                    return (c == 0, c == 0 ? "Динамический тик таймера отключён" : "Требуются права администратора");
                },
                RevertFn = () =>
                {
                    var (c, _, _) = RunCmd("bcdedit", "/deletevalue disabledynamictick");
                    return (c == 0, c == 0 ? "Параметр таймера сброшен" : "Требуются права администратора");
                },
            },
            new()
            {
                Id = "ssd_lastaccess_off",
                Category = "system",
                Title = "Отключить запись времени последнего доступа NTFS",
                Description = "Отключает лишнюю запись метаданных при чтении файлов (disablelastaccess=1), снижая износ и нагрузку SSD/HDD.",
                Risk = "safe",
                RequiresAdmin = true,
                RequiresReboot = true,
                ApplyFn = () =>
                {
                    var (c, o, e) = RunCmd("fsutil", "behavior set disablelastaccess 1");
                    return (c == 0, c == 0 ? "LastAccessTime отключён" : "Требуются права администратора");
                },
                RevertFn = () =>
                {
                    var (c, _, _) = RunCmd("fsutil", "behavior set disablelastaccess 0");
                    return (c == 0, c == 0 ? "LastAccessTime включён" : "Требуются права администратора");
                },
            },
            new()
            {
                Id = "browser_bg_off",
                Category = "memory",
                Title = "Отключить фоновый режим браузеров (Edge / Chrome)",
                Description = "Запрещает Edge и Chrome висеть в фоне после закрытия и запускаться при старте ПК (экономит до 500–800 МБ ОЗУ).",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0);
                    SetReg(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0);
                    var r = SetReg(Registry.CurrentUser, @"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled", 0);
                    return (r.ok, r.ok ? "Фоновый режим Edge и Chrome отключён" : r.msg);
                },
                RevertFn = () =>
                {
                    SetReg(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 1);
                    SetReg(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 1);
                    return SetReg(Registry.CurrentUser, @"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled", 1);
                },
                CheckFn = () => Equals(GetReg(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled"), 0)
            },

            new()
            {
                Id = "usb_net_power_off",
                Category = "gaming",
                Title = "Отключить энергосбережение USB и сетевой карты",
                Description = "Запрещает Windows усыплять USB-порты (мышь/гарнитура) и сетевой адаптер — убирает микрофризы и обрывы.",
                Risk = "safe",
                RequiresAdmin = true,
                RequiresReboot = false,
                ApplyFn = () =>
                {
                    RunCmd("powercfg", "/setacvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0");
                    RunCmd("powercfg", "/setactive SCHEME_CURRENT");
                    const string netClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
                    int updated = 0;
                    try
                    {
                        using var root = Registry.LocalMachine.OpenSubKey(netClass, false);
                        if (root != null)
                        {
                            foreach (var sub in root.GetSubKeyNames())
                            {
                                if (sub.Length != 4) continue;
                                var r = SetReg(Registry.LocalMachine, $"{netClass}\\{sub}", "PnPCapabilities", 24);
                                if (r.ok) updated++;
                            }
                        }
                    }
                    catch { }
                    return updated > 0
                        ? (true, $"Энергосбережение USB и {updated} сетевых адаптеров отключено")
                        : (false, "Требуются права администратора");
                },
                RevertFn = () =>
                {
                    RunCmd("powercfg", "/setacvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 1");
                    RunCmd("powercfg", "/setactive SCHEME_CURRENT");
                    return (true, "Энергосбережение USB возвращено");
                },
            },

            // --- MEMORY ---
            new()
            {
                Id = "trim_ram_now",
                Category = "memory",
                Title = "Мгновенно освободить ОЗУ (Trim Working Sets)",
                Description = "Сбрасывает неиспользуемые страницы памяти фоновых процессов через Win32 EmptyWorkingSet.",
                Risk = "safe",
                RequiresAdmin = false,
                RequiresReboot = false,
                ApplyFn = TrimWorkingSets,
            },
        };

        foreach (var t in list) t.RefreshStatus();
        return list;
    }

    public static List<PresetSpec> GetPresets() =>
    [
        new()
        {
            Id = "weak_pc",
            Title = "Слабый ПК: Максимум FPS",
            Subtitle = "Агрессивная разгрузка CPU, RAM и диска для старых или бюджетных систем.",
            Badge = "Рекомендуется",
            TweakIds = ["power_high_perf", "disable_hibernation", "disable_sysmain", "disable_wsearch", "fast_menus", "disable_bg_apps", "visual_fx_perf", "disable_transparency", "disable_tips", "enable_game_mode", "disable_gamedvr", "mmcss_gaming", "disable_telemetry", "privacy_ads_search", "disable_wer", "trim_ram_now"]
        },
        new()
        {
            Id = "gaming",
            Title = "Игровой буст (Low Latency)",
            Subtitle = "Приоритет GPU/CPU, отключение GameDVR, акселерации мыши и сетевых задержек.",
            Badge = "Для игр",
            TweakIds = ["power_high_perf", "enable_game_mode", "enable_hags", "disable_gamedvr", "mmcss_gaming", "raw_mouse_input", "net_throttling_off", "nagle_off", "flush_dns", "trim_ram_now"]
        },
        new()
        {
            Id = "safe_no_admin",
            Title = "Безопасный режим (без админа)",
            Subtitle = "Только пользовательские настройки без изменения системных служб.",
            Badge = "100% безопасно",
            TweakIds = ["power_high_perf", "fast_menus", "disable_bg_apps", "visual_fx_perf", "disable_transparency", "disable_tips", "enable_game_mode", "disable_gamedvr", "raw_mouse_input", "privacy_ads_search", "flush_dns", "trim_ram_now"]
        },
        new()
        {
            Id = "balanced",
            Title = "Тихий баланс",
            Subtitle = "Ускоряет интерфейс и убирает телеметрию, сохраняя поиск и эффекты.",
            Badge = "Баланс",
            TweakIds = ["fast_menus", "disable_bg_apps", "disable_tips", "enable_game_mode", "disable_gamedvr", "privacy_ads_search", "flush_dns", "trim_ram_now"]
        },
    ];

    public static (bool ok, string msg) TrimWorkingSets()
    {
        var pids = new uint[2048];
        if (!EnumProcesses(pids, (uint)(pids.Length * sizeof(uint)), out uint bytesReturned))
            return (false, "Не удалось перечислить процессы");

        int count = (int)(bytesReturned / sizeof(uint));
        int trimmed = 0;
        const uint PROCESS_QUERY_INFORMATION = 0x0400;
        const uint PROCESS_SET_QUOTA = 0x0100;

        for (int i = 0; i < count; i++)
        {
            uint pid = pids[i];
            if (pid <= 4) continue;
            IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_SET_QUOTA, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    if (EmptyWorkingSet(h)) trimmed++;
                }
                finally
                {
                    CloseHandle(h);
                }
            }
        }
        return (true, $"Сброшен рабочий набор RAM у {trimmed} процессов");
    }

    public static ExecutionBatchResult ExecuteTweaks(IEnumerable<TweakItem> items, bool revert, bool createBackup)
    {
        var list = items.ToList();
        if (createBackup && !revert && list.Count > 0)
            CreateRegistryBackup();

        int okCount = 0;
        bool rebootReq = false;
        var reasons = new List<string>();
        var summaries = new List<string>();

        foreach (var item in list)
        {
            var fn = revert ? item.RevertFn : item.ApplyFn;
            if (fn == null)
            {
                summaries.Add($"✕ {item.Title}: откат недоступен");
                continue;
            }
            var (ok, msg) = fn();
            if (ok)
            {
                okCount++;
                if (item.RequiresReboot)
                {
                    rebootReq = true;
                    reasons.Add(item.Title);
                }
            }
            summaries.Add($"{(ok ? "✓" : "✕")} {item.Title}: {msg}");
            item.RefreshStatus();
        }

        AppendHistory(new HistoryEntry
        {
            Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Action = revert ? "REVERT" : "APPLY",
            Count = list.Count,
            Succeeded = okCount,
            Summary = string.Join(" | ", summaries.Take(4)),
        });

        return new ExecutionBatchResult
        {
            Succeeded = okCount,
            Total = list.Count,
            RebootRequired = rebootReq,
            RebootReasons = reasons,
        };
    }

    // --- Cleanup ---
    public static List<CleanupTarget> CreateCleanupTargets()
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string sysDrive = Path.GetPathRoot(winDir) ?? @"C:\";
        var gpu = TelemetryService.DetectGpus();

        var targets = new List<CleanupTarget>
        {
            new() { Id = "user_temp", Title = "Временные файлы пользователя (%TEMP%)", FolderPath = Path.GetTempPath(), Pattern = "*", RequiresAdmin = false },
            new() { Id = "win_temp", Title = "Системный Temp (Windows\\Temp)", FolderPath = Path.Combine(winDir, "Temp"), Pattern = "*", RequiresAdmin = true },
            new() { Id = "wu_cache", Title = "Кэш обновлений Windows (SoftwareDistribution)", FolderPath = Path.Combine(winDir, @"SoftwareDistribution\Download"), Pattern = "*", RequiresAdmin = true },
            new() { Id = "thumb_cache", Title = "Кэш эскизов проводника (thumbcache)", FolderPath = Path.Combine(localAppData, @"Microsoft\Windows\Explorer"), Pattern = "thumbcache_*.db", RequiresAdmin = false },
            new() { Id = "wer_reports", Title = "Отчёты об ошибках Windows (WER)", FolderPath = Path.Combine(progData, @"Microsoft\Windows\WER\ReportQueue"), Pattern = "*", RequiresAdmin = true },
            new() { Id = "bsod_dumps", Title = "Дампы синих экранов (Minidump)", FolderPath = Path.Combine(winDir, "Minidump"), Pattern = "*", RequiresAdmin = true },
            new() { Id = "dx_shader_cache", Title = "Кэш шейдеров DirectX (D3DSCache)", FolderPath = Path.Combine(localAppData, "D3DSCache"), Pattern = "*", RequiresAdmin = false },
        };

        if (gpu.HasNvidia)
        {
            targets.Add(new() { Id = "nv_shader_cache", Title = "Кэш шейдеров NVIDIA (DXCache)", FolderPath = Path.Combine(localAppData, @"NVIDIA\DXCache"), Pattern = "*", RequiresAdmin = false });
            string nvInstallers = Path.Combine(sysDrive, "NVIDIA");
            if (Directory.Exists(nvInstallers))
                targets.Add(new() { Id = "nv_driver_leftovers", Title = "Остатки установщиков драйверов NVIDIA", FolderPath = nvInstallers, Pattern = "*", RequiresAdmin = true });
        }

        if (gpu.HasAmd)
        {
            targets.Add(new() { Id = "amd_shader_cache", Title = "Кэш шейдеров AMD (DxCache)", FolderPath = Path.Combine(localAppData, @"AMD\DxCache"), Pattern = "*", RequiresAdmin = false });
            string amdInstallers = Path.Combine(sysDrive, "AMD");
            if (Directory.Exists(amdInstallers))
                targets.Add(new() { Id = "amd_driver_leftovers", Title = "Остатки установщиков драйверов AMD", FolderPath = amdInstallers, Pattern = "*", RequiresAdmin = true });
        }

        string winOld = Path.Combine(sysDrive, "Windows.old");
        if (Directory.Exists(winOld))
            targets.Add(new() { Id = "windows_old", Title = "Старая версия Windows (Windows.old)", FolderPath = winOld, Pattern = "*", RequiresAdmin = true });

        targets.Add(new() { Id = "steam_cache", Title = "Кэш браузера Steam (htmlcache)", FolderPath = Path.Combine(localAppData, @"Steam\htmlcache"), Pattern = "*", RequiresAdmin = false });
        targets.Add(new() { Id = "discord_cache", Title = "Кэш Discord (Cache)", FolderPath = Path.Combine(appData, @"discord\Cache"), Pattern = "*", RequiresAdmin = false });
        targets.Add(new() { Id = "epic_cache", Title = "Кэш Epic Games Launcher (webcache)", FolderPath = Path.Combine(localAppData, @"EpicGamesLauncher\Saved\webcache_4430"), Pattern = "*", RequiresAdmin = false });

        return targets;
    }

    public static void ScanCleanupTargets(IEnumerable<CleanupTarget> targets)
    {
        foreach (var t in targets)
        {
            long bytes = 0;
            try
            {
                if (Directory.Exists(t.FolderPath))
                {
                    var opt = t.Pattern == "*" ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                    foreach (var file in Directory.EnumerateFiles(t.FolderPath, t.Pattern, opt))
                    {
                        try { bytes += new FileInfo(file).Length; } catch { }
                    }
                }
            }
            catch { }
            t.SizeMb = Math.Round(bytes / (1024.0 * 1024.0), 2);
        }
    }

    public static double RunCleanup(IEnumerable<CleanupTarget> selectedTargets, bool emptyRecycleBin)
    {
        long freedBytes = 0;
        var details = new List<string>();

        foreach (var t in selectedTargets)
        {
            if (t.Id == "wu_cache") RunCmd("net", "stop wuauserv");
            long targetBytes = 0;
            try
            {
                if (Directory.Exists(t.FolderPath))
                {
                    if (t.Pattern != "*")
                    {
                        foreach (var f in Directory.EnumerateFiles(t.FolderPath, t.Pattern))
                        {
                            try
                            {
                                long len = new FileInfo(f).Length;
                                File.Delete(f);
                                targetBytes += len;
                            }
                            catch { }
                        }
                    }
                    else
                    {
                        foreach (var f in Directory.EnumerateFiles(t.FolderPath, "*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                long len = new FileInfo(f).Length;
                                File.Delete(f);
                                targetBytes += len;
                            }
                            catch { }
                        }
                        foreach (var d in Directory.EnumerateDirectories(t.FolderPath))
                        {
                            try { Directory.Delete(d, true); } catch { }
                        }
                    }
                }
            }
            catch { }
            if (t.Id == "wu_cache") RunCmd("net", "start wuauserv");
            freedBytes += targetBytes;
            details.Add($"{t.Title}: {Math.Round(targetBytes / (1024.0 * 1024.0), 2)} МБ");
        }

        if (emptyRecycleBin)
        {
            // SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND
            SHEmptyRecycleBin(IntPtr.Zero, null, 0x00000001 | 0x00000002 | 0x00000004);
            details.Add("Корзина очищена");
        }

        double freedMb = Math.Round(freedBytes / (1024.0 * 1024.0), 2);
        AppendHistory(new HistoryEntry
        {
            Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Action = "CLEANUP",
            Count = details.Count,
            Succeeded = details.Count,
            Summary = $"Освобождено ~{freedMb} МБ ({string.Join(", ", details.Take(3))})",
        });
        return freedMb;
    }

    // --- Startup ---
    public static List<StartupEntry> ListStartupEntries()
    {
        var entries = new List<StartupEntry>();
        var scopes = new (string name, RegistryKey root)[] { ("HKCU", Registry.CurrentUser), ("HKLM", Registry.LocalMachine) };
        const string runPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string approvedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        foreach (var (scopeName, root) in scopes)
        {
            var approved = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var ak = root.OpenSubKey(approvedPath, false);
                if (ak != null)
                {
                    foreach (var valName in ak.GetValueNames())
                    {
                        if (ak.GetValue(valName) is byte[] bytes && bytes.Length >= 1)
                            approved[valName] = bytes[0] == 2 || bytes[0] == 6;
                    }
                }
            }
            catch { }

            try
            {
                using var rk = root.OpenSubKey(runPath, false);
                if (rk != null)
                {
                    foreach (var valName in rk.GetValueNames())
                    {
                        entries.Add(new StartupEntry
                        {
                            Scope = scopeName,
                            Name = valName,
                            Command = rk.GetValue(valName)?.ToString() ?? "",
                            Enabled = approved.TryGetValue(valName, out bool en) ? en : true,
                        });
                    }
                }
            }
            catch { }
        }
        return entries;
    }

    public static (bool ok, string msg) ToggleStartupEntry(StartupEntry entry)
    {
        var root = entry.Scope == "HKCU" ? Registry.CurrentUser : Registry.LocalMachine;
        const string approvedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        bool targetEnable = !entry.Enabled;
        byte[] blob = new byte[12];
        blob[0] = (byte)(targetEnable ? 0x02 : 0x03);
        var r = SetReg(root, approvedPath, entry.Name, blob, RegistryValueKind.Binary);
        return r.ok
            ? (true, $"Автозагрузка '{entry.Name}' {(targetEnable ? "включена" : "отключена")}")
            : r;
    }

    // --- Backups, Restore Point, History & Reboot ---
    public static (bool ok, string msg) CreateRegistryBackup()
    {
        Directory.CreateDirectory(BackupDir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string dir = Path.Combine(BackupDir, $"reg_{stamp}");
        Directory.CreateDirectory(dir);
        var targets = new (string file, string path)[]
        {
            ("hkcu_desktop.reg", @"HKCU\Control Panel\Desktop"),
            ("hkcu_explorer.reg", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer"),
            ("hkcu_gamebar.reg", @"HKCU\Software\Microsoft\GameBar"),
        };
        int saved = 0;
        foreach (var (file, path) in targets)
        {
            var (c, _, _) = RunCmd("reg", $"export \"{path}\" \"{Path.Combine(dir, file)}\" /y");
            if (c == 0) saved++;
        }
        return (saved > 0, $"Бэкап реестра сохранён ({saved} ветки) в {dir}");
    }

    public static (bool ok, string msg) CreateRestorePoint()
    {
        var (c, o, e) = RunPs("Checkpoint-Computer -Description 'OptiCore Backup' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop", 60000);
        return c == 0
            ? (true, "Точка восстановления Windows успешно создана")
            : (false, string.IsNullOrWhiteSpace(e) ? "Нужны права администратора и включённая защита системного диска" : e);
    }

    public static List<HistoryEntry> GetHistory()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return [];
            var json = File.ReadAllText(HistoryPath);
            return JsonSerializer.Deserialize<List<HistoryEntry>>(json) ?? [];
        }
        catch { return []; }
    }

    private static void AppendHistory(HistoryEntry entry)
    {
        try
        {
            Directory.CreateDirectory(BackupDir);
            var list = GetHistory();
            list.Insert(0, entry);
            if (list.Count > 100) list = list.Take(100).ToList();
            File.WriteAllText(HistoryPath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static int ComputeOptimizationPercent(IEnumerable<TweakItem> tweaks)
    {
        var checkable = tweaks.Where(t => t.CheckFn != null).ToList();
        if (checkable.Count == 0) return 0;
        int active = checkable.Count(t => t.IsApplied);
        return (int)Math.Round(active * 100.0 / checkable.Count);
    }

    // --- UWP Debloater ---
    private static readonly (string pkg, string title, string desc)[] BloatCatalog =
    [
        ("Microsoft.XboxApp", "Xbox App", "Приложение Xbox для консоли и подписок"),
        ("Microsoft.XboxGamingOverlay", "Xbox Game Bar", "Оверлей Xbox (часто вызывает просадки FPS)"),
        ("Clipchamp.Clipchamp", "Microsoft Clipchamp", "Встроенный видеоредактор"),
        ("Microsoft.BingNews", "Новости (Bing News)", "Лента новостей Microsoft"),
        ("Microsoft.BingWeather", "Погода (Bing Weather)", "Встроенный виджет и приложение погоды"),
        ("Microsoft.MicrosoftSolitaireCollection", "Пасьянс Solitaire", "Встроенные карточные игры с рекламой"),
        ("MicrosoftTeams", "Microsoft Teams", "Корпоративный мессенджер (висит в фоне)"),
        ("Microsoft.549981C3F5F10", "Cortana", "Голосовой ассистент (не работает в РФ)"),
        ("Microsoft.WindowsMaps", "Карты Windows", "Встроенное приложение карт"),
        ("Microsoft.WindowsFeedbackHub", "Центр отзывов (Feedback Hub)", "Сбор отзывов и диагностики Microsoft"),
        ("Microsoft.People", "Люди (People)", "Встроенная адресная книга"),
        ("Microsoft.YourPhone", "Связь с телефоном", "Синхронизация смартфона с ПК в фоне"),
        ("Microsoft.GetHelp", "Техническая поддержка (Get Help)", "Встроенная справка Microsoft"),
    ];

    public static List<BloatAppItem> ScanBloatware()
    {
        var (_, outStr, _) = RunPs("Get-AppxPackage | Select-Object -ExpandProperty Name", 15000);
        var installed = new HashSet<string>(
            outStr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase
        );

        var result = new List<BloatAppItem>();
        foreach (var (pkg, title, desc) in BloatCatalog)
        {
            result.Add(new BloatAppItem
            {
                PackageId = pkg,
                Title = title,
                Description = desc,
                IsInstalled = installed.Any(n => n.Contains(pkg, StringComparison.OrdinalIgnoreCase)),
            });
        }
        return result;
    }

    public static (int removed, int total) RemoveBloatware(IEnumerable<BloatAppItem> selected)
    {
        var list = selected.Where(x => x.IsInstalled).ToList();
        int ok = 0;
        var summary = new List<string>();
        foreach (var app in list)
        {
            var (c, _, _) = RunPs($"Get-AppxPackage *{app.PackageId}* | Remove-AppxPackage -ErrorAction SilentlyContinue", 25000);
            if (c == 0) ok++;
            summary.Add($"{(c == 0 ? "✓" : "✕")} {app.Title}");
        }
        if (list.Count > 0)
        {
            AppendHistory(new HistoryEntry
            {
                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Action = "DEBLOAT",
                Count = list.Count,
                Succeeded = ok,
                Summary = string.Join(", ", summary),
            });
        }
        return (ok, list.Count);
    }

    public static (bool ok, string msg) TurboBoost()
    {
        int closed = 0;
        string[] bloat = ["OneDrive", "Widgets", "WidgetService", "Teams", "ms-teams", "Skype", "Cortana", "PhoneExperienceHost"];
        foreach (var name in bloat)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { p.Kill(); closed++; } catch { }
            }
        }
        RunCmd("ipconfig", "/flushdns");
        var (_, ramMsg) = TrimWorkingSets();
        return (true, $"Турбо-режим: закрыто {closed} фоновых процессов, очищен DNS, {ramMsg}");
    }

    public static (bool ok, string msg) RunSsdTrim()
    {
        string letter = (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\").TrimEnd('\\', ':');
        var (c, o, e) = RunPs($"Optimize-Volume -DriveLetter {letter} -ReTrim -ErrorAction Stop", 60000);
        return c == 0
            ? (true, $"SSD TRIM выполнен для системного диска {letter}:")
            : (false, string.IsNullOrWhiteSpace(e) ? "Требуются права администратора" : e);
    }

    public static (bool ok, string msg) RestartExplorer()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            return (true, "Проводник Windows (Explorer) перезапущен");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool ok, string msg) RunWinSxSCleanup()
    {
        if (!TelemetryService.IsAdmin())
            return (false, "Для очистки WinSxS (DISM) требуются права Администратора.");

        var (c, _, e) = RunCmd("dism.exe", "/Online /Cleanup-Image /StartComponentCleanup", 300000);
        return c == 0
            ? (true, "Глубокая очистка хранилища компонентов WinSxS завершена.")
            : (false, string.IsNullOrWhiteSpace(e) ? $"DISM завершился с кодом {c}" : e);
    }

    public static void RebootNow()
    {
        Process.Start(new ProcessStartInfo("shutdown", "/r /t 3 /c \"OptiCore: перезагрузка для применения оптимизаций\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        });
    }
}
