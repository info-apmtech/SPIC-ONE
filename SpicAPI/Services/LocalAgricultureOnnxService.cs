using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

// Generic, local classification models. Each model MUST have a manifest matching its training data.
public sealed class LocalAgricultureOnnxService : IDisposable
{
    private readonly List<ModelRunner> _models = [];
    private readonly ILogger<LocalAgricultureOnnxService> _logger;
    private readonly ImageNetAutoIdentifyService _imageNet;
    private readonly List<string> _startupWarnings = [];

    // Returns only non-sensitive model-loading diagnostics for authorized API callers.
    public object GetModelStatus() => new
    {
        loadedModels = _models.Count,
        configuredNames = _models.Select(m => m.Name).ToArray(),
        warnings = _startupWarnings.ToArray(),
        manifestPattern = "*.model.json"
    };

    public LocalAgricultureOnnxService(IWebHostEnvironment env, ILogger<LocalAgricultureOnnxService> logger, ILoggerFactory loggerFactory)
    {
        _logger = logger;
        _imageNet = new ImageNetAutoIdentifyService(
     env,
     loggerFactory.CreateLogger<ImageNetAutoIdentifyService>());
        var folder = Path.Combine(env.ContentRootPath, "AIModels", "Local");
        if (!Directory.Exists(folder))
        {
            logger.LogWarning("Local agricultural model directory not found: {Directory}", folder);
            _startupWarnings.Add("AIModels/Local directory not found in the API content root.");
            return;
        }
        // Sample manifests do not contain weights. Do not attempt to load them.
        // Real manifests must name actual classifier files, with matching preprocessing.
        foreach (var manifestPath in Directory.GetFiles(folder, "*.model.json"))
        {
            var filename = Path.GetFileName(manifestPath);
            if (filename.StartsWith("example-", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("Skipping example ONNX manifest {Manifest}; no trained model is implied", filename);
                continue;
            }
            try
            {
                var spec = JsonSerializer.Deserialize<OnnxModelSpec>(File.ReadAllText(manifestPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("Empty model manifest");
                if (!spec.Enabled)
                {
                    logger.LogInformation("Skipping disabled local ONNX manifest {Manifest}", filename);
                    continue;
                }
                _models.Add(new ModelRunner(folder, spec));
                logger.LogInformation("Loaded agricultural ONNX model {Name}", spec.Name);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not load genuine agricultural ONNX manifest {Manifest}", manifestPath);
                _startupWarnings.Add($"Failed to load manifest {filename}: {e.GetType().Name}. Check API logs.");
            }
        }
        if (_models.Count == 0)
        {
            _startupWarnings.Add("No enabled compatible additional ONNX models loaded. Verify *.model.json files and model metadata.");
            var candidates = Directory.GetFiles(folder)
                .Select(Path.GetFileName)
                .Where(f => f is not null &&
                    (f.EndsWith(".model", StringComparison.OrdinalIgnoreCase) ||
                     f.EndsWith(".example", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (candidates.Length > 0)
                _startupWarnings.Add("Files ending in .model or .example are NOT loaded as manifests; inspect full filenames with Windows file extensions visible.");
        }
        logger.LogInformation("Active additional agricultural ONNX models: {Count}", _models.Count);
    }

    public PlantAnalysisResultDto Analyze(byte[] bytes, string category, string crop)
    {
        var matching = _models.Where(x => x.Categories.Contains(category)).ToList();
        // Only leaf disease models may diagnose leaves; general image classifiers identify classes only.
        var diseases = matching.Where(x => x.Task == "disease" && x.SupportsCrop(crop));
        var identification = matching.FirstOrDefault(x => x.Task == "identification");
        PlantAnalysisResultDto? identity = null;
        if (identification is not null)
        {
            try { identity = identification.Predict(bytes, category); }
            catch (Exception e) { _logger.LogError(e, "Agricultural identity ONNX inference failed"); }
        }
        foreach (var disease in diseases)
        {
            try
            {
                var result = disease.Predict(bytes, category);
                if (string.Equals(result.PlantName, crop, StringComparison.OrdinalIgnoreCase)
                    && result.DiseaseAssessmentAvailable)
                {
                    result.PlantIdentificationAvailable = identity?.PlantIdentificationAvailable ?? false;
                    return result;
                }
            }
            catch (Exception e) { _logger.LogError(e, "Agricultural disease ONNX inference failed"); }
        }
        if (identity is not null) return identity;
        return new PlantAnalysisResultDto
        {
            ImageCategory = category,
            PlantPart = category + " (user selected)",
            PlantName = string.IsNullOrWhiteSpace(crop) ? "Not identified" : crop + " (user supplied)",
            AnalysisSource = "No compatible local ONNX model available",
            AssessmentStatus = "Not assessed",
            HealthStatus = "Not assessed",
            DiseaseName = "Not assessed",
            RequiresReview = true,
            Message = "Image validated, but no trained local ONNX model covers this selection. " +
                      "Install compatible model weights and an accurate manifest."
        };
    }

    // Automatic recognition requires a real trained part/category classifier. Never infer a
    // category from the PlantVillage disease labels or from a filename/extension.
    public PlantAnalysisResultDto AnalyzeAuto(byte[] bytes)
    {
        var categoryModel = _models.FirstOrDefault(x => x.Task == "category");
        if (categoryModel is null)
        {
            // ImageNet can identify a SMALL subset of named agricultural objects, not leaves or
            // diseases. Only return candidates from explicitly mapped ImageNet classes.
            try
            {
                var imageNetResult = _imageNet.TryIdentify(bytes);
                if (imageNetResult is not null)
                    return imageNetResult;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ImageNet fallback inference failed");
                return AutoUnavailable("ImageNet fallback encountered an inference error. See API logs and model configuration.");
            }
            return AutoUnavailable("No compatible automatic agricultural category/crop model is installed, " +
                "or the ImageNet fallback could not identify a supported object. " +
                "Install a crop/part-specific ONNX model for leaf, seed, pest, disease and broader crop recognition.");
        }

        PlantAnalysisResultDto partPrediction;
        try { partPrediction = categoryModel.Predict(bytes, "Other"); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Automatic category ONNX prediction failed");
            return AutoUnavailable("The installed image-category classifier could not process this image. Check API logs.");
        }

        var part = partPrediction.PlantName.Replace(" (AI candidate)", "", StringComparison.Ordinal).Trim();
        var recognizedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Leaf", "Seed", "Crop", "Tree", "Fruit", "Flower", "Stem", "Pest", "Root", "Other" };
        if (!partPrediction.PlantIdentificationAvailable || !recognizedParts.Contains(part))
            return AutoUnavailable("Image category is uncertain. Please provide a clearer image for analysis.");

        var identityModel = _models.FirstOrDefault(x => x.Task == "identification" && x.Categories.Contains(part));
        if (identityModel is null)
            return new PlantAnalysisResultDto
            {
                ImageCategory = part,
                PlantPart = part + " (AI candidate)",
                PlantName = "Not identified",
                AssessmentStatus = "Category identified",
                AnalysisSource = "Local category ONNX",
                HealthStatus = "Not assessed",
                DiseaseName = "Not assessed",
                RequiresReview = true,
                Message = "The image category was identified, but no compatible crop-identification ONNX model is installed. " +
                          "Disease assessment was not attempted."
            };

        PlantAnalysisResultDto identified;
        try { identified = identityModel.Predict(bytes, part); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Automatic crop identity ONNX prediction failed");
            return AutoUnavailable("Image category was identified, but crop recognition failed. Check API logs.");
        }
        identified.ImageCategory = part;
        identified.PlantPart = part + " (AI candidate)";
        if (!identified.PlantIdentificationAvailable)
        {
            identified.PlantName = "Not identified";
            identified.Message = "Crop identification is uncertain. No disease assessment can be assigned safely.";
            return identified;
        }

        var crop = identified.PlantName.Replace(" (AI candidate)", "", StringComparison.Ordinal).Trim();
        var disease = _models.FirstOrDefault(x => x.Task == "disease" &&
            x.Categories.Contains(part) && x.SupportsCrop(crop));
        if (disease is not null)
        {
            try
            {
                var result = disease.Predict(bytes, part);
                if (result.PlantName.Equals(crop, StringComparison.OrdinalIgnoreCase))
                {
                    result.PlantIdentificationAvailable = true;
                    result.ImageCategory = part;
                    result.PlantPart = part + " (AI candidate)";
                    return result;
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "Automatic disease prediction failed for {Crop}", crop); }
        }
        identified.PlantName = crop + " (AI candidate)";
        identified.DiseaseName = "Not assessed";
        identified.HealthStatus = "Not assessed";
        identified.Message = "Crop recognized as a candidate, but no compatible disease classifier is installed " +
            "or its result did not match the identified crop.";
        return identified;
    }

    private static PlantAnalysisResultDto AutoUnavailable(string message) => new()
    {
        ImageCategory = "Not identified",
        PlantPart = "Not identified",
        PlantName = "Not identified",
        HealthStatus = "Not assessed",
        DiseaseName = "Not assessed",
        AssessmentStatus = "Auto identification unavailable",
        AnalysisSource = "No compatible automatic identification model",
        RequiresReview = true,
        Message = message
    };

    public void Dispose() { foreach (var runner in _models) runner.Dispose(); _imageNet.Dispose(); }

    private sealed class OnnxModelSpec
    {
        public OnnxModelSpec() { }
        public bool Enabled { get; set; } = true;
        public string Name { get; set; } = "";
        public string ModelFile { get; set; } = "";
        public string LabelsFile { get; set; } = "";
        // disease or identification
        public string Task { get; set; } = "identification";
        public string[] Categories { get; set; } = [];
        public int ImageSize { get; set; } = 224;
        public bool OutputIsLogits { get; set; } = true;
        public float MinScore { get; set; } = 0.75f;
        // 0..1 normalized RGB, optionally ImageNet normalization
        public float[] Mean { get; set; } = [0.485f, 0.456f, 0.406f];
        public float[] Std { get; set; } = [0.229f, 0.224f, 0.225f];
        // centerCrop or stretch; must match actual training transform
        public string Resize { get; set; } = "centerCrop";
    }

    private sealed class ModelRunner : IDisposable
    {
        private readonly InferenceSession _session;
        private readonly string _input;
        private readonly string[] _labels;
        private readonly OnnxModelSpec _spec;
        public string Name => _spec.Name;
        public string Task => _spec.Task.ToLowerInvariant();
        public HashSet<string> Categories { get; }

        public ModelRunner(string baseFolder, OnnxModelSpec spec)
        {
            _spec = spec;
            if (string.IsNullOrWhiteSpace(spec.Name) || spec.ImageSize is < 32 or > 1024 ||
                spec.MinScore is < 0 or > 1 || spec.Mean.Length != 3 || spec.Std.Length != 3 ||
                spec.Std.Any(x => x <= 0) ||
                (spec.Task != "disease" && spec.Task != "identification" && spec.Task != "category"))
                throw new InvalidDataException("Invalid ONNX model manifest");
            Categories = new HashSet<string>(spec.Categories, StringComparer.OrdinalIgnoreCase);
            var model = Resolve(baseFolder, spec.ModelFile);
            var labels = Resolve(baseFolder, spec.LabelsFile);
            if (!File.Exists(model)) throw new FileNotFoundException("Configured ONNX model is missing", model);
            if (!File.Exists(labels)) throw new FileNotFoundException("Configured ONNX labels are missing", labels);
            _labels = File.ReadAllLines(labels).Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            if (_labels.Length < 2) throw new InvalidDataException("At least two labels are required");
            _session = new InferenceSession(model);
            try
            {
                if (_session.InputMetadata.Count != 1 || _session.OutputMetadata.Count != 1)
                    throw new InvalidDataException("Requires a single-input single-output classifier");
                _input = _session.InputMetadata.Keys.Single();
                var md = _session.InputMetadata[_input];
                var d = md.Dimensions;
                if (md.ElementType != typeof(float) || d.Length != 4 ||
                    (d[0] != 1 && d[0] != -1) || d[1] != 3 ||
                    (d[2] != spec.ImageSize && d[2] != -1) ||
                    (d[3] != spec.ImageSize && d[3] != -1))
                    throw new InvalidDataException("Expected FLOAT32 NCHW classifier input");
            }
            catch { _session.Dispose(); throw; }
        }

        public bool SupportsCrop(string crop) => !string.IsNullOrWhiteSpace(crop) &&
            _labels.Select(ParseLabel).Any(x => x.Plant.Equals(crop.Trim(), StringComparison.OrdinalIgnoreCase));

        public PlantAnalysisResultDto Predict(byte[] bytes, string category)
        {
            using var original = SKBitmap.Decode(bytes) ?? throw new InvalidDataException("Bad image");
            var side = _spec.ImageSize;
            using var resized = new SKBitmap(side, side);
            using (var canvas = new SKCanvas(resized))
            using (var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
            {
                canvas.Clear(SKColors.Black);
                SKRect dest;
                if (_spec.Resize.Equals("stretch", StringComparison.OrdinalIgnoreCase))
                    dest = new SKRect(0, 0, side, side);
                else
                {
                    var scale = Math.Max(side / (float)original.Width, side / (float)original.Height);
                    var w = original.Width * scale;
                    var h = original.Height * scale;
                    dest = new SKRect((side - w) / 2f, (side - h) / 2f,
                        (side + w) / 2f, (side + h) / 2f);
                }
                canvas.DrawBitmap(original, dest, paint);
                canvas.Flush();
            }
            var tensor = new DenseTensor<float>([1, 3, side, side]);
            for (var y = 0; y < side; y++)
                for (var x = 0; x < side; x++)
                {
                    var p = resized.GetPixel(x, y);
                    tensor[0, 0, y, x] = (p.Red / 255f - _spec.Mean[0]) / _spec.Std[0];
                    tensor[0, 1, y, x] = (p.Green / 255f - _spec.Mean[1]) / _spec.Std[1];
                    tensor[0, 2, y, x] = (p.Blue / 255f - _spec.Mean[2]) / _spec.Std[2];
                }
            using var raw = _session.Run([NamedOnnxValue.CreateFromTensor(_input, tensor)]);
            var scores = raw.Single().AsTensor<float>().ToArray();
            if (scores.Length == 0 || scores.Length != _labels.Length || scores.Any(s => !float.IsFinite(s)))
                throw new InvalidDataException("Model labels/output mismatch");
            if (_spec.OutputIsLogits)
            {
                var max = scores.Max();
                var probs = scores.Select(s => Math.Exp(s - max)).ToArray();
                var total = probs.Sum();
                scores = probs.Select(p => (float)(p / total)).ToArray();
            }
            else if (scores.Any(x => x < 0 || x > 1) || Math.Abs(scores.Sum() - 1) > .02f)
                throw new InvalidDataException("Expected probabilities");
            var index = Array.IndexOf(scores, scores.Max());
            var confidence = scores[index];
            var reliable = confidence >= _spec.MinScore;
            var parsed = ParseLabel(_labels[index]);
            if (Task == "disease")
            {
                var valid = parsed.Plant != "Unknown" && parsed.Condition != "Unknown";
                var accepted = reliable && valid;
                var healthy = parsed.Condition.Equals("Healthy", StringComparison.OrdinalIgnoreCase);
                return new PlantAnalysisResultDto
                {
                    ImageCategory = category,
                    PlantPart = category + " (user selected)",
                    PlantName = accepted ? parsed.Plant : "Not identified",
                    DiseaseName = accepted ? parsed.Condition : "Not established",
                    HealthStatus = accepted ? (healthy ? "Healthy (predicted)" : "Suspected disease") : "Uncertain",
                    AssessmentStatus = accepted ? "Preliminary classification" : "Uncertain",
                    ModelScoreAvailable = true,
                    ModelScorePercent = confidence * 100,
                    DiseaseAssessmentAvailable = accepted,
                    RequiresReview = true,
                    AnalysisSource = _spec.Name + " (local ONNX)",
                    Message = "Classifier score is not diagnostic accuracy. Verify with an expert."
                };
            }
            return new PlantAnalysisResultDto
            {
                ImageCategory = category,
                PlantPart = category + " (user selected)",
                PlantName = reliable ? _labels[index] + " (AI candidate)" : "Not identified",
                PlantIdentificationAvailable = reliable,
                ModelScoreAvailable = true,
                ModelScorePercent = confidence * 100,
                HealthStatus = "Not assessed",
                DiseaseName = "Not assessed",
                AssessmentStatus = reliable ? "Object identification only" : "Uncertain",
                RequiresReview = true,
                AnalysisSource = _spec.Name + " (local ONNX)",
                Message = "This model identifies a candidate object; it cannot diagnose disease. " +
                          "The score is not a calibrated certainty."
            };
        }

        private static (string Plant, string Condition) ParseLabel(string label)
        {
            if (label.StartsWith("Pepper__bell___", StringComparison.OrdinalIgnoreCase))
                return ("Bell Pepper", Clean(label["Pepper__bell___".Length..]));
            var sections = label.Split(["___"], 2, StringSplitOptions.None);
            if (sections.Length == 2) return (Clean(sections[0]), Clean(sections[1]));
            if (label.StartsWith("Tomato_", StringComparison.OrdinalIgnoreCase))
                return ("Tomato", Clean(label["Tomato_".Length..]));
            return ("Unknown", "Unknown");
        }
        private static string Clean(string raw) => raw.Replace('_', ' ').Trim();
        private static string Resolve(string baseFolder, string file)
        {
            if (string.IsNullOrWhiteSpace(file) || Path.IsPathRooted(file))
                throw new InvalidDataException("Model filename must be relative");
            // Allow ../plant_disease.onnx, but never access outside AIModels.
            var root = Path.GetFullPath(Path.Combine(baseFolder, ".."));
            var full = Path.GetFullPath(Path.Combine(baseFolder, file));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Model file must stay within AIModels directory");
            return full;
        }
        public void Dispose() => _session.Dispose();
    }
}
