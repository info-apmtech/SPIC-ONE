using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace SpicAPI.Services;

// Fully local ONNX inference. No API key, HTTP client, or external process required.
// A model and its matching manifest/labels must be supplied separately.
public sealed class FreeCropOnnxService : IDisposable
{
    private readonly string _directory;
    private readonly ILogger<FreeCropOnnxService> _logger;
    private readonly Dictionary<string, ModelEntry> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _warnings = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _loadLock = new();
    private bool _loaded;
    private static readonly string[] Categories = { "leaf", "fruit", "crop", "pest", "harvested", "other" };

    private sealed class Manifest
    {
        public string ModelFile { get; set; } = "model.onnx";
        public string LabelsFile { get; set; } = "labels.json";
        public string Kind { get; set; } = "disease"; // disease | identity | pest
        public string InputLayout { get; set; } = "NCHW";
        public string ColorOrder { get; set; } = "RGB";
        public string Normalization { get; set; } = "imagenet"; // imagenet | zero_to_one
        public int Width { get; set; } = 224;
        public int Height { get; set; } = 224;
        public double MinScore { get; set; } = 0.70;
        public bool OutputIsProbabilities { get; set; }
        public string? InputName { get; set; }
        public string? OutputName { get; set; }
    }

    private sealed class ModelEntry : IDisposable
    {
        public required Manifest Config { get; init; }
        public required string[] Labels { get; init; }
        public required InferenceSession Session { get; init; }
        public required string Input { get; init; }
        public required string Output { get; init; }
        public void Dispose() => Session.Dispose();
    }

    public FreeCropOnnxService(IHostEnvironment env, ILogger<FreeCropOnnxService> logger)
    {
        _logger = logger;
        _directory = Path.Combine(env.ContentRootPath, "AIModels", "FreeCrop");
        // Do not open ONNX files at startup or during DI registration.
        // Models are loaded only when the scanner explicitly uses this service.
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_loadLock)
        {
            if (_loaded) return;
            foreach (string category in Categories) Load(category);
            _loaded = true;
        }
    }

    public bool HasModel(string category)
    {
        EnsureLoaded();
        return _models.ContainsKey(category);
    }

    private void Load(string category)
    {
        string folder = Path.Combine(_directory, category);
        string path = Path.Combine(folder, "manifest.json");
        if (!File.Exists(path)) { _warnings[category] = "Not installed: add a matching model, labels and manifest."; return; }
        try
        {
            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<Manifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                      ?? throw new InvalidDataException("Invalid manifest.");
            if (cfg.Width is < 32 or > 1024 || cfg.Height is < 32 or > 1024 || cfg.MinScore < 0 || cfg.MinScore > 1)
                throw new InvalidDataException("Invalid input dimensions or threshold.");
            if (cfg.InputLayout != "NCHW" || cfg.ColorOrder is not ("RGB" or "BGR") ||
                cfg.Normalization is not ("imagenet" or "zero_to_one") || cfg.Kind is not ("disease" or "identity" or "pest"))
                throw new InvalidDataException("Unsupported manifest input layout, color order, normalization or kind.");
            // Do not accept absolute filenames or traversal in manifest.
            string model = SafeChildFile(folder, cfg.ModelFile);
            string labelsFile = SafeChildFile(folder, cfg.LabelsFile);
            string[] labels = JsonSerializer.Deserialize<string[]>(File.ReadAllText(labelsFile))
                ?? throw new InvalidDataException("Labels must be a JSON string array.");
            if (labels.Length < 2 || labels.Any(string.IsNullOrWhiteSpace) || labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != labels.Length)
                throw new InvalidDataException("Labels are missing or duplicated.");
            var session = new InferenceSession(model);
            try
            {
                string input = cfg.InputName ?? session.InputMetadata.Keys.Single();
                string output = cfg.OutputName ?? session.OutputMetadata.Keys.Single();
                if (!session.InputMetadata.TryGetValue(input, out var meta) || meta.ElementType != typeof(float))
                    throw new InvalidDataException("Model must accept float32 image tensor.");
                var dims = meta.Dimensions;
                if (dims.Length != 4 || (dims[0] > 0 && dims[0] != 1) ||
                    (dims[1] > 0 && dims[1] != 3) ||
                    (dims[2] > 0 && dims[2] != cfg.Height) ||
                    (dims[3] > 0 && dims[3] != cfg.Width))
                    throw new InvalidDataException("ONNX model expects a different layout or image size. Only NCHW [1,3,H,W] is supported.");
                if (!session.OutputMetadata.ContainsKey(output))
                    throw new InvalidDataException("Output name not found.");
                _models[category] = new ModelEntry { Config = cfg, Labels = labels, Session = session, Input = input, Output = output };
                _warnings[category] = $"Loaded {labels.Length} classes; field accuracy is not established by loading the model.";
            }
            catch { session.Dispose(); throw; }
        }
        catch (Exception ex)
        {
            _warnings[category] = "Model unavailable: " + ex.Message;
            _logger.LogWarning(ex, "Unable to load free ONNX model for {Category}", category);
        }
    }

    private static string SafeChildFile(string folder, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.GetFileName(relative) != relative)
            throw new InvalidDataException("Manifest file names must not contain directories.");
        string full = Path.Combine(folder, relative);
        if (!File.Exists(full)) throw new FileNotFoundException("Missing model/label file", relative);
        return full;
    }

    public object Status()
    {
        EnsureLoaded();
        return new
        {
            contractVersion = "SPIC-FREE-ONNX-v1-20261123",
            externalApiRequired = false,
            categoryCapabilities = Categories.Select(c => new
            {
                category = c,
                diseaseReady = _models.TryGetValue(c, out var m) && m.Config.Kind == "disease",
                otherModelReady = _models.ContainsKey(c),
                limitation = _warnings[c]
            }).Concat(new[] { new
        {
            category = "auto", diseaseReady = false, otherModelReady = false,
            limitation = "Automatic part identification needs a separate trained image-type classifier."
        }}).ToArray(),
            warnings = _warnings
        };
    }

    public CropReport Analyze(byte[] image, string category, string knownCrop)
    {
        EnsureLoaded();
        var result = NewReport(category, knownCrop);
        if (category == "auto")
        {
            result.DiseaseAssessmentReason = "Automatic category identification is not installed. Please choose the photographed part.";
            return result;
        }
        if (!_models.TryGetValue(category, out var model))
        {
            result.DiseaseAssessmentReason = _warnings.GetValueOrDefault(category, "No compatible ONNX model is installed.");
            return result;
        }
        try
        {
            using var bmp = SKBitmap.Decode(image) ?? throw new InvalidDataException("Image cannot be decoded.");
            if (bmp.Width < 1 || bmp.Height < 1 || (long)bmp.Width * bmp.Height > 20_000_000)
                throw new InvalidDataException("Image size invalid.");
            using var resized = bmp.Resize(new SKImageInfo(model.Config.Width, model.Config.Height), SKFilterQuality.Medium)
                               ?? throw new InvalidDataException("Image resize failed.");
            var tensor = new DenseTensor<float>(new[] { 1, 3, model.Config.Height, model.Config.Width });
            var mean = new[] { .485f, .456f, .406f };
            var std = new[] { .229f, .224f, .225f };
            for (int y = 0; y < model.Config.Height; y++)
                for (int x = 0; x < model.Config.Width; x++)
                {
                    var p = resized.GetPixel(x, y);
                    var v = model.Config.ColorOrder == "BGR" ? new[] { p.Blue, p.Green, p.Red } : new[] { p.Red, p.Green, p.Blue };
                    for (int c = 0; c < 3; c++)
                    {
                        float z = v[c] / 255f;
                        tensor[0, c, y, x] = model.Config.Normalization == "imagenet" ? (z - mean[c]) / std[c] : z;
                    }
                }
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(model.Input, tensor) };
            using var outputs = model.Session.Run(inputs);
            var output = outputs.Single(o => o.Name == model.Output).AsTensor<float>();
            float[] raw = output.ToArray();
            if (raw.Length != model.Labels.Length || raw.Any(v => float.IsNaN(v) || float.IsInfinity(v)))
                throw new InvalidDataException("Model output length/values do not match ordered labels.");
            double[] scores = model.Config.OutputIsProbabilities ? ValidateProbabilities(raw) : Softmax(raw);
            var ranking = Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).Take(3).ToArray();
            int winner = ranking[0];
            string label = model.Labels[winner];
            double confidence = scores[winner];
            result.Model = $"Local ONNX: {category}/model.onnx";
            result.ModelScorePercent = Math.Round(confidence * 100, 2);
            result.ScoreAvailable = true;
            result.PredictedLabel = label;
            result.TopCandidates = ranking.Select(i => new Candidate
            {
                Label = model.Labels[i],
                ScorePercent = Math.Round(scores[i] * 100, 2),
                MatchesKnownCrop = CropMatches(model.Labels[i], knownCrop)
            }).ToList();
            if (model.Config.Kind != "disease")
            {
                result.Status = "Classification only";
                result.DiseaseAssessmentReason = "This local model classifies identity/pest, not a validated disease cause.";
                return result;
            }
            if (!string.IsNullOrWhiteSpace(knownCrop) && !CropMatches(label, knownCrop))
            {
                result.DiseaseAssessmentReason = "Top model class conflicts with the entered crop. Disease prediction suppressed.";
                result.PossibleDiseaseCandidate = label;
                return result;
            }
            if (confidence < model.Config.MinScore)
            {
                result.DiseaseAssessmentReason = "Prediction below configured acceptance threshold; no disease named.";
                result.PossibleDiseaseCandidate = label;
                return result;
            }
            string disease = DiseasePart(label);
            if (disease.Equals("healthy", StringComparison.OrdinalIgnoreCase) ||
                disease.Equals("normal", StringComparison.OrdinalIgnoreCase))
            {
                result.Status = "No supported disease class detected";
                result.DiseaseAssessmentStatus = "Preliminary model prediction";
                result.AffectedDisease = "No disease class detected by the installed classifier";
                result.DiseaseDescription = "The model selected a healthy/normal class. This does not prove the plant is disease-free.";
                result.DiseaseAssessmentReason = "Preliminary classifier result; check symptoms and other causes.";
                return result;
            }
            result.Status = "Preliminary image classification";
            result.DiseaseAssessmentStatus = "Preliminary model prediction";
            result.AffectedDisease = disease;
            result.DiseaseDescription = $"The locally installed model classified the image as '{label}'. This is not a laboratory-confirmed diagnosis.";
            result.DiseaseAssessmentReason = "Accepted as a preliminary model class; verify symptoms and other possible causes.";
            ApplyEvidenceBasedNotes(result, knownCrop, disease);
            result.RecommendedActions = new[]
            {
                "Examine several affected and unaffected plants and photograph representative symptoms.",
                "Separate heavily damaged produce when appropriate; avoid spreading contaminated plant material.",
                "Consult a local agricultural extension officer before choosing a treatment."
            };
            result.OrganicCulturalOptions = new[]
            {
                "Improve airflow and drainage and avoid unnecessary leaf wetness.",
                "Use crop-appropriate sanitation, dispose of severely affected material safely, and clean tools."
            };
            result.PreventionAdvice = new[]
            {
                "Monitor crop condition regularly and keep records of when symptoms appeared.",
                "Use healthy planting material and locally recommended integrated crop management."
            };
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local ONNX inference failed for {Category}", category);
            result.DiseaseAssessmentReason = "Local model inference failed: check server logs, preprocessing and model labels.";
            return result;
        }
    }

    // These are general reference descriptions, not symptoms observed by image analysis.
    private static void ApplyEvidenceBasedNotes(CropReport report, string crop, string disease)
    {
        if (!crop.Equals("Tomato", StringComparison.OrdinalIgnoreCase)) return;
        if (disease.Contains("early blight", StringComparison.OrdinalIgnoreCase))
        {
            report.DiseaseDescription = "The installed model selected a class consistent with tomato early blight. Typical field signs may include brown lesions with concentric rings on older leaves. These signs have NOT been independently verified in the uploaded image.";
            report.PossibleCauses = new[] { "Early blight (Alternaria species), if confirmed", "Other foliar spots, nutrient or environmental injury" };
        }
        else if (disease.Contains("late blight", StringComparison.OrdinalIgnoreCase))
        {
            report.DiseaseDescription = "The installed model selected a class consistent with late blight. Typical field signs may include water-soaked foliar lesions under humid conditions. These signs have NOT been independently verified in the uploaded image.";
            report.PossibleCauses = new[] { "Late blight (Phytophthora infestans), if confirmed", "Other foliar diseases and environmental damage" };
        }
        else if (disease.Contains("bacterial spot", StringComparison.OrdinalIgnoreCase))
        {
            report.DiseaseDescription = "The installed model selected a tomato bacterial spot class. Typical field signs may include dark leaf or fruit lesions, but these signs have NOT been independently verified in the image.";
            report.PossibleCauses = new[] { "Bacterial spot (Xanthomonas species), if confirmed", "Other bacterial, fungal or physical injury" };
        }
    }

    private static bool CropMatches(string label, string crop)
    {
        if (string.IsNullOrWhiteSpace(crop)) return false;
        static string Canonical(string s) => new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        string l = Canonical(label.Split(new[] { "___", "__", "_", " - " }, StringSplitOptions.None)[0]);
        string k = Canonical(crop);
        return l == k || (k == "bellpepper" && l is "pepperbell" or "bellpepper") ||
               (k == "maize" && l == "corn") || (k == "corn" && l == "maize");
    }

    private static string DiseasePart(string label)
    {
        int p = label.IndexOf("___", StringComparison.Ordinal);
        string part = p >= 0 ? label[(p + 3)..] : label;
        return part.Replace('_', ' ').Trim();
    }

    private static double[] ValidateProbabilities(float[] raw)
    {
        if (raw.Any(x => x < 0 || x > 1)) throw new InvalidDataException("Output probabilities outside [0,1].");
        double sum = raw.Sum(x => (double)x);
        if (sum < .98 || sum > 1.02) throw new InvalidDataException("Output probabilities do not sum to 1.");
        return raw.Select(x => x / sum).ToArray();
    }

    private static double[] Softmax(float[] values)
    {
        double max = values.Max();
        var exps = values.Select(v => Math.Exp(v - max)).ToArray();
        double sum = exps.Sum();
        return exps.Select(v => v / sum).ToArray();
    }

    private static CropReport NewReport(string category, string knownCrop) => new()
    {
        Category = category,
        KnownCrop = knownCrop,
        Note = "No paid API or external image transfer. A local classifier's confidence is not a field-validated diagnosis.",
        RecommendedActions = new[] { "Retake a focused close-up in good light and inspect additional plants.", "Ask a local crop specialist if the condition is spreading." },
        TreatmentPrecautions = new[] { "Do not apply pesticides solely because of this preliminary image assessment.", "Follow locally approved crop labels and expert recommendations." }
    };

    public void Dispose() { foreach (var entry in _models.Values) entry.Dispose(); }
}

public sealed class CropReport
{
    public string Category { get; set; } = "";
    public string CategorySource { get; set; } = "User selected; not independently image-verified";
    public string KnownCrop { get; set; } = "";
    public bool CropVerifiedByModel { get; set; }
    public string Status { get; set; } = "Not assessed";
    public string PredictedLabel { get; set; } = "Not identified";
    public string AffectedDisease { get; set; } = "";
    public string DiseaseAssessmentStatus { get; set; } = "Not assessed";
    public string DiseaseAssessmentReason { get; set; } = "A matching local disease model is required.";
    public string DiseaseDescription { get; set; } = "";
    public string DiseaseSeverity { get; set; } = "Not assessed";
    public string DiagnosticConfidenceNote { get; set; } = "Model scores are not calibrated field confidence.";
    public string[] ObservedSymptoms { get; set; } = Array.Empty<string>();
    public string[] PossibleCauses { get; set; } = Array.Empty<string>();
    public string[] RecommendedActions { get; set; } = Array.Empty<string>();
    public string[] PreventionAdvice { get; set; } = Array.Empty<string>();
    public string[] OrganicCulturalOptions { get; set; } = Array.Empty<string>();
    public string[] TreatmentPrecautions { get; set; } = Array.Empty<string>();
    public string ExpertAdvice { get; set; } = "Verify with a local agricultural specialist before treatment.";
    public string PossibleDiseaseCandidate { get; set; } = "";
    public double? PossibleDiseaseCandidateScorePercent { get; set; }
    public string DetectedDefect { get; set; } = "Not assessed";
    public bool ScoreAvailable { get; set; }
    public double ModelScorePercent { get; set; }
    public string Model { get; set; } = "No compatible local model";
    public string Note { get; set; } = "";
    public string IntegrationVersion { get; set; } = "SPIC-FREE-ONNX-v1-20261123";
    public List<Candidate> TopCandidates { get; set; } = new();
    public List<object> Detections { get; set; } = new();
}
public sealed class Candidate
{
    public string Label { get; set; } = "";
    public double ScorePercent { get; set; }
    public bool MatchesKnownCrop { get; set; }
}
