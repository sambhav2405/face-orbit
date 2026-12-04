"""Find screenshots and photos of papers by the words written in them (Hindi and English).

Text is read on this computer with PaddleOCR models run by RapidOCR (Apache-2.0). Only the words are remembered, in
the app's own data folder; pictures are never changed or copied."""
import hashlib, os, pickle, threading, time, traceback, unicodedata

import system

EXTS = (".jpg", ".jpeg", ".png", ".webp", ".bmp", ".jfif")
MODEL = os.path.join(system.RES, "models", "devanagari_PP-OCRv5_rec_mobile.onnx")     # reads Devanagari and Latin


def plain(text):
    return unicodedata.normalize("NFC", text).casefold()


# People spell Indian document names many ways; any spelling finds all of them.
SAME = [("aadhaar", "aadhar", "adhar", "adhaar", "आधार"), ("receipt", "रसीद", "raseed"),
        ("marksheet", "mark sheet", "marks sheet", "अंकतालिका"), ("pan", "permanent account number")]


def matches(text, query):
    """Every word of the search (or another spelling of it) must appear in the picture's text."""
    words = plain(query).split()
    if len(words) > 1 and any(w in group for w in words for group in SAME):
        words = [w for w in words if w not in ("card", "कार्ड")]      # the card itself often does not say "card"
    text = f" {text} "
    wanted = [next((g for g in SAME if w in g), (w,)) for w in words]
    return bool(words) and all(any((" pan " if f == "pan" else f) in text for f in forms) for forms in wanted)


class TextSearch:
    def __init__(self, data_dir, imread, log=lambda m: None):
        self.dir, self.imread, self.log = data_dir, imread, log
        self.engine = None
        self.folder, self.files, self.text = "", [], {}      # text: file number -> (as read, for searching)
        self.state = {"phase": "idle", "done": 0, "total": 0, "message": ""}
        self.stop_flag = False

    def load(self):
        if self.engine is None:
            from rapidocr import RapidOCR, LangRec, OCRVersion
            self.engine = RapidOCR(params={"Rec.model_path": MODEL, "Rec.lang_type": LangRec.DEVANAGARI,
                                           "Rec.ocr_version": OCRVersion.PPOCRV5, "Global.log_level": "error"})
        return self.engine

    def read(self, img):
        found = self.load()(img).txts
        return " ".join(found) if found else ""

    def busy(self):
        return self.state["phase"] in ("listing", "reading")

    def start(self, folder):
        if not folder or not os.path.isdir(folder):
            raise ValueError("Choose a folder first")
        if self.busy():
            raise ValueError("Please wait, or press Stop first")
        self.folder, self.files, self.text, self.stop_flag = folder, [], {}, False
        self.state = {"phase": "listing", "done": 0, "total": 0, "message": ""}
        threading.Thread(target=self._run, args=(folder,), daemon=True).start()

    def _run(self, folder):
        try:
            files = []
            for root, dirs, names in os.walk(folder):
                dirs[:] = [d for d in dirs if not d.startswith(".") and "FaceOrbit" not in d]
                files += [os.path.join(root, n) for n in names if n.lower().endswith(EXTS)]
            files.sort(key=lambda p: -os.path.getmtime(p))                      # newest first
            self.files = files
            self.state.update(phase="reading", total=len(files))
            cache_file = os.path.join(self.dir, "text-" + hashlib.sha1(folder.lower().encode("utf-8", "surrogatepass")).hexdigest()[:16] + ".pkl")
            try:
                with open(cache_file, "rb") as f:
                    cache = pickle.load(f)
            except Exception:
                cache = {}
            saved = time.time()
            for i, path in enumerate(files):
                if self.stop_flag:
                    break
                try:
                    st = os.stat(path)
                    key = f"{path}|{st.st_mtime_ns}|{st.st_size}"
                    if key not in cache:
                        img = self.imread(path, 2000)
                        cache[key] = self.read(img) if img is not None else ""
                    self.text[i] = (cache[key], plain(cache[key]))
                except Exception:
                    traceback.print_exc()
                    if self.engine is None:
                        raise                                                   # the text reader itself did not start
                self.state["done"] = i + 1
                if time.time() - saved > 20:
                    self._save(cache_file, cache)
                    saved = time.time()
            self._save(cache_file, cache)
            with_text = sum(1 for raw, _ in self.text.values() if raw)
            self.state.update(phase="stopped" if self.stop_flag else "ready",
                              message=f"{with_text} of {self.state['done']} pictures have words in them")
        except Exception as e:
            traceback.print_exc()
            self.state.update(phase="error", message=f"Could not read the text ({type(e).__name__})")
        self.log("Text search: " + self.state["message"])

    @staticmethod
    def _save(path, cache):
        with open(path + ".tmp", "wb") as f:
            pickle.dump(cache, f)
        os.replace(path + ".tmp", path)

    def search(self, query, limit=200):
        hits = [i for i, (_, low) in sorted(self.text.copy().items()) if matches(low, query)]
        return {"total": len(hits), "hits": [{"i": i, "name": os.path.basename(self.files[i]),
                                              "text": self.text[i][0][:160]} for i in hits[:limit]]}

    def snapshot(self):
        return {"folder": self.folder, "state": dict(self.state)}
