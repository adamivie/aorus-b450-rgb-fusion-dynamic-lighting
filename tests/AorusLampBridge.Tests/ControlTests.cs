using System.IO.Pipes;
using AorusLampBridge.Core;
using Xunit;

namespace AorusLampBridge.Tests;

public class ControlTests
{
    private sealed class FakeBridge : IBridgeController
    {
        public bool Paused;
        public string Release = "hold";
        public BridgeStatus GetStatus() => new(Paused ? BridgeState.PausedByUser : BridgeState.WindowsInControl, "detail", "1.0", "F68c",
            "0x00020001", Release, [new LampStatus("D_LED1", 7, "FF0000")], 12, 0, DateTimeOffset.UnixEpoch);
        public void Pause() => Paused = true;
        public void Resume() => Paused = false;
        public void SetReleaseBehavior(string value) { BridgeConfig.ParseRelease(value); Release = value; }
    }

    [Fact]
    public void HandlesCommands()
    {
        var b = new FakeBridge();
        var r = ControlProtocol.Handle(b, """{"command":"pause"}""");
        Assert.True(r.Ok);
        Assert.Equal(BridgeState.PausedByUser, r.Status!.State);
        Assert.True(ControlProtocol.Handle(b, """{"command":"resume"}""").Ok);
        Assert.False(b.Paused);
        Assert.True(ControlProtocol.Handle(b, """{"command":"set-release","value":"off"}""").Ok);
        Assert.Equal("off", b.Release);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"command":"scan-bus"}""")]
    [InlineData("""{"command":"set-release"}""")]
    [InlineData("""{"command":"set-release","value":"purple"}""")]
    [InlineData("null")]
    public void RefusesBadRequests(string line)
    {
        var r = ControlProtocol.Handle(new FakeBridge(), line);
        Assert.False(r.Ok);
        Assert.False(string.IsNullOrEmpty(r.Error));
        Assert.Null(r.Status);
    }

    [Fact]
    public void ReleaseValues()
    {
        Assert.Null(BridgeConfig.ParseRelease("hold"));
        Assert.Equal(Rgb.Black, BridgeConfig.ParseRelease("OFF"));
        Assert.Equal(new Rgb(0x12, 0x34, 0x56), BridgeConfig.ParseRelease("123456"));
        Assert.Throws<FormatException>(() => BridgeConfig.ParseRelease("blue"));
    }

    [Fact]
    public async Task RoundTripsOverARealNamedPipe()
    {
        var bridge = new FakeBridge();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task server = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                await using var pipe = new NamedPipeServerStream(ControlProtocol.PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(cts.Token);
                await ControlProtocol.ServeConnectionAsync(pipe, bridge, cts.Token);
            }
        });
        var paused = await ControlProtocol.SendAsync(new ControlRequest { Command = "pause" }, TimeSpan.FromSeconds(10));
        Assert.True(paused.Ok);
        Assert.Equal(BridgeState.PausedByUser, paused.Status!.State);
        Assert.Equal("FF0000", paused.Status.Lamps.Single().Color);
        var bad = await ControlProtocol.SendAsync(new ControlRequest { Command = "format-disk" }, TimeSpan.FromSeconds(10));
        Assert.False(bad.Ok);
        await server;
    }
}
