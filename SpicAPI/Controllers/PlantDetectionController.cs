using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkiaSharp;
using SpicAPI.Services;
using SPIC.Core.DTOs;

namespace SpicAPI.Controllers;

[ApiController]
[Authorize] // Retain any more restrictive project-specific permission checks.
[Route("api/PlantDetection")]
public sealed class PlantDetectionController : ControllerBase
{
    private const int MaxImageBytes = 4_000_000;
    private static readonly HashSet<string> AllowedParts = new(StringComparer.OrdinalIgnoreCase)
    { "Leaf", "Seed", "Crop", "Tree", "Fruit", "Flower", "Stem", "Pest", "Root", "Other" };
    private static readonly HashSet<string> LegacyPlants = new(StringComparer.OrdinalIgnoreCase)
    { "Tomato", "Potato", "Bell Pepper" };

    private readonly LocalAgricultureOnnxService _local;
    private readonly IServiceProvider _services;
    private readonly ILogger<PlantDetectionController> _logger;

    public PlantDetectionController(LocalAgricultureOnnxService local, IServiceProvider services,
        ILogger<PlantDetectionController> logger)
    {
        _local = local;
        _services = services;
        _logger = logger;
    }

    // Configuration diagnostic only. Does not disclose URL, key or internal hostnames.
    [HttpGet("vision-status")]
    public IActionResult VisionStatus()
    {
        var vision = _services.GetService<AgriculturalVisionAnalysisService>();
        if (vision is null)
            return Ok(new { configured = false, status = "AgriculturalVisionAnalysisService is not registered." });
        return Ok(new { configured = vision.IsConfigured, status = vision.ConfigurationStatus });
    }

    [HttpPost("analyze")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(5_000_000)]
    public async Task<ActionResult<PlantAnalysisResultDto>> Analyze(
        [FromForm] IFormFile image, [FromForm] string? imageCategory,
        [FromForm] string? cropName, CancellationToken cancellationToken)
    {
        if (image is null || image.Length is <= 0 or > MaxImageBytes)
            return BadRequest(new { message = "Choose a JPEG/PNG image smaller than 4 MB." });
        if (image.ContentType is not ("image/jpeg" or "image/png"))
            return BadRequest(new { message = "Only JPEG and PNG images are supported." });
        var category = string.IsNullOrWhiteSpace(imageCategory) ? "Other" : imageCategory.Trim();
        if (!AllowedParts.Contains(category)) return BadRequest(new { message = "Invalid category." });
        var crop = (cropName ?? "").Trim();
        if (crop.Length > 80) return BadRequest(new { message = "Crop name too long." });

        try
        {
            await using var stream = new MemoryStream();
            await image.CopyToAsync(stream, cancellationToken);
            var bytes = stream.ToArray();
            var png = bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(
                new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            var jpg = bytes.Length >= 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255;
            if (!png && !jpg) return BadRequest(new { message = "Invalid image data." });
            using var bmp = SKBitmap.Decode(bytes);
            if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0 ||
                (long)bmp.Width * bmp.Height > 20_000_000)
                return BadRequest(new { message = "Invalid image dimensions." });

            // Prefer a properly configured multimodal vision model for visual observations.
            // An unavailable/failed model falls back to the existing local ONNX pipeline.
            var vision = _services.GetService<SpicAPI.Services.AgriculturalVisionAnalysisService>();
            string visionStatus;
            if (vision is null)
            {
                visionStatus = "Vision analysis service is not registered in API dependency injection.";
            }
            else
            {
                var attempt = await vision.AnalyzeWithStatusAsync(bytes, image.ContentType, cancellationToken);
                if (attempt.Result is not null)
                    return Ok(attempt.Result);
                visionStatus = attempt.Status;
            }

            // Upload-only mode: model-driven category and crop identification.
            // Do not guess an image part or use a disease classifier as a category detector.
            if (string.IsNullOrWhiteSpace(imageCategory) && string.IsNullOrWhiteSpace(cropName))
            {
                var automatic = _local.AnalyzeAuto(bytes);
                // A separately trained image-category and crop-identity ONNX classifier
                // must be installed. Existing PlantVillage remains leaf-only.
                if (automatic.ImageCategory.Equals("Leaf", StringComparison.OrdinalIgnoreCase) &&
                    automatic.PlantIdentificationAvailable)
                {
                    var detectedCrop = automatic.PlantName.Replace(" (AI candidate)", "", StringComparison.Ordinal).Trim();
                    if (LegacyPlants.Contains(detectedCrop))
                    {
                        try
                        {
                            var leafModel = _services.GetRequiredService<IPlantOnnxService>();
                            var leaf = leafModel.Analyze(bytes);
                            if (leaf.PlantName.Equals(detectedCrop, StringComparison.OrdinalIgnoreCase))
                            {
                                leaf.ImageCategory = "Leaf";
                                leaf.PlantPart = "Leaf (AI candidate)";
                                leaf.PlantIdentificationAvailable = true;
                                leaf.RequiresReview = true;
                                return Ok(leaf);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Automatic PlantVillage fallback failed for {Crop}", detectedCrop);
                        }
                    }
                }
                // Keep a useful fallback prediction if available. Otherwise report WHY
                // the requested vision model did not run instead of silently hiding it.
                if (!automatic.PlantIdentificationAvailable)
                {
                    automatic.AnalysisSource += " | Vision unavailable";
                    automatic.Message = visionStatus + " " + automatic.Message;
                }
                return Ok(automatic);
            }

            // The pre-existing 15-class PlantVillage model is the preferred model
            // for confirmed supported LEAF selections only, never fruit/seed/root.
            if (category.Equals("Leaf", StringComparison.OrdinalIgnoreCase) && LegacyPlants.Contains(crop))
            {
                IPlantOnnxService legacy;
                try
                {
                    // GetRequiredService exposes missing dependencies or ONNX startup exceptions.
                    legacy = _services.GetRequiredService<IPlantOnnxService>();
                    var prediction = legacy.Analyze(bytes);
                    // Do not attach another crop's model candidate or disease advice to the selected crop.
                    var sameCrop = string.Equals(prediction.PlantName, crop,
                        StringComparison.OrdinalIgnoreCase);
                    var accepted = sameCrop && prediction.DiseaseAssessmentAvailable;

                    prediction.ImageCategory = category;
                    prediction.PlantPart = "Leaf (user selected)";
                    prediction.AnalysisSource = "PlantVillage ONNX (leaf-only)";
                    prediction.DiseaseAssessmentAvailable = accepted;
                    prediction.RequiresReview = true; // A class prediction is never a confirmed diagnosis.
                    prediction.AssessmentStatus = accepted ? "Preliminary classification" : "Uncertain";
                    if (!sameCrop)
                    {
                        // Top class belongs to a different plant. Do not present its disease or advice.
                        prediction.PlantName = crop + " (user supplied)";
                        prediction.DiseaseName = "Not established";
                        prediction.HealthStatus = "Uncertain";
                        prediction.VisibleSymptoms = [];
                        prediction.PossibleCauses = [];
                        prediction.Recommendations = [
                            "Take clear images of both sides of the affected leaf and the entire plant.",
                            "Confirm the crop and symptoms with a local agricultural expert before treatment."
                        ];
                        prediction.Prevention = [];
                        prediction.Message = "The highest scoring class belongs to a different crop. " +
                            "No disease candidate or crop-specific treatment has been assigned.";
                    }
                    else if (!accepted)
                    {
                        prediction.PlantName = crop + " (user supplied)";
                        prediction.HealthStatus = "Uncertain";
                        // Preserve model candidate and its general, nonchemical advice.
                        prediction.Message = "Low-confidence model candidate only. " +
                            "The listed symptoms are reference signs, not image-verified observations. " +
                            "Confirm the disease with an agricultural expert before treatment.";
                    }
                    else
                    {
                        prediction.Message = "Preliminary model classification, not a confirmed diagnosis. " +
                            "Review typical symptoms and consult an expert before any treatment.";
                    }
                    return Ok(prediction);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "PlantVillage model initialization/inference failed for {Crop}", crop);
                    return StatusCode(503, new
                    {
                        message = "PlantVillage ONNX is unavailable. Check API logs for the underlying model error."
                    });
                }
            }

            // Only trained additional models are eligible for other image categories.
            var local = _local.Analyze(bytes, category, crop);
            if (!local.DiseaseAssessmentAvailable && !local.PlantIdentificationAvailable &&
                !local.ModelScoreAvailable)
            {
                // A valid upload without a matching trained model is unsupported,
                // not a failed ONNX inference. Do not fabricate image findings.
                local.AssessmentStatus = "Unsupported model scope";
                local.AnalysisSource = "No compatible trained ONNX model";
                local.HealthStatus = "Not assessed";
                local.DiseaseName = "Not assessed";
                local.ModelScoreAvailable = false;
                local.RequiresReview = true;
                local.Message = category.Equals("Fruit", StringComparison.OrdinalIgnoreCase)
                    ? "Fruit image received successfully. The installed PlantVillage model supports leaves only; " +
                      "Tomato fruit disease or damage cannot be assessed without a separately trained fruit model."
                    : $"{category} image received successfully, but no trained local model is configured " +
                      "for this image category and selected crop. The installed PlantVillage model supports " +
                      "Tomato, Potato and Bell Pepper leaves only.";
                _logger.LogInformation(
                    "PlantDetection unsupported scope: category={Category}, crop={Crop}. " +
                    "Install a genuine category-compatible model to enable classification.", category, crop);
            }
            if (!local.PlantIdentificationAvailable && !local.DiseaseAssessmentAvailable)
            {
                local.Message = visionStatus + " " + local.Message;
                local.AnalysisSource += " | Vision unavailable";
            }
            return Ok(local);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (InvalidDataException)
        {
            return BadRequest(new { message = "Unable to decode image." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Local agricultural ONNX inference failed");
            return StatusCode(500, new { message = "Image analysis could not be completed." });
        }
    }


    // Detailed response adapter for the existing local ONNX workflow.
    // This does not make unsupported models available or manufacture detections.
    // Authenticated troubleshooting endpoint. No filesystem paths or secrets are returned.
    [HttpGet("local-model-status")]
    public IActionResult LocalModelStatus() => Ok(_local.GetModelStatus());

    [HttpPost("analyze-detailed")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(12_000_000)]
    public async Task<ActionResult<DetailedAgricultureResult>> AnalyzeDetailed(
        [FromForm] IFormFile? image,
        [FromForm] string mode = "auto",
        [FromForm] string? knownCrop = null,
        [FromForm] IFormFile? redBandCsv = null,
        [FromForm] IFormFile? nirBandCsv = null,
        CancellationToken cancellationToken = default)
    {
        var acceptedModes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "auto", "leaf", "fruit", "seed", "canopy", "satellite" };
        mode = (mode ?? "auto").Trim().ToLowerInvariant();
        knownCrop = knownCrop?.Trim();
        if (!acceptedModes.Contains(mode))
            return BadRequest(new { message = "Unsupported analysis mode." });
        if (knownCrop?.Length > 80)
            return BadRequest(new { message = "Crop name exceeds 80 characters." });
        if (image is null || image.Length is <= 0 or > MaxImageBytes)
            return BadRequest(new { message = "Choose a JPEG/PNG smaller than 4 MB." });
        if (image.ContentType is not ("image/jpeg" or "image/png"))
            return BadRequest(new { message = "Only JPEG and PNG images are supported." });

        try
        {
            await using var input = new MemoryStream();
            await image.CopyToAsync(input, cancellationToken);
            var bytes = input.ToArray();
            var png = bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(
                new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            var jpg = bytes.Length >= 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255;
            if (!png && !jpg)
                return BadRequest(new { message = "File content is not a supported image." });
            using var bitmap = SKBitmap.Decode(bytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0 ||
                (long)bitmap.Width * bitmap.Height > 20_000_000)
                return BadRequest(new { message = "Invalid image dimensions." });

            var detailed = new DetailedAgricultureResult
            {
                AnalysisType = mode,
                MethodNote = "Model scores are not calibrated diagnostic accuracy. No measurements or boxes are inferred from image color alone."
            };

            if (mode == "satellite")
            {
                detailed.Category = "Satellite / field monitoring";
                detailed.MissingRequirements.Add("True NDVI requires validated aligned red and NIR reflectance bands. An RGB photo does not contain NIR.");
                if (redBandCsv is not null || nirBandCsv is not null)
                    detailed.MissingRequirements.Add("Band CSV files were supplied, but this endpoint does not implement validated NDVI calculation; no NDVI is returned.");
                return Ok(detailed);
            }

            PlantAnalysisResultDto prediction;
            if (mode == "auto")
            {
                prediction = _local.AnalyzeAuto(bytes);
            }
            else if (mode == "leaf" && !string.IsNullOrWhiteSpace(knownCrop) && LegacyPlants.Contains(knownCrop))
            {
                var leafModel = _services.GetService<IPlantOnnxService>();
                if (leafModel is null)
                {
                    prediction = _local.Analyze(bytes, "Leaf", knownCrop);
                }
                else
                {
                    try
                    {
                        prediction = leafModel.Analyze(bytes);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Detailed leaf ONNX inference failed");
                        return StatusCode(503, new { message = "Configured leaf classifier is unavailable; check API logs." });
                    }
                    prediction.AnalysisSource = "PlantVillage ONNX (leaf-only)";
                    prediction.ImageCategory = "Leaf";
                    prediction.PlantPart = "Leaf (user selected)";
                    // A high-scoring prediction for a DIFFERENT crop is not a diagnosis.
                    if (!string.Equals(prediction.PlantName, knownCrop, StringComparison.OrdinalIgnoreCase))
                    {
                        prediction.PlantName = "Not identified";
                        prediction.DiseaseName = "Not established";
                        prediction.HealthStatus = "Not assessed";
                        prediction.DiseaseAssessmentAvailable = false;
                        prediction.PlantIdentificationAvailable = false;
                        prediction.AssessmentStatus = "Uncertain";
                        prediction.Recommendations = [];
                        prediction.Message = "Leaf classifier predicted a different crop; disease result was discarded.";
                    }
                }
            }
            else
            {
                var category = mode switch
                {
                    "leaf" => "Leaf",
                    "fruit" => "Fruit",
                    "seed" => "Seed",
                    "canopy" => "Crop",
                    _ => "Other"
                };
                prediction = _local.Analyze(bytes, category, knownCrop ?? string.Empty);
            }

            var identified = prediction.PlantIdentificationAvailable;
            var assessed = prediction.DiseaseAssessmentAvailable;
            detailed.Status = assessed ? "Preliminary classification" :
                identified ? "Identification only" : "Requires model or uncertain result";
            detailed.Category = string.IsNullOrWhiteSpace(prediction.ImageCategory) ?
                "Not identified" : prediction.ImageCategory;
            detailed.Subject = identified || assessed ? prediction.PlantName :
                string.IsNullOrWhiteSpace(knownCrop) ? "Not identified" : knownCrop + " (user supplied)";
            detailed.PlantPart = string.IsNullOrWhiteSpace(prediction.PlantPart) ?
                "Not identified" : prediction.PlantPart;
            detailed.Health = assessed ? prediction.HealthStatus : "Not assessed";
            detailed.PossibleDisease = assessed ? prediction.DiseaseName : "Not established";
            detailed.AnalysisSource = prediction.AnalysisSource;

            if (prediction.ModelScoreAvailable)
                detailed.Metrics.Add(new AnalysisMetric
                {
                    Name = "Top classifier score",
                    Value = prediction.ModelScorePercent,
                    Unit = "%",
                    Status = "Model output",
                    Method = "Uncalibrated class score; not clinical or agricultural diagnostic accuracy."
                });
            if (!string.IsNullOrWhiteSpace(prediction.Message))
                detailed.Observations.Add(prediction.Message);
            if (prediction.Recommendations is not null && assessed)
                detailed.Recommendations.AddRange(prediction.Recommendations.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (!identified && !assessed)
                detailed.MissingRequirements.Add("A compatible trained crop/category identification model is required for identification.");
            if (!assessed)
                detailed.MissingRequirements.Add("A compatible crop- and category-specific disease model is required for disease assessment.");
            if (mode is "canopy" or "fruit" or "seed")
                detailed.MissingRequirements.Add("Quantitative measurements require trained detection/segmentation models; none were calculated.");

            return Ok(detailed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Detailed agricultural analysis failed (mode={Mode})", mode);
            return StatusCode(503, new
            {
                message = "Image inference could not complete. Check API logs and GET api/PlantDetection/local-model-status for available models."
            });
        }
    }
}
