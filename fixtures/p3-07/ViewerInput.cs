using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

public static class BrowserViewerInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public Keyboard Keyboard;
        [FieldOffset(0)] public Mouse Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Keyboard
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mouse
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public nint Extra;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, nint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint first, uint second, bool attach);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    public static void Activate(nint window)
    {
        if (GetForegroundWindow() == window || SetForegroundWindow(window)) return;
        uint active = GetWindowThreadProcessId(GetForegroundWindow(), 0);
        uint current = GetCurrentThreadId();
        if (active == 0 || active == current || !AttachThreadInput(current, active, true)) return;
        try { SetForegroundWindow(window); }
        finally { AttachThreadInput(current, active, false); }
    }

    public static void Navigate(nint window, string uri)
    {
        // Let Firefox focus its address bar before sending text through the private display.
        Send(window, new[] { Key(0x11, 0, 0), Key(0x4c, 0, 0), Key(0x4c, 0, 2), Key(0x11, 0, 2) });
        Thread.Sleep(220);

        var events = new Input[uri.Length * 2];
        for (int i = 0; i < uri.Length; i++)
        {
            events[i * 2] = Key(0, uri[i], 4);
            events[i * 2 + 1] = Key(0, uri[i], 6);
        }
        Send(window, events);
        Thread.Sleep(80);
        Send(window, new[] { Key(0x0d, 0, 0), Key(0x0d, 0, 2) });
    }

    private static void Send(nint window, Input[] events)
    {
        if (GetForegroundWindow() != window)
        {
            throw new InvalidOperationException("The owned browser viewer is not in the foreground.");
        }
        if (SendInput((uint)events.Length, events, Marshal.SizeOf<Input>()) != events.Length)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static Input Key(ushort virtualKey, ushort scan, uint flags) => new()
    {
        Type = 1,
        Data = new InputData { Keyboard = new Keyboard { VirtualKey = virtualKey, ScanCode = scan, Flags = flags } }
    };
}
