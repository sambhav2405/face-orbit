"""Find people in a shared Google Drive folder without saving the folder.

Only small previews are read (kept in memory, never written to disk) to find faces. Original files are downloaded
only for the photos you choose. Works with links shared as "anyone with the link"."""
import hashlib, html, io, json, os, pickle, re, threading, time, urllib.error, urllib.request
from concurrent.futures import ThreadPoolExecutor

import cv2
import numpy as np
from PIL import Image

import system

IMAGES = (".jpg", ".jpeg", ".png", ".webp")
MAX_FILES = 30000
ID = re.compile(r"^[\w-]{10,100}$")


def folder_id(link):
    m = re.search(r"/folders/([\w-]{10,100})", link) or re.search(r"[?&]id=([\w-]{10,100})", link)
    if not m and "drive.google.com" not in link and ID.match(link.strip()):
        return link.strip()
    return m.group(1) if m else None


def fetch(url, tries=4):
    for n in range(tries):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0 FaceOrbit"})
            with urllib.request.urlopen(req, timeout=60) as r:
                return r.read(), r.headers.get("Content-Type", "")
        except urllib.error.HTTPError as e:
            if e.code not in (429, 500, 502, 503) or n == tries - 1:
                raise
        except OSError:
            if n == tries - 1:
                raise
        time.sleep(2 * (n + 1) ** 2)                      # Google asks us to slow down


def listing(fid):
    page = fetch(f"https://drive.google.com/embeddedfolderview?id={fid}")[0].decode("utf-8", "replace")
    title = re.search(r"<title>(.*?)</title>", page, re.S)
    rows = re.findall(r'id="entry-([\w-]+)".*?href="([^"]+)".*?flip-entry-title">(.*?)</div>', page, re.S)
    return (html.unescape(title.group(1)) if title else "Drive folder",
            [(i, "/folders/" in u, html.unescape(n)) for i, u, n in rows])


def safe(name):
    return re.sub(r'[\\/:*?"<>|\x00-\x1f]', "_", str(name)).strip(" .")[:80] or "Photos"


def place_of(data):
    """A place folder name from the GPS position stored inside an original photo (about 1 km squares)."""
    try:
        gps = Image.open(io.BytesIO(data)).getexif().get_ifd(0x8825)
        def deg(v, ref):
            d = float(v[0]) + float(v[1]) / 60 + float(v[2]) / 3600
            return -d if ref in ("S", "W") else d
        return f"{deg(gps[2], gps[1]):.2f}, {deg(gps[4], gps[3]):.2f}"
    except Exception:
        return "No location saved"


class Finder:
    def __init__(self, job, data_dir):
        self.job = job
        self.dir = data_dir
        self.lock = threading.RLock()
        self.stop_flag = False
        self.clear()

    def clear(self):
        self.title, self.files, self.faces, self.people = "", [], {}, []
        self.recent = []                 # ids of the previews read last, for the globe on screen
        self.state = {"phase": "idle", "done": 0, "total": 0, "message": "", "folders": 0, "failed": 0}

    def busy(self):
        return self.state["phase"] in ("listing", "reading", "saving")

    def snapshot(self):
        with self.lock:
            return {"title": self.title, "state": dict(self.state), "photos": len(self.files), "recent": list(self.recent),
                    "people": [{"n": n, "count": len(p["photos"])} for n, p in enumerate(self.people)]}

    # ------------------------------------------------------------ reading
    def scan(self, link):
        fid = folder_id(link)
        if not fid:
            raise ValueError("This is not a Google Drive folder link")
        if self.busy():
            raise ValueError("Please wait, or press Stop first")
        self.clear()
        self.stop_flag = False
        self.state["phase"] = "listing"
        threading.Thread(target=self._scan, args=(fid,), daemon=True).start()

    def _scan(self, fid):
        try:
            self._list(fid)
            if not self.files:
                raise ValueError("No photos found. Is the folder shared as 'Anyone with the link'?")
            self._read(fid)
            self._group()
            self.state["phase"] = "stopped" if self.stop_flag else "ready"
            self.state["message"] = f"{len(self.people)} people found in {self.state['done']} photos"
        except ValueError as e:
            self.state.update(phase="error", message=str(e))
        except Exception as e:
            self.state.update(phase="error", message=f"Could not read the folder ({type(e).__name__}). Check the link and the internet.")
        self.job.log("Drive: " + self.state["message"])

    def _list(self, fid):
        queue, seen = [(fid, "")], set()
        while queue and not self.stop_flag and len(self.files) < MAX_FILES:
            f, path = queue.pop(0)
            if f in seen:
                continue
            seen.add(f)
            title, rows = listing(f)
            if not path:
                self.title = title
            for i, is_folder, name in rows:
                if is_folder:
                    queue.append((i, f"{path}/{safe(name)}"))
                elif name.lower().endswith(IMAGES):
                    self.files.append({"id": i, "name": name, "path": path.strip("/")})
            self.state["folders"] = len(seen)
            self.state["total"] = len(self.files)

    def _read(self, fid):
        engine = self.job.load_engine()
        cache_file = os.path.join(self.dir, ("hq-" if os.path.exists(os.path.join(self.dir, "accurate.txt")) else "") + f"drive-{hashlib.sha1(fid.encode()).hexdigest()[:16]}.pkl")
        try:
            with open(cache_file, "rb") as f:
                cache = pickle.load(f)                    # face numbers only, no pictures
        except Exception:
            cache = {}
        self.state.update(phase="reading", total=len(self.files))

        def preview(item):
            if item["id"] in cache or self.stop_flag:
                return item, None, True
            try:
                data, kind = fetch(f"https://drive.google.com/thumbnail?id={item['id']}&sz=w1600")
                img = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR) if kind.startswith("image") else None
                return item, img, img is not None
            except Exception:
                return item, None, False

        with ThreadPoolExecutor(max_workers=8) as pool:
            for start in range(0, len(self.files), 32):
                if self.stop_flag:
                    break
                for item, img, ok in pool.map(preview, self.files[start:start + 32]):
                    if self.stop_flag:
                        break
                    if img is not None:
                        found = engine.get(img)
                        cache[item["id"]] = [(f.normed_embedding.astype(np.float32), float((f.bbox[2] - f.bbox[0]) / img.shape[1]),
                                              self.job.face_crop(img, f.bbox)) for f in found
                                             if f.det_score >= 0.6 and (f.bbox[2] - f.bbox[0]) >= 0.025 * img.shape[1]]
                    elif not ok:
                        self.state["failed"] += 1
                    if img is not None:
                        self.recent = (self.recent + [item["id"]])[-48:]
                    self.state["done"] += 1
                if start % 320 == 0:
                    self._save(cache_file, cache)
        self._save(cache_file, cache)
        self.faces = {f["id"]: cache[f["id"]] for f in self.files if f["id"] in cache}

    @staticmethod
    def _save(path, cache):
        # face crops are tiny pictures of faces, used to show the people; previews themselves are never kept
        with open(path + ".tmp", "wb") as f:
            pickle.dump(cache, f)
        os.replace(path + ".tmp", path)

    def _group(self, strict=0.42):
        groups = []
        for pid, faces in self.faces.items():
            used = set()
            for emb, width, crop in sorted(faces, key=lambda x: -x[1]):
                best, score = None, strict
                for k, g in enumerate(groups):
                    if k not in used and (s := float(emb @ g["centre"])) > score:
                        best, score = k, s
                if best is None:
                    groups.append({"sum": np.zeros(512, np.float32), "centre": emb, "photos": set(), "size": 0, "crop": None})
                    best = len(groups) - 1
                g = groups[best]
                g["sum"] += emb
                g["centre"] = g["sum"] / (np.linalg.norm(g["sum"]) + 1e-9)
                g["photos"].add(pid)
                if width > g["size"] and crop:
                    g["size"], g["crop"] = width, crop
                used.add(best)
        with self.lock:
            self.people = sorted((g for g in groups if len(g["photos"]) >= 3 and g["crop"]), key=lambda g: -len(g["photos"]))

    # ------------------------------------------------------------ choosing
    def select(self, people, mode):
        """mode: any = a photo with at least one of them; together = all of them; alone = only that one face."""
        sets = [self.people[n]["photos"] for n in people if 0 <= n < len(self.people)]
        if not sets:
            return []
        ids = set.intersection(*sets) if mode == "together" else set.union(*sets)
        if mode == "alone":
            ids = {i for i in ids if len(self.faces.get(i, [])) == 1}
        return [f for f in self.files if f["id"] in ids]

    def selfie(self, data):
        img = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
        if img is None:
            raise ValueError("This picture could not be opened")
        s = 1280 / max(img.shape[:2])
        if s < 1:
            img = cv2.resize(img, None, fx=s, fy=s)
        faces = self.job.load_engine().get(img)
        if not faces:
            raise ValueError("No face found in this picture")
        me = max(faces, key=lambda f: f.bbox[2] - f.bbox[0]).normed_embedding
        return [n for n, g in enumerate(self.people) if float(me @ g["centre"]) >= 0.45]

    # ------------------------------------------------------------ saving only what was chosen
    def download(self, people, mode, arrange, folder):
        items = self.select(people, mode)
        if not items:
            raise ValueError("No photos match this choice")
        if self.busy():
            raise ValueError("Please wait for the current work to finish")
        self.stop_flag = False
        self.state.update(phase="saving", done=0, total=len(items), failed=0)
        root = os.path.join(folder, safe(self.title) + time.strftime(" %H%M%S"))

        def one(item):
            if self.stop_flag:
                return
            try:
                data, kind = fetch(f"https://drive.usercontent.google.com/download?id={item['id']}&export=download&confirm=t")
                if kind.startswith("text/html"):
                    raise ValueError("not a file")        # Google showed a page instead (limit or no permission)
                sub = place_of(data) if arrange == "place" else item["path"] if arrange == "folder" else ""
                if arrange == "date":
                    try:
                        sub = str(Image.open(io.BytesIO(data)).getexif().get_ifd(0x8769)[36867])[:10].replace(":", "-")
                    except Exception:
                        sub = "No date saved"
                dest = os.path.join(root, *[safe(x) for x in sub.split("/") if x])
                os.makedirs(dest, exist_ok=True)
                stem, ext = os.path.splitext(safe(item["name"]))
                out, k = os.path.join(dest, stem + ext), 1
                with self.lock:
                    while os.path.exists(out):
                        k += 1
                        out = os.path.join(dest, f"{stem}_{k}{ext}")
                    with open(out, "wb") as f:
                        f.write(data)
            except Exception:
                self.state["failed"] += 1
            self.state["done"] += 1

        def run():
            os.makedirs(root, exist_ok=True)
            with ThreadPoolExecutor(max_workers=4) as pool:
                list(pool.map(one, items))
            saved = self.state["done"] - self.state["failed"]
            self.state.update(phase="ready", message=f"{saved} photos saved in {root}" + (f", {self.state['failed']} failed" if self.state["failed"] else ""))
            self.job.log("Drive: " + self.state["message"])
            try:
                system.open_path(root)
            except OSError:
                pass

        threading.Thread(target=run, daemon=True).start()
