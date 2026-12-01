# LUMOS-App-Browser

Web browser application for [LUMOS](https://github.com/Open-System-Query/lumos).

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/preview.png" alt="LUMOS Browser" width="280" />
</p>

---

## Features

- Multi-tab web browsing with address/search bar, find-in-page, bookmarks, and browsing history.
- Text selection, copy, and link actions integrated with the system clipboard and keyboard.
- Pin websites as Start tiles and capture live page previews for the Browser tile.

## Manifest

| Field | Value |
| --- | --- |
| **App ID** | `browser` |
| **Category** | Internet |
| **Permissions** | `hardware.network` |
| **SDK Services** | `Display`, `Storage`, `System`, `WebView` |

## Storage

- `/data/lumos/bookmarks.cfg`: saved bookmarks
- `/data/lumos/browser_history.cfg`: visited URLs
- `/data/lumos/browser_tile_preview.png` and `/data/lumos/browser_tile_meta.cfg`: Start tile preview cache

## Building

Built independently against `LUMOS.Sdk` and packaged as a `.lumos` app:

```sh
# Standalone check
dotnet build Source/LUMOS.App.Browser/LUMOS.App.Browser.csproj -c Release

# Package and install over USB
ldb pack . ./browser.lumos
ldb install ./browser.lumos
```

## License

GPL-3.0-only. See [LICENSE](LICENSE).
