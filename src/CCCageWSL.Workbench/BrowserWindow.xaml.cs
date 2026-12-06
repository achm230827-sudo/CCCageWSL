using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CCCageWSL.Management;

namespace CCCageWSL.Workbench;

public partial class BrowserWindow : Window
{
    private readonly WorkbenchClient owner;
    private readonly BrowserOffer offer;
    private readonly CancellationTokenSource closed = new();
    private readonly Channel<byte[]> inputs = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128) { SingleReader = true, SingleWriter = true });
    private readonly Dictionary<Key, uint> pressed = [];
    private NamedPipeClientStream? pipe;
    private bool ready;
    private byte buttons;
    private long lastPointerMove;

    internal BrowserWindow(WorkbenchClient owner, BrowserOffer offer)
    {
        this.owner = owner;
        this.offer = offer;
        InitializeComponent();
        Loaded += StartViewing;
    }

    private async void StartViewing(object sender, RoutedEventArgs args)
    {
        Loaded -= StartViewing;
        var cancellation = closed.Token;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(38));
            using var channel = await owner.ConnectPipeAsync(offer.PipeName!, deadline.Token);
            cancellation.ThrowIfCancellationRequested();
            pipe = channel;
            await channel.WriteAsync(offer.Ticket.ToByteArray(), deadline.Token);
            var client = new RfbClient(channel);
            await client.ConnectAsync(deadline.Token);
            await client.ReadFrameAsync(incremental: false, deadline.Token);
            cancellation.ThrowIfCancellationRequested();
            var bitmap = new WriteableBitmap(RfbClient.Width, RfbClient.Height, 96, 96, PixelFormats.Bgr32, null);
            var area = new Int32Rect(0, 0, RfbClient.Width, RfbClient.Height);
            bitmap.WritePixels(area, client.Pixels, RfbClient.Stride, 0);
            Screen.Source = bitmap;
            ready = true;
            BrowserStatus.Text = "已连接到私有显示 · Linux Firefox";
            Screen.Focus();

            var receiving = UpdateFramesAsync(client, bitmap, area, cancellation);
            var sending = SendInputAsync(client, cancellation);
            try { await await Task.WhenAny(receiving, sending); }
            finally
            {
                await closed.CancelAsync();
                channel.Dispose();
                try { await Task.WhenAll(receiving, sending); }
                catch (Exception) when (cancellation.IsCancellationRequested) { }
            }
            if (IsVisible) Close();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (IsVisible && ready) Close();
            else if (IsVisible) BrowserStatus.Text = "隔离浏览器未能启动或通过核验。请确认本机已准备浏览器组件。";
        }
        finally
        {
            ready = false;
            pipe = null;
            if (!IsVisible) closed.Dispose();
        }
    }

    private static async Task UpdateFramesAsync(RfbClient client, WriteableBitmap bitmap, Int32Rect area, CancellationToken cancellation)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(85), cancellation);
            await client.ReadFrameAsync(incremental: true, cancellation);
            cancellation.ThrowIfCancellationRequested();
            bitmap.WritePixels(area, client.Pixels, RfbClient.Stride, 0);
        }
    }

    private async Task SendInputAsync(RfbClient client, CancellationToken cancellation)
    {
        await foreach (var packet in inputs.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
        {
            await client.SendAsync(packet, cancellation).ConfigureAwait(false);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        closed.Cancel();
        inputs.Writer.TryComplete();
        pipe?.Dispose();
        base.OnClosed(e);
    }

    private void Queue(byte[] packet)
    {
        if (ready && !inputs.Writer.TryWrite(packet)) Close();
    }

    private void PressKey(object sender, KeyEventArgs args)
    {
        Key key = args.Key == Key.System ? args.SystemKey : args.Key;
        uint symbol = Symbol(key);
        if (symbol == 0 && ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0))
        {
            if (key is >= Key.A and <= Key.Z) symbol = (uint)('a' + key - Key.A);
            if (key is >= Key.D0 and <= Key.D9) symbol = (uint)('0' + key - Key.D0);
        }
        if (symbol == 0 || !ready) return;
        pressed[key] = symbol;
        Queue(RfbClient.Key(symbol, true));
        args.Handled = true;
    }

    private void ReleaseKey(object sender, KeyEventArgs args)
    {
        Key key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (pressed.Remove(key, out uint symbol))
        {
            Queue(RfbClient.Key(symbol, false));
            args.Handled = true;
        }
    }

    private void ReleaseKeys(object sender, KeyboardFocusChangedEventArgs args)
    {
        foreach (uint symbol in pressed.Values) Queue(RfbClient.Key(symbol, false));
        pressed.Clear();
    }

    private void TypeText(object sender, TextCompositionEventArgs args)
    {
        if (!ready) return;
        foreach (Rune value in args.Text.EnumerateRunes())
        {
            uint symbol = (uint)value.Value;
            if (symbol < 32 || symbol == 127) continue;
            if (symbol > 255) symbol |= 0x01000000;
            Queue(RfbClient.Key(symbol, true));
            Queue(RfbClient.Key(symbol, false));
        }
        args.Handled = true;
    }

    private void MovePointer(object sender, MouseEventArgs args)
    {
        long now = Environment.TickCount64;
        if (now - lastPointerMove < 15) return;
        Pointer(args.GetPosition(Screen), buttons);
        lastPointerMove = now;
    }

    private void PressPointer(object sender, MouseButtonEventArgs args)
    {
        Screen.Focus();
        if (!ready) return;
        Screen.CaptureMouse();
        buttons |= MouseMask(args.ChangedButton);
        Pointer(args.GetPosition(Screen), buttons);
        args.Handled = true;
    }

    private void ReleasePointer(object sender, MouseButtonEventArgs args)
    {
        buttons &= (byte)~MouseMask(args.ChangedButton);
        Pointer(args.GetPosition(Screen), buttons);
        if (buttons == 0) Screen.ReleaseMouseCapture();
        args.Handled = true;
    }

    private void ScrollPointer(object sender, MouseWheelEventArgs args)
    {
        var point = args.GetPosition(Screen);
        Pointer(point, (byte)(buttons | (args.Delta > 0 ? 8 : 16)));
        Pointer(point, buttons);
        args.Handled = true;
    }

    private void Pointer(Point point, byte mask)
    {
        int x = Math.Clamp((int)(point.X * RfbClient.Width / Screen.ActualWidth), 0, RfbClient.Width - 1);
        int y = Math.Clamp((int)(point.Y * RfbClient.Height / Screen.ActualHeight), 0, RfbClient.Height - 1);
        Queue(RfbClient.Pointer(x, y, mask));
    }

    private static byte MouseMask(MouseButton button) => button switch
    {
        MouseButton.Left => 1, MouseButton.Middle => 2, MouseButton.Right => 4, _ => 0
    };

    private static uint Symbol(Key key) => key switch
    {
        Key.Back => 0xff08, Key.Tab => 0xff09, Key.Return => 0xff0d, Key.Escape => 0xff1b,
        Key.Home => 0xff50, Key.Left => 0xff51, Key.Up => 0xff52, Key.Right => 0xff53, Key.Down => 0xff54,
        Key.PageUp => 0xff55, Key.PageDown => 0xff56, Key.End => 0xff57, Key.Insert => 0xff63, Key.Delete => 0xffff,
        Key.LeftShift => 0xffe1, Key.RightShift => 0xffe2, Key.LeftCtrl => 0xffe3, Key.RightCtrl => 0xffe4,
        Key.LeftAlt => 0xffe9, Key.RightAlt => 0xffea,
        >= Key.F1 and <= Key.F12 => (uint)(0xffbe + key - Key.F1),
        _ => 0
    };
}
