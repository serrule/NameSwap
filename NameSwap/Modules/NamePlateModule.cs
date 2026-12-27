using System.Buffers;
using System.Text;

using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Plugin.Services;

namespace NameSwap.Modules;

/// <summary>
/// 头顶名牌：订阅 Dalamud 的 <see cref="INamePlateGui.OnNamePlateUpdate"/>（每帧名牌更新数据写入后、绘制前触发），
/// 直接改写名字牌实际渲染用的字符串数组字段，不碰角色对象上的真实名字。
/// 用官方事件而非原生函数 Hook，配置变更调用 RequestRedraw 后会立刻对所有名牌重新应用（含隐藏/取消隐藏）。
/// </summary>
internal sealed class NamePlateModule : IDisposable
{
    private readonly IObjectTable objectTable;
    private readonly INamePlateGui namePlateGui;
    private readonly IPluginLog log;
    private readonly Func<string?> getEffectiveDisplayName;
    private readonly Func<(string RealName, string DisplayName)?> getBruteReplacement;
    private readonly Func<bool> getIsBruteMode;
    private readonly Func<bool> getHideCompanyTag;
    private readonly Func<string, (bool IsOwnRetainer, string? DisplayName, bool Hide)> getRetainerNamePlateOverride;
    private long lastRetainerDiagLog;
    private string? cachedBruteRealName;
    private string? cachedBruteDisplayName;
    private byte[] bruteRealBytes = [];
    private byte[] bruteDisplayBytes = [];

    public NamePlateModule(
        IObjectTable objectTable,
        INamePlateGui namePlateGui,
        IPluginLog log,
        Func<string?> getEffectiveDisplayName,
        Func<(string RealName, string DisplayName)?> getBruteReplacement,
        Func<bool> getIsBruteMode,
        Func<bool> getHideCompanyTag,
        Func<string, (bool IsOwnRetainer, string? DisplayName, bool Hide)> getRetainerNamePlateOverride)
    {
        this.objectTable = objectTable;
        this.namePlateGui = namePlateGui;
        this.log = log;
        this.getEffectiveDisplayName = getEffectiveDisplayName;
        this.getBruteReplacement = getBruteReplacement;
        this.getIsBruteMode = getIsBruteMode;
        this.getHideCompanyTag = getHideCompanyTag;
        this.getRetainerNamePlateOverride = getRetainerNamePlateOverride;

        this.namePlateGui.OnNamePlateUpdate += this.OnNamePlateUpdate;
    }

    /// <summary>让游戏重新刷新所有名牌（改显示名/开关后调用）。</summary>
    public void RequestRedraw()
    {
        try
        {
            this.namePlateGui.RequestRedraw();
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 刷新名牌失败。");
        }
    }

    private void OnNamePlateUpdate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        try
        {
            var localPlayer = this.objectTable.LocalPlayer;

            // 全文本模式：不管这个名牌属于谁（包括怪物/NPC，只要名字里含有本地玩家真实名的片段），一律子串替换为全文本模式显示名。
            // 全文本模式显示名为空（brute == null）时保持原名，绝不回落到一般模式的显示名。
            var isBruteMode = this.getIsBruteMode();
            var brute = this.getBruteReplacement();
            if (isBruteMode || brute != null)
            {
                var hideCompanyTag = this.getHideCompanyTag();
                if (brute != null)
                {
                    this.EnsureBruteBytes(brute.Value.RealName, brute.Value.DisplayName ?? string.Empty);
                }

                foreach (var handler in handlers)
                {
                    if (brute != null)
                    {
                        ApplyBruteReplacement(handler, this.bruteRealBytes, this.bruteDisplayBytes);
                    }

                    if (hideCompanyTag && IsLocalPlayer(handler, localPlayer))
                    {
                        handler.RemoveFreeCompanyTag();
                    }
                }

                return;
            }

            // 一般模式。
            var hideLocalCompanyTag = this.getHideCompanyTag();
            var localDisplayName = this.getEffectiveDisplayName();
            foreach (var handler in handlers)
            {
                var gameObject = handler.GameObject;
                if (gameObject != null && gameObject.ObjectKind == ObjectKind.Retainer)
                {
                    this.ApplyRetainerOverride(handler, gameObject.Name.TextValue);
                    continue;
                }

                if (!IsLocalPlayer(handler, localPlayer))
                {
                    continue;
                }

                if (hideLocalCompanyTag)
                {
                    handler.RemoveFreeCompanyTag();
                }

                if (string.IsNullOrEmpty(localDisplayName))
                {
                    continue;
                }

                if (!string.Equals(handler.GetFieldAsString(NamePlateStringField.Name), localDisplayName, StringComparison.Ordinal))
                {
                    handler.SetField(NamePlateStringField.Name, localDisplayName);
                }
            }
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 名牌替换异常。");
        }
    }

    private static bool IsLocalPlayer(INamePlateUpdateHandler handler, IPlayerCharacter? localPlayer)
    {
        if (localPlayer == null)
        {
            return false;
        }

        var gameObject = handler.GameObject;
        return gameObject != null && gameObject.Address == localPlayer.Address;
    }

    /// <summary>
    /// 一般模式下对自己雇员（ObjectKind.Retainer）的头顶名牌应用覆盖：
    /// 开启隐藏时用 RemoveName() 写入空的删除标记；否则替换为雇员显示名。
    /// 真实雇员名取自游戏对象本身（不依赖名牌字段当前内容，避免上一次替换结果导致后续开关失效）。
    /// </summary>
    private void ApplyRetainerOverride(INamePlateUpdateHandler handler, string realRetainerName)
    {
        if (string.IsNullOrEmpty(realRetainerName))
        {
            return;
        }

        var overrideInfo = this.getRetainerNamePlateOverride(realRetainerName);
        if (!overrideInfo.IsOwnRetainer)
        {
            if (this.ShouldLogRetainerDiag())
            {
                this.log.Information($"[NameSwap][诊断] 雇员名牌未匹配：via=NamePlate name=「{realRetainerName}」");
            }

            return;
        }

        if (overrideInfo.Hide)
        {
            handler.RemoveName();
            if (this.ShouldLogRetainerDiag())
            {
                this.log.Information($"[NameSwap][诊断] 雇员名牌已隐藏：via=NamePlate name=「{realRetainerName}」");
            }

            return;
        }

        var displayName = overrideInfo.DisplayName;
        if (!string.IsNullOrEmpty(displayName))
        {
            if (!string.Equals(handler.GetFieldAsString(NamePlateStringField.Name), displayName, StringComparison.Ordinal))
            {
                handler.SetField(NamePlateStringField.Name, displayName);
            }

            if (this.ShouldLogRetainerDiag())
            {
                this.log.Information($"[NameSwap][诊断] 雇员名牌已替换：via=NamePlate name=「{realRetainerName}」->「{displayName}」");
            }

            return;
        }

        // 关闭隐藏且没有配置显示名时恢复真实名（避免之前隐藏留下的空字段一直保持）。
        if (!string.Equals(handler.GetFieldAsString(NamePlateStringField.Name), realRetainerName, StringComparison.Ordinal))
        {
            handler.SetField(NamePlateStringField.Name, realRetainerName);
        }
    }

    /// <summary>全文本模式：名牌名字按 UTF-8 原始字节做子串替换，保留其余字节。</summary>
    private static void ApplyBruteReplacement(INamePlateUpdateHandler handler, byte[] realBytes, byte[] displayBytes)
    {
        var source = handler.GetFieldAsSpan(NamePlateStringField.Name);
        if (source.IsEmpty || realBytes.Length == 0)
        {
            return;
        }

        if (source.IndexOf(realBytes) < 0)
        {
            return;
        }

        var writer = new ArrayBufferWriter<byte>(source.Length + displayBytes.Length + 1);
        var remaining = source;
        var index = 0;
        while (true)
        {
            var found = remaining[index..].IndexOf(realBytes);
            if (found < 0)
            {
                writer.Write(remaining[index..]);
                break;
            }

            var matchStart = index + found;
            writer.Write(remaining[index..matchStart]);
            writer.Write(displayBytes);
            index = matchStart + realBytes.Length;
        }

        writer.Write(new byte[] { 0 });
        handler.SetField(NamePlateStringField.Name, writer.WrittenSpan);
    }

    /// <summary>按需缓存全文本模式真实名/显示名的 UTF-8 字节，避免每个名牌都重新编码。</summary>
    private void EnsureBruteBytes(string realName, string displayName)
    {
        if (!string.Equals(this.cachedBruteRealName, realName, StringComparison.Ordinal))
        {
            this.cachedBruteRealName = realName;
            this.bruteRealBytes = Encoding.UTF8.GetBytes(realName);
        }

        if (!string.Equals(this.cachedBruteDisplayName, displayName, StringComparison.Ordinal))
        {
            this.cachedBruteDisplayName = displayName;
            this.bruteDisplayBytes = Encoding.UTF8.GetBytes(displayName);
        }
    }

    /// <summary>3 秒节流；只在确实要打日志时才拼日志字符串。</summary>
    private bool ShouldLogRetainerDiag()
    {
        var now = Environment.TickCount64;
        if (now - this.lastRetainerDiagLog < 3000)
        {
            return false;
        }

        this.lastRetainerDiagLog = now;
        return true;
    }

    public void Dispose()
    {
        this.namePlateGui.OnNamePlateUpdate -= this.OnNamePlateUpdate;
        // 取消订阅后让游戏立刻按原始数据重刷一次名牌，避免卸载瞬间仍停留在上一次改写的名字。
        this.RequestRedraw();
    }
}
