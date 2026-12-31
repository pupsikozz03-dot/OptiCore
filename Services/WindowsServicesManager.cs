using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace OptiCore.Services;

public sealed class ServiceEntryInfo
{
    public string ServiceName { get; init; } = "";
    public string DisplayTitle { get; init; } = "";
    public string SimpleDescription { get; init; } = "";
    public string SafetyTag { get; init; } = "Безопасно";
    public bool IsRunning { get; set; }
    public bool IsDisabled { get; set; }

    public string StatusLabel => IsRunning ? "Работает" : (IsDisabled ? "Отключена" : "Остановлена");
    public string ActionLabel => IsDisabled ? "Включить" : "Отключить";
}

public static class WindowsServicesManager
{
    private static readonly (string Name, string Title, string Desc, string Tag)[] Catalog =
    [
        ("DiagTrack", "Телеметрия Microsoft (DiagTrack)", "Отправляет данные об использовании ПК и диагностику в Microsoft.", "Безопасно"),
        ("dmwappushservice", "Служба WAP-сообщений", "Вспомогательная служба телеметрии и push-уведомлений Windows.", "Безопасно"),
        ("SysMain", "Superfetch / SysMain", "Предзагружает программы в ОЗУ. На слабых ПК и HDD часто грузит диск на 100%.", "Для слабых ПК"),
        ("WSearch", "Индексация поиска Windows", "Постоянно сканирует файлы на диске для ускорения поиска в меню «Пуск».", "Если не нужен поиск"),
        ("Spooler", "Диспетчер печати (Принтеры)", "Отвечает за печать на принтерах. Если принтера нет — можно смело отключить.", "Если нет принтера"),
        ("Fax", "Служба факсов", "Отправка и приём факсов. Практически никому не нужна на домашнем ПК.", "Безопасно"),
        ("RemoteRegistry", "Удалённый реестр", "Позволяет другим ПК по сети менять ваш реестр. Лучше отключить.", "Безопасно"),
        ("MapsBroker", "Диспетчер скачанных карт", "Фоновая проверка автономных карт Windows.", "Безопасно"),
        ("WerSvc", "Отчёты об ошибках Windows", "Собирает и отправляет отчёты при вылете программ.", "Безопасно"),
        ("XblAuthManager", "Авторизация Xbox Live", "Нужна только для игр из Microsoft Store / Xbox App.", "Если нет Xbox"),
        ("XblGameSave", "Сохранения Xbox Live", "Синхронизация сохранений игр из Microsoft Store / Xbox.", "Если нет Xbox"),
        ("XboxNetApiSvc", "Сетевая служба Xbox Live", "Сетевой мультиплеер для игр из Xbox / Microsoft Store.", "Если нет Xbox"),
    ];

    public static List<ServiceEntryInfo> ListServices()
    {
        var result = new List<ServiceEntryInfo>();
        foreach (var (name, title, desc, tag) in Catalog)
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            if (key == null) continue;

            int startType = key.GetValue("Start") is int s ? s : 3;
            bool isDisabled = startType == 4;
            bool isRunning = QueryIsRunning(name);

            result.Add(new ServiceEntryInfo
            {
                ServiceName = name,
                DisplayTitle = title,
                SimpleDescription = desc,
                SafetyTag = tag,
                IsRunning = isRunning,
                IsDisabled = isDisabled,
            });
        }
        return result;
    }

    private static bool QueryIsRunning(string serviceName)
    {
        try
        {
            var psi = new ProcessStartInfo("sc", $"query \"{serviceName}\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static (bool ok, string msg) ToggleService(ServiceEntryInfo entry)
    {
        if (!TelemetryService.IsAdmin())
            return (false, "Для управления службами Windows требуются права Администратора.");

        bool disable = !entry.IsDisabled;
        try
        {
            if (disable)
            {
                RunSc($"stop \"{entry.ServiceName}\"");
                RunSc($"config \"{entry.ServiceName}\" start= disabled");
                entry.IsDisabled = true;
                entry.IsRunning = false;
                return (true, $"Служба «{entry.DisplayTitle}» остановлена и отключена.");
            }
            else
            {
                RunSc($"config \"{entry.ServiceName}\" start= demand");
                RunSc($"start \"{entry.ServiceName}\"");
                entry.IsDisabled = false;
                entry.IsRunning = QueryIsRunning(entry.ServiceName);
                return (true, $"Служба «{entry.DisplayTitle}» снова включена.");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка управления службой: {ex.Message}");
        }
    }

    private static void RunSc(string args)
    {
        var psi = new ProcessStartInfo("sc", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi);
        p?.WaitForExit(4000);
    }
}
