using System.Globalization;
using System.Text;

namespace NksTaskMgr.WinUI;

/// <summary>One CSV cell: a text, or a number that the caller already wrote in the number format of the region.</summary>
internal readonly record struct CsvCell(string Text, bool Number = false);

/// <summary>
/// The CSV of the table a view shows: UTF-8 with a byte order mark, the list separator and number format of the Windows region, and
/// RFC 4180 quoting. A text cell that starts with =, +, -, @, a tab or a carriage return and is not a number gets a leading apostrophe,
/// so that a spreadsheet shows it instead of running it as a formula.
/// </summary>
internal static class CsvExport
{
    internal static CsvCell Text(string value) => new(value);
    internal static CsvCell Whole(ulong value, CultureInfo culture) => new(value.ToString(culture), true);
    internal static CsvCell Real(double value, CultureInfo culture) => double.IsFinite(value) ? new(value.ToString("0.######", culture), true) : new("");

    /// <summary>The list separator of the region; a region without one gets a semicolon.</summary>
    internal static string Separator(CultureInfo culture) => culture.TextInfo.ListSeparator is { Length: > 0 } separator ? separator : ";";

    /// <summary>True for a text that is only a number written in the region's format or in the invariant one: a sign, digits, a decimal point and an exponent.</summary>
    internal static bool IsNumber(string text, CultureInfo culture)
    {
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        return text.Length > 0 && !char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(text[^1])
            && (double.TryParse(text, style, culture, out _) || double.TryParse(text, style, CultureInfo.InvariantCulture, out _));
    }

    /// <summary>The cell as it is written to the file, quoted where RFC 4180 asks for it.</summary>
    internal static string Field(CsvCell cell, string separator, CultureInfo culture)
    {
        string text = cell.Text;
        if (!cell.Number && text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r' && !(text[0] is '+' or '-' && IsNumber(text, culture))) text = "'" + text;
        bool quote = text.Contains(separator, StringComparison.Ordinal) || text.AsSpan().ContainsAny('"', '\r', '\n');
        return quote ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    /// <summary>The whole file text: the header line, then one line per row, each ended by CR LF.</summary>
    internal static string Build(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<CsvCell>> rows, CultureInfo culture)
    {
        string separator = Separator(culture);
        var text = new StringBuilder();
        for (int i = 0; i < headers.Count; ++i) { if (i > 0) text.Append(separator); text.Append(Field(new(headers[i]), separator, culture)); }
        text.Append("\r\n");
        foreach (var row in rows) {
            for (int i = 0; i < row.Count; ++i) { if (i > 0) text.Append(separator); text.Append(Field(row[i], separator, culture)); }
            text.Append("\r\n");
        }
        return text.ToString();
    }

    /// <summary>The bytes of the file: the UTF-8 byte order mark, so that a spreadsheet reads the text as UTF-8, then the text.</summary>
    internal static byte[] Encode(string text)
    {
        var encoding = new UTF8Encoding(true);
        var preamble = encoding.GetPreamble(); var body = encoding.GetBytes(text);
        var bytes = new byte[preamble.Length + body.Length];
        preamble.CopyTo(bytes, 0); body.CopyTo(bytes, preamble.Length);
        return bytes;
    }

    /// <summary>Writes the file next to its destination first and then moves it over it, so that a failed write leaves a file that was there untouched.</summary>
    internal static void Save(string path, byte[] data)
    {
        path = Path.GetFullPath(path);
        bool replace = File.Exists(path);
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, ".nks-export-" + Guid.NewGuid().ToString("N") + ".tmp");
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(data); stream.Flush(true); }
            SnapshotExport.Commit(temporary, path, temporary + ".previous", replace);
        } finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var czech = CultureInfo.GetCultureInfo("cs-CZ"); var english = CultureInfo.GetCultureInfo("en-US");
        CsvCell T(string text) => new(text);
        string F(string text, CultureInfo culture, bool number = false) => Field(new(text, number), Separator(culture), culture);
        Require(Separator(czech) == ";" && Separator(english) == ",", "The list separator did not follow the region.");
        Require(F("plain", english) == "plain" && F("a,b", english) == "\"a,b\"" && F("a,b", czech) == "a,b" && F("a;b", czech) == "\"a;b\""
            && F("say \"hi\"", english) == "\"say \"\"hi\"\"\"" && F("two\nlines", english) == "\"two\nlines\"" && F("two\r\nlines", czech) == "\"two\r\nlines\"" && F("", english) == "",
            "A cell was not quoted the way RFC 4180 asks.");
        Require(F("=1+1", english) == "'=1+1" && F("@SUM(A1)", english) == "'@SUM(A1)" && F("+cmd", english) == "'+cmd" && F("-cmd", english) == "'-cmd"
            && F("\tcell", english) == "'\tcell" && F("\rcell", english) == "\"'\rcell\"" && F("=A1,B1", english) == "\"'=A1,B1\"" && F("a=b", english) == "a=b" && F("x-y", english) == "x-y",
            "A text that a spreadsheet would run was not given an apostrophe, or a harmless one was.");
        Require(F("-5", english) == "-5" && F("+5", english) == "+5" && F("-1.5", english) == "-1.5" && F("-1,5", czech) == "-1,5" && F("-1,5", english) == "\"'-1,5\""
            && F("-1e3", english) == "-1e3" && F("-", english) == "'-" && F("+", english) == "'+" && F("-5 MiB", english) == "'-5 MiB" && F("+1+1", english) == "'+1+1" && F("-1 ", english) == "'-1 "
            && F("\t5", english) == "'\t5" && F("-5", english, true) == "-5" && F("-1,5", czech, true) == "-1,5" && F("=5", english, true) == "=5",
            "A number lost its sign or a text that only looks like one escaped the apostrophe.");
        string file = Build(["Name", "Size, MiB", "=Title"], [[T("a"), new CsvCell(5.ToString(czech), true), T("x")], [T("\"b\""), Real(1.5, czech), T("-x")]], czech);
        Require(file == "Name;Size, MiB;'=Title\r\na;5;x\r\n\"\"\"b\"\"\";1,5;'-x\r\n", "The file did not carry its header, rows and line ends: " + file);
        Require(Real(1234.5, english).Text == "1234.5" && Real(1234.5, czech).Text == "1234,5" && Real(0.1234567, english).Text == "0.123457" && Real(double.NaN, english).Text == ""
            && Whole(1234567, english).Text == "1234567" && Whole(7, czech).Number, "A number was written with a thousands separator or not in the number format of the region.");
        var bytes = Encode("é");
        Require(bytes is [0xEF, 0xBB, 0xBF, 0xC3, 0xA9], "The file did not start with the UTF-8 byte order mark.");
    }
}
