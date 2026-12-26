using System.Text.Json;

namespace Fix;
public record Profile(Settings Settings, List<Site> Sites)
{
    public void Validate()
    {
        Settings.Validate();
        foreach (var s in Sites)
            s.Validate();
        if (Sites.Select(x => x.Name).Distinct().Count() != Sites.Count)
            throw new FormatException("重复域名");
    }
}

public record Entry(DateTime Time, string Level, string Domain, string Message)
{
    public string Display => $"{Time:HH:mm:ss}    {Domain}   {Message}";
}

public class Disk(string root)
{
    public string PathOf(string file) => Path.Combine(root, file);
    public T Load<T>(string file, T fallback) => File.Exists(PathOf(file)) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(PathOf(file))) ?? throw new InvalidDataException(file) : fallback;
    public void Save<T>(string file, T value)
    {
        string path = PathOf(file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = File.Create(path + ".tmp"))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(true);
        }

        File.Move(path + ".tmp", path, true);
    }

    public void Append(Entry e)
    {
        var folder = Directory.CreateDirectory(PathOf("Logs"));
        File.AppendAllText(PathOf($"Logs/{e.Time:yyyyMMdd}.jsonl"), JsonSerializer.Serialize(e) + "\n");
        long size = 0;
        foreach (var f in folder.GetFiles("????????.jsonl").OrderByDescending(f => f.Name))
            if ((size += f.Length) > 20 * 1024 * 1024 || f.LastWriteTime < DateTime.Now.AddDays(-30))
                f.Delete();
    }

    public IEnumerable<Entry> Logs()
    {
        foreach (var f in Directory.CreateDirectory(PathOf("Logs")).GetFiles("????????.jsonl").OrderByDescending(f => f.Name))
            foreach (string line in File.ReadLines(f.FullName).Reverse())
            {
                Entry? e;
                try
                {
                    e = JsonSerializer.Deserialize<Entry>(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (e != null)
                    yield return e;
            }
    }
}

public interface IPrivilegedWriter
{
    Task Send(Request req);
}

public record Journal(string Old, string Next, Dictionary<string, Binding> Managed);
public sealed class MappingStore(Disk disk, string path, IPrivilegedWriter writer)
{
    const string Staging = "Temp/pending-image.json", State = "originals.json", Pending = "transaction.json", Backup = "Backups/latest.json";
    public Dictionary<string, Binding> Owned { get; private set; } = [];
    public Image? Last => disk.Load<Image?>(Backup, null);
    public byte[] Current => File.ReadAllBytes(path);

    public void Refresh()
    {
        Owned = disk.Load<Dictionary<string, Binding>>(State, []);
        if (disk.Load<Journal?>(Pending, null)is not { } j)
            return;
        var hash = Hosts.Hash(Current);
        if (hash == j.Next)
        {
            if (File.Exists(disk.PathOf(Staging)))
            {
                Directory.CreateDirectory(disk.PathOf("Backups"));
                File.Move(disk.PathOf(Staging), disk.PathOf(Backup), true);
            }

            disk.Save(State, j.Managed);
            Owned = j.Managed;
        }
        else if (hash != j.Old)
            throw new IOException("未完成的事务与 Hosts 不一致，请检查 transaction.json 和 Temp/pending-image.json");
        File.Delete(disk.PathOf(Staging));
        File.Delete(disk.PathOf(Pending));
    }

    Dictionary<string, string?> PendingTargets(Dictionary<string, string?> targets, byte[] bytes)
    {
        var actual = Hosts.Read(bytes);
        return targets.Where(x => x.Value == null
            ? Owned.ContainsKey(x.Key)
            : Owned.GetValueOrDefault(x.Key)?.IP != x.Value ||
              actual.GetValueOrDefault(x.Key) is not [var ip] || ip != x.Value).ToDictionary();
    }

    public Dictionary<string, string?> PendingTargets(Dictionary<string, string?> targets)
    {
        Refresh();
        return PendingTargets(targets, Current);
    }

    public async Task<bool> Update(Dictionary<string, string?> targets, long deadline = long.MaxValue, Image? restore = null, string? previewHash = null)
    {
        Refresh();
        var bytes = Current;
        var expected = Hosts.Hash(bytes);
        if (previewHash != null && expected != previewHash)
            throw new IOException("Hosts 已改变，请重新预览");
        var changes = PendingTargets(targets, bytes);
        if (changes.Count == 0 && restore == null)
            return false;
        var patch = new Patch(changes, restore?.Managed ?? Owned, restore?.Bytes);
        var image = Hosts.Merge(bytes, patch);
        if (image.Bytes.SequenceEqual(bytes))
        {
            disk.Save(State, image.Managed);
            Owned = image.Managed;
            return false;
        }

        if (DateTime.UtcNow.Ticks >= deadline)
            throw new OperationCanceledException();
        // Stage before committing; a denied write must not replace the last successful backup.
        disk.Save(Staging, new Image(bytes, Owned));
        disk.Save(Pending, new Journal(expected, Hosts.Hash(image.Bytes), image.Managed));
        try
        {
            await writer.Send(new(expected, patch, deadline));
        }
        catch (StaleFile)
        {
            // The helper rejected our expected hash before writing any byte.
            File.Delete(disk.PathOf(Staging));
            File.Delete(disk.PathOf(Pending));
            throw;
        }
        finally
        {
            Refresh();
        }

        if (!Current.SequenceEqual(image.Bytes))
            throw new IOException("写入未生效");
        return true;
    }
}
