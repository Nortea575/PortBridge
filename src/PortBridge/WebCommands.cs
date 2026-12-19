using System.Diagnostics;
using System.Text.Json;

namespace PortBridge;

internal sealed record Command(string Action, string Id = "", string ProfileId = "", string SessionId = "", JsonElement Data = default)
{
    public string Text(string name) => Data.GetProperty(name).GetString() ?? throw new InvalidDataException($"缺少参数 {name}。");
    public bool Flag(string name) => Data.GetProperty(name).GetBoolean();
    public int Number(string name) => Data.GetProperty(name).GetInt32();
    public string[] Paths(string name) => Data.GetProperty(name).Deserialize<string[]>() ?? throw new InvalidDataException("路径列表为空。");
}

internal sealed partial class MainForm
{
    internal Action<string> OpenLink = url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    internal Func<IWin32Window, string[]?> PickUpload = static owner =>
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择要上传的本机文件", Filter = "所有文件|*.*", Multiselect = true,
            CheckFileExists = true, RestoreDirectory = true, DereferenceLinks = false
        };
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.FileNames : null;
    };
    internal Func<IWin32Window, string?> PickDownload = static owner =>
    {
        using var dialog = new FolderBrowserDialog { Description = "选择本机下载目录", UseDescriptionForTitle = true };
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.SelectedPath : null;
    };

    private ServerRuntime GetServer(string id) => servers.TryGetValue(id, out var found)
        ? found : throw new InvalidOperationException("未找到对应的服务器。");

    private async void Receive(string json)
    {
        if (quitting) return;
        Command? command = null;
        try
        {
            command = JsonSerializer.Deserialize<Command>(json, Wire) ?? throw new InvalidDataException("请求为空。");
            var result = await DispatchAsync(command);
            if (command.Id.Length != 0) Send(new { type = "response", command.Id, ok = true, result });
            if (command.Action == "app.ready") Loaded.TrySetResult();
        }
        catch (Exception e)
        {
            var error = e is OperationCanceledException ? "已取消" : e.Message;
            if (command?.ProfileId is { Length: > 0 } id && servers.TryGetValue(id, out var server))
                server.Log(error);
            if (!string.IsNullOrEmpty(command?.Id)) Send(new { type = "response", command.Id, ok = false, error });
            else if (command == null) Send(new { type = "log", profileId = config.SelectedId, message = error });
        }
    }

    internal async Task<object?> DispatchAsync(Command c)
    {
        if (closing && c.Action != "terminal.ack") throw new OperationCanceledException();
        switch (c.Action)
        {
            case "app.ready":
                ready = true;
                return Snapshot();
            case "app.dirty":
                dirty = c.Flag("dirty");
                return null;
            case "app.theme":
                var previous = config.Theme;
                var theme = c.Text("theme");
                if (theme is not ("system" or "dark" or "light")) throw new InvalidDataException("未知主题。");
                config.Theme = theme;
                try { store.Save(config); }
                catch { config.Theme = previous; throw; }
                ApplyTheme();
                Publish();
                return null;
            case "app.settings":
                SavePreferences(c.Data);
                return null;
            case "app.checkUpdate":
                await CheckUpdates();
                return null;
            case "update.install":
                await InstallUpdateAsync();
                return null;
            case "update.cancel":
                CancelUpdate();
                return null;
            case "market.refresh":
            case "market.install":
            case "market.import":
            case "market.remove":
            case "market.cancel":
            case "market.open":
                await HandleMarketAsync(c);
                return null;
            case "app.openUpdate":
                if (updateLink is { Scheme: "https", Host: "github.com" })
                    OpenLink(updateLink.AbsoluteUri);
                return null;
            case "app.hide":
                Hide();
                return null;
            case "app.exit":
                await ExitApp();
                return null;
            case "profile.disconnectAll":
                await Disconnect(servers.Values.Where(s => s.InUse).ToArray(), true);
                return null;
            case "profile.import": return ImportProfile();
            case "profile.save": return SaveProfile(c.Data, c.ProfileId);
            case "profile.key": return ChooseKey(c.ProfileId);
            case "file.pickUpload":
                if (PickUpload(this) is not { Length: > 0 } paths) return null;
                return await Task.Run(() => FileStore.UploadSelection(paths), lifetime.Token);
            case "file.pickDownload":
                return PickDownload(this) is { Length: > 0 } folder ? FilePaths.Normalize(false, folder) : "";
            case "file.list":
            case "file.mkdir":
            case "file.rename":
            case "file.delete":
                if (c.Flag("remote"))
                {
                    var endpoint = GetServer(c.ProfileId);
                    return await HandleFile(c, new(endpoint.RequireFiles(c.SessionId), endpoint.Profile));
                }
                return await HandleFile(c, new(localFiles, null));
            case "file.copy":
            case "file.transfer":
            case "file.retry":
            case "file.resume":
            case "file.pause":
            case "file.cancel":
                HandleTransfer(c);
                return null;
            case "direct.preview":
            case "sync.preview":
                return await PreviewAsync(c);
            case "sync.cancel":
                comparing?.Cancel();
                pendingPreview = null;
                return null;
            case "direct.apply":
            case "sync.apply":
                await ApplyPreviewAsync(c);
                return null;
        }
        var server = GetServer(c.ProfileId);
        var p = server.Profile;
        switch (c.Action)
        {
            case "profile.select":
                SelectProfile(p.Id);
                break;
            case "profile.delete":
                ReplaceProfile(server, null);
                break;
            case "profile.export":
                ExportProfile(server);
                break;
            case "profile.disconnect":
                await Disconnect([server]);
                break;
            case "ssh.connect":
            case "file.connect":
                return await server.ConnectAsync(c.Action == "file.connect", Authentication, VerifyHost);
            case "rule.save":
                var rule = c.Data.GetProperty("rule").Deserialize<PortRule>(Wire) ?? throw new InvalidDataException("映射内容为空。");
                return EditRule(server, rule, rule.Id);
            case "rule.delete":
                return EditRule(server, null, c.Text("ruleId"));
            case "rule.open":
            case "rule.copy":
                var target = p.Rules.FirstOrDefault(r => r.Id == c.Text("ruleId"))
                    ?? throw new InvalidOperationException("未找到映射。");
                if (c.Action == "rule.copy") Clipboard.SetText(target.LocalEndpoint());
                else
                {
                    if (!server.RequireSsh(c.SessionId).IsForwarding(target.Id))
                        throw new InvalidOperationException("请先启动此映射。");
                    OpenLink(target.BrowserUrl());
                }
                break;
            case "forward.start":
            case "forward.stop":
                await server.ForwardAsync(c.SessionId, c.Data.TryGetProperty("ruleId", out var field) ? field.GetString() : null,
                    c.Action == "forward.start");
                break;
            case "terminal.ack":
                server.Acknowledge(c.SessionId, c.Text("terminalId"), c.Data.GetProperty("seq").GetInt64());
                break;
            case "terminal.open":
            case "terminal.close":
            case "terminal.input":
            case "terminal.resize":
                var ssh = server.RequireSsh(c.SessionId);
                var terminal = c.Text("terminalId");
                if (c.Action == "terminal.input")
                    await ssh.WriteTerminalAsync(terminal, c.Data.GetProperty("bytes").GetBytesFromBase64());
                else if (c.Action == "terminal.resize")
                    await Task.Run(() => ssh.ResizeTerminal(terminal, c.Number("columns"), c.Number("rows")));
                else
                {
                    if (c.Action == "terminal.open")
                        await ssh.OpenTerminalAsync(terminal, c.Number("columns"), c.Number("rows"), lifetime.Token);
                    else await Task.Run(() => ssh.CloseTerminal(terminal));
                    Publish();
                }
                break;
            case "file.disconnect":
                if (server.Files?.HasPending == true && !Confirm($"断开 {p.Name} 的文件连接将中止相关传输，确定继续？"))
                    throw new OperationCanceledException();
                await server.DisconnectFilesAsync(c.SessionId);
                break;
            default: throw new InvalidOperationException("未知操作。");
        }
        return null;
    }

    internal string InitialLocalFolder = "";

    private async Task<object?> HandleFile(Command c, FileSide side)
    {
        var files = side.Files;
        switch (c.Action)
        {
            case "file.list":
                var listRemote = c.Flag("remote");
                var directory = c.Text("path");
                return await files.ListAsync(listRemote, !listRemote && directory == "" ? InitialLocalFolder : directory,
                    lifetime.Token, forDisplay: true);
            case "file.mkdir": await files.CreateDirectoryAsync(c.Flag("remote"), c.Text("parent"), c.Text("name")); break;
            case "file.rename": await files.RenameAsync(c.Flag("remote"), c.Text("path"), c.Text("name")); break;
            case "file.delete":
                var remote = c.Flag("remote");
                var paths = c.Paths("paths");
                var place = side.Label;
                if (!Confirm($"从 {place} 永久删除以下 {paths.Length} 项？\n\n" + string.Join("\n", paths)))
                    throw new OperationCanceledException();
                foreach (var path in paths) await files.DeleteAsync(remote, path);
                break;
        }
        return null;
    }
}
