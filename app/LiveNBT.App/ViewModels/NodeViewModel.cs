using System.Collections.ObjectModel;
using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

/// <summary>One row in the NBT tree. Children materialize on first expand.</summary>
public sealed class NodeViewModel : ViewModelBase
{
    private NbtNode _node;
    private bool _isExpanded;
    private bool _isEditing;
    private bool _isSelected;
    private bool _conflictHint;
    private string _flash = "";   // "" | "ok" | "error"
    private bool _materialized;
    private readonly Action<NodeViewModel>? _onExpand;

    public NodeViewModel(string root, string path, NbtNode node, NodeViewModel? parent, string name = "", Action<NodeViewModel>? onExpand = null)
    {
        _onExpand = onExpand;
        Root = root;
        Path = path;
        Name = name;
        Parent = parent;
        _node = node;
        Children = NbtTypes.IsScalar(node.Type) ? null : new ObservableCollection<NodeViewModel>();
        // WPF only renders an expander arrow when Children is non-empty, so a non-empty
        // container gets a placeholder child until first expand materializes the real ones.
        if (Children is not null && ContainerCount(node) > 0)
            Children.Add(new NodeViewModel(root, path + "\0placeholder", new NbtNode(NbtType.String), this, "…"));
    }

    private static int ContainerCount(NbtNode node) => node.Items?.Count ?? node.Children?.Count ?? 0;

    public string Root { get; }
    public string Path { get; }
    public string Name { get; }
    public NodeViewModel? Parent { get; }
    public NbtType Type => _node.Type;
    public NbtNode Node => _node;
    public ObservableCollection<NodeViewModel>? Children { get; }
    public bool CanEdit => NbtTypes.IsScalar(_node.Type);

    // ----- capability flags for the context menu / hotkeys (protocol rules baked in:
    // world: roots are a virtual tree with no add/delete; inventory: has no add) -----
    private bool IsPlaceholder => Name == "…";
    private bool IsPlayerRoot => Root.StartsWith("player:", StringComparison.Ordinal);
    private bool IsInventoryRoot => Root.StartsWith("inventory:", StringComparison.Ordinal);
    private bool IsWholeSlot => IsInventoryRoot && Parent is { Path.Length: 0 };

    /// <summary>Structural container that accepts new children (add/paste/quick-add).</summary>
    public bool CanAddChild => !IsPlaceholder && IsPlayerRoot && _node.Type is NbtType.Compound or NbtType.List;
    public bool CanDelete => !IsPlaceholder && Path.Length > 0 && (IsPlayerRoot || IsWholeSlot);
    public bool CanDuplicate => !IsPlaceholder && IsPlayerRoot &&
        Parent is { } p && p.Type is NbtType.Compound or NbtType.List;
    public bool CanRename => !IsPlaceholder && IsPlayerRoot && Parent?.Type == NbtType.Compound;
    /// <summary>List/array element that can be reordered (rewrites the parent container via set).</summary>
    public bool CanMove => !IsPlaceholder && IsPlayerRoot &&
        Parent?.Type is NbtType.List or NbtType.ByteArray or NbtType.IntArray or NbtType.LongArray;
    /// <summary>Whole-subtree SNBT editing: player paths anywhere; elsewhere only where set works
    /// (scalars on world roots, whole slots on inventory roots).</summary>
    public bool CanEditSnbt => !IsPlaceholder && Path.Length > 0 && (IsPlayerRoot || CanEdit || IsWholeSlot);

    public int IndexInParent => Parent?.Children?.IndexOf(this) ?? -1;

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    /// <summary>Hover detail: full text for long/multiline strings, an element preview for arrays.</summary>
    public string? ToolTipText
    {
        get
        {
            if (_node.Type == NbtType.String && _node.Scalar is { } s && (s.Length > 100 || s.Contains('\n')))
                return s.Length > 2000 ? s[..2000] + " …" : s;
            if (_node.Type is NbtType.ByteArray or NbtType.IntArray or NbtType.LongArray && _node.Items is { Count: > 0 } items)
            {
                var preview = string.Join(", ", items.Take(24).Select(i => i.Scalar));
                return items.Count > 24 ? $"[{preview}, … {items.Count} total]" : $"[{preview}]";
            }
            return null;
        }
    }

    public string TypeGlyph => _node.Type switch
    {
        NbtType.Byte => "B", NbtType.Short => "S", NbtType.Int => "I", NbtType.Long => "L",
        NbtType.Float => "F", NbtType.Double => "D", NbtType.String => "T",
        NbtType.List => "[]", NbtType.Compound => "{}",
        NbtType.ByteArray => "[B]", NbtType.IntArray => "[I]", NbtType.LongArray => "[L]",
        _ => "?",
    };

    public string ValueText => NbtTypes.IsScalar(_node.Type)
        ? _node.Scalar ?? ""
        : $"{ContainerCount(_node)} entries";

    /// <summary>What the row shows: <see cref="ValueText"/>, with line breaks drawn as a return symbol
    /// so a multi-line string stays on one row (the tooltip has the full text), capped in length.</summary>
    public string DisplayText
    {
        get
        {
            string v = ValueText;
            if (_node.Type != NbtType.String) return v;
            if (v.IndexOfAny(['\r', '\n']) >= 0) v = v.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", " \u23CE ");
            return v.Length > 200 ? v[..200] + " …" : v;
        }
    }

    // ----- watching (C34): the root and huge subtrees change every tick and would flood the socket -----

    /// <summary>Subtrees with more values than this cannot be watched (the agent also refuses big ones).</summary>
    public const int WatchNodeLimit = 1000;

    public bool CanWatch => !IsPlaceholder && Path.Length > 0 && CountNodes(_node, WatchNodeLimit + 1) <= WatchNodeLimit;

    /// <summary>Why Watch is off for this row, or null when it is available.</summary>
    public string? WatchBlockedReason =>
        IsPlaceholder ? null
        : Path.Length == 0 ? "The whole root changes every tick. Watch a single value or a small part instead."
        : CanWatch ? null
        : $"Too big to watch live (more than {WatchNodeLimit} values). Watch a smaller part of it.";

    public static int CountNodes(NbtNode node, int cap)
    {
        int count = 0;
        var stack = new Stack<NbtNode>();
        stack.Push(node);
        while (stack.Count > 0 && count < cap)
        {
            NbtNode n = stack.Pop();
            count++;
            if (n.Children is { } kids) foreach (var (_, c) in kids) stack.Push(c);
            else if (n.Items is { } items)
            {
                if (n.Type is NbtType.ByteArray or NbtType.IntArray or NbtType.LongArray) count += items.Count;
                else foreach (var c in items) stack.Push(c);
            }
        }
        return count;
    }

    // ----- filter, live change pulse, inline editor hint -----

    private bool _isFilterMatch;
    /// <summary>The filter text matches this row's name (highlighted).</summary>
    public bool IsFilterMatch { get => _isFilterMatch; set => Set(ref _isFilterMatch, value); }

    private bool _justChanged;
    /// <summary>Flips true when the game changed this value since the last sync; the row pulses once.</summary>
    public bool JustChanged { get => _justChanged; private set => Set(ref _justChanged, value); }

    /// <summary>Off under Reduce motion, and in tests that do not care.</summary>
    public static bool ChangePulseEnabled { get; set; } = true;

    private string? _editError;
    /// <summary>Shown under the inline editor when the typed text is not a valid value (range, decimal dot).</summary>
    public string? EditError { get => _editError; set => Set(ref _editError, value); }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value) && value)
            {
                Materialize();
                _onExpand?.Invoke(this);
            }
        }
    }

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (Set(ref _isEditing, value) && !value) { ConflictHint = false; EditError = null; }
        }
    }

    public bool ConflictHint
    {
        get => _conflictHint;
        private set => Set(ref _conflictHint, value);
    }

    public string Flash
    {
        get => _flash;
        set
        {
            if (value.Length > 0 && _flash == value) { _flash = ""; Raise(); } // force re-fire for repeated flashes
            Set(ref _flash, value);
        }
    }

    /// <summary>Expand without firing the per-node refresh callback, used by bulk expand-all,
    /// where one request per node would be a storm (the 2 s whole-root poll keeps data fresh).</summary>
    public void ExpandSilently()
    {
        if (Children is null || _isExpanded) return;
        _isExpanded = true;
        Materialize();
        Raise(nameof(IsExpanded));
    }

    private void Materialize()
    {
        if (_materialized || Children is null) return;
        _materialized = true;
        Children.Clear();
        if (_node.Children is not null)
        {
            foreach (var (name, child) in _node.Children)
                Children.Add(new NodeViewModel(Root, ChildPath(name), child, this, name, _onExpand));
        }
        else if (_node.Items is not null)
        {
            for (int i = 0; i < _node.Items.Count; i++)
                Children.Add(new NodeViewModel(Root, $"{Path}[{i}]", _node.Items[i], this, $"[{i}]", _onExpand));
        }
    }

    private string ChildPath(string name) => Path.Length == 0 ? name : $"{Path}.{name}";

    /// <summary>Incoming live value for exactly this path. Merges children in place so
    /// descendant expansion/editing state survives 5 Hz watch updates.</summary>
    public void ApplyUpdate(NbtNode fresh)
    {
        NbtNode old = _node;
        bool valueChanged = old.Scalar != fresh.Scalar;
        bool shapeChanged = old.Type != fresh.Type || ContainerCount(old) != ContainerCount(fresh);
        _node = fresh;
        if (IsEditing && valueChanged) ConflictHint = true;
        // raise only what moved: the 2 s poll merges into every materialized row
        if (valueChanged || shapeChanged)
        {
            Raise(nameof(ValueText));
            Raise(nameof(DisplayText));
            Raise(nameof(TypeGlyph));
            Raise(nameof(CanEdit));
            Raise(nameof(ToolTipText));
            Raise(nameof(CanAddChild));
            Raise(nameof(CanEditSnbt));
            if (valueChanged && ChangePulseEnabled && NbtTypes.IsScalar(fresh.Type) && !IsEditing)
            {
                JustChanged = false;   // false then true so the pulse re-runs on every change
                JustChanged = true;
            }
        }
        if (shapeChanged && Children is not null)
        {
            Raise(nameof(CanWatch));
            Raise(nameof(WatchBlockedReason));
        }
        if (!valueChanged && !shapeChanged && fresh.Type is NbtType.ByteArray or NbtType.IntArray or NbtType.LongArray)
            Raise(nameof(ToolTipText));   // same length, maybe other elements: the preview lives in the tooltip
        if (Children is null) return;
        if (!_materialized)
        {
            // not expanded yet: just keep the expander arrow truthful
            if (Children.Count == 0 && ContainerCount(fresh) > 0)
                Children.Add(Placeholder());
            else if (Children.Count == 1 && Children[0].Name == "…" && ContainerCount(fresh) == 0)
                Children.Clear();
            return;
        }
        MergeChildren();
    }

    private NodeViewModel Placeholder() =>
        new(Root, Path + "\0placeholder", new NbtNode(NbtType.String), this, "…");

    /// <summary>Reconcile materialized child VMs against _node: update survivors in place
    /// (recursing), add new entries, drop removed ones, and reorder to match. Compounds match by
    /// NAME, lists/arrays by index.</summary>
    private void MergeChildren()
    {
        if (Children is null) return;
        if (_node.Children is not null)
        {
            // Match by NAME, not position. Vanilla can reorder a compound's keys or insert new ones
            // when it re-serializes (e.g. an item reload after an inventory edit); positional
            // matching would then REPLACE every child past the first change, collapsing anything
            // expanded. Reusing the same VM for a surviving key keeps its expansion/selection state.
            var byName = new Dictionary<string, NodeViewModel>(StringComparer.Ordinal);
            foreach (var vm in Children) byName.TryAdd(vm.Name, vm);

            var desired = new List<NodeViewModel>(_node.Children.Count);
            foreach (var (name, childNode) in _node.Children)
            {
                if (byName.TryGetValue(name, out var existing) && existing.Type == childNode.Type)
                {
                    existing.ApplyUpdate(childNode);       // recurses; preserves this subtree's state
                    desired.Add(existing);
                }
                else
                {
                    desired.Add(new NodeViewModel(Root, ChildPath(name), childNode, this, name, _onExpand));
                }
            }
            ReconcileOrder(desired);
        }
        else if (_node.Items is not null)
        {
            // lists/arrays are positional: elements have no stable name identity
            for (int i = 0; i < _node.Items.Count; i++)
            {
                if (i < Children.Count && Children[i].Type == _node.Items[i].Type)
                {
                    Children[i].ApplyUpdate(_node.Items[i]);
                }
                else
                {
                    var replacement = new NodeViewModel(Root, $"{Path}[{i}]", _node.Items[i], this, $"[{i}]", _onExpand);
                    if (i < Children.Count) Children[i] = replacement;
                    else Children.Add(replacement);
                }
            }
            while (Children.Count > _node.Items.Count) Children.RemoveAt(Children.Count - 1);
        }
    }

    /// <summary>Rearrange the Children collection in place to match <paramref name="desired"/> by
    /// reference, moving/inserting existing VM instances (never rebuilding them) so WPF keeps each
    /// row's expansion. Trailing VMs no longer present are trimmed.</summary>
    private void ReconcileOrder(List<NodeViewModel> desired)
    {
        if (Children is null) return;
        for (int i = 0; i < desired.Count; i++)
        {
            NodeViewModel want = desired[i];
            if (i < Children.Count && ReferenceEquals(Children[i], want)) continue;
            int current = Children.IndexOf(want);            // reference equality (no Equals override)
            if (current >= 0) Children.Move(current, i);
            else Children.Insert(i, want);                   // i <= Children.Count holds (prefix is filled)
        }
        while (Children.Count > desired.Count) Children.RemoveAt(Children.Count - 1);
    }

    /// <summary>Walk this subtree for a descendant by its full path; null if not materialized/found.</summary>
    public NodeViewModel? FindByPath(string path)
    {
        if (path == Path) return this;
        if (Children is null) return null;
        foreach (var child in Children)
        {
            if (path == child.Path || path.StartsWith(child.Path + ".", StringComparison.Ordinal)
                || path.StartsWith(child.Path + "[", StringComparison.Ordinal))
            {
                var hit = child.FindByPath(path);
                if (hit is not null) return hit;
            }
        }
        return null;
    }
}
