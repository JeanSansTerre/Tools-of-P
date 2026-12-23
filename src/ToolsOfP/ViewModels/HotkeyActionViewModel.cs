using ToolsOfP.Hotkeys;
using ToolsOfP.Settings;

namespace ToolsOfP.ViewModels;

public sealed class HotkeyActionViewModel(string id, string name, Action run, bool needsGame = false) : ViewModelBase
{
    private HotkeyBinding? _binding;
    private bool _isRecording;
    private string _conflict = "";

    public string Id { get; } = id;
    public string Name { get; } = name;
    public Action Run { get; } = run;
    /// <summary>Does something in the running game. The others are switches and speeds that can be set before it starts.</summary>
    public bool NeedsGame { get; } = needsGame;

    /// <summary>Names of other actions on the same key ("" when none).</summary>
    public string Conflict { get => _conflict; set { if (Set(ref _conflict, value)) OnPropertyChanged(nameof(HasConflict)); } }
    public bool HasConflict => _conflict.Length > 0;

    public HotkeyBinding? Binding
    {
        get => _binding;
        set { _binding = value; OnPropertyChanged(); OnPropertyChanged(nameof(BindingText)); }
    }

    public bool IsRecording
    {
        get => _isRecording;
        set { if (Set(ref _isRecording, value)) OnPropertyChanged(nameof(BindingText)); }
    }

    public string BindingText => IsRecording ? "Press a key..." : KeyNames.Describe(Binding);

    public bool Matches(KeyChord c) =>
        Binding is { Key: > 0 } b && b.Key == c.Key && b.Ctrl == c.Ctrl && b.Alt == c.Alt && b.Shift == c.Shift;
}

/// <summary>A sub-tab of the Hotkeys tab: the hotkeys of one tab of the app, in one column or two so nothing scrolls.</summary>
public sealed class HotkeyGroup(string name, IReadOnlyList<HotkeyActionViewModel> actions)
{
    private const int OneColumn = 10;

    public string Name { get; } = name;
    public IReadOnlyList<HotkeyActionViewModel> Actions { get; } = actions;
    public IEnumerable<HotkeyActionViewModel> Left => Actions.Take(Actions.Count > OneColumn ? Actions.Count / 2 : Actions.Count);
    public IEnumerable<HotkeyActionViewModel> Right => Actions.Skip(Actions.Count > OneColumn ? Actions.Count / 2 : Actions.Count);
}
