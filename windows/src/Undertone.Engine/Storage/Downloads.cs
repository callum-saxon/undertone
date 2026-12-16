using System.Net;
using System.Net.Http.Headers;

namespace Undertone.Engine.Storage;

/// <summary>
/// Fetches the model files Undertone runs on this computer (speech, voices,
/// its own AI). A broken download is resumed next time, and a file only
/// counts as there when it has exactly the expected size.
/// </summary>
public static class Downloads
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static bool IsComplete(string path, long bytes)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length == bytes;
    }

    /// <summary>"190 MB" or "2.5 GB".</summary>
    public static string SizeText(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0} MB";

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="path"/> unless it is
    /// already there. <paramref name="what"/> names the file in messages ("the
    /// speech model"). <paramref name="progress"/> gets 0 to 1.
    /// </summary>
    public static async Task<string> FetchAsync(Uri url, long bytes, string path, string what,
        IProgress<double>? progress = null, HttpClient? http = null, CancellationToken cancellationToken = default)
    {
        if (IsComplete(path, bytes))
        {
            progress?.Report(1);
            return path;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have >= bytes)
        {
            File.Delete(part);
            have = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        HttpResponseMessage response;
        try
        {
            response = await (http ?? Http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new IOException($"Could not download {what}: {e.Message} Check the internet connection and try again.", e);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new IOException($"Could not download {what} (the server said {(int)response.StatusCode}). Try again later.");
            }
            // The server may ignore the request to resume; then start again.
            if (have > 0 && response.StatusCode != HttpStatusCode.PartialContent) have = 0;

            await using var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[1 << 16];
            long done = have;
            long reported = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                done += read;
                if (done - reported >= 1 << 20)
                {
                    reported = done;
                    progress?.Report(Math.Min(0.999, (double)done / bytes));
                }
            }
        }

        var length = new FileInfo(part).Length;
        if (length != bytes)
        {
            throw new IOException($"The download of {what} stopped early ({SizeText(length)} of {SizeText(bytes)}). Try again to carry on from there.");
        }
        File.Move(part, path, overwrite: true);
        progress?.Report(1);
        return path;
    }
}
