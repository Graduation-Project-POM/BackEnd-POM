using System.Globalization;
using System.Xml;

namespace MIO.Infrastructure.Media;

/// <summary>
/// P5-Fix: reads the orientation an XMP packet declares (<c>tiff:Orientation</c>, namespace
/// <see cref="TiffNamespace"/>, as an element or as an attribute), so that the sanitizer can
/// carry it over as its minimal orientation-only EXIF block instead of losing it. Nothing else
/// is taken from the packet, and the packet itself is never kept.
///
/// <para>Safe parsing: the standard XML reader of the runtime with DTD processing prohibited (a
/// DOCTYPE is refused, so there are no entity declarations and no entity expansion), no
/// resolver (no external resource is ever opened), a hard character limit, and streaming
/// (memory does not grow with nesting). No string matching is used instead of parsing.</para>
///
/// <para>Anything that does not give one clear answer is refused (the caller turns it into
/// 400 INVALID_IMAGE): a packet that is not well-formed XML, an orientation that is not an
/// integer from 1 to 8, an orientation element with child elements, or two different
/// orientation values in one packet.</para>
/// </summary>
public static class XmpOrientation
{
    public const string TiffNamespace = "http://ns.adobe.com/tiff/1.0/";

    /// <summary>Upper bound for one packet, far above real XMP (a JPEG segment holds at most 64 KB).</summary>
    public const int MaxPacketBytes = 8 * 1024 * 1024;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxPacketBytes,
        MaxCharactersFromEntities = 64 * 1024,     // 0 would mean "no limit"; only character references remain possible
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        CloseInput = true,
    };

    /// <summary>The declared orientation (1–8), or null when the packet declares none.</summary>
    public static int? Read(ReadOnlySpan<byte> packet)
    {
        // Writers pad packets with NUL bytes or whitespace after the closing processing instruction.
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
            var positioned = false;          // true when the reader already stands on the next node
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
                    // Throws when the element holds child elements (an unsupported representation).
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
