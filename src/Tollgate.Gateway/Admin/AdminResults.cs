using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tollgate.Gateway.Admin;

/// <summary>page and pageSize of the admin API: default 25, maximum 100 (PRD section 14, conventions).</summary>
public sealed record Paging(int Page, int PageSize)
{
    public const int DefaultSize = 25, MaxSize = 100;
    public int Skip => (Page - 1) * PageSize;
    public static Paging From(int? page, int? pageSize) => new(Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? DefaultSize, 1, MaxSize));
}

public sealed record PagedList<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

/// <summary>Problem Details (RFC 9457) for the admin API.</summary>
public static class AdminResults
{
    public static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    public static IResult Invalid(Dictionary<string, string[]> errors) => Results.ValidationProblem(errors);

    public static IResult NotFound(string what) => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found", detail: $"{what} does not exist.");

    public static IResult Conflict(string detail) => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Conflict", detail: detail);

    public static bool IsUniqueViolation(this DbUpdateException ex) => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
