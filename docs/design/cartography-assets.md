# Cartography assets

Related: [Asset specifications](asset-specs.md) · [Brand guide](brand-guide.md) · [Design tokens](tokens.json)

## Scope

This is the production contract for Veldrath’s static cartography kit in Wonderdraft. It covers ground and water textures, terrain stamps, settlement and travel symbols, seeded points of interest, paths, territory borders and map furniture. It does not define CSS sizes, a SvelteKit asset contract or application behaviour.

- **Tier 1:** 60 physical images. Produce them in the order below.
- **Tier 2:** 15 physical images. Add them without changing Tier 1 names or geometry.
- **Total:** 75 physical images. SVG masters, `.wonderdraft_symbols` metadata, the theme, proofs and seed aliases do not add to this count.
- **R / Z:** region / zone, in rendered map pixels at 100%. These are authoring targets, not CSS pixels. Nothing is animated.
- **Out of scope:** custom user brush masks, baked labels, coast paint and web delivery. A cartography symbol does not add, relocate or promote a settlement.

Repo-only references: `game-context/GAME.md` §§2 and 6, `docs/design/content/pool-matrix.md`, `docs/design/content/towns.md`, and `RealmEngine.Data/Seeders/ZoneLocationsSeeder.cs`. Use these to check meaning and coverage, not to infer new lore.

## Drawing and colour

Draw strictly top-down and orthographic, north up. Ridges are planform creases, trees are canopy shapes and buildings are footprints with roof seams. Follow the post-heroic setting: farm tracks and reused stone; show wear as missing material, not clean ornament. Do not invent gods or use magical glow to distinguish a symbol.

Interpret the brand’s upper-edge key as **0° azimuth clockwise from screen north** (right is 90°). Point incised or directional detail towards the top edge. Deliver albedo only: no baked highlights, shadows, glow, lighting gradients, edge blending, coast paint or neighbouring terrain colours. Do not mirror or rotate directional stamps, including during scatter. Preserve their centre. A theme can change tint, not the 12-o’clock key; Greymoor’s illustration exception does not apply to maps.

The palette is locked. A map is a light field inside a dark frame: sand ground, slate water, ink linework, and gold kept to the frame and furniture. Brand proportions are a composition reference, not a per-image quota. On the field, ink carries legibility — `background/bg-1` is 8.8:1 on sand and 4.7:1 on water — because `gold/gold` is 1.1:1 on sand and cannot separate from it. Red is optional for an emitted marker, off by default and absent from Tier 1. Do not add green, teal or other off-palette colours.

| Role | Locked tokens |
|---|---|
| Land | `map/map-sand` `#cbb27b`, `map/map-sand-shade` `#b49d68` |
| Water | `map/map-slate` `#6e8494`, `map/map-slate-deep` `#5f7486` |
| Sheet | `map/map-paper` `#f0e4c8` (label halo, cartouche title area) |
| Ink | `background/bg-1` `#14151f` (linework, glyph mass, map text) |
| Dark surround | `background/bg-deeper` `#080910`, `background/bg-0` `#0c0d13` (frame and brass setting) |
| Aged gold | `gold/gold-dark` `#a68a2e`, `gold/gold` `#c9a84c`, `gold/gold-light` `#d4b96a` (frame and furniture only) |
| Emissive only | `seal/seal-dark` `#8c2018`, `seal/seal` `#c0392b`, `ember/ember` `#cc4125` |

- **S — sampled stamp:** at most two solid source values, black and white, plus coverage alpha. Use Wonderdraft `sample_color` for terrain stamp slots only. Black is the ink; the light area takes the sampled ground colour, so the stamp reads as ink linework on whatever ground it sits on. If terrain disappears against a heavily brushed ground, paint an underlying terrain patch in the app with `map/map-paper` and resample; do not bake a compensating plate into the stamp. Keep that paint confined to terrain areas, not the background wash.
- **F — fixed sprite:** Wonderdraft `normal`; at most three exact opaque swatches per sprite. On the field, ink `background/bg-1` carries the mass and `map/map-paper` the incised detail; gold is not used, because it cannot separate from sand. The frame and furniture are the exception, drawn in `gold/gold` and `gold/gold-light` against `background/bg-deeper`. A regional theme may re-pair an annotation neutral only where it measures 4.5:1 or better on that region's land. Antialias with alpha, not stray RGB.
- **M — ribbon mask:** white RGB with alpha coverage; tint through the Path or Territory tool. This is not symbol `sample_color`. Use `background/bg-1` for roads, drove roads, trails and territory strokes, and `map/map-slate-deep` for the schematic river so it reads as water rather than as a second ink. Set territory fill opacity to zero on the proof so the border can be judged on its own.
- **T — tile:** fully opaque, seamless sRGB albedo, at most two exact palette swatches per tile. Use `map/map-sand` with `map/map-sand-shade` grain for land and `map/map-slate` with `map/map-slate-deep` ripples for water. Keep the secondary swatch under 15% of each tile. The theme tints in-app; neither tile draws the coast. Palette checks apply to exported opaque source pixels, not interpolated, tinted or antialiased map pixels.

## Technical table, packaging and formats

Source dimensions are W×H. Name patterns below are stems; install with `.png`. Use lower-case filenames, hyphens and no spaces: `<purpose>-<subject>[-<variant>][-<size>][@2x].<ext>` (asset specifications §5). Square size suffixes use W alone; rectangular suffixes use `WxH` with ASCII `x`. The local pack uses the unsuffixed density, not `@2x`.

| Group | Source px | Rendered map px | Alpha | Palette limit | Light direction | Anchor/origin | Name |
|---|---|---|---|---|---|---|---|
| Ground, water | 512×512 | 128 / 256 repeat | Opaque | T | None | Tile top-left | `ground-<subject>-512` |
| Mountains, hills, surface stamps | 256×256 | 32 / 64 | Straight | S | 0° detail only | Centre | `terrain-mountain-<subject>-<variant>-256`, `terrain-hill-<variant>-256`, `terrain-<subject>-<variant>-256` |
| Forest | 128×128 | 16 / 32 | Straight | S | 0° detail only | Centre | `terrain-forest-<subject>-<variant>-128` |
| Settlements | 128×128 | 16 / 32 | Straight | F | 0° detail only | Centre | `settlement-<tier>-128` |
| Travel | 128×128 | 16 / 32 | Straight | F | 0° detail only | Centre | `travel-<subject>-128` |
| Seed POI | 128×128 | 16 / 32 | Straight | F | 0° detail only | Centre | `poi-<glyph>-128` |
| Paths | 256×32 | 32×4 / 64×8 repeat | Straight | M | None | X seam, Y centreline | `path-<subject>-256x32` |
| Territory borders | 256×32 | 32×4 / 64×8 repeat | Straight | M | None | X seam, Y centreline | `border-<subject>-256x32` |
| Compass | 256×256 | 32 / 64 | Straight | F | North fixed | Centre | `furniture-compass-256` |
| Scale, cartouche | 512×128 | 64×16 / 128×32 | Straight | F | 0° detail only | Centre | `furniture-<subject>-512x128` |
| Native map frames | 512×512 | Map-wide; 8 / 16 inset target | Straight, clear aperture | Fixed F | 0° detail only | Map edge | `frame-<subject>-512` |

- **Discrete sprites:** non-interlaced, 8-bit/channel sRGB RGBA PNG, straight alpha. Leave at least `ceil(short side / 16)` transparent pixels at every edge: 8 px for 128 squares and 512×128 furniture; 16 px for 256 squares. Anchor at `(W/2,H/2)` with zero offsets.
- **Scale:** the canvas includes padding. At `.125 / .25` scale, 128 maps to 16 / 32 px and 256 to 32 / 64 px. Scale both axes uniformly. Square stamp masters have 8× the region resolution and 4× the zone resolution; at 200% zoom they still have 2× the zone display resolution.
- **Radius:** use 56 source px on 128 squares and 112 on 256 squares. At the specified scale these are 7 / 14 and 14 / 28 map px respectively. For the 512×128 scale and cartouche use 248 source px (the half-width less padding) and place individually, never by scatter. Radius is spacing/placement metadata, not brush size.
- **Ribbons:** repeat along X with no transparent seam margin. Keep at least the first and last four rows transparent, leaving the stroke centred on Y. Start the Path **Width** and Territory **Border Width** at 4 / 8 map px; the stated widths include transparent rows, so the ink will be narrower.
- **Frames:** the clear aperture begins 64 source px in from each edge. No external margin: the frame hugs the canvas. Set the Frame tool **Scale** to target an 8 / 16 map-px inset (start at `.125 / .25`, leave Tint white); verify the measured result on the 1024×768 smoke map rather than stretching the source.
- **File budgets:** 128 squares ≤32 KiB; 256 squares ≤96 KiB; ground and water ≤256 KiB each; ribbons ≤32 KiB each; cartouche, scale and frames ≤160 KiB each.
- **Masters:** prefer simple, hard-edged SVG with uncoloured geometry or recolourable mask classes. Rasterise at the exact canvas size. For painted textures keep truecolour PNG masters (PNG-24, with alpha where needed). No JPEG or interlacing.

## Ordered inventory

### 1. Ground and water — 2 Tier 1

- `ground-land-512.png`: quiet sand grain; no stone, no motif larger than the tile's own tooth. Put it in `textures/ground`.
- `ground-water-512.png`: short parallel ripples, not waves; pale slate that an ink coast line can sit on. Put it in `textures/water`.

### 2. Terrain — 16 Tier 1, 13 Tier 2

| Subject and set | Category | Tier / count | Visual brief |
|---|---|---|---|
| Mountain `sharp`, set `mountain-sharp` | `mountains` | Tier 1 / 3 | Thin, broken saw ridge |
| Mountain `worn`, set `mountain-worn` | `mountains` | Tier 2 / 3 | Rounded, bifurcated ridge |
| Mountain `drowned`, set `mountain-drowned` | `mountains` | Tier 2 / 3 | Ridge with two interrupted shelves; no baked blue |
| Hill, set `hills` | `mountains` | Tier 1 / 3 | Nested, low rounded creases |
| Forest `deciduous`, set `forest-deciduous` | `trees` | Tier 1 / 3 | Scalloped dome canopies |
| Forest `conifer`, set `forest-conifer` | `trees` | Tier 1 / 3 | Radial needle crowns |
| Forest `dead`, set `forest-dead` | `trees` | Tier 2 / 3 | Skeletal fork crowns |
| `marsh`, set `marsh` | `symbols` | Tier 1 / 2 | Broken reed fans |
| `farmland`, set `farmland` | `symbols` | Tier 1 / 2 | Scored field parcels |
| `cliff`, set `cliff` | `symbols` | Tier 2 / 2 | Stepped rim |
| `dune`, set `dune` | `symbols` | Tier 2 / 2 | Two crescent ridges |

- Mountains and hills: `01` single, `02` fork, `03` offset pair. Apply that arrangement to the subject’s own ridge or crease.
- Forests: `01` one crown, `02` pair, `03` three. Surface stamps: `01` single cluster, `02` split cluster. Keep separate surface sets so unrelated motifs do not cycle together. All terrain stamps use S.

### 3. Settlements and travel — 13 Tier 1

Put the five settlement tiers in `symbols/settlements`. Use only the five listed tier names.

| Tier | Silhouette |
|---|---|
| `hamlet` | One narrow block |
| `village` | Three joined asymmetric roofs with two notches |
| `town` | Open U of perimeter walls |
| `city` | Closed square with four square bastions |
| `seat-of-power` | Stepped diamond keep with four cardinal notches; no crown |

Put the eight travel subjects in `symbols/travel`. Do not bake roads or bridges into tiles.

| Subject | Silhouette |
|---|---|
| `ruins` | Broken L wall |
| `camp` | Tent triangle without guy ropes |
| `mine` | Dark adit cut into a stepped rock footprint |
| `tower` | Round keep with a north notch |
| `shrine` | Upright wedge plan with a plinth |
| `bridge` | Slab between two thick abutments |
| `ford` | Three separated stepping bars |
| `gate` | Two piers and a lintel strip, distinct from the bridge slab and abutments |

### 4. Seed POI — 20 Tier 1

Put the 20 `poi-<glyph>-128.png` files in `symbols/poi`. The seed crosswalk is the complete glyph inventory and subject brief. Its seven travel aliases point to existing files; do not make copies.

### 5. Paths, borders and furniture — 9 Tier 1, 2 Tier 2

| Slot | Subject | Tier | Visual brief |
|---|---|---|---|
| Path | `road` | 1 | Continuous stroke |
| Path | `drove-road` | 1 | Parallel rails |
| Path | `trail` | 1 | Segmented track |
| Path | `river` | 1 | Continuous wide channel with two edges and an interior differentiated by opacity |
| Territory border | `land` | 1 | Paired dashes |
| Territory border | `sea` | 2 | Broken dots |
| Symbol furniture | `compass` | 1 | Long point north, clipped west and east points; no letters |
| Symbol furniture | `scale` | 1 | Four equal divisions, no units |
| Symbol furniture | `cartouche` | 1 | Worn symmetrical metal corners, unlettered; centred transparent title area at least 60% of the canvas width |
| Native frame | `land` | 1 | Twin scribed rims with clipped corners |
| Native frame | `sea` | 2 | Paired shallow waves with salt nicks |

The `river` ribbon is a diagram accent, not native freshwater. Keep labels, distances and units as separate live text. Divide the measured distance from the first to last tick into four equal parts using the map’s declared distance per pixel. If no calibration is available, show the unlabelled scale on the scratch proof only; omit it from publication.

## Seed crosswalk

Look up the case-exact `(TypeKey, Slug)` pair, never `TypeKey` alone. The table lists 63 distinct pairs (33 `locations`, 17 `environments`, and 13 `dungeons`), plus five hidden-marker fixtures whose names are withheld. A dash means no mapping in that column. Share shapes by morphology, not invented display names. Traits and graph visibility remain game-owned. Never place dev fixtures on public maps or reveal hidden markers before the game does. A new seed row needs an explicit mapping or a reasoned fallback before publication.

| Glyph or existing file | Visual brief | `locations` | `environments` | `dungeons` |
|---|---|---|---|---|
| `square` | Four-sided open plaza, clipped corners | `crestfall-square`, `playground-square` | — | — |
| `market` | Twin stall awnings side by side | `aldenmere-marketplace`, `aurelian-market`, `caldera-market`, `cliff-road-market`, `playground-shop` | — | — |
| `inn` | Roofed rectangular yard with a circular hearth void | `ashbrand-lodge`, `grey-cup`, `hearthbound-inn`, `playground-tavern`, `saltcrow-inn` | — | — |
| `quarter` | Broken grid of three offset footprint blocks | `low-quarter` | — | — |
| `forge` | Broad anvil plan with square inset | `forge-quarter`, `playground-forge` | — | — |
| `hall` | Long rectangle, one stepped gable | `playground-npc-hall` | — | — |
| `harbour` | Angular quay with open water basin | `tolvaren-harbour` | — | — |
| `waymark` | Notched standing stone plan with a foot | `weathered-waypost` | `shifting-waymark` | — |
| `cairn` | Three off-axis overlapping stones | `moorstone-cairns` | `bone-hollow`, `bone-strand` | — |
| `road-node` | Two scored tracks splitting into a Y | — | `drove-road`, `wood-road` | — |
| `fields` | Three scored furrow blocks | — | `sunken-fields` | — |
| `grove` | Three crowns touching a central void | `strangled-oak` | `obsidian-grove`, `playground-grove` | — |
| `clearing` | Broken ring of low scrub | — | `old-clearing`, `playground-clearing` | — |
| `ridge` | One sawtooth ridge bar | `storm-watch-peak` | `ashveil-highlands` | — |
| `shore` | Two parallel bent shorelines | — | `wrack-shore` | — |
| `vents` | Ring of holes around a fractured slab | — | `vent-fields` | — |
| `battlefield` | Ragged trench zig with rubble nodes | `scorched-battlefield` | — | — |
| `descent` | Three thick inset steps | `maw-descent`, `pit-descent` | — | — |
| `chamber` | Angular open enclosure with a single pinch | — | `pyreling-den` | `ancestor-vault`, `collapsed-vault`, `deepest-chamber`, `fire-ancients-chamber`, `flooded-throne-room`, `flooded-workings`, `kaldreks-heart`, `relic-chamber`, `rootbound-cellars`, `tidal-grotto`, `tidelocked-vault` |
| `concealed` | Split lozenge with central negative notch | five hidden-marker fixtures, names withheld | — | — |
| `travel-camp-128.png` | Reuse camp | `first-light-camp` | `gull-rider-camp` | — |
| `travel-ruins-128.png` | Reuse ruins | `clifftop-ruins`, `sunken-estate` | — | `submerged-ruins` |
| `travel-ford-128.png` | Reuse ford | — | `fenland-crossing`, `mire-crossing` | — |
| `travel-gate-128.png` | Reuse gate | `deeps-entrance`, `drowned-threshold`, `halrow-threshold` | — | `playground-dungeon-gate` |
| `travel-shrine-128.png` | Reuse shrine | `ash-shrine` | — | — |
| `travel-tower-128.png` | Reuse tower | `ironhollow-keep` | — | — |
| `travel-bridge-128.png` | Reuse bridge | `lava-bridge` | — | — |

## Wonderdraft layout and install

Use **Menu > Open User Folder** to locate `user://`. Usual roots are Windows `%APPDATA%/Wonderdraft`, Linux `~/.local/share/Wonderdraft` and macOS `~/Library/Application Support/Wonderdraft`.

```text
<user>/
  assets/veldrath-cartography/
    sprites/
      mountains/{mountain-sharp,mountain-worn,mountain-drowned,hills}/
      trees/{forest-deciduous,forest-conifer,forest-dead}/
      symbols/{marsh,farmland,cliff,dune,settlements,travel,poi,furniture}/
    textures/
      ground/ground-land-512.png
      water/ground-water-512.png
      paths/path-{road,drove-road,trail,river}-256x32.png
      borders/border-{land,sea}-256x32.png
      frames/frame-{land,sea}-512.png
  themes/veldrath-cartography.wonderdraft_theme
```

Braces indicate separate folders or files. Create only the sets used by the delivered tier. Each sprite set holds direct PNG children and one `.wonderdraft_symbols` UTF-8 JSON file. Flat metadata uses `name` (display string), numeric `radius`, `offset_x`, `offset_y`, and `draw_mode` (`normal` or `sample_color`). For per-stem metadata, key the same fields by the stem without `.png`. Offsets are source pixels, positive right and down. A sampled colour is saved as `sample` per placement, not in the metadata.

Use flat metadata when the set shares radius and mode; use per-stem metadata in `furniture` so the square compass and wide symbols keep their own radii, for example:

```json
{
  "furniture-compass-256": {"name":"Compass","radius":112,"offset_x":0,"offset_y":0,"draw_mode":"normal"},
  "furniture-scale-512x128": {"name":"Scale","radius":248,"offset_x":0,"offset_y":0,"draw_mode":"normal"},
  "furniture-cartouche-512x128": {"name":"Cartouche","radius":248,"offset_x":0,"offset_y":0,"draw_mode":"normal"}
}
```

1. Install the pack, enable it in **Assets**, and save a scratch map. Read back the exact case-preserved pack ID `veldrath-cartography` in `included_packs` and extensionless `user://assets/veldrath-cartography/...` symbol references.
2. In the app, select the installed ground and water, set the default tints below, then use **Theme > Save As**. The `.wonderdraft_theme` is JSON; use the app-generated selections, not guessed path strings.
3. Bind paths in the **Paths** tool, territory strokes in **Regions**, and frames in **Overlay > Frame** (enable the frame there). Save and reopen. Record aperture and inset on a wide and a square map. Ground and water use the **Ground Texture** and **Water Texture** pickers on the Land settings panel.
4. Keep the pack ID and relative stems stable. If an existing map references a changed theme or pack ID, remap those references before handoff. Symbolic Terrain Brushes use the three sprite categories; custom Brush masks under `<user>/brushes/*.png` are separate and out of scope.

The inspected `/opt/Wonderdraft/Wonderdraft.pck` contained nine themes. Its built-in images use `.wonderdraft_image`; **user slots take `.png` on disk**. Keep the suffix on disk and omit it in map references. The exact save strings differ by slot:

| Saved field | Example custom reference | Built-in form |
|---|---|---|
| `symbols[].texture` | `user://assets/veldrath-cartography/sprites/symbols/settlements/settlement-village-128` | `res://sprites/<category>/<set>/<stem>` or `res://packs/<pack>/sprites/<category>/<set>/<stem>` |
| `paths[].style` | `user://assets/veldrath-cartography/textures/paths/path-road-256x32` | `res://textures/paths/<stem>` |
| `territories.territories[].style` | `user://assets/veldrath-cartography/textures/borders/border-land-256x32` | `res://textures/borders/<stem>` |
| `frame.texture` | `frame-land-512` | Bare stem, e.g. `celtic_dotted` |
| `theme.ground_texture` | `ground-land-512` | Bare stem, e.g. `Worn` |
| `theme.water_texture` | `ground-water-512` | Bare stem, e.g. `Worn` |

Use globally distinct stems for frame, ground and water to avoid picker collisions. The parser's frame resolver accepts built-ins only; select custom frames in Wonderdraft itself using their bare stems. A full `user://assets/.../frames/...` value did not render in the probe. `ground` is RGBA land paint; `water_tint` is clipped to water. Native freshwater is the R channel of `mask` over land, not a Path texture.

## Kit, theme and rights

- **Generic kit:** masks, silhouette SVGs, geometry, slot naming and placement rules. **Veldrath theme:** the `.wonderdraft_theme`, regional overrides, in-palette fixed PNG exports, furniture decoration and the seed crosswalk. Re-export from the same masks when switching themes; do not redraw.
- Use the Varenmark pair as the theme default and leave optional emitted red off. These palette-only pairs are authoring choices, not claims about seeded placement. They separate neighbours, not regions: the sand field is the base, and hand-painted biome wash carries a region's character inside it.

| Region | Land / water | Drawing reference |
|---|---|---|
| Varenmark | `map/map-sand` `#cbb27b` / `map/map-slate` `#6e8494` | Fields and drove roads |
| Greymoor | `map/map-sand-shade` `#b49d68` / `map/map-slate` `#6e8494` | Fog, fen and cairns; damp ground sits one step darker |
| Saltcliff | `map/map-sand` `#cbb27b` / `map/map-slate-deep` `#5f7486` | Tide and cliffs |
| Cinderplain | `map/map-sand-shade` `#b49d68` / `map/map-slate-deep` `#5f7486` | Ash and vents |
| Wound | No bespoke tint | No seeded zones |

- Changing the theme cannot retroactively tint fixed PNGs or persisted placement samples. Regenerate fixed exports or manually resample placements as applicable. The generic source split does not create an additional installed pack.
- Keep working originals, layered masks, recipes, raw output, generation records and proofs under `~/creative-assets/veldrath/2d/cartography/{kit,themes/veldrath,prompts,proofs}/`. The manifest records asset ID, consumer, dimensions, licence and source reference.
- Follow [asset specifications §8](asset-specs.md#8-rights-and-provenance): use original work or traceably generated work with clear redistribution rights. Prefer hand-authored SVG; texture generation is optional. Record model/version, exact prompt, seed or `unavailable`, and date outside the repo. Nothing with unclear rights ships. Do not bundle Wonderdraft art, borrowed imagery or new fonts. Use Cinzel for live text only if supplied through the existing approved licence.
- For any generation draft, start with the subject’s inventory brief and append: “Orthographic top-down, north up; [exact group canvas and margin]; [group palette and alpha class]; flat albedo, upper-edge incised detail only, no lighting, glow, coast paint, neighbouring terrain or text.” For tiles require both-axis seamless repeat; for ribbons require X-repeat and Y-centred stroke; for frames require the clear aperture and edge-hugging rim. Replace the bracketed fields before recording the prompt.
- Ship only purpose-bound redistributable exports and applicable geometric SVG masters. No pack files are served by the web app. A later approved web consumer follows asset specifications §§2–4: SVG for hard edges, WebP for textures, 250 KB for large art, ≤8 KB for a 64 px icon and appropriate 2× exports. This kit changes neither CSS nor DocFX assets.

## Acceptance

1. **Inventory and source coverage:** enumerate the delivered tier against its expected files (60 for Tier 1; 75 cumulative after Tier 2), names and slots. Check for duplicate alias files. Compare the case-exact seed pair set with source, including fixtures; report missing, extra and duplicate pairs by type. Verify no hidden or fixture-only authoring appears on the public proof map.
2. **File checks:** decode every PNG. Verify format, canvas, sRGB, bit depth, interlace, alpha, permitted opaque swatches, margins and byte budgets. Check the frame aperture, cartouche title opening and ribbon end rows. Read sprite metadata back and verify mode, radius and offsets. No baked letters, scale units or distances.
3. **Repeat and tint:** inspect each tile in a 2×2 repeat and each ribbon on straight runs and curves. At 100% export, measure a repeat from equal points in its motif and the width of the frame or ribbon across a straight span. Check targets within ±1 map px for frame inset and ribbon width and ±10% for repeat period where the tool exposes a control; report native limitations separately and do not resize source art to conceal them. Check seams, continuity and Path/Territory tint. Place fixed and sampled controls over two ground values, save and reopen, and check persisted samples. Draw a freshwater river on land with the Water tools on a copy, without adding a Path, to distinguish the native channel from the ribbon.
4. **Legibility:** capture region and zone proofs at 100% and 200%. Show every discrete PNG in an unlabelled black-on-white contact sheet at its own minimum rendered size: downsample alpha with area averaging, then threshold at ≥128. Require at least 2 px across each essential feature and 1 px in essential gaps at the minimum, not at a size below the table target. In a blind identification of the five settlement tiers at both scales, require 5/5 correct. Check directional stamps for drift, mirroring or rotation.
5. **Native install:** on a fresh user profile, install the pack and theme, and create synthetic proof maps (no actual game placements needed). Load each texture/style at least once and place at least one stamp from each delivered sprite set; the contact sheet covers all files. Save, reopen and resave. Read back pack IDs and saved references. Capture frame proofs on 1024×768 and 1024×1024 maps. Test a copy with the pack absent; record the missing-pack failure, then restore the pack and reopen. Report unsupported or unverified native behaviour rather than claiming coverage.
6. **Handoff:** include the manifest, licence and provenance records, theme, exports, build recipe and acceptance proofs. Record the Wonderdraft version and any measurement or slot that could not be verified.

## Appendix: reproducible symbol probe

The probe indexed the installed Wonderdraft 1.1.8 PCK using `wdmcp-spike` at `3515e1f98c3fece8b4175f3f47be1d38037b8d5f` (`src/wdmcp/assets/catalog.py`, `src/wdmcp/model/raster_spec.py`, `docs/format.md`). The parser decoded 128×128 RGBA controls and read radius 56, offsets `(0,0)` and the respective `normal` / `sample_color` modes. This diagnostic is not usable village art and does not belong in the pack or repository.

Run with Pillow in a scratch directory. Set `WD_USER_FOLDER` to an isolated Wonderdraft user root opened through the app.

```python
import json
import os
from pathlib import Path
from PIL import Image, ImageDraw

base = Path(os.environ["WD_USER_FOLDER"]) / "assets/cartography-probe/sprites/symbols"
for folder, mode, colours in (
    ("normal", "normal", ("#d4b96a", "#c9a84c")),
    ("sample-color", "sample_color", ("#ffffff", "#000000")),
):
    dest = base / folder
    dest.mkdir(parents=True, exist_ok=True)
    image = Image.new("RGBA", (128, 128))
    draw = ImageDraw.Draw(image)
    draw.rectangle((25, 40, 55, 88), fill=colours[0])
    draw.rectangle((72, 40, 102, 88), fill=colours[1])
    image.save(dest / "probe-village-128.png")
    meta = dict(name=mode, radius=56, offset_x=0, offset_y=0, draw_mode=mode)
    (dest / ".wonderdraft_symbols").write_text(json.dumps(meta) + "\n", encoding="utf-8")
```

Create a 1024×768 scratch map with a pale land patch and enable `cartography-probe` in Assets. Find the diagnostic symbol from the `normal` set, place it, save and reopen. Expect `user://assets/cartography-probe/sprites/symbols/normal/probe-village-128`; for the sampled control expect `user://assets/cartography-probe/sprites/symbols/sample-color/probe-village-128`. Both literals are extensionless.

For the equivalent parser setup, start with `MapDocument.new(1024,768)`, use `terrain.paint_land` for the rectangle `(170,170)`–`(850,620)`, then `place.add_symbol` at `(400,400)` with API scale multiplier `1.0`; put the sampled control at `(650,400)`. The resulting saved symbol scale is `(0.25,0.25)`, not `(1,1)`. Verify `included_packs` contains `cartography-probe`.

The native probe launched `/opt/Wonderdraft/Wonderdraft.x86_64 <probe-map>` under Openbox on isolated Xvfb with separate XDG app data. At 64% zoom, the native canvas showed two aged-gold bars on the left and pale/black bars on the right. The app resave retained both extensionless references and radius/offset; `sample` was null for the fixed symbol and RGBA for the sampled one. This does not establish an exact tint formula or native radius interpretation.

In the same isolated profile, the app rendered test PNGs in every texture slot. The native resave contained `probe-ground`, `probe-water` and `probe-frames` as bare stems, and kept `user://assets/cartography-probe/textures/paths/probe-paths` and `user://assets/cartography-probe/textures/borders/probe-borders` as extensionless style paths. The captured map showed a tinted path and territory stroke, custom land and water, both symbols and the selected frame. These test images verify loading, not the production seams, placement sizes or silhouette checks.
