using System.Globalization;
using System.Net;
using MimeKit;
using Tollgate.Core.Model;

namespace Tollgate.Gateway.Email;

/// <summary>
/// The three account emails, as plain text and simple HTML. Links carry the token in the fragment (after #), which browsers
/// never send to a server, so it cannot end up in access logs or in a Referer header.
/// </summary>
public static class EmailTemplates
{
    public static MimeMessage Invitation(EmailOptions o, User user, string? inviter, string token, string code, DateTimeOffset expires)
    {
        var link = $"{o.PublicUrl}/activate#token={token}";
        var who = string.IsNullOrWhiteSpace(inviter) ? "An administrator" : inviter;
        var text = $"""
            Hello {user.DisplayName},

            {who} invited you to the Tollgate console as {RoleName(user.Role)}.

            To accept, open this link and choose a password:
            {link}

            Or open {o.PublicUrl}/activate and enter this code with your email address: {code}

            The link and the code work once and expire on {When(expires)}.
            If you did not expect this invitation, ignore this email.
            """;
        var html = Html("You are invited to Tollgate",
            $"<p>Hello {E(user.DisplayName)},</p><p>{E(who)} invited you to the Tollgate console as <strong>{E(RoleName(user.Role))}</strong>.</p>",
            link, "Accept the invitation", code, $"{o.PublicUrl}/activate", expires,
            "If you did not expect this invitation, ignore this email.");
        return Build(o, user, "Your invitation to the Tollgate console", text, html);
    }

    public static MimeMessage PasswordReset(EmailOptions o, User user, string token, string code, DateTimeOffset expires)
    {
        var link = $"{o.PublicUrl}/reset-password#token={token}";
        var text = $"""
            Hello {user.DisplayName},

            Someone asked to reset the password of your Tollgate account. To choose a new password, open this link:
            {link}

            Or open {o.PublicUrl}/reset-password and enter this code with your email address: {code}

            The link and the code work once and expire on {When(expires)}.
            If you did not ask for this, ignore this email: your password stays as it is.
            """;
        var html = Html("Reset your Tollgate password",
            $"<p>Hello {E(user.DisplayName)},</p><p>Someone asked to reset the password of your Tollgate account.</p>",
            link, "Choose a new password", code, $"{o.PublicUrl}/reset-password", expires,
            "If you did not ask for this, ignore this email: your password stays as it is.");
        return Build(o, user, "Reset your Tollgate password", text, html);
    }

    public static MimeMessage PasswordChanged(EmailOptions o, User user, DateTimeOffset changedAt)
    {
        var text = $"""
            Hello {user.DisplayName},

            The password of your Tollgate account was changed on {When(changedAt)}, and every session was signed out.

            If you did not do this, ask a Tollgate administrator to disable your account now.
            """;
        var html = Html("Your Tollgate password was changed",
            $"<p>Hello {E(user.DisplayName)},</p><p>The password of your Tollgate account was changed on {E(When(changedAt))}, and every session was signed out.</p>",
            null, null, null, null, null, "If you did not do this, ask a Tollgate administrator to disable your account now.");
        return Build(o, user, "Your Tollgate password was changed", text, html);
    }

    private static MimeMessage Build(EmailOptions o, User user, string subject, string text, string html)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress(o.FromName, o.FromAddress));
        m.To.Add(new MailboxAddress(user.DisplayName, user.Email));
        m.Subject = subject;
        m.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(o.FromAddress[(o.FromAddress.IndexOf('@') + 1)..]);
        // transactional mail: ask auto-responders and vacation replies to stay quiet
        m.Headers.Add("Auto-Submitted", "auto-generated");
        m.Headers.Add("X-Auto-Response-Suppress", "All");
        m.Body = new BodyBuilder { TextBody = text, HtmlBody = html }.ToMessageBody();
        return m;
    }

    private static string Html(string title, string intro, string? link, string? action, string? code, string? codePage, DateTimeOffset? expires, string footer)
    {
        var button = link is null ? "" : $"""
            <p style="margin:24px 0"><a href="{E(link)}" style="background:#4f46e5;color:#fff;padding:10px 18px;border-radius:6px;text-decoration:none;font-weight:600">{E(action!)}</a></p>
            <p style="color:#475569;font-size:13px">Or open <a href="{E(codePage!)}">{E(codePage!)}</a> and enter this code with your email address:</p>
            <p style="font-size:24px;font-weight:700;letter-spacing:4px;font-family:Consolas,monospace">{E(code!)}</p>
            <p style="color:#475569;font-size:13px">The link and the code work once and expire on {E(When(expires!.Value))}.</p>
            """;
        return $"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>{E(title)}</title></head>
            <body style="font-family:Segoe UI,Arial,sans-serif;color:#0f172a;max-width:560px;margin:0 auto;padding:24px">
            <h1 style="font-size:20px">{E(title)}</h1>
            {intro}
            {button}
            <p style="color:#475569;font-size:13px">{E(footer)}</p>
            </body></html>
            """;
    }

    private static string RoleName(UserRole role) => role.ToString().ToLowerInvariant();
    private static string When(DateTimeOffset t) => t.UtcDateTime.ToString("d MMMM yyyy 'at' HH:mm 'UTC'", CultureInfo.InvariantCulture);
    private static string E(string s) => WebUtility.HtmlEncode(s);
}
