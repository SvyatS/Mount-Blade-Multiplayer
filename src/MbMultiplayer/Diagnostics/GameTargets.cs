using HarmonyLib;
using MbMultiplayer.Patches;
using MbMultiplayer.Replication.State;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace MbMultiplayer.Diagnostics
{
    /// <summary>
    /// Start-up check that everything the mod names in the game exists (П2.2): Harmony targets,
    /// guards, reflection members, replication rules. It needs only the game's assemblies, not a
    /// running game: scripts/check-targets.ps1 runs <see cref="Verify"/> on its own after a build.
    /// </summary>
    internal static class GameTargets
    {
        /// <summary>The game version the mod was built and checked against (module/SubModule.xml names it too).</summary>
        public const string BuiltForGame = "v1.5.7";

        /// <summary>Looks everything up without patching anything; returns what is missing.</summary>
        public static string[] Verify()
        {
            foreach (Type type in ModTypes().Where(t => t.GetCustomAttribute<UsesGameApiAttribute>() != null))
            {
                try
                {
                    RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                }
                catch (Exception ex)
                {
                    GameApi.Record("class", type.Name, false);
                    ModLog.Error($"[Targets] {type.Name} could not look up its game members", ex);
                }
            }
            foreach (Type type in ModTypes()) VerifyPatchClass(type);
            SinglePlayerGuards.Register();
            ClientWorldPatches.Register();
            ReplicationExclusions.Verify();
            return GameApi.Missing;
        }

        /// <summary>
        /// Applies the [HarmonyPatch] classes one by one: PatchAll stops at the first missing target
        /// and would leave every later class unpatched.
        /// </summary>
        public static void Patch(Harmony harmony)
        {
            foreach (Type type in ModTypes().Where(IsPatchClass))
            {
                try
                {
                    harmony.CreateClassProcessor(type).Patch();
                }
                catch (Exception ex)
                {
                    GameApi.Record("patch class", type.Name, false);
                    ModLog.Error($"[Targets] Patching {type.Name} failed", ex);
                }
            }
        }

        public static void Report()
        {
            string[] missing = GameApi.Missing;
            ModLog.Info($"[Targets] Found {GameApi.Total - missing.Length} of {GameApi.Total} game targets");
        }

        /// <summary>Main menu: tells the player about a wrong game version or missing targets.</summary>
        public static void ShowProblems(string gameVersion)
        {
            if (!IsBuiltFor(gameVersion))
            {
                ModLog.Show($"Warning: built for game {BuiltForGame}, but this is {gameVersion}. Co-op may not work correctly.");
            }
            int missing = GameApi.Missing.Length;
            if (missing > 0)
            {
                ModLog.Show($"Warning: {missing} game function(s) the mod needs were not found. Do not start a co-op session; see the log.");
            }
        }

        /// <summary>"v1.5.7" or "v1.5.7.12345" (with the change set) is the version the mod was built for.</summary>
        public static bool IsBuiltFor(string gameVersion) =>
            gameVersion == BuiltForGame || gameVersion != null && gameVersion.StartsWith(BuiltForGame + ".", StringComparison.Ordinal);

        private static IEnumerable<Type> ModTypes() => AccessTools.GetTypesFromAssembly(typeof(GameTargets).Assembly);

        private static bool IsPatchClass(Type type) => type.GetCustomAttributes(typeof(HarmonyPatch), false).Length > 0;

        private static readonly Type[] PatchKinds =
        {
            typeof(HarmonyPrefix), typeof(HarmonyPostfix), typeof(HarmonyTranspiler), typeof(HarmonyFinalizer),
        };

        private static void VerifyPatchClass(Type type)
        {
            if (!IsPatchClass(type)) return;
            MethodInfo chosen = type.GetMethod("TargetMethod", GameApi.Any);
            if (chosen != null)
            {
                bool found = false;
                try
                {
                    found = chosen.Invoke(null, null) != null;
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Targets] {type.Name}.TargetMethod failed", ex.InnerException ?? ex);
                }
                GameApi.Record("patch", type.Name, found);
                return;
            }

            MethodInfo several = type.GetMethod("TargetMethods", GameApi.Any);
            if (several != null)
            {
                // It looks its targets up through GameApi, which records each one.
                bool any = false;
                try
                {
                    any = ((IEnumerable<MethodBase>)several.Invoke(null, null)).Any();
                }
                catch (Exception ex)
                {
                    ModLog.Error($"[Targets] {type.Name}.TargetMethods failed", ex.InnerException ?? ex);
                }
                GameApi.Record("patch", $"{type.DeclaringType?.Name}.{type.Name}", any);
                return;
            }

            HarmonyMethod onClass = HarmonyMethod.Merge(HarmonyMethodExtensions.GetFromType(type));
            foreach (MethodInfo patch in type.GetMethods(GameApi.Any | BindingFlags.DeclaredOnly))
            {
                bool marked = PatchKinds.Any(k => patch.GetCustomAttributes(k, false).Length > 0);
                bool named = patch.Name == "Prefix" || patch.Name == "Postfix" || patch.Name == "Transpiler" || patch.Name == "Finalizer";
                if (!marked && !named) continue;
                HarmonyMethod target = onClass.Merge(HarmonyMethod.Merge(HarmonyMethodExtensions.GetFromMethod(patch)));
                GameApi.Record("patch", $"{target.declaringType?.Name}.{target.methodName ?? "?"}{(target.methodType == null || target.methodType == MethodType.Normal ? "" : ":" + target.methodType)}",
                               Resolve(target) != null);
            }
        }

        private static MethodBase Resolve(HarmonyMethod target)
        {
            if (target.declaringType == null) return null;
            try
            {
                switch (target.methodType ?? MethodType.Normal)
                {
                    case MethodType.Getter: return AccessTools.PropertyGetter(target.declaringType, target.methodName);
                    case MethodType.Setter: return AccessTools.PropertySetter(target.declaringType, target.methodName);
                    case MethodType.Constructor: return AccessTools.Constructor(target.declaringType, target.argumentTypes);
                    default: return target.methodName == null ? null : AccessTools.Method(target.declaringType, target.methodName, target.argumentTypes);
                }
            }
            catch (AmbiguousMatchException)
            {
                return null; // a new overload: Harmony could not choose either
            }
        }
    }
}
