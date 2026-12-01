using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	private enum MethodNameStyle
	{
		/// <summary>'Module.dll!Namespace.Type.Method&lt;T&gt;(ParamType paramName, ...)'</summary>
		StackFrame,
		/// <summary>'Namespace.Type.Method&lt;T&gt;', for a logpoint's $FUNCTION</summary>
		Qualified,
		/// <summary>'ReturnType Namespace.Type.Method&lt;T&gt;(ParamType paramName, ...)', for a logpoint's $CALLER</summary>
		Signature
	}

	/// <summary>'Module.dll!Namespace.Type.Method&lt;T&gt;(ParamType paramName, ...)'.</summary>
	private static string GetMethodFormattedName(ModuleInfo moduleInfo, int methodToken, IReadOnlyList<ICorDebugType> typeAndMethodTypeArguments) =>
		GetMethodFormattedName(moduleInfo, methodToken, typeAndMethodTypeArguments, MethodNameStyle.StackFrame);

	/// <param name="typeAndMethodTypeArguments">Null for the generic parameters' own names</param>
	private static string GetMethodFormattedName(ModuleInfo moduleInfo, int methodToken, IReadOnlyList<ICorDebugType>? typeAndMethodTypeArguments, MethodNameStyle style)
	{
		try
		{
			var module = moduleInfo.Module;
			var reader = moduleInfo.MetadataReader.PeMetadataReader;
			var methodDefinition = reader.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.Handle(methodToken));
			var declaringTypeHandle = methodDefinition.GetDeclaringType();
			var typeArgumentCount = reader.GetTypeDefinition(declaringTypeHandle).GetGenericParameters().Count;
			var methodArgumentCount = methodDefinition.GetGenericParameters().Count;
			if (typeAndMethodTypeArguments is not null && typeAndMethodTypeArguments.Count < typeArgumentCount + methodArgumentCount)
			{
				throw new InvalidOperationException("The frame did not provide all generic type arguments.");
			}
			var typeArgumentNames = typeAndMethodTypeArguments is null
				? GetGenericParameterNames(reader, reader.GetTypeDefinition(declaringTypeHandle).GetGenericParameters())
				: typeAndMethodTypeArguments.Take(typeArgumentCount).Select(GetCorDebugTypeFriendlyName).ToList();
			var methodArgumentNames = typeAndMethodTypeArguments is null
				? GetGenericParameterNames(reader, methodDefinition.GetGenericParameters())
				: typeAndMethodTypeArguments.Skip(typeArgumentCount).Take(methodArgumentCount).Select(GetCorDebugTypeFriendlyName).ToList();

			var genericContext = new FrameDisplayGenericContext(typeArgumentNames, methodArgumentNames);
			var className = GetFormattedTypeName(reader, declaringTypeHandle, typeArgumentNames);
			var methodName = reader.GetString(methodDefinition.Name);
			if (methodArgumentNames.Count > 0) methodName += $"<{string.Join(", ", methodArgumentNames)}>";
			if (style is MethodNameStyle.Qualified) return $"{className}.{methodName}";
			var signature = methodDefinition.DecodeSignature(FrameDisplaySignatureTypeProvider.Instance, genericContext);
			var parameters = GetFormattedParameters(reader, methodDefinition, signature);
			return style is MethodNameStyle.Signature
				? $"{signature.ReturnType} {className}.{methodName}({parameters})"
				: $"{Path.GetFileName(module.Name)}!{className}.{methodName}({parameters})";
		}
		catch
		{
			return "Unknown";
		}
	}

	private static List<string> GetGenericParameterNames(MetadataReader reader, GenericParameterHandleCollection parameters) =>
		parameters.Select(handle => reader.GetString(reader.GetGenericParameter(handle).Name)).ToList();

	private static string GetFormattedParameters(MetadataReader reader, MethodDefinition methodDefinition, MethodSignature<string> signature)
	{
		var parameterTypes = signature.ParameterTypes;
		var parameterNames = methodDefinition.GetParameters()
			.Select(reader.GetParameter)
			.Where(parameter => parameter.SequenceNumber > 0)
			.ToDictionary(parameter => parameter.SequenceNumber, parameter => reader.GetString(parameter.Name));
		return string.Join(", ", parameterTypes.Select((type, index) =>
			parameterNames.TryGetValue(index + 1, out var name) && name.Length > 0 ? $"{type} {name}" : type));
	}

	private static string GetFormattedTypeName(MetadataReader reader, TypeDefinitionHandle handle, IReadOnlyList<string> typeArguments)
	{
		var argumentIndex = 0;
		return GetFormattedTypeName(reader, handle, typeArguments, ref argumentIndex);
	}

	private static string GetFormattedTypeName(MetadataReader reader, TypeDefinitionHandle handle, IReadOnlyList<string> typeArguments, ref int argumentIndex)
	{
		var type = reader.GetTypeDefinition(handle);
		var declaringType = type.GetDeclaringType();
		var prefix = declaringType.IsNil
			? reader.GetString(type.Namespace)
			: GetFormattedTypeName(reader, declaringType, typeArguments, ref argumentIndex);
		var name = reader.GetString(type.Name);
		var arityIndex = name.LastIndexOf('`');
		if (arityIndex >= 0 && int.TryParse(name.AsSpan(arityIndex + 1), out var arity))
		{
			name = $"{name[..arityIndex]}<{string.Join(", ", typeArguments.Skip(argumentIndex).Take(arity))}>";
			argumentIndex += arity;
		}
		return string.IsNullOrEmpty(prefix) ? name : $"{prefix}.{name}";
	}
}
