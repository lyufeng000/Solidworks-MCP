using System.Xml;
using System.Xml.Linq;

namespace SolidworksMcp;

internal static class SafeXml
{
    static XmlReaderSettings CreateSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null
    };

    internal static XDocument LoadFile(string path)
    {
        using var reader = XmlReader.Create(path, CreateSettings());
        return XDocument.Load(reader);
    }

    internal static XDocument LoadStream(Stream stream)
    {
        using var reader = XmlReader.Create(stream, CreateSettings());
        return XDocument.Load(reader);
    }

    internal static XDocument Parse(string xml)
    {
        using var sr = new StringReader(xml);
        using var reader = XmlReader.Create(sr, CreateSettings());
        return XDocument.Load(reader);
    }
}
