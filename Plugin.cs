using System;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Game.Command;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

using AcrylicXIV.Graphics;
using AcrylicXIV.Localization;
using AcrylicXIV.Windows;

namespace AcrylicXIV;

public sealed class Plugin : IAsyncDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;

    private const string CommandName = "/acrylic";

    private readonly BackdropBlurRenderer renderer = new();
    private RenderPipelineInjector? injector;
    private RenderHooks? renderHooks;
    private RestBeaconAddon? restBeacon;

    public Configuration Configuration { get; private set; } = null!;
    internal UiCoveragePreview DebugUiCoveragePreview => renderer.DebugUiCoveragePreview;

    public readonly WindowSystem WindowSystem = new("AcrylicXIV");
    private ConfigWindow? configWindow;

    public Task LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        // Resolve the UI language before anything reads a localized string (Auto follows Dalamud's own setting).
        Loc.Apply(Configuration.Language);
        PluginInterface.LanguageChanged += OnDalamudLanguageChanged;

        configWindow = new ConfigWindow(this);
        WindowSystem.AddWindow(configWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = Loc.Get("CommandHelp"),
        });

        PluginInterface.UiBuilder.Draw += DrawUi;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleConfigUi;

        // All D3D work happens on the game render thread inside RenderHooks — never from the main thread.
        injector = new RenderPipelineInjector();
        restBeacon = new RestBeaconAddon(AddonLifecycle);
        Framework.Update += OnFrameworkUpdate;
        renderHooks = new RenderHooks(renderer, () => Configuration, injector, GameInterop, restBeacon, AddonLifecycle);

        if (renderHooks.RestBeaconReady)
            Log.Information("Deterministic pre-UI blur live. Blur is {State}.", Configuration.Enabled ? "ENABLED" : "disabled (opt in via /acrylic)");
        else
            Log.Warning("Native UI scene boundary unavailable on this client; Acrylic will remain inactive.");

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        PluginInterface.LanguageChanged -= OnDalamudLanguageChanged;
        PluginInterface.UiBuilder.Draw -= DrawUi;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleConfigUi;
        CommandManager.RemoveHandler(CommandName);
        Framework.Update -= OnFrameworkUpdate;

        // Native addon close and lifecycle unregistration must run before the first await, while Dalamud is
        // still calling DisposeAsync on the game thread. The render consumer stays alive until markers drain.
        var drain = renderHooks?.BeginDispose();
        restBeacon?.Dispose();
        if (drain != null)
            await drain.ConfigureAwait(false);
        renderHooks?.Dispose();
        injector?.Dispose();
        renderer.Dispose();

        WindowSystem.RemoveAllWindows();
        configWindow?.Dispose();
    }

    // "/acrylic" opens settings; "/acrylic on|off|toggle" flips the master switch without opening the window.
    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "on":
                SetEnabled(true);
                break;
            case "off":
                SetEnabled(false);
                break;
            case "toggle":
                SetEnabled(!Configuration.Enabled);
                break;
            case "diag":
                Configuration.DebugRenderPipeline = !Configuration.DebugRenderPipeline;
                Configuration.Save();
                ChatGui.Print($"Acrylic render diagnostics {(Configuration.DebugRenderPipeline ? "on" : "off")}");
                break;
            case "status":
                ChatGui.Print(renderHooks?.DiagnosticsSnapshot ?? "Acrylic render hooks unavailable.");
                ChatGui.Print(renderHooks?.BeaconHookState ?? "Acrylic REST beacon hooks unavailable.");
                break;
            default:
                ToggleConfigUi();
                break;
        }
    }

    private void SetEnabled(bool enabled)
    {
        Configuration.Enabled = enabled;
        Configuration.Save();
        ChatGui.Print(Loc.Get(enabled ? "CmdOn" : "CmdOff"));
    }

    private void DrawUi()
    {
        WindowSystem.Draw();
        renderer.DebugUiCoveragePreviewRequested = configWindow is
            { IsOpen: true, IsDebugTabSelected: true };
    }

    // When the user has the plugin language on Auto, follow Dalamud's UI language as it changes.
    private void OnDalamudLanguageChanged(string langCode)
    {
        if (Configuration.Language == PluginLanguage.Auto)
            Loc.Apply(PluginLanguage.Auto);
    }

    public void ToggleConfigUi() => configWindow?.Toggle();

    private void OnFrameworkUpdate(IFramework _)
        => restBeacon?.SetActive(Configuration.Enabled && renderHooks?.RestBeaconReady == true);
}
