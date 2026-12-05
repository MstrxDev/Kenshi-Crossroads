# Main-menu artwork

The moonlit desert, the lone katana, the distant ruins and the wordmark "KENSHI CROSSROADS — Every journey leaves a mark." are the visual
identity of Kenshi: Crossroads. Licence: [LICENSE.md](LICENSE.md) (CC BY 4.0, trademarks excluded).

| File | Size | Use |
|---|---:|---|
| `crossroads-background.png` | 3840 × 2160 | Background for windows taller than 941 lines (an upscale of the native background) |
| `crossroads-background-native.png` | 1672 × 941 | Background at its native resolution |
| `crossroads-logo.png` | 675 × 198 | Transparent wordmark, arc, rules and tagline (branding, not a button; accessible name "Kenshi: Crossroads") |
| `crossroads-selection.png` | 590 × 81 | Transparent brushstroke behind the focused menu row |
| `FONT-SOURCES.md` | — | Where the menu typeface comes from |

`tools/Crossroads.Play.targets` publishes these files beside the game client (`crossroads/menu`); the menu code is
`src/Crossroads.Replica/Client/ReplicaFrontend.cs` and `ReplicaMenuArt.cs`.

## Design notes for contributors

- Keep the composition: moonlit desert, rocky sand, distant ruined structures, blue-grey clouds, the weathered katana on the right. No extra
  characters, no bright sunset, no framed buttons.
- Palette (guidance, not exact samples): deep charcoal `#151B1F`, slate `#343F45`, aged ivory `#E1D8C6`, inactive text `#C9BDA7`, subdued sand
  `#B5A48A`, selected text `#171B1E`.
- Layout at 1920 × 1080, scaled by window height: wordmark at about (92, 46), 775 × 227; menu rows from x 136, first row centred at y 375, about
  66 px apart; the brushstroke about 678 × 93 under the focused row only. The background covers the window without stretching and keeps the
  katana and the moon when cropped.
- Replacement artwork should keep these proportions (775 × 227 for the wordmark, 678 × 93 for the brushstroke); higher resolution is welcome.
- Menu text is drawn by the game in Cinzel, on top of the brushstroke; the images carry no menu labels.
