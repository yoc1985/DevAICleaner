using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace DevAICleaner.Core;

internal static class ScanPolicy
{
    internal const string TemporaryExtension = ".tmp";

    internal static SkipReason? TemporaryFile(string name, DateTimeOffset lastWriteUtc, DateTimeOffset now,
        ScanCatalog catalog)
    {
        if (!Path.GetExtension(name).Equals(TemporaryExtension, StringComparison.OrdinalIgnoreCase)
            || name.Length == TemporaryExtension.Length)
            return SkipReason.UnsupportedTemporaryName;
        if (now - lastWriteUtc <= catalog.MinimumTempAge)
            return SkipReason.NotOldEnough;
        return null;
    }

    internal static bool IsProjectMarker(string name, ScanCatalog catalog) =>
        catalog.ProjectMarkerExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    internal static bool IsSdkProject(byte[] bytes)
    {
        try
        {
            var root = ReadXml(bytes).Root;
            return root?.Name == "Project" && root.Attribute("Sdk")?.Value is
                "Microsoft.NET.Sdk" or "Microsoft.NET.Sdk.Web" or "Microsoft.NET.Sdk.Worker"
                or "Microsoft.NET.Sdk.Razor" or "Microsoft.NET.Sdk.WindowsDesktop";
        }
        catch (XmlException)
        {
            return false;
        }
    }

    internal static bool IsRecognizedRestoreName(string name, string projectName) =>
        name is "project.assets.json" or "project.nuget.cache"
        || name == projectName + ".nuget.dgspec.json"
        || name == projectName + ".nuget.g.props"
        || name == projectName + ".nuget.g.targets";

    internal static bool IsRestoreArtifact(string name, byte[] bytes, string projectPath, string objPath)
    {
        try
        {
            if (name.EndsWith(".props", StringComparison.Ordinal) || name.EndsWith(".targets", StringComparison.Ordinal))
                return GeneratedMsBuild(name, bytes);

            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 32
            });
            var root = document.RootElement;
            return PackageFreeRestore.Matches(name, root, projectPath, objPath);
        }
        catch (Exception ex) when (ex is JsonException or XmlException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool GeneratedMsBuild(string name, byte[] bytes)
    {
        XNamespace msbuild = "http://schemas.microsoft.com/developer/msbuild/2003";
        var document = ReadXml(bytes);
        var root = document.Root;
        if (document.Nodes().Any(node => !ReferenceEquals(node, root) && !IsWhitespace(node))
            || document.Declaration is { } declaration &&
                (declaration.Version != "1.0" || declaration.Encoding != "utf-8" || declaration.Standalone != "no"))
            return false;
        if (root?.Name != msbuild + "Project" || (string?)root.Attribute("ToolsVersion") != "14.0"
            || root.Attributes().Count() != 2 || (string?)root.Attribute("xmlns") != msbuild.NamespaceName
            || !HasOnlyChildren(root))
            return false;

        // Initially recognize the package-free wrappers only. Even valid package imports are inspection
        // exclusions until their forms are validated; no MSBuild evaluation or external files are needed.
        if (name.EndsWith(".targets", StringComparison.Ordinal))
            return !root.HasElements;

        var groups = root.Elements().Take(3).ToArray();
        if (groups.Length is 0 or > 2 || groups[0].Name != msbuild + "PropertyGroup" || !WrapperGroup(groups[0]))
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        string[] folders = [];
        foreach (var property in groups[0].Elements())
        {
            var local = property.Name.LocalName;
            if (property.Name.Namespace != msbuild || !names.Add(local)
                || property.FirstNode is not XText { NodeType: XmlNodeType.Text, NextNode: null }
                || !SingleAttribute(property, "Condition", out var condition)
                || condition.Trim() != $"'$({local})' == ''")
                return false;
            if (local == "NuGetPackageFolders")
                folders = property.Value.Split(';');
            var recognized = local switch
            {
                "RestoreSuccess" => property.Value == "True",
                "RestoreTool" => property.Value == "NuGet",
                "ProjectAssetsFile" => property.Value == "$(MSBuildThisFileDirectory)project.assets.json",
                "NuGetPackageRoot" => PackageFreeRestore.IsLocalFolder(property.Value) ||
                    property.Value.Equals(@"$(UserProfile)\.nuget\packages\", StringComparison.OrdinalIgnoreCase),
                "NuGetPackageFolders" => folders.Length is > 0 and <= 16 && folders.All(PackageFreeRestore.IsLocalFolder),
                "NuGetProjectStyle" => property.Value == "PackageReference",
                "NuGetToolVersion" => Version.TryParse(property.Value, out _),
                _ => false
            };
            if (!recognized)
                return false;
        }
        if (names.Count != 7 || groups.Length != 2 || groups[1].Name != msbuild + "ItemGroup" || !WrapperGroup(groups[1]))
            return false;
        var sourceRoots = groups[1].Elements().Take(folders.Length + 1).ToArray();
        return sourceRoots.Length == folders.Length && sourceRoots.Zip(folders).All(pair =>
            pair.First.Name == msbuild + "SourceRoot" && pair.First.Nodes().All(IsWhitespace)
            && SingleAttribute(pair.First, "Include", out var include)
            && PackageFreeRestore.SameLocalFolder(include, pair.Second));
    }

    private static bool HasOnlyChildren(XElement element) => element.Nodes()
        .All(node => node is XElement || IsWhitespace(node));

    private static bool IsWhitespace(XNode node) =>
        node is XText { NodeType: XmlNodeType.Text } text && string.IsNullOrWhiteSpace(text.Value);

    private static bool WrapperGroup(XElement group) => HasOnlyChildren(group)
        && SingleAttribute(group, "Condition", out var condition)
        && condition.Trim() == "'$(ExcludeRestorePackageImports)' != 'true'";

    private static bool SingleAttribute(XElement element, string name, out string value)
    {
        value = element.Attribute(name)?.Value ?? "";
        return value.Length > 0 && element.Attributes().Take(2).Count() == 1;
    }

    private static XDocument ReadXml(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 2 * 1024 * 1024
        });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }
}
