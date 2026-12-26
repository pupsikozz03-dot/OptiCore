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
    public string FileName { get; init; } = "";
}

public static class UpdateService
{
    public const string CurrentVersion = "v1.1.0";
    private const string LatestReleaseApi = "https://api.github.com/repos/pupsikozz03-dot/OptiCore/releases/latest";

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

            string setupUrl = "";
            string exeUrl = "";
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string url = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                    if (name.Equals("OptiCoreSetup.exe", StringComparison.OrdinalIgnoreCase))
                        setupUrl = url;
                    else if (name.Equals("OptiCore.exe", StringComparison.OrdinalIgnoreCase))
                        exeUrl = url;
                }
            }

            string chosenUrl = !string.IsNullOrEmpty(setupUrl) ? setupUrl : exeUrl;
            string chosenName = !string.IsNullOrEmpty(setupUrl) ? "OptiCoreSetup.exe" : "OptiCore.exe";
            if (string.IsNullOrEmpty(chosenUrl))
                chosenUrl = "https://github.com/pupsikozz03-dot/OptiCore/releases/latest";

            return new UpdateInfo
            {
                UpdateAvailable = true,
                LatestTag = tag,
                DownloadUrl = chosenUrl,
                FileName = chosenName,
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

        string tempExe = Path.Combine(Path.GetTempPath(), $"OptiCore_{info.LatestTag}_{info.FileName}");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OptiCore/" + CurrentVersion);
        var bytes = await http.GetByteArrayAsync(info.DownloadUrl);
        File.WriteAllBytes(tempExe, bytes);
        Process.Start(new ProcessStartInfo(tempExe) { UseShellExecute = true });
        return true;
    }
}
