# AcrylicXIV

Acrylic-style blur behind the native game UI — the world blurs while the UI itself stays crisp.

AcrylicXIV captures the scene at a native UI command boundary, prepares blur offscreen, and composites it beneath the UI using per-pixel coverage. Only the world *behind* semi-transparent windows and panels is blurred. The UI on top stays sharp.

<img height="300" alt="image" src="https://github.com/user-attachments/assets/a6ed13f3-d66d-46f4-81ef-bc6d38dac9a1" />
<img height="300" alt="image" src="https://github.com/user-attachments/assets/6d3186ae-aa2e-4a97-b557-0c33fb368d3c" />
<img height="300" alt="image" src="https://github.com/user-attachments/assets/24309b37-e157-4c71-8da8-5ab20cb87860" />

## Features

- **Blur only under the UI** — the world behind panels is blurred; everything drawn on top stays crisp.
- **Two blur kernels** — Kawase (cheapest, smoothest) or Gaussian (steadier, especially on text), each with its own strength.
- **Acrylic material** (all optional, toggled per effect):
  - **Grain** — fine noise for an acrylic look (soft or sharp).
  - **Tint** — sepia-style recolour that keeps detail.
  - **Distortion** — wavy, glass-like warp.
  - **Adjust** — brightness / saturation / contrast.
- **Transparency-aware** — start / full alpha thresholds control how UI opacity fades the blur in.
- **Skip full-screen covers** — keep maps, menus and loading screens sharp, then fade acrylic smoothly back in.
- **Skip UI fades** — use the game's native fade state to keep zone transitions sharp, with an adjustable recovery fade.
- **Exclude nameplates** — prevent nameplates, HP bars, and target arrows from triggering the effect. Windows still blur the ones behind them, except for the current target's nameplate, which the game draws together with ordinary UI.
- **Exclude floating text** — independently prevent floating text from triggering the effect.

## Usage

Open the settings window from the plugin installer, or:

| Command | Action |
| --- | --- |
| `/acrylic` | Open settings |
| `/acrylic on` \| `off` \| `toggle` | Turn the blur on / off |
| `/acrylic status` | Show the latest render diagnostics, including the frame's scene target |
| `/acrylic diag` | Toggle periodic diagnostic logging |

## Notes

- Window fades follow native opening and closing tweens without dimming static HUD elements. A steady overlapping window keeps its usual effect.

- The blur only applies *beneath* the UI — it can't blur between overlapping windows.
- All GPU work runs on the game's render thread, so it doesn't race the renderer.
- REST effects run before scene capture through an invisible native UI beacon. Redirected native UI, including Gaolbreak, supplies coverage through observed render-target transitions. If a valid boundary or coverage source is unavailable, Acrylic skips the effect.

## License

AGPL-3.0-or-later.
