using System.ComponentModel;
using System.Text;
using System.Text.Json;
using CCCageWSL.Management;
using CCCageWSL.Terminal;
using CCCageWSL.Workbench;

try
{
    using var console = new ConsoleSession();
    Console.OutputEncoding = new UTF8Encoding(false);
    Console.Title = "CCCageWSL 受管终端";
    using var manager = WorkbenchClient.Attach(args);
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(24));
    var offer = await manager.RequestTerminalAsync(startup.Token);
    if (offer.Admission != TerminalAdmission.Accepted)
    {
        Console.Error.WriteLine(offer.Admission == TerminalAdmission.Busy
            ? "已有受管终端窗口正在连接或使用。"
            : "受管环境未就绪，终端未打开。");
        return TerminalProtocol.ConnectionClosedExitCode;
    }

    using var pipe = await manager.ConnectPipeAsync(offer.PipeName!, startup.Token);
    await pipe.WriteAsync(offer.Ticket.ToByteArray(), startup.Token);
    var initialSize = console.Size();
    await TerminalProtocol.WriteAsync(pipe, TerminalFrameKind.Resize,
        TerminalProtocol.Size(initialSize.Columns, initialSize.Rows), startup.Token);
    if ((await TerminalProtocol.ReadAsync(pipe, startup.Token))?.Kind != TerminalFrameKind.Ready)
    {
        throw new IOException("The Linux PTY did not complete verification.");
    }

    using var disconnected = new CancellationTokenSource();
    var cancellation = disconnected.Token;
    var writer = new SemaphoreSlim(1);
    var input = Task.Run(() => SendInputAsync(console, pipe, writer, cancellation));
    var resizing = SendSizesAsync(console, pipe, writer, initialSize, cancellation);
    var output = ReadOutputAsync(pipe, cancellation);
    try
    {
        var first = await Task.WhenAny(input, resizing, output);
        if (first == output)
        {
            int status = await output;
            Console.WriteLine($"\r\n[Linux 会话已退出，状态 {status}]");
            return status;
        }
        await first;
        throw new IOException("The terminal connection ended.");
    }
    finally
    {
        disconnected.Cancel();
        pipe.Close();
        // A pending native console read is released by process exit.
    }
}
catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or InvalidOperationException
    or UnauthorizedAccessException or Win32Exception or JsonException or TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine("受管终端窗口连接不可用。请在工作台查看会话状态。");
    return TerminalProtocol.ConnectionClosedExitCode;
}

static async Task SendInputAsync(ConsoleSession console, Stream pipe, SemaphoreSlim writer, CancellationToken cancellation)
{
    var characters = new char[1024];
    var bytes = new byte[TerminalProtocol.MaxPayload];
    var encode = Encoding.UTF8.GetEncoder();
    while (!cancellation.IsCancellationRequested)
    {
        int count = console.Read(characters);
        if (count == 0) return;
        int size = encode.GetBytes(characters.AsSpan(0, count), bytes, flush: false);
        if (size != 0)
        {
            await WriteAsync(pipe, writer, TerminalFrameKind.Input, bytes.AsMemory(0, size), cancellation);
        }
    }
}

static async Task SendSizesAsync(ConsoleSession console, Stream pipe, SemaphoreSlim writer, (int Columns, int Rows) size,
    CancellationToken cancellation)
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
    while (await timer.WaitForNextTickAsync(cancellation))
    {
        var next = console.Size();
        if (next == size) continue;
        await WriteAsync(pipe, writer, TerminalFrameKind.Resize, TerminalProtocol.Size(next.Columns, next.Rows), cancellation);
        size = next;
    }
}

static async ValueTask WriteAsync(Stream pipe, SemaphoreSlim writer, TerminalFrameKind kind, ReadOnlyMemory<byte> payload,
    CancellationToken cancellation)
{
    await writer.WaitAsync(cancellation);
    try { await TerminalProtocol.WriteAsync(pipe, kind, payload, cancellation); }
    finally { writer.Release(); }
}

static async Task<int> ReadOutputAsync(Stream pipe, CancellationToken cancellation)
{
    var filter = new VtOutput();
    while (await TerminalProtocol.ReadAsync(pipe, cancellation) is { } frame)
    {
        switch (frame.Kind)
        {
            case TerminalFrameKind.Output:
                Console.Write(filter.Filter(frame.Payload));
                break;
            case TerminalFrameKind.Exit:
                Console.Write(filter.Filter([], flush: true));
                return frame.Payload[0];
            default:
                throw new InvalidDataException("The terminal received an unexpected frame.");
        }
    }
    throw new IOException("The terminal connection ended before a Linux exit result.");
}
