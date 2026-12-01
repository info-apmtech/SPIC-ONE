using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

/// <summary>
/// Direct ONNX detector with explicit output parsing: processed XYXY6, YOLOv8/11/26
/// objectness-free raw head, or YOLOv5 objectness raw head. Model preprocessing,
/// tensors and classes MUST be validated against the installed model.
/// </summary>
public sealed class OfflineOnnxBoxDetector : IDisposable
{
    private readonly ILogger<OfflineOnnxBoxDetector> _logger;
    private readonly Dictionary<string, Detector> _detectors = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyCollection<string> AvailableModes => _detectors.Keys.ToArray();

    public OfflineOnnxBoxDetector(IWebHostEnvironment env, ILogger<OfflineOnnxBoxDetector> logger)
    {
        _logger = logger;
        var folder = Path.Combine(env.ContentRootPath, "AIModels", "Offline");
        if (!Directory.Exists(folder)) return;
        foreach (var configFile in Directory.GetFiles(folder, "*.detector.json"))
        {
            try
            {
                var spec = JsonSerializer.Deserialize<DetectorSpec>(File.ReadAllText(configFile),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (spec?.Enabled != true) continue;
                if (spec.Mode is not ("fruit" or "seed" or "leaf"))
                    throw new InvalidDataException("Detector mode must be leaf, fruit or seed");
                if (spec.ImageSize is < 128 or > 1280 || spec.MinScore is < 0 or > 1 ||
                    spec.NmsIou is <= 0 or > 1 || spec.MaxDetections is < 1 or > 5000)
                    throw new InvalidDataException("Invalid image size or minimum score");
                var modelPath = SafePath(folder, spec.ModelFile);
                var labelsPath = SafePath(folder, spec.LabelsFile);
                if (!File.Exists(modelPath) || !File.Exists(labelsPath))
                    throw new FileNotFoundException("Detector ONNX weights or labels missing");
                var detector = new Detector(modelPath, File.ReadAllLines(labelsPath), spec);
                if (_detectors.TryGetValue(spec.Mode, out var old)) old.Dispose();
                _detectors[spec.Mode] = detector;
                _logger.LogInformation("Loaded {Mode} detector from {Model}", spec.Mode, Path.GetFileName(modelPath));
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed loading detector {File}", configFile); }
        }
    }

    private static string SafePath(string dir, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            throw new InvalidDataException("File path must be relative");
        var full = Path.GetFullPath(Path.Combine(dir, path));
        var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Path escapes Offline model directory");
        return full;
    }

    public bool TryDetect(string mode, byte[] image, out List<AnalysisDetection> predictions)
    {
        predictions = new();
        if (!_detectors.TryGetValue(mode, out var detector)) return false;
        try { predictions = detector.Detect(image); return true; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Offline {Mode} detector prediction failed", mode);
            return false;
        }
    }

    public void Dispose() { foreach (var d in _detectors.Values) d.Dispose(); }

    private sealed class DetectorSpec
    {
        public bool Enabled { get; set; }
        public string Mode { get; set; } = "";
        public string ModelFile { get; set; } = "";
        public string LabelsFile { get; set; } = "";
        public int ImageSize { get; set; } = 640;
        public float MinScore { get; set; } = 0.55f;
        // Required: XYXY6, YoloNoObjectness or YoloWithObjectness.
        public string OutputFormat { get; set; } = "XYXY6";
        // For raw YOLO: false means [1,4+C,N] (or [1,5+C,N]); true means [1,N,4+C].
        public bool PredictionsLast { get; set; }
        // Model-specific preprocessing. Do not guess; validate against training/export.
        public bool Letterbox { get; set; } = true;
        public int MaxDetections { get; set; } = 500;
        public float NmsIou { get; set; } = .50f;
    }

    private sealed class Detector : IDisposable
    {
        private readonly InferenceSession _session;
        private readonly string _input;
        private readonly string[] _labels;
        private readonly DetectorSpec _spec;
        public Detector(string path, string[] labels, DetectorSpec spec)
        {
            _spec = spec;
            _labels = labels.Select(s => s.Trim()).Where(s => s.Length != 0).ToArray();
            if (_labels.Length == 0) throw new InvalidDataException("Detector requires labels");
            _session = new InferenceSession(path);
            try
            {
                if (_session.InputMetadata.Count != 1 || _session.OutputMetadata.Count != 1)
                    throw new InvalidDataException("Only one-input one-output detectors are supported");
                _input = _session.InputMetadata.Keys.Single();
                var input = _session.InputMetadata[_input];
                var d = input.Dimensions;
                if (input.ElementType != typeof(float) || d.Length != 4 ||
                    (d[0] != 1 && d[0] != -1) || d[1] != 3 ||
                    (d[2] != spec.ImageSize && d[2] != -1) ||
                    (d[3] != spec.ImageSize && d[3] != -1))
                    throw new InvalidDataException("Expected float32 NCHW [1,3,S,S]");
                var output = _session.OutputMetadata.Values.Single();
                if (output.ElementType != typeof(float))
                    throw new InvalidDataException("Detector output must be float32");
                var od = output.Dimensions;
                var format = spec.OutputFormat;
                if (format == "XYXY6")
                {
                    if (od.Length is < 2 or > 3 || od[^1] != 6)
                        throw new InvalidDataException("XYXY6 requires output [N,6] or [1,N,6]");
                }
                else if (format is "YoloNoObjectness" or "YoloWithObjectness")
                {
                    int features = _labels.Length + (format == "YoloNoObjectness" ? 4 : 5);
                    if (od.Length != 3 || (od[0] != 1 && od[0] != -1) ||
                        (spec.PredictionsLast ? od[2] : od[1]) != features)
                        throw new InvalidDataException($"{format} expects [1,{features},N] or [1,N,{features}] matching PredictionsLast; actual [{string.Join(",", od)}]");
                }
                else throw new InvalidDataException("Unsupported OutputFormat: " + format);
            }
            catch { _session.Dispose(); throw; }
        }

        public List<AnalysisDetection> Detect(byte[] bytes)
        {
            using var original = SKBitmap.Decode(bytes) ?? throw new InvalidDataException("Image cannot be decoded");
            if ((long)original.Width * original.Height > 20_000_000) throw new InvalidDataException("Image too large");
            int s = _spec.ImageSize;
            // YOLO models commonly use letterboxing. Match model export preprocessing.
            double scale = _spec.Letterbox ? Math.Min((double)s / original.Width, (double)s / original.Height) : 0;
            int contentW = _spec.Letterbox ? Math.Max(1, (int)Math.Round(original.Width * scale)) : s;
            int contentH = _spec.Letterbox ? Math.Max(1, (int)Math.Round(original.Height * scale)) : s;
            int padX = (s - contentW) / 2;
            int padY = (s - contentH) / 2;
            using var bitmap = new SKBitmap(s, s);
            using (var c = new SKCanvas(bitmap))
            using (var p = new SKPaint { FilterQuality = SKFilterQuality.High })
            {
                c.Clear(new SKColor(114, 114, 114));
                c.DrawBitmap(original, new SKRect(padX, padY, padX + contentW, padY + contentH), p);
                c.Flush();
            }
            var tensor = new DenseTensor<float>(new[] { 1, 3, s, s });
            for (var y = 0; y < s; y++) for (var x = 0; x < s; x++)
            {
                var pix = bitmap.GetPixel(x, y);
                tensor[0, 0, y, x] = pix.Red / 255f;
                tensor[0, 1, y, x] = pix.Green / 255f;
                tensor[0, 2, y, x] = pix.Blue / 255f;
            }
            using var output = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_input, tensor) });
            var predictions = output.Single().AsTensor<float>();
            var odims = predictions.Dimensions.ToArray();
            var arr = predictions.ToArray();
            var candidates = new List<AnalysisDetection>();
            void Add(float x1, float y1, float x2, float y2, float score, int cls)
            {
                if (!float.IsFinite(score) || score < _spec.MinScore || score > 1 ||
                    cls < 0 || cls >= _labels.Length ||
                    !float.IsFinite(x1) || !float.IsFinite(y1) ||
                    !float.IsFinite(x2) || !float.IsFinite(y2) ||
                    x2 <= x1 || y2 <= y1) return;
                // The detector emits coordinates in model-input pixels.
                if (x1 < -1 || y1 < -1 || x2 > s + 1 || y2 > s + 1) return;
                double factorX = _spec.Letterbox ? 1 / scale : (double)original.Width / s;
                double factorY = _spec.Letterbox ? 1 / scale : (double)original.Height / s;
                int a = Math.Clamp((int)Math.Round((x1 - padX) * factorX), 0, original.Width);
                int b = Math.Clamp((int)Math.Round((y1 - padY) * factorY), 0, original.Height);
                int c = Math.Clamp((int)Math.Round((x2 - padX) * factorX), 0, original.Width);
                int d = Math.Clamp((int)Math.Round((y2 - padY) * factorY), 0, original.Height);
                if (c <= a || d <= b) return;
                candidates.Add(new AnalysisDetection
                {
                    Label = _labels[cls],
                    ConfidencePercent = Math.Round(score * 100, 1),
                    BoundingBox = new[] { a, b, c, d },
                    Source = "Configured offline ONNX detector (uncalibrated model score)"
                });
            }
            if (_spec.OutputFormat == "XYXY6")
            {
                if (arr.Length % 6 != 0) throw new InvalidDataException("Invalid XYXY6 tensor");
                for (int i = 0; i < arr.Length; i += 6)
                {
                    float id = arr[i + 5];
                    int cls = (int)Math.Round(id);
                    if (!float.IsFinite(id) || Math.Abs(id - cls) > .01) continue;
                    Add(arr[i], arr[i + 1], arr[i + 2], arr[i + 3], arr[i + 4], cls);
                }
            }
            else
            {
                int feat = _labels.Length + (_spec.OutputFormat == "YoloWithObjectness" ? 5 : 4);
                int count = _spec.PredictionsLast ? odims[1] : odims[2];
                // Guard against corrupt/oversized detection heads.
                if (count < 1 || count > 100_000 || (long)feat * count != arr.Length)
                    throw new InvalidDataException("Unexpected raw YOLO tensor dimensions");
                float Get(int n, int feature) => _spec.PredictionsLast
                    ? arr[n * feat + feature] : arr[feature * count + n];
                for (int n = 0; n < count; n++)
                {
                    float cx = Get(n, 0), cy = Get(n, 1), w = Get(n, 2), h = Get(n, 3);
                    if (!float.IsFinite(w) || !float.IsFinite(h) || w <= 0 || h <= 0) continue;
                    float obj = _spec.OutputFormat == "YoloWithObjectness" ? Get(n, 4) : 1f;
                    int offset = _spec.OutputFormat == "YoloWithObjectness" ? 5 : 4;
                    int best = -1; float bestScore = 0f;
                    for (int cls = 0; cls < _labels.Length; cls++)
                    {
                        float prob = Get(n, offset + cls);
                        float conf = prob * obj;
                        if (float.IsFinite(conf) && conf > bestScore) { best = cls; bestScore = conf; }
                    }
                    if (best >= 0)
                        Add(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2, bestScore, best);
                }
            }
            // Suppress overlapping boxes of the same class. Some exports already include NMS.
            var accepted = new List<AnalysisDetection>();
            foreach (var c in candidates.OrderByDescending(x => x.ConfidencePercent))
            {
                if (accepted.Count >= Math.Clamp(_spec.MaxDetections, 1, 5000)) break;
                if (accepted.Any(x => x.Label == c.Label && IoU(x.BoundingBox!, c.BoundingBox!) > _spec.NmsIou)) continue;
                accepted.Add(c);
            }
            return accepted;
        }

        private static double IoU(int[] a, int[] b)
        {
            double area = Math.Max(0, Math.Min(a[2], b[2]) - Math.Max(a[0], b[0])) *
                          Math.Max(0, Math.Min(a[3], b[3]) - Math.Max(a[1], b[1]));
            double aa = (a[2] - a[0]) * (a[3] - a[1]);
            double bb = (b[2] - b[0]) * (b[3] - b[1]);
            return area / Math.Max(1, aa + bb - area);
        }
        public void Dispose() => _session.Dispose();
    }
}
