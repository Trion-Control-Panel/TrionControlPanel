using System.Text;

namespace Trion.Plugins.Sdk;

/// <summary>
/// A table as CSV text (SDK 2.14), for a module's "Export" button: fields with a comma, quote or line break are
/// quoted, and a field that a spreadsheet would read as a formula (starting with = + - @, a tab or a line break)
/// gets an apostrophe in front, since the values come from players (names, ban reasons, ticket texts).
/// </summary>
public static class CsvText
{
    public static string Build(IEnumerable<string> headers, IEnumerable<IEnumerable<string?>> rows)
    {
        var text = new StringBuilder();
        Line(text, headers);
        foreach (var row in rows) Line(text, row);
        return text.ToString();
    }

    /// <summary>
    /// The CSV as the address of a link (<c>Href</c> with a <c>download</c> attribute), so a module needs no script
    /// to hand a file to the browser. Starts with a byte order mark, which spreadsheets read as "this is UTF-8".
    /// </summary>
    public static string DataUri(string csv) =>
        "data:text/csv;charset=utf-8;base64," + Convert.ToBase64String(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray());

    public static string Field(string? value)
    {
        value ??= "";
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n') value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static void Line(StringBuilder text, IEnumerable<string?> fields) =>
        text.AppendJoin(',', fields.Select(Field)).Append("\r\n");
}
