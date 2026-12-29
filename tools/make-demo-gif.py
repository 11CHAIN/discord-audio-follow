"""Draws docs/images/demo.gif (an illustration, not a screen recording). Needs Pillow."""
import math, os
from PIL import Image, ImageDraw, ImageFont

W, H, S, FPS = 800, 400, 2, 12
F = os.path.join(os.environ["WINDIR"], "Fonts")
def font(px, bold=False):
    return ImageFont.truetype(os.path.join(F, "segoeuib.ttf" if bold else "segoeui.ttf"), px * S)
BG, CARD, LINE, TEXT, DIM = "#16181d", "#22252c", "#363b45", "#f2f3f5", "#a3a8b3"
GREEN, BLUE = (46, 160, 67), (88, 101, 242)   # same colours as the tray icon

def box(d, x, y, w, h, fill, outline=None, r=12):
    d.rounded_rectangle([x*S, y*S, (x+w)*S, (y+h)*S], r*S, fill=fill, outline=outline, width=2*S)
def text(d, x, y, s, px, fill=TEXT, bold=False, anchor="lm"):
    d.text((x*S, y*S), s, font=font(px, bold), fill=fill, anchor=anchor)
def tray(d, x, y, k, color):
    p = lambda a, b: ((x + a*k)*S, (y + b*k)*S)
    d.ellipse([p(1, 1), p(31, 31)], fill=color)
    d.rectangle([p(7, 12), p(12, 20)], fill="white")
    d.polygon([p(11, 12), p(17, 7), p(17, 25), p(11, 20)], fill="white")
    for x0, y0, w, h in ((15, 10, 8, 12), (15, 6, 13, 20)):
        d.arc([p(x0, y0), p(x0+w, y0+h)], -55, 55, fill="white", width=int(2.2*k*S))
def headphones(d, x, y, c):
    d.arc([(x-20)*S, (y-22)*S, (x+20)*S, (y+22)*S], 180, 360, fill=c, width=5*S)
    for sx in (-1, 1):
        cx = x + sx*18
        d.rounded_rectangle([(cx-6)*S, (y-3)*S, (cx+6)*S, (y+19)*S], 4*S, fill=c)
def speaker(d, x, y, c, hole):
    d.rounded_rectangle([(x-15)*S, (y-23)*S, (x+15)*S, (y+23)*S], 5*S, fill=c)
    d.ellipse([(x-5)*S, (y-17)*S, (x+5)*S, (y-7)*S], fill=hole)
    d.ellipse([(x-10)*S, (y-3)*S, (x+10)*S, (y+17)*S], fill=hole)

def frame(i, n):
    half = n // 2
    k, t = divmod(i, half)            # k: 0 = switch to speakers, 1 = switch back
    switched = t >= 16                # click lands
    moved = t >= 18                   # Discord follows on the next frames
    sel = (k + switched) % 2          # Windows default: 0 headphones, 1 speakers
    out = (k + moved) % 2             # where Discord is playing
    im = Image.new("RGB", (W*S, H*S), BG); d = ImageDraw.Draw(im)
    text(d, 32, 34, "Switch the Windows output. Discord follows.", 20, bold=True)

    box(d, 32, 66, 316, 226, CARD, LINE); text(d, 52, 92, "Windows sound output", 15, DIM)
    rows = [(116, "Headphones"), (200, "Speakers")]
    for j, (y, name) in enumerate(rows):
        on = j == sel
        box(d, 48, y, 284, 72, "#2f3a6b" if on else "#2a2e37", "#6f7ff5" if on else None, 10)
        c = TEXT if on else DIM
        (headphones(d, 86, y+36, c) if j == 0 else speaker(d, 86, y+36, c, "#2f3a6b" if on else "#2a2e37"))
        text(d, 124, y+36, name, 18, c, on)
        if on: text(d, 318, y+36, "Default", 13, TEXT, anchor="rm")

    box(d, 452, 66, 316, 226, CARD, LINE); text(d, 472, 92, "Discord call", 15, DIM)
    text(d, 610, 126, "Playing on", 15, DIM, anchor="mm")
    text(d, 610, 156, rows[out][1], 26, TEXT, True, "mm")
    (headphones(d, 610, 214, TEXT) if out == 0 else speaker(d, 610, 214, TEXT, CARD))
    for sx in (-1, 1):
        for b in range(5):
            h = 6 + 15*abs(math.sin(i*2*math.pi/half*3 + b*1.1))
            x = 610 + sx*(48 + b*12)
            d.rounded_rectangle([(x-3)*S, (214-h)*S, (x+3)*S, (214+h)*S], 3*S, fill="#6f7ff5")
    text(d, 610, 270, "Same call, no rejoin", 14, DIM, anchor="mm")

    d.line([(362*S, 179*S), (432*S, 179*S)], fill="#6f7ff5", width=4*S)
    d.polygon([(430*S, 169*S), (444*S, 179*S), (430*S, 189*S)], fill="#6f7ff5")

    verified = not switched or t >= 22
    box(d, 32, 310, 736, 56, CARD, LINE)
    tray(d, 48, 322, 1.0, GREEN if verified else BLUE)
    text(d, 94, 338, ("Verified: Discord is on " if verified else "Switching to ") + rows[sel][1], 16)
    text(d, 752, 384, "Illustration", 12, DIM, anchor="rm")

    # mouse pointer glides to the other device, then clicks
    a, b = rows[k][0] + 48, rows[1-k][0] + 48
    u = min(1, max(0, (t-5)/9)); u = u*u*(3-2*u)
    x, y = 236, a + (b-a)*u
    if t in (15, 16, 17):
        r = 8 + (t-15)*5
        d.ellipse([(x-r)*S, (y-r)*S, (x+r)*S, (y+r)*S], outline="white", width=2*S)
    pts = [(0,0),(0,20),(5,16),(9,24),(12,22),(9,15),(15,15)]
    d.polygon([((x+px)*S, (y+py)*S) for px, py in pts], fill="white", outline="black")
    return im.resize((W, H), Image.LANCZOS)

n = 2 * 42
fr = [frame(i, n) for i in range(n)]
sheet = Image.new("RGB", (W, H*3))
for j, i in enumerate((0, 19, 30)): sheet.paste(fr[i], (0, H*j))
pal = sheet.quantize(128)
out = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "docs", "images", "demo.gif")
q = [f.quantize(palette=pal, dither=Image.Dither.NONE) for f in fr]
q[0].save(out, save_all=True, append_images=q[1:], duration=round(1000/FPS/10)*10, loop=0, optimize=True)
print(os.path.getsize(out))
