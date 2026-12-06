using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

// Run this fixture in a separate process so attaching to a test window never detaches the test runner.
public static class TerminalConsoleDriver
{
    private static SafeFileHandle input;
    private static SafeFileHandle output;

    public static void Attach(uint process)
    {
        FreeConsole();
        if (!AttachConsole(process))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not attach to the selected native console.");
        try
        {
            input = CreateFileW("CONIN$", 0xc0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            output = CreateFileW("CONOUT$", 0xc0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (input.IsInvalid || output.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the selected console buffers.");
        }
        catch
        {
            Detach();
            throw;
        }
    }

    public static void Detach()
    {
        input?.Dispose();
        output?.Dispose();
        FreeConsole();
    }

    public static long Window() => GetConsoleWindow().ToInt64();

    public static string WindowClass() => WindowClass(GetConsoleWindow());

    private static string WindowClass(IntPtr window)
    {
        var windowClass = new StringBuilder(80);
        GetClassNameW(window, windowClass, windowClass.Capacity);
        return windowClass.ToString();
    }

    public static void CloseLegacyWindow(IntPtr window)
    {
        if (WindowClass(window) != "ConsoleWindowClass")
            throw new InvalidOperationException("The selected window is not the owned classic console.");
        Ensure(PostMessageW(window, 0x0112, new IntPtr(0xF060), IntPtr.Zero));
    }

    public static void Retitle(string title) => Ensure(SetConsoleTitleW(title));

    public static int[] Size()
    {
        var info = Info();
        return new[] { info.Window.Right - info.Window.Left + 1, info.Window.Bottom - info.Window.Top + 1 };
    }

    public static void Resize(int columns, int rows)
    {
        var window = Info().Window;
        window.Right = checked((short)(window.Left + columns - 1));
        window.Bottom = checked((short)(window.Top + rows - 1));
        Ensure(SetConsoleWindowInfo(output, true, ref window));
    }

    public static string Text()
    {
        var info = Info();
        int rows = info.Window.Bottom - info.Window.Top + 1;
        var text = new StringBuilder(info.Size.X * rows);
        Ensure(ReadConsoleOutputCharacterW(output, text, (uint)text.Capacity, new Coord { Y = info.Window.Top }, out _));
        return text.ToString();
    }

    public static string Title()
    {
        var title = new StringBuilder(256);
        GetConsoleTitleW(title, (uint)title.Capacity);
        return title.ToString();
    }

    public static void Type(string text)
    {
        var keys = new InputRecord[text.Length];
        for (int index = 0; index < keys.Length; index++)
        {
            char value = text[index];
            keys[index] = new InputRecord
            {
                Event = 1, Down = 1, Repeat = 1, Character = value,
                Key = value == 3 ? (ushort)0x43 : value == '\r' ? (ushort)0x0d : (ushort)0,
                Controls = value == 3 ? 8u : 0u
            };
        }
        Ensure(WriteConsoleInputW(input, keys, (uint)keys.Length, out uint written) && written == keys.Length);
    }

    private static BufferInfo Info()
    {
        Ensure(GetConsoleScreenBufferInfo(output, out var info));
        return info;
    }

    private static void Ensure(bool success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord { public short X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public short Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferInfo
    {
        public Coord Size, Cursor;
        public ushort Attributes;
        public Rect Window;
        public Coord Maximum;
    }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct InputRecord
    {
        [FieldOffset(0)] public ushort Event;
        [FieldOffset(4)] public int Down;
        [FieldOffset(8)] public ushort Repeat;
        [FieldOffset(10)] public ushort Key;
        [FieldOffset(14)] public ushort Character;
        [FieldOffset(16)] public uint Controls;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint process);
    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition,
        uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleScreenBufferInfo(SafeFileHandle console, out BufferInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleWindowInfo(SafeFileHandle console, bool absolute, ref Rect rectangle);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadConsoleOutputCharacterW(SafeFileHandle console, StringBuilder text, uint count, Coord start,
        out uint read);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WriteConsoleInputW(SafeFileHandle console, InputRecord[] keys, uint count, out uint written);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetConsoleTitleW(StringBuilder title, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetConsoleTitleW(string title);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr window, StringBuilder windowClass, int length);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
