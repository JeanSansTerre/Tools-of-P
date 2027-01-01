using System.Security.Cryptography;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>What a run code can report. The numbers are written into the codes: never change or reuse one, only add new
/// ones at the end (up to 59), so codes from older builds still read right. Low numbers make shorter codes.</summary>
public enum RunCheat
{
    NoDeath = 0, NoDamage = 1, InfiniteStamina = 2, InfiniteItems = 3, OneShotKill = 4, InfinitePoise = 5,
    BossesNoDeath = 6, Warp = 7, HpErgoStats = 8, Items = 9, InfiniteFable = 10, InfiniteLegion = 11,
    BossOverlay = 12, DebugViews = 13, StatusImmunity = 14, DisableAi = 15, AllNoDeath = 16, AllNoDamage = 17,
    BossesNoDamage = 18, BossHpOrPhase = 19, StayInPhase = 20, RepeatAttack = 21, GameSpeed = 22, CharacterSpeed = 23,
    NoClip = 24, Freecam = 25, NoRoll = 26, InfiniteDurability = 27, Menus = 28, WeaponDurability = 29, LoadPosition = 30,
    HiddenScenery = 31, EarlierToolRun = 32, // only in codes from builds 1.0.214 to 1.0.217
    NgPlus = 33, NewGameWeapon = 34,
}

/// <summary>
/// The code on marked loading screens (see GameConnection.LoadingScreen.cs), such as "K7QF-2M9X-41TB": which cheats are
/// on, which were used earlier since the game started, the tool's version and the time. The Settings tab reads it back.
///
/// Format 3, in bits: check (15); then, scrambled with the check: format (3), version (12, the N of 1.0.N), minutes since
/// 1 December 2026 UTC (21, nearly 4 years), number of 4-cheat groups (4), one bit per cheat used, one bit per used cheat that
/// is still on, then, when nothing is on (what is allowed aside, see Allowed), the minutes since a cheat was last active (10, at most 1023), so
/// that practising before a run doesn't look like cheating in it. Format 1 (builds 1.0.214 to 1.0.216) had no such minutes; in format 2 (to 1.0.220)
/// No Roll counted as something on.
/// Written in base 32 without I, L, O and U, which look like other characters in a video.
///
/// The check catches misread or made-up codes, not someone who studies this file: the source is public.
/// </summary>
public sealed record RunCode(int Build, DateTime TimeUtc, ulong On, ulong Used, int? MinutesSince = null)
{
    public const int MaxMinutesSince = 1023;

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Format = 3, CheckBits = 15, HeadBits = 3 + 12 + 21 + 4, MaxGroups = 15;
    private static readonly DateTime Epoch = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    public static ulong Bit(RunCheat c) => 1UL << (int)c;

    public static string Encode(int build, DateTime timeUtc, ulong on, ulong used, int minutesSince)
    {
        used |= on;
        var groups = 0;
        while (groups < MaxGroups && used >> (groups * 4) != 0) groups++;
        var bits = new List<bool>();
        void Put(long value, int count) { for (var i = count - 1; i >= 0; i--) bits.Add((value >> i & 1) != 0); }
        Put(Format, 3);
        Put(Math.Clamp(build, 0, 4095), 12);
        Put((long)(timeUtc - Epoch).TotalMinutes & 0x1FFFFF, 21);
        Put(groups, 4);
        for (var i = 0; i < groups * 4; i++) Put((long)(used >> i & 1), 1);
        for (var i = 0; i < groups * 4; i++) if ((used >> i & 1) != 0) Put((long)(on >> i & 1), 1);
        if (!AnyActive(on)) Put(Math.Clamp(minutesSince, 0, MaxMinutesSince), 10);
        while ((bits.Count + CheckBits) % 5 != 0) bits.Add(false);

        var check = Check(bits);
        Scramble(bits, check);
        var all = new List<bool>();
        for (var i = CheckBits - 1; i >= 0; i--) all.Add((check >> i & 1) != 0);
        all.AddRange(bits);
        var text = new StringBuilder();
        for (var i = 0; i < all.Count; i += 5)
        {
            if (i > 0 && i % 20 == 0) text.Append('-');
            var v = 0;
            for (var j = 0; j < 5; j++) v = v * 2 + (all[i + j] ? 1 : 0);
            text.Append(Alphabet[v]);
        }
        return text.ToString();
    }

    /// <summary>Null, with the reason, when the text isn't a code the tool made (or one character was misread).</summary>
    public static RunCode? Decode(string text, out string error)
    {
        error = "";
        var all = new List<bool>();
        foreach (var raw in text.ToUpperInvariant())
        {
            if (char.IsWhiteSpace(raw) || raw is '-' or '\u2013' or '\u2014') continue;
            var v = Alphabet.IndexOf(raw switch { 'O' => '0', 'I' or 'L' => '1', _ => raw });
            if (v < 0) { error = $"\"{raw}\" is never used in a code."; return null; }
            for (var j = 4; j >= 0; j--) all.Add((v >> j & 1) != 0);
        }
        if (all.Count < CheckBits + HeadBits) { error = "The code isn't complete."; return null; }
        var check = 0;
        for (var i = 0; i < CheckBits; i++) check = check * 2 + (all[i] ? 1 : 0);
        var bits = all.Skip(CheckBits).ToList();
        Scramble(bits, check);
        if (Check(bits) != check) { error = "This code isn't valid. Check each character: one was misread, or the code is fake."; return null; }

        var at = 0;
        long Take(int count) { long v = 0; for (var i = 0; i < count; i++) v = v * 2 + (at < bits.Count && bits[at++] ? 1 : 0); return v; }
        var format = (int)Take(3);
        if (format is < 1 or > Format) { error = "This code comes from a newer version of the tool. Update to read it."; return null; }
        var build = (int)Take(12);
        var time = Epoch.AddMinutes(Take(21));
        var groups = (int)Take(4);
        ulong used = 0, on = 0;
        for (var i = 0; i < groups * 4; i++) used |= (ulong)Take(1) << i;
        for (var i = 0; i < groups * 4; i++) if ((used >> i & 1) != 0) on |= (ulong)Take(1) << i;
        return new RunCode(build, time, on, used, format >= 2 && !AnyActive(on, format) ? (int)Take(10) : null);
    }

    /// <summary>Allowed in runs, so no code for these alone (JeanSansTerre). NG+ and the new game weapon are for weapon-only
    /// runs; they are only ever "used", never "on", so exempting them changed nothing in how format 3 is read.</summary>
    private static readonly ulong Allowed = Bit(RunCheat.NoDeath) | Bit(RunCheat.NoRoll) | Bit(RunCheat.NgPlus) | Bit(RunCheat.NewGameWeapon);

    /// <summary>Something that counts: anything but what is <see cref="Allowed"/>.</summary>
    public static bool AnyActive(ulong set) => AnyActive(set, Format);

    private static bool AnyActive(ulong set, int format) =>
        (set & ~(format >= 3 ? Allowed : Bit(RunCheat.NoDeath))) != 0;

    /// <summary>The cheats of a set, by name.</summary>
    public static string Names(ulong set)
    {
        var names = new List<string>();
        for (var i = 0; i < 60; i++) if ((set >> i & 1) != 0) names.Add(Name(i));
        return names.Count == 0 ? "none" : string.Join(", ", names);
    }

    private static string Name(int id) => (RunCheat)id switch
    {
        RunCheat.NoDeath => "No death",
        RunCheat.NoDamage => "No damage",
        RunCheat.InfiniteStamina => "Infinite stamina",
        RunCheat.InfiniteItems => "Infinite items",
        RunCheat.OneShotKill => "One-shot kill",
        RunCheat.InfinitePoise => "Infinite poise",
        RunCheat.BossesNoDeath => "Bosses: no death",
        RunCheat.Warp => "Warp",
        RunCheat.HpErgoStats => "HP, ergo or stats changed",
        RunCheat.Items => "Items given",
        RunCheat.InfiniteFable => "Infinite Fable",
        RunCheat.InfiniteLegion => "Infinite Legion",
        RunCheat.BossOverlay => "Boss overlay",
        RunCheat.DebugViews => "Debug views",
        RunCheat.StatusImmunity => "Status immunity",
        RunCheat.DisableAi => "Disable AI",
        RunCheat.AllNoDeath => "All: no death",
        RunCheat.AllNoDamage => "All: no damage",
        RunCheat.BossesNoDamage => "Bosses: no damage",
        RunCheat.BossHpOrPhase => "Boss HP or phase changed",
        RunCheat.StayInPhase => "Stay in phase",
        RunCheat.RepeatAttack => "Repeat last action",
        RunCheat.GameSpeed => "Game speed",
        RunCheat.CharacterSpeed => "Character speed",
        RunCheat.NoClip => "No clip",
        RunCheat.Freecam => "Freecam",
        RunCheat.NoRoll => "No roll",
        RunCheat.InfiniteDurability => "Infinite durability",
        RunCheat.Menus => "Menus opened",
        RunCheat.WeaponDurability => "Weapon repaired or broken",
        RunCheat.LoadPosition => "Load position",
        RunCheat.HiddenScenery => "Parts of the game hidden",
        RunCheat.EarlierToolRun => "Tool closed abruptly and reopened (what was used before isn't known)",
        RunCheat.NgPlus => "NG+ level changed",
        RunCheat.NewGameWeapon => "New game weapon",
        _ => $"Cheat {id} (added in a newer version)",
    };

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.ASCII.GetBytes("ToolsOfP run code " + text));

    private static int Check(List<bool> bits)
    {
        var h = Hash("check " + string.Concat(bits.Select(b => b ? '1' : '0')));
        return (h[0] << 8 | h[1]) & 0x7FFF;
    }

    /// <summary>So that the whole code changes with every minute and every cheat. Doing it twice undoes it.</summary>
    private static void Scramble(List<bool> bits, int check)
    {
        var key = Hash("scramble " + check);
        for (var i = 0; i < bits.Count; i++) bits[i] ^= (key[i / 8 % key.Length] >> (i % 8) & 1) != 0;
    }
}
