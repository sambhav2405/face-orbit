using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace FaceOrbit;

public sealed class CloudError : Exception { public CloudError(string m) : base(m) { } }

/// <summary>Face Orbit groups: the same account, encryption and face scrambling as the phone app.
/// The password is only used to make keys and is never written to disk.</summary>
public sealed class Cloud
{
    const string Server = "https://faceorbit-groups.jainsambhav877.workers.dev";
    const int Part = 8 * 1024 * 1024;
    public static readonly string[] Videos = { ".mp4", ".mov", ".m4v", ".3gp", ".webm", ".mkv" };
    static readonly HttpClient Web = new() { Timeout = TimeSpan.FromMinutes(5) };
    public string User { get; private set; }
    string auth; byte[] vault;
    public JsonArray Groups { get; private set; } = new();
    static string AccountFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FaceOrbit", "account.dat");

    public Cloud()
    {
        try
        {
            var o = JsonNode.Parse(ProtectedData.Unprotect(File.ReadAllBytes(AccountFile), null, DataProtectionScope.CurrentUser));
            User = (string)o["user"]; auth = (string)o["auth"]; vault = Convert.FromBase64String((string)o["vault"]);
        }
        catch { User = null; }
    }

    static string B64u(byte[] b) => Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    static byte[] FromB64u(string s) { s = s.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '=')); }
    static byte[] Seal(byte[] key, byte[] plain, string kind)
    {
        var iv = RandomNumberGenerator.GetBytes(12); var cipher = new byte[plain.Length]; var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(iv, plain, cipher, tag, Encoding.ASCII.GetBytes(kind));
        return iv.Concat(cipher).Concat(tag).ToArray();
    }
    static byte[] Unseal(byte[] key, byte[] data, string kind)
    {
        var plain = new byte[data.Length - 28];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(data.AsSpan(0, 12), data.AsSpan(12, plain.Length), data.AsSpan(data.Length - 16), plain, Encoding.ASCII.GetBytes(kind));
        return plain;
    }

    static async Task<byte[]> Send(HttpMethod method, string path, byte[] body = null, string token = null)
    {
        using var req = new HttpRequestMessage(method, Server + path);
        req.Headers.UserAgent.ParseAdd("FaceOrbit-Desktop/2.0");
        if (token != null) req.Headers.Authorization = new("Bearer", token);
        if (body != null) req.Content = new ByteArrayContent(body);
        HttpResponseMessage r;
        try { r = await Web.SendAsync(req); } catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw new CloudError("No connection to the server. Check the internet."); }
        using (r)
        {
            var data = await r.Content.ReadAsByteArrayAsync();
            if (r.IsSuccessStatusCode) return data;
            string message = $"Server error {(int)r.StatusCode}";
            try { message = (string)JsonNode.Parse(data)["error"] ?? message; } catch { }
            throw new CloudError(message);
        }
    }
    static async Task<JsonNode> Call(HttpMethod method, string path, object body = null, string token = null) =>
        JsonNode.Parse(await Send(method, path, body == null ? null : JsonSerializer.SerializeToUtf8Bytes(body), token));

    Dictionary<string, object> Who(params (string, object)[] more)
    {
        var d = new Dictionary<string, object> { ["user"] = User, ["auth"] = auth };
        foreach (var (k, v) in more) d[k] = v;
        return d;
    }

    public async Task Login(string user, string password)
    {
        user = user.Trim().ToLowerInvariant();
        var raw = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes("faceorbit:" + user), 210_000, HashAlgorithmName.SHA256, 64);
        var a = B64u(raw[..32]); var v = raw[32..];
        var r = await Call(HttpMethod.Post, "/v1/account/login", new { user, auth = a });
        var groups = r["vault"] is JsonNode n && ((string)n)?.Length > 0 ? JsonNode.Parse(Unseal(v, Convert.FromBase64String((string)n), "vault")).AsArray() : new JsonArray();
        User = user; auth = a; vault = v; Groups = groups;
        Directory.CreateDirectory(Path.GetDirectoryName(AccountFile));
        File.WriteAllBytes(AccountFile, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(new { user, auth = a, vault = Convert.ToBase64String(v) }), null, DataProtectionScope.CurrentUser));
    }
    public async Task Signup(string user, string password)
    {
        user = user.Trim();
        if (!Regex.IsMatch(user, @"^[A-Za-z0-9_.]{4,24}$")) throw new CloudError("User name: 4 to 24 letters or numbers, no spaces");
        if (password.Length < 8) throw new CloudError("Password needs at least 8 characters");
        var raw = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes("faceorbit:" + user.ToLowerInvariant()), 210_000, HashAlgorithmName.SHA256, 64);
        await Call(HttpMethod.Post, "/v1/account/new", new { user = user.ToLowerInvariant(), auth = B64u(raw[..32]) });
        await Login(user, password);
    }
    public void Logout() { User = null; auth = null; vault = null; Groups = new(); try { File.Delete(AccountFile); } catch { } }

    public async Task Refresh()
    {
        if (User == null) return;
        var r = await Call(HttpMethod.Post, "/v1/account/login", Who());
        Groups = r["vault"] is JsonNode n && ((string)n)?.Length > 0 ? JsonNode.Parse(Unseal(vault, Convert.FromBase64String((string)n), "vault")).AsArray() : new JsonArray();
    }
    Task SaveGroups() => Call(HttpMethod.Post, "/v1/account/vault", Who(("vault", Convert.ToBase64String(Seal(vault, Encoding.UTF8.GetBytes(Groups.ToJsonString()), "vault")))));

    public async Task Create(string name, string admin, int days, bool approval)
    {
        if (User == null) throw new CloudError("Log in first");
        if (name.Trim().Length == 0 || admin.Trim().Length == 0) throw new CloudError("Write a group name and your name");
        var r = await Call(HttpMethod.Post, "/v1/groups", Who(("name", name.Trim()), ("adminName", admin.Trim()), ("shareAll", true), ("approval", approval), ("uploadByAll", false), ("allowDownload", true), ("days", days)));
        await Refresh();                                     // do not lose groups made meanwhile on the phone
        Groups.Add(new JsonObject { ["groupId"] = (string)r["groupId"], ["name"] = name.Trim(), ["memberId"] = (string)r["memberId"], ["token"] = (string)r["token"], ["key"] = B64u(RandomNumberGenerator.GetBytes(16)), ["admin"] = true });
        await SaveGroups();
    }

    static string Token(JsonNode g) => (string)g["token"];
    static byte[] Key(JsonNode g) => FromB64u((string)g["key"]);
    public Task<JsonNode> Info(JsonNode g) => Call(HttpMethod.Get, "/v1/group", token: Token(g));
    public async Task<(string Link, byte[] Qr)> Invite(JsonNode g)
    {
        var info = await Info(g);
        var link = $"{Server}/j#{(string)info["group"]["code"]}.{((string)g["key"]).TrimEnd('=')}";
        using var qr = new QRCoder.QRCodeGenerator().CreateQrCode(link, QRCoder.QRCodeGenerator.ECCLevel.M);
        return (link, new QRCoder.PngByteQRCode(qr).GetGraphic(6));
    }
    public Task Setting(JsonNode g, string key, bool value) => Call(HttpMethod.Post, "/v1/group", new Dictionary<string, object> { [key] = value }, Token(g));
    public Task NewCode(JsonNode g) => Call(HttpMethod.Post, "/v1/group", new { newCode = true }, Token(g));
    public Task AllowUpload(JsonNode g, string member, bool yes) => Call(HttpMethod.Post, $"/v1/members/{member}", new { canUpload = yes }, Token(g));
    public async Task Remove(JsonNode g, string member) { while ((bool?)(await Call(HttpMethod.Delete, $"/v1/members/{member}", token: Token(g)))["more"] == true) { } }
    public async Task Delete(JsonNode g)
    {
        var id = (string)g["groupId"];
        while ((bool?)(await Call(HttpMethod.Delete, "/v1/group", token: Token(g)))["more"] == true) { }
        await Refresh();
        for (int i = Groups.Count - 1; i >= 0; i--) if ((string)Groups[i]["groupId"] == id) Groups.RemoveAt(i);
        await SaveGroups();
    }

    /// <summary>The small face pictures a person sent when asking to join (only the group key opens them).</summary>
    public static List<byte[]> Selfie(JsonNode g, string sealedText)
    {
        var packed = Unseal(Key(g), Convert.FromBase64String(sealedText), "selfie");
        return JsonNode.Parse(packed).AsArray().Select(x => Convert.FromBase64String((string)x)).ToList();
    }
    public Task Approve(JsonNode g, string member, List<float[]> views)
    {
        var rounds = Rotation(Key(g));
        var all = views.SelectMany(v => Numbers(rounds, v)).ToArray();
        return Call(HttpMethod.Post, $"/v1/members/{member}/approve", new { emb = Convert.ToBase64String(all) }, Token(g));
    }

    static List<(float[] Signs, int[] Order)> Rotation(byte[] key)
    {
        using var mac = new HMACSHA256(key);
        byte[] block = Array.Empty<byte>(); int used = 0, counter = 0;
        int Next() { if (used == block.Length) { block = mac.ComputeHash(Encoding.ASCII.GetBytes($"face-rotation-{counter++}")); used = 0; } return block[used++]; }
        var rounds = new List<(float[], int[])>();
        for (int r = 0; r < 3; r++)
        {
            var signs = new float[512]; for (int i = 0; i < 512; i++) signs[i] = (Next() & 1) == 1 ? -1 : 1;
            var order = Enumerable.Range(0, 512).ToArray();
            for (int i = 511; i > 0; i--) { int hi = Next(), mid = Next(), lo = Next(); int j = ((hi << 16) | (mid << 8) | lo) % (i + 1); (order[i], order[j]) = (order[j], order[i]); }
            rounds.Add((signs, order));
        }
        return rounds;
    }
    static byte[] Numbers(List<(float[] Signs, int[] Order)> rounds, float[] emb)
    {
        var v = (float[])emb.Clone();
        foreach (var (signs, order) in rounds)
        {
            var moved = new float[512]; for (int i = 0; i < 512; i++) moved[i] = v[order[i]] * signs[order[i]];
            for (int h = 1; h < 512; h *= 2) for (int start = 0; start < 512; start += 2 * h) for (int i = start; i < start + h; i++) { float a = moved[i], b = moved[i + h]; moved[i] = a + b; moved[i + h] = a - b; }
            var scale = (float)(1 / Math.Sqrt(512)); for (int i = 0; i < 512; i++) moved[i] *= scale;
            v = moved;
        }
        return v.Select(x => unchecked((byte)(sbyte)Math.Clamp((int)Math.Floor(x * 500 + 0.5f), -127, 127))).ToArray();
    }

    static byte[] Jpeg(BitmapSource img, int quality)
    {
        var enc = new JpegBitmapEncoder { QualityLevel = quality };      // a fresh frame: location and camera details stay here
        enc.Frames.Add(BitmapFrame.Create(img, null, null, null));
        using var m = new MemoryStream(); enc.Save(m); return m.ToArray();
    }
    static byte[] WithLength(byte[] meta, byte[] body)
    {
        var len = BitConverter.GetBytes(meta.Length); if (BitConverter.IsLittleEndian) Array.Reverse(len);
        return len.Concat(meta).Concat(body).ToArray();
    }

    public async Task<string> Upload(JsonNode g, List<string> paths, FaceEngine engine, Action<string, int, int> progress, CancellationToken stop)
    {
        var info = await Info(g);
        if ((bool?)info["me"]["canUpload"] != true) return "The admin has not allowed you to upload to this group";
        var key = Key(g); var rounds = Rotation(key); int sent = 0, had = 0, failed = 0, done = 0;
        foreach (var path in paths)
        {
            if (stop.IsCancellationRequested) break;
            try
            {
                if (Videos.Contains(Path.GetExtension(path).ToLowerInvariant())) { if (await SendVideo(g, key, path, stop)) sent++; else had++; }
                else
                {
                    var (hash, meta, sealedPhoto) = await Task.Run(() =>
                    {
                        var h = Convert.ToHexString(HMACSHA256.HashData(key, File.ReadAllBytes(path))).ToLowerInvariant();
                        var pic = Images.Pixels(Images.Load(path, 1280));
                        List<string> faces;
                        lock (engine) faces = engine.Detect(pic).Where(f => f.Score >= 0.5f && f.Width >= 0.03f * pic.W).Take(60).Select(f => Convert.ToBase64String(Numbers(rounds, engine.Embed(pic, f)))).ToList();
                        var m = JsonSerializer.SerializeToUtf8Bytes(new { hash = h, thumb = Convert.ToBase64String(Seal(key, Jpeg(Images.Load(path, 320), 70), "thumb")), faces });
                        return (h, m, Seal(key, Jpeg(Images.Load(path, 2048), 82), "photo"));
                    });
                    var r = JsonNode.Parse(await Send(HttpMethod.Post, "/v1/photos", WithLength(meta, sealedPhoto), Token(g)));
                    if ((bool?)r["duplicate"] == true) had++; else sent++;
                }
            }
            catch (CloudError e)
            {
                if (new[] { "full", "ended", "member", "allowed", "Too many" }.Any(e.Message.Contains)) return $"{sent} photos added, then stopped: {e.Message}";
                failed++;
            }
            catch { failed++; }
            progress("Uploading", ++done, paths.Count);
        }
        return $"{sent} added to {(string)g["name"]}" + (had > 0 ? $", {had} were already there" : "") + (failed > 0 ? $", {failed} failed" : "");
    }

    static List<long> LocationMarks(string path)
    {
        using var f = File.OpenRead(path); var head = new byte[16]; long at = 0, size = f.Length;
        while (at + 8 <= size)
        {
            f.Position = at; int n = f.ReadAtLeast(head, 16, false); if (n < 8) break;
            long length = (uint)(head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3]);
            if (length == 1) length = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(8, 8));
            else if (length == 0) length = size - at;
            if (length < 8) break;
            if (Encoding.ASCII.GetString(head, 4, 4) == "moov")
            {
                var moov = new byte[Math.Min(length, size - at)]; f.Position = at; f.ReadExactly(moov);
                var found = new List<long>();
                foreach (var mark in new[] { new byte[] { 0xA9, (byte)'x', (byte)'y', (byte)'z' }, "loci"u8.ToArray() })
                    for (int i = moov.AsSpan().IndexOf(mark); i >= 0;) { found.Add(at + i); int next = moov.AsSpan(i + 4).IndexOf(mark); i = next < 0 ? -1 : i + 4 + next; }
                return found;
            }
            at += length;
        }
        return new();
    }
    /// <summary>The file in pieces, with the place where it was filmed blanked out.</summary>
    static IEnumerable<byte[]> Pieces(string path)
    {
        var marks = LocationMarks(path); long at = 0;
        using var f = File.OpenRead(path);
        var buffer = new byte[Part];
        for (int n; (n = f.ReadAtLeast(buffer, Part, false)) > 0; at += n)
        {
            var piece = buffer[..n];
            foreach (var m in marks) for (int j = 0; j < 4; j++) if (at <= m + j && m + j < at + n) piece[m + j - at] = (byte)"free"[j];
            yield return piece;
        }
    }
    static byte[] VideoThumb(string path)
    {
        var ff = Features.Ffmpeg(); var tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".jpg");
        try
        {
            if (ff != null)
            {
                var start = new System.Diagnostics.ProcessStartInfo(ff) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "-y", "-loglevel", "error", "-i", path, "-frames:v", "1", tmp }) start.ArgumentList.Add(a);
                System.Diagnostics.Process.Start(start).WaitForExit(30000);
                if (File.Exists(tmp)) return Jpeg(Images.Load(tmp, 320), 70);
            }
        }
        catch { }
        finally { try { File.Delete(tmp); } catch { } }
        var grey = BitmapSource.Create(320, 320, 96, 96, System.Windows.Media.PixelFormats.Gray8, null, Enumerable.Repeat((byte)40, 320 * 320).ToArray(), 320);
        return Jpeg(grey, 70);
    }
    async Task<bool> SendVideo(JsonNode g, byte[] key, string path, CancellationToken stop)
    {
        using var digest = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        foreach (var piece in Pieces(path)) digest.AppendData(piece);
        var hash = Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
        int n = (int)Math.Max(1, (new FileInfo(path).Length + Part - 1) / Part), k = 0; string id = null;
        try
        {
            foreach (var piece in Pieces(path))
            {
                if (stop.IsCancellationRequested) throw new CloudError("Stopped");
                var box = Seal(key, piece, $"video:{k}:{n}");
                if (k == 0)
                {
                    var meta = JsonSerializer.SerializeToUtf8Bytes(new { hash, video = n, faces = Array.Empty<string>(), thumb = Convert.ToBase64String(Seal(key, VideoThumb(path), "thumb")) });
                    var r = JsonNode.Parse(await Send(HttpMethod.Post, "/v1/photos", WithLength(meta, box), Token(g)));
                    if ((bool?)r["duplicate"] == true) return false;
                    id = (string)r["id"];
                }
                else await Send(HttpMethod.Post, $"/v1/photos/{id}/part?n={k}", box, Token(g));
                k++;
            }
        }
        catch { if (id != null) try { await Send(HttpMethod.Delete, $"/v1/photos/{id}", token: Token(g)); } catch { } throw; }
        return true;
    }

    public async Task<(string Folder, string Message)> Download(JsonNode g, string folder, Action<string, int, int> progress, CancellationToken stop)
    {
        var key = Key(g); var ids = new List<(string Id, int Parts)>(); string before = null;
        do
        {
            var page = await Call(HttpMethod.Get, "/v1/photos" + (before == null ? "" : $"?before={before}"), token: Token(g));
            foreach (var p in page["photos"].AsArray()) ids.Add(((string)p["id"], (int?)p["video"] ?? 0));
            before = page["next"]?.ToString();
        } while (!string.IsNullOrEmpty(before));
        var name = new string(((string)g["name"]).Where(c => char.IsLetterOrDigit(c) || " _-".Contains(c)).ToArray()).Trim();
        var dest = Path.Combine(folder, name.Length > 0 ? name : "Group"); Directory.CreateDirectory(dest);
        int saved = 0, failed = 0, done = 0;
        foreach (var (id, parts) in ids)
        {
            if (stop.IsCancellationRequested) break;
            var target = Path.Combine(dest, "fo_" + new string(id.Where(char.IsLetterOrDigit).ToArray()) + (parts > 0 ? ".mp4" : ".jpg"));
            try
            {
                if (!File.Exists(target))
                {
                    if (parts > 0)
                    {
                        using (var f = File.Create(target + ".part"))
                            for (int k = 0; k < parts; k++) f.Write(Unseal(key, await Send(HttpMethod.Get, $"/v1/photos/{id}?part={k}", token: Token(g)), $"video:{k}:{parts}"));
                        File.Move(target + ".part", target);
                    }
                    else File.WriteAllBytes(target, Unseal(key, await Send(HttpMethod.Get, $"/v1/photos/{id}", token: Token(g)), "photo"));
                    saved++;
                }
            }
            catch { failed++; }
            progress("Downloading", ++done, ids.Count);
        }
        return (dest, $"{saved} new files saved" + (failed > 0 ? $", {failed} failed" : ""));
    }
}
