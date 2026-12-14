using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lampo
{
    public sealed class DriveEntry
    {
        public string Letter;   // "C:"
        public string Label;    // nome del volume
        public string Format;   // NTFS, exFAT...
        public bool IsExternal;
        public long Size;

        public override string ToString()
        {
            string kind = IsExternal ? "esterno" : "interno";
            string lbl = string.IsNullOrEmpty(Label) ? "" : " " + Label;
            return $"{Letter}{lbl} ({kind})";
        }
    }

    public static class Scanner
    {
        // ---------------- unità ----------------
        public static List<DriveEntry> GetDrives()
        {
            var list = new List<DriveEntry>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
                    if (!d.IsReady) continue;
                    string letter = d.Name.Substring(0, 2).ToUpperInvariant();
                    list.Add(new DriveEntry
                    {
                        Letter = letter,
                        Label = SafeLabel(d),
                        Format = d.DriveFormat,
                        Size = d.TotalSize,
                        IsExternal = d.DriveType == DriveType.Removable || IsUsbDrive(letter)
                    });
                }
                catch { }
            }
            return list;
        }

        static string SafeLabel(DriveInfo d) { try { return d.VolumeLabel; } catch { return ""; } }

        [StructLayout(LayoutKind.Sequential)]
        struct STORAGE_PROPERTY_QUERY { public int PropertyId; public int QueryType; public byte Extra; }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref STORAGE_PROPERTY_QUERY inBuf, int inSize,
                                           IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref MFT_ENUM_DATA_V0 inBuf, int inSize,
                                           IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

        /// <summary>Riconosce i dischi esterni USB/FireWire/SD, che Windows spesso indica come "fissi".</summary>
        static bool IsUsbDrive(string letter)
        {
            try
            {
                using (var h = CreateFileW(@"\\.\" + letter, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;
                    var q = new STORAGE_PROPERTY_QUERY();
                    IntPtr buf = Marshal.AllocHGlobal(1024);
                    try
                    {
                        if (!DeviceIoControl(h, 0x2D1400, ref q, Marshal.SizeOf(typeof(STORAGE_PROPERTY_QUERY)), buf, 1024, out int got, IntPtr.Zero) || got < 32)
                            return false;
                        int bus = Marshal.ReadInt32(buf, 28);
                        bool removable = Marshal.ReadByte(buf, 10) != 0;
                        return removable || bus == 7 /*USB*/ || bus == 4 /*1394*/ || bus == 0xC /*SD*/ || bus == 0xD /*MMC*/;
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            catch { return false; }
        }

        // ---------------- lettura rapida della MFT (NTFS, serve amministratore) ----------------
        [StructLayout(LayoutKind.Sequential)]
        struct MFT_ENUM_DATA_V0 { public long StartFileReferenceNumber; public long LowUsn; public long HighUsn; }

        const uint FSCTL_ENUM_USN_DATA = 0x000900B3;
        const long FRN_MASK = 0x0000FFFFFFFFFFFF;
        const long ROOT_FRN = 5;

        public static bool TryScanMft(string letter, IndexBuilder b, int rootIdx, Action<int> progress)
        {
            SafeFileHandle h;
            try { h = CreateFileW(@"\\.\" + letter, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }
            catch { return false; }
            using (h)
            {
                if (h.IsInvalid) return false;
                var frns = new List<long>(1 << 16);
                var pfrns = new List<long>(1 << 16);
                var names = new List<string>(1 << 16);
                var dirs = new List<bool>(1 << 16);
                const int BUF = 1 << 20;
                IntPtr buf = Marshal.AllocHGlobal(BUF);
                try
                {
                    var med = new MFT_ENUM_DATA_V0 { StartFileReferenceNumber = 0, LowUsn = 0, HighUsn = long.MaxValue };
                    int inSize = Marshal.SizeOf(typeof(MFT_ENUM_DATA_V0));
                    while (true)
                    {
                        if (!DeviceIoControl(h, FSCTL_ENUM_USN_DATA, ref med, inSize, buf, BUF, out int got, IntPtr.Zero))
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == 38 /*ERROR_HANDLE_EOF*/) break;
                            if (frns.Count == 0) return false;
                            break;
                        }
                        if (got <= 8) break;
                        med.StartFileReferenceNumber = Marshal.ReadInt64(buf);
                        int off = 8;
                        while (off + 60 <= got)
                        {
                            int len = Marshal.ReadInt32(buf, off);
                            if (len <= 0) break;
                            short major = Marshal.ReadInt16(buf, off + 4);
                            if (major == 2)
                            {
                                long frn = Marshal.ReadInt64(buf, off + 8) & FRN_MASK;
                                long pfrn = Marshal.ReadInt64(buf, off + 16) & FRN_MASK;
                                int attr = Marshal.ReadInt32(buf, off + 52);
                                int nl = Marshal.ReadInt16(buf, off + 56);
                                int no = Marshal.ReadInt16(buf, off + 58);
                                if (frn >= 16) // salta i file di sistema NTFS ($MFT, $Extend...)
                                {
                                    frns.Add(frn); pfrns.Add(pfrn);
                                    names.Add(Marshal.PtrToStringUni(IntPtr.Add(buf, off + no), nl / 2));
                                    dirs.Add((attr & 0x10) != 0);
                                }
                            }
                            off += len;
                        }
                        progress?.Invoke(frns.Count);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }

                int n = frns.Count;
                var map = new Dictionary<long, int>(n);
                for (int i = 0; i < n; i++) map[frns[i]] = i;
                var parentLocal = new int[n];
                for (int i = 0; i < n; i++)
                {
                    long p = pfrns[i];
                    parentLocal[i] = p == ROOT_FRN ? -2 : (map.TryGetValue(p, out int j) && j != i ? j : -1);
                }
                map = null;

                // tiene solo gli elementi raggiungibili dalla radice
                var state = new byte[n]; // 0 ?, 1 ok, 2 no, 3 in corso
                var stack = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    if (state[i] != 0) continue;
                    stack.Clear();
                    int cur = i; byte res;
                    while (true)
                    {
                        state[cur] = 3; stack.Add(cur);
                        int pl = parentLocal[cur];
                        if (pl == -2) { res = 1; break; }
                        if (pl < 0) { res = 2; break; }
                        byte s = state[pl];
                        if (s == 1 || s == 2) { res = s; break; }
                        if (s == 3) { res = 2; break; }
                        cur = pl;
                    }
                    foreach (var k in stack) state[k] = res;
                }

                var newIdx = new int[n];
                int next = b.Count;
                for (int i = 0; i < n; i++) newIdx[i] = state[i] == 1 ? next++ : -1;
                for (int i = 0; i < n; i++)
                {
                    if (state[i] != 1) continue;
                    int pl = parentLocal[i];
                    b.Add(names[i], pl == -2 ? rootIdx : newIdx[pl], dirs[i]);
                }
                return true;
            }
        }

        // ---------------- scansione classica delle cartelle ----------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
            public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr FindFirstFileExW(string name, int infoLevel, out WIN32_FIND_DATAW data, int searchOp, IntPtr filter, int flags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool FindNextFileW(IntPtr h, out WIN32_FIND_DATAW data);

        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr h);

        public static void Walk(string rootPath, IndexBuilder b, int rootIdx, Action<int> progress)
        {
            var stack = new Stack<KeyValuePair<int, string>>();
            stack.Push(new KeyValuePair<int, string>(rootIdx, rootPath.TrimEnd('\\')));
            int count = 0;
            while (stack.Count > 0)
            {
                var top = stack.Pop();
                string dirPath = top.Value;
                IntPtr h = FindFirstFileExW(@"\\?\" + dirPath + @"\*", 1 /*Basic*/, out WIN32_FIND_DATAW fd, 0, IntPtr.Zero, 2 /*LARGE_FETCH*/);
                if (h == new IntPtr(-1)) continue;
                try
                {
                    do
                    {
                        string nm = fd.cFileName;
                        if (nm == "." || nm == "..") continue;
                        bool dir = (fd.dwFileAttributes & 0x10) != 0;
                        int ni = b.Add(nm, top.Key, dir);
                        if (dir && (fd.dwFileAttributes & 0x400) == 0) // non seguire collegamenti/junction
                            stack.Push(new KeyValuePair<int, string>(ni, dirPath + "\\" + nm));
                        if ((++count & 0x3FFF) == 0) progress?.Invoke(count);
                    } while (FindNextFileW(h, out fd));
                }
                finally { FindClose(h); }
            }
        }
    }
}
