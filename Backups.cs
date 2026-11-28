using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReforgerLauncher;

// Backups of everything a server or the game keeps in its profile: the profile folder's own "profile" folder ($profile:
// to mods), which holds the game's saves (.save), Enfusion Persistence campaigns such as Freedom Fighters' (.db), and
// every mod's own saves, settings and loadouts. Most of it is rewritten in place with no history (Freedom Fighters keeps
// one save per campaign; the game deletes all but its newest savepoints), so the launcher keeps it:
// - before it starts a server or the game on a profile, and when that stops;
// - while one runs, every Advanced.BackupMinutes, at a moment its files have been quiet for QuietSeconds (between two
//   saves) and stay unchanged while they're read - whatever writes them, so no game mode or mod has to be known.
// Stored once per content: <profile>\backup\auto\objects holds each distinct file (gzip, named by its SHA-256) and
// snapshots\ one list of files per backup, so a backup costs only what changed since the one before. Left out: a file
// over 64 MB or a top-level folder over 512 MB (trace logs and caches, not saves).
public static class SaveBackups
{
    public const int KeepRecent = 48, KeepDays = 30, QuietSeconds = 20;
    public const long MaxFileBytes = 64L << 20, MaxEntryBytes = 512L << 20;

    public enum Result { Taken, Unchanged, Busy, Empty }

    public sealed class FileRec
    {
        public string P { get; set; } = "";   // path inside the profile's data folder
        public long S { get; set; }           // size
        public long T { get; set; }           // last write, UTC ticks
        public string H { get; set; } = "";   // SHA-256 of the content (lowercase hex)
    }

    public sealed class Skip
    {
        public string P { get; set; } = "";
        public long S { get; set; }
        public string Why { get; set; } = "";
    }

    // A backup: its summary (snapshots\<name>.json) and file list (snapshots\<name>.files.gz).
    public sealed class Snapshot
    {
        public DateTime Time { get; set; }
        public string Reason { get; set; } = "";
        public long Added { get; set; }                                    // bytes it added to the store
        public int FileCount { get; set; }
        public long DataBytes { get; set; }
        public List<string> Changed { get; set; } = new();                 // items that differ from the backup before
        public Dictionary<string, int> Played { get; set; } = new();       // Freedom Fighters campaign item -> seconds played
        public List<Skip> Skipped { get; set; } = new();
        [System.Text.Json.Serialization.JsonIgnore] public string Name = "", Root = "";
    }

    // A part of the profile a restore puts back as a whole: a campaign, one scenario's game saves, a mod's folder...
    public sealed class Item
    {
        public string Root = "", Kind = "", Title = "";
        public bool IsSave => Kind is "Campaign save" or "Game save";
    }

    static readonly object Gate = new();
    static readonly Regex NameRx = new(@"^(\d{4}-\d\d-\d\d_\d\d-\d\d-\d\d)_([a-z-]+)$");
    static readonly Regex PlayRx = new(@"""m_iGameplayTime""\s*:\s*(\d+)");
    static readonly JsonSerializerOptions JsonOpt = new() { WriteIndented = false };

    public static string DataDir(string root) => Path.Combine(root, "profile");
    public static string StoreDir(string root) => Path.Combine(root, "backup", "auto");
    static string SnapDir(string root) => Path.Combine(StoreDir(root), "snapshots");
    static string ObjectPath(string root, string h) => Path.Combine(StoreDir(root), "objects", h[..2], h + ".gz");

    public static string ReasonText(string reason) => reason switch
    {
        "start" => "Before starting", "running" => "While running", "stop" => "After it stopped", "crash" => "After a crash",
        "manual" => "Made by hand", "before-restore" => "Before a restore", _ => reason,
    };

    // ---------------------------------------------------------------------------------------------------------------
    // What's in a profile

    sealed class Scan
    {
        public readonly List<(string Rel, FileInfo Info)> Files = new();
        public readonly List<Skip> Skipped = new();
        public DateTime NewestUtc = DateTime.MinValue;
    }

    static Scan ScanData(string data)
    {
        var scan = new Scan();
        var dir = new DirectoryInfo(data);
        if (!dir.Exists) return scan;
        void Add(FileInfo f)
        {
            var rel = Path.GetRelativePath(data, f.FullName);
            if (f.Length > MaxFileBytes) { scan.Skipped.Add(new Skip { P = rel, S = f.Length, Why = "over 64 MB" }); return; }
            scan.Files.Add((rel, f));
            if (f.LastWriteTimeUtc > scan.NewestUtc) scan.NewestUtc = f.LastWriteTimeUtc;
        }
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if (entry is FileInfo file) { Add(file); continue; }
            var files = Files((DirectoryInfo)entry).ToList();
            long total = files.Sum(x => x.Length);
            if (total > MaxEntryBytes) { scan.Skipped.Add(new Skip { P = entry.Name, S = total, Why = "folder over 512 MB" }); continue; }
            foreach (var f in files) Add(f);
        }
        return scan;
    }

    static IEnumerable<FileInfo> Files(DirectoryInfo d)
    {
        try { return d.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Enumerable.Empty<FileInfo>(); }
    }

    static bool SameFiles(Scan scan, IReadOnlyCollection<FileRec> files)
    {
        if (scan.Files.Count != files.Count) return false;
        var map = files.ToDictionary(f => f.P, StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, fi) in scan.Files)
            if (!map.TryGetValue(rel, out var r) || r.S != fi.Length || r.T != fi.LastWriteTimeUtc.Ticks) return false;
        return true;
    }

    // Which item a file belongs to. Campaign roots: folders holding the RootEntityCollections an EPF save has.
    public static string ItemOf(string rel, ICollection<string> campaigns)
    {
        foreach (var c in campaigns) if (rel.StartsWith(c + "\\", StringComparison.OrdinalIgnoreCase)) return c;
        var s = rel.Split('\\');
        if (s.Length == 1) return rel;
        if (s[0].Equals(".db", StringComparison.OrdinalIgnoreCase)) return s.Length > 2 ? $"{s[0]}\\{s[1]}" : rel;
        if (s[0].Equals(".save", StringComparison.OrdinalIgnoreCase))
        {
            int g = Array.FindIndex(s, x => x.Equals("game", StringComparison.OrdinalIgnoreCase));
            if (g > 0 && s.Length > g + 2) return string.Join("\\", s.Take(g + 2));
            int keep = s[1].StartsWith("app", StringComparison.OrdinalIgnoreCase) && s[1].Contains("_user") ? 3 : 2;
            return s.Length > keep ? string.Join("\\", s.Take(keep)) : rel;
        }
        return s[0];
    }

    public static HashSet<string> CampaignRoots(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            if (!p.StartsWith(".db\\", StringComparison.OrdinalIgnoreCase)) continue;
            int i = p.IndexOf("\\RootEntityCollections\\", StringComparison.OrdinalIgnoreCase);
            if (i > 0) set.Add(p[..i]);
        }
        return set;
    }

    public static Item Describe(string root)
    {
        var s = root.Split('\\');
        if (s[0].Equals(".db", StringComparison.OrdinalIgnoreCase))
            return new Item { Root = root, Kind = "Campaign save", Title = string.Join(" / ", s.Skip(1)) };
        if (s[0].Equals(".save", StringComparison.OrdinalIgnoreCase))
        {
            int g = Array.FindIndex(s, x => x.Equals("game", StringComparison.OrdinalIgnoreCase));
            if (g > 0 && s.Length == g + 2) return new Item { Root = root, Kind = "Game save", Title = Regex.Replace(s[^1], "^[0-9A-F]{16}-", "") };
            return new Item { Root = root, Kind = "Game settings", Title = s[^1] };
        }
        return new Item { Root = root, Kind = "Mod data", Title = root };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Taking one

    // Backs up the profile when it changed since its last backup (always when force). With quietSeconds, only when its
    // files haven't been written for that long - else Busy, to try again shortly. Busy too when something changes while
    // it's read (the snapshot isn't kept: it would mix two saves).
    public static Result Take(string root, string reason, int quietSeconds = 0, bool force = false)
    {
        lock (Gate)
        {
            var data = DataDir(root);
            var scan = ScanData(data);
            if (scan.Files.Count == 0) return Result.Empty;
            if (quietSeconds > 0 && DateTime.UtcNow - scan.NewestUtc < TimeSpan.FromSeconds(quietSeconds)) return Result.Busy;
            var last = Snapshots(root).FirstOrDefault();
            var lastFiles = last != null ? FilesOf(last) : null;
            if (!force && lastFiles != null && SameFiles(scan, lastFiles)) return Result.Unchanged;
            var prev = lastFiles?.ToDictionary(f => f.P, StringComparer.OrdinalIgnoreCase);

            var files = new List<FileRec>(scan.Files.Count);
            long added = 0;
            foreach (var (rel, fi) in scan.Files)
            {
                long ticks = fi.LastWriteTimeUtc.Ticks;
                if (prev != null && prev.TryGetValue(rel, out var p) && p.S == fi.Length && p.T == ticks && File.Exists(ObjectPath(root, p.H)))
                {
                    files.Add(new FileRec { P = rel, S = p.S, T = ticks, H = p.H });
                    continue;
                }
                byte[] bytes;
                try
                {
                    using var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    bytes = new byte[fs.Length];
                    fs.ReadExactly(bytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result.Busy; }
                fi.Refresh();
                if (!fi.Exists || fi.Length != bytes.Length || fi.LastWriteTimeUtc.Ticks != ticks) return Result.Busy;
                var h = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                added += PutObject(root, h, bytes);
                files.Add(new FileRec { P = rel, S = bytes.Length, T = ticks, H = h });
            }
            if (!SameFiles(ScanData(data), files)) return Result.Busy;   // written meanwhile

            var campaigns = CampaignRoots(files.Select(f => f.P));
            var snap = new Snapshot { Time = DateTime.Now, Reason = reason, Added = added, FileCount = files.Count, DataBytes = files.Sum(f => f.S), Skipped = scan.Skipped };
            var before = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in prev?.Values ?? Enumerable.Empty<FileRec>()) before[f.P] = f.H;
            var now = files.ToDictionary(f => f.P, f => f.H, StringComparer.OrdinalIgnoreCase);
            snap.Changed = files.Select(f => f.P).Concat(before.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => !before.TryGetValue(p, out var a) || !now.TryGetValue(p, out var b) || a != b)
                .Select(p => ItemOf(p, campaigns)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            foreach (var c in campaigns)
            {
                var ff = files.FirstOrDefault(f => f.P.StartsWith(c + "\\FreedomFighters\\", StringComparison.OrdinalIgnoreCase) && f.P.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                if (ff != null && ParsePlay(ReadObjectText(root, ff.H)) is { } secs) snap.Played[c] = secs;
            }
            WriteSnapshot(root, snap, files);
            Prune(root);
            return Result.Taken;
        }
    }

    static long PutObject(string root, string h, byte[] bytes)
    {
        var path = ObjectPath(root, h);
        if (File.Exists(path)) return 0;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            gz.Write(bytes);
        File.Move(tmp, path, true);
        return new FileInfo(path).Length;
    }

    static byte[] ReadObject(string root, string h)
    {
        using var fs = File.OpenRead(ObjectPath(root, h));
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    static string ReadObjectText(string root, string h)
    {
        try { return System.Text.Encoding.UTF8.GetString(ReadObject(root, h)); } catch (IOException) { return ""; }
    }

    static void WriteSnapshot(string root, Snapshot snap, List<FileRec> files)
    {
        var dir = SnapDir(root);
        Directory.CreateDirectory(dir);
        var stamp = new DateTime(snap.Time.Ticks - snap.Time.Ticks % TimeSpan.TicksPerSecond);
        // One backup per second, so the names sort in the order they were taken.
        var newest = Directory.GetFiles(dir, "*.json").Select(Path.GetFileNameWithoutExtension).Where(n => NameRx.IsMatch(n)).Max(StringComparer.Ordinal);
        if (newest != null && DateTime.TryParseExact(newest[..19], "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) && t >= stamp)
            stamp = t.AddSeconds(1);
        var name = $"{stamp:yyyy-MM-dd_HH-mm-ss}_{snap.Reason}";
        var list = Path.Combine(dir, name + ".files.gz");
        using (var fs = new FileStream(list + ".tmp", FileMode.Create, FileAccess.Write))
        using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            JsonSerializer.Serialize(gz, files, JsonOpt);
        File.Move(list + ".tmp", list, true);
        // The summary last: a backup exists once it does.
        File.WriteAllText(Path.Combine(dir, name + ".json.tmp"), JsonSerializer.Serialize(snap, JsonOpt));
        File.Move(Path.Combine(dir, name + ".json.tmp"), Path.Combine(dir, name + ".json"), true);
        snap.Name = name; snap.Root = root;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Reading them

    // A profile's backups, newest first.
    public static List<Snapshot> Snapshots(string root)
    {
        var list = new List<Snapshot>();
        var dir = SnapDir(root);
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.GetFiles(dir, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(f);
            var m = NameRx.Match(name);
            if (!m.Success || !File.Exists(Path.Combine(dir, name + ".files.gz"))) continue;
            try
            {
                var s = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(f), JsonOpt);
                if (s == null) continue;
                s.Name = name; s.Root = root;
                s.Time = DateTime.ParseExact(m.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);   // the name sorts them
                list.Add(s);
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }
        return list.OrderByDescending(s => s.Name, StringComparer.Ordinal).ToList();
    }

    public static List<FileRec> FilesOf(Snapshot s)
    {
        using var fs = File.OpenRead(Path.Combine(SnapDir(s.Root), s.Name + ".files.gz"));
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<List<FileRec>>(gz, JsonOpt) ?? new();
    }

    // The items a backup holds, and how each compares with the profile now: "same", "differs" or "not there now".
    public static List<(Item Item, string State, int? Played)> Items(Snapshot s)
    {
        var files = FilesOf(s);
        var campaigns = CampaignRoots(files.Select(f => f.P));
        var live = ScanData(DataDir(s.Root));
        var liveCampaigns = CampaignRoots(live.Files.Select(f => f.Rel));
        var liveByItem = live.Files.GroupBy(f => ItemOf(f.Rel, liveCampaigns), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => x.Rel, x => x.Info, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var result = new List<(Item, string, int?)>();
        foreach (var g in files.GroupBy(f => ItemOf(f.P, campaigns), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
        {
            string state;
            if (!liveByItem.TryGetValue(g.Key, out var lf)) state = "not there now";
            else state = lf.Count == g.Count() && g.All(f => lf.TryGetValue(f.P, out var fi) && fi.Length == f.S && fi.LastWriteTimeUtc.Ticks == f.T) ? "same" : "differs";
            result.Add((Describe(g.Key), state, s.Played.TryGetValue(g.Key, out var p) ? p : null));
        }
        return result;
    }

    public static int? PlayedNow(string root, string item)
    {
        try
        {
            var dir = Path.Combine(DataDir(root), item, "FreedomFighters");
            var f = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").FirstOrDefault() : null;
            return f == null ? null : ParsePlay(File.ReadAllText(f));
        }
        catch (IOException) { return null; }
    }

    static int? ParsePlay(string json)
    {
        var m = PlayRx.Match(json ?? "");
        return m.Success && int.TryParse(m.Groups[1].Value, out var s) ? s : null;
    }

    public static string PlayText(int? seconds) => seconds is not { } s ? "" : s < 3600 ? $"{s / 60} min" : $"{s / 3600.0:0.0} h";

    public static long StoreBytes(string root)
    {
        var d = new DirectoryInfo(StoreDir(root));
        return d.Exists ? Files(d).Sum(f => f.Length) : 0;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Rotation

    // Keeps the newest KeepRecent backups and the newest of each of the last KeepDays days; "before a restore" ones always.
    // Then drops the stored files no backup lists any more.
    public static void Prune(string root)
    {
        lock (Gate)
        {
            var all = Snapshots(root);
            var keep = new HashSet<string>(all.Take(KeepRecent).Select(s => s.Name));
            foreach (var day in all.Where(s => s.Time >= DateTime.Today.AddDays(-KeepDays)).GroupBy(s => s.Time.Date)) keep.Add(day.First().Name);
            var drop = all.Where(s => !keep.Contains(s.Name) && s.Reason != "before-restore").ToList();
            if (drop.Count == 0) return;
            foreach (var s in drop)
                foreach (var ext in new[] { ".json", ".files.gz" })
                    try { File.Delete(Path.Combine(SnapDir(root), s.Name + ext)); } catch (IOException) { }
            CollectGarbage(root);
        }
    }

    public static void CollectGarbage(string root)
    {
        lock (Gate)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in Snapshots(root)) foreach (var f in FilesOf(s)) used.Add(f.H);
            var objects = new DirectoryInfo(Path.Combine(StoreDir(root), "objects"));
            if (!objects.Exists) return;
            foreach (var f in Files(objects))
            {
                var h = f.Name.EndsWith(".gz") ? f.Name[..^3] : "";
                if (h.Length == 0 || !used.Contains(h)) try { f.Delete(); } catch (IOException) { }
            }
            foreach (var d in objects.GetDirectories()) try { if (!d.EnumerateFileSystemInfos().Any()) d.Delete(); } catch (IOException) { }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Putting one back

    // Puts the chosen items of a backup back into the profile: each item's files now are removed (but never one over 64 MB,
    // which no backup holds) and the backup's written in their place, with their old times. The profile is backed up first
    // ("before a restore", never removed), so a restore can be undone. Only while nothing uses the profile.
    public static void Restore(Snapshot s, IEnumerable<string> items)
    {
        lock (Gate)
        {
            var roots = items.ToList();
            if (roots.Count == 0) return;
            var files = FilesOf(s);
            var campaigns = CampaignRoots(files.Select(f => f.P));
            var chosen = files.Where(f => roots.Contains(ItemOf(f.P, campaigns), StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var f in chosen)
                if (!File.Exists(ObjectPath(s.Root, f.H))) throw new FileNotFoundException($"The backup is missing the stored copy of {f.P}, so nothing was restored.");
            if (Take(s.Root, "before-restore", 0, true) == Result.Busy)
                throw new IOException("A file in the profile is in use or changing (is the game or a server still running on it?), so nothing was restored.");
            var data = DataDir(s.Root);
            foreach (var item in roots)
            {
                var path = Path.Combine(data, item);
                if (File.Exists(path)) File.Delete(path);
                else if (Directory.Exists(path))
                {
                    foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
                        if (f.Length <= MaxFileBytes) f.Delete();
                    foreach (var d in Directory.GetDirectories(path, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
                        if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
                }
            }
            foreach (var f in chosen)
            {
                var target = Path.Combine(data, f.P);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.WriteAllBytes(target, ReadObject(s.Root, f.H));
                File.SetLastWriteTimeUtc(target, new DateTime(f.T, DateTimeKind.Utc));
            }
        }
    }

    // A backup as one zip (everything it holds, as it was).
    public static void ExportZip(Snapshot s, string zipPath)
    {
        lock (Gate)
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            foreach (var f in FilesOf(s))
            {
                var e = zip.CreateEntry(f.P.Replace('\\', '/'), CompressionLevel.Optimal);
                e.LastWriteTime = new DateTimeOffset(new DateTime(f.T, DateTimeKind.Utc));
                using var o = e.Open();
                o.Write(ReadObject(s.Root, f.H));
            }
        }
    }
}
