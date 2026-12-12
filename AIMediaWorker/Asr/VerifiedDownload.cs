using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace AIMediaWorker.Asr;

// Size and SHA-256 come from GitHub release asset digests or the pinned HF LFS pointer.
internal sealed record VerifiedDownload(string Url, long Size, string Sha256, string? Architecture = null)
{
    internal async Task<bool> MatchesAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != Size) return false;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
        if (!Convert.ToHexString(digest).Equals(Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        if (Architecture is null) return true;
        try { return CrispAsrModelFormat.ReadArchitecture(path) == Architecture; }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { return false; }
    }

    internal async Task FetchAsync(HttpClient http, string destination, string stage, string name,
        double start, double end, IProgress<AsrInstallationProgress>? progress, CancellationToken token)
    {
        var partial = destination + "." + Sha256[..16] + ".download";
        progress?.Report(new(stage, name, start));
        var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (offset > Size) offset = 0;
        if (offset < Size)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            var idle = TimeSpan.FromSeconds(60);
            timeout.CancelAfter(idle);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Url);
                if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
                {
                    File.Delete(partial);
                    await FetchAsync(http, destination, stage, name, start, end, progress, token).ConfigureAwait(false);
                    return;
                }
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == HttpStatusCode.OK) offset = 0;
                else if (response.StatusCode != HttpStatusCode.PartialContent ||
                    response.Content.Headers.ContentRange is not { Unit: "bytes" } range ||
                    range.From != offset || range.To != Size - 1 || range.Length != Size)
                    throw new InvalidDataException($"Unexpected range for {name}.");
                if (response.Content.Headers.ContentLength is long length && length != Size - offset)
                    throw new InvalidDataException($"Unexpected size for {name}.");

                await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await using var output = new FileStream(partial, offset > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[1024 * 1024];
                var timer = Stopwatch.StartNew();
                while (true)
                {
                    timeout.CancelAfter(idle);
                    var read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read == 0) break;
                    if (offset + read > Size) throw new InvalidDataException($"Oversized download for {name}.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    offset += read;
                    if (timer.ElapsedMilliseconds < 400) continue;
                    timer.Restart();
                    progress?.Report(new(stage, name, start + (end - start) * offset / Size, offset, Size));
                }
                if (offset != Size) throw new EndOfStreamException($"Incomplete download for {name}.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"Download stalled for {name}.");
            }
        }

        if (!await MatchesAsync(partial, token).ConfigureAwait(false))
        {
            File.Delete(partial);
            throw new InvalidDataException($"SHA-256 or GGUF verification failed for {name}.");
        }
        token.ThrowIfCancellationRequested();
        File.Move(partial, destination, overwrite: true);
        progress?.Report(new(stage, name, end, Size, Size));
    }
}
