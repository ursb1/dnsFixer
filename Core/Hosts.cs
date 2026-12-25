using System.Text;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace Fix;
public record Binding(string IP, List<string> Before);
public record Patch(Dictionary<string, string?> Targets, Dictionary<string, Binding> Managed, byte[]? Snapshot = null);
public record Image(byte[] Bytes, Dictionary<string, Binding> Managed);
public record Request(string Expected, Patch Patch, long Deadline);
public sealed class StaleFile() : IOException("Hosts 已在外部变动，请刷新后重试")
{
}

public static class Hosts
{
    public static string SystemFile => Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");

    public static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
    const string Begin = "# >>> DNSFixer Managed >>>", End = "# <<< DNSFixer Managed <<<";
    static (Encoding Codec, int Skip) Codec(byte[] b)
    {
        foreach (var e in new Encoding[]
        {
            Encoding.UTF8,
            Encoding.Unicode,
            Encoding.BigEndianUnicode
        }

        )
            if (b.AsSpan().StartsWith(e.GetPreamble()))
                return (e, e.GetPreamble().Length);
        try
        {
            new UTF8Encoding(false, true).GetCharCount(b);
            return (Encoding.UTF8, 0);
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1, 0);
        }
    }

    public static string Text(byte[] b)
    {
        var(e, n) = Codec(b);
        return e.GetString(b, n, b.Length - n);
    }

    static string? Name(string s)
    {
        try
        {
            return !s.Contains('/') ? Parse.Host(s) : null;
        }
        catch
        {
            return null;
        }
    }

    static string? Address(string s)
    {
        try
        {
            return Parse.IP(s);
        }
        catch
        {
            return null;
        }
    }

    static List<Match> Parts(string row) => Regex.Matches(row.Split('#')[0], @"\S+").Cast<Match>().ToList();
    public static Dictionary<string, List<string>> Read(byte[] bytes)
    {
        var result = new Dictionary<string, List<string>>();
        foreach (var line in Regex.Split(Text(bytes), "\r\n|\n|\r"))
        {
            var p = Parts(line);
            if (p.Count < 2 || Address(p[0].Value)is not string ip)
                continue;
            foreach (var m in p.Skip(1))
                if (Name(m.Value)is string host)
                {
                    if (!result.ContainsKey(host))
                        result[host] = [];
                    result[host].Add(ip);
                }
        }

        return result;
    }

    // Retain non-target rows byte-for-byte, including mixed line endings and legacy comments.
    public static Image Merge(byte[] bytes, Patch patch)
    {
        if (patch.Snapshot != null)
            return new(patch.Snapshot, patch.Managed);
        var managed = new Dictionary<string, Binding>(patch.Managed);
        foreach (var(name, value)in patch.Targets)
        {
            if (Parse.Host(name) != name || (value != null && Parse.IP(value) != value))
                throw new InvalidDataException("映射无效");
        }

        var text = Text(bytes);
        var(enc, skip) = Codec(bytes);
        if (!enc.GetBytes(text).AsSpan().SequenceEqual(bytes.AsSpan(skip)))
            throw new InvalidDataException("无法无损处理该编码");
        string nl = Regex.Match(text, "\r\n|\r|\n").Value;
        if (nl == "")
            nl = "\r\n";
        var outside = new StringBuilder();
        var block = new StringBuilder();
        bool inside = false, seen = false;
        var before = patch.Targets.Keys.ToDictionary(k => k, _ => new List<string>());
        foreach (Match row in Regex.Matches(text, @"[^\r\n]*(?:\r\n|\n|\r|$)"))
        {
            if (row.Length == 0)
                continue;
            string line = row.Value;
            if (line.Trim() == Begin)
            {
                if (seen)
                    throw new InvalidDataException("管理区块重复");
                inside = seen = true;
                continue;
            }

            if (line.Trim() == End)
            {
                if (!inside)
                    throw new InvalidDataException("管理区块不完整");
                inside = false;
                continue;
            }

            var p = Parts(line);
            if (p.Count > 1 && Address(p[0].Value)is string ip)
            {
                int removed = 0;
                foreach (var m in p.Skip(1).Reverse())
                    if (Name(m.Value)is string name && before.TryGetValue(name, out var old))
                    {
                        if (!inside)
                            old.Add(ip);
                        line = line.Remove(m.Index, m.Length);
                        removed++;
                    }

                if (removed == p.Count - 1)
                {
                    int comment = line.IndexOf('#');
                    if (comment < 0)
                        continue;
                    line = line[comment..];
                }
            }

            (inside ? block : outside).Append(line);
        }

        if (inside)
            throw new InvalidDataException("管理区块缺少结束标记");
        void Add(StringBuilder dest, string ip, string name)
        {
            if (Parse.IP(ip) != ip)
                throw new InvalidDataException();
            if (dest.Length > 0 && dest[^1] is not ('\n' or '\r'))
                dest.Append(nl);
            dest.Append(ip).Append("    ").Append(name).Append(nl);
        }

        foreach (var(name, value)in patch.Targets)
        {
            if (value != null)
            {
                managed[name] = new(value, managed.GetValueOrDefault(name)?.Before ?? before[name]);
                Add(block, value, name);
            }
            else if (managed.Remove(name, out var old))
            {
                foreach (var ip in old.Before)
                    Add(outside, ip, name);
            }
            else
                throw new InvalidDataException("缺少原映射");
        }

        if (block.Length > 0)
        {
            if (outside.Length > 0 && outside[^1] is not ('\n' or '\r'))
                outside.Append(nl);
            outside.Append(Begin).Append(nl).Append(block).Append(End).Append(nl);
        }

        return new([..bytes.Take(skip), ..enc.GetBytes(outside.ToString())], managed);
    }

    public static void Commit(string path, Request req)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        byte[] original = new byte[checked((int)f.Length)];
        f.ReadExactly(original);
        if (Hash(original) != req.Expected)
            throw new StaleFile();
        var next = Merge(original, req.Patch).Bytes;
        if (original.SequenceEqual(next))
            return;
        void Write(byte[] data)
        {
            f.Position = 0;
            f.Write(data);
            f.SetLength(data.Length);
            f.Flush(true);
            f.Position = 0;
            byte[] check = new byte[data.Length];
            f.ReadExactly(check);
            if (!check.SequenceEqual(data))
                throw new IOException("回读校验失败");
        }

        if (DateTime.UtcNow.Ticks >= req.Deadline)
            throw new OperationCanceledException("授权或托管已过期");
        try
        {
            Write(next);
        }
        catch
        {
            Write(original);
            throw;
        }
    }
}
