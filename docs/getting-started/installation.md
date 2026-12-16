# Run the portable build

[LetheWake](../../README.md) · [简体中文](installation.zh-CN.md)

Download the Windows x64 ZIP or Linux x64 tarball from [GitHub Releases](https://github.com/RGXShark/LetheWake/releases/latest). Check its SHA-256 against `SHA256SUMS.txt` and extract the complete archive. The portable build includes .NET. The source ZIP from GitHub needs the SDK.

- **Windows** — Double-click `Start-LetheWake.cmd`. The launcher opens the browser after the local server is ready. Keep the window open.
- **Linux** — Run `./lethewake.sh` from the extracted folder and open the loopback URL printed in the terminal. Use a host with ICU, time zone data and standard system libraries.
- **Try the demo** — Preview five orders. Run and confirm the initial full sync. Append two orders, then run two incremental syncs. The ledger should show 5, 7 and 7 orders. Reset creates a fresh demo directory and leaves the previous one intact.
- **Create project** — Give the project a name, configure both connections, and choose a source and destination table. Use **List tables** to retrieve up to 500 names, or type a name. Check the schema, key, partition column and sample. For a new Doris table, review the generated SQL in **Schema** and explicitly confirm **Create missing table**. Existing tables are left in place. For custom distribution or replica settings, have the DBA apply the reviewed DDL separately.
- **Schedule** — After initialization, open the pipeline and choose the sync and inspection intervals. Starting the schedule runs an incremental sync immediately. Check the project's automatic repair settings first. Stop the schedule in the console before switching projects. Closing the browser tab leaves the host running. Press `Ctrl+C` in the terminal to stop the host and its managed daemon. For unattended startup use the service instructions below.

Use **Projects** to return to a saved project. Open a trusted existing configuration by passing its absolute path to the Windows launcher or `./lethewake.sh --config /absolute/path/project.json`. Review the [field guide](../CONNECTIONS.md) for credential rotation, host permissions, V1 migration, rollback and setup from source. See [START.md](../../deploy/START.md) for paths and commands.

For a source checkout, see [Build from source](../development/build.md).

Next steps · [First sync walkthrough](first-sync.md) · [Troubleshooting](../operations/troubleshooting.md)
