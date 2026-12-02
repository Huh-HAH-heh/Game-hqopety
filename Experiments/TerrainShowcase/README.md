# RimClone — 3D Voxel Terrain Showcase

A standalone visual test bed for the sparse 0.1 m voxel field and the experimental
procedural-base + sparse-edit raymarch renderer. It does not launch the simulation
or modify the normal game's voxel save/settings.

## Run

From the repository root, run:

    dotnet run --project .\Experiments\TerrainShowcase\TerrainShowcase.csproj -c Release

The window opens directly in the fullscreen raymarch backend. Press **F10** to
switch to the normal voxel mesh renderer; press it again to return to raymarch.

## Scene

The 384 × 384 m map uses a clean smooth base profile and sparse 3D edits.
The normal game's procedural surface noise/cave detail is disabled only for this
visual test, so base terrain and edited 3D shapes can be inspected separately.
- a 144 m through-tunnel;
- an enlarged underground chamber beneath a solid roof;
- a vertical shaft from the chamber to above the surface;
- a detached rock body and a narrow connecting bridge.

The scene is intentionally compact so shader and visual validation can be done
without generating the full 2304 × 2304 m game world. It uses the production
WorldMap, SparseVoxelField, edit-brick export, atlas packing and shader path.

## Controls

- **F10** — switch raymarch / voxel-mesh backend;
- **F1** — toggle the raymarch horizontal cut plane;
- **F2** — toggle sparse edits off/on to isolate the base surface;
- **Ctrl + mouse wheel** — raise/lower the cut plane;
- **WASD** — move the camera focus;
- **Shift + RMB drag** — orbit;
- **MMB drag** — pan;
- **Mouse wheel** — zoom;
- **T** — reset top-down camera;
- **Esc** — open viewer settings / exit.

The F1 cut plane clips terrain above the selected height and exposes the interior field; it is a raymarch-only diagnostic, not a permanent world edit.

The HUD reports FPS, frame time, edit-brick count, CPU edit-data size, base-detail
mode and whether sparse edits are active. Raymarch traversal visits each 16³
edit-brick boundary and samples at 10 cm inside edited bricks, so detached
objects and edited passages cannot be skipped by a large base-field step.
The viewer settings profile is isolated at:

    %LOCALAPPDATA%\RimClone\TerrainShowcase

Showcase edits are transient and are never loaded from or saved to the game world.

## Validation boundary

CPU parity tests cover base/edit density, interpolation and normals, but they do
not compile or execute the fragment shader on a graphics driver. The showcase is
the manual GPU validation step; FPS and physical VRAM must be recorded on the target PC.