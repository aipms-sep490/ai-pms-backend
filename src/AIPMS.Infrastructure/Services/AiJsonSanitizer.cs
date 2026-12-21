using System;
using System.Text.Json;

namespace AIPMS.Infrastructure.Services;

internal static class AiJsonSanitizer
{
    /// <summary>
    /// Strips optional Markdown code fences (```json ... ```) or brief wrapper text
    /// around a valid JSON object emitted by LLM providers (OpenAI / Anthropic).
    /// </summary>
    internal static string ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim();

        // 1. Direct leading code fence
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = text.IndexOf('\n');
            if (firstNewLine < 0) return text;
            var body = text[(firstNewLine + 1)..];
            var closingFence = body.LastIndexOf("```", StringComparison.Ordinal);
            if (closingFence >= 0)
            {
                text = body[..closingFence].Trim();
            }
        }
        else
        {
            // 2. Embedded ```json ... ``` fence after introductory text
            var fenceStart = text.IndexOf("```json", StringComparison.OrdinalIgnoreCase);
            if (fenceStart < 0) fenceStart = text.IndexOf("```", StringComparison.Ordinal);
            if (fenceStart >= 0)
            {
                var lineEnd = text.IndexOf('\n', fenceStart);
                if (lineEnd >= 0)
                {
                    var closingFence = text.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
                    if (closingFence > lineEnd)
                    {
                        var candidate = text[(lineEnd + 1)..closingFence].Trim();
                        if (candidate.StartsWith('{') && candidate.EndsWith('}'))
                        {
                            return candidate;
                        }
                    }
                }
            }
        }

        if (text.StartsWith('{') && text.EndsWith('}')) return text;

        // 3. Fallback: extract outermost {...} only if it parses as a valid JSON object
        var firstBrace = text.IndexOf('{');
        var lastBrace = text.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            var candidate = text[firstBrace..(lastBrace + 1)].Trim();
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return candidate;
                }
            }
            catch (JsonException)
            {
                // Keep original text so callers preserve normal error/plain-text handling.
            }
        }

        return text;
    }
}
