using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

/// <summary>
/// Shared Unicode-safe token-boundary discipline scope classifier replacing loose substring checks
/// (prevents false positives such as "BUSINESS" matching "IS"/"SE", "ECONOMICS" matching "CS",
/// "HOSPITALITY" matching "IT", or Vietnamese diacritics like "Đất đai" / "Địa chất" creating fake token boundaries).
/// </summary>
internal static partial class DisciplineScopeResolver
{
    [GeneratedRegex(@"(?<![A-Z0-9])(MKT|DM|MARCOM)\d*(?![A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex MarketingCodeRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])(MARKETING|BRAND(ING)?|COMMUNICATION(S)?|DIGITAL[\s_-]+MEDIA|TRUYEN[\s_-]+THONG|THUONG[\s_-]+HIEU|QUANG[\s_-]+CAO)(?![A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex MarketingNameRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])(IT|SE|CS|IS|AI|DS|IA|CNTT|KTPM|KHMT|HTTT)\d*(?![A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex ItCodeRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])(SOFTWARE|COMPUTER|INFORMATION[\s_-]+TECH(NOLOGY)?|INFORMATION[\s_-]+SYSTEM(S)?|ARTIFICIAL[\s_-]+INTELLIGENCE|DATA[\s_-]+SCIENCE|CONG[\s_-]+NGHE[\s_-]+THONG[\s_-]+TIN|KY[\s_-]+THUAT[\s_-]+PHAN[\s_-]+MEM|KHOA[\s_-]+HOC[\s_-]+MAY[\s_-]+TINH|HE[\s_-]+THONG[\s_-]+THONG[\s_-]+TIN|TRI[\s_-]+TUE[\s_-]+NHAN[\s_-]+TAO|AN[\s_-]+TOAN[\s_-]+THONG[\s_-]+TIN)(?![A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex ItNameRegex();

    internal static string NormalizeForMatching(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var previousWasSpace = true;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            var mapped = ch switch
            {
                'đ' or 'Đ' => 'D',
                _ => ch
            };

            if (char.IsWhiteSpace(mapped))
            {
                if (!previousWasSpace)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }
                continue;
            }

            sb.Append(char.ToUpperInvariant(mapped));
            previousWasSpace = false;
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }

    private static bool IsMarketingNormalized(string normalized) =>
        MarketingCodeRegex().IsMatch(normalized) || MarketingNameRegex().IsMatch(normalized);

    private static bool IsItNormalized(string normalized) =>
        ItCodeRegex().IsMatch(normalized) || ItNameRegex().IsMatch(normalized);

    public static bool MatchesDiscipline(string channelScope, string? majorCode, string? majorName)
    {
        var scope = channelScope?.Trim().ToUpperInvariant() ?? "";
        if (scope == "GENERAL") return true;

        var normalized = NormalizeForMatching($"{majorCode ?? ""} {majorName ?? ""}");
        if (string.IsNullOrEmpty(normalized)) return false;

        var isMkt = IsMarketingNormalized(normalized);
        if (scope == "MKT") return isMkt;
        if (scope == "IT") return !isMkt && IsItNormalized(normalized);
        return false;
    }

    public static bool MatchesAnyDiscipline(string trackScope, IEnumerable<(string? Code, string? Name)> majors)
    {
        var scope = trackScope?.Trim().ToUpperInvariant() ?? "";
        if (scope == "GENERAL") return true;
        if (majors is null) return false;
        return majors.Any(m => MatchesDiscipline(scope, m.Code, m.Name));
    }

    public static bool MatchesAnyDiscipline(string trackScope, IEnumerable<M.Major> majors)
    {
        var scope = trackScope?.Trim().ToUpperInvariant() ?? "";
        if (scope == "GENERAL") return true;
        if (majors is null) return false;
        return majors.Any(m => MatchesDiscipline(scope, m.Code, m.Name));
    }
}
