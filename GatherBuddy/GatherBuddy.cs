using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using Dalamud;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using GatherBuddy.Alarms;
using GatherBuddy.Config;
using GatherBuddy.CustomInfo;
using GatherBuddy.Data;
using GatherBuddy.Enums;
using GatherBuddy.FishTimer;
using GatherBuddy.GatherHelper;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Gui;
using GatherBuddy.Plugin;
using GatherBuddy.SeFunctions;
using GatherBuddy.Spearfishing;
using GatherBuddy.Weather;
using OtterGui;
using OtterGui.Classes;
using OtterGui.Log;
using ECommons;
using ECommons.DalamudServices;
using GatherBuddy.AutoGather;
using GatherBuddy.AutoGather.Helpers;
using Module = ECommons.Module;

namespace GatherBuddy;

public partial class GatherBuddy : IDalamudPlugin
{
    public const string InternalName = "GatherBuddyReborn";

    public string Name
        => InternalName;

    public static string Version = string.Empty;

    public static Configuration  Config   { get; private set; } = null!;
    public static GameData       GameData { get; private set; } = null!;
    public static Logger         Log      { get; private set; } = null!;
    public static ClientLanguage Language { get; private set; } = ClientLanguage.English;
    public static SeTime         Time     { get; private set; } = null!;
#if DEBUG
    public static bool DebugMode { get; private set; } = true;
#else
    public static bool DebugMode { get; private set; } = false;
#endif

    public static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromMilliseconds(1500),
    };

    public static WeatherManager        WeatherManager  { get; private set; } = null!;
    public static UptimeManager         UptimeManager   { get; private set; } = null!;
    public static FishLog               FishLog         { get; private set; } = null!;
    public static EventFramework        EventFramework  { get; private set; } = null!;
    public static CurrentBait           CurrentBait     { get; private set; } = null!;
    public static CurrentWeather        CurrentWeather  { get; private set; } = null!;
    public static SeTugType             TugType         { get; private set; } = null!;
    public static WaymarkManager        WaymarkManager  { get; private set; } = null!;
    public static AutoGather.AutoGather AutoGather      { get; private set; } = null!;


    internal readonly GatherGroup.GatherGroupManager GatherGroupManager;
    internal readonly LocationManager                LocationManager;
    internal readonly AlarmManager                   AlarmManager;
    internal readonly GatherWindowManager            GatherWindowManager;
    internal readonly AutoGatherListsManager         AutoGatherListsManager;
    internal readonly WindowSystem                   WindowSystem;
    internal readonly Interface                      Interface;
    internal readonly Executor                       Executor;
    internal readonly ContextMenu                    ContextMenu;
    internal readonly FishRecorder                   FishRecorder;

    internal readonly GatherBuddyIpc Ipc;
    //    internal readonly WotsitIpc Wotsit;

    public GatherBuddy(IDalamudPluginInterface pluginInterface)
    {
        try
        {
            Dalamud.Initialize(pluginInterface);
            ECommonsMain.Init(pluginInterface, this, Module.DalamudReflector);
            // 讓「呼叫了對方沒有的 IPC 方法」不再完全靜默。
            // 訂閱越早越好：事件只在 IPC **呼叫**當下才被查閱，在這裡訂閱就涵蓋往後所有呼叫。
            EzIpcFailureLog.Enable();
            ECommons.LanguageHelpers.Localization.Init("ChineseTraditional");
            Icons.Init(Dalamud.GameData, Dalamud.Textures);
            Log     = new Logger();
            Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "";
            Backup.CreateAutomaticBackup(Log, pluginInterface.ConfigDirectory, GatherBuddyBackupFiles());
            Config   = Configuration.Load();
            Language = Dalamud.ClientState.ClientLanguage;
            GameData = new GameData(Dalamud.GameData, Log, WorldData.WorldLocationsByNodeId, "fish_overrides.json");
            Time     = new SeTime();

            WaymarkManager = new WaymarkManager();

            WeatherManager         = new WeatherManager(GameData);
            UptimeManager          = new UptimeManager(GameData);
            FishLog                = new FishLog(Dalamud.SigScanner, Dalamud.GameData);
            EventFramework         = new EventFramework();
            CurrentBait            = new CurrentBait(Dalamud.SigScanner);
            CurrentWeather         = new CurrentWeather(Dalamud.SigScanner);
            TugType                = new SeTugType(Dalamud.SigScanner);
            Executor               = new Executor(this);
            ContextMenu            = new ContextMenu(this, Dalamud.ContextMenu, Executor);
            GatherGroupManager     = GatherGroup.GatherGroupManager.Load();
            LocationManager        = LocationManager.Load();
            AlarmManager           = AlarmManager.Load();
            AutoGatherListsManager = AutoGatherListsManager.Load();
            GatherWindowManager    = GatherWindowManager.Load(AlarmManager);
            AlarmManager.ForceEnable();

            FishRecorder = new FishRecorder(Dalamud.Interop);
            FishRecorder.Enable();
            AutoGather   = new AutoGather.AutoGather(this);
            WindowSystem = new WindowSystem(Name);
            Interface    = new Interface(this);
            WindowSystem.AddWindow(Interface);
            WindowSystem.AddWindow(new GatherWindow(this));
            WindowSystem.AddWindow(new FishTimerWindow(FishRecorder));
            WindowSystem.AddWindow(new SpearfishingHelper(GameData));
            Dalamud.PluginInterface.UiBuilder.Draw         += WindowSystem.Draw;
            Dalamud.PluginInterface.UiBuilder.OpenConfigUi += Interface.Toggle;
            Dalamud.PluginInterface.UiBuilder.OpenMainUi   += Interface.Toggle;

            Ipc = new GatherBuddyIpc(this);
            CheckForOGGB();

            // 建構子不在框架執行緒：指令與 Framework.Update 最後才接，之前任何一幀都讀不到還沒建好的 AutoGather／Ipc。
            InitializeCommands();
            Dalamud.Framework.Update += Update;
            //Wotsit = new WotsitIpc();
        }
        catch
        {
            ((IDisposable)this).Dispose();
            throw;
        }
    }

    private void CheckForOGGB()
    {
        var plugins = Dalamud.PluginInterface.InstalledPlugins;
        foreach (var plugin in plugins)
        {
            if (plugin.Name == "GatherBuddy" && plugin.IsLoaded)
            {
                Log.Error("First Party GatherBuddy detected. Please uninstall it to use this version.");
                Communicator.PrintError(
                    "[GatherBuddy Reborn] First Party GatherBuddy detected. Please uninstall it and restart your game to use this version.");
                break;
            }
        }
    }

    private bool _scanObjectsNow = true;
    private long _lastObjectsScanTick;

    private readonly RepeatedErrorThrottle _autoGatherErrors = new();

    private void Update(IFramework framework)
    {
        // 🔴 放這裡不放 DoAutoGather 裡面：那支有一連串 early return，會讓快照在很多狀態下停更。
        GatherBuddyIpc.PublishStateSnapshot();

        // 未登入／換區中不掃；換完的第一幀立刻掃一次，之後每 5 秒。
        // 刻意不照上游加「物件數變了就重掃」：Objects.Length 是物件表容量（常數），那條永遠不成立。
        if (!Dalamud.ClientState.IsLoggedIn || Plugin.Functions.BetweenAreas())
        {
            _scanObjectsNow = true;
        }
        else
        {
            var nowTick = Environment.TickCount64;
            if (_scanObjectsNow || nowTick - _lastObjectsScanTick >= 5000)
            {
                _scanObjectsNow      = false;
                _lastObjectsScanTick = nowTick;
                var objs = Svc.Objects.Where(o => o.ObjectKind == ObjectKind.GatheringPoint);
                foreach (var obj in objs)
                    WorldData.AddLocation(obj.BaseId, obj.Position);
            }
        }

        AutoGather.ResumeOffer.Tick();

        try
        {
            AutoGather.DoAutoGather();
        }
        catch (Exception e)
        {
            var verdict = _autoGatherErrors.Observe(RepeatedErrorThrottle.SignatureOf(e), Environment.TickCount64);
            if (verdict.Full)
                Log.Error($"Error while running auto gather: {e}");
            else if (verdict.RepeatCount > 0)
                Log.Error($"Error while running auto gather: 同一錯誤（{e.GetType().Name}: {e.Message}）又發生 {verdict.RepeatCount} 次，完整內容見第一次那行。");
            AutoGather.ShowUnhandledErrorStatus();
        }
    }

    void IDisposable.Dispose()
    {
        Dalamud.Framework.Update -= Update;
        FishRecorder?.Dispose();
        ContextMenu?.Dispose();
        UptimeManager?.Dispose();
        AutoGather?.Dispose();
        Ipc?.Dispose();
        //Wotsit?.Dispose();
        if (Interface != null)
            Dalamud.PluginInterface.UiBuilder.OpenConfigUi -= Interface.Toggle;
        if (WindowSystem != null)
            Dalamud.PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        Interface?.Dispose();
        WindowSystem?.RemoveAllWindows();
        DisposeCommands();
        Time?.Dispose();
        HttpClient?.Dispose();
        // 存檔在背景寫；卸載前等它寫完，否則最後一次改動可能沒落地新版本就已經讀檔。
        if (!ConfigFileSafety.Flush(TimeSpan.FromSeconds(5)))
            Log.Warning("Saving data files did not finish within 5 seconds while unloading; the last change may not have been written.");
        EzIpcFailureLog.Disable();
        ECommonsMain.Dispose();
    }

    // Collect all relevant files for GatherBuddy configuration
    private static IReadOnlyList<FileInfo> GatherBuddyBackupFiles()
    {
        var list = Directory.Exists(Dalamud.PluginInterface.GetPluginConfigDirectory())
            ? Dalamud.PluginInterface.ConfigDirectory.EnumerateFiles("*.*").ToList()
            : new List<FileInfo>();
        list.Add(Dalamud.PluginInterface.ConfigFile);
        return list;
    }
}
