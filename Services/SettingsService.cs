using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace OptiCore.Services;

public sealed class AppSettings
{
    public string AccentTheme { get; set; } = "crimson"; // crimson | orange | emerald | monochrome
    public bool AnimationsEnabled { get; set; } = true;
    public bool AutoBackupRegistry { get; set; } = true;
    public bool TrimRamOnStartup { get; set; } = false;
    public int TelemetryIntervalSec { get; set; } = 3;
    public string LastSeenVersion { get; set; } = "";

    // v1.4.0: Tray, Auto-RAM & Auto Game Booster
    public bool MinimizeToTrayOnClose { get; set; } = false;
    public bool AutoTrimRamEnabled { get; set; } = false;
    public int AutoTrimRamThresholdPct { get; set; } = 80;
    public bool HotkeyTrimEnabled { get; set; } = true;
    public bool AutoGameBoostEnabled { get; set; } = false;
    public bool AutoGameSwitchPower { get; set; } = true;
    public bool WinterSnowEnabled { get; set; } = false;
    public List<string> MonitoredGames { get; set; } =
    [
        "cs2.exe",
        "valorant.exe",
        "VALORANT-Win64-Shipping.exe",
        "dota2.exe",
        "FortniteClient-Win64-Shipping.exe",
        "GTA5.exe",
        "r5apex.exe",
        "RustClient.exe",
        "TslGame.exe",
        "Cyberpunk2077.exe",
        "witcher3.exe",
        "Minecraft.Windows.exe",
        "javaw.exe"
    ];
}

public static class SettingsService
{
    private static readonly string SettingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json");

    public static bool IsFirstRun => !File.Exists(SettingsPath);

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch { }
    }

    public static void ApplyAccentTheme(string themeKey)
    {
        var (mainHex, hoverHex, dimHex, textHex) = themeKey switch
        {
            "orange" => ("#EA580C", "#F97316", "#29EA580C", "#FFFFFF"),
            "emerald" => ("#10B981", "#34D399", "#2910B981", "#FFFFFF"),
            "monochrome" => ("#CBD5E1", "#F1F5F9", "#26CBD5E1", "#0D0B0C"),
            "winter" => ("#38BDF8", "#7DD3FC", "#2938BDF8", "#0A1016"),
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
}
