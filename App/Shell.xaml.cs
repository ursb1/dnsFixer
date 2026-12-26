global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
global using System.Windows;
global using System.Windows.Controls;
global using System.Windows.Media;
global using System.Windows.Input;
global using System.Windows.Threading;
global using Fix;
global using Forms = System.Windows.Forms;
using System.Windows.Media.Animation;
using System.Text.Json;
using System.Diagnostics;

namespace Desk;
public record DomainRow(Site Site, string IP, string Status, Score? Score, Brush Color, string Reason)
{
    public string Name => Site.Name;
    public string Note => Site.Note;
    public int Count => Site.Ips.Count;
    public string Badge => "●  " + Status;
    public string Delay => Score?.Delay ?? "—";
    public double? Median => Score?.Median;
}

public record ResultRow(string IP, Score? Score, string Status)
{
    public double? Median => Score?.Median;
    public double? Rate => Score?.Rate;
    public string Delay => Score?.Delay ?? "—";
    public string Percent => Rate?.ToString("P0") ?? "—";
    public string Error => Score?.Error ?? "";
}

public sealed class DashboardModel
{
    public Profile Profile = new(new(), []);
    public Dictionary<string, List<Score>> Scores = [];
    public Dictionary<string, string> Faults = [];
    public Dictionary<string, List<double>> Trend = [];
    public List<Entry> Events = [];
    public List<DomainRow> Rows = [];
    public Dictionary<string, List<string>> Actual = [];
    public string? Active(string name) => Actual.GetValueOrDefault(name)is [var ip] ? ip : null;
    public void Sync(MappingStore store, Func<string, Brush> brush)
    {
        store.Refresh();
        Actual = Hosts.Read(store.Current);
        Rows = Profile.Sites.Select(s =>
        {
            var ip = Active(s.Name);
            var owned = store.Owned.GetValueOrDefault(s.Name);
            var score = Scores.GetValueOrDefault(s.Name)?.FirstOrDefault(x => x.IP == ip);
            string? error = Faults.GetValueOrDefault(s.Name);
            string status = !s.Enabled ? "已禁用" : owned != null && owned.IP != ip ? "未同步" : error != null ? "异常" : owned == null ? "待应用" : !s.Ips.Contains(ip!) ? "已移出池" : score == null ? "已应用" : score.Success == 0 ? "异常" : "正常";
            return new DomainRow(s, ip ?? (Actual.ContainsKey(s.Name) ? "多条映射" : "—"), status, score, brush(status switch
            {
                "正常" or "已应用" => "Good",
                "异常" => "Bad",
                "未同步" or "已移出池" => "Amber",
                _ => "Muted"
            }), error ?? score?.Error ?? status);
        }).ToList();
    }
}

public partial class Shell : Window
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool smoke = args is ["--smoke-test"] && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
        if (smoke)
            try
            {
                var testApp = new Application();
                var window = new Shell(true);
                window.Show();
                window.UpdateLayout();
                window.Domains.SelectedItems.Add(window.Domains.Items[1]);
                window.RefreshList();
                if (window.Selected is not [{ Name: "selected.test" }] || window.Bulk.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("批量操作未保留勾选的域名");
                for (int n = 0; n < 6; n++)
                {
                    window.Go(n);
                    window.UpdateLayout();
                }

                window.ShowSite(window.Sites.First());
                window.UpdateLayout();
                window.Quit(null, EventArgs.Empty);
                return 0;
            }
            catch (Exception e)
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "smoke-error.txt"), e.ToString());
                return 1;
            }

        using var instance = new Mutex(true, @"Local\DNSFixer.Desktop.v1", out bool first);
        if (!first)
        {
            MessageBox.Show("DNSFixer 已运行，请从系统托盘打开。");
            return 1;
        }

        try
        {
            var app = new Application();
            var shell = new Shell();
            return app.Run(shell);
        }
        catch (Exception e)
        {
            MessageBox.Show("请检查程序目录写入权限及 Data 内文件。\n" + e.Message, "DNSFixer");
            return 1;
        }
    }

    readonly Disk disk = new(Path.Combine(AppContext.BaseDirectory, "Data"));
    readonly Writer writer = new();
    readonly MappingStore store;
    readonly DashboardModel vm = new();
    readonly Forms.NotifyIcon tray = new();
    readonly DispatcherTimer timer = new()
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    readonly string[] labels = ["控制台", "域名管理", "自动托管", "运行日志", "备份恢复", "设置"];
    readonly string[] glyphs = ["\uE80F", "\uE774", "\uE823", "\uE9D9", "\uE777", "\uE713"];
    readonly string[] descriptions = ["连接质量与 Hosts 映射概览", "独立候选池  /  点击域名查看详情", "仅在当前 IP 失效时切换", "本地记录  /  最多 30 天、20 MB", "仅保留上次改写前的一份完整快照", "检测参数与便携配置"];
    int page;
    bool quitting, busy, watching, committing;
    DateTime until, next, lastTick, undoUntil;
    CancellationTokenSource? job;
    int done, patrols, switches;
    string? detail;
    Profile? undoProfile;
    Settings Opt => vm.Profile.Settings;

    IEnumerable<Site> Sites => vm.Profile.Sites;

    Site[] Selected => Domains.SelectedItems.Cast<DomainRow>().Select(x => x.Site).ToArray();

    Brush B(string key) => (Brush)FindResource(key);
    static Brush Paint(string color) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    static Visibility ShowIf(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    public Shell() : this(false)
    {
    }

    Shell(bool smoke)
    {
        InitializeComponent();
        Directory.CreateDirectory(disk.PathOf("Temp"));
        Environment.SetEnvironmentVariable("TMP", disk.PathOf("Temp"));
        Environment.SetEnvironmentVariable("TEMP", disk.PathOf("Temp"));
        using (var f = File.Open(disk.PathOf("Temp/write-check"), FileMode.OpenOrCreate, FileAccess.Write))
        {
        }

        vm.Profile = disk.Load("config.json", vm.Profile);
        vm.Profile.Validate();
        vm.Scores = disk.Load("state.json", vm.Scores);
        vm.Trend = disk.Load("trend.json", vm.Trend);
        vm.Events = disk.Logs().Take(300).ToList();
        string file = Hosts.SystemFile;
        if (smoke)
        {
            file = disk.PathOf("Temp/mock.hosts");
            File.WriteAllText(file, "# test");
            vm.Profile.Sites.Add(new Site("example.test", ["192.0.2.1"]));
            vm.Profile.Sites.Add(new Site("selected.test", ["192.0.2.2"]));
        }

        store = new(disk, file, writer);
        Theme();
        Filter.ItemsSource = new[]
        {
            "全部状态",
            "正常",
            "异常",
            "待应用",
            "已禁用",
            "未同步",
            "已移出池",
            "已应用"
        };
        Filter.SelectedIndex = 0;
        Filter.SelectionChanged += (_, _) => FilterRows();
        Search.TextChanged += (_, _) => FilterRows();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                CloseSide();
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                CloseSide();
                Go(1);
                Search.Focus();
                Search.SelectAll();
                e.Handled = true;
            }
        };
        Closing += (_, e) =>
        {
            if (!quitting)
            {
                e.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            timer.Stop();
            job?.Cancel();
            writer.Dispose();
            tray.Visible = false;
            tray.Dispose();
            appIcon.Dispose();
        };
        RefreshList();
        Go(0);
        if (smoke)
            return;
        InitTray();
        timer.Tick += (_, _) => Safe(Tick);
        timer.Start();
        Tick();
    }

    void Theme()
    {
        bool dark = Opt.Theme == "深色" || Opt.Theme == "系统" && Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1)is 0;
        string[] keys = ["CanvasBg", "Paper", "Ink", "Muted", "Line", "Tint", "Brand", "Good", "Bad", "Amber"];
        string[] colors = dark ? ["#111827", "#1B2539", "#E3EAFF", "#ABB8D3", "#30415D", "#30385E", "#A8ACFF", "#49DDB4", "#FF8195", "#F4B860"] : ["#F4F6FB", "#FFFFFF", "#17233B", "#61718A", "#E2E7F0", "#EEF0FF", "#4F52DB", "#07815F", "#CC4458", "#AD6418"];
        for (int i = 0; i < keys.Length; i++)
            Resources[keys[i]] = Paint(colors[i]);
    }

    void Say(string s)
    {
        Notice.Text = Tip.Text = s;
    }

    void Log(string message, string name = "", string level = "信息")
    {
        var e = new Entry(DateTime.Now, level, name, message);
        vm.Events.Insert(0, e);
        if (vm.Events.Count > 300)
            vm.Events.RemoveAt(300);
        try
        {
            disk.Append(e);
        }
        catch (Exception err)
        {
            Say(err.Message);
        }

        UpdateFeed();
    }

    void UpdateFeed()
    {
        Recent.Children.Clear();
        foreach (var e in vm.Events.Take(2))
            Recent.Children.Add(LabelOf(e.Display, e.Level == "错误" ? "Bad" : "Muted"));
        if (vm.Events.Count == 0)
            Recent.Children.Add(LabelOf("还没有活动。添加域名后，可先仅测速，再决定是否应用。", "Muted"));
    }

    void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Error(e);
        }
    }

    void Error(Exception e)
    {
        Say(e.Message);
        Log(e.Message, "", "错误");
    }

    void Go(int n)
    {
        page = n;
        TitleText.Text = labels[n];
        Subtitle.Text = descriptions[n];
        Navigation.Children.Clear();
        for (int i = 0; i < labels.Length; i++)
        {
            int id = i;
            var b = Btn("", () => Safe(() => Go(id)));
            var line = new StackPanel
            {
                Orientation = Orientation.Horizontal
            };
            line.Children.Add(new TextBlock { Text = glyphs[i], FontFamily = new("Segoe Fluent Icons"), FontSize = 17, Margin = new(0, 1, 13, 0) });
            line.Children.Add(new TextBlock { Text = labels[i] });
            b.Content = line;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Padding = new(14, 13, 0, 13);
            b.Background = b.BorderBrush = Paint(n == i ? "#5056D9" : "#151D35");
            b.Foreground = Paint(n == i ? "#FFFFFF" : "#BFCBE1");
            Navigation.Children.Add(b);
        }

        Other.Visibility = ShowIf(n > 1);
        Actions.Visibility = Dashboard.Visibility = ShowIf(n <= 1);
        Cards.Visibility = Feed.Visibility = ShowIf(n == 0);
        Page.Children.Clear();
        Other.ScrollToTop();
        if (n == 2)
            MonitorPage();
        if (n == 3)
            LogPage();
        if (n == 4)
            BackupPage();
        if (n == 5)
            SettingsPage();
    }

    void RefreshList()
    {
        if (committing)
            return;
        vm.Sync(store, B);
        FilterRows();
        Cards.Children.Clear();
        void Card(string title, int total, int filter, string color, string symbol)
        {
            var box = new DockPanel();
            var icon = LabelOf(symbol, color, 22);
            icon.FontFamily = new("Segoe Fluent Icons");
            icon.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(icon, Dock.Right);
            box.Children.Add(icon);
            var stack = new StackPanel();
            stack.Children.Add(LabelOf(title, "Muted", 12));
            stack.Children.Add(LabelOf(total.ToString(), "Ink", 25));
            box.Children.Add(stack);
            var btn = Btn("", () =>
            {
                Search.Clear();
                Filter.SelectedIndex = filter;
                if (filter == 0 && title == "候选 IP")
                    Go(1);
            });
            btn.Content = box;
            btn.Padding = new(16, 9, 16, 9);
            btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Cards.Children.Add(btn);
        }

        Card("管理域名", vm.Rows.Count, 0, "Brand", "\uE774");
        Card("正常运行", vm.Rows.Count(x => x.Status == "正常"), 1, "Good", "\uE73E");
        Card("异常域名", vm.Rows.Count(x => x.Status == "异常"), 2, "Bad", "\uE7BA");
        Card("候选 IP", Sites.Sum(x => x.Ips.Count), 0, "Brand", "\uE968");
        UpdateFeed();
        if (tray.Visible)
            UpdateTray();
    }

    void FilterRows()
    {
        var picked = Selected.Select(s => s.Name).ToHashSet();
        string q = Search.Text.Trim();
        Hint.Visibility = ShowIf(q.Length == 0);
        bool Has(string s) => s.Contains(q, StringComparison.OrdinalIgnoreCase);
        var rows = vm.Rows.Where(r => (Filter.SelectedIndex <= 0 || r.Status == Filter.SelectedItem as string) && (Has(r.Name) || Has(r.Note) || Has(r.IP) || r.Site.Ips.Any(Has))).ToList();
        Domains.ItemsSource = rows;
        foreach (var r in rows.Where(x => picked.Contains(x.Name)))
            Domains.SelectedItems.Add(r);
        Empty.Visibility = ShowIf(rows.Count == 0);
        EmptyText.Text = vm.Rows.Count == 0 ? "添加第一个域名，开始维护你的 Hosts" : "没有符合筛选条件的域名";
    }

    void ChangedSelection(object sender, SelectionChangedEventArgs e)
    {
        int n = Domains.SelectedItems.Count;
        Picked.Text = $"已选 {n} 项";
        Bulk.Visibility = ShowIf(n > 0);
        All.IsChecked = n > 0 && n == Domains.Items.Count;
    }

    void ToggleCheck(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject child || ItemsControl.ContainerFromElement(Domains, child)is not DataGridRow row)
            return;
        for (var el = child; el != null && el != row; el = VisualTreeHelper.GetParent(el))
        {
            if (el is not Visual)
                break;
            if (el is not CheckBox)
                continue;
            row.IsSelected = !row.IsSelected;
            e.Handled = true;
            break;
        }
    }

    void SelectVisible(object s, RoutedEventArgs e)
    {
        if (All.IsChecked == true)
            Domains.SelectAll();
        else
            Domains.UnselectAll();
    }

    void Reload(object s, RoutedEventArgs e) => Safe(() =>
    {
        RefreshList();
        Say("已刷新系统 Hosts");
    });
    void Quit(object? s, EventArgs e)
    {
        if (committing)
        {
            Say("正在写入，请稍后退出");
            return;
        }

        quitting = true;
        Close();
    }

    void CloseDrawer(object s, RoutedEventArgs e) => CloseSide();
    void CloseSide()
    {
        detail = null;
        Overlay.Visibility = Visibility.Collapsed;
        Drawer.Children.Clear();
    }

    void Open(string title)
    {
        detail = null;
        DrawerTitle.Text = title;
        Drawer.Children.Clear();
        Tip.Text = "";
        if (!Overlay.IsVisible)
            Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        Overlay.Visibility = Visibility.Visible;
    }

    void InitTray()
    {
        tray.Text = "DNSFixer";
        tray.Icon = appIcon;
        tray.DoubleClick += (_, _) => Restore();
        var menu = tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        menu.Items.Add("打开控制台", null, (_, _) => Restore());
        menu.Items.Add("立即巡检", null, (_, _) => Run(Watched(), true, true));
        menu.Items.Add("全部优选", null, ApplyAllTray);
        menu.Items.Add("停止托管", null, (_, _) => Stop());
        menu.Items.Add("退出程序", null, Quit);
        tray.Visible = true;
        UpdateTray();
    }

    void Restore()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    void UpdateTray()
    {
        bool bad = vm.Rows.Any(x => x.Status == "异常");
        tray.Text = "DNSFixer · " + (watching ? "托管中" : "未托管") + (bad ? " · 存在异常" : "");
        tray.ContextMenuStrip!.Items[3].Enabled = watching;
        tray.Icon = bad ? System.Drawing.SystemIcons.Warning : watching ? System.Drawing.SystemIcons.Information : appIcon;
    }

    readonly System.Drawing.Icon appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)!;
    void ApplyAllTray(object? s, EventArgs e) => Run(Sites, true);
}
