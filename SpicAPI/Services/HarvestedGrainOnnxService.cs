using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace SpicAPI.Services;

/// <summary>
/// Optional harvested grain/seed disease classifier. Requires a separately trained,
/// validated single-input NCHW float32 ONNX classification model and ordered labels.
/// Nothing is diagnosed without verified model configuration.
/// </summary>
public sealed class HarvestedGrainOnnxService : IDisposable
{
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _config;
    private readonly ILogger<HarvestedGrainOnnxService> _logger;
    private readonly object _gate = new();
    private InferenceSession? _session;
    private string[] _labels = [];
    private string? _inputName;
    private int _size;
    private bool _loaded;
    private string _problem = "Not initialized";

    public HarvestedGrainOnnxService(IWebHostEnvironment env, IConfiguration config,
        ILogger<HarvestedGrainOnnxService> logger)
    {
        _env = env; _config = config; _logger = logger;
    }

    public object Status()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return new
            {
                loaded = _session is not null,
                problem = _problem,
                model = "AIModels/Harvested/harvested_disease.onnx",
                labels = _labels.Length,
                inputSize = _size,
                validated = _config.GetValue<bool>("HarvestedGrain:Validated")
            };
        }
    }

    public DownloadedAgricultureOnnxService.Prediction Analyze(byte[] data, string crop)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_session is null)
                return Unavailable(crop, _problem);
            if (string.IsNullOrWhiteSpace(crop))
                return Unavailable(crop, "Enter the known harvested crop (for example Rice or Wheat). The classifier does not verify crop identity.");

            using var image = SKBitmap.Decode(data);
            if (image is null || image.Width < 1 || image.Height < 1 ||
                (long)image.Width * image.Height > 20_000_000)
                throw new InvalidDataException("Invalid harvested-grain image.");
            using var resized = image.Resize(new SKImageInfo(_size, _size), SKFilterQuality.High)
                ?? throw new InvalidDataException("Could not resize grain image.");
            var input = new DenseTensor<float>([1, 3, _size, _size]);
            var mean = _config.GetSection("HarvestedGrain:Mean").Get<float[]>() ?? [0.485f, 0.456f, 0.406f];
            var std = _config.GetSection("HarvestedGrain:Std").Get<float[]>() ?? [0.229f, 0.224f, 0.225f];
            if (mean.Length != 3 || std.Length != 3 || std.Any(x => x <= 0 || !float.IsFinite(x)) ||
                mean.Any(x => !float.IsFinite(x)))
                throw new InvalidDataException("HarvestedGrain normalization configuration is invalid.");
            for (int y = 0; y < _size; y++)
                for (int x = 0; x < _size; x++)
                {
                    var p = resized.GetPixel(x, y);
                    input[0, 0, y, x] = (p.Red / 255f - mean[0]) / std[0];
                    input[0, 1, y, x] = (p.Green / 255f - mean[1]) / std[1];
                    input[0, 2, y, x] = (p.Blue / 255f - mean[2]) / std[2];
                }
            using var result = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName!, input)]);
            var values = result.Single().AsTensor<float>().ToArray();
            if (values.Length != _labels.Length || values.Any(x => !float.IsFinite(x)))
                throw new InvalidDataException("Harvested model output does not match labels.");

            // Model must be documented to output logits; normalization is configured explicitly.
            var logits = _config.GetValue<bool>("HarvestedGrain:OutputIsLogits");
            double[] scores;
            if (logits)
            {
                double max = values.Max();
                var exps = values.Select(x => Math.Exp(x - max)).ToArray();
                double sum = exps.Sum();
                scores = exps.Select(x => x / sum).ToArray();
            }
            else
            {
                if (values.Any(x => x < 0 || x > 1) || Math.Abs(values.Sum() - 1f) > .025f)
                    throw new InvalidDataException("Expected normalized model probabilities.");
                scores = values.Select(x => (double)x).ToArray();
            }
            var top = Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).Take(5).ToArray();
            int best = top[0];
            string prefix = Canonical(crop) + "___";
            bool match = Canonical(_labels[best]).StartsWith(prefix, StringComparison.Ordinal);
            double threshold = Math.Clamp(_config.GetValue<double?>("HarvestedGrain:MinimumScore") ?? 0.70, 0.05, 0.99);
            bool accepted = match && scores[best] >= threshold;
            string disease = _labels[best].Contains("___", StringComparison.Ordinal)
                ? _labels[best].Split("___", 2)[1].Replace('_', ' ') : "";
            bool healthy = disease.Equals("healthy", StringComparison.OrdinalIgnoreCase);
            var candidates = top.Select(i => new DownloadedAgricultureOnnxService.ClassCandidate
            {
                Label = _labels[i],
                ScorePercent = Math.Round(scores[i] * 100, 2),
                MatchesKnownCrop = Canonical(_labels[i]).StartsWith(prefix, StringComparison.Ordinal)
            }).ToList();
            return new DownloadedAgricultureOnnxService.Prediction
            {
                Category = "harvested",
                KnownCrop = crop,
                Status = accepted ? "Preliminary harvested-grain classification" : "Inconclusive - grain disease not identified",
                PredictedLabel = accepted ? _labels[best] : "Not identified",
                AffectedDisease = accepted ? (healthy ? "No disease predicted (healthy class)" : disease)
                    : "Unable to determine disease from available model",
                DiseaseAssessmentStatus = accepted ? "Preliminary model prediction" : "Inconclusive",
                DiseaseAssessmentReason = accepted
                    ? "Crop label matched and score passed the configured threshold. Requires independent field/lab validation."
                    : "Top grain class did not match the supplied crop or passed score threshold; no diagnosis assigned.",
                CandidateLabel = _labels[best] + (accepted ? "" : " (not accepted)"),
                ScoreAvailable = true,
                ModelScorePercent = Math.Round(scores[best] * 100, 2),
                Model = "harvested_disease.onnx",
                TopCandidates = candidates,
                Note = "Harvested-grain image classifier; softmax/model scores are not calibrated disease probabilities. " +
                    "Crop name is supplied by the user and not verified by this classifier."
            };
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        if (!_config.GetValue<bool>("HarvestedGrain:Validated"))
        {
            _problem = "HarvestedGrain:Validated is false. A trained model, ordered labels and its exact preprocessing must be verified first.";
            return;
        }
        var folder = Path.Combine(_env.ContentRootPath, "AIModels", "Harvested");
        var modelFile = Path.Combine(folder, "harvested_disease.onnx");
        var labelFile = Path.Combine(folder, "labels.json");
        try
        {
            if (!File.Exists(modelFile) || !File.Exists(labelFile))
                throw new FileNotFoundException("Missing harvested_disease.onnx and/or labels.json in AIModels/Harvested.");
            using var json = JsonDocument.Parse(File.ReadAllText(labelFile));
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("labels.json must be an ordered JSON string array.");
            _labels = json.RootElement.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            if (_labels.Length < 2 || _labels.Any(x => !x.Contains("___", StringComparison.Ordinal)))
                throw new InvalidDataException("Labels must have the form Crop___Disease or Crop___healthy.");
            var session = new InferenceSession(modelFile);
            try
            {
                if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                    throw new InvalidDataException("Expected one model input and one output.");
                var entry = session.InputMetadata.Single();
                var dims = entry.Value.Dimensions;
                if (entry.Value.ElementType != typeof(float) || dims.Length != 4 || dims[1] != 3 ||
                    dims[2] < 32 || dims[2] > 2048 || dims[2] != dims[3] ||
                    (dims[0] != 1 && dims[0] != -1))
                    throw new InvalidDataException("Expected fixed-size float32 NCHW [1,3,H,W] input.");
                var output = session.OutputMetadata.Values.Single();
                if (output.ElementType != typeof(float) || output.Dimensions.Last() != _labels.Length)
                    throw new InvalidDataException("Output class count does not match labels.json.");
                _session = session;
                _inputName = entry.Key;
                _size = dims[2];
                _problem = "";
            }
            catch { session.Dispose(); throw; }
        }
        catch (Exception ex)
        {
            _problem = ex.Message;
            _logger.LogWarning(ex, "Harvested grain ONNX classifier not available");
        }
    }

    private static string Canonical(string value) => value.Trim().ToLowerInvariant()
        .Replace("paddy", "rice").Replace(" ", "").Replace("-", "");

    private static DownloadedAgricultureOnnxService.Prediction Unavailable(string crop, string reason) => new()
    {
        Category = "harvested",
        KnownCrop = crop,
        Status = "Harvested-grain disease model unavailable",
        AffectedDisease = "Unable to determine disease from available model",
        DiseaseAssessmentStatus = "Not assessed",
        DiseaseAssessmentReason = reason,
        Model = "No validated harvested-grain model",
        Note = reason
    };

    public void Dispose() { lock (_gate) { _session?.Dispose(); _session = null; } }
}
