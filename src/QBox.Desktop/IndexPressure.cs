using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QBox.Desktop;

internal sealed class IndexPressure : IDisposable
{
    private nint _query, _idle;
    private long _resumeAt;
    public int Memory { get; private set; }
    public int Disk { get; private set; } = -1;
    public bool Busy => Environment.TickCount64 < _resumeAt;
    public int Delay => Memory >= 90 ? 5000 : Busy ? 3000 : Memory >= 75 ? 1500 : 750;

    // 后台模式同时降低 CPU 和 I/O 调度优先级，仅用于独立的索引进程。
    public IndexPressure()
    {
        if (!SetPriorityClass(GetCurrentProcess(), 0x00100000)) Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        try
        {
            if (PdhOpenQueryW(null, 0, out _query) == 0 &&
                PdhAddEnglishCounterW(_query, @"\PhysicalDisk(_Total)\% Idle Time", 0, out _idle) == 0)
                PdhCollectQueryData(_query);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { _idle = 0; }
    }

    public static int Load()
    {
        MemoryStatus status = new() { Size = 64 };
        return GlobalMemoryStatusEx(ref status) ? status.Load : 0;
    }

    public void Sample()
    {
        Memory = Load();
        Disk = -1;
        if (_idle != 0 && PdhCollectQueryData(_query) == 0 &&
            PdhGetFormattedCounterValue(_idle, 0x200, 0, out var idle) == 0 && idle.Status <= 1)
            Disk = Math.Clamp(100 - (int)idle.Value, 0, 100);
        _resumeAt = ResumeTime(_resumeAt, Environment.TickCount64, Memory, Disk);
    }

    public static long ResumeTime(long previous, long now, int memory, int disk) =>
        memory >= 85 || disk >= 85 ? now + 20000 : previous;

    public static bool CanMerge(int records, long logBytes, bool busy, long quietMs) =>
        !busy && (records >= 30000 || (quietMs >= 15000 && (records >= 10000 || logBytes >= 32L * 1024 * 1024)));

    public void Dispose() { if (_query != 0) PdhCloseQuery(_query); }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct MemoryStatus { public int Size, Load; }
    [StructLayout(LayoutKind.Explicit)]
    private struct Counter { [FieldOffset(0)] public uint Status; [FieldOffset(8)] public double Value; }
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32")] private static extern bool SetPriorityClass(nint process, uint priority);
    [DllImport("kernel32")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("pdh", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint PdhAddEnglishCounterW(nint query, string name, nint user, out nint counter);
    [DllImport("pdh")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh")] private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out Counter value);
    [DllImport("pdh")] private static extern uint PdhCloseQuery(nint query);
}

internal static class IndexMetrics
{
    private static readonly object Gate = new();
    public static string Snapshot()
    {
        using var process = Process.GetCurrentProcess();
        return $"ws={process.WorkingSet64 >> 20} private={process.PrivateMemorySize64 >> 20} heap={GC.GetTotalMemory(false) >> 20} committedGC={GC.GetGCMemoryInfo().TotalCommittedBytes >> 20} peakWS={process.PeakWorkingSet64 >> 20}";
    }

    public static void Write(string directory, string role, string stage, long started, string before)
    {
        // 按进程分文件，最多保留两代。只记录卷号和计数，禁止写入文件名、查询或笔记。
        try
        {
            var path = Path.Combine(directory, $"index-{role}.log");
            lock (Gate)
            {
                if (File.Exists(path) && new FileInfo(path).Length >= 512 * 1024) File.Move(path, path + ".1", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {stage} pid={Environment.ProcessId} ms={Environment.TickCount64-started} mem={IndexPressure.Load()}% MiB [{before}] -> [{Snapshot()}]{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }
}
