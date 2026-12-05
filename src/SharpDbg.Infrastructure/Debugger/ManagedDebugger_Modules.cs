namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	/// <summary>
	/// A page of the loaded modules in load order, and how many are loaded. A count of 0 or none means the rest
	/// </summary>
	public (List<ModuleInfo> Modules, int Total) GetModules(int? startModule, int? moduleCount)
	{
		var modules = _modules.Values.OrderBy(module => module.Id).Skip(startModule ?? 0);
		if (moduleCount is not (null or 0)) modules = modules.Take(moduleCount.Value);
		return (modules.ToList(), _modules.Count);
	}
}
