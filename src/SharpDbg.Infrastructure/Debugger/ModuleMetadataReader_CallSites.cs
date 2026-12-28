using System.Reflection.Emit;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ModuleMetadataReader
{
	/// <summary>
	/// The offset that stands for the call a frame waits for, in the part of its IL the machine code of the call is mapped to. Precompiled
	/// code has few mapped offsets, so such a part can cover several statements
	/// </summary>
	/// <param name="returnOffset">Where the frame continues, as the runtime tells. Within the part this is its start, or its end, after the call</param>
	/// <param name="calleeName">The metadata name of the method that was called, if it is known</param>
	public int FindCall(int methodToken, int startOffset, int endOffset, int returnOffset, string? calleeName)
	{
		// What follows the call can be left out, or be elsewhere, such as in a handler: then the return offset says nothing about the call
		var isBeforeReturn = startOffset < returnOffset && returnOffset <= endOffset;
		var calls = (Instructions(methodToken) ?? [])
			.Where(instruction => instruction.Offset >= startOffset && instruction.Offset < (isBeforeReturn ? returnOffset : endOffset) && IsCall(instruction.OpCode))
			.Select(call => ((int Offset, bool IsCallee)?)(call.Offset, calleeName is not null && call.OpCode != OpCodes.Calli && call.Operand is int token && IsNamed(calleeName, CalledMethodName(token))))
			.ToList();
		return isBeforeReturn
			? (calls.LastOrDefault(call => call!.Value.IsCallee) ?? calls.LastOrDefault())?.Offset ?? returnOffset - 1
			: calls.FirstOrDefault(call => call!.Value.IsCallee)?.Offset ?? startOffset;
	}

	/// <summary>An explicit implementation is named with its interface, e.g. System.IDisposable.Dispose</summary>
	private static bool IsNamed(string calleeName, string? calledName) => calledName is not null
		&& (calleeName == calledName || calleeName.EndsWith("." + calledName, StringComparison.Ordinal));
}
