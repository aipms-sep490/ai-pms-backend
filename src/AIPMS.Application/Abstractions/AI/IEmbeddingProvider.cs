namespace AIPMS.Application.Abstractions.AI;

/// <summary>
/// Produces L2-normalized dense semantic embedding vectors for Hybrid RAG
/// retrieval and cross-lingual topic similarity pre-ranking.
/// </summary>
public interface IEmbeddingProvider
{
    /// <summary>Stable identifier of the active embedding backend/model.</summary>
    string ModelId { get; }

    /// <summary>Embedding vector dimensionality (e.g., 384 for multilingual-e5-small).</summary>
    int Dimension { get; }

    /// <summary>True when a neural embedding provider (ONNX or OpenAI) is active; false for deterministic fallback.</summary>
    bool IsSemanticActive { get; }

    /// <summary>Generates a query embedding (applies asymmetric "query: " prefix for E5 models).</summary>
    Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default);

    /// <summary>Generates a passage/document embedding (applies asymmetric "passage: " prefix for E5 models).</summary>
    Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default);
}
