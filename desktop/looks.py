"""Photo "looks": NIMA scores, a multi-scale second look at full resolution, and DP / Status / Post pictures.

The second look is our own code (inspired by the idea behind MUSIQ, judging at several scales; it is NOT MUSIQ):
a photo shrunk to 224 px hides soft focus, so the faces and native-resolution tiles are checked as well."""
import os
import threading
import numpy as np
import cv2
from PIL import Image, ImageEnhance, ImageOps

APP = os.path.dirname(os.path.abspath(__file__))
_lock = threading.Lock()
_models = {}

USES = {"dp": (1.0, 1080, 1080), "status": (9 / 16, 1080, 1920), "post": (4 / 5, 1080, 1350)}


def load_rgb(path, side=2200):
    im = Image.open(path)
    im.draft("RGB", (side, side))
    im = ImageOps.exif_transpose(im).convert("RGB")
    im.thumbnail((side, side), Image.LANCZOS)
    return np.asarray(im)


def nima(rgb, which):
    """which = 'aesthetic' or 'technical'; returns 1..10, or None when the model/runtime is missing."""
    try:
        with _lock:
            if which not in _models:
                from ai_edge_litert.interpreter import Interpreter
                it = Interpreter(model_path=os.path.join(APP, "models", f"nima_{which}_fp16.tflite"), num_threads=4)
                it.allocate_tensors()
                _models[which] = (it, it.get_input_details()[0]["index"], it.get_output_details()[0]["index"])
            it, i, o = _models[which]
            small = np.asarray(Image.fromarray(rgb).resize((224, 224), Image.BILINEAR), np.float32)
            it.set_tensor(i, (small / 127.5 - 1.0)[None])
            it.invoke()
            return float((np.arange(10) + 1) @ it.get_tensor(o)[0])
    except Exception:
        return None


def sharpness(rgb, size=256):
    """Laplacian variance of a region shown at a fixed size, so regions of different photos can be compared."""
    g = cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY)
    s = size / max(g.shape)
    g = cv2.resize(g, None, fx=s, fy=s, interpolation=cv2.INTER_AREA if s < 1 else cv2.INTER_LINEAR)
    return float(cv2.Laplacian(g, cv2.CV_64F).var())


def region(rgb, cx, cy, side):
    h, w = rgb.shape[:2]
    side = int(min(side, w, h))
    x = int(np.clip(cx - side / 2, 0, w - side))
    y = int(np.clip(cy - side / 2, 0, h - side))
    return rgb[y:y + side, x:x + side]


def deep_look(rgb, faces):
    """faces = [(x1, y1, x2, y2)] in pixels of rgb. Returns dict with face sharpness and tile quality."""
    h, w = rgb.shape[:2]
    main = sorted(faces, key=lambda f: -(f[2] - f[0]))[:3]
    face_sharp = None
    tiles = []
    if main:
        values = []
        for x1, y1, x2, y2 in main:
            crop = rgb[max(0, int(y1)):int(y2), max(0, int(x1)):int(x2)]
            if min(crop.shape[:2]) >= 24:
                values.append(sharpness(crop, 160))
        face_sharp = float(np.mean(values)) if values else None
        x1, y1, x2, y2 = main[0]
        tiles.append(region(rgb, (x1 + x2) / 2, (y1 + y2) / 2, max(448, (x2 - x1) * 1.8)))
    tiles.append(region(rgb, w / 2, h / 2, 448))
    scores = [s for s in (nima(t, "technical") for t in tiles) if s is not None]
    return {"face": face_sharp, "tiles": float(np.mean(scores)) if scores else None, "whole": sharpness(rgb, 720)}


def combined(looks):
    """Rank a list of {aes, tech, face, tiles, whole, nfaces} dicts against each other; returns 0..1 scores."""
    def ranks(key):
        v = np.array([x[key] if x.get(key) is not None else np.nan for x in looks], float)
        r = np.full(len(v), 0.5)
        ok = ~np.isnan(v)
        if ok.sum() > 1:
            r[ok] = v[ok].argsort().argsort() / (ok.sum() - 1)
        return r
    total = 0.30 * ranks("aes") + 0.15 * ranks("tech") + 0.30 * ranks("face") + 0.15 * ranks("tiles") + 0.10 * ranks("whole")
    return [float(v) for v in total]


# ------------------------------------------------------------------ face-safe crops (same rules as the phone app)
def main_faces(faces):
    """The people the photo is about: drops faces less than 45% as wide as the biggest (passers-by behind)."""
    if not faces:
        return []
    biggest = max(f[2] - f[0] for f in faces)
    return [f for f in faces if f[2] - f[0] >= 0.45 * biggest]


def frame(w, h, faces, ratio):
    if not faces:
        return None
    cw, ch = w, round(w / ratio)
    if ch > h:
        ch, cw = h, min(w, round(h * ratio))
    l, t = min(f[0] for f in faces), min(f[1] for f in faces)
    r, b = max(f[2] for f in faces), max(f[3] for f in faces)
    fw = max(f[2] - f[0] for f in faces)
    nl, nr = max(0, l - fw * 0.25), min(w, r + fw * 0.25)
    nt, nb = max(0, t - fw * 0.45), min(h, b + fw * 0.35)
    if nr - nl > cw or nb - nt > ch:
        return None                                   # someone would be cut: show the whole photo instead
    x = min(max((l + r) / 2 - cw / 2, nr - cw), nl)
    y = min(max((t + b) / 2 - ch * 0.38, nb - ch), nt)
    return int(round(min(max(x, 0), w - cw))), int(round(min(max(y, 0), h - ch))), cw, ch


def portrait(w, h, face):
    size = max(face[2] - face[0], face[3] - face[1])
    side = int(min(max(round(size * 2.4), 1), w, h))
    x = int(round(min(max((face[0] + face[2]) / 2 - side / 2, 0), w - side)))
    y = int(round(min(max((face[1] + face[3]) / 2 - side * 0.46, 0), h - side)))
    return x, y, side, side


def make_picture(rgb, faces, kind, dest, enhance=True, person_face=None):
    ratio, out_w, out_h = USES[kind]
    h, w = rgb.shape[:2]
    im = Image.fromarray(rgb)
    shown = im
    if enhance:
        shown = ImageEnhance.Color(ImageEnhance.Contrast(im).enhance(1.05)).enhance(1.08)
        lift = max(-0.06, min(0.10, (122 - float(np.asarray(im.convert("L").resize((24, 24))).mean())) / 600))
        shown = ImageEnhance.Brightness(shown).enhance(1 + lift)
    if kind == "dp":
        face = person_face or (max(faces, key=lambda f: f[2] - f[0]) if faces else None)
        if face is None:
            return False
        x, y, cw, ch = portrait(w, h, face)
        out_w = out_h = int(min(max(cw, 640), 1080))
        out = shown.crop((x, y, x + cw, y + ch)).resize((out_w, out_h), Image.LANCZOS)
    else:
        c = frame(w, h, main_faces(faces), ratio)
        if c:
            x, y, cw, ch = c
            out = shown.crop((x, y, x + cw, y + ch)).resize((out_w, out_h), Image.LANCZOS)
        else:
            back = ImageOps.fit(im, (out_w, out_h)).resize((36, max(1, round(36 * out_h / out_w)))).resize((out_w, out_h), Image.BICUBIC)
            out = back.point(lambda v: int(v * 0.45))
            front = ImageOps.contain(shown, (out_w, out_h), Image.LANCZOS)
            out.paste(front, ((out_w - front.width) // 2, (out_h - front.height) // 2))
    out.save(dest, quality=94)
    return True


def best_pictures(paths, order_score, kind, dest, engine, person_boxes=None, keep=10, shortlist=60, log=lambda m: None):
    """paths: {id: file}. Picks the best `keep` photos for DP / status / post and writes the finished pictures to dest.
    person_boxes: {id: (x1, y1, x2, y2) as fractions} of the chosen person, used to centre a DP on them."""
    ids = sorted(paths, key=lambda i: -order_score.get(i, 0))[:shortlist]
    looks, ready, tall = [], [], []
    for n, i in enumerate(ids):
        try:
            rgb = load_rgb(paths[i])
            found = [f for f in engine.get(rgb[:, :, ::-1].copy()) if f.det_score >= 0.65]
            boxes = [tuple(float(v) for v in f.bbox) for f in found]
            if not boxes:
                continue
            deep = deep_look(rgb, boxes)
            looks.append({"aes": nima(rgb, "aesthetic"), "tech": nima(rgb, "technical"), **deep})
            tall.append(kind != "dp" and rgb.shape[0] > rgb.shape[1])
            ready.append(i)
        except Exception:
            continue
        if n % 10 == 0:
            log(f"Looking closely at photo {n + 1} of {len(ids)}")
    if not ready:
        return 0
    scores = [s + (0.15 if t else 0) for s, t in zip(combined(looks), tall)]      # upright photos fill Status and Post better
    made = 0
    os.makedirs(dest, exist_ok=True)
    for _, i in sorted(zip(scores, ready), key=lambda x: -x[0]):
        rgb = load_rgb(paths[i])
        h, w = rgb.shape[:2]
        boxes = [tuple(float(v) for v in f.bbox) for f in engine.get(rgb[:, :, ::-1].copy()) if f.det_score >= 0.65]
        face = None
        if person_boxes and i in person_boxes:
            x1, y1, x2, y2 = person_boxes[i]
            face = (x1 * w, y1 * h, x2 * w, y2 * h)
        if make_picture(rgb, boxes, kind, os.path.join(dest, f"{made + 1:02d}_{kind}.jpg"), person_face=face):
            made += 1
        if made == keep:
            break
    return made
