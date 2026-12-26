namespace Desk;
public partial class Shell
{
    TextBlock? monitorStatus;
    void TestAll(object s, RoutedEventArgs e) => Run(Sites, false);
    void ApplyAll(object s, RoutedEventArgs e) => Run(Sites, true);
    void TestSome(object s, RoutedEventArgs e) => Run(Selected, false);
    void ApplySome(object s, RoutedEventArgs e) => Run(Selected, true);
    void SelectOne(object s, RoutedEventArgs e) => Run([((DomainRow)((Button)s).DataContext).Site], true);
    void Cancel(object s, RoutedEventArgs e) => job?.Cancel();
    Site[] Watched() => Sites.Where(x => x.Enabled && x.Watch).ToArray();
    void Idle()
    {
        if (busy)
            throw new InvalidOperationException("任务进行中，请先取消或等待完成");
    }

    async void Work(Func<CancellationToken, Task> body)
    {
        if (busy)
        {
            Say("已有任务在运行");
            return;
        }

        busy = true;
        job = new();
        done = 0;
        CancelJob.Visibility = Visibility.Visible;
        try
        {
            await body(job.Token);
        }
        catch (OperationCanceledException)
        {
            Say("任务已取消");
        }
        catch (Exception err)
        {
            Error(err);
            if (watching && !writer.Connected)
                Stop();
        }
        finally
        {
            if (!watching)
                writer.Dispose();
            job.Dispose();
            job = null;
            busy = false;
            committing = false;
            CancelJob.Visibility = Visibility.Collapsed;
            Safe(() =>
            {
                RefreshList();
                if (detail != null && Sites.FirstOrDefault(x => x.Name == detail)is { } site)
                {
                    string msg = Notice.Text;
                    ShowSite(site);
                    Tip.Text = msg;
                }
            });
        }
    }

    async Task<HashSet<string>> Write(Dictionary<string, string?> changes, CancellationToken ct, Fix.Image? restore = null, string? hash = null)
    {
        ct.ThrowIfCancellationRequested();
        if (restore == null && changes.Count == 0)
            return [];
        var pending = store.PendingTargets(changes);
        if (restore == null && pending.Count == 0)
            return [];
        if (watching && !writer.Connected)
            throw new IOException("授权连接中断，托管已停止");
        if (!watching)
            await writer.Open();
        ct.ThrowIfCancellationRequested();
        if (watching && until <= DateTime.UtcNow)
            throw new OperationCanceledException();
        ForgetUndo();
        committing = true;
        CancelJob.Visibility = Visibility.Collapsed;
        Say("正在验证并写入 Hosts…");
        try
        {
            bool written = await store.Update(changes, watching ? until.Ticks : long.MaxValue, restore, hash);
            if (restore == null && store.PendingTargets(changes) is { Count: > 0 } missing)
                throw new IOException("Hosts 核对失败：" + string.Join("、", missing.Keys));
            if (written)
                Log(restore == null ? "已写入并验证 Hosts" : "已恢复上次快照");
            return written ? pending.Keys.ToHashSet() : [];
        }
        finally
        {
            committing = false;
        }
    }

    void Run(IEnumerable<Site> source, bool apply, bool patrol = false, string? only = null)
    {
        var sites = source.Where(x => x.Enabled).ToList();
        if (sites.Count == 0)
        {
            Say("没有可检测的已启用域名");
            return;
        }

        Work(async ct =>
        {
            RefreshList();
            var options = Opt;
            string action = patrol ? "巡检" : apply ? "优选" : "测速";
            Say($"正在{action} {sites.Count} 个域名…");
            using var engine = new Selection(options, new DirectProbe(), _ => Interlocked.Increment(ref done));
            var tasks = sites.Select(site =>
            {
                var current = store.Owned.ContainsKey(site.Name) ? vm.Active(site.Name) : null;
                return Task.Run(() => engine.Run(only == null ? site : site with { Ips = [only] }, current, patrol, ct), ct);
            }).ToArray();
            var results = await Task.WhenAll(tasks);
            ct.ThrowIfCancellationRequested();
            Dictionary<string, string?> changes = apply ? Outcome.Targets(sites, results) : [];
            int failed = 0;
            for (int i = 0; i < sites.Count; i++)
            {
                var result = results[i];
                var name = sites[i].Name;
                var retained = vm.Scores.GetValueOrDefault(name) ?? [];
                vm.Scores[name] = only != null || result.Healthy ? [..result.Scores, ..retained.Where(x => result.Scores.All(y => x.IP != y.IP))] : result.Scores;
                string text = string.Join("；", result.Scores.Select(x => $"{x.IP} {x.Delay} {x.Success}/{x.Total} {x.Error}"));
                if (result.Winner == null)
                {
                    failed++;
                    if (only == null)
                        vm.Faults[name] = "无符合条件的候选，保留原映射。" + text;
                    Log((only == null ? "无可用候选，未修改。" : "单项检测失败。") + text, name, "错误");
                    continue;
                }

                if (only == null)
                    vm.Faults.Remove(name);
                Log($"{action} · {text}", name, "检测");
            }

            disk.Save("state.json", vm.Scores);
            if (changes.Count > 0)
                RefreshList();
            var before = changes.ToDictionary(x => x.Key, x => vm.Active(x.Key));
            HashSet<string> updated;
            try
            {
                updated = await Write(changes, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException($"Hosts 应用未确认（{string.Join("、", changes.Keys)}）：{ex.Message}", ex);
            }
            foreach (var(name, ip)in changes)
                if (!updated.Contains(name))
                    Log($"已核对 Hosts，{ip} 已是最优，无需改写", name);
                else if (before[name] == ip)
                    Log($"已接管并核对 Hosts · {ip}", name);
                else
                {
                    if (patrol && watching)
                        switches++;
                    Log($"{action}切换  {before[name] ?? "—"} → {ip}", name, "切换");
                }

            foreach (var site in sites)
            {
                string? active = changes.GetValueOrDefault(site.Name) ?? vm.Active(site.Name);
                if (only != null && only != active)
                    continue;
                if (vm.Scores[site.Name].FirstOrDefault(x => x.IP == active)?.Median is not double delay)
                    continue;
                var trend = vm.Trend.GetValueOrDefault(site.Name) ?? [];
                trend.Add(delay);
                vm.Trend[site.Name] = trend.TakeLast(14).ToList();
            }

            disk.Save("trend.json", vm.Trend);
            if (patrol && watching)
            {
                patrols++;
                next = DateTime.UtcNow.AddMinutes(Opt.Interval);
            }

            string summary = $"{action}完成 · {sites.Count} 个域名，{failed} 个异常 · {done} 次检测";
            if (apply && !patrol)
            {
                summary = sites.Count == 1 && changes.Count == 1
                    ? $"{sites[0].Name} · {changes[sites[0].Name]} · " + (updated.Count == 0 ? "已是最优，Hosts 无需改写" : "已写入并核对 Hosts")
                    : $"优选 {sites.Count} 项 · Hosts 已更新 {updated.Count}，已是最优 {changes.Count - updated.Count}，无可用候选 {failed}";
            }
            Log(summary);
            Say(summary);
        });
    }

    void Manual(Site site, string ip) => Work(async ct =>
    {
        if (!site.Enabled)
            throw new InvalidOperationException("请先启用域名");
        RefreshList();
        string old = vm.Active(site.Name) ?? "—";
        await Write(new() { { site.Name, ip } }, ct);
        vm.Faults.Remove(site.Name);
        Log($"指定应用  {old} → {ip}", site.Name, "切换");
        Say("已应用 " + ip);
    });
    void Start() => Work(async ct =>
    {
        if (Watched().Length == 0)
            throw new InvalidOperationException("请先添加参与托管的域名");
        await writer.Open();
        ct.ThrowIfCancellationRequested();
        watching = true;
        patrols = switches = 0;
        next = DateTime.UtcNow;
        until = Opt.Minutes == 0 ? DateTime.MaxValue : next.AddMinutes(Opt.Minutes);
        Log("自动托管已启动");
        Say("托管已启动");
        if (page == 2)
            Go(2);
    });
    void Stop()
    {
        if (!watching)
            return;
        watching = false;
        job?.Cancel();
        if (!committing)
            writer.Dispose();
        Log("已停止托管，保留当前 Hosts");
        Say("托管已停止");
        UpdateTray();
        if (page == 2)
            Go(2);
    }

    void Tick()
    {
        var now = DateTime.UtcNow;
        if (undoProfile != null && now > undoUntil)
            ForgetUndo();
        if (watching && (now >= until || !writer.Connected))
            Stop();
        if (watching && lastTick != default && (now - lastTick).TotalSeconds > 15)
            next = now;
        lastTick = now;
        if (watching && !busy && now >= next)
        {
            next = now.AddMinutes(Opt.Interval);
            Run(Watched(), true, true);
        }

        if (busy && !committing && done > 0)
            Say($"检测中 · 已完成 {done} 次请求 · 并发上限 {Opt.Parallel}");
        string remaining = until == DateTime.MaxValue ? "持续运行" : (until - now).ToString(@"d\.hh\:mm\:ss");
        Session.Text = watching ? "● 托管  " + remaining : "●  未托管";
        Next.Text = watching ? $"下次巡检 {next.ToLocalTime():HH:mm:ss}" : vm.Rows.Any(x => x.Status == "未同步") ? "Hosts 未同步" : $"并发 {Opt.Parallel}  ·  {Opt.Rounds} 轮";
        if (monitorStatus != null)
            monitorStatus.Text = $"参与 {Watched().Length} / {Sites.Count()}      巡检 {patrols} 次      自动切换 {switches} 次      {Session.Text}";
    }
}
