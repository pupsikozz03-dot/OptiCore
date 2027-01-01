using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OptiCore.Services;

public static class GameProfilesService
{
    private static readonly string BackupRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "backups", "game_profiles");

    public static int GetRecommendedRustGcBuffer()
    {
        double ramGb = TelemetryService.GetLiveMetrics().RamTotalGb;
        if (ramGb >= 24) return 4096;
        if (ramGb >= 12) return 2048;
        return 1024;
    }

    public static string GetSteamLaunchOptions(string gameId)
    {
        return gameId switch
        {
            "rust" => $"-high -gc.buffer {GetRecommendedRustGcBuffer()}",
            "cs2" => "-fullscreen -nojoy +fps_max 300",
            "gta5" => "-fullscreen -high",
            _ => "",
        };
    }

    public static List<string> FindSteamLibraryFolders()
    {
        var libs = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            string? steamPath = key?.GetValue("SteamPath")?.ToString();
            if (!string.IsNullOrWhiteSpace(steamPath))
            {
                steamPath = steamPath.Replace('/', '\\');
                if (Directory.Exists(steamPath)) libs.Add(steamPath);

                string vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    string content = File.ReadAllText(vdf);
                    foreach (Match m in Regex.Matches(content, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
                    {
                        string p = m.Groups[1].Value.Replace(@"\\", @"\");
                        if (Directory.Exists(p) && !libs.Contains(p, StringComparer.OrdinalIgnoreCase))
                            libs.Add(p);
                    }
                }
            }
        }
        catch { }
        return libs;
    }

    public static string? DetectGameDirectory(string gameId)
    {
        string folderName = gameId switch
        {
            "rust" => "Rust",
            "cs2" => "Counter-Strike Global Offensive",
            "gta5" => "Grand Theft Auto V",
            _ => "",
        };
        if (string.IsNullOrEmpty(folderName)) return null;

        foreach (var lib in FindSteamLibraryFolders())
        {
            string candidate = Path.Combine(lib, "steamapps", "common", folderName);
            if (Directory.Exists(candidate))
                return candidate;
        }

        if (gameId == "gta5")
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            {
                string[] extra =
                [
                    Path.Combine(drive.RootDirectory.FullName, "Program Files", "Epic Games", "GTAV"),
                    Path.Combine(drive.RootDirectory.FullName, "Games", "Grand Theft Auto V"),
                ];
                foreach (var p in extra)
                    if (Directory.Exists(p)) return p;
            }
        }

        return null;
    }

    private static void SetWindowsHighPerfGpu(string exePath, bool remove = false)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            if (remove)
                key.DeleteValue(exePath, throwOnMissingValue: false);
            else
                key.SetValue(exePath, "GpuPreference=2;", RegistryValueKind.String);
        }
        catch { }
    }

    private static void BackupFileOnce(string gameId, string sourceFile)
    {
        if (!File.Exists(sourceFile)) return;
        Directory.CreateDirectory(BackupRoot);
        string backupPath = Path.Combine(BackupRoot, $"{gameId}_{Path.GetFileName(sourceFile)}.bak");
        if (!File.Exists(backupPath))
            File.Copy(sourceFile, backupPath, overwrite: false);
    }

    private static void UpsertCfgLines(string cfgPath, Dictionary<string, string> kvPairs, List<string> rawLines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
        var lines = File.Exists(cfgPath) ? File.ReadAllLines(cfgPath).ToList() : new List<string>();

        foreach (var (key, val) in kvPairs)
        {
            int idx = lines.FindIndex(l => l.TrimStart().StartsWith(key + " ", StringComparison.OrdinalIgnoreCase));
            string entry = $"{key} {val}";
            if (idx >= 0) lines[idx] = entry;
            else lines.Add(entry);
        }

        foreach (var raw in rawLines)
        {
            if (!lines.Any(l => l.Trim().Equals(raw.Trim(), StringComparison.OrdinalIgnoreCase)))
                lines.Add(raw);
        }

        File.WriteAllLines(cfgPath, lines);
    }

    public static (bool ok, string msg) ApplyProfile(string gameId, string gameDir, bool rustReduceShadowsAndSkins = false)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return (false, "Папка игры не найдена. Укажите путь вручную через «Обзор...».");

        try
        {
            if (gameId == "rust")
            {
                string cfg = Path.Combine(gameDir, "cfg", "client.cfg");
                BackupFileOnce("rust", cfg);
                int gc = GetRecommendedRustGcBuffer();
                var kv = new Dictionary<string, string>
                {
                    ["gc.buffer"] = gc.ToString(),
                    ["gc.incremental_enabled"] = "true",
                    ["gc.incremental_milliseconds"] = "2",
                };
                if (rustReduceShadowsAndSkins)
                {
                    kv["graphics.shadowdistance"] = "0";
                    kv["graphics.itemskins"] = "0";
                }
                var binds = new List<string>
                {
                    "bind f6 \"pool.clear_assets;pool.clear_memory;pool.clear_prefabs;gc.collect\"",
                };
                UpsertCfgLines(cfg, kv, binds);
                SetWindowsHighPerfGpu(Path.Combine(gameDir, "RustClient.exe"));
                return (true, $"Профиль Rust применён (gc.buffer {gc}, инкрементальный GC, бинд F6, High Perf GPU).");
            }

            if (gameId == "cs2")
            {
                string cfg = Path.Combine(gameDir, "game", "csgo", "cfg", "autoexec.cfg");
                BackupFileOnce("cs2", cfg);
                var kv = new Dictionary<string, string>
                {
                    ["engine_low_latency_sleep_after_client_tick"] = "1",
                    ["r_drawtracers_firstperson"] = "0",
                };
                UpsertCfgLines(cfg, kv, new List<string> { "host_writeconfig" });
                SetWindowsHighPerfGpu(Path.Combine(gameDir, "game", "bin", "win64", "cs2.exe"));
                return (true, "Профиль CS2 применён (autoexec.cfg, Low Latency, High Perf GPU).");
            }

            if (gameId == "gta5")
            {
                string cmdFile = Path.Combine(gameDir, "commandline.txt");
                BackupFileOnce("gta5", cmdFile);
                File.WriteAllLines(cmdFile,
                [
                    "-fullscreen",
                    "-high",
                    "-pedDensity 0.5",
                    "-vehicleDensity 0.5",
                ]);
                SetWindowsHighPerfGpu(Path.Combine(gameDir, "GTA5.exe"));
                return (true, "Профиль GTA V применён (commandline.txt без мыла, High Perf GPU).");
            }

            return (false, "Неизвестный профиль игры.");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка применения профиля: {ex.Message}");
        }
    }

    public static (bool ok, string msg) RevertProfile(string gameId, string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return (false, "Папка игры не найдена.");

        try
        {
            string targetFile = gameId switch
            {
                "rust" => Path.Combine(gameDir, "cfg", "client.cfg"),
                "cs2" => Path.Combine(gameDir, "game", "csgo", "cfg", "autoexec.cfg"),
                "gta5" => Path.Combine(gameDir, "commandline.txt"),
                _ => "",
            };
            string exePath = gameId switch
            {
                "rust" => Path.Combine(gameDir, "RustClient.exe"),
                "cs2" => Path.Combine(gameDir, "game", "bin", "win64", "cs2.exe"),
                "gta5" => Path.Combine(gameDir, "GTA5.exe"),
                _ => "",
            };

            string backupPath = Path.Combine(BackupRoot, $"{gameId}_{Path.GetFileName(targetFile)}.bak");
            if (File.Exists(backupPath))
            {
                File.Copy(backupPath, targetFile, overwrite: true);
            }
            else if (gameId == "gta5" && File.Exists(targetFile))
            {
                File.Delete(targetFile);
            }

            SetWindowsHighPerfGpu(exePath, remove: true);
            return (true, $"Профиль {gameId.ToUpperInvariant()} откачен.");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка отката: {ex.Message}");
        }
    }
}
