using System.Buffers.Binary;
using System.Text;
using SolidworksMcp;

static class LocalMetadataTests
{
    public static void Run()
    {
        var path = Path.Combine(Path.GetTempPath(), $"msft-{Guid.NewGuid():N}.tlb");
        var bytes = new byte[752];
        void Set(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
        void Segment(int id, int start, int size)
        {
            Set(92+16*id,start);
            Set(96+16*id,size);
        }
        void Name(int pos, string text)
        {
            bytes[pos+8] = (byte)text.Length;
            Encoding.ASCII.GetBytes(text).CopyTo(bytes,pos+12);
        }
        Set(0,0x5446534d);
        Set(4,0x10002);
        Set(32,2);
        Set(88,100);
        Segment(0,332,200);
        Segment(5,532,24);
        Segment(7,556,120);
        Segment(9,676,8);
        Set(332,4);
        Set(336,700);
        Set(356,1);
        Set(380,64);
        Set(416,100);
        Set(432+52,24);
        new Guid("5c089497-e768-4955-80f1-82155b1c54e1").TryWriteBytes(bytes.AsSpan(532));
        Name(556,"Sample");
        Name(580,"Base");
        Name(604,"Length");
        Name(628,"oLength");
        Set(676,26);
        Set(680,unchecked((int)0x80050005));
        Set(700,36);
        Set(704,36);
        Set(708,unchecked((int)0x80190019));
        Set(720,17);
        Set(724,1);
        Set(732,72);
        Set(736,10);
        Set(740,123);
        Set(744,48);
        LocalDispatchMetadata.Direct? Read(string name = "Length")
        {
            File.WriteAllBytes(path,bytes);
            return LocalDispatchMetadata.TryRead(path,2,0,"Sample",id=>id==123 ? name : "");
        }
        static void Test(bool pass, string title)
        {
            if (!pass) throw new Exception(title);
            Console.WriteLine("PASS MSFT " + title);
        }
        try
        {
            var r = Read();
            Test(r is { DirectFunctions:1, Base:"Base" } && r.Rows[1].Search=="Sample.Length",
                "direct dual declaration");
            Test(Read("Other")==null,"reject mismatched OLE name");
            foreach (var (pos,value,title) in new[] { (744, int.MaxValue,"name out of bounds"),
                (700,int.MaxValue,"member map out of bounds"), (720,0,"unsupported calling convention"),
                (680,0,"recursive pointer"), (732,100,"bad parameter name"), (736,32,"unsupported flags") })
            {
                int original=BitConverter.ToInt32(bytes,pos);
                Set(pos,value);
                Test(Read()==null,title);
                Set(pos,original);
            }
            foreach (int size in new[] { 0,324,332,700,751 })
            {
                File.WriteAllBytes(path,bytes.AsSpan(0,size));
                Test(LocalDispatchMetadata.TryRead(path,2,0,"Sample",_=>"Length")==null,"truncated " + size);
            }
        }
        finally { File.Delete(path); }
    }
}
