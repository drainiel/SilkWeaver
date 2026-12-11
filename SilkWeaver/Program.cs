using System.Diagnostics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace SilkWeaver;

internal static class Program
{
	private static int Main(string[] args)
	{
		string repoRoot = FindRepoRoot();
		string managedDir = Path.Combine(repoRoot, "input", "Managed");
		string inputAssemblyPath = Path.Combine(managedDir, "Assembly-CSharp.dll");
		string outputDir = Path.Combine(repoRoot, "output");
		string outputAssemblyPath = Path.Combine(outputDir, "Assembly-CSharp.dll");
		string bossRushProject = Path.Combine(repoRoot, "SilkWeaver", "BossRushNative", "BossRushNative.csproj");
		string bossRushDllPath = Path.Combine(repoRoot, "build", "BossRush.dll");

		Console.WriteLine("=== SilkWeaver: Static Native Weaver for BossRush (arm64 macOS) ===");

		// 1. Compile the native BossRush project against input/Managed/*.dll
		Console.WriteLine("[1/4] Compiling BossRushNative against input/Managed/*.dll...");
		RunDotnetBuild(bossRushProject, repoRoot);
		if (!File.Exists(bossRushDllPath))
		{
			throw new FileNotFoundException("Compiled BossRush.dll not found", bossRushDllPath);
		}

		// 2. Load Assembly-CSharp.dll and BossRush.dll
		Console.WriteLine("[2/4] Loading Assembly-CSharp.dll and build/BossRush.dll...");
		using var resolver = new PreloadedAssemblyResolver();
		resolver.RemoveSearchDirectory(".");
		resolver.RemoveSearchDirectory("bin");
		resolver.AddSearchDirectory(managedDir);
		resolver.AddSearchDirectory(Path.GetDirectoryName(bossRushDllPath)!);

		var readerParams = new ReaderParameters
		{
			AssemblyResolver = resolver,
			ReadWrite = false,
			InMemory = true
		};

		using AssemblyDefinition targetAsm = AssemblyDefinition.ReadAssembly(inputAssemblyPath, readerParams);
		resolver.Register(targetAsm);
		using AssemblyDefinition modAsm = AssemblyDefinition.ReadAssembly(bossRushDllPath, readerParams);
		resolver.Register(modAsm);
		ModuleDefinition targetModule = targetAsm.MainModule;
		ModuleDefinition modModule = modAsm.MainModule;

		// 3. Merge BossRush types and embedded resources into Assembly-CSharp.dll
		Console.WriteLine("[3/4] Merging BossRush types and resources into Assembly-CSharp.dll...");
		var merger = new ModuleMerger(modModule, targetModule);
		merger.Merge();

		// Remove any self-reference to Assembly-CSharp that could have been introduced
		for (int i = targetModule.AssemblyReferences.Count - 1; i >= 0; i--)
		{
			if (targetModule.AssemblyReferences[i].Name == targetAsm.Name.Name)
			{
				targetModule.AssemblyReferences.RemoveAt(i);
			}
		}

		// 4. Verify embedded resource names match exact keys used by Loc and BossBanner
		VerifyEmbeddedResources(targetModule);

		// 5. Statically weave all [HarmonyPatch] / [HarmonyPatchAllDerived] / [StaticCallRedirect] classes
		Console.WriteLine("[4/5] Statically weaving patches into Assembly-CSharp.dll...");
		var weaver = new StaticPatchWeaver(targetModule, merger.MergedTypes);
		int patchedMethods = weaver.WeaveAll();

		// 6. Verify IL stack balance on all woven methods and merged BossRush methods
		Console.WriteLine("[5/5] Verifying IL evaluation stack balance on all woven & merged methods...");
		int verifiedCount = 0;
		foreach (MethodDefinition m in weaver.WovenMethods)
		{
			IlStackVerifier.Verify(m);
			verifiedCount++;
		}
		foreach (TypeDefinition td in merger.MergedTypes)
		{
			foreach (MethodDefinition m in td.Methods)
			{
				if (m.HasBody)
				{
					IlStackVerifier.Verify(m);
					verifiedCount++;
				}
			}
		}
		Console.WriteLine($"  ✓ Verified {verifiedCount} method bodies ({weaver.WovenMethods.Count} woven + {verifiedCount - weaver.WovenMethods.Count} merged) with balanced IL evaluation stacks.");

		Directory.CreateDirectory(outputDir);
		targetAsm.Write(outputAssemblyPath);

		Console.WriteLine($"=== Done! Merged {merger.MergedTypes.Count} types, {modModule.Resources.Count} embedded resources, and wove {patchedMethods} target methods -> {outputAssemblyPath} ===");
		return 0;
	}

	private static void VerifyEmbeddedResources(ModuleDefinition targetModule)
	{
		string[] expectedResources =
		{
			"BossRush.Assets.yourewinner.png",
			"BossRush.Text.de.json",
			"BossRush.Text.en.json",
			"BossRush.Text.es.json",
			"BossRush.Text.fr.json",
			"BossRush.Text.it.json",
			"BossRush.Text.ja.json",
			"BossRush.Text.ko.json",
			"BossRush.Text.pt.json",
			"BossRush.Text.ru.json",
			"BossRush.Text.zh.json",
			"BossRush.Text.zh_tw.json"
		};

		var present = targetModule.Resources
			.OfType<EmbeddedResource>()
			.ToDictionary(r => r.Name, r => r, StringComparer.Ordinal);

		foreach (string expected in expectedResources)
		{
			if (!present.TryGetValue(expected, out EmbeddedResource? res))
			{
				throw new InvalidOperationException($"Missing required ManifestResource '{expected}' in output Assembly-CSharp.dll!");
			}
			byte[] data = res.GetResourceData();
			if (data == null || data.Length == 0)
			{
				throw new InvalidOperationException($"ManifestResource '{expected}' is empty in output Assembly-CSharp.dll!");
			}
		}
		Console.WriteLine($"  ✓ Verified {expectedResources.Length} embedded resources in Assembly-CSharp.dll: {string.Join(", ", expectedResources)}");
	}

	private static string FindRepoRoot()
	{
		string dir = Directory.GetCurrentDirectory();
		while (!string.IsNullOrEmpty(dir))
		{
			if (Directory.Exists(Path.Combine(dir, "input", "Managed")) && Directory.Exists(Path.Combine(dir, "SilkWeaver")))
			{
				return dir;
			}
			dir = Path.GetDirectoryName(dir)!;
		}
		throw new DirectoryNotFoundException("Could not locate silksong-native workspace root.");
	}

	private static void RunDotnetBuild(string csprojPath, string workingDir)
	{
		var psi = new ProcessStartInfo("dotnet", $"build \"{csprojPath}\" -c Release --nologo -v quiet")
		{
			WorkingDirectory = workingDir,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};
		using Process proc = Process.Start(psi)!;
		string stdout = proc.StandardOutput.ReadToEnd();
		string stderr = proc.StandardError.ReadToEnd();
		proc.WaitForExit();
		if (proc.ExitCode != 0)
		{
			Console.Error.WriteLine(stdout);
			Console.Error.WriteLine(stderr);
			throw new InvalidOperationException($"dotnet build failed with exit code {proc.ExitCode}");
		}
	}
}

internal sealed class PreloadedAssemblyResolver : DefaultAssemblyResolver
{
	public void Register(AssemblyDefinition assembly) => RegisterAssembly(assembly);
}

/// <summary>
/// Clones all types, members, method bodies, and embedded resources from BossRush.dll into Assembly-CSharp.dll.
/// </summary>
internal sealed class ModuleMerger
{
	private static readonly HashSet<string> SkippedTopLevelTypes = new(StringComparer.Ordinal)
	{
		"<Module>",
		"Microsoft.CodeAnalysis.EmbeddedAttribute",
		"System.Runtime.CompilerServices.RefSafetyRulesAttribute"
	};

	private readonly ModuleDefinition _src;
	private readonly ModuleDefinition _dst;

	private readonly Dictionary<TypeDefinition, TypeDefinition> _typeMap = new();
	private readonly Dictionary<FieldDefinition, FieldDefinition> _fieldMap = new();
	private readonly Dictionary<MethodDefinition, MethodDefinition> _methodMap = new();

	public List<TypeDefinition> MergedTypes { get; } = new();

	public ModuleMerger(ModuleDefinition src, ModuleDefinition dst)
	{
		_src = src;
		_dst = dst;
	}

	public void Merge()
	{
		// 1. Copy embedded resources
		foreach (Resource res in _src.Resources)
		{
			if (res is EmbeddedResource er)
			{
				// Replace if already present
				for (int i = _dst.Resources.Count - 1; i >= 0; i--)
				{
					if (_dst.Resources[i].Name == er.Name)
					{
						_dst.Resources.RemoveAt(i);
					}
				}
				_dst.Resources.Add(new EmbeddedResource(er.Name, er.Attributes, er.GetResourceData()));
			}
		}

		// 2. Create type shells (top-level and nested)
		foreach (TypeDefinition srcType in _src.Types)
		{
			if (SkippedTopLevelTypes.Contains(srcType.FullName))
			{
				continue;
			}
			TypeDefinition dstType = CreateTypeShell(srcType, isNested: false);
			_dst.Types.Add(dstType);
		}

		// 3. Copy base types, interfaces, fields, method signatures, properties, events
		foreach (var (srcType, dstType) in _typeMap)
		{
			PopulateTypeMembers(srcType, dstType);
		}

		// 4. Copy generic parameter constraints and method overrides now that all declarations exist
		foreach (var (srcType, dstType) in _typeMap)
		{
			CopyGenericConstraints(srcType, dstType, dstType);
			CopyCustomAttributes(srcType, dstType);

			foreach (FieldDefinition srcField in srcType.Fields)
			{
				CopyCustomAttributes(srcField, _fieldMap[srcField]);
			}

			foreach (MethodDefinition srcMethod in srcType.Methods)
			{
				MethodDefinition dstMethod = _methodMap[srcMethod];
				CopyGenericConstraints(srcMethod, dstMethod, dstMethod);
				CopyCustomAttributes(srcMethod, dstMethod);
				CopyCustomAttributes(srcMethod.MethodReturnType, dstMethod.MethodReturnType);
				for (int i = 0; i < srcMethod.Parameters.Count; i++)
				{
					CopyCustomAttributes(srcMethod.Parameters[i], dstMethod.Parameters[i]);
				}
				foreach (MethodReference ov in srcMethod.Overrides)
				{
					dstMethod.Overrides.Add(ImportMethod(ov, dstMethod));
				}
			}

			foreach (PropertyDefinition srcProp in srcType.Properties)
			{
				PropertyDefinition dstProp = dstType.Properties.First(p => p.Name == srcProp.Name && p.Parameters.Count == srcProp.Parameters.Count);
				CopyCustomAttributes(srcProp, dstProp);
			}

			foreach (EventDefinition srcEvt in srcType.Events)
			{
				EventDefinition dstEvt = dstType.Events.First(e => e.Name == srcEvt.Name);
				CopyCustomAttributes(srcEvt, dstEvt);
			}
		}

		// 5. Copy method bodies
		foreach (var (srcMethod, dstMethod) in _methodMap)
		{
			if (srcMethod.HasBody)
			{
				CloneMethodBody(srcMethod, dstMethod);
			}
		}
	}

	private TypeDefinition CreateTypeShell(TypeDefinition srcType, bool isNested)
	{
		string name = (!isNested && srcType.Name == "<PrivateImplementationDetails>")
			? "<PrivateImplementationDetails>_BossRush"
			: srcType.Name;

		TypeAttributes typeAttrs = srcType.Attributes;
		if (name != "<PrivateImplementationDetails>_BossRush")
		{
			typeAttrs = (typeAttrs & ~TypeAttributes.VisibilityMask) | (isNested ? TypeAttributes.NestedPublic : TypeAttributes.Public);
		}

		var dstType = new TypeDefinition(srcType.Namespace, name, typeAttrs)
		{
			ClassSize = srcType.ClassSize,
			PackingSize = srcType.PackingSize
		};

		foreach (GenericParameter gp in srcType.GenericParameters)
		{
			dstType.GenericParameters.Add(new GenericParameter(gp.Name, dstType)
			{
				Attributes = gp.Attributes
			});
		}

		_typeMap[srcType] = dstType;
		MergedTypes.Add(dstType);

		foreach (TypeDefinition srcNested in srcType.NestedTypes)
		{
			TypeDefinition dstNested = CreateTypeShell(srcNested, isNested: true);
			dstType.NestedTypes.Add(dstNested);
		}

		return dstType;
	}

	private void PopulateTypeMembers(TypeDefinition srcType, TypeDefinition dstType)
	{
		if (srcType.BaseType != null)
		{
			dstType.BaseType = ImportType(srcType.BaseType, dstType);
		}

		foreach (InterfaceImplementation iface in srcType.Interfaces)
		{
			dstType.Interfaces.Add(new InterfaceImplementation(ImportType(iface.InterfaceType, dstType)));
		}

		foreach (FieldDefinition srcField in srcType.Fields)
		{
			var dstField = new FieldDefinition(srcField.Name, srcField.Attributes, ImportType(srcField.FieldType, dstType));
			if (srcField.HasConstant)
			{
				dstField.Constant = srcField.Constant;
			}
			if (srcField.InitialValue != null && srcField.InitialValue.Length > 0)
			{
				dstField.InitialValue = (byte[])srcField.InitialValue.Clone();
			}
			if (srcField.HasLayoutInfo)
			{
				dstField.Offset = srcField.Offset;
			}
			if (srcField.HasMarshalInfo)
			{
				dstField.MarshalInfo = srcField.MarshalInfo;
			}
			dstType.Fields.Add(dstField);
			_fieldMap[srcField] = dstField;
		}

		foreach (MethodDefinition srcMethod in srcType.Methods)
		{
			MethodAttributes methodAttrs = srcMethod.Attributes;
			if (srcMethod.IsStatic && !srcMethod.IsRuntimeSpecialName && srcMethod.Name != ".cctor")
			{
				methodAttrs = (methodAttrs & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public;
			}

			var dstMethod = new MethodDefinition(srcMethod.Name, methodAttrs, _dst.TypeSystem.Void)
			{
				ImplAttributes = srcMethod.ImplAttributes,
				SemanticsAttributes = srcMethod.SemanticsAttributes,
				HasThis = srcMethod.HasThis,
				ExplicitThis = srcMethod.ExplicitThis,
				CallingConvention = srcMethod.CallingConvention
			};
			dstType.Methods.Add(dstMethod);
			_methodMap[srcMethod] = dstMethod;

			foreach (GenericParameter gp in srcMethod.GenericParameters)
			{
				dstMethod.GenericParameters.Add(new GenericParameter(gp.Name, dstMethod)
				{
					Attributes = gp.Attributes
				});
			}

			dstMethod.ReturnType = ImportType(srcMethod.ReturnType, dstMethod);
			dstMethod.MethodReturnType.Attributes = srcMethod.MethodReturnType.Attributes;
			if (srcMethod.MethodReturnType.HasConstant)
			{
				dstMethod.MethodReturnType.Constant = srcMethod.MethodReturnType.Constant;
			}
			if (srcMethod.MethodReturnType.HasMarshalInfo)
			{
				dstMethod.MethodReturnType.MarshalInfo = srcMethod.MethodReturnType.MarshalInfo;
			}

			foreach (ParameterDefinition srcParam in srcMethod.Parameters)
			{
				var dstParam = new ParameterDefinition(srcParam.Name, srcParam.Attributes, ImportType(srcParam.ParameterType, dstMethod));
				if (srcParam.HasConstant)
				{
					dstParam.Constant = srcParam.Constant;
				}
				if (srcParam.HasMarshalInfo)
				{
					dstParam.MarshalInfo = srcParam.MarshalInfo;
				}
				dstMethod.Parameters.Add(dstParam);
			}
		}

		foreach (PropertyDefinition srcProp in srcType.Properties)
		{
			var dstProp = new PropertyDefinition(srcProp.Name, srcProp.Attributes, ImportType(srcProp.PropertyType, dstType));
			if (srcProp.HasConstant)
			{
				dstProp.Constant = srcProp.Constant;
			}
			foreach (ParameterDefinition p in srcProp.Parameters)
			{
				dstProp.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, ImportType(p.ParameterType, dstType)));
			}
			if (srcProp.GetMethod != null)
			{
				dstProp.GetMethod = _methodMap[srcProp.GetMethod];
			}
			if (srcProp.SetMethod != null)
			{
				dstProp.SetMethod = _methodMap[srcProp.SetMethod];
			}
			dstType.Properties.Add(dstProp);
		}

		foreach (EventDefinition srcEvt in srcType.Events)
		{
			var dstEvt = new EventDefinition(srcEvt.Name, srcEvt.Attributes, ImportType(srcEvt.EventType, dstType));
			if (srcEvt.AddMethod != null)
			{
				dstEvt.AddMethod = _methodMap[srcEvt.AddMethod];
			}
			if (srcEvt.RemoveMethod != null)
			{
				dstEvt.RemoveMethod = _methodMap[srcEvt.RemoveMethod];
			}
			if (srcEvt.InvokeMethod != null)
			{
				dstEvt.InvokeMethod = _methodMap[srcEvt.InvokeMethod];
			}
			dstType.Events.Add(dstEvt);
		}
	}

	private void CopyGenericConstraints(IGenericParameterProvider srcOwner, IGenericParameterProvider dstOwner, IGenericParameterProvider context)
	{
		for (int i = 0; i < srcOwner.GenericParameters.Count; i++)
		{
			GenericParameter srcGp = srcOwner.GenericParameters[i];
			GenericParameter dstGp = dstOwner.GenericParameters[i];
			foreach (GenericParameterConstraint c in srcGp.Constraints)
			{
				dstGp.Constraints.Add(new GenericParameterConstraint(ImportType(c.ConstraintType, context)));
			}
		}
	}

	private void CopyCustomAttributes(ICustomAttributeProvider srcProvider, ICustomAttributeProvider dstProvider)
	{
		if (!srcProvider.HasCustomAttributes)
		{
			return;
		}
		foreach (CustomAttribute ca in srcProvider.CustomAttributes)
		{
			string attrName = ca.AttributeType.FullName;
			if (SkippedTopLevelTypes.Contains(attrName))
			{
				continue;
			}
			var dstCa = new CustomAttribute(ImportMethod(ca.Constructor, null));
			foreach (CustomAttributeArgument arg in ca.ConstructorArguments)
			{
				dstCa.ConstructorArguments.Add(ImportAttributeArg(arg));
			}
			foreach (CustomAttributeNamedArgument fieldArg in ca.Fields)
			{
				dstCa.Fields.Add(new CustomAttributeNamedArgument(fieldArg.Name, ImportAttributeArg(fieldArg.Argument)));
			}
			foreach (CustomAttributeNamedArgument propArg in ca.Properties)
			{
				dstCa.Properties.Add(new CustomAttributeNamedArgument(propArg.Name, ImportAttributeArg(propArg.Argument)));
			}
			dstProvider.CustomAttributes.Add(dstCa);
		}
	}

	private CustomAttributeArgument ImportAttributeArg(CustomAttributeArgument arg)
	{
		TypeReference importedType = ImportType(arg.Type, null);
		object val = arg.Value;
		if (val is TypeReference tr)
		{
			val = ImportType(tr, null);
		}
		else if (val is CustomAttributeArgument inner)
		{
			val = ImportAttributeArg(inner);
		}
		else if (val is CustomAttributeArgument[] arr)
		{
			var mapped = new CustomAttributeArgument[arr.Length];
			for (int i = 0; i < arr.Length; i++)
			{
				mapped[i] = ImportAttributeArg(arr[i]);
			}
			val = mapped;
		}
		return new CustomAttributeArgument(importedType, val);
	}

	private TypeReference ImportType(TypeReference tr, IGenericParameterProvider? context)
	{
		switch (tr)
		{
		case ByReferenceType brt:
			return new ByReferenceType(ImportType(brt.ElementType, context));
		case PointerType pt:
			return new PointerType(ImportType(pt.ElementType, context));
		case PinnedType pin:
			return new PinnedType(ImportType(pin.ElementType, context));
		case SentinelType st:
			return new SentinelType(ImportType(st.ElementType, context));
		case RequiredModifierType req:
			return new RequiredModifierType(ImportType(req.ModifierType, context), ImportType(req.ElementType, context));
		case OptionalModifierType opt:
			return new OptionalModifierType(ImportType(opt.ModifierType, context), ImportType(opt.ElementType, context));
		case ArrayType at:
		{
			var dstArr = new ArrayType(ImportType(at.ElementType, context));
			if (!at.IsVector)
			{
				dstArr.Dimensions.Clear();
				foreach (ArrayDimension dim in at.Dimensions)
				{
					dstArr.Dimensions.Add(dim);
				}
			}
			return dstArr;
		}
		case GenericInstanceType git:
		{
			var dstGit = new GenericInstanceType(ImportType(git.ElementType, context));
			foreach (TypeReference ga in git.GenericArguments)
			{
				dstGit.GenericArguments.Add(ImportType(ga, context));
			}
			return dstGit;
		}
		case GenericParameter gp:
		{
			if (gp.Type == GenericParameterType.Method)
			{
				if (context is MethodReference ctxMethod && gp.Position < ctxMethod.GenericParameters.Count)
				{
					return ctxMethod.GenericParameters[gp.Position];
				}
				if (gp.Owner is MethodDefinition ownerMd && _methodMap.TryGetValue(ownerMd, out MethodDefinition? mappedMd))
				{
					return mappedMd.GenericParameters[gp.Position];
				}
			}
			else
			{
				if (gp.Owner is TypeDefinition ownerTd && _typeMap.TryGetValue(ownerTd, out TypeDefinition? mappedTd))
				{
					return mappedTd.GenericParameters[gp.Position];
				}
				TypeDefinition? ctxType = context as TypeDefinition ?? (context as MethodDefinition)?.DeclaringType;
				if (ctxType != null && gp.Position < ctxType.GenericParameters.Count)
				{
					return ctxType.GenericParameters[gp.Position];
				}
			}
			return _dst.ImportReference(gp, context);
		}
		}

		if (tr is TypeDefinition td && _typeMap.TryGetValue(td, out TypeDefinition? directMapped))
		{
			return directMapped;
		}

		TypeDefinition? resolved = tr.Resolve();
		if (resolved != null)
		{
			if (_typeMap.TryGetValue(resolved, out TypeDefinition? mapped))
			{
				return mapped;
			}
			if (resolved.Module == _dst)
			{
				return resolved;
			}
		}

		return _dst.ImportReference(tr, context);
	}

	private FieldReference ImportField(FieldReference fr, IGenericParameterProvider? context)
	{
		if (fr.DeclaringType is GenericInstanceType git)
		{
			FieldDefinition resolvedField = fr.Resolve();
			TypeReference importedDeclaring = ImportType(git, context);
			TypeReference rawFieldType = ImportType(resolvedField.FieldType, importedDeclaring.GetElementType());
			return new FieldReference(fr.Name, rawFieldType, importedDeclaring);
		}

		if (fr is FieldDefinition fd && _fieldMap.TryGetValue(fd, out FieldDefinition? directMapped))
		{
			return directMapped;
		}

		FieldDefinition? resolved = fr.Resolve();
		if (resolved != null)
		{
			if (_fieldMap.TryGetValue(resolved, out FieldDefinition? mapped))
			{
				return mapped;
			}
			if (resolved.Module == _dst)
			{
				return resolved;
			}
		}

		return _dst.ImportReference(fr, context);
	}

	private MethodReference ImportMethod(MethodReference mr, IGenericParameterProvider? context)
	{
		if (mr is GenericInstanceMethod gim)
		{
			MethodReference importedElem = ImportMethod(gim.ElementMethod, context);
			var dstGim = new GenericInstanceMethod(importedElem);
			foreach (TypeReference ga in gim.GenericArguments)
			{
				dstGim.GenericArguments.Add(ImportType(ga, context));
			}
			return dstGim;
		}

		if (mr.DeclaringType is GenericInstanceType git)
		{
			MethodDefinition resolvedMethod = mr.Resolve();
			TypeReference importedDeclaring = ImportType(git, context);
			TypeReference elementDeclaring = importedDeclaring.GetElementType();

			var bound = new MethodReference(mr.Name, _dst.TypeSystem.Void, importedDeclaring)
			{
				HasThis = mr.HasThis,
				ExplicitThis = mr.ExplicitThis,
				CallingConvention = mr.CallingConvention
			};
			foreach (GenericParameter gp in resolvedMethod.GenericParameters)
			{
				bound.GenericParameters.Add(new GenericParameter(gp.Name, bound));
			}
			bound.ReturnType = ImportMemberType(resolvedMethod.ReturnType, elementDeclaring, bound);
			foreach (ParameterDefinition p in resolvedMethod.Parameters)
			{
				bound.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, ImportMemberType(p.ParameterType, elementDeclaring, bound)));
			}
			return bound;
		}

		if (mr is MethodDefinition md && _methodMap.TryGetValue(md, out MethodDefinition? directMapped))
		{
			return directMapped;
		}

		MethodDefinition? resolved = mr.Resolve();
		if (resolved != null)
		{
			if (_methodMap.TryGetValue(resolved, out MethodDefinition? mapped))
			{
				return mapped;
			}
			if (resolved.Module == _dst)
			{
				return resolved;
			}
		}

		return _dst.ImportReference(mr, context);
	}

	private TypeReference ImportMemberType(TypeReference tr, TypeReference declaringElementType, MethodReference methodContext)
	{
		switch (tr)
		{
		case GenericParameter gp:
			return gp.Type == GenericParameterType.Method
				? methodContext.GenericParameters[gp.Position]
				: declaringElementType.GenericParameters[gp.Position];
		case ByReferenceType brt:
			return new ByReferenceType(ImportMemberType(brt.ElementType, declaringElementType, methodContext));
		case ArrayType at:
		{
			var dstArr = new ArrayType(ImportMemberType(at.ElementType, declaringElementType, methodContext));
			if (!at.IsVector)
			{
				dstArr.Dimensions.Clear();
				foreach (ArrayDimension dim in at.Dimensions)
				{
					dstArr.Dimensions.Add(dim);
				}
			}
			return dstArr;
		}
		case GenericInstanceType git:
		{
			var dstGit = new GenericInstanceType(ImportType(git.ElementType, null));
			foreach (TypeReference ga in git.GenericArguments)
			{
				dstGit.GenericArguments.Add(ImportMemberType(ga, declaringElementType, methodContext));
			}
			return dstGit;
		}
		default:
			return ImportType(tr, null);
		}
	}

	private void CloneMethodBody(MethodDefinition srcMethod, MethodDefinition dstMethod)
	{
		srcMethod.Body.SimplifyMacros();
		MethodBody srcBody = srcMethod.Body;
		MethodBody dstBody = dstMethod.Body;

		dstBody.InitLocals = srcBody.InitLocals;
		dstBody.MaxStackSize = srcBody.MaxStackSize;

		foreach (VariableDefinition v in srcBody.Variables)
		{
			dstBody.Variables.Add(new VariableDefinition(ImportType(v.VariableType, dstMethod)));
		}

		var instrMap = new Dictionary<Instruction, Instruction>(srcBody.Instructions.Count);
		foreach (Instruction srcInstr in srcBody.Instructions)
		{
			Instruction dstInstr = CloneInstruction(srcInstr, dstMethod, dstBody);
			instrMap[srcInstr] = dstInstr;
			dstBody.Instructions.Add(dstInstr);
		}

		// Fix branch targets
		foreach (Instruction dstInstr in dstBody.Instructions)
		{
			if (dstInstr.Operand is Instruction targetInstr && instrMap.TryGetValue(targetInstr, out Instruction? mappedTarget))
			{
				dstInstr.Operand = mappedTarget;
			}
			else if (dstInstr.Operand is Instruction[] targets)
			{
				var mappedTargets = new Instruction[targets.Length];
				for (int i = 0; i < targets.Length; i++)
				{
					mappedTargets[i] = instrMap[targets[i]];
				}
				dstInstr.Operand = mappedTargets;
			}
		}

		foreach (ExceptionHandler eh in srcBody.ExceptionHandlers)
		{
			var dstEh = new ExceptionHandler(eh.HandlerType)
			{
				TryStart = eh.TryStart != null ? instrMap[eh.TryStart] : null,
				TryEnd = eh.TryEnd != null ? instrMap[eh.TryEnd] : null,
				HandlerStart = eh.HandlerStart != null ? instrMap[eh.HandlerStart] : null,
				HandlerEnd = eh.HandlerEnd != null ? instrMap[eh.HandlerEnd] : null,
				FilterStart = eh.FilterStart != null ? instrMap[eh.FilterStart] : null,
				CatchType = eh.CatchType != null ? ImportType(eh.CatchType, dstMethod) : null
			};
			dstBody.ExceptionHandlers.Add(dstEh);
		}

		dstBody.OptimizeMacros();
	}

	private Instruction CloneInstruction(Instruction src, MethodDefinition dstMethod, MethodBody dstBody)
	{
		OpCode op = src.OpCode;
		return src.Operand switch
		{
			null => Instruction.Create(op),
			TypeReference tr => Instruction.Create(op, ImportType(tr, dstMethod)),
			MethodReference mr => Instruction.Create(op, ImportMethod(mr, dstMethod)),
			FieldReference fr => Instruction.Create(op, ImportField(fr, dstMethod)),
			ParameterDefinition pd => Instruction.Create(op, pd.Index == -1 ? dstBody.ThisParameter : dstMethod.Parameters[pd.Index]),
			VariableDefinition vd => Instruction.Create(op, dstBody.Variables[vd.Index]),
			Instruction target => Instruction.Create(op, target),
			Instruction[] targets => Instruction.Create(op, targets),
			string s => Instruction.Create(op, s),
			sbyte sb => Instruction.Create(op, sb),
			byte b => Instruction.Create(op, b),
			int i => Instruction.Create(op, i),
			long l => Instruction.Create(op, l),
			float f => Instruction.Create(op, f),
			double d => Instruction.Create(op, d),
			_ => throw new NotSupportedException($"Unsupported operand type: {src.Operand.GetType()}")
		};
	}
}

/// <summary>
/// Discovers all declarative patch classes in the merged BossRush types and weaves them into Assembly-CSharp.dll.
/// </summary>
internal sealed class StaticPatchWeaver
{
	private sealed class PatchSpec
	{
		public required TypeDefinition PatchClass { get; init; }
		public required MethodDefinition? GateGetter { get; init; }
		public MethodDefinition? Prefix { get; init; }
		public MethodDefinition? Postfix { get; init; }
		public MethodDefinition? Finalizer { get; init; }
		public CustomAttribute? CallRedirect { get; init; }
		public int Priority { get; init; } = 400;
	}

	private readonly ModuleDefinition _module;
	private readonly List<TypeDefinition> _mergedTypes;
	private readonly MethodDefinition _menuGate;
	private readonly MethodDefinition _runGate;
	private readonly TypeReference _exceptionType;
	private readonly MethodReference _debugLogError;

	public List<MethodDefinition> WovenMethods { get; } = new();

	public StaticPatchWeaver(ModuleDefinition module, List<TypeDefinition> mergedTypes)
	{
		_module = module;
		_mergedTypes = mergedTypes;
		TypeDefinition isolation = _module.GetType("BossRush.Isolation")
			?? throw new InvalidOperationException("BossRush.Isolation not found in target module.");
		_menuGate = isolation.Properties.First(p => p.Name == "MenuOn").GetMethod;
		_runGate = isolation.Properties.First(p => p.Name == "RunOn").GetMethod;

		TypeDefinition bootstrap = _module.GetType("BossRush.Bootstrap")
			?? throw new InvalidOperationException("BossRush.Bootstrap not found in target module.");
		MethodDefinition initMethod = bootstrap.Methods.First(m => m.Name == "Init");
		_exceptionType = initMethod.Body.ExceptionHandlers.First().CatchType;
		_debugLogError = (MethodReference)initMethod.Body.Instructions
			.First(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference mr && mr.Name == "LogError").Operand;
	}

	public int WeaveAll()
	{
		var byTarget = new Dictionary<MethodDefinition, List<PatchSpec>>();

		foreach (TypeDefinition patchClass in _mergedTypes)
		{
			if (!patchClass.HasCustomAttributes)
			{
				continue;
			}
			var patchAttrs = patchClass.CustomAttributes.Where(a => a.AttributeType.FullName == "BossRush.Compat.HarmonyPatch").ToList();
			var derivedAttrs = patchClass.CustomAttributes.Where(a => a.AttributeType.FullName == "BossRush.Compat.HarmonyPatchAllDerived").ToList();
			CustomAttribute? callRedirect = patchClass.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "BossRush.Compat.StaticCallRedirect");

			if (patchAttrs.Count == 0 && derivedAttrs.Count == 0 && callRedirect == null)
			{
				continue;
			}

			MethodDefinition? gate = ResolveGate(patchClass);
			MethodDefinition? prefix = FindPatchMethod(patchClass, "Prefix", "BossRush.Compat.HarmonyPrefix");
			MethodDefinition? postfix = FindPatchMethod(patchClass, "Postfix", "BossRush.Compat.HarmonyPostfix");
			MethodDefinition? finalizer = FindPatchMethod(patchClass, "Finalizer", "BossRush.Compat.HarmonyFinalizer");
			int priority = GetPriority(patchClass, prefix);

			var spec = new PatchSpec
			{
				PatchClass = patchClass,
				GateGetter = gate,
				Prefix = prefix,
				Postfix = postfix,
				Finalizer = finalizer,
				CallRedirect = callRedirect,
				Priority = priority
			};

			var targets = new HashSet<MethodDefinition>();
			foreach (CustomAttribute attr in patchAttrs)
			{
				targets.Add(ResolveHarmonyPatchTarget(patchClass, attr));
			}
			foreach (CustomAttribute attr in derivedAttrs)
			{
				foreach (MethodDefinition m in ResolveDerivedTargets(attr))
				{
					targets.Add(m);
				}
			}

			foreach (MethodDefinition target in targets)
			{
				if (!byTarget.TryGetValue(target, out List<PatchSpec>? list))
				{
					list = (byTarget[target] = new List<PatchSpec>());
				}
				list.Add(spec);
			}
		}

		int count = 0;
		foreach (var (target, specs) in byTarget.OrderBy(kv => kv.Key.FullName, StringComparer.Ordinal))
		{
			if (target.Module != _module)
			{
				throw new InvalidOperationException($"Target method {target.FullName} belongs to wrong module!");
			}
			WeaveMethod(target, specs);
			WovenMethods.Add(target);
			string patchNames = string.Join(", ", specs.Select(s => s.PatchClass.Name));
			Console.WriteLine($"  + Wove {target.DeclaringType.FullName}::{target.Name} [{patchNames}]");
			count++;
		}
		return count;
	}

	private MethodDefinition? ResolveGate(TypeDefinition patchClass)
	{
		if (patchClass.CustomAttributes.Any(a => a.AttributeType.FullName == "BossRush.Compat.Ungated"))
		{
			return null;
		}
		CustomAttribute? gateAttr = patchClass.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "BossRush.Compat.PatchGate");
		if (gateAttr != null)
		{
			TypeDefinition gateType = ((TypeReference)gateAttr.ConstructorArguments[0].Value).Resolve();
			string member = (string)gateAttr.ConstructorArguments[1].Value;
			return gateType.Properties.First(p => p.Name == member).GetMethod;
		}
		string ns = GetTopDeclaringType(patchClass).Namespace;
		return (ns == "BossRush.Menu" || ns == "BossRush.Patches") ? _menuGate : _runGate;
	}

	private static TypeDefinition GetTopDeclaringType(TypeDefinition td)
	{
		while (td.DeclaringType != null)
		{
			td = td.DeclaringType;
		}
		return td;
	}

	private static MethodDefinition? FindPatchMethod(TypeDefinition patchClass, string defaultName, string attrFullName)
	{
		return patchClass.Methods.FirstOrDefault(m =>
			m.Name == defaultName ||
			(m.HasCustomAttributes && m.CustomAttributes.Any(a => a.AttributeType.FullName == attrFullName)));
	}

	private static int GetPriority(TypeDefinition patchClass, MethodDefinition? prefix)
	{
		CustomAttribute? attr = prefix?.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "BossRush.Compat.HarmonyPriority")
			?? patchClass.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "BossRush.Compat.HarmonyPriority");
		return attr != null ? (int)attr.ConstructorArguments[0].Value : 400;
	}

	private MethodDefinition ResolveHarmonyPatchTarget(TypeDefinition patchClass, CustomAttribute attr)
	{
		if (attr.ConstructorArguments.Count < 2)
		{
			throw new InvalidOperationException($"[HarmonyPatch] on {patchClass.FullName} is missing target arguments.");
		}
		TypeDefinition declaringType = ((TypeReference)attr.ConstructorArguments[0].Value).Resolve()
			?? throw new InvalidOperationException($"Could not resolve target type on {patchClass.FullName}.");
		string rawName = (string)attr.ConstructorArguments[1].Value;

		int methodType = 0; // Normal
		TypeReference[]? argTypes = null;
		if (attr.ConstructorArguments.Count == 3)
		{
			CustomAttributeArgument arg2 = attr.ConstructorArguments[2];
			if (arg2.Type.FullName == "BossRush.Compat.MethodType")
			{
				methodType = (int)arg2.Value;
			}
			else if (arg2.Value is CustomAttributeArgument[] arr)
			{
				argTypes = arr.Select(a => (TypeReference)a.Value).ToArray();
			}
		}

		string lookupName = methodType switch
		{
			1 => "get_" + rawName,
			2 => "set_" + rawName,
			_ => rawName
		};

		List<MethodDefinition> candidates = declaringType.Methods.Where(m => m.Name == lookupName).ToList();
		if (argTypes != null)
		{
			candidates = candidates.Where(m =>
				m.Parameters.Count == argTypes.Length &&
				m.Parameters.Select((p, idx) => TypesMatch(p.ParameterType, argTypes[idx])).All(x => x)).ToList();
		}

		if (candidates.Count != 1)
		{
			throw new InvalidOperationException(
				$"Expected 1 target method for {declaringType.FullName}.{lookupName} on {patchClass.FullName}, found {candidates.Count}.");
		}
		return candidates[0];
	}

	private static bool TypesMatch(TypeReference paramType, TypeReference expectedType)
	{
		TypeReference p = paramType.IsByReference ? ((ByReferenceType)paramType).ElementType : paramType;
		TypeReference e = expectedType.IsByReference ? ((ByReferenceType)expectedType).ElementType : expectedType;
		return p.FullName == e.FullName;
	}

	private IEnumerable<MethodDefinition> ResolveDerivedTargets(CustomAttribute attr)
	{
		TypeDefinition baseType = ((TypeReference)attr.ConstructorArguments[0].Value).Resolve()
			?? throw new InvalidOperationException("Could not resolve baseType for [HarmonyPatchAllDerived].");
		var names = new HashSet<string>(
			((CustomAttributeArgument[])attr.ConstructorArguments[1].Value).Select(a => (string)a.Value),
			StringComparer.Ordinal);

		foreach (TypeDefinition td in GetAllTypes(_module.Types))
		{
			if (td.Namespace.StartsWith("BossRush", StringComparison.Ordinal))
			{
				continue;
			}
			if (!IsAssignableTo(td, baseType))
			{
				continue;
			}
			foreach (MethodDefinition m in td.Methods)
			{
				if (names.Contains(m.Name) && m.HasBody && !m.IsAbstract)
				{
					yield return m;
				}
			}
		}
	}

	private static IEnumerable<TypeDefinition> GetAllTypes(IEnumerable<TypeDefinition> roots)
	{
		foreach (TypeDefinition td in roots)
		{
			yield return td;
			foreach (TypeDefinition nested in GetAllTypes(td.NestedTypes))
			{
				yield return nested;
			}
		}
	}

	private static bool IsAssignableTo(TypeDefinition td, TypeDefinition targetBase)
	{
		if (td == targetBase)
		{
			return true;
		}
		for (TypeDefinition? cur = td; cur != null; cur = cur.BaseType?.Resolve())
		{
			if (cur == targetBase)
			{
				return true;
			}
			foreach (InterfaceImplementation iface in cur.Interfaces)
			{
				if (iface.InterfaceType.Resolve() == targetBase)
				{
					return true;
				}
			}
		}
		return false;
	}

	private void WeaveMethod(MethodDefinition target, List<PatchSpec> specs)
	{
		target.Body.SimplifyMacros();

		// 1. Apply any StaticCallRedirect transpilers first
		foreach (PatchSpec spec in specs)
		{
			if (spec.CallRedirect != null)
			{
				ApplyStaticCallRedirect(target, spec.CallRedirect);
			}
		}

		List<PatchSpec> prefixSpecs = specs.Where(s => s.Prefix != null).OrderByDescending(s => s.Priority).ToList();
		List<PatchSpec> postfixSpecs = specs.Where(s => s.Postfix != null).OrderByDescending(s => s.Priority).ToList();
		List<PatchSpec> finalizerSpecs = specs.Where(s => s.Finalizer != null).OrderByDescending(s => s.Priority).ToList();

		if (prefixSpecs.Count == 0 && postfixSpecs.Count == 0 && finalizerSpecs.Count == 0)
		{
			target.Body.OptimizeMacros();
			return;
		}

		bool isVoid = target.ReturnType.MetadataType == MetadataType.Void;
		bool isolateExceptions = target.DeclaringType.FullName is "GameManager" or "UIManager";

		// Allocate __state variables per PatchSpec that uses __state
		var stateVars = new Dictionary<PatchSpec, VariableDefinition>();
		foreach (PatchSpec spec in specs)
		{
			ParameterDefinition? stateParam = spec.Prefix?.Parameters.FirstOrDefault(p => p.Name == "__state")
				?? spec.Postfix?.Parameters.FirstOrDefault(p => p.Name == "__state");
			if (stateParam != null)
			{
				TypeReference stateType = stateParam.ParameterType.IsByReference
					? ((ByReferenceType)stateParam.ParameterType).ElementType
					: stateParam.ParameterType;
				var v = new VariableDefinition(stateType);
				target.Body.Variables.Add(v);
				stateVars[spec] = v;
			}
		}

		// Allocate __result variable if needed (non-void method with Postfix, or any Prefix/Postfix taking __result, or bool Prefix on non-void method)
		bool needsResultVar = !isVoid && (
			postfixSpecs.Count > 0 ||
			prefixSpecs.Any(s => s.Prefix!.ReturnType.MetadataType == MetadataType.Boolean || s.Prefix.Parameters.Any(p => p.Name == "__result")) ||
			postfixSpecs.Any(s => s.Postfix!.Parameters.Any(p => p.Name == "__result")));

		VariableDefinition? resultVar = null;
		if (needsResultVar)
		{
			resultVar = new VariableDefinition(target.ReturnType);
			target.Body.Variables.Add(resultVar);
		}

		if (stateVars.Count > 0 || resultVar != null)
		{
			target.Body.InitLocals = true;
		}

		Instruction origFirst = target.Body.Instructions[0];
		List<Instruction> origRets = target.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
		ILProcessor il = target.Body.GetILProcessor();

		// 2. Emit Prefixes before origFirst
		foreach (var kv in stateVars)
		{
			EmitInitDefault(il, origFirst, kv.Value);
		}

		int prefixEhInsertIdx = 0;
		foreach (PatchSpec spec in prefixSpecs)
		{
			MethodDefinition prefix = spec.Prefix!;
			stateVars.TryGetValue(spec, out VariableDefinition? stateVar);

			if (isolateExceptions)
			{
				if (prefix.ReturnType.MetadataType == MetadataType.Boolean)
				{
					var runOrigVar = new VariableDefinition(_module.TypeSystem.Boolean);
					target.Body.Variables.Add(runOrigVar);
					target.Body.InitLocals = true;

					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_I4, 1));
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Stloc, runOrigVar));
					if (resultVar != null && prefix.Parameters.Any(p => p.Name == "__result"))
					{
						EmitInitDefault(il, origFirst, resultVar);
					}

					Instruction tryStart = Instruction.Create(OpCodes.Nop);
					Instruction leaveTry = Instruction.Create(OpCodes.Nop);
					Instruction catchStart = Instruction.Create(OpCodes.Call, _debugLogError);
					Instruction afterCatch = Instruction.Create(OpCodes.Nop);
					Instruction continueExec = Instruction.Create(OpCodes.Nop);

					il.InsertBefore(origFirst, tryStart);
					if (spec.GateGetter != null)
					{
						il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, spec.GateGetter));
						il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, leaveTry));
					}
					EmitPatchArguments(il, origFirst, target, prefix, resultVar, stateVar);
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, prefix));
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Stloc, runOrigVar));
					il.InsertBefore(origFirst, leaveTry);
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Leave, afterCatch));

					il.InsertBefore(origFirst, catchStart);
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_I4, 1));
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Stloc, runOrigVar));
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Leave, afterCatch));

					il.InsertBefore(origFirst, afterCatch);
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldloc, runOrigVar));
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, continueExec));
					if (!isVoid)
					{
						if (!prefix.Parameters.Any(p => p.Name == "__result"))
						{
							EmitInitDefault(il, origFirst, resultVar!);
						}
						il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldloc, resultVar!));
					}
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
					il.InsertBefore(origFirst, continueExec);

					target.Body.ExceptionHandlers.Insert(prefixEhInsertIdx++, new ExceptionHandler(ExceptionHandlerType.Catch)
					{
						TryStart = tryStart,
						TryEnd = catchStart,
						HandlerStart = catchStart,
						HandlerEnd = afterCatch,
						CatchType = _exceptionType
					});
				}
				else
				{
					if (resultVar != null && prefix.Parameters.Any(p => p.Name == "__result"))
					{
						EmitInitDefault(il, origFirst, resultVar);
					}

					Instruction tryStart = Instruction.Create(OpCodes.Nop);
					Instruction leaveTry = Instruction.Create(OpCodes.Nop);
					Instruction catchStart = Instruction.Create(OpCodes.Call, _debugLogError);
					Instruction afterCatch = Instruction.Create(OpCodes.Nop);

					il.InsertBefore(origFirst, tryStart);
					if (spec.GateGetter != null)
					{
						il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, spec.GateGetter));
						il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, leaveTry));
					}
					EmitPatchArguments(il, origFirst, target, prefix, resultVar, stateVar);
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, prefix));
					il.InsertBefore(origFirst, leaveTry);
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Leave, afterCatch));

					il.InsertBefore(origFirst, catchStart);
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Leave, afterCatch));
					il.InsertBefore(origFirst, afterCatch);

					target.Body.ExceptionHandlers.Insert(prefixEhInsertIdx++, new ExceptionHandler(ExceptionHandlerType.Catch)
					{
						TryStart = tryStart,
						TryEnd = catchStart,
						HandlerStart = catchStart,
						HandlerEnd = afterCatch,
						CatchType = _exceptionType
					});
				}
				continue;
			}

			Instruction skipPrefix = Instruction.Create(OpCodes.Nop);

			if (spec.GateGetter != null)
			{
				il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, spec.GateGetter));
				il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, skipPrefix));
			}

			if (resultVar != null && prefix.Parameters.Any(p => p.Name == "__result"))
			{
				EmitInitDefault(il, origFirst, resultVar);
			}

			EmitPatchArguments(il, origFirst, target, prefix, resultVar, stateVar);
			il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, prefix));

			if (prefix.ReturnType.MetadataType == MetadataType.Boolean)
			{
				Instruction continueExec = Instruction.Create(OpCodes.Nop);
				il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, continueExec));

				if (!isVoid)
				{
					if (!prefix.Parameters.Any(p => p.Name == "__result"))
					{
						EmitInitDefault(il, origFirst, resultVar!);
					}
					il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldloc, resultVar!));
				}
				il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
				il.InsertBefore(origFirst, continueExec);
			}

			il.InsertBefore(origFirst, skipPrefix);
		}

		// 3. Emit Finalizers (wrapping original body in try { ... } finally { ... })
		if (finalizerSpecs.Count > 0)
		{
			if (!isVoid || postfixSpecs.Count > 0)
			{
				throw new NotSupportedException($"Finalizer on non-void or postfix-bearing method {target.FullName} is not supported.");
			}

			Instruction finallyStart = Instruction.Create(OpCodes.Nop);
			Instruction afterTryRet = Instruction.Create(OpCodes.Ret);

			foreach (Instruction retInstr in origRets)
			{
				retInstr.OpCode = OpCodes.Leave;
				retInstr.Operand = afterTryRet;
			}

			il.Append(finallyStart);
			foreach (PatchSpec spec in finalizerSpecs)
			{
				MethodDefinition fin = spec.Finalizer!;
				Instruction skipFin = Instruction.Create(OpCodes.Nop);
				if (spec.GateGetter != null)
				{
					il.Append(Instruction.Create(OpCodes.Call, spec.GateGetter));
					il.Append(Instruction.Create(OpCodes.Brfalse, skipFin));
				}
				stateVars.TryGetValue(spec, out VariableDefinition? stateVar);
				EmitPatchArgumentsAppend(il, target, fin, resultVar, stateVar);
				il.Append(Instruction.Create(OpCodes.Call, fin));
				il.Append(skipFin);
			}
			il.Append(Instruction.Create(OpCodes.Endfinally));
			il.Append(afterTryRet);

			target.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
			{
				TryStart = origFirst,
				TryEnd = finallyStart,
				HandlerStart = finallyStart,
				HandlerEnd = afterTryRet
			});
		}

		// 4. Emit Postfixes
		if (postfixSpecs.Count > 0)
		{
			Instruction postfixStart = Instruction.Create(OpCodes.Nop);

			foreach (Instruction retInstr in origRets)
			{
				if (isVoid)
				{
					retInstr.OpCode = OpCodes.Br;
					retInstr.Operand = postfixStart;
				}
				else
				{
					retInstr.OpCode = OpCodes.Stloc;
					retInstr.Operand = resultVar!;
					il.InsertAfter(retInstr, Instruction.Create(OpCodes.Br, postfixStart));
				}
			}

			il.Append(postfixStart);
			foreach (PatchSpec spec in postfixSpecs)
			{
				MethodDefinition postfix = spec.Postfix!;
				stateVars.TryGetValue(spec, out VariableDefinition? stateVar);

				if (isolateExceptions)
				{
					Instruction tryStart = Instruction.Create(OpCodes.Nop);
					Instruction leaveTry = Instruction.Create(OpCodes.Nop);
					Instruction catchStart = Instruction.Create(OpCodes.Call, _debugLogError);
					Instruction afterCatch = Instruction.Create(OpCodes.Nop);

					il.Append(tryStart);
					if (spec.GateGetter != null)
					{
						il.Append(Instruction.Create(OpCodes.Call, spec.GateGetter));
						il.Append(Instruction.Create(OpCodes.Brfalse, leaveTry));
					}
					EmitPatchArgumentsAppend(il, target, postfix, resultVar, stateVar);
					il.Append(Instruction.Create(OpCodes.Call, postfix));
					il.Append(leaveTry);
					il.Append(Instruction.Create(OpCodes.Leave, afterCatch));

					il.Append(catchStart);
					il.Append(Instruction.Create(OpCodes.Leave, afterCatch));
					il.Append(afterCatch);

					target.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
					{
						TryStart = tryStart,
						TryEnd = catchStart,
						HandlerStart = catchStart,
						HandlerEnd = afterCatch,
						CatchType = _exceptionType
					});
					continue;
				}

				Instruction skipPost = Instruction.Create(OpCodes.Nop);
				if (spec.GateGetter != null)
				{
					il.Append(Instruction.Create(OpCodes.Call, spec.GateGetter));
					il.Append(Instruction.Create(OpCodes.Brfalse, skipPost));
				}
				EmitPatchArgumentsAppend(il, target, postfix, resultVar, stateVar);
				il.Append(Instruction.Create(OpCodes.Call, postfix));
				il.Append(skipPost);
			}

			if (!isVoid)
			{
				il.Append(Instruction.Create(OpCodes.Ldloc, resultVar!));
			}
			il.Append(Instruction.Create(OpCodes.Ret));
		}

		target.Body.OptimizeMacros();
	}

	private static void ApplyStaticCallRedirect(MethodDefinition target, CustomAttribute redirectAttr)
	{
		string callTypeName = ((TypeReference)redirectAttr.ConstructorArguments[0].Value).FullName;
		string callMethodName = (string)redirectAttr.ConstructorArguments[1].Value;
		string fieldTypeName = ((TypeReference)redirectAttr.ConstructorArguments[2].Value).FullName;
		string fieldName = (string)redirectAttr.ConstructorArguments[3].Value;
		TypeDefinition newType = ((TypeReference)redirectAttr.ConstructorArguments[4].Value).Resolve();
		string newMethodName = (string)redirectAttr.ConstructorArguments[5].Value;
		MethodDefinition newMethod = newType.Methods.First(m => m.Name == newMethodName);

		var instrs = target.Body.Instructions;
		int matches = 0;
		for (int i = 2; i < instrs.Count; i++)
		{
			if ((instrs[i].OpCode == OpCodes.Call || instrs[i].OpCode == OpCodes.Callvirt) &&
				instrs[i].Operand is MethodReference mr &&
				mr.Name == callMethodName &&
				mr.DeclaringType.FullName == callTypeName &&
				instrs[i - 1].OpCode == OpCodes.Mul &&
				(instrs[i - 2].OpCode == OpCodes.Ldfld || instrs[i - 2].OpCode == OpCodes.Ldsfld) &&
				instrs[i - 2].Operand is FieldReference fr &&
				fr.Name == fieldName &&
				fr.DeclaringType.FullName == fieldTypeName)
			{
				instrs[i].OpCode = OpCodes.Call;
				instrs[i].Operand = newMethod;
				instrs.Insert(i, Instruction.Create(OpCodes.Ldarg, target.Body.ThisParameter));
				matches++;
				i++;
			}
		}

		if (matches != 1)
		{
			throw new InvalidOperationException(
				$"StaticCallRedirect on {target.FullName} matched {matches} sites (expected 1).");
		}
	}

	private static void EmitInitDefault(ILProcessor il, Instruction before, VariableDefinition variable)
	{
		TypeReference t = variable.VariableType;
		if (!t.IsValueType && !t.IsGenericParameter)
		{
			il.InsertBefore(before, Instruction.Create(OpCodes.Ldnull));
			il.InsertBefore(before, Instruction.Create(OpCodes.Stloc, variable));
			return;
		}
		switch (t.MetadataType)
		{
		case MetadataType.Boolean:
		case MetadataType.SByte:
		case MetadataType.Byte:
		case MetadataType.Int16:
		case MetadataType.UInt16:
		case MetadataType.Int32:
		case MetadataType.UInt32:
		case MetadataType.Char:
			il.InsertBefore(before, Instruction.Create(OpCodes.Ldc_I4, 0));
			il.InsertBefore(before, Instruction.Create(OpCodes.Stloc, variable));
			break;
		case MetadataType.Int64:
		case MetadataType.UInt64:
			il.InsertBefore(before, Instruction.Create(OpCodes.Ldc_I4, 0));
			il.InsertBefore(before, Instruction.Create(OpCodes.Conv_I8));
			il.InsertBefore(before, Instruction.Create(OpCodes.Stloc, variable));
			break;
		case MetadataType.Single:
			il.InsertBefore(before, Instruction.Create(OpCodes.Ldc_R4, 0f));
			il.InsertBefore(before, Instruction.Create(OpCodes.Stloc, variable));
			break;
		case MetadataType.Double:
			il.InsertBefore(before, Instruction.Create(OpCodes.Ldc_R8, 0.0));
			il.InsertBefore(before, Instruction.Create(OpCodes.Stloc, variable));
			break;
		default:
			il.InsertBefore(before, Instruction.Create(OpCodes.Ldloca, variable));
			il.InsertBefore(before, Instruction.Create(OpCodes.Initobj, t));
			break;
		}
	}

	private void EmitPatchArgumentsAppend(
		ILProcessor il,
		MethodDefinition target,
		MethodDefinition patchMethod,
		VariableDefinition? resultVar,
		VariableDefinition? stateVar)
	{
		Instruction anchor = Instruction.Create(OpCodes.Nop);
		il.Append(anchor);
		EmitPatchArguments(il, anchor, target, patchMethod, resultVar, stateVar);
		il.Remove(anchor);
	}

	private void EmitPatchArguments(
		ILProcessor il,
		Instruction before,
		MethodDefinition target,
		MethodDefinition patchMethod,
		VariableDefinition? resultVar,
		VariableDefinition? stateVar)
	{
		foreach (ParameterDefinition p in patchMethod.Parameters)
		{
			if (p.Name == "__instance")
			{
				if (target.IsStatic)
				{
					throw new InvalidOperationException($"Patch {patchMethod.FullName} requests __instance on static method {target.FullName}");
				}
				il.InsertBefore(before, Instruction.Create(OpCodes.Ldarg, target.Body.ThisParameter));
				if (target.DeclaringType.IsValueType && !p.ParameterType.IsByReference)
				{
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldobj, target.DeclaringType));
					if (p.ParameterType.MetadataType == MetadataType.Object)
					{
						il.InsertBefore(before, Instruction.Create(OpCodes.Box, target.DeclaringType));
					}
				}
			}
			else if (p.Name == "__result")
			{
				if (resultVar == null)
				{
					throw new InvalidOperationException($"__result variable missing on {target.FullName}");
				}
				il.InsertBefore(before, Instruction.Create(
					p.ParameterType.IsByReference ? OpCodes.Ldloca : OpCodes.Ldloc,
					resultVar));
			}
			else if (p.Name == "__state")
			{
				if (stateVar == null)
				{
					throw new InvalidOperationException($"__state variable missing on {target.FullName}");
				}
				il.InsertBefore(before, Instruction.Create(
					p.ParameterType.IsByReference ? OpCodes.Ldloca : OpCodes.Ldloc,
					stateVar));
			}
			else if (p.Name == "__originalMethodName")
			{
				il.InsertBefore(before, Instruction.Create(OpCodes.Ldstr, target.Name));
			}
			else if (p.Name == "__args")
			{
				il.InsertBefore(before, Instruction.Create(OpCodes.Ldc_I4, target.Parameters.Count));
				il.InsertBefore(before, Instruction.Create(OpCodes.Newarr, _module.TypeSystem.Object));
				for (int i = 0; i < target.Parameters.Count; i++)
				{
					ParameterDefinition tp = target.Parameters[i];
					TypeReference elemType = tp.ParameterType.IsByReference
						? ((ByReferenceType)tp.ParameterType).ElementType
						: tp.ParameterType;
					il.InsertBefore(before, Instruction.Create(OpCodes.Dup));
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldc_I4, i));
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldarg, tp));
					if (tp.ParameterType.IsByReference)
					{
						il.InsertBefore(before, Instruction.Create(OpCodes.Ldobj, elemType));
					}
					if (elemType.IsValueType || elemType.IsGenericParameter)
					{
						il.InsertBefore(before, Instruction.Create(OpCodes.Box, elemType));
					}
					il.InsertBefore(before, Instruction.Create(OpCodes.Stelem_Ref));
				}
			}
			else if (p.Name.StartsWith("___", StringComparison.Ordinal))
			{
				string fieldName = p.Name.Substring(3);
				FieldDefinition field = FindFieldInHierarchy(target.DeclaringType, fieldName)
					?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.DeclaringType.FullName}");
				if (!field.IsPublic)
				{
					field.Attributes = (field.Attributes & ~FieldAttributes.FieldAccessMask) | FieldAttributes.Public;
				}
				if (!field.IsStatic)
				{
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldarg, target.Body.ThisParameter));
					il.InsertBefore(before, Instruction.Create(
						p.ParameterType.IsByReference ? OpCodes.Ldflda : OpCodes.Ldfld,
						field));
				}
				else
				{
					il.InsertBefore(before, Instruction.Create(
						p.ParameterType.IsByReference ? OpCodes.Ldsflda : OpCodes.Ldsfld,
						field));
				}
			}
			else
			{
				ParameterDefinition tp = target.Parameters.FirstOrDefault(tp => tp.Name == p.Name)
					?? throw new InvalidOperationException(
						$"Parameter '{p.Name}' on patch {patchMethod.FullName} not found on target {target.FullName}");
				bool tpByRef = tp.ParameterType.IsByReference;
				bool pByRef = p.ParameterType.IsByReference;
				if (!tpByRef && !pByRef)
				{
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldarg, tp));
				}
				else if (!tpByRef && pByRef)
				{
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldarga, tp));
				}
				else if (tpByRef && pByRef)
				{
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldarg, tp));
				}
				else
				{
					TypeReference elemType = ((ByReferenceType)tp.ParameterType).ElementType;
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldarg, tp));
					il.InsertBefore(before, Instruction.Create(OpCodes.Ldobj, elemType));
				}
			}
		}
	}

	private static FieldDefinition? FindFieldInHierarchy(TypeDefinition type, string name)
	{
		for (TypeDefinition? cur = type; cur != null; cur = cur.BaseType?.Resolve())
		{
			FieldDefinition? f = cur.Fields.FirstOrDefault(f => f.Name == name);
			if (f != null)
			{
				return f;
			}
		}
		return null;
	}
}

/// <summary>
/// Statically verifies CIL evaluation stack balance and control-flow integrity across all basic blocks and exception handlers.
/// </summary>
internal static class IlStackVerifier
{
	public static void Verify(MethodDefinition method)
	{
		MethodBody body = method.Body;
		var instrs = body.Instructions;
		if (instrs.Count == 0)
		{
			throw new InvalidProgramException($"Empty method body in {method.FullName}");
		}

		var indexMap = new Dictionary<Instruction, int>(instrs.Count);
		for (int i = 0; i < instrs.Count; i++)
		{
			indexMap[instrs[i]] = i;
		}

		int[] stackBefore = new int[instrs.Count];
		Array.Fill(stackBefore, -1);
		var queue = new Queue<int>();

		void Enqueue(int idx, int depth, string from)
		{
			if (idx < 0 || idx >= instrs.Count)
			{
				throw new InvalidProgramException($"Branch out of bounds in {method.FullName} ({from})");
			}
			if (depth < 0)
			{
				throw new InvalidProgramException($"Negative stack depth {depth} at {method.FullName} IL_{instrs[idx].Offset:x4} ({from})");
			}
			if (stackBefore[idx] == -1)
			{
				stackBefore[idx] = depth;
				queue.Enqueue(idx);
			}
			else if (stackBefore[idx] != depth)
			{
				throw new InvalidProgramException(
					$"Inconsistent IL evaluation stack at {method.FullName} instr #{idx} ({instrs[idx].OpCode}): {stackBefore[idx]} vs {depth} ({from})");
			}
		}

		Enqueue(0, 0, "entry");

		foreach (ExceptionHandler eh in body.ExceptionHandlers)
		{
			Enqueue(indexMap[eh.TryStart], 0, "try-start");
			int handlerInitial = (eh.HandlerType == ExceptionHandlerType.Catch || eh.HandlerType == ExceptionHandlerType.Filter) ? 1 : 0;
			Enqueue(indexMap[eh.HandlerStart], handlerInitial, $"handler-{eh.HandlerType}");
			if (eh.FilterStart != null)
			{
				Enqueue(indexMap[eh.FilterStart], 1, "filter-start");
			}
		}

		while (queue.Count > 0)
		{
			int i = queue.Dequeue();
			Instruction ins = instrs[i];
			int before = stackBefore[i];
			int pop = ComputePop(method, ins, before);
			if (before < pop)
			{
				throw new InvalidProgramException(
					$"Stack underflow at {method.FullName} instr #{i} ({ins.OpCode}): stack={before}, pop={pop}");
			}
			int push = ComputePush(method, ins);
			int after = before - pop + push;

			Code code = ins.OpCode.Code;
			if (code == Code.Ret)
			{
				if (after != 0)
				{
					throw new InvalidProgramException(
						$"Non-empty stack ({after}) at ret in {method.FullName} instr #{i}");
				}
				continue;
			}
			if (code == Code.Leave || code == Code.Leave_S)
			{
				Enqueue(indexMap[(Instruction)ins.Operand], 0, $"leave@{i}");
				continue;
			}
			if (code == Code.Endfinally || code == Code.Throw || code == Code.Rethrow)
			{
				continue;
			}
			if (code == Code.Endfilter)
			{
				if (after != 0)
				{
					throw new InvalidProgramException($"Endfilter stack={after} in {method.FullName}");
				}
				continue;
			}

			switch (ins.OpCode.FlowControl)
			{
			case FlowControl.Branch:
				Enqueue(indexMap[(Instruction)ins.Operand], after, $"br@{i}");
				break;
			case FlowControl.Cond_Branch:
				if (ins.Operand is Instruction target)
				{
					Enqueue(indexMap[target], after, $"cond@{i}");
				}
				else if (ins.Operand is Instruction[] targets)
				{
					foreach (Instruction t in targets)
					{
						Enqueue(indexMap[t], after, $"switch@{i}");
					}
				}
				Enqueue(i + 1, after, $"cond-fallthrough@{i}");
				break;
			case FlowControl.Next:
			case FlowControl.Call:
			case FlowControl.Break:
			case FlowControl.Meta:
				Enqueue(i + 1, after, $"next@{i}");
				break;
			default:
				throw new InvalidProgramException($"Unexpected FlowControl {ins.OpCode.FlowControl} in {method.FullName}");
			}
		}
	}

	private static int ComputePop(MethodDefinition method, Instruction ins, int currentStack)
	{
		OpCode op = ins.OpCode;
		if (op.Code == Code.Leave || op.Code == Code.Leave_S)
		{
			return currentStack;
		}
		if (op.Code == Code.Ret)
		{
			return method.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
		}
		switch (op.StackBehaviourPop)
		{
		case StackBehaviour.Pop0:
			return 0;
		case StackBehaviour.Pop1:
		case StackBehaviour.Popi:
		case StackBehaviour.Popref:
			return 1;
		case StackBehaviour.Pop1_pop1:
		case StackBehaviour.Popi_pop1:
		case StackBehaviour.Popi_popi:
		case StackBehaviour.Popi_popi8:
		case StackBehaviour.Popi_popr4:
		case StackBehaviour.Popi_popr8:
		case StackBehaviour.Popref_pop1:
		case StackBehaviour.Popref_popi:
			return 2;
		case StackBehaviour.Popi_popi_popi:
		case StackBehaviour.Popref_popi_popi:
		case StackBehaviour.Popref_popi_popi8:
		case StackBehaviour.Popref_popi_popr4:
		case StackBehaviour.Popref_popi_popr8:
		case StackBehaviour.Popref_popi_popref:
			return 3;
		case StackBehaviour.PopAll:
			return currentStack;
		case StackBehaviour.Varpop:
		{
			if (ins.Operand is IMethodSignature sig)
			{
				int count = sig.Parameters.Count;
				if (sig.HasThis && !sig.ExplicitThis && op.Code != Code.Newobj)
				{
					count++;
				}
				if (op.Code == Code.Calli)
				{
					count++;
				}
				return count;
			}
			return 0;
		}
		default:
			throw new NotSupportedException($"Unsupported StackBehaviourPop {op.StackBehaviourPop}");
		}
	}

	private static int ComputePush(MethodDefinition method, Instruction ins)
	{
		OpCode op = ins.OpCode;
		switch (op.StackBehaviourPush)
		{
		case StackBehaviour.Push0:
			return 0;
		case StackBehaviour.Push1:
		case StackBehaviour.Pushi:
		case StackBehaviour.Pushi8:
		case StackBehaviour.Pushr4:
		case StackBehaviour.Pushr8:
		case StackBehaviour.Pushref:
			return 1;
		case StackBehaviour.Push1_push1:
			return 2;
		case StackBehaviour.Varpush:
			if (ins.Operand is IMethodSignature sig)
			{
				return (op.Code == Code.Newobj || sig.ReturnType.MetadataType != MetadataType.Void) ? 1 : 0;
			}
			return 0;
		default:
			throw new NotSupportedException($"Unsupported StackBehaviourPush {op.StackBehaviourPush}");
		}
	}
}
