namespace PortBridge;

internal sealed partial class DesktopTests
{
    private async Task CheckFileBrowser(string session)
    {
        // Text in a hidden or zero-height pane is not a usable directory listing.
        await JS("""
            window.readable = title => {
              const row = visible('.file-row [title="'+title+'"]')
              if (!row) return false
              const r = row.getBoundingClientRect(), list = row.closest('.file-list').getBoundingClientRect()
              return r.width > 60 && r.height > 10 && r.top >= list.top && r.bottom <= list.bottom + 1 &&
                r.right <= innerWidth && r.left >= 0 && row.contains(document.elementFromPoint(r.left+3, r.top+r.height/2))
            }
            window.fillInput = (selector, text) => {
              const input = visible(selector)
              input.value = text
              input.dispatchEvent(new Event('input',{bubbles:true}))
            }
            """);
        await Wait("readable('连接验证.txt')");
        await Wait("visible('.directory-tree .tree-node[data-path=\"/兼容性\"]')");
        await Capture("single-dark");
        await Call("app.theme", data: new { theme = "light" });
        await Capture("single-light");
        await Click(".tree-node[data-path='/兼容性']");
        await Wait("readable('正常.txt') && visible('.file-row.invalid input')?.disabled");
        await Click(".file-label input");
        await Wait("visible('.file-info').innerText.includes('选中 1 项') && !visible('.file-row.invalid.selected')");
        await JS("visible('.file-row .name[title=\"正常.txt\"]').dispatchEvent(new MouseEvent('contextmenu',{bubbles:true,cancelable:true}))");
        await Click(".file-context button:last-child");
        await Wait("visible('dialog')?.innerText.includes('1001') && visible('dialog').innerText.includes('rw-r-----')");
        await JS("visible('dialog').dispatchEvent(new Event('cancel',{cancelable:true}))");
        await Wait("!visible('dialog')");
        await Capture("unusual-name");
        form.PickDownload = _ => form.InitialLocalFolder;
        await Click(".pane-tools button[title='下载所选']");
        await Wait("visible('dialog .source-list')?.children.length===1 && visible('dialog .source-list').innerText.includes('正常.txt')");
        await Click("dialog .primary");
        var downloaded = Path.Combine(form.InitialLocalFolder, "正常.txt");
        await Until(() => File.Exists(downloaded), "Valid SFTP sibling was not downloaded", 30);
        if (File.ReadAllText(downloaded) != "ok") throw new Exception("Downloaded the wrong file");
        if (await JS("!!visible('.file-manager .activity.expanded')") == "true")
            await Click(".file-manager .activity-header button:first-child");
        await JS("""
            fillInput('.pathbar > input','/重试测试')
            visible('.pathbar').dispatchEvent(new Event('submit',{cancelable:true}))
            """);
        await Wait("visible('.file-error')?.innerText.includes('重试测试') && visible('button[title=\"上传文件\"]').disabled");
        await Call("file.mkdir", "a", new { remote = true, parent = "/", name = "重试测试" }, session);
        await Click(".file-error button");
        await Wait("visible('.pathbar > input').value==='/重试测试' && visible('.file-list')?.innerText.includes('文件夹为空')");
        await CheckSingleUpload(session);
        await Click("button[title='上一级']");
        await Wait("readable('连接验证.txt')");
        await Call("file.delete", "a", new { remote = true, paths = new[] { "/重试测试" } }, session);
        await Click("button[title='刷新']");
        await Wait("!visible('.file-row [title=\"重试测试\"]')");
        await Click(".file-label button[data-column='size']");
        await Wait("visible('.file-list').innerText.indexOf('连接验证.txt') < visible('.file-list').innerText.indexOf('慢速传输.bin')");
        await JS("fillInput('.file-search input','验证.TXT')");
        await Wait("visible('.file-list').querySelectorAll('.file-row').length===1 && readable('连接验证.txt')");
        await Click(".file-row [title='连接验证.txt']");
        await Click(".manager-header button[aria-label='终端']");
        await Wait("visible('.tabs .chosen')?.innerText.includes('终端')");
        await Click(".workspace .tabs button:nth-child(2)");
        await Wait("visible('.file-tabs')?.children.length===1 && visible('.file-row.selected [title=\"连接验证.txt\"]')");
        foreach (var (width, height, zoom) in new[] { (890,690,1.0), (760,520,1.0), (1240,820,1.5), (1240,820,2.0) })
        {
            form.Size = new Size(width,height);
            form.Browser.ZoomFactor = zoom;
            await Capture($"single-{width}-{(int)(100*zoom)}");
            await Wait("readable('连接验证.txt') && visible('.file-list').scrollWidth<=visible('.file-list').clientWidth");
        }
        form.Browser.ZoomFactor = 1.0;
        await JS("fillInput('.file-search input','')");
        await Wait("!visible('.file-row.selected') && readable('慢速传输.bin')");
        await CheckLocalTab();
        Console.WriteLine("PASS: visible remote rows, directory tree, bad name isolation, retry, selection, sorting, filtering, tab reuse and DPI.");
    }

    private async Task CheckSingleUpload(string session)
    {
        var calls = 0;
        form.PickUpload = _ => ++calls == 1 ? null :
            [Path.Combine(form.InitialLocalFolder,"正常.txt"), Path.Combine(form.InitialLocalFolder,"部署记录.txt")];
        await Click("button[title='上传文件']");
        await Until(() => calls == 1, "Upload picker did not open");
        await Wait("!visible('dialog')");
        await Click("button[title='上传文件']");
        await Wait("visible('dialog .source-list')?.children.length===2");
        async Task<FileListing> List() => (FileListing)(await Call("file.list", "a", new { remote = true, path = "/重试测试" }, session))!;
        if ((await List()).Entries.Length != 0) throw new Exception("Uploaded before confirmation");
        await Click("dialog .primary");
        await Wait("readable('正常.txt') && readable('部署记录.txt')");
        var files = (await List()).Entries;
        if (files.Length != 2 || files.Sum(e => e.Size) != 12) throw new Exception("Unexpected multi-file upload");
        await Call("file.delete", "a", new { remote = true, paths = files.Select(e => e.Path).ToArray() }, session);
        if (await JS("!!visible('.file-manager .activity.expanded')") == "true")
            await Click(".file-manager .activity-header button:first-child");
        Console.WriteLine("PASS: download valid sibling, cancel picker, confirm multi-file upload, automatic refresh.");
    }

    private async Task CheckLocalTab()
    {
        var folder = Path.Combine(form.InitialLocalFolder, "多文件");
        Directory.CreateDirectory(folder);
        for (var i=0; i<1200; i++) File.WriteAllText(Path.Combine(folder,$"{i:0000}.txt"),"");
        File.SetAttributes(Path.Combine(folder,"0000.txt"), FileAttributes.Hidden);
        await Click("button[aria-label='新建文件标签']");
        await Wait("readable('多文件')");
        await Click(".tree-node[data-path$='多文件']");
        await Wait("readable('0000.txt') && visible('.file-info').innerText.includes('1200')");
        await Click("button[title='不显示隐藏项']");
        await Wait("!visible('.file-row [title=\"0000.txt\"]') && readable('0001.txt')");
        await JS("visible('.file-list').dispatchEvent(new KeyboardEvent('keydown',{key:'End',bubbles:true}))");
        await Wait("readable('1199.txt') && visible('.file-list').querySelectorAll('.file-row').length<100");
        await Click(".file-tabs > div:first-child button");
        await Wait("readable('连接验证.txt')");
        await Click(".file-tabs > div:last-child button");
        await Wait("readable('1199.txt') && visible('.file-list').getAttribute('aria-busy')==='false'");
        await Click(".file-tabs .active button[aria-label='关闭文件标签']");
        await Wait("readable('连接验证.txt')");
    }
}
