using NAudio.CoreAudioApi;
using NAudio.Wave;
using Undertone.Engine.Audio;

namespace Undertone.Desktop.Platform;

/// <summary>A microphone, or the computer's sound, through Windows audio (WASAPI, shared mode).</summary>
internal sealed class WasapiSource : IAudioSource
{
    private readonly Func<WasapiRecorder> create;
    private WasapiRecorder? recorder;
    private volatile bool stopping;

    private WasapiSource(string name, Func<WasapiRecorder> create)
    {
        Name = name;
        this.create = create;
    }

    public string Name { get; }
    public event Action<float[], int>? Samples;
    public event Action<string>? Stopped;

    /// <summary>
    /// The microphone with this id. With no id (or if it is unplugged), the
    /// default microphone, following Windows if the default changes.
    /// </summary>
    public static WasapiSource Microphone(string? deviceId)
    {
        if (!string.IsNullOrEmpty(deviceId) && AudioDevices.FindMicrophone(deviceId) is { } chosen && chosen.ID == deviceId)
        {
            return new WasapiSource(chosen.FriendlyName, () => new WasapiRecorderBuilder().WithDevice(chosen).Build());
        }
        var name = AudioDevices.DefaultMicrophoneName()
            ?? throw new InvalidOperationException("No microphone was found. Plug one in, or check Windows Settings, System, Sound, Input.");
        return new WasapiSource(name, () => new WasapiRecorderBuilder().WithDefaultDeviceStreamRouting().Build());
    }

    /// <summary>Everything the computer plays: the other people on the call.</summary>
    public static WasapiSource ComputerSound() =>
        new("Computer sound", () => new WasapiRecorderBuilder().WithLoopbackCapture().Build());

    public void Start()
    {
        stopping = false;
        var r = create();
        var format = r.WaveFormat;
        r.DataAvailable += (buffer, flags, _, _) =>
        {
            if (buffer.IsEmpty) return;
            var mono = (flags & AudioClientBufferFlags.Silent) != 0
                ? new float[buffer.Length / Math.Max(1, format.BlockAlign)]
                : ToMono(buffer, format);
            if (mono.Length > 0) Samples?.Invoke(mono, format.SampleRate);
        };
        r.RecordingStopped += (_, e) =>
        {
            if (!stopping) Stopped?.Invoke(e.Exception?.Message ?? "the device went away.");
        };
        try
        {
            r.StartRecording();
        }
        catch
        {
            r.Dispose();
            throw;
        }
        recorder = r;
    }

    public void Stop()
    {
        stopping = true;
        try
        {
            recorder?.StopRecording();
        }
        catch (Exception)
        {
            // Already stopped.
        }
    }

    public void Dispose()
    {
        Stop();
        recorder?.Dispose();
        recorder = null;
    }

    /// <summary>Any of the formats Windows hands out, as mono floats.</summary>
    internal static float[] ToMono(ReadOnlySpan<byte> bytes, WaveFormat format)
    {
        var channels = Math.Max(1, format.Channels);
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || (format is WaveFormatExtensible extensible && extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        var bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample == 0) return [];
        var frames = bytes.Length / (bytesPerSample * channels);
        var mono = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var at = (i * channels + c) * bytesPerSample;
                sum += (isFloat, bytesPerSample) switch
                {
                    (true, 4) => BitConverter.ToSingle(bytes.Slice(at, 4)),
                    (true, 8) => (float)BitConverter.ToDouble(bytes.Slice(at, 8)),
                    (false, 2) => BitConverter.ToInt16(bytes.Slice(at, 2)) / 32768f,
                    (false, 3) => ((bytes[at] << 8) | (bytes[at + 1] << 16) | (bytes[at + 2] << 24)) / 2147483648f,
                    (false, 4) => BitConverter.ToInt32(bytes.Slice(at, 4)) / 2147483648f,
                    _ => 0,
                };
            }
            mono[i] = sum / channels;
        }
        return mono;
    }
}

/// <summary>The microphones Windows knows about.</summary>
internal static class AudioDevices
{
    public sealed record Device(string Id, string Name);

    public static List<Device> Microphones()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .Select(d => new Device(d.ID, d.FriendlyName)).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    public static string? DefaultMicrophoneName()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var device) ? device.FriendlyName : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool HasSpeakers()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static MMDevice? FindMicrophone(string? id)
    {
        var enumerator = new MMDeviceEnumerator();
        if (!string.IsNullOrEmpty(id))
        {
            try
            {
                var device = enumerator.GetDevice(id);
                if (device.State == DeviceState.Active) return device;
            }
            catch (Exception)
            {
                // Unplugged: use the default one.
            }
        }
        return enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var fallback) ? fallback : null;
    }
}
