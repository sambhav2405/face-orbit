"""The few things that differ between Windows and macOS."""
import json, os, shutil, subprocess, sys, webbrowser

WIN, MAC = sys.platform == "win32", sys.platform == "darwin"
HIDDEN = getattr(subprocess, "CREATE_NO_WINDOW", 0)
RES = getattr(sys, "_MEIPASS", os.path.dirname(os.path.abspath(__file__)))     # files shipped with the app


def data_dir():
    if WIN:
        base = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")
    elif MAC:
        base = os.path.expanduser("~/Library/Application Support")
    else:
        base = os.path.expanduser("~/.local/share")
    path = os.path.join(base, "FaceOrbit")
    os.makedirs(path, exist_ok=True)
    return path


def open_path(path):
    if WIN:
        os.startfile(path)
    else:
        subprocess.Popen(["open" if MAC else "xdg-open", path])


def reveal(path):
    if WIN:
        subprocess.Popen(["explorer", "/select,", path])
    elif MAC:
        subprocess.Popen(["open", "-R", path])
    else:
        open_path(os.path.dirname(path))


def copy_files(paths):
    """Original files on the clipboard, so paste in WhatsApp attaches them."""
    if WIN:
        script = "$p = [Console]::In.ReadToEnd() | ConvertFrom-Json; Set-Clipboard -LiteralPath $p"
        r = subprocess.run(["powershell", "-NoProfile", "-Command", script], input=json.dumps(paths).encode("ascii"),
                           capture_output=True, creationflags=HIDDEN)
    elif MAC:
        script = ("on run argv\nset l to {}\nrepeat with p in argv\nset end of l to (POSIX file (p as text))\nend repeat\n"
                  "set the clipboard to l\nend run")
        r = subprocess.run(["osascript", "-e", script, *paths], capture_output=True)
    else:
        raise RuntimeError("Copying files is not supported on this system")
    if r.returncode:
        raise RuntimeError("Could not copy to the clipboard")


def pick_folder_dialog():
    """Runs in its own process (see --pick-folder), because Tk needs a main thread."""
    import tkinter as tk
    from tkinter import filedialog
    root = tk.Tk()
    root.withdraw()
    root.attributes("-topmost", True)
    path = filedialog.askdirectory(title="Choose your photo folder")
    sys.stdout.buffer.write(path.encode("utf-8"))
    sys.stdout.flush()


def pick_folder():
    if MAC:
        r = subprocess.run(["osascript", "-e", 'POSIX path of (choose folder with prompt "Choose your photo folder")'],
                           capture_output=True, text=True)
        return os.path.normpath(r.stdout.strip()) if r.stdout.strip() else ""
    if getattr(sys, "frozen", False):
        cmd = [sys.executable, "--pick-folder"]
    else:
        cmd = [sys.executable.replace("pythonw.exe", "python.exe"), os.path.join(RES, "faceorbit.py"), "--pick-folder"]
    r = subprocess.run(cmd, capture_output=True, creationflags=HIDDEN)
    return os.path.normpath(r.stdout.decode("utf-8")) if r.stdout.strip() else ""


def app_browser():
    """A browser that can show the app as its own window; None = use the default browser."""
    if WIN:
        for base in (os.environ.get("ProgramFiles(x86)"), os.environ.get("ProgramFiles"), os.environ.get("LOCALAPPDATA")):
            if base:
                for rel in (("Microsoft", "Edge", "Application", "msedge.exe"), ("Google", "Chrome", "Application", "chrome.exe")):
                    p = os.path.join(base, *rel)
                    if os.path.exists(p):
                        return p
    if MAC:
        for name in ("Google Chrome", "Microsoft Edge", "Brave Browser"):
            p = f"/Applications/{name}.app/Contents/MacOS/{name}"
            if os.path.exists(p):
                return p
    return None
