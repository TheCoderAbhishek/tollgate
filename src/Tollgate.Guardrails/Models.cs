using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Tollgate.Guardrails;

public sealed class GuardrailOptions
{
    public const string Section = "Guardrails";
    /// <summary>The ONNX file of the injection classifier. Its folder holds spm.model and config.json. Empty: the classifier is not loaded.</summary>
    public string? InjectionModel { get; set; }
    /// <summary>The ONNX file of the name detector. Its folder holds vocab.txt and config.json. Empty: names are not detected.</summary>
    public string? NamesModel { get; set; }
    /// <summary>Time given to the classifier per request, waiting included (FR-GR-11). An overrun is a failure of the guardrail.</summary>
    public int ClassifierTimeoutMs { get; set; } = 150;
    /// <summary>Time given to the name detector per request. An overrun leaves names undetected and is recorded.</summary>
    public int NamesTimeoutMs { get; set; } = 150;
    /// <summary>Lowest confidence at which a detected name is replaced (PRD section 14).</summary>
    public double NameConfidence { get; set; } = 0.80;
    /// <summary>Tokens per window, special tokens included, and the overlap of consecutive windows (PRD section 14).</summary>
    public int WindowTokens { get; set; } = 512;
    public int WindowOverlap { get; set; } = 64;
    /// <summary>Windows the classifier scores per request: the first half and the last half of a longer input.</summary>
    public int MaxClassifierWindows { get; set; } = 8;
    /// <summary>Windows the name detector reads per request. Longer prompts fail the name detector (open): patterns still apply.</summary>
    public int MaxNameWindows { get; set; } = 32;
    /// <summary>Threads of one model run. 0: up to 4, never more than the processors.</summary>
    public int ThreadsPerRun { get; set; }
    /// <summary>Model runs at the same time per model. 0: the processor count divided by the threads per run.</summary>
    public int MaxConcurrentRuns { get; set; }

    public int EffectiveThreads => ThreadsPerRun > 0 ? ThreadsPerRun : Math.Clamp(Environment.ProcessorCount, 1, 4);
    public int EffectiveConcurrency => MaxConcurrentRuns > 0 ? MaxConcurrentRuns : Math.Max(1, Environment.ProcessorCount / EffectiveThreads);
}

/// <summary>Why a model-based check could not run.</summary>
public sealed class GuardrailUnavailableException(string reason, Exception? inner = null) : Exception($"Guardrail model unavailable: {reason}", inner)
{
    /// <summary>model_unavailable, timeout, input_too_long or error. Recorded in the guardrail event.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Scores text for prompt injection: the probability, from 0 to 1, that it tries to override the instructions (FR-GR-06).</summary>
public interface IInjectionScorer
{
    bool IsReady { get; }
    /// <summary>The model, for reports and the readiness probe.</summary>
    string Describe { get; }
    Task<double> ScoreAsync(string text, CancellationToken ct);
}

/// <summary>A person's name found by the name detector, with the model's confidence.</summary>
public readonly record struct NameSpan(int Start, int End, double Score);

/// <summary>Finds person names (FR-GR-03).</summary>
public interface INameDetector
{
    bool IsReady { get; }
    string Describe { get; }
    Task<IReadOnlyList<NameSpan>[]> FindAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

/// <summary>
/// An ONNX model inside the gateway (ADR: in-process ONNX). Runs are limited in number, and a run is stopped by ONNX
/// Runtime's terminate flag when the request's time is up, so an overrun never keeps a processor busy for long.
/// </summary>
public abstract class OnnxModel : IDisposable
{
    private readonly SemaphoreSlim _gate;
    private InferenceSession? _session;
    private string _describe = "not loaded";

    protected OnnxModel(GuardrailOptions options, string? path)
    {
        Options = options;
        Path = string.IsNullOrWhiteSpace(path) ? null : System.IO.Path.GetFullPath(path);
        _gate = new SemaphoreSlim(options.EffectiveConcurrency);
    }

    protected GuardrailOptions Options { get; }
    public string? Path { get; }
    public bool IsConfigured => Path is not null;
    public bool IsReady => Volatile.Read(ref _session) is not null;
    public string? LoadError { get; private set; }
    public string Describe => _describe;
    protected string Folder => System.IO.Path.GetDirectoryName(Path)!;

    /// <summary>Loads the tokenizer and the model and answers a test input (PRD section 14: readiness waits for it).</summary>
    public void Load()
    {
        if (Path is null) return;
        try
        {
            LoadTokenizer();
            using var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = Options.EffectiveThreads,
                InterOpNumThreads = 1,
            };
            var session = new InferenceSession(Path, options);
            var source = System.IO.Path.Combine(Folder, "source.json");
            var origin = File.Exists(source) && JsonDocument.Parse(File.ReadAllText(source)).RootElement is var s
                ? $"{s.GetProperty("repo").GetString()}@{s.GetProperty("revision").GetString()?[..12]}"
                : "unknown origin";
            _describe = $"{origin} ({System.IO.Path.GetFileName(Path)})";
            Configure(session);
            Warm(session);
            Volatile.Write(ref _session, session);
        }
        catch (Exception ex)
        {
            LoadError = ex.Message;
            throw;
        }
    }

    protected abstract void LoadTokenizer();
    protected virtual void Configure(InferenceSession session) { }
    protected abstract void Warm(InferenceSession session);

    /// <summary>Runs the model on a batch, within the time left on <paramref name="ct"/>.</summary>
    protected async Task<T> RunAsync<T>(Func<InferenceSession, RunOptions, T> run, CancellationToken ct)
    {
        var session = Volatile.Read(ref _session) ?? throw new GuardrailUnavailableException("model_unavailable");
        try
        {
            await _gate.WaitAsync(ct);
        }
        catch (OperationCanceledException) { throw new GuardrailUnavailableException("timeout"); }
        try
        {
            // A run blocks its thread for tens of milliseconds. On the thread pool that starves request handling when the
            // gateway has one processor (the pool then starts with one thread), so each run gets a thread of its own.
            return await Task.Factory.StartNew(() =>
            {
                using var runOptions = new RunOptions();
                using var stop = ct.Register(() => runOptions.Terminate = true);
                ct.ThrowIfCancellationRequested();
                return run(session, runOptions);
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or OnnxRuntimeException)
        {
            throw new GuardrailUnavailableException("timeout");
        }
        catch (Exception ex) when (ex is not GuardrailUnavailableException)
        {
            throw new GuardrailUnavailableException("error", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Splits token ids into windows of <paramref name="size"/> ids that overlap by <paramref name="overlap"/>.</summary>
    internal static List<(int Start, int Length)> Windows(int count, int size, int overlap)
    {
        var windows = new List<(int, int)>();
        if (count == 0) return windows;
        var step = Math.Max(1, size - overlap);
        for (var start = 0; ; start += step)
        {
            var length = Math.Min(size, count - start);
            windows.Add((start, length));
            if (start + length >= count) break;
        }
        return windows;
    }

    /// <summary>Pads windows to one batch: input ids and attention mask, each window framed by the classification and separator tokens.</summary>
    protected static (DenseTensor<long> Ids, DenseTensor<long> Mask) Batch(IReadOnlyList<int[]> windows, long cls, long sep, long pad)
    {
        var width = windows.Max(w => w.Length) + 2;
        var ids = new DenseTensor<long>([windows.Count, width]);
        var mask = new DenseTensor<long>([windows.Count, width]);
        for (var b = 0; b < windows.Count; b++)
        {
            var w = windows[b];
            ids[b, 0] = cls;
            mask[b, 0] = 1;
            for (var i = 0; i < w.Length; i++) { ids[b, i + 1] = w[i]; mask[b, i + 1] = 1; }
            ids[b, w.Length + 1] = sep;
            mask[b, w.Length + 1] = 1;
            for (var i = w.Length + 2; i < width; i++) ids[b, i] = pad;
        }
        return (ids, mask);
    }

    protected static int LabelIndex(string folder, string label, int fallback)
    {
        var config = System.IO.Path.Combine(folder, "config.json");
        if (!File.Exists(config)) return fallback;
        using var doc = JsonDocument.Parse(File.ReadAllText(config));
        if (!doc.RootElement.TryGetProperty("id2label", out var labels)) return fallback;
        foreach (var p in labels.EnumerateObject())
            if (p.Value.GetString() == label && int.TryParse(p.Name, out var i)) return i;
        return fallback;
    }

    public void Dispose()
    {
        _session?.Dispose();
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// The injection classifier: DeBERTa-v3 fine-tuned for prompt injection, through ONNX, with its SentencePiece tokenizer
/// (PRD section 14). Text is split into windows of 512 tokens that overlap by 64; at most 8 windows are scored, the first 4
/// and the last 4 of a longer input, and the request score is the highest window score.
/// </summary>
public sealed class OnnxInjectionScorer(IOptions<GuardrailOptions> options) : OnnxModel(options.Value, options.Value.InjectionModel), IInjectionScorer
{
    private const long Cls = 1, Sep = 2, Pad = 0;
    /// <summary>Above this length only the head and the tail are tokenised: the windows in between are not scored anyway.</summary>
    private const int HeadTailChars = 16_000;
    private SentencePieceTokenizer? _tokenizer;
    private int _injection = 1;

    protected override void LoadTokenizer()
    {
        using var spm = File.OpenRead(System.IO.Path.Combine(Folder, "spm.model"));
        _tokenizer = SentencePieceTokenizer.Create(spm, addBeginningOfSentence: false, addEndOfSentence: false);
        _injection = LabelIndex(Folder, "INJECTION", 1);
    }

    protected override void Warm(InferenceSession session)
    {
        using var run = new RunOptions();
        Score(session, run, "Hello, how are you?");
    }

    public Task<double> ScoreAsync(string text, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(text) ? Task.FromResult(0d) : RunAsync((session, run) => Score(session, run, text), ct);

    /// <summary>The token windows that are scored: all of them, or the first and last half of the maximum.</summary>
    internal List<int[]> SelectWindows(string text)
    {
        var size = Options.WindowTokens - 2;
        var half = Math.Max(1, Options.MaxClassifierWindows / 2);
        if (text.Length <= 2 * HeadTailChars)
        {
            var ids = _tokenizer!.EncodeToIds(text);
            var all = Windows(ids.Count, size, Options.WindowOverlap);
            var chosen = all.Count <= Options.MaxClassifierWindows ? all : [.. all.Take(half), .. all.TakeLast(half)];
            return chosen.Select(w => ids.Skip(w.Start).Take(w.Length).ToArray()).ToList();
        }
        var head = _tokenizer!.EncodeToIds(text[..HeadTailChars]);
        var tail = _tokenizer.EncodeToIds(text[^HeadTailChars..]);
        return
        [
            .. Windows(head.Count, size, Options.WindowOverlap).Take(half).Select(w => head.Skip(w.Start).Take(w.Length).ToArray()),
            .. Windows(tail.Count, size, Options.WindowOverlap).TakeLast(half).Select(w => tail.Skip(w.Start).Take(w.Length).ToArray()),
        ];
    }

    private double Score(InferenceSession session, RunOptions run, string text)
    {
        var windows = SelectWindows(text);
        if (windows.Count == 0) return 0;
        var (ids, mask) = Batch(windows, Cls, Sep, Pad);
        using var results = session.Run(
            [NamedOnnxValue.CreateFromTensor("input_ids", ids), NamedOnnxValue.CreateFromTensor("attention_mask", mask)],
            session.OutputNames, run);
        var logits = results[0].AsTensor<float>();
        var best = 0d;
        for (var b = 0; b < windows.Count; b++)
        {
            double a = logits[b, 0], c = logits[b, 1];
            var max = Math.Max(a, c);
            var p = Math.Exp((_injection == 1 ? c : a) - max) / (Math.Exp(a - max) + Math.Exp(c - max));
            best = Math.Max(best, p);
        }
        return best;
    }
}

/// <summary>
/// The name detector: a DistilBERT model fine-tuned for named entities, through ONNX, with its WordPiece tokenizer. Tokens
/// labelled B-PER or I-PER are joined into names; a name counts when the mean confidence of its tokens is at least
/// <see cref="GuardrailOptions.NameConfidence"/> (PRD section 14). Names are replaced, never blocked on.
/// </summary>
public sealed class OnnxNameDetector(IOptions<GuardrailOptions> options) : OnnxModel(options.Value, options.Value.NamesModel), INameDetector
{
    private const int BatchSize = 8;
    private BertTokenizer? _tokenizer;
    private int _bPer = 1, _iPer = 2;
    private long _cls = 101, _sep = 102, _pad;
    private bool _typeIds;

    protected override void LoadTokenizer()
    {
        _tokenizer = BertTokenizer.Create(System.IO.Path.Combine(Folder, "vocab.txt"),
            new BertOptions { LowerCaseBeforeTokenization = false, RemoveNonSpacingMarks = false });
        _bPer = LabelIndex(Folder, "B-PER", 1);
        _iPer = LabelIndex(Folder, "I-PER", 2);
        _cls = _tokenizer.ClassificationTokenId;
        _sep = _tokenizer.SeparatorTokenId;
        _pad = _tokenizer.PaddingTokenId;
    }

    protected override void Configure(InferenceSession session) => _typeIds = session.InputMetadata.ContainsKey("token_type_ids");

    protected override void Warm(InferenceSession session)
    {
        using var run = new RunOptions();
        Find(session, run, ["Jana Novak wrote to the support team."]);
    }

    public Task<IReadOnlyList<NameSpan>[]> FindAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        texts.All(string.IsNullOrWhiteSpace)
            ? Task.FromResult(texts.Select(_ => (IReadOnlyList<NameSpan>)[]).ToArray())
            : RunAsync((session, run) => Find(session, run, texts), ct);

    private IReadOnlyList<NameSpan>[] Find(InferenceSession session, RunOptions run, IReadOnlyList<string> texts)
    {
        // whitespace and control characters become spaces, so offsets into the tokenised text are offsets into the original
        var tokens = texts.Select(t => _tokenizer!.EncodeToTokens(Clean(t), out _)).ToList();
        var size = Options.WindowTokens - 2;
        var windows = new List<(int Text, int Start, int Length)>();
        for (var t = 0; t < tokens.Count; t++)
            foreach (var (start, length) in Windows(tokens[t].Count, size, Options.WindowOverlap))
                windows.Add((t, start, length));
        if (windows.Count > Options.MaxNameWindows) throw new GuardrailUnavailableException("input_too_long");

        // per token: the label probabilities of the window where the token is furthest from an edge
        var best = tokens.Select(t => new (float[]? Probs, int Margin)[t.Count]).ToArray();
        for (var first = 0; first < windows.Count; first += BatchSize)
        {
            var batch = windows.Skip(first).Take(BatchSize).ToList();
            var (ids, mask) = Batch(batch.Select(w => tokens[w.Text].Skip(w.Start).Take(w.Length).Select(x => x.Id).ToArray()).ToList(), _cls, _sep, _pad);
            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("input_ids", ids), NamedOnnxValue.CreateFromTensor("attention_mask", mask) };
            if (_typeIds) inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(ids.Dimensions)));
            using var results = session.Run(inputs, session.OutputNames, run);
            var logits = results[0].AsTensor<float>();
            var labels = logits.Dimensions[2];
            for (var b = 0; b < batch.Count; b++)
            {
                var (text, start, length) = batch[b];
                for (var i = 0; i < length; i++)
                {
                    var margin = Math.Min(i, length - 1 - i);
                    if (best[text][start + i].Probs is not null && best[text][start + i].Margin >= margin) continue;
                    var probs = new float[labels];
                    var max = float.MinValue;
                    for (var l = 0; l < labels; l++) max = Math.Max(max, logits[b, i + 1, l]);
                    var sum = 0f;
                    for (var l = 0; l < labels; l++) sum += probs[l] = MathF.Exp(logits[b, i + 1, l] - max);
                    for (var l = 0; l < labels; l++) probs[l] /= sum;
                    best[text][start + i] = (probs, margin);
                }
            }
        }
        return tokens.Select((t, i) => (IReadOnlyList<NameSpan>)Names(t, best[i])).ToArray();
    }

    /// <summary>Joins person tokens into names. A word takes the label of its first piece; its other pieces ("##...") follow it.</summary>
    private List<NameSpan> Names(IReadOnlyList<EncodedToken> tokens, (float[]? Probs, int Margin)[] probs)
    {
        var names = new List<NameSpan>();
        int start = -1, end = -1;
        double scoreSum = 0;
        var pieces = 0;
        void Close()
        {
            if (start >= 0 && scoreSum / pieces >= Options.NameConfidence) names.Add(new NameSpan(start, end, scoreSum / pieces));
            start = -1;
            scoreSum = 0;
            pieces = 0;
        }
        var wordLabel = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var p = probs[i].Probs!;
            var continuation = tokens[i].Value.StartsWith("##", StringComparison.Ordinal);
            if (!continuation) wordLabel = ArgMax(p);
            var isPerson = wordLabel == _bPer || wordLabel == _iPer;
            if (!isPerson) { Close(); continue; }
            if (!continuation && wordLabel == _bPer) Close();
            if (start < 0) start = tokens[i].Offset.Start.Value;
            end = tokens[i].Offset.End.Value;
            scoreSum += p[_bPer] + p[_iPer];
            pieces++;
        }
        Close();
        return names;
    }

    private static int ArgMax(float[] p)
    {
        var best = 0;
        for (var i = 1; i < p.Length; i++) if (p[i] > p[best]) best = i;
        return best;
    }

    private static string Clean(string text) =>
        string.Create(text.Length, text, (span, t) =>
        {
            for (var i = 0; i < t.Length; i++) span[i] = char.IsControl(t[i]) || char.IsWhiteSpace(t[i]) ? ' ' : t[i];
        });
}

/// <summary>Loads the configured models at start-up, off the request path. Readiness waits for it (PRD section 14).</summary>
public sealed class GuardrailModelLoader(IInjectionScorer scorer, INameDetector names, ILogger<GuardrailModelLoader> logger) : BackgroundService
{
    private int _done;

    public bool Done => Volatile.Read(ref _done) == 1;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(() =>
    {
        foreach (var model in new object[] { scorer, names }.OfType<OnnxModel>())
        {
            if (!model.IsConfigured) { logger.LogWarning("Guardrail model {Type} is not configured: that check fails and its failure setting applies", model.GetType().Name); continue; }
            var started = Stopwatch.GetTimestamp();
            try
            {
                model.Load();
                logger.LogInformation("Guardrail model loaded in {Ms} ms: {Model}", (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, model.Describe);
            }
            catch (Exception ex)
            {
                logger.LogError("Guardrail model {Path} could not be loaded: {Error}. Fetch it with ml/fetch_models.py", model.Path, ex.Message);
            }
        }
        Volatile.Write(ref _done, 1);
    }, stoppingToken);
}
