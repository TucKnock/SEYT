# SEYT — Space Engineers YouTube Theater

SEYT opens an in-game browser on a cinema screen. You can watch YouTube together, open web pages, and use matching displays and Codex Audio speakers. The first player to open the cinema screen controls the shared session. Press **Esc** to return to your character while playback continues.

## Installation

- Start Space Engineers 1 on **Windows x64 through Pulsar Legacy**. Enable **SEYT — Space Engineers YouTube Theater** in the Pulsar plugin menu once its PluginHub entry is approved.
- Enable the matching world mod in the host's world. A dedicated server needs the world mod. Each viewer needs the client plugin. The current Workshop item is visible to the author's Steam friends. [Steam Workshop item 3849732886](https://steamcommunity.com/sharedfiles/filedetails/?id=3849732886)
- Install [Microsoft Edge WebView2 Evergreen Runtime x64](https://developer.microsoft.com/microsoft-edge/webview2/) if Windows does not already have it. The client targets .NET Framework 4.8.
- Place and power a main cinema screen on a large grid. Put away your tool, point at the screen, and press **F**. Enter a YouTube URL, search query, or site address.

[Trailer](https://youtu.be/nBL-0rkwJAc) · [In-game demonstration](https://youtu.be/Wi4J3cf4TsA)

## Building from source

Build against the `Bin64` directory of a local Space Engineers installation. It provides the game references. The client project uses the Microsoft WebView2 SDK from NuGet.

```powershell
dotnet build ClientPlugin/ELD.LcdYouTube.csproj -c Release -p:SpaceEngineersBin="C:\Games\SpaceEngineers\Bin64"
```

The PluginHub build uses Pulsar's compiler and the dependencies declared in the PluginHub XML. `Prepare-BrowserExtensions.py` reproduces the bundled extension assets from pinned upstream releases. See [Third-party components](THIRD-PARTY.md).

## Project

Developed for the Earth Last Day project by TucKnock with assistance from Codex. The world mod, art and trailer have their own distribution. This repository contains the player-side plugin and the assets used by its browser.

SEYT's client code is available under the [MIT License](LICENSE). The browser extensions retain their own licenses and notices, documented in [THIRD-PARTY.md](THIRD-PARTY.md).
