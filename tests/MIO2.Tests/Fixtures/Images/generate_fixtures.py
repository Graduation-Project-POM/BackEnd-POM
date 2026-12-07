"""Regenerates the synthetic image fixtures used by Phase5CorrectiveImageTests.

Development-time tool only (Pillow); it is not a dependency of the application or of the
test project, which read the committed files. Every image is a synthetic 64 x 48 picture with
four coloured quadrants (red top-left, green top-right, blue bottom-left, white bottom-right),
so that a rotation or mirror is visible. The metadata values are invented: the GPS position is
0.5 N / 0.5 E (open sea) and the camera is "FixtureCam". No real person, place or device.

    python -I generate_fixtures.py <output directory>
"""
import sys
from pathlib import Path
from PIL import Image
from PIL.PngImagePlugin import PngInfo

out = Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=True)


def picture():
    img = Image.new("RGB", (64, 48), "white")
    for x in range(64):
        for y in range(48):
            if x < 32 and y < 24:
                img.putpixel((x, y), (220, 20, 20))
            elif y < 24:
                img.putpixel((x, y), (20, 200, 20))
            elif x < 32:
                img.putpixel((x, y), (20, 20, 220))
    return img


def exif(orientation=None):
    e = Image.Exif()
    e[0x010F] = "FixtureCam"            # Make
    e[0x0110] = "FixtureCam Model 1"    # Model
    e[0x0132] = "2026:01:01 00:00:00"   # DateTime
    if orientation is not None:
        e[0x0112] = orientation
    gps = e.get_ifd(0x8825)
    gps[1] = "N"
    gps[2] = (0.0, 30.0, 0.0)
    gps[3] = "E"
    gps[4] = (0.0, 30.0, 0.0)
    return e


img = picture()
img.save(out / "baseline.jpg", quality=92)
img.save(out / "progressive.jpg", quality=92, progressive=True)
img.save(out / "restart.jpg", quality=92, restart_marker_blocks=2)
img.save(out / "progressive_restart.jpg", quality=92, progressive=True, restart_marker_rows=1)
img.save(out / "camera_exif_orientation6.jpg", quality=92, exif=exif(6).tobytes())
img.save(out / "camera_exif_progressive.jpg", quality=92, progressive=True, exif=exif(3).tobytes())

xmp = (b'<?xpacket begin="\xef\xbb\xbf" id="W5M0MpCehiHzreSzNTczkc9d"?>'
       b'<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">'
       b'<rdf:Description rdf:about="" xmlns:tiff="http://ns.adobe.com/tiff/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/"'
       b' tiff:Orientation="8" tiff:Make="FixtureCam"><dc:creator><rdf:Seq><rdf:li>Fixture Author</rdf:li></rdf:Seq></dc:creator>'
       b'</rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end="w"?>')

img.save(out / "webp_exif_xmp.webp", quality=90, exif=exif(6).tobytes(), xmp=xmp)
img.save(out / "webp_xmp_only.webp", quality=90, xmp=xmp)
img.save(out / "webp_simple.webp", quality=90)

info = PngInfo()
info.add_itxt("XML:com.adobe.xmp", xmp.decode("utf-8"), zip=True)
info.add_text("Author", "Fixture Author")
img.save(out / "png_xmp_only.png", pnginfo=info)
img.save(out / "png_exif6.png", exif=exif(6).tobytes())
print("ok")
