using System.IO;

namespace ToolsOfP.Game;

/// <summary>
/// Gives a chosen weapon by itself on every new game (JeanSansTerre).
///
/// A new game is a save with less than ten minutes of play time (FLCharacterSaveData::CharacterPlayTime): later saves
/// are never touched. The weapon comes once the character has its first weapon, which is the starting one the game makes
/// you pick, so that the pick itself isn't disturbed. Once per save: what was given is remembered while the tool runs,
/// and after a restart of the tool a save that already holds the weapon is left alone.
/// </summary>
public sealed partial class GameConnection
{
    /// <summary>What new games get (Item.CodeName of a whole weapon); null = nothing. Always unupgraded and uncranked: it's
    /// for runs with a single weapon (JeanSansTerre).</summary>
    public string? NewGameWeapon { get => _newGameWeapon; set => _newGameWeapon = value; }
    private volatile string? _newGameWeapon;

    private const double NewGameSeconds = 600;
    private const int SaveGame_PlayTime = 0x60 + 0x10;       // FLCharacterSaveData::CharacterPlayTime (double, seconds)
    private const int Inventory_WeaponItemList = 0x01D8;     // ULPlayerInventory::WeaponItemList (TArray<ULWeaponItem*>)

    private DateTime _nextNewGameCheck, _firstWeaponSeen, _giftChosen;
    private string? _giftSeen;
    private ulong _itemSystem;
    private string _newGameLogged = "";
    private int _giftFailures;
    /// <summary>Character -> its play time when it got its weapon. Less play time than that is a new game again.</summary>
    private readonly Dictionary<string, double> _gifted = new();

    /// <summary>Play time in seconds if the loaded save is a new game, else null.</summary>
    private double? NewGamePlayTime()
    {
        if (_player == 0 || !Settled(_player)) return null;
        var save = SaveAddress();
        if (save == 0 || !_ue!.IsLive(save)) return null;
        var time = _ue.R<double>(save + SaveGame_PlayTime);
        return time is >= 0 and < NewGameSeconds ? time : null; // also false for NaN
    }

    private void StepNewGameWeapon(DateTime now)
    {
        if (now < _nextNewGameCheck) return;
        _nextNewGameCheck = now.AddMilliseconds(500);
        var gift = _newGameWeapon;
        // Going through the drop-downs must not give every weapon on the way: wait until the choice stays the same.
        if (gift != _giftSeen) { _giftSeen = gift; _giftChosen = now; _giftFailures = 0; }
        if (NewGamePlayTime() is not { } time) { _firstWeaponSeen = default; return; }

        var weapons = CarriedWeapons(out var inventory);
        if (weapons < 0) return;
        var character = SaveCharacter(SaveAddress());
        LogNewGame($"{character}: new game, {weapons} weapons", time);

        // Followed with the option off too, so that it can still be turned on after the pick.
        if (weapons <= 0) { _gifted.Remove(character); _firstWeaponSeen = default; return; }
        if (_gifted.TryGetValue(character, out var givenAt) && time >= givenAt) return;
        if (_firstWeaponSeen == default) _firstWeaponSeen = now;
        if (now - _firstWeaponSeen < TimeSpan.FromSeconds(2)) return;
        if (gift is null || now - _giftChosen < TimeSpan.FromSeconds(3) || _giftFailures >= 3) return;

        // The names behind an item list from an earlier run of the game are someone else's now: wait for the new list.
        var item = Items.FirstOrDefault(i => i.IsWeapon && i.CodeName == gift);
        if (item is null || (uint)item.Code == 0 || (uint)item.HandleCode == 0 || NameOf(item.HandleCode) != item.HandleCodeName
            || NameOf(item.Code) != "WP_PC_BLD_" + item.CodeName["Weapon_".Length..])
        {
            LogNewGame($"{gift}: not in the item list yet", time);
            return;
        }
        var owned = OwnedWeapons(inventory, item); // the starting weapon can be the chosen one
        if (owned < 0) { _giftFailures++; LogNewGame("couldn't count the weapons: " + _gt?.LastError, time); return; }
        if (owned > 0)
        {
            _gifted[character] = time;
            LogNewGame($"{item.Name}: already there", time);
            Message?.Invoke($"New game: you already have {item.Name}.");
            return;
        }
        if (!Alive(_player)) return; // a load started meanwhile

        if (GiveNow(item, 1, upgrade: 0, crank: 0, RunCheat.NewGameWeapon) == 0) { _giftFailures++; LogNewGame("giving failed: " + _gt?.LastError, time); return; }
        _gifted[character] = time;
        LogNewGame($"gave {item.Name}", time);
        Message?.Invoke($"New game: gave {item.Name}.");
    }

    /// <summary>How many weapons the player's inventory holds; 0 before the starting weapon is picked; -1 = unknown.</summary>
    private int CarriedWeapons(out ulong inventory)
    {
        var ue = _ue!;
        if (_itemSystem == 0 || !ue.IsLive(_itemSystem) || !ue.IsA(ue.ClassOf(_itemSystem), "LItemSystem"))
            _itemSystem = ue.FindInstances("LItemSystem").FirstOrDefault();
        inventory = _itemSystem == 0 ? 0 : ue.P(_itemSystem + 0x180); // ULItemSystem::PlayerInventory
        return inventory == 0 || !ue.IsLive(inventory) ? -1 : ue.R<int>(inventory + Inventory_WeaponItemList + 8);
    }

    /// <summary>How many of a weapon the player carries (ULPlayerInventory::GetWeaponTotalCountByCodeName); -1 = unknown.</summary>
    private int OwnedWeapons(ulong inventory, Item weapon)
    {
        var gt = Gt();
        var fn = gt?.Function("LPlayerInventory", "GetWeaponTotalCountByCodeName") ?? 0;
        var ret = fn == 0 ? null : gt!.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var r = ret is null ? null : gt!.Call(inventory, fn, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("HandleCodename").Offset), weapon.HandleCode);
            BitConverter.TryWriteBytes(b.AsSpan(p("BladeCodename").Offset), weapon.Code);
        });
        return r is null ? -1 : BitConverter.ToInt32(r, ret!.Offset);
    }

    /// <summary>Test builds: each new step in ToolsOfP-newgame.txt.</summary>
    private void LogNewGame(string what, double time)
    {
        if (!Diag.Enabled || what == _newGameLogged) return;
        _newGameLogged = what;
        try { File.AppendAllText(Diag.File("ToolsOfP-newgame.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} play time {time:0} s: {what}\r\n"); } catch { }
    }
}
