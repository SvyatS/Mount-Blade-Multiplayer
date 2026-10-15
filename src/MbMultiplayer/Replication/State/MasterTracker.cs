using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Host side: remembers a hash per saveable member of every known object (and per container) and
    /// finds what changed, a time-limited slice per frame. Objects first seen through a reference get
    /// a master index immediately; their baseline hashes are taken at the end of the same frame
    /// (<see cref="SettleNewObjects"/>), i.e. in the same state the clients received them in.
    /// </summary>
    internal sealed class MasterTracker : IRefHasher
    {
        private readonly List<object> _objects = new List<object>(65536);
        private readonly Dictionary<object, int> _objectIds = new Dictionary<object, int>(65536, ReferenceComparer.Instance);
        private readonly List<ulong[]> _memberHashes = new List<ulong[]>(65536);

        private readonly List<object> _containers = new List<object>(65536);
        private readonly Dictionary<object, int> _containerIds = new Dictionary<object, int>(65536, ReferenceComparer.Instance);
        private readonly List<ulong> _containerHashes = new List<ulong>(65536);
        private readonly List<bool> _containerKnown = new List<bool>(65536);

        private readonly List<int> _newObjects = new List<int>();
        private readonly List<int> _newContainers = new List<int>();
        private readonly List<int> _changed = new List<int>(32);
        private int _objectCursor, _containerCursor;

        public int ObjectCount => _objects.Count;
        public int ContainerCount => _containers.Count;

        /// <summary>Completed full passes over all objects (for statistics).</summary>
        public int Sweeps { get; private set; }

        public ulong ObjectKey(object obj)
        {
            if (!_objectIds.TryGetValue(obj, out int id))
            {
                id = _objects.Count;
                _objects.Add(obj);
                _objectIds.Add(obj, id);
                _memberHashes.Add(null);
                _newObjects.Add(id);
            }
            return (ulong)id;
        }

        public ulong ContainerKey(object container)
        {
            if (!_containerIds.TryGetValue(container, out int id))
            {
                id = _containers.Count;
                _containers.Add(container);
                _containerIds.Add(container, id);
                _containerHashes.Add(0);
                _containerKnown.Add(false);
                _newContainers.Add(id);
            }
            return (ulong)id;
        }

        /// <summary>Adds a whole graph (on capture) and takes baselines for everything new.</summary>
        public void AddGraph(WorldGraph graph)
        {
            foreach (object o in graph.Objects) ObjectKey(o);
            foreach (object c in graph.Containers) ContainerKey(c);
            SettleNewObjects();
        }

        /// <summary>Takes baseline hashes of objects that were first referenced this frame.</summary>
        public void SettleNewObjects()
        {
            // Hashing can discover further new objects; loop until none are left.
            while (_newObjects.Count > 0 || _newContainers.Count > 0)
            {
                if (_newObjects.Count > 0)
                {
                    int id = _newObjects[_newObjects.Count - 1];
                    _newObjects.RemoveAt(_newObjects.Count - 1);
                    if (_memberHashes[id] == null) _memberHashes[id] = HashMembers(_objects[id]);
                }
                else
                {
                    int id = _newContainers[_newContainers.Count - 1];
                    _newContainers.RemoveAt(_newContainers.Count - 1);
                    if (!_containerKnown[id])
                    {
                        _containerHashes[id] = HashContainer(_containers[id]);
                        _containerKnown[id] = true;
                    }
                }
            }
        }

        private ulong[] HashMembers(object obj)
        {
            ClassInfo info = ClassInfo.For(obj.GetType());
            var hashes = new ulong[info.Members.Length];
            if (info.IsWholeTypeExcluded) return hashes;
            int ownerId = _objectIds[obj];
            for (int i = 0; i < hashes.Length; i++)
            {
                if (!info.IsSwept(i)) continue;
                object value = info.Members[i].Get(obj);
                hashes[i] = info.Members[i].Codec.Hash(value, this);
                if (value != null && info.Members[i].Codec.Kind == ValueKind.Container)
                {
                    _containerOwner[(int)ContainerKey(value)] = ownerId;
                }
            }
            return hashes;
        }

        private ulong HashContainer(object container) => ContainerInfo.For(container.GetType()).Hash(container, this);

        /// <summary>
        /// Checks objects and containers until the time budget runs out. Reports changed member
        /// indices per object and changed containers. Call <see cref="SettleNewObjects"/> after the
        /// changes have been encoded for every client.
        /// </summary>
        public void Sweep(TimeSpan budget, Action<object, List<int>> onObjectChanged, Action<object> onContainerChanged)
        {
            var sw = Stopwatch.StartNew();
            int checkedItems = 0;
            int total = _objects.Count + _containers.Count;

            while (checkedItems < total && sw.Elapsed < budget)
            {
                // Interleave objects and containers so both progress every frame.
                for (int n = 0; n < 64 && _objects.Count > 0; n++, checkedItems++)
                {
                    if (_objectCursor >= _objects.Count)
                    {
                        _objectCursor = 0;
                        Sweeps++;
                    }
                    CheckObject(_objectCursor++, onObjectChanged, onContainerChanged, couple: true);
                }
                for (int n = 0; n < 64 && _containers.Count > 0; n++, checkedItems++)
                {
                    if (_containerCursor >= _containers.Count) _containerCursor = 0;
                    CheckContainer(_containerCursor++, onObjectChanged, onContainerChanged, couple: true);
                }
            }
        }

        /// <summary>Checks everything once, synchronously (before capturing the world for a new player).</summary>
        public void SweepAll(Action<object, List<int>> onObjectChanged, Action<object> onContainerChanged)
        {
            for (int i = 0; i < _objects.Count; i++) CheckObject(i, onObjectChanged, onContainerChanged, couple: false);
            for (int i = 0; i < _containers.Count; i++) CheckContainer(i, onObjectChanged, onContainerChanged, couple: false);
        }

        // Container → the object whose member holds it (e.g. a roster's element array → the roster).
        private readonly Dictionary<int, int> _containerOwner = new Dictionary<int, int>();

        /// <summary>
        /// An object and the containers its members hold form one unit of state (a roster's count and
        /// its element array). When either changes, the other is checked in the same frame, so the
        /// client receives both in the same batch and never sees, e.g., a count larger than the array.
        /// </summary>
        private void CheckObject(int id, Action<object, List<int>> onChanged, Action<object> onContainerChanged, bool couple)
        {
            ulong[] old = _memberHashes[id];
            if (old == null) return; // baseline pending (first referenced this frame)

            object obj = _objects[id];
            ClassInfo info = ClassInfo.For(obj.GetType());
            if (info.IsWholeTypeExcluded) return;

            _changed.Clear();
            for (int i = 0; i < old.Length; i++)
            {
                if (!info.IsSwept(i)) continue;
                ulong h = info.Members[i].Codec.Hash(info.Members[i].Get(obj), this);
                if (h != old[i])
                {
                    old[i] = h;
                    _changed.Add(i);
                }
            }
            bool changed = _changed.Count > 0;
            if (changed) onChanged(obj, _changed);

            if (!changed || !couple) return;
            for (int i = 0; i < info.Members.Length; i++)
            {
                if (!info.IsSwept(i) || info.Members[i].Codec.Kind != ValueKind.Container) continue;
                object container = info.Members[i].Get(obj);
                if (container == null) continue;
                int cid = (int)ContainerKey(container);
                _containerOwner[cid] = id;
                CheckContainer(cid, onChanged, onContainerChanged, couple: false);
            }
        }

        private void CheckContainer(int id, Action<object, List<int>> onObjectChanged, Action<object> onChanged, bool couple)
        {
            if (!_containerKnown[id]) return;
            object container = _containers[id];
            ulong h = HashContainer(container);
            if (h == _containerHashes[id]) return;

            _containerHashes[id] = h;
            onChanged(container);
            if (couple && _containerOwner.TryGetValue(id, out int owner))
            {
                CheckObject(owner, onObjectChanged, onChanged, couple: false);
            }
        }
    }
}
