using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Tollgate.Core.Model;
using Tollgate.Gateway.Auth;
using Tollgate.Infrastructure.Data;

namespace Tollgate.Gateway.Admin;

public sealed record InviteUserRequest(string? Email, string? Name, UserRole? Role);
public sealed record UpdateUserRequest(UserRole? Role, string? Name, bool? Disabled);
public sealed record UserView(
    Guid Id, string Email, string Name, UserRole Role, UserStatus Status, bool Demo, DateTimeOffset CreatedAt, DateTimeOffset? LastSignInAt,
    DateTimeOffset? LockedUntil, int OpenSessions, string? InvitationEmail);

/// <summary>
/// Console users (D-60): invite-only. An administrator invites an address with a role; the invitee proves the address with
/// the emailed link or code and sets a password. Role changes and disabling end the account's sessions at once. The last
/// active administrator can be neither demoted nor disabled, and nobody can change their own role or disable themselves.
/// </summary>
public static class UserEndpoints
{
    public static void MapUsers(this RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/users").WithTags("Users").RequireAuthorization(Capabilities.ManageUsers);

        g.MapGet("/", async (TollgateDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var users = await db.Users.AsNoTracking().OrderBy(u => u.Email).ToListAsync(ct);
            var sessions = await db.UserSessions.AsNoTracking().Where(s => s.RevokedAt == null && s.ExpiresAt > now)
                .GroupBy(s => s.UserId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            var invitations = await db.EmailOutbox.AsNoTracking().Where(m => m.Kind == EmailKind.Invitation)
                .GroupBy(m => m.UserId).Select(g => g.OrderByDescending(m => m.CreatedAt).First()).ToListAsync(ct);
            var lastInvite = invitations.ToDictionary(m => m.UserId, m => m.Status.ToString().ToLowerInvariant());
            return Results.Ok(new { items = users.Select(u => View(u, sessions.GetValueOrDefault(u.Id), lastInvite.GetValueOrDefault(u.Id), now)) });
        }).WithSummary("List console users");

        g.MapPost("/", async (InviteUserRequest body, ClaimsPrincipal me, TollgateDbContext db, AuditTrail audit, TimeProvider clock, CancellationToken ct) =>
        {
            var email = AuthEndpoints.NormaliseEmail(body.Email ?? "");
            var name = body.Name?.Trim() ?? "";
            var errors = new Dictionary<string, string[]>();
            if (!AuthEndpoints.IsValidEmail(email)) errors["email"] = ["Enter a valid email address."];
            if (name.Length is 0 or > 120) errors["name"] = ["A name of 1 to 120 characters is required."];
            if (body.Role is null) errors["role"] = ["Choose administrator, finance or security."];
            if (errors.Count > 0) return AdminResults.Invalid(errors);
            if (await db.Users.AnyAsync(u => u.Email == email, ct)) return AdminResults.Conflict("An account with this email address already exists.");

            var now = clock.GetUtcNow();
            var user = new User { Email = email, DisplayName = name, Role = body.Role!.Value, CreatedAt = now, InvitedById = me.UserId() };
            db.Users.Add(user);
            db.EmailOutbox.Add(new EmailMessage { UserId = user.Id, Kind = EmailKind.Invitation, CreatedAt = now, NextAttemptAt = now });
            audit.Record(db, AuditActions.UserInvited, "user", user.Id, user.Email, after: new { user.Email, name = user.DisplayName, role = user.Role });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation()) { return AdminResults.Conflict("An account with this email address already exists."); }
            return Results.Created($"/admin/v1/users/{user.Id}", View(user, 0, "pending", now));
        }).WithSummary("Invite a console user: an email with a link and a code is sent")
          .ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        g.MapPost("/{id:guid}/invitation", async (Guid id, TollgateDbContext db, AuditTrail audit, TimeProvider clock, CancellationToken ct) =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
            if (user is null) return AdminResults.NotFound("This user");
            if (user.Status != UserStatus.Invited) return AdminResults.Conflict("This user has already accepted the invitation.");
            var now = clock.GetUtcNow();
            if (await db.EmailOutbox.AnyAsync(m => m.UserId == id && m.Kind == EmailKind.Invitation && m.Status == EmailStatus.Pending, ct))
                return Results.Accepted(value: new { message = "The invitation is already on its way." });
            db.EmailOutbox.Add(new EmailMessage { UserId = id, Kind = EmailKind.Invitation, CreatedAt = now, NextAttemptAt = now });
            audit.Record(db, AuditActions.InvitationResent, "user", user.Id, user.Email);
            await db.SaveChangesAsync(ct);
            return Results.Accepted(value: new { message = "A new invitation is on its way. Earlier links and codes stop working once it is sent." });
        }).WithSummary("Send the invitation again, with a new link and code").ProducesProblem(StatusCodes.Status409Conflict);

        g.MapDelete("/{id:guid}/invitation", async (Guid id, TollgateDbContext db, AuditTrail audit, CancellationToken ct) =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
            if (user is null) return AdminResults.NotFound("This user");
            if (user.Status != UserStatus.Invited) return AdminResults.Conflict("This user has already accepted the invitation; disable the account instead.");
            if (await db.AuditEvents.AnyAsync(e => e.ActorId == id, ct))
                return AdminResults.Conflict("This account appears in the audit trail; disable it instead.");
            db.Users.Remove(user); // its tokens and queued email go with it
            audit.Record(db, AuditActions.InvitationCancelled, "user", user.Id, user.Email, before: new { user.Email, role = user.Role });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).WithSummary("Cancel an invitation that has not been accepted").ProducesProblem(StatusCodes.Status409Conflict);

        g.MapPatch("/{id:guid}", async (Guid id, UpdateUserRequest body, ClaimsPrincipal me, TollgateDbContext db, SessionStore sessions, AuditTrail audit,
            TimeProvider clock, CancellationToken ct) =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
            if (user is null) return AdminResults.NotFound("This user");
            var name = body.Name?.Trim();
            if (name is { Length: 0 or > 120 }) return AdminResults.Invalid(new() { ["name"] = ["A name of 1 to 120 characters is required."] });
            if (user.IsDemo) return AdminResults.Conflict("Demonstration accounts cannot be changed.");
            var self = me.UserId() == id;
            var roleChanges = body.Role is { } r && r != user.Role;
            var disabling = body.Disabled == true && user.DisabledAt is null;
            if (self && (roleChanges || disabling)) return AdminResults.Conflict("You cannot change your own role or disable your own account.");
            if (user.Role == UserRole.Administrator && user.Status == UserStatus.Active && (roleChanges || disabling)
                && !await db.Users.AnyAsync(u => u.Id != id && u.Role == UserRole.Administrator && u.EmailVerifiedAt != null && u.DisabledAt == null, ct))
                return AdminResults.Conflict("This is the last active administrator. Make another user an administrator first.");

            var before = new { role = user.Role, name = user.DisplayName, disabled = user.DisabledAt is not null };
            if (body.Role is { } role) user.Role = role;
            if (!string.IsNullOrEmpty(name)) user.DisplayName = name;
            if (body.Disabled is { } disabled) user.DisabledAt = disabled ? user.DisabledAt ?? clock.GetUtcNow() : null;
            var after = new { role = user.Role, name = user.DisplayName, disabled = user.DisabledAt is not null };
            if (before == after) return Results.Ok(View(user, 0, null, clock.GetUtcNow()));

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // a role is in the access token, so a new role needs a new sign-in; a disabled account keeps no session
            var ended = roleChanges || disabling ? await sessions.RevokeAllAsync(user.Id, disabling ? "disabled" : "role_changed", ct) : 0;
            audit.Record(db, AuditActions.UserUpdated, "user", user.Id, user.Email, before, after, reason: ended > 0 ? $"{ended} session(s) ended" : null);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            var now = clock.GetUtcNow();
            var open = await db.UserSessions.CountAsync(s => s.UserId == id && s.RevokedAt == null && s.ExpiresAt > now, ct);
            return Results.Ok(View(user, open, null, now));
        }).WithSummary("Change a user's role or name, or disable or enable the account").ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static UserView View(User u, int sessions, string? invitation, DateTimeOffset now) => new(
        u.Id, u.Email, u.DisplayName, u.Role, u.Status, u.IsDemo, u.CreatedAt, u.LastSignInAt,
        u.LockedUntil > now ? u.LockedUntil : null, sessions, u.Status == UserStatus.Invited ? invitation : null);
}
