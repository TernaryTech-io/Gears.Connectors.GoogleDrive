# Gears.Connectors.GoogleDrive

Use My Drive, shared drives and folders as connected storage in Gears, and Google Sheets as External Data Sources.

This is the Google Drive connector for Gears, a self-hosted low-code builder for data-driven applications.
Install it from **Administration › Settings › Connectors** in Gears.

> Early and actively evolving, so it may change. It targets `net10.0`.

## What it adds

- **Storage:** My Drive, a shared drive or a folder, with Drive's change feed.
- **External Data Source:** a Google Sheets spreadsheet. Each sheet you pick becomes a model, read-only or not.
- **Pickers:** choose drives, folders, spreadsheets and sheets from a list.

## Credentials

Add one to the project's Vault:

| Credential | Description |
| --- | --- |
| **Google service account** | A Google Cloud service account's key. Add the account to a shared drive, share folders with it, or give it domain-wide delegation to act as a user. |
| **Google sign-in** | Someone signs in once, with Connect. Needs an OAuth client (a web application) from the Google Cloud console with Gears' callback as its redirect URI. |

For Google Sheets, turn on the **Google Sheets API** as well as the Google Drive API in the credential's Google Cloud project.
The scope both credentials ask for already covers it. A service account sees the spreadsheets shared with it.

## Google Sheets as a data source

One row of each sheet names its columns (the first row, unless you say otherwise), and the rows under it are the records. Dates,
numbers and check boxes are read as such, from how the cells are formatted.

- A column named like an id whose values are all different is the record's key. Without one, the row's number is, and that
  changes when rows above are inserted or deleted.
- Each save changes only the cells it's for, so formulas in other columns stay.
- A sheet is read whole, and kept for up to 10 seconds. Google allows 60 reads and 60 writes a minute for each user.

## Pipeline nodes

| Node | Description |
| --- | --- |
| **Google Drive: Find files** | Finds files by name and type, newest first. |
| **Google Drive: Export as PDF** | Saves a PDF of a Google Doc, Sheet, Slides or Drawing. |
| **Google Drive: Share** | Shares a file or folder with someone, as a reader, commenter or writer. |
| **Google Drive: Create folder** | Makes a folder, unless there's one of that name already. |
| **Google Sheets: Create spreadsheet** | Makes a spreadsheet, with a first sheet and its columns. |
| **Google Sheets: Delete spreadsheet** | Moves a spreadsheet to the trash, or deletes it for good. |
| **Google Sheets: Create sheet** | Adds a sheet with its columns, unless there's one of that name already. |
| **Google Sheets: Delete sheet** | Deletes a sheet, with what's in it. |
| **Google Sheets: Clear sheet** | Clears a sheet's rows, and keeps its columns' names. |
| **Google Sheets: Get rows** | Reads a sheet's rows, or those with some values. |
| **Google Sheets: Append row** | Adds a row, or a list of them, at the end. |
| **Google Sheets: Update row** | Changes the rows with the same value in a column. |
| **Google Sheets: Append or update row** | Changes the rows with the same value in a column, or adds one. |
| **Google Sheets: Delete rows** | Deletes rows by their values, or one by its number. |
| **Google Sheets: Delete column** | Deletes a column by its name. |

## Building from source

```bash
dotnet build
dotnet test --project tests/Gears.Connectors.GoogleDrive.Tests
```

The tests use a fake service. To run them against the real one too, set `GEARS_GOOGLE_DRIVE`; the comments in `tests/` say what
it holds.

It's built on [Gears.Core](https://github.com/TernaryTech-io/Gears.Core), at the version `GearsCoreVersion` sets in
`Directory.Packages.props`. It calls the Drive and Sheets REST APIs directly, with no Google SDK.

## License

[Mozilla Public License 2.0](https://github.com/TernaryTech-io/Gears.Connectors.GoogleDrive/blob/main/LICENSE). Dependencies keep their own licenses.
