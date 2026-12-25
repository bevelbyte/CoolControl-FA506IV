// HwInfoCsvSource — opt-in, READ-ONLY CPU temperature fallback that reads an
// HWiNFO64 CSV log export ("Date,Time,<sensor columns>...").
//
// Why this exists: LibreHardwareMonitor's Ring0/SMU backend reports Tctl/Tdie
// as 0 (unavailable) on this machine, while HWiNFO's signed driver reports a
// real ~63 C. This is a display-only fallback: it never touches the EC, never
// installs a driver, and never substitutes a fake ACPI thermal zone.
//
// Freshness is two-gated on purpose. The exports sitting in %TEMP% (full.csv,
// sw.csv) carry recent mtimes but rows from months ago, so mtime alone is
// worthless. BOTH the file LastWriteTimeUtc AND the newest row timestamp must
// be inside maxAgeSec. d.M.yyyy vs M.d.yyyy is resolved so that an ambiguous
// date can only ever REJECT a sample, never manufacture a fresh one.
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace CoolControl.Core;

/// <summary>One CPU Tctl/Tdie sample read from an HWiNFO CSV log export.
/// <see cref="Celsius"/> &lt;= 0 means "no value"; <see cref="Reason"/> always
/// says why, so callers can log or show it instead of guessing.</summary>
public sealed record HwInfoCpuSample(int Celsius, DateTime SampleAt, string SourceLabel, string Reason)
{
    public bool IsValid => Celsius > 0;

    public static HwInfoCpuSample Reject(string reason)
        => new(-1, DateTime.MinValue, HwInfoCsvSource.Label, reason);
}

public static class HwInfoCsvSource
{
    public const string Label = "HWiNFO CSV";

    private const int TempCeilingC = 125;      // above this it is a parse artifact, not a die temp
    private const double ClockSkewToleranceSec = 120;
    private static readonly TimeSpan MinReparseInterval = TimeSpan.FromSeconds(1.5);

    private static readonly Regex PerCoreRx =
        new(@"\bcore\s*[#: ]*\d", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // HWiNFO writes the short date pattern of the active locale: d.M.yyyy on
    // this box. Both orderings are accepted; the future-date rule below keeps
    // a wrong disambiguation from ever passing.
    private static readonly string[] DateFormats =
    {
        "d.M.yyyy", "d.MM.yyyy", "d.M.yy", "d.MM.yy",
        "M.d.yyyy", "M.dd.yyyy", "M.d.yy", "M.dd.yy",
    };

    private static readonly string[] TimeFormats =
    {
        "H:mm:ss.fff", "H:mm:ss.ff", "H:mm:ss.f",
        "HH:mm:ss.fff", "HH:mm:ss.ff", "HH:mm:ss.f",
        "H:mm:ss", "HH:mm:ss", "H:mm", "HH:mm",
    };

    private sealed class Parsed
    {
        public DateTime MtimeUtc = DateTime.MinValue;
        public long Length = -1;
        public DateTime ParsedAtUtc = DateTime.MinValue;
        public string Reason = "";
        public string Column = "";
        public int Rows = 0;
        public DateTime? NewestAtUtc;
        public DateTime? SampleAtUtc;
        public double? NewestTemp;
        public int SampleRow = -1;
    }

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, Parsed> Cache = new(StringComparer.OrdinalIgnoreCase);
    private const int CacheCap = 16;

    /// <summary>Read a fresh CPU Tctl/Tdie sample, or a rejected record that
    /// explains why. Never throws.</summary>
    public static HwInfoCpuSample ReadSample(string csvPath, int maxAgeSec)
        => ReadSample(csvPath, maxAgeSec, DateTime.UtcNow);

    public static HwInfoCpuSample ReadSample(string csvPath, int maxAgeSec, DateTime nowUtc)
    {
        int maxAge = Math.Clamp(maxAgeSec, 1, 3600);

        if (string.IsNullOrWhiteSpace(csvPath))
            return HwInfoCpuSample.Reject("no HWiNFO CSV path configured");
        string path = csvPath.Trim();
        if (!Path.IsPathRooted(path))
            return HwInfoCpuSample.Reject("path is not absolute (path is never guessed)");
        if (!File.Exists(path))
            return HwInfoCpuSample.Reject("file not found: " + Path.GetFileName(path));

        // Gate 1 — file metadata. Cheap and necessary but not sufficient.
        DateTime mtimeUtc;
        long length;
        try
        {
            var fi = new FileInfo(path);
            mtimeUtc = fi.LastWriteTimeUtc;
            length = fi.Length;
        }
        catch (Exception ex) { return HwInfoCpuSample.Reject("read failed: " + ex.GetType().Name); }

        double fileAgeSec = Math.Max(0, (nowUtc - mtimeUtc).TotalSeconds);
        if (fileAgeSec > maxAge)
            return HwInfoCpuSample.Reject(
                "file mtime too old (" + (int)fileAgeSec + "s > " + maxAge + "s)");

        lock (CacheGate)
        {
            if (Cache.TryGetValue(path, out Parsed? hit)
                && hit.MtimeUtc == mtimeUtc
                && hit.Length == length)
            {
                // Unchanged file: reuse the parse, but re-judge freshness now.
                return Finish(hit, maxAge, nowUtc);
            }

            // HWiNFO appends ~1 Hz; throttle the reparse so a large export does
            // not burn a second of CPU while the UI polls. The served timestamp
            // is still the real row time, so the reported age is honest.
            if (Cache.TryGetValue(path, out Parsed? recent)
                && (nowUtc - recent.ParsedAtUtc) < MinReparseInterval)
            {
                return Finish(recent, maxAge, nowUtc);
            }

            Parsed p = new();
            p.MtimeUtc = mtimeUtc;
            p.Length = length;
            p.ParsedAtUtc = nowUtc;
            Parse(path, p, nowUtc, maxAge);

            Cache[path] = p;
            if (Cache.Count > CacheCap)
            {
                string drop = Cache.Keys.First();
                Cache.Remove(drop);
            }
            return Finish(p, maxAge, nowUtc);
        }
    }

    /// <summary>Apply gate 2 (newest row timestamp) to a parse result.</summary>
    private static HwInfoCpuSample Finish(Parsed p, int maxAge, DateTime nowUtc)
    {
        if (p.Reason.Length > 0) return HwInfoCpuSample.Reject(p.Reason);
        if (p.SampleAtUtc is not DateTime sampleUtc || p.NewestTemp is not double temp)
            return HwInfoCpuSample.Reject("no parseable row timestamp");

        // Gate 2 is judged on the NEWEST row in the file, not on the row we
        // sampled: a file whose last row is hours old is stale even if an
        // older row happened to hold a number.
        if (p.NewestAtUtc is not DateTime newestUtc)
            return HwInfoCpuSample.Reject("no parseable row timestamp");
        double rowAgeSec = Math.Max(0, (nowUtc - newestUtc).TotalSeconds);
        if (rowAgeSec > maxAge)
            return HwInfoCpuSample.Reject(
                "newest row too old (" + (int)rowAgeSec + "s > " + maxAge + "s)");

        return new HwInfoCpuSample(
            Celsius: (int)Math.Round(temp, MidpointRounding.AwayFromZero),
            SampleAt: DateTime.SpecifyKind(sampleUtc, DateTimeKind.Utc),
            SourceLabel: Label,
            Reason: "ok: " + p.Column + " row " + (p.SampleRow + 1) + " of " + p.Rows);
    }

    private static void Parse(string path, Parsed p, DateTime nowUtc, int maxAge)
    {
        string text;
        try
        {
            text = ReadText(path);
        }
        catch (Exception ex)
        {
            p.Reason = "read failed: " + ex.GetType().Name;
            return;
        }

        var scan = new CsvScanner(text);
        if (!scan.TryReadRecord(int.MaxValue, out string[] header))
        {
            p.Reason = "empty export";
            return;
        }

        if (header.Length < 2
            || !string.Equals(Clean(header[0]), "Date", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Clean(header[1]), "Time", StringComparison.OrdinalIgnoreCase))
        {
            p.Reason = "not an HWiNFO log export (Date,Time header missing)";
            return;
        }

        int? target = PickCpuTempColumn(header, out string matchDetail);
        if (target is not int col)
        {
            p.Reason = matchDetail;
            return;
        }
        p.Column = header[col];

        // Only materialize [0,1] and the target column; the rest are skipped.
        double? bestTemp = null;
        DateTime? bestUtc = null;
        DateTime? newestUtc = null;
        int bestRow = -1;
        int stamped = 0, future = 0, noValue = 0;

        while (scan.TryReadRecord(col, out string[] fields))
        {
            int rowIdx = p.Rows;
            p.Rows++;
            // A mid-file re-export repeats the header.
            if (fields.Length > 0
                && string.Equals(fields[0].Trim(), "Date", StringComparison.OrdinalIgnoreCase))
                continue;
            if (fields.Length <= col) continue;      // truncated tail row

            if (!TryParseStamp(fields[0], fields[1], out DateTime localAt, out DateTime atUtc))
                continue;
            if ((atUtc - nowUtc).TotalSeconds > ClockSkewToleranceSec)
            {
                future++;
                continue;                    // untrusted: never counts as fresh
            }
            stamped++;
            if (newestUtc == null || atUtc > newestUtc.Value) newestUtc = atUtc;
            if (!TryParseTemp(fields[col], out double v))
            {
                noValue++;
                continue;
            }
            if (v <= 0 || v > TempCeilingC)
            {
                noValue++;
                continue;
            }
            // Only rows inside the freshness window are eligible, so one bad
            // cell cannot push the sample back to an older row.
            if ((nowUtc - atUtc).TotalSeconds > maxAge) continue;
            if (bestUtc is null || atUtc > bestUtc)
            {
                bestTemp = v;
                bestUtc = atUtc;
                bestRow = rowIdx;
            }
        }

        if (bestUtc == null || bestTemp == null)
        {
            // Distinguish "the export is stale" from "the export is fresh but
            // its cells are unusable" — different fixes for the user.
            if (future > 0)
            {
                p.Reason = "newest row timestamp is in the future (clock skew)";
            }
            else if (newestUtc is DateTime newest)
            {
                double newestAge = (nowUtc - newest).TotalSeconds;
                p.Reason = newestAge > maxAge
                    ? "newest row too old (" + (int)newestAge + "s > " + maxAge + "s)"
                    : "no numeric Tctl/Tdie value in fresh rows";
            }
            else
            {
                p.Reason = "no parseable row timestamp";
            }
            return;
        }
        p.NewestAtUtc = newestUtc;
        p.SampleAtUtc = bestUtc.Value;
        p.NewestTemp = bestTemp.Value;
        p.SampleRow = bestRow;
    }

    /// <summary>Pick the package CPU control/die temperature column.
    /// Preference: CPU Tctl/Tdie &gt; CPU Tctl &gt; CPU Tdie &gt; per-CCD Tctl/Tdie.
    /// Per-CCD Tdie-only is rejected — one CCD is not the package temperature
    /// and is exactly the "max over all Tctl" guess this app removed.</summary>
    private static int? PickCpuTempColumn(string[] header, out string detail)
    {
        int best = -1;
        int bestRank = -100;
        int perCcdOnly = -1;

        for (int i = 0; i < header.Length; i++)
        {
            string h = header[i];
            if (!Has(h, "cpu")) continue;           // never take a GPU die temp
            bool tctl = Has(h, "tctl");
            bool tdie = Has(h, "tdie");
            if (!tctl && !tdie) continue;

            bool perCcd = Has(h, "ccd") || Has(h, "ccx");
            bool perCore = PerCoreRx.IsMatch(h);
            int rank = (tctl ? 4 : 0) + (tdie ? 2 : 0) - (perCcd || perCore ? 3 : 0);
            if (rank > bestRank)
            {
                bestRank = rank;
                best = i;
            }
            if (rank <= 0 && perCcdOnly < 0) perCcdOnly = i;
        }

        if (best < 0 || bestRank <= 0)
        {
            // Rank <= 0 means every Tctl/Tdie hit is per-CCD or per-core with
            // only a die temp — not the package temperature.
            detail = perCcdOnly >= 0
                ? "only per-CCD Tdie columns found (rejected)"
                : "no CPU Tctl/Tdie column in export";
            return null;
        }
        detail = "";
        return best;
    }

    private static bool Has(string s, string needle)
        => s.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>Trim plus strip zero-width chars. String.Trim() does not remove
    /// U+FEFF, so a stray BOM or ZWSP would otherwise make the first header
    /// cell unreadable as "Date".</summary>
    private static string Clean(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        char[] ws = s.ToCharArray();
        for (int i = 0; i < ws.Length; i++)
        {
            if (ws[i] == '\uFEFF' || ws[i] == '\u200B' || ws[i] == '\u200C' || ws[i] == '\u200D'
                || ws[i] == ' ')
            {
                ws[i] = ' ';
            }
        }
        return new string(ws).Trim();
    }

    /// <summary>Read the export tolerating a UTF-8 BOM, a UTF-16 BOM, or a
    /// BOM-less file in the active locale code page. Shared so a writer that
    /// still has the file open cannot fail the read. Invalid bytes are
    /// replaced, never fatal.</summary>
    private static string ReadText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
        using var sr = new StreamReader(fs, Encoding.Default,
            detectEncodingFromByteOrderMarks: true, 65536, leaveOpen: true);
        return sr.ReadToEnd();
    }

    /// <summary>d.M.yyyy / M.d.yyyy, parsed to UTC. The caller decides whether
    /// the result is too far in the future: both orderings are tried in order
    /// and a wrong disambiguation can only ever push a date backwards (older),
    /// which the freshness gate then rejects — never forwards into "fresh".</summary>
    private static bool TryParseStamp(string dateS, string timeS,
        out DateTime localAt, out DateTime atUtc)
    {
        localAt = DateTime.MinValue;
        atUtc = DateTime.MinValue;
        dateS = Clean(dateS);
        timeS = Clean(timeS);
        if (string.IsNullOrWhiteSpace(dateS) || string.IsNullOrWhiteSpace(timeS))
            return false;
        dateS = dateS.Trim();
        timeS = timeS.Trim();

        if (!DateTime.TryParseExact(dateS, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime d))
            return false;
        if (!DateTime.TryParseExact(timeS, TimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime t))
            return false;

        DateTime local = new(d.Year, d.Month, d.Day, t.Hour, t.Minute, t.Second, t.Millisecond);
        DateTime utc;
        try
        {
            utc = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
        }
        catch
        {
            utc = DateTime.SpecifyKind(local, DateTimeKind.Utc);
        }

        localAt = local;
        atUtc = utc;
        return true;
    }

    /// <summary>Parse a temperature cell: "63", "63.5", "63,5" (locale decimal
    /// separator), optionally followed by a unit. "N/A", description text and
    /// HWiNFO's empty sentinel are all rejected.</summary>
    private static bool TryParseTemp(string raw, out double value)
    {
        value = -1;
        if (raw == null) return false;
        string s = raw;
        int start = 0;
        while (start < s.Length
            && (s[start] == ' ' || s[start] == '\t' || s[start] == '\u00a0')) start++;
        int i = start, digits = 0, decimals = 0;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c >= '0' && c <= '9') { digits++; continue; }
            if ((c == '.' || c == ',') && decimals == 0 && digits > 0) { decimals++; continue; }
            break;
        }
        if (digits == 0) return false;
        string num = s.Substring(start, i - start).Replace(",", ".");
        return double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Minimal RFC4180 record reader: quoted fields may contain commas
    /// and newlines, "" is an embedded quote, and CRLF / LF / lone CR all end a
    /// record. Fields after <paramref name="through"/> are skipped so a 400
    /// column export does not allocate 400 strings per row.</summary>
    private sealed class CsvScanner
    {
        private readonly string _t;
        private int _i;

        public CsvScanner(string text) { _t = text; }

        public bool TryReadRecord(int through, out string[] fields)
        {
            fields = Array.Empty<string>();
            if (_i >= _t.Length) return false;

            // A bare newline (trailing empty record) is not a row.
            if (_t[_i] == '\r' || _t[_i] == '\n')
            {
                EatNewline();
                return false;
            }

            int cap = Math.Min(through, 64) + 2;
            var list = new List<string>(cap);
            for (int col = 0; ; col++)
            {
                string f = ReadField();
                if (col <= through) list.Add(f);
                if (_i < _t.Length && _t[_i] == ',') { _i++; continue; }
                EatNewline();
                fields = list.ToArray();
                return true;
            }
        }

        private string ReadField()
        {
            if (_i >= _t.Length) return "";
            if (_t[_i] != '"')
            {
                int start = _i;
                while (_i < _t.Length && _t[_i] != ',' && _t[_i] != '\r' && _t[_i] != '\n') _i++;
                return _t.Substring(start, _i - start);
            }

            _i++;                            // opening quote
            var sb = new StringBuilder(32);
            while (_i < _t.Length)
            {
                char c = _t[_i];
                if (c == '"')
                {
                    if (_i + 1 < _t.Length && _t[_i + 1] == '"')
                    {
                        sb.Append('"');
                        _i += 2;
                        continue;
                    }
                    _i++;
                    // RFC4180 puts nothing but the delimiter after the closing
                    // quote; skip junk instead of shifting every later column.
                    while (_i < _t.Length && _t[_i] != ',' && _t[_i] != '\r' && _t[_i] != '\n') _i++;
                    return sb.ToString();
                }
                sb.Append(c);
                _i++;
            }
            return sb.ToString();
        }

        private void EatNewline()
        {
            if (_i >= _t.Length) return;
            if (_t[_i] == '\r')
            {
                _i++;
                if (_i < _t.Length && _t[_i] == '\n') _i++;
            }
            else if (_t[_i] == '\n') _i++;
        }
    }
}
