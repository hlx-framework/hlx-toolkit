using HLX.Core.IO;

namespace HLX.GamelibGenerator;

class Program
{
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--scan-std")
        {
            // Dev-time only: prints C# dictionary-initializer syntax to paste into
            // KnownModuleQualifiedPaths after a Haxe version bump.
            var scanned = StdLibScanner.Scan(args.Length > 1 ? args[1] : "/usr/share/haxe/std");
            foreach (var (k, v) in scanned.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                Console.WriteLine($"        [\"{k}\"] = \"{v}\",");
            return 0;
        }

        // --prune is accepted anywhere, and on the same call that generates.
        bool prune = args.Contains("--prune");
        var positional = args.Where(a => a != "--prune").ToList();
        if (positional.Count < 2)
        {
            Console.WriteLine("Usage: HLX.GamelibGenerator [--prune] <path/to/hlboot.dat> <output/directory>");
            return 1;
        }

        string hlbootPath = positional[0];
        string outDir = positional[1];

        Console.WriteLine($"[HLX.GamelibGenerator] Parsing {hlbootPath}...");

        HLX.Core.HlModule module;
        try
        {
            using var stream = File.OpenRead(hlbootPath);
            module = HlReader.Read(stream);
        }
        catch (Exception ex)
        {
            // Raised before any prune, so --prune can never empty the output on bad input.
            Console.WriteLine($"[HLX.GamelibGenerator] Failed to read '{hlbootPath}': {ex.Message}");
            return 1;
        }

        Console.WriteLine($"[HLX.GamelibGenerator] Parsed OK - {module.Types.Length} types, {module.Functions.Length} functions, {module.Natives.Length} natives.");

        // Candidate names must be collected for both classes and enums before the
        // shared HaxeTypeMapper is built, since it needs both full sets to resolve an
        // in-scope reference; each collector's CollectAll then runs against it.
        // Constructor recovery is an independent, standalone bytecode scan.
        var ctorCollector = new ConstructorCollector(module);
        Console.WriteLine($"[HLX.GamelibGenerator] Constructor recovery: {ctorCollector.TotalCandidateSitesFound} New+Call site(s) found, " +
            $"{ctorCollector.ClassesResolved} class(es) with an unambiguous constructor, " +
            $"{ctorCollector.ClassesAmbiguous} with ambiguous/conflicting candidates (skipped).");

        var collector = new ClassCollector(module, ctorCollector.ConstructorFindexByTypeIndex);
        var enumCollector = new EnumCollector(module);
        // includedClassNames/includedEnumNames is the union of ordinary candidates and std
        // wrapper candidates - std types can reference each other and ordinary game classes
        // can reference std types, both directions, through the exact same "in scope" check
        // (see HaxeTypeMapper.MapObjectType/MapEnumType).
        var mapper = new HaxeTypeMapper(
            module,
            collector.CandidateNames.Union(collector.StdWrapperCandidateNames).ToHashSet(StringComparer.Ordinal),
            enumCollector.CandidateNames.Union(enumCollector.StdWrapperCandidateNames).ToHashSet(StringComparer.Ordinal));
        collector.CollectAll(mapper);
        enumCollector.CollectAll(mapper);

        // Std wrapper output routing: rename each std wrapper candidate's own GameClass/
        // GameEnum so its generated file lands under hlx/std/** instead of colliding with
        // its own real bytecode name - RuntimeTypeName keeps the real name the host process
        // actually knows (see GameClass.RuntimeTypeName's doc comment). Must happen before
        // GenericGrouping.Run and before the file-write loop below, both of which key off
        // FullName/package for directory layout.
        foreach (var c in collector.Classes)
            if (collector.StdWrapperCandidateNames.Contains(c.FullName))
            {
                c.RuntimeTypeName = c.FullName;
                c.FullName = Naming.StdWrapperPackagePrefix + c.FullName;
            }
        foreach (var e in enumCollector.Enums)
            if (enumCollector.StdWrapperCandidateNames.Contains(e.FullName))
            {
                e.RuntimeTypeName = e.FullName;
                e.FullName = Naming.StdWrapperPackagePrefix + e.FullName;
            }

        Console.WriteLine($"[HLX.GamelibGenerator] {collector.TotalObjectTypes} object types total " +
            $"({collector.CompanionTypes} companions, {collector.ExcludedByNamespace} excluded by namespace, " +
            $"{collector.ExcludedUnreferenceable} private/nested/unreferenceable, " +
            $"{collector.ExcludedInvalidIdentifier} not valid Haxe type paths, " +
            $"{collector.ExcludedTooLong} too long to be a safe output path) - " +
            $"{collector.CandidateNames.Count} classes in scope for generation, " +
            $"{collector.StdWrapperCandidateNames.Count} std wrapper class(es) discovered fresh from this hlboot.dat.");

        Console.WriteLine($"[HLX.GamelibGenerator] {enumCollector.TotalEnumTypes} enum types total " +
            $"({enumCollector.ExcludedByNamespace} excluded by namespace, " +
            $"{enumCollector.ExcludedUnreferenceable} private/nested/unreferenceable, " +
            $"{enumCollector.ExcludedInvalidIdentifier} not valid Haxe type paths, " +
            $"{enumCollector.ExcludedTooLong} too long to be a safe output path) - " +
            $"{enumCollector.CandidateNames.Count} enums in scope for generation, " +
            $"{enumCollector.StdWrapperCandidateNames.Count} std wrapper enum(s) discovered fresh from this hlboot.dat.");

        var grouping = GenericGrouping.Run(collector.Classes);

        Console.WriteLine($"[HLX.GamelibGenerator] {grouping.Singles.Count} plain wrappers, " +
            $"{grouping.Groups.Count} collapsed @:generic wrapper(s) covering {grouping.Aliases.Count} concrete instantiation(s), " +
            $"{collector.SkippedMembers} member(s) skipped across all classes (see per-file notes), " +
            $"{collector.ClassesWithConstructor} class(es) got a constructor.");

        // After parsing and collection, so a bad hlboot.dat cannot empty the output first.
        if (prune) Prune(outDir);

        Directory.CreateDirectory(outDir);
        int filesWritten = 0, filesFailed = 0;

        foreach (var c in grouping.Singles)
            if (WriteFile(outDir, c.FullName, HxEmitter.EmitClass(c))) filesWritten++; else filesFailed++;

        foreach (var g in grouping.Groups)
            if (WriteFile(outDir, g.FullName, HxEmitter.EmitGenericGroup(g))) filesWritten++; else filesFailed++;

        foreach (var (concreteName, (group, typeArg)) in grouping.Aliases)
            if (WriteFile(outDir, concreteName, HxEmitter.EmitAlias(concreteName, group, typeArg))) filesWritten++; else filesFailed++;

        foreach (var e in enumCollector.Enums)
            if (WriteFile(outDir, e.FullName, HxEmitter.EmitEnum(e))) filesWritten++; else filesFailed++;

        Console.WriteLine($"[HLX.GamelibGenerator] Generation complete. {filesWritten} .hx files written to {outDir}" +
            (filesFailed > 0 ? $" ({filesFailed} failed - see warnings above)." : "."));
        return 0;
    }

    private const string GeneratedHeader = "// AUTO-GENERATED by HLX.GamelibGenerator";

    // Removes only files this tool wrote, identified by the header it puts on every one.
    // Anything a user added lacks that header and is never touched; empty folders left behind
    // go too. outDir itself is never removed.
    private static void Prune(string outDir)
    {
        if (!Directory.Exists(outDir)) return;

        int files = 0, kept = 0;
        foreach (string path in Directory.EnumerateFiles(outDir, "*.hx", SearchOption.AllDirectories))
        {
            bool ours;
            try
            {
                using var reader = new StreamReader(path);
                ours = reader.ReadLine()?.StartsWith(GeneratedHeader, StringComparison.Ordinal) == true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HLX.GamelibGenerator] WARNING: could not read '{path}': {ex.Message}");
                continue;
            }

            if (!ours) { kept++; continue; }

            try
            {
                File.Delete(path);
                files++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HLX.GamelibGenerator] WARNING: could not delete '{path}': {ex.Message}");
            }
        }

        int dirs = RemoveEmptyDirs(outDir);
        Console.WriteLine($"[HLX.GamelibGenerator] Pruned {files} generated .hx file(s) and {dirs} empty folder(s)." +
            (kept > 0 ? $" Left {kept} .hx file(s) alone - they carry no generated header." : ""));
    }

    // Deepest first: a child's path is always longer than its parent's, so ordering by
    // length guarantees a directory is only considered after its own children are gone.
    private static int RemoveEmptyDirs(string root)
    {
        int removed = 0;
        var dirs = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.Length)
            .ToList();
        foreach (string dir in dirs)
        {
            if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;
            try
            {
                Directory.Delete(dir);
                removed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HLX.GamelibGenerator] WARNING: could not remove folder '{dir}': {ex.Message}");
            }
        }
        return removed;
    }

    // One bad class's output path is a defensive log-and-skip, not a fatal error for the whole run.
    private static bool WriteFile(string outDir, string fullName, string content)
    {
        var package = Naming.PackageOf(fullName);
        var shortName = Naming.ShortName(fullName);
        var dir = package.Length == 0 ? outDir : Path.Combine(outDir, package.Replace('.', Path.DirectorySeparatorChar));
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, shortName + ".hx");
            File.WriteAllText(path, content);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HLX.GamelibGenerator] WARNING: failed to write '{fullName}': {ex.Message}");
            return false;
        }
    }
}
