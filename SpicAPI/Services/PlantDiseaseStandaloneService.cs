using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace SpicAPI.Services;

// Isolated inference path: no dependency on the existing LocalAgricultureOnnxService.
// The model must be a FLOAT32 NCHW, single-input, single-output classification model.
public sealed class PlantDiseaseStandaloneService : IDisposable
{
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<PlantDiseaseStandaloneService> _logger;
    private readonly object _gate = new();
    private InferenceSession? _session;
    private string[]? _labels;
    private ModelConfig? _settings;
    private string? _modelName;
    private string? _error;

    public PlantDiseaseStandaloneService(IWebHostEnvironment environment,
        ILogger<PlantDiseaseStandaloneService> logger)
    {
        _environment = environment;
        _logger = logger;
    }

    public object GetStatus()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return new
            {
                ready = _session is not null,
                model = _modelName ?? "Not loaded",
                labelCount = _labels?.Length ?? 0,
                problem = _error ?? "None",
                note = "Model readiness only; successful classification is not guaranteed."
            };
        }
    }

    public PlantDiseasePrediction Predict(byte[] bytes)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_session is null || _labels is null || _settings is null)
                throw new PlantModelUnavailableException(_error ?? "Model unavailable");

            using var original = SKBitmap.Decode(bytes)
                ?? throw new InvalidDataException("Image could not be decoded.");
            if (original.Width < 1 || original.Height < 1 ||
                (long)original.Width * original.Height > 20_000_000)
                throw new InvalidDataException("Image dimensions are not supported.");

            int size = _settings.ImageSize;
            using var resized = new SKBitmap(size, size);
            using (var canvas = new SKCanvas(resized))
            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
            {
                canvas.Clear(SKColors.Black);
                SKRect dest;
                if (_settings.Resize.Equals("stretch", StringComparison.OrdinalIgnoreCase))
                    dest = new SKRect(0, 0, size, size);
                else
                {
                    float scale = Math.Max(size / (float)original.Width,
                        size / (float)original.Height);
                    float width = original.Width * scale;
                    float height = original.Height * scale;
                    dest = new SKRect((size - width) / 2, (size - height) / 2,
                        (size + width) / 2, (size + height) / 2);
                }
                canvas.DrawBitmap(original, dest, paint);
                canvas.Flush();
            }

            var tensor = new DenseTensor<float>(new[] { 1, 3, size, size });
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    SKColor pixel = resized.GetPixel(x, y);
                    tensor[0, 0, y, x] = (pixel.Red / 255f - _settings.Mean[0]) / _settings.Std[0];
                    tensor[0, 1, y, x] = (pixel.Green / 255f - _settings.Mean[1]) / _settings.Std[1];
                    tensor[0, 2, y, x] = (pixel.Blue / 255f - _settings.Mean[2]) / _settings.Std[2];
                }

            string input = _session.InputMetadata.Keys.Single();
            using var outputs = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(input, tensor) });
            float[] scores = outputs.Single().AsTensor<float>().ToArray();
            if (scores.Length != _labels.Length || scores.Any(x => !float.IsFinite(x)))
                throw new InvalidDataException("ONNX outputs do not match the labels file.");

            if (_settings.OutputIsLogits)
            {
                double max = scores.Max();
                double[] exp = scores.Select(x => Math.Exp(x - max)).ToArray();
                double sum = exp.Sum();
                scores = exp.Select(x => (float)(x / sum)).ToArray();
            }
            else if (scores.Any(x => x is < 0 or > 1) || Math.Abs(scores.Sum() - 1f) > 0.02f)
                throw new InvalidDataException("Model configured for probabilities but output is not probabilities.");

            int top = Array.IndexOf(scores, scores.Max());
            double confidence = scores[top] * 100d;
            bool accepted = scores[top] >= _settings.MinimumScore;
            string topLabel = _labels[top];
            return new PlantDiseasePrediction
            {
                Status = accepted ? "Preliminary classification" : "Low confidence - not identified",
                PredictedLabel = accepted ? topLabel : "Not identified",
                CandidateLabel = topLabel,
                ModelScorePercent = Math.Round(confidence, 2),
                Model = _modelName ?? "Unknown",
                Note = "A classification score is not diagnostic accuracy. Model scope is limited to its training labels. " +
                       "Do not treat predictions as a confirmed diagnosis."
            };
        }
    }

    private void EnsureLoaded()
    {
        if (_session is not null || _error is not null) return;
        var root = Path.GetFullPath(Path.Combine(_environment.ContentRootPath, "AIModels"));
        var configPath = Path.Combine(root, "plant-disease-standalone.json");
        try
        {
            if (!File.Exists(configPath))
                throw new FileNotFoundException("Missing AIModels/plant-disease-standalone.json");
            var config = JsonSerializer.Deserialize<ModelConfig>(File.ReadAllText(configPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("Empty model configuration.");
            if (config.ImageSize is < 32 or > 1024 || config.MinimumScore is < 0 or > 1 ||
                config.Mean is null || config.Mean.Length != 3 ||
                config.Std is null || config.Std.Length != 3 || config.Std.Any(x => x <= 0) ||
                config.Resize is not ("centerCrop" or "stretch"))
                throw new InvalidDataException("Invalid model preprocessing configuration.");
            static string Resolve(string root, string filename)
            {
                if (string.IsNullOrWhiteSpace(filename) || Path.IsPathRooted(filename))
                    throw new InvalidDataException("Model paths must be relative to AIModels.");
                string full = Path.GetFullPath(Path.Combine(root, filename));
                if (!full.StartsWith(root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Model path escapes AIModels.");
                return full;
            }
            string modelFile = Resolve(root, config.ModelFile);
            string labelsFile = Resolve(root, config.LabelsFile);
            if (!File.Exists(modelFile)) throw new FileNotFoundException("ONNX weights missing", modelFile);
            if (!File.Exists(labelsFile)) throw new FileNotFoundException("Labels missing", labelsFile);
            string[] labels = File.ReadAllLines(labelsFile)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            if (labels.Length < 2 || labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != labels.Length)
                throw new InvalidDataException("Labels must contain two or more unique classes.");
            var session = new InferenceSession(modelFile);
            try
            {
                if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                    throw new InvalidDataException("Only single-input/single-output classifiers are supported.");
                var input = session.InputMetadata.Values.Single();
                int[] d = input.Dimensions;
                if (input.ElementType != typeof(float) || d.Length != 4 ||
                    (d[0] != 1 && d[0] != -1) || d[1] != 3 ||
                    (d[2] != config.ImageSize && d[2] != -1) ||
                    (d[3] != config.ImageSize && d[3] != -1))
                    throw new InvalidDataException("Expected FLOAT32 NCHW input [1,3,size,size].");
                var output = session.OutputMetadata.Values.Single();
                if (output.ElementType != typeof(float))
                    throw new InvalidDataException("Expected FLOAT32 classifier output.");
            }
            catch { session.Dispose(); throw; }
            _session = session;
            _settings = config;
            _labels = labels;
            _modelName = Path.GetFileName(modelFile);
        }
        catch (Exception exception)
        {
            _error = exception.GetType().Name + ": " + exception.Message;
            _logger.LogError(exception, "Standalone plant disease model initialization failed");
        }
    }

    public void Dispose()
    {
        lock (_gate) _session?.Dispose();
    }

    private sealed class ModelConfig
    {
        public string ModelFile { get; set; } = "plant_disease.onnx";
        public string LabelsFile { get; set; } = "disease_labels.txt";
        public int ImageSize { get; set; } = 224;
        public float MinimumScore { get; set; } = 0.7f;
        public bool OutputIsLogits { get; set; } = true;
        public string Resize { get; set; } = "centerCrop";
        public float[] Mean { get; set; } = new[] { 0.485f, 0.456f, 0.406f };
        public float[] Std { get; set; } = new[] { 0.229f, 0.224f, 0.225f };
    }
}

public sealed class PlantDiseasePrediction
{
    public string Category { get; set; } = "Not identified";
    public string CategorySource { get; set; } = "Not identified";
    public bool ScoreAvailable { get; set; } = false;
    public string Status { get; set; } = "";
    public string PredictedLabel { get; set; } = "";
    public string CandidateLabel { get; set; } = "";
    public double ModelScorePercent { get; set; }
    public string Model { get; set; } = "";
    public string Note { get; set; } = "";
}

public sealed class PlantModelUnavailableException : Exception
{
    public PlantModelUnavailableException(string message) : base(message) { }
}
