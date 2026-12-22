"""Face Orbit groups from the laptop: the same account, encryption and face scrambling as the phone app.
The password is only used to make keys and is never written to disk."""
import base64, hashlib, hmac, io, json, math, os, re, shutil, struct, tempfile, threading, time, urllib.request, urllib.error

import numpy as np
import segno
import system
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from PIL import Image, ImageOps

SERVER = "https://faceorbit-groups.jainsambhav877.workers.dev"
VIDEOS = (".mp4", ".mov", ".m4v", ".3gp", ".webm", ".mkv")
PART = 8 * 1024 * 1024


def _protect(data, undo=False):
    """On Windows the saved login is locked to this Windows account (DPAPI); elsewhere only the file mode protects it."""
    if os.name != "nt":
        return data
    import ctypes
    from ctypes import wintypes

    class Blob(ctypes.Structure):
        _fields_ = [("n", wintypes.DWORD), ("p", ctypes.POINTER(ctypes.c_char))]

    buf = ctypes.create_string_buffer(data, len(data))
    inp, out = Blob(len(data), ctypes.cast(buf, ctypes.POINTER(ctypes.c_char))), Blob()
    crypt = ctypes.windll.crypt32
    call_ = crypt.CryptUnprotectData if undo else crypt.CryptProtectData
    if not call_(ctypes.byref(inp), None, None, None, None, 0, ctypes.byref(out)):
        raise OSError("Could not protect the saved login")
    result = ctypes.string_at(out.p, out.n)
    ctypes.windll.kernel32.LocalFree(out.p)
    return result


def _location_marks(path):
    """Byte offsets of the place-where-filmed boxes inside an MP4/MOV header."""
    size, at = os.path.getsize(path), 0
    with open(path, "rb") as f:
        while at + 8 <= size:
            f.seek(at)
            head = f.read(16)
            length, kind = struct.unpack(">I4s", head[:8])
            if length == 1:
                length = struct.unpack(">Q", head[8:16])[0]
            elif length == 0:
                length = size - at
            if length < 8:
                break
            if kind == b"moov":
                f.seek(at)
                moov = f.read(length)
                found = []
                for mark in (b"\xa9xyz", b"loci"):
                    i = moov.find(mark)
                    while i >= 0:
                        found.append(at + i)
                        i = moov.find(mark, i + 4)
                return found
            at += length
    return []


def video_parts(path):
    """The file in pieces of PART bytes, with the filming place blanked out."""
    marks, at = _location_marks(path), 0
    with open(path, "rb") as f:
        while True:
            piece = bytearray(f.read(PART))
            if not piece:
                return
            for m in marks:
                for j in range(4):
                    if at <= m + j < at + len(piece):
                        piece[m + j - at] = b"free"[j]
            at += len(piece)
            yield bytes(piece)


def video_thumb(path):
    import cv2
    cap = cv2.VideoCapture(path)
    ok, frame = cap.read()
    cap.release()
    img = Image.fromarray(frame[:, :, ::-1]) if ok else Image.new("RGB", (320, 320), (40, 40, 44))
    return _jpeg(img, 320, 70)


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
    def __init__(self, job, remember=None):
        self.job = job
        self.groups = []
        self.user = None
        self.auth = self.vault = None        # made from the password; kept in memory only
        self.staged = None
        self.file = remember or os.path.join(system.data_dir() if hasattr(system, "data_dir") else
                                             os.path.dirname(os.path.abspath(__file__)), "account.dat")
        self._restore()
        self.lock = threading.Lock()
        self.work = {"running": False, "what": "", "done": 0, "total": 0, "message": ""}
        self.stop_flag = False

    # ------------------------------------------------------------ stay logged in (the password is never saved)
    def _remember(self):
        try:
            data = json.dumps({"user": self.user, "auth": self.auth, "vault": base64.b64encode(self.vault).decode()}).encode()
            with open(self.file, "wb") as f:
                f.write(_protect(data))
            os.chmod(self.file, 0o600)
        except OSError:
            pass

    def _restore(self):
        try:
            with open(self.file, "rb") as f:
                saved = json.loads(_protect(f.read(), undo=True))
            self.user, self.auth, self.vault = saved["user"], saved["auth"], base64.b64decode(saved["vault"])
        except Exception:
            pass
        self.fresh = False

    def refresh(self):
        """Reads the group list again, so groups made on the phone show up."""
        if not self.user:
            return
        r = call("POST", "/v1/account/login", self._who())
        self.groups = json.loads(unseal(self.vault, base64.b64decode(r["vault"]), "vault")) if r.get("vault") else []
        self.fresh = True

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
        self.auth, self.vault = auth, vault
        self.fresh = True
        self._remember()

    def _who(self, **more):
        return json.dumps(dict(more, user=self.user, auth=self.auth)).encode()

    # ------------------------------------------------------------ make a group, invite people
    def create(self, name, admin_name, days):
        if not self.user:
            raise CloudError("Log in first")
        name, admin_name = name.strip(), admin_name.strip()
        if not name or not admin_name:
            raise CloudError("Write a group name and your name")
        # approval needs the phone to check selfies, so a laptop group lets anyone with the invite in
        r = call("POST", "/v1/groups", self._who(name=name, adminName=admin_name, shareAll=True, approval=False,
                                                 uploadByAll=False, allowDownload=True, days=int(days)))
        group = {"groupId": r["groupId"], "name": name, "memberId": r["memberId"], "token": r["token"],
                 "key": b64u(os.urandom(16)), "admin": True}
        # add to the list saved with the account, without losing groups made meanwhile on the phone
        saved = call("POST", "/v1/account/login", self._who())
        groups = json.loads(unseal(self.vault, base64.b64decode(saved["vault"]), "vault")) if saved.get("vault") else []
        groups.append(group)
        text = json.dumps(groups).encode()
        call("POST", "/v1/account/vault", self._who(vault=base64.b64encode(seal(self.vault, text, "vault")).decode()))
        self.groups = groups
        return group["groupId"]

    def invite(self, gid):
        group, _ = self._group(gid)
        info = call("GET", "/v1/group", token=group["token"])
        link = f"{SERVER}/j#{info['group']['code']}.{group['key'].rstrip('=')}"
        qr = segno.make(link, error="m").png_data_uri(scale=6, border=3)
        return {"link": link, "qr": qr, "name": group["name"], "photos": info["group"].get("photos", 0)}

    def signup(self, user, password):
        name = user.strip()
        if not re.fullmatch(r"[A-Za-z0-9_.]{4,24}", name):
            raise CloudError("User name: 4 to 24 letters or numbers, no spaces")
        if len(password) < 8:
            raise CloudError("Password needs at least 8 characters")
        name, auth, _ = account_keys(name, password)
        call("POST", "/v1/account/new", json.dumps({"user": name, "auth": auth}).encode())
        self.login(name, password)

    def logout(self):
        self.stop_flag = True
        self.user, self.groups = None, []
        self.auth = self.vault = None
        try:
            os.remove(self.file)
        except OSError:
            pass

    # ------------------------------------------------------------ settings of one group
    def info(self, gid):
        group, _ = self._group(gid)
        r = call("GET", "/v1/group", token=group["token"])
        g = r["group"]
        return {"admin": r["me"]["role"] == "admin", "canUpload": r["me"].get("canUpload"), "photos": g.get("photos", 0),
                "mb": round(g.get("bytes", 0) / 1e6), "settings": {k: g.get(k) for k in
                ("shareAll", "approval", "uploadByAll", "allowDownload", "closed")},
                "members": [{"id": m["id"], "name": m["name"], "status": m["status"], "canUpload": m["canUpload"]}
                            for m in r.get("members", []) if m["role"] != "admin"]}

    def manage(self, gid, what, body):
        group, _ = self._group(gid)
        token = group["token"]
        if what == "setting" and body.get("key") in ("shareAll", "approval", "uploadByAll", "allowDownload", "closed"):
            call("POST", "/v1/group", json.dumps({body["key"]: bool(body["value"])}).encode(), token)
        elif what == "newcode":
            call("POST", "/v1/group", json.dumps({"newCode": True}).encode(), token)
        elif what == "member":
            call("POST", f"/v1/members/{body['member']}", json.dumps({"canUpload": bool(body["value"])}).encode(), token)
        elif what == "remove":
            while call("DELETE", f"/v1/members/{body['member']}", token=token).get("more"):
                pass
        elif what == "delete":
            while call("DELETE", "/v1/group", token=token).get("more"):
                pass
            self.refresh()
            self.groups = [g for g in self.groups if g["groupId"] != gid]
            text = json.dumps(self.groups).encode()
            call("POST", "/v1/account/vault", self._who(vault=base64.b64encode(seal(self.vault, text, "vault")).decode()))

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
    def upload(self, gid, paths, cleanup=None):
        group, key = self._group(gid)
        if not paths:
            raise CloudError("There are no photos to upload")

        def go():
            info = call("GET", "/v1/group", token=group["token"])
            if not info["me"].get("canUpload"):
                return "The admin has not allowed you to upload to this group"
            self.work["total"] = len(paths)
            engine = getattr(self.job, "load_fast", None) or self.job.load_engine
            engine = engine()
            rounds = _rotation(key)
            sent = had = failed = 0
            for path in paths:
                if self.stop_flag:
                    break
                try:
                    if path.lower().endswith(VIDEOS):
                        added = self._send_video(group, key, path)
                        sent += added
                        had += not added
                        self.work["done"] += 1
                        continue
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
                    self.work["done"] += 1
                    if any(w in str(e) for w in ("full", "ended", "member", "allowed", "Too many")):
                        return f"{sent} photos added, then stopped: {e}"
                    failed += 1
                except Exception:
                    failed += 1
                self.work["done"] += 1
            return f"{sent} added to {group['name']}" + (f", {had} were already there" if had else "") + (f", {failed} failed" if failed else "")

        def go_then_clean():
            try:
                return go()
            finally:
                if cleanup:
                    shutil.rmtree(cleanup, ignore_errors=True)

        self._begin("Uploading", go_then_clean)

    def _send_video(self, group, key, path):
        digest = hmac.new(key, digestmod=hashlib.sha256)
        for piece in video_parts(path):
            digest.update(piece)
        n = max(1, math.ceil(os.path.getsize(path) / PART))
        pid = None
        try:
            for k, piece in enumerate(video_parts(path)):
                if self.stop_flag:
                    raise CloudError("Stopped")
                self.work["what"] = f"Uploading video part {k + 1} / {n},"
                sealed = seal(key, piece, f"video:{k}:{n}")
                if k == 0:
                    meta = json.dumps({"hash": digest.hexdigest(), "video": n, "faces": [],
                                       "thumb": base64.b64encode(seal(key, video_thumb(path), "thumb")).decode()}).encode()
                    r = call("POST", "/v1/photos", struct.pack(">I", len(meta)) + meta + sealed, token=group["token"])
                    if r.get("duplicate"):
                        return False
                    pid = r["id"]
                else:
                    call("POST", f"/v1/photos/{pid}/part?n={k}", sealed, token=group["token"])
        except Exception:
            if pid:
                try:
                    call("DELETE", f"/v1/photos/{pid}", token=group["token"])
                except CloudError:
                    pass
            raise
        finally:
            self.work["what"] = "Uploading"
        return True

    def stage(self, data, first, new=True, name=""):
        """The window hands over chosen photos one at a time, so any number fits; they wait in a temporary folder."""
        if self.work["running"]:
            raise CloudError("Please wait for the current transfer to finish")
        if first or not self.staged:
            if self.staged:
                shutil.rmtree(self.staged, ignore_errors=True)
            self.staged = tempfile.mkdtemp(prefix="faceorbit-")
        ext = os.path.splitext(name)[1].lower()
        ext = ext if ext in VIDEOS else ".img"
        count = len(os.listdir(self.staged))
        last = sorted(os.listdir(self.staged))[-1] if count else None
        target = f"{count:06d}{ext}" if new or not last else last
        with open(os.path.join(self.staged, target), "ab") as out:
            out.write(base64.b64decode(data))

    def send_staged(self, gid):
        if not self.staged:
            raise CloudError("Choose some photos")
        folder, self.staged = self.staged, None
        self.upload(gid, sorted(os.path.join(folder, n) for n in os.listdir(folder)), cleanup=folder)

    # ------------------------------------------------------------ download
    def download(self, gid, folder):
        group, key = self._group(gid)

        def go():
            ids, before = [], None
            while True:
                page = call("GET", "/v1/photos" + (f"?before={before}" if before else ""), token=group["token"])
                ids += [(p["id"], p.get("video", 0)) for p in page["photos"]]
                before = page.get("next")
                if not before:
                    break
            name = "".join(c for c in group["name"] if c.isalnum() or c in " _-").strip() or "Group"
            dest = os.path.join(folder, name)
            os.makedirs(dest, exist_ok=True)
            self.work["total"] = len(ids)
            saved = failed = 0
            for pid, parts in ids:
                if self.stop_flag:
                    break
                out = os.path.join(dest, f"fo_{''.join(c for c in pid if c.isalnum())}" + (".mp4" if parts else ".jpg"))
                try:
                    if not os.path.exists(out) and parts:
                        with open(out + ".part", "wb") as f:
                            for k in range(parts):
                                blob = call("GET", f"/v1/photos/{pid}?part={k}", token=group["token"], raw=True)
                                f.write(unseal(key, blob, f"video:{k}:{parts}"))
                        os.replace(out + ".part", out)
                        saved += 1
                    elif not os.path.exists(out):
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
            return f"{saved} new files saved in {dest}" + (f", {failed} failed" if failed else "")

        self._begin("Downloading", go)
