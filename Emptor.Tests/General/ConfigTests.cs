using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Configuration;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>
/// Settings survive Dalamud's own save and load unchanged. The plugin is loaded into a collectible
/// AssemblyLoadContext, as Dalamud loads it in game, and saved and loaded with the methods Dalamud itself
/// calls (found by reading DalamudPluginInterface's IL), so a Dalamud change to its serializer is picked up.
/// </summary>
internal static class ConfigTests
{
    private const int Seeds = 40;
    private const int RoundTrips = 4;

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Config", "Every setting survives repeated save and load unchanged", ctx =>
        {
            using var dalamud = DalamudConfigIo.Create();
            var type = dalamud.ConfigType;
            ctx.Check(type.Assembly.IsCollectible, "the plugin must be loaded collectible, as in game");
            var defaults = Activator.CreateInstance(type)!;
            var rng = new Random(5301);
            for (var seed = 0; seed < Seeds; seed++)
            {
                var cfg = Values.RandomObject(type, rng, defaults, "Configuration");
                Normalize(cfg);
                var start = dalamud.Save(cfg);
                var loaded = cfg;
                for (var trip = 1; trip <= RoundTrips; trip++)
                {
                    loaded = dalamud.Load(dalamud.Save(loaded));
                    var diff = Values.Diff(cfg, loaded, "Configuration");
                    ctx.Check(diff is null, $"seed {seed}, after {trip} save/load(s): {diff}\nsaved: {Trim(start)}");
                    var repaired = Normalize(loaded);
                    ctx.Check(repaired.Count == 0, $"seed {seed}, load {trip}: the load repair changed a loaded value: {string.Join("; ", repaired)}");
                }
            }
            ctx.Note($"{Seeds} random settings x {RoundTrips} round trips through {dalamud.Describe}");
        }, "Fills every Configuration property (nested types included) with random non-default values, then saves and loads it with Dalamud's own methods several times: nothing may change.");

        yield return GeneralTests.T("Config", "Loading the defaults again and again leaves them as they were", ctx =>
        {
            using var dalamud = DalamudConfigIo.Create();
            var type = dalamud.ConfigType;
            ctx.Check(type.Assembly.IsCollectible, "the plugin must be loaded collectible, as in game");
            var fresh = Activator.CreateInstance(type)!;
            var cfg = Activator.CreateInstance(type)!;
            for (var trip = 1; trip <= RoundTrips; trip++)
            {
                cfg = dalamud.Load(dalamud.Save(cfg));
                var diff = Values.Diff(fresh, cfg, "Configuration");
                ctx.Check(diff is null, $"defaults after {trip} save/load(s): {diff}");
            }
            ctx.Check(Normalize(cfg).Count == 0, "the load repair found something to fix in the defaults");
        }, "A new install's settings saved and loaded several times equal a new Configuration (collections don't grow).");
    }

    private static List<string> Normalize(object cfg)
        => (List<string>)cfg.GetType().GetMethod("Normalize", Type.EmptyTypes)!.Invoke(cfg, null)!;

    private static string Trim(string s) => s.Length <= 600 ? s : s[..600] + "...";

    /// <summary>Dalamud's plugin-config serializer, driven through its own (non-public) methods.</summary>
    private sealed class DalamudConfigIo : IDisposable
    {
        private const string Name = "Emptor";
        private readonly AssemblyLoadContext alc;
        private readonly string dir;
        private readonly object store;
        private readonly MethodInfo serialize;
        private readonly MethodInfo load;
        private readonly MethodInfo configFile;

        public Type ConfigType { get; }
        public string Describe => $"{serialize.DeclaringType!.Name}.{serialize.Name} / {load.Name} (Dalamud {serialize.DeclaringType.Assembly.GetName().Version})";

        private DalamudConfigIo(AssemblyLoadContext alc, string dir, object store, MethodInfo serialize, MethodInfo load, MethodInfo configFile, Type configType)
        {
            this.alc = alc;
            this.dir = dir;
            this.store = store;
            this.serialize = serialize;
            this.load = load;
            this.configFile = configFile;
            ConfigType = configType;
        }

        public static DalamudConfigIo Create()
        {
            var asm = typeof(IPluginConfiguration).Assembly;
            var face = asm.GetType("Dalamud.Plugin.DalamudPluginInterface")
                       ?? throw new TestFailedException("Dalamud.Plugin.DalamudPluginInterface not found in Dalamud.dll: update this test's lookup");
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            // SavePluginConfig -> PluginConfigurations.Save -> the static string(object) serializer it calls.
            var saveCall = Callees(face.GetMethod("SavePluginConfig", all)).FirstOrDefault(m => m.Name == "Save")
                           ?? throw new TestFailedException("DalamudPluginInterface.SavePluginConfig no longer calls a Save method: update this test");
            var storeType = saveCall.DeclaringType!;
            var serialize = Callees(saveCall).OfType<MethodInfo>()
                                .FirstOrDefault(m => m.IsStatic && m.ReturnType == typeof(string) && m.GetParameters() is [{ ParameterType: var p }] && p == typeof(object))
                            ?? throw new TestFailedException($"{storeType.Name}.Save no longer calls a static string(object) serializer: update this test");

            // GetPluginConfig invokes a generic loader on the same class by name (reflection), with the plugin's config type.
            var getConfig = face.GetMethod("GetPluginConfig", all)
                            ?? throw new TestFailedException("DalamudPluginInterface.GetPluginConfig not found: update this test");
            var il = new IlMethod(getConfig);
            var loaderName = il.Instructions.Select(il.String).FirstOrDefault(s => s is not null && storeType.GetMethod(s, all) is { IsGenericMethodDefinition: true })
                             ?? throw new TestFailedException($"GetPluginConfig no longer names a generic loader on {storeType.Name}: update this test");
            var loader = storeType.GetMethod(loaderName, all)!;
            var configFile = storeType.GetMethods(all).FirstOrDefault(m => m.ReturnType == typeof(FileInfo) && m.GetParameters() is [{ ParameterType: var q }] && q == typeof(string))
                             ?? throw new TestFailedException($"{storeType.Name} has no FileInfo(string) config-file method: update this test");

            var dir = Path.Combine(Path.GetTempPath(), "emptor-cfg-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var store = Activator.CreateInstance(storeType, all, null, new object[] { dir }, null)
                        ?? throw new TestFailedException($"{storeType.Name}(string) can't be constructed");

            // As in game: the plugin lives in a collectible context, Dalamud and Newtonsoft in the default one.
            var alc = new PluginContext();
            var plugin = alc.LoadFromAssemblyPath(typeof(Configuration).Assembly.Location);
            var configType = plugin.GetTypes().Single(t => !t.IsAbstract && typeof(IPluginConfiguration).IsAssignableFrom(t));
            return new DalamudConfigIo(alc, dir, store, serialize, loader.MakeGenericMethod(configType), configFile, configType);
        }

        public string Save(object cfg) => (string)serialize.Invoke(null, new[] { cfg })!;

        public object Load(string json)
        {
            var file = (FileInfo)configFile.Invoke(store, new object[] { Name })!;
            File.WriteAllText(file.FullName, json);
            return load.Invoke(store, new object[] { Name }) ?? throw new TestFailedException("Dalamud's loader returned null for a saved file");
        }

        private static IEnumerable<MethodBase> Callees(MethodBase? m)
        {
            if (m?.GetMethodBody() is null)
                yield break;
            var il = new IlMethod(m);
            foreach (var ins in il.Instructions)
                if (il.Callee(ins) is { } c)
                    yield return c;
        }

        public void Dispose()
        {
            alc.Unload();
            try { Directory.Delete(dir, true); }
            catch (IOException) { }
        }

        private sealed class PluginContext() : AssemblyLoadContext("emptor-config-test", isCollectible: true)
        {
            // Only the plugin itself is collectible; everything else resolves from the default context, as under Dalamud.
            protected override Assembly? Load(AssemblyName name) => null;
        }
    }

    /// <summary>Random values for any settings type, and a deep comparison.</summary>
    private static class Values
    {
        public static object RandomObject(Type t, Random rng, object? defaults, string path)
        {
            var o = Activator.CreateInstance(t)
                    ?? throw new TestFailedException($"{path}: {t.Name} has no parameterless constructor");
            foreach (var p in Settable(t))
            {
                var def = defaults is null ? p.GetValue(o) : p.GetValue(defaults);
                object? v = null;
                for (var i = 0; i < 50; i++)
                {
                    v = Random(p.PropertyType, rng, $"{path}.{p.Name}");
                    if (Diff(def, v, "") is not null)
                        break;
                }
                if (Diff(def, v, "") is null)
                    throw new TestFailedException($"{path}.{p.Name}: couldn't make a value different from the default {Show(def)}");
                p.SetValue(o, v);
            }
            return o;
        }

        private static IEnumerable<PropertyInfo> Settable(Type t)
            => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.Name, StringComparer.Ordinal);

        private static object? Random(Type t, Random rng, string path)
        {
            if (Nullable.GetUnderlyingType(t) is { } inner)
                return Random(inner, rng, path);
            if (t == typeof(bool))
                return rng.Next(2) == 0;
            if (t == typeof(int))
                return rng.Next(1, 1_000_000);
            if (t == typeof(uint))
                return (uint)rng.Next(1, 1_000_000);
            if (t == typeof(long))
                return rng.NextInt64(1, 10_000_000_000);
            if (t == typeof(ulong))
                return (ulong)rng.NextInt64(1, 10_000_000_000);
            if (t == typeof(short))
                return (short)rng.Next(1, short.MaxValue);
            if (t == typeof(byte))
                return (byte)rng.Next(1, 256);
            if (t == typeof(float))
                return (float)(rng.NextDouble() * 1000);
            if (t == typeof(double))
                return rng.NextDouble() * 300;
            if (t == typeof(string))
                return Text(rng);
            if (t.IsEnum)
            {
                var values = Enum.GetValues(t);
                return values.GetValue(rng.Next(values.Length));
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
            {
                var e = t.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(t)!;
                var n = rng.Next(1, 7);
                for (var i = 0; i < n; i++)
                    list.Add(Random(e, rng, $"{path}[{i}]"));
                return list;
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                var args = t.GetGenericArguments();
                var dict = (IDictionary)Activator.CreateInstance(t)!;
                var n = rng.Next(1, 6);
                for (var i = 0; i < n * 4 && dict.Count < n; i++)
                {
                    var k = Random(args[0], rng, $"{path}.key")!;
                    if (!dict.Contains(k))
                        dict[k] = Random(args[1], rng, $"{path}[{k}]");
                }
                return dict;
            }
            if (t.IsClass && t.GetConstructor(Type.EmptyTypes) is not null)
                return RandomObject(t, rng, null, path);
            throw new TestFailedException($"{path}: no random generator for {t.FullName}; add one so this setting is covered");
        }

        private static string Text(Random rng)
        {
            const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 '-\"\\/:.,";
            var n = rng.Next(1, 16);
            var s = new string(Enumerable.Range(0, n).Select(_ => chars[rng.Next(chars.Length)]).ToArray());
            return rng.Next(5) == 0 ? s + " \u00e9\u00df\u30a2" : s;
        }

        /// <summary>Null when equal, else where they differ.</summary>
        public static string? Diff(object? a, object? b, string path)
        {
            if (a is null || b is null)
                return a is null && b is null ? null : $"{path}: {Show(a)} vs {Show(b)}";
            var t = a.GetType();
            if (t != b.GetType())
                return $"{path}: type {t.Name} vs {b.GetType().Name}";
            if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal))
                return Equals(a, b) ? null : $"{path}: {Show(a)} vs {Show(b)}";
            if (a is IDictionary da)
            {
                var db = (IDictionary)b;
                if (da.Count != db.Count)
                    return $"{path}: {da.Count} entries vs {db.Count}";
                foreach (DictionaryEntry e in da)
                {
                    if (!db.Contains(e.Key))
                        return $"{path}: key {Show(e.Key)} missing";
                    if (Diff(e.Value, db[e.Key], $"{path}[{e.Key}]") is { } d)
                        return d;
                }
                return null;
            }
            if (a is IList la)
            {
                var lb = (IList)b;
                if (la.Count != lb.Count)
                    return $"{path}: {la.Count} items vs {lb.Count} ({Show(a)} vs {Show(b)})";
                for (var i = 0; i < la.Count; i++)
                    if (Diff(la[i], lb[i], $"{path}[{i}]") is { } d)
                        return d;
                return null;
            }
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
                if (Diff(p.GetValue(a), p.GetValue(b), $"{path}.{p.Name}") is { } d)
                    return d;
            return null;
        }

        private static string Show(object? o) => o switch
        {
            null => "null",
            string s => $"\"{s}\"",
            IDictionary d => "{" + string.Join(", ", d.Keys.Cast<object>().Take(12).Select(k => $"{k}: {Show(d[k])}")) + "}",
            IEnumerable e => "[" + string.Join(", ", e.Cast<object>().Take(12).Select(Show)) + "]",
            _ => o.ToString() ?? "?",
        };
    }
}
