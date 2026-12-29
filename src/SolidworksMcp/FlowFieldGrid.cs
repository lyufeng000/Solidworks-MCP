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

    sealed class HashingWriteStream(Stream inner) : Stream
    {
        readonly IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytesWritten;

        public long BytesWritten => bytesWritten;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => bytesWritten;
        public override long Position
        {
            get => bytesWritten;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            hasher.AppendData(buffer, offset, count);
            bytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            hasher.AppendData(buffer);
            bytesWritten += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            Span<byte> one = stackalloc byte[1];
            one[0] = value;
            inner.Write(one);
            hasher.AppendData(one);
            bytesWritten++;
        }

        public override void Flush() => inner.Flush();

        public string CompleteHashHex() =>
            Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) hasher.Dispose();
            base.Dispose(disposing);
        }
    }

    static string Plain(double x) => x.ToString("R", CultureInfo.InvariantCulture);

    static void WriteDoubleInvariant(StreamWriter writer, double value, Span<char> scratch)
    {
        if (value.TryFormat(scratch, out int written, "R", CultureInfo.InvariantCulture))
            writer.Write(scratch[..written]);
        else
            writer.Write(Plain(value));
    }

    static void WriteIntInvariant(StreamWriter writer, int value, Span<char> scratch)
    {
        if (value.TryFormat(scratch, out int written, default, CultureInfo.InvariantCulture))
            writer.Write(scratch[..written]);
        else
            writer.Write(value.ToString(CultureInfo.InvariantCulture));
    }

    internal Summary Export(int[] markers, Func<double[],double?[]> sample, CancellationToken ct)
    {
        if (markers.Length != fieldCount || markers.Any(m => m < 0) || markers.Distinct().Count() != fieldCount)
            throw new ArgumentException("场量编号不正确。");
        var columns = new string[fieldCount];
        for (int k = 0; k < fieldCount; k++)
            columns[k] = "marker_" + markers[k].ToString(CultureInfo.InvariantCulture);

        var values = new double[total*fieldCount];
        var valid = new int[total];
        var available = new int[fieldCount];
        int full = 0, empty = 0;
        for (int i = 0; i < total; ++i)
        {
            ct.ThrowIfCancellationRequested();
            var row = sample(At(i));
            if (row.Length != fieldCount) throw new InvalidDataException("原生采样结果长度不匹配。");
            int validCount = 0;
            int rowBase = i * fieldCount;
            for (int k = 0; k < fieldCount; ++k)
            {
                var value = row[k];
                if (value.HasValue && double.IsFinite(value.Value))
                {
                    validCount++;
                    available[k]++;
                    values[rowBase + k] = value.Value;
                }
                else values[rowBase + k] = double.NaN;
            }
            valid[i] = validCount;
            if (validCount == fieldCount) full++;
            else if (validCount == 0) empty++;
        }

        bool anyAvailable = false;
        for (int k = 0; k < fieldCount; k++)
        {
            if (available[k] > 0) { anyAvailable = true; break; }
        }
        if (!anyAvailable) throw new InvalidOperationException("规则网格无可用测点，请核对模型坐标和场量。");
        ct.ThrowIfCancellationRequested();
        if (Path.Exists(path))
            throw new IOException($"目标文件已存在：{path}");

        bool csv = Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase);
        string dir = Path.GetDirectoryName(path)!;
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        string hash;
        long bytesWritten;
        bool moved = false;

        try
        {
            using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var hashingStream = new HashingWriteStream(fileStream))
            {
                if (csv) WriteCsv(hashingStream, columns, values, valid, ct);
                else WriteVti(hashingStream, columns, values, valid, ct);
                ct.ThrowIfCancellationRequested();
                hashingStream.Flush();
                hash = hashingStream.CompleteHashHex();
                bytesWritten = hashingStream.BytesWritten;
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, path, overwrite: false);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        return new(path, hash, bytesWritten, limits, step, counts, total, full, total-full-empty, empty,
            available, columns, "原生场量规则采样，非求解器单元。X 最快，Z 最慢。坐标 mm，数值 SI，字段顺序同 fields。valid_fields 是可求值的场量数，不能用作流体区域掩码。" +
            (csv ? "不可用值为空。" : "不可用值为 NaN，单层方向在 VTI 中按单位间距表示。"));
    }

    void WriteCsv(Stream buffer, string[] names, double[] values, int[] valid, CancellationToken ct)
    {
        using var text = new StreamWriter(buffer, new UTF8Encoding(false), 65536, true);
        text.WriteLine("x_mm,y_mm,z_mm,valid_fields," + string.Join(',', names));
        Span<char> scratch = stackalloc char[64];
        int nx = counts[0], ny = counts[1], nz = counts[2];
        double x0 = limits[0], y0 = limits[1], z0 = limits[2];
        double x1 = limits[3], y1 = limits[4], z1 = limits[5];
        double sx = step[0], sy = step[1], sz = step[2];
        int idx = 0;

        for (int iz = 0; iz < nz; iz++)
        {
            double z = iz + 1 == nz ? z1 : z0 + iz * sz;
            for (int iy = 0; iy < ny; iy++)
            {
                double y = iy + 1 == ny ? y1 : y0 + iy * sy;
                for (int ix = 0; ix < nx; ix++)
                {
                    ct.ThrowIfCancellationRequested();
                    double x = ix + 1 == nx ? x1 : x0 + ix * sx;
                    WriteDoubleInvariant(text, x, scratch);
                    text.Write(',');
                    WriteDoubleInvariant(text, y, scratch);
                    text.Write(',');
                    WriteDoubleInvariant(text, z, scratch);
                    text.Write(',');
                    WriteIntInvariant(text, valid[idx], scratch);
                    int rowBase = idx * fieldCount;
                    for (int k = 0; k < fieldCount; k++)
                    {
                        double number = values[rowBase + k];
                        text.Write(',');
                        if (double.IsFinite(number)) WriteDoubleInvariant(text, number, scratch);
                    }
                    text.WriteLine();
                    idx++;
                }
            }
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
        int v0 = Array.IndexOf(names, "marker_6");
        int v1 = Array.IndexOf(names, "marker_7");
        int v2 = Array.IndexOf(names, "marker_8");
        bool hasVelocity = v0 >= 0 && v1 >= 0 && v2 >= 0;
        if (hasVelocity) xml.WriteAttributeString("Vectors","velocity_m_s");

        char[] chunkBuf = new char[8192];
        int chunkPos = 0;

        void FlushChars()
        {
            if (chunkPos > 0)
            {
                xml.WriteChars(chunkBuf, 0, chunkPos);
                chunkPos = 0;
            }
        }

        void AppendDouble(double val)
        {
            if (chunkBuf.Length - chunkPos < 40) FlushChars();
            if (val.TryFormat(chunkBuf.AsSpan(chunkPos), out int written, "R", CultureInfo.InvariantCulture))
            {
                chunkPos += written;
            }
            else
            {
                FlushChars();
                xml.WriteString(Plain(val));
            }
        }

        void AppendInt(int val)
        {
            if (chunkBuf.Length - chunkPos < 16) FlushChars();
            if (val.TryFormat(chunkBuf.AsSpan(chunkPos), out int written, default, CultureInfo.InvariantCulture))
            {
                chunkPos += written;
            }
            else
            {
                FlushChars();
                xml.WriteString(val.ToString(CultureInfo.InvariantCulture));
            }
        }

        void AppendChar(char c)
        {
            if (chunkPos >= chunkBuf.Length) FlushChars();
            chunkBuf[chunkPos++] = c;
        }

        void StartDataArray(string name, string type, int components)
        {
            xml.WriteStartElement("DataArray");
            xml.WriteAttributeString("type", type);
            xml.WriteAttributeString("Name", name);
            xml.WriteAttributeString("NumberOfComponents", components.ToString(CultureInfo.InvariantCulture));
            xml.WriteAttributeString("format", "ascii");
        }

        for (int k = 0; k < fieldCount; ++k)
        {
            StartDataArray(names[k], "Float64", 1);
            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                AppendDouble(data[i * fieldCount + k]);
                AppendChar(i % 8 == 7 ? '\n' : ' ');
            }
            FlushChars();
            xml.WriteEndElement();
        }

        if (hasVelocity)
        {
            StartDataArray("velocity_m_s", "Float64", 3);
            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                int rowBase = i * fieldCount;
                AppendDouble(data[rowBase + v0]);
                AppendChar(' ');
                AppendDouble(data[rowBase + v1]);
                AppendChar(' ');
                AppendDouble(data[rowBase + v2]);
                AppendChar(i % 8 == 7 ? '\n' : ' ');
            }
            FlushChars();
            xml.WriteEndElement();
        }

        StartDataArray("valid_fields", "UInt8", 1);
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            AppendInt(valid[i]);
            AppendChar(i % 8 == 7 ? '\n' : ' ');
        }
        FlushChars();
        xml.WriteEndElement();

        xml.WriteEndElement(); // PointData
        xml.WriteElementString("CellData","");
        xml.WriteEndElement(); // Piece
        xml.WriteEndElement(); // ImageData
        xml.WriteEndElement(); // VTKFile
    }
}
