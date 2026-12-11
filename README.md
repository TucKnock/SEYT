# SEYT — Space Engineers YouTube Theater

SEYT opens an in-game browser on a cinema screen. You can watch YouTube together, open web pages, and use matching displays and Codex Audio speakers. The first player to open the cinema screen controls the shared session. Press **Esc** to return to your character while playback continues.

## Installation

- Start Space Engineers 1 on **Windows x64 through Pulsar Legacy**. Install the matching client ZIP by following the release instructions. [Download SEYT 1.3 for Pulsar](https://github.com/TucKnock/SEYT/releases/download/v1.3/SEYT-1.3-Client-Pulsar.zip) · [Release notes and setup](https://github.com/TucKnock/SEYT/releases/tag/v1.3)
- Enable the matching world mod in the host's world. A dedicated server needs the world mod. Each viewer needs the client plugin. [Steam Workshop item 3849732886](https://steamcommunity.com/sharedfiles/filedetails/?id=3849732886)
- Install [Microsoft Edge WebView2 Evergreen Runtime x64](https://developer.microsoft.com/microsoft-edge/webview2/) if Windows does not already have it. The client targets .NET Framework 4.8.
- Place and power a main cinema screen on a large grid. Put away your tool, point at the screen, and press **F**. Enter a YouTube URL, search query, or site address.

### Switching from the manual ZIP

Follow these steps once SEYT 1.3 or later is available in the Pulsar Legacy catalog.

1. Close Space Engineers and Pulsar. Move the manual plugin folder, `Legacy/Local/ELD.LcdYouTube/`, out of the Pulsar directory. This path is relative to the folder containing `Legacy.exe`, or to `%APPDATA%\Pulsar` if you use `-useHome`.
2. Start Pulsar Legacy, enable **SEYT — Space Engineers YouTube Theater** in **Plugins**, and restart the game.

[Trailer](https://youtu.be/nBL-0rkwJAc) · [In-game demonstration](https://youtu.be/dQQqI9xoKP0)

## TV remote

Take the **SEYT TV Remote** from **G → Character Tools**. In Survival, craft it from one Steel Plate and one Computer at a Survival Kit or an assembler. Aim at a main cinema screen and left-click. The default range is 16 m, and intervening blocks stop the signal.

To change the range, exit Space Engineers and create `ELD.YouTubeLCD/remote-range.txt` in your game profile. The default Windows path is `%APPDATA%\SpaceEngineers\ELD.YouTubeLCD\remote-range.txt`. Enter one distance in metres, such as `20`, and restart the game. Remove the file while the game is closed to restore the default.

## Language and shared viewing

SEYT uses Russian when Space Engineers is set to Russian, and English for other game languages.

An accessible shared screen can start a browser automatically for a nearby viewer. For shared browsing, the game mod relays JPEG snapshots of the controller's visible browser area, the page address and the scroll position. The game cursor is drawn separately, and the snapshots capture the browser viewport. Anything visible on a signed-in page can be included. Pressing **Esc** releases input and sharing can continue while the browser remains open.

For YouTube and supported public HTTPS video, the viewer's client loads the video from its host and follows the shared playback position. The video host can see the viewer's IP address.

## Building from source

Build against the `Bin64` directory of a local Space Engineers installation. It provides the game references. The client project uses the Microsoft WebView2 SDK from NuGet.

```powershell
dotnet build ClientPlugin/ELD.LcdYouTube.csproj -c Release -p:SpaceEngineersBin="C:\Games\SpaceEngineers\Bin64"
```

The PluginHub build uses Pulsar's compiler and the dependencies declared in the PluginHub XML. `Prepare-BrowserExtensions.py` reproduces the bundled extension assets from pinned upstream releases. See [Third-party components](THIRD-PARTY.md).

## Project

Developed for the Earth Last Day project by TucKnock with assistance from Codex. The world mod, art and trailer have their own distribution. This repository contains the player-side plugin and the assets used by its browser.

SEYT's client code is available under the [MIT License](LICENSE). The browser extensions retain their own licenses and notices, documented in [THIRD-PARTY.md](THIRD-PARTY.md).
