using System.IO.Pipes;
using System.Text;
using System.Text.Json;

// Survey Corp Native Messaging Host for Chrome & Edge (Manifest V3, Bridge Protocol v2).
// Forwards transient active-tab context over a local per-user bidirectional named pipe
// to the running SurveyCorp desktop app and returns the desktop's REAL acceptance/rejection ack.
// Never persists or logs raw titles, URLs, or page content.

var pipeName = ResolvePipeName(args);

if (args.Any(a => string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase)))
{
    Console.Out.WriteLine("""{"name":"com.surveycorp.bridge","protocolVersion":2,"hostVersion":"0.3.0"}""");
    return 0;
}

if (args.Any(a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        using var checkPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        checkPipe.Connect(timeout: 250);
        Console.Out.WriteLine(JsonSerializer.Serialize(new { ok = true, protocolVersion = 2, pipeName, desktopReachable = true }));
        return 0;
    }
    catch
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(new { ok = false, protocolVersion = 2, pipeName, desktopReachable = false }));
        return 1;
    }
}

using var stdin = Console.OpenStandardInput();
using var stdout = Console.OpenStandardOutput();
var lenBuf = new byte[4];

while (true)
{
    var read = ReadExact(stdin, lenBuf, 0, 4);
    if (read < 4)
    {
        break;
    }

    var msgLen = BitConverter.ToInt32(lenBuf, 0);
    if (msgLen <= 0 || msgLen > 65536)
    {
        WriteMessage(stdout, """{"ok":false,"accepted":false,"stage":"host_validation","error":"invalid_length","protocolVersion":2}""");
        continue;
    }

    var payload = new byte[msgLen];
    if (ReadExact(stdin, payload, 0, msgLen) < msgLen)
    {
        break;
    }

    var eventId = ExtractEventId(payload);
    var ack = ForwardToDesktopApp(pipeName, payload, eventId);
    WriteMessage(stdout, ack);
}

return 0;

static string ResolvePipeName(string[] args)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], "--pipe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(args[i + 1]))
        {
            return args[i + 1].Trim();
        }
    }

    var envPipe = Environment.GetEnvironmentVariable("SURVEYCORP_PIPE_NAME");
    return string.IsNullOrWhiteSpace(envPipe) ? "SurveyCorp.BrowserBridge.v1" : envPipe.Trim();
}

static string? ExtractEventId(byte[] payload)
{
    try
    {
        using var doc = JsonDocument.Parse(payload);
        if (doc.RootElement.TryGetProperty("eventId", out var p) && p.ValueKind == JsonValueKind.String)
        {
            var s = p.GetString();
            return s is { Length: <= 64 } ? s : null;
        }
    }
    catch
    {
        // Invalid JSON will be rejected cleanly by desktop validation.
    }

    return null;
}

static string ForwardToDesktopApp(string pipeName, byte[] payload, string? eventId)
{
    try
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(timeout: 350);
        pipe.WriteAsync(BitConverter.GetBytes(payload.Length)).AsTask().GetAwaiter().GetResult();
        pipe.WriteAsync(payload).AsTask().GetAwaiter().GetResult();
        pipe.FlushAsync().GetAwaiter().GetResult();

        // Wait for correlated desktop acceptance/rejection ack (bounded read).
        var ackLenBuf = new byte[4];
        if (ReadExactWithTimeout(pipe, ackLenBuf, 4, 750) < 4)
        {
            return BuildErrorAck(eventId, "desktop_ack_timeout", "pipe_write_only");
        }

        var ackLen = BitConverter.ToInt32(ackLenBuf, 0);
        if (ackLen <= 0 || ackLen > 8192)
        {
            return BuildErrorAck(eventId, "invalid_desktop_ack", "desktop_ack");
        }

        var ackBuf = new byte[ackLen];
        if (ReadExactWithTimeout(pipe, ackBuf, ackLen, 750) < ackLen)
        {
            return BuildErrorAck(eventId, "truncated_desktop_ack", "desktop_ack");
        }

        return Encoding.UTF8.GetString(ackBuf);
    }
    catch (TimeoutException)
    {
        return BuildErrorAck(eventId, "app_not_running", "host_connect");
    }
    catch (Exception ex)
    {
        return BuildErrorAck(eventId, $"bridge_unavailable_{ex.GetType().Name}", "host_connect");
    }
}

static string BuildErrorAck(string? eventId, string error, string stage)
{
    return JsonSerializer.Serialize(new
    {
        ok = false,
        accepted = false,
        eventId,
        stage,
        reason = error,
        error,
        protocolVersion = 2
    });
}

static int ReadExactWithTimeout(PipeStream stream, byte[] buffer, int count, int timeoutMs)
{
    using var cts = new CancellationTokenSource(timeoutMs);
    var total = 0;
    try
    {
        while (total < count)
        {
            var n = stream.ReadAsync(buffer.AsMemory(total, count - total), cts.Token).AsTask().GetAwaiter().GetResult();
            if (n <= 0) break;
            total += n;
        }
    }
    catch (OperationCanceledException)
    {
        return total;
    }

    return total;
}

static int ReadExact(Stream stream, byte[] buffer, int offset, int count)
{
    var total = 0;
    while (total < count)
    {
        var n = stream.Read(buffer, offset + total, count - total);
        if (n <= 0)
        {
            break;
        }

        total += n;
    }

    return total;
}

static void WriteMessage(Stream stdout, string json)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    var len = BitConverter.GetBytes(bytes.Length);
    stdout.Write(len, 0, 4);
    stdout.Write(bytes, 0, bytes.Length);
    stdout.Flush();
}
