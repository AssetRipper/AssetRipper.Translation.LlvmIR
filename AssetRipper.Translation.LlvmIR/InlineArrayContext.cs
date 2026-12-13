using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using AssetRipper.CIL;
using AssetRipper.Translation.LlvmIR.Extensions;
using System.Collections;
using System.Numerics;
using System.Runtime.CompilerServices;
using AsmResolverElementType = AsmResolver.PE.DotNet.Metadata.Tables.ElementType;

namespace AssetRipper.Translation.LlvmIR;

internal sealed class InlineArrayContext : IHasName
{
	string IHasName.MangledName => CleanName;
	string? IHasName.DemangledName => null;
	/// <inheritdoc/>
	public string CleanName => $"InlineArray{Length}_{GetName(ElementType, Module)}";
	/// <inheritdoc/>
	public string Name
	{
		get => Type.Name ?? "";
		set => Type.Name = value;
	}
	string? IHasName.NativeType => null;
	public ModuleContext Module { get; }
	public TypeDefinition Type { get; }
	public TypeSignature ElementType { get; }
	public int Length { get; }
	public TypeSignature UltimateElementType
	{
		get
		{
			GetUltimateElementType(out TypeSignature elementType, out _);
			return elementType;
		}
	}

	private InlineArrayContext(ModuleContext module, TypeDefinition type, TypeSignature elementType, int length)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(length);
		Module = module;
		Type = type;
		ElementType = elementType;
		Length = length;
	}

	public void GetElementType(out TypeSignature elementType, out int length)
	{
		elementType = ElementType;
		length = Length;
	}

	/// <summary>
	/// Determines the ultimate element type of the inline array, iterating through any nested inline arrays.
	/// </summary>
	/// <param name="elementType">The ultimate element type.</param>
	/// <param name="length">The ultimate length.</param>
	/// <returns>True if any nested inline arrays were encountered.</returns>
	public bool GetUltimateElementType(out TypeSignature elementType, out int length)
	{
		elementType = ElementType;
		length = Length;

		while (elementType.TryResolve(Module.Definition.RuntimeContext, out TypeDefinition? type) && Module.InlineArrayTypes.TryGetValue(type, out InlineArrayContext? inlineArray))
		{
			elementType = inlineArray.ElementType;
			length *= inlineArray.Length;
		}

		return !ReferenceEquals(elementType, ElementType);
	}

	public static InlineArrayContext CreateInlineArray(TypeSignature type, int size, ModuleContext module)
	{
		TypeDefinition arrayType = new(
			module.Options.GetNamespace("InlineArrays"),
			$"InlineArray{size}_{Guid.NewGuid()}",
			TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
			module.Definition.DefaultImporter.ImportType(typeof(ValueType)));
		module.Definition.TopLevelTypes.Add(arrayType);

		//Add InlineArrayAttribute to arrayType
		if (size > 0)
		{
			System.Reflection.ConstructorInfo constructorInfo = typeof(InlineArrayAttribute).GetConstructors().Single();
			IMethodDescriptor inlineArrayAttributeConstructor = module.Definition.DefaultImporter.ImportMethod(constructorInfo);
			CustomAttributeArgument argument = new(module.Definition.CorLibTypeFactory.Int32, size);
			CustomAttributeSignature signature = new(argument);
			arrayType.CustomAttributes.Add(new CustomAttribute((ICustomAttributeType)inlineArrayAttributeConstructor, signature));
		}

		//Add private instance field with the cooresponding type.
		if (size > 0)
		{
			FieldDefinition field = new("__element0", FieldAttributes.Private, type);
			arrayType.Fields.Add(field);
		}

		//Equality operator
		MethodDefinition equalityOperator;
		{
			equalityOperator = new("op_Equality", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.Static, MethodSignature.CreateStatic(module.Definition.CorLibTypeFactory.Boolean, [arrayType.ToTypeSignature(), arrayType.ToTypeSignature()]));
			equalityOperator.CilMethodBody = new();
			CilInstructionCollection instructions = equalityOperator.CilMethodBody.Instructions;
			MethodDefinition helperMethod = module.InlineArrayHelperType.GetMethodByName(nameof(InlineArrayHelper.Equals));
			instructions.Add(CilOpCodes.Ldarg_0);
			instructions.Add(CilOpCodes.Ldarg_1);
			instructions.Add(CilOpCodes.Call, helperMethod.MakeGenericInstanceMethod([arrayType.ToTypeSignature(), type]));
			instructions.Add(CilOpCodes.Ret);
			arrayType.Methods.Add(equalityOperator);

			equalityOperator.Parameters[0].GetOrCreateDefinition().Name = "x";
			equalityOperator.Parameters[1].GetOrCreateDefinition().Name = "y";
		}

		//Inequality operator
		MethodDefinition inequalityOperator;
		{
			inequalityOperator = new("op_Inequality", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.Static, MethodSignature.CreateStatic(module.Definition.CorLibTypeFactory.Boolean, [arrayType.ToTypeSignature(), arrayType.ToTypeSignature()]));
			inequalityOperator.CilMethodBody = new();
			CilInstructionCollection instructions = inequalityOperator.CilMethodBody.Instructions;
			instructions.Add(CilOpCodes.Ldarg_0);
			instructions.Add(CilOpCodes.Ldarg_1);
			instructions.Add(CilOpCodes.Call, equalityOperator);
			instructions.AddBooleanNot();
			instructions.Add(CilOpCodes.Ret);
			arrayType.Methods.Add(inequalityOperator);

			inequalityOperator.Parameters[0].GetOrCreateDefinition().Name = "x";
			inequalityOperator.Parameters[1].GetOrCreateDefinition().Name = "y";
		}

		//Equals(InlineArray)
		MethodDefinition equalsMethod;
		{
			equalsMethod = new("Equals", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot, MethodSignature.CreateInstance(module.Definition.CorLibTypeFactory.Boolean, [arrayType.ToTypeSignature()]));
			equalsMethod.CilMethodBody = new();
			CilInstructionCollection instructions = equalsMethod.CilMethodBody.Instructions;
			instructions.Add(CilOpCodes.Ldarg_0);
			instructions.Add(CilOpCodes.Ldobj, arrayType);
			instructions.Add(CilOpCodes.Ldarg_1);
			instructions.Add(CilOpCodes.Call, equalityOperator);
			instructions.Add(CilOpCodes.Ret);
			arrayType.Methods.Add(equalsMethod);

			equalsMethod.Parameters[0].GetOrCreateDefinition().Name = "other";
		}

		//Equals(object)
		{
			// return other is InlineArray array && Equals(array);
			MethodDefinition method = new("Equals", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual, MethodSignature.CreateInstance(module.Definition.CorLibTypeFactory.Boolean, [module.Definition.CorLibTypeFactory.Object]));
			method.CilMethodBody = new();
			CilInstructionCollection instructions = method.CilMethodBody.Instructions;
			CilInstructionLabel falseLabel = new();
			instructions.Add(CilOpCodes.Ldarg_1);
			instructions.Add(CilOpCodes.Isinst, arrayType);
			instructions.Add(CilOpCodes.Brfalse_S, falseLabel);
			instructions.Add(CilOpCodes.Ldarg_0);
			instructions.Add(CilOpCodes.Ldarg_1);
			instructions.Add(CilOpCodes.Unbox_Any, arrayType);
			instructions.Add(CilOpCodes.Call, equalsMethod);
			instructions.Add(CilOpCodes.Ret);
			falseLabel.Instruction = instructions.Add(CilOpCodes.Ldc_I4_0);
			instructions.Add(CilOpCodes.Ret);
			arrayType.Methods.Add(method);

			method.Parameters[0].GetOrCreateDefinition().Name = "other";
		}

		//GetHashCode
		{
			MethodDefinition method = new("GetHashCode", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual, MethodSignature.CreateInstance(module.Definition.CorLibTypeFactory.Int32));
			method.CilMethodBody = new();
			CilInstructionCollection instructions = method.CilMethodBody.Instructions;
			MethodDefinition helperMethod = module.InlineArrayHelperType.GetMethodByName(nameof(InlineArrayHelper.GetHashCode));
			instructions.Add(CilOpCodes.Ldarg_0);
			instructions.Add(CilOpCodes.Call, helperMethod.MakeGenericInstanceMethod([arrayType.ToTypeSignature(), type]));
			instructions.Add(CilOpCodes.Ret);
			arrayType.Methods.Add(method);
		}

		//IEquatable<> interface
		{
			ITypeDefOrRef iequatable = module.Definition.DefaultImporter.ImportType(typeof(IEquatable<>));
			GenericInstanceTypeSignature genericInstance = iequatable.MakeGenericInstanceType(false, [arrayType.ToTypeSignature()]);
			arrayType.Interfaces.Add(new InterfaceImplementation(genericInstance.ToTypeDefOrRef()));
		}

		//IEqualityOperators
		{
			ITypeDefOrRef iEqualityOperators = module.Definition.DefaultImporter.ImportType(typeof(IEqualityOperators<,,>));
			ITypeDefOrRef genericInstance = iEqualityOperators.MakeGenericInstanceType(false, [arrayType.ToTypeSignature(), arrayType.ToTypeSignature(), module.Definition.CorLibTypeFactory.Boolean]).ToTypeDefOrRef();
			arrayType.Interfaces.Add(new InterfaceImplementation(genericInstance));

			MethodSignature methodSignature = MethodSignature.CreateStatic(new GenericParameterSignature(GenericParameterType.Type, 2), [new GenericParameterSignature(GenericParameterType.Type, 0), new GenericParameterSignature(GenericParameterType.Type, 1)]);

			// op_Equality
			{
				MemberReference interfaceMethod = new(genericInstance, "op_Equality", methodSignature);
				arrayType.MethodImplementations.Add(new MethodImplementation(interfaceMethod, equalityOperator));
			}

			// op_Inequality
			{
				MemberReference interfaceMethod = new(genericInstance, "op_Inequality", methodSignature);
				arrayType.MethodImplementations.Add(new MethodImplementation(interfaceMethod, inequalityOperator));
			}
		}

		//IEnumerable.GetEnumerator
		{
			ITypeDefOrRef iEnumerable = module.Definition.DefaultImporter.ImportType(typeof(IEnumerable));
			TypeSignature iEnumerator = module.Definition.DefaultImporter.ImportTypeSignature(typeof(IEnumerator));
			MemberReference iEnumerable_GetEnumerator = new(iEnumerable, nameof(IEnumerable.GetEnumerator), MethodSignature.CreateInstance(iEnumerator));

			ITypeDefOrRef iEnumerableGenericInstance = module.Definition.DefaultImporter.ImportType(typeof(IEnumerable<>)).MakeGenericInstanceType(false, [type]).ToTypeDefOrRef();
			TypeSignature iEnumeratorGenericInstance = module.Definition.DefaultImporter.ImportType(typeof(IEnumerator<>)).MakeGenericInstanceType(false, [type]);
			MemberReference iEnumerableGenericInstance_GetEnumerator = new(iEnumerableGenericInstance, nameof(IEnumerable<>.GetEnumerator), MethodSignature.CreateInstance(iEnumeratorGenericInstance));

			arrayType.Interfaces.Add(new InterfaceImplementation(iEnumerable));
			MethodDefinition method = new("System.Collections.IEnumerable.GetEnumerator", MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot, MethodSignature.CreateInstance(iEnumerator));
			method.CilMethodBody = new();
			CilInstructionCollection instructions = method.CilMethodBody.Instructions;
			instructions.Add(CilOpCodes.Ldarg_0);
			instructions.Add(CilOpCodes.Ldobj, arrayType);
			instructions.Add(CilOpCodes.Box, arrayType);
			instructions.Add(CilOpCodes.Callvirt, iEnumerableGenericInstance_GetEnumerator);
			instructions.Add(CilOpCodes.Ret);
			arrayType.Methods.Add(method);
			arrayType.MethodImplementations.Add(new MethodImplementation(iEnumerable_GetEnumerator, method));
		}

		InlineArrayContext result = new(module, arrayType, type, size);

		result.ImplementInterface();

		return result;
	}

	private void ImplementInterface()
	{
		// Normal implementation
		{
			ImplementInterfaceForType(ElementType, Length, false);
		}

		// Special implementation
		if (GetUltimateElementType(out TypeSignature elementType, out int length))
		{
			ImplementInterfaceForType(elementType, length, true);
		}

		if (elementType.TryGetReverseSign(out TypeSignature? opposite))
		{
			ImplementInterfaceForType(opposite, length, true);
		}

		if (elementType is CorLibTypeSignature { ElementType: AsmResolverElementType.I2 or AsmResolverElementType.U2 })
		{
			ImplementInterfaceForType(Module.Definition.CorLibTypeFactory.Char, length, true);
		}

		void ImplementInterfaceForType(TypeSignature elementType, int length, bool @explicit)
		{
			const string propertyName = nameof(IInlineArray<>.Length);
			const string methodName = $"get_{propertyName}";
			MethodSignature methodSignature = MethodSignature.CreateStatic(Module.Definition.CorLibTypeFactory.Int32);

			GenericInstanceTypeSignature interfaceType1 = Module.InjectedTypes[typeof(IInlineArray<>)].MakeGenericInstanceType(false, [elementType]);
			GenericInstanceTypeSignature interfaceType2 = Module.InjectedTypes[typeof(IInlineArray<,>)].MakeGenericInstanceType(false, [Type.ToTypeSignature(), elementType]);

			Type.Interfaces.Add(new InterfaceImplementation(interfaceType2.ToTypeDefOrRef()));

			MemberReference interfaceMethod = new(interfaceType1.ToTypeDefOrRef(), methodName, methodSignature);

			if (@explicit && Length == length)
			{
				Type.MethodImplementations.Add(new MethodImplementation(interfaceMethod, Type.GetMethodByName(methodName)));
				return;
			}

			string prefix;
			MethodAttributes attributes;
			if (@explicit)
			{
				string @namespace = interfaceType1.Namespace is { Length: > 0 }
					? interfaceType1.Namespace + "."
					: string.Empty;
				prefix = $"{@namespace}{nameof(IInlineArray<>)}<{elementType.FullName}>.";
				attributes = MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.Static;
			}
			else
			{
				prefix = "";
				attributes = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.Static;
			}

			MethodDefinition method = new(prefix + methodName, attributes, methodSignature);
			method.CilMethodBody = new();

			CilInstructionCollection instructions = method.CilMethodBody.Instructions;
			instructions.Add(CilOpCodes.Ldc_I4, length);
			instructions.Add(CilOpCodes.Ret);
			instructions.OptimizeMacros();

			Type.Methods.Add(method);
			Type.MethodImplementations.Add(new MethodImplementation(interfaceMethod, method));

			PropertyDefinition property = new(prefix + propertyName, PropertyAttributes.None, PropertySignature.CreateStatic(Module.Definition.CorLibTypeFactory.Int32));
			property.GetMethod = method;
			Type.Properties.Add(property);
		}
	}

	private static string GetName(TypeSignature type, ModuleContext module)
	{
		if (type is TypeDefOrRefSignature { Type: TypeDefinition typeDef })
		{
			if (module.InlineArrayTypes.TryGetValue(typeDef, out InlineArrayContext? inlineArray))
			{
				return inlineArray.CleanName;
			}
			if (module.Structs.TryGetValue(typeDef, out StructContext? structContext))
			{
				return structContext.Name;
			}
		}
		return type.Name ?? throw new NullReferenceException();
	}
}
