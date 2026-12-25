using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Fix;

if (args.Length != 2 || !int.TryParse(args[0], out int parent) || !args[1].StartsWith("DNSFixer-") || !Guid.TryParseExact(args[1][9..], "N", out _))
    return;
try
{
    using var process = Process.GetProcessById(parent);
    if (process.SessionId != Process.GetCurrentProcess().SessionId || !string.Equals(process.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory, "DNSFixer.exe"), StringComparison.OrdinalIgnoreCase))
        return;
    using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    await pipe.ConnectAsync(10000);
    if (!Channel.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid != parent || process.HasExited)
        return;
    using var input = new StreamReader(pipe);
    using var output = new StreamWriter(pipe)
    {
        AutoFlush = true
    };
    await output.WriteLineAsync("ready");
    while (await input.ReadLineAsync()is string line && !process.HasExited)
    {
        try
        {
            var req = JsonSerializer.Deserialize<Request>(line) ?? throw new InvalidDataException();
            if ((File.GetAttributes(Hosts.SystemFile) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不支持链接文件");
            Hosts.Commit(Hosts.SystemFile, req);
        }
        catch (StaleFile)
        {
            await output.WriteLineAsync("stale");
            continue;
        }
        catch (Exception e)
        {
            await output.WriteLineAsync(e.Message.ReplaceLineEndings(" "));
            continue;
        }

        await output.WriteLineAsync("ok");
    }
}
catch
{
    return;
}
