using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AIPMS.AI.Configuration;
using AIPMS.Application.Abstractions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIPMS.AI.Embeddings;

/// <summary>
/// Optional cloud OpenAI-compatible /v1/embeddings provider.
/// Falls back gracefully to HashedNgramEmbeddingProvider if misconfigured or unreachable.
/// </summary>
public sealed class OpenAiEmbeddingProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<AiAssistantOptions> options,
    ILogger<OpenAiEmbeddingProvider> logger) : IEmbeddingProvider
{
    private readonly EmbeddingOptions cfg = options.Value.Embedding;
    private readonly OpenAiOptions openAi = options.Value.OpenAi;
    private volatile int detectedDim = 1536;

    public string ModelId => string.IsNullOrWhiteSpace(cfg.ModelName) ? "text-embedding-3-small" : cfg.ModelName;
    public int Dimension => detectedDim;
    public bool IsSemanticActive => !string.IsNullOrWhiteSpace(ResolveEndpoint()) && !string.IsNullOrWhiteSpace(ResolveApiKey());

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) => EmbedCoreAsync(text, ct);
    public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default) => EmbedCoreAsync(text, ct);

    private async Task<float[]> EmbedCoreAsync(string text, CancellationToken ct)
    {
        var endpoint = ResolveEndpoint();
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey))
            return HashedNgramEmbeddingProvider.Embed(text);

        try
        {
            var client = httpClientFactory.CreateClient("AiEmbedding");
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var payload = JsonSerializer.Serialize(new { model = ModelId, input = text.Length > 8000 ? text[..8000] : text });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await client.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var arr = doc.RootElement.GetProperty("data")[0].GetProperty("embedding");
            var vec = new float[arr.GetArrayLength()];
            var i = 0;
            double sq = 0;
            foreach (var v in arr.EnumerateArray())
            {
                var f = v.GetSingle();
                vec[i++] = f;
                sq += f * f;
            }
            var norm = (float)Math.Sqrt(sq);
            if (norm > 1e-8f)
            {
                for (var j = 0; j < vec.Length; j++) vec[j] /= norm;
            }
            detectedDim = vec.Length;
            return vec;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "OpenAI embedding request failed; falling back to hashed n-gram vector.");
            return HashedNgramEmbeddingProvider.Embed(text);
        }
    }

    private string ResolveEndpoint() =>
        !string.IsNullOrWhiteSpace(cfg.Endpoint)
            ? cfg.Endpoint
            : openAi.Endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? openAi.Endpoint[..^"/chat/completions".Length] + "/embeddings"
                : "";

    private string ResolveApiKey() => !string.IsNullOrWhiteSpace(cfg.ApiKey) ? cfg.ApiKey : openAi.ApiKey;
}
