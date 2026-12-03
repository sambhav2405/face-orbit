"""Face Orbit extras: remembered names, photo quality, PDF album, auto reel, and local Wi-Fi guest sharing.
Everything runs on this laptop. Nothing is sent to the internet."""
import os, io, re, json, time, shutil, socket, secrets, zipfile, threading, subprocess, tempfile, datetime
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler
import numpy as np
import cv2
from PIL import Image, ImageDraw, ImageFont, ImageOps


# ------------------------------------------------------------------ remembered names
def load_known(data):
    try:
        with open(os.path.join(data, "known.json"), encoding="utf-8") as f:
            return {k: np.array(v, np.float32) for k, v in json.load(f).items()}
    except (OSError, ValueError):
        return {}


def remember(data, name, centroid):
    known = load_known(data)
    for k in [k for k, v in known.items() if float(v @ centroid) >= 0.5]:      # renaming replaces the old name
        del known[k]
    if name:
        known[name] = centroid
    with open(os.path.join(data, "known.json"), "w", encoding="utf-8") as f:
        json.dump({k: [round(float(x), 6) for x in v] for k, v in known.items()}, f, ensure_ascii=False)


def apply_names(data, clusters):
    taken = set()
    for name, vec in load_known(data).items():
        best = max((c for c in clusters if c.id not in taken), key=lambda c: float(c.centroid @ vec), default=None)
        if best is not None and float(best.centroid @ vec) >= 0.5:
            best.name = name
            taken.add(best.id)


def sharpness(thumb_path):
    img = cv2.imdecode(np.fromfile(thumb_path, np.uint8), cv2.IMREAD_GRAYSCALE)
    return 0.0 if img is None else float(cv2.Laplacian(img, cv2.CV_64F).var())


def dhash(thumb_path):
    img = cv2.imdecode(np.fromfile(thumb_path, np.uint8), cv2.IMREAD_GRAYSCALE)
    if img is None:
        return None
    s = cv2.resize(img, (9, 8), interpolation=cv2.INTER_AREA)
    return int("".join("1" if b else "0" for b in (s[:, 1:] > s[:, :-1]).ravel()), 2)


def similar(hashes):
    """Photos that look almost the same as another one (bursts, copies)."""
    items = sorted(hashes.items())
    out = set()
    for k, (i, a) in enumerate(items):
        for j, b in items[k + 1:k + 40]:
            if a is not None and b is not None and bin(a ^ b).count("1") <= 8:
                out |= {i, j}
    return sorted(out)


# ------------------------------------------------------------------ PDF album and reel
def taken_at(path):
    m = re.search(r"(20\d{2})(\d{2})(\d{2})[_-](\d{2})(\d{2})(\d{2})", os.path.basename(path))
    if m:
        try:
            return datetime.datetime(*map(int, m.groups())).timestamp()
        except ValueError:
            pass
    return os.path.getmtime(path)


def font(size):
    for n in ("segoeuib.ttf", "arial.ttf", "/System/Library/Fonts/Supplemental/Arial Bold.ttf", "/System/Library/Fonts/Helvetica.ttc"):
        try:
            return ImageFont.truetype(n, size)
        except OSError:
            pass
    return ImageFont.load_default()


def open_photo(path, side):
    im = Image.open(path)
    im.draft("RGB", (side, side))
    im = ImageOps.exif_transpose(im).convert("RGB")
    im.thumbnail((side, side))
    return im


def make_album(paths, title, dest):
    """A4 pages, photos in time order, a new section after a gap of 90 minutes (a new ceremony or outing)."""
    items = sorted(((taken_at(p), p) for p in paths))
    sections = [[items[0]]]
    for it in items[1:]:
        (sections[-1] if it[0] - sections[-1][-1][0] < 5400 else sections.append([]) or sections[-1]).append(it)
    W, H, bg = 1240, 1754, (22, 22, 23)
    pages = []
    cover = Image.new("RGB", (W, H), bg)
    hero = open_photo(items[len(items) // 2][1], 1100)
    cover.paste(hero, ((W - hero.width) // 2, 260))
    d = ImageDraw.Draw(cover)
    d.text((W // 2, 1500), title, font=font(76), fill=(243, 241, 238), anchor="mm")
    d.text((W // 2, 1600), f"{len(items)} photos", font=font(36), fill=(255, 180, 84), anchor="mm")
    pages.append(cover)
    for sec in sections:
        label = datetime.datetime.fromtimestamp(sec[0][0]).strftime("%d %B %Y, %I:%M %p")
        for s in range(0, len(sec), 4):
            chunk = sec[s:s + 4]
            page = Image.new("RGB", (W, H), bg)
            ImageDraw.Draw(page).text((60, 60), label, font=font(34), fill=(255, 226, 184))
            cols = 1 if len(chunk) < 3 else 2
            rows = 1 if len(chunk) == 1 else 2
            cw, ch = (W - 120 - (cols - 1) * 30) // cols, (H - 220 - (rows - 1) * 30) // rows
            for k, (_, p) in enumerate(chunk):
                im = open_photo(p, 1200)
                im.thumbnail((cw, ch))
                page.paste(im, (60 + (k % cols) * (cw + 30) + (cw - im.width) // 2, 140 + (k // cols) * (ch + 30) + (ch - im.height) // 2))
            pages.append(page)
    pages[0].save(dest, save_all=True, append_images=pages[1:], resolution=150, quality=88)


def make_reel(paths, dest):
    """Vertical 1080x1920 slideshow, silent (add music inside Instagram)."""
    ff = shutil.which("ffmpeg")
    if not ff:
        raise RuntimeError("Making a reel needs the free tool ffmpeg, which is not installed on this computer")
    paths = paths[:20]
    each, fade = 2.4, 0.5
    with tempfile.TemporaryDirectory() as tmp:
        inputs, fc, prev = [], [], "v0"
        for i, p in enumerate(paths):
            im = open_photo(p, 2200)
            back = ImageOps.fit(im, (1080, 1920)).resize((108, 192)).resize((1080, 1920), Image.BICUBIC).point(lambda v: v * 0.4)
            front = ImageOps.contain(im, (1080, 1720))
            back.paste(front, ((1080 - front.width) // 2, (1920 - front.height) // 2))
            f = os.path.join(tmp, f"{i}.jpg")
            back.save(f, quality=94)
            inputs += ["-loop", "1", "-framerate", "30", "-t", str(each), "-i", f]
            fc.append(f"[{i}:v]format=yuv420p,settb=AVTB[v{i}]")
        for i in range(1, len(paths)):
            fc.append(f"[{prev}][v{i}]xfade=transition={'fade' if i % 2 else 'slideleft'}:duration={fade}:offset={i * (each - fade):.2f}[x{i}]")
            prev = f"x{i}"
        script = os.path.join(tmp, "f.txt")
        with open(script, "w") as f:
            f.write(";".join(fc))
        r = subprocess.run([ff, "-y", "-loglevel", "error", *inputs, "-/filter_complex", script, "-map", f"[{prev}]", "-c:v", "libx264",
                            "-crf", "20", "-pix_fmt", "yuv420p", "-movflags", "+faststart", dest],
                           capture_output=True, text=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        if r.returncode:
            raise RuntimeError("Could not make the reel: " + r.stderr[-200:])


# ------------------------------------------------------------------ local Wi-Fi sharing
GUEST_PAGE = """<!doctype html><html lang="hi"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>अपनी फ़ोटो पाएँ</title><style>
*{box-sizing:border-box;margin:0}body{background:#101011;color:#f3f1ee;font:16px/1.5 system-ui,'Nirmala UI',sans-serif;padding:24px 16px 48px;text-align:center}
h1{font-size:26px;margin-bottom:8px}p{color:#a5a19b;margin-bottom:18px}
label,a.btn{display:block;background:#ffb454;color:#241503;font-weight:700;padding:16px;border-radius:14px;margin:12px auto;max-width:420px;text-decoration:none}
label.alt{background:#2b2b2d;color:#f3f1ee}input{position:absolute;opacity:0;width:1px;height:1px}
#s{min-height:24px;color:#ffe2b8}#g{display:grid;grid-template-columns:1fr 1fr;gap:8px;margin-top:16px}
#g div{position:relative}#g img{width:100%;aspect-ratio:1;object-fit:cover;border-radius:12px;background:#232325}
#g a{position:absolute;right:6px;bottom:10px;background:rgba(0,0,0,.75);color:#fff;border-radius:10px;padding:8px 12px;text-decoration:none;font-size:14px}</style></head><body>
<h1>अपनी फ़ोटो पाएँ</h1><p>एक साफ़ सेल्फ़ी दीजिए। आपको सिर्फ़ आपकी फ़ोटो दिखेंगी। सेल्फ़ी सेव नहीं होती।</p>
<label>सेल्फ़ी लीजिए<input type="file" accept="image/*" capture="user"></label>
<label class="alt">गैलरी से अपनी फ़ोटो चुनिए<input type="file" accept="image/*"></label>
<div id="s" role="status"></div><div id="z"></div><div id="g"></div>
<script>
const base=location.pathname.replace(/\\/$/,''),s=document.getElementById('s'),g=document.getElementById('g'),z=document.getElementById('z');
document.querySelectorAll('input').forEach(i=>i.onchange=async()=>{const f=i.files[0];if(!f)return;g.textContent='';z.textContent='';s.textContent='चेहरा पहचान रहे हैं...';
 try{const bmp=await createImageBitmap(f,{imageOrientation:'from-image'}),k=Math.min(1,1280/Math.max(bmp.width,bmp.height)),c=document.createElement('canvas');
 c.width=bmp.width*k;c.height=bmp.height*k;c.getContext('2d').drawImage(bmp,0,0,c.width,c.height);
 const blob=await new Promise(r=>c.toBlob(r,'image/jpeg',.9));const r=await(await fetch(base+'/match',{method:'POST',body:blob})).json();
 if(r.error){s.textContent=r.error;return}
 s.textContent=r.ids.length+' फ़ोटो मिलीं। हर फ़ोटो पर "सेव" दबाइए।';
 const a=document.createElement('a');a.className='btn';a.href=base+'/zip/'+r.token;a.textContent='सारी एक साथ (ZIP)';z.appendChild(a);
 r.ids.forEach(id=>{const d=document.createElement('div'),im=new Image(),l=document.createElement('a');im.loading='lazy';im.src=base+'/p/'+r.token+'/'+id+'?small=1';
 l.href=base+'/p/'+r.token+'/'+id;l.setAttribute('download','');l.textContent='सेव';d.append(im,l);g.appendChild(d)});
 }catch(e){s.textContent='जुड़ नहीं पाया। वही Wi-Fi चालू रखिए और दोबारा कोशिश कीजिए।'}i.value=''});
</script></body></html>"""


class LanServer(ThreadingHTTPServer):
    allow_reuse_address = False      # on Windows, reuse would let two programs share a port and guests reach the wrong one


class Share:
    def __init__(self, job):
        self.job, self.srv, self.url, self.code = job, None, "", ""
        self.sessions, self.tries, self.guests = {}, {}, 0

    def lan_ip(self):
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            s.connect(("10.255.255.255", 1))        # picks the Wi-Fi address; sends nothing
            return s.getsockname()[0]
        except OSError:
            return "127.0.0.1"
        finally:
            s.close()

    def start(self):
        if self.srv:
            return
        if self.job.phase not in ("done", "stopped") or not self.job.clusters:
            raise RuntimeError("Sort a folder first, then share")
        self.code, self.sessions, self.tries, self.guests = secrets.token_urlsafe(9), {}, {}, 0
        handler = type("H", (GuestHandler,), {"share": self})
        try:
            self.srv = LanServer(("0.0.0.0", 8765), handler)
        except OSError:
            self.srv = LanServer(("0.0.0.0", 0), handler)
        threading.Thread(target=self.srv.serve_forever, daemon=True).start()
        self.url = f"http://{self.lan_ip()}:{self.srv.server_address[1]}/e/{self.code}"
        self.job.log("Wi-Fi sharing is on")

    def stop(self):
        if self.srv:
            self.srv.shutdown()
            self.srv.server_close()
            self.srv, self.url, self.sessions = None, "", {}
            self.job.log("Wi-Fi sharing is off")

    def status(self):
        out = {"on": bool(self.srv), "url": self.url, "guests": self.guests}
        if self.srv:
            import segno
            out["qr"] = segno.make(self.url, error="m").svg_data_uri(scale=8, border=3)
        return out

    def match(self, data):
        img = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
        if img is None:
            return {"error": "यह फ़ोटो खुल नहीं पाई। दूसरी फ़ोटो लीजिए।"}
        s = 1280 / max(img.shape[:2])
        if s < 1:
            img = cv2.resize(img, None, fx=s, fy=s)
        faces = [f for f in self.job.load_engine().get(img) if f.det_score >= 0.6]
        if not faces:
            return {"error": "चेहरा नहीं दिखा। रोशनी में, सामने से सेल्फ़ी लीजिए।"}
        faces.sort(key=lambda f: -(f.bbox[2] - f.bbox[0]))
        if len(faces) > 1 and (faces[1].bbox[2] - faces[1].bbox[0]) > 0.6 * (faces[0].bbox[2] - faces[0].bbox[0]):
            return {"error": "फ़ोटो में एक से ज़्यादा लोग हैं। अकेले अपनी सेल्फ़ी दीजिए।"}
        me = faces[0].normed_embedding
        ids = set()
        with self.job.lock:
            for c in self.job.clusters.values():
                if float(me @ c.centroid) >= 0.45:          # stricter than sorting: never hand out a look-alike
                    ids |= set(c.photos)
        if not ids:
            return {"error": "इस चेहरे की कोई फ़ोटो नहीं मिली। एक और साफ़ सेल्फ़ी से कोशिश कीजिए।"}
        token = secrets.token_urlsafe(18)
        self.sessions[token] = ids
        self.guests += 1
        self.job.log(f"A guest received {len(ids)} photos")
        return {"token": token, "ids": sorted(ids)}


class GuestHandler(BaseHTTPRequestHandler):
    share = None
    timeout = 60

    def log_message(self, *a):
        pass

    def send(self, code, body, ctype, name=None):
        if isinstance(body, dict):
            body = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        if name:
            self.send_header("Content-Disposition", f'attachment; filename="{name}"')
        self.end_headers()
        self.wfile.write(body)

    def parts(self):
        path, _, query = self.path.partition("?")
        p = path.strip("/").split("/")
        if len(p) < 2 or p[0] != "e" or not secrets.compare_digest(p[1].encode(), self.share.code.encode()):
            return None, query
        return p[2:], query

    def do_GET(self):
        p, query = self.parts()
        try:
            if p is None:
                return self.send(404, b"Not found", "text/plain")
            if not p:
                return self.send(200, GUEST_PAGE.encode(), "text/html; charset=utf-8")
            job = self.share.job
            ids = self.share.sessions.get(p[1]) if len(p) > 1 else None
            if ids is None:
                return self.send(404, b"Expired. Take the selfie again.", "text/plain")
            if p[0] == "p" and len(p) == 3 and p[2].isdigit() and int(p[2]) in ids:
                path = job.files[int(p[2])]
                if "small" in query:
                    im = open_photo(path, 480)
                    buf = io.BytesIO(); im.save(buf, "JPEG", quality=82)
                    return self.send(200, buf.getvalue(), "image/jpeg")
                with open(path, "rb") as f:
                    ext = os.path.splitext(path)[1].lower()
                    return self.send(200, f.read(), "image/png" if ext == ".png" else "image/jpeg", f"photo_{int(p[2]):05d}{ext}")
            if p[0] == "zip":
                with tempfile.TemporaryFile() as t:
                    with zipfile.ZipFile(t, "w", zipfile.ZIP_STORED) as z:
                        for i in sorted(ids):
                            z.write(job.files[i], f"photo_{i:05d}{os.path.splitext(job.files[i])[1].lower()}")
                    size = t.tell(); t.seek(0)
                    self.send_response(200)
                    self.send_header("Content-Type", "application/zip")
                    self.send_header("Content-Length", str(size))
                    self.send_header("Content-Disposition", 'attachment; filename="my_photos.zip"')
                    self.end_headers()
                    shutil.copyfileobj(t, self.wfile)
                    return
            return self.send(404, b"Not found", "text/plain")
        except (ConnectionError, TimeoutError):
            pass

    def do_POST(self):
        p, _ = self.parts()
        try:
            if p != ["match"]:
                return self.send(404, b"Not found", "text/plain")
            ip, now = self.client_address[0], time.time()
            recent = [t for t in self.share.tries.get(ip, []) if now - t < 3600]
            if len(recent) >= 15:
                return self.send(429, {"error": "बहुत बार कोशिश हो गई। थोड़ी देर बाद आइए।"}, "application/json")
            self.share.tries[ip] = recent + [now]
            n = int(self.headers.get("Content-Length") or 0)
            if not 0 < n <= 12_000_000:
                return self.send(413, {"error": "फ़ोटो बहुत बड़ी है।"}, "application/json")
            return self.send(200, self.share.match(self.rfile.read(n)), "application/json")
        except (ConnectionError, TimeoutError):
            pass
