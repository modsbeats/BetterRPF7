# BetterRPF7

BetterRPF7 is a Windows archive editor for Rockstar RPF7 game archives. It supports viewing and managing game assets from PC, Xbox 360, and PlayStation 3 releases, including models, maps, textures, animations, audio, and cutscenes.

<img width="1917" height="1025" alt="Screenshot 2026-12-23 185105" src="https://github.com/user-attachments/assets/45933704-bc5d-4d0a-a625-9644c18eb95f" />

A Example a 3D View on Xbox 360 Model.


## Features

- Browse RPF archives and navigate folders and files
- View 3D models and maps
- Preview textures and animations
- Inspect and manage audio and cutscene content
- Edit console and PC archive formats
- Extract and replace supported assets
- Support for common conversion and compression tools

## Requirements

- Windows 10 or later
- Visual Studio 2022
- **.NET desktop development** workload
- .NET 8 SDK
- x64 build configuration

An existing copy of the game files is only needed to open and edit assets from a supported title. BetterRPF7 does not include any commercial game archives or assets.

## Build

From a Windows command prompt or PowerShell:

```powershell
git clone https://github.com/modsbeats/BetterRPF7.git
cd BetterRPF7
dotnet build BetterRPF7.sln -c Release
```

The primary executable is generated at:

```text
src/BetterRPF7/bin/x64/Release/net8.0-windows/BetterRPF7.exe
```

You can also open `BetterRPF7.sln` in Visual Studio 2022 and build the **BetterRPF7** project in **x64/Release** configuration.

## Usage

1. Start `BetterRPF7.exe`.
2. Open an RPF archive or browse a GTA folder.
3. Select a supported file in the archive tree.
4. Use the appropriate preview or extraction tool for the selected asset.

Keep a backup of original game files before replacing or modifying them.

## Project structure

```text
src/BetterRPF7/       WPF desktop application
src/BetterRPF7.Core/  Archive, platform, audio, and conversion services
external/             External CodeWalker Core integration and notices
tools/                Bundled conversion and audio helper executables
native/               Native compression build resources
tests/                Core library test utilities
```

## Testing

Run the core test utility:

```powershell
dotnet run --project tests/BetterRPF7.Core.Tests/BetterRPF7.Core.Tests.csproj -c Release
```

## Thanks and credits

BetterRPF7 thanks the developers and projects that make it possible:

- **[GTA Converter](https://github.com/modsbeats/GTA-Converter-Los-Santos-RAGE-Engine-Converter)** - an application by modsbeats used for game asset conversion workflows.
- **[CodeWalker](https://github.com/dexyfex/CodeWalker)** by dexyfex - game file parsing and resource support.
- **[vgmstream](https://github.com/vgmstream/vgmstream)** - streaming audio decoding support.
- **[FFmpeg](https://ffmpeg.org/)** - audio and media processing support.
- **xma2encode** - Xbox 360 XMA2 audio encoding support.

Their licenses and notices must remain with their respective files. See:

- `external/CodeWalker.NOTICE.txt`
- `tools/vgmstream/COPYING`

## Contributing

Contributions are welcome. Please keep changes focused, document public behavior, and test archive operations that could affect PC or console files.

## License

BetterRPF7 is licensed under the [MIT License](LICENSE).
