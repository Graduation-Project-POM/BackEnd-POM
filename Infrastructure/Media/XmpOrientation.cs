using System.Globalization;
using System.Xml;

namespace MIO.Infrastructure.Media;

public static class XmpOrientation
{
    public const string TiffNamespace = "http://ns.adobe.com/tiff/1.0/";

    public const int MaxPacketBytes = 8 * 1024 * 1024;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxPacketBytes,
        MaxCharactersFromEntities = 64 * 1024,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        CloseInput = true,
    };

    public static int? Read(ReadOnlySpan<byte> packet)
    {
        var end = packet.Length;
        while (end > 0 && packet[end - 1] is 0x00 or 0x20 or 0x09 or 0x0A or 0x0D) end--;
        packet = packet[..end];
        if (packet.Length == 0) return null;
        if (packet.Length > MaxPacketBytes) throw Malformed();

        int? found = null;
        void Add(string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length is 0 or > 1 ||
                !int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value is < 1 or > 8)
                throw Malformed();
            if (found != null && found != value) throw Malformed();
            found = value;
        }

        try
        {
            using var reader = XmlReader.Create(new MemoryStream(packet.ToArray(), writable: false), Settings);
            var positioned = false;
            while (positioned || reader.Read())
            {
                positioned = false;
                if (reader.EOF) break;
                if (reader.NodeType != XmlNodeType.Element) continue;

                if (reader.HasAttributes)
                {
                    while (reader.MoveToNextAttribute())
                        if (reader.LocalName == "Orientation" && reader.NamespaceURI == TiffNamespace)
                            Add(reader.Value);
                    reader.MoveToElement();
                }

                if (reader.LocalName == "Orientation" && reader.NamespaceURI == TiffNamespace)
                {
                    if (reader.IsEmptyElement) throw Malformed();
                    Add(reader.ReadElementContentAsString());
                    positioned = true;
                }
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or ArgumentException)
        {
            throw Malformed();
        }
        return found;
    }

    private static ImageInspector.InvalidImageException Malformed() =>
        new("INVALID_IMAGE", "The file is not a complete, valid image.");
}
