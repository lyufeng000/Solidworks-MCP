using SolidworksMcp;
using System.Text;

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
            Write("sync","wrong path");
            Check(!files.IsBound,"wrong model rejected");
        }
        finally { temp.Delete(recursive:true); }
    }
}
