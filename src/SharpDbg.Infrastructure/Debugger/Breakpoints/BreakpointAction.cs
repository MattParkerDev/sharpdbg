namespace SharpDbg.Infrastructure.Debugger.Breakpoints;

/// <summary>
/// What a hit does once it passes the breakpoint's condition and hit condition
/// </summary>
public closed record BreakpointAction
{
	/// <summary>Stops the debuggee</summary>
	public sealed record Stop : BreakpointAction
	{
		public static Stop Instance { get; } = new();
	}

	/// <summary>A logpoint: logs the message and continues. Expressions in braces are evaluated, e.g. "x is {x}"</summary>
	public sealed record Log(string Message) : BreakpointAction;
}
