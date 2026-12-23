using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// Marked loading screen: once the tool has been used, the game's loading screens turn red and their tip reads
/// "Tools of P active", until the game is restarted. A recording of a run then shows whether the tool was used, as with
/// the Silky Souls tools (their loading screens say "SS3 Active"). As there, No Death on its own doesn't count, and
/// turning the cheats off, or closing the tool, doesn't take the mark away.
///
/// How: the loading screen is the widget UIW_Loading_C. Each load makes a new one, copied from the widgets stored in its
/// class (UWidgetBlueprintGeneratedClass::WidgetTree). The tool colours those stored images: plain values in memory, so
/// every later loading screen comes out red however little time there is. While a loading screen is up it also colours that
/// one and replaces its tip, with the game's own functions.
/// </summary>
public sealed partial class GameConnection
{
    private const string LoadingClass = "UIW_Loading_C", LoadingMarkText = "Tools of P active";
    private const ulong UiSystem_LoadingWidget = 0x1E0;                              // ULUISystem::AsyncLoadingWidget (weak pointer)
    private static readonly string[] LoadingImages = { "Bg_Photo", "Bg_Desk", "Img_Loading" };
    private static readonly float[] LoadingTint = { 1f, 0.2f, 0.15f };

    private int _markedGame;                              // process id of the game whose loading screens are marked
    private volatile bool _debugViewsUsed;
    private DateTime _nextLoadingCheck;
    private bool _loadingSearched;
    private ulong _loadingSearchedFor, _loadingUi;        // the player at the last search (0 = loading), ULUISystem
    private readonly List<ulong> _loadingStored = new();  // the class's own images
    private ulong _loadingWidget, _loadingFrame;
    private int _loadingColour = -1, _loadingTextTries;
    private byte[]? _loadingText;                         // the FText of LoadingMarkText, kept for the whole game session

    /// <summary>Called by everything that changes the game once (items, warps, HP...). Cheats that stay on are seen by
    /// <see cref="StepLoadingMark"/>.</summary>
    private void ToolUsed(string what)
    {
        if (_player != 0) MarkLoadingScreens(what);
    }

    private void MarkLoadingScreens(string what)
    {
        if (ProcessId == 0 || _markedGame == ProcessId) return;
        _markedGame = ProcessId;
        LoadingLog("marked: " + what);
    }

    /// <summary>What's on and counts: everything but No Death. The boss overlay counts once it shows a boss.</summary>
    private string? CheatThatCounts() => CheatNames().FirstOrDefault(n => n != "No Death" && (n != "Boss overlay" || BossInfos.Count > 0))
                                         ?? (_debugViewsUsed ? "Debug views" : null);

    private void StepLoadingMark(DateTime now)
    {
        if (now < _nextLoadingCheck) return;
        _nextLoadingCheck = now.AddMilliseconds(100);
        if (CheatThatCounts() is { } cheat) MarkLoadingScreens(cheat);

        // The tool may have been restarted since it marked this game: the colour is still there.
        if (!_loadingSearched) FindLoadingScreen();
        if (_markedGame != ProcessId && _loadingStored.Any(HasLoadingTint)) MarkLoadingScreens("by an earlier run of the tool");
        if (_markedGame != ProcessId) return;

        // Going through every object takes a moment: once when a load starts and once when it's over, only if needed.
        _loadingStored.RemoveAll(i => !_ue!.IsLive(i));
        if ((_loadingStored.Count == 0 || !_ue!.IsLive(_loadingUi)) && _loadingSearchedFor != _player) FindLoadingScreen();
        foreach (var image in _loadingStored)
            if (!HasLoadingTint(image) && WriteLoadingTint(image)) LoadingLog($"stored {_ue!.ObjName(image)} coloured");
        // An unexpected layout in another version of the game must not stop the cheats.
        try { MarkLoadingWidget(); }
        catch (Exception ex) { LoadingLog("failed: " + ex.Message); _nextLoadingCheck = now.AddSeconds(10); }
    }

    /// <summary>Finds the UI system and the images stored in the loading screen's class (there while the class is loaded).</summary>
    private void FindLoadingScreen()
    {
        var ue = _ue!;
        _loadingSearched = true;
        _loadingSearchedFor = _player;
        _loadingStored.Clear();
        _loadingUi = ue.FindInstances("LUISystem").FirstOrDefault(ue.IsLive);
        var images = new List<ulong>();
        foreach (var obj in ue.Objects())
        {
            if (LoadingImages.Contains(ue.ObjName(obj))) images.Add(obj);
        }
        // Stored image -> UWidgetTree -> the class. (An image on screen has the widget there instead.)
        foreach (var image in images)
            if (ue.IsLive(image) && ue.ObjName(ue.Outer(ue.Outer(image))) == LoadingClass && FindColour(image)) _loadingStored.Add(image);
        LoadingLog($"search (player {(_player == 0 ? "none" : "there")}): UI system {(_loadingUi != 0 ? "found" : "NOT FOUND")}, stored images: "
                   + (_loadingStored.Count == 0 ? "none" : string.Join(", ", _loadingStored.Select(i => ue.ObjName(i)))));
    }

    private bool FindColour(ulong image)
    {
        if (_loadingColour < 0) (_loadingColour, _) = Property(_ue!.ClassOf(image), "ColorAndOpacity");
        return _loadingColour >= 0;
    }

    private bool HasLoadingTint(ulong image)
    {
        for (var i = 0; i < 3; i++)
            if (Math.Abs(_ue!.R<float>(image + (ulong)(_loadingColour + i * 4)) - LoadingTint[i]) > 0.001f) return false;
        return true;
    }

    /// <summary>Red, green and blue only: the game may fade the image with the fourth value.</summary>
    private bool WriteLoadingTint(ulong image)
    {
        var bytes = new byte[12];
        Buffer.BlockCopy(LoadingTint, 0, bytes, 0, 12);
        return _ue!.IsLive(image) && _memory!.Write(image + (ulong)_loadingColour, bytes);
    }

    /// <summary>The loading screen that is up now, if any.</summary>
    private void MarkLoadingWidget()
    {
        var ue = _ue!;
        var widget = _loadingUi == 0 ? 0 : ue.ObjectAt(ue.R<int>(_loadingUi + UiSystem_LoadingWidget));
        if (widget == 0 || !ue.IsLive(widget) || !ue.IsA(ue.ClassOf(widget), LoadingClass))
        {
            if (_loadingWidget != 0) LoadingLog("loading screen gone");
            _loadingWidget = 0;
            return;
        }
        if (_loadingWidget != widget)
        {
            _loadingWidget = widget;
            _loadingTextTries = 0;
            LoadingLog("loading screen up: " + string.Join(", ", LoadingImages.Select(n => $"{n} {(LoadingPart(widget, n) is var i and not 0 && FindColour(i) ? HasLoadingTint(i) ? "red" : "not red" : "missing")}")));
        }
        // The game's functions only run between frames: when a load holds the frame up, a call would block the tool for 2 s.
        if (Gt() is not { } gt) return;
        var frame = gt.FrameCounter;
        var running = frame != _loadingFrame;
        _loadingFrame = frame;
        if (!running) return;

        foreach (var name in LoadingImages)
        {
            var image = LoadingPart(widget, name);
            if (image == 0 || !FindColour(image) || HasLoadingTint(image)) continue;
            var alpha = ue.R<float>(image + (ulong)_loadingColour + 12);
            var done = gt.Call(image, gt.Function("Image", "SetColorAndOpacity"), (b, p) =>
            {
                var at = p("InColorAndOpacity").Offset;
                for (var i = 0; i < 3; i++) BitConverter.TryWriteBytes(b.AsSpan(at + i * 4), LoadingTint[i]);
                BitConverter.TryWriteBytes(b.AsSpan(at + 12), alpha);
            });
            LoadingLog($"{name} on screen coloured: {(done is null ? gt.LastError : "ok")}");
            if (done is null) return;
        }
        MarkLoadingTip(gt, widget);
    }

    private ulong LoadingPart(ulong widget, string name)
    {
        var (at, _) = Property(_ue!.ClassOf(widget), name);
        var part = at < 0 ? 0 : _ue.P(widget + (ulong)at);
        return _ue.IsLive(part) ? part : 0;
    }

    /// <summary>UIBP_LRichKeyTextBlock_C keeps the text it was given in OriginalText: put ours back when the game shows
    /// the next tip.</summary>
    private void MarkLoadingTip(GameThread gt, ulong widget)
    {
        var ue = _ue!;
        if (_loadingTextTries >= 20) return;
        var tip = LoadingPart(widget, "Text");
        var set = tip == 0 ? 0 : gt.Function("UIBP_LRichKeyTextBlock_C", "SetKeyText");
        var (original, _) = tip == 0 ? (-1, 0) : Property(ue.ClassOf(tip), "OriginalText");
        _loadingText ??= set == 0 ? null : MakeText(gt, LoadingMarkText);
        if (set == 0 || original < 0 || _loadingText is null)
        {
            LoadingLog($"tip not replaced: text block {tip != 0}, function {set != 0}, OriginalText {original}, text {_loadingText is not null}");
            _loadingTextTries = 20;
            return;
        }
        if (ue.P(tip + (ulong)original) == BitConverter.ToUInt64(_loadingText, 0)) return;
        _loadingTextTries++;
        var done = gt.Call(tip, set, (b, p) => _loadingText.CopyTo(b, p("Text").Offset));
        LoadingLog($"tip replaced: {(done is null ? gt.LastError : "ok")}, kept {ue.P(tip + (ulong)original) == BitConverter.ToUInt64(_loadingText, 0)}");
    }

    /// <summary>An FText from a string (UKismetTextLibrary::Conv_StringToText). The one returned is never released, so it
    /// can be handed to the game as often as needed.</summary>
    private byte[]? MakeText(GameThread gt, string text)
    {
        var ue = _ue!;
        var fn = gt.Function("KismetTextLibrary", "Conv_StringToText");
        var lib = ue.FindInstancesIncludingDefaults("KismetTextLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (lib == 0 || ret is not { Size: 0x18 } || gt.ParamsAddress == 0) return null;
        const int textOff = 0x100;
        var chars = Encoding.Unicode.GetBytes(text + "\0");
        var r = gt.Call(lib, fn, (b, p) =>
        {
            var s = p("inString").Offset;
            BitConverter.TryWriteBytes(b.AsSpan(s), gt.ParamsAddress + textOff);   // FString: Data, Num, Max
            BitConverter.TryWriteBytes(b.AsSpan(s + 8), text.Length + 1);
            BitConverter.TryWriteBytes(b.AsSpan(s + 12), text.Length + 1);
            chars.CopyTo(b, textOff);
        }, textOff + chars.Length);
        var made = r?.AsSpan(ret.Offset, 0x18).ToArray();
        return made is null || BitConverter.ToUInt64(made, 0) == 0 ? null : made;
    }

    /// <summary>The game is gone, or the tool lets go of it: the mark itself stays in the game.</summary>
    private void ForgetLoadingScreen()
    {
        _loadingSearched = false;
        _loadingStored.Clear();
        _loadingUi = _loadingWidget = _loadingSearchedFor = _loadingFrame = 0;
        _loadingColour = -1;
        _loadingText = null;
        _debugViewsUsed = false;
    }

    private static void LoadingLog(string line)
    {
        try { if (Diag.Enabled) File.AppendAllText(Diag.File("ToolsOfP-loadingscreen.txt"), $"{DateTime.Now:HH:mm:ss.fff} {line}\r\n"); } catch { }
    }
}
