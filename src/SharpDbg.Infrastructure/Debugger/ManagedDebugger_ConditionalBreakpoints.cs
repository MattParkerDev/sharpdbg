using System.Runtime.InteropServices;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator.Compiler;
using SharpDbg.Infrastructure.Debugger.Breakpoints;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	/// <returns>Whether the condition is true, or the error if it could not be evaluated to a boolean</returns>
	private async Task<(bool IsTrue, string? Error)> EvaluateBreakpointCondition(ICorDebugThread corThread, string condition)
	{
		try
		{
			var threadId = new ThreadId(corThread.Id);
			var frameStackDepth = new FrameStackDepth(0); // Top frame

			var evalContext = new CompiledExpressionEvaluationContext(corThread, threadId, frameStackDepth);
			using var result = await _expressionEvaluator.Evaluate(condition, evalContext);

			if (result.Error is not null) return (false, result.Error);
			return TryGetBoolean(result.Value) is { } isTrue ? (isTrue, null) : (false, "The breakpoint condition must evaluate to a boolean operation");
		}
		catch (Exception ex)
		{
			return (false, ex.Message);
		}
	}

	private void ReportBreakpointConditionError(BreakpointInfo breakpoint, string error)
	{
		var message = $"The condition for a breakpoint failed to execute. The condition was '{breakpoint.Condition}'. The error returned was '{error}'.";
		_logger?.Invoke(message);
		var location = breakpoint switch
		{
			SourceBreakpoint source => $"{source.FilePath}:{source.Line}",
			FunctionBreakpoint function => function.FunctionName
		};
		OnImportantOutput?.Invoke($"Breakpoint error: {message} - {location}\n");

		// The message only belongs to this hit, so is not kept on the breakpoint
		OnBreakpointChanged?.Invoke(breakpoint, message);
	}

	private static bool? TryGetBoolean(ICorDebugValue? value)
	{
		if (value?.UnwrapDebugValue() is not ICorDebugGenericValue { Type: CorElementType.BOOLEAN } genericValue) return null;

		var buffer = Marshal.AllocHGlobal(genericValue.Size);
		try
		{
			genericValue.GetValue(buffer);
			return Marshal.ReadByte(buffer) != 0;
		}
		finally
		{
			Marshal.FreeHGlobal(buffer);
		}
	}
}
