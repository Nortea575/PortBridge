using System.Threading.Channels;
using Renci.SshNet;

namespace PortBridge;

internal sealed class TerminalChannel : IDisposable
{
    private readonly ShellStream stream;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim input = new(1, 1);
    private readonly Channel<bool> signal = Channel.CreateBounded<bool>(1);

    public TerminalChannel(ShellStream stream)
    {
        this.stream = stream;
        stream.DataReceived += (_, _) =>
        {
            signal.Writer.TryWrite(true);
            // ShellStream buffers bytes before notifying us. Bound that buffer as well as the UI queue.
            lock (signal)
                while (!stop.IsCancellationRequested && stream.Length >= 1024 * 1024) Monitor.Wait(signal);
        };
        stream.Closed += (_, _) => signal.Writer.TryWrite(true);
        signal.Writer.TryWrite(true);
    }

    public async Task ReadAsync(Func<byte[], Task> output)
    {
        var token = stop.Token;
        try
        {
            while (await signal.Reader.ReadAsync(token).ConfigureAwait(false))
            {
                while (stream.Length is > 0 and var length)
                {
                    token.ThrowIfCancellationRequested();
                    var bytes = new byte[Math.Min(length, 32768)];
                    stream.ReadExactly(bytes);
                    lock (signal) Monitor.Pulse(signal);
                    await output(bytes).WaitAsync(token).ConfigureAwait(false);
                }
                if (!stream.CanWrite && !stream.DataAvailable) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async Task WriteAsync(byte[] bytes)
    {
        var token = stop.Token;
        await input.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally { input.Release(); }
    }

    public static void ValidateSize(int columns, int rows)
    {
        if (columns < 1 || rows < 1) throw new ArgumentOutOfRangeException(nameof(columns), "终端行数和列数必须大于零。");
    }

    public void Resize(int columns, int rows)
    {
        ValidateSize(columns, rows);
        stream.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);
    }

    public void CancelOutput()
    {
        lock (signal)
        {
            if (stop.IsCancellationRequested) return;
            stop.Cancel();
            Monitor.PulseAll(signal);
        }
    }

    public void Dispose()
    {
        CancelOutput();
        stream.Dispose();
    }
}
