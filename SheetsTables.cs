using System.ComponentModel.DataAnnotations;
using Gears.Data.Tables;
using Gears.Pipelines;

namespace Gears.Connectors.GoogleDrive;

/// <summary>Where a Google Sheets data source's tables are: a spreadsheet, and the row its sheets' columns are named in.</summary>
public sealed class SpreadsheetLocation
{
    /// <summary>The spreadsheet's id, or its address in the browser.</summary>
    [Required, Display(Name = "Spreadsheet", Description = "Each of its sheets can be a table. A service account sees the spreadsheets shared with it."),
     Picks(SettingPicks.Option, Source = GoogleDriveConnector.Spreadsheets)]
    public string Spreadsheet { get; set; } = "";

    /// <summary>The row with the columns' names, from 1.</summary>
    [Range(1, 1000), Display(Name = "Header row", Description = "The row with the columns' names, in every sheet used. The rows under it are the data.")]
    public int HeaderRow { get; set; } = 1;
}

/// <summary>A Google spreadsheet as an External Data Source: its sheets are its tables.</summary>
public sealed class GoogleSheetsCapability : TableCapability<SpreadsheetLocation, IGoogleCredentials>
{
    /// <inheritdoc/>
    public override string Kind => GoogleDriveConnector.SheetsKind;

    /// <inheritdoc/>
    public override string Name => "Google Sheets";

    /// <inheritdoc/>
    public override string? Description => "A spreadsheet's sheets as tables, with a service account or someone's sign-in.";

    /// <inheritdoc/>
    public override ITableClient Open(SpreadsheetLocation settings, IGoogleCredentials credentials, IServiceProvider services)
        => SheetsClient.For(credentials, settings.Spreadsheet, settings.HeaderRow, services);
}

/// <summary>The spreadsheets a credential sees, in My Drive, shared with it and on shared drives, the latest changed first.</summary>
public sealed class SpreadsheetOptions : IConnectorOptions
{
    /// <inheritdoc/>
    public string Key => GoogleDriveConnector.Spreadsheets;

    /// <inheritdoc/>
    public async Task<OptionsPage> ListAsync(OptionsRequest request, IServiceProvider services, CancellationToken token)
    {
        using var client = GoogleDriveClient.For(PickerCredentials.Of(request, services), services);
        var query = $"mimeType = '{SheetsClient.SpreadsheetType}' and trashed = false";
        if (!string.IsNullOrWhiteSpace(request.Filter))
            query += $" and name contains '{GoogleDriveClient.Escape(request.Filter.Trim())}'";
        var page = await client.ListAsync(query, null, request.Cursor, 200, "modifiedTime desc", token, allDrives: true);
        return new OptionsPage([.. page.Files.Select(f => new OptionItem(f.Id, f.Name, Describe(f)))], page.NextPageToken);
    }

    private static string? Describe(DriveFile file)
        => string.Join(", ", new[] { file.Owners?.FirstOrDefault()?.DisplayName, file.ModifiedTime is { } changed ? $"changed {changed:yyyy-MM-dd}" : null }
            .Where(p => !string.IsNullOrEmpty(p))) is { Length: > 0 } text ? text : null;
}

/// <summary>The sheets of the form's <c>spreadsheet</c>, by name.</summary>
public sealed class SheetOptions : IConnectorOptions
{
    /// <inheritdoc/>
    public string Key => GoogleDriveConnector.Sheets;

    /// <inheritdoc/>
    public async Task<OptionsPage> ListAsync(OptionsRequest request, IServiceProvider services, CancellationToken token)
    {
        // Until there's a spreadsheet, or when it's one an item names, there's nothing to list.
        if (SheetsClient.IdOf(request.Settings["spreadsheet"]?.GetValue<string>()) is not { } spreadsheet)
            return new OptionsPage([]);
        using var client = SheetsClient.For(PickerCredentials.Of(request, services), spreadsheet, 1, services);
        return new OptionsPage([.. (await client.SheetsAsync(token))
            .Where(s => string.IsNullOrWhiteSpace(request.Filter) || s.Title.Contains(request.Filter.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(s => new OptionItem(s.Title, s.Title))]);
    }
}
