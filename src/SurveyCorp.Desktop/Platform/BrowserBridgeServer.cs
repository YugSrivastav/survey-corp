using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SurveyCorp.Desktop.Platform;

public sealed record BrowserContextMessage(
    string Type,
    bool Approved,
    string? Host,
    string? Title,
    bool IsPlaying,
    bool IsPrivate,
    int ProtocolVersion = 1,
    string? Browser = null,
    string? EventId = null,
    string? SessionId = null,
    string? WindowId = null,
    string? TabId = null,
    long Seq = 0,
    long? CapturedAtMs = null,
    string? MediaState = null,
    string? MediaGen = null,
    bool IsPeriodicRefresh = false);

public sealed record BrowserBridgeAck(
    bool Ok,
    bool Accepted,
    string? EventId,
    string Stage,
    string Reason,
    int ProtocolVersion = 2);

/// <summary>
/// Bidirectional v2 named pipe server receiving transient context &amp; player events from
/// SurveyCorp.NativeHost. Returns real, content-free acceptance/rejection acks per message.
/// Supports v1 compatibility explicitly and rejects future incompatible protocol versions.
/// Never persists or logs raw titles or URLs.
/// </summary>
public sealed class BrowserBridgeServer : IDisposable
{
    public const string DefaultPipeName = "SurveyCorp.BrowserBridge.v1";
    public const int SupportedProtocolVersion = 2;
    public const int MaxMessageAgeSeconds = 300;

    private readonly string _pipeName;
    private readonly Func<BrowserContextMessage, BrowserBridgeAck>? _handler;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _disposed;

    public string PipeName => _pipeName;
    public event Action<BrowserContextMessage>? MessageReceived;
    public event Action<string?>? ContextCleared;
    public event Action<string, bool>? BridgeDiagnostic; // (reasonCode, isError)

    public BrowserBridgeServer(string? pipeName = null, Func<BrowserContextMessage, BrowserBridgeAck>? handler = null)
    {
        var envPipe = Environment.GetEnvironmentVariable("SURVEYCORP_PIPE_NAME");
        _pipeName = !string.IsNullOrWhiteSpace(pipeName)
            ? pipeName.Trim()
            : (!string.IsNullOrWhiteSpace(envPipe) ? envPipe.Trim() : DefaultPipeName);
        _handler = handler;
    }

    public void Start()
    {
        if (_listenTask is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        if (_cts is null)
        {
            return;
        }

        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        _cts = null;
        _listenTask = null;
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var ack = await HandleConnectionAsync(server, ct).ConfigureAwait(false);
                await WriteAckAsync(server, ack, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                BridgeDiagnostic?.Invoke("pipe_error", true);
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task<BrowserBridgeAck> HandleConnectionAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        var n = await ReadExactAsync(server, lenBuf, 4, ct).ConfigureAwait(false);
        if (n < 4)
        {
            BridgeDiagnostic?.Invoke("truncated_header", true);
            return new BrowserBridgeAck(false, false, null, "desktop_validation", "truncated_header");
        }

        var len = BitConverter.ToInt32(lenBuf, 0);
        if (len <= 0 || len > 65536)
        {
            BridgeDiagnostic?.Invoke("invalid_length", true);
            return new BrowserBridgeAck(false, false, null, "desktop_validation", "invalid_length");
        }

        var payload = new byte[len];
        if (await ReadExactAsync(server, payload, len, ct).ConfigureAwait(false) < len)
        {
            BridgeDiagnostic?.Invoke("truncated_payload", true);
            return new BrowserBridgeAck(false, false, null, "desktop_validation", "truncated_payload");
        }

        var msg = ParseMessage(payload, out var parseError);
        if (msg is null)
        {
            BridgeDiagnostic?.Invoke(parseError ?? "invalid_json", true);
            return new BrowserBridgeAck(false, false, null, "desktop_validation", parseError ?? "invalid_json");
        }

        if (msg.ProtocolVersion > SupportedProtocolVersion)
        {
            BridgeDiagnostic?.Invoke("upgrade_required", true);
            return new BrowserBridgeAck(false, false, msg.EventId, "desktop_validation", "upgrade_required");
        }

        if (msg.CapturedAtMs.HasValue)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var ageSec = (nowMs - msg.CapturedAtMs.Value) / 1000.0;
            if (!double.IsFinite(ageSec) || ageSec > MaxMessageAgeSeconds || ageSec < -60)
            {
                BridgeDiagnostic?.Invoke("expired_capture_time", false);
                return new BrowserBridgeAck(false, false, msg.EventId, "desktop_validation", "expired_capture_time");
            }
        }

        if (_handler is not null)
        {
            return _handler(msg);
        }

        if (string.Equals(msg.Type, "clear", StringComparison.OrdinalIgnoreCase) || msg.IsPrivate || !msg.Approved)
        {
            ContextCleared?.Invoke(msg.Browser);
            return new BrowserBridgeAck(true, true, msg.EventId, "desktop_clear", "cleared");
        }

        MessageReceived?.Invoke(msg);
        return new BrowserBridgeAck(true, true, msg.EventId, "desktop_commit", "accepted");
    }

    public static BrowserContextMessage? ParseMessage(byte[] payload, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "not_object";
                return null;
            }

            var type = GetSafeString(root, "type", 24) ?? "clear";
            var approved = root.TryGetProperty("approved", out var aProp) && aProp.ValueKind == JsonValueKind.True;
            var host = GetSafeString(root, "host", 253);
            var title = GetSafeString(root, "title", 512);
            var isPlaying = root.TryGetProperty("isPlaying", out var pProp) && pProp.ValueKind == JsonValueKind.True;
            var isPrivate = root.TryGetProperty("isPrivate", out var prProp) && prProp.ValueKind == JsonValueKind.True;
            var proto = root.TryGetProperty("protocolVersion", out var vProp) && vProp.TryGetInt32(out var pv) ? pv : 1;
            var browser = GetSafeString(root, "browser", 24)?.ToLowerInvariant();
            var eventId = GetSafeString(root, "eventId", 64);
            var sessionId = GetSafeString(root, "sessionId", 64);
            var windowId = GetSafeString(root, "windowId", 64);
            var tabId = GetSafeString(root, "tabId", 64);
            var seq = root.TryGetProperty("seq", out var sProp) && sProp.TryGetInt64(out var sv) && sv >= 0 ? sv : 0;
            long? capturedAtMs = root.TryGetProperty("capturedAtMs", out var cProp) && cProp.TryGetInt64(out var cv) ? cv : null;
            var mediaState = GetSafeString(root, "mediaState", 24)?.ToLowerInvariant();
            var mediaGen = GetSafeString(root, "mediaGen", 64);
            var isRefresh = root.TryGetProperty("isPeriodicRefresh", out var rProp) && rProp.ValueKind == JsonValueKind.True;

            return new BrowserContextMessage(
                type, approved, host, title, isPlaying, isPrivate,
                proto, browser, eventId, sessionId, windowId, tabId, seq, capturedAtMs,
                mediaState, mediaGen, isRefresh);
        }
        catch
        {
            error = "invalid_json";
            return null;
        }
    }

    private static string? GetSafeString(JsonElement root, string name, int maxLen)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var val = prop.GetString();
        if (val is null) return null;
        return val.Length > maxLen ? val[..maxLen] : val;
    }

    private static async Task WriteAckAsync(PipeStream stream, BrowserBridgeAck ack, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                ok = ack.Ok,
                accepted = ack.Accepted,
                eventId = ack.EventId,
                stage = ack.Stage,
                reason = ack.Reason,
                protocolVersion = ack.ProtocolVersion
            });
            var bytes = Encoding.UTF8.GetBytes(json);
            await stream.WriteAsync(BitConverter.GetBytes(bytes.Length), ct).ConfigureAwait(false);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            if (stream is NamedPipeServerStream s && OperatingSystem.IsWindows())
            {
                s.WaitForPipeDrain();
            }
        }
        catch
        {
            // Client disconnected before reading ack.
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }

        return total;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
