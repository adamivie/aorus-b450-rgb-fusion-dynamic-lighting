using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AorusLampBridge.Core;

/// <summary>Bridge states shown by the tray and the `status` command.</summary>
public enum BridgeState
{
    Starting,
    /// <summary>Competing RGB software is running; the bridge has not opened the controller yet.</summary>
    WaitingForCompetitor,
    /// <summary>Running; Windows Dynamic Lighting is driving the lamps.</summary>
    WindowsInControl,
    /// <summary>Running; Windows has released control (Dynamic Lighting off or another app in control).</summary>
    Released,
    /// <summary>Running, but competing RGB software appeared: writes are suspended.</summary>
    PausedForCompetitor,
    /// <summary>Running, but the user paused it from the tray or CLI.</summary>
    PausedByUser,
    Stopping,
}

public sealed record LampStatus(string Name, int Division, string Color);

public sealed record BridgeStatus(
    BridgeState State,
    string Detail,
    string Version,
    string? Bios,
    string? Firmware,
    string ReleaseBehavior,
    IReadOnlyList<LampStatus> Lamps,
    long Writes,
    int ConsecutiveErrors,
    DateTimeOffset StartedAt);

/// <summary>What the control pipe may ask of the bridge. Nothing here reaches the SMBus directly.</summary>
public interface IBridgeController
{
    BridgeStatus GetStatus();
    void Pause();
    void Resume();
    /// <summary>"hold", "off" or RRGGBB. Validated and persisted by the implementation.</summary>
    void SetReleaseBehavior(string value);
}

public sealed class ControlRequest
{
    public string Command { get; set; } = "";
    public string? Value { get; set; }
}

public sealed class ControlResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public BridgeStatus? Status { get; set; }
}

/// <summary>
/// Line-delimited JSON over a local named pipe: one request line, one response line, then the connection closes.
/// Requests are bounded and strictly parsed; unknown commands are refused.
/// </summary>
public static class ControlProtocol
{
    public const string PipeName = "AorusLampBridge.Control";
    public const int MaxRequestBytes = 1024;
    public static readonly string[] Commands = ["status", "pause", "resume", "set-release"];

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static ControlResponse Handle(IBridgeController bridge, string requestLine)
    {
        ControlRequest? request;
        try { request = JsonSerializer.Deserialize<ControlRequest>(requestLine, Json); }
        catch (JsonException) { return Fail("Malformed request."); }
        if (request is null) return Fail("Empty request.");
        try
        {
            switch (request.Command)
            {
                case "status": break;
                case "pause": bridge.Pause(); break;
                case "resume": bridge.Resume(); break;
                case "set-release":
                    if (string.IsNullOrWhiteSpace(request.Value)) return Fail("set-release needs a value: hold, off or RRGGBB.");
                    bridge.SetReleaseBehavior(request.Value);
                    break;
                default:
                    return Fail($"Unknown command \"{request.Command}\".");
            }
            return new ControlResponse { Ok = true, Status = bridge.GetStatus() };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or InvalidDataException)
        {
            return Fail(ex.Message);
        }
    }

    private static ControlResponse Fail(string message) => new() { Ok = false, Error = message };

    /// <summary>Serves one connected client. Never throws for client mistakes.</summary>
    public static async Task ServeConnectionAsync(Stream pipe, IBridgeController bridge, CancellationToken ct)
    {
        string? line = await ReadLineAsync(pipe, MaxRequestBytes, ct).ConfigureAwait(false);
        ControlResponse response = line is null ? Fail("Request too long or empty.") : Handle(bridge, line);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, Json) + "\n");
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Sends one request to the bridge and returns its response.</summary>
    public static async Task<ControlResponse> SendAsync(ControlRequest request, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Json) + "\n");
        await pipe.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
        await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
        string? line = await ReadLineAsync(pipe, 64 * 1024, cts.Token).ConfigureAwait(false)
            ?? throw new IOException("The bridge closed the connection without a response.");
        return JsonSerializer.Deserialize<ControlResponse>(line, Json) ?? throw new IOException("Empty response from the bridge.");
    }

    private static async Task<string?> ReadLineAsync(Stream s, int max, CancellationToken ct)
    {
        var buffer = new List<byte>();
        byte[] one = new byte[1];
        while (buffer.Count <= max)
        {
            int n = await s.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) break;
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray());
            buffer.Add(one[0]);
        }
        return null;
    }

    public static string Describe(BridgeStatus s) => s.State switch
    {
        BridgeState.Starting => "Starting",
        BridgeState.WaitingForCompetitor => "Waiting: RGB Fusion (or similar) is running",
        BridgeState.WindowsInControl => "Running: Windows Dynamic Lighting in control",
        BridgeState.Released => "Running: Windows released control",
        BridgeState.PausedForCompetitor => "Paused: RGB Fusion (or similar) is running",
        BridgeState.PausedByUser => "Paused by you",
        BridgeState.Stopping => "Stopping",
        _ => s.State.ToString(),
    };
}
