using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using Ardalis.GuardClauses;
using ICorDebugSharp;
using Microsoft.CodeAnalysis.CSharp;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator.Compiler;

namespace SharpDbg.Infrastructure.Debugger;

public enum CorDebugValueFormatKind
{
	None,
	DebuggerDisplay,
	ToString,
	Tuple,
	AnonymousType
}

public readonly record struct CorDebugValueValueResult(string FriendlyTypeName, string Value, CorDebugValueFormatKind FormatKind, string? DebuggerProxyTypeName);
public partial class ManagedDebugger
{
	/// The debugger proxy type is only named, as creating an instance needs a func eval, so that is left until the value is expanded
	public async Task<(string friendlyTypeName, string value, string? debuggerProxyTypeName, bool resultIsError)> GetValueForCorDebugValueAsync(ICorDebugValue corDebugValue, ThreadId threadId, FrameStackDepth frameStackDepth, bool escapeStringValue)
	{
		Guard.Against.Null(corDebugValue);
		var resolvedValue = ResolveCorDebugValue(corDebugValue);
		var (friendlyTypeName, value, debuggerProxyTypeName, resultIsError) = await FormatCorDebugValueAsync(resolvedValue, threadId, frameStackDepth, escapeStringValue);
		return (friendlyTypeName, value, resolvedValue.Value is null ? null : debuggerProxyTypeName, resultIsError);
	}

	/// Creates an instance of the debugger proxy type for <paramref name="value"/>, which the variable manager disposes of on its next clear
	private async Task<ICorDebugValue?> CreateRetainedDebuggerProxyInstance(ICorDebugValue value, ThreadId threadId, string proxyTypeName)
	{
		if (ResolveCorDebugValue(value).Value is not { } valueToProxy) return null;
		var proxyInstance = await CreateDebuggerProxyInstance(valueToProxy, threadId, valueToProxy.ExactType.Class.Module, proxyTypeName, valueToProxy.ExactType.TypeParameters);
		if (proxyInstance is ICorDebugHandleValue handle) _variableManager.RetainHandle(handle);
		return proxyInstance;
	}

	private async Task<(string FriendlyTypeName, string Value, string? DebuggerProxyTypeName, bool ResultIsError)> FormatCorDebugValueAsync(ResolvedCorDebugValue resolvedValue, ThreadId threadId, FrameStackDepth frameStackDepth, bool escapeStringValue, int debuggerDisplayDepth = 0)
	{
		if (resolvedValue.Value is not { } valueToFormat) return (resolvedValue.FriendlyTypeNameOverride!, "null", null, false);
		var (friendlyTypeName, value, formatKind, debuggerProxyTypeName) = GetValueForCorDebugValue(valueToFormat, escapeStringValue);
		friendlyTypeName = resolvedValue.FriendlyTypeNameOverride ?? friendlyTypeName;
		var resultIsError = false;
		if (formatKind is CorDebugValueFormatKind.Tuple or CorDebugValueFormatKind.AnonymousType)
		{
			var objectValue = valueToFormat.UnwrapDebugValue() as ICorDebugObjectValue
				?? throw new InvalidOperationException($"Cannot format non-object value as {formatKind}");
			(value, resultIsError) = await FormatCompositeValueAsync(objectValue, threadId, frameStackDepth, formatKind);
		}
		else if (formatKind is CorDebugValueFormatKind.ToString)
		{
			// Fast path to avoid EE, which is far slower
			var (toStringFunction, declaringType) = FindMethodOnType(valueToFormat.ExactType, "ToString", [], false, false) ?? throw new InvalidOperationException($"Could not find ToString on {friendlyTypeName}");
			var thread = GetThread(threadId);
			var typeParameters = declaringType?.TypeParameters ?? [];
			var result = await thread.CreateEval().CallParameterizedFunctionAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, toStringFunction, typeParameters.Length, typeParameters, 1, [valueToFormat], throwOnException: true) ?? throw new InvalidOperationException($"ToString returned no value for {friendlyTypeName}");
			try
			{
				value = result.UnwrapDebugValue() switch
				{
					ICorDebugStringValue stringValue => stringValue.String,
					ICorDebugReferenceValue { IsNull: true } => $"{{{friendlyTypeName}}}",
					_ => throw new InvalidOperationException($"ToString returned a non-string value for {friendlyTypeName}")
				};
			}
			finally
			{
				if (result is ICorDebugHandleValue handle) handle.TryDispose();
			}
		}
		else if (formatKind is CorDebugValueFormatKind.DebuggerDisplay)
		{
			// Since the move to proper roslyn EE, eval is much slower. Consider a more primitive 'evaluator' similar to the old implementation, for DebuggerDisplay evaluation
			(value, resultIsError) = await FormatDebuggerDisplayAsync(value, valueToFormat, threadId, frameStackDepth, debuggerDisplayDepth);
		}
		return (friendlyTypeName, value, debuggerProxyTypeName, resultIsError);
	}

	private async Task<ICorDebugValue> CreateDebuggerProxyInstance(ICorDebugValue value, ThreadId threadId, ICorDebugModule module, string proxyTypeName, ICorDebugType[] typeArguments)
	{
		var metadataImport = module.GetMetaDataInterface<IMetaDataImport>();
		var proxyTypeDef = metadataImport.FindMaybeNestedTypeDefByNameOrNull(proxyTypeName);
		ArgumentNullException.ThrowIfNull(proxyTypeDef);
		var proxyClass = module.GetClassFromToken(proxyTypeDef.Value);

		// TODO: pass a specific signature to handle proxy types that have multiple constructors - see ManagedDebugger.FindMethodOnType
		var constructor = metadataImport.FindMethod(proxyClass.Token, ".ctor", 0, 0);
		var eval = GetThread(threadId).CreateEval();
		var proxyInstance = await eval.NewParameterizedObjectAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, module.GetFunctionFromToken(constructor), typeArguments.Length, typeArguments, 1, [value]);
		ArgumentNullException.ThrowIfNull(proxyInstance);
		return proxyInstance;
	}

	private static CorDebugValueValueResult GetValueForCorDebugValue(ICorDebugValue corDebugValue, bool escapeStringValue)
	{
		// The element type is checked first, as each failed interface cast below is a call into ICorDebug, and most values are a primitive or a reference
		switch (corDebugValue.Type)
		{
			case var elementType when IsPrimitiveElementType(elementType) && corDebugValue is ICorDebugGenericValue genericValue: return GetCorDebugGenericValue_Value_AsString(genericValue);
			case CorElementType.STRING when corDebugValue is ICorDebugStringValue stringValue: return Get_CorDebugStringValue_AsString(stringValue, escapeStringValue);
			case CorElementType.CLASS or CorElementType.OBJECT or CorElementType.STRING or CorElementType.SZARRAY or CorElementType.ARRAY when corDebugValue is ICorDebugReferenceValue referenceValue: return GetCorDebugReferenceValue_Value_AsString(referenceValue, escapeStringValue);
		}
		return corDebugValue switch
		{
			ICorDebugBoxValue corDebugBoxValue => GetCorDebugBoxValue_Value_AsString(corDebugBoxValue, escapeStringValue),
			ICorDebugArrayValue corDebugArrayValue => Get_CorDebugArrayValue_AsString(corDebugArrayValue),
			ICorDebugStringValue stringValue => Get_CorDebugStringValue_AsString(stringValue, escapeStringValue),

			ICorDebugContext corDebugContext => throw new NotImplementedException(),
			ICorDebugObjectValue corDebugObjectValue => GetCorDebugObjectValue_Value_AsString(corDebugObjectValue, escapeStringValue),
			//CorDebugHandleValue corDebugHandleValue => throw new NotImplementedException(), // handled by CorDebugReferenceValue
			ICorDebugReferenceValue corDebugReferenceValue => GetCorDebugReferenceValue_Value_AsString(corDebugReferenceValue, escapeStringValue),

			ICorDebugHeapValue corDebugHeapValue => throw new NotImplementedException(),
			ICorDebugGenericValue corDebugGenericValue => GetCorDebugGenericValue_Value_AsString(corDebugGenericValue),  // This should be already handled by the above classes, so we should never get here
			_ => throw new ArgumentOutOfRangeException(nameof(corDebugValue))
		};
	}

	private static CorDebugValueValueResult Get_CorDebugStringValue_AsString(ICorDebugStringValue corDebugStringValue, bool escapeStringValue)
	{
		var text = corDebugStringValue.String;
		if (escapeStringValue) text = SymbolDisplay.FormatLiteral(text, quote: true);
		return new("string", text, CorDebugValueFormatKind.None, null);
	}

	public static CorDebugValueValueResult Get_CorDebugArrayValue_AsString(ICorDebugArrayValue corDebugArrayValue)
	{
		var typeName = GetCorDebugTypeFriendlyName(corDebugArrayValue.ExactType);
		var typeNameSpan = typeName.AsSpan();
		var arraySuffixStart = typeNameSpan.Length;
		while (arraySuffixStart > 0 && typeNameSpan[arraySuffixStart - 1] == ']')
		{
			arraySuffixStart = typeNameSpan[..arraySuffixStart].LastIndexOf('[');
		}
		var elementTypeName = typeNameSpan[..arraySuffixStart];
		var remainingArraySuffix = typeNameSpan[(arraySuffixStart + typeNameSpan[arraySuffixStart..].IndexOf(']') + 1)..];
		var dimensions = corDebugArrayValue.GetDimensions(corDebugArrayValue.Rank);
		var value = $"{elementTypeName}[{string.Join(", ", dimensions)}]{remainingArraySuffix}";
		return new(typeName, value, CorDebugValueFormatKind.None, null);
	}

	public static CorDebugValueValueResult GetCorDebugBoxValue_Value_AsString(ICorDebugBoxValue corDebugBoxValue, bool escapeStringValue)
	{
		var unboxedValue = corDebugBoxValue.Object;
		var value = GetValueForCorDebugValue(unboxedValue, escapeStringValue);
		return value;
	}

	public static CorDebugValueValueResult GetCorDebugObjectValue_Value_AsString(ICorDebugObjectValue corDebugObjectValue, bool escapeStringValue)
	{
		// Each read of these is a call into ICorDebug that wraps a new object, so they are read once
		var corDebugClass = corDebugObjectValue.Class;
		var classToken = corDebugClass.Token;
		var exactType = corDebugObjectValue.ExactType;
		var metaDataImport = corDebugClass.Module.GetMetaDataInterface<IMetaDataImport>();
		// Only a value type can be an enum. ExactType.Base is null when ExactType is System.Object
		if (exactType.Type is CorElementType.VALUETYPE && exactType.Base is { } baseType && IsTypeDefNamed(baseType.Class, "System.Enum"))
		{
			var valueFieldDef = metaDataImport.FindField(classToken, "value__", 0, 0);
			var valueField = corDebugObjectValue.GetFieldValue(corDebugClass, valueFieldDef);
			var value = GetValueForCorDebugValue(valueField, escapeStringValue);

			var enumDisplayValue = GetEnumDisplayValue(metaDataImport, classToken, value.Value);
			return new(GetCorDebugTypeFriendlyName(exactType), enumDisplayValue, CorDebugValueFormatKind.None, null);
		}
		var typeName = GetCorDebugTypeFriendlyName(exactType);
		var hasDebuggerTypeProxyAttribute = metaDataImport.TryGetCustomAttributeByName(classToken, "System.Diagnostics.DebuggerTypeProxyAttribute", out var debuggerTypeProxyAttributePointer, out var debuggerTypeProxyAttributeSize) is Cor.S_OK;
		var hasDebuggerDisplayAttribute = TryGetInheritedDebuggerDisplayAttribute(exactType, out var debuggerDisplayAttributePointer, out var debuggerDisplayAttributeSize);

		var debugProxyTypeName = hasDebuggerTypeProxyAttribute ? GetCustomAttributeResultString(debuggerTypeProxyAttributePointer, debuggerTypeProxyAttributeSize) : null;
		if (IsTupleType(typeName))
		{
			return new(typeName, "", CorDebugValueFormatKind.Tuple, debugProxyTypeName);
		}
		if (typeName.StartsWith("<>f__AnonymousType", StringComparison.Ordinal))
		{
			return new(typeName, "", CorDebugValueFormatKind.AnonymousType, debugProxyTypeName);
		}
		if (hasDebuggerDisplayAttribute)
		{
			var (debuggerDisplayValue, debuggerDisplayName) = GetCustomAttributeCtorStringArgAndNamedArg(debuggerDisplayAttributePointer, debuggerDisplayAttributeSize, "Name");
			// I prefer how Rider handles this - instead of overriding the actual name of the variable, just prefix the value with the name
			if (debuggerDisplayName is not null) debuggerDisplayValue = $"{debuggerDisplayName} = {debuggerDisplayValue}";
			return new(typeName, debuggerDisplayValue, CorDebugValueFormatKind.DebuggerDisplay, debugProxyTypeName);
		}
		if (exactType.IsExceptionType())
		{
			return new(typeName, "", CorDebugValueFormatKind.ToString, debugProxyTypeName);
		}
		if (typeName == "decimal")
		{
			// This technically isn't necessary - System.Decimal overrides ToString, which we call below. This might technically be faster? This is how it is implemented in netcoredbg, but they don't handle overridden ToString's
			var decimalString = GetDecimalValueString(corDebugObjectValue);
			return new(typeName, decimalString, CorDebugValueFormatKind.None, null);
		}
		if (TypeOverridesToString(exactType))
		{
			return new(typeName, "", CorDebugValueFormatKind.ToString, debugProxyTypeName);
		}

		return new(typeName, $"{{{typeName}}}", CorDebugValueFormatKind.None, debugProxyTypeName);
	}

	private static bool IsTypeDefNamed(ICorDebugClass corDebugClass, string name)
	{
		return corDebugClass.Module.GetMetaDataInterface<IMetaDataImport>().GetTypeDefProps(corDebugClass.Token).szTypeDef == name;
	}

	private static bool IsPrimitiveElementType(CorElementType elementType) => elementType is CorElementType.BOOLEAN or CorElementType.CHAR
		or CorElementType.I1 or CorElementType.U1 or CorElementType.I2 or CorElementType.U2 or CorElementType.I4 or CorElementType.U4
		or CorElementType.I8 or CorElementType.U8 or CorElementType.R4 or CorElementType.R8 or CorElementType.I or CorElementType.U;

	/// DebuggerDisplayAttribute is Inherited = true, so the nearest one on <paramref name="corDebugType"/> or its base types applies
	private static bool TryGetInheritedDebuggerDisplayAttribute(ICorDebugType corDebugType, out IntPtr attributePointer, out uint attributeSize)
	{
		for (var type = corDebugType; type is not null; type = type.Base)
		{
			var metaDataImport = type.Class.Module.GetMetaDataInterface<IMetaDataImport>();
			if (metaDataImport.TryGetCustomAttributeByName(type.Class.Token, "System.Diagnostics.DebuggerDisplayAttribute", out attributePointer, out attributeSize) is Cor.S_OK) return true;
		}
		attributePointer = IntPtr.Zero;
		attributeSize = 0;
		return false;
	}

	/// Returns true if <paramref name="corDebugType"/> or any of its base types (up to but not
	/// including System.Object / System.ValueType) declares a no-arg "ToString" method directly on itself.
	private static bool TypeOverridesToString(ICorDebugType corDebugType)
	{
		var type = corDebugType;
		while (type is not null)
		{
			var cls = type.Class;
			var module = cls.Module;
			var metaDataImport = module.GetMetaDataInterface<IMetaDataImport>();
			var typeName = metaDataImport.GetTypeDefProps(cls.Token).szTypeDef;
			if (typeName is "System.Object" or "System.ValueType") return false;

			foreach (var methodToken in metaDataImport.EnumMethodsWithName(cls.Token, "ToString"))
			{
				var methodProps = metaDataImport.GetMethodProps(methodToken);
				var methodAttr = methodProps.pdwAttr;
				if (methodAttr.IsMdStatic() is false && methodAttr.IsMdVirtual() && methodAttr.IsMdNewSlot() is false && Marshal.ReadByte(methodProps.ppvSigBlob, 1) is var parameterCount && parameterCount is 0)
					return true;
			}
			type = type.Base;
		}
		return false;
	}

	private static ICorDebugValue? GetUnderlyingValueOrNullFromNullableStruct(ICorDebugObjectValue corDebugObjectValue)
	{
		var module = corDebugObjectValue.Class.Module;
		var metaDataImport = module.GetMetaDataInterface<IMetaDataImport>();
		var hasValueFieldDef = metaDataImport.FindField(corDebugObjectValue.Class.Token, "hasValue", 0, 0);
		var valueFieldDef = metaDataImport.FindField(corDebugObjectValue.Class.Token, "value", 0, 0);

		var hasValueDebugObjectValue = corDebugObjectValue.GetFieldValue(corDebugObjectValue.Class, hasValueFieldDef);
		var hasValueValue = GetValueForCorDebugValue(hasValueDebugObjectValue, false);
		if (hasValueValue.Value is "false") return null;
		var valueValue = corDebugObjectValue.GetFieldValue(corDebugObjectValue.Class, valueFieldDef);
		return valueValue;
	}

	internal static bool TryGetNullableUnderlyingValue(ICorDebugValue corDebugValue, out string nullableTypeName, out ICorDebugValue? underlyingValue)
	{
		nullableTypeName = "";
		underlyingValue = null;
		// A primitive or a string is never a Nullable<T>, and checking saves unwrapping them. A reference may be, though, as a func eval
		// returns a Nullable<T> in a handle whose element type is CLASS
		var elementType = corDebugValue.Type;
		if (IsPrimitiveElementType(elementType) || elementType is CorElementType.STRING) return false;
		if (corDebugValue.UnwrapDebugValue() is not ICorDebugObjectValue objectValue) return false;

		var metadata = objectValue.Class.Module.GetMetaDataInterface<IMetaDataImport>();
		if (metadata.GetTypeDefProps(objectValue.Class.Token).szTypeDef is not "System.Nullable`1") return false;

		nullableTypeName = GetCorDebugTypeFriendlyName(objectValue.ExactType);
		underlyingValue = GetUnderlyingValueOrNullFromNullableStruct(objectValue);
		return true;
	}

	private readonly record struct ResolvedCorDebugValue(ICorDebugValue? Value, string? FriendlyTypeNameOverride);

	private static ResolvedCorDebugValue ResolveCorDebugValue(ICorDebugValue corDebugValue)
	{
		return TryGetNullableUnderlyingValue(corDebugValue, out var nullableTypeName, out var underlyingValue)
			? new(underlyingValue, nullableTypeName)
			: new(corDebugValue, null);
	}

	public static CorDebugValueValueResult GetCorDebugReferenceValue_Value_AsString(ICorDebugReferenceValue corDebugReferenceValue, bool escapeStringValue)
	{
		if (corDebugReferenceValue.IsNull)
		{
			// Get the type information even though the reference is null
			var typeName = GetCorDebugTypeFriendlyName(corDebugReferenceValue.ExactType);
			return new(typeName, "null", CorDebugValueFormatKind.None, null);
		}
		var referencedValue = corDebugReferenceValue.Dereference();
		var value = GetValueForCorDebugValue(referencedValue, escapeStringValue);
		return value;
	}

	internal static string GetCorDebugTypeFriendlyName(ICorDebugType corDebugType)
	{
		var primitiveName = GetFriendlyTypeName(corDebugType.Type);
		if (primitiveName is not null) return primitiveName;
		if (corDebugType.Type is CorElementType.SZARRAY)
		{
			var elementName = GetCorDebugTypeFriendlyName(corDebugType.FirstTypeParameter);
			return $"{elementName}[]";
		}
		if (corDebugType.Type is CorElementType.ARRAY)
		{
			var elementName = GetCorDebugTypeFriendlyName(corDebugType.FirstTypeParameter);
			return $"{elementName}[{new string(',', corDebugType.Rank - 1)}]";
		}
		var corDebugClass = corDebugType.Class;
		// The specific CorDebugType may have type parameters, but they could be for its enclosing type (e.g. a class defined inside a generic class)
		// So we get them here, and pass it into the recursive GetCorDebugTypeFriendlyNameInternal. Starting from the bottom (highest enclosing type), each level will consume the type parameters it needs, based on its arity, indicated in the name (`1, `2, etc.)
		// e.g. for MyClassContainingAnotherClass<string, int>.MyNestedClass<long, float>, type parameters contains [string, int, long, float]
		var typeParameters = corDebugType.TypeParameters.ToList();
		var name = GetCorDebugTypeFriendlyNameInternal(corDebugClass, typeParameters);
		return name;
	}

	private static string GetCorDebugTypeFriendlyNameInternal(ICorDebugClass corDebugClass, List<ICorDebugType> typeParameterTypes)
	{
		var module = corDebugClass.Module;
		var token = corDebugClass.Token;
		var metadataImport = module.GetMetaDataInterface<IMetaDataImport>();
		var typeDefProps = metadataImport.GetTypeDefProps(token);
		var typeName = typeDefProps.szTypeDef;
		var isNested = typeDefProps.pdwTypeDefFlags.IsTdNested();

		string? parentTypeName = null;
		if (isNested)
		{
			var parentTypeDef = metadataImport.GetNestedClassProps(token);
			var parentTypeCorDebugClass = module.GetClassFromToken(parentTypeDef);
			parentTypeName = GetCorDebugTypeFriendlyNameInternal(parentTypeCorDebugClass, typeParameterTypes);
		}

		// This will be first reached by the outermost type
		// The below will consume type parameters it requires based on arity

		var backtickIndex = typeName.LastIndexOf('`');
		var typeHasTypeParameters = backtickIndex is not -1;
		if (typeHasTypeParameters)
		{
			var typeNameAsSpan = typeName.AsSpan();
			var aritySpan = typeNameAsSpan[(backtickIndex + 1)..];
			if (int.TryParse(aritySpan, out var arity) is false) throw new InvalidOperationException("Failed to parse generic type arity from type name");
			var typeParametersFriendlyNamesForType = typeParameterTypes.Take(arity).Select(GetCorDebugTypeFriendlyName).ToImmutableArray();
			typeParameterTypes.RemoveRange(0, arity);
			typeName = $"{typeName[..backtickIndex]}<{string.Join(", ", typeParametersFriendlyNamesForType)}>";
		}

		if (typeName.StartsWith("System.Nullable<")) // unwrap System.Nullable<int> to int?
		{
			var span = typeName.AsSpan();
			var openingIndex = span.IndexOf('<');
			var closingIndex = span.LastIndexOf('>');
			var underlyingType = span.Slice(openingIndex + 1, closingIndex - openingIndex - 1);
			typeName = $"{underlyingType}?";
		}

		var languageAlias = ClassNameToMaybeLanguageAlias(typeName);
		return isNested ? $"{parentTypeName}.{languageAlias}" : languageAlias;
	}

	private static string ClassNameToMaybeLanguageAlias(string className)
	{
		className = className switch
		{
			"System.String" => "string",
			"System.Object" => "object",
			"System.Decimal" => "decimal",

			// These will be hit in the case that a primitive is boxed, e.g. object myInt = 4;
			"System.Boolean" => "bool",
			"System.Byte" => "byte",
			"System.SByte" => "sbyte",
			"System.Char" => "char",
			"System.Int16" => "short",
			"System.UInt16" => "ushort",
			"System.Int32" => "int",
			"System.UInt32" => "uint",
			"System.Int64" => "long",
			"System.UInt64" => "ulong",
			"System.Single" => "float",
			"System.Double" => "double",
			"System.IntPtr" => "nint",
			"System.UIntPtr" => "nuint",

			_ => className
		};
		return className;
	}

	public static CorDebugValueValueResult GetCorDebugGenericValue_Value_AsString(ICorDebugGenericValue corDebugGenericValue)
	{
		IntPtr buffer = Marshal.AllocHGlobal(corDebugGenericValue.Size);
		try
		{
			corDebugGenericValue.GetValue(buffer);
			// Read the value from buffer based on the CorElementType
			// e.g., for int: Marshal.ReadInt32(buffer)
			var value = corDebugGenericValue.Type switch
			{
				CorElementType.VOID => "void",
				CorElementType.BOOLEAN => Marshal.ReadByte(buffer) != 0 ? "true" : "false",
				CorElementType.CHAR => (ushort)Marshal.ReadInt16(buffer) is var v ? $"{v} '{(char)v}'" : throw new UnreachableException(),
				CorElementType.I1 => ((sbyte)Marshal.ReadByte(buffer)).ToString(),
				CorElementType.I2 => Marshal.ReadInt16(buffer).ToString(),
				CorElementType.I4 => Marshal.ReadInt32(buffer).ToString(),
				CorElementType.I8 => Marshal.ReadInt64(buffer).ToString(),
				CorElementType.U1 => Marshal.ReadByte(buffer).ToString(),
				CorElementType.U2 => ((ushort)Marshal.ReadInt16(buffer)).ToString(),
				CorElementType.U4 => ((uint)Marshal.ReadInt32(buffer)).ToString(),
				CorElementType.U8 => ((ulong)Marshal.ReadInt64(buffer)).ToString(),
				// Apparently this will blow up on big-endian systems
				CorElementType.R4 => BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(buffer)), 0).ToString(),
				CorElementType.R8 => BitConverter.ToDouble(BitConverter.GetBytes(Marshal.ReadInt64(buffer)), 0).ToString(),
				// native integer
				CorElementType.I => IntPtr.Size is 4 ? Marshal.ReadInt32(buffer).ToString() : Marshal.ReadInt64(buffer).ToString(),
				CorElementType.U => IntPtr.Size is 4 ? ((uint)Marshal.ReadInt32(buffer)).ToString() : ((ulong)Marshal.ReadInt64(buffer)).ToString(),
				CorElementType.STRING => throw new ArgumentOutOfRangeException(), // Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer)) ?? "null",
				CorElementType.PTR => throw new ArgumentOutOfRangeException(), // $"0x{Marshal.ReadIntPtr(buffer).ToInt64():X}",
				CorElementType.BYREF => throw new ArgumentOutOfRangeException(), // $"0x{Marshal.ReadIntPtr(buffer).ToInt64():X}",
				CorElementType.VALUETYPE => throw new NotImplementedException(),
				CorElementType.CLASS => throw new NotImplementedException(),
				_ => throw new ArgumentOutOfRangeException()
			};
			var friendlyTypeName = GetFriendlyTypeName(corDebugGenericValue.Type) ?? throw new ArgumentOutOfRangeException();
			return new(friendlyTypeName, value, CorDebugValueFormatKind.None, null);
		}
		finally
		{
			Marshal.FreeHGlobal(buffer);
		}
	}

	private static object? GetLiteralValue(IntPtr ppValue, CorElementType elementType, int pcchValue)
	{
		if (ppValue == IntPtr.Zero) return elementType is CorElementType.STRING or CorElementType.CLASS or CorElementType.OBJECT or CorElementType.VOID ? null : throw new ArgumentNullException(nameof(ppValue));

		object? result = elementType switch
		{
			CorElementType.BOOLEAN => Marshal.ReadByte(ppValue) != 0,
			CorElementType.CHAR => (char)Marshal.ReadInt16(ppValue),
			CorElementType.I1 => (sbyte)Marshal.ReadByte(ppValue),
			CorElementType.I2 => Marshal.ReadInt16(ppValue),
			CorElementType.I4 => Marshal.ReadInt32(ppValue),
			CorElementType.I8 => Marshal.ReadInt64(ppValue),
			CorElementType.U1 => Marshal.ReadByte(ppValue),
			CorElementType.U2 => (ushort)Marshal.ReadInt16(ppValue),
			CorElementType.U4 => (uint)Marshal.ReadInt32(ppValue),
			CorElementType.U8 => (ulong)Marshal.ReadInt64(ppValue),
			CorElementType.R4 => BitConverter.Int32BitsToSingle(Marshal.ReadInt32(ppValue)),
			CorElementType.R8 => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(ppValue)),
			CorElementType.STRING => Marshal.PtrToStringUni(ppValue, pcchValue),
			CorElementType.CLASS => null,
			CorElementType.OBJECT => null,
			CorElementType.VOID => null,
			_ => throw new ArgumentOutOfRangeException(nameof(elementType), $"Unsupported literal type: {elementType}"),
		};
		return result;
	}

	private static string? GetFriendlyTypeName(CorElementType elementType)
	{
		return elementType switch
		{
			CorElementType.VOID => "void",
			CorElementType.BOOLEAN => "bool",
			CorElementType.CHAR => "char",
			CorElementType.I1 => "sbyte",
			CorElementType.U1 => "byte",
			CorElementType.I2 => "short",
			CorElementType.U2 => "ushort",
			CorElementType.I4 => "int",
			CorElementType.U4 => "uint",
			CorElementType.I8 => "long",
			CorElementType.U8 => "ulong",
			CorElementType.R4 => "float",
			CorElementType.R8 => "double",
			CorElementType.STRING => "string",
			CorElementType.OBJECT => "object", // Should we ever see this?
			CorElementType.I => "nint",
			CorElementType.U => "nuint",
			_ => null
		};
	}
}
