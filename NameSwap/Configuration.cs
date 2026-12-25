using System.Globalization;

using Dalamud.Configuration;

namespace NameSwap;

public enum ReplaceMode
{
    /// <summary>一般模式：只在已支持的显示位置替换独立出现的整名。</summary>
    Normal = 0,

    /// <summary>全文本模式：粗暴替换所有游戏文本中出现真实名的片段（包括怪物名牌等）。</summary>
    AllText = 1,
}

public enum SurfaceNameSource
{
    /// <summary>使用全局显示名。</summary>
    Global = 0,

    /// <summary>该位置单独指定名字。</summary>
    Custom = 1,
}

[Serializable]
public sealed class SurfaceSettings
{
    public bool Enabled { get; set; } = true;

    public SurfaceNameSource Source { get; set; } = SurfaceNameSource.Global;

    public string CustomName { get; set; } = string.Empty;

    /// <summary>解析该位置最终生效的显示名；空字符串返回 null 表示不替换。</summary>
    public string? ResolveName(string globalDisplayName)
    {
        var raw = this.Source == SurfaceNameSource.Custom ? this.CustomName : globalDisplayName;
        raw = raw.Trim();
        return string.IsNullOrEmpty(raw) ? null : raw;
    }
}

public enum RetainerNameMode
{
    /// <summary>所有雇员都使用全局显示名。</summary>
    Global = 0,

    /// <summary>所有雇员共用一个自定义名字。</summary>
    Shared = 1,

    /// <summary>每个雇员单独命名（按真实雇员名映射）。</summary>
    PerRetainer = 2,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>各角色选择的替换模式：ContentId(十进制字符串) -> 模式。未记录的角色默认使用全文本模式（粗暴替换）。</summary>
    public Dictionary<string, ReplaceMode> ModeByContentId { get; set; } = new();

    /// <summary>全文本模式（粗暴替换）使用的显示名，与一般模式的显示名及各位置设置互相独立。</summary>
    public string BruteDisplayName { get; set; } = string.Empty;

    /// <summary>一般模式：头顶名牌不显示部队简称（以及跨服时该位置显示的「放浪神加护」）。</summary>
    public bool NamePlateHideCompanyTag { get; set; } = true;

    /// <summary>全文本模式：头顶名牌不显示部队简称（以及跨服时该位置显示的「放浪神加护」）。</summary>
    public bool BruteHideCompanyTag { get; set; } = true;

    /// <summary>所有「跟随全局」的位置共用的显示名（一般模式）。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>读取指定角色的替换模式；新角色（未记录）默认使用全文本模式（粗暴替换）。</summary>
    public ReplaceMode GetMode(ulong contentId)
    {
        if (contentId == 0)
        {
            return ReplaceMode.AllText;
        }

        var key = contentId.ToString(CultureInfo.InvariantCulture);
        return this.ModeByContentId.TryGetValue(key, out var mode) ? mode : ReplaceMode.AllText;
    }

    /// <summary>记录指定角色的替换模式。</summary>
    public void SetMode(ulong contentId, ReplaceMode mode)
    {
        if (contentId == 0)
        {
            return;
        }

        var key = contentId.ToString(CultureInfo.InvariantCulture);
        this.ModeByContentId[key] = mode;
    }

    /// <summary>头顶名牌（角色模型上方）。</summary>
    public SurfaceSettings NamePlate { get; set; } = new();

    /// <summary>冒险者铭牌（CharaCard 窗口）。</summary>
    public SurfaceSettings AdventurePlate { get; set; } = new();

    /// <summary>小队列表中的自己。</summary>
    public SurfaceSettings PartyList { get; set; } = new();

    /// <summary>目标栏（_TargetInfo / _TargetInfoMainTarget）中目标是自己时的名字。</summary>
    public SurfaceSettings Target { get; set; } = new();

    /// <summary>目标栏里的「目标的目标」位置（目标的目标是自己时的名字）。</summary>
    public SurfaceSettings TargetOfTarget { get; set; } = new();

    /// <summary>焦点目标栏（_FocusTargetInfo）中焦点目标是自己时的名字。</summary>
    public SurfaceSettings FocusTarget { get; set; } = new();

    /// <summary>角色窗口（Character，按 C 打开）中显示的自己名字。</summary>
    public SurfaceSettings CharacterWindow { get; set; } = new();

    /// <summary>雇员列表窗口中的雇员名。</summary>
    public SurfaceSettings RetainerList { get; set; } = new();

    /// <summary>一般模式：与雇员铃互动时自己雇员的头顶名牌不显示名字（优先于雇员显示名替换）。</summary>
    public bool RetainerHideNamePlate { get; set; } = false;

    /// <summary>雇员命名方式：全局 / 所有雇员共用 / 每个雇员单独。</summary>
    public RetainerNameMode RetainerMode { get; set; } = RetainerNameMode.Global;

    /// <summary>「所有雇员共用一个名字」时使用的名字。</summary>
    public string RetainerSharedName { get; set; } = string.Empty;

    /// <summary>旧版(≤0.0.0.8)全局「每个雇员单独命名」映射，仅用于升级时迁移到 RetainerCustomNamesByContentId，迁移后清空。</summary>
    public Dictionary<string, string> RetainerCustomNames { get; set; } = new();

    /// <summary>按角色 ContentId 分开的「每个雇员单独命名」映射：ContentId -> (真实雇员名 -> 自定义名)。</summary>
    public Dictionary<string, Dictionary<string, string>> RetainerCustomNamesByContentId { get; set; } = new();

    /// <summary>旧版(0.0.0.7)全局雇员名缓存，仅用于升级时迁移到 KnownRetainerNamesByContentId，迁移后清空。</summary>
    public List<string> KnownRetainerNames { get; set; } = new();

    /// <summary>按角色 ContentId 分开缓存的雇员名列表：ContentId(十进制字符串) -> 雇员名列表。</summary>
    public Dictionary<string, List<string>> KnownRetainerNamesByContentId { get; set; } = new();

    /// <summary>按角色 ContentId 记录该角色已确认的雇员 RetainerId 签名，用于识别切换角色后内存中残留的上一角色数据。</summary>
    public Dictionary<string, string> RetainerSignatureByContentId { get; set; } = new();

    /// <summary>PvP 对战结束后的战绩结算面板。</summary>
    public SurfaceSettings PvPResult { get; set; } = new();

    /// <summary>屏幕中央提示（ScreenText）在获取到当前角色名字与当前角色雇员名之前是否整条拦截不显示。</summary>
    public bool BlockScreenTextUntilReady { get; set; } = true;

    /// <summary>屏幕中央提示被拦截期间是否在聊天栏发送提示告知玩家尚未获取到雇员名。</summary>
    public bool ScreenTextUnreadyNoticeEnabled { get; set; } = true;

    /// <summary>聊天栏提示使用的频道（XivChatType 数值），默认 Echo(56)。</summary>
    public int ScreenTextUnreadyNoticeChatType { get; set; } = 56;

    /// <summary>
    /// 清理旧版读取雇员名时把名字缓冲区结尾 0 之后的残留字节也解码进来的脏数据：
    /// 截断每个名字/映射键第一个 '\0' 之后的内容并去除首尾空白。返回是否有改动。
    /// </summary>
    public bool SanitizeRetainerNameData()
    {
        var changed = false;

        changed |= SanitizeNameList(this.KnownRetainerNames);
        foreach (var list in this.KnownRetainerNamesByContentId.Values)
        {
            changed |= SanitizeNameList(list);
        }

        changed |= SanitizeNameMap(this.RetainerCustomNames);
        foreach (var map in this.RetainerCustomNamesByContentId.Values)
        {
            changed |= SanitizeNameMap(map);
        }

        return changed;
    }

    private static string CleanRetainerName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        var nul = name.IndexOf('\0');
        if (nul >= 0)
        {
            name = name[..nul];
        }

        return name.Trim();
    }

    private static bool SanitizeNameList(List<string> list)
    {
        var cleaned = new List<string>(list.Count);
        foreach (var name in list)
        {
            var clean = CleanRetainerName(name);
            if (clean.Length > 0 && !cleaned.Contains(clean, StringComparer.Ordinal))
            {
                cleaned.Add(clean);
            }
        }

        if (cleaned.Count == list.Count && cleaned.SequenceEqual(list, StringComparer.Ordinal))
        {
            return false;
        }

        list.Clear();
        list.AddRange(cleaned);
        return true;
    }

    private static bool SanitizeNameMap(Dictionary<string, string> map)
    {
        var cleaned = new Dictionary<string, string>();
        foreach (var kv in map)
        {
            var key = CleanRetainerName(kv.Key);
            if (key.Length == 0)
            {
                continue;
            }

            var value = (kv.Value ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (!cleaned.ContainsKey(key) || string.IsNullOrEmpty(cleaned[key]))
            {
                cleaned[key] = value;
            }
        }

        if (cleaned.Count == map.Count &&
            cleaned.All(kv => map.TryGetValue(kv.Key, out var existing) && existing == kv.Value))
        {
            return false;
        }

        map.Clear();
        foreach (var kv in cleaned)
        {
            map[kv.Key] = kv.Value;
        }

        return true;
    }

    /// <summary>读取（必要时创建）指定角色自己的「每个雇员单独命名」映射表。</summary>
    public Dictionary<string, string> GetRetainerCustomNameMap(ulong contentId)
    {
        var key = contentId.ToString(CultureInfo.InvariantCulture);
        if (!this.RetainerCustomNamesByContentId.TryGetValue(key, out var map))
        {
            map = new Dictionary<string, string>();
            this.RetainerCustomNamesByContentId[key] = map;
        }

        return map;
    }

    /// <summary>解析某个真实雇员名的最终显示名；空或与真名相同返回 null 表示不替换。</summary>
    public string? ResolveRetainerName(string realRetainerName, ulong contentId)
    {
        if (!this.RetainerList.Enabled || string.IsNullOrEmpty(realRetainerName))
        {
            return null;
        }

        var raw = this.RetainerMode switch
        {
            RetainerNameMode.Global => this.DisplayName,
            RetainerNameMode.Shared => this.RetainerSharedName,
            RetainerNameMode.PerRetainer => this.ResolvePerRetainerName(realRetainerName, contentId),
            _ => string.Empty,
        };
        raw = (raw ?? string.Empty).Trim();
        if (raw.Length == 0 || string.Equals(raw, realRetainerName, StringComparison.Ordinal))
        {
            return null;
        }

        return raw;
    }

    /// <summary>每个雇员单独命名：有单独名字用单独名字，未填写则跟随全局显示名。</summary>
    private string ResolvePerRetainerName(string realRetainerName, ulong contentId)
    {
        var custom = this.TryGetRetainerCustomName(realRetainerName, contentId);
        return string.IsNullOrWhiteSpace(custom) ? this.DisplayName : custom;
    }

    private string TryGetRetainerCustomName(string realRetainerName, ulong contentId)
    {
        if (contentId == 0)
        {
            return string.Empty;
        }

        var key = contentId.ToString(CultureInfo.InvariantCulture);
        if (this.RetainerCustomNamesByContentId.TryGetValue(key, out var map) &&
            map.TryGetValue(realRetainerName, out var custom))
        {
            return custom;
        }

        return string.Empty;
    }

    /// <summary>画面中央黑底黄字系统提示（ScreenText）。</summary>
    public SurfaceSettings ScreenText { get; set; } = new();

    /// <summary>NPC 对话窗口（Talk）中直接写出自己名字的句子。</summary>
    public SurfaceSettings NpcDialogue { get; set; } = new();

    /// <summary>过场字幕（TalkSubtitle）与战斗对话（_BattleTalk）中直接写出自己名字的句子。</summary>
    public SurfaceSettings StoryText { get; set; } = new();

    /// <summary>未单独列出的其他窗口（如公寓选择房间的所有者列表）里以独立名字出现的自己名字。</summary>
    public SurfaceSettings OtherWindows { get; set; } = new();

    /// <summary>聊天栏替换（优先级低，默认关闭，功能尚未实现）。</summary>
    public bool EnableChat { get; set; } = false;
}
