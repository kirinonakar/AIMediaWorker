using AIMediaWorker.Settings;
using System.Runtime.CompilerServices;

namespace AIMediaWorker.Llm;

public sealed record LlmProviderCapabilities(
    bool SupportsModelList,
    bool SupportsStreaming,
    bool SupportsThinkingLevel,
    bool SupportsTemperature,
    bool SupportsSystemPrompt,
    bool SupportsStructuredOutput);

public sealed record LlmGenerationOptions(
    ThinkingLevel ThinkingLevel = ThinkingLevel.Default,
    double? Temperature = null,
    bool StructuredOutput = false,
    int? MaximumOutputTokens = null);

public sealed record LlmModel(string Id, string? DisplayName = null);

public interface ILlmProvider
{
    string Id { get; }
    string DisplayName { get; }
    LlmProviderCapabilities Capabilities { get; }
    Task<IReadOnlyList<LlmModel>> GetModelsAsync(CancellationToken cancellationToken = default);
    Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, LlmGenerationOptions options, CancellationToken cancellationToken = default);

    Task<string> GenerateWithImageAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        ReadOnlyMemory<byte> imageBytes,
        string imageMediaType,
        LlmGenerationOptions options,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{DisplayName} does not support image input.");

    async IAsyncEnumerable<string> GenerateStreamingAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        LlmGenerationOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return await GenerateAsync(model, systemPrompt, userPrompt, options, cancellationToken).ConfigureAwait(false);
    }

    // Level the provider will actually apply for the model. Providers that snap requests to
    // model-specific levels override this so callers can size token budgets accurately.
    ThinkingLevel ResolveThinkingLevel(string model, ThinkingLevel level) => level;
}

public sealed class LlmProviderException(string provider, string message, int? statusCode = null, Exception? innerException = null) : Exception(message, innerException)
{
    public string Provider { get; } = provider;
    public int? StatusCode { get; } = statusCode;
}
