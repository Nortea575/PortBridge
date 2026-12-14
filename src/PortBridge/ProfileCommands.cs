using System.ComponentModel;
using System.Text.Json;

namespace PortBridge;

internal sealed partial class MainForm
{
    private (string Token, string Path, string ProfileId)? selectedKey;

    private object ChooseKey(string profileId)
    {
        using var dialog = new OpenFileDialog { Title = "选择本机私钥", Filter = "所有文件|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
        var token = Guid.NewGuid().ToString("N");
        selectedKey = (token, dialog.FileName, profileId);
        return new { token, name = Path.GetFileName(dialog.FileName) };
    }

    private void SelectProfile(string id)
    {
        if (config.SelectedId == id) return;
        var previous = config.SelectedId;
        config.SelectedId = id;
        try { store.Save(config); }
        catch { config.SelectedId = previous; throw; }
        Publish();
    }

    private string SaveProfile(JsonElement data, string profileId)
    {
        var input = data.GetProperty("profile").Deserialize<ServerProfile>(Wire) ?? throw new InvalidDataException("档案为空。");
        if (input.Id != profileId) throw new InvalidOperationException("编辑中的服务器已变化。");
        var original = profileId == "" ? null : GetServer(profileId);
        input.Rules = original?.Profile.Rules ?? new();
        if (input.Kind != "ssh" && input.Rules.Count != 0)
            throw new InvalidOperationException("此服务器已有端口映射，请另建文件连接。");
        if (input.Id == "") input.Id = Guid.NewGuid().ToString("N");
        input.Name = input.Name.Trim();
        input.Host = input.Host.Trim();
        input.User = input.User.Trim();
        input.KeyPath = "";
        if (input.Auth == "key")
        {
            if (data.TryGetProperty("keyToken", out var key) && key.ValueKind == JsonValueKind.String)
            {
                if (selectedKey is not { } choice || key.GetString() != choice.Token || choice.ProfileId != profileId)
                    throw new InvalidOperationException("请重新选择私钥。");
                input.KeyPath = choice.Path;
            }
            else input.KeyPath = original?.Profile.KeyPath ?? "";
        }
        input.ValidateConnection();
        ReplaceProfile(original, input);
        selectedKey = null;
        return input.Id;
    }

    private void ReplaceProfile(ServerRuntime? original, ServerProfile? replacement)
    {
        if (original?.InUse == true) throw new InvalidOperationException("请先断开要编辑的服务器。");
        var before = config.Profiles;
        var oldSelection = config.SelectedId;
        var next = before.ToList();
        if (original == null) next.Add(replacement!);
        else if (replacement == null) next.Remove(original.Profile);
        else next[next.IndexOf(original.Profile)] = replacement;
        config.Profiles = next;
        config.SelectedId = replacement?.Id ?? (oldSelection == original!.Profile.Id ? next.FirstOrDefault()?.Id ?? "" : oldSelection);
        try { store.Save(config); }
        catch { config.Profiles = before; config.SelectedId = oldSelection; throw; }
        if (original != null) servers.Remove(original.Profile.Id);
        if (replacement != null) servers.Add(replacement.Id, new ServerRuntime(replacement, Send, Publish, transfers));
        Publish();
    }

    private string EditRule(ServerRuntime server, PortRule? draft, string ruleId)
    {
        var owner = server.Profile;
        if (owner.Kind != "ssh") throw new InvalidOperationException("该档案不支持端口转发。");
        if (server.Busy || server.Ssh?.IsForwarding(ruleId) == true)
            throw new InvalidOperationException("请先停止该映射，再进行编辑。");
        var before = owner.Rules;
        var next = before.ToList();
        var index = next.FindIndex(r => r.Id == ruleId);
        if (ruleId != "" && index == -1) throw new InvalidOperationException("端口映射已删除。");
        if (draft == null)
        {
            if (index < 0) throw new InvalidOperationException("请选择一条映射。");
            next.RemoveAt(index);
        }
        else
        {
            draft.Validate();
            if (index == -1)
            {
                draft.Id = Guid.NewGuid().ToString("N");
                next.Add(draft);
            }
            else next[index] = draft;
            ServerProfile.ValidateForwards(next.Where(r => r.Enabled));
        }
        owner.Rules = new BindingList<PortRule>(next);
        try { store.Save(config); }
        catch { owner.Rules = before; throw; }
        server.RuleErrors.Remove(ruleId);
        Publish();
        return draft?.Id ?? ruleId;
    }

    internal static ServerProfile ParseImport(string json)
    {
        var profile = JsonSerializer.Deserialize<ServerProfile>(json, Wire) ?? throw new InvalidDataException("文件不包含服务器。");
        profile.Id = Guid.NewGuid().ToString("N");
        profile.KeyPath = "";
        profile.ValidateConnection(requireKey: false);
        if (profile.Rules == null || profile.Rules.Any(rule => rule == null)) throw new InvalidDataException("映射列表无效。");
        if (profile.Kind != "ssh" && profile.Rules.Count > 0) throw new InvalidDataException("文件档案不能包含端口映射。");
        foreach (var rule in profile.Rules)
        {
            rule.Id = Guid.NewGuid().ToString("N");
            rule.Validate();
        }
        ServerProfile.ValidateForwards(profile.Rules.Where(rule => rule.Enabled));
        return profile;
    }

    internal static string ExportJson(ServerProfile p) => JsonSerializer.Serialize(new
    {
        p.Name, p.Kind, p.Host, p.Port, p.User, p.Auth, p.DefaultPage,
        Rules = p.Rules.Select(r => new { r.Enabled, r.Name, r.LocalPort, r.TargetHost, r.TargetPort, r.Protocol, r.Path })
    }, ConfigStore.Json);

    private string ImportProfile()
    {
        using var file = new OpenFileDialog { Filter = "PortBridge 服务器 (*.json)|*.json" };
        if (file.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
        var profile = ParseImport(File.ReadAllText(file.FileName));
        ReplaceProfile(null, profile);
        servers[profile.Id].Log(profile.Auth == "key" ? "导入成功，请在本机选择私钥文件。" : "导入成功，请核对服务器地址与账号。");
        return profile.Id;
    }

    private void ExportProfile(ServerRuntime server)
    {
        using var file = new SaveFileDialog { Filter = "PortBridge 服务器 (*.json)|*.json", FileName = "profile.json" };
        if (file.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
        if (new[] { store.FilePath, store.LegacyFilePath }.Contains(file.FileName, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择应用配置文件以外的导出位置。");
        File.WriteAllText(file.FileName, ExportJson(server.Profile));
        server.Log("已导出服务器，未包含口令、私钥路径和指纹。");
    }

    private void SavePreferences(JsonElement data)
    {
        var previousAuto = config.StartWithWindows;
        var previousCheck = config.CheckUpdatesOnStartup;
        var start = data.GetProperty("startWithWindows").GetBoolean();
        var check = data.GetProperty("checkUpdatesOnStartup").GetBoolean();
        if (start != previousAuto) startup.SetEnabled(start);
        config.StartWithWindows = start;
        config.CheckUpdatesOnStartup = check;
        try { store.Save(config); }
        catch
        {
            config.StartWithWindows = previousAuto;
            config.CheckUpdatesOnStartup = previousCheck;
            if (previousAuto != start) startup.SetEnabled(previousAuto);
            throw;
        }
        Publish();
    }
}
