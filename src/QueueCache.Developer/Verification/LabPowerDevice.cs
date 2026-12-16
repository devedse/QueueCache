using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace QueueCache.Developer.Verification;

/// <summary>Handles to the Lab power device (driver/powerlab/powerlab.h). <see cref="Data"/> opens the top of its
/// stack, through the QueueCache filter, exclusively. The control device is outside that stack and answers while a
/// power request or a held write keeps QueueCache's request worker busy.</summary>
[SupportedOSPlatform("windows")]
internal sealed class LabPowerDevice : IDisposable
{
    private static readonly Guid DataInterface = new("302a0ff8-fe7e-4ef9-9903-119500ba0da1");
    private const string ControlPath = @"\\.\QueueCachePowerLabControl";
    private const uint QueryCode = (0x22u << 16) | (1u << 14) | (0x880u << 2);
    private const uint RequestCode = (0x22u << 16) | (2u << 14) | (0x881u << 2);
    private const uint ArmCode = (0x22u << 16) | (2u << 14) | (0x882u << 2);
    private const uint ReleaseCode = (0x22u << 16) | (2u << 14) | (0x883u << 2);
    private const int NotFound = 1168; // ERROR_NOT_FOUND: no held write.
    private readonly SafeFileHandle control;
    public SafeFileHandle Data { get; }
    public string Path { get; }

    private LabPowerDevice(string path, SafeFileHandle control, SafeFileHandle data)
    {
        Path = path;
        this.control = control;
        Data = data;
    }

    /// <summary>Waits for the started device's interface, then opens both handles and checks they reach one device.</summary>
    public static async Task<LabPowerDevice> OpenAsync(TimeSpan wait)
    {
        var watch = Stopwatch.StartNew();
        string? path;
        while ((path = FindInterface()) is null)
        {
            if (watch.Elapsed > wait)
                throw new TimeoutException("The Lab power device did not start. Check Device Manager (System devices) for its status.");
            await Task.Delay(100);
        }
        var control = OpenControl(throwOnMissing: true)!;
        try
        {
            var data = Open(path, exclusive: true);
            try
            {
                var device = new LabPowerDevice(path, control, data);
                // Through QueueCache: a read-only control it passes down unchanged.
                if (Query(data).Instance != device.Sample().Instance)
                    throw new IOException("The Lab power device's data and control handles reach different devices.");
                return device;
            }
            catch { data.Dispose(); throw; }
        }
        catch { control.Dispose(); throw; }
    }

    public static SafeFileHandle? OpenControl(bool throwOnMissing)
    {
        var handle = CreateFileW(ControlPath, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (!throwOnMissing && error is 2 or 3) return null;
        throw new Win32Exception(error, "Cannot open the Lab power device's control device.");
    }

    public DevicePowerSample Sample() => Query(control);

    public void Request(ulong state)
    {
        if (state is not (DevicePowerPlan.D0 or DevicePowerPlan.D3)) throw new ArgumentOutOfRangeException(nameof(state));
        var input = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(input, (uint)state);
        Control(control, RequestCode, input, []);
    }

    /// <summary>-1 disables an offset.</summary>
    public void Arm(long hold, long fail)
    {
        var input = new byte[2 * sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(input, hold);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(sizeof(long)), fail);
        Control(control, ArmCode, input, []);
    }

    /// <summary>False when no write was held (it may have timed out).</summary>
    public bool Release()
    {
        if (DeviceIoControl(control, ReleaseCode, [], 0, [], 0, out _, IntPtr.Zero)) return true;
        var error = Marshal.GetLastWin32Error();
        return error == NotFound ? false : throw new Win32Exception(error, "Releasing the held write failed.");
    }

    /// <summary>Polls until no power request is outstanding.</summary>
    public async Task<DevicePowerSample> SettledAsync(TimeSpan wait)
    {
        var watch = Stopwatch.StartNew();
        for (; ; )
        {
            var sample = Sample();
            if (sample.Pending == 0) return sample;
            if (watch.Elapsed > wait)
                throw new TimeoutException("A power request to the Lab power device did not complete.");
            await Task.Delay(20);
        }
    }

    /// <summary>Polls until <paramref name="done"/> or the time runs out; returns the last sample either way.</summary>
    public async Task<DevicePowerSample> WaitAsync(Func<DevicePowerSample, bool> done, TimeSpan wait)
    {
        var watch = Stopwatch.StartNew();
        for (; ; )
        {
            var sample = Sample();
            if (done(sample) || watch.Elapsed > wait) return sample;
            await Task.Delay(10);
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> bytes) => Transfer(offset, bytes.Length, bytes, null);
    public byte[] Read(long offset, int length)
    {
        var bytes = new byte[length];
        Transfer(offset, length, default, bytes);
        return bytes;
    }

    private unsafe void Transfer(long offset, int length, ReadOnlySpan<byte> source, byte[]? destination)
    {
        var buffer = NativeMemory.AlignedAlloc((nuint)length, 4096);
        try
        {
            var span = new Span<byte>(buffer, length);
            source.CopyTo(span);
            var overlapped = new NativeOverlapped { OffsetLow = (int)(offset & 0xFFFFFFFF), OffsetHigh = (int)(offset >> 32) };
            var done = destination is null
                ? WriteFile(Data, (IntPtr)buffer, (uint)length, out var count, ref overlapped)
                : ReadFile(Data, (IntPtr)buffer, (uint)length, out count, ref overlapped);
            if (!done) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Lab power device {(destination is null ? "write" : "read")} at {offset} failed.");
            if (count != length) throw new IOException($"Lab power device transfer at {offset}: {count} of {length} bytes.");
            if (destination is not null) span.CopyTo(destination);
        }
        finally { NativeMemory.AlignedFree(buffer); }
    }

    private static DevicePowerSample Query(SafeFileHandle handle)
    {
        var reply = new byte[DevicePowerPlan.ReplyBytes];
        var bytes = Control(handle, QueryCode, [], reply);
        return DevicePowerPlan.Decode(reply.AsSpan(0, (int)bytes));
    }

    private static uint Control(SafeFileHandle handle, uint code, byte[] input, byte[] output)
    {
        if (!DeviceIoControl(handle, code, input, (uint)input.Length, output, (uint)output.Length, out var bytes, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Lab power device control 0x{code:X8} failed.");
        return bytes;
    }

    private static SafeFileHandle Open(string path, bool exclusive)
    {
        var handle = CreateFileW(path, 0xC0000000, exclusive ? 0u : 3u, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, "Cannot open the Lab power device exclusively.");
    }

    /// <summary>The one present device interface, or null while none is present. More than one is an error.</summary>
    private static string? FindInterface()
    {
        var guid = DataInterface;
        var result = CM_Get_Device_Interface_List_SizeW(out var chars, ref guid, null, 0);
        if (result != 0) throw new IOException($"Cannot list Lab power device interfaces (CONFIGRET 0x{result:X}).");
        if (chars <= 1) return null;
        var list = new char[chars];
        result = CM_Get_Device_Interface_ListW(ref guid, null, list, chars, 0);
        if (result == 0x1A /* CR_BUFFER_SMALL: one appeared meanwhile */) return null;
        if (result != 0) throw new IOException($"Cannot list Lab power device interfaces (CONFIGRET 0x{result:X}).");
        var paths = new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return paths.Length switch
        {
            0 => null,
            1 => paths[0],
            _ => throw new IOException($"{paths.Length} Lab power devices are present; expected one.")
        };
    }

    public void Dispose()
    {
        Data.Dispose();
        control.Dispose();
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint chars, ref Guid guid, string? device, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid guid, string? device, [Out] char[] buffer, uint chars, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, uint inputBytes, [Out] byte[] output, uint outputBytes, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle file, IntPtr buffer, uint length, out uint written, ref NativeOverlapped overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle file, IntPtr buffer, uint length, out uint read, ref NativeOverlapped overlapped);
}
