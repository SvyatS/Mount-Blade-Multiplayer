using MbMultiplayer.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TaleWorlds.SaveSystem;
using TaleWorlds.SaveSystem.Definition;

namespace MbMultiplayer.Replication.State
{
    /// <summary>Reflection access to the internal parts of the game's save-system metadata.</summary>
    [UsesGameApi]
    internal static class SaveSystemAccess
    {
        private static readonly MethodInfo GetTypeDefinitionMethod = GameApi.Method(typeof(DefinitionContext), "GetTypeDefinition");
        private static readonly MethodInfo GetClassDefinitionMethod = GameApi.Method(typeof(DefinitionContext), "GetClassDefinition");
        private static readonly MethodInfo GetContainerDefinitionMethod = GameApi.Method(typeof(DefinitionContext), "GetContainerDefinition");
        private static readonly MethodInfo GetStructDefinitionMethod = GameApi.Method(typeof(DefinitionContext), "GetStructDefinition");
        private static readonly MethodInfo IsContainerMethod = GameApi.Overload(GameApi.Type("TaleWorlds.SaveSystem.TypeExtensions"), "IsContainer", 2);

        private static readonly Type BasicTypeDefinitionType = GameApi.Type("TaleWorlds.SaveSystem.Definition.BasicTypeDefinition");
        private static readonly PropertyInfo BasicSerializerProperty = GameApi.Property(BasicTypeDefinitionType, "Serializer");
        private static readonly PropertyInfo IsClassDefinitionProperty = GameApi.Property(typeof(TypeDefinition), "IsClassDefinition");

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
