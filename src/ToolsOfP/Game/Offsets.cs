namespace ToolsOfP.Game;

/// <summary>
/// Field offsets from the UE4SS CXX header dump (ProjectP.hpp, Dec 2026 Steam build).
/// Class and field names are in the comments so they can be re-checked against a new dump after a patch.
/// </summary>
public static class Offsets
{
    public const string PlayerClass = "LPCCharacter";       // ALPCCharacter : ALCharacter

    public const int Character_StatComponent = 0x08C0;      // ALCharacter::StatComponent (ULStatComponent*)
    public const int PC_PlayingGameData = 0x1008;           // ALPCCharacter::PlayingGameData (ULCharacterSaveGame*)

    public const int StatComponent_StatDataList = 0x00E0;   // ULStatComponent::StatDataList (ULStatList*)
    public const int StatList_StatList = 0x0028;            // ULStatList::StatList (TArray<FLStatData>)
    public const int StatData_Size = 0x30;                  // FLStatData
    public const int StatData_Type = 0x08;                  // FLStatSimpleData::StatType (ELSecondStat, byte)
    public const int StatData_Value = 0x0C;                 // FLStatSimpleData::Value (int)

    public const int SaveGame_Ergo = 0x60 + 0x44;           // ULCharacterSaveGame::CharacterSaveData.AcquisitionSoul
}

/// <summary>ELSecondStat values we use.</summary>
public enum Stat : byte
{
    Hp = 1,
    Stamina = 2,
    HpMax = 71,
    StaminaMax = 72,
}
