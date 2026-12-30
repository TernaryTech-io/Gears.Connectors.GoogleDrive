using System.Text.Json.Nodes;
using Gears.Connectors.GoogleDrive.Testing;
using Gears.Connectors.Testing;
using Gears.Automation;
using Gears.Data.Tables;
using Gears.Modeling.Import;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;

namespace Gears.Connectors.GoogleDrive.Tests;

/// <summary>Google Sheets as an External Data Source and as nodes, against the fake Google.</summary>
public class GoogleSheetsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A spreadsheet whose Orders sheet has text, numbers, dates and a currency.</summary>
    private static string Orders(DriveFixture fixture)
    {
        var id = fixture.Drive.AddSpreadsheet(FakeGoogleDrive.MyDriveRoot, "Sales", "Orders");
        fixture.Drive.Sheet(id)
            .Row("Order ID", "Customer", "Total", "Due", "Paid")
            .Row("A-1", "Acme", new FakeCell(1200.5, "CURRENCY", "\"$\"#,##0.00"), new FakeCell(46082d, "DATE", "m/d/yyyy"), true)
            .Row()
            .Row("A-2", "O'Neil", new FakeCell(30d, "CURRENCY", "\"$\"#,##0.00"), new FakeCell(46083d, "DATE", "m/d/yyyy"), false);
        return id;
    }

    private static ITableClient Open(DriveFixture fixture, string spreadsheet, int headerRow = 1)
        => new GoogleSheetsCapability().Open(new SpreadsheetLocation { Spreadsheet = spreadsheet, HeaderRow = headerRow }, fixture.Account, fixture.Services);

    #region Tables
    [Fact]
    public void TheConnector_HasADataSourceKind_ForEitherCredential()
    {
        var kind = GoogleDriveTests.Registry.DatabaseKind(GoogleDriveConnector.SheetsKind)!;

        Assert.True(kind.Capability.Api);
        Assert.Equal("Google Sheets", kind.Name);
        Assert.Equal("google-service-account,google-sign-in", kind.Credentials);
        Assert.Equal(GoogleDriveConnector.Spreadsheets, kind.Settings.Single(f => f.Name == "spreadsheet").Source);
    }

    [Fact]
    public async Task ASheet_IsRead_WithItsColumnsTypes_AndRowNumbers()
    {
        using var fixture = new DriveFixture();
        var client = Open(fixture, Orders(fixture));

        var data = await client.ReadAsync("Orders", Token);

        Assert.Equal(["Order ID", "Customer", "Total", "Due", "Paid"], data.Columns);
        Assert.Equal([2, 4], data.Rows.Select(r => r.Number));
        Assert.Equal(1200.5m, data.Rows[0]["Total"]);
        Assert.Equal(new DateTime(2026, 3, 1), data.Rows[0]["Due"]);
        Assert.Equal(false, data.Rows[1]["Paid"]);
        Assert.Equal([TableValueType.Text, TableValueType.Text, TableValueType.Decimal, TableValueType.Date, TableValueType.Boolean],
            TableSchema.Describe(data).Select(c => c.Type));
    }

    [Fact]
    public async Task ASheetsModels_AreMadeFromTheSheetsPicked()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        fixture.Drive.AddSheet(id, "Notes").Row("Note").Row("Call back");
        var client = Open(fixture, id);

        var tables = await client.ListAsync(Token);
        var models = await TableSchemaReader.ModelsAsync(client, [new SchemaTableName(null, "Orders")], [], Token);

        Assert.Equal(["Orders", "Notes"], tables.Select(t => t.Name));
        Assert.Equal("Order", Assert.Single(models.Models).Name);
    }

    [Fact]
    public async Task TheHeaderRow_CanBeLower_AndAFormulasErrorIsNoValue()
    {
        using var fixture = new DriveFixture();
        var id = fixture.Drive.AddSpreadsheet(FakeGoogleDrive.MyDriveRoot, "Report");
        fixture.Drive.Sheet(id).Row("Quarterly report").Row().Row("", "Region", "Total").Row("", "North", "#DIV/0!").Row("", "South", 7);

        var data = await Open(fixture, id, headerRow: 3).ReadAsync("Sheet1", Token);

        Assert.Equal(["Region", "Total"], data.Columns);
        Assert.Equal([4, 5], data.Rows.Select(r => r.Number));
        Assert.Null(data.Rows[0]["Total"]);
        Assert.Equal(7m, data.Rows[1]["Total"]);
    }

    [Fact]
    public async Task Rows_AreAdded_WithTheirColumnsFormats_AndTheirNumbersComeBack()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        var client = Open(fixture, id);

        var numbers = await client.AppendAsync("Orders",
        [
            new Dictionary<string, object?> { ["order id"] = "A-3", ["Due"] = new DateTime(2026, 3, 5), ["Customer"] = "=1+1" },
            new Dictionary<string, object?> { ["Order ID"] = "A-4", ["Total"] = 5m, ["Customer"] = null }
        ], Token);

        Assert.Equal([5, 6], numbers);
        var sheet = fixture.Drive.Sheet(id);
        // Text that looks like a formula is text, and the currency column stays one.
        Assert.Equal(["A-3", "=1+1", null, 46086d], sheet.Values[4]);
        Assert.Equal("CURRENCY", sheet.Rows[4][2].Type);
        Assert.Equal("m/d/yyyy", sheet.Rows[4][3].Pattern);
        Assert.Equal(["A-4", null, 5d], sheet.Values[5]);
    }

    [Fact]
    public async Task Cells_AreChanged_AndTheOthersStay()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        fixture.Drive.Sheet(id).Rows[3][1] = new FakeCell("O'Neil", "TEXT", "@");

        await Open(fixture, id).UpdateAsync("Orders", [new TableRow(4, new Dictionary<string, object?> { ["Total"] = 31m, ["Customer"] = null })], Token);

        var row = fixture.Drive.Sheet(id).Rows[3];
        Assert.Equal(["A-2", null, 31d, 46083d, false], row.Select(c => c.Value));
        Assert.Equal("CURRENCY", row[2].Type);
        Assert.Equal("TEXT", row[1].Type);
    }

    [Fact]
    public async Task Rows_AreDeleted_ByNumber_InOneRequest_EvenTheLastOnes()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        var sheet = fixture.Drive.Sheet(id);
        sheet.Row("A-3").Row("A-4");
        sheet.RowCount = 6;
        sheet.Frozen = 1;
        var client = Open(fixture, id);

        await client.DeleteAsync("Orders", [2, 5, 4], Token);
        var left = sheet.Values.Select(r => r.FirstOrDefault()).ToArray();
        await client.DeleteAsync("Orders", [2, 3], Token);

        Assert.Equal(["Order ID", null, "A-4"], left);
        Assert.Equal("Order ID", Assert.Single(sheet.Values)[0]);
        Assert.Equal(2, fixture.Drive.Requests.Count(r => r.EndsWith(":batchUpdate", StringComparison.Ordinal)));
        var header = await Assert.ThrowsAsync<GearsException>(() => client.DeleteAsync("Orders", [1], Token));
        Assert.Equal("Row 1 of Orders isn't one of its rows: they start under row 1.", header.Message);
    }

    [Fact]
    public async Task WhatIsntThere_IsSaidPlainly()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        var client = Open(fixture, id);

        var sheet = await Assert.ThrowsAsync<GoogleDriveException>(() => client.ReadAsync("Gone", Token));
        var column = await Assert.ThrowsAsync<GearsException>(() => client.AppendAsync("Orders", [new Dictionary<string, object?> { ["Nope"] = 1m }], Token));
        var spreadsheet = await Assert.ThrowsAsync<GoogleDriveException>(() => Open(fixture, "missing").ListAsync(Token));

        Assert.Equal("The spreadsheet has no sheet Gone.", sheet.Message);
        Assert.Equal("Orders has no column Nope. It has Order ID, Customer, Total, Due, Paid.", column.Message);
        Assert.StartsWith("Google Sheets has no such spreadsheet, or the credential can't see it", spreadsheet.Message);
    }

    [Theory]
    [InlineData("1AbC_d-9", "1AbC_d-9")]
    [InlineData(" https://docs.google.com/spreadsheets/d/1AbC_d-9/edit?gid=0#gid=0 ", "1AbC_d-9")]
    [InlineData("https://example.com/other", null)]
    [InlineData("", null)]
    public void ASpreadsheet_IsNamedByIdOrAddress(string text, string? id) => Assert.Equal(id, SheetsClient.IdOf(text));

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void AColumn_HasItsLetters(int index, string letters) => Assert.Equal(letters, SheetsClient.Letter(index));
    #endregion

    [Fact]
    public async Task ThePickers_ListSpreadsheetsOnEveryDrive_AndTheirSheets()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        fixture.Drive.AddSheet(id, "Notes");
        fixture.Drive.AddSpreadsheet(fixture.Drive.AddSharedDrive("Team"), "Budget");
        fixture.Drive.AddGoogleFile(FakeGoogleDrive.MyDriveRoot, "A document");

        var all = await new SpreadsheetOptions().ListAsync(new OptionsRequest(new JsonObject { ["credential"] = "drive" }), fixture.Services, Token);
        var sheets = await new SheetOptions().ListAsync(new OptionsRequest(new JsonObject { ["credential"] = "drive", ["spreadsheet"] = id }), fixture.Services, Token);
        var none = await new SheetOptions().ListAsync(new OptionsRequest(new JsonObject { ["credential"] = "drive", ["spreadsheet"] = "{{ made.id }}" }), fixture.Services, Token);

        Assert.Equal(["Budget", "Sales"], all.Items.Select(i => i.Label).Order());
        Assert.Equal(["Orders", "Notes"], sheets.Items.Select(i => i.Value));
        Assert.Empty(none.Items);
    }

    #region Nodes
    [Fact]
    public async Task TheNodes_GetAddChangeAndDeleteRows()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        var sheet = fixture.Drive.Sheet(id);
        var input = new WorkState();
        input.Set("who", "Acme");
        input.Set("amount", 99);

        var got = await ConnectorTestKit.RunNodeAsync<GetSheetRowsNode>(fixture.Services,
            new GetSheetRowsSettings { Credential = "drive", Spreadsheet = id, Sheet = "Orders", Where = [new() { Name = "customer", Value = "{{ who }}" }] }, input, Token);
        var added = await ConnectorTestKit.RunNodeAsync<AppendSheetRowNode>(fixture.Services, new AppendSheetRowSettings
        {
            Credential = "drive", Spreadsheet = id, Sheet = "Orders",
            Values = [new() { Name = "Order ID", Value = "007" }, new() { Name = "Total", Value = "{{ amount }}" }, new() { Name = "Due", Value = "2026-03-05" }]
        }, input, Token);
        var changed = await ConnectorTestKit.RunNodeAsync<UpdateSheetRowNode>(fixture.Services, new UpdateSheetRowSettings
        {
            Credential = "drive", Spreadsheet = id, Sheet = "Orders", Match = "Order ID", Values = [new() { Name = "Order ID", Value = "A-2" }, new() { Name = "Paid", Value = "true" }]
        }, input, Token);

        Assert.Equal("1 row from Orders.", got.Result.Message);
        var row = Assert.Single(got.State.Values["rows"]!.AsArray())!;
        Assert.Equal("""{"Order ID":"A-1","Customer":"Acme","Total":1200.5,"Due":"2026-03-01","Paid":true,"rowNumber":2}""", row.ToJsonString());
        Assert.Equal("Added 1 row to Orders.", added.Result.Message);
        Assert.Equal(["007", null, 99d, 46086d], sheet.Values[4]);
        Assert.Equal("1 row changed in Orders.", changed.Result.Message);
        Assert.Equal(true, sheet.Values[3][4]);

        var deleted = await ConnectorTestKit.RunNodeAsync<DeleteSheetRowsNode>(fixture.Services,
            new DeleteSheetRowsSettings { Credential = "drive", Spreadsheet = id, Sheet = "Orders", RowNumber = "{{ rows[0].rowNumber }}" }, got.State, Token);
        Assert.Equal("Deleted 1 row from Orders.", deleted.Result.Message);
        Assert.DoesNotContain(sheet.Values, r => r.Contains("A-1"));
    }

    [Fact]
    public async Task AppendOrUpdate_TakesAListOfRows_AndIgnoresWhatIsntAColumn()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);
        var input = new WorkState();
        input.Set("orders", JsonNode.Parse("""[{"Order ID":"a-2","Total":31,"Extra":"x","rowNumber":9},{"Order ID":"A-9","Total":1},{"Order ID":"A-9","Total":2}]"""));

        var run = await ConnectorTestKit.RunNodeAsync<UpsertSheetRowNode>(fixture.Services,
            new UpdateSheetRowSettings { Credential = "drive", Spreadsheet = id, Sheet = "Orders", Match = "Order ID", Rows = "orders" }, input, Token);

        Assert.Equal("1 row changed, 1 added in Orders.", run.Result.Message);
        var sheet = fixture.Drive.Sheet(id);
        Assert.Equal(["A-2", "O'Neil", 31d, 46083d, false], sheet.Values[3]);
        Assert.Equal(["A-9", null, 2d], sheet.Values[4]);
        Assert.Equal(5, sheet.Values.Length);
    }

    [Fact]
    public async Task TheNodes_MakeClearAndDeleteSpreadsheetsAndSheets()
    {
        using var fixture = new DriveFixture();
        var drive = fixture.Drive;

        var made = await ConnectorTestKit.RunNodeAsync<CreateSpreadsheetNode>(fixture.Services,
            new CreateSpreadsheetSettings { Credential = "drive", Name = "New", Sheet = "People", Columns = ["Name", "Age"] }, token: Token);
        var id = made.State.Values["spreadsheet"]!["id"]!.GetValue<string>();
        var sheet = await ConnectorTestKit.RunNodeAsync<CreateSheetNode>(fixture.Services,
            new CreateSheetSettings { Credential = "drive", Spreadsheet = "{{ spreadsheet.id }}", Name = "Log", Columns = ["What"] }, made.State, Token);
        var again = await ConnectorTestKit.RunNodeAsync<CreateSheetNode>(fixture.Services,
            new CreateSheetSettings { Credential = "drive", Spreadsheet = id, Name = "log" }, token: Token);
        Assert.Equal(["People", "Log"], drive.SheetNames(id));
        Assert.Equal(["Name", "Age"], drive.Sheet(id, "People").Values[0]);
        Assert.Equal(["What"], drive.Sheet(id, "Log").Values[0]);

        drive.Sheet(id, "People").Row("Pat", 40);
        await ConnectorTestKit.RunNodeAsync<DeleteSheetColumnNode>(fixture.Services,
            new DeleteSheetColumnSettings { Credential = "drive", Spreadsheet = id, Sheet = "People", Column = "age" }, token: Token);
        Assert.Equal(["Pat"], drive.Sheet(id, "People").Values[1]);
        await ConnectorTestKit.RunNodeAsync<ClearSheetNode>(fixture.Services,
            new ClearSheetSettings { Credential = "drive", Spreadsheet = id, Sheet = "People" }, token: Token);
        Assert.Equal([["Name"], [null]], drive.Sheet(id, "People").Values);
        await ConnectorTestKit.RunNodeAsync<DeleteSheetNode>(fixture.Services, new DeleteSheetSettings { Credential = "drive", Spreadsheet = id, Sheet = "Log" }, token: Token);
        Assert.Equal(["People"], drive.SheetNames(id));

        var document = drive.AddGoogleFile(FakeGoogleDrive.MyDriveRoot, "A document");
        var refused = await ConnectorTestKit.RunNodeAsync<DeleteSpreadsheetNode>(fixture.Services, new DeleteSpreadsheetSettings { Credential = "drive", Spreadsheet = document }, token: Token);
        var trashed = await ConnectorTestKit.RunNodeAsync<DeleteSpreadsheetNode>(fixture.Services, new DeleteSpreadsheetSettings { Credential = "drive", Spreadsheet = id }, token: Token);
        Assert.Equal("Made New.", made.Result.Message);
        Assert.Equal("Made Log.", sheet.Result.Message);
        Assert.Equal("log is there already.", again.Result.Message);
        Assert.Equal("A document isn't a Google spreadsheet, so it wasn't deleted.", refused.Result.Message);
        Assert.Equal("Moved New to the trash.", trashed.Result.Message);
        Assert.True(drive.File(id)!.Trashed);
    }

    [Fact]
    public async Task ANode_FailsOnWhatPeopleCanFix_AndDeletesNothingWithoutAValue()
    {
        using var fixture = new DriveFixture();
        var id = Orders(fixture);

        Task<NodeRun> Delete(DeleteSheetRowsSettings settings)
        {
            (settings.Credential, settings.Spreadsheet, settings.Sheet) = ("drive", id, "Orders");
            return ConnectorTestKit.RunNodeAsync<DeleteSheetRowsNode>(fixture.Services, settings, token: Token);
        }
        var nothing = await Delete(new());
        var missing = await Delete(new() { Where = [new() { Name = "Customer", Value = "{{ gone }}" }] });
        var column = await Delete(new() { Where = [new() { Name = "Nope", Value = "x" }] });
        var sheet = await ConnectorTestKit.RunNodeAsync<GetSheetRowsNode>(fixture.Services, new GetSheetRowsSettings { Credential = "drive", Spreadsheet = id, Sheet = "Gone" }, token: Token);

        Assert.Equal("Say which rows to delete: by a column's value, or by a row's number.", nothing.Result.Message);
        Assert.Equal("There's no value for Customer to match, so nothing was deleted.", missing.Result.Message);
        Assert.Equal("The table has no column Nope. It has Order ID, Customer, Total, Due, Paid.", column.Result.Message);
        Assert.Equal("The spreadsheet has no sheet Gone.", sheet.Result.Message);
        Assert.All([nothing, missing, column, sheet], r => Assert.Equal(NodeOutcome.Failure, r.Result.Outcome));
        Assert.Equal(4, fixture.Drive.Sheet(id).Rows.Count);
    }

    [Fact]
    public async Task AnExecuteStep_ReadsAndChangesNothing()
    {
        using var fixture = new DriveFixture(dryRun: true);
        var id = Orders(fixture);
        List<NamedValue> values = [new() { Name = "Order ID", Value = "A-1" }, new() { Name = "Total", Value = "1" }];

        var got = await ConnectorTestKit.RunNodeAsync<GetSheetRowsNode>(fixture.Services, new GetSheetRowsSettings { Credential = "drive", Spreadsheet = id, Sheet = "Orders", Limit = 1 }, token: Token);
        var added = await ConnectorTestKit.RunNodeAsync<AppendSheetRowNode>(fixture.Services, new AppendSheetRowSettings { Credential = "drive", Spreadsheet = id, Sheet = "Orders", Values = values }, token: Token);
        var upserted = await ConnectorTestKit.RunNodeAsync<UpsertSheetRowNode>(fixture.Services,
            new UpdateSheetRowSettings { Credential = "drive", Spreadsheet = id, Sheet = "Orders", Values = values, Match = "Order ID" }, token: Token);
        var deleted = await ConnectorTestKit.RunNodeAsync<DeleteSheetRowsNode>(fixture.Services,
            new DeleteSheetRowsSettings { Credential = "drive", Spreadsheet = id, Sheet = "Orders", Where = [values[0]] }, token: Token);

        Assert.Equal("1 row from Orders, of 2.", got.Result.Message);
        Assert.Equal("1 row would be added to Orders (an Execute step adds nothing).", added.Result.Message);
        Assert.Equal("1 row would be changed, 0 would be added in Orders (an Execute step changes nothing).", upserted.Result.Message);
        Assert.Equal("1 row would be deleted from Orders (an Execute step deletes nothing).", deleted.Result.Message);
        Assert.DoesNotContain(fixture.Drive.Requests, r => r.EndsWith(":batchUpdate", StringComparison.Ordinal));
    }
    #endregion
}
