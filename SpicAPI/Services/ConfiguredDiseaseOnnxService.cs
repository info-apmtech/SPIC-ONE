using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace SpicAPI.Services;

/// <summary>
/// Optional, validated crop-and-part disease classifiers. Every configured part has its
/// own weights, ordered labels and preprocessing; NO inference is invented when absent.
/// Does not substitute crop ID, fruit-defect detection, or generic ImageNet models.
/// </summary>
public sealed class ConfiguredDiseaseOnnxService : IDisposable
{
    private static readonly string[] Parts = ["leaf", "fruit", "whole", "pest", "other"];
    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _config;
    private readonly ILogger<ConfiguredDiseaseOnnxService> _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, Runtime> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;

    private sealed class Runtime : IDisposable
    {
        public required InferenceSession Session { get; init; }
        public required string InputName { get; init; }
        public required string[] Labels { get; init; }
        public required int Side { get; init; }
        public required bool Logits { get; init; }
        public required bool Stretch { get; init; }
        public required float[] Mean { get; init; }
        public required float[] Std { get; init; }
        public required double MinimumScore { get; init; }
        public required string Filename { get; init; }
        public void Dispose() => Session.Dispose();
    }

    public ConfiguredDiseaseOnnxService(IWebHostEnvironment environment, IConfiguration config,
        ILogger<ConfiguredDiseaseOnnxService> logger)
    {
        _environment = environment; _config = config; _logger = logger;
    }

    public object Status()
    {
        lock (_sync)
        {
            Initialize();
            return Parts.Select(part => new
            {
                part,
                loaded = _loaded.ContainsKey(part),
                model = _loaded.TryGetValue(part, out var runtime) ? runtime.Filename : null,
                labelCount = _loaded.TryGetValue(part, out runtime) ? runtime.Labels.Length : 0,
                problem = _errors.GetValueOrDefault(part) ?? ""
            }).ToArray();
        }
    }

    public bool HasModel(string part)
    {
        lock (_sync)
        {
            Initialize();
            return _loaded.ContainsKey(part);
        }
    }

    public DownloadedAgricultureOnnxService.Prediction Predict(byte[] data, string part, string crop)
    {
        lock (_sync)
        {
            Initialize();
            if (!_loaded.TryGetValue(part, out var model))
                return NoModel(part, crop, _errors.GetValueOrDefault(part) ?? "No validated model installed for this image part.");
            if (string.IsNullOrWhiteSpace(crop))
                return NoModel(part, crop, "Enter a known crop. This disease model does not independently identify the crop.");

            using var original = SKBitmap.Decode(data) ?? throw new InvalidDataException("Cannot decode image.");
            if (original.Width < 1 || original.Height < 1 || (long)original.Width * original.Height > 20_000_000)
                throw new InvalidDataException("Invalid image dimensions.");
            using var resized = new SKBitmap(model.Side, model.Side);
            using (var canvas = new SKCanvas(resized))
            using (var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
            {
                canvas.Clear(SKColors.Black);
                var rectangle = new SKRect(0, 0, model.Side, model.Side);
                if (!model.Stretch)
                {
                    var scale = Math.Min(model.Side / (float)original.Width, model.Side / (float)original.Height);
                    var w = original.Width * scale;
                    var h = original.Height * scale;
                    rectangle = new SKRect((model.Side - w) / 2, (model.Side - h) / 2,
                        (model.Side + w) / 2, (model.Side + h) / 2);
                }
                canvas.DrawBitmap(original, rectangle, paint);
                canvas.Flush();
            }
            var tensor = new DenseTensor<float>([1, 3, model.Side, model.Side]);
            for (var y = 0; y < model.Side; y++)
                for (var x = 0; x < model.Side; x++)
                {
                    var pixel = resized.GetPixel(x, y);
                    tensor[0, 0, y, x] = (pixel.Red / 255f - model.Mean[0]) / model.Std[0];
                    tensor[0, 1, y, x] = (pixel.Green / 255f - model.Mean[1]) / model.Std[1];
                    tensor[0, 2, y, x] = (pixel.Blue / 255f - model.Mean[2]) / model.Std[2];
                }
            using var result = model.Session.Run([NamedOnnxValue.CreateFromTensor(model.InputName, tensor)]);
            var raw = result.Single().AsTensor<float>().ToArray();
            if (raw.Length != model.Labels.Length || raw.Any(x => !float.IsFinite(x)))
                throw new InvalidDataException("Disease classifier returned invalid scores or class count.");
            double[] scores;
            if (model.Logits)
            {
                var max = raw.Max();
                var exp = raw.Select(x => Math.Exp(x - max)).ToArray();
                var sum = exp.Sum();
                if (!double.IsFinite(sum) || sum <= 0) throw new InvalidDataException("Invalid softmax output.");
                scores = exp.Select(x => x / sum).ToArray();
            }
            else
            {
                if (raw.Any(x => x is < 0 or > 1) || Math.Abs(raw.Sum() - 1f) > 0.025)
                    throw new InvalidDataException("Expected class probabilities, received incompatible values.");
                scores = raw.Select(x => (double)x).ToArray();
            }
            var top = Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).Take(5).ToArray();
            var best = top[0];
            bool Match(string label)
            {
                var separator = label.IndexOf("___", StringComparison.Ordinal);
                return separator > 0 && Canonical(label[..separator]) == Canonical(crop);
            }
            bool accepted = Match(model.Labels[best]) && scores[best] >= model.MinimumScore;
            string disease = model.Labels[best].Split("___", 2)[1].Replace('_', ' ');
            var candidates = top.Select(i => new DownloadedAgricultureOnnxService.ClassCandidate
            {
                Label = model.Labels[i],
                ScorePercent = Math.Round(scores[i] * 100, 2),
                MatchesKnownCrop = Match(model.Labels[i])
            }).ToList();
            var matchingDisease = Enumerable.Range(0, scores.Length)
                .Where(i => Match(model.Labels[i]) && !model.Labels[i].EndsWith("___healthy", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(i => scores[i]).FirstOrDefault(-1);
            return new DownloadedAgricultureOnnxService.Prediction
            {
                Category = part,
                KnownCrop = crop,
                Status = accepted ? "Preliminary disease classification" : "Inconclusive - no validated disease prediction",
                PredictedLabel = accepted ? model.Labels[best] : "Not identified",
                AffectedDisease = accepted
                    ? (disease.Equals("healthy", StringComparison.OrdinalIgnoreCase)
                        ? "No disease predicted (healthy class)" : disease)
                    : "Unable to determine disease from available model",
                DiseaseAssessmentStatus = accepted ? "Preliminary model prediction" : "Inconclusive",
                DiseaseAssessmentReason = accepted
                    ? "Crop-matching top class met the configured score threshold; independent diagnosis is still required."
                    : "Highest model class failed the crop match or threshold checks; no disease was assigned.",
                PossibleDiseaseCandidate = !accepted && matchingDisease >= 0
                    ? model.Labels[matchingDisease].Split("___", 2)[1].Replace('_', ' ') : "",
                PossibleDiseaseCandidateScorePercent = !accepted && matchingDisease >= 0
                    ? Math.Round(scores[matchingDisease] * 100, 2) : null,
                CandidateLabel = model.Labels[best] + (accepted ? "" : " (not accepted)"),
                TopCandidates = candidates,
                ScoreAvailable = true,
                ModelScorePercent = Math.Round(scores[best] * 100, 2),
                Model = model.Filename,
                CropVerifiedByModel = false,
                Note = "The selected part and crop were provided by the user. Scores are uncalibrated model outputs, not diagnostic probabilities. " +
                       "The app does not independently confirm that this image actually shows the selected crop or part."
            };
        }
    }

    private void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        foreach (var part in Parts)
        {
            if (!_config.GetValue<bool>($"AgricultureDiseaseModels:{part}:Validated"))
            {
                _errors[part] = "Not enabled/validated. Install and validate weights, ordered labels and preprocessing before setting Validated=true.";
                continue;
            }
            var folder = Path.Combine(_environment.ContentRootPath, "AIModels", "Disease", part);
            try
            {
                var modelFile = Path.Combine(folder, "disease.onnx");
                var labelsFile = Path.Combine(folder, "labels.json");
                if (!File.Exists(modelFile) || !File.Exists(labelsFile))
                    throw new FileNotFoundException("Expected AIModels/Disease/" + part + "/disease.onnx and labels.json.");
                using var json = JsonDocument.Parse(File.ReadAllText(labelsFile));
                if (json.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("labels.json must be an ordered array of strings.");
                var labels = json.RootElement.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                if (labels.Length < 2 || labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != labels.Length ||
                    labels.Any(x => x.Split("___", StringSplitOptions.None).Length != 2 || string.IsNullOrWhiteSpace(x.Split("___")[0]) || string.IsNullOrWhiteSpace(x.Split("___")[1])))
                    throw new InvalidDataException("Labels must be unique Crop___Disease or Crop___healthy class names.");
                var mean = _config.GetSection($"AgricultureDiseaseModels:{part}:Mean").Get<float[]>() ?? [0.485f, 0.456f, 0.406f];
                var std = _config.GetSection($"AgricultureDiseaseModels:{part}:Std").Get<float[]>() ?? [0.229f, 0.224f, 0.225f];
                if (mean.Length != 3 || std.Length != 3 || mean.Any(x => !float.IsFinite(x)) || std.Any(x => !float.IsFinite(x) || x <= 0))
                    throw new InvalidDataException("Invalid normalization settings.");
                var session = new InferenceSession(modelFile);
                try
                {
                    if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                        throw new InvalidDataException("Expected one input and one output.");
                    var input = session.InputMetadata.Single();
                    var dims = input.Value.Dimensions;
                    if (input.Value.ElementType != typeof(float) || dims.Length != 4 ||
                        (dims[0] != 1 && dims[0] != -1) || dims[1] != 3 || dims[2] is < 32 or > 2048 || dims[2] != dims[3])
                        throw new InvalidDataException("Expected fixed float32 NCHW [1,3,H,W] input.");
                    var output = session.OutputMetadata.Values.Single();
                    if (output.ElementType != typeof(float) || output.Dimensions.Aggregate(1L, (a, b) => a * Math.Max(b, 1)) != labels.Length)
                        throw new InvalidDataException("Output class dimension does not equal the ordered labels count.");
                    _loaded[part] = new Runtime
                    {
                        Session = session,
                        InputName = input.Key,
                        Side = dims[2],
                        Labels = labels,
                        Filename = "AIModels/Disease/" + part + "/disease.onnx",
                        Logits = _config.GetValue<bool>($"AgricultureDiseaseModels:{part}:OutputIsLogits"),
                        Stretch = _config.GetValue<bool>($"AgricultureDiseaseModels:{part}:Stretch"),
                        MinimumScore = Math.Clamp(_config.GetValue<double?>($"AgricultureDiseaseModels:{part}:MinimumScore") ?? 0.70, 0.05, 0.99),
                        Mean = mean,
                        Std = std
                    };
                    _errors[part] = "";
                }
                catch { session.Dispose(); throw; }
            }
            catch (Exception ex)
            {
                _errors[part] = ex.Message;
                _logger.LogWarning(ex, "Configured agricultural disease model unavailable for {Part}", part);
            }
        }
    }

    private static string Canonical(string value)
    {
        var key = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]", "");
        return key switch
        {
            "paddy" or "paddyrice" => "rice",
            "bellpepper" or "capsicum" => "pepperbell",
            _ => key
        };
    }

    private static DownloadedAgricultureOnnxService.Prediction NoModel(string part, string crop, string message) => new()
    {
        Category = part,
        KnownCrop = crop,
        Status = "Disease model unavailable",
        AffectedDisease = "Unable to determine disease from available model",
        DiseaseAssessmentStatus = "Not assessed",
        DiseaseAssessmentReason = message,
        Note = message,
        Model = "No validated part-specific disease model"
    };

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var model in _loaded.Values) model.Dispose();
            _loaded.Clear();
        }
    }
}
