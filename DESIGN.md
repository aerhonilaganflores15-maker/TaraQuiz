# TaraQuiz — Design System & UI Constitution (`DESIGN.md`)

## 1. Taste Profile
- **Vibe:** Modern 2026 Gen-Z Academic Bento — airy, focused, tactile, friendly (NOT flat Gizmo black-and-white, NOT generic AI purple-gradient SaaS).
- **Density:** Zoomed-out, spacious (`13.5px` base body, generous whitespace, calm scanning).
- **Boldness:** Balanced editorial + sharp teal/ember accents. No neon rainbow soup.
- **Motion:** Purposeful GPU-accelerated 3D morph transitions (`280ms–340ms cubic-bezier(0.22, 1, 0.36, 1)`), subtle hover lifts (`translateY(-2px)`), shimmer skeleton → live text streaming. Always honor `prefers-reduced-motion: reduce`.

## 2. Signature Color Tokens (Light & Dark)
| Token | Light Mode | Dark Mode | Usage |
|---|---|---|---|
| `--tz-bg` | `#F3FAF8` | `#081214` | App canvas (Soft Jade Frost / Deep Obsidian-Teal) |
| `--tz-surface` | `#FFFFFF` | `#0F1D20` | Primary bento cards, inputs, panels |
| `--tz-surface-2` | `#F8FCFB` | `#132528` | Subtle nested blocks, table headers, secondary controls |
| `--tz-glass` | `rgba(255,255,255,0.82)` | `rgba(15,29,32,0.82)` | Sticky topbar, AI command bar, drawers ONLY (`backdrop-filter: blur(14px)`) |
| `--tz-main` | `#0F766E` | `#14B8A6` | Primary brand action, active nav, progress ring |
| `--tz-main-deep` | `#115E59` | `#0D9488` | Hover/pressed primary state |
| `--tz-mint` | `#14B8A6` | `#2DD4BF` | Secondary highlight, completed topic nodes |
| `--tz-mint-soft` | `rgba(20,184,166,0.12)` | `rgba(45,212,191,0.14)` | Highlight pills, Mint-Teal keyword markers |
| `--tz-accent` | `#F97316` | `#FB923C` | Streak flame, urgent badges, active generation pulse |
| `--tz-accent-soft` | `rgba(249,115,22,0.12)` | `rgba(251,146,60,0.16)` | Streak/due chip backgrounds |
| `--tz-ink` | `#0F2424` | `#EBF7F5` | Primary text (never raw `#000`/`#fff`) |
| `--tz-muted` | `#5B7272` | `#8EA8A6` | Secondary labels, captions (≥ 4.5:1 contrast) |
| `--tz-line` | `rgba(15,118,110,0.13)` | `rgba(45,212,191,0.13)` | Hairline borders |
| `--tz-line-strong` | `rgba(15,118,110,0.28)` | `rgba(45,212,191,0.34)` | Focus borders, command bar, popovers |

## 3. Mascot Rule (Non-Negotiable)
- **Original `TaraOwlMascot.razor` SVG ONLY:** Warm chocolate brown (`#7c4727` / `#583018`), sunset-orange facial disc (`#f8b25d` / `#e37c24`), cream belly (`#fce0be` / `#ebb988`), existing poses (`wave`, `read`, `think`, `fly`, `cheer`, `trophy`).
- **NEVER** recolor TaraOwl green, teal, or purple. Let the UI adapt around the mascot's warmth.

## 4. Typography System
- **Display / Headings:** `Plus Jakarta Sans` (`700–800`, `letter-spacing: -0.02em`, solid `--tz-ink` — NO gradient-clipped heading text).
- **UI & Body:** `Inter` (`400–600`, `13.5px` base, `line-height: 1.5`).
- **Code / Formulas / Shortcuts:** `JetBrains Mono` (`500–700`, `0.82rem–0.85rem`).

## 5. Iconography System (Anti-AI-Slop Rule)
- **Ban raw emojis as structural UI icons** in navbars, buttons, sidebar items, card tiles, tabs, and toolbars.
- Use a single uniform **SVG stroke icon component (`<TaraIcon Name="..." />`)** following Lucide geometry: `viewBox="0 0 24 24"`, `fill="none"`, `stroke="currentColor"`, `stroke-width="1.75"`, `stroke-linecap="round"`, `stroke-linejoin="round"`.
- Emojis are allowed ONLY for user-generated chat text, streak fire flavor if styled cleanly, or optional playful reaction chips — never inside icon tiles.

## 6. Geometry, Depth & Layout
- **Radii:** Cards `14px–16px`, buttons/inputs `10px–12px`, pills/chips `8px–10px` (avoid bulky black capsule ovals).
- **Shell:** Left rail `244px` | Fluid center (`max-width: 1380px`) | Right contextual bento rail `294px` (collapses `< 1120px`; mobile bottom nav `< 820px`).
- **Glassmorphism Restraint:** Use `backdrop-filter: blur(14px)` ONLY on sticky topbar, sidebar rail, command bar, and drawers — keep regular cards crisp opaque `--tz-surface` for speed and legibility.

## 7. Anti-AI-Slop & Accessibility Audit Rules (Impeccable + Vercel Guidelines)
- **Zero Gradient Text Headings:** Solid `--tz-ink` or single accent span only.
- **Zero Missing Async States:** Every AI/DB action button must show a loading spinner/skeleton, disable double-clicks, and render clear inline error + retry feedback.
- **Touch Targets:** Minimum `44px × 44px` effective tap area on mobile controls.
- **Icon Buttons:** Always include `aria-label` + visible `:focus-visible` ring (`2px solid var(--tz-main)`).
- **Zoom Safety:** NEVER set `user-scalable=no` or `maximum-scale=1` in viewport meta.
- **Tabular Numbers:** Use `font-variant-numeric: tabular-nums` on timers, scores, XP, Coins, streaks, and leaderboard ranks so digits never jitter.
- **No Unbounded Walls of Text:** Reviewer reader max measure `760px` with clean hierarchy and Mint-Teal keyword highlights.