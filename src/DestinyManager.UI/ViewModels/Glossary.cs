using System.Collections.Generic;

namespace DestinyManager.App.ViewModels;

public sealed record GlossaryTerm(string Term, string Meaning, string Group);

/// <summary>Destiny words explained in plain English (Start here › Words explained, and tooltips around the app).</summary>
public static class Glossary
{
    public static readonly IReadOnlyList<GlossaryTerm> Terms =
    [
        // Your character
        new("Guardian", "You: a player character brought back by a Ghost. You can have three, one of each class.", "Your character"),
        new("Class", "Titan, Hunter or Warlock. Each has its own armor and abilities; weapons work for all three.", "Your character"),
        new("Power", "Your overall strength: the average of the 8 weapons and armor pieces you're wearing, plus bonuses. Harder activities ask for more.", "Your character"),
        new("Subclass", "Your element and ability set: Solar, Arc, Void, Stasis, Strand, or Prismatic (a mix). You can switch any time outside activities.", "Your character"),
        new("Prismatic", "A subclass that mixes abilities from the other elements, for flexible builds.", "Your character"),
        new("Super", "Your strongest ability. It charges slowly; use it on big groups or bosses.", "Your character"),
        new("Abilities", "Grenade, melee, class ability (a dodge, barricade or rift) and jump. They recharge over time.", "Your character"),
        new("Aspect", "A big subclass upgrade that changes how your abilities work. You pick two; each also gives slots for fragments.", "Your character"),
        new("Fragment", "A small subclass upgrade: a bonus effect, often with a stat change. How many you can use depends on your aspects.", "Your character"),
        new("Ghost", "Your floating companion. It revives you, opens doors, and its shell can carry small perks.", "Your character"),

        // Gear
        new("Legendary", "Purple gear. The everyday gear you build around; the same weapon can drop with different perks.", "Gear"),
        new("Exotic", "Gold gear with a unique perk. You can wear only one exotic weapon and one exotic armor piece at a time.", "Gear"),
        new("Kinetic / Energy / Power slots", "Your three weapon slots. Kinetic and Energy hold primary and special weapons; Power holds heavy weapons like rocket launchers.", "Gear"),
        new("Perks", "Bonus traits rolled on a weapon (for example faster reload or extra damage). The same weapon can drop with different perks.", "Gear"),
        new("God roll", "A copy of a weapon with the community's favorite perks. The app marks these with ★ and suggests locking them.", "Gear"),
        new("Armor stats", "Six numbers on each armor piece that boost your abilities, health and weapons. The total on a piece is its stat total; higher is better.", "Gear"),
        new("Armor mods", "Small upgrades you slot into armor (for example faster reloads or stronger grenades). They cost armor energy.", "Gear"),
        new("Artifice armor", "Armor with an extra mod slot for a small stat boost.", "Gear"),
        new("Masterwork", "A fully upgraded item: extra stats on armor, a bonus stat on weapons.", "Gear"),
        new("Infuse", "Feed a higher-Power item into one you like, so the one you like goes up to that Power. Costs the fed item and some materials.", "Gear"),
        new("Dismantle", "Break an item down for materials. It's gone for good, so lock anything you want to keep.", "Gear"),
        new("Lock", "Marks an item so you can't dismantle it by accident.", "Gear"),
        new("Vault", "Your storage, shared by all your characters. Reach it at the Tower, or move gear with this app from anywhere.", "Gear"),
        new("Postmaster", "Holds rewards that didn't fit in your inventory. Items there can be lost if it fills up, so empty it now and then.", "Gear"),
        new("Engram", "A coded item that turns into gear when you open (decrypt) it.", "Gear"),
        new("Loadout", "A saved set of weapons, armor, subclass and mods you can switch to in one go.", "Gear"),
        new("Seasonal artifact", "A season-long item that unlocks extra perks (and sometimes bonus Power) as you play.", "Gear"),

        // Activities
        new("Quest", "A chain of steps that tells a story or earns a reward. Find them in game under the Quests tab.", "Activities"),
        new("Bounty", "A small task from a vendor for quick rewards. Most expire at the daily or weekly reset.", "Activities"),
        new("Campaign", "An expansion's story missions, played in order.", "Activities"),
        new("Strike", "A three-player mission ending in a boss fight. A good place to learn.", "Activities"),
        new("Nightfall", "A harder strike with modifiers and better rewards.", "Activities"),
        new("Crucible", "Player-versus-player (PvP) matches.", "Activities"),
        new("Trials of Osiris", "Competitive weekend 3v3 PvP with top rewards. Very hard for new players.", "Activities"),
        new("Iron Banner", "A limited-time PvP event where Power matters.", "Activities"),
        new("Gambit", "Mixed PvE and PvP: two teams fight enemies and can invade each other.", "Activities"),
        new("Dungeon", "A three-player endgame activity with puzzles and bosses.", "Activities"),
        new("Raid", "A six-player endgame activity that needs teamwork and planning. Try one once you're comfortable.", "Activities"),
        new("Champions", "Tough enemies that need a matching mod or ability to stun: Barrier (shield), Overload (fast regen) or Unstoppable (charging).", "Activities"),
        new("Weekly reset", "Every Tuesday most weekly rewards and challenges start over.", "Activities"),
        new("Fireteam", "Your group of players.", "Activities"),
        new("Guardian Rank", "A rank that shows how much of the game you've learned and done. Each rank lists objectives; finish them to rank up. The higher ranks start over each season.", "Activities"),
        new("Lost Sector", "A short hidden dungeon on a destination, marked on the map with an upside-down triangle. Good solo; harder versions can drop exotic armor.", "Activities"),
        new("Public event", "A timed activity that pops up on a destination; anyone nearby can join. Look for the timer icon on your map.", "Activities"),
        new("Patrol", "Free roaming on a destination: pick up small tasks and join public events along the way.", "Activities"),
        new("Modifier", "An optional setting that changes an activity (tougher enemies, bonus effects, loadout limits). Turn them on in the Portal when you pick an activity; some need Expert difficulty or higher.", "Activities"),
        new("Ops", "The Portal's activity lists (solo, fireteam, pinnacle and Crucible ops). Pick one, choose a difficulty and any modifiers, then launch.", "Activities"),
        new("Portal","The menu where you launch most activities: solo, fireteam and pinnacle activities and the Crucible.", "Activities"),
        new("Commendations", "Thumbs-ups players give each other after an activity. Some ranks ask you to give or receive a few.", "Activities"),
        new("Triumphs", "The game's list of achievements (in your menu). Guardian Rank objectives are triumphs too.", "Activities"),
        new("Collections", "A record of every item you've earned. Many can be pulled again from there for a small cost.", "Activities"),
        new("Title", "A title shown under your name, earned by completing a set of triumphs called a seal.", "Activities"),

        // This app
        new("PvE / PvP", "PvE = playing against the game (missions, strikes, raids). PvP = playing against other players (Crucible).", "This app"),
        new("Build", "A ready-made loadout: weapons, armor, subclass and mods chosen to work together.", "This app"),
        new("DIM", "Destiny Item Manager, a popular gear app. This app reads build links from it.", "This app"),
        new("Wishlist", "The community list of god rolls this app uses to grade your weapons.", "This app"),
    ];
}
