using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>RimHUD by Jaxe</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1508850027"/>
[MpCompatFor("Jaxe.RimHUD")]
internal class RimHUD
{
    private const string Integration = "RimHUD.Integration.Multiplayer.Mod_Multiplayer";

    // RimHUD's HUD sets a pawn's area, outfit, food policy, timetable and self-tend through five methods, which it
    // registers with Multiplayer itself. But it only does so when Multiplayer's mod is named exactly "Multiplayer", and
    // builds have other names, such as "Multiplayer [Integration]". Also, when a player picks a policy that another player
    // has just deleted, the registered method still runs and resets the pawn to the default policy. So RimHUD does not
    // register them. The first four then call the game's own setters, which Multiplayer syncs, and it cancels a deleted
    // policy. Self-tend is a plain field, so its method is registered here.
    public RimHUD(ModContentPack mod)
    {
        // RimHUD creates the integration once all mods are loaded, and only for what its constructor does.
        MpCompat.harmony.Patch(AccessTools.DeclaredConstructor(AccessTools.TypeByName(Integration), []),
            prefix: new HarmonyMethod(typeof(RimHUD), nameof(SkipRegistration)));
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(Integration + ":SetSelfTend")).CancelIfAnyArgNull();
    }

    private static bool SkipRegistration()
    {
        return false;
    }
}
