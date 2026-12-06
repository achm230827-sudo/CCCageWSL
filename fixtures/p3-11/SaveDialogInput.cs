using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class SaveDialogInput
{
    private const uint SetText = 0x000c;
    private const uint ButtonClick = 0x00f5;
    private const uint AbortIfHung = 0x0002;

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr SendText(IntPtr window, uint message, IntPtr wParam, string text, uint flags,
        uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);

    public static bool OwnerReady(IntPtr dialog, IntPtr owner) => !IsWindow(dialog) && IsWindowEnabled(owner);

    public static void Save(IntPtr filename, IntPtr button, string path)
    {
        if (filename == IntPtr.Zero || button == IntPtr.Zero) throw new ArgumentException("The save controls have no native handles.");
        if (SendText(filename, SetText, IntPtr.Zero, path, AbortIfHung, 2500, out var result) == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        if (result == IntPtr.Zero) throw new InvalidOperationException("The native filename field rejected the value.");
        if (!PostMessage(button, ButtonClick, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
}
