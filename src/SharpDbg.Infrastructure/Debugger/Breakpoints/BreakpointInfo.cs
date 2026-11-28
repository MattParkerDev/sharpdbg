using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger.Breakpoints;

/// <summary>
/// A user breakpoint: a <see cref="SourceBreakpoint"/> on a line, or a <see cref="FunctionBreakpoint"/> on every method matching a name
/// </summary>
public closed class BreakpointInfo
{
	public const string NotProcessedMessage = "Breakpoint has not been processed by the debugger.";

	public required int Id { get; init; }

	public BreakpointBinding Binding
	{
		get;
		set
		{
			if (field is BreakpointBinding.Rejected) throw new InvalidOperationException($"Breakpoint {Id} was rejected, so it cannot change state");
			if (value is BreakpointBinding.SourceBound && this is not SourceBreakpoint || value is BreakpointBinding.FunctionBound && this is not FunctionBreakpoint)
				throw new InvalidOperationException($"Breakpoint {Id} cannot be bound as a {(this is FunctionBreakpoint ? "source" : "function")} breakpoint");
			field = value;
		}
	} = new BreakpointBinding.Unbound(NotProcessedMessage);

	public bool Verified => Binding is BreakpointBinding.SourceBound or BreakpointBinding.FunctionBound;

	public string? Message => Binding switch
	{
		BreakpointBinding.Unbound unbound => unbound.Message,
		BreakpointBinding.Rejected rejected => rejected.Message,
		BreakpointBinding.SourceBound or BreakpointBinding.FunctionBound => null
	};

	public IEnumerable<ICorDebugFunctionBreakpoint> CorBreakpoints => Binding switch
	{
		BreakpointBinding.SourceBound bound => [bound.CorBreakpoint],
		BreakpointBinding.FunctionBound bound => bound.Bindings.Select(binding => binding.CorBreakpoint),
		BreakpointBinding.Unbound or BreakpointBinding.Rejected => []
	};

	/// <summary>Conditional expression to evaluate when breakpoint is hit</summary>
	public string? Condition { get; init; }

	public HitCondition? HitCondition { get; init; }

	public BreakpointAction Action { get; init; } = BreakpointAction.Stop.Instance;

	/// <summary>Current hit count for this breakpoint</summary>
	public int HitCount { get; set; }
}

/// <summary>A breakpoint on a line (and optionally column) in a source file</summary>
public sealed class SourceBreakpoint : BreakpointInfo
{
	public required string FilePath { get; init; }
	/// <summary>The line the client asked for, which binding resolves to the nearest line with code</summary>
	public required int RequestedLine { get; init; }
	public int? RequestedColumn { get; init; }

	// The resolved location once bound, otherwise the requested one
	public int Line => Binding is BreakpointBinding.SourceBound bound ? bound.Resolved.StartLine : RequestedLine;
	public int? Column => Binding is BreakpointBinding.SourceBound bound ? bound.Resolved.StartColumn : RequestedColumn;
	public int? EndLine => Binding is BreakpointBinding.SourceBound bound ? bound.Resolved.EndLine : null;
	public int? EndColumn => Binding is BreakpointBinding.SourceBound bound ? bound.Resolved.EndColumn : null;
}

/// <summary>A breakpoint on every method matching a function name pattern</summary>
public sealed class FunctionBreakpoint : BreakpointInfo
{
	public required string FunctionName { get; init; }
}
