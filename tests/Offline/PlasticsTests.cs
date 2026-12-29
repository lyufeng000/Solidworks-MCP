using SolidworksMcp;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static class PlasticsTests
{
    internal static void Run()
    {
        var temp=Directory.CreateTempSubdirectory("plastics-");
        try
        {
            string model=Path.Combine(temp.FullName,"plate.sldprt");
            File.WriteAllText(model,"test");
            var files=new PlasticsStudyFiles(model,"默认");
            Directory.CreateDirectory(files.Folder);
            void Write(string ext,string text) => File.WriteAllText(files.BaseName+"."+ext,text);
            void Check(bool ok,string name)
            {
                if (!ok) throw new Exception(name);
                Console.WriteLine("PASS Plastics " + name);
            }
            var record=new byte[48];
            BitConverter.GetBytes(6).CopyTo(record,40);
            BitConverter.GetBytes(Encoding.Unicode.GetByteCount(model)).CopyTo(record,44);
            File.WriteAllBytes(files.BaseName+".sync",[..record,..Encoding.Unicode.GetBytes(model)]);
            File.WriteAllText(files.BaseName+".MAL","   Product_Name = Generic material / Generic ABS | (test)\n   Material_Name = Water\n",Encoding.Unicode);
            Write("PRC","[Flpk_ProcessData]\n   Strc= 31002 Matd= 0 Valu= 222.00\n");
            Write("PG3","/* Simpoe Full 3D Geometry Data */\n6 0 2 1 15 1.0\n");
            Write("BC3","[Node_Elem_Info]\n15\n9\n[EOF]\n[Gate_Info]\n42 2\n[EOF]\n[CFDcoolant_Info]\n1\n1 1 -2\n0 0 100 20 Water\n");
            Check(files.IsBound && files.Mesh() is { Nodes:15, Elements:9, Channels:1, Mold:2 } &&
                files.Inputs().Polymer.EndsWith("Generic ABS") && files.Inputs().Materials.Contains("Water"),"mesh and UTF16 material");
            string hash=files.InputDigest();
            Write("PRC","modified");
            Check(files.InputDigest()!=hash,"preflight detects changed process");
            var utc=DateTime.UtcNow.AddSeconds(-5);
            Write("CD3","Cooling stage results summary\n### Solid COOL V2026 Analysis has Completed ###");
            Write("KD3","Filling stage results summary\nFilling stage has completed\nPost-filling stage has completed\n### Solid FILL-PACK V2026 Analysis has Completed ###");
            Write("WD3","Warpage results summary\n### Solid WARP V2026 Analysis has Completed ###");
            foreach(var ext in new[]{"FR3","PR3","CR3"}) Write(ext,"test");
            Check(!files.Results("cfpw",utc).Completed,"missing field rejected");
            Write("WR3","test");
            Check(files.Results("cfpw",utc).VerifiedThisRun && !files.Results("cfpw",null).VerifiedThisRun,"history distinguished");
            File.SetLastWriteTimeUtc(files.BaseName+".WD3",utc.AddDays(-1));
            Check(!files.Results("cfpw",utc).VerifiedThisRun,"stale report rejected");
            Write("WD3","Warpage results summary\n### Solid WARP V2026 Analysis has Completed ###\nFatal error");
            Check(!files.Results("cfpw",utc).Completed,"failure overrides footer");
            Check(files.Results("fp",null).Completed && !files.Results("fpw",null).Completed,
                "a previous warp failure does not contaminate fill and pack");
            Write("CD3","Fatal error");
            Write("WD3","Warpage results summary\n### Solid WARP V2026 Analysis has Completed ###");
            Check(files.Results("fpw",null).Completed && !files.Results("cfpw",null).Completed,
                "a previous cooling failure affects only a request for cooling");
            if (OperatingSystem.IsWindows()) Batch(model, files, Write, Check);
            Write("sync","wrong path");
            Check(!files.IsBound,"wrong model rejected");
        }
        finally { temp.Delete(recursive:true); }
    }

    static void Batch(string model, PlasticsStudyFiles source, Action<string, string> write, Action<bool, string> check)
    {
        var root = Path.GetDirectoryName(model)!;
        string output = Path.Combine(root, "作业 queue");
        string install = Directory.CreateDirectory(Path.Combine(root, "Plastics")).FullName;
        string engine = Directory.CreateDirectory(Path.Combine(install, "Software", "E-Style")).FullName;
        foreach (string name in new[] { "Cool", "Packw", "Warp" })
            File.WriteAllText(Path.Combine(engine, name+".EXE"), "fixture");
        write("PG3", """
            /* 200301 Simpoe Full 3D Geometry Data-PRMC-N-XYZ */
            1 0 0 1 8 1 1 1 1
            1 5 1 2 3 4 0 0 0
            2 5 5 6 7 8 0 0 0
            1 0 0 0 0
            2 1 0 0 0
            3 0 1 0 0
            4 0 0 1 0
            5 2 0 0 0
            6 3 0 0 0
            7 2 1 0 0
            8 2 0 1 0
            [Surface_Data_3]
            """);
        write("PRC", """
            [Flpk_ProcessData]
            Strc= 31001 Matd= 0 Valu= 1.00 Sr1= 50001 Sr2= 2 | edit
            Strc= 31002 Matd= 0 Valu= 210.00 Sr1= 0 Sr2= 0 | edit
            Strc= 31003 Matd= 0 Valu= 60.00 Sr1= 0 Sr2= 0 | edit
            Strc= 31004 Matd= 0 Valu= 85.00 Sr1= 0 Sr2= 0 | edit
            Strc= 31007 Matd= 0 Valu= 1 Sr1= 0 Sr2= 0 | switch
            [EOF]
            """);
        write("BC3", "[Node_Elem_Info]\n8\n2\n[EOF]\n[Gate_Info]\n1 2\n[EOF]\n[CFDcoolant_Info]\n1\n1 1 -2\n0 0 100 20 Water\n");
        foreach (var ext in new[] { "CPU","PV3","MCH","OP3","exinfo3","CG3","BCM3" }) write(ext, ext);
        string hash = source.InputDigest();
        var first = new { path=model, configuration=source.Config, stages="cfpw", inputSha256=hash };
        var second = new { path=model, configuration=source.Config, stages="fp" };
        var jobs = JsonSerializer.SerializeToElement(new object[] { first, second });
        JsonElement Prepare(JsonElement list, string? expected=null, string? target=null, bool confirm=false)
            => JsonSerializer.SerializeToElement(PlasticsBatchFiles.Prepare(list,"cfpw",expected,target,confirm,install),
                JsonSerializerOptions.Web);
        void Deny(Action run, string name)
        {
            try { run(); }
            catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException)
            {
                check(!Directory.Exists(output) && !Directory.EnumerateDirectories(root, ".swp-*").Any(), name);
                return;
            }
            throw new Exception(name);
        }
        var plan = Prepare(jobs);
        string digest = plan.GetProperty("inputSha256").GetString()!;
        var replay = plan.GetProperty("replay").GetProperty("jobs");
        check(!plan.GetProperty("staged").GetBoolean() && !plan.GetProperty("nativeSubmitted").GetBoolean() &&
            !plan.GetProperty("verifiedThisRun").GetBoolean() && plan.GetProperty("count").GetInt32()==2 &&
            !Directory.Exists(output) && Prepare(replay, digest).GetProperty("inputSha256").GetString()==digest,
            "read-only batch plans can be replayed without submitting work");
        Deny(() => Prepare(JsonSerializer.SerializeToElement(Array.Empty<object>())), "empty batch rejected");
        Deny(() => Prepare(JsonSerializer.SerializeToElement(Enumerable.Repeat(first,33))), "oversized batch rejected");
        Deny(() => Prepare(JsonSerializer.SerializeToElement(new[] { first, first })), "duplicate case rejected");
        Deny(() => Prepare(JsonSerializer.SerializeToElement(new[] { new { path=model, configuration=source.Config, exe="other" } })),
             "unexpected executable field rejected");
        Deny(() => Prepare(JsonSerializer.SerializeToElement(new[] { new { path=model, configuration=source.Config, inputSha256="bad" } })),
             "stale per-case hash rejected");
        Deny(() => Prepare(JsonSerializer.SerializeToElement(new object[] { second, first }), digest, output, true),
             "ordered batch hash binds stage order");
        Deny(() => Prepare(jobs, digest, output), "staging requires confirmation");
        Deny(() => Prepare(jobs, null, output, true), "staging requires prior batch hash");
        Deny(() => Prepare(jobs, digest, Path.Combine(source.Folder, "out"), true), "staging inside a study rejected");
        Deny(() => Prepare(jobs, digest, output + "1@", true), "ambiguous job marker rejected");
        File.WriteAllText(model, "changed model");
        Deny(() => Prepare(jobs, digest, output, true), "batch detects model changes");
        File.WriteAllText(model, "test");
        write("CPU", "changed");
        Deny(() => Prepare(jobs, digest, output, true), "batch detects compute settings changes");
        write("CPU", "CPU");
        string prc = File.ReadAllText(source.BaseName + ".PRC");
        write("PRC", prc.Replace("Valu= 1 Sr1", "Valu= 0 Sr1"));
        Deny(() => Prepare(JsonSerializer.SerializeToElement(new[] { second })), "batch rejects disabled PRC packing");
        write("PRC", prc);
        foreach (string ext in new[] { "PG3H", "PG23" })
        {
            write(ext, "alternate");
            _ = source.Preflight("fp", hash, null);
            Deny(() => Prepare(jobs, digest, output, true), $"batch alone rejects {ext} companion mesh");
            File.Delete(source.BaseName + "." + ext);
        }
        write("other", "private metadata");
        string extra = Directory.CreateDirectory(Path.Combine(source.Folder, "unrelated")).FullName;
        File.WriteAllText(Path.Combine(extra, "part.PG3"), "unrelated geometry");
        JsonElement manifest = Prepare(replay, digest, output, true);
        var firstDir = Path.Combine(output, "001");
        byte[] data = File.ReadAllBytes(Path.Combine(firstDir, "SimpoeBatchSW.Job"));
        string expected = string.Join("", new[] { "Cool", "Packw", "Warp" }.Select(name =>
            $"\"{firstDir}\\case\" 1@ \"{install}\\\\\" 2@|{engine}\\{name}.EXE|1{(name=="Cool"?"":" *")}\n")) + "----------\n";
        check(data.AsSpan().StartsWith(Encoding.Unicode.GetPreamble()) &&
            Encoding.Unicode.GetString(data.AsSpan(2))==expected &&
            Convert.ToHexString(SHA256.HashData(data))==manifest.GetProperty("jobs")[0].GetProperty("jobSha256").GetString(),
            "solid BatchSW task has exact UTF-16LE layout and SHA-256");
        check(manifest.GetProperty("staged").GetBoolean() &&
            !manifest.GetProperty("nativeSubmitted").GetBoolean() && !manifest.GetProperty("verifiedThisRun").GetBoolean() &&
            File.ReadAllLines(Path.Combine(output, "002", "SimpoeBatchSW.Job")).Length==2 &&
            File.Exists(Path.Combine(output, "batch.json")) && source.InputDigest()==hash &&
            File.ReadAllBytes(source.BaseName+".PG3").SequenceEqual(File.ReadAllBytes(Path.Combine(firstDir,"case.PG3"))) &&
            !File.Exists(Path.Combine(firstDir,"case.KD3")) && !File.Exists(Path.Combine(firstDir,"case.sync")),
            "batch stages only solver inputs and keeps source history separate");
        string[] expectedFiles = ["case.BC3","case.BCM3","case.CG3","case.CPU","case.exinfo3","case.MAL",
            "case.MCH","case.OP3","case.PG3","case.PRC","case.PV3","SimpoeBatchSW.Job"];
        check(Directory.EnumerateDirectories(output).All(dir => Directory.EnumerateFileSystemEntries(dir)
                .Select(Path.GetFileName).ToHashSet().SetEquals(expectedFiles)),
            "unlisted files and nested folders never enter staged tasks");
        try { Prepare(jobs, digest, output, true); }
        catch (ArgumentException)
        {
            check(data.SequenceEqual(File.ReadAllBytes(Path.Combine(firstDir, "SimpoeBatchSW.Job"))),
                "existing batch cannot be overwritten");
            return;
        }
        throw new Exception("batch overwrote prior output");
    }
}
