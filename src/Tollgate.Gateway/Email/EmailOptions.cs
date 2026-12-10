using System.Net.Mail;

namespace Tollgate.Gateway.Email;

/// <summary>
/// How the gateway sends email (D-61). Every value comes from configuration: the SMTP password from .NET User Secrets in
/// development and from Azure Key Vault in production, never from a file in the repository.
/// </summary>
public sealed class EmailOptions
{
    public const string Section = "Email";

    /// <summary>
    /// Smtp: deliver through an SMTP relay (Gmail, Microsoft 365, SendGrid, Amazon SES and others). PickupDirectory: write each
    /// message as an .eml file to <see cref="PickupDirectory"/> (local development and the demonstration only).
    /// </summary>
    public EmailProvider Provider { get; set; } = EmailProvider.Smtp;
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "Tollgate";
    /// <summary>The console's public address; links in emails start with it. HTTPS in production.</summary>
    public string PublicUrl { get; set; } = "";
    public string? PickupDirectory { get; set; }
    public SmtpOptions Smtp { get; set; } = new();
    /// <summary>Delivery attempts before a message is given up (and the failure audited).</summary>
    public int MaxAttempts { get; set; } = 6;
    public int PollSeconds { get; set; } = 2;

    /// <summary>
    /// Gmail (smtp.gmail.com) sends only as the signed-in account: the sender defaults to the username, and the 16-character
    /// app password is accepted as Google shows it, in four groups separated by spaces.
    /// </summary>
    public EmailOptions Normalise()
    {
        if (Smtp.IsGmail)
        {
            if (string.IsNullOrWhiteSpace(FromAddress) && !string.IsNullOrWhiteSpace(Smtp.Username)) FromAddress = Smtp.Username.Trim();
            if (Smtp.Password is { } password) Smtp.Password = string.Concat(password.Where(c => !char.IsWhiteSpace(c)));
        }
        PublicUrl = PublicUrl.Trim().TrimEnd('/');
        return this;
    }

    /// <summary>Settings that would otherwise fail only at the first message. Empty when they are usable.</summary>
    public IEnumerable<string> Problems(bool production)
    {
        if (!Uri.TryCreate(PublicUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            yield return "Email:PublicUrl must be the console's address, such as https://tollgate.example.com.";
        else if (production && url.Scheme != "https")
            yield return "Email:PublicUrl must use https outside development and the demonstration.";
        if (!MailAddress.TryCreate(FromAddress, out _))
            yield return "Email:FromAddress must be an email address (with Gmail, the Gmail address of Email:Smtp:Username).";

        switch (Provider)
        {
            case EmailProvider.Smtp:
                if (string.IsNullOrWhiteSpace(Smtp.Host)) yield return "Email:Smtp:Host is required when Email:Provider is Smtp.";
                if (!string.IsNullOrWhiteSpace(Smtp.Username) && string.IsNullOrEmpty(Smtp.Password))
                    yield return "Email:Smtp:Password is not set. In development: dotnet user-secrets set Email:Smtp:Password \"<app password>\". In production it comes from Key Vault.";
                if (production && Smtp.Security == SmtpSecurity.None)
                    yield return "Email:Smtp:Security None sends passwords in clear text and is allowed only in development and the demonstration.";
                if (Smtp.IsGmail && string.IsNullOrWhiteSpace(Smtp.Username))
                    yield return "Gmail needs Email:Smtp:Username (the Gmail address) and an app password.";
                else if (Smtp.IsGmail && !string.Equals(FromAddress, Smtp.Username!.Trim(), StringComparison.OrdinalIgnoreCase))
                    yield return "With Gmail, Email:FromAddress must be the Gmail address of Email:Smtp:Username (Gmail replaces any other sender).";
                break;
            case EmailProvider.PickupDirectory:
                if (production) yield return "Email:Provider PickupDirectory is allowed only in development and the demonstration.";
                if (string.IsNullOrWhiteSpace(PickupDirectory)) yield return "Email:PickupDirectory is required when Email:Provider is PickupDirectory.";
                break;
        }
    }
}

public enum EmailProvider { Smtp, PickupDirectory }

public sealed class SmtpOptions
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string? Username { get; set; }
    /// <summary>A secret: User Secrets in development, Key Vault (gateway--Email--Smtp--Password) in production.</summary>
    public string? Password { get; set; }
    /// <summary>Auto: implicit TLS on port 465, otherwise STARTTLS, which is required. None only for a local test relay.</summary>
    public SmtpSecurity Security { get; set; } = SmtpSecurity.Auto;
    public int TimeoutSeconds { get; set; } = 30;

    public bool IsGmail => string.Equals(Host.Trim(), "smtp.gmail.com", StringComparison.OrdinalIgnoreCase);
}

public enum SmtpSecurity { Auto, StartTls, SslOnConnect, None }
