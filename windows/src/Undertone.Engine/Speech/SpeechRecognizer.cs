using System.Threading.Channels;
using Whisper.net;

namespace Undertone.Engine.Speech;

/// <summary>Text the speech model heard, with times in seconds from the start of the chunk.</summary>
public sealed record RecognizedText(string Text, double Start, double End, float Probability);

/// <summary>Turns a chunk of 16 kHz mono audio into text.</summary>
public interface ISpeechRecognizer : IAsyncDisposable
{
    string Name { get; }
    Task<IReadOnlyList<RecognizedText>> RecognizeAsync(float[] samples, CancellationToken cancellationToken = default);
}

/// <summary>whisper.cpp (through Whisper.net), running on this computer's processor.</summary>
public sealed class WhisperRecognizer : ISpeechRecognizer
{
    private readonly WhisperFactory factory;
    private readonly WhisperProcessor processor;

    private WhisperRecognizer(string name, WhisperFactory factory, WhisperProcessor processor)
    {
        Name = name;
        this.factory = factory;
        this.processor = processor;
    }

    public string Name { get; }

    /// <summary>Loads a model file. Takes a second or two; call it off the UI thread.</summary>
    public static WhisperRecognizer Load(string modelPath, string language, string prompt, string name = "Whisper", int? threads = null)
    {
        var factory = WhisperFactory.FromPath(modelPath);
        try
        {
            var builder = factory.CreateBuilder()
                .WithLanguage(language)
                .WithThreads(threads ?? Math.Clamp(Environment.ProcessorCount - 2, 2, 8))
                // Each phrase stands alone: text from earlier phrases (maybe the
                // other person's) is not fed back in, which stops repeat loops.
                .WithNoContext()
                .WithProbabilities();
            if (!string.IsNullOrWhiteSpace(prompt)) builder = builder.WithPrompt(prompt);
            return new WhisperRecognizer(name, factory, builder.Build());
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    /// <summary>Which processor build whisper.cpp loaded, for the self-test report.</summary>
    public static string? RuntimeInfo()
    {
        try
        {
            return WhisperFactory.GetRuntimeInfo();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<RecognizedText>> RecognizeAsync(float[] samples, CancellationToken cancellationToken = default)
    {
        var found = new List<RecognizedText>();
        await foreach (var segment in processor.ProcessAsync(samples, cancellationToken))
        {
            found.Add(new RecognizedText(segment.Text, segment.Start.TotalSeconds, segment.End.TotalSeconds, segment.Probability));
        }
        return found;
    }

    public async ValueTask DisposeAsync()
    {
        await processor.DisposeAsync();
        factory.Dispose();
    }
}

/// <summary>
/// Runs the speech model on one phrase at a time, in the order they ended,
/// for every channel. One model in memory serves your microphone and the
/// call audio, and the two never fight over the processor.
/// </summary>
public sealed class SpeechWorker : IAsyncDisposable
{
    private sealed record Job(SpeechChunk? Chunk, Action<SpeechChunk, IReadOnlyList<RecognizedText>>? Done, TaskCompletionSource? Barrier);

    private readonly ISpeechRecognizer recognizer;
    private readonly Channel<Job> queue = Channel.CreateUnbounded<Job>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource stopping = new();
    private readonly Task loop;
    private readonly object gate = new();
    private double waitingSeconds;
    private bool warnedBehind;
    private bool failed;

    public SpeechWorker(ISpeechRecognizer recognizer)
    {
        this.recognizer = recognizer;
        loop = Task.Run(RunAsync);
    }

    public string ModelName => recognizer.Name;

    /// <summary>Seconds of speech waiting to be transcribed.</summary>
    public double BacklogSeconds
    {
        get
        {
            lock (gate) return waitingSeconds;
        }
    }

    /// <summary>Raised once if the model falls more than 45 s behind.</summary>
    public event Action? FallingBehind;

    /// <summary>Raised once if the model stops working.</summary>
    public event Action<string>? Failed;

    public void Enqueue(SpeechChunk chunk, Action<SpeechChunk, IReadOnlyList<RecognizedText>> done)
    {
        bool warn;
        lock (gate)
        {
            waitingSeconds += chunk.Duration;
            warn = waitingSeconds > 45 && !warnedBehind;
            if (warn) warnedBehind = true;
        }
        queue.Writer.TryWrite(new Job(chunk, done, null));
        if (warn) FallingBehind?.Invoke();
    }

    /// <summary>Waits until everything queued so far is transcribed (or the time runs out).</summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(new Job(null, null, barrier))) return;
        await Task.WhenAny(barrier.Task, Task.Delay(timeout));
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(stopping.Token))
            {
                if (job.Barrier is not null)
                {
                    job.Barrier.TrySetResult();
                    continue;
                }
                var chunk = job.Chunk!;
                IReadOnlyList<RecognizedText> found = [];
                if (!failed)
                {
                    try
                    {
                        found = await recognizer.RecognizeAsync(chunk.Samples, stopping.Token);
                    }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        failed = true;
                        Failed?.Invoke(e.Message);
                    }
                }
                lock (gate) waitingSeconds = Math.Max(0, waitingSeconds - chunk.Duration);
                if (found.Count > 0) job.Done!(chunk, found);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await stopping.CancelAsync();
        try
        {
            await loop;
        }
        catch (Exception)
        {
            // Already reported through Failed.
        }
        await recognizer.DisposeAsync();
        stopping.Dispose();
    }
}
