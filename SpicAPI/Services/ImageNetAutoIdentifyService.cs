
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

/// <summary>
/// LIMITED optional ImageNet-1K fallback, not a universal agricultural detector.
/// Its approved names are whole-object candidate labels (some fruits/vegetables).
/// Never present ImageNet as a leaf, disease, pathology or plant-part classifier.
/// </summary>
public sealed class ImageNetAutoIdentifyService : IDisposable
{
    private readonly ILogger<ImageNetAutoIdentifyService> _logger;
    private readonly InferenceSession? _session;
    private readonly string? _inputName;
    private readonly string[] _labels = [];

    private const int Side = 224;

    private static readonly float[] Mean =
        [0.485f, 0.456f, 0.406f];

    private static readonly float[] Std =
        [0.229f, 0.224f, 0.225f];

    // Approved ImageNet object labels.
    // These are not disease classifications.
    private static readonly Dictionary<string, (string Crop, string Category)>
        Approved = new(StringComparer.OrdinalIgnoreCase)
        {
            ["banana"] = ("Banana", "Fruit"),
            ["pineapple"] = ("Pineapple", "Fruit"),
            ["orange"] = ("Orange", "Fruit"),
            ["lemon"] = ("Lemon", "Fruit"),
            ["pomegranate"] = ("Pomegranate", "Fruit"),
            ["fig"] = ("Fig", "Fruit"),
            ["jackfruit"] = ("Jackfruit", "Fruit"),
            ["custard apple"] = ("Custard Apple", "Fruit"),
            ["strawberry"] = ("Strawberry", "Fruit"),
            ["granny smith"] = ("Apple", "Fruit"),
            ["bell pepper"] = ("Bell Pepper", "Fruit"),
            ["cucumber"] = ("Cucumber", "Fruit"),
            ["zucchini"] = ("Zucchini", "Fruit"),
            ["acorn squash"] = ("Squash", "Fruit"),
            ["butternut squash"] = ("Squash", "Fruit"),
            ["spaghetti squash"] = ("Squash", "Fruit"),
            ["artichoke"] = ("Artichoke", "Crop"),
            ["broccoli"] = ("Broccoli", "Crop"),
            ["cauliflower"] = ("Cauliflower", "Crop"),
            ["corn"] = ("Corn", "Crop"),
            ["ear"] = ("Corn", "Crop")
        };

    // FIX: Use the generic ILogger<T> supported by ASP.NET Core DI.
    public ImageNetAutoIdentifyService(
        IWebHostEnvironment env,
        ILogger<ImageNetAutoIdentifyService> logger)
    {
        _logger = logger;

        var directory = Path.Combine(
            env.ContentRootPath,
            "AIModels",
            "ImageNet");

        var modelFile = Path.Combine(
            directory,
            "mobilenetv2-12.onnx");

        var labelFile = Path.Combine(
            directory,
            "imagenet-classes.json");

        if (!File.Exists(modelFile) || !File.Exists(labelFile))
        {
            logger.LogInformation(
                "Optional ImageNet weights are absent at {Path}; " +
                "automatic general-object recognition is unavailable. " +
                "No runtime download is attempted.",
                directory);

            return;
        }

        try
        {
            using var document = JsonDocument.Parse(
                File.ReadAllText(labelFile));

            if (document.RootElement.ValueKind ==
                JsonValueKind.Array)
            {
                _labels = document.RootElement
                    .EnumerateArray()
                    .Select(x => x.GetString() ?? "")
                    .ToArray();
            }
            else if (document.RootElement.ValueKind ==
                     JsonValueKind.Object)
            {
                var entries = document.RootElement
                    .EnumerateObject()
                    .Select(x => (
                        Index: int.Parse(x.Name),
                        Label: x.Value.GetString() ?? ""))
                    .OrderBy(x => x.Index)
                    .ToArray();

                if (entries.Length != 1000 ||
                    entries.Where((x, i) => x.Index != i).Any())
                {
                    throw new InvalidDataException(
                        "ImageNet label indices must be 0..999");
                }

                _labels = entries
                    .Select(x => x.Label)
                    .ToArray();
            }

            if (_labels.Length != 1000)
            {
                throw new InvalidDataException(
                    $"ImageNet needs 1000 labels; found {_labels.Length}");
            }

            var session = new InferenceSession(modelFile);

            try
            {
                if (session.InputMetadata.Count != 1 ||
                    session.OutputMetadata.Count != 1)
                {
                    throw new InvalidDataException(
                        "Expected one ImageNet input and output");
                }

                var name = session.InputMetadata.Keys.Single();

                var input = session.InputMetadata[name];

                var d = input.Dimensions;

                if (input.ElementType != typeof(float) ||
                    d.Length != 4 ||
                    (d[0] != 1 && d[0] != -1) ||
                    d[1] != 3 ||
                    d[2] != Side ||
                    d[3] != Side)
                {
                    throw new InvalidDataException(
                        "Unexpected ImageNet input shape");
                }

                var output = session.OutputMetadata.Values.Single();

                var outDims = output.Dimensions;

                if (output.ElementType != typeof(float) ||
                    outDims.Length == 0 ||
                    outDims[^1] != 1000)
                {
                    throw new InvalidDataException(
                        "ImageNet output must contain 1000 scores");
                }

                _inputName = name;
                _session = session;

                logger.LogInformation(
                    "ImageNet MobileNetV2 loaded successfully: " +
                    "1000 classes (limited produce recognition)");
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "ImageNet fallback failed to initialize; " +
                "falling back to unsupported result");
        }
    }

    public PlantAnalysisResultDto? TryIdentify(byte[] imageBytes)
    {
        if (_session is null || _inputName is null)
            return null;

        try
        {
            using var original = SKBitmap.Decode(imageBytes);

            if (original is null ||
                original.Width < 1 ||
                original.Height < 1 ||
                (long)original.Width * original.Height > 20_000_000)
            {
                return null;
            }

            // Resize shortest side to 256,
            // then center-crop to 224.
            var resizeScale =
                256f / Math.Min(original.Width, original.Height);

            var width = Math.Max(
                256,
                (int)Math.Round(original.Width * resizeScale));

            var height = Math.Max(
                256,
                (int)Math.Round(original.Height * resizeScale));

            using var resized = new SKBitmap(width, height);

            using (var canvas = new SKCanvas(resized))
            using (var paint = new SKPaint
            {
                IsAntialias = true,
                FilterQuality = SKFilterQuality.High
            })
            {
                canvas.Clear(SKColors.Black);

                canvas.DrawBitmap(
                    original,
                    new SKRect(0, 0, width, height),
                    paint);

                canvas.Flush();
            }

            var ox = (width - Side) / 2;
            var oy = (height - Side) / 2;

            var tensor = new DenseTensor<float>(
                [1, 3, Side, Side]);

            for (var y = 0; y < Side; y++)
            {
                for (var x = 0; x < Side; x++)
                {
                    var pixel = resized.GetPixel(
                        x + ox,
                        y + oy);

                    tensor[0, 0, y, x] =
                        (pixel.Red / 255f - Mean[0]) / Std[0];

                    tensor[0, 1, y, x] =
                        (pixel.Green / 255f - Mean[1]) / Std[1];

                    tensor[0, 2, y, x] =
                        (pixel.Blue / 255f - Mean[2]) / Std[2];
                }
            }

            using var result = _session.Run(
            [
                NamedOnnxValue.CreateFromTensor(
                    _inputName,
                    tensor)
            ]);

            var logits = result
                .Single()
                .AsTensor<float>()
                .ToArray();

            if (logits.Length != 1000 ||
                logits.Any(x => !float.IsFinite(x)))
            {
                return null;
            }

            var max = logits.Max();

            var sum = logits.Sum(
                x => Math.Exp(x - max));

            var best = Array.IndexOf(logits, max);

            var probability = (float)(
                Math.Exp(logits[best] - max) / sum);

            var label = _labels[best].Trim();
            if (string.IsNullOrWhiteSpace(label))
                return null;

            // Keep the curated produce mapping when the classifier selects one
            // of those labels. For all other ImageNet classes, return a *general*
            // object candidate rather than incorrectly reporting that inference
            // is unavailable. ImageNet is closed-set: it always scores a class
            // even if the real object lies outside its 1000 training labels.
            var matched = label
                .Split(',')
                .Select(s => s.Trim())
                .FirstOrDefault(s => Approved.ContainsKey(s));

            var isProduce = matched is not null;
            var recognized = isProduce ? Approved[matched!] : default;
            var candidate = isProduce ? recognized.Crop : label.Split(',')[0].Trim();
            var category = isProduce ? recognized.Category : "General object";

            // A score above 45% is NOT enough to label an agricultural crop.
            // Tomatoes do not have a dedicated class in ImageNet-1K; its
            // "bell pepper" prediction can therefore be a false positive.
            // This conservative gate does not turn ImageNet into a reliable
            // crop classifier. A separate crop model is still required.
            const float minProduceScore = 0.85f;
            const float minMargin = 0.20f;
            var second = logits
                .Select((value, index) => (value, index))
                .Where(item => item.index != best)
                .Max(item => item.value);
            var runnerUp = (float)(Math.Exp(second - max) / sum);
            var strongProduceCandidate = isProduce &&
                probability >= minProduceScore &&
                probability - runnerUp >= minMargin;

            return new PlantAnalysisResultDto
            {
                ImageCategory = strongProduceCandidate ? category : "Not reliably identified",
                PlantPart = strongProduceCandidate
                    ? category + " (ImageNet candidate; verify manually)"
                    : "Not identified",
                PlantName = strongProduceCandidate
                    ? candidate + " (unverified ImageNet candidate)"
                    : "Not identified",
                // ImageNet can never trigger specialist disease recognition.
                PlantIdentificationAvailable = false,
                AssessmentStatus = strongProduceCandidate
                    ? "Unverified general-object candidate"
                    : "Image processed; identification uncertain",
                HealthStatus = "Not assessed",
                DiseaseName = "Not assessed",
                DiseaseAssessmentAvailable = false,
                ModelScoreAvailable = true,
                ModelScorePercent = probability * 100,
                AnalysisSource = "MobileNetV2 ImageNet-1K (limited general-object classifier)",
                RequiresReview = true,
                Message = "ImageNet's top class was '" + candidate + "' (" +
                    (probability * 100).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                    "%). This class is not independently verified. " +
                    "ImageNet-1K lacks dedicated classes for many agricultural crops " +
                    "and may confuse visually similar produce. Confirm the subject " +
                    "independently or install a compatible identification model. " +
                    "No image-specific health or disease diagnosis was performed.",
                Recommendations =
                [
                    "Confirm crop identity before using crop-specific disease models.",
                    "For disease concerns, photograph both the affected tissue and whole plant.",
                    "Do not apply chemicals based on this general-object classification."
                ]
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "ImageNet fallback inference failed");

            return null;
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
    }
}
