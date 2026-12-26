<div align="center">

<img src="assets/icons/AppIcon.png" width="112" alt="PickCanvas icon">

# PickCanvas

**Capture, mark up, save.**<br>
A desktop app for macOS and Windows that puts screen capture and image markup in one window.

[![CI](https://github.com/jeon6192/PickCanvas/actions/workflows/ci.yml/badge.svg)](https://github.com/jeon6192/PickCanvas/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-1F7867)](LICENSE)
![Platforms](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-303437)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

[Download](https://github.com/jeon6192/PickCanvas/releases) · [한국어](README.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/hero-dark.png">
  <img src="docs/images/hero-light.png" width="100%" alt="The PickCanvas editor with an arrow, a text label and highlighter on a captured screen">
</picture>

</div>

## Highlights

- **Capture with one shortcut.** Grab a region, a window or the full screen. The result opens in a new tab, with optional auto-copy and auto-save.
- **Mark up quickly.** Text, arrows, shapes, pen and highlighter. Default colors adapt to the brightness of the image.
- **Edit again later.** Marks stay separate from the image, so you can move, change or delete them even after saving a `.pickcanvas` file.
- **No resampling.** Cropping or extending the canvas never recalculates your pixels.
- **Recovery.** Unsaved documents come back after an unexpected exit.
- **Stays on your computer.** No account, no analytics, and the app sends nothing out.

> The app interface and the detailed documentation are currently in Korean.

## Install

Download the file for your system from [Releases](https://github.com/jeon6192/PickCanvas/releases). You do not need to install .NET.

| System | Requires | Status |
| --- | --- | --- |
| macOS, Apple silicon | macOS 14 or later | Installed and run on a real Mac |
| macOS, Intel | macOS 14 or later | Builds from source, not tested on a real Mac |
| Windows, x64 | Windows 10 or later | Automated checks and installer build pass, not tested on a real PC |

The macOS build is not notarized yet, so macOS blocks it the first time. Compare the SHA-256 with the value on the release page, then allow the app under **System Settings → Privacy & Security → Open Anyway**. Screen capture also needs the **Screen & System Audio Recording** permission. If you cannot verify where a file came from, do not open it. See [Apple's guidance](https://support.apple.com/en-us/102445).

## Formats

| Format | Open | Save | Notes |
| --- | :---: | :---: | --- |
| `.pickcanvas` | ● | ● | Keeps every mark editable |
| PNG, TIFF | ● | ● | Transparency kept |
| WebP | ● | ● | Lossless at 100% quality, first frame only if animated |
| JPEG (`.jpg` `.jpeg` `.jfif`) | ● | ● | Photo orientation corrected |
| BMP, GIF | ● | ● | First frame only for animated GIF |
| HEIC, HEIF | macOS | HEIC on macOS | Uses the system codec |

## Build from source

Requires the [.NET SDK 10.0.4xx](https://dotnet.microsoft.com/download/dotnet/10.0).

```sh
git clone https://github.com/jeon6192/PickCanvas.git
cd PickCanvas/src/PickCanvas
dotnet run -c Release -p:PickCanvasDevelopment=true
```

This starts a development build with its own settings. Screen capture and global shortcuts are off. To build the full app, see the [build guide](docs/building.md) (in Korean).

## Contributing and license

Bug reports and ideas are welcome in [Issues](https://github.com/jeon6192/PickCanvas/issues), in Korean or English. Please read [CONTRIBUTING](CONTRIBUTING.md) before sending code, and report vulnerabilities as described in [SECURITY](SECURITY.md).

PickCanvas is released under the [MIT License](LICENSE). Bundled fonts and libraries keep their own licenses, listed in the [third-party notices](THIRD_PARTY_NOTICES.md).

<sub>macOS and Finder are trademarks of Apple Inc. Windows is a trademark of the Microsoft group of companies. PickCanvas is not affiliated with either.</sub>
