#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2ModTranslator;

/// <summary>
/// Debug-harness only: game APIs the test drivers need whose shape changed across branches
/// (0.107/0.111 vs 0.113 beta). Late-bound so the battery builds and runs on whichever branch is installed.
/// </summary>
internal static class TestRunCompat
{
    /// <summary>Starts a solo run. 0.113 takes a Player instead of a CharacterModel, plus isCustomGame.</summary>
    public static async Task<RunState> StartSoloRun(CharacterModel character, IReadOnlyList<ActModel> acts, string seed, int ascension = 0)
    {
        // Heavy mod environments populate ModelDb long before the main menu exists; a run started
        // before NMainMenu silently never begins and the watchdog reports a hang at "starting run".
        for (int i = 0; i < 240 && !MainMenuReady(); i++) await Task.Delay(500);
        await Task.Delay(1000);
        var m = typeof(NGame).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .First(x => x.Name == "StartNewSingleplayerRun");
        var ps = m.GetParameters();
        var args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            var p = ps[i];
            if (i == 0)
                args[i] = p.ParameterType == typeof(CharacterModel) ? character : CreatePlayer(character);
            else if (p.Name == "shouldSave") args[i] = false;
            else if (p.Name == "acts") args[i] = acts;
            else if (p.Name == "modifiers") args[i] = Array.Empty<ModifierModel>();
            else if (p.Name == "seed") args[i] = seed;
            else if (p.Name == "gameMode") args[i] = GameMode.Standard;
            else if (p.Name == "isCustomGame") args[i] = false;
            else if (p.Name == "ascensionLevel") args[i] = ascension;
            else args[i] = p.HasDefaultValue ? p.DefaultValue : null;
        }
        var task = (Task)m.Invoke(NGame.Instance, args)!;
        await task;
        return (RunState)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    /// <summary>EnterRoomDebug(Shop). v0.113's NMerchantRoom subscribes OnActiveScreenUpdated in _EnterTree and
    /// reads the abstract MerchantButton before the subclass's _Ready assigns it, so the DEBUG entry NREs inside
    /// SetCurrentRoom after the room is already in the tree. Real shop visits go through the transition.</summary>
    public static async Task EnterShopDebug(RunManager run)
    {
        try { await run.EnterRoomDebug(MegaCrit.Sts2.Core.Rooms.RoomType.Shop); }
        catch (NullReferenceException) { await Task.Delay(500); }
    }

    private static bool MainMenuReady()
    {
        if (Godot.Engine.GetMainLoop() is not Godot.SceneTree tree) return false;
        var menuType = typeof(NGame).Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMainMenu");
        return menuType != null && Find(tree.Root, menuType);
    }

    private static bool Find(Godot.Node n, Type t)
    {
        if (t.IsInstanceOfType(n)) return true;
        foreach (var c in n.GetChildren()) if (Find(c, t)) return true;
        return false;
    }

    private static object CreatePlayer(CharacterModel character)
    {
        var playerType = typeof(NGame).Assembly.GetType("MegaCrit.Sts2.Core.Entities.Players.Player")!;
        var unlockType = typeof(NGame).Assembly.GetType("MegaCrit.Sts2.Core.Unlocks.UnlockState")!;
        var all = unlockType.GetField("all", BindingFlags.Static | BindingFlags.Public)!.GetValue(null);
        var create = playerType.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .First(x => x.Name == "CreateForNewRun" && !x.IsGenericMethodDefinition && x.GetParameters().Length == 3);
        return create.Invoke(null, new object?[] { character, all, 1UL })!;
    }

    /// <summary>True when an automated card selector is already installed.</summary>
    public static bool HasSelector()
    {
        var old = typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd).GetProperty("Selector", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (old != null) return old.GetValue(null) != null;
        var stack = typeof(NGame).Assembly.GetType("MegaCrit.Sts2.Core.CardSelection.CardSelectorStack")!;
        return stack.GetField("_testSelector", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) != null;
    }

    /// <summary>Installs a global automated selector (old: CardSelectCmd.PushSelector; 0.113: CardSelectorStack.SetTestSelector).</summary>
    public static IDisposable PushSelector(ICardSelector selector)
    {
        var old = typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd).GetMethod("PushSelector", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(ICardSelector) }, null);
        if (old != null) return (IDisposable)old.Invoke(null, new object[] { selector })!;
        var stack = typeof(NGame).Assembly.GetType("MegaCrit.Sts2.Core.CardSelection.CardSelectorStack")!;
        return (IDisposable)stack.GetMethod("SetTestSelector", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, new object[] { selector })!;
    }
}
#endif
