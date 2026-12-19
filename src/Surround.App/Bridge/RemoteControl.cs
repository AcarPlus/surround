using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Surround.Desktop.Bridge;

/// <summary>
/// Lets other programs of the same user (e.g. a gamepad remote) switch the scenario: a named pipe that takes one line
/// per connection and answers with one line. Only this command exists; nothing else of the app is reachable.
/// <code>next-scenario  →  ok Senaryo 2   |   error (reason)</code>
/// </summary>
public sealed class RemoteControl : IDisposable
{
    public const string PipeName = "Surround.Remote.5f0c8a1e";
    public const string NextScenario = "next-scenario";
    private const int MaxRequestBytes = 64;
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(2);

    private readonly string _pipeName;
    private readonly Func<Task<string?>> _nextScenario;
    private readonly CancellationTokenSource _cts = new();

    /// <param name="nextScenario">Applies the next scenario and returns its name; null when there is none.</param>
    public RemoteControl(Func<Task<string?>> nextScenario, string pipeName = PipeName)
    {
        _nextScenario = nextScenario;
        _pipeName = pipeName;
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            // One instance, reused: requests are answered one after the other, so quick presses step one by one.
            using var pipe = Create(_pipeName);
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(_cts.Token);
                    await ServeAsync(pipe);
                }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { /* silent client */ }
                catch (IOException) { /* the client left */ }
                if (pipe.IsConnected) pipe.Disconnect();
                else try { pipe.Disconnect(); } catch (InvalidOperationException) { }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            // E.g. another copy with its own data folder already listens: this one just has no remote control.
            AppLog.Warn("Uzaktan senaryo geçişi kapalı: " + ex.Message);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        string request;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            limit.CancelAfter(ClientTimeout);
            request = await ReadLineAsync(pipe, limit.Token);
        }
        string reply;
        if (request != NextScenario) reply = "error bilinmeyen komut";
        else
        {
            try { reply = await _nextScenario() is { } name ? "ok " + name : "error senaryo yok"; }
            catch (Exception ex) { reply = "error " + ex.Message; }
        }
        using var write = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        write.CancelAfter(ClientTimeout);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(reply.ReplaceLineEndings(" ") + "\n"), write.Token);
        // Disconnecting drops unread bytes: wait until the client has read the line and closed its end.
        await ReadLineAsync(pipe, write.Token);
    }

    private static async Task<string> ReadLineAsync(Stream s, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        int n = 0;
        while (n < buffer.Length)
        {
            int got = await s.ReadAsync(buffer.AsMemory(n), ct);
            if (got == 0) break;
            n += got;
            if (Array.IndexOf(buffer, (byte)'\n', 0, n) >= 0) break;
        }
        return Encoding.UTF8.GetString(buffer, 0, n).Trim();
    }

    /// <summary>
    /// Open to this user only, elevated or not (PipeOptions.CurrentUserOnly would refuse a client running as
    /// administrator), and never over the network.
    /// </summary>
    private static NamedPipeServerStream Create(string name)
    {
        using var me = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    public void Dispose() => _cts.Cancel();
}
