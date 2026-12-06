using System.Buffers.Binary;

namespace MIO.Infrastructure.Media;

public sealed record ImageInfo(string Format, string ContentType, string Extension, int Width, int Height, int Frames);

/// <summary>
/// Checks that a file really is a complete PNG, JPEG, WebP or GIF image by walking its
/// structure (signature, chunk/segment/block lengths, checksums where the format has them,
/// mandatory end marker, no trailing bytes). It never decodes pixels, so a crafted file
/// cannot make the server allocate decoded image memory. Dimensions and frame counts are
/// read from the headers and checked against MediaOptions limits.
///
/// Anything else — SVG, HTML, scripts, archives, executables, truncated or malformed
/// files — is refused. The result's content type and extension come from the detected
/// format only.
/// </summary>
public static class ImageInspector
{
    public sealed class InvalidImageException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    public static ImageInfo Inspect(ReadOnlySpan<byte> data, MediaOptions limits)
    {
        if (data.Length == 0)
            throw new InvalidImageException("FILE_EMPTY", "The file is empty.");

        // Limits are enforced while the structure is walked: the first header, frame or running
        // total that exceeds a limit stops the inspection. Nothing is ever decoded.
        var budget = new Budget(limits);
        if (data.Length >= 8 && data[..8].SequenceEqual(PngSignature))
            return InspectPng(data, budget);
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return InspectJpeg(data, budget);
        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
            return InspectGif(data, budget);
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
            return InspectWebp(data, budget);
        throw new InvalidImageException("UNSUPPORTED_MEDIA_TYPE", "Only PNG, JPEG, WebP and GIF images are accepted.");
    }

    /// <summary>
    /// Running resource account for one file (OD-73). Every frame a decoder would produce is
    /// charged at least the full canvas, because animation frames are composited onto it.
    /// </summary>
    /// <summary>
    /// Overflow safety: every value comes from an unsigned field of at most 32 bits and is held
    /// in a long. A product is formed only after its factors were bounded — width and height
    /// each ≤ 65535 (validated configuration) before width × height (≤ 2³²); frames ≤ 10000
    /// before frames × canvas (≤ 10⁴ × 10⁹); the running total grows by ≤ 10⁹ per frame for at
    /// most 10000 frames. No intermediate value can exceed about 10¹³, far below long.MaxValue.
    /// </summary>
    private sealed class Budget(MediaOptions limits)
    {
        private long _canvasPixels;
        private long _total;
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Frames { get; private set; }

        public void Canvas(long width, long height)
        {
            if (width < 1 || height < 1) throw Malformed();
            CheckSize(width, height);
            Width = (int)width;
            Height = (int)height;
            _canvasPixels = width * height;
        }

        /// <summary>A frame count announced in a header, checked before any frame is walked.</summary>
        public void Announce(long frames)
        {
            if (frames < 1) throw Malformed();
            if (frames > limits.MaxAnimationFrames) throw TooManyFrames();
            if (frames * _canvasPixels > limits.MaxAnimationTotalPixels) throw TooMuchInTotal();
        }

        public void Frame(long width, long height)
        {
            if (width < 1 || height < 1) throw Malformed();
            CheckSize(width, height);
            if (++Frames > limits.MaxAnimationFrames) throw TooManyFrames();
            _total += Math.Max(_canvasPixels, width * height);
            if (_total > limits.MaxAnimationTotalPixels) throw TooMuchInTotal();
        }

        public void CheckSize(long width, long height)
        {
            if (width > limits.MaxImageWidth || height > limits.MaxImageHeight || width * height > limits.MaxImagePixels)
                throw new InvalidImageException("IMAGE_DIMENSIONS_TOO_LARGE", "The image dimensions are too large.");
        }

        private static InvalidImageException TooManyFrames() =>
            new("IMAGE_DIMENSIONS_TOO_LARGE", "The animation has too many frames.");

        private static InvalidImageException TooMuchInTotal() =>
            new("IMAGE_DIMENSIONS_TOO_LARGE", "The animation is too large in total.");
    }

    /// <summary>Extensions accepted for each detected format (comparison is case-insensitive).</summary>
    public static bool ExtensionMatches(string format, string? extension)
    {
        var ext = (extension ?? string.Empty).ToLowerInvariant();
        return format switch
        {
            "png" => ext == ".png",
            "jpeg" => ext is ".jpg" or ".jpeg",
            "gif" => ext == ".gif",
            "webp" => ext == ".webp",
            _ => false,
        };
    }

    /// <summary>A declared content type is acceptable when absent/generic or equal to the detected one.</summary>
    public static bool ContentTypeMatches(ImageInfo info, string? declared)
    {
        if (string.IsNullOrWhiteSpace(declared)) return true;
        var d = declared.Split(';')[0].Trim().ToLowerInvariant();
        if (d is "application/octet-stream") return true;
        return d == info.ContentType || (info.Format == "jpeg" && d is "image/jpg" or "image/pjpeg");
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static InvalidImageException Malformed() =>
        new("INVALID_IMAGE", "The file is not a complete, valid image.");

    // ── PNG ─────────────────────────────────────────────────────────────────
    private static ImageInfo InspectPng(ReadOnlySpan<byte> data, Budget budget)
    {
        var pos = 8;
        bool first = true, sawData = false, sawEnd = false;
        long announced = 0;                                      // acTL num_frames; 0 = not animated
        while (pos < data.Length)
        {
            if (sawEnd) throw Malformed();                      // bytes after IEND
            if (pos + 12 > data.Length) throw Malformed();
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            if (length > int.MaxValue || pos + 12 + (long)length > data.Length) throw Malformed();
            var type = data.Slice(pos + 4, 4);
            var body = data.Slice(pos + 8, (int)length);
            var crc = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 8 + (int)length, 4));
            if (Crc32(data.Slice(pos + 4, 4 + (int)length)) != crc) throw Malformed();

            if (first)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13) throw Malformed();
                budget.Canvas(BinaryPrimitives.ReadUInt32BigEndian(body[..4]), BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4)));
                first = false;
            }
            else if (type.SequenceEqual("IDAT"u8)) sawData = true;
            else if (type.SequenceEqual("acTL"u8))
            {
                // APNG: one acTL, before the image data; its frame count is checked up front.
                if (length != 8 || announced != 0 || sawData) throw Malformed();
                announced = BinaryPrimitives.ReadUInt32BigEndian(body[..4]);
                budget.Announce(announced);
            }
            else if (type.SequenceEqual("fcTL"u8))
            {
                if (announced == 0 || length != 26) throw Malformed();
                long w = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                long h = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(8, 4));
                long x = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12, 4));
                long y = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4));
                if (x + w > budget.Width || y + h > budget.Height) throw Malformed();   // frame must lie inside the canvas
                budget.Frame(w, h);
            }
            else if (type.SequenceEqual("IEND"u8)) sawEnd = true;

            pos += 12 + (int)length;
        }
        if (first || !sawData || !sawEnd) throw Malformed();
        if (announced == 0) budget.Frame(budget.Width, budget.Height);
        else if (budget.Frames != announced) throw Malformed();  // declared and actual frame counts differ
        return new ImageInfo("png", "image/png", ".png", budget.Width, budget.Height, budget.Frames);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    internal static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    // ── JPEG ────────────────────────────────────────────────────────────────
    private static ImageInfo InspectJpeg(ReadOnlySpan<byte> data, Budget budget)
    {
        var pos = 2;
        var sawFrame = false;
        while (true)
        {
            if (pos + 2 > data.Length) throw Malformed();
            if (data[pos] != 0xFF) throw Malformed();
            var marker = data[pos + 1];
            if (marker == 0xFF) { pos++; continue; }            // fill byte
            pos += 2;
            if (marker == 0xD9)                                  // EOI
            {
                if (!sawFrame || pos != data.Length) throw Malformed();
                break;
            }
            if (marker is >= 0xD0 and <= 0xD7 || marker == 0x01) continue;   // no length
            if (marker is 0x00 or 0xD8) throw Malformed();
            if (pos + 2 > data.Length) throw Malformed();
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (length < 2 || pos + length > data.Length) throw Malformed();

            if (marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF))
            {
                // Exactly one frame header; a height of 0 (defined later by DNL) is refused.
                if (length < 7 || sawFrame) throw Malformed();
                var height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 5, 2));
                budget.Canvas(width, height);
                budget.Frame(width, height);
                sawFrame = true;
            }
            pos += length;

            if (marker == 0xDA)                                  // SOS: skip entropy-coded data
            {
                if (!sawFrame) throw Malformed();
                while (true)
                {
                    if (pos + 1 >= data.Length) throw Malformed();
                    if (data[pos] == 0xFF)
                    {
                        var next = data[pos + 1];
                        if (next == 0x00 || next is >= 0xD0 and <= 0xD7 || next == 0xFF) { pos += next == 0xFF ? 1 : 2; continue; }
                        break;                                   // a real marker follows
                    }
                    pos++;
                }
            }
        }
        return new ImageInfo("jpeg", "image/jpeg", ".jpg", budget.Width, budget.Height, 1);
    }

    // ── GIF ─────────────────────────────────────────────────────────────────
    private static ImageInfo InspectGif(ReadOnlySpan<byte> data, Budget budget)
    {
        if (data.Length < 13) throw Malformed();
        budget.Canvas(BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2)), BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2)));
        var packed = data[10];
        var pos = 13;
        if ((packed & 0x80) != 0) pos += 3 * (1 << ((packed & 0x07) + 1));
        while (true)
        {
            if (pos >= data.Length) throw Malformed();
            var block = data[pos++];
            if (block == 0x3B)                                   // trailer
            {
                if (pos != data.Length || budget.Frames == 0) throw Malformed();
                break;
            }
            if (block == 0x21)                                   // extension
            {
                if (pos >= data.Length) throw Malformed();
                pos++;                                           // label
                pos = SkipSubBlocks(data, pos);
            }
            else if (block == 0x2C)                              // image descriptor
            {
                if (pos + 9 > data.Length) throw Malformed();
                int fw = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 4, 2));
                int fh = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 6, 2));
                budget.Frame(fw, fh);                            // checked before the frame data is walked
                var local = data[pos + 8];
                pos += 9;
                if ((local & 0x80) != 0) pos += 3 * (1 << ((local & 0x07) + 1));
                if (pos >= data.Length) throw Malformed();
                var minCode = data[pos++];
                if (minCode is < 2 or > 11) throw Malformed();
                pos = SkipSubBlocks(data, pos);
            }
            else throw Malformed();
        }
        return new ImageInfo("gif", "image/gif", ".gif", budget.Width, budget.Height, budget.Frames);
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

    // ── WebP ────────────────────────────────────────────────────────────────
    private static ImageInfo InspectWebp(ReadOnlySpan<byte> data, Budget budget)
    {
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        if (riffSize + 8L != data.Length) throw Malformed();
        var pos = 12;
        var firstChunk = true;
        bool extended = false, animated = false, sawImage = false;
        while (pos < data.Length)
        {
            if (pos + 8 > data.Length) throw Malformed();
            var fourCc = data.Slice(pos, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            var padded = size + (size & 1);
            if (pos + 8L + padded > data.Length) throw Malformed();
            var body = data.Slice(pos + 8, (int)size);

            if (fourCc.SequenceEqual("VP8X"u8))
            {
                if (!firstChunk || size < 10) throw Malformed();
                extended = true;
                animated = (body[0] & 0x02) != 0;
                budget.Canvas(1 + Read24(body, 4), 1 + Read24(body, 7));
            }
            else if (IsBitstream(fourCc))
            {
                // A still image: the only bitstream, and (in the extended format) exactly the canvas size.
                if (animated || sawImage) throw Malformed();
                var (w, h) = BitstreamSize(fourCc, body);
                budget.CheckSize(w, h);                          // the bitstream is what a decoder allocates
                if (firstChunk) budget.Canvas(w, h);
                else if (!extended || w != budget.Width || h != budget.Height) throw Malformed();
                budget.Frame(w, h);
                sawImage = true;
            }
            else if (fourCc.SequenceEqual("ANMF"u8))
            {
                if (!animated || size < 16) throw Malformed();
                long x = 2L * Read24(body, 0), y = 2L * Read24(body, 3);
                long w = 1 + Read24(body, 6), h = 1 + Read24(body, 9);
                if (x + w > budget.Width || y + h > budget.Height) throw Malformed();   // frame must lie inside the canvas
                budget.Frame(w, h);                              // checked before the frame's bitstream is read
                var (bw, bh) = FrameBitstreamSize(body[16..]);
                budget.CheckSize(bw, bh);
                if (bw != w || bh != h) throw Malformed();       // bitstream must match the declared frame size
                sawImage = true;
            }
            else if (firstChunk) throw Malformed();

            firstChunk = false;
            pos += 8 + (int)padded;
        }
        if (!sawImage) throw Malformed();
        return new ImageInfo("webp", "image/webp", ".webp", budget.Width, budget.Height, budget.Frames);
    }

    private static int Read24(ReadOnlySpan<byte> b, int at) => b[at] | b[at + 1] << 8 | b[at + 2] << 16;

    private static bool IsBitstream(ReadOnlySpan<byte> fourCc) => fourCc.SequenceEqual("VP8 "u8) || fourCc.SequenceEqual("VP8L"u8);

    private static (int Width, int Height) BitstreamSize(ReadOnlySpan<byte> fourCc, ReadOnlySpan<byte> body)
    {
        if (fourCc.SequenceEqual("VP8 "u8))
        {
            if (body.Length < 10 || body[3] != 0x9D || body[4] != 0x01 || body[5] != 0x2A) throw Malformed();
            return (BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(6, 2)) & 0x3FFF,
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(8, 2)) & 0x3FFF);
        }
        if (body.Length < 5 || body[0] != 0x2F) throw Malformed();
        var bits = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(1, 4));
        return (1 + (int)(bits & 0x3FFF), 1 + (int)((bits >> 14) & 0x3FFF));
    }

    /// <summary>The frame data of an ANMF chunk: exactly one VP8/VP8L bitstream (ALPH and unknown chunks are skipped).</summary>
    private static (int Width, int Height) FrameBitstreamSize(ReadOnlySpan<byte> frame)
    {
        var pos = 0;
        (int, int)? found = null;
        while (pos < frame.Length)
        {
            if (pos + 8 > frame.Length) throw Malformed();
            var fourCc = frame.Slice(pos, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(pos + 4, 4));
            var padded = size + (size & 1);
            if (pos + 8L + size > frame.Length) throw Malformed();
            if (IsBitstream(fourCc))
            {
                if (found is not null) throw Malformed();
                found = BitstreamSize(fourCc, frame.Slice(pos + 8, (int)size));
            }
            pos += 8 + (int)Math.Min(padded, (long)frame.Length - pos - 8);
        }
        return found ?? throw Malformed();
    }
}
