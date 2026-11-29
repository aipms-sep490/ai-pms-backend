using System.Text;
using System.Text.Json;

namespace AIPMS.AI.Embeddings;

/// <summary>
/// Pure C# Viterbi Unigram SentencePiece tokenizer compatible with XLM-RoBERTa /
/// intfloat/multilingual-e5-small HuggingFace `tokenizer.json`.
/// Avoids native/BPE-only tokenizer incompatibilities and guarantees exact HF token IDs.
/// </summary>
internal sealed class XlmrUnigramTokenizer
{
    private const char MetaSpace = '\u2581'; // '▁'
    private const int BosId = 0;
    private const int EosId = 2;
    private const int UnkId = 3;
    private const double UnkPenalty = -20.0;

    private readonly Dictionary<string, (int Id, double Score)> vocab;
    private readonly int maxPieceLength;

    private XlmrUnigramTokenizer(Dictionary<string, (int Id, double Score)> vocab, int maxPieceLength)
    {
        this.vocab = vocab;
        this.maxPieceLength = maxPieceLength;
    }

    public static XlmrUnigramTokenizer LoadFromTokenizerJson(string tokenizerJsonPath)
    {
        using var fs = File.OpenRead(tokenizerJsonPath);
        using var doc = JsonDocument.Parse(fs);
        var vocabArr = doc.RootElement.GetProperty("model").GetProperty("vocab");

        var dict = new Dictionary<string, (int Id, double Score)>(vocabArr.GetArrayLength(), StringComparer.Ordinal);
        var maxLen = 1;
        var idx = 0;
        foreach (var entry in vocabArr.EnumerateArray())
        {
            var piece = entry[0].GetString() ?? "";
            var score = entry[1].GetDouble();
            if (piece.Length > 0 && !dict.ContainsKey(piece))
            {
                dict[piece] = (idx, score);
                if (piece.Length > maxLen) maxLen = piece.Length;
            }
            idx++;
        }

        return new XlmrUnigramTokenizer(dict, Math.Min(maxLen, 32));
    }

    public long[] Encode(string text, int maxSequenceLength)
    {
        var normalized = NormalizeWhitespace(text);
        if (normalized.Length == 0) return [BosId, EosId];

        var n = normalized.Length;
        var bestScore = new double[n + 1];
        var bestPrev = new int[n + 1];
        var bestTokenId = new int[n + 1];
        Array.Fill(bestScore, double.NegativeInfinity);
        bestScore[0] = 0.0;

        for (var i = 0; i < n; i++)
        {
            if (double.IsNegativeInfinity(bestScore[i])) continue;

            var matchedAny = false;
            var upper = Math.Min(n, i + maxPieceLength);
            for (var end = i + 1; end <= upper; end++)
            {
                // Avoid splitting inside a UTF-16 surrogate pair
                if (end < n && char.IsLowSurrogate(normalized[end])) continue;

                var sub = normalized.Substring(i, end - i);
                if (vocab.TryGetValue(sub, out var item))
                {
                    matchedAny = true;
                    var cand = bestScore[i] + item.Score;
                    if (cand > bestScore[end])
                    {
                        bestScore[end] = cand;
                        bestPrev[end] = i;
                        bestTokenId[end] = item.Id;
                    }
                }
            }

            if (!matchedAny)
            {
                var step = (i + 1 < n && char.IsHighSurrogate(normalized[i]) && char.IsLowSurrogate(normalized[i + 1])) ? 2 : 1;
                var end = i + step;
                var cand = bestScore[i] + UnkPenalty;
                if (cand > bestScore[end])
                {
                    bestScore[end] = cand;
                    bestPrev[end] = i;
                    bestTokenId[end] = UnkId;
                }
            }
        }

        var revIds = new List<int>(Math.Min(n, maxSequenceLength));
        var cur = n;
        while (cur > 0)
        {
            var id = bestTokenId[cur];
            // Collapse consecutive <unk>
            if (id != UnkId || revIds.Count == 0 || revIds[^1] != UnkId)
                revIds.Add(id);
            cur = bestPrev[cur];
        }
        revIds.Reverse();

        var bodyLen = Math.Min(revIds.Count, Math.Max(0, maxSequenceLength - 2));
        var result = new long[bodyLen + 2];
        result[0] = BosId;
        for (var i = 0; i < bodyLen; i++) result[i + 1] = revIds[i];
        result[bodyLen + 1] = EosId;
        return result;
    }

    private static string NormalizeWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var sb = new StringBuilder(text.Length + 8);
        var inSpace = true; // Leading metaspace '▁' matches SentencePiece convention
        foreach (var ch in text.Trim().Normalize(NormalizationForm.FormKC))
        {
            if (char.IsWhiteSpace(ch))
            {
                inSpace = true;
            }
            else
            {
                if (inSpace)
                {
                    sb.Append(MetaSpace);
                    inSpace = false;
                }
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }
}
