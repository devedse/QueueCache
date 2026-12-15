using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QueueCache.Operations;

/// <summary>Owns one unbuffered file handle and one page-aligned transfer buffer. Never targets a device.</summary>
internal sealed class AlignedFile : IDisposable
{
    private readonly SafeFileHandle handle;
    private readonly IntPtr memory;
    private readonly int capacity;
    private readonly int alignment;
    /// <param name="sharedReadOnly">Open an existing file for reading only, sharing it with applications that
    /// still hold it open.</param>
    /// <param name="shareRead">Let a separate read-only handle read the file while this one writes.</param>
    /// <param name="shareAll">Share read, write and delete, so another handle can write while this one is busy
    /// (trim-cache: a write to a range whose TRIM is still outstanding).</param>
    public AlignedFile(string path, int capacity, bool create, int alignment = 4096, bool sharedReadOnly = false,
        bool shareRead = false, bool shareAll = false, bool writeThrough = false)
    {
        if (alignment is not (512 or 4096))
            throw new ArgumentOutOfRangeException(nameof(alignment));
        if (sharedReadOnly && create)
            throw new ArgumentException("A shared read-only handle cannot create a file.");
        this.alignment = alignment;
        if (capacity <= 0 || capacity % 4096 != 0)
            throw new ArgumentException("Transfer buffer must be 4 KiB aligned.");
        this.capacity = capacity;
        handle = CreateFileW(path, sharedReadOnly ? 0x80000000 : 0xC0000000, sharedReadOnly || shareAll ? 7u : shareRead ? 1u : 0u, IntPtr.Zero,
            create ? 1u : 3u, 0x20000000u | (writeThrough ? 0x80000000u : 0u), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }
        memory = VirtualAlloc(IntPtr.Zero, (nuint)capacity, 0x3000, 4);
        if (memory == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }
    }
    /// <summary>Allocates the file's clusters up front, leaving its end of file unchanged, so NTFS places them in one
    /// run when it can instead of growing the file into whatever gap follows its first clusters.</summary>
    public void Reserve(long bytes)
    {
        if (!SetFileInformationByHandle(handle, 5 /* FileAllocationInfo */, ref bytes, sizeof(long)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    /// <summary>The native transfer buffer (tests that modify it while a read is in flight).</summary>
    internal IntPtr TransferBuffer => memory;
    public void Write(long offset, byte[] data)
    {
        Seek(offset, data.Length);
        Marshal.Copy(data, 0, memory, data.Length);
        if (!WriteFile(handle, memory, (uint)data.Length, out var count, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (count != data.Length)
            throw new IOException("Short unbuffered write.");
    }
    /// <summary>Fills the transfer buffer without writing, so <see cref="WritePrepared"/> submits at once
    /// (racing writers whose buffer copy must not delay their request).</summary>
    public void Prepare(byte[] data)
    {
        if (data.Length == 0 || data.Length > capacity)
            throw new ArgumentException("Transfer does not fit the buffer.");
        Marshal.Copy(data, 0, memory, data.Length);
    }
    /// <summary>Writes the first <paramref name="length"/> bytes placed by <see cref="Prepare"/>.</summary>
    public void WritePrepared(long offset, int length)
    {
        Seek(offset, length);
        if (!WriteFile(handle, memory, (uint)length, out var count, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (count != length)
            throw new IOException("Short unbuffered write.");
    }
    public void Read(long offset, byte[] data)
    {
        Seek(offset, data.Length);
        if (!ReadFile(handle, memory, (uint)data.Length, out var count, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (count != data.Length)
            throw new IOException("Short unbuffered read.");
        Marshal.Copy(memory, data, 0, data.Length);
    }
    /// <summary>Reads up to data.Length bytes; fewer only at end of file.</summary>
    public int ReadUpTo(long offset, byte[] data)
    {
        Seek(offset, data.Length);
        if (!ReadFile(handle, memory, (uint)data.Length, out var count, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Marshal.Copy(memory, data, 0, (int)count);
        return (int)count;
    }
    private void Seek(long offset, int length)
    {
        if (offset < 0 || offset % alignment != 0 || length <= 0 || length % alignment != 0 || length > capacity)
            throw new ArgumentException("Unaligned transfer.");
        if (!SetFilePointerEx(handle, offset, out _, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    public void Flush()
    {
        if (!FlushFileBuffers(handle))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    public void Trim(long offset, long length)
    {
        if (offset < 0 || length <= 0 || offset % 4096 != 0 || length % 4096 != 0)
            throw new ArgumentException("Trim must be aligned.");
        var input = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4), 1);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8), offset);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16), length);
        var output = new byte[4];
        // FSCTL_FILE_LEVEL_TRIM: file-relative ranges, NEVER a raw disk IOCTL.
        if (!DeviceIoControl(handle, 0x98208, input, 24, output, 4, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        // NumRangesProcessed counts the file system's own pieces: ReFS reports 2 for one requested range.
        if (returned != 4 || BinaryPrimitives.ReadUInt32LittleEndian(output) == 0)
            throw new IOException("Incomplete file trim.");
    }
    /// <summary>Cancels this handle's pending I/O from another thread. False: nothing was pending.</summary>
    public bool CancelPending()
    {
        if (CancelIoEx(handle, IntPtr.Zero))
            return true;
        var error = Marshal.GetLastWin32Error();
        return error == 1168 /* ERROR_NOT_FOUND */ ? false : throw new Win32Exception(error);
    }
    public void Dispose()
    {
        handle.Dispose();
        VirtualFree(memory, 0, 0x8000);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref long information, uint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFilePointerEx(SafeFileHandle handle, long distance, out long position, uint method);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle handle, IntPtr data, uint length, out uint count, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle handle, IntPtr data, uint length, out uint count, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, uint inputBytes,
        [Out] byte[] output, uint outputBytes, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint bytes, uint allocation, uint protection);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(IntPtr address, nuint size, uint type);
}
