using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>A game menu the Menu tab can open: a row of the game's widget table, optionally for one shop.</summary>
/// <param name="RowName">Widget table row (what UIW_Main_C::RequestOpenWindow takes).</param>
/// <param name="ShopCode">Shop code for shop windows (written to ULItemSystem::ActiveShopCodeName), else "".</param>
/// <param name="TierVariable">Global variable that unlocks the shop's later stock (Shop_Krat...), else "".</param>
/// <param name="Tiers">How many stocks the shop has (values 0..Tiers-1 of the variable).</param>
public sealed record MenuEntry(string Group, string Name, string Detail, string RowName, string ShopCode, string TierVariable = "", int Tiers = 0)
{
    public override string ToString() => Name;
}

/// <summary>
/// Menus tab. How the game opens its menus, from the CXX dump (Dec 13):
/// every window is a row of ULUISystem::WidgetTable (+0x168, a UDataTable of FLWidgetTableRow: soft class +0x8,
/// depth +0x30). NPC dialogs (FDialogInfo::_execution_type: LINK_SHOP, LINK_SPECIAL_SHOP, LINK_CONTENT_UI...) and
/// content commands (E_UI_OPEN_WINDOW) end in UISystem.OnRequestOpenWindow(row), which UIW_Main_C handles with its
/// RequestOpenWindow(FName WidgetTableName). Shops read ULItemSystem::ActiveShopCodeName (+0x1D8).
/// </summary>
public sealed partial class GameConnection
{
    public IReadOnlyList<MenuEntry> Menus { get; } = MenuCatalog.All;

    private const ulong UiSystem_WidgetTable = 0x168, UiSystem_MainWidget = 0x1D8, ItemSystem_ActiveShop = 0x1D8;
    private const ulong DataTable_RowMap = 0x30;

    /// <summary>The array of a content-info DB: its first entry's code name (+0x28) must be a real name.</summary>
    private (ulong Data, int Count) InfoArray(ulong asset, int stride, params ulong[] offsets)
    {
        var ue = _ue!;
        foreach (var off in offsets)
        {
            var data = ue.P(asset + off);
            var count = ue.R<int>(asset + off + 8);
            if (data == 0 || count <= 0 || count > 200_000) continue;
            var first = ue.FNameAt(data + 0x28);
            var last = ue.FNameAt(data + (ulong)((count - 1) * stride) + 0x28);
            if (first.Length > 0 && !first.StartsWith("<bad") && last.Length > 0 && !last.StartsWith("<bad")) return (data, count);
        }
        return (0, 0);
    }

    /// <summary>The widget that owns all windows: ULUISystem::MainWidget (weak pointer), else the newest UIW_Main_C.</summary>
    private ulong MainWidget()
    {
        var ue = _ue!;
        var ui = ue.FindInstances("LUISystem").FirstOrDefault();
        var main = ui == 0 ? 0 : ue.ObjectAt(ue.R<int>(ui + UiSystem_MainWidget));
        if (main != 0 && ue.IsA(ue.ClassOf(main), "UIW_Main_C")) return main;
        return ue.FindInstances("UIW_Main_C").LastOrDefault();
    }

    /// <summary>True when this save's P-Organ isn't unlocked yet (ULQuartzSystem::bUpgradeSystemEnable +0x88 is 0),
    /// null when it can't be read. Activating it from the tool is permanent for the save (JeanSansTerre asks first).</summary>
    public bool? POrganLocked()
    {
        try
        {
            var ue = _ue;
            if (ue is null || _player == 0) return null;
            var quartz = ue.FindInstances("LQuartzSystem").FirstOrDefault();
            return quartz == 0 ? null : ue.R<byte>(quartz + 0x88) == 0;
        }
        catch { return null; }
    }

    /// <summary>The Stargazer's "Activate P-Organ" option (LINK_UPGRADE_CORE_LEVEL): unlocks the next phase so Quartz can
    /// be spent (JeanSansTerre: the P-Organ said "Phase 1 must be activated"). Keeps the P-Organ unlocked once it worked.</summary>
    private bool ActivatePOrganPhase(GameThread gt, StringBuilder log, bool provideCost = false)
    {
        var ue = _ue!;
        var quartz = ue.FindInstances("LQuartzSystem").FirstOrDefault();
        var upgrade = gt.Function("LQuartzSystem", "RequestUpgradeCoreLevel");
        if (quartz == 0 || upgrade == 0) { log.AppendLine("RequestUpgradeCoreLevel: not found"); return false; }
        var before = CoreLevel(gt, quartz);
        log.AppendLine($"core level before: {before}");
        // Activating costs a Quartz; without one the game silently refuses (JeanSansTerre, 1.0.168). Hand over the one it
        // costs when there's none, so the save ends up as it was apart from the activation (JeanSansTerre's choice).
        if (provideCost) ProvideActivationItem(gt, log);
        var wasEnabled = ue.R<byte>(quartz + 0x88);
        if (wasEnabled == 0) ue.W(quartz + 0x88, (byte)1);
        var done = gt.Call(quartz, upgrade) is not null;
        Thread.Sleep(300);
        var after = CoreLevel(gt, quartz);
        // The call "works" even when the game refuses (no Quartz). Logged only: GetEnabledCoreLevel may not be the
        // number activation raises, so it doesn't decide anything yet.
        if (before >= 0 && after >= 0 && after <= before) log.AppendLine("core level didn't change");
        // Only a refused call puts the flag back (JeanSansTerre, Dec 20: the unlock stays once Quartz can be spent).
        if (wasEnabled == 0 && !done) ue.W(quartz + 0x88, (byte)0);
        log.AppendLine($"RequestUpgradeCoreLevel: {(done ? "ok" : gt.LastError)} (upgrade enabled was {wasEnabled}), core level now {after}");
        return done;
    }

    private static int CoreLevel(GameThread gt, ulong quartz)
    {
        var fn = gt.Function("LQuartzSystem", "GetEnabledCoreLevel");
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var r = ret is null ? null : gt.Call(quartz, fn);
        return r is null ? -1 : BitConverter.ToInt32(r, ret!.Offset);
    }

    /// <summary>Gives one of the item the P-Organ activation costs (ULCommonConstantValues::GetQuartzSystemLevelUpItemCodeName,
    /// else the Quartz item) when the player has none: ULItemSystem::CreateItem + ULPlayerInventory::AddItem, as the
    /// Items tab does.</summary>
    private void ProvideActivationItem(GameThread gt, StringBuilder log)
    {
        var ue = _ue!;
        var consts = ue.FindInstancesIncludingDefaults("LCommonConstantValues").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        ulong NameFrom(string fnName)
        {
            var fn = gt.Function("LCommonConstantValues", fnName);
            var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
            var r = consts == 0 || ret is null ? null : gt.Call(consts, fn);
            return r is null ? 0 : BitConverter.ToUInt64(r, ret!.Offset);
        }
        var code = NameFrom("GetQuartzSystemLevelUpItemCodeName");
        var quartzItem = NameFrom("GetQuartzItemCodeName");
        log.AppendLine($"activation item {NameOf(code)}, quartz item {NameOf(quartzItem)}");
        if ((uint)code == 0) code = quartzItem;
        var system = ue.FindInstances("LItemSystem").FirstOrDefault();
        var inventory = system == 0 ? 0 : ue.P(system + 0x180);   // ULItemSystem::PlayerInventory
        var countFn = gt.Function("LPlayerInventory", "GetItemTotalCountByCodeName");
        var countRet = countFn == 0 ? null : gt.Parameters(countFn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var create = gt.Function("LItemSystem", "CreateItem");
        var createRet = create == 0 ? null : gt.Parameters(create).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var add = gt.Function("LPlayerInventory", "AddItem");
        if ((uint)code == 0 || inventory == 0 || countRet is null || createRet is null || add == 0) { log.AppendLine("activation item: can't give (not found)"); return; }
        var c = gt.Call(inventory, countFn, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("CodeName").Offset), code));
        var have = c is null ? -1 : BitConverter.ToInt32(c, countRet.Offset);
        if (have != 0) { log.AppendLine($"activation item: have {have}"); return; }
        var r = gt.Call(system, create, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("CodeName").Offset), code));
        var obj = r is null ? 0 : BitConverter.ToUInt64(r, createRet.Offset);
        var ok = obj != 0 && gt.Call(inventory, add, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("Item").Offset), obj)) is not null;
        log.AppendLine($"activation item: had none, gave 1: {ok}");
    }

    /// <summary>Opens a game menu anywhere: (shop code into ULItemSystem, then) UIW_Main_C::RequestOpenWindow(row).
    /// activatePOrgan: the person agreed to unlock this save's P-Organ for good; done first for the P-Organ menus.</summary>
    public void OpenMenu(MenuEntry menu, int tier = -1, bool activatePOrgan = false) => Enqueue(() =>
    {
        ToolUsed(RunCheat.Menus);
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Menus: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var main = MainWidget();
        var open = gt.Function("UIW_Main_C", "RequestOpenWindow");
        if (main == 0 || open == 0) { Message?.Invoke("Menus: the game's window manager wasn't found."); return; }
        var log = new StringBuilder($"{menu.Group} / {menu.Name} / {menu.RowName} {menu.ShopCode}: main widget {main:X}\n");
        if (activatePOrgan && menu.RowName is "Quartz" or "Quartz_Custom")
        {
            if (!ActivatePOrganPhase(gt, log, provideCost: true))
            {
                WriteMenuLog(log);
                Message?.Invoke("Couldn't activate the P-Organ: " + gt.LastError);
                return;
            }
            // Opening in the same breath showed a window that still wasn't activated (JeanSansTerre, 1.0.166): the phase
            // only lands a few frames later. Give it time, like the separate Activate step had.
            Thread.Sleep(1000);
        }
        var row = MenuName(menu.RowName, false);
        var shop = menu.ShopCode.Length == 0 ? 0 : MenuName(menu.ShopCode, true);
        if (row == 0 || (menu.ShopCode.Length > 0 && shop == 0)) { Message?.Invoke($"{menu.Name} wasn't found in this version of the game."); return; }
        if (shop != 0)
        {
            var items = ue.FindInstances("LItemSystem").FirstOrDefault();
            if (items == 0) { Message?.Invoke("Menus: the game's item system wasn't found."); return; }
            log.AppendLine($"active shop was {NameOf(ue.R<ulong>(items + ItemSystem_ActiveShop))}, now {menu.ShopCode}");
            ue.W(items + ItemSystem_ActiveShop, shop);
        }
        if (menu.RowName is "Quartz" or "Quartz_Custom")
        {
            var custom = menu.RowName == "Quartz_Custom";
            // ULQuartzSystem::bUpgradeSystemEnable +0x88 is the story unlock (content command E_ENABLE_QUARTZ_SYSTEM).
            // No edit mode here: only the Recalibrate window (UIW_Quartz_Custom_C) opens and closes it itself; in the
            // P-Organ window it held the upgrades back until a reload (JeanSansTerre's 1.0.146 script dump and 1.0.149 test).
            var quartz = ue.FindInstances("LQuartzSystem").FirstOrDefault();
            log.AppendLine($"quartz system {quartz:X}: upgrade enabled {ue.R<byte>(quartz + 0x88)}, edit mode {ue.R<byte>(quartz + 0x218)}");
            // Not unlocked by the story yet: unlock it only while the window is open (JeanSansTerre: automatic, and the save's
            // own state comes back on close). A plain flag write, undone the same way.
            var unlocked = quartz != 0 && ue.R<byte>(quartz + 0x88) == 0 && _porganRestore is null && ue.W(quartz + 0x88, (byte)1);
            if (quartz != 0 && _porganRestore is null) _porganRestore = new PorganRestore(quartz, main, DateTime.UtcNow, unlocked, QuartzState(quartz), custom);
        }
        // Preview another stock (JeanSansTerre, Dec 20): set the shop's stage variable, then put it back once the window closes.
        if (tier >= 0 && menu.TierVariable.Length > 0 && _menuRestore is null)
        {
            var data = ue.FindInstances("LGameDataSystem").FirstOrDefault();
            var get = gt.Function("LGameDataSystem", "GetGlobalVariableData");
            var set = gt.Function("LGameDataSystem", "SetGlobalVariableData");
            var variable = ToFName(gt, menu.TierVariable);
            var getRet = get == 0 ? null : gt.Parameters(get).Params.FirstOrDefault(p => p.Name == "ReturnValue");
            var current = data == 0 || variable == 0 || getRet is null ? null
                : gt.Call(data, get, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("InCodeName").Offset), variable));
            // JeanSansTerre: only change the stock when it can be put back; otherwise open with the current stock.
            if (current is null || set == 0) log.AppendLine($"{menu.TierVariable} not readable: opening with the current stock");
            else
            {
                var old = BitConverter.ToInt32(current, getRet!.Offset);
                log.AppendLine($"{menu.TierVariable} was {old}, previewing {tier}");
                if (old != tier && gt.Call(data, set, (b, p) => { BitConverter.TryWriteBytes(b.AsSpan(p("InCodeName").Offset), variable); BitConverter.TryWriteBytes(b.AsSpan(p("AsignValue").Offset), tier); }) is not null)
                    _menuRestore = new MenuRestore(menu.TierVariable, variable, old, main, DateTime.UtcNow);
            }
        }
        var r = gt.Call(main, open, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("WidgetTableName").Offset), row));
        if (r is null && _menuRestore is not null) RestoreTier();
        if (r is null) { Message?.Invoke($"Couldn't open {menu.Name}: {gt.LastError}"); return; }
        Message?.Invoke($"Opening {menu.Name}...");

        // Test build: note what the shop windows picked up, to see whether ActiveShopCodeName is enough.
        if (!Diag.Enabled) return;
        Thread.Sleep(1500);
        foreach (var w in ue.FindInstances("UIW_Shop_C"))
            log.AppendLine($"UIW_Shop_C {w:X}: ShopCodeName {ue.FNameAt(w + 0x3D8)}, BuyShop {ue.P(w + 0x3E0):X}, SellShop {ue.P(w + 0x3F0):X}");
        foreach (var w in ue.FindInstances("UIW_ExchangeShop_C"))
            log.AppendLine($"UIW_ExchangeShop_C {w:X}: ShopCodeName {ue.FNameAt(w + 0x430)}, Shop {ue.P(w + 0x438):X}");
        try { File.AppendAllText(Diag.File("ToolsOfP-menuopen.txt"), log.ToString() + "\n"); } catch { }
    });

    private Unreal? _menuNamesFor;
    private readonly Dictionary<string, ulong> _menuRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ulong> _menuShops = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The FName of a widget table row or a shop code, read from the game's own tables (cached per game).</summary>
    private ulong MenuName(string name, bool shop)
    {
        var ue = _ue!;
        if (!ReferenceEquals(_menuNamesFor, ue)) { _menuRows.Clear(); _menuShops.Clear(); _menuNamesFor = ue; }
        if (!shop && _menuRows.Count == 0)
        {
            var ui = ue.FindInstances("LUISystem").FirstOrDefault();
            var table = ui == 0 ? 0 : ue.P(ui + UiSystem_WidgetTable);
            if (table != 0) foreach (var (key, _) in ue.MapPairs(table + DataTable_RowMap)) _menuRows.TryAdd(NameOf(key), key);
        }
        if (shop && _menuShops.Count == 0)
        {
            foreach (var (cls, stride) in new[] { ("ShopInfoAsset", 0x60), ("ShopSpecialInfoAsset", 0x90) })
                foreach (var asset in ue.FindInstances(cls))
                {
                    var (data, count) = InfoArray(asset, stride, 0xF0, 0xA0);
                    for (var i = 0; i < count; i++)
                    {
                        var code = ue.R<ulong>(data + (ulong)(i * stride) + 0x30);
                        _menuShops.TryAdd(NameOf(code), code);
                    }
                }
        }
        return (shop ? _menuShops : _menuRows).TryGetValue(name, out var v) ? v : 0;
    }

    private sealed record MenuRestore(string Name, ulong Variable, int Value, ulong Main, DateTime Since)
    {
        public bool SeenOpen { get; set; }
        public DateTime NextCheck { get; set; }
    }

    private MenuRestore? _menuRestore;

    private sealed record PorganRestore(ulong Quartz, ulong Main, DateTime Since, bool Unlocked, string State, bool Custom = false)
    {
        public bool SeenOpen { get; set; }
    }

    private PorganRestore? _porganRestore;

    /// <summary>Puts a previewed shop stage back once the game's window closes (UIW_Main_C::IsOpenedWindow +0x370).</summary>
    private void StepMenuRestore(DateTime now)
    {
        if (_porganRestore is { } q)
        {
            var u = _ue!;
            var up = u.IsLive(q.Main) && u.IsA(u.ClassOf(q.Main), "UIW_Main_C");
            if (up && u.R<byte>(q.Main + 0x370) != 0) q.SeenOpen = true;
            else if (q.SeenOpen || !up || now > q.Since.AddSeconds(5))
            {
                _porganRestore = null;
                // Only if the quartz system is still the same object (not torn down by a warp or quit).
                var same = u.IsLive(q.Quartz) && u.IsA(u.ClassOf(q.Quartz), "LQuartzSystem");
                // Lock it again only if nothing was spent in it; otherwise it stays unlocked like the story unlock.
                var changed = same && QuartzState(q.Quartz) != q.State;
                var ok = same && (!q.Unlocked || changed || u.W(q.Quartz + 0x88, (byte)0));
                if (same)
                    Enqueue(() =>
                    {
                        var g = Gt();
                        var log = new StringBuilder();
                        // Recalibrate opens and closes edit mode itself, and its save popup calls ULQuartzSystem::Apply
                        // (UIW_Module_ResetOrgan_Custom_C.CheckSave, JeanSansTerre's 1.0.159 dump): leave it alone. An extra
                        // Apply after closing made the game say "no changes have been made" (JeanSansTerre).
                        if (!q.Custom && _ue!.R<byte>(q.Quartz + 0x218) != 0)
                        {
                            var close = g?.Function("LQuartzSystem", "CloseQuartzEffectEditMode") ?? 0;
                            var r = g is not null && close != 0 && g.Call(q.Quartz, close) is not null;
                            log.AppendLine($"CloseQuartzEffectEditMode: {r}, edit mode now {_ue!.R<byte>(q.Quartz + 0x218)}");
                        }
                        if (log.Length > 0) WriteMenuLog(log);
                    });
                try { if (Diag.Enabled) File.AppendAllText(Diag.File("ToolsOfP-menuopen.txt"), $"{(q.Custom ? "Recalibrate" : "P-Organ")} closed: unlocked by tool {q.Unlocked}, changed {changed} ({q.State} -> {(same ? QuartzState(q.Quartz) : "?")}), ok {ok} (seen open {q.SeenOpen})\n"); } catch { }
            }
        }
        if (_menuRestore is not { } m || now < m.NextCheck) return;
        m.NextCheck = now.AddMilliseconds(250);
        var ue = _ue!;
        var alive = ue.IsLive(m.Main) && ue.IsA(ue.ClassOf(m.Main), "UIW_Main_C");
        var open = alive && ue.R<byte>(m.Main + 0x370) != 0;
        if (open) { m.SeenOpen = true; return; }
        // Closed again, gone (warp or quit), or never seen open within 5 s.
        if (m.SeenOpen || !alive || now > m.Since.AddSeconds(5)) Enqueue(RestoreTier);
    }

    private void RestoreTier()
    {
        if (_menuRestore is not { } m) return;
        _menuRestore = null;
        var gt = Gt();
        var data = _ue!.FindInstances("LGameDataSystem").FirstOrDefault();
        var set = gt?.Function("LGameDataSystem", "SetGlobalVariableData") ?? 0;
        var ok = gt is not null && data != 0 && set != 0 && gt.Call(data, set, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("InCodeName").Offset), m.Variable);
            BitConverter.TryWriteBytes(b.AsSpan(p("AsignValue").Offset), m.Value);
        }) is not null;
        try { if (Diag.Enabled) File.AppendAllText(Diag.File("ToolsOfP-menuopen.txt"), $"restored {m.Name} to {m.Value}: {ok} (seen open {m.SeenOpen})\n"); } catch { }
        if (!ok) Message?.Invoke($"Couldn't put {m.Name} back to {m.Value}.");
    }

    /// <summary>FName from a string (UKismetStringLibrary::Conv_StringToName); the text is placed after the parameters.</summary>
    private ulong ToFName(GameThread gt, string text)
    {
        var ue = _ue!;
        var fn = gt.Function("KismetStringLibrary", "Conv_StringToName");
        var lib = ue.FindInstancesIncludingDefaults("KismetStringLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (lib == 0 || ret is null || gt.ParamsAddress == 0) return 0;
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
        return r is null ? 0 : BitConverter.ToUInt64(r, ret.Offset);
    }

    private static void WriteMenuLog(StringBuilder log)
    {
        try { if (Diag.Enabled) File.AppendAllText(Diag.File("ToolsOfP-menuopen.txt"), log.ToString() + "\n"); } catch { }
    }

    /// <summary>What the P-Organ holds (ULQuartzSystem counts), to tell whether anything was spent while it was open.</summary>
    private string QuartzState(ulong quartz)
    {
        var ue = _ue!;
        return $"{ue.R<int>(quartz + 0x80)}/{ue.R<int>(quartz + 0x8C)}/{ue.R<int>(quartz + 0x98)}/{ue.R<int>(quartz + 0xE8)}/{ue.R<int>(quartz + 0x248)}";
    }

}
