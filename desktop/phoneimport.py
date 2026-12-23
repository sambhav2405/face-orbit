"""Copy photos from a phone plugged in by USB, with no USB debugging: Windows shows the phone as a "portable device"
when it is set to File transfer, and Windows' own shell can read it. Nothing on the phone is changed or deleted: files
are only copied. The same code also works on an ordinary folder, which is how it is tested."""
import json, os, subprocess, sys, tempfile, threading, time

PS = r'''
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$sh = New-Object -ComObject Shell.Application
$script:items = New-Object System.Collections.ArrayList
function Say($o) { [Console]::Out.WriteLine(($o | ConvertTo-Json -Compress -Depth 4)); [Console]::Out.Flush() }
function Root($device) {
  if (Test-Path -LiteralPath $device -PathType Container) { return @($sh.NameSpace($device)) }
  foreach ($i in $sh.NameSpace(17).Items()) { if ($i.Path -eq $device) { return @($i.GetFolder.Items() | Where-Object { $_.IsFolder } | ForEach-Object { $_.GetFolder }) } }
  return @()
}
function Walk($folder, $rel, $q) {
  foreach ($it in $folder.Items()) {
    $name = $it.Name
    if ($it.IsFileSystem -and -not $it.IsFolder) { $name = [IO.Path]::GetFileName($it.Path) }
    if ($it.IsFolder) {
      if ($name.StartsWith('.')) { continue }
      Walk $it.GetFolder ($rel + $name + '/') $q
    } else {
      if (-not [IO.Path]::GetExtension($name)) { try { $full = $it.ExtendedProperty('System.FileName'); if ($full) { $name = $full } } catch {} }
      $ext = [IO.Path]::GetExtension($name).ToLower()
      if ($q.exts -notcontains $ext) { continue }
      $d = $null
      if ($q.from -or $q.to) {
        try { $d = $it.ExtendedProperty('System.Photo.DateTaken') } catch {}
        if (-not $d) { try { $d = $it.ExtendedProperty('System.DateModified') } catch {} }
        if (-not $d) { $d = $it.ModifyDate }
        $d = [datetime]$d
        if ($q.from -and $d.Date -lt [datetime]$q.from) { continue }
        if ($q.to -and $d.Date -gt [datetime]$q.to) { continue }
      }
      [void]$script:items.Add(@{ item = $it; rel = $rel + $name; size = [int64]$it.Size })
      Say @{ t = 'f'; i = $script:items.Count - 1; rel = ($rel + $name); size = [int64]$it.Size }
    }
  }
}
while ($true) {
  $line = [Console]::In.ReadLine()
  if ($null -eq $line) { break }
  try { $c = $line | ConvertFrom-Json } catch { continue }
  switch ($c.op) {
    'devices' {
      $out = @()
      foreach ($i in $sh.NameSpace(17).Items()) {
        if (-not $i.IsFileSystem -and ($i.Path -like '*usb#*' -or $i.Path -like '::{*\\?\*' -or $i.Type -match 'Portable|Phone|Media')) { $out += @{ name = $i.Name; path = $i.Path } }
      }
      Say @{ t = 'devices'; list = $out }
    }
    'list' {
      $script:items.Clear()
      $q = @{ from = $c.from; to = $c.to; exts = @($c.exts) }
      $roots = @($c.roots)
      foreach ($storage in (Root $c.device)) {
        $local = Test-Path -LiteralPath $c.device -PathType Container
        foreach ($f in $storage.Items()) {
          if ($f.IsFolder -and ($roots -contains $f.Name -or $roots.Count -eq 0)) { Walk $f.GetFolder ($f.Name + '/') $q }
          elseif ($local -and -not $f.IsFolder) { }
        }
      }
      Say @{ t = 'end'; n = $script:items.Count }
    }
    'copy' {
      $e = $script:items[[int]$c.i]
      $dir = Join-Path $c.dest (Split-Path ($e.rel -replace '/', '\') -Parent)
      New-Item -ItemType Directory -Force -Path $dir | Out-Null
      $target = Join-Path $dir (Split-Path ($e.rel -replace '/', '\') -Leaf)
      if ((Test-Path -LiteralPath $target) -and ((Get-Item -LiteralPath $target).Length -eq $e.size)) { Say @{ t = 'skip'; i = [int]$c.i }; continue }
      $dst = $sh.NameSpace($dir)
      $dst.CopyHere($e.item, 0x414)
      $t0 = Get-Date
      while ($true) {
        if ((Test-Path -LiteralPath $target) -and ((Get-Item -LiteralPath $target).Length -ge $e.size)) { break }
        if (((Get-Date) - $t0).TotalSeconds -gt (30 + $e.size / 1MB * 4)) { break }
        Start-Sleep -Milliseconds 100
      }
      if ((Test-Path -LiteralPath $target) -and ((Get-Item -LiteralPath $target).Length -ge $e.size)) { Say @{ t = 'copied'; i = [int]$c.i } } else { Say @{ t = 'fail'; i = [int]$c.i } }
    }
    'quit' { exit }
  }
}
'''

EXTS = [".jpg", ".jpeg", ".png", ".webp", ".heic", ".jfif"]
ROOTS = ["DCIM", "Pictures", "Download", "WhatsApp", "Telegram", "Screenshots"]
NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0


class PhoneImport:
    """One helper process; calls are made from one thread at a time."""

    def __init__(self):
        self.script = os.path.join(tempfile.gettempdir(), "faceorbit_phone.ps1")
        with open(self.script, "w", encoding="utf-8-sig") as f:
            f.write(PS)
        self.p = subprocess.Popen(["powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", self.script],
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                  creationflags=NO_WINDOW, text=True, encoding="utf-8")
        self.lock = threading.Lock()

    def _send(self, **cmd):
        self.p.stdin.write(json.dumps(cmd) + "\n")
        self.p.stdin.flush()

    def _read(self):
        line = self.p.stdout.readline()
        if not line:
            raise RuntimeError("The phone helper stopped")
        return json.loads(line)

    def devices(self):
        with self.lock:
            self._send(op="devices")
            return self._read().get("list") or []

    def list(self, device, date_from=None, date_to=None, roots=None, on_file=None):
        """Photos on the device, optionally only those taken between two dates (yyyy-mm-dd). Returns [(i, rel, size)]."""
        found = []
        with self.lock:
            self._send(op="list", device=device, **{"from": date_from, "to": date_to}, exts=EXTS, roots=ROOTS if roots is None else roots)
            while True:
                m = self._read()
                if m.get("t") == "end":
                    return found
                if m.get("t") == "f":
                    found.append((m["i"], m["rel"], m["size"]))
                    if on_file:
                        on_file(len(found))

    def copy(self, i, dest):
        """'copied', 'skip' (already there) or 'fail'."""
        with self.lock:
            self._send(op="copy", i=i, dest=dest)
            return self._read().get("t")

    def close(self):
        try:
            self._send(op="quit")
            self.p.wait(3)
        except Exception:
            self.p.kill()


class Transfer(threading.Thread):
    """Copies a list of files one by one. Can be paused, stopped and started again later: finished files are skipped."""

    def __init__(self, helper, files, dest):
        super().__init__(daemon=True)
        self.helper, self.files, self.dest = helper, files, dest
        self.done = self.copied = self.skipped = self.failed = 0
        self.total_bytes = sum(f[2] for f in files)
        self.bytes = 0
        self.paused = threading.Event()
        self.stopped = False
        self.finished = False

    def run(self):
        for i, rel, size in self.files:
            while self.paused.is_set() and not self.stopped:
                time.sleep(0.2)
            if self.stopped:
                break
            try:
                r = self.helper.copy(i, self.dest)
            except Exception:
                r = "fail"
                self.stopped = True
            self.done += 1
            self.bytes += size
            if r == "copied": self.copied += 1
            elif r == "skip": self.skipped += 1
            else: self.failed += 1
        self.finished = True
