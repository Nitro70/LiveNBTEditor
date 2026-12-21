using LiveNBT.App.GameData;

namespace LiveNBT.App.ViewModels;

/// <summary>Feedback a live control raises so the view can flash or tick without timers in the view model.</summary>
public interface ILiveFeedback
{
    /// <summary>The game changed the value on its own (shown as a soft flash).</summary>
    event Action? GameChanged;
    /// <summary>A user edit was accepted by the server (shown as a tick).</summary>
    event Action? Applied;
    /// <summary>A user edit was rejected or did not validate.</summary>
    event Action? Failed;
}

/// <summary>Result of parsing typed text: the normalized text to send and show, or a friendly error.</summary>
public readonly record struct FieldParse(bool Ok, string Normalized, string Error)
{
    public static FieldParse Good(string normalized) => new(true, normalized, "");
    public static FieldParse Bad(string error) => new(false, "", error);

    public static Func<string, FieldParse> Whole(long min, long max) => text =>
        NumberInput.TryWhole(text, min, max, out long v, out string e) ? Good(NumberInput.Format(v, 0)) : Bad(e);

    public static Func<string, FieldParse> Decimal(double min, double max, int decimals = 3) => text =>
        NumberInput.TryDecimal(text, min, max, out double v, out string e) ? Good(NumberInput.Format(v, decimals)) : Bad(e);
}

/// <summary>Range and step of a number box, for arrow-key nudging and label scrubbing.</summary>
public sealed record NumberSpec(double Min, double Max, double Step = 1, int Decimals = 0)
{
    /// <summary>Step for a key press or scrub notch: Shift is ten steps, Ctrl a tenth (never below one unit of a whole number).</summary>
    public double StepFor(bool shift, bool ctrl)
    {
        double s = Step * (shift ? 10 : 1) * (ctrl ? 0.1 : 1);
        double unit = Decimals <= 0 ? 1 : Math.Pow(10, -Decimals);
        return Math.Max(s, unit);
    }

    public double Clamp(double v) => Math.Round(Math.Clamp(v, Min, Max), Math.Max(0, Decimals));
}

/// <summary>
/// One live, editable value shown in a text box. The game's value flows in on every poll through
/// <see cref="UpdateFromServer"/>, but it never replaces what the user is typing: while the box has
/// focus or holds an unsaved edit, the new game value is only remembered (and shown as a hint).
/// Enter applies (<see cref="ApplyAsync"/>), Esc reverts (<see cref="Revert"/>).
/// </summary>
public sealed class LiveField : ViewModelBase, ILiveFeedback
{
    private readonly Func<string, FieldParse> _parse;
    private readonly Func<string, Task<string?>> _commit;
    private readonly Func<string, string?>? _hint;
    private string _text = "";
    private string? _serverText;
    private string? _error;
    private bool _isFocused, _isBusy, _isEnabled = true, _gameMovedWhileEditing, _edited;
    private string _tooltip;

    public LiveField(string label, Func<string, FieldParse> parse, Func<string, Task<string?>> commit,
        string unit = "", string tooltip = "", Func<string, string?>? hint = null)
    {
        Label = label;
        Unit = unit;
        _tooltip = tooltip;
        _parse = parse;
        _commit = commit;
        _hint = hint;
    }

    public event Action? GameChanged;
    public event Action? Applied;
    public event Action? Failed;

    public string Label { get; }
    public string Unit { get; }
    public string Tooltip { get => _tooltip; set => Set(ref _tooltip, value); }

    /// <summary>For values that drift all the time (clock, position, air): follow the game without flashing.</summary>
    public bool QuietUpdates { get; set; }

    /// <summary>Decimals used when a slider writes <see cref="NumberValue"/>.</summary>
    public int SliderDecimals { get; set; } = 1;

    /// <summary>The text in the box. Typing here marks the field dirty and validates as you go.</summary>
    public string Text
    {
        get => _text;
        set
        {
            if (!Set(ref _text, value ?? "")) return;
            _edited = true;
            FieldParse p = _parse(_text);
            Error = IsDirty && !p.Ok ? p.Error : null;
            RaiseState();
            Raise(nameof(NumberValue));
        }
    }

    /// <summary>Last value the game reported (display form); null until the first read.</summary>
    public string? ServerText { get => _serverText; private set { if (Set(ref _serverText, value)) Raise(nameof(HasValue)); } }

    public bool HasValue => _serverText is not null;

    /// <summary>True when the user typed something other than the game's value (not yet applied).</summary>
    public bool IsDirty => _edited && _serverText is not null && !Same(_text, _serverText);

    public string? Error { get => _error; private set { if (Set(ref _error, value)) { Raise(nameof(HasError)); Raise(nameof(Hint)); } } }
    public bool HasError => _error is not null;

    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }

    /// <summary>When the last local write started or finished; polls that began before it are stale.</summary>
    public DateTime LastWriteUtc { get; private set; } = DateTime.MinValue;

    /// <summary>Set by the view while the box has keyboard focus (or a slider is being dragged).</summary>
    public bool IsFocused
    {
        get => _isFocused;
        set
        {
            if (!Set(ref _isFocused, value)) return;
            // leaving an untouched box: catch up with whatever the game did meanwhile
            if (!value && !IsDirty && _serverText is not null && _text != _serverText) SyncText(_serverText);
            if (!value && !IsDirty) { _gameMovedWhileEditing = false; RaiseState(); }
        }
    }

    /// <summary>Secondary read-out under the box (for example "= 45 s" next to a tick count).</summary>
    public string? Hint => _error is not null ? null : _hint?.Invoke(IsDirty ? _text : _serverText ?? "");

    /// <summary>Shown while editing when the game changed the value underneath the user.</summary>
    public string? GameNowText => _gameMovedWhileEditing && IsDirty && _serverText is not null ? $"Game changed this to {_serverText}" : null;

    /// <summary>Range and step for arrow keys and label scrubbing; null for boxes that are not plain numbers.</summary>
    public NumberSpec? Number { get; init; }
    public bool IsNumeric => Number is not null;

    /// <summary>The box's number (or the game's when the text does not parse); null when neither is a number.</summary>
    public double? CurrentNumber()
    {
        foreach (string? s in new[] { _text, _serverText })
            if (s is not null && _parse(s) is { Ok: true } p &&
                double.TryParse(p.Normalized, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
                return d;
        return null;
    }

    /// <summary>Puts a number in the box (clamped and rounded to the field's range); an edit, not applied yet.</summary>
    public void SetNumber(double value)
    {
        if (Number is not { } n) return;
        Text = NumberInput.Format(n.Clamp(value), Math.Max(0, n.Decimals));
    }

    /// <summary>Arrow-key nudge: one step up or down (Shift ten, Ctrl a tenth). False when the box is not numeric.</summary>
    public bool Nudge(int direction, bool shift = false, bool ctrl = false)
    {
        if (Number is not { } n || !IsEnabled || IsBusy || CurrentNumber() is not double cur) return false;
        SetNumber(cur + Math.Sign(direction) * n.StepFor(shift, ctrl));
        return true;
    }

    /// <summary>Drops the edit and takes the value the game changed it to ("Use it").</summary>
    public void UseGameValue() => Revert();

    /// <summary>Slider view of the value; writes go through <see cref="Text"/>, so they count as edits.</summary>
    public double NumberValue
    {
        get
        {
            FieldParse p = _parse(_text);
            return p.Ok && double.TryParse(p.Normalized, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 0;
        }
        set => Text = NumberInput.Format(value, SliderDecimals);
    }

    private bool Same(string a, string b)
    {
        if (a == b) return true;
        FieldParse pa = _parse(a), pb = _parse(b);
        return pa.Ok && pb.Ok && pa.Normalized == pb.Normalized;
    }

    private void SyncText(string value)
    {
        _text = value;
        _edited = false;
        Raise(nameof(Text));
        Raise(nameof(NumberValue));
        Error = null;
        RaiseState();
    }

    private void RaiseState()
    {
        Raise(nameof(IsDirty));
        Raise(nameof(Hint));
        Raise(nameof(GameNowText));
    }

    /// <summary>Forget the value (another player picked, key gone).</summary>
    public void Reset()
    {
        _serverText = null;
        Raise(nameof(ServerText));
        Raise(nameof(HasValue));
        _gameMovedWhileEditing = false;
        SyncText("");
    }

    /// <summary>
    /// Feeds the game's current value in. Ignored when the poll started before our last write
    /// (it would undo the edit for a second). Never touches the text while the user edits.
    /// </summary>
    public void UpdateFromServer(string? display, DateTime pollStartedUtc)
    {
        if (pollStartedUtc < LastWriteUtc || IsBusy) return;
        if (display is null) { if (_serverText is not null && !IsDirty) Reset(); return; }
        if (display == _serverText) return;
        bool first = _serverText is null;
        bool editing = IsDirty || IsFocused;
        ServerText = display;
        if (!editing)
        {
            SyncText(display);
            if (!first && !QuietUpdates) GameChanged?.Invoke();
        }
        else
        {
            _gameMovedWhileEditing = !first;
            RaiseState();
        }
    }

    /// <summary>Validates and sends the typed value. Returns true when the game accepted it (or nothing changed).</summary>
    public async Task<bool> ApplyAsync()
    {
        if (IsBusy) return false;
        FieldParse p = _parse(_text);
        if (!p.Ok) { Error = p.Error; Failed?.Invoke(); return false; }
        if (!IsDirty && _serverText is not null) { SyncText(_serverText); return true; }
        IsBusy = true;
        LastWriteUtc = DateTime.UtcNow;
        string? err;
        try { err = await _commit(p.Normalized); }
        catch (Exception e) { err = e.Message; }
        LastWriteUtc = DateTime.UtcNow;
        IsBusy = false;
        if (err is not null)
        {
            Error = err;
            Failed?.Invoke();
            return false;
        }
        AcceptCurrent(p.Normalized);
        Applied?.Invoke();
        return true;
    }

    /// <summary>Puts a value in the box and applies it (presets, quick actions, sliders).</summary>
    public Task<bool> SetAndApplyAsync(string text)
    {
        Text = text;
        return ApplyAsync();
    }

    /// <summary>Marks the box's value as the game's (after a combined write such as a teleport succeeded).</summary>
    public void AcceptCurrent(string? normalized = null)
    {
        string v = normalized ?? (_parse(_text) is { Ok: true } p ? p.Normalized : _text);
        LastWriteUtc = DateTime.UtcNow;
        ServerText = v;
        _gameMovedWhileEditing = false;
        SyncText(v);
    }

    /// <summary>Validated, normalized value of the box (or the game's value when untouched); null when invalid.</summary>
    public string? CurrentValid() => _parse(_text) is { Ok: true } p ? p.Normalized : null;

    /// <summary>Shows a validation message without sending anything (combined edits).</summary>
    public void ShowError(string? message)
    {
        Error = message;
        if (message is not null) Failed?.Invoke();
    }

    public void NotifyApplied() => Applied?.Invoke();

    /// <summary>Throws the edit away and shows the game's value again.</summary>
    public void Revert()
    {
        _gameMovedWhileEditing = false;
        SyncText(_serverText ?? "");
    }
}

/// <summary>An on/off setting that applies as soon as it is clicked and reverts if the game refuses.</summary>
public sealed class LiveToggle : ViewModelBase, ILiveFeedback
{
    private readonly Func<bool, Task<string?>> _commit;
    private bool _value, _hasValue, _isBusy, _isEnabled = true;
    private string? _error;

    public LiveToggle(string label, string description, Func<bool, Task<string?>> commit)
    {
        Label = label;
        Description = description;
        _commit = commit;
    }

    public event Action? GameChanged;
    public event Action? Applied;
    public event Action? Failed;

    public string Label { get; }
    public string Description { get; }
    public DateTime LastWriteUtc { get; private set; } = DateTime.MinValue;

    public bool Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _ = CommitAsync(value);
        }
    }

    public bool HasValue { get => _hasValue; private set => Set(ref _hasValue, value); }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }
    public string? Error { get => _error; private set { if (Set(ref _error, value)) Raise(nameof(HasError)); } }
    public bool HasError => _error is not null;

    public Task SetAsync(bool value) => _value == value ? Task.CompletedTask : CommitAsync(value);

    private async Task CommitAsync(bool value)
    {
        if (IsBusy) { Raise(nameof(Value)); return; }
        bool old = _value;
        _value = value;
        Raise(nameof(Value));
        IsBusy = true;
        LastWriteUtc = DateTime.UtcNow;
        string? err;
        try { err = await _commit(value); }
        catch (Exception e) { err = e.Message; }
        LastWriteUtc = DateTime.UtcNow;
        IsBusy = false;
        if (err is not null)
        {
            _value = old;
            Raise(nameof(Value));
            Error = err;
            Failed?.Invoke();
            return;
        }
        Error = null;
        Applied?.Invoke();
    }

    public void Reset()
    {
        HasValue = false;
        _value = false;
        Raise(nameof(Value));
    }

    public void UpdateFromServer(bool? value, DateTime pollStartedUtc)
    {
        if (pollStartedUtc < LastWriteUtc || IsBusy) return;
        if (value is not bool v) { Reset(); return; }
        bool first = !HasValue;
        HasValue = true;
        if (_value == v) return;
        _value = v;
        Raise(nameof(Value));
        if (!first) GameChanged?.Invoke();
    }
}

/// <summary>A pick-one setting (game mode, difficulty, weather) that applies on selection.</summary>
public sealed class LiveChoice<T> : ViewModelBase, ILiveFeedback where T : class
{
    private readonly Func<T, Task<string?>> _commit;
    private T? _selected;
    private bool _isBusy, _isEnabled = true;
    private string? _error;

    public LiveChoice(IReadOnlyList<T> options, Func<T, Task<string?>> commit)
    {
        Options = options;
        _commit = commit;
    }

    public event Action? GameChanged;
    public event Action? Applied;
    public event Action? Failed;

    public IReadOnlyList<T> Options { get; }
    public DateTime LastWriteUtc { get; private set; } = DateTime.MinValue;

    public T? Selected
    {
        get => _selected;
        set
        {
            if (value is null || ReferenceEquals(value, _selected)) return;
            _ = CommitAsync(value);
        }
    }

    public bool HasValue => _selected is not null;
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }
    public string? Error { get => _error; set { if (Set(ref _error, value)) Raise(nameof(HasError)); } }
    public bool HasError => _error is not null;

    public Task SelectAsync(T value) => ReferenceEquals(value, _selected) ? Task.CompletedTask : CommitAsync(value);

    private async Task CommitAsync(T value)
    {
        if (IsBusy) { Raise(nameof(Selected)); return; }
        T? old = _selected;
        _selected = value;
        Raise(nameof(Selected));
        Raise(nameof(HasValue));
        IsBusy = true;
        LastWriteUtc = DateTime.UtcNow;
        string? err;
        try { err = await _commit(value); }
        catch (Exception e) { err = e.Message; }
        LastWriteUtc = DateTime.UtcNow;
        IsBusy = false;
        if (err is not null)
        {
            _selected = old;
            Raise(nameof(Selected));
            Raise(nameof(HasValue));
            Error = err;
            Failed?.Invoke();
            return;
        }
        Error = null;
        Applied?.Invoke();
    }

    public void UpdateFromServer(T? value, DateTime pollStartedUtc)
    {
        if (pollStartedUtc < LastWriteUtc || IsBusy) return;
        if (ReferenceEquals(value, _selected)) return;
        bool first = _selected is null;
        _selected = value;
        Raise(nameof(Selected));
        Raise(nameof(HasValue));
        if (!first && value is not null) GameChanged?.Invoke();
    }
}
