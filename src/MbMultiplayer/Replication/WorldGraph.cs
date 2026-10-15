using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TaleWorlds.ObjectSystem;
using TaleWorlds.SaveSystem;
using TaleWorlds.SaveSystem.Definition;
using TaleWorlds.SaveSystem.Save;

namespace MbMultiplayer.Replication
{
    /// <summary>
    /// The world as the save system sees it: every saveable object and container reachable from the
    /// root, numbered in the save system's own breadth-first order. A save file stores objects in this
    /// order and the loader recreates them in it, so host (right after capturing) and client (right
    /// after loading) get the same numbering — the basis for addressing objects over the network.
    /// </summary>
    internal sealed class WorldGraph
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        public List<object> Objects { get; private set; }
        public List<object> Containers { get; private set; }
        public double CollectMilliseconds { get; private set; }

        public static DefinitionContext Definitions
        {
            get
            {
                FieldInfo field = typeof(SaveManager).GetField("_definitionContext", Any);
                if (field.GetValue(null) == null)
                {
                    SaveManager.InitializeGlobalDefinitionContext();
                }
                return (DefinitionContext)field.GetValue(null);
            }
        }

        private static readonly Assembly SaveSystem = typeof(SaveManager).Assembly;
        private static readonly MethodInfo IsContainerMethod = SaveSystem.GetType("TaleWorlds.SaveSystem.TypeExtensions")
            .GetMethods(Any).First(m => m.Name == "IsContainer" && m.GetParameters().Length == 2);
        private static readonly MethodInfo ObjectChildren = SaveSystem.GetType("TaleWorlds.SaveSystem.Save.ObjectSaveData")
            .GetMethods(Any).First(m => m.Name == "GetChildObjects" && m.GetParameters().Length == 4);
        private static readonly MethodInfo ContainerChildren = SaveSystem.GetType("TaleWorlds.SaveSystem.Save.ContainerSaveData")
            .GetMethods(Any).First(m => m.Name == "GetChildObjects" && m.GetParameters().Length == 5);
        private static readonly MethodInfo GetClassDefinition = typeof(DefinitionContext).GetMethod("GetClassDefinition", Any);
        private static readonly MethodInfo GetContainerDefinition = typeof(DefinitionContext).GetMethod("GetContainerDefinition", Any);

        /// <summary>
        /// Save-time artefacts: campaign behaviors dump their state into BehaviorSaveData objects when
        /// saving, and the loader consumes them. They exist on the host after a capture but not on a
        /// client after loading, so they are not part of the live world.
        /// </summary>
        private static bool IsExcluded(object o) => o.GetType().Name == "BehaviorSaveData";

        /// <summary>Same breadth-first walk as SaveContext.CollectObjects, minus excluded objects.</summary>
        public static WorldGraph Collect(object root)
        {
            var sw = Stopwatch.StartNew();
            DefinitionContext definitions = Definitions;
            var context = new SaveContext(definitions);
            var objects = new List<object>(65536);
            var objectIds = new Dictionary<object, int>(65536);
            var containers = new List<object>(65536);
            var containerIds = new Dictionary<object, int>(65536);
            var queue = new Queue<object>(1024);
            var children = new List<object>(256);
            queue.Enqueue(root);

            while (queue.Count > 0)
            {
                object obj = queue.Dequeue();
                if (IsExcluded(obj)) continue;
                Type type = obj.GetType();

                var isContainerArgs = new object[] { type, null };
                if ((bool)IsContainerMethod.Invoke(null, isContainerArgs))
                {
                    if (containerIds.ContainsKey(obj)) continue;
                    containerIds.Add(obj, containers.Count);
                    containers.Add(obj);
                    object definition = GetContainerDefinition.Invoke(definitions, new object[] { type });
                    ContainerChildren.Invoke(null, new[] { context, definition, isContainerArgs[1], obj, children });
                }
                else
                {
                    if (objectIds.ContainsKey(obj)) continue;
                    objectIds.Add(obj, objects.Count);
                    objects.Add(obj);
                    object definition = GetClassDefinition.Invoke(definitions, new object[] { type })
                                        ?? throw new InvalidOperationException("No save definition for " + type);
                    ObjectChildren.Invoke(null, new[] { context, definition, obj, children });
                }

                foreach (object child in children)
                {
                    if (child != null) queue.Enqueue(child);
                }
                children.Clear();
            }

            return new WorldGraph
            {
                Objects = objects,
                Containers = containers,
                CollectMilliseconds = sw.Elapsed.TotalMilliseconds,
            };
        }

        /// <summary>Order-sensitive hash of object types and MBGUIDs, and of container types.</summary>
        public ulong Signature()
        {
            ulong hash = 1469598103934665603UL;
            foreach (object o in Objects)
            {
                hash = Fnv(hash, o.GetType().FullName);
                if (o is MBObjectBase mb) hash = Fnv(hash, mb.Id.InternalValue);
            }
            foreach (object c in Containers)
            {
                hash = Fnv(hash, c.GetType().FullName);
            }
            return hash;
        }

        public string Describe() =>
            $"{Objects.Count} objects, {Containers.Count} containers, signature {Signature():X16}, collected in {CollectMilliseconds:F0} ms";

        /// <summary>First index where two graphs differ, for diagnostics.</summary>
        public static string FirstDifference(IReadOnlyList<string> a, IReadOnlyList<string> b)
        {
            int n = Math.Min(a.Count, b.Count);
            for (int i = 0; i < n; i++)
            {
                if (a[i] != b[i]) return $"#{i}: {a[i]} vs {b[i]}";
            }
            return a.Count == b.Count ? "none" : $"length {a.Count} vs {b.Count}";
        }

        private static ulong Fnv(ulong hash, string text)
        {
            foreach (char ch in text)
            {
                hash ^= ch;
                hash *= 1099511628211UL;
            }
            return hash;
        }

        private static ulong Fnv(ulong hash, uint value)
        {
            for (int i = 0; i < 4; i++)
            {
                hash ^= (value >> (i * 8)) & 0xFF;
                hash *= 1099511628211UL;
            }
            return hash;
        }
    }
}
