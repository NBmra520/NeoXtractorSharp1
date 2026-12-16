# NeoXtractorSharp

**English** | [简体中文](README.zh-CN.md) | [日本語](README.ja.md)

![.NET](https://img.shields.io/badge/.NET-11.0-512BD4)
![GitHub Actions Workflow Status](https://img.shields.io/github/actions/workflow/status/NeoXtractor/NeoXtractorSharp/self-contained-release.yml)
![License](https://img.shields.io/badge/license-AGPL--3.0-blue)

A C# / .NET tool for extracting, viewing, and converting files from NPK archives used by Netease's NeoX game engine.

This is the C# rewrite of [NeoXtractor](https://github.com/NeoXtractor/NeoXtractor). The parsing kernel, the CLI and the desktop GUI are written from scratch in .NET; game-specific formats live in plugins so the core stays free of any single game.

THIS TOOL IS IN ITS EARLY STAGES, ANY HELP IS WELCOME! FEEL FREE TO OPEN A PULL REQUEST OR FORK THE REPOSITORY IF YOU WISH TO ADD SOMETHING OR FIX ANY ISSUE YOU SPOT

## Download

Download the latest release at [GitHub Releases](https://github.com/NeoXtractor/NeoXtractorSharp/releases)

### Bleeding edge builds

If you'd like to download the latest builds without waiting for a release, you can go to the [Actions](https://github.com/NeoXtractor/NeoXtractorSharp/actions) tab to see a list of automatic builds.

Find the build that you'd like to use, click it and download at the **Artifacts** section.

## Usage

### GUI

1. Run `NeoXtractor.Gui.exe` (or `dotnet run --project src/NeoXtractor.Gui`) to start the desktop app.
2. Select the game in the game picker. The selection decides which plugin handles path mapping and game-specific decoding.
3. Some games' NPK (EXPK) require an XOR key or AES key to be set. Provide them through a config JSON, or pick the bundled profile of an installed plugin.
4. Open the NPK file.

Main window is divided into two main parts: File list area and preview area.

In the file list area, you are able to:

- Select the current game / config

  Note that every time you change the game, the currently loaded archive is unloaded.

- Filter entries inside the archive
- View the archive's file list

Right click a selection to operate on it. Currently you can:

- Extract all selected entries
- Open selected entries with a specific viewer (texture, audio, video, mesh, Cocos, code, hex, PYC)
- Export the selected entry as raw bytes

### VFS path restore (WPK)

IDX/WPK archives store hashed names. When a game provides a THFB name table plus a `path_index.bin`, the GUI restores the original VFS paths on open, so entries are listed by their real names instead of hashes. Restoring is on by default; without the tables the names simply stay hashed.

The path index is a compact `NXZ1` container (magic, build time, raw size, then a Zstandard frame) around an `NXTR` table that maps `xxh32(relative path, seed 163)` to the original path.

### CLI

```bash
# inspect and list
neoxtractor-cli info    <archive>
neoxtractor-cli list    <archive> --filter *.png

# extract everything, or only the filtered entries
neoxtractor-cli extract <archive> -o out --filter *.png

# single-file conversions
neoxtractor-cli image   <texture|archive> -o out.png --ext png
neoxtractor-cli audio   <wem|bnk|fsb> -o out --target ogg
neoxtractor-cli nbs     <nbs> -o out.mkv --to mkv
neoxtractor-cli mesh    <mesh> --game identity_v -o out.gltf --format gltf
neoxtractor-cli bindict <pyc> -o out.txt --json

# index tools
neoxtractor-cli pathindex  build <dir> -o path_index.bin
neoxtractor-cli wwiseindex info  <bin>
neoxtractor-cli selftest --vectors vectors.json
```

Run `neoxtractor-cli --help` for the full command and option list.

Common options:

| Option | Description |
| --- | --- |
| `--game <id>` | Use the configuration provided by an installed game plugin |
| `--config <json>` | Game config JSON (XOR/AES keys, name map) |
| `--xor-key <uint>` | Override the BASIC_XOR decryption key |
| `--filter <glob>` | Filter entries by filename |
| `--raw` | Export source bytes before format conversion. The container may already have been decrypted and decompressed. |
| `--merge-counterpart` | Overlay the base/hot-update counterpart IDX (WPK only) |
| `--restore-paths` | Restore original VFS paths from THFB + `path_index.bin` (WPK only) |
| `--log-level <level>` | `Debug` / `Info` / `Warning` / `Error` / `Critical` |

When several files in one export share an output path, the last one in export order keeps the requested name. Earlier files get a suffix based on their position, such as `skybox~76.mtl`. Existing files at requested paths can still be replaced. Generated names skip occupied paths.

### Supported games

| Game ID | Game | Plugin |
| --- | --- | --- |
| `identity_v` | Identity V | `IdentityV` + `IdentityV.Ui` |
| `eggyparty` | EggyParty | `EggyParty` |
| `hpma` | Harry Potter: Magic Awakened | `Hpma` |
| `lifeafter` | LifeAfter | `LifeAfter` |
| `infla_new` | Infinite Lagrange - Mobile | `InflaNew` |
| `infla_pc` | Infinite Lagrange - PC | `InflaNew` |
| `infla_res` | Infinite Lagrange - Res | `InflaNew` |
| `omy_omrc` | Onmyoji | `OmyOmrc` |
| `smc` | Super Mecha Champions | `Smc` |
| `stzb` | Infinite Borders | `Stzb` |
| `wj` | Westward Journey | `Wj` |
| `generic` | Generic fallback | `Generic` |

Standalone DLLs and APKs are not supported. Open an NPK with `--game stzb`. Use `assembly.npk` for game assemblies and `runtime.npk` for runtime libraries. Keep `res/_all_res_file.bin` or `_all_res_file.bin` next to the NPK to restore known paths. Use `--raw` to keep the original DLL bytes after NPK decompression. Convert models with `mesh model.mesh --game stzb --format gltf`.

Select `Infinite Borders - Res` (CLI: `--game stzb_res`) and use Open to select a loose resource directory. The decoder keeps recognized unencrypted files and unrecognized data intact; Raw export retains the original stored bytes. Only files that pass a supported format check after the XOR probe are decoded; a matching magic value alone is not enough. An inconclusive result is not treated as proof that the input was unencrypted.

Pass a folder to `info`, `list` or `extract`. Without a loose-file decoder, entries retain their original bytes. With `infla_new`, you can also open a single loose resource. The `infla_res` folder profile remains available. Use `--raw` to export original bytes. Loose files bypass decoding in raw mode, including damaged packed scripts.

When opening files, built-in NPK and IDX/WPK signatures take precedence. Omit `--game` or select `generic` for automatic archive provider discovery. A specific game selects its own provider before falling back to its loose-file decoder.

Game plugins must register each service in the constructor or `Initialize` using `RegisterCapability<T>`. For example, a plugin that implements `IFolderArchiveProvider` calls `RegisterCapability<IFolderArchiveProvider>(this)`. Register CLI commands as `IReadOnlyList<IGameCommand>` and path mapping as `IGameMappingSupport`. Replace virtual service properties and global mapping registrations, then rebuild against the current Core.

Ordered readers implement `IIndexedArchiveReader` and expose metadata via `GetEntryInfo`. Use `ArchiveEntryHandle.FromIndex(this)` for enumeration. Implement `IRawEntrySource` only if the reader can provide the original export bytes and name directly. Reacquire handles after replacing an index.

## Development

You will need the [.NET 11 SDK](https://dotnet.microsoft.com/download) to build the project. Video playback needs LibVLC: Windows and macOS ship the runtime through NuGet, on Linux install the system `libvlc`.

1. Build the solution

```bash
dotnet build NeoXtractor.slnx -c Release
```

2. Run the GUI

```bash
dotnet run --project src/NeoXtractor.Gui -c Release
```

3. Run the CLI

```bash
dotnet run --project src/NeoXtractor.Cli -c Release -- list <archive>
```

Plugin projects are copied into the output `plugins/` folder at build time and loaded at runtime, so hosts never reference them at compile time.

Repository layout:

```
src/
  NeoXtractor.Core/             archive readers, decoders, mapping contracts
  NeoXtractor.Cli/              command-line entry point
  NeoXtractor.Gui/              Avalonia desktop app and viewers
  NeoXtractor.Gui.Abstractions/ desktop extension contracts
  NeoXtractor.Plugin/           per-game plugins and the Identity V desktop extension
```

Before changing code, read [AGENTS.md](AGENTS.md): it defines the architecture boundaries, coding and comment rules, and the change workflow.

## Have questions?

Open an issue on the [issue tracker](https://github.com/NeoXtractor/NeoXtractorSharp/issues).

## Acknowledgements

**NeoX is an in-house game engine developed by Netease.**

**NeoXtractor is not affiliated with Netease.**

This tool is limited for educational purposes.

Third-party components keep their own licenses, see [`licenses/`](licenses) (LibVLC LGPL-2.1-or-later, ww2ogg). The project itself is released under the [AGPL-3.0](LICENSE).

The Platinum ADPCM decoder is based on [vgmstream](https://github.com/vgmstream/vgmstream). Both the GUI and CLI include the [vgmstream license](licenses/LICENSE.vgmstream.txt).
