using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace MbMultiplayer.Diagnostics
{
    /// <summary>
    /// A class whose static fields look up game members through <see cref="GameApi"/>. The start-up
    /// check runs its static constructor, so every lookup happens (and is counted) before a session.
    /// Its static fields must not need a running game.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class UsesGameApiAttribute : Attribute
    {
    }

    /// <summary>
    /// The one place the mod looks up game members by name. The compiler does not check such names, so
    /// a game update can remove one silently: every lookup is recorded here, and a missing member is
    /// an error in the log, a message in the game and a failed test scenario (GameTargets).
    /// Lookups never throw: they return null and the feature fails where it is used.
    /// </summary>
    internal static class GameApi
    {
        public const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly object Sync = new object();
        private static readonly HashSet<string> Known = new HashSet<string>();
        private static readonly List<string> MissingNames = new List<string>();

        public static int Total
        {
            get { lock (Sync) return Known.Count; }
        }

        public static string[] Missing
        {
            get { lock (Sync) return MissingNames.ToArray(); }
        }

        /// <summary>Everything looked up so far (scripts/check-targets.ps1 -List, to compare game versions).</summary>
        public static string[] All
        {
            get { lock (Sync) return Known.OrderBy(n => n, StringComparer.Ordinal).ToArray(); }
        }

        /// <summary>Records one lookup of <paramref name="name"/>; returns whether it was found.</summary>
        public static bool Record(string kind, string name, bool found)
        {
            string entry = kind + " " + name;
            bool isNew;
            lock (Sync)
            {
                isNew = Known.Add(entry);
                if (isNew && !found) MissingNames.Add(entry);
            }
            if (isNew && !found) ModLog.Error($"[Targets] MISSING {entry}");
            return found;
        }

        private static T Checked<T>(string kind, string name, Func<T> find) where T : class
        {
            T found = null;
            try
            {
                found = find();
            }
            catch (Exception ex)
            {
                ModLog.Error($"[Targets] Looking up {kind} {name} failed", ex);
            }
            Record(kind, name, found != null);
            return found;
        }

        public static Type Type(string fullName) => Checked("type", fullName, () => AccessTools.TypeByName(fullName));

        public static FieldInfo Field(Type type, string name) =>
            Checked("field", $"{type?.Name}.{name}", () => type == null ? null : AccessTools.Field(type, name));

        public static PropertyInfo Property(Type type, string name) =>
            Checked("property", $"{type?.Name}.{name}", () => type == null ? null : AccessTools.Property(type, name));

        public static MethodInfo Method(Type type, string name, params Type[] parameters) =>
            Checked("method", $"{type?.Name}.{name}", () => type == null ? null
                : AccessTools.Method(type, name, parameters.Length == 0 ? null : parameters));

        /// <summary>An overload chosen by its number of parameters (for signatures with internal types).</summary>
        public static MethodInfo Overload(Type type, string name, int parameterCount) =>
            Checked("method", $"{type?.Name}.{name}/{parameterCount}",
                    () => type?.GetMethods(Any).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameterCount));

        public static MethodInfo Setter(Type type, string property) =>
            Checked("setter", $"{type?.Name}.{property}", () => type == null ? null : AccessTools.PropertySetter(type, property));

        /// <summary>A delegate to a method found above; null (recorded as missing) if the signature does not fit.</summary>
        public static T Delegate<T>(MethodInfo method) where T : System.Delegate =>
            method == null ? null : Checked("delegate", $"{method.DeclaringType?.Name}.{method.Name}", () => AccessTools.MethodDelegate<T>(method));

        public static AccessTools.FieldRef<TOwner, TField> FieldRef<TOwner, TField>(string name) where TOwner : class
        {
            FieldInfo field = Field(typeof(TOwner), name);
            return field == null ? null : Checked("field access", $"{typeof(TOwner).Name}.{name}", () => AccessTools.FieldRefAccess<TOwner, TField>(field));
        }
    }
}
