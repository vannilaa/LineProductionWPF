using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace LineProductionWPF
{
    /// <summary>
    /// Normalizes customer names into keys (see <see cref="KeyFor"/>) and decodes logo bytes from SQL.
    ///   PT. ASTRA DAIHATSU MOTOR  ->  astra-daihatsu-motor
    /// </summary>
    public static class CustomerLogo
    {

        /// <summary>
        /// "PT. HINO MOTOR MANUFACTURING IND." -> "hino-motor-manufacturing-ind".
        /// Upper-case, leading "PT."/"PT" and trailing "TBK." removed, everything that is not a letter or digit becomes "-".
        /// </summary>
        public static string KeyFor(string? customer)
        {
            string s = (customer ?? "").Trim().ToUpperInvariant();
            s = Regex.Replace(s, @"^PT\.?\s+", "");
            s = Regex.Replace(s, @"\s+TBK\.?$", "");
            s = Regex.Replace(s, @"[^A-Z0-9]+", "-").Trim('-');
            return s.ToLowerInvariant();
        }

        /// <summary>Decodes logo bytes (e.g. from SQL VARBINARY) or returns null if empty/invalid.</summary>
        public static BitmapSource? LoadFromBytes(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                return DecodeStream(stream);
            }
            catch
            {
                return null;
            }
        }

        // "PT. FUJISEAT INDONESIA / TBINA" tries fujiseat-indonesia-tbina first, then fujiseat-indonesia.
        public static IEnumerable<string> Keys(string? customer)
        {
            if (string.IsNullOrWhiteSpace(customer)) yield break;

            string full = KeyFor(customer);
            if (full.Length > 0) yield return full;

            int slash = customer.IndexOf('/');
            if (slash > 0)
            {
                string first = KeyFor(customer.Substring(0, slash));
                if (first.Length > 0 && first != full) yield return first;
            }
        }

        // An .ico holds several sizes; take the biggest so the logo stays sharp.
        private static BitmapSource? DecodeStream(Stream stream)
        {
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame frame = decoder.Frames.OrderByDescending(f => f.PixelWidth * f.PixelHeight).First();
            if (frame.CanFreeze) frame.Freeze();
            return frame;
        }
    }
}
