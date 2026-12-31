using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace OptiCore.Services;

public sealed class BenchmarkSnapshot
{
    public DateTime Timestamp { get; init; }
    public double TimerResolutionMs { get; init; }
    public double RamBandwidthMbSec { get; init; }
    public double DiskIoMs { get; init; }
    public double FreeRamGb { get; init; }
    public int ProcessCount { get; init; }
}

public static class BenchmarkService
{
    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(out uint minimumResolution, out uint maximumResolution, out uint currentResolution);

    public static double GetCurrentTimerResolutionMs()
    {
        try
        {
            if (NtQueryTimerResolution(out _, out _, out uint current) == 0)
            {
                // Resolution is in 100-nanosecond units
                return Math.Round(current / 10000.0, 2);
            }
        }
        catch { }
        return 15.63;
    }

    public static Task<BenchmarkSnapshot> RunBenchmarkAsync()
    {
        return Task.Run(() =>
        {
            double timerMs = GetCurrentTimerResolutionMs();

            // 1. RAM throughput test (64 MB sequential fill & sum)
            const int sizeBytes = 64 * 1024 * 1024;
            var buffer = new byte[sizeBytes];
            var swRam = Stopwatch.StartNew();
            for (int i = 0; i < buffer.Length; i += 64)
                buffer[i] = (byte)(i & 0xFF);
            long checksum = 0;
            for (int i = 0; i < buffer.Length; i += 64)
                checksum += buffer[i];
            swRam.Stop();
            _ = checksum;
            double ramSec = Math.Max(0.001, swRam.Elapsed.TotalSeconds);
            double ramMbSec = Math.Round((sizeBytes / (1024.0 * 1024.0)) / ramSec, 0);

            // 2. Disk I/O latency test (12 MB temp write + read + delete)
            string tempFile = Path.Combine(Path.GetTempPath(), $"opticore_bench_{Guid.NewGuid():N}.tmp");
            var diskBuf = new byte[12 * 1024 * 1024];
            new Random(42).NextBytes(diskBuf);
            var swDisk = Stopwatch.StartNew();
            try
            {
                using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
                    fs.Write(diskBuf, 0, diskBuf.Length);
                using (var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.None, 65536))
                    _ = fs.Read(diskBuf, 0, diskBuf.Length);
            }
            catch { }
            finally
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
            swDisk.Stop();
            double diskMs = Math.Round(swDisk.Elapsed.TotalMilliseconds, 1);

            // 3. Live RAM & process count
            var live = TelemetryService.GetLiveMetrics();
            int procCount = Process.GetProcesses().Length;

            return new BenchmarkSnapshot
            {
                Timestamp = DateTime.Now,
                TimerResolutionMs = timerMs,
                RamBandwidthMbSec = ramMbSec,
                DiskIoMs = diskMs,
                FreeRamGb = Math.Round(live.RamTotalGb - live.RamUsedGb, 2),
                ProcessCount = procCount,
            };
        });
    }
}
