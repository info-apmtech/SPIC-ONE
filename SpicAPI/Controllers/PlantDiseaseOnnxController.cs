using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Text.Json;
using SkiaSharp;
using SpicAPI.Services;

namespace SpicAPI.Controllers;

// Updates only the isolated v4 controller. Existing PlantDetectionController is untouched.
[ApiController]
[Authorize]
[Route("api/PlantDiseaseOnnx")]
public sealed class PlantDiseaseOnnxController : ControllerBase
{
    private const int MaxImageBytes = 4_000_000;
    private const string ContractVersion = "SPIC-ONNX-v24-20261124";
    // Single-file integration: no Program.cs changes or separate DI registration.
    private static readonly object RegistryGate = new();
    private static OfflineAgricultureModelRegistryService? _sharedRegistry;
    private readonly PlantDiseaseStandaloneService _legacyLeaf;
    private readonly IServiceProvider _services;
    private readonly ILogger<PlantDiseaseOnnxController> _logger;

    public PlantDiseaseOnnxController(PlantDiseaseStandaloneService legacyLeaf,
        IServiceProvider services, ILogger<PlantDiseaseOnnxController> logger)
    {
        _legacyLeaf = legacyLeaf;
        _services = services;
        _logger = logger;
    }

    private OfflineAgricultureModelRegistryService Registry()
    {
        lock (RegistryGate)
        {
            return _sharedRegistry ??= new OfflineAgricultureModelRegistryService(
                _services.GetRequiredService<IWebHostEnvironment>(),
                _services.GetRequiredService<ILogger<OfflineAgricultureModelRegistryService>>());
        }
    }

    [HttpGet("status")]
    public IActionResult Status()
    {
        var downloaded = _services.GetService<DownloadedAgricultureOnnxService>();
        return Ok(new
        {
            contractVersion = ContractVersion,
            existingLeaf = _legacyLeaf.GetStatus(),
            downloaded = downloaded?.Status(),
            downloadedServiceRegistered = downloaded is not null,
            registry = Registry().Status(),
            harvested = _services.GetService<HarvestedGrainOnnxService>()?.Status(),
            harvestedServiceRegistered = _services.GetService<HarvestedGrainOnnxService>() is not null,
            configuredDiseaseModels = _services.GetService<ConfiguredDiseaseOnnxService>()?.Status(),
            cropSpecificDiseaseModels = _services.GetService<CropSpecificAgricultureDiseaseService>()?.Status(),
            categoryCapabilities = GetCategoryCapabilities(),
            vision = _services.GetService<AgricultureVisionAnalysisService>()?.Status(),
            note = "Downloaded weights are not proof of compatible inference. Check model warnings."
        });
    }

    // API-driven availability report; a loaded classifier is NOT a validated diagnosis.
    private object[] GetCategoryCapabilities()
    {
        var downloaded = _services.GetService<DownloadedAgricultureOnnxService>();
        var disease = _services.GetService<ConfiguredDiseaseOnnxService>();
        var harvested = _services.GetService<HarvestedGrainOnnxService>();
        bool leaf = downloaded?.IsLoaded("leaf") == true;
        bool crop = downloaded?.IsLoaded("crop") == true;
        bool fruit = downloaded?.IsLoaded("fruit") == true;
        bool pest = downloaded?.IsLoaded("pest") == true;
        bool grain = false;
        if (harvested is not null)
        {
            // Status() intentionally provides readiness, not a promise of diagnosis.
            var status = System.Text.Json.JsonSerializer.SerializeToElement(harvested.Status());
            grain = status.TryGetProperty("loaded", out var v) && v.GetBoolean();
        }
        return new object[]
        {
            Capability("leaf", disease?.HasModel("leaf") == true, leaf,
                "38-class leaf-condition classifier. Crop must match a supported label."),
            Capability("crop", disease?.HasModel("whole") == true, crop,
                "Whole-crop identification is not disease diagnosis."),
            Capability("fruit", disease?.HasModel("fruit") == true, fruit,
                "General fruit-defect detector has five visual classes, not pathogen names."),
            Capability("pest", disease?.HasModel("pest") == true, pest,
                "Pest identification is not proof of a crop disease."),
            Capability("harvested", grain, false,
                "Needs a validated harvested_disease.onnx and its ordered labels."),
            Capability("auto", false, false,
                "No validated automatic image-type or crop-recognition model installed."),
            Capability("other", disease?.HasModel("other") == true, false,
                "Requires a validated disease classifier for the relevant image type.")
        };
    }

    private static object Capability(string category, bool diseaseReady, bool otherReady, string limitation) => new
    {
        category,
        diseaseReady,
        otherModelReady = otherReady,
        assessment = diseaseReady ? "Disease inference available (validation-dependent)"
            : otherReady ? "Limited classification/defect inference only" : "No compatible model ready",
        limitation
    };

    [HttpPost("analyze")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(5_000_000)]
    public async Task<IActionResult> Analyze([FromForm] IFormFile? image,
        [FromForm] string? category, [FromForm] string? knownCrop,
        [FromForm] string? imageForm, [FromForm] bool useVision, CancellationToken cancellationToken)
    {
        string requested = (category ?? "").Trim().ToLowerInvariant();
        // Contract marker helps identify a stale deployed API instance.
        Response.Headers["X-SPIC-ONNX-Contract"] = ContractVersion;
        string crop = (knownCrop ?? "").Trim();
        string form = (imageForm ?? "").Trim().ToLowerInvariant();
        if (crop.Length > 80 || crop.Any(ch => char.IsControl(ch)))
            return BadRequest(new { message = "Invalid known crop name." });
        if (requested == "crop" && form is not ("whole" or "grain"))
            return BadRequest(new { message = "Choose Whole crop/plant or Harvested grain for crop images." });
        if (requested is not ("auto" or "crop" or "leaf" or "fruit" or "seed" or "harvested" or "pest" or "other" or "vegetable" or "soil" or "stem" or "root" or "flower"))
            return BadRequest(new { message = "Select a supported image category." });
        if (image is null || image.Length is <= 0 or > MaxImageBytes ||
            image.ContentType is not ("image/jpeg" or "image/png"))
            return BadRequest(new { message = "Upload a JPEG or PNG image up to 4 MB." });

        try
        {
            await using var ms = new MemoryStream();
            await image.CopyToAsync(ms, cancellationToken);
            byte[] data = ms.ToArray();
            bool png = data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(
                new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            bool jpg = data.Length >= 3 && data[0] == 255 && data[1] == 216 && data[2] == 255;
            if (!png && !jpg) return BadRequest(new { message = "Invalid image signature." });
            using var bmp = SKBitmap.Decode(data);
            if (bmp is null || bmp.Width < 1 || bmp.Height < 1 ||
                (long)bmp.Width * bmp.Height > 20_000_000)
                return BadRequest(new { message = "Invalid image dimensions." });

            // External vision image transmission requires explicit consent AND server enablement.
            // It is separate from validated ONNX diagnosis; never claim numeric certainty.
            if (useVision)
            {
                var vision = _services.GetService<AgricultureVisionAnalysisService>();
                if (vision is null)
                    return StatusCode(503, new
                    {
                        code = "VISION_SERVICE_NOT_REGISTERED",
                        message = "AgricultureVisionAnalysisService is not registered. Add AddHttpClient<AgricultureVisionAnalysisService>() to Program.cs."
                    });
                var attempt = await vision.AnalyzeWithStatusAsync(
                    data, png ? "image/png" : "image/jpeg", requested, crop, cancellationToken);
                if (!attempt.Successful)
                    return StatusCode(attempt.HttpStatus, new { code = attempt.ErrorCode, message = attempt.Message });
                // Never overwrite a preliminary external vision report with ONNX-only catalog text.
                var report = attempt.Prediction!;
                report.IntegrationVersion = ContractVersion;
                return Ok(report);
            }

            var multi = _services.GetService<DownloadedAgricultureOnnxService>();

            // Optional offline registry: only crop-matched, installed and validated weights.
            // No rerouting of existing leaf/fruit models when no registry match exists.
            string registryCategory = requested == "crop" && form == "grain"
                ? "harvested" : requested == "seed" ? "harvested" : requested;
            string registryCrop = requested == "soil" && string.IsNullOrWhiteSpace(crop)
                ? "Soil" : crop;
            // Only an accepted disease result may short-circuit disease routing.
            DownloadedAgricultureOnnxService.Prediction? preliminary = null;
            bool TryDisease(Func<DownloadedAgricultureOnnxService.Prediction?> run, string source)
            {
                try
                {
                    var candidate = run();
                    if (candidate is null) return false;
                    if (IsAcceptedDisease(candidate)) { preliminary = candidate; return true; }
                    if (preliminary is null && candidate.ScoreAvailable) preliminary = candidate;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
                {
                    _logger.LogWarning(ex, "Optional agriculture model failed: {Source}", source);
                }
                return false;
            }
            if (TryDisease(() => Registry().TryPredict(data, registryCategory, registryCrop,
                    out var prediction) ? prediction : null, "registry"))
                return Ok(WithCrop(preliminary!, registryCrop));

            string targetPart = requested == "crop" ? (form == "grain" ? "harvested" : "whole")
                : requested == "seed" ? "harvested" : requested;
            var cropSpecific = _services.GetService<CropSpecificAgricultureDiseaseService>();
            if (!string.IsNullOrWhiteSpace(crop) && TryDisease(() =>
                    cropSpecific?.HasModel(targetPart, crop) == true
                        ? cropSpecific.Predict(data, targetPart, crop) : null, "crop-specific"))
                return Ok(WithCrop(preliminary!, crop));

            // The supplied legacy crop-specific service is a leaf-only classifier.
            if (targetPart == "leaf" && !string.IsNullOrWhiteSpace(crop) && TryDisease(() =>
                    _services.GetService<CropSpecificDiseaseOnnxService>()?.TryPredict(data, crop), "legacy crop-specific leaf"))
                return Ok(WithCrop(preliminary!, crop));

            var custom = _services.GetService<ConfiguredDiseaseOnnxService>();
            if (TryDisease(() => custom?.HasModel(targetPart) == true
                    ? custom.Predict(data, targetPart, crop) : null, "configured disease"))
                return Ok(WithCrop(preliminary!, crop));

            // Keep downloaded-service requirement only for the paths that use it.
            if (multi is null)
                return Ok(WithCrop(preliminary ?? Unavailable(requested,
                    "DownloadedAgricultureOnnxService is not registered."), crop));

            if (requested == "harvested" || requested == "seed" || (requested == "crop" && form == "grain"))
            {
                var harvested = _services.GetService<HarvestedGrainOnnxService>();
                if (harvested is null)
                    return Ok(WithCrop(Unavailable("harvested",
                        "HarvestedGrainOnnxService is not registered in Program.cs."), crop));
                return Ok(WithCrop(harvested.Analyze(data, crop), crop));
            }

            if (requested == "leaf")
            {
                if (string.IsNullOrWhiteSpace(crop))
                    return Ok(WithCrop(multi.UnsupportedCrop("leaf", crop,
                        "Select the known crop before running disease classification. This is user-provided, not image-verified."), crop));
                // Use the installed downloaded leaf classifier; optional crop-specific
                // adapters are not referenced unless their implementation is supplied.
                // Never run another crop's disease classifier (or fallback) for Mango.
                // The legacy fallback only supports Tomato, Potato and Bell Pepper.
                bool supportedDownloaded = multi.SupportsCrop("leaf", crop);
                bool supportedLegacy = crop.Equals("Tomato", StringComparison.OrdinalIgnoreCase) ||
                    crop.Equals("Potato", StringComparison.OrdinalIgnoreCase) ||
                    crop.Equals("Bell Pepper", StringComparison.OrdinalIgnoreCase);
                if (!supportedDownloaded && !supportedLegacy)
                    return Ok(WithCrop(multi.UnsupportedCrop("leaf", crop,
                        $"No installed leaf disease model supports {crop}. No Strawberry/Pepper diagnosis will be produced."), crop));
                // Prefer downloaded 38-class leaf classifier; preserve working local leaf fallback.
                var prediction = supportedDownloaded
                    ? multi.Analyze(data, "leaf", crop)
                    : multi.UnsupportedCrop("leaf", crop, "Downloaded leaf model has no classes for this crop.");
                if (supportedDownloaded && IsAcceptedDisease(prediction))
                    return Ok(WithCrop(prediction, crop));
                if (!supportedLegacy)
                    return Ok(WithCrop(prediction, crop));

                try
                {
                    PlantDiseasePrediction fallback = _legacyLeaf.Predict(data);
                    // Preserve existing fallback only for its explicitly supported crops.
                    // The legacy model may select another crop even at high softmax score.
                    if ((!fallback.ScoreAvailable && fallback.ModelScorePercent <= 0) ||
                        fallback.ModelScorePercent < 70 ||
                        (!fallback.PredictedLabel.StartsWith(crop, StringComparison.OrdinalIgnoreCase) &&
                        !(crop.Equals("Bell Pepper", StringComparison.OrdinalIgnoreCase) &&
                          fallback.PredictedLabel.StartsWith("Pepper", StringComparison.OrdinalIgnoreCase))))
                        return Ok(WithCrop(prediction, crop));
                    return Ok(WithCrop(new DownloadedAgricultureOnnxService.Prediction
                    {
                        Category = "leaf",
                        CategorySource = "User selected (not image-verified)",
                        KnownCrop = crop,
                        CropVerifiedByModel = false,
                        Status = "Preliminary classification (user crop matched)",
                        PredictedLabel = fallback.PredictedLabel,
                        AffectedDisease = DownloadedAgricultureOnnxService.LeafDiseaseFromLabel(fallback.PredictedLabel),
                        DiseaseAssessmentStatus = "Preliminary model prediction",
                        DiseaseAssessmentReason = "Legacy model predicted a crop-matching class above its configured 70% threshold; requires independent confirmation.",
                        CandidateLabel = fallback.CandidateLabel,
                        ScoreAvailable = fallback.ScoreAvailable || fallback.ModelScorePercent > 0,
                        ModelScorePercent = fallback.ModelScorePercent,
                        Model = fallback.Model,
                        Note = fallback.Note + " Legacy leaf classifier used only after matching the selected crop and a 70% threshold. This is not species verification."
                    }, crop));
                }
                catch (PlantModelUnavailableException)
                {
                    return Ok(WithCrop(prediction, crop));
                }
            }

            if (requested is "vegetable" or "soil" or "stem" or "root" or "flower")
                return Ok(WithCrop(preliminary ?? Unavailable(requested,
                    "No validated crop-matching model is installed under AIModels/Registry for this category."), crop));

            var result = multi.Analyze(data, requested, crop);
            // The downloaded crop classifier predicts identity, not a disease.
            // Keep its result diagnostic-only unless a separately trained whole-plant
            // disease classifier has been installed.
            if (requested == "crop")
                result.Note += " For whole-plant disease diagnosis install a validated AIModels/Disease/whole model.";
            if (requested == "fruit" && (custom is null || !custom.HasModel("fruit")))
                result.Note += " Fruit defects do not establish disease etiology; install a validated fruit disease classifier.";
            if (!IsAcceptedDisease(result) && preliminary is not null &&
                !string.IsNullOrWhiteSpace(preliminary.PossibleDiseaseCandidate))
            {
                result.PossibleDiseaseCandidate = preliminary.PossibleDiseaseCandidate;
                result.PossibleDiseaseCandidateScorePercent = preliminary.PossibleDiseaseCandidateScorePercent;
            }
            // Preserve the submitted crop even on unavailable-model responses.
            return Ok(WithCrop(result, crop));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(ex, "Invalid model output or input image for {Category}", requested);
            return Ok(WithCrop(Unavailable(requested,
                "Model output is incompatible with the configured decoder. Check server logs and /status warnings."), crop));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Downloaded agricultural analysis failed: {Category}", requested);
            return StatusCode(503, new
            {
                message = "Agricultural model inference unavailable; check API logs and /api/PlantDiseaseOnnx/status."
            });
        }
    }

    private static bool IsAcceptedDisease(DownloadedAgricultureOnnxService.Prediction result) =>
        string.Equals(result.DiseaseAssessmentStatus, "Preliminary model prediction", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(result.AffectedDisease);

    private static DownloadedAgricultureOnnxService.Prediction WithCrop(
        DownloadedAgricultureOnnxService.Prediction result, string knownCrop)
    {
        // Always echo user-supplied data even when inference was not performed.
        result.KnownCrop = knownCrop;
        result.IntegrationVersion = ContractVersion;
        DiseaseDetailCatalog.Enrich(result);
        return result;
    }

    private static DownloadedAgricultureOnnxService.Prediction Unavailable(string category, string note) => new()
    {
        Category = category,
        CategorySource = "User selected (not image-verified)",
        Status = "Not assessed",
        Model = "No compatible model",
        Note = note
    };
}


// Additional optional registry implemented in this same controller source file.



/// <summary>
/// Optional, manifest-driven classifier for locally installed and validated ONNX weights.
/// This does NOT replace the existing DownloadedAgricultureOnnxService or fruit YOLO decoder.
/// A classification task is never relabeled as a disease without explicit disease training.
/// </summary>
public sealed class OfflineAgricultureModelRegistryService : IDisposable
{
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<OfflineAgricultureModelRegistryService> _log;
    private readonly object _gate = new();
    private readonly List<Loaded> _loaded = new();
    private readonly List<object> _status = new();
    private bool _initialized;

    public OfflineAgricultureModelRegistryService(IWebHostEnvironment env,
        ILogger<OfflineAgricultureModelRegistryService> log)
    {
        _env = env;
        _log = log;
    }

    public sealed class Entry
    {
        public string Id { get; set; } = "";
        public string Category { get; set; } = "";
        public string Crop { get; set; } = "";
        public string Task { get; set; } = ""; // disease | quality | defect | identity | soil-visual
        public bool Enabled { get; set; }
        public bool Validated { get; set; }
        public string ModelFile { get; set; } = "";
        public string LabelsFile { get; set; } = "";
        public int ImageSize { get; set; } = 224;
        public string Resize { get; set; } = "stretch"; // stretch | letterbox
        public string Normalization { get; set; } = "imagenet"; // imagenet | zero-one
        public bool OutputIsLogits { get; set; } = true;
        public double MinimumScore { get; set; } = 0.70;
    }

    private sealed class Loaded : IDisposable
    {
        public required Entry Spec { get; init; }
        public required InferenceSession Session { get; init; }
        public required string InputName { get; init; }
        public required string[] Labels { get; init; }
        public void Dispose() => Session.Dispose();
    }

    public object Status()
    {
        lock (_gate)
        {
            Initialize();
            return new
            {
                externalApiRequired = false,
                entries = _status.ToArray(),
                guidance = "A configured model only supports its declared crop, category and task."
            };
        }
    }

    /// <summary>False means keep the existing v23 inference route unchanged.</summary>
    public bool TryPredict(byte[] image, string category, string? crop,
        out DownloadedAgricultureOnnxService.Prediction? result)
    {
        result = null;
        if (image is null || image.Length == 0 || image.Length > 4_000_000) return false;
        lock (_gate)
        {
            Initialize();
            // Require specific crop match; do not silently apply an unrelated species model.
            var matches = _loaded.Where(m =>
                string.Equals(m.Spec.Category, category, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(crop) &&
                string.Equals(Normalize(m.Spec.Crop), Normalize(crop), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.Spec.Task == "disease");
            foreach (var selected in matches)
            {
                try
                {
                    var candidate = Run(selected, image, crop!);
                    result ??= candidate;
                    if (candidate.DiseaseAssessmentStatus == "Preliminary model prediction")
                    { result = candidate; return true; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
                { _log.LogWarning(ex, "Registry inference failed for {Id}", selected.Spec.Id); }
            }
            return result is not null;
        }
    }

    private static string Normalize(string value) => new(value.Where(char.IsLetterOrDigit)
        .Select(char.ToLowerInvariant).ToArray());

    private DownloadedAgricultureOnnxService.Prediction Run(Loaded loaded, byte[] data, string crop)
    {
        var spec = loaded.Spec;
        using var bitmap = SKBitmap.Decode(data) ?? throw new InvalidDataException("Invalid image data.");
        if (bitmap.Width < 1 || bitmap.Height < 1 || (long)bitmap.Width * bitmap.Height > 20_000_000)
            throw new InvalidDataException("Image dimensions out of range.");
        var size = spec.ImageSize;
        using var resized = new SKBitmap(size, size);
        using (var canvas = new SKCanvas(resized))
        using (var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
        {
            canvas.Clear(new SKColor(114, 114, 114));
            SKRect area;
            if (spec.Resize == "letterbox")
            {
                float scale = Math.Min((float)size / bitmap.Width, (float)size / bitmap.Height);
                float w = bitmap.Width * scale, h = bitmap.Height * scale;
                area = new SKRect((size - w) / 2, (size - h) / 2, (size + w) / 2, (size + h) / 2);
            }
            else area = new SKRect(0, 0, size, size);
            canvas.DrawBitmap(bitmap, area, paint);
            canvas.Flush();
        }
        var tensor = new DenseTensor<float>(new[] { 1, 3, size, size });
        var mean = new[] { .485f, .456f, .406f };
        var std = new[] { .229f, .224f, .225f };
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var pixel = resized.GetPixel(x, y);
                var rgb = new[] { pixel.Red / 255f, pixel.Green / 255f, pixel.Blue / 255f };
                for (int c = 0; c < 3; c++)
                    tensor[0, c, y, x] = spec.Normalization == "imagenet" ? (rgb[c] - mean[c]) / std[c] : rgb[c];
            }
        using var values = loaded.Session.Run(new[] { NamedOnnxValue.CreateFromTensor(loaded.InputName, tensor) });
        var output = values.Single().AsTensor<float>().ToArray();
        if (output.Length != loaded.Labels.Length || output.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Model output / labels mismatch.");
        double[] probabilities;
        if (spec.OutputIsLogits)
        {
            double max = output.Max();
            var exponentials = output.Select(v => Math.Exp(v - max)).ToArray();
            double sum = exponentials.Sum();
            probabilities = exponentials.Select(v => v / sum).ToArray();
        }
        else
        {
            if (output.Any(v => v is < 0 or > 1) || Math.Abs(output.Sum() - 1f) > .03f)
                throw new InvalidDataException("Model outputs are not probabilities.");
            probabilities = output.Select(v => (double)v).ToArray();
        }
        int top = Array.IndexOf(probabilities, probabilities.Max());
        bool accepted = probabilities[top] >= spec.MinimumScore;
        string label = loaded.Labels[top];
        bool diseaseTask = spec.Task == "disease";
        bool healthyLabel = label.Contains("healthy", StringComparison.OrdinalIgnoreCase);
        return new DownloadedAgricultureOnnxService.Prediction
        {
            Category = spec.Category,
            CategorySource = "User selected (not image-verified)",
            KnownCrop = crop,
            CropVerifiedByModel = false,
            Status = accepted ? "Preliminary locally trained classification" : "Low confidence - not identified",
            PredictedLabel = accepted ? label : "Not identified",
            CandidateLabel = label + (accepted ? "" : " (below threshold)"),
            PossibleDiseaseCandidate = diseaseTask && !accepted && !healthyLabel ? CleanDiseaseLabel(label) : "",
            PossibleDiseaseCandidateScorePercent = diseaseTask && !accepted && !healthyLabel
                ? Math.Round(probabilities[top] * 100, 2) : null,
            ScoreAvailable = true,
            ModelScorePercent = Math.Round(probabilities[top] * 100, 2),
            AffectedDisease = accepted && diseaseTask
                ? (healthyLabel ? "No disease predicted (healthy class)" : CleanDiseaseLabel(label))
                : "Unable to determine disease from available model",
            DiseaseAssessmentStatus = accepted && diseaseTask
                ? "Preliminary model prediction" : "Not assessed - disease not reliably identified",
            DiseaseAssessmentReason = accepted && diseaseTask
                ? "A crop-matching, configured disease classifier returned an accepted class. Confirm independently."
                : "This model either predicts another task or did not meet the confidence threshold.",
            Model = Path.GetFileName(spec.ModelFile),
            Note = $"Offline registry model {spec.Id} ({spec.Task}). " +
                "Uncalibrated model scores are not probabilities of a confirmed diagnosis.",
            TopCandidates = Enumerable.Range(0, loaded.Labels.Length)
                .OrderByDescending(i => probabilities[i]).Take(5)
                .Select(i => new DownloadedAgricultureOnnxService.ClassCandidate
                {
                    Label = loaded.Labels[i],
                    ScorePercent = Math.Round(probabilities[i] * 100, 2),
                    MatchesKnownCrop = true
                }).ToList()
        };
    }

    private static string CleanDiseaseLabel(string label)
    {
        int i = label.IndexOf("___", StringComparison.Ordinal);
        return (i >= 0 ? label[(i + 3)..] : label).Replace('_', ' ').Trim();
    }

    private void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        string root = Path.GetFullPath(Path.Combine(_env.ContentRootPath, "AIModels", "Registry"));
        string manifest = Path.Combine(root, "models.json");
        if (!File.Exists(manifest))
        {
            _status.Add(new { id = "registry", loaded = false, issue = "AIModels/Registry/models.json missing" });
            return;
        }
        List<Entry> definitions;
        try
        {
            definitions = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(manifest),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        catch (Exception ex)
        {
            _status.Add(new { id = "registry", loaded = false, issue = "Invalid registry manifest: " + ex.Message });
            return;
        }
        foreach (Entry entry in definitions)
        {
            try
            {
                if (!entry.Enabled || !entry.Validated)
                {
                    _status.Add(new
                    {
                        entry.Id,
                        entry.Category,
                        entry.Crop,
                        entry.Task,
                        loaded = false,
                        issue = "Disabled or not validated"
                    });
                    continue;
                }
                if (string.IsNullOrWhiteSpace(entry.Crop) || string.IsNullOrWhiteSpace(entry.Id) ||
                    entry.Task is not ("disease" or "quality" or "defect" or "identity" or "soil-visual") ||
                    entry.Category is not ("leaf" or "fruit" or "vegetable" or "seed" or "harvested" or "pest" or "crop" or "soil" or "other" or "stem" or "root" or "flower") ||
                    entry.Resize is not ("stretch" or "letterbox") ||
                    entry.Normalization is not ("imagenet" or "zero-one") ||
                    entry.ImageSize is < 32 or > 1024 || entry.MinimumScore is < 0.05 or > 0.99)
                    throw new InvalidDataException("Invalid model declaration.");
                string modelFile = RestrictedPath(root, entry.ModelFile);
                string labelsFile = RestrictedPath(root, entry.LabelsFile);
                var labels = File.ReadAllLines(labelsFile)
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                if (labels.Length < 2 || labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != labels.Length)
                    throw new InvalidDataException("Missing, duplicate or insufficient ordered labels.");
                var session = new InferenceSession(modelFile);
                try
                {
                    if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                        throw new InvalidDataException("One-input/one-output classifier required.");
                    var input = session.InputMetadata.Single();
                    var inputDims = input.Value.Dimensions;
                    var output = session.OutputMetadata.Single().Value;
                    var outputDims = output.Dimensions;
                    if (input.Value.ElementType != typeof(float) || output.ElementType != typeof(float) ||
                        inputDims.Length != 4 || inputDims[1] != 3 ||
                        (inputDims[2] > 0 && inputDims[2] != entry.ImageSize) ||
                        (inputDims[3] > 0 && inputDims[3] != entry.ImageSize) ||
                        outputDims.Length is < 1 or > 2 ||
                        outputDims[^1] != labels.Length)
                        throw new InvalidDataException("Tensor layout does not match float32 NCHW classification manifest.");
                    _loaded.Add(new Loaded
                    {
                        Spec = entry,
                        Session = session,
                        InputName = input.Key,
                        Labels = labels
                    });
                    _status.Add(new { entry.Id, entry.Category, entry.Crop, entry.Task, loaded = true, issue = "" });
                }
                catch { session.Dispose(); throw; }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Offline registry model {Id} unavailable", entry.Id);
                _status.Add(new
                {
                    entry.Id,
                    entry.Category,
                    entry.Crop,
                    entry.Task,
                    loaded = false,
                    issue = ex.GetType().Name + ": " + ex.Message
                });
            }
        }
    }

    private static string RestrictedPath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidDataException("Expected a relative model path.");
        var resolved = Path.GetFullPath(Path.Combine(root, relative));
        if (!resolved.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Model path outside AIModels/Registry is not allowed.");
        if (!File.Exists(resolved)) throw new FileNotFoundException("Missing model or label file", resolved);
        return resolved;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var model in _loaded) model.Dispose();
            _loaded.Clear();
        }
    }
}
