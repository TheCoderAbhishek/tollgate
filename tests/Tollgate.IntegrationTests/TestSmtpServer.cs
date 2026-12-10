using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Tollgate.IntegrationTests;

/// <summary>
/// A minimal SMTP server on a local port: enough of RFC 5321 for MailKit (EHLO, AUTH PLAIN, MAIL, RCPT, DATA, QUIT), so the
/// tests exercise the gateway's real SMTP sender. It can be told to refuse the next deliveries, to test retries.
/// </summary>
public sealed partial class TestSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public ConcurrentQueue<MimeMessage> Messages { get; } = new();
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    /// <summary>The next n messages get "451 try again later".</summary>
    public int FailNext;
    public string? LastAuth { get; private set; }

    public TestSmtpServer()
    {
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); } catch (OperationCanceledException) { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test.local ESMTP");
        while (await reader.ReadLineAsync() is { } line)
        {
            var verb = line.Split(' ')[0].ToUpperInvariant();
            switch (verb)
            {
                case "EHLO":
                    await writer.WriteLineAsync("250-test.local");
                    await writer.WriteLineAsync("250-AUTH PLAIN");
                    await writer.WriteLineAsync("250 8BITMIME");
                    break;
                case "AUTH":
                    LastAuth = Encoding.UTF8.GetString(Convert.FromBase64String(line.Split(' ')[2]));
                    await writer.WriteLineAsync("235 2.7.0 Authentication successful");
                    break;
                case "MAIL":
                case "RCPT":
                    await writer.WriteLineAsync("250 OK");
                    break;
                case "DATA":
                    await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                    var data = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } l && l != ".") data.Append(l.StartsWith("..", StringComparison.Ordinal) ? l[1..] : l).Append("\r\n");
                    if (Interlocked.Decrement(ref FailNext) >= 0)
                    {
                        await writer.WriteLineAsync("451 4.3.0 Try again later");
                        break;
                    }
                    Interlocked.Exchange(ref FailNext, 0);
                    Messages.Enqueue(MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(data.ToString()))));
                    await writer.WriteLineAsync("250 2.0.0 queued as test");
                    break;
                case "QUIT":
                    await writer.WriteLineAsync("221 Bye");
                    return;
                default:
                    await writer.WriteLineAsync("250 OK");
                    break;
            }
        }
    }

    /// <summary>The newest message to the address, waiting for it if needed.</summary>
    public async Task<MimeMessage> WaitForAsync(string to, string subjectContains, Func<Task>? poke = null, int timeoutMs = 10_000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            var found = Messages.Where(m => m.To.Mailboxes.Any(a => string.Equals(a.Address, to, StringComparison.OrdinalIgnoreCase))
                && (m.Subject ?? "").Contains(subjectContains, StringComparison.OrdinalIgnoreCase)).LastOrDefault();
            if (found is not null) return found;
            if (poke is not null) await poke();
            await Task.Delay(50);
        }
        throw new TimeoutException($"No email '{subjectContains}' to {to} within {timeoutMs} ms.");
    }

    public static string Token(MimeMessage m) => TokenRegex().Match(m.TextBody ?? "").Groups[1].Value;
    public static string Code(MimeMessage m) => CodeRegex().Match(m.TextBody ?? "").Groups[1].Value;

    [GeneratedRegex("#token=([A-Za-z0-9_-]+)")]
    private static partial Regex TokenRegex();
    [GeneratedRegex(@"code with your email address: (\d{6})")]
    private static partial Regex CodeRegex();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _loop; } catch (Exception) { /* stopping */ }
    }
}
