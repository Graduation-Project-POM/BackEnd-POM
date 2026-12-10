# Image fixtures (P5-Fix)

Small synthetic images produced by a real encoder (Pillow 10.4.0 / libjpeg-turbo, libpng,
libwebp) with `generate_fixtures.py`. They are used by `Phase5CorrectiveImageTests.cs` and
`Phase5CorrectiveUploadTests.cs` so that the
JPEG tests run on genuine encoder output (baseline, progressive with 10 scans, restart
intervals, byte stuffing) and not only on hand-built marker sequences.

Every picture is 64 x 48 with four coloured quadrants (red top-left, green top-right, blue
bottom-left, white bottom-right), so a rotation or a mirror is visible.

All metadata is invented: camera "FixtureCam", author "Fixture Author", GPS 0°30' N 0°30' E
(open sea). No real person, place, device or photograph is involved.

| File | Content |
|---|---|
| baseline.jpg | baseline JPEG, one scan, JFIF only |
| progressive.jpg | progressive JPEG, 10 scans |
| restart.jpg | baseline JPEG with restart markers |
| progressive_restart.jpg | progressive JPEG with restart markers |
| camera_exif_orientation6.jpg | EXIF: make, model, date, GPS, orientation 6 |
| camera_exif_progressive.jpg | progressive JPEG, EXIF with GPS, orientation 3 |
| png_xmp_only.png | compressed iTXt XMP (tiff:Orientation 8), tEXt author |
| png_exif6.png | eXIf with GPS, orientation 6 |
| webp_xmp_only.webp | extended WebP, XMP chunk (tiff:Orientation 8) |
| webp_exif_xmp.webp | extended WebP, EXIF orientation 6 and XMP orientation 8 (conflict) |
| webp_simple.webp | simple lossy WebP, no metadata |

Regenerate (development only; Pillow is not a dependency of the application or of the tests):

    python -I generate_fixtures.py .

Regenerating may produce different bytes with another Pillow/libjpeg version; the tests derive
their expectations from the files themselves (scan bytes, positions), not from fixed sizes.
