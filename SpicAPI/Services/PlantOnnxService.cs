using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

// Existing leaf-only PlantVillage architecture. Do not run on arbitrary crops.
// Preprocessing, output layout and labels must match the actual exported model.
public sealed class PlantOnnxService : IPlantOnnxService, IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string[] _labels;
    private readonly int _side;
    private readonly float _minimumScore;
    private readonly bool _outputIsLogits;
    private static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] Std = [0.229f, 0.224f, 0.225f];

    public PlantOnnxService(IWebHostEnvironment env, IConfiguration configuration,
        ILogger<PlantOnnxService> logger)
    {
        var modelPath = Path.Combine(env.ContentRootPath, "AIModels", "plant_disease.onnx");
        var labelsPath = Path.Combine(env.ContentRootPath, "AIModels", "labels.txt");
        logger.LogInformation("PlantVillage ONNX content root: {ContentRoot}; model: {Model}; labels: {Labels}",
            env.ContentRootPath, modelPath, labelsPath);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("PlantVillage ONNX graph not found", modelPath);
        if (!File.Exists(labelsPath))
            throw new FileNotFoundException("PlantVillage labels not found", labelsPath);
        _labels = File.ReadAllLines(labelsPath).Select(x => x.Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        if (_labels.Length == 0) throw new InvalidDataException("PlantVillage labels.txt is empty");
        _side = configuration.GetValue<int?>("PlantOnnx:ImageSize") ?? 224;
        _minimumScore = configuration.GetValue<float?>("PlantOnnx:MinimumScore") ?? 0.70f;
        _outputIsLogits = configuration.GetValue<bool?>("PlantOnnx:OutputIsLogits") ?? true;
        if (_side is < 32 or > 1024 || _minimumScore is < 0 or > 1)
            throw new InvalidDataException("Invalid PlantOnnx:ImageSize or MinimumScore");

        var weightsPath = Path.Combine(env.ContentRootPath, "AIModels", "model.onnx.data");
        if (!File.Exists(weightsPath))
            throw new FileNotFoundException("ONNX external weights are missing", weightsPath);
        logger.LogInformation("PlantVillage model files: graph={GraphBytes} bytes; externalWeights={WeightBytes} bytes; labels={LabelCount}",
            new FileInfo(modelPath).Length, new FileInfo(weightsPath).Length, _labels.Length);

        logger.LogInformation("Loading PlantVillage ONNX: {Model}; weights: {Weights}; label count: {Count}",
            modelPath, weightsPath, _labels.Length);

        // Construct into a local variable so failures never leave a partially initialized singleton.
        InferenceSession? session = null;
        try
        {
            session = new InferenceSession(modelPath);
            if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                throw new InvalidDataException("PlantVillage requires exactly one input and output");

            var inputName = session.InputMetadata.Keys.Single();
            var input = session.InputMetadata[inputName];
            var dimensions = input.Dimensions;
            if (input.ElementType != typeof(float) || dimensions.Length != 4 ||
                (dimensions[0] != 1 && dimensions[0] != -1) || dimensions[1] != 3 ||
                (dimensions[2] != _side && dimensions[2] != -1) ||
                (dimensions[3] != _side && dimensions[3] != -1))
                throw new InvalidDataException(
                    $"Expected FLOAT32 NCHW [1,3,{_side},{_side}], received [{string.Join(",", dimensions)}]");

            var output = session.OutputMetadata.Values.Single();
            var outputDimensions = output.Dimensions;
            if (output.ElementType != typeof(float) || outputDimensions.Length == 0 ||
                (outputDimensions[^1] > 0 && outputDimensions[^1] != _labels.Length))
                throw new InvalidDataException(
                    $"Output [{string.Join(",", outputDimensions)}] is not compatible with {_labels.Length} labels");

            if (_labels.Length != 15)
                throw new InvalidDataException($"Expected 15 PlantVillage class labels, received {_labels.Length}");

            _inputName = inputName;
            _session = session;
            logger.LogInformation("PlantVillage ONNX initialized: input [{Input}], output [{Output}]",
                string.Join(",", dimensions), string.Join(",", outputDimensions));
        }
        catch (Exception ex)
        {
            session?.Dispose();
            logger.LogError(ex, "PlantVillage ONNX load failed: {Model}; verify external data and ONNX Runtime version", modelPath);
            throw;
        }
    }

    public PlantAnalysisResultDto Analyze(byte[] imageBytes)
    {
        using var original = SKBitmap.Decode(imageBytes) ?? throw new InvalidDataException("Image decoding failed");
        if (original.Width <= 0 || original.Height <= 0 ||
            (long)original.Width * original.Height > 20_000_000)
            throw new InvalidDataException("Invalid image size");
        var scale = Math.Max(_side / (float)original.Width, _side / (float)original.Height);
        var w = original.Width * scale;
        var h = original.Height * scale;
        using var resized = new SKBitmap(_side, _side);
        using (var canvas = new SKCanvas(resized))
        using (var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawBitmap(original, new SKRect((_side - w) / 2f, (_side - h) / 2f,
                (_side + w) / 2f, (_side + h) / 2f), paint);
            canvas.Flush();
        }
        var tensor = new DenseTensor<float>([1, 3, _side, _side]);
        for (var y = 0; y < _side; y++)
            for (var x = 0; x < _side; x++)
            {
                var p = resized.GetPixel(x, y);
                tensor[0, 0, y, x] = (p.Red / 255f - Mean[0]) / Std[0];
                tensor[0, 1, y, x] = (p.Green / 255f - Mean[1]) / Std[1];
                tensor[0, 2, y, x] = (p.Blue / 255f - Mean[2]) / Std[2];
            }
        using var output = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
        var scores = output.Single().AsTensor<float>().ToArray();
        if (scores.Length == 0 || scores.Length != _labels.Length || scores.Any(x => !float.IsFinite(x)))
            throw new InvalidDataException($"PlantVillage output length {scores.Length} differs from labels {_labels.Length} or contains invalid values");
        int index;
        float best;
        if (_outputIsLogits)
        {
            var max = scores.Max();
            var exp = scores.Select(s => Math.Exp(s - max)).ToArray();
            var sum = exp.Sum();
            index = Array.IndexOf(exp, exp.Max());
            best = (float)(exp[index] / sum);
        }
        else
        {
            if (scores.Any(s => s < 0 || s > 1) || Math.Abs(scores.Sum() - 1f) > .02f)
                throw new InvalidDataException("OutputIsLogits=false but model values are not probabilities");
            index = Array.IndexOf(scores, scores.Max());
            best = scores[index];
        }
        var (plant, disease) = ParsePlantDiseaseLabel(_labels[index]);
        var validLabel = plant != "Unknown" && disease != "Unknown";
        var lowConfidence = best < _minimumScore;
        var uncertain = lowConfidence || !validLabel;
        var healthy = disease.Equals("Healthy", StringComparison.OrdinalIgnoreCase);
        // Only label-derived candidates are shown; never pretend to have visually verified symptoms.
        var advice = validLabel
            ? PlantDiseaseRecommendations.Get(disease)
            : PlantDiseaseRecommendations.GetUnknown();
        return new PlantAnalysisResultDto
        {
            PlantName = validLabel ? plant : "Unknown",
            PlantPart = "Leaf (supported model scope)",
            DiseaseName = !validLabel ? "Not established"
                : healthy ? "Healthy (model candidate - unconfirmed)"
                : disease + " (model candidate - unconfirmed)",
            HealthStatus = uncertain ? "Uncertain" : healthy ? "Healthy (predicted)" : "Suspected disease",
            ModelScorePercent = best * 100f,
            ModelScoreAvailable = true,
            DiseaseAssessmentAvailable = !uncertain,
            AssessmentStatus = uncertain ? "Uncertain" : "Preliminary classification",
            AnalysisSource = "PlantVillage ONNX (leaf-only)",
            RequiresReview = true,
            VisibleSymptoms = advice.Symptoms,
            PossibleCauses = advice.Causes,
            Recommendations = advice.Recommendations,
            Prevention = advice.Prevention,
            Message = uncertain
                ? "Low-confidence model candidate (not a diagnosis). Listed symptoms are typical reference signs, not findings verified from this image. Confirm with an agricultural expert before treatment."
                : "Preliminary classification. Listed symptoms are typical reference signs, not findings verified from this image. Confirm before treatment."
        };
    }

    private static (string Plant, string Disease) ParsePlantDiseaseLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return ("Unknown", "Unknown");
        string plant, disease;
        if (label.StartsWith("Pepper__bell___", StringComparison.OrdinalIgnoreCase))
        {
            plant = "Bell Pepper";
            disease = label["Pepper__bell___".Length..];
        }
        else if (label.Contains("___", StringComparison.Ordinal))
        {
            var parts = label.Split(["___"], 2, StringSplitOptions.None);
            plant = parts[0].Replace('_', ' ').Trim();
            disease = parts[1];
        }
        else if (label.StartsWith("Tomato_", StringComparison.OrdinalIgnoreCase))
        {
            plant = "Tomato";
            disease = label["Tomato_".Length..];
        }
        else return ("Unknown", "Unknown");
        disease = disease.Trim('_').Replace('_', ' ').Trim();
        if (string.IsNullOrWhiteSpace(plant) || string.IsNullOrWhiteSpace(disease))
            return ("Unknown", "Unknown");
        if (disease.Equals("healthy", StringComparison.OrdinalIgnoreCase)) disease = "Healthy";
        return (plant, disease);
    }
    public void Dispose() => _session.Dispose();
}
