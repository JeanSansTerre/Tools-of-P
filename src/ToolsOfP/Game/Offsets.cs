namespace ToolsOfP.Game;

/// <summary>
/// Field offsets from the UE4SS CXX header dump (ProjectP.hpp / ProjectPContentInfo.hpp, Dec 2026 Steam build).
/// Class and field names are in the comments so they can be re-checked against a new dump after a patch.
/// </summary>
public static class Offsets
{
    public const string PlayerClass = "LPCCharacter";       // ALPCCharacter : ALCharacter
    public const string NpcClass = "LNPCCharacter";         // ALNPCCharacter : ALCharacter

    public const int Character_StatComponent = 0x08C0;      // ALCharacter::StatComponent (ULStatComponent*)
    public const int PC_PlayingGameData = 0x1008;           // ALPCCharacter::PlayingGameData (ULCharacterSaveGame*)
    public const int Character_ActMgrComponent = 0x0900;    // ALCharacter::ActMgrComponent (ULActMgrComponent*)
    public const int Character_DelegateUI_SetHP = 0x08A8;   // ALCharacter::DelegateUI_SetHP (multicast: float HealthRatio, bool ShowFlag)
    public const int EventDispatcher_UIUpdateCurrentSoul = 0x0478; // ULEventDispatcherSystem::UIUpdateCurrentSoul (multicast: int32)
    public const int Npc_NPCInfo = 0x0F40;                  // ALNPCCharacter::NPCInfo (FNPCInfoPtr -> FNPCInfo*)

    public const int StatComponent_StatDataList = 0x00E0;   // ULStatComponent::StatDataList (ULStatList*)
    public const int StatList_StatList = 0x0028;            // ULStatList::StatList (TArray<FLStatData>)
    public const int StatData_Size = 0x30;                  // FLStatData
    public const int StatData_Type = 0x08;                  // FLStatSimpleData::StatType (ELSecondStat, byte)
    public const int StatData_Value = 0x0C;                 // FLStatSimpleData::Value (int)
    public const int StatData_ValueForCheat = 0x10;         // FLStatSimpleData::Value_ForCheat (int)
    public const int StatData_AppliedCheat = 0x14;          // FLStatSimpleData::bAppliedCheat (bool)

    // ULCharacterSaveGame::CharacterSaveData.AcquisitionSoul. ULGameDataSystem::GetCurrentErgo reads the
    // same save object, so this is the live ergo, not a copy.
    public const int SaveGame_Ergo = 0x60 + 0x44;
    public const int SaveGame_Level = 0x60 + 0x40;              // FLCharacterSaveData::PlayerLevel
    public const int SaveGame_FirstStats = 0x60 + 0x58;         // FLCharacterSaveData::FirstStatSimpleList (TArray<FLFirstStatSimpleData>, 8 bytes: type byte, int +4)

    public const int PC_FirstStatDataList = 0x0FF8;             // ALPCCharacter::FirstStatDataList (TArray<FLFirstStatData>)
    public const int FirstStat_Size = 0x18;                     // FLFirstStatData: StatType byte +0, DefaultStat +4, CharacterStat +8, EquipStat +C, BuffStat +10, TotalStat +14
    public const int FirstStat_Character = 0x08;
    public const int FirstStat_Total = 0x14;
    public const int EventDispatcher_UIConfirmCharacterStat = 0x0498; // multicast, no params: the level-up screen's confirm
    public const int EventDispatcher_UIChangeFirstStat = 0x04A8; // ULEventDispatcherSystem::UIChangeFirstStat (multicast: ELFirstStat, int32 ChangeData)

    public const int WeaponItem_SharpnessPoint = 0x00DC;   // ULWeaponItem::SharpnessPoint (int, the durability gauge)

    public const int NpcInfo_CodeName = 0x0098;             // FNPCInfo::_code_name (FName)
    public const int NpcInfo_Grade = 0x0128;                // FNPCInfo::_grade (ENPCGradeType, byte)
}

/// <summary>ELSecondStat values we use.</summary>
public enum Stat : byte
{
    Hp = 1,
    Stamina = 2,
    Fable = 3,          // E_FRENZY_POINT_CURRENT
    Legion = 5,         // E_SLAVE_MAGAZINE_POINT_CURRENT
    Poise = 9,          // E_TOUGH_POINT_CURRENT
    HpMax = 71,
    StaminaMax = 72,
    FableMax = 73,      // E_FRENZY_POINT_MAX
    LegionMax = 75,     // E_SLAVE_MAGAZINE_POINT_MAX
    PoiseMax = 76,      // E_TOUGH_POINT_MAX
    FireResist = 122,           // E_FIRE_DEBUFF_RESIST
    ElectricResist = 123,       // E_ELECTRIC_DEBUFF_RESIST
    AcidResist = 124,           // E_ACID_DEBUFF_RESIST
    CurseResist = 125,          // E_CURSE_DEBUFF_RESIST (Decay?)
    ContaminationResist = 126,  // E_CONTAMINATION_DEBUFF_RESIST (Disruption?)
    ImpactResist = 136,         // E_IMPACT_DEBUFF_RESIST
    BreakResist = 137,          // E_BREAK_DEBUFF_RESIST
    FrozenResist = 190,         // E_FROZEN_DEBUFF_RESIST (Freeze, DLC)
    FablePerUnit = 132, // E_MAX_FRENZY_GAUGE_PER_UNIT
    FableUnits = 133,   // E_FRENZY_UNIT_COUNT
}

/// <summary>ELFirstStat (the level-up stats).</summary>
public enum FirstStat : byte
{
    Vitality = 1, Vigor = 2, Tenacity = 3, Capacity = 4, Motivity = 5, Technique = 6, Advance = 7,
}

/// <summary>ENPCGradeType.</summary>
public enum NpcGrade : byte
{
    None = 0, Normal = 1, Elite = 2, Named = 3, Seed = 4, Boss = 5,
}
