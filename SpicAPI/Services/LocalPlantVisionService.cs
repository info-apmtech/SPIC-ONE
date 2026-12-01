using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

/// <summary>
/// Broad image understanding via local Ollama vision model. This is a visual description,
/// NOT a calibrated crop/disease classifier or diagnostic test.
/// No paid cloud AI API or hard-coded plant names.
/// </summary>
public sealed class LocalPlantVisionService : IPlantImageAnalysisService
{
    private readonly HttpClient _client;
    private readonly ILogger<LocalPlantVisionService> _logger;
    private readonly string _model;

    private const string Prompt = """
        Examine this agricultural photo carefully. It could depict a leaf, crop, seed, fruit,
        flower, stem, tree, roots, insect, pest, soil, equipment, or something unrelated to agriculture.
        Return ONLY a JSON object with string properties: plantName, plantPart,
        imageCategory, healthStatus, diseaseName, visualObservations, message.
        Rules:
        - Identify the likely plant and part ONLY if visually supported; otherwise write "Unknown".
        - imageCategory: choose one of Leaf, Seed, Crop, Tree, Fruit, Flower, Stem, Insect / Pest, Root,
          Other agricultural, Non-agricultural, Unknown.
        - healthStatus: choose Healthy appearance, Visible symptoms, Uncertain, Not applicable.
        - For Insect / Pest, identify the pest only if visually supported. Treat plant disease as Unknown.
        - For seed, root, fruit, flower, tree, leaf, stem and crop photos: name observable damage
          but do not infer a specific pathogen from color changes alone.
        - diseaseName: write "Unknown" unless the specific disease is strongly suggested
          by visible signs; even then prepend "Possible ". Never claim a confirmed diagnosis.
        - visualObservations: 1-3 short factual visible features. No imagined details.
        - message: explain limits briefly. No treatment recommendations.
        - Do not invent numerical confidence percentages. If image is unclear, say Unknown.
        - If this is not agricultural, use Non-agricultural and do not hallucinate a plant.
        """;

    public LocalPlantVisionService(
        HttpClient client,
        IConfiguration configuration,
        ILogger<LocalPlantVisionService> logger)
    {
        _client = client;
        _logger = logger;
        _model = configuration["PlantVision:Model"] ?? "gemma3:4b";

        var address = configuration["PlantVision:BaseUrl"] ?? "http://127.0.0.1:11434";
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !uri.IsLoopback || uri.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException(
                "PlantVision:BaseUrl must be an http://localhost or 127.0.0.1 address. " +
                "Use a secured local reverse proxy for non-loopback deployment.");
        _client.BaseAddress = uri;
        _client.Timeout = TimeSpan.FromMinutes(3);
    }

    public async Task<PlantAnalysisResultDto> AnalyzeAsync(
        byte[] imageBytes, CancellationToken cancellationToken)
    {
        // Reject oversized/undecodable images before forwarding bytes to the model.
        if (imageBytes.Length is 0 or > 4_000_000)
            throw new InvalidDataException("Choose an image smaller than 4 MB.");
        using (var bitmap = SKBitmap.Decode(imageBytes))
        {
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0 ||
                (long)bitmap.Width * bitmap.Height > 20_000_000)
                throw new InvalidDataException("Invalid image or pixel dimensions too large.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/generate")
        {
            Content = JsonContent.Create(new
            {
                model = _model,
                prompt = Prompt,
                images = new[] { Convert.ToBase64String(imageBytes) },
                format = "json",
                stream = false,
                options = new { temperature = 0 }
            })
        };
        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Local Ollama vision server unavailable");
            throw new PlantVisionUnavailableException(
                "Local vision model unavailable. Start Ollama and download the configured vision model.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlantVisionUnavailableException("Local vision model timed out.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Local vision returned HTTP {StatusCode}", (int)response.StatusCode);
                throw new PlantVisionUnavailableException(
                    "Local vision model request failed. Check Ollama and PlantVision:Model.");
            }

            using var envelope = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            if (!envelope.RootElement.TryGetProperty("response", out var value) ||
                value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Local vision response missing text.");

            var raw = value.GetString() ?? "";
            VisionPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<VisionPayload>(raw,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Invalid JSON returned by local vision model");
                throw new InvalidDataException("Local model produced invalid structured analysis.");
            }
            if (payload is null)
                throw new InvalidDataException("Local model returned an empty analysis.");

            var category = Clean(payload.ImageCategory);
            string[] allowedCategories = ["Leaf", "Seed", "Crop", "Tree", "Fruit", "Flower", "Stem",
                "Insect / Pest", "Root", "Other agricultural", "Non-agricultural", "Unknown"];
            if (!allowedCategories.Contains(category, StringComparer.OrdinalIgnoreCase))
                category = "Unknown";
            var plant = Clean(payload.PlantName);
            var part = Clean(payload.PlantPart);
            var disease = Clean(payload.DiseaseName);
            var health = Clean(payload.HealthStatus);
            if (category.Equals("Non-agricultural", StringComparison.OrdinalIgnoreCase))
            {
                plant = "Unknown";
                disease = "Unknown";
                health = "Not applicable";
            }
            if (!new[] { "Healthy appearance", "Visible symptoms", "Uncertain", "Not applicable" }
                .Contains(health, StringComparer.OrdinalIgnoreCase))
                health = "Uncertain";
            if (category.Equals("Insect / Pest", StringComparison.OrdinalIgnoreCase))
            {
                // A pest photograph by itself does not establish a disease in the host plant.
                disease = "Unknown";
                health = "Not applicable";
            }
            // Never present a vision-model disease claim as a diagnosis.
            if (disease != "Unknown" && !disease.StartsWith("Possible ", StringComparison.OrdinalIgnoreCase))
                disease = "Possible " + disease;
            bool review = plant == "Unknown" || health == "Uncertain" || disease != "Unknown";

            return new PlantAnalysisResultDto
            {
                PlantName = plant,
                PlantPart = part,
                ImageCategory = category,
                DiseaseName = disease,
                HealthStatus = health,
                //VisualObservations = Clean(payload.VisualObservations, 850),
                Message = Clean(payload.Message, 500) +
                    " AI visual interpretation only; not a confirmed disease diagnosis.",
                AnalysisSource = "Local vision-language model (not disease-validated)",
                //ScoreAvailable = false,  // zero is NOT a measured confidence percentage
                ModelScorePercent = 0,
                RequiresReview = review
            };
        }
    }

    private static string Clean(string? value, int maxLength = 180)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Unknown";
        value = value.Trim();
        return value.Length > maxLength ? value[..maxLength] : value;
    }

    private sealed class VisionPayload
    {
        [JsonPropertyName("plantName")] public string? PlantName { get; set; }
        [JsonPropertyName("plantPart")] public string? PlantPart { get; set; }
        [JsonPropertyName("imageCategory")] public string? ImageCategory { get; set; }
        [JsonPropertyName("healthStatus")] public string? HealthStatus { get; set; }
        [JsonPropertyName("diseaseName")] public string? DiseaseName { get; set; }
        [JsonPropertyName("visualObservations")] public string? VisualObservations { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }
}
