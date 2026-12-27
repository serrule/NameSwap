namespace NameSwap.Modules;

/// <summary>
/// 记录被 NameSwap 改写过的 UI 文本节点及其原文/改写后内容：
/// 游戏不会主动重写已经写入的节点（如小队列表、对话、角色窗口），插件卸载/禁用时如果直接放手，
/// 这些节点会停留在显示名上。这里保存每个节点的最后一次改写对，在卸载时按仍打开的同名窗口恢复原文；
/// 恢复前会比对节点当前内容仍等于改写后内容，避免覆盖游戏后来写入的新文本。
/// </summary>
internal sealed class TextRestoreRegistry
{
    private const int MaxTrackedAddons = 256;
    private const int MaxTrackedNodesPerAddon = 512;

    internal readonly record struct NodeRecord(byte[] Original, byte[] Replaced);

    internal sealed class AddonEntry
    {
        public required string AddonName { get; init; }

        public Dictionary<nint, NodeRecord> Nodes { get; } = new();
    }

    private readonly Dictionary<nint, AddonEntry> addons = new();

    public void Record(nint addon, string addonName, nint textNode, ReadOnlySpan<byte> original, ReadOnlySpan<byte> replaced)
    {
        if (addon == 0 || textNode == 0 || string.IsNullOrEmpty(addonName))
        {
            return;
        }

        original = TrimTrailingNull(original);
        replaced = TrimTrailingNull(replaced);
        if (original.IsEmpty || replaced.IsEmpty || original.SequenceEqual(replaced))
        {
            return;
        }

        if (!this.addons.TryGetValue(addon, out var entry))
        {
            if (this.addons.Count >= MaxTrackedAddons)
            {
                return;
            }

            entry = new AddonEntry { AddonName = addonName };
            this.addons.Add(addon, entry);
        }

        if (!entry.Nodes.ContainsKey(textNode) && entry.Nodes.Count >= MaxTrackedNodesPerAddon)
        {
            return;
        }

        if (entry.Nodes.TryGetValue(textNode, out var existing) &&
            existing.Original.AsSpan().SequenceEqual(original) &&
            existing.Replaced.AsSpan().SequenceEqual(replaced))
        {
            return;
        }

        entry.Nodes[textNode] = new NodeRecord(original.ToArray(), replaced.ToArray());
    }

    public void RemoveAddon(nint addon)
    {
        this.addons.Remove(addon);
    }

    public void Clear()
    {
        this.addons.Clear();
    }

    public IEnumerable<KeyValuePair<nint, AddonEntry>> Enumerate()
    {
        return this.addons;
    }

    internal static ReadOnlySpan<byte> TrimTrailingNull(ReadOnlySpan<byte> bytes)
    {
        var length = bytes.Length;
        while (length > 0 && bytes[length - 1] == 0)
        {
            length--;
        }

        return bytes[..length];
    }
}
