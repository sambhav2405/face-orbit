using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FaceOrbit;

public sealed class DriveFile { public string Id, Name, Folder; }
public sealed class DrivePerson { public float[] Sum = new float[512], Centre; public HashSet<string> Photos = new(); public float Size; public byte[] Crop; }
public sealed class DriveFace { public float[] Emb { get; set; } public float Width { get; set; } public byte[] Crop { get; set; } }

/// <summary>People in a shared Drive folder. Only previews are read (in memory) to find faces; originals are downloaded only for what you choose.</summary>
public sealed class DriveFinder
{
    static readonly HttpClient Web = Make();
    static HttpClient Make() { var c = new HttpClient { Timeout = TimeSpan.FromSeconds(90) }; c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 FaceOrbit"); return c; }
    public string Title = "Drive folder";
    public List<DriveFile> Files = new();
    public Dictionary<string, List<DriveFace>> Faces = new();
    public List<DrivePerson> People = new();
    public int Failed;

    public static string FolderId(string link)
    {
        var m = Regex.Match(link, @"/folders/([\w-]{10,100})"); if (!m.Success) m = Regex.Match(link, @"[?&]id=([\w-]{10,100})");
        if (m.Success) return m.Groups[1].Value;
        return !link.Contains("drive.google.com") && Regex.IsMatch(link.Trim(), @"^[\w-]{10,100}$") ? link.Trim() : null;
    }

    static async Task<(byte[] Data, string Type)> Fetch(string url, CancellationToken stop)
    {
        for (int n = 0; ; n++)
        {
            try
            {
                using var r = await Web.GetAsync(url, stop);
                if (r.IsSuccessStatusCode) return (await r.Content.ReadAsByteArrayAsync(stop), r.Content.Headers.ContentType?.MediaType ?? "");
                if (n >= 3 || r.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)) r.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException) when (n < 3) { }
            await Task.Delay(TimeSpan.FromSeconds(2 * (n + 1) * (n + 1)), stop);          // Google asks us to slow down
        }
    }

    public async Task Scan(string link, FaceEngine engine, string cacheDir, Action<string, int, int> progress, CancellationToken stop)
    {
        var root = FolderId(link) ?? throw new ArgumentException("This is not a Google Drive folder link.");
        Files = new(); People = new(); Faces = new(); Failed = 0;
        var queue = new Queue<(string Id, string Path)>(); queue.Enqueue((root, "")); var seen = new HashSet<string>();
        while (queue.Count > 0 && Files.Count < 30000)
        {
            var (id, path) = queue.Dequeue();
            if (!seen.Add(id)) continue;
            var page = System.Text.Encoding.UTF8.GetString((await Fetch($"https://drive.google.com/embeddedfolderview?id={id}", stop)).Data);
            if (path == "") { var t = Regex.Match(page, "<title>(.*?)</title>", RegexOptions.Singleline); if (t.Success) Title = WebUtility.HtmlDecode(t.Groups[1].Value); }
            foreach (Match m in Regex.Matches(page, "id=\"entry-([\\w-]+)\".*?href=\"([^\"]+)\".*?flip-entry-title\">(.*?)</div>", RegexOptions.Singleline))
            {
                string name = WebUtility.HtmlDecode(m.Groups[3].Value);
                if (m.Groups[2].Value.Contains("/folders/")) queue.Enqueue((m.Groups[1].Value, path.Length == 0 ? Safe(name) : path + "/" + Safe(name)));
                else if (Regex.IsMatch(name, @"\.(jpe?g|png|webp)$", RegexOptions.IgnoreCase)) Files.Add(new DriveFile { Id = m.Groups[1].Value, Name = name, Folder = path });
            }
            progress("Looking through folders", Files.Count, 0);
        }
        if (Files.Count == 0) throw new InvalidOperationException("No photos found. Is the folder shared as \"Anyone with the link\"?");

        var cacheFile = Path.Combine(cacheDir, $"drive-{root}.json");
        Dictionary<string, List<DriveFace>> cache = new();
        try { cache = JsonSerializer.Deserialize<Dictionary<string, List<DriveFace>>>(File.ReadAllText(cacheFile)) ?? new(); } catch { }
        int done = 0;
        try
        {
            foreach (var part in Files.Chunk(8))
            {
                stop.ThrowIfCancellationRequested();
                var previews = await Task.WhenAll(part.Select(async f =>
                {
                    if (cache.ContainsKey(f.Id)) return (f, Data: (byte[])null);
                    try { var (data, type) = await Fetch($"https://drive.google.com/thumbnail?id={f.Id}&sz=w1600", stop); return (f, Data: type.StartsWith("image") ? data : null); }
                    catch (OperationCanceledException) { throw; }
                    catch { return (f, Data: (byte[])null); }
                }));
                await Task.Run(() =>
                {
                    foreach (var (f, data) in previews)
                    {
                        if (data != null)
                        {
                            var tmp = Path.GetTempFileName();
                            try
                            {
                                File.WriteAllBytes(tmp, data);
                                var img = Images.Load(tmp, 1600); var pic = Images.Pixels(img);
                                lock (engine) cache[f.Id] = engine.Detect(pic).Where(x => x.Score >= 0.6f && x.Width >= 0.025f * pic.W).Select(x => new DriveFace { Emb = engine.Embed(pic, x), Width = x.Width / pic.W, Crop = Crop(img, x) }).ToList();
                            }
                            catch { Failed++; }
                            finally { File.Delete(tmp); }
                        }
                        else if (!cache.ContainsKey(f.Id)) Failed++;
                        progress("Finding faces", ++done, Files.Count);
                    }
                }, stop);
            }
        }
        finally
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(cacheFile, JsonSerializer.Serialize(cache));
            Faces = Files.Where(f => cache.ContainsKey(f.Id)).ToDictionary(f => f.Id, f => cache[f.Id]);
            Group();
        }
    }

    static byte[] Crop(System.Windows.Media.Imaging.BitmapSource img, Face f)
    {
        int side = (int)Math.Min(Math.Max(f.Width, f.Y2 - f.Y1) * 1.5, Math.Min(img.PixelWidth, img.PixelHeight));
        int x = (int)Math.Clamp((f.X1 + f.X2) / 2 - side / 2.0, 0, img.PixelWidth - side), y = (int)Math.Clamp((f.Y1 + f.Y2) / 2 - side / 2.0, 0, img.PixelHeight - side);
        var cut = new System.Windows.Media.Imaging.CroppedBitmap(img, new System.Windows.Int32Rect(x, y, side, side));
        var small = new System.Windows.Media.Imaging.TransformedBitmap(cut, new System.Windows.Media.ScaleTransform(160.0 / side, 160.0 / side));
        var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 85 };
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(small));
        using var m = new MemoryStream(); enc.Save(m); return m.ToArray();
    }

    void Group()
    {
        var groups = new List<DrivePerson>();
        foreach (var (id, faces) in Faces)
        {
            var used = new HashSet<DrivePerson>();
            foreach (var f in faces.OrderByDescending(f => f.Width))
            {
                DrivePerson best = null; float score = 0.42f;
                foreach (var g in groups) if (!used.Contains(g) && Vec.Dot(f.Emb, g.Centre) is var s && s > score) { best = g; score = s; }
                if (best == null) groups.Add(best = new DrivePerson());
                for (int k = 0; k < 512; k++) best.Sum[k] += f.Emb[k];
                best.Centre = Vec.Normal(best.Sum); best.Photos.Add(id);
                if (f.Width > best.Size) { best.Size = f.Width; best.Crop = f.Crop; }
                used.Add(best);
            }
        }
        People = groups.Where(g => g.Photos.Count >= (Files.Count < 30 ? 1 : 3)).OrderByDescending(g => g.Photos.Count).ToList();
    }

    /// <summary>any = at least one of them; together = all of them; alone = only that one face.</summary>
    public List<DriveFile> Select(List<DrivePerson> chosen, string mode)
    {
        if (chosen.Count == 0) return new();
        var ids = new HashSet<string>(chosen[0].Photos);
        foreach (var p in chosen.Skip(1)) if (mode == "together") ids.IntersectWith(p.Photos); else ids.UnionWith(p.Photos);
        if (mode == "alone") ids.RemoveWhere(i => Faces[i].Count != 1);
        return Files.Where(f => ids.Contains(f.Id)).ToList();
    }

    public static string Safe(string name) { var s = Regex.Replace(name, "[\\\\/:*?\"<>|\\x00-\\x1f]", "_").Trim(' ', '.'); return s.Length == 0 ? "Photos" : s[..Math.Min(80, s.Length)]; }

    static string Place(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            var m = (System.Windows.Media.Imaging.BitmapMetadata)System.Windows.Media.Imaging.BitmapDecoder.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation, System.Windows.Media.Imaging.BitmapCacheOption.None).Frames[0].Metadata;
            double Degrees(int refTag, int valueTag)          // EXIF GPS: degrees, minutes, seconds as fractions
            {
                var v = (ulong[])m.GetQuery($"/app1/ifd/gps/{{ushort={valueTag}}}");
                double d = 0, k = 1;
                foreach (var r in v) { d += (uint)r / (double)Math.Max(1u, (uint)(r >> 32)) / k; k *= 60; }
                return (string)m.GetQuery($"/app1/ifd/gps/{{ushort={refTag}}}") is "S" or "W" ? -d : d;
            }
            return FormattableString.Invariant($"{Degrees(1, 2):0.00}, {Degrees(3, 4):0.00}");
        }
        catch { return "No location saved"; }
    }

    public async Task<(string Root, int Saved, int Lost)> Download(List<DriveFile> items, string arrange, string folder, Action<string, int, int> progress, CancellationToken stop)
    {
        var root = Path.Combine(folder, Safe(Title) + DateTime.Now.ToString(" HHmmss"));
        Directory.CreateDirectory(root);
        int done = 0, lost = 0; var gate = new object();
        await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop }, async (item, token) =>
        {
            try
            {
                var (data, type) = await Fetch($"https://drive.usercontent.google.com/download?id={item.Id}&export=download&confirm=t", token);
                if (type.StartsWith("text/html")) throw new IOException("not a file");
                var tmp = Path.GetTempFileName(); File.WriteAllBytes(tmp, data);
                var sub = arrange == "folder" ? item.Folder : arrange == "place" ? Place(tmp) : "";
                if (arrange == "date")
                {
                    try { using var s = File.OpenRead(tmp); var m = (System.Windows.Media.Imaging.BitmapMetadata)System.Windows.Media.Imaging.BitmapDecoder.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation, System.Windows.Media.Imaging.BitmapCacheOption.None).Frames[0].Metadata; sub = DateTime.Parse(m.DateTaken).ToString("yyyy-MM-dd"); }
                    catch { sub = "No date saved"; }
                }
                var dest = Path.Combine(new[] { root }.Concat((sub ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Safe)).ToArray());
                Directory.CreateDirectory(dest);
                var name = Safe(item.Name); var stem = Path.GetFileNameWithoutExtension(name); var ext = Path.GetExtension(name);
                lock (gate)
                {
                    var target = Path.Combine(dest, name);
                    for (int k = 2; File.Exists(target); k++) target = Path.Combine(dest, $"{stem}_{k}{ext}");
                    File.Move(tmp, target);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { Interlocked.Increment(ref lost); }
            progress("Saving", Interlocked.Increment(ref done), items.Count);
        });
        return (root, items.Count - lost, lost);
    }
}
