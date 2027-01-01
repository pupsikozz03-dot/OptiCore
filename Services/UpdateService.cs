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
    public const string CurrentVersion = "v1.5.1";
    private const string LatestReleaseApi = "https://api.github.com/repos/pupsikozz03-dot/OptiCore/releases/latest";

    private const string FallbackChangelog =
        "• Конструктор конфига Rust (client.cfg): 12 отдельных команд с подробными объяснениями и чекбоксами\n" +
        "• Можно по отдельности включать/отключать: ноги (legs.enablelegs 0), отключение обломков взрывов (maxgibs -1), зернистость/блум, физику прыжков (physics.steps 60), Alt-камеру (headlerp 1000), тени и скины\n" +
        "• Добавлено поле для ввода любых своих команд Rust + кнопка быстрого открытия client.cfg";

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
            // 1. Primary check via web redirect (no GitHub API rate limit!)
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var webHttp = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            webHttp.DefaultRequestHeaders.UserAgent.ParseAdd("OptiCore/" + CurrentVersion);

            using var resp = await webHttp.GetAsync("https://github.com/pupsikozz03-dot/OptiCore/releases/latest");
            string? loc = resp.Headers.Location?.ToString();
            if (!string.IsNullOrWhiteSpace(loc))
            {
                int tagIdx = loc.LastIndexOf("/tag/", StringComparison.OrdinalIgnoreCase);
                if (tagIdx >= 0)
                {
                    string tag = loc[(tagIdx + 5)..].Trim().Trim('/');
                    if (!string.IsNullOrWhiteSpace(tag) && !string.Equals(tag, CurrentVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        return new UpdateInfo
                        {
                            UpdateAvailable = true,
                            LatestTag = tag,
                            DownloadUrl = $"https://github.com/pupsikozz03-dot/OptiCore/releases/download/{tag}/OptiCore.exe",
                        };
                    }
                    return new UpdateInfo { UpdateAvailable = false, LatestTag = CurrentVersion };
                }
            }

            // 2. Fallback to GitHub REST API
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OptiCore/" + CurrentVersion);
            var json = await http.GetStringAsync(LatestReleaseApi);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string apiTag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(apiTag) || string.Equals(apiTag, CurrentVersion, StringComparison.OrdinalIgnoreCase))
                return new UpdateInfo { UpdateAvailable = false, LatestTag = CurrentVersion };

            string exeUrl = $"https://github.com/pupsikozz03-dot/OptiCore/releases/download/{apiTag}/OptiCore.exe";
            return new UpdateInfo
            {
                UpdateAvailable = true,
                LatestTag = apiTag,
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
