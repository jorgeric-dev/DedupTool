using System.Text;

namespace DedupTool;

/// <summary>
/// Writes the load file consumed by the review platform ingest job.
/// Column order is fixed. Do not change without coordinating with the ingest team.
/// </summary>
public static class LoadFileWriter
{
    public const string Header = "DocID,FamilyID,ParentID,Custodian,DocType,FileName,SentDate,Hash";

    public static string ToCsv(IEnumerable<LoadFileRow> rows)
    {
        // Ingest job expects LF line endings regardless of platform.
        var csvBuilder = new StringBuilder();
        csvBuilder.Append(Header).Append('\n');
        foreach (var row in rows)
        {
            csvBuilder.Append(string.Join(",",
                EscapeCsvField(row.DocId), EscapeCsvField(row.FamilyId), EscapeCsvField(row.ParentId), EscapeCsvField(row.Custodian),
                EscapeCsvField(row.DocType), EscapeCsvField(row.FileName), EscapeCsvField(row.SentDate), EscapeCsvField(row.Hash))).Append('\n');
        }
        return csvBuilder.ToString();
    }

    /// <summary>
    /// RFC 4180 quoting, applied only when a value needs it (comma, quote, CR/LF).
    /// Plain values are written unchanged, so ordinary rows are byte-identical to before.
    /// Previously a file name such as "Budget, final.xlsx" shifted every following column.
    /// </summary>
    internal static string EscapeCsvField(string? fieldValue)
    {
        if (string.IsNullOrEmpty(fieldValue)) return "";
        if (fieldValue.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return fieldValue;
        return "\"" + fieldValue.Replace("\"", "\"\"") + "\"";
    }

    public static void Write(string loadFilePath, IEnumerable<LoadFileRow> rows)
    {
        File.WriteAllText(loadFilePath, ToCsv(rows));
    }
}
