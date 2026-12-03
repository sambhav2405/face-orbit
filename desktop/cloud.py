"""Face Orbit groups from the laptop: the same account, encryption and face scrambling as the phone app.
The password is only used to make keys and is never written to disk."""
import base64, hashlib, hmac, io, json, math, os, struct, threading, time, urllib.request, urllib.error

import numpy as np
import system
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from PIL import Image, ImageOps

SERVER = "https://faceorbit-groups.jainsambhav877.workers.dev"


def b64u(b):
    return base64.urlsafe_b64encode(b).rstrip(b"=").decode()


def account_keys(user, password):
    user = user.strip().lower()
    raw = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), ("faceorbit:" + user).encode(), 210_000, 64)
    return user, b64u(raw[:32]), raw[32:]


def seal(key, plain, kind):
    iv = os.urandom(12)
    return iv + AESGCM(key).encrypt(iv, plain, kind.encode())


def unseal(key, data, kind):
    return AESGCM(key).decrypt(data[:12], data[12:], kind.encode())


def _rotation(key):
    """Three rounds of (signs, order), drawn exactly as the phone draws them."""
    state = {"block": b"", "used": 0, "counter": 0}

    def byte():
        if state["used"] == len(state["block"]):
            state["block"] = hmac.new(key, f"face-rotation-{state['counter']}".encode(), hashlib.sha256).digest()
            state["counter"] += 1
            state["used"] = 0
        state["used"] += 1
        return state["block"][state["used"] - 1]

    rounds = []
    for _ in range(3):
        signs = np.array([-1.0 if byte() & 1 else 1.0 for _ in range(512)], np.float32)
        order = list(range(512))
        for i in range(511, 0, -1):
            j = ((byte() << 16) | (byte() << 8) | byte()) % (i + 1)
            order[i], order[j] = order[j], order[i]
        rounds.append((signs, np.array(order)))
    return rounds


def _hadamard():
    h = np.array([[1.0]], np.float32)
    while len(h) < 512:
        h = np.block([[h, h], [h, -h]])
    return h / math.sqrt(512.0)


_H = None


def scramble(rounds, emb):
    global _H
    if _H is None:
        _H = _hadamard().astype(np.float32)
    v = np.asarray(emb, np.float32)
    for signs, order in rounds:
        v = _H @ (v * signs)[order]
    return v


def face_text(rounds, emb):
    return base64.b64encode(np.clip(np.floor(scramble(rounds, emb) * 500 + 0.5), -127, 127).astype(np.int8).tobytes()).decode()


class CloudError(Exception):
    pass


def call(method, path, body=None, token=None, raw=False):
    req = urllib.request.Request(SERVER + path, data=body, method=method)
    req.add_header("User-Agent", "FaceOrbit-Desktop/1.0")
    if token:
        req.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            data = r.read()
    except urllib.error.HTTPError as e:
        try:
            message = json.loads(e.read())["error"]
        except Exception:
            message = f"Server error {e.code}"
        raise CloudError(message)
    except OSError:
        raise CloudError("No connection to the server. Check the internet.")
    return data if raw else json.loads(data)


def _jpeg(img, side, quality):
    copy = img.copy()
    copy.thumbnail((side, side), Image.LANCZOS)
    out = io.BytesIO()
    copy.save(out, "JPEG", quality=quality)          # no EXIF: location and camera details stay here
    return out.getvalue()


class Cloud:
    def __init__(self, job):
        self.job = job
        self.groups = []
        self.user = None
        self.lock = threading.Lock()
        self.work = {"running": False, "what": "", "done": 0, "total": 0, "message": ""}
        self.stop_flag = False

    def status(self):
        return {"user": self.user, "groups": [{"id": g["groupId"], "name": g["name"], "admin": g["admin"]} for g in self.groups],
                "work": dict(self.work)}

    def login(self, user, password):
        user, auth, vault = account_keys(user, password)
        r = call("POST", "/v1/account/login", json.dumps({"user": user, "auth": auth}).encode())
        groups = []
        if r.get("vault"):
            groups = json.loads(unseal(vault, base64.b64decode(r["vault"]), "vault"))
        self.user, self.groups = user, groups

    def logout(self):
        self.stop_flag = True
        self.user, self.groups = None, []

    def _group(self, gid):
        for g in self.groups:
            if g["groupId"] == gid:
                return g, base64.urlsafe_b64decode(g["key"] + "==")
        raise CloudError("Log in and choose a group")

    def _begin(self, what, target):
        with self.lock:
            if self.work["running"]:
                raise CloudError("Please wait for the current transfer to finish")
            self.work = {"running": True, "what": what, "done": 0, "total": 0, "message": ""}
        self.stop_flag = False

        def run():
            try:
                self.work["message"] = target()
            except CloudError as e:
                self.work["message"] = str(e)
            except Exception as e:
                self.work["message"] = "Something went wrong: " + type(e).__name__
            self.work["running"] = False
            self.job.log(self.work["message"])

        threading.Thread(target=run, daemon=True).start()

    # ------------------------------------------------------------ upload
    def upload(self, gid, paths):
        group, key = self._group(gid)
        if not paths:
            raise CloudError("There are no photos to upload")

        def go():
            info = call("GET", "/v1/group", token=group["token"])
            if not info["me"].get("canUpload"):
                return "The admin has not allowed you to upload to this group"
            self.work["total"] = len(paths)
            engine = self.job.load_engine()
            rounds = _rotation(key)
            sent = had = failed = 0
            for path in paths:
                if self.stop_flag:
                    break
                try:
                    with open(path, "rb") as f:
                        original = f.read()
                    img = ImageOps.exif_transpose(Image.open(io.BytesIO(original))).convert("RGB")
                    small = img.copy()
                    small.thumbnail((1280, 1280), Image.LANCZOS)
                    bgr = np.asarray(small)[:, :, ::-1].copy()
                    faces = [face_text(rounds, f.normed_embedding) for f in engine.get(bgr)
                             if f.det_score >= 0.5 and (f.bbox[2] - f.bbox[0]) >= 0.03 * bgr.shape[1]][:60]
                    meta = json.dumps({"hash": hmac.new(key, original, hashlib.sha256).hexdigest(),
                                       "thumb": base64.b64encode(seal(key, _jpeg(img, 320, 70), "thumb")).decode(),
                                       "faces": faces}).encode()
                    body = struct.pack(">I", len(meta)) + meta + seal(key, _jpeg(img, 2048, 82), "photo")
                    r = call("POST", "/v1/photos", body, token=group["token"])
                    had += bool(r.get("duplicate"))
                    sent += not r.get("duplicate")
                except CloudError as e:
                    if any(w in str(e) for w in ("full", "ended", "member", "allowed", "Too many")):
                        return f"{sent} photos added, then stopped: {e}"
                    failed += 1
                except Exception:
                    failed += 1
                self.work["done"] += 1
            return f"{sent} photos added to {group['name']}" + (f", {had} were already there" if had else "") + (f", {failed} failed" if failed else "")

        self._begin("Uploading", go)

    # ------------------------------------------------------------ download
    def download(self, gid, folder):
        group, key = self._group(gid)

        def go():
            ids, before = [], None
            while True:
                page = call("GET", "/v1/photos" + (f"?before={before}" if before else ""), token=group["token"])
                ids += [p["id"] for p in page["photos"]]
                before = page.get("next")
                if not before or len(ids) >= 3000:
                    break
            name = "".join(c for c in group["name"] if c.isalnum() or c in " _-").strip() or "Group"
            dest = os.path.join(folder, name)
            os.makedirs(dest, exist_ok=True)
            self.work["total"] = len(ids)
            saved = failed = 0
            for pid in ids:
                if self.stop_flag:
                    break
                out = os.path.join(dest, f"fo_{''.join(c for c in pid if c.isalnum())}.jpg")
                try:
                    if not os.path.exists(out):
                        data = unseal(key, call("GET", f"/v1/photos/{pid}", token=group["token"], raw=True), "photo")
                        with open(out, "wb") as f:
                            f.write(data)
                        saved += 1
                except Exception:
                    failed += 1
                self.work["done"] += 1
            try:
                system.open_path(dest)
            except OSError:
                pass
            return f"{saved} new photos saved in {dest}" + (f", {failed} failed" if failed else "")

        self._begin("Downloading", go)
