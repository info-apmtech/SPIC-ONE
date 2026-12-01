
using System.Globalization;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace SpicAPI.Services;

// Optional crop-specific LEAF-disease classifier.
// No model is enabled by default.
// Every enabled model requires verified weights, ordered labels
// and preprocessing configuration.
public sealed class CropSpecificDiseaseOnnxService : IDisposable
{
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CropSpecificDiseaseOnnxService> _logger;
    private readonly object _gate = new();

    private readonly Dictionary<string, Model> _loaded =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _issues =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _started;

    public sealed class Definition
    {
        public string Crop { get; set; } = "";
        public bool Enabled { get; set; }
        public string ModelPath { get; set; } = "";
        public string LabelsPath { get; set; } = "";
        public int ImageSize { get; set; } = 224;
        public string Resize { get; set; } = "stretch";
        public string Normalization { get; set; } = "imagenet";
        public bool OutputIsLogits { get; set; } = true;
        public double MinimumScore { get; set; } = .70;
    }

    private sealed class Model : IDisposable
    {
        public required Definition Config { get; init; }
        public required InferenceSession Session { get; init; }
        public required string InputName { get; init; }
        public required string[] Labels { get; init; }

        public void Dispose() => Session.Dispose();
    }

    public CropSpecificDiseaseOnnxService(
        IWebHostEnvironment env,
        IConfiguration configuration,
        ILogger<CropSpecificDiseaseOnnxService> logger)
    {
        _env = env;
        _configuration = configuration;
        _logger = logger;
    }

    private static string Key(string s) =>
        new string(
            s.ToLowerInvariant()
                .Where(char.IsLetterOrDigit)
                .ToArray());

    public object Status()
    {
        lock (_gate)
        {
            Start();

            var dir = Path.Combine(
                _env.ContentRootPath,
                "AIModels",
                "Downloaded",
                "crop");

            var folders = Directory.Exists(dir)
                ? Directory.GetDirectories(
                    dir, "*disease*", SearchOption.AllDirectories)
                : Array.Empty<string>();

            return new
            {
                enabledCrops = _loaded.Keys
                    .OrderBy(x => x)
                    .ToArray(),

                issues = _issues.ToDictionary(
                    x => x.Key, x => x.Value),

                diseaseFolders = folders.Select(folder => new
                {
                    folder = Path.GetRelativePath(dir, folder),

                    weightsFound = Directory.GetFiles(
                        folder, "*.onnx",
                        SearchOption.AllDirectories).Length,

                    note = "Folder presence alone does not establish disease-model availability."
                }).ToArray(),

                note = "Only enabled, explicitly configured crop-specific LEAF disease classifiers run."
            };
        }
    }

    public bool HasModel(string crop)
    {
        lock (_gate)
        {
            Start();
            return _loaded.ContainsKey(Key(crop));
        }
    }

    public DownloadedAgricultureOnnxService.Prediction? TryPredict(
        byte[] bytes,
        string crop)
    {
        lock (_gate)
        {
            Start();

            if (!_loaded.TryGetValue(Key(crop), out var m))
                return null;

            try
            {
                using var bitmap = SKBitmap.Decode(bytes)
                    ?? throw new InvalidDataException(
                        "Image could not be decoded.");

                if (bitmap.Width < 1 ||
                    bitmap.Height < 1 ||
                    (long)bitmap.Width * bitmap.Height > 20_000_000)
                {
                    throw new InvalidDataException(
                        "Invalid image dimensions.");
                }

                var input = ToTensor(bitmap, m.Config);

                using var results = m.Session.Run(
                    new[]
                    {
                        NamedOnnxValue.CreateFromTensor(
                            m.InputName, input)
                    });

                var scores = results
                    .Single()
                    .AsTensor<float>()
                    .ToArray();

                if (scores.Length != m.Labels.Length ||
                    scores.Any(x => !float.IsFinite(x)))
                {
                    throw new InvalidDataException(
                        "Model output/label count mismatch or nonfinite score.");
                }

                double[] probabilities;

                if (m.Config.OutputIsLogits)
                {
                    var max = scores.Max();

                    var exp = scores
                        .Select(s => Math.Exp(s - max))
                        .ToArray();

                    var sum = exp.Sum();

                    probabilities = exp
                        .Select(x => x / sum)
                        .ToArray();
                }
                else
                {
                    if (scores.Any(x => x < 0 || x > 1) ||
                        Math.Abs(scores.Sum() - 1f) > .03)
                    {
                        throw new InvalidDataException(
                            "Output was not a probability distribution.");
                    }

                    probabilities = scores
                        .Select(s => (double)s)
                        .ToArray();
                }

                int winner = Array.IndexOf(
                    probabilities,
                    probabilities.Max());

                string label = m.Labels[winner];
                double score = probabilities[winner];

                bool matches = LabelCropMatches(label, crop);

                bool accepted =
                    matches &&
                    score >= m.Config.MinimumScore;

                return new DownloadedAgricultureOnnxService.Prediction
                {
                    Category = "leaf",
                    CategorySource = "User selected (not image-verified)",
                    KnownCrop = crop,
                    CropVerifiedByModel = false,

                    Model = Path.GetFileName(
                        m.Config.ModelPath),

                    Status = accepted
                        ? "Preliminary crop-specific leaf classification"
                        : "Uncertain / class suppressed",

                    PredictedLabel = accepted
                        ? label
                        : "Not identified",

                    CandidateLabel = accepted
                        ? label
                        : "Suppressed - crop mismatch or low score",

                    AffectedDisease = accepted
                        ? DiseaseFromLabel(label)
                        : "Not established",

                    DiseaseAssessmentStatus = accepted && DiseaseFromLabel(label) != "Not established"
                        ? "Preliminary model prediction" : "Not assessed - disease not reliably identified",
                    DiseaseAssessmentReason = accepted ? "Crop-matched leaf model class; confirm independently."
                        : "Model score below threshold or crop mismatch.",
                    PossibleDiseaseCandidate = matches && !accepted && !label.EndsWith("___healthy", StringComparison.OrdinalIgnoreCase)
                        && DiseaseFromLabel(label) != "Not established" ? DiseaseFromLabel(label) : "",
                    PossibleDiseaseCandidateScorePercent = matches && !accepted && !label.EndsWith("___healthy", StringComparison.OrdinalIgnoreCase)
                        && DiseaseFromLabel(label) != "Not established" ? Math.Round(score * 100, 2) : null,
                    ScoreAvailable = true,

                    ModelScorePercent = Math.Round(
                        score * 100, 2),

                    Note = matches
                        ? "Preliminary leaf-model classification; not independently confirmed disease."
                        : "Model top class does not match the user-supplied crop. Suppressed."
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Crop-specific model inference failed for {Crop}",
                    crop);

                return new DownloadedAgricultureOnnxService.Prediction
                {
                    Category = "leaf",
                    KnownCrop = crop,

                    Model = Path.GetFileName(
                        m.Config.ModelPath),

                    Status = "Model inference unavailable",
                    AffectedDisease = "Not established",

                    Note = "Crop-specific inference failed. Review API logs and model configuration."
                };
            }
        }
    }

    private static bool LabelCropMatches(
        string label,
        string crop)
    {
        var index = label.IndexOf(
            "___",
            StringComparison.Ordinal);

        return index > 0 &&
            Key(label.Substring(0, index)) == Key(crop);
    }

    private static string DiseaseFromLabel(string label)
    {
        var index = label.IndexOf(
            "___",
            StringComparison.Ordinal);

        if (index < 0)
            return "Not established";

        string disease = label[(index + 3)..]
            .Replace('_', ' ')
            .Trim();

        if (disease.Equals(
            "healthy",
            StringComparison.OrdinalIgnoreCase))
        {
            return "No disease predicted (healthy class)";
        }

        return string.IsNullOrWhiteSpace(disease)
            ? "Not established"
            : disease + " (preliminary)";
    }

    private static DenseTensor<float> ToTensor(
        SKBitmap source,
        Definition spec)
    {
        int side = spec.ImageSize;

        using var resized = new SKBitmap(side, side);

        using (var canvas = new SKCanvas(resized))
        using (var paint = new SKPaint
        {
            IsAntialias = true
        })
        {
            canvas.Clear(SKColors.Black);

            float factor = spec.Resize == "center-crop"
                ? Math.Max(
                    side / (float)source.Width,
                    side / (float)source.Height)
                : 0;

            var box = spec.Resize == "center-crop"
                ? new SKRect(
                    (side - source.Width * factor) / 2,
                    (side - source.Height * factor) / 2,
                    (side + source.Width * factor) / 2,
                    (side + source.Height * factor) / 2)
                : new SKRect(0, 0, side, side);

            canvas.DrawBitmap(source, box, paint);
        }

        float[] mean = spec.Normalization == "imagenet"
            ? new[] { .485f, .456f, .406f }
            : new float[3];

        float[] std = spec.Normalization == "imagenet"
            ? new[] { .229f, .224f, .225f }
            : new[] { 1f, 1f, 1f };

        var tensor = new DenseTensor<float>(
            new[] { 1, 3, side, side });

        for (int y = 0; y < side; y++)
        {
            for (int x = 0; x < side; x++)
            {
                var pixel = resized.GetPixel(x, y);

                tensor[0, 0, y, x] =
                    (pixel.Red / 255f - mean[0]) / std[0];

                tensor[0, 1, y, x] =
                    (pixel.Green / 255f - mean[1]) / std[1];

                tensor[0, 2, y, x] =
                    (pixel.Blue / 255f - mean[2]) / std[2];
            }
        }

        return tensor;
    }

    private void Start()
    {
        if (_started)
            return;

        _started = true;

        var root = Path.GetFullPath(
            Path.Combine(
                _env.ContentRootPath,
                "AIModels",
                "Downloaded"));

        var configs = _configuration
            .GetSection("CropSpecificDiseaseModels")
            .GetChildren()
            .Select(x => x.Get<Definition>())
            .Where(x => x is not null && x.Enabled)
            .Cast<Definition>()
            .ToArray();

        foreach (var spec in configs)
        {
            string id = Key(spec.Crop);

            try
            {
                if (string.IsNullOrWhiteSpace(id) ||
                    string.IsNullOrWhiteSpace(spec.ModelPath) ||
                    string.IsNullOrWhiteSpace(spec.LabelsPath) ||
                    spec.ImageSize < 32 ||
                    spec.ImageSize > 1024 ||
                    spec.MinimumScore < 0 ||
                    spec.MinimumScore > 1 ||
                    spec.Resize is not ("stretch" or "center-crop") ||
                    spec.Normalization is not ("imagenet" or "zero-one"))
                {
                    throw new InvalidDataException(
                        "Incomplete or invalid crop model configuration.");
                }

                string modelPath = SafePath(
                    root, spec.ModelPath);

                string labelsPath = SafePath(
                    root, spec.LabelsPath);

                if (!File.Exists(modelPath) ||
                    !File.Exists(labelsPath))
                {
                    throw new FileNotFoundException(
                        "Missing actual ONNX weights or ordered labels file.");
                }

                var labels = LoadLabels(labelsPath);

                var session = new InferenceSession(modelPath);

                try
                {
                    if (session.InputMetadata.Count != 1 ||
                        session.OutputMetadata.Count != 1)
                    {
                        throw new InvalidDataException(
                            "Expected one input and one output.");
                    }

                    var input = session.InputMetadata.Single();
                    var dims = input.Value.Dimensions;

                    if (input.Value.ElementType != typeof(float) ||
                        dims.Length != 4 ||
                        dims[1] != 3 ||
                        (dims[2] > 0 &&
                         dims[2] != spec.ImageSize) ||
                        (dims[3] > 0 &&
                         dims[3] != spec.ImageSize))
                    {
                        throw new InvalidDataException(
                            "Expected float32 NCHW with configured size.");
                    }

                    var output = session.OutputMetadata
                        .Single().Value;

                    if (output.ElementType != typeof(float) ||
                        labels.Length < 2 ||
                        (output.Dimensions.Last() > 0 &&
                         output.Dimensions.Last() != labels.Length))
                    {
                        throw new InvalidDataException(
                            "Output does not match label count.");
                    }

                    if (labels.Any(label =>
                        !LabelCropMatches(label, spec.Crop)))
                    {
                        throw new InvalidDataException(
                            "Every label must be Crop___Disease or Crop___healthy for configured crop.");
                    }

                    _loaded.Add(id, new Model
                    {
                        Config = spec,
                        Session = session,
                        InputName = input.Key,
                        Labels = labels
                    });
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }
            catch (Exception ex)
            {
                _issues[id] =
                    ex.GetType().Name + ": " + ex.Message;

                _logger.LogWarning(
                    ex,
                    "Crop disease model configuration invalid: {Crop}",
                    spec.Crop);
            }
        }
    }

    private static string SafePath(
        string root,
        string relative)
    {
        if (Path.IsPathRooted(relative))
        {
            throw new InvalidDataException(
                "Model paths must be relative.");
        }

        var path = Path.GetFullPath(
            Path.Combine(root, relative));

        if (!path.StartsWith(
            root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "Model path must remain within Downloaded directory.");
        }

        return path;
    }

    private static string[] LoadLabels(string path)
    {
        if (Path.GetExtension(path).Equals(
            ".json",
            StringComparison.OrdinalIgnoreCase))
        {
            using var doc = JsonDocument.Parse(
                File.ReadAllText(path));

            var node = doc.RootElement;

            if (node.ValueKind == JsonValueKind.Object)
            {
                if (node.TryGetProperty(
                    "classes", out var classes))
                {
                    node = classes;
                }
                else if (node.TryGetProperty(
                    "labels", out var labels))
                {
                    node = labels;
                }
            }

            if (node.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException(
                    "Expected ordered JSON label array.");
            }

            return node.EnumerateArray()
                .Select(x => x.GetString() ?? "")
                .ToArray();
        }

        return File.ReadAllLines(path)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToArray();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var model in _loaded.Values)
                model.Dispose();

            _loaded.Clear();
        }
    }
}
