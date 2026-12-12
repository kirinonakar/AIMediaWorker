using System.Net;

namespace AIMediaWorker.Media;

/// <summary>Downloads authenticated remote media to an owned temporary file for ASR.</summary>
public sealed class RemoteMediaDownloadService
{
    public async Task<string> DownloadAsync(
        string source,
        IReadOnlyDictionary<string, string> headers,
        string? proxy,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        HttpClientHandler? httpHandler = null)
    {
        using var client = CreateClient(headers, proxy, httpHandler);
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        var idle = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 300));
        using var response = await SendAsync(client, request, idle, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var extension = Path.GetExtension(new Uri(source).AbsolutePath);
        if (extension.Length is 0 or > 12 || extension.Any(character => !char.IsLetterOrDigit(character) && character != '.')) extension = ".media";
        var path = Path.Combine(Path.GetTempPath(), $"aimw-asr-{Guid.NewGuid():N}{extension}");
        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await CopyAsync(input, output, idle, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
    }

    internal static HttpClient CreateClient(IReadOnlyDictionary<string, string> headers, string? proxy,
        HttpClientHandler? httpHandler)
    {
        var handler = httpHandler ?? new HttpClientHandler();
        handler.AllowAutoRedirect = false;
        handler.AutomaticDecompression = DecompressionMethods.None;
        if (Uri.TryCreate(proxy, UriKind.Absolute, out var proxyUri))
        {
            handler.Proxy = new WebProxy(proxyUri);
            handler.UseProxy = true;
        }
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        foreach (var header in headers) client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        return client;
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request,
        TimeSpan idle, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(idle);
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Remote media did not return headers.");
        }
    }

    internal static async Task CopyAsync(Stream input, Stream output, TimeSpan idle, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[128 * 1024];
        while (true)
        {
            timeout.CancelAfter(idle);
            int read;
            try { read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Remote media stopped sending data.");
            }
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            // A paused player can block FFmpeg's pipe. Only time out the upstream read.
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }
}
