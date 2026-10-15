using SandBox;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.SaveSystem;
using TaleWorlds.SaveSystem.Load;

namespace MbMultiplayer.Session
{
    /// <summary>
    /// Turns the running campaign into bytes (host) and starts a game from such bytes (client),
    /// using the game's own save system with an in-memory driver.
    /// </summary>
    internal static class WorldSnapshot
    {
        private const string SnapshotName = "mbmp-world";

        private static readonly MethodInfo BuildMetaData =
            typeof(MBSaveLoad).GetMethod("GetSaveMetaData", BindingFlags.NonPublic | BindingFlags.Static);

        /// <summary>Must run on the main thread while the campaign map is active.</summary>
        public static void Capture(Action<byte[]> onCaptured)
        {
            try
            {
                // Same sequence as SaveHandler: behaviors flush state, then the metadata is built.
                CampaignEventDispatcher.Instance.OnBeforeSave();
                CampaignSaveMetaDataArgs args = Campaign.Current.SaveHandler.GetSaveMetaData();
                var metaData = (MetaData)BuildMetaData.Invoke(null, new object[] { args });

                var driver = new ByteArraySaveDriver();
                Game.Current.Save(metaData, SnapshotName, driver, result =>
                {
                    bool ok = result == SaveResult.Success && driver.Data != null;
                    ModLog.Info($"[World] Capture finished: {result}, {driver.Data?.Length ?? 0:N0} bytes");
                    if (ok) LogGraph("host after capture");
                    onCaptured(ok ? driver.Data : null);
                });
            }
            catch (Exception ex)
            {
                ModLog.Error("[World] Capture failed", ex);
                onCaptured(null);
            }
        }

        /// <summary>Spike S5: logs the object graph numbering for comparing host and client.</summary>
        public static void LogGraph(string label)
        {
            try
            {
                var graph = Replication.WorldGraph.Collect(Game.Current);
                ModLog.Info($"[S5] Graph ({label}): {graph.Describe()}");
                string file = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ModLog.FilePath),
                    $"graph-{label.Replace(' ', '-')}-{System.Diagnostics.Process.GetCurrentProcess().Id}.txt");
                System.IO.File.WriteAllLines(file, graph.Objects.Select(o =>
                    o.GetType().Name + (o is TaleWorlds.ObjectSystem.MBObjectBase mb ? " " + mb.StringId : "")));
            }
            catch (Exception ex)
            {
                ModLog.Error($"[S5] Graph collection failed ({label})", ex);
            }
        }

        /// <summary>Starts loading a received world. Call from the main menu (InitialState).</summary>
        public static bool StartLoading(byte[] data)
        {
            try
            {
                LoadResult loadResult = SaveManager.Load(SnapshotName, new ByteArraySaveDriver(data), loadAsLateInitialize: true);
                if (loadResult == null || !loadResult.Successful)
                {
                    ModLog.Error("[World] SaveManager.Load failed: " + string.Join("; ", (loadResult?.Errors ?? new LoadError[0]).Select(e => e.ToString())));
                    return false;
                }
                MBGameManager.StartNewGame(new SandBoxGameManager(loadResult));
                return true;
            }
            catch (Exception ex)
            {
                ModLog.Error("[World] Load failed", ex);
                return false;
            }
        }

        /// <summary>Like the game's InMemDriver, but returns an exact-length array and can load from given bytes.</summary>
        private sealed class ByteArraySaveDriver : ISaveDriver
        {
            public byte[] Data { get; private set; }

            public ByteArraySaveDriver(byte[] data = null)
            {
                Data = data;
            }

            public Task<SaveResultWithMessage> Save(string saveName, int version, MetaData metaData, GameData gameData)
            {
                byte[] data = gameData.GetData();
                using (var stream = new MemoryStream())
                {
                    metaData.Add("version", version.ToString());
                    metaData.Serialize(stream);
                    stream.Write(data, 0, data.Length);
                    Data = stream.ToArray();
                }
                return Task.FromResult(SaveResultWithMessage.Default);
            }

            public MetaData LoadMetaData(string saveName)
            {
                using (var stream = new MemoryStream(Data))
                {
                    return MetaData.Deserialize(stream);
                }
            }

            public LoadData Load(string saveName)
            {
                using (var stream = new MemoryStream(Data))
                {
                    MetaData metaData = MetaData.Deserialize(stream);
                    var rest = new byte[stream.Length - stream.Position];
                    stream.Read(rest, 0, rest.Length);
                    return new LoadData(metaData, GameData.CreateFrom(rest));
                }
            }

            public SaveGameFileInfo[] GetSaveGameFileInfos() => new SaveGameFileInfo[0];

            public string[] GetSaveGameFileNames() => new string[0];

            public bool Delete(string saveName) => false;

            public bool IsSaveGameFileExists(string saveName) => false;

            public bool IsWorkingAsync() => false;
        }
    }
}
