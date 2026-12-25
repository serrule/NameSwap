using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;
using Dalamud.Interface.Windowing;

namespace NameSwap.Windows;

public sealed class MainWindow : Window
{
    private const int MaxNameLength = 32;

    private static readonly XivChatType[] NoticeChatTypes =
    [
        XivChatType.Echo,
        XivChatType.SystemMessage,
        XivChatType.Notice,
        XivChatType.ErrorMessage,
        XivChatType.Debug,
        XivChatType.Urgent,
    ];

    private readonly Plugin plugin;
    private readonly Configuration config;

    private string displayNameBuffer;
    private string bruteDisplayNameBuffer;
    private readonly Dictionary<string, string> retainerBuffers = new();
    private ulong lastContentId;

    public MainWindow(Plugin plugin)
        : base($"NameSwap {plugin.Version}###NameSwapMainWindow")
    {
        this.plugin = plugin;
        this.config = plugin.Configuration;
        this.displayNameBuffer = this.config.DisplayName;
        this.bruteDisplayNameBuffer = this.config.BruteDisplayName;

        this.Size = new Vector2(540, 640);
        this.SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var contentId = this.plugin.LocalContentId;
        if (contentId != this.lastContentId)
        {
            // 切换角色后清掉上一个角色的雇员输入缓冲区，避免串显示。
            this.lastContentId = contentId;
            this.retainerBuffers.Clear();
        }

        this.DrawCurrentCharacterLine();
        ImGui.TextWrapped("仅修改本机客户端显示，不会发送到服务器，也不会影响其他插件读取真实名字。");
        ImGui.Separator();

        var mode = this.config.GetMode(contentId);
        ImGui.TextUnformatted("替换模式");
        ImGui.Indent();
        ImGui.BeginDisabled(contentId == 0);
        if (ImGui.RadioButton("一般模式（精确）", mode == ReplaceMode.Normal))
        {
            this.config.SetMode(contentId, ReplaceMode.Normal);
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("一般模式：使用一般模式自己的显示名与下方各位置设置，只替换已支持位置中独立出现的整名（不会改包含该名字的更长名字）。\n模式按角色分别记忆；新角色默认使用全文本模式。");
        ImGui.SameLine();
        if (ImGui.RadioButton("全文本模式（粗暴替换）", mode == ReplaceMode.AllText))
        {
            this.config.SetMode(contentId, ReplaceMode.AllText);
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("全文本模式：直接粗暴替换所有游戏文本与名牌（包括怪物名牌等）中出现真实名的片段，使用全文本模式自己的显示名，不处理雇员相关替换。\n模式按角色分别记忆；新角色默认使用全文本模式。");
        ImGui.EndDisabled();
        ImGui.Unindent();
        ImGui.Spacing();

        if (mode == ReplaceMode.AllText)
        {
            ImGui.SetNextItemWidth(260);
            if (ImGui.InputText("全文本模式显示名", ref this.bruteDisplayNameBuffer, MaxNameLength))
            {
                this.config.BruteDisplayName = this.bruteDisplayNameBuffer.Trim();
                this.plugin.SaveAndRefresh();
            }

            this.Tooltip("仅全文本模式使用的显示名，与一般模式的设置互相独立；留空或与真实名相同时不替换。");

            var bruteHideCompanyTag = this.config.BruteHideCompanyTag;
            if (ImGui.Checkbox("不显示部队简称", ref bruteHideCompanyTag))
            {
                this.config.BruteHideCompanyTag = bruteHideCompanyTag;
                this.plugin.SaveAndRefresh();
            }

            this.Tooltip("开启后：头顶名牌不显示部队简称《xxx》；跨服时该位置显示的《放浪神加护》也不会显示。只影响本地玩家自己的名牌。");

            ImGui.Separator();
            ImGui.TextDisabled("斜杠命令 /nameswap 打开或关闭本窗口。");
            return;
        }

        ImGui.SetNextItemWidth(260);
        if (ImGui.InputText("全局显示名", ref this.displayNameBuffer, MaxNameLength))
        {
            this.config.DisplayName = this.displayNameBuffer.Trim();
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("一般模式中「跟随全局」的位置统一使用这个名字；留空或与真实名相同时不替换。");
        ImGui.Spacing();

        ImGui.TextUnformatted("生效位置");

        this.DrawSurface("头顶名牌", this.config.NamePlate,
            "角色模型头顶的名字，精确整名替换。");

        ImGui.Indent();
        var hideCompanyTag = this.config.NamePlateHideCompanyTag;
        if (ImGui.Checkbox("不显示部队简称", ref hideCompanyTag))
        {
            this.config.NamePlateHideCompanyTag = hideCompanyTag;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("开启后：头顶名牌不显示部队简称《xxx》；跨服时该位置显示的《放浪神加护》也不会显示。只影响本地玩家自己的名牌。");
        ImGui.Unindent();

        this.DrawSurface("冒险者铭牌", this.config.AdventurePlate,
            "冒险者铭牌（查看和编辑界面）里显示的角色名，精确整名替换。");

        this.DrawSurface("小队列表", this.config.PartyList,
            "小队列表（_PartyList）里自己的名字，精确整名替换。");

        this.DrawSurface("目标", this.config.Target,
            "选中目标后目标栏里显示的目标名字；只在你选中的目标是自己时替换。");

        this.DrawSurface("目标的目标", this.config.TargetOfTarget,
            "目标栏里「目标的目标」位置显示的名字；在目标的目标是自己时替换（例如选中自己，或选中的队友正选中你）。");

        this.DrawSurface("焦点目标", this.config.FocusTarget,
            "焦点目标栏（_FocusTargetInfo）里显示的名字；只在你设置的焦点目标是自己时替换。");

        this.DrawSurface("角色窗口", this.config.CharacterWindow,
            "按 C 打开的角色窗口（Character）及其「个人信息」等子界面里显示的角色名，精确整名替换。");

        this.DrawSurface("PvP 结算面板", this.config.PvPResult,
            "PvP（纷争前线 72 人 / 水晶冲突 5v5 等）结束后的战绩统计面板里显示的角色名，精确整名替换；若该面板未生效可改用全文本模式。");

        this.DrawRetainerSection();

        this.DrawSurface("屏幕中央提示", this.config.ScreenText,
            "画面中央的黑底黄字系统提示（ScreenText），替换其中作为独立名字出现的自己名字与雇员名字；包含该名字的更长名字（如「亚拉戈阿贝贝」）不会被替换。");

        ImGui.Indent();
        var blockUntilReady = this.config.BlockScreenTextUntilReady;
        if (ImGui.Checkbox("未获取完整数据前完全拦截", ref blockUntilReady))
        {
            this.config.BlockScreenTextUntilReady = blockUntilReady;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("开启后：在读取到当前角色名字与当前角色的雇员名之前，画面中央那种黑底黄字、会短暂显示一段时间的系统提示（如倒计时、任务与系统公告等，ScreenText）会整条被隐藏，避免任何位置露出真实名字；\n当前角色读取过一次雇员名（打开过雇员列表/雇员铃，或已有该角色缓存）后自动恢复显示并照常替换名字。");

        if (blockUntilReady)
        {
            var noticeEnabled = this.config.ScreenTextUnreadyNoticeEnabled;
            if (ImGui.Checkbox("未获取完整数据前进行提示", ref noticeEnabled))
            {
                this.config.ScreenTextUnreadyNoticeEnabled = noticeEnabled;
                this.plugin.SaveAndRefresh();
            }

            this.Tooltip("启用时：屏幕中央的黑底黄字系统提示被完全拦截期间，在聊天栏给自己发送一条提示，告知尚未获取到雇员名、该提示已暂时屏蔽，并在获取到数据后停止提示。");

            if (noticeEnabled)
            {
                var channelIndex = Array.IndexOf(NoticeChatTypes, (XivChatType)this.config.ScreenTextUnreadyNoticeChatType);
                if (channelIndex < 0)
                {
                    channelIndex = 0;
                }

                ImGui.SetNextItemWidth(180);
                if (ImGui.Combo("提示频道", ref channelIndex, "Echo\0SystemMessage\0Notice\0ErrorMessage\0Debug\0Urgent\0", NoticeChatTypes.Length))
                {
                    this.config.ScreenTextUnreadyNoticeChatType = (int)NoticeChatTypes[channelIndex];
                    this.plugin.SaveAndRefresh();
                }

                this.Tooltip("聊天栏提示使用的频道（游戏内名称）。");
            }
        }

        ImGui.Unindent();

        this.DrawSurface("NPC 对话文本", this.config.NpcDialogue,
            "NPC 对话窗口（Talk）里直接写出自己名字的句子，按整名边界替换；包含该名字的更长名字不会被替换。");

        this.DrawSurface("剧情字幕与战斗对话", this.config.StoryText,
            "过场动画字幕（TalkSubtitle）与战斗中的对话文本（_BattleTalk）里直接写出自己名字的句子，按整名边界替换；包含该名字的更长名字不会被替换。");

        this.DrawSurface("其他窗口", this.config.OtherWindows,
            "未单独列出的游戏窗口（如公寓选择房间的所有者列表、住房留言簿等）里作为独立名字出现的自己名字，按整名边界替换；聊天栏不包含在内。");

        ImGui.Separator();
        ImGui.TextDisabled("斜杠命令 /nameswap 打开或关闭本窗口。");
    }

    private void DrawRetainerSection()
    {
        var surface = this.config.RetainerList;

        ImGui.PushID("雇员列表");

        var enabled = surface.Enabled;
        if (ImGui.Checkbox("雇员列表", ref enabled))
        {
            surface.Enabled = enabled;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("所有雇员相关窗口（雇员列表、雇员指令菜单、雇员装备/状态、出售记录、金币管理等）、与雇员铃互动时雇员的头顶名牌，以及屏幕中央提示里出现的雇员名，按整名边界替换；金币管理等窗口里同时出现的自己名字也会替换为全局显示名。");

        ImGui.Indent();

        var mode = (int)this.config.RetainerMode;
        ImGui.SetNextItemWidth(200);
        if (ImGui.Combo("雇员命名", ref mode, "跟随全局显示名\0所有雇员共用一个名字\0每个雇员单独命名\0", 3))
        {
            this.config.RetainerMode = (RetainerNameMode)mode;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("跟随全局显示名：所有雇员都使用窗口最上面的全局显示名。\n所有雇员共用一个名字：所有雇员统一替换成下面填写的一个名字。\n每个雇员单独命名：给每个雇员分别填写显示名；留空的雇员跟随全局显示名，全局显示名也为空或与真名相同时不替换。");

        switch (this.config.RetainerMode)
        {
            case RetainerNameMode.Shared:
            {
                var shared = this.config.RetainerSharedName;
                ImGui.SetNextItemWidth(200);
                if (ImGui.InputText("共用名字", ref shared, MaxNameLength))
                {
                    this.config.RetainerSharedName = shared.Trim();
                    this.plugin.SaveAndRefresh();
                }

                this.Tooltip("所有雇员统一替换为这个名字；留空则不替换。");
                break;
            }

            case RetainerNameMode.PerRetainer:
            {
                var names = this.plugin.GetOwnRetainerNames();
                var customMap = this.config.GetRetainerCustomNameMap(this.plugin.LocalContentId);
                if (names.Count == 0)
                {
                    ImGui.TextDisabled("尚未读取到雇员名（在游戏里打开一次雇员列表或与雇员铃互动后会自动读取并缓存）。");
                }

                foreach (var retainerName in names)
                {
                    ImGui.PushID(retainerName);
                    if (!this.retainerBuffers.TryGetValue(retainerName, out var buffer))
                    {
                        buffer = customMap.TryGetValue(retainerName, out var existing) ? existing : string.Empty;
                        this.retainerBuffers[retainerName] = buffer;
                    }

                    ImGui.SetNextItemWidth(200);
                    if (ImGui.InputText(retainerName, ref buffer, MaxNameLength))
                    {
                        this.retainerBuffers[retainerName] = buffer;
                        var trimmed = buffer.Trim();
                        if (trimmed.Length == 0)
                        {
                            customMap.Remove(retainerName);
                        }
                        else
                        {
                            customMap[retainerName] = trimmed;
                        }

                        this.plugin.SaveAndRefresh();
                    }

                    this.Tooltip("该雇员在雇员列表、其他雇员相关窗口和与雇员铃互动时的头顶名牌里显示的名字；留空则跟随全局显示名（全局也为空则保留真名）。");
                    ImGui.PopID();
                }

                break;
            }
        }

        var hideNamePlate = this.config.RetainerHideNamePlate;
        if (ImGui.Checkbox("不显示雇员头顶名字", ref hideNamePlate))
        {
            this.config.RetainerHideNamePlate = hideNamePlate;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("勾选后，与雇员铃互动时自己雇员的头顶名牌不显示名字（优先于上面的雇员显示名设置；只在一般模式生效）。");

        ImGui.Unindent();
        ImGui.PopID();
    }

    private void DrawSurface(string label, SurfaceSettings surface, string tooltip)
    {
        ImGui.PushID(label);

        var enabled = surface.Enabled;
        if (ImGui.Checkbox(label, ref enabled))
        {
            surface.Enabled = enabled;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip(tooltip);

        ImGui.Indent();
        if (ImGui.RadioButton("跟随全局显示名", surface.Source == SurfaceNameSource.Global))
        {
            surface.Source = SurfaceNameSource.Global;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("使用窗口最上面的全局显示名。");
        ImGui.SameLine();
        if (ImGui.RadioButton("单独指定", surface.Source == SurfaceNameSource.Custom))
        {
            surface.Source = SurfaceNameSource.Custom;
            this.plugin.SaveAndRefresh();
        }

        this.Tooltip("只在这个位置使用下面填写的名字。");

        if (surface.Source == SurfaceNameSource.Custom)
        {
            var custom = surface.CustomName;
            ImGui.SetNextItemWidth(200);
            if (ImGui.InputText("单独名字", ref custom, MaxNameLength))
            {
                surface.CustomName = custom.Trim();
                this.plugin.SaveAndRefresh();
            }

            this.Tooltip("只对当前这个位置生效的名字；留空则此位置不替换。");
        }

        ImGui.Unindent();

        ImGui.PopID();
    }

    /// <summary>当前角色一行：默认遮住真实角色名（ID），按住眼睛图标期间才显示，松开即恢复隐藏。</summary>
    private void DrawCurrentCharacterLine()
    {
        var realName = this.plugin.CurrentCharacterName;
        if (string.IsNullOrEmpty(realName))
        {
            ImGui.TextUnformatted("当前角色：未登录");
            return;
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("当前角色：");
        ImGui.SameLine();

        // 先占位文字区域（宽度按遮罩串与真实名中较宽者固定，避免按住时眼睛图标左右跳动），眼睛图标放在文字右侧，
        // 这样悬停提示向右展开时不会盖住名字/遮罩。
        const string Masked = "●●●●●●";
        var namePos = ImGui.GetCursorScreenPos();
        var frameHeight = ImGui.GetFrameHeight();
        var reservedWidth = MathF.Max(ImGui.CalcTextSize(Masked).X, ImGui.CalcTextSize(realName).X);
        ImGui.Dummy(new Vector2(reservedWidth, frameHeight));
        ImGui.SameLine();

        var iconSize = new Vector2(frameHeight, frameHeight);
        var iconPos = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##revealCharacterId", iconSize);
        var revealed = ImGui.IsItemActive();
        var hovered = ImGui.IsItemHovered();
        DrawEyeIcon(iconPos, iconSize, revealed, hovered);
        this.Tooltip("按住显示当前角色真实名（ID），松开隐藏。");

        var drawList = ImGui.GetWindowDrawList();
        var textY = namePos.Y + ((frameHeight - ImGui.GetTextLineHeight()) * 0.5f);
        drawList.AddText(
            new Vector2(namePos.X, textY),
            ImGui.GetColorU32(new Vector4(1.0f, 1.0f, 1.0f, 1.0f)),
            revealed ? realName : Masked);
    }

    private static void DrawEyeIcon(Vector2 pos, Vector2 size, bool revealed, bool hovered)
    {
        var drawList = ImGui.GetWindowDrawList();
        var center = pos + (size * 0.5f);
        var halfWidth = size.X * 0.36f;
        var height = size.Y * 0.28f;
        var thickness = MathF.Max(1.5f, size.Y * 0.08f);
        var color = ImGui.GetColorU32(revealed
            ? new Vector4(1.0f, 0.85f, 0.35f, 1.0f)
            : hovered
                ? new Vector4(0.92f, 0.92f, 0.92f, 1.0f)
                : new Vector4(0.68f, 0.68f, 0.68f, 1.0f));

        const int Segments = 10;
        drawList.PathClear();
        for (var i = 0; i <= Segments; i++)
        {
            var t = -1f + (2f * i / Segments);
            drawList.PathLineTo(new Vector2(center.X + (t * halfWidth), center.Y - (height * (1f - (t * t)))));
        }

        for (var i = Segments - 1; i > 0; i--)
        {
            var t = -1f + (2f * i / Segments);
            drawList.PathLineTo(new Vector2(center.X + (t * halfWidth), center.Y + (height * (1f - (t * t)))));
        }

        drawList.PathStroke(color, ImDrawFlags.Closed, thickness);

        var pupilRadius = size.Y * 0.13f;
        if (revealed)
        {
            drawList.AddCircleFilled(center, pupilRadius, color, 12);
        }
        else
        {
            drawList.AddCircle(center, pupilRadius, color, 12, thickness);
            var slash = new Vector2(size.X * 0.26f, size.Y * 0.26f);
            drawList.AddLine(
                center + new Vector2(-slash.X, slash.Y),
                center + new Vector2(slash.X, -slash.Y),
                color,
                thickness);
        }
    }

    private void Tooltip(string text)
    {
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(text);
        }
    }
}
