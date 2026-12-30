using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;

namespace Gears.Connectors.GoogleDrive;

/// <summary>What the Google Sheets nodes on one spreadsheet have.</summary>
public abstract class SpreadsheetNodeSettings : DriveNodeSettings
{
    /// <summary>The spreadsheet.</summary>
    [Required, Display(Name = "Spreadsheet", Description = "One the credential sees, or its id or address."), Picks(SettingPicks.Option, Source = GoogleDriveConnector.Spreadsheets)]
    public string Spreadsheet { get; set; } = "";
}

/// <summary>What the Google Sheets nodes on one sheet have.</summary>
public abstract class SheetNodeSettings : SpreadsheetNodeSettings
{
    /// <summary>The sheet's name.</summary>
    [Required, Display(Name = "Sheet"), Picks(SettingPicks.Option, Source = GoogleDriveConnector.Sheets)]
    public string Sheet { get; set; } = "";
}

/// <summary>What the Google Sheets nodes on a sheet's rows have.</summary>
public abstract class SheetRowsSettings : SheetNodeSettings
{
    /// <summary>The row with the columns' names.</summary>
    [Range(1, 1000), Display(Name = "Header row", Description = "The row with the columns' names.")]
    public int HeaderRow { get; set; } = 1;
}

/// <summary>What the Google Sheets nodes share: the credential, and clients for the spreadsheet and for Drive.</summary>
public abstract class SheetsNode<TSettings>(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options)
    : TableNode<TSettings>(options) where TSettings : DriveNodeSettings, new()
{
    /// <summary>The node's credential.</summary>
    protected IGoogleCredentials Credential => credentials.Get<IGoogleCredentials>(Settings.Credential);

    /// <summary>A client for Drive, where spreadsheets are files.</summary>
    protected GoogleDriveClient Drive() => GoogleDriveClient.For(Credential, services);

    /// <summary>A client for a spreadsheet.</summary>
    protected SheetsClient Sheets(string spreadsheet, int headerRow = 1) => SheetsClient.For(Credential, spreadsheet, headerRow, services);

    /// <summary>The spreadsheet's id, from a setting with its id or address.</summary>
    /// <exception cref="TableActionException">It has neither.</exception>
    protected static string IdOf(NodeContext context, string spreadsheet)
        => SheetsClient.IdOf(Render(context, spreadsheet)) is { } id ? id
            : throw new TableActionException(Render(context, spreadsheet) is { Length: > 0 } text ? $"{text} isn't a spreadsheet's id or address." : "Pick a spreadsheet.");

    /// <summary>A sheet's name, from its setting.</summary>
    /// <exception cref="TableActionException">There's none.</exception>
    protected static string Named(NodeContext context, string sheet)
        => Render(context, sheet) is { Length: > 0 } name ? name : throw new TableActionException("Name a sheet.");

    /// <summary>The columns named in a setting.</summary>
    protected static List<string> Columns(NodeContext context, IEnumerable<string> names)
        => [.. names.Select(n => Render(context, n)).Where(n => n.Length > 0)];

    /// <inheritdoc/>
    protected override bool Refused(Exception e) => e is GoogleDriveException;
}

#region Spreadsheets
/// <summary>The Create spreadsheet node's settings.</summary>
public sealed class CreateSpreadsheetSettings : DriveNodeSettings
{
    /// <summary>The spreadsheet's name.</summary>
    [Required, Display(Name = "Name"), Picks(SettingPicks.Template)]
    public string Name { get; set; } = "";

    /// <summary>The folder it goes in.</summary>
    [Display(Name = "Folder id", Description = "The folder it goes in; empty for the top of My Drive. A service account usually needs a folder on a shared drive."), Picks(SettingPicks.Template)]
    public string? Folder { get; set; }

    /// <summary>Its first sheet's name.</summary>
    [Display(Name = "Sheet", Description = "Its first sheet's name; empty for Google's own."), Picks(SettingPicks.Template)]
    public string? Sheet { get; set; }

    /// <summary>The columns' names in the first sheet.</summary>
    [Display(Name = "Columns", Description = "The names of the first sheet's columns, in its first row."), Picks(SettingPicks.Names)]
    public List<string> Columns { get; set; } = [];

    /// <summary>The value the spreadsheet goes into.</summary>
    [Display(Name = "Into", Description = "The value with the spreadsheet's id, name and link.")]
    public string Into { get; set; } = "spreadsheet";
}

/// <summary>Makes a spreadsheet.</summary>
[NodeType("Google Sheets: Create spreadsheet", Key = "google-sheets.create-spreadsheet", Category = "Google Sheets",
    Description = "Makes a spreadsheet, with a first sheet and its columns.")]
public sealed class CreateSpreadsheetNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<CreateSpreadsheetSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var name = Render(context, Settings.Name);
        if (name.Length == 0)
            return Failure("Give the spreadsheet a name.");
        if (DryRun)
            return Success($"{name} would be made (an Execute step makes nothing).");
        using var drive = Drive();
        var file = await drive.CreateAsync(Render(context, Settings.Folder), name, SheetsClient.SpreadsheetType, context.Cancellation);
        // On the item before anything else can fail, so what was made is known.
        context.State.Set(Settings.Into, new JsonObject { ["id"] = file.Id, ["name"] = file.Name, ["webViewLink"] = file.WebViewLink });
        if (Render(context, Settings.Sheet) is var sheet && Columns(context, Settings.Columns) is var columns && (sheet.Length > 0 || columns.Count > 0))
        {
            using var client = Sheets(file.Id);
            await client.StartAsync(sheet, columns, context.Cancellation);
        }
        return Success($"Made {name}.");
    }
}

/// <summary>The Delete spreadsheet node's settings.</summary>
public sealed class DeleteSpreadsheetSettings : SpreadsheetNodeSettings
{
    /// <summary>Delete it for good instead of moving it to the trash.</summary>
    [Display(Name = "Delete for good", Description = "Delete it for good, instead of moving it to Drive's trash.")]
    public bool Permanently { get; set; }
}

/// <summary>Moves a spreadsheet to the trash, or deletes it for good.</summary>
[NodeType("Google Sheets: Delete spreadsheet", Key = "google-sheets.delete-spreadsheet", Category = "Google Sheets",
    Description = "Moves a spreadsheet to Drive's trash, or deletes it for good.")]
public sealed class DeleteSpreadsheetNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<DeleteSpreadsheetSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var id = IdOf(context, Settings.Spreadsheet);
        using var drive = Drive();
        var file = await drive.GetAsync(id, context.Cancellation);
        if (file is null || file.Trashed && !Settings.Permanently)
            return Success("It's gone already.");
        // An id can be any file's: this node deletes spreadsheets.
        if (file.MimeType != SheetsClient.SpreadsheetType)
            return Failure($"{file.Name} isn't a Google spreadsheet, so it wasn't deleted.");
        if (DryRun)
            return Success($"{file.Name} would be {(Settings.Permanently ? "deleted for good" : "moved to the trash")} (an Execute step deletes nothing).");
        if (Settings.Permanently)
            await drive.DeleteAsync(id, context.Cancellation);
        else
            await drive.UpdateAsync(id, new JsonObject { ["trashed"] = true }, token: context.Cancellation);
        return Success(Settings.Permanently ? $"Deleted {file.Name} for good." : $"Moved {file.Name} to the trash.");
    }
}
#endregion

#region Sheets
/// <summary>The Create sheet node's settings.</summary>
public sealed class CreateSheetSettings : SpreadsheetNodeSettings
{
    /// <summary>The sheet's name.</summary>
    [Required, Display(Name = "Name"), Picks(SettingPicks.Template)]
    public string Name { get; set; } = "";

    /// <summary>Its columns' names.</summary>
    [Display(Name = "Columns", Description = "Its columns' names, in its first row."), Picks(SettingPicks.Names)]
    public List<string> Columns { get; set; } = [];
}

/// <summary>Adds a sheet to a spreadsheet, unless there's one of that name.</summary>
[NodeType("Google Sheets: Create sheet", Key = "google-sheets.create-sheet", Category = "Google Sheets",
    Description = "Adds a sheet with its columns to a spreadsheet, unless there's one of that name already.")]
public sealed class CreateSheetNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<CreateSheetSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var name = Named(context, Settings.Name);
        using var client = Sheets(IdOf(context, Settings.Spreadsheet));
        if ((await client.SheetsAsync(context.Cancellation)).Any(s => string.Equals(s.Title, name, StringComparison.OrdinalIgnoreCase)))
            return Success($"{name} is there already.");
        if (DryRun)
            return Success($"{name} would be made (an Execute step makes nothing).");
        await client.AddSheetAsync(name, Columns(context, Settings.Columns), context.Cancellation);
        return Success($"Made {name}.");
    }
}

/// <summary>The Delete sheet node's settings.</summary>
public sealed class DeleteSheetSettings : SheetNodeSettings;

/// <summary>Deletes a sheet, with what's in it.</summary>
[NodeType("Google Sheets: Delete sheet", Key = "google-sheets.delete-sheet", Category = "Google Sheets",
    Description = "Deletes a sheet from a spreadsheet, with what's in it.")]
public sealed class DeleteSheetNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<DeleteSheetSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var name = Named(context, Settings.Sheet);
        if (DryRun)
            return Success($"{name} would be deleted (an Execute step deletes nothing).");
        using var client = Sheets(IdOf(context, Settings.Spreadsheet));
        await client.DeleteSheetAsync(name, context.Cancellation);
        return Success($"Deleted {name}.");
    }
}

/// <summary>The Clear sheet node's settings.</summary>
public sealed class ClearSheetSettings : SheetRowsSettings
{
    /// <summary>Whether the header row stays.</summary>
    [Display(Name = "Keep the header row")]
    public bool KeepHeader { get; set; } = true;
}

/// <summary>Clears a sheet's rows, leaving how it's formatted.</summary>
[NodeType("Google Sheets: Clear sheet", Key = "google-sheets.clear-sheet", Category = "Google Sheets",
    Description = "Clears a sheet's rows, leaving how it's formatted and, unless told otherwise, its columns' names.")]
public sealed class ClearSheetNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<ClearSheetSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var name = Named(context, Settings.Sheet);
        if (DryRun)
            return Success($"{name} would be cleared (an Execute step clears nothing).");
        using var client = Sheets(IdOf(context, Settings.Spreadsheet), Settings.HeaderRow);
        await client.ClearAsync(name, Settings.KeepHeader, context.Cancellation);
        return Success($"Cleared {name}.");
    }
}

/// <summary>The Delete column node's settings.</summary>
public sealed class DeleteSheetColumnSettings : SheetRowsSettings
{
    /// <summary>The column's name.</summary>
    [Required, Display(Name = "Column"), Picks(SettingPicks.Template)]
    public string Column { get; set; } = "";
}

/// <summary>Deletes a column from a sheet.</summary>
[NodeType("Google Sheets: Delete column", Key = "google-sheets.delete-column", Category = "Google Sheets",
    Description = "Deletes a column from a sheet, by its name in the header row.")]
public sealed class DeleteSheetColumnNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<DeleteSheetColumnSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var name = Named(context, Settings.Sheet);
        var column = Render(context, Settings.Column);
        if (column.Length == 0)
            return Failure("Name the column to delete.");
        if (DryRun)
            return Success($"{column} would be deleted from {name} (an Execute step deletes nothing).");
        using var client = Sheets(IdOf(context, Settings.Spreadsheet), Settings.HeaderRow);
        await client.DeleteColumnAsync(name, column, context.Cancellation);
        return Success($"Deleted {column} from {name}.");
    }
}
#endregion

#region Rows
/// <summary>The Get rows node's settings.</summary>
public sealed class GetSheetRowsSettings : SheetRowsSettings
{
    /// <summary>The values the rows' columns have.</summary>
    [Display(Name = "Where", Description = "Only rows with these values in these columns; none for every row."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Where { get; set; } = [];

    /// <summary>The most rows to get.</summary>
    [Range(1, 100_000), Display(Name = "At most")]
    public int Limit { get; set; } = 1000;

    /// <summary>The value the rows go into.</summary>
    [Display(Name = "Into", Description = "The value the list of rows goes into: each with its columns' values, and rowNumber.")]
    public string Into { get; set; } = "rows";
}

/// <summary>Reads a sheet's rows into a list on the item.</summary>
[NodeType("Google Sheets: Get rows", Key = "google-sheets.get-rows", Category = "Google Sheets",
    Description = "Reads a sheet's rows, or those with some values, into a list on the item.")]
public sealed class GetSheetRowsNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<GetSheetRowsSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        using var client = Sheets(IdOf(context, Settings.Spreadsheet), Settings.HeaderRow);
        return await GetRowsAsync(context, client, Named(context, Settings.Sheet), Settings.Where, Settings.Limit, Settings.Into);
    }
}

/// <summary>What the Google Sheets nodes that write rows have.</summary>
public abstract class WriteSheetRowsSettings : SheetRowsSettings
{
    /// <summary>The columns' values.</summary>
    [Display(Name = "Values", Description = "Each column's name and value, from text or {{ }}. With none, the item's own values go to the columns of their names."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Values { get; set; } = [];

    /// <summary>A list of rows on the item, instead of one row.</summary>
    [Display(Name = "Rows", Description = "To write many rows: the item's value with the list of them, each with its values by column. Values isn't used then."), Picks(SettingPicks.Template)]
    public string? Rows { get; set; }
}

/// <summary>The Append row node's settings.</summary>
public sealed class AppendSheetRowSettings : WriteSheetRowsSettings;

/// <summary>Adds rows at the end of a sheet.</summary>
[NodeType("Google Sheets: Append row", Key = "google-sheets.append-row", Category = "Google Sheets",
    Description = "Adds a row, or a list of them, at the end of a sheet.")]
public sealed class AppendSheetRowNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<AppendSheetRowSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var id = IdOf(context, Settings.Spreadsheet);
        using var client = Sheets(id, Settings.HeaderRow);
        return await AppendAsync(context, client, id, Named(context, Settings.Sheet), Rows(context, Settings.Rows, Settings.Values));
    }
}

/// <summary>The Update row and Append or update row nodes' settings.</summary>
public sealed class UpdateSheetRowSettings : WriteSheetRowsSettings
{
    /// <summary>The column to match rows by.</summary>
    [Required, Display(Name = "Match by", Description = "The column that says which rows to change: those with the same value there. The value is one of those written."), Picks(SettingPicks.Template)]
    public string Match { get; set; } = "";
}

/// <summary>Changes a sheet's rows that have a value in a column.</summary>
[NodeType("Google Sheets: Update row", Key = "google-sheets.update-row", Category = "Google Sheets",
    Description = "Changes the rows of a sheet that have the same value in a column. Columns not given stay as they are.")]
public sealed class UpdateSheetRowNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<UpdateSheetRowSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var id = IdOf(context, Settings.Spreadsheet);
        using var client = Sheets(id, Settings.HeaderRow);
        return await UpdateAsync(context, client, id, Named(context, Settings.Sheet), Rows(context, Settings.Rows, Settings.Values), Render(context, Settings.Match), append: false);
    }
}

/// <summary>Changes a sheet's rows that have a value in a column, or adds one when there's none.</summary>
[NodeType("Google Sheets: Append or update row", Key = "google-sheets.append-or-update-row", Category = "Google Sheets",
    Description = "Changes the rows of a sheet that have the same value in a column, or adds a row when none has it.")]
public sealed class UpsertSheetRowNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<UpdateSheetRowSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var id = IdOf(context, Settings.Spreadsheet);
        using var client = Sheets(id, Settings.HeaderRow);
        return await UpdateAsync(context, client, id, Named(context, Settings.Sheet), Rows(context, Settings.Rows, Settings.Values), Render(context, Settings.Match), append: true);
    }
}

/// <summary>The Delete rows node's settings.</summary>
public sealed class DeleteSheetRowsSettings : SheetRowsSettings
{
    /// <summary>The values the rows' columns have.</summary>
    [Display(Name = "Where", Description = "Delete the rows with these values in these columns."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Where { get; set; } = [];

    /// <summary>One row's number.</summary>
    [Display(Name = "Row number", Description = "Delete one row by its number in the sheet, as Get rows gives it: {{ row.rowNumber }}."), Picks(SettingPicks.Template)]
    public string? RowNumber { get; set; }
}

/// <summary>Deletes a sheet's rows, by their values or by number.</summary>
[NodeType("Google Sheets: Delete rows", Key = "google-sheets.delete-rows", Category = "Google Sheets",
    Description = "Deletes the rows of a sheet with some values, or one by its number. The rows below move up.")]
public sealed class DeleteSheetRowsNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SheetsNode<DeleteSheetRowsSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunTableAsync(NodeContext context)
    {
        var id = IdOf(context, Settings.Spreadsheet);
        using var client = Sheets(id, Settings.HeaderRow);
        return await DeleteAsync(context, client, id, Named(context, Settings.Sheet), Settings.Where, Render(context, Settings.RowNumber));
    }
}
#endregion
