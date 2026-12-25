namespace Desk;
public partial class Shell
{
    void MonitorPage()
    {
        var p = Group(Page, "托管会话");
        monitorStatus = LabelOf("正在读取…", "Brand", 15);
        Add(p, monitorStatus, LabelOf("只检查当前 IP。连续失败才重新优选，全失败保留原映射，不发送系统通知。", "Muted"));
        var options = Group(Page, "时间与复检");
        options.IsEnabled = !watching;
        var duration = Field(options, "托管分钟数（0 表示持续）", Opt.Minutes);
        Add(options, LineOf(Btn("1 小时", () => duration.Text = "60"), Btn("3 小时", () => duration.Text = "180"), Btn("6 小时", () => duration.Text = "360"), Btn("持续运行", () => duration.Text = "0")));
        var interval = Field(options, "巡检间隔（分钟）", Opt.Interval);
        var retry = Field(options, "连续失败次数（1–5）", Opt.Failures);
        var wait = Field(options, "复检间隔（秒）", Opt.Retry);
        void SaveOptions()
        {
            Save(vm.Profile with { Settings = Opt with { Minutes = Parse.Number(duration.Text, 0, 43200), Interval = Parse.Number(interval.Text, 1, 1440), Failures = Parse.Number(retry.Text, 1, 5), Retry = Parse.Number(wait.Text, 1, 120) } });
            Say("托管参数已保存");
        }

        Add(options, Btn("保存参数", SaveOptions));
        Add(p, LineOf(Btn(watching ? "停止托管" : "开启托管", () =>
        {
            if (watching)
                Stop();
            else
            {
                SaveOptions();
                Start();
            }
        }, true), Btn("立即巡检", () => Run(Watched(), true, true)), Btn("管理范围", () => Go(1))));
    }

    void SettingsPage()
    {
        var p = Group(Page, "检测引擎");
        var parallel = Field(p, "全局并发上限（1–64）", Opt.Parallel);
        var rounds = Field(p, "每个 IP 测试轮数（1–10）", Opt.Rounds);
        var required = Field(p, "至少成功次数（不超过轮数）", Opt.Required);
        var timeout = Field(p, "单次超时秒数（1–60）", Opt.Timeout);
        var theme = Choice(["系统", "浅色", "深色"], Opt.Theme);
        Add(p, LineOf(LabelOf("外观主题", "Muted"), theme), LabelOf("所有域名共用同一并发额度。HTTPS 直连将绕过系统代理。", "Muted"), Btn("保存设置", () =>
        {
            Save(vm.Profile with { Settings = Opt with { Parallel = Parse.Number(parallel.Text, 1, 64), Rounds = Parse.Number(rounds.Text, 1, 10), Required = Parse.Number(required.Text, 1, 10), Timeout = Parse.Number(timeout.Text, 1, 60), Theme = (string)theme.SelectedItem } });
            Theme();
            RefreshList();
            Go(5);
            Say("已保存，下一次检测生效");
        }, true));
        var transfer = Group(Page, "便携配置");
        Add(transfer, LabelOf("导出到程序目录 Data/profile.json。导入时只添加新域名、合并已有候选并加载设置。", "Muted"), LineOf(Btn("导出配置", () =>
        {
            disk.Save("profile.json", vm.Profile);
            Say("已导出 Data/profile.json");
        }), Btn("导入 profile.json", () =>
        {
            if (watching)
                throw new InvalidOperationException("请先停止托管");
            var incoming = disk.Load<Profile?>("profile.json", null) ?? throw new IOException("请先将配置放入 Data/profile.json");
            incoming.Validate();
            var list = Sites.ToDictionary(x => x.Name);
            foreach (var s in incoming.Sites)
                list[s.Name] = list.TryGetValue(s.Name, out var old) ? old with
                {
                    Ips = old.Ips.Union(s.Ips).ToList()
                }

                : s;
            Save(new(incoming.Settings, list.Values.ToList()));
            Theme();
            RefreshList();
            Go(5);
            Say("配置已合并");
        })));
        Add(transfer, LabelOf("DNSFixer  1.0   ·   Windows x64   ·   关闭窗口后留在托盘", "Muted"));
    }

    void LogPage()
    {
        var p = Group(Page, "本地事件");
        var query = Box();
        query.Width = 180;
        query.ToolTip = "域名或消息";
        var level = Choice(["全部级别", "信息", "检测", "切换", "错误"], "全部级别");
        var range = Choice(["今天", "近 7 天", "近 30 天"], "近 30 天");
        var table = Table(340, ("时间", "Time", 3), ("级别", "Level", 1), ("域名", "Domain", 3), ("消息", "Message", 6));
        var preview = Box("", 104);
        preview.IsReadOnly = true;
        table.SelectionChanged += (_, _) => preview.Text = (table.SelectedItem as Entry)?.Message ?? "";
        void Load()
        {
            var since = DateTime.Today.AddDays(-new[] { 0, 6, 29 }[range.SelectedIndex]);
            table.ItemsSource = disk.Logs().Where(x => x.Time >= since && (level.SelectedIndex == 0 || x.Level == (string)level.SelectedItem) && x.Display.Contains(query.Text, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        Add(p, LineOf(query, level, range, Btn("筛选 / 刷新", Load, true)), table, preview);
        Load();
    }

    void BackupPage()
    {
        if (committing)
        {
            Add(Page, LabelOf("正在提交变更，请稍后重新打开。"));
            return;
        }

        store.Refresh();
        var p = Group(Page, "接管记录");
        Add(p, LabelOf($"{store.Owned.Count} 个域名已接管。原始映射独立保留，不随完整备份覆盖。", "Muted"), Btn("一键解除全部接管", () => Release(Sites, "全部解除")));
        var table = Table(150, ("域名", "Name", 4), ("写入 IP", "IP", 3), ("原始映射", "Before", 4));
        table.ItemsSource = store.Owned.Select(k => new { Name = k.Key, k.Value.IP, Before = string.Join(", ", k.Value.Before) }).ToList();
        Add(p, table);
        var card = Group(Page, "上一次完整备份");
        var copy = store.Last;
        if (copy == null)
        {
            Add(card, LabelOf("还没有发生过写入。", "Muted"));
            return;
        }

        byte[] current = store.Current;
        string hash = Hosts.Hash(current);
        var left = Hosts.Text(current).ReplaceLineEndings("\n").Split('\n');
        var right = Hosts.Text(copy.Bytes).ReplaceLineEndings("\n").Split('\n');
        var diff = Box("", 183);
        diff.IsReadOnly = true;
        diff.FontFamily = new("Consolas, Microsoft YaHei UI");
        var lines = new List<string>();
        for (int i = 0; i < Math.Max(left.Length, right.Length); i++)
            if (left.ElementAtOrDefault(i) != right.ElementAtOrDefault(i))
            {
                if (i < left.Length)
                    lines.Add($"- {i + 1}  {left[i]}");
                if (i < right.Length)
                    lines.Add($"+ {i + 1}  {right[i]}");
            }

        diff.Text = lines.Count == 0 ? "文本相同（可能存在换行或编码差异）" : string.Join(Environment.NewLine, lines);
        var confirm = Check("我已核对差异，恢复将覆盖当前整个 Hosts（包括外部编辑）", false);
        Add(card, LabelOf($"{File.GetLastWriteTime(disk.PathOf("Backups/latest.json")):yyyy-MM-dd HH:mm:ss}   ·   − 当前内容    + 备份内容", "Muted"), diff, confirm, Btn("恢复完整快照", () =>
        {
            if (confirm.IsChecked != true)
                throw new InvalidOperationException("请先确认差异");
            Idle();
            if (watching)
                Stop();
            Work(async ct =>
            {
                await Write([], ct, copy, hash);
                ForgetUndo();
                Say("已恢复，恢复前文件已成为新的唯一备份");
                Go(4);
            });
        }, true));
    }
}
