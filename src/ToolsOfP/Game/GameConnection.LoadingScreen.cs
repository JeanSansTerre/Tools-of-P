using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// Code on the loading screens: once a cheat has been used, the game's loading screens show a small code in the corner
/// (<see cref="RunCode"/>) until the game is restarted, even with everything off again, so a recording of a run shows what
/// was used. Nothing else about them changes (JeanSansTerre: no colour). What RunCode allows (No Death,
/// No Roll, NG+7, the new game weapon) doesn't show it by itself.
///
/// How: the loading screen is the widget UIW_Loading_C, which ULUISystem points to while it is up. The code goes in a text
/// block the widget already has, with the game's own functions.
/// </summary>
public sealed partial class GameConnection
{
    private const string LoadingClass = "UIW_Loading_C";
    private const ulong UiSystem_LoadingWidget = 0x1E0;                              // ULUISystem::AsyncLoadingWidget (weak pointer)

    private static readonly (string Owner, string Name)[] LoadingFunctions =
    {
        ("KismetTextLibrary", "Conv_StringToText"), ("TextBlock", "SetText"), ("TextBlock", "SetColorAndOpacity"),
        ("CanvasPanelSlot", "SetAnchors"), ("CanvasPanelSlot", "SetAlignment"), ("CanvasPanelSlot", "SetAutoSize"), ("CanvasPanelSlot", "SetPosition"),
        ("Widget", "SetRenderTransformPivot"), ("Widget", "SetRenderScale"), ("Widget", "SetVisibility"),
    };
    private int _loadingFunctionsFound;

    private int _usedGame;                                // process id of the game _usedCheats is about
    private ulong _usedCheats;                            // RunCheat bits: everything used since that game started
    public volatile bool DebugViewsOn;                    // a view of the Debug tab is on
    private DateTime _lastCheatAt;                        // when something that counts was last active
    private bool _bossShown;                              // the overlay had a boss to show before the load
    private DateTime _nextLoadingCheck;
    private ulong _loadingSearchedFor = ulong.MaxValue, _loadingUi; // the player at the last search (0 = loading), ULUISystem
    private ulong _loadingWidget, _loadingFrame;
    private int _loadingTextTries;
    private ulong _loadingBox;                            // DebugBox of that loading screen, 0 = use the tip
    private byte[]? _loadingText;                         // the FText for the loading screen that is up

    /// <summary>Called by everything that changes the game once (items, warps, HP...). Cheats that stay on are seen by
    /// <see cref="StepLoadingMark"/>.</summary>
    private void ToolUsed(RunCheat what)
    {
        if (_player != 0) NoteUsed(RunCode.Bit(what));
    }

    /// <summary>Adds to what was used in this game, for the code.</summary>
    private void NoteUsed(ulong cheats)
    {
        if (ProcessId == 0) return;
        if (RunCode.AnyActive(cheats)) _lastCheatAt = DateTime.UtcNow;
        if (_usedGame != ProcessId) { _usedGame = ProcessId; _usedCheats = 0; }
        if ((_usedCheats | cheats) == _usedCheats) return;
        _usedCheats |= cheats;
        LoadingLog("used: " + RunCode.Names(_usedCheats));
    }

    /// <summary>What is on now, as RunCheat bits. The boss overlay counts once it shows a boss.</summary>
    private ulong CheatsOnNow()
    {
        if (_player != 0) _bossShown = BossInfos.Count > 0; // no bosses during a load
        ulong on = 0;
        void Add(bool isOn, RunCheat c) { if (isOn) on |= RunCode.Bit(c); }
        Add(NoDeath, RunCheat.NoDeath); Add(NoDamage, RunCheat.NoDamage);
        Add(BossesCantDie, RunCheat.BossesNoDeath); Add(BossesNoDamage, RunCheat.BossesNoDamage);
        Add(AllNoDeath, RunCheat.AllNoDeath); Add(AllNoDamage, RunCheat.AllNoDamage);
        Add(InfiniteStamina, RunCheat.InfiniteStamina); Add(InfiniteFable, RunCheat.InfiniteFable); Add(InfiniteLegion, RunCheat.InfiniteLegion);
        Add(InfiniteDurability, RunCheat.InfiniteDurability); Add(InfiniteItems, RunCheat.InfiniteItems); Add(InfinitePoise, RunCheat.InfinitePoise);
        Add(OneShotKill, RunCheat.OneShotKill); Add(NoRoll, RunCheat.NoRoll); Add(DisableAi, RunCheat.DisableAi); Add(NoClip, RunCheat.NoClip);
        Add(HoldBossPhase, RunCheat.StayInPhase); Add(RepeatBossAttack, RunCheat.RepeatAttack);
        Add(BossInfoWanted && _bossShown, RunCheat.BossOverlay);
        Add(Camera != CameraMode.Normal, RunCheat.Freecam);
        Add(GameSpeedOn, RunCheat.GameSpeed); Add(CharacterSpeedOn, RunCheat.CharacterSpeed);
        Add(AilmentImmune.Any(a => a), RunCheat.StatusImmunity);
        Add(Enum.GetValues<HideGroup>().Any(IsHidden), RunCheat.HiddenScenery);
        Add(DebugViewsOn, RunCheat.DebugViews);
        return on;
    }

    private void StepLoadingMark(DateTime now)
    {
        if (now < _nextLoadingCheck) return;
        _nextLoadingCheck = now.AddMilliseconds(100);
        NoteUsed(CheatsOnNow());
        if (!RunCode.AnyActive(_usedCheats) || _usedGame != ProcessId) return;

        // Look the functions up now, one at a time: each takes a moment, and a loading screen may not last long.
        if (_loadingFunctionsFound < LoadingFunctions.Length && _player != 0 && Gt() is { } finder)
        {
            var (owner, name) = LoadingFunctions[_loadingFunctionsFound++];
            if (finder.Function(owner, name) == 0) LoadingLog($"{owner}.{name} not found");
        }

        // Going through every object takes a moment: once when a load starts and once when it's over, only if needed.
        if (!_ue!.IsLive(_loadingUi) && _loadingSearchedFor != _player)
        {
            _loadingSearchedFor = _player;
            _loadingUi = _ue.FindInstances("LUISystem").FirstOrDefault(_ue.IsLive);
            if (_loadingUi == 0) LoadingLog("UI system not found");
        }
        // An unexpected layout in another version of the game must not stop the cheats.
        try { MarkLoadingWidget(); }
        catch (Exception ex) { LoadingLog("failed: " + ex.Message); _nextLoadingCheck = now.AddSeconds(10); }
    }

    /// <summary>Shows the code on the loading screen that is up now, if any.</summary>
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
            _loadingText = null; // a new code
            LoadingLog("loading screen up");
        }
        // The game's functions only run between frames: when a load holds the frame up, a call would block the tool for 2 s.
        if (Gt() is not { } gt) return;
        var frame = gt.FrameCounter;
        var running = frame != _loadingFrame;
        _loadingFrame = frame;
        if (running) ShowLoadingCode(gt, widget);
    }

    private ulong LoadingPart(ulong widget, string name)
    {
        var (at, _) = Property(_ue!.ClassOf(widget), name);
        var part = at < 0 ? 0 : _ue.P(widget + (ulong)at);
        return _ue.IsLive(part) ? part : 0;
    }

    /// <summary>
    /// The code goes in the loading screen's own unused text, DebugBox: small, see-through, in the bottom right corner. The
    /// game's tip stays. Only if DebugBox can't be shown does the code replace the tip.
    /// </summary>
    private void ShowLoadingCode(GameThread gt, ulong widget)
    {
        var ue = _ue!;
        if (_loadingTextTries >= 20) return;
        if (_loadingText is null)
        {
            // One code per loading screen, so that it can be read from a video.
            var code = RunCode.Encode(Updates.Updater.CurrentVersion.Build, DateTime.UtcNow, CheatsOnNow(), _usedCheats, (int)Math.Min((DateTime.UtcNow - _lastCheatAt).TotalMinutes, RunCode.MaxMinutesSince));
            LoadingLog("code " + code);
            _loadingText = MakeText(gt, code);
            if (_loadingText is null) { LoadingLog("code: no text"); _loadingTextTries = 20; return; }
            _loadingBox = LoadingPart(widget, "DebugBox");
            if (_loadingBox != 0 && !(ParentsVisible(_loadingBox) && PlaceLoadingCode(gt, _loadingBox))) _loadingBox = 0;
            LoadingLog(_loadingBox != 0 ? "code goes in the corner" : "no corner text: the code replaces the tip");
        }
        var corner = _loadingBox != 0;
        var block = corner ? _loadingBox : LoadingPart(widget, "Text");
        // Where each block keeps the text it was given.
        var (kept, _) = block == 0 ? (-1, 0) : Property(ue.ClassOf(block), corner ? "Text" : "OriginalText");
        var set = corner ? gt.Function("TextBlock", "SetText") : gt.Function("UIBP_LRichKeyTextBlock_C", "SetKeyText");
        if (kept < 0 || set == 0) { LoadingLog("code: text block not found"); _loadingTextTries = 20; return; }
        bool IsOurs() => ue.P(block + (ulong)kept) == BitConverter.ToUInt64(_loadingText, 0);
        var (visibility, _) = Property(ue.ClassOf(block), "Visibility");
        const byte hitTestInvisible = 3; // ESlateVisibility: shown, ignores the mouse
        var hidden = corner && visibility >= 0 && ue.R<byte>(block + (ulong)visibility) != hitTestInvisible;
        if (IsOurs() && !hidden) return;
        _loadingTextTries++;
        var ok = IsOurs() || gt.Call(block, set, (b, p) => _loadingText.CopyTo(b, p(corner ? "InText" : "Text").Offset)) is not null;
        if (ok && hidden) ok = gt.Call(block, gt.Function("Widget", "SetVisibility"), (b, p) => b[p("InVisibility").Offset] = hitTestInvisible) is not null;
        LoadingLog($"code shown: {(ok ? "ok" : gt.LastError)}, kept {IsOurs()}");
    }

    /// <summary>False if something the widget sits in is collapsed or hidden.</summary>
    private bool ParentsVisible(ulong widget)
    {
        var ue = _ue!;
        for (var i = 0; i < 16; i++)
        {
            var (slotAt, _) = Property(ue.ClassOf(widget), "Slot");
            var slot = slotAt < 0 ? 0 : ue.P(widget + (ulong)slotAt);
            var (parentAt, _) = slot == 0 ? (-1, 0) : Property(ue.ClassOf(slot), "Parent");
            widget = parentAt < 0 ? 0 : ue.P(slot + (ulong)parentAt);
            if (widget == 0) return true;
            var (at, _) = Property(ue.ClassOf(widget), "Visibility");
            if (at >= 0 && ue.R<byte>(widget + (ulong)at) is 1 or 2) { LoadingLog($"DebugBox sits in {ue.ObjName(widget)}, which is hidden"); return false; }
        }
        return false;
    }

    /// <summary>Bottom right corner, about 12 points high, ivory at 60%.</summary>
    private bool PlaceLoadingCode(GameThread gt, ulong box)
    {
        var ue = _ue!;
        var slot = LoadingPart(box, "Slot");
        if (slot == 0 || !ue.IsA(ue.ClassOf(slot), "CanvasPanelSlot")) { LoadingLog($"DebugBox isn't on a canvas ({(slot == 0 ? "no slot" : ue.ObjName(ue.ClassOf(slot)))})"); return false; }
        bool Set(ulong obj, string owner, string function, string parameter, params float[] values) =>
            gt.Call(obj, gt.Function(owner, function), (b, p) =>
            {
                for (var i = 0; i < values.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(p(parameter).Offset + i * 4), values[i]);
            }) is not null;
        var (font, fontProp) = Property(ue.ClassOf(box), "Font");
        var (size, _) = Property(StructOfProperty(fontProp), "Size");
        var points = font < 0 || size < 0 ? 0 : ue.R<int>(box + (ulong)(font + size));
        var scale = points is > 12 and < 200 ? 12f / points : 1f;
        var ok = Set(slot, "CanvasPanelSlot", "SetAnchors", "InAnchors", 1, 1, 1, 1)
                 && Set(slot, "CanvasPanelSlot", "SetAlignment", "InAlignment", 1, 1)
                 && gt.Call(slot, gt.Function("CanvasPanelSlot", "SetAutoSize"), (b, p) => b[p("InbAutoSize").Offset] = 1) is not null
                 && Set(slot, "CanvasPanelSlot", "SetPosition", "InPosition", -24, -16)
                 && Set(box, "Widget", "SetRenderTransformPivot", "Pivot", 1, 1)
                 && Set(box, "Widget", "SetRenderScale", "Scale", scale, scale)
                 && Set(box, "TextBlock", "SetColorAndOpacity", "InColorAndOpacity", 0.82f, 0.75f, 0.6f, 0.6f);
        LoadingLog($"corner text: font {points}, placed {(ok ? "ok" : gt.LastError)}");
        return ok;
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

    private void ForgetLoadingScreen()
    {
        _loadingUi = _loadingWidget = _loadingFrame = 0;
        _loadingSearchedFor = ulong.MaxValue;
        _loadingText = null;
        _bossShown = false;
        _loadingFunctionsFound = 0;
    }

    private static void LoadingLog(string line)
    {
        try { if (Diag.Enabled) File.AppendAllText(Diag.File("ToolsOfP-loadingscreen.txt"), $"{DateTime.Now:HH:mm:ss.fff} {line}\r\n"); } catch { }
    }
}
