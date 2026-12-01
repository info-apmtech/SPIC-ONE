using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkiaSharp;
using SPIC.Core.DTOs;
using SpicAPI.Services;

namespace SpicAPI.Controllers;

[ApiController]
[Authorize]
[Route("api/PlantDetection")]
public sealed class DetailedAgricultureController : ControllerBase
{
    private const int MaxImageBytes = 4_000_000;
    private readonly DetailedAgricultureAnalysisService _analysis;
    private readonly ILogger<DetailedAgricultureController> _logger;

    public DetailedAgricultureController(DetailedAgricultureAnalysisService analysis,
        ILogger<DetailedAgricultureController> logger)
    {
        _analysis = analysis;
        _logger = logger;
    }

    [HttpPost("analyze-detailed")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(11_000_000)]
    public async Task<ActionResult<DetailedAgricultureResult>> AnalyzeDetailed(
        [FromForm] IFormFile? image, [FromForm] string mode = "auto",
        [FromForm] string? knownCrop = null,
        [FromForm] IFormFile? redBandCsv = null, [FromForm] IFormFile? nirBandCsv = null,
        CancellationToken cancellationToken = default)
    {
        if (!DetailedAgricultureAnalysisService.IsValidMode(mode))
            return BadRequest(new { message = "Mode must be auto, leaf, canopy, fruit, seed or satellite." });
        if (image == null || image.Length <= 0 || image.Length > MaxImageBytes ||
            image.ContentType is not ("image/jpeg" or "image/png"))
            return BadRequest(new { message = "Choose JPEG/PNG below 4 MB." });
        if ((knownCrop?.Length ?? 0) > 80) return BadRequest(new { message = "Crop name too long." });
        try
        {
            using var stream = new MemoryStream();
            await image.CopyToAsync(stream, cancellationToken);
            var bytes = stream.ToArray();
            bool png = bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            bool jpg = bytes.Length >= 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255;
            if (!png && !jpg) return BadRequest(new { message = "Invalid image signature." });
            using var bmp = SKBitmap.Decode(bytes);
            if (bmp == null || bmp.Width == 0 || bmp.Height == 0 ||
                (long)bmp.Width * bmp.Height > 20_000_000)
                return BadRequest(new { message = "Invalid image dimensions." });
            var result = await _analysis.AnalyzeAsync(bytes, image.ContentType, mode, knownCrop, cancellationToken);
            if (mode.Equals("satellite", StringComparison.OrdinalIgnoreCase) &&
                redBandCsv is not null && nirBandCsv is not null)
            {
                if (redBandCsv.Length is <= 0 or > 3_000_000 || nirBandCsv.Length is <= 0 or > 3_000_000)
                    return BadRequest(new { message = "Band CSV files must each be under 3 MB." });
                using var redReader = new StreamReader(redBandCsv.OpenReadStream());
                using var nirReader = new StreamReader(nirBandCsv.OpenReadStream());
                var red = await redReader.ReadToEndAsync(cancellationToken);
                var nir = await nirReader.ReadToEndAsync(cancellationToken);
                var (ndvi, validPixels) = SatelliteNdviCalculator.Calculate(red, nir);
                result.Metrics.RemoveAll(x => x.Name == "NDVI");
                result.Metrics.Add(new AnalysisMetric
                {
                    Name = "NDVI",
                    Value = ndvi,
                    Unit = "index",
                    Method = $"Mean NDVI over {validPixels} valid aligned red/NIR surface-reflectance pixel pairs",
                    Status = "Computed from supplied spectral data"
                });
                result.Status = "NDVI calculated from provided calibrated reflectance";
                result.AnalysisSource += " + numeric red/NIR bands";
            }
            return Ok(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (InvalidDataException)
        {
            return BadRequest(new { message = "Unable to decode image." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Detailed agriculture analysis failed");
            return StatusCode(500, new { message = "Detailed image analysis failed; inspect API logs." });
        }
    }
}
