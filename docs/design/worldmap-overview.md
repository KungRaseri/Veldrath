# Veldrath — Worldmap Overview

*A cartographer's brief: world shape, regions, biomes, heightmaps and the seams between them.*

**Purpose.** This document turns the Veldrath repository's own data into a description of the world
that can be drawn. It is meant to be used *next to* Wonderdraft, not instead of it: every section
below is written so you can pick up the landmass brush, a biome fill, or a heightmap ramp and have a
defensible reason for where it goes.

---

## 1. What this is built from, and how much to trust it

Four layers of source, deliberately kept separate, because they disagree with each other in one
important way.

| Layer | Source | What it is good for |
|---|---|---|
| **Canon prose** | `Veldrath.Server/Data/Seeders/WorldCanonText.cs` | The only authored description of each region and zone. Names, tone, sensory detail. |
| **Seeded world rows** | `Veldrath.Server/Data/Seeders/ApplicationDataSeeder.cs` | Region `Type` (the biome classification), level bands, zone kinds (town / wilderness / dungeon), settlement flags. |
| **Authored map graph** | `RealmEngine.Data/Seeders/MapGraphSeeder.cs` | Which zones connect to which, and *through which location* — the seam names. |
| **Derived geometry** | `veldrath-map-analysis/page_data.json`, `world_spec.json` | Region bounds and zone placement as the client renders them. |

**The caveat.** The map graph is a **UI layout, not geography**. Every region places its zones on the
same four-point cross — a hub at the centre, satellites at roughly ±305 units, with region entries
around ±170 — because that is what reads well in a node panel. Those coordinates are useful as a
*compass quadrant* and useless as distance. Where this document gives distances or areas, they are
**proposals for the map**, chosen to match the prose, and marked as such.

**The second caveat.** The seeder repairs the graph at seed time, so the graph that ships is not
byte-identical to the one authored in `MapGraphSeeder.cs`. This document describes the **authored**
topology: zone connections and seam locations, which the repair passes do not invent or renumber —
they only stabilise arrival nodes and add missing reverse portals.

**The third caveat.** There is no biome system in the codebase. `Region.Type` is a five-value
classification (`Countryside`, `Highland`, `Coastal`, `Volcanic`, and a `Forest` value that no region
currently uses), and zones carry one of only three kinds. Everything finer than that — the actual
biome sets, the transitions, the heightmaps — is **derived in this document** from zone prose and
terrain logic. Treat those parts as a design proposal with strong grounding, not as canon.

### The world's own numbers

```
World        veldrath
Regions      4 (plus one dev-only sandbox zone parented to Varenmark)
Zones        17 playable + 1 dev
Locations    68 (55 playable + 13 in the dev sandbox)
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
- **The eastern shoulder has no rivers at all.** It is a fog-bound ridge; water sheets off it. This
  is why the road to Saltcliff is the only crossing, and why it is remembered as "the Weathered
  Waypost" rather than "the Waypost bridge."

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
    └──────┬───────┘      └───────┬────────┘
           │                      │
    ┌──────┴───────┐              │ (direct: the Mire Crossing)
    │  GREVENMIRE  │──────────────┘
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

**Topology.** Crestfall is a genuine hub (four connections), and — unusually — it connects *directly*
to Grevenmire as well as via Ashlen Wood. The map should show that as two distinct approaches to the
bog: the long way through the wood (the Old Clearing) and the direct fen road (the Mire Crossing).
The two dungeons are both terminal: the Halrow at the end of the road, the Drowning Pits at the bottom
of the bog. Neither has an onward connection. That is deliberate — a dungeon on this map ends in the
ground, and you climb back out the way you came.

### 4.4 Interior seams — literal crossing points

| From | Through | To |
|---|---|---|
| Crestfall | The Aurelian Market | Ashlen Wood |
| Crestfall | The Low Quarter | The Droveway |
| Crestfall | The Mire Crossing | Grevenmire |
| The Droveway | The Strangled Oak | Ashlen Wood |
| The Droveway | The Sunken Fields | Ashlen Wood *(second crossing)* |
| The Droveway | The Drove Road | The Halrow |
| Ashlen Wood | The Old Clearing | Grevenmire |
| Grevenmire | The Sunken Estate | Drowning Pits |

Note that **the Droveway and Ashlen Wood cross twice** — the Strangled Oak and the Sunken Fields.
Draw those as a pinch: the road and the wood meet, separate, and meet again, with the wood's edge
running along the road for a few kilometres. That narrow strip of contested ground is where the
"wilder land" begins to win.

### 4.5 Heightmap painting recipe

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
        (from Varenmark — Ironhollow Keep / the Weathered Waypost)
                                  │
                          ┌───────┴────────┐
                          │    ALDENMERE   │──────► THE BARROW DEEPS
                          │ waytown · lake │           (Ancestor Vault
                          └───────┬────────┘            → Cinderplain)
                                  │
                          ┌───────┴────────┐
                          │   THE PALE     │──────► (Ashveil Highlands
                          │      MOOR      │         → Saltcliff AND Greymoor)
                          └───────┬────────┘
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
| **The Barrow Deeps** | Dungeon | 11 | The underground burial network beneath the moorland. Terminal on the authored graph — but it holds a *region exit* (see §8). |

**Topology note.** Aldenmere is a two-way junction: lake town at the western foot, with one road up
onto the Pale Moor and one straight into the Barrow Deeps from the marketplace. The Pale Moor is the
long through-route: it is the only zone in the world that is **entry and exit for two different
regions** — it carries the Ashveil Highlands crossing to Saltcliff, and it also carries the way back
down to Greymoor. Visually, the Pale Moor is where the continent's mass meets the sea's edge, even
though the cliffs technically belong to Saltcliff.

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
        (from Greymoor — the Ashveil Highlands)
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

**Topology note — and a canon tension worth knowing.** The Heights zone (min level 14) is the entry
point from Greymoor, yet Tolvaren (min level 10) is the lower-level town. On the ground this is
perfectly natural: you come down off the moor onto the high clifftops, walk the rim to the gorge, and
descend into the port. **The map should make the descent to Tolvaren a physical one** — that is the
whole point of the region. Draw the Heights as the approach and let the gorge be visibly *below* it.

Second note: the Sunken Name is a **dungeon with a region exit to Greymoor** on the authored graph.
That is a strange, suggestive fact. A flooded city under the sea that leads back to a moor 200 m above
it implies a drowned connection — a tunnel, a cave system, or a water-filled passage through the rock
that was open when the city was dry. Leave a visible opening on the cliff face below the harbour for
it. It is one of the best unexplained details in the whole dataset.

### 6.4 Interior seams

| From | Through | To |
|---|---|---|
| Tolvaren | The Bone Strand | The Tidewrack Flats |
| Tolvaren | Tolvaren Harbour | The Sunken Name |
| Tolvaren | Cliff Road Market | The Saltcliff Heights |
| The Saltcliff Heights | The Clifftop Ruins | Tolvaren |

Two of the three exits from Tolvaren are **by water or along the shore** — the Bone Strand runs down
the slipped ground to the flats, and the harbour gate opens directly onto the drowned city. Only the
Cliff Road Market takes you up onto the heights. That asymmetry is the region's street plan: a town
facing the sea, with one road inland.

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
        (from Greymoor — the Ancestor Vault, or the Scorched Battlefield)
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

**Topology note.** This region is the cleanest straight line in the game: Skarhold → Ashfields →
Smoldering Reach → Maw, with one junction each. It is also the only region whose exit to a neighbour
leaves from a **wilderness** zone (the Ashfields, via the Scorched Battlefield) rather than from a hub.
Draw it as a road that starts in a city, crosses an emptiness, enters a maze, and ends in a hole. No
loops, no second route, no way around. That is intentional and it should be visible on the map.

### 7.4 Interior seams

| From | Through | To |
|---|---|---|
| Skarhold | Caldera Market | The Ashfields |
| The Ashfields | The Scorched Battlefield | *(region exit → Greymoor)* |
| The Smoldering Reach | The Vent Fields | The Maw |

The **Scorched Battlefield** is doing two jobs: it is a location in the Ashfields *and* the border
crossing back up into Greymoor. Draw it as a place where an army died — the field is on the map, the
route north goes through it.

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

Six crossings exist on the authored graph. Four are surface roads; two are underground or submerged.
The distribution is worth staring at, because it is not symmetric.

| # | Crossing | Region A side | Region B side | Type | What the map must show |
|---|---|---|---|---|---|
| 1 | **The Weathered Waypost** | The Droveway (Varenmark) | Greymoor | Surface road | The top of the climb: the last dry-stone wall, the last field gate, then open moor. A waypost, not a gate. |
| 2 | **Ironhollow Keep** | Aldenmere (Greymoor) | Varenmark | Surface road | The reverse of #1, but a *keep* — a fortified site at the moor's western foot. Stone, garrison, toll. |
| 3 | **The Ashveil Highlands** | The Pale Moor (Greymoor) | Saltcliff | Surface road | The escarpment edge: a high moorland pass that turns into a cliff-head descent. One crossing serving two directions. |
| 4 | **The Scorched Battlefield** | The Ashfields (Cinderplain) | Greymoor | Surface route | The ash plain's northern boundary: moorland falling into burnt ground. Where the grass stops. |
| 5 | **The Ancestor Vault** | The Barrow Deeps (Greymoor) | Cinderplain | **Underground** | A burial network that connects *through the earth* to the volcanic south. Deep, stone, old — and geothermally warm at the far end. |
| 6 | **The Drowned Threshold** | The Sunken Name (Saltcliff) | Greymoor | **Submerged** | A flooded passage from a drowned city back up into a moor. Implies a cave system dry when the city was. |

Read together, the six say something the prose doesn't state outright: **Greymoor is connected to the
rest of the world twice at every edge** — once on the surface and once through something older, wetter,
or deeper. That is the "wound-spine" idea in physical form, and if you only take one structural idea
into Wonderdraft, take this one: *the moor is a shell with the world running through and under it.*

### 8.1 Blend recipes — the transitions themselves

Biome blending is where a regional map either becomes a world or stays a patchwork. Each seam needs a
**transition band**, not a line.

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

**The underground seams (#5, #6).**
These don't need biome blending on the surface — they need **two visible entrances** and a suggestion
of what runs between. For the Ancestor Vault: a collapsed mound on the moor and a vent in the ash,
with the same stone type visible at both. For the Drowned Threshold: a sea-cave mouth below the
harbour and a spring in the moor, with salt-tolerant growth at the inland end where the water comes
up. Small details, big payoff — they tell the player the world has a basement.

---

## 9. Zone adjacency, in one table

Everything the authored graph knows about how zones connect. "Via" is the location the crossing
passes through — the name you'd put on the map if you were labelling roads.

| Region | From | Via | To |
|---|---|---|---|
| Varenmark | Crestfall | The Aurelian Market | Ashlen Wood |
| Varenmark | Crestfall | The Low Quarter | The Droveway |
| Varenmark | Crestfall | The Mire Crossing | Grevenmire |
| Varenmark | The Droveway | The Strangled Oak | Ashlen Wood |
| Varenmark | The Droveway | The Sunken Fields | Ashlen Wood |
| Varenmark | The Droveway | The Drove Road | The Halrow |
| Varenmark | Ashlen Wood | The Old Clearing | Grevenmire |
| Varenmark | Grevenmire | The Sunken Estate | The Drowning Pits |
| Greymoor | Aldenmere | Aldenmere Marketplace | The Barrow Deeps |
| Greymoor | Aldenmere | Aldenmere Marketplace | The Pale Moor |
| Greymoor | The Pale Moor | The Moorstone Cairns | Aldenmere |
| Greymoor | The Pale Moor | The Moorstone Cairns | Soddenfen |
| Greymoor | Soddenfen | Fenland Crossing | The Pale Moor |
| Saltcliff | Tolvaren | Cliff Road Market | The Saltcliff Heights |
| Saltcliff | Tolvaren | The Bone Strand | The Tidewrack Flats |
| Saltcliff | Tolvaren | Tolvaren Harbour | The Sunken Name |
| Saltcliff | The Saltcliff Heights | The Clifftop Ruins | Tolvaren |
| Cinderplain | Skarhold | Caldera Market | The Ashfields |
| Cinderplain | The Smoldering Reach | The Vent Fields | The Maw |

**Region-level crossings** (§8): Droveway↔Greymoor (Weathered Waypost), Aldenmere↔Varenmark
(Ironhollow Keep), Pale Moor↔Saltcliff/Greymoor (Ashveil Highlands), Ashfields↔Greymoor (Scorched
Battlefield), Barrow Deeps↔Cinderplain (Ancestor Vault), Sunken Name↔Greymoor (Drowned Threshold).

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

---

## 10. Drawing it: an ordered build

Working order for a Wonderdraft world map. Each step depends on the one before it.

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

**Step 6 — Transition bands.** Paint the five blends from §8.1 as bands, not lines. This is the step
that most maps skip and the one that makes a world read as a place.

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

**Step 8 — Seams.** Six crossings, each with its own marker type: 4 roads, 1 cave mouth pair, 1 sea
cave. Label them; they are the map's joints.

**Step 9 — Weather and light.** Fog over the whole moor (a soft, light overlay, not a wall). Ash haze
over the southern third. Storm light on the eastern sea. Clear warm light over Varenmark. This costs
one overlay layer and does more for the map's read than any amount of coastline detail.

**Step 10 — Labels,** in this hierarchy: continent → regions → zones → seam crossings → the dozen
locations that matter at world scale (Crestfall Square, Aldenmere Marketplace, Tolvaren Harbour,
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
| **What the Drowned Threshold physically is** | A dungeon-to-region exit with no prose | A sea cave system, dry before the city drowned. |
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
plains, cracked basalt, and a vent complex that is the end of the world. Six crossings join the
regions, four on the surface and two beneath it, and every one of them has Greymoor on one side,
because Greymoor is the hinge. The map's job is to make the moor central and hard to cross, the coast vertical, and the ash
flat, and then to blend each into the next over ten kilometres instead of drawing a line.

---

*Sources: `WorldCanonText.cs` (all region and zone prose, verbatim basis), `ApplicationDataSeeder.cs`
(region types, level bands, zone kinds), `MapGraphSeeder.cs` + the derived `page_data.json` graph
(zone adjacency and seam locations), `world_spec.json` (region and zone identity). Biome sets,
heightmap figures, scales, and blend widths are this document's synthesis.*
