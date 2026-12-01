using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using AorusLampBridge.Core;

namespace AorusLampBridge;

public sealed class PawnIoException : IOException
{
    public int Status { get; }
    public PawnIoException(string operation, int status)
        : base($"{operation}: NTSTATUS 0x{unchecked((uint)status):X8} ({Describe(status)})") => Status = status;

    private static string Describe(int status)
    {
        try { return new Win32Exception((int)RtlNtStatusToDosError(status)).Message; }
        catch { return "unknown"; }
    }

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}

public sealed record PawnIoIdentity(ushort SmbusIoBase, ushort VendorId, ushort DeviceId, ushort SubsystemVendorId, ushort SubsystemDeviceId)
{
    public override string ToString() =>
        $"PIIX4 SMBus at I/O 0x{SmbusIoBase:X4}, PCI {VendorId:X4}:{DeviceId:X4}, subsystem {SubsystemVendorId:X4}:{SubsystemDeviceId:X4}";
}

/// <summary>
/// Hardware backend: installed PawnIOLib + the official signed SmbusPIIX4 module.
/// Hard-wired to 7-bit address 0x68 on FCH SMBus port 0. Construction performs no SMBus transaction;
/// only <see cref="WritePair"/>, <see cref="Apply"/> and <see cref="ReadFirmwareVersion"/> touch the bus, each with
/// a fixed or validated command. There is no general read, quick-command or scan path.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PawnIoBus : IFusion2Bus, IDisposable
{
    /// <summary>SmbusPIIX4.bin from PawnIO.Modules releases 0.2.11 and 0.2.12 (identical binary).</summary>
    public const string ModuleSha256 = "91F9B4B1C39E3D399CE48477A89D8F6BD3E58A2241064A4DAEC3A1513DFF56E5";
    private const uint ExpectedPciId = 0x790B1022;          // AMD FCH SMBus controller (B450 / Promontory platforms)
    private const ushort GigabyteSubsystemVendor = 0x1458;
    private const int Port = 0;                             // primary FCH SMBus port

    private readonly object gate = new();
    private readonly Mutex busMutex;
    private readonly nint library;
    private readonly CloseFn close;
    private readonly ExecuteFn execute;
    private nint executor;
    private int ownerThread;
    private bool disposed;

    public PawnIoIdentity Identity { get; }
    public string LibraryPath { get; }
    public string? LibraryVersion { get; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int OpenFn(out nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int LoadFn(nint handle, [In] byte[] blob, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CloseFn(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
    private delegate int ExecuteFn(nint handle, [MarshalAs(UnmanagedType.LPStr)] string name,
        [In] ulong[] input, nuint inputCount, [Out] ulong[] output, nuint outputCount, out nuint written);

    public static string DefaultLibraryPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");

    public static byte[] ReadVerifiedModule(string modulePath)
    {
        byte[] module = File.ReadAllBytes(modulePath);
        string hash = Convert.ToHexString(SHA256.HashData(module));
        if (!string.Equals(hash, ModuleSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SmbusPIIX4 module hash {hash} does not match the pinned {ModuleSha256}.");
        return module;
    }

    public PawnIoBus(string modulePath, string? libraryPath = null)
    {
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("A 64-bit process is required.");
        LibraryPath = Path.GetFullPath(libraryPath ?? DefaultLibraryPath());
        if (!File.Exists(LibraryPath)) throw new FileNotFoundException("PawnIO is not installed (PawnIOLib.dll not found).", LibraryPath);
        LibraryVersion = FileVersionInfo.GetVersionInfo(LibraryPath).FileVersion;
        byte[] module = ReadVerifiedModule(modulePath);

        busMutex = SmbusMutex.OpenOrCreate();
        try
        {
            library = NativeLibrary.Load(LibraryPath);
            close = Export<CloseFn>("pawnio_close_nt");
            execute = Export<ExecuteFn>("pawnio_execute_nt");
            Check(Export<OpenFn>("pawnio_open_nt")(out executor), "Open PawnIO (administrator rights required)");
            Check(Export<LoadFn>("pawnio_load_nt")(executor, module, (nuint)module.Length), "Load signed SmbusPIIX4 module");

            // Identity reads PCI configuration space only; no SMBus traffic.
            using (Lock(selectPort: false))
            {
                ulong[] id = Execute("ioctl_identity", [], 3);
                uint pci = (uint)id[2];
                Identity = new((ushort)id[1], (ushort)pci, (ushort)(pci >> 16), (ushort)(id[2] >> 32), (ushort)(id[2] >> 48));
            }
            if (((uint)Identity.DeviceId << 16 | Identity.VendorId) != ExpectedPciId)
                throw new InvalidDataException($"Unexpected SMBus controller ({Identity}); expected PCI 1022:790B.");
            if (Identity.SubsystemVendorId != GigabyteSubsystemVendor)
                throw new InvalidDataException($"SMBus subsystem vendor is {Identity.SubsystemVendorId:X4}, not Gigabyte (1458).");
        }
        catch
        {
            if (executor != 0) close?.Invoke(executor);
            if (library != 0) NativeLibrary.Free(library);
            busMutex.Dispose();
            throw;
        }
    }

    private T Export<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    public IDisposable Acquire() => Lock(selectPort: true);

    private IDisposable Lock(bool selectPort)
    {
        Monitor.Enter(gate);
        bool held = false;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (ownerThread != 0) throw new InvalidOperationException("Nested SMBus transactions are not supported.");
            if (!SmbusMutex.TryWait(busMutex, TimeSpan.FromSeconds(2), out _))
                throw new TimeoutException($"SMBus mutex {SmbusMutex.Name} is held by another application.");
            held = true;
            ownerThread = Environment.CurrentManagedThreadId;
            int previous = Port;
            if (selectPort)
            {
                Execute("ioctl_set_sleep_mode", [1], 0);
                previous = checked((int)Execute("ioctl_piix4_port_sel", [unchecked((ulong)-1L)], 1)[0]);
                if (previous != Port) Execute("ioctl_piix4_port_sel", [(ulong)Port], 1);
            }
            return new Lease(this, previous);
        }
        catch
        {
            if (held) { ownerThread = 0; busMutex.ReleaseMutex(); }
            Monitor.Exit(gate);
            throw;
        }
    }

    private sealed class Lease(PawnIoBus bus, int previousPort) : IDisposable
    {
        private bool released;
        public void Dispose()
        {
            if (released) return;
            released = true;
            try { if (previousPort != Port) bus.Execute("ioctl_piix4_port_sel", [(ulong)previousPort], 1); }
            finally
            {
                bus.ownerThread = 0;
                bus.busMutex.ReleaseMutex();
                Monitor.Exit(bus.gate);
            }
        }
    }

    public void WritePair(byte command, ReadOnlySpan<byte> payload32)
    {
        if (!Fusion2Protocol.IsPairCommand(command))
            throw new ArgumentOutOfRangeException(nameof(command), $"0x{command:X2} is not a Fusion 2 slot-pair command.");
        if (payload32.Length != Fusion2Protocol.PairSize)
            throw new ArgumentException("Slot-pair payload must be exactly 32 bytes.", nameof(payload32));
        Execute("ioctl_smbus_xfer", PawnIoPacking.BlockWrite(Fusion2Protocol.SmbusAddress, command, payload32), 0);
    }

    public uint ReadFirmwareVersion()
    {
        ulong[] cells = Execute("ioctl_smbus_xfer", PawnIoPacking.BlockRead(Fusion2Protocol.SmbusAddress, Fusion2Protocol.FirmwareCommand), 5);
        return Fusion2Protocol.ParseFirmware(PawnIoPacking.UnpackBlock(cells));
    }

    public void Apply() =>
        Execute("ioctl_smbus_xfer", PawnIoPacking.WordWrite(Fusion2Protocol.SmbusAddress,
            Fusion2Protocol.ApplyCommand, Fusion2Protocol.ApplyValue), 0);

    private ulong[] Execute(string name, ulong[] input, int outputCount)
    {
        if (ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("The SMBus mutex must be held for every PawnIO call.");
        ulong[] output = new ulong[outputCount];
        Check(execute(executor, name, input, (nuint)input.Length, output, (nuint)output.Length, out nuint written), name);
        if (written != (nuint)outputCount) throw new IOException($"{name} returned {written} cells; expected {outputCount}.");
        return output;
    }

    private static void Check(int status, string operation)
    {
        if (status < 0) throw new PawnIoException(operation, status);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            try { if (executor != 0) Check(close(executor), "Close PawnIO"); }
            finally
            {
                executor = 0;
                NativeLibrary.Free(library);
                busMutex.Dispose();
            }
        }
    }
}
