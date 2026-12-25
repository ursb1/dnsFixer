using Binding = System.Windows.Data.Binding;

namespace Desk;
public record ImportRow(string Key, string Addresses);
public partial class Shell
{
    TextBlock LabelOf(string text, string color = "Ink", double size = 13) => new()
    {
        Text = text,
        Foreground = B(color),
        FontSize = size,
        Margin = new(4, 4, 4, 4),
        TextTrimming = TextTrimming.CharacterEllipsis,
        ToolTip = text
    };
    Button Btn(string text, Action click, bool primary = false)
    {
        var b = new Button
        {
            Content = text
        };
        if (primary)
            b.Style = (Style)FindResource("Primary");
        b.Click += (_, _) => Safe(click);
        return b;
    }

    static TextBox Box(string value = "", double height = 0)
    {
        var b = new TextBox
        {
            Text = value
        };
        if (height > 0)
        {
            b.AcceptsReturn = true;
            b.Height = height;
            b.TextWrapping = TextWrapping.Wrap;
            b.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }

        return b;
    }

    static CheckBox Check(string title, bool value) => new()
    {
        Content = title,
        IsChecked = value
    };
    static ComboBox Choice(string[] items, string value) => new()
    {
        ItemsSource = items,
        SelectedItem = value,
        Margin = new(4),
        Padding = new(7),
        MinWidth = 100
    };
    static void Add(Panel p, params UIElement[] children)
    {
        foreach (var c in children)
            p.Children.Add(c);
    }

    static WrapPanel LineOf(params UIElement[] items)
    {
        var p = new WrapPanel();
        Add(p, items);
        return p;
    }

    StackPanel Group(Panel parent, string title)
    {
        var content = new StackPanel();
        var header = LabelOf(title, "Ink", 16);
        header.FontWeight = FontWeights.SemiBold;
        header.Margin = new(4, 0, 4, 12);
        Add(content, header);
        parent.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = content, Margin = new(0, 0, 0, 13) });
        return content;
    }

    TextBox Field(Panel p, string title, object value)
    {
        var b = Box(value.ToString() ?? "");
        b.Width = 210;
        var label = LabelOf(title, "Muted");
        label.Width = 230;
        label.VerticalAlignment = VerticalAlignment.Center;
        Add(p, LineOf(label, b));
        return b;
    }

    static DataGrid Table(double height, params (string title, string key, int weight)[] columns)
    {
        var grid = new DataGrid
        {
            Height = height,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            SelectionMode = DataGridSelectionMode.Extended
        };
        foreach (var(title, key, weight)in columns)
            grid.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding(key), Width = new DataGridLength(weight, DataGridLengthUnitType.Star) });
        return grid;
    }

    void Save(Profile profile, bool undo = false)
    {
        Idle();
        profile.Validate();
        disk.Save("config.json", profile);
        if (undo)
        {
            undoProfile = vm.Profile;
            undoUntil = DateTime.UtcNow.AddSeconds(12);
            Undo.Visibility = UndoSide.Visibility = Visibility.Visible;
        }
        else
            ForgetUndo();
        vm.Profile = profile;
        RefreshList();
    }

    void ForgetUndo()
    {
        undoProfile = null;
        Undo.Visibility = UndoSide.Visibility = Visibility.Collapsed;
    }

    void UndoEdit(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (undoProfile == null)
            return;
        Save(undoProfile);
        if (Sites.FirstOrDefault(x => x.Name == detail)is { } s)
            ShowSite(s);
        else
            CloseSide();
        Say("已撤销配置编辑");
    });
    void Replace(Site original, Site site)
    {
        Save(vm.Profile with { Sites = Sites.Select(x => x == original ? site : x).ToList() }, true);
        ShowSite(site);
    }

    void AddSites(object s, RoutedEventArgs e)
    {
        Open("添加域名");
        var form = Group(Drawer, "域名或完整网址");
        var names = Box("", 138);
        var ips = Box("", 124);
        var note = Box();
        Add(form, LabelOf("每行一个，自动提取主机名并去重", "Muted"), names, LabelOf("初始候选 IP（可选，每个域名独立复制）", "Muted"), ips, LabelOf("备注", "Muted"), note, Btn("添加到列表", () =>
        {
            var hosts = Parse.Batch(names.Text, Parse.Host, Sites.Select(x => x.Name));
            var pool = Parse.Batch(ips.Text, Parse.IP);
            if (hosts.Items.Count > 0)
            {
                Save(vm.Profile with { Sites = [..Sites, ..hosts.Items.Select(n => new Site(n, [..pool.Items], note.Text.Trim()))] }, true);
                CloseSide();
                Search.Clear();
                Filter.SelectedIndex = 0;
            }

            Say("域名：" + hosts.Report + "    IP：" + pool.Report);
        }, true));
        names.Focus();
    }

    void ImportHosts(object s, RoutedEventArgs e) => Safe(() =>
    {
        Open("从 Hosts 导入");
        var table = Table(420, ("域名", "Key", 4), ("现有 IP", "Addresses", 5));
        table.ItemsSource = Hosts.Read(store.Current).Select(kv => new ImportRow(kv.Key, string.Join(", ", kv.Value))).ToArray();
        Add(Drawer, LabelOf("按 Ctrl 或 Shift 多选。仅合并候选，不会改写文件。", "Muted"), table, LineOf(Btn("全选", () => table.SelectAll()), Btn("合并选中项", () =>
        {
            var list = Sites.ToDictionary(x => x.Name);
            var actual = Hosts.Read(store.Current);
            foreach (ImportRow row in table.SelectedItems)
            {
                string name = row.Key;
                var site = list.GetValueOrDefault(name) ?? new Site(name, []);
                list[name] = site with
                {
                    Ips = site.Ips.Union(actual[name]).ToList()
                };
            }

            Save(vm.Profile with { Sites = list.Values.ToList() }, true);
            CloseSide();
            Say("已合并所选 Hosts 记录");
        }, true)));
    });
    void EnableSome(object s, RoutedEventArgs e) => Safe(() =>
    {
        var selected = Selected;
        Save(vm.Profile with { Sites = Sites.Select(x => selected.Contains(x) ? x with { Enabled = true } : x).ToList() }, true);
    });
    void DisableSome(object s, RoutedEventArgs e) => Release(Selected, "禁用");
    void DeleteSome(object s, RoutedEventArgs e) => Release(Selected, "删除");
    void Release(IEnumerable<Site> selected, string operation, Site? replacement = null)
    {
        var names = selected.Select(x => x.Name).ToHashSet();
        if (watching && busy)
        {
            Say("正在巡检，请先停止托管再操作");
            return;
        }

        if (watching)
            Stop();
        Work(async ct =>
        {
            RefreshList();
            var keys = operation == "全部解除" ? store.Owned.Keys.ToArray() : names.ToArray();
            var updated = Sites.Where(x => operation != "删除" || !names.Contains(x.Name)).Select(x => !names.Contains(x.Name) ? x : replacement ?? (operation == "禁用" ? x with { Enabled = false } : x)).ToList();
            var profile = vm.Profile with
            {
                Sites = updated
            };
            profile.Validate();
            await Write(keys.ToDictionary(x => x, _ => (string? )null), ct);
            disk.Save("config.json", profile);
            vm.Profile = profile;
            ForgetUndo();
            foreach (string name in keys)
            {
                vm.Faults.Remove(name);
                if (operation is "删除" or "更名")
                {
                    vm.Scores.Remove(name);
                    vm.Trend.Remove(name);
                }

                Log(operation + " · 已解除接管", name);
            }

            disk.Save("state.json", vm.Scores);
            disk.Save("trend.json", vm.Trend);
            CloseSide();
            Say(operation + "完成");
            if (page == 4)
                Go(4);
        });
    }

    void Details(object sender, RoutedEventArgs e) => Safe(() => ShowSite(((DomainRow)((Button)sender).DataContext).Site));
    void ShowSite(Site site)
    {
        Open(site.Name);
        detail = site.Name;
        var row = vm.Rows.First(x => x.Name == site.Name);
        var summary = Group(Drawer, "当前映射   " + row.IP);
        var watch = Check("参与自动托管", site.Watch);
        watch.Click += (_, _) => Safe(() => Replace(site, site with { Watch = watch.IsChecked == true }));
        Add(summary, LineOf(LabelOf(row.Badge + "    " + row.Delay + "    " + (row.Score?.Time.ToString("MM-dd HH:mm:ss") ?? "未检测"), "Muted"), watch), LineOf(Btn("⚡ 优选并应用", () => Run([site], true), true), Btn("仅测速", () => Run([site], false)), Btn("解除接管", () => Release([site], "恢复")), Btn("取消任务", () => job?.Cancel())));
        if (vm.Trend.GetValueOrDefault(site.Name)is { Count: > 1 } trend)
        {
            double max = Math.Max(1, trend.Max());
            var bars = LineOf(LabelOf("近期响应 (ms)", "Muted"));
            foreach (double d in trend)
                Add(bars, new Border { Background = B("Brand"), CornerRadius = new(2), VerticalAlignment = VerticalAlignment.Bottom, Height = 3 + 20 * d / max, Width = 12, Margin = new(2), ToolTip = $"{d:0.#} ms" });
            Add(summary, bars);
        }

        var pool = Group(Drawer, $"独立候选池   /   {site.Ips.Count}");
        var table = Table(218, ("候选 IP", "IP", 4), ("耗时", "Delay", 2), ("成功率", "Percent", 2), ("状态", "Status", 2));
        table.Columns[1].SortMemberPath = "Median";
        table.Columns[2].SortMemberPath = "Rate";
        var style = new Style(typeof(DataGridRow));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding("Error")));
        table.RowStyle = style;
        var scores = vm.Scores.GetValueOrDefault(site.Name) ?? [];
        table.ItemsSource = site.Ips.Select(ip =>
        {
            var result = scores.FirstOrDefault(x => x.IP == ip);
            return new ResultRow(ip, result, ip == row.IP ? "已生效" : result == null ? "待测" : result.Success == 0 ? "不可用" : result.Rate < 1 ? "波动" : "可用");
        }).OrderByDescending(x => x.Rate).ThenBy(x => x.Median).ToList();
        string[] Pick() => table.SelectedItems.Cast<ResultRow>().Select(x => x.IP).ToArray();
        string Single() => Pick()is [var ip] ? ip : throw new InvalidOperationException("请选中一条候选 IP");
        void Copy()
        {
            if (Pick().Length > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, Pick()));
        }

        void Remove()
        {
            var ids = Pick();
            if (ids.Length > 0)
                Replace(site, site with { Ips = site.Ips.Except(ids).ToList() });
        }

        var menu = table.ContextMenu = new ContextMenu();
        void Item(string title, Action a)
        {
            var m = new MenuItem
            {
                Header = title
            };
            m.Click += (_, _) => Safe(a);
            menu.Items.Add(m);
        }

        Item("复制所选", Copy);
        Item("单独测速", () => Run([site], false, false, Single()));
        Item("指定应用", () => Manual(site, Single()));
        Item("删除所选", Remove);
        table.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(table, e.OriginalSource as DependencyObject)is DataGridRow r && !r.IsSelected)
                table.SelectedItem = r.Item;
        };
        table.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete)
                Safe(Remove);
        };
        var batch = Box("", 78);
        void Edit(bool add)
        {
            var parsed = Parse.Batch(batch.Text, Parse.IP, add ? site.Ips : null);
            var list = add ? site.Ips.Concat(parsed.Items).ToList() : site.Ips.Except(parsed.Items).ToList();
            int delta = Math.Abs(list.Count - site.Ips.Count);
            if (delta != 0)
                Replace(site, site with { Ips = list });
            Say((add ? "新增 " : "移除 ") + delta + "   ·   " + parsed.Report);
        }

        Add(pool, table, LineOf(Btn("全选", () => table.SelectAll()), Btn("复制所选", Copy), Btn("删除所选", Remove), Btn("指定应用", () => Manual(site, Single()))), LabelOf("粘贴多行 IP，支持逗号、空格、制表符", "Muted"), batch, LineOf(Btn("＋ 批量添加", () => Edit(true), true), Btn("按粘贴内容删除", () => Edit(false))));
        var settings = Group(Drawer, "域名与检测配置");
        var host = Field(settings, "域名", site.Name);
        var note = Field(settings, "备注", site.Note);
        var proto = Choice(["HTTPS", "TCP"], site.Tcp ? "TCP" : "HTTPS");
        Add(settings, proto);
        var port = Field(settings, "端口", site.Port);
        var path = Field(settings, "请求路径", site.Path);
        var codes = Field(settings, "状态码（如 200-399,403）", site.Codes);
        Add(settings, LineOf(Btn("保存配置", () =>
        {
            var changed = site with
            {
                Name = Parse.Host(host.Text),
                Note = note.Text.Trim(),
                Tcp = proto.SelectedIndex == 1,
                Port = Parse.Number(port.Text, 1, 65535),
                Path = path.Text.Trim(),
                Codes = codes.Text.Trim()
            };
            changed.Validate();
            if (changed.Name == site.Name)
                Replace(site, changed);
            else
                Release([site], "更名", changed);
        }, true), Btn(site.Enabled ? "禁用" : "启用", () =>
        {
            if (site.Enabled)
                Release([site], "禁用");
            else
                Replace(site, site with { Enabled = true });
        }), Btn("删除域名", () => Release([site], "删除"))));
        var history = Group(Drawer, "最近切换");
        foreach (var e in vm.Events.Where(e => e.Domain == site.Name && e.Level == "切换").Take(5))
            Add(history, LabelOf(e.Display, "Muted"));
        if (history.Children.Count == 1)
            Add(history, LabelOf("暂无切换记录", "Muted"));
    }
}
