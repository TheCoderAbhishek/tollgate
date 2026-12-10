using Microsoft.EntityFrameworkCore;
using MimeKit;
using Tollgate.Core.Auth;
using Tollgate.Core.Model;
using Tollgate.Gateway.Admin;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Email;

/// <summary>
/// Sends the email outbox. Each message is claimed with FOR UPDATE SKIP LOCKED, so several gateways never send one twice.
/// For an invitation or a reset the link and code are made here, saved (as hashes) only once the relay accepted the message,
/// and dropped when it did not: a message that failed leaves no usable token behind. Failures are retried with backoff.
/// </summary>
public sealed class EmailDispatcher(IServiceScopeFactory scopes, EmailOptions options, IEmailSender sender, TimeProvider clock, ILogger<EmailDispatcher> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Max(1, options.PollSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await SendNextAsync(stoppingToken)) { }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The email outbox could not be processed; retrying");
            }
            try { await Task.Delay(delay, clock, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Sends one due message. False when none is due.</summary>
    public async Task<bool> SendNextAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TollgateDbContext>();
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var message = await db.EmailOutbox
            .FromSql($"SELECT * FROM email_outbox WHERE status = 'pending' AND next_attempt_at <= {now} ORDER BY next_attempt_at LIMIT 1 FOR UPDATE SKIP LOCKED")
            .SingleOrDefaultAsync(ct);
        if (message is null) return false;

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == message.UserId, ct);
        var stale = message.Kind switch
        {
            EmailKind.Invitation => user?.Status != UserStatus.Invited,
            EmailKind.PasswordReset => user?.Status != UserStatus.Active,
            _ => user is null,
        };
        if (stale)
        {
            // accepted, cancelled or disabled since it was queued: nothing to send
            message.Status = EmailStatus.Failed;
            message.LastError = "The account no longer needs this message.";
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }

        var tokens = scope.ServiceProvider.GetRequiredService<OneTimeTokens>();
        MimeMessage mime;
        IssuedToken? issued = null;
        switch (message.Kind)
        {
            case EmailKind.Invitation:
            {
                issued = tokens.Issue(user!.Id, TokenPurpose.Invitation);
                var inviter = user.InvitedById is { } by ? await db.Users.Where(u => u.Id == by).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) : null;
                mime = EmailTemplates.Invitation(options, user, inviter, issued.Token, issued.Code, issued.Row.ExpiresAt);
                break;
            }
            case EmailKind.PasswordReset:
            {
                issued = tokens.Issue(user!.Id, TokenPurpose.PasswordReset);
                mime = EmailTemplates.PasswordReset(options, user, issued.Token, issued.Code, issued.Row.ExpiresAt);
                break;
            }
            default:
                mime = EmailTemplates.PasswordChanged(options, user!, user!.PasswordChangedAt ?? message.CreatedAt);
                break;
        }

        var result = await sender.SendAsync(mime, ct);
        message.Attempts++;
        if (result.Ok)
        {
            message.Status = EmailStatus.Sent;
            message.SentAt = clock.GetUtcNow();
            message.LastError = null;
            message.ProviderMessageId = result.MessageId is { Length: > 200 } id ? id[..200] : result.MessageId;
            if (issued is not null) await tokens.SpendOthersAsync(issued.Row, ct);
            logger.LogInformation("Email {Kind} sent to {Recipient}", message.Kind, SignInPolicy.MaskEmail(user!.Email));
        }
        else
        {
            // the token never reached anyone: do not keep it
            foreach (var added in db.ChangeTracker.Entries<UserToken>().Where(e => e.State == EntityState.Added).ToList()) added.State = EntityState.Detached;
            message.LastError = result.Error;
            var giveUp = result.Permanent || message.Attempts >= options.MaxAttempts;
            if (giveUp)
            {
                message.Status = EmailStatus.Failed;
                scope.ServiceProvider.GetRequiredService<AuditTrail>().Record(db, AuditActions.EmailFailed, targetType: "user", targetId: user!.Id,
                    targetLabel: SignInPolicy.MaskEmail(user.Email), after: new { kind = message.Kind, attempts = message.Attempts, error = result.Error });
            }
            else
            {
                message.NextAttemptAt = clock.GetUtcNow() + Backoff(message.Attempts);
            }
            logger.LogWarning("Email {Kind} to {Recipient} failed (attempt {Attempt}{Final}): {Error}", message.Kind,
                SignInPolicy.MaskEmail(user!.Email), message.Attempts, giveUp ? ", given up" : "", result.Error);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>30 s, 1 min, 2 min … capped at 30 minutes.</summary>
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(1800, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));
}
