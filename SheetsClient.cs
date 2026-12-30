using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Gears.Data.Tables;

namespace Gears.Connectors.GoogleDrive;

/// <summary>A spreadsheet's sheet.</summary>
/// <param name="Id">Its id, which stays when it's renamed.</param>
/// <param name="Title">Its name.</param>
/// <param name="Rows">How many rows its grid has, blank ones included.</param>
/// <param name="Columns">How many columns its grid has, blank ones included.</param>
/// <param name="FrozenRows">How many rows at the top stay in view.</param>
public sealed record Sheet(int Id, string Title, int Rows, int Columns, int FrozenRows);

/// <summary>
/// A Google spreadsheet's sheets as tables, over the Sheets API (v4) and <see cref="ConnectorHttp"/>:
/// a row of each names its columns, and the rows under it are its rows. Each write is one request
/// that Google applies whole or not at all.
/// </summary>
public sealed class SheetsClient : ITableClient, IDisposable
{
    /// <summary>A spreadsheet's MIME type in Drive.</summary>
    public const string SpreadsheetType = "application/vnd.google-apps.spreadsheet";

    private const string Service = "Google Sheets";

    /// <summary>How many rows under the header are looked at for how a column is formatted.</summary>
    private const int FormatRows = 100;

    // A values call gives a date as a number, so the cells' formats say which columns are dates.
    private const string CellFields = "formattedValue,effectiveValue(numberValue),effectiveFormat(numberFormat)";

    private readonly HttpClient _http;
    private readonly string _id;
    private readonly int _header;

    /// <summary>A client for a spreadsheet.</summary>
    /// <param name="credentials">The Google credential.</param>
    /// <param name="spreadsheet">The spreadsheet's id, or its address in the browser.</param>
    /// <param name="headerRow">The row with the columns' names, from 1.</param>
    /// <param name="logger">Where requests are logged.</param>
    /// <param name="inner">What sends the requests (a test's fake), token requests included; null for the network.</param>
    /// <exception cref="GearsException">That isn't a spreadsheet's id, or a row's number.</exception>
    public SheetsClient(IGoogleCredentials credentials, string spreadsheet, int headerRow = 1, ILogger? logger = null, HttpMessageHandler? inner = null)
    {
        _id = IdOf(spreadsheet) ?? throw new GearsException(GearsError.Validation, string.IsNullOrWhiteSpace(spreadsheet)
            ? "Pick a spreadsheet." : $"{spreadsheet} isn't a spreadsheet's id or address.");
        if (headerRow < 1)
            throw new GearsException(GearsError.Validation, "The header row is a row's number, from 1.");
        _header = headerRow;
        _http = ConnectorHttp.Create(GoogleAuthentication.For(inner), credentials, new ConnectorHttpOptions { BaseAddress = new Uri(Address(credentials.ApiUrl)) },
            logger, inner ?? GoogleDriveClient.Network);
    }

    /// <summary>A client for a spreadsheet, with a run's or the Studio's services: their HTTP handler (a test's) and logging.</summary>
    public static SheetsClient For(IGoogleCredentials credentials, string spreadsheet, int headerRow, IServiceProvider services)
        => new(credentials, spreadsheet, headerRow, services.GetService<ILoggerFactory>()?.CreateLogger("Gears.Connectors.GoogleDrive"), services.GetService<HttpMessageHandler>());

    /// <summary>The spreadsheet's id in what people paste: the id, or the address it's open at.</summary>
    public static string? IdOf(string? spreadsheet)
    {
        var text = spreadsheet?.Trim() ?? "";
        const string before = "/spreadsheets/d/";
        if (text.IndexOf(before, StringComparison.Ordinal) is >= 0 and var at)
            text = text[(at + before.Length)..].Split('/', '?', '#')[0];
        return GoogleDriveClient.ValidId(text) ? text : null;
    }

    // Sheets is at an address of its own, which the credential's (Drive's) doesn't name. A proxy or a test double stands in for both.
    private static string Address(string api)
        => api.TrimEnd('/') == GoogleDriveConnector.ApiUrl.TrimEnd('/') ? GoogleDriveConnector.SheetsUrl : api.EndsWith('/') ? api : api + "/";

    /// <summary>The spreadsheet's sheets, in order; charts on sheets of their own aren't among them.</summary>
    public async Task<IReadOnlyList<Sheet>> SheetsAsync(CancellationToken token = default)
        => [.. SheetsOf(await GetAsync($"v4/spreadsheets/{_id}?fields={Fields("sheets(properties)")}", token)).Select(s => s.Sheet)];

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TableInfo>> ListAsync(CancellationToken token = default)
        => [.. (await SheetsAsync(token)).Select(s => new TableInfo(s.Title))];

    /// <inheritdoc/>
    public async Task<TableData> ReadAsync(string table, CancellationToken token = default)
    {
        var values = GetAsync($"v4/spreadsheets/{_id}/values/{Uri.EscapeDataString(Quote(table))}?valueRenderOption=UNFORMATTED_VALUE&dateTimeRenderOption=SERIAL_NUMBER",
            token, table);
        var reading = HeadAsync(table, token);
        await Task.WhenAll(values, reading);
        var head = await reading;
        List<TableRow> rows = [];
        // The rows start at the sheet's first, and stop at the last with a value in it.
        var given = (await values)["values"] as JsonArray ?? [];
        for (var i = _header; i < given.Count; i++)
        {
            var cells = (JsonArray)given[i]!;
            Dictionary<string, object?> row = new(StringComparer.OrdinalIgnoreCase);
            foreach (var column in head.Columns)
                row[column.Name] = column.Index < cells.Count ? Read(cells[column.Index], column.Format) : null;
            if (row.Values.Any(v => !TableSchema.IsEmpty(v)))
                rows.Add(new TableRow(i + 1, row));
        }
        return new TableData([.. head.Columns.Select(c => c.Name)], rows);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<long>> AppendAsync(string table, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken token = default)
    {
        if (rows.Count == 0)
            return [];
        var head = await HeadAsync(table, token);
        var written = new JsonArray();
        // The last cell with a value: where it lands says what the rows' numbers are.
        (int Row, int Column)? last = null;
        foreach (var (row, at) in rows.Select((r, i) => (r, i)))
        {
            var cells = new JsonArray();
            foreach (var (name, value) in row)
            {
                var column = head.Column(name);
                while (cells.Count <= column.Index)
                    cells.Add(new JsonObject());
                cells[column.Index] = Cell(value, column.Format, out var empty);
                if (!empty)
                    last = (at, column.Index);
            }
            // The rows are written with their columns' formats, which writing them would clear otherwise.
            foreach (var column in head.Columns.Where(c => c.Format is not null && c.Index < cells.Count && ((JsonObject)cells[c.Index]!).Count == 0))
                cells[column.Index] = Cell(null, column.Format, out _);
            written.Add(new JsonObject { ["values"] = cells });
        }
        if (last is not { } end)
            throw new GearsException(GearsError.Validation, $"There's nothing in the row to add to {table}.");
        var letter = Letter(end.Column);
        var answer = await PostAsync($"v4/spreadsheets/{_id}:batchUpdate?fields={Fields("updatedSpreadsheet(sheets(data(startRow,rowData(values(effectiveValue)))))")}", new JsonObject
        {
            ["requests"] = new JsonArray(new JsonObject
            {
                ["appendCells"] = new JsonObject { ["sheetId"] = head.Sheet.Id, ["rows"] = written, ["fields"] = "userEnteredValue,userEnteredFormat.numberFormat" }
            }),
            ["includeSpreadsheetInResponse"] = true,
            ["responseIncludeGridData"] = true,
            ["responseRanges"] = new JsonArray($"{Quote(table)}!{letter}:{letter}")
        }, token, table);
        var data = answer["updatedSpreadsheet"]?["sheets"]?[0]?["data"]?[0];
        var column0 = data?["rowData"] as JsonArray ?? [];
        var index = column0.Count - 1;
        while (index >= 0 && column0[index]?["values"]?[0]?["effectiveValue"] is null)
            index--;
        if (index < 0)
            throw new GoogleDriveException(HttpStatusCode.OK, null, $"Google Sheets didn't say where the rows went in {table}.");
        long first = (data!["startRow"]?.GetValue<int>() ?? 0) + index + 1 - end.Row;
        return [.. rows.Select((_, i) => first + i)];
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(string table, IReadOnlyList<TableRow> rows, CancellationToken token = default)
    {
        var head = await HeadAsync(table, token);
        var requests = new JsonArray();
        foreach (var row in rows)
        {
            Check(row.Number, table);
            foreach (var (name, value) in row.Values)
            {
                var column = head.Column(name);
                var cell = Cell(value, column.Format, out _);
                // A cell keeps the format it has, except a date's where the column has none.
                var format = TableValues.From(value) is DateTime or TimeSpan && !IsDate(column.Format);
                if (!format)
                    cell.Remove("userEnteredFormat");
                requests.Add(new JsonObject
                {
                    ["updateCells"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["sheetId"] = head.Sheet.Id, ["rowIndex"] = row.Number - 1, ["columnIndex"] = column.Index },
                        ["rows"] = new JsonArray(new JsonObject { ["values"] = new JsonArray(cell) }),
                        ["fields"] = format ? "userEnteredValue,userEnteredFormat.numberFormat" : "userEnteredValue"
                    }
                });
            }
        }
        await BatchAsync(requests, token, table);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(string table, IReadOnlyList<long> rows, CancellationToken token = default)
    {
        foreach (var row in rows)
            Check(row, table);
        if (rows.Count == 0)
            return;
        var sheet = await SheetAsync(table, token);
        var numbers = rows.Distinct().OrderDescending().ToList();
        var requests = new JsonArray();
        // A sheet keeps a row that isn't frozen: without this Google refuses to delete the last ones.
        if (sheet.Rows - numbers.Count <= sheet.FrozenRows)
            requests.Add(new JsonObject { ["appendDimension"] = new JsonObject { ["sheetId"] = sheet.Id, ["dimension"] = "ROWS", ["length"] = 1 } });
        // From the bottom, so the rows still to delete keep their numbers. Neighbors go together.
        for (var i = 0; i < numbers.Count;)
        {
            var end = numbers[i];
            var start = end;
            while (++i < numbers.Count && numbers[i] == start - 1)
                start--;
            requests.Add(DeleteDimension(sheet.Id, "ROWS", start - 1, end));
        }
        await BatchAsync(requests, token, table);
    }

    /// <summary>Deletes a column, by its name in the header row.</summary>
    public async Task DeleteColumnAsync(string table, string column, CancellationToken token = default)
    {
        var head = await HeadAsync(table, token);
        var index = head.Column(column).Index;
        await BatchAsync([DeleteDimension(head.Sheet.Id, "COLUMNS", index, index + 1)], token, table);
    }

    /// <summary>Clears a sheet's rows, leaving how it's formatted.</summary>
    /// <param name="table">The sheet's name.</param>
    /// <param name="keepHeader">Whether the header row, and what's above it, stay.</param>
    /// <param name="token">A token to cancel the call.</param>
    public async Task ClearAsync(string table, bool keepHeader, CancellationToken token = default)
    {
        var sheet = await SheetAsync(table, token);
        if (keepHeader && sheet.Rows <= _header)
            return;
        await BatchAsync(
        [
            new JsonObject
            {
                ["updateCells"] = new JsonObject
                {
                    ["range"] = new JsonObject { ["sheetId"] = sheet.Id, ["startRowIndex"] = keepHeader ? _header : 0 },
                    ["fields"] = "userEnteredValue"
                }
            }
        ], token, table);
    }

    /// <summary>Adds a sheet, with its columns' names in the header row.</summary>
    /// <returns>The sheet.</returns>
    public async Task<Sheet> AddSheetAsync(string title, IReadOnlyList<string> columns, CancellationToken token = default)
    {
        var answer = await BatchAsync([new JsonObject { ["addSheet"] = new JsonObject { ["properties"] = new JsonObject { ["title"] = title } } }], token, title);
        var sheet = SheetOf((JsonObject)answer["replies"]![0]!["addSheet"]!["properties"]!);
        await BatchAsync(HeaderOf(sheet.Id, columns), token, title);
        return sheet;
    }

    /// <summary>Names the spreadsheet's first sheet, and writes its columns' names: for one just made.</summary>
    public async Task StartAsync(string? title, IReadOnlyList<string> columns, CancellationToken token = default)
    {
        var first = (await SheetsAsync(token))[0];
        var requests = HeaderOf(first.Id, columns);
        if (!string.IsNullOrWhiteSpace(title) && title != first.Title)
            requests.Insert(0, new JsonObject
            {
                ["updateSheetProperties"] = new JsonObject { ["properties"] = new JsonObject { ["sheetId"] = first.Id, ["title"] = title }, ["fields"] = "title" }
            });
        await BatchAsync(requests, token, title);
    }

    /// <summary>Deletes a sheet, with what's in it.</summary>
    public async Task DeleteSheetAsync(string table, CancellationToken token = default)
        => await BatchAsync([new JsonObject { ["deleteSheet"] = new JsonObject { ["sheetId"] = (await SheetAsync(table, token)).Id } }], token, table);

    private JsonArray HeaderOf(int sheet, IReadOnlyList<string> columns)
        => columns.Count == 0 ? [] :
        [
            new JsonObject
            {
                ["updateCells"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["sheetId"] = sheet, ["rowIndex"] = _header - 1, ["columnIndex"] = 0 },
                    ["rows"] = new JsonArray(new JsonObject { ["values"] = new JsonArray([.. columns.Select(c => (JsonNode)Cell(c, null, out _))]) }),
                    ["fields"] = "userEnteredValue"
                }
            }
        ];

    #region Columns and cells
    private sealed record Column(string Name, int Index, JsonObject? Format);

    private sealed record Head(Sheet Sheet, int HeaderRow, IReadOnlyList<Column> Columns)
    {
        public Column Column(string name) => Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new GearsException(GearsError.Validation, Columns.Count == 0 ? $"{Sheet.Title} has no column names in row {HeaderRow}."
                : $"{Sheet.Title} has no column {name}. It has {string.Join(", ", Columns.Select(c => c.Name))}.");
    }

    /// <summary>A sheet's columns, and how each is formatted.</summary>
    private async Task<Head> HeadAsync(string table, CancellationToken token)
    {
        var range = Uri.EscapeDataString($"{Quote(table)}!{_header}:{_header + FormatRows}");
        var answer = await GetAsync($"v4/spreadsheets/{_id}?ranges={range}&fields={Fields($"sheets(properties,data(rowData(values({CellFields}))))")}", token, table);
        var (sheet, json) = SheetsOf(answer).FirstOrDefault(s => string.Equals(s.Sheet.Title, table, StringComparison.OrdinalIgnoreCase));
        if (sheet is null)
            throw NoSheet(table);
        var rows = (json["data"]?[0]?["rowData"] as JsonArray ?? []).Select(r => r?["values"] as JsonArray ?? []).ToList();
        var names = TableSchema.Header(rows.Count == 0 ? [] : rows[0].Select(c => (object?)c?["formattedValue"]?.GetValue<string>()));
        return new Head(sheet, _header, [.. names.Select(n => new Column(n.Name, n.Index, FormatOf(rows.Skip(1), n.Index)))]);
    }

    /// <summary>How a column's numbers are formatted, as most of them are; a blank column's, as its first cell is.</summary>
    private static JsonObject? FormatOf(IEnumerable<JsonArray> rows, int index)
    {
        List<JsonNode> cells = [.. rows.Where(r => index < r.Count && r[index] is not null).Select(r => r[index]!)];
        List<JsonNode> numbers = [.. cells.Where(c => c["effectiveValue"]?["numberValue"] is not null)];
        var formats = (numbers.Count > 0 ? numbers : cells.Take(1)).Select(c => c["effectiveFormat"]?["numberFormat"] as JsonObject);
        return formats.GroupBy(f => f?.ToJsonString()).OrderByDescending(g => g.Count()).FirstOrDefault()?.First();
    }

    private static string? TypeOf(JsonObject? format) => format?["type"]?.GetValue<string>();

    private static bool IsDate(JsonObject? format) => TypeOf(format) is "DATE" or "TIME" or "DATE_TIME";

    /// <summary>A cell of a values call: a formula's error is no value.</summary>
    private static object? Read(JsonNode? cell, JsonObject? format)
    {
        if (cell is not JsonValue value)
            return null;
        if (value.TryGetValue<string>(out var text))
            return text.Length == 0 || text is "#N/A" or "#REF!" or "#VALUE!" or "#DIV/0!" or "#NAME?" or "#NUM!" or "#NULL!" or "#ERROR!" ? null : text;
        if (value.TryGetValue<bool>(out var flag))
            return flag;
        var number = value.GetValue<double>();
        return TypeOf(format) switch
        {
            "DATE" or "DATE_TIME" => TableValues.FromSerial(number) is { } date ? date : number,
            "TIME" => TimeSpan.FromMilliseconds(Math.Round(number * 86_400_000)),
            _ => value.TryGetValue<decimal>(out var exact) ? exact : number
        };
    }

    /// <summary>A cell as a write has it, with its column's format. Text is text: one that looks like a formula isn't run.</summary>
    private static JsonObject Cell(object? value, JsonObject? format, out bool empty)
    {
        var entered = TableValues.From(value) switch
        {
            null or "" => null,
            string text => new JsonObject { ["stringValue"] = text },
            bool flag => new JsonObject { ["boolValue"] = flag },
            DateTime date => new JsonObject { ["numberValue"] = TableValues.ToSerial(date) },
            TimeSpan time => new JsonObject { ["numberValue"] = time.TotalDays },
            decimal number => new JsonObject { ["numberValue"] = number },
            double number => new JsonObject { ["numberValue"] = number },
            var other => new JsonObject { ["stringValue"] = Convert.ToString(other, CultureInfo.InvariantCulture) }
        };
        empty = entered is null;
        var cell = new JsonObject();
        if (entered is not null)
            cell["userEnteredValue"] = entered;
        if (!IsDate(format))
            format = TableValues.From(value) switch
            {
                DateTime { TimeOfDay.Ticks: 0 } => new JsonObject { ["type"] = "DATE", ["pattern"] = "yyyy-mm-dd" },
                DateTime => new JsonObject { ["type"] = "DATE_TIME", ["pattern"] = "yyyy-mm-dd hh:mm:ss" },
                TimeSpan => new JsonObject { ["type"] = "TIME", ["pattern"] = "hh:mm:ss" },
                _ => format
            };
        if (format is not null)
            cell["userEnteredFormat"] = new JsonObject { ["numberFormat"] = format.DeepClone() };
        return cell;
    }

    private void Check(long row, string table)
    {
        if (row <= _header)
            throw new GearsException(GearsError.Validation, $"Row {row} of {table} isn't one of its rows: they start under row {_header}.");
    }

    /// <summary>A column's letters: A, Z, AA.</summary>
    internal static string Letter(int index)
    {
        var letters = "";
        for (var i = index + 1; i > 0; i = (i - 1) / 26)
            letters = (char)('A' + (i - 1) % 26) + letters;
        return letters;
    }

    private static string Quote(string table) => $"'{table.Replace("'", "''")}'";
    #endregion

    #region Requests
    private async Task<Sheet> SheetAsync(string table, CancellationToken token)
        => (await SheetsAsync(token)).FirstOrDefault(s => string.Equals(s.Title, table, StringComparison.OrdinalIgnoreCase)) ?? throw NoSheet(table);

    private static GoogleDriveException NoSheet(string table) => new(HttpStatusCode.NotFound, "notFound", $"The spreadsheet has no sheet {table}.");

    private static IEnumerable<(Sheet Sheet, JsonObject Json)> SheetsOf(JsonObject spreadsheet)
        => (spreadsheet["sheets"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(s => s["properties"]?["sheetType"]?.GetValue<string>() is null or "GRID")
            .Select(s => (SheetOf((JsonObject)s["properties"]!), s));

    private static Sheet SheetOf(JsonObject properties) => new(properties["sheetId"]?.GetValue<int>() ?? 0, properties["title"]!.GetValue<string>(),
        properties["gridProperties"]?["rowCount"]?.GetValue<int>() ?? 0, properties["gridProperties"]?["columnCount"]?.GetValue<int>() ?? 0,
        properties["gridProperties"]?["frozenRowCount"]?.GetValue<int>() ?? 0);

    private static JsonObject DeleteDimension(int sheet, string dimension, long start, long end) => new()
    {
        ["deleteDimension"] = new JsonObject
        {
            ["range"] = new JsonObject { ["sheetId"] = sheet, ["dimension"] = dimension, ["startIndex"] = start, ["endIndex"] = end }
        }
    };

    private static string Fields(string fields) => Uri.EscapeDataString(fields);

    /// <summary>Changes the spreadsheet: all the requests, in order, or none if Google refuses one.</summary>
    private async Task<JsonObject> BatchAsync(JsonArray requests, CancellationToken token, string? table)
        => requests.Count == 0 ? [] : await PostAsync($"v4/spreadsheets/{_id}:batchUpdate", new JsonObject { ["requests"] = requests }, token, table);

    private async Task<JsonObject> GetAsync(string address, CancellationToken token, string? table = null)
    {
        using var response = await _http.GetAsync(address, token);
        return await AnswerAsync(response, table, token);
    }

    private async Task<JsonObject> PostAsync(string address, JsonObject body, CancellationToken token, string? table)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        using var response = await _http.SendAsync(request, token);
        return await AnswerAsync(response, table, token);
    }

    private static async Task<JsonObject> AnswerAsync(HttpResponseMessage response, string? table, CancellationToken token)
    {
        try
        {
            await GoogleDriveClient.EnsureAsync(response, token, Service, "spreadsheet");
        }
        catch (GoogleDriveException e) when (table is not null && e.Status == HttpStatusCode.BadRequest && e.Message.Contains("Unable to parse range", StringComparison.Ordinal))
        {
            // Google's words for a range on a sheet there isn't.
            throw NoSheet(table);
        }
        return await response.Content.ReadFromJsonAsync<JsonObject>(token) ?? [];
    }
    #endregion

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();
}
