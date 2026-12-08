using System.Formats.Tar;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;

namespace AIMediaWorker.Asr;

public sealed record AsrInstallationProgress(string Stage, string Message, double? Progress = null, long DownloadedBytes = 0, long TotalBytes = 0);

public sealed class AsrInstallationService
{
    // The ASR model list (Qwen3-ASR, Cohere Transcribe 2 and Nano) lives in
    // AsrModelCatalog. Every entry is a single GGUF that CrispASR opens through
    // its session ABI; the similarly named ggml-org Qwen3 file is a llama.cpp
    // qwen3vl + mmproj pair and cannot be consumed by CrispASR.
    private const string AlignerModelUrl = "https://huggingface.co/cstr/qwen3-forced-aligner-0.6b-GGUF/resolve/main/qwen3-forced-aligner-0.6b-q8_0.gguf?download=true";

    // Hy-MT3 1.8B Q8_0 is the translation chat LLM loaded by the in-process
    // CrispASR chat API for the CrispASR translation mode.
    public const string TranslationModelUrl = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q8_0.gguf?download=true";

    // The pinned CrispASR release. The archive contains the complete bin folder,
    // including the CUDA and ggml DLLs required by crispasr.dll.
    public const string CrispAsrVersion = "0.8.57";
    private const string CrispAsrArchiveUrl = $"https://github.com/CrispStrobe/CrispASR/releases/download/v{CrispAsrVersion}/libcrispasr-windows-x86_64-cuda.tar.gz";
    private const string CrispAsrVersionFileName = "crispasr-version.txt";
    // A runtime that is loaded by this process cannot be replaced, so the new
    // files wait here until the next start applies them.
    private const string CrispAsrStagingFolderName = "crispasr-staging";

    // Gyan's Windows build is linked from ffmpeg.org's Windows download page.
    // The ZIP is used so extraction does not require a third-party 7-Zip install.
    private const string FfmpegArchiveUrl = "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.0.1-essentials_build.zip";

    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly string _modelsDirectory;
    private readonly HttpClient _http;

    /// <summary>The asr-worker folder the runtime, FFmpeg, and models are installed into.</summary>
    public string WorkerDirectory { get; }

    public AsrInstallationService(string? workerDirectory = null, HttpClient? httpClient = null)
    {
        WorkerDirectory = Path.GetFullPath(workerDirectory ?? AsrRuntimePaths.WorkerDirectory);
        _modelsDirectory = Path.Combine(WorkerDirectory, "models");
        _http = httpClient ?? SharedHttp;
    }

    public async Task InstallAsync(IProgress<AsrInstallationProgress>? progress = null, CancellationToken cancellationToken = default,
                                   string? modelId = null)
    {
        Directory.CreateDirectory(WorkerDirectory);

        // Keep an outdated runtime in sync with the models the installer writes;
        // older builds cannot open the newer backends.
        var runtimeDirectory = Path.Combine(WorkerDirectory, "crispasr");
        var runtimeOutdated = IsCrispAsrUpgradeAvailable(runtimeDirectory);
        var runtimeApplied = await EnsureCrispAsrAsync(0.0, 0.20, progress, cancellationToken, force: runtimeOutdated).ConfigureAwait(false);
        if (runtimeApplied) progress?.Report(new("runtime-complete", "CrispASR", 0.20));

        await EnsureFfmpegAsync(0.20, 0.30, progress, cancellationToken).ConfigureAwait(false);
        progress?.Report(new("requirements-complete", "FFmpeg", 0.30));

        Directory.CreateDirectory(_modelsDirectory);
        var model = AsrModelCatalog.Resolve(modelId);
        var modelRangeEnd = model.UsesQwen3Aligner ? 0.55 : 0.60;
        await DownloadModelAsync("asr", model.DownloadUrl, model.FileName, 0.30, modelRangeEnd, progress, cancellationToken,
            CrispAsrModelFormat.IsSupportedAsrModel).ConfigureAwait(false);
        var translationRangeStart = modelRangeEnd;
        if (model.UsesQwen3Aligner)
        {
            await DownloadModelAsync("aligner", AlignerModelUrl, AsrRuntimePaths.AlignerModelFileName, modelRangeEnd, 0.70, progress, cancellationToken).ConfigureAwait(false);
            translationRangeStart = 0.70;
        }
        // The CrispASR translation engine needs Hy-MT3 on disk; existing
        // components are skipped so reinstall only fetches what is missing.
        await DownloadModelAsync("translation", TranslationModelUrl, AsrRuntimePaths.TranslationModelFileName,
            translationRangeStart, 1.0, progress, cancellationToken).ConfigureAwait(false);
        progress?.Report(new("complete", _modelsDirectory, 1.0));
    }

    /// <summary>
    /// Reinstalls the CrispASR native runtime from the pinned release so an
    /// older installation is brought up to the current version.
    /// </summary>
    public async Task UpgradeCrispAsrAsync(IProgress<AsrInstallationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(WorkerDirectory);
        var applied = await EnsureCrispAsrAsync(0.0, 0.95, progress, cancellationToken, force: true).ConfigureAwait(false);
        if (applied) progress?.Report(new("upgrade-complete", CrispAsrVersion, 1.0));
    }

    /// <summary>
    /// Ensures the pinned CrispASR runtime is on disk. Returns false when the
    /// runtime is loaded and the update was staged for the next application start.
    /// </summary>
    private async Task<bool> EnsureCrispAsrAsync(double rangeStart, double rangeEnd,
                                                 IProgress<AsrInstallationProgress>? progress,
                                                 CancellationToken cancellationToken, bool force)
    {
        var runtimeDirectory = Path.Combine(WorkerDirectory, "crispasr");
        var library = Path.Combine(runtimeDirectory, "crispasr.dll");
        if (!force && IsNonEmptyFile(library))
        {
            progress?.Report(new("runtime-skipped", "CrispASR", rangeEnd));
            return true;
        }

        var archivePath = Path.Combine(WorkerDirectory, $".crispasr-{Guid.NewGuid():N}.tar.gz");
        var extractionDirectory = Path.Combine(WorkerDirectory, $".crispasr-extract-{Guid.NewGuid():N}");
        var stagingDirectory = Path.Combine(WorkerDirectory, CrispAsrStagingFolderName);
        try
        {
            await DownloadArchiveAsync(force ? "runtime-upgrade" : "runtime", "CrispASR", CrispAsrArchiveUrl, archivePath,
                rangeStart, rangeEnd, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            Directory.CreateDirectory(extractionDirectory);
            await Task.Run(() => ExtractTarGZip(archivePath, extractionDirectory), cancellationToken).ConfigureAwait(false);
            if (FindFile(extractionDirectory, "crispasr.dll") is null)
                throw new InvalidOperationException("The downloaded CrispASR archive did not contain crispasr.dll.");

            if (CanReplaceCrispAsrFiles(runtimeDirectory))
            {
                try
                {
                    await Task.Run(() => InstallCrispAsrFiles(extractionDirectory, runtimeDirectory), cancellationToken).ConfigureAwait(false);
                    if (!IsNonEmptyFile(library))
                        throw new InvalidOperationException("The downloaded CrispASR archive did not contain crispasr.dll.");

                    WriteCrispAsrVersionMarker(runtimeDirectory);
                    TryDeleteDirectory(stagingDirectory);
                    return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A dependency of the runtime is still loaded; stage instead.
                }
            }

            // Speech recognition is holding crispasr.dll. Stage the complete
            // runtime instead of partially overwriting the one in use.
            TryDeleteDirectory(stagingDirectory);
            await Task.Run(() => InstallCrispAsrFiles(extractionDirectory, stagingDirectory), cancellationToken).ConfigureAwait(false);
            WriteCrispAsrVersionMarker(stagingDirectory);
            progress?.Report(new("runtime-pending", CrispAsrVersion, rangeEnd));
            return false;
        }
        finally
        {
            TryDeleteFile(archivePath);
            TryDeleteDirectory(extractionDirectory);
        }
    }

    private async Task EnsureFfmpegAsync(double rangeStart, double rangeEnd,
                                         IProgress<AsrInstallationProgress>? progress,
                                         CancellationToken cancellationToken)
    {
        var existingPath = FindInstalledFfmpegPath(WorkerDirectory) ?? FindFfmpegOnPath();
        if (existingPath is not null)
        {
            progress?.Report(new("requirements-skipped", "FFmpeg", rangeEnd));
            return;
        }

        var archivePath = Path.Combine(WorkerDirectory, $".ffmpeg-{Guid.NewGuid():N}.zip");
        var extractionDirectory = Path.Combine(WorkerDirectory, $".ffmpeg-extract-{Guid.NewGuid():N}");
        var ffmpegDirectory = Path.Combine(WorkerDirectory, "ffmpeg");
        try
        {
            await DownloadArchiveAsync("requirements", "FFmpeg", FfmpegArchiveUrl, archivePath,
                rangeStart, rangeEnd, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            Directory.CreateDirectory(extractionDirectory);
            ZipFile.ExtractToDirectory(archivePath, extractionDirectory, overwriteFiles: true);
            InstallFfmpegFiles(extractionDirectory, ffmpegDirectory);

            if (!IsNonEmptyFile(Path.Combine(ffmpegDirectory, "ffmpeg.exe")))
                throw new InvalidOperationException("The downloaded FFmpeg archive did not contain ffmpeg.exe.");
        }
        finally
        {
            TryDeleteFile(archivePath);
            TryDeleteDirectory(extractionDirectory);
        }
    }

    private async Task DownloadArchiveAsync(string stage, string displayName, string url, string destination,
                                             double rangeStart, double rangeEnd,
                                             IProgress<AsrInstallationProgress>? progress,
                                             CancellationToken cancellationToken)
    {
        await DownloadFileAsync(stage, displayName, url, destination, rangeStart, rangeEnd, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(string stage, string displayName, string url, string destination,
                                         double rangeStart, double rangeEnd,
                                         IProgress<AsrInstallationProgress>? progress,
                                         CancellationToken cancellationToken)
    {
        var temporary = destination + ".download";
        try
        {
            progress?.Report(new(stage, displayName, rangeStart));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[1024 * 1024];
            long downloaded = 0;
            // Reporting every megabyte queues thousands of dispatcher updates and
            // freezes the settings window, so throttle to a few updates per second.
            var reportTimer = Stopwatch.StartNew();
            var reportedProgress = rangeStart;
            // The write handle must be closed before the rename: FileShare.None
            // keeps File.Move from renaming the temporary file otherwise.
            await using (var target = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    downloaded += read;
                    var fileProgress = total > 0 ? Math.Clamp((double)downloaded / total, 0, 1) : 0;
                    var overallProgress = rangeStart + (rangeEnd - rangeStart) * fileProgress;
                    if (overallProgress - reportedProgress < 0.005 || reportTimer.ElapsedMilliseconds < 400) continue;
                    reportedProgress = overallProgress;
                    reportTimer.Restart();
                    progress?.Report(new(stage, displayName, overallProgress, downloaded, total));
                }

                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (downloaded == 0) throw new InvalidOperationException($"The {displayName} download was empty.");
            File.Move(temporary, destination, overwrite: true);
            progress?.Report(new(stage, displayName, rangeEnd, downloaded, total));
        }
        finally
        {
            TryDeleteFile(temporary);
        }
    }

    private static void ExtractTarGZip(string archivePath, string destinationDirectory)
    {
        using var archive = File.OpenRead(archivePath);
        using var gzip = new GZipStream(archive, CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gzip, destinationDirectory, overwriteFiles: true);
    }

    private static void InstallCrispAsrFiles(string extractionDirectory, string runtimeDirectory)
    {
        var library = FindFile(extractionDirectory, "crispasr.dll")
            ?? throw new InvalidOperationException("The downloaded CrispASR archive did not contain crispasr.dll.");
        var sourceDirectory = Directory.GetParent(library)?.FullName ?? extractionDirectory;
        CopyDirectory(sourceDirectory, runtimeDirectory);
        CopyRuntimeNotices(Directory.GetParent(sourceDirectory)?.FullName ?? sourceDirectory, runtimeDirectory);
    }

    private static void InstallFfmpegFiles(string extractionDirectory, string ffmpegDirectory)
    {
        var executable = FindFile(extractionDirectory, "ffmpeg.exe")
            ?? throw new InvalidOperationException("The downloaded FFmpeg archive did not contain ffmpeg.exe.");
        var sourceDirectory = Directory.GetParent(executable)?.FullName ?? extractionDirectory;
        CopyDirectory(sourceDirectory, ffmpegDirectory);
        CopyRuntimeNotices(Directory.GetParent(sourceDirectory)?.FullName ?? sourceDirectory, ffmpegDirectory);
    }

    private static string? FindFile(string rootDirectory, string fileName) =>
        Directory.EnumerateFiles(rootDirectory, "*", SearchOption.AllDirectories)
            .FirstOrDefault(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase));

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, sourceFile);
            var destinationFile = Path.Combine(destinationDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            File.Copy(sourceFile, destinationFile, overwrite: true);
        }
    }

    private static void CopyRuntimeNotices(string packageDirectory, string destinationDirectory)
    {
        if (!Directory.Exists(packageDirectory)) return;

        foreach (var sourceFile in Directory.EnumerateFiles(packageDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(sourceFile);
            if (!name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("THIRD_PARTY", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("README", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(sourceFile, Path.Combine(destinationDirectory, name), overwrite: true);
        }
    }

    private async Task DownloadModelAsync(string stage, string url, string fileName, double rangeStart, double rangeEnd,
                                          IProgress<AsrInstallationProgress>? progress, CancellationToken cancellationToken,
                                          Func<string, bool>? existingFileValidator = null)
    {
        var destination = Path.Combine(_modelsDirectory, fileName);
        if (IsNonEmptyFile(destination) &&
            (existingFileValidator is null || existingFileValidator(destination)))
        {
            progress?.Report(new($"{stage}-skipped", fileName, rangeEnd));
            return;
        }

        var temporary = destination + ".download";
        try
        {
            progress?.Report(new(stage, fileName, rangeStart));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[1024 * 1024];
            long downloaded = 0;
            var reportTimer = Stopwatch.StartNew();
            var reportedProgress = rangeStart;
            await using (var target = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    downloaded += read;
                    var fileProgress = total > 0 ? Math.Clamp((double)downloaded / total, 0, 1) : 0;
                    var overallProgress = rangeStart + (rangeEnd - rangeStart) * fileProgress;
                    if (overallProgress - reportedProgress < 0.005 || reportTimer.ElapsedMilliseconds < 400) continue;
                    reportedProgress = overallProgress;
                    reportTimer.Restart();
                    progress?.Report(new(stage, fileName, overallProgress, downloaded, total));
                }

                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (downloaded == 0) throw new InvalidOperationException($"The model download for {fileName} was empty.");
            File.Move(temporary, destination, overwrite: true);
            progress?.Report(new(stage, fileName, rangeEnd, downloaded, total));
        }
        finally
        {
            TryDeleteFile(temporary);
        }
    }

    private static bool IsNonEmptyFile(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    private static string? FindInstalledFfmpegPath(string workerDirectory)
    {
        var localPath = Path.Combine(workerDirectory, "ffmpeg", "ffmpeg.exe");
        if (IsNonEmptyFile(localPath)) return localPath;

        var legacyPath = Path.Combine(workerDirectory, "ffmpeg.exe");
        return IsNonEmptyFile(legacyPath) ? legacyPath : null;
    }

    private static string? FindFfmpegOnPath()
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable)) return null;

        foreach (var pathEntry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = pathEntry.Trim().Trim('"');
            if (directory.Length == 0) continue;

            var executable = Path.Combine(directory, "ffmpeg.exe");
            if (IsNonEmptyFile(executable)) return executable;
        }

        return null;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void WriteCrispAsrVersionMarker(string runtimeDirectory)
    {
        try { File.WriteAllText(Path.Combine(runtimeDirectory, CrispAsrVersionFileName), CrispAsrVersion); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>True when the given runtime folder contains crispasr.dll.</summary>
    public static bool IsCrispAsrInstalled(string runtimeDirectory) =>
        IsNonEmptyFile(Path.Combine(runtimeDirectory, "crispasr.dll"));

    /// <summary>True when a staged runtime is waiting for the next start to be applied.</summary>
    public static bool HasPendingCrispAsr(string workerDirectory) =>
        IsNonEmptyFile(Path.Combine(workerDirectory, CrispAsrStagingFolderName, "crispasr.dll"));

    /// <summary>
    /// Copies a runtime staged by an upgrade that could not replace the loaded
    /// crispasr.dll. The application calls this at startup before loading it.
    /// </summary>
    public static bool TryApplyPendingCrispAsr(string workerDirectory)
    {
        if (!HasPendingCrispAsr(workerDirectory)) return false;

        var stagingDirectory = Path.Combine(workerDirectory, CrispAsrStagingFolderName);
        var runtimeDirectory = Path.Combine(workerDirectory, "crispasr");
        if (!CanReplaceCrispAsrFiles(runtimeDirectory)) return false;
        try
        {
            InstallCrispAsrFiles(stagingDirectory, runtimeDirectory);
            WriteCrispAsrVersionMarker(runtimeDirectory);
            TryDeleteDirectory(stagingDirectory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    // A crispasr.dll loaded by this process cannot be replaced; the exclusive
    // open fails with the same sharing violation File.Copy would hit.
    private static bool CanReplaceCrispAsrFiles(string runtimeDirectory)
    {
        var library = Path.Combine(runtimeDirectory, "crispasr.dll");
        if (!IsNonEmptyFile(library)) return true;
        try
        {
            using var probe = new FileStream(library, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the installed runtime version from the installer marker and falls
    /// back to the crispasr.dll version resource. Null means it is unknown.
    /// </summary>
    public static string? TryReadInstalledCrispAsrVersion(string runtimeDirectory)
    {
        try
        {
            var marker = Path.Combine(runtimeDirectory, CrispAsrVersionFileName);
            if (File.Exists(marker))
            {
                var stored = File.ReadAllText(marker).Trim();
                if (stored.Length > 0) return stored;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

        try
        {
            var library = Path.Combine(runtimeDirectory, "crispasr.dll");
            if (!IsNonEmptyFile(library)) return null;
            var info = FileVersionInfo.GetVersionInfo(library);
            return TrimVersionText(info.ProductVersion) ?? TrimVersionText(info.FileVersion);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when a runtime is installed but does not match the pinned release,
    /// which is when the settings window offers the upgrade button.
    /// </summary>
    public static bool IsCrispAsrUpgradeAvailable(string runtimeDirectory)
    {
        if (!IsCrispAsrInstalled(runtimeDirectory)) return false;

        // An upgrade that only waits for the next start already downloaded the
        // pinned release; offer no second multi-gigabyte download.
        var workerDirectory = Directory.GetParent(Path.TrimEndingDirectorySeparator(runtimeDirectory))?.FullName;
        if (workerDirectory is not null && HasPendingCrispAsr(workerDirectory) &&
            string.Equals(TryReadInstalledCrispAsrVersion(Path.Combine(workerDirectory, CrispAsrStagingFolderName)),
                CrispAsrVersion, StringComparison.OrdinalIgnoreCase))
            return false;

        var installed = TryReadInstalledCrispAsrVersion(runtimeDirectory);
        if (installed is null) return true;
        return !Version.TryParse(installed, out var installedVersion) ||
               !Version.TryParse(CrispAsrVersion, out var latestVersion) ||
               installedVersion < latestVersion;
    }

    // Version resources may carry a suffix such as "0.8.57+cuda" or "0.8.57 (main)".
    private static string? TrimVersionText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var separator = text.IndexOfAny(['+', ' ', '-']);
        if (separator > 0) text = text[..separator];
        return text.Length > 0 && char.IsDigit(text[0]) ? text : null;
    }
}
