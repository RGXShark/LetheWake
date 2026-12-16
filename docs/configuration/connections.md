# Configure connections

[LetheWake](../../README.md) · [简体中文](connections.zh-CN.md)

Choose **one** credential method per connection. Saving credentials on this computer requires no environment variables. For services running under another account, use environment variables or configure credentials under that account.

**If you see three `missing_secret_env` messages, the Web host is already running.** The sample names two sources and a destination but supplies no credentials. You can skip this step to explore the UI or run the offline test. For your first real sync, use test databases and a copy such as `configs/local.demo.json`.

## Set up a connection in the browser

1. Open the URL printed by the Web host on the machine running the Web host. Click **Manage connections** in the top right, or run **Test connections** and select **Configure connection** on a missing-credentials result. This editor requires local access and configuration editing to be enabled.
2. For the sample, edit `mes_oracle` or `wms_mysql`, then `Doris`. To try one source, configure just that source and the destination. The overview checks every configured connection, so unused examples may still report errors. Run only your chosen pipeline.
3. Select **Encrypted on this computer** and enter your actual settings and password. **Test connection** checks the draft without saving or syncing. Click **Save connection** and confirm. Reopen it with **Keep current credentials** to test the saved settings. Re-enter credentials to replace them. The stored password is never displayed.
4. Open your pipeline under **Pipelines** and inspect **Schema** and **Preview**. A successful connection test checks sign-in. Verify table reads, load permissions, partition replacement and view refresh separately.

| Connection | Example entries | What to verify |
| --- | --- | --- |
| Oracle | `oracle.example.com`, `1521`, `ORCLPDB1`, `mes_ro` | Enter the service name by default. Select **Use SID** only if your DBA provided a SID. Set the table owner `MES` in the pipeline. |
| MySQL | `mysql.example.com`, `3306`, `wms`, `wms_ro` | The database is the default when no schema is specified. Check the actual port. |
| Doris | Query host `fe.example.com`, query port `9030`, FE HTTP URL `http://fe.example.com:8030`, database `ods_mfg`, dedicated writer account | Replace the example IPs and user. Separate multiple FE URLs with commas. Confirm Stream Load can reach the BE nodes. Check `BeHttpEndpoints` when using direct BE connections. |

| Oracle | MySQL |
| :---: | :---: |
| [![Configure Oracle service name and account](../screenshots/en/connections.jpg)](../screenshots/en/connections.jpg) | [![Configure MySQL database and account](../screenshots/en/mysql.jpg)](../screenshots/en/mysql.jpg) |

Local storage writes a reference starting with `LETHEWAKE_LOCAL_` into `ConnectionStringEnv` or `PasswordEnv`. LetheWake resolves it from encrypted records in the running account's local application data directory. It leaves system environment variables unchanged. Use the same machine, OS account and configuration file for the Web host, CLI and daemon. Optionally set `LETHEWAKE_CREDENTIAL_HOME` to the same absolute path before starting each process. Protect that directory and its key. Never commit or share them. Reconfigure credentials when moving to a different account or machine. For containers, shared hosts or separate service accounts, consider environment variables supplied by your deployment.

## Use existing environment variables

The PowerShell example below assumes a built source checkout. With the portable build, set the same variables and run `.\Start-LetheWake.cmd` from that window instead of `dotnet run`.

The source variables contain **full connection strings**. The Doris variable contains **only the password**. Select **Use environment variables** and enter the variable name in the console. In Windows PowerShell 5.1, run the commands below from the repository root in the same terminal. Supply the real values at the prompts. Stop an existing Web host with `Ctrl+C` first. Skip the line for any unused source.

| Variable | Value format |
| --- | --- |
| `MES_ORACLE_CONN` | `User Id=mes_ro;Password=<password>;Data Source=oracle.example.com:1521/ORCLPDB1;` |
| `WMS_MYSQL_CONN` | `Server=mysql.example.com;Port=3306;Database=wms;User ID=wms_ro;Password=<password>;` |
| `DORIS_PASSWORD` | Doris account password only |

```powershell
$env:MES_ORACLE_CONN = (Get-Credential -UserName 'MES_ORACLE_CONN' -Message 'Paste the full Oracle connection string into the password field').GetNetworkCredential().Password
$env:WMS_MYSQL_CONN = (Get-Credential -UserName 'WMS_MYSQL_CONN' -Message 'Paste the full MySQL connection string into the password field').GetNetworkCredential().Password
$env:DORIS_PASSWORD = (Get-Credential -UserName 'DORIS_PASSWORD' -Message 'Enter the Doris password').GetNetworkCredential().Password
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

These values apply to the current PowerShell session and subsequently launched child processes. Configure other shells, Windows services and Linux daemons separately and restart them. See [Deployment](../operations/deployment.md) for a Linux environment file. Set the Doris query and HTTP addresses separately. Keep actual credentials out of issues, screenshots and version control.

[Credentials and rotation](../CONNECTIONS.md) · [First sync walkthrough](../getting-started/first-sync.md)
