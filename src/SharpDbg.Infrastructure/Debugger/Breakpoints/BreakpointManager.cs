using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger.Breakpoints;

/// <summary>
/// Manages breakpoint tracking and mapping
/// </summary>
public class BreakpointManager
{
	private int _nextBreakpointId = 1;
	private readonly Dictionary<int, BreakpointInfo> _breakpoints = [];
	private readonly Dictionary<string, List<int>> _breakpointsByFile = [with(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)];
	private readonly Lock _lock = new();

	/// <summary>
	/// Create a new breakpoint
	/// </summary>
	public SourceBreakpoint CreateBreakpoint(string filePath, int line, int? column = null, string? condition = null, string? hitCondition = null, string? logMessage = null)
	{
		lock (_lock)
		{
			var bp = new SourceBreakpoint
			{
				Id = _nextBreakpointId++,
				FilePath = filePath,
				RequestedLine = line,
				RequestedColumn = column,
				Condition = string.IsNullOrWhiteSpace(condition) ? null : condition,
				HitCondition = HitCondition.Parse(hitCondition),
				Action = string.IsNullOrEmpty(logMessage) ? BreakpointAction.Stop.Instance : new BreakpointAction.Log(logMessage)
			};

			_breakpoints[bp.Id] = bp;

			if (!_breakpointsByFile.ContainsKey(filePath))
			{
				_breakpointsByFile[filePath] = [];
			}
			_breakpointsByFile[filePath].Add(bp.Id);

			return bp;
		}
	}

	public FunctionBreakpoint CreateFunctionBreakpoint(string functionName, string? condition = null, string? hitCondition = null)
	{
		lock (_lock)
		{
			var bp = new FunctionBreakpoint
			{
				Id = _nextBreakpointId++,
				FunctionName = functionName,
				Condition = string.IsNullOrWhiteSpace(condition) ? null : condition,
				HitCondition = HitCondition.Parse(hitCondition)
			};
			_breakpoints[bp.Id] = bp;
			return bp;
		}
	}

	public List<FunctionBreakpoint> GetFunctionBreakpoints()
	{
		lock (_lock)
		{
			return _breakpoints.Values.OfType<FunctionBreakpoint>().ToList();
		}
	}

	public void ClearFunctionBreakpoints()
	{
		lock (_lock)
		{
			foreach (var id in _breakpoints.Values.OfType<FunctionBreakpoint>().Select(bp => bp.Id).ToList())
			{
				_breakpoints.Remove(id);
			}
		}
	}

	/// <summary>
	/// Get breakpoint by ID
	/// </summary>
	public BreakpointInfo? GetBreakpoint(int id)
	{
		lock (_lock)
		{
			return _breakpoints.TryGetValue(id, out var bp) ? bp : null;
		}
	}

	/// <summary>
	/// Get all breakpoints for a file
	/// </summary>
	public List<SourceBreakpoint> GetBreakpointsForFile(string filePath)
	{
		lock (_lock)
		{
			if (_breakpointsByFile.TryGetValue(filePath, out var ids))
			{
				return ids.Select(id => (SourceBreakpoint)_breakpoints[id]).ToList();
			}
			return [];
		}
	}

	/// <summary>
	/// Clear all breakpoints for a file
	/// </summary>
	public void ClearBreakpointsForFile(string filePath)
	{
		lock (_lock)
		{
			if (_breakpointsByFile.TryGetValue(filePath, out var ids))
			{
				foreach (var id in ids)
				{
					_breakpoints.Remove(id);
				}
				_breakpointsByFile.Remove(filePath);
			}
		}
	}

	/// <summary>
	/// Find breakpoint by ICorDebug breakpoint
	/// </summary>
	public BreakpointInfo? FindByCorBreakpoint(ICorDebugFunctionBreakpoint corBreakpoint)
	{
		lock (_lock)
		{
			return _breakpoints.Values.FirstOrDefault(bp => bp.CorBreakpoints.Contains(corBreakpoint));
		}
	}

	/// <summary>
	/// Find all breakpoints sharing an ICorDebug breakpoint, in the order they were created
	/// </summary>
	public List<BreakpointInfo> FindAllByCorBreakpoint(ICorDebugFunctionBreakpoint corBreakpoint)
	{
		lock (_lock)
		{
			return _breakpoints.Values
				.Where(bp => bp.CorBreakpoints.Contains(corBreakpoint))
				.OrderBy(bp => bp.Id)
				.ToList();
		}
	}

	/// <summary>
	/// The ICorDebug breakpoint of a breakpoint already bound to this location, if any
	/// </summary>
	public ICorDebugFunctionBreakpoint? FindCorBreakpointAt(CORDB_ADDRESS moduleBaseAddress, int methodToken, int ilOffset)
	{
		lock (_lock)
		{
			foreach (var bp in _breakpoints.Values)
			{
				switch (bp.Binding)
				{
					case BreakpointBinding.SourceBound bound when bound.ModuleBaseAddress == moduleBaseAddress && bound.Resolved.MethodToken == methodToken && bound.Resolved.ILOffset == ilOffset:
						return bound.CorBreakpoint;
					case BreakpointBinding.FunctionBound bound:
						foreach (var binding in bound.Bindings)
						{
							if (binding.ModuleBaseAddress == moduleBaseAddress && binding.MethodToken == methodToken && binding.Source.ILOffset == ilOffset)
							{
								return binding.CorBreakpoint;
							}
						}
						break;
				}
			}
			return null;
		}
	}

	/// <summary>
	/// Get the source breakpoints still waiting to be bound. Rejected breakpoints are never bound, so are not included
	/// </summary>
	public List<SourceBreakpoint> GetUnboundSourceBreakpoints()
	{
		lock (_lock)
		{
			return _breakpoints.Values.OfType<SourceBreakpoint>().Where(bp => bp.Binding is BreakpointBinding.Unbound).ToList();
		}
	}

	/// <summary>
	/// Get all breakpoints
	/// </summary>
	public List<BreakpointInfo> GetAllBreakpoints()
	{
		lock (_lock)
		{
			return _breakpoints.Values.ToList();
		}
	}

	/// <summary>
	/// Remove a breakpoint by id
	/// </summary>
	public bool RemoveBreakpoint(int id)
	{
		lock (_lock)
		{
			if (!_breakpoints.TryGetValue(id, out var bp)) return false;
			_breakpoints.Remove(id);
			if (bp is SourceBreakpoint source && _breakpointsByFile.TryGetValue(source.FilePath, out var ids))
			{
				ids.Remove(id);
				if (ids.Count == 0) _breakpointsByFile.Remove(source.FilePath);
			}
			return true;
		}
	}

	/// <summary>
	/// Clear all breakpoints
	/// </summary>
	public void Clear()
	{
		lock (_lock)
		{
			_breakpoints.Clear();
			_breakpointsByFile.Clear();
			_nextBreakpointId = 1;
		}
	}
}
