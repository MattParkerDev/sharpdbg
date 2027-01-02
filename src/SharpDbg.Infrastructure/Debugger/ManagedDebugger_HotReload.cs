using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// One module's Edit and Continue / Hot Reload update: the deltas a compiler emitted (Roslyn's EnC service, as used by
/// <c>dotnet watch</c> and Visual Studio) for a module the debuggee has loaded
/// </summary>
/// <param name="ModuleId">The MVID of the module as built (the baseline), which does not change with updates</param>
/// <param name="MetadataDelta">The metadata delta (ECMA-335 EnC delta tables)</param>
/// <param name="IlDelta">The IL delta</param>
/// <param name="PdbDelta">The portable PDB delta, or empty</param>
public sealed record ManagedModuleUpdate(Guid ModuleId, byte[] MetadataDelta, byte[] IlDelta, byte[] PdbDelta);

public partial class ManagedDebugger
{
	/// <summary>
	/// Applies Edit and Continue / Hot Reload deltas to loaded modules. The next call of an updated method runs its new code;
	/// a call of it that is on a stack keeps running its old code until it returns
	/// </summary>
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
				_logger?.Invoke($"Applied changes to {module.ModuleName}");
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
}
