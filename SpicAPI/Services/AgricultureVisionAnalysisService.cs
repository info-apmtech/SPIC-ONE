using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SpicAPI.Services;

/// <summary>
/// Opt-in external visual assessment. Its responses are hypotheses, not confirmed diagnoses.
/// Failures are returned explicitly so the caller does not mistake an ONNX fallback for a vision result.
/// </summary>
public sealed class AgricultureVisionAnalysisService
{
    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly ILogger<AgricultureVisionAnalysisService> _logger;

    public AgricultureVisionAnalysisService(HttpClient http, IConfiguration config,
        ILogger<AgricultureVisionAnalysisService> logger)
    {
        _http = http;
        _config = config;
        _logger = logger;
    }

    public sealed record VisionAttempt(
        DownloadedAgricultureOnnxService.Prediction? Prediction,
        string ErrorCode = "",
        string Message = "",
        int HttpStatus = 200)
    {
        public bool Successful => Prediction is not null;
    }

    private bool MockMode => _config.GetValue<bool>("AgricultureVision:MockMode");

    private bool HasConfiguration() =>
        Uri.TryCreate(_config["AgricultureVision:Endpoint"], UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        !string.IsNullOrWhiteSpace(_config["AgricultureVision:Model"]) &&
        !string.IsNullOrWhiteSpace(_config["AgricultureVision:ApiKey"]);

    public object Status() => new
    {
        enabled = _config.GetValue<bool>("AgricultureVision:Enabled"),
        mockMode = MockMode,
        configured = MockMode || HasConfiguration(),
        ready = _config.GetValue<bool>("AgricultureVision:Enabled") && (MockMode || HasConfiguration()),
        note = MockMode ? "DEMO ONLY: no image inference or external request. Sample data only." : "Ready indicates configuration presence only; it does not prove provider connectivity or image inference. Images are sent externally only after explicit user opt-in."
    };

    // Preserved for any existing callers; new controller uses AnalyzeWithStatusAsync.
    public async Task<DownloadedAgricultureOnnxService.Prediction?> AnalyzeAsync(
        byte[] image, string mime, string category, string knownCrop, CancellationToken cancellationToken)
        => (await AnalyzeWithStatusAsync(image, mime, category, knownCrop, cancellationToken)).Prediction;

    public async Task<VisionAttempt> AnalyzeWithStatusAsync(
        byte[] image, string mime, string category, string knownCrop, CancellationToken cancellationToken)
    {
        if (!_config.GetValue<bool>("AgricultureVision:Enabled"))
            return Failure("VISION_DISABLED", "External AI vision is disabled on the API server. Set AgricultureVision:Enabled=true after configuring a trusted provider.", 503);
        // Explicit opt-in demo; never used as a fallback after a live provider failure.
        if (MockMode)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (image.Length == 0 || mime is not ("image/jpeg" or "image/png"))
                return Failure("VISION_INVALID_IMAGE", "A JPEG or PNG image is required for demo testing.", 400);
            return CreateMockReport(category, knownCrop);
        }
        if (!HasConfiguration())
            return Failure("VISION_NOT_CONFIGURED", "External AI vision is not configured. Set a valid HTTPS Endpoint, vision-capable Model and API key on the API server.", 503);
        if (image.Length == 0 || mime is not ("image/jpeg" or "image/png"))
            return Failure("VISION_INVALID_IMAGE", "A JPEG or PNG image is required for external vision analysis.", 400);

        var model = _config["AgricultureVision:Model"]!;
        var prompt = "Inspect this agricultural photograph. This is a preliminary visual assessment only. " +
            "User-selected category/part: " + category + "; supplied crop (may be wrong): " +
            (string.IsNullOrWhiteSpace(knownCrop) ? "unspecified" : knownCrop) + ". " +
            "Describe only signs actually visible. Distinguish these from disease hypotheses. " +
            "Do not claim a specific pathogen if evidence is insufficient. Avoid numeric confidence, pesticide dosages, " +
            "or unsupported severity ratings. State alternative causes. " +
            "Output only one valid JSON object with keys: crop, plantPart, healthStatus, possibleDisease, " +
            "explanation, severity, visibleSymptoms, possibleCauses, immediateActions, culturalOptions, " +
            "treatmentPrecautions, prevention, expertAdvice. The last six lists must be arrays of strings; " +
            "all other fields strings. If no disease can be distinguished, use an empty possibleDisease. " +
            "If this is not an agricultural image, say so in healthStatus.";

        var body = new
        {
            model,
            temperature = 0.1,
            max_tokens = 1800,
            messages = new object[]
            {
                new { role = "system", content = "You assess agricultural images cautiously. Respond with valid JSON only. Never claim laboratory-confirmed diagnosis or prescribe chemical dosage." },
                new { role = "user", content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = $"data:{mime};base64,{Convert.ToBase64String(image)}" } }
                    }
                }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, _config["AgricultureVision:Endpoint"]!);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config["AgricultureVision:ApiKey"]!);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Agriculture vision provider returned HTTP {StatusCode}", (int)response.StatusCode);
                var code = (int)response.StatusCode == 401 || (int)response.StatusCode == 403
                    ? "VISION_PROVIDER_AUTH" : "VISION_PROVIDER_HTTP";
                return Failure(code, "External AI vision provider rejected the request (HTTP " +
                    (int)response.StatusCode + "). Check the server API key, model access, endpoint and provider limits.", 502);
            }

            await using var responseStream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var envelope = await JsonDocument.ParseAsync(responseStream, cancellationToken: timeout.Token);
            if (!envelope.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
                !choices[0].TryGetProperty("message", out var message) ||
                !message.TryGetProperty("content", out var contentNode))
                return Failure("VISION_BAD_RESPONSE", "The vision provider did not return a chat-completion message. Verify the configured endpoint supports image chat completions.", 502);

            string content = ExtractContent(contentNode).Trim();
            if (content.StartsWith("```", StringComparison.Ordinal))
            {
                int start = content.IndexOf('\n');
                int end = content.LastIndexOf("```", StringComparison.Ordinal);
                if (start >= 0 && end > start) content = content[(start + 1)..end].Trim();
            }
            if (content.Length == 0)
                return Failure("VISION_EMPTY_RESPONSE", "The vision provider returned no analysis content. Check whether the selected model supports images.", 502);

            using var report = JsonDocument.Parse(content);
            if (report.RootElement.ValueKind != JsonValueKind.Object)
                return Failure("VISION_BAD_JSON", "The vision provider did not return the expected JSON object.", 502);

            var root = report.RootElement;
            string Get(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? Limit(v.GetString(), 500) : "";
            string[] Items(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => Limit(x.GetString(), 220)).Where(x => x.Length > 0).Take(7).ToArray()
                : [];

            string health = Get("healthStatus");
            string explanation = Get("explanation");
            string disease = Get("possibleDisease");
            string cropGuess = Get("crop");
            string part = Get("plantPart");
            if (health.Length == 0 && explanation.Length == 0 && disease.Length == 0 &&
                Items("visibleSymptoms").Length == 0)
                return Failure("VISION_INCOMPLETE_REPORT", "The vision provider returned JSON, but it contained no usable agricultural observations.", 502);

            return new VisionAttempt(new DownloadedAgricultureOnnxService.Prediction
            {
                Category = category,
                CategorySource = "User selected; external vision assessment is provisional",
                KnownCrop = knownCrop,
                CropVerifiedByModel = false,
                Status = health.Length == 0 ? "AI visual review (unverified)" : "AI visual review: " + health,
                PredictedLabel = part.Length == 0 ? "Not independently verified" : part,
                AffectedDisease = disease.Length == 0
                    ? "Disease not identifiable from the image"
                    : "Possible: " + disease + " (AI hypothesis; not confirmed)",
                DiseaseAssessmentStatus = "Vision AI hypothesis (unverified)",
                DiseaseAssessmentReason = "External AI visual opinion; not a validated plant pathology diagnosis.",
                DiseaseDescription = explanation,
                DiseaseSeverity = Get("severity").Length == 0 ? "Not reliably assessed"
                    : "AI impression: " + Get("severity") + " (unverified)",
                DiagnosticConfidenceNote = "No calibrated disease confidence. Verify before acting.",
                ObservedSymptoms = Items("visibleSymptoms"),
                PossibleCauses = Items("possibleCauses"),
                RecommendedActions = Items("immediateActions"),
                OrganicCulturalOptions = Items("culturalOptions"),
                TreatmentPrecautions = Items("treatmentPrecautions"),
                PreventionAdvice = Items("prevention"),
                ExpertAdvice = Get("expertAdvice"),
                PossibleDiseaseCandidate = disease,
                ScoreAvailable = false,
                Model = "External vision model: " + model,
                Note = "AI-suggested crop: " + (cropGuess.Length == 0 ? "unknown" : cropGuess) +
                    "; AI-suggested part: " + (part.Length == 0 ? "unknown" : part) +
                    ". These are unverified visual impressions."
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Agriculture vision request exceeded the configured timeout");
            return Failure("VISION_TIMEOUT", "The external vision provider timed out after 45 seconds. Retry or check provider latency.", 504);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Vision provider returned malformed JSON");
            return Failure("VISION_BAD_JSON", "The external vision provider returned invalid JSON. Verify its response format and model compatibility.", 502);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Agriculture vision connection failed");
            return Failure("VISION_CONNECTION_FAILED", "Could not connect to the external vision provider. Verify the endpoint and server network access.", 502);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Unexpected vision provider response");
            return Failure("VISION_BAD_RESPONSE", "The vision provider returned an unsupported response structure.", 502);
        }
    }

    private static VisionAttempt CreateMockReport(string category, string knownCrop) => new(
        new DownloadedAgricultureOnnxService.Prediction
        {
            Category = category,
            CategorySource = "Demo input only; no image analysis",
            KnownCrop = knownCrop,
            CropVerifiedByModel = false,
            Status = "DEMO ONLY - simulated report",
            PredictedLabel = "Not analyzed",
            AffectedDisease = "DEMO ONLY: example leaf spot (not detected)",
            DiseaseAssessmentStatus = "Mock demo (not analyzed)",
            DiseaseAssessmentReason = "Static test fixture; image was not analyzed or transmitted.",
            DiseaseDescription = "DEMO ONLY: example disease description for testing the report layout. This does not describe the uploaded image.",
            DiseaseSeverity = "Not assessed - demo only",
            DiagnosticConfidenceNote = "No inference, confidence score or diagnosis is available in demo mode.",
            ObservedSymptoms = new[] { "Demo example: brown spots (not observed in this image)." },
            PossibleCauses = new[] { "Demo example: fungal infection or environmental stress (not assessed)." },
            RecommendedActions = new[] { "Demo example: consult a crop specialist for actual diagnosis." },
            OrganicCulturalOptions = new[] { "Demo example: review field sanitation with a crop specialist." },
            TreatmentPrecautions = new[] { "Do not apply treatments based on this simulated report." },
            PreventionAdvice = new[] { "Demo example: monitor crop health regularly." },
            ExpertAdvice = "Demo only. Obtain an independent assessment before treatment.",
            ScoreAvailable = false,
            Model = "Mock demo - no external provider",
            Note = "Static test data. No OpenAI call, API key, or image inference was used."
        });

    private static string ExtractContent(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return element.GetString() ?? "";
        if (element.ValueKind == JsonValueKind.Array)
            return string.Join("\n", element.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.Object &&
                    x.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                .Select(x => x.GetProperty("text").GetString()));
        return "";
    }

    private static VisionAttempt Failure(string code, string message, int status)
        => new(null, code, message, status);

    private static string Limit(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = text.Trim();
        return s.Length > max ? s[..max] : s;
    }
}
