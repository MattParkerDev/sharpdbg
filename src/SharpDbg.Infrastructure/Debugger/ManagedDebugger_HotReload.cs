using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Breakpoints;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// One module's Edit and Continue / Hot Reload update: the deltas a compiler emitted (Roslyn's EnC service, as used by
/// <c>dotnet watch</c> and Visual Studio) for a module the debuggee has loaded
/// </summary>
/// <param name="ModuleId">The MVID of the module as built (the baseline), which does not change with updates</param>
/// <param name="MetadataDelta">The metadata delta (ECMA-335 EnC delta tables)</param>
/// <param name="IlDelta">The IL delta</param>
/// <param name="PdbDelta">The portable PDB delta, or empty</param>
/// <param name="SequencePoints">The lines the update moved in methods it did not compile again, per document</param>
public sealed record ManagedModuleUpdate(Guid ModuleId, byte[] MetadataDelta, byte[] IlDelta, byte[] PdbDelta, IReadOnlyList<SequencePointUpdates> SequencePoints);

public partial class ManagedDebugger
{
	/// <summary>
	/// Applies Edit and Continue / Hot Reload deltas to loaded modules. The next call of an updated method runs its new code;
	/// a call of it that is on a stack keeps running its old code until it returns
	/// </summary>
	/// <remarks>
	/// The source locations of frames and steps come from the PDB of the method version they run, and the breakpoints in an updated module
	/// are bound again, to the newest version of their methods, at the lines the update moved them to.
	/// </remarks>
	/// <remarks>
	/// The runtime accepts updates only for modules it loaded with <c>DOTNET_MODIFIABLE_ASSEMBLIES=debug</c> set, from a Debug build.
	/// <c>ICorDebugModule2::ApplyChanges</c> needs the debuggee stopped: when it runs it is stopped for the update and continued.
	/// </remarks>
	public void ApplyModuleUpdates(IReadOnlyList<ManagedModuleUpdate> updates)
	{
		if (CorProcess is not { } process) throw new InvalidOperationException("There is no process to update");
		if (_run is RunState.Evaluating) throw new InvalidOperationException("Changes cannot be applied while an evaluation runs");

		var targets = updates.Select(update =>
		{
			var module = _modules.Values.FirstOrDefault(m => m.MetadataReader.Mvid == update.ModuleId)
				?? throw new InvalidOperationException($"No loaded module has the MVID {update.ModuleId}");
			return (update, module);
		}).ToList();

		var stoppedHere = _run is RunState.Running;
		if (stoppedHere)
		{
			_logger?.Invoke("Stopping the debuggee to apply changes");
			process.Stop(0);
		}
		try
		{
			foreach (var (update, module) in targets)
			{
				// Works around a runtime bug: CordbModule::ApplyChanges (mscordbi, debug/di/module.cpp) applies the metadata delta to
				// mscordbi's own copy of the module's metadata too, and dereferences that copy (m_pIMImport) without checking it. The copy
				// is only made once someone asks for the module's metadata interface, which SharpDbg (reading metadata from the file) may
				// not have done yet, e.g. when no breakpoint or stack was in the module: the debugger then crashes with SIGSEGV
				_ = module.Module.GetMetaDataInterface<IMetaDataImport>();
				_logger?.Invoke($"Applying changes to {module.ModuleName}: metadata {update.MetadataDelta.Length} B, IL {update.IlDelta.Length} B, PDB {update.PdbDelta.Length} B");
				var hr = module.Module.TryApplyChanges((uint)update.MetadataDelta.Length, update.MetadataDelta, (uint)update.IlDelta.Length, update.IlDelta);
				if (hr is not Cor.S_OK) throw new InvalidOperationException(DescribeApplyChangesFailure(module, (int)hr));
				var updatedMethods = module.MetadataReader.ApplyUpdate(update.PdbDelta, update.SequencePoints);
				_logger?.Invoke($"Applied changes to {module.ModuleName}: debug information for {updatedMethods.Count} method(s), moved lines in {update.SequencePoints.Count} document(s)");
				RebindBreakpoints(module);
			}
		}
		finally
		{
			if (stoppedHere) process.Continue(false);
		}
	}

	private const int CORDBG_E_ENC_MODULE_NOT_ENC_ENABLED = unchecked((int)0x80131332);

	private static string DescribeApplyChangesFailure(ModuleInfo module, int hr) => hr switch
	{
		CORDBG_E_ENC_MODULE_NOT_ENC_ENABLED => $"{module.ModuleName} cannot be updated: only a Debug build launched with \"hotReload\": true can be (0x{hr:X8})",
		_ => $"The runtime refused the changes to {module.ModuleName} (0x{hr:X8})"
	};

	/// <summary>
	/// Binds the breakpoints bound in the module again, as the code of an updated method is new code with breakpoints of its own, and the
	/// update may have moved lines. A breakpoint is reported again when its location changed
	/// </summary>
	private void RebindBreakpoints(ModuleInfo module)
	{
		var affected = new List<(BreakpointInfo Breakpoint, (int Line, int? Column)? Location)>();
		var staleCorBreakpoints = new HashSet<ICorDebugFunctionBreakpoint>();
		foreach (var breakpoint in _breakpointManager.GetAllBreakpoints())
		{
			switch (breakpoint)
			{
				case SourceBreakpoint { Binding: BreakpointBinding.SourceBound bound } source when bound.ModuleBaseAddress == module.BaseAddress:
					staleCorBreakpoints.Add(bound.CorBreakpoint);
					affected.Add((breakpoint, (source.Line, source.Column)));
					source.Binding = new BreakpointBinding.Unbound(NoSymbolsForDocumentMessage);
					break;
				case FunctionBreakpoint { Binding: BreakpointBinding.FunctionBound bound } function when bound.Bindings.Any(binding => binding.ModuleBaseAddress == module.BaseAddress):
					foreach (var binding in bound.Bindings.Where(binding => binding.ModuleBaseAddress == module.BaseAddress)) staleCorBreakpoints.Add(binding.CorBreakpoint);
					var remaining = bound.Bindings.RemoveAll(binding => binding.ModuleBaseAddress == module.BaseAddress);
					function.Binding = remaining.Length > 0 ? new BreakpointBinding.FunctionBound(remaining) : new BreakpointBinding.Unbound(NoMatchingFunctionMessage);
					affected.Add((breakpoint, null));
					break;
				case SourceBreakpoint { Binding: BreakpointBinding.Unbound }:
					// An update can add the code a breakpoint waits for, e.g. a line in a new method
					affected.Add((breakpoint, null));
					break;
			}
		}
		foreach (var corBreakpoint in staleCorBreakpoints)
		{
			if (corBreakpoint != EntryCorBreakpoint) corBreakpoint.TryActivate(false);
		}
		foreach (var (breakpoint, location) in affected)
		{
			switch (breakpoint)
			{
				case SourceBreakpoint source:
					TryBindBreakpoint(source);
					var changed = location is null ? source.Verified : source.Verified is false || location != (source.Line, source.Column);
					if (changed) OnBreakpointChanged?.Invoke(source);
					break;
				case FunctionBreakpoint function:
					TryBindFunctionBreakpoint(function, module);
					break;
			}
		}
	}
}
