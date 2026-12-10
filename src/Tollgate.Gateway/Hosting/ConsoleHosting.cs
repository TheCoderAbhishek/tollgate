using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace Tollgate.Gateway.Hosting;

public sealed class ConsoleOptions
{
    public const string Section = "Console";
    /// <summary>The built console (console/dist), relative to the content root. The container image has it in wwwroot.</summary>
    public string Path { get; set; } = "wwwroot";
}

/// <summary>
/// Serves the console from the gateway's own origin (PRD section 16: one container), so the console calls the admin API
/// without CORS. Hashed assets are cached for a year; index.html is never cached, so a new release is picked up at once.
/// Every console response carries a strict content security policy: scripts only from this origin, no framing.
/// Paths of the APIs are never answered with the console: an unknown /admin or /v1 path stays a 404.
/// </summary>
public static class ConsoleHosting
{
    private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "connect-src 'self'; font-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

    private static readonly string[] ApiPrefixes = ["/admin", "/v1", "/health", "/openapi"];

    public static IFileProvider? Files(WebApplication app)
    {
        var configured = app.Configuration.GetSection(ConsoleOptions.Section).Get<ConsoleOptions>()?.Path ?? "wwwroot";
        var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(app.Environment.ContentRootPath, configured));
        if (File.Exists(System.IO.Path.Combine(root, "index.html"))) return new PhysicalFileProvider(root);
        app.Logger.LogInformation("No console build at {Path}; the gateway serves the APIs only", root);
        return null;
    }

    /// <summary>Static files of the console, before authentication: they are public; the data they show is not.</summary>
    public static void UseConsoleFiles(this WebApplication app, IFileProvider? files)
    {
        if (files is null) return;
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            OnPrepareResponse = c =>
            {
                Secure(c.Context.Response.Headers);
                c.Context.Response.Headers.CacheControl = c.Context.Request.Path.StartsWithSegments("/assets")
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
            },
        });
    }

    /// <summary>The client-side routes of the console (/requests/req_..., /policies/...) all load index.html.</summary>
    public static void MapConsoleFallback(this WebApplication app, IFileProvider? files)
    {
        if (files is null) return;
        app.MapFallback(async http =>
        {
            var path = http.Request.Path;
            var index = files.GetFileInfo("index.html");
            if (ApiPrefixes.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)) || !HttpMethods.IsGet(http.Request.Method) || !index.Exists)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            Secure(http.Response.Headers);
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.ContentType = "text/html; charset=utf-8";
            await http.Response.SendFileAsync(index, http.RequestAborted);
        }).AllowAnonymous().ExcludeFromDescription();
    }

    private static void Secure(IHeaderDictionary h)
    {
        h[HeaderNames.ContentSecurityPolicy] = Csp;
        h[HeaderNames.XContentTypeOptions] = "nosniff";
        h[HeaderNames.XFrameOptions] = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    }
}
