using System.Globalization;
using System.Text;

namespace SolidworksMcp;

// Geometry-only interchange. Re-encode validated millimetre data before
// handing data to the native importer. No OBJ material/path resolution.
internal static class ScanFiles
{
    static string[] Fields(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    static int Int(string value) => int.Parse(value, CultureInfo.InvariantCulture);
    static double Number(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    internal static ScanMesh Read(string path, double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0) throw new ArgumentException("单位比例应为正数。");
        using var file = File.OpenRead(path);
        if (file.Length is < 16 or > 268435456) throw new ArgumentException("需要有效且不超过 256 MiB 的网格文件。");
        ScanMesh data = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ply" => Ply(file),
            ".stl" => Stl(file),
            ".obj" => Obj(file),
            _ => throw new ArgumentException("支持 STL、三角面 OBJ 及 PLY。")
        };
        ScanMesh.Size(data.Points.Length, data.FacetCount);
        // PLY and OBJ can share coordinates across disconnected solids. Keep their indices.
        if (data.Indices.Any(i => i < 0 || i >= data.Points.Length))
            throw new InvalidDataException("网格索引超出范围。");
        for (int j = 0; j < data.Points.Length; j++)
        {
            var p = data.Points[j]*scale;
            var f = new ScanPoint((float)p.X, (float)p.Y, (float)p.Z);
            if (!f.IsValid()) throw new InvalidDataException("无效的顶点坐标。");
            data.Points[j] = f;
        }
        return data;
    }

    // IReveng.SaveAs* can return successfully without creating a file. Serialize the
    // coordinates and indices obtained from IScanto3D instead. Never overwrite a target.
    internal static void Export(ScanMesh mesh, string target)
    {
        var geometry = mesh.Inspect();
        if (geometry.DegenerateFacets != 0)
            throw new InvalidDataException("网格含退化三角面，无法可靠导出。");
        string ext = Path.GetExtension(target).ToLowerInvariant();
        string temp = Path.Combine(Path.GetDirectoryName(target)!, $"scan-{Guid.NewGuid():N}{ext}");
        try
        {
            switch (ext)
            {
                case ".stl": WriteStl(mesh, temp); break;
                case ".obj": WriteObj(mesh, temp); break;
                case ".3ds": Write3ds(mesh, temp); break;
                case ".xyz": case ".wrl": WritePoints(mesh, temp, ext == ".wrl"); break;
                default: throw new ArgumentException("不支持的网格导出格式。");
            }
            if (ext is ".stl" or ".obj")
            {
                var back = Read(temp, 1);
                if (back.FacetCount != mesh.FacetCount ||
                    mesh.Indices.Where((index, i) =>
                    {
                        var a = mesh.Points[index];
                        var b = back.Points[back.Indices[i]];
                        return (a - b).Norm() > 2e-7 * Math.Max(1, a.Norm());
                    }).Any())
                    throw new InvalidDataException("导出前后三角面或顶点坐标不一致。");
            }
            File.Move(temp, target, overwrite: false);
        }
        finally { File.Delete(temp); }
    }

    static void WritePoints(ScanMesh mesh, string file, bool vrml)
    {
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, Encoding.ASCII);
        if (vrml)
        {
            writer.WriteLine("#VRML V2.0 utf8");
            writer.WriteLine("Shape { geometry IndexedFaceSet { solid FALSE coord Coordinate { point [");
        }
        double scale = vrml ? 0.001 : 1;
        foreach (var p in mesh.Points)
            writer.WriteLine(FormattableString.Invariant($"{p.X*scale:R} {p.Y*scale:R} {p.Z*scale:R}"));
        if (!vrml) return;
        writer.WriteLine("] } coordIndex [");
        var ids = mesh.Indices;
        for (int i = 0; i < ids.Length; i += 3)
            writer.WriteLine(FormattableString.Invariant($"{ids[i]} {ids[i+1]} {ids[i+2]} -1"));
        writer.WriteLine("] } }");
    }

    static void Write3ds(ScanMesh mesh, string file)
    {
        if (mesh.Points.Length > ushort.MaxValue || mesh.FacetCount > ushort.MaxValue)
            throw new ArgumentException("单个 3DS 网格最多支持 65535 个顶点和 65535 个三角面。");
        using var writer = new BinaryWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        void Header(ushort tag, int length) { writer.Write(tag); writer.Write(length); }
        int vertices = 8 + mesh.Points.Length * 12, faces = 8 + mesh.FacetCount * 8;
        int tri = 6 + vertices + faces, obj = 6 + 5 + tri, editor = 6 + obj;
        Header(0x4d4d, 6 + 10 + editor);
        Header(0x0002, 10); writer.Write(3);
        Header(0x3d3d, editor);
        Header(0x4000, obj); writer.Write("Mesh\0"u8);
        Header(0x4100, tri);
        Header(0x4110, vertices); writer.Write((ushort)mesh.Points.Length);
        foreach (var p in mesh.Points)
        {
            writer.Write((float)p.X); writer.Write((float)p.Y); writer.Write((float)p.Z);
        }
        Header(0x4120, faces); writer.Write((ushort)mesh.FacetCount);
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            for (int j = 0; j < 3; j++) writer.Write((ushort)mesh.Indices[i+j]);
            writer.Write((ushort)7);
        }
    }

    internal static void WriteObj(ScanMesh mesh, string file)
    {
        using var stream = new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        using var writer = new StreamWriter(stream,Encoding.ASCII);
        foreach (var p in mesh.Points)
            writer.WriteLine(FormattableString.Invariant($"v {p.X:G9} {p.Y:G9} {p.Z:G9}"));
        int[] ids = mesh.Indices;
        for (int i = 0; i < ids.Length; i += 3)
            writer.WriteLine(FormattableString.Invariant($"f {ids[i]+1} {ids[i+1]+1} {ids[i+2]+1}"));
    }

    internal static void WriteStl(ScanMesh mesh, string file)
    {
        using var writer = new BinaryWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        writer.Write(new byte[80]);
        writer.Write(mesh.FacetCount);
        void Write(ScanPoint p) { writer.Write((float)p.X); writer.Write((float)p.Y); writer.Write((float)p.Z); }
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            ScanPoint At(int j) => mesh.Points[mesh.Indices[i+j]];
            var a = At(0); var b = At(1); var c = At(2);
            Write((b-a).Cross(c-a).Unit());
            Write(a); Write(b); Write(c); writer.Write((ushort)0);
        }
    }

    static ScanMesh Stl(Stream file)
    {
        var pts = new List<ScanPoint>();
        var faces = new List<int>();
        var index = new Dictionary<ScanPoint,int>();
        void Vertex(ScanPoint p)
        {
            if (index.TryAdd(p, pts.Count)) pts.Add(p);
            faces.Add(index[p]);
            Bound(pts.Count, faces.Count);
        }
        if (file.Length >= 84)
        {
            using var reader = new BinaryReader(file, Encoding.UTF8, true);
            file.Position = 80;
            uint count = reader.ReadUInt32();
            if (84L + 50L*count == file.Length)
            {
                ScanMesh.Size(3, checked((int)count));
                for (int i = 0; i < count; i++)
                {
                    file.Position += 12;
                    for (int p = 0; p < 3; p++) Vertex(new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
                    reader.ReadUInt16();
                }
                return new(pts.ToArray(), faces.ToArray());
            }
            file.Position = 0;
        }
        using var text = new StreamReader(file);
        if (text.ReadLine()?.TrimStart().StartsWith("solid", StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException("STL 头或文件长度不匹配。");
        int vertices = 0;
        while (text.ReadLine() is string line)
        {
            var f = Fields(line);
            if (f.Length == 0) continue;
            if (f[0].Equals("vertex", StringComparison.OrdinalIgnoreCase) && f.Length == 4)
            {
                Vertex(new(Number(f[1]),Number(f[2]),Number(f[3])));
                vertices++;
            }
            else if (f[0].Equals("endfacet", StringComparison.OrdinalIgnoreCase))
            {
                if (vertices != 3) throw new InvalidDataException("STL 三角面顶点数错误。");
                vertices = 0;
            }
        }
        if (vertices != 0) throw new InvalidDataException("STL 缺少 endfacet。");
        return new(pts.ToArray(), faces.ToArray());
    }

    static void Bound(int points, int indices)
    {
        if (points > ScanMesh.VertexLimit || indices > 3*ScanMesh.FacetLimit)
            throw new InvalidDataException("网格超过可处理范围。");
    }

    static ScanMesh Obj(Stream file)
    {
        using var text = new StreamReader(file);
        var pts = new List<ScanPoint>();
        var faces = new List<int>();
        while (text.ReadLine() is string line)
        {
            var a = Fields(line.Split('#')[0]);
            if (a.Length == 0) continue;
            if (a[0] == "v" && a.Length >= 4) pts.Add(new(Number(a[1]),Number(a[2]),Number(a[3])));
            if (a[0] == "f")
            {
                if (a.Length != 4) throw new InvalidDataException("请先将 OBJ 多边形三角化。");
                foreach (var refText in a[1..])
                {
                    int index = Int(refText.Split('/')[0]);
                    faces.Add(index < 0 ? pts.Count+index : index-1);
                }
            }
            Bound(pts.Count, faces.Count);
        }
        return new(pts.ToArray(), faces.ToArray());
    }

    sealed record Column(string Type, string Name, string? Count = null);
    static ScanMesh Ply(Stream file)
    {
        using var reader = new BinaryReader(file, Encoding.UTF8, true);
        string ReadHeader()
        {
            var bytes = new List<byte>();
            byte b;
            while ((b=reader.ReadByte()) != 10)
            {
                if (file.Position > 65536) throw new InvalidDataException("PLY 文件头过长。");
                if (b != 13) bytes.Add(b);
            }
            return Encoding.ASCII.GetString(bytes.ToArray()).Trim();
        }
        if (ReadHeader() != "ply") throw new InvalidDataException("无效的 PLY 文件。");
        var format = ReadHeader();
        bool binary = format == "format binary_little_endian 1.0";
        if (!binary && format != "format ascii 1.0") throw new InvalidDataException("只支持 ASCII 或小端二进制 PLY 1.0。");
        int vertices = 0, triangles = 0;
        List<Column> vc = [], fc = [];
        List<Column>? fields = null;
        while (true)
        {
            if (file.Position > 65536) throw new InvalidDataException("PLY 文件头过长。");
            string[] words = Fields(ReadHeader());
            if (words is ["end_header"]) break;
            if (words is [] or ["comment", ..] or ["obj_info", ..]) continue;
            if (words is ["element", "vertex", var n] && fields == null) { vertices = Int(n); fields = vc; }
            else if (words is ["element", "face", var m] && fields == vc) { triangles = Int(m); fields = fc; }
            else if (words is ["property", var type, var label] && fields != null) fields.Add(new(type,label));
            else if (words is ["property", "list", var size, var valueType, "vertex_indices" or "vertex_index"] && fields == fc)
                fc.Add(new(valueType,"vertex_indices",size));
            else throw new InvalidDataException("PLY 仅支持 vertex、face 及其标量属性和三角顶点索引。");
        }
        ScanMesh.Size(vertices, triangles);
        var xyz = new[] { "x","y","z" }.Select(key => vc.FindIndex(c => c.Name == key)).ToArray();
        if (xyz.Min() < 0 || vc.Count > 64 || fc.Count > 64 || fc.Count(c => c.Count != null) != 1)
            throw new InvalidDataException("PLY 缺少坐标或三角索引属性，或列数超限。");
        using var text = binary ? null : new StreamReader(file);
        string[] row = [];
        int pos = 0;
        void Begin()
        {
            if (text != null) row = Fields(text.ReadLine() ?? throw new EndOfStreamException());
            pos = 0;
        }
        double Read(string type)
        {
            if (!binary) return pos < row.Length ? Number(row[pos++]) : throw new InvalidDataException("PLY 缺少列。");
            return type switch {
                "char" or "int8" => reader.ReadSByte(), "uchar" or "uint8" => reader.ReadByte(),
                "short" or "int16" => reader.ReadInt16(), "ushort" or "uint16" => reader.ReadUInt16(),
                "int" or "int32" => reader.ReadInt32(), "uint" or "uint32" => reader.ReadUInt32(),
                "float" or "float32" => reader.ReadSingle(), "double" or "float64" => reader.ReadDouble(),
                _ => throw new InvalidDataException("未知 PLY 数值类型。")
            };
        }
        var points = new ScanPoint[vertices];
        double[] values = new double[vc.Count];
        for (int i = 0; i < vertices; i++)
        {
            Begin();
            for (int c = 0; c < vc.Count; c++) values[c] = Read(vc[c].Type);
            points[i] = new(values[xyz[0]], values[xyz[1]], values[xyz[2]]);
        }
        var faces = new int[triangles*3];
        for (int i = 0; i < triangles; i++)
        {
            Begin();
            foreach (var col in fc)
            {
                if (col.Count == null) { Read(col.Type); continue; }
                if (Read(col.Count) != 3) throw new InvalidDataException("请先将 PLY 多边形三角化。");
                for (int k=0; k<3; k++)
                {
                    double index = Read(col.Type);
                    if (!double.IsInteger(index)) throw new InvalidDataException("PLY 索引须为整数。");
                    faces[i*3+k] = checked((int)index);
                }
            }
        }
        if (binary && file.Position != file.Length) throw new InvalidDataException("PLY 文件长度与头信息不符。");
        return new(points,faces);
    }
}
