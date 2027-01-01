using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.InteropServices;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator.Cil;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Hot Reload: after an update, the debuggee's <c>[assembly: MetadataUpdateHandler(typeof(T))]</c> types are told, as
/// <c>dotnet watch</c>'s agent tells them: every <c>static void ClearCache(Type[]? updatedTypes)</c>, then every
/// <c>static void UpdateApplication(Type[]? updatedTypes)</c>, the handlers of an assembly's dependencies before its own. This is how
/// ASP.NET Core clears its caches and Blazor renders again, and how the runtime and System.Text.Json clear their reflection caches.
/// </summary>
/// <remarks>
/// The handlers run by func-eval, which needs a thread stopped where it can run code. A debuggee stopped at a breakpoint, a step or an
/// exception has one, so they run at once. Otherwise they run the next time the debuggee's thread pool or timers run code
/// (a breakpoint at the start of <c>ThreadPoolWorkQueue.Dispatch</c> and <c>TimerQueue.FireNextTimers</c>, which is not reported):
/// a web app runs timers every second. An app that runs neither, e.g. a console app that only sleeps, runs its handlers once it does.
/// </remarks>
public partial class ManagedDebugger
{
	private const string MetadataUpdateHandlerAttributeName = "System.Reflection.Metadata.MetadataUpdateHandlerAttribute";

	// The updated types of the updates whose handlers have not run yet, per module
	private readonly List<(ModuleInfo Module, IReadOnlyList<int> UpdatedTypes)> _pendingMetadataUpdates = [];
	// Breakpoints that give the handlers a thread to run on, while they are pending
	private readonly List<ICorDebugFunctionBreakpoint> _metadataUpdateHandlerTriggers = [];

	/// <summary>
	/// Runs the debuggee's metadata update handlers for updates just applied, at once if the debuggee is stopped on a thread that can run
	/// them, else at the next chance
	/// </summary>
	public async Task InvokeMetadataUpdateHandlersAsync(IReadOnlyList<(Guid ModuleId, IReadOnlyList<int> UpdatedTypes)> updates)
	{
		foreach (var (moduleId, updatedTypes) in updates)
		{
			if (_modules.Values.FirstOrDefault(module => module.MetadataReader.Mvid == moduleId) is { } module) _pendingMetadataUpdates.Add((module, updatedTypes));
		}
		if (_pendingMetadataUpdates.Count is 0) return;
		try
		{
			if (_run is RunState.Stopped { ThreadId: var threadId } && TryGetThread(threadId) is { } thread && await TryRunPendingMetadataUpdateHandlers(thread)) return;
			ArmMetadataUpdateHandlerTriggers();
		}
		catch (Exception ex)
		{
			// The update is applied: the handlers not running does not fail it
			OnImportantOutput?.Invoke($"Hot Reload: the metadata update handlers could not run: {ex.Message}\n");
			CompleteMetadataUpdates();
		}
	}

	/// <summary>A breakpoint that is there only to run pending metadata update handlers: runs them, and the debuggee goes on</summary>
	private async Task<bool> TryHandleMetadataUpdateHandlerTrigger(ICorDebugThread thread, ICorDebugFunctionBreakpoint breakpoint)
	{
		if (_metadataUpdateHandlerTriggers.Contains(breakpoint) is false) return false;
		await TryRunPendingMetadataUpdateHandlers(thread);
		ContinueWithVariableClear();
		return true;
	}

	/// <summary>
	/// Runs the pending handlers on <paramref name="thread"/>. False, with the handlers still pending, when the thread cannot run code
	/// where it is stopped, e.g. in native code
	/// </summary>
	private async Task<bool> TryRunPendingMetadataUpdateHandlers(ICorDebugThread thread)
	{
		if (_pendingMetadataUpdates.Count is 0) return true;
		var handlers = FindMetadataUpdateHandlers();
		if (handlers.Count is 0)
		{
			CompleteMetadataUpdates();
			return true;
		}

		// The Type objects and the array are kept alive across the evaluations in strong handles, released once the handlers ran
		var handles = new List<ICorDebugHandleValue>();
		try
		{
			return await TryRunMetadataUpdateHandlers(thread, handlers, handles);
		}
		finally
		{
			foreach (var handle in handles) handle.TryDispose();
		}
	}

	private async Task<bool> TryRunMetadataUpdateHandlers(ICorDebugThread thread, List<(string Name, ICorDebugFunction Function)> handlers, List<ICorDebugHandleValue> handles)
	{
		ICorDebugValue updatedTypes;
		try
		{
			updatedTypes = await CreateUpdatedTypesArray(thread, handles) ?? thread.CreateEval().CreateValue(CorElementType.CLASS, null);
		}
		catch (COMException ex) when (CannotEvaluateHere(ex))
		{
			_logger?.Invoke($"Metadata update handlers cannot run on thread {thread.Id} where it is stopped (0x{ex.HResult:X8}): they run at the next chance");
			return false;
		}

		var ran = 0;
		foreach (var (name, function) in handlers)
		{
			try
			{
				await thread.CreateEval().CallParameterizedFunctionAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, function, 0, null, 1, [updatedTypes], throwOnException: true);
				_logger?.Invoke($"Ran the metadata update handler {name}");
				ran++;
			}
			catch (COMException ex) when (ran is 0 && CannotEvaluateHere(ex))
			{
				_logger?.Invoke($"Metadata update handlers cannot run on thread {thread.Id} where it is stopped (0x{ex.HResult:X8}): they run at the next chance");
				return false;
			}
			catch (Exception ex)
			{
				// As dotnet watch: a failing handler is reported, and the others still run
				ran++;
				OnImportantOutput?.Invoke($"Hot Reload: the metadata update handler {name} failed: {ex.Message}\n");
			}
		}
		CompleteMetadataUpdates();
		return true;
	}

	// The thread is stopped where the runtime cannot start a func-eval: at a GC-unsafe point, in a prolog, in native or optimized code
	private static bool CannotEvaluateHere(COMException ex) => (uint)ex.HResult is 0x80131C23 or 0x80131C24 or 0x80131C25 or 0x80131C26 or 0x80131313 or 0x80131C22;

	private void CompleteMetadataUpdates()
	{
		_pendingMetadataUpdates.Clear();
		foreach (var trigger in _metadataUpdateHandlerTriggers) trigger.TryActivate(false);
		_metadataUpdateHandlerTriggers.Clear();
	}

	private void ArmMetadataUpdateHandlerTriggers()
	{
		if (_metadataUpdateHandlerTriggers.Count > 0 || CorProcess is not { } process) return;
		// Breakpoints are set with the debuggee stopped
		var running = _run is RunState.Running;
		if (running) process.Stop(0);
		try
		{
			SetMetadataUpdateHandlerTriggers();
		}
		finally
		{
			if (running) process.Continue(false);
		}
	}

	private void SetMetadataUpdateHandlerTriggers()
	{
		if (_modules.Values.FirstOrDefault(module => module.ModuleName is "System.Private.CoreLib.dll") is not { } coreLib) return;
		foreach (var (typeName, methodName) in (ReadOnlySpan<(string, string)>)[("System.Threading.ThreadPoolWorkQueue", "Dispatch"), ("System.Threading.TimerQueue", "FireNextTimers")])
		{
			if (FindMethods(coreLib.MetadataReader.PeMetadataReader, typeName, methodName).FirstOrDefault() is not { IsNil: false } method)
			{
				_logger?.Invoke($"No method {typeName}.{methodName} in {coreLib.ModuleName}");
				continue;
			}
			var function = coreLib.Module.GetFunctionFromToken(MetadataTokens.GetToken(method));
			var hr = function.TryCreateBreakpoint(out var breakpoint);
			if (hr is not Cor.S_OK || breakpoint is null)
			{
				_logger?.Invoke($"No breakpoint in {typeName}.{methodName}: 0x{(int)hr:X8}");
				continue;
			}
			breakpoint.Activate(true);
			_metadataUpdateHandlerTriggers.Add(breakpoint);
		}
		_logger?.Invoke($"Metadata update handlers run when the thread pool or timers run code next ({_metadataUpdateHandlerTriggers.Count} breakpoints)");
	}

	/// <summary>
	/// The handler methods, all ClearCache methods first, then all UpdateApplication methods, each in the order of the assemblies sorted
	/// so a dependency comes before the assemblies that depend on it
	/// </summary>
	private List<(string Name, ICorDebugFunction Function)> FindMetadataUpdateHandlers()
	{
		var handlerTypes = new List<(ModuleInfo Module, TypeDefinitionHandle Type)>();
		foreach (var module in SortByDependencies([.. _modules.Values.Where(module => module.MetadataReader.PeMetadataReader.IsAssembly)]))
		{
			var reader = module.MetadataReader.PeMetadataReader;
			foreach (var attributeHandle in reader.GetAssemblyDefinition().GetCustomAttributes())
			{
				var attribute = reader.GetCustomAttribute(attributeHandle);
				if (ModuleMetadataReader.GetAttributeTypeFullName(reader, attribute) != MetadataUpdateHandlerAttributeName) continue;
				// The typeof argument is serialized as the type's name, with the assembly's when the type is in another assembly
				var value = reader.GetBlobReader(attribute.Value);
				if (value.ReadUInt16() is not 1 || value.ReadSerializedString() is not { } serializedName) continue;
				var separator = serializedName.IndexOf(',');
				var typeName = separator < 0 ? serializedName : serializedName[..separator].Trim();
				var assemblyName = separator < 0 ? null : serializedName[(separator + 1)..].Split(',')[0].Trim();
				var typeModule = assemblyName is null ? module : _modules.Values.FirstOrDefault(candidate => GetAssemblyName(candidate) == assemblyName);
				if (typeModule is not null && FindType(typeModule.MetadataReader.PeMetadataReader, typeName) is { IsNil: false } type) handlerTypes.Add((typeModule, type));
				else _logger?.Invoke($"The metadata update handler type {serializedName} of {module.ModuleName} is not loaded");
			}
		}

		var result = new List<(string Name, ICorDebugFunction Function)>();
		foreach (var methodName in (ReadOnlySpan<string>)["ClearCache", "UpdateApplication"])
		{
			foreach (var (module, type) in handlerTypes)
			{
				var reader = module.MetadataReader.PeMetadataReader;
				foreach (var methodHandle in reader.GetTypeDefinition(type).GetMethods())
				{
					var method = reader.GetMethodDefinition(methodHandle);
					if (reader.GetString(method.Name) != methodName || (method.Attributes & System.Reflection.MethodAttributes.Static) is 0) continue;
					var signature = method.DecodeSignature(EvaluationMetadataResolver.SignatureNameProvider.Instance, null);
					if (signature.ParameterTypes is not ["System.Type[]"]) continue;
					result.Add(($"{GetTypeName(reader, type)}.{methodName}", module.Module.GetFunctionFromToken(MetadataTokens.GetToken(methodHandle))));
				}
			}
		}
		return result;
	}

	/// <summary>
	/// A <c>Type[]</c> of the updated types, in a strong handle, or null when there are none or the runtime cannot find them
	/// </summary>
	private async Task<ICorDebugValue?> CreateUpdatedTypesArray(ICorDebugThread thread, List<ICorDebugHandleValue> handles)
	{
		var typeNames = _pendingMetadataUpdates
			.SelectMany(update => update.UpdatedTypes.Select(token => GetAssemblyQualifiedTypeName(update.Module, token)))
			.OfType<string>().Distinct().ToList();
		if (typeNames.Count is 0) return null;
		if (_modules.Values.FirstOrDefault(module => module.ModuleName is "System.Private.CoreLib.dll") is not { } coreLib) return null;
		var coreLibReader = coreLib.MetadataReader.PeMetadataReader;
		if (FindType(coreLibReader, "System.Type") is not { IsNil: false } typeType) return null;
		var getType = FindMethods(coreLibReader, "System.Type", "GetType")
			.FirstOrDefault(handle => coreLibReader.GetMethodDefinition(handle).DecodeSignature(EvaluationMetadataResolver.SignatureNameProvider.Instance, null).ParameterTypes is ["String"]);
		if (getType.IsNil) return null;
		var getTypeFunction = coreLib.Module.GetFunctionFromToken(MetadataTokens.GetToken(getType));

		var types = new List<ICorDebugValue>();
		foreach (var typeName in typeNames)
		{
			var name = await thread.CreateEval().NewStringAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, typeName, throwOnException: true);
			var type = await thread.CreateEval().CallParameterizedFunctionAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, getTypeFunction, 0, null, 1, [name], throwOnException: true);
			if (type is ICorDebugReferenceValue { IsNull: false } && type.UnwrapDebugValue() is ICorDebugHeapValue2 heapValue)
			{
				var handle = heapValue.CreateHandle(CorDebugHandleType.HANDLE_STRONG);
				handles.Add(handle);
				types.Add(handle);
			}
		}
		if (types.Count is 0) return null;

		var elementType = coreLib.Module.GetClassFromToken((mdTypeDef)MetadataTokens.GetToken(typeType)) is ICorDebugClass2 typeClass
			&& typeClass.TryGetParameterizedType(CorElementType.CLASS, 0, [], out var parameterizedType) is Cor.S_OK ? parameterizedType : null;
		if (elementType is null) return null;
		var arrayReference = await thread.CreateEval().NewParameterizedArrayAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, elementType, (uint)types.Count, throwOnException: true);
		if (arrayReference?.UnwrapDebugValue() is not ICorDebugHeapValue2 arrayHeapValue) return null;
		var array = arrayHeapValue.CreateHandle(CorDebugHandleType.HANDLE_STRONG);
		handles.Add(array);
		if (array.UnwrapDebugValue() is not ICorDebugArrayValue arrayValue) return null;
		for (var index = 0; index < types.Count; index++)
		{
			var hr = ((ICorDebugReferenceValue)arrayValue.GetElementAtPosition(index)).TrySetValue(((ICorDebugReferenceValue)types[index]).Value);
			if (hr is not Cor.S_OK) return null;
		}
		return array;
	}

	/// <summary>
	/// The type's name for <c>Type.GetType</c>. From the runtime's copy of the module's metadata, which has the types an update added
	/// </summary>
	private static string? GetAssemblyQualifiedTypeName(ModuleInfo module, int typeToken)
	{
		try
		{
			var metadataImport = module.Module.GetMetaDataInterface<IMetaDataImport>();
			var token = (mdTypeDef)typeToken;
			var name = metadataImport.GetTypeDefProps(token).szTypeDef;
			while (metadataImport.TryGetNestedClassProps(token, out var enclosing) is Cor.S_OK && enclosing != default)
			{
				token = enclosing;
				name = $"{metadataImport.GetTypeDefProps(token).szTypeDef}+{name}";
			}
			return GetAssemblyName(module) is { } assemblyName ? $"{name}, {assemblyName}" : name;
		}
		catch (COMException)
		{
			return null;
		}
	}

	private static string? GetAssemblyName(ModuleInfo module)
	{
		var reader = module.MetadataReader.PeMetadataReader;
		return reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : null;
	}

	/// <summary>The modules, each after the modules it references</summary>
	private static List<ModuleInfo> SortByDependencies(List<ModuleInfo> modules)
	{
		var byName = new Dictionary<string, ModuleInfo>(StringComparer.OrdinalIgnoreCase);
		foreach (var module in modules) if (GetAssemblyName(module) is { } name) byName.TryAdd(name, module);
		var sorted = new List<ModuleInfo>(modules.Count);
		var visited = new HashSet<ModuleInfo>();
		foreach (var module in modules) Visit(module);
		return sorted;

		void Visit(ModuleInfo module)
		{
			if (visited.Add(module) is false) return;
			var reader = module.MetadataReader.PeMetadataReader;
			foreach (var referenceHandle in reader.AssemblyReferences)
			{
				if (byName.TryGetValue(reader.GetString(reader.GetAssemblyReference(referenceHandle).Name), out var dependency)) Visit(dependency);
			}
			sorted.Add(module);
		}
	}

	private static TypeDefinitionHandle FindType(MetadataReader reader, string fullName)
	{
		foreach (var handle in reader.TypeDefinitions)
		{
			if (GetTypeName(reader, handle) == fullName) return handle;
		}
		return default;
	}

	private static IEnumerable<MethodDefinitionHandle> FindMethods(MetadataReader reader, string typeName, string methodName)
	{
		if (FindType(reader, typeName) is not { IsNil: false } type) return [];
		return reader.GetTypeDefinition(type).GetMethods().Where(handle => reader.GetString(reader.GetMethodDefinition(handle).Name) == methodName);
	}

	// As reflection names it: nested types after a '+'
	private static string GetTypeName(MetadataReader reader, TypeDefinitionHandle handle)
	{
		var type = reader.GetTypeDefinition(handle);
		var name = reader.GetString(type.Name);
		var declaringType = type.GetDeclaringType();
		if (declaringType.IsNil is false) return $"{GetTypeName(reader, declaringType)}+{name}";
		var @namespace = reader.GetString(type.Namespace);
		return string.IsNullOrEmpty(@namespace) ? name : $"{@namespace}.{name}";
	}
}
