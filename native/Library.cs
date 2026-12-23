using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Windows;

namespace FaceOrbit;

public sealed class Shot { public string Path { get; set; } public DateTime Taken { get; set; } public long Stamp { get; set; } public List<float[]> Faces { get; set; } = new(); public List<float[]> Boxes { get; set; } = new(); }
public sealed class Person { public string Name; public readonly HashSet<Shot> Photos = new(); public float[] Sum = new float[512], Centre; public Shot Cover; public float[] CoverBox; public float Best; }

/// <summary>The photos of one folder: reads faces once (remembered for next time), groups them into people.</summary>
public sealed class Library
{
    static readonly string[] Types = { ".jpg", ".jpeg", ".png", ".bmp", ".jfif" };
    #if STORE
    public const string Product = "FaceOrbitStore";
#else
    public const string Product = "FaceOrbit";
#endif
    public static readonly string Root = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product);
    public static readonly string DataDir = System.IO.Path.Combine(Root, "native");
    public string Folder { get; private set; }
    public List<Shot> Shots { get; private set; } = new();
    public List<Person> People { get; private set; } = new();

    public bool Accurate { get; set; }
    public float Strictness { get; set; } = 0.40f;
    string Key => (Accurate ? "hq-" : "") + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Folder.ToLowerInvariant())))[..16];
    string CacheFile => System.IO.Path.Combine(DataDir, Key + ".json");

    static DateTime DateTaken(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            var f = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if (f.Metadata is BitmapMetadata m && DateTime.TryParse(m.DateTaken, out var d)) return d;
        }
        catch { }
        // WhatsApp and many cameras drop the date from the photo but keep it in the name (IMG-20250312-WA0001)
        var name = System.Text.RegularExpressions.Regex.Match(System.IO.Path.GetFileName(path), @"(?<!\d)(20\d\d)[-_]?(0[1-9]|1[0-2])[-_]?(0[1-9]|[12]\d|3[01])(?!\d)");
        var saved = File.GetLastWriteTime(path);
        if (name.Success && DateTime.TryParseExact(name.Groups[1].Value + name.Groups[2].Value + name.Groups[3].Value, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var named) && named <= DateTime.Now)
            return named == saved.Date ? saved : named;
        return saved;
    }

    public void Open(string folder)
    {
        Folder = folder; People = new();
        var old = new Dictionary<string, Shot>();
        Directory.CreateDirectory(DataDir);
        try { if (File.Exists(CacheFile)) old = JsonSerializer.Deserialize<List<Shot>>(File.ReadAllText(CacheFile)).ToDictionary(s => s.Path); } catch { }
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        Shots = Directory.EnumerateFiles(folder, "*", opts)
            .Where(p => Types.Contains(System.IO.Path.GetExtension(p).ToLowerInvariant()))
            .Select(p =>
            {
                long stamp = File.GetLastWriteTimeUtc(p).Ticks;
                return old.TryGetValue(p, out var s) && s.Stamp == stamp ? s : new Shot { Path = p, Taken = DateTaken(p), Stamp = stamp, Faces = null };
            })
            .OrderByDescending(s => s.Taken).ToList();
    }

    public void Sort(FaceEngine engine, DateTime? from, DateTime? to, Action<int, int> progress, CancellationToken stop)
    {
        var chosen = Shots.Where(s => (from == null || s.Taken.Date >= from) && (to == null || s.Taken.Date <= to)).ToList();
        int done = 0;
        var people = new List<Person>();
        foreach (var shot in chosen)
        {
            if (stop.IsCancellationRequested) break;
            if (shot.Faces == null)
            {
                shot.Faces = new(); shot.Boxes = new();
                try
                {
                    var pic = Images.Pixels(Images.Load(shot.Path, 1280));
                    lock (engine)
                        foreach (var f in engine.Detect(pic).Where(f => f.Width >= pic.W * 0.025f))
                        {
                            shot.Faces.Add(engine.Embed(pic, f));
                            shot.Boxes.Add(new[] { f.X1 / pic.W, f.Y1 / pic.H, f.X2 / pic.W, f.Y2 / pic.H, f.Score });
                        }
                }
                catch { /* an unreadable picture is skipped */ }
            }
            var joined = Add(people, shot);
            progress(++done, chosen.Count);
            Seen?.Invoke(shot, joined);
        }
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(CacheFile, JsonSerializer.Serialize(Shots.Where(s => s.Faces != null).ToList()));
        Finish(people);
    }

    /// <summary>Told about every photo as it is read, with the people it went to (on the sorting thread).</summary>
    public Action<Shot, Person[]> Seen;

    Person[] Add(List<Person> people, Shot shot)
    {
        var used = new HashSet<Person>();
        for (int i = 0; i < shot.Faces.Count; i++)
        {
            var e = shot.Faces[i]; Person best = null; float s = Strictness;
            foreach (var p in people) { if (used.Contains(p)) continue; var v = Vec.Dot(p.Centre, e); if (v > s) { s = v; best = p; } }
            if (best == null) { best = new Person(); people.Add(best); }
            for (int k = 0; k < 512; k++) best.Sum[k] += e[k];
            best.Centre = Vec.Normal(best.Sum);
            lock (best.Photos) best.Photos.Add(shot);
            used.Add(best);
            var box = shot.Boxes[i];
            float weight = box[4] * Math.Min(box[2] - box[0], 0.4f);
            if (weight > best.Best) { best.Best = weight; best.Cover = shot; best.CoverBox = box; }
        }
        return used.ToArray();
    }

    void Finish(List<Person> people)
    {
        // join groups of one person: very similar average faces that never appear together
        for (bool changed = true; changed;)
        {
            changed = false;
            people = people.OrderByDescending(p => p.Photos.Count).ToList();
            for (int i = 0; i < people.Count && !changed; i++)
                for (int j = i + 1; j < people.Count && !changed; j++)
                {
                    Person a = people[i], b = people[j];
                    if (Vec.Dot(a.Centre, b.Centre) < 0.52f || a.Photos.Count(b.Photos.Contains) > b.Photos.Count / 10) continue;
                    for (int k = 0; k < 512; k++) a.Sum[k] += b.Sum[k];
                    a.Centre = Vec.Normal(a.Sum); a.Photos.UnionWith(b.Photos);
                    people.RemoveAt(j); changed = true;
                }
        }
        int minimum = people.Count > 12 ? 2 : 1, n = 0;
        People = people.Where(p => p.Photos.Count >= minimum).OrderByDescending(p => p.Photos.Count).ToList();
        foreach (var p in People) { n++; p.Name = $"Person {n}"; }
        KnownNames.Apply(People);
    }

    /// <summary>One person from two: the user says they are the same.</summary>
    public void Merge(Person keep, Person other)
    {
        keep.Photos.UnionWith(other.Photos);
        for (int k = 0; k < 512; k++) keep.Sum[k] += other.Sum[k];
        keep.Centre = Vec.Normal(keep.Sum);
        People.Remove(other);
    }

    public void Rename(Person p, string name)
    {
        p.Name = name;
        KnownNames.Remember(name, p.Centre);
    }
}

/// <summary>Names the person typed, remembered for every folder (the same known.json the earlier app wrote).</summary>
public static class KnownNames
{
    static string FilePath => System.IO.Path.Combine(Library.Root, "known.json");
    static Dictionary<string, float[]> Load() { try { return JsonSerializer.Deserialize<Dictionary<string, float[]>>(File.ReadAllText(FilePath)); } catch { return new(); } }
    public static void Remember(string name, float[] centre)
    {
        var known = Load();
        foreach (var k in known.Where(k => k.Value.Length == 512 && Vec.Dot(k.Value, centre) >= 0.5f).Select(k => k.Key).ToList()) known.Remove(k);
        if (!string.IsNullOrEmpty(name)) known[name] = centre;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath));
        File.WriteAllText(FilePath, JsonSerializer.Serialize(known));
    }
    public static void Apply(List<Person> people)
    {
        var taken = new HashSet<Person>();
        foreach (var (name, v) in Load())
        {
            if (v.Length != 512) continue;
            var best = people.Where(p => !taken.Contains(p)).MaxBy(p => Vec.Dot(p.Centre, v));
            if (best != null && Vec.Dot(best.Centre, v) >= 0.5f) { best.Name = name; taken.Add(best); }
        }
    }
}
