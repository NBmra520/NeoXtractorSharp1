using System.Xml;
using System.Xml.Linq;

namespace NeoXtractor.Core.XmlConverter;

public static class NeoXXmlReader
{
    public static XElement Parse(byte[] data)
    {
        if (data.AsSpan().StartsWith(CustomBinParser.Magic))
            return XElement.Parse(CustomBinXmlExporter.Convert(data));
        // Legacy XML uses both single and double quotes around the unregistered "utf8" alias.
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024,
        };
        var header = data.AsSpan(0, Math.Min(96, data.Length));
        if (header.StartsWith("<?xml"u8) &&
            (header.IndexOf("encoding=\"utf8\""u8) >= 0 || header.IndexOf("encoding='utf8'"u8) >= 0))
        {
            using var text = new StringReader(new System.Text.UTF8Encoding(false, true).GetString(data));
            using var utf8 = XmlReader.Create(text, settings);
            return XElement.Load(utf8);
        }
        using var stream = new MemoryStream(data, writable: false);
        using var reader = XmlReader.Create(stream, settings);
        return XElement.Load(reader);
    }
}
