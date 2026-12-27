using Dalamud.Game.Command;
using Dalamud.Game.Text;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

using NameSwap.Modules;
using NameSwap.Windows;

namespace NameSwap;

public sealed class Plugin : IDalamudPlugin
{
    public const string CommandName = "/nameswap";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IObjectTable objectTable;
    private readonly IPlayerState playerState;
    private readonly INamePlateGui namePlateGui;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;

    private readonly WindowSystem windowSystem = new("NameSwap");
    private readonly MainWindow mainWindow;

    private readonly NamePlateModule namePlateModule;
    private readonly AddonTextModule addonTextModule;
    private readonly TextReplaceModule textReplaceModule;

    public Configuration Configuration { get; }

    /// <summary>当前目标 / 焦点目标等（用于确认目标栏里显示的是否为自己）。</summary>
    public ITargetManager TargetManager { get; }

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IObjectTable objectTable,
        IPlayerState playerState,
        ITargetManager targetManager,
        INamePlateGui namePlateGui,
        IChatGui chatGui,
        IGameInteropProvider gameInterop,
        IAddonLifecycle addonLifecycle,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.objectTable = objectTable;
        this.playerState = playerState;
        this.TargetManager = targetManager;
        this.namePlateGui = namePlateGui;
        this.chatGui = chatGui;
        this.log = log;

        this.Configuration = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (this.Configuration.SanitizeRetainerNameData())
        {
            pluginInterface.SavePluginConfig(this.Configuration);
        }

        this.Version = pluginInterface.Manifest.AssemblyVersion.ToString();

        // Honorific 只改头顶称号、不改玩家名字，暂时不会冲突，检测逻辑先收起不调用。
        this.namePlateModule = new NamePlateModule(
            objectTable,
            namePlateGui,
            log,
            this.GetEffectiveNamePlateDisplayName,
            this.GetBruteReplacement,
            () => this.Configuration.GetMode(this.LocalContentId) == ReplaceMode.AllText,
            () =>
            {
                var config = this.Configuration;
                return config.GetMode(this.LocalContentId) == ReplaceMode.AllText
                    ? config.BruteHideCompanyTag
                    : config.NamePlateHideCompanyTag;
            },
            this.GetRetainerNamePlateOverride);
        var textRestoreRegistry = new TextRestoreRegistry();
        this.addonTextModule = new AddonTextModule(addonLifecycle, objectTable, log, this, textRestoreRegistry);
        this.textReplaceModule = new TextReplaceModule(
            gameInterop,
            log,
            this.GetBruteReplacement,
            this.GetNormalRetainerTextPairs,
            this.GetNormalUnknownWindowProbePairs,
            this.addonTextModule.MarkUnknownAddonDirty,
            textRestoreRegistry);

        this.mainWindow = new MainWindow(this);
        this.windowSystem.AddWindow(this.mainWindow);

        this.commandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "打开或关闭 NameSwap 设置窗口",
        });

        this.pluginInterface.UiBuilder.Draw += this.windowSystem.Draw;
        this.pluginInterface.UiBuilder.OpenMainUi += this.OpenMainWindow;
        this.pluginInterface.UiBuilder.OpenConfigUi += this.OpenMainWindow;

        this.RefreshNamePlate();

        this.log.Information("NameSwap 已加载。");
    }

    public string Name => "NameSwap";

    /// <summary>当前插件版本号，用于窗口左上角显示。</summary>
    public string Version { get; }

    public string CurrentCharacterName => this.objectTable.LocalPlayer?.Name.TextValue ?? string.Empty;

    /// <summary>本地玩家的全局唯一内容 ID（ContentId，跨服务器唯一，改名不变）。</summary>
    public ulong LocalContentId => this.playerState.ContentId;

    private const long RetainerNamesCacheTtlMs = 100;
    private bool retainerNamesCacheValid;
    private ulong retainerNamesCacheContentId;
    private long retainerNamesCacheTick;
    private IReadOnlyList<string> retainerNamesCache = [];

    /// <summary>
    /// 当前角色自己的雇员名：优先读游戏当前内存（RetainerManager 已就绪且数据确认属于当前角色时），
    /// 读到后按角色 ContentId 写入配置缓存；否则退回当前角色自己的缓存名字。
    /// 不同角色互不混用；切换角色后若内存里残留上一角色的数据（RetainerId 签名与别的角色相同），直接忽略。
    /// 结果按 ContentId 做 100ms 缓存，避免每帧多个窗口/名牌/设置界面重复扫描 RetainerManager 与分配字符串。
    /// </summary>
    public IReadOnlyList<string> GetOwnRetainerNames()
    {
        var contentId = this.playerState.ContentId;
        if (contentId == 0)
        {
            this.retainerNamesCacheValid = false;
            return [];
        }

        var now = Environment.TickCount64;
        if (this.retainerNamesCacheValid &&
            this.retainerNamesCacheContentId == contentId &&
            now - this.retainerNamesCacheTick < RetainerNamesCacheTtlMs)
        {
            return this.retainerNamesCache;
        }

        var names = this.RefreshOwnRetainerNames(contentId);
        this.retainerNamesCacheValid = true;
        this.retainerNamesCacheContentId = contentId;
        this.retainerNamesCacheTick = now;
        this.retainerNamesCache = names;
        return names;
    }

    private IReadOnlyList<string> RefreshOwnRetainerNames(ulong contentId)
    {
        var key = contentId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var config = this.Configuration;
        var cache = config.KnownRetainerNamesByContentId;
        var changed = false;

        // 旧版全局缓存迁移到当前角色名下（仅一次）。
        if (config.KnownRetainerNames.Count > 0)
        {
            if (!cache.ContainsKey(key))
            {
                cache[key] = [.. config.KnownRetainerNames];
            }

            config.KnownRetainerNames.Clear();
            changed = true;
        }

        if (config.RetainerCustomNames.Count > 0)
        {
            if (!config.RetainerCustomNamesByContentId.ContainsKey(key))
            {
                config.RetainerCustomNamesByContentId[key] = new Dictionary<string, string>(config.RetainerCustomNames);
            }

            config.RetainerCustomNames.Clear();
            changed = true;
        }

        var (ready, live) = AddonTextModule.ReadLiveRetainers();
        if (ready)
        {
            var signature = string.Join(",", live.Select(r => r.Id));
            var isStaleFromOtherCharacter = signature.Length > 0 &&
                config.RetainerSignatureByContentId.Any(kv => kv.Key != key && kv.Value == signature);

            if (!isStaleFromOtherCharacter)
            {
                config.RetainerSignatureByContentId[key] = signature;

                var liveNames = live.Select(r => r.Name).ToList();
                if (!cache.TryGetValue(key, out var cachedNames) || !liveNames.SequenceEqual(cachedNames, StringComparer.Ordinal))
                {
                    cache[key] = liveNames;
                    changed = true;
                }

                if (changed)
                {
                    this.pluginInterface.SavePluginConfig(config);
                }

                return liveNames;
            }
        }

        if (changed)
        {
            this.pluginInterface.SavePluginConfig(config);
        }

        return cache.TryGetValue(key, out var saved) ? saved : [];
    }

    /// <summary>
    /// 当前角色名字与雇员名是否都已就绪：角色已登录且有名字，且当前角色至少成功读取过一次雇员数据
    /// （没有雇员的角色读到 0 个也算已读取）。
    /// </summary>
    public bool IsCurrentCharacterDataReady()
    {
        var contentId = this.playerState.ContentId;
        if (contentId == 0 || string.IsNullOrEmpty(this.CurrentCharacterName))
        {
            return false;
        }

        _ = this.GetOwnRetainerNames();

        var key = contentId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return this.Configuration.KnownRetainerNamesByContentId.ContainsKey(key);
    }

    private ulong screenTextUnreadyNoticeSentFor;

    /// <summary>屏幕中央提示因未获取到当前角色数据被拦截时，向聊天栏发送一次通知（同一角色只提示一次，直到就绪后重置）。</summary>
    public void NotifyScreenTextUnready(ulong contentId)
    {
        if (!this.Configuration.ScreenTextUnreadyNoticeEnabled || contentId == 0 ||
            this.screenTextUnreadyNoticeSentFor == contentId)
        {
            return;
        }

        this.screenTextUnreadyNoticeSentFor = contentId;

        var chatType = (XivChatType)this.Configuration.ScreenTextUnreadyNoticeChatType;
        if (!Enum.IsDefined(chatType))
        {
            chatType = XivChatType.Echo;
        }

        try
        {
            this.chatGui.Print(new XivChatEntry
            {
                Type = chatType,
                Message = "NameSwap：尚未获取到当前角色的雇员名，屏幕中央提示（黑底黄字）已暂时屏蔽，获取到雇员名后自动恢复。请打开一次雇员列表或与雇员铃互动。如不需要该提示可在插件设置中关闭。",
            });
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 发送聊天栏提示失败。");
        }
    }

    /// <summary>当前角色数据已就绪，重置该角色的未就绪通知状态。</summary>
    public void ClearScreenTextUnreadyNotice(ulong contentId)
    {
        if (this.screenTextUnreadyNoticeSentFor == contentId)
        {
            this.screenTextUnreadyNoticeSentFor = 0;
        }
    }

    public void SaveAndRefresh()
    {
        this.pluginInterface.SavePluginConfig(this.Configuration);
        this.bruteReplacementCacheValid = false;
        this.textReplaceModule.InvalidateNormalRetainerCache();
        this.addonTextModule.InvalidateUnknownAddonCache();
        this.RefreshNamePlate();
    }

    private void RefreshNamePlate()
    {
        this.namePlateModule.RequestRedraw();
    }

    /// <summary>
    /// 一般模式下，雇员相关窗口（窗口名包含 Retainer）的文本替换对：自己雇员名 -> 雇员显示名，
    /// 以及本地玩家名 -> 全局显示名（金币管理等窗口会同时显示两者）。
    /// 全文本模式或雇员列表功能关闭时返回空（不做替换）。
    /// </summary>
    private IReadOnlyList<(string Target, string Replacement)> GetNormalRetainerTextPairs()
    {
        var config = this.Configuration;
        var contentId = this.LocalContentId;
        if (config.GetMode(contentId) != ReplaceMode.Normal || !config.RetainerList.Enabled)
        {
            return [];
        }

        var pairs = new List<(string Target, string Replacement)>(this.GetNormalRetainerOnlyTextPairs());

        var realPlayerName = this.CurrentCharacterName;
        var playerDisplayName = (config.DisplayName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(realPlayerName) &&
            playerDisplayName.Length > 0 &&
            !string.Equals(realPlayerName, playerDisplayName, StringComparison.Ordinal))
        {
            pairs.Add((realPlayerName, playerDisplayName));
        }

        return pairs;
    }

    /// <summary>一般模式下只有自己雇员名的替换对（不含本地玩家名），用于未分类窗口兜底检测是否值得扫描。</summary>
    private IReadOnlyList<(string Target, string Replacement)> GetNormalRetainerOnlyTextPairs()
    {
        var config = this.Configuration;
        var contentId = this.LocalContentId;
        if (config.GetMode(contentId) != ReplaceMode.Normal || !config.RetainerList.Enabled)
        {
            return [];
        }

        var pairs = new List<(string Target, string Replacement)>();
        foreach (var retainerName in this.GetOwnRetainerNames())
        {
            var replacement = config.ResolveRetainerName(retainerName, contentId);
            if (replacement != null)
            {
                pairs.Add((retainerName, replacement));
            }
        }

        return pairs;
    }

    /// <summary>
    /// 一般模式下未分类窗口（兜底扫描）的探测用替换对：自己雇员名（「雇员列表」开启时）
    /// 与本地玩家名（「其他窗口」开启时，按该位置的生效名解析）。
    /// 文本钩子写入内容命中其中任一目标时才把窗口标记为脏，让下一次 PreDraw 扫描替换。
    /// </summary>
    private IReadOnlyList<(string Target, string Replacement)> GetNormalUnknownWindowProbePairs()
    {
        var config = this.Configuration;
        var contentId = this.LocalContentId;
        if (config.GetMode(contentId) != ReplaceMode.Normal)
        {
            return [];
        }

        var pairs = new List<(string Target, string Replacement)>(this.GetNormalRetainerOnlyTextPairs());
        if (!config.OtherWindows.Enabled)
        {
            return pairs;
        }

        var realPlayerName = this.CurrentCharacterName;
        var otherDisplayName = config.OtherWindows.ResolveName(config.DisplayName);
        if (!string.IsNullOrEmpty(realPlayerName) &&
            otherDisplayName != null &&
            !string.Equals(realPlayerName, otherDisplayName, StringComparison.Ordinal))
        {
            pairs.Add((realPlayerName, otherDisplayName));
        }

        return pairs;
    }

    /// <summary>
    /// 一般模式下自己雇员头顶名牌的覆盖结果：
    /// IsOwnRetainer=false 表示不是当前角色自己的雇员（不处理）；
    /// 是自己雇员时，Hide=true 表示隐藏名字；否则 DisplayName 为要显示的名字（null 表示保持/恢复真实名）。
    /// </summary>
    private (bool IsOwnRetainer, string? DisplayName, bool Hide) GetRetainerNamePlateOverride(string currentName)
    {
        var config = this.Configuration;
        var contentId = this.LocalContentId;
        if (contentId == 0 || string.IsNullOrEmpty(currentName) ||
            config.GetMode(contentId) != ReplaceMode.Normal)
        {
            return (false, null, false);
        }

        var ownNames = this.GetOwnRetainerNames();
        var matchedName = string.Empty;
        foreach (var ownName in ownNames)
        {
            if (string.Equals(ownName.Trim(), currentName.Trim(), StringComparison.Ordinal))
            {
                matchedName = ownName;
                break;
            }
        }

        if (matchedName.Length == 0)
        {
            return (false, null, false);
        }

        if (config.RetainerHideNamePlate)
        {
            return (true, null, true);
        }

        if (!config.RetainerList.Enabled)
        {
            return (true, null, false);
        }

        var displayName = config.ResolveRetainerName(matchedName, contentId);
        return (true, displayName, false);
    }

    private const long BruteReplacementCacheTtlMs = 100;

    private bool bruteReplacementCacheValid;
    private ulong bruteReplacementCacheContentId;
    private long bruteReplacementCacheTick;
    private (string RealName, string DisplayName)? bruteReplacementCache;

    /// <summary>
    /// 全文本模式（粗暴替换）下用于全游戏文本与所有名牌的（真实名 → 粗暴模式显示名）替换对；
    /// 非全文本模式、显示名为空或与真名相同时返回 null（不替换）。
    /// 结果按当前角色 ContentId 与 100ms 有效期缓存，配置修改时由 SaveAndRefresh 立即失效，
    /// 避免文本钩子/名牌事件每次调用都读取角色名与配置。
    /// </summary>
    private (string RealName, string DisplayName)? GetBruteReplacement()
    {
        var contentId = this.LocalContentId;
        var now = Environment.TickCount64;
        if (this.bruteReplacementCacheValid &&
            this.bruteReplacementCacheContentId == contentId &&
            now - this.bruteReplacementCacheTick < BruteReplacementCacheTtlMs)
        {
            return this.bruteReplacementCache;
        }

        if (this.Configuration.GetMode(contentId) != ReplaceMode.AllText)
        {
            this.bruteReplacementCacheValid = true;
            this.bruteReplacementCacheContentId = contentId;
            this.bruteReplacementCacheTick = now;
            this.bruteReplacementCache = null;
            return null;
        }

        var realName = this.objectTable.LocalPlayer?.Name.TextValue ?? string.Empty;
        if (string.IsNullOrEmpty(realName))
        {
            // 角色名尚未就绪时不缓存空结果，等名字可用后立即重算。
            return null;
        }

        var displayName = (this.Configuration.BruteDisplayName ?? string.Empty).Trim();
        (string RealName, string DisplayName)? result =
            displayName.Length == 0 || string.Equals(displayName, realName, StringComparison.Ordinal)
                ? null
                : (realName, displayName);

        this.bruteReplacementCacheValid = true;
        this.bruteReplacementCacheContentId = contentId;
        this.bruteReplacementCacheTick = now;
        this.bruteReplacementCache = result;
        return result;
    }

    /// <summary>头顶名牌最终显示名；返回 null 表示不替换（关闭 / 留空 / 与真名相同）。</summary>
    private string? GetEffectiveNamePlateDisplayName()
    {
        var surface = this.Configuration.NamePlate;
        if (!surface.Enabled)
        {
            return null;
        }

        var name = surface.ResolveName(this.Configuration.DisplayName);
        if (name == null)
        {
            return null;
        }

        var realName = this.objectTable.LocalPlayer?.Name.TextValue;
        if (name == realName)
        {
            return null;
        }

        return name;
    }

    private void OpenMainWindow()
    {
        this.mainWindow.IsOpen = true;
    }

    private void OnCommand(string command, string args)
    {
        this.mainWindow.Toggle();
    }

    public void Dispose()
    {
        this.pluginInterface.UiBuilder.Draw -= this.windowSystem.Draw;
        this.pluginInterface.UiBuilder.OpenMainUi -= this.OpenMainWindow;
        this.pluginInterface.UiBuilder.OpenConfigUi -= this.OpenMainWindow;

        this.commandManager.RemoveHandler(CommandName);

        this.namePlateModule.Dispose();

        // 先卸载 SetText Hook，再恢复被修改过的界面文本，避免恢复写回的真实名被 Hook 再次替换。
        this.textReplaceModule.Dispose();
        this.addonTextModule.Dispose();

        this.windowSystem.RemoveAllWindows();
    }
}
