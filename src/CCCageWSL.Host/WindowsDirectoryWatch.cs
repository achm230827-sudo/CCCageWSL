using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class WindowsDirectoryWatch : IDisposable
{
    private const int BufferSize = 16 * 1024;
    private const int IoIncomplete = 996;
    private const int IoPending = 997;
    private const int NotifyOverflow = 1022;
    private const uint Changes = 0x01 | 0x02 | 0x08 | 0x10; // Names, size and last write.
    private static readonly string[] Actions = ["", "created", "deleted", "modified", "renamed-from", "renamed-to"];
    private readonly SafeFileHandle directory;
    private readonly EventWaitHandle ready = new(false, EventResetMode.ManualReset);
    private IntPtr buffer;
    private IntPtr overlapped;
    private bool armed;

    public WindowsDirectoryWatch(SafeFileHandle directory)
    {
        this.directory = directory;
        try
        {
            buffer = Marshal.AllocHGlobal(BufferSize);
            overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOperation>());
            Arm();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public byte[] Read(int limit)
    {
        byte[] result;
        if (GetOverlappedResult(directory, overlapped, out int count, false))
        {
            armed = false;
            result = count == 0 ? Overflow() : GetEvents(count, limit);
        }
        else
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == IoIncomplete)
            {
                return [];
            }
            armed = false;
            result = error == NotifyOverflow ? Overflow() : throw new Win32Exception(error);
        }
        Arm();
        return result;
    }

    private byte[] GetEvents(int count, int limit)
    {
        if (count is < 12 or > BufferSize)
        {
            throw new IOException("Invalid Windows directory change buffer.");
        }
        byte[] events = new byte[count];
        Marshal.Copy(buffer, events, 0, count);
        using var result = new MemoryStream(limit);
        for (int offset = 0; ;)
        {
            var entry = events.AsSpan(offset);
            int next = BinaryPrimitives.ReadInt32LittleEndian(entry);
            uint action = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            int bytes = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            if (bytes < 0 || bytes % 2 != 0 || bytes > entry.Length - 12
                || (next != 0 && (next < 12 + bytes || next > entry.Length - 12)))
            {
                throw new IOException("Invalid Windows directory change entry.");
            }
            string name = Encoding.Unicode.GetString(entry.Slice(12, bytes));
            if (action > 0 && action < Actions.Length && WindowsDirectoryTree.IsComponent(name))
            {
                byte[] message = Encoding.UTF8.GetBytes($"{Actions[action]}\t{name}\n");
                if (result.Length + message.Length > limit)
                {
                    return Overflow();
                }
                result.Write(message);
            }
            if (next == 0) { break; }
            offset += next;
        }
        return result.ToArray();
    }

    private static byte[] Overflow() => "overflow\t\n"u8.ToArray();

    private void Arm()
    {
        ready.Reset();
        Marshal.StructureToPtr(new NativeOperation { Event = ready.SafeWaitHandle.DangerousGetHandle() }, overlapped, false);
        if (!ReadDirectoryChangesW(directory, buffer, BufferSize, false, Changes, IntPtr.Zero, overlapped, IntPtr.Zero))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != IoPending)
            {
                throw new Win32Exception(error);
            }
        }
        armed = true;
    }

    public void Dispose()
    {
        if (armed)
        {
            CancelIoEx(directory, overlapped);
            GetOverlappedResult(directory, overlapped, out _, true);
            armed = false;
        }
        directory.Dispose();
        ready.Dispose();
        Marshal.FreeHGlobal(overlapped);
        Marshal.FreeHGlobal(buffer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOperation
    {
        public IntPtr Status;
        public IntPtr Information;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr Event;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadDirectoryChangesW(SafeFileHandle directory, IntPtr buffer, int size,
        [MarshalAs(UnmanagedType.Bool)] bool subtree, uint filter, IntPtr written, IntPtr overlapped, IntPtr completion);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(SafeFileHandle directory, IntPtr overlapped, out int size,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeFileHandle directory, IntPtr overlapped);
}
