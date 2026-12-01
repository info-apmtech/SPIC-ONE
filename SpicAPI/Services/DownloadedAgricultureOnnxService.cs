using System.Globalization;
using System.Text.RegularExpressions;
using SessionOptions = Microsoft.ML.OnnxRuntime.SessionOptions;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace SpicAPI.Services;

/// <summary>
/// Independent ONNX adapter for weights downloaded into AIModels/Downloaded.
/// This does not modify or replace the existing PlantDiseaseStandaloneService.
/// All model errors are reported as unavailable; a model is never relabelled as a different task.
/// </summary>
public sealed class DownloadedAgricultureOnnxService : IDisposable
{
    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DownloadedAgricultureOnnxService> _logger;
    private readonly object _mutex = new();
    private readonly Dictionary<string, LoadedModel> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _problems = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;

    private sealed record Definition(string Id, string Folder, string Filename, string Labels, string Task,
        int FallbackSize, string Resize, bool OutputIsLogits, float MinimumScore);

    private static readonly Definition[] Definitions =
    [
        new("crop", "crop", "crop_classifier.onnx", "class_names.json", "Crop identity", 224, "stretch", true, 0.70f),
        new("leaf", "leaf", "efficientnet_v2_s_best.onnx", "classes.json", "Leaf condition", 224, "stretch", true, 0.70f),
        new("pest", "pest", "mobilenetv3_simplified.onnx", "label_mappings.txt", "Cereal pest identity", 224, "stretch", true, 0.70f),
        // The supplied best.onnx reports raw [1,9,8400] (4 box channels + 5 classes).
        // Retain support for already-decoded [1,N,6] exports.
        new("fruit", "fruit", "best.onnx", "model_meta.json", "Fruit defect boxes", 640, "letterbox", false, 0.45f)
    ];

    private sealed class LoadedModel : IDisposable
    {
        public required Definition Spec { get; init; }
        public required InferenceSession Session { get; init; }
        public required string[] Labels { get; init; }
        public required string Filename { get; init; }
        public required string Input { get; init; }
        public required int ImageSize { get; init; }
        public string[] Warnings { get; init; } = [];
        public void Dispose() => Session.Dispose();
    }

    public sealed class Prediction
    {
        public string Category { get; set; } = "";
        public string CategorySource { get; set; } = "User selected (not image-verified)";
        public string Status { get; set; } = "Not assessed";
        public string PredictedLabel { get; set; } = "Not assessed";
        // Disease is set only when a supported, accepted leaf disease class is returned.
        public string AffectedDisease { get; set; } = "Unable to determine disease from available model";
        public string DiseaseAssessmentStatus { get; set; } = "Not assessed";
        public string DiseaseAssessmentReason { get; set; } = "No accepted disease prediction is available.";
        public string DiseaseDescription { get; set; } = "";
        public string DiseaseSeverity { get; set; } = "Not assessed from this image";
        public string DiagnosticConfidenceNote { get; set; } = "";
        public string[] ObservedSymptoms { get; set; } = [];
        public string[] PossibleCauses { get; set; } = [];
        public string[] RecommendedActions { get; set; } = [];
        public string[] PreventionAdvice { get; set; } = [];
        public string[] OrganicCulturalOptions { get; set; } = [];
        public string[] TreatmentPrecautions { get; set; } = [];
        public string ExpertAdvice { get; set; } = "";

        public string PossibleDiseaseCandidate { get; set; } = "";
        public double? PossibleDiseaseCandidateScorePercent { get; set; }
        // Fruit model predicts visual defects, not etiological diseases.
        public string DetectedDefect { get; set; } = "Not assessed";
        public string CandidateLabel { get; set; } = "Not assessed";
        public double ModelScorePercent { get; set; }
        public bool ScoreAvailable { get; set; }
        public string Model { get; set; } = "";
        public string Note { get; set; } = "";
        public string KnownCrop { get; set; } = "";
        public string IntegrationVersion { get; set; } = "SPIC-ONNX-v14-20261121";
        public bool CropVerifiedByModel { get; set; } = false;
        public List<ClassCandidate> TopCandidates { get; set; } = [];
        public List<Detection> Detections { get; set; } = [];
        // Unique fruit regions after cross-class overlap grouping; not a count of all fruits.
        public List<Detection> FruitObservations { get; set; } = [];
        public int FruitObservationCount { get; set; }
        public int SuspectedDefectObservationCount { get; set; }
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        public string VisualInspectionSummary { get; set; } = "";
    }

    public sealed class ClassCandidate
    {
        public string Label { get; set; } = "";
        public double ScorePercent { get; set; }
        public bool MatchesKnownCrop { get; set; }
    }

    public sealed class Detection
    {
        public string Label { get; set; } = "";
        public double ScorePercent { get; set; }
        public int[] BoundingBox { get; set; } = [];
    }

    public DownloadedAgricultureOnnxService(IWebHostEnvironment environment,
        ILogger<DownloadedAgricultureOnnxService> logger, IConfiguration configuration)
    {
        _environment = environment;
        _logger = logger;
        _configuration = configuration;
    }

    // Model readiness is separate from disease-diagnosis coverage.
    public bool IsLoaded(string category)
    {
        lock (_mutex)
        {
            Initialize();
            return _models.ContainsKey(category);
        }
    }

    public object Status()
    {
        lock (_mutex)
        {
            Initialize();
            var root = Path.Combine(_environment.ContentRootPath, "AIModels", "Downloaded");
            return new
            {
                downloadedDirectory = root,
                directoryExists = Directory.Exists(root),
                models = Definitions.Select(d => new
                {
                    category = d.Id,
                    task = d.Task,
                    loaded = _models.ContainsKey(d.Id),
                    filename = _models.TryGetValue(d.Id, out var m) ? m.Filename : null,
                    labelCount = _models.TryGetValue(d.Id, out m) ? m.Labels.Length : 0,
                    inputSize = _models.TryGetValue(d.Id, out m) ? m.ImageSize : 0,
                    problem = _problems.GetValueOrDefault(d.Id),
                    warnings = _models.TryGetValue(d.Id, out m) ? m.Warnings : [],
                    outputs = _models.TryGetValue(d.Id, out m) ? m.Session.OutputMetadata.Select(x =>
                        new { name = x.Key, dims = x.Value.Dimensions }).ToArray() : null
                }).ToArray(),
                autoCategoryRecognition = false,
                seedInspection = false,
                fruitDecoder = new
                {
                    enabled = _configuration.GetValue<bool>("AgricultureFruitDecoder:Enabled"),
                    format = _configuration["AgricultureFruitDecoder:Format"] ?? "not configured",
                    coordinateSpace = _configuration["AgricultureFruitDecoder:CoordinateSpace"] ?? "not configured",
                    expectedOutput = "[1,9,N] raw xywh + per-class scores OR [1,N,6] decoded xyxy/conf/class",
                    actualOutput = _models.TryGetValue("fruit", out var fruitModel)
                        ? fruitModel.Session.OutputMetadata.Values.Single().Dimensions.ToArray() : null,
                    warning = "Enabled only when explicitly configured. Test on labeled images before production."
                },
                warning = "Folder download does not guarantee valid models. Auto-routing and seed quality are not supplied by these weights."
            };
        }
    }

    // Crop identity is user-supplied, not a plant-species prediction from the image.
    // For a leaf classifier, evaluate its actual class vocabulary BEFORE inference.
    public bool SupportsCrop(string category, string knownCrop)
    {
        lock (_mutex)
        {
            Initialize();
            if (!_models.TryGetValue(category, out var model)) return false;
            return model.Labels.Any(label => LabelMatchesCrop(category, label, knownCrop));
        }
    }

    private static string CanonicalCrop(string value)
    {
        string key = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]", "");
        return key switch
        {
            "bellpepper" or "capsicum" or "pepperbell" => "pepperbell",
            "paddy" or "paddyrice" => "rice",
            _ => key
        };
    }

    private static bool LabelMatchesCrop(string category, string label, string knownCrop)
    {
        if (string.IsNullOrWhiteSpace(knownCrop)) return false;
        string labelCrop = label;
        if (category.Equals("leaf", StringComparison.OrdinalIgnoreCase))
        {
            // PlantVillage-style disease labels: Tomato___Early_blight.
            var separator = label.IndexOf("___", StringComparison.Ordinal);
            if (separator < 1) return false;
            labelCrop = label[..separator];
        }
        return CanonicalCrop(labelCrop) == CanonicalCrop(knownCrop);
    }

    public Prediction UnsupportedCrop(string category, string knownCrop, string reason)
    {
        return new Prediction
        {
            Category = category,
            KnownCrop = knownCrop,
            Status = "Unsupported crop / image type",
            PredictedLabel = "Not assessed",
            CandidateLabel = "Not shown (outside model scope)",
            Note = reason,
            Model = "No compatible verified model"
        };
    }

    public Prediction Analyze(byte[] data, string category, string? knownCrop = null)
    {
        lock (_mutex)
        {
            Initialize();
            var key = category.Trim().ToLowerInvariant();
            if (key is "auto" or "seed" or "other")
                return Unavailable(key, key == "auto"
                    ? "No downloaded model identifies the image category (leaf / fruit / seed / pest). Select the actual category."
                    : "No compatible trained model is configured for this category.");

            if (!_models.TryGetValue(key, out var model))
                return Unavailable(key, _problems.GetValueOrDefault(key) ?? "Compatible downloaded model unavailable.");

            if (key == "fruit")
                return AnalyzeFruit(model, data, knownCrop ?? "");
            if (key == "leaf" && string.IsNullOrWhiteSpace(knownCrop))
                return UnsupportedCrop("leaf", "", "Select the known crop to check classifier scope. The model cannot verify that a leaf belongs to a particular crop.");
            if (key == "leaf" && !string.IsNullOrWhiteSpace(knownCrop) &&
                !model.Labels.Any(x => LabelMatchesCrop(key, x, knownCrop)))
                return UnsupportedCrop(key, knownCrop,
                    $"{knownCrop} is not among the {model.Labels.Length} supported {key} classification labels. This model must not assign another crop's class.");
            return AnalyzeClassification(model, data, knownCrop);
        }
    }

    private Prediction AnalyzeClassification(LoadedModel model, byte[] data, string? knownCrop)
    {
        using var image = SKBitmap.Decode(data) ?? throw new InvalidDataException("Image cannot be decoded.");
        ValidateImage(image);
        var input = Prepare(image, model.ImageSize, model.Spec.Resize,
            [0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f]);
        using var values = model.Session.Run([NamedOnnxValue.CreateFromTensor(model.Input, input)]);
        var output = values.Single().AsTensor<float>().ToArray();
        if (output.Length != model.Labels.Length || output.Length < 2 || output.Any(x => !float.IsFinite(x)))
            throw new InvalidDataException($"Classifier output length {output.Length} != label count {model.Labels.Length}.");
        if (model.Spec.OutputIsLogits)
        {
            double max = output.Max();
            double[] exps = output.Select(x => Math.Exp(x - max)).ToArray();
            double sum = exps.Sum();
            if (sum <= 0 || !double.IsFinite(sum)) throw new InvalidDataException("Invalid classifier scores.");
            output = exps.Select(x => (float)(x / sum)).ToArray();
        }
        else if (output.Any(x => x is < 0 or > 1) || Math.Abs(output.Sum() - 1) > .025f)
            throw new InvalidDataException("Expected probabilities; model returned other values.");

        int index = Array.IndexOf(output, output.Max());
        string top = model.Labels[index];
        bool scoreAccepted = output[index] >= model.Spec.MinimumScore;
        bool hasCrop = !string.IsNullOrWhiteSpace(knownCrop);
        bool identityMatched = hasCrop && LabelMatchesCrop(model.Spec.Id, top, knownCrop!);
        bool isCropClassifier = model.Spec.Id == "crop";
        bool accepted = scoreAccepted && (isCropClassifier ? (!hasCrop || identityMatched) :
            model.Spec.Id == "pest" || identityMatched);
        var topCandidates = Enumerable.Range(0, output.Length)
            .OrderByDescending(i => output[i]).Take(5)
            .Select(i => new ClassCandidate
            {
                Label = model.Labels[i],
                ScorePercent = Math.Round(output[i] * 100d, 2),
                MatchesKnownCrop = hasCrop && LabelMatchesCrop(model.Spec.Id, model.Labels[i], knownCrop!)
            }).ToList();
        // A supported crop can appear below the highest model class. Surface that
        // evidence separately, never as an accepted disease diagnosis.
        var matchedDiseaseCandidate = model.Spec.Id == "leaf" && hasCrop
            ? Enumerable.Range(0, output.Length)
                .Where(i => LabelMatchesCrop("leaf", model.Labels[i], knownCrop!) &&
                    !LeafDiseaseFromLabel(model.Labels[i]).StartsWith("No disease predicted", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(i => output[i])
                .Select(i => (Index: i, Name: LeafDiseaseFromLabel(model.Labels[i])))
                .FirstOrDefault()
            : default;
        string possibleDisease = matchedDiseaseCandidate.Name ?? "";
        double? possibleScore = matchedDiseaseCandidate.Name is not null
            ? Math.Round(output[matchedDiseaseCandidate.Index] * 100d, 2) : null;
        string diseaseAssessment = model.Spec.Id == "leaf"
            ? accepted ? "Preliminary model prediction" : "Inconclusive"
            : "Not assessed - this model does not diagnose diseases";
        string diseaseReason = model.Spec.Id == "leaf"
            ? accepted ? "Top leaf class matched the supplied crop and met the model threshold; not clinically confirmed."
                : "The highest leaf class failed the confidence or crop-match checks. Any matching crop class is a diagnostic candidate only."
            : "This ONNX model predicts a different task, not a validated disease class.";
        string affectedDisease = model.Spec.Id == "leaf" && accepted
            ? LeafDiseaseFromLabel(top)
            : "Unable to determine disease from available model";
        string status = accepted
            ? isCropClassifier ? "Tentative crop identification (model prediction)" :
                "Preliminary classification (user crop matched)"
            : !scoreAccepted ? "Low confidence - not identified" :
                "Crop mismatch / unverified - not identified";
        string reason = !scoreAccepted ? "Score below the configured threshold." :
            !accepted ? "Model top class differs from the user-provided crop; disease result withheld." :
            isCropClassifier ? "Predicted crop class; external validation is still needed." :
            "A matching class was predicted, but the crop species was not independently verified.";
        return new Prediction
        {
            Category = model.Spec.Id,
            Status = status,
            PredictedLabel = accepted ? top : "Not identified",
            AffectedDisease = affectedDisease,
            DiseaseAssessmentStatus = diseaseAssessment,
            DiseaseAssessmentReason = diseaseReason,
            PossibleDiseaseCandidate = accepted ? "" : possibleDisease,
            PossibleDiseaseCandidateScorePercent = accepted ? null : possibleScore,
            CandidateLabel = top + (accepted ? "" : " (not accepted)"),
            TopCandidates = topCandidates,
            ScoreAvailable = true,
            ModelScorePercent = Math.Round(output[index] * 100d, 2),
            KnownCrop = knownCrop ?? "",
            // A model class prediction is not independent verification of true crop identity.
            CropVerifiedByModel = false,
            Model = model.Filename,
            Note = reason + " Confidence values are model scores, not calibrated diagnosis probabilities. " +
                "Review the top candidates and verify preprocessing/labels against the training pipeline."
        };
    }

    // Parse a PlantVillage-style class only AFTER crop and score checks pass.
    // Non-disease categories must never become disease predictions.
    public static string LeafDiseaseFromLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "Not established";
        var separator = label.IndexOf("___", StringComparison.Ordinal);
        if (separator < 1) return "Not established";
        var disease = label[(separator + 3)..].Trim().Replace('_', ' ');
        if (disease.Length == 0) return "Not established";
        if (disease.Equals("healthy", StringComparison.OrdinalIgnoreCase))
            return "No disease predicted (healthy class)";
        return disease;
    }

    // Fruit decoding is deliberately opt-in. The model's row order and coordinate
    // convention MUST be checked against model_meta.json before enabling.
    private Prediction AnalyzeFruit(LoadedModel model, byte[] data, string knownCrop)
    {
        var disabled = Unavailable("fruit", "Fruit ONNX weights are loaded, but decoding is disabled until " +
            "the six output fields and coordinate convention are verified with model_meta.json. " +
            "See AgricultureFruitDecoder configuration in README.", model.Filename);
        disabled.KnownCrop = knownCrop;
        if (!_configuration.GetValue<bool>("AgricultureFruitDecoder:Enabled"))
        {
            disabled.Note = "Decoder disabled. Merge the included AgricultureFruitDecoder settings into the API appsettings.json " +
                "and restart the API. This enables EXPERIMENTAL fruit-defect inference, not medical/agronomic diagnosis.";
            return disabled;
        }

        // Output layout, not an appsettings flag, selects the decoder.
        // Older deployments may still set Format=xyxy-score-class; that only applies
        // to the [1,N,6] decoder and must not be forced on raw [1,9,N] tensors.
        var space = _configuration["AgricultureFruitDecoder:CoordinateSpace"] ?? "input-pixels";
        if (space is not ("input-pixels" or "normalized"))
        {
            disabled.Note = "Set AgricultureFruitDecoder:CoordinateSpace to input-pixels or normalized.";
            return disabled;
        }
        using var original = SKBitmap.Decode(data) ?? throw new InvalidDataException("Image decode failed.");
        ValidateImage(original);
        // YOLO-style RGB / 255 letterbox. Validate this preprocessing with the model card.
        int side = model.ImageSize;
        using var scaled = new SKBitmap(side, side);
        float scale = Math.Min(side / (float)original.Width, side / (float)original.Height);
        float drawnW = original.Width * scale, drawnH = original.Height * scale;
        float padX = (side - drawnW) / 2f, padY = (side - drawnH) / 2f;
        using (var canvas = new SKCanvas(scaled))
        using (var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
        {
            canvas.Clear(new SKColor(114, 114, 114));
            canvas.DrawBitmap(original, new SKRect(padX, padY, padX + drawnW, padY + drawnH), paint);
            canvas.Flush();
        }
        var input = new DenseTensor<float>([1, 3, side, side]);
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                var p = scaled.GetPixel(x, y);
                input[0, 0, y, x] = p.Red / 255f;
                input[0, 1, y, x] = p.Green / 255f;
                input[0, 2, y, x] = p.Blue / 255f;
            }
        using var values = model.Session.Run([NamedOnnxValue.CreateFromTensor(model.Input, input)]);
        var tensor = values.Single().AsTensor<float>();
        var shape = tensor.Dimensions.ToArray();
        // Actual uploaded best.onnx: [1,9,8400] = 4 xywh channels + 5 class scores.
        // Some other exports return [1,N,6] already decoded xyxy/conf/class rows.
        bool rawYolo = shape.Length == 3 && shape[0] == 1 &&
            shape[1] == 4 + model.Labels.Length && shape[2] is >= 1 and <= 20000;
        bool decodedRows = shape.Length == 3 && shape[0] == 1 &&
            shape[2] == 6 && shape[1] is >= 1 and <= 20000;
        if (!rawYolo && !decodedRows)
            throw new InvalidDataException("Unsupported fruit output: " + string.Join("x", shape) +
                ". Expected raw [1,4+classes,N] or decoded [1,N,6].");

        var raw = tensor.ToArray();
        if (raw.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Fruit output contains non-finite values.");
        float threshold = Math.Clamp(
            _configuration.GetValue<float?>("AgricultureFruitDecoder:MinimumScore") ?? .45f,
            .05f, .99f);
        var proposed = new List<Detection>();
        int count = rawYolo ? shape[2] : shape[1];
        // Diagnostic counters do not affect confidence acceptance or crop diagnosis.
        float highestRawScore = float.NegativeInfinity;
        int highestRawClass = -1;
        int candidatesAtThreshold = 0;
        int geometryAccepted = 0;
        int removedByNms = 0;
        int invalidOrEmptyBoxes = 0;
        for (int row = 0; row < count; row++)
        {
            float x1, y1, x2, y2, score;
            int cls;
            if (rawYolo)
            {
                // Ultralytics-style channels-first YOLO: [cx,cy,w,h,class0,...class4].
                // No separate objectness channel in this 9-channel / 5-class model.
                float cx = raw[row], cy = raw[count + row];
                float w = raw[2 * count + row], h = raw[3 * count + row];
                score = float.NegativeInfinity;
                cls = -1;
                for (int c = 0; c < model.Labels.Length; c++)
                {
                    float candidateScore = raw[(4 + c) * count + row];
                    if (candidateScore > score) { score = candidateScore; cls = c; }
                }
                if (score > highestRawScore) { highestRawScore = score; highestRawClass = cls; }
                if (score < threshold) continue;
                candidatesAtThreshold++;
                if (score > 1f || score < 0f || w <= 0f || h <= 0f)
                    throw new InvalidDataException("Raw YOLO scores/boxes not compatible with decoder.");
                x1 = cx - w / 2f; y1 = cy - h / 2f;
                x2 = cx + w / 2f; y2 = cy + h / 2f;
            }
            else
            {
                int i = row * 6;
                x1 = raw[i]; y1 = raw[i + 1]; x2 = raw[i + 2]; y2 = raw[i + 3];
                score = raw[i + 4];
                if (score > highestRawScore)
                {
                    highestRawScore = score;
                    highestRawClass = (int)MathF.Round(raw[i + 5]);
                }
                if (score < threshold) continue;
                candidatesAtThreshold++;
                if (score > 1f || score < 0f)
                    throw new InvalidDataException("Fruit score outside [0,1].");
                float classId = raw[i + 5];
                cls = (int)MathF.Round(classId);
                if (MathF.Abs(classId - cls) > .001f)
                    throw new InvalidDataException("Invalid decoded fruit class ID.");
            }
            if (cls < 0 || cls >= model.Labels.Length)
                throw new InvalidDataException("Fruit class index outside metadata labels.");
            if (space == "normalized")
            {
                x1 *= side; x2 *= side; y1 *= side; y2 *= side;
            }
            // Clip to padded 640-square input, then invert the letterbox transformation.
            // This also rejects boxes that are entirely outside the visible image.
            float maxCoord = side * 1.2f;
            if (x1 < -maxCoord || y1 < -maxCoord || x2 > side + maxCoord || y2 > side + maxCoord)
                throw new InvalidDataException("Fruit coordinates incompatible with selected coordinate space.");
            if (x2 <= x1 || y2 <= y1) { invalidOrEmptyBoxes++; continue; }
            int left = (int)Math.Clamp(Math.Round((x1 - padX) / scale), 0, original.Width);
            int top = (int)Math.Clamp(Math.Round((y1 - padY) / scale), 0, original.Height);
            int right = (int)Math.Clamp(Math.Round((x2 - padX) / scale), 0, original.Width);
            int bottom = (int)Math.Clamp(Math.Round((y2 - padY) / scale), 0, original.Height);
            if (right <= left || bottom <= top) { invalidOrEmptyBoxes++; continue; }
            geometryAccepted++;
            proposed.Add(new Detection
            {
                Label = model.Labels[cls],
                ScorePercent = Math.Round(score * 100d, 2),
                BoundingBox = [left, top, right, bottom]
            });
        }
        // Per-label nonmaximum suppression. Cap proposals to avoid O(N^2) worst cases.
        var selected = new List<Detection>();
        foreach (var detection in proposed.OrderByDescending(x => x.ScorePercent).Take(1000))
        {
            if (selected.Count >= 100) break;
            if (selected.Any(x => x.Label == detection.Label &&
                BoxIou(x.BoundingBox, detection.BoundingBox) > .5))
            {
                removedByNms++;
                continue;
            }
            selected.Add(detection);
        }
        // Group overlapping predictions across ALL classes into one representative
        // observation per image region. Keep original per-class detections for auditing.
        // Do not call the count a validated number of fruits: occlusions and wrong boxes
        // make this an approximate model-region count only.
        float regionIou = Math.Clamp(
            _configuration.GetValue<float?>("AgricultureFruitInspection:RegionIouThreshold") ?? .55f,
            .30f, .85f);
        int maxRegions = Math.Clamp(
            _configuration.GetValue<int?>("AgricultureFruitInspection:MaxRegions") ?? 40,
            1, 100);
        var observations = GroupDistinctRegions(selected, regionIou, maxRegions);
        var defectObservations = observations.Where(d => !IsFreshFruit(d.Label)).ToArray();
        string[] foundLabels = defectObservations.Select(d => d.Label)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string summary = selected.Count == 0
            ? "The detector returned no accepted observations; this does not establish that the sample is healthy."
            : "Preliminary visual inspection: " + observations.Count +
              " distinct model region(s), " + defectObservations.Length +
              " region(s) with a non-fresh visual label" +
              (foundLabels.Length > 0 ? " (" + string.Join(", ", foundLabels) + ")" : "") +
              ". These are not confirmed fruit counts or disease diagnoses.";
        string[] inspectionActions = defectObservations.Length > 0
            ? new[] {
                "Inspect the areas assigned non-fresh visual labels in the original photograph.",
                "Separate severely damaged or deteriorating produce during grading where appropriate.",
                "Check handling pressure, storage moisture and recent field conditions; visual defects can have multiple causes.",
                "Request a plant-pathology assessment if defects are spreading or crop losses are increasing."
              }
            : new[] {
                "Examine fruit surfaces in good lighting, including hidden or shaded sides.",
                "Retake a sharp close-up of any suspicious patch or discolored region.",
                "Do not interpret a fresh_fruit model label as a guarantee of plant health."
              };
        string[] inspectionPrecautions = new[] {
            "No pathogen or disease is identified by this detector; do not select a pesticide based only on these labels.",
            "Follow local approved crop-specific labels and pre-harvest intervals if treatment is subsequently advised."
        };
        var rawLabel = highestRawClass >= 0 && highestRawClass < model.Labels.Length
            ? model.Labels[highestRawClass] : "unknown";
        // The report Note is observable without enabling verbose logging or sharing images.
        string diagnostic = "Fruit inference diagnostics: layout=" +
            (rawYolo ? "raw [1,4+C,N]" : "decoded [1,N,6]") +
            "; candidates=" + count +
            "; highestRawScore=" + (float.IsFinite(highestRawScore)
                ? (highestRawScore * 100f).ToString("0.##", CultureInfo.InvariantCulture) + "%" : "N/A") +
            "; highestRawClass=" + rawLabel +
            "; threshold=" + (threshold * 100f).ToString("0.##", CultureInfo.InvariantCulture) + "%" +
            "; aboveThreshold=" + candidatesAtThreshold +
            "; validGeometry=" + geometryAccepted +
            "; invalidOrEmptyBoxes=" + invalidOrEmptyBoxes +
            "; removedByNms=" + removedByNms +
            "; finalDetections=" + selected.Count + ".";
        _logger.LogInformation("{FruitInferenceDiagnostics}", diagnostic);
        return new Prediction
        {
            Category = "fruit",
            CategorySource = "User selected (not image-verified)",
            KnownCrop = knownCrop,
            CropVerifiedByModel = false,
            Status = selected.Count == 0 ? "Experimental fruit detector: no detections above threshold" : "Experimental fruit defect detection (unvalidated)",
            PredictedLabel = selected.Count == 0 ? "Not identified" : selected[0].Label,
            // The model's labels are fruit defect types, not verified diseases.
            AffectedDisease = "Unable to determine disease from fruit-defect model",
            DiseaseAssessmentStatus = "Not assessed - fruit defects are not disease diagnoses",
            DiseaseAssessmentReason = "The model detects visible fruit defects, not their underlying biological causes.",
            DetectedDefect = defectObservations.Length > 0 ? defectObservations[0].Label :
                selected.Count == 0 ? "Not assessed" : "No non-fresh region identified by the detector",
            CandidateLabel = selected.Count == 0 ? "Not assessed" : selected[0].Label,
            VisualInspectionSummary = summary,
            FruitObservations = observations,
            FruitObservationCount = observations.Count,
            SuspectedDefectObservationCount = defectObservations.Length,
            ImageWidth = original.Width,
            ImageHeight = original.Height,
            ObservedSymptoms = foundLabels.Length > 0
                ? foundLabels.Select(label => "Model visual category: " + label + " (not a confirmed symptom or disease)").ToArray()
                : [],
            RecommendedActions = inspectionActions,
            OrganicCulturalOptions = new[] {
                "Keep sorting surfaces and harvesting containers clean.",
                "Minimize bruising and prolonged wetness where practical."
            },
            PreventionAdvice = new[] {
                "Record crop, variety, collection date and storage conditions for any visibly affected batch.",
                "Review field handling and post-harvest hygiene practices."
            },
            TreatmentPrecautions = inspectionPrecautions,
            ScoreAvailable = selected.Count > 0,
            ModelScorePercent = selected.Count == 0 ? 0 : Math.Round(selected[0].ScorePercent, 2),
            Model = model.Filename,
            Detections = selected,
            Note = diagnostic + " EXPERIMENTAL decoder: " +
                (rawYolo ? "raw YOLO [1,4+classes,N] xywh" : "decoded [1,N,6] xyxy") +
                ". Confirm coordinate scaling and class/box alignment with labeled fruit examples before deployment. " +
                "A defect class is not a confirmed crop disease; crop identity is user-supplied only."
        };
    }

    // Class-agnostic overlap grouping is for DISPLAY ONLY. It never changes the
    // existing per-class NMS detections or reinterprets defect categories as diseases.
    private static List<Detection> GroupDistinctRegions(
        IEnumerable<Detection> detections, float iouThreshold, int maxRegions)
    {
        var regions = new List<Detection>();
        foreach (var detection in detections.OrderByDescending(x => x.ScorePercent))
        {
            if (regions.Any(other => BoxIou(other.BoundingBox, detection.BoundingBox) >= iouThreshold))
                continue;
            regions.Add(detection);
            if (regions.Count >= maxRegions) break;
        }
        return regions;
    }

    private static bool IsFreshFruit(string label) =>
        label.Equals("fresh_fruit", StringComparison.OrdinalIgnoreCase);

    private static double BoxIou(int[] a, int[] b)
    {
        var left = Math.Max(a[0], b[0]); var top = Math.Max(a[1], b[1]);
        var right = Math.Min(a[2], b[2]); var bottom = Math.Min(a[3], b[3]);
        var overlap = Math.Max(0, right - left) * (double)Math.Max(0, bottom - top);
        var areaA = Math.Max(0, a[2] - a[0]) * (double)Math.Max(0, a[3] - a[1]);
        var areaB = Math.Max(0, b[2] - b[0]) * (double)Math.Max(0, b[3] - b[1]);
        var union = areaA + areaB - overlap;
        return union <= 0 ? 0 : overlap / union;
    }

    private static Prediction Unavailable(string category, string reason, string model = "No compatible model") => new()
    {
        Category = category,
        CategorySource = category == "auto" ? "Not identified" : "User selected (not image-verified)",
        Status = "Not assessed - model unavailable or unverified",
        Model = model,
        Note = reason
    };

    private void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        var root = Path.GetFullPath(Path.Combine(_environment.ContentRootPath, "AIModels", "Downloaded"));
        foreach (var spec in Definitions)
        {
            try
            {
                var folder = Path.Combine(root, spec.Folder);
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"Missing {spec.Folder} folder");
                var files = Directory.GetFiles(folder, spec.Filename, SearchOption.AllDirectories);
                if (files.Length != 1)
                    throw new InvalidDataException($"Expected exactly one {spec.Filename} under {spec.Folder}, found {files.Length}.");
                string modelPath = files[0];
                string labelFile = Path.Combine(Path.GetDirectoryName(modelPath)!, spec.Labels);
                if (!File.Exists(labelFile) && spec.Id == "pest")
                {
                    // The published pest label mapping is in the repository root, not mobilenetv3/.
                    var alternates = Directory.GetFiles(folder, spec.Labels, SearchOption.AllDirectories);
                    if (alternates.Length == 1) labelFile = alternates[0];
                }
                if (!File.Exists(labelFile)) throw new FileNotFoundException("Matching label/metadata file is missing", labelFile);
                string[] labels = LoadLabels(spec.Id, labelFile);
                using var sessionOptions = new SessionOptions();
                var session = new InferenceSession(modelPath, sessionOptions);
                try
                {
                    if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                        throw new InvalidDataException("Only one-input one-output models are supported.");
                    string inputName = session.InputMetadata.Keys.Single();
                    var input = session.InputMetadata[inputName];
                    var dims = input.Dimensions;
                    if (input.ElementType != typeof(float) || dims.Length != 4 ||
                        (dims[0] != 1 && dims[0] != -1) || dims[1] != 3 ||
                        (dims[2] > 0 && dims[3] > 0 && dims[2] != dims[3]))
                        throw new InvalidDataException("Expected float32 NCHW [1,3,H,W] model input.");
                    int side = dims[2] > 0 ? dims[2] : spec.FallbackSize;
                    if (side is < 32 or > 2048 || (dims[3] > 0 && dims[3] != side))
                        throw new InvalidDataException("Unsupported input image dimensions.");
                    if (session.OutputMetadata.Values.Single().ElementType != typeof(float))
                        throw new InvalidDataException("Expected float32 ONNX output.");
                    if (spec.Id == "fruit")
                    {
                        var outputDims = session.OutputMetadata.Values.Single().Dimensions;
                        bool rawLayout = outputDims.Length == 3 &&
                            (outputDims[0] == 1 || outputDims[0] == -1) &&
                            (outputDims[1] == 4 + labels.Length) &&
                            (outputDims[2] == -1 || outputDims[2] is >= 1 and <= 20000);
                        bool decodedLayout = outputDims.Length == 3 &&
                            (outputDims[0] == 1 || outputDims[0] == -1) &&
                            (outputDims[2] == 6) &&
                            (outputDims[1] == -1 || outputDims[1] is >= 1 and <= 20000);
                        if (!rawLayout && !decodedLayout)
                            throw new InvalidDataException("Unsupported fruit output: " +
                                string.Join("x", outputDims) + ". Expected [1,4+classes,N] or [1,N,6].");
                    }
                    if (spec.Id != "fruit" && labels.Length < 2)
                        throw new InvalidDataException("Labels unavailable or invalid.");
                    _models.Add(spec.Id, new LoadedModel
                    {
                        Spec = spec,
                        Session = session,
                        Labels = labels,
                        Input = inputName,
                        Filename = Path.GetFileName(modelPath),
                        ImageSize = side,
                        Warnings = spec.Id switch
                        {
                            "crop" => ["Preprocessing and label order must be checked against the crop-model card."],
                            "pest" => ["Verify normalization and expected input resolution for MobileNetV3 model."],
                            "fruit" => ["The supplied model_meta.json declares [1,300,6], but the actual ONNX output is raw [1,9,8400]. Decoder follows actual tensor shape. Validate predictions on labeled fruit photos; defect classes are not diseases."],
                            _ => []
                        }
                    });
                }
                catch { session.Dispose(); throw; }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Downloaded agricultural ONNX model {Model} unavailable", spec.Id);
                _problems[spec.Id] = ex.GetType().Name + ": " + ex.Message;
            }
        }
    }

    private static string[] LoadLabels(string category, string path)
    {
        if (category == "fruit")
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            // Require agreement with the five known labels of this exact model family.
            // Accept a flat array or indexed object under names/classes/labels/class_names.
            string[]? metadataLabels = null;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "names", "classes", "class_names", "labels" })
                {
                    if (!root.TryGetProperty(key, out var names)) continue;
                    if (names.ValueKind == JsonValueKind.Array)
                        metadataLabels = names.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                    else if (names.ValueKind == JsonValueKind.Object)
                    {
                        var indexed = names.EnumerateObject().ToArray();
                        if (indexed.All(x => int.TryParse(x.Name, out _)))
                            metadataLabels = indexed.OrderBy(x => int.Parse(x.Name, CultureInfo.InvariantCulture))
                                .Select(x => x.Value.GetString() ?? "").ToArray();
                    }
                    break;
                }
            }
            var known = new[] { "fresh_fruit", "rot", "scab", "blotch", "bruise" };
            if (metadataLabels is null)
                return known; // published source model card's ordered labels; verify actual model_meta.json
            if (!metadataLabels.SequenceEqual(known, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Fruit model metadata labels do not match this decoder's expected labels.");
            return metadataLabels;
        }
        if (category == "pest")
        {
            var entries = new SortedDictionary<int, string>();
            foreach (var line in File.ReadLines(path))
            {
                var split = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                if (split.Length == 2 && int.TryParse(split[0], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var index))
                    entries[index] = split[1];
            }
            if (entries.Count == 0 || entries.Keys.First() != 0 ||
                entries.Keys.Last() != entries.Count - 1)
                throw new InvalidDataException("Pest label mapping must be indexed consecutively from zero.");
            return entries.Values.ToArray();
        }
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var node = json.RootElement;
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("classes", out var classes)) node = classes;
            else if (node.TryGetProperty("class_names", out var names)) node = names;
            else if (node.TryGetProperty("labels", out var labels)) node = labels;
        }
        if (node.ValueKind == JsonValueKind.Array)
            return node.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        if (node.ValueKind == JsonValueKind.Object)
        {
            var props = node.EnumerateObject().ToArray();
            if (props.All(x => int.TryParse(x.Name, out _)))
                return props.OrderBy(x => int.Parse(x.Name, CultureInfo.InvariantCulture))
                    .Select(x => x.Value.GetString() ?? "").ToArray();
        }
        throw new InvalidDataException("Unsupported JSON label mapping shape; inspect model metadata.");
    }

    private static void ValidateImage(SKBitmap image)
    {
        if (image.Width <= 0 || image.Height <= 0 || (long)image.Width * image.Height > 20_000_000)
            throw new InvalidDataException("Unsupported image dimensions.");
    }

    private static DenseTensor<float> Prepare(SKBitmap image, int side, string resize,
        float[] mean, float[] std)
    {
        using var resized = new SKBitmap(side, side);
        using (var canvas = new SKCanvas(resized))
        using (var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
        {
            canvas.Clear(SKColors.Black);
            SKRect rect;
            if (resize == "stretch") rect = new SKRect(0, 0, side, side);
            else
            {
                var scale = Math.Min(side / (float)image.Width, side / (float)image.Height);
                var width = image.Width * scale; var height = image.Height * scale;
                rect = new SKRect((side - width) / 2, (side - height) / 2,
                    (side + width) / 2, (side + height) / 2);
            }
            canvas.DrawBitmap(image, rect, paint);
            canvas.Flush();
        }
        var tensor = new DenseTensor<float>([1, 3, side, side]);
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                var p = resized.GetPixel(x, y);
                tensor[0, 0, y, x] = (p.Red / 255f - mean[0]) / std[0];
                tensor[0, 1, y, x] = (p.Green / 255f - mean[1]) / std[1];
                tensor[0, 2, y, x] = (p.Blue / 255f - mean[2]) / std[2];
            }
        return tensor;
    }

    public void Dispose()
    {
        lock (_mutex)
        {
            foreach (var model in _models.Values) model.Dispose();
            _models.Clear();
        }
    }
}
