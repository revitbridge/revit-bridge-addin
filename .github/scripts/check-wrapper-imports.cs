#:property PublishAot=false
// From the repo root, immediately after restoring or building commandset for the year:
// $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
// dotnet run --file .github/scripts/check-wrapper-imports.cs -- 2026
// Use the SDK's resolved reference paths, including the target framework's System types.
// List all shared names, but fail only for collisions involving a new import.
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

if (args.Length != 1 || !int.TryParse(args[0], out int year) || year < 2000 || year > 2099)
    throw new ArgumentException("Expected a Revit year such as 2026.");

var start = new ProcessStartInfo("dotnet")
{
    ArgumentList = { "msbuild", "commandset", $"-p:Configuration=Release R{year % 100:D2}",
        "-t:ResolveReferences", "-getItem:ReferencePath" },
    RedirectStandardOutput = true,
    Environment = { ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0" }
};
using var build = Process.Start(start)!;
string output = build.StandardOutput.ReadToEnd();
build.WaitForExit();
if (build.ExitCode != 0)
    throw new InvalidOperationException(output);

string[] original = { "System", "System.Linq", "System.Collections.Generic", "Autodesk.Revit.DB", "Autodesk.Revit.UI" };
var added = new Dictionary<string, string>
{
    ["Autodesk.Revit.DB.Structure"] = "StructuralType",
    ["Autodesk.Revit.DB.Architecture"] = "Room",
    ["Autodesk.Revit.ApplicationServices"] = "Application"
};
var imports = original.Concat(added.Keys).ToHashSet();
var types = new HashSet<(string Name, string Namespace)>();
using var result = JsonDocument.Parse(output);
foreach (var item in result.RootElement.GetProperty("Items").GetProperty("ReferencePath").EnumerateArray())
{
    // CodeExecutor.AllowedAssemblyNames. Reference assemblies cannot be loaded for execution.
    string name = item.GetProperty("Filename").GetString()!;
    if (name is not ("mscorlib" or "System" or "System.Core" or "System.Runtime" or "System.Private.CoreLib"
        or "System.Collections" or "System.Linq" or "netstandard" or "RevitAPI" or "RevitAPIUI"))
        continue;

    using var pe = new PEReader(File.OpenRead(item.GetProperty("FullPath").GetString()!));
    var metadata = pe.GetMetadataReader();
    if ((name is "RevitAPI" or "RevitAPIUI") && metadata.GetAssemblyDefinition().Version.Major != year % 100)
        throw new InvalidOperationException($"Restore commandset for {year} first. Wrong version of {name}.");

    foreach (var handle in metadata.TypeDefinitions)
    {
        var type = metadata.GetTypeDefinition(handle);
        string ns = metadata.GetString(type.Namespace);
        // A namespace import exposes only top-level public types. Strip generic arity.
        if ((type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public && imports.Contains(ns))
            types.Add((metadata.GetString(type.Name).Split('`')[0], ns));
    }
}

foreach (string ns in original.Except(types.Select(t => t.Namespace)))
    throw new InvalidOperationException($"No public types found in {ns} for {year}.");
foreach (var (ns, name) in added)
    if (!types.Contains((name, ns)))
        throw new InvalidOperationException($"Missing public type {ns}.{name} for {year}.");

var collisions = types.GroupBy(t => t.Name).Where(g => g.Count() > 1).OrderBy(g => g.Key).ToList();
Console.WriteLine($"Revit {year}: {collisions.Count} shared names");
foreach (var group in collisions)
    Console.WriteLine($"  {group.Key}: {string.Join(", ", group.Select(t => t.Namespace).Order())}");
return collisions.Any(g => g.Any(t => added.ContainsKey(t.Namespace))) ? 1 : 0;
