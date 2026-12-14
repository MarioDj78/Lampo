using System;
using System.Collections.Generic;
using System.Text;

namespace Lampo
{
    /// <summary>
    /// "Piega" i nomi in una forma semplice per il confronto:
    /// minuscolo, senza accenti, punteggiatura trasformata in spazio, apostrofi rimossi.
    /// Ogni carattere diventa un byte (i caratteri non latini restano distinguibili per approssimazione).
    /// </summary>
    public static class Fold
    {
        static readonly byte[] Map = BuildMap();

        static byte[] BuildMap()
        {
            var m = new byte[65536];
            for (int i = 0; i < 65536; i++)
            {
                char c = (char)i;
                if (char.IsSurrogate(c)) { m[i] = (byte)(128 | (i & 127)); continue; }
                if (c == '\'' || c == '’' || c == '‘' || c == '`' || c == '´' || c == 'ʼ')
                { m[i] = 0; continue; }
                var cat = char.GetUnicodeCategory(c);
                if (cat == System.Globalization.UnicodeCategory.NonSpacingMark ||
                    cat == System.Globalization.UnicodeCategory.EnclosingMark ||
                    cat == System.Globalization.UnicodeCategory.Format)
                { m[i] = 0; continue; }
                if (char.IsLetterOrDigit(c))
                {
                    char r = c;
                    try
                    {
                        string d = c.ToString().Normalize(NormalizationForm.FormD);
                        if (d.Length > 0) r = d[0];
                    }
                    catch { }
                    r = char.ToLowerInvariant(r);
                    m[i] = r < 128 ? (byte)r : (byte)(128 | (r & 127));
                }
                else m[i] = 32;
            }
            void Set(char c, char to) { m[c] = (byte)to; m[char.ToUpperInvariant(c)] = (byte)to; }
            Set('ß', 's'); Set('ø', 'o'); Set('æ', 'a'); Set('œ', 'o'); Set('đ', 'd'); Set('ł', 'l'); Set('ı', 'i');
            return m;
        }

        /// <summary>Piega un segmento di caratteri dentro dst; ritorna i byte scritti. dst deve avere almeno len posti.</summary>
        public static int Into(char[] src, int start, int len, byte[] dst, int pos)
        {
            int w = pos;
            bool lastSpace = true;
            int end = start + len;
            for (int i = start; i < end; i++)
            {
                byte b = Map[src[i]];
                if (b == 0) continue;
                if (b == 32) { if (lastSpace) continue; lastSpace = true; }
                else lastSpace = false;
                dst[w++] = b;
            }
            if (w > pos && dst[w - 1] == 32) w--;
            return w - pos;
        }

        public static byte[] String(string s)
        {
            if (string.IsNullOrEmpty(s)) return new byte[0];
            var chars = s.ToCharArray();
            var buf = new byte[chars.Length];
            int n = Into(chars, 0, chars.Length, buf, 0);
            if (n == buf.Length) return buf;
            var r = new byte[n];
            Buffer.BlockCopy(buf, 0, r, 0, n);
            return r;
        }

        public static bool Contains(byte[] hay, int start, int len, byte[] needle)
        {
            int n = needle.Length;
            if (n == 0) return true;
            if (n > len) return false;
            byte f = needle[0];
            int last = start + len - n;
            for (int i = start; i <= last; i++)
            {
                if (hay[i] != f) continue;
                int j = 1;
                while (j < n && hay[i + j] == needle[j]) j++;
                if (j == n) return true;
            }
            return false;
        }

        /// <summary>Divide i byte piegati in parole (separate da spazio).</summary>
        public static List<byte[]> Split(byte[] folded)
        {
            var res = new List<byte[]>();
            int s = 0;
            for (int i = 0; i <= folded.Length; i++)
            {
                if (i == folded.Length || folded[i] == 32)
                {
                    if (i > s)
                    {
                        var t = new byte[i - s];
                        Buffer.BlockCopy(folded, s, t, 0, i - s);
                        res.Add(t);
                    }
                    s = i + 1;
                }
            }
            return res;
        }
    }
}
