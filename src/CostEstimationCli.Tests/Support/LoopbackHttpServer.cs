using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CostEstimationCli.Tests.Support;

/// <summary>A received request as it arrived on the wire.</summary>
public sealed record LoopbackRequest(string RequestLine, string Headers, string Body);

/// <summary>A canned response: status line, extra header lines and a body.</summary>
public sealed record LoopbackResponse(int Status, string Reason, string Body, params string[] ExtraHeaders)
{
    public static LoopbackResponse Json(string body) => new(200, "OK", body, "Content-Type: application/json");
}

/// <summary>
/// A minimal HTTP/1.1 server on 127.0.0.1 that records every request as raw text. It stands in for the API at the
/// real network boundary, so tests see exactly what the CLI's HttpClient puts on the wire (URL, headers and body).
/// </summary>
public sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<LoopbackRequest, LoopbackResponse> _respond;
    private readonly Task _loop;
    private readonly List<LoopbackRequest> _requests = [];

    public LoopbackHttpServer(Func<LoopbackRequest, LoopbackResponse> respond)
    {
        _respond = respond;
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public string Origin => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public IReadOnlyList<LoopbackRequest> Requests
    {
        get { lock (_requests) return [.. _requests]; }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new MemoryStream();
                var chunk = new byte[8192];
                int headerEnd;
                while ((headerEnd = IndexOf(buffer.ToArray(), "\r\n\r\n"u8.ToArray())) < 0)
                {
                    var read = await stream.ReadAsync(chunk);
                    if (read == 0) break;
                    buffer.Write(chunk, 0, read);
                }
                var bytes = buffer.ToArray();
                if (headerEnd < 0) continue;
                var head = Encoding.ASCII.GetString(bytes, 0, headerEnd);
                var length = head.Split("\r\n").Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    .Select(line => int.Parse(line[15..].Trim())).FirstOrDefault();
                var body = new MemoryStream();
                body.Write(bytes, headerEnd + 4, bytes.Length - headerEnd - 4);
                while (body.Length < length)
                {
                    var read = await stream.ReadAsync(chunk);
                    if (read == 0) break;
                    body.Write(chunk, 0, read);
                }
                var lines = head.Split("\r\n", 2);
                var request = new LoopbackRequest(lines[0], lines.Length > 1 ? lines[1] : "", Encoding.UTF8.GetString(body.ToArray()));
                lock (_requests)
                    _requests.Add(request);

                var response = _respond(request);
                var extra = string.Concat(response.ExtraHeaders.Select(header => header + "\r\n"));
                var payload = Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 {response.Status} {response.Reason}\r\n{extra}Content-Length: {Encoding.UTF8.GetByteCount(response.Body)}\r\n"
                    + $"Connection: close\r\n\r\n{response.Body}");
                await stream.WriteAsync(payload);
            }
        }
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        return -1;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
    }
}
