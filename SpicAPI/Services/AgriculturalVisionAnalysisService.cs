using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

/// <summary>
/// Optional VLM integration. Requires an already running, trusted, OpenAI-compatible
/// image-capable chat-completions endpoint. The ZIP contains NO model weights/server.
/// Never equate a VLM's description with verified plant pathology.
/// </summary>
public sealed class AgriculturalVisionAnalysisService
{
    private readonly HttpClient _http;
    private readonly ILogger<AgriculturalVisionAnalysisService> _logger;
    private readonly string? _endpoint;
    private readonly string? _model;
    private readonly string? _apiKey;
    public bool IsConfigured { get; }
    public string ConfigurationStatus => IsConfigured ? "Configured (endpoint not yet verified)" :
        "Vision analysis not configured: set AgriculturalVision:Enabled=true, provide a valid HTTPS (or loopback HTTP) chat-completions endpoint, and a vision-capable Model ID.";

    public AgriculturalVisionAnalysisService(HttpClient http, IConfiguration cfg,
        ILogger<AgriculturalVisionAnalysisService> logger)
    {
        _http = http;
        _logger = logger;
        var section = cfg.GetSection("AgriculturalVision");
        _endpoint = section["Endpoint"];
        _model = section["Model"];
        _apiKey = section["ApiKey"];
        IsConfigured = bool.TryParse(section["Enabled"], out var on) && on &&
            Uri.TryCreate(_endpoint, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps ||
             (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
            !string.IsNullOrWhiteSpace(_model);
    }

    public async Task<PlantAnalysisResultDto?> TryAnalyzeAsync(
        byte[] image, string contentType, CancellationToken cancellationToken = default)
    {
        var attempt = await AnalyzeWithStatusAsync(image, contentType, cancellationToken);
        return attempt.Result;
    }

    // The reason is returned per request: never store errors in a shared HttpClient service field.
    public async Task<(PlantAnalysisResultDto? Result, string Status)> AnalyzeWithStatusAsync(
        byte[] image, string contentType, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return (null, ConfigurationStatus);
        try
        {
            var prompt = "Analyze only what is visible in this image. " +
                "Identify the main subject, including NON-agricultural objects when appropriate. " +
                "For crops identify the likely plant and plant part (fruit, leaf, tuber, seed etc). " +
                "Describe visible conditions concretely; distinguish observations from possible causes. " +
                "Do NOT claim a disease is confirmed from a single image; if unsure say Not established. " +
                "Avoid pesticide doses, chemical prescriptions, made-up confidence percentages, or invisible symptoms. " +
                "Return ONLY a JSON object with keys: imageCategory, plantName, plantPart, " +
                "healthStatus, diseaseName, assessmentStatus, message, " +
                "visibleSymptoms (array of strings), possibleCauses (array of strings), " +
                "recommendations (array of strings), prevention (array of strings). " +
                "For non-plants plantName may be the actual object name, and health/disease should be Not applicable. " +
                "Use Not identified for anything uncertain. Keep arrays concise.";

            var requestBody = new
            {
                model = _model,
                temperature = 0.1,
                max_tokens = 900,
                messages = new object[]
                {
                    new { role = "user", content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new
                        {
                            url = $"data:{contentType};base64,{Convert.ToBase64String(image)}"
                        } }
                    } }
                }
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = JsonContent.Create(requestBody)
            };
            if (!string.IsNullOrWhiteSpace(_apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            using var response = await _http.SendAsync(req, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Vision service returned HTTP {Code}", (int)response.StatusCode);
                return (null, $"Vision service returned HTTP {(int)response.StatusCode}; check its model ID, authentication, and image support.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var body = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var text = body.RootElement.GetProperty("choices")[0]
                .GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(text)) return (null, "Vision service returned no text in choices[0].message.content.");
            text = RemoveMarkdownFence(text);
            using var answer = JsonDocument.Parse(text);
            var root = answer.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "Vision response was not a JSON object.");
            var category = Read(root, "imageCategory", "Not identified");
            var plant = Read(root, "plantName", "Not identified");
            var part = Read(root, "plantPart", "Not identified");
            var health = Read(root, "healthStatus", "Not assessed");
            var disease = Read(root, "diseaseName", "Not established");
            var observations = ReadArray(root, "visibleSymptoms");
            if (category == "Not identified" && plant == "Not identified" &&
                observations.Length == 0) return (null, "Vision model returned no usable identity or visual observations.");
            var result = new PlantAnalysisResultDto
            {
                ImageCategory = category,
                PlantName = plant,
                PlantPart = part,
                HealthStatus = health,
                DiseaseName = disease,
                AssessmentStatus = "AI visual assessment (unverified)",
                AnalysisSource = $"Vision-language model ({_model}); not a diagnostic test",
                Message = Read(root, "message", "Visual observations are preliminary; confirm the identity and any suspected condition independently."),
                VisibleSymptoms = observations,
                PossibleCauses = ReadArray(root, "possibleCauses"),
                Recommendations = ReadArray(root, "recommendations"),
                Prevention = ReadArray(root, "prevention"),
                PlantIdentificationAvailable = plant != "Not identified",
                DiseaseAssessmentAvailable = false,
                ModelScoreAvailable = false,
                RequiresReview = true
            };
            return (result, "Vision analysis completed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Vision analysis unavailable; using original ONNX fallback");
            return (null, $"Vision model request failed ({ex.GetType().Name}). Check API logs and endpoint availability.");
        }
    }

    private static string RemoveMarkdownFence(string raw)
    {
        var t = raw.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var firstNewLine = t.IndexOf('\n');
        var lastFence = t.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewLine >= 0 && lastFence > firstNewLine
            ? t.Substring(firstNewLine + 1, lastFence - firstNewLine - 1).Trim()
            : t;
    }

    private static string Read(JsonElement json, string key, string fallback)
    {
        if (json.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(value))
                return value.Length > 400 ? value[..400] : value;
        }
        return fallback;
    }

    private static string[] ReadArray(JsonElement json, string key)
    {
        if (!json.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return value.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => (x.GetString() ?? "").Trim())
            .Where(x => x.Length > 0).Take(6)
            .Select(x => x.Length > 300 ? x[..300] : x)
            .ToArray();
    }
}
