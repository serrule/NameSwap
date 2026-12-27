using System.Buffers;
using System.Text;

using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace NameSwap.Modules;

/// <summary>
/// 冒险者铭牌、小队列表、雇员列表、屏幕中央黑底黄字提示（ScreenText）：
/// 在窗口每帧绘制前（PreDraw）修改文本节点，游戏写入文本到绘制之间没有时间差，不会出现真实名闪烁。
/// 除 ScreenText 外只替换「节点整段文本 == 目标名字」的节点，包含但不等于的名字（如「亚拉戈阿贝贝」）不会被改。
/// ScreenText 是整句文本，只替换句中作为独立名字出现的整名（前接非名字字符或「雇员」等前缀词、后不接 ASCII 字母数字），
/// 所以「亚拉戈阿贝贝」里的「阿贝贝」不会被替换。
/// </summary>
internal sealed unsafe class AddonTextModule : IDisposable
{
    private const string PartyListAddon = "_PartyList";
    private const string RetainerListAddon = "RetainerList";
    private const string ScreenTextAddon = "ScreenText";
    private const string TargetInfoAddon = "_TargetInfo";
    private const string TargetInfoMainTargetAddon = "_TargetInfoMainTarget";
    private const string FocusTargetInfoAddon = "_FocusTargetInfo";
    private const string CharacterAddon = "Character";
    private const string CharacterInspectAddon = "CharacterInspect";
    private const string TalkAddon = "Talk";
    private const string TalkSubtitleAddon = "TalkSubtitle";
    private const string BattleTalkAddon = "_BattleTalk";

    // 目标栏 / 焦点目标栏名字节点（参考社区插件与游戏 UI 结构）。
    // _TargetInfo 不拆分时目标名节点 16；_TargetInfoMainTarget 拆分目标信息时目标名节点 10；
    // 两者的「目标的目标」名字节点都是 7；_FocusTargetInfo 焦点目标名节点 10。
    private const uint TargetInfoNameNodeId = 16;
    private const uint TargetInfoMainTargetNameNodeId = 10;
    private const uint TargetOfTargetNodeId = 7;
    private const uint FocusTargetNameNodeId = 10;

    // 冒险者铭牌：查看他人/自己是 CharaCard，查看自己的铭牌会直接进入编辑界面，可能使用独立的编辑 addon 名，全部按冒险者铭牌处理。
    private static readonly string[] AdventurePlateAddons =
    [
        "CharaCard",
        "CharaCardEdit",
        "CharaCardEditMenu",
        "CharaCardProfileSetting",
        "CharaCardDesignSetting",
        "AdventurerPlate",
    ];

    private static readonly string[] RegisteredAddons =
    [
        .. AdventurePlateAddons,
        PartyListAddon,
        RetainerListAddon,
        ScreenTextAddon,
        TargetInfoAddon,
        TargetInfoMainTargetAddon,
        FocusTargetInfoAddon,
        CharacterAddon,
        TalkAddon,
        TalkSubtitleAddon,
        BattleTalkAddon,
    ];

    // 句内替换时允许直接贴在名字前面的系统提示前缀词（如「雇员阿贝贝结束了探险」），UTF-8 字节形式。
    private static readonly byte[][] AllowedNamePrefixesUtf8 =
    [
        .. new[] { "雇员", "玩家", "角色", "队员", "队友", "好友", "部队" }.Select(Encoding.UTF8.GetBytes),
    ];

    private const long DiagLogIntervalMs = 3000;

    // 未分类窗口兜底扫描的追踪上限，避免异常情况下字典无限增长。
    private const int MaxTrackedUnknownAddons = 512;

    private readonly IAddonLifecycle addonLifecycle;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private readonly Plugin plugin;
    private readonly TextRestoreRegistry restoreRegistry;
    private readonly Dictionary<string, long> lastDiagLog = new();

    // 已扫描过的未分类窗口（指针 -> addon 名），以及被文本钩子/PostShow 标记为内容变化的未分类窗口。
    // 只有首次出现或内容变化的未分类窗口才在 PreDraw 扫描一次，不再每帧全量扫描所有窗口节点树。
    private readonly Dictionary<nint, string> scannedUnknownAddons = new();
    private readonly HashSet<nint> dirtyUnknownAddons = new();

    // 小队列表本地玩家名字节点的前缀/后缀（等级文字、等级同步图标等原始字节），按 addon 指针记录。
    private readonly Dictionary<nint, PartyNameDecoration> partyNameDecorations = new();

    private readonly record struct PartyNameDecoration(nint Node, byte[] Prefix, byte[] Suffix, byte[] Display);

    // 文本节点遍历复用缓冲区，避免每帧扫描窗口时重复创建 List / HashSet。
    private readonly List<nint> textNodeScanBuffer = new();
    private readonly HashSet<nint> visitedUldBuffer = new();
    private readonly HashSet<nint> visitedNodeBuffer = new();

    public AddonTextModule(
        IAddonLifecycle addonLifecycle,
        IObjectTable objectTable,
        IPluginLog log,
        Plugin plugin,
        TextRestoreRegistry restoreRegistry)
    {
        this.addonLifecycle = addonLifecycle;
        this.objectTable = objectTable;
        this.log = log;
        this.plugin = plugin;
        this.restoreRegistry = restoreRegistry;

        foreach (var addonName in RegisteredAddons)
        {
            this.addonLifecycle.RegisterListener(AddonEvent.PreDraw, addonName, this.OnPreDraw);
        }

        // 额外监听所有窗口的 PreDraw：用于覆盖 Character 窗口的「个人信息」等子界面（addon 名以 Character 开头）
        // 与 PvP 结算面板（addon 名随版本可能不同，按关键字匹配），这些名称无法在编译期完全确定。
        this.addonLifecycle.RegisterListener(AddonEvent.PreDraw, this.OnAnyAddonPreDraw);

        // 未分类窗口的兜底扫描按需触发：窗口显示时标记一次（首帧扫描），窗口关闭时清掉追踪记录。
        // 之后的文本内容变化由 TextReplaceModule 的 SetText 钩子标记为脏，再重新扫描。
        this.addonLifecycle.RegisterListener(AddonEvent.PostShow, this.OnAnyAddonPostShow);
        this.addonLifecycle.RegisterListener(AddonEvent.PreFinalize, this.OnAnyAddonPreFinalize);
    }

    /// <summary>
    /// 判断窗口是否属于「未按名字分类的兜底窗口」：排除已注册窗口、雇员相关窗口、Character 子窗口、PvP 结算面板与聊天栏。
    /// 与 OnAnyAddonPreDraw 中的兜底分支判断顺序保持一致。
    /// </summary>
    private static bool IsUnknownFallbackAddon(string addonName)
    {
        if (string.IsNullOrEmpty(addonName))
        {
            return false;
        }

        if (addonName.StartsWith("ChatLog", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(addonName, RetainerListAddon, StringComparison.Ordinal) &&
            addonName.Contains("Retainer", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (addonName.Length > CharacterAddon.Length &&
            addonName.StartsWith(CharacterAddon, StringComparison.Ordinal) &&
            !string.Equals(addonName, CharacterInspectAddon, StringComparison.Ordinal))
        {
            return false;
        }

        if (IsPvPResultAddon(addonName))
        {
            return false;
        }

        return Array.IndexOf(RegisteredAddons, addonName) < 0;
    }

    /// <summary>
    /// 由文本钩子在游戏向某个窗口写入文本时调用：未分类窗口且写入内容含自己雇员名时标记为脏，
    /// 让它在下一次 PreDraw 重新扫描并替换（只在有目标内容变化时才扫描，平时不扫）。
    /// </summary>
    internal void MarkUnknownAddonDirty(nint addon, string addonName)
    {
        if (addon == 0 || !IsUnknownFallbackAddon(addonName))
        {
            return;
        }

        if (this.dirtyUnknownAddons.Count >= MaxTrackedUnknownAddons)
        {
            this.dirtyUnknownAddons.Clear();
        }

        this.dirtyUnknownAddons.Add(addon);
    }

    /// <summary>配置变化后清空未分类窗口的追踪记录，让仍打开的未分类窗口在下一次 PreDraw 重新扫描一次。</summary>
    internal void InvalidateUnknownAddonCache()
    {
        this.scannedUnknownAddons.Clear();
        this.dirtyUnknownAddons.Clear();
    }

    private void OnAnyAddonPostShow(AddonEvent type, AddonArgs args)
    {
        try
        {
            var addonName = args.AddonName;
            if (!IsUnknownFallbackAddon(addonName))
            {
                return;
            }

            var addon = args.GetAddonPointer<AtkUnitBase>();
            if (addon == null)
            {
                return;
            }

            this.MarkUnknownAddonDirty((nint)addon, addonName);
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 未分类窗口标记异常。");
        }
    }

    private void OnAnyAddonPreFinalize(AddonEvent type, AddonArgs args)
    {
        try
        {
            var addon = args.GetAddonPointer<AtkUnitBase>();
            if (addon == null)
            {
                return;
            }

            var addonPtr = (nint)addon;
            this.scannedUnknownAddons.Remove(addonPtr);
            this.dirtyUnknownAddons.Remove(addonPtr);
            this.partyNameDecorations.Remove(addonPtr);
            this.restoreRegistry.RemoveAddon(addonPtr);
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 未分类窗口清理异常。");
        }
    }

    private void OnAnyAddonPreDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            var addonName = args.AddonName;
            if (string.IsNullOrEmpty(addonName))
            {
                return;
            }

            var config = this.plugin.Configuration;

            // 全文本模式由 TextReplaceModule / NamePlateModule 统一做全局粗暴替换，
            // 这里不跑各位置的精细逻辑（包括雇员相关替换与屏幕中央提示拦截/提示，全文本模式暂时不管雇员）。
            if (config.GetMode(this.plugin.LocalContentId) == ReplaceMode.AllText)
            {
                return;
            }

            // 雇员相关的其他窗口（雇员指令菜单、雇员装备/状态、出售记录、金币管理等）：
            // 按 addon 名关键字匹配，替换其中出现的雇员名与本地玩家名字；RetainerList 走自身注册的精细处理。
            if (!string.Equals(addonName, RetainerListAddon, StringComparison.Ordinal) &&
                addonName.Contains("Retainer", StringComparison.OrdinalIgnoreCase))
            {
                this.HandleRetainerWindow(addonName, args, config);
                return;
            }

            // Character 开头的子窗口（例如个人信息页）统一按「角色窗口」处理；CharacterInspect 是查看他人，不处理。
            if (addonName.Length > CharacterAddon.Length &&
                addonName.StartsWith(CharacterAddon, StringComparison.Ordinal) &&
                !string.Equals(addonName, CharacterInspectAddon, StringComparison.Ordinal))
            {
                this.HandleSingleNameSurface(addonName, args, config.CharacterWindow);
                return;
            }

            if (IsPvPResultAddon(addonName))
            {
                this.HandleSingleNameSurface(addonName, args, config.PvPResult);
                return;
            }

            // 兜底：未按名字分类的窗口（例如与雇员铃互动时弹出的通用选择菜单、公寓选择房间的所有者列表），
            // 只有当窗口文本里确实含有自己的雇员名或自己名字（「其他窗口」开关）时才替换，避免动到无关窗口。
            // 不再每帧全量扫描所有未分类窗口的节点树：只在窗口首次出现、配置变化后重新打开追踪、
            // 或文本钩子/PostShow 标记该窗口内容变化后扫描一次。
            if (Array.IndexOf(RegisteredAddons, addonName) < 0)
            {
                if (!config.RetainerList.Enabled && !config.OtherWindows.Enabled)
                {
                    return;
                }

                var addon = args.GetAddonPointer<AtkUnitBase>();
                if (addon == null)
                {
                    return;
                }

                var addonPtr = (nint)addon;
                var isNew = !this.scannedUnknownAddons.TryGetValue(addonPtr, out var seenName) ||
                            !string.Equals(seenName, addonName, StringComparison.Ordinal);
                var isDirty = this.dirtyUnknownAddons.Remove(addonPtr);
                if (!isNew && !isDirty)
                {
                    return;
                }

                if (this.scannedUnknownAddons.Count >= MaxTrackedUnknownAddons)
                {
                    this.scannedUnknownAddons.Clear();
                }

                this.scannedUnknownAddons[addonPtr] = addonName;
                this.TryHandleUnknownRetainerAddon(addonName, addon, config);
            }
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 扩展窗口文本替换异常。");
        }
    }

    /// <summary>
    /// 兜底处理名字里不带 Retainer 关键字、但文本中出现了自己雇员名或自己名字的窗口
    /// （例如雇员铃互动菜单里的「有什么指示？……（雇员名）」、公寓选择房间的所有者列表）：
    /// 先快速确认窗口文本确实包含目标名字子串，再做整名边界替换，并记录一次窗口名便于排查。
    /// 雇员名归属「雇员列表」开关；仅出现自己名字时归属「其他窗口」开关。
    /// </summary>
    private void TryHandleUnknownRetainerAddon(string addonName, AtkUnitBase* addon, Configuration config)
    {
        // 聊天栏消息（ChatLog / ChatLogPanel_*）含游戏 UI 控制/格式载荷，且聊天栏替换属于单独的未实现功能，兜底扫描必须跳过。
        if (addonName.StartsWith("ChatLog", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var contentId = this.plugin.LocalContentId;
        var pairs = config.RetainerList.Enabled ? this.BuildRetainerPairs(config, contentId) : [];
        var localPlayer = this.objectTable.LocalPlayer;
        var realPlayerName = localPlayer?.Name.TextValue ?? string.Empty;

        if (pairs.Count > 0 && AddonContainsAnyTarget(addon, pairs))
        {
            // 雇员相关窗口里同时出现的本地玩家名字也替换为一般模式全局显示名。
            var playerDisplayName = (config.DisplayName ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(realPlayerName) &&
                playerDisplayName.Length > 0 &&
                !string.Equals(realPlayerName, playerDisplayName, StringComparison.Ordinal))
            {
                pairs.Add((realPlayerName, playerDisplayName));
            }
        }
        else
        {
            // 其他未分类窗口（如公寓选择房间的所有者列表）：按「其他窗口」生效名替换独立出现的自己名字。
            if (!config.OtherWindows.Enabled || string.IsNullOrEmpty(realPlayerName))
            {
                return;
            }

            var otherDisplayName = config.OtherWindows.ResolveName(config.DisplayName);
            if (otherDisplayName == null || string.Equals(realPlayerName, otherDisplayName, StringComparison.Ordinal))
            {
                return;
            }

            pairs = [(realPlayerName, otherDisplayName)];
            if (!AddonContainsAnyTarget(addon, pairs))
            {
                return;
            }
        }

        var (scanned, sample, replaced) = this.ReplaceInAddonSentence(
            addonName,
            addon,
            pairs,
            this.IsDiagLogDue(addonName));
        if (replaced > 0)
        {
            this.LogDiag(addonName, scanned, replaced, sample);
        }
        else if (scanned > 0)
        {
            // 文本里明明含目标名字却没替换成功：记录诊断（短行分条输出）。
            this.LogDiag(addonName, scanned, 0, sample);
        }
    }

    private bool AddonContainsAnyTarget(AtkUnitBase* addon, IReadOnlyList<(string Target, string Replacement)> pairs)
    {
        var encoded = new List<byte[]>(pairs.Count);
        foreach (var (target, _) in pairs)
        {
            if (!string.IsNullOrEmpty(target))
            {
                encoded.Add(Encoding.UTF8.GetBytes(target));
            }
        }

        if (encoded.Count == 0)
        {
            return false;
        }

        foreach (var nodePtr in this.EnumerateTextNodes(addon))
        {
            var bytes = GetNodeTextBytes((AtkTextNode*)nodePtr);
            if (bytes.IsEmpty)
            {
                continue;
            }

            foreach (var target in encoded)
            {
                if (bytes.IndexOf(target) >= 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>PvP 对战结束后的战绩结算面板（纷争前线 72 人 / 水晶冲突 5v5 等），addon 名按常见关键字匹配。</summary>
    private static bool IsPvPResultAddon(string addonName)
    {
        return addonName.Contains("PvP", StringComparison.OrdinalIgnoreCase) ||
               addonName.Contains("Scoreboard", StringComparison.OrdinalIgnoreCase) ||
               addonName.Contains("ScoreBoard", StringComparison.OrdinalIgnoreCase) ||
               addonName.Contains("MatchResult", StringComparison.OrdinalIgnoreCase) ||
               addonName.Contains("BattleResult", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 雇员相关的其他窗口（雇员指令菜单、雇员装备/状态、出售记录、金币管理等）：
    /// 替换窗口里出现的自己雇员名与本地玩家名字（金币管理会同时显示玩家名与雇员名）。
    /// </summary>
    private void HandleRetainerWindow(string addonName, AddonArgs args, Configuration config)
    {
        if (!config.RetainerList.Enabled)
        {
            return;
        }

        var addon = args.GetAddonPointer<AtkUnitBase>();
        if (addon == null)
        {
            return;
        }

        var contentId = this.plugin.LocalContentId;
        var pairs = this.BuildRetainerPairs(config, contentId);

        var localPlayer = this.objectTable.LocalPlayer;
        var realPlayerName = localPlayer?.Name.TextValue ?? string.Empty;
        var playerDisplayName = (config.DisplayName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(realPlayerName) &&
            playerDisplayName.Length > 0 &&
            !string.Equals(realPlayerName, playerDisplayName, StringComparison.Ordinal))
        {
            pairs.Add((realPlayerName, playerDisplayName));
        }

        if (pairs.Count > 0)
        {
            this.ReplaceAndLogSentence(addonName, addon, pairs);
        }
    }

    private List<(string Target, string Replacement)> BuildRetainerPairs(Configuration config, ulong contentId)
    {
        var pairs = new List<(string Target, string Replacement)>();
        foreach (var retainerName in this.plugin.GetOwnRetainerNames())
        {
            var replacement = config.ResolveRetainerName(retainerName, contentId);
            if (replacement != null)
            {
                pairs.Add((retainerName, replacement));
            }
        }

        return pairs;
    }

    /// <summary>某个窗口内按整名边界替换本地玩家真实名（用于角色窗口及其子窗口、PvP 结算面板）。</summary>
    private void HandleSingleNameSurface(string addonName, AddonArgs args, SurfaceSettings surface)
    {
        if (!surface.Enabled)
        {
            return;
        }

        var addon = args.GetAddonPointer<AtkUnitBase>();
        if (addon == null)
        {
            return;
        }

        var localPlayer = this.objectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return;
        }

        var realName = localPlayer.Name.TextValue;
        if (string.IsNullOrEmpty(realName))
        {
            return;
        }

        var displayName = surface.ResolveName(this.plugin.Configuration.DisplayName);
        if (displayName == null || string.Equals(realName, displayName, StringComparison.Ordinal))
        {
            return;
        }

        var (scanned, sample, replaced) = this.ReplaceInAddonSentence(
            addonName,
            addon,
            [(realName, displayName)],
            this.IsDiagLogDue(addonName));
        if (replaced > 0)
        {
            this.LogDiag(addonName, scanned, replaced, sample);
        }
    }

    private void OnPreDraw(AddonEvent type, AddonArgs args)
    {
        try
        {
            var addonName = args.AddonName;
            var config = this.plugin.Configuration;

            // 小队列表单独处理：名字节点由游戏写入后不会每帧重写，所以每帧都要按当前配置主动覆盖或恢复，
            // 不能只在节点文本等于真名时才替换（否则在插件窗口里改显示名/关闭开关后会停在旧名字）。
            // 放在全文本模式早退之前，保证两种模式切换时也能即时刷新。
            if (addonName == PartyListAddon)
            {
                this.HandlePartyList(addonName, args, config);
                return;
            }

            var contentId = this.plugin.LocalContentId;
            var mode = config.GetMode(contentId);

            // 对话 / 剧情演出文本：对话框（Talk）、过场字幕（TalkSubtitle）与战斗对话（_BattleTalk）里可能直接写出玩家名字。
            // 放在全文本模式早退之前：一般模式按各自位置设置做整名边界替换；
            // 全文本模式若 SetText 钩子没有覆盖到也会在这里按粗暴子串规则补替换（已替换时不再命中）。
            if (addonName == TalkAddon || addonName == TalkSubtitleAddon || addonName == BattleTalkAddon)
            {
                this.HandleDialogueAddon(addonName, args, config, mode);
                return;
            }

            // 全文本模式由 TextReplaceModule / NamePlateModule 统一做全局粗暴替换，
            // 这里不跑各位置的精细逻辑（包括雇员相关替换与屏幕中央提示拦截/提示，全文本模式暂时不管雇员）。
            if (mode == ReplaceMode.AllText)
            {
                return;
            }

            // 目标栏 / 拆分目标信息栏：同一个 addon 里同时有「目标」和「目标的目标」两个名字节点，
            // 分别按各自的开关、各自的生效名处理；只在对应位置确实是自己时替换。
            if (addonName == TargetInfoAddon || addonName == TargetInfoMainTargetAddon)
            {
                this.HandleTargetInfoAddon(addonName, args);
                return;
            }

            SurfaceSettings? surface;
            var isRetainerList = false;
            var isScreenText = false;
            var isFocusTarget = false;
            var isCharacter = false;

            if (Array.IndexOf(AdventurePlateAddons, addonName) >= 0)
            {
                surface = config.AdventurePlate;
            }
            else
            {
                switch (addonName)
                {
                    case RetainerListAddon:
                        surface = config.RetainerList;
                        isRetainerList = true;
                        break;
                    case ScreenTextAddon:
                        surface = config.ScreenText;
                        isScreenText = true;
                        break;
                    case FocusTargetInfoAddon:
                        surface = config.FocusTarget;
                        isFocusTarget = true;
                        break;
                    case CharacterAddon:
                        surface = config.CharacterWindow;
                        isCharacter = true;
                        break;
                    default:
                        return;
                }
            }

            if (!surface.Enabled)
            {
                return;
            }

            var addon = args.GetAddonPointer<AtkUnitBase>();
            if (addon == null)
            {
                return;
            }

            var localPlayer = this.objectTable.LocalPlayer;
            var realName = localPlayer?.Name.TextValue ?? string.Empty;

            // 屏幕中央提示：开启「未就绪时完全拦截」且当前角色名字与当前角色雇员名还没读取到时，
            // 整条提示不绘制（PreventOriginal），避免在已知雇员名之前把真实雇员名露出来。
            if (isScreenText)
            {
                if (config.BlockScreenTextUntilReady && !this.plugin.IsCurrentCharacterDataReady())
                {
                    this.plugin.NotifyScreenTextUnready(this.plugin.LocalContentId);
                    args.PreventOriginal();
                    return;
                }

                if (config.BlockScreenTextUntilReady)
                {
                    this.plugin.ClearScreenTextUnreadyNotice(this.plugin.LocalContentId);
                }
            }
            else if (localPlayer == null)
            {
                return;
            }

            if (isRetainerList)
            {
                // 雇员相关目标：真实雇员名 -> 最终显示名（按雇员命名方式解析，按当前角色 ContentId 取映射）。
                var retainerPairs = this.BuildRetainerPairs(config, contentId);
                if (retainerPairs.Count > 0)
                {
                    // 用整名边界句内替换：既覆盖单独成节点的名字，也覆盖带状态后缀或括号的写法（如「(土豆雷)」）。
                    this.ReplaceAndLogRetainerList(addonName, addon, retainerPairs);
                }

                return;
            }

            var displayName = surface.ResolveName(config.DisplayName);
            if (displayName == null)
            {
                return;
            }

            if (isScreenText)
            {
                var pairs = new List<(string Target, string Replacement)>();
                if (!string.IsNullOrEmpty(realName) && !string.Equals(realName, displayName, StringComparison.Ordinal))
                {
                    pairs.Add((realName, displayName));
                }

                foreach (var retainerName in this.plugin.GetOwnRetainerNames())
                {
                    var replacement = config.ResolveRetainerName(retainerName, contentId) ?? displayName;
                    if (!string.Equals(retainerName, replacement, StringComparison.Ordinal))
                    {
                        pairs.Add((retainerName, replacement));
                    }
                }

                if (pairs.Count > 0)
                {
                    this.ReplaceAndLogSentence(addonName, addon, pairs);
                }

                return;
            }

            if (string.IsNullOrEmpty(realName) || string.Equals(realName, displayName, StringComparison.Ordinal))
            {
                return;
            }

            if (isFocusTarget)
            {
                var focusTarget = this.plugin.TargetManager.FocusTarget;
                if (focusTarget == null || localPlayer == null || focusTarget.Address != localPlayer.Address)
                {
                    return;
                }

                var (focusScanned, focusSample, focusReplaced) =
                    ReplaceInTextNodeById(addonName, addon, FocusTargetNameNodeId, [(realName, displayName)]);
                if (focusReplaced > 0)
                {
                    this.LogDiag(addonName, focusScanned, focusReplaced, focusSample);
                }

                return;
            }

            // 角色窗口（Character）：名字节点可能带称号/部队标签等，按整名边界在窗口文本里替换独立出现的自己名字。
            if (isCharacter)
            {
                var (charScanned, charSample, charReplaced) = this.ReplaceInAddonSentence(
                    addonName,
                    addon,
                    [(realName, displayName)],
                    this.IsDiagLogDue(addonName));
                if (charReplaced > 0)
                {
                    this.LogDiag(addonName, charScanned, charReplaced, charSample);
                }

                return;
            }
            var (_, _, replacedByScan) = this.ReplaceInAddonExact(addonName, addon, [(realName, displayName)], collectSamples: false);
            this.LogDiag(addonName, 0, replacedByScan, string.Empty);
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] UI 文本替换异常。");
        }
    }

    /// <summary>
    /// 处理对话 / 剧情演出文本窗口（Talk、TalkSubtitle、_BattleTalk）：脚本句子里直接写出玩家名字的情况。
    /// Talk 使用「NPC 对话文本」位置设置；TalkSubtitle（过场字幕）与 _BattleTalk（战斗对话）使用「剧情字幕与战斗对话」位置设置。
    /// 一般模式做整名边界字节级替换；全文本模式按全文本显示名做子串字节级替换（兜底 SetText 钩子未覆盖的情况）。
    /// </summary>
    private void HandleDialogueAddon(string addonName, AddonArgs args, Configuration config, ReplaceMode mode)
    {
        var addon = args.GetAddonPointer<AtkUnitBase>();
        if (addon == null)
        {
            return;
        }

        var localPlayer = this.objectTable.LocalPlayer;
        var realName = localPlayer?.Name.TextValue ?? string.Empty;
        if (localPlayer == null || string.IsNullOrEmpty(realName))
        {
            return;
        }

        if (mode == ReplaceMode.AllText)
        {
            var bruteDisplayName = (config.BruteDisplayName ?? string.Empty).Trim();
            if (bruteDisplayName.Length == 0 || string.Equals(bruteDisplayName, realName, StringComparison.Ordinal))
            {
                return;
            }

            var (bruteScanned, bruteSample, bruteReplaced) = this.ReplaceInAddonAllText(
                addonName,
                addon,
                realName,
                bruteDisplayName,
                this.IsDiagLogDue(addonName));
            if (bruteReplaced > 0)
            {
                this.LogDiag(addonName, bruteScanned, bruteReplaced, bruteSample);
            }

            return;
        }

        var surface = addonName == TalkAddon ? config.NpcDialogue : config.StoryText;
        if (!surface.Enabled)
        {
            return;
        }

        var displayName = surface.ResolveName(config.DisplayName);
        if (displayName == null || string.Equals(displayName, realName, StringComparison.Ordinal))
        {
            return;
        }

        var (scanned, sample, replaced) = this.ReplaceInAddonSentence(
            addonName,
            addon,
            [(realName, displayName)],
            this.IsDiagLogDue(addonName));
        if (replaced > 0)
        {
            this.LogDiag(addonName, scanned, replaced, sample);
        }
    }

    /// <summary>
    /// 全文本模式兜底：把窗口文本节点里的真实名按 UTF-8 字节做子串全部替换（保留其余字节含载荷），返回带 0 结尾的新字节；未命中返回 null。
    /// </summary>
    private (int Scanned, string Sample, int Replaced) ReplaceInAddonAllText(
        string addonName,
        AtkUnitBase* addon,
        string target,
        string replacement,
        bool collectSamples)
    {
        var targetBytes = Encoding.UTF8.GetBytes(target);
        if (targetBytes.Length == 0)
        {
            return (0, string.Empty, 0);
        }

        var replacementBytes = Encoding.UTF8.GetBytes(replacement);
        var scanned = 0;
        var replaced = 0;
        List<string>? sampleTexts = null;

        foreach (var nodePtr in this.EnumerateTextNodes(addon))
        {
            var textNode = (AtkTextNode*)nodePtr;
            scanned++;
            var bytes = GetNodeTextBytes(textNode);
            if (bytes.IsEmpty)
            {
                continue;
            }

            if (collectSamples)
            {
                sampleTexts ??= new List<string>(12);
                if (sampleTexts.Count < 12)
                {
                    var textLength = Encoding.UTF8.GetString(bytes).Length;
                    sampleTexts.Add($"「{BuildPreview(bytes)}」({textLength})");
                }
            }

            var replacedBytes = ReplaceAllBytes(bytes, targetBytes, replacementBytes);
            if (replacedBytes == null)
            {
                continue;
            }

            var originalBytes = bytes.ToArray();
            textNode->SetText(replacedBytes.AsSpan());
            this.restoreRegistry.Record((nint)addon, addonName, nodePtr, originalBytes, GetNodeTextBytes(textNode));
            replaced++;
        }

        return (scanned, sampleTexts != null ? string.Join(" | ", sampleTexts) : string.Empty, replaced);
    }

    private static byte[]? ReplaceAllBytes(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> search,
        ReadOnlySpan<byte> replacement)
    {
        if (search.IsEmpty || source.IndexOf(search) < 0)
        {
            return null;
        }

        var writer = new ArrayBufferWriter<byte>(source.Length + replacement.Length + 1);
        var index = 0;
        while (true)
        {
            var found = source[index..].IndexOf(search);
            if (found < 0)
            {
                writer.Write(source[index..]);
                break;
            }

            var matchStart = index + found;
            writer.Write(source[index..matchStart]);
            writer.Write(replacement);
            index = matchStart + search.Length;
        }

        writer.Write(new byte[] { 0 });
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 处理目标栏（_TargetInfo / _TargetInfoMainTarget）：「目标」与「目标的目标」两个位置分别有独立开关与名字。
    /// 只在目标/目标的目标确实是自己（按对象地址或目标 ID 判断）时才替换，避免把不同服同名玩家误改。
    /// </summary>
    private void HandleTargetInfoAddon(string addonName, AddonArgs args)
    {
        var config = this.plugin.Configuration;
        if (!config.Target.Enabled && !config.TargetOfTarget.Enabled)
        {
            return;
        }

        var addon = args.GetAddonPointer<AtkUnitBase>();
        if (addon == null)
        {
            return;
        }

        var localPlayer = this.objectTable.LocalPlayer;
        var realName = localPlayer?.Name.TextValue ?? string.Empty;
        if (localPlayer == null || string.IsNullOrEmpty(realName))
        {
            return;
        }

        var targetObj = this.plugin.TargetManager.Target;
        if (targetObj == null)
        {
            return;
        }

        var isTargetSelf = targetObj.Address == localPlayer.Address;
        var isTargetOfTargetSelf = isTargetSelf || targetObj.TargetObjectId == localPlayer.GameObjectId;

        if (config.Target.Enabled && isTargetSelf)
        {
            var displayName = config.Target.ResolveName(config.DisplayName);
            if (displayName != null && !string.Equals(realName, displayName, StringComparison.Ordinal))
            {
                var nodeId = addonName == TargetInfoMainTargetAddon
                    ? TargetInfoMainTargetNameNodeId
                    : TargetInfoNameNodeId;
                var (scanned, sample, replaced) = ReplaceInTextNodeById(addonName, addon, nodeId, [(realName, displayName)]);
                if (replaced > 0)
                {
                    this.LogDiag(addonName, scanned, replaced, sample);
                }
            }
        }

        if (config.TargetOfTarget.Enabled && isTargetOfTargetSelf)
        {
            var displayName = config.TargetOfTarget.ResolveName(config.DisplayName);
            if (displayName != null && !string.Equals(realName, displayName, StringComparison.Ordinal))
            {
                var (scanned, sample, replaced) = ReplaceInTextNodeById(addonName, addon, TargetOfTargetNodeId, [(realName, displayName)]);
                if (replaced > 0)
                {
                    this.LogDiag(addonName, scanned, replaced, sample);
                }
            }
        }
    }

    private void ReplaceAndLogExact(string addonName, AtkUnitBase* addon, IReadOnlyList<(string Target, string Replacement)> pairs)
    {
        var (scanned, sample, replaced) = this.ReplaceInAddonExact(addonName, addon, pairs, this.IsDiagLogDue(addonName));
        this.LogDiag(addonName, scanned, replaced, sample);
    }

    private void ReplaceAndLogSentence(string addonName, AtkUnitBase* addon, IReadOnlyList<(string Target, string Replacement)> pairs)
    {
        var (scanned, sample, replaced) = this.ReplaceInAddonSentence(addonName, addon, pairs, this.IsDiagLogDue(addonName));
        this.LogDiag(addonName, scanned, replaced, sample);
    }

    /// <summary>雇员列表每帧替换。未命中不再刷诊断：SetText Hook 通常已在写入时替换，PreDraw 扫不到真名属正常。</summary>
    private void ReplaceAndLogRetainerList(
        string addonName,
        AtkUnitBase* addon,
        IReadOnlyList<(string Target, string Replacement)> pairs)
    {
        var (scanned, _, replaced) = this.ReplaceInAddonSentence(addonName, addon, pairs, collectSamples: false);
        if (replaced > 0)
        {
            this.LogDiag(addonName, scanned, replaced, string.Empty);
        }
    }

    /// <summary>当前 addon 的诊断日志是否已过节流窗口（用于决定是否值得收集节点样本，避免每帧拼字符串）。</summary>
    private bool IsDiagLogDue(string addonName)
    {
        var now = Environment.TickCount64;
        return !this.lastDiagLog.TryGetValue(addonName, out var last) || now - last >= DiagLogIntervalMs;
    }

    private void LogDiag(string addonName, int scanned, int replaced, string sample)
    {
        var now = Environment.TickCount64;
        if (this.lastDiagLog.TryGetValue(addonName, out var last) && now - last < DiagLogIntervalMs)
        {
            return;
        }

        this.lastDiagLog[addonName] = now;

        if (replaced > 0)
        {
            this.log.Information($"[NameSwap] {addonName}：已替换 {replaced} 个文本节点。");
            return;
        }

        if (scanned <= 0)
        {
            return;
        }

        this.log.Information($"[NameSwap][诊断] {addonName}：未命中，共 {scanned} 个文本节点。");
        if (!string.IsNullOrEmpty(sample))
        {
            this.LogDiagLines(addonName, "节点", sample.Split(" | ", StringSplitOptions.RemoveEmptyEntries));
        }
    }

    /// <summary>xllog 不自动换行，把诊断内容按分隔项拆成多条较短日志，避免一行过长被截断。</summary>
    private void LogDiagLines(string addonName, string label, IEnumerable<string> items)
    {
        const int MaxLineLength = 90;
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            if (sb.Length > 0 && sb.Length + item.Length + 3 > MaxLineLength)
            {
                this.log.Information($"[NameSwap][诊断] {addonName}：{label} {sb}");
                sb.Clear();
            }

            if (sb.Length > 0)
            {
                sb.Append(" | ");
            }

            sb.Append(item);
        }

        if (sb.Length > 0)
        {
            this.log.Information($"[NameSwap][诊断] {addonName}：{label} {sb}");
        }
    }

    /// <summary>
    /// 小队列表每帧刷新本地玩家那一行的名字节点：
    /// 用 ContentId（跨服唯一、改名不变）在 AgentHUD 队伍数据里找到自己的成员项及其 UI 行号 Index，
    /// 只改 AddonPartyList 对应行；不按名字盲扫，避免不同服务器同名玩家的行被误改。
    /// 节点文本与目标不同就立刻改写（支持在插件窗口里实时改显示名），不需要替换时恢复真实名。
    /// </summary>
    private void HandlePartyList(string addonName, AddonArgs args, Configuration config)
    {
        var contentId = this.plugin.LocalContentId;
        if (contentId == 0)
        {
            return;
        }

        var addon = args.GetAddonPointer<AtkUnitBase>();
        if (addon == null)
        {
            return;
        }

        var localPlayer = this.objectTable.LocalPlayer;
        var realName = localPlayer?.Name.TextValue ?? string.Empty;
        if (localPlayer == null || string.IsNullOrEmpty(realName))
        {
            return;
        }

        var mode = config.GetMode(contentId);
        string targetName;
        if (mode == ReplaceMode.AllText)
        {
            var brute = (config.BruteDisplayName ?? string.Empty).Trim();
            targetName = brute.Length > 0 && !string.Equals(brute, realName, StringComparison.Ordinal)
                ? brute
                : realName;
        }
        else if (config.PartyList.Enabled)
        {
            var displayName = config.PartyList.ResolveName(config.DisplayName);
            targetName = displayName != null && !string.Equals(displayName, realName, StringComparison.Ordinal)
                ? displayName
                : realName;
        }
        else
        {
            targetName = realName;
        }

        var diagnostic = FindOwnPartyNameNode((AddonPartyList*)addon, contentId, realName, out var nameNode);
        if (nameNode == null)
        {
            this.LogDiag(addonName, 1, 0, diagnostic);
            return;
        }

        // 名字节点里除了角色名还带有等级文字、等级同步图标等原始字节（前缀/后缀）。
        // 必须按字节保留这些装饰，只替换中间的名字片段；否则会像旧版一样把等级/同步标志一起抹掉。
        var addonPtr = (nint)addon;
        var nodePtr = (nint)nameNode;
        var currentBytes = TextRestoreRegistry.TrimTrailingNull(GetNodeTextBytes(nameNode));
        if (currentBytes.IsEmpty)
        {
            return;
        }

        var realNameBytes = Encoding.UTF8.GetBytes(realName);
        var targetNameBytes = string.Equals(targetName, realName, StringComparison.Ordinal)
            ? realNameBytes
            : Encoding.UTF8.GetBytes(targetName);

        var stored = this.partyNameDecorations.TryGetValue(addonPtr, out var cached) && cached.Node == nodePtr
            ? cached
            : (PartyNameDecoration?)null;

        byte[] prefix;
        byte[] suffix;
        if (stored is { } decoration && MatchesDecoration(currentBytes, decoration.Prefix, decoration.Display, decoration.Suffix))
        {
            // 节点当前就是我们上次写入的内容：沿用已记录的装饰字节，只按需更新名字。
            if (decoration.Display.AsSpan().SequenceEqual(targetNameBytes))
            {
                return;
            }

            prefix = decoration.Prefix;
            suffix = decoration.Suffix;
        }
        else
        {
            // 优先匹配更长的那个名字，避免显示名包含真实名（或反之）时把名字片段切错：
            // 游戏原文只有真实名，我们写入的内容里只有目标显示名。
            var realFirst = realNameBytes.Length >= targetNameBytes.Length;
            var primary = realFirst ? realNameBytes : targetNameBytes;
            var secondary = realFirst ? targetNameBytes : realNameBytes;
            int foundStart;
            var foundLength = 0;
            if (TryFindNameToken(currentBytes, primary, out foundStart))
            {
                foundLength = primary.Length;
            }
            else if (!primary.AsSpan().SequenceEqual(secondary) && TryFindNameToken(currentBytes, secondary, out foundStart))
            {
                foundLength = secondary.Length;
            }

            if (foundLength > 0)
            {
                prefix = currentBytes[..foundStart].ToArray();
                suffix = currentBytes[(foundStart + foundLength)..].ToArray();
            }
            else if (stored is { } fallback)
            {
                // 节点被改写成无法识别的新格式时，沿用旧装饰尽力保留原有显示效果。
                prefix = fallback.Prefix;
                suffix = fallback.Suffix;
            }
            else
            {
                return;
            }
        }

        this.partyNameDecorations[addonPtr] = new PartyNameDecoration(nodePtr, prefix, suffix, targetNameBytes.ToArray());

        var expected = ConcatBytes(prefix, targetNameBytes, suffix);
        if (currentBytes.SequenceEqual(expected))
        {
            return;
        }

        var originalFull = ConcatBytes(prefix, realNameBytes, suffix);
        if (mode == ReplaceMode.AllText)
        {
            // 写入带装饰的真实名，交给 TextReplaceModule 的 SetText Hook 统一做全文本替换，
            // 避免显示名本身含真实名时被 Hook 二次替换；Hook 会记录这次改写供卸载恢复。
            nameNode->SetText(originalFull.AsSpan());
        }
        else
        {
            nameNode->SetText(expected.AsSpan());
            this.restoreRegistry.Record(addonPtr, addonName, nodePtr, originalFull, GetNodeTextBytes(nameNode));
        }

        this.LogDiag(addonName, 1, 1, string.Empty);
    }

    /// <summary>
    /// 定位本地玩家在小队列表里的名字节点：
    /// 优先用 AgentHUD.PartyMembers 里 ContentId 相同的成员项，取其 UI 行号 Index 作为 AddonPartyList 行号。
    /// HUD 匹配不到时，退而只在恰好一行名字节点整段文本等于真实名时使用该行（多行同名不猜）。
    /// </summary>
    private static string FindOwnPartyNameNode(
        AddonPartyList* partyList,
        ulong localContentId,
        string realName,
        out AtkTextNode* nameNode)
    {
        nameNode = null;

        var hud = AgentHUD.Instance();
        if (hud != null)
        {
            for (var i = 0; i < 10; i++)
            {
                var member = hud->PartyMembers[i];
                if (member.ContentId != localContentId)
                {
                    continue;
                }

                var index = member.Index;
                if (index >= 8)
                {
                    return $"ContentId 命中 hudIndex={i} | Index={index} 超出范围";
                }

                nameNode = partyList->PartyMembers[index].Name;
                if (nameNode == null)
                {
                    return $"ContentId 命中 hudIndex={i} | Index={index} | 该行 Name 节点为空";
                }

                return string.Empty;
            }
        }

        var matchedRow = -1;
        AtkTextNode* matchedNode = null;
        var firstPreview = string.Empty;
        var realNameBytes = Encoding.UTF8.GetBytes(realName);
        for (var i = 0; i < 8; i++)
        {
            var node = partyList->PartyMembers[i].Name;
            if (node == null)
            {
                continue;
            }

            var text = GetNodeText(node).Trim();
            if (firstPreview.Length == 0 && text.Length > 0)
            {
                firstPreview = text.Length > 20 ? text[..20] + "…" : text;
            }

            var nodeBytes = TextRestoreRegistry.TrimTrailingNull(GetNodeTextBytes(node));
            if (!TryFindNameToken(nodeBytes, realNameBytes, out _))
            {
                continue;
            }

            if (matchedRow >= 0)
            {
                return $"HUD 未匹配 ContentId 且小队内有多行同名 | 真名={realName}";
            }

            matchedRow = i;
            matchedNode = node;
        }

        if (matchedNode != null)
        {
            nameNode = matchedNode;
            return string.Empty;
        }

        return $"HUD 未匹配 ContentId | 无整行文本等于真名的行 | 首行={firstPreview} | 真名={realName}";
    }

    /// <summary>
    /// 从 RetainerManager 读取当前内存中已加载的雇员（RetainerId + 名字）。
    /// Ready=false 表示游戏尚未拉取雇员数据（或未登录）；Ready=true 且列表为空表示确实没有雇员。
    /// </summary>
    internal static (bool Ready, List<(ulong Id, string Name)> Retainers) ReadLiveRetainers()
    {
        var list = new List<(ulong Id, string Name)>();
        var retainerManager = RetainerManager.Instance();
        if (retainerManager == null || !retainerManager->IsReady)
        {
            return (false, list);
        }

        var count = retainerManager->GetRetainerCount();
        for (uint i = 0; i < count; i++)
        {
            var retainer = retainerManager->GetRetainerBySortedIndex(i);
            if (retainer == null)
            {
                continue;
            }

            // Retainer.Name 是 32 字节定长缓冲区，名字结尾 0 之后可能残留旧数据；
            // 必须先截到第一个 0，不能把整段缓冲区都解码进名字（否则会带上不可见脏字符导致匹配失败）。
            var nameBytes = retainer->Name;
            var terminator = nameBytes.IndexOf((byte)0);
            if (terminator >= 0)
            {
                nameBytes = nameBytes[..terminator];
            }

            var name = Encoding.UTF8.GetString(nameBytes).Trim();
            if (!string.IsNullOrEmpty(name))
            {
                list.Add((retainer->RetainerId, name));
            }
        }

        return (true, list);
    }

    private static string GetNodeText(AtkTextNode* textNode)
    {
        var text = textNode->GetText().ToString();
        if (text.Length == 0)
        {
            text = textNode->NodeText.ToString();
        }

        return text.TrimEnd('\0');
    }

    /// <summary>
    /// 读取节点原始 UTF-8 字节（不经过 string 解码再编码，避免游戏文本里的控制/格式载荷或非法字节被替换成 U+FFFD 写回）。
    /// </summary>
    private static ReadOnlySpan<byte> GetNodeTextBytes(AtkTextNode* textNode)
    {
        var textPtr = textNode->GetText();
        if (textPtr.Value != null)
        {
            var span = textPtr.AsSpan();
            if (!span.IsEmpty)
            {
                return span;
            }
        }

        return textNode->NodeText.AsSpan();
    }

    private static string BuildPreview(ReadOnlySpan<byte> bytes)
    {
        const int MaxChars = 30;
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Length > MaxChars)
        {
            text = text[..MaxChars] + "…";
        }

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            sb.Append(char.IsControl(c) ? '.' : c);
        }

        return sb.ToString();
    }

    private static List<(byte[] Target, byte[] Replacement)> EncodePairs(
        IReadOnlyList<(string Target, string Replacement)> pairs)
    {
        var encoded = new List<(byte[] Target, byte[] Replacement)>(pairs.Count);
        foreach (var (target, replacement) in pairs)
        {
            if (string.IsNullOrEmpty(target))
            {
                continue;
            }

            encoded.Add((Encoding.UTF8.GetBytes(target), Encoding.UTF8.GetBytes(replacement ?? string.Empty)));
        }

        encoded.Sort((a, b) => b.Target.Length.CompareTo(a.Target.Length));
        return encoded;
    }

    /// <summary>
    /// 在原始字节中按整名边界替换（保留其余字节原样，包括控制/格式载荷），返回带 0 结尾的新字节；未命中返回 null。
    /// </summary>
    private static byte[]? ReplaceBytesInSentence(
        ReadOnlySpan<byte> source,
        List<(byte[] Target, byte[] Replacement)> ordered)
    {
        ArrayBufferWriter<byte>? writer = null;
        var lastCopied = 0;
        var index = 0;

        while (index < source.Length)
        {
            if ((source[index] & 0xC0) == 0x80)
            {
                index++;
                continue;
            }

            (byte[] Target, byte[] Replacement)? matched = null;
            foreach (var pair in ordered)
            {
                var length = pair.Target.Length;
                if (length == 0 || index + length > source.Length)
                {
                    continue;
                }

                if (!source.Slice(index, length).SequenceEqual(pair.Target) ||
                    !IsLeftBoundaryOk(source, index) ||
                    !IsRightBoundaryOk(source, index + length))
                {
                    continue;
                }

                matched = pair;
                break;
            }

            if (matched != null)
            {
                writer ??= new ArrayBufferWriter<byte>(source.Length + 16);
                writer.Write(source[lastCopied..index]);
                writer.Write(matched.Value.Replacement);
                index += matched.Value.Target.Length;
                lastCopied = index;
            }
            else
            {
                index++;
            }
        }

        if (writer == null)
        {
            return null;
        }

        writer.Write(source[lastCopied..]);
        var result = new byte[writer.WrittenCount + 1];
        writer.WrittenSpan.CopyTo(result);
        return result;
    }

    /// <summary>名字左边必须是开头、非文字字符，或系统提示里常见的名字前缀词（如「雇员」）。</summary>
    private static bool IsLeftBoundaryOk(ReadOnlySpan<byte> source, int index)
    {
        if (index <= 0)
        {
            return true;
        }

        foreach (var prefix in AllowedNamePrefixesUtf8)
        {
            if (index >= prefix.Length && source[(index - prefix.Length)..index].SequenceEqual(prefix))
            {
                return true;
            }
        }

        var start = index - 1;
        while (start > 0 && index - start < 4 && (source[start] & 0xC0) == 0x80)
        {
            start--;
        }

        var status = Rune.DecodeFromUtf8(source[start..index], out var rune, out _);
        if (status != OperationStatus.Done)
        {
            return true;
        }

        return !Rune.IsLetterOrDigit(rune) && rune.Value != '_' && rune.Value != '\'';
    }

    /// <summary>名字右边不能紧跟 ASCII 字母、数字或下划线（中文句子后面常直接跟动词/助词，不拦截中日韩字符）。</summary>
    private static bool IsRightBoundaryOk(ReadOnlySpan<byte> source, int endIndex)
    {
        if (endIndex >= source.Length)
        {
            return true;
        }

        var next = source[endIndex];
        if (next < 0x80 &&
            ((next >= (byte)'A' && next <= (byte)'Z') ||
             (next >= (byte)'a' && next <= (byte)'z') ||
             (next >= (byte)'0' && next <= (byte)'9') ||
             next == (byte)'_'))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 在原始字节里查找完整的名字片段（要求前后都是 UTF-8 字符边界，不破坏多字节字符），从后往前找。
    /// 用于小队列表名字节点里还带有等级/同步图标等前后缀装饰的情况；这里不按 ASCII 字母数字边界限制，
    /// 因为装饰可能是 SeString 载荷字节，载荷数据字节本身可能就是任意 ASCII 值。
    /// </summary>
    private static bool TryFindNameToken(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> token, out int index)
    {
        index = -1;
        if (token.IsEmpty || bytes.Length < token.Length)
        {
            return false;
        }

        var searchEnd = bytes.Length;
        while (searchEnd >= token.Length)
        {
            var found = bytes[..searchEnd].LastIndexOf(token);
            if (found < 0)
            {
                return false;
            }

            if (IsUtf8CharBoundary(bytes, found) && IsUtf8CharBoundary(bytes, found + token.Length))
            {
                index = found;
                return true;
            }

            searchEnd = found + token.Length - 1;
        }

        return false;
    }

    private static bool IsUtf8CharBoundary(ReadOnlySpan<byte> bytes, int index)
    {
        if (index <= 0 || index >= bytes.Length)
        {
            return true;
        }

        return (bytes[index] & 0xC0) != 0x80;
    }

    /// <summary>判断节点当前字节是否正好等于「前缀 + 上次写入的显示名 + 后缀」。</summary>
    private static bool MatchesDecoration(ReadOnlySpan<byte> current, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> display, ReadOnlySpan<byte> suffix)
    {
        if (current.Length != prefix.Length + display.Length + suffix.Length)
        {
            return false;
        }

        return current[..prefix.Length].SequenceEqual(prefix) &&
               current.Slice(prefix.Length, display.Length).SequenceEqual(display) &&
               current[(prefix.Length + display.Length)..].SequenceEqual(suffix);
    }

    private static byte[] ConcatBytes(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> middle, ReadOnlySpan<byte> suffix)
    {
        var result = new byte[prefix.Length + middle.Length + suffix.Length];
        prefix.CopyTo(result);
        middle.CopyTo(result.AsSpan(prefix.Length));
        suffix.CopyTo(result.AsSpan(prefix.Length + middle.Length));
        return result;
    }

    /// <summary>
    /// 只处理指定节点 ID 的名字文本节点；节点文本可能带部队标签等额外内容，
    /// 因此用整名边界替换自己名字（独立出现的整名才换，「亚拉戈阿贝贝」这类更长名字不会动）。
    /// </summary>
    private (int Scanned, string Sample, int Replaced) ReplaceInTextNodeById(
        string addonName,
        AtkUnitBase* addon,
        uint nodeId,
        IReadOnlyList<(string Target, string Replacement)> pairs)
    {
        var textNode = addon->GetTextNodeById(nodeId);
        if (textNode == null)
        {
            return (0, string.Empty, 0);
        }

        var bytes = GetNodeTextBytes(textNode);
        if (bytes.IsEmpty)
        {
            return (0, string.Empty, 0);
        }

        var ordered = EncodePairs(pairs);
        var replacedBytes = ReplaceBytesInSentence(bytes, ordered);
        if (replacedBytes == null)
        {
            return (1, string.Empty, 0);
        }

        var originalBytes = bytes.ToArray();
        textNode->SetText(replacedBytes.AsSpan());
        this.restoreRegistry.Record((nint)addon, addonName, (nint)textNode, originalBytes, GetNodeTextBytes(textNode));
        return (1, string.Empty, 1);
    }

    /// <summary>整段文本与目标名完全相等时替换（用于名字单独成节点的窗口）。</summary>
    private (int Scanned, string Sample, int Replaced) ReplaceInAddonExact(
        string addonName,
        AtkUnitBase* addon,
        IReadOnlyList<(string Target, string Replacement)> pairs,
        bool collectSamples)
    {
        var scanned = 0;
        var replaced = 0;
        List<string>? sampleTexts = null;

        foreach (var nodePtr in this.EnumerateTextNodes(addon))
        {
            var textNode = (AtkTextNode*)nodePtr;
            scanned++;
            var text = GetNodeText(textNode);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (collectSamples)
            {
                sampleTexts ??= new List<string>(12);
                if (sampleTexts.Count < 12)
                {
                    var trimmed = text.Length > 30 ? text[..30] + "…" : text;
                    sampleTexts.Add(trimmed);
                }
            }

            var trimmedText = text.Trim();
            string? newText = null;
            foreach (var (target, replacement) in pairs)
            {
                if (string.Equals(trimmedText, target, StringComparison.Ordinal))
                {
                    newText = replacement;
                    break;
                }
            }

            if (newText == null)
            {
                continue;
            }

            var originalBytes = GetNodeTextBytes(textNode).ToArray();
            textNode->SetText(newText);
            this.restoreRegistry.Record((nint)addon, addonName, nodePtr, originalBytes, GetNodeTextBytes(textNode));
            replaced++;
        }

        return (scanned, sampleTexts != null ? string.Join(" | ", sampleTexts) : string.Empty, replaced);
    }

    /// <summary>整句文本中只替换作为独立名字出现的整名（用于 ScreenText 系统提示、雇员相关窗口等），UTF-8 字节级替换保留载荷。</summary>
    private (int Scanned, string Sample, int Replaced) ReplaceInAddonSentence(
        string addonName,
        AtkUnitBase* addon,
        IReadOnlyList<(string Target, string Replacement)> pairs,
        bool collectSamples)
    {
        var scanned = 0;
        var replaced = 0;
        List<string>? sampleTexts = null;
        var ordered = EncodePairs(pairs);

        foreach (var nodePtr in this.EnumerateTextNodes(addon))
        {
            var textNode = (AtkTextNode*)nodePtr;
            scanned++;
            var bytes = GetNodeTextBytes(textNode);
            if (bytes.IsEmpty)
            {
                continue;
            }

            if (collectSamples)
            {
                sampleTexts ??= new List<string>(12);
                if (sampleTexts.Count < 12)
                {
                    var textLength = Encoding.UTF8.GetString(bytes).Length;
                    sampleTexts.Add($"「{BuildPreview(bytes)}」({textLength})");
                }
            }

            var replacedBytes = ReplaceBytesInSentence(bytes, ordered);
            if (replacedBytes == null)
            {
                continue;
            }

            var originalBytes = bytes.ToArray();
            textNode->SetText(replacedBytes.AsSpan());
            this.restoreRegistry.Record((nint)addon, addonName, nodePtr, originalBytes, GetNodeTextBytes(textNode));
            replaced++;
        }

        return (scanned, sampleTexts != null ? string.Join(" | ", sampleTexts) : string.Empty, replaced);
    }

    private List<nint> EnumerateTextNodes(AtkUnitBase* addon)
    {
        this.textNodeScanBuffer.Clear();
        this.visitedUldBuffer.Clear();
        this.visitedNodeBuffer.Clear();
        CollectTextNodes(&addon->UldManager, this.visitedUldBuffer, this.visitedNodeBuffer, this.textNodeScanBuffer);
        return this.textNodeScanBuffer;
    }

    private static void CollectTextNodes(
        AtkUldManager* uld,
        HashSet<nint> visitedUlds,
        HashSet<nint> visitedNodes,
        List<nint> results)
    {
        if (uld == null || !visitedUlds.Add((nint)uld))
        {
            return;
        }

        if (uld->NodeList != null)
        {
            var count = (int)uld->NodeListCount;
            for (var i = 0; i < count; i++)
            {
                CollectNodeSubtree(uld->NodeList[i], visitedUlds, visitedNodes, results);
            }
        }

        // 某些组件的 UldManager 可能只有 RootNode 树而没有 NodeList，补扫根节点树（visitedNodes 去重）。
        if (uld->RootNode != null)
        {
            CollectNodeSubtree(uld->RootNode, visitedUlds, visitedNodes, results);
        }
    }

    private static void CollectNodeSubtree(
        AtkResNode* node,
        HashSet<nint> visitedUlds,
        HashSet<nint> visitedNodes,
        List<nint> results)
    {
        if (node == null)
        {
            return;
        }

        // 同一棵树可能同时出现在 NodeList 与父子/兄弟链里，用 visitedNodes 去重并防止重复遍历。
        for (var current = node; current != null; current = current->NextSiblingNode)
        {
            if (!visitedNodes.Add((nint)current))
            {
                continue;
            }

            if (current->Type == NodeType.Text)
            {
                var textNode = current->GetAsAtkTextNode();
                if (textNode != null)
                {
                    results.Add((nint)textNode);
                }

                continue;
            }

            // 组件节点（类型 1000~1999）内部有一份独立的 NodeList，递归进去一并扫描。
            var typeValue = (int)current->Type;
            if (typeValue is >= 1000 and < 2000)
            {
                var component = current->GetAsAtkComponentNode()->Component;
                if (component != null)
                {
                    CollectTextNodes(&component->UldManager, visitedUlds, visitedNodes, results);
                    CollectComponentListRenderers(component, visitedUlds, visitedNodes, results);
                }
            }

            if (current->ChildNode != null)
            {
                CollectNodeSubtree(current->ChildNode, visitedUlds, visitedNodes, results);
            }
        }
    }

    /// <summary>
    /// 列表组件（如雇员列表）每一行的文字在独立的列表项渲染器里，不在组件自身的 UldManager 中。
    /// 这里同时遍历游戏分配的全部渲染器池、首渲染器、分类渲染器，以及逻辑索引对应的渲染器，
    /// 避免只靠 GetItemRenderer 遍历时漏掉部分行。
    /// </summary>
    private static void CollectComponentListRenderers(
        AtkComponentBase* component,
        HashSet<nint> visitedUlds,
        HashSet<nint> visitedNodes,
        List<nint> results)
    {
        var componentType = component->GetComponentType();
        if (componentType != ComponentType.List && (int)componentType != 12)
        {
            return;
        }

        var list = (AtkComponentList*)component;
        CollectRendererTextNodes(list->FirstAtkComponentListItemRenderer, visitedUlds, visitedNodes, results);

        var pool = list->ItemRendererList;
        var allocated = list->AllocatedItemRendererListLength;
        if (pool != null && allocated > 0 && allocated <= 512)
        {
            for (var i = 0; i < allocated; i++)
            {
                CollectRendererTextNodes(pool[i].AtkComponentListItemRenderer, visitedUlds, visitedNodes, results);
            }
        }

        var length = list->ListLength;
        if (length > 0 && length <= 256)
        {
            for (var i = 0; i < length; i++)
            {
                CollectRendererTextNodes(list->GetItemRenderer(i), visitedUlds, visitedNodes, results);
            }
        }

        var categoryPool = list->CategoryItemRendererList;
        var categoryCount = list->NumCategoryRenderers;
        if (categoryPool != null && categoryCount > 0 && categoryCount <= 32)
        {
            for (var i = 0; i < categoryCount; i++)
            {
                CollectRendererTextNodes(categoryPool[i].AtkComponentListItemRenderer, visitedUlds, visitedNodes, results);
            }
        }

        if ((int)componentType == 12)
        {
            var treeList = (AtkComponentTreeList*)component;
            var items = treeList->Items;
            var itemCount = items.Count;
            if (itemCount > 0 && itemCount <= 512)
            {
                for (var i = 0; i < itemCount; i++)
                {
                    var item = items[i];
                    if (item.Value != null)
                    {
                        CollectRendererTextNodes(item.Value->Renderer, visitedUlds, visitedNodes, results);
                    }
                }
            }
        }
    }

    private static void CollectRendererTextNodes(
        AtkComponentListItemRenderer* renderer,
        HashSet<nint> visitedUlds,
        HashSet<nint> visitedNodes,
        List<nint> results)
    {
        if (renderer == null)
        {
            return;
        }

        CollectTextNodes(&renderer->UldManager, visitedUlds, visitedNodes, results);

        // 部分列表项节点可能只挂在行模板上而不是渲染器 UldManager 的 NodeList 里，补扫一层。
        var templateCount = renderer->RowTemplateNodeCountByte;
        if (templateCount == 1)
        {
            CollectNodeSubtree(renderer->RowTemplateNode, visitedUlds, visitedNodes, results);
        }
        else if (templateCount > 1 && templateCount <= 8 && renderer->RowTemplateNodeList != null)
        {
            for (var i = 0; i < templateCount; i++)
            {
                CollectNodeSubtree(renderer->RowTemplateNodeList[i], visitedUlds, visitedNodes, results);
            }
        }
    }

    /// <summary>
    /// 插件卸载/禁用时，把仍打开窗口里被改写过的文本节点恢复为游戏原文。
    /// 只在节点当前内容仍等于我们最后写入的内容时才恢复，避免覆盖游戏后来写入的新文本。
    /// 需在 SetText Hook 卸载之后调用，否则恢复写入的真实名会被 Hook 再次替换。
    /// </summary>
    private void RestoreTrackedText()
    {
        var restored = 0;
        var unitManager = RaptureAtkUnitManager.Instance();
        if (unitManager != null)
        {
            foreach (var (addonPtr, entry) in this.restoreRegistry.Enumerate())
            {
                var addon = FindLiveAddon(unitManager, entry.AddonName, addonPtr);
                if (addon == null)
                {
                    continue;
                }

                foreach (var nodePtr in this.EnumerateTextNodes(addon))
                {
                    if (!entry.Nodes.TryGetValue(nodePtr, out var record))
                    {
                        continue;
                    }

                    var textNode = (AtkTextNode*)nodePtr;
                    var current = TextRestoreRegistry.TrimTrailingNull(GetNodeTextBytes(textNode));
                    if (!current.SequenceEqual(record.Replaced))
                    {
                        continue;
                    }

                    textNode->SetText(record.Original.AsSpan());
                    restored++;
                }
            }
        }

        this.restoreRegistry.Clear();
        this.partyNameDecorations.Clear();
        if (restored > 0)
        {
            this.log.Information($"[NameSwap] 已恢复 {restored} 个被修改的界面文本节点。");
        }
    }

    private static AtkUnitBase* FindLiveAddon(RaptureAtkUnitManager* unitManager, string addonName, nint expectedAddress)
    {
        for (var index = 1; index <= 8; index++)
        {
            var addon = unitManager->GetAddonByName(addonName, index);
            if (addon != null && (nint)addon == expectedAddress)
            {
                return addon;
            }
        }

        return null;
    }

    public void Dispose()
    {
        foreach (var addonName in RegisteredAddons)
        {
            this.addonLifecycle.UnregisterListener(AddonEvent.PreDraw, addonName, this.OnPreDraw);
        }

        this.addonLifecycle.UnregisterListener(AddonEvent.PreDraw, this.OnAnyAddonPreDraw);
        this.addonLifecycle.UnregisterListener(AddonEvent.PostShow, this.OnAnyAddonPostShow);
        this.addonLifecycle.UnregisterListener(AddonEvent.PreFinalize, this.OnAnyAddonPreFinalize);

        this.RestoreTrackedText();
    }
}
