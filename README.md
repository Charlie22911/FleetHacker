# Media Compliance Reviewer

Media Compliance Reviewer is a portable Windows application for finding and reviewing images and videos in local folders and network shares. It saves decisions in a local database so recurring audits can focus on new, changed, or unresolved media. This works with manual review alone.

## Downloads

- [Windows beta ZIP](https://github.com/Charlie22911/FleetHacker/releases/download/v0.3.34-beta.2/Media-Compliance-Reviewer-Windows-Beta.zip) includes the application, Marqo model, hidden data companion and help files.
- [Developer ZIP](https://github.com/Charlie22911/FleetHacker/releases/download/v0.3.34-beta.2/Media-Compliance-Reviewer-Source-Beta.zip) includes the source, dependency source bundles and matching diagnostic symbols.

The [published beta](https://github.com/Charlie22911/FleetHacker/releases/tag/v0.3.34-beta.2) is unsigned. Use a copy of an existing database when evaluating it.

## Get started

1. On x64 Windows with .NET Framework 4.7.2 or later, extract the entire Windows ZIP and open **Media Compliance Reviewer.exe**. Keep the bundled files together. For updates, close the application before replacing its files and retain your databases and optional models.
2. Choose **Create database** or **Open database**. Keep the active database on a local drive. New databases require separate database and Supervisor passwords of at least 12 characters. Keep both passwords safe.
3. Select a folder, mapped drive or UNC share in the **Folder** field, then start a scan. Scans use the current Windows account's read access. Check the completion counts for skipped or unreadable files.
4. Open **To be reviewed**. Use List, Thumbnails or Quick Review to inspect media and save decisions. The application fingerprints complete files with SHA-256 and records each location. It keeps the saved review for unchanged items.

## Guides

| Task | Guide |
| --- | --- |
| Scan folders, browse media and save decisions | [Scan and review media](docs/Review-Workflow.md) |
| Protect databases, backups and Evidence | [Database and Supervisor protection](docs/Database-Protection.md) |
| Inspect saved file owners and dates | [Saved file properties](docs/File-Properties.md) |
| Retain a record when the original cannot be opened | [Historical Evidence](docs/Historical-Evidence.md) |
| Prioritize items with Marqo or Gemma | [AI draft review](docs/AI-Draft-Review.md) |
| Flag potential hidden data with the optional companion | [Hidden data analysis](steganography/README.md) |
| Run unattended scans | [Command-line use](docs/Command-Line.md) |

## Download Gemma for advanced AI review

For Gemma 4 E2B, download both pinned files and keep their original filenames beside **Media Compliance Reviewer.exe** on a local fixed drive. The files total about 3.4 GB. The application verifies them before loading.

- [Download `gemma-4-E2B-it-Q4_0.gguf` (language model, 2.84 GB)](https://huggingface.co/ggml-org/gemma-4-E2B-it-GGUF/resolve/6938c58e698502037401a5f19f6905f2fb2f7dee/gemma-4-E2B-it-Q4_0.gguf?download=true)
- [Download `mmproj-gemma-4-E2B-it-Q8_0.gguf` (vision projector, 557 MB)](https://huggingface.co/ggml-org/gemma-4-E2B-it-GGUF/resolve/6938c58e698502037401a5f19f6905f2fb2f7dee/mmproj-gemma-4-E2B-it-Q8_0.gguf?download=true)

## Build and contribute

See the [build guide](docs/Build.md) for dependencies, source layout and third-party notices. Use the [regression guide](tests/README.md) and [packaging guide](docs/Packaging.md) to verify and package a Windows build. The [deprecated HTML edition](browser/README.md) is preserved for reference.

Made by IT1 Charlie McPherson, IT1 Joshua Maulden, and IT2 Alexander Harris. Thanks to Jeremy Gerdes and the [Phoenix LAI contributors](https://github.com/fleethacker-data-crucible/phoenix-lai) for their work on local Gemma and Vulkan on Windows. [Phoenix LAI MIT license](https://github.com/fleethacker-data-crucible/phoenix-lai/blob/ca1b88a99bc5825c74d9ad8018422b1bc06df968/LICENSE).
