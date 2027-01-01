using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OptiCore.Services;

public sealed class RustCommandOption : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string CommandPreview { get; init; } = "";
    public string Category { get; init; } = "";
    public Dictionary<string, string> KeyValues { get; init; } = new();
    public List<string> RawLines { get; init; } = [];

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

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

    public static List<RustCommandOption> CreateRustCommandOptions()
    {
        int gc = GetRecommendedRustGcBuffer();
        return
        [
            new()
            {
                Id = "rust_gc_buffer",
                Title = $"Буфер памяти Unity (gc.buffer {gc})",
                Description = "Выделяет больше памяти под сборщик мусора Unity — убирает резкие микрофризы в перестрелках.",
                CommandPreview = $"gc.buffer {gc}",
                Category = "FPS и память",
                IsSelected = true,
                KeyValues = new() { ["gc.buffer"] = gc.ToString() },
            },
            new()
            {
                Id = "rust_gc_incremental",
                Title = "Плавная очистка памяти (Incremental GC)",
                Description = "Разбивает очистку памяти на микрошаги по 2 мс вместо коротких подвисаний экрана.",
                CommandPreview = "gc.incremental_enabled true | 2 мс",
                Category = "FPS и память",
                IsSelected = true,
                KeyValues = new() { ["gc.incremental_enabled"] = "true", ["gc.incremental_milliseconds"] = "2" },
            },
            new()
            {
                Id = "rust_bind_f6",
                Title = "Бинд F6 на сброс утечки памяти в катке",
                Description = "Нажатие F6 чистит накопившийся кэш ассетов/префабов и возвращает упавший со временем FPS.",
                CommandPreview = "bind f6 \"pool.clear_assets;...\"",
                Category = "FPS и память",
                IsSelected = true,
                RawLines = ["bind f6 \"pool.clear_assets;pool.clear_memory;pool.clear_prefabs;gc.collect\""],
            },
            new()
            {
                Id = "rust_maxgibs",
                Title = "Убрать лишние обломки при взрывах и рейдах",
                Description = "Скрывает разлетающиеся осколки и обломки построек (effects.maxgibs -1) — меньше лагов при рейде и чище обзор.",
                CommandPreview = "effects.maxgibs -1",
                Category = "Рейд и обзор",
                IsSelected = true,
                KeyValues = new() { ["effects.maxgibs"] = "-1" },
            },
            new()
            {
                Id = "rust_gfx_clean",
                Title = "Убрать зернистость, свечение и размытие (Bloom/DoF)",
                Description = "Выключает плёночное зерно, лишнее свечение и размытие глубины — картинка чётче, GPU меньше греется.",
                CommandPreview = "gfx.grain / bloom / dof false",
                Category = "Визуал и чёткость",
                IsSelected = true,
                KeyValues = new() { ["gfx.grain"] = "false", ["gfx.bloom"] = "false", ["gfx.dof"] = "false" },
            },
            new()
            {
                Id = "rust_hide_legs",
                Title = "Отключить отображение ног от 1-го лица",
                Description = "Убирает модельку ног, когда смотришь вниз — удобнее паркурить по крышам и целиться вниз.",
                CommandPreview = "legs.enablelegs 0",
                Category = "Удобство",
                IsSelected = false,
                KeyValues = new() { ["legs.enablelegs"] = "0" },
            },
            new()
            {
                Id = "rust_vm_fov",
                Title = "Фиксация размера оружия (без сдвига при FOV)",
                Description = "Отключает масштабирование рук/оружия при смене FOV — стабильнее картинка при прицеливании.",
                CommandPreview = "graphics.vm_fov_scale false",
                Category = "Удобство",
                IsSelected = false,
                KeyValues = new() { ["graphics.vm_fov_scale"] = "false" },
            },
            new()
            {
                Id = "rust_headlerp",
                Title = "Мгновенный возврат камеры после Alt-осмотра",
                Description = "После отпускания Alt голова персонажа возвращается в центр мгновенно без плавной задержки.",
                CommandPreview = "client.headlerp 1000",
                Category = "Удобство",
                IsSelected = false,
                KeyValues = new() { ["client.headlerp"] = "1000" },
            },
            new()
            {
                Id = "rust_physics_steps",
                Title = "Повышенная точность прыжков (physics.steps 60)",
                Description = "Повышает частоту расчёта физики до 60 шагов — проще запрыгивать на ящики, печи и в окна.",
                CommandPreview = "physics.steps 60",
                Category = "Удобство",
                IsSelected = false,
                KeyValues = new() { ["physics.steps"] = "60" },
            },
            new()
            {
                Id = "rust_shadowdistance",
                Title = "Отключить дальние тени (сильный буст CPU/GPU)",
                Description = "Тени в Rust сильно грузят процессор. Обнуление дистанции даёт заметный прирост FPS на слабых ПК.",
                CommandPreview = "graphics.shadowdistance 0",
                Category = "Для слабых ПК",
                IsSelected = false,
                KeyValues = new() { ["graphics.shadowdistance"] = "0" },
            },
            new()
            {
                Id = "rust_itemskins",
                Title = "Отключить чужие скины предметов",
                Description = "Убирает подгрузки текстур чужих скинов в видеопамять и связанные с этим фризы при встрече игроков.",
                CommandPreview = "graphics.itemskins 0",
                Category = "Для слабых ПК",
                IsSelected = false,
                KeyValues = new() { ["graphics.itemskins"] = "0" },
            },
            new()
            {
                Id = "rust_grass_off",
                Title = "Отключить рендер травы (grass.on false)",
                Description = "Убирает прорисовку травы — ощутимо поднимает FPS на слабых видеокартах.",
                CommandPreview = "grass.on false",
                Category = "Для слабых ПК",
                IsSelected = false,
                KeyValues = new() { ["grass.on"] = "false" },
            },
        ];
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
            string trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (!lines.Any(l => l.Trim().Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                lines.Add(trimmed);
        }

        File.WriteAllLines(cfgPath, lines);
    }

    public static (bool ok, string msg) ApplyRustProfile(string gameDir, IEnumerable<RustCommandOption> selectedOptions, string customCommandsText)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return (false, "Папка Rust не найдена. Укажите путь вручную через «Обзор...».");

        try
        {
            string cfg = Path.Combine(gameDir, "cfg", "client.cfg");
            BackupFileOnce("rust", cfg);

            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var raw = new List<string>();
            int count = 0;

            foreach (var opt in selectedOptions.Where(o => o.IsSelected))
            {
                count++;
                foreach (var (k, v) in opt.KeyValues)
                    kv[k] = v;
                raw.AddRange(opt.RawLines);
            }

            if (!string.IsNullOrWhiteSpace(customCommandsText))
            {
                foreach (var line in customCommandsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    string t = line.Trim();
                    if (string.IsNullOrEmpty(t) || t.StartsWith("//") || t.StartsWith("#")) continue;
                    int space = t.IndexOf(' ');
                    if (space > 0 && !t.StartsWith("bind ", StringComparison.OrdinalIgnoreCase))
                        kv[t[..space].Trim()] = t[(space + 1)..].Trim();
                    else
                        raw.Add(t);
                    count++;
                }
            }

            UpsertCfgLines(cfg, kv, raw);
            SetWindowsHighPerfGpu(Path.Combine(gameDir, "RustClient.exe"));
            return (true, $"Профиль Rust применён ({count} команд/пунктов записано в client.cfg + High Perf GPU).");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка применения профиля Rust: {ex.Message}");
        }
    }

    public static (bool ok, string msg) ApplyProfile(string gameId, string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return (false, "Папка игры не найдена. Укажите путь вручную через «Обзор...».");

        try
        {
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
