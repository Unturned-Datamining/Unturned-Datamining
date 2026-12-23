using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Events;

namespace SDG.Unturned;

public static class StaticUnityEventPrevention
{
    private class TypeInfo
    {
        /// <summary>
        /// Fields which are, or could contain, a unity event or a reference to another prefab.
        /// Null if there are none.
        /// </summary>
        public FieldInfo[] fields;

        /// <summary>
        /// True while fields are being gathered. Only visible to types which (indirectly) contain themselves.
        /// </summary>
        public bool isGatheringFields;
    }

    private static List<MonoBehaviour> components;

    private static Queue<GameObject> pendingValidation;

    private static HashSet<int> visitedGameObjects;

    private static Dictionary<Type, TypeInfo> cachedTypeInfo;

    private static FieldInfo m_PersistentCalls;

    private static MethodInfo GetListener;

    private static MethodInfo FindMethod;

    private static object[] oneArgument;

    private static FieldInfo m_TargetAssemblyTypeName;

    /// <summary>
    /// Check gameObject (and children) components for any unity events calling static methods (exploitable).
    /// </summary>
    /// <returns>True if nothing was found.</returns>
    public static bool Validate(GameObject gameObject)
    {
        bool flag = true;
        visitedGameObjects.Clear();
        pendingValidation.Clear();
        AddGameObjectToValidate(gameObject);
        GameObject result;
        while (pendingValidation.TryDequeue(out result))
        {
            components.Clear();
            result.GetComponentsInChildren(includeInactive: true, components);
            foreach (MonoBehaviour component in components)
            {
                if (!(component == null))
                {
                    flag &= ValidateFields(component, component, null);
                }
            }
        }
        return flag;
    }

    private static void AddGameObjectToValidate(GameObject rootGameObject)
    {
        if (visitedGameObjects.Add(rootGameObject.GetInstanceID()))
        {
            pendingValidation.Enqueue(rootGameObject);
        }
    }

    private static bool ValidateFields(object owner, MonoBehaviour component, FieldInfo componentField)
    {
        TypeInfo typeInfo = GetTypeInfo(owner.GetType());
        if (typeInfo.fields == null)
        {
            return true;
        }
        bool flag = true;
        FieldInfo[] fields = typeInfo.fields;
        foreach (FieldInfo fieldInfo in fields)
        {
            flag &= ValidateFieldValue(fieldInfo.GetValue(owner), component, componentField ?? fieldInfo);
        }
        return flag;
    }

    private static bool ValidateFieldValue(object value, MonoBehaviour component, FieldInfo componentField)
    {
        if (value == null)
        {
            return true;
        }
        if (value is UnityEngine.Object @object)
        {
            if (@object != null)
            {
                if (@object is Component component2)
                {
                    AddGameObjectToValidate(component2.transform.root.gameObject);
                }
                else if (@object is GameObject gameObject)
                {
                    AddGameObjectToValidate(gameObject.transform.root.gameObject);
                }
            }
            return true;
        }
        bool flag = true;
        if (value is IList list)
        {
            {
                foreach (object item in list)
                {
                    flag &= ValidateFieldValue(item, component, componentField);
                }
                return flag;
            }
        }
        if (value is UnityEventBase unityEvent)
        {
            flag &= ValidatePersistentCalls(unityEvent, component, componentField);
        }
        return flag & ValidateFields(value, component, componentField);
    }

    private static bool ValidatePersistentCalls(UnityEventBase unityEvent, MonoBehaviour component, FieldInfo componentField)
    {
        bool result = true;
        object value = m_PersistentCalls.GetValue(unityEvent);
        for (int i = 0; i < unityEvent.GetPersistentEventCount(); i++)
        {
            if (!ValidateUnityEvent(unityEvent, value, i, out var reason))
            {
                if (!string.IsNullOrEmpty(reason) && (bool)Assets.shouldValidateAssets && (Assets.currentAsset != null || Assets.currentMasterBundle != null))
                {
                    UnturnedLog.warn($"Deactivating UnityEvent {component.GetSceneHierarchyPath()} {component.GetType()} {componentField.Name} Reason: {reason} (Asset: {Assets.currentAsset?.FriendlyNameWithFriendlyType} Bundle: {Assets.currentMasterBundle?.assetBundleName})");
                }
                unityEvent.SetPersistentListenerState(i, UnityEventCallState.Off);
                result = false;
            }
        }
        return result;
    }

    private static bool IsTypeAllowed(Type type)
    {
        if (!typeof(Component).IsAssignableFrom(type) && !(type == typeof(Transform)) && !(type == typeof(GameObject)))
        {
            return type == typeof(Material);
        }
        return true;
    }

    private static bool ValidateUnityEvent(UnityEventBase unityEvent, object persistentCallGroup, int index, out string reason)
    {
        try
        {
            UnityEngine.Object persistentTarget = unityEvent.GetPersistentTarget(index);
            if (persistentTarget == null)
            {
                reason = "null target object";
                return false;
            }
            string persistentMethodName = unityEvent.GetPersistentMethodName(index);
            if (string.IsNullOrEmpty(persistentMethodName))
            {
                reason = "empty method name";
                return false;
            }
            Type type = persistentTarget.GetType();
            if (!IsTypeAllowed(type))
            {
                reason = $"target type {type} is not allowed (if valid, please open an issue)";
                return false;
            }
            oneArgument[0] = index;
            object obj = GetListener.Invoke(persistentCallGroup, oneArgument);
            if (obj == null)
            {
                reason = "null persistent call (shouldn't happen?)";
                return false;
            }
            string text = m_TargetAssemblyTypeName.GetValue(obj) as string;
            if (!string.IsNullOrEmpty(text))
            {
                Type type2 = Type.GetType(text, throwOnError: false);
                if (type2 == null)
                {
                    reason = "unable to resolve target type \"" + text + "\"";
                    return false;
                }
                if (!IsTypeAllowed(type2))
                {
                    reason = $"serialized target type {type2} is not allowed (if valid, please open an issue)";
                    return false;
                }
            }
            oneArgument[0] = obj;
            MethodInfo methodInfo = FindMethod.Invoke(unityEvent, oneArgument) as MethodInfo;
            if (methodInfo == null)
            {
                reason = "unable to find target method \"" + persistentMethodName + "\"";
                return false;
            }
            if (methodInfo.IsStatic)
            {
                reason = $"target method is static ({methodInfo})";
                return false;
            }
            reason = null;
            return true;
        }
        catch
        {
            reason = "threw an exception";
            return false;
        }
    }

    private static TypeInfo GetTypeInfo(Type type)
    {
        if (cachedTypeInfo.TryGetValue(type, out var value))
        {
            return value;
        }
        value = new TypeInfo();
        value.isGatheringFields = true;
        cachedTypeInfo.Add(type, value);
        List<FieldInfo> list = new List<FieldInfo>();
        Type type2 = type;
        do
        {
            FieldInfo[] fields = type2.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            foreach (FieldInfo fieldInfo in fields)
            {
                if (typeof(UnityEventBase).IsAssignableFrom(fieldInfo.FieldType) || (IsFieldSerialized(fieldInfo) && CanContainReferences(fieldInfo.FieldType)))
                {
                    list.Add(fieldInfo);
                }
            }
            type2 = type2.BaseType;
        }
        while (type2 != null);
        if (list.Count > 0)
        {
            value.fields = list.ToArray();
        }
        value.isGatheringFields = false;
        return value;
    }

    private static bool IsFieldSerialized(FieldInfo field)
    {
        if (field.IsInitOnly || field.IsNotSerialized)
        {
            return false;
        }
        if (!field.IsPublic)
        {
            return field.IsDefined(typeof(SerializeField), inherit: false);
        }
        return true;
    }

    /// <summary>
    /// Could a serialized field of this type contain a UnityEvent or a prefab reference?
    /// </summary>
    private static bool CanContainReferences(Type type)
    {
        if (type.IsArray)
        {
            type = type.GetElementType();
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            type = type.GetGenericArguments()[0];
        }
        if (typeof(UnityEngine.Object).IsAssignableFrom(type))
        {
            if (!(type == typeof(UnityEngine.Object)) && !(type == typeof(GameObject)))
            {
                return typeof(Component).IsAssignableFrom(type);
            }
            return true;
        }
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || !type.IsSerializable)
        {
            return false;
        }
        TypeInfo typeInfo = GetTypeInfo(type);
        if (!typeInfo.isGatheringFields)
        {
            return typeInfo.fields != null;
        }
        return true;
    }

    static StaticUnityEventPrevention()
    {
        components = new List<MonoBehaviour>();
        pendingValidation = new Queue<GameObject>();
        visitedGameObjects = new HashSet<int>();
        cachedTypeInfo = new Dictionary<Type, TypeInfo>();
        m_PersistentCalls = typeof(UnityEventBase).GetField("m_PersistentCalls", BindingFlags.Instance | BindingFlags.NonPublic);
        GetListener = Type.GetType("UnityEngine.Events.PersistentCallGroup, UnityEngine.CoreModule, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null", throwOnError: true).GetMethod("GetListener", new Type[1] { typeof(int) });
        oneArgument = new object[1];
        Type type = Type.GetType("UnityEngine.Events.PersistentCall, UnityEngine.CoreModule, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
        m_TargetAssemblyTypeName = type.GetField("m_TargetAssemblyTypeName", BindingFlags.Instance | BindingFlags.NonPublic);
        FindMethod = typeof(UnityEventBase).GetMethod("FindMethod", BindingFlags.Instance | BindingFlags.NonPublic, null, new Type[1] { type }, null);
    }
}
