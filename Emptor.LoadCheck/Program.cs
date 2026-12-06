using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

// Loads a built plugin against a Dalamud build the way Dalamud's loader would, without the game:
// the manifest's preconditions, then every type, member reference and method body bound and JIT-compiled
// against that Dalamud's assemblies, then the entry point and every injected service.
// Usage: Emptor.LoadCheck --plugin <folder with Emptor.dll and Emptor.json> --dalamud <Dalamud folder> [--label text]

string? pluginDir = null, dalamudDir = null, label = null;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--plugin": pluginDir = Path.GetFullPath(args[i + 1]); break;
        case "--dalamud": dalamudDir = Path.GetFullPath(args[i + 1]); break;
        case "--label": label = args[i + 1]; break;
    }
}
if (pluginDir is null || dalamudDir is null)
{
    Console.Error.WriteLine("Usage: Emptor.LoadCheck --plugin <folder> --dalamud <folder> [--label text]");
    return 2;
}

var problems = new List<string>();
void Fail(string text)
{
    problems.Add(text);
    Console.WriteLine("FAIL " + text);
}

var pluginDll = Path.Combine(pluginDir, "Emptor.dll");
var manifestFile = Path.Combine(pluginDir, "Emptor.json");
var dalamudDll = Path.Combine(dalamudDir, "Dalamud.dll");
foreach (var f in new[] { pluginDll, manifestFile, dalamudDll })
{
    if (!File.Exists(f))
    {
        Console.Error.WriteLine($"Missing {f}");
        return 2;
    }
}

// Dalamud's API level is its assembly's major version (PluginManager's static constructor).
var dalamudName = AssemblyName.GetAssemblyName(dalamudDll);
var apiLevel = dalamudName.Version!.Major;
var dalamudInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(dalamudDll).ProductVersion;
var pluginName = AssemblyName.GetAssemblyName(pluginDll);
Console.WriteLine($"Load check{(label is null ? "" : $" ({label})")}");
Console.WriteLine($"  Dalamud: {dalamudDll}, assembly {dalamudName.Version}, product {dalamudInfo}, API level {apiLevel}");
Console.WriteLine($"  Plugin:  {pluginDll}, assembly {pluginName.Version}, {new FileInfo(pluginDll).Length:N0} bytes");

// ---- manifest: the checks LocalPlugin.LoadAsync makes before loading ----
using (var doc = JsonDocument.Parse(File.ReadAllText(manifestFile)))
{
    var m = doc.RootElement;
    var level = m.TryGetProperty("DalamudApiLevel", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 0;
    Console.WriteLine($"  Manifest DalamudApiLevel {level}");
    if (level < apiLevel)
        Fail($"Dalamud refuses to load it: manifest API level {level} is older than this Dalamud's API level {apiLevel} (\"incompatible API level\").");
    if (m.TryGetProperty("ApplicableVersion", out var av) && av.GetString() is { } applicable && applicable != "any")
        Fail($"ApplicableVersion is \"{applicable}\", not \"any\": Dalamud refuses it once the game is newer.");
    if (m.TryGetProperty("MinimumDalamudVersion", out var mv) && mv.GetString() is { } min && Version.TryParse(min, out var minV) && dalamudName.Version < minV)
        Fail($"MinimumDalamudVersion {min} is newer than this Dalamud ({dalamudName.Version}).");
}
if (File.Exists(Path.Combine(pluginDir, "Dalamud.dll")))
    Fail("The plugin folder ships Dalamud.dll: Dalamud warns that such a plugin may not load.");

// ---- bind and JIT everything against this Dalamud ----
var context = new PluginContext(pluginDir, dalamudDir);
Assembly plugin;
try
{
    plugin = context.LoadFromAssemblyPath(pluginDll);
}
catch (Exception ex)
{
    Fail($"Emptor.dll does not load: {ex.GetType().Name}: {ex.Message}");
    return Finish();
}

var dalamud = context.LoadFromAssemblyName(dalamudName);
var ours = new List<Assembly> { plugin };
foreach (var dll in Directory.GetFiles(pluginDir, "*.dll"))
{
    var name = Path.GetFileNameWithoutExtension(dll);
    if (name == "Emptor" || File.Exists(Path.Combine(dalamudDir, name + ".dll")))
        continue;
    try
    {
        ours.Add(context.LoadFromAssemblyPath(dll));
    }
    catch (BadImageFormatException)
    {
        // Native library shipped next to the plugin: nothing to bind.
    }
}

var methods = 0;
foreach (var asm in ours)
{
    var asmName = asm.GetName().Name;
    Type[] types;
    try
    {
        types = asm.GetTypes();
    }
    catch (ReflectionTypeLoadException ex)
    {
        foreach (var e in ex.LoaderExceptions.Where(e => e is not null).Select(e => e!.Message).Distinct().Take(50))
            Fail($"{asmName}: type does not load: {e}");
        types = ex.Types.Where(t => t is not null).ToArray()!;
    }

    // Every member reference the assembly makes must bind (MissingMethodException / MissingFieldException at run time).
    var module = asm.ManifestModule;
    using (var pe = new PEReader(File.OpenRead(asm.Location)))
    {
        var md = pe.GetMetadataReader();
        foreach (var h in md.TypeReferences)
            TryBind(asmName, () => module.ResolveType(MetadataTokens.GetToken(h)));
        foreach (var h in md.MemberReferences)
            TryBind(asmName, () => module.ResolveMember(MetadataTokens.GetToken(h)));
    }

    foreach (var t in types)
    {
        if (t.ContainsGenericParameters)
            continue;
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var m in t.GetMethods(all).Cast<MethodBase>().Concat(t.GetConstructors(all)))
        {
            if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() is null)
                continue;
            methods++;
            try
            {
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
            }
            catch (Exception ex)
            {
                Fail($"{asmName}: {t.FullName}.{m.Name} does not compile against this Dalamud: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
Console.WriteLine($"  JIT-compiled {methods:N0} methods in {string.Join(", ", ours.Select(a => a.GetName().Name))}");

// ---- entry point and injected services ----
var pluginIface = dalamud.GetType("Dalamud.Plugin.IDalamudPlugin");
var serviceAttr = dalamud.GetType("Dalamud.IoC.PluginServiceAttribute");
var dalamudTypes = SafeTypes(dalamud);
if (pluginIface is null || serviceAttr is null)
{
    Fail("Dalamud.Plugin.IDalamudPlugin or Dalamud.IoC.PluginServiceAttribute is gone from this Dalamud.");
    return Finish();
}

bool Provided(Type service)
    => service.FullName == "Dalamud.Plugin.IDalamudPluginInterface"
       || dalamudTypes.Any(t => !t.IsInterface && !t.IsAbstract && service.IsAssignableFrom(t));

var entries = SafeTypes(plugin).Where(t => !t.IsAbstract && pluginIface.IsAssignableFrom(t)).ToList();
if (entries.Count != 1)
    Fail($"Expected exactly one IDalamudPlugin type in Emptor.dll, found {entries.Count}.");
foreach (var e in entries)
{
    var ctors = e.GetConstructors();
    if (ctors.Length == 0)
        Fail($"{e.FullName} has no public constructor.");
    foreach (var p in ctors.SelectMany(c => c.GetParameters()))
    {
        if (!Provided(p.ParameterType))
            Fail($"{e.FullName}'s constructor asks for {p.ParameterType.FullName}, which this Dalamud does not provide.");
    }
    Console.WriteLine($"  Entry point {e.FullName}({string.Join(", ", ctors.SelectMany(c => c.GetParameters()).Select(p => p.ParameterType.Name))})");
}

var services = 0;
foreach (var asm in ours)
{
    foreach (var t in SafeTypes(asm))
    {
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (!p.CustomAttributes.Any(a => a.AttributeType == serviceAttr))
                continue;
            services++;
            if (!Provided(p.PropertyType))
                Fail($"{asm.GetName().Name}: [PluginService] {t.Name}.{p.Name} is {p.PropertyType.FullName}, which this Dalamud does not provide.");
        }
    }
}
Console.WriteLine($"  {services} [PluginService] properties resolve to services this Dalamud provides");
return Finish();

void TryBind(string? asmName, Action bind)
{
    try
    {
        bind();
    }
    catch (Exception ex) when (ex is MissingMemberException or TypeLoadException or FileNotFoundException or FileLoadException or BadImageFormatException)
    {
        Fail($"{asmName}: reference does not bind: {ex.GetType().Name}: {ex.Message}");
    }
    catch (ArgumentException)
    {
        // A member of a generic instantiation needs a generic context to resolve; its method bodies are JIT-checked below.
    }
}

static Type[] SafeTypes(Assembly a)
{
    try
    {
        return a.GetTypes();
    }
    catch (ReflectionTypeLoadException ex)
    {
        return ex.Types.Where(t => t is not null).ToArray()!;
    }
}

int Finish()
{
    Console.WriteLine();
    Console.WriteLine("Not checked here (needs the game): FFXIVClientStructs signatures and offsets resolving against");
    Console.WriteLine("the game executable, addon layouts, and the plugin constructor actually running inside Dalamud.");
    var summary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
    var verdict = problems.Count == 0 ? "loads" : $"does NOT load ({problems.Count} problem(s))";
    var line = $"Emptor {pluginName.Version}{(label is null ? "" : $" ({label})")} on Dalamud {dalamudInfo} (API {apiLevel}): {verdict}";
    Console.WriteLine(line);
    if (!string.IsNullOrEmpty(summary))
    {
        File.AppendAllLines(summary, new[] { $"### {line}" }.Concat(problems.Take(30).Select(p => "- " + p.Replace("|", "\\|"))).Append(""));
    }
    return problems.Count == 0 ? 0 : 1;
}

/// <summary>
/// Resolves like Dalamud's plugin loader: assemblies Dalamud ships are shared from the Dalamud folder,
/// everything else comes from the plugin's folder, and the framework from the default context.
/// </summary>
internal sealed class PluginContext(string pluginDir, string dalamudDir) : AssemblyLoadContext("plugin", isCollectible: false)
{
    protected override Assembly? Load(AssemblyName name)
    {
        foreach (var dir in new[] { dalamudDir, pluginDir })
        {
            var path = Path.Combine(dir, name.Name + ".dll");
            if (File.Exists(path))
                return LoadFromAssemblyPath(path);
        }
        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) => IntPtr.Zero;
}
