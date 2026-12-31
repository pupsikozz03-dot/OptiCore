using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace OptiCore.Services;

public sealed class UpdateInfo
{
    public bool UpdateAvailable { get; init; }
    public string LatestTag { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
}

public static class UpdateService
{
    public const string CurrentVersion = "v1.4.0";
    private const string LatestReleaseApi = "https://api.github.com/repos/pupsikozz03-dot/OptiCore/releases/latest";

    private const string FallbackChangelog =
        "• Умный детект видеокарты (NVIDIA / AMD) в очистке и автонастройка NVIDIA под максимум FPS\n" +
        "• Расширенный опросник (12 вопросов) для точной настройки без отключения нужного\n" +
        "• Бенчмарк «До и После» (задержка таймера, скорость RAM и диска, свободная память)\n" +
        "• Авто-бустер игр (приоритет CPU, сброс RAM и питание при запуске игр)\n" +
        "• План питания «Ультра-производительность» + разблокировка парковки ядер CPU\n" +
        "• Глубокая очистка Windows (WinSxS, дампы сбоев, остатки старых драйверов)\n" +
        "• Простой менеджер фоновых служб Windows и сворачивание в трей + автосброс ОЗУ";

    public static async Task<string> GetCurrentReleaseNotesAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OptiCore/" + CurrentVersion);
            var json = await http.GetStringAsync($"https://api.github.com/repos/pupsikozz03-dot/OptiCore/releases/tags/{CurrentVersion}");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("body", out var bodyEl))
            {
                string body = (bodyEl.GetString() ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(body))
                    return body.Replace("### ", "").Replace("**", "").Replace("`", "");
            }
        }
        catch { }
        return FallbackChangelog;
    }

    public static async Task<UpdateInfo> CheckForUpdateAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OptiCore/" + CurrentVersion);
            var json = await http.GetStringAsync(LatestReleaseApi);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(tag) || string.Equals(tag, CurrentVersion, StringComparison.OrdinalIgnoreCase))
                return new UpdateInfo { UpdateAvailable = false, LatestTag = CurrentVersion };

            string exeUrl = "";
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string url = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                    if (name.Equals("OptiCore.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = url;
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(exeUrl))
                exeUrl = "https://github.com/pupsikozz03-dot/OptiCore/releases/latest";

            return new UpdateInfo
            {
                UpdateAvailable = true,
                LatestTag = tag,
                DownloadUrl = exeUrl,
            };
        }
        catch
        {
            return new UpdateInfo { UpdateAvailable = false, LatestTag = CurrentVersion };
        }
    }

    public static async Task<bool> DownloadAndRunUpdateAsync(UpdateInfo info)
    {
        if (string.IsNullOrEmpty(info.DownloadUrl) || !info.DownloadUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(info.DownloadUrl) { UseShellExecute = true });
            return false;
        }

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentExe))
            return false;

        string tempNewExe = Path.Combine(Path.GetTempPath(), $"OptiCore_{info.LatestTag}_new.exe");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OptiCore/" + CurrentVersion);
        var bytes = await http.GetByteArrayAsync(info.DownloadUrl);
        File.WriteAllBytes(tempNewExe, bytes);

        // Silent self-replace helper: waits for current process to exit, swaps OptiCore.exe, and relaunches it
        string batPath = Path.Combine(Path.GetTempPath(), "opticore_self_update.cmd");
        string script =
            "@echo off\r\n" +
            "timeout /t 1 /nobreak >nul\r\n" +
            ":retry\r\n" +
            $"move /y \"{tempNewExe}\" \"{currentExe}\" >nul 2>&1\r\n" +
            "if errorlevel 1 (\r\n" +
            "  timeout /t 1 /nobreak >nul\r\n" +
            "  goto retry\r\n" +
            ")\r\n" +
            $"start \"\" \"{currentExe}\"\r\n" +
            "del \"%~f0\" >nul 2>&1\r\n";
        File.WriteAllText(batPath, script);

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{batPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
        return true;
    }
}
