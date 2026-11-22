# Salmiak

**Feature:** WoW 1.12 world editor. Keys are shown in brackets.

## Modes

* **Sculpt terrain** `[Ctrl+E]`, **Texture paint** `[Ctrl+T]`, **Doodads** `[Ctrl+D]`, **WMOs** `[Ctrl+W]`, **Taxi** `[B]`, **Zones** `[Ctrl+A]`.
* NPCs and Herbs are toolbar buttons. `[Esc]` exits the current mode.

---

## Terrain `(Ctrl+E)`

* **Raise / lower:** `[LMB]` / `[Ctrl+LMB]`. Brush size `[Ctrl+scroll]`, strength and falloff `[middle-click]`.
* **Flatten to clicked height** `[Ctrl+F]`, **smooth** `[Ctrl+B]`, **noise** `[Ctrl+K]`.
* **Holes:** punch `[Ctrl+H]`, fill back `[Ctrl+LMB]`.
* **Shadows** `[Ctrl+I]` / `[Ctrl+M]`: one toolbar button, two faces. The left sidebar then swaps in (like the Doodads/WMO drawers) and holds a **Brush / Raycast** radio, the bake options grouped as *Bake options* / *Sun & rays* / *Soft shadows*, a **Bake Shadows** button with **Bake Whole Map** and **Cancel Bake** under it, and, right under those, the progress bar that fills as chunks land and turns green once a bake ran to the end. The options only the soft pass reads (*Softness*, *Hit limit*, *Soften see-through layers only*, *Solid under*) are printed dim and refuse to change while **Soft shadows** is off, so nothing you set there can take effect without it.
  * **Raycast bake** `[Ctrl+I]`: click chunks to add them to the bake list, `[Shift+drag]` adds a block, `Shift+C` picks every chunk of the tile under the cursor, `C` resets the list. The sidebar button bakes exactly those chunks (with nothing picked it bakes the edited tiles), the bar counts chunks as they finish, and the selection survives so `[Ctrl+Z]` + retuning the sun bakes the same chunks again. While chunks are being picked nothing sculpts, so a selection click never lifts the terrain.
  * **Whole-map bake**: **Bake Whole Map** takes every tile the map's own WDT says exists, at whatever settings the sidebar holds, so a continent can be settled in one go. Tiles are walked one at a time starting nearest the camera, and the bar counts chunks across the whole map (`1234/26214 chunks`). Memory stays flat: a tile is read from the archives, baked against itself plus the ring its rays reach, and what is kept is the packed `MCSH` bits of the chunks that changed - 512 bytes a chunk, patched straight back into the archive's own `.adt` on export, so no tile ever comes back through the writer. It is not undoable with `[Ctrl+Z]` (a map's worth of shadow maps is far too much to keep twice), and it is long: **Cancel Bake** stops the walk at the next slice and keeps every tile that already finished, so you can bake a region, cancel, and export what landed. The walk reads its tiles out of the archives itself, so it bakes every tile of the map whether or not the view has streamed it - and the bits it settled for a far tile are written onto that tile when the streaming thread later reads it, so flying closer draws the shadows the rays made rather than the archive's own. It is measured rather than guessed at: the walk prints its pace (`Pace 1 s per tile so far, about 0 h 12 min of tiles left`), and a run over Azeroth's 741 tiles measured 103 million texels traced with 11.8 million settled dark across 99 tiles, a built-up tile costing 2-4 s and a tile of open water or flat grass with no model in reach a fraction of a second - so a continent comes out in tens of minutes, not hours, and a bar that crosses quickly is the cheap tiles of that map rather than an idle bake. The walk also writes its per-tile numbers to `whole-bake-diag.txt` in the `Salmiak` folder next to `settings.json` (`%APPDATA%\Salmiak`): the on-screen log is for the user, that file is the exact reading of what each tile was given and what it settled on, including the build stamp of the walk that ran, its per-tile ground span, and a `quiet` line for every tile that gathered models yet settled no shadow. Every tile the walk finishes also sends its own line to the status bar and the log (`whole map tile 214/741 at 41_35: models WMO 189 + M2 2140 · texels 1048576 · dark 165234 · chunks changed 96 · walked 54784/189696 · Pace 780 ms per tile`), so the reading you look up mid-walk is the tile the rays just finished rather than one from half a minute ago, and a tile that had models in reach but came out with no shadow says so on its own line. The line a walk ends with counts its zeros honestly: the tiles that had nothing in reach to cast - open sea, bare grass, a ray from a sea floor five hundred units down that cannot reach the land next door - against the tiles that did gather models and still settled not one texel dark, which are named one by one with their own counts and the ground span their chunks sit on.
  * **Shadow brush** `[Ctrl+M]` (erase `[Ctrl+LMB]`): paint baked shadow by hand, e.g. ghost a doorway or brighten a seam.
  * Rays are traced against real WMO and M2 triangles, so shadows match what you see. The sidebar sets sun height/rotation, shadow length (default 250 yd ≈ 7.5 chunks, which is what lets a tall tree's crown reach the ground; WoW Viewer's own 150 clips it), the alpha cutoff (alpha ≥ threshold blocks), softness and hit limit — `softness Nx` casts an N×N grid of rays across one texel and the *hit limit* L shadows it once L of those hit, so `3x` with `8` means 8 of 9 and lets a single leaf hole through (the readout prints *8 of 9 rays*, and a limit past the ray count is clamped to it); that count is asked only of the layers whose picture really has holes in it, while walls, trunks, crates and any alpha-flagged layer drawn from an opaque picture block light from a single ray, which is what keeps a small prop's shadow dense and a tree crown's thin like the client's own; *Solid under* N yd makes a whole model that small block from one ray whatever its textures are, and unchecking *Soften see-through layers only* puts every alpha-flagged layer back through the ray count. The defaults (`height 29°`, `rotation 33°`, `alpha 200`, `length 250 yd`) are the nearest whole degrees to the sun the shadows Blizzard baked into the 1.12 client's `MCSH` payloads were cast from - 45.5° of bearing and 47.2° of height - and are what the eye calls the client's own. Water is not a light blocker: lake beds and shores keep the shadow their bank casts on them, as in the client's own `MCSH` payloads. The click on **Bake Shadows** empties the bar and prints *Preparing models* right away, so a one-chunk bake can never be read as "the old green bar": the model gather gets a frame of its own, the label then becomes *Baking shadows* and the bar fills blue as chunks land, green when they are all in. Getting ready is not re-done for models the view already holds: the triangles and the alpha-tested BLP pixels of the WMO and M2 models in reach stay between bakes inside their own memory budgets, and each ray only walks the triangles its own path can cross rather than every triangle of every model nearby, which is what keeps a bake next to a large WMO (Ironforge, Orgrimmar, a big tree cluster) in the seconds rather than tens of seconds. The Map menu keeps the full bake dialog for whole-map bakes. Every bake re-decides all 64×64 texels of the chunks it covers, so it also clears hand-painted or stale shadow in those chunks where nothing casts any more; check *Keep existing shadows* only to grow an existing map. Texels are one 64th of a chunk wide and traced at their middle, exactly where the client samples its own 64×64 shadow texture, so a shadow runs unbroken across chunk and tile borders. A *Highlight shadows* checkbox in the sidebar paints shadowed ground dark violet while you work, which makes the outline of a bake readable on grass and dark rock; it is display only, the gamelike look stays the default and exports are unaffected.
  * **Sun presets**: a *Sun preset* radio group sits above the two sun sliders, and ticking one writes its pair of degrees straight into them, so the preset is a shortcut to the sliders rather than a mode the bake keeps - the sliders stay free to drag to any angle, and a tick is lit exactly when the sliders sit at that pair, which is also how a free angle leaves every hour unlit. The degrees come from the 1.12.1 client's own day-night tracks (`benilla-re` `systems/lighting/celestial.md`): its lighting sun is (cos a·sin p, sin a·sin p, cos p) at `0x6d3b36`, the direction light travels, with a the azimuth track `0xce8d90` - 225° on all four keys, so the bearing never changes across a day - and p the polar track `0xce8db0`, 127° at 00:00 and 12:00 and 110° at 06:00 and 18:00. Negated, the sun itself sits toward a bearing of 45° at p − 90 above the ground, and on the 1.12.1 compass that is the **north-west**: azimuth runs clockwise from +X to +Y, so 0° is west, 90° north, 180° east, 270° south and +X itself is west, and the client's 225° of travel is toward the south-east. Every preset below therefore puts the sun over the north-west and runs shadows to the south-east, the way the stock maps already draw them. Solving this bake's ray for a bearing A and a height e gives H = asin(cos e·sin A) and R = atan2(cos e·cos A, sin e), and each tick is the whole-degree pair that re-solves nearest to its hour rather than those two numbers rounded: **Blizzlike - stock shadows** 29 / 33 (45.5° and 47.2°, the shortest shadows of the set), **Noon 12:00** 34 / 43 (44.7° and 37.3°), **Morning 06:00** 42 / 63 and **Evening 18:00** 42 / 63 (45.3° and 19.7°, the longest shadows), **Night - moon 00:00** 24 / 26 (45.4° and 55.2°, from the white moon's tracks `0xce8d0c` at 45° and `0xce8d24` at 35°). Morning and Evening are the same pair because the client's own tracks say so: its polar is symmetric about 12:00, its azimuth is one constant, so vanilla has exactly one low-sun shape and both ticks light at once. Night is not on the sun's tracks at all - the stock client ships ONE static shadow map sampled whatever hour it is - so the honest night is the moon, same bearing as the sun and a touch higher than blizzlike; the low-sun pair is the wrong shape for it. A whole-map bake names the angles it ran at in its opening line and in its `start`, `landed` and `stopped` records, and a fresh whole-map walk drops the packed bits the previous walk left in memory rather than merging into them - export one variant before starting the next, since a second variant's tiles would otherwise sit on top of a first one's.
* **River / valley carve** `[Ctrl+J]`: drop points, `[Enter]` cuts the bed plus optional water.
* **Heightmap import** (Map menu): stretch a PNG over a marked rectangle.
* **Objects follow the terrain** as you sculpt `[Ctrl+Q]`.

## Texturing `(Ctrl+T)`

* **Multi-layer alpha paint** `[LMB]`, erase that texture `[Ctrl+LMB]`, strip a layer `[X]`.
* **Pick texture** `[N]`, pipette `[P]`, choose layer `[Shift+scroll]`, isolate layer `[I]`, dither `[J]`.
* **Procedural ground fill** `[Ctrl+G]`, **road tool** `[Ctrl+R]`, **slope auto-paint** `[Ctrl+P]`, **chunk-seam blend** `[Ctrl+L]`, copy / paste chunk textures `[Ctrl+C]` / `[Ctrl+V]`.

## Doodads and WMOs `(Ctrl+D / Ctrl+W)`

* **Transform gizmo:** drag the centre to move, rings to rotate, scale handle on doodads. Pixel-accurate picking on `[LMB]`.
* **Asset drawer** with search, thumbnails, and favorites `[N]`; spinning 3D preview `[Shift+click]`.
* **Armed placement:** place `[LMB]`, lift `[PgUp]` / `[PgDn]`, collision toggle `[O]`, random yaw `[R]`, align to ground `[L]`.
* **Copy / paste** `[Ctrl+C]` / `[Ctrl+V]`, delete `[Del]`, context menu `[RMB]`.
* **WMO interior editing** (Map menu): open a WMO on its own, drop furniture into its doodad sets, save back.
* **Export** any doodad M2 to OBJ plus textures (drawer right-click).

## Water `(Ctrl+U)`

* **Click a liquid** to select the whole body, as far as the bed lets water through: a neighbour at a
  different height joins the selection wherever the ground under the shared boundary sits under the
  water, so every group a run of clicks left behind comes back as one selection and one re-level
  reaches all of it, while a dam or a waterfall lip keeps its pool apart. `Join bodies across
  heights` drops that bed test. Re-level by `[scroll]` (coarse with `[Shift]`) or drag the height gizmo.
* **Place new water** `[Ctrl+N]`, remove `[Del]`, set the type (water, ocean, magma, slime).
* **The surface is one absolute height, not a fresh reading per click.** The first click takes it from the terrain under the cursor; every later click reuses it, so walking the brush along a long river keeps one level instead of leaving one group of chunks per click at the height of wherever you clicked. `[scroll]` then dials that height, `[Ctrl+scroll]` the brush.
* **The surface also walks the bed**: after the brush fills the chunks it touches, the level flows into the neighbour chunks whose boundary with the water sits below it, up to **Flow past the brush** chunks (0 = brush only). A bank or a waterfall lip that rises above the surface stops it, so a river gets filled to the next rapid without leaking sideways over a flat shore. `Extend along bed` walks the same rule further from whatever you selected, so pressing it again keeps following the river.
* **The left sidebar swaps in while the tool is active**, like the Shadows sidebar, and holds: the four liquid types plus **Place liquid**, the **level** box (the one height the next click writes, and the height a re-level goes to), **Set level**, **Level to cursor** (level the body to the shoreline you click), **Extend along bed**, **Keep each chunk's own height** (off = the selection becomes one flat plane, which is what welds separately placed groups of a river onto one level), **Join bodies across heights** (one click selects the whole connected liquid whatever heights its parts sit at, so one re-level reaches all of it) and **Flow past the brush** and **Lift above terrain** (how far a click sits over the ground when the level is still auto).

## Zones and lighting `(Ctrl+A)`

* **Click a chunk** to inspect its AreaId; pick an id `[middle-click]` or run the new-zone wizard `[N]`; `[Shift+drag]` paints a rectangle. Colour-coded chunk overlay.
* **Force always-night** on a continent's light zones (Map menu).

## Taxi and transports `(B)`

* **Click a path**, drag waypoints, new route / zeppelin / boat `[N]`.
* **Draw by flying:** drop a waypoint at the camera `[MMB]`, passenger stop `[Shift+MMB]`, finish `[Enter]`. Per-waypoint stop / teleport editor on `[middle-click]`, altitude `[PgUp]` / `[PgDn]`.
* **Exports** the taxi DBCs plus flightmaster and transport SQL; a built-in checker catches the cases that crash the taxi map.

## Live server data (toolbar, needs the world DB)

* **NPCs:** spawn the real creature models for the loaded map, with correct skins, hair, and geosets. Click one to see its patrol.
* **Herbs and veins:** gathering nodes from gameobject spawns, classified by Lock.dbc.

## Maps and tiles (Map menu)

* **Build a blank map** from scratch (WDT, Map.dbc, ADTs). Add a tile at the camera to extend a map.

## Export and deploy (Project menu)

* **Export to MPQ:** rebuilds the edited ADTs, patches the WDT, regenerates minimaps, bundles Map.dbc, AreaTable.dbc, and the taxi DBCs. If a tile's only change is its shadow map, the original `.adt` bytes are patched instead of rebuilt — MCSH payloads are rewritten in place, or an MCSH is inserted where a chunk had none — and the result is re-parsed and compared against the edited tile (shadow maps and a chunk's shadow flag aside) before shipping; a tile that fails that check falls back to the full rebuild. A **whole-map bake** ships through that same patch: its tiles are never held as parsed ADTs, so what is exported is the packed MCSH payload per changed chunk, written straight into the archive's own bytes (no re-parse proof is possible there, and nothing but MCSH can move); a tile the user also edited goes through the proof-carrying path above instead, which keeps their other edits.
* **Writes** cmangos server .map grids and a placeholder mmap so new maps load. Merge MPQs.
* **Deploy:** validate, merge into the client patch slot, copy DBCs and .map to the server, optional flightmaster SQL apply, optional mangosd restart (saved profiles).
* **Project files (.wmproj)** carry tiles, zones, routes, WMO overrides, and camera. Save `[Ctrl+S]`, load `[Ctrl+O]`.

## View and misc

* **Message log**: the status bar keeps only the newest message, so several of them in a row used to flash past each other. The **Log** button in the status bar opens a panel over the viewport corner listing every message this session made, with a time stamp, newest first and scrollable; a burst of the same message collapses into one line with **×N**. Click the button again to close it (the log keeps collecting while hidden), and **Clear** empties it. Live readouts such as the streaming tile count stay on the status bar only, so they cannot bury the real messages.
* **Minimap** `[M]`, **wireframe** `[F]`, **debug views** `[G]`, **doodads on / off** `[T]`, **WMOs on / off** `[Y]`.
* **Doodad animation on / off** `[V]`.
* **Undo** `[Ctrl+Z]` / **redo** `[Ctrl+Y]`, **screenshot to clipboard** `[Ctrl+Shift+P]`, **full key sheet** `[F1]`.
* **Custom MPQ reader;** load / unload archives, and the database connection panel (File menu).
* **Loading screen:** opening the app or choosing another map spends a few seconds bringing a whole map out of the archives, and while that work is still waiting the client's own loading screen is drawn over the viewport instead of the half-built world.
