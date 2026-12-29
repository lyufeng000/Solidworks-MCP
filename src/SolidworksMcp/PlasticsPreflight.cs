using System.Globalization;
using System.Text;

namespace SolidworksMcp;

internal sealed partial class PlasticsStudyFiles
{
    internal sealed record MeshAudit(int Tetrahedra,int Pyramids,int Prisms,int Hexahedra,
        double CavityVolumeFileUnits3,double MinTetVolumeFileUnits3,int UsedNodes);

    // This numeric layout is specific to the observed PG3 version. Keep
    // coordinates and volumes in file units; do not apply a CAD unit scale.
    internal MeshAudit InspectSolidMesh(MeshInfo info)
    {
        if (Size("PG3") is <=0 or > 134217728 || info.Nodes is <4 or >1000000 ||
            info.Elements is <1 or >1000000) throw new InvalidDataException("PG3 网格大小超出预检范围。");
        using var stream=Open("PG3");
        using var reader=new StreamReader(stream,Encoding.ASCII,false);
        string Line()
        {
            string? line=reader.ReadLine();
            return line is {Length:>0 and <=1024} ? line : throw new InvalidDataException("PG3 记录缺失或超长。");
        }
        string[] Fields() => Line().Split([' ','\t'],StringSplitOptions.RemoveEmptyEntries);
        static int Int(string value) =>
            int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out int n) ? n :
            throw new InvalidDataException("PG3 编号无效。");
        static double Coord(string value) =>
            double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double x) && double.IsFinite(x) ? x :
            throw new InvalidDataException("PG3 坐标无效。");

        if (Line().Trim()!="/* 200301 Simpoe Full 3D Geometry Data-PRMC-N-XYZ */")
            throw new InvalidDataException("尚未核验此 PG3 格式。");
        var header=Fields();
        if (header.Length!=9 || !header.Take(5).Select(Int).SequenceEqual(
            new[]{info.Cavities,info.Runners,info.Mold,info.Channels,info.Nodes}) || header.Skip(5).Any(v=>Coord(v)!=1))
            throw new InvalidDataException("PG3 计数或比例不符合支持的布局。");
        var nodes=new ScanPoint[info.Nodes+1];
        var used=new bool[info.Nodes+1];
        var refs=new int[info.Elements*8];
        var types=new int[info.Elements];
        int[] counts=new int[9];
        for (int i=0;i<info.Elements;i++)
        {
            var row=Fields();
            if (row.Length<2 || Int(row[0])!=i+1) throw new InvalidDataException($"PG3 单元编号异常 {i+1}。");
            int type=Int(row[1]);
            int n=type switch {5=>4,6=>5,7=>6,8=>8,_=>throw new InvalidDataException("不支持此 PG3 单元类型。")};
            if (row.Length!=n+5) throw new InvalidDataException($"PG3 单元长度错误 {i+1}。");
            types[i]=type;
            counts[type]++;
            for(int k=0;k<n;k++)
            {
                int id=Int(row[k+2]);
                if (id<1 || id>info.Nodes || refs.AsSpan(8*i,k).Contains(id))
                    throw new InvalidDataException($"PG3 单元 {i+1} 节点越界或重复。");
                refs[8*i+k]=id;
                used[id]=true;
            }
        }
        for (int i=1;i<=info.Nodes;i++)
        {
            var row=Fields();
            if (row.Length!=5 || Int(row[0])!=i || !used[i])
                throw new InvalidDataException($"PG3 节点 {i} 缺失、乱序或孤立。");
            nodes[i]=new(Coord(row[1]),Coord(row[2]),Coord(row[3]));
        }
        if (Line().Trim()!="[Surface_Data_3]") throw new InvalidDataException("PG3 体网格结束标记错误。");

        double cavity=0,min=double.PositiveInfinity;
        for (int i=0;i<info.Elements;i++)
        {
            ScanPoint P(int k)=>nodes[refs[i*8+k]];
            double Tet(int a,int b,int c,int d)
            {
                var x=P(a);
                double volume=(P(b)-x).Dot((P(c)-x).Cross(P(d)-x))/6;
                if (!(volume>0) || !double.IsFinite(volume))
                    throw new InvalidDataException($"PG3 单元 {i+1} 含退化或方向反转的四面体。");
                min=Math.Min(min,volume);
                return volume;
            }
            double sum=types[i] switch
            {
                5=>Tet(0,1,2,3),
                6=>Tet(0,1,2,4)+Tet(0,2,3,4),
                7=>Tet(0,1,2,3)+Tet(1,4,2,3)+Tet(2,4,5,3),
                _=>Tet(0,1,2,6)+Tet(0,2,3,6)+Tet(0,3,7,6)+Tet(0,7,4,6)+Tet(0,4,5,6)+Tet(0,5,1,6)
            };
            if (i<info.Cavities) cavity+=sum;
            if (!double.IsFinite(sum+cavity)) throw new InvalidDataException("PG3 单元体积溢出。");
        }
        return new(counts[5],counts[6],counts[7],counts[8],cavity,min,info.Nodes);
    }

    internal object Preflight(string stages,string? inputSha256,string? document, bool requirePack=false)
    {
        if (stages is not ("fp" or "fpw" or "cfpw")) throw new ArgumentException("stages=fp/fpw/cfpw。");
        if (!IsBound) throw new InvalidDataException(".sync 未绑定到指定零件。");
        string digest=InputDigest();
        if (inputSha256!=null && !string.Equals(digest,inputSha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("算例输入已变化，inputSha256 不匹配。");
        var mesh=Mesh() ?? throw new InvalidDataException("PG3 网格与 BC3 的计数不一致。");
        var geometry=InspectSolidMesh(mesh);
        var inputs=Inputs();
        if (string.IsNullOrWhiteSpace(inputs.Polymer)) throw new InvalidDataException("未取得聚合物材料名称。");
        int processSections=PlasticsProcessFile.ValidateSections(Text("PRC"),requirePack);
        string bc=Text("BC3");
        bool gateRecord=Match(bc,@"^\[Gate_Info\]\n[ \t]*[1-9]\d*[ \t]+\d+[^\n]*\n(?:[ \t]*\d+[^\n]*\n)*\[EOF\]").Success;
        if (!gateRecord) throw new InvalidDataException("未找到浇口记录。");
        var fluid=Match(bc,@"^\[CFDcoolant_Info\]\n[ \t]*(\d+)[ \t]*\n[^\n]+\n[^\n]+");
        int inlets=int.TryParse(fluid.Groups[1].Value,out int n) ? n : 0;
        if (stages.Contains('c') && (mesh.Channels<=0 || inlets<=0))
            throw new InvalidDataException("cfpw 需要冷却通道和冷却液入口。");
        if (digest!=InputDigest() || !IsBound) throw new InvalidDataException("预检期间算例输入发生变化。");
        return new { action="preflight",document,config=Config,stages,inputSha256=digest,
            source="existingFiles",bound=true,mesh,geometry,inputs,processSections,gateRecord,
            coolantInputs=inlets,nativeSubmitted=false,verifiedThisRun=false };
    }
}
