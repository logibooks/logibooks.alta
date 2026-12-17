# <img src="Logibooks.Alta.Service/Assets/Logibooks.Alta.Adapter.png" alt="Logibooks Alta Adapter" width="15"> Logibooks Alta Adapter

[![CI](https://github.com/logibooks/logibooks.alta/actions/workflows/ci.yml/badge.svg)](https://github.com/logibooks/logibooks.alta/actions/workflows/ci.yml)
[![Release](https://github.com/logibooks/logibooks.alta/actions/workflows/release.yml/badge.svg)](https://github.com/logibooks/logibooks.alta/actions/workflows/release.yml)

Logibooks Alta Adapter is a Windows application that monitors one or more Microsoft SQL Server databases and communicates with Logibooks Core over authenticated HTTPS.

## Runtime behavior

- The self-contained x64 adapter runs as the `LogibooksAltaAdapter` Windows service under `LocalService` or in a console under the current Windows account.
- Production SQL Server instances and databases remain external and are not installed or managed by the adapter.
- In development, run the adapter on Windows with SQL Server 2025 and Adminer in Docker Desktop's Linux containers.
- Quartz runs an initial cycle on enabled startup, then follows the configured cron and time zone. A running cycle causes overlapping firings to be skipped.
- With Core enabled, each cycle refreshes the CMR worklist and reads ExpressCargoDeclarationList by AVIANUM, then each numbered DEC Docs.BLOB once by DOCGID / Docs.GID and DOCTYP ExpressCargoDeclaration. Registration numbers use the list RegNum with Docs.REGNUM fallback. Runtime polling needs no IndPostList access. XML HouseWaybillDetails_PrDocumentNumber defines membership after Unicode whitespace trimming and ordinal comparison preserving case and leading zeros. Unnumbered DECs skip XML and submission and log parcel count unknown per due attempt.
- DEC XML is authoritative. Shipment Design contains a code from 1 to 99, optionally followed by -description. Initial/new XML members and changes to decision code, timestamp or payments queue work. Goods, weight, labels, formatting and payment order alone do not queue work; due requests use all latest XML values. Acknowledgements/retries are scoped by CMR, source DEC DOCGID and parcel number, including overlapping DECs. Invalid or temporarily absent XML never sends stale data or erases acknowledged state. The monitoring baseline remains in memory; restart and ambiguous outcomes may replay history.
- With Core disabled, enabled SQL targets receive a connectivity probe. Target concurrency is bounded in either mode.
- Transient GET failures receive up to three attempts with 1- and 2-second delays. An explicit HTTP `401` permits one fresh-login retry. A submission with an unknown outcome can be retried during a later eligible cycle.
- Configuration reload applies schedule changes without rebuilding the monitoring baseline. Changing the SQL source, Core URL, or Core account starts a fresh baseline for that scope.
- Alta sends one Core request with all ready, due assignments for each source declaration (`DOCGID`), without a size limit. It includes all goods lines in XML order, invoice-currency line totals, decisions and decision timestamps, payments, and weights. Source declarations that share a registration number each use their own request.
- Enable submissions after Core and the adapter support the array-based Alta batch contract.
- Logs identify database targets by configured name but sanitize connection strings, SQL passwords, Core passwords, and JWTs.

## Configuration and logs

Windows Setup asks for a configuration file and an optional log folder. Accept the defaults to use `%ProgramData%\Logibooks\Alta\appsettings.json` for the service or `%LocalAppData%\Logibooks\Alta\appsettings.json` for the console. Setup preserves existing files, creates missing ones from the template, and remembers the choices for upgrades.

Use either option independently when launching the adapter or registering the service from an elevated shell.

```powershell
.\Logibooks.Alta.Adapter.exe --config "D:\Alta Data\settings.json" --log-dir "D:\Alta Logs"
.\Logibooks.Alta.Adapter.exe /Install --config "D:\Alta Data\settings.json" --log-dir "D:\Alta Logs"
```

`--config` overrides `LOGIBOOKS_ALTA_CONFIG_PATH`. The file must exist for a normal launch. `--log-dir` overrides `Logging:File:Directory` when file logging is enabled. Leave the log folder blank in Setup to use the configured folder, which defaults to `Logs` beside the configuration file. Relative command-line paths resolve from the working directory. `/Install` saves absolute paths for future service starts. Restart an already running service to apply changes.

For existing custom locations, give `LocalService` read access to the configuration file and folder. Allow it to create files in the log folder and modify and delete its own logs. Keep write access off the configuration file and any intervening folders. The adapter does not write to the Windows Event Log.

