using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PortBridge;

internal sealed class ForwardStartException(string ruleId, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public string RuleId { get; } = ruleId;
}

public sealed class TunnelSession : IDisposable
{
    private static readonly Dictionary<int, string> portOwners = new();
    private readonly Lock gate = new();
    private readonly Dictionary<string, ForwardedPortLocal> forwards = new();
    private readonly Dictionary<string, TerminalChannel> terminals = new();
    private SshClient? client;
    private PrivateKeyFile? key;
    private string owner = "";
    private bool disposed;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public bool IsConnected { get { lock (gate) return client?.IsConnected == true; } }
    internal SshClient CommandClient { get { lock (gate) return Connected; } }
    public string[] ActiveRuleIds { get { lock (gate) return forwards.Where(p => p.Value.IsStarted).Select(p => p.Key).ToArray(); } }
    public string[] TerminalIds { get { lock (gate) return terminals.Keys.ToArray(); } }
    public event Action<string>? Error;
    public event Action<string>? TerminalClosed;
    public Func<string, byte[], Task>? TerminalOutput { get; set; }

    public async Task ConnectAsync(ServerProfile profile, string secret,
        Func<string, string, bool> trustHost, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = SshAuth.Create(profile, secret, out var privateKey);
        var ssh = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(20) };
        var endpoint = $"{info.Host}:{info.Port}";
        ssh.HostKeyReceived += (_, e) => e.CanTrust = trustHost(endpoint, "SHA256:" + e.FingerPrintSHA256);
        ssh.ErrorOccurred += (_, e) => Error?.Invoke(e.Exception.Message);
        try
        {
            await ssh.ConnectAsync(cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                if (client != null) throw new InvalidOperationException("此 SSH 会话已建立。");
                owner = $"{profile.Name} ({info.Username}@{endpoint})";
                client = ssh;
                key = privateKey;
            }
        }
        catch
        {
            try { ssh.Dispose(); }
            finally { privateKey?.Dispose(); }
            throw;
        }
    }

    private SshClient Connected => client?.IsConnected == true
        ? client : throw new InvalidOperationException("SSH 尚未连接。");

    public bool IsForwarding(string ruleId)
    {
        lock (gate) return forwards.TryGetValue(ruleId, out var forward) && forward.IsStarted;
    }

    public void StartForwards(IEnumerable<PortRule> rules, CancellationToken token = default)
    {
        var enabled = rules.Where(rule => rule.Enabled).ToArray();
        if (enabled.Length == 0) throw new InvalidOperationException("请至少启用一条映射。");
        ServerProfile.ValidateForwards(enabled);
        lock (gate)
        {
            var ssh = Connected;
            var started = new Stack<string>();
            try
            {
                foreach (var rule in enabled)
                {
                    token.ThrowIfCancellationRequested();
                    if (forwards.ContainsKey(rule.Id)) continue;
                    lock (portOwners)
                    {
                        if (portOwners.TryGetValue(rule.LocalPort, out var other))
                            throw new ForwardStartException(rule.Id, $"本地端口 {rule.LocalPort} 已由 {other} 占用，请更换端口。");
                        portOwners.Add(rule.LocalPort, owner);
                    }

                    var forward = new ForwardedPortLocal("127.0.0.1", (uint)rule.LocalPort, rule.TargetHost, (uint)rule.TargetPort);
                    forward.Exception += (_, e) => Error?.Invoke($"{rule.Name}：{e.Exception.Message}");
                    forwards.Add(rule.Id, forward);
                    started.Push(rule.Id);
                    ssh.AddForwardedPort(forward);
                    try { forward.Start(); }
                    catch (SocketException e)
                    {
                        throw new ForwardStartException(rule.Id, $"无法监听本地端口 {rule.LocalPort}，请检查其他程序是否占用。{e.Message}", e);
                    }
                }
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                foreach (var id in started) StopForward(id);
                throw;
            }
        }
    }

    public void StopForward(string ruleId)
    {
        lock (gate)
        {
            if (!forwards.Remove(ruleId, out var port)) return;
            try { client!.RemoveForwardedPort(port); }
            finally
            {
                try { port.Dispose(); }
                finally { lock (portOwners) portOwners.Remove((int)port.BoundPort); }
            }
        }
    }

    public void StopAllForwards()
    {
        lock (gate)
            foreach (var id in forwards.Keys.ToArray()) StopForward(id);
    }

    public async Task OpenTerminalAsync(string terminalId, int columns, int rows, CancellationToken token = default)
    {
        var output = TerminalOutput ?? throw new InvalidOperationException("终端输出尚未就绪。");
        SshClient ssh;
        lock (gate) ssh = Connected;
        TerminalChannel.ValidateSize(columns, rows);
        var stream = await Task.Run(() => ssh.CreateShellStream("xterm-256color",
            (uint)columns, (uint)rows, 0, 0, 32768), token).ConfigureAwait(false);
        var terminal = new TerminalChannel(stream);
        try
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                terminals.Add(terminalId, terminal);
            }
        }
        catch { terminal.Dispose(); throw; }
        _ = PumpAsync(terminalId, terminal, output);
    }

    private async Task PumpAsync(string id, TerminalChannel terminal, Func<string, byte[], Task> output)
    {
        try { await terminal.ReadAsync(data => output(id, data)).ConfigureAwait(false); }
        catch (Exception e) { Error?.Invoke($"终端输出中断：{e.Message}"); }
        finally
        {
            lock (gate)
            {
                if (terminals.GetValueOrDefault(id) == terminal) terminals.Remove(id);
            }
            terminal.Dispose();
            TerminalClosed?.Invoke(id);
        }
    }

    public Task WriteTerminalAsync(string terminalId, byte[] input)
    {
        TerminalChannel terminal;
        lock (gate) terminal = terminals.TryGetValue(terminalId, out var found)
            ? found : throw new InvalidOperationException("终端已关闭。");
        return terminal.WriteAsync(input);
    }

    public async Task<SshCommandResult> ExecuteAsync(string command, TimeSpan timeout, CancellationToken token)
    {
        SshClient ssh;
        lock (gate) ssh = Connected;
        using var cmd = ssh.CreateCommand(command, Encoding.UTF8);
        cmd.CommandTimeout = timeout;
        try
        {
            await cmd.ExecuteAsync(token).ConfigureAwait(false);
        }
        catch (SshOperationTimeoutException error)
        {
            throw new TimeoutException($"SSH 命令执行超时（{(long)timeout.TotalMilliseconds} ms）。", error);
        }
        return new(cmd.ExitStatus ?? -1, cmd.Result, cmd.Error);
    }

    public void ResizeTerminal(string terminalId, int columns, int rows)
    {
        TerminalChannel? terminal;
        lock (gate) terminal = terminals.GetValueOrDefault(terminalId);
        terminal?.Resize(columns, rows);
    }

    public void CloseTerminal(string terminalId)
    {
        TerminalChannel? terminal;
        lock (gate) terminals.Remove(terminalId, out terminal);
        terminal?.Dispose();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            var active = terminals.Values.ToArray();
            terminals.Clear();
            // All channels share the SSH reader. Unblock it before waiting for any channel to close.
            foreach (var terminal in active) terminal.CancelOutput();
            foreach (var terminal in active) terminal.Dispose();
            StopAllForwards();
            try { client?.Dispose(); }
            finally { client = null; key?.Dispose(); key = null; }
        }
    }
}

public sealed record SshCommandResult(int ExitStatus, string Stdout, string Stderr);
