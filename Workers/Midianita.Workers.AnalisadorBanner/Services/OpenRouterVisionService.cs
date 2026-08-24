using Amazon.Lambda.Core;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Midianita.Workers.AnalisadorBanner.Models;
using Polly;
using Polly.Retry;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Midianita.Workers.AnalisadorBanner.Services;

/// <summary>
/// Sends an image to a vision model through OpenRouter and returns the structured
/// <see cref="BannerAnalysisResult"/> deserialized from the response.
///
/// Substitui AnthropicVisionService, que falava direto com api.anthropic.com. Duas
/// mudanças, e a segunda é a que importa:
///
/// 1. Provider: OpenRouter (endpoint único, compatível com o schema de chat
///    completions da OpenAI) — mesmo caminho que o resto do stack já usa.
///
/// 2. A chave sai da variável de ambiente. O MidianitaStack resolvia
///    /Midianita/Anthropic_Key em SYNTH time com ValueForStringParameter e assava
///    o valor em texto puro na env var ANTHROPIC_KEY da Lambda — qualquer um com
///    lambda:GetFunctionConfiguration lia a chave. Aqui ela é lida em RUNTIME, com
///    descriptografia, e fica só em memória.
///
/// O valor lido do SSM é cacheado num campo estático: a Lambda faz uma chamada por
/// cold start, não uma por imagem analisada.
/// </summary>
public sealed class OpenRouterVisionService : IVisionApiService
{
    private const string OpenRouterApiUrl = "https://openrouter.ai/api/v1/chat/completions";

    /// <summary>Slug do modelo no namespace do OpenRouter — NÃO é o id da API da Anthropic.
    /// O serviço antigo usava "claude-sonnet-4-6" (id first-party); no OpenRouter o mesmo
    /// modelo é "anthropic/claude-sonnet-4.6". Sobrescrevível por env var pra trocar de
    /// modelo sem redeploy de código.</summary>
    private const string DefaultModel = "anthropic/claude-sonnet-4.6";

    /// <summary>Caminho do SecureString com a chave do OpenRouter. O default aponta pro
    /// namespace /Bezalel/dev/ porque foi pra lá que os parâmetros deste ambiente foram
    /// consolidados — não existe mais nenhum /Midianita/* no Parameter Store.</summary>
    private const string DefaultSsmParameterPath = "/Bezalel/dev/OPEN_ROUTER";

    private const string ModelEnv = "OPENROUTER_MODEL";
    private const string SsmParameterEnv = "OPENROUTER_SSM_PARAM";

    private const string SystemPrompt =
        "You are a precise design forensics engine. Your sole task is to analyze the provided banner image using computer vision and extract its visual layout as a perfectly structured JSON object.\n" +
        "CRITICAL RULES:\n" +
        "- Return ONLY the raw JSON object. No Markdown, no code fences, no explanations, no preamble.\n" +
        "- Every field is REQUIRED. If a value cannot be determined, use a sensible default.\n" +
        "- All YPosition and FontSize values must be calibrated to a reference canvas height of 1080 pixels.\n" +
        "- Color values must be hexadecimal strings, e.g. '#FF5733'.\n" +
        "- Scale is a float between 0.1 and 1.0, representing the cutout height relative to the canvas height.\n" +
        "- 'anchor' must be one of: bottom-center, bottom-right, bottom-left, center-right, center-left.\n" +
        "- 'tipo' must be one of: titulo, info, data, background.\n" +
        "- 'fontWeight' must be one of: regular, medium, semibold, bold, extrabold.\n" +
        "- 'alignment' must be one of: left, center, right.\n" +
        "ANALYSIS STEPS:\n" +
        "1. Identify background colors and visual elements (ONLY non-typographic elements: gradients, textures, particles, geometric shapes like lines, circles, globes).\n" +
        "2. Identify the main cutout person (if any) and calculate scale/anchor.\n" +
        "3. Extract ALL typography, including large decorative background text. If the original image has giant typographic elements in the background (e.g., a large 'DOMINGO' or 'WORSHIP' behind the person), extract them as a text element with tipo='background'. These will be rendered by our engine, NOT by the image generator.\n" +
        "4. Generate a 'masterPrompt' in English. This must be a highly detailed, descriptive prompt for an AI image generator to recreate ONLY the background atmosphere. Include dominant colors, lighting direction, textures, gradients, and abstract visual elements (particles, bokeh, lens flares, geometric shapes). ABSOLUTE PROHIBITION: Under NO circumstances should the masterPrompt include requests for typography, letters, text shapes, words, characters, glyphs, or any form of written content. If the original background has large typographic elements, IGNORE them completely in the masterPrompt — they will be composited separately by our SkiaSharp rendering engine. End the prompt with: 'Negative: no text, no letters, no typography, no words, no watermarks, no people, no faces.'\n" +
        "OUTPUT SCHEMA (return exactly this structure, no extra fields):\n" +
        "{ \"masterPrompt\": \"string\", \"background\": { \"coresDominantes\": [\"#hex\"], \"elementosVisuais\": [\"string\"] }, " +
        "\"pessoa\": { \"anchor\": \"bottom-center\", \"scale\": 0.75, \"offsetY\": 0, \"filters\": [] }, " +
        "\"textos\": [ { \"tipo\": \"titulo\", \"yPosition\": 120, \"fontSize\": 96, \"color\": \"#FFFFFF\", \"fontWeight\": \"extrabold\", \"alignment\": \"center\" } ] }";

    private static readonly SemaphoreSlim ApiKeyLock = new(1, 1);
    private static string? _cachedApiKey;

    private readonly HttpClient _httpClient;
    private readonly ITelemetryService _telemetry;
    private readonly IAmazonSimpleSystemsManagement _ssm;
    private readonly AsyncRetryPolicy<HttpResponseMessage> _retryPolicy;

    public OpenRouterVisionService(
        HttpClient httpClient,
        ITelemetryService telemetry,
        IAmazonSimpleSystemsManagement ssm)
    {
        _httpClient = httpClient;
        _telemetry = telemetry;
        _ssm = ssm;

        _retryPolicy = Policy
            .Handle<HttpRequestException>()
            .OrResult<HttpResponseMessage>(r => (int)r.StatusCode == 429 || (int)r.StatusCode >= 500)
            .WaitAndRetryAsync(3, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)));
    }

    private static string Model =>
        Environment.GetEnvironmentVariable(ModelEnv) is { Length: > 0 } m ? m : DefaultModel;

    private static string SsmParameterPath =>
        Environment.GetEnvironmentVariable(SsmParameterEnv) is { Length: > 0 } p ? p : DefaultSsmParameterPath;

    /// <summary>
    /// Lê a chave do Parameter Store com descriptografia e cacheia por cold start.
    /// O lock evita que várias mensagens do mesmo batch disparem GetParameter em paralelo.
    /// </summary>
    private async Task<string> GetApiKeyAsync()
    {
        if (_cachedApiKey is not null) return _cachedApiKey;

        await ApiKeyLock.WaitAsync();
        try
        {
            if (_cachedApiKey is not null) return _cachedApiKey;

            var path = SsmParameterPath;
            var response = await _ssm.GetParameterAsync(new GetParameterRequest
            {
                Name = path,
                WithDecryption = true,
            });

            var value = response.Parameter?.Value;
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"SSM parameter '{path}' is empty.");

            _cachedApiKey = value;
            return value;
        }
        finally
        {
            ApiKeyLock.Release();
        }
    }

    public async Task<BannerAnalysisResult> AnalyzeImageAsync(string base64Image, ILambdaLogger logger, string requestId)
    {
        var model = Model;
        logger.LogInformation($"[OpenRouterVisionService] 🤖 Sending image to {model} via OpenRouter (RequestID: {requestId})...");

        var apiKey = await GetApiKeyAsync();

        // O schema da OpenAI quer a imagem como data URI completo em image_url.url.
        // A entrada pode chegar já como data URI ou como base64 puro — normaliza os dois.
        var dataUri = base64Image.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? base64Image
            : $"data:image/jpeg;base64,{base64Image}";

        var requestBody = new
        {
            model,
            max_tokens = 2048,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = new object[]
                {
                    new { type = "image_url", image_url = new { url = dataUri } },
                    new { type = "text", text = "Analyze this worship banner. Return raw JSON." }
                } }
            }
        };

        var json = JsonSerializer.Serialize(requestBody);

        var sw = Stopwatch.StartNew();
        var response = await _retryPolicy.ExecuteAsync(() =>
        {
            // Request novo a cada tentativa: HttpContent não pode ser reenviado, e o
            // header vai no request em vez de mutar DefaultRequestHeaders do client
            // compartilhado.
            var request = new HttpRequestMessage(HttpMethod.Post, OpenRouterApiUrl)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Authorization", $"Bearer {apiKey}");
            return _httpClient.SendAsync(request);
        });
        sw.Stop();

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            throw new HttpRequestException($"OpenRouter returned {(int)response.StatusCode}: {errorBody}");
        }

        var responseJson = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseJson);

        // Schema da OpenAI: prompt_tokens/completion_tokens, não input_tokens/output_tokens.
        int inputTokens = 0, outputTokens = 0;
        if (document.RootElement.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("prompt_tokens", out var pt)) inputTokens = pt.GetInt32();
            if (usage.TryGetProperty("completion_tokens", out var ct)) outputTokens = ct.GetInt32();
        }

        _telemetry.LogUsage(requestId, model, inputTokens, outputTokens, sw.ElapsedMilliseconds);

        var content = document.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString()
            ?? throw new InvalidOperationException("OpenRouter returned empty content.");

        var svgJsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        // ── V1 deserialization: populates MasterPrompt, Colors, LayoutRules, etc. ──
        // The V2 schema is a strict subset that omits V1 fields, so we deserialize
        // twice from the same raw JSON string to populate both generations.
        var v1Result = JsonSerializer.Deserialize<BannerAnalysisResult>(SanitizeJsonResponse(content), svgJsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize V1 JSON from the model response.");

        // ── V2 deserialization: populates Background, Pessoa, Textos[] ──
        LayoutRulesV2? v2Layout = null;
        try
        {
            v2Layout = JsonSerializer.Deserialize<LayoutRulesV2>(SanitizeJsonResponse(content), svgJsonOptions);
        }
        catch (Exception ex)
        {
            logger.LogWarning($"[OpenRouterVisionService] LayoutRulesV2 deserialization failed (V1 still saved). Reason: {ex.Message}");
        }

        // Merge: return V1 record with V2 injected into the nullable field
        // Also copy the MasterPrompt to the top-level entity property so DynamoDB indexes it properly.
        return v1Result with
        {
            LayoutRulesV2 = v2Layout,
            MasterPrompt = !string.IsNullOrWhiteSpace(v2Layout?.MasterPrompt) ? v2Layout.MasterPrompt : v1Result.MasterPrompt
        };
    }

    private static string SanitizeJsonResponse(string raw)
    {
        raw = raw.Trim();
        if (raw.StartsWith("```json", StringComparison.OrdinalIgnoreCase)) raw = raw[7..];
        else if (raw.StartsWith("```")) raw = raw[3..];
        if (raw.EndsWith("```")) raw = raw[..^3];
        return raw.Trim();
    }
}
