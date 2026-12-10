using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Tollgate.Gateway.Email;

/// <summary>The outcome of one delivery attempt. A permanent failure (the relay refuses the recipient) is not retried.</summary>
public sealed record DeliveryResult(bool Ok, bool Permanent = false, string? Error = null, string? MessageId = null)
{
    public static DeliveryResult Delivered(string? id) => new(true, MessageId: id);
    public static DeliveryResult Retry(string error) => new(false, false, error);
    public static DeliveryResult Reject(string error) => new(false, true, error);
}

public interface IEmailSender
{
    Task<DeliveryResult> SendAsync(MimeMessage message, CancellationToken ct);
}

/// <summary>SMTP submission with TLS (STARTTLS required unless the port is 465), authentication when configured, and a timeout.</summary>
public sealed class SmtpEmailSender(EmailOptions options) : IEmailSender
{
    public async Task<DeliveryResult> SendAsync(MimeMessage message, CancellationToken ct)
    {
        var smtp = options.Smtp;
        using var client = new SmtpClient { Timeout = smtp.TimeoutSeconds * 1000 };
        try
        {
            var security = smtp.Security switch
            {
                SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
                SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
                SmtpSecurity.None => SecureSocketOptions.None,
                _ => smtp.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            };
            await client.ConnectAsync(smtp.Host, smtp.Port, security, ct);
            if (!string.IsNullOrEmpty(smtp.Username)) await client.AuthenticateAsync(smtp.Username, smtp.Password ?? "", ct);
            var response = await client.SendAsync(message, ct);
            await client.DisconnectAsync(true, ct);
            if (response.RejectedRecipients.Count > 0) return DeliveryResult.Reject("The relay refused the recipient.");
            return DeliveryResult.Delivered(Trim(response.ResponseText) ?? message.MessageId);
        }
        catch (SmtpCommandException ex) when (ex.ErrorCode is SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.MessageNotAccepted && (int)ex.StatusCode >= 500)
        {
            return DeliveryResult.Reject($"SMTP {(int)ex.StatusCode}: {Trim(ex.Message)}");
        }
        catch (SmtpCommandException ex) { return DeliveryResult.Retry($"SMTP {(int)ex.StatusCode}: {Trim(ex.Message)}"); }
        // never the server's text here: some relays echo the credentials they refused
        catch (AuthenticationException) { return DeliveryResult.Retry("SMTP authentication failed. Check Email:Smtp:Username and the password secret."); }
        catch (SslHandshakeException) { return DeliveryResult.Retry("The TLS handshake with the SMTP server failed."); }
        catch (ProtocolException ex) { return DeliveryResult.Retry("SMTP protocol error: " + Trim(ex.Message)); }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or TimeoutException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return DeliveryResult.Retry($"Could not reach {smtp.Host}:{smtp.Port} ({ex.GetType().Name}).");
        }
    }

    private static string? Trim(string? s) => s is null ? null : s.Length > 200 ? s[..200] : s;
}

/// <summary>
/// Writes each message as an .eml file instead of sending it, the way IIS and Exchange pickup directories work. For local
/// development and the demonstration, where no real inbox should receive mail; refused in production at start-up.
/// </summary>
public sealed class PickupDirectoryEmailSender(EmailOptions options) : IEmailSender
{
    public async Task<DeliveryResult> SendAsync(MimeMessage message, CancellationToken ct)
    {
        var directory = options.PickupDirectory!;
        try
        {
            Directory.CreateDirectory(directory);
            var name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.eml";
            var temp = Path.Combine(directory, name + ".tmp");
            await message.WriteToAsync(temp, ct);
            File.Move(temp, Path.Combine(directory, name)); // readers never see a half-written file
            return DeliveryResult.Delivered(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DeliveryResult.Retry($"Could not write to the pickup directory ({ex.GetType().Name}).");
        }
    }
}
