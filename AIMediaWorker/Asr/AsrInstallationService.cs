using System.Formats.Tar;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Net.Http;

namespace AIMediaWorker.Asr;

public sealed record AsrInstallationProgress(string Stage, string Message, double? Progress = null, long DownloadedBytes = 0, long TotalBytes = 0);

public sealed class AsrInstallationService
{
    // The ASR model list (Qwen3-ASR, Cohere Transcribe 2 and Nano) lives in
    // AsrModelCatalog. Every entry is a single GGUF that CrispASR opens through
    // its session ABI; the similarly named ggml-org Qwen3 file is a llama.cpp
    // qwen3vl + mmproj pair and cannot be consumed by CrispASR.
    private const string AlignerModelUrl = "https://huggingface.co/cstr/qwen3-forced-aligner-0.6b-GGUF/resolve/1ec5110602ccab18c878ddebedab0891e290a95c/qwen3-forced-aligner-0.6b-q8_0.gguf?download=true";

    // Hy-MT3 1.8B Q8_0 is the translation chat LLM loaded by the in-process
    // CrispASR chat API for the CrispASR translation mode.
    public const string TranslationModelUrl = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/02969629feae5b30a9c084179517a5de188f8862/Hy-MT3-1.8B-Q8_0.gguf?download=true";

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
    private const string FfmpegArchiveUrl = "https://github.com/GyanD/codexffmpeg/releases/download/9.0.1/ffmpeg-9.0.1-essentials_build.zip";

    private static readonly VerifiedDownload Runtime = new(CrispAsrArchiveUrl, 1112357898,
        "df745bec2e95013c6c31ba2cb53fef7dce8ad91c8adfb9daf445253a53873b34");
    private static readonly VerifiedDownload Ffmpeg = new(FfmpegArchiveUrl, 111253802,
        "fec81ae03971d9dd4be3ebe02e263bd2ec1d789483f931bdba5f5715e65da2e9");
    private static readonly VerifiedDownload Aligner = new(AlignerModelUrl, 985594624,
        "539df5dd0fe1721e378ac13bfac9a26b1260dafb62d892c518c1f21244762636", "qwen3asr");
    internal const string SileroFileName = "ggml-silero-v6.2.0.bin";
    internal static readonly VerifiedDownload Silero = new(
        $"https://huggingface.co/ggml-org/whisper-vad/resolve/9ffd54a1e1ee413ddf265af9913beaf518d1639b/{SileroFileName}",
        885098, "2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987");
    internal static readonly VerifiedDownload Translation = new(TranslationModelUrl, 1908528448,
        "03e246991a57d31fe01ac203331e032eabd327ffd0098e570411b811f6119af8", "hunyuan-dense");

    internal static VerifiedDownload ModelDownload(AsrModelDefinition model) => model.Id switch
    {
        AsrModelCatalog.Qwen3Id => new(model.DownloadUrl, 2506723200,
            "9851ab996591a2d0cb0efb216002764b509c86bd40c95e613d7b65b8e69c8a6e", model.Architecture),
        AsrModelCatalog.Transcribe2Id => new(model.DownloadUrl, 2313732064,
            "4f9e7fa9b5af1f4f993d6984f2218ffa38502a8578dc821f99aecefbea561820", model.Architecture),
        AsrModelCatalog.Transcribe2NanoId => new(model.DownloadUrl, 504498240,
            "190d17c4cc5eb57cea55d4b8dae41ec1c033c6f7e8a7bd1efcd526d0cc4e9037", model.Architecture),
        _ => throw new ArgumentException("Unknown ASR model.", nameof(model))
    };

    private static readonly Dictionary<string, string> RuntimeHashes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["crispasr.dll"] = "1af86127711df1548ead27245d0f80fc3a4e6e72aec06c0e1b6a5898a5bcf2a1",
        ["whisper.dll"] = "1af86127711df1548ead27245d0f80fc3a4e6e72aec06c0e1b6a5898a5bcf2a1",
        ["cublas64_12.dll"] = "0a60a7ecbf906f7f3842826fecaf412f1587ff6269729339245a1ec224364161",
        ["cublasLt64_12.dll"] = "a21ddfc1c9cd090ab07d2c6aad235aa4f15fe60fe896d5db28adf7a279c09ef3",
        ["cudart64_12.dll"] = "9d9b868955149875ac4ef43442aaaa8913d4a7b3e4d6dd60ee871626aa045768",
        ["ggml-base.dll"] = "fe59ea573dc7e3179e21406845c6bb605d4890815952c17b6a4393699729abca",
        ["ggml-cpu.dll"] = "48eea3b0765da49a4bcf0d37b230ce3ccbf963f12a096f3478ea646211cba18b",
        ["ggml-cuda.dll"] = "5760887b264985104a9de4aad46715fcc677d3ab5455c66128e7295dfd0ecdad",
        ["ggml.dll"] = "96d895cd8c9b0d6249fe7c8cbab0f77ee7c96217780874edfd2ac0d9f4a0a440"
    };

    private static readonly Dictionary<string, string> FfmpegHashes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ffmpeg.exe"] = "72a489eccd008c2ec2c0a5856c5c75bc3d8bbfa90166c4566865c246445e6aa3",
        ["ffplay.exe"] = "39a9ba4f207fe9eecfb094e632998c29e1da88a5d5d23d0b8b71a357a7c47eb5",
        ["ffprobe.exe"] = "19202b23c0043f15ad1b7bce2344f406fd52bd6efd8f995ce02e7392a1cec52f"
    };

    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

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

    // Downloads are resumable and share deterministic paths across processes.
    private static FileStream LockInstallation(string worker) =>
        new(Path.Combine(worker, ".aimw-install.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    public async Task InstallAsync(IProgress<AsrInstallationProgress>? progress = null, CancellationToken cancellationToken = default,
                                   string? modelId = null, bool installVad = true)
    {
        Directory.CreateDirectory(WorkerDirectory);
        using var installation = LockInstallation(WorkerDirectory);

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
        await DownloadModelAsync("asr", ModelDownload(model), model.FileName, 0.30, modelRangeEnd, progress, cancellationToken).ConfigureAwait(false);
        var translationRangeStart = modelRangeEnd;
        if (model.UsesQwen3Aligner)
        {
            await DownloadModelAsync("aligner", Aligner, AsrRuntimePaths.AlignerModelFileName, modelRangeEnd, 0.70, progress, cancellationToken).ConfigureAwait(false);
            translationRangeStart = 0.70;
        }
        if (installVad)
        {
            await DownloadModelAsync("vad", Silero, SileroFileName, translationRangeStart,
                translationRangeStart + 0.01, progress, cancellationToken).ConfigureAwait(false);
            translationRangeStart += 0.01;
        }
        // The CrispASR translation engine needs Hy-MT3 on disk; existing
        // components are skipped so reinstall only fetches what is missing.
        await DownloadModelAsync("translation", Translation, AsrRuntimePaths.TranslationModelFileName,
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
        using var installation = LockInstallation(WorkerDirectory);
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
        if (!force && IsNonEmptyFile(library) &&
            (TryReadInstalledCrispAsrVersion(runtimeDirectory) != CrispAsrVersion ||
             await VerifyExistingAsync(runtimeDirectory, RuntimeHashes, cancellationToken).ConfigureAwait(false)))
        {
            progress?.Report(new("runtime-skipped", "CrispASR", rangeEnd));
            return true;
        }

        var archivePath = Path.Combine(WorkerDirectory, ".crispasr.tar.gz");
        var extractionDirectory = Path.Combine(WorkerDirectory, $".crispasr-extract-{Guid.NewGuid():N}");
        var stagingDirectory = Path.Combine(WorkerDirectory, CrispAsrStagingFolderName);
        try
        {
            await Runtime.FetchAsync(_http, archivePath, force ? "runtime-upgrade" : "runtime", "CrispASR",
                rangeStart, rangeEnd, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            Directory.CreateDirectory(extractionDirectory);
            await Task.Run(() => ExtractTarGZip(archivePath, extractionDirectory), cancellationToken).ConfigureAwait(false);
            var ready = PrepareBinaries(extractionDirectory, "crispasr.dll", RuntimeHashes);
            File.WriteAllText(Path.Combine(ready, CrispAsrVersionFileName), CrispAsrVersion);
            cancellationToken.ThrowIfCancellationRequested();
            ReplaceDirectory(ready, stagingDirectory);
            if (TryActivateRuntime(stagingDirectory, runtimeDirectory)) return true;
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
        var ffmpegDirectory = Path.Combine(WorkerDirectory, "ffmpeg");
        // Leave manual and PATH installations alone. Only repair packages managed by this installer.
        if (existingPath is not null &&
            (!File.Exists(Path.Combine(ffmpegDirectory, ".aimw-ffmpeg")) ||
             await VerifyExistingAsync(ffmpegDirectory, FfmpegHashes, cancellationToken).ConfigureAwait(false)))
        {
            progress?.Report(new("requirements-skipped", "FFmpeg", rangeEnd));
            return;
        }

        var archivePath = Path.Combine(WorkerDirectory, ".ffmpeg.zip");
        var extractionDirectory = Path.Combine(WorkerDirectory, $".ffmpeg-extract-{Guid.NewGuid():N}");
        try
        {
            await Ffmpeg.FetchAsync(_http, archivePath, "requirements", "FFmpeg",
                rangeStart, rangeEnd, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            Directory.CreateDirectory(extractionDirectory);
            ZipFile.ExtractToDirectory(archivePath, extractionDirectory);
            var ready = PrepareBinaries(extractionDirectory, "ffmpeg.exe", FfmpegHashes);
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(ready, ".aimw-ffmpeg"), Ffmpeg.Sha256);
            ReplaceDirectory(ready, ffmpegDirectory);
        }
        finally
        {
            TryDeleteFile(archivePath);
            TryDeleteDirectory(extractionDirectory);
        }
    }

    private static void ExtractTarGZip(string archivePath, string destinationDirectory)
    {
        using var archive = File.OpenRead(archivePath);
        using var gzip = new GZipStream(archive, CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gzip, destinationDirectory, overwriteFiles: true);
    }

    private static string PrepareBinaries(string extraction, string entry, Dictionary<string, string> hashes)
    {
        var binary = Directory.EnumerateFiles(extraction, entry, SearchOption.AllDirectories).Single();
        var directory = Path.GetDirectoryName(binary)!;
        CopyRuntimeNotices(Directory.GetParent(directory)!.FullName, directory);
        VerifyBinaries(directory, hashes);
        return directory;
    }

    private static Task<bool> VerifyExistingAsync(string directory, Dictionary<string, string> hashes, CancellationToken token) =>
        Task.Run(() =>
        {
            try { VerifyBinaries(directory, hashes); return true; }
            catch (Exception e) when (e is InvalidDataException or FileNotFoundException) { return false; }
        }, token);

    private static void VerifyBinaries(string directory, Dictionary<string, string> hashes)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe" &&
                !hashes.ContainsKey(Path.GetRelativePath(directory, file)))
                throw new InvalidDataException($"Unexpected executable in {directory}.");
        }
        foreach (var (name, expected) in hashes)
        {
            using var file = File.OpenRead(Path.Combine(directory, name));
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 verification failed for {name}.");
        }
    }

    // Never copy into a live tree. Both moves stay on the same volume.
    internal static void ReplaceDirectory(string ready, string destination)
    {
        var backup = destination + $".old-{Guid.NewGuid():N}";
        var replacing = Directory.Exists(destination);
        if (replacing) Directory.Move(destination, backup);
        try { Directory.Move(ready, destination); }
        catch
        {
            if (replacing) Directory.Move(backup, destination);
            throw;
        }
        if (!replacing) return;
        // A custom worker folder can contain unrelated user files. Retain that
        // backup if it includes anything outside the installed distribution.
        try
        {
            if (Directory.EnumerateFileSystemEntries(backup).All(path =>
                File.Exists(path) && File.Exists(Path.Combine(destination, Path.GetFileName(path)))))
                TryDeleteDirectory(backup);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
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

    private async Task DownloadModelAsync(string stage, VerifiedDownload model, string fileName,
        double start, double end, IProgress<AsrInstallationProgress>? progress, CancellationToken token)
    {
        var destination = Path.Combine(_modelsDirectory, fileName);
        if (await model.MatchesAsync(destination, token).ConfigureAwait(false))
        {
            progress?.Report(new($"{stage}-skipped", fileName, end));
            return;
        }
        await model.FetchAsync(_http, destination, stage, fileName, start, end, progress, token).ConfigureAwait(false);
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

    /// <summary>True when the given runtime folder contains crispasr.dll.</summary>
    public static bool IsCrispAsrInstalled(string runtimeDirectory) =>
        IsNonEmptyFile(Path.Combine(runtimeDirectory, "crispasr.dll"));

    /// <summary>True when a staged runtime is waiting for the next start to be applied.</summary>
    public static bool HasPendingCrispAsr(string workerDirectory) =>
        IsNonEmptyFile(Path.Combine(workerDirectory, CrispAsrStagingFolderName, "crispasr.dll"));

    /// <summary>
    /// Verifies and activates a runtime staged by an upgrade that could not replace the loaded
    /// crispasr.dll. The application calls this at startup before loading it.
    /// </summary>
    public static bool TryApplyPendingCrispAsr(string workerDirectory)
    {
        if (!HasPendingCrispAsr(workerDirectory)) return false;

        var stagingDirectory = Path.Combine(workerDirectory, CrispAsrStagingFolderName);
        var runtimeDirectory = Path.Combine(workerDirectory, "crispasr");
        try
        {
            using var installation = LockInstallation(workerDirectory);
            try { VerifyBinaries(stagingDirectory, RuntimeHashes); }
            catch (Exception e) when (e is InvalidDataException or FileNotFoundException)
            {
                // Invalid staging must not hide the upgrade button indefinitely.
                Directory.Move(stagingDirectory, stagingDirectory + $".invalid-{Guid.NewGuid():N}");
                return false;
            }
            return TryActivateRuntime(stagingDirectory, runtimeDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryActivateRuntime(string stagingDirectory, string runtimeDirectory)
    {
        if (!CanReplaceCrispAsrFiles(runtimeDirectory)) return false;
        try
        {
            ReplaceDirectory(stagingDirectory, runtimeDirectory);
            return true;
        }
        catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && IsCrispAsrInstalled(runtimeDirectory))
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
