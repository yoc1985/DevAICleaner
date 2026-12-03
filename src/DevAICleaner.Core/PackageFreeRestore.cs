using System.Text.Json;

namespace DevAICleaner.Core;

// A deliberately narrow restore shape: one platform-neutral SDK target, no package/project
// dependencies, no logs and no opaque payload slots. Metadata paths are parsed, never opened.
internal static class PackageFreeRestore
{
    internal static bool Matches(string name, JsonElement root, string projectPath, string objPath)
    {
        if (name == "project.nuget.cache")
            return HasNumber(root, "version", 2)
                && Only(root, "version", "dgSpecHash", "success", "projectFilePath", "expectedPackageFiles", "logs")
                && CacheHash(Text(Get(root, "dgSpecHash")))
                && IsTrue(Get(root, "success"))
                && PathMatches(Text(Get(root, "projectFilePath")), projectPath)
                && EmptyArray(Get(root, "expectedPackageFiles")) && EmptyArray(Get(root, "logs"));

        if (name == "project.assets.json")
        {
            var project = Get(root, "project");
            return (HasNumber(root, "version", 3) || HasNumber(root, "version", 4))
                && Only(root, "version", "targets", "libraries", "projectFileDependencyGroups", "packageFolders", "project", "logs")
                && MissingOr(Get(root, "logs"), EmptyArray)
                && ProjectRecord(project, projectPath, objPath, out var tfm)
                && OneEntry(Get(root, "targets"), tfm, out var target) && EmptyObject(target)
                && EmptyObject(Get(root, "libraries"))
                && OneEntry(Get(root, "projectFileDependencyGroups"), tfm, out var group) && EmptyArray(group)
                && PackageFolders(Get(root, "packageFolders"), Get(project, "restore"));
        }

        return HasNumber(root, "format", 1) && Only(root, "format", "restore", "projects")
            && OnePathEntry(Get(root, "restore"), projectPath, out var restoreEntry) && EmptyObject(restoreEntry)
            && OnePathEntry(Get(root, "projects"), projectPath, out var spec)
            && ProjectRecord(spec, projectPath, objPath, out _);
    }

    private static bool ProjectRecord(JsonElement record, string projectPath, string objPath, out string tfm)
    {
        tfm = "";
        var restore = Get(record, "restore");
        return Only(record, "version", "restore", "frameworks")
            && IsVersion(Text(Get(record, "version")))
            && RestoreRecord(restore, projectPath, objPath, out tfm)
            && OneEntry(Get(record, "frameworks"), tfm, out var framework)
            && ProjectFramework(framework, tfm);
    }

    private static bool RestoreRecord(JsonElement restore, string projectPath, string objPath, out string tfm)
    {
        tfm = "";
        if (!Only(restore, "projectPath", "projectUniqueName", "projectName", "outputPath", "projectStyle",
                "packagesPath", "fallbackFolders", "configFilePaths", "originalTargetFrameworks", "sources",
                "frameworks", "warningProperties", "restoreAuditProperties", "SdkAnalysisLevel")
            || !PathMatches(Text(Get(restore, "projectPath")), projectPath)
            || !PathMatches(Text(Get(restore, "projectUniqueName")), projectPath)
            || !PathMatches(Text(Get(restore, "outputPath")), objPath)
            || Text(Get(restore, "projectStyle")) != "PackageReference"
            || !string.Equals(Text(Get(restore, "projectName")), Path.GetFileNameWithoutExtension(projectPath),
                StringComparison.OrdinalIgnoreCase)
            || !IsLocalFolder(Text(Get(restore, "packagesPath")))
            || !MissingOr(Get(restore, "fallbackFolders"), folders => ArrayOf(folders, 16, item => IsLocalFolder(Text(item))))
            || !ArrayOf(Get(restore, "configFilePaths"), 16, item => LocalFile(Text(item), ".config"))
            || !MissingOr(Get(restore, "sources"), RestoreSources)
            || !MissingOr(Get(restore, "warningProperties"), Warnings)
            || !MissingOr(Get(restore, "restoreAuditProperties"), Audit)
            || !MissingOr(Get(restore, "SdkAnalysisLevel"), sdk => IsVersion(Text(sdk))))
            return false;

        var originals = Get(restore, "originalTargetFrameworks");
        if (originals.ValueKind != JsonValueKind.Array || originals.GetArrayLength() != 1
            || Text(originals[0]) is not { } target || !SupportedFramework(target))
            return false;
        tfm = target;
        return OneEntry(Get(restore, "frameworks"), tfm, out var framework)
            && Only(framework, "framework", "targetAlias", "projectReferences")
            && FrameworkNames(framework, tfm) && EmptyObject(Get(framework, "projectReferences"));
    }

    private static bool ProjectFramework(JsonElement framework, string tfm) =>
        Only(framework, "framework", "targetAlias", "imports", "assetTargetFallback", "warn",
            "frameworkReferences", "runtimeIdentifierGraphPath", "packagesToPrune")
        && FrameworkNames(framework, tfm)
        && MissingOr(Get(framework, "imports"), imports => ArrayOf(imports, 8, item =>
            Text(item) is "net461" or "net462" or "net47" or "net471" or "net472" or "net48" or "net481"))
        && MissingOr(Get(framework, "assetTargetFallback"), IsTrue) && MissingOr(Get(framework, "warn"), IsTrue)
        && OneEntry(Get(framework, "frameworkReferences"), "Microsoft.NETCore.App", out var reference)
        && Only(reference, "privateAssets") && Text(Get(reference, "privateAssets")) == "all"
        && RuntimeGraph(Text(Get(framework, "runtimeIdentifierGraphPath")))
        && MissingOr(Get(framework, "packagesToPrune"), PruneMap);

    private static bool FrameworkNames(JsonElement framework, string tfm) =>
        Text(Get(framework, "targetAlias")) == tfm && MissingOr(Get(framework, "framework"), value => Text(value) == tfm);

    private static bool SupportedFramework(string tfm) => tfm.Length is >= 6 and <= 12
        && tfm.StartsWith("net", StringComparison.Ordinal)
        && Version.TryParse(tfm.AsSpan(3), out var numeric) && numeric.Major >= 5
        && numeric.Build < 0 && tfm[3..] == numeric.ToString(2);

    private static bool RuntimeGraph(string? path) => path is not null
        && LocalFile(path.Replace('/', '\\'), @"\PortableRuntimeIdentifierGraph.json", @"\RuntimeIdentifierGraph.json");

    private static bool PruneMap(JsonElement map)
    {
        if (map.ValueKind != JsonValueKind.Object)
            return false;
        var count = 0;
        foreach (var property in map.EnumerateObject())
        {
            if (++count > 512 || property.Name.Length is 0 or > 100
                || !property.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
                || Text(property.Value) is not { } range || !range.StartsWith("(,", StringComparison.Ordinal)
                || !range.EndsWith(']') || !IsVersion(range[2..^1]))
                return false;
        }
        return true;
    }

    private static bool Warnings(JsonElement warning) => Only(warning, "warnAsError")
        && ArrayOf(Get(warning, "warnAsError"), 16,
            item => Text(item) is { Length: 6 } code && code.StartsWith("NU", StringComparison.Ordinal)
                && code.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0);

    private static bool Audit(JsonElement audit) => Only(audit, "enableAudit", "auditLevel", "auditMode")
        && Text(Get(audit, "enableAudit")) is "true" or "false"
        && Text(Get(audit, "auditLevel")) is "low" or "moderate" or "high" or "critical"
        && Text(Get(audit, "auditMode")) is "all" or "direct";

    private static bool CacheHash(string? value)
    {
        Span<byte> bytes = stackalloc byte[8];
        return value is { Length: 12 } && Convert.TryFromBase64String(value, bytes, out var count)
            && count == bytes.Length && Convert.ToBase64String(bytes) == value;
    }

    private static bool PackageFolders(JsonElement map, JsonElement restore)
    {
        var fallback = Get(restore, "fallbackFolders");
        var expected = new List<string> { Text(Get(restore, "packagesPath"))! };
        if (fallback.ValueKind == JsonValueKind.Array)
            expected.AddRange(fallback.EnumerateArray().Select(folder => Text(folder)!));
        if (map.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var property in map.EnumerateObject())
        {
            var index = expected.FindIndex(folder => SameLocalFolder(folder, property.Name));
            if (index < 0 || !EmptyObject(property.Value))
                return false;
            expected.RemoveAt(index);
        }
        return expected.Count == 0;
    }

    private static bool RestoreSources(JsonElement map)
    {
        if (map.ValueKind != JsonValueKind.Object)
            return false;
        var count = 0;
        foreach (var property in map.EnumerateObject())
            if (++count > 16 || !IsLocalFolder(property.Name) || !EmptyObject(property.Value))
                return false;
        return true;
    }

    internal static bool IsLocalFolder(string? path) =>
        ScanPath.TryParse(path, allowVolume: true, out _);

    internal static bool SameLocalFolder(string first, string second) =>
        ScanPath.TryParse(first, allowVolume: true, out var a) && ScanPath.TryParse(second, allowVolume: true, out var b)
        && a.Value.Equals(b.Value, StringComparison.OrdinalIgnoreCase);

    private static bool LocalFile(string? path, params string[] endings) =>
        path is not null && endings.Any(ending => path.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
        && ScanPath.TryParse(path, allowVolume: false, out _);

    private static bool PathMatches(string? path, string expected) =>
        ScanPath.TryParse(path, false, out var parsed) && parsed.Value.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static bool OnePathEntry(JsonElement map, string path, out JsonElement entry) =>
        OneEntry(map, candidate => PathMatches(candidate, path), out entry);

    private static bool OneEntry(JsonElement map, string key, out JsonElement entry) =>
        OneEntry(map, candidate => candidate == key, out entry);

    private static bool OneEntry(JsonElement map, Func<string, bool> key, out JsonElement entry)
    {
        entry = default;
        if (map.ValueKind != JsonValueKind.Object)
            return false;
        using var items = map.EnumerateObject();
        if (!items.MoveNext() || !key(items.Current.Name))
            return false;
        entry = items.Current.Value;
        return !items.MoveNext();
    }

    private static bool ArrayOf(JsonElement value, int max, Func<JsonElement, bool> check) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= max && value.EnumerateArray().All(check);

    private static bool MissingOr(JsonElement value, Func<JsonElement, bool> check) =>
        value.ValueKind == JsonValueKind.Undefined || check(value);

    private static bool IsVersion(string? value) => value is { Length: > 0 and <= 32 }
        && value.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(value, out _);

    private static bool EmptyObject(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any();

    private static bool EmptyArray(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0;

    private static bool IsTrue(JsonElement value) => value.ValueKind == JsonValueKind.True;
    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonElement Get(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    private static bool HasNumber(JsonElement element, string property, int expected) =>
        Get(element, property) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number)
        && number == expected;

    private static bool Only(JsonElement element, params string[] allowed) => element.ValueKind == JsonValueKind.Object
        && element.EnumerateObject().All(entry => allowed.Contains(entry.Name, StringComparer.Ordinal));
}
