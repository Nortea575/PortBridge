namespace PortBridge;

internal sealed class ConnectPrompt : Form
{
    private readonly Label detail, heading;
    private readonly TextBox? password;
    private readonly Button accept, cancel;
    private readonly TaskCompletionSource<string> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConnectPrompt(ServerProfile profile, bool files, string? fingerprint = null)
    {
        var protocol = !files ? "SSH" : profile.Kind switch { "ssh" => "SFTP", "ftps" => "显式 FTPS", _ => "FTP" };
        var trust = fingerprint != null;
        var plain = profile.Kind == "ftp";
        var key = profile.Auth == "key";
        Text = trust ? "核对服务器身份" : $"连接 {protocol}";
        Font = new Font("Microsoft YaHei UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        var height = trust ? 262 : plain ? 272 : 236;
        ClientSize = new Size(484, height);
        heading = new Label
        {
            Text = profile.Name, UseMnemonic = false, AutoEllipsis = true, Bounds = new Rectangle(24, 20, 436, 30),
            Font = new Font(Font.FontFamily, 13, FontStyle.Bold)
        };
        detail = new Label
        {
            UseMnemonic = false, Bounds = new Rectangle(24, 56, 436, trust ? 130 : plain ? 100 : 66),
            Text = $"{protocol}     {profile.User}@{profile.Host}:{profile.Port}\n\n" +
                (trust ? $"请与管理员提供的 SSH 主机指纹核对，确认后将保存。\n{fingerprint}" :
                    (plain ? "普通 FTP 会明文传输账号、密码和文件。确认信任此网络后再继续。\n" : "") +
                    (key ? "私钥口令（未加密的私钥可留空）" : "密码（仅用于本次连接）"))
        };
        Controls.AddRange([heading, detail]);
        if (!trust)
        {
            password = new TextBox
            {
                UseSystemPasswordChar = true, AccessibleName = key ? "私钥口令" : "连接密码",
                Bounds = new Rectangle(24, height - 114, 436, 36), TabIndex = 0
            };
            Controls.Add(password);
        }
        accept = new Button { Text = trust ? "核对并信任" : plain ? "仍然连接" : "连接", Bounds = new Rectangle(348, height - 56, 112, 34), TabIndex = 2 };
        cancel = new Button { Text = "取消", Bounds = new Rectangle(244, height - 56, 94, 34), TabIndex = 1 };
        accept.Click += (_, _) => { result.TrySetResult(password?.Text ?? ""); Close(); };
        cancel.Click += (_, _) => Close();
        Controls.AddRange([cancel, accept]);
        AcceptButton = trust || plain ? cancel : accept;
        CancelButton = cancel;
        ActiveControl = trust ? cancel : password;
        FormClosed += (_, _) => { password?.Clear(); result.TrySetCanceled(); };
    }

    public void ApplyTheme(bool dark)
    {
        BackColor = dark ? Color.FromArgb(22, 24, 25) : Color.FromArgb(253, 254, 252);
        ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(25, 27, 21);
        detail.ForeColor = dark ? Color.Gainsboro : Color.FromArgb(69, 73, 62);
        accept.BackColor = Color.FromArgb(217, 251, 6);
        accept.ForeColor = Color.FromArgb(24, 30, 2);
        cancel.BackColor = dark ? Color.FromArgb(48, 51, 53) : Color.FromArgb(236, 239, 233);
        cancel.ForeColor = ForeColor;
        accept.FlatStyle = cancel.FlatStyle = FlatStyle.Flat;
        accept.FlatAppearance.BorderSize = cancel.FlatAppearance.BorderSize = 0;
        if (password != null) { password.BackColor = cancel.BackColor; password.ForeColor = ForeColor; }
    }

    public async Task<string> PromptAsync(Form owner, bool dark, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ApplyTheme(dark);
        Location = new Point(owner.Left + (owner.Width - Width) / 2, owner.Top + (owner.Height - Height) / 2);
        Show(owner);
        using var registration = ct.Register(() =>
        {
            if (IsHandleCreated) BeginInvoke(Close);
        });
        return await result.Task;
    }
}

internal sealed partial class MainForm
{
    internal Func<ServerProfile, bool, CancellationToken, Task<string>> Authentication;
    internal Func<ServerProfile, string, string, CancellationToken, bool> VerifyHost;

    private async Task<string> AskCredentialAsync(ServerProfile profile, bool files, CancellationToken ct)
    {
        using var prompt = new ConnectPrompt(profile, files);
        return await prompt.PromptAsync(this, dark, ct);
    }

    // SSH.NET requests a synchronous decision on the transport thread. Keep the UI free.
    private bool VerifyFingerprint(ServerProfile profile, string endpoint, string fingerprint, CancellationToken token)
    {
        return InvokeAsync<bool>(async ct =>
        {
            if (config.TrustedHosts.TryGetValue(endpoint, out var saved))
            {
                if (saved == fingerprint) return true;
                servers[profile.Id].Log($"服务器指纹已变化，拒绝连接 {endpoint}。原指纹 {saved}，当前 {fingerprint}");
                return false;
            }

            using var prompt = new ConnectPrompt(profile, false, fingerprint);
            try { await prompt.PromptAsync(this, dark, ct); }
            catch (OperationCanceledException) { return false; }
            ct.ThrowIfCancellationRequested();
            if (config.TrustedHosts.TryGetValue(endpoint, out saved)) return saved == fingerprint;
            config.TrustedHosts.Add(endpoint, fingerprint);
            try { store.Save(config); }
            catch { config.TrustedHosts.Remove(endpoint); throw; }
            return true;
        }, token).GetAwaiter().GetResult();
    }
}
