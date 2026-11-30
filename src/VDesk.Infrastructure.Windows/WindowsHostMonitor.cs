using System.Runtime.InteropServices;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Infrastructure.Windows;

/// <summary>
/// Ultra-lightweight Win32 telemetry sampler (GlobalMemoryStatusEx + GetSystemTimes) with zero WMI/PerformanceCounter lag.
/// </summary>
public sealed class WindowsHostMonitor : IHostMonitor
{
    private readonly object _sync = new();
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasBaseline;

    [StructLayout(LayoutKind.Sequential)]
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

        public readonly ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    public Task<HostTelemetry> SampleAsync(CancellationToken ct = default)
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        long totalMb = 0;
        long usedMb = 0;
        if (GlobalMemoryStatusEx(ref mem))
        {
            totalMb = (long)(mem.ullTotalPhys / (1024UL * 1024UL));
            var availMb = (long)(mem.ullAvailPhys / (1024UL * 1024UL));
            usedMb = Math.Max(0, totalMb - availMb);
        }

        double cpuPct = 0;
        if (GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            var idle = idleFt.ToUInt64();
            var kernel = kernelFt.ToUInt64();
            var user = userFt.ToUInt64();

            lock (_sync)
            {
                if (_hasBaseline)
                {
                    var idleDiff = idle - _prevIdle;
                    var totalDiff = (kernel - _prevKernel) + (user - _prevUser);
                    if (totalDiff > 0 && totalDiff >= idleDiff)
                    {
                        cpuPct = Math.Round((double)(totalDiff - idleDiff) * 100.0 / totalDiff, 1);
                    }
                }

                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasBaseline = true;
            }
        }

        return Task.FromResult(new HostTelemetry
        {
            CpuPercent = Math.Clamp(cpuPct, 0, 100),
            TotalMemoryMB = totalMb,
            UsedMemoryMB = usedMb
        });
    }
}
