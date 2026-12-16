# Connections and project operations

**English** · [简体中文](CONNECTIONS.zh-CN.md) · [Database connection setup](configuration/connections.md)

## Launch and project layout

Open the portable launcher to create a V2 project, open one saved under the same workspace, or run the file demo. Windows uses `%LOCALAPPDATA%\LetheWake\Projects`. Linux uses `$XDG_DATA_HOME/LetheWake/Projects` or `~/.local/share/LetheWake/Projects`. Project names allow letters, numbers, spaces, hyphens and underscores. A name already in use cannot be overwritten. Demo reset allocates a new directory. Only a full sync followed by Append and an incremental sync writes all seven orders.

For an existing service, keep using its explicit `--config` and original working directory. The CLI and Web host must agree on the absolute configuration, SQLite, log and heartbeat paths. Relative V1 paths use the working directory. Relative V2 paths use the configuration directory. Only open trusted configurations and plugins.

From a source checkout, build the solution in Release first. Use PowerShell from the repository root for the local Web editor and scheduler. The packaged demo also needs the three locked sample plugins bundled by the distribution build.

```powershell
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --cli "$PWD/src/LetheWake.Host.Cli/bin/Release/net11.0/lethewake.dll" --urls http://127.0.0.1:5080
```

## Connection fields

Choose **Manage connections** from the toolbar or Config. Filter by name, purpose, or database type. Open an entry to see linked pipelines and views. **Credentials available** means the Web process can read the reference. **Test connection** performs an actual login and probe. Check schema access, Stream Load, partition and view privileges independently. Changes invalidate the draft result.

| Field | Purpose and example |
| --- | --- |
| Name and role | Stable connection alias. Use a source for reads and a destination for writes. V2 supports one built-in Doris connection. |
| Host and port | DNS name or IPv4 address. Oracle 1521, MySQL 3306, Doris query 9030 are common examples. |
| Service name / SID | Enter the Oracle service, e.g. `FREEPDB1`. Select SID only for an instance identifier, e.g. `FREE`. Choose the table owner separately in the pipeline. |
| Database and account | MySQL default database, or Doris target database. Use a dedicated account. Re-enter sign-in details to replace them. |
| Instance ID | Leave blank for address-based identity. If multiple aliases reach the same physical instance, assign the same stable ID. Never reuse an ID for an unrelated instance. |
| Timeouts and fetch | Query or Doris HTTP timeout in seconds. The editor accepts 1–3600. Oracle fetch size in bytes defaults to 4194304. |
| MySQL TLS and charset | The editor passes the TLS mode and character set to MySqlConnector. Use VerifyFull with a trusted certificate and matching host for verified TLS. Use a full connection string from an environment variable for extra driver settings. |
| FE HTTP and BE HTTP | Supply absolute URLs, separated by commas. Example FE port 8030 and BE port 8040. Direct BE mode requires BE endpoints. Check reachability from each host. |
| Compression and history | Choose None, Gzip or Zstd. Enable history reads only after configuring recording and permissions on Doris. |
| Table name | Use List tables for the first 500 names on supported connections. Type the name manually for larger catalogs or other connectors. List access is read-only. |
| DDL | Review the generated statement under Schema. The create action requires a separate confirmation, rechecks the definition and leaves existing tables unchanged. Review replica count and permissions with your DBA before using a single-node cluster. |

## Credentials, rotation and recovery

- Local storage uses AES-GCM. Each new reference is bound to the project, connection alias and purpose. Doris bindings also cover the destination settings. A Windows user key in CNG protects the local encryption key. Linux uses separate private key and record directories. The default base is local application data. Override it with an absolute `LETHEWAKE_CREDENTIAL_HOME`. You can provide an external 32-byte binary key using `LETHEWAKE_KEY_FILE` before starting all participating processes. On Linux use an owner-only regular file with no group or other permissions. Changing the key without re-binding credentials makes old records unreadable.
- The Web process, CLI and daemon need the same credential context. The console shows the Web version and last daemon report. An absent or different version cannot confirm the daemon has the same settings. Use `lethewake check --config <path>` as the service account. Watchdog needs notification settings only. Never send passwords in URLs, paste them into logs or check key material into Git.
- For containers or separate accounts, use environment variables supplied to each service. The graphical editor stores their names. It does not modify the OS environment. Restart affected processes after changing the environment. Reserve names beginning with `LETHEWAKE_LOCAL_` for the host.
- Choose **Keep current credentials** to retest or update non-sensitive connection parameters (such as host, port, timeout, TLS/charset, or FE endpoints) while keeping the stored password. To replace the password, switch **Credentials** to **Encrypted on this computer** (or **Use environment variables**), enter the new details, test and save. Check the mapping before resuming. Changing only the password preserves progress. **Disconnect local credentials** keeps the connection and removes the active local binding. Remove references and resolve any unfinished batches or pending work before deleting a connection. A V1 Doris target is part of the configuration and cannot be deleted independently.
- Retired records have a 30-day rollback window. Use the cleanup action under Credential status only after checking backups and stopping any older processes that may still depend on those references. Keep keys, ciphertext and configuration backups protected. Never copy a Windows credential profile to another account as a migration strategy.
- The local editor is limited to loopback. Do not publish a raw console port or forward it as a trusted local editor. `--disable-v2-edit` disables the new editor and management commands. Third-party plugins execute in process. Use only trusted packages with their declared credentials.

## Upgrade and rollback

Open the original file in its original working directory. Stop the daemon and other writers. Back up the program, configuration, keys and a consistent state database. Preview V2 migration. Review source and target keys, mapping hashes, positions and outstanding work. Resolve pending batches and replace legacy inline secrets first. The copy goes beside the existing file as `*.v2.json`. A pre-existing output blocks creation. The original service keeps using its original configuration until you explicitly restart it with the new path.

Review unsupported custom fields separately. The converter handles the configuration fields understood by this version. For rollback stop new writers, review remote changes, then follow [UPGRADE.md](../deploy/UPGRADE.md). Restoring local progress cannot reverse a committed remote write.

The managed schedule launches one CLI daemon per heartbeat lock, starts with an immediate incremental cycle and uses the configured inspection policy. A foreground schedule stops when the Web host exits. It is separate from a registered service. If a schedule fails to start, inspect the CLI log and check for another daemon before retrying.
