using System.Runtime.Versioning;
using GalgameManager.WinApp.Base.Contracts;
using GalgameManager.WinApp.Base.Contracts.PluginUi;
using GalgameManager.WinApp.Base.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.PlaySessions.Services;
using PotatoVN.PlaySessions.Storage;
using PotatoVN.PlaySessions.UI;

#if !WINDOWS
[assembly: SupportedOSPlatform("windows10.0.19041.0")]
#endif

namespace PotatoVN.PlaySessions;

public sealed class Plugin : IPlugin, IPluginSetting
{
    public static readonly Guid PluginId = new("7e4b9c21-6f38-4d5a-9b14-8c2f1a6e3d90");
    public const string PluginDisplayName = "分段游玩记录";
    public const string PluginDescription = "记录每次游玩的起止时段，在游玩时长页以分段柱状图展示，支持悬停查看与补录编辑";

    private IPotatoVnApi? _hostApi;
    private PlaySessionStore _store = new();
    private PlaySessionTracker? _tracker;
    private PlayedTimePageEnhancer? _enhancer;

    public PluginInfo Info { get; } = new()
    {
        Id = PluginId,
        Name = PluginDisplayName,
        Description = PluginDescription
    };

    public Task InitializeAsync(IPotatoVnApi hostApi)
    {
        ArgumentNullException.ThrowIfNull(hostApi);
        _hostApi = hostApi;
        _store = new PlaySessionStore();

        _tracker = new PlaySessionTracker(hostApi, _store, SafeLog);
        _enhancer = new PlayedTimePageEnhancer(hostApi, _store, _tracker, SafeLog);

        _tracker.GameStopped += _ => _enhancer.NotifyPossibleWindowWake();
        _tracker.SessionStateChanged += gameUuid => _enhancer.NotifySessionStateChanged(gameUuid);

        _tracker.Start();
        _enhancer.Start();

        return Task.CompletedTask;
    }

    public FrameworkElement CreateSettingUi()
    {
        return SettingsPanelFactory.Create(_store, SafeLog);
    }

    public Task OnUninstallAsync(bool deleteData, Action<TimeSpan> extendWaitHandler, CancellationToken cts)
    {
        if (cts.IsCancellationRequested)
        {
            return Task.FromCanceled(cts);
        }

        _enhancer?.Stop();
        _tracker?.Stop(preserveActiveSessions: !deleteData);

        _store.CleanupOnUninstall(deleteData);

        return Task.CompletedTask;
    }

    private void SafeLog(InfoBarSeverity severity, string message)
    {
        try
        {
            _hostApi?.Log(severity, $"[{PluginDisplayName}] {message}");
        }
        catch
        {
            // Never throw from logging.
        }
    }
}
