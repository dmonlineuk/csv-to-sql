using System.Globalization;
using System.Text;
using CsvToSql.Core.Csv;
using CsvToSql.Core.Io;

namespace CsvToSql.Core.Profiling;

/// <summary>
/// Detects encoding, separator, quote delimiter, headers and column types of a CSV file.
/// </summary>
public sealed class CsvSniffer : ColumnProfiler
{
    private static readonly char[] CandidateSeparators = [',', '\t', ';', ':', '|', '¬', '‡'];
    private static readonly char[] CandidateQualifiers = ['"', '\''];

    public char Separator { get; set; } = ',';

    /// <summary>Quote delimiter; <c>'\0'</c> means none.</summary>
    public char Delimiter { get; set; } = '\0';

    /// <summary>When true the separator and delimiter are not sniffed.</summary>
    public bool SeparatorAndDelimiterFixed { get; set; }

    public bool ForceNoDelimiter { get; set; }

    /// <summary>Separator given by the user; kept instead of the sniffed one.</summary>
    public char? FixedSeparator { get; set; }

    /// <summary>Quote delimiter given by the user (<c>'\0'</c> = none); kept instead of the sniffed one.</summary>
    public char? FixedDelimiter { get; set; }

    public char? CsvEscape { get; set; }

    public bool CsvEscapeDelimiterOnly { get; set; }

    public bool HasHeaders { get; private set; }

    public bool NoHeaders { get; set; }

    public bool DeduplicateHeaders { get; set; }

    public int HeaderRowsToSkipBefore { get; set; } = -1;

    public int HeaderRowsToSkipAfter { get; set; } = -1;

    public Encoding? FileEncoding { get; set; }

    public bool FailIfRagged { get; set; }

    public IReadOnlyList<string> HeaderColumns => Results.Select(r => r.Name).ToList();

    public int Sniff(string filename, int sampleRate, int maxRows, bool gzip)
    {
        FileEncoding ??= EncodingDetector.Detect(filename, gzip);
        var delimRowsChecked = 0;
        if (!SeparatorAndDelimiterFixed && !(FixedSeparator.HasValue && FixedDelimiter.HasValue))
        {
            delimRowsChecked = SniffSeparatorAndDelimiter(filename, sampleRate, maxRows, gzip);
        }

        Separator = FixedSeparator ?? Separator;
        Delimiter = FixedDelimiter ?? Delimiter;

        var dataRowsChecked = SniffDataTypes(filename, sampleRate, maxRows, gzip);
        return Math.Max(delimRowsChecked, dataRowsChecked);
    }

    public int SniffSeparatorAndDelimiter(string filename, int sampleRate, int maxRows, bool gzip)
    {
        sampleRate = Math.Max(1, sampleRate);
        var seps = CandidateSeparators.ToDictionary(c => c, _ => 0);

        // Counts accumulate across lines, as in the legacy implementation.
        var lineSeps = CandidateSeparators.ToDictionary(c => c, _ => 0);
        var lineQuals = CandidateQualifiers.ToDictionary(c => c, _ => 0);

        using var sr = SourceFile.OpenText(filename, gzip, FileEncoding ?? new UTF8Encoding());
        var skipRows = HeaderRowsToSkipBefore;
        string? line = string.Empty;
        while (skipRows > 0 && line is not null)
        {
            line = sr.ReadLine();
            skipRows--;
        }

        var rowNum = 0;
        var rowsChecked = 0;
        while (rowsChecked < maxRows && (line = sr.ReadLine()) is not null)
        {
            if (rowNum % sampleRate == 0)
            {
                rowsChecked++;

                // A quote counts when it opens a value (after a separator or the line start, spaces allowed) and closes
                // it (before a separator or the line end, spaces allowed).
                var qualified = false;
                var qualChar = '\0';
                var openedAt = -1;
                var last = '\0';
                var lastAt = -1;
                for (var i = 0; i < line.Length; i++)
                {
                    var c = line[i];
                    if (!qualified && lineQuals.ContainsKey(c) && (last == '\0' || lineSeps.ContainsKey(last)))
                    {
                        qualified = true;
                        qualChar = c;
                        openedAt = i;
                    }
                    else if (lineSeps.ContainsKey(c))
                    {
                        if (qualified && last == qualChar && lastAt > openedAt)
                        {
                            qualified = false;
                            lineQuals[qualChar]++;
                        }

                        if (!qualified)
                        {
                            lineSeps[c]++;
                        }
                    }

                    if (c is not ' ' and not '\t')
                    {
                        last = c;
                        lastAt = i;
                    }
                }

                if (qualified && last == qualChar && lastAt > openedAt)
                {
                    lineQuals[qualChar]++;
                }

                var max = lineSeps.Values.Max();
                foreach (var kv in lineSeps.Where(kv => kv.Value == max))
                {
                    seps[kv.Key]++;
                }

            }

            rowNum++;
        }

        var allMax = seps.Values.Max();
        if (allMax > 0)
        {
            Separator = seps.OrderBy(p => p.Key).First(p => p.Value == allMax).Key;
        }

        // Default to the standard double quote, as other CSV readers do, unless only single-quoted values are seen:
        // apostrophes in text can look like single-quoted values, and quoted multi-line values aren't seen line by line.
        Delimiter = lineQuals['\''] > 0 && lineQuals['"'] == 0 ? '\'' : '"';

        if (ForceNoDelimiter)
        {
            Delimiter = '\0';
        }

        return rowsChecked;
    }

    public int SniffDataTypes(string filename, int sampleRate, int maxRows, bool gzip)
    {
        sampleRate = Math.Max(1, sampleRate);
        Results.Clear();
        ProfileStart();

        using var sr = SourceFile.OpenText(filename, gzip, FileEncoding ?? new UTF8Encoding());
        var skipRows = HeaderRowsToSkipBefore;
        string? line = string.Empty;
        while (skipRows > 0 && line is not null)
        {
            line = sr.ReadLine();
            skipRows--;
        }

        using var reader = new CsvRecordReader(sr, Separator, Delimiter == '\0' ? null : Delimiter, CsvEscape, CsvEscapeDelimiterOnly);
        string[]? header = null;
        var process = NoHeaders;
        if (!NoHeaders)
        {
            header = reader.ReadRecord();
            if (header is not null)
            {
                ControlCharacters.StripInPlace(header);
            }

            // The legacy heuristic always concluded that a header row is present unless told otherwise.
            HasHeaders = header is not null;
            process = header is not null;
        }
        else
        {
            HasHeaders = false;
        }

        var rowCount = 0;
        if (process)
        {
            skipRows = HeaderRowsToSkipAfter;
            while (skipRows > 0 && reader.ReadRecord() is not null)
            {
                skipRows--;
            }

            string?[]? values = header is null ? null : new string?[header.Length];
            string[]? record;
            while (rowCount < maxRows && (record = reader.ReadRecord()) is not null)
            {
                if (header is null)
                {
                    header = Enumerable.Range(0, record.Length).Select(i => $"Column{i}").ToArray();
                    values = new string?[header.Length];
                }

                if (rowCount % sampleRate == 0)
                {
                    var width = ValueCount(record);
                    if (FailIfRagged && width != header.Length)
                    {
                        throw new InvalidDataException(RowWidthError(reader, "File appears to be ragged: line", width, header.Length));
                    }

                    if (width > header.Length)
                    {
                        throw new InvalidDataException(RowWidthError(reader, "Row has more values than the header: line", width, header.Length));
                    }

                    Array.Clear(values!);
                    Array.Copy(record, values!, Math.Min(record.Length, values!.Length));
                    ProfileStep(values!);
                }

                rowCount++;
            }

            if (rowCount == 0)
            {
                ProfileStep(new string?[header?.Length ?? 1]);
            }

            if (header is not null)
            {
                for (var i = 0; i < Results.Count && i < header.Length; i++)
                {
                    Results[i].Name = DeduplicateHeaders ? DeduplicatedName(header, i) : header[i];
                }
            }
        }

        return ProfileEnd();
    }

    /// <summary>Number of values, ignoring empty ones after the last non-empty value (e.g. a trailing separator).</summary>
    private static int ValueCount(string[] record)
    {
        var n = record.Length;
        while (n > 1 && record[n - 1].Length == 0)
        {
            n--;
        }

        return n;
    }

    // Row values are left out on purpose: files can hold personal data.
    private string RowWidthError(CsvRecordReader reader, string problem, int width, int headerWidth)
    {
        var line = reader.LineNumber + Math.Max(0, HeaderRowsToSkipBefore);
        return string.Create(CultureInfo.InvariantCulture, $"{problem} {line} has {width} values, the header has {headerWidth}. ")
            + $"Separator {Printable(Separator)}, quote {Printable(Delimiter)}: check the quoting on that line, or set them with "
            + "--fmt.separator and --fmt.delimiter (or --fmt.sniff.forceCsv for , and \").";
    }

    private static string Printable(char c) => c switch
    {
        '\0' => "none",
        '\t' => "tab",
        _ => c.ToString(),
    };

    internal static string DeduplicatedName(IReadOnlyList<string> header, int index)
    {
        var name = header[index];
        var k = 0;
        for (var j = 0; j < index; j++)
        {
            if (string.Equals(name, header[j], StringComparison.CurrentCultureIgnoreCase))
            {
                k++;
            }
        }

        return k > 0 ? $"{name} {k + 1}" : name;
    }
}
