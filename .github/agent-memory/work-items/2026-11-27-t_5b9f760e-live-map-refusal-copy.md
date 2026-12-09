---
kind: work-item
date: 2026-11-27
area: content
card: t_5b9f760e
pr: 346
title: "Live-map save refusal explains the author freeze"
---

[PR #346](https://git.kungraseri.cloud/Veldrath/Veldrath/pulls/346), merged into `development`, replaced the
refusal that told authors to have a reviewer deactivate the map, then edit, submit, and get approval.
That wording in the [original work-item note](2026-11-27-t_7f599514-live-map-save-refusal.md) is out of date.
[`LiveMapSaveRefusal` (`MapEditorService.cs:1016` at the merge)](https://git.kungraseri.cloud/Veldrath/Veldrath/src/commit/5d80d519d3fe7676e6654cb452c2307dd7d9f58c/Veldrath.Server/Features/Content/MapEditorService.cs#L1016)
still returns:

> Map '{mapId}' is live. Authors cannot save changes to live maps until map revisions are supported.

The original note’s [“Why the loop stops at deactivation” section](2026-11-27-t_7f599514-live-map-save-refusal.md#why-the-loop-stops-at-deactivation)
remains correct. As the [save comment (`MapEditorService.cs:244-248`)](https://git.kungraseri.cloud/Veldrath/Veldrath/src/commit/5d80d519d3fe7676e6654cb452c2307dd7d9f58c/Veldrath.Server/Features/Content/MapEditorService.cs#L244-L248)
and [XML remarks (`:1005-1012`)](https://git.kungraseri.cloud/Veldrath/Veldrath/src/commit/5d80d519d3fe7676e6654cb452c2307dd7d9f58c/Veldrath.Server/Features/Content/MapEditorService.cs#L1005-L1012)
explain, gameplay reads the stored graph of an active map, and `DeactivateAsync` refuses retirement while a node
still targets the map. Retirement does not grant write access even when it succeeds.

The interim decision in `/home/kung/workspace/veldrath-plans/security-remediation.md` §§4.2–4.3 was to keep author
saves frozen on live maps until revisions can publish an approved copy. The seed probe recorded in §4.2 found
that another map’s node referenced 22 of the 23 seeded maps. Only `zone:playground`, the dev sandbox, had no inbound reference
(see [`RealmEngine.Data/Seeders/MapGraphSeeder.cs` at the merge](https://git.kungraseri.cloud/Veldrath/Veldrath/src/commit/5d80d519d3fe7676e6654cb452c2307dd7d9f58c/RealmEngine.Data/Seeders/MapGraphSeeder.cs)).
