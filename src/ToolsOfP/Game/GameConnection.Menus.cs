using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>A game menu the Menu tab can open: a window of the game's widget table, optionally for one shop.</summary>
/// <param name="Row">FName of the widget table row (what UIW_Main_C::RequestOpenWindow takes).</param>
/// <param name="Shop">FName of the shop code for shop windows (written to ULItemSystem::ActiveShopCodeName), else 0.</param>
public sealed record MenuEntry(string Group, string Name, string Detail, ulong Row, ulong Shop)
{
    public override string ToString() => Name;
}

/// <summary>
/// Menu tab (feasibility test). How the game opens its menus, from the CXX dump (Dec 13):
/// every window is a row of ULUISystem::WidgetTable (+0x168, a UDataTable of FLWidgetTableRow: soft class +0x8,
/// depth +0x30). NPC dialogs (FDialogInfo::_execution_type: LINK_SHOP, LINK_SPECIAL_SHOP, LINK_CONTENT_UI...) and
/// content commands (E_UI_OPEN_WINDOW) end in UISystem.OnRequestOpenWindow(row), which UIW_Main_C handles with its
/// RequestOpenWindow(FName WidgetTableName). Shops read ULItemSystem::ActiveShopCodeName (+0x1D8).
/// </summary>
public sealed partial class GameConnection
{
    public IReadOnlyList<MenuEntry> Menus { get; private set; } = Array.Empty<MenuEntry>();
    public event Action? MenusChanged;

    private const ulong UiSystem_WidgetTable = 0x168, UiSystem_MainWidget = 0x1D8, ItemSystem_ActiveShop = 0x1D8;
    private const ulong DataTable_RowMap = 0x30;

    /// <summary>Widget classes we can name. Everything else is listed by its row name under "Other windows".</summary>
    private static readonly Dictionary<string, string> KnownWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UIW_Quartz_C"] = "P-Organ",
        ["UIW_CharacterUpgrade_C"] = "Level Up",
        ["UIW_BladeReinforced_C"] = "Weapon Upgrade",
        ["UIW_HandleCorrection_C"] = "Crank",
        ["UIW_Weapon_Custom_C"] = "Weapon Assembly",
        ["UIW_SlaveArm_Reinforce_C"] = "Legion Arm Upgrades",
        ["UIW_SlaveArm_Exchange_C"] = "Legion Arm Exchange",
        ["UIW_SlaveArm_Reset_C"] = "Legion Arm Reset",
        ["UIW_Locker_C"] = "Storage Box",
        ["UIW_Teleport_C"] = "Stargazer",
        ["UIW_UseErgo_C"] = "Use Ergo",
        ["UIW_Shop_C"] = "Shop",
        ["UIW_ExchangeShop_C"] = "Special Shop",
    };

    /// <summary>Windows left out of the list (JeanSansTerre: no gramophone).</summary>
    private static readonly HashSet<string> HiddenWindows = new(StringComparer.OrdinalIgnoreCase) { "UIW_Record_C" };

    private static readonly string[] DialogExecNames =
    {
        "LINK_DIALOG", "LINK_MENU", "LINK_CONTENT_UI", "EXIT", "LINK_QUEST_STARTER", "LINK_SHOP", "LINK_SELL",
        "LINK_UPGRADE_CORE_LEVEL", "LINK_LEVEL_RESET", "LINK_SPECIAL_SHOP", "LINK_P_SYSTEM_RESET",
        "LINK_SLAVEARM_REINFORCE_RESET", "HAIR_WLONG", "HAIR_LONG", "HAIR_BASIC", "HAIR_WBASIC",
    };

    private static readonly Dictionary<int, string> UiCommandNames = new()
    {
        [108] = "OPEN_POPUP", [116] = "UI_OPEN_WINDOW", [117] = "UI_OPEN_POPUP", [122] = "UI_OPEN_DLC_POPUP", [127] = "OPEN_POPUP_BEHINDSTORY",
    };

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

    private static string ShortClass(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot >= 0 ? path[(dot + 1)..] : path;
    }

    /// <summary>Reads the game's window table, shops, NPC dialog links and UI content commands; lists the menus.</summary>
    public void ScanMenus() => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke("Load a save first."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Menus: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var log = new StringBuilder();
        var menus = new List<MenuEntry>();

        // 1. Widget table rows.
        var ui = ue.FindInstances("LUISystem").FirstOrDefault();
        var table = ui == 0 ? 0 : ue.P(ui + UiSystem_WidgetTable);
        var rows = table == 0 ? new List<(ulong Key, ulong Value)>() : ue.MapPairs(table + DataTable_RowMap);
        log.AppendLine($"UISystem {ui:X}, widget table {table:X} ({(table == 0 ? "" : ue.ObjName(table))}), {rows.Count} rows");
        ulong shopRow = 0, specialRow = 0;
        var windows = new List<MenuEntry>();
        foreach (var (key, row) in rows)
        {
            var rowName = NameOf(key);
            var path = row == 0 ? "" : ue.FNameAt(row + 0x18);   // TSoftClassPtr -> FSoftObjectPath::AssetPathName
            var cls = ShortClass(path);
            var depth = row == 0 ? 0 : ue.R<byte>(row + 0x30);
            log.AppendLine($"  row {rowName}\t{cls}\tdepth {depth}\t{path}");
            if (cls.Equals("UIW_Shop_C", StringComparison.OrdinalIgnoreCase) && shopRow == 0) shopRow = key;
            if (cls.Equals("UIW_ExchangeShop_C", StringComparison.OrdinalIgnoreCase) && specialRow == 0) specialRow = key;
            if (HiddenWindows.Contains(cls)) continue;
            var known = KnownWindows.TryGetValue(cls, out var n);
            windows.Add(new MenuEntry(known ? "Main" : "Other windows", known ? n! : rowName, $"{rowName} ({cls})", key, 0));
        }
        // Two rows can share a widget class (JeanSansTerre saw two Legion Arm Upgrades): show the row name to tell them apart.
        foreach (var dup in windows.Where(w => w.Group == "Main").GroupBy(w => w.Name).Where(g => g.Count() > 1).SelectMany(g => g).ToList())
            windows[windows.IndexOf(dup)] = dup with { Name = $"{dup.Name} ({NameOf(dup.Row)})" };
        menus.AddRange(windows.OrderBy(w => w.Group == "Main" ? 0 : 1).ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase));

        // 2. Conditions (what closes a shop or a dialog option until story progress / key items).
        var conditions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in ue.FindInstances("ContentConditionInfoAsset"))
        {
            var (data, count) = InfoArray(asset, 0x68, 0xA0, 0xF0);
            for (var i = 0; i < count; i++)
            {
                var e = data + (ulong)(i * 0x68);
                var code = ue.FNameAt(e + 0x28);
                conditions.TryAdd(code, $"type {ue.R<byte>(e + 0x30)} check {ue.R<byte>(e + 0x31)} '{ReadFString(ue.P(e + 0x38), ue.R<int>(e + 0x40))}' '{ReadFString(ue.P(e + 0x48), ue.R<int>(e + 0x50))}' '{ReadFString(ue.P(e + 0x58), ue.R<int>(e + 0x60))}'");
            }
        }
        log.AppendLine($"\n{conditions.Count} conditions");
        var usedConditions = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        // 3. NPC dialog options that open menus.
        var textFn = gt.Function("DialogInfoPtrFuncLibrary", "GetTextLocalize");
        var textLib = ue.FindInstancesIncludingDefaults("DialogInfoPtrFuncLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var textParams = textFn == 0 ? null : gt.Parameters(textFn).Params;
        var textRet = textParams?.FirstOrDefault(p => p.Name == "ReturnValue");
        var textPtr = textParams?.FirstOrDefault(p => p.Name != "ReturnValue");
        var toString = gt.Function("KismetTextLibrary", "Conv_TextToString");
        var kismetText = ue.FindInstancesIncludingDefaults("KismetTextLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var toStringRet = toString == 0 ? null : gt.Parameters(toString).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        string Localized(ulong entry)
        {
            if (textFn == 0 || textLib == 0 || textRet is null || textPtr is null || textRet.Size != 0x18 || toString == 0 || kismetText == 0 || toStringRet is null) return "";
            var r = gt.Call(textLib, textFn, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(textPtr.Offset), entry));
            if (r is null) return "";
            var tr = gt.Call(kismetText, toString, (b, p) => Array.Copy(r, textRet.Offset, b, p("InText").Offset, 0x18));
            return tr is null ? "" : ReadFString(BitConverter.ToUInt64(tr, toStringRet.Offset), BitConverter.ToInt32(tr, toStringRet.Offset + 8));
        }
        var shopNpc = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dialogAssets = ue.FindInstances("DialogQuestInfoAsset");
        log.AppendLine($"\n{dialogAssets.Count} dialog assets; dialog options that open menus (npc / option / exec / targets / condition / text):");
        foreach (var asset in dialogAssets)
        {
            var (data, count) = InfoArray(asset, 0x110, 0xA0, 0xF0);
            for (var i = 0; i < count; i++)
            {
                var e = data + (ulong)(i * 0x110);
                var exec = ue.R<byte>(e + 0x94);
                if (exec is not (2 or 5 or 6 or 7 or 8 or 9 or 10 or 11)) continue;
                var npc = ue.FNameAt(e + 0x50);
                var code = ue.FNameAt(e + 0x48);
                var cond = ue.FNameAt(e + 0x68);
                var targets = new List<string>();
                var tData = ue.P(e + 0x98);
                var tCount = ue.R<int>(e + 0xA0);
                for (var t = 0; tData != 0 && t < Math.Min(tCount, 16); t++) targets.Add(ue.FNameAt(tData + (ulong)(t * 8)));
                if (exec is 5 or 9) foreach (var t in targets) shopNpc.TryAdd(t, npc);
                if (cond.Length > 0 && cond != "None") usedConditions.Add(cond);
                log.AppendLine($"  {npc}\t{code}\t{DialogExecNames[exec]}\t[{string.Join(", ", targets)}]\t{cond}\t{Localized(e)}");
            }
        }

        // 4. Content commands that open UI (P-Organ, popups, DLC...).
        log.AppendLine("\nUI content commands:");
        foreach (var asset in ue.FindInstances("ContentCommandInfoAsset"))
        {
            var (data, count) = InfoArray(asset, 0xD8, 0xA0, 0xF0);
            for (var i = 0; i < count; i++)
            {
                var e = data + (ulong)(i * 0xD8);
                var type = ue.R<byte>(e + 0x30);
                if (!UiCommandNames.TryGetValue(type, out var tn)) continue;
                log.AppendLine($"  {ue.FNameAt(e + 0x28)}\t{tn}\t'{ReadFString(ue.P(e + 0x38), ue.R<int>(e + 0x40))}'\t'{ReadFString(ue.P(e + 0x48), ue.R<int>(e + 0x50))}'\t'{ReadFString(ue.P(e + 0x58), ue.R<int>(e + 0x60))}'");
            }
        }

        // 5. Shops: every shop code, with how many goods and which conditions unlock them.
        void Shops(string assetClass, int stride, ulong condOff, string group, ulong row)
        {
            var codes = new Dictionary<string, (ulong Code, int Goods, SortedSet<string> Conds)>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in ue.FindInstances(assetClass))
            {
                var (data, count) = InfoArray(asset, stride, 0xF0, 0xA0);
                for (var i = 0; i < count; i++)
                {
                    var e = data + (ulong)(i * stride);
                    var shop = ue.R<ulong>(e + 0x30);
                    var name = NameOf(shop);
                    if (!codes.TryGetValue(name, out var s)) codes[name] = s = (shop, 0, new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
                    var cond = ue.FNameAt(e + condOff);
                    if (cond.Length > 0 && cond != "None") { s.Conds.Add(cond); usedConditions.Add(cond); }
                    codes[name] = (s.Code, s.Goods + 1, s.Conds);
                }
            }
            log.AppendLine($"\n{group}: {codes.Count} shops (window row {(row == 0 ? "not found" : NameOf(row))})");
            foreach (var (name, s) in codes.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase))
            {
                var npc = shopNpc.TryGetValue(name, out var who) ? who : "";
                log.AppendLine($"  {name}\tnpc {npc}\t{s.Goods} goods\tconditions: {string.Join(", ", s.Conds)}");
                if (row != 0) menus.Add(new MenuEntry(group, npc.Length > 0 ? $"{name} ({npc})" : name, $"{s.Goods} goods", row, s.Code));
            }
        }
        Shops("ShopInfoAsset", 0x60, 0x54, "Shops", shopRow);
        Shops("ShopSpecialInfoAsset", 0x90, 0x84, "Special Shops", specialRow);

        log.AppendLine("\nConditions used by shops and menu options:");
        foreach (var c in usedConditions) log.AppendLine($"  {c}\t{(conditions.TryGetValue(c, out var d) ? d : "?")}");

        Menus = menus;
        MenusChanged?.Invoke();
        var file = WriteLog("ToolsOfP-menus.txt", log.ToString());
        Message?.Invoke($"{windows.Count} windows, {menus.Count - windows.Count} shops found." + (file is null ? "" : $" Wrote {file} next to the tool."));
    });

    private static string? WriteLog(string fileName, string text)
    {
        if (!Diag.Enabled) return null;
        try { File.WriteAllText(Diag.File(fileName), text); return fileName; }
        catch { return null; }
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

    /// <summary>Opens a game menu anywhere: (shop code into ULItemSystem, then) UIW_Main_C::RequestOpenWindow(row).</summary>
    public void OpenMenu(MenuEntry menu) => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Menus: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var main = MainWidget();
        var open = gt.Function("UIW_Main_C", "RequestOpenWindow");
        if (main == 0 || open == 0) { Message?.Invoke("Menus: the game's window manager wasn't found."); return; }
        var log = new StringBuilder($"{menu.Group} / {menu.Name} / {menu.Detail}: main widget {main:X}\n");
        if (menu.Shop != 0)
        {
            var items = ue.FindInstances("LItemSystem").FirstOrDefault();
            if (items == 0) { Message?.Invoke("Menus: the game's item system wasn't found."); return; }
            log.AppendLine($"active shop was {NameOf(ue.R<ulong>(items + ItemSystem_ActiveShop))}, now {NameOf(menu.Shop)}");
            ue.W(items + ItemSystem_ActiveShop, menu.Shop);
        }
        if (menu.Detail.Contains("(UIW_Quartz_C)", StringComparison.OrdinalIgnoreCase))
        {
            // The P-Organ prop puts the quartz system in edit mode before showing the window; without it the window
            // only says the P-Organ needs activating (JeanSansTerre). ULQuartzSystem::bUpgradeSystemEnable +0x88 is the
            // story unlock (content command E_ENABLE_QUARTZ_SYSTEM).
            var quartz = ue.FindInstances("LQuartzSystem").FirstOrDefault();
            var edit = gt.Function("LQuartzSystem", "OpenQuartzEffectEditMode");
            log.AppendLine($"quartz system {quartz:X}: upgrade enabled {ue.R<byte>(quartz + 0x88)}, edit mode {ue.R<byte>(quartz + 0x218)}");
            if (quartz != 0 && edit != 0 && gt.Call(quartz, edit) is null) log.AppendLine("OpenQuartzEffectEditMode failed: " + gt.LastError);
            log.AppendLine($"after: edit mode {ue.R<byte>(quartz + 0x218)}");
        }
        var r = gt.Call(main, open, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("WidgetTableName").Offset), menu.Row));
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
}
