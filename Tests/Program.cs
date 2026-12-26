using System.Net;
using System.Net.Sockets;
using System.Text;
using Fix;

void Check(bool ok, string name)
{
    if (!ok)
        throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

var batch = Parse.Batch(" 192.0.2.1,192.0.2.1\r\n2001:0db8::1\t42\n::1 010.0.0.1", Parse.IP);
Check(batch.Items.SequenceEqual(["192.0.2.1", "2001:db8::1", "::1"]) && batch.Report.Contains("无效 2"), "IP normalization and invalid lines");
Check(Parse.Host("https://EXAMPLE.org/path") == "example.org" && Parse.Host("例子.测试").StartsWith("xn--"), "URL and IDN");
var site = new Site("a.example", ["192.0.2.1", "192.0.2.2", "192.0.2.3"]);
Check(Enumerable.Range(100, 400).All(DirectProbe.Accept) &&
      !Enumerable.Range(500, 100).Any(DirectProbe.Accept) && DirectProbe.Accept(600),
      "only 5xx responses fail connectivity");
var legacy = System.Text.Json.JsonSerializer.Deserialize<Site>(
    """{"Name":"a.example","Ips":["192.0.2.1"],"Codes":"200-399"}""")!;
legacy.Validate();
Check(legacy.Name == site.Name && !System.Text.Json.JsonSerializer.Serialize(legacy).Contains("Codes"),
      "legacy status filter is ignored");
var fake = new Fake();
var opt = new Settings(Parallel: 3, Retry: 1);
using (var engine = new Selection(opt, fake))
{
    var result = await engine.Run(site, null, false, default);
    Check(result.Winner == site.Ips[1] && result.Scores[0].Median == 42, "rank by stability then median");
    fake.Calls = 0;
    var healthy = await engine.Run(site, site.Ips[2], true, default);
    Check(healthy.Healthy && fake.Calls == 1, "healthy patrol checks current only");
    fake.Calls = 0;
    fake.FailFirst = 1;
    Check((await engine.Run(site, site.Ips[2], true, default)).Healthy && fake.Calls == 2, "transient outage");
    fake.Calls = 0;
    fake.FailFirst = 2;
    Check((await engine.Run(site, site.Ips[2], true, default)).Winner == site.Ips[1] && fake.Calls == 11, "failover after retry");
    fake.Calls = 0;
    fake.FailFirst = 100;
    Check((await engine.Run(site, site.Ips[1], true, default)).Winner == null && fake.Calls == 11, "no candidate, no extra attempts");
    fake.FailFirst = 0;
    fake.Calls = 0;
    await Task.WhenAll(Enumerable.Range(0, 100).Select(i => engine.Run(site with { Name = $"h{i}.example", Ips = Enumerable.Range(1, 10).Select(j => $"192.0.2.{j}").ToList() }, null, false, default)));
    Check(fake.Peak <= 3 && fake.Peak >= 2 && fake.Calls == 3000, "global concurrency across 100 domains / 1000 IPs");
    try
    {
        await engine.Run(site, null, false, new CancellationToken(true));
        throw new Exception("did not cancel");
    }
    catch (OperationCanceledException)
    {
        Check(true, "cancel");
    }
}

using (var listener = new TcpListener(IPAddress.Loopback, 0))
{
    listener.Start();
    var local = site with
    {
        Tcp = true,
        Port = ((IPEndPoint)listener.LocalEndpoint).Port
    };
    var sample = await new DirectProbe().Once(local, "127.0.0.1", 3, default);
    Check(sample.Ms != null, "direct loopback TCP " + sample.Error);
}

// Local TLS only. An untrusted certificate must fail even when the SNI matches.
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
{
    using var tlsListener = new TcpListener(IPAddress.Loopback, 0);
    tlsListener.Start();
    using var key = System.Security.Cryptography.ECDsa.Create();
    var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=a.example", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
    using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    string? sni = null;
    var peer = Task.Run(async () =>
    {
        using var socket = await tlsListener.AcceptTcpClientAsync(guard.Token);
        using var ssl = new System.Net.Security.SslStream(socket.GetStream());
        try
        {
            await ssl.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions { ServerCertificateSelectionCallback = (_, host) =>
            {
                sni = host;
                return certificate;
            } }, guard.Token);
        }
        catch (Exception e)when (e is IOException or System.Security.Authentication.AuthenticationException)
        {
        }
    });
    var tls = await new DirectProbe().Once(site with { Port = ((IPEndPoint)tlsListener.LocalEndpoint).Port }, "127.0.0.1", 8, guard.Token);
    await peer;
    Check(sni == site.Name && tls.Ms == null && tls.Error != "超时", "direct HTTPS preserves SNI and rejects untrusted certificate");
}

string root = Path.Combine(Environment.CurrentDirectory, ".ci", "test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var disk = new Disk(root);
var path = disk.PathOf("mock.hosts");
string initial = "# 中文\r\n127.0.0.1 localhost\r\n192.0.2.20 A.example other.example # keep\r\n::1 a.example\r\n";
var bytes = Encoding.UTF8.GetBytes(initial);
File.WriteAllBytes(path, bytes);
var writer = new LocalWriter(path);
var store = new MappingStore(disk, path, writer);
Dictionary<string, string?> Set(string? ip) => new()
{
    {
        site.Name,
        ip
    }
};
await store.Update(Set(site.Ips[0]));
var first = store.Current;
Check(Hosts.Read(first)[site.Name].SequenceEqual([site.Ips[0]]) && Hosts.Read(first)["other.example"][0] == "192.0.2.20" && Hosts.Text(first).Contains("# keep"), "only selected domain changed, aliases and comments retained");
Check(!await store.Update(Set(site.Ips[0])) && writer.Count == 1, "no-op skips write");
await store.Update(Set(site.Ips[1]));
Check(store.Last!.Bytes.SequenceEqual(first) && Directory.GetFiles(disk.PathOf("Backups")).Length == 1, "only one rolling backup");
var prev = store.Last;
var second = store.Current;
await store.Update([], restore: prev, previewHash: Hosts.Hash(second));
Check(store.Current.SequenceEqual(first) && store.Last!.Bytes.SequenceEqual(second), "snapshot restore swaps backup");
File.AppendAllText(path, "# external\r\n");
await store.Update(Set(null));
Check(Hosts.Read(store.Current)[site.Name].SequenceEqual(["192.0.2.20", "::1"]) && Hosts.Text(store.Current).Contains("# external"), "first mappings recovered, external changes retained");
var unchanged = store.Current;
try
{
    Hosts.Commit(path, new("outdated", new(Set(site.Ips[0]), []), long.MaxValue));
    throw new Exception("stale");
}
catch (IOException)
{
    Check(store.Current.SequenceEqual(unchanged), "reject stale write");
}

try
{
    await store.Update(Set(site.Ips[1]), 1);
    throw new Exception("expiration");
}
catch (OperationCanceledException)
{
    Check(store.Current.SequenceEqual(unchanged), "expiration");
}

var lastHash = Hosts.Hash(store.Last!.Bytes);
writer.Fail = true;
try
{
    await store.Update(Set(site.Ips[1]));
    throw new Exception("expected failure");
}
catch (UnauthorizedAccessException)
{
    Check(store.Owned.Count == 0 && store.Current.SequenceEqual(unchanged), "denied write");
}

Check(Hosts.Hash(store.Last!.Bytes) == lastHash, "permission failure preserves last backup");
writer.Fail = false;
writer.Compete = true;
try
{
    await store.Update(Set(site.Ips[2]));
    throw new Exception("expected stale write");
}
catch (StaleFile)
{
    Check(!File.Exists(disk.PathOf("transaction.json")) && Hosts.Text(store.Current).Contains("# concurrent"), "external change does not block future refresh");
}

writer.Compete = false;
using (var engine = new Selection(opt, new Fake()))
{
    Site[] picked = [site, new("b.example", ["192.0.2.3"]), new("empty.example", [])];
    var results = await Task.WhenAll(picked.Select(s => engine.Run(s, null, false, default)));
    var targets = Outcome.Targets(picked, results);
    int writes = writer.Count;
    File.AppendAllText(path, "192.0.2.3 b.example\r\n");
    Check(targets.Count == 2 && store.PendingTargets(targets).Count == 2,
        "take over matching but unmanaged IP; skip empty pool");
    await store.Update(targets);
    var actual = Hosts.Read(store.Current);
    Check(writer.Count == writes + 1 && actual["a.example"] is ["192.0.2.2"] &&
        actual["b.example"] is ["192.0.2.3"] && actual["other.example"] is ["192.0.2.20"],
        "apply only selected winners in one write");
    Check(store.PendingTargets(targets).Count == 0 && !await store.Update(targets) &&
        writer.Count == writes + 1, "already optimal batch skips authorization and write");
    File.AppendAllText(path, "192.0.2.9 b.example\r\n");
    Check(store.PendingTargets(targets).Keys.Single() == "b.example" &&
        await store.Update(targets) && store.PendingTargets(targets).Count == 0,
        "recheck actual Hosts and repair duplicate mapping");
}

var profile = new Profile(opt, [site]);
disk.Save("config.json", profile);
disk.Load("config.json", profile).Validate();
Check(!File.Exists(disk.PathOf("transaction.json")), "transaction settled");
sealed class LocalWriter(string path) : IPrivilegedWriter
{
    public int Count;
    public bool Fail, Compete;
    public Task Send(Request r)
    {
        Count++;
        if (Fail)
            throw new UnauthorizedAccessException();
        if (Compete)
            File.AppendAllText(path, "# concurrent");
        Hosts.Commit(path, r);
        return Task.CompletedTask;
    }
}

sealed class Fake : IProbeService
{
    public int Calls, Peak, FailFirst;
    int active, round;
    public async Task<Sample> Once(Site site, string ip, int seconds, CancellationToken ct)
    {
        int n = Interlocked.Increment(ref Calls);
        lock (this)
        {
            active++;
            Peak = Math.Max(Peak, active);
        }

        await Task.Yield();
        lock (this)
            active--;
        if (n <= FailFirst)
            return new(null, "offline");
        if (ip.EndsWith(".1"))
            return Interlocked.Increment(ref round) % 3 == 0 ? new(null, "timeout") : new(1);
        if (ip.EndsWith(".2"))
            return new(42);
        return new(90);
    }
}
