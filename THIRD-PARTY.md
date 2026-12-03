# Third-party components

## Browser runtime

The build references the [Microsoft Edge WebView2 SDK 1.0.4022.49](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4022.49) under the license in the NuGet package. The browser runs on the Microsoft Edge WebView2 Evergreen Runtime installed on Windows.

## Browser extensions

- **SponsorBlock 6.1.7** by Ajay Ramachandran and contributors. The add-on is GPL-3.0-or-later. [Upstream package](https://github.com/ajayyy/SponsorBlock/releases/tag/6.1.7) · [Corresponding upstream source](https://github.com/ajayyy/SponsorBlock/tree/0a51a4981045b66007f88ab5e8909777c725ba43) · [License](licenses/SponsorBlock.txt).
- **uBlock Origin Lite 2026.1124.1811** by Raymond Hill and contributors. The packaged add-on is unmodified. Its GPLv3 license applies. [Upstream package](https://github.com/uBlockOrigin/uBOL-home/releases/tag/2026.1124.1811) · [Corresponding upstream source](https://github.com/uBlockOrigin/uBOL-home/tree/3d34aee059565540bc9d5129c14f69f6bb642b35).

The files under `Assets/BrowserExtensions/` retain their upstream licensing. `Prepare-BrowserExtensions.py` pins the exact upstream archive hashes and includes the SponsorBlock changes needed to reproduce both variants.

The corresponding editable SponsorBlock changes are to remove the automatic welcome-tab call from `src/background.ts`, and, for the shared-viewing variant, return `{ name: segment.category, option: segment.category === "sponsor" ? CategorySkipOption.ShowOverlay : CategorySkipOption.Disabled } as CategorySelection` at the start of `getCategorySelection` in `src/utils/skipRule.ts`. Shared seeking is then handled by the world mod.
