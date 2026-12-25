using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Fix;
public static class Channel
{
    [DllImport("kernel32.dll")]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    public static void Check(NamedPipeServerStream pipe, int expected)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != expected)
            throw new IOException("授权进程不匹配");
    }
}

public sealed class Writer : IPrivilegedWriter, IDisposable
{
    NamedPipeServerStream? pipe;
    StreamReader? input;
    StreamWriter? output;
    public bool Connected => pipe?.IsConnected == true;

    public async Task Open()
    {
        if (Connected)
            return;
        Dispose();
        string name = $"DNSFixer-{Guid.NewGuid():N}";
        var server = pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DNSFixer.Helper.exe"), $"{Environment.ProcessId} {name}") { UseShellExecute = true, Verb = "runas" }) ?? throw new IOException("未获得授权");
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await server.WaitForConnectionAsync(timer.Token);
            Channel.Check(server, proc.Id);
            input = new(server);
            output = new(server)
            {
                AutoFlush = true
            };
            if (await input.ReadLineAsync(timer.Token) != "ready")
                throw new IOException("授权连接失败");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public async Task Send(Request req)
    {
        if (!Connected)
            throw new IOException("授权已断开");
        await output!.WriteLineAsync(JsonSerializer.Serialize(req));
        var message = await input!.ReadLineAsync() ?? throw new IOException("写入助手已退出");
        if (message == "stale")
            throw new StaleFile();
        if (message != "ok")
            throw new IOException(message);
    }

    public void Dispose()
    {
        pipe?.Dispose();
        pipe = null;
        input = null;
        output = null;
    }
}
