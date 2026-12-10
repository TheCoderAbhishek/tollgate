using Tollgate.FakeProvider;

// healthcheck: the container health probe (the runtime image has no curl or wget)
if (args.FirstOrDefault() == "healthcheck")
{
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';', ',')[0] ?? "8080";
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    try { return (await http.GetAsync($"http://127.0.0.1:{port}/health/live")).IsSuccessStatusCode ? 0 : 1; }
    catch (Exception) { return 1; }
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<FakeProviderOptions>(builder.Configuration.GetSection(FakeProviderOptions.Section));
var app = builder.Build();
SimulatedProvider.Map(app);
await app.RunAsync();
return 0;

namespace Tollgate.FakeProvider
{
    /// <summary>Entry-point marker for WebApplicationFactory in the tests.</summary>
    public sealed class FakeProviderMarker;
}
