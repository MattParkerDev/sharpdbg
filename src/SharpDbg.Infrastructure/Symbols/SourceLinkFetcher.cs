using System.Collections.Concurrent;

namespace SharpDbg.Infrastructure.Symbols;

/// <summary>
/// Downloads documents from the URLs of Source Link maps into the cache (&lt;cache&gt;/src/&lt;host&gt;/&lt;path&gt;) and checks them against the
/// PDB's checksum. Each URL is fetched once per session. Never throws.
/// </summary>
public sealed class SourceLinkFetcher(HttpClient http, string cacheRoot, Action<string>? progress = null, Action<string>? logger = null)
{
	private readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> _fetches = new();

	/// <summary>The text (as the checksum describes it), or null when it could not be had or does not match</summary>
	public Task<byte[]?> FetchAsync(string url, DocumentChecksum? checksum, CancellationToken cancellationToken = default)
	{
		return _fetches.GetOrAdd(url, _ => new Lazy<Task<byte[]?>>(() => Task.Run(() => FetchCoreAsync(url, checksum, cancellationToken)))).Value;
	}

	public string CachePathOf(string url)
	{
		var uri = new Uri(url);
		var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Sanitize);
		return Path.Combine([cacheRoot, "src", Sanitize(uri.Host), ..segments]);

		static string Sanitize(string segment)
		{
			var unescaped = Uri.UnescapeDataString(segment);
			var invalid = Path.GetInvalidFileNameChars();
			var clean = new string(unescaped.Select(c => invalid.Contains(c) || c is ':' ? '_' : c).ToArray());
			return clean is "." or ".." or "" ? "_" : clean;
		}
	}

	private async Task<byte[]?> FetchCoreAsync(string url, DocumentChecksum? checksum, CancellationToken cancellationToken)
	{
		try
		{
			var cachePath = CachePathOf(url);
			if (File.Exists(cachePath) && DocumentSources.MatchChecksum(await File.ReadAllBytesAsync(cachePath, cancellationToken).ConfigureAwait(false), checksum) is { } cached)
				return cached;

			progress?.Invoke($"Downloading source from {url}.");
			using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
			if (response.IsSuccessStatusCode is false)
			{
				progress?.Invoke($"Could not download {url}: {(int)response.StatusCode} {response.ReasonPhrase}.");
				return null;
			}
			var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
			var matched = DocumentSources.MatchChecksum(bytes, checksum);
			if (matched is null)
			{
				progress?.Invoke($"The source downloaded from {url} does not match the checksum in the symbols ({checksum!.Algorithm} {checksum.HashHex}).");
				return null;
			}
			SymbolLocator.WriteAtomically(cachePath, matched);
			return matched;
		}
		catch (Exception ex)
		{
			logger?.Invoke($"Source Link download of {url} failed: {ex}");
			progress?.Invoke($"Could not download {url}: {ex.Message}");
			return null;
		}
	}
}
