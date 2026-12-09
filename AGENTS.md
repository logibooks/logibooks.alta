# Logibooks Alta Adapter agent rules

## Copyright headers

Every C# source file must begin with this exact header followed by a blank line. Migration files are exempt.

```csharp
// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter
```

Use the same three lines with `#` comments in YAML and dotenv configuration files, including `.env.example` and generated `.env` files.

## Diagnostics

- When a warning, error, or deferral reports missing, invalid, or conflicting data, name the specific field, element, or record and include the relevant record identifier when available. Distinguish missing data from invalid data when the validation can tell them apart. Include the expected format or constraint when it helps locate or fix the problem. Keep secrets and raw payloads out of diagnostics.

## Alta polling

- Treat existing records in `ExpressCargoDeclarationList` as immutable. Discover eligible assignments on the initial snapshot and when a numbered DEC first appears. Queue changes to matching `IndPostList` rows and retain unresolved assignments for retries.
- Scope both tables by `AVIANUM`. Track IndPost rows by `DOCGID` and compare the assignment fields `Num`, `REESTRGID`, `DECISION`, and `ALLWEIGHT`.
- Resolve each DEC number from `ExpressCargoDeclarationList.RegNum`, then `Docs.REGNUM`. Read and parse XML for every numbered DEC by `DOCGID` / `Docs.GID` and `DOCTYP = ExpressCargoDeclaration`, once per successful SQL read. Skip XML for unnumbered DECs and log once per due attempt with database target, CMR, DOCGID, and `parcel count unknown`.
- Group due assignments by DEC `DOCGID` within each CMR. Parse each requested DEC XML once per successful SQL read and submit all ready assignments in one logical Core request for that DEC. Source DECs with the same registration number each use their own request.
- Match XML `HouseWaybillDetails_PrDocumentNumber` to `IndPostList.Num` within the same CMR, trimming Unicode whitespace and comparing ordinally. Preserve case, leading zeros, and internal characters. `REESTRGID` and `IndGid` never select or gate membership. Diagnose missing/unmatched numbers and defer invalid or conflicting assignments without blocking unrelated DECs.
- Track acknowledgements and retries by CMR + DEC DOCGID + parcel number. Multiple source DECs may contain the same parcel. Submit all ready, due assignments for one DOCGID in one logical request without a size limit. Reading unchanged XML or XML changes alone must not queue fresh submissions.
