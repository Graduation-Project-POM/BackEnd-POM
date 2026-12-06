using System.Buffers.Binary;

namespace MIO.Infrastructure.Media;

/// <summary>
/// OD-79a: structural metadata removal for an image that <see cref="ImageInspector"/> has
/// already accepted. Nothing is decoded or re-encoded: the container is rebuilt from an
/// allowlist of the parts a decoder needs, and every compressed pixel payload (JPEG entropy
/// data, PNG IDAT/fdAT, GIF LZW data, WebP VP8/VP8L/ALPH) is copied byte for byte.
///
/// <para><b>Removed</b> — JPEG: every APP segment except JFIF (rebuilt without its thumbnail),
/// ICC_PROFILE and Adobe (rebuilt to its fixed 12 bytes), every COM segment and the reserved
/// JPGn markers; that removes EXIF (GPS, device, thumbnails, user comments), XMP and extended
/// XMP, Photoshop/IPTC, MPF and every vendor segment. PNG: every chunk outside the rendering
/// allowlist, notably tEXt, zTXt, iTXt, eXIf, tIME and private chunks. WebP: EXIF, XMP and
/// unknown chunks, also inside animation frames; the VP8X EXIF/XMP flags are updated. GIF:
/// comment, plain-text and application extensions other than the looping extension (rebuilt
/// to its loop count only) and the ICC profile extension; graphic-control extensions are
/// rebuilt to their fixed four bytes.</para>
///
/// <para><b>Kept</b> — ICC profiles (OD-79e), transparency, colour and gamma information,
/// animation control (timing, disposal, blending, frame order, loop count) and pixel data.</para>
///
/// <para><b>Orientation</b> — the EXIF Orientation value (tag 0x0112 in IFD0) of the original
/// is read and, when it is not 1, written back as a newly built EXIF block containing nothing
/// but that one tag (26 bytes: no GPS, no device data, no thumbnail). A malformed EXIF header,
/// an out-of-range or wrongly typed orientation, or two different orientations in one file is
/// refused rather than guessed: the value is never silently reset to 1.</para>
///
/// The output is always smaller than or equal to the input plus one minimal EXIF block, and
/// the work is a single linear pass. Callers must re-inspect the result.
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

    /// <summary>Collects the orientation found in each metadata block; different values are refused.</summary>
    private sealed class Orientation
    {
        private int? _value;
        public void Add(int value)
        {
            if (_value != null && _value != value) throw Malformed();
            _value = value;
        }
        public int Value => _value ?? 1;
    }

    /// <summary>
    /// The Orientation tag of IFD0 in a TIFF structure (the body of an EXIF block); 1 when the
    /// tag is absent. Only IFD0 is read and no offset is followed, so there is no loop.
    /// </summary>
    public static int ReadOrientation(ReadOnlySpan<byte> tiff)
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
        return found ?? 1;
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

    // ── JPEG ────────────────────────────────────────────────────────────────

    private static byte[] Jpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) throw Malformed();
        var orientation = new Orientation();
        byte[]? jfif = null;
        var parts = new List<byte[]>();
        var pos = 2;
        while (true)
        {
            if (pos + 2 > data.Length || data[pos] != 0xFF) throw Malformed();
            var marker = data[pos + 1];
            if (marker == 0xFF) { pos++; continue; }                         // fill byte (dropped)
            var start = pos;
            pos += 2;
            if (marker == 0xD9)                                              // EOI
            {
                if (pos != data.Length) throw Malformed();
                break;
            }
            if (marker is >= 0xD0 and <= 0xD7 || marker == 0x01) { parts.Add(data.Slice(start, 2).ToArray()); continue; }
            if (marker is 0x00 or 0xD8) throw Malformed();
            if (pos + 2 > data.Length) throw Malformed();
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (length < 2 || pos + length > data.Length) throw Malformed();
            var payload = data.Slice(pos + 2, length - 2);
            var end = pos + length;

            if (marker == 0xDA)                                              // SOS + entropy-coded data, verbatim
            {
                var p = end;
                while (true)
                {
                    if (p + 1 >= data.Length) throw Malformed();
                    if (data[p] == 0xFF)
                    {
                        var next = data[p + 1];
                        if (next == 0x00 || next is >= 0xD0 and <= 0xD7 || next == 0xFF) { p += next == 0xFF ? 1 : 2; continue; }
                        break;
                    }
                    p++;
                }
                parts.Add(data[start..p].ToArray());
                pos = p;
                continue;
            }
            pos = end;

            switch (marker)
            {
                case 0xE0:                                                   // APP0: JFIF without thumbnail; JFXX and others dropped
                    if (jfif == null && payload.Length >= 14 && StartsWith(payload, "JFIF\0"u8))
                        jfif = [0xFF, 0xE0, 0x00, 0x10, .. payload[..12], 0x00, 0x00];
                    break;
                case 0xE1:                                                   // APP1: EXIF (orientation read) and XMP dropped
                    if (StartsWith(payload, "Exif\0"u8))
                    {
                        if (payload.Length < 6) throw Malformed();
                        orientation.Add(ReadOrientation(payload[6..]));
                    }
                    break;
                case 0xE2:                                                   // APP2: only ICC profile chunks kept
                    if (StartsWith(payload, "ICC_PROFILE\0"u8)) parts.Add(data[start..end].ToArray());
                    break;
                case 0xEE:                                                   // APP14 Adobe: colour transform for decoding
                    if (payload.Length >= 12 && StartsWith(payload, "Adobe"u8))
                        parts.Add([0xFF, 0xEE, 0x00, 0x0E, .. payload[..12]]);
                    break;
                case >= 0xE3 and <= 0xEF:                                    // other APPn: dropped
                case 0xFE:                                                   // COM: dropped
                case >= 0xF0 and <= 0xFD:                                    // JPGn (reserved): dropped
                    break;
                default:                                                     // DQT, DHT, SOFn, DRI, DAC, … verbatim
                    parts.Add(data[start..end].ToArray());
                    break;
            }
        }

        var output = new MemoryStream(data.Length + 40);
        output.Write([0xFF, 0xD8]);
        if (jfif != null) output.Write(jfif);
        if (orientation.Value != 1)
        {
            var tiff = OrientationOnlyTiff(orientation.Value);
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
            var type = System.Text.Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
            var end = pos + 12 + (int)length;
            if (type == "eXIf") orientation.Add(ReadOrientation(data.Slice(pos + 8, (int)length)));
            else if (PngAllowed.Contains(type)) parts.Add(data[pos..end].ToArray());
            pos = end;
        }
        if (parts.Count == 0) throw Malformed();

        var output = new MemoryStream(data.Length + 40);
        output.Write(data[..8]);
        output.Write(parts[0]);                                              // IHDR (checked by the inspector)
        if (orientation.Value != 1) output.Write(PngChunk("eXIf", OrientationOnlyTiff(orientation.Value)));   // before IDAT
        for (var i = 1; i < parts.Count; i++) output.Write(parts[i]);
        return output.ToArray();
    }

    private static byte[] PngChunk(string type, byte[] body)
    {
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)body.Length);
        System.Text.Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + body.Length), ImageInspector.Crc32(chunk.AsSpan(4, 4 + body.Length)));
        return chunk;
    }

    // ── GIF ─────────────────────────────────────────────────────────────────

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
                    break;                                                   // XMP, IPTC and other applications dropped
                default:                                                     // comment and unknown extensions dropped
                    break;
            }
        }

        var output = new MemoryStream(data.Length);
        foreach (var part in parts) output.Write(part);
        return output.ToArray();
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
            var fourCc = System.Text.Encoding.ASCII.GetString(data.Slice(pos, 4));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            var padded = size + (size & 1);
            if (pos + 8L + padded > data.Length) throw Malformed();
            var body = data.Slice(pos + 8, (int)size);

            if (fourCc == "EXIF") orientation.Add(ReadOrientation(StartsWith(body, "Exif\0\0"u8) ? body[6..] : body));
            else if (fourCc == "ANMF") chunks.Add(WebpChunk("ANMF", AnimationFrame(body)));
            else if (WebpAllowed.Contains(fourCc) && (extended || fourCc is "VP8 " or "VP8L"))
                chunks.Add(WebpChunk(fourCc, body.ToArray()));
            pos += 8 + (int)padded;                                          // XMP and unknown chunks dropped
        }

        if (!extended)
        {
            // The simple format has no place for metadata; an orientation there would be lost.
            if (orientation.Value != 1) throw Malformed();
        }
        else
        {
            var vp8x = chunks[0];                                            // the inspector requires VP8X first
            vp8x[8] = (byte)(vp8x[8] & ~0x0C);                               // clear EXIF (0x08) and XMP (0x04) flags
            if (orientation.Value != 1)
            {
                vp8x[8] |= 0x08;
                chunks.Add(WebpChunk("EXIF", OrientationOnlyTiff(orientation.Value)));   // after the image data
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
            var fourCc = System.Text.Encoding.ASCII.GetString(frame.Slice(pos, 4));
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
        System.Text.Encoding.ASCII.GetBytes(fourCc, chunk);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)body.Length);
        body.CopyTo(chunk, 8);
        return chunk;
    }
}
