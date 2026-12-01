using System.Runtime.InteropServices;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// Lines and columns are 1 based
public record GotoTargetInfo(int Id, string Label, int Line, int Column, int EndLine, int EndColumn);

public partial class ManagedDebugger
{
	private readonly record struct GotoTarget(CORDB_ADDRESS ModuleBaseAddress, int MethodToken, int ILOffset);

	// Only valid until the debuggee next runs or a goto is done, as vsdbg does
	private readonly Dictionary<int, GotoTarget> _gotoTargets = [];
	private int _nextGotoTargetId = 1;

	/// <summary>
	/// The location the thread can be moved to for a source position, found from the location alone: <see cref="Goto"/> checks it is
	/// in the stopped thread's method
	/// </summary>
	public GotoTargetInfo GetGotoTarget(string filePath, int line, int? column)
	{
		var documentMatches = FindBestDocumentMatches(filePath);
		if (documentMatches.Count is 0) throw new InvalidOperationException("No symbols have been loaded for this document.");
		// A file built into several modules: the stopped thread can only be moved within its own module's copy
		var stoppedModule = GetStoppedThreadModule();
		foreach (var (moduleInfo, document) in documentMatches.OrderBy(match => match.Module.BaseAddress == stoppedModule ? 0 : 1))
		{
			if (moduleInfo.MetadataReader.FindGotoTarget(document, line, column) is not { } target) continue;
			var id = _nextGotoTargetId++;
			_gotoTargets[id] = new GotoTarget(moduleInfo.BaseAddress, target.MethodToken, target.ILOffset);
			var label = GetMethodFormattedName(moduleInfo, target.MethodToken, null, MethodNameStyle.StackFrame);
			return new GotoTargetInfo(id, label, target.StartLine, target.StartColumn, target.EndLine, target.EndColumn);
		}
		throw new InvalidOperationException("No executable code is associated with this line.");
	}

	private CORDB_ADDRESS? GetStoppedThreadModule() =>
		_run is RunState.Stopped stopped && TryGetThread(stopped.ThreadId) is { } thread
			&& thread.TryGetActiveFrame(out var activeFrame) is Cor.S_OK && activeFrame is ICorDebugILFrame ilFrame
			? ilFrame.Function.Module.BaseAddress
			: null;

	/// <summary>
	/// Move the stopped thread's next statement to a target from <see cref="GetGotoTarget"/>, then report a stop there
	/// </summary>
	public void Goto(int threadId, int targetId)
	{
		_logger?.Invoke($"Goto target {targetId} on thread {threadId}");
		if (_run is not RunState.Stopped) throw new InvalidOperationException("The debuggee is not stopped");
		var thread = TryGetThread(threadId) ?? throw new InvalidOperationException("Failed to find thread.");
		if (_gotoTargets.TryGetValue(targetId, out var target) is false)
		{
			throw new InvalidOperationException($"Unknown goto target {targetId}. A target is only valid until the debuggee runs or a goto is done.");
		}
		// A thread with no managed code running has no active frame
		var frame = thread.TryGetActiveFrame(out var activeFrame) is Cor.S_OK ? activeFrame as ICorDebugILFrame : null;
		if (frame is null) throw new InvalidOperationException("Error setting next statement. The thread is not stopped in managed code.");
		if (frame.Function.Token != target.MethodToken || frame.Function.Module.BaseAddress != target.ModuleBaseAddress)
		{
			throw new InvalidOperationException("Error setting next statement. The next statement cannot be set to another function.");
		}

		var offset = (uint)target.ILOffset;
		// Success codes such as CORDBG_S_BAD_START_SEQUENCE_POINT only warn that the move may be unsafe
		var canSetIp = frame.TryCanSetIP(offset);
		if (canSetIp < 0) throw new InvalidOperationException($"Error setting next statement. {DescribeSetIpFailure(canSetIp)}");
		Marshal.ThrowExceptionForHR(frame.TrySetIP(offset));

		// Setting the IP invalidates the thread's frames
		_gotoTargets.Clear();
		_variableManager.ClearAndDisposeHandleValues();
		_frameReferenceManager.Clear();
		_frames.Clear();
		ReportStopAtActiveFrame(thread, "goto");
	}

	private static string DescribeSetIpFailure(int hr) => hr switch
	{
		Cor.CORDBG_E_CANT_SET_IP_INTO_FINALLY => "The next statement cannot be set into a finally block.",
		Cor.CORDBG_E_CANT_SET_IP_OUT_OF_FINALLY or Cor.CORDBG_E_CANT_SET_IP_OUT_OF_FINALLY_ON_WIN64 => "The next statement cannot be set out of a finally block.",
		Cor.CORDBG_E_CANT_SET_IP_INTO_CATCH => "The next statement cannot be set into a catch block.",
		Cor.CORDBG_E_CANT_SET_IP_OUT_OF_CATCH_ON_WIN64 => "The next statement cannot be set out of a catch block.",
		Cor.CORDBG_E_CANT_SETIP_INTO_OR_OUT_OF_FILTER => "The next statement cannot be set into or out of an exception filter.",
		Cor.CORDBG_E_SET_IP_NOT_ALLOWED_ON_EXCEPTION => "The next statement cannot be set while an exception is being thrown.",
		Cor.CORDBG_E_SET_IP_IMPOSSIBLE => "The next statement cannot be set to this location.",
		_ => $"The next statement cannot be set to this location (0x{hr:X8})."
	};
}
