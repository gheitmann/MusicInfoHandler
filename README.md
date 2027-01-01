# MusicInfoHandler

## Original project

- Original repository: https://code.google.com/archive/p/musicinfohandler/
- Original author(s): jameson_uk
- Licence: No licence file was found in the original repository; the original code and this port are distributed as a non-commercial open-source project with the rights holder's permission.
- This repository is an unofficial MediaPortal 1.39 port maintained by the
  Mediaportal-Plugin-Team. All credit for the original work remains with its authors.

MusicInfoHandler metadata lookup plugin for MediaPortal 1.39 (x86 and x64).

Ported to **MediaPortal 1.39** and built for **x86 and x64**. The plugin assembly is
AnyCPU, so the same DLL runs in both clients.

## Installation

Ready-made package: `dist/MusicInfoHandler-2.1.0.3.mpe1` - install it from MediaPortal Configuration via
*Extensions -> File -> Install package*. It keeps the original extension ID, so it
upgrades earlier `MusicInfoHandler` installations in place. The package ships only
the plugin payload and no `%Skin%` files; verify it with `python tools/verify_mpe1.py dist/MusicInfoHandler-2.1.0.3.mpe1`.

The metadata lookup uses the MusicBrainz web service (`ws/2`). The former AllMusic
scraper stopped working because allmusic.com blocks automated requests. Wikipedia
(existing article links) supplies the artist biography and image, the Cover Art
archive supplies the album cover. A global limiter spaces all outgoing requests at
least 1.1 seconds apart to follow the MusicBrainz rate limit (one request per
second), so a lookup can take a few seconds for artists with a large discography.
Background lookups stop when the plugin is stopped.

## Building

Requirements: Visual Studio Build Tools (MSBuild) and a MediaPortal 1.39
installation (`C:\Program Files\Team MediaPortal\MediaPortal` for the 64-bit
client, the x86 installation path for the 32-bit client). Both projects resolve
their MediaPortal references through `/p:MediaPortalInstallPath` (default: the
64-bit path above).

```
msbuild musicinfohandler/branches/thumbs/MusicInfoHandlerGUI/MusicInfoHandlerGUI.csproj /t:Rebuild ^
  /p:Configuration=Release /p:Platform=AnyCPU ^
  /p:MediaPortalInstallPath="C:\Program Files\Team MediaPortal\MediaPortal\"
```

Building the GUI project also builds the referenced process project. To package:
`python tools/build_mpe1.py --config packaging/mpe1.json --output dist/MusicInfoHandler-2.1.0.3.mpe1`.

## Status

* process and GUI projects build against MediaPortal 1.39 (Release) with 0 errors
* window 1599 opens and renders Missing Artists / Missing Album Artists / Missing Albums in the MediaPortal 1.39 Titan test client
* package passes `tools/verify_mpe1.py` (structure, SHA256 sidecar, AnyCPU payload, sections)

Origin and licence: see `NOTICE.md`.

## Skins

The package ships only the plugin payload and no `%Skin%` files. The maintained
MediaPortal 1.39 skins carry this plugin's layouts and media.

<!-- final-verification-screenshots -->
## Screenshots

Curated fullscreen screenshots from the MediaPortal 1.39 end-to-end verification (MusicInfoHandler, x64, 1920x1080, seeded test data):

| Skin | View | Screenshot |
| --- | --- | --- |
| Apollo | Interaction state | ![MusicInfoHandler - Apollo - Interaction state](docs/screenshots/x64-Apollo-interact-02.png) |
| Apollo | Main window | ![MusicInfoHandler - Apollo - Main window](docs/screenshots/x64-Apollo-main-01.png) |
| Ares | Interaction state | ![MusicInfoHandler - Ares - Interaction state](docs/screenshots/x64-Ares-interact-02.png) |
| Ares | Main window | ![MusicInfoHandler - Ares - Main window](docs/screenshots/x64-Ares-main-01.png) |
