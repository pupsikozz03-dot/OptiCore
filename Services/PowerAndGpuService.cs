using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace OptiCore.Services;

public static class PowerAndGpuService
{
    private const string UltimateGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";
    private const string BalancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string HighPerfGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

    private static string RunPowerCfg(string args)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int oemCp = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
            var psi = new ProcessStartInfo("powercfg", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.GetEncoding(oemCp),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            string outStr = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return outStr;
        }
        catch
        {
            return "";
        }
    }

    public static string GetActiveSchemeGuid()
    {
        string outStr = RunPowerCfg("/getactivescheme");
        var parts = outStr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (Guid.TryParse(part, out var g))
                return g.ToString("D").ToLowerInvariant();
        }
        return "";
    }

    public static bool IsUltimatePerformanceActive()
    {
        string list = RunPowerCfg("/list");
        foreach (var line in list.Split('\n'))
        {
            if (line.Contains('*') &&
                (line.Contains("Ultimate", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Максимальная", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains(UltimateGuid, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    public static (bool ok, string msg) SetUltimatePerformanceAndUnpark(bool enable)
    {
        if (!enable)
        {
            // Restore Balanced scheme and default core parking (10%)
            RunPowerCfg($"/setactive {BalancedGuid}");
            RunPowerCfg($"/setacvalueindex {BalancedGuid} SUB_PROCESSOR CPMINCORES 10");
            RunPowerCfg($"/setacvalueindex {BalancedGuid} SUB_PROCESSOR PROCTHROTTLEMIN 5");
            RunPowerCfg($"/setactive {BalancedGuid}");
            return (true, "Возвращён сбалансированный план питания и стандартная парковка ядер.");
        }

        string list = RunPowerCfg("/list");
        string? targetGuid = null;

        foreach (var line in list.Split('\n'))
        {
            if (line.Contains("Ultimate", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Максимальная", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (Guid.TryParse(tok, out var g))
                    {
                        targetGuid = g.ToString("D");
                        break;
                    }
                }
            }
            if (targetGuid != null) break;
        }

        if (targetGuid == null)
        {
            string dup = RunPowerCfg($"/duplicatescheme {UltimateGuid}");
            foreach (var tok in dup.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (Guid.TryParse(tok, out var g))
                {
                    targetGuid = g.ToString("D");
                    break;
                }
            }
        }

        targetGuid ??= HighPerfGuid;

        // Unpark all CPU cores (100% min cores, 100% min processor state)
        RunPowerCfg($"/setacvalueindex {targetGuid} SUB_PROCESSOR CPMINCORES 100");
        RunPowerCfg($"/setdcvalueindex {targetGuid} SUB_PROCESSOR CPMINCORES 100");
        RunPowerCfg($"/setacvalueindex {targetGuid} SUB_PROCESSOR PROCTHROTTLEMIN 100");
        RunPowerCfg($"/setactive {targetGuid}");

        return (true, "Включена схема «Максимальная производительность» и разблокированы все ядра CPU.");
    }

    public static bool IsNvidiaFpsBoostApplied()
    {
        var gpu = TelemetryService.DetectGpus();
        if (!gpu.HasNvidia || gpu.NvidiaAdapterSubkeys.Count == 0) return false;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(gpu.NvidiaAdapterSubkeys[0]);
            var pm = key?.GetValue("PowerMizerLevel");
            return pm is int val && val == 1;
        }
        catch
        {
            return false;
        }
    }

    public static (bool ok, string msg) ApplyNvidiaFpsBoost(bool revert)
    {
        var gpu = TelemetryService.DetectGpus();
        if (!gpu.HasNvidia)
            return (false, "Видеокарта NVIDIA не обнаружена на этом ПК.");

        if (!TelemetryService.IsAdmin())
            return (false, "Для изменения параметров драйвера NVIDIA требуются права Администратора.");

        try
        {
            foreach (var subkeyPath in gpu.NvidiaAdapterSubkeys)
            {
                using var key = Registry.LocalMachine.OpenSubKey(subkeyPath, writable: true);
                if (key == null) continue;

                if (revert)
                {
                    key.DeleteValue("PowerMizerEnable", throwOnMissingValue: false);
                    key.DeleteValue("PowerMizerLevel", throwOnMissingValue: false);
                    key.DeleteValue("PowerMizerLevelAC", throwOnMissingValue: false);
                    key.DeleteValue("PerfLevelSrc", throwOnMissingValue: false);
                    key.DeleteValue("RmGpsPsEnablePerCpuCoreDpc", throwOnMissingValue: false);
                }
                else
                {
                    // Prefer Maximum Performance + Per-CPU-core DPC latency reduction
                    key.SetValue("PowerMizerEnable", 1, RegistryValueKind.DWord);
                    key.SetValue("PowerMizerLevel", 1, RegistryValueKind.DWord);
                    key.SetValue("PowerMizerLevelAC", 1, RegistryValueKind.DWord);
                    key.SetValue("PerfLevelSrc", 0x2222, RegistryValueKind.DWord);
                    key.SetValue("RmGpsPsEnablePerCpuCoreDpc", 1, RegistryValueKind.DWord);
                }
            }

            // Hardware-Accelerated GPU Scheduling & TDR stability
            using (var gfxKey = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers"))
            {
                if (revert)
                {
                    gfxKey.DeleteValue("TdrDelay", throwOnMissingValue: false);
                }
                else
                {
                    gfxKey.SetValue("HwSchMode", 2, RegistryValueKind.DWord);
                    gfxKey.SetValue("TdrDelay", 10, RegistryValueKind.DWord);
                }
            }

            // Disable NVIDIA Telemetry Container background service if present
            using (var nvTel = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\NvTelemetryContainer", writable: true))
            {
                if (nvTel != null)
                {
                    nvTel.SetValue("Start", revert ? 2 : 4, RegistryValueKind.DWord);
                }
            }

            return revert
                ? (true, "Настройки драйвера NVIDIA возвращены к стандартным (перезагрузите ПК для полного применения).")
                : (true, "Применена автонастройка NVIDIA под максимум FPS: PowerMizer Max Perf, HAGS, снижение DPC-задержек и отключение телеметрии.");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка настройки NVIDIA: {ex.Message}");
        }
    }
}
