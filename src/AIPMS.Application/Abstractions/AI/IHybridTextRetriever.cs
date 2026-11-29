namespace AIPMS.Application.Abstractions.AI;

public sealed record HybridDocumentItem(
    string Id,
    string Text,
    string? NormalizedText,
    float[]? Embedding);

public sealed record HybridRankedHit(
    string Id,
    double RrfScore,
    double Bm25Score,
    double DenseScore,
    int Bm25Rank,
    int DenseRank);

/// <summary>
/// Combines Vietnamese diacritic-aware Okapi BM25 lexical ranking with
/// dense semantic cosine similarity using Reciprocal Rank Fusion (RRF).
/// </summary>
public interface IHybridTextRetriever
{
    string NormalizeForSearch(string text);

    IReadOnlyList<HybridRankedHit> Rank(
        string query,
        float[]? queryEmbedding,
        IReadOnlyList<HybridDocumentItem> corpus,
        int topK = 8,
        double minBm25OrDenseFloor = 0.0);
}
