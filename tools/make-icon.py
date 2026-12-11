# RdpTabs app icon generator.
# Draws the mark at 4x (2048) and downscales to the ICO size set, so every
# edge is antialiased. Re-run after any palette change: py -3 tools\make-icon.py
# Outputs: app.ico (repo root, referenced by build.ps1 /win32icon)
#          assets/app-icon.png (512px master, for the record)
from PIL import Image, ImageDraw, ImageOps, ImageFilter
import os

S = 2048          # draw at 4x of 512
ICO_SIZES = [16, 24, 32, 48, 64, 128, 256]

def rl(draw, box, radius, **kw):
    draw.rounded_rectangle(box, radius=radius, **kw)

def build():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    # ---- plate: vertical gradient #2E7CB8 -> #174E78, rounded, dark rim ----
    bx0, by0, bx1, by1, br = 128, 128, S - 128, S - 128, 416
    grad = Image.linear_gradient("L").resize((S, S))
    plate = ImageOps.colorize(grad, black=(46, 124, 184), white=(23, 78, 120)).convert("RGBA")
    mask = Image.new("L", (S, S), 0)
    rl(ImageDraw.Draw(mask), (bx0, by0, bx1, by1), br, fill=255)
    plate.putalpha(mask)
    img.alpha_composite(plate)
    rl(d, (bx0, by0, bx1, by1), br, outline=(13, 47, 77, 255), width=40)

    # ---- back window (the "other session", peeking up-right) ----
    rl(d, (704, 384, 1792, 1216), 112, fill=(169, 203, 230, 235))

    # ---- front window (active session) ----
    fx0, fy0, fx1, fy1, fr = 384, 640, 1664, 1600, 112
    rl(d, (fx0, fy0, fx1, fy1), fr, fill=(247, 250, 252, 255))

    # ---- title bar strip: rounded top, squared bottom ----
    tb_h = 224
    rl(d, (fx0, fy0, fx1, fy0 + tb_h), fr, fill=(22, 74, 117, 255))
    d.rectangle((fx0, fy0 + tb_h - fr, fx1, fy0 + tb_h), fill=(22, 74, 117, 255))

    # ---- two tab chips on the title bar ----
    rl(d, (448, 688, 864, 832), 48, fill=(247, 250, 252, 255))    # active tab
    rl(d, (896, 688, 1264, 832), 48, fill=(94, 136, 172, 255))    # inactive tab

    # ---- "connected" dot in the screen area ----
    d.ellipse((1464, 1416, 1608, 1560), fill=(63, 191, 111, 255))

    # ---- downscale to each ICO size ----
    frames = []
    for sz in ICO_SIZES:
        frames.append(img.resize((sz, sz), Image.LANCZOS))

    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    ico_path = os.path.join(root, "app.ico")
    frames[-1].save(ico_path, format="ICO",
                    sizes=[(sz, sz) for sz in ICO_SIZES])
    # 512px master for the record
    img.resize((512, 512), Image.LANCZOS).save(os.path.join(root, "assets", "app-icon.png"))
    print("written:", ico_path)
    print("written:", os.path.join(root, "assets", "app-icon.png"))

build()
