using System.Globalization;

namespace SpicAPI.Services;

/// <summary>
/// Calculates mean NDVI from co-registered, scaled RED and NIR reflectance CSV grids.
/// Does not georeference, resample, cloud-mask or calibrate raw satellite DN imagery.
/// Input requires surface reflectance in [0,1] after upstream processing.
/// </summary>
public static class SatelliteNdviCalculator
{
    public static (double MeanNdvi, int ValidPixels) Calculate(string redCsv, string nirCsv)
    {
        var red = Parse(redCsv);
        var nir = Parse(nirCsv);
        if (red.Length != nir.Length || red[0].Length != nir[0].Length)
            throw new InvalidDataException("Red/NIR band dimensions do not match");
        double sum = 0;
        int valid = 0;
        for (int y = 0; y < red.Length; y++)
        {
            if (red[y].Length != nir[y].Length)
                throw new InvalidDataException("Red/NIR row widths do not match");
            for (int x = 0; x < red[y].Length; x++)
            {
                double denominator = nir[y][x] + red[y][x];
                if (denominator <= 1e-8) continue;
                sum += (nir[y][x] - red[y][x]) / denominator;
                valid++;
            }
        }
        if (valid == 0) throw new InvalidDataException("No valid reflectance pixel pairs");
        return (Math.Round(sum / valid, 4), valid);
    }

    private static double[][] Parse(string csv)
    {
        var lines = csv.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines.Length > 2048)
            throw new InvalidDataException("CSV requires 1..2048 rows");
        double[][] grid = new double[lines.Length][];
        int width = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var fields = lines[i].Split(',');
            if (fields.Length == 0 || fields.Length > 2048 || (width >= 0 && fields.Length != width))
                throw new InvalidDataException("CSV row widths must match, max 2048 columns");
            width = fields.Length;
            grid[i] = new double[fields.Length];
            for (int k = 0; k < fields.Length; k++)
            {
                if (!double.TryParse(fields[k].Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || v < 0 || v > 1)
                    throw new InvalidDataException("Reflectance values must be finite numbers between 0 and 1");
                grid[i][k] = v;
            }
        }
        return grid;
    }
}
