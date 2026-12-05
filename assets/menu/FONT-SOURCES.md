# Menu typeface

The main menu draws its rows and headings in **Cinzel** (Regular), through the game's own FreeType glyph cache; dense text (fields, details,
status lines) keeps MeitouClient's interface font. The wordmark in `crossroads-logo.png` is an image, not a font.

- Font file and licence: [assets/fonts/cinzel](../fonts/cinzel) (`Cinzel-VariableFont_wght.ttf`, `OFL.txt`, `FONTLOG.txt`, `METADATA.pb`).
- Provenance, pinned commit and hashes: [assets/fonts/cinzel/SOURCE.md](../fonts/cinzel/SOURCE.md).
- Licence: SIL Open Font License 1.1 (The Cinzel Project Authors). Keep `OFL.txt` with any redistributed copy.
- Official sources: <https://fonts.google.com/specimen/Cinzel>, <https://github.com/google/fonts/tree/main/ofl/cinzel>,
  <https://github.com/NDISCOVER/Cinzel>.

The game never downloads fonts at run time. For languages Cinzel does not cover, choose a compatible, openly licensed fallback and test
missing glyphs, focus indicators and layout.
