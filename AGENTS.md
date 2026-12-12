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

- Use only `ExpressCargoDeclarationList` and `Docs` for runtime polling, scoped by the DEC list's `AVIANUM`. Runtime SQL access is read-only and must not require `IndPostList` access. Treat existing DEC list metadata as immutable.
- Resolve each DEC number from `ExpressCargoDeclarationList.RegNum`, then `Docs.REGNUM`. Read and parse XML for every numbered DEC by `DOCGID` / `Docs.GID` and `DOCTYP = ExpressCargoDeclaration`, once per successful SQL read. Skip XML for unnumbered DECs and log once per due attempt with database target, CMR, DOCGID, and `parcel count unknown`.
- Group due assignments by DEC `DOCGID` within each CMR. Parse each requested DEC XML once per successful SQL read and submit all ready assignments in one logical Core request for that DEC. Source DECs with the same registration number each use their own request.
- Discover parcel membership directly from XML `HouseWaybillDetails_PrDocumentNumber`, trimming Unicode whitespace and comparing ordinally. Preserve case, leading zeros, and internal characters. `REESTRGID` and `IndGid` never select membership; retain duplicate shipment validation. Defer missing, invalid or conflicting data without blocking unrelated parcels or DECs.
- Read decision codes from exactly one shipment `Design` element: ASCII digits representing 1..99, optionally followed by `-description`, with surrounding whitespace allowed. Missing/blank and invalid/multiple elements receive distinct diagnostics. Decision labels are not part of change detection.
- Queue initial/new XML members and changes to parsed decision code, emitted decision timestamp (including its written offset), or canonical payments. Goods, weight, formatting and payment ordering changes alone do not queue work; due submissions use all current XML values. Weight comes only from XML and is optional.
- Track observed versions, acknowledgements and retries by CMR + DEC DOCGID + parcel number. Multiple source DECs may contain the same parcel. Preserve state across invalid XML or temporarily absent members, never send stale cached values, and reset retry backoff for changed trigger values. An uncertain B followed by previously acknowledged A must submit current A. Retire state when its DEC or CMR leaves scope.
- Reconcile duplicate shipment timestamps independently of XML order: conflicting known instants defer; missing times or differing written days omit the timestamp; equal instants on one written day use the smallest offset. Unchanged parsed trigger values do not submit fresh work. There is no persistent baseline or exactly-once guarantee.

## Development replay

- DevTool may retain native IndPost imports and declaration links. `decide` selects members only from the selected DEC XML and changes its `Design`, `TaxBase_DecisionDate` and optional gross weight, without mirroring IndPost decisions or weights. Default decision time is captured once per command with the host's local offset; `--decision-at` supplies an explicit timestamp.
- Preserve the entire saved XML document, including unknown nodes, namespaces, whitespace, comments and processing instructions. Save consistent UTF-8 bytes and update only the selected `Docs.BLOB`, `DOCSIZE` and `MODDATE` atomically; an explicit semantic no-op must not update `MODDATE`. XML writes are restricted to marked development databases.
