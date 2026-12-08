using System.Runtime.InteropServices;
using AIMediaWorker.Llm;

namespace AIMediaWorker.Asr;

/// <summary>
/// Minimal C# projection of CrispASR's chat C ABI (crispasr_chat_*), which runs
/// a translation LLM such as Hy-MT3 in-process. The session keeps the model and
/// its KV cache loaded, so each sentence translation only prefills its prompt.
/// </summary>
internal static class CrispAsrChatNative
{
    private const string LibraryName = "crispasr";

    // C bool is one byte; plain C# bool marshals as a 4-byte BOOL, so the
    // struct uses bytes to keep the native layout identical.
    [StructLayout(LayoutKind.Sequential)]
    internal struct OpenParams
    {
        public int Threads;
        public int ThreadsBatch;
        public int ContextSize;
        public int BatchSize;
        public int MicroBatchSize;
        public int GpuLayers;
        public byte UseMmap;
        public byte UseMlock;
        public byte Embeddings;
        public IntPtr ChatTemplate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GenerateParams
    {
        public int MaxTokens;
        public float Temperature;
        public int TopK;
        public float TopP;
        public float MinP;
        public float RepeatPenalty;
        public int RepeatLastN;
        public uint Seed;
        public IntPtr Stop;
        public nuint StopCount;
        public byte PrefillOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string Role;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string Content;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void crispasr_chat_open_params_default(out OpenParams parameters);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void crispasr_chat_generate_params_default(out GenerateParams parameters);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr crispasr_chat_open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
        in OpenParams parameters, IntPtr error);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr crispasr_chat_generate(
        IntPtr session, [In] Message[] messages, nuint messageCount,
        in GenerateParams parameters, IntPtr error);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int crispasr_chat_reset(IntPtr session, IntPtr error);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void crispasr_chat_string_free(IntPtr value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void crispasr_chat_close(IntPtr session);

    internal static string ReadError(IntPtr error)
    {
        if (error == IntPtr.Zero) return string.Empty;
        var code = Marshal.ReadInt32(error);
        if (code == 0) return string.Empty;
        var message = Marshal.PtrToStringUTF8(IntPtr.Add(error, sizeof(int))) ?? string.Empty;
        return string.IsNullOrWhiteSpace(message) ? $"CrispASR chat error {code}." : message;
    }

    internal static void ClearError(IntPtr error)
    {
        if (error == IntPtr.Zero) return;
        Marshal.WriteInt32(error, 0);
        Marshal.WriteByte(error, sizeof(int), 0);
    }
}

/// <summary>
/// Loads the Hy-MT3 GGUF through CrispASR's chat API and translates sentences
/// without starting a helper process. One session is shared by all requests,
/// which the native side serializes internally.
/// </summary>
internal sealed class CrispAsrChatTranslator : IAsyncDisposable
{
    private const int ErrorBufferBytes = sizeof(int) + 256;
    private readonly IntPtr _session;
    private readonly IntPtr _error;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _targetLanguage;
    private bool _disposed;

    private CrispAsrChatTranslator(IntPtr session, IntPtr error, string targetLanguage)
    {
        _session = session;
        _error = error;
        _targetLanguage = targetLanguage;
    }

    public static CrispAsrChatTranslator Open(string runtimeDirectory, string modelPath, string targetLanguageCode)
    {
        CrispAsrNative.EnsureLoaded(runtimeDirectory);
        var error = Marshal.AllocHGlobal(ErrorBufferBytes);
        CrispAsrChatNative.ClearError(error);
        try
        {
            CrispAsrChatNative.crispasr_chat_open_params_default(out var parameters);
            // Translation prompts are short; a small context avoids allocating
            // the model's full 262k-token KV cache.
            parameters.ContextSize = 2_048;
            parameters.BatchSize = 512;
            parameters.MicroBatchSize = 512;
            parameters.GpuLayers = -1;
            parameters.Threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            var session = CrispAsrChatNative.crispasr_chat_open(modelPath, in parameters, error);
            if (session == IntPtr.Zero)
            {
                var message = CrispAsrChatNative.ReadError(error);
                throw new AsrWorkerException("TRANSLATION_MODEL_LOAD_ERROR",
                    string.IsNullOrWhiteSpace(message)
                        ? $"CrispASR could not load the translation model '{modelPath}'."
                        : message);
            }
            return new CrispAsrChatTranslator(session, error,
                LiveTranslateLanguages.ToEnglishName(targetLanguageCode));
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            Marshal.FreeHGlobal(error);
            throw new AsrWorkerException("CRISPASR_CHAT_UNAVAILABLE",
                $"The CrispASR runtime does not expose the chat translation API: {exception.Message}");
        }
        catch
        {
            Marshal.FreeHGlobal(error);
            throw;
        }
    }

    public async Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The native generate call blocks the calling thread, so run it on
            // the pool instead of the subtitle/UI thread.
            return await Task.Run(() => TranslateCore(text), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string TranslateCore(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Each sentence is an independent request; flushing the KV cache keeps
        // the previous sentence from leaking into the next translation.
        CrispAsrChatNative.ClearError(_error);
        if (CrispAsrChatNative.crispasr_chat_reset(_session, _error) != 0)
        {
            var resetMessage = CrispAsrChatNative.ReadError(_error);
            throw new AsrWorkerException("TRANSLATION_ERROR",
                string.IsNullOrWhiteSpace(resetMessage) ? "CrispASR could not reset the translation session." : resetMessage);
        }
        CrispAsrChatNative.crispasr_chat_generate_params_default(out var parameters);
        // Greedy decoding keeps live subtitles deterministic.
        parameters.Temperature = 0f;
        parameters.MaxTokens = 256;
        parameters.RepeatPenalty = 1f;
        var prompt = $"Translate the following segment into {_targetLanguage}, without additional explanation.\n\n{text}";
        var messages = new[] { new CrispAsrChatNative.Message { Role = "user", Content = prompt } };
        var result = CrispAsrChatNative.crispasr_chat_generate(
            _session, messages, (nuint)messages.Length, in parameters, _error);
        if (result == IntPtr.Zero)
        {
            var message = CrispAsrChatNative.ReadError(_error);
            throw new AsrWorkerException("TRANSLATION_ERROR",
                string.IsNullOrWhiteSpace(message) ? "CrispASR returned no translation." : message);
        }
        try
        {
            return (Marshal.PtrToStringUTF8(result) ?? string.Empty).Trim();
        }
        finally
        {
            CrispAsrChatNative.crispasr_chat_string_free(result);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        if (_session != IntPtr.Zero) CrispAsrChatNative.crispasr_chat_close(_session);
        if (_error != IntPtr.Zero) Marshal.FreeHGlobal(_error);
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
