# Map field palette

**Status: DRAFT** — approved when `docs/map-light-palette` merges.

## Decision

The cartography field inverts the UI ladder: light sheet, dark frame. Sand ground, slate water, ink
linework, gold confined to the frame and furniture. This replaces the dark field (`bg-0`…`bg-4`) that
`cartography-assets.md` specified, which made every map read as a night plate.

Recorded here because `tokens.json` is `locked`: a new colour token needs a human decision on the record.
The request was "the theme is a bit too dark … default ground should be closer to sandy/desert colour …
then we can manually brush other colours over that", answered as dark frame + light field, paper theme
becoming the default.

## Tokens added (`map` group)

| Token | Hex | Role |
|---|---|---|
| `--vds-map-paper` | `#F0E4C8` | Sheet tone, label halo, cartouche title area |
| `--vds-map-sand` | `#CBB27B` | Default land; the base a biome wash is painted over |
| `--vds-map-sand-shade` | `#B49D68` | Land grain, damp or ash-stained ground |
| `--vds-map-slate` | `#6E8494` | Default water |
| `--vds-map-slate-deep` | `#5F7486` | Water ripples, rivers, deep water |

Ink is not a new token: `--vds-bg-1` `#14151F` carries linework, glyph mass and map text.

## Measured contrast (WCAG 2.1, recomputed 2026-12-01)

| Foreground | Background | Ratio |
|---|---|---|
| Ink `#14151F` | Paper `#F0E4C8` | 14.38:1 |
| Ink `#14151F` | Sand `#CBB27B` | 8.81:1 |
| Ink `#14151F` | Sand shade `#B49D68` | 6.88:1 |
| Ink `#14151F` | Slate `#6E8494` | 4.66:1 |
| Ink `#14151F` | Slate deep `#5F7486` | 3.74:1 |
| Gold `#C9A84C` | Sand `#CBB27B` | 1.11:1 — fails; gold is not a field colour |
| Gold dark `#A68A2E` | Paper `#F0E4C8` | 2.64:1 — fails |
| Text muted `#A8A09A` | Sand `#CBB27B` | 1.25:1 — fails; not usable for map annotation |
| Text subtle `#6E6860` | Sand shade `#B49D68` | 2.09:1 — fails |

Land and water separate at 1.89:1 (`#CBB27B` against `#6E8494`), a 19.5-point CIE L\* gap; the ink
coast line, not the fill, carries the coastline.

The field is deliberately dull rather than bright: sand sits at CIE L\* 73.5 and slate at 54.0, both a step
below a clean paper map, so a hand-painted biome wash reads as a wash rather than as the map's own colour.
Tile grain is fine and dense — land carries 3,600 sub-5-px strokes at 9.5% coverage, water 700 thin ripples
at 5.0% — which gives tooth at 128 px repeat without turning the field into texture.

## What this changes

- `docs/design/tokens.json`, `docs/design-system.md` §3.15, `web/client/src/routes/theme.css` `:root`.
- `docs/design/cartography-assets.md`: palette table, the four alpha classes (S, F, M, T), the tile briefs
  and the region pair table.
- `docs/design/worldmap-overview.md` §"Colour: terrain description, not export values".
- The maps repository: `ground-land-512.png` and `ground-water-512.png` regenerated, the 33 F-class masters
  (settlements, travel, POI) recoloured to ink mass with paper incision, and
  `veldrath-cartography.wonderdraft_theme` rebuilt (coast, freshwater, ground and water pairs, path colour,
  symbol custom colours, label presets).

Inventory, geometry, names, anchors, radii and byte budgets are unchanged; Tier 1 stays at 60 images and
Tier 2 at 75 cumulative.

## Open

Furniture and frames (`group5`, `frame-sea-512`) keep brass on `bg-deeper`, which is correct on the frame
and weak on the field: `gold` is 1.30:1 on sand. Either the compass, scale and cartouche gain an ink
contour, or they stay on the frame and the cartouche panel only. Not decided here.
