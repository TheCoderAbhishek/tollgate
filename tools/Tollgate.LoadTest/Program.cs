using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tollgate.LoadTest;

/// <summary>
/// The load test of PRD section 18.5. The simulated provider answers after a fixed delay (50 ms, then a chunk every 20 ms
/// in a stream), so the latency the gateway adds is what the client measures minus that delay. The rate rises linearly
/// to its target over the ramp and holds; requests start on schedule whether or not earlier ones have finished (an open
/// model), so a slow gateway shows as latency and errors rather than as a lower rate. Statistics cover the hold only.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Options o;
        try { o = Options.Parse(args); }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Options.Usage);
            return 2;
        }

        using var http = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 2_000,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
        }) { Timeout = TimeSpan.FromSeconds(60) };

        Target target;
        if (o.Run == "direct")
            target = new Target(new Uri(o.DirectUrl), o.ProviderKey, "fake-fast", null);
        else
            target = await Setup.PrepareAsync(http, o);

        Console.WriteLine($"run {o.Run}: {o.Rate} requests a second after a {o.Ramp.TotalSeconds:0} s ramp, held {o.Hold.TotalSeconds:0} s, " +
                          $"{o.StreamShare:P0} streams, prompts of about {o.PromptTokens} tokens, against {target.BaseUrl}");

        var prompts = Prompts.Make(64, o.PromptTokens);
        // warm-up: connections, JIT and the models' first runs are not part of the measurement
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Load.OneAsync(http, target, prompts[i % prompts.Length], i % 5 == 0, o, Stopwatch.GetTimestamp())));

        using var sampler = o.Container is null ? null : new ResourceSampler(o.Container);
        var results = await Load.RunAsync(http, target, prompts, o);
        var resources = sampler?.Stop();

        var report = Report.Build(o, results, resources);
        var json = JsonSerializer.Serialize(report, Report.JsonOptions);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.Out))!);
        await File.WriteAllTextAsync(o.Out, json);
        Report.Print(report);
        Console.WriteLine($"report written to {o.Out}");

        if (o.Run != "direct" && target.Restore is { } restore) await restore();

        var failures = Report.Gate(report, o);
        foreach (var f in failures) Console.Error.WriteLine($"GATE FAILED: {f}");
        return failures.Count == 0 ? 0 : 1;
    }
}

public sealed record Target(Uri BaseUrl, string Key, string Model, Func<Task>? Restore);

public sealed class Options
{
    public const string Usage = """
        dotnet run --project tools/Tollgate.LoadTest -c Release -- --run off|patterns|all|direct [options]
          --url URL           gateway (http://localhost:8090)
          --direct-url URL    simulated provider, for --run direct (http://localhost:8091)
          --provider-key KEY  its credential for --run direct (env TOLLGATE_PROVIDER_KEY, else the compose default)
          --rate N            requests a second at the top (100)
          --ramp S --hold S   seconds of the ramp and of the hold (60 and 300)
          --short             the pull-request profile: 20 a second, 6 s ramp, 24 s hold
          --streams F         share of streamed requests (0.2)
          --prompt-tokens N   prompt size in the simulated provider's tokens (512)
          --container NAME    docker container of the gateway, to sample processor and memory
          --out FILE          JSON report (benchmark/reports/load-<run>.json)
          --gate-p95-ms N     fail when the 95th percentile of added latency is above N
          --gate-errors F     fail when the error rate is at or above F (0.01)
        The gateway's 'default' policy is switched to the run's guardrails and its limits raised for the test; it is put
        back at the end. Run it against a disposable stack (deploy/compose.load.yaml), not a shared one.
        """;

    public string Run { get; private set; } = "";
    public string Url { get; private set; } = "http://localhost:8090";
    public string DirectUrl { get; private set; } = "http://localhost:8091";
    public string ProviderKey { get; private set; } = Environment.GetEnvironmentVariable("TOLLGATE_PROVIDER_KEY") ?? "local-provider-only";
    public double Rate { get; private set; } = 100;
    public TimeSpan Ramp { get; private set; } = TimeSpan.FromSeconds(60);
    public TimeSpan Hold { get; private set; } = TimeSpan.FromSeconds(300);
    public double StreamShare { get; private set; } = 0.2;
    public int PromptTokens { get; private set; } = 512;
    public string? Container { get; private set; }
    public string Out { get; private set; } = "";
    public double? GateP95Ms { get; private set; }
    public double GateErrors { get; private set; } = 0.01;
    public bool Short { get; private set; }

    /// <summary>The fixed delay of the simulated provider before the first byte, and between stream chunks.</summary>
    public const double ProviderDelayMs = 50, ChunkIntervalMs = 20;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            double Number() => double.Parse(Next(), CultureInfo.InvariantCulture);
            switch (args[i])
            {
                case "--run": o.Run = Next(); break;
                case "--url": o.Url = Next().TrimEnd('/'); break;
                case "--direct-url": o.DirectUrl = Next().TrimEnd('/'); break;
                case "--provider-key": o.ProviderKey = Next(); break;
                case "--rate": o.Rate = Number(); break;
                case "--ramp": o.Ramp = TimeSpan.FromSeconds(Number()); break;
                case "--hold": o.Hold = TimeSpan.FromSeconds(Number()); break;
                case "--short": o.Short = true; o.Rate = 20; o.Ramp = TimeSpan.FromSeconds(6); o.Hold = TimeSpan.FromSeconds(24); break;
                case "--streams": o.StreamShare = Number(); break;
                case "--prompt-tokens": o.PromptTokens = (int)Number(); break;
                case "--container": o.Container = Next(); break;
                case "--out": o.Out = Next(); break;
                case "--gate-p95-ms": o.GateP95Ms = Number(); break;
                case "--gate-errors": o.GateErrors = Number(); break;
                default: throw new ArgumentException($"Unknown argument {args[i]}.");
            }
        }
        if (o.Run is not ("off" or "patterns" or "all" or "direct")) throw new ArgumentException("--run must be off, patterns, all or direct.");
        if (o.Rate <= 0 || o.Hold <= TimeSpan.Zero || o.Ramp < TimeSpan.Zero) throw new ArgumentException("The rate and the hold must be positive.");
        if (o.Out == "") o.Out = $"benchmark/reports/load-{o.Run}{(o.Short ? "-short" : "")}.json";
        return o;
    }
}

/// <summary>Prompts of about the requested size: ordinary business text with an e-mail address and a phone number, so
/// pattern redaction has something to replace, and nothing an injection classifier should flag.</summary>
public static class Prompts
{
    private static readonly string[] Sentences =
    [
        "The quarterly report shows that order volume in the northern region grew by eleven percent compared with last year.",
        "Please summarise the main reasons customers gave for returning products in October, grouped by product family.",
        "Our warehouse in Leeds will close for inventory on the second Friday of the month, so dispatches move to Monday.",
        "The supplier confirmed that the replacement parts will arrive within ten working days of the purchase order.",
        "Draft a short, friendly reply that thanks the customer for their patience and explains the next steps clearly.",
        "The finance team asked for a breakdown of travel costs by department, with totals for each calendar month.",
        "List three practical ways to reduce the average handling time of support tickets without lowering quality.",
        "The new onboarding guide covers accounts, permissions, the expense tool and the security training schedule.",
        "Compare the two delivery options on cost, reliability and the time it takes for a parcel to reach the customer.",
        "Meeting notes: the team agreed to move the release by one week to finish the accessibility review of the forms.",
    ];

    public static string[] Make(int count, int tokens)
    {
        var chars = tokens * 4; // the simulated provider counts a token per four characters
        var random = new Random(20261210);
        return Enumerable.Range(0, count).Select(i =>
        {
            var sb = new StringBuilder($"Request {i}. Contact jordan.lee{i}@example.com or +44 20 7946 0{i % 10}{(i / 10) % 10}{i % 7} if anything is unclear. ");
            while (sb.Length < chars) sb.Append(Sentences[random.Next(Sentences.Length)]).Append(' ');
            return sb.ToString(0, chars).TrimEnd();
        }).ToArray();
    }
}

/// <summary>One measured request.</summary>
public sealed record Sample(double StartS, bool Stream, int Status, string? Error, double TotalMs, double? FirstByteMs, double[] ChunkGapsMs, bool GuardrailError);

public static class Load
{
    public static async Task<List<Sample>> RunAsync(HttpClient http, Target target, string[] prompts, Options o)
    {
        var samples = new ConcurrentBag<Sample>();
        var running = new List<Task>();
        var random = new Random(7);
        var start = Stopwatch.GetTimestamp();
        var ramp = o.Ramp.TotalSeconds;
        var total = ramp + o.Hold.TotalSeconds;
        // requests due by time t: the integral of the rate, rising linearly during the ramp
        double Due(double t) => t <= ramp ? (ramp == 0 ? 0 : o.Rate * t * t / (2 * ramp)) : o.Rate * (ramp / 2 + (t - ramp));
        long sent = 0;
        var lastPrint = 0;
        while (true)
        {
            var t = Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (t >= total) break;
            var due = (long)Due(t);
            while (sent < due)
            {
                var stream = random.NextDouble() < o.StreamShare;
                var prompt = prompts[sent % prompts.Length];
                var scheduled = start + (long)(Stopwatch.Frequency * Math.Max(0, t));
                running.Add(Task.Run(async () => samples.Add(await OneAsync(http, target, prompt, stream, o, scheduled, start))));
                sent++;
            }
            if ((int)t / 10 > lastPrint)
            {
                lastPrint = (int)t / 10;
                Console.WriteLine($"  {t,5:0} s  sent {sent,7}  done {samples.Count,7}");
            }
            await Task.Delay(1);
        }
        await Task.WhenAll(running);
        return [.. samples];
    }

    public static Task<Sample> OneAsync(HttpClient http, Target target, string prompt, bool stream, Options o, long scheduled) =>
        OneAsync(http, target, prompt, stream, o, scheduled, scheduled);

    /// <summary>Times one request from when it was due, so time spent waiting in the client counts against the gateway too.</summary>
    public static async Task<Sample> OneAsync(HttpClient http, Target target, string prompt, bool stream, Options o, long scheduled, long origin)
    {
        var startS = (scheduled - origin) / (double)Stopwatch.Frequency;
        var body = new JsonObject
        {
            ["model"] = target.Model,
            ["max_tokens"] = 256,
            ["stream"] = stream,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = "You are a helpful assistant for an operations team." },
                new JsonObject { ["role"] = "user", ["content"] = prompt }),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target.BaseUrl, "v1/chat/completions"))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Key);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            var guardError = response.Headers.TryGetValues("x-tollgate-guardrails", out var g) && g.Any(v => v.Contains("error", StringComparison.Ordinal));
            var status = (int)response.StatusCode;
            if (!stream || !response.IsSuccessStatusCode)
            {
                await response.Content.ReadAsByteArrayAsync();
                return new Sample(startS, stream, status, response.IsSuccessStatusCode ? null : $"http {status}", Ms(scheduled), null, [], guardError);
            }
            await using var content = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(content);
            double? first = null;
            var last = 0.0;
            var gaps = new List<double>();
            var done = false;
            while (await reader.ReadLineAsync() is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var now = Ms(scheduled);
                if (line.AsSpan(5).Trim().SequenceEqual("[DONE]")) { done = true; break; }
                if (first is null) first = now;
                else if (line.Contains("\"content\"", StringComparison.Ordinal)) gaps.Add(now - last); // a content chunk; the stop chunk follows at once
                last = now;
            }
            return new Sample(startS, true, status, done ? null : "stream ended without [DONE]", Ms(scheduled), first, [.. gaps], guardError);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new Sample(startS, stream, 0, ex.GetType().Name, Ms(scheduled), null, [], false);
        }
    }

    private static double Ms(long since) => Stopwatch.GetElapsedTime(since).TotalMilliseconds;
}

/// <summary>Prepares the gateway: a team, an application and a key of its own, and the guardrails of the run in the
/// 'default' policy, with limits high enough that the test measures latency, not rate limiting.</summary>
public static class Setup
{
    public static async Task<Target> PrepareAsync(HttpClient http, Options o)
    {
        var baseUri = new Uri(o.Url + "/");
        var signIn = await http.PostAsJsonAsync(new Uri(baseUri, "admin/v1/auth/demo"), new { role = "administrator" });
        if (!signIn.IsSuccessStatusCode) throw new InvalidOperationException($"Demonstration sign-in failed ({(int)signIn.StatusCode}); the load test needs Demo:Enabled.");
        var token = (await signIn.Content.ReadFromJsonAsync<JsonObject>())!["accessToken"]!.GetValue<string>();

        async Task<JsonNode> Call(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(baseUri, "admin/v1/" + path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{method} {path}: {(int)response.StatusCode} {text}");
            return JsonNode.Parse(text)!;
        }

        var policies = await Call(HttpMethod.Get, "policies");
        var list = policies is JsonArray a ? a : policies["items"]!.AsArray();
        var policy = list.Single(p => (string?)p!["name"] == "default")!;
        var id = (string)policy["id"]!;
        var original = new JsonObject
        {
            ["limits"] = policy["limits"]!.DeepClone(),
            ["guardrails"] = policy["guardrails"]!.DeepClone(),
        };
        var guardrails = o.Run switch
        {
            "off" => new JsonObject
            {
                ["secrets"] = new JsonObject { ["mode"] = "off" },
                ["pii"] = new JsonObject { ["mode"] = "off" },
                ["injection"] = new JsonObject { ["mode"] = "off" },
            },
            "patterns" => new JsonObject
            {
                ["secrets"] = new JsonObject { ["mode"] = "enforce" },
                ["pii"] = new JsonObject { ["mode"] = "enforce", ["entities"] = new JsonArray("EMAIL", "PHONE", "IBAN", "CARD", "IP") },
                ["injection"] = new JsonObject { ["mode"] = "off" },
            },
            _ => new JsonObject
            {
                ["secrets"] = new JsonObject { ["mode"] = "enforce" },
                ["pii"] = new JsonObject { ["mode"] = "enforce", ["entities"] = new JsonArray("EMAIL", "PHONE", "IBAN", "CARD", "IP", "PERSON") },
                ["injection"] = new JsonObject { ["mode"] = "shadow" },
            },
        };
        await Call(HttpMethod.Put, $"policies/{id}", new JsonObject
        {
            ["version"] = (int)policy["version"]!,
            ["limits"] = new JsonObject { ["requestsPerMinute"] = 100_000, ["tokensPerMinute"] = 100_000_000, ["maxConcurrent"] = 1_000, ["maxOutputTokens"] = 2048 },
            ["guardrails"] = guardrails,
        });

        var teams = (await Call(HttpMethod.Get, "teams?pageSize=100"))["items"]!.AsArray();
        var team = teams.FirstOrDefault(t => (string?)t!["name"] == "Load test")
                   ?? await Call(HttpMethod.Post, "teams", new { name = "Load test" });
        var app = await Call(HttpMethod.Post, "applications", new
        {
            name = $"load-{o.Run}-{DateTime.UtcNow:MMddHHmmss}",
            teamId = (string)team!["id"]!,
            description = "Created by the load test.",
        });
        var key = await Call(HttpMethod.Post, $"applications/{(string)app["id"]!}/keys", new { name = "load" });

        async Task Restore()
        {
            var now = await Call(HttpMethod.Get, $"policies/{id}");
            var back = original.DeepClone().AsObject();
            back["version"] = (int)now["version"]!;
            await Call(HttpMethod.Put, $"policies/{id}", back);
            Console.WriteLine("the 'default' policy is back to its limits and guardrails");
        }
        return new Target(new Uri(o.Url + "/"), (string)key["secret"]!, "chat-default", Restore);
    }
}

/// <summary>Processor and memory of the gateway's container, from docker stats, every two seconds.</summary>
public sealed class ResourceSampler : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(double Cpu, double MemMiB)> _samples = [];
    private readonly Task _loop;

    public ResourceSampler(string container) => _loop = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var psi = new ProcessStartInfo("docker", $"stats --no-stream --format \"{{{{.CPUPerc}}}};{{{{.MemUsage}}}}\" {container}")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                using var p = Process.Start(psi)!;
                var line = (await p.StandardOutput.ReadToEndAsync()).Trim();
                await p.WaitForExitAsync();
                var parts = line.Split(';');
                if (parts.Length == 2)
                {
                    var cpu = double.Parse(parts[0].TrimEnd('%'), CultureInfo.InvariantCulture);
                    var mem = parts[1].Split('/')[0].Trim();
                    var mib = mem.EndsWith("GiB", StringComparison.Ordinal) ? double.Parse(mem[..^3], CultureInfo.InvariantCulture) * 1024
                        : mem.EndsWith("MiB", StringComparison.Ordinal) ? double.Parse(mem[..^3], CultureInfo.InvariantCulture)
                        : mem.EndsWith("KiB", StringComparison.Ordinal) ? double.Parse(mem[..^3], CultureInfo.InvariantCulture) / 1024 : 0;
                    lock (_samples) _samples.Add((cpu, mib));
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FormatException or InvalidOperationException) { }
            try { await Task.Delay(2000, _stop.Token); } catch (TaskCanceledException) { }
        }
    });

    public Resources Stop()
    {
        _stop.Cancel();
        _loop.Wait(TimeSpan.FromSeconds(10));
        lock (_samples)
            return _samples.Count == 0 ? new Resources(0, 0, 0, 0)
                : new Resources(_samples.Count, Math.Round(_samples.Average(s => s.Cpu), 1), Math.Round(_samples.Max(s => s.Cpu), 1), Math.Round(_samples.Max(s => s.MemMiB)));
    }

    public void Dispose() { _stop.Cancel(); _stop.Dispose(); }
}

public sealed record Resources(int Samples, double CpuAvgPct, double CpuMaxPct, double MemMaxMiB);
public sealed record Percentiles(int Count, double P50, double P95, double P99, double Max);
public sealed record LoadReport(
    string Run, DateTimeOffset At, double RateTarget, double RampS, double HoldS, double StreamShare, int PromptTokens,
    int Requests, double AchievedRate, int Errors, double ErrorRate, Dictionary<string, int> ErrorKinds, int GuardrailErrors,
    Percentiles AddedMs, Percentiles StreamAddedFirstByteMs, Percentiles StreamAddedPerChunkMs, Percentiles TotalMs, Resources? Resources);

public static class Report
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static LoadReport Build(Options o, List<Sample> all, Resources? resources)
    {
        var ramp = o.Ramp.TotalSeconds;
        var hold = all.Where(s => s.StartS >= ramp).ToList();
        var ok = hold.Where(s => s.Error is null).ToList();
        var errors = hold.Where(s => s.Error is not null).ToList();
        return new LoadReport(
            o.Run, DateTimeOffset.UtcNow, o.Rate, ramp, o.Hold.TotalSeconds, o.StreamShare, o.PromptTokens,
            hold.Count, Math.Round(hold.Count / o.Hold.TotalSeconds, 1), errors.Count,
            hold.Count == 0 ? 1 : Math.Round(errors.Count / (double)hold.Count, 4),
            errors.GroupBy(e => e.Error!).ToDictionary(g => g.Key, g => g.Count()),
            hold.Count(s => s.GuardrailError),
            Pct(ok.Where(s => !s.Stream).Select(s => s.TotalMs - Options.ProviderDelayMs)),
            Pct(ok.Where(s => s.Stream && s.FirstByteMs is not null).Select(s => s.FirstByteMs!.Value - Options.ProviderDelayMs)),
            Pct(ok.Where(s => s.Stream).SelectMany(s => s.ChunkGapsMs).Select(g => g - Options.ChunkIntervalMs)),
            Pct(ok.Where(s => !s.Stream).Select(s => s.TotalMs)),
            resources);
    }

    private static Percentiles Pct(IEnumerable<double> values)
    {
        var v = values.Order().ToArray();
        if (v.Length == 0) return new Percentiles(0, 0, 0, 0, 0);
        double At(double q) => Math.Round(v[Math.Min(v.Length - 1, (int)Math.Ceiling(q * v.Length) - 1)], 2);
        return new Percentiles(v.Length, At(0.50), At(0.95), At(0.99), Math.Round(v[^1], 2));
    }

    public static void Print(LoadReport r)
    {
        Console.WriteLine();
        Console.WriteLine($"| Run | Rate (achieved) | Requests | Errors | Added p50 / p95 / p99 ms | Stream first byte p95 ms | Per chunk p95 ms | CPU avg / max % | Memory max MiB |");
        Console.WriteLine($"|---|---|---|---|---|---|---|---|---|");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"| {r.Run} | {r.RateTarget:0} ({r.AchievedRate:0.0}) | {r.Requests} | {r.ErrorRate:P2} | {r.AddedMs.P50:0.0} / {r.AddedMs.P95:0.0} / {r.AddedMs.P99:0.0} | " +
            $"{r.StreamAddedFirstByteMs.P95:0.0} | {r.StreamAddedPerChunkMs.P95:0.0} | {r.Resources?.CpuAvgPct:0} / {r.Resources?.CpuMaxPct:0} | {r.Resources?.MemMaxMiB:0} |"));
        if (r.Errors > 0) Console.WriteLine("errors: " + string.Join(", ", r.ErrorKinds.Select(k => $"{k.Key} ×{k.Value}")));
        if (r.GuardrailErrors > 0) Console.WriteLine($"guardrail failures recorded (the request went on, per policy): {r.GuardrailErrors}");
    }

    public static List<string> Gate(LoadReport r, Options o)
    {
        var failures = new List<string>();
        if (r.ErrorRate >= o.GateErrors) failures.Add($"error rate {r.ErrorRate:P2} is at or above {o.GateErrors:P2}");
        if (o.GateP95Ms is { } p95 && r.AddedMs.P95 > p95) failures.Add($"95th percentile of added latency {r.AddedMs.P95} ms is above {p95} ms");
        if (r.Requests == 0) failures.Add("no request was measured");
        return failures;
    }
}
