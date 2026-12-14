using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Lampo
{
    public enum Category { All, Audio, Video, Images, Documents, Folders, OtherFiles }

    public static class Categories
    {
        public static readonly string[] Audio = { "mp3", "wav", "flac", "aac", "m4a", "ogg", "oga", "wma", "aif", "aiff", "alac", "opus", "ape", "wv", "mid", "midi", "mka", "ac3", "dsf", "dff", "amr", "m4b" };
        public static readonly string[] Video = { "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "ts", "m2ts", "mts", "vob", "3gp", "ogv", "divx", "rm", "rmvb" };
        public static readonly string[] Images = { "jpg", "jpeg", "png", "gif", "bmp", "webp", "tif", "tiff", "heic", "heif", "svg", "ico", "raw", "cr2", "cr3", "nef", "arw", "dng", "psd" };
        public static readonly string[] Documents = { "pdf", "doc", "docx", "xls", "xlsx", "xlsm", "ppt", "pptx", "txt", "rtf", "odt", "ods", "odp", "csv", "md", "epub", "pages", "numbers", "key" };
    }

    /// <summary>Ricerca interpretata dal testo digitato.</summary>
    public sealed class Query
    {
        public readonly List<byte[]> Words = new List<byte[]>();
        public readonly List<byte[]> Excluded = new List<byte[]>();
        public readonly List<string> Extensions = new List<string>();

        public bool IsEmpty => Words.Count == 0 && Extensions.Count == 0;

        /// <summary>
        /// Regole: parole in qualsiasi ordine, anche parziali; "-parola" esclude;
        /// ".mp3", "*.mp3" o "ext:mp3;flac" limita all'estensione.
        /// </summary>
        public static Query Parse(string text)
        {
            var q = new Query();
            if (string.IsNullOrWhiteSpace(text)) return q;
            foreach (var raw in text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string w = raw;
                if (w.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var e in w.Substring(4).Split(new[] { ';', ',', '|' }, StringSplitOptions.RemoveEmptyEntries))
                        AddExt(q, e);
                    continue;
                }
                if (w.StartsWith("*.")) { AddExt(q, w.Substring(2)); continue; }
                if (w.Length > 1 && w[0] == '.' && w.IndexOf('.', 1) < 0 && IsExtLike(w.Substring(1))) { AddExt(q, w.Substring(1)); continue; }
                if (w.Length > 1 && w[0] == '-')
                {
                    var f = Fold.String(w.Substring(1));
                    if (f.Length > 0) q.Excluded.Add(f);
                    continue;
                }
                q.Words.AddRange(Fold.Split(Fold.String(w)));
            }
            return q;
        }

        static bool IsExtLike(string s)
        {
            if (s.Length == 0 || s.Length > 8) return false;
            foreach (char c in s) if (!char.IsLetterOrDigit(c)) return false;
            return true;
        }

        static void AddExt(Query q, string e)
        {
            e = e.Trim().TrimStart('*', '.').ToLowerInvariant();
            if (e.Length > 0 && !q.Extensions.Contains(e)) q.Extensions.Add(e);
        }
    }

    /// <summary>Elemento aggiunto dopo l'ultima indicizzazione completa (file nuovi).</summary>
    public sealed class OverlayEntry
    {
        public string Path, Name, DriveLetter;
        public byte[] Fold;
        public bool IsDir;
        public volatile bool Dead;
        public long Seq;
    }

    public sealed class Overlay
    {
        readonly object lk = new object();
        List<OverlayEntry> list = new List<OverlayEntry>();
        Dictionary<string, OverlayEntry> alive = new Dictionary<string, OverlayEntry>(StringComparer.OrdinalIgnoreCase);

        public int Count { get { lock (lk) return alive.Count; } }

        public void Add(string path, bool isDir, long seq)
        {
            lock (lk)
            {
                if (alive.ContainsKey(path)) return;
                string name = System.IO.Path.GetFileName(path);
                var e = new OverlayEntry
                {
                    Path = path, Name = name, IsDir = isDir, Seq = seq,
                    Fold = Lampo.Fold.String(name),
                    DriveLetter = path.Length >= 2 ? path.Substring(0, 2).ToUpperInvariant() : ""
                };
                list.Add(e);
                alive[path] = e;
            }
        }

        /// <summary>Segna come eliminato il percorso e tutto ciò che contiene.</summary>
        public void Remove(string path)
        {
            lock (lk)
            {
                if (alive.Count == 0) return;
                string prefix = path.TrimEnd('\\') + "\\";
                List<string> gone = null;
                foreach (var kv in alive)
                {
                    if (kv.Key.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                        kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        kv.Value.Dead = true;
                        (gone ?? (gone = new List<string>())).Add(kv.Key);
                    }
                }
                if (gone != null) foreach (var g in gone) alive.Remove(g);
            }
        }

        public OverlayEntry[] Snapshot()
        {
            lock (lk) return list.Where(e => !e.Dead).ToArray();
        }

        /// <summary>Dopo una nuova indicizzazione: tiene solo i nuovi elementi non già presenti nell'indice.</summary>
        public void ResetAfterRebuild(long scanStartSeq, FileIndex ix)
        {
            lock (lk)
            {
                var keep = list.Where(e => !e.Dead && e.Seq >= scanStartSeq).ToList();
                var found = ix.FindPaths(keep.Select(e => e.Path).ToList());
                keep = keep.Where(e => !found.ContainsKey(e.Path)).ToList();
                list = keep;
                alive = new Dictionary<string, OverlayEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in keep) alive[e.Path] = e;
            }
        }
    }

    /// <summary>Risultato: indice nell'indice principale (>=0) oppure elemento overlay (codificato negativo).</summary>
    public sealed class ResultSet
    {
        public FileIndex Index;
        public OverlayEntry[] Extra;
        public int[] Ids;
        public int Count => Ids.Length;

        public static readonly ResultSet Empty = new ResultSet { Index = FileIndex.Empty, Extra = new OverlayEntry[0], Ids = new int[0] };

        public string Name(int row)
        {
            int id = Ids[row];
            return id >= 0 ? Index.GetName(id) : Extra[-id - 1].Name;
        }

        public string FullPath(int row)
        {
            int id = Ids[row];
            return id >= 0 ? Index.GetPath(id) : Extra[-id - 1].Path;
        }

        public string Folder(int row)
        {
            int id = Ids[row];
            if (id >= 0) return Index.GetFolder(id);
            return Path.GetDirectoryName(Extra[-id - 1].Path) ?? "";
        }

        public bool IsDir(int row)
        {
            int id = Ids[row];
            return id >= 0 ? Index.IsDir(id) : Extra[-id - 1].IsDir;
        }
    }

    public static class Searcher
    {
        /// <param name="drives">Lettere delle unità in cui cercare (null = tutte).</param>
        /// <param name="stale">Ritorna true se la ricerca è stata superata da una nuova.</param>
        public static ResultSet Run(FileIndex ix, Overlay overlay, Query q, Category cat, bool inFolders,
                                    ICollection<string> drives, Func<bool> stale, int maxSort = 150000)
        {
            if (q.IsEmpty && cat == Category.All) return ResultSet.Empty;

            string[] catExt = cat == Category.Audio ? Categories.Audio
                            : cat == Category.Video ? Categories.Video
                            : cat == Category.Images ? Categories.Images
                            : cat == Category.Documents ? Categories.Documents : null;
            var known = new HashSet<string>(Categories.Audio.Concat(Categories.Video).Concat(Categories.Images).Concat(Categories.Documents));

            bool[] driveOk = null;
            if (drives != null)
            {
                driveOk = new bool[256];
                for (int d = 0; d < ix.DriveLetters.Length; d++)
                    driveOk[d] = drives.Contains(ix.DriveLetters[d], StringComparer.OrdinalIgnoreCase);
            }

            var words = q.Words.ToArray();
            var excluded = q.Excluded.ToArray();
            var exts = q.Extensions.ToArray();

            int n = ix.Count;
            const int CHUNK = 1 << 16;
            int chunks = (n + CHUNK - 1) / CHUNK;
            var parts = new List<int>[chunks];
            bool cancelled = false;

            Parallel.For(0, chunks, (c, state) =>
            {
                if (stale()) { cancelled = true; state.Stop(); return; }
                var res = new List<int>();
                int from = c * CHUNK, to = Math.Min(n, from + CHUNK);
                var fold = ix.FoldBytes; var fs = ix.FoldStart; var flags = ix.Flags; var drv = ix.Drive; var par = ix.Parent;
                for (int i = from; i < to; i++)
                {
                    if (par[i] < 0) continue; // radice dell'unità
                    if (driveOk != null && !driveOk[drv[i]]) continue;
                    bool dir = (flags[i] & FileIndex.DIR) != 0;
                    if (cat != Category.All && !CategoryOkIndex(ix, i, cat, dir, catExt, known)) continue;
                    if (exts.Length > 0)
                    {
                        if (dir) continue;
                        bool any = false;
                        foreach (var e in exts) if (ix.NameEndsWithExt(i, e)) { any = true; break; }
                        if (!any) continue;
                    }
                    int s = fs[i], len = fs[i + 1] - s;
                    bool ok = true;
                    foreach (var w in words)
                    {
                        if (Fold.Contains(fold, s, len, w)) continue;
                        if (inFolders && ix.AncestorsContain(i, w)) continue;
                        ok = false; break;
                    }
                    if (!ok) continue;
                    foreach (var x in excluded)
                        if (Fold.Contains(fold, s, len, x)) { ok = false; break; }
                    if (!ok) continue;
                    if (flags[i] != 0 && (flags[i] & FileIndex.DELETED) != 0) continue;
                    if (ix.IsGone(i)) continue;
                    res.Add(i);
                }
                parts[c] = res;
            });
            if (cancelled || stale()) return null;

            int total = 0;
            foreach (var p in parts) total += p.Count;

            // elementi nuovi (overlay)
            var extra = overlay.Snapshot();
            var extraHits = new List<int>();
            for (int k = 0; k < extra.Length; k++)
            {
                var e = extra[k];
                if (drives != null && !drives.Contains(e.DriveLetter, StringComparer.OrdinalIgnoreCase)) continue;
                string lowerName = e.Name.ToLowerInvariant();
                Func<string, bool> endsWith = ext => lowerName.Length > ext.Length + 1 && lowerName.EndsWith("." + ext, StringComparison.Ordinal);
                if (!CategoryOk(cat, e.IsDir, catExt, known, endsWith, () => ExtOfName(lowerName))) continue;
                if (exts.Length > 0 && (e.IsDir || !exts.Any(endsWith))) continue;
                byte[] pathFold = null;
                bool ok = true;
                foreach (var w in words)
                {
                    if (Fold.Contains(e.Fold, 0, e.Fold.Length, w)) continue;
                    if (inFolders)
                    {
                        if (pathFold == null) pathFold = Fold.String(e.Path);
                        if (Fold.Contains(pathFold, 0, pathFold.Length, w)) continue;
                    }
                    ok = false; break;
                }
                if (!ok) continue;
                foreach (var x in excluded) if (Fold.Contains(e.Fold, 0, e.Fold.Length, x)) { ok = false; break; }
                if (ok) extraHits.Add(-(k + 1));
            }

            var ids = new int[total + extraHits.Count];
            int pos = 0;
            foreach (var p in parts) { p.CopyTo(ids, pos); pos += p.Count; }
            extraHits.CopyTo(ids, pos);

            var rs = new ResultSet { Index = ix, Extra = extra, Ids = ids };
            if (ids.Length <= maxSort) SortByName(rs, true);
            return rs;
        }

        static bool CategoryOk(Category cat, bool dir, string[] catExt, HashSet<string> known,
                               Func<string, bool> endsWith, Func<string> ext)
        {
            switch (cat)
            {
                case Category.All: return true;
                case Category.Folders: return dir;
                case Category.OtherFiles:
                    if (dir) return false;
                    string e = ext();
                    return e == null || !known.Contains(e);
                default:
                    if (dir) return false;
                    foreach (var x in catExt) if (endsWith(x)) return true;
                    return false;
            }
        }

        static bool CategoryOkIndex(FileIndex ix, int i, Category cat, bool dir, string[] catExt, HashSet<string> known)
        {
            switch (cat)
            {
                case Category.All: return true;
                case Category.Folders: return dir;
                case Category.OtherFiles:
                    if (dir) return false;
                    string e = ExtOf(ix, i);
                    return e == null || !known.Contains(e);
                default:
                    if (dir) return false;
                    foreach (var x in catExt) if (ix.NameEndsWithExt(i, x)) return true;
                    return false;
            }
        }

        static string ExtOf(FileIndex ix, int i)
        {
            int s = ix.NameStart[i], e = ix.NameStart[i + 1];
            for (int k = e - 1; k > s && k >= e - 9; k--)
                if (ix.NameChars[k] == '.') return new string(ix.NameChars, k + 1, e - k - 1).ToLowerInvariant();
            return null;
        }

        static string ExtOfName(string lowerName)
        {
            int d = lowerName.LastIndexOf('.');
            return d > 0 ? lowerName.Substring(d + 1) : null;
        }

        public static void SortByName(ResultSet rs, bool asc)
        {
            var keys = new string[rs.Ids.Length];
            for (int r = 0; r < keys.Length; r++) keys[r] = rs.Name(r);
            var cmp = StringComparer.CurrentCultureIgnoreCase;
            Array.Sort(keys, rs.Ids, asc ? (IComparer<string>)cmp : new Rev(cmp));
        }

        public static void SortByFolder(ResultSet rs, bool asc)
        {
            var keys = new string[rs.Ids.Length];
            for (int r = 0; r < keys.Length; r++) keys[r] = rs.FullPath(r);
            var cmp = StringComparer.CurrentCultureIgnoreCase;
            Array.Sort(keys, rs.Ids, asc ? (IComparer<string>)cmp : new Rev(cmp));
        }

        sealed class Rev : IComparer<string>
        {
            readonly IComparer<string> c;
            public Rev(IComparer<string> c) { this.c = c; }
            public int Compare(string a, string b) => c.Compare(b, a);
        }
    }
}
