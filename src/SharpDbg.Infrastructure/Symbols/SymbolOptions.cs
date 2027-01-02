namespace SharpDbg.Infrastructure.Symbols;

/// <summary>
/// Where to look for the symbols (portable PDBs) of modules that have none next to them, with the names vsdbg uses in
/// its <c>symbolOptions</c> launch option. Without options, or with every source off, nothing is searched or downloaded.
/// Symbols are only looked for when a stop needs a module's source, i.e. with Just My Code off or on a resolveStackFrame request.
/// </summary>
public sealed class SymbolOptions
{
	public const string MicrosoftSymbolServer = "https://msdl.microsoft.com/download/symbols";
	public const string NuGetOrgSymbolServer = "https://symbols.nuget.org/download/symbols";

	/// <summary>Symbol server URLs (http/https, SSQP) and local folders, searched in order before the two well-known servers</summary>
	public List<string>? SearchPaths { get; set; }
	public bool SearchMicrosoftSymbolServer { get; set; }
	public bool SearchNuGetOrgSymbolServer { get; set; }
	/// <summary>Where downloaded symbols (and sources) are kept, in the symbol store's layout. Default ~/.dotnet/symbolcache, as dotnet-symbol</summary>
	public string? CachePath { get; set; }
	public SymbolModuleFilter? ModuleFilter { get; set; }

	public static string DefaultCachePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "symbolcache");

	public string EffectiveCachePath => string.IsNullOrWhiteSpace(CachePath) ? DefaultCachePath : CachePath;

	public IReadOnlyList<string> Servers =>
	[
		..(SearchPaths ?? []).Where(IsServer).Select(server => server.TrimEnd('/')),
		..SearchMicrosoftSymbolServer ? [MicrosoftSymbolServer] : Array.Empty<string>(),
		..SearchNuGetOrgSymbolServer ? [NuGetOrgSymbolServer] : Array.Empty<string>(),
	];

	public IReadOnlyList<string> Folders => (SearchPaths ?? []).Where(path => IsServer(path) is false && string.IsNullOrWhiteSpace(path) is false).ToList();

	public bool IsEnabled => Servers.Count > 0 || Folders.Count > 0;

	private static bool IsServer(string path) =>
		path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

	/// <summary>Whether symbols for the module (a file name such as System.Private.CoreLib.dll) may be searched for</summary>
	public bool ShouldSearch(string moduleFileName) => ModuleFilter?.Allows(moduleFileName) ?? true;
}

/// <summary>vsdbg's <c>symbolOptions.moduleFilter</c>: which modules symbols are searched for (names may use * and ?)</summary>
public sealed class SymbolModuleFilter
{
	public const string LoadAllButExcluded = "loadAllButExcluded";
	public const string LoadOnlyIncluded = "loadOnlyIncluded";

	public string? Mode { get; set; }
	public List<string>? ExcludedModules { get; set; }
	public List<string>? IncludedModules { get; set; }

	public bool Allows(string moduleFileName)
	{
		if (string.Equals(Mode, LoadOnlyIncluded, StringComparison.OrdinalIgnoreCase))
			return (IncludedModules ?? []).Any(pattern => Matches(pattern, moduleFileName));
		return (ExcludedModules ?? []).Any(pattern => Matches(pattern, moduleFileName)) is false;
	}

	/// <summary>A module name with * and ? wildcards, case-insensitive. A pattern without an extension also matches the name without its extension</summary>
	public static bool Matches(string pattern, string moduleFileName)
	{
		return Wildcard(pattern, moduleFileName) || Wildcard(pattern, Path.GetFileNameWithoutExtension(moduleFileName));

		static bool Wildcard(string pattern, string text)
		{
			var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
			return System.Text.RegularExpressions.Regex.IsMatch(text, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
		}
	}
}
