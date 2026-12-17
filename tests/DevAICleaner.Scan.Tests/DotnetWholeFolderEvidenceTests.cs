using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json.Nodes;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    private const string ImplicitProfileMarker = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <ImplicitUsings>enable</ImplicitUsings>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private const string NullableProfileMarker = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <Nullable>enable</Nullable>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private const string DefaultProfileMarker = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        """;

    private const string CompilerProfileMarker = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <LangVersion>14.0</LangVersion>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        """;

    [Theory]
    [InlineData("<Nullable>enable</Nullable>", "<LangVersion>14.0</LangVersion>")]
    [InlineData("<Nullable>enable</Nullable>", """<Nullable Condition="'a' == 'a'">enable</Nullable>""")]
    [InlineData("<Nullable>enable</Nullable>", "<Nullable>$(NullableMode)</Nullable>")]
    [InlineData("<Nullable>enable</Nullable>", "<Nullable>enable</Nullable><Optimize>true</Optimize>")]
    [InlineData("<Nullable>enable</Nullable>", """<Nullable xmlns="urn:fixture">enable</Nullable>""")]
    [InlineData("<Nullable>enable</Nullable>", "<Nullable><![CDATA[enable]]></Nullable>")]
    [InlineData("<Nullable>enable</Nullable>", "<Nullable>disable</Nullable>")]
    [InlineData("<LangVersion>14.0</LangVersion>", "<LangVersion>latest</LangVersion>")]
    [InlineData("<ImplicitUsings>enable</ImplicitUsings>", "<ImplicitUsings>true</ImplicitUsings>")]
    [InlineData("<TargetFramework>net10.0</TargetFramework>", "<TargetFramework>net9.0</TargetFramework>")]
    [InlineData("<PropertyGroup>", """<PropertyGroup Condition="'a' == 'a'">""")]
    [InlineData("</Project>", """<Import Project="NotEvaluated.props"/></Project>""")]
    [InlineData("</Project>", """<ItemGroup><Compile Remove="Library.cs"/></ItemGroup></Project>""")]
    [InlineData("</Project>", "<PropertyGroup/><!----></Project>")]
    [InlineData("</Project>", "<?extra node?></Project>")]
    [InlineData("</PropertyGroup>", "<!-- extra node --></PropertyGroup>")]
    public async Task MR08CompilerProfile_RejectsNonliteralOrExtraMarkerContent(string original, string replacement)
    {
        var (project, _) = CreateProject();
        await RestoreCompilerProfileFixture(project);
        await BuildLibrary(project, "Debug");
        var bin = Path.Combine(Root, "bin");
        var before = Tree(bin);
        var changed = CompilerProfileMarker.Replace(original, replacement, StringComparison.Ordinal);
        Assert.NotEqual(CompilerProfileMarker, changed);
        // Never build or restore a refusal marker.
        Write(project, changed);

        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        Assert.Empty((await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.OfType<DotnetBuildFolderObservation>());
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(before, Tree(bin));
        Assert.Equal(changed, File.ReadAllText(project));
    }

    [Theory]
    [InlineData("<Nullable>enable</Nullable>", "<ImplicitUsings>enable</ImplicitUsings>")]
    [InlineData("</PropertyGroup>", "<Nullable>enable</Nullable></PropertyGroup>")]
    [InlineData("</PropertyGroup>", "<LangVersion>default</LangVersion></PropertyGroup>")]
    [InlineData("</PropertyGroup>", "<Optimize>true</Optimize></PropertyGroup>")]
    [InlineData("<Nullable>enable</Nullable>", """<Nullable Condition="'a' == 'a'">enable</Nullable>""")]
    [InlineData("<Nullable>enable</Nullable>", """<Nullable xmlns="urn:fixture">enable</Nullable>""")]
    [InlineData("<Nullable>enable</Nullable>", "<Nullable><![CDATA[enable]]></Nullable>")]
    [InlineData("<Nullable>enable</Nullable>", "<Nullable>$(NullableMode)</Nullable>")]
    [InlineData("<ImplicitUsings>enable</ImplicitUsings>", "<ImplicitUsings>true</ImplicitUsings>")]
    [InlineData("<TargetFramework>net10.0</TargetFramework>", "<TargetFramework>net9.0</TargetFramework>")]
    [InlineData("<PropertyGroup>", """<PropertyGroup Condition="'a' == 'a'">""")]
    [InlineData("</Project>", """<Import Project="NotEvaluated.props"/></Project>""")]
    [InlineData("</Project>", """<ItemGroup><Compile Remove="Library.cs"/></ItemGroup></Project>""")]
    [InlineData("</PropertyGroup>", "<!-- extra node --></PropertyGroup>")]
    [InlineData("</Project>", "<!----></Project>")]
    [InlineData("</Project>", "</Project><?extra node?>")]
    public async Task MR45DefaultProfile_RejectsNonliteralOrExtraMarkerContent(string original, string replacement)
    {
        var (project, _) = CreateProject();
        await RestoreCompilerProfileFixture(project, defaultLanguage: true);
        await CompileIndependent(project, "Debug");
        var bin = Path.Combine(Root, "bin");
        var before = Tree(bin);
        var changed = DefaultProfileMarker.Replace(original, replacement, StringComparison.Ordinal);
        Assert.NotEqual(DefaultProfileMarker, changed);
        // Only the controlled input before mutation is ever passed to the SDK.
        Write(project, changed);

        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        Assert.Empty((await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.OfType<DotnetBuildFolderObservation>());
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(before, Tree(bin));
        Assert.Equal(changed, File.ReadAllText(project));
    }

    [Theory]
    [InlineData(SkipReason.EntryLimit)]
    [InlineData(SkipReason.CandidateLimit)]
    public async Task MR45DefaultProfile_OptionalCohortPreservesEarlierDiagnosticsAndWholeBins(SkipReason limit)
    {
        var added = Path.Combine(Root, "alpha");
        var (addedProject, _) = CreateProject(added);
        await RestoreCompilerProfileFixture(addedProject, defaultLanguage: true);
        await CompileIndependent(addedProject, "Debug");
        await CompileIndependent(addedProject, "Release");
        var (compiler, compilerProject, _) = await PrepareIndependentProject("bravo", compiler: true);
        await CompileIndependent(compilerProject, "Debug");
        var (legacy, legacyProject, _) = await PrepareIndependentProject("charlie", compiler: false);
        await CompileIndependent(legacyProject, "Debug");
        string[] roots = [added, compiler, legacy];
        string[] earlierLeaves = [Path.Combine(compiler, "bin", "Debug", "net10.0"),
            Path.Combine(legacy, "bin", "Debug", "net10.0")];
        string[] earlierFindings = [Path.Combine(compiler, "bin"), Path.Combine(legacy, "bin"), Path.Combine(legacy, "bin", "Debug")];
        var scanner = Scanner();
        var unrestricted = await Prepare(scanner, roots);
        var full = await scanner.ScanManualProjectFoldersAsync(unrestricted);
        Assert.Equal(ScanStatus.Complete, full.Scan.Status);
        var baseline = full.ProjectFolders.OfType<DotnetBuildFolderObservation>()
            .Where(item => !item.FullPath.StartsWith(added + "\\", StringComparison.Ordinal)).ToArray();
        Assert.Equal(earlierLeaves, baseline.Select(item => item.FullPath).Order(StringComparer.Ordinal));

        // Legacy and MR10 consume eight entries each. The new cohort can start but cannot finish.
        var entries = full.Scan.EntriesVisited + 2 * 8 + 5;
        var candidates = full.Scan.Items.Length;
        var prepared = limit == SkipReason.EntryLimit
            ? await Limited(entries, ScanLimits.Default.MaxCandidates)
            : await Limited(ScanLimits.Default.MaxEntries, candidates + 3);
        var capped = await scanner.ScanManualProjectFoldersAsync(prepared);
        Assert.Equal(full.Scan.Status, capped.Scan.Status);
        Assert.Equal(full.Scan.Items.Select(FileResult), capped.Scan.Items.Select(FileResult));
        Assert.Equal(baseline, capped.ProjectFolders.OfType<DotnetBuildFolderObservation>());
        Assert.Contains(limit, capped.BuildOmissions.Keys);

        var fullFindings = await scanner.InspectDotnetCleanupFoldersAsync(unrestricted);
        var saved = fullFindings.Where(item => item.ProjectPath != added).ToArray();
        Assert.Equal(earlierFindings, saved.Select(item => item.FullPath).Order(StringComparer.Ordinal));
        Assert.Contains(fullFindings, item => item.FullPath == Path.Combine(added, "bin"));
        if (limit == SkipReason.CandidateLimit)
        {
            AssertEarlierFindings(await scanner.InspectDotnetCleanupFoldersAsync(
                await Limited(ScanLimits.Default.MaxEntries, candidates + 3)));
            return;
        }
        // Find an entry ceiling where the established cohorts are complete but the new bin is not.
        for (var cap = entries; cap < entries + 128; cap++)
        {
            var findings = await scanner.InspectDotnetCleanupFoldersAsync(await Limited(cap, ScanLimits.Default.MaxCandidates));
            if (findings.Length != saved.Length)
                continue;
            AssertEarlierFindings(findings);
            return;
        }
        Assert.Fail("No bounded entry ceiling preserved both established whole-bin cohorts.");

        async Task<ManualScanPlan> Limited(int maxEntries, int maxCandidates)
        {
            var limits = new ScanLimits(maxEntries, maxCandidates, ScanLimits.Default.MaxElapsed);
            var scope = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
            Assert.Equal(ScanStatus.Complete, scope.Status);
            return Assert.IsAssignableFrom<ManualScanPlan>(scope.Plan);
        }

        void AssertEarlierFindings(ImmutableArray<DotnetCleanupFolderEvidence> findings)
        {
            Assert.Equal(saved.Select(item => item.FullPath), findings.Select(item => item.FullPath));
            Assert.All(saved.Zip(findings), pair => Assert.True(pair.First.Matches(pair.Second)));
        }
    }

    private Task RestoreCompilerProfileFixture(string project, bool defaultLanguage = false)
    {
        Write(project, defaultLanguage ? DefaultProfileMarker : CompilerProfileMarker);
        Write(Path.Combine(Path.GetDirectoryName(project)!, "Library.cs"),
            "public static class Library { public static List<string>? Values => null; }");
        return RestoreOffline(project);
    }

    private Task RestoreNullableProfileFixture(string project)
    {
        Write(project, NullableProfileMarker);
        Write(Path.Combine(Path.GetDirectoryName(project)!, "Library.cs"),
            "public static class Library { public static System.Collections.Generic.List<string>? Values => null; }");
        return RestoreOffline(project);
    }

    private Task RestoreImplicitProfileFixture(string project)
    {
        Write(project, ImplicitProfileMarker);
        Write(Path.Combine(Path.GetDirectoryName(project)!, "Library.cs"),
            "public static class Library { public static List<string> Values => new(); }");
        return RestoreOffline(project);
    }

    [Fact]
    public async Task MR72ImplicitProfile_RejectsNearMissesWithoutEvaluatingThem()
    {
        var (project, _) = CreateProject();
        await RestoreImplicitProfileFixture(project);
        await CompileIndependent(project, "Debug");
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        Write(project, DefaultProfileMarker);
        Assert.Equal(Path.Combine(Root, "bin"), Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan)).FullPath);
        const string literal = "<ImplicitUsings>enable</ImplicitUsings>";
        (string Original, string Replacement)[] nearMisses =
        [
            ("Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web"),
            ("<Project ", """<Project xmlns="urn:fixture" """),
            ("<Project ", """<Project ToolsVersion="Current" """),
            ("<Project ", "<!DOCTYPE Project [<!ENTITY fixture 'enable'>]><Project "),
            ("<PropertyGroup>", """<PropertyGroup Condition="'a' == 'a'">"""),
            ("</Project>", "<PropertyGroup/></Project>"),
            ("</Project>", """<Import Project="NotEvaluated.props"/></Project>"""),
            ("</Project>", """<ItemGroup><Compile Remove="Library.cs"/></ItemGroup></Project>"""),
            ("</Project>", "</Project><?extra node?>"),
            ("</Project>", "<!-- extra project node --></Project>"),
            ("</PropertyGroup>", "<!-- extra group node --></PropertyGroup>"),
            ("</PropertyGroup>", "<TargetFramework>net10.0</TargetFramework></PropertyGroup>"),
            ("</PropertyGroup>", "<LangVersion>14.0</LangVersion></PropertyGroup>"),
            ("</PropertyGroup>", "<Nullable>disable</Nullable></PropertyGroup>"),
            ("</PropertyGroup>", "<BaseOutputPath>custom/</BaseOutputPath></PropertyGroup>"),
            ("</PropertyGroup>", "<AssemblyName>Custom</AssemblyName></PropertyGroup>"),
            ("<TargetFramework>net10.0</TargetFramework>", "<TargetFrameworks>net10.0</TargetFrameworks>"),
            ("<TargetFramework>net10.0</TargetFramework>", "<TargetFramework>net9.0</TargetFramework>"),
            (literal, literal + literal),
            (literal, """<ImplicitUsings Condition="'a' == 'a'">enable</ImplicitUsings>"""),
            (literal, """<ImplicitUsings xmlns="urn:fixture">enable</ImplicitUsings>"""),
            (literal, "<ImplicitUsings><![CDATA[enable]]></ImplicitUsings>"),
            (literal, "<ImplicitUsings>en<!-- split -->able</ImplicitUsings>"),
            (literal, "<ImplicitUsings> enable </ImplicitUsings>"),
            (literal, "<ImplicitUsings>$(FixtureMode)</ImplicitUsings>"),
            (literal, "<ImplicitUsings>true</ImplicitUsings>"),
            (literal, "<ImplicitUsings>disable</ImplicitUsings>")
        ];
        // Adding Nullable=enable instead would be the existing MR45 profile, not a near miss.
        foreach (var (original, replacement) in nearMisses)
        {
            var changed = ImplicitProfileMarker.Replace(original, replacement, StringComparison.Ordinal);
            Assert.NotEqual(ImplicitProfileMarker, changed);
            Write(project, changed); // None of these markers is ever passed to the SDK.
            var before = Tree(Root);
            var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true);
            Assert.Empty(report.ProjectFolders);
            Assert.Empty(report.BuiltObjImports);
            Assert.True((await scanner.InspectDotnetCleanupFoldersAsync(plan)).IsEmpty, changed);
            Assert.Equal(before, Tree(Root));
        }
    }

    [Fact]
    public async Task MR68NullableProfile_RejectsNearMissesWithoutEvaluatingThem()
    {
        var (project, _) = CreateProject();
        await RestoreNullableProfileFixture(project);
        await CompileIndependent(project, "Debug");
        var bin = Path.Combine(Root, "bin");
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);

        // Check the unchanged payload predicates independently of the new classification.
        Write(project, DefaultProfileMarker);
        Assert.Equal(bin, Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan)).FullPath);
        (string Original, string Replacement)[] nearMisses =
        [
            ("Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web"),
            ("<Project ", """<Project xmlns="urn:fixture" """),
            ("<Project ", "<!DOCTYPE Project [<!ENTITY fixture 'enable'>]><Project "),
            ("<PropertyGroup>", """<PropertyGroup Condition="'a' == 'a'">"""),
            ("</Project>", "<PropertyGroup/></Project>"),
            ("</Project>", """<Import Project="NotEvaluated.props"/></Project>"""),
            ("</Project>", """<ItemGroup><Compile Remove="Library.cs"/></ItemGroup></Project>"""),
            ("</Project>", "</Project><?extra node?>"),
            ("</Project>", "<!-- extra project node --></Project>"),
            ("</PropertyGroup>", "<!-- extra group node --></PropertyGroup>"),
            ("</PropertyGroup>", "<Nullable>enable</Nullable></PropertyGroup>"),
            ("</PropertyGroup>", "<TargetFramework>net10.0</TargetFramework></PropertyGroup>"),
            ("</PropertyGroup>", "<LangVersion>14.0</LangVersion></PropertyGroup>"),
            ("</PropertyGroup>", "<ImplicitUsings>disable</ImplicitUsings></PropertyGroup>"),
            ("</PropertyGroup>", "<BaseOutputPath>custom/</BaseOutputPath></PropertyGroup>"),
            ("</PropertyGroup>", "<AssemblyName>Custom</AssemblyName></PropertyGroup>"),
            ("<TargetFramework>net10.0</TargetFramework>", "<TargetFrameworks>net10.0</TargetFrameworks>"),
            ("<TargetFramework>net10.0</TargetFramework>", "<TargetFramework>net9.0</TargetFramework>"),
            ("<Nullable>enable</Nullable>", """<Nullable Condition="'a' == 'a'">enable</Nullable>"""),
            ("<Nullable>enable</Nullable>", """<Nullable xmlns="urn:fixture">enable</Nullable>"""),
            ("<Nullable>enable</Nullable>", "<Nullable><![CDATA[enable]]></Nullable>"),
            ("<Nullable>enable</Nullable>", "<Nullable>en<!-- split -->able</Nullable>"),
            ("<Nullable>enable</Nullable>", "<Nullable> enable </Nullable>"),
            ("<Nullable>enable</Nullable>", "<Nullable>$(NullableMode)</Nullable>"),
            ("<Nullable>enable</Nullable>", "<Nullable>disable</Nullable>")
        ];
        foreach (var (original, replacement) in nearMisses)
        {
            // Only the original, controlled project ever reaches the SDK.
            var changed = NullableProfileMarker.Replace(original, replacement, StringComparison.Ordinal);
            Assert.NotEqual(NullableProfileMarker, changed);
            Write(project, changed);
            var before = Tree(Root);
            var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true);
            Assert.Empty(report.ProjectFolders.OfType<DotnetBuildFolderObservation>());
            Assert.Empty(report.BuiltObjImports);
            Assert.True((await scanner.InspectDotnetCleanupFoldersAsync(plan)).IsEmpty, changed);
            Assert.Equal(before, Tree(Root));
        }
    }

    [Theory]
    [InlineData(SkipReason.EntryLimit)]
    [InlineData(SkipReason.CandidateLimit)]
    public Task MR68NullableProfile_CapPreservesEarlierObservationsAndOmissions(SkipReason limit) =>
        LastProfileCapPreservesEarlierObservationsAndOmissions(limit, implicitOnly: false);

    [Theory]
    [InlineData(SkipReason.EntryLimit)]
    [InlineData(SkipReason.CandidateLimit)]
    public Task MR72ImplicitProfile_CapPreservesEarlierObservationsAndOmissions(SkipReason limit) =>
        LastProfileCapPreservesEarlierObservationsAndOmissions(limit, implicitOnly: true);

    private async Task LastProfileCapPreservesEarlierObservationsAndOmissions(SkipReason limit, bool implicitOnly)
    {
        var (compiler, compilerObj) = await BuildMixedBudgetProject("explicit", defaultLanguage: false);
        var (earlierDefault, _) = await BuildMixedBudgetProject("default", defaultLanguage: true);
        var (minimal, minimalMarker, _) = await PrepareIndependentProject("minimal", compiler: false);
        await CompileIndependent(minimalMarker, "Debug");
        var (nullable, marker) = await BuildNullableMixedBudgetProject(compilerObj);
        var added = nullable;
        var exactMarker = NullableProfileMarker;
        string[] earlier = [compiler, earlierDefault];
        if (implicitOnly)
        {
            (added, marker) = await BuildImplicitMixedBudgetProject();
            exactMarker = ImplicitProfileMarker;
            earlier = [.. earlier, nullable];
        }
        var npm = Path.Combine(Root, "npm-project");
        SeedMixedBudgetNpm(npm);

        var scanner = Scanner();
        string[] roots = [added, minimal, .. earlier, npm];
        var extraDiscoverySearchEntries = 0;
        if (implicitOnly)
        {
            var refused = SeedBuildRefusal();
            roots = [.. roots, refused];
            if (limit == SkipReason.EntryLimit)
                extraDiscoverySearchEntries = EarlierNullableDiscoveryEntries(nullable, refused);
        }
        var priorBuildPaths = MixedBudgetBuildPaths(earlier)
            .Append(Path.Combine(minimal, "bin", "Debug", "net10.0")).Order(StringComparer.Ordinal);
        var priorFindingPaths = earlier.Prepend(minimal).Select(home => Path.Combine(home, "bin"))
            .Append(Path.Combine(minimal, "bin", "Debug")).Order(StringComparer.Ordinal);
        var exactNpm = new NpmFolderObservation(Path.Combine(npm, "node_modules"), npm);

        // Make only the last cohort ineligible on the same physical tree.
        Write(marker, exactMarker.Replace("</PropertyGroup>", "<LangVersion>14.0</LangVersion></PropertyGroup>"));
        var beforeReference = Tree(Root);
        var unrestricted = await Prepare(scanner, roots);
        var reference = await scanner.ScanManualProjectFoldersAsync(unrestricted, inspectNpm: true);
        Assert.Equal(ScanStatus.Complete, reference.Scan.Status);
        Assert.Equal(priorBuildPaths, BuildPaths(reference));
        Assert.DoesNotContain(reference.ProjectFolders, item => item.SearchRoot == added);
        AssertExactImports(reference, compilerObj, "Debug", "Release");
        var referenceNpm = Assert.IsType<NpmScopeObservation>(reference.Npm);
        Assert.Equal(exactNpm, Assert.Single(referenceNpm.Folders));
        if (implicitOnly)
        {
            Assert.True(reference.BuildOmissions.GetValueOrDefault(SkipReason.UnclassifiedArtifact) > 0);
            Assert.True(referenceNpm.Omissions.GetValueOrDefault(SkipReason.MissingProjectContext) > 0);
        }
        var referenceFindings = await scanner.InspectDotnetCleanupFoldersAsync(unrestricted);
        Assert.Equal(priorFindingPaths, referenceFindings.Select(item => item.FullPath).Order(StringComparer.Ordinal));

        var flatCount = reference.Scan.Items.Length;
        var buildCount = reference.ProjectFolders.OfType<DotnetBuildFolderObservation>().Count();
        // Leave one row of headroom, not enough to validate both configurations of the last bin.
        var reportCap = limit == SkipReason.CandidateLimit
            ? flatCount + buildCount + reference.BuiltObjImports.Length + reference.Npm!.Folders.Length + 1
            : await FirstEntryCap(async cap => SameReport(reference, await Report(cap)));
        var discoveryCap = limit == SkipReason.CandidateLimit ? flatCount + buildCount + 1
            : await FirstEntryCap(async cap => SameFindings(referenceFindings, await Discover(cap)), extraDiscoverySearchEntries);
        var boundedReference = await Report(reportCap);
        var boundedReferenceFindings = await Discover(discoveryCap);
        AssertSameCombinedReport(reference, boundedReference);
        Assert.True(SameFindings(referenceFindings, boundedReferenceFindings));
        Assert.Equal(beforeReference, Tree(Root));

        Write(marker, exactMarker);
        var beforeExact = Tree(Root);
        var combined = await scanner.ScanManualProjectFoldersAsync(unrestricted, inspectNpm: true);
        AssertPairedBuildDiagnostics(combined.ProjectFolders.Skip(reference.ProjectFolders.Length), added);
        AssertSameCombinedReport(reference, combined with
        {
            ProjectFolders = combined.ProjectFolders.Take(reference.ProjectFolders.Length).ToImmutableArray()
        });
        AssertSameCombinedReport(boundedReference, await Report(reportCap));
        Assert.True(SameFindings(boundedReferenceFindings, await Discover(discoveryCap)));
        var fullFindings = await scanner.InspectDotnetCleanupFoldersAsync(unrestricted);
        var newBin = Assert.Single(fullFindings, item => item.ProjectPath == added);
        Assert.Equal(Path.Combine(added, "bin"), newBin.FullPath);
        Assert.Equal(DotnetCleanupFolderKind.Bin, newBin.Kind);
        Assert.Equal(11, newBin.Entries.Length);
        Assert.True(SameFindings(referenceFindings, fullFindings.Where(item => item.ProjectPath != added)));
        if (implicitOnly && limit == SkipReason.CandidateLimit)
        {
            AssertSameCombinedReport(combined, await Report(reportCap + 1));
            Assert.True(SameFindings(fullFindings, await Discover(discoveryCap + 1)));
        }
        Assert.Equal(beforeExact, Tree(Root));

        Task<ManualProjectScanResult> Report(int cap) => MixedBudgetReport(scanner, roots,
            entries: limit == SkipReason.EntryLimit ? cap : null,
            candidates: limit == SkipReason.CandidateLimit ? cap : null, inspectNpm: true);

        async Task<ImmutableArray<DotnetCleanupFolderEvidence>> Discover(int cap)
        {
            var limits = limit == SkipReason.EntryLimit
                ? new ScanLimits(cap, ScanLimits.Default.MaxCandidates, ScanLimits.Default.MaxElapsed)
                : new ScanLimits(ScanLimits.Default.MaxEntries, cap, ScanLimits.Default.MaxElapsed);
            var scope = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
            Assert.Equal(ScanStatus.Complete, scope.Status);
            return await scanner.InspectDotnetCleanupFoldersAsync(Assert.IsAssignableFrom<ManualScanPlan>(scope.Plan));
        }

        async Task<int> FirstEntryCap(Func<int, Task<bool>> matches, int extraSearchEntries = 0)
        {
            for (var cap = reference.Scan.EntriesVisited; cap <= reference.Scan.EntriesVisited + 192 + extraSearchEntries; cap++)
                if (await matches(cap))
                    return cap;
            throw new InvalidOperationException("No bounded entry ceiling preserved the earlier evidence.");
        }

        static int EarlierNullableDiscoveryEntries(string project, string refused)
        {
            var outputs = BinEntries(project);
            // Each manifest pass walks bin, looks up the sibling obj, and enumerates its
            // immediate children. All project entries bound the lookup regardless of order.
            var restore = Directory.EnumerateFileSystemEntries(project).Count()
                + Directory.EnumerateFileSystemEntries(Path.Combine(project, "obj")).Count();
            // Both fixtures incur a leaf walk; only the qualifying bin gets two manifest passes.
            return outputs + BinEntries(refused) + 2 * (outputs + restore);

            static int BinEntries(string home) =>
                Directory.EnumerateFileSystemEntries(Path.Combine(home, "bin"), "*", SearchOption.AllDirectories).Count();
        }

        static bool SameFindings(ImmutableArray<DotnetCleanupFolderEvidence> expected,
            IEnumerable<DotnetCleanupFolderEvidence> findings)
        {
            var actual = findings.ToArray();
            return expected.Length == actual.Length && expected.Zip(actual).All(pair => pair.First.Matches(pair.Second));
        }

        static bool SameReport(ManualProjectScanResult expected, ManualProjectScanResult actual) =>
            expected.ProjectFolders.SequenceEqual(actual.ProjectFolders) &&
            expected.BuiltObjImports.SequenceEqual(actual.BuiltObjImports) &&
            actual.Npm is { } npm && expected.Npm is { } expectedNpm && expectedNpm.Folders.SequenceEqual(npm.Folders) &&
            expectedNpm.Omissions.OrderBy(entry => entry.Key).SequenceEqual(npm.Omissions.OrderBy(entry => entry.Key)) &&
            expected.BuildOmissions.OrderBy(entry => entry.Key).SequenceEqual(actual.BuildOmissions.OrderBy(entry => entry.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MR68NullableProfile_InterruptedDeferredRecheckDoesNotPublishNewRows(bool cancel) =>
        LastProfileInterruptedDeferredRecheckDoesNotPublishNewRows(cancel, implicitOnly: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MR72ImplicitProfile_InterruptedDeferredRecheckDoesNotPublishNewRows(bool cancel) =>
        LastProfileInterruptedDeferredRecheckDoesNotPublishNewRows(cancel, implicitOnly: true);

    private async Task LastProfileInterruptedDeferredRecheckDoesNotPublishNewRows(bool cancel, bool implicitOnly)
    {
        var (compiler, compilerObj) = await BuildMixedBudgetProject("explicit", defaultLanguage: false);
        var (earlierDefault, _) = await BuildMixedBudgetProject("default", defaultLanguage: true);
        var (nullable, _) = await BuildNullableMixedBudgetProject(compilerObj);
        var added = implicitOnly ? (await BuildImplicitMixedBudgetProject()).Home : nullable;
        string[] earlier = implicitOnly ? [compiler, earlierDefault, nullable] : [compiler, earlierDefault];
        var earlierPaths = MixedBudgetBuildPaths(earlier);
        var npm = Path.Combine(Root, "npm-project");
        SeedMixedBudgetNpm(npm);
        string[] roots = [nullable, earlierDefault, compiler, npm];
        if (implicitOnly)
        {
            var (minimal, marker, _) = await PrepareIndependentProject("minimal", compiler: false);
            await CompileIndependent(marker, "Debug");
            roots = [added, .. roots, minimal, SeedBuildRefusal()];
            earlierPaths = earlierPaths.Append(Path.Combine(minimal, "bin", "Debug", "net10.0")).Order(StringComparer.Ordinal);
        }

        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(implicitOnly ? 15 : 5);
        var finalPass = implicitOnly ? "CompleteImplicitBuildInspection" : "CompleteNullableBuildInspection";
        // Same TimeProvider boundary as the existing MR45 probe: pause in the real
        // recheck, after staging rows, and let the public read settle before releasing it.
        var clock = new ImportBoundaryClock(frames =>
        {
            if (frames.Contains(finalPass) && frames.Contains("RecheckProjectFolder") &&
                entered.TrySetResult())
                Assert.True(release.Wait(watchdog));
        });
        var scanner = Scanner(clock);
        var before = Tree(Root);
        var full = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, roots), inspectNpm: true);
        Assert.Equal(ScanStatus.Complete, full.Scan.Status);
        AssertExactImports(full, compilerObj, "Debug", "Release");
        var fullNpm = Assert.IsType<NpmScopeObservation>(full.Npm);
        Assert.Equal(new NpmFolderObservation(Path.Combine(npm, "node_modules"), npm), Assert.Single(fullNpm.Folders));
        if (implicitOnly)
        {
            Assert.True(full.BuildOmissions.GetValueOrDefault(SkipReason.UnclassifiedArtifact) > 0);
            Assert.True(fullNpm.Omissions.GetValueOrDefault(SkipReason.MissingProjectContext) > 0);
        }
        var expectedEarlierPaths = earlierPaths.ToArray();
        var earlierRows = expectedEarlierPaths.Length;
        AssertPairedBuildDiagnostics(full.ProjectFolders.Skip(earlierRows), added);
        var completed = full.ProjectFolders.Take(earlierRows).ToImmutableArray();
        Assert.Equal(expectedEarlierPaths, completed.Select(item => item.FullPath).Order(StringComparer.Ordinal));

        var limits = new ScanLimits(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates,
            TimeSpan.FromSeconds(implicitOnly ? 5 : 2));
        var scope = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
        Assert.Equal(ScanStatus.Complete, scope.Status);
        clock.Enabled = true;
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(scope.Plan);
        var pending = scanner.ScanManualProjectFoldersAsync(plan, cancellation.Token, inspectNpm: true);
        try
        {
            var first = await Task.WhenAny(entered.Task, pending).WaitAsync(watchdog);
            Assert.True(first == entered.Task, first == pending ? $"Scan finished first: {(await pending).Scan.Status}" : null);
            if (cancel)
                cancellation.Cancel();
            var report = await pending.WaitAsync(watchdog);
            if (cancel)
            {
                Assert.Equal(ScanStatus.Cancelled, report.Scan.Status);
                Assert.Equal(1, report.Scan.Omissions.GetValueOrDefault(SkipReason.Cancelled));
                Assert.Empty(report.Scan.Items);
                Assert.Empty(report.ProjectFolders);
                Assert.Empty(report.BuildOmissions);
                Assert.Empty(report.BuiltObjImports);
                Assert.Null(report.Npm);
            }
            else
            {
                AssertSameCombinedReport(full with
                {
                    ProjectFolders = completed,
                    BuildOmissions = full.BuildOmissions.SetItem(SkipReason.ElapsedLimit,
                        full.BuildOmissions.GetValueOrDefault(SkipReason.ElapsedLimit) + 1)
                }, report);
            }
            if (implicitOnly)
            {
                var held = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
                Assert.False(held.IsCompleted);
                var busy = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true).WaitAsync(watchdog);
                Assert.Equal(ScanStatus.Refused, busy.Scan.Status);
                Assert.Equal(1, busy.Scan.Omissions.GetValueOrDefault(SkipReason.ScanBusy));
                Assert.Empty(busy.Scan.Items);
                Assert.Empty(busy.ProjectFolders);
                Assert.Empty(busy.BuildOmissions);
                Assert.Empty(busy.BuiltObjImports);
                Assert.Null(busy.Npm);
            }
        }
        finally
        {
            release.Set();
            await pending.WaitAsync(watchdog);
            if (scanner.ActiveRead is { } worker)
                await worker.WaitAsync(watchdog);
        }
        Assert.Equal(before, Tree(Root));
    }

    private async Task<(string Home, string Marker)> BuildNullableMixedBudgetProject(string compilerObj)
    {
        var home = Path.Combine(Root, "alpha-nullable");
        var (marker, obj) = CreateProject(home);
        CreateAdmissionRepository(home);
        await RestoreNullableProfileFixture(marker);
        foreach (var configuration in MixedBudgetConfigurations)
            await CompileIndependent(marker, configuration);
        foreach (var configuration in MixedBudgetConfigurations)
        {
            // Even the exact MR35 import bytes cannot make the nullable marker an obj profile.
            var import = GlobalUsingsPath(obj, configuration);
            Assert.False(File.Exists(import));
            File.Copy(GlobalUsingsPath(compilerObj, configuration), import);
            Assert.Equal(GlobalUsingsSha256, HashFile(import));
        }
        return (home, marker);
    }

    private async Task<(string Home, string Marker)> BuildImplicitMixedBudgetProject()
    {
        var home = Path.Combine(Root, "alpha-implicit");
        var (marker, obj) = CreateProject(home);
        CreateAdmissionRepository(home);
        await RestoreImplicitProfileFixture(marker);
        foreach (var configuration in MixedBudgetConfigurations)
        {
            await CompileIndependent(marker, configuration);
            // Genuine generated imports still must not create MR35 obj evidence for this marker.
            Assert.Equal(GlobalUsingsSha256, HashFile(GlobalUsingsPath(obj, configuration)));
        }
        return (home, marker);
    }

    private string SeedBuildRefusal(string name = "nullable-unclassified", string markerText = NullableProfileMarker)
    {
        var home = Path.Combine(Root, name);
        var (marker, _) = CreateProject(home);
        CreateAdmissionRepository(home);
        Write(marker, markerText);
        Write(Path.Combine(home, "bin", "Debug", "net10.0", "owned.txt"), "Unclassified sibling fixture.");
        return home;
    }

    private static void AssertPairedBuildDiagnostics(IEnumerable<ProjectFolderObservation> rows, string project)
    {
        // MR45's combined report exposes the configuration/TFM diagnostics, not action rows.
        // This sequence requires exactly one row per configuration and rejects any extra row (including obj).
        var actual = rows.OrderBy(item => item.FullPath, StringComparer.Ordinal);
        var expected = MixedBudgetBuildPaths(project).Select(path => new DotnetBuildFolderObservation(path, project));
        Assert.Equal<ProjectFolderObservation>(expected, actual);
    }

    private static void AssertSameCombinedReport(ManualProjectScanResult expected, ManualProjectScanResult actual)
    {
        AssertSameFlatScan(expected.Scan, actual.Scan);
        Assert.Equal(expected.ProjectFolders.AsEnumerable(), actual.ProjectFolders.AsEnumerable());
        Assert.Equal(expected.BuiltObjImports.AsEnumerable(), actual.BuiltObjImports.AsEnumerable());
        var npm = Assert.IsType<NpmScopeObservation>(actual.Npm);
        var expectedNpm = Assert.IsType<NpmScopeObservation>(expected.Npm);
        Assert.Equal(Assert.Single(expectedNpm.Folders), Assert.Single(npm.Folders));
        Assert.Equal(expectedNpm.Omissions.OrderBy(entry => entry.Key), npm.Omissions.OrderBy(entry => entry.Key));
        Assert.Equal(expected.BuildOmissions.OrderBy(entry => entry.Key), actual.BuildOmissions.OrderBy(entry => entry.Key));
    }

    [Theory]
    [InlineData("wait-elapsed", 3)]
    [InlineData("wait-cancelled", 3)]
    [InlineData("cooperative-elapsed", 6)]
    [InlineData("cooperative-before-boundary", 2)]
    public Task MR68Fix_DiscoveryRetainsCompletedEarlierManifestOnlyOnNullableDeadline(string stop, int readNumber) =>
        LastProfileDiscoveryRetainsCompletedEarlierManifestOnlyOnDeadline(stop, readNumber, implicitOnly: false);

    [Theory]
    [InlineData("wait-elapsed", 5)]
    [InlineData("wait-cancelled", 5)]
    [InlineData("cooperative-elapsed", 8)]
    [InlineData("cooperative-before-boundary", 2)]
    [InlineData("cooperative-during-nullable", 4)]
    public Task MR72ImplicitProfile_DiscoveryRetainsCompletedEarlierManifestOnlyOnDeadline(string stop, int readNumber) =>
        LastProfileDiscoveryRetainsCompletedEarlierManifestOnlyOnDeadline(stop, readNumber, implicitOnly: true);

    private async Task LastProfileDiscoveryRetainsCompletedEarlierManifestOnlyOnDeadline(string stop, int readNumber,
        bool implicitOnly)
    {
        var (prior, _) = await BuildOwnedProfile("bravo-default", DefaultProfileMarker, "Debug");
        var (nullable, _) = await BuildOwnedProfile("alpha-nullable", NullableProfileMarker, "Release");
        var added = implicitOnly
            ? (await BuildOwnedProfile("alpha-implicit", ImplicitProfileMarker, "Release")).Home : nullable;
        string[] roots = implicitOnly ? [added, nullable, prior] : [added, prior];
        if (stop == "cooperative-elapsed")
            roots = [.. roots, (await BuildOwnedProfile(implicitOnly ? "charlie-implicit" : "charlie-nullable",
                implicitOnly ? ImplicitProfileMarker : NullableProfileMarker, "Debug")).Home];

        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(15);
        var cooperative = stop.StartsWith("cooperative-", StringComparison.Ordinal);
        var budget = TimeSpan.FromSeconds(cooperative ? 30 : 5);
        // Two reads per completed earlier bin. In a two-bin final cohort, the fourth
        // read is the second reread, after the first new bin has already been staged.
        var clock = new DeferredBuildBoundaryClock(readNumber,
            frames => frames.Contains("InspectWholeBins") && frames.Contains("ReadWholeDotnetFolder"),
            () =>
            {
                entered.SetResult();
                if (cooperative)
                    return budget.Ticks;
                Assert.True(release.Wait(watchdog));
                return 0;
            });
        var scanner = Scanner(clock);
        var before = Tree(Root);
        var full = await scanner.InspectDotnetCleanupFoldersAsync(await Prepare(scanner, roots));
        Assert.Equal(roots.Select(root => Path.Combine(root, "bin")).Order(StringComparer.Ordinal),
            full.Select(finding => finding.FullPath).Order(StringComparer.Ordinal));
        Assert.All(full, finding => Assert.Equal(DotnetCleanupFolderKind.Bin, finding.Kind));
        var priorManifest = Assert.Single(full, finding => finding.ProjectPath == prior);
        Assert.Equal(Path.Combine(prior, "bin"), priorManifest.FullPath);
        DotnetCleanupFolderEvidence[] completed;
        if (implicitOnly && stop != "cooperative-during-nullable")
        {
            var nullableManifest = Assert.Single(full, finding => finding.ProjectPath == nullable);
            Assert.Equal(Path.Combine(nullable, "bin"), nullableManifest.FullPath);
            completed = [priorManifest, nullableManifest];
        }
        else
            completed = [priorManifest];

        var limits = new ScanLimits(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, budget);
        var scope = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
        Assert.Equal(ScanStatus.Complete, scope.Status);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(scope.Plan);
        clock.Armed = true;
        var pending = scanner.InspectDotnetCleanupFoldersAsync(plan, cancellation.Token);
        try
        {
            if (!cooperative)
            {
                var first = await Task.WhenAny(entered.Task, pending).WaitAsync(watchdog);
                Assert.True(first == entered.Task, first == pending
                    ? $"Discovery finished with {(await pending).Length} finding(s) before the held manifest read." : null);
                if (stop == "wait-cancelled")
                    cancellation.Cancel();
            }

            var bounded = await pending.WaitAsync(watchdog);
            Assert.True(entered.Task.IsCompletedSuccessfully);
            Assert.Equal(readNumber, clock.CheckpointsReached);
            if (!cooperative)
            {
                var held = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
                Assert.False(held.IsCompleted);
                Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan).WaitAsync(watchdog));
            }

            if (stop is "wait-elapsed" or "cooperative-elapsed" or "cooperative-during-nullable")
            {
                Assert.Equal(completed.Select(finding => finding.FullPath), bounded.Select(finding => finding.FullPath));
                Assert.All(completed.Zip(bounded), pair => Assert.True(pair.First.Matches(pair.Second)));
            }
            else
                Assert.Empty(bounded);
        }
        finally
        {
            release.Set();
            await pending.WaitAsync(watchdog);
            if (scanner.ActiveRead is { } worker)
                await worker.WaitAsync(watchdog);
            Assert.Equal(before, Tree(Root));
        }
    }

    private async Task<(string Home, string Marker)> BuildOwnedProfile(string name, string marker, string configuration)
    {
        var home = Path.Combine(Root, name);
        var (project, _) = CreateProject(home);
        CreateAdmissionRepository(home);
        Write(project, marker);
        Write(Path.Combine(home, "Status.cs"),
            "public sealed class Status { public string? Name { get; set; } public int Count => 3; }");
        await RestoreOffline(project);
        await CompileIndependent(project, configuration);
        return (home, project);
    }

    private sealed class DeferredBuildBoundaryClock(int checkpointNumber, Func<string[], bool> isCheckpoint, Func<long> interrupt)
        : TimeProvider
    {
        private bool insideCheckpoint;
        private long stamp;
        internal bool Armed { get; set; }
        internal int CheckpointsReached { get; private set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            if (!Armed)
                return 0;
            var inside = isCheckpoint([.. new StackTrace().GetFrames().Select(frame => frame.GetMethod()?.Name ?? "")]);
            if (inside && !insideCheckpoint && ++CheckpointsReached == checkpointNumber)
                stamp = interrupt();
            insideCheckpoint = inside;
            return stamp;
        }
    }

    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    [InlineData("obj")]
    public async Task DotnetWholeFolderEvidenceTests_RegenerateExactOwnedTree(string name)
    {
        var (project, obj) = CreateProject();
        var source = Path.Combine(Root, "Library.cs");
        var marker = Path.Combine(Root, "keep.txt");
        var sibling = Path.Combine(Root, "bin", name == "Debug" ? "Release" : "Debug");
        var target = name == "obj" ? obj : Path.Combine(Root, "bin", name);
        var anotherProjectMarker = Path.Combine(Root, "neighbor", "Neighbor.csproj");
        Write(source, "public static class Library { public static int Value => 42; }");
        Write(marker, "Owned source-adjacent data.");
        Write(anotherProjectMarker, "Owned unrelated marker.");
        await RestoreOffline(project);
        var version = await RunFixtureDotnet(["--version"]);
        Assert.Equal(0, version.ExitCode);
        Assert.Equal("11.0.100", version.Output.Trim());

        if (name == "obj")
            Write(Path.Combine(sibling, "keep.txt"), "Owned bin sibling.");
        else
        {
            await BuildLibrary(project, Path.GetFileName(sibling));
            await BuildLibrary(project, name);
        }

        var expected = name == "obj"
            ? new[] { "Example.csproj.nuget.dgspec.json", "Example.csproj.nuget.g.props", "Example.csproj.nuget.g.targets",
                "project.assets.json", "project.nuget.cache" }
            : new[] { "net10.0\\", "net10.0\\Example.deps.json", "net10.0\\Example.dll", "net10.0\\Example.pdb" };
        var before = Tree(target);
        Assert.Equal(expected, before.Select(item => item.Path));
        var preserved = new[] { project, source, marker, anotherProjectMarker, Path.Combine(Root, "global.json"),
            Path.Combine(Root, "NuGet.Config") }.ToDictionary(path => path, HashFile);
        var siblingBefore = Tree(sibling);

        // Exact synthetic root, with membership and payload types checked above; the only recursive removal is in this test.
        Directory.Delete(target, recursive: true);
        Assert.False(Path.Exists(target));
        Assert.Equal(siblingBefore, Tree(sibling));
        Assert.All(preserved, item => Assert.Equal(item.Value, HashFile(item.Key)));
        if (name == "obj")
            await RestoreOffline(project);
        else
            await BuildLibrary(project, name);

        Assert.Equal(before, Tree(target));
        Assert.Equal(siblingBefore, Tree(sibling));
        Assert.All(preserved, item => Assert.Equal(item.Value, HashFile(item.Key)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "fixture-packages")));

        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var evidence = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == target);
        Assert.Equal(name == "obj" ? DotnetCleanupFolderKind.RestoreObj : Enum.Parse<DotnetCleanupFolderKind>(name), evidence.Kind);
        Assert.Equal(Root, evidence.ProjectPath);
        Assert.Equal(Root, evidence.SearchRoot);
        Assert.Equal(HashFile(project), evidence.MarkerDigest);
        Assert.Equal(before.Prepend(("", null)), evidence.Entries.Select(item =>
            (item.Directory && item.RelativePath != "" ? item.RelativePath + "\\" : item.RelativePath, item.Sha256)));
        Assert.All(evidence.Entries, item => Assert.NotEqual(Guid.Empty, item.Identity.FileId));
        Assert.Equal(before, Tree(target));
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_MixedConfigRefusedButLegacyLeafAndSiblingSurvive()
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        await BuildLibrary(project, "Release");
        var debug = Path.Combine(Root, "bin", "Debug");
        var release = Path.Combine(Root, "bin", "Release");
        var extra = Path.Combine(debug, "unknown-target", "keep.txt");
        Write(extra, "Owned data within the otherwise supported configuration root.");

        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var ordinary = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Equal(new[] { Path.Combine(debug, "net10.0"), Path.Combine(release, "net10.0") },
            ordinary.ProjectFolders.OfType<DotnetBuildFolderObservation>().Select(x => x.FullPath).Order(StringComparer.Ordinal));
        Assert.True(Directory.Exists(Path.Combine(obj, "Debug")));
        var evidence = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        Assert.Equal(release, Assert.Single(evidence).FullPath);
        Assert.Equal("Owned data within the otherwise supported configuration root.", File.ReadAllText(extra));
        Assert.Equal(ordinary.ProjectFolders, (await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.AsEnumerable());

        // The build leaf itself still looks valid; without its matching package-free restore set
        // it cannot demonstrate that no compile-time-only package influenced this layout.
        Directory.Move(obj, Path.Combine(Root, "saved-obj"));
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(ordinary.ProjectFolders, (await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.AsEnumerable());
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_RefusesAliasedLockedAndProtectedTrees()
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var assets = Path.Combine(obj, "project.assets.json");
        var saved = Path.Combine(Root, "saved-assets.json");
        var digest = HashFile(assets);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan, new CancellationToken(canceled: true)));
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(await Prepare(scanner, obj)));

        var protectedScanner = Scanner(assets);
        Assert.Empty(await protectedScanner.InspectDotnetCleanupFoldersAsync(await Prepare(protectedScanner, Root)));

        using (File.Open(assets, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));

        File.Move(assets, saved);
        File.CreateSymbolicLink(assets, saved);
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(digest, HashFile(saved));
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_RestoreRejectsPartialWrongSdkAndStreams()
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        Assert.Equal(obj, Assert.Single(await Inspect()).FullPath);
        var stream = obj + ":fixture";
        File.WriteAllText(stream, "Owned stream.");
        Assert.Empty(await Inspect());
        Assert.Equal("Owned stream.", File.ReadAllText(stream));
        File.Delete(stream);

        var cache = Path.Combine(obj, "project.nuget.cache");
        var bytes = File.ReadAllBytes(cache);
        File.Delete(cache);
        Assert.Empty(await Inspect());
        Assert.Equal(4, (await scanner.ScanManualAsync(plan)).Items.Length);
        File.WriteAllBytes(cache, bytes);

        var assets = Path.Combine(obj, "project.assets.json");
        var graph = JsonNode.Parse(File.ReadAllText(assets))!;
        graph["project"]!["restore"]!["SdkAnalysisLevel"] = "10.0.100";
        File.WriteAllText(assets, graph.ToJsonString());
        Assert.Empty(await Inspect());
        Assert.Equal(5, (await scanner.ScanManualAsync(plan)).Items.Length);

        Task<ImmutableArray<DotnetCleanupFolderEvidence>> Inspect() =>
            scanner.InspectDotnetCleanupFoldersAsync(plan);
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_AncestorResponseRedirectsTheBuild()
    {
        var home = Path.Combine(Root, "selected");
        var (project, _) = CreateProject(home);
        Write(Path.Combine(home, "Code.cs"), "public sealed class Code { public int Value => 91; }");
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var target = Path.Combine(home, "bin", "Debug");
        var scanner = Scanner();
        var plan = await Prepare(scanner, home);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == target);

        Write(Path.Combine(Root, "Directory.Build.rsp"), "-p:BaseOutputPath=diverted/");
        var result = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        var original = Tree(target);
        var saved = Path.Combine(Root, "saved-debug");
        Directory.Move(target, saved);
        await BuildLibrary(project, "Debug");

        Assert.False(Directory.Exists(target));
        Assert.True(File.Exists(Path.Combine(home, "diverted", "Debug", "net10.0", "Example.dll")));
        Assert.Equal(original, Tree(saved));
        Assert.Empty(result);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("replace")]
    [InlineData("edit")]
    public async Task DotnetWholeFolderEvidenceTests_ChangedEarlierTreeRetiresButSiblingSurvives(string change)
    {
        var (alpha, alphaObj) = CreateProject(Path.Combine(Root, "alpha"));
        var (bravo, bravoObj) = CreateProject(Path.Combine(Root, "bravo"));
        await RestoreOffline(alpha);
        await RestoreOffline(bravo);
        var savedSibling = Tree(bravoObj);
        var clock = new WholeFolderClock(() =>
        {
            if (change == "add")
                Write(Path.Combine(alphaObj, "owned.txt"), "Owned data from another process.");
            else if (change == "replace")
            {
                var previous = alphaObj + "-original";
                Directory.Move(alphaObj, previous);
                Directory.CreateDirectory(alphaObj);
                foreach (var file in Directory.EnumerateFiles(previous))
                    File.Copy(file, Path.Combine(alphaObj, Path.GetFileName(file)));
            }
            else
            {
                var cache = Path.Combine(alphaObj, "project.nuget.cache");
                var written = File.GetLastWriteTimeUtc(cache);
                var bytes = File.ReadAllBytes(cache);
                bytes[^2] = bytes[^2] == (byte)' ' ? (byte)'\t' : (byte)' ';
                File.WriteAllBytes(cache, bytes);
                File.SetLastWriteTimeUtc(cache, written);
            }
        });
        var scanner = Scanner(clock);
        var plan = await Prepare(scanner, Path.GetDirectoryName(alpha)!, Path.GetDirectoryName(bravo)!);
        Assert.Equal(new[] { alphaObj, bravoObj }, (await scanner.InspectDotnetCleanupFoldersAsync(plan)).Select(x => x.FullPath));
        clock.Armed = true;

        var result = await scanner.InspectDotnetCleanupFoldersAsync(plan);

        Assert.True(clock.Fired);
        Assert.Equal(bravoObj, Assert.Single(result).FullPath);
        Assert.Equal(savedSibling, Tree(bravoObj));
    }

    private sealed class WholeFolderClock(Action mutate, string reading = "ReadWholeDotnetFolder") : TimeProvider
    {
        private bool visitedTree;
        internal bool Armed { get; set; }
        internal bool Fired { get; private set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp()
        {
            if (Armed && !Fired)
            {
                var frames = new StackTrace().GetFrames().Select(frame => frame.GetMethod()?.Name).ToArray();
                if (frames.Contains("InspectWholeDotnetFolders"))
                {
                    if (frames.Contains(reading))
                        visitedTree = true;
                    else if (visitedTree)
                    {
                        Fired = true;
                        mutate();
                    }
                }
            }
            return 0;
        }
    }

    [Theory]
    [InlineData("bin", "Debug")]
    [InlineData("bin", "Release")]
    [InlineData("bin", "Debug", "Release")]
    [InlineData("obj", "Debug", "Release")]
    public async Task DotnetWholeFolderEvidenceTests_RebuildsWholeOwnedRoot(string name, params string[] configurations)
    {
        var home = Path.Combine(Root, "project");
        var (project, obj) = CreateProject(home);
        var bin = Path.Combine(home, "bin");
        var target = name == "obj" ? obj : bin;
        var sibling = name == "obj" ? bin : obj;
        var sentinel = Path.Combine(Root, "keep.txt");
        Write(sentinel, "Owned data outside both output roots.");
        await RestoreOffline(project);
        foreach (var configuration in configurations)
            await BuildLibrary(project, configuration);

        var expected = Tree(target);
        var siblingBefore = Tree(sibling);
        var preserved = new[] { project, Path.Combine(home, "Library.cs"), sentinel,
            Path.Combine(Root, "global.json"), Path.Combine(Root, "NuGet.Config") }.ToDictionary(path => path, HashFile);
        Assert.All(configurations, configuration => Assert.Contains(expected, row => row.Path.StartsWith(configuration + "\\", StringComparison.Ordinal)));
        if (name == "obj")
        {
            Assert.Contains(expected, row => row.Path == "project.assets.json");
            Assert.Contains(expected, row => row.Path == @"Debug\net10.0\ref\Example.dll");
        }

        var previous = Path.Combine(Root, "saved-" + name);
        Directory.Move(target, previous);
        Assert.False(Directory.Exists(target));
        Assert.Equal(expected, Tree(previous));
        Assert.Equal(siblingBefore, Tree(sibling));
        if (name == "obj")
            await RestoreOffline(project);
        foreach (var configuration in configurations)
            await BuildLibrary(project, configuration);

        Assert.Equal(expected, Tree(target));
        Assert.Equal(expected, Tree(previous));
        Assert.Equal(siblingBefore, Tree(sibling));
        Assert.All(preserved, item => Assert.Equal(item.Value, HashFile(item.Key)));

        foreach (var configuration in configurations)
            File.SetLastWriteTimeUtc(Path.Combine(bin, configuration, "net10.0", "Example.dll"),
                configuration == "Debug" ? Now.UtcDateTime.AddYears(-1) : Now.UtcDateTime.AddDays(1));

        var scanner = Scanner();
        var plan = await Prepare(scanner, home);
        var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        Assert.All(configurations, configuration => Assert.Single(findings, item => item.FullPath == Path.Combine(bin, configuration)));
        if (name == "obj")
        {
            // Rebuilding this owned fixture is not a content validator for a discovered built obj.
            Assert.DoesNotContain(findings, item => item.FullPath == obj);
        }
        else
        {
            var wholeBin = Assert.Single(findings, item => item.FullPath == bin);
            Assert.Equal(DotnetCleanupFolderKind.Bin, wholeBin.Kind);
            Assert.Equal(home, wholeBin.ProjectPath);
            Assert.Equal(home, wholeBin.SearchRoot);
            Assert.Equal(HashFile(project), wholeBin.MarkerDigest);
            Assert.Equal(expected.Prepend(("", null)), wholeBin.Entries.Select(item =>
                (item.Directory && item.RelativePath != "" ? item.RelativePath + "\\" : item.RelativePath, item.Sha256)));
            Assert.All(wholeBin.Entries, item => Assert.NotEqual(Guid.Empty, item.Identity.FileId));
        }
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_WholeBinWithholdsAnyUnclassifiedOrProtectedChild()
    {
        var (project, _) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var bin = Path.Combine(Root, "bin");
        var debug = Path.Combine(bin, "Debug");
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var legacy = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Single(legacy.ProjectFolders.OfType<DotnetBuildFolderObservation>());
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);

        var extra = Path.Combine(bin, "keep.txt");
        Write(extra, "Owned file next to Debug.");
        await AssertOnlyDebug();
        Assert.Equal("Owned file next to Debug.", File.ReadAllText(extra));
        File.Delete(extra);

        var unknown = Directory.CreateDirectory(Path.Combine(bin, "Custom")).FullName;
        await AssertOnlyDebug();
        Assert.Empty(Directory.GetFileSystemEntries(unknown));
        Directory.Delete(unknown);

        var stream = bin + ":fixture";
        File.WriteAllText(stream, "Owned stream on bin.");
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal("Owned stream on bin.", File.ReadAllText(stream));
        File.Delete(stream);

        var emptyRelease = Directory.CreateDirectory(Path.Combine(bin, "Release")).FullName;
        await AssertOnlyDebug();
        Directory.Delete(emptyRelease);

        var outside = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
        var sentinel = Path.Combine(outside, "keep.txt");
        Write(sentinel, "Owned data outside bin.");
        var alias = Path.Combine(bin, "Release");
        Directory.CreateSymbolicLink(alias, outside);
        await AssertOnlyDebug();
        Assert.Equal("Owned data outside bin.", File.ReadAllText(sentinel));
        Directory.Delete(alias);

        await BuildLibrary(project, "Release");
        var releaseDll = Path.Combine(bin, "Release", "net10.0", "Example.dll");
        var protectedScanner = Scanner(releaseDll);
        var protectedPlan = await Prepare(protectedScanner, Root);
        Assert.Equal(debug, Assert.Single(await protectedScanner.InspectDotnetCleanupFoldersAsync(protectedPlan)).FullPath);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);

        async Task AssertOnlyDebug()
        {
            Assert.Equal(debug, Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan)).FullPath);
            Assert.Equal(legacy.ProjectFolders, (await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.AsEnumerable());
        }
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_WholeBinBudgetPreservesLegacyConfiguration()
    {
        var (project, _) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var report = await scanner.ScanManualProjectFoldersAsync(plan);
        var legacy = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan),
            item => item.Kind == DotnetCleanupFolderKind.Debug);

        // Find the first entry ceiling that allows the legacy-only configuration result.
        // A second candidate slot is enough to try whole bin, but must not take away the first.
        for (var entries = report.Scan.EntriesVisited; entries < report.Scan.EntriesVisited + 64; entries++)
        {
            if ((await InspectWithLimits(entries, extraCandidates: 1)).IsEmpty)
                continue;

            var extended = await InspectWithLimits(entries, extraCandidates: 2);
            Assert.True(legacy.Matches(Assert.Single(extended)));
            return;
        }
        Assert.Fail("No bounded entry ceiling completed the legacy configuration observation.");

        async Task<ImmutableArray<DotnetCleanupFolderEvidence>> InspectWithLimits(int entries, int extraCandidates)
        {
            var limits = new ScanLimits(entries, report.Scan.Items.Length + extraCandidates, ScanLimits.Default.MaxElapsed);
            var prepared = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
                [Root], limits: limits));
            return await scanner.InspectDotnetCleanupFoldersAsync(Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan));
        }
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_ChangedBinMembershipBeforePublicationIsWithheld()
    {
        var (project, _) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var bin = Path.Combine(Root, "bin");
        var extra = Path.Combine(bin, "Custom");
        var clock = new WholeFolderClock(() => Directory.CreateDirectory(extra), "ReadWholeBinFolder");
        var scanner = Scanner(clock);
        var plan = await Prepare(scanner, Root);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);

        clock.Armed = true;
        Assert.DoesNotContain(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);
        Assert.True(clock.Fired);
        Assert.True(Directory.Exists(extra));
    }

    private static (string Path, string? Digest)[] Tree(string root) => Directory
        .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(path =>
        {
            var attributes = File.GetAttributes(path);
            Assert.False(attributes.HasFlag(FileAttributes.ReparsePoint));
            var relative = Path.GetRelativePath(root, path);
            return attributes.HasFlag(FileAttributes.Directory) ? (relative + "\\", null) : (relative, HashFile(path));
        }).OrderBy(item => item.Item1, StringComparer.Ordinal).ToArray();
}
