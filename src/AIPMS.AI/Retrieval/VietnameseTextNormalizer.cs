using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AIPMS.AI.Retrieval;

/// <summary>
/// Vietnamese diacritic-insensitive normalizer and tokenizer used by Okapi BM25
/// and hashed n-gram fallback embeddings.
/// </summary>
public static partial class VietnameseTextNormalizer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "toi", "minh", "ban", "can", "phai", "nhung", "nao", "gi", "cua", "voi", "cho", "cac",
        "mot", "duoc", "khong", "hay", "dang", "the", "nay", "la", "va", "hoac", "trong", "khi",
        "neu", "thi", "ve", "tu", "den", "co", "khong", "bao", "nhieu", "nhu", "sao", "tai",
        "what", "how", "when", "where", "who", "which", "please", "the", "and", "for", "with", "about", "are", "is"
    };

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            var mapped = ch switch
            {
                'đ' or 'Đ' => 'd',
                _ => char.ToLowerInvariant(ch)
            };
            sb.Append(mapped);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public static string[] Tokenize(string? text, bool removeStopWords = true)
    {
        var normalized = Normalize(text);
        if (normalized.Length == 0) return [];
        var matches = TokenRegex().Matches(normalized);
        var tokens = new List<string>(matches.Count);
        foreach (Match m in matches)
        {
            var tok = m.Value;
            if (tok.Length < 2) continue;
            if (removeStopWords && StopWords.Contains(tok)) continue;
            tokens.Add(tok);
        }
        return tokens.ToArray();
    }
}
