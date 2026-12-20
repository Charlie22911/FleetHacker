# Command-line use

Run the executable with `--help` for the options. Use `--database PATH` to open a database, `--create-database PATH` to create one, and `--import-html SOURCE DESTINATION` to convert a final HTML database. Use `--open-evidence-package PATH` to open a protected package. Use `--verify-dependencies` to check startup, the isolated image decoder, and Windows cryptography.

For unattended scans, pass `--database PATH --scan-root ROOT` with the scan options shown in `--help`. Use `--database PATH --resume-scan latest` to resume using the stored scan options. The scan exit codes are `0` for clean completion, `1` for failure, `2` for cancellation, and `3` for completion with file errors. Wait for the process to exit before checking the result. See [password input for encrypted databases](Database-Protection.md#command-line-use).
