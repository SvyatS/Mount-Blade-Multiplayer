using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using TaleWorlds.Library;
using TaleWorlds.SaveSystem;
using TaleWorlds.SaveSystem.Definition;

namespace MbMultiplayer.Replication.State
{
    /// <summary>Resolves references while hashing (host master numbering).</summary>
    internal interface IRefHasher
    {
        ulong ObjectKey(object obj);
        ulong ContainerKey(object container);
    }

    /// <summary>Resolves references while encoding for one client (may register new objects).</summary>
    internal interface IRefEncoder
    {
        int ObjectId(object obj);
        int ContainerId(object container);
    }

    /// <summary>Resolves references while decoding on the client.</summary>
    internal interface IRefDecoder
    {
        object Object(int id);
        object Container(int id);
    }

    internal enum ValueKind : byte
    {
        Object,
        Container,
        String,
        Enum,
        Basic,
        Struct,
    }

    /// <summary>
    /// How a value of a declared member type is hashed, written and read. Classification mirrors the
    /// save system (VariableSaveData.InitializeData): containers, strings, class/interface references,
    /// enums, basic types (written by the game's own serializers) and custom structs (by members).
    /// </summary>
    internal sealed class TypeCodec
    {
        private static readonly Dictionary<Type, TypeCodec> Cache = new Dictionary<Type, TypeCodec>();

        public readonly Type Type;
        public readonly ValueKind Kind;
        private IBasicTypeSerializer _basic;
        private MemberAccess[] _structMembers;

        private const byte NullTag = 0;
        private const byte ValueTag = 1;

        // Object-kind members (declared as a class, interface or object) can hold values that are not
        // replicated objects: strings and boxed structs/enums. Those travel inline with their type.
        private const byte InlineStringTag = 2;
        private const byte InlineValueTag = 3;

        private static readonly Dictionary<Type, bool> IsReferenceTypeCache = new Dictionary<Type, bool>();

        /// <summary>True if values of this runtime type are replicated objects (have a class definition).</summary>
        private static bool IsReplicatedObject(Type runtimeType)
        {
            if (!IsReferenceTypeCache.TryGetValue(runtimeType, out bool result))
            {
                result = runtimeType != typeof(string) && !runtimeType.IsValueType
                         && SaveSystemAccess.GetClassDefinition(runtimeType) != null;
                IsReferenceTypeCache[runtimeType] = result;
            }
            return result;
        }

        private TypeCodec(Type type, ValueKind kind)
        {
            Type = type;
            Kind = kind;
        }

        public static TypeCodec For(Type declaredType)
        {
            if (Cache.TryGetValue(declaredType, out TypeCodec codec)) return codec;

            TypeDefinitionBase def = SaveSystemAccess.GetTypeDefinition(declaredType);
            if (def is ContainerDefinition || SaveSystemAccess.IsContainer(declaredType, out _))
            {
                codec = new TypeCodec(declaredType, ValueKind.Container);
            }
            else if (declaredType == typeof(string))
            {
                codec = new TypeCodec(declaredType, ValueKind.String);
            }
            else if ((def is TypeDefinition td && SaveSystemAccess.IsClassDefinition(td)) || def?.GetType().Name == "InterfaceDefinition"
                     || (def == null && (declaredType.IsInterface || !declaredType.IsValueType)))
            {
                codec = new TypeCodec(declaredType, ValueKind.Object);
            }
            else if (def?.GetType().Name == "EnumDefinition" || declaredType.IsEnum)
            {
                codec = new TypeCodec(declaredType, ValueKind.Enum);
            }
            else if (def != null && SaveSystemAccess.IsBasicType(def))
            {
                codec = new TypeCodec(declaredType, ValueKind.Basic) { _basic = SaveSystemAccess.BasicSerializer(def) };
            }
            else
            {
                codec = new TypeCodec(declaredType, ValueKind.Struct);
                Cache[declaredType] = codec; // before members: a struct may (indirectly) mention itself
                var structDef = (TypeDefinition)def ?? SaveSystemAccess.GetStructDefinition(declaredType)
                                ?? throw new InvalidOperationException("No save definition for struct " + declaredType);
                codec._structMembers = structDef.MemberDefinitions.Select(m => new MemberAccess(m)).ToArray();
                return codec;
            }
            Cache[declaredType] = codec;
            return codec;
        }

        public ulong Hash(object value, IRefHasher refs)
        {
            if (value == null) return 0x9E3779B97F4A7C15UL;
            switch (Kind)
            {
                case ValueKind.Object:
                    if (value is string s) return Fnv.String(6, s);
                    if (!IsReplicatedObject(value.GetType())) return Fnv.Mix(7, For(value.GetType()).Hash(value, refs));
                    return Fnv.Mix(1, refs.ObjectKey(value));
                case ValueKind.Container:
                    // Arrays cannot change length in place; include it so a new array is noticed.
                    ulong key = refs.ContainerKey(value);
                    return Fnv.Mix(2, value is Array array ? key ^ ((ulong)array.Length << 40) : key);
                case ValueKind.String: return Fnv.String(3, (string)value);
                case ValueKind.Enum: return Fnv.Mix(4, (ulong)Convert.ToInt64(value));
                case ValueKind.Basic:
                    var hasher = new HashingWriter();
                    _basic.Serialize(hasher, value);
                    return hasher.Hash;
                default:
                    ulong h = 5;
                    foreach (MemberAccess m in _structMembers)
                    {
                        h = Fnv.Mix(h, m.Codec.Hash(m.Get(value), refs));
                    }
                    return h;
            }
        }

        public void Write(NetDataWriter w, object value, IRefEncoder refs, NetWriterAdapter adapter)
        {
            if (value == null)
            {
                w.Put(NullTag);
                return;
            }
            if (Kind == ValueKind.Object && !IsReplicatedObject(value.GetType()))
            {
                if (value is string s)
                {
                    w.Put(InlineStringTag);
                    w.Put(s);
                    return;
                }
                w.Put(InlineValueTag);
                SaveSystemAccess.GetTypeDefinition(value.GetType()).SaveId.WriteTo(adapter);
                For(value.GetType()).Write(w, value, refs, adapter);
                return;
            }
            w.Put(ValueTag);
            switch (Kind)
            {
                case ValueKind.Object: w.PutVarUInt((uint)refs.ObjectId(value)); break;
                case ValueKind.Container: w.PutVarUInt((uint)refs.ContainerId(value)); break;
                case ValueKind.String: w.Put((string)value); break;
                case ValueKind.Enum: w.Put(Convert.ToInt64(value)); break;
                case ValueKind.Basic: _basic.Serialize(adapter, value); break;
                default:
                    foreach (MemberAccess m in _structMembers)
                    {
                        m.Codec.Write(w, m.Get(value), refs, adapter);
                    }
                    break;
            }
        }

        public object Read(NetDataReader r, IRefDecoder refs, NetReaderAdapter adapter)
        {
            byte tag = r.GetByte();
            if (tag == NullTag) return null;
            if (tag == InlineStringTag) return r.GetString();
            if (tag == InlineValueTag)
            {
                SaveId saveId = SaveId.ReadSaveIdFrom(adapter);
                Type runtimeType = SaveSystemAccess.Definitions.TryGetTypeDefinition(saveId)?.Type
                                   ?? throw new ProtocolException("unknown inline type " + saveId.GetStringId());
                return For(runtimeType).Read(r, refs, adapter);
            }
            switch (Kind)
            {
                case ValueKind.Object: return refs.Object((int)r.GetVarUInt());
                case ValueKind.Container: return refs.Container((int)r.GetVarUInt());
                case ValueKind.String: return r.GetString();
                case ValueKind.Enum: return Enum.ToObject(Type, r.GetLong());
                case ValueKind.Basic: return _basic.Deserialize(adapter);
                default:
                    object boxed = Activator.CreateInstance(Type);
                    foreach (MemberAccess m in _structMembers)
                    {
                        m.Set(boxed, m.Codec.Read(r, refs, adapter));
                    }
                    return boxed;
            }
        }
    }

    /// <summary>One saveable member: read, write and its value codec.</summary>
    internal sealed class MemberAccess
    {
        public readonly MemberDefinition Definition;
        public readonly string Name;
        private TypeCodec _codec;
        private readonly FieldInfo _field;
        private readonly MethodInfo _setter;

        public MemberAccess(MemberDefinition definition)
        {
            Definition = definition;
            Name = definition.MemberInfo.DeclaringType?.Name + "." + definition.MemberInfo.Name;
            _field = (definition as FieldDefinition)?.FieldInfo;
            _setter = (definition as PropertyDefinition)?.SetMethod;
        }

        /// <summary>Resolved lazily: struct codecs can be mutually referencing.</summary>
        public TypeCodec Codec => _codec ?? (_codec = TypeCodec.For(Definition.GetMemberType()));

        public object Get(object target) => Definition.GetValue(target);

        public void Set(object target, object value)
        {
            if (_field != null) _field.SetValue(target, value);
            else _setter.Invoke(target, new[] { value });
        }
    }

    /// <summary>Saveable members of a class, with replication exclusions applied.</summary>
    internal sealed class ClassInfo
    {
        private static readonly Dictionary<Type, ClassInfo> Cache = new Dictionary<Type, ClassInfo>();

        public readonly Type Type;
        public readonly TypeDefinition Definition;
        public readonly MemberAccess[] Members;

        /// <summary>Never replicated (local to each player).</summary>
        public readonly bool[] Excluded;

        /// <summary>Not swept (carried by the fast channel), but sent when the object is created.</summary>
        public readonly bool[] FastChannel;

        /// <summary>Swept, but sent at most every few seconds.</summary>
        public readonly bool[] Volatile;

        private ClassInfo(Type type)
        {
            Type = type;
            Definition = SaveSystemAccess.GetClassDefinition(type) ?? throw new InvalidOperationException("No save definition for " + type);
            Members = Definition.MemberDefinitions.Select(m => new MemberAccess(m)).ToArray();
            Excluded = Members.Select(m => ReplicationExclusions.IsLocalOnly(m.Name)).ToArray();
            FastChannel = Members.Select(m => ReplicationExclusions.IsFastChannel(m.Name)).ToArray();
            Volatile = Members.Select(m => ReplicationExclusions.IsVolatile(m.Name)).ToArray();
            CheckExempt = Members.Select(m => ReplicationExclusions.IsCheckExempt(m.Name)).ToArray();
        }

        /// <summary>Replicated but not compared by the desync check.</summary>
        public readonly bool[] CheckExempt;

        /// <summary>Members the desync check compares.</summary>
        public bool IsChecked(int index) => IsSwept(index) && !Volatile[index] && !CheckExempt[index];

        /// <summary>Members the sweep watches.</summary>
        public bool IsSwept(int index) => !Excluded[index] && !FastChannel[index];

        public static ClassInfo For(Type type)
        {
            if (!Cache.TryGetValue(type, out ClassInfo info))
            {
                info = new ClassInfo(type);
                Cache[type] = info;
            }
            return info;
        }

        public bool IsWholeTypeExcluded => ReplicationExclusions.IsTypeExcluded(Type);

        public object CreateUninitialized() => FormatterServices.GetUninitializedObject(Type);
    }

    /// <summary>A replicated container: kind, element codecs, read/write of its whole contents.</summary>
    internal sealed class ContainerInfo
    {
        private static readonly Dictionary<Type, ContainerInfo> Cache = new Dictionary<Type, ContainerInfo>();

        public readonly Type Type;
        public readonly ContainerType Kind;
        public readonly ContainerDefinition Definition;
        private readonly TypeCodec _element, _key, _value;
        private readonly Type _elementType;

        private ContainerInfo(Type type)
        {
            Type = type;
            SaveSystemAccess.IsContainer(type, out Kind);
            Definition = SaveSystemAccess.GetContainerDefinition(type);
            if (Kind == ContainerType.Dictionary)
            {
                Type[] args = type.GetGenericArguments();
                _key = TypeCodec.For(args[0]);
                _value = TypeCodec.For(args[1]);
            }
            else
            {
                _elementType = type.IsArray ? type.GetElementType() : type.GetGenericArguments()[0];
                _element = TypeCodec.For(_elementType);
            }
        }

        public static ContainerInfo For(Type type)
        {
            if (!Cache.TryGetValue(type, out ContainerInfo info))
            {
                info = new ContainerInfo(type);
                Cache[type] = info;
            }
            return info;
        }

        public ulong Hash(object container, IRefHasher refs)
        {
            ulong h = Fnv.Offset;
            if (Kind == ContainerType.Dictionary)
            {
                foreach (DictionaryEntry e in (IDictionary)container)
                {
                    h = Fnv.Mix(h, _key.Hash(e.Key, refs));
                    h = Fnv.Mix(h, _value.Hash(e.Value, refs));
                }
            }
            else
            {
                foreach (object item in (IEnumerable)container)
                {
                    h = Fnv.Mix(h, _element.Hash(item, refs));
                }
            }
            return h;
        }

        /// <summary>Per-element hashes (dictionary entries: key and value combined), for desync detail.</summary>
        public List<ulong> ElementHashes(object container, IRefHasher refs)
        {
            var result = new List<ulong>();
            if (Kind == ContainerType.Dictionary)
            {
                foreach (DictionaryEntry e in (IDictionary)container)
                {
                    result.Add(Fnv.Mix(_key.Hash(e.Key, refs), _value.Hash(e.Value, refs)));
                }
            }
            else
            {
                foreach (object item in (IEnumerable)container) result.Add(_element.Hash(item, refs));
            }
            return result;
        }

        public int Count(object container) =>
            container is ICollection c ? c.Count : ((IEnumerable)container).Cast<object>().Count();

        public void Write(NetDataWriter w, object container, IRefEncoder refs, NetWriterAdapter adapter)
        {
            w.PutVarUInt((uint)Count(container));
            if (Kind == ContainerType.Dictionary)
            {
                foreach (DictionaryEntry e in (IDictionary)container)
                {
                    _key.Write(w, e.Key, refs, adapter);
                    _value.Write(w, e.Value, refs, adapter);
                }
            }
            else
            {
                foreach (object item in (IEnumerable)container)
                {
                    _element.Write(w, item, refs, adapter);
                }
            }
        }

        /// <summary>Arrays and dictionaries can be changed element by element; a list's elements move.</summary>
        public bool HasStableElements => Kind == ContainerType.Array || Kind == ContainerType.Dictionary;

        /// <summary>
        /// One number per element for finding the changed ones: arrays the values, dictionaries the
        /// values too, with <paramref name="keys"/> telling whether the same keys are still there.
        /// </summary>
        public ulong[] ValueHashes(object container, IRefHasher refs, out ulong keys)
        {
            var hashes = new ulong[Count(container)];
            keys = Fnv.Offset;
            int i = 0;
            if (Kind == ContainerType.Dictionary)
            {
                foreach (DictionaryEntry e in (IDictionary)container)
                {
                    keys = Fnv.Mix(keys, _key.Hash(e.Key, refs));
                    hashes[i++] = _value.Hash(e.Value, refs);
                }
            }
            else
            {
                foreach (object item in (IEnumerable)container) hashes[i++] = _element.Hash(item, refs);
            }
            return hashes;
        }

        /// <summary>Writes the elements at these positions (ascending).</summary>
        public void WriteElements(NetDataWriter w, object container, List<int> positions, IRefEncoder refs, NetWriterAdapter adapter)
        {
            w.PutVarUInt((uint)positions.Count);
            if (Kind == ContainerType.Array)
            {
                var array = (Array)container;
                foreach (int position in positions)
                {
                    w.PutVarUInt((uint)position);
                    _element.Write(w, array.GetValue(position), refs, adapter);
                }
                return;
            }
            int i = 0, next = 0;
            foreach (DictionaryEntry e in (IDictionary)container)
            {
                if (next == positions.Count) break;
                if (i++ != positions[next]) continue;
                next++;
                _key.Write(w, e.Key, refs, adapter);
                _value.Write(w, e.Value, refs, adapter);
            }
        }

        public void ReadElements(NetDataReader r, object container, IRefDecoder refs, NetReaderAdapter adapter)
        {
            int count = (int)r.GetVarUInt();
            for (int i = 0; i < count; i++)
            {
                if (Kind == ContainerType.Array)
                {
                    int position = (int)r.GetVarUInt();
                    object item = _element.Read(r, refs, adapter);
                    var array = (Array)container;
                    // A shorter local array has diverged; the desync check repairs it.
                    if (position < array.Length) array.SetValue(item, position);
                }
                else
                {
                    object key = _key.Read(r, refs, adapter);
                    object value = _value.Read(r, refs, adapter);
                    if (key != null) ((IDictionary)container)[key] = value;
                }
            }
        }

        /// <summary>Creates an empty container like the loader does (ContainerHeaderLoadData.CreateObject).</summary>
        public object Create(int arrayLength)
        {
            switch (Kind)
            {
                case ContainerType.Array: return Array.CreateInstance(_elementType, arrayLength);
                case ContainerType.List: return Activator.CreateInstance(typeof(MBList<>).MakeGenericType(Type.GetGenericArguments()));
                default: return Activator.CreateInstance(Type, nonPublic: true);
            }
        }

        /// <summary>
        /// Replaces the contents. Returns the container to use from now on: an array whose length
        /// changed is replaced by a new array.
        /// </summary>
        public object ReadInto(NetDataReader r, object container, IRefDecoder refs, NetReaderAdapter adapter)
        {
            int count = (int)r.GetVarUInt();
            if (Kind == ContainerType.Dictionary)
            {
                var dictionary = (IDictionary)container;
                dictionary.Clear();
                for (int i = 0; i < count; i++)
                {
                    object key = _key.Read(r, refs, adapter);
                    object value = _value.Read(r, refs, adapter);
                    if (key != null) dictionary[key] = value;
                }
                return container;
            }

            var items = new object[count];
            for (int i = 0; i < count; i++) items[i] = _element.Read(r, refs, adapter);

            if (Kind == ContainerType.Array)
            {
                var array = (Array)container;
                if (array.Length != count) array = Array.CreateInstance(_elementType, count);
                for (int i = 0; i < count; i++) array.SetValue(items[i], i);
                return array;
            }

            if (container is IList list)
            {
                list.Clear();
                foreach (object item in items) list.Add(item);
                return container;
            }

            // Queue<T> and custom list types without IList: use their own Clear/Add/Enqueue.
            Type t = container.GetType();
            t.GetMethod("Clear", Type.EmptyTypes)?.Invoke(container, null);
            MethodInfo add = t.GetMethod("Add", new[] { _elementType }) ?? t.GetMethod("Enqueue", new[] { _elementType })
                             ?? throw new NotSupportedException("Cannot fill container " + t);
            foreach (object item in items) add.Invoke(container, new[] { item });
            return container;
        }
    }
}
