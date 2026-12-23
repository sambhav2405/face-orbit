"""State for the Phone and Year rewind page of the browser app. Both run in background threads and are polled."""
import os, threading, time

import phoneimport
import rewind
import system


class PhoneJob:
    def __init__(self):
        self.helper = None
        self.devices, self.files, self.transfer = [], [], None
        self.msg, self.busy = "Plug in your phone, unlock it and choose File transfer.", False
        self.dest = os.path.join(os.path.expanduser("~"), "Pictures", "Phone photos")
        self.found = 0
        self.finding = False
        self.last = 0
        self.lock = threading.Lock()

    def ensure(self):
        if self.helper is None:
            self.helper = phoneimport.PhoneImport()
        return self.helper

    def _run(self, fn):
        def go():
            try:
                fn()
            except Exception as e:
                self.msg = "Could not read the phone: " + str(e)
            self.busy = False
        self.busy = True
        threading.Thread(target=go, daemon=True).start()

    def refresh(self):
        if self.busy or (self.transfer and not self.transfer.finished) or time.time() - self.last < 3 or not system.WIN:
            return
        self.last = time.time()

        def work():
            self.devices = self.ensure().devices()
            if self.finding:
                return
            if not self.devices and not self.files:
                self.msg = "No phone found yet. Plug it in, unlock it and choose File transfer on the phone."
            elif self.devices and not self.files:
                self.msg = self.devices[0]["name"] + " is connected. Pick dates if you like, then Find photos."
        self._run(work)

    def find(self, device, date_from, date_to):
        if not device:
            self.msg = "Choose a phone first."
            return
        self.msg, self.found, self.files = "Looking for photos on the phone. This can take a minute…", 0, []

        self.finding = True

        def work():
            try:
                self.files = self.ensure().list(device, date_from or None, date_to or None, on_file=lambda n: setattr(self, "found", n))
            finally:
                self.finding = False
            mb = sum(f[2] for f in self.files) / 1e6
            self.msg = f"{len(self.files)} photos found ({mb:.0f} MB). Press Copy." if self.files else "No photos found for these dates."
        self._run(work)

    def copy(self):
        if not self.files or (self.transfer and not self.transfer.finished):
            return
        os.makedirs(self.dest, exist_ok=True)
        self.transfer = phoneimport.Transfer(self.ensure(), self.files, self.dest)
        self.transfer.start()

    def pause(self):
        t = self.transfer
        if t and not t.finished:
            t.paused.clear() if t.paused.is_set() else t.paused.set()

    def stop(self):
        if self.transfer:
            self.transfer.stopped = True

    def snapshot(self):
        t = self.transfer
        out = {"devices": self.devices, "msg": self.msg, "busy": self.busy, "found": self.found, "count": len(self.files),
               "dest": self.dest, "win": bool(system.WIN)}
        if t:
            out.update(transfer={"done": t.done, "total": len(t.files), "copied": t.copied, "skipped": t.skipped, "failed": t.failed,
                                 "bytes": t.bytes, "total_bytes": t.total_bytes, "paused": t.paused.is_set(), "finished": t.finished, "stopped": t.stopped})
        return out


class RewindJob:
    def __init__(self):
        self.busy, self.msg, self.progress = False, "", 0.0
        self.poster = self.video = None
        self.out_dir = os.path.join(os.path.expanduser("~"), "Videos", "Face Orbit Rewind")

    def photos(self, folder):
        exts = (".jpg", ".jpeg", ".png", ".webp", ".bmp", ".jfif")
        out = []
        for root, dirs, names in os.walk(folder):
            dirs[:] = [d for d in dirs if not d.startswith(".") and "Rewind" not in d]
            out += [os.path.join(root, n) for n in names if os.path.splitext(n)[1].lower() in exts]
        return out

    def make(self, folder, kind, style, size, count, year, music=None, paths=None):
        if self.busy or not (paths or os.path.isdir(folder or "")):
            self.msg = "Choose a folder with photos first."
            return
        self.busy, self.msg, self.progress, self.poster, self.video = True, "Choosing the best photos…", 0.0, None, None
        os.makedirs(self.out_dir, exist_ok=True)
        stamp = time.strftime("%Y%m%d_%H%M%S")

        def work():
            try:
                rw = rewind.Rewind(paths or self.photos(folder), style, size, fps=30, year=year or None, count=count, music=music or None)
                self.poster = rw.poster(os.path.join(self.out_dir, f"Rewind_{style}_{stamp}.jpg"))
                if kind == "video":
                    self.msg = "Making the video…"
                    self.video = rw.render(os.path.join(self.out_dir, f"Rewind_{style}_{stamp}.mp4"),
                                           progress=lambda a, b: setattr(self, "progress", a / max(1, b)))
                self.msg = "Done. Saved in " + self.out_dir
                self.progress = 1.0
            except Exception as e:
                self.msg = "Could not finish: " + str(e)
            self.busy = False
        threading.Thread(target=work, daemon=True).start()

    def snapshot(self):
        return {"busy": self.busy, "msg": self.msg, "progress": self.progress, "poster": bool(self.poster), "video": bool(self.video),
                "out_dir": self.out_dir, "styles": [{"key": k, "label": v["label"], "note": v["note"]} for k, v in rewind.STYLES.items()]}


PHONE, REWIND = PhoneJob(), RewindJob()
