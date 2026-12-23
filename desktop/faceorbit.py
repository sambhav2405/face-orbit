"""Face Orbit - laptop app: pick a photo folder, watch photos orbit in 3D and sort themselves into people decks.
Local only (127.0.0.1). Originals are never modified; files are copied only when you press Export."""
import os, sys
import multiprocessing

multiprocessing.freeze_support()
# In the packaged app a library may start "this program" again as if it were Python: do not open a second app.
if getattr(sys, "frozen", False) and sys.argv[1:2] and sys.argv[1] in ("-c", "-m", "-B", "-S", "-I", "-E", "-s"):
    raise SystemExit

if not getattr(sys, "frozen", False):             # in the packaged app this would make OpenCV import itself
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import system

if "--pick-folder" in sys.argv:                       # helper process for the folder window
    system.pick_folder_dialog()
    raise SystemExit

APP = system.RES
DATA = system.data_dir()
if sys.stdout is None or sys.executable.lower().endswith("pythonw.exe"):      # no console: send prints to a log file
    sys.stdout = sys.stderr = open(os.path.join(DATA, "app.log"), "a", encoding="utf-8", buffering=1)

def _crash(kind, value, tb):
    import traceback as t
    t.print_exception(kind, value, tb)
    os._exit(1)


if "--self-test" in sys.argv:                     # the build must fail with a message, never sit on a dialog
    sys.excepthook = _crash
    try:
        import numpy, cv2, onnxruntime, insightface.app, ai_edge_litert.interpreter, cryptography, PIL, segno  # noqa
    except BaseException:
        _crash(*sys.exc_info())

import json, time, zipfile, secrets, threading, subprocess, shutil, hashlib, pickle, re, traceback
from concurrent.futures import ThreadPoolExecutor
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler
from urllib.parse import urlparse, parse_qs

import numpy as np
import cv2

import extras
import looks
import cloud
import drivefind
import textsearch
import phoneweb
import base64

VERSION = "2.0.2"
EXTS = (".jpg", ".jpeg", ".png", ".webp", ".bmp", ".jfif")
TOKEN = secrets.token_urlsafe(24)
THUMBS = os.path.join(DATA, "thumbs")
os.makedirs(THUMBS, exist_ok=True)


def imread(path, big_side=1600):
    data = np.fromfile(path, np.uint8)
    flag = cv2.IMREAD_COLOR
    if len(data) > 3_000_000 and path.lower().endswith((".jpg", ".jpeg")):
        flag = cv2.IMREAD_REDUCED_COLOR_2
    img = cv2.imdecode(data, flag)                      # applies EXIF rotation
    if img is None:
        return None
    s = big_side / max(img.shape[:2])
    if s < 1:
        img = cv2.resize(img, None, fx=s, fy=s, interpolation=cv2.INTER_AREA)
    return img


def thumb_key(path):
    st = os.stat(path)
    return hashlib.sha1(f"{path}|{st.st_mtime_ns}|{st.st_size}".encode("utf-8", "surrogatepass")).hexdigest()


def thumb_file(path, img=None):
    out = os.path.join(THUMBS, thumb_key(path) + ".jpg")
    if not os.path.exists(out):
        if img is None:
            img = imread(path, 480)
        if img is None:
            return None
        h, w = img.shape[:2]
        side = min(h, w)
        crop = img[(h - side) // 2:(h - side) // 2 + side, (w - side) // 2:(w - side) // 2 + side]
        crop = cv2.resize(crop, (240, 240), interpolation=cv2.INTER_AREA)
        cv2.imencode(".jpg", crop, [cv2.IMWRITE_JPEG_QUALITY, 82])[1].tofile(out)
    return out


def photo_date(path):
    """The day a photo was taken: EXIF date taken, else the file's date."""
    import datetime
    try:
        from PIL import Image
        ex = Image.open(path).getexif()
        text = ex.get_ifd(0x8769).get(36867) or ex.get(306)
        if text:
            return datetime.datetime.strptime(str(text)[:10], "%Y:%m:%d").date()
    except Exception:
        pass
    return datetime.date.fromtimestamp(os.path.getmtime(path))


class Cluster:
    def __init__(self, cid):
        self.id, self.sum, self.photos, self.name = cid, np.zeros(512, np.float32), {}, None
        self.best = 0.0
        self.cover = None
        self.examples = []     # a few real faces that differ from each other (sunglasses, side view, older...)

    @property
    def centroid(self):
        return self.sum / (np.linalg.norm(self.sum) + 1e-9)

    def see(self, emb):
        """Keep up to 8 faces that look different from the ones already kept."""
        if len(self.examples) < 8 and all(float(emb @ e) < 0.8 for e in self.examples):
            self.examples.append(emb)

    def link(self, other):
        """Mean of the two best face-to-face matches: the average faces of one person can differ a lot while real photos still match."""
        a = np.array(self.examples or [self.centroid]); b = np.array(other.examples or [other.centroid])
        top = np.sort((a @ b.T).ravel())[::-1][:2]
        return float(top.mean())


ENGINE_LOCK = threading.Lock()


class Job:
    def __init__(self):
        self.lock = threading.RLock()
        self.engine = None
        self.thread = None
        self.stop_flag = False
        self.reset("")

    def reset(self, folder):
        self.folder = folder
        self.files = []
        self.clusters = {}
        self.next_cid = 1
        self.events = []
        self.version = 0
        self.phase = "idle"       # idle | listing | loading | reading | grouping | done | stopped | error
        self.done = 0
        self.speed = 0.0
        self.noface = []
        self.nfaces = {}
        self.sharp = {}
        self.hashes = {}
        self.months = {}
        self.processed = set()
        self.current = None
        self.error = ""
        self.logs = []

    # ------------------------------------------------------------ helpers
    def log(self, text):
        with self.lock:
            self.logs.append({"t": time.strftime("%H:%M:%S"), "m": text})
            self.logs = self.logs[-60:]

    date_from = date_to = None            # datetime.date or None: only photos taken between these days

    def in_dates(self, path):
        d = photo_date(path)
        return (not self.date_from or d >= self.date_from) and (not self.date_to or d <= self.date_to)

    def open_folder(self, folder):
        if self.thread and self.thread.is_alive():
            return
        with self.lock:
            self.reset(folder)
            self.phase = "listing"
        files = []
        for root, dirs, names in os.walk(folder):
            dirs[:] = [d for d in dirs if not d.startswith(".") and "FaceOrbit" not in d]
            files += [os.path.join(root, n) for n in names if os.path.splitext(n)[1].lower() in EXTS]
        if self.date_from or self.date_to:
            files = [f for f in files if self.in_dates(f)]
        with self.lock:
            self.files = sorted(files)
            self.phase = "idle"
            self.version += 1
        self.log(f"Found {len(files)} photos in {os.path.basename(folder) or folder}")

    def load_engine(self):
        """The model the person chose for their own albums."""
        with ENGINE_LOCK:
            return self._load_accurate() if accurate() else self._load_engine()

    def load_fast(self):
        """Groups always use the small model: everyone in a group must describe faces the same way."""
        with ENGINE_LOCK:
            return self._load_engine()

    def _load_accurate(self):
        if getattr(self, "engine_hq", None) is None:
            from insightface.app import FaceAnalysis
            from insightface.model_zoo import get_model
            self._load_engine()                                    # decides processor or graphics card
            providers = self.engine.models["recognition"].session.get_providers()
            app = FaceAnalysis(name="buffalo_s", root=DATA, providers=providers, allowed_modules=["detection", "recognition"])
            big = get_model(accurate_model(self.log), providers=providers)
            ctx = 0 if providers[0] != "CPUExecutionProvider" else -1
            big.prepare(ctx_id=ctx)
            app.models["recognition"] = big
            app.prepare(ctx_id=ctx, det_size=(640, 640))
            self.log("Using the accurate face model")
            self.engine_hq = app
        return self.engine_hq

    def _load_engine(self):
        if self.engine is None:
            from insightface.app import FaceAnalysis
            import onnxruntime as ort

            def build(providers):
                app = FaceAnalysis(name="buffalo_s", root=DATA, providers=providers,
                                   allowed_modules=["detection", "recognition"])
                app.prepare(ctx_id=0 if providers[0] != "CPUExecutionProvider" else -1, det_size=(640, 640))
                app.get(np.zeros((480, 640, 3), np.uint8))
                return app

            app = None
            if "CUDAExecutionProvider" in ort.get_available_providers():       # NVIDIA graphics card
                try:
                    ort.preload_dlls()
                    app = build(["CUDAExecutionProvider", "CPUExecutionProvider"])
                    if app.models["recognition"].session.get_providers()[0] != "CUDAExecutionProvider":
                        app = None
                except Exception:
                    app = None
            self.device = "graphics card (GPU)" if app else "processor (CPU)"
            if app is None:
                app = build(["CPUExecutionProvider"])
            self.log("Face recognition runs on the " + self.device)
            self.engine = app
        return self.engine

    def start(self, strictness):
        if not self.files or (self.thread and self.thread.is_alive()):
            return False
        folder, files = self.folder, self.files
        with self.lock:
            self.reset(folder)
            self.files = files
            self.phase = "loading"
        self.stop_flag = False
        self.thread = threading.Thread(target=self.run, args=(float(strictness),), daemon=True)
        self.thread.start()
        return True

    # ------------------------------------------------------------ the work
    def run(self, thr):
        try:
            self.log("Loading the face recognition models (the first time they are downloaded, about 120 MB)")
            engine = self.load_engine()
            cache_file = os.path.join(DATA, ("hq-" if accurate() else "") + "faces2-" + hashlib.sha1(self.folder.lower().encode("utf-8", "surrogatepass")).hexdigest()[:16] + ".pkl")
            try:
                with open(cache_file, "rb") as f:
                    cache = pickle.load(f)
            except Exception:
                cache = {}
            with self.lock:
                self.phase = "reading"
            self.log("Reading faces")
            t0 = time.time()

            def prep(path):
                try:
                    key = thumb_key(path)
                    img = None if key in cache else imread(path)
                    thumb_file(path, img)
                    return path, key, img
                except Exception:
                    return path, None, None

            with ThreadPoolExecutor(max_workers=min(8, os.cpu_count() or 4)) as pool:
                for start in range(0, len(self.files), 16):
                    if self.stop_flag:
                        break
                    for path, key, img in pool.map(prep, self.files[start:start + 16]):
                        if self.stop_flag:
                            break
                        faces = cache.get(key)
                        if faces is None:
                            faces = []
                            if img is not None:
                                for f in engine.get(img):
                                    x1, y1, x2, y2 = f.bbox
                                    if f.det_score >= 0.6 and (x2 - x1) >= max(36, 0.025 * img.shape[1]):
                                        faces.append((f.normed_embedding.astype(np.float32), float(f.det_score),
                                                      float(x2 - x1), self.face_crop(img, f.bbox),
                                                      (float(x1 / img.shape[1]), float(y1 / img.shape[0]),
                                                       float(x2 / img.shape[1]), float(y2 / img.shape[0]))))
                            if key:
                                cache[key] = faces
                        self.add_photo(path, faces, thr)
                        try:
                            i = self.index[path]
                            self.hashes[i] = extras.dhash(thumb_file(path))
                            self.months[i] = time.strftime("%Y-%m", time.localtime(extras.taken_at(path)))
                            biggest = max((f[2] for f in faces), default=0)
                            self.sharp[self.index[path]] = round(extras.sharpness(thumb_file(path)) ** 0.5 * (1 + min(biggest, 500) / 500), 2)
                        except Exception:
                            pass
                        el = time.time() - t0
                        with self.lock:
                            self.speed = self.done / max(el, 0.01)
            with open(cache_file, "wb") as f:
                pickle.dump(cache, f)
            with self.lock:
                self.phase = "grouping"
            self.log("Joining look-alike groups")
            self.merge(thr + 0.04)
            with self.lock:
                extras.apply_names(DATA, list(self.clusters.values()))
            with self.lock:
                self.phase = "stopped" if self.stop_flag else "done"
                self.current = None
                self.version += 1
            people = sum(1 for c in self.clusters.values() if len(c.photos) >= 2)
            self.log(f"{'Stopped' if self.stop_flag else 'Finished'}: {self.done} photos, {people} people, {time.time() - t0:.0f} s")
        except Exception as e:
            traceback.print_exc()
            with self.lock:
                self.phase, self.error = "error", str(e)
            self.log("Error: " + str(e))

    @staticmethod
    def face_crop(img, box):
        x1, y1, x2, y2 = box
        cx, cy, side = (x1 + x2) / 2, (y1 + y2) / 2, max(x2 - x1, y2 - y1) * 1.5
        l, t = int(max(0, cx - side / 2)), int(max(0, cy - side / 2))
        crop = img[t:int(min(img.shape[0], cy + side / 2)), l:int(min(img.shape[1], cx + side / 2))]
        if crop.size == 0:
            return None
        return cv2.imencode(".jpg", cv2.resize(crop, (160, 160)), [cv2.IMWRITE_JPEG_QUALITY, 85])[1].tobytes()

    def add_photo(self, path, faces, thr):
        with self.lock:
            idx = self.index[path]
            used = []
            for emb, score, width, crop, box in sorted(faces, key=lambda f: -f[2]):
                best, bs = None, thr
                for c in self.clusters.values():
                    if c.id in used:                      # two faces in one photo are two different people
                        continue
                    s = float(emb @ c.centroid)
                    if s > bs:
                        best, bs = c, s
                if best is None:
                    best = Cluster(self.next_cid)
                    self.clusters[best.id] = best
                    self.next_cid += 1
                best.sum += emb * score
                best.see(emb)
                best.photos[idx] = box
                q = score * min(width, 400)
                if q > best.best and crop:
                    best.best, best.cover = q, crop
                used.append(best.id)
            self.nfaces[idx] = len(faces)
            if not faces:
                self.noface.append(idx)
            self.done += 1
            self.current = idx
            self.processed.add(idx)
            self.events.append({"n": len(self.events), "photo": idx, "decks": used, "faces": len(faces)})
            self.version += 1
        if faces and (self.done % 5 == 0 or self.done < 10):
            self.log(f"{os.path.basename(path)}: {len(faces)} face{'s' if len(faces) != 1 else ''}")
        elif self.done % 25 == 0:
            self.log(f"{self.done} of {len(self.files)} photos read")

    @property
    def index(self):
        if getattr(self, "_index_for", None) is not self.files:
            self._index_for, self._index = self.files, {p: i for i, p in enumerate(self.files)}
        return self._index

    def merge(self, thr):
        with self.lock:
            changed = True
            while changed:
                changed = False
                cs = sorted(self.clusters.values(), key=lambda c: -len(c.photos))
                for i, a in enumerate(cs):
                    for b in cs[i + 1:]:
                        if a.id not in self.clusters or b.id not in self.clusters:
                            continue
                        overlap = len(a.photos.keys() & b.photos.keys())
                        if overlap <= 0.1 * len(b.photos) and float(a.centroid @ b.centroid) >= thr:
                            a.sum += b.sum
                            a.examples = (a.examples + b.examples)[:12]
                            a.photos.update(b.photos)
                            if b.best > a.best:
                                a.best, a.cover = b.best, b.cover
                            a.name = a.name or b.name
                            del self.clusters[b.id]
                            changed = True
            # second pass: two strong face-to-face matches join albums whose average faces differ (same person, different look)
            changed = True
            while changed:
                changed = False
                cs = sorted(self.clusters.values(), key=lambda c: -len(c.photos))
                for i, a in enumerate(cs):
                    for b in cs[i + 1:]:
                        if a.id not in self.clusters or b.id not in self.clusters:
                            continue
                        overlap = len(a.photos.keys() & b.photos.keys())
                        if (overlap <= 0.03 * len(b.photos) and len(b.photos) >= 2 and float(a.centroid @ b.centroid) >= 0.12
                                and a.link(b) >= 0.62 and not (a.name and b.name and a.name != b.name)):
                            a.sum += b.sum
                            a.examples = (a.examples + b.examples)[:12]
                            a.photos.update(b.photos)
                            if b.best > a.best:
                                a.best, a.cover = b.best, b.cover
                            a.name = a.name or b.name
                            del self.clusters[b.id]
                            changed = True
            self.version += 1

    # ------------------------------------------------------------ what the screen sees
    def snapshot(self, since, version):
        with self.lock:
            out = {"folder": self.folder, "phase": self.phase, "total": len(self.files), "done": self.done,
                   "speed": round(self.speed, 2), "current": self.current, "error": self.error,
                   "logs": self.logs[-6:], "version": self.version, "events": self.events[since:since + 200]}
            if version != self.version:
                ranked = sorted((c for c in self.clusters.values() if len(c.photos) >= 2), key=lambda c: (-len(c.photos), c.id))
                out["people"] = [{"id": c.id, "name": c.name or f"Person {n}", "photos": sorted(c.photos)} for n, c in enumerate(ranked, 1)]
                shown = {i for c in ranked for i in c.photos}
                out["others"] = sorted(i for i in self.processed if i not in shown and i not in set(self.noface))
                out["noface"] = sorted(self.noface)
                out["similar"] = extras.similar(self.hashes)
                out["months"] = {str(k): v for k, v in self.months.items()}
                out["score"] = {str(k): v for k, v in self.sharp.items()}
                out["nfaces"] = {str(k): v for k, v in self.nfaces.items()}
            return out

    def out_dir(self):
        d = self.folder.rstrip("\\/") + "_FaceOrbit"
        os.makedirs(d, exist_ok=True)
        return d

    def paths(self, ids):
        return [self.files[i] for i in map(int, ids) if 0 <= i < len(self.files)]

    @staticmethod
    def safe(name):
        return re.sub(r'[\\/:*?"<>|]', "_", str(name)).strip(" .")[:60] or "Photos"

    @staticmethod
    def unique_names(paths):
        used = set()
        for p in paths:
            b, e = os.path.splitext(os.path.basename(p))
            name, k = b + e, 1
            while name.lower() in used:
                k += 1
                name = f"{b}_{k}{e}"
            used.add(name.lower())
            yield p, name

    def export(self, ids, name):
        paths = self.paths(ids)
        if not paths:
            return None
        dest = os.path.join(self.out_dir(), self.safe(name))
        os.makedirs(dest, exist_ok=True)
        for src, n in self.unique_names(paths):
            shutil.copy2(src, os.path.join(dest, n))
        self.log(f"Exported {len(paths)} photos to {os.path.basename(dest)}")
        return dest

    def make_zip(self, ids, name):
        paths = self.paths(ids)
        if not paths:
            return None
        dest = os.path.join(self.out_dir(), self.safe(name) + time.strftime(" %H%M%S") + ".zip")
        with zipfile.ZipFile(dest, "w", zipfile.ZIP_STORED) as z:
            for src, n in self.unique_names(paths):
                z.write(src, n)
        self.log(f"Made a ZIP of {len(paths)} photos")
        return dest

    def export_everyone(self):
        """One folder per person (copies). A photo with several people goes into each of their folders."""
        with self.lock:
            ranked = sorted((c for c in self.clusters.values() if len(c.photos) >= 2), key=lambda c: (-len(c.photos), c.id))
            people = [(c.name or f"Person {n}", sorted(c.photos)) for n, c in enumerate(ranked, 1)]
        if not people:
            return None, 0
        root = os.path.join(self.out_dir(), "Everyone " + time.strftime("%H%M%S"))
        for name, ids in people:
            dest = os.path.join(root, self.safe(name))
            os.makedirs(dest, exist_ok=True)
            for src, n in self.unique_names(self.paths(ids)):
                shutil.copy2(src, os.path.join(dest, n))
        self.log(f"Made folders for {len(people)} people")
        return root, len(people)

    def copy_files(self, ids):
        """Put the original files on the Windows clipboard, so Ctrl+V in WhatsApp attaches them."""
        paths = self.paths(ids)
        if not paths:
            return 0
        system.copy_files(paths)
        self.log(f"Copied {len(paths)} photos, ready to paste")
        return len(paths)

    def find_me(self, data):
        """The sorted people whose face matches the largest face in a selfie."""
        img = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
        if img is None:
            raise ValueError("This picture could not be opened")
        scale = 1280 / max(img.shape[:2])
        if scale < 1:
            img = cv2.resize(img, None, fx=scale, fy=scale)
        faces = self.load_engine().get(img)
        if not faces:
            raise ValueError("No face found. Face the camera in good light and try again.")
        me = max(faces, key=lambda f: f.bbox[2] - f.bbox[0]).normed_embedding
        with self.lock:
            return [i for i, c in self.clusters.items() if float(me @ c.centroid) >= 0.45]

    def join_people(self, ids):
        with self.lock:
            cs = [self.clusters[i] for i in map(int, ids) if i in self.clusters]
            if len(cs) < 2:
                return None
            cs.sort(key=lambda c: -len(c.photos))
            a = cs[0]
            for b in cs[1:]:
                a.sum += b.sum
                for k, v in b.photos.items():
                    a.photos.setdefault(k, v)
                a.name = a.name or b.name
                if b.best > a.best:
                    a.best, a.cover = b.best, b.cover
                del self.clusters[b.id]
            self.version += 1
            return a.id


JOB = Job()
SHARE = extras.Share(JOB)
CLOUD = cloud.Cloud(JOB)
DRIVE = drivefind.Finder(JOB, DATA)
TEXT = textsearch.TextSearch(DATA, imread, JOB.log)
LAST_SEEN = [time.time()]


BIG_URL = "https://github.com/deepinsight/insightface/releases/download/v0.7/buffalo_l.zip"
BIG_SHA = "4c06341c33c2ca1f86781dab0e829f88ad5b64be9fba56e56bc9ebdefc619e43"


def accurate():
    return os.path.exists(os.path.join(DATA, "accurate.txt"))


def set_accurate(on):
    flag = os.path.join(DATA, "accurate.txt")
    if on:
        open(flag, "w").close()
    elif os.path.exists(flag):
        os.remove(flag)


def accurate_model(log):
    """The larger buffalo_l recognition model, fetched once from InsightFace (non-commercial use)."""
    import hashlib, shutil, urllib.request, zipfile
    target = os.path.join(DATA, "models", "buffalo_l", "w600k_r50.onnx")
    if os.path.exists(target):
        return target
    os.makedirs(os.path.dirname(target), exist_ok=True)
    have = os.path.expanduser("~/.insightface/models/buffalo_l/w600k_r50.onnx")
    part = target + ".part"
    if os.path.exists(have):
        shutil.copyfile(have, part)
    else:
        log("Downloading the accurate face model, about 290 MB. This happens once.")
        archive = target + ".zip"
        urllib.request.urlretrieve(BIG_URL, archive)
        with zipfile.ZipFile(archive) as z, open(part, "wb") as out:
            name = next(n for n in z.namelist() if n.endswith("w600k_r50.onnx"))
            with z.open(name) as src:
                shutil.copyfileobj(src, out)
        os.remove(archive)
    with open(part, "rb") as f:
        digest = hashlib.file_digest(f, "sha256").hexdigest()
    if digest != BIG_SHA:
        os.remove(part)
        raise RuntimeError("The model file did not match. Try again.")
    os.replace(part, target)
    return target


def pick_folder():
    return system.pick_folder()


def _day(text):
    import datetime
    try:
        return datetime.date.fromisoformat(text) if text else None
    except ValueError:
        return None


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def send(self, code, body=b"", ctype="application/json", cache=False):
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "private, max-age=3600" if cache else "no-store")
        self.end_headers()
        self.wfile.write(body)

    def allowed(self, q):
        host = (self.headers.get("Host") or "").split(":")[0]
        return host == "127.0.0.1" and (q.get("t", [""])[0] == TOKEN or self.headers.get("X-Token") == TOKEN)

    def do_GET(self):
        u = urlparse(self.path)
        q = parse_qs(u.query)
        if not self.allowed(q):
            return self.send(403, {"error": "forbidden"})
        LAST_SEEN[0] = time.time()
        try:
            if u.path == "/":
                with open(os.path.join(APP, "ui.html"), encoding="utf-8") as f:
                    return self.send(200, f.read().replace("__TOKEN__", TOKEN).encode("utf-8"), "text/html; charset=utf-8")
            if u.path == "/drive":
                with open(os.path.join(APP, "drive.html"), encoding="utf-8") as f:
                    return self.send(200, f.read().replace("__TOKEN__", TOKEN).encode("utf-8"), "text/html; charset=utf-8")
            if u.path == "/api/drive":
                return self.send(200, DRIVE.snapshot())
            m = re.fullmatch(r"/dface/(\d+)", u.path)
            if m and int(m.group(1)) < len(DRIVE.people):
                return self.send(200, DRIVE.people[int(m.group(1))]["crop"], "image/jpeg")
            if u.path == "/phone":
                with open(os.path.join(APP, "phone.html"), encoding="utf-8") as f:
                    return self.send(200, f.read().replace("__TOKEN__", TOKEN).encode("utf-8"), "text/html; charset=utf-8")
            if u.path == "/api/phone":
                phoneweb.PHONE.refresh()
                people = [{"id": p["id"], "name": p["name"], "count": len(p["photos"])} for p in JOB.snapshot(0, -1).get("people", [])]
                return self.send(200, {"phone": phoneweb.PHONE.snapshot(), "rewind": phoneweb.REWIND.snapshot(), "people": people})
            if u.path == "/rewind/poster" and phoneweb.REWIND.poster and os.path.exists(phoneweb.REWIND.poster):
                with open(phoneweb.REWIND.poster, "rb") as f:
                    return self.send(200, f.read(), "image/jpeg")
            if u.path == "/text":
                with open(os.path.join(APP, "text.html"), encoding="utf-8") as f:
                    return self.send(200, f.read().replace("__TOKEN__", TOKEN).encode("utf-8"), "text/html; charset=utf-8")
            if u.path == "/api/text":
                query = q.get("q", [""])[0]
                return self.send(200, TEXT.search(query) if query else TEXT.snapshot())
            m = re.fullmatch(r"/t(thumb|full)/(\d+)", u.path)
            if m and int(m.group(2)) < len(TEXT.files):
                img = imread(TEXT.files[int(m.group(2))], 420 if m.group(1) == "thumb" else 2200)
                return self.send(200, cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, 88])[1].tobytes(), "image/jpeg")
            if u.path == "/api/state":
                return self.send(200, JOB.snapshot(int(q.get("since", ["0"])[0]), int(q.get("v", ["-1"])[0])))
            m = re.fullmatch(r"/(thumb|full)/(\d+)", u.path)
            if m:
                path = JOB.files[int(m.group(2))]
                if m.group(1) == "thumb":
                    with open(thumb_file(path), "rb") as f:
                        return self.send(200, f.read(), "image/jpeg")
                img = imread(path, 2000)
                return self.send(200, cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, 90])[1].tobytes(), "image/jpeg")
            m = re.fullmatch(r"/fit/(\d+)", u.path)
            if m:                                           # whole photo, with the chosen person's face marked
                i = int(m.group(1))
                img = imread(JOB.files[i], 560)
                deck = q.get("d", [""])[0]
                c = JOB.clusters.get(int(deck)) if deck.isdigit() else None
                if c and i in c.photos:
                    h, w = img.shape[:2]
                    x1, y1, x2, y2 = c.photos[i]
                    px, py = (x2 - x1) * 0.12, (y2 - y1) * 0.12
                    cv2.rectangle(img, (int((x1 - px) * w), int((y1 - py) * h)), (int((x2 + px) * w), int((y2 + py) * h)),
                                  (84, 180, 255), max(2, w // 180), cv2.LINE_AA)
                return self.send(200, cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, 85])[1].tobytes(), "image/jpeg")
            m = re.fullmatch(r"/face/(\d+)", u.path)
            if m and int(m.group(1)) in JOB.clusters and JOB.clusters[int(m.group(1))].cover:
                return self.send(200, JOB.clusters[int(m.group(1))].cover, "image/jpeg")
            return self.send(404, {"error": "not found"})
        except Exception as e:
            traceback.print_exc()
            return self.send(500, {"error": str(e)})

    def do_POST(self):
        u = urlparse(self.path)
        if not self.allowed(parse_qs(u.query)):
            return self.send(403, {"error": "forbidden"})
        try:
            n = int(self.headers.get("Content-Length") or 0)
            body = json.loads(self.rfile.read(n) or b"{}")
            if u.path == "/api/pick":
                JOB.date_from = _day(body.get("from")); JOB.date_to = _day(body.get("to"))
                folder = pick_folder()
                if folder and os.path.isdir(folder):
                    SHARE.stop()
                    JOB.open_folder(folder)
                return self.send(200, {"folder": folder})
            if u.path == "/api/phone":
                P, op = phoneweb.PHONE, body.get("op")
                if op == "find": P.find(body.get("device"), body.get("from"), body.get("to"))
                elif op == "copy": P.copy()
                elif op == "pause": P.pause()
                elif op == "stop": P.stop()
                elif op == "dest":
                    d = pick_folder()
                    if d and os.path.isdir(d): P.dest = os.path.normpath(d)
                elif op == "open": system.open_path(P.dest)
                elif op == "sort" and os.path.isdir(P.dest):
                    JOB.open_folder(P.dest)
                return self.send(200, {"ok": True})
            if u.path == "/api/rewind":
                R, op = phoneweb.REWIND, body.get("op")
                if op == "folder":
                    d = pick_folder()
                    if d and os.path.isdir(d): R.folder = os.path.normpath(d)
                    return self.send(200, {"folder": getattr(R, "folder", "")})
                if op == "make":
                    chosen = None
                    if str(body.get("person") or "").isdigit():
                        who = next((p for p in JOB.snapshot(0, -1).get("people", []) if p["id"] == int(body["person"])), None)
                        chosen = JOB.paths(who["photos"]) if who else None
                    R.make(getattr(R, "folder", ""), body.get("kind", "video"), body.get("style", "film"), body.get("size", "phone"),
                           int(body.get("count", 24)), int(body.get("year") or 0), body.get("music"), paths=chosen)
                if op == "open": system.open_path(R.out_dir)
                return self.send(200, {"ok": True, "folder": getattr(R, "folder", "")})
            if u.path == "/api/open_folder":
                JOB.date_from = _day(body.get("from")); JOB.date_to = _day(body.get("to"))
                if os.path.isdir(body.get("folder", "")):
                    JOB.open_folder(os.path.normpath(body["folder"]))
                    return self.send(200, {"ok": True})
                return self.send(400, {"error": "folder not found"})
            if u.path == "/api/start":
                SHARE.stop()
                return self.send(200, {"ok": JOB.start(body.get("strictness", 0.40))})
            if u.path == "/api/stop":
                JOB.stop_flag = True
                return self.send(200, {"ok": True})
            if u.path == "/api/rename":
                c = JOB.clusters.get(int(body["id"]))
                if c:
                    with JOB.lock:
                        c.name = str(body["name"]).strip()[:40] or None
                        extras.remember(DATA, c.name, c.centroid)
                        JOB.version += 1
                return self.send(200, {"ok": bool(c)})
            if u.path == "/api/export":
                dest = JOB.export(body["ids"], body.get("name", "Photos"))
                if dest:
                    system.open_path(dest)
                return self.send(200, {"folder": dest})
            if u.path == "/api/zip":
                dest = JOB.make_zip(body["ids"], body.get("name", "Photos"))
                if dest:
                    system.reveal(dest)
                return self.send(200, {"file": dest})
            if u.path == "/api/copy":
                n = JOB.copy_files(body["ids"])
                if n and body.get("whatsapp"):
                    try:
                        system.open_path("whatsapp:")
                    except OSError:
                        system.open_path("https://web.whatsapp.com")
                return self.send(200, {"copied": n})
            if u.path in ("/api/album", "/api/reel"):
                paths = JOB.paths(body["ids"])
                if not paths:
                    return self.send(200, {"file": None})
                kind = "album" if u.path.endswith("album") else "reel"
                dest = os.path.join(JOB.out_dir(), f"{JOB.safe(body.get('name', 'Photos'))} {kind} {time.strftime('%H%M%S')}.{'pdf' if kind == 'album' else 'mp4'}")
                if kind == "album":
                    extras.make_album(paths, str(body.get("name", "Photos"))[:40], dest)
                else:
                    extras.make_reel(paths, dest)
                system.reveal(dest)
                JOB.log(f"Made {os.path.basename(dest)}")
                return self.send(200, {"file": dest})
            if u.path == "/api/pictures":
                kind = body.get("kind")
                if kind not in looks.USES:
                    return self.send(400, {"error": "unknown kind"})
                ids = [i for i in map(int, body["ids"]) if 0 <= i < len(JOB.files) and JOB.nfaces.get(i, 0) >= 1]
                person = JOB.clusters.get(int(body["person"])) if body.get("person") else None
                if kind == "dp" and person is None:
                    ids = [i for i in ids if JOB.nfaces.get(i) == 1]
                boxes = {i: person.photos[i] for i in ids if i in person.photos} if person and kind == "dp" else None
                if boxes is not None:
                    ids = [i for i in ids if i in boxes]
                if not ids:
                    return self.send(200, {"made": 0})
                label = {"dp": "DP", "status": "Status", "post": "Post"}[kind]
                dest = os.path.join(JOB.out_dir(), f"{JOB.safe(body.get('name', 'Photos'))} {label} {time.strftime('%H%M%S')}")
                made = looks.best_pictures({i: JOB.files[i] for i in ids}, dict(JOB.sharp), kind, dest, JOB.load_engine(), boxes, log=JOB.log)
                if made:
                    system.open_path(dest)
                    JOB.log(f"Made {made} {label} pictures")
                return self.send(200, {"made": made, "folder": dest if made else None})
            if u.path == "/api/share":
                if body.get("action") == "start":
                    SHARE.start()
                elif body.get("action") == "stop":
                    SHARE.stop()
                return self.send(200, SHARE.status())
            if u.path == "/api/everyone":
                root, n = JOB.export_everyone()
                if root:
                    system.open_path(root)
                return self.send(200, {"folder": root, "people": n})
            if u.path.startswith("/api/cloud"):
                what = u.path[len("/api/cloud"):].strip("/")
                try:
                    if what == "login":
                        CLOUD.login(str(body.get("user", "")), str(body.get("password", "")))
                    elif what == "signup":
                        CLOUD.signup(str(body.get("user", "")), str(body.get("password", "")))
                    elif what == "logout":
                        CLOUD.logout()
                    elif what == "upload":
                        paths = JOB.paths(body["ids"]) if body.get("ids") is not None else list(JOB.files)
                        CLOUD.upload(body["group"], paths)
                    elif what == "download":
                        folder = pick_folder()
                        if folder:
                            CLOUD.download(body["group"], folder)
                    elif what == "stop":
                        CLOUD.stop_flag = True
                    elif not what:
                        if CLOUD.user and not CLOUD.fresh:
                            CLOUD.refresh()
                    elif what == "create":
                        gid = CLOUD.create(str(body.get("name", "")), str(body.get("me", "")), body.get("days", 30))
                        return self.send(200, dict(CLOUD.status(), made=gid))
                    elif what == "invite":
                        return self.send(200, dict(CLOUD.status(), invite=CLOUD.invite(body["group"])))
                    elif what == "stage":
                        CLOUD.stage(body["data"], bool(body.get("first")), bool(body.get("new", True)), str(body.get("name", "")))
                    elif what == "info":
                        return self.send(200, dict(CLOUD.status(), info=CLOUD.info(body["group"])))
                    elif what in ("setting", "newcode", "member", "remove", "delete"):
                        CLOUD.manage(body["group"], what, body)
                    elif what == "send":
                        CLOUD.send_staged(body["group"])
                except cloud.CloudError as e:
                    return self.send(200, dict(CLOUD.status(), error=str(e)))
                return self.send(200, CLOUD.status())
            if u.path.startswith("/api/drive/"):
                what = u.path.rsplit("/", 1)[1]
                try:
                    if what == "scan":
                        DRIVE.scan(str(body.get("link", "")))
                    elif what == "stop":
                        DRIVE.stop_flag = True
                    elif what == "select":
                        items = DRIVE.select([int(x) for x in body["people"]], body.get("mode", "any"))
                        return self.send(200, {"total": len(items), "ids": [f["id"] for f in items[:60]]})
                    elif what == "selfie":
                        return self.send(200, {"people": DRIVE.selfie(base64.b64decode(body["image"]))})
                    elif what == "save":
                        folder = pick_folder()
                        if folder:
                            DRIVE.download([int(x) for x in body["people"]], body.get("mode", "any"), body.get("arrange", "none"), folder)
                except ValueError as e:
                    return self.send(200, {"error": str(e)})
                return self.send(200, {"ok": True})
            if u.path == "/api/model":
                if "accurate" in body and bool(body["accurate"]) != accurate():
                    if (JOB.thread and JOB.thread.is_alive()) or DRIVE.snapshot().get("state", {}).get("phase") in ("listing", "reading", "saving"):
                        return self.send(200, {"accurate": accurate(), "error": "Please wait for the current work to finish"})
                    if body["accurate"]:
                        try:
                            accurate_model(JOB.log)
                        except Exception as e:
                            traceback.print_exc()
                            return self.send(200, {"accurate": False, "error": "Could not get the model. Check the internet and try again."})
                    set_accurate(bool(body["accurate"]))
                    DRIVE.people = []
                    if JOB.folder:
                        JOB.open_folder(JOB.folder)          # old results were made with the other model
                return self.send(200, {"accurate": accurate()})
            if u.path == "/api/selfie":
                try:
                    return self.send(200, {"people": JOB.find_me(base64.b64decode(body["image"]))})
                except ValueError as e:
                    return self.send(200, {"error": str(e)})
            if u.path.startswith("/api/text/"):
                what = u.path.rsplit("/", 1)[1]
                try:
                    if what == "pick":
                        folder = pick_folder()
                        if folder:
                            TEXT.start(folder)
                    elif what == "stop":
                        TEXT.stop_flag = True
                    elif what in ("reveal", "copy"):
                        i = int(body["i"])
                        if 0 <= i < len(TEXT.files):
                            system.reveal(TEXT.files[i]) if what == "reveal" else system.copy_files([TEXT.files[i]])
                except (ValueError, RuntimeError) as e:
                    return self.send(200, {"error": str(e)})
                return self.send(200, {"ok": True})
            if u.path == "/api/merge":
                return self.send(200, {"id": JOB.join_people(body["ids"])})
            if u.path == "/api/reveal":
                system.reveal(JOB.files[int(body["photo"])])
                return self.send(200, {"ok": True})
            return self.send(404, {"error": "not found"})
        except Exception as e:
            traceback.print_exc()
            return self.send(500, {"error": str(e)})


def self_test():
    """Used by the build: everything imports, the models load and run."""
    import tempfile
    from PIL import Image
    engine = JOB.load_engine()
    engine.get(np.zeros((480, 640, 3), np.uint8))
    import segno, cloud as c
    c.scramble(c._rotation(bytes(16)), np.ones(512, np.float32))
    p = os.path.join(tempfile.mkdtemp(), "a.jpg")
    Image.new("RGB", (640, 480), (90, 90, 90)).save(p)
    from ai_edge_litert.interpreter import Interpreter
    Interpreter(model_path=os.path.join(APP, "models", "nima_aesthetic_fp16.tflite")).allocate_tensors()
    assert os.path.exists(os.path.join(APP, "ui.html")) and os.path.exists(os.path.join(APP, "text.html")) and os.path.exists(os.path.join(APP, "phone.html"))
    TEXT.read(np.full((200, 600, 3), 255, np.uint8))        # the text reader and its models start
    print("SELF TEST OK")


def main():
    if "--self-test" in sys.argv:
        try:
            self_test()
        except BaseException:
            _crash(*sys.exc_info())
        sys.stdout.flush()
        os._exit(0)
    srv = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    url = f"http://127.0.0.1:{srv.server_address[1]}/?t={TOKEN}"
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    threading.Thread(target=JOB.load_engine, daemon=True).start()
    if "--server-only" in sys.argv:                       # used for testing
        with open(os.path.join(DATA, "url.txt"), "w") as f:
            f.write(url)
        while True:
            time.sleep(3600)
    edge = system.app_browser()
    if edge:
        proc = subprocess.Popen([edge, f"--app={url}", f"--user-data-dir={os.path.join(DATA, 'window')}",
                                 "--window-size=1440,920", "--start-maximized", "--no-first-run", "--no-default-browser-check"])
        started = time.time()
        proc.wait()
        if time.time() - started < 8:                     # Edge handed over to an already-running window
            while time.time() - LAST_SEEN[0] < 120:
                time.sleep(5)
    else:
        import webbrowser
        webbrowser.open(url)
        while time.time() - LAST_SEEN[0] < 600:
            time.sleep(5)
    JOB.stop_flag = True


if __name__ == "__main__":
    main()
