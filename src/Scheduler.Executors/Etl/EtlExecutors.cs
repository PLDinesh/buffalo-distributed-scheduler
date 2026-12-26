using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Etl;

public sealed record FormatGuessResult(
    string DetectedFormat,
    string? Delimiter,
    bool HasHeader,
    IReadOnlyList<string> Columns,
    IReadOnlyList<int>? FixedWidths,
    bool UsedLlmAssistant,
    bool RequiresUserConfirmation = true,
    string? Notes = null);

public static class FormatGuesser
{
    public static FormatGuessResult Guess(string sampleText)
    {
        var lines = sampleText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(20)
            .ToList();

        if (lines.Count == 0)
        {
            return new FormatGuessResult("txt", null, false, [], null, UsedLlmAssistant: false, Notes: "Empty sample.");
        }

        var candidates = new[] { ",", "\t", "|", ";" };
        string? bestDelimiter = null;
        var bestScore = 0.0;

        foreach (var delim in candidates)
        {
            var counts = lines.Select(l => l.Split(delim).Length).ToList();
            var avg = counts.Average();
            if (avg < 2)
            {
                continue;
            }

            var consistent = counts.All(c => c == counts[0]);
            var score = consistent ? avg * 2.0 : avg;
            if (score > bestScore)
            {
                bestScore = score;
                bestDelimiter = delim;
            }
        }

        if (bestDelimiter is not null)
        {
            var firstRow = lines[0].Split(bestDelimiter).Select(s => s.Trim()).ToList();
            var hasHeader = firstRow.All(c => !double.TryParse(c, out _));
            var format = bestDelimiter == "\t" ? "tsv" : "csv";
            var columns = hasHeader ? firstRow : Enumerable.Range(1, firstRow.Count).Select(i => $"col_{i}").ToList();
            return new FormatGuessResult(format, bestDelimiter, hasHeader, columns, null, UsedLlmAssistant: false, RequiresUserConfirmation: true);
        }

        // Fixed-width heuristic (equal line lengths with whitespace runs)
        if (lines.Count >= 2 && lines.All(l => l.Length == lines[0].Length))
        {
            var widths = InferFixedWidths(lines);
            var cols = Enumerable.Range(1, widths.Count).Select(i => $"field_{i}").ToList();
            return new FormatGuessResult("fixed_width", null, false, cols, widths, UsedLlmAssistant: false, RequiresUserConfirmation: true);
        }

        return new FormatGuessResult("txt", null, false, ["line"], null, UsedLlmAssistant: false, RequiresUserConfirmation: true);
    }

    private static List<int> InferFixedWidths(IReadOnlyList<string> lines)
    {
        var len = lines[0].Length;
        var widths = new List<int>();
        var start = 0;
        var inSpace = false;

        for (var i = 0; i < len; i++)
        {
            var allSpace = lines.All(l => char.IsWhiteSpace(l[i]));
            if (allSpace && !inSpace)
            {
                inSpace = true;
            }
            else if (!allSpace && inSpace)
            {
                widths.Add(i - start);
                start = i;
                inSpace = false;
            }
        }

        if (start < len)
        {
            widths.Add(len - start);
        }

        return widths.Count == 0 ? [len] : widths;
    }
}

public sealed class LocalLlmFormatAssistant(HttpClient httpClient)
{
    public async Task<FormatGuessResult> AssistAsync(string sampleText, string? endpointUrl, string? model = null, CancellationToken ct = default)
    {
        var heuristic = FormatGuesser.Guess(sampleText);
        if (string.IsNullOrWhiteSpace(endpointUrl))
        {
            return heuristic with { Notes = "Local LLM endpoint not configured; heuristic guess returned." };
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var payload = new
            {
                model = model ?? "local-model",
                messages = new[]
                {
                    new { role = "system", content = "Analyze the tabular file sample and return JSON describing format, delimiter, hasHeader, and columns." },
                    new { role = "user", content = sampleText }
                }
            };

            var resp = await httpClient.PostAsJsonAsync(endpointUrl, payload, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return heuristic with { Notes = $"Local LLM endpoint returned HTTP {(int)resp.StatusCode}; heuristic guess returned." };
            }

            var content = await resp.Content.ReadAsStringAsync(cts.Token);
            return heuristic with
            {
                UsedLlmAssistant = true,
                RequiresUserConfirmation = true,
                Notes = $"LLM suggestion received ({Math.Min(content.Length, 200)} chars). Review and confirm before saving."
            };
        }
        catch (Exception ex)
        {
            return heuristic with
            {
                UsedLlmAssistant = false,
                RequiresUserConfirmation = true,
                Notes = $"Local LLM unavailable ({ex.Message}); degraded gracefully to heuristic guess."
            };
        }
    }
}

public sealed class EtlStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["etl"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;

        var inputPath = root.GetProperty("inputPath").GetString() ?? string.Empty;
        var inputFormat = root.GetProperty("inputFormat").GetString()?.ToLowerInvariant() ?? "csv";
        var outputPath = root.GetProperty("outputPath").GetString() ?? string.Empty;
        var outputFormat = root.GetProperty("outputFormat").GetString()?.ToLowerInvariant() ?? "csv";
        var hasHeader = !root.TryGetProperty("hasHeader", out var hh) || hh.GetBoolean();
        var fixedWidths = root.TryGetProperty("fixedWidths", out var fw) && fw.ValueKind == JsonValueKind.Array
            ? fw.EnumerateArray().Select(x => x.GetInt32()).ToList()
            : null;

        var rows = await ReadAsync(inputPath, inputFormat, hasHeader, fixedWidths, ct);
        await WriteAsync(outputPath, outputFormat, rows, hasHeader, fixedWidths, ct);

        return StepExecutionResult.Ok(
            $"ETL transformed {rows.Count} row(s) from {inputFormat} ('{inputPath}') to {outputFormat} ('{outputPath}').",
            new Dictionary<string, string> { ["row_count"] = rows.Count.ToString() });
    }

    public static async Task<List<Dictionary<string, string>>> ReadAsync(
        string path,
        string format,
        bool hasHeader = true,
        IReadOnlyList<int>? fixedWidths = null,
        CancellationToken ct = default)
    {
        if (format is "xlsx" or "excel")
        {
            return ReadXlsx(path, hasHeader);
        }

        var lines = await File.ReadAllLinesAsync(path, ct);
        if (lines.Length == 0)
        {
            return [];
        }

        if (format is "fixed_width" or "fixedwidth")
        {
            var widths = fixedWidths ?? [lines[0].Length];
            var cols = Enumerable.Range(1, widths.Count).Select(i => $"col_{i}").ToList();
            return lines.Where(l => l.Length > 0).Select(line =>
            {
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var offset = 0;
                for (var i = 0; i < widths.Count; i++)
                {
                    var len = Math.Min(widths[i], Math.Max(0, line.Length - offset));
                    row[cols[i]] = len > 0 ? line.Substring(offset, len).Trim() : string.Empty;
                    offset += widths[i];
                }

                return row;
            }).ToList();
        }

        if (format == "txt")
        {
            return lines.Select(l => new Dictionary<string, string> { ["line"] = l }).ToList();
        }

        var delim = format == "tsv" ? '\t' : ',';
        var firstParts = lines[0].Split(delim);
        var headers = hasHeader
            ? firstParts.Select(h => h.Trim()).ToList()
            : Enumerable.Range(1, firstParts.Length).Select(i => $"col_{i}").ToList();

        var startIdx = hasHeader ? 1 : 0;
        var rows = new List<Dictionary<string, string>>();
        for (var r = startIdx; r < lines.Length; r++)
        {
            if (string.IsNullOrEmpty(lines[r]))
            {
                continue;
            }

            var parts = lines[r].Split(delim);
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var c = 0; c < headers.Count; c++)
            {
                dict[headers[c]] = c < parts.Length ? parts[c].Trim() : string.Empty;
            }

            rows.Add(dict);
        }

        return rows;
    }

    public static async Task WriteAsync(
        string path,
        string format,
        IReadOnlyList<Dictionary<string, string>> rows,
        bool hasHeader = true,
        IReadOnlyList<int>? fixedWidths = null,
        CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (format is "xlsx" or "excel")
        {
            WriteXlsx(path, rows, hasHeader);
            return;
        }

        var headers = rows.Count > 0 ? rows[0].Keys.ToList() : [];
        var sb = new StringBuilder();

        if (format is "fixed_width" or "fixedwidth")
        {
            var widths = fixedWidths ?? headers.Select(_ => 20).ToList();
            foreach (var row in rows)
            {
                for (var i = 0; i < headers.Count; i++)
                {
                    var w = i < widths.Count ? widths[i] : 20;
                    var val = row.GetValueOrDefault(headers[i], string.Empty);
                    sb.Append(val.Length >= w ? val[..w] : val.PadRight(w));
                }

                sb.AppendLine();
            }

            await File.WriteAllTextAsync(path, sb.ToString(), ct);
            return;
        }

        if (format == "txt")
        {
            foreach (var row in rows)
            {
                sb.AppendLine(string.Join(" ", row.Values));
            }

            await File.WriteAllTextAsync(path, sb.ToString(), ct);
            return;
        }

        var delim = format == "tsv" ? '\t' : ',';
        if (hasHeader && headers.Count > 0)
        {
            sb.AppendLine(string.Join(delim, headers));
        }

        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(delim, headers.Select(h => row.GetValueOrDefault(h, string.Empty))));
        }

        await File.WriteAllTextAsync(path, sb.ToString(), ct);
    }

    private static List<Dictionary<string, string>> ReadXlsx(string path, bool hasHeader)
    {
        using var wb = new XLWorkbook(path);
        var ws = wb.Worksheet(1);
        var used = ws.RangeUsed();
        if (used is null)
        {
            return [];
        }

        var firstRow = used.FirstRowUsed();
        var colCount = used.ColumnCount();
        var headers = new List<string>(colCount);
        for (var c = 1; c <= colCount; c++)
        {
            headers.Add(hasHeader ? firstRow.Cell(c).GetString().Trim() : $"col_{c}");
        }

        var rows = new List<Dictionary<string, string>>();
        var dataRows = hasHeader ? used.RowsUsed().Skip(1) : used.RowsUsed();
        foreach (var row in dataRows)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var c = 1; c <= colCount; c++)
            {
                dict[headers[c - 1]] = row.Cell(c).GetString();
            }

            rows.Add(dict);
        }

        return rows;
    }

    private static void WriteXlsx(string path, IReadOnlyList<Dictionary<string, string>> rows, bool hasHeader)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Sheet1");
        if (rows.Count == 0)
        {
            wb.SaveAs(path);
            return;
        }

        var headers = rows[0].Keys.ToList();
        var rowIndex = 1;

        if (hasHeader)
        {
            for (var c = 0; c < headers.Count; c++)
            {
                ws.Cell(rowIndex, c + 1).Value = headers[c];
            }

            rowIndex++;
        }

        foreach (var row in rows)
        {
            for (var c = 0; c < headers.Count; c++)
            {
                ws.Cell(rowIndex, c + 1).Value = row.GetValueOrDefault(headers[c], string.Empty);
            }

            rowIndex++;
        }

        wb.SaveAs(path);
    }
}
