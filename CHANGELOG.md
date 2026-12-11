# Changelog

All notable changes to hlx-toolkit's publishable artifacts are documented in
this file. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

`HLX.App`, `HLX.Viewer`, and `HLX.GamelibGenerator` each version and release
independently (see each project's `<Version>`). Entries are grouped by
artifact, then by version.

Add entries under the relevant artifact's `[Unreleased]` section as changes
land. Before tagging a release, move that artifact's `[Unreleased]` entries
under a new `[X.Y.Z] - YYYY-MM-DD` heading, and bump `<Version>` in that
artifact's `.csproj` to match the tag (e.g. `HLX.App/X.Y.Z`) — the
corresponding `publish-*.yml` workflow checks this and fails otherwise.

Shared libraries (`HLX.Core`, `HLX.Analysis`, `HLX.Decompiler`) don't release
independently.

## HLX.App

### [Unreleased]

### [0.0.3] - 2026-12-11

Support HashLink bytecode v7

- `HLX.Core` now models and fully round-trips bytecode v7: the header's `file_size`
  and 16-byte `build_id`, enum constructor parameter names (`pnames`) and per-function
  local names (`lnames`) are retained instead of skipped. v7 files previously parsed
  but could not be re-emitted, because the writer did not know about those fields
- Enum details show v7's constructor parameter names alongside their types, and
  function details show the function's v7 local name when it has one

### [0.0.2] - 2026-09-13

Support HashLink 2.0 bytecode (version 6) alongside the existing 1.16 (version 4) support

- `HLX.Core`'s bytecode reader (`HlReader.cs`) now accepts bytecode version 6, previously capped
  at 5, and reads the extra per-assign debug field HashLink 2.0 added - without it, every function
  parsed after the first one with a debug-assigned local would desync and read as garbage

### [0.0.1] - 2026-07-19

- Initial release: Avalonia desktop GUI for browsing HashLink bytecode - tree
  view of types/functions/globals, search, find-usages, and decompiled-source
  view.

## HLX.Viewer

### [Unreleased]

### [0.0.3] - 2026-12-11

Support HashLink bytecode v7

- `HLX.Core` now models and fully round-trips bytecode v7 (header `file_size`/`build_id`,
  enum constructor parameter names, per-function local names), so a v7 `hlboot.dat`
  reads and re-emits byte-for-byte instead of being parsed with those fields discarded
- `summary` prints the v7 header's file size and build id, `class <enum>` lists
  constructor parameter names, and `disasm` shows a function's v7 local name

- Added a `stubs <prefix> [maxOps] [all]` subcommand. A shipped game build keeps unreferenced code
  compiled in, and `funcs` gives no way to distinguish a stripped-down body from real logic - both
  are just names in a list. `stubs` ranks the functions sharing a name prefix by instruction count,
  lists everything at or under `maxOps` (default 4), and reports the ratio; `all` lists the whole
  prefix by size instead. This is how the Farever client's server code was found to still be present
  but unreferenced - `Server::startInstance` is 2 ops, while `Server::start` and
  `Server::initLocal` have no callers at all
- Added a `decompile <findex>` subcommand, mirroring the existing `disasm` one. It runs the
  `GraphBuilder` -> `DominatorTree` -> `PostDominatorTree` -> `LoopForest` -> `IrLowering` ->
  `AstBuilder` -> `HaxePrinter` pipeline that `HLX.App` uses for its decompiled view, and prints
  a `// <Type>::<name>  fn#<N>  <signature>` header followed by the pseudocode. `HLX.Viewer` now
  references `HLX.Decompiler`, which transitively pulls in `HLX.Analysis`
- `funcs` now reports static members. Statics live on the companion type as `bindings` rather
  than `protos`, so the previous instance-proto-only walk never surfaced them - `getMPManConfig`,
  `startInstance` and `startGameServer` were all invisible. Companion names are mapped back to
  their owner (`lib.$Network` -> `lib.Network`, `mpman._UserID.$UserID_Impl_` -> `mpman._UserID`),
  and the flattened binding field index is offset by the ancestor field count to recover the real
  member name

### [0.0.2] - 2026-09-13

Support HashLink 2.0 bytecode (version 6) alongside the existing 1.16 (version 4) support

- `HLX.Core`'s bytecode reader (`HlReader.cs`) now accepts bytecode version 6, previously capped
  at 5, and reads the extra per-assign debug field HashLink 2.0 added - without it, every function
  parsed after the first one with a debug-assigned local would desync and read as garbage

### [0.0.1] - 2026-07-19

- Initial release: scriptable CLI inspector for HashLink bytecode - dumps
  types, functions, disassembly, and classes from a `.hl`/`hlboot.dat` file.

## HLX.GamelibGenerator

### [Unreleased]

### [0.0.6] - 2026-12-11

Support HashLink bytecode v7

- Enum constructor parameters now use the names v7 stores in the bytecode
  (`Player(uid:String, uname:String)` instead of `Player(a0:String, a1:String)`), falling
  back to positional names on older bytecode or when a stored name is missing, invalid or
  duplicated. `HLX.Core` also round-trips v7 fully now, so the generator runs unchanged
  against a v7 `hlboot.dat`

Generate wrappers for Haxe abstracts/typedefs over a primitive, whose statics were previously
unreachable

- A Haxe abstract over a primitive has no runtime class of its own. The compiler emits it as
  `<pkg>._<Name>.<Name>_Impl_` (instance shell) plus a `<pkg>._<Name>.$<Name>_Impl_` companion
  holding the statics. Both are dropped as compiler-private by `Naming.HasUnreferenceableSegment`,
  so a type like `mpman.UserID` had no wrapper at all and its statics were only reachable via
  hand-written `HlxRuntime.resolveType`/`resolveStaticMember` calls
- `ClassCollector.TryGetAbstractPublicName` now recognises that shape and emits a wrapper under
  the public name (`mpman/UserID.hx`), with `RuntimeTypeName` pointed at the `_Impl_` shell so
  `HlxRuntime.resolveType` still resolves against the real type - the same split the std wrapper
  rename step already uses. On this `hlboot.dat` that is 33 new files, including
  `mpman/UserID.hx`, `hxbit/MapProxy.hx`, `h3d/Matrix.hx` and `shiro/physics/math/Vec3.hx`
- Std namespaces (`haxe.`/`hl.`/`sys.`) are skipped: a wrapper emitted at the type's own path
  (`hl/Bytes.hx`) would sit on the mod's classpath ahead of the real `hl.Bytes` and shadow it, and
  the std pipeline already owns those names via `StdWrapperClassifier`
- The change is purely additive - every previously generated file is byte-identical

### [0.0.5] - 2026-09-13

Support HashLink 2.0 bytecode (version 6) alongside the existing 1.16 (version 4) support

- `HLX.Core`'s bytecode reader (`HlReader.cs`) now accepts bytecode version 6, previously capped
  at 5, and reads the extra per-assign debug field HashLink 2.0 added - without it, every function
  parsed after the first one with a debug-assigned local would desync and read as garbage

### [0.0.4] - 2026-08-14

Fixes generated enum constructors with params calling the wrong runtime resolution path.

- Enum constructors with params now call `HlxRuntime.constructEnum` instead of resolving/
  invoking a companion-class static method - enums have no such method to resolve (`hl_type_enum`
  carries no function pointers; HL builds these values from layout data alone), so the old path
  was silently wrong for every param-taking enum constructor

### [0.0.3] - 2026-08-07

Closes the two remaining places a generated field/return silently erased to `Dynamic` even
though a precise, cross-module-safe Haxe type was available.

- `hl.types.ArrayObj`-backed fields/returns now map to `hl.types.ArrayBase` (typed `.length`/
  `.getDyn(i)` access) instead of the incorrect `Array<Dynamic>` fallback, which crashed at
  runtime the moment a mod actually read the value (`hl.types.ArrayDyn`, the genuinely
  boxed-`Dynamic`-backed array kind, is unaffected and still maps to `Array<Dynamic>`)
- Native abstract types (`dx_device`, `dx_resource`, ...) now map to a real `hl.Abstract<"name">`
  instead of falling back to `Dynamic` - every generated reflective read of one is routed through
  `HlxRuntime.resolveAbstract` so the cross-module cast succeeds

### [0.0.2] - 2026-07-22

Closes the last two places a generated mod wrapper could break on a routine game update instead of a real API change.

- Enum isXxx() checks no longer break when a game update reorders enum constructs
- Generated constructors resolve live at runtime instead of a bytecode index baked in at generation time

### [0.0.1] - 2026-07-19

- Initial release: offline CLI that reads a game's `hlboot.dat` and emits
  typed Haxe gamelib wrappers (one `abstract` per game class) for mods to
  compile against.
