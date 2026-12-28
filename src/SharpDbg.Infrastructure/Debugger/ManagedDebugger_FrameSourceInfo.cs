using System.Reflection.PortableExecutable;
using ICorDebugSharp;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Transforms;
using ICSharpCode.Decompiler.DebugInfo;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using SharpDbg.Infrastructure.Debugger.Decompilation;

namespace SharpDbg.Infrastructure.Debugger;

public readonly record struct SourceInfo(string FilePath, int StartLine, int EndLine, int StartColumn, int EndColumn, DecompiledSourceInfo? DecompiledSourceInfo);
public class DecompiledSourceInfo
{
	public required string TypeFullName { get; init; }
	public required AssemblyPathAndMvid Assembly { get; init; }
	public required string CallingUserCodeAssemblyPath { get; init; }
}
public record struct AssemblyPathAndMvid(string AssemblyPath, Guid Mvid);
public partial class ManagedDebugger
{
	/// <summary>
	/// The IL offset that tells which statement a frame is in and which of its locals are in scope. A frame that waits for a call is at the
	/// address the call returns to. In optimized code nothing has to follow the call in its statement, so that address can already belong to
	/// the next statement, or lie past the scope of a local: such a frame is looked up at the machine code of the call instead
	/// </summary>
	/// <remarks>Only for what is shown. A step, a breakpoint or a remapped frame needs the offset the frame really continues at</remarks>
	/// <param name="above">The frame physically above, which <paramref name="frame"/> called; null for the top frame</param>
	private int GetStatementOffset(ICorDebugILFrame frame, ICorDebugFrame? above)
	{
		var offset = frame.IP.pnOffset;
		if (offset < 0 || IsCalled(above) is false) return offset;
		return GetOffsetOfCall(frame, above) ?? Math.Max(offset - 1, 0);
	}

	/// The IL offset of the call the frame waits for, or of the part of the method it is in
	private int? GetOffsetOfCall(ICorDebugILFrame frame, ICorDebugFrame? callee)
	{
		try
		{
			if (GetMappedILRangeOfCall(frame) is not var (start, end)) return null;
			if (_modules.TryGetValue(frame.Function.Module.BaseAddress, out var module) is false) return start;
			// The callee can be code that is inlined into the frame, or a method that runs before the call, so its name need not be found
			var calleeName = callee is ICorDebugILFrame && callee.TryGetFunction(out var function) is Cor.S_OK
				? function.Module.GetMetaDataInterface<IMetaDataImport>().GetMethodProps(function.Token).szMethod
				: null;
			return module.MetadataReader.FindCall((int)frame.Function.Token, start, end, frame.IP.pnOffset, calleeName);
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"The machine code of the frame's call is not available: {ex.Message}");
			return null;
		}
	}

	/// <summary>
	/// The part of a method's IL the call a frame waits for is in, between two of the JIT's mapped offsets. Unlike the frame's own IL offset,
	/// which is where it continues, this is taken from the machine instruction before the return address, which belongs to the call
	/// </summary>
	/// <returns>Null if the code has no such map, or the call is in the prolog, the epilog or unmapped code</returns>
	private static (int Start, int End)? GetMappedILRangeOfCall(ICorDebugILFrame frame)
	{
		if (frame is not ICorDebugNativeFrame nativeFrame || nativeFrame.TryGetIP(out var nativeOffset) is not Cor.S_OK || nativeOffset is 0) return null;
		// The function's own code can be another than the frame runs, such as that of another tier or instantiation
		ICorDebugCode? code = null;
		if ((nativeFrame.TryGetCode(out code) is not Cor.S_OK || code is not { IsIL: false }) && frame.Function.TryGetNativeCode(out code) is not Cor.S_OK) return null;
		if (code is null || code.TryGetILToNativeMapping(0, out var count, null) is not Cor.S_OK || count is 0) return null;
		var map = new COR_DEBUG_IL_TO_NATIVE_MAP[count];
		if (code.TryGetILToNativeMapping(count, out count, map) is not Cor.S_OK) return null;

		nativeOffset--;
		var current = map.Take((int)count).Where(entry => entry.nativeStartOffset <= nativeOffset).OrderBy(entry => entry.nativeStartOffset).Cast<COR_DEBUG_IL_TO_NATIVE_MAP?>().LastOrDefault();
		// The prolog, the epilog and unmapped code have negative offsets
		if (current is not { } entry || (int)entry.ilOffset < 0) return null;
		var end = map.Take((int)count).Select(each => (int)each.ilOffset).Where(offset => offset > (int)entry.ilOffset).DefaultIfEmpty(int.MaxValue).Min();
		return ((int)entry.ilOffset, end);
	}

	internal int GetStatementOffset(ICorDebugILFrame frame, ThreadId threadId, FrameStackDepth stackDepth) =>
		GetStatementOffset(frame, stackDepth.Value is 0 ? null : GetFrameForThreadIdAndStackDepth(threadId, new FrameStackDepth(stackDepth.Value - 1)));

	/// Whether the frame below <paramref name="frame"/> called it, rather than being interrupted at an exact place, by an evaluation or a fault
	private static bool IsCalled(ICorDebugFrame? frame) => frame switch
	{
		null => false,
		ICorDebugInternalFrame { FrameType: var type } => type is CorDebugInternalFrameType.STUBFRAME_M2U or CorDebugInternalFrameType.STUBFRAME_INTERNALCALL
			or CorDebugInternalFrameType.STUBFRAME_CLASS_INIT or CorDebugInternalFrameType.STUBFRAME_JIT_COMPILATION or CorDebugInternalFrameType.STUBFRAME_LIGHTWEIGHT_FUNCTION,
		_ => IsHiddenRuntimeFrame(frame) is false
	};

	/// This appears to be 1 based, ie requires no adjustment when returned to the user
	/// <param name="above">The frame physically above, when <paramref name="frame"/> is not the top one</param>
	private SourceInfo? GetSourceInfoAtFrame(ICorDebugFrame frame, bool decompileIfNeeded, ICorDebugFrame? above = null)
	{
		if (frame is not ICorDebugILFrame ilFrame)
			throw new InvalidOperationException("Active frame is not an IL frame");
		var function = ilFrame.Function;
		var module = _modules[function.Module.BaseAddress];
		if (module.MetadataReader.HasSymbols is false && decompileIfNeeded)
		{
			// No PDB on disk — generate one via decompilation and update the module entry
			if (GetCachedOrGeneratePdb(module))
			{
				module.SymbolsFromDecompiled = true;
				OnModuleChanged?.Invoke(module);
			}
		}

		if (module.MetadataReader.HasSymbols)
		{
			var ilOffset = GetStatementOffset(ilFrame, above);
			var methodToken = function.Token;
			var sourceInfo = module.MetadataReader.GetSourceLocationForOffset(methodToken, ilOffset);
			if (sourceInfo is not null)
			{
				DecompiledSourceInfo? decompiledSourceInfo = null;
				if (module.SymbolsFromDecompiled)
				{
					var callingUserCodeAssemblyPath = FindCallingUserCodeAssemblyPath(frame.Caller);
					decompiledSourceInfo = CreateDecompiledSourceInfo(module, methodToken, callingUserCodeAssemblyPath);
				}

				return new SourceInfo(sourceInfo.Value.sourceFilePath, sourceInfo.Value.startLine, sourceInfo.Value.endLine, sourceInfo.Value.startColumn, sourceInfo.Value.endColumn, decompiledSourceInfo);
			}
		}

		return null;
	}

	/// Walks the physical caller chain looking for the closest frame from a user code assembly
	private string? FindCallingUserCodeAssemblyPath(ICorDebugFrame? startFrame)
	{
		for (var frame = startFrame; frame is not null; frame = frame.Caller)
		{
			if (frame is not ICorDebugILFrame ilFrame) continue;
			var callerModule = _modules[ilFrame.Function.Module.BaseAddress];
			if (callerModule.IsUserCode) return callerModule.ModulePath;
		}
		return null;
	}

	private static DecompiledSourceInfo? CreateDecompiledSourceInfo(ModuleInfo module, int methodToken, string? callingUserCodeAssemblyPath)
	{
		if (callingUserCodeAssemblyPath is null) return null;
		var metadataImport = module.Module.GetMetaDataInterface<IMetaDataImport>();
		var mvid = metadataImport.ScopeProps.pmvid;
		var containingTypeDef = metadataImport.GetMethodProps(methodToken).pClass;
		return new DecompiledSourceInfo
		{
			TypeFullName = GetFullMetadataTypeName(metadataImport, containingTypeDef),
			Assembly = new AssemblyPathAndMvid(module.ModulePath, mvid),
			CallingUserCodeAssemblyPath = callingUserCodeAssemblyPath
		};
	}

	private static string GetFullMetadataTypeName(IMetaDataImport metadataImport, mdTypeDef typeDef)
	{
		var typeProps = metadataImport.GetTypeDefProps(typeDef);
		if (typeProps.pdwTypeDefFlags.IsTdNested() is false) return typeProps.szTypeDef;

		var declaringType = metadataImport.GetNestedClassProps(typeDef);
		return $"{GetFullMetadataTypeName(metadataImport, declaringType)}+{typeProps.szTypeDef}";
	}

	private bool GetCachedOrGeneratePdb(ModuleInfo moduleInfo)
	{
		var sharpIdeSymbolCachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "SharpIdeSymbolCache");
		var metadataImport = moduleInfo.Module.GetMetaDataInterface<IMetaDataImport>();
		var mvid = metadataImport.ScopeProps.pmvid;
		var assemblyName = Path.GetFileNameWithoutExtension(moduleInfo.ModuleName);
		var pdbPath = Path.Combine(sharpIdeSymbolCachePath, assemblyName, mvid.ToString(), $"{assemblyName}.decompiled.pdb");
		if (File.Exists(pdbPath))
		{
			if (!moduleInfo.MetadataReader.TryLoadSymbols(pdbPath))
			{
				_logger?.Invoke($"GetCachedOrGeneratePdb: could not load cached PDB '{pdbPath}'");
				return false;
			}
			return true;
		}
		return GeneratePdb(moduleInfo, pdbPath);
	}


	private bool GeneratePdb(ModuleInfo moduleInfo, string pdbPathToWriteTo)
	{
		var assemblyPath = moduleInfo.ModulePath;
		if (!File.Exists(assemblyPath)) return false;

		var allModulePaths = _modules.Values.Select(m => m.ModulePath).Where(p => !string.IsNullOrEmpty(p)).ToList();
		var resolver = new DebuggingAssemblyResolver(allModulePaths);

		PEFile file;
		try
		{
			file = new PEFile(assemblyPath, PEStreamOptions.PrefetchEntireImage);
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"GeneratePdb: failed to open PE file '{assemblyPath}': {ex.Message}");
			return false;
		}

		using (file)
		{
			var decompilerSettings = new DecompilerSettings();
			var decompilerTypeSystem = new DecompilerTypeSystem(file, resolver, decompilerSettings);

			_logger?.Invoke($"GeneratePdb: writing PDB to '{pdbPathToWriteTo}' for '{assemblyPath}'");
			try
			{
				var pdbDirectory = Path.GetDirectoryName(pdbPathToWriteTo)!;
				if (!Directory.Exists(pdbDirectory)) Directory.CreateDirectory(pdbDirectory);
				using var pdbStream = File.Create(pdbPathToWriteTo);
				var portablePdbWriter2 = new PortablePdbWriter2 { NoLogo = true };
				portablePdbWriter2.WritePdb(file, decompilerTypeSystem, decompilerSettings, pdbStream);
			}
			catch (Exception ex)
			{
				_logger?.Invoke($"GeneratePdb: exception writing PDB: {ex}");
				File.Delete(pdbPathToWriteTo);
				return false;
			}

			if (!moduleInfo.MetadataReader.TryLoadSymbols(pdbPathToWriteTo))
			{
				_logger?.Invoke($"GeneratePdb: could not load generated PDB '{pdbPathToWriteTo}'");
				return false;
			}

			_logger?.Invoke($"GeneratePdb: successfully loaded generated PDB for '{Path.GetFileName(assemblyPath)}'");
			return true;
		}
	}
}
