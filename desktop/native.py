"""Face Orbit as a native desktop app (Qt widgets): no browser, no local web page.

The face engine, sorting, export, Drive, cloud and Wi-Fi share code is the same as before (faceorbit.py and friends);
only the screen is new. Photos are read on this laptop and originals are never changed."""
import math, os, sys, threading, time

import faceorbit as core                      # must come first: it handles the packaged-app start-up cases

import cv2
import numpy as np
from PySide6.QtCore import Qt, QObject, QRunnable, QThreadPool, QTimer, Signal, QSize, QRectF, QPointF
from PySide6.QtGui import QAction, QColor, QIcon, QImage, QPainter, QPainterPath, QPen, QPixmap, QKeySequence, QShortcut
from PySide6.QtWidgets import (QApplication, QButtonGroup, QComboBox, QDialog, QFileDialog, QHBoxLayout, QInputDialog,
                               QLabel, QLineEdit, QListView, QListWidget, QListWidgetItem, QMainWindow, QMessageBox,
                               QProgressBar, QPushButton, QSlider, QSplitter, QStackedWidget, QTabWidget, QVBoxLayout, QWidget)

import cloud, extras, looks, system, updater, phoneimport, rewind
import datetime
from PySide6.QtCore import QDate
from PySide6.QtWidgets import QDateEdit, QFileDialog as _FD

JOB, SHARE, CLOUD, DRIVE = core.JOB, core.SHARE, core.CLOUD, core.DRIVE

STYLE = """
QWidget{background:#141416;color:#f4f1ec;font:10pt "Segoe UI"}
QPushButton{background:#26262a;border:1px solid #34343a;border-radius:8px;padding:7px 12px}
QPushButton:hover{background:#303036}QPushButton:disabled{color:#6d6a66}
QPushButton:checked,QPushButton#primary{background:#ffb454;color:#241503;border-color:#ffb454}
QPushButton#primary:disabled{background:#5a4730;color:#241503}
QLineEdit,QComboBox{background:#222226;border:1px solid #34343a;border-radius:8px;padding:7px}
QListWidget{background:#18181b;border:1px solid #2a2a2f;border-radius:10px}
QListWidget::item{border-radius:10px;padding:4px}QListWidget::item:selected{background:#5a4730;color:#fff}
QProgressBar{background:#222226;border:0;border-radius:4px;max-height:8px}QProgressBar::chunk{background:#ffb454;border-radius:4px}
QTabBar::tab{padding:8px 18px;background:#18181b}QTabBar::tab:selected{background:#2a2a2f;color:#ffb454}
QLabel#mute{color:#a6a099}
"""


def pixmap(data):
    p = QPixmap()
    p.loadFromData(data)
    return p


def from_bgr(img):
    h, w = img.shape[:2]
    return QImage(img.data, w, h, 3 * w, QImage.Format_BGR888).copy()


def button(text, on=None, primary=False, tip=None):
    b = QPushButton(text)
    if on:
        b.clicked.connect(lambda *_: on())
    if primary:
        b.setObjectName("primary")
    if tip:
        b.setToolTip(tip)
    return b


def row(*widgets):
    box = QHBoxLayout()
    for w in widgets:
        box.addStretch(1) if w is None else box.addWidget(w)
    return box


def mute(text=""):
    label = QLabel(text)
    label.setObjectName("mute")
    label.setWordWrap(True)
    return label


# ---------------------------------------------------------------- background work
class Signals(QObject):
    done = Signal(object, object)             # callback, result


class Work(QRunnable):
    def __init__(self, signals, task, then):
        super().__init__()
        self.signals, self.task, self.then = signals, task, then

    def run(self):
        try:
            result = self.task()
        except Exception as e:
            result = e
        self.signals.done.emit(self.then, result)


class Runner(QObject):
    def __init__(self):
        super().__init__()
        self.signals = Signals()
        self.signals.done.connect(self._done)
        self.slow = QThreadPool()             # pictures
        self.slow.setMaxThreadCount(4)

    def _done(self, then, result):
        if then:
            then(result)

    def __call__(self, task, then=None, pool=None):
        (pool or QThreadPool.globalInstance()).start(Work(self.signals, task, then))


class Grid(QListWidget):
    """Icon grid that loads each picture only when it can be seen, so thousands of photos stay quick."""

    def __init__(self, run, size, multi=True):
        super().__init__()
        self.run, self.size_, self.cache, self.generation = run, size, {}, 0
        self.setViewMode(QListView.IconMode)
        self.setResizeMode(QListView.Adjust)
        self.setMovement(QListView.Static)
        self.setUniformItemSizes(True)
        self.setSpacing(4)
        self.setWordWrap(True)
        self.setTextElideMode(Qt.ElideNone)
        self.setIconSize(QSize(size, size))
        self.setSelectionMode(QListWidget.MultiSelection if multi else QListWidget.SingleSelection)
        self.setVerticalScrollMode(QListWidget.ScrollPerPixel)
        self.timer = QTimer(self, singleShot=True, interval=40, timeout=self.load_visible)
        self.verticalScrollBar().valueChanged.connect(lambda *_: self.timer.start())

    def fill(self, entries):
        """entries: (key, label, loader) where loader() returns a QImage and runs off the screen thread."""
        self.generation += 1
        self.clear()
        blank = QPixmap(self.size_, self.size_)
        blank.fill(QColor("#222226"))
        for key, label, loader in entries:
            item = QListWidgetItem(QIcon(self.cache.get(key, blank)), label)
            item.setData(Qt.UserRole, key)
            item.loader, item.asked = loader, key in self.cache
            lines = len(label.splitlines())
            item.setSizeHint(QSize(self.size_ + 14, self.size_ + 14 + 20 * lines))
            self.addItem(item)
        self.timer.start()

    def load_visible(self):
        area = self.viewport().rect().adjusted(0, -200, 0, 400)
        for n in range(self.count()):
            item = self.item(n)
            if item.asked or not area.intersects(self.visualItemRect(item)):
                continue
            item.asked = True
            self.run(item.loader, self._setter(item.data(Qt.UserRole), self.generation, n), self.run.slow)

    def _setter(self, key, generation, n):
        def put(image):
            if not isinstance(image, QImage) or image.isNull():
                return
            pm = QPixmap.fromImage(image.scaled(self.size_, self.size_, Qt.KeepAspectRatio, Qt.SmoothTransformation))
            self.cache[key] = pm
            if generation == self.generation and n < self.count():
                self.item(n).setIcon(QIcon(pm))
        return put

    def resizeEvent(self, e):
        super().resizeEvent(e)
        self.timer.start()

    def keys(self, selected_only=False):
        items = self.selectedItems() if selected_only else [self.item(n) for n in range(self.count())]
        return [i.data(Qt.UserRole) for i in items]


class Orbit(QWidget):
    """The rotating globe of photos. Drawn only while it is on screen."""

    def __init__(self):
        super().__init__()
        self.tiles, self.spin, self.text = [], 0.0, ""
        self.setMinimumHeight(220)
        self.timer = QTimer(self, interval=33, timeout=self.tick)

    def set_tiles(self, pixmaps):
        self.tiles = [self.rounded(p) for p in pixmaps[-60:] if not p.isNull()]
        self.update()

    @staticmethod
    def rounded(pm):
        side = min(pm.width(), pm.height())
        out = QPixmap(96, 96)
        out.fill(Qt.transparent)
        p = QPainter(out)
        p.setRenderHints(QPainter.Antialiasing | QPainter.SmoothPixmapTransform)
        path = QPainterPath()
        path.addRoundedRect(0, 0, 96, 96, 16, 16)
        p.setClipPath(path)
        p.drawPixmap(QRectF(0, 0, 96, 96), pm, QRectF((pm.width() - side) / 2, (pm.height() - side) / 2, side, side))
        p.end()
        return out

    def showEvent(self, e):
        self.timer.start()

    def hideEvent(self, e):
        self.timer.stop()

    def tick(self):
        self.spin += 0.008
        self.update()

    def paintEvent(self, e):
        p = QPainter(self)
        p.setRenderHints(QPainter.Antialiasing | QPainter.SmoothPixmapTransform)
        w, h, n = self.width(), self.height(), len(self.tiles)
        radius = min(w, h * 1.5) * 0.32
        points = []
        for k, tile in enumerate(self.tiles):
            y = 1 - (k + 0.5) * 2 / n
            r, a = math.sqrt(1 - y * y), k * 2.399963 + self.spin
            x, z = math.cos(a) * r, math.sin(a) * r
            s = 3 / (3 - z)
            points.append((z, w / 2 + x * radius * s, h / 2 + y * h * 0.34 * s, s, tile))
        for z, x, y, s, tile in sorted(points, key=lambda t: t[0]):
            size = 56 * s
            p.setOpacity(0.25 + 0.75 * (z + 1) / 2)
            p.drawPixmap(QRectF(x - size / 2, y - size / 2, size, size), tile, QRectF(tile.rect()))
        p.setOpacity(1)
        if self.text:
            p.setPen(QColor("#a6a099"))
            p.drawText(self.rect(), Qt.AlignCenter if not n else Qt.AlignBottom | Qt.AlignHCenter, self.text)


class Selfie(QDialog):
    """Webcam preview. exec() then .data holds JPEG bytes, or None."""

    def __init__(self, parent):
        super().__init__(parent)
        self.setWindowTitle("Find my photos")
        self.data, self.frame, self.camera, self.closed = None, None, None, False
        self.view = QLabel("Opening the camera...")
        self.view.setFixedSize(640, 480)
        self.view.setAlignment(Qt.AlignCenter)
        self.view.setWordWrap(True)
        self.snap = button("Take selfie", self.take, primary=True)
        self.snap.setEnabled(False)
        layout = QVBoxLayout(self)
        layout.addWidget(mute("The picture is used only to find you and is not saved."))
        layout.addWidget(self.view)
        layout.addLayout(row(self.snap, button("Use a photo file", self.from_file), None, button("Cancel", self.reject)))
        self.timer = QTimer(self, interval=33, timeout=self.tick)
        self.signals = Signals()
        self.signals.done.connect(self.opened)
        threading.Thread(target=self.open_camera, daemon=True).start()   # opening a webcam can take seconds

    def open_camera(self):
        cam = cv2.VideoCapture(0, cv2.CAP_DSHOW) if system.WIN else cv2.VideoCapture(0)
        cam.set(cv2.CAP_PROP_FRAME_WIDTH, 1280)
        cam.set(cv2.CAP_PROP_FRAME_HEIGHT, 720)
        try:
            self.signals.done.emit(None, cam)
        except RuntimeError:                   # the window was closed meanwhile
            cam.release()

    def opened(self, _, cam):
        if self.closed or not cam.isOpened():
            cam.release()
            self.view.setText("The camera could not be opened. Close other apps using it, check Windows camera "
                              "permission, or use a photo file.")
            return
        self.camera = cam
        self.timer.start()

    def tick(self):
        ok, frame = self.camera.read()
        if not ok:
            return
        self.frame = frame
        self.snap.setEnabled(True)
        shown = from_bgr(cv2.flip(frame, 1))
        self.view.setPixmap(QPixmap.fromImage(shown.scaled(self.view.size(), Qt.KeepAspectRatio, Qt.SmoothTransformation)))

    def take(self):
        self.data = cv2.imencode(".jpg", self.frame, [cv2.IMWRITE_JPEG_QUALITY, 92])[1].tobytes()
        self.accept()

    def from_file(self):
        path, _ = QFileDialog.getOpenFileName(self, "Choose a photo of yourself", "", "Pictures (*.jpg *.jpeg *.png *.webp)")
        if path:
            with open(path, "rb") as f:
                self.data = f.read()
            self.accept()

    def done(self, result):
        self.closed = True
        self.timer.stop()
        if self.camera is not None:
            self.camera.release()
            self.camera = None
        super().done(result)

    @staticmethod
    def ask(parent):
        d = Selfie(parent)
        d.exec()
        return d.data


class Viewer(QDialog):
    def __init__(self, parent, paths, at):
        super().__init__(parent)
        self.paths, self.at = paths, at
        self.resize(1100, 800)
        self.picture = QLabel()
        self.picture.setAlignment(Qt.AlignCenter)
        self.picture.setMinimumSize(200, 200)
        layout = QVBoxLayout(self)
        layout.addWidget(self.picture, 1)
        layout.addLayout(row(None, button("Previous", lambda: self.step(-1)), button("Next", lambda: self.step(1)),
                             button("Show in folder", lambda: system.reveal(self.paths[self.at])), None))
        QShortcut(QKeySequence(Qt.Key_Left), self, lambda: self.step(-1))
        QShortcut(QKeySequence(Qt.Key_Right), self, lambda: self.step(1))
        self.step(0)

    def step(self, by):
        self.at = (self.at + by) % len(self.paths)
        img = core.imread(self.paths[self.at], 2200)
        self.full = QPixmap.fromImage(from_bgr(img)) if img is not None else QPixmap()
        self.setWindowTitle(os.path.basename(self.paths[self.at]))
        self.fit()

    def fit(self):
        if not self.full.isNull():
            self.picture.setPixmap(self.full.scaled(self.picture.size(), Qt.KeepAspectRatio, Qt.SmoothTransformation))

    def resizeEvent(self, e):
        super().resizeEvent(e)
        self.fit()


def ranked_people():
    with JOB.lock:
        found = sorted((c for c in JOB.clusters.values() if len(c.photos) >= 2), key=lambda c: (-len(c.photos), c.id))
        return [{"id": c.id, "name": c.name or f"Person {n}", "photos": set(c.photos), "cover": c.cover}
                for n, c in enumerate(found, 1)]


# ---------------------------------------------------------------- my photos
class DateRangeBox(QWidget):
    """Only photos from a time period: quick choices, or a from and to date."""
    changed = Signal()

    def __init__(self):
        super().__init__()
        self.mode = QComboBox()
        for label, key in [("Any time", "all"), ("Last 30 days", "30"), ("This year", "year"), ("Last year", "last"), ("Choose dates", "custom")]:
            self.mode.addItem(label, key)
        self.a, self.b = QDateEdit(QDate.currentDate().addMonths(-1)), QDateEdit(QDate.currentDate())
        for e in (self.a, self.b):
            e.setCalendarPopup(True)
            e.setDisplayFormat("dd MMM yyyy")
            e.setEnabled(False)
            e.dateChanged.connect(lambda *_: self.changed.emit())
        self.mode.currentIndexChanged.connect(self._mode)
        lay = QHBoxLayout(self)
        lay.setContentsMargins(0, 0, 0, 0)
        for w in (mute("Dates"), self.mode, self.a, mute("to"), self.b):
            lay.addWidget(w)

    def _mode(self):
        custom = self.mode.currentData() == "custom"
        self.a.setEnabled(custom)
        self.b.setEnabled(custom)
        self.changed.emit()

    def range(self):
        """(from, to) as datetime.date, None for no limit."""
        key, today = self.mode.currentData(), datetime.date.today()
        if key == "30":
            return today - datetime.timedelta(days=30), today
        if key == "year":
            return datetime.date(today.year, 1, 1), today
        if key == "last":
            return datetime.date(today.year - 1, 1, 1), datetime.date(today.year - 1, 12, 31)
        if key == "custom":
            return self.a.date().toPython(), self.b.date().toPython()
        return None, None


class PhonePage(QWidget):
    """Copy photos from a phone plugged in by USB. No USB debugging: the phone only has to be on File transfer."""

    def __init__(self, win):
        super().__init__()
        self.win, self.helper, self.job, self.files = win, None, None, []
        self.dest = os.path.join(os.path.expanduser("~"), "Pictures", "Phone photos")
        self.title = QLabel("Copy photos from your phone")
        self.title.setStyleSheet("font:600 16pt 'Segoe UI'")
        self.steps = mute("1  Plug the phone in with its USB cable.     2  Unlock the phone.     "
                          "3  On the phone, tap the USB notification and choose File transfer.     4  Allow access if it asks.\n"
                          "Nothing is changed or deleted on the phone: photos are only copied.")
        self.steps.setWordWrap(True)
        self.devices = QComboBox()
        self.devices.setMinimumWidth(260)
        self.dates = DateRangeBox()
        self.where = mute(self.dest)
        self.b_find = button("Find photos", self.find, primary=True)
        self.b_go = button("Copy", self.go)
        self.b_pause = button("Pause", self.pause)
        self.b_sort = button("Sort these photos", self.sort)
        self.b_go.setEnabled(False)
        self.b_pause.setEnabled(False)
        self.b_sort.setEnabled(False)
        self.bar = QProgressBar(textVisible=False, maximum=1000)
        self.status = mute("Looking for a phone")
        lay = QVBoxLayout(self)
        lay.setContentsMargins(24, 20, 24, 20)
        lay.setSpacing(12)
        for w in (self.title, self.steps):
            lay.addWidget(w)
        lay.addLayout(row(mute("Phone"), self.devices, button("Refresh", self.refresh), None))
        lay.addWidget(self.dates)
        lay.addLayout(row(mute("Save to"), self.where, button("Change", self.pick_dest), None))
        lay.addLayout(row(self.b_find, self.b_go, self.b_pause, None, self.b_sort))
        lay.addWidget(self.bar)
        lay.addWidget(self.status)
        lay.addStretch(1)
        self.timer = QTimer(self, interval=1000, timeout=self.tick)
        self.timer.start()
        self.last_refresh = 0
        self.refreshing = False

    def ensure(self):
        if self.helper is None:
            self.helper = phoneimport.PhoneImport()
        return self.helper

    def busy(self):
        return self.job is not None and not self.job.finished

    def refresh(self):
        if self.refreshing or self.busy() or not system.WIN:
            return
        self.refreshing = True

        def work():
            try:
                return self.ensure().devices()
            except Exception as e:
                return e
        self.win.run(work, self.got_devices)

    def got_devices(self, result):
        self.refreshing = False
        if isinstance(result, Exception):
            self.status.setText("Phone import works on Windows only.")
            return
        have = [self.devices.itemData(i) for i in range(self.devices.count())]
        if have != [d["path"] for d in result]:
            self.devices.clear()
            for d in result:
                self.devices.addItem(d["name"], d["path"])
        if not result:
            self.status.setText("No phone found yet. Plug it in, unlock it and choose File transfer.")
        elif not self.files and not self.busy():
            self.status.setText(f"{result[0]['name']} is connected. Choose dates if you like, then Find photos.")

    def tick(self):
        if not self.isVisible():
            return
        if not self.busy() and not self.finding and time.time() - self.last_refresh > 4:
            self.last_refresh = time.time()
            self.refresh()
        j = self.job
        if j:
            self.bar.setValue(int(1000 * j.bytes / max(1, j.total_bytes)))
            text = f"{j.done} of {len(j.files)} photos  ·  {j.copied} copied, {j.skipped} already there" + (f", {j.failed} failed" if j.failed else "")
            if j.finished:
                self.b_pause.setEnabled(False)
                self.b_go.setEnabled(True)
                self.b_find.setEnabled(True)
                self.b_sort.setEnabled(j.copied + j.skipped > 0)
                text = ("Stopped. " if j.stopped else "Done. ") + text
                self.job = None
                self.bar.setValue(1000 if not j.stopped else self.bar.value())
            self.status.setText(text)

    finding = False

    def pick_dest(self):
        path = QFileDialog.getExistingDirectory(self, "Save the photos in", self.dest)
        if path:
            self.dest = os.path.normpath(path)
            self.where.setText(self.dest)

    def find(self):
        path = self.devices.currentData()
        if not path:
            self.status.setText("Choose a phone first. Plug it in, unlock it and choose File transfer.")
            return
        a, b = self.dates.range()
        self.finding = True
        self.b_find.setEnabled(False)
        self.b_go.setEnabled(False)
        self.status.setText("Looking for photos on the phone. This can take a minute…")

        def work():
            return self.ensure().list(path, a.isoformat() if a else None, b.isoformat() if b else None,
                                      on_file=lambda n: setattr(self, "_n", n))
        self.win.run(work, self.found)

    def found(self, result):
        self.finding = False
        self.b_find.setEnabled(True)
        if self.win.failed(result):
            return
        self.files = result
        mb = sum(f[2] for f in result) / 1e6
        self.b_go.setEnabled(bool(result))
        self.status.setText(f"{len(result)} photos found ({mb:.0f} MB). Press Copy." if result else "No photos found for these dates.")

    def go(self):
        if not self.files or self.busy():
            return
        os.makedirs(self.dest, exist_ok=True)
        self.job = phoneimport.Transfer(self.ensure(), self.files, self.dest)
        self.job.start()
        self.b_go.setEnabled(False)
        self.b_find.setEnabled(False)
        self.b_pause.setEnabled(True)
        self.b_pause.setText("Pause")

    def pause(self):
        j = self.job
        if not j:
            return
        if j.paused.is_set():
            j.paused.clear()
            self.b_pause.setText("Pause")
        else:
            j.paused.set()
            self.b_pause.setText("Continue")

    def sort(self):
        self.win.tabs.setCurrentWidget(self.win.photos)
        self.win.photos.open_folder(self.dest)

    def closeEvent(self, e):
        if self.job:
            self.job.stopped = True
        if self.helper:
            self.helper.close()
        super().closeEvent(e)


class RewindPage(QWidget):
    """Year rewind: a styled video and poster from a folder of photos. The laptop can make them bigger and richer than a phone."""

    def __init__(self, win):
        super().__init__()
        self.win, self.folder, self.progress_now = win, "", (0, 1)
        self.title = QLabel("Year rewind")
        self.title.setStyleSheet("font:600 16pt 'Segoe UI'")
        self.note = mute("Pick a folder of photos. Face Orbit chooses the best moment of each part of the year and makes a video with colour, light, layers and titles.")
        self.note.setWordWrap(True)
        self.b_folder = button("Choose photos folder", self.choose)
        self.where = mute("No folder chosen")
        self.look = QComboBox()
        for key, st in rewind.STYLES.items():
            self.look.addItem(f"{st['label']}  -  {st['note']}", key)
        self.size = QComboBox()
        for label, key in [("Phone video 1080 x 1920 (Reels, Shorts, Status)", "phone"), ("Phone video 4K 2160 x 3840 (slower, sharpest)", "phone4k"),
                           ("Wide video 1920 x 1080 (YouTube, TV)", "wide"), ("Wide video 4K 3840 x 2160 (slower)", "wide4k"), ("Square 1080 (Instagram post)", "square")]:
            self.size.addItem(label, key)
        self.count = QSlider(Qt.Horizontal)
        self.count.setRange(8, 40)
        self.count.setValue(24)
        self.count_label = mute("24 photos")
        self.count.valueChanged.connect(lambda v: self.count_label.setText(f"{v} photos"))
        self.year = QComboBox()
        for y in range(datetime.date.today().year, datetime.date.today().year - 6, -1):
            self.year.addItem(str(y), y)
        self.year.insertItem(0, "Use photo dates", 0)
        self.year.setCurrentIndex(0)
        self.music = ""
        self.music_label = mute("No music (add your own track if you like)")
        self.b_music = button("Add music", self.pick_music)
        self.b_video = button("Make video", self.video, primary=True)
        self.b_poster = button("Make poster", self.poster)
        self.b_open = button("Open folder", self.open_out)
        self.b_video.setEnabled(False)
        self.b_poster.setEnabled(False)
        self.b_open.setEnabled(False)
        self.preview = QLabel(alignment=Qt.AlignCenter)
        self.preview.setMinimumHeight(260)
        self.bar = QProgressBar(textVisible=False, maximum=1000)
        self.status = mute("Choose a folder to begin")
        left = QVBoxLayout()
        for w in (self.title, self.note):
            left.addWidget(w)
        left.addLayout(row(self.b_folder, self.where, None))
        left.addWidget(mute("Look"))
        left.addWidget(self.look)
        left.addWidget(mute("Size"))
        left.addWidget(self.size)
        left.addLayout(row(mute("Year"), self.year, None, mute("How many photos"), self.count, self.count_label))
        left.addLayout(row(self.b_music, self.music_label, None))
        left.addLayout(row(self.b_video, self.b_poster, self.b_open, None))
        left.addWidget(self.bar)
        left.addWidget(self.status)
        left.addStretch(1)
        lay = QHBoxLayout(self)
        lay.setContentsMargins(24, 20, 24, 20)
        lay.addLayout(left, 3)
        lay.addWidget(self.preview, 2)
        self.out_dir = os.path.join(os.path.expanduser("~"), "Videos", "Face Orbit Rewind")
        self.busy = False
        self.timer = QTimer(self, interval=500, timeout=self.tick)
        self.timer.start()

    def choose(self):
        path = QFileDialog.getExistingDirectory(self, "Choose the folder with your photos")
        if path:
            self.folder = os.path.normpath(path)
            self.where.setText(self.folder)
            self.b_video.setEnabled(True)
            self.b_poster.setEnabled(True)
            self.status.setText("Ready")

    def pick_music(self):
        path, _ = QFileDialog.getOpenFileName(self, "Choose a music file", "", "Music (*.mp3 *.m4a *.wav *.aac)")
        self.music = path
        self.music_label.setText(os.path.basename(path) if path else "No music (add your own track if you like)")

    def photos(self):
        out = []
        for root, dirs, names in os.walk(self.folder):
            dirs[:] = [d for d in dirs if not d.startswith(".") and "Rewind" not in d]
            out += [os.path.join(root, n) for n in names if os.path.splitext(n)[1].lower() in core.EXTS]
        return out

    def make(self, kind):
        if self.busy or not self.folder:
            return
        self.busy = True
        for b in (self.b_video, self.b_poster, self.b_folder):
            b.setEnabled(False)
        style, size, count, year = self.look.currentData(), self.size.currentData(), self.count.value(), self.year.currentData() or None
        music = self.music or None
        self.status.setText("Choosing the best photos…")
        os.makedirs(self.out_dir, exist_ok=True)
        stamp = time.strftime("%Y%m%d_%H%M%S")

        def work():
            rw = rewind.Rewind(self.photos(), style, size, fps=30, year=year, count=count, music=music, log=lambda m: setattr(self, "_log", m))
            poster = rw.poster(os.path.join(self.out_dir, f"Rewind_{style}_{stamp}.jpg"))
            if kind == "poster":
                return poster, None
            self._log = "Making the video…"
            video = rw.render(os.path.join(self.out_dir, f"Rewind_{style}_{stamp}.mp4"), progress=lambda a, b: setattr(self, "progress_now", (a, b)))
            return poster, video
        self.progress_now = (0, 1)
        self.win.run(work, self.done)

    def video(self):
        self.make("video")

    def poster(self):
        self.make("poster")

    def tick(self):
        if self.busy:
            a, b = self.progress_now
            self.bar.setValue(int(1000 * a / max(1, b)))
            if b > 1:
                self.status.setText(f"Making the video… {100 * a // b}%")

    def done(self, result):
        self.busy = False
        self.b_folder.setEnabled(True)
        self.b_video.setEnabled(bool(self.folder))
        self.b_poster.setEnabled(bool(self.folder))
        if self.win.failed(result):
            self.status.setText("Could not finish")
            return
        poster, video = result
        self.b_open.setEnabled(True)
        self.bar.setValue(1000)
        pm = QPixmap(poster)
        if not pm.isNull():
            self.preview.setPixmap(pm.scaled(self.preview.width(), self.preview.height() - 10, Qt.KeepAspectRatio, Qt.SmoothTransformation))
        self.status.setText("Saved in " + self.out_dir + (" (video and poster)" if video else " (poster)"))

    def open_out(self):
        system.open_path(self.out_dir) if hasattr(system, "open_path") else os.startfile(self.out_dir)


class PhotosPage(QWidget):
    def __init__(self, win):
        super().__init__()
        self.win, self.run = win, win.run
        self.people, self.version, self.shown_sig, self.globe_for = [], -1, None, None

        self.folder = mute("No folder chosen")
        self.strict = QSlider(Qt.Horizontal)
        self.strict.setRange(30, 55)
        self.strict.setValue(40)
        self.strict.setFixedWidth(110)
        self.strict.setToolTip("Strictness: higher keeps look-alikes apart, lower joins more photos into one person")
        self.b_choose = button("Choose folder", self.choose)
        self.b_start = button("Sort photos", self.start, primary=True)
        self.b_me = button("Find me", self.find_me, tip="Take a selfie and see your own photos")
        self.b_every = button("Folders for everyone", self.everyone)
        self.b_wifi = button("Wi-Fi share", self.wifi)
        top = row(self.b_choose, self.folder, None, mute("Strictness"), self.strict, self.b_me, self.b_every, self.b_wifi,
                  button("Cloud groups", self.cloud), self.b_start)

        # left: people
        self.orbit = Orbit()
        self.orbit.text = "Choose a photo folder. Everything is read on this laptop."
        self.faces = Grid(self.run, 110)
        self.faces.itemSelectionChanged.connect(self.refresh_photos)
        left = QWidget()
        lv = QVBoxLayout(left)
        lv.setContentsMargins(0, 0, 0, 0)
        lv.addWidget(self.orbit, 2)
        lv.addWidget(mute("People: click one or more faces"))
        lv.addWidget(self.faces, 3)

        # right: their photos
        self.search = QLineEdit(placeholderText="Search: a name, single, together, group, best  /  अकेली, साथ, ग्रुप, बेस्ट")
        self.search.textEdited.connect(self.do_search)
        modes = QHBoxLayout()
        self.modes = QButtonGroup(self)
        for n, (key, label) in enumerate([("any", "All"), ("single", "Single"), ("together", "Together"),
                                          ("group", "Group"), ("best", "Best"), ("similar", "Similar")]):
            b = button(label)
            b.setCheckable(True)
            b.setChecked(n == 0)
            b.setProperty("mode", key)
            self.modes.addButton(b)
            modes.addWidget(b)
        self.modes.buttonClicked.connect(lambda *_: self.refresh_photos())
        self.month = QComboBox()
        self.month.addItem("All months", "")
        self.month.currentIndexChanged.connect(lambda *_: self.refresh_photos())
        self.count = mute()
        self.b_merge = button("Merge people", self.merge)
        self.b_rename = button("Rename", self.rename)
        self.grid = Grid(self.run, 150)
        self.grid.itemDoubleClicked.connect(self.view)
        self.grid.itemSelectionChanged.connect(self.update_count)
        right = QWidget()
        rv = QVBoxLayout(right)
        rv.setContentsMargins(0, 0, 0, 0)
        rv.addWidget(self.search)
        rv.addLayout(modes)
        rv.addLayout(row(self.count, None, self.b_rename, self.b_merge, self.month,
                         button("Select all", self.grid.selectAll), button("Clear", self.grid.clearSelection)))
        rv.addWidget(self.grid, 1)
        self.actions_row = [button("Album PDF", lambda: self.make("album")), button("Make reel", lambda: self.make("reel")),
                            button("Who is missing", self.missing), button("Best DP", lambda: self.pictures("dp")),
                            button("Status 9:16", lambda: self.pictures("status")), button("Post 4:5", lambda: self.pictures("post"))]
        self.share_row = [button("WhatsApp", self.whatsapp), button("ZIP", self.zip),
                          button("Export folder", self.export, primary=True)]
        rv.addLayout(row(*self.actions_row, None))
        rv.addLayout(row(None, *self.share_row))

        split = QSplitter()
        split.addWidget(left)
        split.addWidget(right)
        split.setSizes([520, 880])
        self.bar = QProgressBar(textVisible=False, maximum=1000)
        self.status = mute("Waiting")
        self.dates = DateRangeBox()
        self.dates.changed.connect(self.dates_changed)
        layout = QVBoxLayout(self)
        layout.addLayout(top)
        layout.addLayout(row(self.dates, None))
        layout.addWidget(split, 1)
        layout.addWidget(self.bar)
        layout.addWidget(self.status)

    # ---- folder and sorting
    def choose(self):
        path = QFileDialog.getExistingDirectory(self, "Choose your photo folder")
        if path:
            self.open_folder(os.path.normpath(path))

    def dates_changed(self):
        if JOB.folder and not self.running():
            self.open_folder(JOB.folder)

    def open_folder(self, path):
        SHARE.stop()
        JOB.date_from, JOB.date_to = self.dates.range()
        self.run(lambda: JOB.open_folder(path), lambda r: self.win.failed(r))

    def start(self):
        if self.running():
            JOB.stop_flag = True
            return
        SHARE.stop()
        self.faces.cache.clear()
        JOB.start(self.strict.value() / 100)

    def running(self):
        return JOB.phase in ("loading", "reading", "grouping")

    def tick(self):
        with JOB.lock:
            phase, total, done, speed, version = JOB.phase, len(JOB.files), JOB.done, JOB.speed, JOB.version
            folder = JOB.folder
            recent = [e["photo"] for e in JOB.events[-48:]]
            logs = JOB.logs[-1:]
        running, ready = self.running(), phase in ("done", "stopped")
        self.folder.setText(os.path.basename(folder) or folder or "No folder chosen")
        self.folder.setToolTip(folder)
        self.b_start.setText("Stop" if running else "Sort again" if ready else "Sort photos")
        self.b_start.setEnabled(total > 0 and phase != "listing")
        self.b_choose.setEnabled(not running)
        self.strict.setEnabled(not running)
        for b in [self.b_me, self.b_every, self.b_wifi, self.b_merge, self.b_rename] + self.actions_row + self.share_row:
            b.setEnabled(ready)
        self.bar.setValue(int(1000 * done / total) if total else 0)
        text = f"{done} / {total} photos read" if total else "Waiting"
        if phase == "reading" and speed:
            text += f"  ·  {speed:.1f} per second  ·  about {int((total - done) / speed)} s left" if speed < 200 else "  ·  from saved results"
        if logs:
            text += "  ·  " + logs[0]["m"]
        self.status.setText(text)

        # the globe: photos being read, or a sample of the folder
        key = (folder, total, recent[-1] if running and recent else None)
        if key != self.globe_for and (not running or done % 8 == 0 or done < 8):
            self.globe_for = key
            with JOB.lock:
                files = list(JOB.files)
            ids = recent if running and recent else list(range(0, len(files), max(1, len(files) // 48)))[:48]
            paths = [files[i] for i in ids]
            self.run(lambda: [QImage(t) for t in (core.thumb_file(p) for p in paths) if t], self.show_globe, self.run.slow)
        self.orbit.text = "" if total else "Choose a photo folder. Everything is read on this laptop."
        self.orbit.setVisible(not ready)

        if version != self.version:
            self.version = version
            self.refresh_people()

    def show_globe(self, images):
        if isinstance(images, list):
            self.orbit.set_tiles([QPixmap.fromImage(i) for i in images])

    # ---- people and photos
    def refresh_people(self):
        keep = set(self.faces.keys(True))
        self.people = ranked_people()
        with JOB.lock:
            months = sorted(set(JOB.months.values()))
            folder = JOB.folder
        if [self.month.itemData(i) for i in range(1, self.month.count())] != months:
            self.month.blockSignals(True)
            self.month.clear()
            self.month.addItem("All months", "")
            for m in months:
                self.month.addItem(time.strftime("%b %Y", time.strptime(m, "%Y-%m")), m)
            self.month.blockSignals(False)
        self.faces.blockSignals(True)
        self.faces.cache.clear()
        self.faces.fill([((folder, p["id"]), f"{p['name']}\n{len(p['photos'])}",
                          (lambda data=p["cover"]: QImage.fromData(data) if data else QImage())) for p in self.people])
        for n in range(self.faces.count()):
            if self.faces.item(n).data(Qt.UserRole) in keep:
                self.faces.item(n).setSelected(True)
        self.faces.blockSignals(False)
        self.refresh_photos()

    def chosen(self):
        ids = {k[1] for k in self.faces.keys(True)}
        return [p for p in self.people if p["id"] in ids]

    def mode(self):
        return self.modes.checkedButton().property("mode")

    def results(self):
        mode, sel = self.mode(), self.chosen()
        with JOB.lock:
            nfaces, score, months, hashes = dict(JOB.nfaces), dict(JOB.sharp), dict(JOB.months), dict(JOB.hashes)
        everyone = set().union(*[p["photos"] for p in (sel or self.people)]) if (sel or self.people) else set()
        if mode == "group":
            out = sorted(i for i, n in nfaces.items() if n >= 3 and all(i in p["photos"] for p in sel))
        elif mode == "together":
            out = sorted(set.intersection(*[p["photos"] for p in sel])) if sel else []
        elif mode == "single":
            out = sorted(i for i in everyone if nfaces.get(i) == 1)
        elif mode == "similar":
            similar = extras.similar(hashes)
            out = [i for i in similar if not sel or i in everyone]
        elif mode == "best":
            out = sorted(everyone, key=lambda i: -score.get(i, 0))[:20]
        else:
            out = sorted(everyone)
        month = self.month.currentData()
        return [i for i in out if not month or months.get(i) == month]

    def refresh_photos(self):
        ids = self.results()
        with JOB.lock:
            files, folder = JOB.files, JOB.folder
        sig = (folder, tuple(ids))
        if sig != self.shown_sig:
            self.shown_sig = sig
            self.grid.fill([((folder, i), "", (lambda p=files[i]: QImage(core.thumb_file(p) or ""))) for i in ids])
        self.update_count()

    def update_count(self):
        n, picked = self.grid.count(), len(self.grid.selectedItems())
        self.count.setText(f"{picked} of {n} selected" if picked else f"{n} photos")

    def out_ids(self):
        return [k[1] for k in (self.grid.keys(True) or self.grid.keys())]

    def out_name(self):
        sel = self.chosen()
        name = sel[0]["name"] if len(sel) == 1 else f"{len(sel)} people" if sel else "Everyone"
        return name if self.mode() == "any" else f"{name} - {self.mode()}"

    def view(self, item):
        ids = [k[1] for k in self.grid.keys()]
        Viewer(self, [JOB.files[i] for i in ids], ids.index(item.data(Qt.UserRole)[1])).exec()

    def do_search(self, query):
        q = query.lower()
        has = lambda *words: any(w in q for w in words)
        rest, names = q, set()
        for p in sorted(self.people, key=lambda p: -len(p["name"])):
            if p["name"].lower() in rest:
                names.add(p["id"])
                rest = rest.replace(p["name"].lower(), " ")
        mode = ("best" if has("best", "बेस्ट", "अच्छी", "achhi", "acchi") else "group" if has("group", "ग्रुप")
                else "single" if has("single", "alone", "अकेल", "akel") else "together" if has("together", "साथ", "sath", "saath")
                else "any")
        next(b for b in self.modes.buttons() if b.property("mode") == mode).setChecked(True)
        self.select_people(names)

    def select_people(self, ids):
        self.faces.blockSignals(True)
        for n in range(self.faces.count()):
            self.faces.item(n).setSelected(self.faces.item(n).data(Qt.UserRole)[1] in ids)
        self.faces.blockSignals(False)
        self.refresh_photos()

    def rename(self):
        sel = self.chosen()
        if len(sel) != 1:
            return self.win.say("Choose one person first")
        name, ok = QInputDialog.getText(self, "Rename", "Name", text=sel[0]["name"])
        if ok and sel[0]["id"] in JOB.clusters:
            with JOB.lock:
                c = JOB.clusters[sel[0]["id"]]
                c.name = name.strip()[:40] or None
                extras.remember(core.DATA, c.name, c.centroid)
                JOB.version += 1

    def merge(self):
        sel = self.chosen()
        if len(sel) < 2:
            return self.win.say("Choose two or more people first")
        if QMessageBox.question(self, "Merge", "Merge the chosen people into one? Sorting again undoes this.") == QMessageBox.Yes:
            JOB.join_people([p["id"] for p in sel])

    def find_me(self):
        data = Selfie.ask(self)
        if not data:
            return
        self.win.say("Looking for you...")

        def then(r):
            if self.win.failed(r):
                return
            ids = {p["id"] for p in self.people} & set(r)
            if not ids:
                return self.win.say("Your face was not found among the sorted people")
            self.month.setCurrentIndex(0)
            self.modes.buttons()[0].setChecked(True)
            self.select_people(ids)
            self.win.say(f"Showing your photos ({self.grid.count()})")
        self.run(lambda: JOB.find_me(data), then)

    # ---- making and sharing
    def job(self, text, task, then):
        """Run something slow, tell the person, show errors."""
        self.win.say(text)
        self.run(task, lambda r: None if self.win.failed(r) else then(r))

    def export(self):
        ids, name = self.out_ids(), self.out_name()
        if ids:
            self.job("Copying photos...", lambda: JOB.export(ids, name), lambda d: (system.open_path(d), self.win.say("Exported to " + d)))

    def zip(self):
        ids, name = self.out_ids(), self.out_name()
        if ids:
            self.job("Making ZIP...", lambda: JOB.make_zip(ids, name), lambda d: (system.reveal(d), self.win.say("ZIP saved: " + d)))

    def whatsapp(self):
        ids = self.out_ids()
        if not ids:
            return

        def then(n):
            try:
                system.open_path("whatsapp:")
            except OSError:
                system.open_path("https://web.whatsapp.com")
            self.win.say(f"{n} photos copied. Open a chat in WhatsApp and press Ctrl+V." + (" First 30 only." if len(ids) > 30 else ""))
        self.job("Copying...", lambda: JOB.copy_files(ids[:30]), then)

    def make(self, kind):
        ids, name = self.out_ids(), self.out_name()
        paths = JOB.paths(ids)
        if not paths:
            return
        dest = os.path.join(JOB.out_dir(), f"{JOB.safe(name)} {kind} {time.strftime('%H%M%S')}.{'pdf' if kind == 'album' else 'mp4'}")
        task = (lambda: extras.make_album(paths, name[:40], dest)) if kind == "album" else (lambda: extras.make_reel(paths, dest))
        self.job(f"Making {kind}...", task, lambda _: (system.reveal(dest), self.win.say("Saved: " + dest)))

    def pictures(self, kind):
        sel = self.chosen()
        person = JOB.clusters.get(sel[0]["id"]) if len(sel) == 1 else None
        ids = [i for i in self.out_ids() if JOB.nfaces.get(i, 0) >= 1]
        if kind == "dp" and person is None:
            ids = [i for i in ids if JOB.nfaces.get(i) == 1]
        boxes = {i: person.photos[i] for i in ids if i in person.photos} if person and kind == "dp" else None
        if boxes is not None:
            ids = [i for i in ids if i in boxes]
        if not ids:
            return self.win.say("Choose one person first, or pick photos with a single face" if kind == "dp" else "No photos with faces here")
        label = {"dp": "DP", "status": "Status", "post": "Post"}[kind]
        dest = os.path.join(JOB.out_dir(), f"{JOB.safe(self.out_name())} {label} {time.strftime('%H%M%S')}")

        def then(made):
            if made:
                system.open_path(dest)
            self.win.say(f"{made} pictures made" if made else "No good picture found")
        self.job("Choosing the best pictures...", lambda: looks.best_pictures(
            {i: JOB.files[i] for i in ids}, dict(JOB.sharp), kind, dest, JOB.load_engine(), boxes, log=JOB.log), then)

    def missing(self):
        heroes = self.chosen()
        if not heroes:
            return self.win.say("Choose the main people first, for example bride and groom")
        shared = set.intersection(*[p["photos"] for p in heroes])
        miss = [p["name"] for p in self.people if p not in heroes and not (p["photos"] & shared)]
        QMessageBox.information(self, "No photo with " + " and ".join(p["name"] for p in heroes),
                                "\n".join(miss) if miss else "Everyone has at least one photo with them.")

    def everyone(self):
        def then(r):
            root, n = r
            if root:
                system.open_path(root)
            self.win.say(f"Folders made for {n} people" if root else "No people to export yet")
        self.job("Copying photos into folders...", JOB.export_everyone, then)

    def wifi(self):
        try:
            SHARE.start()
            state = SHARE.status()
        except Exception as e:
            return self.win.failed(e)
        import io, segno
        png = io.BytesIO()
        segno.make(state["url"], error="m").save(png, kind="png", scale=7, border=3)
        d = QDialog(self)
        d.setWindowTitle("Wi-Fi share")
        code = QLabel()
        code.setPixmap(pixmap(png.getvalue()))
        code.setAlignment(Qt.AlignCenter)
        url = QLabel(state["url"])
        url.setTextInteractionFlags(Qt.TextSelectableByMouse)
        count = mute()
        v = QVBoxLayout(d)
        v.addWidget(mute("Guests join the same Wi-Fi, scan, take a selfie and get only their own photos. Nothing goes to the "
                         "internet. If Windows asks about the firewall, allow it on Private networks."))
        for w in (code, url, count):
            v.addWidget(w)
        v.addLayout(row(None, button("Stop sharing", d.accept, primary=True)))
        timer = QTimer(d, interval=2000, timeout=lambda: count.setText(f"{SHARE.status()['guests']} guest requests answered"))
        timer.start()
        d.exec()
        SHARE.stop()

    def cloud(self):
        CloudDialog(self).exec()


class CloudDialog(QDialog):
    def __init__(self, page):
        super().__init__(page)
        self.page = page
        self.setWindowTitle("Cloud groups")
        self.setMinimumWidth(420)
        self.user = QLineEdit(placeholderText="User name")
        self.password = QLineEdit(placeholderText="Password")
        self.password.setEchoMode(QLineEdit.Password)
        self.b_login = button("Log in", self.login, primary=True)
        self.login_box = QWidget()
        lv = QVBoxLayout(self.login_box)
        for w in (mute("Use the same user name and password as the phone app."), self.user, self.password, self.b_login):
            lv.addWidget(w)
        self.main_box = QWidget()
        mv = QVBoxLayout(self.main_box)
        self.who, self.group, self.what = mute(), QComboBox(), QComboBox()
        self.bar = QProgressBar(textVisible=False)
        self.message = mute()
        self.b_up = button("Upload to group", self.upload, primary=True)
        self.b_down = button("Download group", self.download)
        self.b_stop = button("Stop", lambda: setattr(CLOUD, "stop_flag", True))
        for w in (self.who, self.group, self.what):
            mv.addWidget(w)
        mv.addLayout(row(self.b_up, self.b_down))
        mv.addWidget(self.bar)
        mv.addWidget(self.message)
        mv.addLayout(row(self.b_stop, None, button("Log out", self.logout)))
        v = QVBoxLayout(self)
        v.addWidget(self.login_box)
        v.addWidget(self.main_box)
        self.shown = page.out_ids()
        self.what.addItem(f"Photos shown in the app ({len(self.shown)})", "shown")
        self.what.addItem(f"Every photo in the open folder ({len(JOB.files)})", "all")
        QTimer(self, interval=700, timeout=self.paint_state).start()
        self.paint_state()

    def paint_state(self):
        state = CLOUD.status()
        self.login_box.setVisible(not state["user"])
        self.main_box.setVisible(bool(state["user"]))
        if not state["user"]:
            return
        self.who.setText("Logged in as " + state["user"] + ("" if state["groups"] else ". No groups yet: create one in the phone app."))
        if [self.group.itemData(i) for i in range(self.group.count())] != [g["id"] for g in state["groups"]]:
            self.group.clear()
            for g in state["groups"]:
                self.group.addItem(g["name"] + (" (admin)" if g["admin"] else ""), g["id"])
        w = state["work"]
        self.bar.setMaximum(max(1, w["total"]))
        self.bar.setValue(w["done"])
        self.message.setText(f"{w['what']} {w['done']} / {w['total']}" if w["running"] else w["message"])
        self.b_up.setEnabled(not w["running"] and bool(state["groups"]))
        self.b_down.setEnabled(not w["running"] and bool(state["groups"]))
        self.b_stop.setEnabled(w["running"])

    def login(self):
        user, password = self.user.text(), self.password.text()
        self.password.clear()
        self.b_login.setEnabled(False)

        def then(r):
            self.b_login.setEnabled(True)
            self.page.win.failed(r)
        self.page.run(lambda: CLOUD.login(user, password), then)

    def logout(self):
        CLOUD.logout()
        self.paint_state()

    def upload(self):
        paths = list(JOB.files) if self.what.currentData() == "all" else JOB.paths(self.shown)
        if not paths:
            return self.message.setText("No photos to upload")
        if QMessageBox.question(self, "Upload", f"Upload {len(paths)} photos to this group? Everyone allowed in the group "
                                                "will be able to see them.") == QMessageBox.Yes:
            try:
                CLOUD.upload(self.group.currentData(), paths)
            except cloud.CloudError as e:
                self.page.win.failed(e)

    def download(self):
        folder = QFileDialog.getExistingDirectory(self, "Save the group photos in")
        if folder:
            try:
                CLOUD.download(self.group.currentData(), os.path.normpath(folder))
            except cloud.CloudError as e:
                self.page.win.failed(e)


# ---------------------------------------------------------------- Drive link
def drive_thumb(fid, width):
    data, kind = core.drivefind.fetch(f"https://drive.google.com/thumbnail?id={fid}&sz=w{width}")
    return QImage.fromData(data) if kind.startswith("image") else QImage()


class DrivePage(QWidget):
    def __init__(self, win):
        super().__init__()
        self.win, self.run = win, win.run
        self.sig, self.globe_ids, self.tiles = None, None, {}
        self.link = QLineEdit(placeholderText="Paste a Google Drive folder link shared as 'Anyone with the link'")
        self.link.returnPressed.connect(self.scan)
        self.b_go = button("Find people", self.scan, primary=True)
        self.b_stop = button("Stop", lambda: setattr(DRIVE, "stop_flag", True))
        self.status = mute("Waiting for a link")
        self.orbit = Orbit()
        self.people = Grid(self.run, 96)
        self.people.itemSelectionChanged.connect(self.refresh_preview)
        self.preview = Grid(self.run, 130)
        self.preview.setSelectionMode(QListWidget.NoSelection)
        self.mode = QComboBox()
        for key, label in (("any", "Any of them"), ("together", "All together"), ("alone", "Alone only")):
            self.mode.addItem(label, key)
        self.mode.currentIndexChanged.connect(lambda *_: self.refresh_preview())
        self.arrange = QComboBox()
        for key, label in (("none", "One folder"), ("folder", "Same folders as Drive"), ("date", "By date"), ("place", "By place (GPS)")):
            self.arrange.addItem(label, key)
        self.count = mute("Click one or more faces")
        self.b_me = button("Find me (selfie)", self.find_me, primary=True)
        self.b_save = button("Save photos", self.save, primary=True)
        v = QVBoxLayout(self)
        v.addLayout(row(self.link, self.b_go, self.b_stop))
        v.addWidget(self.status)
        v.addWidget(self.orbit, 2)
        v.addLayout(row(mute("Who do you want?"), None, self.b_me, button("Clear", self.people.clearSelection)))
        v.addWidget(self.people, 2)
        v.addLayout(row(self.mode, self.arrange, self.count, None, self.b_save))
        v.addWidget(self.preview, 3)
        v.addWidget(mute("Only small previews are read to find faces, and they are not saved. Originals are downloaded only "
                         "for what you choose. Use only links you are allowed to see."))

    def scan(self):
        try:
            self.sig = None
            DRIVE.scan(self.link.text())
        except ValueError as e:
            self.win.failed(e)

    def tick(self):
        state = DRIVE.snapshot()
        s = state["state"]
        working = s["phase"] in ("listing", "reading", "saving")
        self.status.setText("Waiting for a link" if s["phase"] == "idle" else
                            f"Looking through folders: {s['folders']} folders, {s['total']} photos" if s["phase"] == "listing" else
                            f"Finding faces: {s['done']} / {s['total']}" if s["phase"] == "reading" else
                            f"Saving {s['done']} / {s['total']}" if s["phase"] == "saving" else s["message"])
        self.b_go.setEnabled(not working)
        self.b_stop.setEnabled(working)
        self.b_me.setEnabled(bool(state["people"]) and not working)
        self.b_save.setEnabled(bool(self.people.selectedItems()) and not working)
        self.orbit.setVisible(working)
        sig = tuple(p["count"] for p in state["people"])
        if sig != self.sig:
            self.sig = sig
            self.people.cache.clear()
            self.people.fill([(n, f"{len(p['photos'])} photos", (lambda d=p["crop"]: QImage.fromData(d)))
                              for n, p in enumerate(list(DRIVE.people))])
            self.refresh_preview()
        recent = state["recent"][-48:]
        if working and recent != self.globe_ids:
            self.globe_ids = recent
            for fid in [i for i in recent if i not in self.tiles][-4:]:
                self.tiles[fid] = None
                self.run(lambda f=fid: drive_thumb(f, 200), lambda image, f=fid: self.got_tile(f, image), self.run.slow)

    def got_tile(self, fid, image):
        if isinstance(image, QImage) and not image.isNull():
            self.tiles[fid] = QPixmap.fromImage(image)
            while len(self.tiles) > 60:
                del self.tiles[next(iter(self.tiles))]
            self.orbit.set_tiles([p for p in self.tiles.values() if p is not None])

    def refresh_preview(self):
        chosen = self.people.keys(True)
        items = DRIVE.select(chosen, self.mode.currentData()) if chosen else []
        self.count.setText(f"{len(items)} photos" + (" (showing the first 60)" if len(items) > 60 else "") if chosen
                           else "Click one or more faces")
        self.preview.fill([(f["id"], "", (lambda i=f["id"]: drive_thumb(i, 300))) for f in items[:60]])

    def find_me(self):
        data = Selfie.ask(self)
        if not data:
            return

        def then(r):
            if self.win.failed(r):
                return
            if not r:
                return self.win.say("Nobody in this folder matches that photo")
            for n in range(self.people.count()):
                self.people.item(n).setSelected(self.people.item(n).data(Qt.UserRole) in r)
        self.win.say("Looking for you...")
        self.run(lambda: DRIVE.selfie(data), then)

    def save(self):
        folder = QFileDialog.getExistingDirectory(self, "Save the photos in")
        if folder:
            try:
                DRIVE.download(self.people.keys(True), self.mode.currentData(), self.arrange.currentData(), os.path.normpath(folder))
            except ValueError as e:
                self.win.failed(e)


class Window(QMainWindow):
    update_found = Signal(str)

    def __init__(self):
        super().__init__()
        self.setWindowTitle("Face Orbit")
        self.run = Runner()
        self.photos, self.drive = PhotosPage(self), DrivePage(self)
        self.phone = PhonePage(self)
        self.tabs = tabs = QTabWidget()
        tabs.addTab(self.photos, "My photos")
        self.rewind = RewindPage(self)
        tabs.addTab(self.phone, "From phone")
        tabs.addTab(self.rewind, "Year rewind")
        tabs.addTab(self.drive, "Drive link")
        self.setCentralWidget(tabs)
        self.setAcceptDrops(True)
        self.resize(1440, 900)
        self.timer = QTimer(self, interval=350, timeout=self.tick)
        self.timer.start()
        self.update_found.connect(self.show_update)
        about = QPushButton("About")
        about.clicked.connect(self.show_about)
        self.statusBar().addPermanentWidget(about)
        threading.Thread(target=self.look_for_update, daemon=True).start()

    def show_about(self):
        box = QMessageBox(self)
        box.setWindowTitle("About Face Orbit")
        box.setTextFormat(Qt.RichText)
        box.setText(f"<b>Face Orbit</b> {core.VERSION}<br>Made by Sambhav Jain<br>"
                    '<a href="mailto:jainsambhav877@gmail.com">jainsambhav877@gmail.com</a><br>'
                    '<a href="https://sambhav2405.github.io/apps/">More apps</a> &middot; '
                    '<a href="https://github.com/sambhav2405/face-orbit">Source code</a><br><br>'
                    "Face models: InsightFace (non-commercial research use). ONNX Runtime, OpenCV, Qt (PySide6) are open source. "
                    "Photos stay on this laptop.")
        box.setTextInteractionFlags(Qt.TextBrowserInteraction)
        check = box.addButton("Check for update", QMessageBox.ActionRole)
        box.addButton(QMessageBox.Close)
        box.exec()
        if box.clickedButton() is check:
            threading.Thread(target=self.look_for_update, daemon=True).start()

    def look_for_update(self):
        tag = updater.latest_version()
        if tag and updater.newer(tag, core.VERSION):
            self.update_found.emit(tag)

    def show_update(self, tag):
        bar = QPushButton(f"New version {tag.lstrip('vV')} is ready. Click to download")
        bar.setObjectName("primary")
        bar.clicked.connect(lambda: __import__("webbrowser").open(updater.PAGE))
        self.statusBar().addPermanentWidget(bar)

    def tick(self):
        self.photos.tick()
        self.drive.tick()

    def say(self, text):
        self.statusBar().showMessage(text, 8000)

    def failed(self, result):
        """True (and shows it) when a background task ended with an error."""
        if not isinstance(result, Exception):
            return False
        known = isinstance(result, (ValueError, cloud.CloudError, RuntimeError))
        QMessageBox.warning(self, "Face Orbit", str(result) if known else f"Something went wrong ({type(result).__name__})")
        return True

    def dragEnterEvent(self, e):
        if any(os.path.isdir(u.toLocalFile()) for u in e.mimeData().urls()):
            e.acceptProposedAction()

    def dropEvent(self, e):
        folder = next((u.toLocalFile() for u in e.mimeData().urls() if os.path.isdir(u.toLocalFile())), None)
        if folder and not self.photos.running():
            self.photos.open_folder(os.path.normpath(folder))

    def closeEvent(self, e):
        JOB.stop_flag = DRIVE.stop_flag = CLOUD.stop_flag = True
        SHARE.stop()
        super().closeEvent(e)


def main():
    if "--self-test" in sys.argv:
        try:
            core.self_test()
            app = QApplication(sys.argv[:1])
            window = Window()
            window.tick()
            print("NATIVE SELF TEST OK")
        except BaseException:
            core._crash(*sys.exc_info())
        sys.stdout.flush()
        os._exit(0)
    if system.WIN:                            # its own taskbar button and icon, not Python's
        import ctypes
        ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID("SambhavJain.FaceOrbit")
    app = QApplication(sys.argv[:1])
    app.setStyle("Fusion")
    app.setStyleSheet(STYLE)
    for name in ("FaceOrbit.ico", "FaceOrbit.png"):
        icon = os.path.join(core.APP, name)
        if os.path.exists(icon):
            app.setWindowIcon(QIcon(icon))
            break
    window = Window()
    window.showMaximized()
    folder = next((a for a in sys.argv[1:] if os.path.isdir(a)), None)
    if folder:
        window.photos.open_folder(os.path.normpath(folder))
    threading.Thread(target=JOB.load_engine, daemon=True).start()
    code = app.exec()
    JOB.stop_flag = True
    sys.exit(code)


if __name__ == "__main__":
    main()
