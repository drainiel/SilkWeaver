// Build-time replacement for HarmonyLib.
//
// Nothing here patches anything at runtime. The [HarmonyPatch] family of attributes is purely
// declarative: SilkWeaver reads them from the compiled assembly and statically weaves every
// Prefix / Postfix / Finalizer (and the one transpiler) into Assembly-CSharp.dll, using the same
// argument-injection rules as Harmony (__instance, __result, __state, ___field, by-name args,
// __originalMethod, __args, bool-returning prefixes that skip the original).
//
// Each woven call site is guarded by a "gate" (a static bool): by default Isolation.MenuOn for
// patch classes in BossRush.Menu / BossRush.Patches and Isolation.RunOn for everything else, which
// reproduces the original mod's install/uninstall-on-demand Harmony isolation.
//
// AccessTools / Traverse / FieldRef are tiny reflection-only helpers (no Reflection.Emit).
using System;
using System.Reflection;

namespace BossRush.Compat;

internal enum MethodType
{
	Normal,
	Getter,
	Setter,
	Constructor,
	StaticConstructor,
	Enumerator,
	Async
}

/// <summary>Patch target. Unlike Harmony, AllowMultiple is true: one class may target several methods
/// (this replaces Harmony's runtime TargetMethods()).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
internal sealed class HarmonyPatch : Attribute
{
	public Type declaringType;

	public string methodName;

	public Type[] argumentTypes;

	public MethodType methodType;

	public HarmonyPatch()
	{
	}

	public HarmonyPatch(Type declaringType, string methodName)
	{
		this.declaringType = declaringType;
		this.methodName = methodName;
	}

	public HarmonyPatch(Type declaringType, string methodName, params Type[] argumentTypes)
	{
		this.declaringType = declaringType;
		this.methodName = methodName;
		this.argumentTypes = argumentTypes;
	}

	public HarmonyPatch(Type declaringType, string methodName, MethodType methodType)
	{
		this.declaringType = declaringType;
		this.methodName = methodName;
		this.methodType = methodType;
	}
}

/// <summary>SilkWeaver extension: patch every concrete declaration of the named methods on
/// <paramref name="baseType"/> and on every type in Assembly-CSharp deriving from / implementing it.
/// Static stand-in for patching "whatever runtime type Platform.Current happens to be".</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class HarmonyPatchAllDerived : Attribute
{
	public Type baseType;

	public string[] methodNames;

	public HarmonyPatchAllDerived(Type baseType, params string[] methodNames)
	{
		this.baseType = baseType;
		this.methodNames = methodNames;
	}
}

/// <summary>SilkWeaver extension: overrides the default gate with a static bool property/field.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class PatchGate : Attribute
{
	public Type type;

	public string member;

	public PatchGate(Type type, string member)
	{
		this.type = type;
		this.member = member;
	}
}

/// <summary>SilkWeaver extension: the patch is always active (used by the GameManager.Awake bootstrap).</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class Ungated : Attribute
{
}

/// <summary>SilkWeaver extension: static form of a call-redirecting transpiler.
/// In the target method, every <c>call <paramref name="callType"/>::<paramref name="callName"/></c>
/// that directly follows <c>ldfld <paramref name="fieldType"/>::<paramref name="fieldName"/>; mul</c>
/// is replaced by <c>ldarg.0; call <paramref name="newType"/>::<paramref name="newName"/></c>
/// (the replacement takes the original arguments plus <c>this</c>), behind the patch gate.
/// The build fails unless exactly <see cref="expectedMatches"/> sites are found.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class StaticCallRedirect : Attribute
{
	public Type callType;

	public string callName;

	public Type fieldType;

	public string fieldName;

	public Type newType;

	public string newName;

	public int expectedMatches = 1;

	public StaticCallRedirect(Type callType, string callName, Type fieldType, string fieldName, Type newType, string newName)
	{
		this.callType = callType;
		this.callName = callName;
		this.fieldType = fieldType;
		this.fieldName = fieldName;
		this.newType = newType;
		this.newName = newName;
	}
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class HarmonyPrefix : Attribute
{
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class HarmonyPostfix : Attribute
{
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class HarmonyFinalizer : Attribute
{
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class HarmonyPriority : Attribute
{
	public int priority;

	public HarmonyPriority(int priority)
	{
		this.priority = priority;
	}
}

/// <summary>Reflection-backed replacement for Harmony's ref-returning FieldRef delegate.</summary>
internal sealed class FieldRef<T, F>
{
	private readonly FieldInfo _field;

	public FieldRef(FieldInfo field)
	{
		_field = field ?? throw new ArgumentNullException(nameof(field));
	}

	public F Get(T instance) => (F)_field.GetValue(instance);

	public void Set(T instance, F value) => _field.SetValue(instance, value);
}

internal static class AccessTools
{
	public const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.GetField | BindingFlags.SetField | BindingFlags.GetProperty | BindingFlags.SetProperty;

	public const BindingFlags allDeclared = all | BindingFlags.DeclaredOnly;

	private static T FindIncludingBaseTypes<T>(Type type, Func<Type, T> find) where T : class
	{
		for (Type t = type; t != null; t = t.BaseType)
		{
			T result = find(t);
			if (result != null)
			{
				return result;
			}
		}
		return null;
	}

	public static FieldInfo Field(Type type, string name)
	{
		if (type == null || string.IsNullOrEmpty(name))
		{
			return null;
		}
		return FindIncludingBaseTypes(type, (Type t) => t.GetField(name, allDeclared));
	}

	public static PropertyInfo Property(Type type, string name)
	{
		if (type == null || string.IsNullOrEmpty(name))
		{
			return null;
		}
		return FindIncludingBaseTypes(type, (Type t) => t.GetProperty(name, allDeclared));
	}

	public static MethodInfo DeclaredMethod(Type type, string name, Type[] parameters = null, Type[] generics = null)
	{
		if (type == null || string.IsNullOrEmpty(name))
		{
			return null;
		}
		MethodInfo result = parameters == null ? type.GetMethod(name, allDeclared) : type.GetMethod(name, allDeclared, null, parameters, null);
		return (result != null && generics != null) ? result.MakeGenericMethod(generics) : result;
	}

	public static MethodInfo Method(Type type, string name, Type[] parameters = null, Type[] generics = null)
	{
		if (type == null || string.IsNullOrEmpty(name))
		{
			return null;
		}
		MethodInfo result = FindIncludingBaseTypes(type, delegate(Type t)
		{
			if (parameters != null)
			{
				return t.GetMethod(name, allDeclared, null, parameters, null);
			}
			try
			{
				return t.GetMethod(name, allDeclared);
			}
			catch (AmbiguousMatchException)
			{
				return t.GetMethod(name, allDeclared, null, Type.EmptyTypes, null) ?? throw new AmbiguousMatchException("Ambiguous match for " + t + ":" + name);
			}
		});
		return (result != null && generics != null) ? result.MakeGenericMethod(generics) : result;
	}

	public static Type Inner(Type type, string name)
	{
		if (type == null || string.IsNullOrEmpty(name))
		{
			return null;
		}
		return FindIncludingBaseTypes(type, (Type t) => t.GetNestedType(name, all));
	}

	public static FieldRef<T, F> FieldRefAccess<T, F>(string fieldName)
	{
		FieldInfo field = Field(typeof(T), fieldName);
		if (field == null)
		{
			throw new MissingFieldException(typeof(T).FullName, fieldName);
		}
		return new FieldRef<T, F>(field);
	}
}

internal sealed class Traverse
{
	private readonly object _root;

	private readonly FieldInfo _field;

	private Traverse(object root, FieldInfo field)
	{
		_root = root;
		_field = field;
	}

	public static Traverse Create(object root) => new Traverse(root, null);

	public Traverse Field(string name)
	{
		object current = GetValue();
		return new Traverse(current, current == null ? null : AccessTools.Field(current.GetType(), name));
	}

	public object GetValue()
	{
		if (_field == null)
		{
			return _root;
		}
		return _field.GetValue(_field.IsStatic ? null : _root);
	}

	public T GetValue<T>() => (T)GetValue();
}
