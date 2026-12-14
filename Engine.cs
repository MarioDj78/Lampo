using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace Lampo
{
    /// <summary>Tiene l'indice aggiornato: indicizzazione, cache su disco, osservazione delle modifiche.</summary>
    public sealed class Engine : IDisposable
    {
        public volatile FileIndex Index = FileIndex.Empty;
        public readonly Overlay Overlay = new Overlay();
        public readonly bool IsAdmin;
        public volatile List<DriveEntry> Drives = new List<DriveEntry>();

        /// <summary>Messaggio di stato (chiamato da thread secondari).</summary>
        public event Action<string> Status;
        /// <summary>L'indice è cambiato: rifare la ricerca.</summary>
        public event Action Changed;
        /// <summary>L'elenco delle unità è cambiato.</summary>
        public event Action DrivesChanged;

        readonly string cacheFile;
        long seq;
        int rebuildRunning;
        volatile bool rebuildAgain;
        volatile bool rebuilding = true;
        long scanStartSeq;

        readonly object delLock = new object();
        List<string> pendingDeletes = new List<string>();
        readonly List<KeyValuePair<long, string>> deleteLog = new List<KeyValuePair<long, string>>();

        readonly Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        Timer timer;
        int tick;
        volatile bool changedFlag;
        public string LastScanMode = "";

        public Engine()
        {
            IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lampo");
            Directory.CreateDirectory(dir);
            cacheFile = Path.Combine(dir, "indice.bin");
        }

        public void Start()
        {
            Task.Run(() =>
            {
                RefreshDrives();
                try
                {
                    if (File.Exists(cacheFile))
                    {
                        Status?.Invoke("Caricamento indice salvato…");
                        var ix = FileIndex.Load(cacheFile);
                        if (ix != null) { Index = ix; Changed?.Invoke(); }
                    }
                }
                catch { }
                RequestRebuild();
            });
            timer = new Timer(_ => OnTimer(), null, 1500, 1500);
        }

        public void RequestRebuild()
        {
            if (Interlocked.Exchange(ref rebuildRunning, 1) == 1) { rebuildAgain = true; return; }
            Task.Run(() =>
            {
                try
                {
                    do { rebuildAgain = false; Rebuild(); } while (rebuildAgain);
                }
                catch (Exception ex) { Status?.Invoke("Errore durante l'indicizzazione: " + ex.Message); }
                finally { Interlocked.Exchange(ref rebuildRunning, 0); }
            });
        }

        void Rebuild()
        {
            long start = Interlocked.Read(ref seq);
            lock (delLock) { rebuilding = true; scanStartSeq = start; }
            var sw = Stopwatch.StartNew();
            var drives = RefreshDrives();
            var b = new IndexBuilder();
            bool usedMft = false, usedWalk = false;
            foreach (var d in drives)
            {
                int root = b.AddDrive(d.Letter);
                int baseCount = b.Count;
                var last = Stopwatch.StartNew();
                Action<int> progress = c =>
                {
                    if (last.ElapsedMilliseconds < 300) return;
                    last.Restart();
                    Status?.Invoke($"Indicizzazione {d.Letter}… {c:N0} elementi");
                };
                Status?.Invoke($"Indicizzazione {d.Letter}…");
                bool ok = false;
                if (IsAdmin && string.Equals(d.Format, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    try { ok = Scanner.TryScanMft(d.Letter, b, root, progress); } catch { ok = false; }
                    if (ok) usedMft = true;
                }
                if (!ok)
                {
                    try { Scanner.Walk(d.Letter + "\\", b, root, progress); usedWalk = true; } catch { }
                }
            }
            var ix = b.Build();
            lock (delLock)
            {
                Index = ix;
                Overlay.ResetAfterRebuild(start, ix);
                var again = deleteLog.Where(kv => kv.Key >= start).Select(kv => kv.Value).ToList();
                deleteLog.Clear();
                rebuilding = false;
                pendingDeletes.AddRange(again);
            }
            ProcessDeletes();
            LastScanMode = usedMft && !usedWalk ? "lettura MFT veloce" : usedMft ? "MFT + scansione cartelle" : "scansione cartelle";
            Status?.Invoke($"Pronto: {ix.Count:N0} elementi indicizzati in {sw.Elapsed.TotalSeconds:0.0} s ({LastScanMode})");
            Changed?.Invoke();
            try { ix.Save(cacheFile); } catch { }
        }

        List<DriveEntry> RefreshDrives()
        {
            var list = Scanner.GetDrives();
            bool diff = list.Count != Drives.Count || list.Where((d, i) => d.Letter != Drives[i].Letter).Any();
            Drives = list;
            SyncWatchers(list);
            if (diff) DrivesChanged?.Invoke();
            return list;
        }

        void SyncWatchers(List<DriveEntry> list)
        {
            lock (watchers)
            {
                foreach (var key in watchers.Keys.ToList())
                {
                    if (list.Any(d => d.Letter == key)) continue;
                    try { watchers[key].Dispose(); } catch { }
                    watchers.Remove(key);
                }
                foreach (var d in list)
                {
                    if (watchers.ContainsKey(d.Letter)) continue;
                    try
                    {
                        var w = new FileSystemWatcher(d.Letter + "\\")
                        {
                            IncludeSubdirectories = true,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                            InternalBufferSize = 64 * 1024
                        };
                        w.Created += (s, e) => OnCreated(e.FullPath);
                        w.Deleted += (s, e) => OnDeleted(e.FullPath);
                        w.Renamed += (s, e) => { OnDeleted(e.OldFullPath); OnCreated(e.FullPath); };
                        w.Error += (s, e) => RequestRebuild();
                        w.EnableRaisingEvents = true;
                        watchers[d.Letter] = w;
                    }
                    catch { }
                }
            }
        }

        void OnCreated(string path)
        {
            long s = Interlocked.Increment(ref seq);
            bool dir;
            try { dir = Directory.Exists(path); } catch { dir = false; }
            Overlay.Add(path, dir, s);
            if (dir)
            {
                // cartella nuova o spostata: aggiunge subito anche il contenuto
                Task.Run(() =>
                {
                    try
                    {
                        int n = 0;
                        foreach (var p in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
                        {
                            bool isDir = Directory.Exists(p);
                            Overlay.Add(p, isDir, Interlocked.Increment(ref seq));
                            if (++n > 200000) break;
                        }
                    }
                    catch { }
                    changedFlag = true;
                });
            }
            changedFlag = true;
        }

        void OnDeleted(string path)
        {
            long s = Interlocked.Increment(ref seq);
            Overlay.Remove(path);
            lock (delLock)
            {
                pendingDeletes.Add(path);
                if (rebuilding) deleteLog.Add(new KeyValuePair<long, string>(s, path));
            }
            changedFlag = true;
        }

        void ProcessDeletes()
        {
            List<string> batch;
            lock (delLock)
            {
                if (pendingDeletes.Count == 0) return;
                batch = pendingDeletes;
                pendingDeletes = new List<string>();
            }
            var ix = Index;
            var found = ix.FindPaths(batch);
            foreach (var i in found.Values) ix.Flags[i] |= FileIndex.DELETED;
        }

        int timerBusy;
        void OnTimer()
        {
            if (Interlocked.Exchange(ref timerBusy, 1) == 1) return;
            try
            {
                ProcessDeletes();
                if (changedFlag) { changedFlag = false; Changed?.Invoke(); }
                if (Overlay.Count > 30000 && rebuildRunning == 0) RequestRebuild();
                if (++tick % 20 == 0 && rebuildRunning == 0)
                {
                    // ogni 30 secondi: controlla se è stato collegato/scollegato un disco
                    var now = Scanner.GetDrives().Select(d => d.Letter).ToList();
                    var known = Drives.Select(d => d.Letter).ToList();
                    if (!now.SequenceEqual(known)) RequestRebuild();
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref timerBusy, 0); }
        }

        public void Dispose()
        {
            timer?.Dispose();
            lock (watchers) foreach (var w in watchers.Values) try { w.Dispose(); } catch { }
        }
    }
}
