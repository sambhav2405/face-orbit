"""Tells the person when a newer Face Orbit is on GitHub. It only looks; it never downloads or runs anything by itself:
the button opens the download page and the person installs the new version as usual (their photos and people stay)."""
import json, urllib.request

REPO = "sambhav2405/face-orbit"
PAGE = f"https://github.com/{REPO}/releases/latest"


def _nums(tag):
    out = []
    for part in tag.strip().lstrip("vV").split("."):
        digits = "".join(ch for ch in part if ch.isdigit())
        out.append(int(digits) if digits else 0)
    return out


def newer(latest, mine):
    a, b = _nums(latest), _nums(mine)
    n = max(len(a), len(b))
    return a + [0] * (n - len(a)) > b + [0] * (n - len(b))


def latest_version(timeout=8):
    """The newest release tag, or None when offline or GitHub says no."""
    try:
        req = urllib.request.Request(f"https://api.github.com/repos/{REPO}/releases/latest",
                                     headers={"Accept": "application/vnd.github+json", "User-Agent": "face-orbit-updater"})
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return json.load(r).get("tag_name") or None
    except Exception:
        return None
