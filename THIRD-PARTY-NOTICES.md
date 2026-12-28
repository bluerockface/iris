# Third-party notices

Iris is built with [CushtyUI](https://github.com/Geevo/CushtyUI) (`MIT AND MPL-1.1`). CushtyUI incorporates C# ports of or data from the following third-party libraries:

| Library | Release | Used for | Licence |
| --- | --- | --- | --- |
| [FreeType](https://gitlab.freedesktop.org/freetype/freetype) | 2.14.3 | Font loading, hinting, and rasterizing | FreeType License (FTL) |
| [HarfBuzz](https://github.com/harfbuzz/harfbuzz) | 14.1.0 | Text shaping and color glyph painting | MIT ("Old MIT") |
| [Unicode Character Database](https://www.unicode.org/ucd/) | 17.0.0 | Bidi, line-breaking, and shaping tables | Unicode License V3 |
| [stb_image](https://github.com/nothings/stb) | SDL_image 3.4.8 copy | JPEG decoding | MIT or public domain |
| [libwebp](https://chromium.googlesource.com/webm/libwebp) | SDL_image 3.4.8 copy | WebP decoding | BSD 3-Clause |
| [Hunspell](https://github.com/hunspell/hunspell) | 1.7 | Spelling dictionaries (unused by Iris; omitted by NativeAOT) | MPL 1.1 |

## FreeType

Portions of this software are copyright © 2026 The FreeType Project (www.freetype.org). All rights reserved.

## Unicode, HarfBuzz, libwebp, and stb_image

The full license texts distributed with CushtyUI are included in the restored `CushtyUI` NuGet package (`THIRD-PARTY-NOTICES.md` and `licences/MPL-1.1.txt`).

## Hunspell (MPL 1.1)

Iris does not use CushtyUI's `SpellChecker` API, and NativeAOT trims the Hunspell-derived files from published binaries. If you build or redistribute with those components enabled, their source is located in `src/CushtyUI.Components/Spelling` at https://github.com/Geevo/CushtyUI under the Mozilla Public License 1.1.
