using System.Globalization;

namespace SolidworksMcp;

// DFMXpress maintains separate, user-editable drill lists. Compare with the
// selected, enabled entries in these lists, never with a generic Toolbox table.
internal sealed record DfmDrillCatalog(string? Units, double? ToleranceMm, double[] SizesMm, string? Unavailable)
{
    internal sealed record Match(bool WithinTolerance, double NearestMm, double? SmallerMm, double? LargerMm);

    internal static DfmDrillCatalog Load(string folder, string? selected, string? documentUnits,
        string? toleranceUnit, double? tolerance)
    {
        string? units = selected switch
        {
            "DocumentUnit" or "文档单位" => documentUnits, "Metric Unit" or "公制单位" => "metric",
            "Inch Unit" or "英寸单位" => "inch", "BothUnits" or "双单位" => "both", _ => null
        };
        double? toleranceMm = toleranceUnit switch { "mm" => tolerance, "in" => tolerance*25.4, _ => null };
        if (units is not ("metric" or "inch" or "both") ||
            toleranceMm is not double tol || !double.IsFinite(tol) || tol < 0)
            return new(units, null, [], "unknown_units_or_tolerance");
        try
        {
            var sizes = new SortedSet<double>();
            if (units != "inch") Read("metric.txt", 1);
            if (units != "metric") Read("inch.txt", 25.4);
            return new(units, tol, sizes.ToArray(), sizes.Count == 0 ? "no_enabled_diameters" : null);

            void Read(string name, double scale)
            {
                using var stream = File.OpenRead(Path.Combine(folder, name));
                if (stream.Length is < 1 or > 524288) throw new InvalidDataException();
                using var reader = new StreamReader(stream);
                var seen = new HashSet<double>();
                while (reader.ReadLine() is { } line)
                {
                    // The suffix is an enabled flag, not a negative exponent.
                    if (line.Length < 3 || line[^2] != '-' || line[^1] is not ('0' or '1') ||
                        !double.TryParse(line.AsSpan(0, line.Length-2), NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out double size) || !(size > 0) ||
                        !double.IsFinite(size*scale) || !seen.Add(size))
                        throw new InvalidDataException();
                    if (line[^1] == '1') sizes.Add(size*scale);
                }
                if (seen.Count == 0) throw new InvalidDataException();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(units, tol, [], "catalog_missing_or_invalid");
        }
    }

    internal Match? Compare(double diameterMm)
    {
        if (Unavailable != null || ToleranceMm is not double tolerance) return null;
        int index = Array.BinarySearch(SizesMm, diameterMm);
        int lower = index < 0 ? ~index-1 : index-1;
        int upper = index < 0 ? ~index : index+1;
        double? smaller = lower >= 0 ? SizesMm[lower] : null;
        double? larger = upper < SizesMm.Length ? SizesMm[upper] : null;
        double nearest = index >= 0 ? SizesMm[index] :
            smaller is double a && (larger is not double b || diameterMm-a <= b-diameterMm+1e-12) ? a : larger!.Value;
        bool accepted = Math.Abs(diameterMm-nearest) <= tolerance+1e-8;
        return new(accepted, nearest, accepted ? null : smaller, accepted ? null : larger);
    }

    internal bool SameAs(DfmDrillCatalog other) => Units == other.Units &&
        ToleranceMm == other.ToleranceMm && Unavailable == other.Unavailable && SizesMm.SequenceEqual(other.SizesMm);
}
