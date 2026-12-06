using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CCCageWSL.Workbench;

internal static class NativeTerminal
{
    private const uint CreateNewConsole = 0x00000010;

    public static Process Open(string[] arguments)
    {
        if (arguments.Length != 3 || arguments.Any(argument =>
            argument.Length == 0 || !argument.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')))
        {
            throw new ArgumentException("The native terminal requires the verified manager endpoint.");
        }

        string executable = Path.Combine(AppContext.BaseDirectory, "CCCageWSL.Terminal.exe");
        var command = new StringBuilder($"\"{executable}\" {string.Join(' ', arguments)}");
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, false, CreateNewConsole,
            IntPtr.Zero, null, ref startup, out var created))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "The fixed native terminal client could not be started.");
        }

        try
        {
            var process = Process.GetProcessById((int)created.ProcessId);
            try
            {
                _ = process.SafeHandle;
                return process;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            CloseHandle(created.Thread);
            CloseHandle(created.Process);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, Width, Height, BufferColumns, BufferRows, Fill, Flags;
        public ushort ShowWindow, ReservedLength;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string image, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string? workingDirectory,
        ref StartupInfo startup, out ProcessInfo result);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
