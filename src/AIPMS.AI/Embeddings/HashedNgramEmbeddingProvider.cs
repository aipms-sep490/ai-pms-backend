using AIPMS.AI.Retrieval;
using AIPMS.Application.Abstractions.AI;

namespace AIPMS.AI.Embeddings;

/// <summary>
/// Deterministic, zero-dependency 384-dim L2-normalized character 3-gram + word
/// hashing vector fallback used when the local ONNX embedding model is absent
/// (e.g., lightweight unit/integration tests).
/// </summary>
public sealed class HashedNgramEmbeddingProvider : IEmbeddingProvider
{
    private const int VectorDim = 384;

    public string ModelId => "hashed-ngram-fallback-384";
    public int Dimension => VectorDim;
    public bool IsSemanticActive => false;

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) =>
        Task.FromResult(Embed(text));

    public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default) =>
        Task.FromResult(Embed(text));

    public static float[] Embed(string text)
    {
        var vec = new float[VectorDim];
        var norm = VietnameseTextNormalizer.Normalize(text);
        if (norm.Length == 0) return vec;

        var tokens = VietnameseTextNormalizer.Tokenize(norm, removeStopWords: true);
        foreach (var tok in tokens)
        {
            Accumulate(vec, "w:" + tok, 1.5f);
            if (tok.Length >= 3)
            {
                for (var i = 0; i <= tok.Length - 3; i++)
                    Accumulate(vec, "c:" + tok.Substring(i, 3), 0.5f);
            }
        }

        // L2 normalize
        double sq = 0;
        for (var i = 0; i < VectorDim; i++) sq += vec[i] * vec[i];
        var len = (float)Math.Sqrt(sq);
        if (len > 1e-8f)
        {
            for (var i = 0; i < VectorDim; i++) vec[i] /= len;
        }
        return vec;
    }

    private static void Accumulate(float[] vec, string feature, float weight)
    {
        unchecked
        {
            uint h = 2166136261u;
            foreach (var c in feature)
            {
                h ^= c;
                h *= 16777619u;
            }
            var bucket = (int)(h % (uint)VectorDim);
            var sign = ((h >> 31) & 1u) == 0 ? 1f : -1f;
            vec[bucket] += sign * weight;
        }
    }
}
