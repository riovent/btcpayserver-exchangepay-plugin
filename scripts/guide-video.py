#!/usr/bin/env python3
"""Makes the video of the user guide from its storyboard and the guide's pictures.

docs/guide/_data/video.yml lists the slides: a title, a text and mostly one of the guide's
pictures. This script draws every slide (the words are laid out with BTCPay Server's fonts, taken
from the submodule), lets a picture that is taller than its window glide through it, joins the
slides with short fades and writes two files into docs/guide/assets/video: the video (MP4, H.264,
1920x1080, no sound) and its poster picture.

    python3 scripts/guide-video.py
    python3 scripts/guide-video.py --stills /tmp/slides     # every slide as a picture, to look at

Needs: Python 3 with weasyprint, pyyaml and pillow, pdftoppm (poppler) and ffmpeg with libx264.
The pictures have to be there first: scripts/guide-pictures.py makes them.
"""
import argparse
import html
import subprocess
import sys
import tempfile
from pathlib import Path

import yaml
from PIL import Image, ImageChops
from weasyprint import HTML

REPO = Path(__file__).resolve().parent.parent
GUIDE = REPO / "docs" / "guide"
PICTURES = GUIDE / "assets" / "images"
TARGET = GUIDE / "assets" / "video"
FONTS = REPO / "submodules" / "btcpayserver" / "BTCPayServer" / "wwwroot" / "main" / "fonts" / "OpenSans.css"

WIDTH, HEIGHT, RATE = 1920, 1080, 30
FADE = 0.6          # seconds two slides share
REST = 1.5          # seconds a gliding picture rests at its top and at its bottom
SPEED = 130         # the fastest a picture glides, in pixels a second
LARGEST = 1.2       # a picture is never drawn larger than this many times its own size
SMALLEST = 0.75     # a picture that would have to shrink below this is not shrunk: it glides

# Where a picture may stand, by the slide's layout: left, top, width, height.
ROOM = {
    "side": (700, 60, 1150, 930),   # beside the words, for pictures that are about as tall as wide
    "top": (70, 270, 1780, 720),    # under the words, for wide pictures
}
EDGE = 10  # the white edge of the window around a picture

SHEET = """
@page { size: %(width)dpx %(height)dpx; margin: 0 }
html, body { margin: 0; padding: 0 }
body { width: %(width)dpx; height: %(height)dpx; background: #f8f9fa; color: #1f2933;
       font-family: 'Open Sans', sans-serif; position: relative; overflow: hidden }
h1 { margin: 0; font-weight: 700; line-height: 1.15 }
p { margin: 0; color: #3d4852 }
.window { position: absolute; background: #ffffff; border: 2px solid #d9dee4; border-radius: 10px }
.passed { position: absolute; left: 0; bottom: 0; height: 8px; background: #51b13e }
.whole { position: absolute; left: 0; bottom: 0; height: 8px; width: %(width)dpx; background: #e3e8ee }
.name { position: absolute; left: 70px; bottom: 30px; font-size: 22px; color: #7b8794 }
.count { position: absolute; right: 70px; bottom: 30px; font-size: 22px; color: #7b8794 }

.side { position: absolute; left: 70px; top: 96px; width: 570px }
.side h1 { font-size: 54px }
.side p { font-size: 33px; line-height: 1.45; margin-top: 34px }

.top { position: absolute; left: 70px; top: 40px; width: 1780px }
.top h1 { font-size: 46px }
.top p { font-size: 30px; line-height: 1.4; margin-top: 14px }

.steps { position: absolute; left: 190px; top: 150px; width: 1540px }
.steps h1 { font-size: 72px }
.steps p { font-size: 36px; line-height: 1.45; margin-top: 30px }
.steps ol { margin: 56px 0 0; padding: 0; list-style: none }
.steps li { font-size: 44px; line-height: 1.3; margin-top: 34px; padding-left: 96px; position: relative }
.steps li b { position: absolute; left: 0; top: -4px; width: 64px; height: 64px; border-radius: 32px;
              background: #51b13e; color: #ffffff; text-align: center; line-height: 64px; font-size: 34px }

.front { position: absolute; left: 0; top: 150px; width: %(width)dpx; text-align: center }
.front .logo { width: 190px; height: 190px; margin: 0 auto; border-radius: 42px;
               background: linear-gradient(135deg, #2c1f73, #120b33) }
.front .logo img { width: 190px; height: 190px }
.front h1 { font-size: 104px; margin-top: 34px }
.front .line { font-size: 46px; line-height: 1.35; margin: 22px auto 0; width: 1500px; color: #1f2933 }
.front .small { font-size: 31px; line-height: 1.45; margin: 64px auto 0; width: 1300px; color: #52606d }
""" % {"width": WIDTH, "height": HEIGHT}


def run(*command):
    done = subprocess.run([str(part) for part in command], capture_output=True, text=True)
    if done.returncode != 0:
        sys.exit("%s failed:\n%s" % (command[0], done.stderr[-3000:]))


def page_to_png(markup, target, width, height, folder):
    """Lays markup out on one page of the given size and writes it as a PNG file of that size."""
    pdf = folder / (target.stem + ".pdf")
    HTML(string=markup, base_url=str(REPO)).write_pdf(str(pdf))
    run("pdftoppm", "-png", "-r", "96", "-f", "1", "-l", "1", "-singlefile", pdf, target.with_suffix(""))
    drawn = Image.open(target).convert("RGB")
    if drawn.size != (width, height):
        drawn = drawn.resize((width, height), Image.LANCZOS)
    drawn.save(target)


def picture_of(slide, folder, number):
    """The slide's picture as it is in the guide, cut to the part the slide asks for."""
    source = PICTURES / slide["picture"]
    if source.suffix == ".svg":
        raw = folder / ("drawing-%02d.png" % number)
        markup = ("<style>@page { size: 2400px 2400px; margin: 0 } body { margin: 0; background: #fff }</style>"
                  "<link rel='stylesheet' href='%s'><img src='%s' style='width: 2400px'>" % (FONTS.as_uri(), source.as_uri()))
        page_to_png(markup, raw, 2400, 2400, folder)
        picture = Image.open(raw).convert("RGB")
        box = ImageChops.difference(picture, Image.new("RGB", picture.size, "#ffffff")).getbbox()
        picture = picture.crop(box)
    else:
        picture = Image.open(source).convert("RGB")
    top, bottom = int(slide.get("from", 0)), int(slide.get("to", picture.height))
    return picture.crop((0, top, picture.width, min(bottom, picture.height)))


def place(picture, whole):
    """Chooses the layout and the size for a picture.

    Returns the layout's name, the picture at the size it is drawn, the window's box, and how far the
    picture glides (0 when all of it is seen at once). A picture marked "whole" never glides.
    """
    wide = picture.width / picture.height >= 1.5
    layout = "top" if wide else "side"
    left, top, width, height = ROOM[layout]
    scale = min(LARGEST, width / picture.width, height / picture.height)
    if scale < SMALLEST and not whole:
        # Too much to read at once. The wider room keeps the writing largest, and the picture glides.
        layout = "top" if picture.width > 1250 else "side"
        left, top, width, height = ROOM[layout]
        scale = min(1.0, width / picture.width)
    size = (round(picture.width * scale), round(picture.height * scale))
    size = (size[0] - size[0] % 2, size[1] - size[1] % 2)
    drawn = picture.resize(size, Image.LANCZOS)
    seen = min(size[1], height - height % 2)
    box = (left + (width - size[0]) // 2, top + (height - seen) // 2, size[0], seen)
    return layout, drawn, box, size[1] - seen


def words(slide):
    return " ".join([slide["title"], slide.get("text", "")] + slide.get("lines", []) + slide.get("steps", []))


def seconds_of(slide, glide):
    if "seconds" in slide:
        wanted = float(slide["seconds"])
    else:
        wanted = max(6.0, round(len(words(slide).split()) / 3.2 + 2))
    return max(wanted, 2 * REST + glide / SPEED + 1 if glide else 0)


def frame(slide, number, count, layout, box, storyboard):
    """The slide without its picture, as a page."""
    said = html.escape
    parts = ["<!DOCTYPE html><html><head><meta charset='utf-8'><link rel='stylesheet' href='%s'><style>%s</style></head><body>"
             % (FONTS.as_uri(), SHEET)]
    if "lines" in slide:
        # The logo's own dark square is a gradient the layout engine leaves out; the style sheet draws it.
        parts.append("<div class='front'><div class='logo'><img src='%s'></div><h1>%s</h1>" % ((PICTURES / "exchangepay-logo.svg").as_uri(), said(slide["title"])))
        parts += ["<p class='line'>%s</p>" % said(line) for line in slide["lines"]]
        parts.append("<p class='small'>%s</p></div>" % said(slide.get("text", "")))
    elif "steps" in slide:
        parts.append("<div class='steps'><h1>%s</h1><p>%s</p><ol>" % (said(slide["title"]), said(slide.get("text", ""))))
        parts += ["<li><b>%d</b>%s</li>" % (at + 1, said(step)) for at, step in enumerate(slide["steps"])]
        parts.append("</ol></div>")
    else:
        parts.append("<div class='%s'><h1>%s</h1><p>%s</p></div>" % (layout, said(slide["title"]), said(slide.get("text", ""))))
        parts.append("<div class='window' style='left: %dpx; top: %dpx; width: %dpx; height: %dpx'></div>"
                     % (box[0] - EDGE - 2, box[1] - EDGE - 2, box[2] + 2 * EDGE, box[3] + 2 * EDGE))
    parts.append("<div class='whole'></div><div class='passed' style='width: %dpx'></div>" % round(WIDTH * number / count))
    parts.append("<div class='name'>%s</div><div class='count'>%d / %d</div></body></html>" % (said(storyboard["title"]), number, count))
    return "".join(parts)


def part(folder, number, seconds, box, glide):
    """One slide as a piece of video of its own: the frame, with the picture in its window."""
    still = ["-loop", "1", "-framerate", RATE, "-t", "%.3f" % seconds, "-i"]
    command = ["ffmpeg", "-y", "-loglevel", "error"] + still + [folder / ("frame-%02d.png" % number)]
    if box is None:
        graph = "[0:v]format=yuv420p[out]"
    else:
        command += still + [folder / ("picture-%02d.png" % number)]
        if glide:
            # Rests, glides evenly slower at both ends, rests.
            way = "st(0,clip((t-%.3f)/%.3f,0,1));%d*(3*ld(0)*ld(0)-2*ld(0)*ld(0)*ld(0))" % (REST, seconds - 2 * REST, glide)
            graph = "[1:v]crop=%d:%d:0:'%s'[cut];[0:v][cut]overlay=%d:%d,format=yuv420p[out]" % (box[2], box[3], way, box[0], box[1])
        else:
            graph = "[0:v][1:v]overlay=%d:%d,format=yuv420p[out]" % (box[0], box[1])
    target = folder / ("part-%02d.mp4" % number)
    run(*command, "-filter_complex", graph, "-map", "[out]", "-r", RATE, "-t", "%.3f" % seconds,
        "-c:v", "libx264", "-preset", "veryfast", "-qp", "0", target)
    return target


def join(parts, lengths, target, title):
    """All pieces one after the other, each fading into the next."""
    command = ["ffmpeg", "-y", "-loglevel", "error"]
    for piece in parts:
        command += ["-i", piece]
    graph, last, passed = [], "[0:v]", 0.0
    for at in range(1, len(parts)):
        passed += lengths[at - 1] - FADE
        graph.append("%s[%d:v]xfade=transition=fade:duration=%.3f:offset=%.3f[v%d]" % (last, at, FADE, passed, at))
        last = "[v%d]" % at
    run(*command, "-filter_complex", ";".join(graph), "-map", last, "-an",
        "-c:v", "libx264", "-preset", "slow", "-crf", "23", "-pix_fmt", "yuv420p", "-r", RATE,
        "-movflags", "+faststart", "-map_metadata", "-1", "-metadata", "title=" + title, target)
    return passed + lengths[-1]


def main():
    parser = argparse.ArgumentParser(description="Makes the video of the user guide.")
    parser.add_argument("--stills", metavar="FOLDER", help="write every slide as a picture into this folder and no video")
    stills = parser.parse_args().stills
    storyboard = yaml.safe_load((GUIDE / "_data" / "video.yml").read_text(encoding="utf-8"))
    slides = storyboard["slides"]
    with tempfile.TemporaryDirectory() as name:
        folder = Path(name)
        parts, lengths = [], []
        for number, slide in enumerate(slides, start=1):
            layout, box, glide = None, None, 0
            if "picture" in slide:
                layout, drawn, box, glide = place(picture_of(slide, folder, number), slide.get("whole", False))
                drawn.save(folder / ("picture-%02d.png" % number))
            seconds = seconds_of(slide, glide)
            still = folder / ("frame-%02d.png" % number)
            page_to_png(frame(slide, number, len(slides), layout, box, storyboard), still, WIDTH, HEIGHT, folder)
            print("%2d  %5.1f s  %-5s %s%s" % (number, seconds, layout or "", slide["title"],
                                             "  (glides %d px)" % glide if glide else ""))
            lengths.append(seconds)
            if stills:
                seen = Image.open(still).convert("RGB")
                if box:
                    seen.paste(drawn.crop((0, 0, box[2], box[3])), (box[0], box[1]))
                Path(stills).mkdir(parents=True, exist_ok=True)
                seen.save(Path(stills) / ("slide-%02d.png" % number))
            else:
                parts.append(part(folder, number, seconds, box, glide))
        if stills:
            whole = sum(lengths) - FADE * (len(lengths) - 1)
            print("%d slides, %d:%02d" % (len(slides), whole // 60, whole % 60))
            return
        TARGET.mkdir(parents=True, exist_ok=True)
        whole = join(parts, lengths, TARGET / storyboard["file"], storyboard["title"])
        poster = Image.open(folder / "frame-01.png").convert("RGB").resize((1280, 720), Image.LANCZOS)
        poster.save(TARGET / storyboard["poster"], quality=88, optimize=True)
    size = (TARGET / storyboard["file"]).stat().st_size
    print("%s: %d slides, %d:%02d, %.1f MB" % (storyboard["file"], len(slides), whole // 60, whole % 60, size / 1e6))


if __name__ == "__main__":
    main()
