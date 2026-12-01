# Veldrath — Worldmap Overview

*A cartographer's brief: world shape, regions, biomes, heightmaps and the seams between them.*

**Purpose.** This document turns the Veldrath repository's own data into a description of the world
that can be drawn. It is meant to be used *next to* Wonderdraft, not instead of it: every section
below is written so you can pick up the landmass brush, a biome fill, or a heightmap ramp and have a
defensible reason for where it goes.

---

## 1. What this is built from, and how much to trust it

Two of the four layers describe the world; the other two describe the map that is drawn of it. They are kept
separate because the map is a rendering, and a rendering can lie about distance.

| Layer | Source | What it is good for |
|---|---|---|
| **Canon prose** | `Veldrath.Server/Data/Seeders/WorldCanonText.cs` | The only authored description of each region and zone. Names, tone, sensory detail. |
| **Seeded world rows** | `Veldrath.Server/Data/Seeders/ApplicationDataSeeder.cs` | Region `Type` (the biome classification), level bands, zone kinds (town / wilderness / dungeon), settlement flags. |
| **Map graph** | `RealmEngine.Data/Seeders/MapGraphSeeder.cs`, derived from `ZoneLocationsSeeder.cs` and `ZoneLocationsConnectionSeeder.cs` | Which locations exist, which pairs a character can walk between, and which locations are the doors to another zone or to a region board. |
| **Historical map geometry** (not in this repo) | `veldrath-map-analysis/page_data.json`, `world_spec.json` | The hand-authored board layout the graph had before the derivation, and the region bounds it drew. Retained below only as placement hints, and labelled where it appears. |

**The graph is derived, not authored.** `MapGraphSeeder` no longer writes a node or an edge by hand. It reads
the active `ZoneLocation` rows and the traversable `ZoneLocationConnection` rows and derives one node per
active location (`zone:<zone>:location:<slug>`, hidden exactly when `Traits.IsHidden` is set), one `walk`
edge per location-to-location row, one door per destination a row names (`ToZoneId` opens a door onto that
zone's board, `ToRegionId` onto a region board), one marker per playable zone on its region's board, and one
home door per zone from `Zone.RegionId`.

On the checked-in seed that is **68 active locations, 18 zone markers, 4 region nodes and 57 doors** — 147
nodes and 198 edges in total. The 57 doors compose as **26 zone doors** (one per distinct destination zone a
row names), **six region doors on zone boards and six portal nodes on the region boards they cross to** (each
of the six cross-region rows puts a door on both ends of its border), and **19 home doors** (one per zone, from
`Zone.RegionId` — the dev sandbox included). The connection table holds **134 traversable rows**: 99 walks, 26
doors onto a zone and 9 onto a region (three of the nine name a zone's own region, whose door the column
already derives). Those rows produce 134 edges; the region boards' marker chains add 36, the six cross-region
rows put a further 12 border edges on the boards, and 16 zones get a home door with no row behind it. So a road
no row declares does not exist on the map, and a road this document asks the mapmaker to draw is either a row
or explicitly a proposal.

**The caveat.** The board layout is a **UI layout, not geography**. A zone board places its locations on one
ring around the zone node; a region board chains its zone markers in slug order, because a node may carry only
four cardinal edges. Those coordinates are useful as an ordering and useless as distance. Where this document
gives distances or areas, they are **proposals for the map**, chosen to match the prose, and marked as such.

**The historical caveat.** The graph used to be authored row by row and repaired at seed time: an arrival node
per zone, a four-point cross layout at roughly ±305 units with region entries at ±170, and repair passes that
stabilised arrival nodes and added missing reverse portals. That is history, kept in this document only where
it is labelled historical. The derived graph needs none of it — the zone's arrival location *is* the board's
entry. Note also that the seeder is bootstrap-only: a content database that already holds maps keeps the graph
it has until the data-only migration `20261129104011_RedriveMapGraphFromZoneLocations` re-derives it, so a
stale install can disagree with the counts above in exactly the way that migration corrects.

**The third caveat.** There is no biome system in the codebase. `Region.Type` is a five-value
classification (`Countryside`, `Highland`, `Coastal`, `Volcanic`, and a `Forest` value that no region
currently uses), and zones carry one of only three kinds. Everything finer than that — the actual
biome sets, the transitions, the heightmaps — is **derived in this document** from zone prose and
terrain logic. Treat those parts as a design proposal with strong grounding, not as canon.

### The world's own numbers

```
World        veldrath
Regions      4 (plus one dev-only sandbox zone parented to Varenmark)
Zones        18 playable + 1 dev
Locations    68 (55 playable + 13 in the dev sandbox)
Travel rows  134 (99 walks + 35 doors: 26 onto a zone, 9 onto a region)
Level range  0 – 30
```

| Region | Type | Level band | Starter? | Zone kinds |
|---|---|---|---|---|
| **Varenmark** | Countryside | 0 – 6 | **yes** | 1 town, 3 wilderness, 2 dungeon |
| **Greymoor** | Highland | 5 – 14 | no | 1 town, 2 wilderness, 1 dungeon |
| **Saltcliff** | Coastal | 10 – 20 | no | 1 town, 2 wilderness, 1 dungeon |
| **Cinderplain** | Volcanic | 18 – 30 | no | 1 town, 2 wilderness, 1 dungeon |

Read the level bands as a shape, because they are one: **0–6 → 5–14 → 10–20 → 18–30**, each band
overlapping the next by two to four levels. The overlaps are not sloppiness — they are the seams.
Levels 5–6, 10–14 and 18–20 are all zones where two regions' content is expected to coexist, which is
exactly where a border zone, a contested road, or a shared market belongs on the map.

### Colour: terrain description, not export values

Several sections below name a colour — "lowland green", "ash grey", "pale shallow", "orange fissures".
Read every one of them as **terrain description**: they say what the ground is made of, how it sits against
its neighbour, and in what order to paint, which is what a shape-first pass in Wonderdraft needs. None of
them is an export instruction and none of them adds a colour to the palette.

The production palette belongs to [`cartography-assets.md`](cartography-assets.md), which is the authority
for every asset this map is built from, and its rules apply here unchanged: the palette is locked; a map is a
light field inside a dark frame, with sand ground, slate water and ink linework; gold is kept to the frame and
furniture; there is no green, teal or other off-palette colour; red is an optional emitted marker and off by
default; and each region's land and water pair is fixed by that spec's theme table — Varenmark
`map/map-sand` / `map/map-slate`, Greymoor `map/map-sand-shade` / `map/map-slate`, Saltcliff `map/map-sand` /
`map/map-slate-deep`, Cinderplain `map/map-sand-shade` / `map/map-slate-deep`. So a recipe's "base fill" is
that region's pair — the sand every map starts as — and the words around it say what to brush over that base
and where. Draw the kit's terrain stamps, travel symbols and path ribbons in that locked palette; do not
recolour them to match a sentence here.

---

## 2. The shape of the world

### 2.1 Landmass

Veldrath is **one main continent**, not an archipelago. The canon never describes a second landmass,
a crossing, or a far shore; every region is written as a place you walk *to*. The continent is
roughly **crescent-shaped**, and the crescent is the single most useful fact for drawing it:

```
                        ┌──────────────────────────────┐
                        │        THE OPEN SEA          │
                        │                              │
       ┌────────────────┴───────┐        ┌─────────────┴──────────┐
       │      VARENMARK         │        │      SALTCLIFF         │
       │   lowland countryside  │        │   cliff coast, port    │
       │   fields · wood · bog  │        │   flats · drowned city │
       └───────────┬────────────┘        └──────────────┬─────────┘
                   │                                    │
                   │      ┌─────────────────────┐        │
                   └──────┤      GREYMOOR       ├────────┘
                          │  central high moor  │
                          │  burial country     │
                          └──────────┬──────────┘
                                     │
                          ┌──────────┴──────────┐
                          │     CINDERPLAIN     │
                          │   volcanic upland   │
                          │   caldera · vents   │
                          └─────────────────────┘
                                     │
                              (world edge, south)
```

Three things follow from this arrangement, and all three come from data rather than taste:

**Greymoor touches every other region; no other pair touches.** The seeded `RegionConnections` are
exactly six directed rows making three undirected links: `varenmark ↔ greymoor`,
`greymoor ↔ saltcliff`, `greymoor ↔ cinderplain`. There is **no** Varenmark–Saltcliff link and **no**
Varenmark–Cinderplain link. Greymoor is not "a region on the way somewhere" — it is the **hub of the
continent**, and the map has to show that physically: the moor massif must be the thing that stands
between the lowlands and the sea, and between the lowlands and the fire.

**Varenmark and Saltcliff are separated by something you cannot walk across.** Since they are both
reachable from the hub but not from each other, the space between them on the map cannot be open
ground. Two features do the separating, and the prose supports both:

- **The eastern shoulder of the moor** — a high, fog-bound ridge running north-east from Greymoor
  toward the coast, too steep and too boggy to cross except on the one road.
- **An inland reach of the sea** — a deep, storm-fed arm of water cutting in from the north-east,
  opening out at Tolvaren's harbour and narrowing to a drowned channel where the Sunken Name lies.
  This is the single best map feature on the whole continent: it explains why a port city sits at the
  north end of a cliff coast, why a *drowned* city sits beneath it, and why the only overland route
  between the two halves of the north is a moorland road.

**The sea lies north and east.** Saltcliff is the only coastal region, and its zones are all
sea-derived — mudflats, clifftops, harbour, drowned ruin. Nothing in canon describes a west or south
coast. So: **open water wraps the north, north-west and east**; the land runs out southward and
westward into country the game never visits (see §11).

### 2.2 Proposed working scale

Canon gives no distances. For drawing purposes:

| Feature | Suggested extent |
|---|---|
| Continent, long axis (NW to S) | ~260–300 km |
| A single region | ~55–75 km across |
| A single zone | ~8–15 km across — a day's walk, a long ride |
| Travel between adjacent zone hubs | 3–6 hours on foot |
| One Wonderdraft map | 4096 × 4096 px, ≈ 70 m per pixel at 290 km |

The zone count per region (4–6) wants zones the size of a *valley* or a *moor*, not a county. Draw
each zone as a distinct landform, and let biome blending happen in the 2–4 km between them.

### 2.3 The progression shape

The level bands do not run in a line. They run in a **horseshoe**: lowland (NW) → moor (centre) →
coast (NE) → fire (S). A player starts in the west, walks east and up onto the moor, comes down out of
the fog onto the cliffs, then turns south and comes back down the far side of the continent into the
ash.

For the map this matters twice over. First, the **west→east half of the horseshoe must feel like
climbing** — you should be able to see the moor rising long before you reach it. Second, the
**southward leg must feel like a descent into heat that never quite becomes a descent in elevation** —
Cinderplain is *upland*, not a lowland basin. The continent's high ground is a diagonal band from the
moor through the southern ash country, and the low ground is a diagonal band along the north-west coast.

---

## 3. The heightmap: one story, told vertically

This is the part the repository can support best, because every zone's prose implies an elevation and
a drainage. Assembled together they give a coherent vertical world.

### 3.1 The regional stack

```
        ELEVATION AXIS — not north-south order
  ~250 m ┬───────────────────────────────────────────────────────────────
         │ CINDERPLAIN   volcanic upland, rising southward
         │               caldera rim · ash plain · lava field · vent complex
  ~200 m ┼───────────────────────────────────────────────────────────────
         │ GREYMOOR      raised moor massif. Broad, rounded, high, treeless
         │               blanket bog · heather · burial mounds · karst beneath
  ~180 m └─┬─────────────────────────────────────────────────────────────
           │ SALTCLIFF   fractured cliff plateau; the sea is its only
           │             neighbour below it
           │             wave-cut platform · mudflats · harbour gorge ·
           │             drowned city
  ═ sea ═══┴═════════════════════════════════════════════════════════════
  ~0–120 m  VARENMARK   lowland shelf. Flat to gently rolling.
                        fields · drove roads · pasture · old wood · bog basin
```

Two rules to paint into that stack:

1. **The moor is the roof of the world, and the sea is its only lower neighbour.** Greymoor's north
   and east edges fall away as escarpment and cliff; its west edge falls gently into farmland; its
   south edge drops into ash country. There is no place on the continent higher than the moor, and
   no place lower than the water around Saltcliff.

2. **The continent is convex to the north-west and concave to the south.** Varenmark is a shallow
   saucer — its lowest point is the bog (Grevenmire), and it drains *west and north* to a coast the
   game doesn't visit. Cinderplain is a bowl inside a rim — its lowest point is the caldera floor
   holding Skarhold, and its *most* dramatic drop is the vent complex descending into the Maw.

### 3.2 Watershed

Grey­moor is a divide, not a plateau in the middle of a plain. Everything on its **west** flank drains
into Varenmark's lowlands; everything on its **south-east** flank drains into Soddenfen. That gives
you two river systems and one rule for placing them:

- **West drainage: the Meres.** Aldenmere's name is a lake, and its prose puts the town on old
  foundations at the foot of the moor. Draw a string of shallow lakes and tarns along the moor's
  western foot, draining south-west through the Droveway's pastures into Varenmark. The Droveway's
  dry-stone walls and "pastures gone to seed" belong on the terraces above that drainage, not in a
  floodplain.
- **South-east drainage: the Fen.** Soddenfen is fed from the moor above it, and it does not drain
  anywhere fast — it is a sump. Draw it as a basin with no clear outlet, threaded by standing water
  and half-submerged ruins. Where a river must exist, let it braid and vanish into the fen rather
  than cut a clean channel to the sea.
- **The eastern shoulder has no rivers at all.** It is a fog-bound ridge; water sheets off it. The one
  road over it is the coast road out of the Pale Moor at the Ashveil Highlands (§8.1), which is why
  the crossing is remembered as a high pass rather than as a bridge. The Weathered Waypost is a
  different crossing, on the moor's western side: the Droveway's climb up out of Varenmark.

### 3.3 Coastline

Saltcliff's coast is not a beach coast. Three of its four zones say so:

- `saltcliff-heights` — "wind-blasted clifftops above a sea that never settles"
- `tolvaren` — "a salt-caked port city **clinging to the cliff face**"
- `tidewrack-flats` — "tide-scoured mudflats littered with shipwreck timber and kelp-draped bones"

So draw three coastal types in sequence, north to south along the eastern shore:

| Coast type | Where | Drawing |
|---|---|---|
| **Sea cliffs with a harbour gorge** | Tolvaren, north end | Near-vertical cliff wall, 60–120 m, cut by one narrow gorge with a stone harbour at its mouth. Town terraces stack up the cliff face inside the gorge. |
| **Tide-scoured mudflats and skerries** | Tidewrack Flats, mid | Coast falls back to a low, wide intertidal plain. Offshore: low skerries, wreck ribs, sandbars. High-water line far inland; the flats are drawn wet. |
| **Drowned urban shoal** | Sunken Name, off the harbour | A submerged street grid and roof-lines under 5–20 m of water, visible through the surface. Not an island — a *ghost* of one, drawn as faint structure in shallow water. |
| **Wind-blasted clifftops** | Saltcliff Heights, south and inland | The plateau edge itself — a scalloped, undercut rim with lighthouse ruins spaced along it, stepping down in a staircase toward the plains. |

The inland reach described in §2.1 runs through the middle of that list: it is the water Tolvaren's
harbour opens onto, it is what drowned the Sunken Name, and its far shore is the mudflat.

---

## 4. Region I — Varenmark

> *"The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way
> to wilder land. Whatever was here before the settlers is still here."*

**Type** Countryside · **Levels** 0–6 · **Starter region** · 6 zones · 20 playable locations

The opening act, and the map's tonal anchor: **human, worked, and quietly wrong at the edges.** It is
the only region where the land has been shaped by people — fields, walls, roads, a market town — and
the only region whose danger is *archaeological* rather than elemental. The squatters are the theme:
the settlers built on top of something, and the something is still there.

### 4.1 Biomes

| Biome | Share | Where |
|---|---|---|
| **Temperate mixed farmland** (pasture, hedgerow, dry-stone wall) | ~35% | Central belt, the Droveway, around Crestfall |
| **Old-growth temperate forest** (oak-dominated, closed canopy, wrong light) | ~20% | Ashlen Wood, south of Crestfall |
| **Raised bog / mire** (sphagnum, standing water, half-sunken stonework) | ~15% | Grevenmire, south of the wood |
| **Riparian meadow and mere-edge** (wet grass, willow, reed) | ~10% | Along the western drainage |
| **Chalk-and-flint downland** (short turf, thin soil, barrows) | ~10% | North and east edges, rising to the moor |
| **Subterranean flooded masonry** | ~10% | Drowning Pits, beneath the bog |

Note the absence: **no true forest cover outside Ashlen Wood, and no true wilderness outside the
bog.** Varenmark is farmland with two wild holes punched in it. Draw it that way — hedgerow geometry
in the middle distance, then a hard edge where the wood begins.

### 4.2 Heightmap

Lowland shelf, gently rolling, **10–80 m** over most of the region, with three local features:

- **A shallow saucer.** The land falls toward the bog in the south; the bog is the low point of the
  region, roughly 5–10 m above sea level, and it is what everything drains into.
- **The downland rim.** Elevation rises in the north and east toward Greymoor — 80 m, 120 m, 160 m —
  as chalk downland with short turf and barrow mounds. This is the region's visual ceiling and the
  first thing that suggests the moor beyond.
- **The wood as a raised bench.** Ashlen Wood sits on slightly higher, older ground than the fields
  around it — a plateau edge the roads go around. Think of a wooded escarpment lip, not a flat wood.

River placement follows §3.2: two or three small, slow streams running west and north-west out of the
region, none of them navigable, all of them fordable. **Bridges are landmarks here** — the only
engineered crossings for a hundred kilometres.

### 4.3 Zones

```
                    (to Greymoor — the Weathered Waypost)
                                  │
                          ┌───────┴────────┐
                          │  THE DROVEWAY  │──────► THE HALROW
                          │  cattle track  │        buried estate
                          └───────┬────────┘
                                  │
    ┌──────────────┐      ┌───────┴────────┐
    │  ASHLEN WOOD │──────│    CRESTFALL   │
    │ old-growth   │      │ market town ★  │
    └──────┬───────┘      └───────▲────────┘
           │                      │
    ┌──────┴───────┐              │ (the Mire Crossing — the
    │  GREVENMIRE  │──────────────┘  bog's own road into Crestfall)
    │  deep bog    │
    └──────┬───────┘
           │
    ┌──────┴───────┐
    │DROWNING PITS │
    │ flooded ruin │
    └──────────────┘
```

| Zone | Kind | Min lvl | Role on the map |
|---|---|---|---|
| **Crestfall** | Town, starter | 0 | The hub. Market square, three drove roads meeting, the region's entry point. Everything in Varenmark routes through it. |
| **The Droveway** | Wilderness | 1 | The north road: cattle track, dry-stone walls, seeded pasture, terraces. The climb toward the moor. |
| **Ashlen Wood** | Wilderness | 1 | The south road: old-growth forest on a raised bench, light that behaves wrongly. |
| **Grevenmire** | Wilderness | 3 | The bog at the bottom of the saucer. Half-sunken ruins, fog that does not lift, water that does not drain. |
| **The Halrow** | Dungeon | 4 | The dead end of the Droveway: a buried estate, cellars occupied. |
| **Drowning Pits** | Dungeon | 4 | Beneath Grevenmire: half-flooded chambers that were "not built for humans". |

**Topology.** Crestfall's square is the busiest node in the region — three walks and the road out to the
Varenmark board — but the town has only two seeded roads to another zone: east to Ashlen Wood from the
Aurelian Market, and north to The Droveway from the Low Quarter. Each of those is matched by a row coming
back, so both are two-way. Grevenmire is where the shape gets interesting: both of its roads out start at the
Mire Crossing, the one dry ground in the bog, and they run to Crestfall and to Ashlen Wood. Only the first has
no reverse row, so the direct fen road runs *from* the bog *to* the town, while the way into the bog is the
two-way road through the wood. Draw those as two approaches that are not the same road: the long way through
the wood, and a short fen road a character discovers only once they are already in the mire. The two dungeons
are terminal — the Halrow at the end of the road, the Drowning Pits below the bog's estate. Neither has a row
leaving it for another zone; the only way out of either is the home door every zone derives from its region.
That is deliberate: a dungeon on this map ends in the ground, and you climb back out the way you came.

### 4.4 Interior seams — literal crossing points

| From | Through | To |
|---|---|---|
| Crestfall | The Aurelian Market | Ashlen Wood |
| Crestfall | The Low Quarter | The Droveway |
| The Droveway | The Weathered Waypost | Crestfall |
| The Droveway | The Sunken Fields | Ashlen Wood |
| The Droveway | The Drove Road | The Halrow |
| Ashlen Wood | The Wood Road | Crestfall |
| Ashlen Wood | The Strangled Oak | The Droveway |
| Ashlen Wood | The Old Clearing | Grevenmire |
| Grevenmire | The Mire Crossing | Crestfall |
| Grevenmire | The Mire Crossing | Ashlen Wood |
| Grevenmire | The Sunken Estate | The Drowning Pits |

Rows are directed, one per seeded row, so a pair appears twice only when a row exists each way. Note that
**the Droveway and Ashlen Wood are joined by two named crossings**, one in each direction — the Sunken Fields
leaves the Droveway for the wood, and the Strangled Oak leaves the wood for the Droveway. Draw those as a
pinch: the road and the wood meet, separate, and meet again, with the wood's edge running along the road for a
few kilometres. That narrow strip of contested ground is where the "wilder land" begins to win.

### 4.5 Heightmap painting recipe

*All four regional recipes (here and in §5.5, §6.5 and §7.5) use colour as terrain description — see §1 for
the rule, and [`cartography-assets.md`](cartography-assets.md) for the locked palette they are rendered in.*

- Base fill: lowland green at ~20 m, with a subtle warm tint — this is worked land, not wilderness.
- Add a **radial fall toward the south**: contour lines converge on Grevenmire. Don't draw a river to
  the bog; draw standing water and a basin.
- Raise the **east and north rim** in stages, 80 → 120 → 160 m, with barrow mounds as small isolated
  bumps on the ridgeline.
- Put **Ashlen Wood on a defined bench** with a visible break of slope at its northern edge, so the
  forest reads as older terrain rather than a pattern painted onto flat ground.
- Coast, if any is drawn at the region's west edge: low, soft, estuarine. Varenmark's unwritten
  coast should look nothing like Saltcliff's.

---

## 5. Region II — Greymoor

> *"Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble
> the living."*

**Type** Highland · **Levels** 5–14 · 4 zones · 11 locations

The pivot of the world, in both topology and tone. **Every other region connects to Greymoor and to
nothing else.** It is also where the prose stops being about people and starts being about the dead:
three of its four zones are burial-adjacent, and the fourth is a town that trades in mercenaries and
secrets.

### 5.1 Biomes

| Biome | Share | Where |
|---|---|---|
| **Blanket bog and heather moor** (peat hags, cotton grass, heather, standing pools) | ~40% | The whole high interior |
| **Upland acid grassland** (short turf on thin peat, sheep-grazed, exposed) | ~15% | Slopes below the moor tops |
| **Fen and carr woodland** (birch and alder scrub, reed, open water) | ~15% | Soddenfen, south-east flank |
| **Boreal scrub and dwarf pine** (wind-clipped, gnarled, sparse) | ~10% | Sheltered folds, the western foot |
| **Exposed rock and scree** (gritstone, lichen, thin soil) | ~10% | Escarpment edges, north and east |
| **Limestone karst and cave entrances** (sinkholes, grykes, barrow mounds) | ~10% | Widespread; the Barrow Deeps are its underside |

The two biome facts that matter most on the map:

- **There is almost no tree cover.** Greymoor is *open*. Its character is horizontality and sky, and
  the fog that fills it. Whatever trees exist are scrub, and they clump in hollows.
- **Barrow mounds are the region's only repeated form.** "Ancient burial mounds dot the heather."
  For a mapmaker this is a gift: a scatter of small, regular, man-made hillocks across an otherwise
  formless moorland gives you scale, texture, and a hundred plausible points of interest.

### 5.2 Heightmap

Broad, rounded, **high** — the roof of the world. Specifics:

- **Plateau character.** 200–350 m across most of the interior, but with almost no peaks: long,
  rolling whaleback ridges separated by shallow, wet valleys. Think Flow Country, not Highlands.
- **A hard escarpment on the north-east.** This is the edge that becomes Saltcliff's cliff coast. The
  break of slope is sharp — 200 m to 60 m in a kilometre or two — and it is the map's most dramatic
  single line. Draw the escarpment edge as a continuous, scalloped rim.
- **A soft western fall.** Greymoor slopes down into Varenmark over 10–15 km, through acid grassland
  and the Mere chain. No escarpment: a long, gentle shoulder.
- **A southern drop into ash.** The transition to Cinderplain is a descent, but a short and broken one
  — the moor's edge against the ash plain, with the ground going from peat to grit to burnt.
- **The karst understructure.** Three of the region's zones are underground or partly so. Treat the
  moorland as a shell: sinkholes, shakeholes, and collapsed hollows throughout, with the burial
  network running beneath the whole south-eastern third.

### 5.3 Zones

```
        (from Varenmark — the Weathered Waypost; back by Ironhollow Keep)
                                  │
                          ┌───────┴────────┐
                          │    ALDENMERE   │──────► THE BARROW DEEPS
                          │ waytown · lake │           (Ancestor Vault
                          └───────┬────────┘            → Cinderplain)
                                  │
                          ┌───────┴────────┐
                          │   THE PALE     │──────► (Ashveil Highlands →
                          │      MOOR      │         the Saltcliff board;
                          └───────┬────────┘         the row home → Greymoor)
                                  │
                          ┌───────┴────────┐
                          │   SODDENFEN    │
                          │  fen · ruins   │
                          └────────────────┘
```

| Zone | Kind | Min lvl | Role on the map |
|---|---|---|---|
| **Aldenmere** | Town | 5 | The waytown. Grey stone on old foundations, a lake at its back, mead and mercenaries and secrets. The region's entry point and its junction. |
| **The Pale Moor** | Wilderness | 7 | The high open moor: fog, waymarks that move overnight, no trees, no shelter. |
| **Soddenfen** | Wilderness | 9 | The fen in the south-east: waterlogged, plague insects, half-submerged ruins. The moor's sump. |
| **The Barrow Deeps** | Dungeon | 11 | The underground burial network beneath the moorland. No row leaves it for another zone, but it holds a *region row* to the Cinderplain board (see §8). |

**Topology note.** Aldenmere is the region's junction: lake town at the western foot, with one road up
onto the Pale Moor and one straight into the Barrow Deeps, both leaving from the marketplace. The Pale Moor is
the long through-route, and it is the only zone that carries two region rows: the coast road leaves the
Ashveil Highlands for the **Saltcliff region board**, and the row home from the same highlands goes to the
**Greymoor board**. Neither door walks into a zone — a region door opens the target's board, and the zone you
want is a marker reached by walking that board's chain (only the first marker is one hop from the entry). So
the Ashveil Highlands lands you on Saltcliff's board beside its chain of zone markers, not inside the
Saltcliff Heights; walking the chain to the Heights marker is what puts you on the Heights' board, at the
Clifftop Ruins. Visually, the Pale Moor is where the continent's mass meets the sea's edge, even though the
cliffs technically belong to Saltcliff.

### 5.4 Interior seams

| From | Through | To |
|---|---|---|
| Aldenmere | Aldenmere Marketplace | The Barrow Deeps |
| Aldenmere | Aldenmere Marketplace | The Pale Moor |
| The Pale Moor | The Moorstone Cairns | Aldenmere |
| The Pale Moor | The Moorstone Cairns | Soddenfen |
| Soddenfen | Fenland Crossing | The Pale Moor |

The Moorstone Cairns is doing double duty — it is both the way onto the moor and the way off the far
side of it. Paint those as a **paired line of standing stones** across the moor top, and let them be
the only verticals in a hundred square kilometres of horizon.

### 5.5 Heightmap painting recipe

- Base fill: desaturated olive-brown peat, then wash the whole region with the fog layer. Greymoor
  should be *lighter* than its surroundings in tone, because fog does that.
- Draw the **north-east escarpment first** — it defines the region's shape. Scalloped rim, streams
  falling off it in thin white lines.
- Lay the **Mere chain** along the western foot: four to six small lakes, strings of tarns, marshy
  ground between them. Not a big lake — a scatter.
- Scatter **barrows**: 40–80 small mounds, mostly on the higher, drier ground, denser in the south-east
  near the Deeps.
- Pock the south-east with **sinkholes and shakeholes**; let some of them show water at the bottom.
- Keep **river channels shallow and braided.** Nothing on this moor should look like it has cut a
  gorge except the escarpment streams.

---

## 6. Region III — Saltcliff

> *"Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of
> whatever stood here before them."*

**Type** Coastal · **Levels** 10–20 · 4 zones · 12 locations

The world's only seaward face, and its only place where height is measured *down* into something.
Every zone here is defined by water it cannot control: the tide scours the flats, the storm never
settles, the harbour clings to a cliff, and the last zone is a city under the surface. This is the
most cinematic region on the map and it should look it.

### 6.1 Biomes

| Biome | Share | Where |
|---|---|---|
| **Sea cliffs and wave-cut platform** (bare rock, spray zone, guano, salt crust) | ~30% | The whole eastern shoreline |
| **Intertidal mudflat and salt marsh** (silt, eelgrass, tide channels, wreck debris) | ~20% | Tidewrack Flats |
| **Wind-clipped coastal heath** (gorse, thrift, marram, thin turf) | ~20% | Clifftop plateau, Saltcliff Heights |
| **Sheltered cliff-face terraces** (walled gardens, salt-hardy crop, stone) | ~10% | The Tolvaren gorge |
| **Subtidal reef and drowned urban** (kelp, rock, submerged masonry) | ~15% | Offshore, Sunken Name |
| **Rough upland pasture** (transition to Greymoor, behind the cliffs) | ~5% | Western edge |

The defining inversion: **this is the only region where the biome set runs vertically.** On a
Wonderdraft map you'd normally paint biomes as patches; here the fourth and fifth entries are *below
the water line* and the third is *at the rim*. Draw the shoreline as a hard horizontal band, and treat
the sea as a biome rather than as empty space.

### 6.2 Heightmap

A **fractured cliff plateau**, and the fracture matters more than the plateau.

- **The plateau top:** 120–180 m, gently undulating, rising westward into the moor's shoulder.
  Wind-clipped heath, standing stones, lighthouse ruins along the rim.
- **The cliff edge:** a scalloped rim with undercut profiles. For Wonderdraft's cliff brushes, this
  is the region's primary structural feature: **draw the rim as one continuous stroke around the
  eastern and northern edge of the land**, with headlands and small bays, not as isolated cliff
  stamps.
- **The harbour gorge:** Tolvaren occupies a single deep cut through the cliff, opening to the sea.
  Model it as a slot canyon with a drowned floor — the harbour water comes *inland* through it. The
  town is stacked terraces on the gorge walls, connected by stairs. On a regional map this reads as a
  notch with a strong urban texture at its mouth.
- **The mudflat fall-back:** south of the harbour the cliff fails and the land drops to the intertidal
  plain in one long, slumping ramp. Between the cliff top and the flats there is a narrow, unstable
  band of slipped ground — good place for ruins, wrecks on land, and the "bone strand" that marks
  Tolvaren's southern exit.
- **The inland reach:** the sea arm described in §2.1. Draw it as a deep, narrow fjord-like intrusion
  with storm-churned water, widening seaward. Its floor hides the Sunken Name.

### 6.3 Zones

```
        (from Greymoor — the Ashveil Highlands opens the Saltcliff board)
                                  │
                          ┌───────┴────────┐
                          │ SALTCLIFF      │
                          │   HEIGHTS      │──────► TOLVAREN (★ port)
                          │ clifftop ruins │           │      │
                          └───────┬────────┘           │      │
                                  │            THE     │      │
                                  │         TIDEWRACK  │      │
                                  │           FLATS    │      │
                                  │      (the Bone     │      │
                                  │        Strand)     │      │
                                  │                    │      │
                                  │             THE SUNKEN NAME
                                  │              (drowned city)
```

| Zone | Kind | Min lvl | Role on the map |
|---|---|---|---|
| **Tolvaren** | Town | 10 | Port city in the cliff gorge. Harbour, traders, storm-worn ships. Entry point; the region's only town and its junction. |
| **The Saltcliff Heights** | Wilderness | 14 | The wind-blasted clifftop plateau above the sea. Lighthouse ruins; rival gull-rider clans; the approach from the moor. |
| **The Tidewrack Flats** | Wilderness | 12 | The intertidal plain south of the harbour. Wreck timber, kelp-draped bones, wading predators. |
| **The Sunken Name** | Dungeon | 16 | The drowned city, reached from the harbour. Flooded ruin, no surviving record of its name. |

**Topology note — and a canon tension worth knowing.** The Heights zone (min level 14) is the first marker a
character reaches after the Ashveil Highlands opens the Saltcliff board, yet Tolvaren (min level 10) is the
lower-level town. On the ground this is perfectly natural: you come down off the moor onto the high clifftops,
walk the rim to the gorge, and descend into the port. **The map should make the descent to Tolvaren a physical
one** — that is the whole point of the region. Draw the Heights as the approach and let the gorge be visibly
*below* it.

Second note: the Sunken Name is a **dungeon whose only region row goes to the Greymoor board** — it is the
Saltcliff side of that pair, seeded from The Drowned Threshold, and no zone road leaves it. That is a strange,
suggestive fact. A flooded city under the sea that leads back to a moor 200 m above it implies a drowned
connection — a tunnel, a cave system, or a water-filled passage through the rock that was open when the city
was dry. Leave a visible opening on the cliff face below the harbour for it. It is one of the best unexplained
details in the whole dataset.

### 6.4 Interior seams

| From | Through | To |
|---|---|---|
| Tolvaren | Cliff Road Market | The Saltcliff Heights |
| Tolvaren | Tolvaren Harbour | The Sunken Name |
| Tolvaren | Tolvaren Harbour | The Tidewrack Flats |
| The Tidewrack Flats | The Bone Strand | Tolvaren |
| The Saltcliff Heights | The Clifftop Ruins | Tolvaren |

Two of Tolvaren's three roads out leave the harbour: one opens onto the drowned city, the other runs along the
shore to the flats. Only the Cliff Road Market climbs onto the heights — and the Bone Strand is the flats' own
road back into the town, running up the slipped ground from the other end. That asymmetry is the region's
street plan: a town facing the sea, with one road inland.

### 6.5 Heightmap painting recipe

- Draw **sea first**, with a hard shelf break offshore: pale shallow over the mudflats and the drowned
  city, then deep blue. The Sunken Name's street grid must be visible *through* the shallow water.
- Draw the **cliff rim as one continuous line**, undercut, with the seaward edge darker. Headlands
  every 4–6 km, small bays between.
- Cut **one gorge**. Tolvaren: narrow, deep, with a dark water floor and a dense urban cluster at the
  mouth. Do not cut a second one.
- Along the rim, place **lighthouse ruins** as a chain of small towers — one per headland is too many;
  four or five along the whole coast reads as a system.
- South of the gorge, **slump the ground** in a wide ramp down to the flats, and paint wreck timber and
  tidal channels over the intertidal band.
- Add **offshore skerries**: low, dark, in groups of two or three, as the last land before the open sea.

---

## 7. Region IV — Cinderplain

> *"A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the
> heat stake their claim."*

**Type** Volcanic · **Levels** 18–30 · 4 zones · 12 locations

The end of the horseshoe and the top of the level range. Note what the prose does *not* say: this is
not hell, and it is not empty. It is an **industrial landscape** — Smiths, caldera city, worked heat —
with the wild country immediately outside it. The contrast to draw is between a functioning forge-city
and a landscape that will kill you, and they are adjacent.

### 7.1 Biomes

| Biome | Share | Where |
|---|---|---|
| **Ash plain / tephra barrens** (grey ash, fused obsidian, no ground cover) | ~35% | The Ashfields, the whole north of the region |
| **Cooled basalt lava field** (cracked slabs, pressure ridges, vent fissures) | ~25% | The Smoldering Reach, south and east |
| **Sulphur and solfatara ground** (yellow crust, fumaroles, acid pools, stunted growth) | ~10% | Around Skarhold and the caldera rim |
| **Caldera interior and rim** (stepped walls, ash floor, hot springs) | ~10% | Skarhold |
| **Volcanic vent complex** (fissures, lava tubes, gas vents, cinder cones) | ~15% | The Maw, far south |
| **Scorched relic woodland** (charcoal trunks, fused glass, dead standing timber) | ~5% | The Ashfields' northern edge |

Two map-relevant facts: **there is no green in this region at all** — even the "vegetation" is
charcoal and fused glass — and **the ash plain is flat while the lava field is broken.** That gives
you the region's internal rhythm: horizon, then maze.

### 7.2 Heightmap

Volcanic upland, and the shape is a **rim-bowl-vent sequence** running north to south.

- **The approach (Ashfields):** 200–280 m, and *flat*. Grey ash to the horizon, obsidian trees
  standing as black verticals, the scorched skulls of fallen armies as scattered small forms. The one
  feature is the **rim of the caldera ahead** — a low, long ridge across the skyline that tells you
  where you're going.
- **The rim (Skarhold):** a dormant caldera, its wall broken on one side. The city is built *inside*,
  terraced up the inner wall, with the forge quarter on the ash floor and the sulphur sky above. On a
  regional map this is the single strongest landmark in the world: **draw the caldera as a ring with
  a notch**, roughly 8–12 km across.
- **The lava field (Smoldering Reach):** 250–400 m, and rising. Cracked basalt slabs, pressure ridges
  running in parallel, and vents that open without warning. Height here is *broken*, not smooth:
  draw it as a maze of low ridges and channels, with the cracks as the only routes.
- **The vent complex (the Maw):** the high point and the deepest point at once. A vast volcanic vent
  system — fissures converging into larger conduits, descending. It is the world's terminal feature:
  the last zone, level 26–30, and the lair of a fire-bound ancient.

**The drainage question.** There is no water on the surface in Cinderplain. Occasional acid pools and
hot springs in the caldera; nothing else. So all the drainage features on this map are *heat* features
— fumaroles, gas vents, lava tubes — and you should draw them in the same visual language you'd use
for streams elsewhere, because they occupy the same topographic role. That's the trick that makes a
volcanic region read as terrain instead of texture.

### 7.3 Zones

```
        (from Greymoor — the Ancestor Vault opens this board; the way home is the Scorched Battlefield)
                                  │
                          ┌───────┴────────┐
                          │   SKARHOLD ★   │
                          │ forge-city in  │
                          │   the caldera  │
                          └───────┬────────┘
                                  │ (Caldera Market)
                          ┌───────┴────────┐
                          │  THE ASHFIELDS │
                          │  ash to the    │
                          │    horizon     │
                          └───────┬────────┘
                                  │ (The Scorched Battlefield — region exit)
                          ┌───────┴────────┐
                          │THE SMOLDERING  │
                          │     REACH      │
                          │ cracked lava   │
                          └───────┬────────┘
                                  │ (The Vent Fields)
                          ┌───────┴────────┐
                          │   THE MAW      │
                          │  vent complex  │
                          └────────────────┘
```

| Zone | Kind | Min lvl | Role on the map |
|---|---|---|---|
| **Skarhold** | Town | 18 | The forge-city inside the caldera. Best smiths in Veldrath; sulphur skies. Entry point, hub, and the region's only shelter. |
| **The Ashfields** | Wilderness | 20 | The grey ash plain north of the lava. Fused obsidian trees, scorched battle-dead. The through-route. |
| **The Smoldering Reach** | Wilderness | 23 | The cracked lava field. Gas vents, heat-adapted predators at dusk. The maze. |
| **The Maw** | Dungeon | 26 | The vent complex. Fire-bound ancient; final test. The end of the world. |

**Topology note.** This region is the cleanest chain in the game: Skarhold → Ashfields → Smoldering Reach →
The Maw, one hop at a time. Skarhold ↔ Ashfields and Smoldering Reach ↔ The Maw each carry a seeded row in
both directions; **the middle hop, Ashfields → Smoldering Reach, is one-way** — no row comes back, so it is
one of the six one-way zone rows §9 lists, and a character returns the way every zone does, by its own home
door. Both of the Ashfields' zone roads — back to Skarhold and on to the Smoldering Reach — start at the
**Scorched Battlefield**, and so does the region row to Greymoor, so the battlefield is a wilderness junction
rather than a town gate. It is not unique in leaving a region from wilderness: Varenmark's road north leaves
the Droveway's Weathered Waypost, and Greymoor's coast road leaves the Pale Moor. Draw it as a road that
starts in a city, crosses an emptiness, enters a maze, and ends in a hole. No loops, no second route, no way
around. That is intentional and it should be visible on the map.

### 7.4 Interior seams

| From | Through | To |
|---|---|---|
| Skarhold | Caldera Market | The Ashfields |
| The Ashfields | The Scorched Battlefield | Skarhold |
| The Ashfields | The Scorched Battlefield | The Smoldering Reach |
| The Smoldering Reach | The Vent Fields | The Maw |
| The Maw | The Maw Descent | The Smoldering Reach |

The **Scorched Battlefield** is doing three jobs at once: it is a location in the Ashfields, it is where both of
the Ashfields' zone roads start, and it is the border crossing back up to Greymoor. Draw it as a place where an
army died — the field is on the map, and every route out of the ash goes through it. Its region row is one of
the six named seam sites in §8.

### 7.5 Heightmap painting recipe

- Base fill: ash grey, warm at the base, cooler on the ridgelines. **No green, anywhere.**
- Lay the **caldera ring** as the first structural line — a closed ring with one notch, stepped walls
  inside, a dark ash floor.
- North of it, keep the ground **flat to the horizon**, and use only three vertical punctuations:
  obsidian trees, barrow-like skull piles, and the caldera rim itself.
- South of it, build the **lava maze**: parallel pressure ridges, each 20–60 m, with cracks between
  them. Leave one clear route and two that end.
- Colour the vent complex with **heat** — orange fissures, pale yellow sulphur crust, black basalt —
  and run the fissures in the same branching pattern a river network would use.
- Add a **haze layer** over the southern third: smoke and ash, thickest at the Maw. It hides the
  terminal dungeon and gives the region a vanishing point.

---

## 8. The seams: where regions touch

Three region pairs exist in `RegionConnections`, and each one is crossed by **two named sites** — one
`ZoneLocationConnection` row authoring the way out from each side of the border. Six sites, three pairs. The
distinction matters on the map: the pairs are the geography (which regions touch), and the sites are the places
a character can actually stand and leave from.

| Pair | Site (the row's location) | Leaves from | Goes to | Type this document proposes | What the map must show |
|---|---|---|---|---|---|
| Varenmark ↔ Greymoor | **The Weathered Waypost** | The Droveway | the Greymoor board | Surface road | The top of the climb: the last dry-stone wall, the last field gate, then open moor. A waypost, not a gate. |
| Varenmark ↔ Greymoor | **Ironhollow Keep** | Aldenmere | the Varenmark board | Surface road | The other end of the same border: a *keep* at the moor's western foot. Stone, garrison, toll. |
| Greymoor ↔ Saltcliff | **Ashveil Highlands** | The Pale Moor | the Saltcliff board | Surface road | The escarpment edge: a high moorland pass that turns into a cliff-head descent. |
| Greymoor ↔ Saltcliff | **The Drowned Threshold** | The Sunken Name | the Greymoor board | Submerged | A flooded passage from a drowned city back up into a moor. Implies a cave system dry when the city was. |
| Greymoor ↔ Cinderplain | **The Scorched Battlefield** | The Ashfields | the Greymoor board | Surface route | The ash plain's northern boundary: moorland falling into burnt ground. Where the grass stops. |
| Greymoor ↔ Cinderplain | **The Ancestor Vault** | The Barrow Deeps | the Cinderplain board | Underground | A burial network that connects *through the earth* to the volcanic south. Deep, stone, old — and geothermally warm at the far end. |

**What the rows say, and what they don't.** A row records a location, the zone it belongs to, and a target
region. It has no column for *how* the crossing is made, so "surface road", "underground" and "submerged" are
this document's proposals about physical geography — carry them into the drawing as inferences, not as seeded
fact. What is seeded is thinner and firmer: a character standing at that location can leave for that region's
board. Six of the nine region rows point outside their own region; the other three are a zone's road home.

**One pair has no second way through.** Greymoor is on one side of all three pairs, so each border gets a site
from the Greymoor side and a site from the far side. Two pairs also get a subsurface proposal: the Ancestor
Vault under the Cinderplain border, the Drowned Threshold under the Saltcliff coast. **The Varenmark border has
none.** Both of its sites — the Weathered Waypost at the top of the Droveway and Ironhollow Keep at Aldenmere's
edge — are surface roads, at two ends of one boundary. Do not draw a tunnel, a cave or a drowned passage under
Varenmark on the strength of symmetry, because the symmetry is not there.

Read together, the sites say something the prose doesn't state outright: **the moor is the hinge, and two of
its three borders have something older running beneath them.** If you only take one structural idea into
Wonderdraft, take this one: *the moor is a shell with the world running through and under it — except where it
isn't.*

### 8.1 Blend recipes — the transitions themselves

Biome blending is where a regional map either becomes a world or stays a patchwork. Each seeded border needs a
**transition band**, not a line. Of the six possible region pairs, three do not exist (`RegionConnections`
carries three links — §2.1); two of those share a frontier on the map and need something stranger, a
**deliberate barrier**, and the third, Varenmark–Cinderplain, never touches at all, so there is no frontier
there to draw. **Three transition bands, two barriers.**

**Varenmark → Greymoor (surface, west side).**
Width ~10–15 km. Farmland does not stop; it **thins**. Hedgerows become broken walls. Dry-stone walls
become field banks become sheep tracks. Pasture goes to rough grazing, then to acid grassland, then to
heather. Trees stop entirely about two-thirds of the way up. Add barrow mounds *before* the heather
starts — the burial tradition crosses the boundary even though the terrain does. Elevation does the
work: 20 m → 60 → 120 → 180 m over the band.

**Greymoor → Saltcliff (surface, north-east edge).**
Width ~3–6 km, and the *shortest, sharpest* transition in the world — because it's vertical. Blanket
bog to coastal heath to bare rim to cliff in a couple of kilometres. Drop the peat, drop the heather,
add thrift and marram on the lip. The escarpment streams become thin white falls off the edge. No
transitional tree cover at all.

**Greymoor → Cinderplain (surface, south edge).**
Width ~8–12 km. Peat gives way to grit, grit to ash. Heather shrinks and blackens. Sinkholes continue
across the boundary but fill with ash instead of water. Introduce charcoal stumps in the last 3 km of
the moor — a burn line, where a fire came up from the south once and stopped. The sky should shift
colour across this band; it's the only place on the map where atmospheric haze is a *boundary feature*.

**Saltcliff → Cinderplain (no crossing, but they nearly meet).**
There is no route here, which means the map has to justify the gap. Let the coastline turn *inland*
south of the Tidewrack Flats and end against the ash — the sea stops, and the volcanic upland rises
straight out of the shore. A coast that runs into a lava field is a strong, memorable image, and it
costs you nothing because no one walks it.

**Varenmark → Saltcliff (no crossing, and must be blocked).**
Two barriers, per §2.1: the moor's eastern shoulder, and the inland reach. Between them there is no
passable line. Draw the shoulder as continuous high ground running north-east, and the reach as deep
water cutting south from the sea. The only way between the two halves of the north is over the moor,
and that is exactly what the graph says.

**The subsurface proposals (Ancestor Vault, Drowned Threshold).**
These don't need biome blending on the surface — they need **two visible entrances** and a suggestion
of what runs between. For the Ancestor Vault: a collapsed mound on the moor and a vent in the ash,
with the same stone type visible at both. For the Drowned Threshold: a sea-cave mouth below the
harbour and a spring in the moor, with salt-tolerant growth at the inland end where the water comes
up. Small details, big payoff — they tell the player the world has a basement. They are proposals,
though: the seeded rows only say that a character at the Vault can leave for the Cinderplain board and
one at the Drowned Threshold for the Greymoor board. Nothing under Varenmark gets this treatment.

---

## 9. Zone adjacency, in one table

Every traversable zone-to-zone row in `ZoneLocationsConnectionSeeder`, one line per row. "Via" is the
location the road leaves from — the name you would put on the map if you were labelling roads — so, as in
§4.4–§7.4, **read each line left to right**: a line exists only where a row exists.

| Region | From | Via | To |
|---|---|---|---|
| Varenmark | Ashlen Wood | The Wood Road | Crestfall |
| Varenmark | Ashlen Wood | The Strangled Oak | The Droveway |
| Varenmark | Ashlen Wood | The Old Clearing | Grevenmire |
| Varenmark | Crestfall | The Aurelian Market | Ashlen Wood |
| Varenmark | Crestfall | The Low Quarter | The Droveway |
| Varenmark | Grevenmire | The Mire Crossing | Crestfall |
| Varenmark | Grevenmire | The Mire Crossing | Ashlen Wood |
| Varenmark | Grevenmire | The Sunken Estate | The Drowning Pits |
| Varenmark | The Droveway | The Weathered Waypost | Crestfall |
| Varenmark | The Droveway | The Sunken Fields | Ashlen Wood |
| Varenmark | The Droveway | The Drove Road | The Halrow |
| Greymoor | Aldenmere | Aldenmere Marketplace | The Barrow Deeps |
| Greymoor | Aldenmere | Aldenmere Marketplace | The Pale Moor |
| Greymoor | The Pale Moor | The Moorstone Cairns | Aldenmere |
| Greymoor | The Pale Moor | The Moorstone Cairns | Soddenfen |
| Greymoor | Soddenfen | Fenland Crossing | The Pale Moor |
| Saltcliff | The Saltcliff Heights | The Clifftop Ruins | Tolvaren |
| Saltcliff | The Tidewrack Flats | The Bone Strand | Tolvaren |
| Saltcliff | Tolvaren | Cliff Road Market | The Saltcliff Heights |
| Saltcliff | Tolvaren | Tolvaren Harbour | The Sunken Name |
| Saltcliff | Tolvaren | Tolvaren Harbour | The Tidewrack Flats |
| Cinderplain | The Ashfields | The Scorched Battlefield | Skarhold |
| Cinderplain | The Ashfields | The Scorched Battlefield | The Smoldering Reach |
| Cinderplain | The Maw | The Maw Descent | The Smoldering Reach |
| Cinderplain | Skarhold | Caldera Market | The Ashfields |
| Cinderplain | The Smoldering Reach | The Vent Fields | The Maw |

That is all **26** zone rows. Twenty of them are one direction of a two-way pair. The six with no reverse are
Grevenmire → Crestfall, Grevenmire → The Drowning Pits, Aldenmere → The Barrow Deeps, Tolvaren → The Sunken
Name, The Ashfields → The Smoldering Reach and The Droveway → The Halrow. Four of those are the road *into* a
dungeon, one is Cinderplain's second wilderness hop, and one is the mire's short road home — and none of the six
promises a road back to the zone it came from. A character leaves by the zone's own home door instead, which
every zone derives from `Zone.RegionId`. Draw them as one-way roads and let the map not promise a return the
graph cannot offer.

**Region rows.** Nine rows name a region instead of a zone, and only six of them cross a border — the six named
seam sites of §8: `weathered-waypost` → the Greymoor board, `ironhollow-keep` → the Varenmark board,
`ashveil-highlands` → the Saltcliff board, `scorched-battlefield` → the Greymoor board, `ancestor-vault` → the
Cinderplain board and `drowned-threshold` → the Greymoor board. Each cross-region row puts a door on its own
zone's board *and* a portal on its region's board, so the border is walkable from both sides of the map change.
The remaining three rows name the zone's own region and are a road home: `crestfall-square` → Varenmark,
`ashveil-highlands` → Greymoor and `cliff-road-market` → Saltcliff. Ashveil Highlands, in the Pale Moor, carries
one row of each kind — the coast crossing to Saltcliff and the moor's own road back to Greymoor — so the nine
rows sit on eight locations and seven of them are on the six seam sites. The graph derives that road home from
`Zone.RegionId` regardless, so the sixteen zones without a row of their own get exactly that derived door.

### 9.1 What the shape looks like, abstracted

```
                          [ VARENMARK ]  ══════  [ SALTCLIFF ]
                                ║                        ║
                                ║     (no link)          ║
                                ║                        ║
                          [     GREYMOOR      ]  ◄═══════╝
                                ║
                                ║
                          [ CINDERPLAIN ]
```

| Region | Degree | Character |
|---|---|---|
| Varenmark | 1 (to Greymoor) | A limb. Entry point, dead end. |
| **Greymoor** | **3** (Varenmark, Saltcliff, Cinderplain) | **The hub. Everything routes through it.** |
| Saltcliff | 1 (to Greymoor) | A limb, and the sea. |
| Cinderplain | 1 (to Greymoor) | A limb, and the end. |

Three limbs, one hub. Every journey from the lowlands to the coast or the fire passes over the moor,
which is the single most important thing to get right on a regional map: **the moor must be both
central and hard to cross.**

The degree counts pairs from `RegionConnections`, not named sites: every existing pair carries two sites
(§8), so the six seam sites sit on three links and Greymoor's degree of three is what makes it the hinge.

---

## 10. Drawing it: an ordered build

Working order for a Wonderdraft world map. Each step depends on the one before it. **Read the colour rule in
§1 first**: every colour named below describes terrain, and the export palette and the asset set belong to
[`cartography-assets.md`](cartography-assets.md), not to this document.

**Step 1 — Landmass silhouette.** One crescent continent. Water north, north-west and east. The
inland reach cutting south from the sea at the north-east. The eastern shoulder ridge running
north-east. Get this wrong and nothing after it works.

**Step 2 — The regional skeleton.** Draw the three structural lines before any of the interior:
1. the moor's **north-east escarpment** (becomes the cliff coast),
2. the **eastern shoulder** separating Varenmark from Saltcliff,
3. the **caldera ring** in the south.

**Step 3 — Elevation bands.** Four broad bands, painted as shape not texture: lowland shelf (0–80 m),
moor massif (200–350 m), cliff plateau (120–180 m at the rim), volcanic upland (200–400 m, rising
south). The continent's high ground is a diagonal from the moor through the ash; its low ground is a
diagonal along the north-west.

**Step 4 — Drainage.** The Mere chain and the west-flowing streams; the Soddenfen sump with no outlet;
the thin escarpment falls; and in Cinderplain, *heat* features in place of water.

**Step 5 — Biome fills,** in this order (each one takes ground from the last):
farmland → old-growth wood → bog/mire → acid grassland → blanket bog and heather → coastal heath →
intertidal flat → ash plain → basalt lava → sulphur crust.

**Step 6 — Transition bands.** Paint the three transition bands from §8.1 as bands, not lines. The two
no-crossing pairs §8.1 also covers are barriers, not blends — draw them as hard separations, never as
gradients. This is the step that most maps skip and the one that makes a world read as a place.

**Step 7 — Zone-scale landmarks.** Each zone gets one silhouette feature you can recognise at a glance:

| Zone | Landmark |
|---|---|
| Crestfall | Market square and the meeting of three roads |
| The Droveway | Wall-lined cattle track climbing terraces |
| Ashlen Wood | Wooded bench with a visible break of slope |
| Grevenmire | Sunken ruins standing in standing water |
| The Halrow | A mound over a buried estate, cellars showing |
| Drowning Pits | A collapse into flooded masonry beneath the bog |
| Aldenmere | Grey stone town on a lake shore at a mountain's foot |
| The Pale Moor | A line of standing stones across treeless fog |
| Soddenfen | Half-submerged ruins in open water and reed |
| The Barrow Deeps | A burial-mound field pocked with entrances |
| Tolvaren | A notch in a cliff with a harbour at its mouth |
| Tidewrack Flats | Wet intertidal plain with wreck ribs |
| Saltcliff Heights | Lighthouse ruins in a chain along a rim |
| The Sunken Name | A street grid under shallow water |
| Skarhold | A notched caldera ring with terraced city inside |
| The Ashfields | Flat grey to the horizon, black trees standing |
| Smoldering Reach | Parallel ridges with glowing cracks |
| The Maw | Converging fissures descending into dark |

**Step 8 — Seams.** Three region pairs, six named sites (§8), each with its own marker type: four read as
surface roads — two of them the two ends of Varenmark's single border — one as a cave mouth pair, one as a sea
cave. Label them; they are the map's joints. The pair with no subsurface proposal gets no second entrance.

**Step 9 — Weather and light.** Fog over the whole moor (a soft, light overlay, not a wall). Ash haze
over the southern third. Storm light on the eastern sea. Clear warm light over Varenmark. This costs
one overlay layer and does more for the map's read than any amount of coastline detail.

**Step 10 — Labels,** in this hierarchy: continent → regions → zones → seam crossings → the dozen
locations that matter at world scale (The Crestfall Square, Aldenmere Marketplace, Tolvaren Harbour,
Caldera Market, the Moorstone Cairns, the Weathered Waypost, Ironhollow Keep, the Ashveil Highlands,
the Scorched Battlefield, the Ancestor Vault, the Drowned Threshold, the Vent Fields).

---

## 11. Where the canon is silent

Be aware of these gaps — they are places where you are choosing, not transcribing. Each one is an
opportunity rather than a problem.

| Gap | Status | Suggested call |
|---|---|---|
| **Distances and scale** | Never stated | Use §2.2's working scale; it fits the zone counts and level bands. |
| **The western and southern coasts** | No region reaches them; no prose describes them | Draw them, but keep them empty of content — soft estuarine coast west, broken rock coast south. |
| **Islands** | None described except offshore skerries and the drowned city | Keep the world coastal rather than archipelagic. The Sunken Name is the only "island" and it is underwater. |
| **Names for the sea, the reach, the moor massif** | Not in canon | Any name you invent here is additive, not contradictory. |
| **Why Varenmark and Saltcliff don't connect** | Implied by absence only | §2.1's two barriers (shoulder ridge + inland reach) is the cleanest explanation. |
| **What the Drowned Threshold physically is** | One region row and no prose: a character at the Drowned Threshold can leave for the Greymoor board | A sea cave system, dry before the city drowned. |
| **Climate and seasons** | Only "storm winds," "fog that does not lift," "sulphur skies" | Temperate-maritime north, montane centre, arid-volcanic south. |
| **The world beyond the continent** | Never mentioned | Nothing. Leave the map's edges as ocean. |
| **Biome names** | No taxonomy exists in code | Names in this document (§4.1–§7.1) are proposals. |

---

## 12. One-paragraph version

Veldrath is a single crescent continent of about 280 km from north-west to south, wrapped by open sea
on the north and east, with one great highland — Greymoor — standing in its middle and touching every
other region while no other pair of regions touches at all. The north-west is a shallow saucer of
worked farmland, old-growth wood and a bog that everything drains into; the centre is a broad, treeless,
fog-filled moor 200–350 m high, roofed with peat and pocked with barrows and sinkholes, falling away
north-east in one sharp escarpment into a fractured cliff coast of harbour gorge, tide-scoured flats
and a drowned city; and the south is a volcanic upland that rises out of the moor's far edge into ash
plains, cracked basalt, and a vent complex that is the end of the world. Three region pairs join the
regions, each through two named sites, and every pair has Greymoor on one side because Greymoor is the
hinge; four of the six sites read as surface roads and two as ways under the ground or the sea, and only
the Varenmark border has no second way through. The map's job is to make the moor central and hard to
cross, the coast vertical, and the ash flat, and then to blend each into the next over ten kilometres
instead of drawing a line.

---

*Sources: `WorldCanonText.cs` (all region and zone prose, verbatim basis), `ApplicationDataSeeder.cs`
(region types, level bands, zone kinds, `RegionConnections`), and the derived map graph —
`MapGraphSeeder.cs` reading `ZoneLocationsSeeder.cs` (68 locations, 18 playable zones plus the dev
sandbox) and `ZoneLocationsConnectionSeeder.cs` (134 rows: 99 walks, 26 zone doors, 9 region rows). The
historical `page_data.json` / `world_spec.json` geometry is cited only where it is labelled historical.
Biome sets, heightmap figures, scales, blend widths and every surface/underground reading of a seam are
this document's synthesis. Production colours and assets are `cartography-assets.md`'s.*
