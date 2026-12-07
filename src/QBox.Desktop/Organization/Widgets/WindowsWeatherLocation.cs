using System.Runtime.InteropServices;

namespace QBox.Desktop.Organization.Widgets;

internal static class WindowsWeatherLocation
{
    private const string Geolocator = "Windows.Devices.Geolocation.Geolocator";
    private static readonly Guid Locator = new("a9c3bf62-4524-4989-8aa9-de019d2e551f");
    private static readonly Guid LocatorStatics = new("9a8e7571-2df5-4591-9f87-eb5fd894e9b7");
    private static readonly Guid Position = new("c18d0454-7d41-4ff7-a957-9dffb4ef7f5b");
    private static readonly Guid Coordinate = new("ee21a3aa-976a-4c70-803d-083ea55bcbc4");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-c000-000000000046");

    // 便携版在前台开关的 UI 线程请求权限，托盘启动与定时刷新仅尝试读取位置。
    internal static async Task RequestAccessAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        nint className = 0, factory = 0, operation = 0;
        var initialized = RoInitialize(0) >= 0;
        if (!initialized) return;
        try
        {
            if (WindowsCreateString(Geolocator, (uint)Geolocator.Length, out className) >= 0 &&
                RoGetActivationFactory(className, in LocatorStatics, out factory) >= 0 &&
                Method<ReadPointer>(factory, 6)(factory, out operation) >= 0)
                await CompleteAsync(operation, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        finally
        {
            Release(operation);
            Release(factory);
            if (className != 0) WindowsDeleteString(className);
            RoUninitialize();
        }
    }

    internal static async Task<(double Latitude, double Longitude)?> ReadAsync(CancellationToken token)
    {
        nint className = 0, instance = 0, locator = 0, operation = 0, result = 0, position = 0, point = 0, coordinate = 0;
        if (RoInitialize(0) < 0) return null;
        try
        {
            // IGeolocator.GetGeopositionAsync(maximumAge, timeout) 使用 100 ns 时基。
            if (WindowsCreateString(Geolocator, (uint)Geolocator.Length, out className) < 0 ||
                RoActivateInstance(className, out instance) < 0 ||
                Marshal.QueryInterface(instance, in Locator, out locator) < 0 ||
                Method<ReadPosition>(locator, 14)(locator, TimeSpan.FromMinutes(5).Ticks, TimeSpan.FromSeconds(6).Ticks, out operation) < 0 ||
                !await CompleteAsync(operation, token) ||
                Method<ReadPointer>(operation, 8)(operation, out result) < 0 ||
                Marshal.QueryInterface(result, in Position, out position) < 0 ||
                Method<ReadPointer>(position, 6)(position, out point) < 0 ||
                Marshal.QueryInterface(point, in Coordinate, out coordinate) < 0 ||
                Method<ReadDouble>(coordinate, 6)(coordinate, out var latitude) < 0 ||
                Method<ReadDouble>(coordinate, 7)(coordinate, out var longitude) < 0) return null;
            return latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180 ? (latitude, longitude) : null;
        }
        finally
        {
            Release(coordinate);
            Release(point);
            Release(position);
            Release(result);
            Release(operation);
            Release(locator);
            Release(instance);
            if (className != 0) WindowsDeleteString(className);
            RoUninitialize();
        }
    }

    private static async Task<bool> CompleteAsync(nint operation, CancellationToken token)
    {
        if (operation == 0 || Marshal.QueryInterface(operation, in AsyncInfo, out var info) < 0) return false;
        try
        {
            var status = Method<ReadStatus>(info, 7);
            while (status(info, out var value) >= 0)
            {
                if (value != 0) return value == 1;
                await Task.Delay(100, token);
            }
            return false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = Method<Cancel>(info, 9)(info);
            throw;
        }
        finally { Release(info); }
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static void Release(nint instance) { if (instance != 0) Marshal.Release(instance); }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadPointer(nint self, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadPosition(nint self, long age, long timeout, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadDouble(nint self, out double value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadStatus(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Cancel(nint self);

    [DllImport("combase.dll")] private static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoActivateInstance(nint name, out nint instance);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string value, uint length, out nint handle);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint handle);
}
