namespace Pulse.Llm;

/// <summary>Which requests are model calls, and whose.</summary>
internal static class Routes
{
    /// <summary>The operation a request calls; <see langword="null"/> for any other request.</summary>
    public static Operation? Match(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Post || request.Content is null || request.RequestUri is not { IsAbsoluteUri: true } uri)
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return path switch
        {
            _ when path.EndsWith("/chat/completions", StringComparison.Ordinal) => OpenAiChat.Instance,
            _ when path.EndsWith("/responses", StringComparison.Ordinal) => OpenAiResponses.Instance,
            _ when path.EndsWith("/embeddings", StringComparison.Ordinal) => OpenAiEmbeddings.Instance,
            _ when path.EndsWith("/v1/messages", StringComparison.Ordinal) => AnthropicMessages.Instance,
            _ when path.EndsWith(":generateContent", StringComparison.Ordinal) => GeminiGenerate.Generate,
            _ when path.EndsWith(":streamGenerateContent", StringComparison.Ordinal) => GeminiGenerate.StreamGenerate,
            _ => null,
        };
    }

    /// <summary>
    /// The provider the call is priced under: the one given, a known host's, or the
    /// host's domain; local and numeric hosts are named by the API they speak.
    /// </summary>
    public static string Provider(Uri uri, Operation operation, string? given)
    {
        if (!string.IsNullOrWhiteSpace(given))
        {
            return given.Trim().ToLowerInvariant();
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host == "api.openai.com" || host.EndsWith(".openai.azure.com", StringComparison.Ordinal)
            || host.EndsWith(".cognitiveservices.azure.com", StringComparison.Ordinal))
        {
            return "openai";
        }

        if (host == "api.anthropic.com")
        {
            return "anthropic";
        }

        if (host is "generativelanguage.googleapis.com" or "aiplatform.googleapis.com"
            || host.EndsWith("-aiplatform.googleapis.com", StringComparison.Ordinal))
        {
            return "google";
        }

        if (host == "api.x.ai")
        {
            return "xai";
        }

        var labels = host.Split('.');
        return uri.HostNameType != UriHostNameType.Dns || labels.Length < 2 ? operation.Family : labels[^2];
    }
}
