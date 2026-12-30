namespace Trion.Plugins.Sdk.Game;

/// <summary>
/// The game's own ids in English words (SDK 2.14), for a module to show after translating them (<c>T(GameNames.Race(id))</c>).
/// An id Trion does not know comes back as the number.
/// </summary>
public static partial class GameNames
{
    public static string Race(int id) => id switch
    {
        1 => "Human", 2 => "Orc", 3 => "Dwarf", 4 => "Night Elf", 5 => "Undead", 6 => "Tauren", 7 => "Gnome", 8 => "Troll",
        9 => "Goblin", 10 => "Blood Elf", 11 => "Draenei", 22 => "Worgen", 24 or 25 or 26 => "Pandaren", 27 => "Nightborne",
        28 => "Highmountain Tauren", 29 => "Void Elf", 30 => "Lightforged Draenei", 31 => "Zandalari Troll", 32 => "Kul Tiran",
        34 => "Dark Iron Dwarf", 35 => "Vulpera", 36 => "Mag'har Orc", 37 => "Mechagnome", 52 or 70 => "Dracthyr",
        84 or 85 => "Earthen",
        _ => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public static string Class(int id) => id switch
    {
        1 => "Warrior", 2 => "Paladin", 3 => "Hunter", 4 => "Rogue", 5 => "Priest", 6 => "Death Knight", 7 => "Shaman",
        8 => "Mage", 9 => "Warlock", 10 => "Monk", 11 => "Druid", 12 => "Demon Hunter", 13 => "Evoker",
        _ => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
