using System.Runtime.InteropServices;

namespace QBox.Desktop;

internal static class GraphicsMetrics
{
    // GPU 计数器首次初始化较慢，主动诊断时才加载，日常只统计进程自身资源。
    private static readonly bool GpuEnabled = Environment.GetEnvironmentVariable("QBOX_GPU_METRICS") == "1";

    public static string Sample()
    {
        var process = GetCurrentProcess();
        var graphics = $"gdi={GetGuiResources(process, 0)} user={GetGuiResources(process, 1)} wc={WriteCombinedBytes() >> 20}";
        if (!GpuEnabled) return graphics;
        nint query = 0;
        try
        {
            if (PdhOpenQueryW(null, 0, out query) == 0 &&
                PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Shared Usage", 0, out var shared) == 0 &&
                PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Total Committed", 0, out var committed) == 0 &&
                PdhCollectQueryData(query) == 0)
                return $"{graphics} gpuShared={ReadMiB(shared)} gpuCommit={ReadMiB(committed)}";
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { }
        finally { if (query != 0) PdhCloseQuery(query); }
        return graphics + " gpuShared=-1 gpuCommit=-1";
    }

    // 仅统计本进程已提交且标有 PAGE_WRITECOMBINE 的私有区域，不能据此推断显存总量。
    private static long WriteCombinedBytes()
    {
        long total = 0;
        nuint address = 0;
        var size = (nuint)Marshal.SizeOf<Region>();
        while (VirtualQuery(address, out var region, size) == size)
        {
            var next = region.Base + region.Size;
            if (next <= address) break;
            if (region.Type == 0x20000 && region.State == 0x1000 && (region.Protect & 0x400) != 0)
                total += (long)region.Size;
            address = next;
        }
        return total;
    }

    private static long ReadMiB(nint counter)
    {
        const uint large = 0x400, moreData = 0x800007D2;
        uint bytes = 0;
        if (PdhGetFormattedCounterArrayW(counter, large, ref bytes, out _, 0) != moreData ||
            bytes is 0 or > 1048576) return -1;
        var buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            var stride = Marshal.SizeOf<Item>();
            if (PdhGetFormattedCounterArrayW(counter, large, ref bytes, out var count, buffer) != 0 ||
                count > bytes / stride) return -1;
            // 同一进程在多个图形适配器上可能各有一条实例。
            var prefix = $"pid_{Environment.ProcessId}_";
            long total = 0;
            var found = false;
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<Item>(buffer + i * stride);
                if (item.Status > 1 || Marshal.PtrToStringUni(item.Name)?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) != true) continue;
                found = true;
                total += item.Value;
            }
            return found ? total >> 20 : -1;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Region
    {
        public nuint Base, Allocation;
        public uint Initial;
        public nuint Size;
        public uint State, Protect, Type;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Item { public nint Name; public uint Status; public long Value; }
    [DllImport("kernel32")] private static extern nuint VirtualQuery(nuint address, out Region region, nuint size);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("user32")] private static extern uint GetGuiResources(nint handle, uint flags);
    [DllImport("pdh", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(nint query, string name, nint user, out nint counter);
    [DllImport("pdh")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh", ExactSpelling = true)] private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint buffer);
    [DllImport("pdh")] private static extern uint PdhCloseQuery(nint query);
}
