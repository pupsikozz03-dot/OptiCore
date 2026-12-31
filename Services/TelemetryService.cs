using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace OptiCore.Services;

public sealed class GpuVendorInfo
{
    public bool HasNvidia { get; init; }
    public bool HasAmd { get; init; }
    public bool HasIntel { get; init; }
    public string PrimaryGpuName { get; init; } = "Standard Display Adapter";
    public List<string> NvidiaAdapterSubkeys { get; init; } = [];
}

public sealed class HardwareSummary
{
    public string OsName { get; init; } = "";
    public string CpuName { get; init; } = "";
    public int CpuCores { get; init; }
    public string GpuName { get; init; } = "";
    public string PowerPlan { get; init; } = "";
    public bool IsAdmin { get; init; }
}

public sealed class DiskMetric
{
    public string Drive { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Exists { get; init; }
    public double TotalGb { get; init; }
    public double UsedGb { get; init; }
    public double FreeGb { get; init; }
    public double Percent { get; init; }
    public string PercentText => $"{Percent:0.#}%";
    public string MetaText => $"Свободно {FreeGb:0.##} из {TotalGb:0.##} ГБ";
}

public sealed class LiveMetrics
{
    public int CpuPercent { get; init; }
    public double RamTotalGb { get; init; }
    public double RamUsedGb { get; init; }
    public double RamFreeGb { get; init; }
    public int RamPercent { get; init; }
    public List<DiskMetric> Disks { get; init; } = [];
    public bool IsAdmin { get; init; }
}

public static class TelemetryService
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    private static ulong _prevIdle;
    private static ulong _prevKernel;
    private static ulong _prevUser;
    private static bool _hasPrevCpu;

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    public static bool IsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static int GetCpuUsagePercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        ulong idle = ToUInt64(idleFt);
        ulong kernel = ToUInt64(kernelFt);
        ulong user = ToUInt64(userFt);

        if (!_hasPrevCpu)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return 0;
        }

        ulong idleDiff = idle - _prevIdle;
        ulong kernelDiff = kernel - _prevKernel;
        ulong userDiff = user - _prevUser;
        ulong total = kernelDiff + userDiff;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        if (total == 0) return 0;
        double busy = (double)(total - idleDiff) / total * 100.0;
        return Math.Clamp((int)Math.Round(busy), 0, 100);
    }

    public static GpuVendorInfo DetectGpus()
    {
        bool hasNv = false, hasAmd = false, hasIntel = false;
        var names = new List<string>();
        var nvSubkeys = new List<string>();
        const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(classPath);
            if (root != null)
            {
                foreach (var sub in root.GetSubKeyNames())
                {
                    if (!int.TryParse(sub, out _)) continue;
                    using var adapter = root.OpenSubKey(sub);
                    if (adapter == null) continue;
                    string desc = adapter.GetValue("DriverDesc")?.ToString()?.Trim() ?? "";
                    string prov = adapter.GetValue("ProviderName")?.ToString()?.Trim() ?? "";
                    if (string.IsNullOrEmpty(desc)) continue;

                    if (!names.Contains(desc, StringComparer.OrdinalIgnoreCase))
                        names.Add(desc);

                    string combined = $"{desc} {prov}".ToLowerInvariant();
                    if (combined.Contains("nvidia"))
                    {
                        hasNv = true;
                        nvSubkeys.Add($@"{classPath}\{sub}");
                    }
                    else if (combined.Contains("amd") || combined.Contains("radeon") || combined.Contains("advanced micro"))
                    {
                        hasAmd = true;
                    }
                    else if (combined.Contains("intel"))
                    {
                        hasIntel = true;
                    }
                }
            }
        }
        catch { }

        return new GpuVendorInfo
        {
            HasNvidia = hasNv,
            HasAmd = hasAmd,
            HasIntel = hasIntel,
            PrimaryGpuName = names.FirstOrDefault() ?? "Standard Display Adapter",
            NvidiaAdapterSubkeys = nvSubkeys,
        };
    }

    public static HardwareSummary GetHardwareSummary()
    {
        string cpuName = "Unknown CPU";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpuName = key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? cpuName;
        }
        catch { }

        var gpu = DetectGpus();
        string gpuName = gpu.PrimaryGpuName;

        string powerPlan = GetActivePowerPlan();
        var ver = Environment.OSVersion.Version;
        string winLabel = ver.Build >= 22000
            ? $"Windows 11 (Build {ver.Build})"
            : $"Windows 10 (Build {ver.Build})";

        return new HardwareSummary
        {
            OsName = winLabel,
            CpuName = cpuName,
            CpuCores = Environment.ProcessorCount,
            GpuName = gpuName,
            PowerPlan = powerPlan,
            IsAdmin = IsAdmin(),
        };
    }

    public static string GetActivePowerPlan()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int oemCp = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
            var psi = new ProcessStartInfo("powercfg", "/getactivescheme")
            {
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.GetEncoding(oemCp),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "Unknown";
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            int open = output.LastIndexOf('(');
            int close = output.LastIndexOf(')');
            if (open >= 0 && close > open)
                return output.Substring(open + 1, close - open - 1).Trim();
        }
        catch { }
        return "Balanced";
    }

    public static List<DiskMetric> GetFixedDisks()
    {
        var list = new List<DiskMetric>();
        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        foreach (var di in DriveInfo.GetDrives())
        {
            if (di.DriveType != DriveType.Fixed || !di.IsReady) continue;
            double total = Math.Round(di.TotalSize / (1024.0 * 1024 * 1024), 2);
            double free = Math.Round(di.AvailableFreeSpace / (1024.0 * 1024 * 1024), 2);
            double used = Math.Round(total - free, 2);
            double pct = total > 0 ? Math.Round(used / total * 100.0, 1) : 0;
            string letter = di.Name.TrimEnd('\\');
            bool isSys = string.Equals(di.Name, sysRoot, StringComparison.OrdinalIgnoreCase);
            list.Add(new DiskMetric
            {
                Drive = letter,
                Label = isSys ? $"Диск {letter} (Система)" : $"Диск {letter}",
                Exists = true,
                TotalGb = total,
                UsedGb = used,
                FreeGb = free,
                Percent = pct,
            });
        }
        return list;
    }

    public static LiveMetrics GetLiveMetrics()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);
        double totalGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024 * 1024), 2);
        double freeGb = Math.Round(mem.ullAvailPhys / (1024.0 * 1024 * 1024), 2);
        double usedGb = Math.Round(totalGb - freeGb, 2);

        return new LiveMetrics
        {
            CpuPercent = GetCpuUsagePercent(),
            RamTotalGb = totalGb,
            RamUsedGb = usedGb,
            RamFreeGb = freeGb,
            RamPercent = (int)mem.dwMemoryLoad,
            Disks = GetFixedDisks(),
            IsAdmin = IsAdmin(),
        };
    }
}
