using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SolidworksMcp;

// If the base typelib is unavailable, oleaut32 can resolve local DISPIDs but
// GetTypeAttr and GetFuncDesc even for locally declared members fail. Read
// only the direct, fixed-record declarations of a dual MSFT v2 typelib.
// Structural reference: https://github.com/wine-mirror/wine/blob/master/dlls/oleaut32/typelib.h
// No loading, registration, or activation of a referenced file.
internal sealed class LocalDispatchMetadata
{
    readonly byte[] file;
    readonly int sections;
    readonly int typeCount;

    static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException("无法识别的 MSFT 类型库记录。");
    }

    int Word(int pos) => BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(pos, 4));
    static int Low(int n) => n & 65535;
    int Offset(int table, int relative, int size)
    {
        int entry = sections + 16 * table, start = Word(entry), length = Word(entry+4);
        Require(start >= sections + 15*16 && length >= 0 && start <= file.Length - length &&
            relative >= 0 && size >= 0 && relative <= length-size);
        return start + relative;
    }

    LocalDispatchMetadata(byte[] bytes, int count)
    {
        file = bytes;
        typeCount = count;
        Require(Word(0)==0x5446534D && Word(4)==0x10002 && Word(32)==count &&
            count is >0 and <=4096 && (Word(20) & 0x100)==0);
        sections = 84 + 4*count;
    }

    string Name(int offset)
    {
        int n = file[Offset(7,offset,12)+8];
        int pos = Offset(7,offset,12+n)+12;
        Require(n>0 && !file.AsSpan(pos,n).ContainsAnyExceptInRange((byte)32,(byte)126));
        return Encoding.ASCII.GetString(file,pos,n);
    }

    Guid Id(int offset) => new(file.AsSpan(Offset(5,offset,24),16));

    string Reference(int handle)
    {
        if ((handle & 3)==0)
            return Name(Word(Offset(0, handle, 100)+52));
        Require((handle & 3)==1);
        int imp = Offset(1,handle-1,12), lib = Word(imp+4);
        Require((Word(imp)&65536)!=0);
        int start = Offset(2,lib,14);
        int n = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(start+12)) >> 2;
        Require(n is >0 and <256);
        int filePos = Offset(2,lib,14+n)+14;
        Require(!file.AsSpan(filePos,n).ContainsAnyExceptInRange((byte)32,(byte)126));
        string source = Encoding.ASCII.GetString(file,filePos,n);
        return $"{source}#{Id(Word(imp+8)):D}";
    }

    (VarEnum Type, string Text) Signature(int raw, int depth = 0)
    {
        Require(depth < 8);
        if (raw < 0)
        {
            var basic = (VarEnum)Low(raw);
            Require(Enum.IsDefined(basic) && basic is not (VarEnum.VT_USERDEFINED or VarEnum.VT_PTR or
                VarEnum.VT_SAFEARRAY or VarEnum.VT_CARRAY));
            return (basic,basic.ToString());
        }
        int field = Offset(9,raw,8);
        var kind = (VarEnum)Low(Word(field));
        int value = Word(field+4);
        Require(kind is VarEnum.VT_USERDEFINED or VarEnum.VT_PTR or VarEnum.VT_SAFEARRAY);
        string inner = kind == VarEnum.VT_USERDEFINED ? Reference(value) : Signature(value,depth+1).Text;
        return (kind, $"{kind}<{inner}>");
    }

    internal sealed record Row(string Search, object Item);
    internal sealed record Direct(string Interface, string Base, int DirectFunctions, List<Row> Rows);

    Direct Read(int index, string expected, Func<int,string> resolveMember)
    {
        Require(index>=0 && index<typeCount);
        int pos = Offset(0,Word(84+4*index),100);
        var flags = (TYPEFLAGS)Low(Word(pos+48));
        Require((Word(pos)&15)==(int)TYPEKIND.TKIND_DISPATCH && flags.HasFlag(TYPEFLAGS.TYPEFLAG_FDUAL)
                && Name(Word(pos+52))==expected);
        var iid = Id(Word(pos+44));
        var parent = Reference(Word(pos+84));
        int n = Word(pos+24);
        Require(n is >=0 and <=4096); // also excludes types with variables
        var rows = new List<Row>();
        const string declarationSource = "MSFT-local";
        rows.Add(new(expected, new { kind = "interface", name = expected, guid = iid,
            typeKind = TYPEKIND.TKIND_DISPATCH.ToString(), flags = flags.ToString(), functions = n,
            variables = 0, declarationSource, declaredOnly = true, baseInterface = parent }));
        if (n==0) return new(expected,parent,n,rows);
        int data = Word(pos+4), length = Word(data);
        Require(data>=0 && length>=24*n && length<=file.Length-data-4-12*n);
        int map = data+4+length, next = 0;
        for (int j = 0; j < n; ++j)
        {
            int member = Word(map+4*j), local = Word(map+4*(2*n+j));
            string name = Name(Word(map+4*(n+j)));
            Require(resolveMember(member)==name && local==next && local<=length-24);
            int row = data+4+local, size = Low(Word(row)), info = Word(row+16);
            int args = Word(row+20);
            var kind = (INVOKEKIND)((info >> 3) & 15);
            Require((info & 7)==(int)FUNCKIND.FUNC_PUREVIRTUAL && args is >=0 and <=128 &&
                Enum.IsDefined(kind) && size==24+12*args && size<=length-local);
            next += size;
            var ret = Signature(Word(row+4));
            var parameters = new List<object>();
            for (int k = 0; k < args; ++k)
            {
                int arg = row+24+12*k, argName = Word(arg+4);
                var desc = Signature(Word(arg));
                var p = (PARAMFLAG)Word(arg+8);
                Require((p & ~(PARAMFLAG.PARAMFLAG_FIN | PARAMFLAG.PARAMFLAG_FOUT | PARAMFLAG.PARAMFLAG_FRETVAL)) == 0);
                parameters.Add(new { name = argName < 0 ? $"arg{k}" : Name(argName), nameKnown = argName>=0,
                    signature = desc.Text, type = desc.Type.ToString(), isIn = p.HasFlag(PARAMFLAG.PARAMFLAG_FIN),
                    isOut = p.HasFlag(PARAMFLAG.PARAMFLAG_FOUT), optional = false, flags = p.ToString() });
            }
            rows.Add(new(expected+"."+name, new { kind = kind==INVOKEKIND.INVOKE_FUNC ? "method" : "property",
                @interface = expected, guid = iid, dispId = member, name, returnSignature = ret.Text,
                invokeKind = kind.ToString(), parameters, returns = ret.Type.ToString(),
                declarationSource, declaredOnly = true, signatureKind = "vtable" }));
        }
        Require(next==length);
        return new(expected,parent,n,rows);
    }

    internal static Direct? TryRead(string path, int count, int index, string expected, Func<int,string> resolveMember)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length is <324 or >16777216) return null;
            byte[] bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            return new LocalDispatchMetadata(bytes, count).Read(index,expected,resolveMember);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or COMException or OverflowException) { return null; }
    }
}
