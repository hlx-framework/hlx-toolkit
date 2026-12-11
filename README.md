# hlx-toolkit

C#/.NET tools for inspecting HashLink (`.hl`/`hlboot.dat`) bytecode and generating
typed Haxe gamelib wrappers for the `hlx-framework` modding stack. 

## HLX.Core

Library. Zero dependencies beyond .NET. Reads/writes the raw HashLink binary
format into an `HlModule` (types, functions, opcodes, strings/ints/floats
pools). Every other project builds on this model; it does no interpretation
of its own.

```csharp
using var stream = File.OpenRead("hlboot.dat");
HlModule module = HlReader.Read(stream);

File.WriteAllBytes("copy.hl", HlWriter.ToBytes(module));
```

`HlWriter` is the exact inverse of `HlReader`: a module it parsed re-serializes
to byte-identical output. That round trip is enforced by a test against the
fixture, and it doubles as a proof the reader is complete - a field the reader
drops shows up immediately as a byte mismatch. It is also the comparison oracle
the decompiler needs, since a re-serialized file can be diffed against its
original without an `hl` VM in the loop.

Debug builds carry a per-function `assigns` table (the `HlAssign` records on
`HlFunction`) that maps local variable names to the instruction that writes
them. `HlReader` used to read and discard it; it is now preserved.

## Verification harness

`.tools/roundtrip/verify.sh` checks the reader/writer two ways: byte-for-byte,
and by executing the re-emitted files under a HashLink VM and comparing output.
See [.tools/roundtrip/README.md](.tools/roundtrip/README.md).

The writer has also been checked against a real 14.8 MB HashLink 2.0 game module
(v6 bytecode: 47,298 types, 31,090 globals, 48,047 functions, 120,742 debug
assigns) and round-trips it byte-for-byte. Decompiling all 48,047 functions of
that module completes without error, which is what the structuring and
lowering passes are exercised against.

Bytecode v7 is covered the same way: a real 16.7 MB game module (v7: 50,512
types, 34,550 globals, 51,575 functions) reads and re-serializes byte-for-byte,
including the header's file size/build id, enum constructor parameter names and
per-function local names.

## HLX.Analysis

Library. Depends on `HLX.Core`. Control-flow graph construction, call graphs,
and name/type/reference indexes over a parsed `HlModule` - the shared
analysis layer consumed by `HLX.Decompiler` and `HLX.App`.

Three of those indexes feed the decompiler:

- **`VariableNames`** - HashLink reuses registers, so a register is not a variable;
  one register can hold several different locals over a function's life. This
  reconstructs which source-level name each register holds *at each instruction*
  from the debug assigns table, so output reads `running` rather than `r3`. It
  covers locals and parameters alike, and degrades to register numbers when the
  module carries no debug info.
- **`GlobalNames`** - HashLink v4+ stores nothing but type indices for globals, so
  their names are genuinely gone. The reverse link survives though - a class or enum
  records the slot holding its own value - which recovers `String`, `Std`,
  `FixtureState` and friends. The rest get a synthesized `g<slot>`, which is what
  generated source needs in order to declare and reference them.
- **`DefUse`** - which register each instruction writes and reads, and whether a
  definition may be moved forward into its single use.

## HLX.Decompiler

Library. Depends on `HLX.Core` + `HLX.Analysis`. Lowers bytecode into IR, then
into a structured AST (if/while/switch), then pretty-prints Haxe-like source
via `HaxePrinter`. Used by `HLX.App`'s decompile view and (for type-naming
only) by `HLX.GamelibGenerator`.

Lowering recovers expressions rather than just renaming registers: a definition
read exactly once, by an instruction close enough behind it to move it into,
becomes an operand of that instruction instead of a statement of its own. So

```
r3 = 2.5;            //      r2 = r2 + 2.5;
r2 = r2 + r3;   ->    r8 = std.itos(r5, new Ref(r5));
```

Folding is confined to a single basic block - a value defined in one block and read
in another cannot be moved across the boundary - and anything it cannot fold is
still emitted, so no instruction is ever dropped.

On top of that, `Idioms` recovers the standard-library calls Haxe compiles *from*
source: `String::__add__(a, b)` is printed as `a + b`, and `std.itos(x, new Ref(x))`
as `Std.string(x)`. These are matched by resolved function name, never by index,
because indices are reassigned per build. In a real game module string concatenation
alone was the single most common call by a wide margin.

## HLX.Viewer

CLI. A quick, scriptable inspector - no analysis/decompilation, just raw
model dumps. Published on [NuGet.org](https://www.nuget.org/packages/HLX.Viewer)
as a .NET tool:

```
dotnet tool install -g HLX.Viewer

hlx-viewer <file.hl|hlboot.dat> types [filter]
hlx-viewer <file.hl|hlboot.dat> funcs [filter]
hlx-viewer <file.hl|hlboot.dat> stubs <prefix> [maxOps] [all]
hlx-viewer <file.hl|hlboot.dat> disasm <findex>
hlx-viewer <file.hl|hlboot.dat> class <name>
hlx-viewer <file.hl|hlboot.dat> decompile <findex>
hlx-viewer <file.hl|hlboot.dat> emit <outDir> [package] [--signatures-only]
```

`emit` writes the module back out as Haxe source - packages, classes, fields,
methods, statics and enums, with bodies from the same lowering pipeline the
`decompile` view uses. Field, method and enum-constructor order is preserved,
because those tables are indexed by the rest of the toolkit. Bodies declare their locals: a variable is introduced with `var` at its first
assignment, registers the debug info never named get a `tmp<n>` identifier, and
the receiver prints as `this`. Statics come from the `$Class` companion with
their real bodies; a companion slot that names data rather than code is emitted
as a static variable instead of a fabricated function.

### Emitting a whole module

```
hlx-viewer <file.hl> emit <outDir> [package] [--signatures-only] [--threads=N|all] [--stats]
```

Emission is streamed and, with `--threads`, parallel: workers emit types and hand
finished declarations to a pool of writers, so neither side waits on the other.
A bounded queue keeps the memory profile flat - about 350 MB across a 47k-type
module, whether it takes 15 seconds or five minutes. Order is only defined with
one thread, but the output is identical either way.

Worth knowing, because each of these cost real time to find:

- **Emit threads are not the bottleneck.** On a fast filesystem emission of the
  game module is ~20s; onto a mounted Windows volume the same run is ~50s, and
  most of that is file-write latency. `--threads` helps most where writes are slow.
- **A recursive structural type will hang you.** A virtual type whose field
  refers back to its own shape cannot be expanded inline, and the expansion
  branches rather than nests, so a depth limit does not stop it - a shape with
  five fields reached an 83 MB single line. Such a shape becomes a named
  `typedef` beside the class that introduced it.
- **Types from the standard library are not redeclared.** Haxe declares them
  already, and the bytecode carries its own copy: the game module contains 1,164
  separate declarations of the same `String` class, which all collapse onto one
  output path. The std names are matched case-insensitively, because HashLink
  spells them inconsistently - both `EReg` and the `ereg` abstract appear, and on
  a case-insensitive filesystem those are one file, not two.
- **Names are length-capped.** Haxe mangles anonymous types by concatenating
  their whole signature; some run to several hundred characters, which is longer
  than a path component can be.

The emitter also reports two distinct types landing on one path rather than
letting the second quietly overwrite the first.

It still is not compilable output. Haxe has no `goto`, so the functions whose
control flow will not structure (~3,750 across a large module) are emitted in a
form it cannot parse, and a local first assigned inside a block that later reads
it outside needs hoisting, since Haxe scopes `var` to its block.

Or run from source:

```
dotnet run --project src/HLX.Viewer -- <file.hl|hlboot.dat> types [filter]
```

## HLX.App

Avalonia desktop GUI. Tree-based browsing of types/functions/globals, search,
find-usages, and decompiled-source views - the graphical counterpart to
`HLX.Viewer`, built on the same `HLX.Core`/`HLX.Analysis`/`HLX.Decompiler`
layers (no parsing/analysis logic of its own).

```
dotnet run --project src/HLX.App
```

## HLX.GamelibGenerator

CLI. Depends on `HLX.Core` + `HLX.Decompiler`. Offline, dev-time tool that
reads a game's `hlboot.dat` and emits one strongly-typed Haxe
`abstract ClassName(Dynamic)` wrapper per game class (a "gamelib") for mods to
compile against. Published on
[NuGet.org](https://www.nuget.org/packages/HLX.GamelibGenerator) as a .NET
tool:

```
dotnet tool install -g HLX.GamelibGenerator

hlx-gamelib-generator <path/to/hlboot.dat> <output/directory>
```

Or run from source:

```
dotnet run --project src/HLX.GamelibGenerator -- <path/to/hlboot.dat> <output/directory>
```

## tests/

xUnit test projects mirroring `src/` (`HLX.Core.Tests`, `HLX.Analysis.Tests`,
`HLX.Decompiler.Tests`, `HLX.App.Tests`), plus `tests/fixtures/` holding sample
`hlboot.dat` files used across all of them.
