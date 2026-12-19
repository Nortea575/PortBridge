using System.Text.Json;
using System.Security.Cryptography;

namespace PortBridge;

internal sealed partial class DesktopTests
{
    private static void SeedDirect(ConfigStore store, JsonElement test)
    {
        var source = new ServerProfile { Id = "src", Name = "构建服务器", Host = "127.0.0.1", Port = test.GetProperty("sourcePort").GetInt32(),
            User = "bridge", DefaultPage = "files" };
        var dest = new ServerProfile { Id = "dst", Name = "备份服务器", Host = "127.0.0.1", Port = test.GetProperty("targetPort").GetInt32(),
            User = "bridge", DefaultPage = "files" };
        store.Save(new AppConfig { Profiles = [source,dest], SelectedId = "src", Theme = "dark", TrustedHosts = new()
        {
            [$"{source.Host}:{source.Port}"] = test.GetProperty("sourceKey").GetString()!,
            [$"{dest.Host}:{dest.Port}"] = test.GetProperty("targetKey").GetString()!
        }});
    }

    private async Task ExerciseDirect()
    {
        form.Authentication = (_, _, _) => Task.FromResult(fixture.GetProperty("secret").GetString()!);
        await JS("window.visible = selector => [...document.querySelectorAll(selector)].find(n=>n.getClientRects().length)");
        await Click("button[aria-label='构建服务器 快捷操作']");
        await Click(".server-menu button[title='在左栏打开']");
        await Click("button[aria-label='备份服务器 快捷操作']");
        await Click(".server-menu button[title='在右栏打开']");
        await Wait("visible('.file-manager .file-pane:nth-child(2)')?.innerText.includes('接收 目录')");
        await Wait("visible('.file-manager .file-pane:nth-child(1)')?.innerText.includes('data')");
        await JS("""
            for(const title of ['data','接收 目录']) {
              visible('.file-manager .file-row:has([title="'+title+'"])').dispatchEvent(new MouseEvent('dblclick',{bubbles:true}))
            }
            """);
        await Wait("visible('input[aria-label=\"右栏路径\"]').value==='/接收 目录'");
        await Click(".file-manager .file-pane:nth-child(1) .file-row");
        await Click("button[title='复制到右栏']");
        await Click("dialog .routing button:nth-child(2)");
        await Click("dialog .review-options > button");
        await Click("dialog .primary");
        await Wait("visible('.preview-list')");
        await Capture("direct-confirm");
        var outputFile = Path.Combine(fixture.GetProperty("target").GetString()!, "接收 目录", fixture.GetProperty("name").GetString()!);
        if (File.Exists(outputFile)) throw new Exception("Direct preview wrote data");
        await Click("dialog .primary");
        await Click("button[aria-label='全局传输队列']");
        await Wait("visible('.queue-page')?.innerText.includes('已完成')");
        await Capture("direct-completed");
        if (Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(outputFile))) != fixture.GetProperty("sha").GetString())
            throw new Exception("Direct SHA256 mismatch");
        Console.WriteLine("PASS stage 5: real WebView2 direct selection, SSH connection, read-only preview, confirmation, queue and direct file hash.");
    }

    private static void SeedWorkspace(ConfigStore store, JsonElement first, JsonElement second)
    {
        var a = new ServerProfile { Id = "a", Name = "资源仓库", Host = "127.0.0.1", Port = first.GetProperty("sftpOnlyPort").GetInt32(),
            User = first.GetProperty("sftpOnlyUser").GetString()!, DefaultPage = "files" };
        var b = new ServerProfile { Id = "b", Name = "测试环境", Host = "127.0.0.1", Port = second.GetProperty("sshPort").GetInt32(),
            User = second.GetProperty("username").GetString()! };
        store.Save(new AppConfig { Profiles = [a,b], SelectedId = "a", Theme = "dark", TrustedHosts = new()
        {
            [$"{a.Host}:{a.Port}"] = first.GetProperty("fingerprint").GetString()!,
            [$"{b.Host}:{b.Port}"] = second.GetProperty("fingerprint").GetString()!
        }});
    }

    private async Task ExerciseWorkspace(JsonElement second)
    {
        form.Authentication = (p, files, _) =>
        {
            if (p.Id == "a" && !files) throw new Exception("Attempted SSH shell on SFTP-only endpoint");
            return Task.FromResult((p.Id == "a" ? fixture : second).GetProperty("password").GetString()!);
        };
        await JS("window.visible = selector => [...document.querySelectorAll(selector)].find(n=>n.getClientRects().length)");
        await Wait("visible('.file-manager .files.single .pane-login') && visible('.file-tabs .active')?.innerText.includes('资源仓库')");
        var local = (FileListing)(await Call("file.list", data: new { remote = false, path = "" }))!;
        if (local.Path != form.InitialLocalFolder) throw new Exception("Independent local listing failed");
        await JS("visible('button.server').dispatchEvent(new MouseEvent('contextmenu',{bubbles:true,cancelable:true}))");
        await Wait("visible('.server-menu')");
        await Capture("server-menu");
        await Click(".server-menu button[title='单栏打开文件']");
        await Wait("visible('.file-manager .files.single')?.innerText.includes('连接验证.txt')");
        var a = (string)(await Call("file.connect", "a"))!;
        await CheckFileBrowser(a);
        await Click(".file-manager button[aria-label='双栏']");
        await Wait("visible('select[aria-label=\"右栏位置\"]')");
        await JS("const chooseB=visible('select[aria-label=\"右栏位置\"]');chooseB.value='b';chooseB.dispatchEvent(new Event('change',{bubbles:true}))");
        await Wait("visible('.file-manager .file-pane:nth-child(2)')?.innerText.includes('数据')");
        var b = (string)(await Call("file.connect", "b"))!;
        Console.WriteLine("PASS stage 1: profile landing page, independent local browsing, shortcut, SFTP-only server, single and dual panes.");
        const string left = ".file-manager .file-pane:nth-child(1) ";
        const string right = ".file-manager .file-pane:nth-child(2) ";
        await JS("visible('.file-manager .file-pane:nth-child(2) .file-row:has([title=\"数据\"])').dispatchEvent(new MouseEvent('dblclick',{bubbles:true}))");
        await Wait("visible('input[aria-label=\"右栏路径\"]').value==='/数据'");
        await Click(left + ".file-row:has([title='连接验证.txt'])");
        await Capture("dual-dark");
        await Click("button[title='复制到右栏']");
        await Click("dialog .primary");
        await Wait("visible('.file-manager .file-pane:nth-child(2)')?.innerText.includes('连接验证.txt')");
        var target = (FileListing)(await Call("file.list", "b", new { remote = true, path = "/数据" }, b))!;
        if (target.Entries.Single(x => x.Name == "连接验证.txt").Size != 10) throw new Exception("A to B incorrect length");
        await Click("button[title='交换左右栏']");
        await Wait("visible('input[aria-label=\"左栏路径\"]').value==='/数据'");
        await Click("button[title='交换左右栏']");
        await Click("button[aria-label='新建文件标签']");
        await Wait("visible('.file-tabs')?.children.length===2");
        await Click(".file-tabs > div:first-child button");
        await Wait("visible('input[aria-label=\"右栏路径\"]').value==='/数据'");
        await Click(right + "button[title='后退']");
        await Wait("visible('input[aria-label=\"右栏路径\"]').value==='/'");
        await Click(right + "button[title='前进']");
        await Wait("visible('input[aria-label=\"右栏路径\"]').value==='/数据'");
        await Call("app.theme", data: new { theme = "light" });
        await Capture("dual-light");
        form.Size = form.MinimumSize;
        await Capture("manager-compact");
        await Wait("document.documentElement.scrollWidth<=window.innerWidth");
        await Wait("visible('.file-manager .file-list')?.clientHeight>=28");
        form.Size = new Size(1240,820);
        await Call("app.theme", data: new { theme = "dark" });
        Console.WriteLine("PASS stage 2: two independent real SFTP endpoints, WebView copy, refreshed target and swap.");
        var from = new { profileId = "a", sessionId = a };
        var to = new { profileId = "b", sessionId = b };
        await Call("file.copy", data: new { from, to, sources = new[] { "/慢速传输.bin" }, destination = "/数据", conflict = "skip" });
        await Click("button[aria-label='全局传输队列']");
        await Wait("visible('.queue-page')?.innerText.includes('慢速传输.bin')");
        await Wait("visible('.queue-page')?.innerText.includes('剩余')");
        await Capture("queue-active");
        await Click(".queue-page button[title='暂停传输']");
        await Wait("visible('.queue-page button[title=\"恢复传输\"]')");
        await Capture("queue-paused");
        await Click(".queue-page button[title='恢复传输']");
        await Wait("visible('.queue-page button[title=\"暂停传输\"]')");
        await Wait("visible('.queue-page')?.innerText.includes('剩余')");
        await Click(".queue-page button[title='取消传输']");
        await Wait("visible('.queue-page')?.innerText.includes('已取消')");
        target = (FileListing)(await Call("file.list", "b", new { remote = true, path = "/数据" }, b))!;
        if (target.Entries.Any(x => x.Name.Contains("慢速传输") || x.Name.EndsWith(".part"))) throw new Exception("Cancel leaked data");
        Console.WriteLine("PASS stages 3-4: independent tabs and history, global queue, pause, resume, cancel and temp cleanup.");
        await Click("button[aria-label='文件管理']");
        await Wait("visible('input[aria-label=\"右栏路径\"]').value==='/数据'");
        await CheckSync(from, to, b);
        await JS("visible('.file-manager .file-pane:nth-child(1) .file-row:has([title=\"网站资源\"])').dispatchEvent(new MouseEvent('dblclick',{bubbles:true}))");
        await Wait("visible('input[aria-label=\"左栏路径\"]').value==='/网站资源'");
        await JS("visible('input[aria-label=\"左栏路径\"]').dispatchEvent(new PointerEvent('pointerdown',{bubbles:true}))");
        await Wait("visible('button[title=\"同步目录\"]').innerText.includes('右栏')");
        await Click("button[title='同步目录']");
        await Wait("visible('dialog strong.review-path')?.innerText.includes('资源仓库')");
        await Click("dialog button.reverse");
        await Wait("visible('dialog strong.review-path')?.innerText.includes('测试环境')");
        await Click("dialog button.reverse");
        await Wait("visible('dialog strong.review-path')?.innerText.includes('资源仓库')");
        await Click("dialog .primary");
        await Wait("visible('dialog .preview-list')?.innerText.includes('跳过')");
        await Capture("sync-skip");
        await JS("visible('dialog').dispatchEvent(new Event('cancel',{cancelable:true}))");
        await Wait("!visible('dialog')");
        var edited = Path.Combine(form.InitialLocalFolder, "index.html");
        File.WriteAllText(edited, "old");
        await Call("file.copy", data: new { from = new { profileId = "", sessionId = "" }, to,
            sources = new[] { edited }, destination = "/数据", conflict = "overwrite" });
        await Wait("visible('.file-manager .file-pane:nth-child(2) .file-row:has([title=\"index.html\"])')?.innerText.includes('3 B')");
        await JS("visible('input[aria-label=\"左栏路径\"]').dispatchEvent(new PointerEvent('pointerdown',{bubbles:true}))");
        await Click("button[title='同步目录']");
        await Wait("visible('dialog strong.review-path')?.innerText.includes('资源仓库')");
        await Click("dialog .primary");
        await Wait("visible('dialog .consent') && visible('dialog button.danger').disabled && visible('dialog button.danger').innerText.includes('右栏') && visible('dialog .preview-list').children.length===1");
        await Capture("sync-review");
        await Click("dialog .consent input");
        await Click("dialog button.danger");
        await Wait("visible('.file-manager .file-pane:nth-child(2) .file-row:has([title=\"index.html\"])')?.innerText.includes('19 B')");
        var untouched = (FileListing)(await Call("file.list", "a", new { remote = true, path = "/网站资源" }, a))!;
        if (untouched.Entries.Single().Size != 19) throw new Exception("Unexpected write to sync source");
        Console.WriteLine("PASS: sync direction, reverse preview, WebView2 overwrite consent, remote refresh and untouched source.");
        var ssh = (string)(await Call("ssh.connect", "b"))!;
        await Click(right + "button[title='仅断开文件']");
        await Wait("visible('.file-manager .file-pane:nth-child(2) .pane-login')");
        if ((string)(await Call("ssh.connect", "b"))! != ssh) throw new Exception("File-only disconnect ended SSH");
        try { await Call("file.list", "b", new { remote = true, path = "/" }, b); throw new Exception("Stale file session accepted"); }
        catch (InvalidOperationException) { }
        await Call("file.list", "a", new { remote = true, path = "/" }, a);
        await Click(right + ".pane-login button.primary");
        await Wait("visible('input[aria-label=\"右栏路径\"]')?.value==='/数据' && visible('.file-manager .file-pane:nth-child(2) .file-row [title=\"访问记录.csv\"]')");
        Console.WriteLine("PASS: file-only disconnect preserved SSH and the other pane, rejected stale file session.");
    }

    private async Task CheckSync(object from, object to, string session)
    {
        var request = new { from, to, source = "/网站资源", destination = "/数据" };
        async Task<JsonElement> Preview() => JsonSerializer.SerializeToElement(await Call("sync.preview", data: request), JsonSerializerOptions.Web);
        var comparing = Preview();
        await Call("sync.cancel");
        try { await comparing; throw new Exception("Preview cancellation was ignored"); }
        catch (OperationCanceledException) { }
        var first = await Preview();
        var token = first.GetProperty("token").GetString();
        if (first.GetProperty("items")[0].GetProperty("action").GetString() != "add")
            throw new Exception("Missing sync addition");
        await Call("file.mkdir", "b", new { remote = true, parent = "/数据", name = "index.html" }, session);
        try { await Call("sync.apply", data: new { token }); throw new Exception("Stale preview committed"); }
        catch (IOException) { }
        await Call("file.delete", "b", new { remote = true, paths = new[] { "/数据/index.html" } }, session);
        token = (await Preview()).GetProperty("token").GetString();
        await Call("sync.apply", data: new { token });
        try { await Call("sync.apply", data: new { token }); throw new Exception("Preview token reused"); }
        catch (InvalidOperationException) { }
        for (var i=0; i<50; i++)
        {
            await Task.Delay(120);
            var diff = await Preview();
            if (diff.GetProperty("items")[0].GetProperty("action").GetString() == "skip")
            {
                var listing = (FileListing)(await Call("file.list", "b", new { remote = true, path = "/数据" }, session))!;
                if (!listing.Entries.Any(e => e.Name == "访问记录.csv")) throw new Exception("Sync deleted target-only data");
                Console.WriteLine("PASS stage 5: remote sync, stale and single-use tokens, incremental skip, target-only retention.");
                return;
            }
        }
        throw new Exception("Sync did not reach incremental skip");
    }
}
