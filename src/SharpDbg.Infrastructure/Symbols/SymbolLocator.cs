using System.Collections.Concurrent;
using System.Reflection.Metadata;

namespace SharpDbg.Infrastructure.Symbols;

/// <summary>
/// Finds a module's portable PDB in the configured folders, the cache and on symbol servers, and keeps what it downloads in the
/// cache. Each PDB is looked for once per session; every caller of the same key shares the search.
/// A PDB is only used when its id matches the module's.
/// </summary>
public sealed class SymbolLocator : IDisposable
{
	private readonly SymbolOptions _options;
	private readonly HttpClient _http;
	private readonly bool _ownsHttpClient;
	private readonly Action<string>? _progress;
	private readonly Action<string>? _logger;
	private readonly ConcurrentDictionary<string, Lazy<SymbolSearch>> _searches = new();
	private readonly CancellationTokenSource _disposed = new();

	/// <param name="progress">What the user should see in the debug console (searching, found, not found)</param>
	public SymbolLocator(SymbolOptions options, Action<string>? progress = null, Action<string>? logger = null, HttpClient? httpClient = null)
	{
		_options = options;
		_progress = progress;
		_logger = logger;
		_ownsHttpClient = httpClient is null;
		_http = httpClient ?? CreateHttpClient();
	}

	public SymbolOptions Options => _options;

	public static HttpClient CreateHttpClient()
	{
		var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), AutomaticDecompression = System.Net.DecompressionMethods.All })
		{
			Timeout = TimeSpan.FromMinutes(2)
		};
		http.DefaultRequestHeaders.UserAgent.ParseAdd("SharpDbg");
		return http;
	}

	/// <summary>The path of the PDB (in a search folder or the cache), or null when no source has it. Never throws</summary>
	public Task<string?> FindAsync(string moduleFileName, SymbolStoreKey key) => Find(moduleFileName, key).Task;

	/// <summary>The search for the module's PDB, started on the first call; it tells when it last made progress</summary>
	public SymbolSearch Find(string moduleFileName, SymbolStoreKey key)
	{
		return _searches.GetOrAdd(key.Key + "|" + key.Stamp, _ => new Lazy<SymbolSearch>(() =>
		{
			var search = new SymbolSearch();
			search.Task = Task.Run(() => SearchAsync(moduleFileName, key, search, _disposed.Token));
			return search;
		})).Value;
	}

	private async Task<string?> SearchAsync(string moduleFileName, SymbolStoreKey key, SymbolSearch search, CancellationToken cancellationToken)
	{
		try
		{
			foreach (var folder in _options.Folders)
			{
				foreach (var candidate in new[] { Path.Combine(folder, key.PdbFileName), Path.Combine(folder, KeyPath(key)) })
				{
					if (IsMatchingPdb(candidate, key)) return candidate;
				}
			}

			var cached = Path.Combine(_options.EffectiveCachePath, KeyPath(key));
			if (IsMatchingPdb(cached, key))
			{
				_logger?.Invoke($"Symbols for {moduleFileName} found in the cache: {cached}");
				return cached;
			}

			foreach (var server in _options.Servers)
			{
				cancellationToken.ThrowIfCancellationRequested();
				_progress?.Invoke($"Loading symbols for '{moduleFileName}' from {server}.");
				search.Touch();
				var downloaded = await TryDownloadAsync(server, key, cached, search, cancellationToken).ConfigureAwait(false);
				if (downloaded is not null)
				{
					_progress?.Invoke($"Loaded symbols for '{moduleFileName}' from {server}.");
					return downloaded;
				}
			}
			if (_options.Servers.Count > 0) _progress?.Invoke($"No symbols for '{moduleFileName}' found on the symbol servers.");
			return null;
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Symbol search for {moduleFileName} failed: {ex}");
			return null;
		}
	}

	private async Task<string?> TryDownloadAsync(string server, SymbolStoreKey key, string cachePath, SymbolSearch search, CancellationToken cancellationToken)
	{
		var url = $"{server}/{key.Key}";
		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, url);
			if (key.ChecksumHeader is { } checksums) request.Headers.TryAddWithoutValidation("SymbolChecksum", checksums);
			using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
			if (response.IsSuccessStatusCode is false)
			{
				_logger?.Invoke($"Symbol server {url}: {(int)response.StatusCode} {response.ReasonPhrase}");
				return null;
			}
			search.Touch();
			var bytes = await ReadWithProgressAsync(response, search, cancellationToken).ConfigureAwait(false);
			if (IsMatchingPdb(bytes, key) is false)
			{
				_logger?.Invoke($"Symbol server {url}: the file is not the module's portable PDB");
				return null;
			}
			WriteAtomically(cachePath, bytes);
			return cachePath;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
		{
			_logger?.Invoke($"Symbol server {url}: {ex.Message}");
			return null;
		}
	}

	private static async Task<byte[]> ReadWithProgressAsync(HttpResponseMessage response, SymbolSearch search, CancellationToken cancellationToken)
	{
		await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		using var buffer = new MemoryStream();
		var chunk = new byte[81920];
		int read;
		while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
		{
			buffer.Write(chunk, 0, read);
			search.Touch();
		}
		return buffer.ToArray();
	}

	/// <summary>The key as a relative path, as symbol stores and their caches lay files out</summary>
	public static string KeyPath(SymbolStoreKey key) => key.Key.Replace('/', Path.DirectorySeparatorChar);

	internal static void WriteAtomically(string path, byte[] bytes)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var temp = $"{path}.{Guid.NewGuid():N}.tmp";
		File.WriteAllBytes(temp, bytes);
		File.Move(temp, path, overwrite: true);
	}

	private static bool IsMatchingPdb(string path, SymbolStoreKey key)
	{
		try
		{
			return File.Exists(path) && IsMatchingPdb(File.ReadAllBytes(path), key);
		}
		catch (IOException)
		{
			return false;
		}
	}

	public static bool IsMatchingPdb(byte[] bytes, SymbolStoreKey key)
	{
		try
		{
			using var provider = MetadataReaderProvider.FromPortablePdbImage(System.Collections.Immutable.ImmutableArray.Create(bytes));
			var header = provider.GetMetadataReader().DebugMetadataHeader;
			return header is not null && new BlobContentId(header.Id) == key.PdbId;
		}
		catch (BadImageFormatException)
		{
			return false;
		}
	}

	public void Dispose()
	{
		_disposed.Cancel();
		if (_ownsHttpClient) _http.Dispose();
	}
}

/// <summary>A running (or finished) search for one PDB</summary>
public sealed class SymbolSearch
{
	private long _lastProgress = Environment.TickCount64;
	public Task<string?> Task { get; internal set; } = null!;

	/// <summary>How long ago the search last got anything: a server's answer, or bytes of a download</summary>
	public TimeSpan SinceLastProgress => TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastProgress));

	internal void Touch() => Interlocked.Exchange(ref _lastProgress, Environment.TickCount64);
}
