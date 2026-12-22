"""Year rewind: turns a folder of photos into a short vertical (or wide) video and poster, in a chosen style.
Everything is drawn here, frame by frame, in layers (background, photo, light, grain, text) and sent to ffmpeg.
Photos are only read; nothing is changed."""
import datetime, math, os, random, shutil, subprocess, sys

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont, ImageOps

FONT_DIRS = ["C:/Windows/Fonts", "/System/Library/Fonts", "/Library/Fonts", "/usr/share/fonts/truetype/dejavu"]


def font(names, size):
    for d in FONT_DIRS:
        for n in names:
            p = os.path.join(d, n)
            if os.path.exists(p):
                return ImageFont.truetype(p, size)
    return ImageFont.load_default(size)


BOLD = ["impact.ttf", "ariblk.ttf", "segoeuib.ttf", "Arial Bold.ttf", "DejaVuSans-Bold.ttf"]
SERIF = ["georgiab.ttf", "georgia.ttf", "times.ttf", "Georgia.ttf", "DejaVuSerif.ttf"]
HAND = ["segoepr.ttf", "ink free.ttf", "Inkfree.ttf", "segoeui.ttf", "DejaVuSans.ttf"]
CLEAN = ["segoeuil.ttf", "segoeui.ttf", "bahnschrift.ttf", "Helvetica.ttc", "DejaVuSans.ttf"]

# One entry per look. `bg`: how the background is made. `card`: how a photo is framed. `cut`: how scenes change.
STYLES = {
    "wrapped": dict(label="Wrapped", note="Loud colour blocks, big words, fast cuts", bg="colour", card="sticker", cut="push", per=1.1,
                    palette=[(255, 80, 140), (255, 214, 10), (60, 200, 255), (120, 230, 140), (170, 120, 255)], text=BOLD,
                    sat=1.18, contrast=1.1, tint=(0, 0, 0), grain=0.02, vignette=0.0, leak=0.0, ink=(20, 20, 20)),
    "film": dict(label="Film", note="Warm cinema look, slow zoom, grain and light leaks", bg="blur", card="full", cut="fade", per=2.4,
                 palette=[(255, 190, 120)], text=SERIF, sat=0.92, contrast=1.12, tint=(14, 4, -12), grain=0.06, vignette=0.55, leak=0.35, ink=(255, 244, 228)),
    "polaroid": dict(label="Scrapbook", note="Paper board, tilted prints, handwritten dates", bg="paper", card="polaroid", cut="slide", per=1.9,
                     palette=[(238, 228, 205)], text=HAND, sat=1.02, contrast=1.04, tint=(6, 3, -6), grain=0.03, vignette=0.15, leak=0.0, ink=(60, 48, 40)),
    "neon": dict(label="Neon night", note="Dark, glowing outlines, glitch cuts", bg="dark", card="neon", cut="glitch", per=1.3,
                 palette=[(0, 255, 220), (255, 60, 200), (120, 100, 255)], text=BOLD, sat=1.25, contrast=1.18, tint=(-6, -4, 12), grain=0.03, vignette=0.4, leak=0.0, ink=(240, 250, 255)),
    "clean": dict(label="Clean", note="Bright, airy, soft shadows, neat grids", bg="white", card="rounded", cut="fade", per=1.8,
                  palette=[(255, 118, 117), (116, 185, 255), (85, 239, 196)], text=CLEAN, sat=1.05, contrast=1.02, tint=(0, 0, 0), grain=0.0, vignette=0.0, leak=0.0, ink=(35, 35, 40)),
}

SIZES = {"phone": (1080, 1920), "square": (1080, 1080), "wide": (1920, 1080), "phone4k": (2160, 3840), "wide4k": (3840, 2160)}


# ------------------------------------------------------------------ photos
def photo_date(path):
    try:
        ex = Image.open(path).getexif()
        text = ex.get_ifd(0x8769).get(36867) or ex.get(306)
        if text:
            return datetime.datetime.strptime(str(text)[:10], "%Y:%m:%d").date()
    except Exception:
        pass
    return datetime.date.fromtimestamp(os.path.getmtime(path))


def load(path, side):
    im = ImageOps.exif_transpose(Image.open(path)).convert("RGB")
    im.thumbnail((side, side), Image.LANCZOS)
    return np.asarray(im)


_cascade = None


def face_focus(rgb):
    """Where to centre a crop: the biggest face, else slightly above the middle. (x, y) as fractions."""
    global _cascade
    try:
        if _cascade is None:
            _cascade = cv2.CascadeClassifier(os.path.join(cv2.data.haarcascades, "haarcascade_frontalface_default.xml"))
        g = cv2.cvtColor(cv2.resize(rgb, (rgb.shape[1] // 3, rgb.shape[0] // 3)) if max(rgb.shape) > 900 else rgb, cv2.COLOR_RGB2GRAY)
        s = rgb.shape[1] / g.shape[1]
        faces = _cascade.detectMultiScale(g, 1.15, 5, minSize=(24, 24))
        if len(faces):
            x, y, w, h = max(faces, key=lambda f: f[2] * f[3])
            return min(0.9, max(0.1, (x + w / 2) * s / rgb.shape[1])), min(0.9, max(0.1, (y + h / 2) * s / rgb.shape[0]))
    except Exception:
        pass
    return 0.5, 0.42


def sharp(rgb):
    g = cv2.cvtColor(cv2.resize(rgb, (320, int(320 * rgb.shape[0] / rgb.shape[1]))), cv2.COLOR_RGB2GRAY)
    return float(cv2.Laplacian(g, cv2.CV_64F).var())


def _has_face(rgb):
    global _cascade
    try:
        if _cascade is None:
            _cascade = cv2.CascadeClassifier(os.path.join(cv2.data.haarcascades, "haarcascade_frontalface_default.xml"))
        return len(_cascade.detectMultiScale(cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY), 1.15, 5, minSize=(24, 24))) > 0
    except Exception:
        return False


def pick(paths, count, log=lambda m: None):
    """The photos to use: spread over the whole period, sharp ones first, no near-twins."""
    items = []
    for p in paths:
        try:
            items.append((photo_date(p), p))
        except Exception:
            pass
    items.sort()
    if not items:
        return []
    start, end = items[0][0], items[-1][0]
    span = max(1, (end - start).days + 1)
    buckets = [[] for _ in range(count)]
    for d, p in items:
        buckets[min(count - 1, (d - start).days * count // span)].append((d, p))
    chosen, seen = [], []
    for i, b in enumerate(buckets):
        scored = []
        for d, p in b[:40]:
            try:
                im = load(p, 400)
                if (im.min(axis=2) > 225).mean() > 0.3:          # a screenshot or a page, not a moment
                    continue
                with_face = _has_face(im)
                scored.append((sharp(im) + (1500 if with_face else 0), d, p, cv2.resize(im, (12, 12)).astype(np.float32)))
            except Exception:
                pass
        for s, d, p, tiny in sorted(scored, key=lambda x: -x[0]):
            if all(np.abs(tiny - o).mean() > 14 for o in seen):
                chosen.append((d, p)); seen.append(tiny); break
    log(f"{len(chosen)} of {len(items)} photos chosen")
    return chosen


# ------------------------------------------------------------------ drawing helpers
def cover(rgb, W, H, focus=(0.5, 0.5), zoom=1.0, pan=(0.0, 0.0)):
    """Fill W x H with the photo, centred on `focus`, zoomed in by `zoom`, moved by `pan` (fractions of the free room)."""
    h, w = rgb.shape[:2]
    s = max(W / w, H / h) * zoom
    cw, ch = W / s, H / s
    cx = min(max(focus[0] * w + pan[0] * (w - cw) / 2, cw / 2), w - cw / 2)
    cy = min(max(focus[1] * h + pan[1] * (h - ch) / 2, ch / 2), h - ch / 2)
    x0, y0 = int(round(cx - cw / 2)), int(round(cy - ch / 2))
    x0, y0 = min(max(0, x0), max(0, w - int(cw))), min(max(0, y0), max(0, h - int(ch)))
    crop = rgb[y0:y0 + max(2, int(ch)), x0:x0 + max(2, int(cw))]
    return cv2.resize(crop, (W, H), interpolation=cv2.INTER_AREA if s < 1 else cv2.INTER_LINEAR)


def grade(img, st):
    """Colour look with fast 8-bit maths: saturation, contrast and a tint."""
    g = cv2.cvtColor(cv2.cvtColor(img, cv2.COLOR_RGB2GRAY), cv2.COLOR_GRAY2RGB)
    f = cv2.addWeighted(img, st["sat"], g, 1 - st["sat"], 0)
    tint = np.float64(st["tint"]).mean()
    return cv2.convertScaleAbs(f, alpha=st["contrast"], beta=128 * (1 - st["contrast"]) + tint)


def text_sprite(lines, fnt, fill, spacing=1.1, stroke=0):
    """A tight RGBA picture of centred lines of text."""
    d = ImageDraw.Draw(Image.new("RGBA", (4, 4)))
    boxes = [d.textbbox((0, 0), t, font=fnt, stroke_width=stroke) for t in lines]
    w = int(max(b[2] for b in boxes)) + 8 + 2 * stroke
    lh = [b[3] for b in boxes]
    h = int(sum(lh) * spacing) + 12 + 2 * stroke
    lay = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    dr = ImageDraw.Draw(lay)
    y = 2
    for t, hh in zip(lines, lh):
        dr.text(((w - dr.textlength(t, font=fnt)) / 2, y), t, font=fnt, fill=fill, stroke_width=stroke, stroke_fill=(0, 0, 0))
        y += hh * spacing
    return np.asarray(lay)


def blit(canvas, sp, cx, cy, opacity=1.0):
    """Lay an RGBA sprite on the canvas with its middle at (cx, cy)."""
    if opacity <= 0.01:
        return canvas
    H, W = canvas.shape[:2]
    h, w = sp.shape[:2]
    x0, y0 = int(cx - w / 2), int(cy - h / 2)
    sx0, sy0 = max(0, -x0), max(0, -y0)
    x1, y1 = min(W, x0 + w), min(H, y0 + h)
    if x1 <= x0 + sx0 or y1 <= y0 + sy0:
        return canvas
    part = sp[sy0:sy0 + (y1 - max(0, y0)), sx0:sx0 + (x1 - max(0, x0))]
    x0, y0 = max(0, x0), max(0, y0)
    ph, pw = part.shape[:2]
    reg = canvas[y0:y0 + ph, x0:x0 + pw]
    al = part[..., 3]
    if opacity < 0.99:
        al = cv2.convertScaleAbs(al, alpha=opacity)
    a3 = cv2.merge([al, al, al])
    canvas[y0:y0 + ph, x0:x0 + pw] = cv2.add(cv2.multiply(reg, 255 - a3, scale=1 / 255), cv2.multiply(np.ascontiguousarray(part[..., :3]), a3, scale=1 / 255))
    return canvas


def screen(base, layer, k):
    """Light added on top (a light leak). `layer` is an 8-bit picture, k how strong."""
    return cv2.add(base, cv2.convertScaleAbs(layer, alpha=k))


def ease(p):
    return p * p * (3 - 2 * p)


def round_mask(w, h, r):
    m = Image.new("L", (w, h), 0)
    ImageDraw.Draw(m).rounded_rectangle((0, 0, w - 1, h - 1), r, fill=255)
    return np.asarray(m)


def card_sprite(pic, angle=0.0, shadow=0.35, border=0, border_col=(255, 255, 255), radius=0, glow=None, bottom=0):
    """A framed photo with its shadow (or glow) as one RGBA sprite, made once and reused every frame."""
    h, w = pic.shape[:2]
    cw, ch = w + 2 * border, h + 2 * border + bottom
    face = np.zeros((ch, cw, 4), np.uint8)
    face[..., :3] = border_col
    face[border:border + h, border:border + w, :3] = pic
    face[..., 3] = round_mask(cw, ch, radius) if radius else 255
    big = int(math.hypot(cw, ch)) + 140
    lay = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    lay.paste(Image.fromarray(face, "RGBA"), ((big - cw) // 2, (big - ch) // 2))
    lay = lay.rotate(angle, resample=Image.BICUBIC, center=(big / 2, big / 2))
    if shadow > 0 or glow:
        a = lay.split()[3]
        sh = Image.new("RGBA", lay.size, (glow or (0, 0, 0)) + (0,))
        sh.putalpha(a.filter(ImageFilter.GaussianBlur(28 if glow else 22)).point(lambda v: int(v * (0.95 if glow else shadow))))
        full = Image.new("RGBA", lay.size, (0, 0, 0, 0))
        full.alpha_composite(sh, (0, 0 if glow else 14))
        full.alpha_composite(lay)
        lay = full
    return np.asarray(lay)


# ------------------------------------------------------------------ the video
class Rewind:
    def __init__(self, paths, style="film", size="phone", fps=30, year=None, title=None, count=None, music=None, log=lambda m: None):
        self.st = STYLES[style]
        self.style, self.W, self.H = style, *SIZES[size]
        self.fps, self.music, self.log = fps, music, log
        self.k = self.W / 1080.0                              # everything is drawn for 1080 wide and scaled
        self.wide = self.W > self.H
        self.photos = pick(paths, count or 26, log)
        if not self.photos:
            raise ValueError("No photos to make a video from")
        self.year = year or max(d.year for d, _ in self.photos)
        self.title = title or "REWIND"
        self.rng = random.Random(7)
        self.cache = {}
        self.imgs = {}
        big = int(max(self.W, self.H) * 1.35)
        for i, (d, p) in enumerate(self.photos):
            im = load(p, big)
            self.imgs[i] = (im, face_focus(im))
        yy = np.linspace(-1, 1, self.H)[:, None]; xx = np.linspace(-1, 1, self.W)[None, :]
        v = (1 - np.clip((xx ** 2 + yy ** 2) * self.st["vignette"], 0, 1)) * 255
        self.vig = np.repeat(v[..., None], 3, axis=2).astype(np.uint8)
        r = np.random.default_rng(3)
        self.noise = [np.repeat(cv2.resize(r.integers(0, 255, (self.H // 2, self.W // 2), dtype=np.uint8), (self.W, self.H))[..., None], 3, axis=2) for _ in range(6)]
        lx = np.linspace(0, 1, self.W)[None, :] + np.zeros((self.H, 1)); ly = np.linspace(0, 1, self.H)[:, None] + np.zeros((1, self.W))
        self.leak = np.stack([np.clip(1.2 - 1.6 * lx, 0, 1) * 255, np.clip(0.6 - 1.1 * lx, 0, 1) * (1 - ly * .5) * 150, np.clip(0.3 - ly * .3, 0, 1) * 80], axis=2).astype(np.float32)
        self.scenes = self.plan()

    # --- scenes: (seconds, function(progress 0..1) -> frame). Heavy things are made once and cached.
    def f(self, v):
        return int(v * self.k)

    def bg(self, i):
        key = ("bg", self.st["bg"], i % 5 if self.st["bg"] == "colour" else 0)
        if key in self.cache:
            return self.cache[key].copy()
        st, W, H = self.st, self.W, self.H
        if st["bg"] == "colour":
            out = np.full((H, W, 3), st["palette"][i % len(st["palette"])], np.uint8)
        elif st["bg"] == "paper":
            n = np.random.default_rng(1).normal(0, 5, (H // 4, W // 4)).astype(np.float32)
            out = np.clip(np.array(st["palette"][0], np.float32) + cv2.resize(n, (W, H))[..., None], 0, 255).astype(np.uint8)
        elif st["bg"] == "dark":
            out = np.full((H, W, 3), (10, 10, 24), np.uint8)
        else:
            out = np.full((H, W, 3), (250, 249, 246), np.uint8)
        self.cache[key] = out
        return out.copy()

    def blurred(self, i, dark=0.3):
        key = ("blur", i, dark)
        if key not in self.cache:
            im, foc = self.imgs[i]
            small = cv2.GaussianBlur(cover(im, self.W // 4, self.H // 4, foc), (0, 0), 5)
            self.cache[key] = (cv2.resize(small, (self.W, self.H)) * dark).astype(np.uint8)
        return self.cache[key].copy()

    def sprite(self, key, make):
        if key not in self.cache:
            self.cache[key] = make()
        return self.cache[key]

    def photo_scene(self, i, dur):
        st, W, H = self.st, self.W, self.H
        im, foc = self.imgs[i]
        d = self.photos[i][0]
        month = d.strftime("%B").upper() if st["text"] is not SERIF else d.strftime("%B")
        angle = self.rng.uniform(-6, 6)
        kind, pal = st["card"], st["palette"]
        bigf = font(st["text"], self.f(130 if self.wide else 150))
        small = font(st["text"], self.f(46))
        zoom_dir = 1 if i % 2 == 0 else -1
        ink = tuple(st["ink"]) + (255,)
        title = self.sprite(("t", i), lambda: text_sprite([month if kind != "rounded" else month.title()], bigf, ink))
        dateline = self.sprite(("d", i), lambda: text_sprite([d.strftime("%d  %b  %Y")], small, ink))

        def render(p):
            e = ease(p)
            a = ease(min(1, p * 4))
            if kind == "full":
                zoom = 1.04 + 0.12 * (p if zoom_dir > 0 else 1 - p)
                frame = cover(im, W, H, foc, zoom, ((p - .5) * .6 * zoom_dir, 0))
                shade = self.sprite("shade", lambda: np.repeat(np.repeat(((1 - np.linspace(0, 1, H)[:, None] ** 2 * 0.55) * 255).astype(np.uint8)[:, :, None], W, axis=1)[..., None], 3, axis=2)[:, :, :, 0] if False else cv2.merge([np.repeat(((1 - np.linspace(0, 1, H)[:, None] ** 2 * 0.55) * 255).astype(np.uint8), W, axis=1)] * 3))
                frame = cv2.multiply(frame, shade, scale=1 / 255)
                frame = blit(frame, title, W / 2, H * 0.86 + (1 - a) * self.f(40), a)
                return blit(frame, dateline, W / 2, H * 0.93, a * .85)
            if kind == "sticker":
                cw, ch = (int(W * 0.72), int(H * 0.52)) if not self.wide else (int(H * 0.8), int(H * 0.64))
                sp = self.sprite(("c", i), lambda: card_sprite(cover(im, cw, ch, foc), angle, 0.5, border=self.f(14), border_col=(20, 20, 20), radius=self.f(26)))
                frame = blit(self.bg(i), sp, W / 2, H * 0.45 + (1 - min(1, p * 4)) * H * 0.12, min(1, p * 5))
                return blit(frame, title, W / 2, H * 0.84 + (1 - a) * self.f(60), a)
            if kind == "polaroid":
                cw = int(W * 0.66) if not self.wide else int(H * 0.62)
                sp = self.sprite(("c", i), lambda: card_sprite(cover(im, cw, cw, foc), angle * 1.3, 0.45, border=self.f(26), border_col=(252, 250, 245), bottom=self.f(120)))
                drop = 1 - (1 - min(1, p * 3.2)) ** 3
                cy = H * (0.30 + 0.17 * drop) if not self.wide else H * 0.46
                frame = blit(self.bg(i), sp, W / 2, cy, drop)
                cap = self.sprite(("cap", i), lambda: text_sprite([d.strftime("%d %B")], font(HAND, self.f(70)), tuple(st["ink"]) + (255,)))
                return blit(frame, cap, W / 2, cy + cw * 0.58, drop)
            if kind == "neon":
                col = pal[i % len(pal)]
                cw, ch = (int(W * 0.78), int(H * 0.56)) if not self.wide else (int(H * 1.0), int(H * 0.66))
                sp = self.sprite(("c", i), lambda: card_sprite(cover(im, cw, ch, foc), 0, 0, border=self.f(8), border_col=col, radius=self.f(12), glow=col))
                frame = blit(self.blurred(i, 0.28), sp, W / 2, H * 0.46, min(1, p * 6))
                gl = self.sprite(("g", i), lambda: cv2.GaussianBlur(text_sprite([month], bigf, ink), (0, 0), self.f(10)))
                frame = blit(frame, gl, W / 2, H * 0.86, 0.9 * a)
                return blit(frame, title, W / 2, H * 0.86, a)
            cw, ch = (int(W * 0.8), int(H * 0.56)) if not self.wide else (int(H * 0.95), int(H * 0.7))
            sp = self.sprite(("c", i), lambda: card_sprite(cover(im, cw, ch, foc), 0, 0.28, radius=self.f(40)))
            frame = blit(self.bg(i), sp, W / 2, H * 0.44 + (1 - min(1, p * 4)) * self.f(50), min(1, p * 5))
            frame = blit(frame, title, W / 2, H * 0.83, a)
            yr = self.sprite(("y", i), lambda: text_sprite([str(d.year)], small, tuple(pal[i % len(pal)]) + (255,)))
            return blit(frame, yr, W / 2, H * 0.9, a)
        return render

    def title_scene(self, lines, dur, sub=None):
        st, W, H = self.st, self.W, self.H
        fnt = font(st["text"], self.f(260 if len(lines[0]) < 6 else 170))
        main = self.sprite(("title", tuple(lines)), lambda: text_sprite(lines, fnt, tuple(st["ink"]) + (255,)))
        subs = self.sprite(("sub", sub), lambda: text_sprite([sub], font(st["text"], self.f(54)), tuple(st["ink"]) + (255,))) if sub else None

        def render(p):
            if st["bg"] == "blur":
                im, foc = self.imgs[0]
                base = cv2.convertScaleAbs(cover(im, W, H, foc, 1.05 + 0.1 * p), alpha=0.35)
            else:
                base = self.bg(2)
            e = ease(min(1, p * 3))
            frame = blit(base, main, W / 2, H * 0.46 + (1 - e) * self.f(80), e)
            if subs is not None:
                frame = blit(frame, subs, W / 2, H * 0.62, ease(min(1, max(0, p * 3 - .6))) * .85)
            return frame
        return render

    def grid_scene(self, ids, dur):
        st, W, H = self.st, self.W, self.H
        n = len(ids)
        cols = 3
        rows = math.ceil(n / cols)
        gap = self.f(16)
        cw = (W - gap * (cols + 1)) // cols
        ch = int(cw * 1.25) if not self.wide else (H - gap * (rows + 1)) // rows
        oy = (H - (rows * ch + (rows - 1) * gap)) // 2
        sps = [self.sprite(("tile", i, cw, ch), lambda i=i: card_sprite(cover(self.imgs[i][0], cw, ch, self.imgs[i][1]), 0, 0.25, radius=self.f(18))) for i in ids]
        base = self.blurred(ids[0], 0.3) if st["bg"] == "blur" else self.bg(0)

        def render(p):
            frame = base.copy()
            for j, sp in enumerate(sps):
                a = ease(float(np.clip(p * (n + 3) / 3 - j / 3, 0, 1)))
                x = gap + (j % cols) * (cw + gap) + cw / 2
                y = oy + (j // cols) * (ch + gap) + ch / 2
                frame = blit(frame, sp, x, y + (1 - a) * self.f(70), a)
            return frame
        return render

    def plan(self):
        st = self.st
        n = len(self.photos)
        per = st["per"]
        scenes = [(2.6, self.title_scene([str(self.year), self.title] if not self.wide else [f"{self.year} {self.title}"], 2.6, sub=f"{n} moments"))]
        for i in range(n):
            scenes.append((per, self.photo_scene(i, per)))
            if i % 6 == 5 and i + 1 < n:
                scenes.append((per * 1.6, self.grid_scene(list(range(i - 5, i + 1)), per * 1.6)))
        scenes.append((per * 2.2, self.grid_scene(list(range(0, n, max(1, n // 9)))[:9], per * 2.2)))
        scenes.append((2.8, self.title_scene(["THANK YOU", str(self.year)] if not self.wide else [f"Thank you {self.year}"], 2.8, sub="See you in " + str(self.year + 1))))
        return scenes

    # --- finishing layers
    def finish(self, frame, idx):
        st = self.st
        frame = grade(frame, st)
        if st["leak"]:
            k = st["leak"] * max(0.0, math.sin(idx / self.fps * 1.1)) ** 3
            if k > 0.02:
                frame = screen(frame, self.leak, k)
        if st["vignette"]:
            frame = cv2.multiply(frame, self.vig, scale=1 / 255)
        if st["grain"]:
            frame = cv2.addWeighted(frame, 1, self.noise[idx % 6], st["grain"] * 2, -st["grain"] * 2 * 128)
        return frame

    def transition(self, a, b, p, kind):
        W, H = self.W, self.H
        e = ease(p)
        if kind == "push":
            x = int(W * e)
            out = np.empty_like(a)
            out[:, :W - x] = a[:, x:]; out[:, W - x:] = b[:, :x]
            return out
        if kind == "slide":
            y = int(H * e)
            out = np.empty_like(a)
            out[:H - y] = a[y:]; out[H - y:] = b[:y]
            return out
        if kind == "glitch":
            out = cv2.addWeighted(a, 1 - e, b, e, 0)
            sh = int(self.f(40) * math.sin(math.pi * p))
            out[..., 0] = np.roll(out[..., 0], sh, axis=1)
            out[..., 2] = np.roll(out[..., 2], -sh, axis=1)
            return out
        return cv2.addWeighted(a, 1 - e, b, e, 0)

    def frames(self):
        fps, tr = self.fps, 0.35
        idx = 0
        for si, (dur, fn) in enumerate(self.scenes):
            n = int(dur * fps)
            nxt = self.scenes[si + 1][1] if si + 1 < len(self.scenes) else None
            for j in range(n):
                p = j / max(1, n - 1)
                frame = fn(p)
                left = (n - j) / fps
                if nxt is not None and left < tr:
                    frame = self.transition(frame, nxt(0.0), 1 - left / tr, self.st["cut"])
                yield self.finish(frame, idx)
                idx += 1

    def render(self, out, quality=22, progress=lambda a, b: None):
        ff = shutil.which("ffmpeg")
        if not ff:
            raise RuntimeError("Making a video needs the free tool ffmpeg, which is not installed on this computer")
        total = sum(int(d * self.fps) for d, _ in self.scenes)
        cmd = [ff, "-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{self.W}x{self.H}", "-r", str(self.fps), "-i", "-"]
        if self.music:
            secs = total / self.fps
            cmd += ["-i", self.music, "-af", f"afade=t=in:d=1,afade=t=out:st={secs - 2:.1f}:d=2", "-shortest"]
        cmd += ["-c:v", "libx264", "-preset", "medium", "-crf", str(quality), "-maxrate", "10M", "-bufsize", "20M", "-pix_fmt", "yuv420p", "-movflags", "+faststart"] + (["-c:a", "aac", "-b:a", "192k"] if self.music else []) + [out]
        p = subprocess.Popen(cmd, stdin=subprocess.PIPE)
        try:
            for n, frame in enumerate(self.frames()):
                p.stdin.write(np.ascontiguousarray(frame).tobytes())
                if n % 15 == 0:
                    progress(n, total)
            p.stdin.close()
            p.wait()
        except BrokenPipeError:
            raise RuntimeError("ffmpeg stopped while making the video")
        if p.returncode:
            raise RuntimeError("Could not make the video")
        progress(total, total)
        return out

    def poster(self, out):
        """One still picture: a mosaic of the year's best photos with the year in big letters."""
        W, H, st = self.W, self.H, self.st
        ids = list(range(min(len(self.photos), 12)))
        cols = 3
        rows = math.ceil(len(ids) / cols)
        gap = self.f(14)
        top = self.f(380)
        cw = (W - gap * (cols + 1)) // cols
        ch = (H - top - gap * (rows + 1)) // rows
        canvas = self.blurred(ids[0], 0.3) if st["bg"] == "blur" else self.bg(1)
        for j, i in enumerate(ids):
            sp = card_sprite(cover(self.imgs[i][0], cw, ch, self.imgs[i][1]), 0, 0.3, radius=self.f(16))
            canvas = blit(canvas, sp, gap + (j % cols) * (cw + gap) + cw / 2, top + gap + (j // cols) * (ch + gap) + ch / 2)
        t = text_sprite([str(self.year), self.title], font(st["text"], self.f(170)), tuple(st["ink"]) + (255,), spacing=0.95)
        canvas = blit(canvas, t, W / 2, top * 0.5)
        Image.fromarray(self.finish(canvas, 0)).save(out, quality=95)
        return out
