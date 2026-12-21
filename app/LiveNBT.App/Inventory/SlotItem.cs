using System.Collections.ObjectModel;
using System.Collections.Specialized;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;
using static LiveNBT.App.Inventory.InventoryNbt;

namespace LiveNBT.App.Inventory;

public sealed record Enchantment(string Id, int Level)
{
    /// <summary>"Sharpness V".</summary>
    public string Label => ItemStacks.EnchantLabel(Id, Level);
}

/// <summary>What a background refresh did to a slot.</summary>
public enum SlotRefresh { Unchanged, Updated, KeptDraft, Conflict }

/// <summary>
/// One slot's editable item state. The editable fields (<see cref="ItemId"/>, <see cref="Count"/>,
/// <see cref="Enchantments"/>) are a draft over the value last read from the game. Live refresh
/// updates the draft only while it has no unapplied edits; with edits it keeps them and, when the
/// game changed the slot meanwhile, flags <see cref="ChangedInGame"/> instead of overwriting.
/// </summary>
public sealed class SlotItem : ViewModelBase
{
    public const string EnchComponent = "minecraft:enchantments";
    public const string MaxStackComponent = "minecraft:max_stack_size";

    private string _itemId = "";
    private int _count = 1;
    private bool _loading;
    private bool _isDirty;
    private bool _changedInGame;

    /// <summary>The game's value the draft is based on, as SNBT (empty for an empty slot).</summary>
    private string _baseKey = "";
    /// <summary>The draft as built right after loading; the draft is dirty when it builds to something else.</summary>
    private string _loadedDraftKey = "";
    /// <summary>The newest game value seen while the draft had edits (shown by "Use game value").</summary>
    private NbtNode? _gameValue;
    private NbtNode? _baseValue;

    public SlotItem(int slotNumber)
    {
        SlotNumber = slotNumber;
        Enchantments.CollectionChanged += OnEnchantmentsChanged;
    }

    public int SlotNumber { get; }

    private bool _isSelected;
    /// <summary>This slot is the one open in the editor panel (drawn with an accent outline).</summary>
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    /// <summary>Set by the view model when an Apply or Clear of this slot succeeds (guards against a stale refresh).</summary>
    public int LastApplyGeneration { get; set; }
    public bool IsEmpty => _itemId.Length == 0;
    public string ItemId { get => _itemId; set { if (Set(ref _itemId, value)) { Raise(nameof(IsEmpty)); RaiseDerived(); } } }
    public int Count { get => _count; set { if (Set(ref _count, value)) RaiseDerived(); } }
    public ObservableCollection<Enchantment> Enchantments { get; } = [];

    /// <summary>The draft differs from what was last read from (or applied to) the game.</summary>
    public bool IsDirty { get => _isDirty; private set => Set(ref _isDirty, value); }

    /// <summary>The draft has edits AND the game changed this slot since they started.</summary>
    public bool ChangedInGame { get => _changedInGame; private set { if (Set(ref _changedInGame, value)) Raise(nameof(GameValueText)); } }

    /// <summary>"Now 12 Cooked Beef" or "Now empty": what the game holds, for the conflict banner.</summary>
    public string GameValueText => ChangedInGame ? "Now " + Describe(_gameValue) : "";

    /// <summary>Head, Chest, Legs, Feet, Offhand for the special slots; null for the grid.</summary>
    public string? SlotLabel => SlotNumber switch
    {
        39 => "Head", 38 => "Chest", 37 => "Legs", 36 => "Feet", 40 => "Offhand", _ => null,
    };

    /// <summary>"Slot 4" or "Head (slot 39)", and "Hotbar 5" for 0..8.</summary>
    public string SlotTitle => SlotLabel is { } l ? $"{l} (slot {SlotNumber})"
        : SlotNumber is >= 0 and <= 8 ? $"Hotbar {SlotNumber + 1} (slot {SlotNumber})" : $"Slot {SlotNumber}";

    /// <summary>The item's own max_stack_size component, else the vanilla stack size.</summary>
    public int MaxStack
    {
        get
        {
            if (ReadInt(_otherComponents?.Child(MaxStackComponent)) is { } own && own is >= 1 and <= 99) return own;
            return ItemStacks.MaxStack(_itemId);
        }
    }

    public bool OverStack => !IsEmpty && Count > MaxStack;
    public string CountHint => IsEmpty ? "" : $"of {MaxStack}";

    /// <summary>"Diamond Sword", or "Empty".</summary>
    public string DisplayName => IsEmpty ? "Empty" : InventoryNaming.Prettify(_itemId);

    /// <summary>Tile tooltip: name, full id, count of max, enchantments, and the draft state.</summary>
    public string Tooltip
    {
        get
        {
            var lines = new List<string>();
            if (IsEmpty) lines.Add(SlotLabel is { } l ? $"{l} slot: empty" : "Empty");
            else
            {
                lines.Add(InventoryNaming.Prettify(_itemId));
                lines.Add(_itemId);
                lines.Add($"Count {Count} of {MaxStack}" + (OverStack ? " (above the normal stack size)" : ""));
                foreach (Enchantment e in Enchantments) lines.Add(e.Label);
                if (_otherComponents?.Children is { Count: > 0 } other) lines.Add($"{other.Count} more component{(other.Count == 1 ? "" : "s")}");
            }
            lines.Add(SlotTitle);
            if (ChangedInGame) lines.Add("Changed in game while you edit. Open the slot to choose.");
            else if (IsDirty) lines.Add("Unapplied changes. Apply to send them to the game.");
            return string.Join("\n", lines);
        }
    }

    /// <summary>Components other than enchantments, preserved verbatim across edits.</summary>
    private NbtNode? _otherComponents;

    /// <summary>Replace the draft with a game value (first load, refresh with no edits, Revert, Use game value).</summary>
    public void LoadFrom(NbtNode? itemNode)
    {
        _baseValue = Normalize(itemNode);
        _baseKey = Key(_baseValue);
        _gameValue = null;
        LoadDraft(_baseValue);
        _loadedDraftKey = DraftKey();
        ChangedInGame = false;
        IsDirty = false;
        RaiseDerived();
    }

    /// <summary>
    /// A background refresh: take the game's value when there are no edits; with edits, keep them
    /// and flag <see cref="ChangedInGame"/> when the game moved away from the value they started from.
    /// </summary>
    public SlotRefresh Refresh(NbtNode? itemNode)
    {
        NbtNode? incoming = Normalize(itemNode);
        string key = Key(incoming);
        if (!IsDirty)
        {
            if (key == _baseKey) return SlotRefresh.Unchanged;
            LoadFrom(incoming);
            return SlotRefresh.Updated;
        }
        if (key == _baseKey)
        {
            // the game went back to the value the edit started from
            _gameValue = null;
            ChangedInGame = false;
            return SlotRefresh.KeptDraft;
        }
        _gameValue = incoming;
        ChangedInGame = true;
        Raise(nameof(GameValueText));
        Raise(nameof(Tooltip));
        return SlotRefresh.Conflict;
    }

    /// <summary>Drop the edits and show what the game holds now.</summary>
    public void Revert() => LoadFrom(ChangedInGame ? _gameValue : _baseValue);

    /// <summary>What the game holds in this slot as last read (null when empty): the value an undo of
    /// the next Apply or Clear puts back.</summary>
    public NbtNode? GameValue => ChangedInGame ? _gameValue : _baseValue;

    /// <summary>The edits reached the game: they are the new base.</summary>
    public void MarkApplied()
    {
        NbtNode? sent = BuildItemNode();
        _baseValue = sent;
        _baseKey = Key(sent);
        _gameValue = null;
        _loadedDraftKey = DraftKey();
        ChangedInGame = false;
        IsDirty = false;
        RaiseDerived();
    }

    /// <summary>Put an item into the draft (paste, duplicate, clear) without touching the base.</summary>
    public void SetDraft(NbtNode? itemNode)
    {
        LoadDraft(Normalize(itemNode));
        UpdateDirty();
        RaiseDerived();
    }

    public void ChangeCount(int delta) => Count = Math.Clamp(Count + delta, 1, 99);
    public void FillToMax() { if (!IsEmpty) Count = MaxStack; }

    private void LoadDraft(NbtNode? itemNode)
    {
        _loading = true;
        try
        {
            Enchantments.Clear();
            _otherComponents = null;
            NbtNode? id = itemNode?.Child("id");
            if (itemNode is null || id is null)
            {
                ItemId = "";
                Count = 1;
                return;
            }
            ItemId = id.Scalar ?? "";
            Count = ReadInt(itemNode.Child("count")) ?? 1;

            NbtNode? components = itemNode.Child("components");
            if (components is { Children: { } comps })
            {
                var kept = new List<KeyValuePair<string, NbtNode>>();
                foreach (var (key, value) in comps)
                {
                    if (key == EnchComponent) ReadEnchantments(value);
                    else kept.Add(new(key, value));
                }
                if (kept.Count > 0) _otherComponents = Compound(kept);
            }
        }
        finally { _loading = false; }
    }

    private void ReadEnchantments(NbtNode enchComponent)
    {
        // assumed 26.1.2 shape: { levels: { "<id>": <int> } }, tolerate a flat map too
        NbtNode levels = enchComponent.Child("levels") ?? enchComponent;
        if (levels.Children is null) return;
        foreach (var (id, lvl) in levels.Children)
            Enchantments.Add(new Enchantment(id, ReadInt(lvl) ?? 1));
    }

    /// <summary>The item compound to `set`, or null when the slot is empty (caller `delete`s).</summary>
    public NbtNode? BuildItemNode()
    {
        if (IsEmpty) return null;
        var children = new List<KeyValuePair<string, NbtNode>>
        {
            new("id", Str(ItemId)),
            new("count", Int(Math.Clamp(Count, 1, 99))),
        };
        NbtNode? components = BuildComponents();
        if (components is not null) children.Add(new("components", components));
        return Compound(children);
    }

    private NbtNode? BuildComponents()
    {
        var comps = new List<KeyValuePair<string, NbtNode>>();
        if (_otherComponents?.Children is { } other) comps.AddRange(other);
        if (Enchantments.Count > 0) comps.Add(new(EnchComponent, BuildEnchantmentsComponent()));
        return comps.Count > 0 ? Compound(comps) : null;
    }

    /// <summary>The single place the enchantments component shape lives (see Task 14).</summary>
    public NbtNode BuildEnchantmentsComponent()
    {
        // 26.1.2: the enchantments component is a flat { "<id>": <level> } map; level codec is intRange(1,255).
        return Compound(Enchantments.Select(e =>
            new KeyValuePair<string, NbtNode>(e.Id, Int(Math.Clamp(e.Level, 1, 255)))).ToList());
    }

    private void OnEnchantmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_loading) return;
        RaiseDerived();
    }

    private void RaiseDerived()
    {
        if (_loading) return;
        UpdateDirty();
        Raise(nameof(MaxStack));
        Raise(nameof(OverStack));
        Raise(nameof(CountHint));
        Raise(nameof(DisplayName));
        Raise(nameof(Tooltip));
    }

    private void UpdateDirty()
    {
        bool dirty = DraftKey() != _loadedDraftKey;
        IsDirty = dirty;
        if (!dirty && ChangedInGame)
        {
            // edits undone by hand while the game had moved: show the game's value
            NbtNode? latest = _gameValue;
            LoadFrom(latest);
        }
    }

    private string DraftKey() => Key(BuildItemNode());

    /// <summary>An empty compound or a node without an id is an empty slot.</summary>
    private static NbtNode? Normalize(NbtNode? node) => node?.Child("id") is null ? null : node;

    private static string Key(NbtNode? node) => node is null ? "" : SnbtWriter.Write(node);

    private static string Describe(NbtNode? node)
    {
        if (Normalize(node) is not { } n) return "empty";
        string id = n.Child("id")?.Scalar ?? "";
        int count = ReadInt(n.Child("count")) ?? 1;
        return $"{count} {InventoryNaming.Prettify(id)}";
    }
}
