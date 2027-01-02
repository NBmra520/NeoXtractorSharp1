# NeoXtractorSharp — AI Engineering and Documentation Standards

> This file defines repository-wide constraints for AI coding agents.
> Read and follow it before modifying any source file. These rules
> describe the current repository and its intended incremental
> evolution. They do not authorize a one-time rewrite or large-scale
> code migration.

Use the [repository baseline](#1-repository-baseline) to find the active
entry points. Follow the [architecture rules](#2-target-architecture-and-dependency-rules),
[C# conventions](#3-c-coding-conventions), and
[comment standards](#4-comment-and-documentation-standards) when editing.
Complete the [change workflow](#5-mandatory-ai-change-workflow) and
[validation](#6-validation-policy--no-test-code-in-the-repository) before
submitting. The target architecture describes how to evolve the current
implementation within the scope of a task.

## 0. Non-Negotiable Principles

1.  **Understand before changing.** Before editing a file, inspect the
    target code, its direct callers, related data models, configuration,
    and existing validation entry points and documented reproduction steps.
2.  **Preserve behavior and compatibility.** Parsing results, exported
    files, path recovery, decryption/decompression behavior, CLI
    arguments, exit codes, and GUI workflows are compatibility
    contracts.
3.  **Default to no comments.** Add a comment only when it communicates
    information that cannot be clearly expressed by the code itself.
4.  **Refactor incrementally.** Keep each change focused on one
    responsibility or problem. Do not move, rename, or rewrite unrelated
    files under the pretext of architectural cleanup.
5.  **Use evidence, not assumptions.** Never invent file-format details,
    algorithms, thread-safety guarantees, performance claims, or
    compatibility behavior based only on names or guesses.
6.  **Protect generated data and third-party licenses.** Maintain
    generated files, lookup tables, and license notices according to
    their sources.
7.  **A scan finding is not permission to edit.** When code appears
    unused, duplicated, or suspicious, report the evidence and risk
    before deciding whether to change it.

------------------------------------------------------------------------

## 1. Repository Baseline

### 1.1 Projects

[NeoXtractor.slnx](NeoXtractor.slnx) contains 12 projects targeting
`net11.0`. Build with the .NET 11 SDK. The projects use
`LangVersion=latest`, nullable reference types, and implicit usings.
The GUI uses Avalonia, with OpenGL and LibVLC in the viewer stack.

| Project or group | Responsibility | Compile-time project dependencies |
| --- | --- | --- |
| `src/NeoXtractor.Core` | Archive readers, format parsing, decryption, decompression, resource conversion, and shared plugin and mapping contracts | No project reference to a host or a game plugin |
| `src/NeoXtractor.Cli` | Command-line startup, arguments, command dispatch, and batch workflows | Core |
| `src/NeoXtractor.Gui` | Desktop startup, archive sessions, settings, themes, and resource viewers | Core, Gui.Abstractions |
| `src/NeoXtractor.Gui.Abstractions` | `IGameUiExtension` and desktop-facing contracts | Core, with Avalonia as a package dependency |
| `src/NeoXtractor.Plugin/{EggyParty,Generic,Hpma,IdentityV,InflaNew,LifeAfter,OmyOmrc,Smc,Stzb,Wj}` | Ten headless game plugins: game definitions, config defaults, and supported game-specific extensions | Core, inherited from the plugin build props |
| `src/NeoXtractor.Plugin/IdentityV.Ui` | Identity V desktop extension and path-mapping UI | IdentityV, Gui.Abstractions, and the inherited Core reference |

Both hosts use `ReferenceOutputAssembly=false` for build-order
plugin references. The hosts consume the plugins at runtime. The CLI
excludes `*.Ui.csproj` from these references and from its plugin
copy lists. See the [plugin build props](src/NeoXtractor.Plugin/Directory.Build.props)
and [plugin build targets](src/NeoXtractor.Plugin/Directory.Build.targets).

Keep framework, language, and dependency changes in the scope of an
explicit task. Verify deployment targets, host and plugin compatibility,
and native runtime identifiers before upgrading a dependency.

### 1.2 Existing Core Domains

The following table describes the current directory responsibilities.
Prefer the matching domain when adding code. Do not create vague
directories such as `Common`, `Misc`, or `Helpers2`.

| Directory         | Responsibility                                                                     |
|-------------------|------------------------------------------------------------------------------------|
| `Archives/`       | Cross-format archive abstractions, archive factory, and open options               |
| `Npk/`            | NXPK/NPK/EXPK structures, indexes, reading, and decryption              |
| `Wpk/`            | IDX/WPK reading, path resolution, payload handling, and decryption                 |
| `Audio/`          | Shared audio bank interface and audio conversion                                   |
| `Audio/Wwise/`    | WEM/BNK reading and Wwise mapping                                                   |
| `Audio/Fmod/`     | FSB5 parsing and track export through the managed Fmod5Sharp package                |
| `Images/`         | Texture data, block decoding, and image encoding                                   |
| `Mesh/`           | Shared mesh model, mesh parsing, and format import/export                          |
| `Cocos/`          | CSB/FlatBuffer parsing, resource parsing, and runtime data                         |
| `Bindict/`        | Per-payload binary decoding, PYC extraction and canonical JSON                     |
| `XmlConverter/`   | Conversion between custom binary structures and XML                                |
| `Video/NewBasis/` | NBS, IVF, MKV, and related processing                                              |
| `Mapping/`        | Game mapping contracts, VFS path restoration, and hashed archive-path lookup |
| `VFSHashTable/`   | Shared THFB name and item table parsing                                            |
| `Plugins/`        | Game plugin discovery, configuration, command, and self-test contracts |
| `Formats/`        | Resource detection, shared payload decompression, and format processor plugins     |
| `Hashing/`        | Hash algorithm implementations                                                     |
| `Infrastructure/` | Cross-domain infrastructure such as binary readers, logging, and build information |

Root-level files such as `Config.cs` and `Utils.cs` should contain only
genuinely cross-domain functionality with clear responsibilities. Put
new feature code in its specific domain directory whenever possible.

[IdentityV/Id5Mapping](src/NeoXtractor.Plugin/IdentityV/Id5Mapping)
owns the game-specific index data, asset discovery, and name sources.
Core provides shared VFS table parsing and path restoration, plus Wwise
bank and event mapping in `Audio/Wwise/Mapping/`.

### 1.3 Important Existing Boundaries

- [IArchiveReader](src/NeoXtractor.Core/Archives/IArchiveReader.cs)
  returns `ArchiveEntryInfo` snapshots for metadata and `ArchiveEntry`
  for materialized payloads. Container record layouts belong to the
  corresponding reader. [ArchiveFactory](src/NeoXtractor.Core/Archives/ArchiveFactory.cs)
  chooses the reader from the container magic.
- VFS path restoration and Wwise media expansion use
  `IArchiveIndexEditor`. The reader keeps its format-specific records
  when a workflow reorders the index, and owns records for synthetic
  entries. Desktop mapping extensions consume `IPathMappedArchive`.
- Cocos dependency reads use `IArchiveReader`. The resolver can borrow
  cached bytes or decode a transient entry. Hashed path lookup is a
  reader capability. IDX/WPK uses the selected game's VFS name tables
  and resets the lookup when its tables or row order change.
- [GamePlugins](src/NeoXtractor.Core/Plugins/GamePlugins.cs) discovers
  `GamePlugin` implementations and initializes the selected plugins.
  The game contract covers configuration, initialization, optional
  `IGameCommand` handlers, and optional `IGameSelfTest` vectors.
- [FormatPluginLoader](src/NeoXtractor.Core/Formats/PluginLoader.cs)
  discovers external `FormatProcessor` DLLs. Keep that mechanism
  distinct from game definitions and desktop extensions.
- GUI `PreviewPanel`, `ViewerBase`, and `ViewerRegistry`
  handle viewer selection, presentation, and lifecycle.
- CLI `BindictCommand` and `MeshCommand` implement shared
  commands. Identity V owns the `pathindex` and `wwiseindex`
  commands under its plugin's `Cli/` directory.

### 1.4 Source Observations

- CLI `Program.cs` owns startup and dispatch. Dedicated command classes
  handle archives, images, audio, NBS and self-test vectors.
- [MainWindow.axaml.cs](src/NeoXtractor.Gui/MainWindow.axaml.cs) is the
  active desktop coordinator for archive operations, filters, export,
  selection, viewers, and progress. `App` constructs it at startup.
  Desktop archive scanning, export, and archive ownership are coordinated
  through `Gui/Archives/`. The collection uses `EntryRow`.
- The CLI `selftest` is an existing reference-vector validation
  command. Preserve its behavior and use it with external vectors when
  available. The current tree has no committed standalone test project.
- `WemCodebooksAoTuV.cs` and `Npk/Generated/ExpkTables.g.cs` and the EggyParty plugin’s cipher tables
  contain generated data or generated-code markers. Follow their
  generation and license instructions.
- `WemVorbis.cs` contains `// HACK: don't know what to do here`.
  Treat it as an unresolved implementation note. Any technical explanation
  or code change requires evidence about the affected WEM variant.

------------------------------------------------------------------------

## 2. Target Architecture and Dependency Rules

### 2.1 Prefer an Incrementally Modular Core and Explicit Plugin Boundaries

Keep the current project boundaries by default. Prefer organizing
related Core code by format or responsibility. Create a new project only
when it solves a concrete build, dependency, deployment, or ownership
problem that the current boundaries cannot address.

| From | Allowed direction |
| --- | --- |
| Core | Shared runtime and format libraries. No GUI, CLI, Avalonia, or concrete game-plugin references. |
| CLI | Core. Discover headless plugins through Core contracts. |
| GUI | Core and Gui.Abstractions. Discover headless and desktop plugins through their contracts. |
| Gui.Abstractions | Core and Avalonia contract types. Keep concrete views and host coordination out of this project. |
| Headless game plugin | Core and private format or game dependencies. Keep it usable from CLI. |
| Desktop companion | Its headless game plugin and Gui.Abstractions, with Core and compatible Avalonia types. Keep it independent of concrete host windows. |

Keep reverse and circular dependencies out of the solution. Pass
host-independent data and services to Core. Keep controls, dialogs, file
pickers, dispatchers, and window lifecycles in GUI. Keep argument parsing,
console presentation, and exit codes in CLI.

Consider a shared application layer only if a specific workflow has
substantial duplicated orchestration in both hosts and its state and
dependencies can be expressed independently of either host. Prefer the
smallest useful extraction within the current solution.

### 2.2 Core Internal Module Rules

- Keep archive-format details in their domain directories, such as
  `Npk/` and `Wpk/`.
- `Archives/` should contain cross-format abstractions, factories, and
  open options. Do not move all parsing implementations into it.
- `Infrastructure/` is for genuinely cross-domain infrastructure. Do not
  place business algorithms, format parsers, or resource converters
  there.
- `Hashing/` contains reusable hash algorithms; it does not own
  path-recovery workflows.
- `Mapping/` in Core owns cross-game contracts, mapping selection, and the
  NXTR binary codec. Keep game-specific hash lookup in headless plugins
  and desktop mapping dialogs in the associated UI companion.
- `Formats/` owns format-processor contracts, registration, and plugin
  loading. Concrete format parsing belongs in the appropriate domain.
- `Python/` reads shared Python bytecode structures. Recover source paths
  from the top-level marshal code object and keep game-specific naming
  and cryptography in the plugin.
- Core owns the shared mesh model, generic parser and mesh converters.
  Put game-specific mesh parsers in the corresponding plugin and expose them
  through `RegisterCapability<IMeshParser>`. The GUI uses the game chosen
  when opening the archive. The CLI accepts `mesh <file> --game <id>`.
  Pass only that game's parser to `MeshLoader`. It tries the selected parser
  once, then the generic parser if needed. With no game-specific parser,
  it uses only the generic parser.
- Use `INpkExtension` for game-specific NPK indexes, path lookup, and wrappers.
  Register an `INpkExtensionFactory` for a selected profile that needs
  per-archive state, such as the STZB resource manifest. Final decoded
  views retain their source and skip further probing.
  Core owns bounds checks and the shared wrapper loop in `PayloadPipeline`.
  After NONE, try WPK containers before common compression layers.
  NPK game wrappers run after those layers. Restart after each successful
  step and stop before format detection on an encrypted game layer.
- NXPK name sidecars must match the archive's stored index byte for byte.
  Accept only the fixed data layout and fill gaps in the inline name table.
  EggyParty XN key derivation needs the original module path with matching
  case. Preserve unresolved XN payloads as encrypted `.nxs` files.
  `eggyparty-script-paths <android-script.npk> -o <config.json>` builds an
  `entry_path_list` from a matching Android archive for CLI `--config` or
  desktop configuration import. The EggyParty plugin hashes the UTF-8
  relative path with backslashes and the `.nxs` suffix using MurmurHash3
  x86_32 with seed `0x9747B28C`. Keep path casing and verify the hash
  against the source index when generating a list. Explicit
  `entry_signature_name_map` mappings override calculated names.
  The EggyParty plugin automatically loads its embedded NXTR script path
  index when opening a matching NPK. Regenerate `Data/script_path_index.bin`
  with `eggyparty-script-paths <verified-paths.json> -o <index.bin>` and
  compare the resulting paths with the verified source list.
- Game-specific archive formats implement `IArchiveProvider` in their plugin.
  `ArchiveFactory` and the desktop file picker discover providers. The
  EggyParty plugin opens NXPP manifests with adjacent shard files and replays
  NXFN WPPK indexes with their matching `.wppki` journals. Preserve the
  distinction between a missing shard and an invalid index. For regression
  checks, compare the output of `info`, `list`, and `extract` against both
  PC and mobile samples. Include a missing shard, an empty manifest, and a
  journal that replaces or deletes a base entry.
- The LifeAfter plugin recognizes encrypted NXPK v3, individual FPK
  packages using the NXPK layout, and GPK v2. Keep its Android overseas
  crypto profile and the on-disk index layouts inside the plugin. Validate
  GPK block strides separately from used spans and compare each file header
  to its index record before reading the stored payload. Raw export writes
  the indexed payload bytes. Decoded export of `script.py314.lc.npk` writes
  validated NeoX marshal bytes and keeps the recovered source path as
  metadata. Use the full 64-bit resource ID for output filenames.
- Open Wwise BNK and FMOD FSB5 through `AudioBank.Open`. The GUI bank viewer
  and CLI use `IAudioBank` to list tracks and read them. FSB5 reconstruction
  uses managed Fmod5Sharp and returns WAV or Ogg Vorbis according to the source
  codec. The desktop plays the reconstructed streams using its shared audio
  viewer. Keep Wwise event and short-ID mapping in `Audio/Wwise/`.
- `Images/`, `Audio/`, and `Video/` own their respective media
  processing and must not depend on viewers.
- For new cross-module interactions, prefer explicit interfaces and data
  contracts over hidden dependencies through global static state.

### Game Plugins, Format Processors, and Desktop Extensions

- For a game definition or game-specific command, use the existing
  plugin's `GamePlugin` implementation. New behavior belongs in a
  headless game plugin if both hosts can use it. Keep `GameId`
  stable because selection, saved config, mapping, and desktop extension
  lookup rely on it. Register `IGameMappingSupport` on the game plugin.
  Use the open archive's `Mapping` for restoration, VFS lookup and Wwise.
  `PathMapping.ForGame` uses the default only when the game ID is absent.
  An explicit game without mapping support returns no mapping.
- Register every service with `RegisterCapability<T>` during construction
  or `Initialize`. Use the exact interface consumed by the host. A plugin
  implementing a service directly must register `this` under that interface.
  Register CLI commands together as `IReadOnlyList<IGameCommand>`.
  A configuration-only profile needs no services.
- Discovery closes registration before publishing each initialized plugin.
  Use `GetCapability<T>()` on the selected plugin. Use
  `GamePlugins.Capabilities<T>()` for operations spanning installed games.
  Rebuild external plugins with the current Core after migrating virtual
  service properties and global mapping registrations.
- For a content-specific transformation, use the `FormatProcessor`
  pipeline and keep format parsing in its owning domain. External
  processors are discovered separately, including
  `NEOXTRACTOR_PLUGIN_DIR` and `plugins/format_processors`.
  Registration and rescans publish read-only snapshots. A rescan keeps
  processors whose loaded paths still exist. Restart to replace an
  already loaded DLL.
  Existing instances may be called by several archive workers. Use
  per-call state or explicitly synchronize mutable shared state.
- For a game-specific GUI contribution, implement `IGameUiExtension`
  in a `.Ui` companion and keep it out of CLI. Implement
  `IGamePathMappingUiExtension` only when the companion provides a
  path-mapping dialog. The desktop
  [application startup](src/NeoXtractor.Gui/App.axaml.cs) configures
  `GamePlugins.SharedTypes` before discovery and merges plugin
  defaults with saved settings.
  [GameUiExtensions](src/NeoXtractor.Gui/Plugins/GameUiExtensions.cs)
  loads and resolves desktop companions separately by game ID.
- Keep plugin names and packaging discoverable at runtime. The hosts'
  build and publish targets copy plugin assemblies, dependency manifests
  when present, private dependencies, and declared data into
  `plugins/<Game>/`. Keep `IdentityV.Ui` beside
  `IdentityV`. Core, the GUI contract, and Avalonia assemblies
  are shared by the host. A second copy can break type identity across
  load contexts. Verify both build and publish outputs when changing
  the target or dependency list.
- Preserve the plugin's relative data paths. Identity V packages
  `path_index.bin` and `wwise_event_hash_index.bin`
  under `plugins/IdentityV/data/`. Verify the data and a real
  mapping operation after packaging changes.

### 2.3 GUI Target Responsibilities

Evolve the GUI incrementally toward a
`View / ViewModel / GUI Services / Viewers` organization:

| Area                                | Responsibility                                                                       |
|-------------------------------------|--------------------------------------------------------------------------------------|
| `Views/` and `*.axaml`              | Layout, control presentation, and minimal UI event forwarding                        |
| `ViewModels/` (introduce gradually) | UI state, commands, bindable properties, and presentation-state transitions          |
| `Services/` (introduce gradually)   | GUI-side use-case coordination, file selection, dialogs, and viewer-window lifecycle |
| `Viewers/`                          | Visualization and interaction for individual resource types                          |
| `Settings/` and `Theme/`            | Settings persistence, configuration management, and themes                           |

`MainWindow.axaml.cs` is currently large. Responsibilities that may be
extracted incrementally include:

- Archive session and lifecycle coordination;
- Export workflows and progress reporting;
- Viewer creation, reuse, and closing;
- Wwise index/path-mapping UI coordination;
- Filtering and list presentation state. The archive list projects
  the matching file rows into expandable folders using indexed paths.
  Collapse affects presentation and selection. Filtered export uses the
  matching file rows regardless of folder expansion.

Before extracting a responsibility, define state ownership, thread
boundaries, and resource-disposal responsibilities. Do not split classes
mechanically just to reduce line counts.

Use the actual `App` → `MainWindow` startup path when
changing current behavior. Keep event forwarding, dialogs, row state,
selection, and control access in the desktop layer. Movements into a
view model or a service must preserve the visible workflow and make the
owner of the archive, viewers, and active operation explicit. Verify
settings defaults, migration, and persistence when changing a setting.
`settings.json` currently resolves from the working directory.

### 2.4 CLI Target Responsibilities

- `Program.cs` owns application startup, global argument/logging setup,
  top-level exception handling, and command dispatch.
- Put concrete command implementations in separate command classes,
  following the existing `*Command.cs` pattern.
- Command classes own argument validation, Core use-case invocation, and
  CLI output.
- File-format parsing, decryption, and resource conversion must remain
  in Core; do not duplicate these implementations in CLI.
- Do not change existing command names, options, exit codes, or output
  semantics unless the task explicitly requires it.
- Put game-specific CLI commands behind `IGameCommand` in the
  headless plugin. Keep shared commands such as `BindictCommand`
  and `MeshCommand` in CLI.
- For archive commands, preserve option precedence in `BuildReadOptions`.
  A selected `--game` supplies read options, `--config`
  can replace them, and explicit `--xor-key` and
  `--info-size` overrides apply last.

### 2.5 Archive and Large-File Processing Boundaries

This project handles large archives and resource files. Treat the
following as important architectural constraints:

- Distinguish index metadata, raw payloads, decoded results, and
  exported results.
- Define ownership and disposal timing for every `Stream`, archive
  reader, cache entry, and large array.
- Prefer on-demand loading, streaming, and bounded caches. Do not copy
  an entire archive or retain all entries in memory without a clear
  reason.
- When `byte[]` is necessary, check size limits, integer overflow,
  repeated allocations, and large-object-heap pressure.
- Every cache must have an explicit lifetime, invalidation policy, and
  concurrency strategy.
- Do not perform long-running file reads, decryption, decompression, or
  model conversion on the UI thread.
- Long-running operations should consider cancellation, progress
  reporting, exception propagation, and UI-thread switching.
- Do not release data while a viewer or export operation may still be
  using it.
- Validate file paths, index offsets, data lengths, compressed lengths,
  and decompression limits.

#### Archive Reader and Entry Contract

1. Open archives through `ArchiveFactory`. Keep ownership of the
   returned `IArchiveReader` with the archive session or CLI
   command. Open, validate, and dispose handles in the same ownership
   boundary. A failed constructor or index scan must close any handles
   obtained before the failure. Pass `WpkOpenOptions` for counterpart
   merging, path restoration, and game selection. Exercise those options
   through the host when changing WPK resolution.
   Enumerate entries through `IArchiveReader.EnumerateEntries()` in hosts
   that read metadata, preview, or export. Keep handles with their owning
   reader and rebuild desktop rows when an index is replaced. Use
   `IArchiveIndexEditor` for positional index editing. Replacing an index
   requires exclusive access. Advance `IndexVersion` after a successful
   replacement, including when the row count stays the same. Renaming a
   row preserves the version. A stale handle must never access a reused slot.
2. Each reader owns an `ArchiveEntryCache`. Its lock protects publication
   and lookup. Callers must still coordinate mutations of published entries.
   `LoadEntry` loads and publishes to the reader cache.
   `DecodeEntry` returns an `ArchiveEntry` without publishing it.
   Keep format-specific offsets, flags, and wrapper state in the reader
   or its decode routine. Retain the unprocessed payload alongside the
   decoded view only when a format processor changes the exported bytes.
   In a parallel scan, only the publishing thread updates the cache.
   Other callers that use `LoadEntry` may seek a shared stream
   or write to that cache. Route parallel scans through
   [ParallelEntryLoader](src/NeoXtractor.Core/Archives/ParallelEntryLoader.cs).
3. `ParallelEntryLoader` bounds in-flight results and uses one
   publisher for cache updates, callbacks, and payload release. The
   parallel path may finish entries out of order. The serial fallback
   follows the supplied index order. Check `CanDecodeConcurrently`;
   NPK `HashMode == 3` uses stateful ARC4 and requires indices in
   archive order on first access. A previously visited uncompressed row
   uses a private copy of its saved stream position on replay. Verify both
   out-of-order reloads and reloads interleaved with a first scan.
   Avoid reading another entry while a stateful read is active.
   Use explicit-offset reads in parallel readers so that threads
   cannot interfere through `Stream.Position`.
4. Use `ReleaseEntryData` for evicting payloads and check
   `DataReleased` before reloading. Preserve metadata, path labels,
   and error state independently of payload bytes. Synthetic Wwise media
   may have no backing archive offsets. Keep its payload available until
   the session can dispose it. Complete consumers before releasing or
   mutating the bytes they use. `ArchivePayload` holds source and decoded
   arrays together. A released payload differs from a loaded empty array.
   Use `WithoutPayload()` to replace a cache item when an existing viewer
   could still be using its bytes.
5. Distinguish missing files, read failures, truncation, and unsupported
   formats. Check entry flags and WPK `load_error` metadata when
   counting successes or exporting. A returned object can represent a
   failure. A valid zero-length entry can represent success.
6. Use `SharedFile` for package opens. It uses `FileShare.Read`
   and retries transient sharing or lock violations. Retain the handle
   that matches the offsets already indexed. Preserve the resolver's
   ability to retry an open on later rows after a transient failure.
   Standalone WPK keeps the handle used to scan its offsets. Its
   scanner handles markers at block boundaries using a bounded buffer
   with an embedded-header overlap.

#### Desktop Scan, Preview, and Export

- The desktop shows indexed paths before inspecting payloads. At open,
  scan entries without a recognized extension, the bank and stream
  candidates needed for Wwise expansion, and entries that an active
  content filter requires. Preserve the full archive-order scan for
  readers requiring ordered decoding. Preview and export read other
  payloads on demand.
- Use `ParallelEntryLoader.Scan` for the desktop list. Reloadable readers
  implementing `IArchiveEntryScanner` may publish texture metadata with
  `DataReleased` already set. Keep `Load` for callers that need the bytes
  during publication. Never expose a rented buffer to the cache or a viewer.
  The WPK scan still decompresses DTSZ frames and uses normal decoding when
  external processors are active. Only untyped loose files without a
  decoder can use the ASTC/PVR header probe.
- `ArchiveScan` requests `Math.Clamp(Environment.ProcessorCount - 1, 1, 8)`
  workers. The loader limits effective concurrency to the pending work
  and reader capability. `ArchiveWorkBudget` groups parallel scans and
  exports into estimated 256 MiB batches. A larger entry runs alone.
  Keep payloads when the reader cannot reload previously visited rows.
  Record classification and Biped Head matches
  before releasing scan payloads. Inspect deferred candidates for these
  filters in the archive worker, returning metadata in bounded batches.
- The desktop's `ArchiveSession` owns a remote reader facade. A private
  headless worker process owns the actual archive reader, cache, streams,
  and scan operations. `ArchivePreviewController` cancels
  superseded selection loads independently of explicit viewer loads.
  Publish a preview's decoded payload on the UI thread after verifying
  that its request, archive and row are still current.
  Detach the archive and close its viewers before requesting disposal.
  The session cancels queued work and waits for active preview/scan
  operations before closing its worker. Keep initial scans and mapping
  updates exclusive with other operations in that worker.
- `ArchivePreviewCache` retains up to 256 reloadable previews per session
  with a 128 MiB buffer budget. Count aliased buffers once. A single
  oversized preview may remain until another preview replaces it.
  Synthetic media and non-repeatable archive data remain in the worker;
  the desktop can evict and request their preview bytes again.
  Flush previews before a mapping dialog changes the index.
- When enabled for a Wwise archive, mapping and bank expansion occur
  after the scan. Rebuild the row model when that step adds synthetic
  entries. Keep viewer and export naming consistent with restored paths.
- Core `ArchiveExport` schedules GUI and CLI extraction through
  `BatchExport`. `ArchiveEntryWriter` handles names, conversions and writes.
  The reader determines parallelism and source protection. Preserve
  serial reads for stateful formats and avoid publishing temporary
  payloads to the archive cache. The desktop `ArchiveExportController`
  submits immutable export recipes to a separate headless queue process.
  Each running job starts an independent archive worker and verifies the
  replayed index version and selected entry metadata before exporting. CLI `list` reads index metadata.
  Measure scan, export, and metadata listing separately.
- Keep `GetExportData` and `GetExportFilename` paired with
  the same decoded flag. For a processed entry such as BXML, raw export
  selects the source bytes before the format processor when available.
  The archive reader may already have decrypted or decompressed those
  bytes. Compare identical stages when verifying binary parity.
- Treat embedded names as untrusted. Validate that output paths resolve
  under the selected destination. Cover rooted paths, separator variants,
  parent components, duplicate names, and existing output when changing
  extraction. If following links is supported, account for the resolved
  destination. Preserve the promised collision and overwrite behavior.
  Report per-entry failures with the entry identifier and reason.

### 2.6 Format Parsing and Compatibility

When working with NPK/EXPK, IDX/WPK, WEM/BNK, CSB, Mesh, textures, NBS,
and other formats:

- Base implementation decisions on actual byte layouts, verified
  samples, reference implementations, or verified reference samples.
- Make endianness, field width, signedness, offset base, alignment, and
  length units explicit. Prefer `BinaryPrimitives` or the owning
  domain's existing binary reader. Decode packed fields explicitly.
- Check fixed-length reads with `ReadExactly` or an existing
  exact-read helper when a partial read cannot produce a valid result.
  Validate the source range before seeking or slicing, use `long`
  for file offsets, and narrow to `int` only after checking the
  bounds. In range checks, validate the offset before subtracting it
  from the file length. For record counts, account for record size before
  allocating or iterating.
- Validate input lengths, offset arithmetic, and allocation sizes.
  Prevent integer overflow and out-of-range reads.
- Mark unknown fields as unknown. Never document a guess as a confirmed
  fact.
- For unknown versions or unsupported variants, return a clear error or
  use a conservative fallback. Never silently corrupt input data.
- Document the trigger and reason for compatibility branches. When
  verified samples are available, describe a reproducible manual
  regression check. Do not add committed test code or fixtures.
- Do not remove apparently duplicated compatibility branches as cleanup
  unless there is evidence that they are no longer needed.
- Validate declared output lengths and expansion limits before
  decompressing untrusted inputs. Keep legitimate large samples within
  the supported contract. Document any intentional new limit and cover
  edge cases at the limit.
- Preserve serialized numeric enum values, config keys, and persisted
  defaults. For names, hashes, sizes, or protocol text, use the
  format-defined case rules and culture. Use ordinal comparisons for
  non-linguistic identifiers when the contract calls for them.

------------------------------------------------------------------------

## 3. C# Coding Conventions

### 3.1 General Style

- Use `PascalCase` for types, methods, properties, events, and public
  constants.
- Use `camelCase` for local variables and parameters.
- Use `_camelCase` for private fields.
- End asynchronous methods with `Async`, except where a framework
  requires an event-handler signature.
- Prefer clear, descriptive names over ambiguous abbreviations.
- Keep Nullable Reference Types enabled. Do not hide nullability
  problems by overusing the null-forgiving operator (`!`).
- Prefer explicit constructor injection for dependencies. Do not
  introduce a new dependency-injection framework for a trivial service.
- Dispose resources through `using`, `await using`, or an explicit
  ownership contract.
- Do not swallow exceptions. Catch exceptions only when recovery,
  skipping, or graceful degradation is genuinely possible, and preserve
  useful context.
- Never log secrets, tokens, or sensitive configuration values.

Additional implementation rules:

- Use guard clauses for invalid arguments and simple conditions. Split
  methods where parsing, validation, conversion, or side effects have
  independently understandable responsibilities. Keep related code
  together when extraction would hide a short, coherent workflow.
- Follow the surrounding file's formatting. Prefer clear typing and
  naming. Use `var` when the type is evident from the
  initializer. Prefer simple loops for hot parsing and streaming paths
  when they make allocation and control flow easier to verify.
- Use established domain types such as the existing read options, entry
  models, and format flags. Introduce records or immutable values where
  value equality or safe sharing is useful. Preserve mutability and
  serialization contracts that current callers rely on.
- Make optional values explicit in types and validation. Use empty
  collections for successful results without elements when absence has no
  separate meaning. Preserve a distinct absent, unavailable, or failed
  state when the caller must respond differently.
- Use `ArgumentException` and its subtypes for invalid API
  arguments, `InvalidDataException` for invalid binary input,
  and the existing domain or IO errors for environmental failures.
  Preserve exception context when translating it. Use `throw;`
  when rethrowing. Catch at the layer that can recover or present a
  useful error, and keep `OperationCanceledException` on the
  cancellation path.

### 3.2 API Visibility

- Prefer the least permissive visibility: use `private` where possible
  and `internal` rather than expanding an API to `public`.
- Treat public Core types and members as potential external contracts.
  Before changing signatures, inspect CLI, GUI, plugin, and other
  callers.
- Do not expand visibility merely to make tests access implementation
  details. Prefer testing public behavior; consider `InternalsVisibleTo`
  only when justified.
- Public models must not depend on Avalonia or CLI-specific types.
- Prefer the established interface or a compatible overload when adding
  a capability. Review return value semantics, collection ownership,
  optional defaults, nullability, and exception types in addition to
  the signature. Check external game and format processor contracts
  when editing types shared across load contexts.
- A read-only collection interface controls the API surface. Verify who
  holds a mutable reference to the same collection before sharing it
  across operations or threads.

### 3.3 Concurrency and UI

- Make the read/write threads and synchronization strategy for shared
  state explicit.
- Do not assume `List<T>`, `Dictionary<TKey,TValue>`, or ordinary arrays
  are safe for concurrent writes.
- Do not perform long-running I/O, callbacks, or UI operations while
  holding locks.
- Avoid unnecessary `Task.Run`. Schedule CPU-bound work or blocking I/O
  according to the actual workload.
- Use `async void` only for framework-required UI event handlers. Other
  asynchronous APIs should return `Task` or `Task<T>`.
- Access UI controls only from the UI thread.
- Use Avalonia's dispatcher/scheduling mechanism when background tasks
  update the UI.
- Long-running operations should support cancellation or clearly
  document why cancellation is not possible.

### 3.4 Async, Memory, and Resource Ownership in Implementations

- Use asynchronous APIs for genuinely asynchronous I/O. Use a bounded
  worker path for CPU-heavy or blocking archive work that must stay off
  the dispatcher. Keep `Task.Run` at the orchestration boundary
  unless a method explicitly owns scheduling. Avoid blocking on a task
  with `.Result` or `.Wait()` from the GUI thread.
- Pass the active operation's `CancellationToken` to operations
  that can honor it. Check it between expensive synchronous phases.
  Await or join outstanding work before disposing shared resources.
  Restore state and dispose owned handles in `finally`,
  `using`, or an equally clear owner-controlled scope.
- Keep critical sections short. State which fields a lock protects
  and use a consistent order when acquiring multiple locks. A
  thread-safe collection only makes its own operations safe; coordinate
  multi-step cache operations or ownership transfers explicitly.
- Use `ReadOnlySpan<byte>` for bounded synchronous parsing when
  a slice avoids a copy. Use `Memory<byte>` or an owned buffer
  when the data must survive an asynchronous call. Introduce pooling only
  when profiling or allocation volume warrants it. Return rented arrays
  on every exit path and finish all consumers before returning them.
- Bound queues and caches based on the workload, including unusually
  large entries. Measure allocation and working set before tuning
  memory or parallelism. Treat the GUI's existing large-object-heap
  mitigation as a local implementation choice. Use measurements to
  justify new forced collections or pressure-based changes.

------------------------------------------------------------------------

## 4. Comment and Documentation Standards

### 4.1 Default Rule: Do Not Add Comments

A comment must provide information that the code itself does not clearly
express. A comment is worth keeping when it answers at least one of
these questions:

- **WHY:** Why must this be implemented this way?
- **CONTRACT:** What must callers provide, and what does the method
  guarantee?
- **INVARIANT:** What state, ordering, or range must always remain
  valid?
- **FORMAT:** What does a binary-format field, offset, bit, or special
  layout mean?
- **COMPATIBILITY:** Which verified version or variant requires this
  special handling?
- **CONCURRENCY:** What are the thread-safety boundaries, lock scope, or
  memory-visibility requirements?
- **OWNERSHIP:** Who must dispose a stream, handle, cache, or buffer?
- **TRADE-OFF:** What limitation or compromise is introduced by a
  performance optimization?

If a comment merely translates the next line of code into natural
language, remove it.

### 4.2 Prohibited Low-Value Comments

Do not add comments like these:

``` csharp
// Get the number of files.
var count = files.Count;

// Iterate over all entries.
foreach (var entry in entries)
{
    // Process the entry.
    Process(entry);
}

// Initialize the list.
var items = new List<string>();

// Call the read method.
var data = ReadFile(path);
```

Also prohibited:

- A comment for every line of code;
- XML summaries that only repeat the member name or restate it without
  adding information;
- Vague statements such as "process here", "perform related logic", or
  "optimize performance";
- Unsupported claims about algorithms, complexity, performance
  improvements, or thread safety;
- Decorative section headers or separators added merely to increase
  comment volume;
- Comments that describe behavior that is no longer implemented;
- Commented-out legacy code. Git history is responsible for preserving
  old code;
- TODO/FIXME/HACK/XXX markers without a concrete reason.

**Do not automatically delete every short comment.** In complex parsers,
concise comments that identify protocol phases, explain field layouts,
or mark important state transitions may be valuable.

### 4.3 Examples of Useful Comments

``` csharp
// The index stores offsets relative to the payload section, not the file start.
// Keep this base offset when resolving each entry.
var absoluteOffset = payloadStart + entry.RelativeOffset;
```

``` csharp
// Release decoded payloads after indexing. Viewers reload them on demand;
// retaining all payloads can keep multi-gigabyte archives in memory.
archive.ReleaseEntryData(index);
```

``` csharp
/// <summary>
/// Opens an archive and returns a format-independent reader.
/// </summary>
/// <remarks>
/// The caller owns the returned reader and must dispose it.
/// </remarks>
public static IArchiveReader Open(string path)
{
    // ...
}
```

These examples demonstrate the expected style only. Actual comments must
be supported by the implementation and verified facts.

### 4.4 XML Documentation Rules

Use C# XML Documentation for public APIs in Core that are intended for
host or plugin use:

- Public types: use `<summary>`.
- Public methods and constructors: use `<summary>`; document meaningful
  parameters with `<param>`; document non-`void` results with
  `<returns>`.
- Document public exception contracts with `<exception>` when useful.
- Use `<remarks>` for thread safety, ownership, lifecycle, side effects,
  limitations, and important compatibility behavior.
- When an interface or base class already fully documents the contract,
  implementations may use `/// <inheritdoc />` to avoid duplication.
- Document properties and enum members when their business meaning is
  not obvious. Public members that are easy to misuse must be explained.
- Do not force XML documentation onto trivial private methods.
- A summary must not merely repeat an identifier or turn a method name
  into an empty sentence.
- Documentation must describe current behavior, not planned behavior.

Example:

``` csharp
/// <summary>
/// Opens an entry from the archive.
/// </summary>
/// <param name="index">Zero-based entry index.</param>
/// <returns>
/// The decoded entry. The returned data remains owned by the archive reader.
/// </returns>
/// <exception cref="ArgumentOutOfRangeException">
/// The index is outside the archive entry range.
/// </exception>
public ArchiveEntry LoadEntry(int index)
{
    // ...
}
```

Do not mechanically write "the path" or "the index" for every parameter.
Documentation should add meaningful constraints such as path format,
index range, or ownership when the type and name are not sufficient.

### 4.5 Inline Comments and Format Notes

- Place comments next to the code they explain.
- Use concise, complete, technically accurate English sentences,
  consistent with the source's English-first comment style.
- Use English for source-code comments and XML documentation.
  Developer-facing Markdown documents may use another language, but keep
  each document internally consistent.
- When explaining bit fields, offsets, and constants, include units,
  bases, or sources whenever possible.
- Algorithm notes should state important preconditions. Include
  time/space complexity only when meaningful and supported.
- Explain non-obvious branches, not obvious control flow.
- Use phase comments only when they genuinely help navigate a long
  parsing pipeline. Do not turn every statement into a section heading.

### 4.6 TODO / FIXME / HACK Management

Prefer tracking work in the issue tracker. Keep source comments only
when local context is necessary.

Recommended format:

``` csharp
// TODO(#123): Add support for the verified version-2 header layout.
// FIXME(#156): Prevent concurrent mutation of the shared index.
// HACK(#178): Keep the legacy fallback until old archive fixtures are retired.
```

Requirements:

- State the concrete missing behavior, defect, or temporary reason.
- Link an issue number when one exists.
- A `HACK` must explain why the current workaround is necessary and what
  condition allows it to be removed.
- Do not add vague markers such as `TODO: optimize later` or
  `FIXME: this is broken`.
- When modifying code, check whether nearby TODO/FIXME comments are
  still valid.
- Do not silently remove unresolved markers. Verify that the issue is
  fixed and mention the resolution in the change summary.

### 4.7 Generated Files and Third-Party Code

- `Npk/Generated/ExpkTables.g.cs` and the EggyParty plugin’s cipher tables: follow the generation
  instructions in the file header. Do not manually edit generated
  tables.
- `Audio/Wwise/WemCodebooksAoTuV.cs`: contains generated codebook data
  and third-party license information. Do not casually reorder, rewrite,
  or remove its license notice.
- Identity V's bundled mapping indexes belong to its game plugin. Use
  the existing index generation tools and verify source provenance,
  version, counts, and packaged paths when index data changes.
- Apply the same source-protection rules to other files marked
  `<auto-generated>`, generator output, or third-party content.
- When generated output must change, update the generator/source first
  and regenerate the file.
- Never remove, shorten, or rewrite copyright notices or license text.

### 4.8 Comment Review Checklist

After each code change, review only comments in the changed code and
directly affected areas:

1.  Does this comment provide additional information?
2.  Can the same information be read directly from the code?
3.  Is the statement supported by source code, a specification, a test
    vector, or a verified sample?
4.  Does the modified implementation still satisfy the comment?
5.  Are ownership, boundary conditions, or compatibility changes
    missing?
6.  Would this information belong in XML documentation, an ADR, or a
    format document instead?
7.  Can the comment be removed without making the code harder to
    understand?

Do not bulk-edit unrelated comments or use repository-wide comment count
as a quality metric.

------------------------------------------------------------------------

## 5. Mandatory AI Change Workflow

### Before Editing

1.  Read this file and relevant documentation in the target directory.
2.  Inspect the target class, direct callers, related data models, and
    configuration.
3.  Search for interface implementations, call sites, and affected
    public APIs.
4.  Identify generated files, third-party code, and license constraints.
5.  Define the behavior boundary and compatibility risks of the proposed
    change.
6.  If the intent of the existing implementation is unclear, report the
    uncertainty instead of rewriting it based on a guess.
7.  Trace the normal entry point and name what will prove the change.
    Record the affected format and variant, the intended result, and at
    least the relevant failure or boundary condition. For a regression,
    identify the input and the faulty state or output.
8.  Inspect the Git diff or existing work before editing. Preserve
    uncommitted changes belonging to the user. Use the narrowest change
    that covers the supported inputs and the reported failure.

Use the task-specific starting point and verify through the real caller.

| Task | Start here | Verify through |
| --- | --- | --- |
| Fix archive reads or add a container variant | `ArchiveFactory`, the concrete reader, and existing options for that format | CLI `info`/`list` and the affected decode/export path. Include companion packages where required. |
| Add or fix a resource decoder | The owning Core format module and the processor registration if autodetection is involved | A representative resource plus the host path that calls the decoder. Check the reported suffix and output structure. |
| Change a game, path index, or Wwise mapping | The game's headless plugin, its mapping registration, and the existing index tools | Selecting the game, restoring a known path or event, and discovering the plugin from the built host. |
| Change previews, selection, or desktop state | The active XAML handler, `MainWindow`, and the viewer or settings owner | The actual Avalonia flow, including repeated operation or unload where relevant. |
| Add or change a CLI command | CLI dispatch and shared command classes, or `IGameCommand` in the owning plugin | `--help`, valid and invalid invocations, output files, and exit codes. |
| Change publish, data, or native dependencies | The relevant project and plugin build targets | Clean build and publish output, runtime discovery, and the applicable target platform. |

### While Editing

1.  Preserve the existing project layers and dependency direction.
2.  Reuse existing abstractions. Do not duplicate parsing, decryption,
    caching, or path-recovery logic.
3.  Decide whether a comment is necessary before adding it.
4.  Update affected documentation and comments when behavior changes.
5.  Do not swallow exceptions or hide data corruption behind broad catch
    blocks.
6.  Do not make unrelated formatting, naming, comment, or file-layout
    changes.
7.  Do not put unverified assumptions into comments, XML documentation,
    or architecture documents.
8.  Follow the existing naming and error-reporting conventions. Make
    correctness checks explicit before adding a performance
    optimization. Review the order of side effects so cancellation or a
    partial failure leaves a usable state or a clear failure.
9.  Preserve compatibility in call sites that share the implementation.
    Update any affected build packaging and runtime discovery in the
    same change when the feature depends on them.

### After Editing

1.  Review the complete diff, especially new comments and public APIs.
2.  Remove redundant, vague, outdated, or unsupported comments.
3.  Check resource disposal, cache lifetime, concurrent access, and
    UI-thread boundaries.
4.  Run builds, self-tests, and tests appropriate to the change.
5.  Report the commands actually executed and their results. Explicitly
    identify checks that were not run.
6.  Summarize behavior changes, compatibility risks, unresolved issues,
    and new TODOs.
7.  Never claim that code was validated unless the relevant build,
    existing validation command, or manual check was actually executed.
8.  Check the staged paths and `git diff --cached --check` before
    committing. Keep local settings, archives, generated build outputs,
    validation fixtures, and credentials out of the change. If asked to
    push, confirm the destination and branch and verify the remote
    commit after the push.

------------------------------------------------------------------------

## 6. Validation Policy — No Test Code in the Repository

**Do not add or commit test projects, unit tests, integration tests, test
cases, test fixtures, test-only scripts, or test-framework dependencies.**
The repository should remain focused on the application and production
codebase.

This is an explicit project constraint, not a temporary backlog item.
Do not propose creating a `tests/` directory or a dedicated test project
unless the repository owner explicitly changes this policy.

Use the following validation approaches as applicable to the change.

- Build the solution and relevant projects.
- Run existing application validation commands, including the current
  CLI `selftest` command where applicable. Preserve its existing behavior,
  but do not expand it with new test cases unless explicitly requested.
- Perform focused manual smoke checks for the changed workflow.
- Use existing real-world or user-provided sample files when available.
  Do not commit sample archives, fixtures, or expected-output files for
  testing.
- If temporary scripts or test harnesses are necessary during development,
  keep them outside the repository and do not include them in commits.
- For binary output, inspect relevant lengths, headers, offsets, hashes,
  or structural properties using temporary tools or manual verification.
- Document reproducible manual verification steps in the change summary
  when useful; do not turn them into committed test code.

### Build and Existing Checks

Run the applicable commands from the solution root. Build the release
configuration before using `--no-build`.

```bash
dotnet --info
dotnet build NeoXtractor.slnx -c Release
dotnet run --project src/NeoXtractor.Cli -c Release --no-build -- --help
dotnet run --project src/NeoXtractor.Cli -c Release --no-build -- selftest --vectors "/path/to/vectors.json"
```

Without `--vectors`, `selftest` searches for
`tests/vectors.json` in ancestor directories. Put supplied optional
vectors for processors and game plugins alongside the main vector file.
For game-specific `parse` and `convert` cases in `mesh_vectors.json`,
set `game_id` to the corresponding plugin ID.
The current tree omits the fixtures. If they are unavailable, state that
the corresponding check could not run. Report a GUI resource warning
when the build cannot find `PythonAssetsDir` or a supported assets
layout. Distinguish those optional desktop resources from the separately
packaged plugin indexes and game definitions.

### Manual and Runtime Verification

| Change | Evidence to collect |
| --- | --- |
| Binary parser or reader | Open representative supported variants and compare entry count, offsets or metadata, names, and selected payload lengths or hashes. Exercise a truncated, invalid, or missing input as relevant. |
| IDX/WPK resolution | Test matched IDX/WPK companions and any applicable standalone FKPW file. Check missing packages, short reads, retry after transient unavailability, and the expected merge/path-restoration options. |
| Archive lifecycle or concurrency | Close and reopen the archive, cancel during the changed phase, and verify no stale row or progress reaches the next session. If parallel decode changes, compare serial and parallel output on the same entries and cover the serial-only reader path when applicable. |
| Export or format processing | Compare named output and actual content in raw and decoded modes when applicable. Include output location, batch failures, and path collisions or unusual names if the change touches destinations. |
| GUI behavior | Build the GUI and exercise the affected screen on the relevant platform. Use a temporary working directory for settings checks. Test the active view, cancellation, reloading, or error feedback where the change touches them. |
| Game plugin, build, or publish packaging | Verify game discovery, data files, and private dependencies in `plugins/<Game>/` for build and publish. Verify CLI startup without desktop companions. Exercise desktop discovery and native libraries on the relevant runtime identifier. |
| Documentation only | Check changed Markdown, links, paths, identifiers, and example commands against the actual tree. Run builds or runtime checks when the documentation change needs that evidence. |

For a performance claim, identify the samples, byte and entry totals,
platform, runtime, configuration, concurrency, timing scope, and failure
counts. Separate archive open, decode and detection, optional conversion,
and output writes. Use comparable warm/cold runs and the same output
stage when comparing implementations. Report the environment and skipped
checks so the result is reproducible.

Do not add test-framework packages or test-only project references.
Quality gates should focus on successful builds, existing validation
commands, static analysis, documentation checks, and review of the actual
diff. Consider introducing `.editorconfig`, `Directory.Build.props`,
Roslyn analyzers, and XML documentation warnings in stages. Define the
rules and existing-code baseline first. Do not enable a large set of
warnings all at once and mix the entire historical backlog into a feature
change.

------------------------------------------------------------------------

## 7. Recommended Documentation Layout

When adding documentation, prefer the following layout instead of
putting all design explanations into source comments:

``` text
docs/
├── architecture/
│   ├── overview.md
│   ├── module-boundaries.md
│   ├── archive-lifecycle.md
│   └── threading-and-memory.md
├── decisions/
│   ├── ADR-0001-archive-reader-boundary.md
│   └── ADR-0002-entry-cache-lifecycle.md
├── formats/
│   ├── npk-expk.md
│   ├── idx-wpk.md
│   ├── wwise-wem-bnk.md
│   └── mesh.md
└── development/
    ├── build-and-test.md
    └── coding-and-documentation.md
```

### Architecture Decision Records (ADRs)

Use ADRs for design decisions with cross-module or long-term impact.
Each ADR should record:

- **Context:** Background, problem, and constraints;
- **Decision:** The selected approach;
- **Alternatives:** Other approaches considered;
- **Consequences:** Benefits, costs, and risks;
- **Revisit conditions:** Conditions under which the decision should be
  reconsidered.

An ADR records why a design was selected. A source comment records a
non-obvious constraint in the current implementation. They are not
substitutes for each other.

Format-research documents must distinguish between:

- Verified facts;
- Information from public references or reference implementations;
- Hypotheses inferred from samples;
- Unresolved questions.

Never label an inference as a confirmed format specification.

------------------------------------------------------------------------

## 8. Suggested Refactoring Priorities

The following are potential future directions, not requirements to
complete everything at once.

### P0: Establish Safety Boundaries

- Preserve host-to-Core and plugin-to-contract dependencies.
- Make the owner of the archive, viewers, and active operations
  explicit when moving code out of `MainWindow`.
- Review archive reader, stream, and cache ownership when editing the
  archive lifecycle. Extend the guide when an implementation change
  alters those contracts.
- Keep the documented `selftest` command in sync when its inputs
  or vector discovery change.

### P1: Reduce Host Entry-Point Complexity

- Keep command implementations out of CLI `Program.cs`.
- Keep archive-session transitions and UI selection in `MainWindow`.
  `ArchiveListViewModel` owns file rows, bindable filters and folder projection.
  `ArchiveExportProgress` owns export progress display, and `ViewerWindows`
  owns detached viewer creation and cleanup.
- Clarify the responsibilities of Views, ViewModels, and Viewers. Do not
  let GUI code take ownership of low-level format parsing.

### P2: Establish Lightweight Regression Verification

- Keep validation lightweight: use solution builds, the existing CLI
  `selftest`, and focused manual smoke checks.
- Do not create test projects, test classes, test fixtures, or test-only
  scripts in the repository.
- Keep any temporary validation harness outside the repository and
  exclude it from commits.
- Record important manual verification steps in the change summary when
  they help future maintainers.

### P3: Automate Quality Governance

- Introduce `.editorconfig` and shared build properties.
- Enable appropriate Roslyn and StyleCop rules.
- Gradually enable XML documentation checks for public Core APIs.
- In Pull Requests, focus on newly introduced issues instead of blocking
  development on the entire historical backlog.
- Use AI semantic review for added or modified comments, but never treat
  AI review as a replacement for compilation, tests, or human
  verification.

------------------------------------------------------------------------

## 9. Pull Request / Task Completion Checklist

Before submitting code, verify each applicable item:

- [ ] The change respects existing project layers and introduces no
  reverse dependency.
- [ ] No unnecessary project, abstraction, or large-scale file migration
  was introduced.
- [ ] Public API behavior, visibility, and compatibility were reviewed.
- [ ] Binary parsing includes boundary validation and avoids obvious
  offset/length overflow risks.
- [ ] Ownership and disposal responsibilities for streams, caches,
  handles, and large arrays are clear.
- [ ] Background work does not block the UI thread.
- [ ] Cancellation, failure, repeat operations, and disposal leave
  consistent archive, cache, or UI state.
- [ ] Changes to plugins were checked at their runtime discovery and
  packaging boundaries.
- [ ] Changes to export preserve the output location, naming, and
  byte stage required by the user.
- [ ] New comments explain reasons, contracts, constraints, or formats
  rather than restating code.
- [ ] No vague TODO, FIXME, or HACK markers were added.
- [ ] Affected existing comments and documentation were updated.
- [ ] Generated files and third-party licenses were not modified
  incorrectly.
- [ ] Applicable builds, existing validation commands, and manual smoke
  checks were run; skipped checks are explicitly identified.
- [ ] No test projects, test cases, fixtures, or test-only scripts were
  added to the repository.
- [ ] The final summary lists changes, verification results, and
  unresolved risks.

**Final quality standard:** Code expresses behavior. Types and
interfaces express contracts. Comments explain implicit knowledge.
Architecture documents record cross-module design decisions. Do not use
comments as a substitute for clear code, and do not let AI use large
amounts of prose to conceal an unclear implementation.
