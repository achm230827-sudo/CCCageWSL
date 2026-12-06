namespace CCCageWSL.Host;

internal sealed class TerminalHistory
{
    private const int MaxBytes = 128 * 1024;
    private readonly object gate = new();
    private readonly byte[]?[] chunks = new byte[128][];
    private long first;
    private long next;
    private long? viewing;
    private int stored;
    private bool complete;
    private TaskCompletionSource? changed;

    internal void AttachViewer()
    {
        lock (gate) viewing = first;
    }

    internal void DetachViewer()
    {
        lock (gate)
        {
            viewing = null;
            Signal();
        }
    }

    internal async ValueTask AppendAsync(byte[] data, CancellationToken cancellation)
    {
        if (data.Length > MaxBytes) throw new ArgumentOutOfRangeException(nameof(data));
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            Task wait;
            lock (gate)
            {
                if (complete) return;
                // Preserve unread output for the live viewer. Detached history can roll freely.
                while (!HasRoom(data.Length) && first != viewing)
                {
                    int slot = (int)(first++ % chunks.Length);
                    stored -= chunks[slot]!.Length;
                    chunks[slot] = null;
                }
                if (HasRoom(data.Length))
                {
                    chunks[(int)(next++ % chunks.Length)] = data;
                    stored += data.Length;
                    Signal();
                    return;
                }
                wait = (changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await wait.WaitAsync(cancellation);
        }
    }

    internal async ValueTask<byte[]?> ReadAsync(CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            Task wait;
            lock (gate)
            {
                long position = viewing ?? throw new InvalidOperationException("The terminal viewer is detached.");
                if (position < next)
                {
                    var data = chunks[(int)(position % chunks.Length)];
                    viewing = position + 1;
                    Signal();
                    return data;
                }
                if (complete) return null;
                wait = (changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await wait.WaitAsync(cancellation);
        }
    }

    internal void Complete()
    {
        lock (gate)
        {
            complete = true;
            Signal();
        }
    }

    internal void Clear()
    {
        lock (gate)
        {
            Array.Clear(chunks);
            first = next;
            stored = 0;
            complete = true;
            viewing = null;
            Signal();
        }
    }

    private bool HasRoom(int size) => next - first < chunks.Length && stored + size <= MaxBytes;

    private void Signal()
    {
        changed?.TrySetResult();
        changed = null;
    }
}
