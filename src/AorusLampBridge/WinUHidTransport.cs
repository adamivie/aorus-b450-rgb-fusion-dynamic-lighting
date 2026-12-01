using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AorusLampBridge;

/// <summary>
/// Presents a HID device through the MIT-licensed WinUHid client (WinUHid.dll) and its UMDF driver.
/// Feature GET/SET requests are answered synchronously on WinUHid's event thread; handlers must be fast and
/// non-blocking (hardware writes happen on a separate worker).
/// </summary>
internal delegate bool SetFeatureHandler(ReadOnlySpan<byte> report);

[SupportedOSPlatform("windows")]
internal sealed unsafe class WinUHidTransport : IDisposable
{
    private const int EventGetFeature = 0x1, EventSetFeature = 0x2;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct DeviceConfig
    {
        public int SupportedEvents;
        public ushort VendorId;
        public ushort ProductId;
        public ushort VersionNumber;
        public ushort ReportDescriptorLength;
        public nint ReportDescriptor;
        public Guid ContainerId;
        public nint InstanceId;
        public nint HardwareIds;
        public uint ReadReportPeriodUs;
    }

    // WINUHID_EVENT (pack 1): Type @0, RequestId @4, ReportId @8, DataLength @9, Data @13 (write events).
    private const int OffType = 0, OffReportId = 8, OffDataLength = 9, OffData = 13;

    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate uint GetVersionFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate nint CreateFn(ref DeviceConfig config);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int StartFn(nint device, nint callback, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void CompleteWriteFn(nint device, nint evt, int success);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void CompleteReadFn(nint device, nint evt, byte* data, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void DeviceFn(nint device);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void EventCallback(nint context, nint device, nint evt);

    private readonly nint library;
    private readonly CompleteWriteFn completeWrite;
    private readonly CompleteReadFn completeRead;
    private readonly DeviceFn stop, destroy;
    private readonly EventCallback callback;   // kept alive for the lifetime of the device
    private readonly Func<byte, byte[]?> getFeature;
    private readonly SetFeatureHandler setFeature;
    private readonly Action<Exception> onError;
    private nint device;
    private bool disposed;

    public uint DriverInterfaceVersion { get; }

    public WinUHidTransport(byte[] reportDescriptor, ushort vendorId, ushort productId, ushort version, Guid containerId,
        string instanceId, Func<byte, byte[]?> getFeature, SetFeatureHandler setFeature, Action<Exception> onError)
    {
        // WINUHID_DEVICE_CONFIG is #pragma pack(1): 4 + 3*2 + 2 + 8 + 16 + 8 + 8 + 4 = 56 bytes on x64.
        if (Marshal.SizeOf<DeviceConfig>() != 56 || Marshal.OffsetOf<DeviceConfig>(nameof(DeviceConfig.ContainerId)) != 20)
            throw new PlatformNotSupportedException("WINUHID_DEVICE_CONFIG layout mismatch.");
        this.getFeature = getFeature;
        this.setFeature = setFeature;
        this.onError = onError;
        string path = Path.Combine(AppContext.BaseDirectory, "WinUHid.dll");
        if (!File.Exists(path)) throw new FileNotFoundException("WinUHid.dll is missing beside the application.", path);
        library = NativeLibrary.Load(path);   // absolute path: no DLL search order involvement
        try
        {
            var getVersion = Export<GetVersionFn>("WinUHidGetDriverInterfaceVersion");
            var create = Export<CreateFn>("WinUHidCreateDevice");
            var start = Export<StartFn>("WinUHidStartDevice");
            completeWrite = Export<CompleteWriteFn>("WinUHidCompleteWriteEvent");
            completeRead = Export<CompleteReadFn>("WinUHidCompleteReadEvent");
            stop = Export<DeviceFn>("WinUHidStopDevice");
            destroy = Export<DeviceFn>("WinUHidDestroyDevice");

            DriverInterfaceVersion = getVersion();
            if (DriverInterfaceVersion == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "The WinUHid driver is not installed or not accessible (run as SYSTEM or Administrator).");

            fixed (byte* desc = reportDescriptor)
            fixed (char* instance = instanceId)
            {
                var config = new DeviceConfig
                {
                    SupportedEvents = EventGetFeature | EventSetFeature,
                    VendorId = vendorId,
                    ProductId = productId,
                    VersionNumber = version,
                    ReportDescriptorLength = checked((ushort)reportDescriptor.Length),
                    ReportDescriptor = (nint)desc,
                    ContainerId = containerId,
                    InstanceId = (nint)instance,
                    HardwareIds = 0,
                    ReadReportPeriodUs = 0,
                };
                device = create(ref config);
            }
            if (device == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "WinUHidCreateDevice failed");

            callback = OnEvent;
            if (start(device, Marshal.GetFunctionPointerForDelegate(callback), 0) == 0)
            {
                int error = Marshal.GetLastPInvokeError();
                destroy(device);
                device = 0;
                throw new Win32Exception(error, "WinUHidStartDevice failed");
            }
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    private T Export<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    private void OnEvent(nint context, nint dev, nint evt)
    {
        try
        {
            byte* e = (byte*)evt;
            int type = *(int*)(e + OffType);
            byte reportId = e[OffReportId];
            if (type == EventGetFeature)
            {
                byte[]? data = null;
                try { data = getFeature(reportId); }
                catch (Exception ex) { onError(ex); }
                if (data is null) { completeRead(dev, evt, null, 0); return; }
                fixed (byte* p = data) completeRead(dev, evt, p, (uint)data.Length);
            }
            else if (type == EventSetFeature)
            {
                uint length = *(uint*)(e + OffDataLength);
                bool ok = false;
                try { ok = length is > 0 and <= 4096 && setFeature(new ReadOnlySpan<byte>(e + OffData, (int)length)); }
                catch (Exception ex) { onError(ex); }
                completeWrite(dev, evt, ok ? 1 : 0);
            }
            else
            {
                completeWrite(dev, evt, 0);
            }
        }
        catch (Exception ex)
        {
            onError(ex);   // never let an exception cross the native callback boundary
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (device != 0)
        {
            stop(device);      // waits for the event thread; no callbacks after this returns
            destroy(device);
            device = 0;
        }
        NativeLibrary.Free(library);
        GC.KeepAlive(callback);
    }
}
