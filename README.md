# <img src="Logibooks.Alta.Service/Assets/Logibooks.Alta.Adapter.png" alt="Logibooks Alta Adapter" width="15"> Logibooks Alta Adapter

[![CI](https://github.com/logibooks/logibooks.alta/actions/workflows/ci.yml/badge.svg)](https://github.com/logibooks/logibooks.alta/actions/workflows/ci.yml)
[![Release](https://github.com/logibooks/logibooks.alta/actions/workflows/release.yml/badge.svg)](https://github.com/logibooks/logibooks.alta/actions/workflows/release.yml)

Logibooks Alta Adapter is a Windows application that monitors one or more Microsoft SQL Server databases and communicates with Logibooks Core over authenticated HTTPS.

## Runtime behavior

- The self-contained x64 adapter runs as the `LogibooksAltaAdapter` Windows service under `LocalService` or in a console under the current Windows account.
- Production SQL Server instances and databases remain external and are not installed or managed by the adapter.
- In development, run the adapter on Windows with SQL Server 2025 and Adminer in Docker Desktop's Linux containers.
- Quartz runs an initial cycle on enabled startup, then follows the configured cron and time zone. A running cycle causes overlapping firings to be skipped.
- With Core enabled, each cycle refreshes the CMR worklist and reads both Alta tables by `AVIANUM`. It resolves DEC numbers from `ExpressCargoDeclarationList.RegNum`, then `Docs.REGNUM`, and parses each numbered DEC's `Docs.BLOB` once by `DOCGID` / `Docs.GID` and document type. XML `HouseWaybillDetails_PrDocumentNumber` matches `IndPostList.Num` in the same CMR after Unicode whitespace trimming, with ordinal comparison preserving case and leading zeros. `REESTRGID` and `IndGid` do not define membership. Missing or unmatched numbers receive specific diagnostics; invalid or conflicting assignments stay pending without blocking other DECs. Unnumbered DECs skip XML and submission and log `parcel count unknown` once per due attempt.
- Initial and newly eligible DECs submit their existing XML members. IndPost rows are tracked by `DOCGID`; changes to `Num`, `REESTRGID`, `DECISION`, or `ALLWEIGHT` queue matching assignments. XML changes alone and idle reads do not submit fresh work. Acknowledgements and retry backoff are scoped by CMR, source DEC `DOCGID`, and parcel number, allowing the same parcel in multiple DECs. The monitoring baseline remains in memory.
- With Core disabled, enabled SQL targets receive a connectivity probe. Target concurrency is bounded in either mode.
- Transient GET failures receive up to three attempts with 1- and 2-second delays. An explicit HTTP `401` permits one fresh-login retry. A submission with an unknown outcome can be retried during a later eligible cycle.
- Configuration reload applies schedule changes without rebuilding the monitoring baseline. Changing the SQL source, Core URL, or Core account starts a fresh baseline for that scope.
- Alta sends one Core request with all ready, due assignments for each source declaration (`DOCGID`), without a size limit. It includes all goods lines in XML order, invoice-currency line totals, decisions and decision timestamps, payments, and weights. Source declarations that share a registration number each use their own request.
- Enable submissions after Core and the adapter support the array-based Alta batch contract.
- Logs identify database targets by configured name but sanitize connection strings, SQL passwords, Core passwords, and JWTs.

