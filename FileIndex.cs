using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Lampo
{
    /// <summary>Indice compatto dei nomi: tutto in array, nessun oggetto per file.</summary>
    public sealed class FileIndex
    {
        public const byte DIR = 1, DELETED = 2;

        public int Count;
        public char[] NameChars = new char[0];
        public int[] NameStart = new int[1];
        public byte[] FoldBytes = new byte[0];
        public int[] FoldStart = new int[1];
        public int[] Parent = new int[0];
        public byte[] Flags = new byte[0];
        public byte[] Drive = new byte[0];
        /// <summary>Lettere delle unità ("C:", "D:") indicizzate, per id.</summary>
        public string[] DriveLetters = new string[0];

        public static readonly FileIndex Empty = new FileIndex();

        public bool IsDir(int i) => (Flags[i] & DIR) != 0;

        public string GetName(int i) => new string(NameChars, NameStart[i], NameStart[i + 1] - NameStart[i]);

        public string GetPath(int i)
        {
            if (i < 0) return "";
            var chain = new List<int>(16);
            for (int p = i; p >= 0 && chain.Count < 4096; p = Parent[p]) chain.Add(p);
            var sb = new StringBuilder(128);
            for (int k = chain.Count - 1; k >= 0; k--)
            {
                int e = chain[k];
                if (sb.Length > 0 && sb[sb.Length - 1] != '\\') sb.Append('\\');
                sb.Append(NameChars, NameStart[e], NameStart[e + 1] - NameStart[e]);
            }
            if (chain.Count == 1) sb.Append('\\');
            return sb.ToString();
        }

        public string GetFolder(int i)
        {
            int p = Parent[i];
            return p >= 0 ? GetPath(p) : "";
        }

        /// <summary>Vero se l'elemento o una sua cartella superiore è stata cancellata.</summary>
        public bool IsGone(int i)
        {
            int guard = 0;
            for (int p = i; p >= 0 && guard++ < 4096; p = Parent[p])
                if ((Flags[p] & DELETED) != 0) return true;
            return false;
        }

        public bool AncestorsContain(int i, byte[] token)
        {
            int guard = 0;
            for (int p = Parent[i]; p >= 0 && guard++ < 4096; p = Parent[p])
            {
                int fs = FoldStart[p];
                if (Fold.Contains(FoldBytes, fs, FoldStart[p + 1] - fs, token)) return true;
            }
            return false;
        }

        public bool NameEndsWithExt(int i, string ext)
        {
            int s = NameStart[i], e = NameStart[i + 1];
            int n = ext.Length;
            if (e - s < n + 2) return false; // almeno un carattere + "." + estensione
            if (NameChars[e - n - 1] != '.') return false;
            for (int k = 0; k < n; k++)
            {
                char c = NameChars[e - n + k];
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                if (c != ext[k]) return false;
            }
            return true;
        }

        /// <summary>Hash del nome senza distinzione maiuscole/minuscole (per ritrovare un percorso).</summary>
        public int NameHash(int i)
        {
            int h = 17;
            for (int k = NameStart[i]; k < NameStart[i + 1]; k++) h = h * 31 + char.ToLowerInvariant(NameChars[k]);
            return h;
        }

        public static int NameHash(string s)
        {
            int h = 17;
            foreach (char c in s) h = h * 31 + char.ToLowerInvariant(c);
            return h;
        }

        /// <summary>Trova gli indici corrispondenti a un gruppo di percorsi completi (una sola passata).</summary>
        public Dictionary<string, int> FindPaths(ICollection<string> paths)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (paths.Count == 0 || Count == 0) return result;
            var wanted = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            var hashes = new HashSet<int>();
            foreach (var p in wanted)
            {
                string leaf = Path.GetFileName(p.TrimEnd('\\'));
                if (leaf.Length == 0) continue;
                hashes.Add(NameHash(leaf));
            }
            for (int i = 0; i < Count; i++)
            {
                if (!hashes.Contains(NameHash(i))) continue;
                string full = GetPath(i);
                if (wanted.Contains(full)) result[full] = i;
            }
            return result;
        }

        public void BuildFold()
        {
            var fold = new byte[NameChars.Length];
            var fs = new int[Count + 1];
            int pos = 0;
            for (int i = 0; i < Count; i++)
            {
                fs[i] = pos;
                pos += Fold.Into(NameChars, NameStart[i], NameStart[i + 1] - NameStart[i], fold, pos);
            }
            fs[Count] = pos;
            if (pos < fold.Length) Array.Resize(ref fold, pos);
            FoldBytes = fold;
            FoldStart = fs;
        }

        // ---------- salvataggio su disco (cache) ----------
        const int MAGIC = 0x4F504D4C; // "LMPO"
        const int VERSION = 2;

        public void Save(string file)
        {
            string tmp = file + ".tmp";
            using (var fsm = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var w = new BinaryWriter(fsm))
            {
                w.Write(MAGIC); w.Write(VERSION); w.Write(Count);
                w.Write(DriveLetters.Length);
                foreach (var d in DriveLetters) w.Write(d);
                int nameLen = NameStart[Count];
                w.Write(nameLen);
                WriteArray(w, NameChars, nameLen * 2);
                WriteArray(w, NameStart, (Count + 1) * 4);
                WriteArray(w, Parent, Count * 4);
                WriteArray(w, Flags, Count);
                WriteArray(w, Drive, Count);
            }
            if (File.Exists(file)) File.Delete(file);
            File.Move(tmp, file);
        }

        public static FileIndex Load(string file)
        {
            using (var fsm = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var r = new BinaryReader(fsm))
            {
                if (r.ReadInt32() != MAGIC || r.ReadInt32() != VERSION) return null;
                var ix = new FileIndex();
                ix.Count = r.ReadInt32();
                int nd = r.ReadInt32();
                ix.DriveLetters = new string[nd];
                for (int i = 0; i < nd; i++) ix.DriveLetters[i] = r.ReadString();
                int nameLen = r.ReadInt32();
                ix.NameChars = new char[nameLen];
                ReadArray(r, ix.NameChars, nameLen * 2);
                ix.NameStart = new int[ix.Count + 1];
                ReadArray(r, ix.NameStart, (ix.Count + 1) * 4);
                ix.Parent = new int[ix.Count];
                ReadArray(r, ix.Parent, ix.Count * 4);
                ix.Flags = new byte[ix.Count];
                ReadArray(r, ix.Flags, ix.Count);
                ix.Drive = new byte[ix.Count];
                ReadArray(r, ix.Drive, ix.Count);
                for (int i = 0; i < ix.Count; i++) ix.Flags[i] &= DIR;
                ix.BuildFold();
                return ix;
            }
        }

        static void WriteArray(BinaryWriter w, Array a, int bytes)
        {
            var buf = new byte[1 << 20];
            int off = 0;
            while (off < bytes)
            {
                int n = Math.Min(buf.Length, bytes - off);
                Buffer.BlockCopy(a, off, buf, 0, n);
                w.Write(buf, 0, n);
                off += n;
            }
        }

        static void ReadArray(BinaryReader r, Array a, int bytes)
        {
            var buf = new byte[1 << 20];
            int off = 0;
            while (off < bytes)
            {
                int n = r.Read(buf, 0, Math.Min(buf.Length, bytes - off));
                if (n <= 0) throw new EndOfStreamException();
                Buffer.BlockCopy(buf, 0, a, off, n);
                off += n;
            }
        }
    }

    /// <summary>Costruisce un FileIndex aggiungendo un elemento alla volta.</summary>
    public sealed class IndexBuilder
    {
        char[] names = new char[1 << 20];
        int nameLen;
        int[] nameStart = new int[1 << 16];
        int[] parent = new int[1 << 16];
        byte[] flags = new byte[1 << 16];
        byte[] drive = new byte[1 << 16];
        readonly List<string> driveLetters = new List<string>();
        public int Count { get; private set; }

        public int AddDrive(string letter)
        {
            byte id = (byte)driveLetters.Count;
            driveLetters.Add(letter);
            return AddRaw(letter, -1, true, id);
        }

        public int Add(string name, int parentIdx, bool dir) => AddRaw(name, parentIdx, dir, drive[parentIdx]);

        int AddRaw(string name, int parentIdx, bool dir, byte driveId)
        {
            if (Count + 1 >= nameStart.Length)
            {
                int n = nameStart.Length * 2;
                Array.Resize(ref nameStart, n); Array.Resize(ref parent, n);
                Array.Resize(ref flags, n); Array.Resize(ref drive, n);
            }
            if (nameLen + name.Length > names.Length)
                Array.Resize(ref names, Math.Max(names.Length * 2, nameLen + name.Length));
            name.CopyTo(0, names, nameLen, name.Length);
            nameStart[Count] = nameLen;
            nameLen += name.Length;
            parent[Count] = parentIdx;
            flags[Count] = dir ? FileIndex.DIR : (byte)0;
            drive[Count] = driveId;
            return Count++;
        }

        public FileIndex Build()
        {
            var ix = new FileIndex { Count = Count };
            nameStart[Count] = nameLen;
            ix.NameChars = new char[nameLen]; Array.Copy(names, ix.NameChars, nameLen);
            ix.NameStart = new int[Count + 1]; Array.Copy(nameStart, ix.NameStart, Count + 1);
            ix.Parent = new int[Count]; Array.Copy(parent, ix.Parent, Count);
            ix.Flags = new byte[Count]; Array.Copy(flags, ix.Flags, Count);
            ix.Drive = new byte[Count]; Array.Copy(drive, ix.Drive, Count);
            ix.DriveLetters = driveLetters.ToArray();
            names = null; nameStart = null; parent = null; flags = null; drive = null;
            ix.BuildFold();
            return ix;
        }
    }
}
