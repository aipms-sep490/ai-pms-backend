using AIPMS.AI.Configuration;
using AIPMS.Application.Abstractions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AIPMS.AI.Embeddings;

/// <summary>
/// In-process local ONNX multilingual transformer embedding provider
/// (Transfer Learning via pretrained intfloat/multilingual-e5-small INT8, 384-dim).
/// Uses pure C# Viterbi Unigram SentencePiece tokenization over HuggingFace
/// `tokenizer.json` + ONNX Runtime CPU execution.
/// Gracefully falls back to HashedNgramEmbeddingProvider if model files are absent.
/// </summary>
public sealed class OnnxMultilingualEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private const int VectorDim = 384;

    private readonly InferenceSession? session;
    private readonly XlmrUnigramTokenizer? tokenizer;
    private readonly int maxSeqLen;
    private readonly string modelId;
    private readonly ILogger<OnnxMultilingualEmbeddingProvider> logger;

    public string ModelId => IsSemanticActive ? modelId : "hashed-ngram-fallback-384";
    public int Dimension => VectorDim;
    public bool IsSemanticActive => session is not null && tokenizer is not null;

    public OnnxMultilingualEmbeddingProvider(
        IOptions<AiAssistantOptions> options,
        ILogger<OnnxMultilingualEmbeddingProvider> logger)
    {
        this.logger = logger;
        var cfg = options.Value.Embedding;
        maxSeqLen = Math.Clamp(cfg.MaxSequenceLength, 32, 512);
        modelId = string.IsNullOrWhiteSpace(cfg.ModelName) ? "intfloat/multilingual-e5-small-int8" : cfg.ModelName;

        foreach (var dir in ResolveCandidateDirs(cfg.ModelPath))
        {
            var onnxPath = Path.Combine(dir, "model_quantized.onnx");
            var tokJsonPath = Path.Combine(dir, "tokenizer.json");
            if (!File.Exists(onnxPath) || !File.Exists(tokJsonPath)) continue;

            try
            {
                tokenizer = XlmrUnigramTokenizer.LoadFromTokenizerJson(tokJsonPath);
                var sessionOpts = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                    InterOpNumThreads = 1
                };
                session = new InferenceSession(onnxPath, sessionOpts);
                logger.LogInformation("Loaded local ONNX multilingual embedding model from {ModelDir} ({ModelId}).", dir, modelId);
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load local ONNX embedding model from {ModelDir}; trying next candidate.", dir);
                session?.Dispose();
                session = null;
                tokenizer = null;
            }
        }

        if (!IsSemanticActive)
        {
            logger.LogWarning("Local ONNX multilingual embedding model not found; using HashedNgram fallback.");
        }
    }

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) =>
        Task.FromResult(EmbedWithPrefix("query: ", text));

    public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default) =>
        Task.FromResult(EmbedWithPrefix("passage: ", text));

    private float[] EmbedWithPrefix(string prefix, string text)
    {
        if (!IsSemanticActive || string.IsNullOrWhiteSpace(text))
            return HashedNgramEmbeddingProvider.Embed(text);

        try
        {
            var trimmed = text.Trim();
            var prefixed = prefix + (trimmed.Length > 2500 ? trimmed[..2500] : trimmed);
            var inputIds = tokenizer!.Encode(prefixed, maxSeqLen);
            var seqLen = inputIds.Length;

            var attentionMask = new long[seqLen];
            Array.Fill(attentionMask, 1L);
            var tokenTypeIds = new long[seqLen];

            var dims = new[] { 1, seqLen };
            var inputs = new List<NamedOnnxValue>(3)
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, dims)),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, dims)),
                NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, dims)),
            };

            using var results = session!.Run(inputs);
            var hidden = results[0].AsTensor<float>(); // [1, seqLen, 384]
            var pooled = new float[VectorDim];

            for (var t = 0; t < seqLen; t++)
            {
                for (var d = 0; d < VectorDim; d++)
                    pooled[d] += hidden[0, t, d];
            }

            var invLen = 1.0f / seqLen;
            double sq = 0;
            for (var d = 0; d < VectorDim; d++)
            {
                pooled[d] *= invLen;
                sq += pooled[d] * pooled[d];
            }

            var norm = (float)Math.Sqrt(sq);
            if (norm > 1e-8f)
            {
                for (var d = 0; d < VectorDim; d++) pooled[d] /= norm;
            }
            return pooled;
        }
        catch (Exception ex)
        {
            // Never mix incompatible HashedNgram vectors into an active E5 ONNX vector space;
            // return a zero vector so dense cosine is 0 and BM25 lexical ranking safely handles the query.
            logger.LogWarning(ex, "ONNX embedding inference failed; returning zero vector to avoid vector-space mismatch.");
            return new float[VectorDim];
        }
    }

    private static IEnumerable<string> ResolveCandidateDirs(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath)) yield return configuredPath;
        yield return "/var/lib/aipms/models/multilingual-e5-small";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            yield return Path.Combine(home, ".local", "share", "aipms", "models", "multilingual-e5-small");
        yield return Path.Combine(AppContext.BaseDirectory, "Models", "multilingual-e5-small");
    }

    public void Dispose() => session?.Dispose();
}
