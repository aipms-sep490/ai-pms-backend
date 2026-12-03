using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AIPMS.Infrastructure.Services.Projects;

/// <summary>
/// BUG-11: Shared token-boundary discipline scope classifier replacing loose substring checks
/// (prevents false positives such as "BUSINESS" matching "IS"/"SE", "ECONOMICS" matching "CS",
/// or "HOSPITALITY" matching "IT").
/// </summary>
internal static partial class DisciplineScopeResolver
{
    [GeneratedRegex(@"(^|[^A-Z0-9])(MKT|MARKETING|BRAND|COMMUNICATION|DIGITAL[\s_-]+MEDIA|DM|MARCOM)([^A-Z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarketingRegex();

    [GeneratedRegex(@"(^|[^A-Z0-9])(IT|SE|CS|IS|AI|DS|IA|CNTT|KTPM|KHMT|HTTT|SOFTWARE|COMPUTER|INFORMATION[\s_-]+TECH|INFORMATION[\s_-]+SYSTEM)([^A-Z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItRegex();

    public static bool MatchesDiscipline(string channelScope, string? majorCode, string? majorName)
    {
        var scope = channelScope?.Trim().ToUpperInvariant() ?? "";
        if (scope == "GENERAL") return true;

        var combined = $"{majorCode ?? ""} {majorName ?? ""}".Trim();
        if (string.IsNullOrWhiteSpace(combined)) return false;

        var isMkt = MarketingRegex().IsMatch(combined);
        if (scope == "MKT") return isMkt;
        if (scope == "IT") return !isMkt && ItRegex().IsMatch(combined);
        return false;
    }

    public static bool MatchesAnyDiscipline(string channelScope, IEnumerable<(string? Code, string? Name)> majors)
    {
        var scope = channelScope?.Trim().ToUpperInvariant() ?? "";
        if (scope == "GENERAL") return true;
        return majors.Any(m => MatchesDiscipline(scope, m.Code, m.Name));
    }
}
