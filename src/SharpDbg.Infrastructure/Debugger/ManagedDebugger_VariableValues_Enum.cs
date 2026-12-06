using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.InteropServices;
using ICorDebugSharp;
using EntityHandle = System.Reflection.Metadata.EntityHandle;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	private static string GetEnumDisplayValue(IMetaDataImport metaDataImport, mdTypeDef enumTypeDef, string valueAsString)
	{
		var hasFlagsAttribute = metaDataImport.TryGetCustomAttributeByName(enumTypeDef, "System.FlagsAttribute", out _, out _) is Cor.S_OK;

		// Fast path: exact match
		var exact = GetEnumNameForValue(metaDataImport, enumTypeDef, valueAsString);
		if (exact is not null) return exact;

		if (hasFlagsAttribute is false) return valueAsString;

		return GetFlagsEnumValue(metaDataImport, enumTypeDef, valueAsString);
	}

	private static string? GetEnumNameForValue(IMetaDataImport metaDataImport, mdTypeDef enumTypeDef, string valueAsString)
	{
		var fields = metaDataImport.EnumFields(enumTypeDef);
		foreach (var field in fields)
		{
			const CorFieldAttr requiredAttributesForEnumOption = CorFieldAttr.fdPublic | CorFieldAttr.fdStatic | CorFieldAttr.fdLiteral | CorFieldAttr.fdHasDefault;
			var fieldProps = metaDataImport.GetFieldProps(field);
			if ((fieldProps.pdwAttr & requiredAttributesForEnumOption) != requiredAttributesForEnumOption) continue;
			var fieldValue = GetLiteralValue(fieldProps.ppValue, fieldProps.pdwCPlusTypeFlag, fieldProps.pcchValue);
			if (fieldValue?.ToString() == valueAsString)
			{
				return fieldProps.szField;
			}
		}
		return null;
	}

	private static string GetFlagsEnumValue(IMetaDataImport metaDataImport, mdTypeDef enumTypeDef, string valueAsString)
	{
		if (!TryParseEnumValue(valueAsString, out var enumValue))
			return valueAsString;

		// value -> name, ordered by value (ascending)
		var definedFlags = new SortedList<ulong, string>();

		foreach (var field in metaDataImport.EnumFields(enumTypeDef))
		{
			const CorFieldAttr requiredAttributesForEnumOption = CorFieldAttr.fdPublic | CorFieldAttr.fdStatic | CorFieldAttr.fdLiteral | CorFieldAttr.fdHasDefault;

			var fieldProps = metaDataImport.GetFieldProps(field);
			if ((fieldProps.pdwAttr & requiredAttributesForEnumOption) != requiredAttributesForEnumOption) continue;

			var fieldValueObj = GetLiteralValue(fieldProps.ppValue, fieldProps.pdwCPlusTypeFlag, fieldProps.pcchValue);
			if (!TryConvertEnumLiteralToUInt64(fieldValueObj, out var fieldValue)) continue;

			// Zero flag is excluded from OR expressions
			if (fieldValue is 0) continue;

			definedFlags.TryAdd(fieldValue, fieldProps.szField);
		}

		ulong remaining = enumValue;
		var matchedFlags = new List<string>();

		// Decompose in descending value order so composite flags are matched before individual bits
		for (var i = definedFlags.Count - 1; i >= 0; i--)
		{
			var fieldValue = definedFlags.Keys[i];
			if ((fieldValue & remaining) == fieldValue)
			{
				matchedFlags.Add(definedFlags.Values[i]);
				remaining &= ~fieldValue;
				if (remaining == 0) break;
			}
		}

		// Only return flags if we fully decomposed the value
		if (matchedFlags.Count > 0 && remaining == 0)
		{
			matchedFlags.Reverse();
			return string.Join(" | ", matchedFlags);
		}

		// Fallback: numeric value
		return valueAsString;
	}

	private static bool TryParseEnumValue(string valueAsString, out ulong value)
	{
		if (ulong.TryParse(valueAsString, out value))
			return true;

		if (long.TryParse(valueAsString, out var signedValue))
		{
			value = unchecked((ulong)signedValue);
			return true;
		}

		return false;
	}

	private static bool TryConvertEnumLiteralToUInt64(object? fieldValueObj, out ulong value)
	{
		switch (fieldValueObj)
		{
			case sbyte v:
				value = unchecked((ulong)v);
				return true;
			case byte v:
				value = v;
				return true;
			case short v:
				value = unchecked((ulong)v);
				return true;
			case ushort v:
				value = v;
				return true;
			case int v:
				value = unchecked((ulong)v);
				return true;
			case uint v:
				value = v;
				return true;
			case long v:
				value = unchecked((ulong)v);
				return true;
			case ulong v:
				value = v;
				return true;
			case char v:
				value = v;
				return true;
			case bool v:
				value = v ? 1UL : 0UL;
				return true;
			default:
				value = 0;
				return false;
		}
	}

	// All of the below is for const fields
	private static bool TryGetEnumDisplayValue((string FriendlyName, ModuleInfo Module, EntityHandle Handle) fieldType, string value, out string displayValue)
	{
		displayValue = value;
		if (fieldType.Handle.IsNil) return false;

		var metadataImport = fieldType.Module.Module.GetMetaDataInterface<IMetaDataImport>();
		IMetaDataImport enumMetadataImport;
		mdTypeDef enumTypeDef;
		if (fieldType.Handle.Kind is HandleKind.TypeDefinition)
		{
			enumMetadataImport = metadataImport;
			enumTypeDef = (mdTypeDef)MetadataTokens.GetToken(fieldType.Handle);
		}
		else if (fieldType.Handle.Kind is HandleKind.TypeReference)
		{
			var iid = Cor.IID_IMetaDataImport;
			var hr = metadataImport.TryResolveTypeRef((mdTypeRef)MetadataTokens.GetToken(fieldType.Handle), ref iid, out var resolvedScope, out enumTypeDef);
			if (hr < 0 || resolvedScope is not IMetaDataImport resolvedMetadataImport) return false;
			enumMetadataImport = resolvedMetadataImport;
		}
		else
		{
			return false;
		}

		if (IsEnumType(enumMetadataImport, enumTypeDef) is false) return false;
		displayValue = GetEnumDisplayValue(enumMetadataImport, enumTypeDef, value);
		return true;
	}

	private static bool IsEnumType(IMetaDataImport metadataImport, mdTypeDef typeDef)
	{
		var baseType = metadataImport.GetTypeDefProps(typeDef).ptkExtends;
		var baseTypeName = MetadataTokens.Handle(baseType).Kind switch
		{
			HandleKind.TypeDefinition => metadataImport.GetTypeDefProps((mdTypeDef)(int)baseType).szTypeDef,
			HandleKind.TypeReference => metadataImport.GetTypeRefProps((mdTypeRef)(int)baseType).szName,
			_ => null
		};
		return baseTypeName is "System.Enum";
	}

	private sealed class FieldTypeHandleProvider : ISignatureTypeProvider<EntityHandle, object?>
	{
		public static FieldTypeHandleProvider Instance { get; } = new();
		public EntityHandle GetArrayType(EntityHandle elementType, ArrayShape shape) => default;
		public EntityHandle GetByReferenceType(EntityHandle elementType) => elementType;
		public EntityHandle GetFunctionPointerType(MethodSignature<EntityHandle> signature) => default;
		public EntityHandle GetGenericInstantiation(EntityHandle genericType, ImmutableArray<EntityHandle> typeArguments) => genericType;
		public EntityHandle GetGenericMethodParameter(object? genericContext, int index) => default;
		public EntityHandle GetGenericTypeParameter(object? genericContext, int index) => default;
		public EntityHandle GetModifiedType(EntityHandle modifier, EntityHandle unmodifiedType, bool isRequired) => unmodifiedType;
		public EntityHandle GetPinnedType(EntityHandle elementType) => elementType;
		public EntityHandle GetPointerType(EntityHandle elementType) => default;
		public EntityHandle GetPrimitiveType(PrimitiveTypeCode typeCode) => default;
		public EntityHandle GetSZArrayType(EntityHandle elementType) => default;
		public EntityHandle GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => handle;
		public EntityHandle GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => handle;
		public EntityHandle GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
			reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
	}
}
