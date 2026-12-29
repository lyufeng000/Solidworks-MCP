using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SolidworksMcp;

// Solid-mesh studies only. The solver sometimes corrupts the non-ASCII path in
// its HTML footer. The UTF-16 .sync record retains the actual SLDPRT path.
internal sealed partial class PlasticsStudyFiles
{
    internal string Model { get; }
    internal string Config { get; }
    internal string BaseName { get; }
    internal string Folder { get; }

    internal PlasticsStudyFiles(string model, string config)
    {
        if (!Path.IsPathFullyQualified(model) || !model.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) ||
            model.StartsWith(@"\\") || !File.Exists(model) || string.IsNullOrWhiteSpace(config) ||
            config is "." or ".." || config.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || config.TrimEnd(' ', '.') != config)
            throw new ArgumentException("需要保存在本地的零件和有效的配置名称。");
        Model = Path.GetFullPath(model);
        Config = config;
        var root = Path.Combine(Path.GetDirectoryName(Model)!, Path.GetFileNameWithoutExtension(Model));
        Folder = Path.Combine(root, config);
        BaseName = Path.Combine(Folder, config);
        foreach (var dir in new[] { root, Folder })
            if (Directory.Exists(dir) && File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("不支持重定向的算例目录。");
    }

    static readonly string[] FieldFiles = ["CD3","KD3","WD3","CR3","FR3","PR3","WR3","CLG3","KLG3","WLG3","RST3","RST3C"];
    internal bool HasResults => FieldFiles.Any(ext => File.Exists(BaseName+"."+ext));
    internal bool HasMesh => Size("PG3") > 0;
    internal bool IsBound
    {
        get
        {
            if (Size("sync") is not (> 48 and <= 65536)) return false;
            byte[] data = Read("sync", 65536);
            return data.Length > 48 && BitConverter.ToInt32(data, 40) == 6 &&
                BitConverter.ToInt32(data, 44) == data.Length-48 &&
                Encoding.Unicode.GetString(data.AsSpan(48)).Equals(Model, StringComparison.OrdinalIgnoreCase);
        }
    }

    FileStream Open(string ext) => new(BaseName+"."+ext, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    long Size(string ext)
    {
        var f = new FileInfo(BaseName+"."+ext);
        if (!f.Exists) return 0;
        if (f.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("算例文件不能是链接。");
        return f.Length;
    }

    byte[] Read(string ext, int limit)
    {
        var size = Size(ext);
        if (size == 0) return [];
        if (size > limit) throw new InvalidDataException($"{ext} 文件过大。");
        var data = new byte[size];
        using var stream = Open(ext);
        stream.ReadExactly(data);
        return data;
    }

    static PlasticsStudyFiles()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    internal static string DecodeText(byte[] data)
    {
        if (data.Length == 0) return "";
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return new UTF8Encoding(false, true).GetString(data, 3, data.Length - 3).Replace("\r", "");
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xFE && data[2] == 0x00 && data[3] == 0x00)
            return new UTF32Encoding(false, true, true).GetString(data, 4, data.Length - 4).Replace("\r", "");
        if (data.Length >= 4 && data[0] == 0x00 && data[1] == 0x00 && data[2] == 0xFE && data[3] == 0xFF)
            return new UTF32Encoding(true, true, true).GetString(data, 4, data.Length - 4).Replace("\r", "");
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            return new UnicodeEncoding(false, true, true).GetString(data, 2, data.Length - 2).Replace("\r", "");
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            return new UnicodeEncoding(true, true, true).GetString(data, 2, data.Length - 2).Replace("\r", "");

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(data)
                .Replace("\r", "");
        }
        catch (DecoderFallbackException)
        {
            Encoding ansi;
            try { ansi = Encoding.GetEncoding(54936); } // GB18030 (superset of GBK/CP936)
            catch { ansi = Encoding.GetEncoding(936); }
            return ansi.GetString(data).Replace("\r", "");
        }
    }

    /// <summary>
    /// Evaluates a .MAL Specific_Heat / Conductivity numeric token array at referenceTempC (°C).
    /// Supports constant (1 val) and multi-point (T, V) tables in °C or K with linear interpolation.
    /// </summary>
    internal static double? EvaluateMalThermalProperty(double[] tokens, double referenceTempC)
    {
        if (tokens.Length < 2 || !double.IsFinite(tokens[0]) || tokens[0] <= 0)
            return null;

        int head = (int)Math.Round(tokens[0]);
        if (head == 1)
            return double.IsFinite(tokens[1]) ? tokens[1] : null;

        // Extract candidate (T, V) payload tokens for multi-point tables:
        // Formats:
        //   [2, N, T1, V1, ..., TN, VN] (mode=2 + pair count N)
        //   [N, T1, V1, ..., TN, VN]    (pair count N)
        //   [2*N, T1, V1, ..., TN, VN]  (token count 2*N)
        ReadOnlySpan<double> payload = default;
        if (head == 2 && tokens.Length >= 6)
        {
            int nDeclared = (int)Math.Round(tokens[1]);
            if (nDeclared >= 2 && tokens.Length == 2 + 2 * nDeclared)
                payload = tokens.AsSpan(2);
        }
        if (payload.IsEmpty && tokens.Length >= 5 && (tokens.Length - 1) % 2 == 0)
        {
            payload = tokens.AsSpan(1);
        }

        if (!payload.IsEmpty && payload.Length >= 4)
        {
            int pairCount = payload.Length / 2;
            var interleaved = new (double T, double V)[pairCount];
            bool interleavedMono = true;
            for (int i = 0; i < pairCount; i++)
            {
                double t = payload[2 * i];
                double v = payload[2 * i + 1];
                if (!double.IsFinite(t) || !double.IsFinite(v) || t is < -100 or > 1500)
                    interleavedMono = false;
                if (i > 0 && t < interleaved[i - 1].T)
                    interleavedMono = false;
                interleaved[i] = (t, v);
            }

            (double T, double V)[]? pairs = null;
            if (interleavedMono)
            {
                pairs = interleaved;
            }
            else
            {
                var split = new (double T, double V)[pairCount];
                bool splitMono = true;
                for (int i = 0; i < pairCount; i++)
                {
                    double t = payload[i];
                    double v = payload[pairCount + i];
                    if (!double.IsFinite(t) || !double.IsFinite(v) || t is < -100 or > 1500)
                        splitMono = false;
                    if (i > 0 && t < split[i - 1].T)
                        splitMono = false;
                    split[i] = (t, v);
                }
                if (splitMono)
                    pairs = split;
            }

            if (pairs != null)
            {
                double targetT = pairs[0].T >= 250.0 ? referenceTempC + 273.15 : referenceTempC;
                if (targetT <= pairs[0].T) return pairs[0].V;
                if (targetT >= pairs[^1].T) return pairs[^1].V;
                for (int i = 0; i < pairs.Length - 1; i++)
                {
                    if (targetT >= pairs[i].T && targetT <= pairs[i + 1].T)
                    {
                        double span = pairs[i + 1].T - pairs[i].T;
                        if (Math.Abs(span) < 1e-12)
                            return 0.5 * (pairs[i].V + pairs[i + 1].V);
                        double alpha = (targetT - pairs[i].T) / span;
                        return pairs[i].V + alpha * (pairs[i + 1].V - pairs[i].V);
                    }
                }
                return pairs[^1].V;
            }
        }

        // Single (T, V) pair or 2-value scalar pair
        if (tokens.Length == 3 && head == 2)
        {
            if (tokens[1] is >= -100 and <= 1000 && tokens[2] > 1000)
                return tokens[2];
            return 0.5 * (tokens[1] + tokens[2]);
        }

        return double.IsFinite(tokens[1]) ? tokens[1] : null;
    }

    string Text(string ext)
    {
        var data = Read(ext, 16 * 1024 * 1024);
        // File.MAL starts as ANSI/GBK and SW 2026 rewrites it as BOM-prefixed UTF-16 after meshing.
        return DecodeText(data);
    }

    // Hash the files actually used at dispatch time, including process and materials.
    // SWP subsequently expands the BC3 file from CAD selections and rewrites PRC.
    internal string InputDigest()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.Unicode.GetBytes(BaseName));
        foreach (string ext in new[] { "sync","PG3","PV3","CG3","PRC","MCH","MAL","BC3","BCM3","OP3" })
        {
            long size = Size(ext);
            if (size == 0 && ext is "PG3" or "PRC" or "MAL" or "BC3" or "sync")
                throw new InvalidDataException($"算例缺少 {ext}。");
            sha.AppendData(BitConverter.GetBytes(size));
            if (size == 0) continue;
            using var stream = Open(ext);
            sha.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    // SW writes PV3, then can revise PRC again after the mesh page disappears.
    // Bind only a settled snapshot. A changed digest at run time is still fatal.
    internal string SettledDigest()
    {
        string? previous = null;
        for (int i=0;i<14;i++)
        {
            Thread.Sleep(550);
            if (Size("PV3")==0) continue;
            string current=InputDigest();
            if (current==previous) return current;
            previous=current;
        }
        throw new InvalidDataException("Plastics 网格参数仍在变化。");
    }

    internal sealed record MeshInfo(int Nodes, int Elements, int Cavities, int Runners, int Mold, int Channels);
    internal MeshInfo? Mesh()
    {
        if (!HasMesh) return null;
        using var file = Open("PG3");
        var buf = new byte[512];
        int read = file.Read(buf, 0, buf.Length);
        var lines = Encoding.ASCII.GetString(buf,0,read).Split('\n');
        if (lines.Length < 3 || !lines[0].Contains("Simpoe Full 3D Geometry Data")) return null;
        var cells = lines[1].Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if (cells.Length < 5 || cells.Take(5).Any(s => !int.TryParse(s,out var n) || n < 0)) return null;
        var n = cells.Take(5).Select(int.Parse).ToArray();
        int total = n.Take(4).Sum();
        if (n[0] == 0 || n[4] == 0 || !Text("BC3").StartsWith($"[Node_Elem_Info]\n{n[4]}\n{total}\n[EOF]")) return null;
        return new(n[4], total, n[0], n[1], n[2], n[3]);
    }

    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);
    static Match Match(string text, string pattern) =>
        Regex.Match(text,pattern,RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.Multiline, Deadline);
    static double? Number(string text, string label)
    {
        var match = Match(text, label+@"\s*=\s*([-+0-9.eE]+)");
        return match.Success && double.TryParse(match.Groups[1].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out double value)
            && double.IsFinite(value) ? value : null;
    }

    internal sealed record InputInfo(string Polymer, string[] Materials, object Process);
    internal InputInfo Inputs()
    {
        string mal = Text("MAL"), prc = Text("PRC");
        return new(
            Match(mal,@"^\s*Product_Name\s*=\s*([^|\n]+)").Groups[1].Value.Trim(),
            Regex.Matches(mal,@"^[ \t]+Material_Name\s*=\s*([^\n]+)",RegexOptions.Multiline,Deadline)
                .Take(20).Select(x=>x.Groups[1].Value.Trim()).Distinct().ToArray(),
            Regex.Matches(prc,@"Strc=\s*(3100[1-4])\s+Matd=\s*0\s+Valu=\s*([-+.0-9eE]+)",RegexOptions.None,Deadline)
                .Take(4).Select(x=>new { field = x.Groups[1].Value, value = x.Groups[2].Value }).ToArray());
    }

    internal sealed record ResultStage(string Name, bool Completed, string FieldFile, long Bytes, string Report, bool Fresh);
    internal sealed record SolveInfo(bool Bound, bool Completed, bool VerifiedThisRun, ResultStage[] Stages,
        object Metrics, object Boundary, string[] Errors);

    internal SolveInfo Results(string stages, DateTime? submitted)
    {
        // Other stages can belong to an older, failed solve in the same folder.
        // Never mix their warnings or metrics into the requested stage set.
        string cool = stages.Contains('c') ? Text("CD3") : "";
        string warp = stages.Contains('w') ? Text("WD3") : "";
        string pack = Text("KD3"), bc = Text("BC3");
        bool Complete(string report, string module) => Match(report, @"###\s*Solid\s+"+module+@"\s+V\d+(?:\.\d+)*\s+Analysis has Completed\s+###").Success;
        var results = new List<ResultStage>();
        bool Fresh(string ext) => submitted.HasValue && File.GetLastWriteTimeUtc(BaseName+"."+ext) >= submitted.Value.AddMilliseconds(-50);
        void Add(string name, string ext, string report, bool flag)
        {
            long bytes = Size(ext);
            results.Add(new(name, flag && bytes > 0, BaseName+"."+ext, bytes, BaseName+"."+report, Fresh(ext) && Fresh(report)));
        }
        if (stages.Contains('c')) Add("cool", "CR3", "CD3", Complete(cool,"COOL") && cool.Contains("Cooling stage results summary"));
        Add("fill", "FR3", "KD3", pack.Contains("Filling stage has completed") && pack.Contains("Filling stage results summary"));
        if (stages.Contains('p')) Add("pack", "PR3", "KD3", Complete(pack,"FILL-PACK") && pack.Contains("Post-filling stage has completed"));
        if (stages.Contains('w')) Add("warp", "WR3", "WD3", Complete(warp,"WARP") && warp.Contains("Warpage results summary"));
        var err = new[] {cool, pack, warp}.SelectMany(s=>s.Split('\n')).Where(line =>
            Match(line, @"\b(?:fatal error|Analysis has failed|Analysis has terminated|abnormal termination)\b").Success)
            .Take(12).Select(x=>x[..Math.Min(x.Length,240)]).ToArray();
        var metrics = new {
            coolingTimeSec = Number(cool,@"25101\s*:\s*Average part cooling time"),
            averageMoldCavityC = Number(cool,@"25103\s*:\s*Average mold cavity temperature"),
            fillTimeSec = Number(pack,@"^\s*(?:<br>)?\s*Filling end time"),
            fillPressureMPa = Number(pack,@"25001\s*:\s*Required injection pressure"),
            fillMassG = Number(pack,@"Part mass at filling end"),
            packingTimeSec = Number(pack,@"Injection domain\s+1 packing time"),
            pureCoolingTimeSec = Number(pack,@"Injection domain\s+1 pure cooling time"),
            totalDeformationMm = Number(warp,@"25204\s*:\s*Total\s+deformation")
        };
        bool gate = Match(bc,@"^\[Gate_Info\]\n[ \t]*\d+[ \t]+\d+").Success;
        var fluid = Match(bc,@"^\[CFDcoolant_Info\]\n\s*(\d+)\n[^\n]*\n([^\n]+)");
        var fields = fluid.Groups[2].Value.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        int inlets = int.TryParse(fluid.Groups[1].Value,out var count) ? count : 0;
        var boundary = new { gate, coolantInputs = inlets, coolantRecord = inlets > 0 ? fields : null };
        bool bound = IsBound;
        bool done = bound && results.All(r=>r.Completed) && err.Length == 0;
        return new(bound, done, done && results.All(r=>r.Fresh) && gate && (!stages.Contains('c') || inlets > 0),
            results.ToArray(), metrics, boundary, err);
    }
}
