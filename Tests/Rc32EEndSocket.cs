using System.Net.WebSockets;
using System.Text.Json;

namespace ZZZScannerNext.RegressionTests;

// Local sink only. Reaching SendAsync models successful transport, not a browser acknowledgement.
internal sealed class EndSocket : System.Net.WebSockets.WebSocket
{
    private WebSocketState state = WebSocketState.Open;
    private readonly List<JsonElement> received = [];
    public override WebSocketState State => state;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override void Abort() => state = WebSocketState.Aborted;
    public override void Dispose() => state = WebSocketState.Closed;
    public override Task CloseAsync(WebSocketCloseStatus status, string? text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        state = WebSocketState.Closed;
        return Task.CompletedTask;
    }
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        state = WebSocketState.CloseSent;
        return Task.CompletedTask;
    }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        => throw new NotSupportedException();
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool final, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!final || type != WebSocketMessageType.Text || state != WebSocketState.Open)
            throw new InvalidOperationException("Expected one complete text message on an open socket");
        received.Add(JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan()));
        return Task.CompletedTask;
    }

    public static string Command(JsonElement message) =>
        (message.TryGetProperty("Cmd", out var cmd) ? cmd : message.GetProperty("cmd")).GetString()!;
    public static JsonElement Data(JsonElement message) =>
        message.TryGetProperty("Data", out var d) ? d : message.GetProperty("data");
    public IEnumerable<JsonElement> Items => received.Where(m => Command(m) == "scan_item").Select(Data);
    public bool TerminalIsLast => Command(received.Last()) is "scan_complete" or "scan_error";
    public IEnumerable<JsonElement> Terminals => received.Where(m => Command(m) is "scan_complete" or "scan_error");
}
