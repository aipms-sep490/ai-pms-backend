using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AIPMS.AI.Configuration;
using AIPMS.Application.Features.AiAssistant.Abstractions;
using Microsoft.Extensions.Options;

namespace AIPMS.AI.Providers;

public sealed class OpenAiTextGenerationProvider(
    HttpClient http,
    IOptions<AiAssistantOptions> settings) : IAiTextGenerationProvider, IAiVisionProvider, IAiStreamingProvider
{
    // Assistant responses are parsed JSON. Keep default completions bounded at 1,200 tokens
    // while giving explicit structured setup/diagnostic plans enough room so JSON is not truncated.
    private readonly AiAssistantOptions options = settings.Value;

    private int ResolveMaxTokens(string systemPrompt)
    {
        var configured = Math.Clamp(options.OpenAi.MaxCompletionTokens, 256, 8192);
        if (systemPrompt.Contains("TOPIC_BATCH_SETUP", StringComparison.Ordinal)
            || systemPrompt.Contains("KNOWLEDGE_DOC_INGEST", StringComparison.Ordinal)
            || systemPrompt.Contains("PROJECT_SETUP", StringComparison.Ordinal)
            || systemPrompt.Contains("RUBRIC_SETUP", StringComparison.Ordinal)
            || systemPrompt.Contains("REVIEW_GATE_SETUP", StringComparison.Ordinal)
            || systemPrompt.Contains("COLD_TEMPLATE_SETUP", StringComparison.Ordinal)
            || systemPrompt.Contains("MILESTONE_TEMPLATE_SETUP", StringComparison.Ordinal)
            || systemPrompt.Contains("WORK_PLAN", StringComparison.Ordinal))
            return Math.Max(configured, 6000);
        if (systemPrompt.Contains("MEETING_AI_MINUTES", StringComparison.Ordinal)
            || systemPrompt.Contains("MEETING_AI_COACH", StringComparison.Ordinal)
            || systemPrompt.Contains("AI_SUITE_", StringComparison.Ordinal)
            || systemPrompt.Contains("structuredReport", StringComparison.Ordinal)
            || systemPrompt.Contains("MEETING_AI_PULSE", StringComparison.Ordinal)
            || systemPrompt.Contains("MEETING_AI_ASK", StringComparison.Ordinal)
            || systemPrompt.Contains("DELIVERABLE_REVIEW", StringComparison.Ordinal)
            || systemPrompt.Contains("TOPIC_SIMILARITY", StringComparison.Ordinal)
            || systemPrompt.Contains("CHAT_AI_", StringComparison.Ordinal))
            return Math.Max(configured, 4096);
        return Math.Max(configured, 2048);
    }

    public string ModelVersion => $"OPENAI_{options.OpenAi.Model}";
    public string ConfigurationVersion => $"OPENAI_T{options.TimeoutSeconds}";

    private bool IsAnthropicMessagesEndpoint =>
        options.OpenAi.Endpoint.TrimEnd('/').EndsWith("/messages", StringComparison.OrdinalIgnoreCase);

    private static string BuildAnthropicUserText(string systemPrompt, string userPrompt) =>
        systemPrompt.Contains("JSON", StringComparison.OrdinalIgnoreCase)
            ? userPrompt + "\n\n[OUTPUT REQUIREMENT]: Reply in Vietnamese (unless the user wrote a full English question). Output ONLY a single compact, valid raw JSON object starting with '{' and ending with '}' matching the requested schema. No greeting, no prose before or after, no markdown code fences."
            : userPrompt;

    private static object BuildAnthropicUserContent(string systemPrompt, string userPrompt, IReadOnlyList<AiImageInput> images)
    {
        var finalText = BuildAnthropicUserText(systemPrompt, userPrompt);
        if (images.Count == 0) return finalText;
        var blocks = new List<object> { new { type = "text", text = finalText } };
        blocks.AddRange(images.Select(image => (object)new
        {
            type = "image",
            source = new
            {
                type = "base64",
                media_type = image.MediaType,
                data = Convert.ToBase64String(image.Content)
            }
        }));
        return blocks;
    }

    public async Task<string> GenerateStreamingAsync(string systemPrompt, string userPrompt, IReadOnlyList<AiImageInput> images,
        Func<string, Task> onDelta, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.OpenAi.ApiKey)) throw new InvalidOperationException("OpenAI API key is not configured.");
        if (IsAnthropicMessagesEndpoint)
            return await GenerateAnthropicStreamingAsync(systemPrompt, userPrompt, images, onDelta, cancellationToken);

        var content = new List<object> { new { type = "text", text = userPrompt } };
        content.AddRange(images.Select(image => (object)new { type = "image_url", image_url = new { url = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Content)}" } }));
        using var request = new HttpRequestMessage(HttpMethod.Post, options.OpenAi.Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.OpenAi.ApiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(new {
            model = options.OpenAi.Model, temperature = 0.1, stream = true,
            max_tokens = ResolveMaxTokens(systemPrompt),
            messages = new object[] { new { role = "system", content = systemPrompt }, new { role = "user", content = (object)content } }
        }), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 120)));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var output = new StringBuilder();
        var finished = false;
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.Length > 64000) throw new JsonException("Provider frame too large.");
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (string.IsNullOrWhiteSpace(data)) continue;
            if (data == "[DONE]") return output.ToString();
            if (!data.StartsWith('{')) continue;
            JsonDocument frame;
            try { frame = JsonDocument.Parse(data); }
            catch (JsonException) { continue; }
            using (frame)
            {
                if (!frame.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) continue;
                if (choices[0].TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.GetString() is "stop" or "length") finished = true;
                if (!choices[0].TryGetProperty("delta", out var delta) || !delta.TryGetProperty("content", out var text) || text.ValueKind != JsonValueKind.String) continue;
                var value = text.GetString() ?? "";
                output.Append(value);
                if (output.Length > 48000) throw new JsonException("Provider output too large.");
                await onDelta(value);
            }
        }
        // OpenAI-compatible routers may close after finish_reason=stop without a [DONE] sentinel.
        if (finished) return output.ToString();
        throw new IOException("Provider stream ended before completion.");
    }

    private static string BuildAnthropicSystemPrompt(string systemPrompt) =>
        systemPrompt.Contains("JSON", StringComparison.OrdinalIgnoreCase)
            ? systemPrompt + "\n\nCRITICAL OUTPUT FORMAT: Respond with ONLY a single raw JSON object starting with '{' and ending with '}'. Do NOT include any greeting, explanation, or markdown code fences outside the JSON object."
            : systemPrompt;

    private async Task<string> GenerateAnthropicStreamingAsync(string systemPrompt, string userPrompt, IReadOnlyList<AiImageInput> images,
        Func<string, Task> onDelta, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, options.OpenAi.Endpoint);
        request.Headers.TryAddWithoutValidation("x-api-key", options.OpenAi.ApiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            model = options.OpenAi.Model,
            temperature = 0.1,
            stream = true,
            max_tokens = ResolveMaxTokens(systemPrompt),
            system = BuildAnthropicSystemPrompt(systemPrompt),
            messages = new object[] { new { role = "user", content = BuildAnthropicUserContent(systemPrompt, userPrompt, images) } }
        }), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 120)));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var output = new StringBuilder();
        var finished = false;
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.Length > 64000) throw new JsonException("Provider frame too large.");
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (string.IsNullOrWhiteSpace(data) || !data.StartsWith('{')) continue;
            JsonDocument frame;
            try { frame = JsonDocument.Parse(data); }
            catch (JsonException) { continue; }
            using (frame)
            {
                if (!frame.RootElement.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String) continue;
                var frameType = typeProp.GetString();
                if (frameType == "message_stop")
                {
                    finished = true;
                    return output.ToString();
                }
                if (frameType == "content_block_delta"
                    && frame.RootElement.TryGetProperty("delta", out var delta)
                    && delta.TryGetProperty("text", out var text)
                    && text.ValueKind == JsonValueKind.String)
                {
                    var value = text.GetString() ?? "";
                    output.Append(value);
                    if (output.Length > 48000) throw new JsonException("Provider output too large.");
                    await onDelta(value);
                }
            }
        }
        if (finished || output.Length > 0) return output.ToString();
        throw new IOException("Provider stream ended before completion.");
    }

    public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default) =>
        IsAnthropicMessagesEndpoint
            ? GenerateAnthropicAsync(systemPrompt, BuildAnthropicUserText(systemPrompt, userPrompt), cancellationToken)
            : GenerateAsync(systemPrompt, userPrompt, cancellationToken);

    public Task<string> GenerateWithImagesAsync(string systemPrompt, string userPrompt, IReadOnlyList<AiImageInput> images, CancellationToken cancellationToken = default)
    {
        if (IsAnthropicMessagesEndpoint)
            return GenerateAnthropicAsync(systemPrompt, BuildAnthropicUserContent(systemPrompt, userPrompt, images), cancellationToken);

        var content = new List<object> { new { type = "text", text = userPrompt } };
        content.AddRange(images.Select(image => (object)new
        {
            type = "image_url",
            image_url = new { url = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Content)}" }
        }));
        return GenerateAsync(systemPrompt, content, cancellationToken);
    }

    private async Task<string> GenerateAnthropicAsync(string systemPrompt, object userContent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.OpenAi.ApiKey))
            throw new InvalidOperationException("OpenAI API key is not configured.");

        using var request = new HttpRequestMessage(HttpMethod.Post, options.OpenAi.Endpoint);
        request.Headers.TryAddWithoutValidation("x-api-key", options.OpenAi.ApiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            model = options.OpenAi.Model,
            temperature = 0.1,
            max_tokens = ResolveMaxTokens(systemPrompt),
            system = BuildAnthropicSystemPrompt(systemPrompt),
            messages = new object[] { new { role = "user", content = userContent } }
        }), Encoding.UTF8, "application/json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 120)));
        using var response = await http.SendAsync(request, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(body);
        var sb = new StringBuilder();
        if (json.RootElement.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contentArr.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var t) && t.GetString() == "text"
                    && block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    sb.Append(txt.GetString());
                }
            }
        }
        return sb.ToString();
    }

    private async Task<string> GenerateAsync(string systemPrompt, object userContent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.OpenAi.ApiKey))
            throw new InvalidOperationException("OpenAI API key is not configured.");

        using var request = new HttpRequestMessage(HttpMethod.Post, options.OpenAi.Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.OpenAi.ApiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            model = options.OpenAi.Model,
            temperature = 0.1,
            max_tokens = ResolveMaxTokens(systemPrompt),
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userContent }
            }
        }), Encoding.UTF8, "application/json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 120)));
        using var response = await http.SendAsync(request, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}
