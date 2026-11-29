using AIPMS.AI.Configuration;
using AIPMS.Application.Abstractions.AI;
using Microsoft.Extensions.Options;

namespace AIPMS.AI.Retrieval;

/// <summary>
/// Hybrid Retriever combining Vietnamese diacritic-aware Okapi BM25 lexical scoring
/// with dense semantic cosine similarity via Reciprocal Rank Fusion (RRF).
/// </summary>
public sealed class Bm25HybridRrfRetriever(IOptions<AiAssistantOptions>? options = null) : IHybridTextRetriever
{
    private const double Bm25K1 = 1.5;
    private const double Bm25B = 0.75;

    private readonly double bm25Weight = options?.Value.Embedding.Bm25Weight is > 0 ? options.Value.Embedding.Bm25Weight : 1.15;
    private readonly double denseWeight = options?.Value.Embedding.DenseWeight is > 0 ? options.Value.Embedding.DenseWeight : 1.0;
    private readonly int rrfK = options?.Value.Embedding.RrfK is > 0 ? options.Value.Embedding.RrfK : 20;

    public string NormalizeForSearch(string text) => VietnameseTextNormalizer.Normalize(text);

    public IReadOnlyList<HybridRankedHit> Rank(
        string query,
        float[]? queryEmbedding,
        IReadOnlyList<HybridDocumentItem> corpus,
        int topK = 8,
        double minBm25OrDenseFloor = 0.0)
    {
        if (corpus.Count == 0 || topK <= 0) return [];

        var queryTokens = VietnameseTextNormalizer.Tokenize(query, removeStopWords: true);
        if (queryTokens.Length == 0)
            queryTokens = VietnameseTextNormalizer.Tokenize(query, removeStopWords: false);

        // 1. Tokenize corpus and compute Okapi BM25 scores
        var docTokens = new string[corpus.Count][];
        var docFreqs = new Dictionary<string, int>(StringComparer.Ordinal);
        long totalLen = 0;

        for (var i = 0; i < corpus.Count; i++)
        {
            var raw = string.IsNullOrWhiteSpace(corpus[i].NormalizedText)
                ? corpus[i].Text
                : corpus[i].NormalizedText!;
            var tokens = VietnameseTextNormalizer.Tokenize(raw, removeStopWords: true);
            docTokens[i] = tokens;
            totalLen += tokens.Length;

            if (queryTokens.Length == 0) continue;
            var seen = new HashSet<string>(tokens, StringComparer.Ordinal);
            foreach (var qt in queryTokens)
            {
                if (seen.Contains(qt))
                    docFreqs[qt] = docFreqs.GetValueOrDefault(qt) + 1;
            }
        }

        var avgDocLen = corpus.Count > 0 ? Math.Max(1.0, (double)totalLen / corpus.Count) : 1.0;
        var bm25Scores = new double[corpus.Count];
        var denseScores = new double[corpus.Count];
        var hasDense = queryEmbedding is { Length: > 0 };

        // All-But-The-Top (ABTT) corpus mean-centering removes embedding cone anisotropy
        // on multilingual transformers when corpus has enough items (>= 5).
        float[]? corpusCentroid = null;
        float[]? centeredQuery = queryEmbedding;
        if (hasDense)
        {
            var dim = queryEmbedding!.Length;
            var validVectors = corpus.Where(c => c.Embedding is { Length: > 0 } e && e.Length == dim).ToArray();
            if (validVectors.Length >= 5)
            {
                corpusCentroid = new float[dim];
                foreach (var item in validVectors)
                {
                    var e = item.Embedding!;
                    for (var d = 0; d < dim; d++) corpusCentroid[d] += e[d];
                }
                var inv = 1.0f / validVectors.Length;
                for (var d = 0; d < dim; d++) corpusCentroid[d] *= inv;
                centeredQuery = CenterAndNormalize(queryEmbedding, corpusCentroid);
            }
        }

        for (var i = 0; i < corpus.Count; i++)
        {
            if (queryTokens.Length > 0 && docTokens[i].Length > 0)
            {
                var tfMap = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var t in docTokens[i])
                    tfMap[t] = tfMap.GetValueOrDefault(t) + 1;

                double score = 0.0;
                var dl = docTokens[i].Length;
                foreach (var qt in queryTokens.Distinct(StringComparer.Ordinal))
                {
                    if (!tfMap.TryGetValue(qt, out var tf) || tf == 0) continue;
                    var df = docFreqs.GetValueOrDefault(qt);
                    var idf = Math.Log(1.0 + (corpus.Count - df + 0.5) / (df + 0.5));
                    var num = tf * (Bm25K1 + 1.0);
                    var den = tf + Bm25K1 * (1.0 - Bm25B + Bm25B * (dl / avgDocLen));
                    score += idf * (num / den);
                }
                bm25Scores[i] = score;
            }

            if (hasDense && corpus[i].Embedding is { Length: > 0 } docEmb && docEmb.Length == queryEmbedding!.Length)
            {
                denseScores[i] = corpusCentroid is not null
                    ? CosineSimilarity(centeredQuery!, CenterAndNormalize(docEmb, corpusCentroid))
                    : CosineSimilarity(queryEmbedding, docEmb);
            }
        }

        // 2. Build BM25 and Dense rankings (1-indexed, top-12 per branch to cut tail noise)
        var bm25Order = Enumerable.Range(0, corpus.Count)
            .Where(i => bm25Scores[i] > 0.0)
            .OrderByDescending(i => bm25Scores[i])
            .ThenBy(i => corpus[i].Id, StringComparer.Ordinal)
            .Take(Math.Max(12, topK))
            .ToArray();
        var bm25Ranks = new Dictionary<int, int>(bm25Order.Length);
        for (var r = 0; r < bm25Order.Length; r++) bm25Ranks[bm25Order[r]] = r + 1;

        var effectiveDenseFloor = corpusCentroid is not null && minBm25OrDenseFloor > 0.5
            ? 0.25 // Calibrated isotropic threshold after ABTT centering
            : minBm25OrDenseFloor;
        var denseOrder = hasDense
            ? Enumerable.Range(0, corpus.Count)
                .Where(i => denseScores[i] > 0.0 && denseScores[i] >= effectiveDenseFloor)
                .OrderByDescending(i => denseScores[i])
                .ThenBy(i => corpus[i].Id, StringComparer.Ordinal)
                .Take(Math.Max(12, topK))
                .ToArray()
            : [];
        var denseRanks = new Dictionary<int, int>(denseOrder.Length);
        for (var r = 0; r < denseOrder.Length; r++) denseRanks[denseOrder[r]] = r + 1;

        // 3. Fuse via Reciprocal Rank Fusion (RRF)
        var hits = new List<HybridRankedHit>(corpus.Count);
        for (var i = 0; i < corpus.Count; i++)
        {
            var hasBm25Hit = bm25Ranks.TryGetValue(i, out var bRank);
            var hasDenseHit = denseRanks.TryGetValue(i, out var dRank);

            if (!hasBm25Hit && !hasDenseHit) continue;

            double rrf = 0.0;
            if (hasBm25Hit) rrf += bm25Weight / (rrfK + bRank);
            if (hasDenseHit) rrf += denseWeight / (rrfK + dRank);

            hits.Add(new HybridRankedHit(
                corpus[i].Id,
                Math.Round(rrf, 6),
                Math.Round(bm25Scores[i], 4),
                Math.Round(denseScores[i], 4),
                hasBm25Hit ? bRank : int.MaxValue,
                hasDenseHit ? dRank : int.MaxValue));
        }

        return hits
            .OrderByDescending(h => h.RrfScore)
            .ThenByDescending(h => h.Bm25Score)
            .ThenByDescending(h => h.DenseScore)
            .ThenBy(h => h.Id, StringComparer.Ordinal)
            .Take(topK)
            .ToArray();
    }

    private static float[] CenterAndNormalize(float[] vector, float[] centroid)
    {
        var result = new float[vector.Length];
        double sq = 0.0;
        for (var i = 0; i < vector.Length; i++)
        {
            var v = vector[i] - centroid[i];
            result[i] = v;
            sq += v * v;
        }
        var norm = (float)Math.Sqrt(sq);
        if (norm > 1e-8f)
        {
            for (var i = 0; i < result.Length; i++) result[i] /= norm;
        }
        return result;
    }

    public static double CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0.0;
        double dot = 0.0, na = 0.0, nb = 0.0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        var denom = Math.Sqrt(na) * Math.Sqrt(nb);
        return denom > 1e-12 ? dot / denom : 0.0;
    }
}
