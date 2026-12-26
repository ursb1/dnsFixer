using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Diagnostics;

namespace Fix;
public static class Parse
{
    public static string Host(string raw)
    {
        string s = raw.Trim();
        if (s.Any(char.IsControl))
            throw new FormatException("域名无效");
        if (s.Contains("://"))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.UserInfo != "")
                throw new FormatException("网址无效");
            s = u.Host;
        }

        s = new IdnMapping
        {
            UseStd3AsciiRules = true
        }.GetAscii(s.TrimEnd('.')).ToLowerInvariant();
        if (s.Length > 253 || Uri.CheckHostName(s) != UriHostNameType.Dns || s.Split('.').Any(x => x.Length is 0 or > 63))
            throw new FormatException("域名无效");
        return s;
    }

    public static string IP(string text)
    {
        if (text.Contains('%') || text.Contains('[') || (!text.Contains(':') && !Regex.IsMatch(text, @"^(0|[1-9]\d{0,2})(\.(0|[1-9]\d{0,2})){3}$")) || !IPAddress.TryParse(text, out var ip))
            throw new FormatException("IP 无效");
        return ip.ToString();
    }

    public static (List<string> Items, string Report) Batch(string text, Func<string, string> parse, IEnumerable<string>? existing = null)
    {
        var seen = new HashSet<string>(existing ?? []);
        List<string> result = [];
        List<int> bad = [];
        int dup = 0, line = 0;
        foreach (var row in text.Split('\n'))
        {
            line++;
            foreach (var token in Regex.Split(row, @"[\s,，;；]+").Where(x => x != ""))
            {
                try
                {
                    var s = parse(token);
                    if (seen.Add(s))
                        result.Add(s);
                    else
                        dup++;
                }
                catch (Exception e)when (e is ArgumentException or FormatException)
                {
                    bad.Add(line);
                }
            }
        }

        return (result, $"有效 {result.Count} · 重复 {dup} · 无效 {bad.Count}" + (bad.Count > 0 ? "（行 " + string.Join(",", bad.Distinct().Take(20)) + "）" : ""));
    }

    public static int Number(string s, int low, int high) => int.TryParse(s, out int n) && n >= low && n <= high ? n : throw new FormatException($"请输入 {low}–{high} 的整数");
}

public record Settings(int Parallel = 8, int Rounds = 3, int Required = 2, int Timeout = 3, int Interval = 5, int Failures = 2, int Retry = 5, int Minutes = 0, string Theme = "系统")
{
    public void Validate()
    {
        if (Parallel is < 1 or > 64 || Rounds is < 1 or > 10 || Required < 1 || Required > Rounds || Timeout is < 1 or > 60 || Interval is < 1 or > 1440 || Failures is < 1 or > 5 || Retry is < 1 or > 120 || Minutes is < 0 or > 43200 || Theme is not ("系统" or "浅色" or "深色"))
            throw new FormatException("配置越界，请检查成功次数是否超过测试轮数");
    }
}

public record Site(string Name, List<string> Ips, string Note = "", bool Enabled = true, bool Watch = true, bool Tcp = false, int Port = 443, string Path = "/")
{
    public void Validate()
    {
        if (Parse.Host(Name) != Name || Ips.Distinct().Count() != Ips.Count || Ips.Any(ip => Parse.IP(ip) != ip) || Port is < 1 or > 65535 || !Path.StartsWith('/') || Path.Contains('#') || Path.Contains('\\') || Path.Any(char.IsControl))
            throw new FormatException("域名、IP、端口或请求路径无效");
    }
}

public record Sample(int? Ms, string Error = "");
public record Score(string IP, int Success, int Total, double? Median, string Error, DateTime Time)
{
    public double Rate => (double)Success / Total;
    public string Delay => Median is null ? "失败" : $"{Median:0.#} ms";
}

public interface IProbeService
{
    Task<Sample> Once(Site site, string ip, int seconds, CancellationToken token);
}

public sealed class DirectProbe : IProbeService
{
    // HTTP authorization and resource errors still prove end-to-end connectivity.
    public static bool Accept(int code) => code is < 500 or >= 600;

    public async Task<Sample> Once(Site site, string ip, int seconds, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        var endpoint = new IPEndPoint(IPAddress.Parse(ip), site.Port);
        var clock = Stopwatch.StartNew();
        try
        {
            using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            if (site.Tcp)
                await socket.ConnectAsync(endpoint, limit.Token).ConfigureAwait(false);
            else
            {
                using var handler = new SocketsHttpHandler
                {
                    UseProxy = false,
                    UseCookies = false,
                    AllowAutoRedirect = false,
                    MaxResponseDrainSize = 0,
                    ConnectCallback = async (_, ct) =>
                    {
                        await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                        return new NetworkStream(socket, false);
                    }
                };
                using var client = new HttpClient(handler);
                using var response = await client.GetAsync(new Uri($"https://{site.Name}:{site.Port}{site.Path}"), HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if (!Accept((int)response.StatusCode))
                    return new(null, $"HTTP {(int)response.StatusCode}");
            }

            return new((int)clock.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)when (!token.IsCancellationRequested)
        {
            return new(null, "超时");
        }
        catch (Exception e)when (e is HttpRequestException or SocketException or IOException)
        {
            token.ThrowIfCancellationRequested();
            return new(null, e.GetBaseException().Message);
        }
    }
}

public record Outcome(List<Score> Scores, string? Winner, bool Healthy = false)
{
    public static Dictionary<string, string?> Targets(IReadOnlyList<Site> sites, IReadOnlyList<Outcome> results)
    {
        if (sites.Count != results.Count)
            throw new ArgumentException("检测结果数量与所选域名不符");
        Dictionary<string, string?> targets = [];
        for (int i = 0; i < sites.Count; i++)
            if (results[i] is { Healthy: false, Winner: { } ip })
                targets.Add(sites[i].Name, ip);
        return targets;
    }
}
public interface ISelectionService
{
    Task<Outcome> Run(Site site, string? current, bool patrol, CancellationToken token);
}

public sealed class Selection(Settings opt, IProbeService probe, Action<string>? progress = null) : ISelectionService, IDisposable
{
    readonly SemaphoreSlim slots = new(opt.Parallel);
    public void Dispose() => slots.Dispose();
    async Task<Score> Measure(Site site, string ip, int rounds, CancellationToken token)
    {
        List<int> times = [];
        string error = "";
        for (int i = 0; i < rounds; i++)
        {
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var s = await probe.Once(site, ip, opt.Timeout, token).ConfigureAwait(false);
                if (s.Ms is int ms)
                    times.Add(ms);
                else
                    error = s.Error;
                progress?.Invoke(site.Name);
            }
            finally
            {
                slots.Release();
            }
        }

        times.Sort();
        int n = times.Count;
        return new(ip, n, rounds, n == 0 ? null : (times[n / 2] + times[(n - 1) / 2]) / 2d, error, DateTime.Now);
    }

    public async Task<Outcome> Run(Site site, string? current, bool patrol, CancellationToken token)
    {
        if (patrol && current != null)
        {
            for (int i = 0; i < opt.Failures; i++)
            {
                if (i != 0)
                    await Task.Delay(TimeSpan.FromSeconds(opt.Retry), token).ConfigureAwait(false);
                var check = await Measure(site, current, 1, token).ConfigureAwait(false);
                if (check.Success == 1)
                    return new([check], current, true);
            }
        }

        var results = await Task.WhenAll(site.Ips.Select(ip => Measure(site, ip, opt.Rounds, token))).ConfigureAwait(false);
        var ranked = results.OrderByDescending(s => s.Success).ThenBy(s => s.Median ?? double.MaxValue).ThenByDescending(s => s.IP == current).ToList();
        return new(ranked, ranked.FirstOrDefault(s => s.Success >= opt.Required)?.IP);
    }
}
