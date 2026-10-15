using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.SaveSystem;
using TaleWorlds.SaveSystem.Definition;

namespace MbMultiplayer.Replication.State
{
    /// <summary>Reflection access to the internal parts of the game's save-system metadata.</summary>
    internal static class SaveSystemAccess
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly MethodInfo GetTypeDefinitionMethod = typeof(DefinitionContext).GetMethod("GetTypeDefinition", Any);
        private static readonly MethodInfo GetClassDefinitionMethod = typeof(DefinitionContext).GetMethod("GetClassDefinition", Any);
        private static readonly MethodInfo GetContainerDefinitionMethod = typeof(DefinitionContext).GetMethod("GetContainerDefinition", Any);
        private static readonly MethodInfo GetStructDefinitionMethod = typeof(DefinitionContext).GetMethod("GetStructDefinition", Any);
        private static readonly MethodInfo IsContainerMethod = typeof(SaveManager).Assembly
            .GetType("TaleWorlds.SaveSystem.TypeExtensions").GetMethods(Any)
            .First(m => m.Name == "IsContainer" && m.GetParameters().Length == 2);

        private static readonly Type BasicTypeDefinitionType = typeof(SaveManager).Assembly.GetType("TaleWorlds.SaveSystem.Definition.BasicTypeDefinition");
        private static readonly PropertyInfo BasicSerializerProperty = BasicTypeDefinitionType.GetProperty("Serializer", Any);
        private static readonly PropertyInfo IsClassDefinitionProperty = typeof(TypeDefinition).GetProperty("IsClassDefinition", Any);

        private static readonly Dictionary<Type, TypeDefinitionBase> TypeDefinitions = new Dictionary<Type, TypeDefinitionBase>();
        private static readonly Dictionary<Type, ContainerType> ContainerTypes = new Dictionary<Type, ContainerType>();

        public static DefinitionContext Definitions => WorldGraph.Definitions;

        public static TypeDefinitionBase GetTypeDefinition(Type type)
        {
            if (!TypeDefinitions.TryGetValue(type, out TypeDefinitionBase definition))
            {
                definition = (TypeDefinitionBase)GetTypeDefinitionMethod.Invoke(Definitions, new object[] { type });
                TypeDefinitions[type] = definition;
            }
            return definition;
        }

        public static TypeDefinition GetClassDefinition(Type type) =>
            (TypeDefinition)GetClassDefinitionMethod.Invoke(Definitions, new object[] { type });

        public static ContainerDefinition GetContainerDefinition(Type type) =>
            (ContainerDefinition)GetContainerDefinitionMethod.Invoke(Definitions, new object[] { type });

        public static TypeDefinition GetStructDefinition(Type type) =>
            (TypeDefinition)GetStructDefinitionMethod.Invoke(Definitions, new object[] { type });

        public static bool IsClassDefinition(TypeDefinition definition) => (bool)IsClassDefinitionProperty.GetValue(definition);

        public static bool IsBasicType(TypeDefinitionBase definition) => BasicTypeDefinitionType.IsInstanceOfType(definition);

        public static IBasicTypeSerializer BasicSerializer(TypeDefinitionBase definition) =>
            (IBasicTypeSerializer)BasicSerializerProperty.GetValue(definition);

        public static bool IsContainer(Type type, out ContainerType containerType)
        {
            if (!ContainerTypes.TryGetValue(type, out containerType))
            {
                var args = new object[] { type, null };
                containerType = (bool)IsContainerMethod.Invoke(null, args) ? (ContainerType)args[1] : ContainerType.None;
                ContainerTypes[type] = containerType;
            }
            return containerType != ContainerType.None;
        }
    }
}
