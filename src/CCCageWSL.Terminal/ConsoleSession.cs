using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CCCageWSL.Terminal;

internal sealed class ConsoleSession : IDisposable
{
    private const uint CookedInput = 0x0001 | 0x0002 | 0x0004;
    private const uint VirtualTerminalInput = 0x0200;
    private const uint VirtualTerminalOutput = 0x0001 | 0x0002 | 0x0004;
    private readonly IntPtr input = GetStdHandle(-10);
    private readonly IntPtr output = GetStdHandle(-11);
    private readonly uint oldInput;
    private readonly uint oldOutput;

    public ConsoleSession()
    {
        if (!GetConsoleMode(input, out oldInput) || !GetConsoleMode(output, out oldOutput)
            || !SetConsoleMode(output, oldOutput | VirtualTerminalOutput))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "A native Windows console is required.");
        }
        if (!SetConsoleMode(input, (oldInput & ~CookedInput) | VirtualTerminalInput))
        {
            int error = Marshal.GetLastPInvokeError();
            SetConsoleMode(output, oldOutput);
            throw new Win32Exception(error, "The native console did not accept VT input mode.");
        }
    }

    public (int Columns, int Rows) Size() => (Console.WindowWidth, Console.WindowHeight);

    public int Read(char[] buffer)
    {
        if (!ReadConsole(input, buffer, (uint)buffer.Length, out uint count, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "The console input was closed.");
        }
        return (int)count;
    }

    public void Dispose()
    {
        SetConsoleMode(input, oldInput);
        SetConsoleMode(output, oldOutput);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int kind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    [DllImport("kernel32.dll", EntryPoint = "ReadConsoleW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadConsole(IntPtr handle, [Out] char[] buffer, uint length, out uint count, IntPtr reserved);
}
