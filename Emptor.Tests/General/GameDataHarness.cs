using System.Reflection;
using System.Text.Json;
using Dalamud.Game;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using Emptor.Testing;
using Lumina.Data;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>
/// The installed game's sheets, read-only through Lumina, handed to the plugin's own code as Plugin.DataManager.
/// No game files (CI): game-backed tests skip. FFXIV_SQPACK overrides the XIVLauncher game path.
/// </summary>
internal static class GameDataHarness
{
    public const string NeedsGame = "needs game files: set FFXIV_SQPACK or install the game";

    private static readonly Lazy<Lumina.GameData?> Data = new(Open);
    private static string? whyMissing;

    public static string? SqpackPath()
    {
        var env = Environment.GetEnvironmentVariable("FFXIV_SQPACK");
        if (!string.IsNullOrWhiteSpace(env))
            return Directory.Exists(env) ? env : null;
        try
        {
            var cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "launcherConfigV3.json");
            if (!File.Exists(cfg))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(cfg));
            if (!doc.RootElement.TryGetProperty("GamePath", out var gp) || gp.GetString() is not { Length: > 0 } game)
                return null;
            var sq = Path.Combine(game, "game", "sqpack");
            return Directory.Exists(sq) ? sq : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Lumina.GameData? Open()
    {
        var path = SqpackPath();
        if (path is null)
            return null;
        try
        {
            return new Lumina.GameData(path, new Lumina.LuminaOptions
            {
                DefaultExcelLanguage = Language.English,
                PanicOnSheetChecksumMismatch = false,
                CacheFileResources = true,
            });
        }
        catch (Exception ex)
        {
            whyMissing = $"{path}: {ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>The Lumina data, or skips the test.</summary>
    public static Lumina.GameData Require(TestContext ctx)
    {
        var d = Data.Value;
        if (d is null)
            ctx.Skip(NeedsGame + (whyMissing is null ? string.Empty : $" ({whyMissing})"));
        return d!;
    }

    public static Language ToLumina(ClientLanguage l) => l switch
    {
        ClientLanguage.Japanese => Language.Japanese,
        ClientLanguage.German => Language.German,
        ClientLanguage.French => Language.French,
        _ => Language.English,
    };

    public static ExcelSheet<T> Sheet<T>(this Lumina.GameData d, Language lang = Language.English) where T : struct, IExcelRow<T>
        => d.Excel.GetSheet<T>(lang);

    /// <summary>
    /// Plugin.DataManager (and Log / ObjectTable) replaced for the scope, the plugin's game-data caches cleared on
    /// entry and exit. Game-backed when <paramref name="data"/> is set; otherwise only the player/log fakes.
    /// </summary>
    public static Scope Use(Lumina.GameData? data, ClientLanguage language = ClientLanguage.English) => new(data, language);

    // Lazily built caches that hold sheet data; cleared so each scope sees its own data.
    private static readonly (Type Type, string Field)[] Caches =
    {
        (typeof(Emptor.GameData.Worlds), "byId"), (typeof(Emptor.GameData.Worlds), "byName"),
        (typeof(Emptor.GameData.Aetherytes), "byId"), (typeof(Emptor.GameData.Aetherytes), "byTerritory"),
        (typeof(Emptor.GameData.GameItemLookup), "byName"), (typeof(Emptor.GameData.GameItemLookup), "all"),
        (typeof(Emptor.Buying.ConfirmPrompt), "equipPrompts"), (typeof(Emptor.Buying.ConfirmPrompt), "equipCheckBox"),
    };

    public static void ClearCaches()
    {
        foreach (var (t, f) in Caches)
        {
            var fi = t.GetField(f, BindingFlags.NonPublic | BindingFlags.Static)
                     ?? throw new InvalidOperationException($"{t.Name}.{f}: cache field not found (renamed?); update GameDataHarness.Caches.");
            fi.SetValue(null, null);
        }
    }

    public static T GetStatic<T>(Type t, string name)
        => (T)(t.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
               ?? throw new InvalidOperationException($"{t.Name}.{name} not found")).GetValue(null)!;

    public static void SetStatic(Type t, string name, object? value)
        => (t.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException($"{t.Name}.{name} not found")).SetValue(null, value);

    private static PropertyInfo PluginProp(string name)
        => typeof(Plugin).GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
           ?? throw new InvalidOperationException($"Plugin.{name} not found");

    internal sealed class Scope : IDisposable
    {
        private readonly object? oldData, oldLog, oldObjects, oldSheet;
        private readonly FakeData? data;
        private readonly FakeObjects objects;
        private readonly FakeLog log;

        public Scope(Lumina.GameData? lumina, ClientLanguage language)
        {
            oldData = PluginProp("DataManager").GetValue(null);
            oldLog = PluginProp("Log").GetValue(null);
            oldObjects = PluginProp("ObjectTable").GetValue(null);
            oldSheet = OfflineSheet.GetValue(null);
            if (lumina is not null)
            {
                data = new FakeData { Lumina = lumina, Language = language };
                PluginProp("DataManager").SetValue(null, data);
                // The IPC harness's fixture item table would answer in place of the sheet.
                OfflineSheet.SetValue(null, null);
            }
            var ot = DispatchProxy.Create<IObjectTable, FakeObjects>();
            objects = (FakeObjects)(object)ot;
            PluginProp("ObjectTable").SetValue(null, ot);
            var lg = DispatchProxy.Create<IPluginLog, FakeLog>();
            log = (FakeLog)(object)lg;
            PluginProp("Log").SetValue(null, lg);
            ClearCaches();
        }

        /// <summary>Warnings and errors the plugin logged in this scope.</summary>
        public IReadOnlyList<string> Logged => log.Lines;

        /// <summary>Client language for sheets read without one; clears the caches.</summary>
        public ClientLanguage Language
        {
            set
            {
                data!.Language = value;
                ClearCaches();
            }
        }

        /// <summary>The local player: null = logged out / mid data-centre travel.</summary>
        public void SetPlayer(uint homeWorld, uint currentWorld, byte race = 0, bool female = false)
        {
            var p = DispatchProxy.Create<IPlayerCharacter, FakePlayer>();
            var fp = (FakePlayer)(object)p;
            fp.Module = data?.Lumina.Excel;
            fp.Home = homeWorld;
            fp.Current = currentWorld;
            fp.Customize[0] = race;
            fp.Customize[1] = (byte)(female ? 1 : 0);
            objects.Player = p;
        }

        public void ClearPlayer() => objects.Player = null;

        public void Dispose()
        {
            PluginProp("DataManager").SetValue(null, oldData);
            PluginProp("Log").SetValue(null, oldLog);
            PluginProp("ObjectTable").SetValue(null, oldObjects);
            OfflineSheet.SetValue(null, oldSheet);
            ClearCaches();
        }
    }

    private static readonly PropertyInfo OfflineSheet
        = typeof(Emptor.GameData.ItemResolver).GetProperty("OfflineSheet", BindingFlags.NonPublic | BindingFlags.Static)
          ?? throw new InvalidOperationException("ItemResolver.OfflineSheet not found");

    // A concrete class, not a DispatchProxy: the proxy can't emit GetExcelSheet<T>'s recursive constraint.
    public sealed class FakeData : IDataManager
    {
        public Lumina.GameData Lumina = null!;
        public ClientLanguage Language;

        ClientLanguage IDataManager.Language => Language;
        Lumina.GameData IDataManager.GameData => Lumina;
        ExcelModule IDataManager.Excel => Lumina.Excel;
        bool IDataManager.HasModifiedGameDataFiles => false;

        ExcelSheet<T> IDataManager.GetExcelSheet<T>(ClientLanguage? language, string? name)
            => Lumina.Excel.GetSheet<T>(ToLumina(language ?? Language), name);

        SubrowExcelSheet<T> IDataManager.GetSubrowExcelSheet<T>(ClientLanguage? language, string? name)
            => Lumina.Excel.GetSubrowSheet<T>(ToLumina(language ?? Language), name);

        FileResource? IDataManager.GetFile(string path) => Lumina.GetFile(path);

        T? IDataManager.GetFile<T>(string path) where T : class => Lumina.GetFile<T>(path);

        Task<T> IDataManager.GetFileAsync<T>(string path, CancellationToken token)
            => Task.FromResult(Lumina.GetFile<T>(path) ?? throw new FileNotFoundException(path));

        bool IDataManager.FileExists(string path) => Lumina.FileExists(path);
    }

    public class FakeObjects : DispatchProxy
    {
        public IPlayerCharacter? Player;

        protected override object? Invoke(MethodInfo? m, object?[]? args) => m!.Name switch
        {
            "get_LocalPlayer" => Player,
            "get_Length" => 0,
            _ => throw new NotSupportedException($"fake IObjectTable: {m.Name}"),
        };
    }

    public class FakePlayer : DispatchProxy
    {
        public ExcelModule? Module;
        public uint Home, Current;
        public byte[] Customize = new byte[26];

        protected override object? Invoke(MethodInfo? m, object?[]? args) => m!.Name switch
        {
            "get_HomeWorld" => new RowRef<World>(Module!, Home),
            "get_CurrentWorld" => new RowRef<World>(Module!, Current),
            "get_Customize" => Customize,
            _ => throw new NotSupportedException($"fake IPlayerCharacter: {m.Name}"),
        };
    }

    public class FakeLog : DispatchProxy
    {
        public readonly List<string> Lines = new();

        protected override object? Invoke(MethodInfo? m, object?[]? args)
        {
            if (m!.ReturnType != typeof(void))
                return m.ReturnType.IsValueType ? Activator.CreateInstance(m.ReturnType) : null;
            Lines.Add($"{m.Name}: {string.Join(" | ", args?.Select(a => a?.ToString()) ?? Array.Empty<string>())}");
            return null;
        }
    }
}
