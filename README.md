# Multi-Transparent

A Unity URP renderer feature that renders transparent objects in multiple layers, where **each layer can sample a snapshot of everything rendered before it** — including previously drawn transparent layers. This enables grab-pass style effects (refraction, frosted glass, distortion) that stack correctly across several overlapping transparent surfaces, which a single `_CameraOpaqueTexture` cannot do.

## Requirements

- Unity **6000.0.36f1** or later
- Universal Render Pipeline (URP) **17.0.3** or later
- **Render Graph enabled** — the feature is implemented with the Render Graph API only. Do not enable *Compatibility Mode (Render Graph Disabled)* in URP settings.

## Installation

The feature ships as an embedded UPM package:

```
Packages/com.genkisasaki.multi-transparent/
├── package.json
└── Runtime/
    ├── MultiTransparent.Runtime.asmdef
    └── MultiTransparentFeature.cs
```

To use it in another project, copy the `com.genkisasaki.multi-transparent` folder into that project's `Packages/` directory. Unity detects embedded packages automatically; no `manifest.json` edit is needed.

## How it works

`MultiTransparentFeature` injects one pass sequence (default: at `BeforeRenderingTransparents`):

1. **Pre-transparent draw** *(optional)* — renders transparent objects on `Pre Transparent Layer` within the queue range `[Pre Transparent Queue Min, Max]`. Use this for transparencies that should appear *behind* the layered surfaces but must not be part of the snapshots' layering logic.
2. **Initial grab** — copies the current camera color into a (downscaled) texture and binds it globally as `_TransparentBackground`.
3. For each entry in `Layer Queues`, ordered back to front:
   - **Draw layer** — renders objects on `Transparent Layer` whose material Render Queue equals that exact value. Their shaders can sample `_TransparentBackground`.
   - **Grab** *(skipped after the last layer)* — snapshots the camera color again, so the next layer sees all previous layers in `_TransparentBackground`.

Snapshots are rendered at `Background Scale` resolution (default 0.5) with bilinear filtering to save bandwidth.

## Setup

1. Create dedicated layers (e.g. `TransparentLayered`, and optionally `PreTransparent`).
2. In the URP Renderer asset (`Assets/Settings/PC_Renderer.asset`), **remove those layers from the Transparent Layer Mask** — otherwise URP draws the objects a second time.
3. Add the **Multi Transparent Feature** to the renderer's *Renderer Features* list.
4. Assign the layers in the feature settings and list the Render Queue values you use in `Layer Queues` (default `2898, 2899, 2900`).
5. Put each transparent object on the dedicated layer and set its material's Render Queue to one of the listed values — lower = drawn earlier (further back).

### Settings

| Setting | Default | Description |
| --- | --- | --- |
| Pre Transparent Layer | None | Layer of transparencies drawn before the layered sequence. |
| Pre Transparent Queue Min / Max | 2501 / 2897 | Render Queue range for the pre-transparent draw. |
| Pre Transparent Writes Depth | off | Enable only if a pre-transparent material uses `ZWrite On`. |
| Transparent Layer | None | Dedicated layer holding the layered transparent objects. **Required.** |
| Injection Point | BeforeRenderingTransparents | Where the pass sequence runs. |
| Layer Queues | 2898, 2899, 2900 | Exact Render Queue values, back to front. One draw + grab per entry. |
| Shader Tags | UniversalForward, SRPDefaultUnlit | `LightMode` tags matched when drawing the layers. |
| Layers Write Depth | off | Enable only if layered materials use `ZWrite On`. |
| Background Scale | 0.5 | Resolution scale of the snapshots (0.5 = quarter pixel count). |

## Sampling the background in a shader

The snapshot is bound as a global texture, so any shader on a layered object can read it with screen-space UVs:

```hlsl
TEXTURE2D_X(_TransparentBackground);
SAMPLER(sampler_TransparentBackground);

// In the fragment shader:
float2 screenUV = input.positionCS.xy / _ScaledScreenParams.xy;
// Offset screenUV here for refraction/distortion effects.
half4 background = SAMPLE_TEXTURE2D_X(_TransparentBackground,
    sampler_TransparentBackground, screenUV);
```

In Shader Graph, add a *Texture 2D* property named `_TransparentBackground`, disable *Exposed*, and sample it with the *Screen Position* node as UV.

## Notes

- The feature runs for Game and Scene view cameras only.
- `_TransparentBackground` is rebound before every layer, so a shader always sees the most recent snapshot; it never contains the layer currently being drawn.
- Because snapshots are downscaled, strong refraction offsets may show slight blur; raise `Background Scale` to 1.0 for full resolution at higher cost.

## License

See [LICENSE](../LICENSE).
