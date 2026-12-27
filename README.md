# Gears.Connectors.GoogleDrive

Use My Drive, shared drives and folders as connected storage in Gears.

This is the Google Drive connector for Gears, a self-hosted low-code builder for data-driven applications.
Install it from **Administration › Settings › Connectors** in Gears.

> Early and actively evolving, so it may change. It targets `net10.0`.

## What it adds

- **Storage:** My Drive, a shared drive or a folder, with Drive's change feed.
- **Pickers:** choose drives and folders from a list.

## Credentials

Add one to the project's Vault:

| Credential | Description |
| --- | --- |
| **Google service account** | A Google Cloud service account's key. Add the account to a shared drive, share folders with it, or give it domain-wide delegation to act as a user. |
| **Google sign-in** | Someone signs in once, with Connect. Needs an OAuth client (a web application) from the Google Cloud console with Gears' callback as its redirect URI. |

## Pipeline nodes

| Node | Description |
| --- | --- |
| **Google Drive: Find files** | Finds files by name and type, newest first. |
| **Google Drive: Export as PDF** | Saves a PDF of a Google Doc, Sheet, Slides or Drawing. |
| **Google Drive: Share** | Shares a file or folder with someone, as a reader, commenter or writer. |
| **Google Drive: Create folder** | Makes a folder, unless there's one of that name already. |

## Building from source

```bash
dotnet build
dotnet test --project tests/Gears.Connectors.GoogleDrive.Tests
```

The tests use a fake service. To run them against the real one too, set `GEARS_GOOGLE_DRIVE`; the comments in `tests/` say what
it holds.

It's built on [Gears.Core](https://github.com/TernaryTech-io/Gears.Core), at the version `GearsCoreVersion` sets in
`Directory.Packages.props`. It calls Drive's REST API directly, with no Google SDK.

## License

[Mozilla Public License 2.0](https://github.com/TernaryTech-io/Gears.Connectors.GoogleDrive/blob/main/LICENSE). Dependencies keep their own licenses.
