using System.IO.Pipes;
using System.Text;
using Surround.Desktop.Bridge;

namespace Surround.Engine.Tests;

public class RemoteControlTests
{
    private static string Name() => "surround-test-" + Guid.NewGuid().ToString("N");

    private static async Task<string?> Ask(string pipe, string line)
    {
        using var c = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await c.ConnectAsync(5000);
        await c.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        using var r = new StreamReader(c, Encoding.UTF8);
        return await r.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task EveryRequestStepsOnceAndGetsTheName()
    {
        int n = 0;
        var pipe = Name();
        using var remote = new RemoteControl(() => Task.FromResult<string?>($"Gece ışığı {++n}"), pipe);
        Assert.Equal("ok Gece ışığı 1", await Ask(pipe, RemoteControl.NextScenario));
        Assert.Equal("ok Gece ışığı 2", await Ask(pipe, RemoteControl.NextScenario));
    }

    [Fact]
    public async Task ErrorsAreAnsweredAndTheServerGoesOn()
    {
        int n = 0;
        var pipe = Name();
        using var remote = new RemoteControl(() => n++ == 0 ? throw new InvalidOperationException("olmadı\r\niki") : Task.FromResult<string?>(null), pipe);
        Assert.Equal("error bilinmeyen komut", await Ask(pipe, "quit"));
        Assert.Equal("error olmadı iki", await Ask(pipe, RemoteControl.NextScenario));
        Assert.Equal("error senaryo yok", await Ask(pipe, RemoteControl.NextScenario));
    }

    [Fact]
    public async Task AClientThatLeavesOrStaysSilentDoesNotBlockTheNext()
    {
        var pipe = Name();
        using var remote = new RemoteControl(() => Task.FromResult<string?>("A"), pipe);
        using (var gone = new NamedPipeClientStream(".", pipe, PipeDirection.InOut)) await gone.ConnectAsync(5000);
        using var silent = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
        await silent.ConnectAsync(5000);
        Assert.Equal("ok A", await Ask(pipe, RemoteControl.NextScenario));
    }
}
