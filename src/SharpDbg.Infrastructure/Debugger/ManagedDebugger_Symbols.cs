using ICorDebugSharp;
using SharpDbg.Infrastructure.Symbols;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>A document the client cannot open from disk, and where its text comes from</summary>
public sealed record SourceReferenceInfo(int Reference, string DocumentPath, DocumentSourceKind Kind, DocumentChecksum? Checksum, string Origin);

public partial class ManagedDebugger
{
	private SymbolOptions? _symbolOptions;
	private SymbolLocator? _symbolLocator;
	private SourceLinkFetcher? _sourceLinkFetcher;
	private readonly Dictionary<CORDB_ADDRESS, SymbolSearch> _symbolSearches = new();
	private readonly Dictionary<(CORDB_ADDRESS Module, string Document), SourceReferenceInfo> _sourceReferencesByDocument = new();
	private readonly Dictionary<int, (CORDB_ADDRESS Module, SourceReferenceInfo Info)> _sourceReferences = new();

	/// <summary>
	/// A stop waits for a module's symbols while the download makes progress, and decompiles when the server has sent nothing for this
	/// long (or after <see cref="SymbolDownloadLimit"/>). The download goes on; a later stop uses it
	/// </summary>
	public TimeSpan SymbolDownloadStall { get; set; } = TimeSpan.FromSeconds(10);
	public TimeSpan SymbolDownloadLimit { get; set; } = TimeSpan.FromSeconds(60);

	/// <summary>How long a source request waits for a Source Link download</summary>
	public TimeSpan SourceDownloadWait { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>Messages for the user about symbol and source downloads (the debug console)</summary>
	public event Action<string>? OnConsoleOutput;

	/// <summary>Where symbols are searched for modules without a PDB next to them; set before launch or attach</summary>
	public SymbolOptions? SymbolOptions
	{
		get => _symbolOptions;
		set
		{
			_symbolOptions = value;
			_symbolLocator?.Dispose();
			_symbolLocator = value is { IsEnabled: true } ? new SymbolLocator(value, Report, _logger) : null;
			_sourceLinkFetcher = null;
		}
	}

	private void Report(string message) => OnConsoleOutput?.Invoke(message + Environment.NewLine);

	private SourceLinkFetcher SourceLinkFetcher =>
		_sourceLinkFetcher ??= new SourceLinkFetcher(SharedSourceHttpClient.Value, (_symbolOptions ?? new SymbolOptions()).EffectiveCachePath, Report, _logger);

	private static readonly Lazy<HttpClient> SharedSourceHttpClient = new(SymbolLocator.CreateHttpClient);

	/// <summary>
	/// Loads the module's symbols from the symbol servers when they are (or, with <paramref name="wait"/>, become within
	/// <see cref="SymbolDownloadWait"/>) downloaded. Replaces decompiled symbols. Only searches when <paramref name="wait"/> is set
	/// </summary>
	private bool TryLoadSymbolsFromServers(ModuleInfo module, bool wait)
	{
		if (_symbolLocator is null) return false;
		if (module.MetadataReader.HasSymbols && module.SymbolsFromDecompiled is false) return false;
		if (_symbolSearches.TryGetValue(module.BaseAddress, out var search) is false)
		{
			if (wait is false) return false;
			if (_symbolLocator.Options.ShouldSearch(module.ModuleName) is false) return false;
			if (module.MetadataReader.GetSymbolStoreKey() is not { } key) return false;
			search = _symbolLocator.Find(module.ModuleName, key);
			_symbolSearches[module.BaseAddress] = search;
		}
		if (search.Task.IsCompleted is false)
		{
			if (wait is false) return false;
			var waited = System.Diagnostics.Stopwatch.StartNew();
			while (search.Task.Wait(TimeSpan.FromMilliseconds(200)) is false)
			{
				if (search.SinceLastProgress < SymbolDownloadStall && waited.Elapsed < SymbolDownloadLimit) continue;
				Report($"The symbols for '{module.ModuleName}' are still downloading: {(module.SymbolsFromDecompiled || module.MetadataReader.HasSymbols is false ? "showing decompiled code until they are in" : "they are used once they are in")}.");
				return false;
			}
		}
		if (search.Task.Result is not { } pdbPath) return false;
		if (module.MetadataReader.TryLoadSymbols(pdbPath) is false)
		{
			_logger?.Invoke($"Could not read the downloaded symbols '{pdbPath}'");
			return false;
		}
		module.SymbolsFromDecompiled = false;
		ClearSourceReferences(module);
		OnModuleChanged?.Invoke(module);
		return true;
	}

	/// <summary>
	/// A reference the client can ask the text of (source request), for a document that is not on disk and that the module's PDB
	/// embeds or links to; or null
	/// </summary>
	private SourceReferenceInfo? GetSourceReference(ModuleInfo module, string documentPath)
	{
		if (File.Exists(documentPath)) return null;
		if (_sourceReferencesByDocument.TryGetValue((module.BaseAddress, documentPath), out var existing)) return existing;
		if (module.MetadataReader.PdbMetadataReader is not { } pdb) return null;
		var document = DocumentSources.FindDocument(pdb, documentPath);
		if (document.IsNil) return null;
		var checksum = DocumentSources.GetChecksum(pdb, document);
		SourceReferenceInfo info;
		if (DocumentSources.TryGetEmbeddedSource(pdb, document) is not null)
		{
			info = new SourceReferenceInfo(_sourceReferences.Count + 1, documentPath, DocumentSourceKind.Embedded, checksum, module.SymbolsFromDecompiled ? "decompiled" : "embedded in the symbols");
		}
		else if (DocumentSources.TryGetSourceLinkMap(pdb)?.GetUrl(documentPath) is { } url)
		{
			info = new SourceReferenceInfo(_sourceReferences.Count + 1, documentPath, DocumentSourceKind.SourceLink, checksum, $"Source Link: {url}");
		}
		else return null;
		_sourceReferences[info.Reference] = (module.BaseAddress, info);
		_sourceReferencesByDocument[(module.BaseAddress, documentPath)] = info;
		return info;
	}

	private void ClearSourceReferences(ModuleInfo module)
	{
		foreach (var key in _sourceReferencesByDocument.Keys.Where(key => key.Module == module.BaseAddress).ToList())
			_sourceReferencesByDocument.Remove(key);
	}

	/// <summary>
	/// What the text of a source reference needs, read under the debugger's lock; the download (<see cref="GetSourceContentAsync"/>) may
	/// then run without it
	/// </summary>
	public Func<CancellationToken, Task<string?>>? PrepareSourceContent(int sourceReference)
	{
		if (_sourceReferences.TryGetValue(sourceReference, out var entry) is false) return null;
		if (_modules.TryGetValue(entry.Module, out var module) is false || module.MetadataReader.PdbMetadataReader is not { } pdb) return null;
		var document = DocumentSources.FindDocument(pdb, entry.Info.DocumentPath);
		if (document.IsNil) return null;
		if (DocumentSources.TryGetEmbeddedSource(pdb, document) is { } embedded)
		{
			var text = DocumentSources.Decode(embedded);
			return _ => Task.FromResult<string?>(text);
		}
		if (DocumentSources.TryGetSourceLinkMap(pdb)?.GetUrl(entry.Info.DocumentPath) is not { } url) return null;
		var checksum = DocumentSources.GetChecksum(pdb, document);
		var fetcher = SourceLinkFetcher;
		var wait = SourceDownloadWait;
		return async cancellationToken =>
		{
			var fetch = fetcher.FetchAsync(url, checksum);
			var finished = await Task.WhenAny(fetch, Task.Delay(wait, cancellationToken)).ConfigureAwait(false);
			if (finished != fetch)
			{
				Report($"The source {url} is still downloading after {wait.TotalSeconds:0} s.");
				return null;
			}
			return await fetch.ConfigureAwait(false) is { } bytes ? DocumentSources.Decode(bytes) : null;
		};
	}
}
