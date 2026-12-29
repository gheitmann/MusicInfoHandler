# MusicInfoHandler

MusicInfoHandler metadata lookup plugin for MediaPortal 1.39 (x86 and x64).

Ported to **MediaPortal 1.39** and built for **x86 and x64**. The plugin assembly is
AnyCPU, so the same DLL runs in both clients.

## Installation

Ready-made package: `dist/MusicInfoHandler-2.1.0.0.mpe1` - install it from MediaPortal Configuration via
*Extensions -> File -> Install package*.

The metadata lookup uses the MusicBrainz web service (`ws/2`). The former AllMusic
scraper stopped working because allmusic.com blocks automated requests. Wikipedia
(existing article links) supplies the artist biography and image, the Cover Art
Archive supplies the album cover. Requests follow the MusicBrainz rate limit
(one request per second), so a lookup can take a few seconds for artists with a
large discography.

## Building

Requirements: Visual Studio Build Tools (MSBuild) and a MediaPortal 1.39
installation (`C:\Program Files\Team MediaPortal\MediaPortal` for the 64-bit
client, the x86 installation path for the 32-bit client).

```
msbuild musicinfohandler/branches/thumbs/MusicInfoHandler/MusicInfoHandler.csproj /t:Rebuild /p:Configuration=Release /p:Platform=AnyCPU ^
  /p:MediaPortalInstallPath="C:\Program Files\Team MediaPortal\MediaPortal\"
```

## Status

* process and GUI projects build against MediaPortal 1.39 (Release) with 0 errors
* window 1599 opens and renders Missing Artists / Missing Album Artists / Missing Albums in the MediaPortal 1.39 Titan test client
* package passes release preflight and portable client smoke test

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
