using System;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Windowing;
using ECommons;
using Emptor.Buying;
using Emptor.Capture;
using Emptor.Gui;
using Emptor.Ipc;
using Emptor.Logging;

namespace Emptor;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IMarketBoard MarketBoard { get; private set; } = null!;
    [PluginService] internal static INotificationManager NotificationManager { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IAetheryteList AetheryteList { get; private set; } = null!;

    internal static Plugin Instance { get; private set; } = null!;

    private const string CommandName = "/emptor";

    internal Configuration Configuration { get; }
    internal MarketBuyRunner Runner { get; }
    internal OrderQueue Orders { get; }
    internal BehaviorRecorder Recorder { get; }
    internal Pricing.PriceService Prices { get; }
    internal Pricing.ListingService Listings { get; }
    internal Pricing.CheapestListingsService Cheapest { get; }
    internal TripPlanningService TripPlanner { get; }
    internal TripRunner Trips { get; }
    internal Testing.SelfTestRunner SelfTests { get; } = new()
    {
        LogSink = (level, line) =>
        {
            switch (level)
            {
                case Logging.LogLevel.Diag: Logging.EmptorLog.Diag(line); break;
                case Logging.LogLevel.Warn: Logging.EmptorLog.Warn(line); break;
                default: Logging.EmptorLog.Info(line); break;
            }
        },
    };

    private readonly EmptorIpc ipc;
    private readonly WindowSystem windowSystem = new("Emptor");
    private readonly ConfigWindow configWindow;

    /// <summary>Local build time from the BuildTime assembly metadata (set by the project file).</summary>
    public static string BuildTime { get; } = typeof(Plugin).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .OfType<System.Reflection.AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "BuildTime")?.Value ?? "unknown";

    public Plugin()
    {
        Instance = this;
        ECommonsMain.Init(PluginInterface, this);

        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        EmptorLog.Start(PluginInterface.GetPluginConfigDirectory());
        EmptorLog.Info($"Emptor {GetType().Assembly.GetName().Version} (built {BuildTime}) loaded.");
        var repaired = Configuration.Normalize();
        if (repaired.Count > 0)
        {
            EmptorLog.Info("Settings repaired: " + string.Join("; ", repaired) + ".");
            Configuration.Save();
        }

        Recorder = new BehaviorRecorder();
        Runner = new MarketBuyRunner(Recorder);
        Orders = new OrderQueue(Runner);
        Prices = new Pricing.PriceService();
        Listings = new Pricing.ListingService();
        TripPlanner = new TripPlanningService(Listings);
        Trips = new TripRunner(Orders, TripPlanner, Listings);
        Cheapest = new Pricing.CheapestListingsService();
        ipc = new EmptorIpc(Orders, Runner, Prices, TripPlanner, Trips, Cheapest);
        SelfTests.Work = new Testing.PluginTestWork(Orders, Trips);

        configWindow = new ConfigWindow(this);
        Runner.Log = line => { EmptorLog.Info(line); configWindow.AppendLog(line); };
        Runner.LogWindow = configWindow.AppendLog;
        Trips.Log = configWindow.AppendLog; // trip lines reach the log file through Trip.Note
        windowSystem.AddWindow(configWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the Emptor window. \"/emptor trip\" opens the shopping-trip tab. \"/emptor pos\" prints your position + the nearest Market Board.",
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += OpenMainUi;
        PluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        GameData.WorldCongestion.Hook();

        Log.Information("[Emptor] Loaded. Use /emptor.");
    }

    private void OnCommand(string command, string args)
    {
        var a = args.Trim();
        if (a.Equals("pos", StringComparison.OrdinalIgnoreCase) || a.Equals("where", StringComparison.OrdinalIgnoreCase))
        {
            GameData.MarketBoardLocator.EchoHere();
            return;
        }
        if (a.Equals("trip", StringComparison.OrdinalIgnoreCase))
        {
            configWindow.IsOpen = true;
            configWindow.SelectTripTab();
            return;
        }
        OpenMainUi();
    }

    private void OpenMainUi() => configWindow.Toggle();

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        GameData.WorldCongestion.Unhook();
        windowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);

        SelfTests.Cancel();
        ipc.Dispose();
        Trips.Dispose();
        Orders.Dispose();
        Runner.Dispose();
        Recorder.Dispose();
        Prices.Dispose();
        Listings.Dispose();
        Cheapest.Dispose();
        configWindow.Dispose();

        ECommonsMain.Dispose();
        EmptorLog.Info("Emptor unloading.");
        EmptorLog.Stop();
    }
}
