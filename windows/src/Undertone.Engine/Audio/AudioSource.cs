using NAudio.Wave;

namespace Undertone.Engine.Audio;

/// <summary>
/// Somewhere audio comes from: a microphone, the computer's sound, or a
/// file (for tests). Samples arrive as mono floats between -1 and 1.
/// </summary>
public interface IAudioSource : IDisposable
{
    /// <summary>A name to show, such as the microphone's name.</summary>
    string Name { get; }

    /// <summary>Raised on an audio thread with mono samples and their sample rate.</summary>
    event Action<float[], int>? Samples;

    /// <summary>Raised if the source stops by itself, with the reason.</summary>
    event Action<string>? Stopped;

    void Start();
    void Stop();
}

/// <summary>Plays a WAV file as if it were a microphone. Used by the tests and the self-test.</summary>
public sealed class WavFileSource : IAudioSource
{
    private readonly string path;
    private readonly double speed;
    private readonly double trailingQuiet;
    private CancellationTokenSource? running;

    /// <param name="speed">1 plays in real time; 0 sends it all at once.</param>
    /// <param name="trailingQuiet">Seconds of quiet sent after the file, so the last phrase ends.</param>
    public WavFileSource(string path, double speed = 0, double trailingQuiet = 1.5)
    {
        this.path = path;
        this.speed = speed;
        this.trailingQuiet = trailingQuiet;
    }

    public string Name => Path.GetFileName(path);
    public event Action<float[], int>? Samples;
    public event Action<string>? Stopped;

    /// <summary>Finishes when the whole file (and the quiet after it) has been sent.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    public void Start()
    {
        running = new CancellationTokenSource();
        var token = running.Token;
        Completion = Task.Run(async () =>
        {
            try
            {
                using var reader = new WaveFileReader(path);
                var provider = reader.ToSampleProvider();
                var rate = provider.WaveFormat.SampleRate;
                var channels = provider.WaveFormat.Channels;
                var block = new float[rate / 10 * channels];
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var sent = 0.0;
                // Paced by a stopwatch rather than by fixed delays, which run slow on Windows.
                async Task Send(float[] mono)
                {
                    Samples?.Invoke(mono, rate);
                    sent += (double)mono.Length / rate;
                    if (speed <= 0) return;
                    var wait = sent / speed - clock.Elapsed.TotalSeconds;
                    if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), token);
                }

                int read;
                while (!token.IsCancellationRequested && (read = provider.Read(block)) > 0)
                    await Send(AudioMath.ToMono(block.AsSpan(0, read), channels));
                var quiet = (int)(trailingQuiet * 10);
                for (var i = 0; i < quiet && !token.IsCancellationRequested; i++)
                    await Send(new float[rate / 10]);
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
            catch (Exception e)
            {
                Stopped?.Invoke(e.Message);
            }
        }, CancellationToken.None);
    }

    public void Stop() => running?.Cancel();

    public void Dispose()
    {
        Stop();
        running?.Dispose();
    }
}

public static class AudioMath
{
    /// <summary>Averages interleaved channels into one.</summary>
    public static float[] ToMono(ReadOnlySpan<float> interleaved, int channels)
    {
        if (channels <= 1) return interleaved.ToArray();
        var frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++) sum += interleaved[i * channels + c];
            mono[i] = sum / channels;
        }
        return mono;
    }
}

/// <summary>Saves 16-bit mono audio to a WAV file, for the "Save audio" setting.</summary>
public sealed class WavWriter : IDisposable
{
    private readonly WaveFileWriter writer;
    private readonly object gate = new();
    private bool closed;

    public WavWriter(string path, int sampleRate)
    {
        writer = new WaveFileWriter(path, new WaveFormat(sampleRate, 16, 1));
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
            bytes[2 * i] = (byte)value;
            bytes[2 * i + 1] = (byte)(value >> 8);
        }
        lock (gate)
        {
            if (!closed) writer.Write(bytes, 0, bytes.Length);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            writer.Dispose();
        }
    }
}
