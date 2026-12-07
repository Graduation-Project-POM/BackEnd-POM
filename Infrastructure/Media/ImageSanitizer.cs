using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace MIO.Infrastructure.Media;

/// <summary>
/// OD-79a: structural metadata removal for an image that <see cref="ImageInspector"/> has
/// already accepted. Nothing is decoded or re-encoded: the container is rebuilt from an
/// allowlist of the parts a decoder needs, and every compressed pixel payload (JPEG entropy
/// data, PNG IDAT/fdAT, GIF LZW data, WebP VP8/VP8L/ALPH) is copied byte for byte.
///
/// <para><b>Removed</b> — JPEG: every APP segment except JFIF (rebuilt without its thumbnail),
/// ICC_PROFILE and Adobe (rebuilt to its fixed 12 bytes), every COM segment and the reserved
/// JPGn markers, wherever they appear: before the first scan, between scans (progressive and
/// multi-scan files) and after the last scan. That removes EXIF (GPS, device, thumbnails, user
/// comments), XMP and extended XMP, Photoshop/IPTC, MPF and every vendor segment. Any marker
/// outside the decoder allowlist (reserved markers, restart markers outside a scan) is refused
/// rather than copied. PNG: every chunk outside the rendering allowlist, notably tEXt, zTXt,
/// iTXt, eXIf, tIME and private chunks. WebP: EXIF, XMP and unknown chunks, also inside
/// animation frames; the VP8X EXIF/XMP flags are updated. GIF: comment, plain-text and
/// application extensions other than the looping extension (rebuilt to its loop count only)
/// and the ICC profile extension; graphic-control extensions are rebuilt to their fixed four
/// bytes.</para>
///
/// <para><b>Kept</b> — ICC profiles (OD-79e), transparency, colour and gamma information,
/// animation control (timing, disposal, blending, frame order, loop count) and pixel data.</para>
///
/// <para><b>Orientation</b> (P5-Fix) — read from the EXIF Orientation tag (0x0112 in IFD0) and
/// from XMP <c>tiff:Orientation</c> (standard, extended, PNG text chunks, WebP and GIF XMP;
/// see <see cref="XmpOrientation"/>). EXIF and XMP must agree; when only XMP declares one, it
/// applies (Metadata Working Group rule). The result, when it is not 1, is written back as a
/// newly built EXIF block containing nothing but that one tag (26 bytes: no GPS, no device
/// data, no thumbnail). In a JPEG, decoders apply only metadata found before the first scan,
/// so a declaration after a scan must agree with that value. Anything that does not give one
/// clear answer — a malformed EXIF header or XMP packet, an out-of-range or wrongly typed value,
/// two different values, an orientation a format cannot carry (simple WebP, GIF) — is refused:
/// the value is never silently reset to 1.</para>
///
/// The output is at most the input plus one minimal EXIF block, and the work is linear in the
/// input. Callers must re-inspect the result.
/// </summary>
public static class ImageSanitizer
{
    public static byte[] Sanitize(ReadOnlySpan<byte> data, ImageInfo info) => info.Format switch
    {
        "jpeg" => Jpeg(data),
        "png" => Png(data),
        "gif" => Gif(data),
        "webp" => Webp(data),
        _ => throw Malformed(),
    };

    private static ImageInspector.InvalidImageException Malformed() =>
        new("INVALID_IMAGE", "The file is not a complete, valid image.");

    // ── Orientation ─────────────────────────────────────────────────────────

    /// <summary>
    /// Orientation declarations of one scope; different values are refused. Where decoders apply
    /// EXIF (<paramref name="exifWithoutTagMeansOne"/>), an EXIF block without the tag means 1 to
    /// them, so it counts as a declaration of 1 (unchanged from Phase 5); an XMP packet without the
    /// property declares nothing (XMP commonly carries only other properties).
    /// </summary>
    private sealed class Orientation(bool exifWithoutTagMeansOne = true)
    {
        private int? _exif;
        private int? _xmp;

        public void AddExif(int? value)
        {
            if (value is null && exifWithoutTagMeansOne) value = 1;
            if (value is null) return;
            if (_exif != null && _exif != value) throw Malformed();
            _exif = value;
        }

        public void AddXmp(int? value)
        {
            if (value is null) return;
            if (_xmp != null && _xmp != value) throw Malformed();
            _xmp = value;
        }

        public bool Declared => _exif != null || _xmp != null;

        /// <summary>EXIF and XMP must agree; XMP alone applies; nothing declared means 1.</summary>
        public int Value
        {
            get
            {
                if (_exif != null && _xmp != null && _exif != _xmp) throw Malformed();
                return _exif ?? _xmp ?? 1;
            }
        }
    }

    /// <summary>The Orientation tag of IFD0, or 1 when the tag is absent.</summary>
    public static int ReadOrientation(ReadOnlySpan<byte> tiff) => TryReadOrientation(tiff) ?? 1;

    /// <summary>
    /// The Orientation tag of IFD0 in a TIFF structure (the body of an EXIF block); null when the
    /// tag is absent. Only IFD0 is read and no offset is followed, so there is no loop.
    /// </summary>
    public static int? TryReadOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8) throw Malformed();
        bool little;
        if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I') little = true;
        else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M') little = false;
        else throw Malformed();
        if (U16(tiff, 2, little) != 42) throw Malformed();
        long ifd = U32(tiff, 4, little);
        if (ifd < 8 || ifd + 2 > tiff.Length) throw Malformed();
        int count = U16(tiff, (int)ifd, little);
        if (ifd + 2 + 12L * count > tiff.Length) throw Malformed();
        int? found = null;
        for (var i = 0; i < count; i++)
        {
            var entry = (int)ifd + 2 + 12 * i;
            if (U16(tiff, entry, little) != 0x0112) continue;
            if (found != null) throw Malformed();                              // tag repeated
            if (U16(tiff, entry + 2, little) != 3 || U32(tiff, entry + 4, little) != 1) throw Malformed();   // SHORT, count 1
            int value = U16(tiff, entry + 8, little);
            if (value is < 1 or > 8) throw Malformed();
            found = value;
        }
        return found;
    }

    private static int U16(ReadOnlySpan<byte> b, int at, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(at, 2)) : BinaryPrimitives.ReadUInt16BigEndian(b.Slice(at, 2));

    private static uint U32(ReadOnlySpan<byte> b, int at, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(at, 4)) : BinaryPrimitives.ReadUInt32BigEndian(b.Slice(at, 4));

    /// <summary>A big-endian TIFF structure whose IFD0 holds only Orientation = <paramref name="value"/>.</summary>
    public static byte[] OrientationOnlyTiff(int value)
    {
        if (value is < 1 or > 8) throw Malformed();
        var t = new byte[26];
        t[0] = (byte)'M'; t[1] = (byte)'M'; t[3] = 42;                         // header
        t[7] = 8;                                                            // IFD0 at offset 8
        t[9] = 1;                                                            // one entry
        t[10] = 0x01; t[11] = 0x12;                                          // tag Orientation
        t[13] = 3;                                                           // type SHORT
        t[17] = 1;                                                           // count 1
        t[19] = (byte)value;                                                 // value (left-justified SHORT)
        return t;                                                            // next IFD offset 0
    }

    private static bool StartsWith(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix) =>
        data.Length >= prefix.Length && data[..prefix.Length].SequenceEqual(prefix);

    /// <summary>
    /// Extended XMP (JPEG): one packet split over several APP1 segments, each carrying the
    /// packet's GUID, full length and offset. Reassembled only to read the orientation; the
    /// packet must be complete and its pieces must neither overlap nor leave gaps. Memory is
    /// bounded by the size of the file.
    /// </summary>
    private sealed class ExtendedXmp(long budget)
    {
        private readonly Dictionary<string, (byte[] Buffer, List<(long Offset, int Length)> Pieces)> _packets = [];
        private long _allocated;

        public void Add(ReadOnlySpan<byte> body)
        {
            if (body.Length < 40) throw Malformed();
            var guid = Encoding.ASCII.GetString(body[..32]);
            long full = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(32, 4));
            long offset = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(36, 4));
            var chunk = body[40..];
            if (!_packets.TryGetValue(guid, out var packet))
            {
                if (full == 0 || full > XmpOrientation.MaxPacketBytes || _allocated + full > budget) throw Malformed();
                _allocated += full;
                packet = (new byte[full], []);
                _packets[guid] = packet;
            }
            if (packet.Buffer.Length != full || offset + chunk.Length > full) throw Malformed();
            chunk.CopyTo(packet.Buffer.AsSpan((int)offset));
            packet.Pieces.Add((offset, chunk.Length));
        }

        public void ReportTo(Orientation orientation)
        {
            foreach (var (buffer, pieces) in _packets.Values)
            {
                long covered = 0;
                foreach (var (offset, length) in pieces.OrderBy(p => p.Offset))
                {
                    if (offset != covered) throw Malformed();                // gap or overlap
                    covered += length;
                }
                if (covered != buffer.Length) throw Malformed();             // incomplete
                orientation.AddXmp(XmpOrientation.Read(buffer));
            }
        }
    }

    // ── JPEG ────────────────────────────────────────────────────────────────

    private static ReadOnlySpan<byte> XmpSignature => "http://ns.adobe.com/xap/1.0/\0"u8;
    private static ReadOnlySpan<byte> ExtendedXmpSignature => "http://ns.adobe.com/xmp/extension/\0"u8;

    /// <summary>Markers that are followed by a length field. Restart and TEM markers belong inside a scan only.</summary>
    private static bool HasLength(byte marker) => marker is not (0x00 or 0x01 or 0xD8 or 0xD9 or (>= 0xD0 and <= 0xD7));

    private static bool IsFrameHeader(byte marker) =>
        marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);

    private static byte[] Jpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) throw Malformed();
        // Decoders apply only the metadata they meet before the first scan; a declaration after
        // a scan may not disagree with it (it would be read differently by different tools).
        var beforeScan = new Orientation();
        var afterScan = new Orientation(exifWithoutTagMeansOne: false);   // ignored by decoders: only explicit values count
        var extendedBefore = new ExtendedXmp(data.Length);
        var extendedAfter = new ExtendedXmp(data.Length);
        byte[]? jfif = null;
        var parts = new List<byte[]>();
        var pos = 2;
        bool sawFrame = false, sawScan = false;
        while (true)
        {
            if (pos + 2 > data.Length || data[pos] != 0xFF) throw Malformed();
            var marker = data[pos + 1];
            if (marker == 0xFF) { pos++; continue; }                         // fill byte (dropped)
            var start = pos;
            pos += 2;
            if (marker == 0xD9)                                              // EOI
            {
                if (pos != data.Length || !sawScan) throw Malformed();
                break;
            }
            if (!HasLength(marker)) throw Malformed();                       // SOI again, RSTn/TEM outside a scan, 0x00
            if (pos + 2 > data.Length) throw Malformed();
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (length < 2 || pos + length > data.Length) throw Malformed();
            var payload = data.Slice(pos + 2, length - 2);
            var end = pos + length;
            var orientation = sawScan ? afterScan : beforeScan;
            var extended = sawScan ? extendedAfter : extendedBefore;

            if (marker == 0xDA)                                              // SOS + entropy-coded data, verbatim
            {
                if (!sawFrame) throw Malformed();
                var p = end;
                while (true)
                {
                    if (p + 1 >= data.Length) throw Malformed();             // truncated scan
                    if (data[p] == 0xFF)
                    {
                        var next = data[p + 1];
                        // Stuffed 0xFF00 and restart markers are image data; 0xFF 0xFF is a fill byte.
                        if (next == 0x00 || next is >= 0xD0 and <= 0xD7 || next == 0xFF) { p += next == 0xFF ? 1 : 2; continue; }
                        break;                                               // a real marker follows
                    }
                    p++;
                }
                var stop = p;
                while (stop > end && data[stop - 1] == 0xFF) stop--;         // fill bytes before the marker
                parts.Add(data[start..stop].ToArray());
                pos = p;
                sawScan = true;
                continue;
            }
            pos = end;

            if (IsFrameHeader(marker))                                       // SOFn, verbatim
            {
                sawFrame = true;
                parts.Add(data[start..end].ToArray());
                continue;
            }
            switch (marker)
            {
                case 0xC4 or 0xCC or 0xDB or 0xDC or 0xDD or 0xDE or 0xDF:   // DHT, DAC, DQT, DNL, DRI, DHP, EXP: verbatim
                    parts.Add(data[start..end].ToArray());
                    break;
                case 0xE0:                                                   // APP0: JFIF without thumbnail; JFXX and others dropped
                    if (jfif == null && !sawScan && payload.Length >= 14 && StartsWith(payload, "JFIF\0"u8))
                        jfif = [0xFF, 0xE0, 0x00, 0x10, .. payload[..12], 0x00, 0x00];
                    break;
                case 0xE1:                                                   // APP1: orientation read, segment dropped
                    if (StartsWith(payload, "Exif\0"u8))
                    {
                        if (payload.Length < 6) throw Malformed();
                        orientation.AddExif(TryReadOrientation(payload[6..]));
                    }
                    else if (StartsWith(payload, XmpSignature))
                        orientation.AddXmp(XmpOrientation.Read(payload[XmpSignature.Length..]));
                    else if (StartsWith(payload, ExtendedXmpSignature))
                        extended.Add(payload[ExtendedXmpSignature.Length..]);
                    break;
                case 0xE2:                                                   // APP2: only ICC profile chunks kept
                    if (StartsWith(payload, "ICC_PROFILE\0"u8)) parts.Add(data[start..end].ToArray());
                    break;
                case 0xEE:                                                   // APP14 Adobe: colour transform for decoding
                    if (payload.Length >= 12 && StartsWith(payload, "Adobe"u8))
                        parts.Add([0xFF, 0xEE, 0x00, 0x0E, .. payload[..12]]);
                    break;
                case >= 0xE3 and <= 0xEF:                                    // other APPn (IPTC, MPF, vendor): dropped
                case 0xFE:                                                   // COM: dropped
                case >= 0xF0 and <= 0xFD:                                    // JPGn extensions: dropped
                    break;
                default:                                                     // reserved markers (0x02–0xBF, JPG 0xC8): unknown structure
                    throw Malformed();
            }
        }

        extendedBefore.ReportTo(beforeScan);
        extendedAfter.ReportTo(afterScan);
        var value = beforeScan.Value;
        if (afterScan.Declared && afterScan.Value != value) throw Malformed();

        var output = new MemoryStream(data.Length + 40);
        output.Write([0xFF, 0xD8]);
        if (jfif != null) output.Write(jfif);
        if (value != 1)
        {
            var tiff = OrientationOnlyTiff(value);
            var len = 2 + 6 + tiff.Length;
            output.Write([0xFF, 0xE1, (byte)(len >> 8), (byte)len]);
            output.Write("Exif\0\0"u8);
            output.Write(tiff);
        }
        foreach (var part in parts) output.Write(part);
        output.Write([0xFF, 0xD9]);
        return output.ToArray();
    }

    // ── PNG ─────────────────────────────────────────────────────────────────

    /// <summary>Chunks needed to render the image (critical, transparency, colour, APNG).</summary>
    private static readonly HashSet<string> PngAllowed =
    [
        "IHDR", "PLTE", "IDAT", "IEND",
        "tRNS", "gAMA", "cHRM", "sRGB", "iCCP", "sBIT", "bKGD", "pHYs", "cICP", "mDCv", "cLLI",
        "acTL", "fcTL", "fdAT",
    ];

    private static byte[] Png(ReadOnlySpan<byte> data)
    {
        var orientation = new Orientation();
        var parts = new List<byte[]>();
        var pos = 8;
        while (pos < data.Length)
        {
            if (pos + 12 > data.Length) throw Malformed();
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            if (length > int.MaxValue || pos + 12L + length > data.Length) throw Malformed();
            var type = Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
            var body = data.Slice(pos + 8, (int)length);
            var end = pos + 12 + (int)length;
            if (type == "eXIf") orientation.AddExif(TryReadOrientation(body));
            else if (type is "iTXt" or "zTXt" or "tEXt")
            {
                var xmp = PngXmp(type, body);
                if (xmp != null) orientation.AddXmp(XmpOrientation.Read(xmp));
            }
            else if (PngAllowed.Contains(type)) parts.Add(data[pos..end].ToArray());
            pos = end;
        }
        if (parts.Count == 0) throw Malformed();

        var value = orientation.Value;
        var output = new MemoryStream(data.Length + 40);
        output.Write(data[..8]);
        output.Write(parts[0]);                                              // IHDR (checked by the inspector)
        if (value != 1) output.Write(PngChunk("eXIf", OrientationOnlyTiff(value)));   // before IDAT
        for (var i = 1; i < parts.Count; i++) output.Write(parts[i]);
        return output.ToArray();
    }

    /// <summary>The XMP packet of a PNG text chunk with the XMP keyword, or null for any other text chunk.</summary>
    private static byte[]? PngXmp(string type, ReadOnlySpan<byte> body)
    {
        // Only the XMP keyword matters; any other text chunk (even a malformed one) is simply dropped, as before.
        var nul = body.IndexOf((byte)0);
        if (nul < 0 || !body[..nul].SequenceEqual("XML:com.adobe.xmp"u8)) return null;
        var rest = body[(nul + 1)..];
        switch (type)
        {
            case "tEXt":
                return rest.ToArray();
            case "zTXt":
                if (rest.Length < 1 || rest[0] != 0) throw Malformed();
                return Inflate(rest[1..]);
            default:                                                         // iTXt
                if (rest.Length < 2 || rest[0] > 1 || rest[1] != 0) throw Malformed();
                var compressed = rest[0] == 1;
                var text = rest[2..];
                for (var field = 0; field < 2; field++)                      // language tag, translated keyword
                {
                    var n = text.IndexOf((byte)0);
                    if (n < 0) throw Malformed();
                    text = text[(n + 1)..];
                }
                return compressed ? Inflate(text) : text.ToArray();
        }
    }

    /// <summary>zlib decompression with a hard output limit (no decompression bomb).</summary>
    private static byte[] Inflate(ReadOnlySpan<byte> compressed)
    {
        try
        {
            using var input = new ZLibStream(new MemoryStream(compressed.ToArray(), writable: false), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if (output.Length + read > XmpOrientation.MaxPacketBytes) throw Malformed();
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            throw Malformed();
        }
    }

    private static byte[] PngChunk(string type, byte[] body)
    {
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)body.Length);
        Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + body.Length), ImageInspector.Crc32(chunk.AsSpan(4, 4 + body.Length)));
        return chunk;
    }

    // ── GIF ─────────────────────────────────────────────────────────────────

    /// <summary>XMP in GIF ends with a 258-byte "magic trailer" (0x01, 0xFF … 0x00, then the terminator).</summary>
    private static readonly byte[] GifXmpTrailer = BuildGifXmpTrailer();

    private static byte[] BuildGifXmpTrailer()
    {
        var t = new byte[257];
        t[0] = 0x01;
        for (var i = 1; i < 257; i++) t[i] = (byte)(256 - i);              // 0xFF down to 0x00
        return t;
    }

    private static byte[] Gif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13) throw Malformed();
        var parts = new List<byte[]>();
        var header = 13;
        var packed = data[10];
        if ((packed & 0x80) != 0) header += 3 * (1 << ((packed & 0x07) + 1));
        if (header > data.Length) throw Malformed();
        parts.Add(data[..header].ToArray());                                 // header, screen descriptor, global colour table
        var pos = header;
        int? loop = null;
        int? pendingControl = null;                                          // index of a graphic-control block not yet used
        while (true)
        {
            if (pos >= data.Length) throw Malformed();
            var start = pos;
            var block = data[pos++];
            if (block == 0x3B)
            {
                if (pos != data.Length) throw Malformed();
                parts.Add([0x3B]);
                break;
            }
            if (block == 0x2C)                                               // image: descriptor, local table, LZW data verbatim
            {
                if (pos + 9 > data.Length) throw Malformed();
                var local = data[pos + 8];
                pos += 9;
                if ((local & 0x80) != 0) pos += 3 * (1 << ((local & 0x07) + 1));
                if (pos >= data.Length) throw Malformed();
                pos++;                                                       // LZW minimum code size
                pos = SkipSubBlocks(data, pos);
                parts.Add(data[start..pos].ToArray());
                pendingControl = null;
                continue;
            }
            if (block != 0x21 || pos >= data.Length) throw Malformed();
            var label = data[pos++];
            var subBlocks = pos;
            pos = SkipSubBlocks(data, pos);
            var first = FirstSubBlock(data, subBlocks);

            switch (label)
            {
                case 0xF9:                                                   // graphic control: delay, disposal, transparency
                    if (first.Length != 4) throw Malformed();
                    pendingControl = parts.Count;
                    parts.Add([0x21, 0xF9, 0x04, .. first, 0x00]);
                    break;
                case 0x01:                                                   // plain text: dropped, with the control block it consumed
                    if (pendingControl is int index) { parts.RemoveAt(index); pendingControl = null; }
                    break;
                case 0xFF when first.Length == 11:
                    var id = first;
                    if (id.SequenceEqual("NETSCAPE2.0"u8) || id.SequenceEqual("ANIMEXTS1.0"u8))
                    {
                        var count = LoopCount(data, subBlocks);
                        if (count is null) break;                            // no valid loop sub-block: ignored by decoders
                        if (loop is null)
                        {
                            loop = count;
                            parts.Add([0x21, 0xFF, 0x0B, .. id, 0x03, 0x01, (byte)count.Value, (byte)(count.Value >> 8), 0x00]);
                        }
                        else if (loop != count) throw Malformed();          // two different loop counts
                    }
                    else if (id.SequenceEqual("ICCRGBG1012"u8))
                        parts.Add(data[start..pos].ToArray());                // ICC profile (OD-79e)
                    else if (id.SequenceEqual("XMP DataXMP"u8))
                    {
                        // GIF has no place for an orientation: one other than 1 cannot be kept.
                        var xmp = GifXmp(data[(subBlocks + 12)..pos]);
                        if (XmpOrientation.Read(xmp) is int value && value != 1) throw Malformed();
                    }
                    break;                                                   // XMP, IPTC and other applications dropped
                default:                                                     // comment and unknown extensions dropped
                    break;
            }
        }

        var output = new MemoryStream(data.Length);
        foreach (var part in parts) output.Write(part);
        return output.ToArray();
    }

    /// <summary>The raw XMP bytes of a GIF XMP extension: everything before the magic trailer.</summary>
    private static ReadOnlySpan<byte> GifXmp(ReadOnlySpan<byte> region)
    {
        var at = region.LastIndexOf(GifXmpTrailer);
        if (at < 0) throw Malformed();
        return region[..at];
    }

    private static int SkipSubBlocks(ReadOnlySpan<byte> data, int pos)
    {
        while (true)
        {
            if (pos >= data.Length) throw Malformed();
            var size = data[pos++];
            if (size == 0) return pos;
            pos += size;
            if (pos > data.Length) throw Malformed();
        }
    }

    private static ReadOnlySpan<byte> FirstSubBlock(ReadOnlySpan<byte> data, int pos)
    {
        var size = data[pos];
        return data.Slice(pos + 1, size);                                    // bounds proven by SkipSubBlocks
    }

    private static int? LoopCount(ReadOnlySpan<byte> data, int pos)
    {
        pos += 1 + data[pos];                                                // skip the identifier sub-block
        while (data[pos] != 0)
        {
            var size = data[pos];
            if (size == 3 && data[pos + 1] == 0x01)
                return data[pos + 2] | data[pos + 3] << 8;
            pos += 1 + size;
        }
        return null;
    }

    // ── WebP ────────────────────────────────────────────────────────────────

    private static readonly HashSet<string> WebpAllowed = ["VP8X", "ICCP", "ANIM", "ANMF", "ALPH", "VP8 ", "VP8L"];

    private static byte[] Webp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20) throw Malformed();
        var orientation = new Orientation();
        var chunks = new List<byte[]>();
        var extended = data.Slice(12, 4).SequenceEqual("VP8X"u8);
        var pos = 12;
        while (pos < data.Length)
        {
            if (pos + 8 > data.Length) throw Malformed();
            var fourCc = Encoding.ASCII.GetString(data.Slice(pos, 4));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            var padded = size + (size & 1);
            if (pos + 8L + padded > data.Length) throw Malformed();
            var body = data.Slice(pos + 8, (int)size);

            if (fourCc == "EXIF") orientation.AddExif(TryReadOrientation(StartsWith(body, "Exif\0\0"u8) ? body[6..] : body));
            else if (fourCc == "XMP ") orientation.AddXmp(XmpOrientation.Read(body));
            else if (fourCc == "ANMF") chunks.Add(WebpChunk("ANMF", AnimationFrame(body)));
            else if (WebpAllowed.Contains(fourCc) && (extended || fourCc is "VP8 " or "VP8L"))
                chunks.Add(WebpChunk(fourCc, body.ToArray()));
            pos += 8 + (int)padded;                                          // unknown chunks dropped
        }

        var value = orientation.Value;
        if (!extended)
        {
            // The simple format has no place for metadata; an orientation there would be lost.
            if (value != 1) throw Malformed();
        }
        else
        {
            var vp8x = chunks[0];                                            // the inspector requires VP8X first
            vp8x[8] = (byte)(vp8x[8] & ~0x0C);                               // clear EXIF (0x08) and XMP (0x04) flags
            if (value != 1)
            {
                vp8x[8] |= 0x08;
                chunks.Add(WebpChunk("EXIF", OrientationOnlyTiff(value)));   // after the image data
            }
        }

        long total = 4;
        foreach (var c in chunks) total += c.Length;
        if (total > uint.MaxValue) throw Malformed();
        var output = new MemoryStream((int)Math.Min(total + 8, int.MaxValue));
        output.Write("RIFF"u8);
        var riffSize = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(riffSize, (uint)total);
        output.Write(riffSize);
        output.Write("WEBP"u8);
        foreach (var c in chunks) output.Write(c);
        return output.ToArray();
    }

    /// <summary>ANMF payload: the 16-byte frame header, then only ALPH and VP8/VP8L sub-chunks.</summary>
    private static byte[] AnimationFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 16) throw Malformed();
        var output = new MemoryStream(frame.Length + 1);
        output.Write(frame[..16]);
        var pos = 16;
        while (pos < frame.Length)
        {
            if (pos + 8 > frame.Length) throw Malformed();
            var fourCc = Encoding.ASCII.GetString(frame.Slice(pos, 4));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(pos + 4, 4));
            if (pos + 8L + size > frame.Length) throw Malformed();
            if (fourCc is "ALPH" or "VP8 " or "VP8L") output.Write(WebpChunk(fourCc, frame.Slice(pos + 8, (int)size).ToArray()));
            var padded = size + (size & 1);
            pos += 8 + (int)Math.Min(padded, (long)frame.Length - pos - 8);
        }
        return output.ToArray();
    }

    private static byte[] WebpChunk(string fourCc, byte[] body)
    {
        var chunk = new byte[8 + body.Length + (body.Length & 1)];
        Encoding.ASCII.GetBytes(fourCc, chunk);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)body.Length);
        body.CopyTo(chunk, 8);
        return chunk;
    }
}
