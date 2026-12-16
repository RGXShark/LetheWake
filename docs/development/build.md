# Build and test from source

[LetheWake](../../README.md) · [简体中文](build.zh-CN.md)

To run the packaged demo without the SDK, see [Installation](../getting-started/installation.md).

**You can explore the console and run a sample sync without a database.** The repository includes example pipelines for work orders and inventory transactions. The test below supplies its own data.

Start the Web host and open its URL in a browser. Opening `wwwroot/index.html` directly bypasses the APIs that serve pipeline settings and run history. You only need the .NET SDK and a browser for this walkthrough. Node.js is used later for the frontend tests.

**To use the console in English**, select **EN** in the top right. The sample configuration defaults to Chinese. You can also set `"Language": "en-US"` in your local copy to change the default.

### Windows

1. **Get the source.** Select **Code → Download ZIP** on GitHub and extract the archive, or use an existing Git checkout.
2. **Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).** Check [global.json](../../global.json) for the required version. Building from source requires the SDK even if you already have the runtime.
3. **Open PowerShell in the repository root.** In File Explorer, open the folder containing `README.md`, `LetheWake.slnx`, `configs`, and `src`. Type `powershell` in the address bar and press Enter. Run the commands below from this folder.
4. **Check the SDK and build the solution.** The first build usually needs internet access to restore dependencies. Wait for the build to finish with zero errors.

   ```powershell
   dotnet --version
   dotnet build LetheWake.slnx -c Release
   ```

5. **Make a local configuration file.** This copies the [sample configuration](../../configs/lethewake.sample.json) to `configs/local.demo.json` if the file does not already exist. The console saves edits to this copy.

   ```powershell
   if (-not (Test-Path -LiteralPath 'configs/local.demo.json')) {
       Copy-Item -LiteralPath 'configs/lethewake.sample.json' -Destination 'configs/local.demo.json'
   }
   ```

6. **Start the Web console.** Once the terminal displays the listening address, open <http://127.0.0.1:5080/>.

   ```powershell
   dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
   ```

Open **Pipelines**. With a fresh copy of the sample configuration, you should see `mes_work_order` and `wms_inventory_log`. Those names confirm that the console can read your configuration. No sync has run yet, so an empty history and **Daemon not connected** are expected.

**Keep the terminal open while using the console.** Press `Ctrl+C` to stop the service. To restart it later, repeat step 6 from the same folder. If you updated the source, rerun step 4 first.

### Linux

Install a .NET 11 SDK compatible with [global.json](../../global.json), open a terminal in the repository root, and run the following commands.

```bash
dotnet --version
dotnet build LetheWake.slnx -c Release
test -e configs/local.demo.json || cp configs/lethewake.sample.json configs/local.demo.json
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

Open <http://127.0.0.1:5080/> on the same machine. This address only accepts local connections. For a remote server, see [Deployment](../operations/deployment.md).

### Run your first sync without a database

Leave the console running. Open a second terminal in the repository root and run this test on Windows or Linux after building the solution.

```bash
dotnet test tests/LetheWake.Tests -c Release --no-build --filter "FullyQualifiedName~RunTableSyncAsync_FullAndIncremental"
```

**One passing test** means you ran both a full sync and an incremental sync. The [test](../../tests/LetheWake.Tests/SyncEngineServiceTests.cs) starts with five rows and a batch size of two, so the full sync writes three batches and triggers one materialized view refresh. The incremental run reads two changes and saves log sequence `99`.

The test uses the real sync engine, a temporary SQLite database, and simulated responses from the source and Doris. **The run uses its own state store, so it will not appear in your console history.** Open the [SVG library](http://127.0.0.1:5080/visuals.html) to see how the console displays partition differences and upstream dependencies with sample data.

### Set up with a coding assistant

If your coding assistant can read local files and run commands, open the project folder and give it the following prompt. The walkthrough needs no database credentials.

```text
Help me run LetheWake locally with the sample configuration in this repository.

Read docs/development/build.md and global.json, then check the current directory and .NET SDK version.
Build LetheWake.slnx in Release mode and start the Web console with a local copy of the sample configuration.
Keep any personal configuration files intact. Create a separate demo file if necessary.
Verify that the console lists the work order and inventory pipelines, then run the full and incremental sync test in this guide.
Do not connect to business databases or write to them. Give me the console URL, the test result, and instructions for stopping and restarting the service.
```

### Run the tests

The earlier sync example ran just one test. To check the whole project, run both commands from the repository root. Some .NET tests start a temporary HTTP server on your machine. The Web console tests require Node.js and run without installing any npm packages.

```bash
dotnet test LetheWake.slnx -c Release
node --test tests/web-console.test.mjs
```

To see what happens if the process exits abruptly after a write, look at the [process recovery tests](../../tests/LetheWake.Tests/ProcessRecoveryTests.cs). They terminate a dedicated child process at a specified step and restart it with the same SQLite state database. The test harness simulates the results of remote writes and refreshes.

## Local integration environment

The [local Docker Compose file](../../deploy/docker-compose.synthetic.yml) starts only the two database services. To try a real sync, you'll also need to create tables, load sample data, and adjust the connection addresses. The default host ports are `13306` for MySQL, `18030` for Doris FE HTTP, `18040` for BE HTTP, and `19030` for Doris queries.

```bash
docker compose -f deploy/docker-compose.synthetic.yml up -d
```

[Troubleshooting](../operations/troubleshooting.md)
