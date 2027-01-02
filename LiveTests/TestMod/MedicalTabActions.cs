using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using UnityEngine;
using Verse;

namespace LiveTests;

public static partial class Actions
{
    private static object MedicalTabState(JsonElement request)
    {
        var doctor = (Pawn)NamedThing("doctor");
        return new
        {
            doctor = doctor.thingIDNumber.ToString(),
            selfTend = doctor.playerSettings.selfTend,
            defaultCare = Find.PlaySettings.defaultCareForColonist.ToString(),
            care = doctor.Map.mapPawns.FreeColonists.ToDictionary(p => p.thingIDNumber.ToString(),
                p => p.playerSettings.medCare.ToString()),
        };
    }

    private static bool medicalHooked;
    private static Action pendingMedicalEdit;
    private static string medicalAction;
    private static int medicalIcon;

    [DebugAction(Category, "Live: medical tab", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void MedicalTabEdit()
    {
        RequireInterface("Use the Medical Tab on one peer");
        var request = Request();
        var pawn = (Pawn)NamedThing("doctor");
        var tab = DefDatabase<MainButtonDef>.GetNamed("MedicalTab");
        if (Find.MainTabsRoot.OpenTab != tab)
            Find.MainTabsRoot.SetCurrentTab(tab);
        var table = Traverse.Create(tab.TabWindow).Property("Table").GetValue<PawnTable>();
        Require(table.PawnsListForReading.Contains(pawn), "Doctor missing from Medical Tab");
        var action = Str(request, "action");
        if (action == "self")
        {
            var worker = DefDatabase<PawnColumnDef>.GetNamed("SelfTend").Worker;
            Require(Traverse.Create(worker).Method("HasCheckbox", pawn).GetValue<bool>(), "No self-tend checkbox");
            Traverse.Create(worker).Method("SetValue", pawn, !pawn.playerSettings.selfTend, table).GetValue();
            Emit("medical_edit", new { action });
            return;
        }

        Require(action is "cell" or "default" or "mass", $"Unknown medical edit {action}");
        Require(pendingMedicalEdit == null, "Another medical edit is pending");
        if (!medicalHooked)
        {
            var header = AccessTools.Method(AccessTools.TypeByName("Fluffy.PawnColumnWorker_MedicalCare"), "DoHeader");
            GuiHarmony.Patch(header, transpiler: new HarmonyMethod(typeof(Actions), nameof(MedicalKeys)));
            GuiHarmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonInvisibleDraggable)),
                prefix: new HarmonyMethod(typeof(Actions), nameof(PressMedicalIcon)));
            GuiHarmony.Patch(AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI)),
                postfix: new HarmonyMethod(typeof(Actions), nameof(DrawMedicalEdit)));
            medicalHooked = true;
        }

        medicalIcon = (int)Enum.Parse<MedicalCareCategory>(Str(request, "care"));
        var id = RequestId;
        pendingMedicalEdit = () =>
        {
            var worker = DefDatabase<PawnColumnDef>.GetNamed("MedicalTab_MedicalCare").Worker;
            var rect = new Rect(0, 0, 140, 30) { center = Event.current.mousePosition };
            medicalAction = action;
            try
            {
                if (action == "cell")
                    worker.DoCell(rect, pawn, table);
                else
                    worker.DoHeader(rect, table);
            }
            finally
            {
                medicalAction = null;
            }
            Emit("medical_edit", new { action }, id);
        };
    }

    private static void DrawMedicalEdit()
    {
        if (pendingMedicalEdit == null || Event.current.type != EventType.Repaint)
            return;
        var edit = pendingMedicalEdit;
        pendingMedicalEdit = null;
        edit();
    }

    // Unity polls the physical keyboard and mouse directly. Supply only the modifier and icon
    // press during this draw, leaving the mod's real DoHeader / DoCell and care setter intact.
    private static IEnumerable<CodeInstruction> MedicalKeys(IEnumerable<CodeInstruction> instructions) =>
        instructions.MethodReplacer(AccessTools.Method(typeof(Input), nameof(Input.GetKey), new[] { typeof(KeyCode) }),
            AccessTools.Method(typeof(Actions), nameof(MedicalKey)));

    private static bool MedicalKey(KeyCode key) => medicalAction switch
    {
        "mass" => key == KeyCode.LeftShift,
        "default" => key == KeyCode.LeftControl,
        _ => Input.GetKey(key),
    };

    private static bool PressMedicalIcon(ref Widgets.DraggableResult __result)
    {
        if (medicalAction == null)
            return true;
        __result = medicalIcon-- == 0 ? Widgets.DraggableResult.Pressed : Widgets.DraggableResult.Idle;
        return false;
    }
}
