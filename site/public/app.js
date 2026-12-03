// A slowly turning 3D globe of abstract "photos" (drawn here: no real people, no outside images).
(() => {
  const calm = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const cv = document.getElementById('orbit');
  if (cv) {
    const g = cv.getContext('2d');
    const hues = [28, 38, 18, 200, 262, 342, 160, 48];
    const tiles = [];
    const make = i => {
      const c = document.createElement('canvas'); c.width = c.height = 96;
      const x = c.getContext('2d'), h = hues[i % hues.length];
      const bg = x.createLinearGradient(0, 0, 96, 96);
      bg.addColorStop(0, `hsl(${h} 52% 44%)`); bg.addColorStop(1, `hsl(${h + 30} 40% 16%)`);
      x.fillStyle = bg; x.beginPath(); x.roundRect(0, 0, 96, 96, 20); x.fill();
      x.fillStyle = `hsl(${h + 14} 70% 84% / .92)`;
      x.beginPath(); x.arc(48, 38, 17 + (i % 3) * 2, 0, 7); x.fill();
      x.beginPath(); x.ellipse(48, 92, 29 + (i % 4) * 2, 30, 0, Math.PI, 0); x.fill();
      return c;
    };
    for (let i = 0; i < 16; i++) tiles.push(make(i));
    const N = 110, pts = [];
    for (let k = 0; k < N; k++) {
      const y = 1 - (k + .5) * 2 / N, r = Math.sqrt(1 - y * y), a = k * 2.399963;
      pts.push({ x: Math.cos(a) * r, y, z: Math.sin(a) * r, t: tiles[k % tiles.length] });
    }
    let W = 0, H = 0, ry = 0, rx = -.28, vel = .0016, drag = null, seen = true;
    const size = () => {
      const d = Math.min(devicePixelRatio || 1, 2);
      W = cv.clientWidth; H = cv.clientHeight; cv.width = W * d; cv.height = H * d; g.setTransform(d, 0, 0, d, 0, 0);
    };
    addEventListener('resize', () => { size(); if (calm) draw(); });
    cv.addEventListener('pointerdown', e => { drag = { x: e.clientX, y: e.clientY }; });
    addEventListener('pointerup', () => drag = null);
    addEventListener('pointermove', e => {
      if (!drag) return;
      ry += (e.clientX - drag.x) * .005; rx = Math.max(-1, Math.min(1, rx + (e.clientY - drag.y) * .003));
      vel = (e.clientX - drag.x) * .0006 || vel; drag = { x: e.clientX, y: e.clientY };
    });
    new IntersectionObserver(e => seen = e[0].isIntersecting).observe(cv);
    function draw() {
      g.clearRect(0, 0, W, H);
      const R = Math.max(W, H) * .42, f = 3.1, cy = Math.cos(ry), sy = Math.sin(ry), cx = Math.cos(rx), sx = Math.sin(rx);
      const out = pts.map(p => {
        const x = p.x * cy - p.z * sy, z0 = p.x * sy + p.z * cy;
        const y = p.y * cx - z0 * sx, z = p.y * sx + z0 * cx;
        const s = f / (f - z);
        return { x: W / 2 + x * R * s, y: H / 2 + y * R * .78 * s, z, s, t: p.t };
      }).sort((a, b) => a.z - b.z);
      for (const p of out) {
        const w = Math.min(W, 900) * .062 * p.s;
        g.globalAlpha = .12 + .8 * (p.z + 1) / 2;
        g.drawImage(p.t, p.x - w / 2, p.y - w / 2, w, w);
      }
      g.globalAlpha = 1;
    }
    size();
    if (calm) draw();
    else (function loop() {
      if (seen) { if (!drag) { ry += vel; vel += (.0016 - vel) * .02; } draw(); }
      requestAnimationFrame(loop);
    })();
  }
  // cards lean towards the pointer
  if (!calm && matchMedia('(hover:hover)').matches) document.querySelectorAll('.card').forEach(c => {
    if (c.closest('.dl')) return;                       // download buttons must never move under the pointer
    c.addEventListener('pointermove', e => {
      const r = c.getBoundingClientRect(), x = (e.clientX - r.left) / r.width - .5, y = (e.clientY - r.top) / r.height - .5;
      c.style.transform = `rotateY(${x * 9}deg) rotateX(${-y * 9}deg) translateY(-4px)`;
    });
    c.addEventListener('pointerleave', () => c.style.transform = '');
  });
  document.querySelectorAll('.dl a.btn').forEach(a => a.addEventListener('click', () => {
    const m = document.getElementById('dlmsg');
    m.hidden = false;
    m.textContent = 'Download started: ' + a.getAttribute('href').split('/').pop() + '. It is a large file, so check your browser downloads. Nothing there? Open this page in Chrome (not inside WhatsApp or Instagram), or use the releases page below.';
  }));
  const io = new IntersectionObserver(list => list.forEach(e => { if (e.isIntersecting) { e.target.classList.add('in'); io.unobserve(e.target); } }), { threshold: 0 });
  document.querySelectorAll('.reveal').forEach(n => io.observe(n));
})();
