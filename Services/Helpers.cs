using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TireInventoryManagement.Services
{
    public static class AppRuntime
    {
        private static TimeZoneInfo _zone = TimeZoneInfo.Local;
        public static string Currency { get; set; } = "\u20B1";

        public static void Configure(string timeZoneId, string currency)
        {
            try { _zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId); }
            catch { _zone = TimeZoneInfo.Local; }
            Currency = currency ?? "\u20B1";
        }

        public static DateTime Now => TimeZoneInfo.ConvertTime(DateTime.UtcNow, _zone);
        public static DateTime Today => Now.Date;

        public static string Money(decimal v) =>
            (v < 0 ? "-" : "") + Currency + Math.Abs(v).ToString("N2", CultureInfo.InvariantCulture);

        public static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Serialises all posting operations so stock, receipt numbers and costs stay consistent.</summary>
    public static class PostingGate
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        public static async Task<T> Run<T>(Func<Task<T>> work)
        {
            await Gate.WaitAsync();
            try { return await work(); }
            finally { Gate.Release(); }
        }
    }

    public static class Dot
    {
        /// <summary>DOT week/year code: WWYY, week 01 to 53.</summary>
        public static bool TryParse(string code, out int week, out int year)
        {
            week = year = 0;
            if (code == null || !Regex.IsMatch(code, @"^\d{4}$")) return false;
            week = int.Parse(code.Substring(0, 2));
            year = int.Parse(code.Substring(2, 2));
            return week >= 1 && week <= 53;
        }

        public static int SortKey(string code) =>
            TryParse(code, out var w, out var y) ? y * 100 + w : 0;

        public static DateTime ApproxDate(string code)
        {
            if (!TryParse(code, out var w, out var y)) return DateTime.MinValue;
            return new DateTime(2000 + y, 1, 1).AddDays((w - 1) * 7);
        }

        /// <summary>Parses "WWYY" (whole quantity) or "WWYY:qty;WWYY:qty".</summary>
        public static List<(string Code, int Qty)> ParseList(string text, int totalQty, List<string> errors)
        {
            var result = new List<(string, int)>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            var parts = text.Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            foreach (var part in parts)
            {
                var bits = part.Split(':');
                var code = bits[0].Trim();
                int qty = totalQty;
                if (bits.Length > 1 && !int.TryParse(bits[1], out qty))
                {
                    errors.Add("DOT quantity '" + bits[1] + "' is not a number.");
                    continue;
                }
                if (bits.Length == 1 && parts.Count > 1)
                {
                    errors.Add("DOT code '" + code + "' needs a quantity (WWYY:qty) when several codes are entered.");
                    continue;
                }
                if (!TryParse(code, out _, out _))
                {
                    errors.Add("DOT code '" + code + "' is invalid. Use four digits: week 01 to 53 then year.");
                    continue;
                }
                if (qty <= 0)
                {
                    errors.Add("DOT quantity for '" + code + "' must be greater than 0.");
                    continue;
                }
                result.Add((code, qty));
            }
            return result;
        }

        public static string Format(IEnumerable<(string Code, int Qty)> dots) =>
            string.Join(";", dots.Select(d => d.Code + ":" + d.Qty));

        public static List<(string Code, int Qty)> ParseStored(string stored)
        {
            var list = new List<(string, int)>();
            if (string.IsNullOrEmpty(stored)) return list;
            foreach (var part in stored.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var bits = part.Split(':');
                if (bits.Length == 2 && int.TryParse(bits[1], out var q)) list.Add((bits[0], q));
            }
            return list;
        }
    }

    public static class SerialText
    {
        public static List<string> Parse(string text) =>
            string.IsNullOrWhiteSpace(text)
                ? new List<string>()
                : Regex.Split(text.Trim(), @"[\s,;]+").Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Renders Code 39 barcodes as inline SVG.</summary>
    public static class Code39
    {
        private static readonly Dictionary<char, string> Patterns = new Dictionary<char, string>
        {
            ['0'] = "000110100", ['1'] = "100100001", ['2'] = "001100001", ['3'] = "101100000",
            ['4'] = "000110001", ['5'] = "100110000", ['6'] = "001110000", ['7'] = "000100101",
            ['8'] = "100100100", ['9'] = "001100100", ['A'] = "100001001", ['B'] = "001001001",
            ['C'] = "101001000", ['D'] = "000011001", ['E'] = "100011000", ['F'] = "001011000",
            ['G'] = "000001101", ['H'] = "100001100", ['I'] = "001001100", ['J'] = "000011100",
            ['K'] = "100000011", ['L'] = "001000011", ['M'] = "101000010", ['N'] = "000010011",
            ['O'] = "100010010", ['P'] = "001010010", ['Q'] = "000000111", ['R'] = "100000110",
            ['S'] = "001000110", ['T'] = "000010110", ['U'] = "110000001", ['V'] = "011000001",
            ['W'] = "111000000", ['X'] = "010010001", ['Y'] = "110010000", ['Z'] = "011010000",
            ['-'] = "010000101", ['.'] = "110000100", [' '] = "011000100", ['*'] = "010010100",
            ['$'] = "010101000", ['/'] = "010100010", ['+'] = "010001010", ['%'] = "000101010",
        };

        public static string Svg(string text, int height = 40)
        {
            var clean = new string((text ?? "").ToUpperInvariant().Where(c => Patterns.ContainsKey(c) && c != '*').ToArray());
            var full = "*" + clean + "*";
            var sb = new StringBuilder();
            int x = 0;
            foreach (var ch in full)
            {
                var pat = Patterns[ch];
                for (int i = 0; i < 9; i++)
                {
                    int w = pat[i] == '1' ? 3 : 1;
                    if (i % 2 == 0)
                        sb.Append("<rect x=\"" + x + "\" y=\"0\" width=\"" + w + "\" height=\"" + height + "\"/>");
                    x += w;
                }
                x += 1;
            }
            return "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 " + x + " " + height +
                   "\" width=\"" + Math.Min(x * 2, 260) + "\" height=\"" + height + "\" preserveAspectRatio=\"none\" fill=\"#000\">" +
                   sb + "</svg>";
        }
    }
}
