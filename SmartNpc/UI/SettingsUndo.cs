using System.Reflection;

namespace SmartNpc.UI;

/// <summary>只记录设置窗口内的编辑。保留原始可空值和分组继承开关，不从运行时的合并值反推。</summary>
internal sealed class SettingsUndo
{
    // Configuration 除了副槽列表，持久化属性均为标量。反射只在编辑、检查冲突时使用。
    private static PropertyInfo[] Fields(Type type) => type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where(p => p.CanRead && p.CanWrite && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
        .ToArray();

    private static readonly PropertyInfo[] Main = Fields(typeof(Configuration));
    private static readonly PropertyInfo[] Sub = Fields(typeof(SubNpcSetting));

    internal sealed record Change(int Slot, PropertyInfo Field, object? Before, object? After);

    private sealed class Snapshot
    {
        internal readonly ulong Player;
        private readonly object[] _targets;
        private readonly object?[][] _values;

        internal Snapshot(Configuration config, ulong player)
        {
            Player = player;
            _targets = [config, ..config.SubNpcs];
            _values = new object?[_targets.Length][];
            for (int i = 0; i < _targets.Length; i++)
            {
                var fields = i == 0 ? Main : Sub;
                var values = _values[i] = new object?[fields.Length];
                for (int j = 0; j < fields.Length; j++)
                    values[j] = fields[j].GetValue(_targets[i]);
            }
        }

        internal bool SameProfile(Configuration config, ulong player)
        {
            if (Player != player || !ReferenceEquals(config, _targets[0]) ||
                config.SubNpcs.Count != _targets.Length - 1) return false;
            for (int i = 1; i < _targets.Length; i++)
                if (!ReferenceEquals(config.SubNpcs[i - 1], _targets[i])) return false;
            return true;
        }

        internal List<Change> ChangesFrom(Snapshot before)
        {
            List<Change> changes = [];
            for (int i = 0; i < _targets.Length; i++)
            {
                var fields = i == 0 ? Main : Sub;
                for (int j = 0; j < fields.Length; j++)
                {
                    var old = before._values[i][j];
                    var value = _values[i][j];
                    if (!Equals(old, value)) changes.Add(new(i, fields[j], old, value));
                }
            }
            return changes;
        }

        // 先验证整份配置，再原位回写差异。跨字段限制（如跟随距离）也不能在预览后悄悄变化。
        internal bool Matches(Configuration config, ulong player)
        {
            if (!SameProfile(config, player)) return false;
            for (int i = 0; i < _targets.Length; i++)
            {
                var fields = i == 0 ? Main : Sub;
                for (int j = 0; j < fields.Length; j++)
                    if (!Equals(fields[j].GetValue(_targets[i]), _values[i][j])) return false;
            }
            return true;
        }
    }

    internal sealed record Entry(string Target, string Label, IReadOnlyList<Change> Changes)
    {
        internal string Title => $"{Target} · {Label}";
    }
    private Snapshot? _baseline, _start, _expected;
    private long _revision;
    private int _frame;
    private uint _active;
    internal Entry? Last { get; private set; }

    internal void Begin(Configuration config, ulong player, long revision, int frame)
    {
        if (player == 0) { Clear(); return; }
        if (_baseline == null || !_baseline.SameProfile(config, player))
        {
            Clear();
            _baseline = new(config, player);
        }
        else if (_revision != revision || frame != _frame + 1)
        {
            // 面板外的指令、关闭再开、或停顿中的自动保存。保存未改变数值时仍是同一次拖动。
            if (frame != _frame + 1 || !_baseline.Matches(config, player)) _start = null;
            _baseline = new(config, player);
        }
        _revision = revision;
        _frame = frame;
    }

    internal void End(Configuration config, long revision, uint active, string? action, string area)
    {
        if (_baseline == null) return;
        if (active == 0 || active != _active || action != null) _start = null;
        _active = active;
        if (revision == _revision) return;
        _revision = revision;
        var before = _baseline;
        var after = _baseline = new Snapshot(config, before.Player);
        if (!before.SameProfile(config, before.Player)) { Clear(); return; }
        var changes = after.ChangesFrom(before);
        if (changes.Count == 0) return;

        // 使用控件的活动 ID，松手后再拖同一个滑块是新的一步。文字输入在失焦前同样合并。
        if (_start != null) changes = after.ChangesFrom(_start);
        else if (active != 0 && action == null) _start = before;
        if (changes.Count == 0) { Last = null; _expected = null; return; }

        int slot = changes[0].Slot;
        var target = slot > 0 ? $"副 {slot}" : changes[0].Field.Name == nameof(Configuration.JoinSocial) ? "主 NPC" : area;
        var label = action ?? UndoLabels.Name(changes[0].Field.Name);
        if (action == null && changes.Count > 1) label += $" 等 {changes.Count} 项";
        Last = new(target, label, changes);
        _expected = after;
    }

    internal bool CanRestore(Configuration config, ulong player, Entry entry) =>
        ReferenceEquals(entry, Last) && _expected?.Matches(config, player) == true;

    internal bool Restore(Configuration config, ulong player, Entry entry)
    {
        if (!CanRestore(config, player, entry)) return false;
        foreach (var c in entry.Changes)
        {
            object target = c.Slot == 0 ? config : config.SubNpcs[c.Slot - 1];
            c.Field.SetValue(target, c.Before);
        }
        Clear();
        return true;
    }

    internal void Clear()
    {
        Last = null;
        _baseline = _start = _expected = null;
        _active = 0;
    }
}
