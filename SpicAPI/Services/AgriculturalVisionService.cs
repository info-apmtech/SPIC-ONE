using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

// Uses a configured OpenAI-compatible *vision* chat-completions endpoint.
// No API provider, key or pretrained model is bundled. A compatible provider is REQUIRED
// for broad visual analysis. Config may point to a hosted service or your own inference server.
public sealed class AgriculturalVisionService : IAgriculturalVisionService
{
    private readonly HttpClient _http;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AgriculturalVisionService> _logger;

    public AgriculturalVisionService(HttpClient http, IConfiguration configuration,
        ILogger<AgriculturalVisionService> logger)
    {
        _http = http;
        _configuration = configuration;
        _logger = logger;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_configuration["AgriculturalVision:Endpoint"]) &&
        !string.IsNullOrWhiteSpace(_configuration["AgriculturalVision:Model"]);

    public async Task<PlantAnalysisResultDto?> AnalyzeAsync(byte[] image, string mimeType,
        string selectedCategory, string userCrop, CancellationToken cancellationToken)
    {
        if (!IsConfigured) return null;

        var endpoint = _configuration["AgriculturalVision:Endpoint"]!;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps &&
             !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new InvalidOperationException(
                "AgriculturalVision:Endpoint must be HTTPS (HTTP allowed for loopback only).");
        }

        var instructions = "Analyze the attached agricultural image. It may depict a leaf, crop, seed, " +
            "fruit, root, stem, flower, tree, insect/pest, soil or another agricultural subject. " +
            "Base observations on the actual image. The user's category and crop are hints, not " +
            "verified identifications. Never assert a precise disease, healthy status, pesticide " +
            "or exact treatment when not justified by the image. Do not invent confidence. " +
            "A photo usually cannot confirm etiology; advise local expert/lab testing as needed. " +
            "Return ONLY a valid JSON object with keys: plantName, plantPart, imageCategory, " +
            "healthStatus (Healthy, Suspected problem, Uncertain, or Not assessed), diseaseName, " +
            "assessmentStatus (Preliminary visual assessment, Uncertain, or Not assessed), " +
            "visibleSymptoms (array of short strings), possibleCauses (array), " +
            "recommendations (array of safe non-prescriptive actions), prevention (array), " +
            "plantIdentificationAvailable (boolean), diseaseAssessmentAvailable (boolean), " +
            "requiresReview (boolean), message (string). When unknown use 'Unknown' or " +
            "'Not established' and false. Avoid precise chemical doses or definitive claims.";

        var requestBody = new
        {
            model = _configuration["AgriculturalVision:Model"],
            temperature = 0,
            max_tokens = 800,
            messages = new object[]
            {
                new { role = "system", content = instructions },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text =
                            $"User-selected category: {selectedCategory}; user-entered crop: " +
                            $"{(string.IsNullOrWhiteSpace(userCrop) ? "not provided" : userCrop)}. " +
                            "Analyze what is visibly supported in the uploaded image." },
                        new { type = "image_url", image_url = new
                            { url = $"data:{mimeType};base64,{Convert.ToBase64String(image)}" } }
                    }
                }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(requestBody)
        };
        var apiKey = _configuration["AgriculturalVision:ApiKey"];
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        // Limit the per-request operation rather than changing a shared HttpClient timeout.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Vision provider failed with HTTP {Code}", (int)response.StatusCode);
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        if (!json.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() < 1 ||
            !choices[0].TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.String)
        {
            _logger.LogWarning("Vision provider response was missing choices[0].message.content");
            return null;
        }
        var raw = content.GetString()?.Trim() ?? "";
        if (raw.StartsWith("```", StringComparison.Ordinal))
        {
            var lineEnd = raw.IndexOf('\n');
            var closing = raw.LastIndexOf("```", StringComparison.Ordinal);
            if (lineEnd >= 0 && closing > lineEnd) raw = raw[(lineEnd + 1)..closing].Trim();
        }

        try
        {
            using var result = JsonDocument.Parse(raw);
            var root = result.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string Get(string key, string fallback) =>
                root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String
                    ? (prop.GetString() ?? fallback).Trim() : fallback;
            bool GetBool(string key, bool fallback) =>
                root.TryGetProperty(key, out var prop) &&
                (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False)
                    ? prop.GetBoolean() : fallback;
            string[] GetArray(string key) =>
                root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array
                    ? prop.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? "").Where(x => x.Length > 0)
                        .Take(8).ToArray() : [];

            var health = Get("healthStatus", "Uncertain");
            if (health is not ("Healthy" or "Suspected problem" or "Uncertain" or "Not assessed"))
                health = "Uncertain";
            var assessment = Get("assessmentStatus", "Uncertain");
            if (assessment is not ("Preliminary visual assessment" or "Uncertain" or "Not assessed"))
                assessment = "Uncertain";
            var plant = Get("plantName", "Unknown");
            var disease = Get("diseaseName", "Not established");
            var mayAssess = GetBool("diseaseAssessmentAvailable", false) &&
                assessment == "Preliminary visual assessment";
            var review = GetBool("requiresReview", true);
            if (!mayAssess)
            {
                disease = "Not established";
                if (health is "Healthy" or "Suspected problem") health = "Uncertain";
                review = true;
            }
            return new PlantAnalysisResultDto
            {
                PlantName = plant,
                PlantPart = Get("plantPart", "Unknown"),
                ImageCategory = selectedCategory, // label selected by user, not verified by AI
                HealthStatus = health,
                DiseaseName = disease,
                AssessmentStatus = assessment,
                VisibleSymptoms = GetArray("visibleSymptoms"),
                PossibleCauses = GetArray("possibleCauses"),
                Recommendations = GetArray("recommendations"),
                Prevention = GetArray("prevention"),
                PlantIdentificationAvailable = GetBool("plantIdentificationAvailable", false),
                DiseaseAssessmentAvailable = mayAssess,
                RequiresReview = review,
                Message = Get("message", "Visual assessment only; verify findings with an agronomist."),
                AnalysisSource = "Configured vision model (preliminary visual assessment)",
                ModelScoreAvailable = false, // Never treat narrative confidence as calibrated score.
                ModelScorePercent = 0
            };
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Vision provider did not return parseable assessment JSON");
            return null;
        }
    }
}
