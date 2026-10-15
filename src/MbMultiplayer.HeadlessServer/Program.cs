// Derived from BannerlordCoop (MIT), snapshot 827b114: source/ServerHeadless/Program.cs.
// Simplified for spike S1: no Coop networking, loads a save directly and measures the simulation.
// See THIRD_PARTY_NOTICES.md.
using MbMultiplayer.HeadlessServer.Bootstrap;
using MbMultiplayer.HeadlessServer.Bootstrap.Patches;
using SandBox;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;
using TaleWorlds.SaveSystem;

namespace MbMultiplayer.HeadlessServer
{
    /// <summary>
    /// Spike S1: loads a campaign save without the native engine and ticks it.
    ///
    /// Usage: MbMultiplayer.HeadlessServer.exe [--game "...\bin\Win64_Shipping_Client"] [--save name]
    ///        [--seconds N] [--fast]
    ///   --seconds N  stop after N seconds of wall-clock time (default: until CTRL+C)
    ///   --fast       tick as fast as possible instead of real time
    /// </summary>
    internal static class Program
    {
        private const int TicksPerSecond = 60;
        private const string DefaultGameBin = @"E:\SteamLibrary\steamapps\common\Mount & Blade II Bannerlord\bin\Win64_Shipping_Client";

        private static readonly CancellationTokenSource Shutdown = new CancellationTokenSource();

        private static string GameBinDirectory;
        private static string GameRootDirectory;
        private static string[] ModuleBinDirectories;

        private static string SaveName;
        private static double RunSeconds = double.PositiveInfinity;
        private static bool Fast;

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                ParseArgs(args);
                GameRootDirectory = Path.GetFullPath(Path.Combine(GameBinDirectory, "..", ".."));
                ModuleBinDirectories = new[] { "Native", "SandBoxCore", "SandBox", "StoryMode" }
                    .Select(m => Path.Combine(GameRootDirectory, "Modules", m, "bin", "Win64_Shipping_Client"))
                    .ToArray();

                // Native DLLs and relative game paths resolve against the working directory.
                Directory.SetCurrentDirectory(GameBinDirectory);
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[HeadlessServer] Startup error:");
                Console.Error.WriteLine(ex);
                return 1;
            }

            // Kept out of Main so game types are JITed only after the resolver is installed.
            return Run();
        }

        private static void ParseArgs(string[] args)
        {
            GameBinDirectory = DefaultGameBin;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--game": GameBinDirectory = Path.GetFullPath(args[++i]); break;
                    case "--save": SaveName = args[++i]; break;
                    case "--seconds": RunSeconds = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--fast": Fast = true; break;
                    default: throw new ArgumentException($"Unknown argument: {args[i]}");
                }
            }

            if (!File.Exists(Path.Combine(GameBinDirectory, "TaleWorlds.Native.dll")))
            {
                throw new DirectoryNotFoundException($"TaleWorlds.Native.dll not found in {GameBinDirectory}");
            }
        }

        private static System.Reflection.Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            string simpleName = new System.Reflection.AssemblyName(args.Name).Name;
            foreach (string dir in new[] { GameBinDirectory }.Concat(ModuleBinDirectories))
            {
                string candidate = Path.Combine(dir, simpleName + ".dll");
                if (File.Exists(candidate))
                {
                    return System.Reflection.Assembly.LoadFrom(candidate);
                }
            }
            return null;
        }

        private static int Run()
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                Console.WriteLine("[HeadlessServer] Shutdown requested (CTRL+C).");
                Shutdown.Cancel();
            };

            try
            {
                Console.WriteLine($"[HeadlessServer] Game root: {GameRootDirectory}");

                var sw = Stopwatch.StartNew();
                PreloadModuleAssemblies();
                BasePathPatches.GameRootPath = GameRootDirectory.Replace('\\', '/').TrimEnd('/') + "/";
                HeadlessBootstrap.Initialize(GameRootDirectory);
                Console.WriteLine($"[HeadlessServer] Bootstrap complete in {sw.Elapsed.TotalSeconds:F1}s.");

                SaveGameFileInfo save = SelectSave();
                if (save == null) return 0;

                if (!LoadSave(save)) return 1;

                TickCampaign();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[HeadlessServer] Fatal error:");
                Console.Error.WriteLine(ex);
                return 1;
            }

            Console.WriteLine("[HeadlessServer] Stopped.");
            return 0;
        }

        /// <summary>
        /// The save system builds its type table from the assemblies loaded in the AppDomain. Module
        /// assemblies (SandBox, StoryMode, ...) load lazily, so without this their saveable types are
        /// unknown and objects like StoryMode's campaign deserialize as null.
        /// </summary>
        private static void PreloadModuleAssemblies()
        {
            foreach (string dir in ModuleBinDirectories.Where(Directory.Exists))
            {
                foreach (string dll in Directory.GetFiles(dir, "*.dll"))
                {
                    try
                    {
                        System.Reflection.Assembly.LoadFrom(dll);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[HeadlessServer] Could not preload {Path.GetFileName(dll)}: {ex.GetType().Name}");
                    }
                }
            }
        }

        private static SaveGameFileInfo SelectSave()
        {
            SaveGameFileInfo[] saves = MBSaveLoad.GetSaveFiles();
            if (saves == null || saves.Length == 0)
            {
                Console.WriteLine("[HeadlessServer] No save games found.");
                return null;
            }

            if (SaveName != null)
            {
                SaveGameFileInfo match = saves.FirstOrDefault(s => s.Name.Equals(SaveName, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    Console.WriteLine($"[HeadlessServer] Save '{SaveName}' not found. Available: {string.Join(", ", saves.Select(s => s.Name))}");
                }
                return match;
            }

            Console.WriteLine("Available save games:");
            for (int i = 0; i < saves.Length; i++)
            {
                Console.WriteLine($"  [{i + 1}] {saves[i].Name}");
            }
            Console.Write("Select a save (or q): ");
            string input = Console.ReadLine();
            return int.TryParse(input?.Trim(), out int choice) && choice >= 1 && choice <= saves.Length
                ? saves[choice - 1]
                : null;
        }

        private static bool LoadSave(SaveGameFileInfo save)
        {
            Console.WriteLine($"[HeadlessServer] Loading save '{save.Name}'...");
            Console.WriteLine($"    Save modules: {string.Join(", ", save.MetaData.GetModules())}");
            var sw = Stopwatch.StartNew();

            var loadResult = MBSaveLoad.LoadSaveGameData(save.Name);
            if (loadResult == null || !loadResult.Successful)
            {
                Console.Error.WriteLine("[HeadlessServer] LoadSaveGameData failed.");
                if (loadResult?.Errors != null)
                {
                    foreach (var error in loadResult.Errors) Console.Error.WriteLine("    " + error);
                }
                return false;
            }

            MBGameManager.StartNewGame(new SandBoxGameManager(loadResult));

            const float dt = 1f / TicksPerSecond;
            int ticks = 0;
            while ((GameManagerBase.Current as MBGameManager)?.IsLoaded != true && ticks < 100_000 && !Shutdown.IsCancellationRequested)
            {
                GameStateManager.Current.OnTick(dt);
                ticks++;
            }

            if ((GameManagerBase.Current as MBGameManager)?.IsLoaded != true)
            {
                Console.Error.WriteLine($"[HeadlessServer] Loading did not complete after {ticks} ticks.");
                return false;
            }

            Campaign campaign = Campaign.Current;
            Console.WriteLine($"[HeadlessServer] Loaded in {ticks} ticks, {sw.Elapsed.TotalSeconds:F1}s.");
            Console.WriteLine($"    Heroes alive: {campaign.AliveHeroes?.Count ?? 0}");
            Console.WriteLine($"    Parties:      {campaign.MobileParties?.Count ?? 0}");
            Console.WriteLine($"    Settlements:  {campaign.Settlements?.Count ?? 0}");
            Console.WriteLine($"    Main hero:    {Hero.MainHero?.Name?.ToString() ?? "<none>"}");
            Console.WriteLine($"    Game type:    {Campaign.Current.GetType().FullName}, story mode manager: {GameStoryModeInfo()}");
            return true;
        }

        private static string GameStoryModeInfo()
        {
            Type t = Type.GetType("StoryMode.StoryModeManager, StoryMode");
            object current = t?.GetProperty("Current")?.GetValue(null);
            return current == null ? "none" : "present";
        }

        private static void TickCampaign()
        {
            Campaign campaign = Campaign.Current;
            Dictionary<MobileParty, Vec2Snapshot> start = SnapshotLordParties();
            CampaignTime startTime = CampaignTime.Now;

            Console.WriteLine($"[HeadlessServer] Ticking at {TicksPerSecond} TPS{(Fast ? " (fast)" : "")}. Start: {startTime}. Lord parties tracked: {start.Count}");

            const float dt = 1f / TicksPerSecond;
            var wall = Stopwatch.StartNew();
            long tick = 0;
            long errors = 0;
            var errorKinds = new Dictionary<string, int>();

            while (!Shutdown.IsCancellationRequested && wall.Elapsed.TotalSeconds < RunSeconds)
            {
                try
                {
                    // Encounters/menus reset TimeControlMode to Stop; a server must keep advancing.
                    campaign.SetTimeControlModeLock(false);
                    campaign.TimeControlMode = Fast ? CampaignTimeControlMode.UnstoppableFastForward : CampaignTimeControlMode.UnstoppablePlay;

                    campaign.RealTick(dt);
                    campaign.Tick();
                }
                catch (Exception ex)
                {
                    errors++;
                    string sig = ex.GetType().Name + ": " + ex.StackTrace?.Split('\n')[0]?.Trim();
                    errorKinds.TryGetValue(sig, out int n);
                    errorKinds[sig] = n + 1;
                    if (n == 0) Console.WriteLine($"[HeadlessServer] tick error: {sig}");
                }
                tick++;

                if (tick % (TicksPerSecond * 5) == 0)
                {
                    Console.WriteLine($"[HeadlessServer] tick {tick} — {CampaignTime.Now} — {errors} error(s)");
                }

                if (!Fast) Shutdown.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(dt));
            }

            Console.WriteLine();
            Console.WriteLine($"[HeadlessServer] Ran {tick} ticks in {wall.Elapsed.TotalSeconds:F1}s ({tick / Math.Max(wall.Elapsed.TotalSeconds, 0.001):F0} ticks/s).");
            Console.WriteLine($"    Campaign time: {startTime} -> {CampaignTime.Now} ({(CampaignTime.Now - startTime).ToHours:F1} in-game hours)");
            ReportMovement(start);
            Console.WriteLine($"    Errors: {errors} total, {errorKinds.Count} distinct");
            foreach (var kv in errorKinds.OrderByDescending(kv => kv.Value))
            {
                Console.WriteLine($"      {kv.Value,6} x {kv.Key}");
            }
        }

        private struct Vec2Snapshot
        {
            public float X, Y;
        }

        private static Dictionary<MobileParty, Vec2Snapshot> SnapshotLordParties()
        {
            return MobileParty.All
                .Where(p => p.IsActive && p.IsLordParty && p.LeaderHero != null)
                .ToDictionary(p => p, p => new Vec2Snapshot { X = p.Position.X, Y = p.Position.Y });
        }

        /// <summary>
        /// Key S1 question: without the native navigation mesh, do parties still move sensibly?
        /// </summary>
        private static void ReportMovement(Dictionary<MobileParty, Vec2Snapshot> start)
        {
            int alive = 0, moved = 0;
            var distances = new List<float>();
            foreach (var kv in start)
            {
                MobileParty party = kv.Key;
                if (!party.IsActive) continue;
                alive++;
                float dx = party.Position.X - kv.Value.X, dy = party.Position.Y - kv.Value.Y;
                float d = (float)Math.Sqrt(dx * dx + dy * dy);
                distances.Add(d);
                if (d > 0.5f) moved++;
            }

            distances.Sort();
            float median = distances.Count > 0 ? distances[distances.Count / 2] : 0f;
            float max = distances.Count > 0 ? distances[distances.Count - 1] : 0f;
            Console.WriteLine($"    Lord parties still active: {alive}, moved >0.5: {moved}, median distance: {median:F2}, max: {max:F2}");

            foreach (MobileParty p in start.Keys.Where(p => p.IsActive).Take(5))
            {
                Console.WriteLine($"      {p.Name}: pos=({p.Position.X:F1},{p.Position.Y:F1}) moving={p.IsMoving} speed={p.Speed:F2} " +
                                  $"behavior={p.DefaultBehavior} target={p.TargetSettlement?.Name?.ToString() ?? "-"}");
            }
        }
    }
}
