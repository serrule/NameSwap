using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

using Dalamud.Hooking;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace NameSwap.Modules;

/// <summary>
/// 全文本模式（Mode = AllText）使用：挂接 AtkTextNode.SetText，
/// 只要游戏往任意文本节点写入的文字里包含本地玩家真实名的片段，就直接把它替换成全局显示名。
/// 覆盖所有游戏窗口文本（包括怪物相关提示、未单独列出的窗口、PvP 结算面板等）。
/// 替换在 UTF-8 字节层面进行，只改真实名对应的字节，其余字节（包括游戏 UI 文本里的控制/格式载荷字节）原样保留，
/// 避免把带格式载荷的文本（例如聊天记录）重新编码后写坏。
/// 一般模式或显示名为空/与真名相同时直接透传原函数，不做任何修改。
/// </summary>
internal sealed unsafe class TextReplaceModule : IDisposable
{
    private static readonly byte[][] AllowedNamePrefixesUtf8 =
    [
        .. new[] { "雇员", "玩家", "角色", "队员", "队友", "好友", "部队" }.Select(Encoding.UTF8.GetBytes),
    ];

    private const long NormalPairsRefreshIntervalMs = 100;

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void SetTextDelegate(AtkTextNode* thisPtr, byte* str);

    private readonly IPluginLog log;
    private readonly Func<(string RealName, string DisplayName)?> getReplacement;
    private readonly Func<IReadOnlyList<(string Target, string Replacement)>> getNormalRetainerPairs;
    private readonly Func<IReadOnlyList<(string Target, string Replacement)>> getNormalUnknownWindowProbePairs;
    private readonly Action<nint, string>? markUnknownAddonDirty;
    private readonly TextRestoreRegistry restoreRegistry;
    private readonly Hook<SetTextDelegate>? hook;
    private string? cachedRealName;
    private string? cachedDisplayName;
    private byte[]? realNameBytes;
    private byte[]? displayNameBytes;
    private List<(byte[] Real, byte[] Display)> normalPairs = new();
    private List<(byte[] Real, byte[] Display)> normalUnknownWindowProbePairs = new();
    private bool normalPairsDirty = true;
    private long lastNormalPairsRefresh;
    private long lastLogTick;
    private int pendingLogCount;
    private long lastRetainerLogTick;
    private int pendingRetainerLogCount;
    private string lastRetainerAddonName = string.Empty;

    public TextReplaceModule(
        IGameInteropProvider interop,
        IPluginLog log,
        Func<(string RealName, string DisplayName)?> getReplacement,
        Func<IReadOnlyList<(string Target, string Replacement)>> getNormalRetainerPairs,
        Func<IReadOnlyList<(string Target, string Replacement)>> getNormalUnknownWindowProbePairs,
        Action<nint, string>? markUnknownAddonDirty,
        TextRestoreRegistry restoreRegistry)
    {
        this.log = log;
        this.getReplacement = getReplacement;
        this.getNormalRetainerPairs = getNormalRetainerPairs;
        this.getNormalUnknownWindowProbePairs = getNormalUnknownWindowProbePairs;
        this.markUnknownAddonDirty = markUnknownAddonDirty;
        this.restoreRegistry = restoreRegistry;

        try
        {
            this.hook = interop.HookFromAddress<SetTextDelegate>(
                (nint)AtkTextNode.MemberFunctionPointers.SetText,
                this.Detour);
            this.hook.Enable();
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 文本 Hook 初始化失败。");
        }
    }

    /// <summary>配置或雇员名变化后让一般模式的雇员相关窗口替换缓存立即失效。</summary>
    public void InvalidateNormalRetainerCache()
    {
        this.normalPairsDirty = true;
    }

    private void Detour(AtkTextNode* thisPtr, byte* str)
    {
        if (this.hook == null || thisPtr == null || str == null)
        {
            this.hook?.Original(thisPtr, str);
            return;
        }

        try
        {
            var pair = this.GetBytePair();
            if (pair != null)
            {
                var source = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(str);
                if (source.IndexOf(pair.Value.Real) >= 0)
                {
                    var replaced = ReplaceAll(source, pair.Value.Real, pair.Value.Display);
                    if (TryGetOwningAddon(thisPtr, out var ownerAddonPtr, out var ownerAddonName))
                    {
                        this.restoreRegistry.Record(ownerAddonPtr, ownerAddonName, (nint)thisPtr, source, replaced.AsSpan(0, replaced.Length - 1));
                    }

                    fixed (byte* replacedPtr = replaced)
                    {
                        this.hook.Original(thisPtr, replacedPtr);
                    }

                    // 原生 SetText 会把入参指针记到 OriginalTextPointer，改为指向节点自身的文本缓冲，避免悬空指针
                    // （与 FFXIVClientStructs 的 SetText(string) 包装做法一致）。
                    thisPtr->OriginalTextPointer = thisPtr->NodeText.StringPtr;

                    this.LogThrottled(source, replaced.AsSpan(0, replaced.Length - 1));
                    return;
                }
            }

            // 一般模式：雇员相关窗口（雇员列表、雇员指令菜单、雇员装备/状态、出售记录、金币管理等）
            // 在游戏写入文本的当下就替换，避免列表项渲染器节点未被 PreDraw 扫到或稍后被游戏重写。
            // 其他未分类窗口（如公寓选择房间的所有者列表）不在钩子里直接改写，只标记为脏，
            // 由 AddonTextModule 在下一次 PreDraw 按整句边界替换一次。两种模式下都要有可用的替换对才继续。
            this.EnsureNormalPairs();
            if (this.normalPairs.Count > 0 || this.normalUnknownWindowProbePairs.Count > 0)
            {
                var source = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(str);
                if (TryGetOwningAddon(thisPtr, out var addonPtr, out var addonName))
                {
                    if (addonName.Contains("Retainer", StringComparison.OrdinalIgnoreCase))
                    {
                        if (this.normalPairs.Count > 0 && ContainsAnyTarget(source, this.normalPairs))
                        {
                            var replaced = ReplaceNamesWithBoundaries(source, this.normalPairs);
                            if (replaced != null)
                            {
                                this.restoreRegistry.Record(addonPtr, addonName, (nint)thisPtr, source, replaced.AsSpan(0, replaced.Length - 1));
                                fixed (byte* replacedPtr = replaced)
                                {
                                    this.hook.Original(thisPtr, replacedPtr);
                                }

                                thisPtr->OriginalTextPointer = thisPtr->NodeText.StringPtr;
                                this.lastRetainerAddonName = addonName;
                                this.LogRetainerThrottled(source, replaced.AsSpan(0, replaced.Length - 1));
                                return;
                            }
                        }
                    }
                    else if (this.normalUnknownWindowProbePairs.Count > 0 &&
                             ContainsAnyTarget(source, this.normalUnknownWindowProbePairs))
                    {
                        this.markUnknownAddonDirty?.Invoke(addonPtr, addonName);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[NameSwap] 文本替换异常。");
        }

        this.hook.Original(thisPtr, str);
    }

    /// <summary>找出文本节点所属窗口的指针与窗口名（窗口名位于 AtkUnitBase + 0x8 的 C 字符串）。</summary>
    private static bool TryGetOwningAddon(AtkTextNode* textNode, out nint addonPtr, out string addonName)
    {
        addonPtr = 0;
        addonName = string.Empty;
        var unitManager = RaptureAtkUnitManager.Instance();
        if (unitManager == null)
        {
            return false;
        }

        var addon = unitManager->GetAddonByNode((AtkResNode*)textNode);
        if (addon == null)
        {
            return false;
        }

        var namePtr = (byte*)addon + 0x8;
        var length = 0;
        while (length < 32 && namePtr[length] != 0)
        {
            length++;
        }

        if (length == 0)
        {
            return false;
        }

        addonPtr = (nint)addon;
        addonName = Encoding.UTF8.GetString(namePtr, length);
        return true;
    }

    /// <summary>
    /// 按 100ms 节流刷新一般模式的 UTF-8 替换对：雇员相关窗口用「雇员名 + 玩家名」，
    /// 未分类窗口探测用「雇员名（雇员列表开启时）+ 玩家名（其他窗口开启时）」。
    /// </summary>
    private void EnsureNormalPairs()
    {
        var now = Environment.TickCount64;
        if (!this.normalPairsDirty && now - this.lastNormalPairsRefresh < NormalPairsRefreshIntervalMs)
        {
            return;
        }

        this.normalPairsDirty = false;
        this.lastNormalPairsRefresh = now;
        this.normalPairs = EncodeNormalPairs(this.getNormalRetainerPairs());
        this.normalUnknownWindowProbePairs = EncodeNormalPairs(this.getNormalUnknownWindowProbePairs());
    }

    private static List<(byte[] Real, byte[] Display)> EncodeNormalPairs(
        IReadOnlyList<(string Target, string Replacement)> sourcePairs)
    {
        if (sourcePairs.Count == 0)
        {
            return new List<(byte[] Real, byte[] Display)>();
        }

        var encoded = new List<(byte[] Real, byte[] Display)>(sourcePairs.Count);
        foreach (var item in sourcePairs)
        {
            if (string.IsNullOrEmpty(item.Target) || string.IsNullOrEmpty(item.Replacement))
            {
                continue;
            }

            encoded.Add((Encoding.UTF8.GetBytes(item.Target), Encoding.UTF8.GetBytes(item.Replacement)));
        }

        encoded.Sort((a, b) => b.Real.Length.CompareTo(a.Real.Length));
        return encoded;
    }

    private static bool ContainsAnyTarget(ReadOnlySpan<byte> source, List<(byte[] Real, byte[] Display)> pairs)
    {
        foreach (var pair in pairs)
        {
            if (pair.Real.Length > 0 && source.IndexOf(pair.Real) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// UTF-8 字节层面按整名边界替换（保留其余字节不变，追加 0 结尾）。
    /// 左边界：开头、非文字字符或系统提示常见前缀词；右边界：不紧跟 ASCII 字母/数字/下划线。
    /// </summary>
    private static byte[]? ReplaceNamesWithBoundaries(
        ReadOnlySpan<byte> source,
        List<(byte[] Real, byte[] Display)> ordered)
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

            (byte[] Real, byte[] Display)? matched = null;
            foreach (var pair in ordered)
            {
                var length = pair.Real.Length;
                if (length == 0 || index + length > source.Length)
                {
                    continue;
                }

                if (!source.Slice(index, length).SequenceEqual(pair.Real) ||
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
                writer.Write(matched.Value.Display);
                index += matched.Value.Real.Length;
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

    private static bool IsRightBoundaryOk(ReadOnlySpan<byte> source, int endIndex)
    {
        if (endIndex >= source.Length)
        {
            return true;
        }

        var next = source[endIndex];
        if (next < 0x80 &&
            ((next >= 'A' && next <= 'Z') || (next >= 'a' && next <= 'z') || (next >= '0' && next <= '9') || next == '_'))
        {
            return false;
        }

        return true;
    }

    private (byte[] Real, byte[] Display)? GetBytePair()
    {
        var pair = this.getReplacement();
        if (pair == null)
        {
            return null;
        }

        if (!string.Equals(this.cachedRealName, pair.Value.RealName, StringComparison.Ordinal) ||
            !string.Equals(this.cachedDisplayName, pair.Value.DisplayName, StringComparison.Ordinal))
        {
            this.cachedRealName = pair.Value.RealName;
            this.cachedDisplayName = pair.Value.DisplayName;
            this.realNameBytes = Encoding.UTF8.GetBytes(pair.Value.RealName);
            this.displayNameBytes = Encoding.UTF8.GetBytes(pair.Value.DisplayName);
        }

        if (this.realNameBytes == null || this.realNameBytes.Length == 0 || this.displayNameBytes == null)
        {
            return null;
        }

        return (this.realNameBytes, this.displayNameBytes);
    }

    /// <summary>在原始字节中把所有 search 替换为 replacement，保留其余字节原样，并追加字符串结尾 0。</summary>
    private static byte[] ReplaceAll(ReadOnlySpan<byte> source, ReadOnlySpan<byte> search, ReadOnlySpan<byte> replacement)
    {
        var count = 0;
        var scan = 0;
        while (scan <= source.Length - search.Length)
        {
            var found = source[scan..].IndexOf(search);
            if (found < 0)
            {
                break;
            }

            count++;
            scan += found + search.Length;
        }

        var newLength = source.Length + (count * (replacement.Length - search.Length));
        var result = new byte[newLength + 1];

        var sourcePos = 0;
        var destPos = 0;
        while (true)
        {
            var found = source[sourcePos..].IndexOf(search);
            if (found < 0)
            {
                source[sourcePos..].CopyTo(result.AsSpan(destPos));
                destPos += source.Length - sourcePos;
                break;
            }

            var matchPos = sourcePos + found;
            source[sourcePos..matchPos].CopyTo(result.AsSpan(destPos));
            destPos += matchPos - sourcePos;

            replacement.CopyTo(result.AsSpan(destPos));
            destPos += replacement.Length;

            sourcePos = matchPos + search.Length;
        }

        // result[newLength] 保持为 0，作为 C 字符串结尾。
        _ = destPos;
        return result;
    }

    private void LogThrottled(ReadOnlySpan<byte> oldBytes, ReadOnlySpan<byte> newBytes)
    {
        var now = Environment.TickCount64;
        this.pendingLogCount++;
        if (now - this.lastLogTick < 3000)
        {
            return;
        }

        this.lastLogTick = now;
        this.log.Information($"[NameSwap] 全文本模式：已替换 {this.pendingLogCount} 处文本（例：{ToLogPreview(oldBytes)} -> {ToLogPreview(newBytes)}）。");
        this.pendingLogCount = 0;
    }

    private void LogRetainerThrottled(ReadOnlySpan<byte> oldBytes, ReadOnlySpan<byte> newBytes)
    {
        var now = Environment.TickCount64;
        this.pendingRetainerLogCount++;
        if (now - this.lastRetainerLogTick < 3000)
        {
            return;
        }

        this.lastRetainerLogTick = now;
        this.log.Information($"[NameSwap] 一般模式：雇员相关窗口（{this.lastRetainerAddonName}）已替换 {this.pendingRetainerLogCount} 处文本（例：{ToLogPreview(oldBytes)} -> {ToLogPreview(newBytes)}）。");
        this.pendingRetainerLogCount = 0;
    }

    /// <summary>把原始字节变成可安全写入日志的短预览：控制字节替换成点号，不做重新编码回写。</summary>
    private static string ToLogPreview(ReadOnlySpan<byte> bytes)
    {
        const int MaxBytes = 24;
        var take = Math.Min(bytes.Length, MaxBytes);
        var copy = new byte[take];
        for (var i = 0; i < take; i++)
        {
            var b = bytes[i];
            copy[i] = b < 0x20 || b == 0x7F ? (byte)'.' : b;
        }

        var text = Encoding.UTF8.GetString(copy);
        return bytes.Length > MaxBytes ? text + "…" : text;
    }

    public void Dispose()
    {
        this.hook?.Dispose();
    }
}
