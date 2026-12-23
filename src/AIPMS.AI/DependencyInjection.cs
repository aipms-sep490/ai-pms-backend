using AIPMS.AI.Configuration;
using AIPMS.AI.Embeddings;
using AIPMS.AI.Providers;
using AIPMS.AI.Retrieval;
using AIPMS.AI.Services;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Features.AiAssistant.Abstractions;
using AIPMS.Application.Features.AiAssistant.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIPMS.AI;

public static class DependencyInjection
{
    public static IServiceCollection AddAI(this IServiceCollection services)
    {
        services.AddOptions<AiAssistantOptions>().BindConfiguration(AiAssistantOptions.SectionName);
        services.AddTransient<IProgressAnalysisService, RuleBasedProgressAnalysisService>();
        services.TryAddSingleton<IMlProgressRiskPredictor, OnnxProgressRiskPredictor>();
        services.TryAddSingleton<IHybridTextRetriever, Bm25HybridRrfRetriever>();
        services.AddHttpClient("AiEmbedding");
        services.TryAddSingleton<IEmbeddingProvider>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<AiAssistantOptions>>();
            var mode = opts.Value.Embedding.Provider;
            if (string.Equals(mode, "OpenAI", StringComparison.OrdinalIgnoreCase))
            {
                return new OpenAiEmbeddingProvider(
                    sp.GetRequiredService<IHttpClientFactory>(),
                    opts,
                    sp.GetRequiredService<ILogger<OpenAiEmbeddingProvider>>());
            }
            if (string.Equals(mode, "HashedNgram", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                return new HashedNgramEmbeddingProvider();
            }
            return new OnnxMultilingualEmbeddingProvider(
                opts,
                sp.GetRequiredService<ILogger<OnnxMultilingualEmbeddingProvider>>());
        });
        services.TryAddScoped<IAiContextRetriever, AiContextRetriever>();
        services.AddHttpClient<OpenAiTextGenerationProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(130);
        });
        services.AddScoped<IAiTextGenerationProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AiAssistantOptions>>().Value;
            return string.Equals(options.Provider, "OpenAI", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(options.OpenAi.ApiKey)
                ? sp.GetRequiredService<OpenAiTextGenerationProvider>()
                : new GroundedAiTextGenerationProvider(options);
        });
        services.AddScoped<AiAssistantService>();
        services.TryAddScoped<IAiAssistantService, AiAssistantService>();
        return services;
    }
}
