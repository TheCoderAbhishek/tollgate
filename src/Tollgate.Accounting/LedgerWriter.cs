using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tollgate.Core.Model;

namespace Tollgate.Accounting;

public sealed class LedgerOptions
{
    public const string Section = "Ledger";
    /// <summary>Longest wait before a batch is written (PRD section 12: every second or every 100 rows).</summary>
    public int FlushMs { get; set; } = 1_000;
    /// <summary>Rows waiting in memory. When it is full the gateway answers 503 (NFR-06).</summary>
    public int BufferSize { get; set; } = 10_000;
    public int BatchSize { get; set; } = 100;
    /// <summary>How long shutdown waits for the last rows to be written.</summary>
    public int ShutdownFlushSeconds { get; set; } = 15;
}

/// <summary>One batch for storage: ledger rows, guardrail events, audit events (budget warnings), and keys to mark as used.</summary>
public sealed record LedgerBatch(IReadOnlyList<RequestRecord> Requests, IReadOnlyList<AuditEvent> Events, IReadOnlyDictionary<Guid, DateTimeOffset> KeysUsed)
{
    public IReadOnlyList<GuardrailEvent> GuardrailEvents { get; init; } = [];
}

/// <summary>Writes a batch in one transaction. Implemented over PostgreSQL in Tollgate.Infrastructure.</summary>
public interface ILedgerSink
{
    Task WriteAsync(LedgerBatch batch, CancellationToken ct);
}

/// <summary>
/// The ledger writer (ADR-06): rows wait in a bounded buffer and are written in batches after the response, so the request
/// path never waits for the database. A batch is written when 100 rows are waiting or a second has passed since the first,
/// whichever comes first. If the database fails, the batch is retried with back-off while new rows queue behind it; when the
/// buffer is full, <see cref="TryEnqueue(RequestRecord)"/> returns false and the gateway refuses requests. At shutdown the
/// buffer is flushed after the server has stopped taking requests.
/// </summary>
public sealed class LedgerWriter : BackgroundService
{
    private static readonly TimeSpan KeyUseInterval = TimeSpan.FromMinutes(1);
    private readonly Channel<object> _channel;
    private readonly LedgerOptions _options;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly ILogger<LedgerWriter> _logger;
    private readonly Dictionary<Guid, DateTimeOffset> _keyUseWritten = [];
    private long _written;

    public LedgerWriter(IOptions<LedgerOptions> options, IServiceScopeFactory scopes, TimeProvider clock, ILogger<LedgerWriter> logger)
    {
        _options = options.Value;
        _scopes = scopes;
        _clock = clock;
        _logger = logger;
        _channel = Channel.CreateBounded<object>(new BoundedChannelOptions(Math.Max(1, _options.BufferSize))
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait, // TryWrite fails instead of dropping a row
        });
    }

    /// <summary>Rows and events waiting to be written (a metric of PRD section 19).</summary>
    public int Depth => _channel.Reader.Count;
    public bool IsFull => Depth >= _options.BufferSize;
    public long Written => Interlocked.Read(ref _written);

    public bool TryEnqueue(RequestRecord row) => Enqueue(row);

    public bool TryEnqueue(AuditEvent auditEvent) => Enqueue(auditEvent);

    /// <summary>A guardrail event (FR-GR-09). Queued before the ledger row of its request, so both land in the same or an earlier batch.</summary>
    public bool TryEnqueue(GuardrailEvent guardrailEvent) => Enqueue(guardrailEvent);

    private bool Enqueue(object item)
    {
        if (_channel.Writer.TryWrite(item)) return true;
        _logger.LogError("The ledger buffer is full or closed ({Depth} waiting); a {Item} was not recorded", Depth, item.GetType().Name);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = _channel.Reader;
        var batch = new List<object>(_options.BatchSize);
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                await FillAsync(reader, batch, stoppingToken);
                if (await WriteWithRetryAsync(batch, stoppingToken)) batch.Clear();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        // shutdown: the server has stopped taking requests; write what is left, within a deadline
        _channel.Writer.TryComplete();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_options.ShutdownFlushSeconds));
        while (reader.TryRead(out var item))
        {
            batch.Add(item);
            if (batch.Count >= _options.BatchSize && await WriteWithRetryAsync(batch, deadline.Token)) batch.Clear();
            if (deadline.IsCancellationRequested) break;
        }
        if (batch.Count > 0 && await WriteWithRetryAsync(batch, deadline.Token)) batch.Clear();
        var lost = batch.Count + reader.Count;
        if (lost > 0) _logger.LogError("Shutdown: {Lost} ledger rows and events could not be written", lost);
        else _logger.LogInformation("Shutdown: the ledger buffer is flushed ({Written} written since start)", Written);
    }

    /// <summary>Adds waiting items to the batch until it is full or the flush interval since the first item has passed.</summary>
    private async Task FillAsync(ChannelReader<object> reader, List<object> batch, CancellationToken stoppingToken)
    {
        var flushAt = _clock.GetUtcNow().AddMilliseconds(_options.FlushMs);
        while (batch.Count < _options.BatchSize)
        {
            while (batch.Count < _options.BatchSize && reader.TryRead(out var item)) batch.Add(item);
            var wait = flushAt - _clock.GetUtcNow();
            if (batch.Count >= _options.BatchSize || wait <= TimeSpan.Zero) return;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timer.CancelAfter(wait);
            try
            {
                if (!await reader.WaitToReadAsync(timer.Token)) return;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                return; // the flush interval has passed
            }
        }
    }

    /// <summary>Writes the batch, retrying with back-off until it succeeds or <paramref name="giveUp"/> fires.</summary>
    private async Task<bool> WriteWithRetryAsync(List<object> batch, CancellationToken giveUp)
    {
        if (batch.Count == 0) return true;
        var requests = batch.OfType<RequestRecord>().ToList();
        var events = batch.OfType<AuditEvent>().ToList();
        var guardrailEvents = batch.OfType<GuardrailEvent>().ToList();
        var keysUsed = KeysToMark(requests);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ILedgerSink>().WriteAsync(new LedgerBatch(requests, events, keysUsed) { GuardrailEvents = guardrailEvents }, CancellationToken.None);
                foreach (var (key, at) in keysUsed) _keyUseWritten[key] = at;
                Interlocked.Add(ref _written, batch.Count);
                return true;
            }
            catch (Exception ex)
            {
                var delay = TimeSpan.FromMilliseconds(Math.Min(5_000, 250 * Math.Pow(2, Math.Min(attempt - 1, 5))));
                _logger.LogError(ex, "Ledger write of {Count} items failed (attempt {Attempt}); {Depth} waiting; retrying in {Delay} ms",
                    batch.Count, attempt, Depth, (int)delay.TotalMilliseconds);
                try { await Task.Delay(delay, _clock, giveUp); }
                catch (OperationCanceledException) { return false; }
            }
        }
    }

    /// <summary>Keys whose last use was written more than a minute ago (virtual_keys.last_used_at, at most once a minute).</summary>
    private Dictionary<Guid, DateTimeOffset> KeysToMark(List<RequestRecord> requests)
    {
        var marks = new Dictionary<Guid, DateTimeOffset>();
        foreach (var row in requests)
        {
            if (row.VirtualKeyId is not { } key || (marks.TryGetValue(key, out var seen) && seen >= row.CreatedAt)) continue;
            if (_keyUseWritten.TryGetValue(key, out var written) && row.CreatedAt - written < KeyUseInterval) continue;
            marks[key] = row.CreatedAt;
        }
        if (_keyUseWritten.Count > 100_000) _keyUseWritten.Clear();
        return marks;
    }
}
