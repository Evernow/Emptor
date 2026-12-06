namespace Emptor.Tests.General;

/// <summary>
/// Every public world (regions 1-4) with its logical data centre, extracted from the World sheet's raw row
/// (the byte after World.DataCenter) and WorldDCGroupType on 2026-12-06. Checked against the game by
/// "Worlds/Fixture still matches the game" whenever game files are present.
/// </summary>
internal static class GameDataWorldFixture
{
    public static readonly (uint Id, string Name, string Dc, uint Region)[] Worlds =
    {
        (21, "Ravana", "Materia", 4), (22, "Bismarck", "Materia", 4), (23, "Asura", "Mana", 1), (24, "Belias", "Meteor", 1),
        (28, "Pandaemonium", "Mana", 1), (29, "Shinryu", "Meteor", 1), (30, "Unicorn", "Meteor", 1), (31, "Yojimbo", "Meteor", 1),
        (32, "Zeromus", "Meteor", 1), (33, "Twintania", "Light", 3), (34, "Brynhildr", "Crystal", 2), (35, "Famfrit", "Primal", 2),
        (36, "Lich", "Light", 3), (37, "Mateus", "Crystal", 2), (39, "Omega", "Chaos", 3), (40, "Jenova", "Aether", 2),
        (41, "Zalera", "Crystal", 2), (42, "Zodiark", "Light", 3), (43, "Alexander", "Gaia", 1), (44, "Anima", "Mana", 1),
        (45, "Carbuncle", "Elemental", 1), (46, "Fenrir", "Gaia", 1), (47, "Hades", "Mana", 1), (48, "Ixion", "Mana", 1),
        (49, "Kujata", "Elemental", 1), (50, "Typhon", "Elemental", 1), (51, "Ultima", "Gaia", 1), (52, "Valefor", "Meteor", 1),
        (53, "Exodus", "Primal", 2), (54, "Faerie", "Aether", 2), (55, "Lamia", "Primal", 2), (56, "Phoenix", "Light", 3),
        (57, "Siren", "Aether", 2), (58, "Garuda", "Elemental", 1), (59, "Ifrit", "Gaia", 1), (60, "Ramuh", "Meteor", 1),
        (61, "Titan", "Mana", 1), (62, "Diabolos", "Crystal", 2), (63, "Gilgamesh", "Aether", 2), (64, "Leviathan", "Primal", 2),
        (65, "Midgardsormr", "Aether", 2), (66, "Odin", "Light", 3), (67, "Shiva", "Light", 3), (68, "Atomos", "Elemental", 1),
        (69, "Bahamut", "Gaia", 1), (70, "Chocobo", "Mana", 1), (71, "Moogle", "Chaos", 3), (72, "Tonberry", "Elemental", 1),
        (73, "Adamantoise", "Aether", 2), (74, "Coeurl", "Crystal", 2), (75, "Malboro", "Crystal", 2), (76, "Tiamat", "Gaia", 1),
        (77, "Ultros", "Primal", 2), (78, "Behemoth", "Primal", 2), (79, "Cactuar", "Aether", 2), (80, "Cerberus", "Chaos", 3),
        (81, "Goblin", "Crystal", 2), (82, "Mandragora", "Meteor", 1), (83, "Louisoix", "Chaos", 3), (85, "Spriggan", "Chaos", 3),
        (86, "Sephirot", "Materia", 4), (87, "Sophia", "Materia", 4), (88, "Zurvan", "Materia", 4), (90, "Aegis", "Elemental", 1),
        (91, "Balmung", "Crystal", 2), (92, "Durandal", "Gaia", 1), (93, "Excalibur", "Primal", 2), (94, "Gungnir", "Elemental", 1),
        (95, "Hyperion", "Primal", 2), (96, "Masamune", "Mana", 1), (97, "Ragnarok", "Chaos", 3), (98, "Ridill", "Gaia", 1),
        (99, "Sargatanas", "Aether", 2), (400, "Sagittarius", "Chaos", 3), (401, "Phantom", "Chaos", 3), (402, "Alpha", "Light", 3),
        (403, "Raiden", "Light", 3), (404, "Marilith", "Dynamis", 2), (405, "Seraph", "Dynamis", 2), (406, "Halicarnassus", "Dynamis", 2),
        (407, "Maduin", "Dynamis", 2), (408, "Cuchulainn", "Dynamis", 2), (409, "Kraken", "Dynamis", 2), (410, "Rafflesia", "Dynamis", 2),
        (411, "Golem", "Dynamis", 2),
    };
}
