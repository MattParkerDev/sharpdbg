using System.Text.Json;

namespace SharpDbg.Infrastructure.Symbols;

/// <summary>
/// A PDB's Source Link map (https://github.com/dotnet/designs/blob/main/accepted/2020/diagnostics/source-link.md): document paths,
/// exact or as a prefix ending in *, to URLs
/// </summary>
public sealed class SourceLinkMap
{
	private readonly List<(string Path, string Url, bool IsPrefix)> _entries;

	private SourceLinkMap(List<(string, string, bool)> entries) => _entries = entries;

	public static SourceLinkMap? TryParse(string json)
	{
		try
		{
			using var document = JsonDocument.Parse(json);
			if (document.RootElement.TryGetProperty("documents", out var documents) is false || documents.ValueKind is not JsonValueKind.Object) return null;
			var entries = new List<(string, string, bool)>();
			foreach (var property in documents.EnumerateObject())
			{
				if (property.Value.ValueKind is not JsonValueKind.String) continue;
				var path = property.Name;
				var url = property.Value.GetString()!;
				var isPrefix = path.EndsWith('*');
				if (isPrefix)
				{
					// A prefix needs its * in the URL too
					if (url.Count(c => c == '*') != 1) continue;
					path = path[..^1];
				}
				else if (url.Contains('*')) continue;
				entries.Add((path, url, isPrefix));
			}
			return new SourceLinkMap(entries);
		}
		catch (JsonException)
		{
			return null;
		}
	}

	/// <summary>The URL of a document, or null when the map has none. The longest matching prefix wins</summary>
	public string? GetUrl(string documentPath)
	{
		string? best = null;
		var bestLength = -1;
		foreach (var (path, url, isPrefix) in _entries)
		{
			if (isPrefix)
			{
				if (path.Length > bestLength && documentPath.StartsWith(path, StringComparison.OrdinalIgnoreCase))
				{
					var rest = documentPath[path.Length..].Replace('\\', '/');
					best = url.Replace("*", Uri.EscapeDataString(rest).Replace("%2F", "/"));
					bestLength = path.Length;
				}
			}
			else if (string.Equals(path, documentPath, StringComparison.OrdinalIgnoreCase))
			{
				return url;
			}
		}
		return best;
	}
}
