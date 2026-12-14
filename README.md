# DOTsAlpha

Tuanjie DOTS sample using Entities, Entities Graphics, Burst jobs, and the Universal Render Pipeline (URP). The sample spawns a grid of cubes that rotate in place and smoothly change color through per-entity material properties.

## Environment

- Tuanjie Editor **1.5.3**, with recorded Unity compatibility version **2022.3.55t4** (`ProjectSettings/ProjectVersion.txt`).
- Entities **1.3.15**, Entities Graphics **1.3.2**, and URP **14.1.0** (`Packages/manifest.json`).
- TextMeshPro is embedded in `Packages/com.unity.textmeshpro`.
- Unity MCP is included as a Git dependency; package restoration requires access to its GitHub repository and the configured package registry.

## Open the project

1. Clone this repository.
2. Open the project with Tuanjie Editor **1.5.3** (recorded Unity compatibility version: **2022.3.55t4**).
3. Allow the Editor to restore packages and import assets.
4. Open `Assets/Scenes/SampleScene.scene` and allow its auto-loaded `ECSWorld` SubScene to finish importing/baking.
5. Press Play to view the rotating, color-changing cube grid.

## Sample configuration

Open `Assets/Scenes/SampleScene/ECSWorld.unity` through the SubScene and select `CubeSpawner` to edit `CubeSpawnerAuthoring`. The saved scene values differ from the component's C# defaults:

| Field | Saved scene value | Purpose |
| --- | --- | --- |
| `CubePrefab` | `Assets/Prefabs/Cube.prefab` | Renderable prefab with `CubeMovementAuthoring` |
| `Rows` / `Columns` | `50` / `50` | Spawns 2,500 cubes once per runtime world |
| `Step` | `1.5` | Spacing on the XZ plane; Y remains zero |
| `RoundSpeedRange` | `(-5, 5)` | Random angular speed in radians per second |
| `ColorChangeSpeed` | `5` | Color transition speed multiplier; `0` pauses transitions |
| `Seed` | `12345` | Seed used to initialize per-entity random state |

Each color transition has a base duration of 2–4 seconds, scaled by `ColorChangeSpeed` (approximately 0.4–0.8 seconds at the saved value of `5`). Colors interpolate with `smoothstep`, starting from the baked material color on the first transition.

The current `CubeMoveSystem` updates rotation and color only; it does not translate cubes. Its random-state write-back (`movement.Rng = random`) is currently commented out, so successive color targets are not a continuously advancing random sequence.

## Code and assets

- `Assets/Scripts/CubeSpawnerAuthoring.cs`: spawner configuration, `CubeSpawner` data, and its baker. Baking clamps rows/columns to at least 1, spacing to at least 1, color speed to at least 0, and seed to at least 1.
- `Assets/Scripts/CubeMovementAuthoring.cs`: `CubeMovement` runtime data and a baker that adds `URPMaterialPropertyBaseColor` from the prefab material's `_BaseColor` (converted to linear color, or white as a fallback).
- `Assets/Scripts/CubeSpawnSystem.cs`: reads a single `CubeSpawner`, instantiates `Rows * Columns` entities in bulk, assigns grid positions and random rotation settings, then disables itself.
- `Assets/Scripts/CubeMoveSystem.cs`: schedules a Burst-compiled parallel `IJobEntity` for rotation and color transitions, preserving the system's job dependency.
- `Assets/Materials/CubeMat.mat` and `CubeSG.shadergraph`: cube material and shader; keep `_BaseColor` compatible with the ECS material property.
- `Assets/Settings/Rendering/`: URP pipeline, renderer, and post-processing assets.

## Playground window

In `Assets/StarterAssets/ThirdPersonController/Scenes/Playground.unity`, the main camera includes `Scene02` in its Culling Mask. The Opaque and Transparent Layer Masks on `Game_URP_Renderer` exclude that layer from the main color passes. The `ObjectsBehindWindowRendererFeature` reuses the main camera's culling results and draws `Scene02` with two Forward passes before the window is drawn. Both passes use `WorldWindowRT02` for color and depth. If you assign a different **Target Texture**, give it a depth buffer and update the window material's `_ReflactionMap` texture to match.

## GPU particle demo

Open `Assets/StarterAssets/ThirdPersonController/Scenes/Playground.unity` and enter Play Mode. Select `GPUParticleEmitter` to set the pool size with **Max Particles** before enabling the component. **Emission Rate** is the fraction of that pool emitted per second. At the default `0.25`, the scene requests 2,500 births per second from its 10,000-slot pool. Set **Target Camera** to choose the camera that draws the particles. If left empty, the demo uses the camera tagged `MainCamera`.

Each `GPUParticleSystem` creates a `GPUParticle` instance with its own GPU buffers when enabled and releases it when disabled. The **GPU Particle Renderer** feature on `Game_URP_Renderer` schedules simulation, emission, culling and indirect drawing in one pass before transparent objects. Simulation runs at most once per frame, when the selected camera renders the emitter's layer with this feature enabled.

Simulation and culling compact particle indices with a wave prefix sum and group-shared memory. Each group reserves a contiguous range with one global atomic add per nonempty output list. Devices without wave support use a group-shared scan. Emission reserves ranges in the Dead List and next Alive List before dispatch. A single culling dispatch writes the Visible List and updates the instance count for `CommandBuffer.DrawMeshInstancedIndirect`.

**Log Frame Ids** is enabled by default on **GPU Particle Renderer**. In Play Mode, the feature inserts one `AsyncQueueSynchronisation` fence at the end of the first render context each frame that includes a game camera using this renderer. This works even without visible particles and requires graphics fence and async compute support.

For example, `cpuFrame=120, gpuCompletedFrame=118, frameGap=2` means that on CPU frame 120, the latest confirmed GPU fence was from frame 118. The last two fields are `-1` until a fence passes. The gap measures queue progress. Display timing is outside this measurement. Turn off **Log Frame Ids** to silence the frame logs while keeping `CpuFrame`, `GpuCompletedFrame` and `FrameGap` available.

**Depth Culling** is enabled by default on **GPU Particle Renderer**. For a full-viewport, non-XR Base camera with fixed resolution and MSAA disabled, the pass reads URP's global `_CameraDepthTexture`. All emitters share the farthest depth in each 8×8 pixel tile for that camera. The shader checks partially covered tiles at pixel resolution when needed and culls a billboard only if its entire projected rectangle is behind the scene depth. Quads crossing the near or far plane use the regular depth test. Turning off **Depth Culling** or using an unsupported camera configuration keeps frustum culling and skips depth reduction.

To check particle counts on devices with async GPU readback, uncomment the `RequestDrawCountReadback` block in `GPUParticle.Draw`. It samples `instanceCount` about once per second independently of frame logging. Put an opaque depth-writing object between the camera and the whole emitter. Toggle **Depth Culling** on the renderer feature and compare `instanceCount` in the Console. With depth culling enabled, full occlusion should reduce the count to zero while the particles continue to simulate.

## Development and validation

From the repository root in PowerShell, set `$Editor` to the installed Tuanjie Editor executable and open the project:

```powershell
& $Editor -projectPath .
```

Unity Test Framework is available, but there are currently no project-specific tests under `Assets/Tests`. The embedded TextMeshPro package includes its own tests. Close the interactive Editor before running batch tests against this checkout:

```powershell
& $Editor -batchmode -projectPath . -runTests -testPlatform EditMode -testResults TestResults.xml -logFile test.log
```

Use `-testPlatform PlayMode` for runtime tests. In manual Play Mode validation, check that 2,500 cubes are spawned once, positions remain fixed, rotation and color transitions run, and the Console has no errors. Set `ColorChangeSpeed` to `0` before entering Play Mode to check that color transitions pause while rotation continues.

For a player build, add `Assets/Scenes/SampleScene.scene` in **File > Build Settings** and build for the intended platform. The build scene list is currently empty, and no custom build script is provided.

## Source control

`Assets`, `Packages`, and `ProjectSettings` are tracked, including asset `.meta` files and the embedded TextMeshPro package. Unity caches, local Editor preferences, builds, and generated IDE project files are excluded.
