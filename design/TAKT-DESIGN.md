# TAKT — Design Package

Direct haptics bridge · WASAPI exclusive mode · Dan Suzuki product family (LUMEN · TAKT · LICHT · Telemetra)

## Name

*Takt* (de): beat, cycle, clock timing — as in *Taktfrequenz*, *Taktgeber*. The app's entire value proposition is timing; the name is the pitch. Tagline options:

- EN: `// takt — direct haptics bridge`
- DE: `// takt — der Taktgeber für deine Haptik`

## Icon

**Concept:** a clock trace. Two periods of a square wave on a 24×24 grid, stroke-based, rounded caps/joins — the literal output of a Taktgeber, and the visual shorthand every embedded engineer reads instantly. Sibling to the LICHT prism: same grid, same stroke weight, same currentColor discipline.

| File | Use | Notes |
|---|---|---|
| `takt-icon-mono.svg` | Workhorse. UI, docs, README | `currentColor`, stroke 1.75 |
| `takt-icon-small.svg` | Favicon, tray, ≤20 px | Single pulse, stroke 2.25 |
| `takt-icon-color.svg` | Hero sizes, marketing | Active pulse in Ultraviolet, rest `currentColor` |
| `takt-app-tile.svg` | Windows app icon, installer, store | 512 px rounded square (r=115, 22.5 %), Ink bg, graticule, glowing UV trace |

**Geometry (mono):** `M2.5 16.5 H6.5 V7.5 H11.5 V16.5 H16.5 V7.5 H21.5` — low rail y=16.5, high rail y=7.5, vertically centered on the grid, ends high (clock keeps running).

**Do:** tint via `currentColor`; keep rounded caps; keep the trace bare.
**Don't:** add a container/circle around the mono icon; use Amber Gold anywhere in TAKT; scale the color variant below 20 px (use small variant).

## Color

| Token | Hex | Role |
|---|---|---|
| Ultraviolet | `#7059DD` | Brand accent, active pulse, links |
| Ink | `#0B0D12` | Dark background |
| Panel | `#12151D` | Dark surface |
| Graticule | `#1C2030` | Lines, dividers, scope grid |
| Trace | `#E8EAF0` | Foreground on dark |
| Paper | `#F5F6F8` | Light background |

Amber Gold `#F59E0B` is **reserved** for Telemetra pro-tier surfaces. TAKT never uses it — keeps the "pro" signal unambiguous when TAKT folds into Telemetra later.

## Typography

- **Wordmark:** Archivo, weight 800, width 87.5, letter-spacing +9 %, all caps: **TAKT**
- **Eyebrows / data / code-comment headers:** DM Mono (`// takt` + blinking block cursor, per dansuzuki.com convention)
- **UI body:** Inter

## Lockups

1. Wordmark alone — headers, video end cards
2. Icon (mono, accent-tinted) + wordmark, 14 px gap, optically centered — app title bar, site nav
3. Code-comment lockup — `// takt — direct haptics bridge` — READMEs, footers, lower thirds

## Files

- `takt-icon-mono.svg` · `takt-icon-small.svg` · `takt-icon-color.svg` · `takt-app-tile.svg`
- `takt-design-preview.html` — all of the above rendered at 14–256 px, dark/light, tint demo, tokens
- For the Windows `.ico`: rasterize `takt-app-tile.svg` at 256/64/48/32 and `takt-icon-small.svg` at 24/16, bundle with ImageMagick or `png2ico`.
