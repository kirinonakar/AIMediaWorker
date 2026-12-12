using System.Runtime.InteropServices;

namespace AIMediaWorker.Asr;

/// <summary>
/// Minimal C# projection of the prebuilt CrispASR C ABI shipped under
/// asr-worker/crispasr. The WinUI process owns the native sessions;
/// no helper process is started.
/// </summary>
internal static class CrispAsrNative
{
    private const string LibraryName = "crispasr";
    private static readonly object LoadLock = new();
    private static nint _library;
    private static string? _runtimeDirectory;

    [DllImport("kernel32.dll", EntryPoint = "SetDllDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectory(string? pathName);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint crispasr_session_open_with_params(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? backendName,
        in OpenParams parameters);

    // CrispASR's versioned v1 ABI includes eight reserved int fields (48 bytes).
    [StructLayout(LayoutKind.Sequential, Size = 48)]
    internal struct OpenParams
    {
        public int AbiVersion;
        public int Threads;
        public int UseGpu;
        public int Verbosity;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void crispasr_session_close(nint session);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint crispasr_session_transcribe_lang(
        nint session,
        [In] float[] pcm,
        int nSamples,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? language);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crispasr_session_result_n_segments(nint result);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint crispasr_session_result_segment_text(nint result, int index);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long crispasr_session_result_segment_t0(nint result, int index);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long crispasr_session_result_segment_t1(nint result, int index);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crispasr_session_result_n_words(nint result, int segmentIndex);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint crispasr_session_result_word_text(nint result, int segmentIndex, int wordIndex);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long crispasr_session_result_word_t0(nint result, int segmentIndex, int wordIndex);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long crispasr_session_result_word_t1(nint result, int segmentIndex, int wordIndex);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern float crispasr_session_result_word_p(nint result, int segmentIndex, int wordIndex);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void crispasr_session_result_free(nint result);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint crispasr_align_words_abi(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string alignerModel,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string transcript,
        [In] float[] samples,
        int nSamples,
        long timeOffsetCentiseconds,
        int nThreads);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crispasr_align_result_n_words(nint result);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint crispasr_align_result_word_text(nint result, int index);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long crispasr_align_result_word_t0(nint result, int index);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long crispasr_align_result_word_t1(nint result, int index);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void crispasr_align_result_free(nint result);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crispasr_vad_slices([MarshalAs(UnmanagedType.LPUTF8Str)] string model,
        [In] float[] pcm, int count, int sampleRate, float threshold, int minSpeechMs, int minSilenceMs,
        int paddingMs, float maxChunkSeconds, int threads, out nint spans);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void crispasr_vad_free(nint spans);

    internal static (int Start, int End)[] DetectSpeech(string model, float[] pcm)
    {
        const int rate = AsrAudioDecoder.SampleRate;
        var count = crispasr_vad_slices(model, pcm, pcm.Length, rate, 0.45f, 120, 180, 60, 30f, 2, out var spans);
        try
        {
            if (count < 0 || count > 1000 || count > 0 && spans == 0)
                throw new InvalidDataException($"CrispASR VAD failed ({count}).");
            if (count == 0) return [];
            var seconds = new float[count * 2];
            Marshal.Copy(spans, seconds, 0, seconds.Length);
            var regions = new (int, int)[count];
            for (var i = 0; i < count; i++)
            {
                var start = Math.Clamp((int)Math.Round(seconds[i * 2] * rate), 0, pcm.Length);
                var end = Math.Clamp((int)Math.Round(seconds[i * 2 + 1] * rate), 0, pcm.Length);
                if (end <= start) throw new InvalidDataException("Invalid VAD timestamps.");
                regions[i] = (start, end);
            }
            return regions;
        }
        finally { if (spans != 0) crispasr_vad_free(spans); }
    }

    public static string? LoadedRuntimeDirectory
    {
        get
        {
            lock (LoadLock) return _runtimeDirectory;
        }
    }

    public static void EnsureLoaded(string runtimeDirectory)
    {
        var fullDirectory = Path.GetFullPath(runtimeDirectory);
        var libraryPath = Path.Combine(fullDirectory, "crispasr.dll");
        if (!File.Exists(libraryPath))
            throw new FileNotFoundException("The CrispASR native runtime was not found.", libraryPath);

        lock (LoadLock)
        {
            if (_library != 0)
            {
                if (!string.Equals(_runtimeDirectory, fullDirectory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"CrispASR is already loaded from '{_runtimeDirectory}'.");
                return;
            }

            if (!SetDllDirectory(fullDirectory))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not configure the CrispASR DLL directory.");
            if (!NativeLibrary.TryLoad(libraryPath, out _library) || _library == 0)
                throw new DllNotFoundException($"Could not load the CrispASR native runtime: {libraryPath}");

            _runtimeDirectory = fullDirectory;
        }
    }

    internal static bool ResolveUseGpu(string device, string precision)
    {
        if (!string.Equals(precision, "auto", StringComparison.OrdinalIgnoreCase))
            throw new AsrWorkerException("UNSUPPORTED_PRECISION", "CrispASR precision is determined by the GGUF model. Select Auto.");
        return device.ToLowerInvariant() switch
        {
            "auto" => true,
            "cpu" => false,
            _ => throw new AsrWorkerException("UNSUPPORTED_DEVICE", "Select Auto (GPU when available) or CPU for CrispASR.")
        };
    }

    public static nint OpenSession(string modelPath, int nThreads, bool useGpu)
    {
        // Let CrispASR inspect general.architecture. This is the same path as
        // its supported C# binding and avoids passing a CLI-only alias such as
        // qwen3-1.7b to the native dispatcher.
        var parameters = new OpenParams { AbiVersion = 1, Threads = nThreads, UseGpu = useGpu ? 1 : 0 };
        var session = crispasr_session_open_with_params(modelPath, null, in parameters);
        if (session == 0) throw new InvalidOperationException($"CrispASR could not open the ASR session for '{modelPath}'.");
        return session;
    }

    public static void CloseSession(nint session)
    {
        if (session != 0) crispasr_session_close(session);
    }

    public static NativeSegment[] Transcribe(nint session, float[] samples, string? language)
    {
        var result = crispasr_session_transcribe_lang(session, samples, samples.Length, language);
        if (result == 0) throw new InvalidOperationException("CrispASR transcription failed.");

        try
        {
            var segmentCount = Math.Max(0, crispasr_session_result_n_segments(result));
            var segments = new NativeSegment[segmentCount];
            for (var segmentIndex = 0; segmentIndex < segmentCount; segmentIndex++)
            {
                var wordCount = Math.Max(0, crispasr_session_result_n_words(result, segmentIndex));
                var words = new NativeWord[wordCount];
                for (var wordIndex = 0; wordIndex < wordCount; wordIndex++)
                {
                    words[wordIndex] = new NativeWord(
                        Utf8(crispasr_session_result_word_text(result, segmentIndex, wordIndex)),
                        crispasr_session_result_word_t0(result, segmentIndex, wordIndex),
                        crispasr_session_result_word_t1(result, segmentIndex, wordIndex),
                        crispasr_session_result_word_p(result, segmentIndex, wordIndex));
                }

                segments[segmentIndex] = new NativeSegment(
                    Utf8(crispasr_session_result_segment_text(result, segmentIndex)),
                    crispasr_session_result_segment_t0(result, segmentIndex),
                    crispasr_session_result_segment_t1(result, segmentIndex),
                    words);
            }

            return segments;
        }
        finally
        {
            crispasr_session_result_free(result);
        }
    }

    public static NativeWord[] AlignWords(string alignerModel, string transcript, float[] samples, int nThreads)
    {
        var result = crispasr_align_words_abi(alignerModel, transcript, samples, samples.Length, 0, nThreads);
        if (result == 0) throw new InvalidOperationException("CrispASR forced alignment failed.");

        try
        {
            var count = Math.Max(0, crispasr_align_result_n_words(result));
            var words = new NativeWord[count];
            for (var index = 0; index < count; index++)
            {
                words[index] = new NativeWord(
                    Utf8(crispasr_align_result_word_text(result, index)),
                    crispasr_align_result_word_t0(result, index),
                    crispasr_align_result_word_t1(result, index),
                    null);
            }
            return words;
        }
        finally
        {
            crispasr_align_result_free(result);
        }
    }

    private static string Utf8(nint value) => value == 0 ? string.Empty : Marshal.PtrToStringUTF8(value) ?? string.Empty;

    public readonly record struct NativeWord(string Text, long StartCentiseconds, long EndCentiseconds, float? Probability);
    public readonly record struct NativeSegment(string Text, long StartCentiseconds, long EndCentiseconds, NativeWord[] Words);
}
