# Build a plugin

[LetheWake](../../README.md) · [简体中文](plugins.zh-CN.md)

You can add a source, normalize status codes from different systems, or write to a new destination. Each of these steps has its own plugin interface. Oracle, MySQL, and Doris connectors ship with the host. **Existing configurations still work, and the first startup needs no plugin directory.**

## Install from the release

Install the .NET 11 SDK, download [LetheWake-plugin-sdk.zip](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-plugin-sdk.zip) and open PowerShell in the download directory. Use a fresh folder for each version. The archive contains the contracts, SDK, testing helpers and project templates.

```powershell
$work = Join-Path $PWD ('lethewake-dev-' + [guid]::NewGuid().ToString('N'))
$feed = Join-Path $work 'feed'
Expand-Archive -LiteralPath ./LetheWake-plugin-sdk.zip -DestinationPath $feed
Set-Location $work
$templates = Get-ChildItem -LiteralPath $feed -Filter 'LetheWake.Templates.*.nupkg'
dotnet new install $templates.FullName
dotnet new lethewake-source -n Example.Orders -o Example.Orders --no-update-check
dotnet build ./Example.Orders -c Release --source $feed
```

For the complete demo, keep `$work` and `$feed`. In section 2 of the [SDK guide](../plugins/SDK.md), set the environment variables and `$plugins`, then skip the template installation and source project creation steps. Section 1 is the alternative for building the packages from source. See the [sample configuration](../../samples/plugins/lethewake.v2.json).

| Template | Example | What it does |
| --- | --- | --- |
| `lethewake-source` | [Order file source](../../samples/plugins/Example.Orders/) | Reads orders from NDJSON one line at a time and keeps track of how much of the file it has processed. |
| `lethewake-transform` | [Status mapping](../../samples/plugins/Example.Status/) | Maps `N`, `P`, and `S` to `new`, `paid`, and `shipped`. |
| `lethewake-sink` | [Local ledger](../../samples/plugins/Example.Audit/) | Stores results by order ID and looks up the original batch receipt after an interruption. |

The first full sync writes five orders. Append two more and run an incremental sync. The ledger should now contain seven orders. Run it again without appending anything and the count should stay at seven. You can also configure this pipeline in the Web console and preview the transformed rows before running it.

**Operators must explicitly enable each plugin.** Record the package version and digest in the plugin lock file, then restart the host. Plugins share the host process, so load only trusted local packages. See [Plugin operations](../plugins/OPERATIONS.md) for migration, commands, compatibility, and rollback.
