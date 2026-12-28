using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace SolidworksMcp;

// Regular samples from the native point evaluator, not solver cell centres.
// X varies fastest, then Y, then Z, for both CSV and VTK ImageData.
internal sealed class FlowFieldGrid
{
    const int MaxPoints = 262144;
    readonly string path;
    readonly int[] counts;
    readonly double[] limits;
    readonly double[] step;
    readonly int total;
    readonly int fieldCount;

    internal sealed record Summary(string Path, string Sha256, long Bytes, double[] BoundsMm, double[] SpacingMm,
        int[] Counts, int Points, int AllFields, int Partial, int Empty, int[] FiniteSamples, string[] Columns, string Notes);

    internal FlowFieldGrid(string path, double[] boundsMm, int[] gridCounts, int fieldCount)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetExtension(path).ToLowerInvariant() is not (".csv" or ".vti") ||
            Path.Exists(path) || !Directory.Exists(Path.GetDirectoryName(path)))
            throw new ArgumentException("gridPath 应为新 .csv 或 .vti 文件的绝对路径，父目录须存在。");
        if (boundsMm.Length != 6 || !boundsMm.All(double.IsFinite) || gridCounts.Length != 3 ||
            gridCounts.Any(n => n < 1 || n > MaxPoints) || fieldCount is < 1 or > 64)
            throw new ArgumentException("提供 boundsMm=[xmin,ymin,zmin,xmax,ymax,zmax] 和正整数 gridCounts=[nx,ny,nz]。");
        long points = (long)gridCounts[0]*gridCounts[1]*gridCounts[2];
        if (points > MaxPoints || points*fieldCount > 2097152)
            throw new ArgumentException("一次最多 262144 个规则采样点、2097152 个标量。");
        total = (int)points;
        this.path = Path.GetFullPath(path);
        this.fieldCount = fieldCount;
        counts = (int[])gridCounts.Clone();
        limits = (double[])boundsMm.Clone();
        step = new double[3];
        for (int i = 0; i < 3; ++i)
        {
            var span = limits[i+3] - limits[i];
            if (!double.IsFinite(span) || (counts[i] == 1 ? span != 0 : span <= 0))
                throw new ArgumentException("每个方向取 1 点时上下界须相等，取多点时上界须大于下界。");
            step[i] = counts[i] == 1 ? 0 : span/(counts[i]-1);
        }
    }

    internal double[] At(int n)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(n,total);
        double Axis(int axis, int i) => i+1 == counts[axis] ? limits[axis+3] : limits[axis] + i*step[axis];
        return [Axis(0,n%counts[0]), Axis(1,n/counts[0]%counts[1]), Axis(2,n/(counts[0]*counts[1]))];
    }

    static string Plain(double x) => x.ToString("R", CultureInfo.InvariantCulture);

    internal Summary Export(int[] markers, Func<double[],double?[]> sample, CancellationToken ct)
    {
        if (markers.Length != fieldCount || markers.Any(m => m < 0) || markers.Distinct().Count() != fieldCount)
            throw new ArgumentException("场量编号不正确。");
        var columns = markers.Select(m => "marker_" + m.ToString(CultureInfo.InvariantCulture)).ToArray();
        var values = new double[total*fieldCount];
        var valid = new int[total];
        var available = new int[fieldCount];
        for (int i = 0; i < total; ++i)
        {
            ct.ThrowIfCancellationRequested();
            var row = sample(At(i));
            if (row.Length != fieldCount) throw new InvalidDataException("原生采样结果长度不匹配。");
            for (int k = 0; k < fieldCount; ++k)
            {
                var value = row[k];
                if (value.HasValue && double.IsFinite(value.Value))
                {
                    valid[i]++;
                    available[k]++;
                    values[i*fieldCount+k] = value.Value;
                }
                else values[i*fieldCount+k] = double.NaN;
            }
        }
        if (available.All(n => n == 0)) throw new InvalidOperationException("规则网格无可用测点，请核对模型坐标和场量。");
        ct.ThrowIfCancellationRequested();
        bool csv = Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase);
        using var buffer = new MemoryStream();
        if (csv) WriteCsv(buffer, columns, values, valid, ct);
        else WriteVti(buffer, columns, values, valid, ct);
        ct.ThrowIfCancellationRequested();
        buffer.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant();
        buffer.Position = 0;
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            buffer.CopyTo(output);
        int full = valid.Count(n => n == fieldCount), empty = valid.Count(n => n == 0);
        return new(path, hash, buffer.Length, limits, step, counts, total, full, total-full-empty, empty,
            available, columns, "原生场量规则采样，非求解器单元。X 最快，Z 最慢。坐标 mm，数值 SI，字段顺序同 fields。valid_fields 是可求值的场量数，不能用作流体区域掩码。" +
            (csv ? "不可用值为空。" : "不可用值为 NaN，单层方向在 VTI 中按单位间距表示。"));
    }

    void WriteCsv(Stream buffer, string[] names, double[] values, int[] valid, CancellationToken ct)
    {
        using var text = new StreamWriter(buffer, new UTF8Encoding(false), 65536, true);
        text.WriteLine("x_mm,y_mm,z_mm,valid_fields," + string.Join(',', names));
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            text.Write(string.Join(',', At(i).Select(Plain)));
            text.Write(',');
            text.Write(valid[i].ToString(CultureInfo.InvariantCulture));
            for (int k = 0; k < fieldCount; k++)
            {
                var number = values[i*fieldCount+k];
                text.Write(',');
                if (double.IsFinite(number)) text.Write(Plain(number));
            }
            text.WriteLine();
        }
    }

    void WriteVti(Stream buffer, string[] names, double[] data, int[] valid, CancellationToken ct)
    {
        using var xml = XmlWriter.Create(buffer, new XmlWriterSettings
            { Encoding = new UTF8Encoding(false), CloseOutput = false, Indent = true });
        xml.WriteStartElement("VTKFile");
        xml.WriteAttributeString("type","ImageData");
        xml.WriteAttributeString("version","0.1");
        xml.WriteAttributeString("byte_order","LittleEndian");
        xml.WriteStartElement("ImageData");
        var extent = string.Join(' ', counts.Select(c => "0 " + (c-1).ToString(CultureInfo.InvariantCulture)));
        xml.WriteAttributeString("WholeExtent",extent);
        xml.WriteAttributeString("Origin",string.Join(' ',limits.Take(3).Select(Plain)));
        xml.WriteAttributeString("Spacing",string.Join(' ',step.Select(d => Plain(d > 0 ? d : 1))));
        xml.WriteStartElement("Piece");
        xml.WriteAttributeString("Extent",extent);
        xml.WriteStartElement("PointData");
        xml.WriteAttributeString("Scalars",names[0]);
        int[] velocity = new[] {"marker_6","marker_7","marker_8"}.Select(name => Array.IndexOf(names,name)).ToArray();
        if (velocity.All(i => i >= 0)) xml.WriteAttributeString("Vectors","velocity_m_s");
        void ArrayData(string name, string type, int components, Func<int,string> value)
        {
            xml.WriteStartElement("DataArray");
            xml.WriteAttributeString("type",type);
            xml.WriteAttributeString("Name",name);
            xml.WriteAttributeString("NumberOfComponents",components.ToString(CultureInfo.InvariantCulture));
            xml.WriteAttributeString("format","ascii");
            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                xml.WriteString(value(i));
                xml.WriteString(i%8 == 7 ? "\n" : " ");
            }
            xml.WriteEndElement();
        }

        for (int k = 0; k < fieldCount; ++k) ArrayData(names[k], "Float64",1, i => Plain(data[i*fieldCount+k]));
        if (velocity.All(i => i >= 0))
            ArrayData("velocity_m_s","Float64",3, i =>
                $"{Plain(data[i*fieldCount+velocity[0]])} {Plain(data[i*fieldCount+velocity[1]])} {Plain(data[i*fieldCount+velocity[2]])}");
        ArrayData("valid_fields","UInt8",1, i => valid[i].ToString(CultureInfo.InvariantCulture));
        xml.WriteEndElement(); // PointData
        xml.WriteElementString("CellData","");
        xml.WriteEndElement(); // Piece
        xml.WriteEndElement(); // ImageData
        xml.WriteEndElement(); // VTKFile
    }
}
