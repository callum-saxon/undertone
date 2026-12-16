using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Undertone.Core;
using Undertone.Engine.Storage;

namespace Undertone.Engine.AI;

/// <summary>
/// Runs Undertone's own model: llama.cpp's llama-server, shipped beside the
/// app, started on this computer and reachable only from it (127.0.0.1).
/// It speaks the same OpenAI chat format as Ollama or LM Studio, so the rest
/// of the app talks to it like any local model server.
///
/// The server keeps the start of recent prompts (the company context) ready,
/// so after the first question of a meeting, later ones only need the new
/// part of the transcript read. Its reading of the context is also saved to
/// disk (see <see cref="SaveAsync"/>), so later meetings start from it in a
/// second instead of reading the context again, which takes minutes on a
/// laptop without a strong graphics card.
/// </summary>
public sealed class LocalModelServer : IAsyncDisposable, IPromptCache
{
    private readonly string executable;
    private readonly string modelPath;
    private readonly BuiltInModel model;
    private readonly string logFile;
    private readonly Lock gate = new();
    private Process? process;
    private Task? ready;
    private StreamWriter? log;
    private bool cpuOnly;
    /// <summary>Saved readings already in the running server's memory.</summary>
    private readonly HashSet<string> loaded = [];

    /// <param name="promptCacheFolder">Where readings of the context are saved; "cache" beside the model by default.</param>
    public LocalModelServer(string executable, string modelPath, BuiltInModel model, string? logFile = null, string? promptCacheFolder = null)
    {
        this.executable = executable;
        this.modelPath = modelPath;
        this.model = model;
        this.logFile = logFile ?? Path.Combine(AppPaths.LocalFolder, "local-model.log");
        PromptCacheFolder = promptCacheFolder ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(modelPath))!, "cache");
        Port = FreePort();
    }

    /// <summary>How many saved readings to keep (each is a few hundred MB).</summary>
    public const int SavedReadingsKept = 2;

    public string PromptCacheFolder { get; }

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";
    public string ModelId => model.Id;
    public bool IsRunning
    {
        get
        {
            lock (gate) return process is { HasExited: false };
        }
    }

    /// <summary>The llama-server shipped beside the app, if there is one.</summary>
    public static string? FindExecutable()
    {
        if (Environment.GetEnvironmentVariable("UNDERTONE_LLAMA_SERVER") is { Length: > 0 } custom && File.Exists(custom)) return custom;
        var name = OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
        var shipped = Path.Combine(AppContext.BaseDirectory, "llama", name);
        return File.Exists(shipped) ? shipped : null;
    }

    /// <summary>
    /// How the server stores what it has read. Full-size (f16) read the
    /// context about a third faster than half-size (q8_0) on an Intel Iris Xe
    /// laptop (measured 16 Dec 2026), but takes twice the memory: 4.8 GB for
    /// the standard model's 32K tokens. So full-size where there is room.
    /// </summary>
    public static string CacheTypeFor(BuiltInModel model, long memoryBytes) =>
        model.CacheType == "q8_0" && memoryBytes >= 20_000_000_000 ? "f16" : model.CacheType;

    private static long PhysicalMemory => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>The command-line options, kept here so they can be read and tested.</summary>
    public IReadOnlyList<string> Arguments(bool withoutGpu = false, long? memoryBytes = null)
    {
        var cacheType = CacheTypeFor(model, memoryBytes ?? PhysicalMemory);
        var args = new List<string>
        {
            "--model", modelPath,
            "--alias", model.Id,
            "--host", "127.0.0.1",
            "--port", Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--ctx-size", model.ContextTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            // One request at a time, so answers, explanations and notes all reuse the one
            // reading of the company context (an explanation is dropped when a question comes).
            "--parallel", "1",
            // Half-size memory for the context on computers with less memory (see CacheTypeFor).
            "--cache-type-k", cacheType, "--cache-type-v", cacheType,
            // Keeps the company context ready in memory between questions.
            "--cache-ram", "1024",
            // Lets the reading of the context be saved to disk and loaded again (SaveAsync, RestoreAsync).
            "--slot-save-path", PromptCacheFolder,
            "--no-webui",
        };
        if (withoutGpu) args.AddRange(["--device", "none"]);
        return args;
    }

    /// <summary>
    /// Starts the server (once) and waits until the model is loaded. Safe to
    /// call many times: later calls wait for the same start.
    /// </summary>
    public Task WaitReadyAsync(CancellationToken cancellationToken = default)
    {
        Task task;
        lock (gate)
        {
            if (ready is null || ready.IsFaulted || (ready.IsCompleted && process is not { HasExited: false }))
            {
                ready = StartAsync();
            }
            task = ready;
        }
        return task.WaitAsync(cancellationToken);
    }

    private async Task StartAsync()
    {
        try
        {
            await LaunchAndWaitAsync(cpuOnly).ConfigureAwait(false);
        }
        catch (LocalModelException) when (!cpuOnly)
        {
            // Some graphics drivers fail while the model loads; the processor alone always works.
            cpuOnly = true;
            Write("Trying again without the graphics card.");
            await LaunchAndWaitAsync(withoutGpu: true).ConfigureAwait(false);
        }
    }

    private async Task LaunchAndWaitAsync(bool withoutGpu)
    {
        Stop();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        foreach (var arg in Arguments(withoutGpu)) info.ArgumentList.Add(arg);

        Process started;
        lock (gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            log ??= new StreamWriter(new FileStream(logFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            Write($"Starting {model.Name} on port {Port}{(withoutGpu ? " (processor only)" : "")}.");
            try
            {
                Directory.CreateDirectory(PromptCacheFolder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Readings are then not saved; everything else works.
                Write($"Could not make {PromptCacheFolder}: {e.Message}");
            }
            try
            {
                started = Process.Start(info) ?? throw new LocalModelException("The model server did not start.");
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                throw new LocalModelException($"The model server could not start: {e.Message}");
            }
            process = started;
        }
        if (OperatingSystem.IsWindows()) ChildProcesses.EndWithThisApp(started);
        started.OutputDataReceived += (_, e) => Write(e.Data);
        started.ErrorDataReceived += (_, e) => Write(e.Data);
        started.BeginOutputReadLine();
        started.BeginErrorReadLine();

        // Loading 2.5 GB from disk takes seconds on an SSD and longer on a slow disk.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromMinutes(5))
        {
            if (started.HasExited)
            {
                throw new LocalModelException($"Undertone's AI model stopped while loading (code {started.ExitCode}). {Hint()}");
            }
            try
            {
                using var response = await http.GetAsync($"http://127.0.0.1:{Port}/health").ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    Write($"Ready after {clock.Elapsed.TotalSeconds:0.0} s.");
                    return;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // Not listening yet.
            }
            await Task.Delay(250).ConfigureAwait(false);
        }
        Stop();
        throw new LocalModelException("Undertone's AI model took more than five minutes to load. " + Hint());
    }

    private string Hint()
    {
        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var needed = model.Bytes + 2_500_000_000L;
        return memory > 0 && memory < needed
            ? $"This computer has {Downloads.SizeText(memory)} of memory and the model needs about {Downloads.SizeText(needed)}. Close other apps, or use Claude in Settings, under AI."
            : $"Details are in {logFile}.";
    }

    private void Write(string? line)
    {
        if (line is null) return;
        lock (gate)
        {
            try
            {
                log?.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
            }
            catch (ObjectDisposedException)
            {
                // Closing down.
            }
        }
    }

    private void Stop()
    {
        Process? old;
        lock (gate)
        {
            old = process;
            process = null;
            loaded.Clear();
        }
        if (old is null) return;
        try
        {
            if (!old.HasExited) old.Kill(entireProcessTree: true);
            old.WaitForExit(5_000);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
        old.Dispose();
    }

    // Saved readings of the company context

    /// <summary>
    /// Names the reading of a request's opening (the company context and the
    /// instructions, which come first in every request to this server), so a
    /// reading saved in one meeting is found again in the next while neither
    /// the context nor the model has changed.
    /// </summary>
    public string KeyFor(ChatRequest request) => PromptKey(model.Id, request);

    public static string PromptKey(string modelId, ChatRequest request)
    {
        var system = OpenAICompatibleApi.Body(request, stream: false)["messages"]![0]!["content"]!.GetValue<string>();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(modelId + "\n" + system));
        return "context-" + Convert.ToHexStringLower(hash)[..16];
    }

    private string FileFor(string key) => Path.Combine(PromptCacheFolder, key + ".bin");

    /// <summary>True when a reading with this key is saved on disk.</summary>
    public bool HasSaved(string key) => File.Exists(FileFor(key));

    /// <summary>
    /// Loads a saved reading into the running server. Returns true when the
    /// server now holds it (loaded now or earlier), false when there is none
    /// or it could not be loaded (the context is then read as usual).
    /// </summary>
    public async Task<bool> RestoreAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (loaded.Contains(key)) return true;
        }
        if (!HasSaved(key)) return false;
        var clock = Stopwatch.StartNew();
        if (!await SlotAsync("restore", key, cancellationToken).ConfigureAwait(false)) return false;
        lock (gate) loaded.Add(key);
        try
        {
            File.SetLastWriteTimeUtc(FileFor(key), DateTime.UtcNow);
        }
        catch (IOException)
        {
            // Only used to keep the newest readings.
        }
        Write($"Loaded the saved reading of the company context in {clock.Elapsed.TotalSeconds:0.0} s.");
        return true;
    }

    /// <summary>Saves the server's reading of the last prompt, and removes all but the newest few readings.</summary>
    public async Task SaveAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!await SlotAsync("save", key, cancellationToken).ConfigureAwait(false)) return;
        lock (gate) loaded.Add(key);
        Write("Saved the reading of the company context, so the next meeting starts from it.");
        try
        {
            var old = new DirectoryInfo(PromptCacheFolder).GetFiles("context-*.bin")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(SavedReadingsKept);
            foreach (var file in old) file.Delete();
        }
        catch (IOException)
        {
            // Tidied next time.
        }
    }

    private async Task<bool> SlotAsync(string action, string key, CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            using var content = new StringContent($"{{\"filename\":\"{key}.bin\"}}", Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"http://127.0.0.1:{Port}/slots/0?action={action}", content, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return true;
            Write($"Could not {action} the reading of the context: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)}");
        }
        catch (Exception e) when ((e is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            Write($"Could not {action} the reading of the context: {e.Message}");
        }
        return false;
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        lock (gate)
        {
            log?.Dispose();
            log = null;
        }
        return ValueTask.CompletedTask;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

public sealed class LocalModelException(string message) : Exception(message);

/// <summary>Saves and loads a model server's reading of a prompt's opening (see LocalModelServer).</summary>
public interface IPromptCache
{
    string KeyFor(ChatRequest request);
    Task<bool> RestoreAsync(string key, CancellationToken cancellationToken = default);
    Task SaveAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>
/// Ties child processes to this app with a Windows job object, so the model
/// server always closes with Undertone, even if Undertone is ended abruptly.
/// </summary>
internal static class ChildProcesses
{
    private static readonly Lazy<IntPtr> Job = new(Create);

    public static void EndWithThisApp(Process child)
    {
        if (!OperatingSystem.IsWindows() || Job.Value == IntPtr.Zero) return;
        try
        {
            AssignProcessToJobObject(Job.Value, child.Handle);
        }
        catch (Exception)
        {
            // Without the job the server is still stopped when the app quits normally.
        }
    }

    private static IntPtr Create()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new ExtendedLimitInformation { BasicLimitInformation = new BasicLimitInformation { LimitFlags = KillOnJobClose } };
        var size = Marshal.SizeOf<ExtendedLimitInformation>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, pointer, false);
            SetInformationJobObject(job, ExtendedLimitInformationClass, pointer, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
        return job;
    }

    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
