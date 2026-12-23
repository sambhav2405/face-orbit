using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FaceOrbit;

/// <summary>Guests on the same Wi-Fi take a selfie and get only their own photos. A tiny web server on this laptop.</summary>
public sealed class Share
{
    readonly Func<List<Person>> people;
    readonly Func<FaceEngine> engine;
    TcpListener listener;
    string code;
    readonly Dictionary<string, List<Shot>> sessions = new();
    readonly Dictionary<string, List<DateTime>> tries = new();
    public string Url { get; private set; }
    public int Guests { get; private set; }
    public bool On => listener != null;

    public Share(Func<List<Person>> people, Func<FaceEngine> engine) { this.people = people; this.engine = engine; }

    static string Random(int n) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(n)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    static string LanIp()
    {
        try { using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); s.Connect("10.255.255.255", 1); return ((IPEndPoint)s.LocalEndPoint).Address.ToString(); }
        catch { return "127.0.0.1"; }
    }

    public void Start()
    {
        if (On) return;
        code = Random(9); sessions.Clear(); tries.Clear(); Guests = 0;
        try { listener = new TcpListener(IPAddress.Any, 8765); listener.ExclusiveAddressUse = true; listener.Start(); }
        catch (SocketException) { listener = new TcpListener(IPAddress.Any, 0); listener.Start(); }
        Url = $"http://{LanIp()}:{((IPEndPoint)listener.LocalEndpoint).Port}/e/{code}";
        var l = listener;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() => Serve(c));
            }
        });
    }

    public void Stop() { listener?.Stop(); listener = null; Url = null; lock (sessions) sessions.Clear(); }

    void Serve(TcpClient client)
    {
        using var c = client;
        try
        {
            c.ReceiveTimeout = c.SendTimeout = 60000;
            var s = c.GetStream();
            var head = new List<byte>(); int b;
            while ((b = s.ReadByte()) >= 0) { head.Add((byte)b); int n = head.Count; if (n > 16000) return; if (n >= 4 && head[n - 4] == 13 && head[n - 3] == 10 && head[n - 2] == 13 && head[n - 1] == 10) break; }
            var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return;
            var target = first[1].Split('?');
            var p = target[0].Trim('/').Split('/');
            void Send(int status, byte[] body, string type, string name = null)
            {
                var h = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n" + (name != null ? $"Content-Disposition: attachment; filename=\"{name}\"\r\n" : "") + "\r\n";
                var hb = Encoding.ASCII.GetBytes(h); s.Write(hb, 0, hb.Length); s.Write(body, 0, body.Length);
            }
            void Json(int status, object o) => Send(status, JsonSerializer.SerializeToUtf8Bytes(o), "application/json");
            var key = code;
            if (p.Length < 2 || p[0] != "e" || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(p[1]), Encoding.ASCII.GetBytes(key))) { Send(404, Encoding.ASCII.GetBytes("Not found"), "text/plain"); return; }
            if (first[0] == "POST" && p.Length == 3 && p[2] == "match")
            {
                var ip = ((IPEndPoint)c.Client.RemoteEndPoint).Address.ToString();
                lock (tries)
                {
                    var recent = tries.GetValueOrDefault(ip, new()).Where(t => (DateTime.Now - t).TotalHours < 1).ToList();
                    if (recent.Count >= 15) { Json(429, new { error = "बहुत बार कोशिश हो गई। थोड़ी देर बाद आइए।" }); return; }
                    recent.Add(DateTime.Now); tries[ip] = recent;
                }
                var length = lines.Select(x => x.Split(':', 2)).Where(x => x.Length == 2 && x[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(x => int.Parse(x[1])).FirstOrDefault();
                if (length <= 0 || length > 12_000_000) { Json(413, new { error = "फ़ोटो बहुत बड़ी है।" }); return; }
                var data = new byte[length]; s.ReadExactly(data);
                Json(200, Match(data)); return;
            }
            if (p.Length == 2) { Send(200, Encoding.UTF8.GetBytes(Page), "text/html; charset=utf-8"); return; }
            List<Shot> mine = null;
            if (p.Length >= 4) lock (sessions) sessions.TryGetValue(p[3], out mine);
            if (mine == null) { Send(404, Encoding.ASCII.GetBytes("Expired. Take the selfie again."), "text/plain"); return; }
            if (p[2] == "p" && p.Length == 5 && int.TryParse(p[4], out var i) && i >= 0 && i < mine.Count)
            {
                var path = mine[i].Path; var ext = Path.GetExtension(path).ToLowerInvariant();
                if (target.Length > 1 && target[1].Contains("small"))
                {
                    var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 82 };
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Images.Load(path, 480)));
                    using var m = new MemoryStream(); enc.Save(m); Send(200, m.ToArray(), "image/jpeg");
                }
                else Send(200, File.ReadAllBytes(path), ext == ".png" ? "image/png" : "image/jpeg", $"photo_{i:00000}{ext}");
                return;
            }
            if (p[2] == "zip")
            {
                var tmp = Path.GetTempFileName();
                try
                {
                    File.Delete(tmp);
                    using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
                        for (int n = 0; n < mine.Count; n++) zip.CreateEntryFromFile(mine[n].Path, $"photo_{n:00000}{Path.GetExtension(mine[n].Path).ToLowerInvariant()}", CompressionLevel.NoCompression);
                    using var f = File.OpenRead(tmp);
                    var h = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {f.Length}\r\nContent-Disposition: attachment; filename=\"my_photos.zip\"\r\nConnection: close\r\n\r\n");
                    s.Write(h, 0, h.Length); f.CopyTo(s);
                }
                finally { File.Delete(tmp); }
                return;
            }
            Send(404, Encoding.ASCII.GetBytes("Not found"), "text/plain");
        }
        catch { /* a guest who walks away is not an error */ }
    }

    object Match(byte[] data)
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmp, data);
            var pic = Images.Pixels(Images.Load(tmp, 1280));
            var e = engine();
            List<Face> faces;
            lock (e) faces = e.Detect(pic).Where(f => f.Score >= 0.6f).OrderByDescending(f => f.Width).ToList();
            if (faces.Count == 0) return new { error = "चेहरा नहीं दिखा। रोशनी में, सामने से सेल्फ़ी लीजिए।" };
            if (faces.Count > 1 && faces[1].Width > 0.6f * faces[0].Width) return new { error = "फ़ोटो में एक से ज़्यादा लोग हैं। अकेले अपनी सेल्फ़ी दीजिए।" };
            float[] me; lock (e) me = e.Embed(pic, faces[0]);
            var mine = people().Where(p => Vec.Dot(me, p.Centre) >= 0.45f).SelectMany(p => p.Photos).Distinct().OrderByDescending(x => x.Taken).ToList();   // stricter than sorting
            if (mine.Count == 0) return new { error = "इस चेहरे की कोई फ़ोटो नहीं मिली। एक और साफ़ सेल्फ़ी से कोशिश कीजिए।" };
            var token = Random(18);
            lock (sessions) sessions[token] = mine;
            Guests++;
            return new { token, ids = Enumerable.Range(0, mine.Count).ToArray() };
        }
        catch { return new { error = "यह फ़ोटो खुल नहीं पाई। दूसरी फ़ोटो लीजिए।" }; }
        finally { File.Delete(tmp); }
    }

    const string Page = """
<!doctype html><html lang="hi"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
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
const base=location.pathname.replace(/\/$/,''),s=document.getElementById('s'),g=document.getElementById('g'),z=document.getElementById('z');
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
</script></body></html>
""";
}
